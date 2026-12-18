import { useLayoutEffect, useRef, useState } from 'preact/hooks'
import { Contacts } from './icons.js'
import { call } from './api.js'

// Keep a device snapshot tied to the reviewed connection. VCF files can be
// compared across assistants, but a connected account's records cannot.
export function bookScope(row) {
  if(row&&!row.peer&&!row.knownOnly&&!row.archiveWaiting&&!row.archiveLimited&&['online','waiting','syncing'].includes(row.phase))
    return [row.account,row.ticket,row.approval,row.phone].join('/')
}

function snapshot(rows,result,scope) {
  const counts=new Map()
  for(const {phone} of rows)counts.set(phone,(counts.get(phone)||0)+1)
  return {
    scope, cards:rows.length,truncated:result.truncated,
    filename:(result.transport==='device'?'设备直连':'本机 WAHA')+' · '+new Date().toLocaleTimeString('zh-CN'),
    rows:rows.map(({name,pushname,phone,uid},i)=>({
      card:i+1,name:name||pushname||'未命名',pushname,phone,raw:phone,uid,count:counts.get(phone)
    }))
  }
}

export function DeviceBook({row,account,disabled,receive,warn}) {
  const [confirm,ask]=useState(false)
  const [progress,show]=useState(null)
  const job=useRef()
  const scope=bookScope(row)
  const cancel=task=>call('device.bookCancel',task.request).catch(()=>{})
  function stop(){
    const task=job.current
    if(!task)return
    job.current=null
    clearTimeout(task.timer)
    if(task.request.operation)cancel(task)
  }
  useLayoutEffect(()=>{
    ask(false);show(null)
    return stop
  },[account,scope])

  async function read(){
    if(!scope||job.current)return
    const {ticket,approval}=row
    const task=job.current={request:{account,ticket}}
    const rows=[]
    ask(false);show(0);warn('')
    try{
      const {operation}=await call('device.book',{account,ticket,approval,confirm:true})
      task.request.operation=operation
      if(job.current!==task){cancel(task);return}
      while(job.current===task){
        const result=await call('device.bookPoll',task.request)
        if(job.current!==task)return
        if(result.phase==='waiting'){
          await new Promise(resolve=>{task.timer=setTimeout(resolve,200)})
          continue
        }
        rows.push(...result.rows)
        if(result.phase==='done'){
          job.current=null
          show(null)
          receive(snapshot(rows,result,scope))
          return
        }
        show(rows.length)
      }
    }catch(e){
      if(job.current===task){stop();show(null);warn(e.message)}
    }
  }

  if(row?.archiveLimited&&!row.peer&&!row.knownOnly)return <small>正在后台核对归档。完成后可同步通讯录，期间可继续接收普通私聊。</small>
  if(!scope)return <small>同步通讯录需先在账号管理为该助理开启全部私聊的在线连接，等待归档核对完成。</small>
  if(progress!==null)return <>
    <small role="status">正在读取助理 {account} 的通讯录{progress?' · '+progress+' 条':'…'}</small>
    <button class="link" onClick={()=>{stop();show(null)}}>取消读取</button>
  </>
  if(!confirm)return <button class="btn" disabled={disabled} onClick={()=>ask(true)}><Contacts/>同步通讯录</button>
  return <section class="book-confirm">
    <div>
      <strong>助理 {account} · <bdi>{row.phone}</bdi></strong>
      <small>{row.transport==='device'?'仅查看本次设备连接提供的可用联系人，手机可能只返回部分记录。':'读取本机 WAHA 会话可提供的联系人。'}最多核对 10,000 条，不读取头像或消息，不改写档案。</small>
    </div>
    <button class="link" onClick={()=>ask(false)}>取消</button>
    <button class="btn primary" disabled={disabled} onClick={read}>确认读取</button>
  </section>
}
