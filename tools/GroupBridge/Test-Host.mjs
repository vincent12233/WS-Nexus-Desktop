import {spawnSync} from "node:child_process";
import assert from "node:assert/strict";

const binary=process.argv[2];
const origin="chrome-extension://fdekpdccnepdjckffhgilmnlldookhlb/";
function send(message) {
    const payload=Buffer.from(JSON.stringify(message));
    const length=Buffer.alloc(4);
    length.writeUInt32LE(payload.length);
    const result=spawnSync(binary,[origin],{input:Buffer.concat([length,payload]),timeout:10000});
    assert.equal(result.status,0);
    assert.equal(result.stdout.readUInt32LE(),result.stdout.length-4);
    return JSON.parse(result.stdout.subarray(4));
}
const scope=send({op:"scope"});
assert.deepEqual(scope,{state:"ready",title:"WSNexus synthetic bridge test"});
assert.equal(send({op:"waiting",reason:"no-index"}).state,"waiting");
assert.equal(send({op:"waiting",reason:"unsupported"}).state,"rejected");
const observe={op:"observe",title:scope.title,jid:"123456789012345@g.us"};
for (const invalid of [
    {...observe,title:"Out of scope"},
    {...observe,jid:"123456789012345@s.whatsapp.net"},
    {...observe,members:[]}
]) assert.equal(send(invalid).state,"rejected");
assert.equal(send(observe).state,"saved");
assert.equal(send(observe).state,"saved");
assert.equal(send({...observe,jid:"999990000011111@g.us"}).state,"rejected");
assert.equal(spawnSync(binary,["chrome-extension://invalid/"]).status,64);
console.log("PASS native framing, scoped configuration, title and JID checks, extra field rejection, replay, conflict, allowed extension");
