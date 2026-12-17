import assert from 'node:assert/strict';
import test from 'node:test';
import {desktopHistory} from './desktop-history.mjs';

const connectionId='initial',jid='123456789@g.us',token='f'.repeat(32);
const command={connectionId,action:'desktop-history',jid,token,request:'1'.repeat(32),
    anchor:{at:1730000000,key:'A',outgoing:true}};
const info={syncType:6,peerDataRequestSessionId:'peer-operation'};
function setup(){
    const results=[];
    const history=desktopHistory({
        connectionId,onDemand:6,emit:(state,body)=>results.push({state,...body}),active:()=>true,
        groupChat:true,selected:(room,grant)=>room===jid && grant===token,
        archive:{permits:(room,alias,at)=>room===jid && at>=1729000000},allowed:async()=>true
    });
    const socket={fetchMessageHistory:async()=>info.peerDataRequestSessionId};
    return {results,history,socket};
}

test('history returns one bounded page of authorized text even with extra, invisible or stale records',async()=>{
    const {history,results,socket}=setup();
    await history.command(command,socket);
    const row=(id,extra)=>({key:{remoteJid:jid,id,fromMe:false,participant:'1001@lid'},
        message:{extendedTextMessage:{text:id}},messageTimestamp:1729999999,...extra});
    const messages=[
        {key:{remoteJid:'not-selected@g.us',id:'other'},get message(){throw Error('private body accessed');}},
        row('A'),row('newer',{messageTimestamp:1730000001}),row('archived-period',{messageTimestamp:1728000000}),
        row('stub',{messageStubType:12}),row('view',{message:{conversation:'hidden',viewOnceMessage:{}}}),
        row('too-long',{message:{conversation:'z'.repeat(16001)}}),
        ...Array.from({length:51},(_,i)=>row('valid'+i))
    ];
    await history.receive({...info,messages},socket);
    assert.deepEqual(results.map(r=>[r.state,r.result,r.texts.length]),[['desktop-history','returned',50]]);
    assert.deepEqual(results[0].texts.map(row=>row.id),Array.from({length:50},(_,i)=>'valid'+i));
    assert(!history.allow(info));
});

test('a delayed phone reply belongs to the expired operation, never to automatic archive replay',async t=>{
    t.mock.timers.enable({apis:['setTimeout']});
    const {history,results,socket}=setup();
    await history.command(command,socket);
    assert(history.allow(info));
    t.mock.timers.tick(45000);
    assert(history.owns(info));
    assert(!history.allow(info));
    await history.receive({...info,messages:[]},socket);
    assert.deepEqual(results.map(r=>[r.result,r.texts.length]),[['timeout',0]]);
});
