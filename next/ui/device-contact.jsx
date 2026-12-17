import { useLayoutEffect, useRef, useState } from 'preact/hooks'
import { call, trial } from './api.js'
import { Contacts } from './icons.js'

export function DeviceContact({contact}) {
  const [photo,include]=useState(false)
  const [result,show]=useState(null),[error,warn]=useState(''),[busy,wait]=useState(false)
  const [enlarge,zoom]=useState(false)
  const pending=useRef(null)
  const {account,phone:peer,id:customerId,threadId,version}=contact
  function stop(){
    const job=pending.current
    pending.current=null
    clearTimeout(job?.timer)
    if(job?.ticket)call('device.contactCancel',{ticket:job.ticket}).catch(()=>{})
  }
  useLayoutEffect(()=>{
    wait(false);show(null);warn('');include(false)
    return stop
  },[account,peer,customerId,threadId,version])
  if(trial||!peer)return null
  async function lookup(){
    const job=pending.current={}
    wait(true);show(null);warn('');zoom(false)
    async function step(){
      try{
        const data=job.ticket?await call('device.contactPoll',{ticket:job.ticket}):
          await call('device.contact',{account,peer,customerId,threadId,version,photo,confirm:true})
        if(pending.current!==job){
          if(data.ticket)call('device.contactCancel',{ticket:data.ticket}).catch(()=>{})
          return
        }
        if(data.ticket){ job.ticket=data.ticket;job.timer=setTimeout(step,180);return }
        pending.current=null;wait(false);show(data)
      }catch(e){
        if(pending.current===job){pending.current=null;wait(false);warn(e.message)}
      }
    }
    await step()
  }
  return <section class="as-form as-history" aria-label="核对设备联系人">
    <div>
      <h2><Contacts/>核对设备联系人</h2>
      <small>仅核对助理 {account} 当前连接中的 <bdi>{peer}</bdi>。不会修改通讯录或客户档案。</small>
    </div>
    <label><input type="checkbox" disabled={busy} checked={photo}
      onChange={e=>{include(e.currentTarget.checked);show(null);warn('')}}/>同时核对头像（需媒体授权）</label>
    {busy?<button class="btn" onClick={()=>{stop();wait(false)}}>取消查询</button>:
      <button class="btn" onClick={lookup}>查询这个联系人</button>}
    {error&&<p role="alert">{error}</p>}
    {result&&<div class="as-form" role="status">
      <div class="chat-tool-nav"><strong>{result.transport==='device'?'设备直连':'本机 WAHA'}</strong>
        <button class="link" onClick={()=>{show(null);include(false)}}>清除查询结果</button>
      </div>
      {result.transport==='device'&&<small>只显示本次连接收到的名称和昵称。未提供时，请在收到该联系人的消息后重试。</small>}
      <p>档案姓名　<bdi>{contact.name}</bdi></p>
      <label class="field">{result.transport==='device'?'设备显示名称':'设备通讯录名称'}<input readOnly dir="auto" value={result.name||''}
        placeholder="未提供" onFocus={e=>e.currentTarget.select()}/></label>
      <p>个人昵称　<bdi>{result.pushname||'未提供'}</bdi></p>
      {result.photo&&<button class="link" aria-label={enlarge?'收起头像':'放大头像'}
        aria-expanded={enlarge} onClick={()=>zoom(!enlarge)} style="flex-wrap:wrap">
        <img width={enlarge?320:76} style="max-width:100%;height:auto;border-radius:12px" src={result.photo}
          alt="设备头像" onError={()=>show({...result,photo:'',note:'无法显示头像，请重新核对。'})}/>
        {enlarge?'收起头像':'放大头像'}
      </button>}
      {result.note&&<small>{result.note}</small>}
    </div>}
  </section>
}
