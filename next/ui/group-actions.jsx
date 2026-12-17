import { useEffect, useMemo, useRef, useState } from 'preact/hooks'
import { call } from './api.js'
import { Search, Review } from './icons.js'
import { Modal, Pager, Tabs } from './modules.jsx'

const labels={all:'批量开群',admins:'批量关群',send:'批量群发',pause:'暂停监测',resume:'恢复监测'}
const hints={
  all:'允许全员发言。专用号需具备该群管理权限。',
  admins:'只允许管理员发言。专用号需具备该群管理权限。',
  send:'向每个选中的群发送同一条文字。已提交不代表已送达。',
  pause:'停止在本机监测这些群，群内发言权限不变。',
  resume:'恢复本机监测，按专用号当前授权接收，群内发言权限不变。'
}
const filters={all:'全部',ok:'成功',failed:'失败',unknown:'待核对',skipped:'未执行'}
const limit=8
const available=(r,operation,scope)=>operation==='pause'?r.watched:operation==='resume'?!r.watched&&r.externalId:
  r.watched&&scope?.groups.has(r.externalId)

export function GroupActions({generation,sync,close,setup,refresh}){
  const [operation,choose]=useState(sync?.monitorActions?'all':'pause')
  const [rows,load]=useState([]),[scope,allow]=useState(null)
  const [query,search]=useState(''),[start,page]=useState(0)
  const [priorQuery,remember]=useState(null)
  const [picked,pick]=useState(new Set()),[text,write]=useState('')
  const [stage,show]=useState('select'),[error,warn]=useState('')
  const [results,setResults]=useState(new Map()),[filter,view]=useState('all')
  const [review,check]=useState(null),[current,mark]=useState(null)
  const [stopping,cancel]=useState(false),stop=useRef(false)
  const auth={generation,ticket:sync?.ticket,phone:sync?.phone}
  const local=['pause','resume'].includes(operation),send=operation==='send'
  const choosing=stage==='select',busy=stage==='working',done=stage==='done'
  const directory=()=>call('groups.batchTargets',{generation})
  const online=()=>call('groupSync.actionTargets',auth).then(({grant,groups})=>({grant,groups:new Set(groups)}))
  useEffect(()=>{
    directory().then(load).catch(e=>warn(e.message))
    if(sync?.monitorActions)online().then(allow).catch(e=>warn(e.message))
    return ()=>{stop.current=true}
  },[])
  const eligible=useMemo(()=>rows.filter(r=>available(r,operation,scope)),[rows,operation,scope])
  const selected=useMemo(()=>eligible.filter(r=>picked.has(r.id)),[eligible,picked])
  const targets=review?.rows||selected
  const match=query.trim().toLowerCase()
  const outcome=r=>results.has(r.id)?results.get(r.id).state:'skipped'
  const pickedOnly=priorQuery!==null,pool=pickedOnly?selected:eligible
  const matches=choosing&&match?pool.filter(r=>[r.name,r.alias,r.channel,r.externalId].some(v=>v.toLowerCase().includes(match))):pool
  const list=choosing?matches:done?selected.filter(r=>filter==='all'||outcome(r)===filter):targets
  const visible=choosing&&match?list.filter(r=>picked.has(r.id)).length:selected.length
  const outside=selected.length-visible
  const allPicked=list.length>0&&visible===list.length
  const offset=Math.min(start,Math.max(0,Math.floor((list.length-1)/limit)*limit))
  const retry=done?list.filter(r=>['failed','skipped'].includes(outcome(r))):[]
  const clear=()=>{pick(new Set());search(priorQuery??query);remember(null);page(0)}
  const toggle=(items,add)=>{
    const next=new Set(picked)
    items.forEach(r=>add?next.add(r.id):next.delete(r.id))
    if(next.size)pick(next)
    else clear()
  }
  async function recheck(){
    show('checking');warn('')
    try{
      const [fresh,access]=await Promise.all([directory(),local?null:online()])
      const wanted=new Map(retry.map(r=>[r.id,r.externalId]))
      const rows=fresh.filter(r=>wanted.get(r.id)===r.externalId&&available(r,operation,access))
      if(!rows.length)throw Error('这些群已不在可操作范围。请关闭后重新选择。')
      if(rows.length<retry.length)warn('已跳过 '+(retry.length-rows.length)+' 个不再适用的群。')
      check({rows,grant:access?.grant})
      show('confirm');page(0)
    }catch(e){warn(e.message);show('done')}
  }
  async function execute(){
    stop.current=false
    cancel(false);warn('');show('working');page(0)
    const batch=targets.map(({id,version,externalId})=>({id,version,externalId}))
    try {
      if(local){
        await call('groups.watch',{generation,targets:batch,watched:operation==='resume',confirm:true})
        setResults(old=>new Map([...old,...batch.map(r=>[r.id,{state:'ok',message:'已'+labels[operation].slice(0,2)}])]))
      }else for(const target of batch){
        if(stop.current)break
        mark(target.id)
        let result
        try {
          result=await call('groupSync.action',{...auth,...target,grant:review?.grant||scope.grant,
            operation,text:send?text.trim():'',confirm:true})
          const request=result.request
          while(result.pending){
            await new Promise(resolve=>setTimeout(resolve,300))
            result=await call('groupSync.actionPoll',{...auth,request})
          }
        }catch(e){
          // A lost bridge response can follow a successful platform write.
          result={state:'unknown',message:e.message}
        }
        setResults(old=>new Map(old).set(target.id,result))
        if(result.state==='unknown'||result.halt){
          if(target!==batch.at(-1))warn('已停止后续操作，请先核对当前结果。')
          break
        }
      }
    }catch(e){warn(e.message)}
    finally{
      show('done');view('all');mark(null);check(null);page(0)
      refresh().catch(e=>warn(e.message))
    }
  }
  const count=[...results.values()].filter(r=>r.state==='ok').length
  return <Modal wide title="群组批量操作" close={()=>{if(!busy)close()}}>
    <section class="grp-form grp-batch">
      {choosing?<Tabs items={Object.entries(labels)} value={operation} onChange={key=>{
        choose(key);clear()
      }}/>:<strong>{review&&'重新核对 · '}{labels[operation]} · {targets.length} 个群</strong>}
      <p>{hints[operation]}{!local&&scope&&' 专用号 '+sync.phone}</p>
      {!local&&!scope?<div class="grp-summary">
        {!setup?'请在桌面版加密工作区绑定并启用专用监控号。':sync?.monitorActions?'请等本轮同步完成后重新打开。':
          '请在「同步群组」中勾选批量操作权限，并开启定时后台同步。已有连接需先停止。'}
        {setup&&<button class="link" onClick={setup}>同步群组</button>}
      </div>:<>
        {send&&(choosing?<label class="field">消息内容<textarea rows="3" maxLength={16000} value={text}
          onInput={e=>write(e.currentTarget.value)} placeholder="输入要发送给各群的文字"/></label>:
          <p class="grp-summary grp-body">{text.trim()}</p>)}
        {choosing&&<div class="grp-line">
          <label class="find"><Search/><input type="search" aria-label="筛选可操作群" placeholder="群名、编号或渠道" value={query}
            onInput={e=>{search(e.currentTarget.value);page(0)}}/></label>
          <button class="btn" aria-pressed={pickedOnly} disabled={!selected.length}
            onClick={()=>{remember(pickedOnly?null:query);search(priorQuery??'');page(0)}}><Review/>仅看已选</button>
          <button class="link" disabled={!list.length||allPicked&&!outside} onClick={()=>toggle(list,!allPicked)}>
            {allPicked?outside?'取消勾选':'已全选':'全选筛选结果'} ({list.length})
          </button>
          <button class="link" disabled={!selected.length} onClick={clear}>清空选择</button>
        </div>}
        {busy&&<p role="status">{stopping?'等待当前群结果':'执行中'} · {current?targets.findIndex(r=>r.id===current)+1:0} / {targets.length}</p>}
        {done&&<>
          <p role="status">{stopping?'已停止':'操作结束'} · 成功 {count} / {selected.length}</p>
          <div class="filters" role="group" aria-label="筛选操作结果">
            {Object.entries(filters).map(([key,title])=><button key={key} aria-pressed={filter===key}
              onClick={()=>{view(key);page(0)}}>{title} {key==='all'?selected.length:selected.filter(r=>outcome(r)===key).length}</button>)}
          </div>
        </>}
        <div class="grp-targets" key={stage+filter+offset+pickedOnly+match}>
          {list.slice(offset,offset+limit).map(r=>{
            const result=results.get(r.id)
            return <label key={r.id}>
              {choosing&&<input type="checkbox" checked={picked.has(r.id)} onChange={e=>toggle([r],e.currentTarget.checked)}/>}
              <span><strong>{r.alias||r.name}</strong><small>{[r.externalId||'未登记群编号',r.channel].filter(Boolean).join(' · ')}</small></span>
              {choosing&&!local&&r.policy!=='unknown'&&<small>{r.policy==='all'?'全员可发言':'仅管理员可发言'}</small>}
              {!choosing&&<span class={result&&result.state!=='ok'?'attention':''}>{current===r.id?'正在提交…':
                result?(result.state==='ok'?'':filters[result.state]+' · ')+result.message:done?'未执行':'待操作'}</span>}
            </label>
          })}
          {rows.length>0&&!list.length&&<p>{done?'没有符合条件的结果。':local||match?'没有符合条件的群组。':'仅显示专用号当前目录中已启用监测的群。'}</p>}
        </div>
        <Pager {...{offset,limit}} total={list.length} onChange={page}/>
        {!choosing&&!local&&(!done||count!==selected.length)&&<small>{done?'请在手机确认待核对的结果。重新核对仅包含失败或未执行的群。':'只对上述群执行一次。结果未知时停止余下操作，请先在手机核对。'}</small>}
      </>}
      {error&&<p role="alert" class="attention">{error}</p>}
      <div class="form-actions">
        {choosing&&(local||scope)&&<p role="status">已选 {selected.length} 个群
          {outside>0&&<span class="attention"> · 含筛选外 {outside} 个</span>}
        </p>}
        {busy?!local&&<button class="btn" disabled={stopping} onClick={()=>{stop.current=true;cancel(true)}}>{stopping?'等待当前群结果…':'停止后续操作'}</button>:
          stage==='checking'?<span role="status">正在核对可操作的群…</span>:done?<>
            {!!retry.length&&<button class="btn" onClick={recheck}>重新核对 ({retry.length})</button>}
            <button class="btn primary" onClick={close}>完成</button>
          </>:<>
            {review?<button class="btn" onClick={()=>{check(null);warn('');show('done');page(0)}}>返回结果</button>:
              <button class="btn" onClick={()=>choosing?close():show('select')}>{choosing?'取消':'返回选择'}</button>}
            <button class="btn primary" disabled={!targets.length||send&&!text.trim()}
              onClick={choosing?()=>{show('confirm');page(0)}:e=>{if(e.detail<=1)execute()}}>
              {choosing?'核对所选群':'确认'+labels[operation]} ({targets.length})
            </button>
          </>}
      </div>
    </section>
  </Modal>
}
