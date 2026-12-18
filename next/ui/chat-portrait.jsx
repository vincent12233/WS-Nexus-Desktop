import {useEffect,useRef,useState} from 'preact/hooks'
import {call} from './api.js'
import {Avatar} from './overview.jsx'
import {portraitThumbnail} from './device-portraits.jsx'

export async function portraitOf({id:customerId,threadId,account,version,unlinked,phone,portraitId}) {
  const {photo}=unlinked
    ? await call('workspace.waitingPortrait',{account,phone,portraitId})
    : await call('workspace.portrait',{threadId,customerId,account,version})
  return /^data:image\/(png|jpeg|webp|gif);base64,/.test(photo)?photo:''
}

export const portraitKey=c=>c.unlinked?[c.account,c.phone,c.portraitId].join('/'):[c.account,c.threadId,c.id,c.version].join('/')
export const waitingInitials=phone=><span class="avatar initials" aria-hidden="true">{phone.slice(-2)}</span>

// Cache only a small thumbnail for the lifetime of this exact row and profile version.
export function RowPortrait({contact}) {
  const host=useRef()
  const [url,setUrl]=useState('')
  useEffect(()=>{
    let live=true
    const watcher=new IntersectionObserver(async entries=>{
      if(!entries.some(e=>e.isIntersecting))return
      watcher.disconnect()
      try{
        const photo=await portraitOf(contact)
        if(!live||!photo)return
        const thumb=await portraitThumbnail(photo)
        if(live)setUrl(thumb)
      }catch{ /* A changed profile or unreadable photo keeps the initials. */ }
    })
    watcher.observe(host.current)
    return ()=>{live=false;watcher.disconnect()}
  },[])
  return <div class="chat-thumbnail" ref={host}>{contact.unlinked&&!url?waitingInitials(contact.phone):<Avatar contact={{...contact,avatar:url}}/>}</div>
}
