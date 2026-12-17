import { render } from 'preact'
import { useEffect, useRef, useState } from 'preact/hooks'
import { Messages, Phone, FileUp, Lock, Shield, ArrowRight, Contacts, Check, X, Search } from './icons.js'
import { chatRows, parseChatExport, phoneOf } from './chat-export.js'
import { PhoneLedger, numbers, numberFile } from './phone-ledger.jsx'
import { decodeList } from './numbers.js'
import { sealFile } from './phone-file.js'
import { PhoneUnlock } from './phone-unlock.jsx'
import './phone.css'

const demoChat='16/11/26, 9:30 AM - 我: 这周哪天方便聊？\n16/11/26, 9:31 AM - +12025550101: 周三下午可以。\n16/11/26, 9:32 AM - 我: 好，我记下了。'
const demoNumbers='多开手机1\n001   0980001234   助理\n002   0980005678   客服\n003   0980001234   助理\n004   123'
const sample=kind=>kind==='chat'?demoChat:demoNumbers

function Preview({rows}) {
  const [q,search]=useState('')
  const [filter,select]=useState('')
  const [at,page]=useState(0)
  const list=rows.filter(r=>(!filter||r.direction===filter)&&(!q||(r.body+' '+r.stamp).toLowerCase().includes(q.trim().toLowerCase())))
  return <section class="review">
    <div class="sides">{['','来信','回复'].map(s=><button key={s} aria-pressed={filter===s} onClick={()=>{select(s);page(0)}}>
      {s==='来信'?'客户来信':s==='回复'?'助理回复':'全部文字'}</button>)}</div>
    <div class="search"><Search/><input type="search" aria-label="查找记录" placeholder="查找原文或日期"
      value={q} onInput={e=>{search(e.currentTarget.value);page(0)}}/></div>
    {list.slice(at,at+25).map((r,i)=><div class={'message '+(r.direction==='回复'?'out':'')} key={i}>
      <small>{r.direction==='来信'?'客户':'助理'} · {r.stamp}</small><p dir="auto">{r.body}</p></div>)}
    {!list.length&&<p>没有匹配的记录</p>}
    {list.length>25&&<div class="pager"><button disabled={!at} onClick={()=>page(at-25)}>上一页</button>
      <small>{at+1}–{Math.min(at+25,list.length)} / {list.length}</small>
      <button disabled={at+25>=list.length} onClick={()=>page(at+25)}>下一页</button></div>}
  </section>
}

function Save({data,back}) {
  const [note,tell]=useState('')
  const [error,warn]=useState('')
  const [busy,wait]=useState(false)
  async function save(e) {
    e.preventDefault()
    const form=e.currentTarget,fields=new FormData(form)
    warn('');tell('')
    if(fields.get('password')!==fields.get('again'))return warn('两次密码不一致，请重新输入。')
    wait(true)
    try {
      const blob=await sealFile(data,fields.get('password'))
      if(!form.isConnected)return
      const link=document.createElement('a')
      link.href=URL.createObjectURL(blob)
      link.download='WS-Nexus-'+(data.kind==='chat'?'Chat':'Numbers')+'-'+Date.now()+'.wsphone'
      link.click()
      setTimeout(()=>URL.revokeObjectURL(link.href),30000)
      form.reset()
      tell('已请求下载。请在「下载」中找到 .wsphone 文件，重新打开核对后再删除原件。')
    }catch(e){warn(e.message)}
    finally {wait(false)}
  }
  return <form class="save" autoComplete="off" onSubmit={save}>
    <h2><Lock/>加密保存到手机</h2>
    <p>文件含{data.kind==='chat'?'所选聊天原始文字和双方标记':'完整清单，包括未解决的冲突和重复项'}。请单独保管密码，遗失无法找回。</p>
    <label>设置文件密码<input type="password" name="password" required minLength={10} maxLength={128} autoComplete="new-password" placeholder="至少 10 位，不用账号密码"/></label>
    <label>再次输入<input type="password" required name="again" autoComplete="new-password"/></label>
    <label class="verify"><input type="checkbox" required/>我已核对{data.kind==='chat'?'一对一私聊、客户号码和双方方向':'这批号码和标记'}，同意保存到本机</label>
    <button disabled={busy} class="btn primary">{busy?'正在加密…':'下载加密文件'}<ArrowRight/></button>
    {error&&<p role="alert">{error}</p>}{note&&<p role="status">{note}</p>}
    <button type="button" disabled={busy} onClick={back}>返回修改</button>
  </form>
}

function PhoneDesk(){
  const [kind,choose]=useState('chat')
  const [text,write]=useState(''),[chat,load]=useState(null)
  const [peer,select]=useState(''),[phone,type]=useState(''),[order,sort]=useState('')
  const [file,unlock]=useState(null),[error,warn]=useState(''),[busy,wait]=useState(false)
  const [rows,preview]=useState(null),[revision,revise]=useState(0)
  const picker=useRef(),version=useRef(0)
  const chatMode=kind==='chat'
  function clear(next=kind){
    version.current++
    choose(next);write('');load(null);select('');type('');sort('');preview(null);unlock(null);warn('');wait(false)
    scrollTo(0,0)
  }
  useEffect(()=>{
    const reset=()=>clear('chat')
    window.addEventListener('pagehide',reset)
    return ()=>window.removeEventListener('pagehide',reset)
  },[])
  async function run(fn){
    const id=++version.current
    warn('');wait(true)
    try {
      const apply=await fn()
      if(id===version.current)apply()
    }catch(e){if(id===version.current)warn(e.message)}
    finally {if(id===version.current)wait(false)}
  }
  function read(source) {
    if(!source)return
    if(/\.wsphone$/i.test(source.name)){clear();unlock(source);return}
    run(async()=>{
      if(!chatMode){
        const input=await numberFile(source)
        const result=numbers(input)
        return ()=>{write(input);preview(result)}
      }
      if(/\.zip$/i.test(source.name))throw Error('请在文件管理里解压，再打开其中的 TXT 文件。')
      if(!/\.txt$/i.test(source.name)||source.size>2*1024*1024)throw Error('请选择 2 MiB 内的聊天 TXT。')
      const input=decodeList(await source.arrayBuffer())
      const parsed=await parseChatExport(input)
      return ()=>{write(input);load(parsed);sort(parsed.order)}
    })
  }
  function restore(data) {
    clear(data.kind);write(data.text)
    if(data.kind==='numbers'){preview(numbers(data.text));return}
    load(data.chat);select(data.peer);type(data.phone);sort(data.order)
  }
  function review(){
    run(async()=>{
      const result=chatMode?await chatRows(chat,peer,phone,order):numbers(text)
      return ()=>{preview(result);scrollTo(0,0)}
    })
  }
  const incoming=chatMode&&rows?rows.filter(r=>r.direction==='来信').length:0
  function change(next,value){
    preview(next);write(value);revise(v=>v+1)
  }
  const items=chatMode&&rows&&[['文字',rows.length],['客户来信',incoming],['助理回复',rows.length-incoming]]
  return <>
    <header><div class="bar"><div class="brand"><svg width="28" height="25" viewBox="0 0 28 25" aria-hidden="true"><path fill="#455aec" d="M0 24 8 1H14L6 24Z"/><path fill="#17213f" d="M8 1H14L21 24H15Z"/><path fill="#ff815e" d="M15 24 22 1H28L21 24Z"/></svg> WS Nexus</div>
      {(text||file||busy)?<button class="clear" onClick={()=>clear()}><X/>清空本页</button>:<span class="local"><Shield/>仅在本机</span>}
    </div></header>
    <main>
      <nav aria-label="功能"><button aria-pressed={chatMode} onClick={()=>{if(!chatMode)clear('chat')}} disabled={!!text||busy||!!file}><Messages/>私聊归档</button>
        <button aria-pressed={!chatMode} onClick={()=>{if(chatMode)clear('numbers')}} disabled={!!text||busy||!!file}><Phone/>独立号码</button></nav>
      {file?<section class="box"><h1>打开加密文件</h1><PhoneUnlock file={file} close={()=>unlock(null)} receive={restore}/></section>:<>
        {!rows&&(!chatMode||!chat)&&<section class="box intro">
          <div class="art">{chatMode?<Messages/>:<Contacts/>}<Check/></div>
          <h1>{chatMode?'整理一段私聊':'整理独立号码'}</h1>
          <p>{chatMode?'使用 WhatsApp 导出的文字记录。核对发言人和日期后，加密保存到手机。':'批量识别、核对重复和异常，单独保存。不创建客户，也不关联聊天。'}</p>
          {chatMode&&<details open={!!text||undefined}>
            <summary>也可以粘贴导出的聊天文字</summary>
            <textarea value={text} disabled={busy} spellcheck={false} onInput={e=>write(e.currentTarget.value)}
              aria-label="粘贴聊天文字" rows="6" placeholder="保留每条消息的日期、时间和发言人"/>
          </details>}
          {!chatMode&&<textarea value={text} disabled={busy} spellcheck={false} onInput={e=>write(e.currentTarget.value)}
              aria-label="号码清单" rows="5" placeholder={'粘贴清单，每行一个号码\n也可以选择通讯录或表格'}/>}
          <input hidden type="file" ref={picker} aria-label="选择本机文件" onChange={e=>{const f=e.currentTarget.files[0];e.currentTarget.value='';read(f)}}/>
          {text?<button class="btn primary" disabled={busy} onClick={()=>chatMode?read(new File([text],'私聊.txt')):review}>
            {chatMode?'识别聊天':'识别号码'}<ArrowRight/></button>:<>
            <button class="btn primary" disabled={busy} onClick={()=>picker.current.click()}><FileUp/>{chatMode?'选择聊天文件':'选择号码文件'}</button>
            <button class="btn soft" disabled={busy} onClick={()=>read(new File([sample(kind)],'示例.txt'))}>使用虚构示例<ArrowRight/></button>
            <small>{chatMode?'TXT · 2 MiB 内 · 最多 30,000 条':'TXT、CSV、TSV、VCF · 最多 10,000 行'}</small>
          </>}
        </section>}
        {chat&&!rows&&<section class="box">
          <div class="tools"><h1>核对双方身份</h1><button disabled={busy} onClick={()=>{load(null);select('');type('');sort('');warn('')}}>修改原文</button></div>
          <p>已识别 {chat.rows.length} 条文字，跳过 {chat.system} 条系统提示、{chat.media} 个媒体占位。</p>
          <fieldset disabled={busy}>
            <label>哪位是客户？<select value={peer} onChange={e=>{const p=e.currentTarget.value;select(p);type(phoneOf(p));warn('')}}>
              <option value="">选择客户发言人</option>{chat.speakers.map(p=><option key={p} value={p}>{p}</option>)}</select></label>
            {peer&&<p>另一位「{chat.speakers.find(p=>p!==peer)}」将标记为助理。</p>}
            <label>客户号码<input value={phone} inputMode="tel" maxLength={40} autoComplete="off" placeholder="保留区号与前导零" onInput={e=>type(e.currentTarget.value)}/></label>
            {!chat.order&&<label>日期顺序<select value={order} onChange={e=>sort(e.currentTarget.value)}>
              <option value="">原文 {chat.sample.original}，请选择</option><option value="dmy">日 / 月 / 年 · {chat.sample.dmy}</option>
              <option value="mdy">月 / 日 / 年 · {chat.sample.mdy}</option></select></label>}
            <button class="btn primary" onClick={review} disabled={!peer||!order||!phone}>预览私聊<ArrowRight/></button>
          </fieldset>
        </section>}
        {rows&&<>
          <section class="box"><h1>{chatMode?'私聊预览':'号码核对'}</h1>
            <p>{chatMode?'客户「'+peer+'」'+(phoneOf(peer)===phoneOf(phone)?'':' · '+phoneOf(phone)):
              '共 '+rows.length+' 条。点一条可修改，点状态可筛选。仅在本清单内核对，不关联客户。'}</p>
            {chatMode&&<div class="totals">{items.map(([name,n])=><div key={name}><strong>{n}</strong><small>{name}</small></div>)}</div>}
            <a href="#save">前往加密保存 ↓</a>
            {chatMode?<Preview rows={rows}/>:<PhoneLedger rows={rows} change={change}/>}
          </section>
          <section id="save" class="box"><Save key={revision} data={chatMode?{kind,text,phone:phoneOf(phone),peer,order}:{kind,text}} back={()=>{preview(null);scrollTo(0,0)}}/></section>
        </>}
        {busy&&<p role="status">正在本机整理…</p>}{error&&<p role="alert">{error}</p>}
        {!chat&&!rows&&!text&&<>
          <button class="restore" disabled={busy} onClick={()=>picker.current.click()}><Lock/>打开 .wsphone 加密文件<ArrowRight/></button>
          {chatMode&&<section class="steps"><h2>安卓手机怎么导出？</h2>
            <ol><li>在 WhatsApp 测试小号中打开一段双方都有发言的私聊。</li><li>点右上角「⋮」→ 更多 → 导出聊天记录，选择「不附带媒体」。</li><li>保存到手机。若为 ZIP，请解压后选择 TXT 文件。</li></ol>
          </section>}
        </>}
      </>}
      <footer><Shield/><span>只在这台设备上处理，不上传文件。请用测试资料。清空或刷新会移除本页内容，已下载的文件仍在。</span></footer>
    </main>
  </>
}
render(<PhoneDesk/>,document.getElementById('app'))
