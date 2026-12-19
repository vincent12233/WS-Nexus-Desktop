import test from 'node:test';
import assert from 'node:assert/strict';
import {EventEmitter} from 'node:events';
import {deviceContacts} from './contact.mjs';

const connectionId='current',request='1'.repeat(32),phone='+12025550123';
const ask={connectionId,request,offset:0},portrait={connectionId,request,phone,photo:true};
const jid=n=>n+'@s.whatsapp.net',peer=jid(phone.slice(1));
const contacts=n=>Array.from({length:n},(_,i)=>({id:jid(12025551000+i),name:'test '+i}));
function fixture(){
    const ev=new EventEmitter(),packets=[],blocked=new Set(),gate=Promise.withResolvers();
    const mode={ready:true,media:true,all:true};
    const permits=(id,lid)=>!blocked.has(id)&&!blocked.has(lid);
    const socket={ev};
    const helper=deviceContacts(socket,{connectionId,emit:(state,data)=>packets.push({state,...data}),
        all:()=>mode.all,active:()=>true,media:()=>mode.media,ready:()=>mode.ready,archiveWork:()=>gate.promise,
        own:row=>row.phone==='+12025550121',permits,allowed:permits,manualBatch:row=>row.manual,
        includes:n=>mode.all || n===phone});
    function page(fields){
        helper.book({...ask,...fields});
        return packets.pop();
    }
    return {page,ev,mode,helper,packets,socket,blocked,gate};
}

test('only confirmed private identities enter a book, including authorized batches waiting for archive checks',async()=>{
    const {ev,page,mode,helper,blocked,gate}=fixture();
    mode.ready=false;
    blocked.add('99@lid');
    ev.emit('messaging-history.set',{manual:true,contacts:[{id:jid(12025550127),name:'manual'}]});
    ev.emit('messaging-history.set',{contacts:[
        {id:'42@lid',name:'device name'}, {id:'99@lid',phoneNumber:jid(12025550129),name:'archived'},
        {id:'12@lid',name:'unknown'}, {id:'34@lid',phoneNumber:jid(12025550125),name:'conflict'},
        {id:jid(12025550121),name:'me'}, {id:'0123456@g.us',phoneNumber:peer,name:'room'}
    ],lidPnMappings:[{lid:'42@lid',pn:peer},{lid:'34@lid',pn:jid(12025550128)}]});
    assert.equal(page().result,'unavailable');
    mode.ready=true;
    gate.resolve();await gate.promise;
    ev.emit('contacts.update',[{id:peer,notify:'new nick'},{id:peer,name:'wrong',phoneNumber:jid(12025550125)}]);
    helper.directory([{phone,name:'title'},{phone:'+12025550126',name:'other'}]);
    assert.deepEqual(page().rows,[
        {phone,name:'device name',pushname:'new nick',uid:'42@lid'},
        {phone:'+12025550126',name:'other',pushname:'',uid:jid(12025550126)}
    ]);
    blocked.add('42@lid');
    assert.deepEqual(page().rows.map(r=>r.name),['other']);
    mode.all=false;
    assert.equal(page().result,'unavailable');
});

test('resolving the archive gate does not revive a withdrawn grant',async()=>{
    const {ev,page,mode,gate,helper}=fixture();
    mode.ready=false;
    ev.emit('messaging-history.set',{contacts:contacts(3)});
    helper.reset();
    mode.ready=true;
    gate.resolve();await gate.promise;
    helper.observe(phone,{key:{fromMe:false}});
    assert.deepEqual(page().rows,[{phone,name:'',pushname:'',uid:peer}]);
});

test('paged snapshots omit new contacts and respect cancellation, revocation, offset and capacity',()=>{
    const {page,ev,blocked,helper}=fixture();
    ev.emit('contacts.upsert',contacts(203));
    const first=page();
    assert.equal(first.rows.length,200);
    assert(first.more && !first.truncated);
    ev.emit('contacts.upsert',[{id:peer,name:'added later'}]);
    blocked.add(jid(12025551200));
    assert.equal(page({offset:199}).result,'unavailable');
    assert.equal(page({offset:200,request:'2'.repeat(32)}).result,'unavailable');
    assert.deepEqual(page({offset:200}).rows.map(r=>r.name),['test 201','test 202']);
    assert.equal(page({offset:200}).result,'unavailable');
    assert.equal(page({connectionId:'old'}),undefined);
    assert(page().more);
    helper.book({...ask,cancel:true});
    assert.equal(page({offset:200}).result,'unavailable');
    helper.reset();
    blocked.clear();
    assert.deepEqual(page().rows,[]);
    ev.emit('contacts.upsert',contacts(10001));
    const seen=new Set();
    for(let offset=0;offset<10000;offset+=200){
        const batch=page({offset});
        assert.equal(batch.more,offset<9800);
        assert(batch.truncated);
        for(const row of batch.rows)seen.add(row.phone);
    }
    assert.equal(seen.size,10000);
});

test('image and preview requests are independent and recheck consent before loading a URL',async t=>{
    const {helper,packets,socket,mode,blocked}=fixture();
    const images=[],requests=[],gate=Promise.withResolvers();
    socket.profilePictureUrl=async(id,size)=>{
        assert.equal(id,peer);
        images.push(size);
        if(size==='preview')await gate.promise;
        return 'https://pps.whatsapp.net/'+size;
    };
    t.mock.method(globalThis,'fetch',async url=>{
        requests.push(url.pathname);
        return new Response('synthetic');
    });
    const thumb={...portrait,request:'2'.repeat(32),thumbnail:true};
    const pending=helper.lookup(thumb);
    await helper.lookup(portrait);
    assert.equal(packets.pop().result,'ok');
    assert.deepEqual(images,['preview','image']);
    await helper.lookup({...thumb,cancel:true});
    gate.resolve();await pending;
    assert.deepEqual(requests,['/image']);
    assert(!packets.length);
    await helper.lookup(thumb);
    assert(packets.pop().thumbnail);
    assert.deepEqual(requests,['/image','/preview']);
    mode.media=false;
    await helper.lookup(thumb);
    assert.equal(packets.pop().result,'unavailable');
    mode.media=true;
    socket.profilePictureUrl=async()=>{blocked.add(peer);return 'https://pps.whatsapp.net/no';};
    await helper.lookup(thumb);
    assert.equal(packets.pop().result,'unavailable');
    assert.deepEqual(requests,['/image','/preview']);
});

const preview={...portrait,request:'2'.repeat(32),thumbnail:true};
const capture={...preview,request:'3'.repeat(32),capture:true};
test('background portraits have an independent preview-only slot with scoped cancellation',async t=>{
    const {helper,packets,socket,ev,mode}=fixture();
    mode.all=false;
    ev.emit('contacts.upsert',[{id:peer,name:'saved',notify:'nickname'}]);
    const sizes=[],files=[];
    let gate;
    socket.profilePictureUrl=async(id,size)=>{
        sizes.push([id,size]);
        await gate.promise;
        return 'https://pps.whatsapp.net/'+size;
    };
    t.mock.method(globalThis,'fetch',async url=>{
        files.push(url.pathname);
        return new Response('synthetic');
    });
    for(const cancel of [capture,preview,portrait]){
        gate=Promise.withResolvers();
        const tasks=[portrait,preview,capture].map(args=>helper.lookup(args));
        await Promise.resolve(); // let each request reach profilePictureUrl
        await helper.lookup({...cancel,cancel:true});
        gate.resolve();await Promise.all(tasks);
        assert.deepEqual(sizes.splice(0),[[peer,'image'],[peer,'preview'],[peer,'preview']]);
        assert.equal(files.splice(0).length,2);
        assert.deepEqual(packets.map(p=>p.request).sort(),[portrait,preview,capture].filter(p=>p!==cancel).map(p=>p.request));
        for(const row of packets.splice(0)){
            assert.equal(row.result,'ok');
            assert.equal(row.data,Buffer.from('synthetic').toString('base64'));
            assert.equal(row.capture,row.request===capture.request);
            assert.equal(row.thumbnail,row.request!==portrait.request);
            assert.equal(row.name,row.thumbnail?undefined:'saved');
            assert.equal(row.pushname,row.thumbnail?undefined:'nickname');
        }
    }
});

test('portrait capture respects permission changes, archive checks, identity, reset and the 512 KiB limit',async t=>{
    const {helper,packets,socket,mode,blocked}=fixture();
    const url='https://pps.whatsapp.net/preview';
    let queries=0,downloads=0;
    socket.profilePictureUrl=async()=>{queries++;return url;};
    t.mock.method(globalThis,'fetch',async()=>{downloads++;return new Response(Buffer.alloc(512*1024+1));});
    const deny=async fields=>{
        await helper.lookup({...capture,...fields});
        const row=packets.pop();
        assert.equal(row.result,'unavailable');
        assert.equal(row.data,undefined);
    };
    await helper.lookup({...capture,connectionId:'stale'});
    assert.equal(packets.length,0);
    await deny({phone:'+12025550121'});
    await deny({thumbnail:false});
    await deny({photo:false});
    mode.all=false;await deny({phone:'+12025550122'});
    mode.media=false;await deny();
    mode.media=true;mode.ready=false;await deny();
    mode.ready=true;blocked.add(peer);await deny();
    assert.equal(queries,0);
    blocked.clear();
    await helper.lookup(capture);
    assert.equal(packets.pop().data,'');
    socket.profilePictureUrl=async()=>{mode.media=false;return url;};
    await deny();
    mode.media=true;
    socket.profilePictureUrl=async()=>{helper.reset();return url;};
    await helper.lookup(capture);
    assert.equal(packets.length,0);
    assert.equal(downloads,1);
});

test('private name capture returns only the public label and needs no media access',async()=>{
    const {ev,mode,helper,packets,socket,blocked}=fixture();
    mode.media=false;
    let images=0;
    socket.profilePictureUrl=()=>{images++};
    ev.emit('contacts.upsert',[{id:peer,lid:'42@lid',name:'private note',notify:'public label'}]);
    const query={...capture,thumbnail:false,photo:false,publicName:true};
    await helper.lookup(query);
    const result=packets.pop();
    assert.equal(result.result,'ok');
    assert.equal(result.publicName,true);
    assert.equal(result.pushname,'public label');
    assert.equal(result.name,undefined);
    assert.equal(result.data,'');
    await helper.lookup({...capture,publicName:true});
    assert.equal(packets.pop().result,'unavailable');
    blocked.add('42@lid');
    await helper.lookup(query);
    assert.equal(packets.pop().pushname,undefined);
    await helper.lookup({...query,publicName:false});
    assert.equal(packets.pop().result,'unavailable');
    assert.equal(images,0);
});

test('private capture distinguishes a network failure from a hidden or missing portrait',async t=>{
    const {helper,socket,packets}=fixture();
    socket.profilePictureUrl=async()=>'https://pps.whatsapp.net/preview';
    let status;
    t.mock.method(globalThis,'fetch',async()=>new Response(null,{status}));
    for(const [code,expected] of [[503,'transient'],[429,'limited'],[403,undefined],[404,undefined]]){
        status=code;
        await helper.lookup(capture);
        const row=packets.pop();
        assert.equal(row.retryPhoto,expected);
        assert.equal(row.data,'');
    }
    status=503;
    await helper.lookup(portrait);
    assert.equal(packets.pop().retryPhoto,undefined);
});
