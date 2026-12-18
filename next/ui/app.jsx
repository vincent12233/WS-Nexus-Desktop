import { Component, render } from 'preact'
import { useEffect, useLayoutEffect, useRef, useState } from 'preact/hooks'
import {
  OverviewIcon, Users, Messages, Contacts, Review, Phone, Search,
  PanelLeft, Sun, Moon, Bell, X, ChevronDown, ChevronRight, Settings, Radio,
  ArrowUpRight, Ellipsis, History, Lock, Notebook, CalendarCheck, ChartBars,
  Vault, Robot, Shield, Layout, Files, Undo, Languages, Keyboard, RotateCcw
} from './icons.js'
import { avatarUrl, localPhoto, moduleTone } from './data.js'
import { call, lockSession, trial, requestsInFlight } from './api.js'
import { Entry, Brand } from './entry.jsx'
import { CustomerForm } from './directory.jsx'
import { Overview, Recent } from './overview.jsx'
import { Chat } from './chat.jsx'
import { useWebSessions } from './web-channel.js'
import { archiveNotice } from './device.jsx'
import { Registry } from './registry.jsx'
import { Kbd, Badge } from './ui.jsx'
import { Modal, moveFocus } from './modules.jsx'
import { Customers, Governance } from './customers.jsx'
import { Assistant, Enrich } from './assistant.jsx'
import { Automation } from './automation.jsx'
import { Groups } from './groups.jsx'
import { Maintenance, Accounts, ResetWorkspace } from './maintenance.jsx'
import { Business, Tasks } from './business.jsx'
import { Analytics } from './analytics.jsx'
import { Launcher, Preferences, Alerts, ReviewQueue, GroupNotices, Dock, Help, defaultLayout } from './desk.jsx'
import './style.css'
import './shell.css'
import './modules.css'
import './desk.css'

const pages = {
  home:[OverviewIcon,'运行总览',Overview,'今日待办 近期跟进 今日工作台 工作摘要'],
  chat:[Messages,'消息工作台',Chat,'助理私聊 群聊 普通 WS WhatsApp 私聊记录 会话总览 客服 VIP 三方 在线群目录'],
  phone:[Phone,'手机号登记',Registry,'独立号码台账 批量导入 设备'],
  groups:[Users,'群组监控',Groups,'群目录 成员动态 专用 WS 成员名册 进退群 阅读统计 发言 身份核对 群发 开关群'],
  customers:[Contacts,'客户中心',Customers,'客户档案 运营名单 客户运营 主档 VIP 热聊 名单 快速录入 旧项目迁移 知客'],
  tasks:[CalendarCheck,'跟进中心',Tasks,'跟进任务 阶段看板 到期队列 回访记录'],
  business:[Notebook,'业务管理',Business,'业务流水 入金 台账 跟票 报名 开户 业务自述'],
  analytics:[ChartBars,'数据分析',Analytics,'业务走势 转化分析 统计 首次来源 运营日报 进度 群组入金'],
  notices:[Bell,'群组提醒',GroupNotices,'提醒 未确认 监控'],
  review:[Review,'资料核对',ReviewQueue,'待核对 审核历史 人工核对 证据'],
  enrich:[Files,'智能补档',Enrich,'补档建议 待关联 建议审核 身份待关联 采集 导入私聊'],
  assistant:[Languages,'助手与翻译',Assistant,'AI问答 会话翻译 AI GPT 语言 草稿'],
  automation:[Robot,'自动化中心',Automation,'接收诊断 自动规则 AI 自动化 来信助手 多语言补档 接收核对 连续序号 缺号 接收批次 模板 后台任务'],
  governance:[Shield,'数据治理',Governance,'异常处理 重复合并 客户导入 封存 待复核 批次'],
  maintenance:[Vault,'数据中心',Maintenance,'加密备份 恢复 数据维护 换机 日志 清理 健康检查'],
  accounts:[Radio,'账号管理',Accounts,'账号授权 排除范围 系统设置 账号与授权 全局排除 接收']
}
const primary=['home','chat','phone']
const panels = {
  more:[Ellipsis,'更多模块',Launcher], settings:[Settings,'工作区设置',Preferences],
  history:[History,'最近动态',Recent], search:[Search,'搜索',Launcher],
  alerts:[Bell,'提醒中心',Alerts], help:[Keyboard,'快捷键',Help],
  edit:[Contacts,'编辑客户',CustomerForm], account:[Radio,'同步记录',Account]
}
const routes={...pages,...panels}
const sections=[['工作区','home','chat','groups'],['客户运营','customers','review','history'],['工具','phone','more']]
const short={home:'总览',chat:'消息',groups:'群组',customers:'客户',review:'核对',history:'动态',phone:'号码',more:'更多'}

class ModuleBoundary extends Component {
  // Deliver deactivation once, then keep hidden forms mounted without redrawing them on every navigation.
  shouldComponentUpdate(next,state) {
    return this.props.active||next.active||this.props.revision!==next.revision||state.failed!==this.state.failed
  }
  componentDidCatch() { this.setState({failed:true}) }
  render({children},state) {
    return state.failed ? <div class="empty">页面载入失败。<button class="btn" onClick={()=>this.setState({failed:false})}>重新打开</button></div> : children
  }
}

function Account({accounts, account, contacts, openChat, go, connections}) {
  const connection=connections.rows.find(r=>(r.account?'助理 '+r.account:'监控号')===account)
  const notice=connection&&archiveNotice(connection)
  const state = accounts.find(a=>a.name===account)
  const thread = contacts.find(c=>'助理 '+c.account===account)
  if (!state) return <p>未找到对应的账号。</p>
  return <>
    <h3>{account} · {connection?(connection.phase==='reconnecting'?'正在重连':connection.archiveWaiting?'正在核对归档':'后台接收中'):state.online?'示例在线':'未连接'}</h3>
    {notice&&<p>{notice}</p>}
    {!connection?.archiveWaiting&&<p>{connection?(connection.send?'可逐条确认发送。':'本次仅接收。'):state.online?'演示连接，未登录真实账号。':'请在账号管理开启在线连接。'}</p>}
    {state.gapMinutes>0 && <div class="issue">
      <strong>{state.gapStart} – {state.gapEnd}　有 {state.gapMinutes} 分钟记录待补回</strong>
      <p>中断期间的消息尚未取回，无法判断是否有新消息。</p>
    </div>}
    <button class="row" onClick={()=>go('accounts')}>账号管理<ChevronRight/></button>
    <button class="row" onClick={()=>go('automation',{tab:'sync',account:account==='监控号'?'':account.slice(3)})}>核对本机接收记录<ChevronRight/></button>
    {thread && <button class="btn primary" onClick={()=>openChat(thread.threadId)}>查看{account} 的会话<ArrowUpRight/></button>}
  </>
}

async function snapshot(selected) {
  const [data,alerts] = await Promise.all([call('workspace.snapshot',{limit:60}),call('desk.alerts')])
  const people = data.contacts
  let queue = people.filter(c=>c.reviewId && !c.result)
  if (queue.length < Math.min(3,data.pendingCount)) {
    queue = (await call('workspace.snapshot',{pending:true,limit:3,contactsOnly:true})).contacts
  }
  if (selected && !people.some(c=>c.threadId===selected)) {
    people.push(...(await call('workspace.snapshot',{threadId:selected,contactsOnly:true})).contacts)
  }
  const withPhoto = c=>({...c,avatar:avatarUrl(c.avatar)})
  return {...data,alerts,contacts:people.map(withPhoto),queue:queue.map(withPhoto)}
}

function canSynchronize(){
  return !document.hidden && !requestsInFlight() &&
    !document.activeElement?.matches('input:not([data-screen=chat] input[type=search],.chat-suggest input), textarea:not([data-chat-draft]), select, [contenteditable=true]') &&
    !document.querySelector('dialog[open], .screen:not([hidden]) :is([aria-busy=true],[data-hold-refresh],.chat-write)')
}

function Workbench({initial, preferences, dataVersion, demo, empty, lock, appearance, setAppearance}) {
  const webEnabled=window.nexusWhatsAppWeb&&!demo&&!trial
  const webSessions=useWebSessions(webEnabled,preferences.options)
  const defaults=webEnabled?{...defaultLayout,start:'chat'}:defaultLayout
  const [data,setData]=useState(initial)
  const [modelAccount,setModelAccount]=useState(null)
  const [connections,setConnections]=useState({rows:[],errors:[]})
  const [revision,bump]=useState(0)
  const [peerRevision,peerChanged]=useState(0)
  const [options,setOptions]=useState({...defaults,...preferences.options})
  const initialPage=Object.hasOwn(pages,options.start)?options.start:defaults.start
  const [page,setPage]=useState(initialPage)
  const [focused,focusCustomer]=useState(0)
  const [chatCustomer,onChatCustomer]=useState(0)
  const [targets,setTargets]=useState({home:{},[initialPage]:{}})
  const [tabs,setTabs]=useState(()=>[...new Set([...primary,...(options.pins||[]).filter(k=>Object.hasOwn(pages,k)),initialPage])])
  const [stack,setStack]=useState([])
  const [panel,setPanel]=useState('')
  const [layoutTask,setLayoutTask]=useState('')
  const [account,setAccount]=useState('')
  const [drawer,setDrawer]=useState(false)
  const [wide,setWide]=useState(window.innerWidth>920)
  const [person,setPerson]=useState(initial.contacts[0]?.threadId || null)
  const [editing,setEditing]=useState(null)
  const [notice,notify]=useState('')
  const [changed,setChanged]=useState(false)
  const selected=useRef(person)
  const sequence=useRef(0)
  const optionsRef=useRef(preferences)
  const saving=useRef(Promise.resolve())
  const tabsEl=useRef()
  const menuButton=useRef()
  const returnToMenu=useRef(false)
  const actions=useRef({})
  const pollNow=useRef()
  const {dark,berry}=appearance
  const {pendingCount,unreadCount,alerts,factCount}=data
  const change=patch=>{
    const next={...appearance,...patch}
    call('appearance.save',next).then(()=>setAppearance(next)).catch(e=>notify(e.message))
  }
  function configure(patch) {
    saving.current=saving.current.then(async()=>{
      const {revision,options}=optionsRef.current
      const next={...defaults,...options,...patch}
      const result=await call('desk.save',{options:next,revision})
      optionsRef.current={options:next,revision:result.revision}
      setOptions(next)
      if(patch.pins) setTabs(old=>[...new Set([...old,...patch.pins.filter(k=>Object.hasOwn(pages,k))])])
      return true
    }).catch(e=>{notify(e.message);return false})
    return saving.current
  }
  async function refresh(accept) {
    const index=++sequence.current
    const current=await snapshot(selected.current)
    if(sequence.current!==index || (typeof accept==='function'&&!accept())) return false
    if(!current.contacts.some(c=>c.threadId===selected.current)){
      selected.current=current.contacts[0]?.threadId || null
      setPerson(selected.current)
    }
    setData(current);bump(i=>i+1)
    return true
  }
  const go=(key,target,back=false)=>{
    setDrawer(false)
    if(key in panels){
      if(key==='account') setAccount(target)
      if(key==='settings') setLayoutTask(target?.layoutTask||'')
      setPanel(key)
      return
    }
    if(!(key in pages)) return
    setPanel('')
    if(key!==page&&!back) setStack(list=>[...list.slice(-39),page])
    if(!tabs.includes(key)) setTabs(t=>t.includes(key)?t:[...t,key])
    if(key==='chat'&&!target&&!back&&window.nexusWhatsAppWeb)target={}
    if(target||!targets[key]) setTargets(all=>({...all,[key]:target||{}}))
    if(target?.customerId) focusCustomer(target.customerId)
    setPage(key)
  }
  function returnToSource(){
    if(!stack.length) return
    setStack(stack.slice(0,-1))
    go(stack.at(-1),undefined,true)
  }
  function closeTab(key){
    const next=page===key?stack.at(-1)||'home':page
    if(page===key)go(next,undefined,true)
    if(tabsEl.current.contains(document.activeElement))
      tabsEl.current.querySelector('[data-tab="'+next+'"]')?.focus()
    setStack(list=>(page===key?list.slice(0,-1):list).filter(k=>k!==key))
    setTabs(list=>list.filter(k=>k!==key))
    setTargets(({[key]:removed,...others})=>others)
    if(options.pins.includes(key)) configure({pins:options.pins.filter(k=>k!==key)})
  }
  const openChat=(id,reload=false)=>{
    selected.current=id;setPerson(id)
    if(reload||!data.contacts.some(c=>c.threadId===id)) refresh().catch(e=>notify(e.message))
    go('chat',{threadId:id})
  }
  async function startChat(customerId,account='A'){
    const {threadId}=await call('workspace.start',{customerId,account:account||'A'})
    openChat(threadId,true)
  }
  const edit=contact=>{setEditing(contact);go('edit')}
  const fail=e=>notify(e.message)
  actions.current={go,refresh,edit,lock,returnToSource,options,openChat,page,tabs}
  useLayoutEffect(()=>{
    if(!drawer){
      if(!panel&&returnToMenu.current){
        returnToMenu.current=false
        const active=document.activeElement
        if(active===document.body||active.closest('.sidebar'))menuButton.current?.focus()
      }
      return
    }
    returnToMenu.current=true
    const nav=document.querySelector('.sidebar nav')
    const selected=nav.querySelector('[aria-current]')||nav.querySelector('button')
    selected?.focus()
    const dismiss=e=>{
      if(e.key!=='Escape'||document.querySelector('dialog[open]'))return
      e.preventDefault()
      e.stopPropagation()
      setDrawer(false)
    }
    window.addEventListener('keydown',dismiss,true)
    return ()=>window.removeEventListener('keydown',dismiss,true)
  },[drawer,panel])
  const edges=()=>{
    const strip=tabsEl.current
    const {scrollLeft,scrollWidth,clientWidth}=strip
    strip.classList.toggle('cut-left',scrollLeft>1)
    strip.classList.toggle('cut-right',scrollWidth-clientWidth-scrollLeft>1)
  }
  const reveal=()=>{
    const strip=tabsEl.current
    if(strip.scrollWidth>strip.clientWidth)
      strip.querySelector('[aria-current]')?.parentElement.scrollIntoView({block:'nearest',inline:'nearest'})
    edges()
  }
  useLayoutEffect(reveal,[page,tabs])
  useLayoutEffect(()=>{
    const strip=tabsEl.current
    const wheel=e=>{
      if(e.ctrlKey||e.shiftKey||e.deltaX||strip.scrollWidth<=strip.clientWidth)return
      e.preventDefault()
      strip.scrollLeft+=e.deltaY*(e.deltaMode?32:1)
    }
    strip.addEventListener('wheel',wheel,{passive:false})
    strip.addEventListener('scroll',edges)
    const observer=new ResizeObserver(reveal)
    observer.observe(strip)
    return ()=>{observer.disconnect();strip.removeEventListener('wheel',wheel);strip.removeEventListener('scroll',edges)}
  },[])
  useEffect(()=>{
    if(!notice) return
    const timer=setTimeout(()=>notify(''),5000)
    return ()=>clearTimeout(timer)
  },[notice])
  useLayoutEffect(()=>{
    const keydown=e=>{
      const {go,lock,returnToSource,page,tabs}=actions.current
      if((e.ctrlKey||e.metaKey)&&!e.isComposing&&e.key.toLowerCase()==='l'){
        e.preventDefault();lock();return
      }
      if(document.querySelector('dialog[open]')) return
      if(e.altKey&&e.key==='ArrowLeft'){e.preventDefault(); returnToSource();return}
      if(e.key==='F1'){e.preventDefault();go('help');return}
      if(!(e.ctrlKey||e.metaKey)||e.isComposing) return
      if(e.ctrlKey&&!e.altKey&&!e.metaKey&&['Tab','PageUp','PageDown'].includes(e.key)&&!document.querySelector('.drawer-on')){
        e.preventDefault()
        const step=e.key==='PageUp'||e.key==='Tab'&&e.shiftKey?-1:1
        go(tabs[(tabs.indexOf(page)+step+tabs.length)%tabs.length])
        return
      }
      const shortcut={k:()=>go('search'),n:()=>go('customers',{tab:'新建客户'}),b:()=>go('maintenance',{tab:'backups'}),
        o:()=>go('customers',{tab:'文件'}),i:()=>go('customers',{tab:'快速录入'})}[e.key.toLowerCase()]
      if(shortcut){ e.preventDefault();shortcut() }
    }
    window.addEventListener('keydown',keydown)
    return ()=>window.removeEventListener('keydown',keydown)
  },[])
  useEffect(()=>{
    const watch=setInterval(()=>pollNow.current(),page==='chat'?1000:5000)
    return ()=>clearInterval(watch)
  },[page])
  useEffect(()=>{
    let version=dataVersion,live=true,idle=Date.now(),working=false
    let background=false,checking=false,interaction=0
    let watchDevices=!demo&&!trial,deviceVersion='0/0',sweepRevision=0
    const devicesChanged=()=>{watchDevices=true;poll(true)}
    const touch=event=>{
      idle=Date.now()
      // Activity in the isolated browser resets idle time but never edits the local snapshot.
      if(event?.type==='nexus-web-activity'||(event?.type==='input'||event?.type==='keydown')&&event.target.matches?.('textarea[data-chat-draft]'))return
      interaction++
    }
    const resize=()=>{setWide(window.innerWidth>920);setDrawer(false)}
    window.addEventListener('resize',resize)
    const tick=async()=>{
      if(working||!live) return
      working=true
      try {
        const auto=await call('automation.tick').catch(e=>{if(live)fail(e);return {}})
        if(!live)return
        const backup=await call('maintenance.tick')
        if(!live)return
        if(auto.created||auto.received||auto.failed||backup.created) background=true
      } catch(e) {if(live)fail(e)} finally {working=false;if(live&&background)poll()}
    }
    const poll=async(initial=false)=>{
      const {options,lock}=actions.current
      const minutes=trial?30:demo?0:options.idle
      if(minutes&&Date.now()-idle>=minutes*60000){
        touch();await lock()
        return
      }
      if(!live||checking||initial!==true&&(document.hidden||working||(demo&&!background)))return
      checking=true
      try {
        // data_version only changes for commits from a different connection.
        const state=demo&&initial!==true?{version,sweepRevision}:await call('desk.version')
        const current=state.version
        if(live)setModelAccount(state.modelAccount||null)
        if(state.sweepRevision!==sweepRevision){
          sweepRevision=state.sweepRevision
          background=true
        }
        if(live&&watchDevices){
          watchDevices=false
          try {
            const peers=await call('device.list')
            if(!live)return
            const groups=await call('groupSync.list')
            if(!live)return
            const next=peers.revision+'/'+groups.revision
            if(next!==deviceVersion)background=true
            deviceVersion=next
            const rows=[...peers.rows,...groups.rows]
            setConnections({rows,errors:[...peers.errors,...groups.errors]})
            if(rows.length)watchDevices=true
          } catch(e){watchDevices=true;throw e}
        }
        if(!live||(!background&&version===current))return
        if(!canSynchronize()){setChanged(true);return}
        const start=interaction
        const ready=()=>live&&start===interaction&&canSynchronize()
        const other=version!==current
        const settings=other?await call('desk.options'):null
        const theme=other?await call('appearance.load'):null
        if(!ready()||!await actions.current.refresh(ready)){if(live)setChanged(true);return}
        if(other){
          if(settings.revision!==optionsRef.current.revision){
            const next={...defaults,...settings.options}
            optionsRef.current=settings
            setOptions(next)
            setTabs(old=>[...new Set([...old,...next.pins.filter(k=>Object.hasOwn(pages,k))])])
          }
          if(theme.dark!=null)setAppearance(theme)
          peerChanged(i=>i+1)
        }
        version=current
        background=false
        setChanged(false)
      }catch(e){if(live)fail(e)}
      finally {checking=false}
    }
    pollNow.current=poll
    const schedule=setInterval(tick,60000)
    const activate=({detail})=>{
      if(detail.dueDay) actions.current.go('tasks',{tab:'已到期'})
      else if(detail.customerId) actions.current.go('customers',{customerId:detail.customerId})
      else if(detail.threadId) actions.current.openChat(detail.threadId,true)
      else if(detail.eventId) actions.current.go('groups',{...detail,tab:'events'})
    }
    const reloadAvatar=({detail})=>call('desk.avatar',{id:detail.id,reload:true}).catch(fail)
    window.addEventListener('nexus-avatar-reload',reloadAvatar)
    window.addEventListener('nexus-activate',activate)
    window.addEventListener('nexus-devices',devicesChanged)
    window.addEventListener('nexus-group-sync',devicesChanged)
    window.addEventListener('focus',poll)
    document.addEventListener('visibilitychange',poll)
    // Windows and macOS use the first desk.version call as the mounted signal.
    poll(true).then(()=>{if(live)tick()})
    const inputEvents=['keydown','pointerdown','wheel','input','nexus-web-activity']
    for(const event of inputEvents) window.addEventListener(event,touch)
    return ()=>{
      live=false;clearInterval(schedule)
      window.removeEventListener('resize',resize)
      window.removeEventListener('nexus-avatar-reload',reloadAvatar)
      window.removeEventListener('nexus-activate',activate)
      window.removeEventListener('nexus-devices',devicesChanged)
      window.removeEventListener('nexus-group-sync',devicesChanged)
      window.removeEventListener('focus',poll)
      document.removeEventListener('visibilitychange',poll)
      for(const event of inputEvents) window.removeEventListener(event,touch)
    }
  },[])
  useEffect(()=>{
    const now=new Date()
    const midnight=new Date(now.getFullYear(),now.getMonth(),now.getDate()+1)
    const due=options.deferDue>now?options.deferDue:Infinity
    const timer=setTimeout(()=>actions.current.refresh().catch(fail),Math.min(+midnight,due)-now+200)
    return ()=>clearTimeout(timer)
  },[options.deferDue,data.trend.at(-1).day,alerts.dueDay])
  const item=key=>{
    const [Icon,label]=routes[key]
    const count=key==='chat'?unreadCount:key==='review'?pendingCount+factCount:0
    const status=count>0?(key==='chat'?count+' 个未读会话':count+' 项待核对'):undefined
    return <button class="nav-item" key={key} data-page={key} data-tone={moduleTone(key)} aria-current={key===page?'page':null}
      title={status?label+' · '+status:label} aria-label={label} aria-description={status} onClick={()=>go(key)}>
      <Icon/><span class="full-label">{label}</span><span class="compact-label">{short[key]||label.slice(0,2)}</span>
      {count>0&&<Badge variant="secondary">{count>99?'99+':count}</Badge>}</button>
  }
  const close=()=>setPanel('')
  function toggleDock(){
    configure({dock:options.dock?null:{float:false,width:328}})
  }
  const context={...data,connections,returnToSource,sourcePage:stack.at(-1),focusCustomer,focused,chatCustomer,onChatCustomer,demo,empty,go,openChat,startChat,edit,refresh,notify,account,routes,revision,peerRevision,person,lock,close,
    options,configure,pages,tabs,page,change,appearance,panel,contact:editing}
  const label=trial?'临时试用':demo?'演示数据':'本机加密'
  const themeLabel=dark?'切换至浅色':'切换至深色'
  const paletteLabel=berry?'换成靛蓝与珊瑚橙':'换成桑葚红与杏黄'
  const Panel=panels[panel]?.[2]
  const avatar=options.avatar||(demo?localPhoto:'')
  const toggleTheme=()=>change({dark:!dark})
  const toggleNav=()=>window.innerWidth<=920?setDrawer(!drawer):configure({layout:options.layout==='compact'?'left':'compact'})
  return <div class={'shell layout-'+options.layout+' tone-'+options.tone+(dark?' dark':'')+(berry?' berry':'')+
    (drawer?' drawer-on':'')+(drawer||wide&&options.layout==='left'?' nav-toggle':'')}>
    {drawer&&<button class="scrim" tabIndex={-1} aria-label="收起菜单" onClick={()=>setDrawer(false)}/>}
    <aside class="sidebar">
      <Brand/>
      <nav aria-label="主导航" onKeyDown={e=>moveFocus(e,'.nav-item',true)}>
        {sections.map(([group,...keys],i)=><><h4>{group}</h4>{keys.map(item)}
          {i===1 && options.pins.filter(k=>!short[k]&&k in pages).map(item)}</>)}
      </nav>
      <div class="nav-bottom">
        <button class="profile" onClick={()=>go('settings')} aria-label="工作区设置" title={options.admin+' · '+label}>
          {avatar?<img src={avatar} alt="" class="avatar"/>:<Lock/>}
          <span>{options.admin}<small>{label}</small></span><Settings/>
        </button>
      </div>
    </aside>
    <main inert={drawer}>
      <header class="bar">
        <button ref={menuButton} class="icon" aria-expanded={drawer||wide&&options.layout==='left'} aria-label="切换侧栏" title="切换侧栏" onClick={toggleNav}><PanelLeft/></button>
        <div class="workspace-name" title={options.name}>{options.name}</div>
        {stack.length>0 && <button class="icon desk-back" aria-label="返回来源" title={'返回'+routes[stack.at(-1)][1]+' · Alt + ←'} onClick={returnToSource}><Undo/></button>}
        <div class="tabs" ref={tabsEl} role="group" aria-label="已打开的页面" onKeyDown={e=>moveFocus(e,'[data-tab]')}>{tabs.map(key=>{
          const [Icon,title]=pages[key]
          return <div key={key} class="desk-tab" draggable={!primary.includes(key)}
            onDragStart={e=>e.dataTransfer.setData('application/nexus-tab',key)}
            onDragOver={e=>e.preventDefault()} onDrop={e=>{
              const from=e.dataTransfer.getData('application/nexus-tab')
              if(!tabs.includes(from)||primary.includes(key)) return
              const next=tabs.filter(k=>k!==from)
              next.splice(tabs.indexOf(key),0,from)
              setTabs(next)
            }}>
            <button aria-current={key===page?'page':null} data-tab={key} onClick={()=>go(key)} title={title}><Icon/><span>{title}</span></button>
            {!primary.includes(key)&&<button class="icon close-tab" title={'关闭'+title} aria-label={'关闭'+title} onClick={()=>closeTab(key)}><X/></button>}
          </div>
        })}</div>
        <label class="tab-switch" title="切换已打开的页面"><ChevronDown/>
          <select value={page} aria-label="切换已打开的页面" onChange={e=>go(e.currentTarget.value)}>
            {tabs.map(key=><option key={key} value={key}>{pages[key][1]}</option>)}
          </select>
        </label>
        {page!=='home'&&page!=='phone'&&<button class="icon dock-button" aria-pressed={!!options.dock} title="客户资料分屏" aria-label="客户资料分屏" onClick={toggleDock}><Layout/></button>}
        {modelAccount&&<button class="device-indicator" title="AI 任务运行中 · 查看或暂停" aria-label="查看运行中的 AI 任务"
          onClick={()=>go('automation',{tab:'ai',account:modelAccount})}><Robot/>AI</button>}
        {(connections.rows.length>0||connections.errors.length>0)&&
          <button class={'device-indicator'+(connections.errors.length?' attention':'')} title="查看在线连接" aria-label="查看在线连接"
            onClick={()=>go('accounts')}><Radio/>{connections.errors.length?'需核对':connections.rows.length}</button>}
        {changed&&<button class="data-refresh" title="有新数据，编辑结束后自动更新" aria-label="有新数据，编辑结束后自动更新"
          onClick={()=>canSynchronize()?pollNow.current():notify('请先完成编辑或取消勾选，系统将自动更新。')}>
          <RotateCcw/><span>有新数据</span>
        </button>}
        <button class="demo-label" onClick={()=>go('settings')}>{label}</button>
        <button class="quick" aria-label="搜索" title="搜索客户或功能" aria-keyshortcuts="Control+K Meta+K" onClick={()=>go('search')}><Search/><span>搜索客户或功能</span><Kbd>{/Mac/.test(navigator.platform)?'⌘':'Ctrl'} K</Kbd></button>
        <button class="icon palette" onClick={()=>change({berry:!berry})} aria-label={paletteLabel} title={paletteLabel}>
          <svg viewBox="0 0 28 24" aria-hidden="true">
            <circle cx="9" cy="13" r="7" fill="var(--signal)"/>
            <circle cx="18" cy="11" r="7" fill="var(--warm)" stroke="var(--paper)" stroke-width="1.5"/>
          </svg>
        </button>
        <button class="icon" onClick={toggleTheme} aria-label={themeLabel} title={themeLabel}>{dark?<Sun/>:<Moon/>}</button>
        <button class={'icon '+(pendingCount+factCount+alerts.due+alerts.notices+alerts.failed?'badge':'')}
          onClick={()=>go('alerts')} aria-label="提醒中心" title="提醒中心"><Bell/></button>
      </header>
      <div class="stage">
        {Object.entries(targets).map(([key,target])=>{
          const Screen=pages[key][2],active=page===key
          return <div key={key} class="screen" data-screen={key} hidden={!active}>
            <ModuleBoundary active={active} revision={revision}><Screen {...context} active={active} target={target} webSessions={key==='chat'?webSessions:undefined}/></ModuleBoundary>
          </div>
        })}
      </div>
    </main>
    {options.dock&&<Dock {...context} inert={drawer} target={targets[page]}/>}
    {notice&&!panel&&<button inert={drawer} class="notice" role="alert" onClick={()=>notify('')}>{notice}<X/></button>}
    {Panel&&<Modal key={panel} wide={['more','search','settings'].includes(panel)}
      title={panels[panel][1]} close={close}>
      {notice&&<p role="alert" class="attention">{notice}</p>}
      <Panel {...context} layoutTask={layoutTask}/>
    </Modal>}
  </div>
}

function App() {
  const [maintenance,setMaintenance]=useState(false)
  const [entry,setEntry]=useState(null)
  const [workspace,setWorkspace]=useState(null)
  const [systemDark,setSystemDark]=useState(()=>matchMedia('(prefers-color-scheme: dark)').matches)
  const [chosen,setAppearance]=useState({})
  const appearance={dark:systemDark,berry:false,...chosen}
  useEffect(()=>{
    const theme=matchMedia('(prefers-color-scheme: dark)')
    const sync=()=>setSystemDark(theme.matches)
    theme.addEventListener('change',sync)
    return ()=>theme.removeEventListener('change',sync)
  },[])
  async function open({demo,session,empty,dataVersion}) {
    const [theme,preferences,initial]=await Promise.all([call('appearance.load'),call('desk.options'),snapshot()])
    setAppearance(theme)
    setWorkspace({demo,session,empty,initial,preferences,dataVersion})
  }
  async function lock({flush=true,disconnect=false,maintenance=false}={}) {
    if(flush) window.dispatchEvent(new Event('nexus-lock'))
    // Remove the entire workbench, including modal dialogs, before the bridge replies.
    setWorkspace(null)
    setEntry({pending:true})
    try {
      setEntry(await lockSession(disconnect||maintenance))
      setMaintenance(maintenance)
    } catch {
      setEntry(trial?null:{failed:true})
    }
  }
  if(entry?.pending||entry?.failed)return <main class={'shell entry'+(appearance.dark?' dark':'')}>
    <section class="entry-locking">
      <Lock/>
      {entry.pending?<p role="status">正在锁定工作区…</p>:<>
        <p role="alert">未能确认锁定。请重试或完全退出应用。</p>
        <button class="btn" onClick={()=>lock({flush:false,disconnect:true})}>断开并锁定</button>
      </>}
    </section>
  </main>
  if(maintenance) return <ResetWorkspace dark={appearance.dark} close={()=>setMaintenance(false)}/>
  if(workspace)return <>
    {trial&&<div class="trial-bar">云端临时处理 · 仅用虚构资料 · 刷新清空<button onClick={()=>lock()}>退出试用</button></div>}
    <Workbench key={workspace.session} {...workspace} lock={lock} appearance={appearance} setAppearance={setAppearance}/>
  </>
  return <Entry initial={entry} open={open} dark={appearance.dark} toggle={()=>setAppearance({...appearance,dark:!appearance.dark})}/>
}

render(<App/>,document.getElementById('app'))
