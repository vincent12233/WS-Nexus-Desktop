import test from 'node:test';
import assert from 'node:assert/strict';
import {EventEmitter} from 'node:events';
import {setImmediate as flush} from 'node:timers/promises';
import {deskReceipts} from './receipts.mjs';

const peer='12025550123@s.whatsapp.net',phone='+12025550123',group='12345678@g.us';
function setup(groupChat=false){
    const state={cutoff:0,live:true,allowed:true,token:'first',packets:[]};
    const socket={ev:new EventEmitter(),ws:new EventEmitter(),
        user:{id:'12025550121:2@s.whatsapp.net',lid:'8888:3@lid'},
        signalRepository:{lidMapping:{getPNForLID:async jid=>jid==='9999@lid'?peer:undefined}}};
    deskReceipts({socket,groupChat,live:()=>state.live,watch:jid=>jid===group?state.token:null,
        selected:(jid,token)=>state.live && token===state.token,
        emit:(event,row)=>state.packets.push({event,...row}),
        receiving:()=>true,includes:value=>value===phone,
        allowed:async()=>state.allowed,archive:{permits:(_peer,_alias,at)=>state.allowed && (!at || at>state.cutoff)},
        includeArchived:()=>state.archived});
    const key={fromMe:true,id:'a',remoteJid:groupChat?group:peer};
    state.change=(update,fields={})=>socket.ev.emit('messages.update',[{key:{...key,...fields},update}]);
    state.update=(status,fields)=>state.change({status},fields);
    state.member=(userJid,times)=>socket.ev.emit('message-receipt.update',[{key,receipt:{userJid,...times}}]);
    state.server=()=>socket.ws.emit('CB:ack,class:message',{attrs:{class:'message',id:key.id,from:key.remoteJid}});
    return state;
}

test('a receipt must identify the active, authorized private conversation and an outgoing message',async ()=>{
    const s=setup();
    s.server();
    await flush();
    s.update(3,{remoteJid:'9999:4@lid'});
    await flush();
    s.update(4);
    s.update(5);
    s.update(0);
    s.update(4,{fromMe:false});
    s.update(4,{remoteJid:group});
    s.update(4,{remoteJid:'12025550128@s.whatsapp.net'});
    s.update(4,{remoteJid:'9999@lid',remoteJidAlt:'12025550129@s.whatsapp.net'});
    s.update(4,{remoteJid:'55555@lid'});
    s.update('4');
    s.update(7);
    await flush();
    s.allowed=false;
    s.update(4);
    await flush();
    s.allowed=true;
    s.update(4);
    s.live=false;
    await flush();
    assert.deepEqual(s.packets,[1,2,3,4,-1].map(ack=>({event:'desktop-ack',phone,ack,id:'a',outgoing:true})));
});

test('member delivery and read are anonymous, exclude self, and expire when the group is reselected',async ()=>{
    const s=setup(true);
    s.server();
    s.member(peer,{receiptTimestamp:1});
    s.member('9999@lid',{readTimestamp:2});
    for(let i=0;i<400;i++)s.member(peer,{receiptTimestamp:1});
    s.member('8888@lid',{readTimestamp:2});
    s.member('12025550121@s.whatsapp.net',{readTimestamp:2});
    s.member(peer,{});
    s.update(4);
    s.update(3,{remoteJid:peer});
    s.update(2,{remoteJid:'9999999@g.us'});
    await flush();
    s.token='invalidated';
    s.member(peer,{readTimestamp:3});
    s.token='second';
    await flush();
    assert.deepEqual(s.packets,[1,2,3].map(ack=>({event:'desktop-ack',jid:group,token:'first',ack,id:'a',outgoing:true})));
    s.member(peer,{receiptTimestamp:4});
    await flush();
    assert.equal(s.packets.length,4);
    assert.deepEqual(s.packets.at(-1),{event:'desktop-ack',jid:group,token:'second',ack:2,id:'a',outgoing:true});
});

const at=1730000001;
const edit=(message,messageTimestamp=at)=>({message:{editedMessage:{message}},messageTimestamp});
const revoke={message:null,messageStubType:1};
test('private edits and revocations use the original id, sender and authorized address',async ()=>{
    const s=setup(),contextInfo={quotedMessage:{conversation:'private quote'}};
    s.change(edit({extendedTextMessage:{text:'new',contextInfo}}),{fromMe:false,remoteJid:'9999:2@lid',remoteJidAlt:peer});
    await flush();
    s.change({...edit({conversation:'sent'}),status:4});
    await flush();
    s.change({...revoke,key:{remoteJid:peer,id:'control',fromMe:false}},{fromMe:false});
    await flush();
    s.allowed=false;
    s.change(revoke);
    await flush();
    s.archived=true;
    s.change(revoke);
    await flush();
    const source={event:'desktop-change',phone,id:'a'};
    assert.deepEqual(s.packets,[
        {...source,outgoing:false,change:'edit',at,body:'new'},
        {event:'desktop-ack',phone,id:'a',outgoing:true,ack:3},
        {...source,outgoing:true,change:'edit',at,body:'sent'},
        {...source,outgoing:false,change:'revoke',at:0},
        {...source,outgoing:true,change:'revoke',at:0,archived:true}
    ]);
});

test('unverified private changes cannot escape their connection, scope or content type',async ()=>{
    const s=setup(),room=setup(true),text={conversation:'rejected'};
    for(const fields of [{fromMe:1},{id:'bad id'},{participant:peer},{remoteJid:group},
        {remoteJid:'12025550129@s.whatsapp.net'},{remoteJid:'9999@lid',remoteJidAlt:'12025550129@s.whatsapp.net'}])
        s.change(edit(text),fields);
    for(const message of [{conversation:'  '},{conversation:'x'.repeat(16001)},{imageMessage:{caption:'photo'}},
        {conversation:'bad\0text'},{...text,messageContextInfo:{messageAssociation:{associationType:2}}},
        {...text,viewOnceMessage:{}},{extendedTextMessage:{contextInfo:{quotedMessage:text}}}])s.change(edit(message));
    for(const invalid of [null,0,-1,1.5,NaN,true,at*1000])s.change(edit(text,invalid));
    s.change({message:null});
    s.change({...edit(text),messageStubType:2});
    s.change({...revoke,messageStubType:132});
    s.change({...revoke,key:{remoteJid:peer,fromMe:false}});
    room.change(edit(text));
    room.change(revoke);
    await flush();
    s.cutoff=at;
    s.change(edit(text));
    await flush();
    s.change(revoke);
    s.live=false;
    await flush();
    assert.deepEqual(s.packets,[]);
    assert.deepEqual(room.packets,[]);
});
