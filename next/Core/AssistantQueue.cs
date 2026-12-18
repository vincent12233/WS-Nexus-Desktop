using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nexus;

// The offline exchange keeps customer keys and source identities inside the encrypted workspace.
public static partial class Assistant
{
    const string SourcePrefix="local-v1\n";
    const string ReportPrefix="report-v1\n";
    record Report(string Scope,int CustomerId,string SummaryHash,string Body);
    static Report? ParseReport(string context) => context.StartsWith(ReportPrefix,StringComparison.Ordinal)
        ? JsonSerializer.Deserialize<Report>(context.AsSpan(ReportPrefix.Length)) : null;
    record Original(int Id,string Stamp,bool Outgoing,string Text);
    record Source(string Identity,string Kind,string Draft,List<Original> Lines,int[] ExtraQuestions,int Earlier)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? Reviewed { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public InboxAdvice? Advice { get; init; }
    }
    record Suggestion(int question,int reply,string field,string value);

    static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    static string Render(Source source) => string.Join("\n",source.Lines.Select((m,i)=>
        $"[{i+1}] {m.Stamp} · {(source.ExtraQuestions.Contains(m.Id)?"跨段提问":m.Outgoing?"助理":"客户")}：{m.Text}"));
    static Source? ParseSource(string context) => context.StartsWith(SourcePrefix,StringComparison.Ordinal)
        ? JsonSerializer.Deserialize<Source>(context.AsSpan(SourcePrefix.Length)) : null;
    static string Identity(int thread,int customer,string phone,string account,long generation) =>
        Digest($"{thread}/{customer}/{phone}/{account}/{generation}");

    static string PrivateIdentity(ModuleDb sql,int thread,string account)
    {
        var c=sql.Rows("""
            SELECT c.id,c.phone FROM ws_thread t JOIN ws_customer c ON t.customer=c.id
            WHERE t.id=$p0 AND t.account=$p1 AND c.archived=0
            """,r=>new {id=r.GetInt32(0),phone=r.GetString(1)},thread,account)
            .SingleOrDefault()??throw new InvalidOperationException("会话已停用或所属助理已变化。");
        Maintenance.RequireReceiver(sql,account,"assistant",c.phone);
        if(sql.Id("SELECT model FROM as_auth WHERE account=$p0",account)!=1)
            throw new InvalidOperationException("请在「助理授权」中允许 AI 分析当前助理的私聊。");
        return Identity(thread,c.id,c.phone,account,Maintenance.Generation(sql,account));
    }

    static void RequireDirection(ModuleDb sql,string account,bool outgoing) =>
        RequireDirection(sql.Scalar("SELECT mode FROM as_auth WHERE account=$p0",account) as string,outgoing);

    static void RequireDirection(string? mode,bool outgoing)
    {
        if(mode=="关闭" || mode=="只收" && outgoing || mode=="只发" && !outgoing)
            throw new InvalidOperationException("这类消息的翻译已关闭。可在「助理授权」里修改翻译方式。");
    }

    // A phone correction can leave older lines in the same thread. Do not reuse their text or translation.
    const string CurrentText=$"""
        {Workspace.AvailableEvidence}
        AND NOT EXISTS(SELECT 1 FROM as_meta WHERE message=m.id AND attachment IS NOT NULL)
        AND NOT EXISTS(SELECT 1 FROM as_pending p JOIN ws_thread t ON t.id=m.thread
            JOIN ws_customer c ON c.id=t.customer WHERE p.message=m.id
            AND (p.account<>t.account OR p.phone<>c.phone OR p.outgoing<>m.outgoing))
        """;

    static List<Original> Originals(ModuleDb sql,int thread,int before=0,int[]? ids=null)
    {
        var scope=ids!=null?"m.id IN(SELECT value FROM json_each($p1))":
            before>0?"(m.stamp,m.id)<(SELECT stamp,id FROM ws_message WHERE thread=$p0 AND id=$p1)":"1";
        return sql.Rows($"""
            SELECT m.id,m.stamp,m.outgoing,m.body FROM ws_message m
            WHERE m.thread=$p0 AND {scope} AND m.body<>'' AND {CurrentText}
            ORDER BY m.stamp DESC,m.id DESC LIMIT {ids?.Length??13}
            """,r=>new Original(r.GetInt32(0),r.GetString(1),r.GetBoolean(2),r.GetString(3)),
            thread,ids==null?before:JsonSerializer.Serialize(ids));
    }

    static Source SelectSource(ModuleDb sql,JsonElement args,int thread,string account,string mode,string prompt,out int earlier)
    {
        Workspace.RequireIdentity(sql,args);
        CheckBinding(sql,args,account);
        var identity=PrivateIdentity(sql,thread,account);
        int message=args.Int("messageId"),before=args.Int("before");
        if(args.Int("fromRequest") is >0 and var previous)
        {
            var saved=sql.Scalar("""
                SELECT context FROM as_request WHERE id=$p0 AND thread=$p1 AND account=$p2 AND mode=$p3
                AND status NOT IN ('已取消','已撤销')
                """,previous,thread,account,mode) as string;
            if(saved==null || ParseSource(saved) is not Source prior || prior.Identity!=identity ||
                prior.Earlier==0 || !Originals(sql,thread,ids:[prior.Earlier]).Any(prior.Lines.Contains))
                throw new InvalidOperationException("上一段的会话、授权或衔接消息已变化，请回到最新记录重新选取。");
        }
        bool translation=mode=="翻译";
        earlier=0;
        if(translation && message==0)
        {
            RequireDirection(sql,account,true);
            if(!args.Flag("useDraft")) return new(identity,"输入文字","",[],[],0);
            string draft=(string)sql.Scalar("SELECT draft FROM ws_thread WHERE id=$p0",thread)!;
            if(draft.Trim()=="" || prompt.Split('\n',2).ElementAtOrDefault(1)!=draft.Trim())
                throw new InvalidOperationException("原草稿已变更，请重新打开会话，或选择仅翻译输入文字。");
            return new(identity,"会话草稿",draft,[],[],0);
        }
        var lines=Originals(sql,thread,before,message>0?[message]:null);
        if(lines.Count==0) throw new InvalidOperationException("找不到可用的会话原文。附件、已清理的消息和变更前的证据无法参与分析。");
        int chars=0,count=0;
        while(count<Math.Min(12,lines.Count) && (chars+=lines[count].Text.Length)<=90000) count++;
        if(count==0) throw new InvalidOperationException("单条消息过长，请选取一段文字单独处理。");
        if(count<lines.Count)
        {
            lines.RemoveRange(count,lines.Count-count);
            earlier=lines[^1].Id;
        }
        lines.Reverse();
        if(translation) RequireDirection(sql,account,lines[0].Outgoing);
        var extra=new HashSet<int>();
        if(mode=="资料提取")
        {
            // A direct answer may straddle the page boundary. Quoted answers can refer farther back.
            foreach(var m in lines.Where(m=>!m.Outgoing && (m==lines[0] || m.Text.StartsWith('>'))))
                if(Evidence(sql,thread,m.Stamp,m.Id,m.Text)?.Question is int question && lines.All(x=>x.Id!=question))
                    extra.Add(question);
            if(extra.Count>0)
            {
                lines.AddRange(Originals(sql,thread,ids:[..extra]));
                lines=lines.OrderBy(m=>m.Stamp,StringComparer.Ordinal).ThenBy(m=>m.Id).ToList();
            }
        }
        return new(identity,message>0?"指定消息":"会话片段","",lines,[..extra],earlier);
    }

    static object Request(ModuleDb sql,JsonElement args,int thread,bool preview)
    {
        var mode=args.Text("mode");
        string model=args.Text("model",120),prompt=Required(args.Text("prompt",16000));
        bool cloud=model!="本机汇总";
        string? account=null;
        string context="";
        Source? source=null;
        Report? report=null;
        int earlier=0;
        if(mode is "翻译" or "会话摘要" or "回复建议" or "资料提取")
        {
            account=Account(sql,thread);
            if(!cloud) throw new InvalidOperationException("请为会话分析选择模型。");
            source=SelectSource(sql,args,thread,account,mode,prompt,out earlier);
            context=Render(source);
        }
        else
        {
            if(thread!=0 || mode is not ("运营分析" or "通用问答" or "代码" or "自动化管理"))
                throw new ArgumentException("请核对模式和会话范围。");
            if(mode is "运营分析" or "自动化管理")
            {
                context=Brief(sql,args,cloud);
                var scope=args.Text("scope",24,"全部在档");
                report=new(scope,scope=="当前客户"?args.Int("customerId"):0,Digest(context),"");
            }
            else if(!cloud) throw new InvalidOperationException("本机汇总支持运营分析与管理计划。");
        }
        var attachment=SelectedText(args,cloud&&thread==0);
        if(attachment!="") context=context==""?attachment:context+"\n\n"+attachment;
        if(thread==0 && RemoteProvider(model)!=null)
            throw new ArgumentException("在线调用仅支持已授权的一对一会话。");
        if(cloud && !ValidModel(model))
            throw new ArgumentException("请填写模型名称，名称中不能包含空格或密钥。");
        string saved=source!=null?SourcePrefix+JsonSerializer.Serialize(source):
            report!=null?ReportPrefix+JsonSerializer.Serialize(report with {Body=cloud?context:""}):context;
        string token=Digest(saved);
        bool hasInput=mode!="资料提取" || source!.Lines.Any(m=>!m.Outgoing);
        if(preview) return new {context,prompt,model,mode,token,earlier,hasInput,kind=source?.Kind,count=source?.Lines.Count};
        if(!hasInput) throw new InvalidOperationException("本段没有客户来信，请选择其他片段。");
        if(cloud && (!args.Flag("confirmed") || !args.TryGetProperty("preview",out var p) ||
            p.Text("token")!=token || p.Text("model")!=model || p.Text("mode")!=mode || p.Text("prompt",16000)!=prompt || p.Text("context",140000)!=context.Trim()))
            throw new InvalidOperationException("提交内容已变更，请重新核对外发预览。");
        bool planning=!cloud && mode=="自动化管理";
        string answer=cloud?"":context;
        if(planning) saved=BuildPlan(sql,args);
        if(cloud && sql.Id("""
            SELECT id FROM as_request WHERE thread IS $p0 AND mode=$p1 AND model=$p2 AND prompt=$p3
            AND status IN ('待接入','处理失败','待核对') AND context=$p4 LIMIT 1
            """,thread==0?null:thread,mode,model,prompt,saved)>0)
            throw new InvalidOperationException("同一请求已保存，请在最近对话中继续处理。");
        var id=sql.Id("""
            INSERT INTO as_request(thread,account,mode,prompt,context,answer,status,model)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7) RETURNING id
            """,thread==0?null:thread,account,mode,prompt,saved,answer,cloud?"待接入":"已汇总",model);
        return new {id,planning};
    }

    record Result(string answer,Suggestion[] fields,int[]? accepted=null);
    const string ResultPrefix="review-v1\n";
    const string ExchangeFormat="WS-Nexus/1";

    // Keep the source visible on the existing review card, without treating the file as a model verdict.
    static bool SameEvidence(ModuleDb sql,int thread,int message,string reason,Hint hint)
    {
        if(reason==hint.Reason) return true;
        var tag=Regex.Match(reason,@" · (?:离线|本机|[A-Za-z]+ 在线)请求 #([0-9]+) · 标注模型 ");
        if(!tag.Success || reason[..tag.Index]!=hint.Reason) return false;
        var context=sql.Scalar("""
            SELECT context FROM as_request WHERE id=$p0 AND thread=$p1 AND status='已转核对'
            """,int.Parse(tag.Groups[1].Value),thread) as string;
        if(context==null || ParseSource(context) is not Source source ||
            PrivateIdentity(sql,thread,Account(sql,thread))!=source.Identity) return false;
        var evidence=source.Lines.Where(m=>m.Id==message || m.Id==hint.Question).ToList();
        return evidence.Count==(hint.Question==null?1:2) &&
            Originals(sql,thread,ids:evidence.Select(m=>m.Id).ToArray()).AsEnumerable().Reverse().SequenceEqual(evidence);
    }

    // A returned field must match a unique original answer, its question and the same local evidence.
    static List<Suggestion> Suggestions(ModuleDb sql,int thread,Source source,string provenance="",Suggestion[]? selected=null)
    {
        var found=new List<Suggestion>();
        for(int i=0;i<source.Lines.Count;i++)
        {
            var m=source.Lines[i];
            if(m.Outgoing || Evidence(sql,thread,m.Stamp,m.Id,m.Text) is not Hint hint || hint.Field=="") continue;
            int question=source.Lines.FindIndex(x=>x.Id==hint.Question)+1;
            if(question==0 && hint.Question!=null) continue;
            var fact=new Suggestion(question,i+1,hint.Field,hint.Value);
            if(selected!=null && !selected.Contains(fact)) continue;
            if(sql.Id("""
                SELECT 1 FROM ws_review WHERE answer=$p0 AND thread=$p1
                UNION ALL SELECT 1 FROM as_fact WHERE message=$p0 AND result IS NOT NULL
                """,m.Id,thread)!=0) continue;
            found.Add(fact);
            if(provenance!="" && sql.Exec("""
                    INSERT OR IGNORE INTO as_fact(message,question,field,suggestion,reason) VALUES($p0,$p1,$p2,$p3,$p4)
                    """,m.Id,hint.Question,hint.Field,hint.Value,hint.Reason+provenance)==0 &&
                sql.Id("""
                    SELECT 1 FROM as_fact WHERE message=$p0 AND question IS $p1 AND field=$p2 AND suggestion=$p3 AND result IS NULL
                    """,m.Id,hint.Question,hint.Field,hint.Value)!=1)
                throw new InvalidOperationException($"回答 [{i+1}] 已有不同的核对项，请在智能补档核实原话。");
        }
        if(selected!=null && found.Count!=selected.Length)
            throw new InvalidOperationException("答复里的资料项与原问答不符、已被单独核对或重复。请按原文序号检查提问、回答和建议值。");
        return found;
    }

    static Suggestion[] ReadFields(JsonElement file)
    {
        if(!file.TryGetProperty("fields",out var fields)) return [];
        if(fields.ValueKind!=JsonValueKind.Array || fields.GetArrayLength()>12)
            throw new InvalidOperationException("请每次最多核对 12 条问答。");
        return fields.EnumerateArray().Select(f=>f.ValueKind==JsonValueKind.Object
            ?new Suggestion(f.Int("question"),f.Int("reply"),f.Text("field",20),f.Text("value",120))
            :throw new InvalidOperationException("资料项格式不正确，请重新生成答复文件。")).ToArray();
    }

    static Result Decode(string text,bool structured) => structured && text.StartsWith(ResultPrefix,StringComparison.Ordinal)
        ? JsonSerializer.Deserialize<Result>(text.AsSpan(ResultPrefix.Length))! : new(text,[]);

    record Exchange(string format,string ticket,string mode,string model,string prompt,string context,
        string answer,string error,Suggestion[] fields);

    // Every retry and local dispatch rotates the ticket. A previous window must not act on its replacement.
    static string ReviewKey(string ticket,string status)=>Digest(ticket+"|"+status);
    static void RequireReview(string expected,string ticket,string status)
    {
        if(expected!="" && expected!=ReviewKey(ticket,status))
            throw new InvalidOperationException("其他窗口已处理或重新准备了这条请求，请刷新后再核对。");
    }

    static object ReplyFile(ModuleDb sql,JsonElement args,int thread,bool fromModel=false)
    {
        int id=args.Int("id");
        var item=sql.Rows("""
            SELECT ticket,mode,model,prompt,context,status,coalesce(account,''),answer FROM as_request
            WHERE id=$p0 AND coalesce(thread,0)=$p1
            """,r=>new {ticket=r.GetString(0),mode=r.GetString(1),model=r.GetString(2),prompt=r.GetString(3),
                context=r.GetString(4),status=r.GetString(5),account=r.GetString(6),answer=r.GetString(7)},id,thread)
            .SingleOrDefault()??throw new InvalidOperationException("找不到本次请求。");
        var op=args.Text("op");
        RequireReview(args.Text("expected",64),item.ticket,item.status);
        bool local=item.model.StartsWith(LocalPrefix,StringComparison.Ordinal);
        var remote=RemoteProvider(item.model);
        if(op is "export" or "import" or "pair" && (local||remote!=null)!=fromModel)
            throw new InvalidOperationException("请核对请求的处理方式，文件与模型调用不能混用。");
        var source=thread==0?null:ParseSource(item.context);
        bool extract=item.mode=="资料提取";
        string provider=local?"本机":remote!=null?remote.Name+" 在线":"离线";
        if(thread>0)
        {
            if(source==null) throw new InvalidOperationException("旧版记录缺少原文定位，请重新预览并保存请求。");
            Workspace.RequireWritable(sql,thread);
            if(PrivateIdentity(sql,thread,item.account)!=source.Identity)
                throw new InvalidOperationException("原会话或助理绑定已变更，请重新核对。");
            if(source.Advice!=null && op is ("approve" or "apply") && (source.Lines.Count!=1 ||
                sql.Id("SELECT last_message FROM ws_thread WHERE id=$p0",thread)!=source.Lines[0].Id))
                throw new InvalidOperationException("会话已有新消息，这条来信建议已过期。请核对最新消息。");
            if(item.mode=="翻译") RequireDirection(sql,item.account,source.Lines.FirstOrDefault()?.Outgoing??true);
            if(source.Lines.Count>0 && !Originals(sql,thread,ids:source.Lines.Select(m=>m.Id).ToArray())
                .AsEnumerable().Reverse().SequenceEqual(source.Lines))
                throw new InvalidOperationException("参与分析的原文已变化，请取消旧请求后重新核对。");
            if(source.Kind=="会话草稿" && op!="restore" && source.Draft!=(string?)sql.Scalar("SELECT draft FROM ws_thread WHERE id=$p0",thread))
                throw new InvalidOperationException("会话草稿已变化，已保留新草稿。请重新核对。");
        }
        var report=thread==0?ParseReport(item.context):null;
        if(report!=null && (op is "export" or "retry" or "pair" or "approve" || op=="import" && !fromModel))
        {
            var scope=JsonSerializer.SerializeToElement(new {scope=report.Scope,customerId=report.CustomerId,item.prompt,item.mode});
            if(Digest(Brief(sql,scope,true))!=report.SummaryHash)
                throw new InvalidOperationException("所选范围的汇总数据已变化，请用「重新提问」核对最新数据和附件。");
        }
        string context=source==null?report?.Body??item.context:Render(source);
        string status=item.status;
        string? draft=null;
        if(op=="export" && status=="待接入")
            return new Exchange(ExchangeFormat,item.ticket,item.mode,item.model,item.prompt,context,"","",[]);

        if(op is "import" or "pair" && status=="待接入")
        {
            args.TryGetProperty("file",out var file);
            bool Matches(string key,string value)=>file.TryGetProperty(key,out var part) &&
                part.ValueKind==JsonValueKind.String && part.GetString()==value;
            if(file.ValueKind!=JsonValueKind.Object || !Matches("format",ExchangeFormat) || !Matches("ticket",item.ticket) ||
                !Matches("mode",item.mode) || !Matches("model",item.model) || !Matches("prompt",item.prompt) || !Matches("context",context) ||
                file.EnumerateObject().Any(x=>x.Name is not ("format" or "ticket" or "mode" or "model" or "prompt" or "context" or "answer" or "error" or "fields")))
                throw new InvalidOperationException("文件与本次请求不匹配，请核对请求编号、模型、问题和原文是否完整。");
            string answer=file.Text("answer",item.mode is "翻译" or "回复建议"?16000:60000),error=file.Text("error",600);
            var fields=ReadFields(file);
            if(op=="pair")
            {
                if(answer!="" || error!="" || fields.Length>0) throw new InvalidOperationException("这是已填写的答复，请使用「读取答复文件」。");
                return new {options=extract?Suggestions(sql,thread,source!):[]};
            }
            if(error!="")
            {
                if(answer!="" || fields.Length>0) throw new InvalidOperationException("请分开填写失败原因和有效答复。");
                status="处理失败";
                answer=extract?ResultPrefix+JsonSerializer.Serialize(new Result(error,[])):error;
            }
            else
            {
                if(answer=="" && fields.Length==0) throw new InvalidOperationException("文件里还没有答复，请先填写答案。");
                if(fields.Length>0)
                {
                    if(!extract) throw new InvalidOperationException("只有资料提取任务可以提交客户资料建议。");
                    Suggestions(sql,thread,source!,selected:fields);
                }
                if(extract)
                    answer=ResultPrefix+JsonSerializer.Serialize(new Result(answer==""?"待核对 "+fields.Length+" 条问答":answer,fields));
                status="待核对";
            }
            sql.Exec("UPDATE as_request SET answer=$p1 WHERE id=$p0",id,answer);
        }
        else if(op=="retry" && status=="处理失败")
        {
            sql.Exec("UPDATE as_request SET ticket=lower(hex(randomblob(16))),answer='' WHERE id=$p0",id);
            status="待接入";
        }
        else if(op is "approve" or "reject" && status=="待核对")
        {
            status=op=="approve"?"已核对":"已拒绝";
            if(op=="approve" && extract && Decode(item.answer,true) is {fields.Length:>0} result)
            {
                var fields=result.fields;
                if(args.TryGetProperty("selected",out var selected))
                {
                    if(selected.ValueKind!=JsonValueKind.Array || selected.GetArrayLength() is <1 or >12)
                        throw new ArgumentException("请勾选要核对的问答。");
                    var ids=selected.EnumerateArray().Select(x=>x.ValueKind==JsonValueKind.Number && x.TryGetInt32(out int n)?n:0).ToHashSet();
                    fields=fields.Where(x=>ids.Contains(x.reply)).ToArray();
                    if(fields.Length!=selected.GetArrayLength()) throw new ArgumentException("请重新核对原文序号。");
                }
                Suggestions(sql,thread,source!,$" · {provider}请求 #{id} · 标注模型 {item.model}",fields);
                var reviewed=result with {accepted=fields.Select(f=>f.reply).ToArray()};
                sql.Exec("UPDATE as_request SET answer=$p1 WHERE id=$p0",id,ResultPrefix+JsonSerializer.Serialize(reviewed));
                status="已转核对";
            }
            else if(op=="approve" && source!=null && item.mode is ("翻译" or "回复建议") && args.TryGetProperty("reviewed",out _))
            {
                string text=Required(args.Text("reviewed",16000));
                if(item.mode=="回复建议" && args.TryGetProperty("append",out var proof))
                {
                    draft=Workspace.AppendReviewed(sql,thread,text,proof);
                    status="已写草稿";
                }
                if(text!=item.answer) sql.Exec("UPDATE as_request SET context=$p1 WHERE id=$p0",id,
                    SourcePrefix+JsonSerializer.Serialize(source with {Reviewed=text}));
            }
        }
        else if(source!=null && (op=="apply" && status=="已核对" || op=="restore" && status=="已写草稿"))
        {
            var text=source.Reviewed??item.answer;
            if(item.mode=="翻译" && source.Kind=="指定消息" && op=="apply")
            {
                if(sql.Exec("UPDATE ws_message SET translation=$p2 WHERE id=$p0 AND thread=$p1 AND translation=''",
                    source.Lines[0].Id,thread,text)!=1)
                    throw new InvalidOperationException("这条消息已有译文，未覆盖原译文。");
                status="已写译文";
            }
            else if(item.mode=="翻译" && source.Kind=="会话草稿" || item.mode=="回复建议" && op=="apply")
            {
                bool restore=op=="restore";
                if(sql.Exec("""
                    UPDATE ws_thread SET draft=$p1 WHERE id=$p0 AND draft=$p2
                    AND NOT EXISTS(SELECT 1 FROM as_draft_file WHERE thread=$p0)
                    """,thread,restore?source.Draft:text,restore?text:source.Draft)!=1)
                    throw new InvalidOperationException("已有其他草稿或附件，未覆盖。");
                status=restore?"已还原":"已写草稿";
            }
            else throw new InvalidOperationException("这条记录仅供查阅。");
        }
        else throw new InvalidOperationException("请求状态已变化，请刷新后再操作。");
        sql.Exec("UPDATE as_request SET status=$p1 WHERE id=$p0",id,status);
        sql.Log(provider+item.mode,$"请求 #{id} · {status}",thread==0?null:thread);
        if(draft!=null)return new {id,status,draft};
        return new {id,status};
    }

    static object Requests(ModuleDb sql,JsonElement args,int thread)
    {
        const string filter="""
             FROM as_request a LEFT JOIN ws_thread t ON t.id=a.thread AND t.account=a.account LEFT JOIN ws_customer c ON c.id=t.customer
             LEFT JOIN crm_profile p ON p.customer=c.id LEFT JOIN maintenance_account ma ON ma.code=a.account
             WHERE ($p0=1 AND a.model<>'本机汇总' OR $p0=0 AND a.thread IS $p1)
             AND ($p7=0 OR a.id=$p7)
             AND ($p2='' OR a.status=$p2) AND ($p3='' OR a.account=$p3)
             AND ($p4='' OR a.mode=$p4)
             AND ($p5='' OR $p5='local' AND a.model GLOB '本机模型 / *' OR $p5='remote' AND a.model GLOB '* 在线 / *'
                  OR $p5='file' AND a.model GLOB 'TeamoRouter / *')
             AND ($p6='' OR a.id=$p6 OR instr(lower(a.prompt),lower($p6)) OR instr(lower(c.name),lower($p6))
                 OR instr(lower(a.account),lower($p6)) OR instr(lower(a.model),lower($p6)))
            """;
        object?[] filters=[args.Flag("queue"),thread==0?null:thread,args.Text("status"),args.Text("account"),args.Text("mode"),
            args.Text("channel"),args.Text("query",100).TrimStart('#'),args.Int("requestId")];
        var rows=sql.Rows("""
            SELECT a.id,a.mode,a.prompt,a.context,a.answer,a.status,a.model,a.stamp,
                a.mode='自动化管理' AND a.status='已汇总' AND a.model='本机汇总' AND json_valid(a.context),
                coalesce(a.thread,0),coalesce(a.account,''),coalesce(c.name,''),a.ticket,
                c.id,c.phone,coalesce(ma.generation,0),c.city,c.job,c.years,coalesce(p.age,''),coalesce(p.investor,''),coalesce(p.locked,0)
            """+filter+" ORDER BY a.id DESC LIMIT 20 OFFSET $p8",r=>{
                string mode=r.GetString(1),raw=r.GetString(3),status=r.GetString(5);
                int threadId=r.GetInt32(9);
                var source=threadId==0?null:ParseSource(raw);
                var report=threadId==0?ParseReport(raw):null;
                var result=Decode(r.GetString(4),source!=null && mode=="资料提取");
                bool planning=r.GetBoolean(8);
                bool same=status=="待核对" && result.fields.Length>0 && !r.IsDBNull(13) &&
                    source!.Identity==Identity(threadId,r.GetInt32(13),r.GetString(14),r.GetString(10),r.GetInt64(15));
                var fields=result.fields.Select(f=>new {
                    f.question,f.reply,f.field,f.value,asked=source!.Lines.ElementAtOrDefault(f.question-1)?.Text,
                    original=source.Lines[f.reply-1].Text,messageId=source.Lines[f.reply-1].Id,
                    current=same?r.GetString(f.field switch {"city"=>16,"job"=>17,"years"=>18,"age"=>19,_=>20}):null,
                    locked=same && r.GetBoolean(21)
                }).ToArray();
                return new {id=r.GetInt32(0),mode,prompt=r.GetString(2),context=planning?"":source!=null?Render(source):
                        report==null?raw:status=="已汇总"?result.answer:report.Body,
                    scope=report?.Scope,customerId=report?.CustomerId,
                    messageId=source?.Kind=="指定消息"?source.Lines[0].Id:0,
                    planning,result.answer,fields,result.accepted,reviewed=source?.Reviewed,revision=ReviewKey(r.GetString(12),status),
                    status,model=r.GetString(6),stamp=r.GetString(7),threadId,
                    account=r.GetString(10),name=r.GetString(11),kind=source?.Kind,earlier=source?.Earlier,legacy=threadId!=0 && source==null};
            },[..filters,Math.Max(0,args.Int("offset"))]);
        return new {rows,total=sql.Id("SELECT count(*)"+filter,filters)};
    }

    static object Cancel(ModuleDb sql,JsonElement args)
    {
        var id=args.Int("id");
        var expected=args.Text("expected",64);
        if(expected!="" && expected!=sql.Rows("SELECT ticket,status FROM as_request WHERE id=$p0",
            r=>ReviewKey(r.GetString(0),r.GetString(1)),id).SingleOrDefault())
            throw new InvalidOperationException("请求已变化，请刷新后再取消。");
        if(sql.Exec("""
            UPDATE as_request SET status='已取消' WHERE id=$p0 AND status IN ('待接入','处理失败','待核对')
            AND coalesce(thread,0)=$p1
            """,id,args.Int("threadId"))!=1) throw new InvalidOperationException("请求已处理或会话不匹配。");
        return new {id};
    }
}
