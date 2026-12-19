import assert from 'node:assert/strict';
import test from 'node:test';
import {spawn} from 'node:child_process';
import {createInterface} from 'node:readline';
import {fileURLToPath} from 'node:url';

// Exercise the shipped router and its real archive, directory and roster parsers.
// Only the fake socket receives test stimuli. It has no network or persistent state.
const socketModule=`
import {EventEmitter} from 'node:events';
import {createHash} from 'node:crypto';
export const proto={HistorySync:{HistorySyncType:{INITIAL_BOOTSTRAP:0,FULL:2,RECENT:3,ON_DEMAND:6}},Message:{PeerDataOperationRequestType:{FULL_HISTORY_SYNC_ON_DEMAND:6}}},DEFAULT_CONNECTION_CONFIG={},Browsers={windows:()=>[]};
export const DisconnectReason={loggedOut:401,connectionReplaced:440,restartRequired:515};
export async function* downloadContentFromMessage(msg){
    if(!msg.sample)throw Error('unexpected download');
    process.stdout.write('MOCK group-download\\n');
    yield Buffer.from(msg.sample);
}
export class USyncQuery {
    withUsernameProtocol(){this.protocol='username';return this}
    withContext(context){this.context=context;return this}
    withUser(user){this.user=user;return this}
}
export class USyncUser {withId(id){this.id=id;return this}}
export default function makeSocket(config){
    const ev=new EventEmitter(),ws=new EventEmitter();
    const jid='123456789@g.us',owner='4242@lid',peer='12025550101@s.whatsapp.net';
    const people=[{jid:owner},{jid:peer,type:'admin'}].map(attrs=>({tag:'participant',attrs}));
    const mark=state=>process.stdout.write('MOCK '+state+'\\n');
    ws.on('CB:ib,,dirty',node=>mark('dirty-'+node.content[0].attrs.type));
    ws.on('CB:ib,,offline_preview',node=>{
        mark('offline-request');
        if(!node.bootstrap)return;
        const me='12025550199@s.whatsapp.net',outside='12025550103@s.whatsapp.net';
        const text=(id,remoteJid=peer)=>({key:{remoteJid,id,fromMe:false},messageTimestamp:1730000000,message:{conversation:id}});
        if(process.env.MOCK_PREVIEW==='key' && !config.shouldIgnoreJid(me))ev.emit('creds.update',{myAppStateKeyId:'granted'});
        if(!config.shouldIgnoreJid(me) && config.shouldSyncHistoryMessage({syncType:3})){
            ev.emit('messaging-history.set',{syncType:3,chats:[],messages:[text('initial')]});
        }
        for(const from of [peer,outside])if(!config.shouldIgnoreJid(from)){
            ev.emit('messages.upsert',{type:'append',messages:[text('offline-'+from,from)]});
        }
        setImmediate(()=>mark('drained'));
    });
    ws.on('CB:receipt',({attrs:{from,id}})=>{
        if(!config.shouldIgnoreJid(from))ev.emit('messages.update',[{key:{remoteJid:from,id,fromMe:true},update:{status:2}}]);
    });
    ws.on('CB:message',({attrs:{from,id,offline}})=>{
        if(config.shouldIgnoreJid(from))return mark('ignored-'+id);
        ev.emit('messages.upsert',{type:offline?'append':'notify',messages:[{
            key:{remoteJid:from,id,participant:peer,fromMe:false},message:{conversation:id},messageTimestamp:1730000000}]});
    });
    let release,delayRoster,delayPhoto,noLabel,history,historyRequest,attempt=0,announce=false,failDirectory=false;
    globalThis.fetch=async(url,options)=>{
        if(url.href!=='https://pps.whatsapp.net/synthetic' || options.redirect!=='error')throw Error('unexpected address');
        mark('profile-download');
        return new Response(Buffer.from('synthetic thumbnail'));
    };
    function trigger(event){
        if(event?.historyResponse){
            const result={fullHistorySyncOnDemandRequestResponse:{requestMetadata:historyRequest,responseCode:event.historyResponse}};
            const protocolMessage={peerDataOperationRequestResponseMessage:{peerDataOperationResult:[result]}};
            ev.emit('messages.upsert',{type:'notify',messages:[{key:{fromMe:true},message:{protocolMessage}}]});
            setImmediate(()=>mark('flushed'));
            return;
        }
        if(event==='fail-directory'){failDirectory=true;mark(event);return;}
        if(event==='backlog'){
            ws.emit('CB:ib,,offline_preview',{});
            ws.emit('CB:message',{attrs:{from:jid,id:'early',offline:true}});
            ws.emit('CB:message',{attrs:{from:jid,id:'live'}});
            ws.emit('CB:receipt',{attrs:{from:jid,id:'sent'}});
            ws.emit('CB:message',{attrs:{from:'987654321@g.us',id:'other'}});
            return;
        }
        if(event==='group-files'){
            const sample=Buffer.from('test attachment');
            const imageMessage={sample,fileLength:sample.length,fileSha256:createHash('sha256').update(sample).digest(),caption:'图片说明'};
            const image=(id,participant=peer,fromMe=false,media=imageMessage)=>({
                key:{remoteJid:jid,id,participant,fromMe},messageTimestamp:1730000000,message:{imageMessage:media}});
            ev.emit('messages.upsert',{type:'notify',messages:[
                image('A','33:2@lid'),image('A'),image('owner',peer,true),image('unknown','38@lid'),
                image('once',peer,false,{...imageMessage,viewOnce:true})
            ]});
            setImmediate(()=>mark('group-files-end'));
            return;
        }
        if(event?.advance){
            globalThis.advanceTimers(event.advance);
            setImmediate(()=>mark('advanced'));
            return;
        }
        if(event==='advance-clock'){
            const next=Date.now()+16000;
            Date.now=()=>next;
            mark('advanced');
            return;
        }
        if(event==='known-private'){
            const other='12025550102@s.whatsapp.net',third='12025550103@s.whatsapp.net';
            const text=(remoteJid,id,remoteJidAlt)=>({key:{remoteJid,id,remoteJidAlt,fromMe:false},
                message:{conversation:'fixture '+id},messageTimestamp:1730000000});
            const media=(remoteJid,id)=>({...text(remoteJid,id),message:{imageMessage:{fileLength:32}}});
            ev.emit('messages.upsert',{type:'notify',messages:[
                text(peer,'first'),text(other,'unknown'),text(third,'third'),text('33:2@lid','mapped'),
                text('34@lid','wrong-mapping',peer),text(peer,'conflict',other),
                media(peer,'photo'),media(other,'hidden-photo')
            ]});
            ev.emit('messages.update',[peer,other,'33@lid','34@lid'].map(remoteJid=>({
                key:{remoteJid,id:'receipt-'+remoteJid.split('@')[0],fromMe:true},update:{status:4}})));
            const scoped=!config.shouldIgnoreJid(peer) && config.shouldIgnoreJid(other) &&
                !config.shouldIgnoreJid('33@lid') && !config.shouldSyncHistoryMessage({syncType:3});
            setImmediate(()=>mark(scoped?'known-end':'invalid-grant'));
            return;
        }
        if(event==='archive-private'){
            ev.emit('chats.update',[{id:peer,archived:true},{id:'12025550102@s.whatsapp.net',archived:true}]);
            mark(event);
            return;
        }
        if(event==='mixed-private'){
            const text=(remoteJid,id,fromMe=false)=>({key:{remoteJid,id,fromMe},
                message:{conversation:'fixture '+id},messageTimestamp:1730000000});
            const other='12025550102@s.whatsapp.net';
            const media={...text(peer,'attachment'),message:{imageMessage:{caption:'hidden',fileLength:32}}};
            ev.emit('messages.upsert',{type:'notify',messages:[text(jid,'group'),text(peer,'now'),media,text(other,'second',true)]});
            ev.emit('messaging-history.set',{syncType:3,chats:[{id:peer,name:'private'}],
                messages:[text(peer,'previous'),text(other,'previousSecond',true),text(jid,'room'),media]});
            setImmediate(()=>mark('mixed-end'));
            return;
        }
        if(event?.upsert || event?.alias || event?.ack || event?.reaction){
            if(event.receipt)ws.emit('CB:receipt',{attrs:{from:event.from,id:event.receipt}});
            if(event.upsert && (!event.from || !config.shouldIgnoreJid(event.from)))
                ev.emit('messages.upsert',{type:event.type??'notify',messages:event.upsert});
            if(event.ack)ev.emit('messages.update',event.ack);
            if(event.reaction)ev.emit('messages.reaction',event.reaction);
            if(event.alias)ev.emit('lid-mapping.update',event.alias);
            setImmediate(()=>mark('flushed'));
            return;
        }
        if(event?.chatHeaders){
            ev.emit(event.update?'chats.update':'chats.upsert',event.chatHeaders);
            setImmediate(()=>mark('flushed'));
            return;
        }
        if(event?.syncType!=null){
            ev.emit('messaging-history.set',{chats:[],messages:[],...event});
            setImmediate(()=>mark('flushed'));
            return;
        }
        if(event==='delay-roster'){delayRoster=true;mark('delayed');return;}
        if(event==='proceed')return release();
        if(event==='fail-archive')return release(false);
        if(event==='archive'){
            ev.emit('chats.update',[{id:jid,archived:true}]);
            mark('archived');
            return;
        }
        if(event==='no-label'){noLabel=true;mark(event);return;}
        if(event==='conflict'){
            ev.emit('contacts.update',[{id:peer,phoneNumber:'12025550102@s.whatsapp.net',notify:'Other'}]);
            mark(event);
            return;
        }
        if(event==='hold-photo'){delayPhoto=true;mark('held');return;}
        if(event==='leave'){
            ws.emit('CB:notification,type:w:gp2',{tag:'notification',attrs:{type:'w:gp2',from:jid,id:'leave',t:'1730000001'},
                content:[{tag:'remove',content:people}]});
            mark('left');
            return;
        }
        if(event==='label'){
            for(const from of [jid,peer,'456789@g.us'])ws.emit('CB:message',{
                attrs:{from,participant:peer,notify:from===jid?'Public name':'Outside',id:'header'},
                get content(){throw Error('must not inspect content')}
            });
            mark('labels-ready');
            return;
        }
        if(event==='contacts'){
            ev.emit('contacts.upsert',[{id:peer,name:'test'}, {id:jid,name:'group'}, {id:'4242@lid',phoneNumber:peer,name:'self'}]);
            mark('contacts-ready');
            return;
        }
        if(event==='history'){
            const ok=config.shouldSyncHistoryMessage(history);
            mark(ok?'accepted':'ignored-history');
            if(ok)ev.emit('messaging-history.set',history);
            return;
        }
        if(event==='reconnect'){
            process.off('message',trigger);
            ev.emit('connection.update',{connection:'close',lastDisconnect:{error:{output:{statusCode:515}}}});
            return;
        }
        if(event==='change'){
            ev.emit('creds.update',{me:{id:'changed'}});
            return;
        }
        if(event==='dirty'){
            for(const type of ['groups','communities','account_sync'])
                ws.emit('CB:ib,,dirty',{content:[{tag:'dirty',attrs:{type}}]});
            return;
        }
        if(event==='invalid'){
            ws.emit('CB:notification,type:w:gp2',{tag:'notification',attrs:{type:'w:gp2',from:jid}});
            return;
        }
        const message=(remoteJid,participant,id)=>({key:{participant,remoteJid,id,fromMe:false},
            message:{conversation:'fixture '+id},messageTimestamp:1730000000});
        ev.emit('messages.upsert',{type:'notify',messages:[
            message(jid,'12025550101:2@s.whatsapp.net','A'),message(jid,'6789@lid','B'),
            message('987654321@g.us',peer,'C'),message(peer,peer,'D'),message(jid,'invalid','E')
        ]});
        ws.emit('CB:notification,type:w:gp2',{tag:'notification',
            attrs:{type:'w:gp2',from:jid,id:'join',t:'1730000000'},content:[{tag:'add',content:people}]});
        setImmediate(()=>mark(config.shouldIgnoreJid(jid)?'ignored':'enabled'));
    }
    process.on('message',trigger);
    setImmediate(()=>{
        if(process.env.MOCK_PREVIEW)ws.emit('CB:ib,,offline_preview',{bootstrap:true});
        ev.emit('connection.update',{connection:'open'});
    });
    return {ev,ws,end(){},signalRepository:{lidMapping:{getLIDForPN:async()=>'33@lid',
        getPNForLID:async jid=>{
            if(jid==='33@lid')return peer;
            if(jid==='38@lid')return null;
            if(jid==='39@lid')return '12025550199@s.whatsapp.net';
            if(jid==='34@lid')return '12025550102@s.whatsapp.net';
            mark('waiting-lid');await new Promise(r=>{release=r});
        }}},
    async executeUSyncQuery(query){
        if(query.user?.id!==peer || query.protocol!=='username' || query.context!=='background')
            throw Error('unscoped contact query');
        mark('username-query');
        return {list:[{id:noLabel?'12025550102@s.whatsapp.net':peer,username:'Public user'}]};
    },
    async profilePictureUrl(target,type){
        if(target!==peer || type!=='preview')throw Error('invalid portrait query');
        mark('profile-query');
        if(delayPhoto)await new Promise(r=>{release=r;});
        return 'https://pps.whatsapp.net/synthetic';
    },
    async resyncAppState(){if(failDirectory)throw Error('directory unavailable');},
    async readMessages(keys){
        mark('read '+JSON.stringify(keys));
        if(keys[0].id==='reject')throw Error('read failed');
        if(keys[0].id==='delayed')await new Promise(r=>{release=r});
    },
    async sendPeerDataOperationMessage({peerDataOperationRequestType,fullHistorySyncOnDemandRequest}){
        const metadata=fullHistorySyncOnDemandRequest?.requestMetadata;
        if(peerDataOperationRequestType!==6 || !metadata?.requestId ||
            !config.shouldSyncHistoryMessage({syncType:6,fullHistorySyncOnDemandRequestMetadata:metadata}))
            mark('invalid-sync-attempt');
        historyRequest=metadata;
        mark('sync-attempt');return 'session'+(++attempt);
    },
    async fetchMessageHistory(count,key,time){
        const session='reply-'+key.id;
        const msg=(remoteJid,id,body,at=1729999999)=>({
            key:{remoteJid,id,participant:peer,fromMe:false},message:{conversation:body},messageTimestamp:at});
        history={syncType:6,peerDataRequestSessionId:session,messages:[
            msg(jid,'A','group'),msg('987654321@g.us','B','wrong room'),msg(peer,'C','private'),
            msg('33@lid','D','lid'),msg(key.remoteJid,key.id,'anchor'),msg(key.remoteJid,'after','after',1730000001),
            msg(key.remoteJid,'space','  '),msg(key.remoteJid,'E','same second',1730000000)
        ]};
        const valid=count===50 && time===1730000000000 && !key.fromMe &&
            (key.remoteJid===peer || key.remoteJid===jid && key.participant===peer);
        mark(valid?'requested':'invalid-request');
        setImmediate(()=>{
            const wrong=config.shouldSyncHistoryMessage({...history,peerDataRequestSessionId:'other'}) ||
                config.shouldSyncHistoryMessage({...history,syncType:7});
            mark(!wrong && !config.shouldIgnoreJid('4242:5@lid')?'scoped':'invalid-scope');
        });
        return session;
    },async query(node){
        if(node.attrs.xmlns==='w:sync:app:state'){
            if(node.attrs.to!=='@s.whatsapp.net')mark('incorrect-archive-jid');
            mark('archive-query');
            if(process.env.MOCK_PREVIEW==='key' && !config.auth.creds.myAppStateKeyId)return {attrs:{type:'error'}};
            if(await new Promise(r=>{release=r})===false)throw Error('archive snapshot unavailable');
            return {attrs:{type:'result'},content:[{tag:'sync',content:[{tag:'collection',attrs:{name:'regular_low',version:'0'}}]}]};
        }
        if(node.attrs.to==='@g.us'){
            mark('directory-query');
            return {content:[{tag:'groups',content:[{tag:'group',attrs:{id:jid,subject:'fixture'}}]}]};
        }
        mark('member-query');
        if(delayRoster)await new Promise(r=>{release=r});
        return {content:[{tag:'group',attrs:{id:jid,size:'2'},content:people}]};
    },async groupSettingUpdate(id,setting){
        if(id!==jid || !['announcement','not_announcement'].includes(setting))throw Error('unknown group operation');
        announce=setting==='announcement';
        mark(setting);
    },async groupMetadata(id){
        return {id,announce};
    },waitForMessage(id){
        return new Promise(resolve=>ws.once('TAG:'+id,resolve));
    },async sendMessage(remoteJid,{text,document,fileName,mimetype,caption,edit,delete:remove,react},{messageId,quoted}){
        if(react){
            mark('react');
            if(config.emitOwnEvents!==false || remoteJid!==peer || react.key.remoteJid!==peer ||
                react.key.id!==(react.key.fromMe?'SELF':'IN'))throw Error('invalid target');
            const attrs={class:'message',id:messageId,from:peer};
            if(react.text==='😢')attrs.error='403';
            ws.emit('TAG:'+messageId,{tag:'ack',attrs});
            if(react.text==='😂')react.key.fromMe=!react.key.fromMe;
            return {key:{id:messageId,remoteJid,fromMe:true},message:{reactionMessage:react}};
        }
        if(edit || remove){
            mark('change');
            const original=edit??remove;
            if(config.emitOwnEvents!==false || remoteJid!==peer || original.remoteJid!==peer ||
                original.fromMe!==true || original.id!=='ORIGINAL' || (edit && !text))throw Error('invalid target');
            const attrs={class:'message',id:messageId,from:peer};
            if(text==='rejected')attrs.error='403';
            if(text==='other')attrs.from='12025550102@s.whatsapp.net';
            if(text==='lid')attrs.from='33@lid';
            ws.emit('TAG:'+messageId,text==='timeout'?undefined:{tag:'ack',attrs});
            const change={key:{...original},type:edit?14:0};
            if(edit)change.editedMessage={extendedTextMessage:{text}};
            if(text==='wrong id')change.key.id='ANOTHER';
            return {key:{id:messageId,remoteJid,fromMe:true},messageTimestamp:1730000000,message:{protocolMessage:change}};
        }
        if(document && document.toString()==='fixture' && remoteJid===jid && !text && fileName==='example.txt' && mimetype==='text/plain'){
            mark('send-file');
            return {key:{id:messageId,remoteJid,fromMe:true},messageTimestamp:1730000000,message:{documentMessage:{caption}}};
        }
        mark('send');
        if(text==='drop')throw Error('uncertain');
        if(quoted && remoteJid===jid){
            const {key,message}=quoted;
            const participant=key.fromMe?'12025550199@s.whatsapp.net':peer;
            if(key.remoteJid!==jid || key.participant!==participant || message.conversation!=='original' ||
                key.id!==(key.fromMe?'SELF':'IN'))throw Error('invalid quote');
            const contextInfo={participant,stanzaId:key.id,quotedMessage:message};
            if(text==='wrong author')contextInfo.participant='1234@lid';
            if(text==='wrong room')contextInfo.remoteJid='987654321@g.us';
            return {key:{id:messageId,remoteJid,fromMe:true},messageTimestamp:1730000000,
                message:{extendedTextMessage:{text,contextInfo:text==='missing'?undefined:contextInfo}}};
        }
        ev.emit('messages.upsert',{type:'notify',messages:[{key:{remoteJid,id:messageId,fromMe:true},
            message:{conversation:text},messageTimestamp:1730000000}]});
        return {key:{id:messageId,remoteJid,fromMe:true},messageTimestamp:1730000000,message:{conversation:text}};
    }};
}
export {makeSocket};`;
const mocks={
    '@whiskeysockets/baileys':socketModule,
    '@whiskeysockets/baileys/lib/Socket/socket.js':"export function makeSocket(){throw Error('monitor requires the SDK profile socket')}",
    '@whiskeysockets/baileys/lib/Socket/chats.js':"export {default as makeChatsSocket} from '@whiskeysockets/baileys'",
    '@whiskeysockets/baileys/lib/Utils/chat-utils.js':"export const extractSyncdPatches=async()=>({regular_low:{patches:[]}}),newLTHashState=()=>({version:0});",
    './auth.mjs':"export const inboxIdentity=me=>me.id,openAuth=()=>{let retry=Number(process.env.MOCK_RETRY),last=retry?Date.now()-60000:0;const creds={me:{id:'12025550199:2@s.whatsapp.net',lid:'4242:3@lid'}};return {archive:()=>[],saveArchive(){},markHistoryRequested(at,n){last=at;retry=n},historyRequested:()=>last,historyRetry:()=>retry,clearHistoryRetry(){retry=0},state:{creds},save(change){Object.assign(creds,change)}}}",
    pino:'export default ()=>({})',qrcode:'export default {}'
};
const hook="import {registerHooks} from 'node:module';const mocks="+JSON.stringify(mocks)+
    ";registerHooks({resolve(id,ctx,next){return Object.hasOwn(mocks,id)?{url:'data:text/javascript,'+encodeURIComponent(mocks[id]),shortCircuit:true}:next(id,ctx)}})";
// Advance the long history timers without sleeping or changing socket I/O.
const timerHook=`
    const {setTimeout:schedule,clearTimeout:cancel}=globalThis;
    let now=Date.now();
    Date.now=()=>now;
    const timers=new Map();
    globalThis.setTimeout=(fn,ms,...args)=>{
        if(ms<30000)return schedule(fn,ms,...args);
        const timer={unref(){return this}};
        timers.set(timer,{at:now+ms,run:()=>fn(...args)});
        return timer;
    };
    globalThis.clearTimeout=t=>{if(!timers.delete(t))cancel(t)};
    globalThis.advanceTimers=ms=>{
        now+=ms;
        for(const [timer,task] of [...timers])if(task.at<=now && timers.delete(timer))task.run();
    };
`;
const jid='123456789@g.us',token='a'.repeat(32);
async function run(t,groupChat,monitorActions=false,{preview=false,archive='ready',privateHistoryWindow=0,clock=false,retry=0}={}){
    const processArgs=['--import','data:text/javascript,'+encodeURIComponent(hook+(clock?';'+timerHook:'')),fileURLToPath(new URL('./login.mjs',import.meta.url))];
    const child=spawn(process.execPath,processArgs,{stdio:['pipe','pipe','ignore','ipc'],
        env:{...process.env,MOCK_RETRY:retry,MOCK_PREVIEW:preview||''}});
    t.after(()=>child.kill());
    const lines=createInterface({input:child.stdout})[Symbol.asyncIterator]();
    let connectionId,sequence=0;
    const packets=[],calls=[];
    const write=fields=>child.stdin.write(JSON.stringify({connectionId,...fields})+'\n');
    async function until(state,...alternatives){
        for(;;){
            const {value:line,done}=await lines.next();
            assert(!done,'exited waiting for '+state);
            if(line.startsWith('MOCK ')){
                calls.push(line.slice(5));
                if(line.slice(5)===state)return;
                continue;
            }
            const item=JSON.parse(line.slice(5));
            if(item.state==='online')connectionId=item.connectionId;
            if(connectionId)assert.equal(item.connectionId,connectionId);
            if(item.state==='session-error' && state!==item.state)assert.fail('unexpected session error');
            packets.push(item);
            if(item.state===state || alternatives.includes(item.state))return item;
        }
    }
    async function directory(){
        const request=(++sequence).toString(16).padStart(32,'0');
        write({action:'groups-refresh',request});
        const result=await until('directory');
        assert.equal(result.request,request);
        assert.deepEqual(result.groups,[{id:jid,title:'fixture'}]);
    }
    const watch=(groups,members=false,events=false)=>write({action:'watch-groups',groups,members,events});
    const send=(id,text='hello')=>write({action:'group-send',token,id:id.repeat(32),jid,text});
    const key=Buffer.alloc(32).toString('base64');
    const privateMode=groupChat==='private';
    write(privateMode?{key,desktopPrivate:true,privateAccounts:[],privateHistoryWindow}:{key,desktopGroups:true,groupChat,allGroups:true,monitorActions});
    const identity=await until('online');
    if(privateMode){
        await until('archive-query');
        assert.ok(!calls.includes('incorrect-archive-jid'),'archive snapshot must use the Baileys server JID');
        if(preview==='key')await until('archive-wait');
        else if(archive==='failed'){
            child.send('fail-archive');
            await until('archive-wait');
        }else if(archive==='ready'){
            child.send('proceed');
            await until('archive-ready');
        }
    }else{
        await directory();
        assert.deepEqual(calls,['directory-query']);
    }
    return {until,identity,calls,packets,watch,send,directory,write,simulate:signal=>child.send(signal)};
}

test('group media requires a current watch, mapped sender and per-file approval',{timeout:10000},async t=>{
    const {until,calls,packets,watch,write,simulate,directory}=await run(t,true);
    watch([{jid,token}]);
    await until('archive-query');simulate('proceed');await until('archive-ready');
    async function files(){
        simulate('group-files');await until('group-files-end');
        return packets.filter(p=>p.state==='group-media-offer');
    }
    assert.equal((await files()).length,0);
    watch([{jid,token,media:true}]);await directory();
    const initial=await files();
    assert.equal(initial.length,1);
    assert.equal(initial[0].author,'12025550101@s.whatsapp.net');
    const approve=offer=>write({action:'group-media-fetch',allow:true,request:offer.request});
    watch([{jid,token:'b'.repeat(32),media:true}]);
    approve(initial[0]);await directory();
    assert(!calls.includes('group-download'));
    const offers=await files();
    assert.equal(offers.length,2);
    approve(offers[1]);
    const result=await until('group-media');
    assert.equal(result.token,'b'.repeat(32));
    assert.equal(result.caption,'图片说明');
    assert.equal(Buffer.from(result.data,'base64').toString(),'test attachment');
    assert.equal(calls.filter(c=>c==='group-download').length,1);
});

test('desktop seat waits for selection, rejects a revoked pending send, emits no member data and resets on reconnect',{timeout:15000},async t=>{
    const {until,identity,calls,packets,watch,send,directory,write,simulate}=await run(t,true);
    write({action:'groups-refresh',request:packets.at(-1).request});
    watch([{jid,token}]);
    await until('archive-query');
    send('A');
    watch([]);
    await directory();
    simulate('proceed');
    const refused=await until('group-send-error');
    assert.equal(refused.dispatched,false);
    assert(!calls.includes('send'));
    watch([{jid,token}]);
    send('B');send('B');
    assert.equal((await until('group-text')).submitted,true);
    send('C','drop');
    assert.equal((await until('group-send-error')).dispatched,true);
    simulate('pulse');
    await until('enabled');
    assert.equal(calls.filter(s=>s==='send').length,2);
    assert.equal(packets.filter(x=>x.state==='group-text' && x.outgoing).length,1);
    assert.deepEqual(packets.filter(x=>x.state==='group-text' && !x.outgoing).map(x=>x.author),
        ['12025550101@s.whatsapp.net','6789@lid']);
    assert(!calls.includes('member-query'));
    assert(!packets.some(x=>x.state==='member-event'));
    simulate('reconnect');
    assert.notEqual((await until('online')).connectionId,identity.connectionId);
    write({action:'watch-groups',connectionId:identity.connectionId,groups:[{jid,token}]});
    send('D');
    assert.equal((await until('group-send-error')).dispatched,false);
    simulate('pulse');
    await until('ignored');
    assert.equal(calls.filter(s=>s==='directory-query').length,2);
    simulate('dirty');
    await until('dirty-account_sync');
    assert(!calls.includes('dirty-groups') && !calls.includes('dirty-communities'));
});

test('reconnecting waits for the current group grant before draining the offline batch',{timeout:10000},async t=>{
    const {until,identity,calls,packets,watch,directory,write,simulate}=await run(t,true);
    watch([{jid,token}]);
    await until('archive-query');simulate('proceed');await until('archive-ready');
    simulate('reconnect');
    const online=await until('online');
    simulate('backlog');await until('ignored-other');
    write({action:'watch-groups',connectionId:identity.connectionId,groups:[{jid,token}]});
    await directory();
    assert(!calls.includes('offline-request'));
    assert(!packets.some(p=>p.state==='group-text'));
    const fresh='c'.repeat(32);
    watch([{jid,token:fresh}]);
    await until('archive-query');simulate('proceed');await until('archive-ready');
    await directory();
    const received=()=>packets.filter(p=>p.state==='group-text');
    assert.deepEqual(received().map(p=>[p.id,p.notify,p.token,p.connectionId]),
        ['early','live'].map(id=>[id,true,fresh,online.connectionId]));
    assert.deepEqual(packets.filter(p=>p.state==='desktop-ack').map(p=>[p.id,p.ack,p.token]),[['sent',1,fresh]]);
    simulate('reconnect');await until('online');
    simulate('backlog');await until('ignored-other');
    await directory();watch([]);await directory();
    assert.equal(calls.filter(s=>s==='offline-request').length,2);
    assert.equal(received().length,2);
});

test('group replies require a verified participant and a matching quote in the send result',{timeout:10000},async t=>{
    const {until,calls,write,simulate}=await run(t,true);
    write({action:'watch-groups',groups:[{jid,token}],sendFiles:true});
    await until('archive-query');simulate('proceed');await until('archive-ready');
    const incoming={id:'IN',outgoing:false,sender:'+12025550101',text:'original'};
    const mine={...incoming,id:'SELF',outgoing:true,sender:'+12025550199'};
    let sequence=0;
    const send=(quote,text='reply',file)=>write({action:'group-send',id:String(++sequence).padStart(32,'0'),jid,token,text,file,quote});
    for(const quote of [incoming,mine]){
        send(quote);
        assert.equal((await until('group-text')).submitted,true);
    }
    for(const bad of [{outgoing:true},{sender:mine.sender},{sender:'1234@lid'},{id:'other@g.us'},{text:''}]){
        send({...incoming,...bad});
        assert.equal((await until('group-send-error')).dispatched,false);
    }
    send(incoming,'caption',{name:'file.txt'});
    assert.equal((await until('group-send-error')).dispatched,false);
    for(const text of ['wrong author','wrong room','missing']){
        send(incoming,text);
        assert.equal((await until('group-send-error')).dispatched,true);
    }
    assert.equal(calls.filter(c=>c==='send').length,5);
});

test('group attachments require a separate grant and allow one confirmed caption',{timeout:15000},async t=>{
    const {until,calls,packets,watch,write,simulate}=await run(t,true);
    const file={kind:'document',name:'example.txt',mime:'text/plain',data:Buffer.from('fixture').toString('base64')};
    const send=(id,text='')=>write({action:'group-send',id:id.repeat(32),jid,token,text,file});
    watch([{jid,token}]);
    await until('archive-query');
    simulate('proceed');
    await until('archive-ready');
    send('A');
    assert.equal((await until('group-send-error')).dispatched,false);
    write({action:'watch-groups',groups:[{jid,token}],sendFiles:true});
    send('B','x'.repeat(1025));
    assert.equal((await until('group-send-error')).dispatched,false);
    send('E','说明');
    assert.equal((await until('group-text')).body,'[附件] example.txt\n说明');
    send('C');send('C');
    const response=await until('group-text');
    assert.equal(response.body,'[附件] example.txt');
    assert.equal(response.id,'C'.repeat(32));
    assert.equal(response.submitted,true);
    simulate('archive');
    await until('archived');
    send('D');
    assert.equal((await until('group-send-error')).dispatched,false);
    assert.deepEqual(calls.filter(s=>s.startsWith('send')),['send-file','send-file']);
    assert(!JSON.stringify(packets).includes(file.data));
});

test('desktop monitor has separate roster and change grants and never emits conversation content',{timeout:15000},async t=>{
    const {until,calls,packets,watch,directory,simulate}=await run(t,false);
    watch([{jid,token}],false,true);
    await directory();
    simulate('invalid');
    assert.equal((await until('member-error')).event,true);
    simulate('pulse');
    await until('enabled');
    assert(!calls.includes('member-query'));
    const next='f'.repeat(32);
    watch([{jid,token:next}],true,false);
    const roster=await until('roster');
    assert.equal(roster.token,next);
    assert.equal(roster.complete,false);
    assert.deepEqual(roster.people,[{identity:'12025550101@s.whatsapp.net',phone:'+12025550101',role:'admin'}]);
    await directory();
    simulate('pulse');
    await until('enabled');
    assert.equal(calls.filter(s=>s==='member-query').length,1);
    assert(!calls.includes('archive-query'));
    assert.deepEqual(packets.filter(x=>x.state==='member-event').map(x=>[x.token,x.phone]),[[token,'+12025550101']]);
    assert(!packets.some(x=>x.state==='group-speech'||x.state==='group-text'));
});

const profile={action:'group-profile',jid,token,request:'1'.repeat(32),
    identity:'12025550101@s.whatsapp.net',phone:'+12025550101',name:true,photo:true};

test('monitor profile requests require a current watch, grant and the exact roster identity',{timeout:10000},async t=>{
    const {write,until,packets,calls,simulate}=await run(t,false);
    const grant={action:'watch-groups',groups:[{jid,token}],members:true};
    write(grant);
    await until('roster');
    write(profile);
    assert.equal((await until('group-profile')).result,'unavailable');
    const next='e'.repeat(32);
    write({...grant,groups:[{jid,token:next}],profiles:true});
    const roster=await until('roster');
    assert(!roster.people[0].photo);
    const ask=async fields=>{
        write({...profile,token:next,...fields});
        return until('group-profile');
    };
    for(const fields of [{name:undefined},{photo:undefined},{phone:'+12025550102'},{identity:'33@lid'},{identity:'4242@lid',phone:'+12025550199'}])
        assert.equal((await ask(fields)).result,'unavailable');
    assert(!calls.includes('username-query') && !calls.includes('profile-query'));
    const card=await ask({});
    assert.equal(card.name,'Public user');
    assert.equal(card.data,Buffer.from('synthetic thumbnail').toString('base64'));
    assert.equal(card.result,'ok');
    assert.equal(card.token,next);
    assert(!JSON.stringify(packets).includes('pps.whatsapp.net'));
    simulate('contacts');await until('contacts-ready');
    const saved=await ask({photo:false});
    assert.equal(saved.name,'test');
    assert.equal(saved.data,'');
    simulate('label');await until('labels-ready');
    assert.equal((await ask({photo:false})).name,'Public name');
    assert.equal((await ask({photo:false,name:false})).name,'');
    assert.equal(calls.filter(c=>c==='username-query').length,1);
    assert.equal(calls.filter(c=>c==='profile-query').length,1);
    assert(!packets.some(p=>p.body || p.text || p.state==='group-speech' || p.state==='group-text'));
    simulate('leave');await until('left');
    assert.equal((await ask({})).result,'unavailable');
    assert(!packets.some(p=>p.state==='member-event'));
});

test('a missing name can be supplied once by the same active member, never after a conflict or revoke',{timeout:15000},async t=>{
    const {write,until,simulate,packets,directory}=await run(t,false);
    const names=()=>packets.filter(p=>p.state==='group-profile-name');
    simulate('no-label');await until('no-label');
    for(const [i,source] of ['label','contacts','conflict','leave','cancel','new-token','unwatch','no-request','photo-only'].entries()){
        const watch=String(i+1).repeat(32);
        const grant={action:'watch-groups',groups:[{jid,token:watch}],members:true,profiles:true};
        const command={...profile,token:watch,photo:false,name:source!=='photo-only'};
        const before=names().length;
        write(grant);await until('roster');
        if(source!=='no-request'){
            write(command);
            const response=await until('group-profile');
            assert.equal(response.result,'ok');
            assert.equal(response.name,'');
        }
        if(source==='conflict'){simulate('conflict');await until('conflict');}
        if(source==='leave'){simulate('leave');await until('left');}
        if(source==='cancel'){write({...command,cancel:true});await directory();}
        if(source==='unwatch'){write({...grant,groups:[]});await directory();}
        if(source==='new-token'){write({...grant,groups:[{jid,token}]});await until('roster');}
        if(source==='contacts'){simulate('contacts');await until('contacts-ready');}
        simulate('label');await until('labels-ready');
        simulate('label');await until('labels-ready');
        if(source==='contacts' || source==='label'){
            const row=names().at(-1);
            assert.equal(names().length,before+1);
            assert.equal(row.name,source==='contacts'?'test':'Public name');
            assert.equal(row.jid,jid);
            assert.equal(row.token,watch);
            assert.equal(row.identity,profile.identity);
            assert.equal(row.phone,profile.phone);
            assert(!('body' in row || 'text' in row || 'data' in row));
        }else assert.equal(names().length,before,source);
    }
});

test('join alone may authorize a profile, a cancellation or unwatch cannot deliver a late photo',{timeout:10000},async t=>{
    const {write,until,simulate,calls,packets,directory}=await run(t,false);
    write({action:'watch-groups',groups:[{jid,token}],events:true,profiles:true});
    await directory();
    write(profile);
    assert.equal((await until('group-profile')).result,'unavailable');
    simulate('pulse');await until('member-event');
    simulate('hold-photo');await until('held');
    for(const [i,stop] of [{...profile,cancel:true},{action:'watch-groups',groups:[]}].entries()){
        const request=String(i+3).repeat(32);
        write({...profile,request,name:false});
        await until('profile-query');
        write({...stop,request});
        await directory();
        simulate('proceed');simulate('pulse');await until(i?'ignored':'enabled');
        await directory();
        assert(!packets.some(p=>p.state==='group-profile' && p.request===request));
    }
    assert(!calls.some(c=>['member-query','profile-download','username-query'].includes(c)));
});

test('monitor actions require opt-in and a joined group, never repeat a send or expose group content',{timeout:15000},async t=>{
    const request={action:'monitor-action',jid,operation:'send',id:'B'.repeat(32),text:'fixture'};
    const readOnly=await run(t,false);
    readOnly.write(request);
    assert.equal((await readOnly.until('monitor-result')).dispatched,false);
    const {write,until,calls,packets}=await run(t,false,true);
    write({...request,jid:'987654321@g.us'});
    assert.equal((await until('monitor-result')).dispatched,false);
    write(request);
    assert.equal((await until('monitor-result')).ok,true);
    write(request);
    for(const [key,operation] of [['C','admins'],['D','all']]){
        write({...request,id:key.repeat(32),operation,text:''});
        assert.equal((await until('monitor-result')).ok,true);
    }
    write({...request,id:'E'.repeat(32),text:'drop'});
    const unknown=await until('monitor-result');
    assert(unknown.dispatched && !unknown.ok);
    assert.deepEqual(calls,['directory-query','send','announcement','not_announcement','send']);
    assert(!packets.some(row=>row.body || row.text || row.state==='group-text'));
});

test('revocation discards a pending roster and subsequent membership events',{timeout:15000},async t=>{
    const {until,packets,watch,simulate,directory}=await run(t,false);
    simulate('delay-roster');
    await until('delayed');
    watch([{jid,token}],true,true);
    await until('member-query');
    watch([]);
    await directory();
    simulate('proceed');
    simulate('pulse');
    await until('ignored');
    assert(!packets.some(x=>x.state==='roster' || x.state==='member-event'));
});

test('identity replacement during an archive check cannot reach sendMessage',{timeout:15000},async t=>{
    const {until,calls,watch,send,simulate,directory}=await run(t,true);
    watch([{jid,token}]);
    await until('archive-query');
    send('A');
    await directory();
    simulate('change');
    await until('session-error');
    assert(!calls.includes('send'));
});

const anchor={key:'seed',at:1730000000,outgoing:false,author:'12025550101@s.whatsapp.net'};
const request='b'.repeat(32);
const page={action:'desktop-history',request,jid,token,anchor};

test('group history requires the current grant, exact peer session and archive state',{timeout:10000},async t=>{
    const {until,packets,watch,simulate,write,directory,calls}=await run(t,true);
    write(page);
    assert.equal((await until('desktop-history')).result,'unavailable');
    assert(!calls.includes('requested'));
    watch([{jid,token}]);
    await until('archive-query');
    simulate('proceed');
    await until('archive-ready');
    write({...page,connectionId:'stale'});
    write({...page,token:'d'.repeat(32)});
    assert.equal((await until('desktop-history')).result,'unavailable');
    assert(!calls.includes('requested'));
    write(page);
    await until('scoped');
    simulate('history');
    const result=await until('desktop-history');
    assert.equal(result.request,request);
    assert.equal(result.token,token);
    assert.equal(result.jid,jid);
    assert.equal(result.result,'returned');
    assert.deepEqual(result.texts.map(m=>[m.id,m.body,m.author]),[['A','group',anchor.author],['E','same second',anchor.author]]);
    simulate('history');
    await until('ignored-history');
    write({...page,request:'f'.repeat(32),anchor:{...anchor,key:'second'}});
    await until('scoped');
    watch([]);
    await directory();
    simulate('history');
    await until('ignored-history');
    watch([{jid,token}]);
    write({...page,request:'e'.repeat(32),anchor:{...anchor,key:'third'}});
    await until('scoped');
    simulate('archive');
    await until('archived');
    simulate('history');
    await until('ignored-history');
    assert.equal(packets.filter(p=>p.texts?.length).length,1);
    assert(!packets.some(p=>p.state==='group-text' || p.state==='private-text'));
});

test('desktop private history cancels immediately and never enters automatic account replay',{timeout:10000},async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    const phone='+12025550101';
    const job={action:'desktop-history',request,phone,anchor};
    write(job);
    assert.equal((await until('desktop-history')).result,'unavailable');
    write({action:'sync-settings',directory:true,discover:true,automatic:true});
    write(job);
    await until('scoped');
    write({action:'desktop-history-cancel',request});
    write({...job,anchor:{...anchor,key:'another'},request:'f'.repeat(32)});
    await until('scoped');
    simulate('history');
    const result=await until('desktop-history');
    assert.equal(result.phone,phone);
    assert.equal(result.result,'returned');
    assert.deepEqual(result.texts.map(m=>m.id),['C','D','E']);
    simulate('history');
    await until('ignored-history');
    assert(!packets.some(p=>p.state==='private-batch' || p.state==='private-text' || p.state==='group-text'));
});

test('only the active all-private grant exposes the in-memory address book',{timeout:10000},async t=>{
    const {until,write,simulate,packets,calls}=await run(t,'private');
    const ask={action:'desktop-book',request,offset:0};
    simulate('contacts');
    await until('contacts-ready');
    write(ask);
    assert.equal((await until('desktop-book')).result,'unavailable');
    write({action:'sync-settings',directory:true,discover:true,automatic:true});
    write(ask);
    assert.deepEqual((await until('desktop-book')).rows,[]);
    simulate('contacts');
    await until('contacts-ready');
    write(ask);
    const page=await until('desktop-book');
    assert.equal(page.request,request);
    assert.deepEqual(page.rows,[{phone:'+12025550101',uid:anchor.author,name:'test',pushname:''}]);
    write({action:'sync-settings',directory:false,discover:false});
    write(ask);
    assert.equal((await until('desktop-book')).result,'unavailable');
    assert(!calls.includes('requested') && !calls.includes('send'));
    assert(!packets.some(p=>p.state==='private-batch' || p.state==='group-text'));
});

const allPrivate={action:'sync-settings',directory:true,discover:true,automatic:true};
const readBook={action:'desktop-book',request,offset:0};
const archiveRows=packets=>packets.flatMap(p=>p.state==='private-text'?[p]:p.texts??[]);

const directPeer='12025550101@s.whatsapp.net';
const privateRow=(id,remoteJid=directPeer,remoteJidAlt)=>({
    key:{remoteJid,remoteJidAlt,id,fromMe:false},messageTimestamp:1730000000,message:{conversation:id}
});

test('a pending archive snapshot does not block an approved all-private history request or live messages',{timeout:5000},async t=>{
    const {until,write,simulate,packets,calls}=await run(t,'private',false,{archive:'pending'});
    const send=async event=>{simulate(event);await until('flushed');};
    write({...allPrivate,initialSync:true,includeArchived:true});
    await until('sync-attempt');
    await send({upsert:[privateRow('live'),privateRow('group',jid),privateRow('self','12025550199@s.whatsapp.net')]});
    simulate('archive-private');await until('archive-private');
    const unclassified='12025550103@s.whatsapp.net';
    await send({syncType:6,peerDataRequestSessionId:'session1',progress:100,
        chats:[{id:unclassified,name:'private contact name'}],messages:[
            privateRow('history',unclassified),privateRow('blocked-until-verified'),
            privateRow('history-group',jid),privateRow('history-self','39@lid')
        ]});
    assert.ok(packets.some(p=>p.state==='archive-limited'));
    assert.ok(!packets.some(p=>p.state==='archive-ready'));
    write(readBook);assert.equal((await until('desktop-book')).result,'unavailable');
    const contact={action:'desktop-contact',request,phone:'+12025550103',photo:false};
    write(contact);
    const hidden=await until('desktop-contact');
    assert.equal(hidden.result,'unavailable');
    assert.ok(!hidden.data && !hidden.name && !hidden.pushname);
    assert.ok(!JSON.stringify(packets).includes('private contact name'));
    assert.deepEqual(archiveRows(packets).map(p=>[p.key,!!p.notify]),[['live',true],['history',false]]);
    assert.ok(!archiveRows(packets).some(p=>p.archived));
    assert.deepEqual(packets.filter(p=>p.state==='private-sync').map(p=>p.result),['requested','received']);
    // Complete the snapshot after the short duplicate-request guard has expired.
    simulate('advance-clock');await until('advanced');
    simulate('proceed');await until('archive-ready');
    write(contact);assert.equal((await until('desktop-contact')).result,'ok');
    await send({upsert:[privateRow('after')]});
    const last=archiveRows(packets).at(-1);
    assert.equal(last.key,'after');
    assert.equal(last.archived,true);
    assert.ok(!calls.includes('invalid-sync-attempt'));
    assert.equal(calls.filter(x=>x==='sync-attempt').length,1);
});

test('failed archive lookup permits only approved CRM peers, receipts and replies on the current socket',{timeout:5000},async t=>{
    const {until,write,simulate,packets,calls,identity}=await run(t,'private',false,{archive:'failed'});
    const phone='+12025550101',other='12025550102@s.whatsapp.net';
    const scope={action:'sync-settings',known:[phone],followCustomers:true,includeArchived:true};
    const send=async event=>{simulate(event);await until('flushed');};
    const ack=(id,remoteJid)=>({key:{remoteJid,id,fromMe:true},update:{status:4}});
    const reply={action:'send',phone,id:'B'.repeat(32),text:'reply'};
    write(scope);await until('archive-limited');
    await send({upsert:[privateRow('live'),privateRow('mapped','33:2@lid'),
        privateRow('conflict','34@lid',directPeer),privateRow('bad-peer',directPeer,other),
        privateRow('group',jid),privateRow('own','12025550199@s.whatsapp.net')],
        ack:[ack('ok',directPeer),ack('mapped-ack','33@lid')]});
    assert.deepEqual(archiveRows(packets).map(p=>[p.key,p.phone]),[['live',phone],['mapped',phone]]);
    assert.deepEqual(packets.filter(p=>p.state==='desktop-ack').map(p=>p.id),['ok','mapped-ack']);
    write({action:'add',phone});
    write(reply);
    assert.equal((await until('private-sent')).id,reply.id);
    assert.ok(archiveRows(packets).some(p=>p.key===reply.id && p.outgoing && p.phone===phone));
    assert.ok(!packets.some(p=>p.archived));
    await send({upsert:[privateRow('outside',other)],ack:[ack('outside-ack',other)]});
    const check=packets.filter(p=>p.state==='customer-refresh').at(-1);
    assert.ok(check);
    write({action:'customer-checked',request:check.request});
    write({...scope,known:[]});write(readBook);await until('desktop-book');
    await send({upsert:[privateRow('excluded')]});
    write({...reply,id:'C'.repeat(32)});
    assert.equal((await until('private-command-error')).dispatched,false);
    assert.equal(calls.filter(x=>x==='send').length,1);
    assert.ok(!JSON.stringify(packets).includes('outside') && !JSON.stringify(packets).includes('excluded'));
    assert.ok(!calls.includes('requested') && !calls.includes('sync-attempt'));

    simulate('reconnect');await until('online');await until('archive-query');
    const start=packets.length;
    write({...scope,connectionId:identity.connectionId});write(readBook);await until('desktop-book');
    assert.ok(!packets.slice(start).some(p=>p.state==='archive-limited'));
    write({...scope,known:['+12025550102']});await until('archive-limited');
    await send({upsert:[privateRow('renewed',other),privateRow('expired-grant')]});
    assert.deepEqual(archiveRows(packets.slice(start)).map(p=>p.key),['renewed']);
    simulate('change');await until('session-error');
    assert.ok(!calls.includes('sync-attempt'));
});

test('a failed snapshot still blocks unclassified private data without archive consent',{timeout:5000},async t=>{
    const {until,write,simulate,packets,calls}=await run(t,'private',false,{archive:'failed'});
    write({...allPrivate,initialSync:true,includeArchived:false});
    write(readBook);await until('desktop-book');
    simulate({upsert:[privateRow('unknown')],from:directPeer,receipt:'hidden'});await until('flushed');
    assert.deepEqual(archiveRows(packets),[]);
    assert.ok(!packets.some(p=>['archive-ready','archive-limited','desktop-ack'].includes(p.state)));
    assert.ok(!calls.includes('sync-attempt'));
});

test('withdrawing archive consent on a CRM refresh stops unclassified messages until verification',{timeout:5000},async t=>{
    const {until,write,simulate,packets}=await run(t,'private',false,{archive:'failed'});
    const scope={action:'sync-settings',known:['+12025550101'],followCustomers:true};
    write({...scope,includeArchived:true});await until('archive-limited');
    simulate({upsert:[privateRow('allowed')]});await until('flushed');
    write({...scope,includeArchived:false});write(readBook);await until('desktop-book');
    simulate({upsert:[privateRow('after-withdrawal')]});await until('flushed');
    assert.deepEqual(archiveRows(packets).map(p=>p.key),['allowed']);
    assert.equal(packets.filter(p=>p.state.startsWith('archive-')).at(-1).state,'archive-wait');
});

test('a late archive failure does not interrupt or broaden a single-number grant',{timeout:5000},async t=>{
    const {until,write,simulate,packets,calls}=await run(t,'private',false,{archive:'pending'});
    write({action:'add',phone:'+12025550101',includeArchived:true});
    await until('archive-limited');
    simulate('fail-archive');
    simulate({upsert:[privateRow('peer'),privateRow('outside','12025550102@s.whatsapp.net')]});
    await until('flushed');
    assert.deepEqual(archiveRows(packets).map(p=>p.key),['peer']);
    assert.ok(!packets.some(p=>p.state==='archive-wait' || p.state==='archive-ready'));
    assert.ok(!calls.includes('sync-attempt'));
});

for(const includeArchived of [true,false])test('a restored conversation can send after renewed approval with '+
    (includeArchived?'a pending archive lookup':'a verified non-archived peer'),{timeout:5000},async t=>{
    const {until,write,simulate,calls,packets}=await run(t,'private');
    const phone='+12025550101',grant={action:'add',phone,includeArchived};
    write(grant);write(readBook);await until('desktop-book');
    simulate('reconnect');await until('online');await until('archive-query');
    const start=packets.length;
    if(!includeArchived){simulate('proceed');await until('archive-ready');}
    write(readBook);await until('desktop-book');
    assert.ok(!packets.slice(start).some(p=>p.state==='private-history'));
    write(grant);
    if(includeArchived)await until('archive-limited');
    const id='E'.repeat(32);
    write({action:'send',phone,id,text:'after reconnect'});
    const response=await until('private-sent','private-command-error');
    assert.equal(response.state,'private-sent');
    assert.equal(response.id,id);
    assert.equal(calls.filter(x=>x==='send').length,1);
    assert.ok(!calls.includes('sync-attempt'));
});

test('phone echoes use the recipient for live, reconnect and history messages',{timeout:10000},async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    const phone='+12025550101',peer='12025550101@s.whatsapp.net',other='12025550102@s.whatsapp.net';
    const me='12025550199:2@s.whatsapp.net',lid='33@lid';
    const echo=(id,remoteJid=lid,remoteJidAlt=me)=>({key:{id,remoteJid,remoteJidAlt,fromMe:true},
        messageTimestamp:1730000000,message:{conversation:id}});
    const send=async event=>{simulate(event);await until('flushed');};
    const grant=async settings=>{write(settings);write(readBook);await until('desktop-book');};
    await send({from:me,upsert:[echo('before')]});
    write({action:'media-setting',enabled:true});
    await grant({action:'sync-settings',known:[phone]});
    const image={...echo('photo'),message:{imageMessage:{caption:'phone',fileLength:32}}};
    await send({from:me,upsert:[echo('live',peer,'4242@lid'),echo('unknown',other),echo('conflict',lid,other)]});
    await send({from:'4242@lid',upsert:[echo('mapped'),image]});
    assert.deepEqual(packets.filter(p=>p.state==='private-media-offer').map(p=>[p.phone,p.outgoing]),[[phone,true]]);
    simulate('reconnect');
    await until('online');await until('archive-query');simulate('proceed');await until('archive-ready');
    await send({from:me,upsert:[echo('stale')]});
    await grant(allPrivate);
    const invalid=echo('owner-in-cache','39@lid');
    await send({from:'4242@lid',type:'append',upsert:[echo('offline'),invalid,echo('late','38:1@lid')]});
    assert(!archiveRows(packets).some(p=>p.key==='late'));
    await send({alias:{lid:'38@lid',pn:other}});
    await send({syncType:3,lidPnMappings:[{lid,pn:peer}],messages:[echo('history'),invalid]});
    assert.deepEqual(archiveRows(packets).map(p=>[p.key,p.phone,p.outgoing,!!p.notify]),[
        ['live',phone,true,true],['mapped',phone,true,true],['offline',phone,true,true],
        ['late','+12025550102',true,true],['history',phone,true,false]]);
});

test('customer-center scope follows enrollment and exclusion on the same connection',async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    const phone='+12025550101',from='12025550101@s.whatsapp.net';
    for(const key of ['before','linked','excluded']){
        write({action:'sync-settings',known:key==='linked'?[phone]:[],followCustomers:true});
        write(readBook);
        assert.equal((await until('desktop-book')).result,'unavailable');
        simulate({from,upsert:[{key:{remoteJid:from,id:key,fromMe:false},messageTimestamp:1730000000,message:{conversation:key}}]});
        await until('flushed');
    }
    assert.deepEqual(archiveRows(packets).map(p=>p.key),['linked']);
});

test('a first customer message checks a stale list without blocking known peers or disclosing unknown contacts',{timeout:8000},async t=>{
    const {until,write,simulate,packets,calls}=await run(t,'private');
    const a='12025550101',b='12025550102',peer=a+'@s.whatsapp.net';
    const settings={action:'sync-settings',known:['+'+b],followCustomers:true};
    const text=(id,remoteJid=peer)=>({key:{remoteJid,id,fromMe:false},messageTimestamp:1730000000,message:{conversation:id}});
    const send=async (from,...upsert)=>{simulate({from,upsert});await until('flushed');};
    const barrier=async()=>{write(readBook);await until('desktop-book');};
    write({action:'media-setting',enabled:true});
    write(settings);await barrier();
    await send(peer,text('first'),text('existing',b+'@s.whatsapp.net'));
    await send(peer,{...text('file'),message:{imageMessage:{fileLength:32}}});
    simulate({from:peer,upsert:[],receipt:'early'});
    await until('flushed');
    const checks=packets.filter(p=>p.state==='customer-refresh');
    assert.equal(checks.length,1);
    const {request}=checks[0];
    assert.match(request,/^[a-f0-9-]{36}$/);
    assert(!JSON.stringify(checks).includes(a) && !JSON.stringify(checks).includes('first'));
    assert.deepEqual(archiveRows(packets).map(r=>r.key),['existing']);
    write({...settings,request,known:['+'+a,'+'+b]});await barrier();await send(peer);
    assert.deepEqual(archiveRows(packets).map(r=>r.key),['existing','first']);
    assert.equal(packets.filter(p=>p.state==='private-media-offer').length,1);
    assert.deepEqual(packets.filter(p=>p.state==='desktop-ack').map(p=>p.id),['early']);
    write(settings);await barrier();
    await send(peer,text('excluded'));
    const last=packets.filter(p=>p.state==='customer-refresh').at(-1);
    assert.notEqual(last.request,request);
    // The first check has already read its snapshot when another customer is created.
    const c='12025550103',late=c+'@s.whatsapp.net';
    await send(late,text('after-commit',late),text('next',late));
    write({action:'customer-checked',request:last.request});await barrier();await send(late);
    const retry=packets.filter(p=>p.state==='customer-refresh');
    write({...settings,request:retry.at(-1).request,known:['+'+a,'+'+c]});await barrier();await send(late);
    assert.deepEqual(archiveRows(packets).slice(-2).map(r=>r.key),['after-commit','next']);
    assert.equal(retry.length,3);
    assert(!archiveRows(packets).some(r=>r.key==='excluded'));
    assert(!calls.includes('sync-attempt') && !calls.includes('requested'));
});

for(const scope of ['known','single','all'])test('first private login holds the offline preview until '+scope+' approval',{timeout:5000},async t=>{
    const {until,write,simulate,calls,packets,identity}=await run(t,'private',false,{preview:true});
    const phone='+12025550101',peer=phone.slice(1)+'@s.whatsapp.net';
    assert.ok(!calls.includes('offline-request'));
    // A socket replacement before approval invalidates the preview and the original UI grant.
    simulate('reconnect');await until('online');await until('archive-query');
    simulate('proceed');await until('archive-ready');
    write({...allPrivate,connectionId:identity.connectionId});
    write({action:'media-setting',enabled:true});
    write(readBook);await until('desktop-book');
    assert.ok(!calls.includes('offline-request'));
    assert.deepEqual(archiveRows(packets),[]);
    const grant=scope==='all'?allPrivate:scope==='single'?{action:'add',phone}:{action:'sync-settings',known:[phone]};
    write(grant);await until('drained');
    assert.equal(calls.filter(x=>x==='offline-request').length,1);
    const rows=archiveRows(packets).map(x=>x.key).sort();
    assert.deepEqual(rows,scope==='all'?['initial','offline-'+peer,'offline-12025550103@s.whatsapp.net']:['offline-'+peer]);
});

test('first private login checks the archive again when the phone sends its app-state key',{timeout:5000},async t=>{
    const {until,write,simulate,calls,packets}=await run(t,'private',false,{preview:'key'});
    write({...allPrivate,initialSync:true});
    await until('drained');
    assert.equal(calls.filter(x=>x==='archive-query').length,2);
    assert.deepEqual(archiveRows(packets),[]);
    simulate('proceed');await until('archive-ready');
    await until('private-batch');
    simulate({upsert:[]});await until('flushed');
    assert.deepEqual(archiveRows(packets).map(x=>x.key).sort(),[
        'initial','offline-12025550101@s.whatsapp.net','offline-12025550103@s.whatsapp.net']);
});

for(const scope of ['known','customers','single','all'])test('private reconnect renews '+scope+' before append and notify',{timeout:10000},async t=>{
    const {until,write,simulate,packets,calls}=await run(t,'private');
    const phone='+12025550101',from=phone.slice(1)+'@s.whatsapp.net';
    const grant=async settings=>{write(settings);write(readBook);await until('desktop-book');};
    const settings=scope==='all'?allPrivate:scope==='single'?{action:'add',phone}:
        {action:'sync-settings',known:[phone],followCustomers:scope==='customers'};
    await grant(settings);
    simulate('reconnect');
    await until('online');await until('archive-query');
    simulate('backlog');await until('ignored-other');
    assert(!calls.includes('offline-request'));
    for(const type of ['append','notify']){
        const remoteJid=type==='append'?'33@lid':from;
        simulate({from:remoteJid,type,upsert:[{key:{remoteJid,id:type,fromMe:false},messageTimestamp:1730000000,message:{conversation:type}}]});
        await until('flushed');
    }
    simulate({from,upsert:[],receipt:'early'});
    await until('flushed');
    assert(!packets.some(p=>p.state==='desktop-ack'));
    assert.deepEqual(archiveRows(packets),[]);
    simulate('proceed');await until('archive-ready');
    write(settings);
    await until('offline-request');
    write(readBook);await until('desktop-book');
    simulate({upsert:[]});await until('flushed');
    assert.deepEqual(packets.filter(p=>p.state==='desktop-ack').map(p=>p.id),['early']);
    assert.deepEqual(archiveRows(packets).map(r=>r.key).sort(),['append','notify']);
});

test('desktop portrait capture works for approved known numbers without an all-private grant',{timeout:10000},async t=>{
    const {until,write,calls}=await run(t,'private');
    const ask={action:'desktop-contact',request,phone:'+12025550101',photo:true,thumbnail:true,capture:true};
    write({action:'sync-settings',directory:false,discover:false,automatic:false,known:[ask.phone]});
    write(ask);
    assert.equal((await until('desktop-contact')).result,'unavailable');
    write({action:'media-setting',enabled:true});
    write({...ask,phone:'+12025550102'});
    assert.equal((await until('desktop-contact')).result,'unavailable');
    write(ask);
    const result=await until('desktop-contact');
    assert.ok(result.capture && result.thumbnail && result.result==='ok');
    assert.equal(result.data,Buffer.from('synthetic thumbnail').toString('base64'));
    assert.equal(calls.filter(c=>c==='profile-download').length,1);
    assert(!calls.includes('requested') && !calls.includes('send'));
});

test('known-only desktop private uses one fixed grant, no auto-history, directory, or unknown contacts',{timeout:15000},async t=>{
    const {until,write,simulate,packets,calls,identity}=await run(t,'private');
    const phone='+12025550101',other='+12025550102',third='+12025550103';
    const known=[phone,third,...Array.from({length:9998},(_,i)=>'+'+(13000000000+i))];
    const snapshot={action:'sync-settings',directory:false,discover:false,automatic:false,known,includeArchived:true};
    write({action:'media-setting',enabled:true});
    write(snapshot);
    write({...snapshot,known:[other],followCustomers:true});
    write(allPrivate);
    write(readBook);
    assert.equal((await until('desktop-book')).result,'unavailable');
    simulate('known-private');await until('known-end');
    assert.deepEqual(archiveRows(packets).map(x=>[x.phone,x.key]),[[phone,'first'],[third,'third'],[phone,'mapped']]);
    assert.deepEqual(packets.filter(x=>x.state==='desktop-ack').map(x=>x.phone),[phone,phone]);
    assert.deepEqual(packets.filter(x=>x.state==='private-media-offer').map(x=>x.phone),[phone]);
    assert(!packets.some(x=>x.state==='private-history'));
    write({action:'desktop-contact',request,phone:other,photo:false});
    assert.equal((await until('desktop-contact')).result,'unavailable');
    const job={action:'desktop-history',request,phone:other,anchor};
    write(job);
    assert.equal((await until('desktop-history')).result,'unavailable');
    for(const action of ['add','send','media-send']){
        write({action,phone:other,id:'F'.repeat(32),text:'blocked'});
        assert.equal((await until('private-command-error')).dispatched,false);
    }
    assert(!calls.includes('send') && !calls.includes('requested'));
    write({action:'add',phone});
    write({action:'send',phone,id:'A'.repeat(32),text:'allowed'});
    await until('private-sent');
    assert.equal(calls.filter(x=>x==='send').length,1);
    write({...job,phone});
    await until('scoped');
    simulate('history');
    const result=await until('desktop-history');
    assert.equal(result.result,'returned');
    assert.deepEqual(result.texts.map(x=>x.id),['C','D','E']);
    simulate('archive-private');await until('archive-private');
    const before=packets.length;
    simulate('mixed-private');await until('mixed-end');
    assert.deepEqual(archiveRows(packets.slice(before)).map(x=>[x.phone,x.key,x.archived]),[[phone,'now',true]]);
    assert.deepEqual(packets.slice(before).filter(x=>x.state==='private-media-offer').map(x=>[x.phone,x.archived]),[[phone,true]]);
    assert.equal(calls.filter(x=>x==='requested').length,1);
    assert(!calls.includes('sync-attempt') && !packets.some(x=>x.state==='private-batch'));
    simulate('reconnect');
    await until('online');await until('archive-query');simulate('proceed');await until('archive-ready');
    const reconnect=packets.length;
    write({...snapshot,connectionId:identity.connectionId});
    write({action:'add',phone,connectionId:identity.connectionId});
    write(readBook);await until('desktop-book');
    simulate('mixed-private');await until('mixed-end');
    assert.deepEqual(archiveRows(packets.slice(reconnect)),[]);
    write(snapshot);await until('private-text');
    write(readBook);await until('desktop-book');
    assert.deepEqual(archiveRows(packets.slice(reconnect)).map(x=>[x.phone,x.key]),[[phone,'now']]);
});

test('archived private conversations isolate media, text, stale sockets and other grants',{timeout:15000},async t=>{
    const {until,write,simulate,packets,calls,identity}=await run(t,'private');
    simulate('archive-private');await until('archive-private');
    write({action:'media-setting',enabled:true});
    write(allPrivate);write(readBook);await until('desktop-book');
    simulate('mixed-private');await until('mixed-end');
    assert.deepEqual(archiveRows(packets),[]);
    write({...allPrivate,includeArchived:true});write(readBook);await until('desktop-book');
    simulate('mixed-private');await until('mixed-end');
    const rows=archiveRows(packets);
    assert.deepEqual(rows.map(r=>r.key).sort(),['now','previous','previousSecond','second']);
    assert.ok(rows.every(r=>r.archived===true));
    assert.ok(rows.find(r=>r.key==='now').notify);
    assert.ok(rows.find(r=>r.key==='previousSecond').outgoing);
    assert.ok(!packets.some(p=>p.people?.length || p.state==='private-history'));
    assert.deepEqual(packets.filter(p=>p.state==='private-media-offer').map(p=>[p.key,p.archived]),[['attachment',true]]);
    write(readBook);
    assert.deepEqual((await until('desktop-book')).rows,[]);
    const phone='+12025550101';
    write({action:'add',phone});
    write({action:'read',phone,id:'b'.repeat(32),ids:['now']});
    assert.equal((await until('private-command-error')).dispatched,false);
    write({action:'send',phone,id:'a'.repeat(32),text:'test'});
    assert.equal((await until('private-command-error')).dispatched,false);
    assert.ok(!calls.includes('send'));
    const delayed=[anchor.author,'66@lid'].map(remoteJid=>({
        key:{remoteJid,id:'delayed',fromMe:false},message:{conversation:'fixture'},messageTimestamp:1730000000}));
    const edit={...delayed[0],message:{editedMessage:{message:{conversation:'revised'}}}};
    simulate({syncType:3,messages:[...delayed,edit]});
    await until('waiting-lid');
    write(allPrivate);write({...allPrivate,includeArchived:true});write(readBook);await until('desktop-book');
    simulate('proceed');simulate({syncType:3});await until('flushed');
    assert.equal(archiveRows(packets).length,4);
    assert.ok(!packets.some(p=>p.state==='desktop-change'));
    simulate({syncType:3,messages:[edit]});await until('flushed');
    assert.deepEqual(packets.filter(p=>p.state==='desktop-change').map(p=>[p.id,p.archived]),[['delayed',true]]);
    simulate('reconnect');await until('online');await until('archive-query');
    simulate('proceed');await until('archive-ready');
    simulate('archive-private');await until('archive-private');
    write({...allPrivate,includeArchived:true,connectionId:identity.connectionId});
    write(readBook);await until('desktop-book');
    simulate('mixed-private');await until('mixed-end');
    assert.equal(archiveRows(packets).length,4);
});

test('verified archive scope enables a scoped reply and history page, not other peers',{timeout:10000},async t=>{
    const {until,write,simulate,packets,calls}=await run(t,'private');
    const phone='+12025550101';
    simulate('archive-private');await until('archive-private');
    write({action:'add',phone});
    const send={action:'send',phone,id:'A'.repeat(32),text:'reply'};
    write(send);
    assert.equal((await until('private-command-error')).dispatched,false);
    write({action:'add',phone,includeArchived:true});
    write({...send,phone:'+12025550102'});
    assert.equal((await until('private-command-error')).dispatched,false);
    write(send);
    assert.equal((await until('private-sent')).id,send.id);
    assert.equal(calls.filter(x=>x==='send').length,1);
    assert.ok(packets.some(p=>p.state==='private-text' && p.key===send.id && p.archived && p.outgoing));
    write({action:'desktop-history',request,phone,anchor});
    await until('scoped');
    simulate('history');
    const page=await until('desktop-history');
    assert.equal(page.archived,true);
    assert.deepEqual(page.texts.map(m=>m.id),['C','D','E']);
});

test('one archived private conversation only admits text for its selected number',{timeout:10000},async t=>{
    const {until,write,simulate,packets,calls}=await run(t,'private');
    simulate('archive-private');await until('archive-private');
    write({action:'add',phone:'+12025550101',includeArchived:true});
    write(readBook);await until('desktop-book');
    simulate('mixed-private');await until('mixed-end');
    assert.deepEqual(archiveRows(packets).map(r=>[r.key,r.archived]),[['now',true]]);
    assert.ok(!calls.includes('requested') && !calls.includes('sync-attempt'));
    assert.ok(!packets.some(p=>p.state==='private-media-offer'));
});

test('first approved desktop login requests history without waiting for bootstrap',{timeout:5000},async t=>{
    const {until,write,calls,simulate}=await run(t,'private');
    assert.ok(!calls.includes('sync-attempt'));
    write({...allPrivate,initialSync:true});
    assert.equal((await until('private-sync')).result,'requested');
    await until('sync-attempt');
    simulate({syncType:6,progress:100,peerDataRequestSessionId:'session1'});
    assert.equal((await until('private-sync')).result,'empty');
    simulate('advance-clock');await until('advanced');
    write({...allPrivate,initialSync:true});
    assert.equal((await until('private-sync')).result,'recent');
    write(readBook);await until('desktop-book');
    assert.equal(calls.filter(x=>x==='sync-attempt').length,1);
});

test('directory-only and filtered pages leave the request pending until its own final page',{timeout:5000},async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    const peer='12025550101@s.whatsapp.net';
    const message=(id,remoteJid=peer)=>({key:{remoteJid,id,fromMe:false},messageTimestamp:1730000000,
        message:{conversation:id}});
    const updates=()=>packets.filter(p=>p.state==='private-sync').map(p=>p.result);
    const page=async event=>{simulate(event);await until('flushed');};
    simulate('fail-directory');await until('fail-directory');
    write({...allPrivate,initialSync:true});await until('sync-attempt');
    await page({syncType:3,chats:[{id:peer}],progress:100});
    assert.deepEqual(packets.filter(p=>p.state==='private-directory').flatMap(p=>p.chats),[{phone:'+12025550101',at:0}]);
    assert(!packets.some(p=>p.state==='private-batch'));
    const first={syncType:6,peerDataRequestSessionId:'session1'};
    await page({...first,progress:50,messages:[message('room',jid)]});
    await page({upsert:[message('live')]});
    assert.deepEqual(updates(),['requested']);
    assert.deepEqual(archiveRows(packets).map(r=>[r.key,r.notify]),[['live',true]]);
    await page({...first,progress:100,chats:[{id:peer}],messages:[
        message('another-room',jid),{...message('unapproved'),message:{imageMessage:{fileLength:32}}}
    ]});
    assert.deepEqual(updates(),['requested','empty']);
    simulate('advance-clock');await until('advanced');
    write({action:'desktop-retry-sync'});await until('sync-attempt');
    const second={syncType:6,peerDataRequestSessionId:'session2'};
    await page({...second,progress:40,messages:[message('history')]});
    await page({...second,progress:100,chats:[{id:peer}]});
    assert.deepEqual(updates(),['requested','empty','requested','receiving','received']);
    assert.deepEqual(archiveRows(packets).map(r=>r.key),['live','history']);
});

test('a history page containing only authorized private media counts as received',{timeout:5000},async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    write({action:'media-setting',enabled:true});
    write({...allPrivate,initialSync:true,historyMedia:true});await until('sync-attempt');
    const photo={key:{id:'photo',remoteJid:'12025550101@s.whatsapp.net',fromMe:false},
        messageTimestamp:1730000000,message:{imageMessage:{fileLength:32}}};
    simulate({syncType:6,peerDataRequestSessionId:'session1',progress:100,messages:[photo,photo]});
    await until('flushed');
    assert.deepEqual(packets.filter(p=>p.state==='private-media-offer').map(p=>p.key),['photo']);
    assert.deepEqual(packets.filter(p=>p.state==='private-sync').map(p=>p.result),['requested','received']);
});

test('desktop retry respects active connection, timeout ownership, cooldown and confirmed empty response',{timeout:10000},async t=>{
    const {until,write,simulate,calls,packets}=await run(t,'private');
    const retry={action:'desktop-retry-sync'};
    const sync=async result=>assert.equal((await until('private-sync')).result,result);
    write(retry);await sync('busy');
    write(allPrivate);write({...retry,connectionId:'old'});write(retry);
    await sync('requested');await until('sync-attempt');
    simulate('advance-clock');await until('advanced');
    for(const response of [{syncType:3},{syncType:6,progress:100,peerDataRequestSessionId:'other'},
        {syncType:6,progress:50,peerDataRequestSessionId:'session1'}]){
        simulate(response);await until('flushed');write(retry);await sync('busy');
    }
    simulate({syncType:6,progress:100,peerDataRequestSessionId:'session1'});
    await sync('empty');
    write(retry);await sync('requested');await until('sync-attempt');
    simulate({syncType:6,progress:100,peerDataRequestSessionId:'session2'});await sync('empty');
    write(retry);await sync('busy');
    assert.equal(calls.filter(x=>x==='sync-attempt').length,2);
    assert.equal(packets.some(x=>x.result==='received'),false);
});


test('automatic desktop media requires both grants and excludes unrelated pages and stale offers',{timeout:10000},async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    const image=(id,remoteJid='12025550101@s.whatsapp.net')=>({key:{id,remoteJid,fromMe:true},
        messageTimestamp:1730000000,message:{imageMessage:{fileLength:32}}});
    const page=async (id,fields={})=>{
        simulate({syncType:3,messages:[image(id),image(id),image('group',jid)],...fields});
        await until('flushed');
    };
    const configure=async options=>{
        write({...allPrivate,...options});write(readBook);await until('desktop-book');
    };
    const settings={historyMedia:true,includeArchived:true};
    await configure(settings);await page('no-media');
    write({action:'media-setting',enabled:true});
    await configure({});await page('no-history');
    await configure(settings);await page('unknown',{syncType:6,peerDataRequestSessionId:'other'});
    simulate('archive-private');await until('archive-private');
    await page('ok');
    const offers=packets.filter(x=>x.state==='private-media-offer');
    assert.deepEqual(offers.map(p=>[p.key,p.history,p.outgoing,p.archived]),[['ok',true,true,true]]);
    await configure({});await configure(settings);
    write({action:'media-fetch',allow:true,token:offers[0].token});write(readBook);await until('desktop-book');
    assert.ok(!packets.some(p=>['private-media','private-media-error'].includes(p.state)));
});

test('a same-socket LID update recovers live and historical messages without widening a revoked grant',{timeout:10000},async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    const text=id=>({key:{id,remoteJid:'38:1@lid',fromMe:false},messageTimestamp:1730000000,message:{conversation:id}});
    const send=async event=>{simulate(event);await until('flushed');};
    const alias={lid:'38@lid',pn:'12025550102@s.whatsapp.net'};
    const ack=(id,remoteJidAlt)=>({key:{id,remoteJid:'38:1@lid',fromMe:true,remoteJidAlt},update:{status:4}});
    const received=()=>packets.filter(p=>p.state==='desktop-ack').map(p=>[p.id,p.phone,p.ack]);
    write(allPrivate);write(readBook);await until('desktop-book');
    await send({upsert:[text('now')]});
    await send({syncType:3,messages:[text('then')]});
    const edit={key:text('now').key,update:{message:{editedMessage:{message:{conversation:'revised'}}},messageTimestamp:1730000001}};
    const edits=()=>packets.filter(p=>p.state==='desktop-change').map(p=>[p.id,p.phone,p.body]);
    await send({ack:[ack('late'),ack('wrong','12025550109@s.whatsapp.net'),edit]});
    assert.deepEqual(edits(),[]);
    assert.deepEqual(received(),[]);
    assert.deepEqual(archiveRows(packets),[]);
    await send({alias});
    assert.deepEqual(packets.filter(p=>p.state==='private-sync').map(p=>p.result),['received']);
    assert.deepEqual(received(),[['late','+12025550102',3]]);
    assert.deepEqual(edits(),[['now','+12025550102','revised']]);
    const rows=archiveRows(packets);
    assert.deepEqual(rows.map(r=>[r.key,r.phone,!!r.notify]).sort(),[
        ['now','+12025550102',true],['then','+12025550102',false]]);
    await send({upsert:[text('cancelled')],ack:[ack('revoked'),edit]});
    write({action:'sync-settings'});write(allPrivate);write(readBook);await until('desktop-book');
    await send({alias});
    assert.equal(archiveRows(packets).length,2);
    assert.equal(received().length,1);
    assert.equal(edits().length,1);
});

test('linked device changes follow enrollment, offline edits and revocations, and scope changes',async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    const phone='+12025550101',remoteJid=phone.slice(1)+'@s.whatsapp.net',at=1730000002;
    const settings={action:'sync-settings',known:[],followCustomers:true};
    const send=async event=>{simulate(event);await until('flushed');};
    const barrier=async()=>{write(readBook);await until('desktop-book');};
    const key={id:'first',fromMe:false,remoteJid};
    const editedMessage={conversation:'new text'};
    const update={messageTimestamp:at,message:{editedMessage:{message:editedMessage}}};
    const changes=()=>packets.filter(p=>p.state==='desktop-change');
    write(settings);await barrier();
    await send({ack:[{key,update}]});
    assert.deepEqual(changes(),[]);
    const {request}=packets.find(p=>p.state==='customer-refresh');
    write({...settings,request,known:[phone]});await barrier();
    const control=protocolMessage=>({key:{...key,id:'control',fromMe:true},messageTimestamp:at,
        message:{protocolMessage}});
    const target={id:'sent',remoteJid,fromMe:true};
    await send({type:'append',upsert:[{...update,key:{...key,id:'merged'}},
        control({type:14,key:target,timestampMs:at*1000+500,editedMessage}),
        control({type:0,key:target}),
        control({type:0,key:{...target,remoteJid:'12025550103@s.whatsapp.net'}}),
        control({type:0,key:{...target,fromMe:false}}),
        control({type:0,key:{...target,fromMe:1}})]});
    assert.deepEqual(changes().map(r=>[r.phone,r.id,r.outgoing,r.change,r.body,r.at]),[
        [phone,'first',false,'edit','new text',at],
        [phone,'merged',false,'edit','new text',at],
        [phone,'sent',true,'edit','new text',at],
        [phone,'sent',true,'revoke',undefined,at]]);
    assert.deepEqual(archiveRows(packets),[]);
    write({...settings,known:['+12025550102']});await barrier();
    const other={key:{id:'current',fromMe:false,remoteJid:'12025550102@s.whatsapp.net'},
        message:{conversation:'hello'},messageTimestamp:at};
    await send({upsert:[{key,...update},other]});
    assert.deepEqual(archiveRows(packets).map(r=>r.key),['current']);
    const recheck=packets.filter(p=>p.state==='customer-refresh').at(-1);
    assert.notEqual(recheck.request,request);
    write({action:'customer-checked',request:recheck.request});await barrier();await send({upsert:[]});
    assert.equal(changes().length,4);
});

test('archived changes need a grant and a verifiable sender',async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    simulate('archive-private');await until('archive-private');
    const remoteJid='12025550101@s.whatsapp.net',self='12025550199@s.whatsapp.net';
    const key={id:'sent',fromMe:true,remoteJid,remoteJidAlt:'4242:2@lid'};
    const update={messageStubType:1,message:null};
    const revoke=(remoteJid,fromMe=true)=>({key:{id:'control',fromMe:false,remoteJid:key.remoteJid},
        message:{protocolMessage:{type:0,key:{remoteJid,id:'received',fromMe}}}});
    const check=async includeArchived=>{
        write({...allPrivate,includeArchived});write(readBook);await until('desktop-book');
        simulate({ack:[{key,update}],type:'append',upsert:[revoke(self),revoke(self,false),revoke('12025550102@s.whatsapp.net')]});
        await until('flushed');
        return packets.filter(p=>p.state==='desktop-change').map(p=>[p.id,p.outgoing,p.archived]).sort();
    };
    assert.deepEqual(await check(false),[]);
    assert.deepEqual(await check(true),[['received',false,true],['sent',true,true]]);
});


test('desktop private changes require the original peer, a fresh control ID and a server ACK',{timeout:9000},async t=>{
    const {until,write,simulate,packets,calls}=await run(t,'private');
    const phone='+12025550101';
    const change=(id,text,more={})=>write({action:'desktop-change',phone,id:id.repeat(32),originalId:'ORIGINAL',text,...more});
    const failed=async dispatched=>assert.equal((await until('private-command-error')).dispatched,dispatched);
    write({action:'add',phone});
    change('A','edited',{connectionId:'old'});await failed(false);
    change('1','edited',{originalId:' x'});await failed(false);
    change('2','edited',{originalId:'2'.repeat(32)});await failed(false);
    change('3',' ');await failed(false);
    change('4','edited',{phone:'+12025550102'});await failed(false);
    assert(!calls.includes('change'));
    change('A','edited');
    const edit=await until('private-changed');
    assert.equal(edit.phone,phone);
    assert.equal(edit.id,'A'.repeat(32));
    assert.equal(edit.originalId,'ORIGINAL');
    assert.equal(edit.change,'edit');
    assert.equal(edit.outgoing,true);
    assert.equal(edit.at,1730000000);
    change('A','edited');
    for(const [id,text] of [['B','other'],['C','timeout'],['D','rejected'],['E','wrong id']]){
        change(id,text);await failed(true);
    }
    change('F','lid');
    assert.equal((await until('private-changed')).change,'edit');
    simulate('archive-private');await until('archive-private');
    change('5','');await failed(false);
    write({action:'add',phone,includeArchived:true});
    change('6','');
    assert.equal((await until('private-changed')).change,'revoke');
    assert.equal(calls.filter(s=>s==='change').length,7);
    assert.equal(packets.filter(p=>p.state==='private-changed').length,3);
    assert(!packets.some(p=>['desktop-change','private-text','private-sent'].includes(p.state)));
    write({action:'send',phone,id:'7'.repeat(32),text:'ordinary'});
    assert.equal((await until('private-sent')).id,'7'.repeat(32));
    assert(packets.some(p=>p.state==='private-text' && p.body==='ordinary'));
});

test('private reactions distinguish the author from the original sender, replay folded rows and respect scope',async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    const phone='+12025550101',remoteJid=phone.slice(1)+'@s.whatsapp.net',at=1730000002012;
    const key={remoteJid,id:'IN',fromMe:false};
    const react=(text,fromMe=true,actor={})=>({key:{...key,id:'CONTROL',fromMe,...actor},text,senderTimestampMs:at});
    const send=async event=>{simulate(event);await until('flushed');};
    const changes=()=>packets.filter(p=>p.state==='desktop-reaction').map(p=>[p.id,p.outgoing,p.mine,p.emoji,p.at,p.archived]);
    write(allPrivate);write(readBook);await until('desktop-book');
    await send({reaction:[
        {key,reaction:react('👍🏽')},{key:{...key,fromMe:true},reaction:react('❤️',false)},
        {key,reaction:react('')},{key,reaction:react('text')},{key,reaction:react('👍👍')},
        {key,reaction:react('🙏',false,{remoteJid:'12025550103@s.whatsapp.net'})},
        {key,reaction:react('👍',true,{participant:'other'})}
    ]});
    assert.deepEqual(changes(),[
        ['IN',false,true,'👍🏽',at,undefined],['IN',true,false,'❤️',at,undefined],['IN',false,true,'',at,undefined]]);
    const item={key,messageTimestamp:1730000000,message:{conversation:'hello'},reactions:[
        react('❤️'),react('🙏',false,{remoteJid:'33@lid'}),react('👍',true,{remoteJid:'34@lid'})]};
    await send({upsert:[item]});
    await send({syncType:3,messages:[{...item,key:{...key,id:'OLDER'}}]});
    const rows=archiveRows(packets);
    assert.equal(rows.length,2);
    for(const row of rows)assert.deepEqual(row.reactions,[{mine:true,emoji:'❤️',at},{mine:false,emoji:'🙏',at}]);
    simulate('archive-private');await until('archive-private');
    await send({reaction:[{key,reaction:react('👍')}]});
    assert.equal(changes().length,3);
    write({...allPrivate,includeArchived:true});write(readBook);await until('desktop-book');
    await send({reaction:[{key,reaction:react('👍')}]});
    assert.deepEqual(changes().at(-1),['IN',false,true,'👍',at,true]);
});

test('private reaction controls require a matching ACK and target even for removal',async t=>{
    const {until,write,packets,calls}=await run(t,'private');
    const phone='+12025550101';
    const react=(id,emoji,outgoing=false,extra={})=>write({action:'desktop-react',phone,id:id.repeat(32),
        originalId:outgoing?'SELF':'IN',outgoing,emoji,...extra});
    const failed=async dispatched=>assert.equal((await until('private-command-error')).dispatched,dispatched);
    write({action:'add',phone});
    react('1','👍',false,{connectionId:'old'});await failed(false);
    react('2','text');await failed(false);
    react('3','😢');await failed(true);
    react('4','😂');await failed(true);
    for(const [id,emoji,outgoing] of [['A','👍',false],['B','❤️',true],['C','',true]]){
        react(id,emoji,outgoing);
        const result=await until('private-reacted');
        assert.deepEqual([result.phone,result.id,result.originalId,result.outgoing,result.emoji],
            [phone,id.repeat(32),outgoing?'SELF':'IN',outgoing,emoji]);
        assert(result.at>1730000000000);
        react(id,emoji,outgoing);
    }
    assert.equal(calls.filter(c=>c==='react').length,5);
    assert(!packets.some(p=>['desktop-reaction','private-changed','private-text','private-sent'].includes(p.state)));
});

test('offline controls and reactions across PN/LID require one verified conversation',async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    const remoteJid='12025550101@s.whatsapp.net',self='12025550199@s.whatsapp.net',at=1730000002012;
    const key={id:'OUT',fromMe:true,remoteJid};
    const reaction=(jid,fromMe=false)=>({key:{id:'CONTROL',remoteJid:jid,fromMe},text:'🙏',senderTimestampMs:at});
    const send=async event=>{simulate(event);await until('flushed');};
    write(allPrivate);write(readBook);await until('desktop-book');
    await send({reaction:[{key,reaction:reaction('33:3@lid')},{key,reaction:reaction('34@lid')}]});
    const offline=(target,fromMe,emoji='❤️')=>({key:{id:'CONTROL',remoteJid,fromMe},messageTimestamp:1730000002,
        message:{reactionMessage:{key:target,text:emoji,senderTimestampMs:at}}});
    await send({syncType:3,messages:[offline({...key,fromMe:false,remoteJid:self},false),
        offline({...key,id:'IN',fromMe:false},true,''),offline({...key,remoteJid:'12025550103@s.whatsapp.net'},true)]});
    const rows=packets.filter(r=>r.state==='desktop-reaction').map(r=>[r.id,r.outgoing,r.mine,r.emoji]);
    assert.deepEqual(rows,[['OUT',true,false,'🙏'],['OUT',true,false,'❤️'],['IN',false,true,'']]);
    assert.deepEqual(archiveRows(packets),[]);
});

test('conflicting author phone numbers cannot transfer reactions to another conversation',async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    const peer='12025550101@s.whatsapp.net',other='12025550102@s.whatsapp.net',lid='33@lid';
    const send=async event=>{simulate(event);await until('flushed');};
    const row=(id,remoteJid,remoteJidAlt,target=peer)=>({key:{id,remoteJid:target,fromMe:false},reaction:{
        key:{id:'CONTROL',remoteJid,remoteJidAlt,fromMe:false},text:'🙏',senderTimestampMs:1730000002012}});
    const rows=[row('valid',lid,peer),row('cross',lid,other),row('two-numbers',peer,other),
        row('alias',peer,lid),row('resolved',lid,peer,lid),row('cross-lid',lid,other,lid)];
    write(allPrivate);write(readBook);await until('desktop-book');
    await send({reaction:rows});
    const valid=['valid','alias','resolved'].sort();
    assert.deepEqual(packets.filter(p=>p.state==='desktop-reaction').map(p=>p.id).sort(),valid);
    for(const mode of ['live','history']){
        const messages=rows.map(({key,reaction})=>({key:{...key,id:mode+key.id},reactions:[reaction],
            message:{conversation:key.id},messageTimestamp:1730000000}));
        await send(mode==='live'?{upsert:messages}:{syncType:3,messages});
        const saved=archiveRows(packets).filter(r=>r.key.startsWith(mode));
        assert.equal(saved.length,rows.length);
        assert.deepEqual(saved.filter(r=>r.reactions?.length).map(r=>r.body).sort(),valid);
    }
});

test('reconnected history restores texts before edits, revocations and merged receipts',{timeout:10000},async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    const grant=async()=>{write(allPrivate);write(readBook);await until('desktop-book');};
    const phone='+12025550101',remoteJid='12025550101@s.whatsapp.net',self='12025550199@s.whatsapp.net',at=1730000002;
    const original={key:{remoteJid,id:'in',fromMe:false},messageTimestamp:at-2,message:{conversation:'before'}};
    const control=(type,id,fromMe,other={})=>({key:{remoteJid,id:'control-'+id,fromMe},messageTimestamp:at+1,
        message:{protocolMessage:{type,key:{id,remoteJid:fromMe?remoteJid:self,fromMe:true,...other},
            timestampMs:at*1000+123,editedMessage:type===14?{conversation:'revised'}:undefined}}});
    const merged={key:{remoteJid,id:'merged',fromMe:true},status:4,messageTimestamp:at,
        message:{editedMessage:{message:{conversation:'merged text'}}}};
    await grant();
    simulate('reconnect');
    await until('online');await until('archive-query');simulate('proceed');await until('archive-ready');
    await grant();
    simulate({syncType:3,messages:[control(14,'in',false),control(0,'out',true),merged,original,
        control(14,'wrong-peer',true,{remoteJid:'12025550102@s.whatsapp.net'}),control(0,'other',false,{fromMe:false})]});
    await until('flushed');
    simulate({syncType:3,peerDataRequestSessionId:'stale',messages:[control(0,'stale',false)]});
    await until('flushed');
    assert.deepEqual(archiveRows(packets).map(r=>r.key),['in']);
    assert.deepEqual(packets.filter(p=>p.state==='desktop-change').map(r=>[r.phone,r.id,r.outgoing,r.change,r.body,r.at]),[
        [phone,'in',false,'edit','revised',at],[phone,'out',true,'revoke',undefined,at],
        [phone,'merged',true,'edit','merged text',at]]);
    assert(packets.findIndex(p=>p.texts?.length)<packets.findIndex(p=>p.state==='desktop-change'));
    assert.deepEqual(packets.filter(p=>p.state==='desktop-ack').map(p=>[p.id,p.ack]),[['merged',3]]);
});

test('a retry during bootstrap keeps earlier controls and waits for its own response',{timeout:10000},async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    const key={id:'original',fromMe:true,remoteJid:'12025550101@s.whatsapp.net'};
    const revoke={key:{...key,id:'control'},message:{protocolMessage:{type:0,key}},messageTimestamp:1730000002};
    const delayed={key:{...key,remoteJid:'66@lid'},message:{conversation:'wait for mapping'},messageTimestamp:1730000001};
    write(allPrivate);write(readBook);await until('desktop-book');
    simulate({syncType:3,messages:[revoke,delayed]});
    await until('waiting-lid');await until('flushed');
    write({action:'desktop-retry-sync'});await until('sync-attempt');
    simulate('proceed');
    simulate({syncType:6,progress:100,peerDataRequestSessionId:'session1'});
    await until('flushed');
    assert.deepEqual(packets.filter(p=>p.state==='desktop-change').map(p=>p.id),['original']);
    assert.deepEqual(packets.filter(p=>p.state==='private-sync').map(p=>p.result),['requested','empty']);
});

test('desktop read requires one incoming key from this socket and the current customer scope',{timeout:10000},async t=>{
    const {until,write,simulate,packets,calls,identity}=await run(t,'private');
    const phone='+12025550101',peer='12025550101@s.whatsapp.net',other='+12025550102';
    const settings=async known=>{
        write({action:'sync-settings',known,followCustomers:true});write(readBook);await until('desktop-book');
    };
    let seq=0;
    const read=(originalId,fields={})=>{
        const id=(++seq).toString(16).toUpperCase().padStart(32,'0');
        write({action:'desktop-read',phone,id,originalId,...fields});return id;
    };
    const rejected=async (target,fields,dispatched=false)=>{
        const id=read(target,fields),ack=await until('private-command-error');
        assert.deepEqual([ack.id,ack.dispatched],[id,dispatched]);
    };
    const item=(id,remoteJid=peer,fromMe=false,participant)=>({key:{remoteJid,id,fromMe,participant},
        messageTimestamp:1730000000,message:{conversation:'text'}});
    const reads=()=>calls.filter(s=>s.startsWith('read ')).map(s=>JSON.parse(s.slice(5)));
    await settings([phone,other]);
    simulate({upsert:[item('pn'),item('lid','33:3@lid'),item('out',peer,true),item('bad id'),
        item('foreign',peer,false,'12025550102@s.whatsapp.net'),item('reject'),item('delayed')]});
    await until('flushed');
    for(const id of ['out','unknown','bad id','foreign'])await rejected(id);
    await rejected('pn',{phone:other});await rejected('pn',{connectionId:'stale'});
    await rejected('pn',{action:'read',ids:['pn']});
    assert.deepEqual(reads(),[]);
    for(const originalId of ['pn','lid']){
        const id=read(originalId),ack=await until('private-read');
        assert.deepEqual([ack.id,ack.phone,ack.originalId],[id,phone,originalId]);
        write({action:'desktop-read',phone,id,originalId});
    }
    await rejected('reject',{},true);
    assert.deepEqual(reads(),['pn','lid','reject'].map(id=>[{id,remoteJid:id==='lid'?'33@lid':peer,fromMe:false}]));
    const pending=read('delayed');
    await until('read '+JSON.stringify([{remoteJid:peer,id:'delayed',fromMe:false}]));
    await settings([other]);simulate('proceed');
    assert.equal((await until('private-command-error')).id,pending);
    await rejected('pn');
    simulate('reconnect');await until('online');await until('archive-query');simulate('proceed');await until('archive-ready');
    await settings([phone]);
    await rejected('pn');await rejected('pn',{connectionId:identity.connectionId});
    assert.equal(reads().length,4);
    assert.deepEqual(packets.filter(p=>p.state==='private-read').map(p=>p.originalId),['pn','lid']);
});

test('only delivered private texts and files authorize reads, including permitted history and archives',{timeout:10000},async t=>{
    const {until,write,simulate,calls}=await run(t,'private');
    const phone='+12025550101',peer=anchor.author;
    let seq=0;
    const configure=async includeArchived=>{write({...allPrivate,includeArchived});write(readBook);await until('desktop-book');};
    const read=async(originalId,ok=true,extra={})=>{
        const id=(++seq).toString(16).toUpperCase().padStart(32,'0');
        write({action:'desktop-read',phone,id,originalId,...extra});
        const response=await until(ok?'private-read':'private-command-error');
        assert.equal(response.id,id);
        if(!ok)assert.equal(response.dispatched,false);
    };
    await configure(false);
    simulate('mixed-private');await until('mixed-end');
    await read('now',false,{action:'read',ids:['now']});
    await read('now',false,{jid});
    await read('now');await read('previous');
    write({action:'desktop-history',request,phone,anchor});await until('scoped');
    simulate('history');await until('desktop-history');await read('D');
    write({action:'media-setting',enabled:true});write(readBook);await until('desktop-book');
    const {createHash}=await import('node:crypto'),sample=Buffer.from('photo');
    const imageMessage={sample:[...sample],fileLength:sample.length,fileSha256:[...createHash('sha256').update(sample).digest()]};
    simulate({upsert:[{key:{id:'photo',fromMe:false,remoteJid:peer},messageTimestamp:1730000000,message:{imageMessage}}]});
    const {token}=await until('private-media-offer');
    await read('photo',false);
    write({action:'media-fetch',token,allow:true});await until('private-media');await read('photo');
    simulate({syncType:3,messages:Array.from({length:55},(_,i)=>({key:{id:'old'+i,remoteJid:peer,fromMe:false},
        message:{conversation:'earlier'},messageTimestamp:1729999900-i}))});
    await until('flushed');
    await read('old54',false);await read('now');
    simulate('archive-private');await until('archive-private');
    await read('now',false);
    await configure(true);simulate('mixed-private');await until('mixed-end');await read('now');
    await configure(false);await read('now',false);
    assert.deepEqual(calls.filter(s=>s.startsWith('read ')).map(s=>JSON.parse(s.slice(5))[0].remoteJid),
        [peer,peer,'33@lid',peer,peer,peer]);
});

test('only approved conversation headers open a conversation before message history arrives',{timeout:5000},async t=>{
    const {until,write,simulate,packets}=await run(t,'private',false,{archive:'pending'});
    const headers=()=>packets.filter(p=>p.state==='private-directory').flatMap(p=>p.chats);
    const send=async event=>{simulate(event);await until('flushed');};
    const at=1730000000,phone='+12025550101';
    await send({syncType:0,chats:[{id:directPeer,name:'hidden name',conversationTimestamp:at}],
        messages:[privateRow('hidden early body')]});
    assert.deepEqual(headers(),[]);
    write({...allPrivate,includeArchived:true,initialSync:true});await until('sync-attempt');
    await send({chatHeaders:[{id:directPeer},{id:'12025550199@s.whatsapp.net'},{id:jid},{id:'status@broadcast'},
        {id:'38@lid',conversationTimestamp:at+2,name:'LID'},{id:'39@lid'},{id:'4242@lid'}]});
    assert.deepEqual(headers(),[{phone,at}]);
    assert.equal(archiveRows(packets).length,0);
    assert.ok(!JSON.stringify(packets).includes('hidden'));
    await send({alias:{lid:'38@lid',pn:'12025550104@s.whatsapp.net'}});
    assert.deepEqual(headers()[1],{phone:'+12025550104',at:at+2});
    await send({syncType:3,chats:[{id:'58@lid',pnJid:'12025550103@s.whatsapp.net'}],
        lidPnMappings:[{lid:'58@lid',pn:'12025550104@s.whatsapp.net'}]});
    await send({syncType:6,peerDataRequestSessionId:'another',chats:[{id:'12025550105@s.whatsapp.net'}]});
    await send({update:true,chatHeaders:[{id:'12025550106@s.whatsapp.net',muteEndTime:at}]});
    assert.equal(headers().length,2);
    await send({syncType:6,peerDataRequestSessionId:'session1',chats:[{id:'12025550102@s.whatsapp.net',
        conversationTimestamp:at,archived:true}]});
    assert.equal(headers().length,2);
    simulate('archive-private');await until('archive-private');
    simulate('proceed');await until('archive-ready');
    await send({upsert:[]});
    assert.deepEqual(headers()[2],{phone:'+12025550102',at,archived:true});
    assert(!packets.some(p=>p.state==='private-batch'));
});

test('single or known grants discard early chat headers instead of widening on a later grant',{timeout:5000},async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    simulate({chatHeaders:[{id:directPeer}]});await until('flushed');
    write({action:'add',phone:'+12025550102'});write(readBook);await until('desktop-book');
    write(allPrivate);write(readBook);await until('desktop-book');
    simulate('contacts');await until('contacts-ready');
    simulate({upsert:[]});await until('flushed');
    assert(!packets.some(p=>p.state==='private-directory'));
});

test('a stalled historical reader cannot block a new directory, live delivery, or an online reply',{timeout:7000},async t=>{
    const {until,write,simulate,packets,identity}=await run(t,'private',false,{privateHistoryWindow:1});
    write({...allPrivate,initialSync:true});await until('sync-attempt');
    const send=async event=>{simulate(event);await until('flushed');};
    simulate({syncType:3,messages:Array.from({length:99},(_,i)=>privateRow('old-'+i))});
    const first=await until('private-batch');
    assert.equal(first.flow,true);
    assert.equal(first.texts.length,96);
    simulate({syncType:3,chats:[{id:'12025550104@s.whatsapp.net'}]});
    assert.deepEqual((await until('private-directory')).chats,[{phone:'+12025550104',at:0}]);
    simulate({upsert:[privateRow('live')]});
    assert.equal((await until('private-text')).key,'live');
    const id='B'.repeat(32),phone='+12025550101';
    write({action:'add',phone});write({action:'send',id,phone,text:'test'});
    assert.equal((await until('private-sent')).id,id);
    write({action:'desktop-history-drained',connectionId:'stale'});
    write(readBook);await until('desktop-book');
    await send({upsert:[]});
    assert.equal(packets.filter(p=>p.state==='private-batch').length,1);
    write({action:'desktop-history-drained',connectionId:identity.connectionId});
    const second=await until('private-batch');
    assert.equal(second.flow,true);
    assert.equal(second.texts.length,3);
    assert.equal(new Set([...first.texts,...second.texts].map(x=>x.key)).size,99);
    simulate('reconnect');await until('online');await until('archive-query');
    simulate('proceed');await until('archive-ready');
    write(allPrivate);write(readBook);await until('desktop-book');
    simulate({syncType:3,messages:[privateRow('reset')]});
    assert.equal((await until('private-batch')).texts[0].key,'reset');
});

test('directory updates are bounded, sorted by peer freshness and invalidated with the connection grant',{timeout:10000},async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    const headers=()=>packets.filter(p=>p.state==='private-directory');
    const send=async event=>{simulate(event);await until('flushed');};
    const grant=async settings=>{write(settings);write(readBook);await until('desktop-book');};
    const chats=Array.from({length:205},(_,i)=>({
        id:(12026660000+i)+'@s.whatsapp.net',conversationTimestamp:1730000000+i,
        name:'private contact',unreadCount:3,displayName:'private profile'
    }));
    await grant(allPrivate);
    simulate({syncType:3,chats});
    while(headers().length<3)await until('private-directory');
    assert.deepEqual(headers().map(h=>h.chats.length),[100,100,5]);
    assert.deepEqual(headers().flatMap(h=>h.chats),chats.map(c=>({
        phone:'+'+c.id.split('@')[0],at:c.conversationTimestamp
    })));
    await send({chatHeaders:[chats[0],{...chats[1],conversationTimestamp:1730000000}]});
    assert.equal(headers().length,3);
    await send({update:true,chatHeaders:[{id:chats[0].id,lastMessageRecvTimestamp:1730100000}]});
    assert.deepEqual(headers()[3].chats,[{phone:'+12026660000',at:1730100000}]);
    simulate({chatHeaders:[{id:'61@lid'},{id:directPeer}]});
    assert.deepEqual((await until('private-directory')).chats,[{phone:'+12025550101',at:0}]);
    await until('waiting-lid');
    await grant({action:'sync-settings'});
    await grant(allPrivate);
    simulate('proceed');
    await send({alias:{lid:'61@lid',pn:'12025550106@s.whatsapp.net'}});
    assert.equal(headers().length,5);
    assert.equal(archiveRows(packets).length,0);
});

test('restored offline history resumes only on the new connection after desktop reauthorization',{timeout:5000},async t=>{
    const {until,write,simulate,packets}=await run(t,'private');
    const grant=async()=>{write(allPrivate);write(readBook);await until('desktop-book');};
    await grant();
    simulate('reconnect');await until('online');await until('archive-query');
    simulate('proceed');await until('archive-ready');
    simulate({syncType:3,chats:[{id:directPeer}],messages:[privateRow('on reconnect')]});
    await until('flushed');
    assert(!packets.some(p=>p.state==='private-directory' || p.state==='private-batch'));
    await grant();
    simulate({upsert:[]});await until('flushed');
    assert.deepEqual(packets.filter(p=>p.state==='private-directory').flatMap(p=>p.chats),[{phone:'+12025550101',at:0}]);
    assert.deepEqual(archiveRows(packets).map(r=>r.key),['on reconnect']);
});

test('interrupted automatic history waits for renewal and backs off twice before stopping',{timeout:6000},async t=>{
    const {until,write,simulate,calls,packets}=await run(t,'private',false,{clock:true});
    const advance=async ms=>{simulate({advance:ms});await until('advanced');};
    const attempts=()=>calls.filter(x=>x==='sync-attempt').length;
    write({...allPrivate,initialSync:true});
    await until('sync-attempt');
    simulate('reconnect');await until('online');await until('archive-query');
    simulate('proceed');await until('archive-ready');
    await advance(30000);
    assert(!packets.some(p=>p.state==='private-sync' && p.result!=='requested'));
    write(allPrivate);write(readBook);await until('desktop-book');
    await advance(30000);
    assert.equal(packets.filter(p=>p.state==='private-sync').at(-1).result,'scheduled');
    simulate({upsert:[privateRow('live during cooldown')]});await until('flushed');
    assert.deepEqual(archiveRows(packets).map(r=>r.key),['live during cooldown']);
    await advance(840000-1);
    assert.equal(attempts(),1);
    await advance(1);
    assert.equal(attempts(),2);
    await advance(45000);
    const scheduled=packets.filter(p=>p.state==='private-sync').at(-1);
    assert.deepEqual([scheduled.result,scheduled.attempt,scheduled.delaySeconds],['scheduled',2,1755]);
    await advance(1755000-1);
    assert.equal(attempts(),2);
    await advance(1);
    assert.equal(attempts(),3);
    await advance(45000);
    assert.equal(packets.filter(p=>p.state==='private-sync').at(-1).result,'timeout');
    await advance(3600000);
    assert.equal(attempts(),3);
});

test('late history cancels the scheduled retry and manual requests do not repeat',{timeout:6000},async t=>{
    const {until,write,simulate,calls,packets}=await run(t,'private',false,{clock:true});
    const advance=async ms=>{simulate({advance:ms});await until('advanced');};
    const updates=()=>packets.filter(p=>p.state==='private-sync').map(p=>p.result);
    write({...allPrivate,initialSync:true});await until('sync-attempt');
    await advance(45000);
    assert.equal(updates().at(-1),'scheduled');
    simulate({syncType:6,peerDataRequestSessionId:'session1',messages:[privateRow('late')]});
    await until('flushed');
    assert.equal(updates().at(-1),'received');
    await advance(900000);
    assert.equal(calls.filter(x=>x==='sync-attempt').length,1);
    write({action:'desktop-retry-sync'});await until('sync-attempt');
    await advance(45000);
    assert.equal(updates().at(-1),'timeout');
    await advance(900000);
    assert.equal(calls.filter(x=>x==='sync-attempt').length,2);
});

for(const [code,result] of [[2,'declined'],[4,'unsupported'],[5,'scheduled']])
test('phone response governs automatic history recovery: '+result,{timeout:5000},async t=>{
    const {until,write,simulate,calls,packets}=await run(t,'private',false,{clock:true});
    write({...allPrivate,initialSync:true});await until('sync-attempt');
    // A refusal can arrive after the initial timeout.
    if(code===2){simulate({advance:45000});await until('advanced');}
    simulate({historyResponse:code});await until('flushed');
    assert.equal(packets.filter(p=>p.state==='private-sync').at(-1).result,result);
    simulate({advance:900000});await until('advanced');
    assert.equal(calls.filter(x=>x==='sync-attempt').length,code===5?2:1);
});

test('a silent desktop cannot release the previous private grant by timeout',{timeout:5000},async t=>{
    const {until,simulate,write,calls}=await run(t,'private',false,{clock:true});
    write({...allPrivate,initialSync:true});await until('sync-attempt');
    simulate('reconnect');await until('online');await until('archive-query');
    simulate('proceed');await until('archive-ready');
    simulate({advance:45000});await until('session-error');
    assert.equal(calls.filter(x=>x==='sync-attempt').length,1);
});

test('a confirmed manual request replaces a pending automatic recovery',{timeout:5000},async t=>{
    const {until,write,simulate,calls,packets}=await run(t,'private',false,{clock:true});
    write({...allPrivate,initialSync:true});await until('sync-attempt');
    simulate({advance:45000});await until('advanced');
    assert.equal(packets.filter(p=>p.state==='private-sync').at(-1).result,'scheduled');
    write({action:'desktop-retry-sync'});await until('sync-attempt');
    simulate({advance:45000});await until('advanced');
    simulate({advance:900000});await until('advanced');
    assert.equal(calls.filter(x=>x==='sync-attempt').length,2);
    assert.equal(packets.filter(p=>p.state==='private-sync').at(-1).result,'timeout');
});

test('a numbered gap keeps the request open; out-of-order repair cancels the timer',{timeout:5000},async t=>{
    const {until,write,simulate,calls,packets}=await run(t,'private',false,{clock:true});
    const last=()=>packets.filter(p=>p.state==='private-sync').at(-1);
    const page=async (chunkOrder,progress)=>{
        simulate({syncType:6,peerDataRequestSessionId:'session1',chunkOrder,progress,messages:[privateRow('page'+chunkOrder)]});
        await until('flushed');
    };
    const advance=async ms=>{simulate({advance:ms});await until('advanced');};
    write({...allPrivate,initialSync:true});await until('sync-attempt');
    await advance(40000);
    await page(0,25);
    assert.equal(last().progress,25);
    await advance(40000); // still making progress, past the original timeout
    await page(2,100);
    assert.deepEqual([last().result,last().gap],['receiving',true]);
    await advance(40000);
    await page(2,100); // duplicates cannot keep the request open forever
    simulate({syncType:3,progress:100,messages:[privateRow('bootstrap')]});await until('flushed');
    simulate({syncType:6,peerDataRequestSessionId:'other',chunkOrder:1,progress:100});await until('flushed');
    await advance(5000);
    assert.deepEqual([last().result,last().gap],['scheduled',true]);
    await page(1,50);
    assert.equal(last().result,'received');
    await advance(30000);
    await page(2,100);
    assert.equal(packets.filter(p=>p.state==='private-sync' && p.result==='received').length,1);
    await advance(1800000);
    assert.equal(calls.filter(x=>x==='sync-attempt').length,1);
});

test('missing final page triggers recovery; only the new session can complete it',{timeout:5000},async t=>{
    const {until,write,simulate,calls,packets}=await run(t,'private',false,{clock:true});
    const last=()=>packets.filter(p=>p.state==='private-sync').at(-1);
    const advance=async ms=>{simulate({advance:ms});await until('advanced');};
    write({...allPrivate,initialSync:true});await until('sync-attempt');
    simulate({syncType:6,peerDataRequestSessionId:'session1',progress:30,messages:[privateRow('first')]});
    await until('flushed');
    await advance(45000);
    assert.equal(last().result,'scheduled');
    simulate({upsert:[privateRow('live')]});await until('flushed');
    await advance(855000);
    assert.deepEqual([last().result,last().attempt],['requested',1]);
    simulate({syncType:6,peerDataRequestSessionId:'session1',progress:100});await until('flushed');
    assert.equal(last().result,'requested');
    simulate({syncType:6,peerDataRequestSessionId:'session2',progress:100,messages:[privateRow('missing')]});
    await until('flushed');
    assert.equal(last().result,'received');
    assert.deepEqual(archiveRows(packets).map(r=>r.key),['first','live','missing']);
    await advance(3600000);
    assert.equal(calls.filter(x=>x==='sync-attempt').length,2);
});

for(const refused of [false,true])
test('reconnect within cooldown after '+(refused?'refusal stays stopped':'success queues catch-up'),{timeout:6000},async t=>{
    const {until,write,simulate,calls,packets}=await run(t,'private',false,{clock:true});
    const advance=async ms=>{simulate({advance:ms});await until('advanced');};
    write({...allPrivate,initialSync:true});await until('sync-attempt');
    simulate(refused?{historyResponse:2}:{syncType:6,peerDataRequestSessionId:'session1',progress:100,messages:[privateRow('first')]});
    await until('flushed');
    simulate('reconnect');await until('online');await until('archive-query');
    simulate('proceed');await until('archive-ready');
    write(allPrivate);write(readBook);await until('desktop-book');
    await advance(30000);
    assert.equal(packets.filter(p=>p.state==='private-sync').at(-1).result,refused?'declined':'scheduled');
    await advance(870000);
    assert.equal(calls.filter(x=>x==='sync-attempt').length,refused?1:2);
});

test('restarted helper needs a fresh grant and retains the remaining backoff and retry budget',{timeout:5000},async t=>{
    const {until,write,simulate,calls,packets}=await run(t,'private',false,{clock:true,retry:2});
    const advance=async ms=>{simulate({advance:ms});await until('advanced');};
    const last=()=>packets.filter(p=>p.state==='private-sync').at(-1);
    await advance(60000);
    assert.equal(last(),undefined);
    write({...allPrivate,initialSync:true});
    await until('private-sync');
    assert.deepEqual([last().result,last().delaySeconds,last().attempt],['scheduled',1680,2]);
    await advance(1680000);
    assert.deepEqual([last().result,last().attempt],['requested',2]);
    simulate({syncType:6,peerDataRequestSessionId:'session1',progress:55,messages:[privateRow('partial')]});
    await until('flushed');await advance(45000);
    assert.equal(last().result,'partial');
    await advance(3600000);
    assert.equal(calls.filter(x=>x==='sync-attempt').length,1);
    simulate({syncType:6,peerDataRequestSessionId:'session1',progress:100});
    await until('flushed');
    assert.equal(last().result,'received');
});

test('withdrawn scope cancels scheduled history and cannot resume from stale packets',{timeout:5000},async t=>{
    const {until,write,simulate,calls,packets}=await run(t,'private',false,{clock:true});
    write({...allPrivate,initialSync:true});await until('sync-attempt');
    simulate({advance:45000});await until('advanced');
    assert.equal(packets.filter(p=>p.state==='private-sync').at(-1).result,'scheduled');
    write({action:'sync-settings'});write(readBook);await until('desktop-book');
    simulate({syncType:6,peerDataRequestSessionId:'session1',progress:100,messages:[privateRow('withdrawn')]});
    await until('flushed');
    simulate({advance:3600000});await until('advanced');
    assert.equal(calls.filter(x=>x==='sync-attempt').length,1);
    assert.deepEqual(archiveRows(packets),[]);
});
