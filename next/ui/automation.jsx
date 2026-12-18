import { useEffect, useRef, useState } from 'preact/hooks'
import { call, trial } from './api.js'
import { Page, Tabs, Modal, Pager, Empty, downloadFile } from './modules.jsx'
import { Robot, Search, RotateCcw, FileUp } from './icons.js'
import { AiAutomation } from './ai-automation.jsx'
import './automation.css'

const name = code => code ? '助理 '+code : '监控号'
const channels = {directory:'本地目录',file:'手选文件',packet:'事件包',waha:'设备 / WAHA',vip:'VIP 群聊',support:'客服群聊'}
const skipReason = row=>row.channel==='waha'?(row.account?'可能含重复或无法解析的消息':'可能含重复、暂停或无变化的群组资料'):
  !row.account?'可能为重复或未发生变化的群事件':'重复记录或排除号码'
const request = (method,args={}) => call('automation.'+method,args)
const panelKeys = ['rules','ai','feeds','sync','filing','batches','history','suggestions','templates']
const initial = {rules:[],feeds:[],seats:[],segments:[],background:false,failed:0}
const blank = {rows:[],total:0}
const due = days => days===0?'当天':days+' 天后'

function Grid({headers,rows,children,empty}) {
  if (!rows.length) return <Empty>{empty}</Empty>
  return <div class="module-table"><table>
    <thead><tr>{headers.map(value=><th key={value}>{value}</th>)}</tr></thead>
    <tbody>{rows.map((row,i)=><tr key={row.origin||row.taskId||row.id||row.customerId||i}>{children(row)}</tr>)}</tbody>
  </table></div>
}

async function readJson(file) {
  if(!/\.json$/i.test(file.name)) throw new Error('请选择 JSON 文件')
  if(file.size>16*1024*1024) throw new Error('单个文件上限为 16 MB')
  const bytes=await file.arrayBuffer()
  try {return new TextDecoder('utf-8',{fatal:true}).decode(bytes)}
  catch {throw new Error('文件编码有误，请另存为 UTF-8 后再试')}
}

function Intake({source,run,busy,open}) {
  const [folder,setFolder]=useState(source.folder)
  const [authorize,consent]=useState(false)
  const changed=folder!==source.folder || source.stale
  function load(event) {
    const file=event.currentTarget.files[0]
    event.currentTarget.value=''
    if(file)run('receive',{account:source.account,generation:source.generation,replacement:file})
  }
  return <div class="module-split">
    <section>
      <div class="toolbar">
        <h2>{name(source.account)}</h2>
        <span class={'status'+(source.paused||!source.allowed||source.stale?' attention':'')}>
          {!source.allowed?'账号不可用':source.stale?'请重新授权':source.paused?'已暂停':source.folder?'按目录接收':'手动接收'}
        </span>
        <button class="link" onClick={()=>open('batches',{account:source.account,generation:source.generation})}>查看批次</button>
        <button class="btn" disabled={busy||source.stale||!source.allowed}
          onClick={()=>run('feed',{...source,paused:!source.paused})}>{source.paused?'恢复接收':'暂停接收'}</button>
      </div>
      {trial?<p>网页试用支持手动选择文件。自动读取文件夹请使用桌面版。</p>:<>
      <label class="field">接收目录
        <input value={folder} onInput={e=>{setFolder(e.currentTarget.value);consent(false)}} placeholder="输入本机文件夹的完整路径，留空仅手动接收"/>
      </label>
      <p>启用后，工作区会在运行期间读取该目录内已有及新增的 JSON 文件。每个目录仅分配给一个账号。</p>
      <div class="toolbar">
        <label><input type="checkbox" checked={authorize} onChange={e=>consent(e.currentTarget.checked)}/>确认 {name(source.account)} 的接收范围</label>
        <button class="btn primary" disabled={busy||!source.allowed||!changed||!authorize}
          onClick={()=>run('feed',{...source,folder,paused:false,authorize})}>保存并启用</button>
      </div>
      </>}
      <div class="toolbar intake-file">
        <label class="btn"><FileUp/>手动选择 JSON
          <input type="file" accept=".json" aria-label="手动选择 JSON" disabled={busy||!source.allowed||source.paused||source.stale}
            onChange={load}/>
        </label>
        <small>{trial?'仅使用虚构资料，建议不超过 5 MB':'只在本机处理，最多 16 MB'}、1 万条</small>
      </div>
    </section>
    <aside class="module-side"><h2>文件示例</h2>
      <p>{source.account?'只接收此账号的一对一文字，包括收件和发件。归档消息需另行授权。没有匹配客户的私聊会等待关联。':'群标识须稳定。可先导入群目录，再接收名册、进退群和指定消息回执。名册缺人不会自动判定退群。'}</p>
      <pre>{JSON.stringify(source.account ?
        [{account:source.account,id:'m01',phone:'0980001234',direction:'收件',at:'2026-01-20 09:00',body:'收到'}]:
        [{type:'群目录',group:'G01',title:'一群',at:'2026-01-20 08:30'},
         {group:'G01',id:'event01',type:'进群',phone:'0980001234',at:'2026-01-20 09:00'}],null,2)}</pre>
    </aside>
  </div>
}

function Filing({result,open,go,account,demo}) {
  const {totals,rows}=result
  if(!totals)return null
  const batches=(r,filter={})=>open('batches',{account:r.account,generation:r.generation,...filter})
  return <section class="capture-status auto-filing">
    <div class="toolbar"><h2>多助理归档</h2>
      <button class="link" onClick={()=>open('sync',{account})}>返回接收诊断</button>
    </div>
    <div class="capture-summary">
      {[['本机归档消息',totals.messages],['匹配客户',totals.customers],['已补档客户',totals.filed],['已采纳字段',totals.fields]].map(([label,n])=>
        <div key={label}><small>{label}</small><strong>{n.toLocaleString()}</strong></div>)}
    </div>
    <p>共 {totals.conversations} 个会话，{totals.waiting} 条待关联，{totals.review} 条补档线索待核对。按原助理和号码统计历次接收，含已清理的消息编号，排除名单中的号码不计。总计按客户去重，每位客户的同一采纳字段只计一次。</p>
    <Grid rows={rows} headers={['助理与当前权限','本次绑定的批次','会话与消息','消息时间范围','匹配客户','补档结果','核对']} empty="还没有普通助理。">{r=><>
      <td><strong>{name(r.account)}</strong>{r.nickname&&<small>{r.nickname}</small>}
        {r.blocked&&<small class="attention">{r.blocked}</small>}
        <small>{r.archive?'允许私聊归档':'未开启私聊归档'}</small>
        <small>{r.transport==='waha'?'WAHA':'设备直连'} · {r.identityStamp?'身份登记于 '+r.identityStamp:'尚未核对身份'}</small>
        <button class="link" onClick={()=>go('accounts',{tab:'accounts',role:'assistant',code:r.account})}>账号设置</button>
        {!r.blocked&&<button class="link" onClick={()=>go('enrich',{tab:'coverage',account:r.account,authorize:true})}>归档授权</button>}
      </td>
      <td><button class="link" onClick={()=>batches(r)}>{r.batches} 批</button>
        {!!r.failed&&<button class="link" onClick={()=>batches(r,{state:'失败'})}>失败 {r.failed} 批</button>}
        <small>{r.latest||'暂无记录'}</small>
        {!!r.wa&&<button class="link" onClick={()=>batches(r,{channel:'waha'})}>在线接收 {r.wa} 批</button>}</td>
      <td>{r.conversations} 个 · {r.messages} 条</td>
      <td>{r.first||'—'}<small>{r.last}</small></td>
      <td>{r.customers} 人
        {!!r.waiting&&<small><button class="link" onClick={()=>go('enrich',{tab:'pending',account:r.account})}>待关联 {r.waiting} 条</button></small>}
      </td>
      <td>采纳 {r.filed} 人 · {r.fields} 项<small>保留原值 {r.kept} 条</small>
        {!!r.review&&<button class="link" onClick={()=>go('enrich',{tab:'facts',account:r.account})}>待核对 {r.review} 条</button>}</td>
      <td class="auto-actions">
        <button class="link" onClick={()=>go('enrich',{tab:'coverage',account:r.account})}>归档核对</button>
        {!!(r.fields+r.kept)&&<button class="link" onClick={()=>go('enrich',{tab:'done',account:r.account})}>审核历史</button>}
        <button class="link" onClick={()=>open('sync',{account:r.account})}>接收诊断</button>
      </td>
    </>}</Grid>
    <p>时间范围取自已收到的消息，无法据此确认平台历史是否完整。采纳补档仅统计归档来信中已确认且未撤销的字段。可到审核历史核对原文和处理结果。</p>
    {rows.some(r=>r.transport==='waha')&&<p>{trial||demo?'网页试用和演示工作区无法连接 WAHA。请在桌面版正式工作区操作。':'WAHA 身份登记只记录本机核对时间。确认已开启归档授权后，请从账号设置进入「接收私聊」检查连接。'}</p>}
  </section>
}

function downloadPacket(result,a,source,next=1,through=1) {
  const row=a.account?{id:'',phone:'',direction:'收件',body:''}:{type:'群目录',group:'',title:''}
  const packet={
    format:result.format,workspace:result.workspace,account:a.account,generation:a.generation,role:a.role,revision:a.revision,
    feedVersion:a.version,stream:source,first:next,last:next,through:Math.max(through,next),
    events:[{seq:next,at:'',...row}]
  }
  downloadFile('接收模板-'+source.replaceAll(':','_')+'-'+next+'.json',JSON.stringify(packet,null,2),'application/json')
}

const canReceive = a=>a?.allowed&&a.bound&&!a.paused
const intakeStatus = (a,background)=>!a.allowed?'未授权接收':a.paused?'已暂停':!a.bound?'尚未登记绑定':
  !a.directory?'手动接收':background?'目录接收已启用':'目录检查已暂停'

function CaptureStatus({result,open,run,busy,go,receipt,paging}) {
  const [stream,setStream]=useState('')
  const a=result.accounts?.find(item=>item.account===result.selected)
  if(!result.accounts)return null
  if(!a)return <Empty>请先登记监控号或普通助理账号。
    <button class="btn" onClick={()=>go('accounts')}>管理账号</button></Empty>
  const target={account:a.account,generation:a.generation}
  const disabled=busy||!canReceive(a)
  const mine=receipt?.account===a.account&&receipt.generation===a.generation&&receipt.coverage
  const status=intakeStatus(a,result.background)
  function upload(event) {
    const file=event.currentTarget.files[0]
    event.currentTarget.value=''
    if(file)run('receive',{...target,packetOnly:true,replacement:file})
  }
  return <section class="capture-status">
    <div class="toolbar">
      <select aria-label="诊断账号" value={a.account} disabled={busy} onChange={e=>open('sync',{account:e.currentTarget.value})}>
        {result.accounts.map(item=><option key={item.account} value={item.account}>
          {name(item.account)}{item.nickname?' · '+item.nickname:''}{item.missing?' · 缺 '+item.missing+' 条':''}
        </option>)}
      </select>
      <span class={'status'+(!a.allowed||!a.bound||a.paused?' attention':'')}>{status}</span>
      <button class="link" onClick={()=>open('batches',target)}>查看本次绑定的批次</button>
      <button class="link" onClick={()=>open('filing',{account:a.account})}>多助理归档</button>
      <button class="link" onClick={()=>open('feeds',{account:a.account})}>接收范围</button>
      <button class="link" onClick={()=>go('accounts',{tab:'accounts',code:a.account})}>管理账号</button>
    </div>
    {result.accounts.length>1&&<details class="automation-facts">
      <summary>全部账号任务 · {result.accounts.length} 个账号，{result.accounts.filter(x=>x.failed||x.missing).length} 个有失败或缺口</summary>
      <Grid rows={result.accounts} headers={['接收账号','本地接收状态','最近处理成功','序号缺口','失败批次','操作']}>{x=><>
        <td><b>{name(x.account)}</b><small>{x.nickname}</small></td>
        <td>{intakeStatus(x,result.background)}<small>第 {x.generation} 代绑定</small></td>
        <td>{x.lastSuccess||'暂无记录'}</td>
        <td>{x.streams?x.missing+' 条':'未提供序号'}</td>
        <td>{x.failed?<button class="link" onClick={()=>open('batches',{account:x.account,generation:x.generation,state:'失败'})}>{x.failed} 批</button>:'无'}</td>
        <td class="auto-actions">
          <button class="link" disabled={busy||x.account===a.account} onClick={()=>open('sync',{account:x.account})}>{x.account===a.account?'当前账号':'检查进度'}</button>
          <button class="link" onClick={()=>open('feeds',{account:x.account})}>接收设置</button>
        </td>
      </>}</Grid>
    </details>}
    <div class="capture-summary">
      <div><small>最近处理成功</small><strong>{a.lastSuccess||'暂无记录'}</strong></div>
      <div><small>失败批次</small><button class="link" onClick={()=>open('batches',{...target,state:'失败'})}>查看 {a.failed} 批</button></div>
      <div><small>{a.account?'账号待关联私聊':'待核对群事件'}</small>
        <button class="link" onClick={()=>a.account?go('enrich',{tab:'pending',account:a.account}):go('groups',{tab:'identity'})}>待核对 {a.pending} 条</button>
      </div>
      <div><small>已声明范围</small><strong>{a.streams?('缺 '+a.missing+' 条'):'未提供序号'}</strong></div>
    </div>
    <p>这里显示本机记录，设备连接状态请到账号管理查看。第 {a.generation} 代绑定 ·
      {a.account?(a.archive?' 允许归档私聊':' 未授权归档私聊'):' 接收群目录、成员和回执元数据'}
      {a.last?' · 最近尝试 '+a.last:''}</p>
    {a.reason&&<p class="attention">失败批次 #{a.failure} · {a.reason}</p>}
    {!a.bound&&<p class="attention">请先在账号管理登记绑定并授权接收，再下载模板或使用带序号的事件包。</p>}
    {mine&&<p role="status" class="capture-ack">批次 #{receipt.batchId} · {receipt.duplicate?'已收到相同事件，未重复写入':'已保存回执'} · {mine.stream} 当时连续收到 {mine.checkpoint}，缺 {mine.missing} 条</p>}
    <Grid rows={result.rows} headers={['来源','连续收到','已收 / 声明上限','缺口','最新批次','接续']} empty="还没有带序号的事件包。普通 JSON 数组只记录处理批次，无法推算缺口。">{r=><>
      <td class="capture-stream">{r.stream}<small>{r.packets} 包</small></td>
      <td>{r.checkpoint}</td><td>{r.accepted} / {r.through}</td>
      <td>{r.missing?<button class="link" disabled={busy} onClick={()=>run('gaps',{...target,stream:r.stream})}>查看缺口 {r.missing} 条</button>:'已收齐声明范围'}</td>
      <td><button class="link" onClick={()=>open('batches',{...target,search:r.digest})}>#{r.batchId}</button><small>{r.stamp}</small></td>
      <td><button class="link" disabled={disabled||r.next>2147483647} onClick={()=>downloadPacket(result,a,r.stream,r.next,r.through)}>
        {r.missing?'补收模板 '+r.next+'–'+r.until:'续收模板 '+r.next}</button></td>
    </>}</Grid>{paging}
    <div class="toolbar intake-file">
      <label class="btn primary"><FileUp/>选择事件包
        <input type="file" accept=".json" aria-label="选择事件包" disabled={disabled} onChange={upload}/></label>
      <input aria-label="新来源标识" maxLength="80" value={stream} placeholder="新来源标识" onInput={e=>setStream(e.currentTarget.value)}/>
      <button class="btn" disabled={disabled||!/^[A-Za-z0-9_.:-]+$/.test(stream)} onClick={()=>downloadPacket(result,a,stream)}>下载接收模板</button>
    </div>
    <details class="automation-facts">
      <summary>如何接续和补收</summary>
      <p>每个独立来源固定使用一个标识，可用英文字母、数字和 . _ : -。来源从 1 开始计数。已有来源请从表格下载补收或续收模板。模板只预填第一条序号，不含消息内容。</p>
      <p>填入实际事件与带时区、精确到秒的时间，如 2026-01-20T09:00:00+08:00。first、last 是本包起止序号，events 中的 seq 须连续。through 填来源目前已知的最大序号。单包最多 1 万条、16 MB。</p>
      <p>可以先接收后面的包，再单独补缺。相同包不会重复写入，部分重叠或同号异文会拒收。待核对和按规则跳过的事件均计入已收。权限变化后需重新下载模板。</p>
    </details>
  </section>
}

const ready = row=>row.state==='失败' && !!row.folder && !row.blocked

function RetryQueue({plan,close,changed,active}) {
  const [page,display]=useState(plan)
  const [busy,setBusy]=useState(false)
  const [counts,update]=useState({done:0,ok:0,failed:0,skipped:0})
  const [issue,warn]=useState('')
  const [stopping,pause]=useState(false)
  const stop=useRef(false)
  useEffect(()=>{
    if(!active)stop.current=true
    return ()=>{stop.current=true}
  },[active])
  const complete=counts.done===plan.total
  const more=async offset=>{
    try {display(await request('retryPage',{token:plan.token,offset}))}
    catch(e) {warn(e.message)}
  }
  async function start() {
    if(busy||complete)return
    setBusy(true);warn('');pause(false);stop.current=false
    const next={...counts}
    try {
      while(!stop.current&&next.done<plan.total) {
        const row=await request('retryNext',{token:plan.token,index:next.done,confirm:true})
        next.done++
        if(row.status==='已恢复')next.ok++
        else if(row.status==='仍失败')next.failed++
        else next.skipped++
        update({...next})
        if(next.done%10===0)await new Promise(resolve=>setTimeout(resolve,0))
      }
    } catch(e) {warn(e.message)}
    finally {
      await more(page.offset)
      setBusy(false);pause(false)
      if(next.done!==counts.done)changed()
    }
  }
  return <Modal wide title="目录重试清单" close={()=>{if(!busy)close()}}>
    <div class="queue-panel">
      <p>{complete?'已按原账号和目录逐项核对。':'将按清单逐项读取原目录下同名文件的当前内容。'}账号、授权范围或批次变更时跳过。手选文件需单独重新选择。</p>
      <div class="queue-info">
        <strong>可重试 {plan.total} 项</strong><span>手选 {plan.manual}</span>
        <span>不可用 {plan.blocked}</span><span>合并同一路径 {plan.repeated}</span>
      </div>
      {!!plan.total&&<>
        <progress aria-label="重试进度" max={plan.total} value={counts.done}/>
        <div role="status" class="queue-info">
          <strong>{busy?(stopping?'正在暂停':'重试中'):complete?'已完成':counts.done?'已暂停':'待开始'} {counts.done} / {plan.total}</strong>
          <span>已恢复 {counts.ok}</span><span>仍失败 {counts.failed}</span><span>已跳过 {counts.skipped}</span>
        </div>
      </>}
      {issue&&<p role="alert">{issue}</p>}
      {busy ? <p>每项单独保存，暂停后可继续。结束或暂停后可逐项核对结果。</p> :
        <>
          <Grid headers={['账号与批次','原文件与授权目录','处理结果']} rows={page.rows} empty="没有可重试的目录批次">{r=><>
            <td>{name(r.account)}<small>#{r.id} · 此前尝试 {r.attempts} 次</small></td>
            <td><strong>{r.file||'目录检查'}</strong><small>{r.folder}</small></td>
            <td>{r.outcome?.status||'待重试'}
              {r.outcome&&<small>{r.outcome.reason || '批次 #'+r.outcome.batchId+' · 处理 '+r.outcome.applied+' · 待核对 '+r.outcome.pending+' · 跳过 '+r.outcome.skipped}</small>}
            </td>
          </>}</Grid>
          <Pager total={plan.total} offset={page.offset} onChange={more}/>
        </>}
      <div class="form-actions">
        {busy?<button class="btn" disabled={stopping} onClick={()=>{stop.current=true;pause(true)}}>当前项完成后暂停</button>:<>
          <button class="btn" onClick={close}>{counts.done?'关闭清单':'取消'}</button>
          {!complete&&<button class="btn primary" onClick={start}>{counts.done?'继续重试':'开始重试 '+plan.total+' 项'}</button>}
        </>}
      </div>
    </div>
  </Modal>
}

export function Automation({active=true,revision,refresh,notify,go,target,demo,openChat}) {
  const [tab,setTab]=useState('rules')
  const [info,setInfo]=useState(initial)
  const [result,setResult]=useState(blank)
  const [params,query]=useState({})
  const [dialog,show]=useState(null)
  const [receipt,acknowledge]=useState(null)
  const [busy,lock]=useState(false)
  const [error,setError]=useState('')
  const [nonce,reload]=useState(0)
  const open=(key,filter={})=>{setTab(key);query(filter);show(null);setResult(blank);setError('')}
  function filter(change) {
    if(tab==='batches')setResult(blank)
    query({...params,...change,offset:0})
  }
  const close=()=>{if(!busy){show(null);setError('')}}
  useEffect(()=>{if(target?.tab&&panelKeys.includes(target.tab)&&!(target.tab==='ai'&&(demo||trial))) open(target.tab,target)},[target])
  useEffect(()=>{
    if(!active) return
    let live=true
    request('status').then(data=>{if(live)setInfo(data)}).catch(e=>{if(live)setError(e.message)})
    return ()=>{live=false}
  },[active,revision,nonce])
  useEffect(()=>{
    if (!active||tab==='ai'||tab==='rules'||tab==='feeds'||tab==='suggestions'&&!info.suggest) return
    let live=true
    const timer=setTimeout(()=>request(tab,tab==='sync'?{...params,detail:true}:params).then(data=>{
      if(!live)return
      if(params.offset&&!data.rows.length) filter({})
      else setResult(data)
    }).catch(e=>{if(live)setError(e.message)}),params.search?150:0)
    return ()=>{live=false;clearTimeout(timer)}
  },[active,tab,params,revision,nonce,info.suggest])

  async function run(method,payload={}) {
    if(busy)return
    lock(true);setError('')
    if(method==='receive'||method==='retry')acknowledge(null)
    if(method==='config') setInfo({...info,...payload})
    try {
      if(payload.replacement) {
        const {replacement,...batch}=payload
        payload={...batch,file:replacement.name,content:await readJson(replacement)}
      }
      const data=await request(method,payload)
      if(['config','enable','feed'].includes(method)) setInfo(data)
      if(['preview','entries','reminders','gaps'].includes(method)) return show({method,...payload,...data})
      show(null)
      if(method==='receive'||method==='retry') {
        if(data.coverage) acknowledge({account:payload.account,generation:payload.generation,...data})
        if (data.reason) setError(data.reason+'，本批已回滚')
        else notify(data.duplicate?'该文件已处理，未重复写入':'已处理 '+data.applied+' 条，待核对 '+data.pending+' 条，跳过 '+data.skipped+' 条')
      } else if(method==='execute'||method==='tick') {
        notify('新增 '+data.created+' 项跟进'+(method==='tick'?'，接收 '+data.received+' 条，失败 '+data.failed+' 批':''))
      } else notify(method==='rule'?'规则已保存，请先预览命中':'已保存')
      if(method==='rule') query({})
      reload(n=>n+1)
      if(['execute','tick','assign','receive','retry','link'].includes(method)) await refresh()
    } catch(e) {
      if(method==='config') setInfo(info)
      setError(e.message)
    } finally {lock(false)}
  }

  const [selected,select]=useState(new Map())
  const [plan,review]=useState(null)
  const eligible=result.rows.filter(ready)
  const allOnPage=eligible.length>0&&eligible.every(row=>selected.has(row.id))
  useEffect(()=>{select(new Map())},[tab,params.account,params.state,params.generation,params.current,params.search,
    params.channel,params.gapStream,params.gapFirst,params.gapLast])
  function choose(rows,include) {
    const next=new Map(selected)
    for(const row of rows) {
      if(!include)next.delete(row.id)
      else {
        const {id,account,generation,digest,attempts,version,revision}=row
        next.set(id,{id,account,generation,digest,attempts,version,revision})
      }
    }
    select(next)
  }
  async function prepare(items) {
    if(busy)return
    lock(true);setError('')
    try {review(await request('retryPlan',{...params,all:!items,items}))}
    catch(e) {setError(e.message)}
    finally {lock(false)}
  }
  const changed=()=>{
    select(new Map())
    reload(n=>n+1)
    refresh().catch(e=>setError(e.message))
  }
  const source=params.account==null?info.feeds[0]:info.feeds.find(f=>f.account===params.account)
  const accounts=info.feeds.map(f=><option key={f.account} value={f.account}>{name(f.account)}</option>)
  const knownAccount=params.account==null||source||params.account==='*'||info.seats.some(x=>x.account===params.account)
  const search=placeholder=><label class="find"><Search/><input type="search" placeholder={placeholder} value={params.search||''} onInput={e=>filter({search:e.currentTarget.value})}/></label>
  const paging=<Pager offset={params.offset||0} total={result.total||0} onChange={offset=>query({...params,offset})}/>
  const item=dialog?.method
  const gapAccount=item==='gaps'&&result.accounts?.find(a=>a.account===dialog.account&&a.generation===dialog.generation)
  const gapSource=gapAccount&&result.rows.find(r=>r.stream===dialog.stream)
  const field=(key,label,attrs={})=><label class="field">{label}<input required {...attrs} value={dialog[key]??''} onInput={e=>show({...dialog,[key]:e.currentTarget.value})}/></label>
  const errorLine=error&&<p role="alert" class="attention">{error}</p>
  return <Page class="automation" title="自动化中心" icon={Robot} subtitle={tab==='ai'?'模型任务单独授权':info.background?'后台执行已开启':'后台执行已暂停'}
    actions={<>
      <button class="icon" aria-label="刷新自动化中心" onClick={()=>reload(n=>n+1)}><RotateCcw/></button>
      {tab!=='ai'&&<button class="btn" disabled={busy} onClick={()=>run('config',{background:!info.background})}>{info.background?'暂停后台':'恢复后台'}</button>}
      {tab==='rules'&&<button class="btn primary" disabled={busy} onClick={()=>show({method:'rule',days:1,segment:info.segments[0]})}>新建规则</button>}
    </>}>
    <Tabs items={[[ 'rules','规则管理'],...(!demo&&!trial?[[ 'ai','AI 自动化']]:[]),['feeds','本地接收'],['batches','处理批次',info.failed||null],['sync','接收诊断'],['history','执行历史'],['suggestions','助理建议'],['templates','跟进模板']]}
      value={tab==='filing'?'sync':tab} onChange={key=>open(key,key==='batches'?{current:true}:{})}/>
    {!dialog&&errorLine}
    {tab==='ai'&&active&&!demo&&!trial&&<AiAutomation key={(params.account||'')+'/'+nonce} initial={params.account} {...{go,openChat,refresh,revision}}/>}
    {tab==='rules'&&<>
      <div class="automation-note"><span>同一规则对每位客户只创建一次跟进。群事件和阅读回执按来源分别处理。</span>
        <button class="link" onClick={()=>open('history')}>查看执行历史</button></div>
      {!!params.rule&&<div class="toolbar"><span>当前规则 #{params.rule}</span><button class="link" onClick={()=>open('rules')}>显示所有规则</button></div>}
      <Grid rows={params.rule?info.rules.filter(r=>r.id===params.rule):info.rules} headers={['跟进事项','触发条件','到期','状态','执行记录','操作']}>{r=><>
        <td>{r.title}</td><td>{r.segment}</td><td>{due(r.days)}</td><td><span class={r.enabled?'status':''}>{r.enabled?'已启用':'已暂停'}</span></td>
        <td><button class="link" onClick={()=>open('history',{rule:r.id})}>{r.count} 项</button></td>
        <td class="auto-actions">
          <button class="link" disabled={busy} onClick={()=>run('preview',r)}>预览命中</button>
          <button class="link" disabled={busy} onClick={()=>run('enable',{id:r.id,enabled:!r.enabled})}>{r.enabled?'暂停':'启用'}</button>
          {r.enabled&&<button class="link" disabled={busy} onClick={()=>run('execute',{id:r.id})}>立即执行</button>}
        </td>
      </>}</Grid>
      <div class="toolbar automation-defaults">
        <label><input type="checkbox" checked={!!info.quick} disabled={busy} onChange={e=>run('config',{quick:e.currentTarget.checked})}/> 快速录入时默认安排次日跟进</label>
        <label><input type="checkbox" checked={!!info.stale} disabled={busy} onChange={e=>run('config',{stale:e.currentTarget.checked})}/> 提醒超过 3 天未跟进的热聊客户</label>
        {info.stale&&<button class="link" onClick={()=>run('reminders')}>查看名单 {info.untouched} 人</button>}
        <button class="link" onClick={()=>go('tasks',{tab:'已逾期'})}>已逾期 {info.overdue||0} 项</button>
      </div>
      <details class="automation-facts"><summary>系统校验与备份</summary>
        <p>客户导入会核对号码与来源渠道。同号只补空白，异常行留待复核。手机号登记使用独立台账。</p>
        <p>批量写入保留变更前的记录。还原资料库前先生成回退副本。{info.backupMinutes?'每 '+info.backupMinutes+' 分钟定时备份。':'定时备份未开启。'}</p>
        <div class="toolbar"><button class="link" onClick={()=>go('governance')}>复核导入记录</button>
          <button class="link" onClick={()=>go('maintenance',{tab:'backups'})}>管理加密备份</button>
          <button class="link" onClick={()=>go('customers',{tab:'快速录入'})}>快速录入客户</button></div>
      </details>
    </>}
    {tab==='feeds'&&<>
      <div class="toolbar">
        <select aria-label="接收账号" disabled={busy} value={source?.account??'-'} onChange={e=>filter({account:e.currentTarget.value})}>
          {!source&&<option disabled value="-">请选择接收账号</option>}{accounts}</select>
        {source&&<button class="link" onClick={()=>open('sync',{account:source.account})}>核对接收进度</button>}
        <button class="link" onClick={()=>go('accounts')}>管理账号</button>
        {info.background&&<button class="btn" disabled={busy} onClick={()=>run('tick')}>检查目录并执行规则</button>}
      </div>
      {source?<Intake key={source.account+'/'+source.generation+'/'+source.version} {...{source,run,busy,open}}/>:
        <Empty>{info.feeds.length?'此账号已不可用，请重新选择。':'请先添加本地账号。'}</Empty>}
    </>}
    {tab==='sync'&&<CaptureStatus {...{result,open,run,busy,go,receipt,paging}}/>}
    {tab==='filing'&&<Filing {...{result,open,go,demo}} account={params.account}/>}
    {tab==='batches'&&<>
      <div class="toolbar">
        <select aria-label="批次账号" disabled={busy||!!params.gapStream} value={params.account??'*'} onChange={e=>filter({account:e.currentTarget.value,generation:undefined})}>
          <option value="*">全部账号</option>{accounts}
          {info.seats.map(x=><option key={x.account} value={x.account}>{channels[x.role]} {x.account}</option>)}
          {!knownAccount&&<option value={params.account}>历史账号 {params.account||'监控号'}</option>}
        </select>
        <select aria-label="批次来源" disabled={busy} value={params.channel||''} onChange={e=>filter({channel:e.currentTarget.value})}>
          <option value="">全部来源</option>{Object.entries(channels).filter(([key])=>!params.gapStream||key==='packet'||key==='directory')
            .map(([key,label])=><option key={key} value={key}>{label}</option>)}</select>
        <select aria-label="批次状态" disabled={busy||!!params.gapStream} value={params.state||''} onChange={e=>filter({state:e.currentTarget.value})}><option value="">全部状态</option>
          {['失败','已处理','已恢复'].map(v=><option key={v}>{v}</option>)}</select>
        {search('文件、来源、日期、摘要或失败原因')}
        {!params.gapStream&&(params.generation!=null||params.current)&&<button class="link" onClick={()=>filter({generation:undefined,current:false})}>显示历次绑定</button>}
      </div>
      {params.gapStream&&<div class="toolbar gap-filter">
        <strong class="capture-stream">{params.gapStream} · {params.gapFirst}–{params.gapLast}</strong>
        <span>只显示来源已核实且与此缺口重叠的失败包。没有失败记录时请向来源补取。</span>
        <button class="link" onClick={()=>open('sync',{account:params.account})}>返回接收诊断</button>
        <button class="link" onClick={()=>open('batches',{account:params.account,generation:params.generation})}>显示该绑定全部批次</button>
      </div>}
      {result.totals&&<div class="queue-info batch-counts" role="status">
        <strong>共 {result.total} 批</strong>
        <span>处理 {result.totals.applied} 条</span><span>接收时待核对 {result.totals.pending} 条</span>
        <span>跳过 {result.totals.skipped} 条</span>
        {result.totals.latest&&<span>最近处理成功 {result.totals.latest}</span>}
      </div>}
      {!!result.failures&&<div class="queue-bar">
        <label><input type="checkbox" checked={allOnPage} disabled={!eligible.length||busy}
          onChange={e=>choose(eligible,e.currentTarget.checked)}/>全选本页目录</label>
        <button class="btn" disabled={busy||!selected.size} onClick={()=>prepare([...selected.values()])}>重试所选 {selected.size} 项</button>
        <button class="btn" disabled={busy} onClick={()=>prepare()}>重试筛选内全部目录</button>
        {!!selected.size&&<button class="link" onClick={()=>select(new Map())}>清空选择</button>}
        <small>筛选内 {result.failures} 项失败 · 仅已授权目录可批量重试</small>
      </div>}
      <Grid headers={['选择','文件与账号','状态与原因','接收时间','处理 / 待核对 / 跳过','覆盖区间','操作']} rows={result.rows} empty="没有符合条件的接收批次">{r=>{
        const seat=r.channel==='vip'||r.channel==='support'
        const source=r.channel==='waha'?(r.file.startsWith('设备直连')?'设备直连':'WAHA'):channels[r.channel]
        const feed=!seat&&info.feeds.find(x=>x.account===r.account)
        const packet=r.receipt||r.failedPacket
        return <>
        <td>{ready(r)&&<input type="checkbox" aria-label={'选择批次 '+r.id} checked={selected.has(r.id)} disabled={busy}
          onChange={e=>choose([r],e.currentTarget.checked)}/>}</td>
        <td title={r.digest}><strong>{r.file||'目录检查'}</strong>
          <small>{seat?r.account:name(r.account)} · #{r.id} · {source} · 第 {r.generation} 代</small>
          {packet&&<small class="capture-stream">{packet.stream} · {r.receipt?'已收序号':'原包声明'} {packet.first}–{packet.last} / {packet.through}</small>}</td>
        <td><span class={'status'+(r.state==='失败'?' attention':'')}>{r.state}</span>
          {r.reason&&<small class="batch-reason">{r.state==='已恢复'?'原失败原因 · ':''}{r.reason}</small>}
          {r.state==='失败'&&r.blocked&&<small class="attention">{r.blocked}</small>}</td>
        <td>{r.stamp}<small>尝试 {r.attempts} 次 · {r.state==='已处理'?'接收 '+r.received:r.state==='已恢复'?'已重新处理':'本批未写入'}</small></td>
        <td>{r.applied} / {r.pending} / {r.skipped}
          {!!r.skipped&&<small>{skipReason(r)}</small>}
        </td><td>{r.started||'—'}<small>{r.ended}</small></td>
        <td class="auto-actions">{r.state==='失败'&&!r.blocked&&<button class="link" disabled={busy} onClick={()=>{
          if(r.folder)return prepare([r])
          setError('');show({...r,method:'retry'})
        }}>{r.folder?'重试':'重新选择文件'}</button>}
          {seat?<button class="link" onClick={()=>go('accounts',{tab:'accounts',role:r.channel,code:r.account})}>查看账号</button>:
            feed&&feed.generation===r.generation?
              r.channel==='waha'&&!r.account?<button class="link" onClick={()=>go('groups')}>查看群组</button>:
              r.channel==='waha'?<button class="link" onClick={()=>go('enrich',{tab:'coverage',account:r.account})}>归档核对</button>:
                <button class="link" onClick={()=>open('feeds',{account:r.account})}>接收范围</button>:<small>历史绑定</small>}</td>
      </>}}</Grid>{paging}
      {plan&&<RetryQueue plan={plan} active={active} changed={changed} close={()=>review(null)}/>}
    </>}
    {tab==='history'&&<>
      <div class="toolbar">
        <select aria-label="筛选规则" value={params.rule||0} onChange={e=>filter({rule:Number(e.currentTarget.value)})}><option value="0">全部规则</option>
          {info.rules.map(r=><option value={r.id} key={r.id}>{r.title}</option>)}</select>
        <select aria-label="触发条件" value={params.segment||''} onChange={e=>filter({segment:e.currentTarget.value})}><option value="">全部条件</option>
          {info.segments.map(v=><option key={v}>{v}</option>)}</select>
        <select aria-label="任务状态" value={params.status||''} onChange={e=>filter({status:e.currentTarget.value})}><option value="">全部状态</option>
          {['待跟进','已完成','已忽略'].map(v=><option key={v}>{v}</option>)}</select>
        {search('客户、号码或触发来源')}
      </div>
      <Grid rows={result.rows} headers={['执行时间','规则与来源','客户','跟进任务','到期日','关联原单']} empty="还没有匹配的执行记录">{r=><>
        <td>{r.stamp}</td><td><button class="link" onClick={()=>open('rules',{rule:r.rule})}>{r.title}</button><small>{r.segment} · {r.source}</small></td>
        <td><button class="link" onClick={()=>go('customers',{customerId:r.customerId})}>{r.name||r.phone}</button></td>
        <td><button class="link" onClick={()=>go('tasks',{customerId:r.customerId,taskId:r.taskId})}>#{r.taskId} · {r.status}</button></td><td>{r.due}</td>
        <td>{r.entryId?<button class="link" onClick={()=>go('business',{customerId:r.customerId,entryId:r.entryId})}>#{r.entryId} {r.entry}</button>:
          r.status==='待跟进'?<button class="link" disabled={busy} onClick={()=>run('entries',r)}>关联原单</button>:'—'}</td>
      </>}</Grid>{paging}
    </>}
    {tab==='suggestions'&&<>
      <div class="toolbar"><label><input type="checkbox" checked={!!info.suggest} disabled={busy} onChange={e=>run('config',{suggest:e.currentTarget.checked})}/> 启用助理分配建议</label>
        {info.suggest&&search('客户、来源页面或助理')}</div>
      <p>同一渠道和页面至少有 5 份有效档案，且同一助理占比达到 70% 才推荐。确认后才会更新未锁定的档案。</p>
      {info.suggest&&<><Grid headers={['客户','来源页面','建议助理','已有归属','操作']} rows={result.rows} empty="暂无需要确认的归属">{r=><>
        <td><button class="link" onClick={()=>go('customers',{customerId:r.customerId})}>{r.name}</button></td>
        <td>{r.page}<small>{r.channel}</small></td><td>{r.assistant}</td><td>{r.hits} / {r.samples} 位客户</td><td><button class="btn" disabled={busy} onClick={()=>run('assign',r)}>确认归属</button></td>
      </>}</Grid>{paging}</>}
    </>}
    {tab==='templates'&&<>
      <div class="toolbar"><button class="btn primary" onClick={()=>show({method:'template'})}>新建模板</button>
        <small>在跟进中心登记回访时选用</small></div>
      <Grid headers={['名称','跟进结果','操作']} rows={result.rows} empty="还没有跟进结果模板">{r=><>
        <td>{r.title}</td><td class="template-body">{r.body}</td><td class="auto-actions">
          <button class="link" onClick={()=>show({...r,method:'template'})}>编辑</button>
          <button class="link" onClick={()=>show({...r,method:'template',remove:true})}>删除</button></td>
      </>}</Grid>
    </>}
    {dialog&&<Modal title={{gaps:'缺失序号',retry:'重试接收',rule:'新建规则',preview:'预览命中',entries:'关联业务原单',reminders:'超过 3 天未跟进的热聊客户',template:dialog.remove?'删除模板':'跟进模板'}[item]} close={close}>
      {errorLine}
      {item==='gaps'&&<>
        <p class="capture-stream">{name(dialog.account)} · {dialog.stream} · 共 {dialog.total} 段</p>
        {!!dialog.total&&<p>每段模板只预填第一条序号。补收前请先核对失败批次，避免重复提交。</p>}
        <Grid rows={dialog.rows} headers={['起始序号','结束序号','缺失条数','补收']} empty="已补齐声明范围">{r=><>
          <td>{r.first}</td><td>{r.last}</td><td>{r.count}</td>
          <td class="auto-actions">
            <button class="link" disabled={busy||!gapSource||!canReceive(gapAccount)}
              onClick={()=>downloadPacket(result,gapAccount,dialog.stream,r.first,gapSource.through)}>下载模板</button>
            <button class="link" disabled={busy} onClick={()=>open('batches',{account:dialog.account,generation:dialog.generation,
              state:'失败',gapStream:dialog.stream,gapFirst:r.first,gapLast:r.last})}>查失败批次</button>
          </td>
        </>}</Grid>
        <Pager total={dialog.total} offset={dialog.offset||0} onChange={offset=>run('gaps',{account:dialog.account,generation:dialog.generation,stream:dialog.stream,offset})}/>
        <div class="form-actions"><button class="btn" onClick={close}>返回诊断</button></div>
      </>}
      {item==='retry'&&<>
        <div class="retry-info">
          <h3>{name(dialog.account)} · 批次 #{dialog.id}</h3>
          <p>{dialog.file} · 已尝试 {dialog.attempts} 次</p>
          {dialog.failedPacket&&<p>修正包须保留来源 {dialog.failedPacket.stream}、序号 {dialog.failedPacket.first}–{dialog.failedPacket.last} 和声明上限 {dialog.failedPacket.through}。</p>}
          <p class="attention">{dialog.reason}</p>
        </div>
        <div class="toolbar intake-file">
          <label class="btn"><FileUp/>选择修正后的文件<input type="file" accept=".json" disabled={busy}
            onChange={e=>show({...dialog,replacement:e.currentTarget.files[0]})}/></label>
          <small>{dialog.replacement?.name||'JSON · 最大 16 MB'}</small>
        </div>
        <p>仅重试该批次。相同内容不会重复写入。</p>
        <div class="form-actions"><button class="btn" disabled={busy} onClick={close}>取消</button>
          <button class="btn primary" disabled={busy||!dialog.replacement} onClick={()=>run('retry',dialog)}>确认重试</button></div>
      </>}
      {item==='reminders'&&<>
        <Grid headers={['客户','最近回访或建档','操作']} rows={dialog.rows} empty="没有超过 3 天的热聊客户">{r=><>
          <td>{r.name||r.phone}</td><td>{r.day.slice(0,10)}</td><td><button class="link" onClick={()=>{close();go('tasks',{customerId:r.customerId})}}>查看跟进</button></td>
        </>}</Grid>
        <Pager total={dialog.total} offset={dialog.offset||0} onChange={offset=>run('reminders',{offset})}/>
      </>}
      {item==='preview'&&<>
        <p>{dialog.title} · 可创建 {dialog.count}{dialog.more?' 以上':''} 项跟进，最多显示前 50 位。</p>
        <Grid headers={['客户','手机号','触发来源']} rows={dialog.rows} empty="暂无新命中">{r=><><td>{r.name}</td><td>{r.phone}</td><td>{r.source}</td></>}</Grid>
        <div class="form-actions"><button class="btn" onClick={close}>返回</button>
          <button class="btn primary" disabled={busy} onClick={()=>dialog.enabled?run('execute',{id:dialog.id}):run('enable',{id:dialog.id,enabled:true})}>{dialog.enabled?'立即执行':'启用规则'}</button></div>
      </>}
      {item==='entries'&&<Grid headers={['业务','原单','日期','操作']} rows={dialog.rows} empty="当前客户暂无可关联原单">{r=><>
        <td>{r.kind}</td><td>{r.title}</td><td>{r.day}</td><td><button class="link" disabled={busy} onClick={()=>run('link',{taskId:dialog.taskId,version:dialog.version,entryId:r.id})}>确认关联</button></td>
      </>}</Grid>}
      {(item==='rule'||item==='template')&&<form class="form-grid" onSubmit={e=>{e.preventDefault();run(item,{...dialog,days:Number(dialog.days||0)})}}>
        {dialog.remove?<p class="wide">删除「{dialog.title}」？已登记的回访结果会保留。</p>:<>
          <div class="wide">{field('title',item==='rule'?'跟进事项':'模板名称',{maxLength:120})}</div>
          {item==='rule'?<>
            <label>触发条件<select value={dialog.segment} onChange={e=>show({...dialog,segment:e.currentTarget.value})}>
              {info.segments.map(v=><option key={v}>{v}</option>)}</select></label>
            {field('days','几天后到期',{type:'number',min:0,max:90})}
            <small class="wide">新规则默认暂停。启用后会处理已有的匹配记录，每次最多 500 项。</small>
          </>:<label class="wide">跟进结果<textarea required rows="4" maxLength="1000" value={dialog.body||''} onInput={e=>show({...dialog,body:e.currentTarget.value})}/></label>}
        </>}
        <div class="form-actions"><button type="button" class="btn" onClick={close}>取消</button><button class="btn primary" disabled={busy}>{dialog.remove?'确认删除':item==='rule'?'保存为暂停':'保存'}</button></div>
      </form>}
    </Modal>}
  </Page>
}
