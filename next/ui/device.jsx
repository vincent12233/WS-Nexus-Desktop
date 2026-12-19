import { useEffect, useRef, useState } from 'preact/hooks'
import { call } from './api.js'
import { Radio, History } from './icons.js'
import { Modal } from './modules.jsx'
import './device-sync.css'

const actions={create:'创建并启动',start:'启动会话',restart:'重启会话',stop:'停止会话',logout:'退出登录',forget:'清除本机配对'}
const changed=()=>window.dispatchEvent(new Event('nexus-devices'))
const seatRole=role=>role==='support'||role==='vip'
const roleName=role=>role==='vip'?'VIP':role==='support'?'客服':'助理'
const eventState={connecting:'事件连接中',live:'变动接收中',retrying:'事件重连中',unavailable:'事件不可用'}
const valid=n=>/^\+\d{7,15}$/.test(n)
const offline={
  MISSING:'未找到此会话。请检查会话名称，或在本机新建。',
  SCAN_QR_CODE:'需要扫码。可在本机 WAHA 中登录，也可以在这里查看配对码。',
  STOPPED:'会话已停止。可以在这里重新启动。',
  STOPPING:'会话正在停止，请稍后重新核对。',
  STARTING:'会话正在启动，请稍后重新核对。',
  FAILED:'会话连接失败，请在本机 WAHA 中检查登录状态。'
}

export function DeviceImport({row,go,close,refresh,notify,fromChat=false,editAuthorization,quickGrant,webLogin}) {
  const account=row.code
  const seat=seatRole(row.role)
  const label=roleName(row.role)
  const [method,setMethod]=useState(seat?{transport:row.transport||'waha'}:{})
  const access={account,role:row.role,revision:row.revision,generation:row.generation,...method}
  const [config,configure]=useState(null)
  const [progress,show]=useState({phase:'loading'})
  const [error,warn]=useState('')
  const [consent,allow]=useState(false)
  const [confirm,approve]=useState(false)
  const [range,selectRange]=useState(fromChat?'all':'single')
  const [interval,frequency]=useState(0)
  const [peer,identify]=useState('')
  const [pair,permitPair]=useState(false)
  const [me,setMe]=useState('')
  const [background,keep]=useState(false)
  const [resume,setResume]=useState(!!quickGrant)
  const [liveEvents,setLiveEvents]=useState(false)
  const [send,setSend]=useState(false)
  const [sendFiles,setSendFiles]=useState(false)
  const [media,setMedia]=useState(false)
  const [portraits,setPortraits]=useState(true)
  const [profileNames,setProfileNames]=useState(fromChat)
  const canCollect=!seat&&background&&media
  const [suggestFill,setSuggestFill]=useState(!seat)
  const [fillWhenLinked,setFillWhenLinked]=useState(fromChat)
  const [operation,ask]=useState('')
  const direct=config?.transport==='device'
  const simple=!!quickGrant&&direct&&!seat
  const canResume=!!window.nexusWhatsAppWeb&&direct&&!seat&&background&&range!=='known'
  const single=range==='single',follow=range==='customers',known=range==='known'||follow
  const invalidPeer=phone=>!seat&&single&&(!valid(peer)||peer===phone)
  const scope=seat?{scope:'rooms',role:row.role}:{scope:range,peer:single?peer:'',media,includeArchived:direct}
  const op=useRef(null)
  const phase=progress.phase
  const webConflict=webLogin&&me&&((config?.phone&&me!==config.phone)||(phase==='ready'&&me!==progress.phone))
  const webInput=<label class="field">本人登录号码<input type="tel" required value={me} readOnly={!!webLogin?.phone||!webLogin&&!!config?.phone} autoComplete="off" placeholder="带 + 和国家区号"
    maxLength={24} onInput={e=>{setMe(e.currentTarget.value.replace(/[ ()-]/g,''));allow(false);approve(false)}}/></label>
  const waiting=phase==='waiting'
  const busy=phase==='checking'||phase==='syncing'||phase==='loadingCode'||waiting
  function stop(){
    const job=op.current
    op.current=null
    if(!job)return
    clearTimeout(job.timer)
    if(job.ticket)call('device.stop',{ticket:job.ticket}).catch(()=>{})
  }
  function fail(e){
    stop()
    warn(e.message)
    show(p=>p.phase==='syncing'||p.phase==='waiting'?{...p,phase:'failed'}:{phase:'failed'})
  }
  useEffect(()=>{
    let active=true
    call('device.info',access).then(info=>{
      if(!active)return
      setMe(webLogin?webLogin.phone||'':info.phone)
      keep(fromChat||seat||info.transport==='device')
      configure(info.port?info:{...info,source:'default'})
      show({phase:'setup'})
    }).catch(e=>{if(active)fail(e)})
    return ()=>{active=false;stop()}
  },[method])

  useEffect(()=>{
    if(phase!=='code'&&phase!=='loadingCode')return
    const job=op.current
    let watching=true,timer,expiry
    function hide(){
      if(watching&&op.current===job)fail(new Error('配对码已隐藏，请重新核对。'))
    }
    async function verify(){
      try {
        const data=await call('device.poll',{ticket:job.ticket})
        if(!watching||op.current!==job)return
        if(data.phase==='ready')show(data)
        else timer=setTimeout(verify,1000)
      }catch(e){if(watching&&op.current===job)fail(e)}
    }
    if(phase==='code'){
      timer=setTimeout(verify,1000)
      expiry=setTimeout(hide,30000)
    }
    window.addEventListener('blur',hide)
    document.addEventListener('visibilitychange',hide)
    if(document.hidden)hide()
    return ()=>{
      watching=false
      clearTimeout(timer)
      clearTimeout(expiry)
      window.removeEventListener('blur',hide)
      document.removeEventListener('visibilitychange',hide)
    }
  },[phase])
  async function step(job,action,args){
    try {
      const data=await call('device.'+action,args)
      if(op.current!==job){
        if(action==='probe') call('device.stop',{ticket:data.ticket}).catch(()=>{})
        return
      }
      job.ticket=data.ticket
      // The workbench explicitly asks for permission to display a pairing code
      // when required. Show it once, only while the window is still in focus.
      if(job.showPairing&&data.phase==='offline'&&data.status==='SCAN_QR_CODE'){
        job.showPairing=false
        if(!document.hidden&&document.hasFocus()){
          show({phase:'loadingCode'})
          return step(job,'code',{ticket:job.ticket,confirm:true})
        }
      }
      if(action==='start'&&data.phone)webLogin?.confirm(data.phone)
      if(action==='start'&&data.phone)configure(current=>({...current,phone:data.phone}))
      if(action==='start'&&data.background){
        op.current=null
        changed()
        const hint=simple?'':!fromChat?'点击「查看会话」进入消息工作台。':send?'同步期间可逐条确认回复。':'可在会话中授权回复。'
        notify(seat?'正在读取群目录，请选择要接收的群聊':'助理 '+account+' 已开启后台接收。'+hint)
        if(seat||fromChat)leave('chat',{role:row.role,synced:fromChat})
        else leave()
        return
      }
      show(data)
      if(data.phase==='checking'||data.phase==='syncing'||data.phase==='loadingCode'){
        job.timer=setTimeout(()=>step(job,'poll',{ticket:job.ticket}),70)
      } else if(data.phase==='waiting'){
        job.timer=setTimeout(()=>step(job,'poll',{ticket:job.ticket}),Math.max(1,Math.min(15,data.waitSeconds))*1000)
      } else if(data.phase==='offline'||data.phase==='done'){
        if(data.phase==='done')op.current=null
        if(data.phase==='offline')warn(direct?'需要扫码，请在下方确认后显示配对码。':offline[data.status]||'无法确认会话身份，请检查本机服务。')
      }
    }catch(e){if(op.current===job)fail(e)}
  }
  function probe(event){
    event.preventDefault()
    const input=event.currentTarget.elements.namedItem('secret')
    if(operation||!consent||webConflict||webLogin&&!valid(me))return
    if(webLogin&&!webLogin.current(me))return fail(new Error('网页登录已变化，请重新核对本人号码。'))
    const args={...access,manage:true,consent,...(webLogin?{webPhone:me}:{}),...(direct?{me,...scope}:{port:Number(config.port),source:config.source,secret:input.value})}
    if(input)input.value=''
    const job=op.current={showPairing:simple&&consent}
    show({phase:'checking'})
    step(job,'probe',args)
  }
  function pairing(action){
    const job=op.current
    if(!job||(action==='code'&&!pair))return
    warn('');permitPair(false)
    show({phase:action==='code'?'loadingCode':'checking'})
    step(job,action,{ticket:job.ticket,confirm:pair})
  }
  async function control(){
    const action=operation
    ask('');warn('');approve(false);permitPair(false)
    show({phase:'checking'})
    if(action==='transport'){
      try {
        await call('device.transport',{...access,transport:direct?'waha':'device',confirm:true})
        notify('已切换接入方式，请重新核对原账号身份')
        leave()
      } catch(e){fail(e)}
      return
    }
    if(action==='forget'){
      try {
        await call('device.forget',{...access,confirm:true})
        configure({...config,remembered:false})
        notify('已清除这台电脑上的配对资料')
        reset()
      } catch(e){fail(e)}
      return
    }
    const job=op.current
    if(job)step(job,'control',{ticket:job.ticket,operation:action,confirm:true})
  }
  function start(){
    const job=op.current
    if(!job||!confirm||webConflict)return
    if(webLogin&&(!webLogin.current(me)||me!==progress.phone))return fail(new Error('网页登录已变化，请重新核对本人号码。'))
    show({...progress,phase:'syncing'})
    step(job,'start',{ticket:job.ticket,confirm,...(webLogin?{webPhone:me}:{}),...scope,interval,background,profileNames:!seat&&background&&profileNames,resume:canResume&&resume,...(canCollect?{portraits}:{}),
      liveEvents,suggestFill,fillWhenLinked:suggestFill&&!known&&fillWhenLinked,send,sendFiles:seat&&send&&sendFiles})
  }
  function reset(transport=config.transport){
    setLiveEvents(false)
    ask('');setMedia(false);setSend(false);setSendFiles(false);keep(fromChat||seat||direct);stop();selectRange(fromChat?'all':'single');identify('');frequency(0);permitPair(false);warn('');allow(false);approve(false)
    if(seat&&(direct||transport!==config.transport)){
      configure(null);show({phase:'loading'});setMethod({transport})
    }else show({phase:'setup'})
  }
  function leave(page,target){
    stop()
    close()
    if(page)go(page,{account,...target})
    refresh().catch(e=>notify(e.message))
  }
  const authorize=editAuthorization||(()=>leave('enrich',{tab:'coverage',account,authorize:true}))
  const picker=<>
    <label class="field">接收范围<select value={range}
      onChange={e=>{selectRange(e.currentTarget.value);approve(false);identify('');setSend(false);setLiveEvents(false)}}>
      <option value="single">仅指定一位联系人</option><option value="all">全部可用私聊</option>
      <option value="customers">跟随客户中心</option><option value="known">仅本机已有私聊</option></select></label>
    {known&&<p class="mt-hint">{follow?'仅接收客户中心名单内的号码，最多 1 万个有效国际号码。持续接收时自动纳入新增客户。要接收未匹配号码，请选「全部可用私聊」。':'按助理 '+account+' 开始时已有的会话接收，最多 1 万个。不会自动收录新号码或同步通讯录。'}
      {direct?'不请求整份历史，可按会话补收。':'WAHA 可能读取会话目录，只获取范围内的私聊消息。'}</p>}
    {single&&<label class="field">测试联系人号码<input value={peer} type="tel" autoComplete="off"
      placeholder="例如 +12025550123" maxLength={24} onInput={e=>{identify(e.currentTarget.value.replace(/[ ()-]/g,''));approve(false)}}/></label>}
    {direct&&<p class="mt-hint">所选私聊统一接收，包括已归档会话。{single?'单人模式不向手机请求完整历史。':!known&&'授权后先显示手机返回的会话，历史消息在后台补收。未匹配号码也可回复。'}</p>}
    {config?.media&&<label><input type="checkbox" checked={media} onChange={e=>{setMedia(e.currentTarget.checked);approve(false)}}/> 本次允许媒体附件（含待关联号码）
      <br/><span class="mt-hint">持续接收时可选自动采集头像。关闭授权后保留已下载文件。</span>
    </label>}
  </>
  const controls=phase==='setup' ? [...(direct&&config.remembered?['forget']:[]),...(seat?[]:['transport'])] :
    direct?[]:
    phase==='ready'&&config.phone===progress.phone ? ['restart','stop','logout'] :
    phase==='offline'&&progress.status==='MISSING'?['create']:
    phase==='offline'&&progress.status==='STOPPED'?['start']:[]
  const operationName=key=>key==='transport'?'切换到'+(direct?'本机 WAHA':'设备直连'):actions[key]
  const blocked=!seat&&config&&(config.paused||!config.archive)
  const result=['done','failed','stopped'].includes(phase)
  return <Modal title={(seat?'连接'+(row.role==='vip'?' VIP ':'客服')+'群聊':'接收私聊')+' · '+account} close={()=>leave()}>
    <section class={phase==='ready'?'mt-stack device-review':'mt-stack'}>
      {phase==='loading'&&<p role="status">正在检查本机授权…</p>}
      {phase==='setup'&&!operation&&(blocked?<div class="mt-stack">
        {simple&&!config.paused&&<>
          <p>允许本账号在这台电脑保存一对一聊天记录。首次采集请用网页登录的同一号码配对。</p>
          <button class="btn primary" onClick={quickGrant}>允许保存私聊并继续</button>
        </>}
        {(!simple||config.paused)&&<p>{config.paused?'接收已暂停。请在自动化中心检查本助理的接收范围。':'请先在助理授权中开启一对一聊天记录导入。不会开启模型或媒体权限。'}</p>}
        {config.paused?<button class="btn" onClick={()=>leave('automation',{tab:'feeds'})}>查看接收范围</button>:
          <button class="btn" onClick={authorize}>检查助理授权</button>}
      </div>:<form class="mt-stack" onSubmit={probe} autoComplete="off">
        {seat&&<label class="field">接入方式<select value={config.transport} onChange={e=>reset(e.currentTarget.value)}>
          <option value="waha">本机 WAHA</option><option value="device">设备直连</option>
        </select></label>}
        {direct?<><p>{simple?webLogin?.phone?'已读取网页版本人号码。首次采集可能还需要扫码。':'请输入网页版个人资料中的本人号码，按提示用手机扫码。':<>用手机的“已关联设备”在本机登录。{seat?'核对本人号码后，逐个选择要接收的群聊。':'核对账号后，统一接收所选范围的一对一聊天。'}配对资料加密保存在本机。</>}</p>
          {!config.installed?<p class="mt-error" role="alert">设备直连暂不可用。请重新安装含设备组件的完整程序。使用精简版时，请确认已安装 Node.js 22 或更高版本。{seat&&'也可以改用本机 WAHA。'}</p>:<>
            {webInput}
            {simple?<details><summary>采集范围 · {single?'指定号码':follow?'跟随客户中心':known?'已有会话':'全部可用私聊'}{media?'和附件':''}</summary>{picker}</details>:!seat&&picker}
          </>}
        </>:<>
        {webLogin&&webInput}
        <p>连接这台电脑上的 WAHA 会话。{seat?'核对本人号码后可查看群目录，逐群选择接收范围。':'先核对本人号码，确认后才会读取私聊。'}</p>
        {config.phone&&<p class="mt-hint">上次核对的号码　<b>{config.phone}</b></p>}
        <div class="form-grid">
          <label class="field">本机端口<input type="number" min="1" max="65535" required placeholder="查看 WAHA 设置"
            value={config.port||''} onInput={e=>configure({...config,port:e.currentTarget.value})}/></label>
          <label class="field">会话名称<input maxLength={64} required value={config.source}
            onInput={e=>configure({...config,source:e.currentTarget.value})}/></label>
        </div>
        <label class="field">访问密钥<input name="secret" type="password" maxLength={256} autoComplete="new-password" placeholder="仅本次使用，未设置可留空"/></label>
        <p class="mt-hint">仅连接 127.0.0.1。请核实端口属于你的 WAHA 服务。密钥不保存到资料库。</p>
        </>}
        {(!direct||config.installed)&&<>
        {webConflict&&<p class="mt-error" role="alert">本人号码与该助理原绑定号码不一致，请检查网页版登录账号。</p>}
        {!seat&&!config.media&&<p class="mt-hint">接收附件和采集会话头像需要媒体权限。<button class="link" type="button" onClick={authorize}>检查助理授权</button></p>}
        <label><input type="checkbox" checked={consent} onChange={e=>allow(e.currentTarget.checked)}/> 我允许检查此会话的登录身份{simple&&'，需要配对时在本机显示二维码'}</label>
        <div class="form-actions"><button class="btn primary" disabled={!!operation||!consent||!!webConflict||webLogin&&!valid(me)||direct&&(!valid(me)||invalidPeer(me))}>核对身份</button></div>
        </>}
      </form>)}
      {phase==='ready'&&!operation&&<>
        <p role="status">登录号码　<strong><bdi>{progress.phone}</bdi></strong>　·　{direct?'设备直连':config.source}</p>
        {webLogin&&<p class={webConflict?'mt-error':'mt-hint'} role="status">{webConflict?'网页版与采集号码不一致，已阻止接收。':webLogin.phone?'与网页版本人资料号码一致。':'与手动填写的网页版号码一致，请确认这是当前登录账号。'}</p>}
        {seat?<p class="mt-hint">连接后可逐群选择是否接收附件。{direct?'接收未归档群的新消息，手动补收仅含文字。断线期间可能漏收。':'每 15 秒检查一次本机服务提供的记录。'}群成员不会自动加入客户主档。</p>:
          direct?<p class="mt-hint">持续接收{single?peer+' 的私聊':follow?'客户中心当前及后续建档客户的私聊':known?'本次开始时助理 '+account+' 在本机已有的私聊':'全部可用私聊'}{media&&(single||known?'及已授权的实时附件':'，含授权范围内的实时附件和设备回传的历史附件')}。</p>:<>
          {picker}
          <label><input type="checkbox" checked={background} onChange={e=>{keep(e.currentTarget.checked);setLiveEvents(false);setSend(false);approve(false)}}/> 保持在线连接 · 切换页面或锁定后继续接收</label>
          <label class="field">接收频率<select value={String(interval)} onChange={e=>{frequency(Number(e.currentTarget.value));setLiveEvents(false);approve(false)}}>
            <option value="0">{background?(liveEvents?'实时通知 + ':'')+'每 '+(single?5:15)+' 秒检查一次':'只接收一次'}</option>
            {[5,15,30].map(n=><option key={n} value={n}>每 {n} 分钟检查一次</option>)}
          </select></label>
        </>}
        {!seat&&background&&<label><input type="checkbox" checked={profileNames} onChange={e=>{setProfileNames(e.currentTarget.checked);approve(false)}}/> 用 WhatsApp 显示名补齐仅有号码的客户姓名</label>}
        {canCollect&&<div>
          <label><input type="checkbox" checked={portraits} onChange={e=>{setPortraits(e.currentTarget.checked);approve(false)}}/> 自动采集会话头像</label>
          <p class="mt-hint">仅采集接收范围内可见的头像。{!direct&&'仅使用本机 WAHA 返回的内嵌图片。'}待关联头像随会话保存，不单独建档。匹配客户后只补空头像。停止采集后保留已保存的图片。</p>
        </div>}
        {!direct&&background&&!interval&&<>
          <label><input type="checkbox" checked={liveEvents} onChange={e=>{setLiveEvents(e.currentTarget.checked);approve(false)}}/> 接收 WAHA 实时通知 · 有新消息时提前同步</label>
          {liveEvents&&<p class="mt-hint">通知可能包含整个账号的消息。按所选范围同步，不保存通知正文。{!seat&&'已核实的私聊表情会关联到原消息。'}断开后仍定时检查。</p>}
        </>}
        {!simple&&background&&<label><input type="checkbox" checked={send} onChange={e=>{setSend(e.currentTarget.checked);setSendFiles(false);approve(false)}}/> 允许逐条发送 · 每条回复都要确认</label>}
        {seat&&send&&<label><input type="checkbox" checked={sendFiles} onChange={e=>{setSendFiles(e.currentTarget.checked);approve(false)}}/> 本次允许向已选群逐件发送附件，不读取群聊附件</label>}
        {canResume&&<label><input type="checkbox" checked={resume} onChange={e=>{setResume(e.currentTarget.checked);approve(false)}}/> 下次解锁自动恢复接收（不含发送）</label>}
        {!seat&&<label><input type="checkbox" checked={suggestFill} onChange={e=>{setSuggestFill(e.currentTarget.checked);setFillWhenLinked(false);approve(false)}}/> 对照客户中心生成补档建议
          <br/><span class="mt-hint">按完整号码关联已有客户，从私聊问答提取建议。{!known&&'未匹配的消息保留在「待关联」，不新建客户。'}</span>
        </label>}
        {!seat&&suggestFill&&!known&&<label><input type="checkbox" checked={fillWhenLinked}
          onChange={e=>{setFillWhenLinked(e.currentTarget.checked);approve(false)}}/> 匹配后自动补空
          <br/><span class="mt-hint">待关联号码匹配到客户中心后，用本次授权的明确问答补充空白项。已有值、锁定项和冲突不改。可在补档批次中撤销。</span>
        </label>}
        {simple?<p class="mt-hint">锁定后可继续接收。停止连接或选择「断开并锁定」会取消自动恢复。</p>:<p class="mt-hint">{!seat&&!known&&<>{!direct&&!single?'包括已归档和未读私聊。':''}待关联号码也能授权回复。</>}{background?'锁定后继续接收。选择「断开并锁定」、撤销授权或完全退出应用后停止接收。':interval>0?'关闭窗口后停止定时接收。':''}{send?'锁定会取消发送授权。':seat?'不会发送消息。':'仅接收。可在私聊中点击「在线发送」另行授权。'}</p>}
        <label><input type="checkbox" checked={confirm} onChange={e=>approve(e.currentTarget.checked)}/> 我确认这是{label} {account} 的账号，同意读取{seat?'群目录':follow?'客户中心'+(background||interval?'当前及后续建档':'已有')+'客户的私聊文字':known?'本机已有私聊文字':single?'指定号码的私聊文字':'全部可用的一对一文字'}{direct&&!seat?'，含已归档私聊':''}{!seat&&media?'及授权范围内的附件':''}{!seat&&background&&profileNames?'，用 WhatsApp 显示名补齐仅有号码的客户姓名':''}{canCollect&&portraits?'，并自动保存会话头像':''}{interval>0?'，并每 '+interval+' 分钟检查一次':''}</label>
        <div class="form-actions">
          <button class="btn" onClick={()=>leave()}>取消</button>
          <button class="btn primary" disabled={!confirm||!!webConflict||invalidPeer(progress.phone)} onClick={start}>{seat?'读取群目录':'开始接收'}</button>
        </div>
      </>}
      {controls.length>0&&(operation?<div class="device-control">
        <p>确认{operationName(operation)} · {operation==='transport'||direct?account:config.source}？{operation==='transport'?'保留原助理的历史和授权，仍需核对同一个登录号码。切换不会解除手机配对。':operation==='forget'?'下次需要重新扫码。要解除手机关联，请在手机上退出此设备。':operation==='logout'?'将解除登录，下次需要重新配对。':operation==='stop'||operation==='restart'?'会中断当前会话的连接。':'将更改这台电脑上的 WAHA 会话。'}</p>
        <div class="form-actions"><button class="btn" onClick={()=>ask('')}>取消操作</button>
          <button class="btn primary" onClick={control}>确认{operationName(operation)}</button></div>
      </div>:<div class="mt-actions">{controls.map(key=><button key={key} class="link" onClick={()=>{ask(key);approve(false);allow(false)}}>{operationName(key)}</button>)}</div>)}
      {busy&&<p role="status">{waiting?'本轮已完成，约 '+Math.ceil(progress.waitSeconds/60)+' 分钟后再次检查':
        phase==='loadingCode'?'正在获取本机配对码…':phase==='checking'?'正在核对登录身份…':seat?'正在读取群目录…':
          background?'正在开启后台接收…':'正在接收私聊 · 已检查 '+progress.completed+' 个会话'}</p>}
      {interval>0&&progress.lastComplete&&<p class="mt-hint">已完成 {progress.rounds} 轮，共新增 {progress.added} 条。上次完成于 {progress.lastComplete}。下方仅显示当前一轮。</p>}
      {error&&<p class="mt-error" role="alert">{error}</p>}
      {phase==='offline'&&progress.status==='SCAN_QR_CODE'&&<>
        <p class="mt-hint">扫码将把手机账号关联到这台电脑。关闭窗口只停止读取，解除关联请到手机的“已关联设备”。</p>
        <label><input type="checkbox" checked={pair} onChange={e=>permitPair(e.currentTarget.checked)}/> 我确认这是自己的{simple?'本机会话':'本机测试会话'}</label>
        <div class="form-actions"><button class="btn primary" disabled={!pair} onClick={()=>pairing('code')}>显示配对码</button></div>
      </>}
      {phase==='code'&&<>
        <p role="status">请用自己的{simple?'账号':'测试账号'}，在手机的“已关联设备”中选择“关联设备”。</p>
        <img alt="本机会话配对码" src={progress.image} draggable={false} style="display:block;width:220px;max-width:100%;padding:10px;background:white;margin:auto" />
        <p class="mt-hint">配对码仅显示 30 秒，切换窗口会隐藏。请勿截图或分享。</p>
        <div class="form-actions">
          <button class="btn" onClick={()=>reset()}>取消配对显示</button>
          {simple?<small role="status">扫码后自动核对登录号码</small>:<button class="btn primary" onClick={()=>pairing('check')}>我已扫码，核对身份</button>}
        </div>
      </>}
      {phase==='done'&&<strong>本轮接收完成</strong>}
      {phase==='stopped'&&<strong>已停止</strong>}
      {!seat&&(phase==='syncing'||waiting||result)&&progress.discovered!=null&&<>
        <div class="mt-compare">{[['已关联','linked'],['待关联','pending'],['重复','duplicate'],['跳过','skipped'],['待核实','invalid']].map(([label,key])=>
          <div key={key}>{label}<strong>{progress[key]}</strong></div>)}</div>
        <p class="mt-hint">{progress.followCustomers?'跟随客户中心 · ':progress.knownOnly&&'仅本机已有私聊 · '}本轮发现 {progress.discovered} 个私聊，排除 {progress.excluded} 个。群聊和不支持的类型会跳过，来源或方向不明的内容不写入。只统计本机服务此次返回的记录，无法证明历史完整。</p>
        {phase!=='done'&&<p class="mt-hint">已保存的批次会保留。重新接收时按原消息编号去重。</p>}
        {waiting&&<p class="mt-hint">保留此窗口以继续检查。停止后可查看归档。</p>}
      </>}
      {(busy||result||phase==='offline')&&<div class="form-actions">
        {busy&&<button class="btn" onClick={()=>{stop();show({...progress,phase:'stopped'})}}>停止接收</button>}
        {phase==='offline'&&!operation&&<button class="btn" onClick={()=>pairing('check')}>刷新登录状态</button>}
        {config&&(result||phase==='offline')&&<button class="btn" onClick={()=>reset()}>重新核对</button>}
        {!seat&&result&&progress.discovered!=null&&<>
          <button class="btn" onClick={()=>leave('automation',{tab:'batches'})}>查看接收批次</button>
          <button class="btn" onClick={()=>leave('chat',{role:'assistant'})}>此助理的会话</button>
        </>}
        {!seat&&result&&<button class="btn primary" onClick={()=>leave('enrich',{tab:'coverage'})}>查看归档</button>}
      </div>}
    </section>
  </Modal>
}

const historyStatus={
  partial:'历史批次未收齐，请在手机核对或重试。实时消息仍可接收。',
  recent:'最近 15 分钟内已请求过手机历史，未重复请求',requested:'已请求手机历史',accepted:'手机已接受，等待返回',received:'收到手机历史批次',
  retrying:'正在重试历史接收',empty:'手机未返回可用私聊消息',expired:'历史请求已过期',declined:'手机拒绝了历史请求',
  unsupported:'手机不支持此历史请求','phone-offline':'手机离线，未能补收历史',timeout:'等待手机历史超时',
  error:'历史接收中断',busy:'手机正在同步，请稍后重试','directory-error':'目录同步遇到问题，请核对接收记录'
}

function historyNotice(row){
  const {historySync,historyAttempt,historyGap,historyProgress,historyWaitSeconds}=row
  if(historySync==='scheduled'){
    const wait=historyWaitSeconds>0?'约 '+Math.ceil(historyWaitSeconds/60)+' 分钟后':'稍后'
    return (historyGap?'历史批次不连续，':'')+wait+'自动补收'+(historyAttempt?'（第 '+historyAttempt+' 次）':'')+'。可继续聊天。'
  }
  if(historySync==='receiving'){
    if(historyGap)return '历史批次不连续，正在等待缺少的批次。'
    return '正在接收手机历史'+(historyProgress>0?' '+historyProgress+'%':'')
  }
  if(historySync==='requested'&&historyAttempt)return '正在自动补收历史（第 '+historyAttempt+' 次）'
  return historyStatus[historySync]
}

export function archiveNotice(row){
  if(row.archiveWaiting)return '收发已暂停，核对完成后自动恢复。'
  return row.role==='assistant'&&row.archiveLimited?'正在后台核对归档，已按授权接收私聊。已标记为归档的会话仍需核实。':''
}

function privateSyncHint(row) {
  if(row.archiveWaiting||row.phase!=='online')return ''
  if(row.directoryCount||row.added)return row.send?'可打开会话逐条确认回复。':'可在会话中点击「在线发送」授权回复。'
  if(row.historyQueued||['requested','accepted','receiving'].includes(row.historySync))return '会话和新消息会陆续显示，无需等待历史同步完成。'
  return ''
}

function PrivateProgress({row}) {
  // These are intake counts for this connection, not the current size of the customer list.
  const counts=[
    !row.knownOnly&&!row.peer&&['已核对会话',row.directoryCount,'个'],
    ['实时新增',row.liveReceived,'条'],
    ['历史补收',row.historyReceived,'条'],
    !row.knownOnly&&['接收时待关联',row.pending,'条']
  ].filter(Boolean)
  const details=[
    row.historyQueued>0&&'历史待处理 '+row.historyQueued+' 批',
    row.duplicate>0&&'已去重 '+row.duplicate+' 条',
    row.skipped>0&&'已跳过 '+row.skipped+' 条',
    row.invalid>0&&'无法核实 '+row.invalid+' 条',
    row.excluded>0&&'已排除 '+row.excluded+' 个会话'
  ].filter(Boolean)
  return <div class="device-progress" role="group" aria-label="本次连接的接收统计">
    <div class="device-metrics">
      {counts.map(([label,value,unit])=><span key={label}>{label} <strong>{value}</strong> {unit}</span>)}
    </div>
    {details.length>0&&<small>{details.join(' · ')}</small>}
  </div>
}

export function ActiveConnections({connections,go,notify,inChat=false,expandScope,compact=false}){
  const [busy,working]=useState(false)
  const [pending,review]=useState(null)
  const {rows,errors}=connections
  async function run(item,action,expand=false){
    if(busy)return
    working(true)
    try{
      const group=item.account===''
      await call((group?'groupSync.':'device.')+action,{account:item.account,ticket:item.ticket,
        ...(action==='retryArchive'?{approval:item.approval,confirm:true}:{})})
      review(null)
      if(expand)expandScope({account:item.account,stoppedTicket:item.ticket})
      else if(action==='stop')notify(group?'已停止监控号同步':'已停止'+label(item)+' 的在线连接')
    }catch(e){notify(e.message)}
    finally {changed();working(false)}
  }
  const label=r=>r.account?roleName(r.role)+' '+r.account:'监控号'
  if(!rows.length&&!errors.length)return null
  return <div class="device-list" aria-label="在线连接">
    {rows.map(r=>{
      const direct=r.transport==='device'
      const seat=seatRole(r.role)
      const scope=seat?(r.catalogReady?'已选 '+r.watching.length+' / '+r.discovered+' 个群':'读取群目录中'):
        (r.followCustomers?'跟随客户中心 · '+r.customerCount+' 位':r.knownOnly?'仅本机已有私聊':r.peer||(direct&&!r.includeArchived?'仅未归档私聊':'全部可用私聊'))+
        (r.includeArchived?'':direct&&(r.peer||r.knownOnly)?' · 仅未归档':'')+(r.media?' · 含附件':'')
      const personal=r.role==='assistant'&&direct
      const canRetry=r.canRetryArchive&&!r.knownOnly
      const canExpand=expandScope&&r.role==='assistant'&&(r.knownOnly||r.followCustomers||r.peer)
      const reviewed=pending&&pending.ticket===r.ticket&&pending.approval===r.approval
      const confirming=canRetry&&reviewed&&!pending.expand
      const expanding=canExpand&&reviewed&&pending.expand
      const notice=archiveNotice(r)
      const hint=personal&&privateSyncHint(r)
      const retry=r.phase==='reconnecting'
      const waiting=r.phase==='waiting'
      const push=r.liveStatus==='live'
      const state=retry?(direct?'正在重连':r.waitSeconds+' 秒后重连'):r.archiveWaiting?'正在核对归档':r.recovering?'正在补收':push?'实时接收':waiting?'等待下轮':r.phase==='online'?'持续接收':'同步中'
      return <div class="device-row" data-private={personal} key={r.ticket}>
        <div class={'device-icon'+(retry?' issue':'')}><Radio/></div>
        <div class="device-id">
          <strong>{label(r)}</strong>　<span class="sync-status" data-live={!retry&&!r.archiveWaiting&&(push||r.phase==='online')}>{state}</span>
          {r.liveStatus&&!push&&<small>{r.liveStatus==='unavailable'?'实时通知不可用':r.liveStatus==='retrying'?'通知重连中':'正在连接通知'}，每 {r.interval} 秒检查一次</small>}
          <small>{direct?'设备直连':'WAHA'} · {r.account?scope+(r.sendFiles?' · 文字和附件均须确认':r.send?' · 逐条确认发送':' · 仅接收'):r.members?'群组和名册':'群组目录'}</small>
          {r.followCustomers&&<small>仅接收名单内号码{direct?'，不请求整份历史':''}。</small>}
          {notice&&<small role="status">{notice}</small>}
          {personal&&!r.archiveWaiting&&historyNotice(r)&&<small class={r.canRetryArchive&&r.historySync!=='scheduled'?'sync-issue':''} role="status">{historyNotice(r)}</small>}
          {!compact&&hint&&<small>{hint}</small>}
          {r.mediaIssues>0&&<small class="sync-issue" role="status">附件接收异常 {r.mediaIssues} 次，请在手机上核对。仅接收支持的格式，单件最多 8 MiB。</small>}
          {r.events&&<small>{eventState[r.eventStatus]||'等待事件'} · 已记录 {r.eventCount} · 待核对 {r.eventPending} · 中断 {r.eventInterruptions} 次</small>}
          {seat&&!!(r.invalid+r.skipped)&&<small>{direct?'本次':'本轮'}跳过 {r.skipped} 条，无法核实 {r.invalid} 条</small>}
          {r.notice&&<small role="status">{r.notice}</small>}
        </div>
        <div class="device-id">
          <strong>{r.account?'新增 '+(r.added+(direct||waiting?0:r.linked+r.pending))+' 条':'已核对 '+(r.members?r.checkedGroups:r.discovered)+' 个群'}</strong>
          {r.namesSaved>0&&<small>已补齐 {r.namesSaved} 位客户的显示名</small>}
          {r.role==='assistant'&&r.portraits&&<small>自动采集会话头像 · 已保存 {r.portraitsSaved} 张</small>}
          {personal&&(r.lastLive||r.lastHistory)?<>
            {r.lastLive&&<small>最近新消息　{r.lastLive}</small>}
            {r.lastHistory&&<small>最近历史　{r.lastHistory}</small>}
          </>:<small>{r.lastComplete?'上次同步 '+r.lastComplete:direct?'等待新消息':'首次同步中'}</small>}
        </div>
        <div class="mt-actions">
          {canExpand&&!expanding&&<button class="link" disabled={busy} onClick={()=>review({...r,expand:true})}>切换到全部私聊</button>}
          {personal&&<button class="link" onClick={()=>go('enrich',{tab:'coverage',account:r.account})}>归档核对</button>}
          {canRetry&&!confirming&&<button class="link" disabled={busy} onClick={()=>review(r)}>重试历史</button>}
          {(waiting||retry)&&(!direct||!r.account)&&<button class="link" disabled={busy} onClick={()=>run(r,'now')}>立即同步</button>}
          {!inChat&&<button class="link" onClick={()=>r.account?go('chat',{role:r.role||'assistant',account:r.account,synced:r.role==='assistant'}):go('groups',{sync:true})}>{r.account?'查看会话':'同步详情'}</button>}
          <button class="btn" disabled={busy} onClick={()=>run(r,'stop')}>停止连接</button>
        </div>
        {personal&&r.liveReceived!=null&&(compact?<details class="wa-stats">
          <summary>查看接收统计</summary><PrivateProgress row={r}/>
        </details>:<PrivateProgress row={r}/>)}
        {expanding&&<div class="mt-actions sync-confirm">
          <span>将停止助理 {r.account} 的当前连接，保留历史和配对。重新核对身份并授权后才会接收全部私聊，包括未匹配号码。取消后续授权将保持断开。</span>
          <button class="btn" disabled={busy} onClick={()=>review(null)}>取消</button>
          <button class="btn primary" disabled={busy} onClick={()=>run(r,'stop',true)}>停止并重新核对</button>
        </div>}
        {confirming&&<div class="mt-actions sync-confirm">
          <span>向助理 {r.account} 的手机重新请求私聊历史{r.includeArchived?'':'，仅未归档私聊'}。最多请求近 90 天、64 MB，实际范围由手机决定。</span>
          <button class="btn" disabled={busy} onClick={()=>review(null)}>取消</button>
          <button class="btn primary" disabled={busy} onClick={()=>run(r,'retryArchive')}>确认重试</button>
        </div>}
      </div>
    })}
    {errors.map(e=><div class="device-row" key={e.account}>
      <div class="device-icon issue"><History/></div>
      <div role="alert" class="device-id"><strong>{label(e)} 已停止</strong><small>{e.error}</small></div>
      <button class="link" disabled={busy} onClick={()=>run(e,'dismiss')}>知道了</button>
    </div>)}
  </div>
}
