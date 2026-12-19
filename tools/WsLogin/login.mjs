import {once} from 'node:events';
import {createInterface} from 'node:readline';
import {makeSocket} from '@whiskeysockets/baileys/lib/Socket/socket.js';
import makeWASocket,{DEFAULT_CONNECTION_CONFIG,DisconnectReason,Browsers,proto} from '@whiskeysockets/baileys';
import QRCode from 'qrcode';
import pino from 'pino';
import {archiveGate,archiveSnapshot} from './archive.mjs';
import {openAuth,inboxIdentity} from './auth.mjs';
import {findTargetGroup,joinedDirectory} from './directory.mjs';

import {randomUUID} from 'node:crypto';
import {conversationDirectory,directHistory} from './chat-history.mjs';
import {desktopHistory,groupText} from './desktop-history.mjs';
import {deviceContacts,portraitData,monitorProfiles} from './contact.mjs';
import {deskReceipts} from './receipts.mjs';
import {privateChannel,privateText,privateReaction} from './private-chat.mjs';
import {mediaInbox,sendMedia} from './media.mjs';
import {downloadContentFromMessage} from '@whiskeysockets/baileys';
import {readRoster,membershipNotice,liveGroupSpeech} from './members.mjs';

// Keep library diagnostics off the machine-readable channel, including during session rotation.
console.log=console.info=console.debug=(...args)=>console.error(...args);
const input=createInterface({input:process.stdin,terminal:false});
let draining;
const emit=(state,fields={})=>{
    const source=inboxIdentity(auth?.state.creds.me,socket?.user);
    const ready=process.stdout.write('WSN1 '+JSON.stringify({state,...fields,sourceIdentity:source,connectionId:desktopConnection??fields.connectionId})+'\n');
    if(!ready && (state==='private-media' || state==='group-media' || state==='private-batch' || state==='private-directory' || state==='desktop-reaction' || state==='desktop-change'))
        return draining??=once(process.stdout,'drain').finally(()=>{draining=undefined;});
};
let desktopGroups=false,desktopPrivate=false,monitorActions=false,desktopConnection,privateHistoryWindow=0;
let monitorSocket=makeSocket;
let groupChat=false,allGroups=false,pinnedGroup='',mediaEnabled=false,privateMode=false,accountHistory=false,discover=false,scopes=[],control,targetTitle,watchSelection=new Map(),socket,timer,auth,stopped=false,revision=0,retries=0;
function stop(){
    if(stopped)return;
    stopped=true;
    clearTimeout(timer);
    socket?.end(undefined);
    input.close();
    process.exit(0);
}
function fail(state){if(!stopped)emit(state);stop();}
process.on('uncaughtException',()=>fail('failed'));
process.on('unhandledRejection',()=>fail('failed'));
input.on('close',stop);
const historyCooldown=15*60*1000;
// A helper belongs to one paired identity. Carry only retry intent across
// sockets, never the old request id, timer, history payload or authorization.
const maxRecoveryAttempts=2;
let lastHistoryReceived=0,recoverHistory=false,recoveryAttempt=0,historyStop='';
function resetRecovery(){
    recoverHistory=false;
    recoveryAttempt=0;
    historyStop='';
}

// Per request, count distinct numbered chunks only. A gap is evidence to
// recheck, not proof of lost messages (the SDK may coalesce notifications).
function historyTransfer(){
    const chunks=new Set();
    let first=Infinity,last=-1,overflow=false,progress=-1,content=false;
    return {
        noteContent(){content=true;},
        observe(batch){
            const {chunkOrder,progress:value}=batch;
            const previous=chunks.size,before=progress;
            if(Number.isSafeInteger(chunkOrder) && chunkOrder>=0 && !chunks.has(chunkOrder)){
                if(chunks.size<4096){
                    chunks.add(chunkOrder);
                    first=Math.min(first,chunkOrder);
                    last=Math.max(last,chunkOrder);
                }else overflow=true;
            }
            if(Number.isInteger(value) && value>=0 && value<=100)progress=Math.max(value,progress);
            return chunks.size>previous || progress>before;
        },
        get gap(){return overflow || chunks.size>0 && last-first+1!==chunks.size;},
        get partial(){return content || chunks.size>0 || progress>0;},
        get progress(){return progress;},
        get content(){return content;},
        get result(){
            if(this.gap)return '';
            if(progress===100)return content?'received':'empty';
            // Some phones return a single unnumbered batch without progress.
            return progress<0 && !chunks.size && content?'received':'';
        }
    };
}
function connect(restore){
    const connectionId=randomUUID();
    if(desktopGroups || desktopPrivate)desktopConnection=connectionId;
    const chats=new Map();
    // Only an explicit customer-center grant permits list changes on this socket.
    let known,followCustomers=false;
    const inbox=privateMode || groupChat;
    const archive=archiveGate(auth.archive(),auth.saveArchive,undefined,desktopPrivate,
        desktopPrivate?unclassifiedPeer:undefined);
    const inboxReady=()=>archive.ready || !!archiveGrant && active();
    function unclassifiedPeer(peer,alias){
        const number=privateNumber(peer);
        return number && archiveGrant?.covers('+'+number) && !selfAddress(peer) && !selfAddress(alias);
    }
    let groupFiles=false;
    let archiveWork,archiveRetry,finishArchiveAttempt,conversationList;
    const firstArchiveAttempt=new Promise(resolve=>{finishArchiveAttempt=resolve;});
    const transportLive=()=>!stopped && socket===current;
    async function syncArchive(){
        if(!inbox || archive.ready || !transportLive() || (desktopGroups && !watchSelection.size))return;
        if(archiveWork)return archiveWork;
        clearTimeout(archiveRetry);
        archiveWork=(async()=>{
            try{
                const blocked=await archiveSnapshot(current,auth.state,live);
                if(!live())return;
                archive.snapshot(blocked,desktopGroups?jid=>jid.endsWith('@g.us'):undefined);emit('archive-ready');
                void conversationList?.resume();
                if(!archiveGrant && canSync())void requestDirectory(true);
            }catch{
                if(live()){
                    if(!archiveGrant)emit('archive-wait');
                    archiveRetry=setTimeout(()=>void syncArchive(),30000);archiveRetry.unref();
                }
            }
        })().finally(()=>{archiveWork=undefined;finishArchiveAttempt();});
        return archiveWork;
    }
    async function allowed(jid,alt,at){
        if(desktopPrivate && (selfAddress(jid) || selfAddress(alt)))return false;
        archive.link(jid,alt);
        if(!inboxReady())await (archiveWork??firstArchiveAttempt);
        if(!transportLive())return false;
        if(archive.needsAlias(jid)){
            try{
                const mapping=current.signalRepository.lidMapping;
                archive.link(jid,jid.endsWith('@lid')?await mapping.getPNForLID(jid):await mapping.getLIDForPN(jid));
            }catch{/* Keep unresolved aliases out of collection. */}
        }
        return transportLive() && archive.permits(jid,alt,at);
    }
    let online=false,openedAt=0;
    let recentRequest=0,requestId='',requestSession='',responseTimer,bootstrapTimer,requestPending=false;
    let initialSync=false,canRecover=false,recoveryTimer,transfer,completed=false;
    let historyWork=Promise.resolve();
    const ht=proto.HistorySync.HistorySyncType;
    const canSync=()=>privateMode && !known && accountHistory && discover;
    const directoryType=type=>type!=null && [ht.INITIAL_BOOTSTRAP,ht.RECENT,ht.FULL].includes(type);
    // The SDK keeps the peer session id but can drop the request metadata on decoded history.
    const currentRequest=msg=>requestId && (msg.fullHistorySyncOnDemandRequestMetadata?.requestId
        ?msg.fullHistorySyncOnDemandRequestMetadata.requestId===requestId
        :desktopPrivate && requestSession && msg.peerDataRequestSessionId===requestSession);
    const directoryBusy=()=>!transportLive() || !online || !canSync() || (desktopPrivate && (awaitingGrant || restore)) ||
        requestPending || Date.now()-recentRequest<15000;
    const nextHistory=()=>Math.max(lastHistoryReceived+historyCooldown,
        auth.historyRequested()+historyCooldown*(recoverHistory?2**recoveryAttempt:1))-Date.now();
    function scheduleRecovery(){
        if(!recoverHistory || recoveryTimer || requestPending || !active() || !canSync() || restore || awaitingGrant)return;
        const delay=Math.max(0,nextHistory(),recentRequest+15000-Date.now());
        emit('private-sync',{result:'scheduled',attempt:recoveryAttempt+1,delaySeconds:Math.ceil(delay/1000),
            gap:!!transfer?.gap});
        recoveryTimer=setTimeout(()=>{
            recoveryTimer=undefined;
            if(recoverHistory && active())void fetchDirectory(true);
        },delay);
        recoveryTimer.unref();
    }
    function queueRecovery(reason){
        if(!canRecover || recoveryAttempt>=maxRecoveryAttempts)historyStop=reason;
        recoverHistory=!historyStop;
    }
    function finishSync(result){
        if(!transportLive() || !canSync())return;
        const pending=requestPending;
        requestPending=false;clearTimeout(responseTimer);
        if(desktopPrivate){
            if(result==='received' || result==='empty'){
                completed=true;
                resetRecovery();
                auth.clearHistoryRetry();
                if(result==='received')lastHistoryReceived=Date.now();
            }else if(result==='declined' || result==='unsupported'){
                historyStop=result;recoverHistory=false;
                auth.clearHistoryRetry();
            }else if(pending){
                queueRecovery(result);
                if(recoverHistory){scheduleRecovery();return;}
            }
            if(!recoverHistory){clearTimeout(recoveryTimer);recoveryTimer=undefined;}
        }
        emit('private-sync',{result});
    }
    function waitForHistory(){
        clearTimeout(responseTimer);
        const attempt=requestId;
        responseTimer=setTimeout(()=>{
            if(attempt===requestId && requestPending)finishSync(transfer?.partial?'partial':'timeout');
        },45000);
        responseTimer.unref();
    }
    async function requestDirectory(automatic){
        if(directoryBusy())return;
        // Wait for a verified index or explicit consent covering both archive states.
        if(initialSync){
            if(!inboxReady())return;
            initialSync=false;
        }else if(automatic){
            // Reconnects may already be receiving unsolicited history.
            if(bootstrapTimer)return;
            bootstrapTimer=setTimeout(()=>{bootstrapTimer=undefined;void fetchDirectory(true);},30000);
            bootstrapTimer.unref();return;
        }
        await fetchDirectory(automatic);
    }
    async function fetchDirectory(automatic){
        if(automatic && recoveryTimer || directoryBusy() || !inboxReady())return;
        const started=recentRequest=Date.now();
        // Catch up incremental chat changes after each connection, including a brief reconnect.
        if(archive.ready)current.resyncAppState(['regular','regular_low','regular_high'],false).catch(()=>{
            // A directory refresh must not overwrite a desktop history request or its result.
            if(transportLive() && canSync() && started===recentRequest && !(desktopPrivate && (requestId || recoveryTimer || historyStop)))
                emit('private-sync',{result:'directory-error'});
        });
        if(automatic && desktopPrivate && historyStop){
            emit('private-sync',{result:historyStop});return;
        }
        if(automatic && nextHistory()>0){
            if(recoverHistory)scheduleRecovery();
            else if(desktopPrivate && !lastHistoryReceived)finishSync('recent');
            return;
        }
        clearTimeout(bootstrapTimer);bootstrapTimer=undefined;
        // Manual requests replace any timer and never retry on their own.
        canRecover=desktopPrivate && automatic;
        if(canRecover && recoverHistory)recoveryAttempt++;
        else resetRecovery();
        recoverHistory=false;
        transfer=desktopPrivate?historyTransfer():undefined;
        clearTimeout(recoveryTimer);recoveryTimer=undefined;
        const nextRetry=canRecover && recoveryAttempt<maxRecoveryAttempts?recoveryAttempt+1:0;
        auth.markHistoryRequested(Date.now(),nextRetry);
        requestPending=true;completed=false;
        const attempt=requestId=randomUUID();requestSession='';
        emit('private-sync',{result:'requested',attempt:recoveryAttempt});
        waitForHistory();
        try{
            const session=await current.sendPeerDataOperationMessage({
                peerDataOperationRequestType:proto.Message.PeerDataOperationRequestType.FULL_HISTORY_SYNC_ON_DEMAND,
                fullHistorySyncOnDemandRequest:{requestMetadata:{requestId},historySyncConfig:{fullSyncDaysLimit:90,storageQuotaMb:64}}
            });
            if(attempt===requestId && typeof session==='string')requestSession=session;
        }catch{if(attempt===requestId && requestPending)finishSync('error');}
    }
    const desktopChat=desktopPrivate || desktopGroups && groupChat;
    const includes=phone=>known?known.has(phone):discover || chats.has(phone);
    const isLid=jid=>/^\d{1,22}(?::\d+)?@lid$/.test(jid);
    const privateNumber=jid=>/^([1-9]\d{6,14})(?::\d+)?@s\.whatsapp\.net$/.exec(jid)?.[1];
    const active=()=>live() && online;
    let archiveGrant,waitForNumber,clearPrivate,checkPrivate;
    const includeArchived=(phone,key)=>archiveGrant?.(phone,key);
    // Keep only recent inbound keys on this socket. Never infer a read destination from a command.
    const inbound=new Map();
    const remember=desktopPrivate?(phone,key,at)=>{
        if(key.fromMe!==false || key.participant && privateNumber(key.participant)!==phone.slice(1))return;
        let keys=inbound.get(phone);
        if(!keys){
            if(inbound.size>=256)inbound.delete(inbound.keys().next().value);
            inbound.set(phone,keys=new Map());
        }
        if(keys.has(key.id))return;
        // History is newest first. An old page must not evict a just-received message.
        if(keys.size>=50){
            let oldest;
            for(const entry of keys)if(!oldest || entry[1].at<oldest[1].at)oldest=entry;
            if(at<oldest[1].at)return;
            keys.delete(oldest[0]);
        }
        keys.set(key.id,{remoteJid:key.remoteJid.replace(/:\d+(?=@)/,''),at});
    }:undefined;
    const history=desktopChat?desktopHistory({connectionId,emit,active,groupChat,includes,selected,
        allowed,archive,includeArchived,onDemand:ht.ON_DEMAND,withReactions,remember}):null;
    const selfAddress=jid=>typeof jid==='string' && jid && ownMember({identity:jid.replace(/:\d+(?=@)/,'')});
    // In linked-device echoes Baileys can put the sender's alias alongside
    // the recipient. Never learn a recipient mapping from our own address.
    function privateEcho(item){
        const key=item.key;
        if(key?.fromMe!==true || !selfAddress(key.remoteJidAlt))return item;
        return {...item,key:{...key,remoteJidAlt:undefined}};
    }
    // Baileys can merge either participant's reaction into the original during history replay.
    async function withReactions(item,peer){
        if(!desktopPrivate || !Array.isArray(item.reactions))return item;
        const latest=new Map(),key=item.key;
        const original={...key,remoteJid:peer,remoteJidAlt:isLid(key.remoteJid)?key.remoteJid:undefined};
        for(const reaction of item.reactions){
            const address=reaction?.key?.remoteJid;
            if(isLid(address) && !original.remoteJidAlt){
                const lid=address.replace(/:\d+(?=@)/,'');
                try{
                    const mapped=await current.signalRepository.lidMapping.getPNForLID(lid);
                    if(privateNumber(mapped)!==privateNumber(peer))continue;
                }catch{continue;}
                original.remoteJidAlt=lid;
            }
            const row=privateReaction(original,reaction);
            if(!row)continue;
            const previous=latest.get(row.mine);
            if(!previous || row.at>previous.at || row.at===previous.at && !row.emoji)latest.set(row.mine,row);
        }
        return latest.size?{...item,desktopReactions:[...latest.values()]}:item;
    }
    const privateBatch=batch=>desktopPrivate && batch.messages?.length
        ?{...batch,messages:batch.messages.map(privateEcho)}:batch;
    function ignoreJid(jid){
        if(monitorActions)return true; // Member changes use the separate raw notification listener.
        // The SDK checks the phone's address before decoding the actual peer.
        const approved=known??restore?.known;
        if((approved || history?.expecting) && selfAddress(jid))return false;
        // A LID can only be checked after resolving it to a phone in messages.upsert.
        if(approved){
            const phone=privateNumber(jid);
            return !isLid(jid) && !(phone && (followCustomers || restore?.followCustomers || approved.has('+'+phone)));
        }
        if(desktopPrivate && chats.size && isLid(jid))return false;
        if(privateMode)return !(discover && /^\d+(?::\d+)?@(s\.whatsapp\.net|lid)$/.test(jid)) &&
            !Array.from(chats.values()).some(c=>!c.ignore(jid,auth.state.creds.me));
        return !watchSelection.has(jid);
    }
    const create=(privateMode || groupChat || monitorActions)?makeWASocket:monitorSocket;
    const current=create({...DEFAULT_CONNECTION_CONFIG,auth:auth.state,
        browser:Browsers.windows('Desktop'),logger:pino({level:'silent'}),
        fireInitQueries:false,markOnlineOnConnect:false,syncFullHistory:canSync(),
        // Desktop private sends already record the returned message. A synthetic append
        // would apply edits before the server ACK and lose the control ID in messages.update.
        emitOwnEvents:desktopPrivate?false:DEFAULT_CONNECTION_CONFIG.emitOwnEvents,
        shouldSyncHistoryMessage:msg=>history?.owns(msg)?history.allow(msg):!!(canSync() && (directoryType(msg.syncType) || currentRequest(msg)) ||
            Array.from(chats.values()).some(c=>c.allowHistory(msg,ht.ON_DEMAND))),
        shouldIgnoreJid:ignoreJid,connectTimeoutMs:25000});
    // Baileys requests its offline batch on preview and discards out-of-scope
    // frames before decoding. Login completes independently of the preview.
    // Hold only this request (no message bodies) until the initial scope is confirmed.
    const pending=[];
    let offlineTimer,awaitingGrant=desktopPrivate && !restore;
    function resumeOffline(){
        if(awaitingGrant){
            if(!active() || !(known || canSync() || chats.size))return;
            awaitingGrant=false;
        }else if(!restore)return;
        restore=undefined;
        clearTimeout(offlineTimer);
        for(const deliver of pending.splice(0))deliver();
    }
    if(restore || awaitingGrant){
        const preview='CB:ib,,offline_preview';
        const events=restore?.rooms?[preview,'CB:message','CB:receipt']:[preview];
        for(const event of events)for(const listener of current.ws.listeners(event)){
            current.ws.off(event,listener);
            current.ws.on(event,node=>{
                if(awaitingGrant){
                    if(!pending.length)pending.push(()=>listener.call(current.ws,node));
                    return;
                }
                if(!restore || pending.length>=128 || event!==preview && !restore.rooms.has(node.attrs.from))
                    return listener.call(current.ws,node);
                pending.push(()=>listener.call(current.ws,node));
            });
        }
    }
    // Baileys 7 normally reacts to dirty group/community notifications by
    // fetching *all* participants. Leave account sync intact, even before activation.
    if(desktopGroups && (groupChat || monitorActions)){
        const dirty='CB:ib,,dirty';
        for(const listener of current.ws.listeners(dirty)){
            current.ws.off(dirty,listener);
            current.ws.on(dirty,node=>{
                const type=node.content?.find?.(part=>part.tag==='dirty')?.attrs?.type;
                if(type!=='groups' && type!=='communities')return listener.call(current.ws,node);
            });
        }
    }
    if(inbox){
        for(const event of ['chats.update','chats.upsert'])current.ev.on(event,rows=>{
            if(transportLive())for(const row of rows)
                if(!desktopGroups || ((archive.ready || watchSelection.size) && typeof row?.id==='string' && row.id.endsWith('@g.us')))archive.observe(row);
            history?.recheck();
        });
        current.ev.on('messaging-history.set',batch=>{
            if(history?.owns(batch)){void history.receive(privateBatch(batch),current);return;}
            if(!transportLive() || desktopGroups)return;
            for(const pair of batch.lidPnMappings??[])archive.link(pair.lid,pair.pn);
            for(const row of batch.chats??[])archive.observe(row,true);
        });
    }
    function add(scope){
        // Restored channels were attached before the socket came online. Renew
        // a single scope (or register a reply) without waiting for the index.
        if(chats.has(scope.phone)){
            if(desktopPrivate && online)void chats.get(scope.phone).open();
            return;
        }
        const chat=privateChannel(scope.phone,scope.anchor,emit,()=>!stopped && socket===current,()=>!known && !canSync(),archive.permits,remember);
        chats.set(scope.phone,chat);chat.attach(current);
        if(online)void chat.open();
    }
    const contacts=desktopPrivate ? deviceContacts(current,{connectionId,emit,allowed,permits:archive.permits,
        active,includes,media:()=>mediaEnabled,manualBatch:history.owns,all:canSync,own:ownMember,
        ready:()=>archive.ready,archiveWork:()=>archiveWork??firstArchiveAttempt}) : null;
    if(privateMode){
        const renewed=desktopPrivate && restore && new Promise(resolve=>pending.push(resolve));
        // A roster commit can beat its periodic scope update. Coalesce checks
        // without sending an unknown number or message to the desktop.
        let checking,inFlight=0;
        checkPrivate=async phone=>{
            if(inFlight>=128)return false;
            inFlight++;
            try{
                if(renewed && restore){
                    const previous=restore;
                    await renewed;
                    if(!!previous.known!==!!known || previous.followCustomers!==followCustomers || previous.discover!==discover)return false;
                }
                // An earlier check may have read its snapshot before this event.
                if(phone && checking && !await checking.promise)return false;
                if(!active())return false;
                if(!phone || includes(phone))return true;
                return followCustomers && await refreshCustomers() && active() && includes(phone);
            }finally{inFlight--;}
        };
        function refreshCustomers(){
            if(!checking){
                const request=randomUUID();
                const {promise,resolve}=Promise.withResolvers();
                const timer=setTimeout(()=>resolve(false),5000).unref();
                checking={request,promise,resolve};
                promise.then(()=>{clearTimeout(timer);checking=undefined;});
                emit('customer-refresh',{request});
            }
            return checking.promise;
        }
        // Keep the optional archive grant local to this verified desktop socket.
        // In-flight history retains the old callback, invalid after a scope change.
        function grantArchived(cmd,peer){
            if(!desktopPrivate)return;
            if(cmd.includeArchived!==true){
                if(archiveGrant && !archive.ready)emit('archive-wait');
                archiveGrant=undefined;
                return;
            }
            if(!active() || cmd.action==='add' && !/^\+[1-9]\d{6,14}$/.test(peer))
                throw Error('invalid conversation grant');
            const granted=(phone,key)=>granted.covers(phone) && archive.archived(phone.slice(1)+'@s.whatsapp.net',key) &&
                !ownMember({identity:key?.remoteJid,phone});
            granted.covers=phone=>archiveGrant===granted && active() &&
                (peer?peer===phone:known?known.has(phone):canSync());
            archiveGrant=granted;
            if(!archive.ready)emit('archive-limited');
        }
        let historyMedia;
        const media=mediaInbox(emit,downloadContentFromMessage,()=>mediaEnabled && transportLive(),
            row=>includes(row.phone) && (!row.history || historyMedia && canSync() && active()) &&
                (row.archived?archiveGrant?.(row.phone):archive.permits(row.phone.slice(1)+'@s.whatsapp.net',null,row.at)),remember);
        const lookup=jid=>current.signalRepository.lidMapping.getPNForLID(jid);
        if(desktopPrivate)conversationList=conversationDirectory({
            lookup,active:()=>active() && !restore && canSync() && inboxReady(),ready:()=>archive.ready,
            allowed,permits:archive.permits,archived:includeArchived,emit,contacts:contacts.directory,selfAddress,
            onError:()=>{if(!requestPending)emit('private-sync',{result:'directory-error'});}
        });
        // The desktop acknowledges each history packet when it starts consuming
        // it. Only this socket's serial history worker waits for credits. Live
        // messages, chat headers and send acknowledgments always bypass it.
        let outstanding=0,blocked;
        // Messages and receipts may precede the SDK's mapping. Only the approved
        // all-conversations scope may hold a message body while waiting.
        const waiting=new Set();
        clearPrivate=(historyOnly=false)=>{
            if(!historyOnly){
                checking?.resolve(false);
                conversationList?.reset();
                blocked?.resolve();
            }
            for(const job of waiting)clearTimeout(job.timer);
            waiting.clear();
            media.clear(historyOnly);
        };
        waitForNumber=(address,run,archived=archiveGrant)=>{
            if(!desktopPrivate || !active() || waiting.size>=64 || archived!==archiveGrant)return;
            const job={lid:address.replace(/:\d+(?=@)/,''),retry(pn){
                if(!waiting.delete(job))return;
                clearTimeout(job.timer);
                if(active() && archived===archiveGrant)run(pn??'');
            }};
            job.timer=setTimeout(job.retry,5000);job.timer.unref();
            waiting.add(job);
        };
        function defer(item,type,archived,onMedia,deliver){
            if(!canSync())return;
            waitForNumber(item.key.remoteJid,pn=>{
                if(!canSync())return;
                if(type==='history')historyWork=historyWork.then(()=>directHistory({messages:[item]},pn?()=>pn:lookup,
                    deliver,()=>canSync() && active() && archiveGrant===archived,allowed,archive.permits,archived,
                    {onMedia,withReactions,remember})).catch(()=>{if(active())emit('private-sync',{result:'error'});});
                else void receive({messages:[item],type},pn);
            },archived);
        }
        function mapped({lid,pn}){
            if(!transportLive() || !isLid(lid) || !privateNumber(pn))return;
            archive.link(lid,pn);
            void conversationList?.mapped({lid,pn});
            for(const job of waiting)if(job.lid===lid.replace(/:\d+(?=@)/,''))job.retry(pn);
        }
        current.ev.on('lid-mapping.update',mapped);
        for(const scope of scopes)add(scope);
        current.ev.on('messages.upsert',receive);
        async function receive({messages,type},retry){
            const received=type==='notify' || type==='append';
            if(renewed && restore && received && !await checkPrivate())return;
            if(stopped || socket!==current)return;
            const archived=archiveGrant;
            for(const original of messages){
                let item=privateEcho(original);
                const response=item.key?.fromMe && item.message?.protocolMessage?.peerDataOperationRequestResponseMessage;
                for(const result of response?.peerDataOperationResult??[]){
                    const reply=result.fullHistorySyncOnDemandRequestResponse;
                    if(transportLive() && canSync() && requestId && reply?.requestMetadata?.requestId===requestId){
                        if(desktopPrivate && !requestPending){
                            // A late refusal takes priority over the timeout retry.
                            if(recoverHistory && [2,4].includes(reply.responseCode))
                                finishSync(reply.responseCode===2?'declined':'unsupported');
                            continue;
                        }
                        if(reply.responseCode===0){
                            if(!transfer?.partial)emit('private-sync',{result:'accepted'});
                        }
                        else finishSync(({1:'expired',2:'declined',4:'unsupported',5:'phone-offline'})[reply.responseCode]??'error');
                    }
                }
                if(desktopPrivate && (item.message?.editedMessage || item.message?.protocolMessage || item.messageStubType===1)){
                    // A customer refresh for an edit must not hold up the next message.
                    if(received)void replayChange(item,type);
                    continue;
                }
                const address=item.key?.remoteJid??'';
                if(!/^\d+(?::\d+)?@(s\.whatsapp\.net|lid)$/.test(address))continue;
                const base=address.replace(/:\d+(?=@)/,'');
                const lid=base.endsWith('@lid')?base:'';
                let pn=address;
                if(lid){
                    pn=item.key.remoteJidAlt??retry??'';
                    const scoped=known || desktopPrivate && !discover && chats.size;
                    if(scoped || !pn && (discover || chats.size)){
                        try{
                            const mapped=await lookup(lid);
                            if(scoped && pn && mapped && privateNumber(pn)!==privateNumber(mapped))continue;
                            pn=mapped??pn;
                        }catch{if(scoped)continue;pn='';}
                    }
                }
                if(!known && !pn && lid){
                    const registered=[...chats].find(([,chat])=>chat.matches(address));
                    if(registered)pn=registered[0].slice(1)+'@s.whatsapp.net';
                }
                if(!pn && lid && retry===undefined){defer(item,type,archived);continue;}
                const number=privateNumber(pn),phone='+'+number,peer=number+'@s.whatsapp.net';
                const alt=item.key.remoteJidAlt;
                if(!number || alt && !isLid(alt) && privateNumber(alt)!==number)continue;
                if(known && !active())continue;
                if(known && !includes(phone)){
                    if(followCustomers && received && !selfAddress(address))checkPrivate(phone).then(ok=>{
                        if(ok)void receive({messages:[item],type},pn);
                    });
                    continue;
                }
                if(item.reactions?.length)item=await withReactions(item,peer);
                const regular=await allowed(address,lid?pn:alt,item.messageTimestamp);
                if(regular ? !includes(phone) || !archive.permits(address,pn,item.messageTimestamp) : !archived?.(phone,item.key))continue;
                if(regular && archive.ready)contacts?.observe(phone,item);
                if(mediaEnabled)media.offer(item,phone,received,!regular);
                if(known || !regular){
                    // Receive directly without a channel or automatic history lookup per contact.
                    const row=privateText(item,peer,lid);
                    if(!row)continue;
                    remember?.(phone,item.key,row.at);
                    if(!regular)row.archived=true;
                    emit('private-text',{...row,notify:received});
                }else{
                    if(discover && !chats.has(phone) && privateText(item,peer,lid))add({phone});
                    chats.get(phone)?.messages([item],lid,received);
                }
            }
        }
        function deliverBatch(data){
            if(!canSync() || !transportLive())return;
            if(!desktopPrivate)return emit('private-batch',data);
            if(!data.texts.length)return;
            if(!privateHistoryWindow)return emit('private-batch',data);
            const drain=emit('private-batch',{...data,flow:true});
            if(++outstanding<privateHistoryWindow)return drain;
            blocked??=Promise.withResolvers();
            return Promise.all([drain,blocked.promise]);
        }
        // Conversation headers do not count as received message history.
        function trackHistory(attempt,offer,matched){
            let received=false;
            function report(){
                if(received || attempt!==requestId || !canSync() || !active())return;
                received=true;
                if(matched){
                    // A replay after completion must not move the cooldown forward.
                    if(transfer.content)return;
                    transfer.noteContent();
                    // A delayed number mapping can resolve after the final page.
                    if(completed && transfer.result==='received')
                        finishSync('received');
                }else if(!requestId && !completed && !recoverHistory && !historyStop)finishSync('received');
            }
            return {
                deliver(data){
                    const drain=deliverBatch(data);
                    if(data.texts.length)report();
                    return drain;
                },
                onMedia:offer && ((...args)=>{if(offer(...args))report();})
            };
        }
        current.ev.on('messaging-history.set',async batch=>{
            if(history?.owns(batch))return;
            const directory=directoryType(batch.syncType) && !batch.fullHistorySyncOnDemandRequestMetadata?.requestId &&
                !batch.peerDataRequestSessionId;
            if(awaitingGrant || desktopPrivate && restore && !restore.discover){
                // Do not retain unapproved message bodies or profile fields.
                if(directory)conversationList.observe(batch,true);
                return;
            }
            // On reconnect Baileys can flush an already authorized offline
            // batch before the desktop has revalidated this socket.
            if(desktopPrivate && restore && !await checkPrivate())return;
            const archived=archiveGrant,attempt=requestId;
            const source=directory || currentRequest(batch);
            const offer=source?historyMedia:undefined;
            batch=privateBatch(batch);
            if(desktopPrivate && source && !canSync())return;
            if(source)void conversationList?.observe(batch,!inboxReady());
            if(!inboxReady())await (archiveWork??firstArchiveAttempt);
            if(!transportLive() || !inboxReady())return;
            for(const c of chats.values())c.historyBatch(batch);
            if(!canSync() || desktopPrivate && !source)return;
            const active=()=>canSync() && live() && archived===archiveGrant;
            for(const pair of batch.lidPnMappings??[])mapped(pair);
            historyWork=historyWork.then(async ()=>{
                if(!active())return;
                const matched=currentRequest(batch);
                const {deliver,onMedia}=desktopPrivate && (directory || matched)
                    ?trackHistory(attempt,offer,matched):{deliver:deliverBatch,onMedia:offer};
                await directHistory(batch,lookup,deliver,active,allowed,archive.permits,archived,
                    {onMedia,withReactions,remember,skipChats:desktopPrivate,onMissing:item=>defer(item,'history',archived,onMedia,deliver)});
                // Flush originals first so old controls do not exhaust the live out-of-order queue.
                if(desktopPrivate && (directory || matched))for(const item of batch.messages??[]){
                    if(!active())return;
                    const message=item.message;
                    if(message?.reactionMessage || message?.editedMessage || message?.protocolMessage)
                        await replayChange(item,'history',archived??null);
                }
                // Starting a retry cannot cancel unsolicited history or let it complete the new request.
                if(!active() || attempt!==requestId)return;
                if(!desktopPrivate){
                    if((batch.chats?.length || batch.messages?.length) && (directory || matched))lastHistoryReceived=Date.now();
                    finishSync('received');
                }else if(matched && !completed && historyStop!=='declined' && historyStop!=='unsupported'){
                    // A late final page can still resolve a timeout until another request takes ownership.
                    const advanced=transfer.observe(batch);
                    if(transfer.result)finishSync(transfer.result);
                    else if(requestPending && advanced){
                        // Only forward progress extends the idle deadline. Replays
                        // and unrelated bootstrap pages cannot keep it alive.
                        waitForHistory();
                        if(transfer.content || transfer.gap)emit('private-sync',{result:'receiving',progress:transfer.progress,gap:transfer.gap});
                    }
                }
            }).catch(()=>{
                if(active() && attempt===requestId && (!desktopPrivate || requestPending && currentRequest(batch)))
                    finishSync('error');
            });
        });
        const observeChats=(chats,updates=false)=>{
            // Mute, pin or archive changes alone are not evidence of a chat.
            if(conversationList){
                if(updates)chats=chats.filter(row=>row.conversationTimestamp || row.lastMessageRecvTimestamp);
                void conversationList.observe({chats},awaitingGrant || restore || canSync() && !inboxReady());
                return;
            }
            if(canSync() && !stopped && socket===current)
                historyWork=historyWork.then(()=>directHistory({chats},lookup,
                    deliverBatch,()=>canSync() && transportLive(),allowed,archive.permits))
                    .catch(()=>{if(socket===current)emit('private-sync',{result:'error'});});
        };
        current.ev.on('chats.upsert',observeChats);
        current.ev.on('chats.update',rows=>observeChats(rows,true));
        control=async cmd=>{
            if(desktopPrivate && (cmd.action==='sync-settings' || cmd.action==='add' && (awaitingGrant || cmd.connectionId) || cmd.includeArchived===true || cmd.historyMedia===true) && cmd.connectionId!==connectionId)return;
            if(desktopPrivate && cmd.action==='desktop-history-drained'){
                if(cmd.connectionId===connectionId && outstanding>0){
                    outstanding--;
                    blocked?.resolve();
                    blocked=undefined;
                }
                return;
            }
            if(contacts && cmd.action==='desktop-book')return contacts.book(cmd);
            if(contacts && cmd.action==='desktop-contact')return contacts.lookup(cmd);
            const reacting=cmd.action==='desktop-react',changing=reacting || cmd.action==='desktop-change';
            const reading=cmd.action==='desktop-read';
            const sending=changing || reading || cmd.action==='send' || cmd.action==='media-send';
            if(sending && cmd.connectionId!==connectionId)throw Error('send belongs to a previous connection');
            if(known && (sending || ['add','portrait','history','read'].includes(cmd.action)) &&
               (!includes(cmd.phone) || cmd.action==='history' || cmd.action==='read'))throw Error('outside approved conversations');
            if(sending || ['portrait','history','read'].includes(cmd.action)){
                const jid=String(cmd.phone??'').slice(1)+'@s.whatsapp.net';
                const regular=await allowed(jid);
                const reply=sending && includeArchived(cmd.phone);
                if(!reply && (!regular || desktopPrivate && (!active() || !archive.permits(jid))))
                    throw Error('conversation archived or unverified');
            }
            if(reading){
                const {phone,id,originalId}=cmd,entry=inbound.get(phone)?.get(originalId);
                if(!entry || cmd.jid || typeof id!=='string' || !/^[A-F0-9]{32}$/.test(id) || id===originalId ||
                    /[@\s\p{Cc}]/u.test(originalId) || ownMember({phone}))throw Error('invalid read');
                const peer=phone.slice(1)+'@s.whatsapp.net',key={remoteJid:entry.remoteJid,id:originalId,fromMe:false};
                if(isLid(key.remoteJid)){
                    const mapped=await lookup(key.remoteJid);
                    if(mapped && privateNumber(mapped)!==phone.slice(1))throw Error('conversation changed');
                }
                const granted=()=>active() && !restore && includes(phone) && inbound.get(phone)?.get(originalId)===entry &&
                    (archive.permits(peer,key.remoteJid,entry.at) || includeArchived(phone,key));
                if(!granted())throw Error('unavailable conversation');
                if(!firstAttempt(id))return;
                cmd.dispatched=true;
                await current.readMessages([key]);
                if(!granted())throw Error('conversation changed');
                emit('private-read',{id,phone,originalId});
                return;
            }
            if(cmd.action==='portrait'){
                const {id,phone}=cmd;
                const data=online && (!desktopPrivate || archive.ready) && chats.has(phone) &&
                    /^\+[1-9]\d{5,14}$/.test(phone)?await portraitData(current,phone):'';
                if(transportLive())emit('private-portrait',{id,phone,data:archive.permits(phone.slice(1)+'@s.whatsapp.net')?data:''});
                return;
            }
            if(cmd.action==='media-setting'){
                mediaEnabled=cmd.enabled===true;
                if(!mediaEnabled){media.clear();historyMedia=undefined;}
                return;
            }
            if(cmd.action==='media-fetch'){await media.take(cmd.token,cmd.allow===true);return;}
            if(changing){
                const {phone,id,originalId,text}=cmd,chat=chats.get(phone);
                if(!desktopPrivate || !active() || !chat || !includes(phone) || ownMember({phone}))
                    throw Error('unavailable conversation');
                if(!firstAttempt(id))return;
                const at=await chat.change(cmd);
                if(!active() || !includes(phone))return;
                if(reacting)emit('private-reacted',{id,phone,originalId,outgoing:cmd.outgoing,emoji:cmd.emoji,at});
                else emit('private-changed',{id,phone,originalId,outgoing:true,change:text?'edit':'revoke',at});
                return;
            }
            if(cmd.action==='media-send'){
                if(!online || !chats.has(cmd.phone))throw Error('unknown conversation');
                cmd.dispatched=true;
                const at=await sendMedia(current,cmd);
                if(socket===current && !stopped)emit('private-uploaded',{id:cmd.id,at});
                return;
            }
            if(desktopPrivate && cmd.action==='desktop-retry-sync'){
                if(cmd.connectionId!==connectionId || !active())return;
                if(directoryBusy() || !inboxReady())emit('private-sync',{result:'busy'});
                else await requestDirectory(false);
                return;
            }
            if(cmd.action==='customer-checked'){
                if(checking && cmd.connectionId===connectionId && cmd.request===checking.request)checking.resolve(true);
                return;
            }
            if(cmd.action==='sync-settings'){
                if(known && !(followCustomers && cmd.followCustomers===true && cmd.known!==undefined))return;
                if(desktopPrivate && cmd.known!==undefined){
                    if(!active())return;
                    if(discover || accountHistory || !known && chats.size || cmd.directory || cmd.discover ||
                        !Array.isArray(cmd.known) || !cmd.known.length && cmd.followCustomers!==true || cmd.known.length>10000 ||
                        cmd.known.some(p=>typeof p!=='string' || !/^\+[1-9]\d{6,14}$/.test(p)))return fail('session-error');
                    const updating=!!known;
                    followCustomers=cmd.followCustomers===true;
                    known=new Set(cmd.known);
                    if(updating){
                        // A roster refresh can narrow the grant but cannot add archive consent.
                        if(cmd.includeArchived===false)grantArchived(cmd);
                        for(const phone of inbound.keys())if(!known.has(phone))inbound.delete(phone);
                        if(checking && cmd.request===checking.request)checking.resolve(true);
                        return;
                    }
                }
                if(canSync() && !restore || !cmd.directory || !cmd.discover)conversationList?.reset();
                grantArchived(cmd);
                inbound.clear();
                discover=cmd.discover===true;
                accountHistory=cmd.directory===true;
                clearPrivate(true);
                const offer=(item,phone,archived)=>{
                    if(historyMedia===offer && !ownMember({identity:item.key.remoteJid,phone}))
                        return media.offer(item,phone,false,archived,true);
                };
                historyMedia=desktopPrivate && active() && canSync() && mediaEnabled && cmd.historyMedia===true?offer:undefined;
                if(desktopPrivate)for(const [phone,chat] of chats)if(includes(phone))void chat.open();
                resumeOffline();
                void conversationList?.resume();
                initialSync=desktopPrivate && canSync() && cmd.initialSync===true;
                if(canSync())await requestDirectory(cmd.automatic===true);
                else{
                    contacts?.reset();clearTimeout(responseTimer);clearTimeout(bootstrapTimer);clearTimeout(recoveryTimer);
                    bootstrapTimer=recoveryTimer=transfer=undefined;requestPending=completed=false;requestId='';recentRequest=0;
                    resetRecovery();
                    if(desktopPrivate)auth.clearHistoryRetry();
                }
                return;
            }
            if(cmd.action==='add'){
                // A send can also register a contact. It never changes the archive grant.
                if(desktopPrivate && cmd.connectionId && cmd.connectionId!==connectionId)return;
                if(!known && cmd.includeArchived!==undefined)grantArchived(cmd,cmd.phone);
                if(!canSync())conversationList?.reset();
                add(cmd);
                resumeOffline();
                if(!known && !scopes.some(s=>s.phone===cmd.phone))scopes.push({phone:cmd.phone,anchor:cmd.anchor});
                return;
            }
            const chat=chats.get(cmd.phone);
            if(!chat)throw Error('unknown conversation');
            await chat.command(cmd,archiveGrant,desktopPrivate);
        };
    }
    socket=current;
    let syncing=false,refreshQueued=false,directoryTimer,joined=new Set(),pumping=false;
    const slots=new Map(),early=[];
    const profiles=desktopGroups && !groupChat?monitorProfiles(current,{emit,selected,own:ownMember}):null;
    let haveDirectory=false;

    let identity,lastDirectoryRequest,readMembers=!desktopGroups,watchEvents=!desktopGroups;
    const recentSends=new Set();
    function firstAttempt(id){
        if(recentSends.has(id))return false;
        recentSends.add(id);
        if(recentSends.size>256)recentSends.delete(recentSends.values().next().value);
        return true;
    }
    function live(){
        if(!transportLive())return false;
        if(desktopConnection && online && identity!==inboxIdentity(auth.state.creds.me,current.user)){
            fail('session-error');
            return false;
        }
        return true;
    }
    function ownMember({identity,phone}){
        return [auth.state.creds.me,current.user].some(self=>
            [self?.id,self?.lid,self?.phoneNumber].some(id=>{
                const address=typeof id==='string'?id.replace(/:\d+(?=@)/,'').replace(/@c\.us$/,'@s.whatsapp.net'):'';
                return address===identity || (phone && address===phone.slice(1)+'@s.whatsapp.net');
            }));
    }
    function reconcile(){
        if(desktopGroups && groupChat){
            if(watchSelection.size)void syncArchive();
            return;
        }
        for(const [jid,slot] of slots){
            if(!joined.has(jid) || watchSelection.get(jid)!==slot.token)slots.delete(jid);
        }
        for(const [jid,token] of watchSelection){
            if(joined.has(jid) && !slots.has(jid))slots.set(jid,{token,state:'waiting'});
            else if(haveDirectory && !joined.has(jid))emit('member-unavailable',{jid,token});
        }
        void pump();
    }
    async function pump(){
        if(pumping || !online || !readMembers)return;
        pumping=true;
        try{
            while(live() && readMembers){
                const next=[...slots].find(([,s])=>s.state==='waiting');
                if(!next)break;
                const [jid,slot]=next;slot.state='loading';
                try{
                    const roster=await readRoster(current.query,jid,desktopGroups?{withRoles:true,exclude:ownMember}:undefined);
                    if(live() && slots.get(jid)===slot){
                        if(profiles?.enabled)for(const row of roster.people)profiles.observe(jid,slot.token,row,true);
                        emit('roster',{...roster,token:slot.token});slot.state=roster.complete?'ready':'partial';
                    }
                }catch{
                    if(live() && slots.get(jid)===slot){
                        slot.state='error';emit('member-error',{jid,token:slot.token});
                    }
                }
            }
        }finally{pumping=false;}
    }
    async function syncGroups(refresh=false,request){
        if(privateMode || !online || !(targetTitle || allGroups))return;
        if(syncing){refreshQueued=request??(refreshQueued || refresh);return;}
        syncing=true;
        try{
            const outcome=allGroups?await joinedDirectory(current.query):await findTargetGroup(current.query,targetTitle,pinnedGroup);
            if(!live())return;
            if(!allGroups && outcome.result==='match')pinnedGroup=outcome.jid;
            emit('directory',{...outcome,request});
            if(outcome.result==='catalog' || outcome.result==='match' || outcome.result==='missing'){
                haveDirectory=true;
                joined=new Set(outcome.result==='catalog'?outcome.groups.map(g=>g.id):outcome.result==='match'?[outcome.jid]:[]);
                // The desktop host checks titles and grants before issuing a fresh watch list.
                if(desktopGroups){
                    for(const jid of watchSelection.keys())if(!joined.has(jid)){
                        watchSelection.delete(jid);
                        slots.delete(jid);
                    }
                    profiles?.prune(watchSelection,profiles.enabled);
                    history?.recheck();
                    return;
                }
                for(const slot of slots.values())if(slot.state==='error' || slot.state==='partial' || (refresh && slot.state==='ready'))slot.state='waiting';
                reconcile();
                for(const {event,token} of early.splice(0)){
                    if(slots.get(event.jid)?.token===token)emit('member-event',{...event,token});
                }
            }
        }catch{if(live())emit('directory',{result:'query-error',request});}
        finally{
            syncing=false;
            if(refreshQueued && live()){
                const next=refreshQueued;
                refreshQueued=false;
                void syncGroups(true,desktopGroups?next:undefined);
            }
        }
    }
    if(!desktopGroups && !privateMode && !groupChat)current.ev.on('messages.upsert',({messages,type})=>{
        if(!live() || type!=='notify')return;
        for(const item of messages){
            const jid=item.key?.remoteJid,token=watchSelection.get(jid);
            if(!token || (haveDirectory && !joined.has(jid)))continue;
            const speech=liveGroupSpeech(item,type);
            if(speech)emit('group-speech',{...speech,token});
        }
    });
    function selected(jid,token){
        return live() && online && token && watchSelection.get(jid)===token && joined.has(jid);
    }
    let mediaRooms=new Set();
    const files=desktopGroups && groupChat?mediaInbox(emit,downloadContentFromMessage,active,
        row=>mediaRooms.has(row.jid) && selected(row.jid,row.token) && archive.permits(row.jid,null,row.at)):null;
    async function groupFile(item,jid,token){
        const {participant,participantAlt:alt,id,fromMe}=item.key;
        const sender=participant || item.participant;
        if(fromMe!==false || typeof id!=='string' || /[\s@\p{Cc}]/u.test(id))return;
        let number=privateNumber(sender);
        if(isLid(sender)){
            const lid=sender.replace(/:\d+(?=@)/,'');
            let mapped;
            try{mapped=await current.signalRepository.lidMapping.getPNForLID(lid);}catch{return;}
            number=privateNumber(mapped??alt);
        }
        if(!number || alt && !isLid(alt) && privateNumber(alt)!==number || ownMember({identity:sender,phone:'+'+number}))return;
        files.group(item,{jid,token,author:number+'@s.whatsapp.net'});
    }
    const replayChange=desktopChat && deskReceipts({socket:current,emit,allowed,archive,includes:phone=>!restore && includes(phone),live,includeArchived,waitForNumber,
        checkPrivate,canSync,privateEcho,selfAddress,receiving:()=>known || restore?.known || discover || chats.size,
        groupChat,watch:jid=>watchSelection.get(jid),selected});
    if(groupChat)current.ev.on('messages.upsert',async ({messages,type})=>{
        const received=type==='notify' || type==='append';
        if(!live() || (desktopGroups && !received))return;
        for(const item of messages){
            const {remoteJid:jid,id,fromMe}=item.key??{};
            const token=watchSelection.get(jid);
            if(!token || (desktopGroups && fromMe && recentSends.has(id)) || !await allowed(jid,null,item.messageTimestamp))continue;
            if(!live() || watchSelection.get(jid)!==token || (haveDirectory && !joined.has(jid)))continue;
            const row=groupText(item,desktopGroups);
            if(row)emit('group-text',{jid,token,...row,notify:received});
            else if(files && mediaRooms.has(jid))void groupFile(item,jid,token);
        }
    });
    if(!privateMode)control=async cmd=>{
        // An old process write may land after reconnect. It cannot grant access on the new socket.
        if(desktopGroups && (!online || !live() || cmd.connectionId!==connectionId))return;
        if(cmd.action==='group-profile')return profiles?.lookup(cmd);
        if(files && cmd.action==='group-media-fetch')return files.take(cmd.request,cmd.allow===true);
        if(cmd.action==='monitor-action'){
            const {jid,id,operation,text}=cmd;
            const receipt={id,jid,operation};
            if(!monitorActions || !joined.has(jid) || !/^[A-F0-9]{32}$/.test(id) ||
                (operation==='send' ? typeof text!=='string' || !text.trim() || text.length>16000 || text.includes('\0')
                    : !['all','admins'].includes(operation) || text!==''))
                return emit('monitor-result',{...receipt,dispatched:false});
            if(!firstAttempt(id))return;
            let ok=false;
            try{
                if(operation==='send'){
                    const message=await current.sendMessage(jid,{text},{messageId:id});
                    ok=message?.key?.id===id && message.key.remoteJid===jid && message.key.fromMe===true;
                }else{
                    const admins=operation==='admins';
                    await current.groupSettingUpdate(jid,admins?'announcement':'not_announcement');
                    const group=await current.groupMetadata(jid);
                    ok=group.id===jid && group.announce===admins;
                }
            }catch{/* Do not retry or expose platform response data. */}
            if(active())emit('monitor-result',{...receipt,ok,dispatched:true});
            return;
        }
        if(cmd.action==='group-send'){
            const {jid,id,token,text,file,quote}=cmd;
            if(!groupChat || cmd.connectionId!==connectionId || !selected(jid,token) ||
                typeof id!=='string' || !/^[A-F0-9]{32}$/.test(id) || typeof text!=='string' ||
                (file==null ? !text.trim() || text.length>16000 : !groupFiles || text.length>1024 || !file?.name) ||
                (desktopGroups && text.includes('\0')))throw Error('invalid group send');
            if(desktopGroups && !firstAttempt(id))return;
            if(!await allowed(jid) || !selected(jid,token) || (file && !groupFiles))throw Error('group archived or unverified');
            const options={messageId:id};
            if(quote!=null){
                if(!desktopGroups || file || typeof quote.id!=='string' || !quote.id || quote.id.length>140 || /[@\s\p{Cc}]/u.test(quote.id) ||
                    typeof quote.text!=='string' || !quote.text.trim() || quote.text.length>16000 || quote.text.includes('\0') ||
                    typeof quote.sender!=='string' || !/^\+[1-9]\d{6,14}$/.test(quote.sender) || Object.keys(quote).length!==4)throw Error('invalid group quote');
                const participant=quote.sender.slice(1)+'@s.whatsapp.net';
                // Baileys derives the participant of a self-quote from the signed-in user's device JID.
                if(quote.outgoing!==ownMember({identity:participant,phone:quote.sender}) ||
                    quote.outgoing && privateNumber(auth.state.creds.me.id)!==quote.sender.slice(1))throw Error('unverified participant');
                options.quoted={key:{remoteJid:jid,id:quote.id,participant,fromMe:quote.outgoing},message:{conversation:quote.text}};
            }
            cmd.dispatched=true;
            if(file){
                const at=await sendMedia(current,{...file,id,text},jid);
                if(!selected(jid,token) || !archive.permits(jid,null,at))throw Error('unconfirmed group file');
                emit('group-text',{jid,token,id,author:'我',body:'[附件] '+file.name+(text?'\n'+text:''),at,outgoing:true,submitted:true});
                return;
            }
            const sent=await current.sendMessage(jid,{text},options);
            if(!selected(jid,token) || !archive.permits(jid,null,sent?.messageTimestamp) || sent?.key?.id!==id || sent.key.remoteJid!==jid || sent.key.fromMe!==true)throw Error('unconfirmed group send');
            if(quote){
                const ref=sent.message?.extendedTextMessage?.contextInfo;
                if(ref?.stanzaId!==quote.id || ref.participant!==options.quoted.key.participant ||
                    ref.remoteJid && ref.remoteJid!==jid || ref.quotedMessage?.conversation!==quote.text)throw Error('unconfirmed group quote');
            }
            emit('group-text',{jid,token,id,author:'我',body:text,at:Number(sent.messageTimestamp),outgoing:true,submitted:desktopGroups||undefined});
            return;
        }
        if(cmd.action==='groups-refresh'){
            if(desktopGroups){
                if(typeof cmd.request!=='string' || !/^[a-f0-9]{32}$/.test(cmd.request))throw Error('invalid directory request');
                if(lastDirectoryRequest===cmd.request)return;
                lastDirectoryRequest=cmd.request;
            }
            await syncGroups(true,desktopGroups?cmd.request:undefined);
        }
        if(cmd.action==='watch-groups'){
            const next=readSelection(cmd.groups);
            if(desktopGroups){
                if((groupChat && (cmd.members || cmd.events)) || (next.size && !haveDirectory))throw Error('invalid grant');
                if(groupChat)for(const jid of next.keys())if(!joined.has(jid))next.delete(jid);
                if(readMembers!==(cmd.members===true) || watchEvents!==(cmd.events===true)){
                    profiles?.prune(null,false);
                    if(readMembers!==(cmd.members===true))slots.clear();
                }
                readMembers=cmd.members===true;
                watchEvents=cmd.events===true;
                groupFiles=groupChat && cmd.sendFiles===true;
                if(files)mediaRooms=new Set(cmd.groups.filter(row=>row.media===true).map(row=>row.jid));
            }
            watchSelection=next;
            profiles?.prune(next,cmd.profiles===true && (readMembers || watchEvents));
            files?.recheck();
            history?.recheck();
            reconcile();
            resumeOffline();
        }
    };
    if(history){
        const route=control;
        control=cmd=>cmd.action==='desktop-history' || cmd.action==='desktop-history-cancel'?
            history.command(cmd,current):route(cmd);
    }
    const onNotice=node=>{
        const jid=node.attrs?.from,token=watchSelection.get(jid);
        if(!watchEvents && !profiles?.enabled || !token || !live() || (haveDirectory && !slots.has(jid)))return;
        try{
            for(const event of membershipNotice(node,jid)){
                if(desktopGroups && ownMember(event))continue;
                if(watchEvents || event.kind==='退群')profiles?.observe(jid,token,event);
                if(!watchEvents)continue;
                if(haveDirectory)emit('member-event',{...event,token});
                else if(early.length<8192)early.push({event,token});
                else throw Error('notification buffer full');
            }
        }catch{if(online && watchEvents)emit('member-error',{jid,token,event:desktopGroups||undefined});}
    };
    if(!privateMode && !(desktopGroups && groupChat))current.ws.on('CB:notification,type:w:gp2',onNotice);
    current.ev.on('creds.update',data=>{
        if(!live())return;
        if(desktopConnection && online && data.me && identity!==inboxIdentity(data.me,current.user)){
            fail('session-error');
            return;
        }
        auth.save(data);
        // Pairing can deliver the index key in the first offline batch. Recheck
        // immediately so a pending index need not wait for the retry timer.
        if(desktopPrivate && !awaitingGrant && active() && data.myAppStateKeyId && !archive.ready){
            if(archiveWork)archiveWork=archiveWork.then(syncArchive);
            else void syncArchive();
        }
    });
    current.ev.on('connection.update',async update=>{
        if(stopped || socket!==current)return;
        if(update.isNewLogin){++revision;emit('paired');}
        if(update.qr && !update.isNewLogin){
            const id=++revision;
            const image=await QRCode.toBuffer(update.qr,{width:320,margin:4,errorCorrectionLevel:'M'});
            if(!stopped && socket===current && id===revision)emit('qr',{image:image.toString('base64')});
        }
        if(update.connection==='open'){
            if(online)return;
            if(desktopConnection){
                identity=inboxIdentity(auth.state.creds.me,current.user);
                if(!identity || restore && restore.identity!==identity){fail('session-error');return;}
                if(restore)offlineTimer=setTimeout(()=>{
                    if(!restore || !transportLive())return;
                    if(desktopPrivate)fail('session-error');
                    else resumeOffline();
                },45000).unref();
            }
            ++revision;openedAt=Date.now();
            if(!desktopPrivate)retries=0;
            emit('online',{connectionId});
            online=true;
            if(desktopGroups)return;
            if(desktopPrivate){void syncArchive();return;}
            if(inbox){await syncArchive();if(!transportLive() || !online)return;}
            for(const chat of chats.values())void chat.open();
            if(!privateMode && (targetTitle || allGroups)){void syncGroups();directoryTimer=setInterval(()=>void syncGroups(true),300000);directoryTimer.unref();}
        }
        if(update.connection==='close'){
            finishArchiveAttempt();
            if(desktopPrivate && online){
                if(Date.now()-openedAt>=60000)retries=0;
                if(canSync() && !restore && !awaitingGrant && !historyStop){
                    if(requestPending)queueRecovery(transfer?.partial?'partial':'timeout');
                    else recoverHistory=true; // Catch up after a break even if the prior sync finished.
                }
            }
            clearTimeout(recoveryTimer);
            history?.cancel();
            clearPrivate?.();
            files?.clear();
            contacts?.reset();
            profiles?.close();
            clearTimeout(offlineTimer);
            pending.length=0;
            if(desktopGroups && groupChat && watchSelection.size)restore={identity,rooms:new Set(watchSelection.keys())};
            if(desktopPrivate && (known || discover || chats.size))restore??={identity,known,followCustomers,discover};
            if(desktopGroups)watchSelection.clear();
            if(!privateMode) current.ws.off('CB:notification,type:w:gp2',onNotice);
            clearInterval(directoryTimer);clearTimeout(bootstrapTimer);clearTimeout(responseTimer);clearTimeout(archiveRetry);archive.flush();online=false;for(const chat of chats.values())chat.close();control=undefined;++revision;socket=undefined;
            const code=update.lastDisconnect?.error?.output?.statusCode;
            if(code===DisconnectReason.loggedOut){auth.revoke();fail('revoked');return;}
            if(code===DisconnectReason.connectionReplaced){fail('replaced');return;}
            if([DisconnectReason.badSession,DisconnectReason.multideviceMismatch,DisconnectReason.forbidden].includes(code) && code!=null){fail('session-error');return;}
            // Linked accounts outlive the window and transient network outages.
            if(!auth.state.creds.me?.id && !auth.state.creds.registered && retries>=3){fail('offline');return;}
            retries=Math.min(retries+1,7);
            emit('reconnecting');
            timer=setTimeout(connect,code===DisconnectReason.restartRequired?200:Math.min(60000,1000*2**(retries-1))+Math.floor(Math.random()*500),restore);
        }
    });
}
function readSelection(rows=[]){
    if(!Array.isArray(rows) || rows.length>5000)throw Error('invalid watch list');
    const map=new Map();
    for(const {jid,token} of rows){
        if(typeof jid!=='string' || !/^[0-9]{5,20}(?:-[0-9]{5,20})?@g\.us$/.test(jid) || typeof token!=='string' || !/^[0-9a-f]{32}$/.test(token))throw Error('invalid watch');
        map.set(jid,token);
    }
    return map;
}
input.once('line',async line=>{
    try{
        const settings=JSON.parse(line);
        const {key,target,watchGroups,privateAccounts}=settings;
        desktopGroups=settings.desktopGroups===true;
        watchSelection=readSelection(watchGroups);
        privateMode=Array.isArray(privateAccounts);
        desktopPrivate=settings.desktopPrivate===true;
        if(desktopPrivate && Number.isInteger(settings.privateHistoryWindow) &&
            settings.privateHistoryWindow>0 && settings.privateHistoryWindow<=16)privateHistoryWindow=settings.privateHistoryWindow;
        if(desktopPrivate && (!privateMode || privateAccounts.length || settings.discover || settings.accountHistory || settings.mediaEnabled))
            throw Error('invalid desktop scope');
        groupChat=settings.groupChat===true;
        monitorActions=desktopGroups && !groupChat && settings.monitorActions===true;
        // The minimal socket has no profilePictureUrl. The chats layer adds
        // the SDK's privacy-aware profile query without installing its message receiver.
        if(desktopGroups && !groupChat && !monitorActions)
            monitorSocket=(await import('@whiskeysockets/baileys/lib/Socket/chats.js')).makeChatsSocket;
        allGroups=settings.allGroups===true;pinnedGroup=settings.pinnedGroup??'';
        if(groupChat && (privateMode || !allGroups))throw Error("invalid group scope");
        if(desktopGroups && (!allGroups || watchSelection.size))throw Error('invalid desktop scope');
        if(allGroups && (target || pinnedGroup))throw Error('mixed directory modes');
        if(privateMode && (target || watchSelection.size || allGroups || pinnedGroup))throw Error('mixed scope');
        scopes=privateAccounts??[];
        mediaEnabled=privateMode && settings.mediaEnabled===true;
        discover=privateMode && settings.discover===true;
        accountHistory=privateMode && settings.accountHistory===true;
        input.on('line',async raw=>{
            let id,cmd;
            const handler=control;
            try{
                cmd=JSON.parse(raw);id=cmd.id;
                cmd.dispatched=false;
                if(!handler)throw Error('offline');
                await handler(cmd);
            }catch{
                // dispatched=false proves the message never left this process, so the client may offer a safe resend.
                const dispatched=cmd?.dispatched===true;
                if((desktopGroups || desktopPrivate) && (!handler || handler!==control))return;
                if(groupChat && id)emit('group-send-error',desktopGroups?{id,dispatched,jid:cmd.jid,token:cmd.token}:{id,dispatched});
                else if(privateMode)emit('private-command-error',{id,dispatched});
                else if(desktopGroups && cmd?.action!=='groups-refresh')fail('session-error');
                else emit('directory',{result:'query-error',request:cmd?.request});
            }
        });
        if(target!=null && (typeof target!=='string' || !target.trim() || target.length>180))throw new Error('invalid scope');
        targetTitle=target;
        auth=openAuth(process.cwd(),Buffer.from(key,'base64'));
        if(desktopPrivate){
            const retry=auth.historyRetry();
            // After a process restart, wait for a new all-private grant before
            // scheduling. An old marker outside the retry window is obsolete.
            const age=Date.now()-auth.historyRequested();
            if(Number.isInteger(retry) && retry>=1 && retry<=maxRecoveryAttempts &&
                age>=0 && age<historyCooldown*2**(retry-1)){
                recoveryAttempt=retry-1;
                recoverHistory=true;
            }
        }
    }
    catch{fail('store-error');return;}
    emit('connecting');
    connect();
});
