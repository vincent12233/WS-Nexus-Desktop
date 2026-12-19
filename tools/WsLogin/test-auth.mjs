import assert from 'node:assert/strict';
import {randomBytes} from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {pathToFileURL} from 'node:url';

const {openAuth,inboxIdentity}=await import(pathToFileURL(path.resolve(process.argv[2],'auth.mjs')));
const phone={id:'12025550101:2@s.whatsapp.net'};
assert.equal(inboxIdentity(phone),inboxIdentity({id:'12025550101:9@s.whatsapp.net'}));
assert.equal(inboxIdentity(phone,{id:'12025550102@s.whatsapp.net'}),'');
assert.equal(inboxIdentity({id:'1001@lid'}),'');
const dir=fs.mkdtempSync(path.join(os.tmpdir(),'WSNexus-SyntheticAuth-'));
try{
    const key=randomBytes(32);
    let auth=openAuth(dir,key);
    const marker='synthetic-session-marker';
    auth.save({me:{id:marker}});
    assert.equal(auth.historyRetry(),0);
    auth.markHistoryRequested(1000,2);
    await auth.state.keys.set({'pre-key':{'7':{private:Buffer.from(marker)}}});
    const persisted=fs.readFileSync(path.join(dir,'device.sealed'));
    assert.ok(!persisted.includes(Buffer.from(marker)));
    auth=openAuth(dir,key);
    assert.equal(auth.state.creds.me.id,marker);
    assert.equal(auth.historyRetry(),2);
    auth.clearHistoryRetry();
    auth=openAuth(dir,key);
    assert.equal(auth.historyRequested(),1000);
    assert.equal(auth.historyRetry(),0);
    auth.markHistoryRequested(2000,1);
    auth.markHistoryRequested(3000);
    assert.equal(openAuth(dir,key).historyRetry(),0);
    assert.equal((await auth.state.keys.get('pre-key',['7']))['7'].private.toString(),marker);
    assert.throws(()=>openAuth(dir,randomBytes(32)));
    await auth.state.keys.set({'pre-key':{'7':null}});
    assert.equal((await openAuth(dir,key).state.keys.get('pre-key',['7']))['7'],undefined);
    auth.revoke();
    assert.equal(openAuth(dir,key).state.creds.me,undefined);
    console.log('PASS encrypted persistence, reconnect state, key deletion, wrong-key rejection and revocation');
}finally{
    for(const name of fs.readdirSync(dir))fs.unlinkSync(path.join(dir,name));
    fs.rmdirSync(dir);
}
