import { sha256 } from '@noble/hashes/sha2.js'
import { bytesToHex } from '@noble/hashes/utils.js'

const chunkBytes = 256 * 1024

// Select by filename, never by substring or the first digest in a multi-platform list.
export function expectedHash(name, manifest) {
  const matches = []
  for (const line of manifest.replace(/^\uFEFF/, '').split(/\r?\n/)) {
    const gnu = /^([a-fA-F0-9]{64})[ \t]+\*?(.+)$/.exec(line)
    const bsd = /^SHA256 \((.+)\) = ([a-fA-F0-9]{64})$/i.exec(line)
    if (!gnu && !bsd) continue
    const file = (gnu ? gnu[2] : bsd[1]).replace(/^\.\//, '')
    if (file.normalize('NFC') === name.normalize('NFC')) {
      matches.push((gnu ? gnu[1] : bsd[2]).toLowerCase())
    }
  }
  if (!matches.length) throw new Error('清单中没有对应文件名的 SHA-256，请检查 ZIP 名称和清单版本。')
  if (matches.length > 1) throw new Error('清单中有多条同名记录，请改用来源明确且只列出一次该文件的清单。')
  return matches[0]
}

export async function checkPackage(file, manifest, signal, progress) {
  if (!file?.size || !/\.zip$/i.test(file.name)) throw new Error('请选择非空 ZIP 文件。')
  if (!manifest?.size || !/\.txt$/i.test(manifest.name) || manifest.size > 256 * 1024)
    throw new Error('请选择随包提供的 SHA256.txt，清单须在 256 KiB 以内。')
  signal.throwIfAborted()
  const expected = expectedHash(file.name, await manifest.text())
  const hash = sha256.create()
  try {
    let position = 0, lastUpdate = performance.now()
    while (position < file.size) {
      signal.throwIfAborted()
      // Only a bounded slice enters JS. Each asynchronous read returns control to the WebView.
      const end = Math.min(position + chunkBytes, file.size)
      const chunk = await file.slice(position, end).arrayBuffer()
      signal.throwIfAborted()
      if (chunk.byteLength !== end - position) throw new Error('文件读取不完整，请重新选择后检查。')
      hash.update(new Uint8Array(chunk))
      position = end
      if (performance.now() - lastUpdate > 65 || position === file.size) {
        progress(position)
        lastUpdate = performance.now()
        if (position < file.size) await new Promise(resolve => setTimeout(resolve, 0))
      }
    }
    signal.throwIfAborted()
    const actual = bytesToHex(hash.digest())
    return {expected, actual, matches: actual === expected}
  } finally {
    hash.destroy()
  }
}

// Only the versioned Windows build has an installer. A matching source ZIP is still source.
export function packageInfo(name, installed) {
  const match = /^WS-Nexus-(\d+\.\d+\.\d+)-(Windows-x64|Source)\.zip$/i.exec(name)
  if (!match) return {warning:'无法从文件名确定版本和用途，请查阅下载说明。'}
  const [,version,kind] = match
  if (kind.toLowerCase()==='source') return {version,warning:'这是源码包。要使用桌面程序，请选择 Windows x64 试用包。'}
  const parts = installed.split('.').map(Number)
  const difference = version.split('.').map((n,i)=>Number(n)-parts[i]).find(n=>n!==0)
  if (difference<0) return {version,warning:'这是旧版本，可能无法读取已经升级的资料库。请勿覆盖当前程序。'}
  return {version,newer:!!difference}
}
