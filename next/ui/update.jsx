import { useEffect, useRef, useState } from 'preact/hooks'
import { call, trial } from './api.js'
import { version } from './package.json'
import { checkPackage, packageInfo } from './integrity.js'

function size(bytes) {
  const mib = bytes / 1048576
  return mib >= 1 ? mib.toFixed(1)+' MiB' : Math.ceil(bytes/1024)+' KiB'
}

export function VersionInfo({notify,demo}) {
  const [file, setFile] = useState(null)
  const [manifest, setManifest] = useState(null)
  const [read, setRead] = useState(0)
  const [result, setResult] = useState(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const current = useRef(null)
  const info = file && packageInfo(file.name,version)

  useEffect(()=>()=>current.current?.abort(), [])

  function select(set, event) {
    set(event.currentTarget.files[0] || null)
    setResult(null)
    setError('')
    setRead(0)
  }
  function cancel() {
    current.current?.abort()
    current.current = null
    setBusy(false)
    setError('已取消校验，可随时重新开始。')
  }
  async function verify() {
    if (current.current) return
    const job = current.current = new AbortController()
    setBusy(true)
    setRead(0)
    setResult(null)
    setError('')
    try {
      const report = await checkPackage(file, manifest, job.signal, setRead)
      if (job.signal.aborted) return
      setResult(report)
      notify?.(report.matches ? '文件内容与清单一致' : '更新包校验失败')
    } catch (e) {
      if (!job.signal.aborted) setError(e instanceof DOMException ? '文件读取失败，请重新选择。' : e.message)
    } finally {
      if (current.current === job && !job.signal.aborted) {
        current.current = null
        setBusy(false)
      }
    }
  }
  return <section class="version-check">
    <style>{'.version-check code{display:block;overflow-wrap:anywhere;font-size:12px;padding-block:4px}.version-check progress{width:100%;accent-color:var(--signal)}.version-check input[type=file]{max-width:100%;font-size:13px}.version-check h3{margin-top:12px}'}</style>
    <h3>WS Nexus · {version}</h3>
    {!demo&&!trial&&window.chrome?.webview&&<OnlineUpdate/>}
    <h3>校验本机文件</h3>
    <div class="form-grid">
      <label>更新包（ZIP）<input type="file" accept=".zip" disabled={busy} onChange={e=>select(setFile,e)}/></label>
      <label>校验清单（SHA256.txt）<input type="file" accept=".txt" disabled={busy} onChange={e=>select(setManifest,e)}/></label>
    </div>
    {info&&<p class={info.warning?'attention':''} role="status">
      {info.version&&<strong>所选版本 {info.version}　</strong>}
      {info.warning||(info.newer?'有较新的 Windows x64 版本，请先校验。':'与目前使用的版本相同。')}
    </p>}
    <p>请从可信发布渠道获取对应版本的校验清单。摘要一致仅说明文件内容与清单相符，不验证数字签名或发布者身份。</p>
    {busy && <div role="status">
      <progress value={read} max={file.size||1} aria-label="校验进度"/>
      <small>{Math.floor(read*100/(file.size||1))}% · {size(read)} / {size(file.size)}</small>
    </div>}
    {error && <p class="attention" role="alert">{error}</p>}
    {result && <div role="status">
      <strong class={result.matches?'':'attention'}>{result.matches?'摘要一致':'摘要不一致，请勿使用该文件。'}</strong>
      {result.matches&&info?.newer&&<p>先在「数据中心」备份并退出旧版。将新包完整解压到新文件夹，查看「先读我」，按该版本的安装说明操作。</p>}
      <p>清单 SHA-256<code>{result.expected}</code></p>
      <p>文件 SHA-256<code>{result.actual}</code></p>
    </div>}
    <div class="toolbar">
      {busy?<button type="button" class="btn" onClick={cancel}>取消校验</button>:
        <button type="button" class="btn primary" disabled={!file||!manifest} onClick={verify}>校验更新包</button>}
    </div>
  </section>
}

// No automatic network access. The desktop verifies the signed manifest first
// and starts downloading only on the second, explicit action.
function OnlineUpdate(){
  const current=useRef(null), secret=useRef(null)
  const [result,show]=useState(null)
  const [error,fail]=useState('')
  const busy=['checking','downloading'].includes(result?.state)
  const stop=ticket=>call('update.stop',{ticket}).catch(()=>{})
  function release(){
    const job=current.current
    current.current=null
    if(job?.ticket)stop(job.ticket)
    if(secret.current)secret.current.value=''
  }
  useEffect(()=>release,[])
  async function start(download){
    if(busy)return
    const job=download?current.current:{ticket:''}
    if(!job)return
    current.current=job
    fail('')
    show(download?{...result,state:'downloading',bytes:0}:{state:'checking'})
    try {
      const token=secret.current.value.trim()
      const reply=await call(download?'update.download':'update.check',
        {ticket:job.ticket,digest:result?.digest,confirmed:true,token})
      if(current.current!==job){stop(reply.ticket);return}
      job.ticket=reply.ticket
      while(current.current===job){
        const next=await call('update.poll',{ticket:job.ticket})
        if(current.current!==job)return
        if(next.state==='saved'||next.state==='checked'){
          show(next)
          if(!next.newer)release()
          return
        }
        if(next.state==='downloading')show({...result,...next})
        await new Promise(resolve=>setTimeout(resolve,350))
      }
    }catch(e){
      if(current.current===job){fail(e.message);show(null);release()}
    }
  }
  return <section class="online-version">
    <h3>Windows x64 · 签名更新</h3>
    <p>仅在点击后访问 GitHub 上的 vincent12233/WS-Nexus-Next。先核验发布者签名，下载后核对整个压缩包。不会安装或启动程序。</p>
    <label class="field">GitHub 仅读令牌（公开发行版留空）
      <input type="password" autoComplete="off" ref={secret} maxLength={512} disabled={busy||result?.newer}
        placeholder="仅用于本次检查和下载，离开此页即清除"/>
    </label>
    {error&&<p class="attention" role="alert">{error}</p>}
    {result&&<div role="status">
      {result.state==='checking'?<p>正在检查正式版和签名…</p>:
        result.state==='downloading'?<>
          <p>正在下载并校验 · {size(result.bytes)} / {size(result.size)}</p>
          <progress aria-label="下载进度" value={result.bytes} max={result.size}/>
        </>:result.state==='saved'?<>
          <strong>安装包已通过签名清单和文件校验</strong>
          <code>{result.path}</code>
          <p>先在数据中心备份并退出工作台，再解压到新文件夹，按照随包说明安装。</p>
        </>:<>
          <strong>{result.newer?'有新版本':'当前无需升级'} · {result.version}</strong>
          <p>{result.filename} · {size(result.size)} · 发布者签名已核验</p>
          <code>{result.digest}</code>
        </>}
    </div>}
    <div class="toolbar">
      {(busy||result?.newer)&&<button type="button" class="btn" onClick={()=>{release();show(null);fail('')}}>
        {busy?'取消':'断开更新源'}</button>}
      {!busy&&(result?.newer?
        <button type="button" class="btn primary" onClick={()=>start(true)}>确认下载到本机</button>:
        <button type="button" class="btn" onClick={()=>start(false)}>检查 GitHub 正式版</button>)}
    </div>
  </section>
}
