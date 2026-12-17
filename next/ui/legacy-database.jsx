import { useEffect, useRef, useState } from 'preact/hooks'
import { call } from './api.js'
import { fileData } from './modules.jsx'
import { FileUp, Phone, Vault, Lock, Review, Users, Clipboard, TrendUp, CalendarCheck } from './icons.js'

const api=(method,args)=>call('legacy.'+method,args)

// Keep a single source available across preview, corrections and subsequent batches.
// Read one category at a time. The source stays in the unlocked desktop session.
export function useLegacyDatabase({run,clearError,setProgress,request,domain='crm',inspectArgs,allowMedia}) {
  const [db,update]=useState(domain==='crm'?null:{offset:0})
  const held=useRef(null)
  function release(){
    const job=held.current
    held.current=null
    if(job?.token)api('cancel',{token:job.token}).catch(()=>{})
  }
  useEffect(()=>release,[])
  function select(file){
    release();clearError()
    update(file===null?null:{file,ws:/\.wsbackup$/i.test(file?.name),offset:0})
  }
  function inspect(e){
    e.preventDefault()
    const form=e.currentTarget
    const {file,ws}=db
    run(async()=>{
      if(!file?.size||file.size>512*1024*1024)throw Error('请选择 512 MB 以内的完整副本。更大的文件请改用旧版导出表。')
      const job={token:''}
      held.current=job
      try {
        const size=file.size,step=768*1024,kind=ws?'ws':'zhike'
        for(let offset=0;offset<size;offset+=step){
          setProgress('正在本机读取 '+Math.floor(100*offset/size)+'%')
          const data=(await fileData(file.slice(offset,offset+step))).split(',')[1]
          if(held.current!==job)return
          const result=await api('chunk',{kind,domain,token:job.token,offset,size,data})
          if(held.current!==job){
            if(!job.token)await api('cancel',{token:result.token})
            return
          }
          job.token=result.token
        }
        setProgress('正在核对来源和资料库完整性')
        const credentials=ws?{password:form.elements.password.value,digest:form.elements.digest.value}:{}
        const includeMedia=ws&&domain==='chats'&&!!form.elements.includeMedia?.checked
        const info=await api('inspect',{...inspectArgs,token:job.token,...credentials,includeMedia})
        if(held.current===job) update({...db,info})
      } catch(e) {
        if(held.current===job){
          release()
          throw e
        }
      } finally {
        if(ws&&form.elements.password)form.elements.password.value=''
        setProgress('')
      }
    })
  }
  function choose(scope){
    run(async()=>{
      const job=held.current
      setProgress('正在核对'+scope+'记录')
      try {
        const info=await api('scope',{scope,token:job.token})
        if(held.current===job)update({...db,info,offset:0,activity:'',finished:false,keep:scope!=='客户'})
      } finally {setProgress('')}
    })
  }
  function preview(){
    run(async()=>{
      const job=held.current
      setProgress('正在读取本批记录')
      try {
        const {rows}=await api('page',{token:job.token,offset:db.offset,scope:db.info.scope,activity:db.activity})
        if(held.current===job)await request(rows)
      } finally {setProgress('')}
    })
  }
  const last=db?.info&&db.offset+db.info.pageSize>=db.info.eligible
  function advance(){
    if(last&&!db.keep)return false
    update({...db,offset:last?0:db.offset+db.info.pageSize,activity:'',finished:last})
    return true
  }
  const read=(action,args)=>api(action,{...args,token:held.current?.token})
  return {db,domain,allowMedia,select,inspect,choose,preview,advance,release,last,read,change:values=>{clearError();update({...db,...values})}}
}

export function LegacyDatabase({state,children}) {
  const {db,domain,select,inspect,choose,preview,change}=state
  const registry=domain==='registry',chats=domain==='chats',rosters=domain==='rosters'
  const {file,ws,info,offset}=db
  const scope=info?.scope
  const customers=scope==='客户',registration=!ws&&scope==='报名'
  const Mark={客户:Users,跟票:TrendUp,报名:CalendarCheck,入金:Vault}[scope]||Clipboard
  const tips={
    客户:'先迁移客户主档，再选择业务明细。已排除封存、删除或命中排除规则的主档。姓名和号码一致时只补空白。',
    开户:'请先迁移客户，再核对开户。有关联入金的，请先写入对应的开户原单。',
    入金:(ws?'有关联开户的，请先写入开户原单。':'')+'旧库已核实的入金迁入后仍需逐笔核实，核实前不计入业绩。',
    报名:ws?'保留原活动名称、报名渠道和回表日期。':'原库未记录活动名。本批只保留同一活动的报名，其余可在预览中跳过，分次迁入。',
    跟票:ws?'按原单保留产品、代码和申报数量。':'按产品和买卖日期分别列出明细，同一原单可拆成多条。多产品共用一个申报数量时，请先核对分配。',
    跟进:'只迁移已完成且有结果的回访。下次计划保留在回访记录中，不会创建待办。'
  }
  const pick=useRef(null)
  const label=ws?'WS Nexus · 换机包':'知客 6.1 · 资料库'
  return <div class="crm-legacy-db">
    <div class="toolbar">
      <input type="file" hidden ref={pick} accept=".wsbackup,.sqlite,.db,.sqlite3" onChange={e=>{
        const f=e.target.files[0]
        if(f)select(f)
        e.target.value=''
      }}/>
      <button class="btn" onClick={()=>pick.current.click()}><FileUp/>{file?'重新选择':'选择旧库副本'}</button>
      {domain==='crm'&&<button class="link" onClick={()=>select(null)}>返回导出表</button>}
    </div>
    {!file?<div class="crm-guide">
      <strong>WS Nexus</strong><span>在旧版普通工作区导出 .wsbackup 换机包。准备好换机口令和导出时显示的 SHA-256 校验码。</span>
      <strong>知客 6.1</strong><span>完全退出知客后，复制 workspace.sqlite。若同名的 -wal 或 -journal 日志仍有内容，请先回旧版核实，避免遗漏资料。</span>
    </div>:<>
      <div class="crm-source"><Vault/><div><strong>{label}</strong><small>{file.name} · {(file.size/1048576).toFixed(2)} MB</small></div>
        {info&&<small>资料库版本 {info.version} <br/>批次来源 {info.digest.slice(0,12)}</small>}
      </div>
      {!info?<form onSubmit={inspect}>
        {ws?<div class="form-grid">
          <label>换机口令<input type="password" autoComplete="off" name="password" required minLength={12}/></label>
          <label>来源 SHA-256<input name="digest" required pattern="[a-fA-F0-9]{64}" placeholder="旧版导出记录中的 64 位校验码" spellcheck={false}/></label>
        </div>:<p>请确认已完全退出知客，并且副本不依赖单独的日志文件。这里只读取所选文件，无法检查同目录下的日志。</p>}
        {ws&&chats&&<div class="old-approval">
          <label><input type="checkbox" name="includeMedia" disabled={!state.allowMedia}/>同时读取旧 WS 私聊附件</label>
          <small>{state.allowMedia?'仅限已关联客户。每件最多 8 MiB，每次最多 32 MiB。':'需先在助理授权中允许私聊附件。'}</small>
        </div>}
        <div class="form-actions"><button class="btn primary"><Review/>核对资料库</button></div>
      </form>:chats||rosters?children:<>
        <div class="crm-db-scope">
          {registry?<strong><Phone/>独立手机号登记</strong>:<label><Mark/>迁移内容
            <select aria-label="迁移内容" value={scope} onChange={e=>choose(e.currentTarget.value)}>
              <option value="客户">客户主档</option>
              <option value="跟票">跟票</option>
              <option value="报名">报名</option>
              {ws&&<option value="开户">开户</option>}
              <option value="入金">入金</option>
              {!ws&&<option value="跟进">回访记录</option>}
            </select>
          </label>}
          <div class="crm-source-counts" role="status">
            <span>{customers?'原库主档':'原始记录'} <b>{info.total}</b></span>
            {registry?<span>批次 <b>{Math.ceil(info.total/info.pageSize)}</b></span>:<>
              <span>可预览 <b>{info.eligible}</b></span><span>已排除 <b>{info.total-info.eligible}</b></span>
            </>}
          </div>
        </div>
        {db.finished&&<p role="status">上一批已保存。可切换迁移内容，继续使用此文件。</p>}
        <p>{registry?(info.total?'每批最多 500 条。保留原号码、前导零和区号，跨设备转移需要逐条确认。':'这份旧库中没有独立登记的手机号。'):tips[scope]}</p>
        {registration&&!!info.eligible&&<label class="field">报名活动名称
          <input required maxLength={150} value={db.activity} placeholder="填写本批活动名称" onInput={e=>change({activity:e.currentTarget.value})}/>
        </label>}
        {!!info.eligible&&<div class="form-actions">
          {info.eligible>info.pageSize&&<label>选择一批　<select value={offset} onChange={e=>change({offset:Number(e.target.value),activity:"",finished:false})}>
            {Array.from({length:Math.ceil(info.eligible/info.pageSize)},(_,i)=>{
              const start=i*info.pageSize
              return <option value={start}>第 {i+1} 批 · {start+1}–{Math.min(start+info.pageSize,info.eligible)} 条</option>
            })}
          </select></label>}
          <button class="btn primary" onClick={preview} disabled={registration&&!db.activity?.trim()}><Review/>{registry?'预览号码':customers?'预览客户':'预览明细'}</button>
        </div>}
      </>}
    </>}
    <p class="crm-privacy"><Lock/>单个文件最多 512 MB。仅在本机读取，确认前不会写入。{rosters?'仅按原记录核对在群成员，不读取群消息和登录资料。':chats?'只迁移已核对的私聊。知客只读文字，旧 WS 附件另行选择。群聊、登录资料和独立号码不导入。':registry?'只提取独立登记清单，不关联客户或业务，不导入登录资料。':'聊天、附件、登录资料和独立手机号登记不迁入。'}</p>
  </div>
}
