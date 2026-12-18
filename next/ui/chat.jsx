import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'preact/hooks'
import { Radio, ArrowRight, ArrowDown, ArrowUpRight, Copy, Clipboard, Send, Check, ChevronDown, CircleAlert, Languages, List, Sliders, Star, Pin, Contacts, Notebook,
  Message as MessageIcon, Ellipsis, FileUp, Settings, Search, Undo, User, X, MapPin, Briefcase, TrendUp, Users } from './icons.js'
import { Badge } from './ui.jsx'
import { Avatar, dayLabel } from './overview.jsx'
import { call, trial } from './api.js'
import { avatarUrl, boxNames } from './data.js'
import { Modal, Pager, downloadFile } from './modules.jsx'
import { ChatReply, fileBase64, scanConversation } from './assistant.jsx'
import { Photo } from './customers.jsx'
import { readVcard } from './chat-contacts.js'
import { SeatHistory } from './seat-history.jsx'
import { SeatDirectory, SeatSend, SeatStatus, seatPending, submitSeat } from './seat-online.jsx'
import { EnableReplies, OnlineSend, sendOnce, useReplyTransfers } from './online-send.jsx'
import { useDevicePortraits, portraitThumbnail } from './device-portraits.jsx'
import SingleCheck from '~icons/ph/check-bold'
import DoubleCheck from '~icons/ph/checks-bold'
import Clock from '~icons/ph/clock'
import Paperclip from '~icons/ph/paperclip'
import Pencil from '~icons/ph/pencil-simple-line'
import ImageIcon from '~icons/ph/image-duotone'
import VideoIcon from '~icons/ph/video-camera-duotone'
import AudioIcon from '~icons/ph/waveform'
import DocumentIcon from '~icons/ph/file-text-duotone'
import { DeviceBook, bookScope } from './device-book.jsx'
import { DeviceImport, ActiveConnections } from './device.jsx'
import { DeviceContact } from './device-contact.jsx'
import { useDeviceHistory } from './device-history.jsx'
import { InlineTranslation, copyTranslation, useTranslationTasks } from './inline-translation.jsx'
import { WebSwitch, WebWorkbench } from './web-workbench.jsx'
import './chat.css'
import './web-workbench.css'

const fields = {job:[Briefcase,'职业'],city:[MapPin,'所在城市'],years:[TrendUp,'投资年限']}

async function portraitOf({id:customerId,threadId,account,version,unlinked,phone,portraitId}) {
  const {photo}=unlinked
    ? await call('workspace.waitingPortrait',{account,phone,portraitId})
    : await call('workspace.portrait',{threadId,customerId,account,version})
  return /^data:image\/(png|jpeg|webp|gif);base64,/.test(photo)?photo:''
}

const portraitKey=c=>c.unlinked?[c.account,c.phone,c.portraitId].join('/'):[c.account,c.threadId,c.id,c.version].join('/')
const waitingInitials=phone=><span class="avatar initials" aria-hidden="true">{phone.slice(-2)}</span>

// Cache only a small thumbnail for the lifetime of this exact row and profile version.
function RowPortrait({contact}) {
  const host=useRef()
  const [url,setUrl]=useState('')
  useEffect(()=>{
    let live=true
    const watcher=new IntersectionObserver(async entries=>{
      if(!entries.some(e=>e.isIntersecting))return
      watcher.disconnect()
      try{
        const photo=await portraitOf(contact)
        if(!live||!photo)return
        const thumb=await portraitThumbnail(photo)
        if(live)setUrl(thumb)
      }catch{ /* A changed profile or unreadable photo keeps the initials. */ }
    })
    watcher.observe(host.current)
    return ()=>{live=false;watcher.disconnect()}
  },[])
  return <div class="chat-thumbnail" ref={host}>{contact.unlinked&&!url?waitingInitials(contact.phone):<Avatar contact={{...contact,avatar:url}}/>}</div>
}

function ChatAvatar({contact,extra={},notify,label,thumbnail=false}) {
  const [portrait,setPortrait]=useState(null)
  const visible=contact.hasPhoto&&extra.photo?{...contact,avatar:extra.photo}:contact
  if(!visible.avatar&&!contact.hasPhoto)return <Avatar contact={visible}/>
  async function show(){
    try{
      const photo=await portraitOf(contact)
      const src=photo||contact.avatar
      if(!src)throw Error('头像已移除，请刷新会话。')
      setPortrait({src,version:contact.version,id:photo?contact.id:null})
    }catch(e){setPortrait(null);notify(e.message)}
  }
  return <>
    <button class="chat-portrait" aria-label={label} onClick={show}>
      {contact.hasPhoto&&(thumbnail||!extra.photo)?<RowPortrait key={portraitKey(contact)} contact={contact}/>:<Avatar contact={visible}/>}
    </button>
    {portrait&&portrait.version===contact.version&&<Photo title={contact.name+' · 助理 '+contact.account}
      src={portrait.src} id={portrait.id} alt={contact.unlinked?'待关联会话头像':'客户头像'} onReload={show} close={()=>setPortrait(null)}/>}
  </>
}

function Profile({contact, decide, busy, locate, close, go,extra,revision,notify}) {
  const {result,field,label,suggestion,evidenceTime,answer} = contact
  return <aside class="details">
    <header class="chat-bar"><h2>客户资料</h2>
      <button class="link" onClick={()=>go('customers',{customerId:contact.id})}>查看主档</button>
      <button class="icon" aria-label="关闭资料" onClick={close}><X/></button>
    </header>
    <div class="identity">
      <ChatAvatar {...{contact,extra,notify}} label="查看客户头像"/>
      <h2>{contact.name}</h2>
      {contact.group && <p><Users/>{contact.group}</p>}
    </div>
    <dl>{Object.entries(fields).map(([key,[Icon,name]])=>
      <div key={key}><dt><Icon/>{name}</dt><dd>{contact[key]||'未填写'}</dd></div>)}
      {extra.age&&<div><dt><User/>年龄</dt><dd>{extra.age}</dd></div>}
      {extra.investor&&<div><dt><TrendUp/>是否股民</dt><dd>{extra.investor}</dd></div>}
    </dl>
    {field && <section class="decision">
      {result ? <>
        <h3><Check/>{result==='accept' ? '已更新' : '已保留原值'}</h3>
        <p>{label} · {contact[field]||'未填写'}</p>
        {contact.canUndo===false ? <small>资料已有后续修改，无法撤销</small> :
          <button class="btn" disabled={busy} onClick={()=>decide('undo')}><Undo/>撤销核对</button>}
      </> : <>
        <h3><CircleAlert/>{label}待核对</h3>
        <div class="comparison">
          <div><small>当前资料</small>{contact[field]||'未填写'}</div><ArrowRight/>
          <div><small>客户提到</small>{suggestion}</div>
        </div>
        <button class="link source-link" onClick={locate} disabled={busy}>
          <span><MessageIcon/>定位原文 · {evidenceTime}</span>
          <q>{answer[0]}</q>
          {contact.evidenceChange&&<small>{changeLabel({change:contact.evidenceChange,preserved:true})}</small>}
        </button>
        <div class="actions">
          <button class="btn" disabled={busy} onClick={()=>decide('keep')}>保留原值</button>
          <button class="btn primary" disabled={busy||!!contact.evidenceChange} onClick={()=>decide('accept')}>确认更新</button>
        </div>
      </>}
    </section>}
    <CustomerLinks contact={contact} go={go} revision={revision} facts={extra.facts}/>
  </aside>
}

function CustomerLinks({contact:{threadId,id:customerId,phone,account},go,revision,facts}) {
  const [data,setData]=useState(null)
  const [error,setError]=useState('')
  useEffect(()=>{
    let live=true
    call('workspace.summary',{threadId,customerId,account}).then(result=>{
      if(live){setData(result);setError('')}
    }).catch(e=>{if(live){setData(null);setError(e.message)}})
    return ()=>{live=false}
  },[threadId,customerId,account,revision])
  const {profile,group,entry,task}=data||{}
  const link=(title,info,page,target)=><button aria-label={title} onClick={()=>go(page,{customerId,...target})}>
    <span>{title}<ArrowRight/></span><small>{info}</small>
  </button>
  return <section class="chat-summary">
    {link('客户中心',[phone,profile?.phase,profile?.rating,profile?.owner].filter(Boolean).join(' · ')||'查看完整档案','customers')}
    {facts>0&&link('核对补档建议',facts+' 项待核对 · 仅补客户主档空白','enrich',{threadId,account})}
    {error&&<small role="alert">{error}</small>}
    {data&&<>
      {group?link('最近群关系',group.name+' · '+(group.active?'在群':'已离群'),'groups',{groupId:group.id,tab:'members'}):
        <small>暂无已关联的群记录</small>}
      {link('业务记录',entry?[entry.kind,entry.title,entry.status].join(' · '):'暂无业务','business',entry&&{entryId:entry.id})}
      {link('跟进任务',task?[task.due||'未定日期',task.title].join(' · '):'暂无待跟进事项','tasks')}
    </>}
  </section>
}

const pageSize = 60

const lookups={contacts:'联系人',cards:'核对名片',drafts:'待处理草稿',copies:'冲突副本',messages:'消息',files:'附件',new:'新建会话'}

function Invitation() {
  const field=useRef()
  const [state,setState]=useState('')
  async function copy(){
    try{await navigator.clipboard.writeText(field.current.value);setState('已复制邀请文案。')}
    catch{field.current?.select();setState('无法访问剪贴板，请手动复制所选文字。')}
  }
  return <details class="chat-invite">
    <summary>邀请好友</summary>
    <small>仅复制文字，不会访问链接或发送邀请。</small>
    <input class="control" aria-label="邀请文案" readOnly ref={field} value="来 WhatsApp 和我聊天：https://www.whatsapp.com/download"/>
    <button class="link" onClick={copy}>复制邀请文案</button> <small role="status">{state}</small>
  </details>
}

function ContactCards({codes,seat,busy,open,error,warn,connections}) {
  const [account,select]=useState(codes.includes(seat)?seat:codes[0]||'')
  const [source,setSource]=useState(null)
  const device=connections?.rows.find(r=>r.role==='assistant'&&r.account===account)
  const scope=bookScope(device)
  const [reading,setReading]=useState(false)
  const [matches,setMatches]=useState(null)
  const [query,search]=useState('')
  const [kind,setKind]=useState('')
  const [offset,setOffset]=useState(0)
  const list=useRef()
  const reset=()=>{setOffset(0);search('');setKind('');warn('')}
  const receive=next=>{reset();setSource(next);setMatches(null)}
  useLayoutEffect(()=>{
    if(source?.scope&&source.scope!==scope)receive(null)
  },[scope,source])
  async function load(file){
    if(!file)return
    setReading(true);receive(null)
    try{
      const data=await readVcard(file)
      setSource({...data,filename:file.name})
    }catch(e){warn(e.message)}finally{setReading(false)}
  }
  useEffect(()=>{
    if(!source||!account)return
    let live=true
    const phones=[...new Set(source.rows.map(row=>row.phone).filter(Boolean))]
    call('workspace.cards',{account,phones}).then(rows=>{
      if(live)setMatches({account,source,data:new Map(rows.map(row=>[row.phone,row]))})
    }).catch(e=>{if(live)warn(e.message)})
    return ()=>{live=false}
  },[source,account])
  useLayoutEffect(()=>{if(list.current)list.current.scrollTop=0},[query,kind,account,offset,source])
  const data=matches?.source===source&&matches.account===account?matches.data:null
  const q=query.trim().toLowerCase()
  const rows=data&&source.rows.filter(row=>{
    const hit=data.get(row.phone)
    if(kind==='duplicate'&&row.count<2||kind==='single'&&row.count!==1||kind==='invalid'&&row.phone||
      kind==='linked'&&!hit||kind==='missing'&&(hit||!row.phone))return false
    return !q||[row.name,row.pushname,row.phone,row.raw,row.uid,hit?.name].some(value=>value?.toLowerCase().includes(q))
  })
  return <>
    {!source&&<small>按完整号码核对手机通讯录。核对不会改写客户、会话或独立号码，关闭后清空名片。</small>}
    <div class="chat-book-search">
      <select class="control" aria-label="名片所属助理" disabled={busy||reading} value={account}
        onChange={e=>{reset();select(e.currentTarget.value)}}>
        {codes.map(code=><option key={code} value={code}>助理 {code}</option>)}
      </select>
      {trial?<button class="btn" disabled={busy||reading} onClick={()=>load(new File([
        [['Vikram Rao','+1 (202) 555-0101'],['Vikram','+12025550101'],['小林','0961234567'],['未填写','']]
          .map(([name,tel])=>'BEGIN:VCARD\nVERSION:3.0\nFN:'+name+'\nTEL:'+tel+'\nEND:VCARD').join('\n')
      ],'示例联系人.vcf'))}>载入示例名片</button>:
      <label class="btn chat-card-input"><FileUp/>选择 VCF 文件<input type="file" aria-label="选择 VCF 文件" accept=".vcf,.vcard,text/vcard,text/x-vcard"
          disabled={busy||reading} onChange={e=>{const file=e.currentTarget.files[0];e.currentTarget.value='';load(file)}}/></label>}
      {!reading&&connections&&account&&<DeviceBook row={device} account={account} disabled={busy} receive={receive} warn={warn}/>}
      {source&&<>
        <button class="link" disabled={busy} onClick={()=>{warn('');setSource({...source})}}>重新核对</button>
        <button class="link" disabled={busy} onClick={()=>receive(null)}>清除结果</button>
      </>}
    </div>
    {!account&&<small>请先在账号管理添加普通助理。</small>}
    {!source&&!reading&&<small>{trial?'网页仅使用虚构名片。桌面工作区可选择手机导出的 VCF 文件。':'在手机通讯录中导出 vCard。最多 4 MiB、10,000 条号码，仅使用获准核对的名片。'}</small>}
    {source&&<div class="chat-book-info"><span>{source.filename} · {source.cards} 张名片</span>
      {data&&<span>匹配 {data.size} 位客户 · 显示 {rows.length} 条</span>}</div>}
    {source?.truncated&&<small role="status">本次通讯录超出读取上限，仅显示部分联系人。可在手机上分批导出 VCF 文件核对其余号码。</small>}
    {(reading||source&&account&&!data&&!error)&&<small role="status">正在核对名片…</small>}
    {data&&<>
      <div class="chat-book-search">
        <label class="find"><Search/><input type="search" aria-label="搜索名片" value={query} placeholder="姓名、号码或名片标识"
          onInput={e=>{search(e.currentTarget.value);setOffset(0)}}/></label>
        <select class="control" aria-label="名片核对结果" value={kind} onChange={e=>{setKind(e.currentTarget.value);setOffset(0)}}>
          <option value="">全部名片</option><option value="duplicate">重复号码</option><option value="single">无重复</option>
          <option value="linked">已匹配客户</option><option value="missing">未匹配客户</option><option value="invalid">号码需核对</option>
        </select>
      </div>
      <div class="chat-book-list book-cards" aria-live="polite" ref={list}>
        {!rows.length&&<p class="empty">没有匹配的名片</p>}
        {rows.slice(offset,offset+40).map((row,i)=>{
          const hit=data.get(row.phone)
          return <article key={offset+i}>
            <Avatar contact={row}/>
            <div>
              <div class="chat-book-title"><strong>{row.name}</strong>
                {row.count>1&&<span>重复 {row.count} 条</span>}
                <span class={hit?'book-linked':'book-missing'}>{hit?'已匹配客户':row.phone?'未匹配客户':'号码需核对'}</span>
              </div>
              {source.scope?<small><bdi>{row.phone}</bdi>{row.pushname&&row.pushname!==row.name&&' · 昵称 '+row.pushname}</small>:
                <small>原号 {row.raw||'未提供'}{row.phone&&' · 规范号码 '+row.phone}</small>}
              <small>名片 #{row.card}{row.uid&&' · '+row.uid}</small>
              {hit&&<small>#{hit.customerId} · {hit.name} · {hit.checkedPhone||'未人工核实'} · {hit.threadId?'会话 #'+hit.threadId:'该助理暂无会话'}</small>}
            </div>
            <div>{hit&&<>{(hit.threadId>0||source.scope)&&
              <button class="btn" disabled={busy} onClick={()=>open(hit)}>{hit.threadId?'打开会话':'新建会话'}</button>}
              <button class="link" disabled={busy} onClick={()=>open(hit,true)}>客户档案</button>
            </>}</div>
          </article>
        })}
      </div>
      <Pager offset={offset} limit={40} total={rows.length} onChange={setOffset}/>
    </>}
  </>
}


function Directory({accounts,seat,close,go,enter,connections,activeDraft}) {
  const codes=accounts.filter(a=>a.name.startsWith('助理 ')).map(a=>a.name.slice(3))
  const [filter,setFilter]=useState({view:'contacts',query:'',account:seat,offset:0})
  const [page,setPage]=useState(null)
  const [error,setError]=useState('')
  const [busy,setBusy]=useState(false)
  const [file,setFile]=useState(null)
  const [recipient,select]=useState(null)
  const {view,account,query,offset}=filter
  const creating=view==='new'
  const exact=creating&&filter.exact
  const history=view==='messages'||view==='files'
  const current=page?.filter===filter?page:null
  const results=useRef()
  const mounted=useRef(true)
  function change(patch){setFilter({...filter,offset:0,...patch})}
  useLayoutEffect(()=>{
    function discard(){mounted.current=false;setFile(null);select(null)}
    window.addEventListener('nexus-lock',discard)
    return ()=>{mounted.current=false;window.removeEventListener('nexus-lock',discard)}
  },[])
  useEffect(()=>{
    let live=true
    setError('')
    if(view==='cards')return
    results.current.scrollTop=0
    if(creating&&(!account||(exact&&!query.trim())))return
    const timer=setTimeout(()=>call('workspace.directory',filter).then(result=>{
      if(live)setPage({...result,filter})
    }).catch(e=>{if(live)setError(e.message)}),query?180:0)
    return ()=>{live=false;clearTimeout(timer)}
  },[filter])
  function selectView(next) {
    if(next===view)return
    if(next!=='contacts'&&next!=='new')setFile(null)
    setFilter({view:next,query:'',offset:0,account:next==='new'&&!codes.includes(account)?'':account})
  }
  function chooseFile(e){
    const item=e.currentTarget.files[0]
    e.currentTarget.value=''
    if(!item)return
    setFile(null);setError('')
    if(!item.size||item.size>8388608)return setError('请选择不超过 8 MiB 的非空文档。')
    if(!/\.(pdf|txt|xlsx)$/i.test(item.name))return setError('请选择 PDF、TXT 或 XLSX 文档。')
    setFile(item)
  }
  async function stage(){
    if(busy)return
    setBusy(true);setError('')
    try {
      const {threadId,customerId,account,version,phone,lastId,generation}=recipient
      const proof={customerId,account,version,phone,lastId,generation}
      const document={filename:file.name,data:await fileBase64(file)}
      if(!mounted.current)return
      if(threadId&&activeDraft.current?.threadId===threadId)await activeDraft.current.check()
      if(!mounted.current)return
      const target=threadId
        ? await call('workspace.attachDraft',{...proof,threadId,...document,expectedDraft:'',expectedFile:''})
        : await call('workspace.start',{...proof,document})
      if(mounted.current)enter({...recipient,threadId:threadId||target.threadId,withDocument:true})
    } catch(e){if(mounted.current)setError(e.message)}
    finally{if(mounted.current)setBusy(false)}
  }
  const cancel=()=>{if(!busy){select(null);setError('')}}
  async function open(row,profileOnly=false) {
    if(busy)return
    setBusy(true);setError('')
    try {
      const {threadId,account,customerId,version}=row
      if(view==='cards'){
        const [fresh]=await call('workspace.cards',{account,phones:[row.phone]})
        if(!mounted.current)return
        if(fresh?.customerId!==customerId||fresh.version!==version||fresh.threadId!==threadId)
          throw Error('客户资料或会话已变化，请重新核对名片。')
        if(profileOnly)return jump('customers',{customerId})
      }
      // Recheck the profile and seat before opening even if the app still has a cached snapshot.
      const result=threadId
        ? await call('workspace.snapshot',{threadId,account,limit:1,contactsOnly:true})
        : await call('workspace.start',{customerId,account,version})
      if(threadId&&(result.contacts[0]?.id!==customerId||result.contacts[0].version!==version))
        throw Error('客户资料或会话已变化，请刷新通讯录后重新核对。')
      if(mounted.current)enter({...row,threadId:threadId||result.threadId})
    } catch(e){if(mounted.current)setError(e.message)}
    finally{if(mounted.current)setBusy(false)}
  }
  const jump=(key,target)=>{close();go(key,target)}
  return <Modal title="助理通讯录" close={close} wide>
    <div class="chat-book">
      {recipient&&<Modal title="核对文档收件人" close={cancel}>
        <div class="chat-document-review">
          <div class="chat-book-title"><span>助理 {recipient.account}</span><ArrowRight/><strong>{recipient.name}</strong></div>
          <bdi>{recipient.phone} · #{recipient.customerId}</bdi>
          <div class="book-confirm"><FileUp/><div>{file.name}<small>{Math.ceil(file.size/1024)} KiB</small></div></div>
          <small>{trial?'仅使用合成资料，云端暂存草稿。':'只加入这个会话的空白草稿。发送前还需在私聊中确认。'}</small>
          {error&&<p role="alert">{error}</p>}
          <div class="form-actions">
            <button class="btn" disabled={busy} onClick={cancel}>重新选择</button>
            <button class="btn primary" disabled={busy} onClick={stage}>{busy?'正在保存…':'加入草稿并打开会话'}</button>
          </div>
        </div>
      </Modal>}
      <div class="chat-book-tabs">
        {Object.entries(lookups).map(([key,title])=><button class="link" key={key} aria-pressed={key===view}
          onClick={()=>selectView(key)} disabled={busy}>{title}</button>)}
      </div>
      {!recipient&&error&&<p role="alert">{error}</p>}
      {view==='cards'?<ContactCards {...{codes,seat:account,busy,open,error,warn:setError,connections}}/>:<>
      <div class="chat-book-search">
        <select class="control" aria-label="通讯录助理" value={account} disabled={busy} onChange={e=>change({account:e.currentTarget.value})}>
          <option value="">{creating?'请选择助理':'全部助理'}</option>
          {codes.map(code=><option key={code} value={code}>助理 {code}</option>)}
          {account&&!codes.includes(account)&&<option value={account}>助理 {account}（历史）</option>}
        </select>
        <label class="find"><Search/><input type="search" aria-label="查找通讯录" maxLength={240} value={query}
          disabled={busy} placeholder={exact?'含区号的完整号码':history?'原文、译文、文件名、来源编号、客户或号码':view==='drafts'?'草稿内容、文件名、客户或号码':'姓名、原始号码、群名或 #客户编号'}
          onInput={e=>change({query:e.currentTarget.value})}/></label>
        <button class="link" onClick={()=>change({offset})} disabled={busy}>刷新</button>
        {(creating||view==='contacts')&&<label class="btn chat-card-input" title="PDF、TXT 或 XLSX，最多 8 MiB"><FileUp/>{file?'更换文档':'选择文档'}
          <input type="file" aria-label="选择文档" accept=".pdf,.txt,.xlsx" disabled={busy} onChange={chooseFile}/>
        </label>}
      </div>
      {file&&<div class="book-confirm">
        <FileUp/><div><strong>{file.name}</strong><small>{Math.ceil(file.size/1024)} KiB · 请选择收件人，仅加入空白草稿</small></div>
        <button class="link" onClick={()=>setFile(null)}>移除文档</button>
      </div>}
      {creating?<div class="chat-book-filter">
        <label><input type="checkbox" checked={!!exact} onChange={e=>change({exact:e.currentTarget.checked})}/>按完整号码查找，包含已有会话</label>
      </div>:<div class="chat-book-filter">
        <label><input type="checkbox" checked={!!filter.shared} onChange={e=>change({shared:e.currentTarget.checked})}/>多助理同客</label>
        {history&&<>
          <label><input type="checkbox" checked={!!filter.star} onChange={e=>change({star:e.currentTarget.checked})}/>星标</label>
          <label><input type="checkbox" checked={!!filter.pin} onChange={e=>change({pin:e.currentTarget.checked})}/>置顶</label>
          <select class="control" aria-label="消息方向" value={filter.direction||''} onChange={e=>change({direction:e.currentTarget.value})}>
            <option value="">全部方向</option><option value="incoming">客户来信</option><option value="outgoing">助理回复</option>
          </select>
          <select class="control" aria-label="消息来源" value={filter.source||''} onChange={e=>change({source:e.currentTarget.value})}>
            <option value="">全部来源</option><option value="import">有来源记录</option><option value="local">无来源记录</option>
          </select>
          <input class="control" type="date" aria-label="开始日期" value={filter.from||''} onChange={e=>change({from:e.currentTarget.value})}/>
          至<input class="control" type="date" aria-label="截止日期" value={filter.to||''} onChange={e=>change({to:e.currentTarget.value})}/>
        </>}
      </div>}
      <div class="chat-book-info">
        <span>{exact?'核对带 + 和不带 + 的在档号码，不读取独立手机号登记':creating?'仅列出与该助理尚无会话的在档客户':history?'定位原文及上下文，保留未读状态':view==='copies'?'进入对应会话，点击“找回草稿副本”':view==='drafts'?'每份草稿仅供对应助理核对':'同一客户按助理分列'}{current?' · '+current.total+' 条':''}</span>
        <button class="link" disabled={busy} onClick={()=>jump('enrich',{tab:'pending',account})}>查看待关联的私聊<ArrowRight/></button>
      </div>
      <div ref={results} class="chat-book-list" aria-live="polite">
        {creating&&!account?<p class="empty">请选择助理，再从已有档案中选择客户。</p>:exact&&!query.trim()?<p class="empty">请输入含区号的完整号码。</p>:!current&&!error?<p class="empty">正在查找…</p>:
          current?.total===0?<p class="empty">{view==='drafts'?'暂无待处理的草稿':'没有匹配的记录'}</p>:null}
        {current?.rows.map(row=><article key={view==='copies'?row.external:row.threadId+'/'+row.customerId+'/'+row.messageId}>
          {row.threadId>0&&!history&&view!=='copies'?<ChatAvatar thumbnail key={row.account+'/'+row.version}
            contact={{...row,id:row.customerId,avatar:avatarUrl(row.avatar)}} label={'查看'+row.name+'的头像'} notify={setError}/>:
            <Avatar contact={{name:row.name,avatar:avatarUrl(row.avatar)}}/>}
          <div>
            <div class="chat-book-title"><strong>{row.name}</strong><span data-account={row.account}>助理 {row.account}</span>
              {row.readOnly&&<span>仅查看</span>}{row.accounts>1&&<span>{row.accounts} 位助理</span>}
              {row.hasDraft&&(view==='contacts'||file)&&<span>有草稿</span>}
              {file&&row.unread&&<span>有未读</span>}
            </div>
            <small>#{row.customerId} · {row.phone||'无号码'}{row.checkedPhone&&' · '+row.checkedPhone}
              {row.rawPhone&&row.rawPhone!==row.phone&&' · 原号 '+row.rawPhone}{row.group&&' · '+row.group}</small>
            {history&&<small>{row.stamp} · {row.outgoing?'回复':'来信'}{row.external&&' · '+row.external}</small>}
            {view==='copies'&&<small>{row.stamp}</small>}
            {row.filename&&<b><FileUp/>{row.filename}</b>}
            {row.text&&<p>{row.text}</p>}{row.translation&&<p>{row.translation}</p>}
          </div>
          <div>
            {file?<button class="btn" disabled={busy||row.readOnly||row.hasDraft||row.unread||!row.phone}
              onClick={()=>{setError('');select(row)}}>选为收件人</button>:<button class="btn" disabled={busy} onClick={()=>open(row)}>
              {creating&&!row.threadId?'建立会话':history?'定位原文':view==='drafts'?'核对草稿':'打开会话'}
            </button>}
            <button class="link" disabled={busy} onClick={()=>jump('customers',{customerId:row.customerId})}>客户档案</button>
          </div>
        </article>)}
      </div>
      {current&&<Pager limit={40} offset={offset} total={current.total} onChange={offset=>change({offset})}/>}
      {view==='contacts'&&<Invitation/>}
      </>}
    </div>
  </Modal>
}

const readReceipts = new Set(['已读','已播放','已有成员已读'])

function Receipt({delivery,compact=false}) {
  const read=readReceipts.has(delivery)
  const failed=delivery==='平台报告失败'
  const Icon=read||delivery==='已送达'||delivery==='已有成员收到'?DoubleCheck:
    delivery==='服务器已接收'?SingleCheck:failed?CircleAlert:
    delivery==='等待平台确认'||delivery==='已提交 · 待回执'?Clock:null
  if(compact&&!Icon)return null
  return <span class="chat-receipt" data-state={read?'read':failed?'failed':null} title={delivery}
    role={compact?'img':null} aria-label={compact?delivery:null}>
    {Icon&&<Icon/>}{!compact&&(delivery||'无平台回执')}
  </span>
}

function changeLabel({change,preserved}){
  if(!change)return ''
  return (change==='edit'?'已编辑':'已撤回')+(preserved?' · 保留证据原文':'')
}

function Preview({row,translated,peer='客户',draft=row.hasDraft}) {
  return <small title={translated?'原文：'+row.preview:row.preview}>
    {draft&&<b class="draft-label">草稿</b>}
    {row.outgoing?<>{row.change!=='revoke'&&<Receipt delivery={row.delivery} compact/>}我：</>:row.preview&&peer+'：'}
    {(row.preserved||row.change==='edit')&&changeLabel(row)+' · '}
    {translated||row.preview||(draft?'未发送':row.directoryOnly||!row.lastId&&row.last?'等待同步消息':'暂无消息')}
  </small>
}

const categories=['','进群','未进群','待关联','入金','开户','报名','跟票']
const pendingSize=50

function InboxTime({stamp}) {
  if(!stamp)return null
  const today=new Date(),date=new Date(stamp.slice(0,10)+'T12:00:00')
  let label=stamp.slice(11,16)
  if(date.toDateString()!==today.toDateString()){
    const sameYear=date.getFullYear()===today.getFullYear()
    today.setDate(today.getDate()-1)
    label=date.toDateString()===today.toDateString()?'昨天':stamp.slice(sameYear?5:2,10).replaceAll('-','/')
  }
  return <time title={stamp} dateTime={stamp.replace(' ','T')}>{label}</time>
}

// Each source has its own cursor. Advance only past rows actually shown.
async function inbox(params,base,[start,unlinked]) {
  const {category,query,account,unreadOnly,listId,draftOnly,replyOnly,pending}=params
  const waiting=category==='待关联'
  const linked=listId||replyOnly||pending||(category&&!waiting)
  const [threads,unmatched]=await Promise.all([
    waiting?{contacts:[],total:0}:!linked&&!unreadOnly&&!draftOnly&&!query&&!start&&!account?base:
      call('workspace.snapshot',{...params,offset:start,limit:pageSize,inboxPage:true}).then(data=>({
        more:data.more,contacts:data.contacts.map(c=>({...c,avatar:avatarUrl(c.avatar)}))
      })),
    linked||!(base.waitingCount||base.directoryOnlyCount)?null:call('assistant.coverage',{kind:'inbox',account,query,offset:unlinked,unreadOnly,draftOnly})
  ])
  const rows=[],queued=unmatched?.rows||[]
  let i=0,j=0
  while(rows.length<pageSize){
    const c=threads.contacts[i],p=queued[j]
    if(!c&&!p)break
    if(c&&(!p||c.pinned||c.last>=p.last)){rows.push(c);i++}
    else{
      rows.push({...p,unlinked:true,name:p.phone,outgoing:p.outgoingLast})
      if(++j===queued.length&&unlinked+j<unmatched.total)break
    }
  }
  const next=[start+i,unlinked+j]
  return {params,rows,next,more:threads.more||i<(threads.total??threads.contacts.length)||next[1]<unmatched?.total}
}

const allChats={query:'',category:'',kind:'',listId:0,draftOnly:false,onlyUnread:false,offset:0}

// Wait for the filtered page before acting on keys pressed during the debounce.
function useInboxKeys(ready){
  const input=useRef(),pending=useRef()
  function navigate(key,from){
    const rows=[...input.current.closest('.people').querySelectorAll('.person')]
    if(!rows.length)return
    const index=rows.indexOf(from)
    if(key==='Enter'){rows[0].focus();rows[0].click();return}
    if(key==='ArrowUp'&&index===0)return input.current.focus()
    const next=key==='Home'?0:key==='End'?-1:key==='ArrowDown'?index+1:index<0?-1:index-1
    rows.at(next)?.focus()
  }
  function move(e){
    if(e.isComposing||e.keyCode===229||e.ctrlKey||e.metaKey||e.altKey||e.shiftKey)return
    const field=e.target===input.current
    if(!field&&!e.target.matches('.person'))return
    if(!['ArrowDown','ArrowUp'].includes(e.key)&&!(field?e.key==='Enter':['Home','End'].includes(e.key)))return
    e.preventDefault()
    if(ready)navigate(e.key,e.target)
    else pending.current=e.key
  }
  useLayoutEffect(()=>{
    if(ready&&pending.current&&document.activeElement===input.current)navigate(pending.current,input.current)
    pending.current=null
  },[ready])
  const clear=()=>{pending.current=null}
  return {move,field:{ref:input,onBlur:clear,onInputCapture:clear,title:'↑ ↓ 选择会话，回车打开，Esc 清空'}}
}

function SyncSummary({account,connections,login,notify,go,expandScope}) {
  const [open,setOpen]=useState(false)
  const matches=r=>r.role==='assistant'&&(!account||r.account===account)
  const rows=connections.rows.filter(matches),errors=connections.errors.filter(matches)
  const attention=rows.some(r=>r.canRetryArchive||r.historySync==='unsupported')
  const paused=rows.some(r=>r.phase==='reconnecting'||r.archiveWaiting)
  const limited=rows.some(r=>r.archiveLimited)
  const history=rows.some(r=>r.historyQueued>0||['requested','accepted','retrying'].includes(r.historySync)||r.recovering)
  const label=errors.length?'有连接已停止':paused?'正在恢复连接':attention?'历史需核对':
    history?'正在同步历史':limited?'接收中 · 后台核对归档':!rows.length?'登录 WhatsApp':rows.length===1?'助理 '+rows[0].account+' 已连接':rows.length+' 个助理已连接'
  const added=rows.reduce((n,r)=>n+r.added+(r.transport==='device'||r.phase==='waiting'?0:r.linked+r.pending),0)
  const discovered=rows.reduce((n,r)=>n+(r.directoryCount||0),0)
  const count=!added&&discovered?discovered+' 个会话':'新增 '+added+' 条'
  const connect=()=>{setOpen(false);login()}
  return <>
    <button class="chat-sync" data-issue={!!errors.length||attention||paused}
      onClick={rows.length||errors.length?()=>setOpen(true):connect}>
      <Radio/><span>{label}</span><small>{rows.length?count:'同步私聊'}</small><ArrowRight/>
    </button>
    {open&&<Modal title="WhatsApp 同步状态" wide close={()=>setOpen(false)}>
      <ActiveConnections inChat connections={{rows,errors}} notify={notify} expandScope={item=>{setOpen(false);expandScope(item)}} go={(...args)=>{setOpen(false);go(...args)}}/>
      {!rows.length&&<p>当前没有在线助理。</p>}
      <div class="form-actions">
        {(!account||!rows.length)&&<button class="btn" onClick={connect}>登录 WhatsApp 并同步私聊</button>}
        <button class="btn primary" onClick={()=>setOpen(false)}>返回会话</button>
      </div>
    </Modal>}
  </>
}

function People({firstPage,pendingReplies,login,expandScope,connections,demo,target,contacts,total,unreadCount,waitingCount,directoryOnlyCount=0,person,openChat,unlinked,openWaiting,notify,accounts,go,choose,account,setAccount,directory,translate,translation,listView,refresh}) {
  const pane = useRef()
  // Remember only view controls for this unlocked tab. Re-read messages on return.
  const saved=listView.current.account===account?listView.current:{}
  const [view,setView]=useState(saved.view||allChats)
  const {query,category,kind,listId,draftOnly,onlyUnread,offset}=view
  const change=patch=>setView({...view,offset:0,...patch})
  const [lists,setLists]=useState([])
  const [filter,setFilter]=useState(!!saved.filter)
  const [matches,setMatches] = useState(null)
  const [menu,setMenu]=useState(null)
  const canPin=menu&&accounts.some(a=>a.name==='助理 '+menu.contact.account)
  const cursors=useRef(saved.cursors||[[0,0]])
  const restore=useRef(saved.top||0)
  // A newly connected assistant must not inherit a search or page that hides its messages.
  useLayoutEffect(()=>{
    if(target?.synced&&listView.current.target!==target){
      setView(allChats);setFilter(false);setMenu(null)
      cursors.current=[[0,0]];restore.current=0
    }
  },[target])
  const waiting=category==='待关联'
  const term=query.trim()
  const params=useMemo(()=>({query:/^\+?[\d ().-]+$/.test(term)&&/\d/.test(term)?term.replace(/[ ().-]/g,''):term,category,account,listId,draftOnly,unreadOnly:onlyUnread,
    replyOnly:kind==='reply',pending:kind==='review',page:offset}),[query,category,account,listId,draftOnly,onlyUnread,kind,offset])
  function selectCategory(value){
    change(value==='待关联'?{...allChats,category:value,query}:{category:value})
  }
  useEffect(()=>{
    if(person&&waiting&&!unlinked)selectCategory('')
  },[person])
  useEffect(()=>{
    if(filter||listId)call('assistant.lists').then(setLists).catch(e=>notify(e.message))
  },[filter,listId,contacts])
  useLayoutEffect(()=>{
    listView.current={target,account,view,filter,cursors:cursors.current,top:pane.current.scrollTop}
  },[target,account,view,filter])
  useEffect(()=>{
    let live=true
    const timer=setTimeout(()=>inbox(params,{contacts,total,waitingCount,directoryOnlyCount},cursors.current[offset]).then(result=>{
      if(!live)return
      if(offset&&!result.rows.length)return change({})
      setMatches(result)
    }).catch(e=>{if(live)setMatches({params,rows:[],error:e.message})}),query?160:0)
    return ()=>{live=false;clearTimeout(timer)}
  },[params,contacts,total,waitingCount,directoryOnlyCount])
  const result=matches?.params===params?matches:null
  useEffect(()=>{
    if(target?.synced&&target.account===account&&result?.rows.length&&view===allChats)firstPage()
  },[target,account,result])
  function actions(e,c) {
    if(c.unlinked)return
    e.preventDefault()
    const row=e.currentTarget.closest('.chat-person').querySelector('.person')
    row.focus({preventScroll:true})
    const rect=row.getBoundingClientRect()
    setMenu({contact:c,x:e.clientX||rect.left+12,y:e.clientY||rect.top+28})
  }
  async function pinRow() {
    const {threadId,account,id:customerId}=menu.contact
    setMenu(null)
    try {
      await call('assistant.message',{threadId,account,customerId,op:'pinThread'})
      await refresh()
    } catch(e) { notify(e.message) }
  }
  useLayoutEffect(()=>{
    if(!result)return
    pane.current.scrollTop=restore.current
    restore.current=0
  },[result?.params])
  const {field,move}=useInboxKeys(!!result)
  const portraits=useDevicePortraits(account,!demo&&connections?.rows,notify)
  return <aside class="people" ref={pane} onKeyDown={move} onScroll={e=>{listView.current.top=e.currentTarget.scrollTop}}>
    <div class="chat-filters-top">
    <header class="chat-bar"><button class="chat-switch" title="切换收件箱" onClick={choose}>会话<ChevronDown/></button>
      <button class="icon" title="助理通讯录 · 消息与附件" aria-label="助理通讯录" onClick={directory}><Users/></button>
      <button class="icon" title="筛选会话" aria-label="筛选会话" aria-pressed={!!account||!!kind||!!listId||draftOnly} onClick={()=>setFilter(!filter)}><Sliders/></button>
      <button class="link" aria-pressed={onlyUnread} onClick={()=>change({category:waiting?'':category,onlyUnread:!onlyUnread})}>{onlyUnread?'查看全部':'未读 '+unreadCount}</button>
    </header>
    {!trial&&!demo&&!!(contacts.length||waitingCount||directoryOnlyCount)&&<SyncSummary {...{account,connections,login,notify,go,expandScope}}/>}
    <label class="find"><Search/><input type="search" {...field} maxLength={240} aria-label="搜索会话"
      placeholder={waiting?'搜索号码':'搜索姓名、号码或群名'} value={query} onInput={e=>change({query:e.currentTarget.value})}/></label>
    <div class="chat-categories" role="group" aria-label="私聊分类">
      {categories.map(key=><button key={key} aria-pressed={category===key} onClick={()=>selectCategory(key)}
        title={key==='待关联'?waitingCount+' 条消息待关联'+(directoryOnlyCount?'，另有 '+directoryOnlyCount+' 个会话等待同步消息':''):null}>
        {key||'全部'}{key==='待关联'&&(waitingCount>0||directoryOnlyCount>0)&&<span aria-hidden="true"/>}
      </button>)}
    </div>
    </div>
    {(filter||account||kind||listId||draftOnly)&&<div class="chat-filter">
      <select class="control" aria-label="助理账号" value={account} onChange={e=>{change({});setAccount(e.currentTarget.value)}}>
        <option value="">所有助理</option>{accounts.filter(a=>a.name.startsWith('助理 ')).map(a=><option key={a.name} value={a.name.slice(3)}>{a.name}</option>)}
        {account&&!accounts.some(a=>a.name==='助理 '+account)&&<option value={account}>助理 {account}（历史）</option>}
      </select>
      {!waiting&&<>
      <select class="control" aria-label="会话类别" value={kind} onChange={e=>change({kind:e.currentTarget.value})}>
        <option value="">全部会话</option><option value="reply">待回复</option><option value="review">待核对</option>
      </select>
      <select class="control" aria-label="自定义名单" value={String(listId)} onChange={e=>change({listId:Number(e.currentTarget.value)})}>
        <option value="0">全部名单</option>{lists.map(x=><option key={x.id} value={x.id}>{x.name}</option>)}
      </select>
      <label><input type="checkbox" checked={draftOnly} onChange={e=>change({draftOnly:e.currentTarget.checked})}/>仅有草稿</label>
      {portraits.toggle}
      </>}
      <button class="link" onClick={()=>{setView(allChats);setAccount('');setFilter(false)}}>清除筛选</button>
    </div>}
    {result?.rows.map(c=>{
      const translated=translation&&!c.hasDraft&&c.previewTranslation
      const selected=c.unlinked?unlinked?.phone===c.phone&&unlinked.account===c.account:c.threadId===person
      const button=<button class="person" title={c.name+' · 助理 '+c.account} aria-current={selected?'true':null}
        aria-keyshortcuts={c.unlinked?null:'Shift+F10'} onContextMenu={e=>actions(e,c)}
        onKeyDown={e=>{if(!e.isComposing&&(e.key==='ContextMenu'||e.shiftKey&&e.key==='F10'))actions(e,c)}}
        onClick={()=>c.unlinked?openWaiting(c):openChat(c.threadId)}>
        {(c.unlinked?c.portraitId>0:c.hasPhoto)?<RowPortrait key={portraitKey(c)} contact={c}/>:c.unlinked?waitingInitials(c.phone):<Avatar contact={c}/>}
        <span>
          <span class="chat-row-title">
            {c.pinned&&<span class="chat-pin" role="img" aria-label="已置顶"><Pin/></span>}
            <strong>{c.name}</strong>
            {!account&&<b data-account={c.account}><span>助理 </span>{c.account}</b>}
            {!c.unlinked&&<InboxTime stamp={c.last}/>}
          </span>
          {pendingReplies.some(t=>t.account===c.account&&(t.threadId?t.threadId===c.threadId&&t.customerId===c.id:t.phone===c.phone))?
            <small class="chat-submitting"><Clock/>发送中…</small>:
            <Preview row={c} translated={translated} peer={c.unlinked?'对方':'客户'}/>}
          {!!c.unlinked&&<small class="chat-unlinked">待关联{c.waiting>0&&` · ${c.waiting} 条`}<InboxTime stamp={c.last}/></small>}
        </span>
        {c.unread && <i aria-label={'未读 '+(c.unreadMessages||1)}>{c.unreadMessages>1?(c.unreadMessages>99?'99+':c.unreadMessages):''}</i>}
      </button>
      return <div class="chat-person" key={c.unlinked?c.account+'/'+c.phone:c.threadId}>
        {c.unlinked?button:portraits.row(c,button)}
        {!c.unlinked&&<button class="icon chat-row-more" aria-haspopup="dialog" tabIndex={-1} aria-label={'会话操作 · '+c.name+' · 助理 '+c.account}
          title="会话操作 · Shift+F10" onClick={e=>actions(e,c)}><ChevronDown/></button>}
        {!c.hasDraft&&!!c.lastId&&c.preview&&c.change!=='revoke'&&<button class="icon chat-row-translate" data-translated={translated?'true':null} title={translated?'查看最新译文':'翻译最新消息'}
          aria-label={'翻译最新消息 · '+c.name+' · 助理 '+c.account}
          onClick={()=>translate({contact:c,messageId:c.lastId,latest:true})}><Languages/></button>}
      </div>
    })}
    {menu&&<div class="chat-row-menu" style={{'--menu-x':menu.x+'px','--menu-y':menu.y+'px'}}>
      <Modal title={menu.contact.name+' · 助理 '+menu.contact.account} close={()=>setMenu(null)}>
        {canPin&&<button class="row" autoFocus onClick={pinRow}><Pin/>{menu.contact.pinned?'取消置顶会话':'置顶会话'}</button>}
        <button class="row" autoFocus={!canPin} onClick={()=>{setMenu(null);openChat(menu.contact.threadId)}}><MessageIcon/>打开会话</button>
        <button class="row" onClick={()=>{setMenu(null);go('customers',{customerId:menu.contact.id})}}><Contacts/>客户档案</button>
      </Modal>
    </div>}
    {!result?.rows.length&&<p class="empty" role="status">{!result?'正在查找…':result.error||
      (query?'没有匹配的会话':onlyUnread?'没有未读会话':waiting?'暂无待关联的私聊':'暂无会话')}</p>}
    <footer>
      {offset>0 && <button class="link" onClick={()=>change({offset:offset-1})}>上一页</button>}
      {result?.more && <button class="link" onClick={()=>{cursors.current[offset+1]=result.next;change({offset:offset+1})}}>下一页</button>}
      <button class="link" onClick={()=>go('enrich',{tab:'import'})}>导入记录</button>
      <button class="link" onClick={()=>go('customers')}>所有客户<ArrowRight/></button>
    </footer>
  </aside>
}

function Suggestion({message, onSave, cancel, busy, replacing}) {
  const [field,setField] = useState('city')
  const [value,setValue] = useState('')
  return <form class="chat-suggest" onSubmit={e=>{
    e.preventDefault()
    if (value.trim()) onSave({messageId:message.id,expectedText:message.text,field,suggestion:value.trim()})
  }}>
    <p>根据这条来信创建核对项。{replacing?'创建后上一项将无法撤销。':''}</p>
    <label>资料项<select value={field} onChange={e=>setField(e.currentTarget.value)}>
      {Object.entries(fields).map(([key,[,label]])=><option key={key} value={key}>{label}</option>)}
    </select></label>
    <input aria-label="建议值" maxLength={120} placeholder="输入客户提到的内容" autoFocus value={value} onInput={e=>setValue(e.currentTarget.value)}/>
    <div class="actions">
      <button type="button" class="btn" onClick={cancel}>取消</button>
      <button class="btn primary" disabled={busy || !value.trim()}>加入核对</button>
    </div>
  </form>
}

const mediaTypes={
  image:['图片',ImageIcon],video:['视频',VideoIcon],audio:['音频',AudioIcon],document:['文档',DocumentIcon]
}
const previewMime={jpg:'image/jpeg',jpeg:'image/jpeg',png:'image/png',webp:'image/webp',wav:'audio/wav',mp3:'audio/mpeg',ogg:'audio/ogg',opus:'audio/ogg',m4a:'audio/mp4',mp4:'video/mp4',txt:'text/plain'}
const fileMime=name=>previewMime[name.split('.').pop().toLowerCase()]
function messageBody({text,filename}){
  const marker='[附件] '+filename
  if(!filename)return text
  if(text===marker||text==='[附件]')return ''
  return text.startsWith(marker+'\n')?text.slice(marker.length+1):text
}
function FileLabel({item:{filename,size},query}){
  const kind=fileMime(filename)?.split('/')[0]
  const [label,Icon]=mediaTypes[kind]||mediaTypes.document
  const ext=filename.split('.').pop().toUpperCase()
  return <span class="chat-file-label">
    <Icon/>
    <span>{highlight(filename,query)}<small>{label} · {ext}{!!size&&' · '+(size<1024?size+' B':Math.ceil(size/1024)+' KiB')}</small></span>
  </span>
}

function Message({message, keyword, translation, demo, suggest, menu,checked,multi,toggle,translate,task,notify,children}) {
  const {outgoing,time,change,preserved} = message
  if(change==='revoke'&&!preserved)return <div class={'message revoked'+(outgoing?' outgoing':'')}>
    <div><Undo/>消息已撤回</div><time>{time}</time>
  </div>
  const text=messageBody(message)
  const start = keyword ? text.indexOf(keyword) : -1
  return <div class={'message'+(outgoing?' outgoing':'')+(checked?' checked':'')} onContextMenu={e=>{e.preventDefault();menu()}}>
    {multi?<input type="checkbox" aria-label="选择消息" checked={checked} onChange={toggle}/>:
      <button class="icon bubble-tools" aria-label="消息操作" onClick={menu}><Ellipsis/></button>}
    <div>{start<0 ? text : <>{text.slice(0,start)}<mark>{keyword}</mark>{text.slice(start+keyword.length)}</>}
      {message.filename&&<button class="chat-attachment" aria-label="查看附件" title={'查看附件 · '+message.filename} onClick={menu}>
        <FileLabel item={message}/>
      </button>}
      {children}
      {translation && message.translation && <div class="translation">{message.translation}</div>}
    </div>
    {(message.star||message.pin||message.reaction||message.myReaction||message.peerReaction)&&<small class="chat-markers">
      {message.star&&<span role="img" aria-label="已星标" title="已星标"><Star/></span>}
      {message.pin&&<span><Pin/>置顶</span>}
      {message.reaction&&<span title="仅本机可见">本机 {message.reaction}</span>}
      {message.myReaction&&<span class="chat-react mine" role="img" aria-label={'我回应 '+message.myReaction}>我 {message.myReaction}</span>}
      {message.peerReaction&&<span class="chat-react" role="img" aria-label={'对方回应 '+message.peerReaction}>对方 {message.peerReaction}</span>}
    </small>}
    {(!outgoing || !demo || !message.translation || translate) && <time>
      {change&&<span class="chat-change">{changeLabel(message)}</span>}{time}
      {outgoing&&(!demo||message.delivery)&&<Receipt delivery={message.delivery}/>}
      {translate&&<button class="link" onClick={translate}>
        {task?.status==='处理失败'?'翻译失败 · 重试':task?'翻译 · '+task.status:message.translation?'修订译文':'翻译'}
      </button>}
      {translation&&message.translation&&<button class="link" onClick={()=>copyTranslation(message.translation,notify)}>复制译文</button>}
      {suggest && <button class="link" onClick={suggest}>标记资料</button>}
    </time>}
    {translate&&task?.error&&<small class="chat-translate-error" title={task.error}>{task.error}</small>}
  </div>
}

// A rejected local write can be retried from the unchanged composer. Successful writes are never replayed on refresh errors.
function useLocalWrite() {
  const [status,setStatus]=useState(null)
  async function save(write) {
    setStatus({pending:true})
    try { const result=await write();setStatus(null);return result }
    catch(e) {setStatus({error:e.message});return null}
  }
  function statusLine(retry) {
    if(!status)return null
    return <div class="chat-write" role="status">
      {status.pending?'正在保存…':<>
        <span>保存未确认，文字已保留。{status.error}</span>
        <button type="button" class="link" onClick={retry}>重试保存</button>
      </>}
    </div>
  }
  return {save,statusLine,error:status?.error,clear:()=>setStatus(null)}
}

const randomKey=()=>Array.from(crypto.getRandomValues(new Uint8Array(16)),n=>n.toString(16).padStart(2,'0')).join('')

function RecoveryCopies({recover,canRestore,restored,notify,version}) {
  const [count,setCount]=useState(0)
  const [page,setPage]=useState(null)
  const [confirm,setConfirm]=useState('')
  const [error,setError]=useState('')
  const [busy,setBusy]=useState(false)
  useEffect(()=>{
    let live=true
    recover('count').then(({total})=>{if(live)setCount(total)}).catch(e=>{if(live)notify(e.message)})
    return ()=>{live=false}
  },[version])
  async function open(offset=0){
    try{
      const result=await recover('list',{offset})
      setError('');setConfirm('');setCount(result.total)
      setPage(result.total?{...result,offset}:null)
    }catch(e){notify(e.message)}
  }
  async function apply(op,row){
    if(busy)return
    setBusy(true)
    try{
      const result=await recover(op,{text:row.text,recoveryKey:row.token})
      if(op==='restore'){
        restored(row.text,result.draftFile);setCount(count-1);setPage(null)
        notify('已找回草稿，未发送。')
      }else await open()
    }catch(e){setError(e.message)}
    finally{setBusy(false)}
  }
  if(!count)return null
  return <>
    <button type="button" class="link chat-recover" onClick={()=>open()}>找回草稿副本 · {count}</button>
    {page&&<Modal title="找回草稿副本" close={()=>setPage(null)}>
      <div class="as-form">
        <small>已有文字或附件时可手动复制文字。恢复副本前，请先处理当前草稿。</small>
        {error&&<p role="alert">{error}</p>}
        {page.rows.map(row=><section key={row.token}>
          {row.filename&&<small>含附件 · {row.filename}</small>}
          <label class="field">{row.stamp}<textarea readOnly value={row.text} aria-label="冲突草稿文字" onFocus={e=>e.currentTarget.select()}/></label>
          <div class="form-actions">
            <button type="button" disabled={busy} class="btn" onClick={()=>confirm===row.token?apply('discard',row):setConfirm(row.token)}>
              {confirm===row.token?'确认删除副本':'删除副本'}
            </button>
            <button type="button" disabled={busy||!canRestore} class="btn primary" onClick={()=>apply('restore',row)}>恢复到空白草稿</button>
          </div>
        </section>)}
        <Pager limit={10} offset={page.offset} total={count} onChange={open}/>
      </div>
    </Modal>}
  </>
}

// The first failed compare-and-set stores its text in the same transaction. During a conflict
// every later edit targets only that window's copy, including flushes before unmount and lock.
function useSharedDraft(write,notify,onRejected,refresh,identity,copyVersion) {
  const [draft,setDraft]=useState('')
  const [file,setFile]=useState(null)
  const [conflict,setConflict]=useState(null)
  const [compare,setCompare]=useState(false)
  const state=useRef({base:'',pending:null}).current
  if(!state.key)state.key=randomKey()
  const recover=(op,args)=>call('workspace.recovery',{...identity,op,...args})
  function discardOwn(text){
    const recoveryKey=state.key
    state.key=randomKey()
    if(text)recover('discard',{recoveryKey,text}).catch(e=>notify(e.message))
  }
  function setAttachment(next) {
    state.token=next?.token||''
    setFile(next)
  }
  function load(text,attachment=null) {
    clearTimeout(state.timer)
    state.base=text
    state.pending=null
    state.pendingReply=undefined
    state.conflicted=false
    setAttachment(attachment)
    setDraft(text)
    setConflict(null)
    setCompare(false)
  }
  function clearDelivered() {
    if(state.pending!==null||state.saving||state.conflicted||state.base!==draft||state.token!==(file?.token||''))return false
    load('')
    return true
  }
  function accepted(result,text) {
    if(result?.draftConflict) {
      state.conflicted=true
      if(text)state.copy=text
      setConflict(result)
      notify(text?'草稿已有改动，已保留本窗口的文字副本。':'草稿已有改动，请先核对。')
      return false
    }
    return !!result
  }
  function flush() {
    if(state.pending===null)return state.saving??(state.conflicted?Promise.resolve(false):undefined)
    clearTimeout(state.timer)
    const text=state.pending, expectedDraft=state.base
    state.pending=null
    if(state.conflicted){
      if(!text)return Promise.resolve(false)
      state.copy=text
      return recover('save',{text,recoveryKey:state.key}).then(()=>false).catch(e=>{
        if(state.pending===null&&state.conflicted)state.pending=text
        notify('副本未保存，请复制保留文字。'+e.message)
        return false
      })
    }
    state.base=text
    const saving=write({text,expectedDraft,expectedFile:state.token,recoveryKey:state.key,pendingReply:state.pendingReply}).then(result=>{
      if(!accepted(result,text))return false
      if(state.resolving){discardOwn(state.copy);state.copy='';state.resolving=false}
      refresh?.(!!text!==!!expectedDraft)
      return true
    }).catch(error=>{
      if(state.saving===saving)state.base=expectedDraft
      notify('草稿未保存。'+error.message)
      onRejected()
      return false
    }).finally(()=>{if(state.saving===saving)state.saving=null})
    state.saving=saving
    return saving
  }
  useLayoutEffect(()=>{
    window.addEventListener('nexus-lock',flush)
    window.addEventListener('pagehide',flush)
    return ()=>{
      window.removeEventListener('nexus-lock',flush)
      window.removeEventListener('pagehide',flush)
      flush()
    }
  },[])
  function type(text,pendingReply) {
    setDraft(text)
    clearTimeout(state.timer)
    if(state.pending===null)state.pendingReply=pendingReply
    state.pending=text
    state.timer=setTimeout(flush,350)
  }
  async function record(local,outgoing,submit) {
    if(outgoing && conflict!==null){setCompare(true);return}
    const saving=flush()
    if(outgoing && saving && !await saving)return
    const result=await local.save(()=>submit(state.base,state.token,state.key))
    if(!result)onRejected()
    if(!accepted(result,state.base))return
    if(outgoing)load(result.repeated?result.draft:'',result.draftFile)
    return result
  }
  const notice=conflict!==null && <div class="chat-write" role="status">
    草稿已有改动，本窗口的文字尚未保存到共享草稿。
    <button type="button" class="link" onClick={()=>setCompare(true)}>核对草稿</button>
  </div>
  const dialog=compare && <Modal title="核对回复草稿" close={()=>setCompare(false)}>
    <div class="as-form">
      <label class="field">已保存的草稿<textarea readOnly value={conflict.draft} placeholder="空白"/></label>
      <label class="field">本窗口的草稿<textarea readOnly value={draft} placeholder="空白"/></label>
      {(conflict.draftFile||file)&&<small>仅更换文字，附件以已保存的草稿为准。当前附件为 {conflict.draftFile?.filename||'无'}。</small>}
      <div class="form-actions">
        <button type="button" class="btn" onClick={()=>{
          discardOwn(state.copy);state.copy='';state.resolving=false;load(conflict.draft,conflict.draftFile)
        }}>采用已保存的草稿</button>
        <button type="button" class="btn primary" onClick={()=>{
          load(draft,conflict.draftFile);state.base=conflict.draft;state.pending=draft;state.resolving=true;flush()
        }}>用本窗口草稿覆盖</button>
      </div>
    </div>
  </Modal>
  // Long-lived draft callbacks must not retain a mounted vnode and its previous message list.
  const copies=()=>!conflict&&<RecoveryCopies version={copyVersion} recover={recover} canRestore={!draft&&!file&&!state.saving} notify={notify}
    restored={(text,file)=>{load(text,file);refresh?.(true)}}/>
  return {draft,type,flush,record,load,clearDelivered,notice,dialog,copies,file,setAttachment}
}

function ReadOnlyDraft({draft,incoming,deleted=false}) {
  return <div class="compose">
    <p role="status">{deleted?'账号已删除':'账号已停用或撤权'}，仅可查看历史。{(incoming || draft) && '下方文字仍可复制。'}</p>
    {incoming && <textarea aria-label="客户来信" value={incoming} readOnly/>}
    {draft && <textarea aria-label="回复草稿" value={draft} readOnly/>}
  </div>
}

function ReplyHandoff({item,request,save,saving,saveError,close}) {
  const [checked,setChecked]=useState(false)
  const [reviewed,setReviewed]=useState(false)
  const [copied,setCopied]=useState(false)
  const [download,setDownload]=useState(false)
  const [working,setWorking]=useState(false)
  const [error,setError]=useState('')
  const live=useRef(true)
  const field=useRef()
  useLayoutEffect(()=>()=>{live.current=false},[])
  const {proof,name,account,filename}=item
  const text=proof.expectedDraft.trim()
  const busy=working||saving
  async function take(attachment) {
    if(!checked||busy)return
    setWorking(true);setError('');setReviewed(false)
    try {
      const result=await request('handoff',{...proof,attachment})
      if(!live.current)return
      if(attachment){
        downloadFile(result.filename,Uint8Array.from(atob(result.data),ch=>ch.charCodeAt(0)),'application/octet-stream')
        setDownload(true)
      }else{
        try {await navigator.clipboard.writeText(result.text);setCopied(true)}
        catch{field.current?.select();setError('无法访问剪贴板，请手动复制所选文字。')}
      }
    } catch(e){setError(e.message);setChecked(false)}
    finally{setWorking(false)}
  }
  return <Modal title="核对单条回复" close={()=>{if(!busy)close()}}>
    <div class="as-form chat-handoff">
      <div class="chat-book-title"><strong>{name}</strong><span data-account={account}>助理 {account}</span></div>
      <bdi>{proof.phone}</bdi>
      {text&&<textarea rows="5" ref={field} aria-label="将复制的回复" readOnly value={text}/>}
      {filename&&<span><FileUp/> {filename}</span>}
      <label><input type="checkbox" disabled={busy} checked={checked}
        onChange={e=>{setChecked(e.currentTarget.checked);setReviewed(false)}}/>我已核对助理账号和收件号码</label>
      <div class="chat-plan">
        {text&&<button class="btn" disabled={!checked||busy} onClick={()=>take(false)}>{copied?'再次复制文字':'复制文字'}</button>}
        {filename&&<button class="btn" disabled={!checked||busy} onClick={()=>take(true)}>{download?'再次导出附件':'导出附件'}</button>}
      </div>
      <small role="status">{copied&&'文字已复制。'}{download&&'已请求下载，请检查文件。'}复制和下载会保留草稿，应用不会代发。</small>
      {error&&<p role="alert">{error}</p>}
      <label><input type="checkbox" checked={reviewed} disabled={!checked||busy}
        onChange={e=>setReviewed(e.currentTarget.checked)}/>我已在其他应用核对这条回复，可以记入会话并清空草稿</label>
      {saveError&&<p role="alert">保存未确认。{saveError}</p>}
      <div class="form-actions">
        <button class="btn" disabled={busy} onClick={close}>保留草稿</button>
        <button class="btn primary" disabled={!checked||!reviewed||busy} onClick={e=>save(e,proof)}>
          {saving?'保存中…':saveError?'重试记入会话':'记为人工核对'}
        </button>
      </div>
      <small>人工核对仅记录本次操作，无法确认平台送达或已读。</small>
    </div>
  </Modal>
}

// Only follow pane resizes when the reader was already at the latest message.
function usePinnedEnd(ref,enabled=true) {
  const bottom=useRef(true)
  useLayoutEffect(()=>{
    const pane=ref.current
    const measure=()=>{
      const distance=pane.scrollHeight-pane.scrollTop-pane.clientHeight
      bottom.current=distance<=4
      pane.classList.toggle('scrolled-away',distance>64)
    }
    const observer=new ResizeObserver(()=>{
      if(enabled&&bottom.current)pane.scrollTop=pane.scrollHeight
      else if(enabled)measure()
    })
    observer.observe(pane)
    pane.addEventListener('scroll',measure)
    return ()=>{observer.disconnect();pane.removeEventListener('scroll',measure)}
  },[enabled])
  return bottom
}

// Local incoming text stays in the unlocked tab, separate from shared outgoing drafts.
function useIncoming(notes,identity){
  const id=JSON.stringify(identity)
  const [note,setNote]=useState(()=>notes.get(id))
  const sender=note?.sender||''
  function setIncoming(text,author=sender){
    const next=text===null?null:{text,sender:author}
    if(next&&(text||author))notes.set(id,next)
    else if(notes.get(id)===note)notes.delete(id)
    setNote(next)
  }
  return {note,incoming:note?.text??null,sender,setIncoming}
}

function ReplyBar({message,name,disabled,locate,cancel}) {
  return <div class="chat-draft-attachment chat-quote" role="status">
    <button type="button" class="chat-quote-link" title="定位引用原文" aria-label="定位引用原文" aria-description={message.text} disabled={disabled} onClick={locate}>
      <Undo/><span><strong>回复{message.outgoing?'自己':name}</strong>　{message.text}</span>
    </button>
    <button class="icon" aria-label="取消在线引用" disabled={disabled} onClick={cancel}><X/></button>
    <small>引用保留到锁定或关闭工作台。</small>
  </div>
}

function Thread({contact, transfers, demo, connections, refresh, notify, go, openChat, setDrawer, setCollapsed, options={}, configure, panel, drawer,revision,onChatCustomer,jump,consumed,translate,applied,translation,setTranslation,activeDraft,notes,quotes}) {
  const {threadId, reviewId, version, unread} = contact
  const identity={threadId,account:contact.account,customerId:contact.id}
  const request=(action,args)=>call('workspace.'+action,{...identity,...args})
  const [tool,setTool]=useState(null)
  const local=useLocalWrite()
  const [extra,setExtra]=useState({})
  const [selectedIds,setMulti]=useState([])
  const historySearch=useRef({})
  const [restore,setRestore]=useState('')
  const [history,setHistory] = useState(null)
  // Selection belongs to the loaded history. Paging and receipt updates only merge rows.
  function replaceHistory(data,ids=[]){
    setHistory(data)
    if(quoted&&data.messages.some(m=>m.id===quoted.id&&!m.canQuote))setQuoted(null)
    setMulti(ids)
    setPreviewId(0)
  }
  const [failure,setFailure] = useState('')
  const tasks=useTranslationTasks(contact,extra.model&&!history?.readOnly&&extra.mode!=='关闭',revision,notify)
  useLayoutEffect(()=>{
    if(!history||applied?.threadId!==threadId||!applied.messageId)return
    const pane=scroller.current
    if(pane.scrollHeight-pane.scrollTop-pane.clientHeight<4)scroll.current='bottom'
    const update=m=>m.id===applied.messageId?{...m,translation:applied.value}:m
    setHistory({...history,messages:history.messages.map(update),evidence:history.evidence.map(update)})
  },[applied])
  const drafts=useSharedDraft(args=>request('draft',args),notify,load,changed=>{
    if(changed&&mounted.current)refresh().catch(e=>notify(e.message))
  },identity)
  const [fileOpen,setFileOpen]=useState(false)
  const [previewId,setPreviewId]=useState(0)
  const [quoted,setQuoted]=useState(null)
  const quoteSource=useRef()
  const picker=useRef()
  const editor=useRef()
  const {draft,flush}=drafts
  // The tab owns only a reference and the draft it belongs to. Reload the original on return.
  const quoteScope=generation=>JSON.stringify([contact.account,contact.id,contact.phone,generation])
  useLayoutEffect(()=>{
    if(!history)return
    const previous=quotes.get(threadId)
    if(!quoted&&!previous)return
    const scope=quoteScope(history.generation)
    if(!quoted||drafts.file||drafts.notice||history.readOnly||previous&&previous.scope!==scope){
      quotes.delete(threadId)
      if(quoted)setQuoted(null)
    }else quotes.set(threadId,{id:quoted.id,draft,scope})
  },[quoted,draft,drafts.file,!!drafts.notice,history?.generation,history?.readOnly,contact.phone])
  const draftTask=tasks[0]?.draft===draft?tasks[0]:null
  const {note,incoming,setIncoming}=useIncoming(notes,identity)
  const [selected,setSelected] = useState(null)
  const transfer=transfers.pending.find(t=>t.account===contact.account)
  const sending=!!transfer&&(transfer.threadId?transfer.threadId===threadId&&transfer.customerId===contact.id:transfer.phone===contact.phone)
  const [syncDraft,setSyncDraft]=useState(sending)
  const [working,setBusy] = useState(false)
  const busy=working||sending||syncDraft
  const [excerpt,setExcerpt] = useState(false)
  const messages = history && (excerpt ? history.evidence : history.messages)
  const multi=selectedIds.length?messages.filter(m=>selectedIds.includes(m.id)):[]
  const mounted = useRef(true)
  const scroller = useRef()
  const proof = useRef()
  const anchor = useRef()
  const operation = useRef()
  const readingPage = useRef(0)
  const scroll = useRef('bottom')
  const atBottom = usePinnedEnd(scroller,!history?.anchor&&!excerpt)
  const reading=useRef(null)
  const resizeStart=useRef(0)
  // An older message can have a larger id and the same timestamp as the latest arrival.
  const last=history?.lastId??history?.messages.at(-1)?.id
  const newer=!!history&&contact.lastId>(last||0)
  const updated=newer||history?.backfilled
  function latest() {
    run(async()=>{
      const data=await request('thread')
      scroll.current='bottom';setExcerpt(false);replaceHistory(data)
    })
  }
  const waiting = !history || busy || history.readOnly
  const device=!demo&&!trial&&contact.phone&&!history?.readOnly&&connections.rows.find(r=>
    r.role==='assistant'&&r.account===contact.account&&r.phone!==contact.phone&&(!r.peer||r.peer===contact.phone))
  const backfill=useDeviceHistory(device,{...identity,phone:contact.phone,version},contact.name,load)
  const pause=device?.phase==='reconnecting'?'正在重连':device?.archiveWaiting?'核对接收范围':''
  const connection=pause||(!device?'未连接':device.recovering?'正在补收':device.send?'已连接 · 可核对发送':'已连接 · 仅接收')
  const sendTicket=device?.send&&!pause?device.ticket+'/'+device.approval:''
  // The open thread can refresh before its inbox row. Require both to show the same recipient context.
  const canReview=!waiting&&!drafts.notice&&!failure&&!history.anchor&&!excerpt&&contact.lastId===last&&!unread&&!!contact.phone
  const replying=incoming===null
  const canAttach=replying&&canReview&&!drafts.file&&!quoted
  const draftLength=draft.trim().length
  const hasReply=replying&&!!(draftLength||drafts.file)
  const online=replying&&!demo&&!trial
  const tooLong=!!drafts.file&&draftLength>1024
  // An old pending send must still be reviewable, even if its caption predates the limit.
  const canPrepare=online&&!transfer&&hasReply&&canReview&&!pause&&(!tooLong||!!history.deliveryWarning)
  // The directory may target the open composer before its debounce timer has saved a change.
  useLayoutEffect(()=>{
    activeDraft.current={threadId,async check(){
      if(draft||quoted||drafts.file||drafts.notice||incoming!==null||busy||await flush()===false)
        throw Error('此会话还有草稿或正在编辑，请先回到会话核对。')
    }}
    return ()=>{activeDraft.current=null}
  })
  const replyProof=()=>({...identity,version,phone:contact.phone,lastId:contact.lastId,generation:history.generation,
    expectedDraft:draft,expectedFile:drafts.file?.token||''})
  useLayoutEffect(()=>{
    const item=tool?.handoff?.proof||(!busy&&!tool?.online?.outcome&&tool?.online?.proof)
    if(item&&tool.online?.preview&&tool.online.sendTicket!==sendTicket){
      setTool(null)
      if(!pause)notify('连接已变化，请重新核对发送。')
    }else if(item&&(drafts.notice||item.version!==version||item.lastId!==contact.lastId||item.account!==contact.account)){
      setTool(null)
      if(!drafts.notice)notify('客户或会话已变化，请重新核对。')
    }
  },[tool,busy,version,contact.lastId,contact.account,!!drafts.notice,sendTicket])
  useEffect(()=>{
    if(demo||trial||!history)return
    let current=true
    const ids=new Set(history.messages.concat(history.evidence).map(m=>m.id))
    if(quoted)ids.add(quoted.id)
    request('receipts',{ids:[...ids]}).then(({facts,deliveryWarning,pendingReply,receipts,latestInsert,changes=[],reactions=[],readOnly=history.readOnly,deleted=history.deleted})=>{
      if(!current)return
      if(readOnly&&!history.readOnly){
        setTool(null)
        setSelected(null)
        setQuoted(null)
      }
      setExtra(prev=>prev.facts===facts?prev:{...prev,facts})
      if(history.deliveryWarning&&!deliveryWarning&&!contact.hasDraft&&drafts.clearDelivered())setQuoted(null)
      const responses=new Map(reactions.map(m=>[m.id,m]))
      const updates=new Map(changes.map(m=>[m.id,m]))
      const stale=m=>updates.has(m.id)&&['text','change','preserved'].some(k=>updates.get(m.id)[k]!==m[k])
      if(quoted&&stale(quoted)){
        setQuoted(null)
        notify('原消息已变更，引用已取消。草稿已保留。')
      }
      if(tool?.items?.some(stale))setTool(null)
      if(changes.length){
        const revoked=id=>updates.get(id)?.change==='revoke'
        if(selected&&messages.some(m=>m.id===selected&&stale(m))){
          setSelected(null)
          notify('来信已变更，请核对后重新标记资料。')
        }
        if(selectedIds.some(revoked))setMulti(selectedIds.filter(id=>!revoked(id)))
      }
      function apply(m){
        if(receipts[m.id])m={...m,delivery:receipts[m.id]}
        if(responses.has(m.id))m={...m,...responses.get(m.id)}
        const update=updates.get(m.id)
        if(!update)return m
        const revoked=update.change==='revoke'
        return {...m,...update,canQuote:m.canQuote&&!revoked&&!update.preserved,
          ...revoked&&{myReaction:'',peerReaction:''},
          ...revoked&&!update.preserved&&{filename:'',star:false,pin:false,reaction:''}}
      }
      setHistory(h=>({...h,readOnly,deleted,deliveryWarning,pendingReply,backfilled:h.backfilled||latestInsert>h.latestInsert&&latestInsert!==contact.lastId,
        messages:h.messages.map(apply),evidence:h.evidence.map(apply)}))
    }).catch(e=>{if(current)notify(e.message)})
    return ()=>{current=false}
  },[revision])
  const canSuggest = !contact.field || contact.result
  const narrow = () => scroller.current.closest('.chat').clientWidth < 900
  const showProfile = () => narrow() ? setDrawer('show-profile') : setCollapsed(false)
  const close = () => { setDrawer(''); if(!narrow()) setCollapsed(true) }

  function type(text) {
    local.clear()
    operation.current=null
    if (incoming!==null) { setIncoming(text); return }
    setRestore('')
    drafts.type(text,history?.pendingReply)
  }
  useLayoutEffect(()=>()=>{mounted.current=false},[])
  useLayoutEffect(()=>{
    if(!history||failure)return
    onChatCustomer?.(contact.id)
    return ()=>onChatCustomer?.(0)
  },[!!history,!!failure,contact.id])

  async function load(anchor=0,select=false) {
    if(!mounted.current)return
    const index=++readingPage.current
    try {
      const [data,opts]=await Promise.all([request('thread',{anchor}),call('assistant.tools',identity)])
      const saved=!history&&quotes.get(threadId)
      let original
      if(saved&&!data.readOnly&&!data.draftFile&&saved.draft===data.draft&&saved.scope===quoteScope(data.generation)){
        const source=page=>page.messages.find(m=>m.id===saved.id)
        original=source(data)??await request('thread',{anchor:saved.id}).then(source,()=>null)
      }
      if (!mounted.current||index!==readingPage.current) return
      if(original?.canQuote)setQuoted(original)
      else if(saved)notify('草稿或原消息已变化，引用已取消。')
      setExtra(opts)
      if(!history||jump?.withDocument)drafts.load(data.draft,data.draftFile)
      if(anchor||jump?.withDocument){
        scroll.current=anchor?'anchor':'bottom';setExcerpt(false);setSelected(null)
      }
      replaceHistory(data,select?[anchor]:[])
      setFailure('')
    } catch (error) { if(index===readingPage.current)setFailure(error.message) }
  }
  useLayoutEffect(()=>{
    if(jump){
      consumed()
      if(jump.customerId!==contact.id||jump.account!==contact.account){setFailure('会话所属客户已变化，请重新查找。');return}
      load(jump.messageId)
    }else if(!history&&readingPage.current===0)load()
  },[jump])
  // Re-read the authoritative draft even if the operator left and reopened this
  // thread during delivery. Do not reset scroll position or overwrite another chat.
  useLayoutEffect(()=>{
    if(sending){setSyncDraft(true);return}
    if(!syncDraft)return
    let current=true
    request('thread').then(data=>{
      if(!current)return
      drafts.load(data.draft,data.draftFile)
      if(!quotes.has(threadId))setQuoted(null)
      setRestore('')
      operation.current=null
      if(history&&atBottom.current&&!history.anchor&&!excerpt){
        scroll.current='bottom'
        replaceHistory(data)
      }else if(history)setHistory(h=>({...h,deliveryWarning:data.deliveryWarning,pendingReply:data.pendingReply}))
    }).catch(e=>{if(current)setFailure(e.message)}).finally(()=>{if(current)setSyncDraft(false)})
    return ()=>{current=false}
  },[sending])
  // A connected device can interleave historical batches with live messages.
  const connected=!!device&&!pause
  const followDraft=connected||!drafts.file&&!quoted&&(!draft||newer&&!history.backfilled)
  const followLive=updated&&!working&&(!syncDraft||sending)&&!history.anchor&&followDraft&&replying&&!excerpt&&!tool&&!panel&&!previewId&&
    !drawer&&!fileOpen&&!multi.length&&!selected&&!backfill.active&&!failure&&!jump
  useLayoutEffect(()=>{
    if(!followLive)return
    const pane=scroller.current
    let live=true,loading=false
    async function follow(){
      if(loading||!atBottom.current||document.hidden)return
      loading=true
      try {
        const data=await request('thread')
        if(!live||!atBottom.current||document.hidden)return
        if(!connected&&draft&&data.latestInsert!==data.lastId)return
        scroll.current='bottom'
        replaceHistory(data)
      } catch(e){if(live)notify(e.message)}
      finally {loading=false}
    }
    follow()
    pane.addEventListener('scroll',follow)
    document.addEventListener('visibilitychange',follow)
    return ()=>{
      live=false
      pane.removeEventListener('scroll',follow)
      document.removeEventListener('visibilitychange',follow)
    }
  },[followLive,contact.lastId,!!draft,connected,quoted?.id])
  function markRead() {
    const pane=scroller.current
    if(!last||busy||updated||!unread||!pane?.clientHeight||tool||backfill.active||drawer||panel||excerpt||history.anchor||document.hidden||!document.hasFocus()||
        reading.current===history.latestInsert||pane.scrollTop+pane.clientHeight+4<pane.scrollHeight) return
    reading.current=history.latestInsert
    request('read',{lastId:last,latestInsert:history.latestInsert}).then(refresh).catch(e=>{reading.current=null;notify(e.message)})
  }
  useLayoutEffect(()=>{
    const el = scroller.current
    if (!history || !el) return
    if (scroll.current==='anchor') {
      anchor.current?.scrollIntoView({block:'center'})
      anchor.current?.focus({preventScroll:true})
    } else if (scroll.current==='proof') {
      proof.current?.scrollIntoView({block:'center'})
      proof.current?.focus({preventScroll:true})
    } else if (scroll.current==='bottom') el.scrollTop=el.scrollHeight
    else if (typeof scroll.current==='number') el.scrollTop=el.scrollHeight-scroll.current
    scroll.current=null
  },[history,excerpt])
  useEffect(()=>{
    if(!unread){reading.current=null;return}
    if(newer||busy)return
    markRead()
    window.addEventListener('focus',markRead)
    document.addEventListener('visibilitychange',markRead)
    return ()=>{
      window.removeEventListener('focus',markRead)
      document.removeEventListener('visibilitychange',markRead)
    }
  },[unread,history,excerpt,newer,busy,tool,backfill.active,panel,drawer])

  async function run(action) {
    if (busy) return
    setBusy(true)
    try { await action() }
    catch (error) { notify(error.message) }
    finally { setBusy(false) }
  }
  function moreHistory(forward) {
    run(async()=>{
      const page=await request('thread',forward?{after:history.messages.at(-1).id}:{before:history.messages[0].id})
      if (!mounted.current) return
      if(!forward)scroll.current=scroller.current.scrollHeight-scroller.current.scrollTop
      setHistory(h=>forward?{...h,hasNext:page.hasNext,messages:[...h.messages,...page.messages]}:
        {...h,hasMore:page.hasMore,messages:[...page.messages,...h.messages]})
    })
  }
  function locate() {
    setDrawer('')
    if (!proof.current) {
      scroll.current='proof'
      setExcerpt(true)
      return
    }
    proof.current.scrollIntoView({block:'center'})
    proof.current.focus({preventScroll:true})
  }
  function locateQuote(){
    const source=history.anchor===quoted.id?anchor.current:quoteSource.current
    if(!source)return load(quoted.id)
    source.scrollIntoView({block:'center'})
    source.focus({preventScroll:true})
  }
  function decide(result) {
    run(async()=>{
      await request('decide',{reviewId,version,result})
      await refresh()
    })
  }
  function suggest(values) {
    run(async()=>{
      await request('suggest',values)
      setSelected(null)
      if (mounted.current) replaceHistory(await request('thread'))
      await refresh()
      if (mounted.current) showProfile()
    })
  }
  async function attachDraft(file) {
    if(!canReview||await flush()===false)throw Error('请先核对最新会话和草稿。')
    if(!mounted.current)return
    const {draftFile}=await request('attachDraft',{...replyProof(),...file})
    if(!mounted.current)return
    drafts.setAttachment(draftFile)
    setTool(null)
    refresh().catch(()=>notify('附件已加入草稿，请稍后刷新列表。'))
  }
  function stageFiles(files) {
    if(trial||!files.length)return
    if(files.length!==1)return notify('每份草稿只能添加一个附件。')
    if(quoted)return notify('请先取消在线引用，再添加附件。')
    if(drafts.file)return notify('请先移除现有草稿附件。')
    if(!canAttach)return notify('请先回到最新会话的回复草稿。')
    const file=files[0]
    run(async()=>{
      notify('')
      await attachDraft(await attachmentData(file))
      editor.current?.focus()
    })
  }
  function removeAttachment() {
    run(async()=>{
      if(await flush()===false||!mounted.current)return
      await call('assistant.file',{...identity,draft:true,remove:true,expectedFile:drafts.file.token})
      drafts.setAttachment(null);setFileOpen(false);await refresh()
    })
  }
  function handoff() {
    run(async()=>{
      if(await flush()===false||!mounted.current)return
      const proof=replyProof()
      await request('handoff',proof)
      if(!mounted.current)return
      local.clear()
      setTool({handoff:{proof,name:contact.name,account:contact.account,filename:drafts.file?.filename}})
    })
  }
  function prepareOnline() {
    if(!canPrepare)return
    if(device&&!device.send){
      const {ticket,approval,account,phone}=device
      setTool({enable:{ticket,approval,account,phone,peer:contact.phone}})
      return
    }
    run(async()=>{
      if(await flush()===false||!mounted.current)return
      const proof={...replyProof(),quoteId:quoted?.id}
      const {available,reason,phone:sender}=await call('send.available',{account:proof.account,peer:proof.phone})
      const preview=available?await call('send.prepare',{...proof,allowReview:true}):null
      if(!mounted.current)return
      local.clear()
      setTool({online:{proof,preview,sender,reason,sendTicket}})
    })
  }
  function submitOnline(verified) {
    run(async()=>{
      const item=tool.online
      if(!item.preview.unconfirmedAt){
        try{
          await transfers.submit(item)
          if(mounted.current)setTool(null)
        }catch(e){
          if(mounted.current)setTool({online:{...item,outcome:e.message}})
        }
        return
      }
      const result=await sendOnce(item,verified).catch(e=>({error:e.message}))
      if(!mounted.current)return
      if(result.phase==='resolved'){
        if(verified==='sent')setQuoted(null)
        setTool(null);setRestore('');operation.current=null
        notify('已登记手机核对结果，没有发送消息。')
        try{
          const data=await request('thread')
          if(!mounted.current)return
          drafts.load(data.draft,data.draftFile)
          scroll.current='bottom';replaceHistory(data)
        }catch{setFailure('操作已完成，暂时无法刷新会话。')}
      }else{
        const outcome='核对结果未能保存。'
        setTool({online:{...item,outcome:outcome+(result.error||'')}})
      }
      await refresh()
    })
  }
  function send(e,proof) {
    e.preventDefault()
    if(quoted&&incoming===null)return prepareOnline()
    const outgoing = incoming===null
    const text = (incoming ?? draft).trim()
    if ((!text && !(outgoing&&drafts.file)) || waiting) return
    run(async()=>{
      const stored=await drafts.record(local,outgoing,(expectedDraft,expectedFile,recoveryKey)=>{
        if(!outgoing)return request('record',{text,outgoing,operation:note.key??=randomKey()})
        const payload={text,outgoing,expectedDraft,expectedFile,recoveryKey,...(proof&&{...proof,manual:true})}
        const signature=JSON.stringify(payload)
        if(operation.current?.signature!==signature)
          operation.current={signature,key:randomKey()}
        return request('record',{...payload,operation:operation.current.key})
      })
      if(!stored)return
      if(proof)setTool(null)
      operation.current=null
      if(stored.repeated)notify('上次已保存，未重复记录。')
      if(!outgoing)setIncoming(null)
      if (!mounted.current) return refresh()
      if (outgoing) setRestore('')
      scroll.current='bottom'
      setExcerpt(false)
      try {
        replaceHistory(await request('thread'))
        await refresh()
      } catch {setFailure('已保存，暂时无法刷新会话。')}
    })
  }
  function insert(text) {
    const updated=(incoming??draft)+((incoming??draft)?'\n':'')+text
    if(updated.length>16000) throw new Error('草稿不能超过 16000 字。')
    type(updated)
  }
  function openTranslation(message){
    run(async()=>{
      if(!message&&await flush()===false)throw Error('请先核对草稿。')
      if(!mounted.current)return
      setTool(null)
      const messageId=message?.id||0
      translate({contact,messageId,original:message?.text??draft,file:drafts.file?.token||'',task:message?tasks[messageId]:draftTask,
        replace(value){
          local.clear();operation.current=null
          setRestore({original:draft,value})
          drafts.load(value,drafts.file)
        }})
    })
  }
  async function afterChange(next,update) {
    if(!mounted.current)return
    if(next)setExtra({...next,photo:extra.photo})
    if(update==='metadata')return refresh()
    if(update){
      scroll.current=update==='bottom'||atBottom.current&&!updated&&!excerpt&&!history?.anchor?'bottom':null
      setExcerpt(false)
      replaceHistory(await request('thread'))
      await refresh()
    }
  }
  return <>
    <section class="chat-center" {...fileDrop(!trial&&canAttach,stageFiles)}>
      <header class="chat-bar">
        <button class="icon mobile-list" aria-label="会话列表" onClick={()=>setDrawer('list')}><List/></button>
        <ChatAvatar {...{contact,extra,notify}} label="查看会话头像"/>
        <div class="chat-peer">
          <div><h2 title={contact.name}>{contact.name}</h2><Badge class="sender" data-account={contact.account}>助理 {contact.account}</Badge></div>
          {!demo&&!trial&&!history?.readOnly&&<button type="button" class="chat-connection"
            data-live={!!device&&!pause} data-paused={!!pause}
            title={'助理 '+contact.account+' · '+connection+'，打开账号管理'}
            onClick={()=>go('accounts',{role:'assistant',tab:'accounts',code:contact.account})}>
            {connection}{device&&<span>{device.transport==='device'?'设备直连':device.liveStatus==='live'?'WAHA 实时':'WAHA 定时'}</span>}
          </button>}
        </div>
        <button class="icon chat-find" title="查找当前会话 · Ctrl+F" aria-keyshortcuts="Control+F Meta+F" aria-label="查找当前会话" disabled={!history||busy}
          onClick={()=>setTool({tab:'history'})}><Search/></button>
        <button class="icon chat-tools" title="会话工具" aria-label="会话工具" disabled={!history||busy} onClick={()=>setTool({})}><Ellipsis/></button>
        <button class="icon profile-toggle" onClick={showProfile} aria-label="客户资料"><User/></button>
      </header>
      {!!multi.length&&<div class="chat-selection"><span>已选 {multi.length} 条</span>
        <button class="link" onClick={()=>setTool({items:multi})}>批量操作</button>
        <button class="link" onClick={()=>setMulti([])}>取消</button></div>}
      <div class="messages" ref={scroller} onScroll={markRead}>
        {failure && <button class="btn" onClick={()=>load()}>{failure} 查看最新消息</button>}
        {excerpt ? <button class="link older" onClick={()=>{scroll.current='bottom';setExcerpt(false)}}>返回最新消息</button> :
          history?.hasMore ? <button class="link older" disabled={busy} onClick={()=>moreHistory(false)}>更早的消息</button>:
          backfill.start&&<button class="link older" disabled={waiting} onClick={backfill.start}>从手机补收</button>}
        {messages?.map((message,i)=>{
          const evidence = message.evidence && !message.outgoing
          const located=!excerpt&&history.anchor===message.id
          const source=message.id===quoted?.id
          return <div key={message.id} ref={located?anchor:source?quoteSource:null} class={located?'chat-anchor':source?'chat-source':null} tabIndex={located||source?-1:null}>
            {message.day!==messages[i-1]?.day && <div class="date-rule">{dayLabel(message.day)}</div>}
            <div ref={evidence?proof:null} class={evidence?'evidence':''} tabIndex={evidence?-1:null}>
              <Message message={message} demo={demo} translation={translation} keyword={evidence && contact.keyword}
                notify={notify} task={tasks[message.id]} translate={!waiting&&!multi.length&&!message.filename&&message.text?()=>openTranslation(message):null}
                menu={()=>setTool({items:[message]})} checked={selectedIds.includes(message.id)} multi={!!multi.length}
                toggle={()=>setMulti(selectedIds.includes(message.id)?selectedIds.filter(id=>id!==message.id):[...selectedIds,message.id])}
                suggest={!history.readOnly && !message.outgoing && !message.preserved && canSuggest ? ()=>setSelected(message.id) : null}>
                {!multi.length&&message.filename&&fileMime(message.filename)&&<>
                  <button class="link chat-inline" aria-expanded={previewId===message.id}
                    onClick={()=>setPreviewId(previewId===message.id?0:message.id)}>
                    <ChevronDown/>{previewId===message.id?'收起预览':'就地预览'}
                  </button>
                  {previewId===message.id&&<Attachment {...identity} id={message.id} inline/>}
                </>}
              </Message>
            </div>
            {selected===message.id && <Suggestion message={message} replacing={!!contact.result}
              onSave={suggest} busy={busy} cancel={()=>setSelected(null)}/>}
          </div>
        })}
        {!excerpt&&history?.hasNext&&<button class="link older" disabled={busy} onClick={()=>moreHistory(true)}>较新的消息</button>}
        {messages?.length===0 && <p class="empty">{device?'此会话暂未收到消息记录，可以先发送消息。':'还没有消息。可记录客户来信或助理回复。'}</p>}
        {!canSuggest && <button class="link review-mobile" onClick={showProfile}><CircleAlert/>{contact.label}待核对<ArrowRight/></button>}
      </div>
      {!updated&&!excerpt&&!history?.anchor&&<div class="chat-jump">
        <button class="icon" aria-label="回到底部" title="回到底部" onClick={()=>{scroller.current.scrollTop=scroller.current.scrollHeight}}><ArrowDown/></button>
      </div>}
      {backfill.link}
      {!excerpt&&(updated||!!history?.anchor)&&<button class="link chat-latest" disabled={busy} onClick={latest} aria-live="polite">
        <ArrowDown/>{newer?'有新消息 · 查看最新':history.anchor?'当前为历史上下文 · 返回最新消息':'已补收历史消息，刷新会话'}
        {newer&&unread&&<span>{contact.unreadMessages||1} 条未读</span>}
      </button>}
      {quoted&&replying&&<ReplyBar message={quoted} name={contact.name} disabled={waiting} locate={locateQuote}
        cancel={()=>{setQuoted(null);editor.current?.focus()}}/>}
      {replying&&drafts.file&&<div class="chat-draft-attachment">
        <button class="link chat-pending-file" title={drafts.file.filename} onClick={()=>setFileOpen(true)}>
          <Paperclip/>草稿附件 · <span>{drafts.file.filename}</span>
        </button>
        {!history?.readOnly&&<button class="icon" disabled={waiting||!!drafts.notice} aria-label="移除草稿附件"
          title="移除草稿附件" onClick={removeAttachment}><X/></button>}
        {online&&<small class={tooLong?'attention':''} role="status">附言 {draftLength} / 1024
          {tooLong?' · 请缩短附言后再在线发送':draftLength>0&&/\.(mp3|wav)$/i.test(drafts.file.filename)?' · 带附言的音频将按文档发送':''}</small>}
      </div>}
      {history?.readOnly ? <ReadOnlyDraft draft={draft} incoming={incoming} deleted={history.deleted}/> : <form class="compose" onSubmit={send}>
        {local.statusLine(send)}
        {replying&&!busy&&history?.deliveryWarning&&<div class="seat-warning" role="status">{history.deliveryWarning}</div>}
        {history&&replying&&drafts.copies()}
        {replying && drafts.notice}
        <textarea ref={editor} rows="2" maxLength={16000} data-chat-draft={replying?'':null} aria-label={replying?'回复草稿':'客户来信'}
          placeholder={replying?'以助理 '+contact.account+' 回复…':'记录客户来信原文…'}
          value={incoming ?? draft} disabled={!history} readOnly={busy}
          onInput={e=>type(e.currentTarget.value)} onBlur={flush}
          onPaste={trial?null:pasteFiles(stageFiles)}
          style={{height:options.composeHeight?options.composeHeight+'px':null}}
          onPointerDown={e=>resizeStart.current=e.currentTarget.offsetHeight}
          onPointerUp={e=>{if(e.currentTarget.offsetHeight!==resizeStart.current)configure({composeHeight:e.currentTarget.offsetHeight})}}
          onKeyDown={e=>{
            if(e.key==='Enter'&&!e.defaultPrevented&&!e.shiftKey&&!e.altKey&&!e.isComposing&&e.keyCode!==229){
              e.preventDefault()
              if(e.repeat)return
              if(e.ctrlKey||e.metaKey||device&&replying)prepareOnline()
              else send(e)
            }
            if(e.altKey&&(e.key==='ArrowUp'||e.key==='ArrowDown')){
              e.preventDefault()
              const height=e.currentTarget.offsetHeight+(e.key==='ArrowUp'?12:-12)
              configure({composeHeight:Math.max(40,Math.min(height,Math.floor(innerHeight/4)))})
            }
          }}/>
        <div>
          {!trial&&replying&&!drafts.file&&!quoted&&<>
            <input type="file" hidden ref={picker} accept={fileTypes} aria-label="选择草稿附件"
              onChange={e=>{stageFiles(e.currentTarget.files);e.currentTarget.value=''}}/>
            <button class="icon" type="button" aria-label="添加草稿附件" disabled={!canAttach}
              title="选择、拖放或粘贴一个附件，最大 8 MiB" onClick={()=>picker.current.click()}><Paperclip/></button>
          </>}
          <button class="icon" type="button" aria-label="插入常用语或附件" title="常用语、附件和录音" disabled={waiting} onClick={()=>setTool({tab:'phrases'})}><MessageIcon/></button>
          {online&&<button type="button" class="link" disabled={waiting||!!drafts.notice||newer||!!history?.anchor||excerpt}
            onClick={async()=>{if(await flush()!==false&&mounted.current)setTool({reply:replyProof()})}}>
            {extra.model?'AI 回复':'授权 AI'}</button>}
          {replying&&draftLength>0&&<button class="link" type="button" disabled={waiting||!!drafts.notice}
            onClick={()=>openTranslation()}><Languages/>{draftTask?.status==='处理失败'?'草稿翻译失败 · 重试':'翻译草稿'}</button>}
          {restore?.value===draft&&replying&&<button class="link" type="button" disabled={waiting||!!drafts.notice}
            onClick={()=>type(restore.original)}>恢复原稿</button>}
          {messages?.some(m=>m.translation) &&
            <button class="link" type="button" aria-pressed={translation} onClick={()=>setTranslation(!translation)}>
              <Languages/>{translation?'隐藏译文':'显示译文'}
            </button>}
          <button class="link" type="button" disabled={waiting} onClick={()=>{local.clear();setIncoming(replying?'':null)}}>
            {replying?<><Notebook/>记录来信</>:<><X/>取消来信</>}
          </button>
          {hasReply&&!quoted&&<button class="link" type="button"
            disabled={!canReview} title={contact.phone?'阅读最新消息后，可逐条核对并复制文字或导出附件':'请先补充客户号码'} onClick={handoff}>核对回复</button>}
        </div>
        <footer class="chat-reply-actions">
          {sending?<small class="chat-submitting" role="status"><Clock/>发送中，可切换会话</small>:
          transfer&&hasReply?<small role="status">此助理正在发送其他回复，草稿会保留</small>:
          pause&&hasReply?<small role="status">{pause}，发送暂停 · {quoted?'保留草稿和引用':'保留草稿'}</small>:
          <small>{replying&&extra.block&&'拦截中文 · '}{trial?'云端临时记录，不外发':demo?'仅本地模拟':!replying?'来信暂存于本页 · 仅本机，不外发':quoted?'回车核对引用回复':device?'回车核对发送':'回车仅记录'}
            {online&&!device&&!quoted&&<span> · Ctrl / ⌘ + 回车核对发送</span>}
          </small>}
          {(!quoted||!replying)&&<button class="btn" type="submit" title="仅保存记录，不会发给对方" disabled={waiting||!(hasReply||incoming?.trim())}>
            <Check/>{!replying?'保存来信':demo?'模拟发送':'记录回复'}</button>}
          {online&&hasReply&&<button class="btn primary" type="button" aria-keyshortcuts="Control+Enter Meta+Enter"
            disabled={!canPrepare} title={pause?'恢复后请重新核对发送':'核对账号、收件号码及内容后发送（Ctrl / ⌘ + 回车）'} onClick={prepareOnline}><Send/>在线发送</button>}
        </footer>
      </form>}
    </section>
    {drafts.dialog}
    {fileOpen&&drafts.file&&<Modal title={drafts.file.filename} close={()=>setFileOpen(false)}>
      <Attachment {...identity} expectedFile={drafts.file.token}/>
      {!waiting&&<div class="form-actions"><button class="btn" disabled={!!drafts.notice} onClick={removeAttachment}>从草稿移除附件</button></div>}
    </Modal>}
    {backfill.dialog}
    {tool?.reply?<ChatReply contact={{...contact,generation:history.generation}} {...{go,notify,refresh}}
      proof={tool.reply} saved={text=>{
        local.clear();operation.current=null;setRestore('')
        drafts.load(text,drafts.file)
        refresh().catch(e=>notify(e.message))
      }}
      authorized={async()=>{setExtra(await call('assistant.tools',identity));await refresh()}} close={()=>setTool(null)}/>:
    tool?.enable?<EnableReplies connection={tool.enable} busy={busy} close={()=>setTool(null)}
      submit={()=>run(async()=>{
        await call('device.enableSend',{...tool.enable,confirm:true})
        window.dispatchEvent(new Event('nexus-devices'))
        setTool(null)
        notify('已开启回复，草稿未发送。请点击「在线发送」核对内容。')
      })}/>:
    tool?.online?<OnlineSend item={tool.online} busy={busy} submit={submitOnline} close={()=>setTool(null)}
      manage={()=>{setTool(null);go('accounts',{role:'assistant',tab:'accounts',code:contact.account})}}/>:
    tool?.handoff?<ReplyHandoff item={tool.handoff} request={request} save={send} saving={busy} saveError={local.error}
      close={()=>{local.clear();setTool(null)}}/>:tool&&<ChatTools {...{tool,demo,go,openChat,insert,extra,contact,draft,notify,afterChange,flush,openTranslation}} readOnly={history?.readOnly}
      contactsPaused={device?.archiveWaiting||device?.archiveLimited}
      generation={history?.generation} sendTicket={sendTicket} attachDraft={canAttach?attachDraft:null} backfill={backfill.start}
      quote={online&&!drafts.file?message=>{
        setQuoted(message);setTool(null);setMulti([])
        requestAnimationFrame(()=>editor.current?.focus())
      }:null}
      historySearch={historySearch} locate={(id,select)=>{setTool(null);load(id,select)}}
      close={()=>setTool(null)} setMulti={setMulti} incoming={incoming!==null}/>}
    <Profile extra={extra} go={go} contact={contact} decide={decide} busy={waiting} locate={locate} close={close} revision={revision} notify={notify}/>
  </>
}

function WaitingComposer({account,phone,lastPendingId,directoryGeneration,page,latest,device,restricted,transfers,notify,refresh,login,go,quoted,setQuoted}) {
  const {generation,draft:initial,draftFile,canSend,deliveryWarning}=page.composer
  const identity={account,phone,generation,lastPendingId,directoryGeneration}
  const editor=useRef(),picker=useRef(),alive=useRef(true)
  const [busy,setBusy]=useState(false)
  const [failure,setFailure]=useState(false)
  const [tool,setTool]=useState(null)
  const transfer=transfers.pending.find(t=>t.account===account)
  const sending=transfer?.phone===phone
  const [syncing,setSyncing]=useState(sending)
  const locked=busy||sending||syncing
  const update=args=>call('assistant.waitingDraft',{...identity,...args})
  const drafts=useSharedDraft(update,notify,()=>setFailure(true),changed=>{
    if(alive.current&&changed)refresh().catch(e=>notify(e.message))
  },identity)
  const {draft,file,flush}=drafts
  useLayoutEffect(()=>{
    drafts.load(initial,draftFile)
    return ()=>{alive.current=false}
  },[])
  async function reload(){
    const {composer}=await call('assistant.pending',{account,phone,lastPendingId})
    if(!alive.current||composer?.generation!==generation)return
    drafts.load(composer.draft,composer.draftFile)
    if(!composer.draft&&!composer.draftFile)setQuoted(null)
  }
  useLayoutEffect(()=>{
    if(sending){setSyncing(true);return}
    if(syncing)reload().catch(e=>notify(e.message)).finally(()=>setSyncing(false))
  },[sending])
  useLayoutEffect(()=>{
    if(quoted)editor.current?.focus()
  },[quoted])
  const warning=useRef(deliveryWarning)
  useLayoutEffect(()=>{
    if(warning.current&&!deliveryWarning&&!initial&&!draftFile&&drafts.clearDelivered())setQuoted(null)
    warning.current=deliveryWarning
  },[deliveryWarning])
  const pause=device?.phase==='reconnecting'||device?.archiveWaiting
  const connection=device&&!pause?device.ticket+'/'+device.approval:''
  const proof={...identity,waiting:true,latestPendingId:page.latestPendingId,replyHead:page.replyHead,
    expectedDraft:draft,expectedFile:file?.token||'',quoteId:quoted?.id}
  const issue=failure?'草稿未保存，请复制保留后重新打开':
    !canSend?'请核对国际号码、排除设置或号码归属':restricted?'当前连接未覆盖此号码':!device?'此号码未连接':pause?'正在恢复连接':
    !latest?'返回最新消息后可回复':transfer?'此助理正在发送':file&&!device.media?'本次连接未授权媒体':''
  const enabled=!locked&&!issue&&!!(draft.trim()||file)
  useLayoutEffect(()=>{
    if(!busy&&tool?.connection&&(tool.connection!==connection||tool.latest!==page.replyHead)){
      setTool(null);notify('连接或会话已变化，请重新核对。')
    }
  },[connection,page.replyHead,tool,busy])
  async function run(action){
    if(locked)return
    setBusy(true)
    try{
      if(await flush()!==false&&alive.current)await action()
    }catch(e){
      if(alive.current){setTool(null);notify(e.message)}
    }finally{if(alive.current)setBusy(false)}
  }
  function prepare(){
    if(!enabled)return
    run(async()=>{
      const review={connection,latest:page.replyHead}
      if(!device.send){
        const {ticket,approval,phone:sender}=device
        setTool({...review,enable:{ticket,approval,account,phone:sender,peer:phone}})
        return
      }
      const preview=await call('send.prepare',{...proof,allowReview:true})
      if(alive.current)setTool({...review,online:{proof,preview,sender:device.phone}})
    })
  }
  function submit(verified){
    run(async()=>{
      if(tool.online.preview.unconfirmedAt){
        await sendOnce(tool.online,verified)
        await reload()
        await refresh()
      }else await transfers.submit(tool.online)
      setTool(null)
    })
  }
  function changeFile(files){
    if(files&&(files.length!==1||file||quoted||!device?.media))return notify('请确认媒体权限，并移除引用或已有附件。')
    const source=files?.[0]
    run(async()=>{
      const changes=source?{file:await attachmentData(source)}:{remove:true}
      const saved=await update({...proof,text:draft,...changes})
      if(!alive.current)return
      drafts.setAttachment(saved.draftFile)
      await refresh()
    })
  }
  return <>
    <div class="chat-waiting">
      <span>{device&&!pause?'已连接 · ':''}匹配客户中心后自动关联</span>
      {restricted&&canSend?<button class="link" onClick={()=>go('accounts',{role:'assistant',tab:'accounts',code:account})}>检查接收范围<ArrowRight/></button>:
        !device&&canSend?<button class="link" onClick={login}>连接助理<ArrowRight/></button>:
        <button class="link" onClick={()=>go('customers',{q:phone,tab:'主档'})}>核对客户<ArrowRight/></button>}
    </div>
    <form class="compose" onSubmit={e=>{e.preventDefault();prepare()}} {...fileDrop(!locked&&!file&&device?.media,changeFile)}>
      {deliveryWarning&&!locked&&<div class="seat-warning" role="status">{deliveryWarning}</div>}
      {quoted&&<div class="chat-draft-attachment chat-quote"><span>{quoted.body}</span>
        <button class="icon" type="button" disabled={locked} aria-label="取消在线引用" onClick={()=>setQuoted(null)}><X/></button>
      </div>}
      {file&&<div class="chat-draft-attachment">
        <button type="button" class="link chat-pending-file" title={file.filename} onClick={()=>setTool({file})}><Paperclip/><span>{file.filename}</span></button>
        <button class="icon" type="button" aria-label="移除草稿附件" disabled={locked} onClick={()=>changeFile(null)}><X/></button>
      </div>}
      <textarea ref={editor} data-chat-draft="" rows="2" maxLength={16000} aria-label="回复草稿"
        placeholder={'以助理 '+account+' 回复 '+phone+'…'} readOnly={locked} value={draft}
        onInput={e=>drafts.type(e.currentTarget.value)} onBlur={flush} onPaste={pasteFiles(changeFile)}
        onKeyDown={e=>{
          if(e.key==='Enter'&&!e.shiftKey&&!e.altKey&&!e.isComposing&&e.keyCode!==229){
            e.preventDefault()
            if(!e.repeat)prepare()
          }
        }}/>
      <footer class="chat-reply-actions">
        <input ref={picker} type="file" hidden accept={fileTypes} onChange={e=>{
          const files=[...e.currentTarget.files];e.currentTarget.value=''
          if(files.length)changeFile(files)
        }}/>
        <button type="button" class="icon" aria-label="添加附件" title={device?.media?'添加附件':'请先授权媒体附件'}
          disabled={locked||!!file||!!quoted||!device?.media} onClick={()=>picker.current.click()}><Paperclip/></button>
        {sending?<small class="chat-submitting" role="status"><Clock/>发送中，可切换会话</small>:
          <small>{issue||(device?.send?'回车核对发送':'仅接收 · 点击在线发送可授权')}</small>}
        <button class="btn primary" disabled={!enabled}><Send/>在线发送</button>
      </footer>
    </form>
    {tool?.file?<Modal title={tool.file.filename} close={()=>setTool(null)}>
      <Attachment waiting={identity} expectedFile={tool.file.token}/>
    </Modal>:tool?.enable?<EnableReplies connection={tool.enable} busy={busy} close={()=>setTool(null)}
      submit={()=>run(async()=>{
        await call('device.enableSend',{...tool.enable,confirm:true})
        window.dispatchEvent(new Event('nexus-devices'))
        setTool(null)
        notify('已开启回复，草稿未发送。')
      })}/>:tool?.online&&<OnlineSend item={tool.online} busy={busy} submit={submit} close={()=>setTool(null)}/>}
  </>
}

function WaitingThread({item:{account,phone,lastPendingId,directoryGeneration},revision,active,setDrawer,go,openChat,notify,refresh,connections,transfers,login,demo}) {
  const online=!demo&&!trial&&connections.rows.find(r=>r.role==='assistant'&&r.account===account)
  const restricted=online&&(online.knownOnly||online.phone===phone||online.peer&&online.peer!==phone)
  const device=!restricted&&online
  const [preview,setPreview]=useState(null)
  const [quoted,setQuoted]=useState(null)
  const boundary=useRef(0)
  const stop=useRef(false)
  const [scanning,setScanning]=useState(false)
  useLayoutEffect(()=>()=>{stop.current=true},[])
  const [position,setPosition]=useState({offset:0})
  const {offset}=position
  const [page,setPage]=useState(null)
  const [search,setSearch]=useState(false)
  const [text,setText]=useState('')
  const [direction,setDirection]=useState('')
  const scroller=useRef()
  const bottom=usePinnedEnd(scroller)
  useEffect(()=>{
    let live=true
    const through=offset||!bottom.current?boundary.current:0
    const timer=setTimeout(()=>call('assistant.pending',{account,phone,offset,lastPendingId,directoryGeneration,text,direction,through}).then(data=>{
      if(!live)return
      if(offset&&!data.rows.length)return move(0)
      boundary.current=through||data.latestPendingId
      setPage({...data,rows:data.rows.reverse(),newer:data.latestPendingId>boundary.current})
    }).catch(e=>{if(live)setPage({error:e.message})}),text?160:0)
    return ()=>{live=false;clearTimeout(timer)}
  },[account,phone,position,revision,text,direction])
  useLayoutEffect(()=>{
    if(page&&bottom.current)scroller.current.scrollTop=scroller.current.scrollHeight
  },[page])
  function move(step){
    bottom.current=true
    if(!step)boundary.current=0
    setPage(old=>old&&{...old,loading:true,rows:[]})
    setPosition({offset:step?offset+step:0})
  }
  const linked=page?.linkedThread
  const latest=!offset&&!page?.newer&&!page?.loading&&!text&&!direction
  const compose=page?.composer&&!page.deleted&&!demo&&!trial
  useEffect(()=>{
    const pane=scroller.current
    if(!active||!latest||!page?.unread||!compose||preview||!pane)return
    let reading=false
    function read(){
      if(reading||!pane.clientHeight||document.hidden||!document.hasFocus()||document.querySelector('dialog[open]')||
        pane.scrollTop+pane.clientHeight+4<pane.scrollHeight)return
      reading=true
      call('assistant.waitingRead',{account,phone,generation:page.composer.generation,latestPendingId:page.latestPendingId})
        .then(refresh).catch(e=>{reading=false;notify(e.message)})
    }
    read()
    pane.addEventListener('scroll',read)
    window.addEventListener('focus',read)
    document.addEventListener('visibilitychange',read)
    return ()=>{
      pane.removeEventListener('scroll',read)
      window.removeEventListener('focus',read)
      document.removeEventListener('visibilitychange',read)
    }
  },[active,latest,page?.unread,page?.latestPendingId,preview,compose])
  useEffect(()=>{
    if(quoted&&page?.rows?.some(m=>m.id===quoted.id&&(!m.canQuote||m.body!==quoted.body))){
      setQuoted(null);notify('原消息已变化，引用已取消。')
    }
  },[page])
  async function scan(){
    if(scanning||!linked)return
    setScanning(true)
    try{
      const message=await scanConversation({threadId:linked,account,phone,lastPendingId},stop)
      if(stop.current)return
      await refresh()
      if(stop.current)return
      notify(message)
      go('enrich',{threadId:linked,account})
    }catch(e){if(!stop.current)notify(e.message)}
    finally{if(!stop.current)setScanning(false)}
  }
  return <section class="chat-center">
    <header class="chat-bar">
      <button class="icon mobile-list" aria-label="会话列表" onClick={()=>setDrawer('list')}><List/></button>
      {!linked&&!page?.deleted&&page?.portraitId>0&&<ChatAvatar key={page.portraitId} label="查看待关联会话头像" notify={notify}
        contact={{account,phone,name:phone,unlinked:true,portraitId:page.portraitId,hasPhoto:true}}/>}
      <h2>{phone}</h2><Badge class="sender" data-account={account}>助理 {account}</Badge>
      <small>{linked?'已关联':'待关联'}</small>
      {!linked&&<button class="icon chat-find" aria-label="查找当前会话" aria-keyshortcuts="Control+F Meta+F" aria-expanded={search}
        onClick={()=>{setSearch(!search);if(text||direction){setText('');setDirection('');move(0)}}}><Search/></button>}
    </header>
    {search&&!linked&&<div class="chat-pending-search">
      <label class="find"><Search/><input autoFocus type="search" maxLength={120} aria-label="查找待关联消息"
        placeholder="搜索原文或消息编号" value={text} onInput={e=>{setText(e.currentTarget.value);move(0)}}/></label>
      <select class="control" aria-label="消息方向" value={direction} onChange={e=>{setDirection(e.currentTarget.value);move(0)}}>
        <option value="">全部消息</option><option value="in">对方发来</option><option value="out">我发出的</option>
      </select>
    </div>}
    <div class="messages" ref={scroller}>
      {page?.total>offset+pendingSize&&<button class="link older" onClick={()=>move(pendingSize)}>更早的消息</button>}
      {page?.rows?.map(row=><div key={row.id} class={'message'+(row.outgoing?' outgoing':'')}>
        <div>{row.filename&&<button class="link" onClick={()=>setPreview(row)}><Paperclip/>{row.filename}</button>}
          {row.body!=='[附件]'||!row.filename?row.body:null}</div><time>{row.outgoing?'我':'对方'} · {row.stamp}
          {row.outgoing&&row.delivery&&<Receipt delivery={row.delivery}/>}
          {compose&&device&&row.canQuote&&!page.composer.draftFile&&<button class="link" onClick={()=>{setQuoted(row);if(!latest){setText('');setDirection('');move(0)}}}>引用回复</button>}</time>
      </div>)}
      {linked?<p class="empty" role="status">此会话已关联客户中心的同号档案。</p>:
        !page?.rows?.length&&<p class="empty" role="status">{page?.error||(!page?'正在读取消息…':
          text||direction?'没有匹配的消息':page.directoryOnly?
            (device&&!device.archiveWaiting?'已收到 WhatsApp 会话，历史消息尚未返回。可以先发消息。':'历史消息尚未返回。连接助理后可以收发消息。'):
            '这组消息已移出待关联列表，请重新选择会话。')}</p>}
      {offset>0&&<button class="link older" onClick={()=>move(-pendingSize)}>较新的消息</button>}
    </div>
    {page?.newer&&!linked&&<button class="link chat-latest" onClick={()=>move(0)}><ArrowDown/>有新增消息 · 查看最新</button>}
    {linked?<div class="chat-waiting chat-linked">
      {!page.deleted&&lastPendingId>0&&<button class="link" disabled={scanning} onClick={scan}>{scanning?'正在检查问答…':'检查本会话补档'}</button>}
      <button class="btn primary" onClick={()=>openChat(linked)}>打开已关联会话<ArrowRight/></button>
    </div>:
    page?.deleted?<ReadOnlyDraft deleted draft={page.composer?.draft}/>:
    compose?<WaitingComposer key={page.composer.generation}
      {...{account,phone,lastPendingId,directoryGeneration,page,latest,device,restricted,transfers,notify,refresh,login,go,quoted,setQuoted}}/>:
      page?.latestPendingId?<div class="chat-waiting">请在桌面工作区连接助理后回复</div>:null}
    {preview&&<Modal title={preview.filename} close={()=>setPreview(null)}>
      <Attachment waiting={{account,phone}} id={preview.id}/>
    </Modal>}
  </section>
}

function ChatLogin({account,stoppedTicket,connections,close,go,refresh,notify}) {
  const [rows,setRows]=useState(null)
  const [device,setDevice]=useState(null)
  const [error,setError]=useState('')
  useEffect(()=>{
    let live=true
    call('maintenance.accounts').then(({rows})=>{
      if(!live)return
      // A completed device.stop may still be visible until the next device.list poll.
      const available=rows.filter(r=>r.role==='assistant'&&r.binding&&r.enabled&&r.scope==='all'&&
        (!account||r.code===account)&&!connections.rows.some(c=>c.account===r.code&&c.ticket!==stoppedTicket))
      if(available.length===1)setDevice(available[0])
      else setRows(available)
    }).catch(e=>{if(live)setError(e.message)})
    return ()=>{live=false}
  },[])
  if(device)return <DeviceImport fromChat row={device} {...{close,go,refresh,notify}}/>
  return <Modal title="登录 WhatsApp" close={close}>
    {error?<p role="alert">{error}</p>:!rows?<p>正在读取账号…</p>:rows.length?
      rows.map(r=><button key={r.code} class="row" onClick={()=>setDevice(r)}>助理 {r.code} · {r.nickname||r.binding}</button>):
      <p>没有可新连接的助理。请在账号管理中查看在线连接，或绑定并启用普通助理，允许接收私聊。</p>}
    <button class="link" onClick={()=>{close();go('accounts',{role:'assistant',tab:'accounts'})}}>管理助理账号</button>
  </Modal>
}

function InboxStatus({account,connections,go,notify,demo,login,expandScope,showList,choose,hasChats}) {
  const matches=r=>r.role==='assistant'&&(!account||r.account===account)
  const rows=connections.rows.filter(matches),errors=connections.errors.filter(matches)
  return <section class="chat-center">
    <header class="chat-bar">
      <button class="icon mobile-list" aria-label="会话列表" onClick={showList}><List/></button>
      <h2>{account?'助理 '+account:'助理私聊'}</h2>
      <button class="link" onClick={choose}>切换收件箱</button>
    </header>
    <div class="empty-chat">
      <MessageIcon/>
      {hasChats?<button class="btn primary" onClick={showList}>请选择会话</button>:
        <h3>{rows.length?'等待 WhatsApp 私聊消息':'还没有私聊消息'}</h3>}
      {!demo&&!trial&&<>
        <p>{rows.some(r=>r.knownOnly||r.followCustomers||r.peer)?'要同步范围外的号码，请在对应助理下选择「切换到全部私聊」，重新核对身份和接收范围。':
          '确认账号和接收范围后，手机或 WAHA 返回的私聊会显示在会话列表中。按号码对照客户中心，未匹配号码也能在线回复，后续同号自动关联，不新建客户。'}</p>
        <ActiveConnections inChat connections={{rows,errors}} go={go} notify={notify} expandScope={expandScope}/>
        {!rows.length&&<button class="btn primary" onClick={login}>登录 WhatsApp 并同步私聊</button>}
      </>}
      <div class="chat-empty-actions">
        <button class="link" onClick={()=>go('accounts',{role:'assistant',tab:'accounts'})}>账号管理</button>
        <button class="link" onClick={()=>go('groups')}>群组监控</button>
        <button class="link" onClick={()=>go('enrich',{tab:'import'})}>导入一对一私聊</button>
      </div>
    </div>
  </section>
}

export function Chat(props) {
  const plain=!Object.keys(props.target||{}).length
  const [web,setWeb]=useState(plain)
  const lastWeb=useRef('')
  useLayoutEffect(()=>{setWeb(plain)},[props.target])
  if(!window.nexusWhatsAppWeb || props.demo || trial)return <ChatInbox {...props}/>
  const enabled=web&&props.active
  function enter(){
    lastWeb.current=props.target?.account||lastWeb.current||props.options?.seat_assistant||props.contacts.find(c=>c.threadId===props.person)?.account
    setWeb(true)
  }
  function back(account){
    setWeb(false)
    if(account)props.go('chat',{role:'assistant',account,synced:true})
  }
  return <div class="wa-shell" data-web={web}>
    {props.active&&!web&&<WebSwitch open={enter} count={props.webSessions.count}/>}
    {enabled&&<WebWorkbench {...props} initial={lastWeb.current} remember={code=>lastWeb.current=code} back={back}/>}
    <ChatInbox {...props} active={props.active&&!web}/>
  </div>
}

function ChatInbox(props) {
  const {contacts,person,active,openChat,target} = props
  const [unlinked,setUnlinked]=useState(null)
  const [drawer,setDrawer] = useState('')
  const panels=useRef()
  const [collapsed,setCollapsed] = useState(false)
  const [paused,setPaused]=useState(false)
  const {options={},configure}=props
  const [role,setRole]=useState(()=>Object.hasOwn(boxNames,options.chatInbox)?options.chatInbox:'assistant')
  const [seats,setSeats]=useState(()=>Object.fromEntries(Object.keys(boxNames).map(k=>[k,options['seat_'+k]||''])))
  const [choose,setChoose]=useState(false)
  const [book,setBook]=useState(false)
  const [login,setLogin]=useState(false)
  const activeDraft=useRef(null)
  const [notes]=useState(()=>new Map())
  const [quotes]=useState(()=>new Map())
  const transfers=useReplyTransfers(props,quotes)
  const listView=useRef({})
  const shownInbox=useRef()
  function firstPage(){
    if(shownInbox.current===target)return
    shownInbox.current=target
    // A narrow window hides the inbox. Reveal it once after login, without
    // opening a conversation, marking it read or interrupting a draft.
    if(!panels.current?.querySelector('.people')?.offsetWidth&&!unlinked&&!drawer&&
      !document.querySelector('dialog[open]')&&!document.activeElement?.matches('[data-chat-draft]'))setDrawer('list')
  }
  const [jump,setJump]=useState(null)
  const [translation,setTranslation]=useState(true)
  const [translator,translate]=useState(null)
  const [applied,setApplied]=useState(null)
  function saved(result){
    if(result.messageId)setApplied(result)
    else translator.replace(result.value)
    translate(null)
    props.notify(!result.value?'已移除译文':!result.messageId?'已替换草稿，未发送':translation?'译文已保存在原文下':'译文已保存，点「显示译文」查看')
    props.refresh().catch(e=>props.notify(e.message))
  }
  const requested=useRef()
  const selected=person==null?contacts[0]:contacts.find(c=>c.threadId===person)
  const current=!unlinked&&(!seats.assistant||selected?.account===seats.assistant)?selected:null
  function switchTo(next,account) {
    setChoose(false);setRole(next);setPaused(false);setUnlinked(null)
    const patch={chatInbox:next}
    if(account!=null){
      setSeats(old=>({...old,[next]:account}))
      patch['seat_'+next]=account
    }
    configure(patch)
  }
  const seat={account:seats[role],setAccount:code=>switchTo(role,code)}
  useLayoutEffect(()=>{
    if(target?.threadId) {
      // A link to a specific thread takes precedence over the saved account filter.
      setRole('assistant');setChoose(false);setUnlinked(null);setPaused(false);setDrawer('')
      requested.current=target.threadId
    } else if(Object.hasOwn(boxNames,target?.role)) switchTo(target.role,target.account)
  },[target])
  useLayoutEffect(()=>{
    if(!selected||requested.current!==selected.threadId)return
    requested.current=null
    if(seats.assistant && selected.account!==seats.assistant)setSeats(old=>({...old,assistant:''}))
  },[target,selected?.threadId])
  useLayoutEffect(()=>{
    if(!active)return
    function switchBox(e) {
      if(e.isComposing||e.keyCode===229||e.defaultPrevented)return
      if((e.ctrlKey||e.metaKey)&&!e.altKey&&!e.shiftKey&&e.key.toLowerCase()==='f'){
        const find=panels.current?.querySelector('.chat-find:enabled')||document.querySelector('.chat-seats .room-find:enabled')
        if(!find||find.closest('[inert]')||document.querySelector('dialog[open]'))return
        e.preventDefault()
        const field=find.matches('input')?find:panels.current.querySelector('.chat-pending-search input')
        if(field){field.focus();field.select()}else find.click()
        return
      }
      if(!e.altKey||!['1','2','3','4'].includes(e.key)||document.querySelector('dialog[open],.drawer-on')) return
      e.preventDefault();switchTo(Object.keys(boxNames)[Number(e.key)-1])
    }
    window.addEventListener('keydown',switchBox)
    return ()=>window.removeEventListener('keydown',switchBox)
  },[active])
  useLayoutEffect(()=>{setDrawer('');setCollapsed(false);setPaused(false)},[active,person,role])
  useLayoutEffect(()=>{setLogin(false)},[active,role])
  useLayoutEffect(()=>{
    if(!active) return
    function escape(e) {
      if(e.key!=='Escape'||e.isComposing||e.keyCode===229||e.defaultPrevented||document.querySelector('dialog[open],.drawer-on')) return
      if(e.target.type==='search'&&e.target.value)return
      if(drawer)setDrawer('')
      else setPaused(true)
    }
    window.addEventListener('keydown',escape)
    return ()=>window.removeEventListener('keydown',escape)
  },[active,drawer])
  useLayoutEffect(()=>{
    const host=panels.current
    if(!drawer||!host)return
    const list=drawer==='list', previous=document.activeElement
    const covered=host.querySelectorAll(list?'.chat-center,.details':'.chat-center,.people')
    covered.forEach(el=>{el.inert=true})
    host.querySelector(list?'.people .find input':'.details .chat-bar .icon')?.focus({preventScroll:true})
    const size=new ResizeObserver(()=>{
      if(host.clientWidth>=(list?760:900))setDrawer('')
    })
    size.observe(host)
    return ()=>{
      size.disconnect()
      covered.forEach(el=>{el.inert=false})
      previous?.focus({preventScroll:true})
    }
  },[active,drawer])
  if (!active) return null
  function showList(){
    const list=panels.current.querySelector('.people')
    if(!list.offsetWidth)setDrawer('list')
    else (list.querySelector('.person')||list.querySelector('.find input'))?.focus()
  }
  const directory=()=>{setChoose(false);setBook(true)}
  const bookModal=book&&<Directory activeDraft={activeDraft} connections={!props.demo&&!trial?props.connections:null} accounts={props.accounts} seat={seats.assistant} close={()=>setBook(false)} go={props.go}
    enter={row=>{
      setBook(false);setPaused(false);setDrawer('');setJump(row)
      if(seats.assistant&&seats.assistant!==row.account)switchTo('assistant',row.account)
      openChat(row.threadId,true)
    }}/>
  const picker=choose&&<Modal title="切换收件箱" close={()=>setChoose(false)}>
    {Object.entries(boxNames).map(([key,label],i)=><button class="row" key={key} onClick={()=>switchTo(key)}>
      {label}<small>Alt + {i+1}</small></button>)}
    {role==='assistant'&&!props.demo&&!trial&&<button class="row" onClick={()=>{setChoose(false);setLogin(true)}}>登录 WhatsApp 并同步私聊<MessageIcon/></button>}
    {role==='assistant'&&<button class="row" onClick={directory}>助理通讯录<Users/></button>}
    <button class="row" onClick={()=>{setChoose(false);props.go('accounts',{role,tab:'accounts'})}}>管理账号<Settings/></button>
  </Modal>
  if(role!=='assistant')return <>{picker}<RoomDesk {...{notes,quotes,panels,drawer,setDrawer,role}} {...props} {...seat} key={role+'/'+seat.account} choose={()=>setChoose(true)}/></>
  return <div ref={panels} class={'chat chat-private '+drawer+(collapsed||unlinked||paused||!current?' collapsed':'')} style={{
    '--people-size':options.peopleWidth?options.peopleWidth+'px':null,
    '--profile-size':options.profileWidth?options.profileWidth+'px':null
  }}>
    <Divider side="people" label="会话栏宽度" configure={configure}/>
    {current&&!paused&&!collapsed&&<Divider key={'profile/'+current.threadId+'/'+current.id} side="profile" label="客户资料宽度" configure={configure}/>}
    {drawer && <button class="chat-scrim" onClick={()=>setDrawer('')} aria-label="关闭浮层"/>}
    {translator&&<InlineTranslation item={translator} close={()=>translate(null)} saved={saved} go={props.go} notify={props.notify}/>}
    {login&&<ChatLogin {...props} account={login.account||seat.account} stoppedTicket={login.stoppedTicket} close={()=>setLogin(false)}/>}
    {picker}{bookModal}<People firstPage={firstPage} expandScope={item=>{setDrawer('');setLogin(item)}} login={()=>{setDrawer('');setLogin(true)}} pendingReplies={transfers.pending} {...{translate,translation,unlinked,listView}} {...props} {...seat} directory={directory} choose={()=>setChoose(true)} person={paused?null:current?.threadId}
      openWaiting={row=>{setUnlinked(row);setPaused(false);setDrawer('')}}
      openChat={id=>{setJump(null);setPaused(false);setUnlinked(null);openChat(id);setDrawer('')}}/>
    {unlinked&&!paused?<WaitingThread active={active&&!drawer&&!login&&!choose&&!book} key={unlinked.account+'/'+unlinked.phone} item={unlinked} connections={props.connections} demo={props.demo} transfers={transfers} login={()=>setLogin({account:unlinked.account})} notify={props.notify} refresh={props.refresh} setDrawer={setDrawer} revision={props.revision} go={props.go}
      openChat={id=>{setUnlinked(null);openChat(id,true)}}/>:
      current&&!paused ? <Thread {...props} {...{transfers,translate,applied,translation,setTranslation,activeDraft,notes,quotes}} panel={props.panel||book||translator} drawer={drawer} key={current.threadId+'/'+current.id} contact={current}
      jump={jump?.threadId===current.threadId?jump:null} consumed={()=>setJump(null)} setDrawer={setDrawer} setCollapsed={setCollapsed}/> :
      <InboxStatus {...props} account={seat.account} hasChats={!!(contacts.length||props.waitingCount||props.directoryOnlyCount)}
        login={()=>setLogin(true)} expandScope={setLogin} showList={showList} choose={()=>setChoose(true)}/>}
  </div>
}

function Divider({side,label,configure}) {
  const left=side==='people',min=left?230:255,dir=left?1:-1
  const handle=useRef(),drag=useRef()
  const panel=()=>handle.current.parentElement.querySelector(left?'.people':'.details')
  useLayoutEffect(()=>{
    const el=handle.current, target=panel()
    const size=new ResizeObserver(()=>el.setAttribute('aria-valuenow',target.offsetWidth))
    size.observe(target)
    return ()=>{size.disconnect();cancelAnimationFrame(drag.current?.frame)}
  },[])
  function resize(width,save=false) {
    const value=Math.max(min,Math.min(390,Math.round(width)))
    handle.current.parentElement.style.setProperty('--'+side+'-size',value+'px')
    if(save)configure({[side+'Width']:value})
  }
  return <button ref={handle} role="separator" aria-orientation="vertical" aria-valuemin={min} aria-valuemax="390"
    class={'chat-divider '+side+'-edge'} aria-label={label} title="拖动或使用左右方向键调整宽度"
    onKeyDown={e=>{
      if(['ArrowLeft','ArrowRight'].includes(e.key)){e.preventDefault();resize(panel().offsetWidth+dir*(e.key==='ArrowLeft'?-10:10),true)}
    }}
    onPointerDown={e=>{
      if(e.button!==0)return
      e.currentTarget.setPointerCapture(e.pointerId)
      const width=panel().offsetWidth
      drag.current={start:e.clientX,width,next:width}
    }}
    onPointerMove={e=>{
      const d=drag.current
      if(!d)return
      d.next=d.width+dir*(e.clientX-d.start)
      d.frame??=requestAnimationFrame(()=>{d.frame=null;resize(d.next)})
    }}
    onLostPointerCapture={()=>{
      const d=drag.current
      if(!d)return
      cancelAnimationFrame(d.frame)
      resize(d.next,true)
      drag.current=null
    }}/>
}

function fileDrop(allowed,stage) {
  return {
    onDragOver(e){
      if(!e.dataTransfer.types.includes('Files'))return
      e.preventDefault()
      e.dataTransfer.dropEffect=allowed?'copy':'none'
      e.currentTarget.toggleAttribute('data-drop',allowed)
    },
    onDragLeave(e){if(!e.currentTarget.contains(e.relatedTarget))e.currentTarget.removeAttribute('data-drop')},
    onDrop(e){
      e.currentTarget.removeAttribute('data-drop')
      if(!e.dataTransfer.types.includes('Files'))return
      e.preventDefault()
      stage(e.dataTransfer.files)
    }
  }
}
const pasteFiles=stage=>e=>{
  if(!e.clipboardData?.files.length)return
  e.preventDefault()
  stage(e.clipboardData.files)
}

const fileTypes='.png,.jpg,.jpeg,.webp,.mp3,.wav,.mp4,.pdf,.txt,.xlsx'
async function attachmentData(file) {
  if(!file?.size||file.size>8388608)throw Error('请选择不超过 8 MiB 的非空附件。')
  if(!fileTypes.split(',').some(ext=>file.name.toLowerCase().endsWith(ext)))throw Error('支持的附件格式：'+fileTypes)
  return {filename:file.name,data:await fileBase64(file)}
}

function Attachment({threadId,id,expectedFile,customerId,account,content,inline,room,waiting}) {
  const [file,setFile]=useState(null)
  const [error,setError]=useState('')
  const [zoom,setZoom]=useState(false)
  const preview=useRef()
  useLayoutEffect(()=>{
    const el=preview.current
    if(!inline||!el)return
    // Keep a growing preview visible unless the reader scrolled away.
    const pane=el.closest('.messages')
    const size=new ResizeObserver(()=>{
      const box=pane.getBoundingClientRect(),rect=el.getBoundingClientRect()
      if(rect.top>=box.top&&rect.top<=box.bottom+12&&rect.bottom>box.bottom)
        pane.scrollTop+=Math.min(rect.top-box.top,rect.bottom-box.bottom+8)
    })
    size.observe(el)
    return ()=>size.disconnect()
  },[file])
  useEffect(()=>{
    let live=true,url
    const source=content?Promise.resolve(content):room?room({op:'file',messageId:id}):
      waiting?call('assistant.waitingFile',{...waiting,id,expectedFile}):
      call('assistant.file',{threadId,id,customerId,account,draft:!!expectedFile,expectedFile})
    source.then(({filename,data})=>{
      if(!live)return
      const bytes=Uint8Array.fromBase64?.(data)??Uint8Array.from(atob(data),ch=>ch.charCodeAt(0))
      const mime=fileMime(filename)||'application/octet-stream'
      const blob=new Blob([bytes],{type:mime})
      url=URL.createObjectURL(blob)
      let preview=''
      if(mime==='text/plain'){
        const clipped=bytes.length>16384
        try{
          preview=new TextDecoder('utf-8',{fatal:true}).decode(bytes.subarray(0,16384),{stream:clipped})
          if(clipped)preview+='\n…（仅预览前 16 KiB）'
        }catch{preview='无法按 UTF-8 预览，可导出原文件查看。'}
      }
      setFile({url,blob,mime,filename,preview})
    }).catch(e=>{if(live)setError(e.message)})
    return ()=>{live=false;if(url)URL.revokeObjectURL(url)}
  },[threadId,id,expectedFile,content])
  if(!file)return <small role={error?'alert':'status'}>{error||'正在读取附件'}</small>
  return <>
    <div ref={preview} class="chat-preview" onErrorCapture={()=>setError('无法预览此附件，请核对文件格式。')}>
      {error?<small role="alert">{error}</small>:<>
        {file.mime.startsWith('image')&&<button type="button" class="chat-enlarge" aria-label={'放大查看 · '+file.filename} onClick={()=>setZoom(true)}>
          <img class="chat-image" alt={file.filename} src={file.url}/>
        </button>}
        {file.mime.startsWith('audio')&&<audio controls preload="metadata" src={file.url} aria-label={file.filename}/>}
        {file.mime==='video/mp4'&&<video class="chat-image" controls playsInline preload="metadata" aria-label={file.filename} src={file.url}/>}
        {file.preview&&<pre class="chat-file-preview">{file.preview}</pre>}
      </>}
      {!content&&(!inline||room)&&<button class="link" onClick={()=>downloadFile(file.filename,file.blob,file.mime)}>{trial?'导出附件':'导出本机附件'}</button>}
    </div>
    {zoom&&<Photo title={file.filename} alt={file.filename} src={file.url} close={()=>setZoom(false)}/>}
  </>
}

function highlight(text,query) {
  const start=query?text.toLowerCase().indexOf(query.toLowerCase()):-1
  if(start<0)return text
  const end=start+query.length
  return <>{text.slice(0,start)}<mark>{text.slice(start,end)}</mark>{text.slice(end)}</>
}

function ChatSearch({threadId,forward,pick,targets=[],account,attachment,memory}) {
  const [filter,setFilter]=useState(memory?.current.filter||{})
  const input=useRef(),results=useRef(),pending=useRef(false)
  const query=filter.query||''
  const [page,setPage]=useState(null)
  const [error,setError]=useState('')
  useLayoutEffect(()=>{
    let live=true
    setPage(null);setError('')
    const timer=setTimeout(()=>call(forward?'workspace.snapshot':'assistant.history',{...filter,account,limit:50,threadId:forward?0:threadId,contactsOnly:true})
      .then(result=>{if(live)setPage(result)}).catch(e=>{if(live)setError(e.message)}),filter.query?150:0)
    return ()=>{live=false;clearTimeout(timer)}
  },[filter,threadId,forward,account])
  function apply(next){
    if(memory)memory.current={filter:next}
    pending.current=false
    setFilter(next)
  }
  const change=key=>e=>apply({...filter,[key]:e.currentTarget.value,offset:0})
  function openHit(){
    const list=results.current
    const hit=list.querySelector('[aria-current]')||list.querySelector('button')
    hit?.click()
  }
  function navigate(e){
    if(e.isComposing||e.keyCode===229||e.altKey||e.shiftKey||e.ctrlKey||e.metaKey)return
    const down=e.key==='ArrowDown',field=e.target===input.current
    if(field&&e.key==='Enter'){
      e.preventDefault()
      if(page)openHit()
      else pending.current=true
    }else if(down||e.key==='ArrowUp'){
      e.preventDefault()
      const current=field?results.current.querySelector('[aria-current]'):e.target
      const next=current?(down?current.nextElementSibling:current.previousElementSibling):
        (down?results.current.firstElementChild:results.current.lastElementChild)
      if(next?.matches('button'))next.focus()
      else input.current.focus()
    }
  }
  useLayoutEffect(()=>{
    if(!page||forward)return
    const hit=results.current.querySelector('[aria-current]')
    hit?.scrollIntoView({block:'nearest'})
    if(memory.current.restore){memory.current.restore=false;hit?.focus({preventScroll:true})}
    if(pending.current){pending.current=false;openHit()}
  },[page])
  return <>
    {forward?<input type="search" placeholder="查找目标会话" maxLength={240} onInput={change('query')}/>:
      <div class="find chat-history-find"><Search/>
        <input ref={input} role="searchbox" autoFocus placeholder="查找原文或译文" aria-label="查找原文、译文或附件名" value={query} maxLength={240}
          onKeyDown={navigate} onBlur={()=>pending.current=false} onInput={change('query')}/>
        <span role="status">{page?page.total+' 条':error?'':'查找中…'}</span>
        {query&&<button aria-label="清空查找文字" onClick={()=>{apply({...filter,query:'',offset:0});input.current.focus()}}><X/></button>}
      </div>}
    {!forward&&<div class="toolbar">
      <input aria-label="开始日期" type="date" value={filter.from||''} onInput={change('from')}/>
      <input aria-label="截止日期" type="date" value={filter.to||''} onInput={change('to')}/>
      <select aria-label="历史类别" value={filter.kind||''} onChange={e=>apply({...filter,kind:e.currentTarget.value,media:'',offset:0})}><option value="">全部记录</option><option value="star">星标</option>
        <option value="pin">置顶</option><option value="file">附件</option></select>
      {(filter.from||filter.to||filter.kind)&&<button class="link" onClick={()=>{apply({});input.current.focus()}}><X/>清除条件</button>}
    </div>}
    {!forward&&filter.kind==='file'&&<div role="group" aria-label="附件类型" class="chat-media-filter">
      {Object.entries({'':['全部附件',Paperclip],...mediaTypes}).map(([key,[label,Icon]])=>
        <button key={key} aria-pressed={(filter.media||'')===key} onClick={()=>apply({...filter,media:key,offset:0})}>
          <Icon/>{label}
        </button>)}
    </div>}
    {error&&<p role="alert">{error}</p>}
    <div class="chat-results" ref={results} onKeyDown={forward?null:navigate}>{forward?page?.contacts.filter(c=>c.threadId!==threadId).map(c=>
      <button key={c.threadId} aria-pressed={targets.includes(c.threadId)} disabled={c.hasDraft||account&&(c.unread||!c.lastId)||attachment&&!c.phone} onClick={()=>pick(c)}>
        {targets.includes(c.threadId)&&<Check/>}{c.name} · 助理 {c.account}<small>{c.phone} {c.hasDraft?'已有草稿':account&&c.unread?'未读':account&&!c.lastId?'暂无消息':attachment&&!c.phone?'缺少号码':''}</small>
      </button>):
      page?.rows.map(m=><button key={m.id} aria-current={memory.current.id===m.id?'true':null} onClick={()=>{memory.current.id=m.id;pick(m)}}>
        <small>{m.star&&<span role="img" aria-label="星标"><Star/></span>}{m.pin&&<span role="img" aria-label="置顶"><Pin/></span>}{m.stamp} · {m.outgoing?'回复':'来信'} {m.change&&changeLabel(m)+' · '}{m.external||'本机'}</small>
        {m.filename&&<FileLabel item={m} query={query}/>}
        {highlight(messageBody(m),query)}{m.translation&&<small>{highlight(m.translation,query)}</small>}
      </button>)}
      {page&&(!page.total||forward&&page.total===1&&page.contacts[0]?.threadId===threadId)&&<p>未找到匹配记录</p>}
    </div>
    <Pager offset={filter.offset||0} total={page?.total||0} onChange={offset=>apply({...filter,offset})}/>
  </>
}

const reactionLabels={'👍':'赞','❤️':'爱心','😂':'大笑','😮':'惊讶','😢':'难过','🙏':'感谢','👏':'鼓掌'}
function ReactionPicker({online=false,current,busy,choose}){
  const items=online?['👍','❤️','😂','😮','😢','🙏']:['👍','❤️','👏','🙏']
  return <div class="chat-reactions" role="group" aria-label={online?'在线回应':'仅本机可见的回应'}>
    <small>{online?'在线回应':'仅本机可见'}</small>
    {items.map(emoji=><button key={emoji} aria-label={reactionLabels[emoji]} title={reactionLabels[emoji]}
      aria-pressed={current===emoji} disabled={busy||online&&current===emoji} onClick={()=>choose(emoji)}>{emoji}</button>)}
    <button disabled={busy||!current} onClick={()=>choose('')}>移除回应</button>
  </div>
}

function ChatTools({tool,generation,sendTicket,contactsPaused,quote,demo,go,openChat,insert,extra,contact,draft,notify,afterChange,close,setMulti,incoming,readOnly,historySearch,locate,flush,attachDraft,backfill,openTranslation}) {
  const {threadId,account,id:customerId}=contact
  const [tab,setTab]=useState(tool.tab||(tool.items?'selected':readOnly?'history':'home'))
  const [items,setItems]=useState(tool.items||[])
  const [targets,setTargets]=useState([])
  const [fileTarget,setFileTarget]=useState(null)
  const source=useRef({version:contact.version,lastId:contact.lastId,generation}).current
  const [text,setText]=useState('')
  const [file,setFile]=useState(null)
  const [received,setReceived]=useState(incoming)
  const [error,setError]=useState('')
  const [busy,setBusy]=useState(false)
  const toolsPane=useRef()
  useLayoutEffect(()=>movableTools(toolsPane.current),[])
  const message=items.length===1?items[0]:null
  const body=items.filter(m=>!m.filename).map(m=>m.text).join('\n')
  const ids=items.map(m=>m.id)
  const [access,setAccess]=useState('')
  const cleared=access==='cleared'
  const [remote,setRemote]=useState(null)
  const [review,setReview]=useState(null)
  const original=message&&{threadId,customerId,account,generation,version:contact.version,phone:contact.phone,
    messageId:message.id,expectedText:message.text}
  useEffect(()=>{
    setRemote(null)
    if(!sendTicket||!message||message.change==='revoke'||(!message.canQuote&&!message.filename))return
    let live=true
    call('send.changeStatus',original).then(r=>{if(live)setRemote(r)}).catch(()=>{})
    return ()=>{live=false}
  },[message,sendTicket,generation,contact.version,contact.phone])
  useLayoutEffect(()=>{
    if(readOnly||!items.length)return
    let live=true
    setAccess('')
    call('assistant.history',{threadId,selection:ids})
      .then(r=>{if(live)setAccess(r.access)}).catch(e=>{if(live)setError(e.message)})
    return ()=>{live=false}
  },[items,threadId,readOnly])
  const transferIssue=message?.filename&&(
    !fileTypes.split(',').some(ext=>message.filename.toLowerCase().endsWith(ext))?'此附件格式不支持转存。':
    !contact.phone?'请先核对来源客户的号码。':
    !extra.archive||!extra.media?'转存前请先为此助理开启私聊和附件接收。':'')
  function show(key,initial=''){
    if(tab==='phrases'&&key!==tab){setFile(null);setReceived(incoming)}
    setError('');setText(initial);setTab(key)
  }
  async function run(action) {
    if(busy)return
    setBusy(true)
    try {await action()} catch(e) { setError(e.message) } finally {setBusy(false)}
  }
  function prepareChange(change,text=''){
    run(async()=>{
      const proof={...original,change,text}
      if(change==='read'){
        const [connection,approval]=sendTicket.split('/')
        Object.assign(proof,{connection,approval:Number(approval)})
      }
      const preview=await call('send.changePrepare',proof)
      setReview({proof,preview,sendTicket})
      show('confirmChange')
    })
  }
  function confirmChange(){
    run(async()=>{
      setError('')
      if(tab==='verifyChange'){
        await call('send.changeResolve',{...original,operation:remote.pending,confirm:true,verified:'failed'})
        notify('已解除本条消息的提交限制，未重新提交。')
      }else{
        const result=await sendOnce(review)
        if(result.phase!=='sent'){
          show('changeResult')
          setError(result.phase==='unknown'?'结果尚未确认。请先到手机核对，再打开这条消息的操作菜单。':result.error||'平台未接受本次变更。')
          return
        }
        notify(seen?'已提交已读回执。对方是否看到蓝钩取决于隐私设置。':'平台已确认'+actionLabel+'。')
      }
      close()
      await afterChange(null,'metadata')
    })
  }
  function change(op,value='',other={}) {
    run(async()=>{
      const updated=await call('assistant.message',{threadId,customerId,account,ids,op,value,...other})
      if(op==='phrase'||op==='removePhrase') {await afterChange(updated,false);setText('');return}
      setMulti([]);close()
      if(op==='stage') {
        notify('附件已加入 '+fileTarget.name+' 的回复草稿，未发送。')
        return openChat(fileTarget.threadId,true)
      }
      if(op==='forwardSelected') {
        notify('已写入 '+targets.length+' 个会话的空白草稿，未发送')
        if(targets.length===1){openChat(targets[0],true);return}
      }
      await afterChange(updated,['pinThread','forwardSelected'].includes(op)?'metadata':true)
    })
  }
  function copy(value) {
    run(async()=>{
      if(!navigator.clipboard) throw new Error('请选中文字后复制。')
      await navigator.clipboard.writeText(value)
      setMulti([]);close();notify('已复制')
    })
  }
  const put=value=>run(()=>{insert(value);close()})
  const jump=(key,target)=>{close();go(key,target)}
  const assist=mode=>run(async()=>{
    if(mode==='翻译'&&!message&&await flush()===false)throw Error('请先核对草稿。')
    jump('assistant',{threadId,mode,...(message?{messageId:message.id}:{draft})})
  })
  function attach(source=file,receive=received,stage=false) {
    run(async()=>{
      const file=await attachmentData(source)
      if(stage)return attachDraft(file)
      await call('assistant.file',{threadId,customerId,account,...file,outgoing:!receive})
      close();await afterChange(null,'bottom')
    })
  }
  const preview=review?.preview
  const editing=preview?.change==='edit',reacting=preview?.change==='react',seen=preview?.change==='read'
  const actionLabel=seen?'回传已读':reacting?(preview.text?'在线回应':'移除回应'):editing?'在线编辑':'在线撤回'
  const changing=['onlineEdit','confirmChange','verifyChange','changeResult'].includes(tab)
  const expired=tab==='confirmChange'&&review.sendTicket!==sendTicket
  const heading={onlineEdit:'在线编辑',confirmChange:editing?'核对修改':actionLabel,verifyChange:'核对上次变更',changeResult:'变更结果'}
  return <Modal title={heading[tab]||contact.name+' · 助理 '+account} close={()=>{if(!changing||!busy)close()}} wide={tab==='history'}>
    <div class="as-form chat-actions" ref={toolsPane}>
      {readOnly?<small>会话只读，可查找历史和复制消息。</small>:['home','history','phrases','status','lists','export'].includes(tab)&&<div class="chat-tool-nav">
        {Object.entries({home:'常用工具',history:'查找历史',phrases:'常用语和附件',status:'接收与翻译状态'}).map(([key,label])=>
          <button key={key} class="link" aria-pressed={key===tab} onClick={()=>show(key)}>{label}</button>)}
      </div>}
      {tab==='home'&&<>
        <div class="chat-buttons">
          <button class="btn" onClick={()=>change('pinThread')}><Pin/>{contact.pinned?'取消置顶会话':'置顶会话'}</button>
          <button class="btn" onClick={()=>{historySearch.current={filter:{kind:'file'}};show('history')}}><Paperclip/>媒体与文件</button>
          <button class="btn" onClick={()=>jump('enrich',{threadId,account})}>智能补档 {extra.facts||''}</button>
          <button class="btn" onClick={()=>jump('enrich',{tab:'import',account})}>导入历史</button>
          <button class="btn" onClick={()=>jump('customers',{customerId:contact.id})}>客户档案</button>
          <button class="btn" onClick={()=>assist('会话摘要')}>摘要与建议</button>
          <button class="btn" onClick={()=>assist('翻译')}>翻译草稿</button>
          <button class="btn" onClick={()=>show('lists')}>名单分类</button>
          <button class="btn" onClick={()=>show('export')}>导出账号记录</button>
          <button class="btn" onClick={()=>jump('customers',{tab:'文件'})}>客户导入导出</button>
          <button class="btn" onClick={()=>show('plan')}>批量准备草稿</button>
          {!incoming&&draft&&<button class="btn" onClick={()=>openTranslation()}>手工替换译稿</button>}
        </div>
        <small>用消息旁的更多按钮或右键可打开消息操作。{trial?'记录仅在云端临时保留。':'所有记录仅保存在本机。'}</small>
      </>}
      {tab==='plan'&&<DraftPlan {...{threadId,customerId,account,draft,afterChange,notify}}
        review={item=>run(async()=>{
          const {contacts}=await call('workspace.snapshot',{account,threadId:item.threadId,limit:1,contactsOnly:true})
          if(contacts[0]?.id!==item.id||contacts[0].version!==item.version||!contacts[0].hasDraft)
            throw Error('会话、客户或草稿已变化，请从通讯录重新核对。')
          close();openChat(item.threadId,true)
        })}/>}
      {tab==='lists'&&<ChatCategories customerId={contact.id} afterChange={afterChange}/>}
      {tab==='export'&&<ExportChat account={account} threadId={threadId}/>}
      {tab==='status'&&<>
        <h3>助理 {account} · 本地状态</h3>
        <small>这里只显示本机授权和接收记录。设备是否在线，请在账号管理中查看。</small>
        <div class="chat-buttons">
          <button class="btn" disabled={busy} onClick={()=>run(async()=>{
            const info=await call('assistant.tools',{threadId,customerId,account})
            await afterChange(info,false)
          })}>刷新本地状态</button>
          <button class="btn" onClick={()=>jump('accounts',{role:'assistant',code:account,tab:'accounts'})}>管理助理</button>
          <button class="btn" onClick={()=>jump('accounts',{code:account,tab:'logs'})}>当前助理日志</button>
        </div>
        <p>私聊文字{extra.archive?'可以导入':'尚未允许导入'}，附件{extra.media?'可以接收':'尚未允许接收'}。</p>
        <p>接收文件夹{extra.feed==='本机接收'?'正在使用':extra.feed==='已暂停'?'已暂停':'尚未设置'}。已记录 {extra.batches} 批，其中 {extra.failed} 批需要检查。</p>
        <p>{extra.model?'已授权 AI 分析此会话':'尚未授权 AI 分析此会话'}。翻译方式为「{extra.mode}」。分析与翻译不会代发消息。</p>
        {!trial&&!demo&&!readOnly&&(contactsPaused?<small>归档核对完成后可查询设备联系人和头像。</small>:<DeviceContact contact={contact}/>)}
        <button class="btn" onClick={()=>jump('automation',{tab:'batches',account})}>查看接收批次</button>
        <button class="btn" onClick={()=>jump('enrich',{tab:'coverage',account})}>核对私聊记录</button>
        <button class="btn" onClick={()=>assist('会话摘要')}>查看助手与翻译</button>
      </>}
      {tab==='history'&&<>
        {backfill&&<button class="link" onClick={()=>{close();backfill()}}>从手机补收</button>}
        <ChatSearch threadId={threadId} memory={historySearch} pick={m=>{
          if(tool.tab==='history'||m.change==='revoke')return locate(m.id)
          setItems([m]);show('selected')
        }}/>
      </>}
      {tab==='record'&&<Voice busy={busy} online={!demo&&!trial} save={voice=>attach(voice,false)}
        stage={attachDraft&&((voice)=>attach(voice,false,true))}/>}
      {tab==='phrases'&&<>
        <h3>常用语 · 助理 {account}</h3>
        <div class="chat-results">{extra.phrases?.map(p=><div key={p.id}>
          <button onClick={()=>put(p.body)}>{p.body}</button><button class="link" onClick={()=>change('removePhrase','',{id:p.id})}>移除</button>
        </div>)}</div>
        <input aria-label="新常用语" placeholder="输入常用语，点击已有短语插入草稿" maxLength={500} value={text} onInput={e=>setText(e.currentTarget.value)}/>
        <button class="btn" disabled={!text.trim()||busy} onClick={()=>change('phrase',text)}>添加常用语</button>
        <div class="toolbar"><h3>{trial?'临时附件':'本机附件'}</h3>{!trial&&<button class="link" onClick={()=>show('record')}>录制语音</button>}</div>
        <input type="file" accept={fileTypes} onChange={e=>setFile(e.currentTarget.files[0])}/>
        {file&&<small>{contact.name} · {contact.phone||'未填号码'} · {Math.ceil(file.size/1024)} KiB</small>}
        <small>图片、MP3、WAV、MP4、PDF、TXT 或 XLSX，单件不超过 8 MiB。{trial?'仅使用虚构资料，附件在云端临时保存。':'记录附件只保存到加密库，加入草稿后也不会自动发送。'}</small>
        <label><input type="checkbox" checked={received} onChange={e=>setReceived(e.currentTarget.checked)}/>记录为收到的附件</label>
        {!received&&attachDraft&&<button class="btn" disabled={!file||busy} onClick={()=>attach(file,false,true)}>加入当前回复草稿</button>}
        {received&&!extra.media?<button class="link" onClick={()=>assist('会话摘要')}>请在助理授权中开启附件接收</button>:
          <button class="btn primary" disabled={!file||busy} onClick={()=>attach()}>确认记录{received?'来信':'回复'}附件</button>}
      </>}
      {tab==='selected'&&<>
        {!tool.items&&<button class="link" onClick={()=>{historySearch.current.restore=true;show('history')}}><Undo/>返回查找结果</button>}
        {message?.filename?<><FileLabel item={message}/>{messageBody(message)&&<div class="as-preview">{messageBody(message)}</div>}</>:
          <div class="as-preview">{items.map(m=>m.text).join('\n')}</div>}
        {message?.filename&&<Attachment threadId={threadId} customerId={customerId} account={account} id={message.id}/>}
        <div class="chat-command-grid">
          <button onClick={()=>copy(items.map(m=>m.text).join('\n'))}><Copy/>复制原文</button>
          {message&&!cleared&&<button onClick={()=>locate(message.id)}><MapPin/>定位原消息</button>}
          {message?.translation&&<button onClick={()=>copy(message.translation)}><Copy/>复制译文</button>}
          {readOnly||cleared?<button onClick={()=>show('history')}><Search/>查找历史</button>:<>
          {quote&&message?.canQuote&&<button onClick={()=>quote(message)}><Undo/>在线引用回复</button>}
          {!!body&&<button disabled={!!incoming} onClick={()=>put('> '+body.replaceAll('\n','\n> ')+'\n')}><Clipboard/>{message?.canQuote?'把原文插入草稿':'引用回复'}</button>}
          {message?.filename?<button disabled={!!transferIssue} onClick={()=>show('forwardFile')}><Paperclip/>转存附件为草稿</button>:
            <button disabled={!body} onClick={()=>show('forward')}><ArrowUpRight/>转发为草稿</button>}
          <button onClick={()=>{if(!tool.items)return locate(message.id,true);setMulti(ids);close()}}><List/>多选消息</button>
          {message&&<>
            <button aria-pressed={message.star} onClick={()=>change('star')}><Star/>{message.star?'取消星标':'星标'}</button>
            <button aria-pressed={message.pin} onClick={()=>change('pin')}><Pin/>{message.pin?'取消置顶':'置顶消息'}</button>
            {!!body&&<button onClick={()=>openTranslation(message)}><Notebook/>录入译文</button>}
            {!!body&&<button onClick={()=>assist('翻译')}><Languages/>翻译请求</button>}
            {!message.outgoing&&!message.preserved&&<button onClick={()=>jump('business',{tab:'业务自述',customerId:contact.id,messageId:message.id,expectedText:message.text,kind:'跟票'})}><Briefcase/>标记业务自述</button>}
          </>}
          </>}
        </div>
        {!readOnly&&transferIssue&&<p>{transferIssue}</p>}
        {!readOnly&&!cleared&&message&&<>
          {remote?.react&&!remote.pending&&<ReactionPicker online current={remote.myReaction} busy={busy} choose={v=>prepareChange('react',v)}/>}
          <ReactionPicker current={message.reaction} busy={busy} choose={v=>change('reaction',v)}/>
        </>}
        {!readOnly&&<div class="chat-record-tools">
          {remote&&(remote.pending?
            <button class="attention" onClick={()=>show('verifyChange')}><CircleAlert/>核对上次变更</button>:<>
              {remote.read&&<button disabled={busy||!sendTicket} onClick={()=>prepareChange('read')}><DoubleCheck/>回传已读</button>}
              {remote.edit&&<button disabled={busy} onClick={()=>show('onlineEdit',message.text)}><Pencil/>在线编辑</button>}
              {remote.revoke&&<button disabled={busy} onClick={()=>prepareChange('revoke')}><Undo/>在线撤回</button>}
            </>)}
          {access==='local'&&message&&<>
            {!message.filename&&<button onClick={()=>show('edit',message.text)}>编辑回复</button>}
            <button onClick={()=>show('recall')}>本机撤回</button>
          </>}
          {access==='evidence'?<small>已用于资料核对或业务记录，原文受保护。</small>:
            cleared?<small>所选消息已清理，请重新选择。</small>:
            access&&!remote?.pending&&<button class="attention" onClick={()=>show('delete')}>本机删除</button>}
        </div>}
      </>}
      {tab==='forwardFile'&&<>
        <div class="as-preview">附件 · {message.filename}</div>
        <p>{fileTarget?'核对下方收件人后，只保存草稿，不会发送。':'请选择助理 '+account+' 下已读且没有草稿的会话。'}</p>
        {!fileTarget?<ChatSearch forward attachment threadId={threadId} account={account} pick={setFileTarget}/>:<>
          <div class="chat-plan">
            <span>{fileTarget.name} · {fileTarget.phone}</span>
            <button class="link" disabled={busy} onClick={()=>{setFileTarget(null);show('forwardFile')}}>重选会话</button>
          </div>
          <label class="field">附件说明（选填）<textarea rows="3" maxLength={1024} value={text} onInput={e=>setText(e.currentTarget.value)}/></label>
          <button class="btn primary" disabled={busy||!!transferIssue} onClick={()=>change('stage',text,{
            target:fileTarget.threadId,targetCustomer:fileTarget.id,targetVersion:fileTarget.version,lastId:fileTarget.lastId,
            sourceFile:{...source,id:message.id,filename:message.filename}
          })}>确认转存草稿</button>
        </>}
        {transferIssue&&<p role="alert">{transferIssue}</p>}
      </>}
      {tab==='forward'&&<>
        <small>只会把所选文字放进空白草稿，不会发送。附件不参与转发。</small>
        <div class="as-preview">{body}</div>
        <ChatSearch forward threadId={threadId} targets={targets} pick={c=>setTargets(targets.includes(c.threadId)?
          targets.filter(id=>id!==c.threadId):[...targets,c.threadId])}/>
        {body.length>16000&&<p role="alert">文字超过 16,000 字，请减少所选消息。</p>}
        <button class="btn primary" disabled={busy||!targets.length||body.length>16000}
          onClick={()=>change('forwardSelected',body,{targets,ids:items.filter(x=>!x.filename).map(x=>x.id)})}>
          确认写入 {targets.length} 个草稿
        </button>
      </>}
      {changing&&<div class="chat-change-panel">
        <small>助理 {account} {review&&<bdi>{review.preview.sender}</bdi>}　<ArrowRight/>　{contact.name}　<bdi>{contact.phone}</bdi></small>
        {tab==='onlineEdit'?<>
          <label>修改后的消息<textarea autoFocus rows={4} maxLength={16000} value={text} onInput={e=>setText(e.currentTarget.value)}/></label>
          {sendTicket?<small>发出后 15 分钟内可编辑，修改后对方能看到编辑标记。</small>:
            <small role="status">连接暂不可用，可继续编辑，恢复后再核对。</small>}
          <div class="form-actions">
            <button class="btn" disabled={busy} onClick={()=>show('selected')}>取消</button>
            <button class="btn primary" disabled={busy||!sendTicket||!text.trim()||text.trim()===message.text} onClick={()=>prepareChange('edit',text.trim())}>核对修改</button>
          </div>
        </>:tab==='changeResult'?null:<>
          <div><small>原消息</small><div class="as-preview">{message.filename&&<FileLabel item={message}/>}{message.text}</div></div>
          {tab==='verifyChange'?<p>上次{remote?.pending?.startsWith('react:')?'在线回应':remote?.pending?.startsWith('edit:')?'编辑':'撤回'}未收到确认。请先核对手机。仅在确认未生效时解除限制，此操作不会重新提交。</p>:
            seen?<p>仅为这条来信发送已读回执。对方可能看到蓝钩。{preview.direct?'仅支持当前连接近期同步的来信。':'仅支持 WAHA 的 NOWEB 和 GOWS 引擎。'}</p>:
            reacting?<div class="chat-reaction-review">
              <small>{!preview.text?'移除我在这条消息上的回应':preview.previous?'替换我的回应，对方可见':'回应这条消息，对方可见'}</small>
              <span>{preview.previous}{preview.previous&&preview.text&&<ArrowRight/>}{preview.text}</span>
            </div>:editing?<div><small>修改后</small><div class="as-preview revised">{review.preview.text}</div></div>:
            <p>将向平台申请为所有人撤回这条消息。对方可能已经看过，撤回后无法恢复。
              {!review.preview.direct&&'部分 WAHA 引擎可能只在本机删除，请在手机核对。'}</p>}
          {expired&&!busy&&<small role="status">连接已变化，{editing?'请返回修改后重新核对。':'请取消后重新打开消息操作。'}</small>}
          <div class="form-actions">
            <button class="btn" disabled={busy} onClick={close}>取消</button>
            {tab==='confirmChange'&&editing&&<button class="btn" disabled={busy} onClick={()=>show('onlineEdit',review.preview.text)}>返回修改</button>}
            <button class={'btn '+(seen||editing||reacting&&preview.text?'primary':'attention')} disabled={busy||expired||!sendTicket||tab==='verifyChange'&&!remote?.pending} onClick={confirmChange}>
              {busy?'正在核对…':tab==='verifyChange'?'已在手机确认未生效':'确认'+actionLabel}
            </button>
          </div>
        </>}
      </div>}
      {tab==='edit'&&<>
        <textarea aria-label="修改内容" rows={5} maxLength={16000} value={text} onInput={e=>setText(e.currentTarget.value)}/>
        <button class="btn primary" disabled={busy} onClick={()=>change(tab,text)}>保存修改</button>
      </>}
      {['recall','delete'].includes(tab)&&<>
        <p>从当前工作区清除选中的 {items.length} 条消息及其附件，无法恢复。已用于核对的原文将受保护。</p>
        <button class="btn" disabled={busy} onClick={()=>change(tab)}>确认{tab==='recall'?'撤回':'删除'}</button>
      </>}
      {error&&<p role="alert">{error}</p>}
      {tab==='changeResult'&&<div class="form-actions"><button class="btn" onClick={close}>返回会话</button></div>}
    </div>
  </Modal>
}

function RoomDesk({notes,quotes,panels,drawer,setDrawer,role,target,choose,notify,go,revision,account:selected,setAccount,active,connections,demo}) {
  const [id,setId]=useState(0)
  const [name,setName]=useState(null)
  const [query,setQuery]=useState('')
  const [data,setData]=useState(null)
  const account=selected||data?.account||''
  const [version,setVersion]=useState(0)
  const [filter,setFilter]=useState('')
  const [offset,setOffset]=useState(0)
  const [reload,setReload]=useState(0)
  const [error,setError]=useState('')
  const refresh=()=>setVersion(v=>v+1)
  const privateChat=role==='third'
  const [catalog,setCatalog]=useState(null)
  const online=!privateChat&&!demo&&!trial
  const row=online?connections.rows.find(r=>r.role===role&&r.account===account):null
  const pending=row&&seatPending(row)
  const manage=()=>go('accounts',{role,code:account,tab:'accounts',connect:true})
  const directory=initial=>setCatalog({ticket:row.ticket,initial})
  function pick(id){setId(id);setDrawer('')}
  function open(next){
    pick(next);setQuery('');setFilter('');setOffset(0);setCatalog(null)
    setReload(x=>x+1);refresh()
  }
  useEffect(()=>{
    let live=true
    setId(0);setName(null);setCatalog(null);setQuery('');setOffset(0);setFilter('')
    if(privateChat&&target?.customerId&&target.account===selected) call('desk.people',{id:target.customerId}).then(rows=>{
      if(live)setQuery(rows[0]?.phone||'')
    }).catch(e=>notify(e.message))
    return ()=>{live=false}
  },[target])
  useEffect(()=>{
    let live=true
    const timer=setTimeout(()=>call('assistant.rooms',{role,query,filter,offset,account,includeDeleted:true}).then(result=>{
      if(!live)return
      if(offset&&!result.rooms.length)return setOffset(offset-200)
      setData({...result,query,filter,offset})
    }).catch(e=>{if(live)notify(e.message)}),query?140:0)
    return ()=>{live=false;clearTimeout(timer)}
  },[selected,query,filter,offset,version,revision])
  const seat=data?.accounts.find(x=>x.code===account)
  const rooms=data?.query===query&&data.filter===filter&&data.offset===offset?data.rooms:null
  const roomType=privateChat?'联系人':'群聊'
  const {field,move}=useInboxKeys(!!rooms)
  return <div ref={panels} class={'chat chat-seats '+drawer} data-room={id&&seat?'open':null}>
    {drawer&&<button class="chat-scrim" onClick={()=>setDrawer('')} aria-label="关闭浮层"/>}
    <aside class="people" onKeyDown={move}>
      <header class="chat-bar"><button class="chat-switch" onClick={choose}>{boxNames[role]}<ChevronDown/></button>
        <button class="link" onClick={()=>go('accounts',{role,tab:'accounts'})}>账号管理</button></header>
      <div class="chat-filter"><select class="control" aria-label="当前账号" value={account} onChange={e=>setAccount(e.currentTarget.value)}>
        {data&&!seat&&account&&<option value={account}>{account}（不可用）</option>}
        {data?.accounts.map(a=><option key={a.code} value={a.code}>{a.nickname?a.nickname+' · ':''}{a.code}{a.deleted?'（已删除，仅历史）':!a.enabled?'（已停用）':''}</option>)}
      </select></div>
      {online&&seat?.enabled&&<div class="seat-access">
        <span>{!row?'仅本机':pending||row.watching.length+' 个群接收中'}</span>
        {row?<button class="link" onClick={()=>directory('')}><Users/>在线群目录</button>:
          <button class="link" onClick={manage}>连接账号<ArrowRight/></button>}
      </div>}
      <label class="find"><Search/><input type="search" {...field} aria-label={'搜索'+roomType} placeholder={'搜索'+roomType} maxLength={120}
        title={'名称或 #会话编号 · '+field.title} value={query} onInput={e=>{setOffset(0);setQuery(e.currentTarget.value)}}/></label>
      <div class="chat-filter">
        <select class="control" value={filter} aria-label="最近会话筛选" onChange={e=>{setOffset(0);setFilter(e.currentTarget.value)}}>
          <option value="">全部会话</option><option value="draft">有草稿</option><option value="unread">有未读</option>
        </select>
        <button class="link" onClick={()=>{setReload(x=>x+1);refresh()}}>刷新记录</button>
      </div>
      {rooms?.map(r=><button key={r.id} class="person" aria-current={r.id===id?'true':null} onClick={()=>pick(r.id)}>
        <span class="avatar" aria-hidden="true">{privateChat?<User/>:<Users/>}</span>
        <span><span class="chat-row-title"><strong>{r.title||r.name}</strong><InboxTime stamp={r.last}/></span>
          {r.jid&&<small title={r.jid}>
            {r.deliveryWarning?<b class="draft-label">{r.needsReview?'待核对':'发送失败'}</b>:
              row?.watching.includes(r.id)&&<b class="seat-watching">{pending||'接收中'}</b>}
            {r.name!==r.title&&r.name!==r.jid?r.name+' · ':''}<bdi>{r.jid}</bdi>
          </small>}
          <Preview row={r} draft={r.draft} peer={privateChat?'对方':'群成员'}/>
        </span>
        {r.unread>0&&<i aria-label={'未读 '+r.unread}>{r.unread>99?'99+':r.unread}</i>}
      </button>)}
      {rooms?.length===0&&(filter||query)&&<p class="empty">没有符合条件的会话</p>}
      {rooms&&(offset>0||data.more)&&<footer>
        <button class="link" disabled={!offset} onClick={()=>setOffset(offset-200)}>上一页</button>
        <span>{offset+1} – {offset+rooms.length}</span>
        <button class="link" disabled={!data.more} onClick={()=>setOffset(offset+200)}>下一页</button>
      </footer>}
      {seat?.enabled&&<footer><button class="link" onClick={()=>{setName(query);setError('')}}>新建{roomType}</button></footer>}
      {name!==null&&<Modal title={'新建本地'+roomType} close={()=>setName(null)}>
        <form class="as-form" onSubmit={async e=>{
          e.preventDefault()
          try {
            const next=await call('assistant.room',{role,account,op:'create',name})
            pick(next.id);setName(null);setQuery('');setFilter('');setOffset(0);refresh()
          } catch(e){setError(e.message)}
        }}>
          <label class="field">{privateChat?'三方联系人或号码':'群名或群标识'}<input value={name} maxLength={120} required onInput={e=>setName(e.currentTarget.value)}/></label>
          <small>仅保存在 {account} 下，不创建客户，不进入补档和助理分析。</small>
          {error&&<p role="alert">{error}</p>}
          <button class="btn primary" disabled={!name.trim()}>保存会话</button>
        </form>
      </Modal>}
    </aside>
    {catalog&&active&&seat?.enabled&&row?.ticket===catalog.ticket&&<SeatDirectory row={row} initial={catalog.initial} open={open} close={()=>setCatalog(null)}/>}
    {id&&seat?<RoomThread notes={notes} quotes={quotes} key={role+account+'-'+id} {...{role,account,id,notify,refresh,reload,setDrawer,row,directory,manage,revision}}
      liveUnread={data.rooms.find(r=>r.id===id)?.unread} active={active&&!drawer} enabled={seat.enabled} deleted={seat.deleted}/>:
      <div class="empty-chat"><h2>{boxNames[role]}</h2>
        <p>{row?'从在线群目录选择要接收的群，或打开本机会话。':seat?'选择本机会话。历史与草稿按账号独立保存。':'先添加独立账号，再记录本机会话。'}</p>
        <button class="btn" onClick={()=>go('accounts',{role,tab:'accounts'})}>管理{boxNames[role]}账号</button>
      </div>}
  </div>
}

function RoomThread({notes,quotes,role,account,id,notify,refresh,enabled,deleted,reload,active,setDrawer,row,directory,manage,revision,liveUnread}) {
  const [view,setView]=useState({query:'',offset:0})
  const [preview,setPreview]=useState(0)
  useEffect(()=>setPreview(0),[view])
  const {results,hit,...params}=view
  const {query,unreadOnly}=params
  const [page,setPage]=useState(null)
  const located=useRef(),search=useRef(),enter=useRef(false)
  const {incoming,sender,setIncoming}=useIncoming(notes,{role,account,id})
  const [busy,setBusy]=useState(false)
  const box=useRef()
  const mounted=useRef(true)
  useLayoutEffect(()=>()=>{mounted.current=false},[])
  const [review,setReview]=useState(null)
  const [pendingUnread,defer]=useState(null)
  const deferred=pendingUnread!=null
  const [updates,sync]=useState(0)
  const watching=row?.watching.includes(id)
  const picker=useRef(),editor=useRef()
  const [quoted,setQuoted]=useState(null)
  const quoteKey='room:'+id
  const ticket=watching&&row.send&&enabled&&page?.enabled?row.ticket:null
  const [selection,select]=useState(null)
  const fileGrant=watching&&row.send&&row.sendFiles?row.ticket:null
  const attachment=fileGrant&&selection?.ticket===fileGrant?selection.file:null
  useEffect(()=>{
    if(selection&&selection.ticket!==fileGrant)select(null)
    if(review&&(review.row.ticket!==row?.ticket||review.proof.file&&!fileGrant))setReview(null)
  },[fileGrant,selection,row?.ticket,review])
  const local=useLocalWrite()
  const request=args=>call('assistant.room',{role,account,id,...args})
  const [copyVersion,updateCopies]=useState(0)
  const drafts=useSharedDraft(async args=>{
    const stored=await request({op:'draft',...args})
    if(stored.recovered)updateCopies(x=>x+1)
    return stored
  },notify,refresh,refresh,{role,account,id},copyVersion)
  useLayoutEffect(()=>{
    if(!page)return
    if(quoted&&ticket===quoted.ticket&&!drafts.notice)quotes.set(quoteKey,{message:quoted,draft:drafts.draft})
    else{
      quotes.delete(quoteKey)
      if(quoted)setQuoted(null)
    }
  },[!!page,quoted,ticket,drafts.draft,!!drafts.notice])
  const show=(query='',offset=0,unreadOnly=false,pinned=false)=>
    setView({query,offset,unreadOnly,pinned,through:offset||pinned?page.through:0,results:pinned?results:null})
  const backfill=useDeviceHistory(enabled&&page?.enabled&&watching&&page.jid&&!seatPending(row)&&row,
    {id,jid:page?.jid},page?.title,anchor=>{setView({query:'',anchor,pinned:true});refresh()})
  const current=page?.view===view
  const offset=current?page.offset:view.offset||0
  const pending=page?.messages.filter(m=>m.unread)??[]
  const latest=current&&!query&&!offset&&!unreadOnly&&!view.pinned
  const atBottom=usePinnedEnd(box,latest)
  function locate(id){
    const {through}=page
    setView({query:'',anchor:id,pinned:true,through,results:{query,offset,through,hit:id}})
  }
  function reply(message){
    setQuoted({...message,ticket})
    setPreview(0)
    if(!latest)show()
    editor.current.focus()
  }
  function navigate(e){
    if(e.isComposing||e.keyCode===229||e.defaultPrevented||e.altKey||e.shiftKey||e.ctrlKey||e.metaKey)return
    const field=e.target===search.current
    if(!field&&e.target!==located.current&&!e.target.matches('.room-hit'))return
    if(e.key==='Escape'&&(results||query)){
      e.preventDefault()
      if(results)setView(results)
      else {show();search.current.focus()}
    }else if(query&&field&&e.key==='Enter'){
      e.preventDefault()
      if(!current)enter.current=true
      else if(page.messages.length)locate(hit||page.messages[0].id)
    }else if(query&&(e.key==='ArrowDown'||e.key==='ArrowUp')){
      e.preventDefault()
      const buttons=Array.from(box.current.querySelectorAll('.room-hit'))
      const down=e.key==='ArrowDown'
      const index=field?(down?0:buttons.length-1):buttons.indexOf(e.target)+(down?1:-1)
      const target=buttons[index]||search.current
      target.focus()
    }
  }
  const hiddenUnread=latest&&page.unread>pending.length
  const canSend=latest&&!hiddenUnread&&watching&&row.send&&page.jid&&!seatPending(row)&&['online','syncing','waiting'].includes(row.phase)
  useEffect(()=>{
    if(review&&!review.outcome&&!busy&&!canSend)
      setReview({...review,outcome:'本次确认已失效，草稿已保留。恢复接收后请重新核对。'})
  },[review,busy,canSend])
  useEffect(()=>{
    // History stays pinned. Only fetch its unread count if the inbox filtered this room out.
    if(!active||!current||backfill.active||!latest&&liveUnread!=null)return
    let live=true
    request({}).then(r=>{
      if(!live)return
      // Revisions span rooms and local windows. Refresh receipts in place while reading.
      const keepScroll=!!preview||!atBottom.current
      if(!latest||keepScroll&&r.through!==page.through)return defer(r.unread)
      defer(null);setPage({...r,view,keepScroll})
    }).catch(e=>{if(live)notify(e.message)})
    return ()=>{live=false}
  },[active,watching,revision,view,backfill.active])
  function type(text) {
    local.clear()
    if(incoming!==null) return setIncoming(text)
    drafts.type(text)
  }
  useEffect(()=>{
    let live=true
    const timer=setTimeout(()=>request(params).then(r=>{
      if(!live)return
      if(!page){
        drafts.load(r.draft)
        const saved=quotes.get(quoteKey)
        if(saved&&watching&&saved.message.ticket===row.ticket&&saved.draft===r.draft)setQuoted(saved.message)
      }
      defer(null);setPage({...r,view})
    }).catch(e=>{if(live)notify(e.message)}),query?140:0)
    return ()=>{live=false;clearTimeout(timer)}
  },[view,enabled,reload,updates])
  useLayoutEffect(()=>{
    if(!current||backfill.active)return
    if(enter.current){
      enter.current=false
      if(query&&page.messages.length)return locate(page.messages[0].id)
    }
    if(view.anchor||hit){
      located.current?.scrollIntoView({block:'center'})
      located.current?.focus({preventScroll:true})
      return
    }
    if(!latest){box.current.scrollTop=0;return}
    if(!page.keepScroll)box.current.scrollTop=box.current.scrollHeight
  },[page,current])
  useLayoutEffect(()=>{
    if(!active||preview||!latest||backfill.active)return
    if(!deferred&&(!enabled||!page.enabled||!pending.length||hiddenUnread))return
    const el=box.current
    const stop=()=>{
      window.removeEventListener('focus',read)
      document.removeEventListener('visibilitychange',read)
      el.removeEventListener('scroll',read)
    }
    const read=()=>{
      if(document.hidden||!document.hasFocus()||!el.clientHeight||el.scrollTop+el.clientHeight+4<el.scrollHeight)return
      stop()
      if(deferred)return show()
      const last=Math.max(...pending.map(m=>m.id))
      request({op:'read',last}).then(refresh).catch(e=>notify(e.message))
    }
    window.addEventListener('focus',read)
    document.addEventListener('visibilitychange',read)
    el.addEventListener('scroll',read)
    read()
    return stop
  },[page,current,enabled,backfill.active,deferred,active,preview])
  async function readPending() {
    setBusy(true)
    try {
      await request({op:'read',last:pending.at(-1).id})
      show('',0,page.more);refresh()
    } catch(e){notify(e.message)} finally{setBusy(false)}
  }
  const text=incoming??drafts.draft
  const withCaption=!!attachment&&!!selection.caption
  const caption=withCaption?text.trim():''
  const invalidCaption=withCaption&&(!caption||caption.length>1024)
  const canAttach=!!fileGrant&&canSend&&incoming===null&&!busy&&!attachment&&!quoted
  async function stageFiles(files){
    if(!files.length||!fileGrant||busy)return
    if(quoted)return notify('请先取消在线引用，再添加附件。')
    if(attachment)return notify('请先移除现有群附件。')
    if(!canAttach)return notify('请先回到最新会话的回复草稿。')
    if(files.length!==1)return notify('每次只能添加一个群附件。')
    setBusy(true);notify('')
    try{
      const file=await attachmentData(files[0])
      if(mounted.current)select({ticket:fileGrant,file})
    }catch(e){notify(e.message)}
    finally{setBusy(false)}
  }
  async function prepare(){
    if(busy||!canSend||invalidCaption||incoming!==null||(!attachment&&!text.trim()))return
    setBusy(true)
    try{
      if(await drafts.flush()===false||!mounted.current)return
      const proof={role,account,ticket:row.ticket,id,jid:page.jid,expectedDraft:text,through:page.through,quoteId:quoted?.id}
      if(attachment)proof.file={...attachment,caption}
      const preview=await call('seat.prepare',proof)
      if(mounted.current)setReview({proof,row,preview,other:page.needsReview&&!preview.unconfirmedAt})
    }catch(e){notify(e.message);sync(x=>x+1)}
    finally{setBusy(false)}
  }
  async function submit(verified){
    if(busy||!canSend)return
    setBusy(true)
    try{
      const result=await submitSeat(review,verified).catch(e=>({error:e.message}))
      refresh()
      if(!mounted.current)return
      if(['sent','checked_sent','checked_failed'].includes(result.phase)){
        setReview(null)
        if(result.phase!=='checked_failed'){select(null);setQuoted(null)}
        notify(result.phase==='sent'?'已提交群消息，送达和已读以平台回执为准。':'已登记手机核对结果，未发送消息。')
        const data=await request({})
        if(mounted.current){
          drafts.load(data.draft);setPage({...data,view})
          if(review.preview.unconfirmedAt)updateCopies(x=>x+1)
        }
      }else{
        sync(x=>x+1)
        const note=result.phase==='failed'?(review.proof.file?'未发出，附件仍在当前会话中。':'未发出，草稿已保留。'):review.preview.unconfirmedAt?'未能登记核对结果。':'请先在手机核对，不会自动重发。'
        setReview({...review,outcome:note+(result.error||'')})
      }
    }catch(e){notify('操作已完成，暂时无法刷新会话。'+e.message)}
    finally{setBusy(false)}
  }
  async function record(e) {
    e.preventDefault()
    if(!text.trim()||busy||attachment||quoted)return
    setBusy(true)
    try {
      const outgoing=incoming===null
      const r=await drafts.record(local,outgoing,(expectedDraft,_,recoveryKey)=>request({op:'record',text,outgoing,sender,expectedDraft,recoveryKey,receiptOnly:true}))
      if(!r)return
      if(!outgoing)setIncoming(null)
      else if(page.needsReview)updateCopies(x=>x+1)
      show();refresh()
    } catch(e){ notify(e.message) } finally {setBusy(false)}
  }
  const older=current&&!unreadOnly&&page.more&&<button class="link older" onClick={()=>show(query,offset+50,false,view.pinned)}>更早的消息</button>
  const unread=liveUnread??pendingUnread??page?.unread
  const badge=unread>0&&<span role="status">{unread} 条未读</span>
  return <section class="chat-center" onKeyDown={navigate} {...fileDrop(canAttach,stageFiles)}>
    <header class="chat-bar">
      <button class="icon mobile-list" aria-label="会话列表" onClick={()=>setDrawer('list')}><List/></button>
      <h2 title={page?.title}>{page?.title||page?.name}</h2><span class="status">{account} · #{id}</span><small>未关联客户档案</small>
      {role!=='third'&&page&&<SeatHistory {...{role,account,id,notify}} name={page.name} readOnly={!enabled||!page.enabled}
        done={()=>{show();refresh()}}/>}
      <label class="find"><Search/><input ref={search} class="room-find" type="search" aria-label="查找历史消息" aria-keyshortcuts="Control+F Meta+F"
        placeholder="查找历史消息" maxLength={240} value={query} title="Ctrl+F 查找发言人或原文，↑↓ 选择，Enter 查看上下文"
        onBlur={()=>enter.current=false} onInput={e=>{enter.current=false;show(e.currentTarget.value)}}/></label></header>
    {role!=='third'&&!trial&&enabled&&page?.enabled&&page.jid&&<SeatStatus key={row?.ticket} {...{row,page,id,watching,directory,manage,notify}} backfill={!busy&&backfill.start}/>}
    {backfill.dialog}
    {backfill.link}
    {hiddenUnread&&enabled&&page.enabled&&<button type="button" class="link seat-unread" onClick={()=>show('',0,true)}>按接收顺序查看 {page.unread} 条未读</button>}
    {(offset>0||query||unreadOnly||view.pinned)&&<div class="room-history">
      {query&&<small role="status">{current&&(offset||page.more?'本页 ':'')+page.messages.length+' 条结果'}</small>}
      {results&&<button class="link" onClick={()=>setView(results)}><Undo/>返回搜索结果</button>}
      {older}
      {current&&offset>0&&<button class="link" onClick={()=>show(query,offset-50,false,view.pinned)}>较新的消息</button>}
      <button class="link" aria-label="返回最新" onClick={()=>show()}><ArrowDown/>返回最新{badge}</button>
    </div>}
    <div class="messages" ref={box} aria-busy={!current}>
      {latest&&older}
      {current&&page.messages.map(m=><div key={m.id} class={'message'+(m.outgoing?' outgoing':'')+(m.id===view.anchor?' chat-anchor':'')}
        ref={m.id===view.anchor?located:null} tabIndex={m.id===view.anchor?-1:null}>
        <div>
          {m.filename&&<button class="chat-attachment" aria-expanded={preview===m.id}
            onClick={()=>setPreview(preview===m.id?0:m.id)}>
            <FileLabel item={m} query={query}/><ChevronDown/>
          </button>}
          {highlight(messageBody(m),query)}
          {preview===m.id&&<Attachment room={request} id={m.id} inline/>}
        </div>
        {ticket&&m.canQuote&&!attachment&&incoming===null&&!backfill.active&&<button class="icon bubble-tools"
          title="在线引用回复" aria-label="在线引用回复" disabled={busy} onClick={()=>reply(m)}><Undo/></button>}
        <time>{highlight(m.sender,query)} · {m.time}{m.outgoing&&m.delivery&&<strong class="seat-delivery"><Receipt delivery={m.delivery}/></strong>}
          {query&&<button class="link room-hit" ref={m.id===hit?located:null} onClick={()=>locate(m.id)}>查看上下文</button>}</time>
      </div>)}
      {current&&unreadOnly&&enabled&&page.enabled&&pending.length>0&&<button class="link older" disabled={busy} onClick={readPending}>
        标记本页 {pending.length} 条已读{page.more?'，继续阅读':''}
      </button>}
      {current&&!page.messages.length&&<p class="empty">{unreadOnly?'暂无未读':query?'没有匹配记录':'暂无消息'}</p>}
    </div>
    {deferred&&latest&&<button class="link chat-latest" aria-label="查看最新记录" onClick={()=>show()}><ArrowDown/>查看最新记录{badge}</button>}
    {latest&&!deferred&&<div class="chat-jump">
      <button class="icon" aria-label="回到底部" title="回到底部" onClick={()=>{box.current.scrollTop=box.current.scrollHeight}}><ArrowDown/></button>
    </div>}
    {quoted&&<ReplyBar message={quoted} name={' '+quoted.sender} disabled={busy}
      locate={()=>setView({query:'',anchor:quoted.id,pinned:true})}
      cancel={()=>{setQuoted(null);editor.current.focus()}}/>}
    {page && (page.enabled && enabled ? <form class="compose" onSubmit={record}>
      {local.statusLine(record)}
      {page.deliveryWarning&&<div class="seat-warning" role="status">{page.deliveryWarning}</div>}
      {incoming===null&&drafts.copies()}
      {incoming===null && drafts.notice}
      {incoming!==null&&role!=='third'&&<input class="control" placeholder="群内发言人" value={sender} maxLength={120} required onInput={e=>setIncoming(incoming,e.currentTarget.value)}/>}
      <textarea ref={editor} data-chat-draft={incoming===null?'':null} aria-label={incoming===null?'回复草稿':'来信原文'}
        placeholder={incoming===null?'输入回复草稿':'录入来信原文'} rows={3} value={text} maxLength={16000} readOnly={busy} aria-invalid={invalidCaption}
        onKeyDown={e=>{
          if(e.key!=='Enter'||!(e.ctrlKey||e.metaKey)||e.shiftKey||e.altKey||e.isComposing||e.keyCode===229)return
          e.preventDefault()
          if(!e.repeat)prepare()
        }}
        onInput={e=>type(e.currentTarget.value)} onBlur={drafts.flush} onPaste={fileGrant&&incoming===null?pasteFiles(stageFiles):null}/>
      {fileGrant&&!quoted&&incoming===null&&<input type="file" hidden ref={picker} accept={fileTypes} aria-label="选择群附件"
        onChange={e=>{stageFiles(e.currentTarget.files);e.currentTarget.value=''}}/>}
      {attachment?<div class="seat-file">
        <FileUp/>
        <div><strong>{attachment.filename}</strong>
          <label class="seat-caption"><input type="checkbox" checked={withCaption} disabled={busy}
            onChange={e=>select({...selection,caption:e.currentTarget.checked})}/>将回复草稿作为附件说明</label>
          <small role="status" class={invalidCaption?'seat-caption-error':''}>{!withCaption?'仅发送附件，保留文字草稿。':
            !caption?'请在上方输入说明。':caption.length+' / 1024 字'+(caption.length>1024?'，请缩短说明。':/\.(mp3|wav)$/i.test(attachment.filename)?' · 音频将作为文件发送':'')}</small>
        </div>
        <button type="button" class="icon" aria-label="移除群附件" disabled={busy} onClick={()=>select(null)}><X/></button>
        <button type="button" class="btn chat-send" disabled={busy||!canSend||invalidCaption} title={latest?'核对群编号和文件':'请先返回最新记录'} onClick={prepare}>核对附件</button>
      </div>:<div class="chat-reply-actions">
        {fileGrant&&!quoted&&incoming===null&&<button type="button" class="link" title="选择、粘贴或拖入附件，可附说明，最多 8 MiB。切换会话后需重选。" disabled={busy||!canSend} onClick={()=>picker.current.click()}>
          <FileUp/>{page.needsFileReview?'核对上次附件':'群附件'}
        </button>}
        {!quoted&&<button type="button" class="link" disabled={busy} onClick={()=>{local.clear();setIncoming(incoming===null?'':null)}}>
          {incoming===null?<><Notebook/>记录来信</>:<><X/>取消来信</>}
        </button>}
        <small>{quoted?'Ctrl + Enter 核对引用和回复':trial?'云端临时记录，不外发':watching?'记录仅保存在本机':'仅本机，不外发'}</small>
        {!quoted&&<button class="btn primary" disabled={busy||!text.trim()}>{incoming===null?'记录回复':'保存来信'}</button>}
        {watching&&row.send&&incoming===null&&<button class="btn chat-send" type="button"
          aria-keyshortcuts="Control+Enter Meta+Enter" title={latest?'核对账号、群编号和内容 · Ctrl + Enter':'请先返回最新记录'} disabled={busy||!text.trim()||!canSend} onClick={prepare}>
          <Send/>{page.needsFileReview?'在线发送':page.needsReview?'核对上次发送':page.deliveryWarning?'重新发送':'在线发送'}
        </button>}
      </div>}
    </form>:<ReadOnlyDraft draft={drafts.draft} incoming={incoming} deleted={deleted}/>)}
    {review&&active&&review.row.ticket===row?.ticket&&<SeatSend {...{busy,submit}} item={review} close={()=>setReview(null)}>
      {review.proof.file&&!/\.(pdf|xlsx)$/i.test(review.proof.file.filename)&&<Attachment content={review.proof.file}/>}
    </SeatSend>}
    {drafts.dialog}
  </section>
}

function ExportChat({account,threadId}) {
  const [count,setCount]=useState(null)
  const [busy,setBusy]=useState(false)
  const [error,setError]=useState('')
  const [result,setResult]=useState(null)
  const stop=useRef(false)
  useEffect(()=>()=>{stop.current=true},[])
  async function prepare() {
    setBusy(true);setError('');setCount(0);setResult(null);stop.current=false
    const parts=['[']
    let after=0,max=0,total=0
    try {
      do {
        const page=await call('assistant.export',{threadId,after,max})
        if(stop.current)return
        max=page.max;after=page.after
        if(page.rows.length) {
          parts.push(new Blob([total?',':'',JSON.stringify(page.rows).slice(1,-1)]))
          total+=page.rows.length;setCount(total)
        }
      } while(after)
      if(total)setResult(new Blob([...parts,']'],{type:'application/json'}))
    } catch(e) {setError(e.message)} finally {setBusy(false)}
  }
  return <>
    <h3>导出助理 {account} 的会话</h3>
    <p>范围为此助理全部在档、未排除客户的本机消息。包含原文、译文、消息索引、来源编号及附件名称和大小。不会导出草稿、已清理记录和附件内容。</p>
    <small>导出文件为未加密 JSON，请妥善保管。关闭窗口可停止准备。</small>
    {error&&<p role="alert">{error}</p>}
    {count!==null&&!error&&<p role="status">{busy?'正在整理':'已准备'} {count} 条</p>}
    {result?<button class="btn primary" onClick={()=>downloadFile('助理会话-'+threadId+'.json',result,result.type)}>下载记录</button>:
      <button class="btn" disabled={busy} onClick={prepare}>准备导出</button>}
  </>
}

function ChatCategories({customerId,afterChange}) {
  const [lists,setLists]=useState([])
  const [name,setName]=useState('')
  const [error,setError]=useState('')
  const load=()=>call('assistant.lists',{customerId}).then(setLists)
  useEffect(()=>{load().catch(e=>setError(e.message))},[])
  async function change(item) {
    setError('')
    try {
      const list=item?.id||(await call('customers.category',{op:'create',name})).id
      await call('customers.category',{op:item?.member?'remove':'add',list,ids:[customerId]})
      setName('');await load();await afterChange(null,'metadata')
    } catch(e) {setError(e.message)}
  }
  return <>
    <small>可加入多个客户名单。名单随客户档案共享，各助理的消息和草稿仍然独立。</small>
    <div class="chat-results">{lists.map(x=><button key={x.id} aria-pressed={x.member} onClick={()=>change(x)}>
      {x.member&&<Check/>}{x.name}{x.member?' · 点击移出':' · 点击加入'}
    </button>)}</div>
    <input placeholder="新名单名称" maxLength={80} value={name} onInput={e=>setName(e.currentTarget.value)}/>
    <button class="btn" disabled={!name.trim()} onClick={()=>change(null)}>创建并加入名单</button>
    {error&&<p role="alert">{error}</p>}
  </>
}

// Decode the host's recording into the same mono WAV format on both desktop hosts.
async function voiceFile(chunks) {
  const rate=16000
  const audio=await new OfflineAudioContext(1,1,rate).decodeAudioData(await new Blob(chunks).arrayBuffer())
  const samples=audio.getChannelData(0).subarray(0,rate*240)
  if(!samples.length||samples.length*2+44>8388608) throw new Error('invalid recording')
  const wave=new DataView(new ArrayBuffer(44+samples.length*2))
  function label(at,s){for(let i=0;i<s.length;i++)wave.setUint8(at+i,s.charCodeAt(i))}
  label(0,'RIFF');wave.setUint32(4,wave.byteLength-8,true);label(8,'WAVEfmt ')
  wave.setUint32(16,16,true);wave.setUint16(20,1,true);wave.setUint16(22,1,true)
  wave.setUint32(24,rate,true);wave.setUint32(28,rate*2,true);wave.setUint16(32,2,true);wave.setUint16(34,16,true)
  label(36,'data');wave.setUint32(40,samples.length*2,true)
  for(let i=0;i<samples.length;i++)wave.setInt16(44+i*2,Math.max(-1,Math.min(1,samples[i]))*32767,true)
  return new File([wave],'voice-'+Date.now()+'.wav',{type:'audio/wav'})
}

function Voice({save,stage,busy,online}) {
  const active=useRef(null)
  const [state,setState]=useState('')
  const [seconds,setSeconds]=useState(0)
  const [error,setError]=useState('')
  function stop(discard=false) {
    const current=active.current
    if(!current)return
    clearInterval(current.timer)
    if(discard){
      active.current=null
      if(current.url)URL.revokeObjectURL(current.url)
      setState('');setSeconds(0)
    } else setState('准备试听')
    if(current.recorder?.state==='recording')current.recorder.stop()
    current.stream?.getTracks().forEach(track=>track.stop())
  }
  useLayoutEffect(()=>{
    const discard=()=>stop(true)
    const hidden=()=>{if(document.hidden)discard()}
    window.addEventListener('nexus-lock',discard)
    document.addEventListener('visibilitychange',hidden)
    return ()=>{
      window.removeEventListener('nexus-lock',discard)
      document.removeEventListener('visibilitychange',hidden)
      discard()
    }
  },[])
  async function start(e) {
    if(!e.isTrusted||active.current)return
    if(!navigator.mediaDevices?.getUserMedia||!window.MediaRecorder||!window.OfflineAudioContext)
      return setError('当前窗口不支持录音。请返回并选择 MP3 或 WAV 文件。')
    const current=active.current={}
    setError('');setState('等待麦克风授权')
    try {
      const stream=await navigator.mediaDevices.getUserMedia({audio:{channelCount:1}})
      if(active.current!==current){stream.getTracks().forEach(t=>t.stop());return}
      current.stream=stream
      const recorder=current.recorder=new MediaRecorder(stream,{audioBitsPerSecond:48000})
      const chunks=[]
      recorder.ondataavailable=e=>{if(e.data.size)chunks.push(e.data)}
      recorder.onerror=()=>{if(active.current===current){stop(true);setError('录音中断，请重试。')}}
      recorder.onstop=async()=>{
        if(active.current!==current)return
        clearInterval(current.timer);stream.getTracks().forEach(t=>t.stop())
        try {
          const file=await voiceFile(chunks)
          if(active.current!==current)return
          current.file=file;current.url=URL.createObjectURL(file);setState('试听')
        } catch {if(active.current===current){stop(true);setError('录音为空、过长或无法播放，请重新录制。')}}
      }
      recorder.start()
      setState('录音中')
      const started=Date.now()
      current.timer=setInterval(()=>{
        const elapsed=Math.floor((Date.now()-started)/1000)
        setSeconds(elapsed)
        if(elapsed>=240)stop()
      },500)
    } catch {
      if(active.current===current){stop(true);setError('没有获得麦克风权限或设备不可用。可返回并选择音频文件。')}
    }
  }
  return <>
    <h3>录制本机语音</h3>
    <p>点「开始录音」才会请求麦克风。每段最多 4 分钟、8 MiB。「确认保存录音」只记录在本机。</p>
    {stage&&online&&<small>要发语音，请将录音加入回复草稿，保留空白正文，再点「在线发送」核对。需开启媒体权限。</small>}
    {!state?<button class="btn primary" data-nexus-record="true" onClick={start}>开始录音</button>:<>
      <p role="status">{state} · {seconds} 秒</p>
      {state==='试听'&&<audio controls src={active.current.url}/>}
      <div class="form-actions">
        <button class="btn" disabled={busy} onClick={()=>stop(true)}>丢弃录音</button>
        {state==='录音中'&&<button class="btn primary" onClick={()=>stop()}>停止录音</button>}
        {state==='试听'&&stage&&<button class="btn" disabled={busy} onClick={()=>stage(active.current.file)}>加入当前回复草稿</button>}
        {state==='试听'&&<button class="btn primary" disabled={busy} onClick={()=>save(active.current.file)}>确认保存录音</button>}
      </div>
    </>}
    {error&&<p role="alert">{error}</p>}
  </>
}

function movableTools(pane) {
  const dialog=pane.closest('dialog'),header=dialog.querySelector('header')
  header.title='拖动调整位置，双击还原'
  const position=(x,y)=>{
    Object.assign(dialog.style,{margin:'0',left:Math.max(0,Math.min(innerWidth-dialog.offsetWidth,x))+'px',
      top:Math.max(0,Math.min(innerHeight-dialog.offsetHeight,y))+'px'})
  }
  const contain=()=>{if(dialog.style.margin) position(dialog.offsetLeft,dialog.offsetTop)}
  const inside=e=>{
    if(e.target!==dialog)return
    const r=dialog.getBoundingClientRect()
    if(e.clientX>=r.left&&e.clientX<=r.right&&e.clientY>=r.top&&e.clientY<=r.bottom)e.stopImmediatePropagation()
  }
  dialog.addEventListener('click',inside,true)
  const resize=new ResizeObserver(contain)
  resize.observe(dialog)
  window.addEventListener('resize',contain)
  header.ondblclick=()=>dialog.removeAttribute('style')
  header.onpointerdown=e=>{
    if(e.button!==0||e.target.closest('button'))return
    const rect=dialog.getBoundingClientRect(),x=e.clientX-rect.left,y=e.clientY-rect.top
    header.setPointerCapture(e.pointerId)
    header.onpointermove=ev=>{if(header.hasPointerCapture(ev.pointerId))position(ev.clientX-x,ev.clientY-y)}
  }
  return ()=>{ resize.disconnect();window.removeEventListener('resize',contain);dialog.removeEventListener('click',inside,true) }
}

function DraftPlan({threadId,customerId,account,draft,afterChange,notify,review}) {
  const [body,setBody]=useState(draft)
  const [translated,setTranslated]=useState({text:'',original:draft})
  const translation=translated.text
  const stale=!!translation.trim()&&translated.original!==body
  const [file,setFile]=useState(null)
  const [loading,setLoading]=useState(false)
  const [error,setError]=useState('')
  const [targets,setTargets]=useState([])
  const [status,setStatus]=useState({})
  const [preview,setPreview]=useState(false)
  const saved=targets.filter(c=>status[c.threadId]==='已存为草稿').length
  const select=contact=>setTargets(targets.some(t=>t.threadId===contact.threadId)?
    targets.filter(t=>t.threadId!==contact.threadId):[...targets,contact])
  async function stage(contact) {
    const key=contact.threadId
    setStatus(s=>({...s,[key]:'保存中'}))
    try {
      await call('assistant.message',{threadId,customerId,account,op:'stage',target:key,targetCustomer:contact.id,targetVersion:contact.version,
        lastId:contact.lastId,value:translation.trim()||body.trim(),file})
      setStatus(s=>({...s,[key]:'已存为草稿'}))
    } catch(e){setStatus(s=>({...s,[key]:e.message}));return}
    await afterChange(null,'metadata').catch(()=>notify('已保存，请重新打开会话查看草稿。'))
  }
  return <>
    <small>仅限助理 {account} 的已读会话。请逐个核对，确认后只保存草稿，不会发送。</small>
    {preview?<>
      <small>已存 {saved} / {targets.length} 份。全部保存后可逐条打开核对，也可从通讯录的“待处理草稿”继续。</small>
      {(body||translation)&&<div class="as-preview">{body}{translation.trim()&&<><hr/>将保存下面的译文{'\n'}{translation}</>}</div>}
      {file&&<p>草稿附件 · {file.filename} · {Math.ceil(file.size/1024)} KiB</p>}
      {targets.map(c=>{
        const state=status[c.threadId]
        return <div class="chat-plan" key={c.threadId}>
          <span>{c.name} · {c.phone}</span>
          {state==='已存为草稿'||state==='保存中'?<>
            <small>{state}</small>
            {saved===targets.length&&<button class="btn" onClick={()=>review(c)}>打开这份草稿</button>}
          </>:<>
            <button class="btn" onClick={()=>stage(c)}>{state?'重试保存':'确认保存草稿'}</button>
            {state&&<small role="alert">{state}</small>}
          </>}
        </div>
      })}
      {!Object.keys(status).length&&<button class="btn" onClick={()=>setPreview(false)}>修改计划</button>}
    </>:<>
      <label class="field">原文<textarea maxLength={16000} value={body} onInput={e=>setBody(e.currentTarget.value)}/></label>
      <label class="field">手工译文（填写后使用译文）<textarea maxLength={16000} value={translation}
        onInput={e=>setTranslated({text:e.currentTarget.value,original:body})}/></label>
      {stale?<small role="alert">原文已修改，请核对或清空旧译文。
        <button class="link" onClick={()=>setTranslated({...translated,original:body})}>已核对，沿用译文</button></small>:
        <small>需要逐份翻译时，请先保存原文，再打开对应会话点「翻译草稿」。</small>}
      <label class="field">可选附件（每份草稿一件，最多 8 MiB）
        <input type="file" accept={fileTypes} disabled={loading} onChange={async e=>{
          const item=e.currentTarget.files[0]
          e.currentTarget.value=''
          if(!item)return
          setError('');setFile(null)
          if(!item.size||item.size>8388608)return setError('请选择不超过 8 MiB 的非空文件。')
          setLoading(true)
          try {setFile({filename:item.name,size:item.size,data:await fileBase64(item)})}
          catch(err){setError(err.message)}finally{setLoading(false)}
        }}/>
      </label>
      {file&&<p>{file.filename} <button class="link" onClick={()=>setFile(null)}>移除附件</button></p>}
      {error&&<small role="alert">{error}</small>}
      <ChatSearch forward threadId={threadId} account={account} targets={targets.map(t=>t.threadId)} pick={select}/>
      <button class="btn primary" disabled={loading||stale||(!file&&!body.trim())||!targets.length} onClick={()=>setPreview(true)}>预览 {targets.length} 个草稿</button>
    </>}
  </>
}
