using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nexus;

public static partial class Assistant
{
    internal const string FillVerb="私聊批量补空";
    sealed record FillItem(int id,int customer,string name,string field,string account);

    // All assistants matching this phone must finish suggesting before checking for conflicts.
    // Require both parts of the original exchange to have been opted in and linked in this batch.
    static void FillLinked(ModuleDb sql,int customer,int before)
    {
        var ids=sql.Rows("""
            SELECT f.id FROM ws_message m CROSS JOIN as_fact f ON f.message=m.id
            JOIN ws_thread t ON t.id=m.thread JOIN maintenance_account a ON a.code=t.account
            JOIN as_pending p ON p.message=m.id JOIN as_pending q ON q.message=f.question
            JOIN wa_fill_source answer ON answer.pending=p.id AND answer.generation=a.generation
            JOIN wa_fill_source question ON question.pending=q.id AND question.generation=a.generation
            WHERE t.customer=$p0 AND m.id>$p1 AND f.question>$p1 AND f.result IS NULL
              AND answer.auto_fill=1 AND question.auto_fill=1
            """,r=>r.GetInt32(0),customer,before);
        if(ids.Count==0)return;
        var facts=ReadFacts(sql,[..ids]);
        var grants=FillPermissions(sql,facts);
        var conflicts=FillConflicts(sql,facts);
        var approved=facts.Where(f=>grants[f.thread].archive && !conflicts.Contains((f.customer,f.field)) &&
            AutomaticCandidate(sql,f,grants[f.thread]))
            .DistinctBy(f=>f.field).ToArray();
        if(approved.Length==0)return;
        int batch=NewFillBatch(sql,approved);
        WriteFill(sql,batch,approved,false);
        sql.Log("关联私聊后自动补空",$"批次 #{batch} · {approved.Length} 项");
    }

    // A deliberately cleared CRM field is still reviewable but must not be
    // silently restored by either the local linker or an automated model run.
    static bool AutomaticCandidate(ModuleDb sql,Fact f,FillPermission grant) =>
        CheckCandidate(sql,f,grant)=="" && !SensitivePair(f) && ExplicitPair(f.field,f.questionText,f.body) &&
        sql.Id("""
            SELECT 1 FROM crm_history h WHERE h.customer=$p0 AND CASE WHEN json_valid(h.detail) THEN
                json_extract(h.detail,'$.'||$p1||'[0]')<>'' AND json_extract(h.detail,'$.'||$p1||'[1]')='' END
            LIMIT 1
            """,f.customer,f.field)==0;

    static object Fill(ModuleDb sql,JsonElement args)
    {
        var op=args.Text("op");
        if(op=="history")
        {
            var rows=sql.Rows("""
                SELECT id,count,stamp,undone,moves,(SELECT count(*) FROM crm_change WHERE batch=b.id)
                FROM crm_batch b WHERE verb=$p0 ORDER BY id DESC LIMIT 20 OFFSET $p1
                """,r=>new {batch=r.GetInt32(0),count=r.GetInt32(1),stamp=r.GetString(2),undone=r.GetBoolean(3),
                    items=JsonSerializer.Deserialize<FillItem[]>(r.GetString(4)),customers=r.GetInt32(5)},FillVerb,args.Int("offset"));
            return new {rows,total=sql.Id("SELECT count(*) FROM crm_batch WHERE verb=$p0",FillVerb)};
        }
        if(op is not ("preview" or "apply" or "undo")) throw new ArgumentException("请选择补档操作。");
        bool apply=op=="apply";
        if(op!="preview" && !args.Flag("confirm")) throw new ArgumentException("请先确认本次操作。");
        if(op=="undo") return UndoFill(sql,args.Int("batch"));

        if(!args.TryGetProperty(apply?"rows":"ids",out var list) || list.ValueKind!=JsonValueKind.Array ||
            list.GetArrayLength() is <1 or >50) throw new ArgumentException("请从当前页选择 1 到 50 项重新预览。");
        var keys=new Dictionary<int,string>();
        foreach(var entry in list.EnumerateArray())
        {
            if(apply && entry.ValueKind!=JsonValueKind.Object) throw PreviewChanged();
            var number=apply && entry.TryGetProperty("id",out var id)?id:entry;
            if(number.ValueKind!=JsonValueKind.Number || !number.TryGetInt32(out int value) || value<1 ||
                !keys.TryAdd(value,apply?entry.Text("token"):"")) throw PreviewChanged();
        }

        var facts=ReadFacts(sql,[..keys.Keys]).ToDictionary(f=>f.id);
        if(facts.Count!=keys.Count) throw PreviewChanged();
        var permissions=FillPermissions(sql,facts.Values);
        var conflicts=FillConflicts(sql,facts.Values);
        var owner=(byte[])sql.Scalar("SELECT owner FROM maintenance_local WHERE id=1")!;
        var seen=new HashSet<(int,string)>();
        var rowsToShow=new List<object>();
        foreach(var (id,token) in keys)
        {
            var f=facts[id];
            var access=permissions[f.thread];
            string blocked=CheckCandidate(sql,f,access);
            if(blocked=="" && conflicts.Contains((f.customer,f.field))) blocked="同一客户的答案有冲突，请逐项核对";
            if(blocked=="" && !seen.Add((f.customer,f.field))) blocked="同一客户的相同答案重复";
            // A receipt binds the displayed original messages and profile to this workspace and authorization.
            string proof=blocked==""?Convert.ToHexString(HMACSHA256.HashData(owner,
                JsonSerializer.SerializeToUtf8Bytes(new {purpose="fill-v1",f,access}))):"";
            if(apply)
            {
                if(blocked!="" || proof!=token) throw PreviewChanged();
            }
            else rowsToShow.Add(new {id,customerId=f.customer,f.name,f.phone,f.account,question=f.questionText,
                f.asked,answer=f.body,time=f.stamp,f.field,f.suggestion,f.current,f.reason,blocked,token=proof});
        }
        if(!apply) return new {rows=rowsToShow};
        return WriteFill(sql,NewFillBatch(sql,facts.Values),facts.Values,false);

        static InvalidOperationException PreviewChanged()=>new("资料、授权、选择或证据已变化，请重新预览。");
    }

    // Start with the selected customers' threads, even when many unrelated facts are pending.
    static HashSet<(int,string)> FillConflicts(ModuleDb sql,IEnumerable<Fact> facts) => sql.Rows("""
            WITH people AS (SELECT value FROM json_each($p0)), suggestions AS (
                SELECT t.customer,f.field,f.suggestion FROM ws_thread t
                CROSS JOIN ws_message m ON m.thread=t.id CROSS JOIN as_fact f ON f.message=m.id
                WHERE f.result IS NULL AND t.customer IN people
                UNION ALL
                SELECT t.customer,r.field,r.suggestion FROM ws_thread t CROSS JOIN ws_review r ON r.thread=t.id
                WHERE r.result IS NULL AND t.customer IN people
            )
            SELECT customer,field FROM suggestions WHERE suggestion<>'' GROUP BY customer,field
            HAVING min(suggestion)<>max(suggestion)
            """,r=>(r.GetInt32(0),r.GetString(1)),JsonSerializer.Serialize(facts.Select(f=>f.customer).Distinct())).ToHashSet();

    static int NewFillBatch(ModuleDb sql,ICollection<Fact> facts)
    {
        var items=facts.Select(f=>new FillItem(f.id,f.customer,f.name,f.field,f.account));
        return (int)sql.Id("INSERT INTO crm_batch(verb,count,moves) VALUES($p0,$p1,$p2) RETURNING id",
            FillVerb,facts.Count,JsonSerializer.Serialize(items));
    }

    sealed record FillPermission(int thread,bool allowed,long revision,long generation,bool archive,bool model,bool identified)
    {
        public bool CanUse(Fact f)=>allowed && (!f.archived || archive);
    }

    static Dictionary<int,FillPermission> FillPermissions(ModuleDb sql,IEnumerable<Fact> facts) => sql.Rows($"""
        SELECT t.id,t.account<>'' AND (a.code IS NULL OR (a.enabled AND a.scope='all' AND a.role='assistant' AND a.binding<>'')),
            coalesce(a.revision,0),coalesce(a.generation,0),coalesce(h.archive,0),coalesce(h.model,0),
            {EligiblePhone} AND {UniqueProfile}
        FROM ws_thread t JOIN ws_customer c ON c.id=t.customer
        LEFT JOIN maintenance_account a ON a.code=t.account LEFT JOIN as_auth h ON h.account=t.account
        WHERE t.id IN (SELECT value FROM json_each($p0))
        """,r=>new FillPermission(r.GetInt32(0),r.GetBoolean(1),r.GetInt64(2),r.GetInt64(3),r.GetBoolean(4),
            r.GetBoolean(5),r.GetBoolean(6)),JsonSerializer.Serialize(facts.Select(x=>x.thread).Distinct())).ToDictionary(p=>p.thread);

    static string CheckCandidate(ModuleDb sql,Fact f,FillPermission access)
    {
        if(f.result!="") return "已处理";
        if(f.locked) return "资料已锁定";
        if(Maintenance.IsExcluded(sql,f.phone)) return "号码已排除";
        if(!access.CanUse(f)) return "账号已停用或缺少授权";
        if(!access.identified) return "客户号码缺失或归属有冲突";
        if(f.current!="") return "已有资料";
        if(f.field=="" || f.suggestion.Length is 0 or >120 ||
            f.field is "job" or "city" && Regex.IsMatch(f.suggestion,
                @"[\r\n]|\b(or|maybe|unsure|perhaps|unknown|probably|not sure|don['’]?t know)\b|可能|不确定|不知道|或者|也许|不清楚|शायद|पता नहीं",
                RegexOptions.IgnoreCase)) return "答案不明确，请逐项核对";
        try
        {
            if(CheckEvidence(sql,f)?.Field!=f.field) return "原问答证据已变化";
        }
        catch(InvalidOperationException) {return "证据来源或授权已变化";}
        return "";
    }

    static object UndoFill(ModuleDb sql,int batch)
    {
        var saved=sql.Rows("SELECT moves,fingerprint FROM crm_batch WHERE id=$p0 AND verb=$p1 AND undone=0",
            r=>new {items=JsonSerializer.Deserialize<FillItem[]>(r.GetString(0))!,digest=r.GetString(1)},batch,FillVerb)
            .SingleOrDefault() ?? throw new InvalidOperationException("批次不存在或已撤销。");
        var facts=ReadFacts(sql,saved.items.Select(x=>x.id).ToArray());
        var permissions=FillPermissions(sql,facts);
        if(Digest(JsonSerializer.Serialize(facts))!=saved.digest ||
            facts.Any(f=>!permissions[f.thread].CanUse(f) || Maintenance.IsExcluded(sql,f.phone)))
            throw new InvalidOperationException("客户资料、证据或授权已变化，无法整批撤销。");
        return WriteFill(sql,batch,facts,true);
    }

    // Assistant.Run owns the transaction. All decisions and the audit batch commit or roll back together.
    static object WriteFill(ModuleDb sql,int batch,ICollection<Fact> facts,bool undo)
    {
        int customers=0;
        foreach(var group in facts.GroupBy(f=>f.customer))
        {
            foreach(var f in group)
                WriteFact(sql,f,undo?"undo":"accept",f.field,undo?f.original:f.suggestion,batch:batch);
            var version=group.First().version;
            if(sql.Exec("UPDATE ws_customer SET version=version+1 WHERE id=$p0 AND version=$p1",group.Key,version)!=1)
                throw new InvalidOperationException("客户资料已变化，请重新核对。");
            if(!undo)
                sql.Exec("INSERT INTO crm_change(batch,customer,version,previous) VALUES($p0,$p1,$p2,$p3)",
                    batch,group.Key,version+1,JsonSerializer.Serialize(group.ToDictionary(f=>f.field,f=>f.current)));
            customers++;
        }
        int count=facts.Count;
        if(undo) sql.Exec("UPDATE crm_batch SET undone=1 WHERE id=$p0",batch);
        else
        {
            var saved=ReadFacts(sql,facts.Select(f=>f.id).ToArray());
            sql.Exec("UPDATE crm_batch SET fingerprint=$p1 WHERE id=$p0",batch,Digest(JsonSerializer.Serialize(saved)));
        }
        sql.Log(undo?"撤销"+FillVerb:FillVerb,$"批次 #{batch} · {customers} 位客户 · {count} 项");
        return new {batch,count,customers};
    }
}
