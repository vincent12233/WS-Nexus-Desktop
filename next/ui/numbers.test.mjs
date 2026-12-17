import test from 'node:test'
import assert from 'node:assert/strict'
import { parseNumbers, formatRows, readContacts, readJson, decodeList } from './numbers.js'

test('两组设备按原始行号识别，保留批次内的同号记录供台账查重', () => {
  const text = `多开手机1
001 0980001234 助理
002 0980005678 客服
003 0970009012 监控

多开手机2
001 0960003321 助理
002 0980001234 助理
003 0970000846 客服`
  const rows = parseNumbers(text)
  assert.deepEqual(rows.map(r => r.line), [2,3,4,7,8,9])
  assert.equal(rows[4].phone, rows[0].phone)
  assert.deepEqual(rows[4], {
    device: '多开手机2', slot: '002', phone: '0980001234', role: '助理', channel: '', note: '', line: 8
  })
})

test('乱序表头支持 CSV、制表符和空列，保留原号码和编号', () => {
  for (const sep of [',', '\t']) {
    const [row] = parseNumbers('备注,编号,手机号码,所属角色,手机位置\r\n,003,"+91 90000-00000",客服,设备B'.replaceAll(',', sep))
    assert.deepEqual(row, {
      device: '设备B', slot: '003', phone: '+91 90000-00000', role: '客服', channel: '', note: '', line: 2
    })
  }
})

test('纯号码和带标签的号码保持区号、前导零与分隔符', () => {
  const rows = parseNumbers('手机号：098 000 1234\n098-000-1234\n电话: +91 980001234\n0980001234')
  assert.deepEqual(rows.map(r => r.phone), ['098 000 1234', '098-000-1234', '+91 980001234', '0980001234'])
  assert.equal(parseNumbers('0980001234')[0].phone, '0980001234')
  assert.equal(parseNumbers('多开手机1\n电话：098 0001234 助理')[0].phone, '098 0001234')
})

test('忽略空白，保留异常行供核对', () => {
  const rows = parseNumbers('  \n2026-12-15\n20261215\n2026-1-15\n订单号：0980001234\n123\n1.2E+10\n¥12650000')
  assert.equal(rows.length, 7)
  assert.deepEqual(rows.map(r=>r.phone), ['2026-12-15','20261215','2026-1-15','订单号：0980001234','123','1.2E+10','¥12650000'])
})

test('设备清单内的分组号码保留首段数字', () => {
  const rows = parseNumbers('多开手机1\n098 000 1234\n手机号：098 000 1234\n002\t098 000 4567\n003 +91 90000 10000')
  assert.deepEqual(rows.map(r => [r.slot, r.phone]), [
    ['', '098 000 1234'], ['', '098 000 1234'], ['002', '098 000 4567'], ['003', '+91 90000 10000']
  ])
})

test('空格分开的多设备清单中，编号和带空格的号码分别保留', () => {
  const rows=parseNumbers('多开手机1     多开手机2\n001 098 000 1234 助理 甲     A02 +91 91000 56789 客服 乙\n设备3\n098 0001234 助理\n设备4 003 099 123 4567 角色A 渠道B')
  assert.deepEqual(rows.map(r=>[r.device,r.slot,r.phone,r.role,r.channel]),[
    ['多开手机1','001','098 000 1234','助理','甲'],['多开手机2','A02','+91 91000 56789','客服','乙'],
    ['设备3','','098 0001234','助理',''],['设备4','003','099 123 4567','角色A','渠道B']
  ])
  assert.throws(()=>parseNumbers('设备A   设备B\n001 0900000000 助理'),/第 2 行/)
})

test('旧版 Windows 表格的 GBK、带 BOM 的 UTF-16 和 UTF-8 文字清单', () => {
  for (const bytes of [Buffer.from('cad6bbfa','hex'),Buffer.from('\ufeff手机','utf16le'),Buffer.from('手机')])
    assert.equal(decodeList(Uint8Array.from(bytes).buffer),'手机')
  assert.throws(()=>decodeList(Uint8Array.of(255).buffer),/UTF-8/)
})

test('横向并排设备和纵向设备分区按独立表头识别', () => {
  const rows=parseNumbers(`多开手机1,,,手机10号,,
编号,号码,角色,角色,手机号码,编号
001,01234567,客服,监控,+91 11111 11111,006
,,,助理,0987654321,007
设备A
编号,电话,渠道,备注
002,0912345678,"移动,联通","含""引号"""`)
  assert.deepEqual(rows.map(r=>[r.line,r.device,r.slot,r.phone]),[
    [3,'多开手机1','001','01234567'], [3,'手机10号','006','+91 11111 11111'],
    [4,'手机10号','007','0987654321'], [7,'设备A','002','0912345678']
  ])
  assert.equal(rows[3].channel,'移动,联通')
  assert.equal(rows[3].note,'含"引号"')
})

test('带手机号字段的平铺表格保留设备和待补号码的位置', () => {
  const [r]=parseNumbers('设备,编号,手机号,渠道\n多开手机2,002,,渠道A')
  assert.deepEqual([r.device,r.slot,r.phone,r.channel], ['多开手机2','002','','渠道A'])
  const [empty,invalid]=parseNumbers('设备B\nA01\n电话：001')
  assert.deepEqual([empty.device,empty.slot,empty.phone], ['设备B','A01',''])
  assert.equal(invalid.phone,'001')
})

test('表格中换行的备注不会截断后面的记录，来源行按物理行定位', () => {
  const rows=parseNumbers('手机号,备注\r\n0980011111,"早班,\r\n下午轮值"\r\n0980011112,正常')
  assert.deepEqual(rows.map(r=>[r.line,r.note]),[[2,'早班, 下午轮值'],[4,'正常']])
})

const example={device:'多开手机1',slot:'001',phone:'+91 12345-67890',role:'助理',channel:'=危险公式',note:'甲,乙;"三"'}
test('导出再导入保留六个字段，对表格公式加引号防护',()=>{
  for(const fmt of ['csv','tsv','txt','json','vcf']) {
    const file=formatRows([example],fmt)
    if(fmt==='json') assert.deepEqual(readJson(file),[example])
    else if(fmt==='vcf') assert.deepEqual(readContacts(file),[example])
    else {
      assert.match(file,/"'=危险公式"/)
      assert.deepEqual(parseNumbers(file),[{line:2,...example}])
    }
  }
})

test('VCF 多号码、折行、JSON 对象或列表',()=>{
  const data='BEGIN:VCARD\r\nitem1.TEL;TYPE=CELL:tel:+91 111\r\n 222\r\nTEL:001111111\r\nEND:VCARD'
  assert.deepEqual(readContacts(data), [{phone:'+91 111222'},{phone:'001111111'}])
  assert.deepEqual(readJson('["0912345678",{"编号":"003","电话":"9000000000"}]'),[{phone:'0912345678'},{slot:'003',phone:'9000000000'}])
  assert.throws(()=>readContacts('BEGIN:VCARD'),/不完整/)
  assert.throws(()=>readJson('[{"phone":123456789012345678}]'),/字符串/)
  assert.throws(()=>parseNumbers('号码,角色\n12345,"助理'),/第 2 行/)
})

test('单批 10000 条保留行号，超过上限不截断',()=>{
  const text='0980001234\n'.repeat(10000)
  assert.equal(parseNumbers(text).at(-1).line,10000)
  assert.throws(()=>parseNumbers(text+'0980001235'), /10000/)
})

test('同一行多个完整号码各自保留，格式化数字段不拆开',()=>{
  const rows=parseNumbers('0980001123 0909090999\n098 000 1234\n12345678,00987654')
  assert.deepEqual(rows.map(r=>[r.phone,r.line]),[['0980001123',1],['0909090999',1],['098 000 1234',2],['12345678',3],['00987654',3]])
})

test('工作簿转为可编辑清单时保留工作表与原行号，重复号码列不擅自取值',()=>{
  const sheet='号码A · 第 8 行'
  const text=formatRows([{...example,sheet}],'tsv',true,{sheet:'表格来源'})
  assert.deepEqual(parseNumbers(text),[{line:2,sheet,...example}])
  assert.throws(()=>parseNumbers('手机,号码,手机号码\n多开手机1,0933333333,0977777777'),/多个号码表头/)
})

test('没有号码列的订单表不能误当成无表头号码列表',()=>{
  assert.throws(()=>parseNumbers('订单号,金额\n01010000,10000000'),/未找到号码列/)
  assert.equal(parseNumbers('手机号码,订单号,金额\n090000001,01010000,10000000')[0].phone,'090000001')
})

test('旧表同时含标准号码与原始号码时保留原始区号和编号',()=>{
  const [row]=parseNumbers('设备位置,设备编号,标准号码,原始号码\n设备1,0022,+919800111111,09800111111')
  assert.deepEqual([row.device,row.slot,row.phone], ['设备1','0022','09800111111'])
})

test('JSON 双号码字段优先保留原始值，与字段顺序无关',()=>{
  for(const item of [{原始号码:'0980012345',标准号码:'+91 980012345'},{标准号码:'+91 980012345',原始号码:'0980012345'}])
    assert.equal(readJson(JSON.stringify([item]))[0].phone,'0980012345')
  assert.throws(()=>readJson('[{"phone":"0980012345","电话":"0980012222"}]'),/多个号码/)
})

test('通讯录、JSON 和工作表转换为可编辑预览时不丢失文本自身的单引号',()=>{
  const record={...example,slot:"'001",note:"'=原文"}
  for(const rows of [[record],readContacts(formatRows([record],'vcf')),readJson(formatRows([record],'json'))])
    assert.deepEqual(parseNumbers(formatRows(rows,'tsv',true)),[{line:2,...record}])
})

test('独立号码编辑后的单列备注不会被误认为设备分区或新表头',()=>{
  const list=[{note:'设备1'},{note:'手机号码'},{phone:'+12025550123',slot:'001'}]
  const rows=parseNumbers(formatRows(list,'tsv',true))
  assert.deepEqual(rows.map(r=>[r.device,r.phone,r.note]),[['','','设备1'],['','','手机号码'],['','+12025550123','']])
})
