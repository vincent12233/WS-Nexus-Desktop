// Read only the fields needed for a local comparison. Never fetch linked cards or photos.
function valueOf(params,value) {
  if(/;encoding=quoted-printable\b/i.test(params)){
    const charset=/;charset=([^;]+)/i.exec(params)?.[1].replaceAll('"','')||'utf-8'
    try {
      value=value.replace(/(?:=[\da-f]{2})+/gi,part=>new TextDecoder(charset,{fatal:true}).decode(
        Uint8Array.from(part.slice(1).split('='),n=>parseInt(n,16))))
    }catch{throw Error('名片编码无法读取，请重新导出 UTF-8 格式的通讯录。')}
  }
  return value.replace(/\\([nN,;\\])/g,(_,ch)=>/[nN]/.test(ch)?' ':ch).trim()
}

function normalize(raw) {
  const number=raw.replace(/^tel:/i,'').replace(/[\s().-]/g,'')
  return /^\+?\d{6,15}$/.test(number)?number:''
}

export function parseVcard(text,registration=false) {
  const fields={'x-ws-device':'device','x-ws-code':'slot','x-ws-role':'role','x-ws-channel':'channel',note:'note'}
  const rows=[],counts=new Map()
  const lines=text.replace(/^\ufeff/,'').replace(/\r\n?/g,'\n').replace(/\n[ \t]/g,'').split('\n')
  let cards=0,card
  for(let i=0;i<lines.length;i++){
    const line=lines[i]
    if(/^BEGIN:VCARD\s*$/i.test(line)){
      if(card)throw Error('名片边界不完整，请重新导出通讯录。')
      card={numbers:[],registration:{}}
      continue
    }
    if(!card)continue
    if(/^END:VCARD\s*$/i.test(line)){
      cards++
      if(!card.numbers.length)card.numbers.push('')
      for(const raw of card.numbers){
        if(rows.length>=10000)throw Error('最多核对 10,000 条号码，请分开导出。')
        const phone=normalize(raw)
        if(phone)counts.set(phone,(counts.get(phone)||0)+1)
        const row={card:cards,name:card.fn||card.n||card.org||'未命名',uid:card.uid||'',raw,phone}
        if(registration)row.registration=card.registration
        rows.push(row)
      }
      card=null
      continue
    }
    const parts=/^(?:[\w-]+\.)?(fn|n|tel|uid|org|note|x-ws-device|x-ws-code|x-ws-role|x-ws-channel)(;[^:]*)?:(.*)$/i.exec(line)
    if(!parts)continue
    const key=parts[1].toLowerCase(),params=parts[2]||''
    if(fields[key]&&!registration)continue
    let value=parts[3]
    if(/;encoding=quoted-printable\b/i.test(params)){
      while(value.endsWith('=')&&i+1<lines.length)value=value.slice(0,-1)+lines[++i]
    }
    value=valueOf(params,key==='n'||key==='org'?value.replaceAll(';',' '):value)
    if(fields[key]){
      if(value.length>(key==='note'?2000:120))throw Error('名片中的登记内容过长，请先整理后再导入。')
      card.registration[fields[key]]=value
      continue
    }
    if(value.length>512)throw Error('名片中有过长的姓名、号码或标识，请先核对文件。')
    if(key==='tel'){
      if(card.numbers.length+rows.length>=10000)throw Error('最多核对 10,000 条号码，请分开导出。')
      card.numbers.push(value)
    }else if(!card[key])card[key]=value
  }
  if(card||!cards)throw Error('未识别到完整名片，请使用通讯录导出的 VCF 文件。')
  for(const row of rows)row.count=counts.get(row.phone)||0
  return {cards,rows}
}

export async function readVcard(file,registration=false) {
  if(!/\.(vcf|vcard)$/i.test(file.name)||file.size>4*1024*1024)
    throw Error('请选择 4 MiB 以内的 VCF 通讯录文件。')
  const bytes=new Uint8Array(await file.arrayBuffer())
  const encoding=bytes[0]===255&&bytes[1]===254?'utf-16le':bytes[0]===254&&bytes[1]===255?'utf-16be':'utf-8'
  let text
  try { text=new TextDecoder(encoding,{fatal:true}).decode(bytes) }
  catch { throw Error('文件编码无法读取，请重新导出 UTF-8 格式的通讯录。') }
  return parseVcard(text,registration)
}
