import { sha256 } from '@noble/hashes/sha2.js'
import { bytesToHex } from '@noble/hashes/utils.js'

// A TXT export has no device IDs, time zone or verified identities. Keep its wall time
// and require the operator to assign the two speakers before creating import rows.
const cleanHeader=s=>s.replace(/[\u200e\u200f\u202a-\u202e\u2066-\u2069\u061c\ufeff]/g,'').trim()
const digits=s=>s.replace(/[०-९٠-٩۰-۹０-９]/g,c=>String(c.charCodeAt(0)-(c<='٩'?0x660:c<='۹'?0x6f0:c<='९'?0x966:0xff10)))
const pad=n=>String(n).padStart(2,'0')
const dayParts=/^(\d{1,4})[.\/年-](\d{1,2})[.\/月-](\d{1,4})日?(?:[,，،]\s*|\s+)(.*)$/
const dateLike=/^\d{1,4}[.\/年-]\d{1,2}[.\/月-]\d{1,4}/
const groupNotice=/\bgroup\b|added you|you were added| joined (?:using|via)| (?:added|removed) \S| left$|群组|群組|群聊|创建.*群|建立.*群|添加了|加入.*群|邀请链接|邀請連結|ग्रुप|समूह|\bgrupo\b|\bgroupe\b|\bgruppe\b|مجموعة/iu
const systemNotice=/^(?:messages (?:and calls )?(?:in this chat )?are end.to.end encrypted|security code (?:with|for)|your security code|you (?:blocked|unblocked) this contact|(?:消息|訊息).*端[到對]端加密|你已屏蔽|los mensajes y las llamadas|as mensagens e (?:as )?chamadas)/iu
const placeholder=/^(?:you deleted this message|this message was deleted|(?:missed )?(?:voice|video) call|此(?:消息|訊息)已被?(?:刪除|删除)|你已(?:删除这条消息|刪除這則訊息)|未接[听聽]的?(?:语音|视频|語音|視訊)通[话話]|यह मैसेज हटा दिया गया(?: है)?)[.。।]?$/iu
const mediaNotice=/^(?:<(?:attached|附件)[:：].*>|\S.*\((?:file attached|文件已附加)\)|<?(?:(?:media|image|audio|video|document|sticker|gif|contact card|voice message) omitted|omitted (?:image|video|audio)|(?:已省略|已忽略|未包括|省略了|略去|未包含)(?:媒体|媒體|图像|圖片)(?:文件|檔案)?|(?:媒体|媒體)(?:文件|檔案)?(?:已)?(?:省略|忽略|略去)|मीडिया (?:हटाया गया|छोड़ा गया)|multimedia omitido|archivo omitido|mídia oculta|médias? omis|medien weggelassen)>?)$/iu

function date(year,month,day) {
  if(month<1||month>12||day<1||day>new Date(Date.UTC(year,month,0)).getUTCDate())return ''
  return year+'-'+pad(month)+'-'+pad(day)
}

function timestamp(input,line) {
  const parts=dayParts.exec(input)
  const clock=parts?.[4].replace(/[\s.]/g,'').toLowerCase().match(/^(\D*?)(\d{1,2}):(\d\d)(?::(\d\d))?(\D*)$/)
  const bad=()=>{throw new Error('第 '+line+' 行的日期或时间无效，请核对原始导出文件。')}
  if(!clock||clock[1]&&clock[5]||+clock[3]>59||+clock[4]>59)bad()
  let hour=+clock[2]
  const period=clock[1]||clock[5]
  if(period) {
    if(hour<1||hour>12||!/^(am|pm|上午|下午|ص|م|पूर्वाह्न|अपराह्न)$/.test(period))bad()
    hour=hour%12+(/^(pm|下午|م|अपराह्न)$/.test(period)?12:0)
  } else if(hour>23)bad()
  const time=' '+pad(hour)+':'+clock[3]+(clock[4]?':'+clock[4]:'')
  const [,a,b,c]=parts
  const iso=a.length===4
  const year=iso?+a:c.length===2?2000+Number(c):c.length===4?+c:0
  const dmy=date(year,+b,iso?+c:+a)
  const mdy=iso?dmy:date(year,+a,+b)
  if(year<2000||!dmy&&!mdy)bad()
  return {dmy,mdy,time,original:parts.slice(1,4).join('/')}
}

export async function parseChatExport(text,{group=false}={}) {
  if(!text.trim()||text.includes('\0'))throw new Error('请选择 WhatsApp 导出的聊天文本文件。')
  const names=new Set(), rows=[]
  let current,system=0,media=0,dmy=true,mdy=true,sample
  function finish() {
    if(!current)return
    const message=current
    current=null
    // A media marker can be followed by a multi-line caption from the same sender.
    const [first]=message.body.split('\n',1)
    if(mediaNotice.test(first.trim())) {
      media++
      message.body=message.body.slice(first.length+1)
      if(!message.body.trim())return
    } else if(!message.body.trim()||placeholder.test(message.body.trim())){system++;return}
    if(message.body.length>16000)throw new Error('第 '+message.line+' 行的单条消息超过 16,000 字，请拆分后重试。')
    rows.push(message)
  }
  const lines=text.replace(/\r\n?/g,'\n').split('\n')
  if(lines.at(-1)==='')lines.pop()
  for(const [index,raw] of lines.entries()) {
    if(index&&index%500===0)await new Promise(resolve=>setTimeout(resolve,0))
    const line=raw.replace(/^[\u200e\u200f\ufeff\u061c]+/,'')
    const head=line.trimStart().match(/^(?:\[([^\]]{6,64})\]\s*(?:[-–]\s+)?|(.{6,64}?)\s+[-–]\s+)(.*)$/u)
    const prefix=head&&digits(cleanHeader(head[1]||head[2]))
    if(!head||!dateLike.test(prefix)) {
      const start=digits(cleanHeader(line.slice(0,64))).replace(/^\[/,'')
      if(dateLike.test(start)&&/\d{1,2}:\d{2}/.test(start))
        throw new Error('第 '+(index+1)+' 行像一条新消息，但格式不完整。请使用未经编辑的导出文件。')
      if(!group&&!index&&groupNotice.test(line))throw new Error('发现群组提示，请选择单独的私聊文件。')
      if(current)current.body+='\n'+raw
      continue
    }
    finish()
    const stamp=timestamp(prefix,index+1)
    dmy=dmy&&!!stamp.dmy
    mdy=mdy&&!!stamp.mdy
    if(!dmy&&!mdy)throw new Error('日期顺序前后不一致，请一次只选择一个原始文件。')
    if(stamp.dmy!==stamp.mdy&&!sample)sample=stamp
    const content=head[3].replace(/^[\u200e\u200f\u061c]+/,'')
    if(systemNotice.test(content)){system++;continue}
    const speaker=content.match(/^([^:：]{1,120})[:：][ \t]?([\s\S]*)$/u)
    if(!group&&groupNotice.test(speaker?speaker[1]:content))
      throw new Error('发现群组提示。只接受两个人的私聊，请选择单独的私聊文件。')
    if(!speaker){system++;continue}
    const author=cleanHeader(speaker[1])
    if(!author)throw new Error('第 '+(index+1)+' 行无法识别发言人。')
    names.add(author)
    if(!group&&names.size>2)throw new Error('发现第三位发言人，无法确认是一对一私聊，未导入。')
    const body=speaker[2].replace(/^[\u200e\u200f\u061c]+/,'')
    current={...stamp,author,body,line:index+1}
  }
  finish()
  if(!rows.length)throw new Error('没有识别到可导入的聊天文字。已跳过系统项 '+system+' 条、媒体 '+media+' 条。')
  if(!group&&names.size!==2)throw new Error('未识别到双方发言人，请选择含双方消息的私聊文件。')
  if(group) {
    if(rows.length>5000)throw new Error('一次最多导入 5,000 条群聊文字，请分段导入。')
    names.clear()
    for(const row of rows)names.add(row.author)
    if(names.size<3)throw new Error('请选至少三位发言人的群聊文字。两人私聊请使用私聊导入。')
  }
  if(rows.length>30000)throw new Error('超过 30,000 条聊天文字，请分段导入。')
  return {rows,speakers:[...names],system,media,order:dmy&&mdy&&sample?'':dmy?'dmy':'mdy',sample}
}

export async function readChatExport(file,options) {
  if(!/\.txt$/i.test(file.name)||file.size>2*1024*1024)
    throw new Error('请选择 2 MiB 以内的 TXT 聊天文件。如有压缩包，请先解压。')
  const bytes=new Uint8Array(await file.arrayBuffer())
  const encoding=bytes[0]===255&&bytes[1]===254?'utf-16le':bytes[0]===254&&bytes[1]===255?'utf-16be':'utf-8'
  let content
  try {content=new TextDecoder(encoding,{fatal:true}).decode(bytes)}
  catch {throw new Error('无法读取文字，请重新选择未经转换的聊天导出文件。')}
  const chat=await parseChatExport(content,options)
  if(options?.group)chat.source=bytesToHex(sha256(bytes))
  return chat
}

export function phoneOf(name) {
  const phone=digits(name).replace(/[\s().-]/g,'')
  return /^\+?\d{6,15}$/.test(phone)?phone:''
}

export async function chatRows(chat,customer,phone,order) {
  if(!chat.speakers.includes(customer))throw new Error('请指定文件中的客户，另一位将作为助理。')
  if(!phoneOf(phone))throw new Error('请填写 6 至 15 位客户号码，保留区号和前导零。')
  if(phoneOf(customer)&&phoneOf(customer)!==phoneOf(phone))
    throw new Error('所选发言人的号码与对方号码不一致，请重新核对。')
  if(!['dmy','mdy'].includes(order)||chat.order&&chat.order!==order)throw new Error('请先按原文件确认日、月顺序。')
  if(chat.speakers.some(name=>name!==customer&&phoneOf(name)===phoneOf(phone)))
    throw new Error('对方号码与助理发言人相同，请检查双方身份。')
  const encoder=new TextEncoder(),counts=new Map(),rows=[]
  for(const m of chat.rows) {
    const stamp=m[order]+m.time
    // Reinterpreting an ambiguous date or reversing a speaker on re-import must
    // trigger a conflict on the same source ID, never create a second message.
    const day=m.dmy&&m.mdy&&m.dmy!==m.mdy?[m.dmy,m.mdy]:m[order]
    const hash=bytesToHex(sha256(encoder.encode(JSON.stringify([day,m.time,m.author,m.body]))))
    const repeat=1+(counts.get(hash)||0)
    counts.set(hash,repeat)
    rows.push({stamp,external:'txt:'+hash+':'+repeat,body:m.body,direction:m.author===customer?'来信':'回复'})
    if(rows.length%500===0)await new Promise(resolve=>setTimeout(resolve,0))
  }
  return rows
}
