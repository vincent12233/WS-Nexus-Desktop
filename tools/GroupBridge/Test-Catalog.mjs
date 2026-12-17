import assert from "node:assert/strict";
import vm from "node:vm";
import {readFile} from "node:fs/promises";

const source=await readFile(new URL("./Extension/catalog.js",import.meta.url),"utf8");
const title="Synthetic test group";
const one="123450000000123@g.us",two="12345-987654321@g.us";
const context={CSS:{escape:JSON.stringify},indexedDB:{databases:async()=>[]}};
const {inspect,lookupRange}=vm.runInNewContext(source+"\ngroupCatalog",context);
const resolveGroup=async (side,name)=>(await inspect(side,name)).jid??null;
function sidebar(ids, displayedTitle=title) {
    const labels=ids.map(value=>{
        const row={getAttribute:key=>key==="data-jid"?value:null,querySelector:()=>label};
        const label={closest:()=>row};
        return label;
    });
    return {querySelectorAll:sel=>sel.split(',').includes('[title='+JSON.stringify(displayedTitle)+']')?labels:[],contains:()=>true};
}
assert.equal(await resolveGroup(sidebar([one]),title),one);
assert.equal(await resolveGroup(sidebar([two]),title),two);
assert.equal(await resolveGroup(sidebar([one]),"Another group"),null);
assert.equal(await resolveGroup(sidebar([one,two]),title),null);
assert.equal(await resolveGroup(sidebar(["12345@s.whatsapp.net"]),title),null);
assert.equal(await resolveGroup(sidebar([]),title),null);
assert.equal(await resolveGroup(sidebar([one],"Test\u00a0\u00a0group"),"Test  group"),one);
assert.equal(await resolveGroup(sidebar([one],"Test group"),"Test  group"),null);
assert.equal(await resolveGroup(sidebar([one,two],"Test\u00a0\u00a0group"),"Test  group"),null);
console.log("PASS scoped directory rows, JID formats, duplicate titles, non-group ID and missing identity");

context.IDBKeyRange={only:value=>value};
assert.equal(lookupRange("chat","name",title),null);
assert.equal(lookupRange("contact",["name"],title),null);
const fakeIndex=(path, rows)=>({keyPath:path,getAllKeys:(key,limit)=>{
    assert.equal(limit,2);
    assert.equal(Array.isArray(key)?key.includes(title):key===title,true);
    const req={};
    queueMicrotask(()=>{req.result=rows;req.onsuccess();});
    return req;
}});
function useIndexes(mapping) {
    const names=Object.keys(mapping);
    context.indexedDB={
        databases:async()=>[{name:"model-storage"}],
        open:()=>{
            const req={};
            queueMicrotask(()=>{
                req.result={objectStoreNames:{contains:n=>names.includes(n)},close(){},
                    transaction:(_,mode)=>{
                        assert.equal(mode,"readonly");
                        return {objectStore:name=>({indexNames:Object.keys(mapping[name]),index:key=>mapping[name][key]})};
                    }};
                req.onsuccess();
            });
            return req;
        }
    };
}
useIndexes({"chat":{name:fakeIndex("name",[one])}});
assert.equal((await inspect(sidebar([null]),title)).reason,"no-index");
useIndexes({"group-metadata":{subject:fakeIndex(["subject"],[[one]])}});
assert.equal((await inspect(sidebar([]),title)).jid,one);
useIndexes({"chat":{groupName:fakeIndex(["type","name"],[one])}});
assert.equal((await inspect(sidebar([]),title)).jid,one);
assert.equal(JSON.stringify(lookupRange("chat",["type","name"],title)),JSON.stringify(["group",title]));
useIndexes({"group-metadata":{subject:fakeIndex("subject",[])}});
assert.equal((await inspect(sidebar([null]),title)).reason,"no-key");
useIndexes({"group-metadata":{subject:fakeIndex("subject",[one,two])}});
assert.equal((await inspect(sidebar([one]),title)).reason,"ambiguous");
useIndexes({"group-metadata":{subject:fakeIndex("subject",["99999@lid"])}});
assert.equal((await inspect(sidebar([one]),title)).reason,"invalid-key");
console.log("PASS scoped key-only subject lookup, typed compound indexes, diagnostics and conflict rejection");
