import {useEffect,useRef,useState} from 'preact/hooks'
import { ChartBars, FileUp, ChevronRight, Sliders, ArrowUpRight, Undo, TrendUp, Users, Notebook, Calendar } from './icons.js'
import { Page,Tabs,Modal,Pager,Empty,downloadWorkbook,exportWorkbook } from './modules.jsx'
import { call } from './api.js'
import './analytics.css'

export const reports=['业务走势','多维转化','客户分布','首次来源','群组覆盖','业务转化','群组入金明细','入金汇总','跟进进度','阶段流转','运营日报']
const dimensions=['城市','当前渠道','页面','助理','评级','阶段','负责人','热聊','来源群','首次来源','建档日期']
const details={
  '业务走势':'按日期统计业务登记笔数。选择一周查看该周原单。',
  '业务转化':'按登记日及当前状态统计，各行人数独立去重。',
  '多维转化':'建档和各项业务分别按客户去重。取消、撤销及未核实入金不计入。',
  '入金汇总':'每个币种单独汇总，只计入已核实金额。',
  '群组入金明细':'接粉按各群首次在群记录统计。业务原单只计入登记当日已知的首个来源群，时间并列或缺失时列入待归属。',
  '群组覆盖':'以最近记录为准。每个群内按客户去重，退出状态只取自已记录的群事件。',
  '首次来源':'按建档时留下的来源统计。未记录的历史来源不会按当前渠道推算。',
  '客户分布':'按建档日期筛选在用客户，空白资料归入未登记。',
  '跟进进度':'以计划跟进日期分组，无日期任务单列。',
  '阶段流转':'只记录实际发生且前后阶段明确的变动。',
  '运营日报':'优先显示逾期任务，再看热聊、A 级和未分配客户。'
}
const names={groupQuery:'群组',groupChannel:'群渠道',channel:'当前渠道',page:'页面',assistant:'助理',rating:'评级',phase:'阶段',owner:'负责人',group:'来源群',tier:'群组梯队',currency:'币种',status:'业务状态'}
const first={tab:reports[0],dimension:'当前渠道',weeks:8}
const groupReport='群组入金明细'
const groupMetrics=['接粉','报名','回表','开户','入金']
const moneyText=s=>s.replace(/\B(?=(\d{3})+\.)/g,',')
function Weekly({series,choose}) {
  const [hover,setHover]=useState(null)
  const high=Math.max(1,...series.map(r=>r.high))
  const selected=series[hover]||series.at(-1)
  const pos=n=>(high-n)*100/high+'%'
  return <section class="report-week">
    <header><h2><TrendUp/>每周业务量</h2><small>每日笔数 · 周一至周日</small></header>
    <div class="week-caption">
      <span>{selected.from} — {selected.to}</span>
      {[['首日','open'],['最高','high'],['最低','low'],['末日','close'],['合计','total']].map(([label,key])=><span>{label}<b>{selected[key]}</b></span>)}
    </div>
    <div class="week-grid">
      {[0,.5,1].map(n=><div style={{top:pos(high*n)}}><small>{high*n}</small></div>)}
      {series.map((w,i)=><button key={w.from} data-down={w.close<w.open} aria-label={w.from+' 起 '+w.total+' 笔'}
        onMouseEnter={()=>setHover(i)} onFocus={()=>setHover(i)} onMouseLeave={()=>setHover(null)} onClick={()=>choose(w)}>
        <i style={{top:pos(w.high),bottom:100*w.low/high+'%'}}/><b style={{top:pos(Math.max(w.open,w.close)),height:Math.abs(w.open-w.close)*100/high+'%'}}/>
        <small>{w.from.slice(5).replace('-','/')}</small>
      </button>)}
    </div>
    <div class="week-days">{selected.days.map((n,i)=><span>周{'一二三四五六日'[i]}<strong>{n}</strong></span>)}</div>
  </section>
}

function SeriesSummary({data,drill}) {
  const rows=data.rows.slice(0,6)
  const high=Math.max(...rows.map(row=>Number(row[5])),1)
  return <div class="report-plot">
    {rows.map(row=><button onClick={()=>drill(row)} title={row[0]+' · '+row[1]}>
      <span>{row[0]}{row[1]==='客户'?'':' · '+row[1]} {row[6]!==row[0]&&row[6]}</span>
      <i><b style={{width:100*row[5]/high+'%'}}/></i><strong>{row[5]}</strong></button>)}
  </div>
}

function GroupTable({data,q,dive,show,go,scroll}) {
  const open=(group,metric,people=false,coin='')=>dive({
    ...q,detail:true,people,metric:metric==='待核对成员'?'':metric,currency:coin||q.currency,offset:0,scroll:0,
    groupId:group.id>0?group.id:q.groupId,unassigned:group.id===0,byGroup:true,
    groupTitle:group.name+(group.id>0?' · '+(group.key||'#'+group.id):''),
    identities:metric==='待核对成员',historic:group.id>0&&!group.current
  })
  const line=g=>{
    const title=g.name+(g.id>0?' #'+g.id:'')
    const number=(n,metric,people=true)=>n?<button class="link" aria-label={title+' · '+metric+' '+n+(people?' 人':metric==='入金'?' 笔':' 条')}
      onClick={()=>open(g,metric,people)}>{n}</button>:<span>0</span>
    return <tr key={g.id} class={g.id===0?'unassigned':''}>
      <td>{g.id>0&&g.current?<button class="link" onClick={()=>go('groups',{groupId:g.id,tab:'members'})}>{g.name}<ArrowUpRight/></button>:g.name}
        {g.id>0&&<small>#{g.id} {g.key} {!g.current&&'· 历史'}</small>}
        {g.id===0&&<button class="link" onClick={()=>open(g,'')}>核对原因<ChevronRight/></button>}</td>
      <td>{g.channel||'—'}</td>
      <td>{g.current?<button class={'link tier'+(g.tier?' set':'')} aria-label={'设置梯队 · '+title}
        onClick={()=>show(g)}>{g.tier||'设置梯队'}</button>:g.tier||'—'}</td>
      {groupMetrics.map((metric,i)=><td key={metric}>{number(g.counts[i],metric)}</td>)}
      <td>{number(g.deposits,'入金',false)}</td>
      <td>{Object.keys(g.amounts).length?Object.entries(g.amounts).map(([coin,s])=>
        <button key={coin} class="link group-amount" onClick={()=>open(g,'入金',false,coin)}>{coin} {moneyText(s)}</button>):'—'}</td>
      {data.pendingCount!=null&&<td>{number(g.pending,'待核对成员',false)}</td>}
    </tr>
  }
  return <div class="module-table report-groups" ref={scroll}>
    <table><thead><tr><th>群组 / 标识</th><th>群渠道</th><th>梯队</th>
      {groupMetrics.map(key=><th key={key}>{key}人数</th>)}<th>入金笔数</th><th>已核实金额</th>
      {data.pendingCount!=null&&<th>待核对</th>}
    </tr></thead>
      <tbody>{data.rows.map(line)}</tbody>
      <tfoot>{line(data.totals)}</tfoot>
    </table>
  </div>
}

function Filter({value,apply,close}) {
  const [fields,set]=useState(value)
  const keys=['channel','page','assistant','rating','phase','owner','group']
  if(fields.tab===groupReport)keys.unshift('groupChannel','tier')
  if(['入金汇总','群组入金明细'].includes(fields.tab))keys.push('currency')
  if(['业务转化','业务走势'].includes(fields.tab))keys.push('status')
  return <Modal title="筛选统计范围" close={close}><form class="form-grid" onSubmit={e=>{e.preventDefault();apply(fields)}}>
    {keys.map(k=><label>{names[k]}<input maxLength={k==='tier'?48:120} placeholder="全部" value={fields[k]||''}
      onInput={e=>set({...fields,[k]:k==='currency'?e.currentTarget.value.toUpperCase():e.currentTarget.value})}/></label>)}
    <div class="form-actions"><button class="link" type="button" onClick={()=>apply({...first,tab:value.tab})}>清除筛选</button><button class="btn primary">应用</button></div>
  </form></Modal>
}

export function Analytics({active,revision,go,target,options,configure,notify}) {
  const [q,set]=useState(first)
  const [trail,remember]=useState([])
  const [result,load]=useState()
  const [busy,wait]=useState(false)
  const [error,fail]=useState('')
  const [panel,show]=useState()
  const scroll=useRef()
  const loaded=useRef()
  const data=loaded.current===q?result:null
  const {tab,detail,identities,people,offset=0,row}=q
  const grouped=tab===groupReport
  const matrix=grouped&&!detail
  const reset=key=>({...first,tab:key,threshold:options.threshold||1})
  const query=()=>matrix?{...q,matrix:true}:q
  useEffect(()=>{
    if(target.tab&&reports.includes(target.tab)){
      set({...reset(target.tab),...target})
      remember([])
    }
  },[target])
  useEffect(()=>{
    if(!active)return
    let live=true
    const changed=loaded.current!==q
    wait(changed);fail('')
    call('analytics.read',query()).then(d=>{
      if(live){loaded.current=q;load(d);wait(false)
        if(changed&&q.scroll!=null) requestAnimationFrame(()=>{if(scroll.current)scroll.current.scrollTop=q.scroll})
      }
    }).catch(e=>{if(live){fail(e.message);load(null);wait(false)}})
    return ()=>{live=false}
  },[active,revision,q])
  const change=patch=>set({...q,offset:0,scroll:0,...patch})
  const dive=value=>{
    remember([...trail,{...q,scroll:scroll.current?.scrollTop||0}]);set(value)
  }
  const back=()=>{set(trail.at(-1));remember(trail.slice(0,-1))}
  const drill=(r,people=false)=>dive({...q,detail:true,people,offset:0,scroll:0,
    row:r?{label:r[0],metric:r[1],gid:+r[2],currency:r[6]}:null})
  const select=(label,key,list)=><select aria-label={label} value={q[key]??''} onChange={e=>change({[key]:e.currentTarget.value})}>
    {list.map(item=><option value={item}>{item||'全部业务'}</option>)}</select>
  const weekly=tab==='业务走势'
  const metrics=grouped?groupMetrics:['新增','跟票','报名','开户','入金']
  const byGroup=tab==='群组覆盖'||grouped
  const money=['业务转化','群组入金明细','入金汇总','多维转化'].includes(tab)
  const save=async()=>{
    try {
      if(weekly)await exportWorkbook(tab,['开始日期','结束日期','首日','最高','最低','末日','笔数'],data.series.map(w=>[w.from,w.to,w.open,w.high,w.low,w.close,w.total]))
      else downloadWorkbook(tab+(identities?'待核对成员':detail?(q.metric||'')+(people?'客户':'明细'):'汇总'),(await call('analytics.export',query())).data)
    } catch(e){notify(e.message)}
  }
  const updateTier=async e=>{
    e.preventDefault()
    try{
      await call('analytics.tier',{groupId:panel.id,previous:panel.tier,value:new FormData(e.currentTarget).get('tier')})
      show(null);set({...q})
    }catch(e){fail(e.message);show(null)}
  }
  const records=money||tab==='跟进进度'
  const groupTitle={'入金汇总':'币种','客户分布':q.dimension,'首次来源':'首次来源','多维转化':q.dimension,
    '业务转化':'业务类型','群组覆盖':'群组','群组入金明细':'来源群','跟进进度':'跟进状态','阶段流转':'变更日期','运营日报':'优先级'}[tab]
  const cols=data?.columns?.map((label,i)=>({label:!detail&&i===0?groupTitle:label,i})).filter(({i})=>
    detail ? identities||people||(!(i===5&&!records)&&!(i>=9&&!money)) :
    !(i===2||i===8||i===6&&tab==='入金汇总'||i===3&&tab!=='群组入金明细'||i>=6&&!money||i===1&&['客户分布','首次来源','入金汇总'].includes(tab)))
  const gotoRecord=r=>{
    if(tab==='跟进进度')return go('tasks',{taskId:+r[5],tab:'全部任务'})
    const kind=tab==='业务转化'?row?.label:people?q.metric:r[7]
    go('business',{entryId:+r[people?7:5],customerId:+r[0],tab:kind==='回表'?'报名':kind,reportEntry:grouped})
  }
  function cell(r,i){
    if(identities)return r[i]||'—'
    if(detail && (i===0||!people&&i===5) && r[i]==='0')return '—'
    if(!detail){
      if(i===0)return <button class="link" onClick={()=>drill(r)}>{r[i]}{byGroup&&+r[2]>0&&<small>#{r[2]}</small>}<ChevronRight/></button>
      if(i===4||i===5)return <button class="link" onClick={()=>drill(r,i===4)}>{r[i]}</button>
    } else {
      if(i===1&&+r[0])return <button class="link" onClick={()=>go('customers',{customerId:+r[0]})}>{r[1]}<ArrowUpRight/></button>
      if((!people&&i===5||grouped&&people&&i===7&&q.metric)&&+r[i])
        return <button class="link" onClick={()=>gotoRecord(r)}>
          {grouped&&(people?q.metric:r[7])==='报名'?'核对回表 ':''}#{r[i]}<ArrowUpRight/></button>
    }
    if(money&&r[i]&&(detail?!people&&i===10:i===7))return <strong>{moneyText(r[i])}</strong>
    return r[i]||'—'
  }
  return <Page class="reports" icon={ChartBars} title="数据分析" actions={<>
    {trail.length>0&&<button class="btn" onClick={back}><Undo/>返回{trail.at(-1).tab}</button>}
    <button class="btn" disabled={busy||!data} onClick={save}><FileUp/>导出全部结果</button></>}>
    <Tabs value={tab} items={reports} onChange={v=>{remember([]);set(reset(v))}}/>
    <div class="toolbar">
      {!detail&&<>
        {weekly&&<select aria-label="统计周数" value={q.weeks} onChange={e=>change({weeks:+e.currentTarget.value})}>
          {[4,8,12].map(n=><option value={n}>近 {n} 周</option>)}</select>}
        {['业务走势','业务转化'].includes(tab)&&select('业务类型','kind',['','跟票','报名','开户','入金'])}
        {['客户分布','多维转化'].includes(tab)&&select('分析维度','dimension',dimensions)}
        {!weekly&&tab!=='运营日报'&&<>
          <input aria-label="统计开始日期" type="date" value={q.from||''} onChange={e=>change({from:e.currentTarget.value})}/>
          <small>至</small><input aria-label="统计结束日期" type="date" value={q.to||''} onChange={e=>change({to:e.currentTarget.value})}/>
        </>}
        {tab==='运营日报'&&<label>逾期提醒阈值　<select value={q.threshold||1} onChange={e=>{const threshold=+e.currentTarget.value;configure({threshold});change({threshold})}}>
          {[1,2,3,5,7,14,30].map(n=><option value={n}>{n} 天</option>)}</select></label>}
        {matrix&&<form key={q.groupQuery} class="group-search" onSubmit={e=>{
          e.preventDefault();change({groupQuery:new FormData(e.currentTarget).get('groupQuery').trim()})
        }}>
          <input name="groupQuery" type="search" placeholder="群名、群标识或 #编号" aria-label="查找群组" maxLength={180} defaultValue={q.groupQuery||''}/>
          <button class="btn">查群</button>
        </form>}
        <button class="btn" onClick={()=>show('filter')}><Sliders/>更多筛选</button>
        {Object.keys(names).map(k=>q[k]&&<button class="link" onClick={()=>change({[k]:''})}>{names[k]} · {q[k]} ×</button>)}
        <button class="link" onClick={()=>set(reset(tab))}>重置</button>
      </>}
      {identities&&<strong>待核对成员 · 共 {data?.total??'…'} 条</strong>}
      {detail&&q.groupTitle&&<span>{q.groupTitle}</span>}
      {detail&&grouped&&(q.from||q.to)&&<small>{q.from||'最早'} 至 {q.to||'最新'}</small>}
      {detail&&!identities&&<><strong>{row?[...new Set([row.label,row.metric,row.currency].filter(Boolean))].join(' · '):[q.metric||'全部记录',q.currency].filter(Boolean).join(' · ')}</strong>
        <button class="btn" onClick={()=>change({people:!people})}>{people?'查看逐笔明细':q.byGroup?'按群和客户去重':'按客户去重'}</button>
        {!!(row?.gid||q.groupId)&&!q.historic&&<button class="btn" onClick={()=>go('groups',{tab:'members',groupId:row?.gid||q.groupId})}>打开群名册</button>}
      </>}
    </div>
    <p class="report-note">
      {byGroup&&!identities&&<>已过滤当前监控号<button class="link" onClick={()=>go('groups',{tab:'exclusions'})}>排除名单<ArrowUpRight/></button>及全局排除号码。</>}
      {identities?'仅显示当前监控号下有来源标识、尚未关联号码的进群记录。每群按标识取最早一条，不计入客户数或入金。':details[tab]}
    </p>
    {error&&<p role="alert" class="attention">{error}</p>}
    {busy?<Empty>正在统计…</Empty>:data?.series?<Weekly series={data.series}
      choose={w=>dive({...q,tab:'业务转化',from:w.from,to:w.to})}/>:data?.rows&&<>
      {!detail&&<section class="report-summary">
        <div class="report-metrics">
          <button onClick={()=>drill(null,true)}><Users/><span>去重客户</span><strong>{data.summary.people}</strong></button>
          <button onClick={()=>drill(null)}><Notebook/><span>记录总数</span><strong>{data.summary.records}</strong></button>
          {money&&<div><Calendar/><span>已核实币种</span><strong>{data.summary.currencies}</strong></div>}
        </div>
        {matrix?<div class="report-guide"><strong>{data.summary.groups} 个群组</strong>
          <span>点人数查客户，点金额查原单。各行合计包含跨群重复接粉。</span>
          <span>待核对标识不计入客户或业绩。</span></div>:
          !!data.rows.length&&<SeriesSummary data={data} drill={drill}/>}
      </section>}
      {data.metrics&&<div class="report-people">
        <span>按业务去重</span>
        {metrics.map(metric=><button disabled={!data.metrics[metric]} class="link"
          onClick={()=>dive({...q,detail:true,people:true,metric,offset:0,scroll:0})}>
          {metric} <b>{data.metrics[metric]||0}</b> 人</button>)}
        {data.pendingCount!=null&&<button class="link" disabled={!data.pendingCount}
          onClick={()=>dive({...q,detail:true,identities:true,offset:0,scroll:0})}>待核对成员 <b>{data.pendingCount}</b> 条</button>}
      </div>}
      {data.rows.length?matrix?<GroupTable {...{q,data,dive,show,go,scroll}}/>:<div class={'module-table'+(grouped&&detail&&!identities?' report-order':'')} ref={scroll}>
        <table><thead><tr>{cols.map(({label})=><th>{label}</th>)}<th>操作</th></tr></thead>
        <tbody>{data.rows.map(r=><tr>{cols.map(({i})=><td>{cell(r,i)}</td>)}
          <td>{identities?<button class="link" onClick={()=>go('groups',{groupId:+r[1],tab:'identity',eventId:+r[6]})}>前往核对</button>:
            detail?+r[0]>0?<button class="link" onClick={()=>go('tasks',{customerId:+r[0]})}>安排跟进</button>:'—':
            byGroup&&+r[2]?<button class="link" onClick={()=>go('groups',{tab:'members',groupId:+r[2]})}>查看群</button>:
            <button class="link" onClick={()=>drill(r)}>看明细</button>}</td>
        </tr>)}</tbody></table>
      </div>:<Empty>此范围内暂无记录</Empty>}
      <Pager offset={offset} total={data.total} limit={60} onChange={offset=>change({offset})}/>
    </>}
    {panel==='filter'?<Filter value={q} close={()=>show(null)} apply={v=>{change(v);show(null)}}/>:
      panel&&<Modal title={'群组梯队 · '+panel.name} close={()=>show(null)}>
        <form onSubmit={updateTier}><p>#{panel.id} {panel.key}　{panel.channel}</p>
          <label class="field">梯队名称<input name="tier" defaultValue={panel.tier} maxLength={48} placeholder="留空清除梯队"/></label>
          <div class="form-actions"><button class="btn primary">保存</button></div></form></Modal>}
  </Page>
}
