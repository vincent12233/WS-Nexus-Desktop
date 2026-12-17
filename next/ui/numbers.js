// This parser only identifies fields. The registry service owns validation, matching and writes.
export const labels = {
  device: '手机位置', slot: '编号', phone: '手机号码', role: '所属角色', channel: '接码渠道', note: '备注'
}
const aliases = {
  设备: 'device', 设备名称: 'device', 手机: 'device', code: 'slot', 序号:'slot', 号码: 'phone', 手机号: 'phone',
  原始号码: 'phone', 标准号码: 'phone', 电话: 'phone', mobile: 'phone', tel: 'phone',
  电话号码:'phone', 联系电话:'phone', 设备编号:'slot', 手机编号:'slot', 设备位置:'device',
  角色: 'role', 渠道: 'channel', notes: 'note', 说明: 'note', 表格来源:'sheet'
}
const fields = Object.keys(labels)
for (const key of fields) aliases[labels[key]] = aliases[key] = key
const column = value => Object.hasOwn(aliases,value.toLowerCase()) ? aliases[value.toLowerCase()] : undefined
const heading = /^(?:多开手机|手机|设备)\s*[A-Z0-9一二三四五六七八九十]+号?[：:]?$/i
const excluded = /^(?:订单号|订单编号|订单号码|日期|金额|date|amount|order|order id)$/i
const phoneLike = text => /^\+?\d{7,15}$/.test(text.replace(/[\s()（）-]/g,''))
const slotColumns = ['slot','phone','role','channel','note']

function listRow(value, device) {
  const first = value.split(/\s+/,1)[0]
  if (heading.test(first)) {
    device=first.replace(/[：:]$/,'')
    value=value.slice(first.length).trim()
  }
  let phone = value.replace(/^(?:手机号码?|电话|号码|phone|tel)[：:\s]+/i,'')
  const labeled = phone !== value
  const roleInfo = phone.match(/\s([a-z\p{Script=Han}]\S*)(?:\s+(.+))?$/iu)
  if (roleInfo) phone = phone.slice(0,roleInfo.index).trim()
  // 不把 098 0001234 的首段当作编号。分区中支持 001 098 000 1234 和 A01 +91 …。
  const pair = !labeled && (device || roleInfo) && phone.match(/^([a-z\d]{1,5})\s+(.+)$/i)
  let slot=''
  if (!labeled && device && /^(?:0\d{1,4}|[a-z]\d{1,4})$/i.test(phone)) slot=phone
  if (pair && /\d/.test(pair[1]) && (/[a-z]/i.test(pair[1]) || pair[2].startsWith('+') ||
      /^00\d/.test(pair[1]) || phoneLike(pair[2]) && phone.replace(/\D/g,'').length>11)) slot=pair[1]
  return {device,slot,phone:phone.slice(slot.length).trim(),role:roleInfo?.[1],channel:roleInfo?.[2]}
}

export function decodeList(buffer) {
  const [a,b]=new Uint8Array(buffer,0,Math.min(2,buffer.byteLength))
  const encoding=a===255 && b===254?'utf-16le':a===254 && b===255?'utf-16be':'utf-8'
  try { return new TextDecoder(encoding,{fatal:true}).decode(buffer) }
  catch {
    if(encoding==='utf-8') {
      try { return new TextDecoder('gb18030',{fatal:true}).decode(buffer) } catch {}
    }
    throw Error('无法读取文字，请将文件另存为 UTF-8 后再导入。')
  }
}

function cellsOf(lines, start, separator) {
  if (!separator) return [[lines[start].trim()],start]
  const cells = []
  let quoted = false, cell = ''
  for (let line=start; line<lines.length; line++) {
    const raw=lines[line]
    for (let i=0; i<raw.length; i++) {
      const c=raw[i]
      if (c==='"' && quoted && raw[i+1]==='"') { cell+='"'; i++ }
      else if (c==='"' && (quoted || !cell.trim())) quoted=!quoted
      else if (!quoted && c===separator) { cells.push(cell.trim()); cell='' }
      else cell+=c
    }
    if (!quoted) {
      cells.push(cell.trim())
      return [cells,line]
    }
    cell+=' '
  }
  throw Error('第 '+(start+1)+' 行的引号没有闭合，请检查原文。')
}

export function parseNumbers(text) {
  const rows = []
  function add(line, data) {
    if (rows.length===10000) throw Error('一次最多导入 10000 条，请分批导入。')
    const row=data.sheet ? {line,sheet:data.sheet} : {line}
    for (const key of fields) row[key]=(data[key] || '').trim()
    rows.push(row)
  }
  let sections=[{start:0, device:''}], separator
  const lines=text.split(/\r\n?|\n/)
  for (let index=0;index<lines.length;index++) {
    const raw=lines[index]
    if (!raw.trim()) continue
    const line=index+1
    separator ||= ['\t',',','，',';'].find(s => raw.includes(s))
    let [cells,end]=cellsOf(lines,index,separator)
    index=end
    if (!separator) {
      const words=raw.trim().split(/\s+/)
      if (words.every(v=>heading.test(v))) cells=words
      else if (sections.length>1) {
        cells=raw.trim().split(/\s{2,}/)
        if (cells.length!==sections.length)
          throw Error('第 '+line+' 行的设备分区不明确，请用两个以上空格分隔各组，组内用一个空格。')
      }
    }
    const values=cells.filter(Boolean)
    if (!values.length) continue
    if (values.some(v=>excluded.test(v)) && !values.some(v=>column(v)==='phone') && !sections.some(s=>s.header))
      throw Error('第 '+line+' 行包含订单、日期或金额，未找到号码列，请检查表头。')
    // In the editable sheet even a lone note may look like a device heading.
    const flat=sections.length===1 && cells.length>=fields.length &&
      fields.every((field,i)=>sections[0].header?.[i]===field)
    if (!flat && values.every(v=>heading.test(v))) {
      sections=cells.flatMap((v,start)=>v?[{start,device:v.replace(/[：:]$/,'')}]:[])
      continue
    }
    for (const [i,section] of sections.entries()) {
      const part=cells.slice(section.start,sections[i+1]?.start)
      if (!part.some(Boolean)) continue
      const header=part.map(column)
      const repeated=flat ? fields.every((key,i)=>header[i]===key) : part.every((cell,i)=>!cell || header[i])
      if (header.includes('phone') && (!section.header || repeated)) {
        if (header.filter(k=>k==='phone').length>1) {
          // 旧导出可能同时含原始和标准号码，原文优先。
          if (part.includes('原始号码') && part.includes('标准号码') && header.filter(k=>k==='phone').length===2)
            header[part.indexOf('标准号码')]=undefined
          else throw Error('第 '+line+' 行有多个号码表头，请按设备分区。')
        }
        section.header=header
        continue
      }
      if (part.length===1 && !section.header) {
        const words=part[0].split(/\s+/)
        if (words.length>1 && words.every(phoneLike)) {
          for (const phone of words) add(line,{phone,device:section.device})
        } else add(line,listRow(part[0],section.device))
        continue
      }
      if (!section.header && part.filter(Boolean).every(phoneLike)) {
        for (const phone of part) if (phone) add(line,{phone,device:section.device})
        continue
      }
      const keys=section.header || (heading.test(part[0]) ? ['device',...slotColumns] :
        phoneLike(part[0]) ? ['phone','role','channel','note'] : slotColumns)
      const data={}
      keys.forEach((k,j)=>{ if (k && part[j]) data[k]=part[j].replace(/^'(?=['=+@\-0-9])/,'') })
      data.device ||= section.device
      add(line,data)
    }
  }
  return rows
}

const vFields = {device:'X-WS-DEVICE',slot:'X-WS-CODE',role:'X-WS-ROLE',channel:'X-WS-CHANNEL',note:'NOTE'}
export function readContacts(text) {
  const rows=[]
  let contact, phones
  for (const s of text.replace(/\r?\n[ \t]/g,'').split(/\r\n?|\n/)) {
    if (/^BEGIN:VCARD$/i.test(s)) { contact={}; phones=[]; continue }
    if (!contact) continue
    if (/^END:VCARD$/i.test(s)) {
      for (const phone of phones) rows.push({...contact,phone})
      contact=null
      continue
    }
    const colon=s.indexOf(':')
    if (colon<0) continue
    const key=s.slice(0,colon).split(';')[0].split('.').at(-1).toUpperCase()
    const value=s.slice(colon+1).replace(/\\([\\,;Nn])/g,(_,ch)=>/n/i.test(ch)?' ':ch)
    if (key==='TEL') phones.push(value.replace(/^tel:/i,''))
    for (const [field,name] of Object.entries(vFields)) if (key===name) contact[field]=value
  }
  if (contact) throw Error('通讯录记录不完整，请检查文件。')
  return rows
}

export function readJson(text) {
  const items=JSON.parse(text)
  if (!Array.isArray(items)) throw Error('请使用号码或登记记录组成的 JSON 数组。')
  return items.map(item=>{
    if (typeof item==='string') return {phone:item}
    if (!item || Array.isArray(item) || typeof item!=='object') throw Error('JSON 中请用字符串保存号码。')
    const row={}
    const phones=Object.keys(item).filter(k=>column(k)==='phone' && item[k]!=null)
    if(phones.length>1 && !(phones.length===2 && phones.includes('原始号码') && phones.includes('标准号码')))
      throw Error('JSON 记录中有多个号码字段，请先核对。')
    for (const [k,v] of Object.entries(item)) {
      const key=column(k)
      if (!key || v==null || k==='标准号码' && phones.includes('原始号码')) continue
      if (!['string','number'].includes(typeof v) || typeof v==='number' && !Number.isSafeInteger(v))
        throw Error('请检查 JSON 字段，长号码请使用字符串保存。')
      row[key]=String(v)
    }
    return row
  })
}

export function formatRows(rows, format, preview=false, extra={}) {
  if (format==='json') return JSON.stringify(rows.map(r=>Object.fromEntries(fields.map(k=>[k,r[k] || '']))),null,2)
  if (format==='vcf') {
    const escape=v=>v.replace(/[\\,;]/g,'\\$&')
    return rows.map(r=>[
      'BEGIN:VCARD','VERSION:3.0','FN:'+escape(r.phone),'TEL;TYPE=CELL:'+escape(r.phone),
      ...Object.entries(vFields).filter(([k])=>r[k]).map(([k,v])=>v+':'+escape(r[k])),'END:VCARD',''
    ].join('\r\n')).join('')
  }
  const sep=format==='csv'?',':'\t'
  const quote=value=>{
    const v=String(value??'').replace(/[\r\n\t]+/g,' ')
    // 预览也会经过表格的单引号还原，保护文本本身已有的单引号。
    const safe = preview ? v.replace(/^'(?=['=+@\-0-9])/,"''") : /^[=+@'\-]/.test(v.trimStart()) ? "'"+v : v
    if (preview && !safe.includes('"')) return safe
    return '"'+safe.replaceAll('"','""')+'"'
  }
  const headers={...labels,...extra}
  const keys=Object.keys(headers)
  return [Object.values(headers).join(sep), ...rows.map(r=>keys.map(k=>quote(r[k])).join(sep))].join('\n')
}
