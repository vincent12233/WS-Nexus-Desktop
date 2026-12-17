import {privateText} from './private-chat.mjs';

const plain=jid=>typeof jid==='string'?jid.replace(/:\d+(?=@)/,''):'';
const authorId=jid=>typeof jid==='string' && /^(?:[1-9]\d{6,14}@s\.whatsapp\.net|\d{1,22}@lid)$/.test(jid);
const validId=id=>typeof id==='string' && id.length>0 && id.length<=160 && !/[\s@\p{Cc}]/u.test(id);

// Keep live and historical group text under the same content and sender rules.
export function groupText(item,desktop){
    const {id,participant,fromMe}=item.key??{};
    const message=item.message?.ephemeralMessage?.message??item.message;
    const body=message?.conversation??message?.extendedTextMessage?.text;
    const author=fromMe?'我':desktop?plain(participant || item.participant):participant;
    const at=Number(item.messageTimestamp);
    if(!id || !author || typeof body!=='string' || !body.trim() || body.length>65536 || !Number.isSafeInteger(at))return;
    if(desktop && (!validId(id) || typeof fromMe!=='boolean' || at<=0 || at>253402300799 ||
        (!fromMe && !authorId(author)) || item.messageStubType || message.viewOnceMessage || message.viewOnceMessageV2 ||
        body.length>16000 || body.includes('\0')))return;
    return {id,author,body,at,outgoing:!!fromMe};
}

// A request belongs to one socket and one approved conversation. The SDK returns
// a different ID for the peer operation. Only that ID can unlock its history.
export function desktopHistory({connectionId,emit,active,groupChat,includes,selected,allowed,archive,includeArchived,onDemand,withReactions,remember}){
    let pending;
    // A canceled or repeated page must never enter automatic private archive import.
    const manual=new Set();
    const owns=batch=>manual.has(batch.peerDataRequestSessionId);
    const granted=job=>active() && (groupChat?selected(job.jid,job.token):includes(job.phone));
    const permitted=(job,key,at=job.anchor.at)=>granted(job) && (job.scope.archived?
        includeArchived(job.phone,key):archive.permits(job.peer,key?.remoteJid??job.lid,at));
    function finish(job,result,texts=[]){
        if(job!==pending)return;
        clearTimeout(job.timer);
        pending=undefined;
        if(result && active())emit('desktop-history',{...job.scope,result,texts});
    }
    function cancel(){if(pending)finish(pending);}
    function allow(msg){
        return !!pending?.session && msg.syncType===onDemand && msg.peerDataRequestSessionId===pending.session && permitted(pending);
    }
    async function command(cmd,socket){
        const {connectionId:id,request,phone,jid,token,anchor}=cmd;
        if(id!==connectionId || !active() || typeof request!=='string' || !/^[a-f0-9]{32}$/.test(request))return;
        if(cmd.action==='desktop-history-cancel'){
            if(pending?.scope.request===request)cancel();
            return;
        }
        if(pending?.scope.request===request)return;
        const scope=groupChat?{request,jid,token}:{request,phone};
        const peer=groupChat?jid:typeof phone==='string' && /^\+[1-9]\d{6,14}$/.test(phone) && phone.slice(1)+'@s.whatsapp.net';
        const job={peer,scope,phone,jid,token,anchor};
        if(pending || !peer || !granted(job) || !validId(anchor?.key) || typeof anchor.outgoing!=='boolean' ||
           !Number.isSafeInteger(anchor.at) || anchor.at<=0 || anchor.at>253402300799 ||
           (groupChat && !anchor.outgoing && !authorId(anchor.author))){
            emit('desktop-history',{...scope,result:'unavailable',texts:[]});
            return;
        }
        pending=job;
        job.timer=setTimeout(()=>finish(job,'timeout'),45000);
        job.timer.unref();
        try{
            const regular=await allowed(peer,null,anchor.at);
            if(!regular){
                if(groupChat || !includeArchived?.(phone))return finish(job,'unavailable');
                scope.archived=true;
            }
            if(pending!==job || !permitted(job))return finish(job,'unavailable');
            const key={remoteJid:peer,fromMe:anchor.outgoing,id:anchor.key};
            if(groupChat && !anchor.outgoing)key.participant=anchor.author;
            const session=await socket.fetchMessageHistory(50,key,anchor.at*1000);
            if(typeof session!=='string' || !session || manual.has(session))return finish(job,'error');
            if(manual.size>=128)manual.delete(manual.values().next().value);
            manual.add(session);
            job.session=session;
        }catch{finish(job,'error');}
    }
    async function receive(batch,socket){
        const job=pending;
        if(!job || batch.peerDataRequestSessionId!==job.session || !job.session)return;
        try{
            if(!allow(batch))return finish(job,'unavailable');
            const peer=job.peer;
            if(!groupChat && batch.messages?.some(m=>plain(m?.key?.remoteJid).endsWith('@lid'))){
                const mapping=socket.signalRepository.lidMapping;
                job.lid=plain(await mapping.getLIDForPN(peer).catch(()=>''));
                if(!job.lid.endsWith('@lid'))job.lid='';
                if(job.lid)archive.link(peer,job.lid);
            }
            if(pending!==job || !permitted(job) || !job.scope.archived && batch.chats?.some(c=>c.archived &&
                (plain(c.id)===peer || plain(c.pnJid)===peer || job.lid && plain(c.id)===job.lid)))
                return finish(job,'unavailable');
            const texts=[],keys=[];
            for(const item of batch.messages??[]){
                const key=item?.key;
                if(!key || !validId(key.id) || key.id===job.anchor.key || item.messageStubType)continue;
                let row;
                if(groupChat){
                    if(key.remoteJid!==peer)continue;
                    row=groupText(item,true);
                }else{
                    const remote=plain(key.remoteJid),alt=plain(key.remoteJidAlt);
                    if(job.lid && remote.endsWith('@lid') && remote!==job.lid ||
                        alt.endsWith('@s.whatsapp.net') && alt!==peer)continue;
                    const original=item.reactions?.length && withReactions?await withReactions(item,peer):item;
                    const parsed=privateText(original,peer,job.lid);
                    if(!parsed || parsed.body.length>16000 || parsed.body.includes('\0'))continue;
                    row={id:parsed.key,body:parsed.body,at:parsed.at,outgoing:parsed.outgoing,ack:parsed.ack,reactions:parsed.reactions};
                }
                if(!row || row.at>job.anchor.at || !permitted(job,key,row.at))continue;
                texts.push(row);
                if(remember)keys.push(key);
                if(texts.length===50)break;
            }
            if(pending===job)keys.forEach((key,i)=>remember(job.phone,key,texts[i].at));
            finish(job,'returned',texts);
        }catch{finish(job,'error');}
    }
    return {command,receive,owns,allow,cancel,
        get expecting(){return !!pending && granted(pending);},
        recheck(){
            if(pending && (!granted(pending) || pending.session && !permitted(pending)))
                finish(pending,'unavailable');
        }
    };
}
