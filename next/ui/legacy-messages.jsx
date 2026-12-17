import { useEffect, useState } from 'preact/hooks'
import { call } from './api.js'
import { Check, Messages, Search } from './icons.js'
import { Empty, Modal, Pager } from './modules.jsx'
import { LegacyDatabase, useLegacyDatabase } from './legacy-database.jsx'
import './legacy-messages.css'

function Conversations({database,identity,preview,receipt}) {
  const [search,query]=useState('')
  const [start,page]=useState(0)
  const [result,show]=useState(null)
  const {info}=database.db
  useEffect(()=>{
    let live=true
    show(null)
    const timer=setTimeout(()=>database.read('conversations',{...identity,search,offset:start})
      .then(data=>{if(live)show(data)})
      .catch(e=>{if(live)show({error:e.message})}),search?180:0)
    return ()=>{live=false;clearTimeout(timer)}
  },[search,start,info])
  return <div class="old-conversations">
    {receipt&&<p role="status"><Check/>{receipt.phone} · 已关联 {receipt.linked} 条，待关联 {receipt.pending} 条，重复 {receipt.duplicate} 条，跳过 {receipt.skipped} 条</p>}
    <div class="toolbar">
      <strong>可核对的私聊 · {info.total}</strong>
      <label class="find"><Search/><input type="search" placeholder="原助理或对方号码" aria-label="搜索旧库会话" value={search}
        maxLength={100} onInput={e=>{query(e.currentTarget.value);page(0)}}/></label>
    </div>
    {!result?<p role="status">正在核对会话…</p>:result.error?<p role="alert">{result.error}</p>:result.total?<div>
      <div class="records"><table aria-label="旧库私聊列表">
        <thead><tr><th>原助理</th><th>对方号码</th><th>记录</th><th>操作</th></tr></thead>
        <tbody>{result.rows.map(row=>{
          const next=receipt?.id===row.id?receipt.next:0
          return <tr key={row.id}>
            <td>{row.account}</td><td>{row.phone}</td><td>{row.count} 条</td>
            <td><button class="link" onClick={()=>preview(row,next)}>{next?'预览下一批':'预览私聊'}</button></td>
          </tr>
        })}</tbody>
      </table></div>
      <Pager total={result.total} offset={start} limit={30} onChange={page}/>
    </div>:<Empty>{search?'没有匹配的会话':'未找到可核对的一对一私聊文字。'}</Empty>}
  </div>
}

function MessagesPreview({plan,account,back,review,save,choose}) {
  const [skip,exclude]=useState(plan.skip||[])
  const [approved,confirm]=useState(false)
  const [backup,keep]=useState(plan.backup??true)
  const [offset,page]=useState(0)
  const {rows,chat,start,destination,ready,duplicate,invalid}=plan
  const count=ready-skip.length
  const bytes=rows.reduce((sum,r,i)=>sum+(r.status==='可导入'&&!skip.includes(i)?r.size||0:0),0)
  const overLimit=bytes>32*1024*1024
  return <>
    <div class="toolbar">
      <button class="link" onClick={back}>返回会话</button>
      <span>原助理 {chat.account} → 本机助理 {account}</span>
      {chat.count>plan.limit&&<select aria-label="选择批次" value={start} onChange={e=>choose(chat,Number(e.currentTarget.value))}>
        {Array.from({length:Math.ceil(chat.count/plan.limit)},(_,i)=>
          <option value={i*plan.limit}>第 {i+1} 批 · {i*plan.limit+1}–{Math.min(chat.count,(i+1)*plan.limit)} 条</option>)}
      </select>}
    </div>
    <div class="old-recipient">
      <Messages/>
      <div><strong>{destination.id?'归入 '+destination.name:'保留在待关联，不新建客户'} · {chat.phone}</strong>
        <small>原库第 {start+1}–{start+rows.length} 条，共 {chat.count} 条</small>
        {chat.count>plan.limit&&<small>同一秒的消息按保存顺序排列，请从第一批依次导入。</small>}</div>
      <small>重复 {duplicate}　异常 {invalid}　手动跳过 {skip.length}</small>
    </div>
    <div class="old-lines" key={offset}>
      {rows.slice(offset,offset+30).map((row,i)=>{
        const index=offset+i
        const valid=row.status==='可导入'
        return <article key={index} data-out={row.direction==='回复'} data-disabled={!valid||skip.includes(index)}>
          <div><b>{row.direction||'待核对'}</b> <time>{row.stamp}</time>
            {valid?<label><input type="checkbox" checked={!skip.includes(index)}
              onChange={e=>{exclude(e.currentTarget.checked?skip.filter(n=>n!==index):[...skip,index]);confirm(false)}}/>导入</label>:
              <strong data-status={row.status}>{row.status}</strong>}</div>
          {row.filename&&<small>附件 · {row.filename} · {Math.ceil(row.size/1024)} KiB</small>}
          {row.body&&<p>{row.body}</p>}
          {row.reason&&<small>{row.reason}</small>}
        </article>
      })}
    </div>
    <Pager offset={offset} total={rows.length} limit={30} onChange={page}/>
    {overLimit&&<p role="alert">本批附件超过 32 MiB，请取消部分勾选，分次导入。</p>}
    <div class="old-approval">
      <label><input type="checkbox" checked={backup} onChange={e=>keep(e.currentTarget.checked)}/>写入前备份工作区</label>
      <label><input type="checkbox" checked={approved} disabled={!count} onChange={e=>confirm(e.currentTarget.checked)}/>我已核对原助理、对方号码和消息方向</label>
    </div>
    <div class="form-actions">
      <button class="btn" onClick={()=>review(skip,backup)}>重新核对</button>
      <button class="btn primary" disabled={!count||!approved||overLimit} onClick={()=>{confirm(false);save(skip,backup)}}>确认导入 {count} 条</button>
    </div>
  </>
}

export function LegacyMessages({auth,close,refresh,notify}) {
  const [plan,setPlan]=useState(null)
  const [busy,working]=useState(false)
  const [error,fail]=useState('')
  const [progress,setProgress]=useState('')
  const [receipt,report]=useState(null)
  const identity={account:auth.account,generation:auth.generation}
  function clearError(){fail('')}
  async function run(fn) {
    if(busy)return
    working(true);clearError()
    try {await fn()} catch(e){fail(e.message)}
    finally {working(false);setProgress('')}
  }
  const database=useLegacyDatabase({domain:'chats',run,clearError,setProgress,inspectArgs:identity,allowMedia:auth.media})
  const info=database.db.info
  useEffect(()=>{report(null)},[info])
  function preview(chat,start=0,skip=[],backup=true){
    run(async()=>{
      const data=await database.read('chatPreview',{...identity,chatId:chat.id,offset:start})
      setPlan({...data,chat,start,backup,limit:info.pageSize,skip:skip.filter(i=>data.rows[i]?.status==='可导入')})
    })
  }
  function save(skip,backup) {
    run(async()=>{
      if(backup){setProgress('正在备份工作区');await call('maintenance.backup')}
      setProgress('正在保存本批归档')
      const result=await database.read('chatApply',{ticket:plan.ticket,privateConfirmed:true,skip})
      const next=plan.start+plan.rows.length
      report({...result,id:plan.chat.id,phone:plan.chat.phone,next:next<plan.chat.count?next:0})
      setPlan(null)
      await refresh().catch(e=>notify(e.message))
    })
  }
  return <Modal wide title="迁移旧库私聊" close={()=>{if(!busy)close()}}>
    <div class="legacy-messages" inert={busy}>
      <div hidden={!!plan}>
        <p>本机助理 <strong>{auth.account}</strong> · 请只选择这位助理的一对一私聊。每批最多 200 条，未匹配到客户的记录留在待关联。</p>
        <LegacyDatabase state={database}>
          {info&&<Conversations {...{identity,database,preview,receipt}}/>}
        </LegacyDatabase>
      </div>
      {plan&&<MessagesPreview key={plan.ticket} {...{plan,save}} choose={preview} account={auth.account}
        back={()=>{clearError();setPlan(null)}} review={(skip,backup)=>preview(plan.chat,plan.start,skip,backup)}/>}
    </div>
    {progress&&<p role="status">{progress} {progress.startsWith('正在本机读取')&&<button class="link" onClick={database.release}>停止读取</button>}</p>}
    {error&&<p class="attention" role="alert">{error}</p>}
  </Modal>
}
