import { useState } from 'preact/hooks'
import { call } from './api.js'

const fields = {name:'客户姓名', phone:'客户手机号', group:'来源群组', job:'职业', city:'所在城市', years:'投资年限'}

export function CustomerForm({contact, startChat, go, accounts=[]}) {
  const [error, setError] = useState('')
  const [duplicate, setDuplicate] = useState(0)
  const [saving, setSaving] = useState(false)
  const [created, setCreated] = useState(0)
  const choices=[...new Set(['A','B','C',contact.account,
    ...accounts.filter(x=>x.name.startsWith('助理 ')).map(x=>x.name.slice(3))].filter(Boolean))]
  async function submit(e) {
    e.preventDefault()
    if (saving) return
    const {account,group,...values} = Object.fromEntries(new FormData(e.currentTarget))
    if (values.phone===contact.phone) delete values.phone
    setSaving(true)
    setError('')
    try {
      const {id, duplicate} = created ? {id:created} : await call('customers.save',{
        ...values, group_name:group, id:contact.id, version:contact.version
      })
      if (duplicate) { setDuplicate(duplicate); return }
      setCreated(id)
      await startChat(id,account)
    } catch (e) {
      setError(e.message)
    } finally { setSaving(false) }
  }
  return <form class="customer-form" onSubmit={submit} autoComplete="off" onInput={()=>setDuplicate(0)}>
    {Object.entries(fields).map(([name,label])=>
      <label key={name}>{label}
        <input name={name} defaultValue={contact[name]||''} autoFocus={name==='name'} readOnly={!!created}
          required={name==='name'} placeholder={name==='name'?'请输入姓名':'选填'}/>
      </label>)}
    <label>所属会话
      <select name="account" value={contact.account||'A'}>
        {choices.map(id=>
          <option key={id} value={id}>助理 {id}</option>)}
      </select>
    </label>
    <p>同一客户共用档案，每个助理的会话和草稿单独保存。</p>
    {!!duplicate && <button type="button" class="btn" onClick={()=>go('customers',{customerId:duplicate})}>号码已登记，查看客户 #{duplicate}</button>}
    {error && <p role="alert" class="attention">{error}</p>}
    <button class="btn primary" disabled={saving}>{saving?'正在保存…':created?'档案已保存，打开会话':'保存并打开会话'}</button>
  </form>
}
