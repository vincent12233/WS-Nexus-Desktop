import { useLayoutEffect, useReducer, useState } from 'preact/hooks'
import { createWebSessions } from './web-sessions.js'
import { call } from './api.js'

// Only the offline workbench knows this bridge. Each native WebView2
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

export function useWebSessions(enabled,options) {
  const [sessions]=useState(()=>{
    const listeners=new Set()
    const registry=createWebSessions(call,()=>{for(const update of listeners)update()},options)
    registry.subscribe=update=>{
      listeners.add(update)
      return ()=>listeners.delete(update)
    }
    return registry
  })
  useLayoutEffect(()=>{
    if(!enabled)return
    const changed=({detail})=>{if(detail)sessions.status(detail)}
    window.addEventListener('nexus-wa-status',changed)
    window.addEventListener('nexus-lock',sessions.lock)
    window.addEventListener('offline',sessions.offline)
    window.addEventListener('online',sessions.online)
    if(!navigator.onLine)sessions.offline()
    sessions.restore().catch(()=>{})
    return ()=>{
      window.removeEventListener('nexus-wa-status',changed)
      window.removeEventListener('nexus-lock',sessions.lock)
      window.removeEventListener('offline',sessions.offline)
      window.removeEventListener('online',sessions.online)
      sessions.lock()
    }
  },[enabled])
  return sessions
}

// Web status belongs to the workbench, not to the entire unlocked app.
// In the transcript view only the open-page count can change the switch.
export function useWebUpdates(sessions,countOnly=false) {
  const [,render]=useReducer(n=>n+1,0)
  useLayoutEffect(()=>{
    let previous=sessions.count
    return sessions.subscribe(()=>{
      if(countOnly&&sessions.count===previous)return
      previous=sessions.count
      render()
    })
  },[sessions,countOnly])
}

// This effect owns only the visible rectangle. Switching accounts, opening a
// modal or leaving the module hides it without terminating the browser.
export function useWebChannel(host, identity) {
  const [problem,setProblem]=useState(null)
  useLayoutEffect(()=>{
    setProblem(null)
    if(!identity)return
    const {view}=identity
    let disposed=false,previous='',frame,retries=0,placing=false,redraw=false
    const fail=error=>{if(!disposed)setProblem({view,error})}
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
      call('web.place',{...identity,rect}).then(result=>{
        if (disposed)return
        if (result.hidden){previous='';return}
        if (next!==previous)return
        if (result.placed!==false){retries=0;setProblem(null)}
        else if (++retries<=3)redraw=true
        else fail('无法显示网页，请调整窗口大小后重新打开。后台采集不受影响。')
      }).finally(()=>{
        placing=false
        if(redraw){redraw=false;schedule(true)}
      }).catch(e=>fail(e.message))
    }
    let forced=false
    function schedule(force=false) {
      if (disposed)return
      // A subsequent DOM mutation must not cancel a forced retry after WinUI
      // deferred the first placement while measuring the window.
      forced ||= force
      if(frame!=null)return
      frame=requestAnimationFrame(()=>{
        frame=null
        const retry=forced
        forced=false
        place(retry)
      })
    }
    const resize=()=>{hide();schedule(true)}
    const check=()=>{if(!placement(host.current))hide();else schedule()}
    const changed=({detail})=>{
      if(disposed || !detail)return
      if(detail.state==='layout' && !detail.view){resize();return}
      if(detail.view!==view)return
      if(detail.state==='activity')window.dispatchEvent(new Event('nexus-web-activity'))
      if(detail.state==='layout')resize()
      if(detail.state==='ready')schedule(true)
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
    schedule()
    function stop(){
      if(disposed)return
      disposed=true
      size.disconnect()
      overlay.disconnect()
      cancelAnimationFrame(frame)
      document.removeEventListener('visibilitychange',resize)
      window.removeEventListener('resize',resize)
      window.removeEventListener('scroll',check,true)
      window.removeEventListener('nexus-wa-status',changed)
      window.removeEventListener('nexus-lock',stop)
      hide()
    }
    return stop
  },[identity])
  return problem && identity?.view===problem.view ? problem.error : ''
}
