import { useEffect, useState } from 'preact/hooks'
import { call } from './api.js'
import { Modal, Pager } from './modules.jsx'
import { Files, FileUp, Message, Radio, RotateCcw, Search, Send, Users } from './icons.js'

const connection=({role,account,ticket})=>({role,account,ticket})
const changed=()=>window.dispatchEvent(new Event('nexus-devices'))
const label=row=>(row.role==='vip'?'VIP ':'客服 ')+row.account

export function seatPending(row) {
  if(row.phase==='reconnecting')return '正在重连'
  if(row.archiveWaiting)return '等待核实归档状态'
  return row.catalogReady?'':'正在读取群目录'
}

function Destination({row,room}) {
  return <dl class="chat-routing">
    <dt>账号</dt><dd>{label(row)} <bdi>{row.phone}</bdi></dd>
    <dt>在线群</dt><dd><strong>{room.title}</strong><bdi>{room.jid}</bdi></dd>
  </dl>
}

function LocalRooms({row,choose}) {
  const [query,search]=useState('')
  const [offset,turn]=useState(0)
  const [page,show]=useState(null)
  const [error,warn]=useState('')
  useEffect(()=>{
    let live=true
    warn('')
    const timer=setTimeout(()=>call('assistant.rooms',{role:row.role,account:row.account,filter:'unlinked',query,offset})
      .then(r=>{if(live)show({...r,query,offset})}).catch(e=>{if(live)warn(e.message)}),query?140:0)
    return ()=>{live=false;clearTimeout(timer)}
  },[query,offset])
  const current=page?.query===query&&page.offset===offset
  return <>
    <label class="find"><Search/><input type="search" maxLength={120} aria-label="查找未关联的本地群" placeholder="查找未关联的本地群名或 #编号"
      value={query} onInput={e=>{turn(0);search(e.currentTarget.value)}}/></label>
    {error?<p role="alert">{error}</p>:!current?<p role="status">正在查找本地会话…</p>:<>
      <div class="seat-choices">
        {!page.rooms.length&&<p class="empty">没有符合条件的本地群聊</p>}
        {page.rooms.map(room=><button key={room.id} onClick={()=>choose(room)}>
          <span><strong>{room.name}</strong><small>#{room.id} · {room.preview||'暂无消息'}</small></span>选择
        </button>)}
      </div>
      {(offset>0||page.more)&&<div class="form-actions">
        <button class="link" disabled={!offset} onClick={()=>turn(offset-200)}>上一页</button>
        {offset+1} – {offset+page.rooms.length}
        <button class="link" disabled={!page.more} onClick={()=>turn(offset+200)}>下一页</button>
      </div>}
    </>}
  </>
}

function BindRoom({row,room,back,open}) {
  const [target,choose]=useState(room.id?room:null)
  const [media,setMedia]=useState(false)
  const [existing,select]=useState(false)
  const [busy,lock]=useState(false)
  const [error,warn]=useState('')
  const [checked,check]=useState(false)
  async function watch() {
    if(!checked||busy)return
    lock(true);warn('')
    try {
      const {id}=await call('seat.watch',{...connection(row),jid:room.jid,title:room.title,
        id:target?.id||0,expectedName:target?.name||'',media,confirm:true})
      changed();open(id)
    }catch(e){warn(e.message);lock(false)}
  }
  return <Modal title="接收在线群消息" close={()=>{if(!busy)back()}}>
    <div class="as-form chat-handoff seat-directory">
      <Destination {...{row,room}}/>
      {!!room.id?<p>继续接收到本机会话 #{room.id}，保留原有记录和草稿。</p>:<>
        <div class="chat-tool-nav">
          <button class="link" aria-pressed={!existing} onClick={()=>{select(false);choose(null);check(false)}} disabled={busy}>新建本机会话</button>
          <button class="link" aria-pressed={existing} onClick={()=>{select(true);choose(null);check(false)}} disabled={busy}>关联已有会话</button>
        </div>
        {!existing?<p>单独保存此群的记录。即使群名相同，也不会合并到已有会话。</p>:target?
          <div class="toolbar">本地群聊 · #{target.id} {target.name}
            <button class="link" disabled={busy} onClick={()=>{choose(null);check(false)}}>重新选择</button>
          </div>:<LocalRooms {...{row,choose}}/>}
      </>}
      {(!existing||target)&&<>
        <div role="group" aria-label="接收内容" class="seat-scope">
          <button aria-pressed={!media} disabled={busy} onClick={()=>{if(media){setMedia(false);check(false)}}}><Message/>仅文字</button>
          <button aria-pressed={media} disabled={busy} onClick={()=>{if(!media){setMedia(true);check(false)}}}><Files/>文字和附件</button>
        </div>
        <small>{media?'保存可核实成员发来的图片、音视频和文档，单件最多 8 MiB。':'不下载群附件。'}
          {row.transport==='device'?'断线期间可能漏收，手动补收仅含文字。':media?'包括本机服务仍可提供的历史附件。':'停止接收后保留历史和草稿。'}</small>
        <label><input type="checkbox" checked={checked} disabled={busy} onChange={e=>check(e.currentTarget.checked)}/>
          {existing?'我已核对群编号和本地会话，确认是同一群':'我已核对账号和群编号，同意接收此群消息'}</label>
      </>}
      {error&&<p role="alert">{error}</p>}
      <div class="form-actions">
        <button class="btn" onClick={back} disabled={busy}>返回目录</button>
        <button class="btn primary" disabled={busy||!checked} onClick={watch}>确认接收</button>
      </div>
    </div>
  </Modal>
}

export function SeatDirectory({row,initial,open,close}) {
  const [query,search]=useState(initial)
  const [offset,turn]=useState(0)
  const [page,show]=useState(null)
  const [reload,retry]=useState(0)
  const [refreshError,setRefreshError]=useState('')
  const [room,select]=useState(null)
  const [busy,lock]=useState(false)
  const [error,warn]=useState('')
  const pending=seatPending(row)
  useEffect(()=>{
    if(pending){
      show(null);select(null)
      if(row.phase==='reconnecting'||row.archiveWaiting)return
    }
    if(room||busy)return
    let live=true,timer
    warn('')
    async function read(){
      try{
        const r=await call('seat.directory',{...connection(row),query,offset})
        if(!live)return
        if(r.ready&&pending)changed()
        if(r.ready&&offset>=r.total&&offset)return turn(0)
        show({...r,query,offset})
        if(!r.ready)timer=setTimeout(read,1000)
      }catch(e){if(live)warn(e.message)}
    }
    timer=setTimeout(read,query?140:0)
    return ()=>{live=false;clearTimeout(timer)}
  },[query,offset,room,busy,reload,pending])
  async function refresh(){
    lock(true);show(null);setRefreshError('')
    try{
      await call('seat.refresh',connection(row))
      turn(0);changed()
    }catch(e){setRefreshError(e.message)}
    finally{lock(false)}
  }
  if(room&&!pending)return <BindRoom {...{row,room,open}} back={()=>{show(null);select(null)}}/>
  const current=page?.query===query&&page.offset===offset
  return <Modal title="在线群目录" close={close}>
    <div class="as-form seat-directory">
      <div class="toolbar">{label(row)} <bdi>{row.phone}</bdi>
        <button class="link" disabled={busy||!!pending||page?.ready===false&&!error} onClick={refresh}><RotateCcw/>刷新群目录</button>
      </div>
      {row.notice&&<p class="seat-warning">{row.notice}</p>}
      <label class="find"><Search/><input type="search" maxLength={120} aria-label="搜索在线群名或群编号" placeholder="搜索在线群名或群编号"
        value={query} onInput={e=>{turn(0);search(e.currentTarget.value)}}/></label>
      {refreshError&&<p role="alert">{refreshError}</p>}
      {error?<div class="toolbar"><p role="alert">{error}</p><button class="link" onClick={()=>retry(reload+1)}>重新读取</button></div>:
        pending||!current||!page.ready?<p role="status">{pending||'正在读取群目录'}…</p>:<>
          <small>共 {page.total} 个群。请核对群编号，逐个选择要接收的群。</small>
          <div class="seat-choices" key={query+'/'+offset}>
            {!page.total&&<p class="empty">{query?'没有匹配的在线群聊':'当前账号暂无群聊'}</p>}
            {page.rows.map(r=><button key={r.jid} onClick={()=>r.watching?open(r.id):select(r)}>
              <Users/><span><strong>{r.title}</strong><small><bdi>{r.jid}</bdi>{r.id?' · #'+r.id:''}{r.media?' · 含附件':''}</small></span>
              {r.watching?'打开会话':r.id?'继续接收':'接收此群'}
            </button>)}
          </div>
          <Pager total={page.total} offset={offset} onChange={turn}/>
        </>}
    </div>
  </Modal>
}

export function SeatStatus({row,page,id,watching,directory,manage,notify,backfill}) {
  const [confirm,ask]=useState(false)
  const [busy,lock]=useState(false)
  const [error,warn]=useState('')
  async function stop(){
    lock(true)
    try{
      await call('seat.unwatch',{...connection(row),id})
      changed();ask(false);notify('已停止接收此群，历史和草稿保留。')
    }catch(e){warn(e.message)}
    finally{lock(false)}
  }
  return <>
    <div class="seat-status">
      <Radio/>{page.name!==page.title&&page.name!==page.jid&&<strong title={page.name}>本地 · {page.name}</strong>}
      <bdi>{page.jid}</bdi>
      {!row?<button class="link" onClick={manage}>重新连接</button>:watching?<>
        <span role="status" title={row.sendFiles?'可发送文字和附件':row.send?'可逐条发送文字':'仅接收'}>
          {seatPending(row)||(row.mediaRooms.includes(id)?'接收中 · 文字和附件':'接收中 · 仅文字')}
        </span>
        {backfill&&<button class="link" onClick={backfill}>从手机补收</button>}
        <button class="link" onClick={()=>{warn('');ask(true)}}>停止接收</button>
      </>:<button class="link" onClick={()=>directory(page.jid)}>继续接收</button>}
    </div>
    {confirm&&<Modal title="停止接收此群" close={()=>{if(!busy)ask(false)}}>
      <div class="as-form chat-handoff">
        <Destination row={row} room={page}/>
        <p>此群将暂停收发，已保存的消息和草稿保留。其他群不受影响。</p>
        {error&&<p role="alert">{error}</p>}
        <div class="form-actions">
          <button class="btn" disabled={busy} onClick={()=>ask(false)}>取消</button>
          <button class="btn primary" disabled={busy} onClick={stop}>确认停止接收</button>
        </div>
      </div>
    </Modal>}
  </>
}

// Freeze the exact thread and draft reviewed here. Only this explicit click can submit a message.
export async function submitSeat({proof,preview},verified) {
  const {operation}=preview
  const args={...proof,operation,confirm:true}
  if(preview.unconfirmedAt)return call('seat.resolve',{...args,verified})
  let result=await call('seat.send',args)
  while(result.phase==='sending'){
    await new Promise(resolve=>setTimeout(resolve,300))
    result=await call('seat.poll',{role:proof.role,account:proof.account,operation})
  }
  return result
}

export function SeatSend({item,busy,submit,close,children}) {
  const [checked,check]=useState(false)
  const [verified,verify]=useState('')
  const {row,preview,outcome}=item
  const previous=preview.unconfirmedAt
  const file=preview.filename
  const title=file?(previous?'核对上次群附件':'发送群附件'):(previous?'核对上次群消息':'在线发送一条群消息')
  return <Modal title={title} close={()=>{if(!busy)close()}}>
    <div class="as-form chat-handoff">
      <Destination row={row} room={preview}/>
      {preview.quote&&<div class="chat-quote" aria-label="引用原消息">
        <strong>{preview.quote.outgoing?'我':preview.quote.sender}</strong>{'\n'}{preview.quote.text}
      </div>}
      {file?<div class="seat-file-review">
        <div class="seat-file"><FileUp/><strong>{file}</strong><span>{Math.ceil(preview.size/1024)} KiB</span></div>
        {children}
        {preview.text&&<textarea readOnly rows="3" aria-label="群附件说明" value={preview.text}/>}
        <details><summary>文件校验码 · SHA-256</summary><code>{preview.sha256}</code></details>
        {previous&&<small>{preview.originalFilename?'上次文件名为「'+preview.originalFilename+'」。':'上次没有记录原文件名。'}文件内容一致。</small>}
        <small>{previous?'登记为已发出后':'发送成功后'}{preview.text?'记录文件名和说明，清除对应草稿。':'只记录文件名和发送状态，保留文字草稿。'}
          {preview.text&&/\.(mp3|wav)$/i.test(preview.originalFilename||file)&&'音频随说明作为文件发送。'}</small>
      </div>:<textarea readOnly rows="5" aria-label="群消息内容" value={preview.text}/>}
      {item.other&&<p class="seat-warning">本次内容与上次待核对的消息不同。确认后将发出新消息。要登记上次结果，请恢复原文或重新选择原附件。</p>}
      {outcome?<p role="alert">{outcome}</p>:<>
        {previous&&<>
          <p>{previous} 的发送结果未知。请到发件手机核对这条群消息，再登记结果。</p>
          <label><input type="radio" name="verified" disabled={busy} onChange={()=>{verify('sent');check(false)}}/>
            手机显示已发出，{file?'移除本次选择的附件':'清空这份草稿'}</label>
          <label><input type="radio" name="verified" disabled={busy} onChange={()=>{verify('failed');check(false)}}/>
            手机确认未发出，保留{file?'附件':'草稿'}并允许重新发送</label>
        </>}
        <label><input type="checkbox" disabled={busy||previous&&!verified} checked={checked} onChange={e=>check(e.currentTarget.checked)}/>
          我已核对发件账号、群编号和{file?(preview.text?'附件及说明':'文件内容'):preview.quote?'引用原文及回复':'内容'}</label>
        <small role="status">{previous?'只登记结果，不会再次发送。':busy?'正在向平台提交，请勿重复操作。':file?'确认后将向全群发送此文件，请先核对文件中是否含敏感资料。':'确认后群内成员将收到这条文字消息。送达和已读以平台回执为准。'}</small>
      </>}
      <div class="form-actions">
        <button class="btn" disabled={busy} onClick={close}>{outcome?'返回会话':file?'保留附件':'保留草稿'}</button>
        {!outcome&&<button class="btn primary" disabled={busy||!checked} onClick={()=>submit(verified)}>
          {!previous&&<Send/>}{previous?'登记结果':busy?'发送中…':file?'确认发送附件':'确认发送这一条'}
        </button>}
      </div>
    </div>
  </Modal>
}
