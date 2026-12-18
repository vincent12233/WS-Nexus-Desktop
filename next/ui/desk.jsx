import { useEffect, useState, useRef } from 'preact/hooks'
import { Review, Lock, Search, ArrowUpRight, ChevronRight, UserPlus, Pin, Float, X, Check, Settings, Keyboard, Sun, Moon, Layout, Bell, CalendarCheck, Radio, Files, Users, Contacts, History, Shield, Vault, ArrowsOut, ArrowDown, ArrowUp, Clipboard, Message } from './icons.js'
import { Avatar } from './overview.jsx'
import { VersionInfo } from './update.jsx'
import { boxNames, moduleTone, generalModes, privateModes } from './data.js'
import { businessTabs, workTabs } from './business.jsx'
import { reports } from './analytics.jsx'
import { call } from './api.js'
import { Page, Tabs, Empty, Pager, CustomerPicker } from './modules.jsx'

export const defaultLayout={
  start:'home',name:'WS Nexus',admin:'本地工作区',avatar:'',layout:'compact',pins:[],tone:'studio',
  cards:['trend','connections','agenda','summary','inbox','events'],hidden:[],idle:0,
  notifications:false,tray:false,windowsCloseToTray:true,dock:null,presets:[]
}
const sections=[
  ['日常工作','home','chat','groups','customers','tasks','business'],
  ['分析与辅助','analytics','review','enrich','assistant','automation','phone'],
  ['数据与设置','governance','maintenance','accounts']
]
const labels={trend:'客户趋势',connections:'账号同步',agenda:'近期跟进',summary:'工作摘要',inbox:'待核对',events:'最近动态'}
const features=[
  ...Object.entries(boxNames).map(([role,name])=>[name,'chat',{role}]),
  ...[...generalModes,...privateModes].map(mode=>[mode,'assistant',{mode}]),
  ['新建客户','customers'],['工作区设置','settings'],['快捷键','help'],['最近动态','history'],['提醒中心','alerts'],
  ...businessTabs.map(name=>[name,'business']),
  ['客户文件 · 模板、导入与导出','customers','文件'],['热聊','customers'],['VIP','customers'],['快速录入','customers'],['字典设置','customers'],
  ['待复核','governance'],['封存','governance'],['异常处理','governance','异常'],['治理批次','governance','批次'],['治理记录','governance','记录'],
  ...[...workTabs,'全部任务'].map(tab=>[tab==='今日'?'今日跟进':tab,'tasks',tab]),
  ['群组提醒','notices'],['成员名册','groups','members'],['进退群','groups','events'],['指定阅读','groups','tracks'],
  ['群发言','groups','speech'],['身份核对','groups','identity'],['接收批次','automation','batches'],['接收核对','automation','sync'],
  ['群内排除号码','groups','exclusions'],['排除记录','groups','log'],['回执明细 · 选择指定阅读记录','groups','tracks'],
  ['接收诊断','automation','sync'],['规则管理','automation','rules'],['跟进模板','automation','templates'],
  ['执行历史','automation','history'],['本地接收','automation','feeds'],['助理建议','automation','suggestions'],
  ...reports.map(name=>[name,'analytics']),['来源名单','analytics','首次来源'],
  ['全局排除','accounts','excluded'],['备份与恢复','maintenance','backups'],['数据清理','maintenance','retention'],
  ['日志','maintenance','logs'],['健康检查','maintenance','health'],['身份待关联','enrich','pending'],['导入私聊 · WhatsApp TXT','enrich','import'],
  ['审核历史','enrich','done'],['归档核对','enrich','coverage'],['归档记录','enrich','all'],
  ['日志与诊断','accounts','logs'],['设备直连 · 手机扫码、客服和 VIP 群聊','accounts','accounts'],['WAHA 接收私聊','accounts','accounts']
]

const resultsSelector='.desk-hits .row,.desk-features button,[data-launch]'
const searchable=value=>value.toLowerCase().replace(/\s+/g,'')

export function Launcher({panel,go,openChat,pages,routes,configure,options,notify,tabs,page}) {
  const [query,setQuery]=useState('')
  const [matches,receive]=useState(null)
  const [section,setSection]=useState('')
  const search=useRef(),pending=useRef()
  const q=query.trim().toLowerCase()
  const term=searchable(q)
  const shortcuts=q?features.filter(([label])=>searchable(label).includes(term)):[]
  const groups=q||!section?sections:section==='tabs'?[['已打开',...tabs]]:
    section==='pins'?[['已固定',...options.pins.filter(k=>Object.hasOwn(pages,k))]]:sections.filter(([name])=>name===section)
  const allResults=()=>go('customers',{q:query.trim(),tab:'主档'})
  useEffect(()=>{
    if(!q){receive(null);return}
    let live=true
    const timer=setTimeout(()=>call('desk.people',{query:q}).then(rows=>{
      if(live)receive({query:q,rows})
    }).catch(e=>{if(live){receive({query:q,error:e.message});notify(e.message)}}),140)
    return ()=>{live=false;clearTimeout(timer)}
  },[q])
  const pin=k=>configure({pins:options.pins.includes(k)?options.pins.filter(x=>x!==k):[...options.pins,k]})
  const result=matches?.query===q?matches:null
  const recent=result?.rows?.length===1&&result.rows[0].threadId
  function openFirst() {
    const first=search.current.closest('.desk-launch').querySelector(resultsSelector)
    if(first)first.click()
    else if(!result.error)allResults()
  }
  useEffect(()=>{
    if(result&&pending.current===q){
      pending.current=null
      openFirst()
    }
  },[result])
  function navigate(e) {
    if(e.isComposing||e.altKey||e.shiftKey)return
    const input=search.current
    if(e.ctrlKey||e.metaKey){
      if(e.key==='Enter'&&e.target===input&&recent){
        e.preventDefault()
        openChat(recent)
        return
      }
      if(e.key.toLowerCase()!=='k')return
      e.preventDefault()
      pending.current=null
      input.focus()
      input.select()
      return
    }
    const hit=e.target.closest('.desk-hit')
    if(hit&&(e.key==='ArrowLeft'||e.key==='ArrowRight')){
      e.preventDefault()
      const button=e.key==='ArrowLeft'?hit.firstElementChild:hit.lastElementChild
      button.focus()
      return
    }
    if(!['ArrowDown','ArrowUp','Enter'].includes(e.key))return
    const items=Array.from(e.currentTarget.querySelectorAll(resultsSelector))
    const index=items.indexOf(hit?.firstElementChild||e.target)
    if(index<0&&e.target!==input)return
    if(e.key==='Enter') {
      if(e.target===input&&q){
        e.preventDefault()
        const exact=items.find(b=>searchable(b.getAttribute('aria-label')||'')===term)
        if(exact)exact.click()
        else if(result)openFirst()
        else pending.current=q
      }
      return
    }
    e.preventDefault()
    const next=index+(e.key==='ArrowDown'?1:-1)
    const target=next===-2?items.at(-1):items[next]
    if(target)target.focus()
    else input.focus()
  }
  return <div class="desk-launch" onKeyDown={navigate}>
    <div class="find"><Search/><input ref={search} placeholder="搜索模块、功能、客户或号码" value={query} maxLength={120}
      aria-label="搜索模块或客户" autoFocus onBlur={()=>pending.current=null}
      onInput={e=>{pending.current=null;setQuery(e.currentTarget.value)}}/>
      {query&&<button onClick={()=>{setQuery('');search.current.focus()}} aria-label="清空搜索"><X/></button>}
    </div>
    {q&&<>
      <header><h3>客户档案</h3><button class="link" onClick={allResults}>全部结果<ChevronRight/></button></header>
      <div class="desk-hits" aria-live="polite">{result?.rows?.length?result.rows.map(c=>
        <div key={c.id} class="desk-hit">
          <button class="row" title={[c.name,c.phone,c.group].filter(Boolean).join(' · ')} onClick={()=>go('customers',{customerId:c.id})}>
            <Avatar contact={c}/><span>{c.name}<small>{[c.phone,c.group].filter(Boolean).join('　')}</small></span><ChevronRight/>
          </button>
          {c.threadId&&<button class="btn" aria-label={'打开最近会话 · '+c.name+' '+c.phone}
            title="打开最近会话" aria-keyshortcuts={recent?'Control+Enter Meta+Enter':null}
            onClick={()=>openChat(c.threadId)}><Message/>会话{recent&&<kbd>{/Mac/.test(navigator.platform)?'⌘':'Ctrl'} ↵</kbd>}</button>}
        </div>):<small>{!result?'正在查找客户…':result.error||'没有匹配的客户'}</small>}</div>
      {shortcuts.length>0&&<div class="desk-features">{shortcuts.map(([label,key,tab])=>{
        const [Icon,name]=routes[key]
        return <button class="btn" key={label} title={name+' · '+label} aria-label={label}
          onClick={()=>go(key,typeof tab==='object'?tab:{tab:tab||label})}><Icon/>{label}<ArrowUpRight/></button>
      })}</div>}
    </>}
    {!q&&<div class="desk-shortcuts">
      <button class="btn primary" onClick={()=>go('customers',{tab:'新建客户'})}><UserPlus/>新建客户</button>
      <button class="btn" onClick={()=>go('customers',{tab:'快速录入'})}><Clipboard/>快速录入</button>
      <button class="btn" title="客户文件 · 模板、导入与导出" onClick={()=>go('customers',{tab:'文件'})}><Files/>文件</button>
      <button class="btn" onClick={()=>go('alerts')}><Bell/>提醒中心</button>
      <button class="btn" onClick={()=>go('settings')}><Settings/>工作区设置</button>
      <button class="icon" onClick={()=>go('help')} title="快捷键" aria-label="快捷键"><Keyboard/></button>
      <select aria-label="模块分组" value={section} onChange={e=>setSection(e.currentTarget.value)}>
        <option value="">全部模块</option><option value="pins">已固定</option><option value="tabs">已打开</option>
        {sections.map(([name])=><option>{name}</option>)}
      </select>
    </div>}
    {!q&&section==='pins'&&!options.pins.length&&<Empty>还没有固定模块。选择「全部模块」，点击图钉即可固定。</Empty>}
    {groups.map(([name,...keys])=>{
      const matches=keys.filter(k=>!q||searchable([k,pages[k][1],pages[k][3]].join(' ')).includes(term))
      if(!matches.length)return null
      return <section key={name}><h3>{name}</h3><div class="desk-grid">
        {matches.map(key=>{
          const [Icon,label,,hint]=pages[key]
          const pinned=options.pins.includes(key)
          const pinLabel=(pinned?'取消固定':'固定')+label
          return <div class="desk-tile" key={key} data-tone={moduleTone(key)}>
            <button aria-label={label} aria-current={key===page?'page':null} onClick={()=>go(key)} data-launch={key}>
              <i><Icon/></i><span>{label}<small>{hint.split(' ',2).join(' · ')}</small></span>
            </button>
            {!['home','chat','phone'].includes(key)&&<button class="icon" aria-label={pinLabel} title={pinLabel}
              aria-pressed={pinned} onClick={()=>pin(key)}><Pin/></button>}
          </div>
        })}
      </div></section>
    })}
    {q?<small class="desk-key-hint"><span><ArrowUp/><ArrowDown/>选择结果</span><span><kbd>Enter</kbd>打开</span><span><kbd>Esc</kbd>关闭</span></small>
      :panel==='more'&&<small>点图钉将常用模块固定在工作区。拖动已打开的页签可以调整顺序。</small>}
  </div>
}

const jumps=[
  ['已逾期','tasks','已逾期',CalendarCheck,'overdue'],['今日跟进','tasks','今日',History,'today'],
  ['热聊客户','customers','热聊',Contacts,'hot'],['客户待复核','governance','待复核',Shield],
  ['资料核对','review','待核对',Review,'pending'],['补档建议','enrich','facts',Files,'fact'],
  ['待关联私聊','enrich','pending',Contacts,'waiting'],['接收失败','automation','batches',Radio,'failed'],
  ['备份与恢复','maintenance','backups',Vault]
]
const eventLabels={join:'加入',rejoin:'重新加入',remove:'被移出',leave:'退出'}
export function Alerts({go,alerts,pendingCount,factCount,demo,options,configure,refresh,notify}) {
  const defer=async minutes=>{
    if(await configure({deferDue:minutes?Date.now()+minutes*60000:0}))
      refresh().catch(e=>notify(e.message))
  }
  const counts={...alerts,today:alerts.due-alerts.overdue,pending:pendingCount,fact:factCount}
  return <>
    {!demo&&options.notifications&&<div class="desk-shortcuts">
      {options.deferDue>Date.now()?<>
        <span>跟进提醒暂停至 {new Date(options.deferDue).toLocaleTimeString('zh-CN',{hour:'2-digit',minute:'2-digit'})}</span>
        <button class="link" onClick={()=>defer(0)}>恢复提醒</button>
      </>:<>
        <span>到期跟进</span>
        {[15,60].map(minutes=><button class="btn" onClick={()=>defer(minutes)}>{minutes} 分钟后提醒</button>)}
      </>}
    </div>}
    {jumps.map(([label,key,tab,Icon,count])=><button class="row" onClick={()=>go(key,{tab,...(count==='failed'?{state:'失败',current:true}:{})})}>
      <Icon/>{label}<small>{count?counts[count]:key==='maintenance'&&!demo&&!alerts.backup?'尚未自动备份':''}</small><ChevronRight/></button>)}
    <button class="row" onClick={()=>go('notices')}><Users/>群组提醒<small>{alerts.notices}</small><ChevronRight/></button>

  </>
}

export function GroupNotices({go,alerts,active,revision}) {
  const [offset,setOffset]=useState(0)
  const [rows,setRows]=useState(alerts.events)
  const [error,setError]=useState('')
  useEffect(()=>{
    if(!active)return
    let live=true
    if(offset>=alerts.notices&&offset) {setOffset(Math.max(0,offset-30));return}
    if(!offset)setRows(alerts.events)
    else call('desk.notices',{offset}).then(d=>{if(live)setRows(d.rows)}).catch(e=>{if(live)setError(e.message)})
    return ()=>{live=false}
  },[offset,active,revision])
  return <Page title="群组提醒" icon={Bell} subtitle={alerts.notices+' 条待确认'}>
    {error&&<p role="alert">{error}</p>}
    {rows.map(e=><button class="row desk-message" key={e.eventId} onClick={()=>go('groups',{...e,tab:'events'})}>
      <Users/>{e.name||'待核对成员'} {eventLabels[e.kind]||'变更'} {e.group}<small>{e.stamp}</small><ChevronRight/>
    </button>)}
    {!rows.length&&<Empty>没有待确认的群组提醒</Empty>}
    <Pager offset={offset} total={alerts.notices} limit={30} onChange={setOffset}/>
  </Page>
}

export function Help() {
  return <>{[['⌘ / Ctrl + K','搜索客户或功能'],['⌘ / Ctrl + N','新建客户'],['⌘ / Ctrl + I','快速录入'],
    ['⌘ / Ctrl + O','客户文件'],['⌘ / Ctrl + B','备份与恢复'],['⌘ / Ctrl + L','锁定工作区'],
    ['Ctrl + PgUp / PgDn','切换已打开的页面'],['方向键 / Home / End','在导航或页签中移动焦点'],
    ['Ctrl / ⌘ + Enter','全局搜索 · 打开唯一匹配客户的最近会话'],['Ctrl + F','消息工作台 · 查找当前会话'],
    ['← / →','搜索结果 · 在档案和最近会话间切换'],['Alt + ←','返回来源'],['↑ / ↓　Enter','搜索时选择和打开结果'],['Esc','关闭对话框'],['F1','查看快捷键'],['Shift + F10','助理私聊 · 打开会话操作'],
    ...Object.values(boxNames).map((name,i)=>['Alt + '+(i+1),'消息工作台 · '+name])].map(([key,name])=>
      <div class="desk-help"><span>{name}</span><kbd>{key}</kbd></div>)}</>
}

export async function portrait(file) {
  if(!file||file.size>6*1024*1024||!['image/png','image/jpeg','image/webp'].includes(file.type)) throw new Error('请选择 6 MB 以内的 PNG、JPEG 或 WebP 图片。')
  const image=await createImageBitmap(file)
  const d=Math.min(image.width,image.height)
  const canvas=document.createElement('canvas')
  canvas.width=canvas.height=144
  canvas.getContext('2d').drawImage(image,(image.width-d)/2,(image.height-d)/2,d,d,0,0,144,144)
  image.close()
  return canvas.toDataURL('image/jpeg',.88)
}
const workLayouts=[
  {key:'chat',name:'私聊跟进',pins:['tasks','enrich','assistant'],cards:['agenda','summary','connections','trend','inbox','events']},
  {key:'groups',name:'群组核对',pins:['groups','notices','automation'],cards:['connections','summary','trend','agenda','events','inbox']},
  {key:'business',name:'业务复核',pins:['business','analytics','tasks'],cards:['summary','trend','agenda','connections','inbox','events']}
]
const layoutSnapshot=({layout,tone,cards,hidden,dock,pins})=>({layout,tone,cards,hidden,dock,pins})
const proposedLayout=(current,task)=>({...current,cards:task.cards,pins:[...new Set([...current.pins,...task.pins])]})

function LayoutPreview({options,pages}) {
  const visible=options.cards.filter(k=>!options.hidden.includes(k))
  const names=keys=>keys.map(k=>labels[k]).join(' → ')||'已隐藏'
  const dynamic=k=>k==='events'||k==='inbox'
  return <div class="field">
    <span>固定模块　{options.pins.map(k=>pages[k]?.[1]).join('、')||'无'}</span>
    <span>首页主栏　{names(visible.filter(k=>!dynamic(k)))}</span>
    <span>动态栏　　{names(visible.filter(dynamic))}</span>
  </div>
}

export function LayoutSuggestions({options,pages,onReview}) {
  const [task,setTask]=useState(null)
  return <section class="module-side as-form" aria-label="工作台布局建议">
    <div class="toolbar">
      <strong>工作台布局建议</strong>
      {workLayouts.map(item=><button class="btn" key={item.key} aria-pressed={task===item}
        onClick={()=>setTask(task===item?null:item)}>{item.name}{task===item&&<Check/>}</button>)}
    </div>
    {task&&<>
      <LayoutPreview options={proposedLayout(options,task)} pages={pages}/>
      <small>保留已有固定模块和隐藏项。在工作区设置中保存后生效，可通过布局预设还原。</small>
      <div class="form-actions"><button class="link" onClick={()=>setTask(null)}>取消建议</button>
        <button class="btn" onClick={()=>onReview(task.key)}>送到工作区设置</button></div>
    </>}
  </section>
}

export function Preferences({options,configure,go,close,lock,demo,change,appearance,notify,refresh,pages,layoutTask}) {
  const task=workLayouts.find(item=>item.key===layoutTask)
  const [draft,setDraft]=useState(()=>task?proposedLayout(options,task):options)
  const [preset,setPreset]=useState('')
  const [tab,setTab]=useState(task?'布局预设':'工作区')
  const [error,setError]=useState('')
  const patch=v=>setDraft(d=>({...d,...v}))
  const check=(key,label)=><label><input type="checkbox" checked={draft[key]} onChange={e=>patch({[key]:e.currentTarget.checked})}/>{label}</label>
  const move=(from,to)=>{
    const cards=[...draft.cards]
    if(!cards.includes(from)||to<0||to>=cards.length)return
    cards.splice(cards.indexOf(from),1); cards.splice(to,0,from)
    patch({cards})
  }
  const {layout,tone,cards,hidden,dock}=draft
  const snapshot=layoutSnapshot(draft)
  const changed=task&&['cards','pins'].some(key=>options[key].join()!==draft[key].join())
  let backup='助手调整前'
  for(let i=2;changed&&draft.presets.some(p=>p.name===backup);i++)backup='助手调整前 '+i
  const reset=()=>patch(Object.fromEntries(Object.keys(snapshot).map(k=>[k,defaultLayout[k]])))
  const save=async()=>{
    if(!draft.name.trim()||!draft.admin.trim()){setError('请填写工作区名称和管理员称呼。');return}
    const settings=changed?{...draft,presets:[{name:backup,snapshot:layoutSnapshot(options)},...draft.presets]}:draft
    if(await configure(settings)){
      close();notify('工作区设置已保存')
      refresh().catch(e=>notify(e.message))
    }
  }
  return <div class="desk-preferences">
    <Tabs items={['工作区','外观与布局','自定义首页','布局预设','版本检查']} value={tab} onChange={setTab}/>
    {tab==='版本检查'&&<VersionInfo notify={notify} demo={demo}/>}
    {tab==='工作区'&&<>
      <div class="desk-lock">
        <p>{demo?'此处使用演示数据，退出后清空。请勿输入真实资料。':'锁定后保留已开启的后台接收，取消发送授权。用资料库密码解锁，完全退出应用后断开。'}</p>
        <button class="btn" onClick={()=>lock()}><Lock/>{demo?'退出示例工作区':'锁定工作区'}</button>
        {!demo&&<button class="btn" onClick={()=>lock({disconnect:true})}>断开并锁定</button>}
      </div>
      <div class="form-grid">
        <label>工作区名称<input value={draft.name} maxLength={36} onInput={e=>patch({name:e.currentTarget.value})}/></label>
        <label>管理员称呼<input value={draft.admin} maxLength={26} onInput={e=>patch({admin:e.currentTarget.value})}/></label>
        <label>启动页面<select value={draft.start} onChange={e=>patch({start:e.currentTarget.value})}>
          {Object.entries(pages).map(([key,[,name]])=><option value={key}>{name}</option>)}
        </select></label>
        <div/>
        <label>管理员头像<input type="file" accept="image/png,image/jpeg,image/webp" onChange={async e=>{
          try {patch({avatar:await portrait(e.currentTarget.files[0])});setError('')}catch(err){setError(err.message)}
        }}/></label>
        <div class="desk-photo">{draft.avatar&&<><img class="avatar" src={draft.avatar} alt="本机头像"/><button class="link" onClick={()=>patch({avatar:''})}>移除头像</button></>}</div>
        {!demo&&<>
          <label>无操作后自动锁定<select value={draft.idle} onChange={e=>patch({idle:+e.currentTarget.value})}>
            {[0,5,15,30,60].map(n=><option value={n}>{n?n+' 分钟':'不自动锁定'}</option>)}
          </select></label>
          <div class="field">{check('notifications','在本机显示消息、群组和跟进通知')}{window.chrome?.webview
            ? check('windowsCloseToTray','关闭窗口时留在系统托盘，右键图标可完全退出')
            : check('tray','关闭窗口时保留在菜单栏')}</div>
        </>}
      </div>
      <div class="desk-shortcuts">
        <button class="btn" onClick={()=>go('accounts')}><Radio/>账号管理</button>
        <button class="btn" onClick={()=>go('maintenance',{tab:'backups'})}><Vault/>备份与恢复</button>
        <button class="btn" onClick={()=>go('customers',{tab:'字典设置'})}>资料字典</button>
        <button class="btn" onClick={()=>go('automation',{tab:'rules'})}>自动化规则</button>
        <button class="btn" onClick={()=>go('assistant')}>模型设置</button>
        <button class="btn" onClick={()=>go('help')}><Keyboard/>快捷键</button>
      </div>
    </>}
    {tab==='外观与布局'&&<>
      <div class="desk-choice">{[['compact','紧凑侧栏'],['left','展开侧栏'],['top','顶部导航']].map(([key,label])=>
        <button aria-pressed={layout===key} onClick={()=>patch({layout:key})}>
          <i data-layout={key}/>{label}{layout===key&&<Check/>}</button>)}</div>
      <div class="toolbar">
        <label>样式　<select value={tone} onChange={e=>patch({tone:e.currentTarget.value})}>
          <option value="studio">Studio · 标准</option><option value="aurora">Fluent Aurora · 明亮</option>
          <option value="chroma">Chromatic Pro · 浓彩</option><option value="gradient">Gradient Theme · 渐变</option>
        </select></label>
        <button class="btn" onClick={()=>change({berry:!appearance.berry})}>{appearance.berry?'使用靛蓝与珊瑚橙':'使用桑葚红与杏黄'}</button>
        <button class="btn" onClick={()=>change({dark:!appearance.dark})}>{appearance.dark?<Sun/>:<Moon/>}切换{appearance.dark?'浅':'深'}色</button>
      </div>
      <div class="toolbar">
        <button class="btn" onClick={()=>patch({dock:dock?null:{width:328,float:false}})}><Layout/>{dock?'收起':'开启'}客户资料分屏</button>
        <button class="link" onClick={reset}>恢复默认布局</button>
      </div>
    </>}
    {tab==='自定义首页'&&<>
      <p>拖动排序或用箭头调整位置，取消勾选即可隐藏。右栏内容在窄窗口下自动移到底部。</p>
      {cards.map((key,i)=><div class="desk-sort" draggable onDragStart={e=>e.dataTransfer.setData('text/plain',key)}
        onDragOver={e=>e.preventDefault()} onDrop={e=>move(e.dataTransfer.getData('text/plain'),i)}>
        <label><input type="checkbox" checked={!hidden.includes(key)} onChange={()=>patch({hidden:hidden.includes(key)?hidden.filter(k=>k!==key):[...hidden,key]})}/>{labels[key]}</label>
        <small>{['inbox','events'].includes(key)?'动态栏':'主栏'}</small>
        <button class="icon" disabled={!i} aria-label={'上移'+labels[key]} onClick={()=>move(key,i-1)}><ArrowUp/></button>
        <button class="icon" disabled={i===cards.length-1} aria-label={'下移'+labels[key]} onClick={()=>move(key,i+1)}><ArrowDown/></button>
      </div>)}
      <button class="link" onClick={()=>patch({cards:defaultLayout.cards,hidden:[]})}>恢复默认首页</button>
    </>}
    {tab==='布局预设'&&<>
      {task&&<section class="module-side" aria-label="助手布局草稿">
        <h2>{task.name} · 布局草稿</h2>
        <LayoutPreview options={draft} pages={pages}/>
        <p>{changed?'尚未生效。保存时会将原布局留在「'+backup+'」预设中，方便还原。':'固定模块和首页顺序与当前工作区一致。'}</p>
        <button class="link" onClick={()=>setTab('自定义首页')}>调整首页顺序</button>
      </section>}
      <div class="toolbar"><input placeholder="预设名称" maxLength={24} value={preset} onInput={e=>setPreset(e.currentTarget.value)}/>
        <button class="btn" disabled={!preset.trim()} onClick={()=>{
          patch({presets:[{name:preset.trim(),snapshot},...draft.presets.filter(p=>p.name!==preset.trim())]});setPreset('')
        }}>保存当前布局</button></div>
      {draft.presets.map(p=><div class="desk-sort"><strong>{p.name}</strong>
        <button class="btn" onClick={()=>{patch(p.snapshot);setTab('外观与布局')}}>使用</button>
        <button class="link" onClick={()=>patch({presets:draft.presets.filter(v=>v!==p)})}>移除</button>
      </div>)}
      <p>布局预设包括侧栏、首页、固定模块和资料分屏。使用相同名称会更新已有预设。</p>
    </>}
    {error&&<p role="alert" class="attention">{error}</p>}
    <div class="form-actions"><button class="btn" onClick={close}>取消</button><button class="btn primary" onClick={save}>保存设置</button></div>
  </div>
}

export function ReviewQueue({go,openChat,revision,active,target,factCount}) {
  const [tab,setTab]=useState('待核对')
  const [query,setQuery]=useState('')
  const [offset,setOffset]=useState(0)
  const [data,setData]=useState()
  const [error,setError]=useState('')
  useEffect(()=>{if(target.tab){setTab(target.tab);setOffset(0)}},[target])
  useEffect(()=>{
    if(!active)return
    let live=true
    const timer=setTimeout(()=>call('desk.reviews',{query,offset,history:tab==='核对历史'}).then(r=>{
      if(live){setData(r);setError('')}
    }).catch(e=>{if(live)setError(e.message)}),query?140:0)
    return ()=>{live=false;clearTimeout(timer)}
  },[active,revision,query,offset,tab])
  return <Page title="资料核对" icon={Review} subtitle="从会话标记的资料" actions={
    <button class="btn" onClick={()=>go('enrich',{tab:'facts'})}><Files/>智能补档建议　{factCount}</button>}>
    <Tabs items={['待核对','核对历史']} value={tab} onChange={v=>{setTab(v);setOffset(0)}}/>
    <div class="toolbar"><label class="find"><Search/><input aria-label="搜索客户、原文或建议" placeholder="搜索客户、原文或建议" value={query}
      onInput={e=>{setQuery(e.currentTarget.value);setOffset(0)}}/></label><small>{data?.total||0} 条记录</small></div>
    {error&&<p role="alert">{error}</p>}
    {data?.rows.map(row=><article class="desk-review">
      <header><button class="link" onClick={()=>go('customers',{customerId:row.customerId})}>{row.name}<ArrowUpRight/></button>
        <span>助理 {row.account}</span><time>{row.stamp}</time>
        <span class="status">{row.result==='keep'?'已保留原值':row.result?'已更新':'待核对'}</span></header>
      {row.question&&<small>{row.question}</small>}<p>{row.answer}</p>
      <div><strong>{{city:'城市',job:'职业',years:'投资年限'}[row.field]}</strong>
        <span>{row.original||'未登记'} → {row.suggestion}</span>
        <button class="btn" onClick={()=>go('tasks',{customerId:row.customerId})}>安排跟进</button>
        <button class="btn primary" onClick={()=>openChat(row.threadId)}>{row.result?'查看会话':'查看原文并核对'}</button></div>
    </article>)}
    {data&&!data.total&&<Empty/>}
    {data&&<Pager limit={40} total={data.total} offset={offset} onChange={setOffset}/>}
  </Page>
}

export function Dock({options,configure,go,revision,chatCustomer,target,notify,page,focused,appearance,inert}) {
  const [record,setRow]=useState()
  const ref=useRef()
  const dock=options.dock
  const id=dock.customerId||(page==='chat'?chatCustomer:focused||target?.customerId||0)
  const row=record?.id===id?record:null
  const adjust=patch=>configure({dock:{...dock,...patch}})
  useEffect(()=>{
    let live=true
    call('desk.popout',{id,...appearance}).then(({customer})=>{if(live)setRow(customer)}).catch(e=>{if(live){setRow(null);notify(e.message)}})
    return ()=>{live=false}
  },[id,revision,appearance])
  useEffect(()=>()=>{call('desk.popout',{id:0}).catch(()=>{})},[])
  const limitWidth=value=>Math.min(540,window.innerWidth,Math.max(260,value))
  function resizeKey(e){
    const step=e.key==='ArrowLeft'?16:e.key==='ArrowRight'?-16:0
    if(!step)return
    e.preventDefault()
    adjust({width:limitWidth(ref.current.offsetWidth+step)})
  }
  function drag(e,resize=false){
    if(e.button!==0||e.target.closest('button')||(!dock.float&&!resize))return
    const el=ref.current, box=el.getBoundingClientRect()
    e.currentTarget.setPointerCapture(e.pointerId)
    const start=e.currentTarget
    let frame,point=e
    function paint(){
      frame=0
      if(resize) el.style.width=limitWidth(box.width+e.clientX-point.clientX)+'px'
      else {
        el.style.setProperty('--dock-y',Math.max(0,Math.min(window.innerHeight-220,box.top+point.clientY-e.clientY))+'px')
        el.style.right=Math.max(0,Math.min(window.innerWidth-box.width,window.innerWidth-box.right+e.clientX-point.clientX))+'px'
      }
    }
    start.onpointermove=event=>{
      point=event
      if(!frame)frame=requestAnimationFrame(paint)
    }
    start.onlostpointercapture=()=>{
      start.onpointermove=null;start.onlostpointercapture=null
      if(frame){cancelAnimationFrame(frame);paint()}
      adjust(resize?{width:el.offsetWidth}:{top:el.offsetTop,right:window.innerWidth-el.getBoundingClientRect().right})
    }
  }
  const style={width:dock.width||328,'--dock-y':'clamp(0px,'+(dock.top??90)+'px,100dvh - 220px)',right:'clamp(0px,'+(dock.right??16)+'px,100vw - '+(dock.width||328)+'px)'}
  return <aside ref={ref} inert={inert} style={style} class={'desk-dock'+(dock.float?' floating':'')}>
    <i role="separator" tabIndex={0} aria-label="调整客户资料分屏宽度" aria-orientation="vertical"
      aria-valuemin={260} aria-valuemax={540} aria-valuenow={style.width}
      onKeyDown={resizeKey} onPointerDown={e=>drag(e,true)}/>
    <header onPointerDown={e=>drag(e)}><h2>客户资料</h2>
      <button class="icon" aria-pressed={!!dock.customerId} title={dock.customerId?'跟随选择':'固定当前客户'} disabled={!id} onClick={()=>adjust({customerId:dock.customerId?0:id})}><Pin/></button>
      <button class="icon" title="打开或找回独立资料窗" aria-label="打开或找回独立资料窗"
        disabled={!row} onClick={()=>call('desk.popout',{id,open:true,...appearance}).catch(e=>notify(e.message))}><ArrowsOut/></button>
      <button class="icon" title={dock.float?'停靠右侧':'浮动显示'} onClick={()=>adjust({float:!dock.float})}><Float/></button>
      <button class="icon" title="收起资料" onClick={()=>configure({dock:null})}><X/></button>
    </header>
    <div class="dock-body">
      <CustomerPicker value={dock.customerId} onChange={customerId=>adjust({customerId})} placeholder="搜索并固定客户"/>
      {row?<><h2>{row.name}</h2><p>{row.phone}</p>
        {[['阶段',row.phase],['评级',row.rating],['负责人',row.owner],['来源群',row.group],['城市',row.city],['职业',row.job],['投资年限',row.years],['备注',row.note]].map(([k,v])=>
          <div class="dock-field"><small>{k}</small><span>{v||'—'}</span></div>)}
        <div class="toolbar">{[['customers','主档'],['tasks','跟进'],['business','业务']].map(([key,name])=>
          <button class="btn" onClick={()=>go(key,{customerId:row.id})}>{name}</button>)}</div></>:<Empty>请选择客户</Empty>}
    </div>
  </aside>
}
