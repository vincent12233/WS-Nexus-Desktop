// Each instance belongs to one socket. Only archive metadata survives a reconnect.
const jid=value=>typeof value==='string'?value.replace(/:\d+(?=@)/,''):'';
const direct=id=>/^\d+@(lid|s\.whatsapp\.net)$/.test(id);
const identifiable=id=>direct(id) || /^[\d-]+@g\.us$/.test(id);
export function archiveGate(saved=[],save=()=>{},clock=()=>Math.floor(Date.now()/1000),strictAliases=false,allowUnclassified){
    const states=new Map(saved),aliases=new Map(),changed=new Set(),confirmed=new Set();
    const ambiguous=new Set();
    const unmatched={lid:new Set(),pn:new Set()};
    const keysFor=id=>id.endsWith('@lid')?unmatched.lid:unmatched.pn;
    for(const id of states.keys())if(direct(id))keysFor(id).add(id);
    let ready=false,dirty=false,pending=false;
    function flush(){
        pending=false;if(!dirty)return;dirty=false;save([...states]);
    }
    function persist(){dirty=true;if(!pending){pending=true;queueMicrotask(flush);}}
    function link(a,b){
        a=jid(a);b=jid(b);
        if(direct(a) && direct(b) && a.endsWith('@lid')!==b.endsWith('@lid')){
            if(aliases.has(a) && aliases.get(a)!==b || aliases.has(b) && aliases.get(b)!==a){
                for(const id of [a,b,aliases.get(a),aliases.get(b)])if(id)ambiguous.add(id);
            }
            aliases.set(a,b);aliases.set(b,a);
            keysFor(a).delete(a);keysFor(b).delete(b);
        }
    }
    function set(id,blocked){
        const old=states.get(id)??0;
        // -1 = archived. A positive time is the earliest safe boundary after unarchiving.
        const next=blocked?-1:old===-1?clock():old;
        if(next!==old){
            states.set(id,next);
            if(direct(id) && !aliases.has(id))keysFor(id).add(id);
            persist();
        }
    }
    function observe(chat,history=false){
        const id=jid(chat?.id);if(!identifiable(id))return;
        link(id,chat.pnJid??chat.phoneNumber);link(id,chat.lidJid??chat.accountLid);
        if(typeof chat.archived!=='boolean')return;
        if(history && (ready || changed.has(id) || (!chat.archived && states.get(id)===-1)))return;
        if(!history)confirmed.add(id);
        if(!history && !ready)changed.add(id);
        set(id,chat.archived);
        const alt=aliases.get(id);if(alt){if(!history && !ready)changed.add(alt);if(!history)confirmed.add(alt);set(alt,chat.archived);}
    }
    function snapshot(blocked,include){
        const covered=new Set(blocked.map(jid));
        for(const id of [...covered])if(aliases.has(id))covered.add(aliases.get(id));
        for(const id of new Set([...states.keys(),...covered])){
            if(!changed.has(id) && (!include || include(id)))set(id,covered.has(id));
        }
        ready=true;
    }
    function permits(address,other,at){
        const id=jid(address);if(!identifiable(id))return false;
        link(id,other);
        const ids=[id,aliases.get(id)].filter(Boolean);
        if(strictAliases && ids.some(key=>ambiguous.has(key)))return false;
        if(!ready && !ids.some(key=>confirmed.has(key))){
            // Only an explicit, current private scope covering both archive states
            // can accept an unclassified peer. Never relax a known boundary below.
            const phone=ids.find(key=>key.endsWith('@s.whatsapp.net'));
            if(!phone || other && !ids.includes(jid(other)) || !allowUnclassified?.(phone,aliases.get(phone)))return false;
        }
        if(needsAlias(id))return false;
        return ids.every(key=>{
            const bound=states.get(key)??0;
            return bound!==-1 && (!at || Number(at)>bound);
        });
    }
    function needsAlias(id){
        id=jid(id);
        if(!direct(id) || aliases.has(id))return false;
        return (id.endsWith('@lid')?unmatched.pn:unmatched.lid).size>0;
    }
    // A denied regular read can mean an unknown state or an old unarchive
    // boundary. Neither is evidence of a currently archived conversation.
    function archived(peer,key){
        const alt=aliases.get(peer);
        if(!ready || !direct(peer) || needsAlias(peer) || ambiguous.has(peer) || ambiguous.has(alt))return false;
        for(const address of [key?.remoteJid,key?.remoteJidAlt]){
            if(address && jid(address)!==peer && jid(address)!==alt)return false;
        }
        const ids=alt?[peer,alt]:[peer];
        return ids.some(id=>states.get(id)===-1) && ids.every(id=>
            states.get(id)===-1 || !states.has(id) && !confirmed.has(id));
    }
    return {observe,link,snapshot,needsAlias,permits,archived,flush,get ready(){return ready;}};
}

// Read a verified regular_low index from version zero without changing the SDK's own patch cursor.
export async function archiveSnapshot(socket,auth,live){
    // The SDK can downgrade an incomplete patch to a warning. Such a collection cannot authorize ingestion.
    const logger={trace(){},debug(){},warn(){throw Error('incomplete archive index');}};
    const {extractSyncdPatches,decodeSyncdSnapshot,decodePatches,newLTHashState}=await import('@whiskeysockets/baileys/lib/Utils/chat-utils.js');
    const name='regular_low',blocked=new Set();
    let state=newLTHashState();
    const key=async id=>(await auth.keys.get('app-state-sync-key',[id]))[id];
    function apply(map){
        for(const {index,syncAction} of Object.values(map)){
            if(!['archive','unarchive'].includes(index[0]))continue;
            const id=jid(index[1]);if(!identifiable(id))continue;
            const flag=syncAction.value?.archiveChatAction?.archived??(index[0]==='archive');
            if(flag)blocked.add(id);else blocked.delete(id);
        }
    }
    do{
        if(!live())throw Error('socket changed');
        const prev=state.version;
        const reply=await socket.query({tag:'iq',attrs:{to:'@s.whatsapp.net',xmlns:'w:sync:app:state',type:'set'},
            content:[{tag:'sync',attrs:{},content:[{tag:'collection',attrs:{name,version:String(prev),return_snapshot:String(!prev)}}]}]},20000);
        const node=reply.content?.find(x=>x.tag==='sync')?.content?.find(x=>x.tag==='collection' && x.attrs.name===name);
        if(!node || reply.attrs.type!=='result' || node.attrs.type==='error' || node.content?.some?.(x=>x.tag==='error'))throw Error('archive index unavailable');
        const part=(await extractSyncdPatches(reply,{}))[name];
        if(!part)throw Error('missing archive collection');
        if(part.snapshot){const result=await decodeSyncdSnapshot(name,part.snapshot,key,undefined,true,logger);state=result.state;blocked.clear();apply(result.mutationMap);}
        if(part.patches.length){const result=await decodePatches(name,part.patches,state,key,{},undefined,logger,true);state=result.state;apply(result.mutationMap);}
        if(!part.hasMorePatches){
            if(!state.version && node.attrs.version!=='0' && node.attrs.type!=='success')throw Error('archive state not confirmed');
            if(node.attrs.version!=null && Number(node.attrs.version)>state.version)throw Error('incomplete archive index');
            return [...blocked];
        }
        if(state.version<=prev)throw Error('incomplete archive pages');
    }while(live());
    throw Error('socket changed');
}
