using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

// The preview runs the same customer and activity writes inside a transaction that is always rolled back.
// This lets an earlier business row refer to a customer introduced later in the same file.
public static class MixedImport
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS mixed_batch(
            batch INTEGER PRIMARY KEY REFERENCES crm_batch(id),business INTEGER UNIQUE REFERENCES ws_ledger_batch(id),
            active INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE IF NOT EXISTS mixed_line(
            batch INTEGER REFERENCES mixed_batch(batch),position INTEGER,summary TEXT NOT NULL,
            customer INTEGER,task INTEGER,visit INTEGER,PRIMARY KEY(batch,position)) WITHOUT ROWID;
        """;

    public static object Run(SqliteConnection db,string action,JsonElement args)
    {
        using var tx=db.BeginTransaction(deferred:action=="mixed.details");
        var store=new Store(db,tx);
        var result=action switch {
            "mixed.preview" => store.Import(args,false),
            "mixed.apply" => store.Import(args,true),
            "mixed.undo" => store.Undo(args.Int("batch")),
            "mixed.details" => store.Details(args),
            _=>throw new ArgumentException("未知混合导入操作")
        };
        if(action=="mixed.preview") tx.Rollback();
        else tx.Commit();
        return result;
    }

    sealed record Plan(string status,string reason="",string name="",int id=0,int version=0,JsonElement? changes=null);

    sealed class Store(SqliteConnection db,SqliteTransaction tx)
    {
        readonly ModuleDb sql=new(db,tx);
        JsonElement Crm(string op,object args)=>JsonSerializer.SerializeToElement(
            Customers.InTransaction(db,tx,"customers."+op,JsonSerializer.SerializeToElement(args)));
        JsonElement Biz(string op,object args,int? batch=null)=>JsonSerializer.SerializeToElement(
            Business.InTransaction(db,tx,"business."+op,JsonSerializer.SerializeToElement(args),batch));
        static InvalidOperationException Changed()=>new("资料已经变化，请重新预览后再操作。");

        Plan Matched(int id,string reason)=>sql.Rows(
            "SELECT name,version FROM ws_customer WHERE id=$p0 AND archived=0",
            r=>new Plan("新增",reason,r.GetString(0),id,r.GetInt32(1)),id).Single();

        readonly Dictionary<string,int> visitRefs=new(StringComparer.OrdinalIgnoreCase);

        Plan Follow(JsonElement row,bool task,out int? taskId,out int? visitId)
        {
            taskId=visitId=null;
            try
            {
                int customer=Biz("match",row).Int("customer");
                if(task)
                {
                    var title=row.Text("title");
                    var due=row.Text("due");
                    if(sql.Id("SELECT 1 FROM ws_task WHERE customer=$p0 AND title=$p1 AND due=$p2",customer,title,due)>0)
                        return new("重复","该客户已有相同日期和内容的任务");
                    taskId=Biz("task",new {customer,title,due,owner=row.Text("owner"),priority=row.Text("priority"),source="混合导入"}).Int("id");
                    return Matched(customer,"跟进任务 · "+title);
                }
                var stamp=row.Text("stamp",19,row.Text("day")).Replace('T',' ');
                if(stamp=="") throw new ArgumentException("请填写实际跟进日期");
                if(stamp.Length==10) stamp+=" 00:00:00";
                if(stamp.Length==16) stamp+=":00";
                var result=row.Text("result",2000);
                var account=row.Text("account");
                int same=(int)sql.Id("SELECT id FROM ws_visit WHERE customer=$p0 AND stamp=$p1 AND details=$p2 AND account=$p3",
                    customer,stamp,result,account);
                string reference=row.Flag("fromDatabase")?row.Text("reference",128):"";
                if(row.Flag("fromDatabase") && reference=="")return new("异常","回访缺少原始编号。");
                if(visitRefs.TryGetValue(reference,out int previous) && previous!=same)
                    return new("异常","该回访编号的客户、时间或内容有变化，请核实原记录。");
                if(same>0)return new("重复","此条跟进结果已经登记");
                visitId=Biz("visit",new {customer,stamp,result,account}).Int("id");
                if(reference!="")visitRefs[reference]=visitId.Value;
                return Matched(customer,"回访记录 · "+stamp);
            }
            catch(ArgumentException e) {return new("异常",e.Message);}
        }

        public object Import(JsonElement args,bool commit)
        {
            var input=args.GetProperty("rows").EnumerateArray().ToArray();
            int size=input.Length;
            if(size is <1 or >5000) throw new ArgumentException("混合资料每批可导入 1 至 5000 行");
            var plans=new Plan[size];
            List<int> people=[],entries=[],follow=[];
            var tasks=new int?[size];
            var visits=new int?[size];
            if(input.Any(r=>r.Flag("fromDatabase") && r.Text("kind")=="baseline"))
                throw new ArgumentException("旧库名册请从群组监控单独导入。");
            if(input.Any(r=>r.Text("kind") is "手机号登记" or "号码台账"))
                throw new ArgumentException("请在独立的手机号登记页面导入台账");
            var blocked=Customers.LegacyEntryIssues(sql,input);
            for(int i=0;i<size;i++)
            {
                var row=input[i];
                var kind=row.Text("kind");
                if(row.Flag("skip") || row.Flag("fromDatabase") && row.Text("transferIssue")!="")
                {
                    plans[i]=new("跳过",row.Text("transferIssue",200,"已手动跳过"));
                    continue;
                }
                if(blocked.TryGetValue(i,out var reason)){plans[i]=new("异常",reason);continue;}
                if(row.Flag("fromDatabase") && kind is not ("客户" or "跟票" or "入金" or "报名" or "开户" or "跟进"))
                    throw new ArgumentException("旧库中没有可迁移的该类记录。");
                switch(kind)
                {
                    case "" or "客户" or "主档":people.Add(i);break;
                    case "跟票" or "入金" or "报名" or "开户":entries.Add(i);break;
                    case "跟进" or "回访" or "回访记录" or "任务":follow.Add(i);break;
                    default:plans[i]=new("待分类","请核对资料类型");break;
                }
            }

            int batch=0,count=0,issues=0;
            int? business=null;
            string profiles="";
            List<string> signatures=[];
            if(people.Count>0)
            {
                var records=people.Select(i=>input[i]).ToArray();
                var result=Crm("preview",new {rows=records});
                profiles=result.Text("revision");
                var view=result.GetProperty("rows").EnumerateArray().ToArray();
                for(int i=0;i<people.Count;i++) plans[people[i]]=view[i].Deserialize<Plan>()!;
                if(people.Any(i=>plans[i].status is "新增" or "补齐" || plans[i].status=="异常" && input[i].Int("issueId")==0))
                {
                    var applied=Crm("apply",new {rows=records,revision=profiles});
                    batch=applied.Int("batch");
                    count=applied.Int("count");
                    issues=applied.Int("issues");
                }
            }
            if(batch==0) batch=(int)sql.Id("INSERT INTO crm_batch(verb) VALUES('混合导入') RETURNING id");
            void ImportEntries(List<int> positions,bool stage)
            {
                var records=positions.Select(i=>input[i]).ToArray();
                var result=Biz("preview",new {rows=records,mixed=true});
                string signature=result.Text("signature");
                signatures.Add(signature);
                foreach(var issue in result.GetProperty("issues").EnumerateArray())
                {
                    string reason=issue.Text("reason");
                    bool duplicate=reason.Contains("重复") || reason.Contains("已有相同");
                    plans[positions[issue.Int("line")-1]]=new(duplicate?"重复":"异常",reason);
                }
                var view=result.GetProperty("rows").EnumerateArray().ToArray();
                int accepted=0;
                foreach(int i in positions)
                {
                    if(plans[i]!=null) continue;
                    var item=view[accepted++];
                    plans[i]=Matched(item.Int("customer"),item.Text("title")+" · "+item.Text("day")+" · "+item.Text("status"));
                }
                if((commit || stage) && accepted>0)
                    business=Biz("apply",new {rows=records,signature},business).Int("batch");
            }
            // Resolve linked deposits against the real opening IDs, even if the files arrived in
            // reverse order. Preview rolls back the staged openings. Commit uses one undo batch.
            if(entries.Any(i=>input[i].Text("kind")=="入金" && input[i].Text("openingReference")!=""))
            {
                var openings=entries.FindAll(i=>input[i].Text("kind")=="开户");
                if(openings.Count>0)
                {
                    ImportEntries(openings,true);
                    entries.RemoveAll(i=>input[i].Text("kind")=="开户");
                }
            }
            if(entries.Count>0) ImportEntries(entries,false);
            if(follow.Any(i=>input[i].Flag("fromDatabase")))
                foreach(var prior in sql.Rows("""
                    SELECT json_extract(l.summary,'$.reference'),l.visit
                    FROM mixed_line l JOIN mixed_batch b ON b.batch=l.batch AND b.active=1
                    WHERE l.visit IS NOT NULL AND json_extract(l.summary,'$.reference')<>''
                    """,r=>(reference:r.GetString(0),visit:r.GetInt32(1))))
                    visitRefs[prior.reference]=prior.visit;
            foreach(int i in follow)
                plans[i]=Follow(input[i],input[i].Text("kind")=="任务",out tasks[i],out visits[i]);

            // Re-opening the same file after migrating missing customers or openings can
            // resolve the original review. Never consume a row with different source data.
            var reviews=input.Select(r=>r.Int("issueId")).ToArray();
            var retry=Enumerable.Range(0,size).Where(i=>reviews[i]==0 && input[i].Flag("fromDatabase") &&
                input[i].Text("kind")!="客户" && plans[i].status is "异常" or "新增").ToArray();
            if(retry.Length>0)
            {
                var sources=retry.ToDictionary(i=>i,i=>input[i].GetRawText());
                var pending=sql.Rows("""
                    SELECT source,min(id) FROM crm_issue WHERE status='待复核' AND
                        source IN (SELECT value FROM json_each($p0)) GROUP BY source
                    """,r=>(source:r.GetString(0),id:r.GetInt32(1)),JsonSerializer.Serialize(sources.Values))
                    .ToDictionary(p=>p.source,p=>p.id);
                foreach(var (i,source) in sources)
                    if(pending.TryGetValue(source,out reviews[i]) && plans[i].status=="异常")
                        plans[i]=new("跳过","已在待复核中 · "+plans[i].reason);
            }
            string revision=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {input,plans,profiles,signatures,reviews})));
            if(!commit) return new {rows=plans,revision};
            if(args.Text("revision")!=revision) throw Changed();

            sql.Exec("INSERT INTO mixed_batch(batch,business) VALUES($p0,$p1)",batch,business);
            var customers=people.ToHashSet();
            for(int i=0;i<size;i++)
            {
                var row=input[i];
                var plan=plans[i];
                if(!customers.Contains(i))
                {
                    int issue=reviews[i];
                    if(plan.status=="新增")
                    {
                        if(issue>0 && sql.Exec("UPDATE crm_issue SET status=$p1 WHERE id=$p0 AND status='待复核'",issue,"已处理 #"+batch)!=1)
                            throw Changed();
                        count++;
                    }
                    else if(issue==0 && plan.status is "异常" or "待分类")
                    {
                        sql.Exec("INSERT INTO crm_issue(batch,source,reason) VALUES($p0,$p1,$p2)",batch,row.GetRawText(),plan.reason);
                        issues++;
                    }
                }
                var summary=JsonSerializer.Serialize(new {
                    kind=row.Text("kind",80,"客户"),name=plan.name==""?row.Text("name",2000):plan.name,
                    phone=row.Text("phone",2000),line=row.Int("line",i+1),sheet=row.Text("sheet",500),
                    sourceId=row.Flag("fromDatabase")?row.Text("sourceId"):"",
                    customerSourceId=row.Flag("fromDatabase")?row.Text("customerSourceId"):"",
                    reference=row.Flag("fromDatabase")?row.Text("reference"):"",
                    sourcePart=row.Flag("fromDatabase")?row.Text("sourcePart"):"",
                    title=row.Text("title",2000),plan.status,plan.reason
                });
                sql.Exec("INSERT INTO mixed_line VALUES($p0,$p1,$p2,$p3,$p4,$p5)",batch,i,summary,plan.id,tasks[i],visits[i]);
            }
            if(count+issues==0) throw new ArgumentException("没有需要写入的记录");
            sql.Exec("UPDATE crm_batch SET verb='混合导入',count=$p1 WHERE id=$p0",batch,count);
            sql.Log("混合导入",$"批次 #{batch} · 写入 {count} 行，待复核 {issues} 行");
            return new {batch,count,issues};
        }

        public object Details(JsonElement a)
        {
            int batch=a.Int("batch");
            string query=a.Text("query");
            const string filter="""
                FROM mixed_line WHERE batch=$p0 AND ($p1='' OR
                  instr(lower(json_extract(summary,'$.sourceId')),lower($p1)) OR
                  instr(lower(json_extract(summary,'$.customerSourceId')),lower($p1)) OR
                  instr(lower(json_extract(summary,'$.reference')),lower($p1)) OR
                  instr(lower(json_extract(summary,'$.name')),lower($p1)) OR
                  instr(json_extract(summary,'$.phone'),$p1))
                """;
            return new {
                total=sql.Id("SELECT count(*) "+filter,batch,query),
                rows=sql.Rows("SELECT summary "+filter+" ORDER BY position LIMIT 50 OFFSET $p2",
                    r=>JsonSerializer.Deserialize<JsonElement>(r.GetString(0)),batch,query,a.Int("offset"))
            };
        }

        public object Undo(int batch)
        {
            if(sql.Exec("UPDATE mixed_batch SET active=0 WHERE batch=$p0 AND active=1",batch)!=1 ||
                sql.Id("SELECT 1 FROM crm_issue WHERE batch=$p0 AND status LIKE '已处理 #%'",batch)>0) throw Changed();
            int business=(int)sql.Id("SELECT business FROM mixed_batch WHERE batch=$p0",batch);
            if(business>0) Biz("undo",new {batch=business});
            foreach(var line in sql.Rows("""
                SELECT customer,coalesce(task,0),coalesce(visit,0) FROM mixed_line
                WHERE batch=$p0 AND (task IS NOT NULL OR visit IS NOT NULL)
                """,r=>(customer:r.GetInt32(0),task:r.GetInt32(1),visit:r.GetInt32(2)),batch))
            {
                int removed=line.task>0
                    ?sql.Exec("DELETE FROM ws_task WHERE id=$p0 AND customer=$p1 AND version=1 AND status='待跟进'",line.task,line.customer)
                    :sql.Exec("DELETE FROM ws_visit WHERE id=$p0 AND customer=$p1 AND task IS NULL",line.visit,line.customer);
                if(removed!=1) throw Changed();
            }
            int count=(int)sql.Id("SELECT count FROM crm_batch WHERE id=$p0",batch);
            Crm("undo",new {batch});
            return new {count};
        }
    }
}
