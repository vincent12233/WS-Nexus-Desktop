import assert from 'node:assert/strict';
import test from 'node:test';
import {spawn} from 'node:child_process';
import {fileURLToPath} from 'node:url';
import {once} from 'node:events';

const socketMock=`
import {EventEmitter} from 'node:events';
export const proto={HistorySync:{HistorySyncType:{}}},DEFAULT_CONNECTION_CONFIG={},Browsers={windows:()=>[]};
export const DisconnectReason={loggedOut:401,connectionReplaced:440,badSession:500,multideviceMismatch:411,forbidden:403,restartRequired:515};
export function downloadContentFromMessage(){}
let attempt=0;
export default function(){
    const ev=new EventEmitter(), ws=new EventEmitter();
    setImmediate(()=>{
        if(++attempt<=8)ev.emit('connection.update',{connection:'close',lastDisconnect:{error:{output:{statusCode:408}}}});
        else{
            ev.emit('connection.update',{connection:'open'});
            setImmediate(()=>ev.emit('connection.update',{connection:'close',lastDisconnect:{error:{output:{statusCode:Number(process.env.FINAL_REASON)}}}}));
        }
    });
    return {ev,ws,end(){},query:async()=>({content:[]})};
}
`;
const mocks={'@whiskeysockets/baileys':socketMock,'@whiskeysockets/baileys/lib/Socket/socket.js':'export function makeSocket(){}',
    './auth.mjs':'export const inboxIdentity=()=>String();export const openAuth=()=>({archive:()=>[],saveArchive(){},historyRequested:()=>0,markHistoryRequested(){},state:{creds:{me:{id:"fixture"}}},save(){},revoke(){}});',
    pino:'export default ()=>({});',qrcode:'export default {};'};
const hook=`import {registerHooks} from 'node:module';
const mocks=${JSON.stringify(mocks)};registerHooks({resolve(id,context,next){return Object.hasOwn(mocks,id)?
    {url:'data:text/javascript,'+encodeURIComponent(mocks[id]),shortCircuit:true}:next(id,context);}});
const timer=globalThis.setTimeout;globalThis.setTimeout=(fn,ms,...args)=>{
    if(fn.name==='connect'){process.stderr.write(ms+'\\n');return timer(fn,1,...args);}
    return timer(fn,ms,...args);};`;
for(const [name,group,terminal,state] of [['private',false,401,'revoked'],['support',true,440,'replaced'],['VIP',true,403,'session-error']]){
    test(name+' survives eight transport outages and stops on '+state,{timeout:6000},async t=>{
        const child=spawn(process.execPath,['--import','data:text/javascript,'+encodeURIComponent(hook),fileURLToPath(new URL('./login.mjs',import.meta.url))],
            {stdio:['pipe','pipe','pipe'],env:{...process.env,FINAL_REASON:String(terminal)}});
        t.after(()=>child.kill());
        let stdout='',stderr='';
        child.stdout.on('data',d=>stdout+=d);child.stderr.on('data',d=>stderr+=d);
        child.stdin.write(JSON.stringify(group?{key:'',groupChat:true,allGroups:true}:{key:'',privateAccounts:[]})+'\n');
        const [code]=await once(child,'close');
        assert.equal(code,0);
        const events=stdout.trim().split('\n').map(row=>JSON.parse(row.slice(5)).state);
        assert.equal(events.filter(e=>e==='reconnecting').length,8);
        assert.ok(events.includes('online'));assert.equal(events.at(-1),state);
        const waits=stderr.trim().split('\n').map(Number);
        assert.equal(waits.length,8);
        waits.forEach((ms,i)=>{const base=Math.min(60000,1000*2**i);assert.ok(ms>=base && ms<base+500);});
    });
}
