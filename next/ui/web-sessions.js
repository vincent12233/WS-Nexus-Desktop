// One registry per unlocked workspace. Placement is independent of the lifetime
// of each browser, including when the user closes the chat module itself.
export function createWebSessions(send,render) {
  const pages=new Map()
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
    const previous=get(row)
    if(reload || !previous || previous.state==='failed')start(row)
  }
  function status({view,state}) {
    const entry=[...pages.values()].find(p=>p.identity && p.identity.view===view)
    if(!entry)return
    if(state==='ready') {
      clearTimeout(entry.timer)
      entry.state='ready'
      entry.attempt=0
      render()
    }
    if(state==='failed')fail(entry,'网页版无法加载，请检查网络和 WebView2 运行环境。后台采集独立运行。',true)
    if(state==='closed')fail(entry,'助理授权已变化，请重新核对账号。',false)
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
  return {get,open,close,closeAll,status,reconcile,lock,
    get count(){return [...pages.values()].filter(p=>p.identity).length}}
}
