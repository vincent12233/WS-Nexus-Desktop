import { useEffect, useState } from 'preact/hooks'
import { Lock, ArrowRight, Monitor, Phone, Radio } from './icons.js'
import { FirstRestore } from './maintenance.jsx'
import { call, lockSession, trial } from './api.js'

export function Brand() {
  return <div class="brand">
    <svg viewBox="0 0 32 24" aria-hidden="true">
      <path fill="var(--warm)" d="M16 23 25 1H32L23 23Z"/>
      <path fill="var(--lilac)" d="M9 1H16L23 23H16Z"/>
      <path fill="white" d="M0 23 9 1H16L7 23Z"/>
    </svg><span>WS Nexus</span>
  </div>
}

export function Entry({initial,open, dark,toggle}) {
  const [status,setStatus]=useState(initial)
  const background=status?.background
  const exists=background||status?.exists
  const [error, setError] = useState('')
  const [recovering,recover]=useState(false)
  const [restored,finish]=useState(false)
  const [busy, setBusy] = useState(false)
  useEffect(()=>{
    if(trial||initial)return
    call('session.status').then(setStatus).catch(e=>setError(e.message))
  },[])
  useEffect(()=>{
    if(!background||busy)return
    let active=true,pending=false
    async function check(){
      if(pending||document.hidden)return
      pending=true
      try {
        const next=await call('session.status')
        if(active&&!next.background)setStatus({...next,stopped:true})
      } catch {
        if(active)setError('暂时无法核对后台接收状态。')
      } finally { pending=false }
    }
    const timer=setInterval(check,5000)
    document.addEventListener('visibilitychange',check)
    return ()=>{active=false;clearInterval(timer);document.removeEventListener('visibilitychange',check)}
  },[background,busy])
  async function enter(e) {
    e.preventDefault()
    const element=e.currentTarget
    const demo = element.tagName === 'BUTTON'
    if (busy || !trial&&!status || demo&&background) return
    const empty = demo && element.value==='empty'
    const form = !demo && new FormData(element)
    if (!demo && !exists && form.get('password') !== form.get('confirm')) {
      setError('两次输入的密码不一致。')
      return
    }
    setBusy(true)
    setError('')
    try {
      const action = demo ? 'demo' : exists ? 'unlock' : 'create'
      const session = await call('session.'+action, demo ? {empty} : {password:form.get('password')})
      try { await open({...session,empty}) }
      catch (problem) { setStatus(await lockSession()); throw problem }
    } catch (problem) {
      if(background)element.reset()
      setError(background?'无法解锁，请检查资料库密码后重试。':problem.message)
      setBusy(false)
    }
  }
  if(recovering)return <FirstRestore dark={dark} close={async created=>{
    try {
      setStatus(await call('session.status'));finish(!!created);setError('')
    } catch(e) {setError(e.message)}
    recover(false)
  }}/>
  return <div class={'shell entry'+(dark?' dark':'')}>
    <section>
      <header><Brand/><button class="entry-theme" type="button" onClick={toggle}>{dark?"浅色":"深色"}</button><span><Lock/>{trial?'云端试用':'本机加密'}</span></header>
      <form onSubmit={enter} autoComplete="off">
        {trial?<><h1>试用工作台</h1>
          <p>用示例客户体验跟进和业务登记，或从空白工作区开始，试试独立手机号登记。</p>
          <div class="trial-notice"><strong>仅使用虚构资料</strong><br/>操作和文件在云端临时处理。刷新、退出或闲置 30 分钟后清空。不会连接真实账号。</div>
          {error&&<p role="alert" class="attention">{error}</p>}
          <button type="button" class="btn primary" onClick={enter} disabled={busy}><Monitor/>{busy?'正在打开…':'打开示例工作区'}</button>
          <button type="button" class="btn" value="empty" onClick={enter} disabled={busy}>从空白工作区开始<ArrowRight/></button>
          {!busy&&<a class="btn" style="text-decoration:none" href="/phone"><Phone/>用手机离线整理</a>}
          <p class="footnote">手机页可在本机加密保存号码清单和私聊。<br/>完整资料库请使用桌面版。</p>
        </>:<>
        <h1>{!status ? '本地工作区' : exists ? '解锁工作区' : '创建本机资料库'}</h1>
        {status && <>
          {background?<p class="entry-receiving" role="status"><Radio/>已锁定，后台接收继续运行。</p>:
          status.stopped&&exists?<p role="status">后台接收已停止，请解锁后检查授权和连接。</p>:
          <p>{restored?'已从备份创建新库。请输入新密码解锁，账号和自动接收已暂停。':exists ? '请输入本机资料库密码。旧格式资料库会先保存加密副本，再升级。' : '从空白资料库开始，旧版数据保持原样。请保管好密码，丢失后无法找回。'}</p>}
          <label>资料库密码<input name="password" type="password" placeholder={exists?'请输入密码':'至少 8 个字符'} autoFocus required minLength={8} maxLength={256}/></label>
          {!exists && <label>确认密码<input name="confirm" type="password" placeholder="再输入一次" required minLength={8} maxLength={256}/></label>}
        </>}
        {error && <p role="alert" class="attention">{error}</p>}
        {status && <>
          <button class="btn primary" disabled={busy}>{busy?'正在打开…':exists?'解锁并进入':'创建并进入'}<ArrowRight/></button>
          {background?<p class="footnote">完全退出应用后，后台接收停止。</p>:<>
            <button class="btn" type="button" onClick={enter} disabled={busy}><Monitor/>打开示例工作区</button>
            {!exists && <button class="btn" type="button" disabled={busy} onClick={()=>recover(true)}>从备份创建<ArrowRight/></button>}
            <p class="footnote">本机应用数据目录 · WSNexus-Next<br/>示例独立运行，退出后清空。</p>
          </>}
        </>}
        </>}
      </form>
    </section>
  </div>
}
