import test from 'node:test';
import assert from 'node:assert/strict';
import {directHistory} from './chat-history.mjs';

test('directory creates existing direct threads without a first live message; mixed history is scoped',async()=>{
    const peer='12025550121@s.whatsapp.net',alias='12345@lid',chunks=[];
    const key={remoteJid:alias,id:'same',fromMe:false};
    await directHistory({lidPnMappings:[{lid:alias,pn:peer}],
        chats:[{id:alias,name:'Sample'},{id:'987654@g.us'},{id:'status@broadcast'}],
        messages:[{key,messageTimestamp:100,message:{conversation:'fixture'}},
            {key:{...key,remoteJid:'987654@g.us'},get message(){throw Error('group body accessed');}}]},
        async()=>{throw Error('unexpected mapping request');},p=>chunks.push(p),()=>true);
    assert.deepEqual(chunks[0].people,[{phone:'+12025550121',name:'Sample',at:0}]);
    assert.equal(chunks[1].texts[0].key,'same');
    assert.equal(chunks[1].texts.length,1);
});
test('cancelled or unresolved scope cannot produce texts',async()=>{
    const result=[];
    const batch={chats:[{id:'223344@lid'}],messages:[{key:{remoteJid:'223344@lid'},get message(){throw Error('unresolved body');}}]};
    await directHistory(batch,async()=>null,p=>result.push(p),()=>true);
    await directHistory(batch,async()=>null,p=>result.push(p),()=>false);
    assert.deepEqual(result,[]);
});

test('history resolves LID device suffixes and keeps only the visible private reply',async()=>{
    const peer='12025550121@s.whatsapp.net',rows=[];
    const msg=(id,remoteJid,message)=>({key:{remoteJid,id,fromMe:false},messageTimestamp:123,message});
    const reply={interactiveResponseMessage:{body:{text:'选项一'},nativeFlowResponseMessage:{paramsJson:'secret'}}};
    await directHistory({lidPnMappings:[{lid:'336@lid',pn:peer}],messages:[
        msg('r','336:2@lid',reply),msg('hidden','336@lid',{viewOnceMessage:{message:reply}}),
        msg('undo','336@lid',{protocolMessage:{type:0},conversation:'deleted'})
    ]},async()=>null,b=>rows.push(...b.texts),()=>true);
    assert.deepEqual(rows.map(r=>[r.key,r.phone,r.body]),[['r','+12025550121','选项一']]);
});

test('a later valid mapping rescues earlier history, while unresolved or conflicting aliases stay private',async()=>{
    const peer='12025550121@s.whatsapp.net',rows=[],lookups=[];
    const msg=(id,remoteJid,remoteJidAlt)=>({key:{id,remoteJid,remoteJidAlt,fromMe:false},messageTimestamp:123,
        get message(){assert.ok(!id.startsWith('blocked'));return {conversation:id};}});
    await directHistory({chats:[{id:'33@lid',name:'A'}],messages:[
        msg('first','33:4@lid'),msg('second','33@lid',peer),msg('third','34@lid'),msg('fourth',peer,'34@lid'),
        msg('blocked-1','35@lid',peer),msg('blocked-2','35@lid','12025550122@s.whatsapp.net'),msg('blocked-3','36@lid')
    ]},async jid=>{lookups.push(jid);return null;},batch=>rows.push(...batch.people,...batch.texts),()=>true);
    assert.deepEqual(rows.map(r=>r.name??r.key),['A','first','second','third','fourth']);
    assert.ok(rows.every(r=>r.phone==='+12025550121'));
    assert.deepEqual(lookups,['36@lid']);
});

test('history waits for the previous batch and stops if the connection changes while blocked',async()=>{
    const messages=Array.from({length:100},(_,i)=>({key:{id:String(i),remoteJid:'12025550121@s.whatsapp.net',fromMe:false},
        messageTimestamp:123,message:{conversation:'test'}}));
    const batches=[];
    let active=true,release;
    const done=directHistory({messages},async()=>null,data=>{
        batches.push(data.texts.length);
        if(batches.length===1)return new Promise(resolve=>{release=resolve;});
    },()=>active);
    await new Promise(resolve=>setImmediate(resolve));
    active=false;release();await done;
    assert.deepEqual(batches,[96]);
});

test('automatic history keeps a same-second reply last even across a batch boundary',async()=>{
    const messages=Array.from({length:98},(_,i)=>({
        key:{remoteJid:'12025550121@s.whatsapp.net',id:String(i),fromMe:i===0},
        messageTimestamp:i<97?123:122,message:{conversation:'text'}
    }));
    const batches=[];
    await directHistory({syncType:0,messages},async()=>null,data=>batches.push(data.texts),()=>true);
    assert.deepEqual(batches.map(b=>b.length),[96,2]);
    assert.deepEqual(batches.flat().map(r=>r.key),[...Array.from({length:97},(_,i)=>String(96-i)),'97']);
    assert.equal(batches[1][0].outgoing,true);
    assert.equal(messages[0].key.id,'0');
});
