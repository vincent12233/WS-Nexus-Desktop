import { useEffect, useMemo, useRef, useState } from 'preact/hooks'
import { call, trial } from './api.js'
import { Page, Tabs, Modal, Empty, Pager, CustomerPicker, downloadFile } from './modules.jsx'
import { Copy, FileUp, Languages, Files, Search, Settings, ArrowRight, History } from './icons.js'
import { generalModes, privateModes } from './data.js'
import { LayoutSuggestions } from './desk.jsx'
import { PhoneUnlock } from './phone-unlock.jsx'
import { chatRows, phoneOf, readChatExport } from './chat-export.js'
import { localPrefix, localTask, ModelDiscovery, LocalCall, remoteProvider, remoteTask, RemoteCall, RemoteCatalog } from './local-model.jsx'
import { Sweep } from './sweep.jsx'
import { FillReview } from './fill-review.jsx'
import { LegacyMessages } from './legacy-messages.jsx'
import './assistant.css'

const fieldNames={city:'所在城市',job:'职业',years:'投资年限',age:'年龄',investor:'是否股民'}
const value=e=>e.currentTarget.value
const ask=(action,args)=>call('assistant.'+action,args)
const options=values=>values.map(x=><option key={x}>{x}</option>)
const accountOptions=accounts=>accounts.map(x=><option key={x.account} value={x.account}>助理 {x.account}</option>)
const fields=Object.entries(fieldNames).map(([key,text])=><option key={key} value={key}>{text}</option>)

export function fileBase64(file) {
  return new Promise((resolve,reject)=>{
    const reader=new FileReader()
    reader.onload=()=>resolve(reader.result.split(',')[1])
    reader.onerror=()=>reject(new Error('文件读取失败，请重新选择。'))
    reader.readAsDataURL(file)
  })
}
async function readText(file,limit) {
  if(file.size>limit) throw new Error('文件较大，请按会话或日期拆分。')
  if(file.name.toLowerCase().endsWith('.xlsx')) {
    const {sheets}=await call('customers.excel',{data:await fileBase64(file)})
    if(sheets.length!==1) throw new Error('请保留一张工作表后再读取。')
    return sheets[0].rows.map(row=>row.join('\t')).join('\n')
  }
  if(!/\.(txt|tsv|csv|md)$/i.test(file.name)) throw new Error('请选择文本或表格文件。')
  return file.text()
}

function useList(action,params,{active,revision,notify}) {
  const [data,setData]=useState(null)
  const dependency=JSON.stringify(params)
  useEffect(()=>{
    if(!active) return
    let live=true
    const timer=setTimeout(()=>ask(action,params).then(result=>{ if(live) setData({action,dependency,result}) })
      .catch(e=>{if(live) notify(e.message)}),params.query||params.text?160:0)
    return ()=>{ live=false;clearTimeout(timer) }
  },[active,revision,action,dependency])
  return data?.action===action&&data.dependency===dependency?data.result:null
}

export function Authorize({accounts,initial,close,refresh,go}) {
  const [record,setRecord]=useState(accounts.find(a=>a.account===initial)||accounts[0])
  const [error,setError]=useState('')
  const update=patch=>setRecord({...record,...patch})
  if(!record) return <Modal title="助理授权" close={close}><p>请先在账号管理添加普通助理。</p>
    <button class="btn" onClick={()=>{close();go('accounts')}}>账号管理</button></Modal>
  return <Modal title="助理授权与偏好" close={close}>
    <form class="as-form" onSubmit={async e=>{
      e.preventDefault()
      try { await ask('authorize',record);await refresh();close() } catch(e) { setError(e.message) }
    }}>
      <select aria-label="授权账号" value={record.account} onChange={e=>{setError('');setRecord(accounts.find(a=>a.account===value(e)))}}>
        {accountOptions(accounts)}
      </select>
      <p>这些设置只对当前助理生效。开启归档后仍需手动选择文件或确认本机接收，不会自动连接设备或在线模型。</p>
      {[['archive','允许导入一对一聊天记录','只导入你能提供的文字，包括已归档和未读的记录。不会向对方发送已读回执。'],
        ['media','允许接收私聊附件','单件上限 8 MiB。连接助理并开启媒体附件和持续接收后，可选自动采集会话头像。'],['model','允许 AI 分析当前助理的私聊','用于助手任务与多语言补档。在线调用或开启自动补档前，需另行确认范围和费用。'],
        ['block','拦截包含中文的助理回复']].map(([key,label,note])=>
        <label key={key}><input type="checkbox" checked={record[key]} onChange={e=>update({[key]:e.currentTarget.checked})}/>{label}{note&&<small>{note}</small>}</label>)}
      <div class="form-grid">
        <label>翻译偏好<select value={record.mode} onChange={e=>update({mode:value(e)})}>{options(['手动','双向','只收','只发','关闭'])}</select></label>
        <label>目标语言<input value={record.language} required maxLength={30} onInput={e=>update({language:value(e)})}/></label>
      </div>
      <small>只收表示仅翻译客户来信，只发表示仅翻译助理回复。也可以手工录入译文。</small>
      {error&&<p role="alert">{error}</p>}
      <div class="form-actions"><button class="btn primary">保存设置</button></div>
    </form>
  </Modal>
}

function Import({accounts,initial,openSettings,notify,refresh,active,go,demo}) {
  const [migration,migrate]=useState(null)
  const [account,setAccount]=useState(initial||accounts[0]?.account||'')
  const [phone,setPhone]=useState('')
  const [text,setText]=useState('')
  const [whatsapp,setWhatsapp]=useState(trial)
  const [mobile,mobileFile]=useState(null)
  const [chat,setChat]=useState(null)
  const [peer,setPeer]=useState('')
  const [order,setOrder]=useState('')
  const [preview,setPreview]=useState(null)
  const [offset,setOffset]=useState(0)
  const [progress,setProgress]=useState(0)
  const [confirmed,setConfirmed]=useState(false)
  const [busy,setBusy]=useState(false)
  const [error,setError]=useState('')
  const stop=useRef(false)
  const auth=accounts.find(x=>x.account===account)
  const assistant=peer&&chat?.speakers.find(x=>x!==peer)
  const locked=busy||!!preview||!!mobile
  useEffect(()=>{
    const pause=()=>{stop.current='closed'}
    window.addEventListener('nexus-lock',pause)
    return ()=>{pause();window.removeEventListener('nexus-lock',pause)}
  },[active])

  function identify(name) {
    if(!phone||phone===phoneOf(peer))setPhone(phoneOf(name))
    setPeer(name)
    setError('')
  }
  async function load(file) {
    if(!file)return
    setBusy(true);setText('');setChat(null);setError('')
    try {
      if(whatsapp) {
        setPeer('');setPhone('')
        if(!trial&&/\.wsphone$/i.test(file.name)){mobileFile(file);return}
        const data=await readChatExport(file)
        setChat({...data,name:file.name});setOrder(data.order)
      } else setText(await readText(file,4*1024*1024))
    } catch(e){setError(e.message)} finally{setBusy(false)}
  }
  function columns() {
    const rows=text.trim().split(/\r?\n/).filter(x=>x.trim()).map((line,i)=>{
      const parts=line.split('\t')
      if(parts.length<4) parts.splice(0,parts.length,...line.split(','))
      const [stamp,direction,external,...rest]=parts.map(x=>x.trim())
      if(!/^\d{4}-\d\d-\d\d \d\d:\d\d$/.test(stamp)||!['来信','回复'].includes(direction)||!external||!rest.join(''))
        throw new Error('第 '+(i+1)+' 行的时间、发言人、编号或原文不明确，请检查四列内容。')
      return {stamp,direction,external,body:rest.join(',')}
    })
    if(rows.length>1000)throw new Error('每批最多 1000 条，请按时间拆分。')
    return rows
  }
  async function prepare() {
    setBusy(true);setError('')
    try {
      if(!phone.trim())throw new Error('请填写对方的可信号码。')
      const rows=whatsapp?await chatRows(chat,peer,phone,order):columns()
      const target=whatsapp?phoneOf(phone):phone
      const destination=await ask('destination',{phone:target})
      setPreview({account,peer,assistant,phone:target,destination,generation:auth.generation,rows})
      setOffset(0);setProgress(0);setConfirmed(false)
    } catch(e){setError(e.message)} finally{setBusy(false)}
  }
  async function save() {
    const {rows,...source}=preview
    let done=0,linked=0,pending=0,duplicate=0
    setBusy(true);setProgress(0);setError('');stop.current=false
    try {
      while(done<rows.length) {
        if(stop.current)throw new Error('已停止导入。')
        const batch=rows.slice(done,done+1000)
        const r=await ask('import',{...source,rows:batch,privateConfirmed:confirmed})
        linked+=r.linked;pending+=r.pending;duplicate+=r.duplicate
        done+=batch.length;setProgress(done)
      }
      setPreview(null);setText('');setChat(null);setPeer('');setConfirmed(false)
      if(whatsapp)setPhone('')
      notify('已关联 '+linked+' 条，待关联 '+pending+' 条，重复 '+duplicate+' 条')
    } catch(e) {
      setError(e.message+(done?' 已处理 '+done+' 条。可重新保存，重复记录会跳过。':''))
    } finally {
      if(done&&stop.current!=='closed')await refresh().catch(e=>notify(e.message))
      setBusy(false)
    }
  }
  return <div class="module-split">
    <section class="as-form">
      {migration&&<LegacyMessages auth={migration} close={()=>migrate(null)} refresh={refresh} notify={notify}/>}
      <div class="toolbar">
        <strong>导入方式</strong>
        {[false,true].map(mode=><button key={String(mode)} class={'btn'+(whatsapp===mode?' primary':'')} disabled={locked}
          aria-pressed={whatsapp===mode} onClick={()=>{if(whatsapp!==mode){setPhone('');setWhatsapp(mode);setError('')}}}>{mode?'WhatsApp 私聊 TXT':'四列文本或表格'}</button>)}
        {!trial&&!demo&&<button class="btn" disabled={locked||!auth} onClick={()=>{
          if(auth.archive)migrate(auth)
          else openSettings(account)
        }}><History/>迁移旧库私聊</button>}
      </div>
      <div class="form-grid">
        <label>原助理账号<select disabled={locked} value={account} onChange={e=>{setAccount(value(e));setError('')}}>
          <option value="">选择助理</option>{accountOptions(accounts)}</select></label>
        <label>对方号码<input disabled={locked} value={phone} maxLength={40} onInput={e=>setPhone(value(e))} placeholder="保留区号及前导零"/></label>
      </div>
      {trial&&whatsapp&&<small>网页只用虚构样例。请在桌面版选择手机导出的 TXT 文件。</small>}
      {whatsapp&&chat&&<div class="field" role="status">
        <strong>来源文件 · {chat.name}</strong>
        <span>文字 {chat.rows.length} 条 · 跳过系统项 {chat.system} 条、媒体 {chat.media} 条</span>
        {preview&&<span>客户「{preview.peer}」来信 · 助理「{preview.assistant}」回复 · 首条时间 {preview.rows[0].stamp}</span>}
      </div>}
      {preview ? <>
        <strong>{preview.destination.id?'将归入客户 · '+preview.destination.name:'暂未匹配客户，将存入待关联'}</strong>
        <div class="module-table"><table><thead><tr><th>时间</th><th>方向</th><th>{whatsapp?'发言人':'编号'}</th><th>原文</th></tr></thead><tbody>
          {preview.rows.slice(offset,offset+50).map((row,i)=><tr key={i}><td>{row.stamp}</td><td>{row.direction}</td>
            <td>{whatsapp?(row.direction==='来信'?preview.peer:preview.assistant):row.external}</td><td class="as-text">{row.body}</td></tr>)}
        </tbody></table></div>
        <Pager offset={offset} total={preview.rows.length} onChange={setOffset}/>
        <label><input type="checkbox" disabled={busy} checked={confirmed} onChange={e=>setConfirmed(e.currentTarget.checked)}/>
          我已确认这是助理 {account} 和 {preview.phone} 的一对一私聊，发言方向正确</label>
        {preview.rows.length>1000&&<small>每 1,000 条保存一次。{busy?'已处理 '+progress+' / '+preview.rows.length+' 条':'停止时已保存的记录会保留，重新导入会跳过重复项。'}</small>}
      </> : <>
        {!whatsapp&&<label class="field">粘贴四列内容，每行一条。按时间、方向、编号、原文排列，省略表头。
          <textarea rows={9} disabled={busy} value={text} onInput={e=>setText(value(e))} placeholder={'2026-01-01 09:30,回复,A01,Which city do you live in?\n2026-01-01 09:31,来信,A02,Mumbai'}/>
        </label>}
        {mobile?<PhoneUnlock file={mobile} kind="chat" close={()=>mobileFile(null)} receive={data=>{
          setChat({...data.chat,name:mobile.name});setPeer(data.peer);setOrder(data.order);setPhone(data.phone)
        }}/>:trial&&whatsapp?<button class="btn" disabled={busy} onClick={()=>load(new File([
          '16/11/26, 9:30 AM - 助理: How long have you been investing?\n16/11/26, 9:31 AM - +12025550101: 3 saal\n16/11/26, 9:32 AM - +12025550101: <Media omitted>'
        ],'示例私聊.txt',{type:'text/plain'}))}>载入示例私聊</button>:<input aria-label={whatsapp?'选择 WhatsApp TXT 文件':'读取私聊文件'} type="file" disabled={busy}
          accept={whatsapp?'.txt,.wsphone,text/plain':'.txt,.tsv,.csv,.xlsx'} onChange={e=>{
            const file=e.currentTarget.files[0];e.currentTarget.value='';load(file)
          }}/>}
        {whatsapp&&chat&&<div class="form-grid">
          <label>文件中哪位是客户<select disabled={busy} value={peer} onChange={e=>identify(value(e))}>
            <option value="">请选择客户发言人</option>{chat.speakers.map(name=><option key={name} value={name}>{name}</option>)}</select>
            {assistant&&<small>助理 {account} 是「{assistant}」</small>}
          </label>
          {!chat.order&&<label>原文件日期顺序<select disabled={busy} value={order} onChange={e=>{setOrder(value(e));setError('')}}>
            <option value="">请对照手机聊天日期选择</option>
            <option value="dmy">日 / 月 / 年 · {chat.sample.dmy}</option>
            <option value="mdy">月 / 日 / 年 · {chat.sample.mdy}</option>
          </select><small>原日期 {chat.sample.original} 有两种读法，请确认后再预览。</small></label>}
        </div>}
      </>}
      {busy&&!preview&&<small role="status">正在整理聊天文字…</small>}
      {error&&<p role="alert">{error}</p>}
      <div class="form-actions">
        {preview&&<button class="btn" disabled={busy} onClick={()=>setPreview(null)}>返回修改</button>}
        {preview&&busy&&preview.rows.length>1000&&<button class="btn" onClick={()=>{stop.current=true}}>本批结束后停止</button>}
        {!auth?.archive?<button class="btn" disabled={busy} onClick={()=>openSettings(account)}>开启私聊归档</button>:
          <button class="btn primary" disabled={busy||(preview?!confirmed:whatsapp?!chat||!peer||!order:!text.trim())}
            onClick={preview?save:prepare}>{preview?'保存 '+preview.rows.length+' 条':'预览归档'}</button>}
      </div>
    </section>
    <aside class="module-side as-form"><h2>{whatsapp?'从 WhatsApp 导出':'归档范围'}</h2>
      {whatsapp?<><p>在手机上打开一对一聊天，选择「导出聊天记录」和「不附带媒体」。若拿到压缩包，请解压后选择 TXT 文件。桌面版也可选择手机工作台的 .wsphone 加密文件。</p>
        <p>最多 2 MiB、30,000 条。保留原文件的当地时间，两位年份按 20 开头识别。只出现两位发言人也可能是群聊，请核实。</p>
        <p>同一批聊天只选一种来源。TXT 没有设备消息编号，与设备或其他方式的记录可能重复。同一文件按时间、发言人、原文和出现次数去重。</p></>:
        <p>每次导入一个助理与一个号码的文字。请用制表符或英文逗号分隔，每批最多 1,000 条。</p>}
      <p>「来信」指客户说的话，「回复」指助理说的话。群聊和身份不明的内容请勿导入。</p>
      <p>没有匹配客户的记录会加密暂存。客户中心或群组监控建档后，进入「待核对」检查私聊问答。</p>
      {auth&&<p>此助理已保存 {auth.records} 条，待关联 {auth.pending} 条。</p>}
      {!!auth?.records&&!locked&&<button class="link" onClick={()=>go('enrich',{tab:'coverage',account})}>查看此助理的归档<ArrowRight/></button>}
    </aside>
  </div>
}

function ReviewHint({item,close,refresh,go,openChat}) {
  const [field,setField]=useState(item.field)
  const [text,setText]=useState(item.suggestion)
  const [replace,setReplace]=useState(false)
  const [error,setError]=useState('')
  const [busy,setBusy]=useState(false)
  const blocked=item.locked||item.excluded
  async function decide(result) {
    setBusy(true)
    try {
      await ask('resolve',{id:item.id,customerId:item.customerId,version:item.version,result,value:text,field,replace})
      await refresh();close()
    } catch(e){ setError(e.message);setBusy(false) }
  }
  return <Modal title={item.name+' · 助理 '+item.account} close={close}>
    <div class="as-form">
      {item.question&&<div class="as-evidence"><small>助理提问 #{item.questionId} · {item.asked}</small>{item.question}</div>}
      <div class="as-evidence received"><small>客户原文 #{item.messageId} · {item.time}</small>{item.answer}{item.translation&&<small>参考译文 · {item.translation}</small>}</div>
      <p>本机线索 · {item.reason}</p>
      {item.result?<p>{fieldNames[field]||'人工核对'} · {item.result==='keep'?'已保留原值':(item.original||'空白')+' → '+item.chosen}</p>:<>
        <div class="form-grid"><label>资料项<select value={field} onChange={e=>{setField(value(e));setText(value(e)===item.field?item.suggestion:'');setReplace(false)}}>
          <option value="">选择字段</option>{fields}</select></label>
          <label>新值<input maxLength={120} placeholder={field==='investor'?'是 / 否':field==='years'?'例如 3 年':'按原文修订'} value={text} onInput={e=>{setText(value(e));setReplace(false)}}/></label>
        </div>
        {field&&<label>{item[field]&&<input type="checkbox" checked={replace} onChange={e=>setReplace(e.currentTarget.checked)}/>}
          {item[field]?'原值「'+item[field]+'」 · 确认替换为「'+(text.trim()||'未填写')+'」':'当前为空，确认后写入'}</label>}
      </>}
      {blocked&&<p role="alert">档案已锁定或号码受保护，不能更新。</p>}
      {error&&<p role="alert">{error}</p>}
      <div class="toolbar">
        <button class="link" onClick={()=>{close();openChat(item.threadId)}}>打开原会话</button>
        <button class="link" onClick={()=>{close();go('customers',{customerId:item.customerId})}}>客户档案</button>
        <button class="link" onClick={()=>{close();go('tasks',{customerId:item.customerId})}}>安排跟进</button>
        <button class="link" onClick={()=>{close();go('assistant',{mode:'自动化管理',customerId:item.customerId})}}>拟定跟进建议</button>
      </div>
      <div class="form-actions">{item.result?
        item.canUndo?<button class="btn" disabled={busy} onClick={()=>decide('undo')}>撤销核对</button>:
          <small>{item.batched?'请从「审核历史」的「补档批次」整批撤销。':'档案已有后续变更，不能撤销。'}</small>:<>
        <button class="btn" disabled={busy} onClick={()=>decide('keep')}>拒绝建议</button>
        <button class="btn primary" disabled={busy||blocked||!field||!text.trim()||text.trim()===item[field]||!!item[field]&&!replace} onClick={()=>decide('accept')}>采纳并更新</button>
      </>}</div>
    </div>
  </Modal>
}

function ArchiveMessages({item,close,...props}) {
  const {account,phone}=item
  const [offset,setOffset]=useState(0)
  const [text,search]=useState('')
  const [direction,choose]=useState('')
  const data=useList('pending',{account,phone,offset,all:true,text,direction},props)
  function filter(setter,next){setOffset(0);setter(next)}
  return <Modal title={'助理 '+account+' · '+phone} close={close} wide>
    <div class="as-form as-originals">
      <p>本机已取回 {item.received} 条 · 来信 {item.received-item.outgoing} 条 · 回复 {item.outgoing} 条。按原消息时间从晚到早排列。</p>
      <div class="toolbar">
        <label class="find"><Search/><input type="search" aria-label="查找原文或消息编号" placeholder="查找原文或消息编号" maxLength={120} value={text} onInput={e=>filter(search,value(e))}/></label>
        <select aria-label="消息方向" value={direction} onChange={e=>filter(choose,value(e))}>
          <option value="">全部方向</option><option value="in">客户来信</option><option value="out">助理回复</option>
        </select>
        <small role="status">{data?'符合 '+data.total+' 条':'查询中…'}</small>
      </div>
      {data?.total===0&&<p>没有匹配的记录。<button class="link" onClick={()=>{search('');choose('');setOffset(0)}}>清除条件</button></p>}
      {data?.rows.map(x=><div class={'as-evidence'+(x.outgoing?'':' received')} key={x.id}>
        <small>{x.stamp} · {x.outgoing?'助理回复':'客户来信'} · 编号 {x.external}{!x.threadId?' · 待关联':''}</small>
        {x.cleared?'原文已从本机清理':x.body}
        {!x.cleared&&x.translation&&<small>参考译文 · {x.translation}</small>}
      </div>)}
      <Pager offset={offset} total={data?.total||0} onChange={setOffset}/>
    </div>
  </Modal>
}

function ArchiveCoverage({account,setAccount,accounts,retry,review,...props}) {
  const {active,go,openChat}=props
  const [offset,setOffset]=useState(0)
  const [query,setQuery]=useState('')
  const [kind,setKind]=useState('')
  const [source,setSource]=useState(null)
  const data=useList('coverage',{account,query,kind,offset},props)
  useEffect(()=>{if(data&&offset&&!data.rows.length)setOffset(0)},[data,offset])
  const totals=data?.rows[0],batch=data?.batch
  const auth=accounts?.find(x=>x.account===account)
  function change(setter,next) {setSource(null);setOffset(0);setter(next)}
  return <section class="as-coverage">
    <div class="toolbar">
      <select aria-label="归档助理" value={account} onChange={e=>change(setAccount,value(e))}>
        <option value="">全部助理</option>{accountOptions(accounts||[])}</select>
      <select aria-label="归档范围" value={kind} onChange={e=>change(setKind,value(e))}>
        <option value="">全部会话</option><option value="waiting">有待关联记录</option>
        <option value="review">有待核对线索</option><option value="cleared">含已清理记录</option>
      </select>
      <label class="find"><Search/><input type="search" placeholder="客户姓名或原号码" value={query} onInput={e=>change(setQuery,value(e))}/></label>
      {account&&<button class="btn" onClick={()=>go('automation',{tab:'batches',account})}>查看接收批次</button>}
    </div>
    <div class="as-counts">
      {[['会话',data?.total],['已取回',totals?.messages],['待关联',totals?.pending],['已清理',totals?.removed]].map(([label,n])=>
        <div key={label}><small>{label}</small><strong>{data?(n||0).toLocaleString():'…'}</strong></div>)}
    </div>
    <p>按助理和原号码汇总本机收到的记录，含已清理的编号。起止时间取自原消息，不代表平台完整历史。</p>
    {account&&<p><b>助理 {account}</b> · {auth?.state||'核对账号中'} · 归档导入{auth?.archive?'已允许':'未开启'}。
      {batch?'最近批次 · '+batch.source+' · '+batch.stamp+' · '+batch.state+' · 当时已关联 '+batch.applied+' · 待关联 '+batch.pending+' · 跳过 '+batch.skipped+
        (batch.reason?' · '+batch.reason:batch.skipped?'（重复记录或排除号码）':''):'当前绑定暂无接收批次。'}
    </p>}
    {!!data?.rows.length?<div class="module-table"><table><thead><tr>
      {['助理 · 客户','最早至最晚消息','已取回','匹配与核对','操作'].map(x=><th key={x}>{x}</th>)}
    </tr></thead><tbody>{data.rows.map(x=><tr key={x.account+'-'+x.phone}>
      <td><span class="status" data-account={x.account}>{x.account}</span> {x.name||'未关联'}<small>{x.phone}</small></td>
      <td>{x.first}<small>{x.last}</small></td>
      <td>{x.received} 条<small>来信 {x.received-x.outgoing} · 回复 {x.outgoing}{x.cleared?' · 已清理 '+x.cleared:''}</small></td>
      <td>已关联 {x.received-x.waiting} · 待关联 {x.waiting}
        {x.reason&&<small class="attention">{x.reason}</small>}
        <small>待核对 {x.review} · 已采纳 {x.accepted} · 已拒绝 {x.rejected}</small>
      </td>
      <td><div class="as-actions">
        <button class="link" onClick={()=>setSource(x)}>原文</button>
        {!!x.waiting&&!x.reason&&<button class="link" onClick={()=>retry(x)}>重试关联</button>}
        {!!x.threadId&&!x.inactive&&<>
          <button class="link" onClick={()=>openChat(x.threadId)}>打开会话</button>
          <button class="link" onClick={()=>go('customers',{customerId:x.customerId})}>客户档案</button>
          <button class="link" onClick={()=>review(x,false)}>待核对</button>
          {!!(x.accepted+x.rejected)&&<button class="link" onClick={()=>review(x,true)}>审核历史</button>}
        </>}
      </div></td>
    </tr>)}</tbody></table></div>:data&&<Empty>没有符合条件的本机私聊记录。</Empty>}
    <Pager offset={offset} total={data?.total||0} onChange={setOffset}/>
    {active&&source&&<ArchiveMessages {...props} item={source} close={()=>setSource(null)}/>}
  </section>
}

export async function scanConversation(scope,stop) {
  let added=0,scanned=0,after=0
  do {
    const r=await ask('analyze',{...scope,after})
    added+=r.added;scanned+=r.scanned;after=r.after
  } while(after&&!stop.current)
  return '已检查 '+scanned+' 条来信，新增 '+added+' 项待核对'
}

export function Enrich(props) {
  const {active,notify,go,refresh,target,openChat,factCount}=props
  const [tab,setTab]=useState('facts')
  const [settings,setSettings]=useState(null)
  const [account,setAccount]=useState('')
  const [query,setQuery]=useState('')
  const [field,setField]=useState('')
  const [offset,setOffset]=useState(0)
  const [threadId,setThread]=useState(0)
  const [item,setItem]=useState(null)
  const [scanning,setScanning]=useState(false)
  const stop=useRef(false)
  const accounts=useList('settings',{},props)
  const archive=['pending','all'].includes(tab)
  const data=useList(archive?'pending':'facts',{account,query,field,threadId,done:tab==='done',all:tab==='all',offset},{...props,active:active&&tab!=='import'&&tab!=='coverage'})
  useEffect(()=>{
    setThread(target?.threadId||0);setTab(target?.tab||'facts');setAccount(target?.account||'')
    setField('');setQuery('');setOffset(0);setItem(null);setSettings(target?.authorize?target.account:null)
  },[target])
  useEffect(()=>()=>{stop.current=true},[active])
  useEffect(()=>{
    if(data&&offset>0&&offset>=data.total)setOffset(Math.max(0,Math.ceil(data.total/50)-1)*50)
  },[offset,data?.total])
  async function scan() {
    setScanning(true);stop.current=false
    try {
      const message=await scanConversation({threadId,account},stop)
      await refresh();notify(message)
    } catch(e) {notify(e.message)} finally {setScanning(false)}
  }
  function review(row,done) {
    setTab(done?'done':'facts');setAccount(row.account);setThread(row.threadId);setOffset(0);setField('');setQuery('')
  }
  async function retry({phone,account,generation,target}) {
    try {
      const {linked}=await ask('link',{phone,account,generation,customerId:target})
      await refresh()
      notify(linked?'已关联 '+linked+' 条':'未找到唯一可用的客户，请核对号码、排除设置和账号状态。')
    } catch(e) {notify(e.message)}
  }
  return <Page title="智能补档" icon={Files} class="assistant-view" subtitle="私聊证据 · 仅补空白，冲突转人工核对"
    actions={<><button class="btn" onClick={()=>go('review')}>手工标记</button>
      {active&&!trial&&!props.demo&&!!accounts?.length&&<Sweep {...{accounts,account,review,refresh}} authorize={setSettings}/>}
      <button class="btn" onClick={()=>setSettings(account)}><Settings/>助理授权</button></>}>
    <Tabs items={[['facts','待核对',factCount],['done','审核历史'],['pending','待关联'],['coverage','归档核对'],['all','归档记录'],['import','导入私聊']]} value={tab}
      onChange={x=>{setTab(x);setOffset(0);setQuery('');setField('');if(x!=='facts'&&x!=='done')setThread(0)}}/>
    {tab==='coverage'?<ArchiveCoverage {...props} {...{account,setAccount,accounts,retry,review}}/>:tab==='import'?accounts&&(accounts.length?<Import key={account} {...props} accounts={accounts} initial={account} openSettings={setSettings}/>:
      <Empty><p>先在本机登记普通助理并选择接收范围，再回来开启私聊归档。无需提前创建客户。</p>
        <button class="btn" onClick={()=>go('accounts',{tab:'accounts',role:'assistant'})}>登记普通助理</button></Empty>):<>
      <div class="toolbar">
        <select aria-label="筛选助理" value={account} onChange={e=>{setAccount(value(e));setOffset(0);setThread(0)}}>
          <option value="">全部助理</option>{accountOptions(accounts||[])}</select>
        {!archive&&<select aria-label="资料项" value={field} onChange={e=>{setField(value(e));setOffset(0)}}><option value="">全部资料项</option>{fields}</select>}
        <label class="find"><Search/><input type="search" placeholder={archive?'搜索号码':'客户姓名或号码'} value={query} onInput={e=>{setQuery(value(e));setOffset(0)}}/></label>
        {!!threadId&&<button class="link" onClick={()=>{setThread(0);setOffset(0)}}>取消会话限定</button>}
        {tab==='facts'&&<button class="btn primary" onClick={scanning?()=>{stop.current=true}:scan}>{scanning?'停止扫描':'检查私聊问答'}</button>}
        {active&&!archive&&<FillReview rows={data?.rows} done={tab==='done'} names={fieldNames} busy={scanning} refresh={refresh} notify={notify}/>}
      </div>
      {!!data?.rows.length?<div class="module-table"><table><thead><tr>
        {['助理',archive?'号码':'客户',archive?'方向 · 编号':'资料项',archive?'原文':'核对建议','时间','操作'].map(x=><th key={x}>{x}</th>)}
      </tr></thead><tbody>{data.rows.map(x=><tr key={x.id}>
        <td><span class="status" data-account={x.account}>{x.account}</span></td>
        <td>{archive?x.phone:x.name}</td>
        <td>{archive?(x.outgoing?'回复':'来信')+' · '+x.external:fieldNames[x.field]||'需人工判断'}</td>
        <td class="as-text">{archive?<details><summary>{x.body.slice(0,50)}</summary>{x.body}</details>:
          <>{!x.result&&x.field&&x[x.field]&&x[x.field]!==x.suggestion&&<span class="status attention">有冲突</span>} {x.result?(x.result==='keep'?'已拒绝':'已采纳 · '+x.chosen):x.field?(x[x.field]||'未填写')+' → '+x.suggestion:x.answer}<small>{x.reason}</small></>}</td>
        <td>{x.stamp.slice(0,16)}</td>
        <td>{!archive?<button class="link" onClick={()=>setItem(x)}>{x.result?'查看':'核对'}<ArrowRight/></button>:
          x.inactive?'客户已归档':x.threadId?<button class="link" onClick={()=>openChat(x.threadId)}>打开会话</button>:
          <button class="link" onClick={()=>retry(x)}>重试关联</button>}</td>
      </tr>)}</tbody></table></div>:<Empty>{tab==='facts'?'还没有待核对线索。检查私聊问答，可找出有原文依据的候选资料。':
        tab==='pending'?'暂无等待关联的私聊。客户中心有对应档案后，会按可信号码匹配。':'暂无匹配记录'}</Empty>}
      <Pager offset={offset} total={data?.total||0} onChange={setOffset}/>
    </>}
    {active&&item&&<ReviewHint {...props} item={item} close={()=>setItem(null)}/>}
    {active&&settings!==null&&accounts&&<Authorize {...props} accounts={accounts} initial={settings} close={()=>setSettings(null)}/>}
  </Page>
}

const privatePrompts={翻译:'请翻译为',会话摘要:'概括近期对话及尚未处理的问题。',回复建议:'请提供一条待审核的回复草稿。',资料提取:'只核对有明确原文证据的客户资料。'}

const attachmentTypes='.xlsx,.xlsm,.xls,.txt,.md,.csv,.tsv,.json,.log,.xml,.html,.htm,.yaml,.yml'
async function readDocument(file) {
  const {name,size}=file,excel=/\.xls[xm]?$/i.test(name)
  if(!attachmentTypes.split(',').some(ext=>name.toLowerCase().endsWith(ext))) throw new Error('请使用 Excel、文本或 CSV 等支持的格式。')
  if(!size||size>(excel?10:2)*1024*1024) throw new Error(excel?'工作簿须非空且不超过 10 MiB。':'文本须非空且不超过 2 MiB。')
  const source=excel?(await call('customers.excel',{data:await fileBase64(file)})).sheets:
    [{name:'',rows:(await file.text()).replace(/\r\n?/g,'\n').split('\n',100001)}]
  const sections=source.filter(s=>s.rows.length).map(({name:sheet,rows})=>{
    if(rows.length>100000) throw new Error('每份文本或工作表最多读取 10 万行。')
    const lines=excel?rows.map(row=>row.map(cell=>cell.replace(/\r\n?|\n/g,'↵')).join('\t')):rows
    return {sheet,lines,from:1,to:lines.length,include:false}
  })
  if(!sections.length) throw new Error('没有可读取的内容。')
  const bytes=new Blob(sections.map(s=>s.lines.join('\n'))).size
  return {name,sections,bytes}
}

function selection(files) {
  let chars=0,error='',count=0
  const attachments=[]
  for(const {name,sections} of files) {
    const ranges=[]
    for(const {sheet,lines,from,to,include} of sections) {
      if(!include) continue
      if(!Number.isInteger(from)||!Number.isInteger(to)||from<1||from>to||to>lines.length) {
        error='请检查起止行，选取范围不能超出原文。'
        continue
      }
      const text=lines.slice(from-1,to).join('\n')
      if(!text.trim()||text.includes('\0')) error='选中的范围为空或含有无效字符，请重新选择。'
      chars+=text.length
      count++
      ranges.push({sheet,from,to,text})
    }
    if(ranges.length) attachments.push({name,ranges})
  }
  if(chars>60000||count>100) error='一次最多附带 100 段、6 万字，请缩小选取范围。'
  return {attachments,chars,error}
}

function RangePreview({section:{lines,from,to}}) {
  const [open,setOpen]=useState(false)
  return <details onToggle={e=>setOpen(e.currentTarget.open)}><summary>预览选取范围</summary>
    {open&&<div class="as-preview">{from>=1&&to>=from&&to<=lines.length?lines.slice(from-1,to).join('\n'):'请检查行号'}</div>}
  </details>
}

function Attachments({files,setFiles,selected,busy,setBusy}) {
  const [error,setError]=useState('')
  async function add(input) {
    if(busy||!input.length) return
    if(files.length+input.length>10) return setError('一次最多添加 10 份文件，请减少数量。')
    setBusy(true)
    const next=[...files],failures=[]
    let total=next.reduce((n,x)=>n+x.bytes,0)
    for(const file of input) {
      try {
        const doc=await readDocument(file)
        if(total+doc.bytes>6*1024*1024) throw new Error('解析后的文本合计不能超过 6 MiB，请先移除部分文件。')
        total+=doc.bytes
        next.push(doc)
      } catch(e) {failures.push(file.name+' · '+e.message)}
    }
    setFiles(next);setError(failures.join(' '));setBusy(false)
  }
  function update(doc,section,patch) {
    const sections=doc.sections.map(s=>s===section||!section?{...s,...patch}:s)
    setFiles(files.map(f=>f===doc?{...f,sections}:f))
  }
  return <fieldset class="as-files" disabled={busy}>
    <div class="as-file-head" onDragOver={e=>e.preventDefault()} onDrop={e=>{e.preventDefault();add([...e.dataTransfer.files])}}>
      <label class="btn"><FileUp/>选择或拖入附件<input type="file" multiple accept={attachmentTypes} aria-label="选择分析附件"
        onChange={e=>{add([...e.currentTarget.files]);e.currentTarget.value=''}}/></label>
      <span role="status">已选 {selected.attachments.length}/{files.length} 份 · {selected.chars.toLocaleString()} 字</span>
      {!!files.length&&<button class="link" onClick={()=>{setFiles([]);setError('')}}>全部移除</button>}
    </div>
    <small>最多 10 份，文本每份 2 MiB，Excel 每份 10 MiB。勾选的内容才会写入本机请求，合计最多 6 万字。</small>
    {files.map((doc,i)=><div class="as-document" key={i+doc.name}>
      <div class="as-file-head">
        <strong>{doc.name}</strong>
        {doc.sections.length>1&&<button class="link" onClick={()=>update(doc,null,{include:!doc.sections.every(s=>s.include)})}>
          {doc.sections.every(s=>s.include)?'取消全选':'全选工作表'}</button>}
        <button class="link" onClick={()=>{setFiles(files.filter(f=>f!==doc));setError('')}}>移除附件</button>
      </div>
      {doc.sections.map(s=><div key={s.sheet} class="as-range">
        <label><input type="checkbox" checked={s.include} onChange={e=>update(doc,s,{include:e.currentTarget.checked})}/>
          附带{s.sheet?'「'+s.sheet+'」':'正文'} · 共 {s.lines.length} 行</label>
        <span>第 <input type="number" aria-label="起始行" min="1" max={s.lines.length} value={s.from||''}
          onInput={e=>update(doc,s,{from:Number(value(e))})}/> 至 <input type="number" aria-label="结束行" min="1" max={s.lines.length} value={s.to||''}
          onInput={e=>update(doc,s,{to:Number(value(e))})}/> 行</span>
        <RangePreview section={s}/>
      </div>)}
    </div>)}
    {(error||selected.error)&&<p role="alert">{error||selected.error}</p>}
  </fieldset>
}

function LocalTranslations({contact,messageId,close,refresh,notify,choose}) {
  const [page,setPage]=useState(null)
  const [busy,setBusy]=useState(false)
  const [error,setError]=useState('')
  async function load(before=0) {
    setBusy(true);setError('')
    try { setPage(await ask('translations',{threadId:contact.threadId,customerId:contact.id,messageId,before})) }
    catch(e) {setError(e.message);setPage(null)} finally {setBusy(false)}
  }
  useEffect(()=>{load()},[])
  async function apply(e,m) {
    e.preventDefault()
    const value=e.currentTarget.elements.translation.value
    setBusy(true);setError('')
    try {
      await ask('translations',{threadId:contact.threadId,customerId:contact.id,messageId:m.id,text:m.text,value,apply:true})
      setPage({...page,rows:page.rows.filter(r=>r!==m)})
      await refresh();notify('已写入本机译文，原文保持不变')
    } catch(e) {setError(e.message)} finally {setBusy(false)}
  }
  return <Modal title={contact.name+' · 核对空白译文'} close={close}>
    <div class="as-form">
      <p>只查本会话同一方向、原文相同且译文一致的记录。没有匹配时可手动填写，确认后保存在当前工作区。</p>
      <div class="toolbar">
        <button class="btn" disabled={busy} onClick={()=>load()}>重新检查</button>
        {!!page?.before&&<button class="link" disabled={busy} onClick={()=>load(page.before)}>查看更早消息</button>}
      </div>
      {error&&<p role="alert">{error}</p>}
      {page&&!page.rows.length&&<small>当前范围没有待填写的译文。</small>}
      {page?.rows.map(m=><form key={m.id} class="as-evidence as-form" onSubmit={e=>apply(e,m)}>
        <div><small>{m.outgoing?'助理回复':'客户来信'} #{m.id} · {m.stamp}</small>{m.text}</div>
        <label class="field">{m.suggestion?'本会话已有译文，请核对':'未找到唯一译文'}
          <textarea required name="translation" maxLength={16000} defaultValue={m.suggestion} placeholder="输入译文"/></label>
        <div class="form-actions"><button class="link" type="button" disabled={busy} onClick={()=>choose(m.id)}>准备离线翻译</button>
          <button class="btn" disabled={busy}>写入本机译文</button></div>
      </form>)}
    </div>
  </Modal>
}

function FollowPlan({id,go,active,revision}) {
  const [plan,setPlan]=useState(null)
  const [checked,setChecked]=useState([])
  const [error,setError]=useState('')
  const panel=useRef()
  useEffect(()=>{
    if(!active) return
    let live=true
    ask('plan',{id}).then(result=>{
      if(!live)return
      setPlan(result);setError('')
      setChecked(previous=>previous.filter(n=>result.rows.some(r=>r.id===n&&r.available)))
    }).catch(e=>{if(live)setError(e.message)})
    return ()=>{live=false}
  },[active,revision,id])
  useEffect(()=>{if(active&&plan)panel.current?.scrollIntoView({block:'nearest'})},[active,!!plan])
  if(error) return <p role="alert">{error}</p>
  if(!plan) return null
  const {rows,key,title,due,scope}=plan
  const available=rows.filter(x=>x.available)
  const selected=available.filter(x=>checked.includes(x.id))
  const created=rows.filter(x=>x.created).length
  function prepare() {
    const owner=selected.every(x=>x.owner===selected[0].owner)?selected[0].owner:''
    const priority=selected.every(x=>x.hot)?'高':'普通'
    const selection=selected.map(({id,version})=>({id,version}))
    setChecked([])
    go('tasks',{tab:'待跟进',proposal:{key,title,due,owner,priority,selection}})
  }
  return <section class="as-plan" aria-label="跟进建议" ref={panel}>
    <header><strong>跟进建议 #{id} · {scope}</strong><span class="status">已创建 {created} 项</span></header>
    <p>{title} · 建议日期 {due}</p>
    <small>先列出暂无任务的客户，重点客户和较久未回访者优先，最多 50 人。可在任务表单调整内容。</small>
    {!rows.length?<p>没有可安排的在档客户，请调整范围后重新生成。</p>:<>
      <div class="as-people">
        {rows.map(x=><div key={x.id} class="as-person">
          {x.available?<input type="checkbox" aria-label={'选择 '+x.name} checked={checked.includes(x.id)}
            onChange={e=>setChecked(e.currentTarget.checked?[...checked,x.id]:checked.filter(n=>n!==x.id))}/>:<span/>}
          <div>
            <button class="link" onClick={()=>go('customers',{customerId:x.id})}>{x.name} · #{x.id}</button>
            <small>{x.reason}{x.owner?' · '+x.owner:''}</small>
            {!!x.taskId&&<small>{x.taskTitle} · {x.status}{x.due?' · '+x.due:''}{x.assigned?' · '+x.assigned:''}</small>}
            {!!x.result&&<small>回访结果 · {x.result}</small>}
          </div>
          {x.taskId?<button class="link" onClick={()=>go('tasks',{taskId:x.taskId})}>
            {x.created?'查看原任务':'已有任务'} #{x.taskId}</button>:!x.available?<small>资料已变更</small>:null}
        </div>)}
      </div>
      {!!available.length&&<div class="toolbar">
        <label><input type="checkbox" checked={selected.length===available.length}
          onChange={e=>setChecked(e.currentTarget.checked?available.map(x=>x.id):[])}/>全选可安排的 {available.length} 人</label>
        <button class="btn primary" disabled={!selected.length} onClick={prepare}>核对跟进任务（{selected.length}）</button>
      </div>}
    </>}
  </section>
}

function Ask({mode,contact,target,openSettings,go,notify,refresh,active,defaults,openPlan,options:workspace,pages:modules,port,setPort,canModel,onReady}) {
  const personal=!!contact
  const [scope,setScope]=useState(target?.scope||(target?.customerId?'当前客户':'全部在档'))
  const [customerId,setCustomer]=useState(target?.customerId||0)
  const [resume,setResume]=useState(mode===target?.mode?target.resume:null)
  const [prompt,setPrompt]=useState(resume?.prompt??(personal?(mode==='翻译'?target?.draft||target?.translationText||'':privatePrompts[mode]):''))
  const [model,setModel]=useState(resume?.model??null)
  const currentModel=model??defaults?.model??''
  const [language,setLanguage]=useState('')
  const [localTranslations,setLocalTranslations]=useState(false)
  const [method,setMethod]=useState(()=>{
    if(onReady||resume?.remote&&personal&&canModel)return 'remote'
    if(resume?.local&&canModel)return 'model'
    return resume?.file||personal||['通用问答','代码'].includes(mode)?'cloud':'local'
  })
  const cloud=method!=='local'
  const onDevice=method==='model'
  const remote=method==='remote'
  const [provider,setProvider]=useState(resume?.provider||'TeamoRouter')
  const [files,setFiles]=useState([])
  const selected=useMemo(()=>selection(files),[files])
  const [preview,setPreview]=useState(null)
  const [error,setError]=useState('')
  const [busy,setBusy]=useState(false)
  const [messageId,setMessage]=useState(target?.mode===mode?target.messageId||0:0)
  const [pages,setPages]=useState([0])
  const useDraft=mode==='翻译'&&!messageId&&!!target?.draft&&target.draft===prompt
  const request={threadId:contact?.threadId||0,mode,model:cloud?(onDevice?localPrefix:remote?provider+' 在线 / ':'TeamoRouter / ')+currentModel.trim():'本机汇总',
    prompt:(mode==='翻译'?'翻译为'+(language||contact?.language||'中文')+(prompt.trim()?'\n':''):'')+prompt.trim(),
    scope,customerId:contact?.id||customerId,account:contact?.account,generation:contact?.generation,
    attachments:cloud&&!personal?selected.attachments:[],messageId,useDraft,before:pages.at(-1),fromRequest:resume?.before?resume.id:0}
  async function send(confirm,navigate=[resume?.before||0]) {
    setBusy(true);setError('')
    try {
      if(cloud&&!confirm) {
        const next=await ask('preview',{...request,before:navigate.at(-1)})
        setPages(navigate);setPreview(next);return
      }
      const result=await ask('request',{...request,preview,confirmed:confirm})
      if(onReady)return await onReady(result.id)
      if(result.planning) openPlan(result.id)
      setPreview(null);setResume(null);setFiles([]);setPrompt(personal&&mode!=='翻译'?privatePrompts[mode]:'')
      await refresh();notify(onDevice?'已保存。请在最近对话里点「核对并调用」。':cloud?'已保存在本机，未发送':'本机汇总已保存')
    } catch(e){ setError(e.message);setPreview(null) } finally {setBusy(false)}
  }
  const localAllowed=['运营分析','自动化管理'].includes(mode)
  const planning=mode==='自动化管理'&&!cloud
  function changeScope(scope) {if(planning)openPlan(0);setScope(scope)}
  return <div class="as-form">
    {personal?<div class="toolbar"><strong>{contact.name} · 助理 {contact.account}</strong>
      <button class="link" onClick={()=>openSettings(contact.account)}>授权与语言</button>
      <button class="link" onClick={()=>go('enrich',{threadId:contact.threadId,account:contact.account})}>核对本机线索</button>
      {resume&&<span class="status">接续请求 #{resume.id} 的更早记录 <button class="link" onClick={()=>setResume(null)}>回到最新</button></span>}
    </div>:localAllowed&&<>
      {resume&&<small>沿用请求 #{resume.id} 的范围，按当前工作区数据重新生成。{cloud?'附件需重新选择。':'请核对范围和内容。'}</small>}
      <label class="field">数据范围<select value={scope} onChange={e=>changeScope(value(e))}>{options(['全部在档','当前客户','重点客户','逾期未跟进','已报名','回收站'])}</select></label>
      {scope==='当前客户'&&<CustomerPicker value={customerId} onChange={id=>{if(planning)openPlan(0);setCustomer(id)}}/>}
    </>}
    <div class="form-grid">
      <label>处理方式<select disabled={!localAllowed&&!canModel} value={method} onChange={e=>{if(planning)openPlan(0);setMethod(value(e))}}>
        {localAllowed&&<option value="local">本机汇总</option>}
        {canModel&&<option value="model">本机模型</option>}
        {canModel&&personal&&<option value="remote">在线单次</option>}
        {!onReady&&<option value="cloud">TeamoRouter · 离线文件</option>}</select></label>
      {cloud&&<label>模型名称<input placeholder="按服务商名称填写" maxLength={100} value={currentModel} onInput={e=>setModel(value(e))}/></label>}
      {mode==='翻译'&&<label>目标语言<input maxLength={30} value={language||contact.language||'中文'} onInput={e=>setLanguage(value(e))}/></label>}
    </div>
    {remote&&active&&<RemoteCatalog threadId={contact.threadId} provider={provider} select={setProvider} choose={setModel}/>}
    {onDevice&&active&&<ModelDiscovery {...{port,setPort}} choose={setModel}/>}
    {planning?<div class="toolbar">{['安排客户回访','明天核对待补资料','报名后回访'].map(x=><button key={x} class="btn"
      onClick={()=>{setPrompt(x);if(x==='报名后回访')changeScope('已报名')}}>{x}</button>)}</div>:localAllowed&&<div class="toolbar">{['今日简报','待跟进优先级','业务与入金','采集与补档状态',...(cloud?[]:['资料缺口','最近回访'])].map(x=><button key={x} class="btn" onClick={()=>setPrompt(x)}>{x}</button>)}</div>}
    {mode==='翻译'&&<div class="toolbar">
      <button class="btn" onClick={()=>setLocalTranslations(true)}>检查空白译文</button>
      <small>助理 {contact.account} · {contact.mode||'手动'} · 本机查找不需要模型</small>
    </div>}
    {localTranslations&&active&&<LocalTranslations {...{contact,messageId,refresh,notify}} close={()=>setLocalTranslations(false)}
      choose={id=>{setMessage(id);setPrompt('');setLocalTranslations(false)}}/>}
    {personal&&<small>{messageId?<>{'已选原会话消息 #'+messageId+'。'}<button class="link" onClick={()=>setMessage(0)}>取消选择</button></>:
      mode==='翻译'?useDraft?'当前会话草稿。修改输入后仅翻译输入文字。':'仅含下方输入的文字。':'每段最多 12 条文字。预览时可选择更早的片段，资料核对会附上必要的原问。'}</small>}
    <textarea rows={planning?3:6} aria-label="助手输入" value={prompt} onInput={e=>setPrompt(value(e))} maxLength={15900}
      placeholder={planning?'例如，明天回访重点客户，核对待补资料':mode==='翻译'?'输入待翻译的内容或补充要求':cloud?'描述你的问题…':'询问跟进优先级、入金名单、群组或采集状态'}/>
    {cloud&&!personal&&<Attachments {...{files,setFiles,selected,busy,setBusy}}/>}
    <small>{planning?'客户名单以所选范围为准。本机按回访记录和现有任务整理建议，需在任务表单确认后才会新增。':onReady?'先核对原文，再确认调用。答复可以追加到草稿，不会自动发送。':remote?'先保存请求。在线调用需要再次核对原文、填写本次密钥并确认费用。':onDevice?'先保存请求，核对内容和端口后才能调用本机服务。模型答复需人工核对。':cloud?'仅保存在当前工作区，不会发给模型或扣费。':'按所选范围汇总客户、跟进和业务数据，不执行指令。'}</small>
    {error&&<p role="alert">{error}</p>}
    <div class="form-actions">
      {mode==='自动化管理'&&<button class="btn" onClick={()=>go('tasks',{customerId})}>打开跟进计划</button>}
      <button class="btn primary" disabled={busy||cloud&&(!currentModel.trim()||!!selected.error)||!prompt.trim()&&!(mode==='翻译'&&messageId)}
        onClick={()=>send(false)}>{planning?'生成跟进建议':onDevice?'预览本机请求':cloud?'外发预览':'生成本机简报'}</button>
    </div>
    {planning&&<LayoutSuggestions options={workspace} pages={modules} onReview={layoutTask=>{
      notify('');go('settings',{layoutTask})
    }}/>}
    {active&&preview&&<Modal title={onDevice?'核对本机请求':'核对外发范围'} close={()=>setPreview(null)} wide>
      <div class="as-form"><h3>{preview.model} · {mode}</h3>
        {preview.kind==='会话片段'&&<div class="toolbar">
          <strong>{resume?'接续 #'+resume.id+' · ':''}第 {pages.length} 段 · {preview.count} 条原文</strong>
          {!!preview.earlier&&<button class="btn" disabled={busy} onClick={()=>send(false,[...pages,preview.earlier])}>更早一段</button>}
          {pages.length>1&&<button class="btn" disabled={busy} onClick={()=>send(false,pages.slice(0,-1))}>较新一段</button>}
          {pages.length>2&&!resume&&<button class="link" disabled={busy} onClick={()=>send(false)}>回到最新</button>}
        </div>}
        <p>{onReady?'保存后继续核对模型和调用权限。确认前不会提交会话。':preview.hasInput?remote?'本次只保存请求。请在最近对话中点「核对在线请求」后再决定是否提交。':onDevice?'此步骤只保存请求。保存后请在「最近对话」中点击「核对并调用」。':'仅保存下方内容。保存后在「最近对话」中打开离线文件，不会自动发送。':'这一段没有客户来信，请选择其他片段。'}</p>
        <div class="as-preview">{preview.prompt}{'\n'}{preview.context}</div>
        <div class="form-actions"><button class="btn" onClick={()=>setPreview(null)}>返回修改</button>
          <button class="btn primary" disabled={busy||!preview.hasInput} onClick={()=>send(true)}>{onReady?'保存并核对调用':'确认保存待处理请求'}</button></div>
      </div>
    </Modal>}
  </div>
}


const conflicting=(items,item)=>items.some(x=>x.field===item.field&&x.value!==item.value)

function EvidenceList({items,choose,checked,accepted}) {
  return items.map(item=><label key={item.reply} class="as-choice">
    {choose&&<input type="checkbox" checked={checked.includes(item)}
      onChange={e=>choose(e.currentTarget.checked?[...checked,item]:checked.filter(x=>x!==item))}/>}
    <span>{fieldNames[item.field]} · {item.value}
      {accepted&&<small>{accepted.includes(item.reply)?'已选入核对':'本次未选择'}</small>}
      {choose&&item.current!=null&&<small>主档现值 · {item.current||'未填写'}{item.locked?' · 已人工锁定':item.current===item.value?' · 一致':item.current?' · 有差异':''}</small>}
      {conflicting(items,item)&&<small>同一资料项有不同回答，请核实原话。</small>}
      {item.asked&&<small class="as-quote">提问 [{item.question}] {item.asked}</small>}
      <small class="as-quote">{item.question&&!item.asked?'提问 ['+item.question+'] → ':''}客户原文 [{item.reply}]{item.messageId?' · 消息 #'+item.messageId:''} {item.original}</small>
    </span>
  </label>)
}

function ReviewAnswer({row,manage,busy,approveLabel}) {
  const [chosen,select]=useState(()=>row.fields.map(f=>f.reply))
  const [draft,edit]=useState(row.answer)
  const editable=['翻译','回复建议'].includes(row.mode)
  const checked=row.fields.filter(f=>chosen.includes(f.reply))
  const hasFields=row.fields.length>0
  return <>
    <small>答复来自{localTask(row)?'本机服务':remoteTask(row)?remoteProvider(row):'文件'}，请先核实来源及内容。核对不会自动发送或修改客户资料。</small>
    {hasFields&&<>
      <div class="toolbar">
        <button class="link" onClick={()=>select(row.fields.map(f=>f.reply))}>全选</button>
        <button class="link" onClick={()=>select(row.fields.filter(f=>f.current===''&&!f.locked&&!conflicting(row.fields,f)).map(f=>f.reply))}>只选未锁定且无分歧的空项</button>
      </div>
      <EvidenceList items={row.fields} checked={checked} choose={list=>select(list.map(f=>f.reply))}/>
      <small>已选 {checked.length} / {row.fields.length} 项。只转入勾选的问答，已有核对项不重复添加。未选项保留在此记录中。</small>
    </>}
    {editable&&<div class="as-reviewed">
      <label class="field">核对后的{row.mode==='翻译'?'译文':'回复'}
        <textarea rows={4} maxLength={16000} value={draft} onInput={e=>edit(value(e))}/></label>
      {draft!==row.answer&&<button class="link" onClick={()=>edit(row.answer)}>恢复原答复</button>}
    </div>}
    <div class="toolbar"><button class="btn" disabled={busy} onClick={()=>manage(row,'reject')}>拒绝答复</button>
      <button class="btn primary" disabled={busy||hasFields&&!checked.length||editable&&!draft.trim()}
        onClick={()=>manage(row,'approve',hasFields?{selected:chosen}:editable?{reviewed:draft}:{})}>{hasFields?'转入智能补档核对':approveLabel||'标记已核对'}</button>
    </div>
  </>
}

// Reuse the assistant queue so a cancelled or interrupted call can be resumed there.
export function ChatReply({contact,close,go,notify,refresh,proof,saved,authorized}) {
  const {account,threadId}=contact
  const [row,show]=useState(null)
  const [error,warn]=useState('')
  const [busy,setBusy]=useState(false)
  const [port,setPort]=useState('')
  const [settings,configure]=useState(false)
  const props={active:true,notify,refresh}
  const accounts=useList('settings',{},props)
  const defaults=useList('defaults',{},props)
  function leave(...args){close();go(...args)}
  async function read(requestId){
    const {rows}=await ask('requests',{threadId,requestId})
    if(!rows.length)throw Error('未找到这次请求，请在助手里核对。')
    return rows[0]
  }
  async function review(item,op,decision){
    setBusy(true);warn('')
    try{
      const result=await ask('replyFile',{id:item.id,threadId,op,expected:item.revision,...decision,append:op==='approve'?proof:undefined})
      if(result.draft!=null)saved(result.draft)
      close()
    }catch(e){warn(e.message)}finally{setBusy(false)}
  }
  if(!accounts)return <Modal title="AI 回复建议" close={close}>正在核对助理授权…</Modal>
  const auth=accounts.find(item=>item.account===account)
  if(settings||!auth?.model)return <Authorize accounts={auth?[auth]:[]} refresh={authorized} initial={account} go={leave} close={close}/>
  if(row?.status==='待接入'){
    const callbacks={notify,close,refresh,onAnswer:async()=>{
      try{
        const updated=await read(row.id)
        if(updated.status==='待核对')show(updated)
        else close()
      }catch(e){close();notify(e.message)}
    }}
    return localTask(row)?<LocalCall rows={[row]} {...{port,setPort}} {...callbacks}/>:<RemoteCall row={row} {...callbacks}/>
  }
  return <Modal title="AI 回复建议" close={close} wide>
    {row?<div class="as-form">
      <strong>{contact.name} · 助理 {account} · {row.model}</strong>
      <details><summary>查看使用的会话原文</summary><div class="as-preview">{row.context}</div></details>
      <ReviewAnswer row={row} busy={busy} manage={review} approveLabel="核对并追加到草稿"/>
      {error&&<p role="alert">{error}</p>}
    </div>:<>
      <Ask {...props} mode="回复建议" contact={contact} defaults={defaults} canModel go={leave}
        openSettings={()=>configure(true)} {...{port,setPort}} onReady={async id=>show(await read(id))}/>
      <button class="link" onClick={()=>leave('assistant',{threadId,mode:'回复建议'})}>查看已保存的请求和答复</button>
    </>}
  </Modal>
}

function Exchange({row,close,refresh,notify}) {
  const [paired,setPaired]=useState(null)
  const [checked,setChecked]=useState([])
  const [answer,setAnswer]=useState('')
  const [failed,setFailed]=useState(false)
  const [busy,setBusy]=useState(false)
  const [error,setError]=useState('')
  const communicate=(op,file)=>ask('replyFile',{id:row.id,threadId:row.threadId,op,file,expected:row.revision})
  const download=(title,data)=>downloadFile(title+'-'+row.id+'.json',JSON.stringify(data,null,2),'application/json')
  async function read(action,input) {
    const file=input?.files?.[0]
    if(input){input.value='';if(!file)return}
    setError('');setBusy(true)
    try {
      if(action==='export'){download('助手请求',await communicate(action));return}
      if(file.size>2*1024*1024)throw new Error('请将文件控制在 2 MiB 内。')
      const data=JSON.parse(await file.text())
      const result=await communicate(action,data)
      if(action==='pair'){setPaired({data,options:result.options});return}
      await refresh();close()
      notify(result.status==='处理失败'?'已记录失败原因，可在核对后重试':'已读入答复，请对照原文核对')
    } catch(e){setError(e instanceof SyntaxError?'未识别 JSON 文件，请重新选择。':e.message)}
    finally{setBusy(false)}
  }
  function prepare() {
    const payload=failed?{error:answer.trim()}:{answer:answer.trim(),fields:checked}
    download('助手答复',{...paired.data,...payload})
    setPaired(null);setAnswer('');setChecked([]);setFailed(false)
  }
  return <Modal title={'离线请求与答复 #'+row.id} close={close} wide>
    <div class="as-form as-transfer">
      <div>
        <strong>{row.mode}{row.account?' · 助理 '+row.account+' · '+row.name:''}</strong>
        <small>{row.model} · {row.stamp}</small>
        <div class="as-preview">{row.prompt}{'\n'}{row.context}</div>
      </div>
      <div class="as-form">
      {paired?<><p>请求与原文相符。请填写答复，生成文件后再读入核对。</p>
        <label><input type="checkbox" checked={failed} onChange={e=>{setFailed(e.currentTarget.checked);setAnswer('')}}/>记录本次处理失败</label>
        {!failed&&row.mode==='资料提取'&&<div>
          <small>{paired.options.length?'从本段明确问答中勾选建议。建议仍需在智能补档逐条确认。':'本段没有可配对的明确回答。可另填说明或回到智能补档人工核实。'}</small>
          <EvidenceList items={paired.options} checked={checked} choose={setChecked}/>
        </div>}
        <label class="field">{failed?'失败原因':'人工答复'}
          <textarea rows={4} value={answer} maxLength={failed?600:['翻译','回复建议'].includes(row.mode)?16000:60000}
            onInput={e=>setAnswer(value(e))} placeholder={failed?'例如文件不完整，需重新处理':'填写译文、建议或核对说明'}/></label>
        <div class="form-actions"><button class="btn" onClick={()=>setPaired(null)}>返回</button>
          <button class="btn primary" disabled={!answer.trim()&&(failed||!checked.length)} onClick={prepare}>生成答复文件</button></div>
      </>:<>
        <p>文件包含请求原文，未加密。请保存在安全位置，只读入来源可信的答复。</p>
        <div class="toolbar">
          <button class="btn" disabled={busy} onClick={()=>read('export')}>导出请求文件</button>
          <small>不会连接在线模型或扣费。</small>
        </div>
        <label class="field">读取答复文件（JSON）
          <input type="file" accept=".json" disabled={busy} onChange={e=>read('import',e.currentTarget)}/>
        </label>
        <details><summary>还没有答复？在本机填写</summary>
          <label class="field">选择刚导出的请求文件
            <input type="file" accept=".json" disabled={busy} onChange={e=>read('pair',e.currentTarget)}/>
          </label>
        </details>
        <small>只核对请求编号、原文和范围，无法验证答复是谁填写的。重试后请重新导出。</small>
      </>}
      {error&&<p role="alert">{error}</p>}
      </div>
    </div>
  </Modal>
}

function Requests(props) {
  const {threadId,notify,refresh,accounts,go}=props
  const [offset,setOffset]=useState(0)
  const [filters,setFilters]=useState({requestId:props.requestId})
  const data=useList('requests',{threadId,offset,...filters},props)
  const [selected,setSelected]=useState(null)
  const [picked,pick]=useState([])
  const candidates=filters.queue&&props.canModel&&data?data.rows.filter(r=>r.status==='待接入'&&!r.legacy&&localTask(r)):[]
  const batch=picked.map(key=>candidates.find(r=>r.revision===key)).filter(Boolean)
  const batchable=candidates.length>1
  const [busy,setBusy]=useState(false)
  useEffect(()=>{
    if(data&&offset>0&&offset>=data.total)setOffset(Math.floor(Math.max(0,data.total-1)/20)*20)
  },[data,offset])
  function page(n) {pick([]);setOffset(n)}
  function filter(change) {page(0);setFilters(change)}
  function reuse(r,plan=false) {
    const model=r.model.split(' / ').slice(1).join(' / ')
    go('assistant',{mode:plan?'自动化管理':r.mode,scope:r.scope,customerId:r.customerId,resume:{
      id:r.id,prompt:plan?'安排客户回访':r.prompt,model:plan?null:model||null,
      local:!plan&&localTask(r),file:!plan&&r.model.startsWith('TeamoRouter / ')
    }})
  }
  async function manage(r,op,decision) {
    setBusy(true)
    try {
      const result=await ask(op==='cancel'?'cancel':'replyFile',{id:r.id,threadId:r.threadId,op,expected:r.revision,...decision})
      await refresh()
      if(op==='retry'){filter({...filters,status:''});notify(localTask(r)||remoteTask(r)?'已更新请求凭证，请重新核对后调用。':'已更新请求凭证，请重新导出文件。')}
      if(op==='apply'||op==='restore')notify(result.status+'，仅保存在当前工作区')
      if(result.status==='已转核对')notify('请在智能补档核对原文，客户资料尚未变更。')
    } catch(e) {notify(e.message)} finally {setBusy(false)}
  }
  return <section class="as-history">
    <header><h2><History/>{filters.requestId?(props.target?.mode==='回复建议'?'回复建议 #':'翻译请求 #')+filters.requestId:filters.queue?'全部任务':'最近对话'}</h2>
      <button class="link" onClick={()=>filter({queue:!filters.queue&&!filters.requestId})}>{filters.queue||filters.requestId?'返回最近对话':'全部助手任务'}</button></header>
    {filters.queue&&<div class="toolbar">
      <input type="search" value={filters.query||''} placeholder="编号、客户、问题或模型" maxLength={100}
        aria-label="搜索助手任务" onInput={e=>filter({...filters,query:value(e)})}/>
      <select value={filters.channel||''} aria-label="处理渠道" onChange={e=>filter({...filters,channel:value(e)})}>
        <option value="">全部渠道</option><option value="local">本机模型</option><option value="remote">在线服务</option><option value="file">离线文件</option></select>
      <select value={filters.account||''} aria-label="任务账号" onChange={e=>filter({...filters,account:value(e)})}>
        <option value="">全部助理</option>{accountOptions(accounts||[])}</select>
      <select value={filters.mode||''} aria-label="任务类型" onChange={e=>filter({...filters,mode:value(e)})}>
        <option value="">全部类型</option>{options([...privateModes,...generalModes])}</select>
      <select value={filters.status||''} aria-label="任务状态" onChange={e=>filter({...filters,status:value(e)})}>
        <option value="">全部状态</option>{options(['待接入','待核对','处理失败','已核对','已转核对','已写译文','已写草稿','已还原','已取消','已撤销','已拒绝'])}</select>
      <button class="link" onClick={()=>filter({queue:true})}>清除筛选</button>
      <button class="link" disabled={busy} onClick={()=>refresh().catch(e=>notify(e.message))}>刷新任务</button>
    </div>}
    {batchable&&<div class="as-batch">
      <span>本机模型 · 已选 {batch.length} / 5</span>
      <button class="btn" disabled={busy||batch.length<2} onClick={()=>setSelected(batch)}>逐条预览</button>
      <small>本页至少选两项，按勾选顺序处理。</small>
    </div>}
    {data?.rows.map((r,i)=><details key={r.id} open={i===0}>
      <summary>
        {batchable&&candidates.includes(r)&&<input type="checkbox" aria-label={'选择本机请求 #'+r.id}
          checked={batch.includes(r)} disabled={!batch.includes(r)&&batch.length>=5}
          onChange={e=>pick((e.currentTarget.checked?[...batch,r]:batch.filter(x=>x!==r)).map(x=>x.revision))}/>}
        <span class={'status'+(['待接入','处理失败','待核对'].includes(r.status)?' attention':'')}>{r.status}</span>
        {' '+(filters.queue&&r.threadId?r.name+' · ':'')+r.prompt.slice(0,60)}</summary>
      <small>#{r.id} · {r.mode} · {r.model} · {r.stamp}</small>
      {!!r.threadId&&<small>{r.name} · 助理 {r.account} · {r.kind||'旧版记录'}{r.messageId?' #'+r.messageId:''}</small>}
      {r.scope&&<small>数据范围 · {r.scope}{r.customerId?' #'+r.customerId:''} · 结果按当时的数据保存</small>}
      {r.status!=='已汇总'&&<div class="as-preview">{r.prompt}{'\n'}{r.context}</div>}
      {r.answer&&<div class="as-preview as-answer">{r.answer}</div>}
      {r.reviewed&&<><small>人工修订稿 · 复制和写入均使用此版本</small><div class="as-preview">{r.reviewed}</div></>}
      {r.status==='待核对'&&!r.legacy?<ReviewAnswer key={r.revision} row={r} manage={manage} busy={busy}/>:
        <EvidenceList items={r.fields} accepted={r.accepted}/>}
      {r.status==='处理失败'&&<small>原文和草稿未改动。重试会作废旧凭证，请重新{localTask(r)||remoteTask(r)?'核对后调用':'导出请求'}。</small>}
      {r.legacy&&<small>旧记录缺少原文定位。请重新核对并发起请求。</small>}
      <div class="toolbar">
        <button class="link" onClick={async()=>{
          try {await navigator.clipboard.writeText(r.reviewed||r.answer||r.prompt+'\n'+r.context);notify('已复制')} catch {notify('无法访问剪贴板，请选中文字复制。')}
        }}><Copy/>复制</button>
        {r.planning&&<button class="link" onClick={()=>props.openPlan(r.id)}>查看跟进建议</button>}
        {r.scope&&<button class="link" onClick={()=>reuse(r)}>重新提问</button>}
        {r.mode==='运营分析'&&r.scope&&r.scope!=='回收站'&&['已汇总','已核对'].includes(r.status)&&
          <button class="link" onClick={()=>reuse(r,true)}>按此范围安排跟进</button>}
        {r.mode==='回复建议'&&['已核对','已写草稿'].includes(r.status)&&!r.legacy&&
          <button class="link" onClick={()=>go('assistant',{mode:'翻译',threadId:r.threadId,
            [r.status==='已写草稿'?'draft':'translationText']:r.reviewed||r.answer})}>翻译这条回复</button>}
        {r.status==='待接入'&&!r.legacy&&(!(localTask(r)||remoteTask(r))||props.canModel)&&
          <button class="link" onClick={()=>setSelected(localTask(r)?[r]:r)}>{localTask(r)?'核对并调用':remoteTask(r)?'核对在线请求':'离线文件'}</button>}
        {r.status==='处理失败'&&<button class="link" disabled={busy} onClick={()=>manage(r,'retry')}>重新准备请求</button>}
        {r.status==='已核对'&&!r.legacy&&(r.mode==='回复建议'||r.mode==='翻译'&&r.kind!=='输入文字')&&
          <button class="link" disabled={busy} onClick={()=>manage(r,'apply')}>
            {r.mode==='回复建议'?'写入空白草稿':r.kind==='指定消息'?'写入原消息译文':'用译文替换原草稿'}</button>}
        {r.status==='已写草稿'&&r.kind==='会话草稿'&&<button class="link" disabled={busy} onClick={()=>manage(r,'restore')}>还原原草稿</button>}
        {!!r.earlier&&!['已取消','已撤销'].includes(r.status)&&<button class="link" onClick={()=>go('assistant',{mode:r.mode,threadId:r.threadId,
          resume:{id:r.id,before:r.earlier,prompt:r.prompt,local:localTask(r),remote:remoteTask(r),provider:remoteTask(r)?remoteProvider(r):null,model:r.model.split(' / ')[1]}})}>继续核对更早一段</button>}
        {r.status==='已转核对'&&<button class="link" onClick={()=>go('enrich',{threadId:r.threadId,account:r.account})}>查看问答证据</button>}
        {['待接入','处理失败','待核对'].includes(r.status)&&<button class="link" disabled={busy} onClick={()=>manage(r,'cancel')}>取消请求</button>}
        {!!r.threadId&&<button class="link" onClick={()=>props.openChat(r.threadId,true)}>查看原会话</button>}
      </div>
    </details>)}
    {data&&!data.rows.length&&<Empty>{filters.queue?'没有符合条件的助手任务':'暂无对话记录'}</Empty>}
    {selected&&props.active&&(Array.isArray(selected)?
      <LocalCall rows={selected} port={props.port} setPort={props.setPort} close={()=>{pick([]);setSelected(null)}} refresh={refresh} notify={notify}/>:
      remoteTask(selected)?<RemoteCall row={selected} close={()=>setSelected(null)} refresh={refresh} notify={notify}/>:
      <Exchange row={selected} close={()=>setSelected(null)} refresh={refresh} notify={notify}/>)}
    <Pager offset={offset} total={data?.total||0} limit={20} onChange={page}/>
  </section>
}

export function Assistant(props) {
  const {target,person,active,openChat,go}=props
  const [mode,setMode]=useState('运营分析')
  const [planId,setPlan]=useState(0)
  function openPlan(id) {setMode('自动化管理');setPlan(id)}
  const [source,setSource]=useState(0)
  const [settings,setSettings]=useState(null)
  const accounts=useList('settings',{},props)
  const defaults=useList('defaults',{},props)
  const [service,setService]=useState(false)
  const [port,setPort]=useState('')
  const localSettings={port,setPort,canModel:!props.demo&&!trial}
  const personal=privateModes.includes(mode)
  const threadId=personal?(target?.threadId||person||0):0
  const requestId=['翻译','回复建议'].includes(mode)&&mode===target?.mode&&target.threadId===threadId?target.requestId:0
  const snapshot=useListThread(props,threadId)
  const row=snapshot?.contacts.find(x=>x.threadId===threadId)
  const auth=accounts?.find(x=>x.account===row?.account)
  useEffect(()=>{setMode(target?.mode||'运营分析');setPlan(target?.planId||0);setSettings(null);setSource(i=>i+1)},[target])
  return <Page class="assistant-view" title="AI 助手与翻译" icon={Languages}
    actions={<><button class="btn" onClick={()=>setService(true)}>模型设置</button>
      <button class="btn" onClick={()=>setSettings(row?.account||'')}><Settings/>助理授权</button></>}>
    {active&&service&&defaults&&<ServiceDefaults defaults={defaults} close={()=>setService(false)} refresh={props.refresh}/>}
    <Tabs value={mode} onChange={setMode} items={[...generalModes,...privateModes]}/>
    <div class="module-split">
      <section>
        {personal&&!row?<Empty><p>请先选择一个私聊会话。</p><button class="btn" onClick={()=>go('chat')}>打开消息工作台</button></Empty>:
          <Ask {...props} {...localSettings} openPlan={openPlan} defaults={defaults} key={mode+'-'+threadId+'-'+source} mode={mode}
            contact={personal?{...row,...auth}:null} openSettings={setSettings}/>}
        {mode==='自动化管理'&&!!planId&&<FollowPlan key={planId} {...props} id={planId}/>}
        {row&&<button class="link" onClick={()=>openChat(threadId,true)}>回到原会话</button>}
      </section>
      <Requests {...props} {...localSettings} accounts={accounts} openPlan={openPlan} threadId={threadId} requestId={requestId} key={threadId+'/'+(requestId||0)}/>
    </div>
    {active&&settings!==null&&accounts&&<Authorize {...props} accounts={accounts} initial={settings} close={()=>setSettings(null)}/>}
  </Page>
}

function useListThread({active,revision,notify},threadId) {
  const [data,setData]=useState(null)
  useEffect(()=>{
    if(!active||!threadId) return
    let live=true
    call('workspace.snapshot',{threadId}).then(page=>{if(live)setData(page)}).catch(e=>{if(live)notify(e.message)})
    return ()=>{live=false}
  },[active,threadId,revision])
  return data
}

function ServiceDefaults({defaults,close,refresh}) {
  const [error,setError]=useState('')
  return <Modal title="模型设置" close={close}>
    <form class="as-form" onSubmit={async e=>{
      e.preventDefault()
      try {
        const data=Object.fromEntries(new FormData(e.currentTarget))
        await ask('defaults',{save:true,...data});await refresh();close()
      } catch(e){setError(e.message)}
    }}>
      <h3>默认偏好</h3>
      <p>桌面加密工作区可选「本机模型」检查兼容 OpenAI 接口的本机服务。请使用仅限本机的无密钥接口。TeamoRouter 可走离线文件。已授权的私聊可选「在线单次」，核对服务商、模型和原文后逐条提交。查询模型与调用分别填写本次密钥。</p>
      <label class="field">默认模型名称<input name="model" maxLength={100} defaultValue={defaults.model} placeholder="可留空，每次手填"/></label>
      <label class="field">新助理的目标语言<input name="language" maxLength={30} defaultValue={defaults.language} required/></label>
      <small>已设置的助理沿用各自语言。模型名称留空并保存可移除默认值。</small>
      {error&&<p role="alert">{error}</p>}
      <button class="btn primary">保存本机偏好</button>
    </form>
  </Modal>
}
