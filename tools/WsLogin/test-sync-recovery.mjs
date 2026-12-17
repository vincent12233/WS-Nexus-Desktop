import assert from 'node:assert/strict';
import test from 'node:test';
import {spawn} from 'node:child_process';
import {createInterface} from 'node:readline';
import {fileURLToPath} from 'node:url';

const socketModule = `
import {EventEmitter} from 'node:events';
export const DEFAULT_CONNECTION_CONFIG={},Browsers={windows:name=>['Windows',name]},DisconnectReason={restartRequired:515,loggedOut:401,connectionReplaced:440};
export const proto={HistorySync:{HistorySyncType:{RECENT:3}},Message:{PeerDataOperationRequestType:{FULL_HISTORY_SYNC_ON_DEMAND:9}}};
export function downloadContentFromMessage(){}
let attempt=0;
export default function make(config){
 if(config.browser[1]!=='Desktop')throw Error('expected desktop history profile');
 const ev=new EventEmitter(),ws=new EventEmitter();
 setImmediate(()=>{
   if(++attempt===1){
     ev.emit('connection.update',{qr:'slow-qr'});
     ev.emit('creds.update',{me:{id:'fixture'}});
     ev.emit('connection.update',{isNewLogin:true});
     setTimeout(()=>ev.emit('connection.update',{connection:'close',lastDisconnect:{error:{output:{statusCode:515}}}}),15);
   }else{
     if(config.auth.creds.me?.id!=='fixture')throw Error('lost pairing credentials');
     ev.emit('connection.update',{connection:'open'});
   }
 });
 return {ev,ws,end(){},query:async()=>({}),resyncAppState:async()=>{},sendPeerDataOperationMessage:async()=>{}};
}
`;
const doubles={
 '@whiskeysockets/baileys':socketModule,
 '@whiskeysockets/baileys/lib/Socket/socket.js':socketModule.replace('export default function make','export function makeSocket'),
 './auth.mjs':"export const inboxIdentity=()=> 'f'.repeat(64);export function openAuth(){const creds={};let last=Number(process.env.PREVIOUS_REQUEST||0);return {state:{creds},save(up){Object.assign(creds,up)},archive:()=>[],saveArchive(){},historyRequested:()=>last,markHistoryRequested(t){last=t}}}",
 './archive.mjs':"export function archiveGate(){return {ready:false,snapshot(){this.ready=true},flush(){}}} export async function archiveSnapshot(){return []}",
 './directory.mjs':"export async function joinedDirectory(){return {result:'catalog',groups:[{id:'12345@g.us',name:'合成群'}]}} export function findTargetGroup(){}",
 './members.mjs':"export async function readRoster(q,jid){return {jid,at:1,people:[],complete:true}} export function membershipNotice(){} export function liveGroupSpeech(){}",
 qrcode:"export default {async toBuffer(){await new Promise(r=>setTimeout(r,12));return Buffer.from('obsolete')}}",
 pino:"export default ()=>({})"
};
const hook="import {registerHooks} from 'node:module';const mocks="+JSON.stringify(doubles)+
 ";registerHooks({resolve(id,ctx,next){return Object.hasOwn(mocks,id)?{url:'data:text/javascript,'+encodeURIComponent(mocks[id]),shortCircuit:true}:next(id,ctx)}});"+
 "const timeout=globalThis.setTimeout;globalThis.setTimeout=(fn,n,...a)=>timeout(fn,n===30000?30:n,...a);"+
 "const interval=globalThis.setInterval;globalThis.setInterval=(fn,n,...a)=>interval(fn,n===300000?40:n,...a);";

async function exercise(t,mode){
 const group=mode==='groups', token='a'.repeat(32);
 const child=spawn(process.execPath,['--import','data:text/javascript,'+encodeURIComponent(hook),fileURLToPath(new URL('./login.mjs',import.meta.url))],
   {stdio:['pipe','pipe','pipe'],env:{...process.env,PREVIOUS_REQUEST:mode==='recent'?String(Date.now()):'0'}});
 t.after(()=>child.kill());
 const write=obj=>child.stdin.write(JSON.stringify(obj)+'\n');
 const events=[];
 const closed=new Promise((resolve,reject)=>{
   child.once('error',reject);child.once('close',resolve);
 });
 const lines=createInterface({input:child.stdout});
 lines.on('line',line=>{
   const e=JSON.parse(line.slice(5));events.push(e);
   if(e.state==='online' && !group){
     for(let i=0;i<3;i++)write({action:'sync-settings',automatic:true,discover:true,directory:true});
   }
   if(e.state==='online')setTimeout(()=>child.stdin.end(),180);
 });
 write(group?{key:'',allGroups:true,watchGroups:[{jid:'12345@g.us',token}]}:{key:'',privateAccounts:[],discover:true,accountHistory:true});
 assert.equal(await closed,0);
 const states=events.map(e=>e.state);
 assert.ok(states.includes('paired') && states.includes('online'),states.join(','));
 assert.ok(!states.includes('qr'),'obsolete QR escaped after phone accepted pairing');
 assert.ok(!states.includes('failed'));
 if(group)assert.ok(events.filter(e=>e.state==='roster' && e.token===token).length>=2,'periodic roster reconciliation');
 else assert.equal(events.filter(e=>e.state==='private-sync' && e.result==='requested').length,mode==='recent'?0:1);
}
for(const mode of ['private','recent','groups'])test('paired session recovers · '+mode,{timeout:5000},t=>exercise(t,mode));
