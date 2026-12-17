import { useEffect, useMemo, useRef, useState } from 'preact/hooks'
import { Check, CircleAlert, Copy, FileUp, Lock, RotateCcw, Search, Undo, Clipboard, TableIcon, Vault, Phone, ChevronRight, X } from './icons.js'
import { Badge, Table, TableHeader, TableRow, TableHead, TableBody, TableCell } from './ui.jsx'
import { parseNumbers, readContacts, readJson, formatRows, labels, decodeList } from './numbers.js'
import { call, trial } from './api.js'
import { Modal, Pager, downloadFile, downloadWorkbook } from './modules.jsx'
import { PhoneUnlock } from './phone-unlock.jsx'
import { LegacyDatabase, useLegacyDatabase } from './legacy-database.jsx'
import './registry.css'

const sample = `多开手机1
001   0980001234   助理
002   0980005678   客服
003   0970009012   监控

多开手机2
001   0960003321   助理
002   0980001234   助理
003   0970000846   客服`

const statuses = ['全部','新增','更新','重复','冲突','异常']
const formats = {xlsx:'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',csv:'text/csv',tsv:'text/tab-separated-values',txt:'text/plain',json:'application/json',vcf:'text/vcard'}

function saveFile(text,format,name) {
  const content=['csv','tsv','txt'].includes(format)?'\uFEFF'+text:text
  downloadFile(name+'.'+format,content,formats[format])
}

async function readSource(file) {
  if (file.size>12*1024*1024) throw Error('单个文件不能超过 12 MB。')
  const suffix=file.name.split('.').at(-1).toLowerCase()
  let rows
  if (['xls','xlsx','xlsm','xlsb'].includes(suffix)) {
    const bytes=new Uint8Array(await file.arrayBuffer())
    let data=''
    for(let i=0;i<bytes.length;i+=24576) data+=btoa(String.fromCharCode(...bytes.subarray(i,i+24576)))
    rows=(await call('registry.spreadsheet',{name:file.name,data})).rows
  } else {
    const text=decodeList(await file.arrayBuffer())
    if (['csv','tsv','txt'].includes(suffix)) return text
    if (suffix==='vcf'||suffix==='vcard') rows=readContacts(text)
    else if (suffix==='json') rows=readJson(text)
    else throw Error('请选择表格、文本、JSON 或 VCF 通讯录。')
  }
  if (!rows.length) throw Error('文件中没有可识别的记录。')
  if (rows.length>10000) throw Error('一次最多导入 10000 条，请分批导入。')
  // 表格转换后可直接在左栏修正。精度有损的单元格必须保留警告，不能直接按号码导入。
  const sheet=rows.some(r=>r.sheet)
  return formatRows(rows.map(r=>({
    ...r, phone:r.issue?'【'+r.issue+'】'+r.phone:r.phone, sheet:r.sheet&&r.sheet+' · 第 '+r.line+' 行'
  })),'tsv',true,sheet?{sheet:'表格来源'}:{})
}

function RecordDialog({record, close, save, busy, error}) {
  const ref=useRef()
  const [row,setRow]=useState(record.row)
  const deleting=record.remove
  const transfer=!!record.row.id && !!record.row.device && record.row.device!==row.device.trim()
  const title=record.correct?'修正导入行':deleting?'删除手机号':row.id?'编辑手机号':'新增手机号'
  useEffect(()=>ref.current.showModal(),[])
  return <dialog ref={ref} aria-label={title} onCancel={e=>{e.preventDefault(); if(!busy) close()}}>
    <form class="modal number-form" onSubmit={e=>{e.preventDefault(); save(row,transfer)}}>
      <header><h2>{title}</h2><button class="icon" type="button" onClick={close} disabled={busy} aria-label="关闭"><X/></button></header>
      {record.correct && <p>{row.fromDatabase?'原库第 '+row.line+' 条 · '+row.sourceId:row.sheet||'原文第 '+row.line+' 行'} · {row.reason||row.status}</p>}
      {deleting ? <p>确认从独立台账删除 {row.device} {row.phone||row.slot}？</p> :
        <div>{Object.entries(labels).map(([k,label])=>
          <label key={k}>{label}<input type="text" value={row[k]||''} onInput={e=>setRow({...row,[k]:e.currentTarget.value})}
            autoComplete="off" placeholder={k==='phone'?'保留原始号码，不补区号':''}/></label>)}</div>}
      {row.updatedAt && <small>登记于 {new Date(row.createdAt).toLocaleString()}，更新于 {new Date(row.updatedAt).toLocaleString()}{row.batchId?' · 批次 #'+row.batchId:''}</small>}
      {transfer && <p class="attention">将从 {record.row.device} {row.device.trim()?'转移到 '+row.device:'移除设备归属'}。</p>}
      {record.correct && <small>{row.fromDatabase?'只修正当前预览，旧库保持不变。':'清单将整理成表格并重新识别。'}请重新核对更新和转移选项。</small>}
      {error && <p class="attention" role="alert">{error}</p>}
      <footer><button type="button" class="btn" onClick={close} disabled={busy}>取消</button>
        <button class="btn primary" disabled={busy}>{record.correct?'修正并重新识别':deleting?'确认删除':transfer?'确认转移':'保存'}</button></footer>
    </form>
  </dialog>
}

function NumberPager({offset,limit,total,onChange}) {
  if(total<=limit) return null
  return <div class="number-pager">
    <form onSubmit={e=>{e.preventDefault();onChange((Number(e.currentTarget.elements.page.value)-1)*limit)}}>
      <input key={offset} name="page" type="number" min="1" max={Math.ceil(total/limit)} required
        aria-label="页码" defaultValue={1+offset/limit}/> / {Math.ceil(total/limit)}
      <button class="link">跳转</button>
    </form>
    <Pager {...{offset,limit,total,onChange}}/>
  </div>
}

function Rows({rows, locate, choose, correct, busy}) {
  const [offset,page]=useState(0)
  useEffect(()=>{if(!rows.length) page(0)},[rows.length])
  const channel=rows.some(r=>r.channel)
  const note=rows.some(r=>r.note)
  return <>
    <div class="records" key={offset}>
    <Table aria-label="识别预览">
      <TableHeader><TableRow>
        <TableHead>手机位置</TableHead><TableHead>编号</TableHead><TableHead>手机号码</TableHead><TableHead>角色</TableHead>
        {channel && <TableHead>接码渠道</TableHead>}{note && <TableHead>备注</TableHead>}
        <TableHead>状态</TableHead>
      </TableRow></TableHeader>
      <TableBody>{rows.slice(offset,offset+100).map((r,i)=>{
        const warning=r.status==='冲突' || r.status==='异常'
        return <TableRow key={r.id??i} class={warning?'warning':''}>
          <TableCell><span class="device">{r.device && <Phone/>}{r.device||'—'}</span></TableCell>
          <TableCell>{r.slot||'—'}</TableCell><TableCell class="phone-text">{r.phone||'—'}
            {r.sheet&&<small>{r.sheet}</small>}
          </TableCell>
          <TableCell>{r.role||'—'}</TableCell>
          {channel && <TableCell>{r.channel||'—'}</TableCell>}{note && <TableCell>{r.note||'—'}</TableCell>}
          <TableCell><div class="number-actions">
              <button class="flag" data-status={r.status} title={'定位第 '+r.line+' 行 '+(r.reason||'')} onClick={()=>locate(r)}>
                <Badge variant="secondary">{warning?<CircleAlert/>:r.status==='重复'?<Copy/>:<Check/>}{r.status}</Badge>
              </button>
              <button class="link" disabled={busy} onClick={()=>correct(r)}>修正</button>
              {r.canTransfer && <label><input type="checkbox" disabled={busy} checked={!!r.transfer} onChange={e=>choose(r,{transfer:e.currentTarget.checked})}/>从 {r.previousDevice} 转移</label>}
              {r.status==='更新' && <label><input type="checkbox" disabled={busy} checked={!r.skip} onChange={e=>choose(r,{skip:!e.currentTarget.checked})}/>更新资料</label>}
              {['更新','新增'].includes(r.status) && r.reason && <small class="change-detail">{r.reason}</small>}
          </div></TableCell>
        </TableRow>
      })}</TableBody>
    </Table>
    {!rows.length && <p class="empty">暂无记录</p>}
    </div>
    <NumberPager offset={offset} limit={100} total={rows.length} onChange={page}/>
  </>
}

function PreviewFilters({counts,filter,setFilter,rows,origin}) {
  return <div class="filters">{statuses.filter(s=>!['更新','异常'].includes(s)||counts[s]).map(s=>
    <button key={s} data-status={s} aria-pressed={s===filter} onClick={()=>setFilter(s)}>{s} <span>{counts[s]}</span></button>)}
    {!rows[0]?.fromDatabase && ['冲突','异常','重复'].includes(filter) && <button class="link" onClick={()=>exportSkipped(skippedRows(rows),origin)}>导出跳过明细</button>}
  </div>
}
const countStatus=rows=>Object.fromEntries(statuses.map(s=>[s,s==='全部'?rows.length:rows.filter(r=>r.status===s).length]))

function Importer({demo, text, update, run, busy, origin, setOrigin}) {
  const source=useRef(), picker=useRef(), gutter=useRef()
  const [plan,setPlan]=useState(null)
  const [filter,setFilter]=useState('全部')
  const [error,setError]=useState('')
  const [reading,setReading]=useState(false)
  const [mobile,mobileFile]=useState(null)
  const [pending,offer]=useState(null)
  const [correction,setCorrection]=useState(null)
  const request=useRef(0)
  const numbers=useMemo(()=>text.split('\n').map((_,i)=>i+1).join('\n'),[text])
  useEffect(()=>{
    const id=++request.current
    const timer=setTimeout(async()=>{
      try {
        const rows=parseNumbers(text)
        const result=rows.length?await call('registry.preview',{rows}):{rows:[]}
        if (id===request.current) setPlan(result)
      } catch(e) { if(id===request.current) setError(e.message) }
    },160)
    return ()=>{clearTimeout(timer);request.current++}
  },[text])
  function change(next,filename='') {
    setOrigin(filename)
    setError('')
    setFilter('全部')
    if (next!==text) { request.current++; setPlan(null) }
    else if (plan) setPlan({...plan,rows:plan.rows.map(r=>({...r,skip:false,transfer:false}))})
    update(next)
  }
  function receive(value,name){
    if(text.trim())offer({value,name})
    else change(value,name)
  }
  function combine(append){
    try{
      let next=pending.value
      if(append){
        const incoming=parseNumbers(next)
        if(!incoming.length)throw Error('新清单没有可追加的记录。')
        const list=[...parseNumbers(text),...incoming]
        if(list.length>10000)throw Error('合并后超过 10,000 条，请分批导入。')
        next=formatRows(list,'tsv',true,list.some(r=>r.sheet)?{sheet:'表格来源'}:{})
      }
      change(next,append?'合并清单':pending.name)
      offer(null)
    }catch(e){offer({...pending,error:e.message})}
  }
  async function loadFile(e) {
    const file=e.currentTarget.files[0]
    if(!file) return
    e.currentTarget.value=''
    if(!trial&&/\.wsphone$/i.test(file.name)){mobileFile(file);return}
    setReading(true)
    try { receive((await readSource(file)).replace(/\r\n?/g,'\n'),file.name) }
    catch(e) { setError(e instanceof SyntaxError?'JSON 格式有误，请检查文件。':e.message) }
    finally { setReading(false) }
  }
  function locate(r) {
    const input=source.current
    const lines=text.split('\n')
    const end=lines.slice(0,r.line).join('\n').length
    input.focus()
    input.setSelectionRange(end-lines[r.line-1].length,end)
    input.scrollTop=(r.line-1)*28-input.clientHeight/2+28
  }
  const analyzing=!!text&&!plan&&!error
  const rows=plan?.rows||[]
  function correct(row) {
    const fixed=rows.map(r=>({...r,...(r===correction?row:{}),sheet:r.sheet||'原文 · 第 '+r.line+' 行'}))
    change(formatRows(fixed,'tsv',true,{sheet:'表格来源'}),origin)
    setCorrection(null)
  }
  const counts=countStatus(rows)
  const preview=filter==='全部'?rows:rows.filter(r=>r.status===filter)
  const issue=preview.find(r=>!r.transfer && ['冲突','异常'].includes(r.status))
  const count=rows.filter(r=>r.status==='新增'||r.status==='更新'&&!r.skip||r.transfer).length
  const choose=(row,patch)=>setPlan({...plan,rows:rows.map(r=>r===row?{...r,...patch}:r)})
  return <div class="importer">
    {pending&&<Modal title="保留当前清单吗？" close={()=>offer(null)}>
      <p>已有未导入的内容。追加会把两份清单整理成一张表，重新核对所有号码。替换会移除当前预览。</p>
      {pending.error&&<p class="attention" role="alert">{pending.error}</p>}
      <div class="form-actions">
        <button class="btn" onClick={()=>offer(null)}>取消</button>
        <button class="btn" onClick={()=>combine(false)}>替换预览</button>
        <button class="btn primary" onClick={()=>combine(true)}>追加并核对</button>
      </div>
    </Modal>}
    {mobile&&<Modal title="打开手机号码文件" close={()=>mobileFile(null)}>
      <PhoneUnlock file={mobile} kind="numbers" close={()=>mobileFile(null)} receive={data=>receive(data.text,mobile.name)}/>
    </Modal>}
    <section class="source">
      <header><h2 title={origin}><Clipboard/>{origin||"粘贴原文"}</h2>{(text||demo) &&
        <button class="link" disabled={busy||reading} onClick={()=>change(text?'':sample)}>{text?'清空':'加载示例'}</button>}</header>
      <div class="editor">
        <pre ref={gutter} aria-hidden="true">{numbers}</pre>
        <textarea ref={source} wrap="off" spellcheck={false} value={text} aria-label="号码清单"
          disabled={busy||reading} placeholder="粘贴号码、分组清单或表格" onInput={e=>change(e.currentTarget.value)}
          onScroll={e=>gutter.current.scrollTop=e.currentTarget.scrollTop}/>
      </div>
      <div class="file">
        <input hidden type="file" accept={".xlsx,.xls,.xlsm,.xlsb,.txt,.csv,.tsv,.json,.vcf,.vcard"+(trial?"":",.wsphone")} ref={picker} onChange={loadFile}/>
        <button class="btn" disabled={busy||reading} onClick={()=>picker.current.click()}><FileUp/>{reading?'正在读取':'选择文件'}</button>
        <small>Excel、TXT、CSV、TSV、JSON、VCF{!trial&&'、手机加密文件'}</small>
      </div>
      {error && <p role="alert" class="attention">{error}</p>}
      {demo && text!==sample && text && <button class="link" onClick={()=>change(sample)} disabled={reading||busy}><RotateCcw/>恢复示例</button>}
    </section>
    <section class="preview" aria-busy={analyzing||busy||reading}>
      <header><h2><TableIcon/>识别预览</h2><small role="status">{reading?'正在读取文件…':analyzing?'正在识别号码并检查重复…':busy?'正在保存本批号码…':'点击状态可定位原文'}</small></header>
      <PreviewFilters {...{counts,filter,setFilter,rows,origin}}/>
      {!analyzing&&<Rows key={filter} rows={preview} locate={locate} choose={choose} correct={setCorrection} busy={busy||reading}/>}
      {issue && <button class="issue" onClick={()=>locate(issue)}>
        <CircleAlert/>第 {issue.line} 行{issue.status==='冲突'?'的号码出现在不同设备上':' · '+issue.reason}<span>定位原文<ChevronRight/></span>
      </button>}
      <footer>
        <small>{rows.length>count?'将跳过 '+(rows.length-count)+' 条':counts['更新']?'空白字段不覆盖已有资料':'仅导入本批新增号码'}</small>
        <button class="btn primary" disabled={!count||!!error||reading||busy} onClick={()=>run('import',plan)}>确认导入 {count} 条<ChevronRight/></button>
      </footer>
    </section>
    {correction && <RecordDialog record={{row:correction,correct:true}} save={correct} close={()=>setCorrection(null)}/>}
  </div>
}

const fresh = {search:'',device:'',role:'',channel:'',missing:false}

function Bulk({operation,count,close,save,busy,error}) {
  const [patch,setPatch]=useState({})
  const [transfer,approve]=useState(false)
  return <Modal title={'批量'+operation+' · '+count+' 条'} close={close}>
    {operation==='删除'
      ? <p>这 {count} 条登记将从独立台账中删除。删除后可撤销本批，客户资料不受影响。</p>
      : <>
        <p>仅更新填写的字段，空白会保留原值。编号和号码需逐行核对。</p>
        <div class="form-grid">{['role','channel','device','note'].map(k=>
          <label class="field" key={k}>{labels[k]}<input value={patch[k]||''} onInput={e=>{if(k==='device')approve(false);setPatch({...patch,[k]:e.currentTarget.value})}}/></label>)}</div>
        {patch.device?.trim()&&<label class="attention"><input type="checkbox" checked={transfer} onChange={e=>approve(e.currentTarget.checked)}/> 确认将所选号码转移到 {patch.device}</label>}
      </>}
    {error && <p class="attention" role="alert">{error}</p>}
    <div class="form-actions"><button class="btn" disabled={busy} onClick={close}>取消</button>
      <button class="btn primary" disabled={busy || patch.device?.trim()&&!transfer} onClick={()=>save({operation,patch,transfer})}>确认{operation} {count} 条</button>
    </div>
  </Modal>
}

function impact(batch) {
  if (batch.operation==='删除') return '恢复删除 '+batch.count+' 条'
  return [batch.added && '移除新增 '+batch.added+' 条',batch.count>batch.added && '还原资料 '+(batch.count-batch.added)+' 条'].filter(Boolean).join('，')
}

function BatchHistory({id,review,run,busy,error}) {
  const [offset,page]=useState(0)
  const [result,setResult]=useState(null)
  const [failure,fail]=useState('')
  useEffect(()=>{
    let live=true
    setResult(null)
    fail('')
    call('registry.history',{batchId:id,offset}).then(data=>{if(live)setResult(data)})
      .catch(e=>{if(live)fail(e.message)})
    return ()=>{live=false}
  },[id,offset])
  const batch=result?.batch
  const close=()=>{if(!busy)review(null)}
  return <Modal wide title={id?'核对撤销 · 第 '+id+' 批':'批次记录'} close={close}>
    <div class="number-history">
      {batch ? <p><strong>{batch.operation} {batch.count} 条</strong>　撤销会{impact(batch)}，涉及整个批次。</p> :
        !id && <p>保留尚未撤销的导入、批量编辑和批量删除。单条修改和跳过的原文不在这里。</p>}
      {result && <div class="module-table" key={offset}>
        {batch ? <table>
          <thead><tr><th>号码</th><th>设备与编号</th><th>撤销影响</th></tr></thead>
          <tbody>{result.rows.map(({id,item,change,diff})=><tr key={id}>
            <td>{item?.phone||(item?'—':'登记 #'+id)}<small>{item?.role} {item?.channel}</small></td>
            <td>{[item?.device,item?.slot].filter(Boolean).join(' · ')||'—'}</td>
            <td>{change}{diff&&<small>{diff}</small>}</td>
          </tr>)}</tbody>
        </table> : <table>
          <thead><tr><th>批次</th><th>写入时间</th><th>操作</th><th>涉及记录</th><th>核对状态</th><th/></tr></thead>
          <tbody>{result.rows.map(b=><tr key={b.batchId}>
            <td>#{b.batchId}</td><td>{b.stamp?new Date(b.stamp).toLocaleString('zh-CN',{hour12:false}):'未保留'}</td>
            <td>{b.operation}</td><td>{b.count} 条</td>
            <td>{b.blocked?b.blocked+' 条后续变更':'可核对'}</td>
            <td><button class="link" onClick={()=>review(b.batchId)}>查看明细</button></td>
          </tr>)}</tbody>
        </table>}
        {!result.total && <p class="empty">暂无批次记录</p>}
      </div>}
      {result && <NumberPager offset={offset} limit={20} total={result.total} onChange={page}/>}
      {batch?.operation==='删除' && <p>确认时会复查号码和待补位置，遇到重新登记的记录将取消整批恢复。</p>}
      {!!batch?.blocked && <p class="attention">{batch.blocked} 条记录后来已被改动、移除或占用原位置，已禁止撤销。变更行仅显示能核实的原资料。</p>}
      {(failure||error)&&<p class="attention" role="alert">{failure||error}</p>}
      {!!id && <div class="form-actions">
        <button class="link" disabled={busy} onClick={()=>review(0)}>全部批次</button>
        <button class="btn" disabled={busy} onClick={close}>取消</button>
        <button class="btn primary" disabled={busy||!batch||!!batch.blocked||!!error}
          onClick={()=>run('undo',{batchId:id,revision:result.revision,operation:batch.operation})}>确认撤销</button>
      </div>}
    </div>
  </Modal>
}

function skippedRows(rows) {
  return rows.filter(r=>r.skip||r.status==='异常'||r.status==='重复'||r.status==='冲突'&&!r.transfer)
}

function exportSkipped(rows,source) {
  const extra={source:'来源',sheet:'表格来源',line:'清单行号',status:'状态',reason:'跳过原因'}
  if(rows.some(r=>r.fromDatabase))Object.assign(extra,{sourceId:'原登记编号',sourceCreated:'原登记时间',sourceUpdated:'原更新时间'})
  saveFile(formatRows(rows.map(r=>({...r,source:source||'粘贴清单',reason:r.skip?(r.fromDatabase?'手动跳过':'取消更新'):r.reason})),'csv',false,extra),'csv','手机号登记未导入')
}

function Receipt({result,review,close}) {
  const {batchId,count,summary:s,skipped,source}=result
  return <div class="number-receipt" role="status">
    <div>
      <strong>{source} · 已导入 {count} 条</strong>
      <span>新增 {s.added}　更新 {s.updated}　转移 {s.moved}</span>
      {!!skipped.length && <span>跳过 {skipped.length} 条（重复 {s.duplicate}，冲突 {s.conflict}，异常 {s.invalid}，{skipped.some(r=>r.fromDatabase)?'手动跳过':'取消更新'} {s.skipped}）</span>}
    </div>
    {!!skipped.length && <button class="link" title="跳过的原文不存入台账，请在关闭前导出" onClick={()=>exportSkipped(skipped,source)}>导出跳过明细</button>}
    <button class="link" onClick={()=>review(batchId)}>查看第 {batchId} 批</button>
    <button class="icon" aria-label="关闭导入结果" onClick={close}><X/></button>
  </div>
}

function Ledger({review,book,filters,scope,change,busy,edit,run,download,report,offset,page,limit,resize,notice,error,hold}) {
  const [selection,select]=useState(new Set())
  const [all,selectAll]=useState(false)
  const [operation,setOperation]=useState('')
  const [inline,setInline]=useState(null)
  const rows=book.rows
  const fetching=book.scope!==scope
  const count=all?book.total:selection.size
  const checked=all || rows.length>0&&rows.every(row=>selection.has(row.id))
  useEffect(()=>{select(new Set());selectAll(false);setInline(null)},[scope,book.revision])
  useEffect(()=>{hold(!!inline||count>0);return ()=>hold(false)},[!!inline,count>0])
  function toggle(ids,on) {
    const next=new Set(selection)
    for(const id of ids) on?next.add(id):next.delete(id)
    select(next)
  }
  async function copy(phone) {
    if (navigator.clipboard?.writeText) {
      try {await navigator.clipboard.writeText(phone); return report('号码已复制')}
      catch { /* 在禁用剪贴板接口的桌面壳中使用系统复制 */ }
    }
    const temp=document.createElement('textarea')
    temp.value=phone; document.body.append(temp); temp.select()
    let ok=false
    try {ok=document.execCommand?.('copy')} catch {ok=false}
    temp.remove()
    report(ok?'号码已复制':'无法复制，请在编辑框中手动复制号码')
  }
  const bulk=value=>{report('');setOperation(value)}
  return <section class="ledger" data-hold-refresh={inline||count?true:undefined}>
    <header>
      <label class="find"><Search/><input type="search" disabled={busy} value={scope.search} placeholder="查找号码、设备或角色" onInput={e=>change({...scope,search:e.currentTarget.value})}/></label>
      <span role="status">{notice}</span>
      {!!book.lastBatch && <button class="btn" disabled={busy} onClick={()=>review(book.lastBatch)}><Undo/>撤销{book.lastKind}</button>}
      <select class="btn" aria-label="导出当前筛选的号码" disabled={busy||fetching||!book.total} onChange={e=>{download(e.currentTarget.value);e.currentTarget.value=''}}>
        <option value="">导出筛选结果</option>
        {Object.keys(formats).map(fmt=><option key={fmt} value={fmt}>{fmt.toUpperCase()}</option>)}
      </select>
      <button class="btn primary" disabled={busy} onClick={()=>edit({row:{}})}>新增手机号</button>
    </header>
    <div class="toolbar registry-filters">
      {['device','role','channel'].map(k=><select key={k} class="btn" disabled={busy} aria-label={labels[k]} value={scope[k]} onChange={e=>change({...scope,[k]:e.currentTarget.value})}>
        <option value="">全部{labels[k]}</option>
        {(filters[k]||[]).map(value=><option key={value} value={value}>{value}</option>)}
      </select>)}
      <label><input type="checkbox" checked={scope.missing} disabled={busy} onChange={e=>change({...scope,missing:e.currentTarget.checked})}/> 仅看待补号码</label>
      {Object.values(scope).some(Boolean)&&<button class="link" onClick={()=>change(fresh)}>重置筛选</button>}
      {book.total>10&&<select class="btn" aria-label="每页条数" value={limit} disabled={busy} onChange={e=>{page(0);resize(Number(e.currentTarget.value))}}>
        {[10,20,50,100].map(n=><option key={n} value={n}>每页 {n} 条</option>)}
      </select>}
      <small>登记 {book.total}　有效号码 {book.valid||0}　设备 {book.devices||0}　重复 {book.duplicates||0}</small>
    </div>
    {!fetching&&count>0&&<div class="toolbar registry-actions">
      <strong>已选 {count} 条</strong>
      {!all&&book.total>count&&<button class="link" disabled={busy} onClick={()=>selectAll(true)}>选择全部 {book.total} 条匹配记录</button>}
      <button class="btn" disabled={busy} onClick={()=>bulk('编辑')}>批量编辑</button>
      <button class="link attention" disabled={busy} onClick={()=>bulk('删除')}>批量删除</button>
      <button class="link" disabled={busy} onClick={()=>{select(new Set());selectAll(false)}}>取消选择</button>
    </div>}
    <div class="records"><Table aria-label="全部号码"><TableHeader><TableRow>
      <TableHead><input type="checkbox" aria-label="选择本页" disabled={busy||fetching||!rows.length} checked={checked} onChange={e=>{selectAll(false);toggle(rows.map(r=>r.id),e.currentTarget.checked)}}/></TableHead>
      {Object.values(labels).map(label=><TableHead key={label}>{label}</TableHead>)}<TableHead>操作</TableHead>
    </TableRow></TableHeader><TableBody>
      {rows.map(row=>{
        const updating=row.id===inline?.id
        return <TableRow key={row.id}>
          <TableCell><input type="checkbox" aria-label={'选择 '+(row.phone||row.slot)} checked={all||selection.has(row.id)} disabled={busy||fetching||all} onChange={e=>toggle([row.id],e.currentTarget.checked)}/></TableCell>
          {Object.keys(labels).map(k=><TableCell key={k} title={row[k]}>
            {updating&&!['phone','slot','device'].includes(k)
              ? <input class="control" aria-label={labels[k]} value={inline[k]} onInput={e=>setInline({...inline,[k]:e.currentTarget.value})}/>
              : k==='phone'&&row.phone?<button class="link phone-text" title="复制号码" onClick={()=>copy(row.phone)}>{row.phone}<Copy/></button>:row[k]||'—'}
          </TableCell>)}
          <TableCell><div class="number-actions">
            {updating ? <>
              <button class="link" disabled={busy} onClick={()=>run('save',{row:inline})}>保存</button>
              <button class="link" onClick={()=>setInline(null)}>取消</button>
            </>:<>
              <button class="link" disabled={busy} onClick={()=>edit({row})}>编辑</button>
              <button class="link" disabled={busy} onClick={()=>setInline(row)}>快改</button>
              <button class="link" disabled={busy} onClick={()=>edit({row,remove:true})}>删除</button>
            </>}
          </div></TableCell>
        </TableRow>
      })}
    </TableBody></Table>{!rows.length&&<p class="empty">暂无记录</p>}</div>
    <Pager total={book.total} limit={limit} offset={offset} onChange={page}/>
    {operation&&<Bulk operation={operation} count={count} busy={busy} error={error} close={()=>!busy&&bulk('')}
      save={async data=>{if(await run('bulk',{...scope,...data,count,all,ids:[...selection],revision:book.revision}))setOperation('')}}/>}
  </section>
}

export function Registry({demo,empty,peerRevision,active}) {
  const [held,hold]=useState(false)
  const [applied,synced]=useState(peerRevision)
  useEffect(()=>{
    if(active&&!held)synced(peerRevision)
  },[active,held,peerRevision])
  const [importing,setImporting]=useState(demo&&!empty)
  const [paste,setPaste]=useState(demo&&!empty?sample:'')
  const [origin,setOrigin]=useState('')
  const [history,setHistory]=useState(null)
  const [receipt,setReceipt]=useState(null)
  const [migrating,migrate]=useState(false)
  const [book,setBook]=useState({rows:[],total:0})
  const [scope,setScope]=useState(fresh)
  const [filters,setFilters]=useState({})
  const [offset,setOffset]=useState(0)
  const [limit,resize]=useState(50)
  const [refresh,setRefresh]=useState(0)
  const [busy,setBusy]=useState(false)
  const [error,setError]=useState('')
  const [notice,notify]=useState('')
  const [record,setRecord]=useState()
  const mounted=useRef(true)
  useEffect(()=>()=>{mounted.current=false},[])
  useEffect(()=>{
    let live=true
    call('registry.filters').then(values=>{if(live)setFilters(values)}).catch(e=>{if(live)setError(e.message)})
    return ()=>{live=false}
  },[refresh,applied])
  useEffect(()=>{
    let current=true
    const timer=setTimeout(()=>{
      call('registry.list',{...scope,offset,limit}).then(result=>{
        if (!current) return
        if (!result.rows.length && offset) setOffset(0)
        else setBook({...result,scope})
      }).catch(e=>{if(current) setError(e.message)})
    },scope.search?120:0)
    return ()=>{current=false; clearTimeout(timer)}
  },[scope,offset,limit,refresh,applied])
  function report(value){setError('');notify(value)}
  function review(id) { setHistory(id);setError('') }
  function edit(item) { setRecord(item); setError('') }
  function change(next) { setScope(next);setOffset(0);report('') }
  function imported(result){
    change(fresh)
    setReceipt(result)
    setImporting(false)
    setRefresh(n=>n+1)
  }
  async function run(action,payload) {
    if(busy) return false
    setBusy(true);report('')
    try {
      // Keep preview labels and source locations in the receipt only.
      const input=action==='import'?{revision:payload.revision,rows:payload.rows.map(
        ({device,slot,phone,role,channel,note,issue,skip,transfer})=>({device,slot,phone,role,channel,note,issue,skip,transfer})
      )}:payload
      const result=await call('registry.'+action,input)
      const kind=payload.operation||'导入'
      const message=({import:'',delete:'已删除',save:'已保存',undo:'已撤销'+kind,bulk:'已'+payload.operation+' '+result.count+' 条'})[action]
      if(action==='import')imported({...result,source:origin||'粘贴清单',skipped:skippedRows(payload.rows)})
      if(action==='undo') {
        review(null)
        if(receipt?.batchId===payload.batchId) setReceipt(null)
      }
      notify(message)
      setRecord(null)
      if(action!=='import')setRefresh(n=>n+1)
      return true
    } catch(e) { setError(e.message);return false }
    finally { setBusy(false) }
  }
  async function download(format) {
    if(!format) return
    setBusy(true);setError('')
    try {
      if(format==='xlsx'){
        const result=await call('registry.excel',{...scope,revision:book.revision})
        if(mounted.current) downloadWorkbook('手机号登记',result.data)
        return
      }
      const rows=[]
      while(rows.length<book.total){
        const batch=await call('registry.list',{...scope,before:rows.at(-1)?.id??0,limit:1000,exporting:true})
        if (!mounted.current) return
        if(!batch.rows.length || batch.revision!==book.revision) throw Error('号码记录有变动，请重新导出。')
        rows.push(...batch.rows)
      }
      if(format==='vcf' && rows.some(r=>!r.phone)) throw Error('部分记录还没有号码，请补齐后再导出通讯录。')
      saveFile(formatRows(rows,format),format,'手机号登记')
    } catch(e) { setError(e.message) }
    finally { setBusy(false) }
  }
  return <div class="registry" aria-busy={busy}>
    <header class="page-heading"><h1><Phone/>手机号登记</h1><Badge variant="outline"><Lock/>独立台账</Badge></header>
    <div class="subnav">
      <button disabled={busy} aria-pressed={!importing} onClick={()=>setImporting(false)}>{Object.values(scope).some(Boolean)?'匹配号码':'全部号码'} <span>{book.total}</span></button>
      <button disabled={busy} onClick={()=>review(0)}>批次记录</button>
      <button disabled={busy} aria-pressed={importing} onClick={()=>{change(fresh);setImporting(true)}}>批量导入</button>
      {!trial&&!demo&&<button class="number-migrate" disabled={busy} onClick={()=>migrate(true)}><Vault/>旧库迁移</button>}
      <small>{trial?'云端临时处理':'仅在本机处理'}，不关联客户</small>
    </div>
    {migrating&&<RegistryMigration close={()=>migrate(false)} imported={imported}/>}
    {held&&applied!==peerRevision&&<p class="attention" role="status">有新数据，结束编辑或取消选择后自动更新。</p>}
    {history!==null && <BatchHistory key={history} id={history} {...{review,run,busy,error}}/>}
    {!importing && receipt && <Receipt result={receipt} review={review} close={()=>setReceipt(null)}/>}
    {error && !record && history===null && <p class="attention" role="alert">{error} <button class="link" onClick={()=>{report('');setRefresh(n=>n+1)}}>{importing?'重新预览':'刷新台账'}</button></p>}
    {importing ? <Importer origin={origin} setOrigin={setOrigin} key={refresh} demo={demo} text={paste} update={setPaste} run={run} busy={busy}/> :
      <Ledger {...{hold,review,book,filters,scope,change,busy,edit,run,download,report,offset,page:setOffset,limit,resize,notice,error}}/>}
    {record && <RecordDialog record={record} busy={busy} error={error} close={()=>edit(null)}
      save={(row,transfer)=>record.remove?run('delete',{id:row.id,version:row.version}):run('save',{row,transfer})}/>}
  </div>
}

// Keep source clock time and timezone visible without converting legacy local timestamps.
const sourceTime=text=>text.replace(/^(\d{4}-\d\d-\d\d)T(\d\d:\d\d:\d\d)(?:\.0+)?(Z|[+-]\d\d:\d\d)$/,
  (_,day,time,zone)=>day+' '+time+' '+(zone==='Z'?'UTC':zone))

// Keep a database preview separate from the editable text draft. Re-reading a batch
// or correcting a row rebuilds every decision against the latest local revision.
function RegistryMigration({close,imported}) {
  const [busy,setBusy]=useState(false)
  const [error,fail]=useState('')
  const [progress,setProgress]=useState('')
  const [backup,setBackup]=useState(true)
  const [plan,setPlan]=useState(null)
  const [correction,correct]=useState(null)
  const [previous,setPrevious]=useState(null)
  const [filter,filterBy]=useState('全部')
  const [offset,page]=useState(0)
  const clearError=()=>fail('')
  const setFilter=s=>{filterBy(s);page(0)}
  async function run(fn){
    if(busy)return
    setBusy(true);clearError()
    try {await fn()} catch(e){fail(e.message)}
    finally {setBusy(false);setProgress('')}
  }
  async function request(rows){
    const next=await call('registry.preview',{rows})
    for(const [i,r] of next.rows.entries()){
      if(correction?.line===r.line&&r.issue)throw Error(r.issue)
      if(rows[i].skip&&['新增','更新'].includes(r.status))r.skip=true
    }
    setPlan(next);setFilter('全部');correct(null)
  }
  const database=useLegacyDatabase({domain:"registry",run,clearError,setProgress,request})
  const rows=plan?.rows||[], origin=rows[0]?.sheet
  const shown=filter==='全部'?rows:rows.filter(r=>r.status===filter)
  const skipped=skippedRows(rows), count=rows.length-skipped.length
  function choose(row,patch){
    setPlan({...plan,rows:rows.map(r=>r===row?{...r,...patch}:r)})
  }
  function save(fixed){
    run(()=>request(rows.map(r=>r===correction?fixed:r)))
  }
  function submit(){
    run(async()=>{
      if(backup){setProgress('正在备份工作区');await call('maintenance.backup')}
      setProgress('正在写入独立台账')
      const result=await call('registry.import',plan)
      const receipt={...result,source:origin,skipped}
      imported(receipt)
      if(database.advance()){setPlan(null);setPrevious(receipt)}
      else close()
    })
  }
  return <Modal wide title="旧库手机号迁移" close={()=>{if(!busy)close()}}>
    <div class="number-migration" inert={busy}>
      {!plan?<>
        {previous&&<div class="number-last" role="status">
          <Check/>上批已导入 {previous.count} 条，跳过 {previous.skipped.length} 条
          {!!previous.skipped.length&&<button class="link" onClick={()=>exportSkipped(previous.skipped,previous.source)}>导出上批跳过明细</button>}
        </div>}
        <LegacyDatabase state={database}/>
      </>:<>
        <div class="number-migration-head">
          <Vault/><strong>{origin}</strong>
          <button class="link" onClick={()=>{clearError();setPlan(null)}}>返回选批</button>
        </div>
        <PreviewFilters {...{counts:countStatus(rows),filter,setFilter,rows,origin}}/>
        <div class="records" key={filter+offset}>
          <Table aria-label="旧库号码预览">
            <TableHeader><TableRow><TableHead>手机号与来源</TableHead><TableHead>设备与登记信息</TableHead><TableHead>核对与操作</TableHead></TableRow></TableHeader>
            <TableBody>{shown.slice(offset,offset+50).map(r=>
              <TableRow key={r.line} class={['异常','冲突'].includes(r.status)?'warning':''}>
                <TableCell><strong class="phone-text">{r.phone||'待补号码'}</strong>
                  <small>原库第 {r.line} 条{r.sourceId&&r.sourceId!==r.phone?' · '+r.sourceId:''}</small>
                  {r.sourceCreated&&<small>原登记 {sourceTime(r.sourceCreated)}</small>}
                  {r.sourceUpdated&&<small>原更新 {sourceTime(r.sourceUpdated)}</small>}
                </TableCell>
                <TableCell><strong>{[r.device,r.slot].filter(Boolean).join(' · ')||'未分配设备'}</strong>
                  <small>{[r.role,r.channel].filter(Boolean).join(' · ')}</small>{r.note&&<small>{r.note}</small>}
                </TableCell>
                <TableCell><div class="number-actions">
                  <span data-status={r.status}><Badge variant="secondary">{r.status}</Badge></span>
                  {r.rule?.type!=='unreadable'&&<button class="link" onClick={()=>{clearError();correct(r)}}>修正</button>}
                  {r.canTransfer&&<label><input type="checkbox" checked={!!r.transfer} onChange={e=>choose(r,{transfer:e.currentTarget.checked})}/>从 {r.previousDevice} 转移</label>}
                  {['更新','新增'].includes(r.status)&&<label><input type="checkbox" checked={!r.skip} onChange={e=>choose(r,{skip:!e.currentTarget.checked})}/>{r.status==='更新'?'更新资料':'导入'}</label>}
                </div>{r.reason&&<small>{r.reason}</small>}</TableCell>
              </TableRow>
            )}</TableBody>
          </Table>
          {!shown.length&&<p class="empty">本批没有此类记录</p>}
        </div>
        <NumberPager offset={offset} limit={50} total={shown.length} onChange={page}/>
        <div class="form-actions">
          <label><input type="checkbox" checked={backup} onChange={e=>setBackup(e.currentTarget.checked)}/>写入前备份工作区</label>
          {!!skipped.length&&<button class="link" onClick={()=>exportSkipped(skipped,origin)}>跳过 {skipped.length} 条 · 导出</button>}
          <button class="btn" onClick={()=>run(()=>request(rows))}>重新核对</button>
          <button class="btn primary" disabled={!count} onClick={submit}>确认导入 {count} 条</button>
        </div>
      </>}
    </div>
    {progress&&<p role="status">{progress} {progress.startsWith('正在本机读取')&&<button class="link" onClick={database.release}>停止读取</button>}</p>}
    {error&&!correction&&<p class="attention" role="alert">{error}</p>}
    {correction&&<RecordDialog record={{correct:true,row:correction}} {...{save,busy,error}} close={()=>{clearError();correct(null)}}/>}
  </Modal>
}
