export const eligible=r=>r.role==='assistant'&&r.enabled&&r.binding&&r.scope==='all'&&!r.deleted
const key=r=>JSON.stringify([r.code,r.generation])

// One registry per unlocked workspace. Placement is independent of the lifetime
// of each browser, including when the user closes the chat module itself.
export function createWebSessions(send,render) {
  const pages=new Map()
  const closed=new Set()
  let restoring
  const delays=[3000,10000,30000]
  let locked=false

  function get(row) {
    const entry=pages.get(row?.code)
    return entry && row.generation===entry.generation ? entry : null
  }
  function drop(entry) {
    if(!entry || pages.get(entry.code)!==entry)return
    pages.delete(entry.code)
    clearTimeout(entry.timer)
    if(entry.identity)send('web.close',{view:entry.identity.view}).catch(()=>{})
  }
  function close(row) {
    closed.add(key(row))
    drop(get(row))
    render()
  }
  function closeAll() {
    for(const entry of pages.values())drop(entry)
    if(!locked)render()
  }
  function fail(entry,message,retry) {
    if(pages.get(entry.code)!==entry || !entry.identity)return
    clearTimeout(entry.timer)
    const delay=retry && delays[entry.attempt]
    entry.identity=null
    entry.error=message
    entry.state=delay?'reconnecting':'failed'
    if(delay)entry.timer=setTimeout(()=>{
      if(pages.get(entry.code)===entry)start(entry,entry.attempt+1)
    },delay)
    render()
  }
  function start({code,generation},attempt=0) {
    if(locked)return
    drop(pages.get(code))
    const identity={account:code,generation,view:crypto.randomUUID()}
    const entry={code,generation,identity,attempt,state:'loading'}
    pages.set(code,entry)
    entry.timer=setTimeout(()=>{
      if(pages.get(code)===entry && entry.state==='loading'){entry.state='slow';render()}
    },30000)
    send('web.open',identity).catch(e=>fail(entry,e.message,false))
    render()
  }
  function open(row,reload=false) {
    closed.delete(key(row))
    const previous=get(row)
    if(reload || !previous || previous.state==='failed')start(row)
  }
  function status({view,state}) {
    const entry=[...pages.values()].find(p=>p.identity && p.identity.view===view)
    if(!entry)return
    const counter=/^signed-([0-9]{1,6})$/.exec(state)
    const presence=counter?'signed':state
    const unread=counter?Number(counter[1]):undefined
    if(['signed','pair','unknown','offline'].includes(presence)&&(entry.presence!==presence||entry.unread!==unread)){
      entry.presence=presence
      entry.unread=unread
      render()
    }
    if(state==='ready') {
      clearTimeout(entry.timer)
      entry.state='ready'
      entry.attempt=0
      render()
    }
    if(state==='failed')fail(entry,'网页版无法加载，请检查网络和 WebView2 运行环境。后台采集独立运行。',true)
    if(state==='closed')fail(entry,'助理授权已变化，请重新核对账号。',false)
  }
  function ensure(row) {
    if(!closed.has(key(row))&&!get(row))open(row)
  }
  // Restore each saved profile once, even when another module is open.
  // A failed profile check must never prevent other pages from opening.
  function restore() {
    return restoring ??= send('maintenance.accounts').then(({rows})=>Promise.allSettled(
      rows.filter(eligible).map(async row=>{
        if(locked)return
        const args={account:row.code,generation:row.generation}
        if(row.transport==='device'&&row.phoneTail){
          send('device.resume',args).then(({started})=>{
            if(started&&!locked)window.dispatchEvent(new Event('nexus-devices'))
          }).catch(()=>{})
        }
        const {saved}=await send('web.saved',{...args,view:crypto.randomUUID()})
        if(saved&&!locked)ensure(row)
      })
    ))
  }
  function reconcile(rows) {
    for(const entry of pages.values()) {
      if(!rows.some(r=>get(r)===entry))drop(entry)
    }
  }
  function lock() {
    locked=true
    closeAll()
  }
  return {get,open,ensure,restore,close,closeAll,status,reconcile,lock,
    get count(){return [...pages.values()].filter(p=>p.identity).length}}
}
