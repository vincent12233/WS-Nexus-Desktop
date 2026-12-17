import test from 'node:test'
import assert from 'node:assert/strict'
import { createHash } from 'node:crypto'
import { checkPackage, expectedHash, packageInfo } from './integrity.js'

const name = 'WS Nexus 0.2.0.zip'
const contents = Buffer.alloc(5 * 256 * 1024 + 137, 42)
const digest = createHash('sha256').update(contents).digest('hex')
const zip = new File([contents], name)
const list = new File([digest.toUpperCase() + '  ' + name], 'SHA256.txt')

test('matches an exact package filename, Windows line endings, UTF-8 BOM, GNU and BSD checksums', () => {
  assert.equal(expectedHash(name, '\uFEFF' + '0'.repeat(64) + '  ' + name + '.bak\r\n' + digest + ' *' + name), digest)
  assert.equal(expectedHash(name, 'SHA256 (' + name + ') = ' + digest), digest)
  assert.throws(() => expectedHash(name, digest + '  not-' + name), /没有对应/)
  assert.throws(() => expectedHash(name, (digest + '  ' + name + '\n').repeat(2)), /多条同名/)
})

test('reads bounded pieces, agrees with Node native crypto, rejects a changed digest', async () => {
  let slices = 0, read = 0
  const file = {name, size: zip.size, slice(start,end) {
    slices++
    assert.ok(end - start <= 256 * 1024)
    return zip.slice(start,end)
  }}
  const outcome = await checkPackage(file, list, new AbortController().signal, position=>{read=position})
  assert.deepEqual(outcome,{matches:true,expected:digest,actual:digest})
  assert.equal(slices, 6)
  assert.equal(read, file.size)
  const altered = new File([contents, 'extra'], name)
  const mismatch = await checkPackage(altered, list, new AbortController().signal, ()=>{})
  assert.equal(mismatch.matches, false)
})

test('cancels mid-file and can start a separate verification', async () => {
  const controller = new AbortController()
  let slices = 0
  const file = {name, size: zip.size, slice(start,end) {
    if (++slices === 2) controller.abort()
    return zip.slice(start,end)
  }}
  await assert.rejects(checkPackage(file, list, controller.signal, ()=>{}), {name:'AbortError'})
  assert.equal(slices, 2)
  const result = await checkPackage(zip, list, new AbortController().signal, ()=>{})
  assert.equal(result.matches, true)
})

test('同名版本按数字比较，区分旧版、源码和未知包',()=>{
  const check = name=>packageInfo('WS-Nexus-'+name+'.zip','0.2.4')
  assert.deepEqual(check('0.2.10-Windows-x64'), {version:'0.2.10',newer:true})
  assert.equal(check('0.2.4-Windows-x64').newer,false)
  assert.match(check('0.1.99-Windows-x64').warning,/旧版本/)
  assert.match(check('1.0.0-Source').warning,/源码/)
  assert.match(check('1.0.0-Windows-x64.zip.old').warning,/确定版本/)
})
