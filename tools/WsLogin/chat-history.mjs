import {privateText} from './private-chat.mjs';

const user=/^([1-9]\d{6,14})(?::\d+)?@s\.whatsapp\.net$/;
const lid=/^\d+(?::\d+)?@lid$/;
const number=jid=>user.exec(jid??'')?.[1];
const base=jid=>typeof jid==='string'?jid.replace(/:\d+(?=@)/,''):'';

// Baileys history is newest first. Reverse only ties before splitting IPC batches
// so recent media keeps priority and the newest text wins each second.
function* historyOrder(messages){
    for(let end=0;end<messages.length;){
        const start=end++,at=Number(messages[start].messageTimestamp);
        while(end<messages.length && Number(messages[end].messageTimestamp)===at)end++;
        for(let i=end;i>start;)yield messages[--i];
    }
}

export async function directHistory(batch,lookup,deliver,active,allowed=()=>true,permits=()=>true,archived,{onMedia,onMissing,withReactions,remember}={}) {
    if(!active())return;
    const mappings=new Map(),directory=new Map();
    function link(a,b){
        if(number(a))[a,b]=[b,a];
        const phone=number(b),alias=base(a);
        if(!phone || !lid.test(alias))return;
        mappings.set(alias,mappings.has(alias) && mappings.get(alias)!==phone?null:phone);
    }
    // Any item may carry the missing number. Resolve the whole page before reading bodies.
    for(const pair of batch.lidPnMappings??[])link(pair.lid,pair.pn);
    for(const chat of batch.chats??[])link(chat.id,number(chat.id)?chat.lidJid||chat.accountLid:chat.pnJid||chat.phoneNumber);
    for(const {key} of batch.messages??[])if(key?.remoteJidAlt)link(key.remoteJid,key.remoteJidAlt);
    async function resolve(jid,alt){
        const phone=number(jid);
        if(phone){
            if(lid.test(alt) && mappings.get(base(alt))!==phone)return;
            return !alt || lid.test(alt) || number(alt)===phone?phone:undefined;
        }
        if(!lid.test(jid))return;
        jid=base(jid);
        if(!mappings.has(jid)){
            try{mappings.set(jid,number(await lookup(jid)));}catch{mappings.set(jid,undefined);}
        }
        return mappings.get(jid);
    }
    for(const chat of batch.chats??[]){
        if(!active())return;
        const phone=await resolve(chat.id,chat.pnJid);
        if(!phone || !await allowed(phone+'@s.whatsapp.net',chat.id))continue;
        directory.set(phone,{phone:'+'+phone,name:String(chat.displayName||chat.name||'').slice(0,160),at:Number(chat.conversationTimestamp)||0});
    }
    const all=[...directory.values()];
    for(let i=0;i<all.length && active();i+=100)await deliver({people:all.slice(i,i+100).filter(r=>permits(r.phone.slice(1)+'@s.whatsapp.net')),texts:[]});
    // Keep even a batch of heavily escaped Unicode messages below the native IPC limit.
    let texts=[],keys=[],length=0;
    async function flush(){
        const rows=texts.filter((r,i)=>{
            if(!(r.archived?archived(r.phone):permits(r.phone.slice(1)+'@s.whatsapp.net',null,r.at)))return false;
            remember?.(r.phone,keys[i],r.at);
            return true;
        });
        if(rows.length)await deliver({people:[],texts:rows});
        texts=[];keys=[];length=0;
    }
    const messages=batch.messages??[];
    for(const msg of batch.syncType==null?messages:historyOrder(messages)){
        if(!active())return;
        const jid=msg.key?.remoteJid;
        const phone=await resolve(jid,msg.key?.remoteJidAlt);
        if(!phone){
            if(lid.test(jid) && !msg.key.remoteJidAlt && mappings.get(base(jid))===undefined)onMissing?.(msg);
            continue;
        }
        const alias=lid.test(jid)?jid:lid.test(msg.key.remoteJidAlt)?msg.key.remoteJidAlt:'';
        const regular=await allowed(phone+'@s.whatsapp.net',alias,msg.messageTimestamp);
        if(!active())return;
        if(!regular && !archived?.('+'+phone,msg.key))continue;
        const peer=phone+'@s.whatsapp.net';
        const original=msg.reactions?.length && withReactions?await withReactions(msg,peer):msg;
        const row=privateText(original,peer,base(alias));
        if(!row){onMedia?.(original,'+'+phone,!regular);continue;}
        if(!regular)row.archived=true;
        const size=JSON.stringify(row).length;
        if(texts.length && (length+size>240000 || texts.length>=96))await flush();
        texts.push(row);length+=size;
        if(remember)keys.push(msg.key);
    }
    if(texts.length && active())await flush();
}
