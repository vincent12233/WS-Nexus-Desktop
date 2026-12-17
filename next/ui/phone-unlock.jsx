import { useState } from 'preact/hooks'
import { openFile } from './phone-file.js'

export function PhoneUnlock({file,kind,close,receive}) {
  const [error,warn]=useState('')
  const [busy,wait]=useState(false)
  async function unlock(event) {
    event.preventDefault()
    const input=event.currentTarget.elements.namedItem('password')
    const password=input.value
    input.value=''
    wait(true);warn('')
    try {
      const result=await openFile(file,password,kind)
      if(!input.isConnected)return
      receive(result)
      close()
    }catch(e){warn(e.message)}
    finally {wait(false)}
  }
  return <form class="as-form" onSubmit={unlock} autoComplete="off">
    <label class="field">手机文件密码<input type="password" name="password" required disabled={busy}
      autoComplete="off" maxLength={128} placeholder="输入保存文件时设置的密码"/></label>
    {error&&<p role="alert">{error}</p>}
    <div class="form-actions">
      <button type="button" class="btn" onClick={close} disabled={busy}>取消</button>
      <button type="submit" class="btn primary" disabled={busy}>{busy?'正在本机解密…':'解锁文件'}</button>
    </div>
  </form>
}
