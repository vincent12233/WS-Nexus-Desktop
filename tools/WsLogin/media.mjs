import {createHash,randomUUID} from 'node:crypto';
import {privateAck,privateContent} from './private-chat.mjs';

export const limit=8*1024*1024;
const fields={image:'imageMessage',document:'documentMessage',audio:'audioMessage',video:'videoMessage'};
const incoming={imageMessage:['image','image','图片.jpg','image/jpeg'],documentMessage:['document','document','附件','application/octet-stream'],
    audioMessage:['audio','audio','语音.ogg','audio/ogg'],videoMessage:['document','video','视频.mp4','video/mp4'],
    ptvMessage:['document','ptv','视频.mp4','video/mp4'],stickerMessage:['image','sticker','贴图.webp','image/webp']};
export function mediaInbox(emit,download,active,permits=()=>true,remember){
    const pending=new Map();
    let processing,busy=false;
    function offer(item,phone,notify=false,archived=false,history=false,room){
        if(!active())return;
        const k=item?.key,at=Number(item?.messageTimestamp);
        if(typeof k?.id!=='string' || !k.id || k.id.length>160 || typeof k.fromMe!=='boolean' || !Number.isSafeInteger(at) || at<=0)return;
        const content=privateContent(item,room?.jid??phone.slice(1)+'@s.whatsapp.net',k.remoteJid?.endsWith('@lid')?k.remoteJid:'');
        for(const [field,[kind,downloadType,fallback,mime]] of Object.entries(incoming)){
            const msg=content?.[field];
            if(!msg || msg.viewOnce)continue;
            const size=Number(msg.fileLength);
            const issue=reason=>room?emit('group-media-error',{...room,reason}):emit('private-media-error',{phone,reason});
            if(!Number.isSafeInteger(size) || size<1 || size>limit){issue('size');return;}
            const ack=room?undefined:privateAck(item);
            const info=room?{...room,id:k.id,at,outgoing:false}:{phone,key:k.id,outgoing:k.fromMe,ack,archived,history:history||undefined,reactions:item.desktopReactions};
            const row={...info,notify,at,kind,name:(msg.fileName||fallback).slice(0,160),
                mime:(msg.mimetype||mime).slice(0,120),caption:typeof msg.caption==='string'?msg.caption.slice(0,16000):''};
            if(!permits(row))return;
            for(const {row:prior} of pending.values()){
                if(room){
                    if(prior.jid===room.jid && prior.token===room.token && prior.id===k.id)return;
                    continue;
                }
                if(prior.phone!==phone || prior.outgoing!==k.fromMe || prior.key!==k.id || prior.archived!==archived)continue;
                // A live copy may arrive during history approval or download. Keep one set of bytes.
                if(!history){prior.history=undefined;prior.notify||=notify;}
                if(ack!==undefined && (prior.ack===undefined || ack>=1 && ack>prior.ack || ack===-1 && (prior.ack===0 || prior.ack===1))){
                    prior.ack=ack;
                    // The desktop may already have the file and decline the pending offer.
                    emit('desktop-ack',{phone,id:k.id,outgoing:true,archived,ack});
                }
                return true;
            }
            // Count both offers awaiting approval and approved jobs, reserving space for live messages.
            if(pending.size>=(history?64:256)){
                if(!busy)issue('busy');
                busy=true;return;
            }
            if(pending.size<64)busy=false;
            const token=randomUUID();
            pending.set(token,{msg,row,size,downloadType,issue,key:k});
            if(room)emit('group-media-offer',{...info,request:token,name:row.name,mime:row.mime});
            else emit('private-media-offer',{token,...info});
            return true;
        }
    }
    async function drain(){
        for(;;){
            let token;
            for(const [id,entry] of pending){
                if(!entry.approved)continue;
                token??=id;
                if(!entry.row.history){token=id;break;}
            }
            if(!token)break;
            const {row,msg,size,downloadType,issue,key}=pending.get(token);
            const allowed=()=>pending.has(token) && active() && permits(row);
            try{
                if(!allowed())continue;
                const parts=[];let total=0;
                for await(const chunk of await download(msg,downloadType)){
                    if(!allowed())break;
                    total+=chunk.length;if(total>size)throw Error('length');
                    parts.push(chunk);
                }
                if(!allowed())continue;
                const bytes=Buffer.concat(parts);
                if(total!==size || !createHash('sha256').update(bytes).digest().equals(Buffer.from(msg.fileSha256??[])))throw Error('integrity');
                pending.delete(token); // Once serialized, a later echo needs its own receipt check.
                remember?.(row.phone,key,row.at);
                await emit(row.jid?'group-media':'private-media',{...row,data:bytes.toString('base64')});
            }catch{if(allowed())issue('download');}
            finally{pending.delete(token);}
        }
        processing=undefined;
    }
    function take(token,allow){
        const entry=pending.get(token);
        if(!entry || entry.approved)return;
        if(!allow){pending.delete(token);return;}
        entry.approved=true;
        return processing??=Promise.resolve().then(drain);
    }
    function clear(historyOnly=false){
        for(const [token,entry] of pending)if(!historyOnly || entry.row.history)pending.delete(token);
        busy=false;
    }
    function recheck(){
        for(const [token,entry] of pending)if(!permits(entry.row))pending.delete(token);
    }
    return {offer,take,clear,recheck,group:(item,room)=>offer(item,'',true,false,false,room)};
}

export async function sendMedia(socket,cmd,group){
    const caption=cmd.text??'';
    if(typeof caption!=='string' || caption.length>1024 || caption.includes('\0') || (caption && cmd.kind==='audio'))
        throw Error('invalid attachment caption');
    if(group!==undefined ? !/^[0-9]{5,20}(?:-[0-9]{5,20})?@g\.us$/.test(group) : !/^\+[1-9]\d{6,14}$/.test(cmd.phone))
        throw Error('invalid recipient');
    if(!/^[A-F0-9]{32}$/.test(cmd.id) || !Object.hasOwn(fields,cmd.kind) ||
        typeof cmd.data!=='string' || cmd.data.length>4*Math.ceil(limit/3) || typeof cmd.name!=='string' || cmd.name.length>160 ||
        typeof cmd.mime!=='string' || cmd.mime.length>120)throw Error('invalid attachment');
    const bytes=Buffer.from(cmd.data,'base64');
    if(!bytes.length || bytes.length>limit)throw Error('invalid attachment length');
    const content={[cmd.kind]:bytes,mimetype:cmd.mime};
    if(caption)content.caption=caption;
    if(cmd.kind==='audio')content.ptt=true;
    if(cmd.kind==='document')content.fileName=cmd.name;
    const peer=group??cmd.phone.slice(1)+'@s.whatsapp.net';
    const result=await socket.sendMessage(peer,content,{messageId:cmd.id});
    const sent=result && privateContent(result,peer)?.[fields[cmd.kind]];
    if(result?.key?.id!==cmd.id || result.key.fromMe!==true || result.key.remoteJid!==peer ||
        !sent || (sent.caption??'')!==caption)throw Error('unconfirmed attachment');
    return Number(result.messageTimestamp);
}
