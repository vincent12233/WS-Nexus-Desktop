import {test} from 'node:test'
import assert from 'node:assert/strict'
import {captureStatus,createWebSessions} from './web-sessions.js'

const a={code:'A',generation:1}, b={code:'B',generation:1}
function fixture(t) {
  t.mock.timers.enable({apis:['setTimeout']})
  const sent=[]
  const pages=createWebSessions(async(action,args)=>{sent.push({action,...args});if(action==='web.checkOwner')return {conflict:false}},()=>{})
  const opened=row=>pages.get(row).identity.view
  const status=(row,state)=>pages.status({view:opened(row),state})
  return {sent,pages,opened,status}
}

test('switching never reloads an open account, closing and rebinding are isolated',t=>{
  const {sent,pages,opened,status}=fixture(t)
  pages.open(a)
  pages.open(b)
  const first=opened(a),other=opened(b)
  status(b,'ready')
  status(a,'ready')
  pages.open(a)
  pages.open(b)
  assert.equal(sent.length,2)
  assert.notEqual(first,other)
  pages.open(b,true)
  assert.notEqual(other,opened(b))
  assert.equal(sent[2].view,other)
  pages.status({view:other,state:'failed'})
  t.mock.timers.tick(30000)
  assert.equal(pages.get(b).state,'slow')
  assert.equal(opened(a),first)
  const updated={...b,generation:2}
  pages.reconcile([a,updated])
  assert.equal(pages.get(b),null)
  assert.equal(pages.get(updated),null)
  assert.equal(pages.count,1)
  pages.open(updated)
  pages.close(a)
  assert.equal(sent.at(-1).view,first)
  assert.equal(pages.get(updated).identity.generation,2)
})

test('only the failed browser retries, with bounded delays and no retries after lock',async t=>{
  const {sent,pages,opened,status}=fixture(t)
  pages.open(a)
  pages.open(b)
  status(a,'ready')
  const first=opened(a)
  for(const wait of [3000,10000,30000]) {
    const stale=opened(b)
    status(b,'failed')
    assert.equal(pages.get(b).state,'reconnecting')
    t.mock.timers.tick(wait-1)
    assert.equal(pages.get(b).identity,null)
    t.mock.timers.tick(1)
    await new Promise(resolve=>setImmediate(resolve)) // deliver the host's open acknowledgement
    assert.notEqual(opened(b),stale)
    assert.equal(opened(a),first)
  }
  status(b,'failed')
  t.mock.timers.tick(60000)
  assert.equal(pages.get(b).state,'failed')
  pages.open(b)
  status(b,'failed')
  pages.lock()
  const count=sent.length
  t.mock.timers.tick(60000)
  pages.open(a)
  assert.equal(sent.length,count)
  assert.equal(pages.count,0)
  assert.deepEqual(sent.at(-1),{action:'web.close',view:first})
})

test('no reconnect for revoked or manually closed accounts',t=>{
  const {sent,pages,status}=fixture(t)
  pages.open(a)
  pages.open(b)
  status(a,'closed')
  status(b,'failed')
  pages.close(b)
  t.mock.timers.tick(60000)
  assert.equal(sent.length,2)
  assert.equal(pages.get(a).state,'failed')
  assert.equal(pages.get(b),null)
})

test('unlock restores saved assistants once and respects manual close during discovery', async t=>{
  t.mock.timers.enable({apis:['setTimeout']})
  const sent=[]
  const rows=[a,b,{code:'C'},{code:'D'},{code:'E',enabled:false},{code:'F',role:'support'}].map(r=>({
    role:'assistant',enabled:true,scope:'all',binding:'bound',generation:1,transport:'device',phoneTail:'1234',...r
  }))
  const pages=createWebSessions(async(action,args)=>{
    sent.push({action,...args})
    if(action==='maintenance.accounts')return {rows}
    if(action==='device.resume')return {started:false}
    if(action==='web.saved'){
      if(args.account==='B')pages.close(b)
      if(args.account==='C')throw Error('invalid profile')
      return {saved:args.account!=='D'}
    }
  },()=>{})
  await Promise.all([pages.restore(),pages.restore()])
  const accounts=action=>sent.filter(r=>r.action===action).map(r=>r.account)
  assert.deepEqual(accounts('web.open'),['A'])
  assert.deepEqual(accounts('device.resume'),['A','B','C','D'])
  assert.deepEqual(accounts('device.start'),[])
  pages.ensure(b)
  assert.equal(pages.get(b),null)
  const view=pages.get(a).identity.view
  pages.status({view,state:'ready'})
  assert.equal(pages.get(a).presence,undefined)
  pages.status({view,state:'signed'})
  assert.equal(pages.get(a).presence,'signed')
  pages.status({view,state:'signed-12'})
  assert.equal(pages.get(a).unread,12)
  pages.status({view,state:'signed-0'})
  assert.equal(pages.get(a).unread,0)
  pages.status({view,state:'pair'})
  assert.equal(pages.get(a).unread,undefined)
  assert.equal(pages.get(a).presence,'pair')
  pages.lock()
})

test('a late restore reply cannot open a profile after lock',async()=>{
  let reply
  const pages=createWebSessions(async action=>{
    if(action==='maintenance.accounts')return {rows:[{...a,role:'assistant',enabled:true,scope:'all',binding:'A'}]}
    if(action==='web.saved')return new Promise(resolve=>{reply=resolve})
    assert.fail(action)
  },()=>{})
  const pending=pages.restore()
  await Promise.resolve()
  pages.lock()
  reply({saved:true})
  await pending
  assert.equal(pages.count,0)
})

test('unlock prioritizes the pinned profile and shows it while the next check is blocked',async t=>{
  t.mock.timers.enable({apis:['setTimeout']})
  const rows=[a,b,{code:'C',generation:1}].map(r=>({...r,binding:r.code,enabled:true,role:'assistant',scope:'all'}))
  const probes=[],opens=[]
  let finish
  const pages=createWebSessions(async(action,args)=>{
    if(action==='maintenance.accounts')return {rows}
    if(action==='web.open')opens.push(args.account)
    if(action==='web.saved'){
      probes.push(args.account)
      if(args.account==='A')return new Promise(resolve=>{finish=resolve})
      return {saved:true}
    }
  },()=>{},{webCards:[{account:'B',generation:1,pinned:true}]})
  const all=pages.restore()
  await pages.foreground()
  assert.deepEqual(probes.slice(0,2),['B','A'])
  assert.equal(opens[0],'B')
  pages.reconcile(rows.slice(1))
  finish({saved:true})
  await all
  assert.deepEqual(opens,['B','C'])
  pages.lock()
})

test('network recovery restarts only failed pages and cancels outstanding retry timers',t=>{
  const {pages,opened,status,sent}=fixture(t)
  const c={code:'C',generation:1}
  for(const row of [a,b,c])pages.open(row)
  status(a,'ready')
  const healthy=opened(a)
  status(b,'failed')
  status(c,'closed')
  pages.online()
  const recovered=opened(b)
  status(b,'ready')
  pages.online()
  t.mock.timers.tick(30000)
  assert.equal(opened(a),healthy)
  assert.equal(opened(b),recovered)
  assert.equal(pages.get(c).identity,null)
  assert.equal(sent.filter(r=>r.action==='web.open').length,4)
  status(b,'failed')
  pages.close(b)
  pages.online()
  assert.equal(pages.get(b),null)
})

test('temporary discovery failure is retryable from the workbench',async t=>{
  t.mock.timers.enable({apis:['setTimeout']})
  let calls=0
  const pages=createWebSessions(async action=>{
    if(action==='maintenance.accounts'){
      if(!calls++)throw Error('busy')
      return {rows:[{...a,role:'assistant',enabled:true,scope:'all',binding:'A'}]}
    }
    if(action==='web.saved')return {saved:true}
  },()=>{})
  await assert.rejects(pages.restore(),/busy/)
  await pages.foreground()
  assert.ok(pages.get(a)?.identity)
  pages.lock()
})

test('a crashing browser cannot reset its retry budget with brief ready events',async t=>{
  const {pages,opened,status,sent}=fixture(t)
  pages.open(a)
  pages.open(b)
  status(a,'ready')
  const healthy=opened(a)
  for(const delay of [3000,10000,30000]){
    status(b,'ready')
    status(b,'signed-2')
    const old=opened(b)
    status(b,'failed')
    t.mock.timers.tick(delay-1)
    assert.equal(pages.get(b).identity,null)
    t.mock.timers.tick(1)
    await new Promise(resolve=>setImmediate(resolve))
    assert.notEqual(opened(b),old)
  }
  status(b,'ready')
  status(b,'failed')
  t.mock.timers.tick(120000)
  assert.equal(pages.get(b).state,'failed')
  assert.equal(sent.filter(e=>e.action==='web.open'&&e.account==='B').length,4)
  assert.equal(opened(a),healthy)
})

test('stable operation restores the budget even with repeated navigation events',t=>{
  const {pages,status}=fixture(t)
  pages.open(a)
  status(a,'failed')
  t.mock.timers.tick(3000)
  status(a,'ready')
  t.mock.timers.tick(45000)
  status(a,'ready')
  t.mock.timers.tick(15000)
  status(a,'failed')
  t.mock.timers.tick(3000)
  assert.equal(pages.get(a).state,'loading')
})

test('hold retries during an outage and restore only eligible pages on reconnect',t=>{
  const {pages,status,opened,sent}=fixture(t)
  const c={code:'C',generation:1},d={code:'D',generation:1}
  for(const row of [a,b,c,d])pages.open(row)
  status(a,'ready')
  const healthy=opened(a)
  status(b,'failed')
  pages.offline()
  status(c,'failed')
  status(d,'closed')
  t.mock.timers.tick(120000)
  assert.equal(sent.length,4)
  assert.equal(pages.get(b).state,'waiting')
  assert.equal(pages.get(c).state,'waiting')
  pages.close(c)
  pages.online()
  pages.online()
  assert.equal(sent.length,5)
  assert.equal(opened(a),healthy)
  assert.equal(pages.get(b).state,'loading')
  assert.equal(pages.get(c),null)
  assert.equal(pages.get(d).state,'failed')
  pages.offline()
  status(b,'failed')
  pages.lock()
  pages.online()
  assert.equal(pages.count,0)
})

test('self-profile evidence is per sign-in, never inferred from a matching suffix or an old tab',async t=>{
  const {pages,opened,status}=fixture(t)
  const one='+12025550123',other='+44205550123'
  pages.open(a);pages.open(b)
  for(const row of [a,b]){status(row,'ready');status(row,'signed')}
  const page=pages.get(a), {identity,login}=page
  const event=phone=>pages.status({view:identity.view,state:'owner',phone})
  for(const bad of ['01234567','+01234567','+123456','+1234567890123456',one+'@lid',null,{}]){
    event(bad)
    assert.equal(page.owner,undefined)
  }
  assert.equal(pages.confirmOwner(a,identity,login,one),true)
  assert.equal(captureStatus(page,{phone:one}).checked,true)
  await event(other)
  assert.equal(pages.get(b).owner,undefined)
  assert.equal(page.declared,undefined)
  assert.equal(pages.confirmOwner(a,identity,login,one),false)
  const conflict=captureStatus(page,{phone:one})
  assert.ok(conflict.mismatch&&!conflict.linked&&!conflict.healthy)
  pages.chatOnly(a)
  status(a,'pair')
  await event(one)
  assert.equal(page.owner,undefined)
  assert.equal(page.chatOnly,undefined)
  status(a,'signed')
  assert.equal(pages.confirmOwner(a,identity,login,one),false)
  assert.equal(captureStatus(page,{phone:one}).linked,false)
  await event(one)
  assert.equal(captureStatus(page,{phone:one}).healthy,true)
  status(a,'navigation')
  assert.equal(page.owner,undefined)
  pages.open(a,true)
  status(a,'signed')
  await event(one)
  assert.equal(pages.get(a).owner,undefined)
  pages.lock()
})

test('limited archive verification cannot report a healthy receiver',()=>{
  const page={presence:'signed',owner:'+12025550123'}
  const receiver={phone:page.owner,phase:'online'}
  for(const k of ['archiveLimited','followCustomers','knownOnly','peer']){
    const state=captureStatus(page,{...receiver,[k]:true})
    assert.equal(state.label,'部分采集')
    assert.ok(state.checked&&!state.healthy)
  }
  assert.equal(captureStatus(page,{...receiver,archiveWaiting:true}).label,'核对归档中')
  assert.equal(captureStatus(page,{...receiver,phase:'reconnecting'}).healthy,false)
  assert.equal(captureStatus(page,null).label,'开启采集')
})

test('offline unlock defers sealed plans until network recovery and never grants new access',async()=>{
  const rows=[a,b,{code:'C',generation:1,transport:'waha'}].map(r=>({
    role:'assistant',enabled:true,scope:'all',binding:'owner',transport:'device',phoneTail:'0123',...r
  }))
  const calls=[]
  const pages=createWebSessions(async(action,args)=>{
    if(action==='maintenance.accounts')return {rows}
    if(action==='web.saved')return {saved:false}
    calls.push({action,...args})
    return {started:false}
  },()=>{})
  pages.offline()
  await pages.restore()
  assert.deepEqual(calls,[])
  pages.reconcile(rows.slice(1))
  pages.online();pages.online()
  await Promise.resolve()
  assert.deepEqual(calls,[{action:'device.resume',account:'B',generation:1}])
  pages.offline();pages.lock();pages.online()
  assert.equal(calls.length,1)
})

test('an old profile check cannot clear a conflict on the next web login',async t=>{
  t.mock.timers.enable({apis:['setTimeout']})
  const pending=[]
  const pages=createWebSessions(async action=>{
    if(action==='web.checkOwner')return new Promise(resolve=>pending.push(resolve))
  },()=>{})
  pages.open(a)
  const page=pages.get(a),view=page.identity.view
  const signed=()=>{
    pages.status({view,state:'signed'})
    return pages.status({view,state:'owner',phone:'+12025550123'})
  }
  const previous=signed()
  assert.equal(captureStatus(page,null).linked,false)
  pages.status({view,state:'pair'})
  const next=signed()
  pending[1]({conflict:true})
  await next
  pending[0]({conflict:false})
  await previous
  assert.equal(captureStatus(page,null).mismatch,true)
  assert.equal(pages.confirmOwner(a,page.identity,page.login,page.owner),false)
  pages.lock()
})

test('history repair stays independent of account verification and live capture',()=>{
  const page={presence:'signed',owner:'+12025550123'}
  const status=(historySync,extra)=>captureStatus(page,{phone:page.owner,phase:'online',historySync,...extra})
  assert.equal(status('scheduled').issue,'历史待补收')
  assert.equal(status('receiving').label,'正在补收')
  assert.equal(status('requested',{historyAttempt:2}).label,'正在补收')
  assert.equal(status('timeout').label,'历史待核对')
  assert.ok(status('partial').linked&&!status('partial').healthy)
  assert.equal(status('scheduled',{phase:'reconnecting'}).label,'正在重连')
  assert.equal(status('partial',{phone:'+12025550124'}).label,'号码不一致')
  assert.equal(status('received').label,'采集中')
  assert.ok(status('received').healthy)
})

test('a network recovery burst leaves room for foreground calls and skips cancelled pages',async t=>{
  t.mock.timers.enable({apis:['setTimeout']})
  const rows=Array.from({length:40},(_,i)=>({code:'A'+i,generation:1,role:'assistant',enabled:true,
    binding:'b'+i,scope:'all',phoneTail:'0123',transport:'device'}))
  const work=[],calls=[]
  let held=false
  const sessions=createWebSessions(async(action,args)=>{
    if(!held||action==='web.close')return
    calls.push([action,args.account])
    return new Promise(resolve=>work.push(()=>resolve({started:false})))
  },()=>{})
  sessions.reconcile(rows)
  sessions.offline()
  for(const row of rows){
    sessions.open(row)
    sessions.status({view:sessions.get(row).identity.view,state:'failed'})
  }
  held=true
  sessions.online()
  sessions.online()
  assert.equal(work.length,2)
  sessions.close(rows[4])
  sessions.reconcile(rows.filter(row=>row!==rows[7]))
  while(work.length){
    assert.ok(work.length<=2)
    work.shift()()
    await new Promise(resolve=>setImmediate(resolve))
  }
  assert.equal(sessions.count,38)
  const web=calls.filter(([a])=>a==='web.open').map(([,code])=>code)
  const device=calls.filter(([a])=>a==='device.resume').map(([,code])=>code)
  assert.equal(web.length,38)
  assert.equal(new Set(device).size,39)
  assert.equal(device.length,39)
  assert.ok(!web.includes('A4')&&!web.includes('A7')&&!device.includes('A7'))
  sessions.lock()
})

test('locking and another outage invalidate queued reconnect work',async t=>{
  t.mock.timers.enable({apis:['setTimeout']})
  const work=[]
  const sessions=createWebSessions(async action=>{
    if(action==='web.open')return new Promise(resolve=>work.push(resolve))
  },()=>{})
  sessions.offline()
  for(let n=0;n<20;n++){
    const row={code:'B'+n,generation:1}
    sessions.open(row)
    sessions.status({view:sessions.get(row).identity.view,state:'failed'})
  }
  work.splice(0).forEach(done=>done())
  sessions.online()
  assert.equal(work.length,2)
  sessions.offline()
  work.splice(0).forEach(done=>done())
  await new Promise(resolve=>setImmediate(resolve))
  assert.equal(work.length,0)
  sessions.online()
  assert.equal(work.length,2)
  sessions.lock()
  work.splice(0).forEach(done=>done())
  await new Promise(resolve=>setImmediate(resolve))
  assert.equal(work.length,0)
  assert.equal(sessions.count,0)
})

test('simultaneous renderer retries are paced, while a selected account jumps the queue',async t=>{
  t.mock.timers.enable({apis:['setTimeout']})
  const work=[],rows=Array.from({length:12},(_,n)=>({code:'CS'+n,generation:1}))
  let held=false
  const sessions=createWebSessions(async(action,args)=>{
    if(held&&action==='web.open')return new Promise(resolve=>work.push({code:args.account,resolve}))
  },()=>{})
  for(const row of rows){
    sessions.open(row)
    sessions.status({view:sessions.get(row).identity.view,state:'failed'})
  }
  held=true
  t.mock.timers.tick(3000)
  assert.equal(work.length,2)
  sessions.open(rows[11])
  assert.deepEqual(work.map(item=>item.code),['CS0','CS1','CS11'])
  const selected=sessions.get(rows[11]).identity
  const codes=[]
  while(work.length){
    const item=work.shift()
    codes.push(item.code)
    item.resolve()
    await new Promise(resolve=>setImmediate(resolve))
  }
  assert.equal(codes.length,12)
  assert.equal(sessions.count,12)
  assert.equal(sessions.get(rows[11]).identity,selected)
  sessions.lock()
})
