import assert from 'node:assert/strict';
import test from 'node:test';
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
