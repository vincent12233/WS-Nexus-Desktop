import { useState } from 'preact/hooks'
import { LegacyDatabase, useLegacyDatabase } from './legacy-database.jsx'
import { Empty, Pager } from './modules.jsx'
import { Search } from './icons.js'

export function LegacyRosters({run,monitor,access,setError,preview}) {
  const [search,query]=useState('')
  const [offset,page]=useState(0)
  const [progress,setProgress]=useState('')
  const database=useLegacyDatabase({domain:'rosters',run,setProgress,inspectArgs:access,
    clearError:()=>{setError('');page(0);query('')}})
  const groups=database.db.info?.groups||[]
  const term=search.trim().toLowerCase()
  const matches=groups.filter(g=>g.key.includes(term)||g.title.toLowerCase().includes(term))
  function review(rosterId){
    run(async()=>{
      setProgress('正在核对成员身份和原观察时间')
      try {await preview(await database.read('roster',{...access,rosterId}))}
      finally {setProgress('')}
    })
  }
  return <div class="grp-legacy">
    <div class="grp-summary">
      <strong>专用监控号 · {monitor.name}</strong>
      <p>只核对同一来源账号的在群名册。有效号码可能新建客户，写入前请检查人数和归属。名册缺人不会生成退群记录。</p>
    </div>
    <LegacyDatabase state={database}>
      <div class="grp-line">
        <strong>可选群组 {groups.length}</strong>
        <label class="find"><Search/><input type="search" aria-label="搜索旧库群组" placeholder="群名或群编号" value={search}
          onInput={e=>{query(e.currentTarget.value);page(0)}}/></label>
      </div>
      {matches.length?<><div class="module-table grp-preview">
        <table aria-label="旧库在群名册">
          <thead><tr><th>群名称与编号</th><th>记录</th><th>核对</th></tr></thead>
          <tbody>{matches.slice(offset,offset+30).map(g=>
            <tr key={g.id}><td>{g.title}<small>{g.key}</small></td><td>{g.count} 条</td>
              <td>{g.count>10000?'超过一万行，请用导出表分批核对':<button class="link" onClick={()=>review(g.id)}>预览名册</button>}</td>
            </tr>
          )}</tbody>
        </table>
      </div><Pager offset={offset} total={matches.length} limit={30} onChange={page}/></>:
      <Empty>{groups.length?'未找到匹配群组':'没有可用的在群记录，请核对来源账号和完整群编号。'}</Empty>}
    </LegacyDatabase>
    {progress&&<p role="status">{progress}</p>}
  </div>
}
