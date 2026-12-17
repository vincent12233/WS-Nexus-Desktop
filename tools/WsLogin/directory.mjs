// Ask for participating group headers only. Never request participant or description children.
async function headers(query) {
    const result=await query({tag:'iq',attrs:{type:'get',xmlns:'w:g2',to:'@g.us'},
        content:[{tag:'participating',attrs:{}}]},20000);
    if(result?.attrs?.type==='error' || !Array.isArray(result?.content) || result.content.some(n=>n?.tag==='error'))
        return {result:'invalid'};
    const containers=result.content.filter(n=>n?.tag==='groups');
    if(containers.length!==1)return {result:'invalid'};
    const [groups]=containers;
    if(groups.content!=null && !Array.isArray(groups.content))return {result:'invalid'};
    return {groups:groups.content??[]};
}

const normalize=s=>s.normalize('NFC').replace(/\s+/gu,' ').trim();
function header(node){
    if(node.tag!=='group' || typeof node.attrs?.subject!=='string')return;
    const title=node.attrs.subject.trim(),raw=node.attrs.id;
    if(!title || title.length>256 || typeof raw!=='string' || !/^[0-9]{5,20}(?:-[0-9]{5,20})?(?:@g\.us)?$/.test(raw))return;
    return {id:raw.endsWith('@g.us')?raw:raw+'@g.us',title};
}
export async function findTargetGroup(query,target,pinned=''){
    const result=await headers(query);
    if(!result.groups)return result;
    const matches=new Map();
    for(const n of result.groups){
        const item=header(n);
        if(!item){
            if(!pinned && n.tag==='group' && typeof n.attrs?.subject==='string' && normalize(n.attrs.subject)===normalize(target))return {result:'invalid'};
            continue;
        }
        if(pinned?item.id===pinned:normalize(item.title)===normalize(target))matches.set(item.id,item.title);
    }
    if(matches.size!==1)return {result:matches.size?'ambiguous':'missing'};
    const [jid,title]=matches.entries().next().value;
    return {result:'match',jid,title:pinned?title:target};
}
export async function joinedDirectory(query){
    const result=await headers(query);
    if(!result.groups)return result;
    const entries=new Map();
    for(const node of result.groups){
        if(node?.tag!=='group')return {result:'invalid'};
        const item=header(node);
        if(!item || (entries.has(item.id) && entries.get(item.id).title!==item.title))return {result:'invalid'};
        entries.set(item.id,item);
    }
    if(entries.size>5000)return {result:'too-large'};
    return {result:'catalog',groups:[...entries.values()]};
}
