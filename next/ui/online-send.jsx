import { useLayoutEffect, useRef, useState } from 'preact/hooks'
import { FileUp, Send } from './icons.js'
import { Modal } from './modules.jsx'
import { call } from './api.js'

// Only the explicit confirmation issues send.start. A poll can never submit another message.
async function begin({proof,preview},verified) {
  const args={...proof,operation:preview.operation,confirm:true}
  if(preview.unconfirmedAt)return call('send.resolve',{...args,verified})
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
  async function submit(item) {
    const {threadId,account,customerId}=item.proof
    const name=item.proof.waiting?'待关联号码 · 尾号 '+item.proof.phone.slice(-4):item.preview.name
    const start=await begin(item)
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
  const {proof,preview,sender,reason,outcome}=item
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
          <dt>发件人</dt><dd>助理 {preview.account} <bdi>{sender}</bdi></dd>
          <dt>收件人</dt><dd><strong>{preview.name}</strong> <bdi>{preview.phone}</bdi></dd>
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
          <label><input type="checkbox" disabled={busy||previous&&!verified} checked={checked}
            onChange={e=>setChecked(e.currentTarget.checked)}/>我已核对发件账号、收件号码和内容</label>
          <small role="status">{previous?'不确定时请保留草稿，稍后再核对。':busy?'正在向平台提交，请勿重复操作。':'确认后，这条回复将发给对方。送达及已读状态以平台回执为准。'}</small>
        </>}
        <div class="form-actions">
          <button class="btn" disabled={busy} onClick={close}>{outcome?'返回会话':'保留草稿'}</button>
          {!outcome&&<button class="btn primary" disabled={busy||!checked} onClick={()=>submit(verified)}>
            {!previous&&<Send/>}{previous?'登记结果':busy?'发送中…':'确认发送这一条'}
          </button>}
        </div>
      </>}
    </div>
  </Modal>
}
