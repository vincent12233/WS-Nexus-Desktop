import { useLayoutEffect, useRef, useState } from 'preact/hooks'
import { call } from './api.js'
import { Check, History } from './icons.js'
import { Modal } from './modules.jsx'

// Keep the reviewed identity for the entire request, including cancellation.
export function useDeviceHistory(row,scope,name,locate) {
  const [target,open]=useState(null)
  const [saved,remember]=useState(null)
  const ready=row?.transport==='device'&&row.phase==='online'&&!row.archiveWaiting
  const current=ready&&target&&target.ticket===row.ticket&&target.role===row.role&&
    target.account===row.account&&Object.keys(scope).every(key=>target[key]===scope[key])
  function start(){
    const {role,account,ticket}=row
    open({role,account,ticket,...scope})
  }
  async function view(){
    await locate(saved.firstId)
    remember(null);open(null)
  }
  return {
    start:ready?start:null, active:!!target,
    dialog:target&&<HistoryDialog {...{target,name,current,remember,view}} me={row?.phone} close={()=>open(null)}/>,
    link:saved&&!target&&<button class="link chat-latest" onClick={view}>查看补收的 {saved.added} 条记录</button>
  }
}

function HistoryDialog({target,name,current,remember,view,me,close}) {
  const [state,show]=useState({phase:'loading'})
  const [limit,choose]=useState(1)
  const job=useRef()
  const {role,account,jid,phone}=target
  const {phase,anchor,anchorAt,batches=0,added,duplicate,skipped,from,through,error,note}=state
  const waiting=phase==='waiting'
  const cancel=operation=>call('device.historyCancel',{...target,operation}).catch(()=>{})
  function stop(){
    const task=job.current
    job.current=null
    if(task?.operation)cancel(task.operation)
  }
  function interrupt(){
    stop()
    if(!batches)close()
    else show({...state,phase:'done',note:'已停止补收，前面完成的批次已保存。'})
  }
  useLayoutEffect(()=>{
    if(!current)show(s=>({...s,phase:'changed'}))
    else if(phase==='loading')request(false)
    return stop
  },[current])

  async function request(fetch){
    if(!current||job.current)return
    const task=job.current={}
    let total={anchorAt,batches:0,added:0,duplicate:0,skipped:0}
    try {
      if(!fetch){
        choose(1);show({phase:'loading'})
        const info=await call('device.historyInfo',target)
        if(job.current===task){job.current=null;show({...info,phase:'ready'})}
        return
      }
      let next=anchor
      for(let page=1;page<=limit;page++){
        show({...total,phase:'waiting'})
        const {operation}=await call('device.history',{...target,anchor:next,confirm:true})
        if(job.current!==task){cancel(operation);return}
        task.operation=operation
        let result
        do {
          await new Promise(resolve=>setTimeout(resolve,350))
          if(job.current!==task)return
          result=await call('device.historyPoll',{...target,operation,continueHistory:page<limit})
          if(job.current!==task)return
        } while(result.phase==='waiting')
        task.operation=null
        total={anchorAt,batches:page,added:total.added+result.added,duplicate:total.duplicate+result.duplicate,
          skipped:total.skipped+result.skipped,firstId:result.firstId||total.firstId,
          from:result.from||total.from,through:total.through||result.through}
        if(result.firstId)remember(total)
        next=result.nextAnchor
        if(!result.added||!next||page===limit){
          const note=!result.added&&page>1?'本批没有新增文字，已停止补收。':
            result.added&&page<limit?'没有更早的补收位置，已停止。':''
          job.current=null
          show({...total,phase:'done',note})
          return
        }
      }
    }catch(e){
      if(job.current!==task)return
      stop()
      show({...total,phase:'failed',error:e.message})
    }
  }
  return <Modal title="从手机补收" close={close}>
    <div class="as-form chat-handoff">
      <dl class="chat-routing">
        <dt>账号</dt><dd>{{assistant:'助理',support:'客服',vip:'VIP'}[role]} {account}{current&&<bdi>{me}</bdi>}</dd>
        <dt>{jid?'群聊':'联系人'}</dt><dd><strong>{name}</strong><bdi>{jid||phone}</bdi></dd>
        {anchorAt&&<><dt>补收范围</dt><dd>{anchorAt} 以前</dd></>}
      </dl>
      {phase==='loading'&&<p role="status">正在核对本机最早的设备消息…</p>}
      {phase==='ready'&&(anchor?<div>
        <label>补收批次<select value={limit} onChange={e=>choose(Number(e.currentTarget.value))}>
          <option value="1">1 批 · 最多 50 条</option>
          <option value="3">最多 3 批 · 150 条</option>
          <option value="5">最多 5 批 · 250 条</option>
        </select></label>
        <small>仅补收此会话更早的文字，每批最多 50 条，重复自动跳过。实际数量取决于手机保留的记录。</small>
        {limit>1&&<small>逐批保存，没有新增或遇到异常就停止。随时可取消，已保存的记录会保留。</small>}
      </div>:<p role="status">此会话还没有可用于定位的设备消息。收到文字消息后再试。</p>)}
      {waiting&&<div class="history-progress" role="status">
        {limit>1&&<strong>第 {batches+1} / {limit} 批　</strong>}正在等待手机返回记录… 关闭窗口会停止补收。
        <progress aria-label="等待手机返回记录" value={limit>1?batches:undefined} max={limit}/>
      </div>}
      {phase==='changed'&&<p role="alert">接收范围或设备连接已变化，请关闭后重新核对。</p>}
      {error&&<p role="alert">{error}</p>}
      {batches>0&&<div role="status">
        {limit>1&&<small>已完成 {batches} 批</small>}
        <p><strong><Check/> {added?'本机新增 '+added+' 条':'没有新增文字'}</strong>　重复 {duplicate} 条　跳过 {skipped} 条</p>
        {from&&<small>最早 {from}{through&&from!==through?' 至 '+through:''}</small>}
        {note&&<small>{note}</small>}
      </div>}
      <div class="form-actions">
        <button class="btn" onClick={waiting?interrupt:close}>{waiting?'取消补收':'返回会话'}</button>
        {phase==='ready'&&anchor&&<button class="btn primary" onClick={()=>request(true)}><History/>确认补收</button>}
        {(phase==='failed'||phase==='ready'&&!anchor)&&<button class="btn" onClick={()=>request(false)}>重新核对</button>}
        {!waiting&&current&&!!state.firstId&&<button class="btn primary" onClick={view}>查看补收记录</button>}
      </div>
    </div>
  </Modal>
}
