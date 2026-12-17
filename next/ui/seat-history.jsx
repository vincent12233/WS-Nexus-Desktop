import { useEffect, useMemo, useState } from 'preact/hooks'
import { call, trial } from './api.js'
import { Modal, Pager } from './modules.jsx'
import { readChatExport } from './chat-export.js'
import './seat-history.css'

export function SeatHistory(props) {
  const [open,setOpen]=useState(false)
  return <>
    <button class="link seat-import" onClick={()=>setOpen(true)}>{props.readOnly?'导入记录':'导入群聊'}</button>
    {open&&<Import {...props} close={()=>setOpen(false)}/>}
  </>
}

function Batches({role,account,id}) {
  const [pages,turn]=useState([0])
  const [result,show]=useState(null)
  const [error,warn]=useState('')
  const before=pages.at(-1)
  useEffect(()=>{
    let live=true
    show(null);warn('')
    call('assistant.seatHistory',{role,account,id,op:'batches',before}).then(r=>{
      if(live)show(r)
    }).catch(e=>{if(live)warn(e.message)})
    return ()=>{live=false}
  },[role,account,id,before])
  return <>
    <p>这里列出本群已写入的手机补收和 TXT 导入批次。文件可按来源编号核对，跳过数包含重复和排除项。</p>
    {error?<p role="alert">{error}</p>:!result?<p>正在读取批次…</p>:!result.rows.length?<p>本群还没有导入记录。</p>:
      <div class="module-table seat-batches">
        <table><thead><tr><th>批次 / 来源</th><th>写入时间 / 状态</th><th>原文起止时间</th><th>总数</th><th>新增</th><th>跳过</th></tr></thead>
          <tbody>{result.rows.map(r=><tr key={r.id}>
            <td>#{r.id}<br/><code>{r.source}</code></td><td>{r.stamp}<br/>{r.state}</td>
            <td>{r.first}<br/>{r.last}</td><td>{r.received}</td><td>{r.added}</td><td>{r.skipped}</td>
          </tr>)}</tbody>
        </table>
      </div>}
    {(before>0||result?.more)&&<div class="form-actions">
      <button class="btn" disabled={!before} onClick={()=>turn(pages.slice(0,-1))}>较新批次</button>
      <button class="btn" disabled={!result?.more} onClick={()=>turn([...pages,result.rows.at(-1).id])}>更早批次</button>
    </div>}
  </>
}

function Import({role,account,id,name,notify,done,close,readOnly}) {
  const [history,setHistory]=useState(false)
  const [scope,filter]=useState('')
  const [chat,setChat]=useState(null)
  const [order,setOrder]=useState('')
  const [speaker,select]=useState('')
  const [plan,review]=useState(null)
  const [confirmed,confirm]=useState(false)
  const [offset,page]=useState(0)
  const [busy,lock]=useState(false)
  const [error,warn]=useState('')
  const seat=role==='vip'?'VIP':'客服'
  const self=speaker==='none'?'':chat?.speakers[Number(speaker)]
  const records=readOnly||history
  const status=i=>plan.skipped.has(i)?'排除':plan.duplicates.has(i)?'重复':'新增'
  const visible=useMemo(()=>plan?plan.data.rows.map((_,i)=>i).filter(i=>!scope||
    (scope==='已匹配'?plan.matchedSenders.has(plan.data.rows[i].sender):status(i)===scope)):[],[plan,scope])
  async function load(file) {
    if(!file)return
    setChat(null);select('');warn('');lock(true)
    try {
      const parsed=await readChatExport(file,{group:true})
      setOrder(parsed.order)
      setChat({...parsed,name:file.name})
    } catch(e){warn(e.message)} finally{lock(false)}
  }
  async function preview() {
    lock(true);warn('');page(0);filter('');confirm(false)
    try {
      const rows=chat.rows.map(row=>({sender:row.author,stamp:row[order]+row.time,body:row.body}))
      const data={account,role,id,name,order,self,source:chat.source,rows}
      const result=await call('assistant.seatHistory',{...data,op:'preview'})
      review({...result,data,duplicates:new Set(result.duplicates),skipped:new Set(result.skipped),matchedSenders:new Set(result.matchedSenders)})
    } catch(e){warn(e.message)} finally{lock(false)}
  }
  async function save() {
    lock(true);warn('')
    try {
      const result=await call('assistant.seatHistory',{...plan.data,op:'save',token:plan.token,confirm:confirmed})
      notify('群聊新增 '+result.added+' 条，重复 '+result.duplicate+' 条，排除 '+result.skipped+' 条 · 批次 #'+result.batch)
      done();close()
    } catch(e){warn(e.message);review(null)} finally{lock(false)}
  }
  return <Modal title={records?'本群导入记录':'导入群聊历史'} wide close={()=>{if(!busy)close()}}>
    <div class="seat-history">
      <div class="seat-destination"><span class="status">{seat} · {account} · #{id}</span><strong>{name}</strong>
        {!readOnly&&<button class="link" disabled={busy} onClick={()=>setHistory(!history)}>{history?'返回导入':'本群导入记录'}</button>}
      </div>
      {records?<Batches {...{role,account,id}}/>:<>
      {!plan&&<>
        <p>选择 WhatsApp 从这个群导出的 TXT。请先解压，只用已获授权的测试资料。支持至少三位发言人，最多 2 MiB、5,000 条文字。</p>
        {trial?<button class="btn" disabled={busy} onClick={()=>load(new File([
          '16/11/26, 9:10 AM - 小雨: 周末几点见？\n16/11/26, 9:15 AM - 我: 上午十点。\n16/11/26, 9:20 AM - 小林: 收到。'
        ],'群聊演练.txt'))}>载入示例群聊</button>:<input type="file" accept=".txt,text/plain" aria-label="群聊 TXT 文件" disabled={busy}
          onChange={e=>{const file=e.currentTarget.files[0];e.currentTarget.value='';load(file)}}/>}
      </>}
      {chat&&<p>{chat.name} · 来源 <code>{chat.source.slice(0,12)}</code> · {chat.rows.length} 条文字 · {chat.speakers.length} 位发言人 · 跳过系统项 {chat.system} 条、媒体 {chat.media} 条</p>}
      {chat&&!plan&&<div class="form-grid">
        <label>本人在群中的名称<select value={speaker} onChange={e=>select(e.currentTarget.value)} disabled={busy}>
          <option value="">请选择发言人</option>
          <option value="none">本人未在这段记录中发言</option>
          {chat.speakers.map((s,i)=><option key={s} value={String(i)}>{s}</option>)}
        </select></label>
        {!chat.order&&<label>原文件日期顺序<select value={order} onChange={e=>setOrder(e.currentTarget.value)} disabled={busy}>
          <option value="">请对照手机上的日期</option>
          <option value="dmy">日 / 月 / 年 · {chat.sample.dmy}</option>
          <option value="mdy">月 / 日 / 年 · {chat.sample.mdy}</option>
        </select></label>}
      </div>}
      {plan&&<>
        <div class="seat-review">
          <div role="status">新增 {plan.added} 条 · 重复 {plan.duplicates.size} 条 · 排除 {plan.skipped.size} 条</div>
          <select class="control" aria-label="筛选预览记录" value={scope} onChange={e=>{filter(e.currentTarget.value);page(0)}}>
            <option value="">全部文字</option>
            <option>新增</option><option>重复</option><option>排除</option>
            {role==='vip'&&<option>已匹配</option>}
          </select>
        </div>
        {role==='vip'&&<p>按发言人的完整号码匹配到 {plan.matched} 位已有客户。只统计能唯一确认的号码，未发言的成员不在内。</p>}
        {visible.length?<div class="module-table seat-lines" key={offset+scope}>
          <table><thead><tr><th>处理</th><th>时间</th><th>发言人</th><th>群聊原文</th></tr></thead><tbody>
            {visible.slice(offset,offset+50).map(i=>{
              const r=plan.data.rows[i]
              return <tr key={i}>
              <td>{status(i)}</td>
              <td>{r.stamp}</td><td>{r.sender}{self===r.sender?'（本人）':''}
                {plan.matchedSenders.has(r.sender)&&<small>已匹配</small>}</td>
              <td>{plan.skipped.has(i)?'已排除，不保存':r.body}</td>
            </tr>})}
          </tbody></table>
        </div>:<p>没有符合筛选条件的文字。</p>}
        <Pager total={visible.length} offset={offset} onChange={page}/>
        {scope&&<small>筛选仅用于查看，保存时仍会写入全部 {plan.added} 条新增文字。</small>}
      </>}
      <p>只保存到本群，不建档、不改 VIP 标签、不发送。按时间、发言人、原文和出现次数核对重复。保存后可在「跟进中心 → 接收批次」复查。</p>
      {plan&&!!plan.added&&<label><input type="checkbox" disabled={busy} checked={confirmed} onChange={e=>confirm(e.currentTarget.checked)}/>
        我已获授权并核对账号、群聊、发言人和日期</label>}
      {error&&<p role="alert">{error}</p>}
      <div class="form-actions">
        {plan&&<button class="btn" disabled={busy} onClick={()=>review(null)}>返回修改</button>}
        {plan?<button class="btn primary" disabled={busy||!confirmed||!plan.added} onClick={save}>保存 {plan.added} 条群消息</button>:
          <button class="btn primary" disabled={busy||!chat||!order||!speaker} onClick={preview}>预览群聊</button>}
      </div>
      </>}
    </div>
  </Modal>
}
