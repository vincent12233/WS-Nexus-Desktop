import { useLayoutEffect, useState } from 'preact/hooks'
import { call } from './api.js'

// Only the offline workbench knows this bridge. The second, native WebView2
// gets no app session or JavaScript API. Its URL comes exclusively from WinUI.
export function hideWeb() {
  window.chrome?.webview?.postMessage('nexus-web-hide')
}

function placement(node) {
  if (!node?.isConnected || document.hidden ||
      document.querySelector('dialog[open],.shell.drawer-on') || node.closest('[hidden],[inert]')) return
  const {x,y,width,height}=node.getBoundingClientRect()
  if (width<120 || height<100 || x<0 || y<0 || x+width>innerWidth+1 || y+height>innerHeight+1) return
  // Do not put a native surface over a floating customer panel or a menu.
  for (const other of document.querySelectorAll('.desk-dock.floating,.wa-customer,.scrim')) {
    const box=other.getBoundingClientRect()
    if (box.width && box.height && box.left<x+width-1 && box.right>x+1 &&
        box.top<y+height-1 && box.bottom>y+1) return
  }
  return {x,y,width,height,viewportWidth:innerWidth,viewportHeight:innerHeight}
}

// Each mount has an unguessable identity. Late replies from a previous account
// cannot activate, resize or close this one.
export function useWebChannel(host, identity) {
  const [status,setStatus]=useState({state:'idle'})
  useLayoutEffect(()=>{
    if (!identity) {setStatus({state:'idle'});return}
    const {view}=identity
    let disposed=false,started=false,previous='',frame,timer,retries=0,placing=false,redraw=false
    const update=(state,error='')=>{if (!disposed) setStatus({state,error,view})}
    update('loading')
    const fail=error=>{
      if (disposed)return
      stop()
      setStatus({state:'failed',error,view})
    }
    function hide(){
      if (!previous)return
      previous=''
      hideWeb()
    }
    function place(force=false){
      if (disposed)return
      const rect=placement(host.current)
      if (!rect) {hide();return}
      const next=JSON.stringify(rect)
      if (!force && previous===next)return
      if (placing) {redraw=true;return}
      placing=true
      previous=next
      const op=started?'web.place':'web.open'
      started=true
      call(op,{...identity,rect}).then(result=>{
        if (disposed)return
        if (result.reopen)started=false
        if (result.hidden){previous='';return}
        if (next!==previous)return
        if (result.placed!==false)retries=0
        else if (++retries<=3)redraw=true
        else fail('无法显示网页，请调整窗口大小后重新打开。后台采集不受影响。')
      }).finally(()=>{
        placing=false
        if(redraw){redraw=false;schedule(true)}
      }).catch(e=>fail(e.message))
    }
    function schedule(force=false) {
      if (disposed)return
      cancelAnimationFrame(frame)
      frame=requestAnimationFrame(()=>place(force))
    }
    const resize=()=>{hide();schedule(true)}
    const check=()=>{if(!placement(host.current))hide();else schedule()}
    const changed=({detail})=>{
      if(disposed || detail?.view!==view)return
      if(detail.state==='activity')window.dispatchEvent(new Event('nexus-web-activity'))
      if(detail.state==='layout')resize()
      if(detail.state==='ready'){clearTimeout(timer);update('ready');schedule(true)}
      if(detail.state==='failed'||detail.state==='closed')fail(detail.state==='closed'?
        '助理授权已变化，请重新选择账号。':'网页版无法加载，请检查网络和 WebView2 运行环境。后台采集独立运行。')
    }
    const size=new ResizeObserver(check)
    size.observe(host.current)
    const overlay=new MutationObserver(check)
    overlay.observe(document.body,{subtree:true,childList:true,attributes:true,attributeFilter:['open','hidden','class','inert','style']})
    document.addEventListener('visibilitychange',resize)
    window.addEventListener('resize',resize)
    window.addEventListener('scroll',check,true)
    window.addEventListener('nexus-wa-status',changed)
    window.addEventListener('nexus-lock',stop)
    timer=setTimeout(()=>update('slow'),30000)
    // Revalidate the binding even if another window changed the workspace.
    const verify=setInterval(()=>place(true),10000)
    schedule()
    function stop(){
      if(disposed)return
      disposed=true
      size.disconnect()
      overlay.disconnect()
      clearInterval(verify)
      clearTimeout(timer)
      cancelAnimationFrame(frame)
      document.removeEventListener('visibilitychange',resize)
      window.removeEventListener('resize',resize)
      window.removeEventListener('scroll',check,true)
      window.removeEventListener('nexus-wa-status',changed)
      window.removeEventListener('nexus-lock',stop)
      hide()
      if(started)call('web.close',{view}).catch(()=>{})
    }
    return stop
  },[identity])
  return status.view===identity?.view?status:{state:identity?'loading':'idle'}
}
