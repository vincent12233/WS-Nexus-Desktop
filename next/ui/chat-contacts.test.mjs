import { test } from 'node:test'
import assert from 'node:assert/strict'
import { parseVcard, readVcard } from './chat-contacts.js'

const card=body=>'BEGIN:VCARD\r\nVERSION:3.0\r\n'+body+'\r\nEND:VCARD\r\n'

test('Grouped and folded phone fields preserve plus, leading zero and exact duplicates',()=>{
  const text=card('FN:Test\\, User\r\nUID:urn:uuid:42\r\nitem1.TEL;type=CELL:+1 (202) \r\n 555-0100\r\nTEL:0960123456')+
    card('N:Test;Alex;;;\nTEL;VALUE=uri:tel:+12025550100\nPHOTO;VALUE=URI:https://example.invalid/hidden')+
    card('FN:No Number\nNOTE:TEL:0960000001')
  const {rows,cards}=parseVcard(text)
  assert.equal(cards,3)
  assert.deepEqual(rows.map(r=>[r.card,r.name,r.phone,r.count]),[
    [1,'Test, User','+12025550100',2],[1,'Test, User','0960123456',1],
    [2,'Test Alex','+12025550100',2],[3,'No Number','',0]])
  assert.equal(rows[0].uid,'urn:uuid:42')
  assert.equal(rows[0].raw,'+1 (202) 555-0100')
  assert.ok(!JSON.stringify(rows).includes('example.invalid'))
})

test('Quoted printable names, UTF-16 and unsupported telephone extensions',async()=>{
  const text=card('FN;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:=E6=9E=97=\r\n=E7=94=9F\nTEL:tel:+12025550101;ext=12')
  const file=new File([Buffer.from('\ufeff'+text,'utf16le')],'contacts.VCF')
  const {rows}=await readVcard(file)
  assert.equal(rows[0].name,'林生')
  assert.equal(rows[0].phone,'')
  assert.equal(rows[0].count,0)
})

test('Reject malformed and oversized vCards, keep names as text',async()=>{
  assert.throws(()=>parseVcard('BEGIN:VCARD\nTEL:1234567'),/完整/)
  assert.throws(()=>parseVcard(card('BEGIN:VCARD\nTEL:0112233')),/边界/)
  assert.throws(()=>parseVcard(card('TEL:1234567\n'.repeat(10001))),/10,000/)
  await assert.rejects(()=>readVcard({name:'a.vcf',size:4194305}),/4 MiB/)
  await assert.rejects(()=>readVcard(new File([new Uint8Array([0xff])],'cards.vcf')),/编码/)
  assert.equal(parseVcard(card('FN:<a>\nTEL:0123456')).rows[0].name,'<a>')
})

test('独立登记保留设备、编号和备注，普通聊天名片不携带这些字段',()=>{
  const text=card('FN:测试\nTEL:tel:+12025550100\nX-WS-DEVICE:手机1\nX-WS-CODE:001\nX-WS-CHANNEL:本机\nNOTE:第一条')
  assert.equal(parseVcard(text).rows[0].registration,undefined)
  assert.deepEqual(parseVcard(text,true).rows[0].registration,{device:'手机1',slot:'001',channel:'本机',note:'第一条'})
})
