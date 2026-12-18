import {test} from 'node:test'
import assert from 'node:assert/strict'
import {createWebSessions} from './web-sessions.js'

const a={code:'A',generation:1}, b={code:'B',generation:1}
function fixture(t) {
  t.mock.timers.enable({apis:['setTimeout']})
  const sent=[]
  const pages=createWebSessions(async(action,args)=>{sent.push({action,...args})},()=>{})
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

test('only the failed browser retries, with bounded delays and no retries after lock',t=>{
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

test('a crashing browser cannot reset its retry budget with brief ready events',t=>{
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
