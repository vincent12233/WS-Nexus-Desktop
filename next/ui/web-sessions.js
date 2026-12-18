export const eligible=r=>r.role==='assistant'&&r.enabled&&r.binding&&r.scope==='all'&&!r.deleted
const key=r=>JSON.stringify([r.code,r.generation])

// Honor pinned and manually ordered accounts during startup as well as display.
export function cards(rows,options={}) {
  const saved=new Map()
  if(Array.isArray(options.webCards))options.webCards.forEach((card,order)=>{
    if(card&&typeof card.account==='string')saved.set(key({code:card.account,generation:card.generation}),{card,order})
  })
  return rows.map(r=>{
    const {card,order}=saved.get(key(r))||{}
    return {...r,order:order??Number.MAX_SAFE_INTEGER,pinned:!!card?.pinned,
      alias:typeof card?.alias==='string'?card.alias:'',
      photo:typeof card?.photo==='string'&&card.photo.startsWith('data:image/jpeg;base64,')?card.photo:''}
  }).sort((a,b)=>b.pinned-a.pinned||a.order-b.order)
}

// One registry per unlocked workspace. Placement is independent of the lifetime
// of each browser, including when the user closes the chat module itself.
export function createWebSessions(send,render,options) {
  const pages=new Map()
  const closed=new Set()
  let restoring,authorized,firstOpen
  const opened=new Promise(resolve=>{firstOpen=resolve})
  const current=row=>!locked&&(!authorized||authorized.has(key(row)))
  const delays=[3000,10000,30000]
  let locked=false,disconnected=false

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
    entry.retryable=retry
    entry.presence=entry.unread=undefined
    entry.error=message
    entry.state=retry&&disconnected?'waiting':delay?'reconnecting':'failed'
    if(entry.state==='reconnecting')entry.timer=setTimeout(()=>{
      if(pages.get(entry.code)===entry)start(entry,entry.attempt+1)
    },delay)
    render()
  }
  function start({code,generation},attempt=0) {
    if(!current({code,generation}))return
    drop(pages.get(code))
    const identity={account:code,generation,view:crypto.randomUUID()}
    const entry={code,generation,identity,attempt,state:'loading'}
    pages.set(code,entry)
    entry.timer=setTimeout(()=>{
      if(pages.get(code)===entry && entry.state==='loading'){entry.state='slow';render()}
    },30000)
    send('web.open',identity).catch(e=>fail(entry,e.message,false))
    firstOpen()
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
    if(state==='ready'&&entry.state!=='ready') {
      clearTimeout(entry.timer)
      entry.state='ready'
      // A renderer can crash just after navigation. Only a sustained run earns
      // a fresh retry budget. A subsequent navigation is still the same view.
      if(entry.attempt)entry.timer=setTimeout(()=>{entry.attempt=0},60000)
      render()
    }
    if(state==='failed')fail(entry,'网页版无法加载，请检查网络和 WebView2 运行环境。后台采集独立运行。',true)
    if(state==='closed')fail(entry,'助理授权已变化，请重新核对账号。',false)
  }
  function ensure(row) {
    if(current(row)&&!closed.has(key(row))&&!get(row))open(row)
  }
  // WinUI handles calls in order. Limit outstanding probes so the selected page
  // can open and accept input while the rest of the profiles are being restored.
  async function discover(){
    const {rows}=await send('maintenance.accounts')
    const queue=cards(rows.filter(eligible),options)
    let index=0
    async function worker(){
      while(!locked&&index<queue.length){
        const row=queue[index++]
        if(!current(row))continue
        const args={account:row.code,generation:row.generation}
        const profile=send('web.saved',{...args,view:crypto.randomUUID()}).then(({saved})=>{
          if(saved)ensure(row)
        })
        const receiver=row.transport==='device'&&row.phoneTail
          ?send('device.resume',args).then(({started})=>{
            if(started&&current(row))window.dispatchEvent(new Event('nexus-devices'))
          }):null
        await Promise.allSettled([profile,receiver])
      }
    }
    await Promise.all([worker(),worker()])
  }
  function restore() {
    return restoring??=discover().catch(error=>{restoring=null;throw error})
  }
  function foreground(){
    return Promise.race([opened,restore()])
  }
  function offline(){
    disconnected=true
    let changed=false
    for(const entry of pages.values()){
      if(entry.state!=='reconnecting')continue
      clearTimeout(entry.timer)
      entry.state='waiting'
      changed=true
    }
    if(changed)render()
  }
  function online(){
    disconnected=false
    for(const entry of [...pages.values()]){
      if(entry.retryable&&!entry.identity)start(entry)
    }
  }
  function reconcile(rows) {
    authorized=new Set(rows.map(key))
    for(const entry of pages.values())if(!current(entry))drop(entry)
  }
  function lock() {
    locked=true
    closeAll()
  }
  return {get,open,ensure,restore,foreground,offline,online,close,closeAll,status,reconcile,lock,
    get count(){return [...pages.values()].filter(p=>p.identity).length}}
}
