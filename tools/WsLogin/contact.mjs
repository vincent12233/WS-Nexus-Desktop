const address=phone=>phone.slice(1)+'@s.whatsapp.net';
const number=jid=>/^([1-9]\d{6,14})(?::\d+)?@s\.whatsapp\.net$/.exec(jid)?.[1];
const label=value=>typeof value==='string' && value.length<=256 ? value.replace(/[\0-\x1f\x7f]/g,' ').trim() : '';

// The URL supplied by the device stays in this process. Never follow a redirect.
export async function portraitData(socket,phone,signal,thumbnail=false,permitted=()=>true){
    try{
        const raw=await socket.profilePictureUrl(address(phone),thumbnail?'preview':'image',10000);
        if(!raw || signal?.aborted || !permitted())return '';
        const url=new URL(raw);
        if(url.protocol!=='https:' || url.username || url.password || url.port ||
            !/\.(?:whatsapp\.net|fbcdn\.net|whatsapp\.com)$/.test(url.hostname))return '';
        const timeout=AbortSignal.timeout(10000);
        const response=await fetch(url,{redirect:'error',signal:signal?AbortSignal.any([signal,timeout]):timeout});
        if(!response.ok || !response.body)return '';
        const chunks=[];
        let size=0;
        for await(const chunk of response.body){
            size+=chunk.length;
            if(size>(thumbnail?512:4096)*1024)return '';
            chunks.push(chunk);
        }
        return Buffer.concat(chunks).toString('base64');
    }catch{ return ''; }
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
    async function lookup({request,phone,photo,connectionId:id,cancel,thumbnail=false}){
        if(!active() || id!==connectionId || !/^[0-9a-f]{32}$/.test(request))return;
        if(cancel){
            for(const controller of lookups.values())if(controller.request===request)controller.abort();
            return;
        }
        if(typeof thumbnail!=='boolean')return;
        lookups.get(thumbnail)?.abort();
        const controller=new AbortController();
        controller.request=request;
        lookups.set(thumbnail,controller);
        const {signal}=controller;
        const permitted=()=>ready() && active() && !signal.aborted && /^\+[1-9]\d{6,14}$/.test(phone) && !own({phone,identity:address(phone)}) &&
            includes(phone) && (photo===false && !thumbnail || (photo===true && media()));
        const approved=permitted() && await allowed(address(phone));
        const valid=()=>approved && permitted() && permits(address(phone));
        const data=photo && valid()?await portraitData(socket,phone,signal,thumbnail,valid):'';
        if(lookups.get(thumbnail)===controller)lookups.delete(thumbnail);
        if(signal.aborted || !active())return;
        const header={request,connectionId,phone,thumbnail};
        if(valid()){
            const card=thumbnail?null:seen.get(phone);
            emit('desktop-contact',{...header,result:'ok',name:card?.name,pushname:card?.pushname,data});
        }else emit('desktop-contact',{...header,result:'unavailable'});
    }
    function reset(){
        generation++;page=undefined;truncated=false;seen.clear();
        for(const controller of lookups.values())controller.abort();
        lookups.clear();
    }
    return {observe,directory,lookup,book,reset};
}
