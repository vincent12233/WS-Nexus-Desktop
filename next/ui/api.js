// Both desktop hosts carry the same request envelope over a private, ordered channel.
const windows = window.chrome?.webview
const mac = window.webkit?.messageHandlers?.nexus
const pending = new Map()
export const requestsInFlight = () => pending.size > 0
let serial = 0
let session
let locking
export const trial=document.documentElement.hasAttribute('data-trial')

// The web trial uses the same command order as the two desktop transports.
let queue=Promise.resolve()
function send(request) {
  queue=queue.then(async()=>{
    const response=await fetch('/trial/command',{
      method:'POST',headers:{'Content-Type':'application/json','X-Nexus-Trial':'1'},
      body:JSON.stringify(request),signal:AbortSignal.timeout(60000)
    })
    if(response.status===413) return receive({id:request.id,error:'网页试用请使用小文件。大文件可在桌面版导入。'})
    if(!response.ok) throw Error()
    receive(await response.json())
  }).catch(()=>receive({id:request.id,error:'连接中断，请先检查操作结果，再决定是否重试。'}))
}
if(trial)window.addEventListener('pageshow',e=>{ if(e.persisted) location.reload() })
if(trial)window.addEventListener('pagehide',()=>{
  if(session)fetch('/trial/command',{method:'POST',keepalive:true,headers:{'Content-Type':'application/json','X-Nexus-Trial':'1'},
    body:JSON.stringify({id:0,session,action:'session.lock',args:{}})}).catch(()=>{})
})

function receive({id, result, error}) {
  const request = pending.get(id)
  if (!request) return
  pending.delete(id)
  if (error) request.reject(new Error(error))
  else {
    if (result?.session) session = result.session
    if (request.action === 'session.lock') session = undefined
    request.resolve(result)
  }
}
if (windows) windows.addEventListener('message', e => receive(e.data))
if (mac) window.nexusReply = receive

// Draft writes are queued before locking. Never send teardown commands from
// unmounted screens to a background receiver owned by the locked workspace.
export function lockSession(disconnect=false) {
  return locking ??= call('session.lock',disconnect?{disconnect:true}:{}).finally(()=>{locking=null})
}

export function call(action, args = {}) {
  return new Promise((resolve, reject) => {
    if (!windows && !mac && !trial) throw new Error('请从 WS Nexus 桌面应用打开工作区。')
    if ((locking||!session) && !action.startsWith('session.') && !action.startsWith('maintenance.reset'))
      throw new Error('工作区已锁定，请重新打开。')
    const id = ++serial
    pending.set(id, {resolve, reject, action})
    try {
      const request={id,action,args,session:session||null}
      if(trial)send(request)
      else (windows||mac).postMessage(request)
    } catch {
      pending.delete(id)
      reject(new Error('未能连接本机资料库，请重试。'))
    }
  })
}
