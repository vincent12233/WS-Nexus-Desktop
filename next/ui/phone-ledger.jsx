import { useLayoutEffect, useMemo, useRef, useState } from 'preact/hooks'
import { FileUp, Search, Undo, X } from './icons.js'
import { decodeList, formatRows, labels, parseNumbers } from './numbers.js'
import { readVcard } from './chat-contacts.js'
import { PhoneUnlock } from './phone-unlock.jsx'

const limits={phone:64,device:120,slot:120,role:120,channel:120,note:2000}
const fields=Object.keys(limits)
const keyOf=value=>value.replace(/[\s()（）-]/g,'')
function looksLikeDate(value,key) {
  function valid(y,m,d) {
    return m>=1 && m<=12 && d>=1 && d<=new Date(Date.UTC(+y,+m,0)).getUTCDate()
  }
  const parts=value.match(/^(\d{1,2})-(\d{1,2})-(\d{4})$/)
  if(parts)return valid(parts[3],parts[1],parts[2])||valid(parts[3],parts[2],parts[1])
  const date=value.match(/^((?:19|20)\d\d)-(\d\d?)-(\d\d?)$/)||key.match(/^((?:19|20)\d\d)(\d\d)(\d\d)$/)
  return date&&valid(date[1],date[2],date[3])
}

function classify(rows) {
  const phones=new Map(),slots=new Map(),exact=new Map()
  const mark=(row,other,reason)=>{
    row.state='冲突'
    row.reason=reason+'，对照第 '+other.no+' 条'
  }
  function compare(index,key,row,reason){
    const other=index.get(key)
    if(!other)index.set(key,row)
    else {
      mark(row,other,reason)
      mark(other,row,reason)
    }
  }
  return rows.map((r,i)=>{
    const row={...r,no:i+1,state:'可登记',reason:''}
    const num=keyOf(r.phone)
    const position=r.device&&r.slot&&JSON.stringify([r.device,r.slot])
    const long=fields.find(k=>r[k].length>limits[k])
    if(long)row.reason=labels[long]+'过长'
    else if(!r.phone&&position)row.state='待补号'
    else if(looksLikeDate(r.phone,num))row.reason='疑似日期'
    else if(!/^\+?\d{7,15}$/.test(num))row.reason='请补齐 7 至 15 位号码'
    if(row.reason)return {...row,state:'待核对'}
    const content=JSON.stringify([...fields.map(k=>r[k]),r.sheet])
    if(exact.has(content))return {...row,state:'重复',reason:'与第 '+exact.get(content)+' 条完全相同'}
    exact.set(content,row.no)
    if(num)compare(phones,num,row,'同一号码有不同记录')
    if(position)compare(slots,position,row,'位置和编号相同')
    return row
  })
}

export function numbers(text){
  const list=parseNumbers(text)
  if(!list.length)throw Error('没有读到号码，请检查清单。')
  return list
}

export async function numberFile(source){
  if(/\.(vcf|vcard)$/i.test(source.name)){
    const {rows}=await readVcard(source,true)
    return formatRows(rows.map(r=>({
      ...r.registration, phone:r.raw.replace(/^tel:/i,''),
      note:r.registration.note||(!['未命名',r.raw].includes(r.name)?r.name:'')
    })),'tsv',true)
  }
  if(!/\.(csv|tsv|txt)$/i.test(source.name)||source.size>2*1024*1024)
    throw Error('请选择 2 MiB 内的 TXT、CSV、TSV 或 4 MiB 内的 VCF。')
  return decodeList(await source.arrayBuffer())
}

function Edit({row,close,apply,remove}) {
  const [error,warn]=useState('')
  function submit(event) {
    event.preventDefault()
    const values=Object.fromEntries(new FormData(event.currentTarget))
    for(const k of fields)values[k]=values[k].trim()
    if(!fields.some(k=>values[k]))return warn('请填写至少一项内容，或选择移除这条。')
    apply(values)
  }
  return <form autoComplete="off" onSubmit={submit}>
    <div class="tools"><h2>修改第 {row.no} 条</h2><button type="button" aria-label="取消修改" onClick={close}><X/></button></div>
    {row.reason&&<p>{row.reason}</p>}
    <div class="edit-fields">{fields.map(k=><label key={k}>{labels[k]}
      <input name={k} inputMode={k==='phone'?'tel':'text'} maxLength={limits[k]} defaultValue={row[k]} />
    </label>)}</div>
    {error&&<p role="alert">{error}</p>}
    <button class="btn primary">保存修改</button>
    <div class="tools"><button type="button" onClick={close}>取消</button>
      <button type="button" class="danger" onClick={remove} disabled={!remove}>移除这条</button></div>
  </form>
}

function Append({close,append}) {
  const [value,write]=useState(''),[error,warn]=useState(''),[busy,wait]=useState(false)
  const [file,unlock]=useState(null)
  const picker=useRef()
  async function read(source){
    if(!source)return
    if(/\.wsphone$/i.test(source.name)){unlock(source);return}
    wait(true);warn('')
    try{
      const data=await numberFile(source)
      if(picker.current)append(data)
    }catch(e){warn(e.message)}
    finally{wait(false)}
  }
  if(file)return <PhoneUnlock file={file} kind="numbers" close={()=>unlock(null)} receive={data=>append(data.text)}/>
  return <>
    <div class="tools"><h2>追加号码</h2><button aria-label="取消追加" onClick={close}><X/></button></div>
    <p>与清单中的号码一起核对，合并后最多 10,000 条。</p>
    <textarea rows="5" aria-label="粘贴新号码" placeholder="粘贴号码或表格" spellcheck={false} value={value} disabled={busy} onInput={e=>write(e.currentTarget.value)}/>
    <input ref={picker} hidden type="file" onChange={e=>{const f=e.currentTarget.files[0];e.currentTarget.value='';read(f)}}/>
    {error&&<p role="alert">{error}</p>}
    {value?<button class="btn primary" onClick={()=>{try{append(value)}catch(e){warn(e.message)}}}>追加并核对</button>:
      <button class="btn soft" disabled={busy} onClick={()=>picker.current.click()}><FileUp/>{busy?'正在读取…':'从清单、通讯录或加密文件追加'}</button>}
  </>
}

export function PhoneLedger({rows,change}){
  const [filter,select]=useState('全部'),[q,search]=useState(''),[at,page]=useState(0)
  const [previous,keep]=useState(null),[edit,open]=useState(null),[note,tell]=useState('')
  const dialog=useRef()
  useLayoutEffect(()=>{if(edit)dialog.current.showModal()},[edit])
  const list=useMemo(()=>classify(rows),[rows])
  const counts=useMemo(()=>{
    const counts={'全部':list.length,'可登记':0,'待补号':0,'重复':0,'冲突':0,'待核对':0}
    for(const row of list)counts[row.state]++
    return counts
  },[list])
  const result=useMemo(()=>{
    const query=q.trim().toLowerCase(),num=keyOf(query)
    return list.filter(r=>(filter==='全部'||r.state===filter)&&(!query||
      fields.some(k=>r[k].toLowerCase().includes(query))||num&&keyOf(r.phone).includes(num)))
  },[list,q,filter])
  const start=Math.min(at,Math.max(0,Math.floor((result.length-1)/25)*25))
  function close(){open(null)}
  function update(next,message,reset=false,undo=false){
    if(next.length>10000)throw Error('合计超过 10,000 条，请拆分清单。原清单没有改变。')
    const text=formatRows(next,'tsv',true,next.some(r=>r.sheet)?{sheet:'表格来源'}:{})
    keep(undo?null:rows)
    change(next,text)
    if(reset){search('');select('全部');page(0)}
    close();tell(message+'，请重新加密保存。')
  }
  function append(text){
    const more=numbers(text)
    update([...rows,...more],'已追加 '+more.length+' 条',true)
  }
  return <>
    <div class="tools"><button onClick={()=>open('add')}><FileUp/>追加号码</button>
      {previous&&<button onClick={()=>update(previous,'已撤销上一步',true,true)}><Undo/>撤销上一步</button>}</div>
    {note&&<p role="status">{note}</p>}
    <div class="states">{Object.entries(counts).map(([name,n])=>
      <button key={name} aria-pressed={name===filter} onClick={()=>{select(name);page(0)}}>{name}<b>{n}</b></button>)}</div>
    <div class="search"><Search/><input type="search" aria-label="搜索清单" placeholder="号码、位置、编号、备注" value={q}
      onInput={e=>{search(e.currentTarget.value);page(0)}}/></div>
    {filter==='重复'&&!q&&counts.重复>0&&<button class="btn soft" onClick={()=>update(
      rows.filter((_,i)=>list[i].state!=='重复'),'已移除 '+counts.重复+' 条完全重复记录',true
    )}>保留首条，移除 {counts.重复} 条完全重复记录</button>}
    {result.slice(start,start+25).map(r=><button key={r.no} class="record" onClick={()=>open(r)}>
      <div><small>第 {r.no} 条{r.sheet&&' · '+r.sheet}</small><b>{r.phone||'缺少号码'}</b>
        <small>{[r.device,r.slot,r.role,r.channel,r.note].filter(Boolean).join(' · ')}</small>
        {r.reason&&<small class="danger">{r.reason}</small>}</div>
      <span class={r.state==='可登记'?'good':'flag'}>{r.state}</span>
    </button>)}
    {!result.length&&<p>没有匹配的记录</p>}
    {result.length>25&&<div class="pager"><button disabled={!start} onClick={()=>page(start-25)}>上一页</button>
      <small>{start+1}–{Math.min(start+25,result.length)} / {result.length}</small>
      <button disabled={start+25>=result.length} onClick={()=>page(start+25)}>下一页</button></div>}
    {edit&&<dialog ref={dialog} onCancel={close} aria-label={edit==='add'?'追加号码':'修改号码'}>
      {edit==='add'?<Append close={close} append={append}/>:<Edit row={edit} close={close}
        apply={patch=>update(rows.map((r,i)=>i===edit.no-1?{...r,...patch}:r),'已修改第 '+edit.no+' 条')}
        remove={rows.length>1?()=>update(rows.filter((_,i)=>i!==edit.no-1),'已移除第 '+edit.no+' 条'):null}/>}
    </dialog>}
  </>
}
