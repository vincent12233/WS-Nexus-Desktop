import { useLayoutEffect, useMemo, useRef, useState } from 'preact/hooks'
import { call, trial } from './api.js'
import { Modal } from './modules.jsx'
import { Photo } from './customers.jsx'
import './device-portraits.css'

export async function portraitThumbnail(photo) {
  const img=new Image()
  img.src=photo
  await img.decode()
  const size=Math.min(img.naturalWidth,img.naturalHeight)
  const canvas=document.createElement('canvas')
  canvas.width=canvas.height=80
  canvas.getContext('2d').drawImage(img,(img.naturalWidth-size)/2,(img.naturalHeight-size)/2,size,size,0,0,80,80)
  return canvas.toDataURL()
}

async function readPhoto(device,contact,thumbnail,signal) {
  const {account,phone:peer,id:customerId,threadId,version}=contact
  let result=await call('device.contact',{account,peer,customerId,threadId,version,
    connection:device.ticket,approval:device.approval,confirm:true,photo:true,thumbnail})
  const wahaList=thumbnail&&device.transport==='waha'
  while(result.ticket) {
    if(!signal.aborted)await new Promise(resolve=>setTimeout(resolve,wahaList?350:160))
    if(signal.aborted){
      call('device.contactCancel',{ticket:result.ticket}).catch(()=>{})
      return {}
    }
    try{result=await call('device.contactPoll',{ticket:result.ticket})}
    catch(e){
      // Local row checks happen before polling. Stop the queue if the service
      // itself fails instead of repeating the failed lookup for every row.
      if(wahaList)return {pause:e.message}
      throw e
    }
  }
  return result
}

// One thumbnail request at a time. Reuse only the small cropped image within
// this approval and connection, and remove queued work as rows scroll away.
function visiblePortraits(device,pause) {
  const cache=new Map(), jobs=new Map(), queue=new Set()
  let running=false,timer
  async function drain() {
    if(running||document.hidden)return
    running=true
    while(queue.size&&!document.hidden){
      const job=queue.values().next().value
      queue.delete(job)
      const {signal}=job.request=new AbortController()
      let src=''
      try {
        const {photo,pause:reason}=await readPhoto(device,job.contact,true,signal)
        if(reason&&!signal.aborted){pause(reason);return}
        if(photo&&!signal.aborted)src=await portraitThumbnail(photo)
      }catch{ /* Missing or unreadable device pictures keep the existing initials. */ }
      if(signal.aborted)continue
      if(cache.size>=64)cache.delete(cache.keys().next().value)
      cache.set(job.key,src)
      job.display(src)
    }
    running=false
  }
  function remove(job){
    queue.delete(job)
    job.request?.abort()
  }
  const observer=new IntersectionObserver(entries=>{
    for(const entry of entries){
      const job=jobs.get(entry.target)
      if(!job)continue
      if(!entry.isIntersecting){
        remove(job)
        job.display('')
      }else if(cache.has(job.key))job.display(cache.get(job.key))
      else queue.add(job)
    }
    clearTimeout(timer)
    if(queue.size)timer=setTimeout(drain,120)
  })
  return {
    device,
    watch(host,job){
      jobs.set(host,job)
      observer.observe(host)
      return ()=>{remove(job);jobs.delete(host);observer.unobserve(host)}
    },
    start(){
      document.addEventListener('visibilitychange',drain)
      return ()=>{
        document.removeEventListener('visibilitychange',drain)
        clearTimeout(timer)
        observer.disconnect()
        jobs.forEach(remove)
        cache.clear()
      }
    }
  }
}

function PortraitRow({contact,identity,store,notify,children}) {
  const host=useRef(),full=useRef()
  const [src,display]=useState('')
  const [original,show]=useState(null)
  useLayoutEffect(()=>store.watch(host.current,{key:identity,contact,display}),[store])
  useLayoutEffect(()=>()=>full.current?.abort(),[])
  const close=()=>{full.current?.abort();show(null)}
  async function enlarge(){
    const {signal}=full.current=new AbortController()
    if(!original)show('')
    try{
      const {photo,note}=await readPhoto(store.device,contact,false,signal)
      if(!photo)throw Error(note||'设备未提供原图。')
      if(!signal.aborted)show(photo)
    }catch(e){
      if(!signal.aborted){close();notify(e.message)}
    }
  }
  const title=contact.name+' · 助理 '+contact.account+' · 设备头像'
  return <div class="device-person" ref={host}>
    {children}
    {src&&<button class="chat-portrait" aria-label={'查看设备头像 · '+contact.name} title="查看设备头像" onClick={enlarge}>
      <img class="avatar" src={src} alt=""/>
    </button>}
    {original===''&&<Modal {...{title,close}}><p role="status">正在核对联系人并读取原图…</p></Modal>}
    {original&&<Photo {...{title,close}} src={original} onReload={enlarge}/>}
  </div>
}

export function useDevicePortraits(account,rows,notify) {
  const device=!trial&&account&&rows&&rows.find(r=>r.role==='assistant'&&r.account===account&&r.background&&r.media&&!r.portraits&&!r.knownOnly&&!r.archiveWaiting&&!r.archiveLimited&&
    (r.transport==='device'&&r.phase==='online'||r.transport==='waha'&&['syncing','waiting'].includes(r.phase)))
  const scope=device&&[account,device.ticket,device.approval,device.phone,device.peer].join('/')
  const [approval,approve]=useState('')
  const enabled=!!scope&&scope===approval
  useLayoutEffect(()=>approve(''),[scope])
  const store=useMemo(()=>enabled?visiblePortraits(device,reason=>{
    approve('')
    notify('已暂停加载 WAHA 头像。'+reason)
  }):null,[scope,enabled])
  useLayoutEffect(()=>store?.start(),[store])
  return {
    toggle:device&&<label class="device-portrait-toggle">
      <input type="checkbox" checked={enabled} onChange={e=>approve(e.currentTarget.checked?scope:'')}/>
      加载设备头像
      <small>仅本次连接中可见的会话，不保存到档案。{device.transport==='waha'&&'仅显示本机 WAHA 提供的内嵌图片。'}</small>
    </label>,
    row(contact,button){
      if(!store||contact.hasPhoto||contact.avatar||!contact.phone||contact.account!==account||
        contact.phone===device.phone||device.peer&&contact.phone!==device.peer)return button
      const identity=[scope,contact.threadId,contact.id,contact.phone,contact.version].join('/')
      return <PortraitRow key={identity} {...{identity,contact,store,notify}}>{button}</PortraitRow>
    }
  }
}
