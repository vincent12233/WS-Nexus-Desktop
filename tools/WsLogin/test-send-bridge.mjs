import test from 'node:test';
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {createInterface} from 'node:readline';
import {fileURLToPath} from 'node:url';

// Replace only external I/O in a child; run the shipped login command router and framing unchanged.
const fakeSocket=`
import {EventEmitter} from 'node:events';
export const proto={HistorySync:{HistorySyncType:{}}},DEFAULT_CONNECTION_CONFIG={},DisconnectReason={},Browsers={windows:()=>[]};
export function downloadContentFromMessage(){throw Error('unexpected download');}
export default function(){
    const ev=new EventEmitter(),ws=new EventEmitter();
    let reads=0;
    setImmediate(()=>ev.emit('connection.update',{connection:'open'}));
    return {ev,ws,end(){},async query(node){
        if(node.attrs.to==='@g.us')return {content:[{tag:'groups',content:[{tag:'group',attrs:{id:'123456789',subject:'fixture'}}]}]};
        const members=[{tag:'participant',attrs:{jid:'12025550123@s.whatsapp.net'}}];
        return {content:[{tag:'group',attrs:{id:'123456789',size:++reads===1?'2':'1'},content:members}]};
    },signalRepository:{lidMapping:{getLIDForPN:async()=>''}},
        async fetchMessageHistory(){return 'synthetic';},
        async sendMessage(remoteJid,content,{messageId}){
            if(content.text==='network drop')throw Error('socket closed mid-send');
            console.info('Closing session');
            return {key:{id:messageId,remoteJid,fromMe:true},messageTimestamp:100,message:{conversation:content.text}};
        }};
}`;
const fakeModules={
    '@whiskeysockets/baileys':fakeSocket,
    '@whiskeysockets/baileys/lib/Socket/socket.js':'export const makeSocket=()=>{throw Error("unexpected group socket")};',
    './auth.mjs':'export const inboxIdentity=()=>String();export const openAuth=()=>({archive:()=>[],saveArchive(){},historyRequested:()=>0,markHistoryRequested(){},state:{creds:{}},save(){},revoke(){}});',
    // An empty archive index: every conversation is unarchived, so sends reach the fake socket.
    './archive.mjs':'export function archiveGate(){return {ready:false,snapshot(){this.ready=true},flush(){},permits:()=>true,observe(){},link(){},needsAlias:()=>false}} export async function archiveSnapshot(){return []}',
    pino:'export default ()=>({});',qrcode:'export default {};'
};
const hook=`import {registerHooks} from 'node:module';const mocks=${JSON.stringify(fakeModules)};
registerHooks({resolve(id,context,next){return Object.hasOwn(mocks,id)?{url:'data:text/javascript,'+encodeURIComponent(mocks[id]),shortCircuit:true}:next(id,context)}});`;
test('directory-only contact can send after registration; a key rotation log leaves the real command pipe intact',{timeout:8000},async()=>{
    const child=spawn(process.execPath,['--import','data:text/javascript,'+encodeURIComponent(hook),fileURLToPath(new URL('./login.mjs',import.meta.url))],{stdio:['pipe','pipe','pipe']});
    const phone='+12025550123',id='1234567890ABCDEF1234567890ABCDEF',dropped='D'.repeat(32);
    const write=obj=>child.stdin.write(JSON.stringify(obj)+'\n');
    const lines=createInterface({input:child.stdout});const packets=[];
    try{
        write({key:Buffer.alloc(32).toString('base64'),privateAccounts:[]});
        for await(const line of lines){
            assert.ok(line.startsWith('WSN1 '),'only framed events on stdout');
            const p=JSON.parse(line.slice(5));packets.push(p);
            if(p.state==='online'){
                write({action:'add',phone});
                write({action:'send',phone,id:'F'.repeat(32),connectionId:'previous-session',text:'stale draft'});
                write({action:'send',phone,id:dropped,connectionId:p.connectionId,text:'network drop'});
                write({action:'send',phone,id,connectionId:p.connectionId,text:'synthetic reply'});
            }
            if(packets.some(x=>x.state==='private-sent') && packets.some(x=>x.state==='private-command-error' && x.id===dropped))break;
        }
        assert.ok(packets.some(p=>p.state==='private-text' && p.phone===phone && p.key===id && p.outgoing && p.body==='synthetic reply'));
        assert.ok(packets.some(p=>p.state==='private-command-error' && p.id==='F'.repeat(32) && p.dispatched===false),'stale connection proves the text was never sent');
        assert.ok(packets.some(p=>p.state==='private-command-error' && p.id===dropped && p.dispatched===true),'a failure inside sendMessage stays unconfirmed');
        assert.ok(!packets.some(p=>p.state==='private-text' && p.body==='stale draft'));
        assert.ok(packets.some(p=>p.state==='private-sent' && p.id===id));
    }finally{lines.close();child.stdin.end();child.kill();}
});

test('group inbox retries a partial roster and transmits only on the selected connection',{timeout:8000},async t=>{
    const child=spawn(process.execPath,['--import','data:text/javascript,'+encodeURIComponent(hook),fileURLToPath(new URL('./login.mjs',import.meta.url))],{stdio:['pipe','pipe','pipe']});
    t.after(()=>child.kill());
    const jid='123456789@g.us',token='a'.repeat(32),id='B'.repeat(32),stale='C'.repeat(32);
    const write=obj=>child.stdin.write(JSON.stringify(obj)+'\n');
    const lines=createInterface({input:child.stdout});
    const packets=[];let connectionId;
    try{
        write({key:Buffer.alloc(32).toString('base64'),groupChat:true,allGroups:true,watchGroups:[{jid,token}]});
        for await(const line of lines){
            const p=JSON.parse(line.slice(5));packets.push(p);
            if(p.state==='online')connectionId=p.connectionId;
            if(p.state==='roster'){
                if(!p.complete){write({action:'groups-refresh'});continue;}
                write({action:'group-send',jid,token,text:'stale',id:stale,connectionId:'old'});
                write({action:'group-send',jid,token,text:'current',id,connectionId});
            }
            if(p.state==='group-text' && p.id===id)break;
        }
        assert.deepEqual(packets.filter(p=>p.state==='roster').map(p=>[p.jid,p.token,p.complete]),[[jid,token,false],[jid,token,true]]);
        assert.ok(packets.some(p=>p.state==='group-send-error' && p.id===stale && p.dispatched===false));
        assert.ok(!packets.some(p=>p.state==='group-text' && p.id===stale));
        assert.ok(packets.some(p=>p.state==='group-text' && p.id===id && p.jid===jid && p.body==='current'));
    }finally{lines.close();child.stdin.end();child.kill();}
});
