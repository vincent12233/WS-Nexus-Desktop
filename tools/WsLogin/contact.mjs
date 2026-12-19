const address=phone=>phone.slice(1)+'@s.whatsapp.net';
const number=jid=>/^([1-9]\d{6,14})(?::\d+)?@s\.whatsapp\.net$/.exec(jid)?.[1];
const label=value=>typeof value==='string' && value.length<=256 ? value.replace(/[\0-\x1f\x7f]/g,' ').trim() : '';

// The URL supplied by the device stays in this process. Never follow a redirect.
export async function portraitData(socket,phone,signal,thumbnail=false,permitted=()=>true,transient=()=>{}){
    try{
        const raw=await socket.profilePictureUrl(address(phone),thumbnail?'preview':'image',10000);
        if(!raw || signal?.aborted || !permitted())return '';
        const url=new URL(raw);
        if(url.protocol!=='https:' || url.username || url.password || url.port ||
            !/\.(?:whatsapp\.net|fbcdn\.net|whatsapp\.com)$/.test(url.hostname))return '';
        const timeout=AbortSignal.timeout(10000);
        const response=await fetch(url,{redirect:'error',signal:signal?AbortSignal.any([signal,timeout]):timeout});
        if(response.status===408 || response.status===429 || response.status>=500)transient(response.status);
        if(!response.ok || !response.body)return '';
        const chunks=[];
        let size=0;
        for await(const chunk of response.body){
            size+=chunk.length;
            if(size>(thumbnail?512:4096)*1024)return '';
            chunks.push(chunk);
        }
        return Buffer.concat(chunks).toString('base64');
    }catch(error){
        const status=error?.output?.statusCode;
        if(!signal?.aborted && (status===408 || status===429 || status>=500 || error?.name==='TimeoutError' ||
            ['ECONNRESET','ETIMEDOUT','EAI_AGAIN'].includes(error?.cause?.code??error?.code)))transient(status);
        return '';
    }
}

const lidOf=jid=>/^(\d{1,22})(?::\d+)?@lid$/.exec(jid)?.[1];
const limit=10000;

// One short-lived cache per connection. A book request reads existing private
// events only. It never asks the phone for history or probes unfamiliar numbers.
export function deviceContacts(socket,{connectionId,emit,allowed,permits,active,includes,media,manualBatch,
    all=()=>false,own=()=>false,ready=()=>true,archiveWork}){
    const seen=new Map(),lookups=new Map();
    let page,truncated=false,generation=0;
    function save(phone,name,pushname,lid){
        const jid=address(phone);
        if(!includes(phone) || own({identity:lid||jid,phone}) || !permits(jid,lid))return;
        const previous=seen.get(phone);
        const row={phone,uid:lid||previous?.uid||jid,
            name:name===undefined?previous?.name||'':label(name),
            pushname:pushname===undefined?previous?.pushname||'':label(pushname)};
        seen.delete(phone);
        if(seen.size>=limit){seen.delete(seen.keys().next().value);truncated=true;}
        seen.set(phone,row);
    }
    async function contacts(rows,mappings=[]){
        if(!active() || !rows.length)return;
        // An approved history batch may arrive while the initial archive index is loading.
        if(!ready()){
            if(!all())return;
            const grant=generation;
            await archiveWork?.();
            if(grant!==generation || !active() || !ready() || !all())return;
        }
        const aliases=new Map();
        for(const pair of mappings){
            const lid=lidOf(pair.lid),pn=number(pair.pn);
            if(lid && pn)aliases.set(lid,aliases.has(lid)&&aliases.get(lid)!==pn?null:pn);
        }
        for(const row of rows){
            const pn=number(row.id),other=number(row.phoneNumber),id=lidOf(row.id),alt=lidOf(row.lid);
            if(!pn && !id || row.phoneNumber && (!other || pn && pn!==other) || id && alt && id!==alt)continue;
            const lid=id||alt;
            const mapped=aliases.get(lid);
            if(mapped===null || mapped && (pn||other) && mapped!==(pn||other))continue;
            const phone=pn||other||mapped;
            if(phone)save('+'+phone,row.name,row.notify,lid && lid+'@lid');
        }
    }
    socket.ev.on('contacts.upsert',contacts);
    socket.ev.on('contacts.update',contacts);
    socket.ev.on('messaging-history.set',batch=>{
        if(!manualBatch(batch))void contacts(batch.contacts??[],batch.lidPnMappings);
    });
    function directory(people){
        // These chat numbers have already been resolved by the history reader.
        // A chat title must not overwrite a device contact's own saved name.
        if(!active() || !all())return;
        for(const {phone,name} of people)if(!seen.get(phone)?.name)save(phone,name||undefined);
    }
    function observe(phone,item){
        if(item.key?.fromMe===false && active() && (item.pushName || !seen.has(phone)))save(phone,undefined,item.pushName);
    }
    function book({request,offset,connectionId:id,cancel}){
        if(!active() || id!==connectionId || !/^[0-9a-f]{32}$/.test(request))return;
        if(cancel){if(page?.request===request)page=undefined;return;}
        const header={connectionId,request,offset};
        const unavailable=()=>emit('desktop-book',{...header,result:'unavailable',rows:[],more:false,truncated:false});
        if(!all() || !ready()){page=undefined;return unavailable();}
        if(offset===0)page={request,offset,phones:[...seen.keys()].reverse(),truncated};
        if(page?.request!==request || offset!==page.offset)return unavailable();
        // Freeze row order between calls. Skip withdrawn contacts even if this
        // means advancing past more than one source page to fill a result.
        const rows=[];
        while(page.phones.length && rows.length<200){
            const row=seen.get(page.phones.pop());
            if(row && includes(row.phone) && permits(address(row.phone),row.uid))rows.push(row);
        }
        page.offset+=rows.length;
        const more=page.phones.length>0;
        emit('desktop-book',{...header,result:'ok',rows,more,truncated:page.truncated});
        if(!more)page=undefined;
    }
    async function lookup({request,phone,photo,connectionId:id,cancel,thumbnail=false,capture=false,publicName=false}){
        if(!active() || id!==connectionId || !/^[0-9a-f]{32}$/.test(request) ||
            typeof thumbnail!=='boolean' || typeof capture!=='boolean' || typeof publicName!=='boolean' || publicName && !capture)return;
        const slot=capture?'capture':thumbnail?'preview':'contact';
        const previous=lookups.get(slot);
        if(cancel){
            if(previous?.request===request)previous.abort();
            return;
        }
        previous?.abort();
        const controller=new AbortController();
        controller.request=request;
        lookups.set(slot,controller);
        const {signal}=controller;
        const permitted=()=>ready() && active() && !signal.aborted && typeof phone==='string' && /^\+[1-9]\d{6,14}$/.test(phone) &&
            !own({phone,identity:address(phone)}) && includes(phone) && (!capture || thumbnail || publicName && photo===false) &&
            (photo===false && !thumbnail || (photo===true && media()));
        const approved=permitted() && await allowed(address(phone));
        const valid=()=>approved && permitted() && permits(address(phone));
        let retryPhoto;
        const failed=status=>{if(capture)retryPhoto=status===429?'limited':'transient';};
        const data=photo && valid()?await portraitData(socket,phone,signal,thumbnail,valid,failed):'';
        if(lookups.get(slot)===controller)lookups.delete(slot);
        if(signal.aborted || !active())return;
        const header={request,connectionId,phone,thumbnail,capture};
        if(publicName)header.publicName=true;
        if(valid()){
            const card=thumbnail && !publicName?null:seen.get(phone);
            const pushname=card && permits(address(phone),card.uid)?card.pushname:undefined;
            if(retryPhoto)header.retryPhoto=retryPhoto;
            emit('desktop-contact',{...header,result:'ok',name:capture?undefined:card?.name,pushname,data});
        }else emit('desktop-contact',{...header,result:'unavailable'});
    }
    function reset(){
        generation++;page=undefined;truncated=false;seen.clear();
        for(const controller of lookups.values())controller.abort();
        lookups.clear();
    }
    return {observe,directory,lookup,book,reset};
}

// A participant can carry both a phone JID and a LID. Compare every
// supplied address of the same type before using even an inline profile.
export function memberIdentity(jid,phoneNumber,lid){
    if(typeof jid!=='string')return;
    const primaryPhone=number(jid),primaryLid=lidOf(jid);
    if(!primaryPhone && !primaryLid)return;
    const otherPhone=typeof phoneNumber==='string' && number(phoneNumber);
    const otherLid=typeof lid==='string' && lidOf(lid);
    if(phoneNumber!=null && (!otherPhone || primaryPhone && otherPhone!==primaryPhone) ||
        lid!=null && (!otherLid || primaryLid && otherLid!==primaryLid))return;
    const pn=primaryPhone || otherPhone,local=primaryLid || otherLid;
    return {identity:local?local+'@lid':pn+'@s.whatsapp.net',phone:pn?'+'+pn:''};
}

export function memberName(row){
    for(const value of [row.notify,row.pushName,row.pushname,row.name,row.verifiedName,row.verified_name,
        row.verifiedBizName,row.displayName,row.shortName,row.formattedName,row.participant_username,row.username]){
        if(typeof value!=='string')continue;
        const text=value.trim();
        if(text && text.length<=120 && !/[\p{Cc}]/u.test(text) &&
            !/^[+\d\s().-]+$/.test(text) && !/@(?:s\.whatsapp\.net|lid|c\.us|g\.us)$/i.test(text))return text;
    }
    return '';
}

// One visible username for the exact member, never a directory or contact search.
async function visibleUsername(socket,identity,valid){
    if(!socket.executeUSyncQuery)return '';
    let timer;
    try{
        const {USyncQuery,USyncUser}=await import('@whiskeysockets/baileys');
        if(!valid())return '';
        const query=new USyncQuery().withUsernameProtocol().withContext('background')
            .withUser(new USyncUser().withId(identity));
        const result=await Promise.race([socket.executeUSyncQuery(query),
            new Promise(resolve=>{timer=setTimeout(resolve,5000);})]);
        const rows=result?.list;
        return rows?.length===1 && rows[0].id===identity ? memberName({username:rows[0].username}):'';
    }catch{return '';}
    finally{clearTimeout(timer);}
}

// A command can only supplement a previously observed member of a watched group.
// Never map opaque ids to numbers here. A new watch must prove membership again.
export function monitorProfiles(socket,{emit,selected,own}){
    const entries=new Map(),phones=new Map();
    const key=(jid,id)=>jid+'/'+id;
    let enabled=false,current;
    function active(entry){
        return enabled && entry && !entry.left && !entry.conflict && selected(entry.jid,entry.token) &&
            entries.get(key(entry.jid,entry.identity))===entry;
    }
    function discard(entry){
        if(!entry)return;
        entries.delete(key(entry.jid,entry.identity));
        if(!entry.left)phones.delete(key(entry.jid,entry.phone));
        if(current?.entry===entry)current.controller.abort();
    }
    function conflict(entry){
        if(!entry)return;
        entry.conflict=true;
        if(current?.entry===entry)current.controller.abort();
    }
    function prune(selection,allow){
        enabled=allow;
        for(const row of entries.values())if(!enabled || selection.get(row.jid)!==row.token)discard(row);
    }
    function observe(jid,token,row,roster=false){
        if(!enabled || !selected(jid,token) || own(row))return;
        const {identity,phone}=row;
        const k=key(jid,identity),old=entries.get(k),peer=phone?phones.get(key(jid,phone)):null;
        if(row.kind==='退群'){
            discard(old);
            discard(peer);
            // Do not let an older in-flight roster restore a departed member.
            if(entries.size>=20000)discard(entries.values().next().value);
            entries.set(k,{jid,token,identity,phone,left:true});
            return;
        }
        if(!/^\+[1-9]\d{6,14}$/.test(phone) || roster && old?.left)return;
        if(old && !old.left && old.phone!==phone || peer && peer.identity!==identity){
            conflict(old);
            conflict(peer);
            return;
        }
        if(old && !old.left){
            if(!old.name)old.name=memberName(row);
            return;
        }
        if(entries.size>=20000)discard(entries.values().next().value);
        const entry={jid,token,identity,phone,name:memberName(row)};
        entries.set(k,entry);
        phones.set(key(jid,phone),entry);
    }
    // A future contact update or sender label may fill a name missing from
    // the initial lookup. Only one reply per explicitly requested missing name.
    function label(entry,name){
        if(!name || !active(entry))return;
        entry.name=name;
        if(!entry.waitForName)return;
        entry.waitForName=null;
        const {jid,token,identity,phone}=entry;
        emit('group-profile-name',{jid,token,identity,phone,name});
    }
    const normalized=value=>typeof value==='string'?value.replace(/:\d+(?=@)/,''):'';
    function contacts(rows){
        if(!enabled || !entries.size || !Array.isArray(rows))return;
        const cards=new Map();
        for(const row of rows)if(row?.id)cards.set(normalized(row.id),row);
        for(const entry of entries.values()){
            if(entry.left || entry.conflict)continue;
            const pn=address(entry.phone);
            const card=cards.get(entry.identity) || cards.get(pn);
            if(!card)continue;
            if(card.isMe || card.isBlocked || card.phoneNumber && normalized(card.phoneNumber)!==pn ||
                card.number && card.number!==entry.phone && card.number!==entry.phone.slice(1) ||
                card.lid && entry.identity!==pn && normalized(card.lid)!==entry.identity ||
                own({identity:normalized(card.lid)||entry.identity,phone:entry.phone})){
                conflict(entry);
                continue;
            }
            label(entry,memberName(card));
        }
    }
    // The relay exposes a sender label on the group envelope. No message
    // content, private chats, history batches or decryption are needed.
    function header({attrs}){
        if(!enabled || !attrs)return;
        const sender=entries.get(key(attrs.from,normalized(attrs.participant)));
        const alias=entries.get(key(attrs.from,normalized(attrs.participant_lid)));
        // A changed LID may not be in the identity index. The previously
        // approved phone still identifies which pending lookup to invalidate.
        const hasLid=attrs.participant_lid || lidOf(attrs.participant);
        const pn=hasLid && (number(attrs.participant) || number(attrs.participant_pn));
        const linked=pn && phones.get(key(attrs.from,'+'+pn));
        const entry=sender || alias || linked;
        if(!active(entry))return;
        const who=memberIdentity(attrs.participant,attrs.participant_pn,attrs.participant_lid);
        if(!who || who.phone && who.phone!==entry.phone || who.identity!==entry.identity || own(who)){
            conflict(sender);
            conflict(alias);
            conflict(linked);
            return;
        }
        label(entry,memberName({notify:attrs.notify,participant_username:attrs.participant_username}));
    }
    socket.ev.on('contacts.upsert',contacts);
    socket.ev.on('contacts.update',contacts);
    socket.ws.on('CB:message',header);
    async function lookup(cmd){
        const {request,jid,token,identity,phone,photo}=cmd;
        if(typeof request!=='string' || !/^[0-9a-f]{32}$/.test(request) || !selected(jid,token))return;
        const entry=entries.get(key(jid,identity));
        if(cmd.cancel){
            if(current?.request===request && current.entry===entry)current.controller.abort();
            if(entry?.waitForName===request)entry.waitForName=null;
            return;
        }
        const fields={request,jid,token,identity,phone};
        if(!active(entry) || entry.token!==token || entry.phone!==phone || own(entry) ||
            typeof photo!=='boolean' || typeof cmd.name!=='boolean'){
            emit('group-profile',{...fields,result:'unavailable',name:'',data:''});
            return;
        }
        current?.controller.abort();
        const controller=new AbortController();
        current={controller,entry,request};
        const valid=()=>!controller.signal.aborted && active(entry) && !own(entry);
        entry.waitForName=null;
        const wantName=cmd.name;
        const [username,data]=await Promise.all([
            wantName && !entry.name?visibleUsername(socket,identity,valid):'',
            photo?portraitData(socket,phone,controller.signal,true,valid):''
        ]);
        if(current?.controller===controller)current=undefined;
        if(!valid())return;
        const name=wantName?entry.name || username:'';
        if(wantName && !name)entry.waitForName=request;
        emit('group-profile',{...fields,result:'ok',name,data});
    }
    function close(){
        prune(null,false);
        socket.ev.off('contacts.upsert',contacts);
        socket.ev.off('contacts.update',contacts);
        socket.ws.off('CB:message',header);
    }
    return {observe,lookup,prune,close,get enabled(){return enabled;}};
}
