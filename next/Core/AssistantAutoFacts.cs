using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Nexus;

public static partial class Assistant
{
    // Only the four text fields are sent. The evidence and identity stay inside this workspace.
    sealed record AutoPair(string Question,string Answer,string Field,string Value);
    sealed record AutoPage(int Thread,int After,string Proof,AutoPair[] Pairs,[property:JsonIgnore] Fact[] Facts);

    static bool SensitivePair(Fact f)=>SensitiveText(f.questionText+"\n"+f.body);

    static bool SensitiveText(string value)
    {
        var text=value.Normalize(NormalizationForm.FormKC);
        // Includes separated and non-ASCII digits. Ages and durations can use up to three.
        return text.Count(char.IsNumber)>3 || Regex.IsMatch(text,
            @"[@:/\\_=]|https?|www\.|\b(?:otp|pin|password|passcode|api ?key|token|bearer|secret)\b|sk-|gsk-|AIza|验证码|密码|口令|密钥|私钥|पासवर्ड|ओटीपी",
            RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    }

    static AutoPage? AutoCandidates(ModuleDb sql,AutoGrant plan,int after,int through,int ceiling)
    {
        // The scan cursor uses message IDs even when an earlier import created the facts out of order.
        var ids=sql.Rows($"""
            SELECT f.id FROM ws_message m CROSS JOIN as_fact f ON f.message=m.id
            CROSS JOIN ws_thread t ON t.id=m.thread CROSS JOIN ws_customer c ON c.id=t.customer
            WHERE m.id>$p0 AND m.id<=$p1 AND t.account=$p2 AND f.question>$p3 AND f.question<=$p4
            AND f.result IS NULL AND f.field<>'' AND instr(f.reason,' · 标注模型 ')=0 AND {EligiblePhone}
            """,r=>r.GetInt32(0),after,through,plan.Account,plan.Floor,ceiling);
        if(ids.Count==0)return null;
        var facts=ReadFacts(sql,[..ids]);
        var permissions=FillPermissions(sql,facts);
        var conflicts=FillConflicts(sql,facts);
        List<Fact> page=[];
        foreach(var f in facts.OrderBy(x=>x.message))
        {
            if((f.message<=plan.Through || f.question<=plan.Through) && !plan.Scope.Contains((f.thread,f.customer,f.phone)))continue;
            var grant=permissions[f.thread];
            if(!grant.archive || !grant.model || conflicts.Contains((f.customer,f.field)) ||
                CheckCandidate(sql,f,grant)!="" || SensitivePair(f) || !ExplicitPair(f.field,f.questionText,f.body))continue;
            if(page.Count>0 && f.thread!=page[0].thread)break;
            page.Add(f);
            if(page.Count==12)break;
        }
        if(page.Count==0)return null;
        int thread=page[0].thread;
        long latest=sql.Id("SELECT max(id) FROM ws_message WHERE thread=$p0",thread);
        var proof=Digest(JsonSerializer.Serialize(new {page,latest,grant=permissions[thread]}));
        return new(thread,page[^1].message,proof,
            page.Select(f=>new AutoPair(f.questionText,f.body,f.field,f.suggestion)).ToArray(),[..page]);
    }

    // The caller re-reads this page and checks its proof in the same transaction before saving.
    static (int filled,int batch) SaveAuto(ModuleDb sql,AutoPage page,string name,int[] selected,bool fill)
    {
        var facts=page.Facts;
        var account=facts[0].account;
        var identity=PrivateIdentity(sql,page.Thread,account);
        var ids=facts.SelectMany(f=>new[]{f.question,f.message}).Distinct().ToArray();
        var lines=Originals(sql,page.Thread,ids:ids);
        if(lines.Count!=ids.Length)throw new InvalidOperationException("问答原文或授权已变化，请重新核对。");
        lines.Reverse();
        var source=new Source(identity,"自动补档","",lines,[],0);
        int Index(int id)=>lines.FindIndex(m=>m.Id==id)+1;
        var fields=facts.Select(f=>new Suggestion(Index(f.question),Index(f.message),f.field,f.suggestion)).ToArray();
        var confirmed=selected.Select(i=>facts[i-1]).ToArray();
        var write=fill?confirmed.DistinctBy(f=>f.field).ToArray():[];
        int batch=write.Length>0?NewFillBatch(sql,write):0;
        string result=$"模型确认 {confirmed.Length} 项，"+(batch==0?"未自动写入。":$"已自动补空 {write.Length} 项，批次 #{batch}。");
        var reply=new Result(result,fields,confirmed.Select(f=>Index(f.message)).ToArray());
        string provider=RemoteProvider(name) is { } remote?remote.Name+" 在线":"本机";
        var request=sql.Id("""
            INSERT INTO as_request(thread,account,mode,prompt,context,answer,status,model)
            VALUES($p0,$p1,'资料提取','自动核对多语言私聊问答',$p2,$p3,'已转核对',$p4) RETURNING id
            """,page.Thread,account,SourcePrefix+JsonSerializer.Serialize(source),ResultPrefix+JsonSerializer.Serialize(reply),name);

        // Tag every submitted candidate, including abstentions. A later scan or undo must not bill it twice.
        foreach(var f in facts)
        {
            string decision=write.Contains(f)?$"自动补空 #{batch}":confirmed.Contains(f)?"模型确认，待人工核对":"模型未确认，待人工核对";
            string tag=$" · {provider}请求 #{request} · 标注模型 {name} · {decision}";
            sql.Exec("UPDATE as_fact SET reason=reason||$p1 WHERE id=$p0",f.id,tag);
        }
        if(batch>0)WriteFill(sql,batch,write,false);
        sql.Log("多语言自动补档",$"请求 #{request} · "+result,page.Thread);
        return (write.Length,batch);
    }
}
