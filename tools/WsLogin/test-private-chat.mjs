import test from 'node:test';
import assert from 'node:assert/strict';
import {privateChannel,privateText} from './private-chat.mjs';
const phone='+12025550121',peer='12025550121@s.whatsapp.net';
const item=(id,body,fromMe=false,at=100)=>({key:{remoteJid:peer,id,fromMe},messageTimestamp:at,message:{conversation:body}});
test('reject group, third-party, status, media and view-once before text storage',()=>{
    for(const remoteJid of ['123@g.us','status@broadcast','99999999@s.whatsapp.net','1001@lid']){
        assert.equal(privateText({key:{remoteJid},get message(){throw Error('out-of-scope body')}},peer,''),undefined);
    }
    const sample=item('a','hello');
    assert.equal(privateText({...sample,message:{viewOnceMessage:{message:sample.message}}},peer,''),undefined);
    assert.equal(privateText({...sample,key:{...sample.key,remoteJid:'1001@lid',remoteJidAlt:peer}},peer,'').phone,phone);
});
test('only matching on-demand history; send returns through the same capture path',async()=>{
    let calls=0;const emitted=[];
    const c=privateChannel(phone,null,(state,payload)=>emitted.push({state,...payload}),()=>true);
    c.attach({signalRepository:{lidMapping:{getLIDForPN:async()=>''}},
        fetchMessageHistory:async(count,key,time)=>{assert.equal(count,50);assert.equal(key.remoteJid,peer);assert.equal(time,100000);return 'request-1';},
        sendMessage:async(jid,{text},{messageId})=>{calls++;assert.equal(jid,peer);return item(messageId,text,true,105);}});
    await c.open();c.messages([item('anchor','incoming')]);await new Promise(resolve=>setImmediate(resolve));
    assert.equal(c.allowHistory({syncType:6,peerDataRequestSessionId:'other'},6),false);
    assert.equal(c.allowHistory({syncType:6,peerDataRequestSessionId:'request-1'},6),true);
    c.historyBatch({peerDataRequestSessionId:'wrong',messages:[item('bad','wrong')]});
    c.historyBatch({peerDataRequestSessionId:'request-1',messages:[item('past','older',false,90)]});
    const id='A'.repeat(32);
    await assert.rejects(c.command({phone:'+12025550199',action:'send',id,text:'wrong'}));
    await c.command({phone,action:'send',id,text:'outgoing'});
    assert.deepEqual(emitted.filter(x=>x.state==='private-text').map(x=>[x.key,x.outgoing]),[['anchor',false],['past',false],[id,true]]);
    assert.equal(calls,1);assert.equal(emitted.at(-1).state,'private-sent');c.close();
});

test('opening a conversation sends WhatsApp read receipts with the captured keys',async()=>{
    const read=[],events=[];const c=privateChannel(phone,null,(name,data)=>events.push([name,data]),()=>true);
    const sock={signalRepository:{lidMapping:{getLIDForPN:async()=>''}},readMessages:async list=>read.push(...list)};
    c.attach(sock);await c.open();
    c.messages([item('read-me','incoming')]);
    const receiptId='R'.repeat(32);
    await c.command({phone,action:'read',ids:['read-me','unknown'],id:receiptId});
    assert.deepEqual(read,[{remoteJid:peer,id:'read-me'},{remoteJid:peer,id:'unknown'}]);
    assert.deepEqual(events.filter(([name])=>name==='private-read').map(([,data])=>data.id),[receiptId]);
    await c.command({phone,action:'read',ids:Array.from({length:100},(_,i)=>'z'+i),id:'Q'.repeat(32)});
    assert.deepEqual(events.filter(([name])=>name==='private-read').map(([,data])=>data.id),[receiptId,'Q'.repeat(32)]);
    read.length=0;
    await assert.rejects(c.command({phone,action:'read',ids:['x'.repeat(161)]}));
    await assert.rejects(c.command({phone,action:'read',ids:[]}));
    await assert.rejects(c.command({phone,action:'read',ids:Array.from({length:101},(_,i)=>'id'+i)}));
    await assert.rejects(c.command({phone:'+12025550199',action:'read',ids:['read-me']}));
    c.close();
});

test('a rejected read never acknowledges the batch',async()=>{
    const events=[];const c=privateChannel(phone,null,(name,data)=>events.push([name,data]),()=>true);
    c.attach({readMessages:async()=>{throw Error('rejected');}});await c.open();
    await assert.rejects(c.command({phone,action:'read',ids:['read-me'],id:'A'.repeat(32)}));
    assert.equal(events.some(([name])=>name==='private-read'),false);
    c.close();
});

test('concurrent devices keep independent send sockets, incoming events and captured echoes',async()=>{
    const records=[],sockets=[];
    const accounts=['A','B'];
    const channels=accounts.map(owner=>{
        const c=privateChannel(phone,null,(state,payload)=>{if(state==='private-text')records.push([owner,payload.key,payload.body]);},()=>true);
        c.attach({signalRepository:{lidMapping:{getLIDForPN:async()=>''}},fetchMessageHistory:async()=>'history-'+owner,
            sendMessage:async(jid,{text},{messageId})=>{sockets.push(owner);return item(messageId,text,true,103);}});
        return c;
    });
    await Promise.all(channels.map(c=>c.open()));
    channels.forEach((c,i)=>c.messages([item('same-id','收件 '+accounts[i])]));
    await Promise.all(channels.map((c,i)=>c.command({phone,action:'send',id:accounts[i].repeat(32),text:'答复 '+accounts[i]})));
    assert.deepEqual(sockets,['A','B']);
    assert.ok(records.some(x=>x[0]==='A' && x[2]==='答复 A') && records.some(x=>x[0]==='B' && x[2]==='答复 B'));
    assert.deepEqual(records.filter(x=>x[1]==='same-id').map(x=>x[2]),['收件 A','收件 B']);
    channels.forEach(c=>c.close());
});

test('outgoing confirmation must match the requested peer, direction and message ID',async()=>{
    const events=[],id='C'.repeat(32),c=privateChannel(phone,null,(name,data)=>events.push([name,data]),()=>true,()=>false);
    let reply;
    c.attach({sendMessage:async()=>reply});await c.open();
    for(const key of [{id:'wrong',remoteJid:peer,fromMe:true},{id,remoteJid:peer,fromMe:false},
        {id,remoteJid:'12025550999@s.whatsapp.net',fromMe:true}]){
        reply={...item(id,'draft',true),key};
        await assert.rejects(c.command({phone,action:'send',id,text:'draft'}));
    }
    assert.equal(events.some(([name])=>name==='private-text' || name==='private-sent'),false);
    c.close();
});

test('linked-device replies retain only explicit own-message receipts and the current conversation',()=>{
    const sent={...item('sync','',true),status:4};
    const echo=destinationJid=>({...sent,message:{deviceSentMessage:{destinationJid,
        message:{ephemeralMessage:{message:{extendedTextMessage:{text:'同步回复'}}}}}}});
    assert.deepEqual(privateText(echo(peer),peer,''),{phone,key:'sync',outgoing:true,at:100,body:'同步回复',ack:3});
    assert.equal(privateText(echo('12025550199@s.whatsapp.net'),peer,''),undefined);
    assert.equal(privateText({...item('reply','incoming'),status:4},peer,'').ack,undefined);
    assert.equal(privateText(Object.assign(Object.create({status:0}),item('echo','reply',true)),peer,'').ack,undefined);
    assert.equal(privateText({...sent,message:{conversation:'hidden',viewOnceMessageV2:{}}},peer,''),undefined);
    for (const message of [{buttonsResponseMessage:{selectedDisplayText:'A'}},{listResponseMessage:{title:'A'}}]){
        assert.equal(privateText({...item('choice',''),message},peer,'').body,'A');
    }
});

test('extract visible message text, never the quoted author, poll choices, location or native-flow metadata',()=>{
    const text='原话 👋',hidden='unrelated private data';
    const parse=message=>privateText({...item('content',''),message},peer,'')?.body;
    for(const message of [
        {conversation:'',extendedTextMessage:{text,contextInfo:{quotedMessage:{conversation:hidden}}}},
        {interactiveMessage:{body:{text},footer:{text:hidden}}},
        {interactiveResponseMessage:{body:{text},nativeFlowResponseMessage:{paramsJson:hidden}}},
        {templateMessage:{hydratedTemplate:{hydratedContentText:text,hydratedFooterText:hidden}}},
        {buttonsMessage:{contentText:text,footerText:hidden}},
        {listMessage:{description:text,sections:[{title:hidden}]}},
        {locationMessage:{comment:text,address:hidden,latitude:1}},
        {liveLocationMessage:{caption:text,longitude:1}},
        {pollCreationMessageV3:{name:text,options:[{optionName:hidden}]}},
        {groupInviteMessage:{caption:text,inviteCode:hidden}}
    ])assert.equal(parse(message),text);
    for(const message of [
        {contactMessage:{displayName:hidden,vcard:hidden}}, {locationMessage:{address:hidden}},
        {pollUpdateMessage:{vote:hidden}}, {protocolMessage:{type:0},conversation:hidden},
        {editedMessage:{message:{conversation:hidden}}}, {reactionMessage:{text:hidden}},
        {viewOnceMessageV2Extension:{message:{conversation:hidden}}},
        {ephemeralMessage:{message:{protocolMessage:{type:0},conversation:hidden}}}
    ])assert.equal(parse(message),undefined);
});

test('desktop replies quote only the selected peer and capture the new text once',async()=>{
    const events=[],calls=[],channel=privateChannel(phone,null,(name,data)=>events.push({name,...data}),()=>true,()=>false);
    channel.attach({async sendMessage(jid,{text},options){
        calls.push({jid,...options});
        const sent=item(options.messageId,text,true),{quoted}=options;
        if(quoted)sent.message={extendedTextMessage:{text,contextInfo:{stanzaId:quoted.key.id,quotedMessage:quoted.message}}};
        return sent;
    }});
    await channel.open();
    const cmd={action:'send',phone,id:'A'.repeat(32),text:'新回复'};
    await channel.command(cmd);
    assert.deepEqual(calls[0],{jid:peer,messageId:cmd.id});
    for(const outgoing of [false,true]){
        const quote={id:'original',outgoing,text:'原始内容'};
        const id=(outgoing?'B':'C').repeat(32);
        await channel.command({...cmd,id,quote},undefined,true);
        assert.deepEqual(calls.at(-1),{jid:peer,messageId:id,quoted:{
            key:{remoteJid:peer,id:quote.id,fromMe:outgoing},message:{conversation:quote.text}}});
    }
    assert.equal(calls.length,3);
    assert.deepEqual(events.filter(e=>e.name==='private-text').map(e=>e.body),Array(3).fill(cmd.text));
    assert.equal(events.filter(e=>e.name==='private-sent').length,3);
    channel.close();
});

test('an invalid quote fails before dispatch and a mismatched confirmation never retries as plain text',async()=>{
    const events=[],id='A'.repeat(32),channel=privateChannel(phone,null,name=>events.push(name),()=>true,()=>false);
    let calls=0;
    channel.attach({async sendMessage(){
        calls++;
        return {...item(id,'',true),message:{extendedTextMessage:{text:'reply',contextInfo:{stanzaId:'wrong'}}}};
    }});
    await channel.open();
    const quote={id:'original',outgoing:false,text:'incoming'};
    const cmd={action:'send',phone,id,text:'reply',quote};
    await assert.rejects(channel.command(cmd));
    await assert.rejects(channel.command({...cmd,phone:'+12025550199'},undefined,true));
    for(const bad of [{id:''},{id:'A'.repeat(161)},{id:'x@y'},{id:'a b'},{id:'a\u0001'},{outgoing:0},
        {text:' '},{text:'x'.repeat(16001)},{text:'a\0b'},{remoteJid:'12025550199@s.whatsapp.net'}]){
        const attempted={...cmd,quote:{...quote,...bad}};
        await assert.rejects(channel.command(attempted,undefined,true));
        assert.ok(!attempted.dispatched);
    }
    assert.equal(calls,0);
    await assert.rejects(channel.command(cmd,undefined,true),/unconfirmed/);
    assert.ok(cmd.dispatched);
    assert.equal(calls,1);
    assert.ok(!events.includes('private-sent') && !events.includes('private-text'));
    channel.close();
});
