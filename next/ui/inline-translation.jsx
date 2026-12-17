import { useEffect, useState } from 'preact/hooks'
import { call } from './api.js'
import { Modal } from './modules.jsx'
import { Copy, Languages } from './icons.js'

const translate=args=>call('assistant.inlineTranslation',args)
const scope=({threadId,id,account})=>({threadId,customerId:id,account})

export async function copyTranslation(value,notify) {
  try {await navigator.clipboard.writeText(value);notify('已复制译文')}
  catch {notify('无法访问剪贴板，请选中译文复制。')}
}

export function useTranslationTasks(contact,enabled,revision,notify){
  const [items,setItems]=useState({})
  useEffect(()=>{
    if(!enabled){setItems({});return}
    let active=true
    translate({...scope(contact),op:'states'}).then(rows=>{
      if(active)setItems(Object.fromEntries(rows.map(row=>[row.messageId,row])))
    }).catch(e=>{if(active){setItems({});notify(e.message)}})
    return ()=>{active=false}
  },[enabled,revision,contact.threadId,contact.account])
  return items
}

export function InlineTranslation({item,close,saved,go,notify}) {
  const {contact,messageId=0,latest=false,original,file,task}=item
  const {threadId,account}=contact
  const args={...scope(contact),messageId,latest}
  const [source,setSource]=useState(null)
  const [text,setText]=useState('')
  const [error,setError]=useState('')
  const [busy,setBusy]=useState(false)
  const [reload,read]=useState(0)
  const [job,setJob]=useState(task)
  const draft=!messageId
  const clear=!!source?.translation&&!text.trim()
  useEffect(()=>{
    let active=true
    setError('')
    translate(args).then(async data=>{
      if(!active)return
      if(original!=null&&(data.text!==original||draft&&data.file!==file))
        throw Error('原文或附件已有修改，请返回会话重新核对。')
      setSource(data);setText(data.translation||data.suggestion||'')
      if(latest&&data.model){
        const rows=await translate({...args,op:'states'})
        if(active)setJob(rows.find(row=>row.messageId===messageId))
      }
    }).catch(e=>{if(active)setError(e.message)})
    return ()=>{active=false}
  },[reload])
  function assistant(requestId){
    close()
    go('assistant',{mode:'翻译',threadId,messageId,requestId,draft:draft?source.text:''})
  }
  async function act(retry=false){
    setError('');setBusy(true)
    try{
      if(retry){
        await call('assistant.replyFile',{threadId,id:job.id,expected:job.revision,op:'retry'})
        assistant(job.id)
        notify('已更新请求凭证，请重新核对后处理。')
      }else{
        const {value}=await translate({...args,op:clear?'clear':'save',token:source.token,value:text})
        saved({threadId,messageId,value})
      }
    }catch(e){setError(e.message)}finally{setBusy(false)}
  }
  const failed=job?.status==='处理失败'
  return <Modal title={draft?'翻译草稿':latest?'翻译最新消息':'翻译原文'} close={()=>!busy&&close()}>
    <div class="as-form chat-translation">
      <strong>{contact.name} · 助理 {account}</strong>
      {source?<><small>{draft?'当前回复草稿':source.outgoing?'助理回复':'客户来信'} · 默认译为{source.language}</small>
        <div class="as-preview">{source.text}</div>
        {job&&<section class="chat-translation-task">
          <strong>#{job.id} · {job.model} · {job.status}</strong>
          {failed&&<p>{job.error}。重新准备会作废旧凭证，需再次确认调用或导出。</p>}
          <button class="link" disabled={busy} onClick={()=>failed?act(true):assistant(job.id)}>{failed?'重新准备请求':'打开翻译请求'}</button>
        </section>}
        <label class="field">译文<textarea aria-label="译文" rows={4} maxLength={16000} value={text}
          placeholder="手工填写译文，或选择模型与语言" onInput={e=>setText(e.currentTarget.value)}/></label>
        {source.suggestion&&text===source.suggestion&&!source.translation&&<small>已带入本会话相同方向、相同原文的唯一译文，请核对。</small>}
        <div class="toolbar">
          <button class="link" onClick={()=>assistant()} disabled={busy}><Languages/>选择模型与语言</button>
          <button class="link" disabled={!text.trim()} onClick={()=>copyTranslation(text,notify)}><Copy/>复制译文</button>
        </div>
        <small>{clear?'移除译文会保留原文。':draft?'仅替换草稿文字，保留附件。编辑前可恢复原稿。':'保存后在原文下显示译文。'}不会自动发送。</small>
        <div class="form-actions">
          <button class="btn" disabled={busy} onClick={close}>取消</button>
          <button class={clear?'btn':'btn primary'} disabled={busy||!clear&&(!text.trim()||text.trim()===(draft?source.text:source.translation))}
            onClick={()=>act()}>{clear?'确认移除译文':draft?'替换草稿':source.translation?'保存修订':'保存译文'}</button>
        </div>
      </>:!error&&<p role="status">正在核对原文…</p>}
      {error&&<p role="alert">{error} {!source&&<button class="link" onClick={()=>read(reload+1)}>重试</button>}</p>}
    </div>
  </Modal>
}
