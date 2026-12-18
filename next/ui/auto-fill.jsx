import { useEffect, useState } from 'preact/hooks'
import { call } from './api.js'
import { Modal } from './modules.jsx'
import { Languages } from './icons.js'
import { AiProvider, AiSecret, validEndpoint } from './ai-provider.jsx'

const run=(op,args)=>call('model.auto',{op,...args})
const phases={scanning:'正在筛选问答',sending:'正在核对原文',watching:'等待新来信',limit:'已达调用上限',finished:'已完成',failed:'已中断',paused:'已暂停'}
const active=job=>['scanning','sending','watching'].includes(job?.phase)
const allowed=a=>a?.archive&&a.model&&a.state==='允许本机接收'
const ranges={history:'已有私聊',watch:'预览后新增的来信',both:'已有私聊和新来信'}
const rangeOf=task=>task?.watch?task.history?'both':'watch':'history'

function Setup({accounts,initial,previous,authorize,busy,act}){
  const [account,choose]=useState(previous?.account||initial||accounts.find(allowed)?.account||accounts[0]?.account||'')
  const [endpoint,change]=useState({provider:previous?.provider||'TeamoRouter',port:previous?.port||0,model:previous?.model||''})
  const local=endpoint.provider==='local'
  const [range,scope]=useState(rangeOf(previous))
  const [limit,cap]=useState(String(previous?.limit||5))
  const [fill,write]=useState(!!previous?.fill)
  const source=accounts.find(a=>a.account===account)
  const valid=validEndpoint(endpoint)&&Number.isInteger(+limit)&&+limit>=1&&+limit<=100
  return <>
    <label class="field">补档助理<select value={account} disabled={busy} onChange={e=>choose(e.currentTarget.value)}>
      {accounts.map(a=><option key={a.account} value={a.account}>助理 {a.account}{allowed(a)?'':' · 需授权'}</option>)}
    </select></label>
    {!allowed(source)?<>
      <p>请先在账号管理允许本机接收，再到助理授权开启私聊归档和模型分析。</p>
      <div class="form-actions"><button class="btn" disabled={!source} onClick={()=>authorize(account)}>去助理授权</button></div>
    </>:<>
      <label class="field">私聊范围<select value={range} disabled={busy} onChange={e=>scope(e.currentTarget.value)}>
        {Object.entries(ranges).map(([id,label])=><option key={id} value={id}>{label}</option>)}
      </select>
        <small>仅处理已关联客户的私聊，提问和回答都须在所选范围内。{range!=='history'&&'等候新来信期间需要保持解锁。'}</small>
      </label>
      <AiProvider value={endpoint} onChange={change} busy={busy}>
        <label class="field">调用上限（次）<input type="number" min="1" max="100" value={limit} disabled={busy}
          onInput={e=>cap(e.currentTarget.value)}/></label>
      </AiProvider>
      <label class="field">处理方式<select value={fill?'fill':'review'} disabled={busy} onChange={e=>write(e.currentTarget.value==='fill')}>
        <option value="review">仅生成建议，交给我核对</option>
        <option value="fill">自动填入空白资料</option>
      </select>
        <small>核对职业、城市、年龄、是否股民和投资年限。跳过敏感信息、已有值、锁定资料和有冲突的答案。</small>
      </label>
      <div class="auto-summary">
        <strong>{local?'仅调用本机服务，请先确认服务可信':'预览不收费，授权启动后按服务商计费'}</strong>
        <small>可设置 1 至 100 次。每次最多提交同一会话的 12 组问答。</small>
      </div>
      <div class="form-actions"><button class="btn primary" disabled={busy||!valid} onClick={()=>act('preview',{
        account,generation:source.generation,model:endpoint.model.trim(),limit:+limit,history:range!=='watch',watch:range!=='history',fill,
        ...(endpoint.provider==='TeamoRouter'?{}:{provider:endpoint.provider,port:endpoint.port})
      })}>预览授权范围</button></div>
    </>}
  </>
}

function Confirm({plan,back,busy,act}){
  const [ready,keyed]=useState(false)
  const [approved,approve]=useState(false)
  const [accepted,accept]=useState(false)
  const local=plan.provider==='local'
  const blocked=busy||!local&&!ready||!approved||plan.fill&&!accepted
  function submit(e){
    e.preventDefault()
    if(blocked)return
    const input=e.currentTarget.elements.namedItem('accessKey')
    const secret=input?.value.trim()||''
    if(input)input.value=''
    keyed(false)
    act('start',{token:plan.token,secret,confirm:true,confirmFill:plan.fill,
      ...(plan.provider?{provider:plan.provider,port:plan.port,confirmHost:plan.host}:{})})
  }
  return <form class="as-form" autoComplete="off" onSubmit={submit}>
    <div class="auto-summary">
      <div class="as-file-head"><strong>助理 {plan.account} · {ranges[rangeOf(plan)]}</strong><b>最多 {plan.limit} 次</b></div>
      <p>{local?'本机模型':plan.provider||'TeamoRouter'} · {plan.model} · {plan.fill?'自动填入空白资料':'仅生成建议'}</p>
      {plan.history&&<small>历史范围最多 {plan.threads} 个会话、{plan.messages} 条来信。实际提交量按符合条件的问答计算。</small>}
    </div>
    <p>会将范围内的提问和回答原文、建议资料项及值发送到 <b>{plan.host}</b>。每次只发送同一会话内的问答，不附加文件或独立手机号登记。</p>
    <AiSecret key={plan.token} plan={plan} busy={busy} onReady={ok=>{keyed(ok);approve(false);accept(false)}}/>
    <small>关闭面板后任务继续，锁定或退出应用会停止。已经提交的内容无法收回。</small>
    <label class="auto-consent"><input type="checkbox" disabled={busy} checked={approved} onChange={e=>approve(e.currentTarget.checked)}/>
      <span>我同意本次将上述范围的问答交给{local?'本机服务':plan.provider||'TeamoRouter'}自动核对，最多调用 {plan.limit} 次。{!local&&'我确认承担调用费用。'}</span></label>
    {plan.fill&&<label class="auto-consent"><input type="checkbox" disabled={busy} checked={accepted} onChange={e=>accept(e.currentTarget.checked)}/>
      <span>允许按核实的问答自动补空，不覆盖已有资料。可从审核历史查看和撤销补档批次。</span></label>}
    <div class="form-actions">
      <button type="button" class="btn" disabled={busy} onClick={back}>修改范围</button>
      <button type="submit" class="btn primary" disabled={blocked}>授权并启动</button>
    </div>
  </form>
}

function Progress({job,busy,act,review,setup}){
  const running=active(job)
  return <>
    <div class="auto-summary" role="status">
      <div class="as-file-head"><strong>{phases[job.phase]}</strong><b>已调用 {job.requests} / {job.limit} 次</b></div>
      <progress value={job.requests} max={job.limit} aria-label="已用调用次数"/>
      <p>助理 {job.account} · {ranges[rangeOf(job)]} · {job.fill?'自动补空':'仅生成建议'}</p>
      <small>{job.provider==='local'?'本机模型':job.provider||'TeamoRouter'} · {job.model} · 已检查 {job.scanned} 条来信，核实 {job.confirmed} 项，已补 {job.filled} 项</small>
    </div>
    {job.error&&<p role="alert">{job.error}</p>}
    <div class="as-file-head">
      <button class="link" disabled={busy} onClick={()=>review(false)}>查看待核对</button>
      <button class="link" disabled={busy} onClick={()=>review(true)}>查看审核历史</button>
    </div>
    {!!job.lastBatch&&<small>最近补档批次 #{job.lastBatch}。在「审核历史 → 补档批次」核对后可整批撤销。</small>}
    <small>{running?'关闭面板后任务继续。暂停、停止、锁定或退出应用将中止本次授权。'+(job.provider==='local'?'':'已提交的内容仍可能计费。'):
      '已处理的记录会保留。重新启动需要再次授权。要补查之前的问答，请选择包含已有私聊的范围。'}</small>
    <div class="form-actions">
      {(running||job.phase==='paused')&&<button class="btn" disabled={busy} onClick={()=>act('stop',{id:job.id})}>停止任务</button>}
      {running?<button class="btn primary" disabled={busy} onClick={()=>act('pause',{id:job.id})}>暂停任务</button>:
        <button class="btn primary" disabled={busy} onClick={setup}>重新设置</button>}
    </div>
  </>
}

export function AutoFill({accounts,account,authorize,review,refresh,scoped=false}){
  const [job,update]=useState()
  const [open,show]=useState(false)
  const [editing,setup]=useState(null)
  const [plan,preview]=useState(null)
  const [busy,lock]=useState(false)
  const [error,warn]=useState('')
  const other=scoped&&job&&job.account!==account
  const source=accounts.find(a=>a.account===plan?.account)
  useEffect(()=>{
    if(busy||editing||plan)return
    let live=true,timer
    async function read(){
      try{
        const result=await run('status')
        if(!live)return
        update(result.job)
        if(active(result.job))timer=setTimeout(read,open?1200:5000)
      }catch(e){if(live&&open)warn(e.message)}
    }
    read()
    return ()=>{live=false;clearTimeout(timer)}
  },[open,busy,editing,plan])
  function close(){
    show(false);preview(null);setup(null);warn('')
  }
  async function act(op,args){
    lock(true);warn('')
    try{
      const result=await run(op,args)
      if(op==='preview'){setup(args);preview(result)}
      else {preview(null);setup(null);update(result.job)}
    }catch(e){
      if(op==='start')preview(null)
      warn(e.message)
    }finally{lock(false)}
  }
  function content(){
    if(plan){
      const back=()=>{warn('');preview(null)}
      if(!allowed(source)||source.account!==editing.account||source.generation!==editing.generation||
         (plan.provider||'TeamoRouter')!==(editing.provider||'TeamoRouter')||(plan.port||0)!==(editing.port||0))return <>
        <p role="alert">授权已变化，请重新核对。</p><button class="btn" onClick={back}>返回设置</button>
      </>
      return <Confirm {...{plan,busy,act,back}}/>
    }
    if(job===undefined)return !error&&<p>正在读取任务…</p>
    if(other&&active(job))return <p>另一位助理正在执行多语言补档。请到自动化中心查看或暂停该任务。</p>
    if(editing||!job||other)return <Setup {...{accounts,busy,act}} initial={account} previous={editing}
      authorize={code=>{close();authorize(code)}}/>
    return <Progress {...{job,busy,act}} setup={()=>setup({...job,fill:false})}
      review={done=>{close();review({account:job.account,threadId:0},done);refresh()}}/>
  }
  return <>
    <button class="btn" aria-label="多语言补档" onClick={()=>show(true)}>
      <Languages/>多语言补档{!other&&active(job)&&<span class="status">{phases[job.phase]}</span>}
    </button>
    {open&&<Modal title="多语言补档" close={()=>{if(!busy)close()}}>
      <div class="as-form auto-fill">
        {content()}
        {error&&<p role="alert">{error}</p>}
      </div>
    </Modal>}
  </>
}
