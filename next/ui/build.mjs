import { fileURLToPath } from 'node:url'
import Icons from 'unplugin-icons/esbuild'
import { build } from 'esbuild'
import { mkdir, readFile, writeFile } from 'node:fs/promises'

async function bundle(entry) {
  const { outputFiles } = await build({
    entryPoints: [entry], outdir: 'dist', bundle: true, write: false,
    jsx: 'automatic', jsxImportSource: 'preact', minify: true,
    alias: { 'preact/jsx-runtime': fileURLToPath(import.meta.resolve('preact/jsx-runtime')) },
    plugins: [Icons({
      defaultClass: 'glyph',
      compiler: {
        extension: 'jsx',
        compiler: svg => `export default props => ${svg.replace('<svg', '<svg aria-hidden="true" {...props}')}`
      }
    })],
    loader: { '.jpg': 'dataurl', '.woff2': 'dataurl' }
  })
  return ext => outputFiles.find(file => file.path.endsWith(ext)).text
}
const licenses = await Promise.all(['preact', 'd3-shape', 'd3-path', '@fontsource-variable/geist', '@noble/hashes']
  .map(pkg => readFile(`node_modules/${pkg}/LICENSE`, 'utf8')))

licenses.push(await readFile('third-party.txt','utf8'))
await mkdir('dist', {recursive: true})
for (const [entry,filename,title] of [['app.jsx','WS-Nexus','本地工作台'],['phone.jsx','WS-Nexus-Mobile','手机工作台']]) {
  const content=await bundle(entry)
  await writeFile('dist/'+filename+'.html', `<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; base-uri 'none'; form-action 'none'; img-src data: blob:; media-src blob:; font-src data:; script-src 'unsafe-inline'; style-src 'unsafe-inline'">
<title>WS Nexus · ${title}</title>
<style>${content('.css')}</style>
</head>
<body><div id="app"></div><script>${content('.js')}</script></body>
<!-- ${licenses.join('\n')} -->
</html>`)
}
