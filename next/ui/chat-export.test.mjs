import test from 'node:test'
import assert from 'node:assert/strict'
import { parseChatExport, readChatExport, chatRows, phoneOf } from './chat-export.js'

const phone='00123456780'
const sample=[
  '03/04/24, 9:08 am - Messages and calls are end-to-end encrypted.',
  '03/04/24, 12:00 AM - Nia:  opening line  ',
  '  第二行：原样  ',
  '',
  'finish',
  '03/04/24, 12:01 pm - 李先生: 👋',
  '03/04/24, 12:01 pm - 李先生: 👋',
  '03/04/24, 12:02 pm - 李先生: <Media omitted>',
  '03/04/24, 12:03 pm - Nia: This message was deleted'
].join('\r\n')

test('Android private text preserves lines, whitespace, emoji and repeated messages',async()=>{
  const chat=await parseChatExport('\ufeff'+sample+'\r\n')
  assert.deepEqual(chat.speakers,['Nia','李先生'])
  assert.equal(chat.system,2)
  assert.equal(chat.media,1)
  assert.equal(chat.order,'')
  await assert.rejects(chatRows(chat,'李先生',phone,''),/日、月/)
  await assert.rejects(chatRows(chat,'客户',phone,'mdy'),/指定/)
  const rows=await chatRows(chat,'李先生',phone,'dmy')
  assert.deepEqual(rows.map(r=>[r.stamp,r.direction]),[
    ['2024-04-03 00:00','回复'],['2024-04-03 12:01','来信'],['2024-04-03 12:01','来信']
  ])
  assert.equal(rows[0].body,' opening line  \n  第二行：原样  \n\nfinish')
  assert.match(rows[1].external,/^txt:[a-f0-9]{64}:1$/)
  assert.equal(rows[2].external,rows[1].external.slice(0,-1)+'2')
  assert.deepEqual(await chatRows(await parseChatExport(sample.replaceAll('\r','')),'李先生',phone,'dmy'),rows)
  const reversed=await chatRows(chat,'Nia',phone,'dmy')
  assert.equal(reversed[1].external,rows[1].external)
  assert.equal(reversed[1].direction,'回复')
  const changed=await chatRows(chat,'李先生',phone,'mdy')
  assert.equal(changed[0].stamp,'2024-03-04 00:00')
  assert.equal(changed[0].external,rows[0].external)
})

test('only complete placeholders are skipped, preserving captions and ordinary conversation',async()=>{
  const doc=await parseChatExport([
    '13/06/25, 10:00 - A: video call tomorrow at 9?',
    '13/06/25, 10:01 - B: 此訊息已收到，明天联系',
    '13/06/25, 10:02 - B: <Media omitted>\n  明天换地址  \n第二行',
    '[13/06/25, 10:03:04] A: <attached: 0101.jpg>\noriginal caption',
    '13/06/25, 10:04 - B: This message was deleted\nbut keep this note',
    '13/06/25, 10:05 - A: 此訊息已刪除。',
    '13/06/25, 10:06 - B: Missed video call',
    '13/06/25, 10:07 - B: <Media omitted>'
  ].join('\n'))
  assert.equal(doc.system,2)
  assert.equal(doc.media,3)
  const rows=await chatRows(doc,'B',phone,doc.order)
  assert.deepEqual(rows.map(r=>[r.stamp,r.direction,r.body]),[
    ['2025-06-13 10:00','回复','video call tomorrow at 9?'],
    ['2025-06-13 10:01','来信','此訊息已收到，明天联系'],
    ['2025-06-13 10:02','来信','  明天换地址  \n第二行'],
    ['2025-06-13 10:03:04','回复','original caption'],
    ['2025-06-13 10:04','来信','This message was deleted\nbut keep this note']
  ])
})

test('iOS dates, invisible marks, Chinese AM/PM, contact number and attachment lines',async()=>{
  const text='\u200e[2025/4/6 上午9:02:03] 客服甲：请回复\n'+
    '[2025年4月6日 下午1:05:00] 001 234 56780: 明天\n'+
    '[2025-04-06, 2:01:02\u202fPM] 客服甲: \u200e<attached: IMG-0001.jpg>\n'+
    '[2025-04-06, 2:02:01 p. m.] 001 234 56780: image omitted'
  const chat=await readChatExport(new File([Buffer.from('\ufeff'+text,'utf16le')],'导出.TXT'))
  assert.equal(chat.media,2)
  assert.equal(phoneOf(chat.speakers[1]),phone)
  const rows=await chatRows(chat,chat.speakers[1],phone,chat.order)
  assert.deepEqual(rows.map(r=>r.stamp),['2025-04-06 09:02:03','2025-04-06 13:05:00'])
  await assert.rejects(chatRows(chat,chat.speakers[1],'123456780',chat.order),/不一致/)
  await assert.rejects(chatRows(chat,'客服甲',phone,chat.order),/助理/)
})

test('whole-file date evidence, localized digits and leap-day checks',async()=>{
  const localized='०५/०६/२४, ०२:३० अपराह्न - राहुल: नमस्ते!\n'+
    '١٣/٠٦/٢٠٢٤، ١٠:٤٥ ص - فاطمة: مرحبا'
  const doc=await parseChatExport(localized)
  assert.equal(doc.order,'dmy')
  assert.deepEqual((await chatRows(doc,'فاطمة',phone,doc.order)).map(r=>r.stamp),['2024-06-05 14:30','2024-06-13 10:45'])
  assert.equal((await parseChatExport(sample+'\n02/29/24, 5:02 PM - Nia: leap')).order,'mdy')
  for(const invalid of ['02/29/23, 17:50','31.02.2024, 09:00','21/12/24, 25:01','13/04/25, 14:01 PM','13/04/25, 14:01:70']) {
    await assert.rejects(parseChatExport(sample+'\n'+invalid+' - Nia: invalid'),/日期或时间/)
  }
  await assert.rejects(parseChatExport(sample+'\n14/02/24, 11:20 - Nia: ok\n02/14/24, 11:21 - Nia: stop'),/顺序/)
})

test('reject third parties even in media, group notices, and unverifiable identities',async()=>{
  for(const event of ['You created group “Blue”','Alice added you','你创建了此群组','你通过邀请链接加入了这个群组']) {
    await assert.rejects(parseChatExport(sample+'\n04/04/24, 09:00 - '+event),/群组/)
  }
  await assert.rejects(parseChatExport(sample+'\n04/04/24, 09:00 - Bob: <Media omitted>'),/第三位/)
  await assert.rejects(parseChatExport('04/04/24, 09:00 - Bob: hello'),/双方/)
  await assert.rejects(parseChatExport('ordinary text'),/没有识别/)
  await assert.rejects(parseChatExport(sample+'\n04/04/24, 09:00 - Nia: '+'a'.repeat(16001)),/16,000/)
  assert.equal((await parseChatExport(sample+'\n04/04/24, 09:00 - Nia: our group met today')).rows.length,4)
})

test('file type, size and invalid encoding never generate import rows',async()=>{
  for(const file of [new File(['test'],'chat.zip'),new File([new Uint8Array(2*1024*1024+1)],'large.txt')])
    await assert.rejects(readChatExport(file),/2 MiB/)
  await assert.rejects(readChatExport(new File([Uint8Array.of(255)],'bad.txt')),/无法读取/)
})
