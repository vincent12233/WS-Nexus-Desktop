import { createContext } from 'preact'
import { useContext, useEffect, useId, useRef, useState } from 'preact/hooks'
import { Contacts, Search, FileUp, Files, Copy, UserPlus, Calendar, Messages, ArrowUpRight, Shield, Undo, X, Vault, TableIcon, RotateCcw, ChevronRight, Sliders, SortDirection, ArrowUp, ArrowDown } from './icons.js'
import { Avatar } from './overview.jsx'
import { avatarUrl } from './data.js'
import { fileData, Page, Tabs, Modal, Pager, Empty, collectPages, exportCsv, exportWorkbook, downloadWorkbook } from './modules.jsx'
import { call, trial } from './api.js'
import { LegacyDatabase, useLegacyDatabase } from './legacy-database.jsx'
import { headers as businessFields, mapTable } from './business.jsx'
import { legacyProfile, legacyTable, profileTables, transferPhone, mergeLegacy } from './legacy.js'
import './customers.css'

const fields = {name:'姓名', phone:'手机号', city:'城市', job:'职业', age:'年龄', investor:'是否股民', years:'投资年限',
  channel:'来源渠道', page:'来源页面', fan_type:'群粉类型', group_name:'来源群组', group_code:'群编号', group_status:'登记群状态', owner:'负责人', assistant:'助理',
  phase:'运营阶段', rating:'评级', tags:'自定义标签', hot:'热聊', vip:'VIP', vip_code:'VIP 编号', vip_group:'VIP 群组',
  created_day:'建档日期', note:'备注', color:'标记颜色', locked:'锁定资料'}
const keys=Object.keys(fields)
const extra = {business:'业务登记',due:'待跟进',member:'当前在群',fresh:'本周新增',weekly:'本周核实入金',silent:'近 7 天未跟进',archive_reason:'封存原因',issue:'需核对'}
const ledgers=['跟票','报名','开户','入金']
const sections=['主档','热聊','VIP',...ledgers]
const governanceTabs=['异常','封存','待复核','批次','记录']
const bools=['hot','vip','locked','member','fresh','silent','due',...ledgers]
const display = (r,k) => k==='phone' ? r.raw_phone || r.phone : bools.includes(k) ? (Number(r[k])?'是':'否') : r[k]
const title = k=>fields[k] || extra[k] || importFields[k] || k
const receiptState=r=>({read:'已读',delivered:'已送达',unread:'未读'})[r.state]||'未知'
const dictionaryKeys=['channel','fan_type','page','assistant','owner','group_code','group_status','phase','rating']
const Options=createContext({})
const choices={investor:['是','否','不确定'],color:['靛蓝','珊瑚','紫色']}
const rpc=(action,args={})=>call(action.startsWith('mixed.')?action:'customers.'+action,args)
const identity=c=>({id:c.id,version:c.version})
async function copyText(text) {
  if (navigator.clipboard?.writeText) return navigator.clipboard.writeText(text)
  const area=document.createElement('textarea')
  area.value=text
  area.style.position='fixed'
  area.style.opacity='0'
  const root=document.activeElement?.closest('dialog[open]')||document.body
  root.append(area)
  try {
    area.select()
    if (!document.execCommand('copy')) throw Error('无法写入剪贴板，请选中内容手动复制。')
  } finally { area.remove() }
}
function ManualCopy({text,summary,close}) {
  const area=useRef(null)
  useEffect(()=>{area.current?.focus();area.current?.select()},[])
  return <Modal title="手动复制" wide={text.includes('\t')} close={close}>
    <p>剪贴板不可用。已准备{summary}，请按 Ctrl+C 或 ⌘C 复制。</p>
    <textarea ref={area} class="crm-copy" aria-label="待复制内容" readOnly value={text} spellcheck={false}/>
    <div class="form-actions">
      <button class="btn" onClick={()=>{area.current.focus();area.current.select()}}>全选文本</button>
      <button class="btn primary" onClick={close}>关闭窗口</button>
    </div>
  </Modal>
}
function clipboardCell(raw,phone=false) {
  const value=String(raw??'')
  const safe=/^[=+@-]/.test(value.trimStart()) && !(phone&&/^\+[\d ()-]+$/.test(value))?"'"+value:value
  return /[\t\r\n"]/.test(safe)?'"'+safe.replaceAll('"','""')+'"':safe
}
export {fileData} from './modules.jsx'
const getValues=e=>Object.fromEntries(new FormData(e.currentTarget))
const formatted=(items)=>Object.entries(items||{}).map(([k,[from,to]])=>
  title(k)+' '+(from||'未填')+' → '+(to||'清空')).join('、')
function changeLog(raw) {
  if (!raw?.startsWith('{')) return raw
  try { return formatted(JSON.parse(raw)) || '资料已保存' } catch { return raw }
}

function useData(action,args,active,revision,delay=0) {
  const [result,set]=useState({})
  const [retry,setRetry]=useState(0)
  const key=JSON.stringify([action,args,revision,retry])
  useEffect(()=>{
    if (!active) return
    let live=true
    const timer=setTimeout(()=>{
      rpc(action,args).then(data=>{if(live) set({data,key})}).catch(e=>{if(live) set({error:e.message,key})})
    },delay)
    return ()=>{live=false;clearTimeout(timer)}
  },[key,active])
  return {...result,loading:result.key!==key,retry:()=>setRetry(x=>x+1)}
}

function useAction() {
  const [busy,setBusy]=useState(false)
  const [error,setError]=useState('')
  async function run(fn) {
    if(busy) return
    setBusy(true);setError('')
    try { await fn() } catch(e) { setError(e.message) } finally { setBusy(false) }
  }
  return {run,error,busy,clearError:()=>setError('')}
}

function ErrorMessage({error,retry}) {
  return error && <p class="attention" role="alert">{error} {retry && <button class="link" onClick={retry}>重新读取</button>}</p>
}

function Input({k,current='',filter=false,options,placeholder,...props}) {
  const dictionary=useContext(Options)
  const values=options||dictionary[k]||choices[k]
  const list=useId()
  return <label class="field">{title(k)}
    {bools.includes(k) ?
      <select name={k} {...props}>
        {(filter?['','是','否']:['0','1']).map(v=>
          <option value={v} selected={String(current)===v}>{v===''?'不限':v==='0'?'否':v==='1'?'是':v}</option>)}
      </select> :
      k==='note'?<textarea name={k} defaultValue={current} maxLength={4000} {...props}/>:
      <><input type={k==='created_day'?'date':'text'} name={k} list={values?list:undefined}
        placeholder={placeholder || (filter?'不限':'选填')} maxLength={k==='tags'?500:k==='group_code'?180:120} defaultValue={current} {...props}/>
        {values && <datalist id={list}>{values.map(s=><option value={s} key={s}/>)}</datalist>}</>}
  </label>
}

function Dictionary({close,options}) {
  const [field,setField]=useState('channel')
  const [previous,setPrevious]=useState('')
  const [value,setValue]=useState('')
  const {run,busy,error}=useAction()
  const save=(previous,value)=>run(async()=>{
    await rpc('option',{field,previous,value})
    options.retry();setPrevious('');setValue('')
  })
  return <Modal title="字典设置" close={close}>
    <p>来自客户档案的常用值会自动列入。修改或移除选项不会改动已有资料，录入时仍可填写新值。</p>
    <label class="field">项目<select value={field} onChange={e=>{setField(e.target.value);setPrevious('');setValue('')}}>
      {dictionaryKeys.map(k=><option value={k}>{title(k)}</option>)}
    </select></label>
    <form class="toolbar" onSubmit={e=>{e.preventDefault();save(previous,value.trim())}}>
      <input aria-label="选项名称" required maxLength={field==='group_code'?180:120} value={value} onInput={e=>setValue(e.target.value)} placeholder={'输入'+title(field)}/>
      <button class="btn primary" disabled={busy||!value.trim()}>{previous?'保存改名':'添加选项'}</button>
      {previous && <button type="button" class="link" onClick={()=>{setPrevious('');setValue('')}}>取消</button>}
    </form>
    <ErrorMessage error={error||options.error} retry={options.retry}/>
    <div class="crm-options">
      {options.data?.[field]?.map(v=><div class="crm-inline" key={v}>
        <span>{v}</span>
        <button class="link" onClick={()=>{setPrevious(v);setValue(v)}}>改名</button>
        <button class="link" disabled={busy} onClick={()=>save(v,'')}>移除</button>
      </div>)}
      {!options.loading&&!options.data?.[field]?.length&&<Empty>还没有常用选项</Empty>}
    </div>
  </Modal>
}

function Edit({data,close,done}) {
  const {run,busy,error}=useAction()
  const [duplicate,setDuplicate]=useState(0)
  // Keep the version that supplied the editable controls, even after another window refreshes the card.
  const [row]=useState(data?.row)
  return <Modal wide title={row?'编辑客户资料':'新建客户'} close={close}>
    <form class="crm-form" onInput={()=>setDuplicate(0)} onSubmit={e=>{
      e.preventDefault()
      const form=getValues(e)
      run(async()=>{
        const result=await rpc('save',{...form,...(row?identity(row):{})})
        if (result.duplicate) return setDuplicate(result.duplicate)
        await done(result.id)
      })
    }}>
      <div class="form-grid">{keys.map(k=>
        <Input key={k} k={k} current={k==='phone'?row?.raw_phone:row?.[k]} required={k==='name'}
          options={k==='vip_group'?[...new Set([row?.group_name,...data?.groups.map(g=>g.name)||[]].filter(Boolean))]:undefined}
          placeholder={k==='name'?'请填写姓名':k==='phone'?'建议带国际区号':undefined}/>)}
      </div>
      <p>锁定后，导入和自动补档不会填入资料。手动修改仍可保存。</p>
      {!!duplicate && <button type="button" class="btn" onClick={()=>done(duplicate)}>已有同号客户，查看档案 #{duplicate}</button>}
      <ErrorMessage error={error}/>
      <div class="form-actions"><button type="button" class="btn" onClick={close}>取消</button><button class="btn primary" disabled={busy}>保存档案</button></div>
    </form>
  </Modal>
}

export function Photo({id,src,close,update,archived,title='客户头像',alt='客户头像',onReload}) {
  const [zoom,setZoom]=useState(false)
  const [reload,setReload]=useState(0)
  const [full,setFull]=useState(false)
  const [broken,setBroken]=useState(false)
  const view=useRef(null)
  const drag=useRef(null)
  const {run,busy,error}=useAction()
  useEffect(()=>{setBroken(false);setZoom(false)},[src])
  useEffect(()=>{
    function sync(){setFull(document.fullscreenElement===view.current)}
    document.addEventListener('fullscreenchange',sync)
    return ()=>document.removeEventListener('fullscreenchange',sync)
  },[])
  function toggle(){
    if(!document.fullscreenEnabled)return setFull(!full)
    run(()=>full?document.exitFullscreen():view.current.requestFullscreen())
  }
  return <Modal wide title={title} close={close}>
    <div ref={view} class={'crm-photo'+(zoom?' zoom':'')+(full?' expanded':'')}
      tabIndex={src?0:-1} aria-label={alt+'预览。回车切换原图，方向键移动原图，F 切换全屏。'}
      onKeyDown={e=>{
        if(e.target!==view.current||!src||e.altKey||e.metaKey||e.ctrlKey)return
        if(e.key==='Enter'||e.key===' '){e.preventDefault();if(!e.repeat)setZoom(!zoom)}
        if(e.key.toLowerCase()==='f'&&!e.repeat)toggle()
      }}
      onDoubleClick={e=>{if(src&&e.target.tagName!=='BUTTON')setZoom(!zoom)}}
      onPointerDown={e=>{e.currentTarget.setPointerCapture(e.pointerId);drag.current=[e.clientX+view.current.scrollLeft,e.clientY+view.current.scrollTop]}}
      onPointerMove={e=>{if(drag.current) view.current.scrollTo(drag.current[0]-e.clientX,drag.current[1]-e.clientY)}}
      onLostPointerCapture={()=>{drag.current=null}}>
      {full&&<button class="btn" onPointerDown={e=>e.stopPropagation()} onClick={toggle}>退出全屏</button>}
      {broken?<p role="alert">图片读取失败，请重载或重新导入图片。</p>:
        src?<img key={reload} src={src} draggable={false} alt={alt} onError={()=>setBroken(true)}/>:<Empty>暂无头像</Empty>}
    </div>
    <div class="toolbar">
      {id && window.nexusAvatarWindow===true &&
          <button class="btn" disabled={busy} onClick={()=>run(()=>call('desk.avatar',{id}))}>独立窗口打开</button>}
        {src && <><button class="btn" onClick={()=>setZoom(!zoom)}>{zoom?'适合窗口':'原始尺寸'}</button>
        <button class="btn" disabled={busy} onClick={()=>run(async()=>{await onReload?.();setBroken(false);setReload(x=>x+1)})}><RotateCcw/>重载</button>
        {!full&&<button class="btn" onClick={toggle}>全屏</button>}</>}
      {update && !archived && <label class="btn">导入已授权头像<input hidden type="file" accept="image/png,image/jpeg,image/gif,image/webp" disabled={busy}
        onChange={e=>{const file=e.target.files[0];e.target.value=''
          if (file) run(async()=>{if(file.size>2*1024*1024) throw Error('请选择 2 MB 以内的图片。')
            const photo=await fileData(file)
            const image=new Image();image.src=photo
            await image.decode().catch(()=>{throw Error('图片无法读取。')})
            await update({photo});close()})}}/></label>}
    </div>
    <ErrorMessage error={error}/>
  </Modal>
}

function Archive({c,close,done}) {
  const {run,busy,error}=useAction()
  const restore=!!c.archived
  return <Modal title={(restore?'恢复':'封存')+'客户 · '+c.name} close={close}>
    <p>{restore?'恢复原客户编号和关联业务。':'客户将从日常名单和会话隐藏，档案和关联记录保留，可从资料治理恢复。'}</p>
    <form onSubmit={e=>{
      e.preventDefault()
      const form=getValues(e)
      run(async()=>{await rpc('archive',{...identity(c),restore,...form});await done()})
    }}>
      {!restore && <label class="field">封存原因<textarea name="reason" maxLength={500} required/></label>}
      <ErrorMessage error={error}/>
      <div class="form-actions"><button disabled={busy} class="btn primary">{restore?'恢复客户':'确认封存'}</button></div>
    </form>
  </Modal>
}

function Merge({c,close,done}) {
  const result=useData('mergePreview',{source:c.id},true,c.version)
  const {run,busy,error}=useAction()
  const m=result.data
  return <Modal wide title="同号档案合并" close={close}>
    <ErrorMessage {...result}/>
    {m && <>
      <p>将封存档案 #{m.source} 的关联转给 #{m.target}，保留已有资料。</p>
      {m.waiting>0?<p class="attention">同号有 {m.waiting} 条待关联私聊。合并时会自动关联已授权的消息，关联后无法撤销合并。</p>:
        <p>合并后如无新消息或资料变动，可在批次记录中撤销。</p>}
      <div class="module-table"><table><thead><tr><th>项目</th><th>封存档案</th><th>保留档案</th></tr></thead>
        <tbody>{keys.filter(k=>display(m.from,k)!==display(m.to,k)||k==='phone').map(k=>
          <tr><td>{title(k)}</td><td>{display(m.from,k)||'—'}</td><td>{m.updates.includes(k)?'将补齐 '+display(m.from,k):display(m.to,k)||'—'}</td></tr>)}</tbody>
      </table></div>
      <p>{Object.entries(m.counts).map(([k,n])=>k+' '+n).join('　')}</p>
      <ErrorMessage error={error}/>
      <div class="form-actions"><button class="btn primary" disabled={busy} onClick={()=>run(async()=>{
        await rpc('merge',{source:c.id,revision:m.revision});await done()
      })}>合并到 #{m.target}</button></div>
    </>}
  </Modal>
}

function VipConflict({c,close,refresh}) {
  const preview=useData('vipPreview',identity(c),true,c.version)
  const {run,busy,error}=useAction()
  return <Modal title="核对 VIP 编号归属" close={close}>
    <p>保留 {c.name} 的编号 {c.vip_code}，清除下列其他客户的相同编号。所有客户的 VIP 标记和业务记录保持不变。</p>
    {preview.data?.rows.map(r=><p key={r.id}>#{r.id}　{r.name}　{r.phone}　{r.id===c.id?'保留编号':'清除编号'}</p>)}
    <ErrorMessage error={error||preview.error}/>
    <div class="form-actions">
      <button class="btn" onClick={close}>取消</button>
      <button class="btn primary" disabled={busy||!preview.data} onClick={()=>run(async()=>{
        await rpc('vipResolve',{...identity(c),revision:preview.data.revision})
        await refresh();close()
      })}>确认归属</button>
    </div>
  </Modal>
}

function RemovalRequest({data,action,close,refresh}) {
  const {run,busy,error}=useAction()
  const c=data.row
  return <Modal title={action==='申请'?'申请永久删除':action+'永久删除申请'} close={close}>
    <p>客户 #{c.id}　{c.name}　{c.raw_phone}</p>
    <p>关联 {data.threads.length} 个会话、{data.tasks.length} 条任务、{data.entries.length} 条业务。此处只记录申请和审批，永久删除功能已冻结。</p>
    {data.request && <p>申请原因　{data.request.reason}</p>}
    <form onSubmit={e=>{
      e.preventDefault()
      const form=getValues(e)
      run(async()=>{await rpc('request',{...identity(c),action,...form});await refresh();close()})
    }}>
      {action==='申请' && <label class="field">申请原因<textarea name="reason" maxLength={500} required/></label>}
      {action==='确认' && <label class="field">输入客户编号 {c.id} 以确认申请<input name="confirm" required/></label>}
      <ErrorMessage error={error}/>
      <div class="form-actions">
        <button type="button" class="btn" onClick={close}>取消</button>
        <button class="btn primary" disabled={busy}>{action==='申请'?'提交':action}申请</button>
      </div>
    </form>
  </Modal>
}

function CustomerCard({id,close,revision,go,startChat,openChat,refresh,select,quality,initialTab,resume,returnToSource,fromLink}) {
  const [tab,setTab]=useState(initialTab)
  const [offset,setOffset]=useState(0)
  const [source,setSource]=useState('')
  const [modal,setModal]=useState('')
  const [copied,setCopied]=useState(false)
  const [manual,setManual]=useState('')
  useEffect(()=>{setCopied(false)},[revision])
  const activeCopy=useRef(null)
  useEffect(()=>()=>{activeCopy.current=null},[id,revision])
  const {run,busy,error}=useAction()
  const result=useData('detail',{id,offset,source},true,revision)
  const d=result.data
  const c=d?.row
  const back=()=>setModal('')
  const update=async fields=>{await rpc('save',{...identity(c),...fields});await refresh()}
  const leave=async()=>{close();await refresh()}
  const jump=(page,extra={})=>{resume(id,tab);close();go(page,{customerId:id,...extra})}
  const change=key=>{setTab(key);setOffset(0)}
  const photo=d?.photo||avatarUrl(c?.avatar)
  const completeness=c && ['phone','job','city','age','investor','years'].filter(k=>c[k]).length
  const pending=d?.tasks.filter(t=>t.status==='待跟进').length||0
  const active=c&&!c.archived
  return <Modal wide title={'客户档案 #'+id} close={close}>
    {fromLink && <button class="link" onClick={()=>{close();returnToSource()}}><Undo/>返回来源</button>}
    <ErrorMessage {...result}/>
    {c && <div class="crm-card" inert={result.loading} aria-busy={result.loading}>
      <div class="crm-person">
        <button onClick={()=>setModal('photo')} title="查看或更换头像"><Avatar contact={{name:c.name,avatar:photo}}/></button>
        <div><h2>{c.name} {!!c.hot && <span class="status attention">热聊</span>} {!!c.vip && <span class="status">VIP</span>}</h2>
          <button class="link" disabled={!c.phone||busy} title="复制号码" onClick={()=>run(async()=>{
            setCopied(false)
            activeCopy.current=c
            const {rows}=await rpc('list',{selection:[identity(c)],section:c.archived?'封存':'主档',export:true})
            if(activeCopy.current!==c)return
            try {await copyText(rows[0].raw_phone);setCopied(true)} catch {setManual(rows[0].raw_phone)}
          })}>{c.raw_phone||'未登记号码'} {!!c.phone&&<Copy/>}{copied?'已复制':''}</button></div>
        <div class="crm-spacer"/>
        {active && <><button class="btn" onClick={()=>setModal('edit')}>编辑资料</button>
          <button class="btn primary" onClick={()=>jump('tasks')}><Calendar/>安排跟进</button></>}
      </div>
      <ErrorMessage error={error}/>
      {!active && <p class="attention">已封存 · {c.archive_reason}</p>}
      {d.request && <p>永久删除申请{d.request.status} · 执行冻结 · {d.request.reason}</p>}
      <Tabs items={['资料','时间线','会话','群关系','跟进',...ledgers]} value={tab} onChange={change}/>
      {tab==='资料' && <>
        {d.related.map(r=><button class="row attention" onClick={()=>select(r.id)}>
          {r.phone===c.phone?'同号档案':'相同 VIP 编号'} · #{r.id} {r.name}
          <small>{r.archived?'已封存':'有效'}　{r.phone}</small><ChevronRight/>
        </button>)}
        {active && !!c.vip && !!c.vip_code && d.related.some(r=>!r.archived && r.vip_code===c.vip_code) &&
          <button class="btn" onClick={()=>setModal('vip')}>保留本档 VIP 编号</button>}
        <div class="crm-brief"><strong>核心资料 {completeness} / 6</strong>
          <progress max="6" value={completeness}/>
          <strong>评级 {c.rating||'未登记'}</strong>
          <span>{!active?'封存中':pending?'请查看 '+pending+' 项待跟进任务':!c.phone?'请先核实号码':
            c.hot?'可为热聊客户安排下次跟进':completeness<6?'可从会话核对缺失资料':'核心资料已登记'}</span></div>
        {active && <div class="toolbar">
          <small>话题建议　{pending?'确认下次联系时间和待办进展':d.entries.length?'了解上次业务办理体验':'了解最近关注的问题和偏好的联系方式'}</small>
          <button class="link" onClick={()=>{setSource('对话证据');change('时间线')}}>查看对话证据</button>
        </div>}
        <dl class="crm-grid">
          {keys.filter(k=>!['name','phone','hot','vip'].includes(k)).map(k=>
            <div key={k}><dt>{title(k)}</dt><dd>{display(c,k)||'—'}</dd></div>)}
          <div><dt>自定义名单</dt><dd>{d.lists.map(l=>l.name).join('、')||'—'}</dd></div>
        </dl>
        <div class="toolbar">
          {active && <>{['hot','vip'].map(k=>
            <button disabled={busy} class="btn" onClick={()=>run(()=>update({[k]:!c[k]}))}>{c[k]?'取消':'标记'}{title(k)}</button>)}
            {(quality||c.checked_phone) && <button class="btn" disabled={busy} onClick={()=>run(()=>update({checked:!c.checked_phone}))}>
              {c.checked_phone?'撤销号码复核':'确认特殊号码'}</button>}</>}
          {!d.request && <button class="btn" onClick={()=>setModal('archive')}>{active?'封存档案':'恢复客户'}</button>}
          {!active && !d.request && <>
            <button class="btn" onClick={()=>setModal('merge')}>合并同号档案</button>
            <button class="link" onClick={()=>setModal('申请')}>申请永久删除</button>
          </>}
          {d.request?.status==='待确认' && <button class="btn" onClick={()=>setModal('确认')}>复核申请</button>}
          {d.request && <button class="btn" onClick={()=>setModal('撤回')}>撤回申请</button>}
        </div>
      </>}
      {tab==='会话' && <>
        {!!d.unlinked && <p class="attention">同号还有 {d.unlinked} 条私聊记录待核对身份，尚未关联本档案。</p>}
        {d.threads.map(t=><button key={t.id} class="row" disabled={!active} onClick={()=>{close();openChat(t.id)}}>
          <Messages/>助理 {t.account}　{t.messages} 条记录<small>{t.stamp}</small><ChevronRight/></button>)}
        {!d.threads.length && <Empty>没有已关联的会话</Empty>}
        {active && <form class="toolbar" onSubmit={e=>{
          e.preventDefault()
          const {account}=getValues(e)
          run(async()=>{await startChat(id,account);close()})
        }}>
          <select aria-label="所属会话" name="account">
            {d.accounts.map(v=><option value={v} selected={v===(c.assistant||'A')}>助理 {v}</option>)}
          </select><button disabled={busy||!d.accounts.length} class="btn">打开本地会话</button>
        </form>}
      </>}
      {tab==='群关系' && <>
        {d.groups.map(g=><button class="row" disabled={!g.current} onClick={()=>jump('groups',{groupId:g.id})}>{g.name}
          <small>{g.role} · {g.current?(g.active?'在群':'已退群'):'原账号历史'}</small><ChevronRight/></button>)}
        {!d.groups.length && <Empty>没有已采集的群关系</Empty>}
        <h3>指定消息的阅读回执</h3>
        {d.receipts.map(r=><p>{r.name} · {r.message}　{receiptState(r)} {r.read_at}</p>)}
        {!d.receipts.length && <p>没有可核对的阅读回执。</p>}
        {!!d.receipts.length && <button class="link" onClick={()=>exportCsv('客户回执-'+id,['群组','消息','状态','回执时间'],
          d.receipts.map(r=>[r.name,r.message,receiptState(r),r.read_at]))}>导出回执</button>}
      </>}
      {tab==='跟进' && <>
        {d.tasks.map(t=><button class="row" disabled={!active} onClick={()=>jump('tasks',{taskId:t.id})}>
          {t.title}<small>{t.status}　{t.due}</small><ChevronRight/></button>)}
        {!d.tasks.length && <Empty>尚未安排跟进</Empty>}
      </>}
      {ledgers.includes(tab) && <>
        {d.entries.filter(x=>x.kind===tab).map(x=><button class="row" disabled={!active} onClick={()=>jump('business',{tab,entryId:x.id})}>
          {x.title}　{x.status}{x.confirmed_minor!=null && ' · '+x.currency+' '+(x.confirmed_minor/100).toFixed(2)}<small>{x.day}</small><ChevronRight/></button>)}
        {!d.entries.some(x=>x.kind===tab) && <Empty>没有{tab}记录</Empty>}
        {active && <button class="btn" onClick={()=>jump('business',{tab})}>进入{tab}登记<ArrowUpRight/></button>}
      </>}
      {tab==='时间线' && <>
        <div class="toolbar">
          <select aria-label="时间线来源" value={source} onChange={e=>{setOffset(0);setSource(e.target.value)}}>
            <option value="">全部来源</option>
            {['档案','客户','助理','私聊','资料核对','对话证据','跟进','业务','群组'].map(k=><option>{k}</option>)}
          </select>
          <button class="link" disabled={busy||result.loading||!d.history.length} onClick={()=>run(async()=>{
            const all=[]
            for (let offset=0;;offset+=100) {
              const page=await rpc('detail',{id,offset,historyOnly:true,source})
              all.push(...page.history.map(h=>[h.stamp,h.source,h.id,h.verb,changeLog(h.detail)]))
              if(!page.more) break
            }
            exportCsv('客户时间线-'+id+(source?'-'+source:''),['时间','来源','来源编号','动作','说明'],all)
          })}>{source?'导出当前来源':'导出完整时间线'}</button>
        </div>
        {!result.loading&&!d.history.length && <Empty>这个来源还没有记录</Empty>}
        <div class="crm-history">{d.history.map(h=>
          <div><small>{h.stamp||'日期未知'}</small><div><strong>{h.verb}</strong> <small>{h.source} #{h.id}</small>
            <p>{changeLog(h.detail)}</p></div></div>)}</div>
        <div class="toolbar">
          <button class="btn" disabled={!offset} onClick={()=>setOffset(offset-100)}>上一页</button>
          <button class="btn" disabled={!d.more} onClick={()=>setOffset(offset+100)}>下一页</button>
        </div>
      </>}
      {manual&&<ManualCopy text={manual} summary=" 1 个号码" close={()=>setManual('')}/>}
      {modal==='edit' && <Edit data={d} close={back} done={async next=>{await refresh();back();if(next!==id)select(next)}}/>}
      {modal==='archive' && <Archive c={c} close={back} done={leave}/>}
      {modal==='merge' && <Merge c={c} close={back} done={leave}/>}
      {modal==='vip' && <VipConflict c={c} close={back} refresh={refresh}/>}
      {['申请','确认','撤回'].includes(modal) && <RemovalRequest data={d} action={modal} close={back} refresh={refresh}/>}
      {modal==='photo' && <Photo id={d.photo&&active?id:null} src={photo} archived={c.archived} close={back} update={update} onReload={result.retry}/>}
    </div>}
  </Modal>
}

const filterKeys=[...dictionaryKeys,'city','job','investor','tags','group_name','vip_group',...bools.filter(k=>k!=='locked')]
function Filters({filters,change,close}) {
  const views=useData('views',{kind:'filters'},true,0)
  const {run,error}=useAction()
  const [name,setName]=useState('')
  return <Modal wide title="组合筛选和保存视图" close={close}>
    {views.data?.map(v=><div class="crm-view"><button class="link" onClick={()=>{change(JSON.parse(v.value));close()}}>{v.name}</button>
      <button class="icon" aria-label={'移除视图 '+v.name} onClick={()=>run(async()=>{
        await rpc('view',{name:v.name,kind:'filters',remove:true});views.retry()
      })}><X/></button></div>)}
    <form onSubmit={e=>{
      e.preventDefault()
      const updated={...filters,...getValues(e)}
      run(async()=>{
        if(name.trim()) await rpc('view',{name:name.trim(),kind:'filters',value:JSON.stringify(updated)})
        change(updated);close()
      })
    }}>
      <div class="form-grid crm-filter">{filterKeys.map(k=><Input k={k} key={k} current={filters[k]} filter/>)}</div>
      <div class="form-actions">
        <input aria-label="视图名称" value={name} placeholder="填写名称同时保存视图" onInput={e=>setName(e.target.value)}/>
        <button type="button" class="btn" onClick={()=>{change({});close()}}>重置筛选</button>
        <button class="btn primary">{name?'保存并应用':'应用筛选'}</button>
      </div>
    </form>
    <ErrorMessage error={error||views.error}/>
  </Modal>
}

function Category({lists,list,setList,selected,close,refresh,notify}) {
  const {run,error,busy}=useAction()
  const [name,setName]=useState('')
  const [deleting,setDeleting]=useState(false)
  const action=(op,id,custom)=>run(async()=>{
    const result=await rpc('category',{op,list:id||0,name:custom,selection:selected,expectedName:lists.find(l=>l.id===id)?.name})
    await refresh()
    if (op==='add'||op==='remove') notify((op==='add'?'已加入 ':'已移出 ')+result.count+' 人，未变 '+(selected.length-result.count)+' 人')
    if (op==='save') setList(result.id)
    if (op==='delete' && list===id) setList(0)
    close()
  })
  return <Modal title="自定义名单" close={close}>
    <form class="toolbar" onSubmit={e=>{e.preventDefault();action('save',0,name)}}>
      <input required placeholder="新名单名称" value={name} onInput={e=>setName(e.target.value)}/>
      <button class="btn primary" disabled={busy}>新增</button>
    </form>
    {lists.map(l=><form key={l.id} class="toolbar" onSubmit={e=>{e.preventDefault();action('save',l.id,getValues(e).name)}}>
      <input name="name" required defaultValue={l.name} aria-label="名单名称"/>
      <button class="btn" disabled={busy}>改名</button>
      <button type="button" class="btn" onClick={()=>setDeleting(l)}>删除</button>
      {selected.length>0 && <>{['add','remove'].map(op=><button type="button" class="link" disabled={busy} onClick={()=>action(op,l.id)}>
        {op==='add'?'加入':'移出'} {selected.length} 人</button>)}</>}
    </form>)}
    {deleting && <p>删除“{deleting.name}”只会移除分类，客户和业务不变。<button class="btn" onClick={()=>action('delete',deleting.id)} disabled={busy}>确认删除</button></p>}
    <ErrorMessage error={error}/>
  </Modal>
}

const baseColumns={name:168,phone:156,city:102,phase:114,assistant:84,hot:74,vip:74,channel:110,business:140}
function Columns({current,done,kind,close}) {
  const [cols,set]=useState(current)
  const {error,run}=useAction()
  return <Modal wide title="显示列和宽度" close={close}>
    <div class="form-grid crm-filter">{[...keys,'business','due','member'].map(k=>
      <div class="crm-col">
        <label><input type="checkbox" checked={!!cols[k]} disabled={k==='name'} onChange={e=>set({...cols,[k]:e.target.checked?120:0})}/>{title(k)}</label>
        {!!cols[k] && <input type="number" min={60} max={600} value={cols[k]} aria-label={title(k)+'宽度'} onChange={e=>set({...cols,[k]:Math.max(60,Math.min(600,Number(e.target.value)))})}/>}
      </div>)}</div>
    <ErrorMessage error={error}/>
    <div class="form-actions"><button class="btn" onClick={()=>set(baseColumns)}>恢复默认</button>
      <button class="btn primary" onClick={()=>run(async()=>{
        await rpc('view',{kind:'columns',name:kind,value:JSON.stringify(cols)});done();close()
      })}>保存列设置</button></div>
  </Modal>
}


const customerFields={kind:'类型',...fields,due:'首跟进日期'}
const importFields={...customerFields,...businessFields,result:'跟进结果',account:'会话账号',priority:'优先级'}
const mixedKinds=[...ledgers,'跟进','任务']
const mappingFields={...importFields,rawPhone:'原始号码',standardPhone:'标准号码',investment:'是否股民 / 投资年限',
  legacyFollow:'最后跟进（存入备注）',legacySource:'数据归属（存入备注）'}
const aliases=Object.fromEntries(Object.entries(mappingFields).flatMap(([k,v])=>[[v,k],[k.toLowerCase(),k]]))
Object.assign(aliases,{手机:'phone',电话:'phone',客户手机号:'phone',客户姓名:'name',客户:'name',号码:'phone',手机号码:'phone',
  页面:'page',页面分类:'page',跟进助理:'assistant',进群状态:'group_status',客户阶段:'phase',资质评级:'rating',
  登记时间:'created_day',下次跟进日期:'due','vip 编号':'vip_code',
  mobile:'phone',tel:'phone',手机号:'phone',渠道:'channel',阶段:'phase',助理号:'assistant',群组:'group_name',群名:'group_name',
  职业名称:'job',所在城市:'city',标签:'tags',分类:'kind',记录类型:'kind',跟进日期:'due',vip:'vip',vip编号:'vip_code',
  业务类型:'kind',业务名称:'title',产品名称:'title',报名活动:'title',开户平台:'title',任务:'title',跟进内容:'result',回访内容:'result',
  账号:'account',业务日期:'day',入金日期:'day',报名日期:'day',开户日期:'day',跟票日期:'day',金额:'amount',入金金额:'amount',货币:'currency',
  股票代码:'code',产品:'title',股票:'title',标的:'title',外部流水号:'external'})
const yieldToScreen=()=>new Promise(resolve=>setTimeout(resolve,0))
export async function parseText(text) {
  const lines=text.replace(/^\uFEFF/,'').replace(/\r\n?/g,'\n')
  const first=lines.match(/[^\n]+/)?.[0]||''
  const sep=['\t',',','，',';'].find(s=>first.includes(s))
  const rows=[]
  let row=[],start=0,quoted=false
  for(let i=0;i<=lines.length;i++){
    if (i && i%524288===0) await yieldToScreen()
    const c=lines[i]??'\n'
    if (c==='"' && quoted && lines[i+1]==='"') i++
    else if (c==='"' && (quoted||start===i)) quoted=!quoted
    else if (!quoted && (c===sep||c==='\n')) {
      if(i-start>65536) throw Error('第 '+(rows.length+1)+' 行单元格过长，请检查分隔符和引号。')
      let cell=lines.slice(start,i).trim()
      if(cell.startsWith('"')&&cell.endsWith('"')) cell=cell.slice(1,-1).replaceAll('""','"').trim()
      row.push(cell.replace(/^'(?=[=+@'-])/,''))
      if(row.length>256) throw Error('表格超过 256 列，请删除空白列或拆分文件。')
      if (c==='\n' && (start<lines.length||row.length>1)) {
        if (rows.length>=100001) throw Error('请将客户资料拆分为每批 10 万行以内。')
        rows.push(row);row=[]
      }
      start=i+1
    }
  }
  if(quoted) throw Error('引号没有闭合，请检查原文。')
  return rows
}

// Suggestions only match unambiguous column names, even when the order has changed.
function suggestMapping(sheet,templates) {
  const normalize=s=>s.toLowerCase().replace(/[\s_（）()]/g,'')
  const now=sheet.headers.map(normalize)
  let best
  for (const saved of templates) {
    const before=JSON.parse(saved.name).map(normalize),fields=JSON.parse(saved.value)
    let shared=0
    const proposed=now.map((k,i)=>{
      const old=before.indexOf(k)
      if(!k||old<0||old!==before.lastIndexOf(k)||now.indexOf(k)!==now.lastIndexOf(k)) return sheet.auto[i]
      shared++
      return fields[old]
    })
    const score=shared/Math.max(now.length,before.length)
    if(shared<2||score<.6||score<=(best?.score||0)) continue
    const changes=proposed.flatMap((k,i)=>k===sheet.auto[i]?[]:[sheet.headers[i]+' → '+(k?title(k):'忽略')])
    if(changes.length) best={score,proposed,changes}
  }
  return best
}
function profileColumns(labels) {
  const table=legacyTable(labels)
  if(table && !profileTables.includes(table))
    throw Error('已识别'+table+'明细。请使用「旧项目迁移」，可同时选择客户和明细文件。')
  const auto=labels.map(v=>Object.hasOwn(aliases,v.toLowerCase())?aliases[v.toLowerCase()]:'')
  if(table.startsWith('知客')){
    const special={入金金额:'',最后跟进:'legacyFollow',登记日期:'created_day',下次跟进:'due'}
    if(table==='知客 VIP')special.渠道='legacySource'
    if(table==='知客清单')Object.assign(special,{数据归属:'legacySource',跟进内容:'note',计划日期:'due'})
    labels.forEach((key,i)=>{if(Object.hasOwn(special,key))auto[i]=special[key]})
  }
  return auto
}
function identify(sheet,migration=false) {
  const index=sheet.rows.findIndex(r=>r.some(Boolean))
  if(index<0) return {...sheet,headers:[],items:[]}
  const labels=sheet.rows[index]
  if(labels.some(h=>/^(手机位置|设备编号|设备名称|接码渠道|多开手机\s*\d+)$/.test(h)))
    throw Error('检测到独立号码清单。请改从“手机号登记”导入，客户资料未写入。')
  const auto=migration?[]:profileColumns(labels)
  const header=migration||auto.includes('phone')||auto.includes('name')||auto.filter(Boolean).length>1
  const headers=header?labels:[]
  const items=sheet.rows.slice(index+Number(header)).map((cells,i)=>({cells,line:i+1+index+Number(header)}))
    .filter(r=>r.cells.some(Boolean))
  if(migration) {
    const table=legacyTable(headers)
    const columns=headers.filter(Boolean)
    if(table&&new Set(columns).size!==columns.length)throw Error(sheet.name+' 存在重复表头，请核对原表。')
    return {name:sheet.name,headers,items,table,activity:''}
  }
  return {name:sheet.name,headers,auto,items}
}
function classify({headers,name,auto,items},mapping,defaults) {
  const cols=mapping||auto
  const table=legacyTable(headers)
  if (headers.length && new Set(cols.filter(Boolean)).size!==cols.filter(Boolean).length)
    throw Error('同一个字段只能对应一列，请调整表头。')
  return items.map(({cells,line})=>{
    const raw=cells.join('\t')
    const r={raw,sheet:name,line}
    if(headers.length) {
      cols.forEach((k,i)=>{if(k && cells[i]) r[k]=cells[i]})
      const issue=transferPhone(r,table)||legacyProfile(r,table)
      if(issue) throw Error(name+' 第 '+line+' 行，'+issue)
      if(!r.kind) {
        const hints=headers.flatMap((h,i)=>cells[i]&&cols[i]?h.match(/入金|跟票|开户|报名|跟进内容|跟进结果|回访|任务/)||[]:[])
        const kinds=new Set(hints.map(h=>/回访|跟进/.test(h)?'跟进':h))
        if(kinds.size===1) r.kind=[...kinds][0]
        else if(kinds.size>1||r.amount||r.code||r.title||r.result||r.currency||r.external) r.kind='业务'
      }
      if (r.kind==='回访') r.kind='跟进'
      if(r.kind && !['客户','主档'].includes(r.kind)) r.headers=headers
    } else {
      const match=raw.match(/(?:^|[^\d])(\+?\d[\d ()-]{4,22}\d)(?=$|[^\d])/)
      if(match) r.phone=match[1]
      const rest=raw.replace(r.phone||'','').replace(/(?:微信|电话|手机号码?|号码|姓名|电话号|客户|phone|name)\s*[:：]?/gi,' ').trim()
      r.name=rest.split(/[\t,，;；:：]/)[0].trim()
      if(/入金|跟票|开户|报名|订单|金额/.test(raw)) r.kind='业务'
    }
    if(!r.kind||['客户','主档'].includes(r.kind)){
      if(r.day&&!r.created_day) r.created_day=r.day
      if(r.source&&!r.channel) r.channel=r.source
      for(const [k,v] of Object.entries(defaults)) if(!r[k] && v) r[k]=v
    } else {
      r.source ||= r.channel||defaults.channel||''
      if(r.kind==='任务'&&!r.due) r.due=r.day||''
    }
    for(const k of ['created_day','due','day','returned']) if(r[k]) r[k]=r[k].replace(/^(\d{4})[-./年](\d\d?)[-./月](\d\d?)日?$/,(_,y,m,d)=>y+'-'+m.padStart(2,'0')+'-'+d.padStart(2,'0'))
    return r
  })
}

async function migrationRows(sheets,progress) {
  const profiles=[],entries=[]
  for(const s of sheets) {
    if(!s.table)continue
    const zhike=s.table.startsWith('知客')
    if(profileTables.includes(s.table)||s.table==='WS 台账') {
      const end=s.table==='WS 台账'?s.headers.indexOf('台账'):s.headers.length
      const headers=s.headers.slice(0,end)
      if(s.table==='WS 台账'&&legacyTable(headers)!=='WS 主档')throw Error(s.name+' 的台账缺少完整主档，请重新导出。')
      const auto=profileColumns(headers)
      // Zhike calls data ownership “渠道” in the master list and “数据归属” elsewhere.
      if(s.table==='知客客户')headers.forEach((key,i)=>{if(key==='渠道')auto[i]='legacySource'})
      const items=s.items.map(({cells,line})=>({cells:cells.slice(0,end),line}))
      for(const r of classify({...s,headers,items},auto,{}))profiles.push({...r,kind:'客户',legacy:true,zhike})
    }
    if(!profileTables.includes(s.table)) {
      const data=[s.headers,...s.items.map(x=>x.cells)]
      const mapped=await mapTable(data,'业务',progress,s.activity.trim(),s)
      entries.push(...mapped.rows)
      if(entries.length>5000)throw Error('迁移每批最多 5000 条，请拆分后导入。')
    }
  }
  return mergeLegacy(profiles,entries,customerFields)
}

function Intake({selected,source,close,done,go,demo}) {
  const bulk=!!selected?.length
  const [text,setText]=useState('')
  const [sheetData,setSheets]=useState(null)
  const [migration,setMigration]=useState(null)
  const [maps,setMaps]=useState({})
  const [rows,setRows]=useState(source?[source]:null)
  const [preview,setPreview]=useState(null)
  const [offset,setOffset]=useState(0)
  const [defaults,setDefaults]=useState({})
  const [autoDue,setAutoDue]=useState(false)
  const [quickError,setQuickError]=useState('')
  const [field,setField]=useState('assistant')
  const [edit,setEdit]=useState(-1)
  const [editKind,setEditKind]=useState('')
  const {run,error,busy,clearError}=useAction()
  const templates=useData('views',{kind:'mapping'},!bulk&&!source,0)
  const draft=useData('draftInfo',{},!bulk&&!source,0)
  const [draftVersion,setDraftVersion]=useState(null)
  const [loaded,setLoaded]=useState(0)
  const version=draftVersion??draft.data?.revision
  const edits=useRef({})
  const [saved,setSaved]=useState('')
  const [backup,setBackup]=useState(!bulk&&!source)
  const file=useRef(null)
  const sheets=sheetData||[]
  const staged=useRef('')
  const [progress,setProgress]=useState('')
  const ready=preview?.ready??preview?.rows.filter(x=>['新增','修改','补齐'].includes(x.status)).length
  const issues=preview?.issues??preview?.rows.filter(x=>['待分类','异常'].includes(x.status)).length
  const remaining=rows?.length-ready-issues
  const discard=()=>{
    if(staged.current) rpc('discard',{token:staged.current}).catch(()=>{})
    staged.current=''
  }
  useEffect(()=>discard,[])
  const stage=async (offset,part)=>{
    const {token}=await rpc('stage',{offset,token:staged.current,...part})
    staged.current=token
  }
  const stageRows=async (items,label)=>{
    for(let offset=0;offset<items.length;offset+=1000) {
      setProgress(label+' '+Math.min(items.length,offset+1000)+' / '+items.length+' 行')
      await stage(offset,{rows:items.slice(offset,offset+1000)})
    }
  }
  const request=async items=>{
    if(!items?.length) throw Error('尚未识别到数据，请检查粘贴内容和表头。')
    const mixed=items.some(r=>r.legacy||mixedKinds.includes(r.kind))
    if(mixed&&items.length>5000) throw Error('混合表每批最多 5000 条，请拆分后导入。')
    discard()
    setPreview(null);setRows(items)
    if (!mixed && !bulk && items.length>1000) await stageRows(items,'正在读取')
    setProgress('正在核对 '+items.length+' 行')
    const token=staged.current
    const data=await rpc(mixed?'mixed.preview':'preview',token?{token,paged:true,offset}:{rows:items,bulk})
    setPreview({...data,mixed,token})
    setProgress('')
  }
  const database=useLegacyDatabase({run,clearError,setProgress,request})
  const fromDatabase=!!database.db
  const dbEntry=rows?.[0]?.fromDatabase&&rows[0].kind!=='客户'
  const resetPreview=()=>{discard();setRows(null);setPreview(null);setOffset(0);clearError()}
  const showPage=offset=>run(async()=>{
    if(preview?.token) {
      const page=await rpc('previewPage',{token:preview.token,offset})
      setPreview({...preview,rows:page.rows})
    }
    setOffset(offset)
  })
  useEffect(()=>{if(source) run(()=>request([source]))},[])
  useEffect(()=>{
    if(bulk||source) return
    let live=true
    call('automation.status').then(s=>{if(live)setAutoDue(!!s.quick)}).catch(e=>{if(live)setQuickError(e.message)})
    return ()=>{live=false}
  },[])
  const previewRows=async()=>{
    const tomorrow=new Date()
    tomorrow.setDate(tomorrow.getDate()+1)
    const next=autoDue?tomorrow.toLocaleDateString('sv-SE'):''
    const values={...defaults,due:defaults.due||next}
    const items=migration?await migrationRows(migration,setProgress):sheets.flatMap((s,i)=>classify(s,maps[i],values))
    for(const [index,changes] of Object.entries(edits.current)) Object.assign(items[index],changes)
    return request(items)
  }
  const configure=raw=>{
    const parsed=raw.map(s=>identify(s)).filter(x=>x.items.length)
    if(!parsed.length) throw Error('未找到记录，请检查文件和表头。')
    if(parsed.reduce((n,s)=>n+s.items.length,0)>100000) throw Error('请将客户资料拆分为每批 10 万行以内。')
    const chosen={}
    parsed.forEach((s,i)=>{
      const match=templates.data?.find(v=>v.name===JSON.stringify(s.headers))
      chosen[i]=match?JSON.parse(match.value):s.auto
      if(!match && s.headers.length) s.suggestion=suggestMapping(s,templates.data||[])
    })
    edits.current={};setMaps(chosen);setSheets(parsed);setRows(null);setPreview(null);setOffset(0)
  }
  const readFile=async f=>{
    if(!f.size) throw Error('文件没有内容，请重新选择。')
    if(f.size>64*1024*1024) throw Error('请选择 64 MB 以内的文件。')
    discard()
    setProgress('正在读取 '+f.name)
    try {
      if (/\.xls[xm]?$/i.test(f.name)){
        const size=768*1024
        for(let start=0;start<f.size;start+=size){
          const data=(await fileData(f.slice(start,start+size))).split(',')[1]
          await stage(start,{data,size:f.size})
        }
        const book=await rpc('excel',{name:f.name,token:staged.current})
        staged.current=''
        return {sheets:book.sheets,text:''}
      }
      const t=await f.text()
      return {sheets:[{name:f.name,rows:await parseText(t)}],text:t.length<256*1024?t:''}
    } finally {discard();setProgress('')}
  }
  const changeMigration=next=>{
    edits.current={};clearError();setMigration(next)
  }
  const readFiles=async files=>{
    if(!migration) {
      setSheets(null);setSaved('')
      const data=await readFile(files[0])
      configure(data.sheets);setText(data.text)
      return
    }
    const next=[...migration]
    let size=migration.reduce((n,s)=>n+s.items.length,0)
    for(const f of files) {
      const {sheets}=await readFile(f)
      for(const sheet of sheets) {
        const name=sheet.name===f.name?f.name:f.name+' / '+sheet.name
        const s=identify({...sheet,name},true)
        if(!s.items.length)continue
        if(!s.table)throw Error(name+' 未识别为旧 WS 或知客导出表，请检查表头。')
        size+=s.items.length
        if(size>5000)throw Error('迁移每批最多 5000 条，请拆分后导入。')
        if(s.table.startsWith('知客'))for(const row of s.items)row.cells=row.cells.map(x=>x==='—'?'':x)
        next.push(s)
      }
    }
    if(next.length===migration.length)throw Error('未找到记录，请检查文件和表头。')
    changeMigration(next)
  }
  const patch=(index,changes)=>run(async()=>{
    edits.current[index]={...edits.current[index],...changes}
    const next=rows.slice();next[index]={...next[index],...changes}
    setEdit(-1);await request(next)
  })
  const saveDraft=()=>run(async()=>{
    const raw=text.length<=262144?text:''
    const parsed=sheets.length?sheets:[identify({name:'粘贴内容',rows:await parseText(text)})]
    const parts=raw&&!sheets.length?[]:parsed
    const content={text:raw,defaults,autoDue,maps:sheets.length?maps:{0:parsed[0].auto},edits:edits.current,
      sheets:parts.map(({name,headers,items})=>({name,headers,count:items.length}))}
    const items=parts.flatMap(s=>s.items)
    discard()
    try {
      await stageRows(items,'正在保存草稿')
      const result=await rpc('draftWrite',{revision:version,token:staged.current,content})
      staged.current=''
      setDraftVersion(result.revision)
      setSaved('草稿已保存到当前工作区')
    } finally {discard();setProgress('')}
  })
  const loadDraft=()=>run(async()=>{
    const {revision}=await rpc('draftInfo')
    const read=async page=>JSON.parse((await rpc('draftRead',{revision,page})).json)
    const stored=await read(-1)
    const d=stored.content||stored
    const items=[]
    for(let i=0;i<stored.pages;i++) {
      setProgress('正在读取草稿 '+(i+1)+' / '+stored.pages)
      items.push(...await read(i))
    }
    let start=0
    const restored=(d.sheets||[]).map(({name,headers,count})=>{
      const slice=items.slice(start,start+count)
      start+=count
      return {name,headers,items:slice}
    })
    edits.current=d.edits||{}
    setText(d.text||'');setDefaults(d.defaults||{});setAutoDue(!!d.autoDue)
    setSheets(restored);setMaps(d.maps||{});setOffset(0);setDraftVersion(revision)
    setLoaded(x=>x+1);setProgress('');setSaved('已读取草稿，请重新预览')
  })
  const submit=()=>run(async()=>{
    setProgress('正在复验并写入 '+rows.length+' 行')
    if(backup && ready) await call('maintenance.backup')
    const {token,revision}=preview
    const result=await rpc(preview.mixed?'mixed.apply':'apply',token?{token,revision}:{rows,bulk,revision})
    staged.current=''
    const more=fromDatabase&&database.advance()
    if(more)resetPreview()
    await done(result,more)
  })
  const transfer=r=>{
    close()
    go(ledgers.includes(r.kind)?'business':'tasks',{tab:r.kind,importText:(r.headers?.join('\t')||'')+'\n'+r.raw})
  }
  return <Modal wide title={bulk?'批量修改 · '+selected.length+' 人':source?'复核原始行':migration?'旧项目迁移':'快速录入'} close={()=>{if(!busy) close()}}>
    {fromDatabase&&!database.db.info&&busy&&!rows&&<button class="link" onClick={database.release}>停止读取</button>}
    <div class={'crm-intake'+(dbEntry?' crm-db-preview':'')} inert={busy} onInput={()=>setSaved('')}>
      {busy && progress && <p role="status">{progress}…</p>}
      {bulk && !rows && <form onSubmit={e=>{
        e.preventDefault()
        const values=getValues(e)
        run(()=>request(selected.map(c=>({...identity(c),...values}))))
      }}>
        <p>批量操作只改变指定字段。报名和入金请单独登记业务。</p>
        <div class="form-grid">
          <label>修改项目<select value={field} onChange={e=>setField(e.target.value)}>
            {[...dictionaryKeys,'tags','hot','vip','vip_group','due'].map(k=><option value={k}>{title(k)}</option>)}
          </select></label>
          {field==='due'?<label>安排跟进日期<input type="date" required name="due"/></label>:<Input k={field} key={field}/>}
        </div>
        <div class="form-actions"><button class="btn primary" disabled={busy}>预览受影响名单</button></div>
      </form>}
      {fromDatabase&&!rows&&<LegacyDatabase state={database}/>}
      {!bulk && !source && !rows && !fromDatabase && <>
        <div class="toolbar">
          <input hidden ref={file} type="file" multiple={!!migration} accept=".csv,.tsv,.txt,.xls,.xlsx,.xlsm" onChange={e=>{
            const files=[...e.target.files];e.target.value='';if(files.length)run(()=>readFiles(files))
          }}/>
          <button class="btn" disabled={busy} onClick={()=>file.current.click()}><FileUp/>{migration?'添加导出文件':'选择文件'}</button>
          {migration&&!migration.length&&!demo&&!trial&&<button class="btn" onClick={()=>{setBackup(true);database.select()}}>
            <Vault/>读取旧资料库
          </button>}
          <button class="btn" onClick={()=>changeMigration(migration?null:[])}><Files/>{migration?'返回普通录入':'旧项目迁移'}</button>
          {!migration&&<>
          <button class="link" onClick={()=>run(()=>exportWorkbook('客户模板',Object.values(customerFields),[]))}>下载模板</button>
          <button class="link" onClick={()=>run(()=>exportWorkbook('混合表模板',Object.values(importFields),[]))}>混合表模板</button>
          <button class="link" disabled={(!text.trim()&&!sheets.length)||busy||version==null} onClick={saveDraft}>{version?'更新草稿':'保存草稿'}</button>
          {(version||error.includes('更新草稿')) && <button class="link" onClick={loadDraft}>读取草稿</button>}
          <ErrorMessage {...draft}/>
          {saved && <small>{saved}</small>}
          </>}
        </div>
        {migration?<div class="crm-migration">
          <p>可多选旧 WS 和知客的 Excel 或 CSV 导出表。每批最多 5000 条，含拆分后的业务。相同主档合并，姓名和号码需一致。</p>
          {!migration.length?<div class="crm-guide">
            <strong>WS Nexus</strong><span>直接选主档或业务表。台账自带主档，开户和关联入金可一起导入。</span>
            <strong>知客 6.1</strong><span>选择客户、VIP、跟进清单、已完成跟进、报名、跟票或入金明细。明细需能匹配本批或已有客户。</span>
          </div>:<>
            <div class="module-table"><table><thead><tr><th>文件和工作表</th><th>识别结果</th><th>行数</th><th>操作</th></tr></thead>
              <tbody>{migration.map((s,i)=><tr key={i}>
                <td class="crm-wrap">{s.name}</td><td>{s.table}
                  {s.table==='知客报名'&&<label>报名活动名称<input value={s.activity} placeholder="请补充本表的活动名称"
                    onInput={e=>changeMigration(migration.map(x=>x===s?{...x,activity:e.target.value}:x))}/></label>}
                </td><td>{s.items.length}</td>
                <td><button class="link" onClick={()=>changeMigration(migration.filter(x=>x!==s))}>移除</button></td>
              </tr>)}</tbody>
            </table></div>
            <p>汇总金额和客户自述不生成业务单。入金需重新核实，凭证只保留文件名。已完成跟进保留历史计划，不重复安排任务。</p>
            <div class="form-actions"><button class="btn primary" disabled={busy} onClick={()=>run(previewRows)}>预览迁移</button></div>
          </>}
        </div>:<>
        <textarea aria-label="原始资料" rows="5" placeholder={'粘贴姓名、手机号或表格，每行一位客户\n例如 李女士  +86 138 0000 0000'} value={text}
          onInput={e=>{edits.current={};setText(e.target.value);setSheets(null);setSaved('')}}/>
        <p>支持 Excel、CSV、TSV 和 TXT，文件最多 64 MB、10 万行，混合表最多 5000 行。同号只补空白。混合表请在类型列写明客户、跟进、任务或具体业务。</p>
        <label><input type="checkbox" checked={autoDue} onChange={e=>setAutoDue(e.target.checked)}/>未指定首跟进日期时，给新客户安排明天跟进</label>
        <ErrorMessage error={quickError}/>
        <details key={loaded}><summary>整批默认值 · 行内资料优先</summary>
          <div class="form-grid crm-filter">
            {[...dictionaryKeys,'created_day','note'].map(k=>
              <Input k={k} key={k} current={defaults[k]} onInput={e=>setDefaults({...defaults,[k]:e.target.value})}/>)}
            <label>首跟进日期<input type="date" value={defaults.due||''} onInput={e=>setDefaults({...defaults,due:e.target.value})}/></label>
          </div>
        </details>
        {sheets.map((s,i)=><details open key={i}>
          <summary>{s.name} · {s.items.length} 行{s.headers.length?'，核对列映射':'，无表头自动识别'}</summary>
          {legacyTable(s.headers)==='知客客户'&&<p>只导入客户资料。跟票、入金和入金金额为汇总，不生成业务单。最后跟进仅写入备注。</p>}
          {legacyTable(s.headers)==='知客清单'&&<p>热聊和跟进清单使用相同表头，无法确认热聊标记。跟进内容仅存入备注，不生成回访记录。</p>}
          {!!s.headers.length && <>
            {s.suggestion && <div class="toolbar">
              <span>相似表头建议　{s.suggestion.changes.join('、')}</span>
              <button class="link" onClick={()=>setMaps({...maps,[i]:s.suggestion.proposed})}>采用建议</button>
            </div>}
            <div class="form-grid crm-filter">{s.headers.map((h,j)=><label>{h||'第 '+(j+1)+' 列'}
              <select value={maps[i][j]} onChange={e=>{const map=[...maps[i]];map[j]=e.target.value;setMaps({...maps,[i]:map})}}>
                <option value="">忽略</option>{Object.entries(mappingFields).map(([k,v])=><option value={k}>{v}</option>)}
              </select></label>)}</div>
            <button class="link" onClick={()=>run(async()=>{
              await rpc('view',{kind:'mapping',name:JSON.stringify(s.headers),value:JSON.stringify(maps[i])})
              setSaved('已保存列映射');templates.retry()
            })}>记住这组表头</button>
          </>}
        </details>)}
        <div class="form-actions">
          {!sheets.length?<button class="btn primary" disabled={!text.trim()||busy} onClick={()=>run(async()=>configure([{name:'粘贴内容',rows:await parseText(text)}]))}>识别资料</button>:
            <button class="btn primary" disabled={busy} onClick={()=>run(previewRows)}>预览导入</button>}
        </div>
        </>}
      </>}
      {rows && <>
        {dbEntry&&<div class="crm-db-caption"><Vault/><div>
          <strong>{rows[0].sheet}</strong>
          <small>仅匹配同名同号的已有客户。{rows[0].kind==='入金'&&'入金需逐笔核实。'}{issues>0&&'请补齐主档或原单后再复核。'}</small>
        </div></div>}
        {fromDatabase&&!dbEntry&&<p>本批仅迁移客户主档。建档后，工作区内同号的待关联私聊可能自动关联，届时整批撤销会受限。建议保留写入前备份。</p>}
        {!fromDatabase&&!dbEntry&&preview?.mixed && <p class="attention">混合导入会同时写入已识别的客户和业务。请逐项核对类型和金额，入金仍需另行核实。</p>}
        {preview && <p>将写入 <strong>{ready}</strong> 条，跳过 {remaining} 条，{issues} 条待复核。</p>}
        <div class="module-table"><table><thead><tr><th>来源</th><th>客户</th><th>结果</th><th>说明</th><th>操作</th></tr></thead>
          <tbody>{rows.slice(offset,offset+50).map((r,i)=>{
            const n=i+offset,p=preview?.rows[preview.token?i:n]
            return <tr key={n}>
              <td class="crm-wrap">{dbEntry?'原编号 '+r.sourceId:<>{r.sheet} {r.fromDatabase?' · 原编号 '+r.sourceId:r.line||'#'+r.id}</>}<br/><small>{r.customerSourceId?'原客户 '+r.customerSourceId:bulk?'批量修改':r.kind||'客户'}</small></td>
              <td>{r.transferIssue&&r.fromDatabase?'需在旧库核对':p?.name||r.name||'未填写'}<br/><small>{r.phone}</small></td>
              <td><span class={'status'+(['异常','待分类'].includes(p?.status)?' attention':'')}>{p?.status||'核对中'}</span></td>
              <td class="crm-wrap">{r.legacy?<div class="crm-transfer">
                {dbEntry&&r.amount&&<strong>{r.currency} {r.amount}</strong>}
                {[p?.status!=='新增'&&r.title,p?.status!=='新增'&&r.day,p?.reason,r.result,
                  r.fromDatabase&&p?.status==='新增'&&[r.city,r.job,r.assistant,r.vip==='1'&&'VIP',r.hot==='1'&&'热聊'].filter(Boolean).join(' · '),
                  dbEntry&&[r.code,r.direction,r.quantity&&r.quantity+(r.unit||''),r.documents,r.missing,r.returned,r.source,r.owner,r.external&&'流水号 '+r.external,r.reason].filter(Boolean).join(' · '),
                  !dbEntry&&[r.currency,r.amount].filter(Boolean).join(' '),formatted(p?.changes)].filter(Boolean).join(' · ')}
                <small>{[r.reference!==r.sourceId&&r.reference,r.openingReference&&'关联开户 '+r.openingReference,r.openingTitle,r.openingDay,r.openingStatus,r.note].filter(Boolean).join(' · ')}</small>
              </div>:<>{[r.title,r.day,r.amount,r.currency,r.result,p?.reason,formatted(p?.changes)].filter(Boolean).join(' · ')} {!!p?.id && '#'+p.id}</>}
              </td>
              <td><div class="crm-inline">
                {!bulk && !dbEntry && !r.transferIssue && <button class="link" disabled={busy} onClick={()=>{setEdit(n);setEditKind(r.kind||'客户')}}>修正</button>}
                {!r.legacy && (ledgers.includes(r.kind)||r.kind==='跟进') && <button class="link" onClick={()=>transfer(r)}>转到{r.kind}</button>}
                {!source && !r.transferIssue && <button class="link" disabled={busy} onClick={()=>patch(n,{skip:!r.skip})}>{r.skip?'恢复':'跳过'}</button>}
              </div></td>
            </tr>
          })}</tbody></table></div>
        <Pager total={rows.length} offset={offset} onChange={showPage}/>
        {source && <p>原文　{source.raw}</p>}
        <div class="form-actions">
          {!source && <button class="btn" disabled={busy} onClick={resetPreview}>返回修改</button>}
          {fromDatabase&&database.last&&<label><input type="checkbox" checked={!!database.db.keep} onChange={e=>database.change({keep:e.currentTarget.checked})}/>写入后继续使用此文件</label>}
          {!source && ready>0 && <label><input type="checkbox" checked={backup} onChange={e=>setBackup(e.target.checked)}/>写入前备份工作区</label>}
          <button class="btn primary" disabled={busy||!preview||!(ready||(!bulk&&!source&&issues))} onClick={submit}>
            {busy?'处理中…':ready?'确认写入 '+ready+' 条':'保存待复核行'}</button>
        </div>
      </>}
      <ErrorMessage error={error}/>
      {edit>=0 && <Modal wide title="修正识别值" close={()=>setEdit(-1)}>
        <p>原文　{rows[edit].raw}</p>
        <form onSubmit={e=>{e.preventDefault();patch(edit,getValues(e))}}>
          <div class="form-grid">
            {!rows[edit].fromDatabase&&<label>类型<select name="kind" value={editKind} onChange={e=>setEditKind(e.target.value)}>{['客户',...mixedKinds,'业务'].map(t=><option>{t}</option>)}</select></label>}
            {(ledgers.includes(editKind)?Object.keys(businessFields).filter(k=>k!=='kind'):
              editKind==='跟进'?['name','phone','day','result','account']:editKind==='任务'?['name','phone','title','priority','owner']:keys)
              .map(k=><Input key={k} k={k} current={rows[edit][k]}/>)}
            {['客户','任务'].includes(editKind) && <label>{editKind==='客户'?'首跟进':'任务到期'}日期<input name="due" type="date" defaultValue={rows[edit].due}/></label>}
          </div>
          <div class="form-actions"><button class="btn primary">重新识别</button></div>
        </form>
      </Modal>}
    </div>
  </Modal>
}


function Audit({tab,active,revision,refresh,go,notify}) {
  const [offset,setOffset]=useState(0)
  const [action,setAction]=useState(null)
  const [batch,setBatch]=useState(0)
  const [mixed,setMixed]=useState(false)
  const [query,search]=useState('')
  const [duplicates,setDuplicates]=useState(false)
  const [source,setSource]=useState(null)
  const mode=batch?(duplicates?'重复号码':mixed?'混合明细':'明细'):tab
  const method=mode==='混合明细'?'mixed.details':'audit'
  const result=useData(method,{tab:mode,offset,batch,query},active,revision,query?160:0)
  const data=result.loading?null:result.data
  const {run,error,busy}=useAction()
  const close=()=>setAction(null)
  const headers={批次:['批次','操作','影响条数','操作时间','状态'],待复核:['批次','原始行','原因'],记录:['时间','客户','操作','详情'],
    重复号码:['工作表','行','号码','归属编号','写入时归属'],明细:['客户编号','姓名','手机号','写入版本'],混合明细:['来源','行或原编号','类型','姓名','手机号','名称','状态','原因']}
  const values=(r)=>mode==='批次'?[r.id,r.legacySource||r.verb,r.count,r.stamp,r.undone?'已撤销':'已保存']:
    mode==='记录'?[r.stamp,r.name,r.verb,changeLog(r.detail)]:
    mode==='混合明细'?[r.sheet,[r.sourceId||r.line,r.sourcePart,r.customerSourceId&&'原客户 '+r.customerSourceId].filter(Boolean).join(' · '),r.kind,r.name,r.phone,r.title,r.status,r.reason]:
    mode==='重复号码'?[r.sheet,r.line,r.phone,r.customer||'—',r.name||'待核实']:
    mode==='明细'?[r.id,r.name,r.phone,r.version]:[r.batch,JSON.parse(r.source).raw,r.reason]
  const exportAll=()=>run(async()=>{
    const all=[]
    for (let i=0;i<data.total;i+=50){
      const chunk=await rpc(method,{tab:mode,batch,offset:i,query})
      all.push(...chunk.rows.map(values))
    }
    exportCsv('客户'+mode,headers[mode],all)
  })
  return <>
    <div class="toolbar">
      {!!batch && <button class="btn" onClick={()=>{setBatch(0);setDuplicates(false);setOffset(0);search('')}}>返回批次记录</button>}
      {mode==='混合明细'&&<label class="find"><Search/><input type="search" aria-label="查找本批记录" placeholder="旧库编号、姓名或号码" maxLength={120}
        value={query} onInput={e=>{setOffset(0);search(e.currentTarget.value)}}/></label>}
      <strong>{batch?'批次 #'+batch+' · ':''}{data?.total||0} 条</strong>
      <button class="link" onClick={exportAll} disabled={!data?.total||busy}>导出{mode}</button>
    </div>
    <ErrorMessage {...result}/>
    {!action && <ErrorMessage error={error}/>}
    {data && (data.rows.length?<div class="module-table"><table><thead><tr>{headers[mode].map(h=><th>{h}</th>)}<th/></tr></thead>
      <tbody>{data.rows.map(r=><tr key={r.id}>
        {values(r).map(v=><td class="crm-wrap">{v}</td>)}
        <td><div class="crm-inline">
          {mode==='批次' && <><button class="link" onClick={()=>{setBatch(r.id);setMixed(r.verb==='混合导入');setOffset(0)}}>明细</button>
            {!!r.duplicates && <button class="link" onClick={()=>{setBatch(r.id);setDuplicates(true);setOffset(0)}}>重复号码</button>}
            {!r.undone && (r.verb==='私聊批量补空'?<small>请在智能补档中撤销</small>:
              <button class="link" onClick={()=>setAction(r)}><Undo/>撤销</button>)}</>}
          {mode==='待复核' && <><button class="link" onClick={()=>setSource({...JSON.parse(r.source),issueId:r.id})}>复核</button>
            <button class="link" onClick={()=>setAction(r)}>忽略</button></>}
          {(mode==='明细'||mode==='记录'||mode==='重复号码'&&!!r.customer) && <button class="link" onClick={()=>go('customers',{customerId:r.customer||r.id})}>客户档案</button>}
        </div></td>
      </tr>)}</tbody></table></div>:<Empty>没有{mode}记录</Empty>)}
    <Pager offset={offset} total={data?.total||0} onChange={setOffset}/>
    {action && <Modal title={tab==='批次'?'撤销批次 #'+action.id:'忽略这一行'} close={close}>
      <p>{action.verb==='清空回收站'?'在封存列表重新显示这一批档案。已恢复或重新封存的客户保持当前状态。':
        tab==='批次'?'恢复本次写入前的资料，导入新增的客户将封存。后续修改会阻止整批撤销。':'忽略后保留原始记录，不再列为待复核。'}</p>
      <ErrorMessage error={error}/>
      <div class="form-actions"><button disabled={busy} class="btn primary" onClick={()=>run(async()=>{
        await rpc(tab==='批次'?(action.verb==='混合导入'?'mixed.undo':'undo'):'ignore',tab==='批次'?{batch:action.id}:{id:action.id})
        close();await refresh()
      })}>{tab==='批次'?'确认撤销':'确认忽略'}</button></div>
    </Modal>}
    {source && <Intake source={source} close={()=>setSource(null)} done={async()=>{setSource(null);await refresh();notify('已处理这一行')}} go={go}/>}
  </>
}

function ClearArchive({close,refresh,notify}) {
  const preview=useData('clearPreview',{},true,0)
  const {run,busy,error}=useAction()
  const data=preview.data
  return <Modal title="清空回收站" close={()=>{if(!busy) close()}}>
    <ErrorMessage {...preview}/>
    {data && <>
      <p>将从封存列表收起 <strong>{data.count}</strong> 位客户，保留原档案、客户编号和全部关联记录。</p>
      {!!data.held && <p>另有 {data.held} 份永久删除申请未撤回，继续显示在封存列表。</p>}
      <dl class="crm-grid">{Object.entries(data.links).map(([label,count])=>
        <div key={label}><dt>{label}</dt><dd>{count} 条</dd></div>)}</dl>
      <p>操作前自动备份工作区。以后可在“资料治理 → 批次”查看明细或撤销本次清空。</p>
      <ErrorMessage error={error}/>
      <div class="form-actions">
        <button class="btn" disabled={busy} onClick={()=>close()}>取消</button>
        <button class="btn primary" disabled={!data.count||busy} onClick={()=>run(async()=>{
          const {batch}=await rpc('clear',{confirm:true,revision:data.revision})
          close(true);await refresh();notify('已备份并收起封存档案，可在批次 #'+batch+' 撤销')
        })}>{busy?'处理中…':'备份并清空'}</button>
      </div>
    </>}
  </Modal>
}

const defaultSort={sort:'id',asc:false}
function Directory({quality=false,...props}) {
  const {go,active,revision,refresh,notify,target}=props
  const [section,setSection]=useState(quality?'异常':'主档')
  const [filters,setFilters]=useState({})
  const [groupBy,setGrouping]=useState('')
  const [offset,setOffset]=useState(0)
  const [modal,setModal]=useState('')
  const [card,setCard]=useState(null)
  const resume=useRef(null)
  const [checked,setChecked]=useState({})
  const [peek,setPeek]=useState(0)
  const [sort,setSort]=useState(defaultSort)
  const filterButton=useRef(null)
  const [header,setHeader]=useState(true)
  const [manual,setManual]=useState(null)
  const [range,setRange]=useState('current')
  const [visibleOnly,setVisibleOnly]=useState(true)
  const [format,setFormat]=useState('xlsx')
  const table=useRef(null)
  const {run,busy,error,clearError}=useAction()
  const audit=['待复核','批次','记录'].includes(section)
  const args={...filters,section,groupBy,...sort}
  const result=useData('list',{...args,offset},active&&!audit,revision,filters.q?140:0)
  const {data}=result
  const layouts=useData('views',{kind:'columns'},active,0)
  const options=useData('options',{},active&&!!(modal||card||peek||section==='待复核'),revision)
  const layout=groupBy||filters.list?'分类':'客户'
  const cols=JSON.parse(layouts.data?.find(x=>x.name===layout)?.value||'null')||baseColumns
  const visible=Object.keys(cols).filter(k=>cols[k])
  if(section==='封存') visible.splice(2,0,'archive_reason')
  if(section==='异常') visible.splice(2,0,'issue')
  const counts=data?.counts||{}
  const selected=Object.values(checked)
  const rows=data?.rows||[]
  const onPage=rows.filter(c=>checked[c.id]).length
  const blocked=busy||result.loading||layouts.loading||!!result.error
  const partial=onPage>0&&onPage<rows.length
  const total=range==='selected'?selected.length:range==='all'?counts.主档:data?.total
  const scope=JSON.stringify([active,revision,offset,modal,card?.id,peek,args,visible,header,range,format,visibleOnly])
  const live=useRef(null)
  live.current={checked,scope}
  useEffect(()=>()=>{live.current=null},[])
  function verify(){
    if(!active||live.current?.checked!==checked||live.current.scope!==scope)
      throw Error('名单或操作范围已变更，已停止处理。请重新核对。')
  }
  const openFiles=()=>{
    clearError();setRange(selected.length?'selected':'current');setVisibleOnly(true);setModal('files')
  }
  const current=rows.find(c=>c.id===peek)
  const list=filters.list||0
  const filtered=Object.values(filters).filter(Boolean).length
  const criteria=[...filterKeys,'weekly'].filter(k=>filters[k])
  const order=sort.sort===defaultSort.sort?'':title(sort.sort)+' · '+(sort.asc?'升序':'降序')
  const reset=()=>{setOffset(0);setPeek(0);if(table.current) table.current.scrollTop=0}
  const change=(params)=>{setFilters(params);reset()}
  const removeCriterion=(button,key)=>{
    const next=button.nextElementSibling||button.previousElementSibling||filterButton.current
    next.focus()
    if(key) change({...filters,[key]:''})
    else {setSort(defaultSort);reset()}
  }
  const tab=t=>{setSection(t);setChecked({});clearError();reset();if(quality) setFilters({});else if(filters.weekly) setFilters({...filters,weekly:''})}
  const close=()=>setModal('')
  const select=(id,tab='资料')=>setCard({id,tab})
  useEffect(()=>{
    if(!target) return
    resume.current=null
    if (target.customerId) setCard({id:target.customerId,tab:target.taskId?'跟进':'资料',fromLink:true})
    if (target.tab==='新建客户') setModal('new')
    if (target.tab==='快速录入') setModal('intake')
    if (target.tab==='文件') openFiles()
    if (target.tab==='字典设置') setModal('dictionary')
    if ((quality?governanceTabs:sections).includes(target.tab)) {tab(target.tab);change({})}
    if(target.q!=null) change({q:target.q})
  },[target])
  useEffect(()=>{
    if(active && resume.current) {setCard(resume.current);resume.current=null}
  },[active])
  useEffect(()=>{
    if(active) props.focusCustomer?.(card?.id||current?.id||0)
  },[active,card?.id,current?.id])
  const check=(people,on)=>{
    if(blocked)return
    clearError()
    setChecked(previous=>{
      const next={...previous}
      for(const c of people) if(on) next[c.id]??=identity(c);else delete next[c.id]
      return next
    })
  }
  const after=async (r,more=false)=>{
    if(!more)close()
    setChecked({})
    await refresh()
    notify('批次 #'+r.batch+' 已写入 '+r.count+' 条'+(r.issues?'，另有 '+r.issues+' 条待复核':''))
  }
  const collect=async (params,expected)=>{
    if(!expected) throw Error('请先选择客户。')
    const found=await collectPages(offset=>{
      verify()
      return rpc('list',{...params,offset,limit:1000,export:true})
    },expected)
    verify()
    const seen=new Set(found.map(r=>r.id))
    if(seen.size!==expected||params.selection?.some(c=>!seen.has(c.id)))throw Error('名单不完整，请重新勾选。')
    return found
  }
  const saveFile=()=>run(async()=>{
    const chosen=range==='selected'
    const columns=chosen&&visibleOnly?visible:keys
    const allRows=await collect(chosen?{selection:selected,section,...sort}:range==='all'?sort:args,total)
    const headers=columns.map(title)
    const body=allRows.map(r=>columns.map(k=>display(r,k)??''))
    const filename=chosen?'勾选客户名单':'客户档案'
    if (format==='xlsx') {
      const {data}=await call('workbook.export',{headers,rows:body})
      verify()
      downloadWorkbook(filename,data)
    } else exportCsv(filename,headers,body)
    notify('已生成 '+total+' 行 '+format.toUpperCase()+' 文件')
    close()
  })
  const copy=(phones,single=null)=>run(async()=>{
    const selection=single?[identity(single)]:selected
    const found=await collect({selection,section,...sort},selection.length)
    const lines=single?[found[0].raw_phone]:phones?[...new Set(found.map(c=>c.phone).filter(Boolean))]:
      found.map(c=>visible.map(k=>clipboardCell(display(c,k),k==='phone')).join('\t'))
    if(!lines.length) throw Error('所选客户均未登记号码。')
    const n=lines.length
    const summary=' '+n+(phones?' 个号码':' 行 · '+visible.length+' 列')+
      (found.length>n?'，跳过 '+(found.length-n)+' 个空号或重复号码':'')
    if(!single&&header)lines.unshift(phones?'标准号码':visible.map(title).join('\t'))
    const text=lines.join('\r\n')
    try {await copyText(text);notify('已复制'+summary)}
    catch {verify();setManual({text,summary})}
  })
  function tableKey(e) {
    if(!(e.ctrlKey||e.metaKey)||e.altKey||e.shiftKey||blocked)return
    if(e.key.toLowerCase()==='a'){e.preventDefault();check(rows,true)}
    if(e.key.toLowerCase()==='c'&&selected.length&&!window.getSelection()?.toString()){
      e.preventDefault();copy(false)
    }
  }
  const summary=quality?'核对异常、恢复封存和追溯批次':data?counts.主档+' 位客户':''
  return <Options.Provider value={options.data||{}}><Page title={quality?'数据治理':'客户中心'} icon={quality?Shield:Contacts} class="crm" subtitle={summary}
    actions={quality?<button class="btn" onClick={()=>go('customers')}>客户名单</button>:<>
      <button class="link" onClick={()=>go('governance')}>资料治理</button>
      <button class="btn" disabled={busy} onClick={openFiles}><Files/>文件</button>
      <button class="btn" onClick={()=>setModal('intake')}><FileUp/>快速录入</button>
      <button class="btn primary" onClick={()=>setModal('new')}><UserPlus/>新建客户</button>
    </>}>
    {!quality && data && <div class="crm-summary">
      {[['fresh','本周新增'],['due','待跟进'],['member','当前在群']].map(([k,t])=>
        <button key={k} aria-pressed={filters[k]==='是'} onClick={()=>{tab('主档');change(filters[k]==='是'?{}:{[k]:'是'})}}>
          <span>{t}</span><strong>{counts[k]}</strong><ArrowUpRight/></button>)}
      <button onClick={()=>{tab('入金');change({weekly:'是'})}}>
        <span>本周核实入金</span><strong>{data.money.map(m=>m.currency+' '+(m.amount/100).toLocaleString('zh-CN',{minimumFractionDigits:2})).join(' · ')||'—'}</strong><ArrowUpRight/>
      </button>
    </div>}
    <Tabs items={quality?governanceTabs:sections.map(t=>[t,t,counts[t]||0])} value={section} onChange={tab}/>
    {audit?<Audit {...props} key={section} tab={section}/>:<>
      {quality && <p>{section==='封存'?'打开封存档案可以恢复客户，或核对与有效档案同号的客户后合并。':'检查缺失或异常号码、同号封存档案、重复 VIP 编号。打开档案核对来源后再修改。'}</p>}
      <div class="toolbar">
        <label class="find"><Search/><input type="search" aria-label="查找客户" placeholder="姓名、号码、城市或职业" value={filters.q||''} onInput={e=>change({...filters,q:e.target.value})}/></label>
        {section==='封存' && <button class="btn" disabled={!!filtered||!data?.total||result.loading} title={filtered?'请先清除筛选条件':''}
          onClick={()=>setModal('clear')}>清空回收站</button>}
        {!quality && <>
          <select aria-label="分类方式" value={groupBy} onChange={e=>{
            const key=e.target.value
            setGrouping(key);change({...filters,[groupBy]:'',list:0})
          }}>
            <option value="">分类视图</option>
            {['phase','channel','city','assistant','group_name'].map(k=><option value={k}>按{title(k)}</option>)}
            <option value="identity">身份标签</option>
          </select>
          <select aria-label="自定义名单" value={list} onChange={e=>change({...filters,list:+e.target.value})}>
            <option value="0">全部名单</option>
            {data?.lists.map(l=><option value={l.id}>{l.name} · {l.count}</option>)}
          </select>
          <button class="link" onClick={()=>setModal('category')}>管理名单</button>
          <button class="link" onClick={()=>setModal('dictionary')}>字典设置</button>
        </>}
        <button class="btn crm-filters" ref={filterButton} onClick={()=>setModal('filters')}><Sliders/>筛选与视图{filtered?' · '+filtered:''}</button>
        {!!filtered && <button class="link" onClick={()=>change({})}>清除条件</button>}
        <button class="icon" aria-label="显示列和宽度" title="列设置" onClick={()=>setModal('columns')}><TableIcon/></button>
        <small>{data?.total||0} 条</small>
        {(order||!!criteria.length) && <div class="crm-criteria" role="group" aria-label="当前筛选和排序">
          {order && <button class="crm-sort" aria-label={'恢复默认排序，当前按'+order} title={order+'，恢复默认排序'} onClick={e=>removeCriterion(e.currentTarget)}>
            <RotateCcw/><span>{order}</span>
          </button>}
          {criteria.map(k=><button key={k} aria-label={'移除筛选 '+title(k)+' '+filters[k]} title={'移除筛选 '+title(k)+' · '+filters[k]}
            onClick={e=>removeCriterion(e.currentTarget,k)}>
            <span>{title(k)} · {filters[k]}</span><X/>
          </button>)}
        </div>}
      </div>
      {groupBy && <div class="crm-groups">
        {groupBy==='identity'?['热聊','VIP'].map(t=><button class="btn" onClick={()=>tab(t)}>{t} · {counts[t]}</button>):
          data?.groups.map(g=><button class="btn" aria-pressed={filters[groupBy]===g.label} onClick={()=>change({...filters,[groupBy]:filters[groupBy]===g.label?'':g.label})}>
            {g.label} · {g.count}</button>)}
      </div>}
      {!!selected.length && <div class="toolbar crm-selection" aria-busy={busy}>
        <div role="status"><strong>已选 {selected.length} 人</strong>
          <small>{result.loading?'正在读取…':'本页 '+onPage+' 人'+(selected.length>onPage?' · 页外 '+(selected.length-onPage)+' 人':'')}</small>
        </div>
        <button class="link" disabled={blocked} title="复制标准号码，跳过空号和重复号码" onClick={()=>copy(true)}><Copy/>复制号码</button>
        <button class="link" disabled={blocked} title="按当前顺序复制可见列" onClick={()=>copy(false)}>复制选中行</button>
        <label><input type="checkbox" checked={header} disabled={busy} onChange={e=>setHeader(e.target.checked)}/>附表头</label>
        <button class="link" disabled={blocked} onClick={openFiles}>导出勾选</button>
        {!quality && <><button class="link" onClick={()=>setModal('category')}>加入或移出名单</button>
          <button class="link" onClick={()=>go('business',{tab:'报名',registration:selected.map(identity)})}>预览报名</button>
          <button class="link" onClick={()=>go('tasks',{tab:'待跟进',selection:selected.map(identity)})}>安排跟进</button>
          <button class="btn primary" onClick={()=>setModal('bulk')}>批量修改</button></>}
        <button class="link" disabled={busy} onClick={()=>{setChecked({});clearError();result.retry()}}>清空勾选</button>
      </div>}
      <ErrorMessage {...result}/>
      {!modal && <ErrorMessage error={error||layouts.error}/>}
      {!result.error && data && <div class={current?'module-split':''} aria-busy={result.loading} inert={result.loading}>
        <div>
          <div class="module-table crm-list" ref={table} onKeyDown={tableKey}>
            <table><thead><tr><th><input aria-label="选择本页" title="选择本页" type="checkbox" disabled={blocked||!rows.length}
              ref={node=>{if(node)node.indeterminate=partial}} checked={!result.loading&&!!rows.length&&onPage===rows.length} onChange={e=>check(rows,e.target.checked)}/></th>
              {visible.map(k=><th style={{minWidth:(cols[k]||160)+'px'}} key={k} aria-sort={sort.sort===k?(sort.asc?'ascending':'descending'):null}>
                {['phone','city','name','phase','rating','assistant','created_day'].includes(k)?
                  <button title={'按'+title(k)+(sort.sort===k&&sort.asc?'降序':'升序')} onClick={()=>{setSort({sort:k,asc:k!==sort.sort||!sort.asc});reset()}}>
                    {title(k)}{sort.sort===k?(sort.asc?<ArrowUp/>:<ArrowDown/>):<SortDirection/>}
                  </button>:title(k)}
              </th>)}<th>操作</th>
            </tr></thead>
            <tbody>{rows.map(c=>
              <tr key={c.id} aria-selected={!!checked[c.id]} class={peek===c.id?'crm-current':''} onClick={()=>setPeek(c.id)}>
                <td><input type="checkbox" aria-label={'勾选 '+c.name} title={'客户 #'+c.id+' · '+(c.raw_phone||'未登记号码')} disabled={blocked}
                  checked={!!checked[c.id]} onClick={e=>e.stopPropagation()} onChange={e=>check([c],e.target.checked)}/></td>
                {visible.map(k=><td key={k} style={{maxWidth:(cols[k]||160)+'px'}} title={String(display(c,k)??'')}>
                  {k==='name'?<button class="crm-name" data-color={c.color} onClick={()=>select(c.id)}>
                    <Avatar contact={{...c,avatar:avatarUrl(c.avatar)}}/><strong>{c.name}</strong></button>:
                    k==='issue'?<span class="attention">{c.issue}</span>:
                    k==='hot'||k==='vip'?(c[k]?<span class={'status'+(k==='hot'?' attention':'')}>{title(k)}</span>:'—'):
                      display(c,k)||'—'}
                </td>)}
                <td><div class="crm-inline">
                  <button class="link" onClick={()=>select(c.id)}>档案</button>
                  {!quality && <><button class="link" onClick={()=>select(c.id,'会话')}>私聊</button>
                    <button class="link" onClick={()=>go('tasks',{customerId:c.id})}>跟进</button></>}
                </div></td>
              </tr>)}</tbody>
            </table>
          </div>
          {!rows.length && <Empty>{!quality&&!counts.主档?'还没有客户，点击“新建客户”或“快速录入”。':filtered?'没有匹配项，请清除或调整筛选。':'这一分类暂时没有记录。'}</Empty>}
          <Pager total={data.total} offset={offset} onChange={n=>{setOffset(n);setPeek(0);table.current.scrollTop=0}}/>
        </div>
        {current && <aside class="module-side">
          <div class="crm-person">
            <Avatar contact={{...current,avatar:avatarUrl(current.avatar)}}/><strong>{current.name}</strong>
            <button class="icon" aria-label="关闭客户预览" onClick={()=>setPeek(0)}><X/></button>
          </div>
          <div class="toolbar">{current.raw_phone||'未登记号码'}
            {current.raw_phone && <button class="link" disabled={blocked} onClick={()=>copy(true,current)}><Copy/>复制号码</button>}</div>
          <dl class="crm-grid">{['job','city','channel','phase','assistant','owner','rating','business'].map(k=>
            <div><dt>{title(k)}</dt><dd>{display(current,k)||'—'}</dd></div>)}</dl>
          {!quality && <form class="crm-assign" key={current.id+'-'+current.version} onSubmit={e=>{
            e.preventDefault()
            const input=e.currentTarget.elements.assistant
            run(async()=>{
              try {await rpc('save',{...identity(current),assistant:input.value})}
              catch(e) {input.value=current.assistant;throw e}
              await refresh();notify('已更新客户助理')
            })
          }}>
            <Input k="assistant" current={current.assistant}/>
            <div class="toolbar"><button class="link" disabled={busy}>分配助理</button>
              <button type="button" class="link" onClick={()=>go('tasks',{customerId:current.id})}>登记或安排跟进</button></div>
          </form>}
          <button class="btn primary" onClick={()=>select(current.id)}>完整档案<ArrowUpRight/></button>
        </aside>}
      </div>}
    </>}
    {modal==='new' && <Edit close={close} done={async id=>{close();select(id);await refresh()}}/>}
    {modal==='dictionary' && <Dictionary close={close} options={options}/>}
    {modal==='clear' && <ClearArchive close={changed=>{if(changed){setChecked({});reset()}close()}} refresh={refresh} notify={notify}/>}
    {modal==='filters' && <Filters filters={filters} change={change} close={close}/>}
    {modal==='columns' && <Columns current={cols} kind={layout} done={layouts.retry} close={close}/>}
    {manual&&<ManualCopy {...manual} close={()=>setManual(null)}/>}
    {modal==='category' && <Category lists={data?.lists||[]} selected={selected} list={list} setList={list=>change({...filters,list})} refresh={refresh} notify={notify} close={close}/>}
    {['intake','bulk'].includes(modal) && <Intake demo={props.demo} selected={modal==='bulk'?selected:[]} close={close} done={after} go={go}/>}
    {modal==='files' && <Modal title="客户文件" close={()=>{if(!busy)close()}}>
      {!quality&&<div class="toolbar" inert={busy}>
        <button class="btn" onClick={()=>setModal('intake')}><FileUp/>导入客户或混合表</button>
        <button class="link" onClick={()=>run(()=>exportWorkbook('客户模板',Object.values(customerFields),[]))}>下载模板</button>
        <button class="link" onClick={()=>run(()=>exportWorkbook('混合表模板',Object.values(importFields),[]))}>混合表模板</button>
      </div>}
      <h3>导出客户档案</h3>
      <p>{list?'手工名单 · '+data?.lists.find(l=>l.id===list)?.name:groupBy?'按'+(groupBy==='identity'?'身份标签':title(groupBy))+'分类':'客户中心'} · {section}
        {groupBy&&filters[groupBy]?' · '+filters[groupBy]:''}。导入后按资料重新计算分类，手工名单需自行添加。</p>
      <div class="form-grid" inert={busy}>
        <label>导出范围<select aria-label="导出范围" value={range} onChange={e=>setRange(e.target.value)}>
          {selected.length>0&&<option value="selected">勾选名单 · {selected.length} 人</option>}
          {!quality&&<option value="current">当前筛选 · {data?.total||0} 人</option>}
          {!quality&&<option value="all">全部有效客户 · {counts.主档} 人</option>}
        </select></label>
        {range==='selected'&&<label>导出列<select aria-label="导出列" value={visibleOnly?'visible':'full'} onChange={e=>setVisibleOnly(e.target.value==='visible')}>
          <option value="visible">当前可见列 · {visible.length} 列</option><option value="full">全部档案字段</option>
        </select></label>}
        <label>文件类型<select aria-label="文件类型" value={format} onChange={e=>setFormat(e.target.value)}><option value="xlsx">Excel 工作簿</option><option value="csv">CSV 文件</option></select></label>
      </div>
      <p>{range==='selected'?'包含跨页及其他筛选中保留的勾选。':''}
        {range==='selected'&&visibleOnly?'仅导出当前可见列。':'将导出全部档案字段，包含隐藏列。'}文件为明文，请妥善保管。</p>
      <ErrorMessage error={error}/>
      <div class="form-actions"><button class="btn primary" disabled={blocked||!total} onClick={saveFile}>{busy?'正在生成…':'保存文件'}</button></div>
    </Modal>}
    {card && <CustomerCard key={card.id} {...props} id={card.id} close={()=>setCard(null)} select={select} quality={quality}
      initialTab={card.tab} fromLink={!!props.sourcePage&&card.fromLink} resume={(id,tab)=>{resume.current={...card,id,tab}}}/>}
  </Page></Options.Provider>
}

export function Customers(props) { return <Directory {...props}/> }
export function Governance(props) { return <Directory {...props} quality/> }
