import { parseChatExport, chatRows } from './chat-export.js'
import { parseNumbers } from './numbers.js'

const encoder=new TextEncoder()
const signature=encoder.encode('WSN1')
const maxBytes=8*1024*1024
async function key(password,salt) {
  if(!globalThis.crypto?.subtle)throw Error('当前浏览器不支持本地加密，请使用 Chrome 打开安全链接。')
  if(typeof password!=='string'||password.trim().length<10||password.length>128)throw Error('请设置 10 至 128 位文件密码。')
  const base=await crypto.subtle.importKey('raw',encoder.encode(password),'PBKDF2',false,['deriveKey'])
  return crypto.subtle.deriveKey({name:'PBKDF2',salt,iterations:600000,hash:'SHA-256'},base,
    {name:'AES-GCM',length:256},false,['encrypt','decrypt'])
}

export async function sealFile(data,password) {
  const body=encoder.encode(JSON.stringify(data))
  if(body.length>maxBytes)throw Error('文件过大，请分批保存。')
  const salt=crypto.getRandomValues(new Uint8Array(16))
  const iv=crypto.getRandomValues(new Uint8Array(12))
  const sealed=await crypto.subtle.encrypt({name:'AES-GCM',iv,additionalData:signature},await key(password,salt),body)
  return new Blob([signature,salt,iv,sealed],{type:'application/octet-stream'})
}

export async function openFile(file,password,kind) {
  if(file.size<49||file.size>maxBytes+48)throw Error('请选择 WS Nexus 手机端生成的加密文件。')
  const bytes=new Uint8Array(await file.arrayBuffer())
  if(!signature.every((b,i)=>b===bytes[i]))throw Error('手机文件的格式不正确。')
  const secret=await key(password,bytes.subarray(4,20))
  let data
  try {
    const body=await crypto.subtle.decrypt({name:'AES-GCM',iv:bytes.subarray(20,32),additionalData:signature},secret,bytes.subarray(32))
    data=JSON.parse(new TextDecoder('utf-8',{fatal:true}).decode(body))
  }catch{throw Error('密码不正确或文件已损坏，未读取任何记录。')}
  if(!data||!['numbers','chat'].includes(data.kind)||typeof data.text!=='string')throw Error('文件内容不受支持。')
  if(kind&&kind!==data.kind)throw Error(data.kind==='numbers'?'这是号码文件，请在手机号登记中打开。':'这是私聊文件，请在智能补档中打开。')
  if(data.kind==='numbers'){
    if(!parseNumbers(data.text).length)throw Error('未找到登记号码。')
    return {kind:'numbers',text:data.text}
  }
  const {text,peer,phone,order}=data
  const chat=await parseChatExport(text)
  if(typeof phone!=='string')throw Error('请核对文件中的号码。')
  await chatRows(chat,peer,phone,order)
  return {kind:'chat',text,chat,peer,phone,order}
}
