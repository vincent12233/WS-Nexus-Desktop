import { useEffect, useRef, useState } from 'preact/hooks'
import { call } from './api.js'
import { legacyEntry, legacyTable, profileTables, transferPhone } from './legacy.js'
import { Notebook, CalendarCheck, History, FileUp, Undo, Search } from './icons.js'
import { Page, Tabs, Pager, Empty, CustomerPicker, Modal, exportCsv } from './modules.jsx'
import './business.css'

const statuses = {
  跟票:['跟进中','已结束'], 报名:['待确认','已确认','已取消'],
  开户:['待办理','办理中','已开户','已取消'], 入金:['待核实','已核实','已撤销']
}
const kinds = Object.keys(statuses)
const periods = ['已到期','已逾期','今日','七天内','未安排']
export const businessTabs = ['业务流水',...kinds,'业务自述','已移出']
export const workTabs = ['待跟进',...periods,'已完成','已忽略','回访记录','三方跟进','阶段看板']
const priorities = ['普通','高','低']
const phases = ['未分类','初次接触','持续跟进','意向明确','已转化','暂停跟进']
export const headers = {
  kind:'类型',name:'姓名',phone:'号码',title:'名称',day:'日期',status:'状态',owner:'负责人',source:'来源',note:'备注',
  code:'产品代码',direction:'方向',quantity:'数量',unit:'单位',returned:'回表日期',documents:'资料状态',
  missing:'待补材料',amount:'申报金额',currency:'币种',external:'流水号',voucher:'凭证索引',reason:'原因',
  confirmed:'核实金额',related:'关联开户单号',openingReference:'关联开户业务编号',reference:'业务编号'
}
const columns = {
  entries:headers,
  tasks:{title:'任务',due:'日期',owner:'负责人',priority:'优先级',source:'来源',name:'姓名',phone:'号码',status:'状态',result:'结果',entry:'原单'},
  visits:{stamp:'时间',name:'姓名',phone:'号码',account:'账号',details:'跟进结果',task:'任务'},
  proofs:{kind:'类型',stamp:'时间',name:'姓名',phone:'号码',account:'账号',body:'消息原文',note:'备注',status:'状态',entry:'原单'}
}
function day(offset=0) {
  const d = new Date()
  d.setDate(d.getDate()+offset)
  return [d.getFullYear(),String(d.getMonth()+1).padStart(2,'0'),String(d.getDate()).padStart(2,'0')].join('-')
}
function money(minor) {return minor == null ? '' : (minor/100).toFixed(2)}
function expand(row) {
  const details=JSON.parse(row.details||'{}')
  const reference=details.reference||row.openingKey||(row.id?'WSN-'+row.id:'')
  return {...row,...details,reference,amount:money(row.amount_minor),confirmed:money(row.confirmed_minor)}
}
function blank(kind,customer) {return {kind,customer,day:day(),status:statuses[kind][0]}}
const request = (action,args)=>call('business.'+action,args)

function useData(action,args,revision=0,enabled=true) {
  const [state,setState] = useState({})
  const [attempt,retry] = useState(0)
  const key = JSON.stringify([action,args,revision,attempt])
  useEffect(()=>{
    if (!enabled) return
    let live=true
    const timer=setTimeout(()=>call(action,args).then(data=>{
      if(live) setState({key,data})
    }).catch(e=>{if(live) setState({key,error:e.message})}),args.q?140:0)
    return ()=>{live=false;clearTimeout(timer)}
  },[key,enabled])
  if(state.key!==key)return {feedback:<Empty>正在读取…</Empty>}
  return {...state,feedback:state.error&&<div class="bz-error" role="alert">{state.error} <button type="button" class="link" onClick={()=>retry(attempt+1)}>重试</button></div>}
}

function Choice({label,value,items,onChange,required=false,placeholder=label}) {
  return <select aria-label={label} value={value||''} onChange={e=>onChange(e.currentTarget.value)}>
    {!required && <option value="">{placeholder}</option>}
    {items.map(option=>{
      const [id,title]=Array.isArray(option)?option:[option,option]
      return <option key={id} value={id}>{title}</option>
    })}
  </select>
}

function FormField({label,field,model,set,items,type='text',wide=false,required=false,placeholder=''}) {
  const value=model[field]??''
  const change=text=>set({...model,[field]:text})
  const control={value,required,placeholder,onInput:e=>change(e.currentTarget.value)}
  return <label class={wide?'wide':''}>{label}
    {items?<Choice value={value} label={label} placeholder={placeholder||'未指定'} required={required} items={items} onChange={change}/>:
      type==='textarea'?<textarea {...control} rows={3}/>:<input {...control} type={type}/>}
  </label>
}

function EntryFields({form,set,proof,review}) {
  const f=(field,params={})=><FormField model={form} set={set} field={field} label={headers[field]} {...params}/>
  const {kind,customer,id,status}=form
  const linked=useData('business.entries',{customer,kind:kind==='入金'?'开户':kind},0,!!customer&&!!kind)
  const original=linked.data?.rows[0]
  const existing=original&&!id&&['开户','报名'].includes(kind)
  return <>
    {proof&&<p class="wide bz-hint">{proof.account} · {proof.stamp} · 自述 #{proof.id}<br/>{proof.body}</p>}
    <div class="field wide">客户
      <CustomerPicker value={customer} disabled={!!id||!!proof} onChange={customer=>set({...form,customer,related:''})}/>
    </div>
    <label>类型
      {id||proof?<strong>{kind} {id?'#'+id:''}</strong>:
        <Choice label="类型" value={kind} items={kinds} required onChange={next=>set(blank(next,customer))}/>}
    </label>
    {f('day',{type:'date',required:true})}
    {id>0&&<small class="wide">业务编号 {form.reference}</small>}
    {existing&&<p class="wide bz-hint">该客户已有{kind}登记。 <button type="button" class="link" onClick={()=>set({...expand(original),proof:proof?.id})}>编辑原单 #{original.id}</button></p>}
    {proof&&!id&&!existing&&linked.data?.rows.some(row=>row.kind===kind)&&
      <div class="field wide">也可将自述关联到客户已有的原单
        <Choice label="选择已有原单" items={linked.data.rows.map(row=>[row.id,'#'+row.id+' · '+row.title+' · '+row.day])}
          onChange={id=>{if(id)set({...expand(linked.data.rows.find(row=>row.id===Number(id))),proof:proof.id})}}/>
      </div>}
    {f('title',{label:kind==='跟票'?'产品名称':'业务名称',required:kind==='报名'||kind==='开户',placeholder:kind==='入金'?'留空时使用币种命名':''})}
    {f('status',{items:statuses[kind],required:true})}
    {kind==='跟票'&&<>
      {f('code')}{f('direction',{items:['买入','卖出']})}{f('quantity')}{f('unit')}
    </>}
    {kind==='报名'&&status==='已确认'&&f('returned',{type:'date',required:true})}
    {kind==='开户'&&<>
      {f('documents',{items:['待补','已齐全','待审核','已通过']})}
      {f('missing',{required:form.documents==='待补'})}
    </>}
    {kind==='入金'&&<>
      {f('amount',{required:true,placeholder:'大于 0，最多两位小数'})}
      {f('currency',{required:true,placeholder:'三位字母，如 INR'})}
      {f('external')}{f('voucher')}
      {status==='已核实'&&f('confirmed',{required:true})}
      {f('related',{items:(linked.data?.rows||[]).map(row=>[row.id,'#'+row.id+' · '+row.title]),placeholder:'不关联开户单'})}
      <p class="wide bz-hint">只按币种汇总已核实金额。核实时请填写流水号或凭证索引，金额有差异时填写原因。</p>
    </>}
    {f('owner')}{f('source')}
    {f('reason',{wide:true,placeholder:'更正数量或单位、金额有差异、取消或撤销时必填'})}
    {f('note',{wide:true,type:'textarea',label:review?'审核备注':'备注'})}
  </>
}

function QuickDate({set,model,field}) {
  return <div class="wide bz-links">快捷日期
    {[[0,'今天'],[1,'明天'],[3,'三天后'],[7,'七天后']].map(([n,label])=>
      <button type="button" class="link" key={n} onClick={()=>set({...model,[field]:day(n)})}>{label}</button>)}
  </div>
}

function TaskFields({form,set,mode,transfer}) {
  const f=(field,label,props={})=><FormField model={form} set={set} field={field} label={label} {...props}/>
  const visit=mode==='visit'||(mode==='act'&&!!form.customer)
  const plan=mode==='plan',move=form.action==='回访改期'
  const templates=useData('automation.templates',{},0,visit)
  const accounts=useData('maintenance.accounts',{},0,visit)
  const choices=(accounts.data?.rows||[]).filter(a=>a.enabled&&a.role===(form.third?'third':'assistant'))
  if(mode==='postpone')return <>
    {f('due','新跟进日期',{type:'date',required:true,wide:true})}
    <QuickDate model={form} set={set} field="due"/>
  </>
  return <>
    {transfer&&<p class="wide bz-hint">请核对原表并选择对应客户，保存后登记为本次回访。<br/>{transfer}</p>}
    {mode==='act'?<p class="wide bz-hint">{form.name} {form.phone} · {form.title} {form.entry?' · 原单 #'+form.entry:''}
      <small>任务 #{form.id} · {form.due||'未安排'} · {form.owner||'未指定负责人'}</small>
      {form.lastVisit&&<small>上次回访　{form.lastVisit}</small>}</p>:!plan&&
      <div class="field wide">{visit?'回访客户':'客户（可选）'}
        <CustomerPicker value={form.customer} disabled={!!form.entry} onChange={customer=>set({...form,customer})}/>
      </div>}
    {form.entry&&mode==='task'&&<p class="wide bz-hint">该任务将关联原单 #{form.entry}</p>}
    {(mode==='task'||plan)&&<>
      {f('title','任务名称',{wide:true,required:true})}
      {f('due','跟进日期',{type:'date'})}
      {plan?f('owner','负责人'):f('source','来源',{placeholder:'手工'})}
      <QuickDate model={form} set={set} field="due"/>
    </>}
    {visit&&<>
      <div class="field wide"><label>
        <input type="checkbox" checked={!!form.third} onChange={e=>set({...form,third:e.currentTarget.checked,account:''})}/>
        使用三方账号跟进
      </label></div>
      {f('account','跟进账号',{items:choices.map(a=>[a.code,(a.role==='third'?'三方 ':'助理 ')+a.code+' '+(a.nickname||'')]),
        placeholder:form.third?'选择已启用的三方账号':'线下回访'})}
      <label>常用模板<Choice label="选择模板" items={(templates.data?.rows||[]).map(t=>[t.id,t.title])}
        onChange={id=>{
          const t=templates.data?.rows.find(t=>t.id===Number(id))
          if(t)set({...form,result:(form.result?form.result+'\n':'')+t.body})
        }}/></label>
      {accounts.error&&accounts.feedback}{templates.error&&templates.feedback}
    </>}
    {mode!=='task'&&!plan&&f('result','实际跟进结果',{required:visit,wide:true,type:'textarea'})}
    {visit&&mode==='act'&&<label class="wide">回访后
      <Choice label="回访后" required value={form.action}
        items={[['完成','完成任务，可安排下一次'],['回访改期','保留任务并改期']]}
        onChange={action=>set({...form,action,reschedule:form.reschedule||day(form.due===day(1)?3:1)})}/>
    </label>}
    {move&&<>
      {f('reschedule','新跟进日期',{type:'date',required:true,wide:true})}
      <QuickDate model={form} set={set} field="reschedule"/>
      <small class="wide">结果写入回访记录。原任务保持待跟进，负责人和优先级不变。</small>
    </>}
    {visit&&!move&&<>
      {f('next','下次任务（可选）',{required:!!form.nextDay})}
      {f('nextDay','下次跟进日期',{type:'date',required:!!form.next})}
      <QuickDate model={form} set={set} field="nextDay"/>
    </>}
    {!move&&(visit||mode==='task'||plan)&&<>
      {!plan&&f('owner',visit?'下次负责人':'负责人')}{f('priority',visit?'下次优先级':'优先级',{items:priorities,required:true})}
    </>}
  </>
}

function ProofFields({form,set}) {
  const [q,search]=useState('')
  const [offset,page]=useState(0)
  const {data,feedback}=useData('business.messages',{customer:form.customer,q,offset},0,!!form.customer)
  return <>
    <div class="field wide">客户<CustomerPicker value={form.customer} onChange={customer=>{page(0);set({...form,customer,message:0})}}/></div>
    <FormField model={form} set={set} label="业务类型" field="kind" items={kinds} required/>
    <FormField model={form} set={set} label="核实备注" field="note"/>
    {form.customer>0&&<div class="field wide">
      <input type="search" placeholder="搜索客户发来的原文" value={q} onInput={e=>{search(e.currentTarget.value);page(0);set({...form,message:0})}}/>
      <div class="bz-messages">{feedback}{data?.rows.length===0&&<Empty>暂无匹配的客户消息</Empty>}
        {data?.rows.map(m=><label key={m.id}>
          <input type="radio" name="proof" checked={form.message===m.id} onChange={()=>set({...form,message:m.id,expectedText:m.body})}/>
          <span><small>{m.account} · {m.stamp} · 消息 #{m.id}</small>{m.body}</span>
        </label>)}
      </div>
      <div class="bz-links">
        <button type="button" class="link" disabled={!offset} onClick={()=>page(offset-80)}>上一页</button>
        <button type="button" class="link" disabled={data?.rows.length!==80} onClick={()=>page(offset+80)}>下一页</button>
        {form.message>0&&'已选消息 #'+form.message}
      </div>
    </div>}
    <p class="wide bz-hint">客户自述单独保留。核实后才可在原单登记。</p>
  </>
}

// Accept quoted CSV (including multiline cells) as well as pasted tabular text.
const fileLimit=64*1024*1024
const yieldTable=()=>new Promise(resolve=>setTimeout(resolve,0))
async function readTable(raw,progress) {
  if(raw.length>fileLimit||new Blob([raw]).size>fileLimit)throw Error('单次导入最多 64 MB。')
  const content=raw.replace(/^\ufeff/,'')
  const first=content.split(/\r?\n/,1)[0]
  const separator=['\t',',','，',';'].find(c=>first.includes(c))||','
  let quoted=false,start=0,line=[],rows=[]
  for(let i=0;i<=content.length;i++) {
    if(i%524288===0){
      progress('解析表格 · '+Math.floor(i*100/Math.max(content.length,1))+'%')
      await yieldTable()
    }
    const c=content[i]??'\n'
    if(c==='"'&&(quoted||i===start)) {
      if(quoted&&content[i+1]==='"')i++
      else quoted=!quoted
    } else if(!quoted&&(c===separator||c==='\n'||c==='\r')) {
      if(line.length>=256)throw Error('业务表最多支持 256 列。')
      if(i-start>65536)throw Error('单元格过长，请检查分隔符或拆分内容。')
      let value=content.slice(start,i).trim()
      if(value.startsWith('"')&&value.endsWith('"')) value=value.slice(1,-1).replaceAll('""','"').trim()
      line.push(value.replace(/^'(?=[=+@'-])/,''))
      if(c!==separator){
        if(line.some(Boolean))rows.push(line)
        if(rows.length>100001)throw Error('单次导入最多 10 万条业务记录。')
        line=[]
        if(c==='\r'&&content[i+1]==='\n')i++
      }
      start=i+1
    }
  }
  if(quoted)throw Error('表格引号没有成对闭合。')
  return rows
}

export async function mapTable(rows,kind,progress,activity,migration) {
  const fields={
    ...Object.fromEntries(Object.entries(headers).map(([key,label])=>[label,key])),
    手机号:'phone',手机号码:'phone',电话:'phone',标准号码:'standardPhone',原始号码:'rawPhone',
    客户:'name',客户姓名:'name',产品:'title',标的:'title',股票:'title',
    股票代码:'code',报名活动:'title',开户平台:'title',入金金额:'amount',跟票日期:'day',报名日期:'day',入金日期:'day',开户日期:'day',
    产品名称:'title',活动:'title',平台:'title',代码:'code',助理:'owner',金额:'amount',渠道:'source',
    买入日期:'buyDay',卖出日期:'sellDay',业务日期:'day',业务类型:'kind',外部流水号:'external',货币:'currency',
    台账:'kind',登记日期:'day',业务内容:'title',业务备注:'note',标的代码:'code',申报数量:'quantity',
    数量更正原因:'reason',报名渠道:'source',审核备注:'note',取消原因:'reason',待补项目:'missing',
    办理结果说明:'note',已核实金额:'confirmed',核实说明:'note',差异原因:'reason',撤销原因:'reason',
    关联开户:'openingReference',凭证文件名:'proofName',报名时间:'day','产品/代码':'title',来源渠道:'source',群编号:'group'
  }
  const labels=(rows[0]||[]).map(h=>String(h).trim())
  const table=legacyTable(labels)
  if(table==='知客回访') {
    if(!migration)throw Error('请从客户中心的「快速录入 → 旧项目迁移」导入已完成跟进。')
    Object.assign(fields,{跟进时间:'day',方式:'method',结果与备注:'result',下次跟进日期:'nextDay'})
  }
  if(profileTables.includes(table))throw Error('这是客户汇总表，请从客户中心导入。汇总金额不能登记为入金。')
  if(table==='知客报名'&&!activity)throw Error('旧报名表没有活动名称，请填写本批实际的报名活动名称。')
  if(table==='WS 台账')Object.assign(fields,{备注:null,渠道:null,差异原因:'difference'})
  const cols=labels.map(h=>Object.hasOwn(fields,h)?fields[h]:null)
  if(!cols.some(k=>['phone','rawPhone','standardPhone','name'].includes(k)))throw Error('请在首行包括姓名或号码列。')
  function expandRow(row) {
    const record={}
    cols.forEach((field,i)=>{
      const value=String(row[i]??'').trim()
      if(field&&value)record[field]=value
    })
    const issue=transferPhone(record,table)||(table&&legacyEntry(record,table,activity))
    if(issue)return [{...record,transferIssue:issue}]
    record.kind ||= kind
    if(table==='WS 台账')return [record]
    if(record.kind!=='跟票')return [record]
    const split=s=>s?.split(/[、;；]/).map(t=>t.trim())||[]
    const titles=split(record.title),codes=split(record.code)
    const dates=[]
    if(record.buyDay)dates.push({day:record.buyDay,direction:'买入'})
    if(record.sellDay)dates.push({day:record.sellDay,direction:'卖出'})
    if(!dates.length)dates.push({})
    const n=Math.max(titles.length,codes.length,1)
    if(n>1&&titles.length!==codes.length&&record.code&&record.title)
      throw Error('多个产品的名称与代码数量应一致，或仅提供其中一列。')
    if(n*dates.length===1)return [dates[0].day?{...record,...dates[0]}:record]
    if(migration&&n*dates.length>5000)throw Error('迁移每批最多 5000 条，请拆分后导入。')
    if(n*dates.length>100000)throw Error('单次导入最多 10 万条业务记录。')
    return Array.from({length:n},(_,i)=>dates.map(d=>({...record,...d,title:titles[i]||'',code:codes[i]||''}))).flat()
  }
  const result=[]
  for(let i=1;i<rows.length;i++) {
    if(i%2000===0){progress('识别字段 · '+i+' / '+(rows.length-1));await yieldTable()}
    if(!rows[i].some(v=>String(v??'').trim()))continue
    for(const item of expandRow(rows[i])){
      if(table==='知客入金')item.zhike=true
      if(migration) {
        if(result.length>=5000)throw Error('迁移每批最多 5000 条，请拆分后导入。')
        if(!item.name&&!item.transferIssue)item.transferIssue='缺少客户姓名，无法核对归属。'
        if(table==='WS 台账'&&!kinds.includes(item.kind))throw Error('台账类型不明确，请核对原表。')
        Object.assign(item,{legacy:true,zhike:table.startsWith('知客'),sheet:migration.name,
          line:migration.items[i-1].line,raw:rows[i].join('\t'),skip:!!item.transferIssue})
      }
      if(result.length>=100000)throw Error('单次导入最多 10 万条业务记录。')
      result.push(item)
    }
  }
  return {rows:result,table}
}

function encodePart(part) {
  return new Promise((resolve,reject)=>{
    const reader=new FileReader()
    reader.onload=()=>resolve(reader.result.split(',')[1])
    reader.onerror=()=>reject(Error('文件读取失败，请重试。'))
    reader.readAsDataURL(part)
  })
}

function Batch({item,submit,close,error,busy}) {
  const editing=!!item.rows
  const [kind,choose]=useState(item.kind||'跟票')
  const [activity,setActivity]=useState('')
  const [text,paste]=useState(item.text||'')
  const [sheets,setSheets]=useState([])
  const [index,setIndex]=useState(0)
  const [fields,edit]=useState({})
  const [preview,show]=useState(null)
  const [message,warn]=useState('')
  const [loading,wait]=useState(false)
  const [status,report]=useState('')
  const [offset,page]=useState(0)
  const staged=useRef('')
  const live=useRef(true)
  const discard=()=>{
    const token=staged.current
    staged.current=''
    if(token)call('customers.discard',{token}).catch(()=>{})
  }
  useEffect(()=>()=>{live.current=false;discard()},[])
  function progress(value) {
    if(!live.current)throw Error('已取消')
    report(value)
  }
  async function stage(offset,part) {
    if(!live.current)throw Error('已取消')
    const {token}=await call('customers.stage',{token:staged.current,offset,...part})
    staged.current=token
    if(!live.current){discard();throw Error('已取消')}
  }
  const guard=async fn=>{
    discard();wait(true);warn('');report('')
    try{await fn()}catch(e){discard();if(live.current)warn(e.message)}
    finally{if(live.current)wait(false)}
  }
  async function load(file) {
    if(!file)return
    await guard(async()=>{
      if(file.size>fileLimit)throw Error('请选择 64 MB 以内的文件。')
      progress('读取 '+file.name)
      let sheets
      if(/\.xls[xm]?$/i.test(file.name)) {
        const size=768*1024
        for(let offset=0;offset<file.size;offset+=size) {
          progress('读取工作簿 · '+Math.floor(offset*100/file.size)+'%')
          await stage(offset,{data:await encodePart(file.slice(offset,offset+size)),size:file.size})
        }
        progress('解析工作簿')
        sheets=(await call('customers.excel',{name:file.name,token:staged.current})).sheets
        staged.current=''
      }else sheets=[{name:file.name,rows:await readTable(await file.text(),progress)}]
      if(!sheets?.length)throw Error('没有读取到工作表。')
      setSheets(sheets)
      setActivity('')
      setIndex(0)
      paste('')
    })
  }
  function prepare() {
    return guard(async()=>{
      let rows,table
      if(editing) {
        const patch=Object.fromEntries(Object.entries(fields).filter(([,v])=>v.trim()))
        if(!Object.keys(patch).length)throw Error('请填写需要统一修改的内容。')
        rows=item.rows.map(row=>({...expand(row),...patch}))
      } else ({rows,table}=await mapTable(sheets[index]?.rows||await readTable(text,progress),kind,progress,activity.trim()))
      let payload={rows,editing}
      if(!editing&&rows.length>1000) {
        for(let start=0;start<rows.length;start+=1000) {
          progress('分批读取 · '+start+' / '+rows.length)
          await stage(start,{rows:rows.slice(start,start+1000)})
        }
        payload={token:staged.current}
      }
      progress('正在匹配客户并检查 '+rows.length+' 条业务记录')
      const result=await request('preview',payload)
      page(0)
      show({...result,table,input:rows,payload:{...payload,signature:result.signature}})
    })
  }
  const valid=preview?.count>0&&(!editing||!preview.issues.length)
  return <Modal title={editing?'批量编辑 · '+kind+' '+item.rows.length+' 条':'导入业务登记'} wide close={close}>
    <div class="bz-body">
      {!preview&&editing&&<>
        <p>只替换已填写的字段。核实和撤销请在原单逐笔操作。</p>
        <div class="form-grid">
          {['day','note',...kind==='入金'?['amount','currency']:['title','code','direction']].map(field=>
            <FormField key={field} model={fields} set={edit} field={field} label={headers[field]}
              type={field==='day'?'date':'text'} items={field==='direction'?['买入','卖出']:null}/>)}
        </div>
      </>}
      {!preview&&!editing&&<>
        <div class="toolbar">
          <label>默认类型 <Choice label="业务类型" value={kind} onChange={choose} items={kinds} required/></label>
          <input type="file" accept=".csv,.txt,.tsv,.xlsx,.xls,.xlsm" disabled={loading} onChange={e=>{
            const file=e.currentTarget.files[0];e.currentTarget.value='';load(file)
          }}/>
          <button class="link" onClick={()=>exportCsv('业务导入模板',Object.values(headers),[])}>下载模板</button>
        </div>
        <p class="bz-hint">单表最多 64 MB、10 万条。按号码或唯一姓名匹配现有客户，已有业务编号保留原单。多产品用顿号分隔，日期如 {day()}。入金请逐笔核实。关联入金时先导入开户表，再按关联开户业务编号匹配，数字单号仅供本机核对。</p>
        {sheets.length>0&&<div class="toolbar">工作表
          <Choice label="工作表" value={String(index)} required onChange={v=>setIndex(Number(v))}
            items={sheets.map((s,i)=>[i,s.name+' · '+s.rows.length+' 行'])}/>
          <button class="link" onClick={()=>setSheets([])}>改用粘贴</button>
        </div>}
        {!sheets.length&&<textarea rows={7} value={text} placeholder={'粘贴表格或 CSV\n'+Object.values(headers).join('\t')} onInput={e=>paste(e.currentTarget.value)}/>}
        {(sheets[index]?.rows[0]||text.slice(0,500)).includes('报名时间')&&<label>报名活动名称
          <input value={activity} onInput={e=>setActivity(e.currentTarget.value)} placeholder="请核对本批已报名记录属于同一活动"/>
        </label>}
      </>}
      {preview&&<>
        {preview.table&&<p class="bz-hint">{preview.table} · 只关联已导入的客户。{
          preview.table==='知客报名'?'已报名记录按待确认导入，客户自述不登记。':
          preview.table==='知客跟票'?'只导入已确认记录。买卖日期分别登记，默认跟进中。':
          '入金需逐笔核实。原核实金额和凭证文件名仅记入备注，附件需另行补充。'}</p>}
        <p>可{editing?'更新':'导入'} {preview.count} 条 · 异常 {preview.issues.length} 条 {preview.count>100?' · 仅展示前 100 条有效记录':''}</p>
        {preview.issues.length>0&&<>
          <div class="bz-issues">{preview.issues.slice(offset,offset+50).map(issue=><p key={issue.line}>展开后第 {issue.line} 条 · {issue.reason}</p>)}</div>
          <Pager total={preview.issues.length} offset={offset} onChange={page}/>
          <button class="link" onClick={()=>exportCsv('异常业务登记',['展开序号','异常',...Object.values(headers)],
            preview.issues.map(issue=>[issue.line,issue.reason,...Object.keys(headers).map(k=>preview.input[issue.line-1][k])]))}>导出异常明细</button>
        </>}
        <div class="module-table"><table>
          <thead><tr><th>客户</th><th>业务</th><th>日期</th><th>状态</th><th>产品 / 金额</th><th>备注</th></tr></thead>
          <tbody>{preview.rows.map((raw,i)=>{
            const row=expand(raw)
            return <tr key={i}><td>#{row.customer}</td><td>{row.kind} · {row.title}</td><td>{row.day}</td><td>{row.status}</td>
              <td>{row.code} {row.direction} {row.currency} {row.amount}{row.related&&<small>本机开户单 #{row.related}</small>}</td><td>{row.note}</td></tr>
          })}</tbody>
        </table></div>
      </>}
      {(loading||busy&&preview)&&<p role="status">{busy&&preview?'正在复验并写入 '+preview.count+' 条记录…':status}</p>}
      {(message||error)&&<p class="bz-error" role="alert">{message||error}</p>}
      <div class="form-actions">
        <button class="btn" disabled={busy} onClick={()=>{discard();if(preview)show(null);else close()}}>{preview?'返回编辑':'取消'}</button>
        {!preview?<button class="btn primary" disabled={loading} onClick={prepare}>{loading?'正在读取…':'预览'}</button>:
          <button class="btn primary" disabled={!valid||busy} onClick={()=>submit('apply',preview.payload)}>{editing?'确认更新':'只导入有效记录'}</button>}
      </div>
    </div>
  </Modal>
}

function Registration({selection,submit,close,error,busy,warn,original}) {
  const [form,set]=useState({day:day(),title:'',source:'',owner:'',note:''})
  const [review,show]=useState(null)
  const [loading,wait]=useState(false)
  const [offset,page]=useState(0)
  const [revision,reload]=useState(0)
  const roster={kind:'报名',selection}
  const {data,feedback}=useData('business.registrationPreview',{...roster,inspect:true},revision)
  const list=review||data
  const token=review?.token
  useEffect(()=>()=>{
    if(token)request('registrationDiscard',{token}).catch(()=>{})
  },[token])
  const back=()=>{
    warn('');show(null);page(0);reload(n=>n+1)
  }
  async function preview(e) {
    e.preventDefault()
    if(busy||loading||review||!data?.count)return
    wait(true);warn('')
    try {
      const result=await request('registrationPreview',{...roster,...form})
      show(result);page(0)
    }catch(e){warn(e.message)}
    finally{wait(false)}
  }
  const field=(field,options={})=><FormField model={form} set={set} field={field} label={headers[field]} {...options}/>
  const dismiss=()=>{if(!loading)close()}
  return <Modal wide title={review?'确认批量报名':'预览报名名单'} close={dismiss}>
    <form class="bz-body bz-registration" onSubmit={preview}>
      {!review&&feedback}
      {list&&<>
        <p class="bz-hint">已选 {list.rows.length} 人 · <strong>将新增 {list.count} 人</strong> · 未变 {list.unchanged} 人（已有报名 {list.existing} 人）
          <small>{list.count?'每人单独建立一张待确认原单，回表后逐笔审核。':'本次无需新增。'}已有原单和排除名单保持不变。</small>
        </p>
        <div class="module-table" key={offset}>
          <table><thead><tr><th>客户</th><th>号码</th><th>变更</th><th>现有报名</th></tr></thead>
            <tbody>{list.rows.slice(offset,offset+50).map(r=><tr key={r.id}>
              <td>{r.name}<small>客户 #{r.id}</small></td><td>{r.phone||'未填'}</td>
              <td>{r.create?<span class="status">新增待确认</span>:<>未变{r.excluded&&<small>排除名单</small>}</>}</td>
              <td>{r.entryId?<><button type="button" class="link" disabled={loading||busy} onClick={()=>original(r.entryId)}>原单 #{r.entryId}</button> {r.title}
                <small>{r.day} · {r.status}{r.removed?' · 已移出':''}</small></>:'—'}</td>
            </tr>)}</tbody>
          </table>
        </div>
        <Pager total={list.rows.length} offset={offset} onChange={page}/>
      </>}
      {!review&&list?.count>0&&<fieldset class="form-grid" disabled={loading}>
          {field('title',{label:'业务名称',required:true,placeholder:'填写活动或项目名称'})}
          {field('day',{type:'date',required:true})}
          {field('owner')}{field('source',{label:'报名渠道'})}
          {field('note',{type:'textarea',wide:true})}
      </fieldset>}
      {review&&list.count>0&&<p class="bz-hint"><strong>{review.title}</strong> · {review.day}
        <small>负责人 {review.owner||'未指定'} · 报名渠道 {review.source||'未填写'}</small>
        {review.note&&<small>{review.note}</small>}
      </p>}
      {error&&<p class="bz-error" role="alert">{error}</p>}
      <div class="form-actions">
        <button type="button" class="btn" disabled={busy||loading} onClick={dismiss}>取消</button>
        {review&&<button type="button" class="btn" disabled={busy} onClick={back}>返回修改</button>}
        {review&&token&&<button type="button" class="btn primary" disabled={busy||!!error}
          onClick={()=>submit('registrationApply',{...roster,...form,confirm:true,token})}>
          {busy?'保存中…':'确认新增 '+review.count+' 张待确认原单'}</button>}
        {!review&&list?.count>0&&<button type="submit" class="btn primary" disabled={loading}>
          {loading?'核对中…':'预览变更'}</button>}
      </div>
    </form>
  </Modal>
}

function TaskPlan({item,submit,close,error,busy,warn,open}) {
  const proposal=item.proposal
  const [key]=useState(()=>proposal?proposal.key:'manual:'+Array.from(crypto.getRandomValues(new Uint8Array(16)),
    n=>n.toString(16).padStart(2,'0')).join(''))
  const [selection,select]=useState(item.selection)
  const [form,set]=useState({title:proposal?.title||'',due:proposal?.due??day(),owner:proposal?.owner||'',
    priority:proposal?.priority||'普通'})
  const [review,show]=useState(null)
  const [revision,reload]=useState(0)
  const [loading,wait]=useState(false)
  const [offset,page]=useState(0)
  const limit=proposal?50:500
  const {data,feedback}=useData('business.planPreview',{key,selection,inspect:true},revision,selection.length>0)
  const list=review||data
  const token=review?.token
  const blocked=busy||loading
  useEffect(()=>()=>{
    if(token)request('planDiscard',{token}).catch(()=>{})
  },[token])
  async function run(action) {
    if(blocked)return
    wait(true);warn('')
    try {await action()}
    catch(e){warn(e.message)}
    finally{wait(false)}
  }
  function add(id) {
    if(!id)return
    run(async()=>{
      if(selection.some(c=>c.id===id))throw Error('该客户已在本次名单中。')
      const customer=(await request('people',{id})).rows[0]
      if(!customer)throw Error('客户已不在档，请重新选择。')
      page(Math.floor(selection.length/50)*50)
      select([...selection,{id,version:customer.version}])
    })
  }
  function preview(e) {
    e.preventDefault()
    if(review||!data?.count)return
    run(async()=>{
      show(await request('planPreview',{key,selection,...form}))
      page(0)
    })
  }
  function back(){show(null);page(0);warn('');reload(n=>n+1)}
  const dismiss=()=>{if(!blocked)close()}
  return <Modal wide title={proposal?'审核助手跟进建议':'批量安排跟进'} close={dismiss}>
    <form class="bz-body bz-registration" onSubmit={preview}>
      <p class="bz-hint">{proposal?'助手建议仅供参考。请核对客户、日期和负责人，再确认创建本地任务。':
        '每位客户单独安排任务。同名客户按编号区分，已有同日同标题且未关联原单的待办将保留。'}
        <small>已选 {selection.length} 人{review?' · 新增 '+list.count+' 项 · 未变 '+list.unchanged+' 人':' · 最多 '+limit+' 人'}</small>
      </p>
      {!proposal&&!review&&selection.length<limit&&<div class="bz-add">
        <CustomerPicker disabled={blocked} placeholder="搜索姓名或号码加入名单" onChange={add}/>
      </div>}
      {!review&&selection.length>0&&feedback}
      {list&&<>
        <div class="module-table" key={offset}>
          <table><thead><tr><th>客户</th><th>待跟进</th><th>{review?'预览结果':'安排范围'}</th>{!review&&<th>操作</th>}</tr></thead>
            <tbody>{list.rows.slice(offset,offset+50).map(r=><tr key={r.id}>
              <td>{r.name} · #{r.id}<small>{r.phone||'无号码'}</small></td><td>{r.pending} 项</td>
              <td>{r.taskId?<><strong>已有任务 #{r.taskId}</strong> · {r.title}<small>{r.status} · {r.due||'未安排'} · {r.owner||'未指定负责人'}</small></>:
                r.excluded?'排除名单 · 跳过':review?<span class="status">新增待跟进</span>:'待核对'}</td>
              {!review&&<td><button class="link" type="button" disabled={blocked||proposal&&selection.length===1}
                onClick={()=>{select(selection.filter(c=>c.id!==r.id));warn('');if(selection.length===offset+1)page(Math.max(0,offset-50))}}>移出</button></td>}
            </tr>)}</tbody></table>
        </div>
        <Pager total={list.rows.length} offset={offset} onChange={page}/>
      </>}
      {!review&&(!list||list.count>0)&&<fieldset class="form-grid" disabled={loading}>
        <TaskFields mode="plan" {...{form,set}}/>
      </fieldset>}
      {review&&list.count>0&&<p class="bz-hint"><strong>{list.title}</strong>
        <small>{list.due||'未安排日期'} · {list.owner||'未指定负责人'} · {list.priority}优先级</small>
      </p>}
      {error&&<p class="bz-error" role="alert">{error}</p>}
      <div class="form-actions">
        <button type="button" class="btn" disabled={blocked} onClick={dismiss}>取消</button>
        {review&&<button type="button" class="btn" disabled={blocked} onClick={back}>返回修改</button>}
        {list?.count===0&&list.taskIds.length>0&&<button type="button" class="btn primary" onClick={()=>open(list.taskIds)}>查看已有任务</button>}
        {!review&&list?.count!==0&&<button type="submit" class="btn primary" disabled={blocked||!data?.count}>预览任务</button>}
        {token&&<button type="button" class="btn primary" disabled={blocked||!!error}
          onClick={()=>submit('planApply',{key,selection,...form,token,confirm:true})}>
          {busy?'保存中…':'确认新增 '+list.count+' 项任务'}</button>}
      </div>
    </form>
  </Modal>
}

function Timeline({item,openChat,close}) {
  const {data,feedback}=useData('business.history',item.form)
  return <Modal title={item.title} close={close}>
    <div class="bz-body">
      {feedback}{data?.proofs?.map(p=><p class="bz-hint" key={p.id}>{p.account} · {p.stamp} · {p.body}
        <button class="link" onClick={()=>{close();openChat(p.thread)}}>查看会话</button>
      </p>)}
      {!data?.rows.length&&!feedback&&<Empty>暂无变更</Empty>}
      {data?.rows.map(r=><article class="bz-history" key={r.id}><small>{r.stamp}</small>
        <strong>{r.verb}</strong><p>{r.detail}</p></article>)}
    </div>
  </Modal>
}

function Editor({item,close,submit,error,busy,openChat}) {
  const {mode,title,proof}=item
  const [form,set]=useState(item.form)
  if(mode==='history')return <Timeline item={item} close={close} openChat={openChat}/>
  if(mode==='batch')return <Batch {...{item,submit,close,error,busy}}/>
  const visit=mode==='act'&&form.customer&&!item.confirm
  const move=visit&&form.action==='回访改期'
  const caption=visit?(move?'登记回访并改期':'完成任务并登记回访'):title
  const button=visit?(move?'登记并改期':'完成任务'):item.button||'确认保存'
  return <Modal title={caption} wide={mode==='save'} close={close}>
    <form class="bz-body" onSubmit={e=>{
      e.preventDefault()
      submit(mode,move?{...form,next:'',nextDay:''}:form)
    }}>
      <div class="form-grid">
        {item.affected&&<div class="wide bz-issues bz-affected">{item.affected.map(row=>
          <p key={row.id}>#{row.id} · {row.name||'独立任务'} {row.phone} · {row.title} · {row.due||'未安排'}</p>)}</div>}
        {mode==='save'&&<EntryFields {...{form,set,proof}} review={item.review}/>}
        {mode==='proof'&&<ProofFields {...{form,set}}/>}
        {['act','visit','task','postpone'].includes(mode)&&!item.confirm&&<TaskFields {...{form,set,mode}} transfer={item.transfer}/>}
        {item.confirm&&<p class="wide">{item.confirm}</p>}
      </div>
      {error&&<p class="bz-error" role="alert">{error}</p>}
      <div class="form-actions">
        <button type="button" class="btn" disabled={busy} onClick={close}>取消</button>
        <button type="submit" class="btn primary" disabled={busy}>{busy?'保存中…':button}</button>
      </div>
    </form>
  </Modal>
}

function Lane({phase,options,q,revision,move,go,task,active,dragged}) {
  const [offset,page]=useState(0)
  useEffect(()=>page(0),[q])
  const {data,feedback}=useData('business.people',{phase,q,offset},revision,active)
  return <section class="bz-lane" onDragOver={e=>e.preventDefault()} onDrop={e=>{
      e.preventDefault()
      if(dragged.current)move(dragged.current,phase)
      dragged.current=null
    }}>
    <h3>{phase} <small>{data?.total}</small></h3>
    {feedback}
    {data?.rows.map(c=><article draggable key={c.id} onDragStart={e=>{
      e.dataTransfer.setData('text/plain',String(c.id))
      dragged.current=c
    }} onDragEnd={()=>{dragged.current=null}}>
      <button class="link" onClick={()=>go('customers',{customerId:c.id})}>{c.name}</button>
      <small>{c.phone} {c.owner}</small>
      {c.due&&<span class={c.due<day()?'attention':''}>下次跟进 {c.due}</span>}
      <div class="bz-links"><Choice label="调整阶段" required items={options} value={phase} onChange={target=>move(c,target)}/>
        <button class="link" onClick={()=>task(c.id)}>建任务</button>
      </div>
    </article>)}
    <Pager total={data?.total||0} offset={offset} limit={80} onChange={page}/>
  </section>
}

function Board({active,revision,go,task,move}) {
  const [q,search]=useState('')
  const dragged=useRef(null)
  const {data,feedback}=useData('business.people',{},revision,active)
  const options=[...new Set([...phases,...(data?.phases.map(p=>p.phase)||[])])]
  return <>
    <div class="toolbar">
      <div class="find"><Search/><input type="search" value={q} placeholder="搜索客户、号码或负责人" onInput={e=>search(e.currentTarget.value)}/></div>
      <span>拖动卡片调整阶段 · 已记录 {data?.moves||0} 次流转</span>
    </div>
    {feedback}
    {data&&<div class="bz-board">{options.map(phase=><Lane key={phase} {...{phase,options,q,revision,go,task,active,dragged,move}}/>)}</div>}
  </>
}

function Desk({work=false,active=true,target,revision,notify,refresh,go,openChat,startChat,returnToSource}) {
  const choices=work?workTabs:businessTabs
  const [tab,choose]=useState(choices[0])
  const [filters,filter]=useState({})
  const [offset,page]=useState(0)
  const [advanced,toggle]=useState(false)
  const [selection,select]=useState([])
  const [editor,edit]=useState(null)
  const [busy,wait]=useState(false)
  const [error,warn]=useState('')
  const [serial,bump]=useState(0)
  const [exporting,report]=useState(false)
  const board=tab==='阶段看板',removed=tab==='已移出'
  const action=board?'people':['回访记录','三方跟进'].includes(tab)?'visits':tab==='业务自述'?'proofs':work?'tasks':'entries'
  const ledger=action==='entries',tasks=action==='tasks',proofs=action==='proofs'
  const args={...filters}
  if(tab==='三方跟进')args.role='third'
  if(ledger) {
    if(kinds.includes(tab))args.kind=tab
    args.removed=removed?1:0
    if(args.id&&!removed)args.includeRemoved=true
  }
  if(tasks&&tab!=='全部任务') {
    args.status=periods.includes(tab)?'待跟进':tab
    if(periods.includes(tab))args.period=tab
  }
  const {data,feedback}=useData('business.'+action,{...args,offset},[revision,serial],active&&!board)
  const rows=data?.rows||[]
  const selected=rows.filter(row=>selection.includes(row.id))
  const eligible=rows.filter(row=>tasks?row.status==='待跟进':!!row.id)
  const selectable=(tasks&&(args.status==='待跟进'||!args.status))||['跟票','入金'].includes(tab)
  const change=(newFilters,next=tab)=>{
    filter(newFilters);choose(next);page(0);select([])
  }
  const switchTab=next=>change(filters.customer?{customer:filters.customer}:{},next)
  const patch=values=>change({...filters,...values})
  const show=item=>{warn('');edit(item)}
  const dialog=(mode,title,form,extra={})=>show({mode,title,form,...extra})
  const close=()=>{if(!busy)show(null)}
  const opened=useRef(null)
  useEffect(()=>{
    if(!active||work||!target?.reportEntry||opened.current===target||!data||
        filters.id!==target.entryId||filters.customer!==target.customerId||tab!==target.tab)return
    opened.current=target
    const row=data.rows[0]
    if(!row||row.removed||row.status==='已取消'){
      notify('该原单已变化，请返回群组入金明细重新核对。')
      return
    }
    const review=tab==='报名'&&row.status==='待确认'
    const form=expand(row)
    if(review)form.status='已确认'
    dialog('save',review?'核对报名回表':tab+'原单',form,{review,fromReport:true})
  },[target,data,active,tab,filters])

  useEffect(()=>{
    if(!target)return
    let next=choices.includes(target.tab)||work&&target.tab==='全部任务'?target.tab:choices[0]
    const initial={}
    if(target.customerId)initial.customer=target.customerId
    if(target.from||target.day)initial.from=target.from||target.day
    if(target.to||target.day)initial.to=target.to||target.day
    for(const key of ['currency','status','owner','source','q','priority','direction','kind']){
      if(target[key])initial[key]=target[key]
    }
    if(target.messageId)delete initial.kind
    if(target.tab==='待核实'){next='业务自述';initial.status='待核实'}
    if(target.entryId) {
      if(work){initial.entry=target.entryId;if(!target.tab)next='全部任务'}
      else initial.id=target.entryId
    }
    if(target.taskId&&work){initial.id=target.taskId;next='全部任务'}
    change(initial,next)
    toggle(!!(initial.currency||initial.owner||initial.source||initial.priority||initial.direction))
    if(work&&(target.proposal||Array.isArray(target.selection))) {
      show({mode:'plan',proposal:target.proposal,selection:target.proposal?.selection||target.selection||[]})
    }else if(!work&&target.tab==='报名'&&Array.isArray(target.registration)) {
      show({mode:'registration',selection:target.registration})
    }else if(work&&target.importText) {
      const [header='',...body]=target.importText.split(/\r?\n/)
      const index=header.split('\t').findIndex(k=>/跟进内容|跟进结果|回访内容|备注/.test(k))
      const result=body.join('\n').split('\t')[index]||''
      dialog('visit','从表格登记回访',{customer:initial.customer,result,priority:'普通'},{transfer:target.importText})
    }else if(target.importText)show({mode:'batch',kind:kinds.includes(next)?next:'跟票',text:target.importText})
    else if(!work&&target.messageId&&initial.customer)dialog('proof','登记客户自述',
      {customer:initial.customer,message:target.messageId,expectedText:target.expectedText,kind:target.kind||'跟票'})
  },[target])

  async function submit(mode,form) {
    if(busy)return
    if(form.third&&!form.account){warn('请先在账号管理启用并选择三方账号。');return}
    wait(true);warn('')
    try {
      const result=await request(mode,form)
      edit(null)
      select([])
      bump(n=>n+1)
      if(mode==='planApply'){
        change({taskIds:result.taskIds},'全部任务')
        notify('已创建 '+result.count+' 项任务，未变 '+result.unchanged+' 人')
      }else if(mode==='postpone')notify('已调整 '+result.count+' 项任务的跟进日期')
      else if(mode==='act'&&form.action==='回访改期')notify('已登记回访，任务改至 '+form.reschedule)
      else if(mode==='registrationApply'){
        change({batch:result.batch},'报名')
        notify('批次 #'+result.batch+' 已新增 '+result.count+' 张待确认原单，未变 '+result.unchanged+' 人')
      }else if(mode==='apply')notify('批次 #'+result.batch+' 已保存 '+result.count+' 条')
      else if(mode==='save')notify('已保存'+form.kind+'原单 #'+result.id)
      else if(mode==='task')notify('已创建任务 #'+result.id)
      else if(mode==='undo'){
        if(filters.batch===form.batch)change({})
        notify('已撤销 '+result.count+' 条变更')
      }
      else notify('已保存')
      await refresh()
      if(editor?.fromReport)returnToSource()
    }catch(e){warn(e.message)}
    finally{wait(false)}
  }
  async function exportRows() {
    report(true)
    try {
      const all=[]
      const header=columns[action],fields=Object.keys(header)
      let revision
      do {
        const next=await request(action,{...args,offset:all.length,limit:500,export:true,revision})
        revision=next.revision
        for(const raw of next.rows){
          const row=ledger?expand(raw):raw
          all.push(fields.map(key=>row[key]))
        }
        if(next.rows.length<500)break
      }while(true)
      exportCsv(tab+'-'+day(),Object.values(header),all)
    }catch(e){notify(e.message)}
    finally{report(false)}
  }
  function createEntry(proof) {
    const kind=proof?.kind||(kinds.includes(tab)?tab:'跟票')
    dialog('save',proof?'核实客户自述':'新增业务登记',
      {...blank(kind,proof?.customer||filters.customer),proof:proof?.id,source:proof?'客户自述':''},{proof})
  }
  function task(customer=filters.customer,entry=work?filters.entry:0) {
    dialog('task','新建跟进任务',{customer,entry,priority:'普通',due:day()})
  }
  function postpone(items) {
    dialog('postpone','调整跟进日期 · '+items.length+' 条',{rows:items.map(({id,version})=>({id,version})),due:day(1)},{affected:items})
  }
  function history(row) {
    dialog('history',(tasks?'任务':'原单')+' #'+row.id+' · 最近 200 条历程',{[tasks?'task':'entry']:row.id})
  }
  function person(row) {
    return row.customer?<button class="link bz-person" onClick={()=>go('customers',{customerId:row.customer,...tasks?{taskId:row.id}:{}})}>
      {row.name}<small>{row.phone}</small>
    </button>:<span>独立任务</span>
  }
  function taskControls(row) {
    const {id,customer,version,entry}=row
    const pending=row.status==='待跟进'
    const action=pending?'忽略':'重开'
    return <div class="bz-links">
      {pending&&<>
        {customer>0&&<button class="link" onClick={()=>dialog('act','登记回访并改期',
          {...row,action:'回访改期',result:'',reschedule:day(row.due===day(1)?3:1)},{button:'登记并改期'})}>回访</button>}
        <button class="link" onClick={()=>dialog('act',customer?'完成任务并登记回访':'完成任务',{...row,action:'完成',result:''},{button:'完成任务'})}>完成</button>
        <button class="link" onClick={()=>postpone([row])}>改期</button>
      </>}
      <button class="link" onClick={()=>dialog('act',action+'任务',{id,version,action},{confirm:action+'「'+row.title+'」？',button:action})}>{action}</button>
      {customer>0&&<button class="link" onClick={()=>startChat(customer).catch(e=>notify(e.message))}>会话</button>}
      {entry>0&&<button class="link" onClick={()=>go('business',{entryId:entry})}>原单 #{entry}</button>}
      <button class="icon" title="任务历程" aria-label="任务历程" onClick={()=>history(row)}><History/></button>
    </div>
  }
  function entryControls(row) {
    const {id,version,customer,kind,status}=row
    const removed=!!row.removed
    const review=kind==='入金'&&status==='待核实'||kind==='报名'&&status==='待确认'
    return <div class="bz-links">
      {!removed&&<>
        <button class="link" onClick={()=>dialog('save','编辑'+kind+'原单',expand(row))}>编辑</button>
        {review&&<button class="link" onClick={()=>dialog('save','审核'+kind+'原单',{...expand(row),status:statuses[kind][1]},{review:true})}>审核</button>}
        <button class="link" onClick={()=>task(customer,id)}>建任务</button>
        <button class="link" onClick={()=>go('tasks',{customerId:customer,entryId:id})}>本单待办</button>
      </>}
      {(removed||status===statuses[kind].at(-1))&&<button class="link" onClick={()=>dialog('remove',removed?'恢复登记':'移出名单',
        {id,version,restore:removed},{confirm:(removed?'恢复':'移出')+kind+'原单 #'+id+'「'+row.title+'」？'})}>{removed?'恢复':'移出'}</button>}
      <button class="icon" title="原单历程" aria-label="原单历程" onClick={()=>history(row)}><History/></button>
    </div>
  }
  function cells(row) {
    if(ledger) {
      const d=expand(row)
      return <>
        <td>#{d.id}<small>{d.day}</small></td>
        <td>{person(row)}</td>
        <td>{d.kind} · {d.title}<small>{d.code} {d.direction} {d.quantity}{d.unit} {d.documents} {d.returned}</small></td>
        <td><span class="status">{d.status}</span></td>
        <td>{d.currency} {d.amount}{d.confirmed&&<small>实绩 {d.confirmed}</small>}</td>
        <td>{d.owner}<small>{d.source}</small></td>
        <td>{entryControls(row)}</td>
      </>
    }
    if(tasks)return <>
      <td class={row.status==='待跟进'&&row.due&&row.due<day()?'attention':''}>{row.due||'未安排'}<small>#{row.id}</small></td>
      <td>{person(row)}</td><td>{row.title}<small>{row.result||row.lastVisit}</small>
        <small>{row.source.startsWith('批量安排 · manual:')?'批量安排':row.source.startsWith('助手建议 · assistant:')?
          <button class="link" onClick={()=>go('assistant',{mode:'自动化管理',planId:Number(row.source.split(':')[1])})}>
            助手建议 #{row.source.split(':')[1]}</button>:row.source}</small>
      </td>
      <td><span class={'status '+(row.priority==='高'?'attention':'')}>{row.priority}</span> {row.owner}</td>
      <td>{row.status}</td><td>{taskControls(row)}</td>
    </>
    if(proofs)return <>
      <td>{row.stamp}<small>{row.account} · 消息 #{row.message}</small></td><td>{person(row)}</td>
      <td>{row.kind} · {row.body}<small>{row.note}</small></td><td>{row.status}</td>
      <td><div class="bz-links">
        <button class="link" onClick={()=>openChat(row.thread)}>会话</button>
        {row.status==='待核实'&&<>
          <button class="link" onClick={()=>createEntry(row)}>核实登记</button>
          <button class="link" onClick={()=>dialog('dismiss','忽略自述',{id:row.id},{confirm:'忽略该条自述？原始消息将保留。'})}>忽略</button>
        </>}
        {row.entry>0&&<button class="link" onClick={()=>go('business',{entryId:row.entry})}>原单 #{row.entry}</button>}
      </div></td>
    </>
    return <>
      <td>{row.stamp}</td><td>{person(row)}</td><td>{row.role==='third'?'三方 ':''}{row.account||'线下'}<small>{row.nickname}</small></td><td>{row.details}</td>
      <td><div class="bz-links">
        {row.task>0&&<button class="link" onClick={()=>change({id:row.task},'全部任务')}>任务 #{row.task}</button>}
        {row.can_chat>0&&<button class="link" onClick={()=>row.role==='third'?
          go('chat',{role:'third',account:row.account,customerId:row.customer}):
          startChat(row.customer,row.account).catch(e=>notify(e.message))}>对应会话</button>}
        <button class="link" onClick={()=>task(row.customer,0)}>建任务</button>
      </div></td>
    </>
  }

  const headings=ledger?['原单 / 日期','客户','业务','状态','申报金额','负责人','操作']:
    tasks?['跟进日期','客户','任务','优先级 / 负责人','状态','操作']:
    proofs?['证据时间','客户','客户自述','核实状态','操作']:['回访时间','客户','跟进账号','实际结果','操作']
  const options=proofs?['待核实','已登记','已忽略']:(statuses[args.kind]||[...new Set(Object.values(statuses).flat())])
  const all=eligible.length>0&&selected.length===eligible.length
  const input=(key,label,type='text')=><input type={type} placeholder={label} aria-label={label} value={filters[key]||''} onInput={e=>patch({[key]:e.currentTarget.value})}/>
  const progress=data?.progress
  const actions=<>
    {!board&&<button class="btn" disabled={exporting||!data?.total} onClick={exportRows}>{exporting?'导出中…':'导出结果'}</button>}
    {work?<><button class="btn" onClick={()=>dialog('visit','登记回访',{customer:filters.customer,priority:'普通',third:tab==='三方跟进'})}>登记回访</button>
      <button class="btn" onClick={()=>show({mode:'plan',selection:[]})}>批量安排</button>
      <button class="btn primary" onClick={()=>task()}>新建任务</button></>:
      <>
        <button class="btn" onClick={()=>show({mode:'batch',kind:args.kind})}><FileUp/>导入</button>
        <button class="btn" onClick={()=>dialog('proof','登记客户自述',{customer:filters.customer,kind:args.kind||'跟票'})}>记录自述</button>
        <button class="btn primary" onClick={()=>createEntry()}>新增登记</button>
      </>}
  </>
  return <Page class="bz" title={work?'跟进中心':'业务管理'} icon={work?CalendarCheck:Notebook} actions={actions}
    subtitle={progress?'已完成 '+progress.done+' / '+progress.total+' · '+(progress.total?Math.round(progress.done/progress.total*100):0)+'%':null}>
    <Tabs items={work?[...workTabs,'全部任务']:businessTabs} value={tab} onChange={switchTab}/>
    {error&&!editor&&<p role="alert" class="bz-error">{error}</p>}
    {board?<Board {...{active,revision,go,task}} move={(c,phase)=>{
      if(c.phase!==phase)submit('stage',{id:c.id,version:c.version,phase})
    }}/>:<>
      <div class="toolbar bz-filter">
        <div class="find"><Search/>{input('q',ledger?'客户、产品或备注':'搜索姓名、号码或内容','search')}</div>
        <CustomerPicker value={filters.customer||0} onChange={customer=>patch({customer,entry:0,id:0})} placeholder="指定客户"/>
        {ledger&&!kinds.includes(tab)||proofs?<Choice label="全部类型" items={kinds} value={filters.kind} onChange={kind=>patch({kind,status:''})}/>:null}
        {(ledger||proofs)&&<Choice label="全部状态" items={options} value={filters.status} onChange={status=>patch({status})}/>}
        <div class="bz-links">{input('from','起始日期','date')}至{input('to','结束日期','date')}</div>
        {(ledger||tasks)&&<button class="link" onClick={()=>toggle(!advanced)}>{advanced?'收起筛选':'更多筛选'}</button>}
        <button class="link" onClick={()=>change({})}>重置</button>
      </div>
      {advanced&&(ledger||tasks)&&<div class="toolbar bz-filter">
        {input('owner','负责人')}{input('source','来源')}
        {tasks&&<Choice label="全部优先级" items={priorities} value={filters.priority} onChange={priority=>patch({priority})}/>}
        {ledger&&(!args.kind||args.kind==='入金')&&input('currency','币种')}
        {ledger&&(!args.kind||args.kind==='跟票')&&<Choice label="全部方向" items={['买入','卖出']} value={filters.direction} onChange={direction=>patch({direction})}/>}
      </div>}
      <div class="toolbar bz-summary">
        <strong>{data?.total??'…'} 条记录</strong>
        {tasks&&<button class="link" onClick={()=>go('automation',{tab:'batches'})}>接收批次</button>}
        {tasks&&<button class="link" onClick={()=>go('automation',{tab:'history'})}>执行历史</button>}
        {filters.entry>0&&<span class="status">原单 #{filters.entry}</span>}
        {filters.taskIds&&<><span class="status">本次安排 {filters.taskIds.length} 项</span>
          <button class="link" onClick={()=>change({},'全部任务')}>查看全部任务</button></>}
        {filters.id>0&&<span class="status">{tasks?'任务':'原单'} #{filters.id}</span>}
        {data?.totals?.map(t=><span key={t.currency}>已核实 {t.currency} <strong>{money(t.amount)}</strong> · {t.n} 笔</span>)}
        {tab==='报名'&&data&&<span>已确认 {data.confirmed} 人</span>}
        {tab==='报名'&&(filters.batch?<><span class="status">报名批次 #{filters.batch}</span>
          <button class="link" onClick={()=>change({})}>查看全部报名</button></>:
          <button class="link" onClick={()=>go('customers')}>去客户中心勾选报名</button>)}
        {proofs&&<span>核实前不计入台账和实绩</span>}
        {ledger&&data?.batch>0&&(!filters.batch||filters.batch===data.batch)&&<button class="link" onClick={()=>dialog('undo','撤销业务批次',{batch:data.batch},{
          confirm:'确认撤销业务批次 #'+data.batch+' 的全部变更？此操作覆盖该批次所有记录，包括筛选范围外的原单。后续改动或新增关联任务将阻止撤销。'
        })}><Undo/>撤销批次 #{data.batch}</button>}
        {selected.length>0&&selectable&&<button class="btn" onClick={()=>tasks?postpone(selected):show({mode:'batch',rows:selected,kind:tab})}>
          {tasks?'批量改期':'批量编辑'} · {selected.length}
        </button>}
      </div>
      {feedback}
      {data&&!rows.length&&<Empty>没有匹配的{work?'跟进记录':'业务记录'}。请调整筛选范围或新增记录。</Empty>}
      {!!rows.length&&<div class="module-table"><table>
        <thead><tr>
          {selectable&&<th><input type="checkbox" aria-label="选择本页" disabled={!eligible.length} checked={all} onChange={()=>select(all?[]:eligible.map(r=>r.id))}/></th>}
          {headings.map(h=><th key={h}>{h}</th>)}
        </tr></thead>
        <tbody>{rows.map(row=>{
          const checked=selection.includes(row.id)
          return <tr key={row.id} aria-selected={checked}>
            {selectable&&<td><input type="checkbox" aria-label={'选择 #'+row.id} checked={checked} disabled={tasks&&row.status!=='待跟进'}
              onChange={()=>select(checked?selection.filter(id=>id!==row.id):[...selection,row.id])}/></td>}
            {cells(row)}
          </tr>
        })}</tbody>
      </table></div>}
      <Pager total={data?.total||0} offset={offset} onChange={v=>{page(v);select([])}}/>
    </>}
    {editor?.mode==='plan'?<TaskPlan item={editor} {...{submit,close,error,busy,warn}}
      open={taskIds=>{close();change({taskIds},'全部任务')}}/>:
      editor?.mode==='registration'?<Registration selection={editor.selection} {...{submit,close,error,busy,warn}}
      original={id=>{close();change({id},'报名')}}/>:
      editor&&<Editor item={editor} {...{submit,close,error,busy,openChat}}/>}
  </Page>
}

export function Business(props){return <Desk {...props}/>}
export function Tasks(props){return <Desk {...props} work/>}
