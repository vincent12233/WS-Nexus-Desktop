import { useEffect, useRef, useState } from 'preact/hooks'
import { call } from './api.js'
import { Modal } from './modules.jsx'

export const localPrefix='本机模型 / '
export const localTask=r=>r.model.startsWith(localPrefix)
const validPort=port=>Number.isInteger(Number(port))&&Number(port)>0&&Number(port)<=65535

function useModel(){
  const [busy,setBusy]=useState(false)
  const [error,warn]=useState('')
  const current=useRef(null)
  function stop(){
    const job=current.current
    current.current=null
    if(job?.ticket)call('model.stop',{ticket:job.ticket}).catch(()=>{})
    setBusy(false)
  }
  useEffect(()=>{
    window.addEventListener('nexus-lock',stop)
    return ()=>{window.removeEventListener('nexus-lock',stop);stop()}
  },[])
  async function run(action,args,done,progress){
    if(current.current)return
    const job=current.current={}
    setBusy(true);warn('')
    try{
      let data=await call('model.'+action,{...args,confirm:true})
      job.ticket=data.ticket
      if(job!==current.current){call('model.stop',{ticket:data.ticket}).catch(()=>{});return}
      while(data.phase==='waiting'){
        await new Promise(resolve=>setTimeout(resolve,350))
        if(job!==current.current)return
        data=await call('model.poll',{ticket:job.ticket})
        if(job===current.current&&data.retry)progress?.(data)
      }
      if(job!==current.current)return
      current.current=null;setBusy(false)
      if(data.error)warn(data.error)
      done(data)
    }catch(e){if(job===current.current){stop();warn(e.message)}}
  }
  return {run,stop,busy,error,warn}
}

function Port({port,change,busy}){
  return <label>本机端口<input type="number" required min="1" max="65535" placeholder="请核对服务端口"
    value={port} disabled={busy} onInput={e=>change(e.currentTarget.value)}/></label>
}

export function ModelDiscovery({port,setPort,choose}){
  const [models,show]=useState([])
  const {run,stop,busy,error,warn}=useModel()
  return <div class="as-local">
    <div class="toolbar">
      <Port port={port} change={v=>{show([]);warn('');setPort(v)}} busy={busy}/>
      <button class="btn" disabled={!validPort(port)||busy} onClick={()=>{
        show([])
        run('discover',{port:Number(port)},r=>show(r.models||[]))
      }}>查看本机模型</button>
      {busy&&<button class="link" onClick={stop}>停止检查</button>}
      {!!models.length&&<label>可用模型<select value="" onChange={e=>choose(e.currentTarget.value)}>
        <option value="" disabled>选择填入</option>{models.map(m=><option key={m}>{m}</option>)}
      </select></label>}
    </div>
    <small>请先启动自己的本机模型服务。仅检查 127.0.0.1 上的 /v1/models，不带对话。也可直接填写模型名称。</small>
    {error&&<p role="alert">{error}</p>}
  </div>
}

export function LocalCall({rows,port,setPort,close,refresh,notify,onAnswer}){
  const [preview,show]=useState(null)
  const [checked,save]=useState([])
  const [at,progress]=useState(-1)
  const [confirm,allow]=useState(false)
  const [retryLocal,setRetry]=useState(false)
  const [attempt,report]=useState('')
  const {run,stop,busy,error,warn}=useModel()
  const batch=rows.length>1, row=rows[checked.length]
  const identity=row&&{id:row.id,threadId:row.threadId,expected:row.revision}
  const item=preview&&{...identity,token:preview.token}
  useEffect(()=>{
    if(!row)return
    let live=true
    call('model.preview',identity).then(data=>{if(live)show(data)}).catch(e=>{if(live)warn(e.message)})
    return ()=>{live=false}
  },[row])
  function review(items){
    show(null);warn('');allow(false);setRetry(false);save(items)
  }
  function dismiss(){
    stop()
    close()
    refresh().catch(e=>notify(e.message))
  }
  function submit(index=0){
    if(batch)progress(index)
    report('')
    run('start',{...(batch?checked[index]:item),port:Number(port),retryLocal},data=>{
      if(batch&&data.error)return
      if(index+1<rows.length)return submit(index+1)
      if(!data.error&&onAnswer)return onAnswer()
      dismiss()
      notify(data.error||(batch?rows.length+' 项答复待核对，原文和客户资料未改动。':'已收到本机模型答复，请在最近对话中核对。'))
    },({retry,seconds,reason})=>{
      report(seconds?reason+' '+seconds+' 秒后进行第 '+retry+' 次重试。':'正在进行第 '+retry+' 次重试。')
    })
  }
  return <Modal title={row?'核对本机模型请求 #'+row.id:'批量调用本机模型'} close={dismiss} wide>
    <div class="as-form">
      {row?<strong>{batch&&`第 ${checked.length+1} / ${rows.length} 项 · `}{row.mode}{row.account?' · 助理 '+row.account+' · '+row.name:''}</strong>:
        <ol class="as-order">{rows.map((r,i)=><li key={r.id} aria-current={i===at?'step':undefined}>
          <b>#{r.id} · {r.mode}{r.account?' · 助理 '+r.account+' · '+r.name:''}</b>
          {at>=0&&<span>{i<at?'待核对':i>at?'未提交':busy?'处理中':'已停止'}</span>}
          <small>{r.model} · {r.prompt.slice(0,60)}</small>
        </li>)}</ol>}
      {preview&&batch&&<b>{preview.model}</b>}
      {(!row||preview&&!batch)&&at<0&&<>
        <Port port={port} change={v=>{allow(false);setRetry(false);setPort(v)}} busy={busy}/>
        <div class="as-local">
          {preview&&<b>{preview.model}</b>}
          <small>http://127.0.0.1:{port||'端口'}/v1/chat/completions</small>
          <small>请核实端口属于可信服务。本机服务可能将内容转发到第三方或产生费用。停止处理无法收回已提交的内容。</small>
          {batch&&<small>按上方顺序逐项调用。某项最终失败后停止，后续项保持待接入。答复只保存为待核对。</small>}
        </div>
        <div>
          <label><input type="checkbox" disabled={busy} checked={retryLocal}
            onChange={e=>{allow(false);setRetry(e.currentTarget.checked)}}/>本机服务暂时不可用时，每项最多自动重试 2 次</label>
          {retryLocal&&<small>仅本次有效。分别等待 2 秒和 6 秒，重新核对授权和原文。每次重试都可能产生费用。</small>}
        </div>
      </>}
      {preview&&<div class="as-preview" key={row.id}>{preview.instruction}{'\n\n'}{preview.text}</div>}
      {(!row||preview&&!batch)&&at<0&&<label><input type="checkbox" disabled={busy} checked={confirm} onChange={e=>allow(e.currentTarget.checked)}/>
        我已核实本机服务，允许本次提交{batch?'逐条核对的 '+rows.length+' 项内容':'上方内容'}</label>}
      {error&&<p role="alert">{error}</p>}
      {busy&&<p role="status">{attempt||'正在等待本机服务答复。'}每项最长两分钟。停止后保留待处理请求。</p>}
      <div class="form-actions">
        <button class="btn" onClick={dismiss}>{busy?'停止处理':'关闭'}</button>
        {!!checked.length&&at<0&&<button class="btn" onClick={()=>review(checked.slice(0,-1))}>上一步</button>}
        {batch&&row?<button class="btn primary" disabled={!preview} onClick={()=>review([...checked,item])}>
          {checked.length+1===rows.length?'已核对，查看清单':'已核对，下一项'}</button>:
          at<0&&<button class="btn primary" disabled={!validPort(port)||!confirm||busy||(!batch&&!preview)}
            onClick={()=>submit()}>{batch?'依次调用 '+rows.length+' 项':retryLocal?'调用并允许重试':'调用一次'}</button>}
      </div>
    </div>
  </Modal>
}

export const remoteTask=r=>r.model.includes(' 在线 / ')
export const remoteProvider=r=>r.model.split(' 在线 / ')[0]

// The password stays in the input until this one operation. Editing it resets the destination check.
function useAccessKey(provider,host){
  const [checked,check]=useState(null)
  const reset=()=>check(null)
  function change(e){
    const common=/^sk-(?!proj-|svcacct-)/.test(e.currentTarget.value.trim())
    check(common&&(provider==='OpenAI'||provider==='DeepSeek')?false:null)
  }
  function take(input){
    const secret=input.value.trim()
    input.value='';reset()
    return {secret,confirmHost:checked?host:''}
  }
  const notice=checked!==null&&<label>
    <input type="checkbox" checked={checked} onChange={e=>check(e.currentTarget.checked)}/>
    普通 sk- 密钥无法区分服务商。我已核对密钥属于 {provider}，仅本次发往 {host}。
  </label>
  return {change,take,notice,reset,blocked:checked===false}
}

export function RemoteCatalog({threadId,provider,select,choose}){
  const [providers,list]=useState([])
  const [models,show]=useState([])
  const [opened,open]=useState(false)
  const {run,stop,busy,error,warn}=useModel()
  useEffect(()=>{
    let live=true
    call('model.providers').then(items=>{if(live)list(items)}).catch(e=>{if(live)warn(e.message)})
    return ()=>{live=false}
  },[])
  const service=providers.find(p=>p.name===provider)
  const key=useAccessKey(provider,service?.host)
  function submit(e){
    e.preventDefault()
    if(busy||key.blocked||!service)return
    const input=e.currentTarget.elements.namedItem('lookupKey')
    show([])
    run('discover',{threadId,provider,...key.take(input),confirmRemote:true},r=>{
      if(r.models?.length){show(r.models);open(false)}
    })
  }
  return <div class="as-local">
    <div class="toolbar">
      <label class="field">在线服务商<select value={provider} disabled={busy} onChange={e=>{
        select(e.currentTarget.value);choose('');show([]);open(false);warn('')
      }}>{providers.map(p=><option value={p.name} key={p.name}>{p.name}</option>)}</select></label>
      {!!models.length&&<label class="field">可用模型<select value="" onChange={e=>choose(e.currentTarget.value)}>
        <option value="" disabled>选择填入</option>{models.map(m=><option key={m}>{m}</option>)}
      </select></label>}
      {!opened&&<button class="btn" disabled={!service} onClick={()=>{key.reset();open(true)}}>查询模型列表</button>}
    </div>
    {service&&<small>{service.host} · 可手填模型名称。查询时仅向服务商提交本次密钥，不含会话内容。最多显示 100 个名称。</small>}
    {opened&&<form autoComplete="off" onSubmit={submit}>
      <div class="toolbar">
        <label class="field">查询用 API 密钥<input type="password" name="lookupKey" required maxLength={256}
          autoComplete="new-password" placeholder="仅用于查询，不保存" disabled={busy} onInput={key.change}/></label>
        <button type="submit" class="btn" disabled={busy||key.blocked}>只查模型列表</button>
        <button type="button" class="link" onClick={()=>{stop();open(false);warn('')}}>{busy?'停止查询':'取消'}</button>
      </div>
      {key.notice}
    </form>}
    {error&&<p role="alert">{error}</p>}
  </div>
}

export function RemoteCall({row,close,refresh,notify,onAnswer}){
  const [preview,show]=useState(null)
  const [confirmed,confirm]=useState(false)
  const key=useAccessKey(preview?.provider,preview?.host)
  const {run,stop,busy,error,warn}=useModel()
  const identity={id:row.id,threadId:row.threadId,expected:row.revision}
  useEffect(()=>{
    let active=true
    call('model.preview',identity).then(result=>{
      if(!active)return
      if(!result.remote||result.provider+' 在线 / '+result.model!==row.model)warn('模型已变化，请重新核对。')
      else show(result)
    }).catch(e=>{if(active)warn(e.message)})
    return ()=>{active=false}
  },[])
  function dismiss(){
    stop();close()
    refresh().catch(e=>notify(e.message))
  }
  function submit(event){
    event.preventDefault()
    if(!confirmed||busy||!preview||key.blocked)return
    const input=event.currentTarget.elements.namedItem('accessKey')
    confirm(false)
    run('start',{...identity,token:preview.token,provider:preview.provider,confirmRemote:true,...key.take(input)},data=>{
      if(!data.error&&onAnswer)return onAnswer()
      dismiss()
      notify(data.error||'已收到 '+preview.provider+' 答复，请核对后再采用。')
    })
  }
  return <Modal title={'核对在线请求 #'+row.id} close={dismiss} wide>
    <form class="as-form" autoComplete="off" onSubmit={submit}>
      <strong>{row.mode} · 助理 {row.account} · {row.name}</strong>
      {preview&&<>
        <div class="as-local"><b>{row.model}</b>
          <small>仅此次将下方内容发往 {preview.host}，服务商可能收费。停止等待无法收回已提交的内容。</small></div>
        <div class="as-preview">{preview.instruction}{'\n\n'}{preview.text}</div>
        <label class="field">本次 API 密钥<input type="password" name="accessKey" required maxLength={256} autoComplete="new-password"
          disabled={busy} placeholder="仅用于此请求，不保存" onInput={e=>{key.change(e);confirm(false)}}/></label>
        {key.notice}
        <label><input type="checkbox" disabled={busy} checked={confirmed} onChange={e=>confirm(e.currentTarget.checked)}/>
          我有权提交这段会话，已核对内容并同意本次调用及可能产生的费用</label>
      </>}
      {error&&<p role="alert">{error}</p>}
      {busy&&<p role="status">正在等待答复。程序不会自动重试。</p>}
      <div class="form-actions">
        <button class="btn" type="button" onClick={dismiss}>{busy?'停止等待':'取消'}</button>
        <button class="btn primary" type="submit" disabled={busy||!preview||!confirmed||key.blocked}>仅提交这一项</button>
      </div>
    </form>
  </Modal>
}
