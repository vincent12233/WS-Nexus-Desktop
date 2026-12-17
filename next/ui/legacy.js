// Signatures of the desktop export tables. A summary total is never a deposit.
export function legacyTable(labels) {
  const has=(...names)=>names.every(name=>labels.includes(name))
  if(has('台账','业务编号','登记日期','业务内容')) return 'WS 台账'
  if(has('客户','号码','跟进时间','方式','结果与备注','下次跟进日期')) return '知客回访'
  if(has('买入日期','卖出日期','产品/代码')) return '知客跟票'
  if(has('报名时间','客户','号码','来源','状态')) return '知客报名'
  if(has('入金日期','入金金额','助理','群编号','状态')) return '知客入金'
  if(has('跟票','入金','入金金额')&&(labels.includes('客户姓名')||has('原始号码','标准号码'))) return '知客客户'
  if(has('VIP编号','号码','来源渠道','渠道','登记日期')) return '知客 VIP'
  if(has('客户','号码','数据归属','来源渠道','计划日期','跟进内容')) return '知客清单'
  if(has('原始号码','标准号码','是否股民 / 投资年限')) return 'WS 主档'
  return ''
}
export const profileTables=['知客客户','知客 VIP','知客清单','WS 主档']
const phoneKey=value=>value?.replace(/[ ().-]/g,'')

// Some Zhike batches export an ISO timestamp. Keep its written day and retain the exact value.
function keepDay(r,key,label) {
  const text=r[key]
  if(!/^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:\d{2})?$/.test(text))return
  r.note=[r.note,label+' '+text].filter(Boolean).join('\n')
  r[key]=text.slice(0,10)
}

export function transferPhone(r,table) {
  const raw=phoneKey(r.rawPhone),standard=phoneKey(r.standardPhone||r.phone)
  if(r.phone&&r.standardPhone&&phoneKey(r.phone)!==standard)return '手机号与标准号码不一致，请核对号码和区号。'
  if(raw&&standard&&raw!==standard) {
    // Zhike removes India's country code from its 10-digit matching key.
    if(!table.startsWith('知客')||!/^\+?91\d{10}$/.test(raw)||raw.slice(-10)!==standard)
      return '原始号码与标准号码不一致，请核对号码和区号。'
  }
  r.phone=r.rawPhone||r.standardPhone||r.phone
  return ''
}

export function legacyProfile(r,table) {
  if(r.investment) {
    const parts=r.investment.match(/^(是|否|未知)(?:\s*·\s*(?:(\d+)\s*年|年限未知))?$/)
    if(!parts) return '股民与投资年限格式无法识别，请核对原表。'
    r.investor=parts[1]==='未知'?'不确定':parts[1]
    if(parts[2])r.years=parts[2]
  }
  if(table.startsWith('知客')) {
    keepDay(r,'created_day','原登记时间')
    if(r.vip_code)r.vip='是'
    if(r.legacyFollow)r.note=[r.note,'原表最后跟进 '+r.legacyFollow].filter(Boolean).join('\n')
    if(r.legacySource)r.note=[r.note,'原表数据归属 '+r.legacySource].filter(Boolean).join('\n')
    r.kind='客户'
  }
  return ''
}

export function legacyEntry(r,table,activity) {
  const memo=(...text)=>{r.note=[r.note,...text.filter(Boolean)].filter(Boolean).join('\n')}
  if(!r.phone)return '旧表缺少号码，无法确认所属客户。'
  if(table==='知客回访') {
    r.kind='跟进'
    if(!r.result||r.result==='—')return '缺少实际跟进结果。'
    // Method is a historical label, never the code of a local sending account.
    const original=r.day?.match(/^(\d{4}-\d\d-\d\d[T ]\d\d:\d\d:\d\d)(?:\.\d+)?(?:Z|[+-]\d\d:\d\d)?$/)
    r.result=[r.result,r.method&&'方式 '+r.method,r.nextDay&&'原计划 '+r.nextDay,
      original&&original[1]!==r.day&&'原时间 '+r.day].filter(Boolean).join('\n')
    if(original)r.day=original[1]
    return ''
  }
  if(table==='WS 台账') {
    if(!r.reference||!r.kind)return '旧表缺少台账或业务编号，请核对原表。'
    if(r.kind==='入金') {
      if(r.proofName)memo('原凭证文件名 '+r.proofName+'（未导入附件）')
      if(r.confirmed)memo('原表核实金额 '+r.currency+' '+r.confirmed+'（待复核）')
      if(r.status==='已核实'){memo('原状态 已核实');r.status='待核实'}
      if(r.difference)memo('原差异原因 '+r.difference)
    }
    return ''
  }
  r.kind=table.slice(2)
  keepDay(r,'day','原业务时间')
  if(r.group&&r.group!=='—')memo('原群编号 '+r.group)
  if(r.status)memo('原状态 '+r.status)
  if(r.kind==='报名') {
    if(r.status!=='已报名')return '仅客户自述或状态不明，不能建立报名单。'
    r.title=activity
    r.status='待确认'
  } else if(r.kind==='入金') {
    if(!['已确认','待确认'].includes(r.status))return '入金来源待核对，请逐条确认原记录。'
    r.status='待核实'
  } else {
    if(r.status!=='已确认')return '跟票尚未确认，请先核实原记录。'
    if(!r.title||r.title==='—')return '缺少产品或代码。'
    if(!r.buyDay&&!r.sellDay)return '缺少买入或卖出日期。'
    r.status='跟进中'
  }
  return ''
}

// WS repeats the entire profile on every ledger line. Compare populated fields
// before combining them, so the choice of file order never decides ownership.
export function mergeLegacy(profiles,entries,fields) {
  const people=new Map(),localKeys=new Map()
  const where=r=>r.sheet+' 第 '+r.line+' 行'
  const conflict=(a,b,field)=>{throw Error(where(a)+' 与 '+where(b)+' 的'+field+'不一致，请先核对原表。')}
  for(const r of profiles) {
    const key=phoneKey(r.phone)
    if(!key||!r.name)throw Error(where(r)+' 缺少姓名或号码，无法合并主档。')
    const standard=phoneKey(r.standardPhone)
    if(r.zhike&&standard&&key!==standard) {
      const other=localKeys.get(standard)
      if(other&&phoneKey(other.phone)!==key)conflict(other,r,'标准号码对应的原始号码')
      localKeys.set(standard,r)
    }
    for(const k of ['hot','vip']) {
      if(['是','true','1'].includes(r[k]))r[k]='1'
      if(['否','false','0'].includes(r[k]))r[k]='0'
    }
    const old=people.get(key)
    if(!old){people.set(key,r);continue}
    for(const k of Object.keys(fields)) {
      if(k==='phone'||k==='kind'||!r[k]||r[k]===old[k])continue
      if(!old[k])old[k]=r[k]
      else if(k==='note')old.note=[...new Set((old.note+'\n'+r.note).split('\n'))].join('\n')
      else conflict(old,r,'同号客户'+fields[k])
    }
  }
  for(const [key,r] of localKeys)if(people.has(key))conflict(people.get(key),r,'号码区号')
  for(const r of people.values())if(r.legacySource&&!r.channel)r.channel=r.legacySource
  for(const r of entries) {
    if(r.skip)continue
    const key=phoneKey(r.phone)
    const person=people.get(key)||(r.zhike&&localKeys.get(key))
    if(!person)continue
    if(!r.name||r.name!==person.name)conflict(person,r,'同号客户姓名')
    // Restore the exact exported raw number only with a matching master row.
    if(phoneKey(person.phone)!==key)r.phone=person.phone
  }
  return [...people.values(),...entries]
}
