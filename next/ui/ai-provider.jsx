import { useEffect, useState } from 'preact/hooks'
import { call } from './api.js'
import { ModelDiscovery } from './local-model.jsx'

// Match the desktop model identifier rules. Only the native service registry
// selects a remote host. A model name is never treated as an address or key.
export function validEndpoint({provider,port,model}){
  const name=model?.trim()||''
  if(!/^[a-z0-9._/:-]{1,100}$/i.test(name)||/(^|\/)(sk-|gsk_|AIza|AQ\.)/i.test(name))return false
  if(provider==='local')return Number.isInteger(+port)&&+port>=1&&+port<=65535
  return !!provider&&Number(port||0)===0
}

export function AiProvider({value,onChange,busy,children}){
  const [services,list]=useState([])
  const [error,warn]=useState('')
  useEffect(()=>{
    let live=true
    call('model.providers').then(rows=>{if(live)list(rows)}).catch(e=>{if(live)warn(e.message)})
    return ()=>{live=false}
  },[])
  const {provider,port,model}=value
  const local=provider==='local'
  const selected=services.find(s=>s.name===provider)
  const choose=model=>onChange({...value,model})
  return <>
    <label class="field">模型服务
      <select aria-label="模型服务" value={provider} disabled={busy}
        onChange={e=>onChange({provider:e.currentTarget.value,port:0,model:''})}>
        <option value="local">本机模型</option>
        {!local&&!selected&&<option value={provider} disabled>{provider}</option>}
        {services.map(s=><option value={s.name} key={s.name}>{s.name}</option>)}
      </select>
      {selected&&<small>调用目标 {selected.host}</small>}
    </label>
    {error&&<p role="alert">{error}</p>}
    {local&&<fieldset disabled={busy} style={{border:0,padding:0,margin:0,minWidth:0}}>
      <ModelDiscovery port={port||''} setPort={p=>onChange({...value,port:Number(p),model:''})} choose={choose}/>
    </fieldset>}
    <div class={children?'auto-model':'field'}>
      <label class="field">{local?'本机模型名称':provider+' 模型名称'}<input required maxLength={100} value={model} disabled={busy}
        autoComplete="off" placeholder={local?'选择本机模型或手动填写':'按服务商提供的名称填写'} onInput={e=>choose(e.currentTarget.value)}/></label>
      {children}
    </div>
  </>
}

// Keep the credential in the password field only. The parent consumes and
// clears it at submit. Editing a key always invalidates prior confirmation.
export function AiSecret({plan,busy,onReady}){
  const [ambiguous,check]=useState(false)
  const [approved,approve]=useState(false)
  const provider=plan.provider||'TeamoRouter'
  if(provider==='local')return null
  function change(e){
    const secret=e.currentTarget.value.trim()
    const common=(provider==='OpenAI'||provider==='DeepSeek')&&/^sk-(?!proj-|svcacct-)/.test(secret)
    check(common)
    approve(false)
    onReady(!!secret&&!common)
  }
  return <>
    <label class="field">{provider} 密钥<input name="accessKey" type="password" required autoComplete="new-password" maxLength={256}
      placeholder="仅供本次任务使用" disabled={busy} onInput={change}/>
      <small>密钥仅供本次授权使用，不写入工作区。</small>
    </label>
    {ambiguous&&<label class="auto-consent">
      <input type="checkbox" required disabled={busy} checked={approved}
        onChange={e=>{approve(e.currentTarget.checked);onReady(e.currentTarget.checked)}}/>
      <span>普通 sk- 密钥无法区分服务商。我已核对密钥属于 {provider}，仅本次发往 {plan.host}。</span>
    </label>}
  </>
}
