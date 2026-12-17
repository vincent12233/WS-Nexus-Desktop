// Only the exact group title, directory row identity and single-key group metadata index are eligible.
const groupCatalog = (() => {
    function jid(value) {
        return typeof value === "string" && /^[0-9]{5,20}(?:-[0-9]{5,20})?@g\.us$/.test(value) ? value : null;
    }
    function titleSpellings(title) {
        const plain=title.replaceAll("\u00a0"," ");
        return [...new Set([title,plain,plain.replace(/ {2,}/g,run=>"\u00a0".repeat(run.length))])];
    }
    function directoryRows(sidebar, titles) {
        const found = new Set();
        const selector=titles.map(title=>'[title='+CSS.escape(title)+']').join(',');
        for (const node of sidebar.querySelectorAll(selector)) {
            const row = node.closest('[role="row"],[role="listitem"]');
            if (!row || !sidebar.contains(row)) continue;
            // A row's preview can contain an unrelated name. Only accept the primary titled label.
            if (row.querySelector('span[title]') !== node) continue;
            found.add(row);
        }
        return [...found];
    }
    function rowJids(row) {
        return ["data-jid","data-chat-id","data-id"].map(key=>jid(row.getAttribute(key))).filter(Boolean);
    }
    function request(req) {
        return new Promise((resolve,reject)=>{
            req.onsuccess=()=>resolve(req.result);
            req.onerror=()=>reject(req.error);
        });
    }
    // Mixed stores qualify only with an exact group-type discriminator in the index.
    // getAllKeys reads primary keys only. Never fall back to reading record values.
    function lookupRange(store, path, title) {
        const groupStore=store==="group-metadata";
        const parts=Array.isArray(path)?path:[path];
        const values=[];
        let named=false,typed=false;
        for(const part of parts) {
            if(["subject","name","formattedTitle"].includes(part)){
                if(named)return null;
                named=true;
                values.push(title);
            } else if(part==="type"){
                typed=true;
                values.push("group");
            } else return null;
        }
        if(!named || (!groupStore && !typed))return null;
        return IDBKeyRange.only(Array.isArray(path)?values:values[0]);
    }
    async function lookup(titles) {
        if(!(await indexedDB.databases()).some(db=>db.name==="model-storage"))return {reason:"no-store"};
        const opening=indexedDB.open("model-storage");
        opening.onupgradeneeded=()=>opening.transaction.abort();
        const db=await request(opening);
        db.onversionchange=()=>db.close();
        try {
            const stores=["group-metadata","chat","contact"].filter(name=>db.objectStoreNames.contains(name));
            if(!stores.length)return {reason:"no-store"};
            const tx=db.transaction(stores,"readonly");
            const queries=[];
            for(const name of stores) {
                const store=tx.objectStore(name);
                for(const indexName of store.indexNames) {
                    const index=store.index(indexName);
                    for(const title of titles) {
                        const range=lookupRange(name,index.keyPath,title);
                        if(range)queries.push(request(index.getAllKeys(range,2)));
                    }
                }
            }
            if(!queries.length)return {reason:"no-index"};
            const results=await Promise.all(queries);
            if(results.some(keys=>keys.length>1))return {reason:"ambiguous"};
            const keys=results.flat();
            if(!keys.length)return {reason:"no-key"};
            const ids=keys.map(key=>jid(Array.isArray(key)&&key.length===1?key[0]:key));
            if(ids.some(id=>!id))return {reason:"invalid-key"};
            return {ids};
        } finally {db.close();}
    }
    async function inspect(sidebar,title) {
        const titles=titleSpellings(title);
        const rows=directoryRows(sidebar,titles);
        if(rows.length>1)return {reason:"ambiguous"};
        const index=await lookup(titles).catch(()=>({reason:"lookup-error"}));
        if(index.reason==="ambiguous" || index.reason==="invalid-key")return index;
        const current=directoryRows(sidebar,titles);
        if(current.length!==rows.length || current[0]!==rows[0])return {reason:"row-changed"};
        const ids=new Set([...(index.ids??[]),...(current.length?rowJids(current[0]):[])]);
        if(ids.size>1)return {reason:"ambiguous"};
        if(ids.size===1)return {jid:ids.values().next().value};
        return {reason:current.length?index.reason:"no-row"};
    }
    return {inspect,lookupRange};
})();
