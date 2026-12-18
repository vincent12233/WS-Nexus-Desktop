import {useEffect,useState} from 'preact/hooks'
import {call} from './api.js'
import {Modal} from './modules.jsx'
import {Authorize} from './assistant.jsx'
import {AutoFill} from './auto-fill.jsx'
import {AiProvider,AiSecret,validEndpoint} from './ai-provider.jsx'
import {ArrowRight,Messages,Robot,Settings} from './icons.js'
import './ai-automation.css'

const request=(op,args)=>call('model.inbox',{op,...args})
const eligible=r=>r?.archive&&r.model&&r.state==='允许本机接收'
const phases={watching:'等待新来信',sending:'正在分析',paused:'已暂停',limit:'已达调用上限',failed:'已停止'}
const running=job=>['watching','sending'].includes(job?.phase)

function Setup({row,previous,close,start}){
  const [endpoint,change]=useState(previous?
    {provider:previous.provider,port:previous.port,model:previous.model}:{provider:'local',port:11434,model:''})
  const [limit,cap]=useState(String(previous?.limit||10))
  const [autoTask,enable]=useState(false)
  const [plan,preview]=useState(null)
  const [ready,keyed]=useState(false)
  const [approved,approve]=useState(false)
  const [accepted,accept]=useState(false)
  const [error,warn]=useState('')
  const [busy,lock]=useState(false)
  const local=endpoint.provider==='local'
  const valid=validEndpoint(endpoint)&&Number.isInteger(+limit)&&+limit>=1&&+limit<=100
  const blocked=busy||!approved||!local&&!ready||autoTask&&!accepted
  function reset(){
    keyed(false);approve(false);accept(false);warn('');preview(null)
  }
  async function inspect(){
    reset();lock(true)
    try{
      const data=await request('preview',{...endpoint,model:endpoint.model.trim(),account:row.account,
        generation:row.generation,limit:+limit,autoTask})
      if(data.provider!==endpoint.provider||data.port!==+endpoint.port||data.model!==endpoint.model.trim()||
          data.account!==row.account||data.generation!==row.generation||data.limit!==+limit||data.autoTask!==autoTask)
        throw Error('授权范围已变化，请重新核对。')
      preview(data)
    }catch(e){warn(e.message)}finally{lock(false)}
  }
  async function submit(e){
    e.preventDefault()
    if(blocked)return
    const input=e.currentTarget.elements.namedItem('accessKey')
    const secret=input?.value.trim()||''
    if(input)input.value=''
    keyed(false);approve(false);accept(false);lock(true)
    try{
      const result=await request('start',{token:plan.token,provider:plan.provider,port:plan.port,
        secret,confirm:true,confirmTask:plan.autoTask,confirmHost:plan.host})
      start(result.job)
    }catch(e){reset();warn(e.message)}finally{lock(false)}
  }
  return <Modal title={'设置来信助手 · 助理 '+row.account} close={()=>{if(!busy)close()}}>
    <div class="as-form auto-fill">
      {!plan?<>
        <AiProvider value={endpoint} onChange={change} busy={busy}>
          <label class="field">调用上限（次）<input type="number" min="1" max="100" value={limit}
            disabled={busy} onInput={e=>cap(e.currentTarget.value)}/></label>
        </AiProvider>
        <label class="auto-consent"><input type="checkbox" disabled={busy} checked={autoTask}
          onChange={e=>enable(e.currentTarget.checked)}/>
          <span>高优先级来信自动安排当天跟进
            <small>仅添加内部提醒。客户已有待跟进任务时跳过。</small>
          </span>
        </label>
        <div class="auto-summary">
          <strong>每次只分析一条最新来信</strong>
          <small>仅处理启动后新增、已关联客户的私聊文字。会跳过附件、疑似号码和密钥等内容。未关联号码仍可正常收发。</small>
          <small>每次授权限 1 至 100 次。暂停、锁定或退出时结束授权，已提交的请求无法收回。</small>
        </div>
        <div class="form-actions"><button class="btn" disabled={busy} onClick={close}>取消</button>
          <button class="btn primary" disabled={busy||!valid} onClick={inspect}>预览授权范围</button></div>
      </>:<form class="as-form" autoComplete="off" onSubmit={submit}>
        <div class="auto-summary">
          <div class="as-file-head"><strong>助理 {plan.account} · 仅新来信</strong><b>最多 {plan.limit} 次</b></div>
          <p>{plan.model} · {local?'本机模型':plan.provider}</p>
          <small>接收地址 {plan.host}</small>
        </div>
        <p>会将符合条件的最新来信原文交给上述模型，生成摘要、优先级、跟进和回复建议。不附加客户档案、草稿或历史对话。原文可能包含个人信息，请确认已获授权。</p>
        <AiSecret key={plan.token} plan={plan} busy={busy} onReady={ok=>{keyed(ok);approve(false);accept(false)}}/>
        <label class="auto-consent"><input type="checkbox" disabled={busy} checked={approved}
          onChange={e=>approve(e.currentTarget.checked)}/>
          <span>我同意本次将助理 {plan.account} 的上述来信交给 {plan.host} 分析{local?'。':'，并承担调用费用。'}</span>
        </label>
        {plan.autoTask&&<label class="auto-consent"><input type="checkbox" disabled={busy} checked={accepted}
          onChange={e=>accept(e.currentTarget.checked)}/><span>允许对高优先级来信自动创建当天的内部跟进任务。</span></label>}
        <small>关闭设置后继续运行。回复须人工核对，程序不会自动发送。</small>
        <div class="form-actions"><button type="button" class="btn" disabled={busy} onClick={reset}>修改设置</button>
          <button class="btn primary" disabled={blocked}>授权并启动</button></div>
      </form>}
      {error&&<p role="alert">{error}</p>}
    </div>
  </Modal>
}

function Advice({row,go,openChat}){
  const {account,threadId,customerId,priority}=row
  function arrange(){
    if(row.taskId)return go('tasks',{taskId:row.taskId})
    go('tasks',{tab:'待跟进',proposal:{key:row.planKey,title:row.followUp,priority,
      owner:'助理 '+account,selection:[{id:customerId,version:row.version}]}})
  }
  return <article class="ai-advice">
    <header><strong>{row.name}</strong><span data-high={priority==='高'}>{priority}优先级</span><time>{row.stamp}</time></header>
    <dl>
      <div><dt>来信摘要</dt><dd>{row.summary}</dd></div>
      <div><dt>建议跟进</dt><dd>{row.followUp}</dd></div>
      <div><dt>回复建议</dt><dd>{row.reply}</dd></div>
    </dl>
    <div class="toolbar">
      <button class="btn primary" onClick={()=>go('assistant',{mode:'回复建议',threadId,requestId:row.id})}>
        {row.status==='待核对'?'核对回复':'查看回复'}<ArrowRight/></button>
      <button class="btn" onClick={arrange}>{row.taskId?'查看跟进任务':'安排跟进'}</button>
      <button class="link" onClick={()=>openChat(threadId,true)}>查看会话</button>
    </div>
  </article>
}

export function AiAutomation({initial,refresh,revision,go,openChat,fixed=false}){
  const [accounts,load]=useState(null)
  const [selected,choose]=useState(initial||'')
  const [dialog,show]=useState('')
  const [job,update]=useState()
  const [error,warn]=useState('')
  const [busy,lock]=useState(false)
  const [results,setResults]=useState(null)
  const [nonce,reload]=useState(0)
  const row=accounts?.find(r=>r.account===selected)
  const current=job?.account===selected?job:null
  const active=running(job)
  const allowed=eligible(row)
  const rows=results?.account===selected?results.rows:[]
  useEffect(()=>{
    let live=true
    call('assistant.settings').then(data=>{
      if(!live)return
      load(data)
      if(!fixed&&!data.some(r=>r.account===selected))choose(data.find(eligible)?.account||data[0]?.account||'')
    }).catch(e=>{if(live){load([]);warn(e.message)}})
    return ()=>{live=false}
  },[revision,nonce,selected,fixed])
  useEffect(()=>{
    if(busy)return
    let live=true,timer
    async function status(){
      try{
        const result=await request('status')
        if(!live)return
        update(result.job)
        if(running(result.job))timer=setTimeout(status,1500)
      }catch(e){if(live)warn(e.message)}
    }
    status()
    return ()=>{live=false;clearTimeout(timer)}
  },[busy,nonce])
  useEffect(()=>{
    if(!allowed){setResults(null);return}
    let live=true
    request('list',{account:selected}).then(data=>{if(live)setResults({...data,account:selected})})
      .catch(e=>{if(live){setResults(null);warn(e.message)}})
    return ()=>{live=false}
  },[selected,allowed,revision,nonce,current?.completed])
  async function control(op){
    lock(true);warn('')
    try{update((await request(op,{id:job.id})).job)}
    catch(e){warn(e.message)}
    finally{lock(false)}
  }
  function authorize(account){choose(account);show('grant')}
  const close=()=>show('')
  return <section class="ai-control">
    <header class="ai-top">
      <h2><Robot/>来信助手</h2>
      {row&&!fixed&&<select class="control" aria-label="来信助理" value={selected}
        onChange={e=>{choose(e.currentTarget.value);warn('')}}>
        {accounts.map(a=><option key={a.account} value={a.account}>助理 {a.account}</option>)}
      </select>}
      {row&&<button class="btn" onClick={()=>authorize(selected)}><Settings/>助理授权</button>}
    </header>
    {error&&<p role="alert">{error}</p>}
    {!accounts?<p>正在读取助理…</p>:!row?<div class="toolbar">
      <p>请先绑定一个可接收私聊的普通助理。</p><button class="btn" onClick={()=>go('accounts',{role:'assistant',tab:'accounts'})}>管理账号</button>
    </div>:<>
      <div class="ai-run">
        <div>
          <strong>{current?phases[current.phase]:active?(fixed?'其他助理的来信助手正在运行':'助理 '+job.account+' 的来信助手正在运行'):'分析新来信，拟好回复供你核对'}</strong>
          {!allowed&&<p>请先允许本机接收，并在助理授权中开启私聊归档和 AI 分析。</p>}
          {current?<>
            <p>{current.provider==='local'?'本机模型':current.provider} · {current.model} · 已调用 {current.requests} / {current.limit} 次</p>
            <small>已生成 {current.completed} 条建议 · 跳过敏感或过期来信 {current.skipped} 条 · 已安排 {current.tasks} 项跟进</small>
            {current.error&&<p role="alert">{current.error}</p>}
          </>:<p>{active?'一次可为一个助理开启来信分析。':'只处理授权后收到的已关联客户私聊，保留现有草稿，不自动发送。'}</p>}
        </div>
        <div class="toolbar">
          {active&&!current&&!fixed&&<button class="btn" onClick={()=>choose(job.account)}>查看运行中的助理</button>}
          {current&&active?<button class="btn" disabled={busy} onClick={()=>control('pause')}>暂停任务</button>:<>
            {current&&<button class="link" disabled={busy} onClick={()=>control('stop')}>清除任务状态</button>}
            <button class="btn primary" disabled={busy||job===undefined||active||!allowed} onClick={()=>show('setup')}>设置来信助手</button>
          </>}
        </div>
      </div>
      <div class="ai-sub">
        <div><strong>多语言补档</strong><p>核对客户原话，生成资料建议或按授权补空。与来信助手分别授权和计数。</p></div>
        <AutoFill scoped={fixed} accounts={fixed?[row]:accounts} account={selected} authorize={authorize} refresh={refresh}
          review={(item,done)=>go('enrich',{tab:done?'done':'facts',account:item.account})}/>
      </div>
      <div class="ai-heading"><h3><Messages/>最新来信建议</h3><small>每个会话仅显示当前建议，最多 30 条</small></div>
      {allowed&&rows.length?rows.map(item=><Advice key={item.id} row={item} go={go} openChat={openChat}/>):
        <p class="ai-empty">{active&&current?'等待符合条件的新消息。你可以切回工作台继续聊天。':'暂无建议。启动来信助手后，新建议会显示在这里。'}</p>}
      <p class="ai-note">来信助手和补档任务独立于目录和规则。切换页面后继续运行，暂停、锁定或退出后需要重新授权。</p>
      {dialog==='grant'&&<Authorize accounts={[row]} initial={selected} close={close} go={go} refresh={async()=>{await refresh();reload(n=>n+1)}}/>}
      {dialog==='setup'&&allowed&&<Setup key={row.account+'/'+row.generation} row={row} previous={current} close={close}
        start={result=>{update(result);close();warn('');reload(n=>n+1)}}/>}
    </>}
  </section>
}
