import {useEffect,useLayoutEffect,useMemo,useRef,useState} from 'preact/hooks'
import {call} from './api.js'
import {ArrowRight,Copy,History,Languages,Message,Messages,Monitor,Radio,Robot,User,X} from './icons.js'
import {Modal} from './modules.jsx'
import {AiAutomation} from './ai-automation.jsx'
import {Authorize} from './assistant.jsx'
import {ActiveConnections, DeviceImport} from './device.jsx'
import {hideWeb, useWebChannel, useWebUpdates} from './web-channel.js'
import {AccountForm} from './maintenance.jsx'
import {portraitKey,RowPortrait} from './chat-portrait.jsx'
import {InlineTranslation} from './inline-translation.jsx'
import {useReplyQueue} from './web-replies.jsx'
import {cards,eligible,captureStatus,validOwner} from './web-sessions.js'
import {AccountList,AccountOptions,AddAccount,binding,title} from './web-accounts.jsx'

const instance=r=>({...binding(r),view:crypto.randomUUID()})
function VerifyLogin({row,connection,webLogin,close}) {
  const [number,setNumber]=useState('')
  const [error,setError]=useState('')
  function verify(e){
    e.preventDefault()
    if(!validOwner(number))return setError('请输入带 + 和国家区号的完整本人号码。')
    if(number!==connection.phone)return setError('号码不一致，客户资料联动已暂停。请检查网页版登录账号。')
    if(!webLogin.confirm(number))return setError('网页已变化，请重新核对。')
    close()
  }
  return <Modal title={'核对网页版号码 · '+title(row)} close={close}>
    <form class="mt-stack" onSubmit={verify}>
      <p>返回 WhatsApp 打开自己的「个人资料」，工作台会尝试自动核对。也可在这里填写网页显示的本人号码。</p>
      <label class="field">网页版本人号码<input type="tel" autoComplete="off" maxLength={24} value={number}
        placeholder="带 + 和国家区号" onInput={e=>{setNumber(e.currentTarget.value.replace(/[ ()-]/g,''));setError('')}}/></label>
      {error&&<p class="mt-error" role="alert">{error}</p>}
      <div class="form-actions"><button class="btn" type="button" onClick={close}>返回网页版</button>
        <button class="btn primary" disabled={!number}>确认号码</button></div>
    </form>
  </Modal>
}

async function visibleNumber(identity){
  try{
    const {phone}=await call('web.number',identity)
    return validOwner(phone)?phone:''
  }catch{return ''}
}

// A narrow panel covers the native browser. Keep only the snapshot taken
// just before opening it and follow the visible heading again on resize.
function useVisibleNumber(panel,identity,enabled,changed){
  useLayoutEffect(()=>{
    if(!enabled)return
    let done=false,timer,previous
    async function read(){
      if(!document.hidden&&getComputedStyle(panel.current).position!=='absolute'){
        const candidate=await visibleNumber(identity)
        if(done)return
        if(candidate!==previous)changed(previous=candidate)
      }
      timer=setTimeout(read,2200)
    }
    read()
    return ()=>{done=true;clearTimeout(timer)}
  },[identity,enabled])
}

function CustomerCheck({row,identity,ready,revision,close,openChat,go,translate,translation,initialPhone}) {
  const panel=useRef()
  const lastVisible=useRef(initialPhone)
  const [phone,edit]=useState(initialPhone)
  const [query,search]=useState(initialPhone?{phone:initialPhone}:null)
  const [response,show]=useState(null)
  const match=query&&response?.query===query?response.result:null
  const portrait=match&&(match.portraitId>0||match.hasPhoto&&match.threadId)
    ?{...match,account:row.code,phone:query.phone,id:match.customerId,unlinked:match.status==='waiting'}:null
  const [message,warn]=useState('')
  const [manual,setManual]=useState(false)
  function change(value) {
    setManual(true)
    edit(value);search(null);show(null);warn('')
  }
  function follow(){
    const snapshot=getComputedStyle(panel.current).position==='absolute'?lastVisible.current:''
    edit(snapshot);search(snapshot?{phone:snapshot}:null);show(null);warn('');setManual(false)
  }
  useLayoutEffect(()=>{
    if(!query)return
    let cancelled=false
    call('web.peer',{...binding(row),phone:query.phone,details:true}).then(result=>{
      if(!cancelled){show({query,result});warn('')}
    }).catch(e=>{if(!cancelled){show(null);warn(e.message)}})
    return ()=>{cancelled=true}
  },[query,revision])
  useVisibleNumber(panel,identity,ready&&!manual,candidate=>{
    lastVisible.current=candidate
    show(null);edit(candidate);warn('');search(candidate?{phone:candidate}:null)
  })
  function submit(e){
    e.preventDefault()
    const value=phone.replace(/[ ().-]/g,'')
    if(!/^\+[1-9]\d{6,14}$/.test(value))return warn('请输入带 + 和国家区号的完整号码。')
    setManual(true);show(null);warn('');search({phone:value})
  }
  return <aside ref={panel} class="wa-customer">
    <header><strong>{translation?'翻译':'客户资料'}</strong><button class="icon" aria-label="关闭客户核对" onClick={close}><X/></button></header>
    <p>{manual?'正在查看手动输入的号码。':query?'已按聊天标题查询，可手动输入其他号码。':'聊天标题没有完整号码，可手动输入。'}</p>
    <form onSubmit={submit}>
      <label class="field">客户国际号码<input class="control" type="tel" maxLength={32} autoComplete="off" placeholder="+ 国家区号和号码" value={phone} onInput={e=>change(e.currentTarget.value)}/></label>
      {manual&&ready&&<button type="button" class="link" onClick={follow}>跟随当前聊天</button>}
      {(manual||!match)&&<button class="btn primary" disabled={!phone.trim()}>查询客户</button>}
    </form>
    {message&&<p role="status">{message}</p>}
    {match&&<section aria-live="polite">
      <div class="wa-peer">
        {portrait&&<RowPortrait key={portraitKey(portrait)} contact={portrait}/>}
        <small>{title(row)} · <bdi>{query.phone}</bdi></small>
      </div>
      {match.status==='matched'?<>
        <h2>{match.name}</h2>
        {translation&&(match.threadId?<button class="btn primary" onClick={()=>translate(match)}>翻译最近采集的文字</button>:<p>该账号还没有已关联的聊天记录。</p>)}
        <dl>{[match.channel&&['渠道',match.channel],match.groupName&&['来源群',match.groupName],
          ['城市',match.city],['职业',match.job],['投资年限',match.years]].filter(Boolean).map(([k,v])=><div key={k}><dt>{k}</dt><dd>{v||'未填写'}</dd></div>)}</dl>
        <button class="link" onClick={()=>go('customers',{customerId:match.customerId})}>查看客户资料<ArrowRight/></button>
        {!!match.threadId&&<button class="btn" onClick={()=>openChat(match.threadId,true)}>打开已关联会话</button>}
      </>:match.status==='waiting'?<>
        <h2>待关联</h2>
        <p>{match.pending>0?`本账号已有 ${match.pending} 条私聊待关联。`:'可继续在网页版聊天。'}客户中心有同号档案后自动关联，按授权补齐空项。私聊不建档。</p>
      </>:<p>{{self:'这是当前账号的本人号码。',excluded:'此号码已排除，暂停关联和补档。',
        archived:'同号档案已封存。恢复档案后将自动核对私聊。'}[match.reason]||'号码归属待核实。请在客户中心核对完整号码和同号档案。'}</p>}
    </section>}
  </aside>
}

function Capture({row,connection,errors,close,go,notify,refresh,webLogin,status}) {
  const [setup,setSetup]=useState(!connection)
  const [saving,wait]=useState(false)
  const granting=useRef(false)
  async function setAutoResume(enabled){
    wait(true)
    try{
      await call('device.autoResume',{...binding(row),ticket:connection.ticket,confirm:true,enabled})
      window.dispatchEvent(new Event('nexus-devices'))
      notify(enabled?'下次解锁将按当前范围恢复接收':'已关闭自动恢复，本次接收继续')
      close()
    }catch(e){notify(e.message)}finally{wait(false)}
  }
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
  async function quickGrant(){
    if(granting.current)return
    granting.current=true
    try{
      const record=(await call('assistant.settings')).find(same)
      if(!record)throw Error('账号已变化，请重新选择。')
      await call('assistant.authorize',{...record,archive:true})
      await authorized()
    }catch(e){notify(e.message)}finally{granting.current=false}
  }
  if(auth)return <Authorize accounts={[auth]} initial={row.code} close={()=>edit(null)} refresh={authorized} go={go}/>
  if(setup)return <DeviceImport webLogin={webLogin} key={saved?.revision??'initial'} quickGrant={quickGrant} fromChat row={saved?.revision>row.revision?saved:row} close={close} refresh={refresh} notify={notify} editAuthorization={editAuthorization}
    go={(key,target)=>{if(key!=='chat')go(key,target)}}/>
  return <Modal title={'后台采集 · 助理 '+row.code} wide close={close}>
    {connection?.transport==='device'&&connection.background&&(!connection.knownOnly||connection.followCustomers)&&
      <label><input type="checkbox" checked={connection.autoResume} disabled={saving} onChange={e=>setAutoResume(e.currentTarget.checked)}/> 下次解锁自动恢复接收（保持当前范围，不含发送）</label>}
    {connection?<ActiveConnections compact inChat connections={{rows:[connection],errors}} {...{go,notify}} expandScope={status.checked?()=>setSetup(true):undefined}/>:
      <p>当前采集已停止，仍可在网页版继续聊天。</p>}
    <p class="wa-tip">{status.mismatch?'两个号码不一致。采集仍归原绑定账号，请在网页版换回该账号，或为其他号码添加独立账号。':
      status.checked?webLogin.phone?'与网页版本人资料号码一致。':'与手动填写的网页版号码一致。':'尚未核对网页版本人号码。切换网页不会更改采集归属。'}</p>
    <div class="form-actions"><button class="btn primary" onClick={close}>返回网页版</button></div>
  </Modal>
}


function QuickReplies({row,identity,sender,initialPhone,close,notify}){
  const [phone,setPhone]=useState(initialPhone)
  const [filter,search]=useState('')
  const [warning,warn]=useState('')
  const [list,setList]=useState([])
  const [text,edit]=useState('')
  const [busy,wait]=useState(false)
  const panel=useRef()
  useVisibleNumber(panel,identity,!!sender,setPhone)
  async function update(operation='',id=0){
    wait(true)
    try{
      setList(await call('web.phrases',{...binding(row),operation,id,body:text.trim()}))
      if(operation==='add')edit('')
    }catch(e){notify(e.message)}finally{wait(false)}
  }
  useEffect(()=>{update()},[])
  async function copy(body){
    if(busy)return
    const current=panel.current
    const overlay=getComputedStyle(current).position==='absolute'
    wait(true);warn('')
    try{
      if(sender&&!overlay){
        const latest=await visibleNumber(identity)
        if(panel.current!==current||document.hidden)return
        if(latest!==phone){
          setPhone(latest)
          warn('当前聊天已变化，未复制。请核对收件人后再试。')
          return
        }
      }
      await navigator.clipboard.writeText(body)
      if(panel.current!==current)return
      if(overlay)close()
      notify('已复制，请在网页版核对收件人后粘贴')
    }catch{if(panel.current===current)warn('请选中文字手动复制。')}
    finally{if(panel.current===current)wait(false)}
  }
  const matches=list.filter(item=>item.body.toLowerCase().includes(filter.trim().toLowerCase()))
  return <aside ref={panel} class="wa-customer">
    <header><strong>快捷回复</strong><button class="icon" aria-label="关闭快捷回复" onClick={close}><X/></button></header>
    <small>{title(row)}{sender&&<> · <bdi dir="ltr">{sender}</bdi></>}</small>
    <p aria-live="polite">{sender&&phone?<>聊天标题 · <bdi dir="ltr">{phone}</bdi></>:'请在网页版核对收件人。'}</p>
    {warning&&<p role="alert">{warning}</p>}
    <form onSubmit={e=>{e.preventDefault();update('add')}}>
      <label class="field">常用语<textarea rows={3} maxLength={500} value={text} onInput={e=>edit(e.currentTarget.value)}/></label>
      <button class="btn primary" disabled={busy||!text.trim()}>添加常用语</button>
    </form>
    {(list.length>5||filter)&&<input type="search" class="control" aria-label="搜索常用语" placeholder="搜索常用语"
      value={filter} onInput={e=>search(e.currentTarget.value)}/>}
    {!!filter&&!matches.length&&<small>没有匹配的常用语</small>}
    {matches.map(item=><section key={item.id}>
      <p>{item.body}</p><div class="mt-actions">
        <button class="btn" disabled={busy} onClick={()=>copy(item.body)}><Copy/>复制</button>
        <button class="link" disabled={busy} onClick={()=>update('remove',item.id)}>移除</button>
      </div>
    </section>)}
  </aside>
}

export function WebWorkbench({initial,remember,back,go,connections,notify,refresh,revision,openChat,webSessions,options,configure,unreadByAssistant=[]}) {
  useWebUpdates(webSessions)
  const [data,setRows]=useState(null)
  const [chosen,setChosen]=useState(initial)
  const selection=useRef(initial)
  const [registration,registered]=useState('')
  function select(code){
    selection.current=code
    setChosen(code)
    remember(code)
  }
  const [side,setSide]=useState('')
  const opening=useRef(null)
  const [heading,setHeading]=useState(null)
  useEffect(()=>{if(!side)setHeading(null)},[side])
  const [modal,setModal]=useState('')
  const [editing,edit]=useState(null)
  const [item,setItem]=useState(null)
  const [error,warn]=useState('')
  const host=useRef()
  const rows=useMemo(()=>cards(data||[],options),[data,options.webCards])
  const row=rows.find(r=>r.code===chosen)||rows[0]
  const target=rows.find(r=>r.code===editing?.code&&r.generation===editing.generation)
  const entry=webSessions.get(row)
  const identity=entry?.identity
  const placementError=useWebChannel(host,identity)
  const state=placementError?'failed':entry?.state||'idle'
  const failure=placementError||(state==='failed'&&entry.error)
  const receivers=new Map(connections.rows.filter(r=>r.role==='assistant').map(r=>[r.account,r]))
  const failures=new Map(connections.errors.filter(r=>r.role==='assistant').map(r=>[r.account,r]))
  const receiver=r=>receivers.get(r?.code)?.generation===r?.generation?receivers.get(r?.code):null
  const connection=receiver(row)
  const errors=failures.has(row?.code)?[failures.get(row.code)]:[]
  const status=captureStatus(entry,connection,errors[0])
  const issues=new Map(rows.map(r=>[r.code,captureStatus(webSessions.get(r),receiver(r),failures.get(r.code)).issue]))
  const login=entry?.login
  const webLogin={
    phone:entry?.owner,
    current:phone=>!!identity&&webSessions.get(row)?.identity===identity&&entry.login===login&&entry.presence==='signed'&&
      (!entry.owner||entry.check==='ok'&&entry.owner===phone),
    confirm:phone=>webSessions.confirmOwner(row,identity,login,phone)
  }
  const guide=status.signed&&!connection&&!errors.length&&!entry.chatOnly&&status.linked
  const verify=status.signed&&connection&&!entry.owner&&!status.checked&&!status.mismatch&&!!connection.phone
  const loginKey=identity?.view+'/'+login
  useLayoutEffect(()=>{
    if(!status.linked)setSide('')
    if(!status.linked&&['ai','translation','loading'].includes(modal))setModal('')
  },[status.linked,modal])
  useLayoutEffect(()=>{
    if(modal==='verify'||modal==='capture'&&!connection)setModal('')
    setSide('')
  },[loginKey])
  useLayoutEffect(()=>{
    if(modal==='verify'&&!verify||modal==='capture'&&!connection&&(!status.signed||!status.linked))setModal('')
  },[verify,status.signed,status.linked,connection,modal])
  const manage=()=>go('accounts',{role:'assistant',tab:'accounts'})
  const ready=state==='ready'
  const unread=new Map(unreadByAssistant.map(r=>[r.account,r.count]))
  for(const r of rows){
    const page=webSessions.get(r)
    if(page?.unread!=null)unread.set(r.code,page.unread)
  }
  const first=useRef(true)
  useEffect(()=>{
    let live=true
    call('maintenance.accounts').then(async result=>{
      await webSessions.foreground().catch(()=>{})
      if(!live)return
      const current=result.rows.filter(eligible)
      webSessions.reconcile(current)
      const ordered=cards(current,options)
      const next=ordered.find(r=>r.code===selection.current)||ordered.find(r=>webSessions.get(r)?.identity)||ordered[0]
      if(row&&!current.some(r=>r.code===row.code&&r.generation===row.generation)){
        hideWeb();setSide('');setModal('')
      }
      if(next){
        select(next.code)
        if(first.current||!row||row.code!==next.code)webSessions.ensure(next)
      }
      first.current=false
      setRows(current);warn('')
    }).catch(e=>{if(live){hideWeb();setRows([]);warn(e.message)}})
    return ()=>{live=false}
  },[revision,registration])
  function choose(next){
    if(next!==row){hideWeb();setSide('')}
    setModal('');warn('');select(next.code)
    webSessions.open(next)
  }
  function dialog(name){hideWeb();setModal(name)}
  const close=()=>setModal('')
  const replies=useReplyQueue({rows,webSessions,receiver,revision,open:modal==='replies',show:()=>dialog('replies'),close,
    locate:item=>{
      select(item.account)
      if(item.threadId)openChat(item.threadId,true)
      else go('chat',{role:'assistant',account:item.account,waitingReply:item})
    }})
  function created(code){
    close();select(code);registered(code)
    first.current=true
    refresh().catch(e=>notify(e.message))
  }
  function persist(list){
    const saved=Array.isArray(options.webCards)?options.webCards:[]
    // A temporarily disabled assistant keeps its display settings. An explicit
    // deletion, in contrast, must not retain the deleted account's image.
    const hidden=saved.filter(c=>c&&!rows.some(r=>r.code===c.account))
    return configure({webCards:[...list.map(r=>({...binding(r),alias:r.alias,pinned:r.pinned,photo:r.photo})),...hidden]})
  }
  async function move(code,to){
    const moved=rows.find(r=>r.code===code)
    const dest=rows.find(r=>r.code===to)
    if(!moved||!dest||moved===dest)return
    const list=rows.filter(r=>r!==moved)
    list.splice(rows.indexOf(dest),0,{...moved,pinned:dest.pinned})
    await persist(list)
  }
  async function forget(){
    const view=webSessions.get(target)?.identity||instance(target)
    webSessions.close(target);close()
    if(target===row)setSide('')
    try{
      await call('web.forget',{...view,confirm:true})
      notify('已清除 '+title(target)+' 的本机网页登录。请另在手机上检查关联设备。')
    }catch(e){notify(e.message)}
  }
  async function translate(match){
    const source=identity
    dialog('loading')
    try{
      const {messages}=await call('workspace.thread',{threadId:match.threadId})
      if(webSessions.get(row)?.identity!==source||entry?.login!==login)return close()
      const message=messages.findLast(m=>m.text&&!m.filename)
      if(!message)throw Error('最近的聊天记录中没有可翻译的文字。')
      setItem({messageId:message.id,original:message.text,contact:{account:row.code,threadId:match.threadId,id:match.customerId,name:match.name}})
      setModal('translation')
    }catch(e){close();notify(e.message)}
  }
  useLayoutEffect(()=>()=>{opening.current=null},[identity,side,modal])
  async function toggle(name){
    opening.current=null
    if(side===name)return setSide('')
    if(side)return setSide(name)
    let phone=''
    if(ready&&(name!=='quick'||status.checked)&&getComputedStyle(host.current).getPropertyValue('--wa-overlay').trim()==='1'){
      // A hide overtakes queued IPC in WinUI. Read before covering this view,
      // and discard a late reply if the operator switches accounts or tools.
      const token=opening.current={}
      phone=await visibleNumber(identity)
      if(opening.current!==token||webSessions.get(row)?.identity!==identity)return
      opening.current=null
    }
    setHeading(phone?{identity,phone}:null)
    setSide(name)
  }
  const initialPhone=heading&&heading.identity===identity?heading.phone:''
  return <section class="wa-work" aria-label="WhatsApp 网页版">
    {!!rows.length&&<AccountList {...{rows,row,webSessions,choose,unread,manage,move,issues,replies}} add={()=>dialog('add')} edit={r=>{edit(r);dialog('settings')}}/>}
    <div class="wa-main">
      {row&&<header class="wa-bar">
        <strong title={row.code}>{title(row)}</strong>
        {row.phoneTail&&<small>尾号 {row.phoneTail}</small>}
        {verify&&<button class="link wa-verify" onClick={()=>dialog('verify')}>核对号码</button>}
        <button class={'wa-sync btn'+(status.healthy?' connected':guide?' primary':'')} onClick={()=>dialog('capture')}
          disabled={!connection&&(!status.signed||!status.linked)} title={errors[0]?.error||(!connection&&!status.signed?'请先登录网页版':'')}
          aria-label={connection?'采集状态':'开启采集'}>
          <Radio/>{status.label}
        </button>
      </header>}
      {guide&&<div class="wa-guide" role="status">
        <span>已登录。开启采集后自动保存私聊，未匹配号码不建档。打开本人资料可自动填入号码。</span>
        <button class="link" onClick={()=>webSessions.chatOnly(row)}>仅聊天</button>
      </div>}
      {entry?.check==='failed'&&<div class="wa-guide warning" role="alert">暂时无法核对账号。<button class="link" onClick={()=>webSessions.checkOwner(entry)}>重试核对</button></div>}
      {status.mismatch&&<div class="wa-guide warning" role="alert">网页版与后台号码不一致，已暂停客户资料联动。{connection&&'原账号仍独立采集。'}请在网页版换回原账号或添加新账号。</div>}
      {verify&&<div class="wa-guide" role="status">打开 WhatsApp 本人资料可自动核对号码，核对后可使用客户资料等工具。</div>}
      <div class="wa-body">
        <div ref={host} class="wa-viewport" data-state={state}>
          {!ready&&<div class="wa-start">
            <div class="wa-emblem"><Monitor/><Messages/></div>
            <h2>{!data?'正在读取账号…':!row?'登录 WhatsApp':failure?'网页连接中断':state==='waiting'?'网络恢复后将自动重连':state==='reconnecting'?'正在重新连接…':state==='loading'?'正在打开 WhatsApp…':state==='slow'?'网页加载时间较长':'网页已关闭'}</h2>
            {error&&<p role="alert">{error}</p>}
            {data&&!row&&<>
              <button class="btn primary" onClick={()=>dialog('add')}><Monitor/>添加账号</button>
              <button class="link" onClick={manage}>账号管理</button>
              <button class="link" onClick={()=>back()}>聊天记录</button>
            </>}
            {row&&state!=='loading'&&state!=='reconnecting'&&<>
              {failure&&<p role="alert">{failure}</p>}
              <button class="btn primary" onClick={()=>webSessions.open(row,true)}>{entry?'重新打开':'打开网页版'}<ArrowRight/></button>
            </>}
          </div>}
        </div>
        {side&&row&&status.linked&&(side==='quick'?<QuickReplies key={row.code+':'+loginKey} {...{row,notify,identity,initialPhone}}
          sender={ready&&status.checked?connection.phone:''} close={()=>setSide('')}/>:
          <CustomerCheck key={row.code+':'+(identity?.view||'')} {...{row,identity,ready,revision,openChat,go,translate}} initialPhone={initialPhone} translation={side==='translate'} close={()=>setSide('')}/>)}
        {row&&<div class="wa-tools" role="navigation" aria-label="网页工具">
          <button disabled={!status.linked} aria-pressed={side==='customer'} onClick={()=>toggle('customer')}><User/>客户资料</button>
          <button disabled={!status.linked} aria-pressed={side==='quick'} onClick={()=>toggle('quick')}><Message/>快捷回复</button>
          <button disabled={!status.linked} onClick={()=>dialog('ai')}><Robot/>AI 助手</button>
          <button disabled={!status.linked} aria-pressed={side==='translate'} onClick={()=>toggle('translate')}><Languages/>翻译</button>
          <button disabled={status.mismatch||status.signed&&!status.linked} onClick={()=>back(row.code)}><History/>聊天记录</button>
        </div>}
      </div>
    </div>
    {replies.panel}
    {modal==='ai'&&row&&status.linked&&<Modal wide title={'AI 自动化 · 助理 '+row.code} close={close}>
      <AiAutomation fixed initial={row.code} {...{go,openChat,refresh,revision}}/>
    </Modal>}
    {modal==='loading'&&<Modal title="正在读取会话" close={close}/>}
    {modal==='translation'&&item&&status.linked&&<InlineTranslation {...{item,close,go,notify}} saved={()=>refresh().catch(e=>notify(e.message))}/>}
    {modal==='verify'&&verify&&<VerifyLogin key={loginKey} {...{row,connection,webLogin,close}}/>}
    {modal==='capture'&&row&&(connection||status.signed)&&<Capture key={loginKey} {...{row,connection,errors,close,notify,go,refresh,webLogin,status}}/>}
    {modal==='add'&&<AddAccount {...{close,created}}/>}
    {modal==='settings'&&target&&<AccountOptions row={target} {...{rows,close,move}} session={webSessions.get(target)}
      save={async patch=>{if(await persist(rows.map(r=>r===target?{...r,...patch}:r)))close()}}
      reload={()=>{close();webSessions.open(target,true)}} stop={()=>{webSessions.close(target);if(target===row)setSide('');close()}}
      remove={()=>setModal('delete')} forget={()=>setModal('forget')}/>}
    {modal==='delete'&&target&&<AccountForm operation="delete" row={target} {...{close,notify}}
      pairingLeft={()=>notify('请在手机上解除设备关联。')} refresh={async()=>{
        webSessions.close(target);await persist(rows.filter(r=>r!==target));await refresh()
      }}/>}
    {modal==='forget'&&target&&<Modal title="清除网页登录" close={close}>
      <p>将清除 {title(target)} 在本机的网页登录和缓存。下次需要重新扫码，未发送的网页草稿可能丢失。</p>
      <div class="form-actions"><button class="btn" onClick={close}>取消</button><button class="btn primary" onClick={forget}>确认清除</button></div>
    </Modal>}
  </section>
}

export function WebSwitch({open,webSessions}) {
  useWebUpdates(webSessions,true)
  const count=webSessions.count
  return <div class="wa-switch">
    <strong><Messages/>会话记录</strong>
    <button onClick={open}><Monitor/>WhatsApp 网页版</button>
    {count>0&&<small>后台已打开 {count} 个网页</small>}
  </div>
}
