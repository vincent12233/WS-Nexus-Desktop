import assert from "node:assert/strict";
import {readFile} from "node:fs/promises";
import vm from "node:vm";

const source=await readFile(new URL("./Extension/worker.js",import.meta.url),"utf8");
let listener, badge, result;
const chrome={
    runtime:{id:"test",onMessage:{addListener:f=>listener=f},sendNativeMessage:async()=>{
        if (result instanceof Error) throw result;
        return {state:result};
    }},
    action:{setBadgeText:async args=>{badge=args.text;},setTitle:async()=>{}}
};
vm.runInNewContext(source,{chrome});
const sender={id:"test",frameId:0,origin:"https://web.whatsapp.com",tab:{id:5}};
for (const [state,expected] of [["ready","查"],["waiting","等"],["saved","✓"],["offline","离线"],["rejected","!"],[new Error("host unavailable"),"!"]]) {
    result=state;
    const response=await new Promise(resolve=>listener({op:"scope"},sender,resolve));
    assert.equal(response.state,state instanceof Error?"offline":state);
    assert.equal(badge,expected);
}
assert.equal(listener({op:"scope"},{...sender,frameId:1},()=>{}),false);
assert.equal(listener({op:"scope"},{...sender,origin:"https://example.org"},()=>{}),false);
console.log("PASS native host status and scope checks");

result="waiting";
assert.equal((await new Promise(resolve=>listener({op:"waiting",reason:"no-index"},sender,resolve))).state,"waiting");
assert.equal(listener({op:"waiting",reason:"untrusted details"},sender,()=>{}),false);
