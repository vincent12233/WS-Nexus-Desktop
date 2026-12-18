import {memberIdentity,memberName} from './contact.mjs';

// Decode sender metadata only within the scope selected by the caller.
const children = node => Array.isArray(node?.content) ? node.content : [];
const pn = /^([1-9]\d{6,14})(?::\d+)?@s\.whatsapp\.net$/;
const lid = /^(\d{1,22})(?::\d+)?@lid$/;
function member(node) {
    const a = node.attrs ?? {};
    const who=memberIdentity(a.jid,a.phone_number,a.lid);
    if(!who)throw new Error('invalid member identity');
    const name=memberName(a);
    return {...who,
        ...(name?{name}:{}),
        ...(typeof a.photo==='string' && a.photo.length<=3*1024*1024 && a.photo.startsWith('data:image/')?{photo:a.photo}:{})};
}

export function liveGroupSpeech(item,type) {
    const key=item?.key;
    if(type!=='notify' || !key || key.fromMe!==false || !key.id || key.id.length>160)return;
    const alt=key.participantAlt;
    const who=lid.test(alt)?memberIdentity(key.participant,undefined,alt):memberIdentity(key.participant,alt);
    if(!who)return;
    const msg=item.message?.ephemeralMessage?.message??item.message;
    if(!msg || item.messageStubType)return;
    const text=msg.conversation??msg.extendedTextMessage?.text??msg.imageMessage?.caption??msg.videoMessage?.caption??
        msg.documentMessage?.caption;
    const kind=msg.imageMessage?'图片':msg.videoMessage?'视频':msg.audioMessage?'语音':msg.documentMessage?'文件':'';
    const body=typeof text==='string' && text.trim()?text:kind?'['+kind+']':'';
    const at=Number(item.messageTimestamp);
    if(!body || body.length>65536 || !Number.isSafeInteger(at) || at<=0 || at>253402300799)return;
    return {jid:key.remoteJid,id:key.id,body,at,...who};
}

export async function readRoster(query, jid, {withRoles=false,exclude}={}) {
    const at = Math.floor(Date.now()/1000);
    const response = await query({tag:'iq', attrs:{to:jid,type:'get',xmlns:'w:g2'},
        content:[{tag:'query',attrs:{request:'interactive'}}]}, 20000);
    const nodes=children(response);
    const groups=nodes.filter(n=>n?.tag==='group');
    if(response?.attrs?.type==='error' || nodes.some(n=>n?.tag==='error') || groups.length!==1)
        throw new Error('invalid roster response');
    const [group]=groups;
    if (![jid,jid.split('@')[0]].includes(group.attrs?.id)) throw new Error('group mismatch');
    if (group.content != null && !Array.isArray(group.content)) throw new Error('invalid roster payload');
    const people = children(group).filter(p => p.tag==='participant').map(p=>{
        const row=member(p);
        if(withRoles)row.role=p.attrs.type==='superadmin'?'owner':p.attrs.type==='admin'?'admin':'member';
        return row;
    });
    if (people.length>4096 || new Set(people.map(p=>p.identity)).size!==people.length)
        throw new Error('invalid roster');
    const complete = typeof group.attrs.size==='string' && /^(0|[1-9]\d*)$/.test(group.attrs.size) && Number(group.attrs.size)===people.length;
    const rows=exclude?people.filter(p=>!exclude(p)):people;
    // Large inline avatars must not exceed the desktop pipe's per-packet limit.
    // Members without an inline image may still be checked individually.
    let available=4*1024*1024;
    for(const row of rows)if(row.photo){
        const bytes=Buffer.byteLength(JSON.stringify(row.photo));
        if(bytes>available)delete row.photo;
        else available-=bytes;
    }
    return {jid,at,people:rows,complete:complete && rows.length===people.length};
}

// A remove stanza also represents leaving voluntarily. Only compare verified ids of the same address type.
function removedByAnother(actor,participant){
    const ids=values=>values.filter(v=>pn.test(v)||lid.test(v)).map(v=>v.replace(/:\d+(?=@)/,''));
    const who=ids([actor.participant,actor.participant_pn]), whom=ids([participant.jid,participant.lid,participant.phone_number]);
    if(who.some(id=>whom.includes(id)))return false;
    return who.some(id=>whom.some(other=>id.split('@')[1]===other.split('@')[1]));
}
export function membershipNotice(node,jid) {
    if (node.tag!=='notification' || node.attrs.from!==jid || node.attrs.type!=='w:gp2') return [];
    const source=node.attrs.id, at=Number(node.attrs.t);
    if (!source || source.length>160 || !Number.isSafeInteger(at) || at<=0) throw new Error('invalid event source');
    const events=[];
    for (const action of children(node)) {
        if (!['add','remove','leave'].includes(action.tag)) continue;
        for (const p of children(action).filter(p=>p.tag==='participant'))
            events.push({jid,at,source,kind:action.tag==='add'?'进群':'退群',...member(p),
                ...(action.tag==='remove' && removedByAnother(node.attrs,p.attrs??{})?{removed:true}:{})});
    }
    return events;
}
