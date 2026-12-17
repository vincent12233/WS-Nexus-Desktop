import { useState } from 'preact/hooks'
import { call } from './api.js'
import { Modal, Pager } from './modules.jsx'
import { History, Review, Undo } from './icons.js'
import './fill-review.css'

const titles={preview:'批量补空',history:'补档批次',applied:'补档完成',undo:'撤销整批补档',undone:'已撤销补档'}
const fill=args=>call('assistant.fill',args)

function Candidate({item,field,checked,toggle,busy}) {
  const {id,name,account,phone,current,suggestion,question,asked,answer,time,reason,blocked}=item
  return <article class="fill-candidate">
    <input type="checkbox" id={'fill-'+id} aria-label={name+' · '+field+' · 助理 '+account} checked={checked}
      disabled={busy||!!blocked} onChange={toggle}/>
    <div>
      <label class="fill-line" for={'fill-'+id}>
        <strong>{name}</strong><span class="status" data-account={account}>助理 {account}</span>
        <span>{phone}</span><b>{field} · {current||'空白'} → {suggestion||'待判断'}</b>
      </label>
      <div class="fill-evidence">
        {question&&<div><span>提问 · {asked}</span>{question}</div>}
        <div><span>原答 · {time}</span>{answer}</div>
      </div>
      <small>{blocked&&<strong class="attention">跳过 · {blocked}　</strong>}{reason}</small>
    </div>
  </article>
}

function Preview({rows,names,busy,close,confirm}) {
  const [picked,setPicked]=useState([])
  const ready=rows.filter(x=>!x.blocked)
  const selected=ready.filter(x=>picked.includes(x.id))
  const all=selected.length===ready.length
  return <>
    <div class="fill-line">
      本页 {rows.length} 项 · 可补 {ready.length} 项 · 跳过 {rows.length-ready.length} 项
      {!!ready.length&&<button class="link" disabled={busy} onClick={()=>setPicked(all?[]:ready.map(x=>x.id))}>
        {all?'取消全选':'全选可补项'}</button>}
    </div>
    <div class="fill-list">
      {rows.map(x=><Candidate key={x.id} item={x} field={names[x.field]||'需人工判断'} busy={busy}
        checked={picked.includes(x.id)} toggle={()=>setPicked(ids=>ids.includes(x.id)?ids.filter(id=>id!==x.id):[...ids,x.id])}/>)}
    </div>
    <div class="form-actions">
      <small role="status">{selected.length?'已选 '+new Set(selected.map(x=>x.customerId)).size+' 位客户 · 仅填空白，其他线索保留待核对':'仅填写勾选项，跳过的线索仍可单独核对'}</small>
      <button class="btn" disabled={busy} onClick={close}>取消</button>
      <button class="btn primary" disabled={busy||!selected.length} onClick={()=>confirm(selected)}>确认补入 {selected.length} 项</button>
    </div>
  </>
}

export function FillReview({rows,done,names,busy,refresh,notify}) {
  const [view,setView]=useState(null)
  const [working,setWorking]=useState(false)
  const [error,setError]=useState('')
  const kind=view?.kind
  const disabled=busy||working||(!done&&!rows?.length)
  const close=()=>{if(!working)setView(null)}

  async function open(offset=0) {
    if(working)return
    const op=done?'history':'preview'
    setWorking(true);setError('');setView({kind:op,loading:true})
    try {
      const data=await fill(done?{op,offset}:{op,ids:rows.map(x=>x.id)})
      if(!done)data.rows.sort((a,b)=>Number(!!a.blocked)-Number(!!b.blocked))
      setView({kind:op,offset,...data})
    } catch(e){
      setError(e.message)
      await refresh().catch(err=>notify(err.message))
    } finally {setWorking(false)}
  }

  async function confirm(items) {
    setWorking(true)
    try {
      const undo=kind==='undo'
      const result=await fill(undo?{op:'undo',batch:view.batch,confirm:true}:
        {op:'apply',rows:items.map(({id,token})=>({id,token})),confirm:true})
      setView({...result,kind:undo?'undone':'applied',items})
    } catch(e){setError(e.message)}
    try {await refresh()} catch(e){notify(e.message)} finally {setWorking(false)}
  }

  function undoButton(batch) {
    return <button class="link" disabled={working} onClick={()=>setView({...batch,kind:'undo',back:view})}><Undo/>整批撤销</button>
  }

  function content() {
    if(error)return <>
      <p role="alert">{error}</p>
      <div class="form-actions"><button class="btn" disabled={working} onClick={close}>返回列表</button>
        {(done||kind==='preview')&&<button class="btn primary" disabled={disabled} onClick={()=>open(view.back?.offset)}>
          {done?'刷新批次':'重新核对'}</button>}
      </div>
    </>
    if(view.loading)return <p role="status">{done?'正在读取补档记录…':'正在核对本页的原文和档案…'}</p>
    if(kind==='preview')return <Preview rows={view.rows} names={names} busy={working} close={close} confirm={confirm}/>
    if(kind==='history')return <>
      <p>{view.rows.length?'全部助理的补档记录，撤销前可核对客户和资料项。':'暂无补档批次。'}</p>
      {!!view.rows.length&&<div class="fill-list" key={view.offset}>{view.rows.map(x=>
        <div key={x.batch} class="fill-line fill-batch">
          <b>#{x.batch}</b><span>{x.stamp}</span>{x.customers} 位客户 · {x.count} 项
          {x.undone?<span class="status">已撤销</span>:undoButton(x)}
        </div>)}</div>}
      <Pager total={view.total} offset={view.offset} limit={20} onChange={open}/>
    </>
    return <>
      <p role="status">批次 #{view.batch} · {view.customers} 位客户 · {kind==='applied'?'已补入':kind==='undo'?'将撤销':'已撤销'} {view.count} 项</p>
      {kind!=='undone'&&<div class="fill-list">{view.items.map(x=>
        <div class="fill-line fill-batch" key={x.id}><span class="status" data-account={x.account}>助理 {x.account}</span>
          {x.name} #{x.customerId??x.customer}<b>{names[x.field]}{kind==='applied'&&' · '+x.suggestion}</b></div>)}</div>}
      {kind==='undo'&&<p>将清空以上补入的资料并恢复待核对线索。若档案已有后续修改，整批撤销会停止。</p>}
      <div class="form-actions">
        {kind==='applied'&&undoButton(view)}
        {kind==='undo'?<>
          <button class="btn" disabled={working} onClick={()=>setView(view.back)}>取消</button>
          <button class="btn primary" disabled={working} onClick={()=>confirm()}>确认撤销 {view.count} 项</button>
        </>:<button class="btn" disabled={working} onClick={close}>完成</button>}
      </div>
    </>
  }

  return <>
    <button class="btn" onClick={()=>open()} disabled={disabled}>
      {done?<History/>:<Review/>}{done?'补档批次':'批量补空'}
    </button>
    {view&&<Modal title={titles[kind]} wide close={close}><div class="as-form">{content()}</div></Modal>}
  </>
}
