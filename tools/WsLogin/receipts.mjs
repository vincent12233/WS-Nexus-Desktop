import {privateReaction} from './private-chat.mjs';

// Baileys 7 WebMessageInfo.Status uses 0..5 from ERROR to PLAYED.
// The desktop stores -1..4. Only an explicit own-message key can carry a status.
const base=value=>typeof value==='string'?value.replace(/:\d+(?=@)/,''):'';
const pn=/^[1-9]\d{6,14}@s\.whatsapp\.net$/;
const lid=/^\d{1,22}@lid$/;

function seconds(value){
    const at=Number(value);
    return typeof value!=='boolean' && Number.isSafeInteger(at) && at>0 && at<=253402300799?at:0;
}

function edit(message,at){
    if(!message || !at || message.messageContextInfo?.messageAssociation ||
        Object.keys(message).some(k=>!['conversation','extendedTextMessage','messageContextInfo'].includes(k)))return;
    const body=message.conversation || message.extendedTextMessage?.text;
    if(typeof body==='string' && body.length<=16000 && !body.includes('\0') && body.trim())return {change:'edit',body,at};
}

// Baileys puts the original ID in the outer key. The nested key of a
// REVOKE stub (1) belongs to the control packet, not to the removed text.
function revision(key,update){
    if(!key || !update)return;
    if(update.messageStubType===1 && update.message===null){
        const actor=update.key;
        if(actor && (base(actor.remoteJid)!==base(key.remoteJid) || actor.fromMe!==key.fromMe || actor.participant))return;
        return {change:'revoke',at:0};
    }
    if(!update.messageStubType && update.message?.editedMessage)
        return edit(update.message.editedMessage.message,seconds(update.messageTimestamp));
}

export function deskReceipts({socket,emit,allowed,archive,includes,live,receiving,groupChat,watch,selected,includeArchived,waitForNumber,checkPrivate,canSync,privateEcho,selfAddress}){
    // Each member of a large group can acknowledge the same message. Keep only
    // the strongest evidence per message for the current watch token.
    const members=new Map();
    async function report(key,status,member=false,change,grant=includeArchived,retry){
        const id=key?.id;
        const ack=key?.fromMe===true && Number.isInteger(status) && status>=0 && status<=5;
        if(!ack && !change || !live() || typeof key?.fromMe!=='boolean' ||
            typeof id!=='string' || !id || id.length>160 || /[\s@\p{Cc}]/u.test(id))return;
        if(change && privateEcho)key=privateEcho({key}).key;
        const jid=base(key.remoteJid);
        const fields=ack && {id,outgoing:true,ack:status-1};
        if(groupChat){
            const token=watch(jid);
            if(!token || !selected(jid,token) || (!member && status>2))return;
            const message=jid+'/'+token+'/'+id;
            if(member && members.get(message)>=status)return;
            if(!await allowed(jid) || !selected(jid,token) || !archive.permits(jid))return;
            if(member){
                if(members.get(message)>=status)return;
                if(members.size>=256 && !members.has(message))members.delete(members.keys().next().value);
                members.set(message,status);
            }
            emit('desktop-ack',{...fields,jid,token});
            return;
        }
        if(key.participant || !receiving())return;
        const other=base(key.remoteJidAlt);
        if(change && (selfAddress?.(jid) || selfAddress?.(other)))return;
        let peer=jid;
        if(lid.test(jid)){
            peer=base(retry);
            if(!peer)try{peer=base(await socket.signalRepository.lidMapping.getPNForLID(jid));}catch{/* Retry once on a later mapping. */}
            if(!peer && retry===undefined){
                // Only the all-conversations grant may defer an unresolved LID's text.
                if(change?.body && !canSync?.())change=undefined;
                if(ack || change)waitForNumber?.(jid,value=>report(key,status,false,change,grant,value));
                return;
            }
            if(other && other!==peer)return;
        }else if(other && !lid.test(other) && other!==jid)return;
        if(!pn.test(peer))return;
        const phone='+'+peer.split('@')[0];
        const inScope=()=>live() && includes(phone);
        const alias=jid===peer?other:jid;
        if(!inScope() && !await checkPrivate?.(phone))return;
        const regular=await allowed(peer,alias);
        if(!inScope())return;
        const address={phone};
        if(!regular || !archive.permits(peer,alias)){
            if(!grant?.(phone,key))return;
            address.archived=true;
        }
        if(ack)emit('desktop-ack',{...fields,...address});
        if(change){
            const reaction=change.mine!==undefined;
            if(address.archived || archive.permits(peer,alias,reaction?Math.floor(change.at/1000):change.at))
                return emit(reaction?'desktop-reaction':'desktop-change',{...address,id,outgoing:key.fromMe,...change});
        }
    }

    // The SDK surfaces a successful server acknowledgement on the socket only.
    socket.ws.on('CB:ack,class:message',({attrs})=>{
        if(attrs?.class==='message' && !attrs.error && !attrs.participant)
            return report({remoteJid:attrs.from,id:attrs.id,fromMe:true},2);
    });
    socket.ev.on('messages.update',async rows=>{
        for(const {key,update} of rows)await report(key,update?.status,false,!groupChat && revision(key,update));
    });
    function react(key,reaction,grant){
        const original=base(key?.remoteJid),author=base(reaction?.key?.remoteJid);
        if(author!==original){
            // If the phone uses the other address, require report() to verify the LID mapping.
            if(key?.remoteJidAlt && base(key.remoteJidAlt)!==author)return;
            const [alias,peer]=lid.test(author)?[author,original]:[original,author];
            if(!lid.test(alias) || !pn.test(peer))return;
            key={...key,remoteJid:alias,remoteJidAlt:peer};
        }else if(lid.test(original) && !key.remoteJidAlt && pn.test(base(reaction.key.remoteJidAlt))){
            // report() compares this claimed number against the local LID mapping.
            key={...key,remoteJidAlt:reaction.key.remoteJidAlt};
        }
        const row=privateReaction(key,reaction);
        if(row)return report(key,null,false,row,grant);
    }
    if(!groupChat)socket.ev.on('messages.reaction',async rows=>{
        for(const {key,reaction} of rows)await react(key,reaction);
    });
    if(groupChat)socket.ev.on('message-receipt.update',async rows=>{
        for(const {key,receipt} of rows){
            // The SDK also reports other devices belonging to the sender.
            // Discard these and never forward any participant identity.
            const who=base(receipt?.userJid);
            const self=base(lid.test(who)?socket.user?.lid:socket.user?.id);
            if(self===who || !(pn.test(who) && pn.test(self) || lid.test(who) && lid.test(self)))continue;
            const status=Number(receipt.readTimestamp)>0?4:Number(receipt.receiptTimestamp)>0?3:null;
            await report(key,status,true);
        }
    });

    // Baileys can fold messages.update into an upsert. A revoke overwrites
    // the original key, so recover its target from the offline control packet.
    return function replayChange(item,type,grant){
        const {key,message}=item;
        if(!key || item.messageStubType)return;
        if(message?.reactionMessage){
            const {key:target,text,senderTimestampMs}=message.reactionMessage;
            if(!target || typeof target.fromMe!=='boolean' || target.participant)return;
            // The SDK normalizes live messages. Raw history may retain the sender's perspective.
            const original=key.fromMe===false && selfAddress?.(target.remoteJid)
                ?{...key,id:target.id,fromMe:!target.fromMe}:target;
            return react(original,{key,text,senderTimestampMs},grant);
        }
        if(message.editedMessage)return report(key,Object.hasOwn(item,'status')?item.status:null,false,revision(key,item),grant);
        const protocol=message.protocolMessage,target=protocol?.key;
        if((type!=='append' && type!=='history') || target?.fromMe!==true || target.participant || !target.remoteJid)return;
        // ProtocolMessage.key is from the sender's perspective, unlike the outer key.
        const destination=base(target.remoteJid);
        if(destination!==base(key.remoteJid) && (key.fromMe || !selfAddress(destination)))return;
        const at=protocol.timestampMs?seconds(Math.floor(Number(protocol.timestampMs)/1000)):seconds(item.messageTimestamp);
        const change=protocol.type===0?{change:'revoke',at}:protocol.type===14 && edit(protocol.editedMessage,at);
        if(change)return report({...key,id:target.id},null,false,change,grant);
    };
}
