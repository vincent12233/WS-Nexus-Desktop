import test from 'node:test';
import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {Writable} from 'node:stream';
import {once} from 'node:events';
import {archiveGate} from './archive.mjs';
import {directHistory} from './chat-history.mjs';
import {mediaInbox} from './media.mjs';

const phone='+12025550112',peer=phone.slice(1)+'@s.whatsapp.net',lid='1122@lid';
const other='12025550113@s.whatsapp.net',group='12345@g.us';
test('a private grant covers unclassified messages without confirming archive state or bypassing boundaries',()=>{
    let approved=true;
    const gate=archiveGate([[peer,100],[other,-1]],undefined,undefined,true,
        number=>approved && (number===peer || number===other));
    assert.equal(gate.ready,false);
    assert.equal(gate.permits(group),false);
    assert.equal(gate.permits('12025550114@s.whatsapp.net'),false);
    assert.equal(gate.permits(other),false);
    assert.equal(gate.archived(other),false);
    assert.equal(gate.permits(lid),false);
    assert.equal(gate.permits(lid,peer,100),false);
    assert.equal(gate.permits(lid,peer,101),true);
    assert.equal(gate.permits(peer,other,101),false);
    approved=false;
    assert.equal(gate.permits(peer,lid,101),false);
    gate.snapshot([other]);
    assert.equal(gate.archived(other),true);
    assert.equal(gate.permits(peer,lid,101),true);
});

test('unclassified private messages cannot use conflicting aliases or unresolved saved aliases',()=>{
    const gate=archiveGate([[lid,-1]],undefined,undefined,true,()=>true);
    assert.equal(gate.permits(peer),false);
    assert.equal(gate.permits(peer,lid),false);
    assert.equal(gate.permits(peer,'1123@lid'),false);
    assert.equal(gate.permits(peer),false);
    assert.equal(gate.permits(other,'1123@lid'),false);
});

test('snapshot, live precedence, LID mapping, reconnect cutoff and account isolation',()=>{
    let rows=[];
    const gate=archiveGate([],value=>rows=value,()=>100);
    assert.equal(gate.permits(peer),false);
    gate.observe({id:peer,archived:false},true);
    assert.equal(gate.permits(peer),false);
    gate.observe({id:group,archived:true});
    gate.snapshot([lid]);
    assert.equal(gate.permits(group),false);
    assert.equal(gate.permits(peer,lid,150),false);
    gate.observe({id:peer,archived:false},true);
    assert.equal(gate.permits(peer,lid,150),false);
    gate.observe({id:peer,archived:false});
    gate.flush();
    const restarted=archiveGate(rows);
    restarted.link(lid,peer);
    restarted.snapshot([group]);
    assert.equal(restarted.permits(peer,lid,100),false);
    assert.equal(restarted.permits(peer,lid,101),true);
    const separate=archiveGate();separate.snapshot([]);
    assert.equal(separate.permits(group),true);
});

test('group-only snapshots leave other archive boundaries intact',()=>{
    let rows;
    const gate=archiveGate([[peer,-1]],value=>rows=value);
    gate.snapshot([other,group],jid=>jid.endsWith('@g.us'));
    gate.flush();
    assert.deepEqual(rows,[[peer,-1],[group,-1]]);
});

test('history filters both archived directory entries and message bodies',async()=>{
    const gate=archiveGate();gate.snapshot([peer]);
    const messages=[peer,other].map(remoteJid=>({key:{id:'one',fromMe:false,remoteJid},
        message:{conversation:'synthetic'},messageTimestamp:100}));
    const batches=[];
    await directHistory({chats:[{id:peer},{id:other}],messages},async()=>'',b=>batches.push(b),()=>true,gate.permits,gate.permits);
    for(const key of ['people','texts'])assert.deepEqual(batches.flatMap(b=>b[key].map(item=>item.phone)),['+12025550113']);
});

const bytes=Buffer.from('synthetic payload');
const message={fileLength:bytes.length,fileSha256:createHash('sha256').update(bytes).digest(),caption:'sample'};
const item=content=>({key:{id:'sample',fromMe:false},messageTimestamp:120,message:content});
for(const [field,wire] of [['imageMessage','image'],['audioMessage','audio'],['documentWithCaptionMessage','document'],['stickerMessage','sticker'],['videoMessage','video']]){
    test('receive '+wire+' with intact bytes and caption',async()=>{
        const events=[];
        const media=mediaInbox((type,data)=>events.push({type,...data}),async function*(_,kind){assert.equal(kind,wire);yield bytes;},()=>true);
        media.offer(item({[field]:wire==='document'?{message:{documentMessage:message}}:message}),phone,true);
        await media.take(events[0].token,true);
        assert.equal(events.at(-1).type,'private-media');
        assert.equal(events.at(-1).caption,'sample');
        assert.deepEqual(Buffer.from(events.at(-1).data,'base64'),bytes);
    });
}
test('archive before or during attachment download suppresses bytes',async()=>{
    const gate=archiveGate();gate.snapshot([]);
    const events=[];let calls=0;
    const media=mediaInbox((type,data)=>events.push({type,...data}),async function*(){
        calls++;yield bytes.subarray(0,2);
        gate.observe({id:peer,archived:true});yield bytes.subarray(2);
    },()=>true,row=>gate.permits(peer,null,row.at));
    media.offer(item({audioMessage:message}),phone);
    await media.take(events[0].token,true);
    media.offer(item({imageMessage:message}),phone);
    assert.equal(calls,1);
    assert.deepEqual(events.map(e=>e.type),['private-media-offer']);
});

test('archived text requires this socket snapshot, a clear identity and no unarchive cutoff',async()=>{
    const gate=archiveGate([[peer,-1]],()=>{},()=>100,true);
    assert.equal(gate.archived(peer),false);
    gate.snapshot([lid,group]);
    assert.equal(gate.archived(group),false);
    assert.equal(gate.archived(other),false);
    gate.link(other,lid);
    assert.equal(gate.archived(other),true);
    assert.equal(gate.permits(other),false);
    assert.equal(gate.archived(other,{remoteJid:peer}),false);
    assert.equal(gate.archived(peer),false);
    assert.equal(gate.permits(peer,null,99),false);
    gate.link(other,'55@lid');
    assert.equal(gate.archived(other),false);
    assert.equal(gate.permits(other),false);
    gate.link(peer,lid);
    assert.equal(gate.archived(peer),false);
});

test('an archive change during history resolution drops a previously classified row',async()=>{
    const gate=archiveGate();gate.snapshot([peer]);
    const messages=[peer,'66@lid'].map(remoteJid=>({key:{id:'fixture',remoteJid,fromMe:false},
        message:{conversation:'text'},messageTimestamp:100}));
    const batches=[];
    await directHistory({messages},async()=>{gate.observe({id:peer,archived:false})},
        data=>batches.push(data),()=>true,gate.permits,gate.permits,
        phone=>gate.archived(phone.slice(1)+'@s.whatsapp.net'));
    assert.deepEqual(batches,[]);
});

test('album children, round video and nested document captions require live media approval',async()=>{
    const downloads=[],events=[],caption='说明'.repeat(1500);
    const media=mediaInbox((type,data)=>events.push({type,...data}),async function*(_,kind){downloads.push(kind);yield bytes;},()=>true);
    const album=image=>({associatedChildMessage:{message:{imageMessage:image}},
        messageContextInfo:{messageAssociation:{associationType:1,parentMessageKey:{remoteJid:peer}}}});
    for(const content of [album(message),{ptvMessage:message},
        {ephemeralMessage:{message:{documentWithCaptionMessage:{message:{documentMessage:{...message,caption}}}}}}]){
        media.offer(item(content),phone,true);
        assert.equal(events.at(-1)?.type,'private-media-offer');
        await media.take(events.at(-1).token,true);
    }
    assert.deepEqual(downloads,['image','ptv','document']);
    assert.equal(events.at(-1).caption,caption);
    const count=events.length;
    for(const content of [album({...message,viewOnce:true}),{ptvMessage:{...message,viewOnce:true}},
        {viewOnceMessage:{message:album(message)}},{protocolMessage:{type:0},imageMessage:message},
        {...album(message),messageContextInfo:{messageAssociation:{associationType:1,parentMessageKey:{remoteJid:other}}}}]){
        media.offer(item(content),phone,true);
    }
    assert.equal(events.length,count);
});

test('history media needs approval, merges replays in flight, prioritizes live and cancels on revocation',async()=>{
    const events=[],reads=[];
    const media=mediaInbox((type,data)=>events.push({type,...data}),async function*(msg){reads.push(msg.caption);yield bytes;},()=>true);
    const offer=(id,history=true)=>media.offer({key:{remoteJid:peer,id,fromMe:true},status:4,
        messageTimestamp:120,message:{imageMessage:{...message,caption:id}}},phone,!history,false,history);
    offer('one');offer('one');offer('two');offer('live',false);
    assert.equal(events.length,3);
    assert.equal(events[0].history,true);
    assert.ok(events.every(e=>e.outgoing && e.ack===3));
    assert.deepEqual(reads,[]);
    await Promise.all(events.map(e=>media.take(e.token,true)));
    assert.deepEqual(reads,['live','one','two']);
    assert.deepEqual(events.slice(3).map(e=>[e.key,!!e.history,e.notify,e.ack]),[
        ['live',false,true,3],['one',true,false,3],['two',true,false,3]]);
    offer('cancelled');
    const pending=media.take(events.at(-1).token,true);
    media.clear();
    await pending;
    assert.equal(reads.length,3);
});


test('a full history queue reports busy once and leaves capacity for live transfers',()=>{
    const events=[];
    const media=mediaInbox((type,data)=>events.push({type,...data}),()=>assert.fail('download'),()=>true);
    for(let i=0;i<70;i++)media.offer({key:{id:String(i),fromMe:false},status:4,
        messageTimestamp:120,message:{imageMessage:message}},phone,false,false,true);
    media.offer(item({imageMessage:message}),phone,true);
    assert.equal(events.filter(e=>e.history).length,64);
    assert.deepEqual(events.filter(e=>e.type==='private-media-error'),[{type:'private-media-error',phone,reason:'busy'}]);
    assert.equal(events.at(-1).key,'sample');
    assert.ok(events.every(e=>e.ack===undefined));
});

test('overlapping live media restores notifications and advances real receipts without a second transfer',async()=>{
    const events=[];
    const media=mediaInbox((type,data)=>events.push({type,...data}),async function*(){yield bytes;},()=>true);
    for(const outgoing of [false,true]){
        const msg={...item({imageMessage:message}),key:{id:'shared',fromMe:outgoing}};
        media.offer({...msg,status:1},phone,false,false,true);
        media.offer({...msg,status:4},phone,true);
        media.offer({...msg,status:2},phone,false,false,true);
    }
    const offers=events.filter(e=>e.type==='private-media-offer');
    assert.equal(offers.length,2);
    await Promise.all(offers.map(e=>media.take(e.token,true)));
    assert.deepEqual(events.filter(e=>e.type==='private-media').map(e=>[e.outgoing,!!e.history,e.notify,e.ack]),[
        [false,false,true,undefined],[true,false,true,3]]);
});

test('a newer receipt survives a declined re-download of an already stored attachment',()=>{
    const events=[];
    const media=mediaInbox((type,data)=>events.push({type,...data}),()=>assert.fail('download'),()=>true);
    const msg={...item({imageMessage:message}),key:{id:'stored',fromMe:true,remoteJid:peer}};
    media.offer({...msg,status:2},phone,false,true,true);
    for(const status of [4,4,2,0])media.offer({...msg,status},phone,true,true);
    media.take(events[0].token,false);
    assert.equal(events[0].ack,1);
    assert.deepEqual(events.slice(1),[{type:'desktop-ack',id:'stored',phone,outgoing:true,archived:true,ack:3}]);
});

test('the next download waits for the desktop pipe to drain and respects revocation',async()=>{
    let release,reads=0;
    const pipe=new Writable({highWaterMark:1,write(chunk,enc,done){release=done;}});
    const tokens=[];
    const media=mediaInbox((type,row)=>{
        if(type==='private-media-offer')tokens.push(row.token);
        if(type==='private-media' && !pipe.write(row.data))return once(pipe,'drain');
    },async function*(){reads++;yield bytes;},()=>true);
    for(const id of ['one','two'])media.offer({...item({imageMessage:message}),key:{id,fromMe:false}},phone,false,false,true);
    const done=Promise.all(tokens.map(t=>media.take(t,true)));
    await new Promise(r=>setImmediate(r));
    assert.equal(reads,1);
    media.clear();
    release();await done;
    assert.equal(reads,1);
    pipe.end();
});
