import { useEffect, useState, useRef } from 'preact/hooks'
import { Page, Tabs, Modal, Empty, Pager, exportCsv, csvText, downloadFile } from './modules.jsx'
import { Files, Vault, Radio, Search, Lock, History, RotateCcw, UserPlus } from './icons.js'
import { call, trial } from './api.js'
import { ActiveConnections, DeviceImport } from './device.jsx'
import { fileData } from './customers.jsx'
import './maintenance.css'

const api = (name,args)=>call('maintenance.'+name,args)
const summary = {customers:'客户',accounts:'账号',threads:'助理会话',messages:'助理消息',rooms:'其他会话',roomMessages:'其他消息',pending:'未关联消息',reviews:'补档记录',events:'群事件',entries:'业务记录',tasks:'跟进',registry:'手机号登记',draftFiles:'附件草稿',duplicates:'重复行核对',draftCopies:'冲突草稿'}
const roles = {monitor:'监控号',assistant:'普通助理',support:'客服',vip:'VIP 群聊',third:'三方'}
const seatRole=role=>role==='support'||role==='vip'
const preferred=role=>seatRole(role)||role==='monitor'?'waha':'device'
const ranges = {monitor:'所有可用群组',assistant:'全部私聊，归档按本次授权',support:'仅客服群聊',vip:'仅 VIP 群聊',third:'仅三方会话'}
const kinds = {manual:'手动快照',auto:'自动快照',before:'恢复前保护副本',reset:'清空前副本'}
const categoryNames = {message:'消息',operation:'操作',group:'群组',system:'系统',connection:'连接',enriched:'补档',batch:'接收批次',request:'助手请求',rule:'规则执行',task:'跟进任务',ledger:'业务变更'}
const size = bytes=>bytes>1048576 ? (bytes/1048576).toFixed(2)+' MB' : Math.ceil(bytes/1024)+' KB'
const who = code=>code==null ? '工作区' : code || '监控号'
const error = text=><p role="alert" class="mt-error">{text}</p>
const accountName = row=>[row.nickname,row.binding!==row.code && row.binding,who(row.code)].filter(Boolean).join(' · ')
const status = row=>row.revision && !row.binding?'已撤权':!row.enabled?'已停用':row.scope==='none'?'暂停接收':'已启用'
function download(data,name) {
  const url=URL.createObjectURL(new Blob([JSON.stringify(data)],{type:'application/json'}))
  const a=document.createElement('a')
  a.href=url
  a.download='WS-Nexus-'+name+'-'+new Date().toISOString().slice(0,10)+'.json'
  document.body.appendChild(a)
  a.click()
  a.remove()
  setTimeout(()=>URL.revokeObjectURL(url),30000)
}

function useQuery({active,revision},name,args={}) {
  const [result,setResult]=useState()
  const key=JSON.stringify(args)
  useEffect(()=>{
    if (!active) return
    let live=true
    setResult(null)
    api(name,args).then(data=>{if (live) setResult(data)})
      .catch(e=>{if (live) setResult({error:e.message})})
    return ()=>{live=false}
  },[active,revision,name,key])
  return result
}
function useTask() {
  const [busy,setBusy]=useState(false)
  const [message,setMessage]=useState('')
  function run(callback) {
    if (busy) return
    setBusy(true)
    setMessage('')
    Promise.resolve().then(callback).catch(e=>setMessage(e.message)).finally(()=>setBusy(false))
  }
  return {run,busy,problem:message && error(message),reset:()=>setMessage('')}
}
function useFilter(defaults={}) {
  const [args,set]=useState({search:'',offset:0,...defaults})
  const apply=change=>set(old=>({...old,offset:0,...change}))
  return [args,apply]
}
function Find({args,apply,placeholder}) {
  return <label class="find"><Search/><input type="search" value={args.search} placeholder={placeholder}
    aria-label={placeholder} onInput={e=>apply({search:e.target.value})}/></label>
}
function Loading({data}) {
  return data?.error ? error(data.error) : <Empty>正在读取本机资料…</Empty>
}
function Grid({data,headers,row,args,apply,empty}) {
  if (!data || data.error) return <Loading data={data}/>
  return <>
    {data.rows.length ? <div class="module-table"><table>
      <thead><tr>{headers.map(label=><th key={label}>{label}</th>)}</tr></thead>
      <tbody>{data.rows.map(row)}</tbody>
    </table></div> : <Empty>{empty}</Empty>}
    {args && (args.offset>0 || data.total>50) && <Pager offset={args.offset} total={data.total}
      limit={50} onChange={offset=>apply({offset})}/>}
  </>
}

const maintenanceTabs=[['backups','加密备份'],['health','健康与档案'],['logs','操作记录'],['retention','私聊保留']]
const accountTabs=[['accounts','账号管理'],['excluded','排除范围'],['logs','日志与诊断']]
function useTab(target,tabs) {
  const [tab,change]=useState(tabs[0][0])
  useEffect(()=>{
    if (tabs.some(([t])=>target?.tab===t)) change(target.tab)
  },[target])
  return [tab,change]
}
export function Maintenance(props) {
  const [tab,change]=useTab(props.target,maintenanceTabs)
  return <Page title="数据维护" icon={Vault} class="mt" actions={<button class="btn" onClick={()=>props.go('governance')}>资料治理</button>}>
    <Tabs items={maintenanceTabs} value={tab} onChange={change}/>
    {tab==='backups' && <Backups {...props}/>}
    {tab==='health' && <Health {...props}/>}
    {tab==='logs' && <Logs {...props}/>}
    {tab==='retention' && <Retention {...props}/>}
  </Page>
}

function Backups(props) {
  const data=useQuery(props,'backups')
  const [modal,show]=useState(null)
  const {busy,run,problem}=useTask()
  const {notify,refresh,demo}=props
  if (!data || data.error) return <Loading data={data}/>
  return <div class="module-split">
    <section>
      <div class="toolbar">
        <button class="btn primary" disabled={busy || data.unavailable} onClick={()=>run(async()=>{
          await api('backup')
          notify('已生成快照并通过校验')
          await refresh()
        })}><Lock/>{busy?'正在备份…':'立即备份'}</button>
        {!demo && <>
          <button class="btn" onClick={()=>show({type:'directory'})}>备份目录</button>
          <button class="btn" onClick={()=>show({type:'export'})}>导出换机包</button>
          <button class="btn" onClick={()=>show({type:'import'})}>从换机包恢复</button>
        </>}
      </div>
      <p class="mt-hint">{data.memory?'体验快照仅在本次工作区有效，锁定后清空。':
        data.unavailable?'':<>备份位置 · <code>{data.directory}</code></>} 恢复前会自动保存当前数据。</p>
      {!demo&&<p class="mt-hint">在新电脑上恢复大库，可复制原名不变的 .wsbackup 快照。首次启动选「从备份创建」，使用备份时的资料库密码。</p>}
      {problem}
      {data.unavailable ? error('当前备份目录不可用。原有副本保留，请检查权限或切换目录。') :
      <Grid data={data} headers={['时间','来源','容量','校验标识','操作']} empty="还没有快照。先备份当前工作区。"
        row={r=><tr key={r.id}><td>{r.stamp}</td><td>{kinds[r.kind]}</td><td>{r.size?size(r.size):'内存'}</td>
          <td><code title={r.digest}>{r.digest.slice(0,10)}</code></td><td><div class="mt-actions">
            {!data.memory && <button class="link" onClick={()=>show({type:'verify',id:r.id,label:kinds[r.kind]+' · '+r.stamp})}>仅校验</button>}
            <button class="link" onClick={()=>show({type:'local',id:r.id,stamp:r.stamp})}>校验与预览</button>
          </div></td></tr>}/>}
    </section>
    <Schedule {...props} data={data} security={()=>show({type:"password"})} startMaintenance={()=>show({type:"reset"})}/>
    {['directory','password'].includes(modal?.type) ? <LocalSettings {...props} data={data} mode={modal.type} close={()=>show(null)}/> :
     modal?.type==='verify' ? <VerifyCopy item={modal} close={()=>show(null)}/> :
     modal?.type==='reset' ? <EnterReset {...props} close={()=>show(null)}/> : modal && <Transfer {...props} modal={modal} close={()=>show(null)}/>}
  </div>
}
function Schedule({data,notify,refresh,demo,startMaintenance,security}) {
  const [minutes,interval]=useState(data.minutes)
  const [copies,setCopies]=useState(data.copies)
  const {busy,run,problem}=useTask()
  const due=(data.last+data.minutes*60)*1000
  const changed=minutes!==data.minutes || Number(copies)!==data.copies
  const retry=()=>run(async()=>{
    const result=await api('tick')
    notify(result.created?'已生成自动快照':result.busy?'另一个窗口正在备份':'当前计划无需重复备份')
    await refresh()
  })
  return <aside class="module-side">
    <h2>自动备份</h2>
    <div class="mt-stack">
      <p class="mt-hint">
        {data.last>0 && <>上次自动备份 · {new Date(data.last*1000).toLocaleString()}<br/></>}
        {!data.minutes?'当前计划已关闭':data.unavailable?'请先修复备份目录':due>Date.now()?
          <>下次最早 · {new Date(due).toLocaleString()}</>:
          <>等待执行 <button class="link" disabled={busy || changed} onClick={retry}>立即执行已保存的计划</button></>}
      </p>
      <label class="field">间隔<select value={minutes} onChange={e=>interval(Number(e.target.value))}>
        {[[0,'关闭'],[15,'15 分钟'],[60,'1 小时'],[360,'6 小时'],[1440,'24 小时']].map(([value,label])=>
          <option key={value} value={value}>{label}</option>)}
      </select></label>
      <label class="field">保留最近的自动快照（1 至 30 份）<input type="number" min={1} max={30} value={copies}
        onInput={e=>setCopies(e.target.value)}/></label>
      <p class="mt-hint">应用运行且工作区解锁时执行。轮替时会保留手动快照和恢复前保护副本。</p>
      {problem}
      <button class="btn" disabled={busy || !changed || !copies} onClick={()=>run(async()=>{
        await api('schedule',{minutes,copies:Number(copies)})
        notify('自动备份设置已保存')
        await refresh()
      })}>保存设置</button>
      <label class="field">当前工作区编号<code>{data.origin}</code></label>
      {!demo && <button class="btn" onClick={security}>{data.protectedReset?'管理维护密码':'设置维护密码'}</button>}
      {!demo && <button class="btn mt-danger" onClick={startMaintenance}>{resetLabel}</button>}
    </div>
  </aside>
}
function EnterReset({lock,close}) {
  const {busy,run,problem}=useTask()
  const start=()=>run(async()=>{
    await api('prepareReset')
    await lock({maintenance:true})
  })
  return <Modal title="进入资料库维护" close={()=>{if (!busy) close()}}>
    <div class="mt-stack">
      <p>将保存草稿、锁定工作区并暂停本机同步。接下来需重新输入资料库密码并核对清空范围。此步骤不会清空资料。</p>
      {problem}
      <div class="form-actions">
        <button class="btn" disabled={busy} onClick={close}>取消</button>
        <button class="btn primary" disabled={busy} onClick={start}>进入维护</button>
      </div>
    </div>
  </Modal>
}
function Transfer({modal,close,lock,notify,refresh,demo}) {
  const [password,setPassword]=useState('')
  const [again,repeat]=useState('')
  const [file,setFile]=useState()
  const [digest,setDigest]=useState('')
  const [plan,preview]=useState()
  const [confirm,setConfirm]=useState('')
  const [saved,save]=useState('')
  const {busy,run,problem}=useTask()
  const exporting=modal.type==='export'
  const local=modal.type==='local'
  const inspect=()=>run(async()=>{
    let source={id:modal.id}
    if (!local) {
      source={password,digest:digest.trim(),data:await readTransfer(file)}
    }
    const result=await api('preview',source)
    preview({...result,source})
    setPassword('')
  })
  useEffect(()=>{if (local) inspect()},[])
  const title=exporting?'导出加密换机包':local?'恢复预览 · '+modal.stamp:'从加密换机包恢复'
  const submit=()=>run(async()=>{
    if (password!==again) throw new Error('两次口令不同。')
    const result=await api('export',{password})
    download({format:'ws-nexus-transfer-1',data:result.data},'加密换机包')
    save(result.digest)
    setPassword('')
    repeat('')
  })
  const restore=()=>run(async()=>{
    await api('restore',{...plan.source,preview:plan.preview,confirm})
    close()
    if (demo) await refresh()
    else await lock({flush:false,disconnect:true})
    notify('已恢复并保存回退副本。所有账号和后台接收均已暂停。')
  })
  return <Modal title={title} close={()=>{if (!busy) close()}} wide={!!plan}>
    <div class="mt-stack">
      {saved ? <>
        <p>请确认已保存换机包。将以下 SHA-256 单独记录在安全位置，在目标设备导入时核对。</p>
        <textarea aria-label="换机包 SHA-256" readOnly value={saved} onFocus={e=>e.target.select()}/>
        <button class="btn" onClick={close}>完成</button>
      </> : plan ? <>
        <div class="mt-hint">来源 <code>{plan.origin}</code><br/>当前 <code>{plan.target}</code></div>
        {plan.version!==plan.current && <p class="mt-error">这是 v{plan.version} 备份。恢复后继续使用 v{plan.current}。{plan.version<4&&((plan.version<3?'附件草稿、重复行核对、':'')+'冲突草稿及连续接收记录将清空。')}可从本次保护副本回退。</p>}
        <div class="mt-compare">{Object.entries(summary).map(([key,label])=>
          <div key={key}>{label}<strong>{plan.before[key]} → {plan.preserveRegistry && key==='registry'?'保留':plan.after[key]}</strong></div>)}</div>
        <p class="mt-error">{plan.preserveRegistry?'将恢复客户业务资料，保留当前独立手机号登记':'将替换当前数据，包括独立手机号登记'}并停用账号、后台任务及接收授权，清除已核对的设备归属。保留本机工作区编号、登录密码和自动备份设置。可从保护副本回退。{!demo && '恢复后需重新解锁。'}</p>
        <label class="field">核对目标后输入「恢复当前工作区」<input key="restore-confirm" maxLength={24} value={confirm} onInput={e=>setConfirm(e.target.value)}/></label>
        <div class="form-actions">
          <button class="btn" disabled={busy} onClick={close}>取消</button>
          <button class="btn primary" disabled={busy || confirm!=='恢复当前工作区'} onClick={restore}>{busy?'恢复中…':'备份并恢复'}</button>
        </div>
      </> : local ? busy && <p>正在验证快照完整性…</p> : <>
        <p class="mt-hint">{exporting?'为换机包设置独立口令。包含整个工作区，原库最多 32 MB。请同时保存独立校验摘要。':'选择从另一工作区导出的加密 JSON 文件，输入从来源设备单独取得的校验摘要。'}</p>
        {!exporting && <>
          <label class="field">加密换机包<input type="file" accept=".json,application/json" onChange={e=>setFile(e.target.files[0])}/></label>
          <label class="field">来源 SHA-256<input value={digest} onInput={e=>setDigest(e.target.value)} maxLength={66}/></label>
        </>}
        <label class="field">换机口令（8 至 256 个字符）<input type="password" autoComplete="new-password" maxLength={256}
          value={password} onInput={e=>setPassword(e.target.value)}/></label>
        {exporting && <label class="field">再次输入口令<input type="password" autoComplete="new-password" maxLength={256}
          value={again} onInput={e=>repeat(e.target.value)}/></label>}
        <button class="btn primary" disabled={busy || password.length<8 || (!exporting && (!file || !digest))}
          onClick={exporting?submit:inspect}>{busy?'正在处理…':exporting?'生成并另存':'校验与预览'}</button>
      </>}
      {problem}
    </div>
  </Modal>
}

function VerifyCopy({item,close}) {
  const [result,show]=useState()
  const [issue,fail]=useState('')
  const {id,original,label}=item
  useEffect(()=>{
    let active=true,timer
    async function read(request) {
      try {
        const data=await api('verifyBackup',request)
        if (!active) return
        if (data.ticket) timer=setTimeout(()=>read(data),300)
        else show(data)
      } catch (e) { if (active) fail(e.message) }
    }
    read({id,original})
    return ()=>{active=false;clearTimeout(timer)}
  },[item])
  const identity=result?.version===1?'v1 无工作区编号，无法确认归属':'工作区编号一致'
  return <Modal title="只读校验" close={close}>
    <section class="mt-stack mt-verify">
      <p>{label}</p>
      {issue ? error(issue) : !result ? <p role="status">正在检查文件、资料库结构和数据关系。锁定工作区将停止校验。</p> :
        <>
          <div class="mt-verified" role="status">
            <strong>完整性校验通过 · v{result.version}</strong>
            <small>{result.stamp} · {identity}</small>
            <p>已用当前密码解锁并检查结构、数据页和外键。{original?'此副本没有独立摘要，本次计算的摘要可留作日后比对。':'文件摘要与本机签名记录一致。'}</p>
          </div>
          <div>SHA-256<code>{result.digest}</code></div>
        </>}
      <p class="mt-hint">此次检查不执行恢复，不修改当前数据和备份。{original&&'请保留原件，使用对应旧版在独立目录打开副本。'}</p>
      <div class="form-actions">
        <button class="btn" onClick={close}>返回</button>
        {result&&<button class="btn primary" onClick={()=>download({副本:label,校验时间:result.stamp,格式:result.version,
          归属:identity,完整性:'通过',摘要比对:original?'无原始摘要':'与本机签名记录一致',SHA256:result.digest},'副本校验')}>保存校验结果</button>}
      </div>
    </section>
  </Modal>
}

function UpgradeSummary({report,close}) {
  const [selected,select]=useState(null)
  return <Modal title="资料库升级记录" close={close} wide>
    <div class="mt-stack">
      <p>{report.首次安装时间} · {report.操作}
        {report.原版本>0 && ' · 原格式 v'+report.原版本} · 当前格式 v{report.当前版本}</p>
      <p>结构检查{report.存储结构检查} · 外键异常 {report.外键异常} · {report.表数量} 张表 · {report.索引数量} 个索引</p>
      <Grid data={{rows:report.副本清单}} headers={['升级前格式','文件尾号','修改时间','容量','操作']}
        empty="本机资料库目录中没有找到旧版副本。"
        row={item=><tr key={item.标识}><td>v{item.版本}</td><td><code>{item.文件尾号}</code></td><td>{item.修改时间}</td><td>{size(item.容量)}</td>
          <td><button class="link" onClick={()=>select({original:item.标识,label:'升级前副本 · v'+item.版本+' · '+item.文件尾号+' · '+item.修改时间})}>仅校验</button></td></tr>}/>
      {selected&&<VerifyCopy item={selected} close={()=>select(null)}/>}
      <p class="mt-hint">{report.说明} 请保留原件，使用对应旧版在独立目录打开副本。</p>
      <div class="form-actions">
        <button class="btn" onClick={close}>关闭</button>
        <button class="btn primary" onClick={()=>download(report,'升级报告')}>保存升级报告</button>
      </div>
    </div>
  </Modal>
}

function Health(props) {
  const [args,apply]=useFilter()
  const [stamp,rerun]=useState(0)
  const [report,showReport]=useState(null)
  const data=useQuery(props,'health',{stamp})
  const {run,busy,problem}=useTask()
  const links=useQuery(props,'links',args)
  if (!data || data.error) return <Loading data={data}/>
  const ok=data.integrity && !data.missing && !data.stale
  return <>
    <div class="toolbar">
      <span class={'status'+(ok?'':' attention')}>{ok?'完整性检查通过':'发现异常，请保留原文件'}</span>
      <span class="mt-hint">{data.stamp} · 格式 v{data.version} · {size(data.bytes)}</span>
      <button class="btn" onClick={()=>rerun(stamp+1)}><RotateCcw/>重新检查</button>
      <button class="btn" onClick={()=>download(data,'资料库诊断')}>导出诊断</button>
      <button class="btn" disabled={busy} onClick={()=>run(async()=>download(await api('upgradeReport'),'升级报告'))}>下载升级报告</button>
      <button class="btn" disabled={busy} onClick={()=>run(async()=>download(await api('importReport'),'导入报告'))}>下载导入报告</button>
    </div>
    {report && props.active && <UpgradeSummary report={report} close={()=>showReport(null)}/>}
    {problem}
    <p class="mt-hint">结构校验{data.integrity?'通过':'失败'} · 外键异常 {data.missing} · 最近消息关联异常 {data.stale}　
      <button class="link" disabled={busy} onClick={()=>run(async()=>showReport(await api('upgradeReport')))}>查看升级前副本</button></p>
    {data.upgrades.map(item=><p key={item.current} class="mt-hint">{item.stamp} · {item.operation} · v{item.previous}{item.previous!==item.current?' → v'+item.current:''}{item.operation==='升级'?'　升级前的副本请用原版单独打开。':''}</p>)}
    <div class="mt-compare">{Object.entries(summary).map(([key,label])=>
      <div key={key}>{label}<strong>{data.summary[key]}</strong></div>)}</div>
    <div class="toolbar"><h2>档案链路</h2><Find args={args} apply={apply} placeholder="按姓名或号码查询"/>
      <button class="btn" onClick={()=>props.go('accounts')}>账号管理</button>
      <button class="btn" onClick={()=>props.go('enrich',{tab:'coverage'})}>采集覆盖诊断</button>
      <button class="btn" onClick={()=>props.go('assistant',{mode:'翻译'})}>翻译与模型设置</button>
      <button class="btn" onClick={()=>props.go('enrich',{tab:'pending'})}>查看待关联私聊</button></div>
    <Grid data={links} args={args} apply={apply} headers={['客户','号码','会话','群事件','业务','跟进','操作']} row={r=>
      <tr key={r.id}>
        <td>{r.name || '未命名'} {r.archived && <span class="status">已封存</span>}</td><td>{r.phone || '—'}</td>
        <td>{r.threads}</td>
        <td><button class="link" onClick={()=>props.go('groups',{tab:'events',customerId:r.id})}>{r.events}</button></td>
        <td><button class="link" onClick={()=>props.go('business',{customerId:r.id})}>{r.entries}</button></td>
        <td><button class="link" onClick={()=>props.go('tasks',{customerId:r.id})}>{r.tasks}</button></td>
        <td><div class="mt-actions">
          <button class="link" onClick={()=>props.go('customers',{customerId:r.id})}>客户档案</button>
          {r.threadId>0 && <button class="link" onClick={()=>props.openChat(r.threadId)}>最近会话</button>}
        </div></td>
      </tr>}/>
  </>
}

const related = {customerId:'客户',threadId:'会话',entryId:'业务记录',taskId:'跟进任务',batchId:'接收批次',requestId:'助手请求',ruleId:'自动规则'}
const logSource = r=>categoryNames[r.category] || r.category
const logAccount = r=>who(r.account)+(r.generation==null?'':r.generation===0?' · 初始绑定':' · 第 '+r.generation+' 代')
function LogDetail({row:r,go,openChat,close}) {
  const visit=(page,target)=>{close();go(page,target)}
  return <Modal title={logSource(r)+' #'+r.id+' · '+r.verb} close={close}>
    <div class="mt-stack mt-log-detail">
      <p>{r.stamp || '未记录时间'} · {logAccount(r)} · <strong>{r.result}</strong></p>
      <p>{r.detail}</p>
      {r.kind==='batch' && <>
        <p>尝试 {r.attempts} 次<br/>覆盖开始 {r.started || '未记录'}<br/>覆盖结束 {r.ended || '未记录'}</p>
        <code>SHA-256 {r.digest}</code>
      </>}
      <div class="mt-actions">
        {!!r.threadId && <button class="btn" onClick={()=>{close();openChat(r.threadId)}}>打开会话 #{r.threadId}</button>}
        {!!r.customerId && <button class="btn" onClick={()=>visit('customers',{customerId:r.customerId})}>{r.customer || '客户'} #{r.customerId}</button>}
        {!!r.taskId && <button class="btn" onClick={()=>visit('tasks',{taskId:r.taskId})}>跟进任务 #{r.taskId}</button>}
        {!!r.entryId && <button class="btn" onClick={()=>visit('business',{entryId:r.entryId})}>业务记录 #{r.entryId}</button>}
        {!!r.ruleId && <button class="btn" onClick={()=>visit('automation',{tab:'history',rule:r.ruleId})}>规则历史 #{r.ruleId}</button>}
        {r.kind==='batch' && <button class="btn" onClick={()=>visit('automation',{tab:'batches',account:r.account,generation:r.generation,search:r.digest})}>查看接收批次</button>}
        {r.account!=null && <button class="btn" onClick={()=>visit('accounts',{tab:'accounts',code:r.account})}>账号管理</button>}
      </div>
    </div>
  </Modal>
}

function Logs(props) {
  const defaults={account:props.selected??null,mode:'',from:'',to:'',category:'',result:'',verb:'',objectType:'customerId',objectNumber:'',search:''}
  const [args,apply]=useFilter(defaults)
  const [selected,show]=useState(null)
  useEffect(()=>{
    if(props.target?.tab==='logs') {
      const {category='',from='',to=''}=props.target
      apply({...defaults,search:'',category,from,to})
    }
  },[props.target])
  const {objectType,objectNumber,...filter}=args
  if (objectNumber) filter[objectType]=Number(objectNumber)
  const logs=useQuery(props,'logs',filter)
  const accounts=useQuery(props,'accounts')
  const job=useRef(null)
  const [progress,setProgress]=useState(null)
  const [failure,setFailure]=useState('')
  const cancel=()=>{job.current=null;setProgress(null)}
  useEffect(()=>{
    cancel();setFailure('')
    return ()=>{job.current=null}
  },[JSON.stringify(filter),props.active,props.revision])
  const headers=['时间','账号','来源','记录编号','操作','结果','详情','客户','客户编号','会话编号','业务编号','任务编号','规则编号','尝试次数','覆盖开始','覆盖结束','文件摘要','记录类别']
  const values=r=>[r.stamp,logAccount(r),logSource(r),r.id,r.verb,r.result,r.detail,r.customer,r.customerId || '',
    r.threadId || '',r.entryId || '',r.taskId || '',r.ruleId || '',r.attempts || '',r.started,r.ended,r.digest,
    ['batch','request','task'].includes(r.kind)?'运行状态快照':'操作历史']
  async function exportAll(){
    if(job.current)return
    const token=job.current={}
    const chunks=['\uFEFF',csvText([headers])]
    setFailure('');setProgress(0)
    try {
      let offset=0
      while(offset<logs.total){
        const {rows}=await api('logs',{...filter,offset,revision:logs.revision,export:true})
        if(job.current!==token)return
        if(!rows.length||offset+rows.length>logs.total)throw Error('记录数量有变动，请重新核对。')
        chunks.push('\r\n',csvText(rows.map(values)))
        offset+=rows.length
        setProgress(offset)
      }
      downloadFile('操作记录-筛选结果.csv',new Blob(chunks,{type:'text/csv;charset=utf-8'}))
    }catch(e){if(job.current===token)setFailure(e.message)}
    finally{if(job.current===token)cancel()}
  }
  return <>
    <div class="toolbar">
      {props.back && props.selected!=null && <button class="btn" onClick={props.back}>返回 {who(props.selected)}</button>}
      <Find args={args} apply={apply} placeholder="搜索操作、详情、客户或文件摘要"/>
      <select aria-label="记录类别" value={args.mode} onChange={e=>apply({mode:e.target.value,category:'',result:''})}>
        <option value="">全部本机记录</option><option value="audit">操作历史</option>
        <option value="snapshot">运行状态快照</option><option disabled>平台诊断日志 · 未接入</option>
      </select>
      <select aria-label="日志账号" value={args.account==null?'':':'+args.account}
        onChange={e=>apply({account:e.target.value?e.target.value.slice(1):null})}>
        <option value="">所有账号</option>
        {accounts?.rows?.map(r=><option key={r.code} value={':'+r.code}>{accountName(r)}</option>)}
      </select>
      <select aria-label="日志来源" value={args.category} onChange={e=>apply({category:e.target.value})}>
        <option value="">全部来源</option>
        {(logs?.categories || [args.category].filter(Boolean)).map(name=><option key={name} value={name}>{categoryNames[name] || name}</option>)}
      </select>
      <select aria-label="日志结果" value={args.result} onChange={e=>apply({result:e.target.value})}>
        <option value="">全部结果</option>
        {(logs?.results || [args.result].filter(Boolean)).map(result=><option key={result}>{result}</option>)}
      </select>
      <button class="btn" disabled={!logs?.rows?.length} onClick={()=>exportCsv('操作记录',headers,logs.rows.map(values))}>导出本页</button>
      {progress==null?<button class="btn" disabled={!logs?.total} onClick={exportAll}>导出筛选结果</button>:
        <button class="btn" aria-busy="true" onClick={cancel}>取消导出 · {progress}/{logs?.total}</button>}
    </div>
    {failure&&error(failure)}
    <div class="toolbar mt-log-options">
      <input aria-label="日志动作" type="search" value={args.verb} placeholder="操作名称" onInput={e=>apply({verb:e.target.value})}/>
      <select aria-label="关联类型" value={objectType} onChange={e=>apply({objectType:e.target.value})}>
        {Object.entries(related).map(([key,label])=><option key={key} value={key}>{label}</option>)}
      </select>
      <input aria-label="关联编号" type="number" min="1" value={objectNumber} placeholder="关联编号" onInput={e=>apply({objectNumber:e.target.value})}/>
      <input aria-label="起始日期" type="date" value={args.from} onInput={e=>apply({from:e.target.value})}/>
      <span>至</span>
      <input aria-label="结束日期" type="date" value={args.to} onInput={e=>apply({to:e.target.value})}/>
      <button class="btn" onClick={()=>apply(defaults)}>重置筛选</button>
    </div>
    <p class="mt-hint">{args.mode==='audit'?'操作历史保留当时的变更和规则执行记录。':'接收批次、助手请求和任务显示本机最新状态。'}导出的 CSV 含明文资料，请妥善保管。{logs?.total!=null && ' 共 '+logs.total+' 条'}</p>
    {accounts?.error && error(accounts.error)}
    <Grid data={logs} headers={['时间与账号','来源','操作','结果','摘要','定位']} args={args} apply={apply}
      empty="未找到符合条件的操作记录" row={r=><tr key={r.kind+'-'+r.id}>
      <td>{r.stamp || '未记录时间'}<small>{logAccount(r)}</small></td>
      <td>{logSource(r)}<small>#{r.id}</small></td>
      <td>{r.verb}</td>
      <td><span class={/失败|异常|拒绝/.test(r.result)?'status attention':'status'}>{r.result}</span></td>
      <td class="mt-detail"><div class="mt-log-summary">{r.customer && r.customer+' · '}{r.detail}</div></td>
      <td><button class="link" onClick={()=>show(r)}>详情</button></td>
    </tr>}/>
    {selected && <LogDetail {...props} row={selected} close={()=>show(null)}/>}
  </>
}

function Retention(props) {
  const [args,apply]=useFilter({account:'',cutoff:''})
  const [plan,preview]=useState(null)
  const [confirm,ask]=useState(null)
  const accounts=useQuery(props,'accounts',{includeDeleted:true})
  const {run,busy,problem,reset}=useTask()
  const choose=change=>{apply(change);preview(null);reset()}
  const inspect=({offset=0}={})=>run(async()=>{
    const result=await api('retention',{...args,offset})
    apply({offset})
    preview(result)
  })
  const clear=()=>run(async()=>{
    const result=await api('clear',{...args,confirm,token:plan.token})
    ask(null)
    preview(null)
    props.notify('已清理 '+result.messages+' 条原文和译文')
    await props.refresh()
  })
  if (!accounts || accounts.error) return <Loading data={accounts}/>
  return <>
    <p class="mt-hint">私聊默认长期保留。请选择已停用或删除的助理，按 UTC 零点预览。带补档或业务证据、助手记录、附件、标记、未读或草稿的会话受保护。未关联的私聊会保留。</p>
    <div class="toolbar">
      <select aria-label="已停用或删除的普通助理" value={args.account} onChange={e=>choose({account:e.target.value})}>
        <option value="">选择已停用或删除的普通助理</option>
        {accounts.rows.filter(r=>r.role==='assistant' && !r.enabled).map(r=><option key={r.code} value={r.code}>{accountName(r)}{r.deleted?' · 已删除':''}</option>)}
      </select>
      <label>截止日（UTC） <input type="date" value={args.cutoff} max={new Date().toISOString().slice(0,10)} onInput={e=>choose({cutoff:e.target.value})}/></label>
      <button class="btn primary" disabled={!args.account || !args.cutoff || busy} onClick={()=>inspect()}>预览清理范围</button>
      <button class="link" onClick={()=>props.go('accounts')}>管理账号</button>
    </div>
    {confirm===null && problem}
    {plan && <>
      <div class="toolbar">
        <span class="status">可清理 {plan.counts.eligible} 个会话 · {plan.counts.messages} 条</span>
        <span class="status attention">保护 {plan.counts.total-plan.counts.eligible} 个会话</span>
        <button class="btn" disabled={!plan.counts.messages || busy} onClick={()=>ask('')}>申请清理</button>
      </div>
      <Grid data={{rows:plan.rows,total:plan.counts.total}} args={args} apply={inspect} headers={['客户','最近消息（本机时间）','消息条数','处理范围']}
        row={r=><tr key={r.id}><td>{r.name}</td><td>{r.stamp}</td><td>{r.messages}</td><td>{r.reason || '可清理'}</td></tr>}/>
    </>}
    {confirm!==null && <Modal title="确认清理私聊原文" close={()=>{if (!busy) ask(null)}}>
      <div class="mt-stack">
        <p class="mt-error">将清除 {args.account} 在 {args.cutoff} UTC 前全部可清理会话的 {plan.counts.messages} 条原文和译文，包括其他页。保留业务索引、消息编号、备份和外部副本。操作无法直接撤销。</p>
        <label class="field">请输入「清理聊天原文」<input value={confirm} onInput={e=>ask(e.target.value)}/></label>
        {problem}
        <button class="btn primary" disabled={busy || confirm!=='清理聊天原文'} onClick={clear}>确认清理</button>
      </div>
    </Modal>}
  </>
}

export function Accounts(props) {
  const [tab,change]=useTab(props.target,accountTabs)
  const [selected,select]=useState(null)
  const [filters,filter]=useState({role:'',state:'',search:''})
  useEffect(()=>{
    select(props.target?.code??null)
    if (props.target?.role in roles || props.target?.code!=null)
      filter({role:props.target.role in roles?props.target.role:'',state:'',search:''})
  },[props.target])
  return <Page class="mt" title="账号与接收" icon={Radio}
    actions={<button class="btn" onClick={()=>props.go('maintenance',{tab:'health'})}>工作区诊断</button>}>
    <Tabs items={accountTabs} value={tab} onChange={key=>{select(null);change(key)}}/>
    {tab==='accounts' && <AccountRows {...props} filters={filters} filter={filter} selected={selected}
      log={code=>{select(code);change('logs')}}/>}
    {tab==='excluded' && <Excluded {...props}/>}
    {tab==='logs' && <Logs {...props} key={selected} selected={selected} back={()=>change('accounts')}/>}
  </Page>
}

function AccountRows(props) {
  const {filters,filter,log,selected,refresh,notify}=props
  const accounts=useQuery(props,'accounts')
  const [device,setDevice]=useState(null)
  const [pendingPairings,setPendingPairings]=useState([])
  const opened=useRef(null)
  useEffect(()=>{
    const target=props.target
    if(!props.active||props.demo||trial||!target?.connect||opened.current===target||!accounts?.rows)return
    opened.current=target
    const row=accounts.rows.find(r=>r.code===target.code&&r.role===target.role&&seatRole(r.role))
    if(!row?.binding||!row.enabled||row.scope!=='all')notify('请先绑定并启用群聊账号，授权接收范围。')
    else if(!props.connections.rows.some(r=>r.account===row.code))setDevice(row)
  },[props.active,props.target,accounts])
  useEffect(()=>{if(!props.active)setDevice(null)},[props.active])
  const [modal,show]=useState(null)
  const {run,busy,problem}=useTask()
  if (!accounts || accounts.error) return <Loading data={accounts}/>
  const change=delta=>filter({...filters,...delta})
  const filtered=accounts.rows.filter(row=>
    (!filters.role || row.role===filters.role) && (!filters.state || status(row)===filters.state)
    && (accountName(row)+' '+(row.phoneTail||'')).toLowerCase().includes(filters.search.trim().toLowerCase()))
  const update=(row,operation,message)=>run(async()=>{
    await api('account',{code:row.code,role:row.role,revision:row.revision,operation})
    notify(message)
    await refresh()
  })
  return <>
    <div class="toolbar">
      <Find args={filters} apply={change} placeholder="编号、名称或号码尾数"/>
      <select aria-label="账号类别" value={filters.role} onChange={e=>change({role:e.target.value})}>
        <option value="">全部类别</option>
        {Object.entries(roles).map(([k,label])=><option value={k} key={k}>{label}</option>)}
      </select>
      <select aria-label="启用状态" value={filters.state} onChange={e=>change({state:e.target.value})}>
        <option value="">全部状态</option>
        {['已启用','暂停接收','已停用','已撤权'].map(state=><option key={state}>{state}</option>)}
      </select>
      <button class="btn" onClick={()=>props.go('enrich',{tab:'import'})}>导入私聊</button>
      <button class="btn primary" disabled={busy} onClick={()=>show({operation:'bind',defaultRole:filters.role})}><UserPlus/>新增账号</button>
    </div>
    <p class="mt-hint">{props.demo||trial?'示例工作区不连接设备。':'普通助理接收私聊，客服和 VIP 逐群授权，监控号单独同步群组。可选择手机直连或本机 WAHA。发送须逐条确认。锁定后仅保留已开启的后台接收，助理可在客户会话内重新授权发送，客服和 VIP 需重新连接授权。完全退出应用后断开。'}</p>
    {!props.demo&&!trial&&<ActiveConnections {...props}/>}
    {pendingPairings.length>0&&<div class="mt-error" role="alert">
      账号 {pendingPairings.join('、')} 在当前工作区已失效，但本机仍留有配对资料。请在手机 WhatsApp 的「已关联设备」中退出这台电脑。
      <button class="link" onClick={()=>setPendingPairings([])}>知道了</button>
    </div>}
    {problem}
    <Grid data={{rows:filtered}} headers={['编号与绑定','用途','状态','接收范围','操作']} empty="没有符合条件的账号"
      row={row=><tr key={row.code} aria-selected={row.code===selected}>
        <td>{row.nickname && <strong>{row.nickname} · </strong>}{who(row.code)}<small>{row.binding || (row.revision?'历史记录':'本机记录')} · 第 {row.generation} 代</small></td>
        <td>{roles[row.role]}<small>{row.role==='third'?'仅本机':(row.role==='assistant'?'':'偏好 ')+(row.transport==='device'?'设备直连':'WAHA')} · {row.threads} 会话</small>
          {row.phoneTail&&<small title={'上次核对 · '+row.identifiedAt}>已核对尾号 {row.phoneTail}</small>}</td>
        <td><span class={'status'+(status(row)==='已启用'?'':' attention')}>{status(row)}</span><small>{row.stamp}</small></td>
        <td>{row.scope==='none'?'不接收':ranges[row.role]}{!row.enabled && <small>当前已停止</small>}</td>
        <td><div class="mt-actions">
          {(!row.revision || (row.role==='monitor' && !row.binding)) &&
            <button class="link" disabled={busy} onClick={()=>show({row,operation:'bind'})}>登记绑定</button>}
          {(!row.revision || !!row.binding) && <>
            <button class="link" disabled={busy} onClick={()=>show({row,operation:'rename'})}>改名</button>
            <button class="link" disabled={busy} onClick={()=>show({row,operation:'scope'})}>接收范围</button>
            {row.enabled ?
              <button class="link" disabled={busy} onClick={()=>show({row,operation:'pause'})}>停用</button> :
              <button class="link" disabled={busy} onClick={()=>update(row,'resume','已启用本机账号，请核对接收授权')}>启用</button>}
            {!props.demo&&!trial&&row.binding&&row.enabled&&row.scope==='all'&&!props.connections.rows.some(r=>r.account===row.code)&&<>
              {row.role==='assistant'&&<button class="link" disabled={busy} onClick={()=>setDevice(row)}>{row.transport==='device'?'设备登录':'接收私聊'}</button>}
              {seatRole(row.role)&&<button class="link" disabled={busy} onClick={()=>setDevice(row)}>连接群聊</button>}
              {row.role==='monitor'&&<button class="link" disabled={busy} onClick={()=>props.go('groups',{sync:true})}>同步群组</button>}
            </>}
            {row.enabled && row.scope==='all' && !props.connections.rows.some(r=>r.account===row.code) && <button class="link" disabled={busy}
              onClick={()=>update(row,'reconnect','本机配置通过检查，未连接外网')}>重连检查</button>}
            <button class="link" disabled={busy} onClick={()=>show({row,operation:'revoke'})}>撤权</button>
          </>}
          {['monitor','assistant'].includes(row.role) && <button class="link" onClick={()=>props.go('automation',{tab:'sync',account:row.code})}>接收核对</button>}
          {row.role==='assistant'&&row.enabled&&row.scope==='all'&&<button class="link"
            onClick={()=>props.go('enrich',{tab:'import',account:row.code})}>导入此助理私聊</button>}
          {row.role!=='monitor' && <button class="link" onClick={()=>props.go('chat',{role:row.role,account:row.code})}>会话</button>}
          <button class="link" onClick={()=>log(row.code)}><History/>日志</button>
          <button class="link mt-delete" disabled={busy} title={'删除账号 · '+who(row.code)}
            onClick={()=>show({row,operation:'delete'})}>删除</button>
        </div></td>
      </tr>}/>
    {device && props.active && <DeviceImport {...props} row={device} close={()=>setDevice(null)}/>}
    {modal && <AccountForm {...props} {...modal} close={()=>show(null)}
      pairingLeft={code=>setPendingPairings(list=>[...new Set([...list,who(code)])])}/>}
  </>
}
export function AccountForm({row,operation,defaultRole,close,notify,refresh,filter,demo,pairingLeft}) {
  const binding=operation==='bind'
  const deleting=operation==='delete'
  const keepHistory=binding && row?.role==='assistant'
  const [form,set]=useState({role:row?.role || defaultRole || 'assistant',code:row?.code || '',scope:binding?'none':row.scope,
    transport:preferred(row?.role||defaultRole),binding:'',nickname:row?.nickname || ''})
  const change=delta=>set(old=>({...old,...delta}))
  const [confirm,check]=useState(false)
  const {run,busy,problem}=useTask()
  const title={bind:'登记本机绑定',scope:'接收范围',rename:'更改显示名',pause:'停用账号',revoke:'撤销授权',delete:'删除账号'}[operation]
  const blocked=busy || ((deleting||keepHistory||operation==='revoke') && !confirm)
  const stopping=operation==='revoke' || operation==='pause' || (operation==='scope' && form.scope==='none')
  const save=event=>{
    event.preventDefault()
    if(blocked)return
    run(async()=>{
      const values=deleting?{code:row.code,role:row.role}:form
      const result=await api('account',{...values,revision:row?.revision || 0,operation,confirm})
      if (binding) filter({role:'',state:'',search:''})
      if (deleting&&result?.pairingCleared===false)pairingLeft(row.code)
      close()
      notify(deleting?'已删除账号 '+who(row.code)+'，客户资料和历史会话已保留。':'已保存本机设置')
      await refresh()
      if (deleting&&!demo&&!trial) window.dispatchEvent(new Event('nexus-devices'))
    })
  }
  return <Modal title={title+(row?' · '+who(row.code):'')} close={()=>{if(!busy) close()}}>
    <form class="mt-stack" onSubmit={save}>
      {binding && <>
        <label class="field">用途<select disabled={!!row} value={form.role}
          onChange={e=>change({role:e.target.value,code:'',transport:preferred(e.target.value)})}>
          {Object.entries(roles).map(([k,label])=><option value={k} key={k}>{label}</option>)}
        </select></label>
        {form.role!=='monitor' && <label class="field">独立账号编号<input value={form.code} maxLength={30} required
          disabled={!!row} onInput={e=>change({code:e.target.value})}/></label>}
        <label class="field">绑定名称<input value={form.binding} maxLength={60} required placeholder="填写设备或账号名称"
          onInput={e=>change({binding:e.target.value})}/></label>
        <label class="field">接入偏好<select value={form.transport} onChange={e=>change({transport:e.target.value})}>
          <option value="device">{form.role==='third'?'仅本机':'设备直连'}</option>{form.role!=='third' && <option value="waha">WAHA</option>}
        </select></label>
        <p class="mt-hint">仅保存本机配置。监控号只有一个，重新绑定会隔离上一代群资料。其他用途需各用独立编号。</p>
      </>}
      {(binding || operation==='rename') && <label class="field">显示名（可留空）<input maxLength={40}
        value={form.nickname} onInput={e=>change({nickname:e.target.value})}/></label>}
      {(binding || operation==='scope') && <label class="field">授权接收范围
        <select value={form.scope} onChange={e=>change({scope:e.target.value})}>
          <option value="none">不接收</option><option value="all">{ranges[form.role]}</option>
        </select>
      </label>}
      {stopping && <p class="mt-hint">将停止本机接收，取消待接入的助手请求并清除归档、媒体与模型授权。历史资料继续保留。</p>}
      {keepHistory && <label><input type="checkbox" checked={confirm} onChange={e=>check(e.target.checked)}/>
        我确认这是原助理 {row.code} 的同一账号。将沿用历史会话和待关联私聊。若更换账号，请取消并使用新编号。</label>}
      {operation==='revoke' && <label><input type="checkbox" checked={confirm} onChange={e=>check(e.target.checked)}/>
        确认撤销绑定。{form.role==='monitor'?'下一次绑定将启用新的群目录。':'原编号仅供历史查询，后续需改用新编号。'}</label>}
      {deleting&&<>
        <p><strong>{accountName(row)}</strong>{row.phoneTail&&' · 登录号码尾号 '+row.phoneTail}</p>
        <p>将从账号管理移除此账号，停止该账号在当前工作区的收发并解除授权。客户资料和历史会话会保留。</p>
        {row.role!=='third'&&<p class="mt-hint">如需解除 WhatsApp 设备关联，请在手机的「已关联设备」中退出这台电脑。</p>}
        <p class="mt-hint">{row.role==='monitor'?'之后可通过「新增账号」重新绑定监控号，新旧群目录相互独立。':
          '编号 '+row.code+' 仅供历史查询，不能复用。再次添加账号需使用新编号。'}</p>
        <label><input type="checkbox" checked={confirm} disabled={busy} onChange={e=>check(e.target.checked)}/>
          我确认从当前工作区删除{row.role==='monitor'?'监控号':'账号 '+row.code}</label>
      </>}
      {problem}
      <div class="form-actions"><button type="button" class="btn" disabled={busy} onClick={close}>取消</button>
        <button type="submit" class={deleting?'btn mt-danger':'btn primary'} disabled={blocked}>{title}</button></div>
    </form>
  </Modal>
}

function Excluded(props) {
  const [args,apply]=useFilter()
  const data=useQuery(props,'excluded',args)
  const [modal,show]=useState(null)
  const {busy,run,problem,reset}=useTask()
  const submit=event=>{
    event.preventDefault()
    run(async()=>{
      await api('exclude',modal)
      props.notify(modal.remove?'已解除排除':'已排除该号码')
      show(null)
      apply({search:''})
      await props.refresh()
    })
  }
  return <>
    <div class="toolbar">
      <Find args={args} apply={apply} placeholder="查询被排除的号码"/>
      <button class="btn primary" onClick={()=>{reset();show({phone:'',reason:''})}}>排除号码</button>
    </div>
    <p class="mt-hint">全局排除会阻止后续私聊接收和群成员处理。现有资料和独立的手机号登记保持不变。监控号的专用排除规则仍单独生效。</p>
    <Grid data={data} args={args} apply={apply} headers={['号码','原因','登记时间','操作']} row={row=><tr key={row.phone}>
      <td>{row.phone}</td><td>{row.reason || '—'}</td><td>{row.stamp}</td>
      <td><button class="link" onClick={()=>{reset();show({...row,remove:true})}}>解除</button></td>
    </tr>}/>
    {modal && <Modal title={modal.remove?'解除全局排除':'排除号码'} close={()=>{if (!busy) show(null)}}>
      <form class="mt-stack" onSubmit={submit}>
        {modal.remove ? <p>确认允许后续处理 {modal.phone} 的私聊和群成员事件？</p> : <>
          <label class="field">完整号码<input required maxLength={36} value={modal.phone} onInput={e=>show({...modal,phone:e.target.value})}/></label>
          <label class="field">排除原因<input maxLength={120} value={modal.reason} onInput={e=>show({...modal,reason:e.target.value})}/></label>
        </>}
        {problem}
        <button type="submit" class="btn primary" disabled={busy}>{modal.remove?'确认解除':'确认排除'}</button>
      </form>
    </Modal>}
  </>
}

const resetLabel='清空客户业务资料（保留独立手机号登记）'

// Rendered only after the main workbench, drafts and background tasks have been closed.
async function readTransfer(file) {
  if (!file || file.size>46*1024*1024) throw Error('请选择有效的加密换机包，原库不超过 32 MB。')
  let pkg
  try {pkg=JSON.parse(await file.text())} catch {throw Error('无法读取换机包文件。')}
  if (pkg?.format!=='ws-nexus-transfer-1' || typeof pkg.data!=='string') throw Error('换机包格式不支持。')
  return pkg.data
}

export function FirstRestore({dark,close}) {
  const [file,choose]=useState()
  const [plan,preview]=useState()
  const [progress,report]=useState('')
  const [busy,setBusy]=useState(false)
  const [problem,setProblem]=useState('')
  const snapshot=file?.name.toLowerCase().endsWith('.wsbackup')
  const command=(op,args={})=>call('session.recovery',{op,...args})
  const leave=async()=>{
    if(busy)return
    await command('cancel')
    close()
  }
  async function submit(e) {
    e.preventDefault()
    if(busy)return
    const element=e.currentTarget
    const form=new FormData(element)
    const password=form.get('password')
    if(plan && password!==form.get('confirm')){setProblem('两次输入的密码不一致。');return}
    setProblem('');setBusy(true)
    try {
      if(plan) {
        report('正在加密并重新打开新库核对，请勿关闭程序…')
        await command('create',{password,preview:plan.preview,confirm:true})
        close(true)
        return
      }
      const data=snapshot?null:await readTransfer(file)
      const length=snapshot?file.size:data.length
      const step=snapshot?768*1024:1024*1024
      let offset=0
      for(let i=0;i<length;i+=step){
        report('读取备份 '+Math.floor(i/length*100)+'%')
        const part=snapshot?(await fileData(file.slice(i,i+step))).split(',')[1]:data.slice(i,i+step)
        offset=(await command('chunk',{offset,data:part})).offset
      }
      report('正在核对来源、表结构与完整性…')
      preview(await command('preview',{password,snapshot:snapshot?file.name.slice(0,-9):'',digest:form.get('digest')}))
    } catch(e) {
      await command('cancel').catch(()=>{})
      setProblem(e.message)
      preview(null)
      element.reset()
      choose(null)
    } finally {report('');setBusy(false)}
  }
  return <main class={'shell mt-reset'+(dark?' dark':'')}>
    <Page title="从备份创建资料库" icon={Lock} subtitle={plan?'第二步 · 核对后创建':'第一步 · 选择备份'}>
      <form class="mt-stack mt-first" onSubmit={submit} autoComplete="off">
        {plan?<div class="mt-stack" key="create">
          <p class="mt-hint">已验证{snapshot?'加密快照':'换机包'} · 格式 v{plan.version} · 来源工作区 <code>{plan.origin}</code></p>
          <div class="mt-compare">{Object.entries(summary).map(([k,v])=>
            <div key={k}>{v}<strong>{plan.summary[k]}</strong></div>)}</div>
          <p>新资料库会保留以上记录，使用新的工作区编号。账号、接收、自动备份和模型授权均关闭，原备份保持不变。请保管好新密码，丢失后无法找回。</p>
          <label class="field">新资料库密码<input type="password" name="password" autoComplete="new-password" required minLength={8} maxLength={256} placeholder="至少 8 个字符"/></label>
          <label class="field">确认新密码<input type="password" name="confirm" autoComplete="new-password" required minLength={8} maxLength={256}/></label>
        </div>:<div class="mt-stack" key="inspect">
          <p>选择原电脑生成的加密快照或换机包。核对资料数量后才能创建新库，全程在本机完成。</p>
          <label class="field">备份文件<input type="file" accept=".wsbackup,.json" required disabled={busy}
            onChange={e=>{choose(e.currentTarget.files[0]);setProblem('')}}/></label>
          <p class="mt-hint">{snapshot?'快照需要保留原始文件名，并输入备份时的资料库密码。':'快照文件以 .wsbackup 结尾。使用 JSON 换机包时，需输入从原电脑单独保存的 SHA-256。'}</p>
          {file&&!snapshot&&<label class="field">来源 SHA-256<input name="digest" required pattern="[a-fA-F0-9]{64}" maxLength={64} placeholder="原电脑显示的 64 位校验摘要"/></label>}
          {file&&<label class="field">{snapshot?'原资料库密码':'换机口令'}<input type="password" name="password" autoComplete="off" required minLength={8} maxLength={256}/></label>}
        </div>}
        {problem && error(problem)}
        {busy&&<p role="status">{progress}</p>}
        <div class="form-actions">
          <button class="btn" type="button" disabled={busy} onClick={leave}>返回</button>
          <button class="btn primary" disabled={!file||busy}>{plan?'确认创建新库':'校验与预览'}</button>
        </div>
      </form>
    </Page>
  </main>
}

export function ResetWorkspace({dark,close}) {
  const [maintenancePassword,setMaintenancePassword]=useState('')
  const [password,setPassword]=useState('')
  const [plan,preview]=useState(null)
  const [confirm,type]=useState('')
  const [backup,setBackup]=useState(true)
  const [result,finish]=useState(null)
  const {busy,run,problem}=useTask()
  const cancel=()=>run(async()=>{await api('resetCancel');close()})
  const prepare=event=>{
    event.preventDefault()
    run(async()=>preview(await api('resetPreview',{password,maintenancePassword})))
  }
  const clear=()=>run(async()=>{
    const response=await api('reset',{password,maintenancePassword,origin:plan.origin,preview:plan.preview,confirm,backup})
    setPassword('')
    setMaintenancePassword('')
    type('')
    preview(null)
    finish(response)
  })
  return <main class={'shell mt-reset'+(dark?' dark':'')}>
    <section class="module mt-stack">
      <h1>资料库维护</h1>
      {result ? <>
        <h2>客户业务资料已清空</h2>
        <p>工作区密码未改变。保留了 {result.registry} 条手机号登记及其历史。原账号如需继续使用，请重新绑定。</p>
        <p>{result.backup?'已保留加密副本。解锁后可在数据中心的加密备份中选择「清空前副本」恢复。':'此次未创建副本，已有备份和导出文件仍保留。'}</p>
        <button class="btn primary" onClick={close}>返回工作区入口</button>
      </> : !plan ? <>
        <h2>{resetLabel}</h2>
        <p>工作区已锁定，后台任务已暂停。请关闭此工作区的其他窗口，再输入资料库密码核对范围。本次维护入口 10 分钟内有效。</p>
        <form class="mt-stack" onSubmit={prepare} autoComplete="off">
          <label class="field">当前资料库密码<input autoFocus type="password" minLength={8} maxLength={256} value={password}
            required onInput={e=>setPassword(e.target.value)}/></label>
          <label class="field">独立维护密码（未设置可留空）<input type="password" maxLength={256}
            value={maintenancePassword} onInput={e=>setMaintenancePassword(e.target.value)}/></label>
          <div class="form-actions">
            <button type="button" class="btn" disabled={busy} onClick={cancel}>取消并返回入口</button>
            <button class="btn primary" disabled={busy}>核对目标</button>
          </div>
        </form>
      </> : <>
        <h2>{resetLabel}</h2>
        <p>当前资料库 <code>{plan.path}</code><br/>工作区编号 <code>{plan.origin}</code></p>
        <p class="mt-error">清空所有账号、客户档案、业务台账、聊天与附件、群记录、跟进、规则、设置及原有日志。清空后需重新绑定账号。</p>
        <div class="mt-compare">{Object.entries(summary).filter(([key])=>key!=='registry').map(([key,label])=>
          <div key={key}>{label}<strong>{plan.counts[key]}</strong></div>)}</div>
        <p>保留 {plan.counts.registry} 条独立手机号登记及其历史、维护密码与目录授权、已有备份和导出文件。</p>
        <label><input type="checkbox" checked={backup} onChange={e=>setBackup(e.target.checked)}/>清空前创建本机加密备份</label>
        {!backup && <p class="mt-error">已取消本次备份，未备份的变更将无法恢复。</p>}
        <label class="field">核对上述目标后输入「清空当前资料库」<input key="confirm-reset" maxLength={40} value={confirm}
          onInput={e=>type(e.target.value)} autoComplete="off"/></label>
        <div class="form-actions">
          <button type="button" class="btn" disabled={busy} onClick={cancel}>取消并返回入口</button>
          <button type="button" class="btn mt-danger" disabled={busy || confirm!=='清空当前资料库'} onClick={clear}>
            {busy?'正在处理…':'确认清空客户业务资料'}
          </button>
        </div>
      </>}
      {problem}
    </section>
  </main>
}

function LocalSettings({mode,data,close,refresh,notify}) {
  const directory=mode==='directory'
  const [folder,select]=useState(data.folder)
  const [remove,toggle]=useState(false)
  const [authorize,check]=useState(false)
  const {run,busy,problem}=useTask()
  function changeFolder(path) {
    select(path)
    check(false)
  }
  useEffect(()=>{
    if(!directory || !window.nexusBackupPicker) return
    const picked=event=>changeFolder(event.detail)
    window.addEventListener('nexus-backup-folder',picked)
    return ()=>window.removeEventListener('nexus-backup-folder',picked)
  },[directory])
  const submit=e=>{
    e.preventDefault()
    const form=new FormData(e.currentTarget)
    run(async()=>{
      if (directory) {
        await api('directory',{folder,previous:data.folder,authorize})
      } else {
        if (!remove && form.get('newPassword')!==form.get('repeat')) throw new Error('两次新密码不一致。')
        await api('password',{password:form.get('password'),maintenancePassword:form.get('current'),
          newPassword:form.get('newPassword'),remove})
      }
      close()
      notify(directory?'本机备份位置已更新':remove?'已取消独立维护密码':'已设置独立维护密码')
      await refresh()
    })
  }
  const secret=(name,label)=><label key={name} class="field">{label}
    <input type="password" name={name} required minLength={8} maxLength={256} autoComplete="new-password"/></label>
  return <Modal title={directory?'本机备份目录':'清空保护'} close={()=>{if (!busy) close()}}>
    <form class="mt-stack" onSubmit={submit} autoComplete="off">
      {directory ? <>
        <label class="field">现有本机目录的完整路径<input value={folder} maxLength={2000}
          placeholder="留空使用工作区默认目录" onInput={e=>changeFolder(e.target.value)}/></label>
        <div class="mt-actions">
          {window.nexusBackupPicker && <button type="button" class="btn" data-nexus-backup-folder="true"
            disabled={busy}><Files/>选择文件夹</button>}
          {folder && <button type="button" class="link" disabled={busy} onClick={()=>changeFolder('')}>恢复默认目录</button>}
        </div>
        <p class="mt-hint">新快照写入所选目录的工作区专属子目录。旧快照留在原处，切回原目录即可查看。份数限制只作用于当前目录中可校验的自动快照。</p>
        <label><input type="checkbox" checked={authorize} onChange={e=>check(e.target.checked)}/>
          授权在此位置创建并轮替本工作区的加密快照</label>
      </> : <>
        <p class="mt-hint">清空客户业务资料时需同时输入工作区密码和独立维护密码。维护密码仅用于本机，请妥善保管。忘记后无法通过此入口清空。</p>
        {secret('password','当前工作区密码')}
        {data.protectedReset && <>
          {secret('current','当前维护密码')}
          <label><input type="checkbox" checked={remove} onChange={e=>toggle(e.target.checked)}/>取消独立维护密码</label>
        </>}
        {!remove && <>{secret('newPassword','新维护密码（8 至 256 个字符）')}{secret('repeat','再次输入新维护密码')}</>}
      </>}
      {problem}
      <div class="form-actions">
        <button class="btn" type="button" disabled={busy} onClick={close}>取消</button>
        <button class="btn primary" disabled={busy || directory && (!authorize || folder.trim()===data.folder)}>
          {directory?'确认授权':remove?'确认取消保护':'保存维护密码'}
        </button>
      </div>
    </form>
  </Modal>
}
