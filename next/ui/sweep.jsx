import { useEffect, useState } from 'preact/hooks'
import { call } from './api.js'
import { Modal } from './modules.jsx'
import { Radio } from './icons.js'
import { AutoFill } from './auto-fill.jsx'

const phases={running:'检查中',watching:'等待新来信',paused:'已暂停',failed:'检查中断'}
const sweep=args=>call('assistant.sweep',args)

export function Sweep({accounts,account,authorize,review,refresh}) {
  const [selected,select]=useState(null)
  const [history,includeHistory]=useState(false)
  const [rows,update]=useState(null)
  const [busy,setBusy]=useState(false)
  const [error,setError]=useState('')
  const open=selected!==null
  const source=accounts.find(x=>x.account===selected)
  const allowed=source?.archive&&source.state==='允许本机接收'
  const job=rows?.find(x=>x.account===selected)
  const paused=job?.phase==='paused'||job?.phase==='failed'
  const failed=rows?.some(x=>x.phase==='failed')
  useEffect(()=>{
    if(busy)return
    let live=true,timer
    async function read(){
      try{
        const result=await sweep({op:'status'})
        if(!live)return
        update(result.rows)
        if(open&&result.rows.length)timer=setTimeout(read,1200)
      }catch(e){if(live)setError(e.message)}
    }
    read()
    return ()=>{live=false;clearTimeout(timer)}
  },[open,busy,accounts])
  function choose(code){
    select(code);includeHistory(false);setError('')
  }
  async function act(op){
    setBusy(true);setError('')
    try{
      const args=op==='start'?{generation:source.generation,history,confirm:true}:{id:job.id}
      const result=await sweep({op,account:selected,...args})
      update(result.rows)
      if(op==='stop')includeHistory(false)
    }catch(e){setError(e.message)}finally{setBusy(false)}
  }
  return <>
    <button class="btn" onClick={()=>choose(account||rows?.[0]?.account||accounts[0]?.account||'')}>
      <Radio/>持续检查{rows?.length>0&&<span class="status">{failed?'中断':rows.every(x=>x.phase==='paused')?'暂停':rows.length}</span>}
    </button>
    <AutoFill {...{accounts,account,authorize,review,refresh}}/>
    {open&&<Modal title="持续检查" close={()=>{if(!busy)choose(null)}}>
      <div class="as-form">
        <label class="field">检查助理<select aria-label="检查助理" value={selected} disabled={busy} onChange={e=>choose(e.currentTarget.value)}>
          {accounts.map(a=>{
            const current=rows?.find(x=>x.account===a.account)
            return <option key={a.account} value={a.account}>助理 {a.account}{current?' · '+phases[current.phase]:''}</option>
          })}
        </select></label>
        <p>只在本机检查该助理已关联客户的私聊。发现有原文依据的资料后，放入待核对。不会调用模型或直接改档。</p>
        {job?<div class="as-history sweep-status">
          <div class="as-file-head"><strong>{phases[job.phase]}</strong>
            <button class="link" disabled={busy} onClick={()=>{choose(null);review({account:selected,threadId:0});refresh()}}>查看待核对</button>
          </div>
          <p aria-live="polite">已检查 <b>{job.scanned}</b> 条来信，新增 <b>{job.added}</b> 项待核对</p>
          <small>{job.history?'含启动前的历史私聊':'仅启动后新增的私聊'} · 数量按本次任务累计</small>
          {job.phase==='failed'&&<p role="alert">本批未完成。重试将从上一次完成的位置继续。</p>}
        </div>:allowed?<label><input type="checkbox" checked={history} disabled={busy} onChange={e=>includeHistory(e.currentTarget.checked)}/>同时检查已有私聊
          <small>默认只检查启动后新增的来信。补录了早期问答时可勾选，重复线索会跳过。</small></label>:
          <p>请先在账号管理开启普通助理的接收范围，并在助理授权中允许导入一对一聊天记录。</p>}
        <small>关闭此窗口后检查仍会继续。锁定、退出或更改接收授权会停止检查，已生成的线索会保留。</small>
        {error&&<p role="alert">{error}</p>}
        <div class="form-actions">
          {job?<>
            <button class="btn" disabled={busy} onClick={()=>act('stop')}>停止检查</button>
            <button class="btn primary" disabled={busy} onClick={()=>act(paused?'resume':'pause')}>
              {job.phase==='failed'?'重试':paused?'继续检查':'暂停'}</button>
          </>:allowed?<button class="btn primary" disabled={busy||!rows} onClick={()=>act('start')}>开始检查</button>:
            <button class="btn" onClick={()=>{choose(null);authorize(selected)}}>助理授权</button>}
        </div>
      </div>
    </Modal>}
  </>
}
