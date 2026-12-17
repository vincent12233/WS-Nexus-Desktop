// Build an optional, self-contained JS entrypoint from the original pinned helper.
import {execFileSync} from 'node:child_process'
import {mkdtemp,copyFile,readFile,readdir,rm,mkdir,writeFile} from 'node:fs/promises'
import {isBuiltin} from 'node:module'
import {tmpdir} from 'node:os'
import {resolve,join} from 'node:path'
import {build} from '../ui/node_modules/esbuild/lib/main.js'

if(Number(process.versions.node.split('.')[0])<22) throw Error('需要 Node.js 22 或更高版本。')
const source=resolve(import.meta.dirname,'../../tools/WsLogin')
const out=resolve(process.argv[2]??join(import.meta.dirname,'obj/runtime'))
const work=await mkdtemp(join(tmpdir(),'nexus-device-'))

async function licenses(){
    const notices=['WS Nexus · Device\nThird-party license notices']
    const lock=JSON.parse(await readFile(join(work,'package-lock.json'),'utf8'))
    for(const key of Object.keys(lock.packages)){
        if(!key) continue
        const dir=join(work,key)
        const files=await readdir(dir).catch(e=>{
            if(e.code!=='ENOENT') throw e
            return []
        })
        if(!files.length)continue
        const {name,version,license}=JSON.parse(await readFile(join(dir,'package.json'),'utf8'))
        notices.push(name+' '+version+' ('+(license??lock.packages[key].license??'see accompanying notice')+')')
        for(const file of files.filter(f=>/^(licen[cs]e|copying|notice)(\.|$)/i.test(f)))
            notices.push(await readFile(join(dir,file),'utf8'))
    }
    return notices.join('\n\n')
}

try{
    for(const name of ['package.json','package-lock.json','archive.mjs','auth.mjs','chat-history.mjs',
        'contact.mjs','desktop-history.mjs','receipts.mjs','directory.mjs','login.mjs','media.mjs','members.mjs','private-chat.mjs'])
        await copyFile(join(source,name),join(work,name))
    execFileSync('npm',['ci','--ignore-scripts','--no-bin-links','--omit=dev','--omit=peer',
        '--omit=optional','--no-audit','--no-fund'],{cwd:work,stdio:'inherit',shell:process.platform==='win32'})
    const bundle=await build({
        absWorkingDir:work,entryPoints:['login.mjs'],bundle:true,platform:'node',format:'esm',target:'node22',
        outfile:'bundle.mjs',write:false,metafile:true,minifyWhitespace:true,legalComments:'inline',
        banner:{js:'import {createRequire as _req} from "node:module";const require=_req(import.meta.url),__dirname=import.meta.dirname,__filename=import.meta.filename;'},
        // Keep optional native accelerators, codecs and URL previews outside the installation.
        plugins:[{name:'optional',setup(ctx){
            ctx.onResolve({filter:/^(sharp|jimp|audio-decode|link-preview-js|bufferutil|utf-8-validate|supports-color)$/},
                args=>({path:args.path,namespace:'optional'}))
            ctx.onLoad({filter:/.*/,namespace:'optional'},()=>({contents:'throw Error("Optional module unavailable");module.exports={};'}))
        }}]
    })
    for(const output of Object.values(bundle.metafile.outputs))
        for(const dep of output.imports)
            if(dep.external && !isBuiltin(dep.path))throw Error('未打包依赖 '+dep.path)
    await mkdir(out,{recursive:true})
    await writeFile(join(out,'LICENSES.txt'),await licenses())
    await writeFile(join(out,'login.mjs'),bundle.outputFiles[0].contents)
    console.log(out)
}finally{
    await rm(work,{recursive:true,force:true})
}
