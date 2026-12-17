import assert from 'node:assert/strict';
import {liveGroupSpeech} from './members.mjs';

const incoming={key:{id:'one',remoteJid:'220011101@g.us',participant:'12125550111:2@s.whatsapp.net',fromMe:false},
    messageTimestamp:1000,message:{conversation:'合成群发言'}};
const decode=(item=incoming,type='notify')=>liveGroupSpeech(item,type);
assert.deepEqual(decode(),{jid:incoming.key.remoteJid,id:'one',body:'合成群发言',at:1000,identity:'12125550111@s.whatsapp.net',phone:'+12125550111'});
for(const type of ['append','history'])assert.equal(decode(incoming,type),undefined);
for(const key of [{fromMe:true},{participant:'bad'},{id:''}])assert.equal(decode({...incoming,key:{...incoming.key,...key}}),undefined);
assert.equal(decode({...incoming,message:{protocolMessage:{type:0}}}),undefined);
assert.equal(decode({...incoming,message:{conversation:'   '}}),undefined);
assert.equal(decode({...incoming,messageStubType:4}),undefined);
assert.equal(decode({...incoming,message:{imageMessage:{caption:'合成图片说明'}}}).body,'合成图片说明');
assert.equal(decode({...incoming,message:{ephemeralMessage:{message:{extendedTextMessage:{text:'合成文本'}}}}}).body,'合成文本');
assert.equal(decode({...incoming,key:{...incoming.key,participant:'123@lid',participantAlt:'12125550111@s.whatsapp.net'}}).phone,'+12125550111');
console.log('Group speech packet checks passed');
