import test from 'node:test';
import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {limit,mediaInbox,sendMedia} from './media.mjs';
const phone='+12025550111',peer=phone.slice(1)+'@s.whatsapp.net',id='0123456789ABCDEF0123456789ABCDEF';
for(const kind of ['image','document','audio','video']){
    test(kind+' outbound content, recipient and verified receive payload',async()=>{
        const bytes=Buffer.from('synthetic attachment');const events=[];
        const value={fileSha256:createHash('sha256').update(bytes).digest(),fileLength:bytes.length};
        const item={messageTimestamp:100,key:{id,fromMe:true,remoteJid:peer},message:{[kind+'Message']:value}};
        const sender={sendMessage:async(jid,content,opts)=>{
            assert.equal(jid,peer);assert.equal(opts.messageId,id);assert.deepEqual(content[kind],bytes);
            if(kind==='audio')assert.equal(content.ptt,true);if(kind==='document')assert.equal(content.fileName,'a.txt');
            return item;
        }};
        assert.equal(await sendMedia(sender,{id,phone,kind,name:'a.txt',mime:'application/octet-stream',data:bytes.toString('base64')}),100);
        let downloads=0;
        const inbox=mediaInbox((type,data)=>events.push({type,...data}),async function*(){downloads++;yield bytes;},()=>true);
        inbox.offer(item,phone);assert.equal(downloads,0);
        await inbox.take(events[0].token,true);
        assert.equal(events[1].type,'private-media');assert.equal(events[1].phone,phone);assert.deepEqual(Buffer.from(events[1].data,'base64'),bytes);
        await inbox.take(events[0].token,true);assert.equal(downloads,1);
    });
}
test('a caption travels in the same platform message and must be confirmed intact',async()=>{
    const fields={id,phone,name:'a.mp4',mime:'video/mp4',kind:'video',data:'eA==',text:'说明\n第二行'};
    let calls=0;
    const socket={async sendMessage(jid,content){
        calls++;
        assert.equal(jid,peer);
        assert.equal(content.caption,fields.text);
        return {key:{id,fromMe:true,remoteJid:peer},message:{videoMessage:{caption:calls===1?content.caption:''}},messageTimestamp:101};
    }};
    assert.equal(await sendMedia(socket,fields),101);
    await assert.rejects(sendMedia(socket,fields),/unconfirmed/);
    await assert.rejects(sendMedia(socket,{...fields,text:'x'.repeat(1025)}),/invalid/);
    await assert.rejects(sendMedia(socket,{...fields,kind:'audio'}),/invalid/);
    assert.equal(calls,2);
});
test('disabled, view-once, refused and oversized offers never download; digest failure rejects bytes',async()=>{
    const events=[];let enabled=false, reads=0;
    const inbox=mediaInbox((type,data)=>events.push({type,...data}),async function*(){reads++;yield Buffer.from('X');},()=>enabled);
    const imageMessage={fileLength:1,fileSha256:Buffer.alloc(32)};
    const item={key:{id,fromMe:false},messageTimestamp:99,message:{imageMessage}};
    inbox.offer(item,phone);enabled=true;
    inbox.offer({...item,message:{viewOnceMessage:{message:{imageMessage}}}},phone);
    inbox.offer({...item,message:{imageMessage:{...imageMessage,viewOnce:true}}},phone);
    assert.equal(events.length,0);
    inbox.offer(item,phone);await inbox.take(events.at(-1).token,false);
    inbox.offer({...item,message:{imageMessage:{fileLength:limit+1}}},phone);
    assert.equal(events.at(-1).reason,'size');assert.equal(reads,0);
    inbox.offer(item,phone);await inbox.take(events.at(-1).token,true);
    assert.equal(reads,1);assert.equal(events.at(-1).reason,'download');assert.ok(!events.some(x=>x.type==='private-media'));
});
