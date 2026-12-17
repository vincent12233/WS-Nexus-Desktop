import { useEffect, useLayoutEffect, useRef, useState } from 'preact/hooks'
import { X, Search, ChevronRight } from './icons.js'
import { call } from './api.js'

export const fileData=file=>new Promise((resolve,reject)=>{
  const reader=new FileReader()
  reader.onload=()=>resolve(reader.result)
  reader.onerror=()=>reject(Error('文件读取失败。'))
  reader.readAsDataURL(file)
})

export function Page({title, icon:Icon, subtitle, actions, class:extra='', children}) {
  return <section class={'module '+extra}>
    <header class="page-heading">
      <h1>{Icon && <Icon/>}{title}</h1>
      {subtitle && <span class="module-subtitle">{subtitle}</span>}
      {actions && <div class="module-actions">{actions}</div>}
    </header>
    {children}
  </section>
}

// Arrow keys move focus without opening a page or discarding work in progress.
export function moveFocus(e,selector,vertical=false){
  if(e.isComposing||e.ctrlKey||e.metaKey||e.altKey||e.shiftKey)return
  const keys=vertical?['ArrowUp','ArrowDown']:['ArrowLeft','ArrowRight']
  const step=keys.indexOf(e.key)
  if(step<0&&e.key!=='Home'&&e.key!=='End')return
  const buttons=Array.from(e.currentTarget.querySelectorAll(selector))
  const i=buttons.indexOf(e.target)
  if(i<0)return
  e.preventDefault()
  const next=e.key==='Home'?0:e.key==='End'?-1:(i+(step?1:-1))%buttons.length
  buttons.at(next).focus()
}

export function Tabs({items,value,onChange}) {
  return <div class="subnav module-tabs" onKeyDown={e=>moveFocus(e,'button')}>{items.map(item=>{
    const [key,title,count] = Array.isArray(item) ? item : [item,item]
    return <button type="button" key={key} aria-pressed={key===value} onClick={()=>onChange(key)}>{title}{count!=null && <span>{count}</span>}</button>
  })}</div>
}

export function Modal({title,close,wide,children}) {
  const ref = useRef(null)
  useLayoutEffect(()=>{
    const dialog = ref.current
    dialog.showModal()
    return ()=>dialog.close()
  },[])
  return <dialog class={wide?'modal-wide':''} ref={ref} aria-label={typeof title==='string'?title:undefined}
    onCancel={e=>{e.preventDefault();close()}} onClick={e=>{if(e.target===ref.current) close()}}>
    <section class="modal">
      <header><h2>{title}</h2><button type="button" class="icon" onClick={close} aria-label="关闭"><X/></button></header>
      {children}
    </section>
  </dialog>
}

export function CustomerPicker({value,onChange,placeholder='选择客户',disabled=false}) {
  const [query,setQuery] = useState('')
  const [open,setOpen] = useState(false)
  const [list,setList] = useState([])
  const [current,setCurrent] = useState(null)
  const [error,setError] = useState('')
  useEffect(()=>{
    if (!value || current?.id===value) return
    let live = true
    call('desk.people',{id:Number(value)}).then(rows=>{ if(live) setCurrent(rows[0]) })
      .catch(e=>{if(live) setError(e.message)})
    return ()=>{live=false}
  },[value])
  useEffect(()=>{
    if(!open) return
    let live=true
    const timer = setTimeout(()=>{
      call('desk.people',{query}).then(rows=>{if(live) {setList(rows);setError('')}})
        .catch(e=>{if(live) setError(e.message)})
    },query ? 120 : 0)
    return ()=>{live=false;clearTimeout(timer)}
  },[query,open])
  const pick = row => {
    setOpen(false); setQuery(''); setList([]); setCurrent(row)
    onChange(row?.id || 0,row)
  }
  return <div class="customer-picker" onFocusOut={e=>{
      if (!e.currentTarget.contains(e.relatedTarget)) setOpen(false)
    }} onKeyDown={e=>{if(e.key==='Escape' && open){e.preventDefault();e.stopPropagation();setOpen(false)}}}>
    <div class="find">
      <Search/><input aria-label={placeholder} disabled={disabled} value={open?query:value&&current?current.name+' '+current.phone:''}
        placeholder={placeholder} maxLength={120} autoComplete="off" onFocus={()=>setOpen(true)}
        onInput={e=>{setOpen(true);setQuery(e.currentTarget.value)}}/>
      {!!value && !disabled && <button type="button" aria-label="清除客户" onClick={()=>pick(null)}><X/></button>}
    </div>
    {error && <small role="alert">{error}</small>}
    {open && <div class="picker-results">
      {list.map(c=><button class="row" type="button" key={c.id} onMouseDown={e=>e.preventDefault()} onClick={()=>pick(c)}>{c.name}<small>{c.phone}</small></button>)}
      {!list.length && <p>没有匹配的客户</p>}
    </div>}
  </div>
}

export function Pager({offset,total,limit=50,onChange}) {
  if (total<=limit && !offset) return null
  return <footer class="pagination module-pager">
    <span>{total===0 ? 0 : offset+1} – {Math.min(total,offset+limit)} / {total}</span>
    <button type="button" class="btn" disabled={!offset} onClick={()=>onChange(Math.max(0,offset-limit))}>上一页</button>
    <button type="button" class="btn" disabled={offset+limit>=total} onClick={()=>onChange(offset+limit)}>下一页<ChevronRight/></button>
  </footer>
}

export function Empty({children}) { return <div class="empty">{children || '暂无记录'}</div> }

export function downloadFile(name, content, mime) {
  const a = document.createElement('a')
  a.href = URL.createObjectURL(content instanceof Blob?content:new Blob([content],{type:mime}))
  a.download = name
  a.click()
  setTimeout(()=>URL.revokeObjectURL(a.href),30000)
}

// data_version sees writes from peers. total_changes sees edits and background work on this connection.
export async function collectPages(read,expected) {
  const version=()=>call('desk.version',{export:true})
  const changed=()=>Error('读取期间资料已变化，请刷新后重试。')
  const start=await version(),day=new Date().toDateString()
  const rows=[]
  do {
    const page=await read(rows.length)
    expected??=page.total
    if(page.total!==expected||(!page.rows.length&&expected))throw changed()
    rows.push(...page.rows)
  } while(rows.length<expected)
  if(rows.length!==expected)throw changed()
  const end=await version()
  if(start.version!==end.version||start.changes!==end.changes||day!==new Date().toDateString())throw changed()
  return rows
}

export function csvText(rows) {
  const cell = value=>{
    const raw=String(value??'').replace(/[\r\n\t]/g,' ')
    const safe = /^[=+@'-]/.test(raw.trimStart()) ? "'"+raw : raw
    return '"'+safe.replaceAll('"','""')+'"'
  }
  return rows.map(r=>r.map(cell).join(',')).join('\r\n')
}

export function exportCsv(name,headers,rows) {
  downloadFile(name+'.csv','\uFEFF'+csvText([headers,...rows]),'text/csv;charset=utf-8')
}

export function downloadWorkbook(name, data) {
  const raw=atob(data)
  const bytes=new Uint8Array(raw.length)
  for(let i=0;i<raw.length;i++) bytes[i]=raw.charCodeAt(i)
  downloadFile(name+'.xlsx', bytes, 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet')
}

export async function exportWorkbook(name,headers,rows) {
  const {data}=await call('workbook.export',{headers,rows})
  downloadWorkbook(name,data)
}
