import {useEffect,useRef,useState} from 'preact/hooks'
import {call} from './api.js'
import {ArrowDown,ArrowUp,Ellipsis,Pin,Plus,Search,Settings} from './icons.js'
import {Modal} from './modules.jsx'
import {portrait} from './desk.jsx'

export const title=r=>r.alias||r.nickname||'助理 '+r.code
export const binding=r=>({account:r.code,generation:r.generation})
const pageLabel={idle:'未打开',loading:'启动中',slow:'加载较慢',waiting:'等待网络',reconnecting:'重连中',failed:'连接失败'}
const presence={signed:'已登录',pair:'待扫码',offline:'网络离线',unknown:'待确认'}

// Codes often share a prefix. Keep the distinguishing suffix visible even
// when the name column is truncated. Never use a customer photo for an account.
function AccountAvatar({row}){
  if(row.photo)return <span class="wa-avatar" aria-hidden="true"><img src={row.photo} alt=""/></span>
  const label=row.alias||row.nickname||row.code
  const suffix=(row.phoneTail||label.match(/[0-9]+$/)?.[0]||'').slice(-2)
  const chars=Array.from(label)
  const mark=suffix||(row.alias||row.nickname?chars.slice(0,2):chars.slice(-2)).join('')
  let hue=0
  for(const ch of row.code)hue=(hue*31+ch.codePointAt(0))%360
  return <span class="wa-avatar" style={{'--wa-hue':(hue*137)%360}} aria-hidden="true">{mark}</span>
}

export function AccountList({rows,row,webSessions,choose,unread,manage,add,edit,move,issues,replies}){
  const [filter,search]=useState('')
  const drag=useRef()
  const items=useRef()
  const key=filter.trim().toLowerCase()
  const visible=rows.filter(r=>!key||[r.code,title(r),r.phoneTail].some(v=>v?.toLowerCase().includes(key)))
  const next=[...rows.slice(rows.indexOf(row)+1),...rows.slice(0,rows.indexOf(row))].find(r=>unread.get(r.code))
  useEffect(()=>{items.current.querySelector('[aria-pressed=true]')?.scrollIntoView({block:'nearest'})},[row?.code,filter])
  return <aside class="wa-accounts" aria-label="WhatsApp 账号">
    <header><strong>账号 · {rows.length}</strong><button class="icon" onClick={manage} aria-label="账号管理" title="账号管理"><Settings/></button></header>
    <button class="btn primary" onClick={()=>{search('');add()}}><Plus/>添加账号</button>
    {replies.button}
    {(rows.length>6||filter)&&<label class="wa-find"><Search/><input aria-label="搜索助理账号" type="search" placeholder="名称或尾号" value={filter} onInput={e=>search(e.currentTarget.value)}
      onKeyDown={e=>{
        if(e.isComposing)return
        if(e.key==='Escape'||e.key==='Enter'&&visible.length===1){
          e.preventDefault();e.stopPropagation();search('')
          if(e.key==='Enter')choose(visible[0])
        }
      }}/></label>}
    <div class="wa-items" ref={items} data-dense={rows.length>6}>
      {visible.map(r=>{
        const page=webSessions.get(r)
        const status=page?.state==='ready'?presence[page.presence]||'确认中':pageLabel[page?.state||'idle']
        const count=unread.get(r.code)
        const issue=issues.get(r.code)
        const waiting=replies.counts.get(r.code)
        return <div key={r.code} class="wa-card" draggable onDragStart={e=>{
          drag.current=r.code;e.dataTransfer.setData('text/plain',r.code);e.dataTransfer.effectAllowed='move'
        }} onDragEnd={()=>drag.current=null} onDragOver={e=>{if(drag.current)e.preventDefault()}}
          onDrop={e=>{e.preventDefault();if(drag.current)move(drag.current,r.code);drag.current=null}}
          onContextMenu={e=>{e.preventDefault();edit(r)}}>
          <button class="wa-account" aria-label={'切换到助理 '+r.code} aria-pressed={r===row}
            title={title(r)+' · '+r.code+' · '+status+(issue?' · '+issue:'')} onClick={()=>{search('');choose(r)}}>
            <AccountAvatar row={r}/>
            <span class="wa-who"><strong>{r.pinned&&<Pin/>}{title(r)}</strong>
              <small><span class={status==='已登录'?'wa-online':''}>{status}</span>{r.phoneTail?' · '+r.phoneTail:r.alias||r.nickname?' · '+r.code:''}</small>
              {issue?<small class="wa-issue">{issue}</small>:waiting&&<small class="wa-reply-count">待回复 {waiting.count}</small>}
            </span>
            {!!count&&<span class="wa-unread" title={(page?.unread!=null?'WhatsApp 未读 ':'已采集的未读会话 ')+count}>{count>99?'99+':count}</span>}
          </button>
          <button class="icon wa-more" aria-label={'账号设置 '+r.code} onClick={()=>edit(r)}><Ellipsis/></button>
        </div>
      })}
      {!visible.length&&<p>没有找到该账号</p>}
    </div>
    {next&&<button class="btn" onClick={()=>{search('');choose(next)}}>下一个未读账号</button>}
  </aside>
}

export function AddAccount({close,created}){
  const [name,setName]=useState('')
  const [error,warn]=useState('')
  const [busy,wait]=useState(false)
  async function submit(e){
    e.preventDefault()
    if(busy)return
    wait(true)
    const code='WA'+crypto.randomUUID().slice(0,8).toUpperCase()
    try{
      await call('maintenance.account',{operation:'bind',role:'assistant',scope:'all',transport:'device',
        code,binding:'WhatsApp '+code,nickname:name.trim(),revision:0})
    }catch(e){warn(e.message);wait(false);return}
    created(code)
  }
  return <Modal title="添加 WhatsApp 账号" close={()=>!busy&&close()}>
    <form class="mt-stack" onSubmit={submit}>
      <label class="field">账号名称<input class="control" autoFocus required maxLength={40} value={name} placeholder="例如 售前一组" onInput={e=>setName(e.currentTarget.value)}/></label>
      <p>将添加一个独立的助理账号。请用手机「已关联设备」扫码登录。后台采集需另行授权。</p>
      {error&&<p role="alert">{error}</p>}
      <div class="form-actions"><button class="btn primary" disabled={busy||!name.trim()}>去扫码</button></div>
    </form>
  </Modal>
}

export function AccountOptions({row,rows,close,save,move,session,reload,stop,forget,remove}){
  const [alias,rename]=useState(row.alias)
  const [photo,setPhoto]=useState(row.photo)
  const [error,warn]=useState('')
  const [busy,wait]=useState(false)
  const index=rows.indexOf(row)
  async function upload(e){
    const file=e.currentTarget.files[0]
    if(!file)return
    wait(true);warn('')
    try{setPhoto(await portrait(file))}catch(e){warn(e.message)}finally{wait(false)}
  }
  return <Modal title={'账号设置 · '+row.code} close={close}>
    <div class="mt-stack">
      <label class="field">工作台备注<input class="control" maxLength={40} value={alias} placeholder={row.nickname||row.code} onInput={e=>rename(e.currentTarget.value)}/></label>
      <label class="field">账号头像<input type="file" accept="image/jpeg,image/png,image/webp" disabled={busy} onChange={upload}/></label>
      {photo&&<div class="mt-actions"><img class="wa-avatar" src={photo} alt="账号头像"/><button class="link" onClick={()=>setPhoto('')}>移除头像</button></div>}
      {error&&<p role="alert">{error}</p>}
      <div class="mt-actions">
        <button class="btn" onClick={()=>save({pinned:!row.pinned})}><Pin/>{row.pinned?'取消置顶':'置顶'}</button>
        {[-1,1].map(delta=><button class="btn" disabled={rows[index+delta]?.pinned!==row.pinned} onClick={()=>move(row.code,rows[index+delta].code)}>
          {delta<0?<><ArrowUp/>上移</>:<><ArrowDown/>下移</>}</button>)}
      </div>
      <p class="mt-hint">关闭网页仅对本次解锁生效。网页登录保存在这台电脑的 Windows 用户目录。清除网页登录不会停止独立授权的采集。</p>
      <div class="mt-actions">
        {session&&<button class="link" onClick={reload}>重新加载</button>}
        {session&&<button class="link" onClick={stop}>关闭当前网页</button>}
        <button class="link" onClick={forget}>清除网页登录</button>
        <button class="link" onClick={remove}>删除账号</button>
      </div>
      <div class="form-actions"><button class="btn primary" disabled={busy} onClick={()=>save({alias:alias.trim(),photo})}>保存显示设置</button></div>
    </div>
  </Modal>
}
