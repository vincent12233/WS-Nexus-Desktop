import { useEffect, useRef, useState } from 'preact/hooks'
import { call } from './api.js'

const stop=ticket=>call('catalogBridge.stop',{ticket}).catch(()=>{})

export function CatalogBridge({title,access,reading,setReading,fill,setError}) {
  const [allowed,allow]=useState(false)
  const [status,show]=useState('')
  const active=useRef(null)

  function finish(cancel=false){
    const job=active.current
    if(!job)return
    active.current=null
    clearTimeout(job.timer)
    clearTimeout(job.expiry)
    if(cancel&&job.ticket)stop(job.ticket)
    setReading(false)
  }
  useEffect(()=>{
    const close=()=>finish(true)
    window.addEventListener('nexus-lock',close)
    return ()=>{window.removeEventListener('nexus-lock',close);close()}
  },[])

  async function step(job){
    try {
      const data=job.ticket?await call('catalogBridge.poll',{ticket:job.ticket}):
        await call('catalogBridge.start',{...access,title,confirm:true})
      if(active.current!==job){
        if(data.ticket)stop(data.ticket)
        return
      }
      if(data.jid){
        finish()
        fill(data)
        show('已填入群编号和观察时间，请预览并核实。')
        return
      }
      if(data.ticket)job.ticket=data.ticket
      if(data.status)show(data.status)
      job.timer=setTimeout(()=>step(job),1000)
    }catch(e){
      if(active.current!==job)return
      finish();show('');setError(e.message)
    }
  }
  function start(){
    if(!title||!allowed||active.current)return
    allow(false);setError('');setReading(true);show('正在等待连接器提供群编号…')
    const job=active.current={}
    job.expiry=setTimeout(()=>{finish(true);show('60 秒内未收到群编号，连接已关闭。')},60000)
    step(job)
  }
  return <div class="grp-catalog" role="group" aria-label="Chrome 单群连接">
    <strong>Chrome 单群连接</strong>
    {reading?<button type="button" class="btn" onClick={()=>{finish(true);show('已取消连接。')}}>取消连接</button>:
      <button type="button" class="btn" disabled={!allowed} onClick={start}>获取群编号</button>}
    {!reading&&<p>{title?<label><input type="checkbox" checked={allowed} onChange={e=>allow(e.currentTarget.checked)}/>
      我同意向已安装的旧版 WS Nexus Chrome 连接器提供群名「{title}」，限 60 秒，只接收该群编号。收到后替换上方目录和观察时间。</label>:'请先填写准确的群名。'}</p>}
    {status&&<p role="status">{status}</p>}
  </div>
}
