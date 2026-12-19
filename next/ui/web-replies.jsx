import {useLayoutEffect,useRef,useState} from 'preact/hooks'
import {call} from './api.js'
import {ArrowRight,Bell} from './icons.js'
import {Modal} from './modules.jsx'
import {binding,title} from './web-accounts.jsx'
import {captureStatus} from './web-sessions.js'

const waitLabel=n=>n<1?'刚刚':n<60?n+' 分钟':Math.floor(n/60)+' 小时'+(n%60?' '+n%60+' 分钟':'')
const overdue=minutes=>minutes>=15
const accountLabel=r=>r.alias||r.nickname?title(r)+' ('+r.code+')':title(r)
const delivery={unconfirmed:'发送待确认，请先核对手机',failed:'发送失败'}

// Keep the native page and receiver paired across account changes, including
// a logout/login in an existing WebView. Never send a peer or message to it.
export function useReplyQueue({rows,webSessions,receiver,revision,open,show,close,locate}){
  const verified=rows.flatMap(row=>{
    const page=webSessions.get(row),device=receiver(row)
    if(page?.state!=='ready'||!captureStatus(page,device).checked)return []
    return [{...binding(row),owner:device.phone,peer:device.peer||'',knownOnly:!!device.knownOnly,
      view:page.identity.view,login:page.login,ticket:device.ticket}]
  })
  // View identity and the receiver ticket only invalidate local UI state.
  const bindings=verified.map(({account,generation,owner,peer,knownOnly})=>({account,generation,owner,peer,knownOnly}))
  const scope=JSON.stringify(verified)
  const [filter,setFilter]=useState('')
  const [offset,move]=useState(0)
  const [result,save]=useState(null)
  const [busy,wait]=useState(false)
  const [message,warn]=useState('')
  const [refresh,reload]=useState(0)
  const opening=useRef()
  const lastScan=useRef()
  const account=open&&verified.some(r=>r.account===filter)?filter:''
  const start=open?offset:0
  const key=JSON.stringify([scope,open,account,start])
  const page=result?.key===key?result:null
  const eligible=result?.scope===scope&&!result.error?result:null
  const counts=new Map((eligible?.counts||[]).map(c=>[c.account,c]))
  const ranked=Array.from(counts.values())
  const total=ranked.reduce((sum,r)=>sum+r.count,0)
  const oldest=Math.max(0,...ranked.map(r=>r.minutes))
  function reset(){
    move(0);setFilter('');warn('')
  }
  useLayoutEffect(()=>{
    if(open&&!verified.length)close()
    opening.current=null;wait(false);warn('')
    return ()=>{opening.current=null}
  },[key])
  useLayoutEffect(()=>{
    if(!verified.length){save(null);return}
    let stopped=false,timer
    function resume(){
      if(!document.hidden)reload(n=>n+1)
    }
    document.addEventListener('visibilitychange',resume)
    async function read(){
      if(!document.hidden){
        lastScan.current={key,refresh,at:performance.now()}
        try{
          const data=await call('assistant.replyQueue',{bindings,details:open,offset:start,account})
          if(stopped)return
          if(start>=data.total&&start){move(0);return}
          save({...data,key,scope})
        }catch(e){if(!stopped)save({key,scope,error:e.message})}
      }
      // A modal pauses normal workspace refreshes. Keep it current without
      // requiring the operator to close it or losing the selected account.
      if(!stopped)timer=setTimeout(read,open?10000:60000)
    }
    // Coalesce bursts during history import without postponing the check
    // indefinitely. A changed login, manual refresh or page switch runs now.
    const last=lastScan.current
    const delay=last?.key===key&&last.refresh===refresh?last.at+3000-performance.now():0
    if(delay>0)timer=setTimeout(read,delay)
    else read()
    return ()=>{
      stopped=true
      clearTimeout(timer)
      document.removeEventListener('visibilitychange',resume)
    }
  },[key,revision,refresh])
  async function jump(item){
    if(opening.current)return
    const token=opening.current={}
    wait(true);warn('')
    try{
      const {account,phone,lastPendingId}=item
      const data=await call('assistant.replyQueue',{bindings,account,phone,lastPendingId})
      if(opening.current!==token)return
      const row=rows.find(r=>r.code===account&&r.generation===item.generation)
      const entry=webSessions.get(row)
      const proof=verified.find(r=>r.account===account)
      if(!data.rows[0]||!entry||!proof||entry.identity?.view!==proof.view||entry.login!==proof.login||
        !captureStatus(entry,receiver(row)).checked){
        warn('会话或账号状态已变化，已重新核对列表。')
        reload(n=>n+1)
        return
      }
      locate(data.rows[0])
    }catch(e){if(opening.current===token)warn(e.message)}
    finally{if(opening.current===token){opening.current=null;wait(false)}}
  }
  const button=total?<button class="wa-reminder" data-late={overdue(oldest)}
    aria-label={'查看待回复 '+total+' 个会话'} title={'近 24 小时 · 最久等待 '+waitLabel(oldest)}
    onClick={()=>{reset();show()}}>
    <Bell/><span aria-live="polite">待回复 <b>{total}</b></span>
    {overdue(oldest)&&<small>最久 {waitLabel(oldest)}</small>}
  </button>:page?.error?<button class="link" onClick={()=>reload(n=>n+1)}>重试待回复检查</button>:null
  const panel=open&&!!verified.length&&<Modal title="待回复" close={close}>
    <div class="wa-replies">
      <div class="wa-reply-scope">
        <select class="control" aria-label="待回复账号" value={account} disabled={busy}
          onChange={e=>{setFilter(e.currentTarget.value);move(0)}}>
          <option value="">全部已核对账号</option>
          {verified.map(v=><option key={v.account} value={v.account}>{accountLabel(rows.find(r=>r.code===v.account))}</option>)}
        </select>
        <button class="link" disabled={busy} onClick={()=>reload(n=>n+1)}>刷新</button>
      </div>
      <p>近 24 小时采集的私聊，按等待时间从长到短排列。点选可打开会话记录。</p>
      {message&&<p role="status">{message}</p>}
      {!page?<p>正在核对…</p>:page.error?<p role="alert">{page.error}</p>:!page.total?<p role="status">暂无待回复私聊</p>:
        <div class="wa-reply-list" key={account+'/'+start}>
          {page.rows.map(item=>{
            const owner=rows.find(r=>r.code===item.account)
            return <button key={item.lastPendingId} disabled={busy} onClick={()=>jump(item)}>
              <span><strong>{item.name||item.phone}</strong>
                <small>{accountLabel(owner)} · {item.name?item.phone:'待关联'}{item.messages>1?' · '+item.messages+' 条':''}</small>
                {item.delivery&&<small class="wa-reply-warning">{delivery[item.delivery]}</small>}
              </span>
              <time data-late={overdue(item.minutes)}>{waitLabel(item.minutes)}</time>
              <ArrowRight/>
            </button>
          })}
        </div>}
      {page?.total>30&&<div class="wa-reply-pages">
        <button class="link" disabled={!start||busy} onClick={()=>move(start-30)}>上一页</button>
        <small>{start+1}–{start+page.rows.length} / {page.total}</small>
        <button class="link" disabled={start+page.rows.length>=page.total||busy} onClick={()=>move(start+30)}>下一页</button>
      </div>}
    </div>
  </Modal>
  return {button,panel,counts}
}
