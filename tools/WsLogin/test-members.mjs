import assert from 'node:assert/strict';
import test from 'node:test';
import {EventEmitter} from 'node:events';
import {monitorProfiles} from './contact.mjs';
import {membershipNotice,readRoster} from './members.mjs';

const jid='123456789@g.us';
const participant=(attrs)=>({tag:'participant',attrs});
const lid=participant({jid:'219@lid'});
const linked=participant({jid:'218@lid',phone_number:'12025550101@s.whatsapp.net'});
const response={tag:'iq',content:[{tag:'group',attrs:{id:'123456789',size:'2'},content:[lid,linked]}]};
const notice={tag:'notification',attrs:{type:'w:gp2',from:jid,id:'test',t:'1000'},content:[{tag:'add',content:[linked,lid]}]};
test('single-group roster; LID never becomes a telephone number',async()=>{
    const roster=await readRoster(async q=>{assert.equal(q.attrs.to,jid);return response},jid);
    assert.deepEqual(roster.people,[{identity:'219@lid',phone:''},{identity:'218@lid',phone:'+12025550101'}]);
    assert.equal(roster.complete,true);
});
test('partial roster and wrong group',async()=>{
    assert.equal((await readRoster(async()=>({content:[{...response.content[0],attrs:{id:jid,size:'5'}}]}),jid)).complete,false);
    await assert.rejects(readRoster(async()=>response,'999999999@g.us'));
});
test('scoped participant metadata uses inline portraits only',async()=>{
    const people=[participant({...linked.attrs,notify:' 昵称 ',photo:'data:image/png;base64,AA=='}),
        participant({...lid.attrs,photo:'https://external.invalid/picture'})];
    const roster=await readRoster(async()=>({content:[{...response.content[0],content:people}]}),jid);
    assert.equal(roster.people[0].name,'昵称');
    assert.equal(roster.people[0].photo,people[0].attrs.photo);
    assert.ok(!('photo' in roster.people[1]));
});
test('does not access content of private or other group notifications',()=>{
    for(const [tag,from] of [['message',jid],['notification','98765432@g.us']]){
        assert.deepEqual(membershipNotice({tag,attrs:{from,type:'w:gp2'},get content(){throw Error('out of scope')}},jid),[]);
    }
});
test('membership types and stable source, ignores admin promotions',()=>{
    assert.deepEqual(membershipNotice(notice,jid).map(x=>x.kind),['进群','进群']);
    for(const [tag,expected] of [['remove','退群'],['leave','退群'],['promote',undefined]])
        assert.equal(membershipNotice({...notice,content:[{tag,content:[lid]}]},jid)[0]?.kind,expected);
    assert.deepEqual(membershipNotice(notice,jid),membershipNotice(notice,jid));
});

test('malformed roster cannot authorize mass departures; partial counts remain non-authoritative',async()=>{
    const roster=(size,content)=>readRoster(async()=>({content:[{tag:'group',attrs:{id:jid,size},content}]}),jid);
    for(const size of ['', ' ',false,'0e0','0x0']){
        assert.equal((await roster(size,[])).complete,false);
    }
    await assert.rejects(roster('0',Buffer.from('invalid')));
    assert.equal((await roster('0',[])).complete,true);
});

test('use available labels, never put a number or control text in the member name',async()=>{
    for(const field of ['pushName','pushname','verifiedName','verified_name','participant_username','username']){
        const attrs={...linked.attrs,name:'+12025550101',notify:'bad\nname',[field]:' 测试昵称 '};
        const event=membershipNotice({...notice,content:[{tag:'add',content:[participant(attrs)]}]},jid);
        assert.equal(event[0].name,'测试昵称');
    }
    const people=Array.from({length:6},(_,i)=>participant({jid:'1202555010'+i+'@s.whatsapp.net',
        name:'x'.repeat(121),photo:'data:image/png;base64,'+'A'.repeat(1024*1024)}));
    const roster=await readRoster(async()=>({content:[{...response.content[0],content:people}]}),jid);
    assert.equal(roster.people.length,6);
    assert(roster.people.every(p=>!p.name));
    assert(Buffer.byteLength(JSON.stringify(roster))<5*1024*1024);
});


test('rosters and notices reject contradictory member addresses before using inline profiles',async()=>{
    const pn=linked.attrs.phone_number,other='12025550102@s.whatsapp.net';
    const row=attrs=>participant({...attrs,notify:'昵称',photo:'data:image/png;base64,AA=='});
    const roster=attrs=>readRoster(async()=>({content:[{...response.content[0],content:[row(attrs)]}]}),jid);
    const join=attrs=>membershipNotice({...notice,content:[{tag:'add',content:[row(attrs)]}]},jid);
    for(const attrs of [
        {jid:pn,phone_number:other},{jid:pn,lid:'218@lid',phone_number:other},
        {...linked.attrs,lid:'999@lid'},{jid:pn,phone_number:'218@lid'},{jid:'218@lid',lid:pn}
    ]){
        await assert.rejects(roster(attrs),/invalid member identity/);
        assert.throws(()=>join(attrs),/invalid member identity/);
    }
    for(const attrs of [
        {jid:'12025550101:4@s.whatsapp.net',phone_number:pn,lid:'218@lid'},
        {...linked.attrs,lid:'218:7@lid'}
    ]){
        const [person]=(await roster(attrs)).people;
        assert.deepEqual(person,{identity:'218@lid',phone:'+12025550101',name:'昵称',photo:'data:image/png;base64,AA=='});
        assert.deepEqual(join(attrs)[0],{jid,at:1000,source:'test',kind:'进群',...person});
    }
});

test('a late sender name requires consistent participant, phone and LID for the current member',async()=>{
    const socket={ev:new EventEmitter(),ws:new EventEmitter()},packets=[];
    const profiles=monitorProfiles(socket,{selected:()=>true,own:()=>false,emit:(state,data)=>packets.push({state,...data})});
    const identity='123@lid',phone='+12025550101',pn=linked.attrs.phone_number,other='12025550102@s.whatsapp.net';
    const header=attrs=>socket.ws.emit('CB:message',{attrs:{from:jid,notify:'公开昵称',...attrs},
        get content(){throw Error('message body must not be read');}});
    const inputs=[
        {participant:identity,participant_lid:'999@lid'},
        {participant:'999@lid',participant_pn:pn},
        {participant:pn,participant_lid:'999@lid'},
        {participant:identity,participant_pn:other},
        {participant:identity,participant_lid:pn},
        {participant:other,participant_lid:identity},
        {participant:pn,participant_lid:identity,participant_pn:other}
    ];
    const valid=[{participant:'123:3@lid',participant_lid:identity,participant_pn:pn},
        {participant:pn,participant_lid:'123:4@lid',participant_pn:'12025550101:2@s.whatsapp.net'}];
    for(const [i,attrs] of [...inputs,...valid].entries()){
        const token=String(i+1).repeat(32);
        const command={request:'a'.repeat(32),jid,token,identity,phone,photo:false,name:true};
        profiles.prune(new Map([[jid,token]]),true);
        profiles.observe(jid,token,{identity,phone},true);
        await profiles.lookup(command);
        assert.equal(packets.pop().name,'');
        header(attrs);
        if(i<inputs.length){
            header(valid[0]);
            socket.ev.emit('contacts.update',[{id:pn,notify:'旧名'}]);
            assert.deepEqual(packets,[]);
            await profiles.lookup(command);
            assert.equal(packets.pop().result,'unavailable');
        }else assert.deepEqual(packets.splice(0),[{state:'group-profile-name',jid,token,identity,phone,name:'公开昵称'}]);
    }
    profiles.close();
});
