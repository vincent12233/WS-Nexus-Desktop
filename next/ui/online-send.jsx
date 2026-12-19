import { useLayoutEffect, useRef, useState } from 'preact/hooks'
import { FileUp, Send } from './icons.js'
import { Modal } from './modules.jsx'
import { call } from './api.js'

// Only offer shortcuts on an empty draft. A selection still goes through
// the regular editor, draft conflict handling and explicit review.
export function ReplyShortcuts({phrases,editor,insert}){
  if(!phrases?.length)return null
  return <aside class="reply-shortcuts" aria-label="快捷回复">
    {phrases.slice(0,3).map(p=><button type="button" key={p.id} title={p.body} dir="auto"
      onClick={()=>{insert(p.body);editor.current?.focus()}}>{p.body}</button>)}
  </aside>
}

export async function prepareReply(proof,sender){
  if(!sender)throw Error('请重新核对发件账号。')
  const preview=await call('send.prepare',{...proof,expectedSender:sender,allowReview:true})
  if(preview.sender!==sender||preview.account!==proof.account||preview.generation!==proof.generation||
    preview.phone!==proof.phone||preview.threadId!==(proof.threadId||0))
    throw Error('发件账号或收件人已变化，请重新核对。')
  return preview
}

// Only the explicit confirmation issues send.start. A poll can never submit another message.
async function begin({proof,preview},verified,confirmRepeat=false) {
  const args={...proof,operation:preview.operation,confirm:true}
  if(!preview.change)args.expectedSender=preview.sender
  if(preview.unconfirmedAt)return call('send.resolve',{...args,verified})
  if(preview.repeatAt)args.confirmRepeat=confirmRepeat
  return call(preview.change?'send.changeStart':'send.start',args)
}

async function follow(account,start) {
  let status=start
  while(status.phase==='sending'){
    await new Promise(resolve=>setTimeout(resolve,220))
    status=await call('send.poll',{account,ticket:start.ticket})
  }
  return status
}

export async function sendOnce(item,verified) {
  return follow(item.proof.account,await begin(item,verified))
}

// Keep the receipt watcher in the inbox, independent of the selected conversation.
// Only routing identifiers survive a switch. The bridge owns delivery and draft clearing.
export function useReplyTransfers({refresh,notify},quotes) {
  const [pending,setPending]=useState([])
  const alive=useRef(true)
  useLayoutEffect(()=>()=>{alive.current=false},[])
  async function submit(item,confirmRepeat) {
    const {threadId,account,customerId}=item.proof
    const name=item.proof.waiting?'待关联号码 · 尾号 '+item.proof.phone.slice(-4):item.preview.name
    const start=await begin(item,undefined,confirmRepeat)
    const transfer={threadId,account,customerId,phone:item.proof.phone}
    if(!alive.current)return
    setPending(list=>[...list,transfer])
    follow(account,start).catch(e=>({error:e.message})).then(result=>{
      if(!alive.current)return
      const sent=result.phase==='sent'
      if(sent)quotes.delete(threadId)
      setPending(list=>list.filter(t=>t!==transfer))
      const outcome=sent?'已提交给平台，送达和已读以回执为准。':
        result.phase==='failed'?'未发出，草稿已保留。':'发送结果未确认，请先在手机核对，勿重复发送。'
      notify('助理 '+account+' · '+name+'，'+outcome+(result.error||''))
      refresh().catch(e=>notify(e.message))
    })
  }
  return {pending,submit}
}

export function EnableReplies({connection,busy,close,submit}) {
  const [checked,setChecked]=useState(false)
  return <Modal title="开启在线回复" close={()=>{if(!busy)close()}}>
    <div class="as-form chat-handoff">
      <p>助理 {connection.account} · <bdi>{connection.phone}</bdi> 会继续接收消息。授权适用于本次连接范围内的私聊，包括待关联号码，锁定或断开后失效。</p>
      <p>草稿会保留，每条消息发送前仍需确认。</p>
      <label><input type="checkbox" checked={checked} disabled={busy}
        onChange={e=>setChecked(e.currentTarget.checked)}/>允许本次连接逐条发送</label>
      <div class="form-actions">
        <button class="btn" disabled={busy} onClick={close}>返回会话</button>
        <button class="btn primary" disabled={busy||!checked} onClick={submit}>开启在线回复</button>
      </div>
    </div>
  </Modal>
}

export function OnlineSend({item,busy,close,manage,submit}) {
  const [checked,setChecked]=useState(false)
  const [verified,setVerified]=useState('')
  const [repeat,setRepeat]=useState(false)
  const {proof,preview,reason,outcome}=item
  const previous=preview?.unconfirmedAt
  return <Modal title={previous?'核对上次发送':'在线发送一条回复'} close={()=>{if(!busy)close()}}>
    <div class="as-form chat-handoff">
      {!preview?<><p role="status">{reason}</p>
        <small>在「账号管理」为助理 {proof.account} 开启「在线连接」，核对账号和接收范围，勾选「允许逐条发送」。草稿会保留。</small>
        <div class="form-actions">
          <button class="btn" onClick={close}>返回会话</button>
          <button class="btn primary" onClick={manage}>管理助理</button>
        </div>
      </>:<>
        <dl class="chat-routing">
          <dt>发件人</dt><dd><span>助理 <bdi>{preview.account}</bdi></span> <bdi dir="ltr">{preview.sender}</bdi></dd>
          <dt>收件人</dt><dd><strong dir="auto">{preview.name}</strong> <bdi dir="ltr">{preview.phone}</bdi></dd>
        </dl>
        {preview.quote&&<div class="chat-quote" aria-label="引用原消息">
          <strong>{preview.quote.outgoing?'我':preview.name}</strong>{'\n'}{preview.quote.text}
        </div>}
        {preview.text&&<textarea rows="5" readOnly aria-label="待发送内容" value={preview.text}/>}
        {preview.filename&&<span><FileUp/> {preview.filename} · {Math.ceil(preview.size/1024)} KiB</span>}
        {preview.text&&/\.(wav|mp3)$/i.test(preview.filename)&&<small>附有文字的音频将按文件发送。</small>}
        {outcome?<p role="alert">{outcome}</p>:<>
          {previous&&<>
            <p>{previous} 的发送结果未知。请先查看发件手机上的这段对话，核对后仅登记结果。</p>
            <label><input type="radio" name="verified" disabled={busy} onChange={()=>{setVerified('sent');setChecked(false)}}/>
              手机显示已发出，清空这份草稿</label>
            <label><input type="radio" name="verified" disabled={busy} onChange={()=>{setVerified('failed');setChecked(false)}}/>
              手机确认未发出，保留草稿并解除重发限制</label>
          </>}
          {preview.repeatAt&&<div class="reply-repeat">
            <p role="alert">该助理在 {preview.repeatAt.slice(11)} 已向这个号码发过相同内容。</p>
            <label><input type="checkbox" disabled={busy} checked={repeat}
              onChange={e=>setRepeat(e.currentTarget.checked)}/>我已核对聊天记录，仍需重复发送</label>
          </div>}
          <label><input type="checkbox" disabled={busy||previous&&!verified} checked={checked}
            onChange={e=>setChecked(e.currentTarget.checked)}/>我已核对发件账号、收件号码和内容</label>
          <small role="status">{previous?'不确定时请保留草稿，稍后再核对。':busy?'正在向平台提交，请勿重复操作。':'确认后，这条回复将发给对方。送达及已读状态以平台回执为准。'}</small>
        </>}
        <div class="form-actions">
          <button class="btn" disabled={busy} onClick={close}>{outcome?'返回会话':'保留草稿'}</button>
          {!outcome&&<button class="btn primary" disabled={busy||!checked||!!preview.repeatAt&&!repeat} onClick={()=>submit(verified,repeat)}>
            {!previous&&<Send/>}{previous?'登记结果':busy?'发送中…':'确认发送这一条'}
          </button>}
        </div>
      </>}
    </div>
  </Modal>
}
