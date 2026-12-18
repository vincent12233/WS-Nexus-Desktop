import {useEffect,useRef,useState} from 'preact/hooks'
import {call} from './api.js'
import {ArrowRight,CircleAlert,Contacts,Lock,Messages,Monitor,Radio,Review,Robot,RotateCcw,Search,Settings,User,Users,X} from './icons.js'
import {Modal} from './modules.jsx'
import {AiAutomation} from './ai-automation.jsx'
import {Authorize} from './assistant.jsx'
import {ActiveConnections, DeviceImport} from './device.jsx'
import {hideWeb, useWebChannel} from './web-channel.js'

const eligible=r=>r.role==='assistant'&&r.enabled&&r.binding&&r.scope==='all'&&!r.deleted
const title=r=>'助理 '+r.code+(r.nickname?' · '+r.nickname:'')
const binding=r=>({account:r.code,generation:r.generation})
const instance=r=>({...binding(r),view:crypto.randomUUID()})
const webLabel={idle:'网页未打开',loading:'网页加载中',slow:'网页加载较慢',ready:'网页已加载',failed:'网页中断'}
const paused=c=>c?.archiveWaiting||c?.phase==='reconnecting'
const limited=c=>c&&(c.knownOnly||c.peer||c.followCustomers)
function captureLabel(c,error){
  if(!c)return error?'采集已停':'未采集'
  if(paused(c))return c.archiveWaiting?'核对归档中':'正在重连'
  return limited(c)?'部分采集':'采集中'
}

function AccountList({rows,row,state,choose,connections,manage}){
  const [filter,search]=useState('')
  const key=filter.trim().toLowerCase()
  const active=new Map(connections.rows.filter(c=>c.role==='assistant').map(c=>[c.account,c]))
  const errors=new Set(connections.errors.map(c=>c.account))
  const visible=rows.filter(r=>!key||[r.code,r.nickname,r.phoneTail].some(v=>v?.toLowerCase().includes(key)))
  return <aside class="wa-accounts" aria-label="WhatsApp 账号">
    <header><strong>助理账号</strong><small>{rows.length} 个</small></header>
    <label class="wa-find"><Search/><input aria-label="搜索助理账号" type="search" placeholder="编号、昵称或尾号" value={filter} onInput={e=>search(e.currentTarget.value)}/></label>
    <div class="wa-items">
      {visible.map(r=>{
        const activeRow=r.code===row.code
        const c=active.get(r.code)
        return <button key={r.code} class="wa-account" aria-label={'切换到助理 '+r.code} aria-pressed={activeRow}
          onClick={()=>{if(!activeRow)choose(r.code)}}>
          <span class="wa-avatar" aria-hidden="true">{Array.from(r.nickname||r.code)[0]}</span>
          <span class="wa-who"><strong title={title(r)}>{title(r)}</strong>
            <small>{r.phoneTail?'尾号 '+r.phoneTail:'未核对号码'}</small>
          </span>
          <span class="wa-presence">
            <small>{activeRow?webLabel[state]:'网页未打开'}</small>
            <small class={c&&!paused(c)?'wa-online':''}>{captureLabel(c,errors.has(r.code))}</small>
          </span>
        </button>
      })}
      {!visible.length&&<p>没有找到该助理</p>}
    </div>
    <button class="btn" onClick={manage}><Users/>管理助理账号</button>
  </aside>
}

function CustomerCheck({row,identity,ready,revision,close,openChat,go}) {
  const [phone,edit]=useState('')
  const [query,search]=useState(null)
  const [match,show]=useState(null)
  const [message,warn]=useState('')
  const version=useRef(0)
  function change(value) {
    version.current++
    edit(value);search(null);show(null);warn('')
  }
  useEffect(()=>{
    if(!query)return
    let cancelled=false
    call('web.peer',{...binding(row),phone:query.phone}).then(result=>{
      if(!cancelled){show(result);warn('')}
    }).catch(e=>{if(!cancelled){show(null);warn(e.message)}})
    return ()=>{cancelled=true}
  },[query,revision])
  async function suggest(){
    change('')
    const current=version.current
    try{
      const result=await call('web.number',identity)
      if(current!==version.current)return
      if(result.phone){edit(result.phone);warn('请与网页当前私聊号码核对后再查询。')}
      else warn('聊天标题中没有完整号码，请手动输入。')
    }catch(e){if(current===version.current)warn(e.message)}
  }
  function submit(e){
    e.preventDefault()
    const value=phone.replace(/[ ().-]/g,'')
    if(!/^\+[1-9]\d{6,14}$/.test(value))return warn('请输入带 + 和国家区号的完整号码。')
    show(null);warn('');search({phone:value})
  }
  return <aside class="wa-customer">
    <header><strong>核对客户</strong><button class="icon" aria-label="关闭客户核对" onClick={close}><X/></button></header>
    <p>按完整号码查询客户中心。切换网页聊天后，请重新核对号码。</p>
    <form onSubmit={submit}>
      <label class="field">客户国际号码<input class="control" type="tel" maxLength={32} autoComplete="off" placeholder="+ 国家区号和号码" value={phone} onInput={e=>change(e.currentTarget.value)}/></label>
      {ready&&<><button type="button" class="link wa-read" onClick={suggest}>读取网页号码</button>
        <p class="wa-manual">窄窗口下请手动输入号码，或放大窗口后读取网页号码。</p></>}
      <button class="btn primary" disabled={!phone.trim()}>查询客户</button>
    </form>
    {message&&<p role="status">{message}</p>}
    {match&&<section aria-live="polite">
      <small>助理 {row.code} · <bdi>{query.phone}</bdi></small>
      {match.status==='matched'?<>
        <h2>{match.name}</h2>
        <dl>{[['城市',match.city],['职业',match.job],['投资年限',match.years]].map(([k,v])=><div key={k}><dt>{k}</dt><dd>{v||'未填写'}</dd></div>)}</dl>
        <button class="link" onClick={()=>go('customers',{customerId:match.customerId})}>查看客户资料<ArrowRight/></button>
        {!!match.threadId&&<button class="btn" onClick={()=>openChat(match.threadId,true)}>打开已关联会话</button>}
      </>:match.status==='waiting'?<>
        <h2>待关联</h2>
        <p>可继续在网页版聊天。已采集的私聊在同号客户出现后自动关联，按授权补空，不会单独建档。</p>
      </>:<p>此号码已排除或归属需要核实，请到客户中心检查。</p>}
    </section>}
  </aside>
}

function Capture({row,connection,errors,close,go,notify,refresh}) {
  const [setup,setSetup]=useState(!connection)
  const [auth,edit]=useState(null)
  const [saved,setSaved]=useState(null)
  const same=r=>r.generation===row.generation&&(r.code??r.account)===row.code
  async function editAuthorization(){
    try{
      const record=(await call('assistant.settings')).find(same)
      if(!record)throw Error('账号已变化，请重新选择。')
      edit(record)
    }catch(e){notify(e.message)}
  }
  // Granting archive permission increments the binding revision. Reload it
  // before re-entering device setup, without leaving the current web chat.
  async function authorized(){
    const current=(await call('maintenance.accounts')).rows.find(r=>eligible(r)&&same(r))
    if(!current)throw Error('授权已变化，请重新选择账号。')
    setSaved(current)
    await refresh()
  }
  if(auth)return <Authorize accounts={[auth]} initial={row.code} close={()=>edit(null)} refresh={authorized} go={go}/>
  if(setup)return <DeviceImport fromChat row={saved?.revision>row.revision?saved:row} close={close} refresh={refresh} notify={notify} editAuthorization={editAuthorization}
    go={(key,target)=>{if(key!=='chat')go(key,target)}}/>
  return <Modal title={'后台采集 · 助理 '+row.code} wide close={close}>
    {connection?<ActiveConnections inChat connections={{rows:[connection],errors}} {...{go,notify}} expandScope={()=>setSetup(true)}/>:
      <p>当前采集已停止，仍可在网页版继续聊天。</p>}
    <p class="wa-tip">请核对两个通道使用同一 WhatsApp 号码。切换网页版账号不会停止已授权的采集。</p>
    <div class="form-actions"><button class="btn primary" onClick={close}>返回网页版</button></div>
  </Modal>
}

export function WebWorkbench({initial,remember,back,go,connections,notify,refresh,revision,openChat}) {
  const [rows,setRows]=useState(null)
  const [chosen,select]=useState(initial)
  const [identity,setIdentity]=useState(null)
  const [side,setSide]=useState(false)
  const [modal,setModal]=useState('')
  const [error,warn]=useState('')
  const host=useRef()
  const row=rows?.find(r=>r.code===chosen)
  const {state,error:failure}=useWebChannel(host,identity)
  const connection=row&&connections.rows.find(r=>r.role==='assistant'&&r.account===row.code)
  const errors=connections.errors.filter(r=>r.account===row?.code)
  const manage=()=>go('accounts',{role:'assistant',tab:'accounts'})
  const ready=state==='ready'
  useEffect(()=>{
    let live=true
    call('maintenance.accounts').then(data=>{
      if(!live)return
      const current=data.rows.filter(eligible)
      const same=current.find(r=>r.code===chosen)
      if(identity&&(!same||same.generation!==identity.generation)){
        hideWeb();setIdentity(null);setSide(false);setModal('')
        warn('原助理已停用或绑定发生变化，请核对后重新打开。')
      }
      setRows(current)
      if(!same)select(current[0]?.code||'')
    }).catch(e=>{if(live){setIdentity(null);setRows([]);warn(e.message)}})
    return ()=>{live=false}
  },[revision,chosen,identity])
  function choose(code){
    const next=rows.find(r=>r.code===code)
    if(!next)return
    hideWeb();setSide(false);setModal('');warn('');select(code);remember(code)
    if(identity)setIdentity(instance(next))
  }
  function open(){warn('');remember(row.code);setIdentity(instance(row))}
  function dialog(name){hideWeb();setModal(name)}
  async function forget(){
    const target=identity||instance(row)
    setIdentity(null);setSide(false);setModal('')
    try{
      await call('web.forget',{...target,confirm:true})
      notify('已清除助理 '+row.code+' 的本机网页登录。请另在手机上检查关联设备。')
    }catch(e){warn(e.message)}
  }
  const close=()=>setModal('')
  return <section class="wa-work" aria-label="WhatsApp 网页版">
    <header class="wa-bar">
      <button class="btn" onClick={()=>back(row?.code)}><Messages/>返回会话</button>
      {row&&<>
        <span class="wa-current"><Monitor/>WhatsApp 网页版 <b>{title(row)}</b></span>
        <select class="control" aria-label="网页版助理账号" value={row.code} onChange={e=>choose(e.currentTarget.value)}>
          {rows.map(r=><option key={r.code} value={r.code}>{title(r)}</option>)}
        </select>
        <button class={'wa-sync btn'+(connection&&!paused(connection)?' connected':'')} onClick={()=>dialog('capture')} aria-label={connection?'采集状态':'开启采集'}>
          <Radio/>{!connection?errors.length?'采集已停 · 重连':'开启采集':paused(connection)?captureLabel(connection):limited(connection)?'采集范围有限':'后台采集中'}
          {connection&&!paused(connection)&&<small>+{connection.added||0}</small>}
        </button>
      </>}
    </header>
    <div class="wa-body">
      {row&&<AccountList {...{rows,row,state,choose,connections,manage}}/>}
      <div ref={host} class="wa-viewport" data-state={state}>
        {!ready&&<div class="wa-start">
          <div class="wa-emblem"><Monitor/><Messages/></div>
          <h2>{!rows?'正在读取助理账号…':!row?'还没有可用的助理':failure?'网页连接中断':state==='loading'?'正在打开 WhatsApp Web…':state==='slow'?'网页加载时间较长':'WhatsApp 网页版'}</h2>
          {error&&<p role="alert">{error}</p>}
          {rows&&!row&&<>
            <p>请先在账号管理中绑定并启用普通助理，允许接收一对一私聊。</p>
            <button class="btn primary" onClick={manage}>管理助理账号</button>
          </>}
          {row&&state!=='loading'&&<>
            {failure?<p role="alert">{failure}</p>:<>
              <p>首次登录 <strong>{title(row)}</strong>，请用手机「已关联设备」扫码。</p>
              <p>{connection?'已连接后台采集，请核对网页版登录的是同一个号码。':'要同步私聊，请点右上角「开启采集」，用同一个号码单独授权。'}</p>
            </>}
            <button class="btn primary" onClick={open}>{identity?'重新打开':'打开网页版'}<ArrowRight/></button>
          </>}
        </div>}
      </div>
      {side&&row&&<CustomerCheck key={row.code} {...{row,identity,ready,revision,openChat,go}} close={()=>setSide(false)}/>}
      {row&&<div class="wa-tools" role="navigation" aria-label="网页工具">
        <button onClick={()=>dialog('ai')}><Robot/>AI 自动化</button>
        <button aria-pressed={side} onClick={()=>setSide(!side)}><User/>核对客户</button>
        <button onClick={()=>go('enrich',{tab:'pending',account:row.code})}><Contacts/>待关联</button>
        <button onClick={()=>go('enrich',{tab:'coverage',account:row.code})}><Review/>归档核对</button>
        <button class="wa-manage" onClick={manage}><Users/>账号管理</button>
        <button aria-label="网页版设置" onClick={()=>dialog('settings')}><Settings/>网页设置</button>
      </div>}
    </div>
    {row&&<footer class="wa-foot">
      <span><Lock/> {ready?'网页已加载，请在网页内核对登录状态':'网页登录仅保存在本机'}</span>
      {connection?<span>{connection.phone&&<bdi>{connection.phone} · </bdi>}{paused(connection)?'请检查采集连接':limited(connection)?'当前只采集授权范围内的私聊':'按完整号码关联客户中心'}</span>:
        <span><CircleAlert/>当前未采集 · 网页登录不会启动采集</span>}
    </footer>}
    {modal==='ai'&&row&&<Modal wide title={'AI 自动化 · 助理 '+row.code} close={close}>
      <AiAutomation fixed initial={row.code} {...{go,openChat,refresh,revision}}/>
    </Modal>}
    {modal==='capture'&&row&&<Capture {...{row,connection,errors,close,notify,go,refresh}}/>}
    {modal==='settings'&&row&&<Modal title={'网页版设置 · 助理 '+row.code} close={close}>
      <p class="wa-tip">网页由 WhatsApp 提供，登录状态和网页缓存由 WebView2 保存在当前 Windows 用户目录，独立于加密资料库。返回会话会关闭网页并保留登录。</p>
      <p class="wa-tip">请在网页内退出登录或在手机上解除设备关联。清除本机网页登录不会删除已采集的消息，也不会停止后台采集。</p>
      <div class="form-actions">
        {identity&&<button class="btn" onClick={()=>{close();open()}}><RotateCcw/>重新加载</button>}
        <button class="btn" onClick={()=>setModal('forget')}>清除网页登录</button>
      </div>
    </Modal>}
    {modal==='forget'&&row&&<Modal title="清除网页登录" close={close}>
      <p>将清除助理 {row.code} 在本机的网页登录和缓存。下次需要重新扫码，未发送的网页草稿可能丢失。</p>
      <div class="form-actions"><button class="btn" onClick={close}>取消</button><button class="btn primary" onClick={forget}>确认清除</button></div>
    </Modal>}
  </section>
}

export function WebSwitch({open}) {
  return <div class="wa-switch">
    <strong><Messages/>会话记录</strong>
    <button onClick={open}><Monitor/>WhatsApp 网页版</button>
  </div>
}
