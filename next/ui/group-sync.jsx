import { useEffect, useRef, useState } from 'preact/hooks'
import { call } from './api.js'
import { Modal, Pager } from './modules.jsx'

const api=(method,args)=>call('groupSync.'+method,args)
const announce=()=>window.dispatchEvent(new Event('nexus-group-sync'))

function recheckResult(row,en=false){
  if(row.state==='running')return en?'Checking roster…':'正在补核名册…'
  if(row.state!=='done')return row.error||(en?'Check interrupted':'补核中断，请重新核对同步状态。')
  const reason=row.unchanged?(en?'No changes':'名册无变化'):!row.observed?(en?'No usable rows':'未返回可用记录'):
    en?'Saved '+row.received+' · New customers '+row.created+' · Pending '+row.pending:
      '写入 '+row.received+' 行 · 新建客户 '+row.created+' 位 · 待核对 '+row.pending+' 项'
  return [row.at,reason,row.skipped&&(en?'Skipped '+row.skipped:'跳过 '+row.skipped+' 项'),
    row.partial&&(en?'Coverage unconfirmed':'完整性未确认')].filter(Boolean).join(' · ')
}

export function RosterCheck({sync,group,pin,english,disabled}){
  const [submitted,submit]=useState(null)
  const [error,warn]=useState('')
  const {ticket,generation,recheck}=sync
  const current=recheck?.groupId===group.id&&recheck.externalId===group.externalId?recheck:null
  const checking=submitted===sync||current?.state==='running'
  const reconnecting=sync.phase==='reconnecting'||sync.reconnectingCheck
  const waiting=sync.phase==='waiting'
  const message=checking?(english?'Checking roster…':'正在补核名册…'):
    reconnecting?(english?'Reconnecting and checking groups':'正在重连并核对群组'):
    !waiting?(english?'Another sync is in progress':'其他同步进行中，完成后可补核'):
    disabled?(english?'Finish the current selection first':'请先处理已勾选项或取消勾选'):
    error?error:current?recheckResult(current,english):
    english?'Uses the authorized roster scope':'按已授权的名册范围匹配或新建客户'
  async function check(){
    submit(sync);warn('');pin()
    try {
      await api('refreshRoster',{ticket,generation,groupId:group.id,externalId:group.externalId,version:group.version})
    }catch(e){warn(e.message);submit(null)}
    finally{announce()}
  }
  const issue=waiting&&!checking&&!disabled&&(error||current&&['failed','cancelled'].includes(current.state))
  return <div class="grp-line grp-recheck">
    <button class="link" onClick={check} disabled={disabled||!waiting||checking}>
      {english?'Check this roster':'补核本群名册'}
    </button>
    <span role={issue?'alert':'status'} class={issue?'attention':''}>{message}</span>
  </div>
}

function RosterIssues({data,direct,open}){
  const [offset,page]=useState(0)
  const {partialRosters,failedRosters,rosterIssues:rows}=data
  const limit=5
  return <section aria-label="待核名册" class="mt-stack grp-check-summary">
    <strong>名册待核 · 读取失败 {failedRosters} 群 · 完整性未确认 {partialRosters} 群</strong>
    {rows?.slice(offset,offset+limit).map(r=><div class="grp-line" key={r.externalId}>
      <span class={r.failed?'attention':''}>{r.failed?'读取失败':'完整性未确认'}</span>
      <span>{r.name} · <code>{r.externalId}</code></span>
      {open&&<button class="link" onClick={()=>open(r.groupId)}>查看群组</button>}
    </div>)}
    <Pager offset={offset} total={rows?.length||0} limit={limit} onChange={page}/>
    <small class="mt-hint">{!direct&&'WAHA 不提供名册完整性标记。'}未出现的成员不会被标记为退群。
      {data.background&&data.phase==='waiting'&&'打开群组后，可单独补核已授权的名册。'}
      {!open&&'停止本次同步后可查看群组。'}</small>
  </section>
}

export function GroupSync({monitor,generation,close,refresh,notify,go}) {
  const grant={generation,monitorRevision:monitor.revision,feedVersion:monitor.feedVersion}
  const [config,setConfig]=useState(null)
  const [data,show]=useState({phase:'loading'})
  const [problem,warn]=useState('')
  const [members,include]=useState(false)
  const [interval,frequency]=useState(0)
  const [background,delegate]=useState(false)
  const [events,monitorEvents]=useState(false)
  const [profiles,setProfiles]=useState(true)
  const [channel,setChannel]=useState('')
  const [allow,confirm]=useState(false)
  const [authorized,permit]=useState(false)
  const job=useRef(null)
  const {phase}=data
  const direct=(data.transport||config?.transport)==='device'
  const me=config?.phone||config?.me||''
  const filing=members||events
  const defaultChannel=filing?channel.trim():''
  const syncing=['directory','roster','profiles','waiting','reconnecting'].includes(phase)
  const finished=['offline','failed','done','stopped'].includes(phase)

  function cancel(ticket){
    if(ticket)api('stop',{ticket}).catch(e=>{
      if(!e.message.includes('已结束')&&!e.message.includes('工作区已锁定'))notify(e.message)
    }).finally(announce)
  }
  function stop(detach=false){
    const task=job.current
    job.current=null
    if(!task)return
    clearTimeout(task.timer)
    if(!detach||!task.background)cancel(task.ticket)
  }
  function fail(error){
    stop()
    warn(error.message)
    show(old=>({...old,phase:'failed',image:null}))
    announce()
  }
  useEffect(()=>{
    let active=true
    Promise.all([api('info',grant),api('list')]).then(([info,state])=>{
      if(!active)return
      setConfig(info)
      const running=state.rows.find(row=>row.generation===generation)
      if(running){
        const ticket=running.ticket
        show(running)
        step(job.current={ticket,version:0,background:true},'poll',{ticket})
      }else {
        show({phase:'setup'})
        if(state.errors.length)warn(state.errors[0].error)
      }
    }).catch(e=>{if(active)fail(e)})
    const lock=()=>{clearTimeout(job.current?.timer);job.current=null}
    window.addEventListener('nexus-lock',lock)
    return ()=>{active=false;window.removeEventListener('nexus-lock',lock);stop(true)}
  },[])
  useEffect(()=>{
    if(!['loadingCode','code'].includes(phase))return
    const hide=()=>fail(Error('配对码已隐藏，请重新核对身份。'))
    const timer=setTimeout(hide,30000)
    window.addEventListener('blur',hide)
    document.addEventListener('visibilitychange',hide)
    if(document.hidden)hide()
    return ()=>{
      clearTimeout(timer)
      window.removeEventListener('blur',hide)
      document.removeEventListener('visibilitychange',hide)
    }
  },[phase])

  async function step(task,method,args){
    clearTimeout(task.timer)
    const version=++task.version
    try {
      const next=await api(method,args)
      if(job.current!==task||task.version!==version){
        if(method==='probe')cancel(next.ticket)
        return
      }
      task.ticket=next.ticket
      task.background=next.background
      if(next.rosterIssues)task.issues={revision:next.issueRevision,rows:next.rosterIssues}
      else if(task.issues?.revision===next.issueRevision)next.rosterIssues=task.issues?.rows
      if(method==='probe'||next.background&&method==='start')announce()
      show(old=>next.phase==='code'&&!next.image?{...next,image:old.image}:next)
      if(['done','offline'].includes(next.phase)){job.current=null;return}
      const delay=next.background?1200:{code:1000,waiting:3000,pair:3000,ready:3000,roster:180,profiles:180}[next.phase]||100
      task.timer=setTimeout(()=>step(task,'poll',{ticket:task.ticket,issueRevision:task.issues?.revision}),delay)
    }catch(e){if(job.current===task&&task.version===version)fail(e)}
  }
  function probe(event){
    event.preventDefault()
    const secret=event.currentTarget.elements.namedItem('secret')
    const credentials=direct?{me}:{port:Number(config.port),source:config.source,secret:secret.value}
    const args={...grant,transport:config.transport,consent:allow,monitorActions:!!config.monitorActions,...credentials}
    if(secret)secret.value=''
    warn('');confirm(false);show({phase:'checking'})
    step(job.current={version:0},'probe',args)
  }
  async function reset(){
    warn('');confirm(false);include(false);permit(false);frequency(0);delegate(false);monitorEvents(false)
    setProfiles(true);setChannel('')
    show({phase:'loading'})
    try {
      const info=await api('info',grant)
      setConfig({...config,phone:info.phone,remembered:info.remembered,installed:info.installed,monitorActions:false})
      show({phase:'setup'})
    }catch(e){fail(e)}
  }
  async function forget(){
    show({phase:'loading'})
    try {
      await api('forget',{...grant,confirm:true})
      setConfig({...config,remembered:false})
      notify('已清除专用号在本机的配对资料')
      show({phase:'setup'})
    }catch(e){fail(e)}
  }
  function proceed(method){
    const task=job.current
    if(!task?.ticket)return
    show({...data,image:null,phase:method==='code'?'loadingCode':method==='start'?'directory':'checking'})
    step(task,method,{ticket:task.ticket,phone:data.phone,confirm:allow,members,confirmMembers:authorized,interval,
      ...(method==='start'&&filing?{profiles,defaultChannel}:{}),
      background,confirmBackground:background&&allow,events,confirmEvents:events&&allow})
    confirm(false);permit(false)
  }
  function leave(batch=false){
    stop(true);close()
    if(batch)go('automation',{tab:'batches',account:'',generation,channel:'waha'})
    refresh().catch(e=>notify(e.message))
  }
  return <Modal title={'同步群组 · '+monitor.name} close={()=>leave()}>
    <section class="mt-stack grp-sync">
      {phase==='loading'&&<p>正在读取本机专用号授权…</p>}
      {phase==='forget'&&<>
        <p>清除「{monitor.name}」的本机配对后，下次设备直连需重新扫码。已保存的群组、客户和专用号绑定会保留。</p>
        <small class="mt-hint">如需解除手机授权，请同时在手机的“已关联设备”中退出这台电脑。</small>
        <div class="form-actions">
          <button class="btn" onClick={()=>show({phase:'setup'})}>取消</button>
          <button class="btn primary" onClick={forget}>确认清除</button>
        </div>
      </>}
      {phase==='setup'&&<form class="mt-stack" autoComplete="off" onSubmit={probe}>
        <label class="field">接入方式<select value={config.transport} onChange={e=>{setConfig({...config,transport:e.currentTarget.value});confirm(false)}}>
          <option value="waha">本机 WAHA</option><option value="device">设备直连</option>
        </select></label>
        {direct?<>
          <p>用专用号手机的“已关联设备”扫码，配对资料加密保存在本机。核对身份后再选择同步范围，不读取群聊正文。</p>
          {config.installed?<label class="field">专用号登录号码<input type="tel" required maxLength={24} value={me}
            disabled={!!config.phone} placeholder="带 + 和国家区号" onInput={e=>{setConfig({...config,me:e.currentTarget.value.replace(/[ ()-]/g,'')});confirm(false)}}/></label>:
            <p role="alert" class="mt-error">本机缺少设备组件或运行环境。请使用包含设备组件的完整版，或选择本机 WAHA。</p>}
          {config.remembered&&<small class="mt-hint">{config.phone?'本机有已保存的配对。手机授权有效时无需再次扫码。':'上次配对后尚未确认登录身份。请在手机上解除旧关联，清除本机配对后重新扫码。'}</small>}
        </>:<>
        <p>连接本机 WAHA 中已启动的专用监控会话。先核对登录号码，再选择是否同步名册。请勿使用普通助理账号。</p>
        {config.phone&&<p>上次核对的专用号　<strong>{config.phone}</strong></p>}
        <div class="form-grid">
          <label class="field">本机端口<input type="number" min="1" max="65535" placeholder="例如 3000" required value={config.port||''} onInput={e=>{setConfig({...config,port:e.currentTarget.value});confirm(false)}}/></label>
          <label class="field">会话名称<input required maxLength={64} value={config.source} onInput={e=>{setConfig({...config,source:e.currentTarget.value});confirm(false)}}/></label>
        </div>
        <label class="field">访问密钥<input type="password" name="secret" maxLength={256} autoComplete="new-password" placeholder="仅本次使用，未设置可留空"/></label>
        </>}
        {(!direct||config.installed)&&<>
          <label><input type="checkbox" checked={!!config.monitorActions} onChange={e=>{
            setConfig({...config,monitorActions:e.currentTarget.checked});confirm(false)
            frequency(e.currentTarget.checked?15:0)
          }}/> 允许本次连接批量开关群和群发文字</label>
          {config.monitorActions&&<small class="mt-hint">需开启后台同步。每批另行确认，锁定后撤销操作授权。群发时平台可能读取目标群成员以加密消息。</small>}
          <label><input type="checkbox" checked={allow} onChange={e=>confirm(e.currentTarget.checked)}/> 我同意核对本机专用监控号的身份</label>
        </>}
        <div class="form-actions">
          {direct&&config.remembered&&<button type="button" class="btn" onClick={()=>{confirm(false);show({phase:'forget'})}}>清除本机配对</button>}
          {(!direct||config.installed)&&<button class="btn primary" disabled={!allow||direct&&!/^\+[1-9][0-9]{6,14}$/.test(me)}>核对身份</button>}
        </div>
      </form>}
      {phase==='pair'&&<>
        <p>{direct?'准备关联专用号与这台电脑。关闭窗口会停止本次连接，已保存的配对将保留。':'本机会话正在等待扫码。扫码后账号会关联到 WAHA，关闭此窗口不会退出该账号。'}</p>
        <label><input type="checkbox" checked={allow} onChange={e=>confirm(e.currentTarget.checked)}/> 我确认要为此专用监控号配对</label>
        <button class="btn primary" disabled={!allow} onClick={()=>proceed('code')}>显示配对码</button>
      </>}
      {phase==='code'&&<>
        <img src={data.image} alt="专用号配对码" draggable={false} style="width:220px;max-width:100%;background:white;margin:auto;padding:10px"/>
        <p>请在专用号手机的「已关联设备」中扫码。配对码只显示 30 秒，切换窗口会隐藏。请勿截图或分享。</p>
        <button class="btn primary" onClick={()=>proceed('check')}>已扫码，核对身份</button>
      </>}
      {phase==='ready'&&<>
        <p>登录号码　<strong>{data.phone}</strong>　·　{direct?'设备直连':'本机 WAHA'}　·　第 {generation} 代绑定</p>
        <div class="form-grid">
          <label class="field">同步范围<select value={members?'members':'headers'} onChange={e=>{include(e.currentTarget.value==='members');confirm(false);permit(false);delegate(false);monitorEvents(false)}}>
            <option value="headers">仅群目录</option><option value="members">群目录和在群名册</option>
          </select></label>
          <label class="field">同步频率<select value={String(interval)} onChange={e=>{frequency(Number(e.currentTarget.value));confirm(false);permit(false);delegate(false);monitorEvents(false)}}>
            <option value="0">仅本次</option>{[15,30,60].map(v=><option key={v} value={v}>每 {v} 分钟</option>)}
          </select></label>
        </div>
        <p class="mt-hint">按完整群编号更新目录，含新增群组。已暂停群不会更新。不读取群聊正文，不会因缺人判定退群。{background?'完全退出应用、手动停止或撤权后，后台同步停止。':'关闭弹窗、离开页面或锁定工作区即停止。'}</p>
        {interval>0&&<label><input type="checkbox" checked={background} onChange={e=>{delegate(e.currentTarget.checked);monitorEvents(false);confirm(false);permit(false)}}/> 我同意在工作区锁定或离开页面后继续后台同步</label>}
        {data.monitorActions&&<small class="mt-hint">{background?'同步完成后可在「批量操作」逐批确认。':'当前未开启后台同步，无法使用批量开关群和群发。'}</small>}
        {members&&background&&<p class="mt-hint">开启后可在群目录中单独补核本群名册。重新连接后会再次核对目录和已授权名册。</p>}
        {background&&<>
          <label><input type="checkbox" checked={events} onChange={e=>{monitorEvents(e.currentTarget.checked);confirm(false);permit(false)}}/> 我同意实时监测进退群，按可靠号码匹配或新建客户，更新在群关系</label>
          <small class="mt-hint">只处理专用号当前目录内已启用群的进退群事件。缺号和冲突交由人工核对。中断期间可能漏报，恢复后不补推退群。{!direct&&'WAHA 要求在本机连接地址中传递密钥，服务端日志可能记录密钥。'}</small>
        </>}
        {filing&&<section class="grp-check-summary grp-filing" aria-label="客户建档设置">
          <label class="field">默认建档渠道（选填）
            <input maxLength={120} value={channel} placeholder="例如线上公开课"
              onInput={e=>{setChannel(e.currentTarget.value);confirm(false);permit(false)}}/>
          </label>
          <small class="mt-hint">本次监测中渠道为空的群将保存此设置。已有的群渠道和客户手动修改的渠道会保留。</small>
          <label><input type="checkbox" checked={profiles} onChange={e=>{setProfiles(e.currentTarget.checked);confirm(false);permit(false)}}/> 查询并补齐成员姓名和头像</label>
          <small class="mt-hint">{profiles?
            <>通过{direct?'专用号设备':'本机 WAHA'}逐一查询已核实号码的在群成员，只补空白资料。{direct&&'也可从授权群后续消息头获取公开昵称，不读取正文。'}受隐私设置限制时，姓名或头像可能不可见。</>:
            '仅使用名册或进群记录附带的姓名和内嵌头像，不额外查询。'}</small>
        </section>}
        <label><input type="checkbox" checked={allow} onChange={e=>confirm(e.currentTarget.checked)}/> 我已核实这是专用号「{monitor.name}」，同意按所选频率读取群目录{filing&&profiles&&'，并查询成员姓名和头像'}{defaultChannel&&'，未填渠道的群使用「'+defaultChannel+'」'}</label>
        {members&&<label><input type="checkbox" checked={authorized} onChange={e=>permit(e.currentTarget.checked)}/> 我允许读取授权群及新增群的成员标识、号码和角色，按可靠号码匹配或新建客户，缺号与冲突交由人工核对</label>}
      </>}
      {phase==='checking'&&<p role="status">正在核对身份…</p>}
      {phase==='loadingCode'&&<p role="status">正在获取配对码…</p>}
      {phase==='offline'&&<p role="alert">本机会话未登录或未就绪（{data.status}）。请在 WAHA 中启动专用会话后重新核对。</p>}
      {problem&&<p role="alert" class="mt-error">{problem}</p>}
      {(syncing||finished&&data.started)&&<>
        {syncing&&data.background&&<p>后台同步中 · 每 {data.interval} 分钟 · {data.members?'群目录和在群名册':'群目录'}{data.events&&<> · <span>实时进退群</span></>}<br/>离开页面或锁定工作区后继续，完全退出应用、手动停止或撤权后停止。</p>}
        <strong role="status">{{directory:'正在读取群目录…',roster:data.recheck?.state==='running'?'正在补核单群名册…':'正在同步在群名册…',profiles:'名册已保存，正在补齐客户资料…',reconnecting:direct&&!data.waitSeconds?'设备连接中断，正在重新核对专用号…':'暂时无法核对专用号，约 '+data.waitSeconds+' 秒后重试',waiting:'等待下一轮 · 约 '+Math.ceil(data.waitSeconds/60)+' 分钟',done:'本轮同步完成',stopped:'已停止',failed:'本轮未完成'}[phase]}</strong>
        {data.reconnectingCheck&&!finished&&<p role="status">重连后正在复核{data.members?'群目录和已授权名册':'群目录'}。</p>}
        {data.lastRecheck&&<p class="mt-hint">重连后已复核 {data.reconnectChecks} 轮 · <span>{data.lastRecheck}</span></p>}
        {data.recheck&&(!finished||data.recheck.state!=='running')&&<p class="grp-check-summary">单群补核 · {data.recheck.externalId}<br/>{recheckResult(data.recheck)}</p>}
        <div class="mt-compare">{[['发现群','discovered'],['变更群','changed'],['名册行','received'],['新建客户','created'],['待核对','pending']].map(([label,key])=>
          <div key={key}>{label}<strong>{data[key]??0}</strong></div>)}</div>
        <p class="mt-hint">本轮核对 {data.checkedGroups??0} 份名册，{data.unchanged??0} 份无变化，跳过 {data.skipped??0} 项。仅统计本机服务返回的内容，已保存的批次会保留。</p>
        {(data.members||data.events)&&<section class="grp-check-summary grp-filing" aria-label="客户资料更新">
          <strong>建档渠道 · {data.defaultChannel?'未设置渠道的群使用「'+data.defaultChannel+'」':'沿用各群设置'}</strong>
          {data.profiles?<p>资料查询 · 已核对 {data.profileChecked??0} 位{!finished&&' · 待查询 '+(data.profilePending??0)+' 位'}
            <br/>补齐姓名 {data.profileNames??0} 位 · 补齐头像 {data.profilePhotos??0} 位 · 跳过 {data.profileSkipped??0} 位</p>:
            <small class="mt-hint">仅补齐名册或进群记录附带的姓名和头像。</small>}
        </section>}
        {(data.partialRosters>0||data.failedRosters>0)&&<RosterIssues key={data.issueRevision} data={data} direct={direct}
          open={(finished||data.background)&&((groupId)=>{leave();go('groups',{groupId,tab:'members'})})}/>}
        {data.events&&<div class="mt-stack">
          <strong role="status">实时进退群 · {finished?'已停止':({connecting:'正在连接',live:direct?'已连接 · 监测 '+data.monitoredGroups+' 个群':'已连接',retrying:'连接中断，正在重试',unavailable:'连接不可用，请检查 WAHA 版本及事件权限'})[data.eventStatus]}</strong>
          <p>本次更新 {data.eventCount} 条 · 新建客户 {data.eventCreated} 位 · 待核对 {data.eventPending} 条 · 重复 {data.eventDuplicates} 条 · 跳过 {data.eventSkipped} 条</p>
          {!!data.eventLast&&<small>最近保存于 {data.eventLast} · 明细见群组的进退群记录</small>}
          {(data.eventInterruptions>0||data.eventStatus==='unavailable')&&<small class="mt-error">实时连接{data.eventInterruptions>0?'曾中断 '+data.eventInterruptions+' 次':'不可用'}，期间可能漏报。名册缺员不会算作退群。</small>}
        </div>}
        {!!data.lastComplete&&<small>已完成 {data.rounds} 轮 · 最近完成于 {data.lastComplete}</small>}
      </>}
      <div class="form-actions">
        {!finished&&!['setup','loading','forget'].includes(phase)&&<button class="btn" onClick={()=>{stop();show({...data,image:null,phase:'stopped'})}}>停止同步</button>}
        {phase==='ready'&&<button class="btn primary" disabled={!allow||members&&!authorized} onClick={()=>proceed('start')}>开始同步</button>}
        {syncing&&data.background&&<button class="btn primary" onClick={()=>leave()}>离开并继续同步</button>}
        {finished&&config&&<button class="btn" onClick={reset}>重新核对</button>}
        {finished&&<button class="btn" onClick={()=>leave()}>返回群目录</button>}
        {finished&&data.started&&<button class="btn primary" onClick={()=>leave(true)}>查看接收批次</button>}
      </div>
    </section>
  </Modal>
}
