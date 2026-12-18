import { useEffect, useRef, useState } from 'preact/hooks'
import { call, trial } from './api.js'
import { User, Users, Search, Settings, FileUp, PanelLeft, RotateCcw, Bell, CircleAlert, Eye, EyeSlash, Review, Plus } from './icons.js'
import { Page, Tabs, Modal, Pager, Empty, collectPages, exportCsv, exportWorkbook } from './modules.jsx'
import { Avatar } from './overview.jsx'
import { avatarUrl } from './data.js'
import { portraitThumbnail } from './device-portraits.jsx'
import { fileData, parseText } from './customers.jsx'
import { LegacyRosters } from './legacy-rosters.jsx'
import { CatalogBridge } from './catalog-bridge.jsx'
import { GroupSync, RosterCheck } from './group-sync.jsx'
import { GroupActions } from './group-actions.jsx'
import './groups.css'

const api=(action,args)=>call('groups.'+action,args)
const feedIssue=m=>m?.stale?'接收范围待重新授权':m?.paused?'文件接收暂停':''
const roles={member:'成员',admin:'管理员',owner:'群主'}
const policies={unknown:'发言权限未知',all:'全员可发言',admins:'仅管理员可发言'}
const kinds={baseline:'名册观察',join:'进群',rejoin:'再次进群',leave:'退群',remove:'被移除'}
const statuses={applied:'已写入',pending:'待核对',ignored:'已忽略',stale:'重复或过期',excluded:'已排除'}
const states={unknown:'未知',delivered:'已送达',unread:'明确未读',read:'已读'}
const labels={members:'成员名册',events:'进退动态',identity:'身份核对',tracks:'指定阅读',targets:'回执明细',speech:'群发言',exclusions:'排除号码',log:'排除记录'}
const titles={save:'群组设置',roster:'录入名册',event:'人工登记',resolve:'核实成员身份',track:'指定消息',speech:'登记发言',receipt:'登记回执',exclude:'批量排除',detail:'事件详情'}
const en={
  群组覆盖核对:'Coverage',预览目标:'Check targets',确认追踪:'Confirm tracking',全部客户:'All customers',仅VIP:'VIP only',非VIP:'Non-VIP',
  群组监控:'Groups',群目录:'Group list',最近动态:'Recent activity',群名称:'Group name',在群人数:'Member count',待处理数:'Pending count',
  仅待处理:'Pending only',群组设置:'Group settings',刷新群目录:'Refresh groups',收起群目录:'Hide group list',展开群目录:'Show group list',
  监控号设置:'Monitor settings',登记群组:'Add group',录入名册:'Import roster',人工登记:'Record event',待确认:'Alerts',接收失败:'Failed imports',
  导出群摘要:'Export groups',目录宽度:'List width',在群:'Members',已退群:'Left',今日进群:'Joined today',今日离群:'Left today',
  热聊:'Engaged',已核实入金:'Confirmed deposits',成员名册:'Members',进退动态:'Events',身份核对:'Verification',指定阅读:'Read receipts',
  回执明细:'Receipt details',群发言:'Group messages',排除号码:'Exclusions',当前排除:'Excluded numbers',变更记录:'History',
  返回群组:'Back to groups',批量排除:'Exclude numbers',指定全体成员阅读:'Track all members',指定所选成员阅读:'Track selection',
  全部状态:'All statuses',全部角色:'All roles',全部事件:'All events',在群状态:'Membership',角色筛选:'Filter by role',
  事件类别:'Event type',处理状态:'Status',开始日期:'From',结束日期:'To',按时间排序:'Sort by date',按姓名排序:'Sort by name',
  成员:'Member',群主:'Owner',管理员:'Admin',名册观察:'Roster',进群:'Join',退群:'Leave',再次进群:'Rejoin',被移除:'Removed',
  动态:'Events',登记发言:'Log message',详情:'Details',原事件:'Open event',核实身份:'Verify',忽略:'Ignore',解除:'Restore',
  确认提醒:'Acknowledge',待确认提醒:'Open alerts',已确认提醒:'Acknowledged alerts',返回提醒列表:'Back to alerts',
  已写入:'Saved',待核对:'Review',已忽略:'Ignored',已排除:'Excluded','重复或过期':'Duplicate or old',
  返回列表:'Back',导出筛选结果:'Export results',登记指定消息:'Track message',停止:'Stop',继续:'Resume',
  登记回执:'Record receipt',已读:'Read',未知:'Unknown',已送达:'Delivered',明确未读:'Unread',已确认:'Confirmed',
  '群名、标识或渠道':'Group, ID or channel',查找当前列表:'Search list',全选本页:'Select page',重试:'Retry',确认:'Confirm',
  '成员 / 号码':'Member / phone',角色:'Role',状态:'Status',最近记录:'Last update',操作:'Actions','时间 / 事件':'Time / event',
  未获取姓名:'Name unavailable',未获取头像:'Photo unavailable',群昵称:'Group nickname',
  '成员 / 来源号码':'Member / source','追踪名称 / 消息编号':'Tracking / message',登记时间:'Logged',目标人数:'Targets',
  确认已读:'Confirmed read',号码:'Phone',回执:'Receipt',回执时间:'Received','时间 / 来源':'Time / source',
  发言内容:'Message',原因:'Reason',排除时间:'Excluded',动作:'Change',备注:'Notes',处理时间:'Time',
  '演示名册 · 未连接真实平台':'Demo roster · Offline','专用监控号':'Monitor','仅本机登记，未连接平台':'Local records · Offline',
  已关联:'Linked',其他群:'Other groups',提醒待确认:'Open alert',提醒已确认:'Acknowledged',群列表排序:'Sort groups',
  标识待核验:'Unverified ID',已纳入监测范围:'In monitoring scope',暂停监测:'Paused',未登记标识:'Missing ID',未填渠道:'No channel',
  从旧目录核实编号:'Match ID from directory',在群记录较早:'Older active records',
  发言权限未知:'Posting permissions unknown',全员可发言:'Everyone can post',仅管理员可发言:'Admins only',
  仅此客户:'Selected customer',指定记录:'Selected record',无回执时保留未知:'No receipt means status unknown',
  重试筛选内全部待核对项:'Retry all matching items',确认筛选内全部提醒:'Acknowledge all matching alerts',
  号码待核实:'Phone unverified',指定消息:'Track message',核实成员身份:'Verify member',事件详情:'Event details',
  保存:'Save',确认写入:'Confirm',确认关联:'Confirm link',关闭:'Close',取消:'Cancel',预览:'Preview',
  本机别名:'Local alias',稳定群标识:'Stable group ID',建档渠道:'Channel',发言权限:'Posting rights',
  事件:'Event',成员姓名:'Member name',来源成员标识:'Source member ID',沿用名册:'Use roster',
  来源事件编号:'Source event ID',来源及依据:'Source and evidence',已核实的号码:'Verified phone',来源消息编号:'Source message ID',
  追踪名称:'Label',排除原因:'Reason for exclusion','时间（留空按当前时间）':'Time (default: now)',明确回执:'Receipt'
}
const options=(map,t=x=>x)=>Object.entries(map).map(([key,label])=><option key={key} value={key}>{t(label)}</option>)
const code=()=>Array.from(crypto.getRandomValues(new Uint32Array(4)),n=>n.toString(16).padStart(8,'0')).join('')
const empty={rows:[],total:0}
const summary=r=>r.invalid!=null ? '可处理 '+r.count+' · 重复 '+r.duplicates+' · 无效 '+r.invalid :
  r.created!=null ? '已匹配 '+r.count+' · 新建档案 '+r.created+' · 待核对 '+r.pending+' · 排除 '+r.excluded+' · 重复或过期 '+(r.duplicates+r.stale)
  : r.synced?'已同步 '+r.synced+' 份客户资料':r.count===0?'没有新的变动':'已保存'

const columns={
  group:['群标识','稳定群标识','群组标识','群编号','群号','群id','群组id','群jid','jid','groupjid','groupid','externalid'],
  title:['群名','群名称','群组名称','群组名','groupname'],alias:['别名','本机别名','本地别名'],
  channel:['渠道','来源渠道','建档渠道'],name:['姓名','名称','成员','昵称','成员姓名','群昵称','成员昵称','群成员','成员名称','nickname','displayname','membername'],
  photo:['头像','成员头像','头像数据','avatardata'],
  phone:['手机号','手机','电话','联系电话','电话号码','手机号码','号码','成员号码','whatsapp','mobile','phonenumber','memberphone'],
  identity:['来源标识','成员标识','成员id','来源成员标识','成员jid','用户id','标识','memberid','memberjid','lid'],
  accountId:['accountid','监控账号','所属账号'],isExcluded:['isexcluded','已排除'],manualLocked:['manuallocked','人工锁定'],
  role:['角色','群角色','身份','成员角色','memberrole'],state:['在群状态','是否在群','状态','群状态','成员状态','事件','事件类型','进退群','status'],stamp:['观察时间','采集时间','名册时间']
}
const headers=new Map(Object.entries(columns).flatMap(([key,names])=>[key,...names].map(n=>[n,key])))
const toRole=new Map([['群主','owner'],['superadmin','owner'],['管理员','admin'],['成员','member'],['普通成员','member'],['群成员','member']])
function extract(sheet,local) {
  const first=sheet.rows.findIndex(row=>row.some(Boolean))
  if(first<0)return []
  const labels=sheet.rows[first]
  if(labels.some(h=>['手机位置','设备编号','设备名称','接码渠道'].includes(h)))
    throw Error('这是独立号码清单，请在“手机号登记”中导入。')
  const normalized=labels.map(h=>h.toLowerCase().replace(/[\s_-]/g,''))
  let keys=normalized.map(h=>headers.get(h))
  const header=keys.some(k=>['group','title','phone','identity','name'].includes(k))
  if(!header && !local) throw Error('请在第一行标明群标识、群名称和成员资料，或先选定群组再录入名册。')
  if(!header) keys=['phone','name','identity','role']
  if(keys.includes('group')&&!keys.includes('title')&&!keys.includes('phone')&&!keys.includes('identity'))
    keys=keys.map(k=>k==='name'?'title':k)
  const used=keys.filter(Boolean)
  if(new Set(used).size!==used.length) throw Error('表头中有重复字段，请每项只保留一列。')
  const directory=!used.some(k=>['name','phone','identity','role'].includes(k))
  const legacy=normalized.includes('groupjid'),hasAccount=keys.includes('accountId')
  const legacyMember=normalized.includes('memberjid')||normalized.includes('memberphone')
  const rows=[]
  for(let i=first+Number(header);i<sheet.rows.length;i++) {
    let cells=sheet.rows[i]
    if(!cells.some(Boolean)) continue
    if(!header){
      if(cells.length===1) {
        const match=cells[0].match(/(?:^|\s)(\+?\d[\d ()-]{5,20}\d)(?=$|\s)/)
        cells=match?[match[1],cells[0].replace(match[1],'').trim()]:['',cells[0]]
      }
      else if(/^[+\d][\d ()-]+$/.test(cells[1])&&!/^[+\d]/.test(cells[0]))
        cells=[cells[1],cells[0],...cells.slice(2)]
      if(cells.length===3 && toRole.has(cells[2])) cells=[cells[0],cells[1],'',cells[2]]
    }
    const row={sheet:sheet.name,line:i+1,directory}
    keys.forEach((key,j)=>{if(key && cells[j])row[key]=cells[j]})
    if(row.role)row.role=toRole.get(row.role.toLowerCase())||row.role.toLowerCase()
    if(legacy)row.legacy=true
    if(legacyMember)row.legacyMember=true
    if(hasAccount&&!row.accountId)row.accountId=''
    if(row.stamp && /^\d{4}-\d\d-\d\d$/.test(row.stamp))row.stamp+=' 00:00'
    rows.push(row)
  }
  return rows
}

async function sheetsFor(file) {
  if(!file.size||file.size>12*1024*1024)throw Error('请选择有内容且不超过 12 MB 的文件。')
  if(!/\.xls[xmb]?$/i.test(file.name))return [{name:file.name,rows:await parseText(await file.text())}]
  let token=''
  try {
    const size=768*1024
    for(let offset=0;offset<file.size;offset+=size){
      const data=(await fileData(file.slice(offset,offset+size))).split(',')[1]
      token=(await call('customers.stage',{token,offset,data,size:file.size})).token
    }
    return (await call('customers.excel',{name:file.name,token})).sheets
  } catch(e) {
    if(token)await call('customers.discard',{token})
    throw e
  }
}

const disposition=r=>r.status==='跳过'?r.reason:r.status
function DirectorySummary({report,stamp,counts}){
  const [copy,setCopy]=useState('')
  const summary=[report.origin+' · '+stamp,...Array.from(counts,([k,n])=>k+' '+n+' 条')].join('\n')
  return <div class="grp-summary grp-catalog">
    <strong>{report.origin} · 可写入 {report.changed} 条，跳过 {report.skipped} 条</strong>
    <button type="button" class="link" onClick={async()=>{
      try{await navigator.clipboard.writeText(summary);setCopy('已复制分类统计，不含群名称和编号。')}
      catch{setCopy('请选中下方统计手动复制。')}
    }}>复制核验统计</button>
    <p>仅核对本次目录，不会移除未出现的群或推断成员离群。</p>
    {copy&&<p role="status">{copy}</p>}
    {copy.includes('手动')&&<textarea aria-label="核验统计" readOnly value={summary} onFocus={e=>e.currentTarget.select()}/>}
  </div>
}

function Roster({type,group,generation,monitor,record,close,saved,setup,demo}) {
  const verify=type==='verify',local=type!=='import',binding=!local&&!!record
  const [text,setText]=useState(''),[book,setBook]=useState(null),[stamp,setStamp]=useState('')
  const [mode,toggle]=useState(binding?1:0),[json,loadJson]=useState(''),[confirmed,confirm]=useState(false)
  const [backup,setBackup]=useState(true)
  const catalog=mode===1,rosters=mode===2
  const access={generation,monitorRevision:monitor?.revision,feedVersion:monitor?.feedVersion}
  async function previewRoster(batch){
    const args={...access,...batch}
    confirm(false);search('');choose('');setOffset(0)
    setPending({args,report:await api('importPreview',args)})
  }
  const [outcome,choose]=useState(''),[query,search]=useState('')
  const canRead=monitor?.enabled&&!feedIssue(monitor)&&generation>0
  const [bridge,setBridge]=useState(null),[reading,setReading]=useState(false)
  const [title,setTitle]=useState(binding?record.name:''),[jid,setJid]=useState('')
  useEffect(()=>{
    if(!catalog||!canRead||trial||demo||bridge!==null)return
    setBridge(false)
    call('catalogBridge.info').then(r=>setBridge(r.available)).catch(()=>{})
  },[catalog,canRead])
  function fill({title,jid,stamp}){
    loadJson(JSON.stringify({op:'observe',title,jid}))
    setTitle(title);setJid(jid);setStamp(stamp.replace(' ','T'))
  }
  const [pending,setPending]=useState(null),[offset,setOffset]=useState(0)
  const [busy,setBusy]=useState(false),[error,setError]=useState('')
  const file=useRef(null)
  const run=async fn=>{
    if(busy)return
    setBusy(true);setError('')
    try {await fn()}catch(e){setPending(null);setError(e.message)}finally{setBusy(false)}
  }
  const preview=e=>{
    e.preventDefault()
    if(reading)return
    const form=new FormData(e.currentTarget)
    run(async()=>{
      const auth={...access,stamp}
      confirm(false);search('');choose('')
      if(catalog){
        const args={...auth,catalog:json,onlyTitle:title,onlyJid:jid,
          bindId:record?.id,bindVersion:record?.version}
        const report=await api('importPreview',args)
        if(binding&&report.changed)choose('补全标识')
        setOffset(0);setPending({args,report})
        return
      }
      const rows=verify?record.map(r=>({eventId:r.id,name:r.name,identity:r.identity,phone:form.get('p'+r.id).trim()})).filter(r=>r.phone):
        (book||[{name:'粘贴',rows:await parseText(text)}]).flatMap(s=>extract(s,local))
      if(!rows.length)throw Error(verify?'请填写至少一个已核实的号码。':'没有识别到有效数据行。')
      if(rows.length>10000)throw Error('请将表格拆分成每批 1 万行以内。')
      // A workbook may put its directory after its member sheets. Apply the channel before first filing.
      if(!verify)rows.sort((a,b)=>Number(b.directory)-Number(a.directory))
      const args={...auth,groupId:local?group.id:0,verify,rows,dated:!!stamp}
      const report=await api('importPreview',args)
      setOffset(0);setPending({args,report})
    })
  }
  const report=pending?.report
  const source=i=>catalog?{sheet:report.origin,line:i+1}:pending.args.rows[i]
  const counts=new Map(),visible=[]
  const find=query.trim().toLowerCase()
  report?.results.forEach((r,i)=>{
    const key=disposition(r)
    counts.set(key,(counts.get(key)||0)+1)
    if(outcome&&outcome!==key)return
    if(find&&![r.title,r.key,r.name,r.phone].some(v=>v?.toLowerCase().includes(find)))return
    visible.push(i)
  })
  return <Modal wide title={binding?'从旧目录核实编号':verify?'批量核实身份':local?'录入名册':'导入群目录与成员'} close={()=>{if(!busy)close()}}>
    <div class="grp-form" hidden={!!report} inert={busy}>
      {!local&&!binding&&<div class="grp-line">{['群表与名册','旧版群目录',...(!trial&&!demo?['旧库名册']:[])].map((label,i)=>
        <button type="button" class={'btn'+(mode===i?' primary':'')} aria-pressed={mode===i}
          onClick={()=>{toggle(i);setError('')}}>{label}</button>)}</div>}
      {rosters&&canRead?<LegacyRosters {...{run,monitor,access,setError}} preview={previewRoster}/>:<form class="grp-form" onSubmit={preview}>
      {local && <strong>{group.alias||group.name} · {group.externalId}</strong>}
      {catalog||rosters?(!canRead?<div class="grp-summary">
        <p>{!monitor?.enabled?'请先在账号管理中登记专用监控号，并授权接收可用群组。':monitor.stale?'专用监控号已更换，请重新确认接收范围。':'专用监控号已暂停文件接收，请先在自动化中心恢复接收。'}</p>
        <button class="link" type="button" onClick={setup}>{monitor?.enabled?'查看接收范围':'监控号设置'}</button>
      </div>:<>
        <strong>专用监控号 · {monitor.name} · 第 {generation} 代</strong>
        <p>仅接收旧 WS-Nexus 单群记录、群目录及知客群目录的名称和编号。每次最多 5,000 行，不含成员、密钥或消息。</p>
        {trial?<button type="button" class="btn" onClick={()=>{loadJson('[{"groupJid":"1234567890@g.us","name":"示例课程群"}]');setStamp('2026-01-01T10:00')}}>载入示例目录</button>:
        <label>选择旧目录 JSON<input type="file" disabled={reading} accept=".json" onChange={e=>{
          const f=e.target.files[0];e.target.value=''
          if(f)run(async()=>{loadJson('');if(f.size>2*1024*1024)throw Error('请使用 2 MiB 以内的目录。');loadJson(await f.text())})
        }}/></label>}
        <textarea aria-label="旧群目录" rows="4" readOnly={trial||reading} required value={json} onInput={e=>loadJson(e.currentTarget.value)}
          placeholder={'[{"groupJid":"1234567890@g.us","name":"示例课程群"}]'}/>
        <label>原目录观察时间<input type="datetime-local" disabled={reading} required step={1} value={stamp} onInput={e=>setStamp(e.target.value)}/></label>
        <div class="form-grid">
          <label>指定群名<input name="onlyTitle" readOnly={binding||reading} value={title} onInput={e=>setTitle(e.currentTarget.value)} maxLength={120} placeholder="单群记录必填"/></label>
          <label>指定群编号<input name="onlyJid" readOnly={reading} value={jid} onInput={e=>setJid(e.currentTarget.value)} required={binding} maxLength={180} placeholder="如 1234567890@g.us"/></label>
        </div>
        {bridge&&<CatalogBridge key={title} title={title.trim()} {...{access,reading,setReading,fill,setError}}/>}
        <p>{binding?'只补全这个群的编号，保留别名、渠道和监测设置。请独立核实完整编号，同名冲突不会写入。':'批量目录留空时核对全部群。填写的条件须同时相符，同名群请指定编号。'}</p>
      </>):verify?<><p>逐条填写已核实的号码，留空的记录继续待核对。请勿根据昵称猜测号码。</p>
        <div class="grp-verify">{record.map(r=><label key={r.id}>{r.name||'未知姓名'} · {r.identity||r.phone||'#'+r.id}
          <small>{r.reason}　{r.stamp}</small><input name={'p'+r.id} placeholder="已核实的号码" maxLength={48}/></label>)}</div>
      </>:<>
        <div class="grp-line">
          <input hidden type="file" accept=".csv,.txt,.tsv,.xls,.xlsx,.xlsm,.xlsb" ref={file} onChange={e=>{
            const f=e.target.files[0];e.target.value=''
            if(f)run(async()=>{setText('');setBook(null);setBook(await sheetsFor(f))})
          }}/>
          <button type="button" class="btn" onClick={()=>file.current.click()}><FileUp/>选择文件</button>
          {!local&&<button type="button" class="link" onClick={()=>run(()=>exportWorkbook('群目录',['群标识','群名称','本机别名','建档渠道'],[]))}>群目录模板</button>}
          <button type="button" class="link" onClick={()=>run(()=>exportWorkbook('群名册',[...(local?[]:['群标识','群名称','建档渠道']),'姓名','手机号','成员标识','角色'],[]))}>成员模板</button>
          <small>Excel、CSV、TSV、TXT · 12 MB 或 1 万行以内</small>
        </div>
        {book&&<strong>{book.length} 张表，含表头共 {book.reduce((sum,s)=>sum+s.rows.length,0)} 行</strong>}
        <textarea rows="5" aria-label="群组资料" value={text} onInput={e=>{setText(e.target.value);setBook(null)}}
          placeholder={local?'粘贴成员表，或每行填 手机号，姓名，成员标识，角色':'请带表头粘贴群目录或成员名单。群标识、群名称为必填列。'}/>
        <label>名单观察时间（留空按现在）<input type="datetime-local" step={1} value={stamp} onInput={e=>setStamp(e.target.value)}/></label>
        <p>只导入已获授权的记录。姓名和内嵌头像可补齐客户中心的空白资料，不加载外部图片链接。缺号留待核对，名册缺员不推断退群。</p>
      </>}
      <div class="form-actions"><button class="btn primary" disabled={busy||reading||(catalog||rosters)&&(!canRead||!json.trim())}>{busy?'处理中…':'预览'}</button></div>
      </form>}
    </div>
    {report&&<>
      {catalog?<DirectorySummary report={report} stamp={report.stamp} counts={counts}/>:
        <p class="grp-report" role="status">群组变更 {report.changed} · {summary(report)} · 跳过 {report.skipped}</p>}
      <div class="grp-line grp-review">
        <label class="find"><Search/><input type="search" placeholder={catalog?'群名或编号':'群名、编号、姓名或号码'}
          value={query} onInput={e=>{search(e.currentTarget.value);setOffset(0)}}/></label>
        <select aria-label="处理结果或跳过原因" value={outcome} onChange={e=>{choose(e.currentTarget.value);setOffset(0)}}>
          <option value="">全部结果 {report.results.length}</option>
          {Array.from(counts,([k,n])=><option value={k}>{k} · {n}</option>)}
        </select>
        <small>显示 {visible.length} 行，筛选只影响查看</small>
      </div>
      <div class={'module-table grp-preview'+(rosters?' grp-roster-preview':'')}><table>
        <thead><tr><th>来源</th><th>群名称 / 标识</th>{!catalog&&<th>姓名 / 号码</th>}<th>处理结果</th><th>{catalog?'核验依据':'依据或关联客户'}</th></tr></thead>
        <tbody>{visible.slice(offset,offset+50).map(i=>{
          const row=source(i),r=report.results[i]
          return <tr key={i}><td>{verify?'#'+row.eventId:row.sheet+' '+row.line}{rosters&&<small>{row.stamp}</small>}</td><td>{r.title}<small>{r.key}</small></td>
            {!catalog&&<td>{r.name} {roles[row.role]}<small>{r.phone||row.identity}</small></td>}
            <td><span class={'status'+(['跳过','待核对'].includes(r.status)?' attention':'')}>{r.status}</span></td>
            <td>{r.reason} {r.customer}</td></tr>
        })}</tbody>
      </table></div>
      <Pager offset={offset} total={visible.length} onChange={setOffset}/>
      {rosters&&<p><label><input type="checkbox" checked={backup} disabled={busy} onChange={e=>setBackup(e.currentTarget.checked)}/>写入前备份工作区</label></p>}
      {report.confirmMonitor&&report.skipped<report.results.length&&<label><input type="checkbox" checked={confirmed} disabled={busy}
        onChange={e=>confirm(e.currentTarget.checked)}/> 我已核实资料来自专用监控号「{monitor.name}」，{binding?'确认将 '+pending.args.onlyJid+' 绑定到本机群「'+record.name+'」':'同意写入上方可处理的记录'}</label>}
      <footer class="form-actions">
        <button class="link" disabled={busy} onClick={()=>exportCsv('群组导入预览',['来源','来源行','稳定群标识','群名称','处理结果','原因'],
          report.results.map((r,i)=>{const row=source(i);return [row.sheet||'事件',row.line||row.eventId,r.key,r.title,r.status,r.reason]}))}>导出完整预览</button>
        <button class="btn" disabled={busy} onClick={()=>setPending(null)}>返回修改</button>
        <button class="btn primary" disabled={busy||report.skipped===report.results.length||report.confirmMonitor&&!confirmed} onClick={()=>run(async()=>{
          if(rosters&&backup)await call('maintenance.backup')
          const result=await api('import',{...pending.args,confirmed,stamp:report.stamp,revision:report.revision})
          saved(result)
        })}>{busy?'处理中…':'确认写入 '+(report.results.length-report.skipped)+' 行'}</button>
      </footer>
    </>}
    {error&&<p role="alert" class="attention">{error}</p>}
  </Modal>
}

function Editor({type,record:r={},group,generation,targets,close,saved,t}) {
  const [busy,setBusy]=useState(false)
  const [error,setError]=useState('')
  const [preview,setPreview]=useState(null)
  const [source]=useState(code)
  const [kind,setKind]=useState(r.kind||'join')
  const closeDialog=()=>{if(!busy)close()}
  const input=(key,label,props={})=><label>{t(label)}<input name={key} maxLength={120} defaultValue={r[key]||''} {...props}/></label>
  const time=input('stamp','时间（留空按当前时间）',{type:'datetime-local',step:1,defaultValue:''})
  async function submit(e) {
    e.preventDefault()
    const data=new FormData(e.currentTarget)
    const args={groupId:group?.id,generation,...Object.fromEntries(data)}
    setBusy(true);setError('')
    try {
      if(type==='save') Object.assign(args,{id:r.id,version:r.version,watched:data.has('watched'),notify:data.has('notify')})
      if(type==='exclude') {args.phones=args.text.split(/[\r\n,，;；]+/).map(s=>s.trim()).filter(Boolean);delete args.text}
      if(type==='event') {
        args.source ||= source
        const image=data.get('photo')
        if(image?.size>2*1024*1024)throw Error('请选择 2 MB 以内的头像。')
        if(image?.size){
          args.photo=await fileData(image)
          const picture=new Image()
          picture.src=args.photo
          await picture.decode().catch(()=>{throw Error('图片无法读取。')})
        } else delete args.photo
      }
      if(type==='resolve') args.eventId=r.id
      if(type==='track') {
        args.own=data.has('own')
        if(targets.length) args.targets=targets
        if(!preview){setPreview(await api('trackPreview',args));return}
        Object.assign(args,{revision:preview.revision,stamp:preview.stamp})
      }
      if(type==='receipt') Object.assign(args,{trackId:r.trackId,customerId:r.customer})
      if(type==='speech') Object.assign(args,{customerId:r.customer,authorized:data.has('authorized')})
      if(type==='exclude' && !preview) {
        setPreview(await api('previewExclusions',args))
        return
      }
      const result=await api(type,args)
      saved(result)
    } catch(e) {setPreview(null);setError(e.message)} finally {setBusy(false)}
  }
  return <Modal title={t(type==='save'&&!r.id?'登记群组':titles[type])} close={closeDialog}>
    <form class="grp-form" onSubmit={submit} onInput={()=>setPreview(null)}>
      {type!=='save' && type!=='exclude' && <p>{group.alias||group.name} · {group.externalId}</p>}
      {type==='save' && <>
        <div class="form-grid">{input('name','群名称',{required:true})}{input('alias','本机别名')}
          {input('externalId','稳定群标识',{readOnly:!!r.externalId,maxLength:180,placeholder:'留空时等待核验'})}
          {input('channel','建档渠道')}
        </div>
        <label class="field">{t('发言权限')}（本机记录）<select name="policy" value={r.policy||'unknown'}>{options(policies,t)}</select></label>
        <label><input type="checkbox" name="watched" defaultChecked={r.watched!==0}/>纳入本机监测范围</label>
        <label><input type="checkbox" name="notify" defaultChecked={r.notify!==0}/>生成明确进退群提醒</label>
        <p>请核对群标识，保存后不能更改。设置建档渠道后会同步本群来源的客户，保留客户中心另行修改的渠道和锁定资料。</p>
        {r.observed&&<p>授权群目录最近记录于 {r.observed}</p>}
        {r.history?.length>0 && <details><summary>历史群名</summary>{r.history.map(x=><p>{x.stamp} · {x.name}</p>)}</details>}
      </>}
      {type==='exclude' && <>
        <label class="field">每行一个号码<textarea name="text" required rows="7" defaultValue={r.phones||''} placeholder="粘贴已核实的号码"/></label>
        <div class="field">{input('note','排除原因')}</div>
        <p>后续遇到这些号码时仅保留观察记录，跳过建档和群状态更新。</p>
        {preview && <p class="grp-summary" role="status">预览 · {summary(preview)}</p>}
      </>}
      {type==='event' && <div class="form-grid">
        <label>{t('事件')}<select name="kind" value={kind} onChange={e=>setKind(e.currentTarget.value)}>
          {options({join:'进群',leave:'退群',remove:'被移除'},t)}</select></label>
        {input('phone','号码')}{input('name','成员姓名')}{input('identity','来源成员标识',{maxLength:180})}
        <label>{t('角色')}<select name="role"><option value="">{t('沿用名册')}</option>{options(roles,t)}</select></label>
        {time}{input('source','来源事件编号',{placeholder:'留空自动编号'})}
        {input('evidence','来源及依据',{required:kind==='remove',maxLength:500})}
        {kind==='join'&&<label>已授权头像（选填）<input type="file" name="photo" accept="image/png,image/jpeg,image/webp"/></label>}
      </div>}
      {type==='resolve' && <>
        <p>{r.name||r.identity} · {kinds[r.kind]} · {r.stamp}</p>
        <p>{r.reason}。原号码 {r.phone||'未知'}，标识已关联 {r.known||'无'}。</p>
        <div class="field">{input('phone','已核实的号码',{required:true,defaultValue:''})}</div>
        <p>仅处理这条事件。核实结果可用于后续同标识匹配，旧事件保留原归属。</p>
      </>}
      {type==='detail' && <dl>{Object.entries({来源:r.source,时间:r.stamp,成员:r.name||r.customerName,
        号码:r.phone,标识:r.identity,关联号码:r.resolved,事件:kinds[r.kind],处理状态:statuses[r.status],
        原因:r.reason,依据:r.evidence,当时已在群组:r.other}).map(([k,v])=>v&&<div><dt>{k}</dt><dd>{v}</dd></div>)}</dl>}
      {type==='track' && <>
        <div class="form-grid">{input('message','来源消息编号',{required:true})}{input('label','追踪名称')}{time}</div>
        <label><input name="own" type="checkbox" required/>确认这是该监控号本人发出的指定消息</label>
        <p>{targets.length?'仅追踪所选 '+targets.length+' 名成员。':'追踪全群已核实的在群成员，不限于当前筛选。'}跳过排除及身份冲突项。无回执时保留未知。</p>
        {preview&&<div class="grp-summary" role="status">核实目标 {preview.count} 人 · {preview.stamp}
          <p>{preview.sample.map(r=>r.name).join('、')}{preview.count>5?' 等':''}</p>
          <small>只保存消息编号与回执资料，不读取消息正文。</small></div>}
      </>}
      {type==='receipt' && <>
        <p>{r.name} · {r.phone} · 消息 {r.message}</p>
        <div class="form-grid"><label>{t('明确回执')}<select name="state">{options({read:'已读',delivered:'已送达',unread:'明确未读'},t)}</select></label>{time}</div>
      </>}
      {type==='speech' && <>
        <p>{r.name} · {r.phone}</p>
        <div class="form-grid">{input('source','来源消息编号',{required:true})}{time}</div>
        <label class="field">{t('发言内容')}<textarea name="body" rows="5" maxLength={16000} required/></label>
        <label><input type="checkbox" name="authorized" required/>已获授权，仅在当前工作区登记这条发言</label>
      </>}
      {error && <p class="attention" role="alert">{error}</p>}
      <footer class="form-actions"><button type="button" class="btn" onClick={closeDialog} disabled={busy}>{t(type==='detail'?'关闭':'取消')}</button>
        {type!=='detail' && <button type="submit" class="btn primary" disabled={busy}>
          {t(type==='track'?preview?'确认追踪':'预览目标':type==='exclude'?preview?'确认写入':'预览':type==='resolve'?'确认关联':'保存')}
        </button>}
      </footer>
    </form>
  </Modal>
}

const titlesForExport={
  directory:{name:'群名称',externalId:'群标识',alias:'本地别名',channel:'渠道',observed:'目录观察时间',members:'在群人数',hot:'热聊',converted:'有已核实入金',pending:'待核对',notices:'待确认提醒'},
  members:{groupKey:'群标识',title:'群名称',name:'客户姓名',observedName:'成员',phone:'号码',channel:'建档渠道',hasAvatar:'已存头像',identity:'来源标识',role:'角色',active:'在群状态',stamp:'观察时间'},
  events:{groupKey:'群标识',title:'群名称',stamp:'发生时间',source:'来源',kind:'事件',name:'姓名',phone:'原始号码',identity:'来源标识',resolved:'核实号码',status:'状态',reason:'原因',evidence:'依据',other:'其他群',notice:'提醒'},
  tracks:{groupKey:'群标识',title:'群名称',stamp:'时间',label:'追踪名称',message:'消息编号',targets:'目标人数',confirmed:'确认已读',active:'追踪状态'},
  targets:{groupKey:'群标识',title:'群名称',message:'消息编号',label:'追踪名称',sent:'消息时间',customer:'客户编号',name:'成员',phone:'目标号码',state:'回执',stamp:'回执时间'},
  speech:{name:'成员',phone:'号码',source:'来源',stamp:'时间',body:'发言'},
  exclusions:{phone:'号码',note:'备注',stamp:'排除时间'},log:{phone:'号码',note:'备注',stamp:'处理时间',action:'操作'}
}
async function collect(tab,args){
  const records=await collectPages(offset=>api(tab==='directory'?'directory':'list',{...args,offset,limit:500}))
  if(!records.length)throw Error('没有符合筛选条件的记录')
  return records
}
async function exportAll(tab,args){
  const records=await collect(tab,args)
  const cols=titlesForExport[tab==='identity'?'events':tab]
  const display={kind:kinds,role:roles,state:states,status:statuses,hasAvatar:['否','是'],notice:['无','待确认','已确认'],active:tab==='tracks'?['已停','追踪中']:['已退','在群']}
  exportCsv(labels[tab]||'群摘要',Object.values(cols),records.map(row=>Object.keys(cols).map(k=>display[k]?.[row[k]]??row[k])))
}

// Only the local, versioned portrait for a visible row is needed. The monitor
// owns all contact queries, and roster exports never contain image bytes.
function MemberAvatar({row,generation,groupId,name,missing}){
  const host=useRef()
  const [src,setSrc]=useState('')
  const {id,customer,version}=row
  useEffect(()=>{
    if(!row.hasAvatar||row.archived)return
    let live=true
    const observer=new IntersectionObserver(async entries=>{
      if(!entries.some(entry=>entry.isIntersecting))return
      observer.disconnect()
      try{
        const {photo}=await api('portrait',{generation,groupId,id,customer,version})
        if(!live||!/^data:image\/(png|jpeg|webp);base64,/.test(photo))return
        const thumbnail=await portraitThumbnail(photo)
        if(live)setSrc(thumbnail)
      }catch{ /* Keep the initials when a profile changes or an image cannot be decoded. */ }
    })
    observer.observe(host.current)
    return ()=>{live=false;observer.disconnect()}
  },[])
  const avatar=src||avatarUrl(row.avatar)
  return <span ref={host} class="grp-portrait" title={avatar?undefined:missing}>
    {name||avatar?<Avatar contact={{name,avatar}}/>:<User/>}
  </span>
}

const checks={
  '全部':()=>true,'缺少标识':r=>!r.externalId,'同名群':r=>r.sameName>1,'暂停监测':r=>!r.watched,
  '未见名册':r=>!r.lastRoster,'缺观察时间':r=>r.evidence?.startsWith('名册未提供观察时间'),
  '在群记录较早':r=>r.earlier>0,'身份待核对':r=>r.pending>0
}
function Coverage({generation,monitor,close,open}) {
  const [rows,setRows]=useState(null),[error,fail]=useState('')
  const [filter,choose]=useState('全部'),[offset,page]=useState(0)
  useEffect(()=>{
    let live=true
    api('coverage',{generation}).then(r=>{if(live)setRows(r.rows)}).catch(e=>{if(live)fail(e.message)})
    return ()=>{live=false}
  },[generation])
  const matched=rows?.filter(checks[filter])||[]
  const extent=r=>r.evidence?.match(/(?:来源声明完整|未声明完整) · \d+ 行/)?.[0]||'完整性未知'
  const state=r=>!r.externalId?'标识待核验':!r.watched?'暂停监测':monitor?.enabled===false?'账号未授权':feedIssue(monitor)||(!generation?'仅本机登记':'已纳入')
  function download() {
    exportCsv('群组覆盖核对', ['绑定代次','群名称','本机别名','群标识','监测范围','同名群数','最近目录原名','目录观察时间',
      '本地在群','待核对事件','已排除事件','最近名册来源','名册记录时间','来源行数声明','最近有时间的名册观察','早于该观察的在群记录','最近明确进退群'],
      matched.map(r=>[generation,r.name,r.alias,r.externalId,state(r),r.sameName,r.observedName,r.observed,
        r.members,r.pending,r.excluded,r.rosterSource,r.lastRoster,extent(r),r.lastDated,r.lastDated?r.earlier:'',r.lastEvent]))
  }
  return <Modal wide title="群组覆盖核对" close={close}>
    <section class="grp-coverage">
      <p><strong>{monitor?.name||'本机专用号'}</strong>　仅核对当前绑定的本地记录。来源声明完整只表示行数相符，无法证明平台全量。名册缺人不会登记退群。</p>
      {error?<p class="attention" role="alert">{error}</p>:!rows?<p>正在核对…</p>:<>
        <div class="filters">{Object.entries(checks).map(([name,test])=>
          <button key={name} aria-pressed={name===filter} onClick={()=>{choose(name);page(0)}}>{name} {rows.filter(test).length}</button>)}</div>
        <div class="module-table" key={filter+offset}>
          <table><thead><tr><th>群名称 / 标识</th><th>目录依据</th><th>最近名册观察</th><th>本地在群</th><th>待核对</th><th/></tr></thead>
            <tbody>{matched.slice(offset,offset+50).map(r=><tr key={r.id}>
              <td>{r.name}{r.sameName>1&&' · 同名'}<small>{r.externalId||'缺少标识'}</small></td>
              <td>{state(r)}<small>{r.observed||'本机登记'}</small></td>
              <td>{!r.lastRoster?'未见名册':checks['缺观察时间'](r)?'缺观察时间':r.lastRoster}<small>{r.lastRoster&&extent(r)}</small></td>
              <td>{r.members}{r.earlier>0&&<small><button class="link" onClick={()=>open(r,'earlier')}>查看较早记录 {r.earlier}</button></small>}</td>
              <td>{r.pending}</td><td><button class="link" onClick={()=>open(r)}>定位</button></td>
            </tr>)}</tbody>
          </table>
          {!matched.length&&<p class="empty">此范围内没有群组</p>}
        </div>
        <Pager offset={offset} total={matched.length} onChange={page}/>
        <footer class="form-actions"><button class="btn" disabled={!matched.length} onClick={download}>导出核对报告</button></footer>
      </>}
    </section>
  </Modal>
}

export function Groups({active=true,notify,refresh,revision,go,target,demo,connections}) {
  const [catalog,setCatalog]=useState(empty)
  const [criteria,setCriteria]=useState({sort:'recent',offset:0})
  const [view,setView]=useState({tab:'members'})
  const [loaded,setData]=useState(null)
  const [editor,setEditor]=useState()
  const [selection,setChecked]=useState([])
  const [compact,setCompact]=useState(false)
  const [english,setEnglish]=useState(false)
  const [width,setWidth]=useState(256)
  const [generation,setGeneration]=useState(null)
  const pendingView=useRef(), focusRow=useRef(), syncTarget=useRef()
  const t=label=>english?en[label]||label:label
  const choices=map=>options(map,t)
  const [busy,setBusy]=useState(false)
  const [error,setError]=useState('')
  const previous=useRef()
  const group=criteria.groupId&&criteria.groupId!==catalog.selected?.id?null:catalog.selected
  const groupId=group?.id
  // 切换群或页签时，旧行不能短暂获得新列表的操作。
  const data=loaded?.view===view&&loaded.groupId===groupId&&loaded.generation===generation?loaded.result:empty
  const checked=data===empty?[]:selection
  const tab=view.tab,events=tab==='events'||tab==='identity',exclusions=tab==='exclusions'||tab==='log'
  const enabled=!!(group?.externalId && group.watched && catalog.monitor?.enabled!==false)
  const edit=(type,record)=>setEditor({type,record,group,generation,monitor:catalog.monitor,targets:tab==='members'?data.rows.filter(r=>checked.includes(r.id)).map(r=>r.customer):[]})
  const change=patch=>setView({offset:0,...patch})
  const filter=patch=>change({...view,status:view.noticeOnly?data.status:view.status,focusId:0,noticeOnly:false,offset:0,...patch})
  const navigate=(key,extras={})=>{previous.current=view;change({tab:key,...extras})}
  const back=()=>{change(previous.current||{tab:tab==='targets'?'tracks':'members'});previous.current=null}
  const select=id=>{setCriteria(c=>({...c,groupId:id}));change({tab:'members'})}
  const search=patch=>{setCriteria(c=>({...c,...patch,offset:0,groupId:0}));if(view.customerId||view.trackId)change({tab:'members'})}
  const reviewFeed=catalog.monitor?.enabled&&feedIssue(catalog.monitor)
  const canSync=monitor=>!trial&&!demo&&generation>0&&monitor?.enabled&&!feedIssue(monitor)
  const sync=canSync(catalog.monitor)&&connections?.rows.find(r=>r.account===''&&r.generation===generation)
  const syncLabel=sync?.phase==='reconnecting'?(english?'Reconnecting':'正在重连'):
    sync?.reconnectingCheck?(english?'Checking after reconnect':'重连后复核中'):
    sync?(english?'Background sync · '+sync.interval+' min':'后台同步 · 每 '+sync.interval+' 分钟'):
    english?'Sync on request':'可按需同步群目录'
  const setupMonitor=()=>reviewFeed?go('automation',{tab:'feeds',account:''}):go('accounts',{tab:'accounts',code:''})

  useEffect(()=>{
    if(!active&&['sync','batch'].includes(editor?.type)){setEditor(null);return}
    if(!['import','roster','verify','sync','batch'].includes(editor?.type))return
    if(editor.monitor?.revision!==catalog.monitor?.revision||editor.monitor?.feedVersion!==catalog.monitor?.feedVersion){
      setEditor(null)
      notify('专用监控号授权或接收设置已变化，请重新核对来源。')
    }
  },[active,editor,catalog.monitor])

  function persist(){
    const plan=pendingView.current
    if(!plan)return
    pendingView.current=null
    api('remember',plan).catch(e=>notify(e.message))
  }
  useEffect(()=>{
    window.addEventListener('nexus-lock',persist)
    return ()=>{window.removeEventListener('nexus-lock',persist);persist()}
  },[])
  useEffect(()=>{
    if(!active||generation!=null)return
    let current=true
    api('view').then(({generation,state})=>{
      if(!current)return
      setCriteria(state.criteria||{sort:'recent',offset:0})
      setView(labels[state.view?.tab]?state.view:{tab:'members'})
      setWidth(state.width||256)
      setCompact(!!state.compact)
      setEnglish(!!state.english)
      setGeneration(generation)
    }).catch(e=>{if(current)setError(e.message)})
    return ()=>{current=false}
  },[generation,active])
  useEffect(()=>{
    if(generation==null)return
    pendingView.current={generation,state:{criteria,view,compact,width,english}}
    const timer=setTimeout(persist,350)
    return ()=>clearTimeout(timer)
  },[criteria,view,compact,width,english,generation])
  useEffect(()=>{
    if(generation==null || !target?.groupId && !target?.tab && !target?.eventId)return
    setCriteria({groupId:target.groupId||0,offset:0})
    change({tab:labels[target.tab]?target.tab:target.eventId?'events':'members',focusId:target.eventId,customerId:target.customerId,trackId:target.trackId})
  },[target,generation])
  useEffect(()=>{
    if(!active||generation==null)return
    let current=true
    const timer=setTimeout(()=>api('directory',criteria).then(result=>{
      if(!current)return
      if(result.generation!==generation){setGeneration(null);setCatalog(empty);setEditor(null);return}
      setCatalog(result);setError('')
      if(target?.sync&&target!==syncTarget.current){
        syncTarget.current=target
        if(canSync(result.monitor))setEditor({type:'sync',monitor:result.monitor,generation})
        else notify('请先在桌面版核对专用号绑定、授权和接收范围。')
      }
    }).catch(e=>{if(current)setError(e.message)}),criteria.query?150:0)
    return ()=>{current=false;clearTimeout(timer)}
  },[active,criteria,revision,generation,target])
  useEffect(()=>{
    if(!active || generation==null || !groupId&&!exclusions)return
    setChecked([])
    // Keep the same visible rows during a background profile refresh. The
    // view/group/generation guard above hides them immediately on navigation.
    if(tab!=='members')setData(null)
    let current=true
    const timer=setTimeout(()=>api('list',{...view,groupId,generation}).then(result=>{
      if(current){setData({result,view,groupId,generation});setError('')}
    }).catch(e=>{if(current){setData(null);setError(e.message)}}),view.query?150:0)
    return ()=>{current=false;clearTimeout(timer)}
  },[active,view,groupId,revision,generation])

  useEffect(()=>{
    if(active && view.focusId && focusRow.current)focusRow.current.scrollIntoView({block:'nearest'})
  },[active,data])

  function saved(result) {
    setEditor(null)
    if(editor.type==='save') select(result.id)
    if(editor.type==='track'){previous.current={tab:'tracks'};change({tab:'targets',trackId:result.trackId})}
    if(editor.type==='speech') change({tab:'speech'})
    if(editor.type==='import')setCriteria({groupId:result.groupId,offset:0,sort:'recent'})
    if(['import','roster','verify','event'].includes(editor.type))change({tab:result.pending?'identity':editor.type==='event'?'events':'members'})
    notify(result.origin?result.origin+' · 已更新 '+result.changed+' 个群组':result.changed?'群组变更 '+result.changed+' · '+summary(result):summary(result))
    refresh().catch(e=>notify(e.message))
  }
  async function run(action,values={}) {
    if(busy)return
    persist()
    setBusy(true)
    try {
      const scope={...view,groupId,generation,focusId:0,noticeOnly:false,status:view.noticeOnly?data.status:view.status}
      if(action==='export') return await exportAll(tab,scope)
      if(action==='summary') return await exportAll('directory',{...criteria,generation})
      if(action==='ackAll' || action==='retryAll') {
        const rows=await collect(tab,scope)
        const matching=rows.filter(r=>action==='ackAll'?r.notice===1:r.status==='pending')
        if(!matching.length)throw Error('当前筛选范围内没有待处理项')
        if(matching.length>10000)throw Error('请缩小范围，每次最多处理一万条。')
        action=action==='ackAll'?'ack':'retry'
        values={ids:matching.map(r=>r.id)}
      }
      const result=await api(action,{groupId,generation,...values})
      notify(summary(result))
      if(data.rows.length<=result.count && view.offset) filter({})
      await refresh()
    }catch(e){notify(e.message)}finally{setBusy(false)}
  }
  const button=(name,fn,disabled=false)=><button class="link" onClick={fn} disabled={busy||disabled}>{t(name)}</button>
  const customer=row=>row.customer && !row.archived?<button class="link" onClick={()=>go('customers',{customerId:row.customer})}>{row.customerName||row.name||row.resolved||row.phone}</button>:row.name||'—'
  const pick=(id,label)=><input type="checkbox" aria-label={'选择'+label} checked={checked.includes(id)}
    onChange={()=>setChecked(ids=>ids.includes(id)?ids.filter(n=>n!==id):[...ids,id])}/>
  const checkable=tab==='members'||events
  const shown=events?'events':tab
  const heads={
    members:['成员 / 号码','建档渠道','角色','状态','最近记录','操作'],events:['时间 / 事件','成员 / 来源号码','处理状态','操作'],
    tracks:['追踪名称 / 消息编号','登记时间','目标人数','确认已读','操作'],targets:['成员','号码','回执','回执时间','操作'],
    speech:['成员 / 号码','时间 / 来源','发言内容'],exclusions:['排除号码','原因','排除时间','操作'],log:['号码','动作','备注','处理时间']
  }[shown]
  function cells(r){
    const who=<td>{customer(r)}<small>{r.phone||r.identity||r.resolved||t('号码待核实')}</small></td>
    const history=()=>navigate('events',{customerId:r.customer})
    if(tab==='members'){
      const name=r.name===r.phone?'':r.name
      return <><td><div class="grp-member">
        <MemberAvatar key={[generation,groupId,r.customer,r.version,r.hasAvatar].join('/')} row={r} {...{generation,groupId,name}} missing={t('未获取头像')}/>
        <span>{customer(r)}
          {r.observedName&&r.observedName!==r.name&&r.observedName!==r.phone&&<small>{t('群昵称')} · {r.observedName}</small>}
          <small>{name?r.phone:t('未获取姓名')}</small>
        </span>
      </div></td>
      <td class="grp-channel">{r.channel||<small>{t('未填渠道')}</small>}</td>
      <td>{t(roles[r.role])}{r.vip?' · VIP':''}<small>{r.identity}</small></td>
      <td>{t(r.active?'在群':'已退群')}</td><td>{t(kinds[r.kind])}<small>{r.stamp}</small></td>
      <td><div>{button('动态',history)}{enabled&&button(r.active?'退群':'进群',()=>edit('event',{...r,kind:r.active?'leave':'join'}))}
        {!!r.active&&enabled&&button('登记发言',()=>edit('speech',r))}</div></td></>
    }
    if(events)return <><td>{t(kinds[r.kind])}<small>{r.stamp}</small></td>{who}
      <td><span class={'status'+(r.status==='pending'?' attention':'')}>{t(statuses[r.status])}</span>
        <small>{r.reason || t(r.notice===1?'提醒待确认':r.notice===2?'提醒已确认':'')}{r.other&&' · '+t('其他群')+' '+r.other}</small>
        {r.known&&r.status==='pending'&&<small>{t('已关联')} {r.known}</small>}</td>
      <td><div>{button('详情',()=>edit('detail',r))}
        {['ack','notice'].includes(data.status)&&button('原事件',()=>change({tab:'events',focusId:r.id}))}
        {r.notice===1&&button('确认提醒',()=>run('ack',{ids:[r.id]}),!enabled)}
        {r.status==='pending'&&<>{button('核实身份',()=>edit('resolve',r),!enabled)}
          {button('忽略',()=>run('ignore',{ids:[r.id]}),!enabled)}</>}</div></td></>
    if(tab==='tracks')return <><td>{r.label||t('指定消息')}<small>{r.message}</small></td><td>{r.stamp}</td>
      <td>{r.targets}</td><td>{r.confirmed||t('未知')}</td><td><div>{button('回执明细',()=>navigate('targets',{trackId:r.id,message:r.message}))}
        {button(r.active?'停止':'继续',()=>run('toggle',{trackId:r.id,active:!r.active}),!enabled)}</div></td></>
    if(tab==='targets')return <><td>{customer(r)}</td><td>{r.phone}</td><td>{t(states[r.state])}</td>
      <td>{r.stamp||'—'}</td><td>{r.state==='read'?t('已确认'):button('登记回执',()=>edit('receipt',{...r,trackId:view.trackId}),!enabled||!r.active)}</td></>
    if(tab==='speech')return <>{who}<td>{r.stamp}<small>{r.source}</small></td><td class="grp-body">{r.body}</td></>
    if(tab==='exclusions')return <><td>{r.phone}</td><td>{r.note||'—'}</td><td>{r.stamp}</td><td>
      {button('解除',()=>run('restore',{phones:[r.phone]}))}</td></>
    return <><td>{r.phone}</td><td>{r.action}</td><td>{r.note||'—'}</td><td>{r.stamp}</td></>
  }
  const actionable=(fn)=>data.rows.filter(r=>(!checked.length||checked.includes(r.id))&&fn(r)).map(r=>r.id)
  const alerts=actionable(r=>r.notice===1),pending=actionable(r=>r.status==='pending')
  const controls=<div class="toolbar">
    <label class="find"><Search/><input type="search" placeholder={t('查找当前列表')} value={view.query||''} onInput={e=>filter({query:e.currentTarget.value})}/></label>
    {tab==='members'&&<>
      <select aria-label={t('在群状态')} value={view.status||''} onChange={e=>filter({status:e.currentTarget.value})}>
        {choices({'':'全部状态',active:'在群',earlier:'在群记录较早',left:'已退群'})}</select>
      <select aria-label={t('角色筛选')} value={view.role||''} onChange={e=>filter({role:e.currentTarget.value})}>{choices({'':'全部角色',...roles})}</select>
      <select aria-label="VIP" value={view.vip?'vip':view.nonVip?'normal':''} onChange={e=>filter({vip:e.currentTarget.value==='vip',nonVip:e.currentTarget.value==='normal'})}>
        {choices({'':'全部客户',vip:'仅VIP',normal:'非VIP'})}</select>
      {button(view.sort==='name'?'按时间排序':'按姓名排序',()=>filter({sort:view.sort==='name'?'':'name'}))}
    </>}
    {events&&<select aria-label={t('事件类别')} value={view.kind||''} onChange={e=>filter({kind:e.currentTarget.value})}>
      {choices({'':'全部事件',...kinds})}</select>}
    {(tab==='events'||tab==='targets')&&<select aria-label={t('处理状态')} value={(view.noticeOnly?data.status:view.status)||''} onChange={e=>filter({status:e.currentTarget.value})}>
      {choices({'':'全部状态',...(tab==='targets'?states:{notice:'待确认提醒',ack:'已确认提醒',...statuses})})}</select>}
    {(events||tab==='speech'||tab==='tracks'||tab==='targets')&&<>
      <input type="date" aria-label={t('开始日期')} value={view.from||''} onChange={e=>filter({from:e.currentTarget.value})}/>
      <input type="date" aria-label={t('结束日期')} value={view.to||''} onChange={e=>filter({to:e.currentTarget.value})}/>
    </>}
    {button('导出筛选结果',()=>run('export'),!data.total)}
  </div>
  const collection=<>
    {controls}
    {tab==='members'&&view.status==='earlier'&&data!==empty&&<div class="grp-line">
      <small>{data.compareAt?'这些在群记录早于最近一次有时间的名册观察（'+data.compareAt+'）。部分名单缺人不能作为退群依据。':'暂无带观察时间的名册可供比较。'}</small>
      {button('全部状态',()=>filter({status:''}))}
    </div>}
    {view.focusId>0&&!view.noticeOnly&&<div class="grp-line">
      {tab==='identity'?button('查看全部待核对',()=>filter({})):button('返回提醒列表',()=>change({tab:'events',focusId:view.focusId,noticeOnly:true}))}
      <span>#{view.focusId}</span></div>}
    {(view.customerId||tab==='targets')&&<div class="grp-line">
      {button('返回列表',back)}<span>{data.receipt?.message||view.message||t(view.customerId?'仅此客户':'指定记录')}</span>
      {data.receipt&&<small>{data.receipt.sent} · {data.receipt.active?'追踪中':'已停止'}</small>}
    </div>}
    {tab==='targets'&&data.receipt&&<div class="grp-receipt">
      <strong>可核实目标 {data.receipt.total}</strong>
      <span>确认已读 {data.receipt.confirmed||'未知'}</span>
      <span>已送达 {data.receipt.delivered}</span>
      <span>明确未读 {data.receipt.unread||'未知'}</span>
      <span>无回执 {data.receipt.unknown}</span>
      <small>统计全部可核实目标，缺少回执不代表未读。</small>
    </div>}
    {checked.length>0&&enabled&&checkable&&<div class="grp-line">
      {events&&pending.length>0&&button('批量核实身份',()=>edit('verify',data.rows.filter(r=>pending.includes(r.id))))}
      {button('排除所选号码',()=>edit('exclude',{phones:data.rows.filter(r=>checked.includes(r.id)).map(r=>r.phone).filter(Boolean).join('\n')}))}
    </div>}
    {events&&enabled&&<div class="grp-line">
      {pending.length>0&&button(english?'Retry '+pending.length:'重试'+(checked.length?'所选':'本页')+' '+pending.length+' 条',()=>run('retry',{ids:pending}))}
      {alerts.length>0&&button(english?'Acknowledge '+alerts.length:'确认'+(checked.length?'所选':'本页')+' '+alerts.length+' 条提醒',()=>run('ack',{ids:alerts}))}
      {data.total>50 && group.pending>0&&button('重试筛选内全部待核对项',()=>run('retryAll'))}
      {data.total>50 && tab==='events' && group.notices>0&&button('确认筛选内全部提醒',()=>run('ackAll'))}
    </div>}
    {data.rows.length>0?<div class="module-table"><table><thead><tr>
      {checkable&&<th><input type="checkbox" aria-label={t('全选本页')} checked={checked.length===data.rows.length}
        onChange={e=>setChecked(e.currentTarget.checked?data.rows.map(r=>r.id):[])}/></th>}
      {heads.map(h=><th key={h}>{t(h)}</th>)}</tr></thead>
      <tbody>{data.rows.map(r=><tr key={r.id} aria-selected={r.id===view.focusId} ref={r.id===view.focusId?focusRow:null}>
        {checkable&&<td>{pick(r.id,r.name||r.identity||r.id)}</td>}{cells(r)}
      </tr>)}</tbody></table></div>:<Empty>{english?'No matching records':'暂无符合条件的'+labels[tab]}</Empty>}
    <Pager total={data.total} offset={data.offset||0} onChange={offset=>filter({offset})}/>
  </>
  return <Page title={t('群组监控')} icon={Users} class="grp"
    subtitle={demo?t('演示名册 · 未连接真实平台'):(catalog.monitor?.name||t('专用监控号'))+' · '+
      (catalog.monitor?.enabled===false?'账号未授权':feedIssue(catalog.monitor)||(canSync(catalog.monitor)?syncLabel:t('仅本机登记，未连接平台')))}
    actions={<>
      {button(english?'中文':'EN',()=>setEnglish(!english))}
      {!!catalog.failed&&<button class="btn attention" onClick={()=>go('automation',{tab:'batches',account:'',generation,state:'失败'})}>{t('接收失败')} {catalog.failed}</button>}
      <button class="btn" onClick={()=>go('accounts',{tab:'accounts',code:''})}><Settings/>{t('监控号设置')}</button>
      {canSync(catalog.monitor)&&!exclusions&&<button class="btn" onClick={()=>edit('sync')}><RotateCcw/>{english?'Sync groups':'同步群组'}</button>}
      {!exclusions&&<button class="btn" disabled={!catalog.total} onClick={()=>edit('batch',sync)}><Review/>{english?'Bulk actions':'批量操作'}</button>}
      {reviewFeed&&<button class="btn attention" onClick={setupMonitor}>查看接收范围</button>}
      <button class="btn" onClick={()=>change({tab:exclusions?'members':'exclusions'})}>{t(exclusions?'返回群组':'排除号码')}</button>
      {!exclusions&&<button class="btn" disabled={generation==null||catalog===empty||catalog.monitor?.enabled===false} onClick={()=>edit('import')}><FileUp/>{english?'Import groups':'导入群表'}</button>}
      {exclusions?<button class="btn primary" onClick={()=>edit('exclude')}>{t('批量排除')}</button>:
        <button class="btn primary" onClick={()=>edit('save')}><Plus/>{t('登记群组')}</button>}
    </>}>
    {error&&<p role="alert" class="attention">{error}</p>}
    {exclusions?<><Tabs items={[['exclusions',t('当前排除')],['log',t('变更记录')]]} value={tab} onChange={tab=>change({tab})}/>{collection}</>:
    <div class={'grp-columns'+(compact?' compact':'')} style={{'--grp-width':width+'px'}} lang={english?'en':'zh-CN'}>
      {!compact&&<aside class="grp-menu">
        <div class="grp-line"><h2>{t('群目录')}</h2><small>{catalog.total}</small>
          <button class="icon" aria-label={t('刷新群目录')} onClick={()=>setCriteria({...criteria})}><RotateCcw/></button></div>
        <label class="find"><Search/><input aria-label={t('群名、标识或渠道')} placeholder={t('群名、标识或渠道')} type="search" value={criteria.query||''}
          onInput={e=>search({query:e.currentTarget.value})}/></label>
        <div class="grp-line"><select value={criteria.sort||'recent'} aria-label={t('群列表排序')} onChange={e=>search({sort:e.currentTarget.value})}>
          {choices({recent:'最近动态',name:'群名称',members:'在群人数',pending:'待处理数'})}</select>
          <label><input type="checkbox" checked={!!criteria.pendingOnly} onChange={e=>search({pendingOnly:e.currentTarget.checked})}/>{t('仅待处理')}</label></div>
        <div class="grp-links">{catalog.rows.map(g=><button key={g.id} aria-current={g.id===groupId?'true':null} onClick={()=>select(g.id)}
          title={[g.alias,g.name,g.externalId,g.channel,t(g.watched?'已纳入监测范围':'暂停监测'),g.recent].filter(Boolean).join(' · ')}>
          <strong>{g.alias||g.name}</strong>
          {!!(g.pending+g.notices)&&<span class="status attention">{g.pending+g.notices}</span>}
          <small>{g.externalId||t('标识待核验')}</small>
          <small class="grp-meta">
            {g.watched?<><Eye aria-hidden="false" role="img" aria-label={t('已纳入监测范围')}/>{g.members}{!english&&' 人'}</>:<><EyeSlash/>{t('暂停监测')}</>}
            <span>{g.channel}</span>
            {g.recent&&<time>{g.recent.slice(5,16)}</time>}
          </small>
        </button>)}</div>
        <Pager total={catalog.total} offset={criteria.offset||0} onChange={offset=>setCriteria({...criteria,offset,groupId:0})}/>
        <div class="grp-line">{button('群组覆盖核对',()=>edit('coverage'),generation==null)}
          {button('导出群摘要',()=>run('summary'),!catalog.total)}</div>
        <label class="grp-width">{t('目录宽度')}<input type="range" min={224} max={384} step={8} value={width} onInput={e=>setWidth(e.currentTarget.valueAsNumber)}/></label>
      </aside>}
      <section class="grp-main" data-hold-refresh={checked.length?true:undefined}>
        <button class="icon grp-collapse" aria-label={t(compact?'展开群目录':'收起群目录')} onClick={()=>setCompact(!compact)}><PanelLeft/></button>
        {!group?<Empty>{criteria.groupId?'原群组不在当前接收范围，请重新选择。':criteria.query||criteria.pendingOnly?'没有匹配的群组':'先登记群组，再录入已获授权的成员名册。'}</Empty>:
        <>
          <div class="grp-line grp-title"><h2>{group.alias||group.name}</h2>
            <button class="icon" aria-label={t('群组设置')} onClick={()=>edit('save',group)}><Settings/></button>
            {!group.externalId&&<button class="btn" onClick={()=>edit('import',group)}><FileUp/>{t('从旧目录核实编号')}</button>}
            {enabled&&<><button class="btn" onClick={()=>edit('roster')}><FileUp/>{t('录入名册')}</button>
              <button class="btn" onClick={()=>edit('event')}>{t('人工登记')}</button></>}
          </div>
          <p>{group.externalId||t('未登记标识')}　{group.channel||t('未填渠道')}　{t(policies[group.policy])}</p>
          {enabled&&sync?.members&&<RosterCheck key={sync.ticket+'/'+groupId} {...{sync,group,english}} disabled={busy||!!checked.length}
            pin={()=>{if(!criteria.groupId)setCriteria(c=>({...c,groupId}))}}/>}
          {!enabled&&<div class="grp-line attention"><CircleAlert/>{catalog.monitor?.enabled===false?'请检查监控号绑定和授权':group.externalId?'已暂停此群监测':'请先在群组设置中核对稳定群标识'}</div>}
          <div class="grp-facts"><span>{t('在群')} <b>{group.members}</b></span><span>{t('今日进群')} <b>{group.joined}</b></span>
            <span>{t('今日离群')} <b>{group.departed}</b></span><span>{t('热聊')} <b>{group.hot}</b></span><span>{t('已核实入金')} <b>{group.converted}{!english&&' 人'}</b></span>
            <button class="link" onClick={()=>change({tab:'events',status:'notice'})}><Bell/>{t('待确认')} {group.notices}</button></div>
          <Tabs items={['members','events','identity','tracks','speech'].map(k=>[k,t(labels[k]),k==='identity'?group.pending:null])}
            value={tab==='targets'?'tracks':tab} onChange={tab=>change({tab})}/>
          {enabled&&(tab==='members'||tab==='tracks')&&<div class="grp-line">
            {button(tab==='members'&&!checked.length?'指定全体成员阅读':tab==='members'?'指定所选成员阅读':'登记指定消息',()=>edit('track'))}
            <small>{t('无回执时保留未知')}</small></div>}
          {tab==='speech'&&<p>从成员名册登记获授权的发言，仅展示已匹配且未排除的客户。</p>}
          {collection}
        </>}
      </section>
    </div>}
    {editor&&(editor.type==='sync'?active&&canSync(catalog.monitor)&&<GroupSync {...editor} close={()=>setEditor(null)} refresh={refresh} notify={notify} go={go}/>:
      editor.type==='batch'?active&&<GroupActions generation={editor.generation} sync={editor.record}
        close={()=>setEditor(null)} setup={canSync(catalog.monitor)?()=>edit('sync'):null} refresh={refresh}/>:
      editor.type==='coverage'?<Coverage generation={editor.generation} monitor={catalog.monitor} close={()=>setEditor(null)}
      open={(r,status)=>{setEditor(null);setCriteria({groupId:r.id,sort:'recent',offset:0,query:r.externalId||r.name});change({tab:!status&&r.pending?'identity':'members',status})}}/>:
      ['roster','import','verify'].includes(editor.type)?<Roster {...editor} demo={demo} close={()=>setEditor(null)} saved={saved}
        setup={()=>{setEditor(null);setupMonitor()}}/>:
      <Editor {...editor} t={t} close={()=>setEditor(null)} saved={saved}/>)}
  </Page>
}
