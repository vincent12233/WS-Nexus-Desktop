using System.Text.Json;

namespace Nexus;

public static partial class Assistant
{
    static Dictionary<(bool,string),string> TranslationMemory(ModuleDb sql,int thread,IEnumerable<string> originals,int except=0) =>
        sql.Rows($"""
            SELECT outgoing,body,min(translation) FROM ws_message m
            WHERE thread=$p0 AND id<>$p2 AND translation<>'' AND body IN(SELECT value FROM json_each($p1))
            AND {CurrentText}
            GROUP BY outgoing,body HAVING count(DISTINCT translation)=1
            """,r=>(key:(r.GetBoolean(0),r.GetString(1)),value:r.GetString(2)),
            thread,JsonSerializer.Serialize(originals),except).ToDictionary(r=>r.key,r=>r.value);

    // Load only the recent translation tasks for this conversation, never one query per bubble.
    static object TranslationStates(ModuleDb sql,int thread,string account,string draft)
    {
        var identity=PrivateIdentity(sql,thread,account);
        var tasks=sql.Rows("""
            SELECT id,status,model,ticket,context,CASE WHEN status='处理失败' THEN substr(answer,1,600) ELSE '' END
            FROM as_request WHERE thread=$p0 AND account=$p1 AND mode='翻译'
            AND status IN ('待接入','处理失败','待核对','已核对') ORDER BY id DESC LIMIT 40
            """,r=>new {id=r.GetInt32(0),status=r.GetString(1),model=r.GetString(2),revision=ReviewKey(r.GetString(3),r.GetString(1)),
                source=ParseSource(r.GetString(4)),error=r.GetString(5)},thread,account);
        var ids=tasks.Where(t=>t.source?.Kind=="指定消息").Select(t=>t.source!.Lines[0].Id).Distinct().ToArray();
        var originals=ids.Length==0?[]:Originals(sql,thread,ids:ids);
        return tasks.Where(t=>t.source?.Identity==identity && (t.source.Kind=="指定消息" && originals.Contains(t.source.Lines[0]) ||
                t.source.Kind=="会话草稿" && t.source.Draft==draft))
            .Select(t=>new {t.id,t.status,t.model,t.revision,t.error,draft=t.source!.Draft,messageId=t.source.Lines.FirstOrDefault()?.Id??0})
            .DistinctBy(t=>t.messageId).ToArray();
    }

    static object InlineTranslation(ModuleDb sql,JsonElement args,int thread)
    {
        Workspace.RequireIdentity(sql,args);
        Workspace.RequireWritable(sql,thread);
        var account=Account(sql,thread);
        CheckBinding(sql,args,account);
        var current=sql.Rows("""
            SELECT t.customer,c.phone,t.draft,coalesce(f.token,''),coalesce(t.last_message,0),coalesce(a.mode,'手动'),
                coalesce(a.language,(SELECT language FROM as_defaults)),coalesce(a.model,0)
            FROM ws_thread t JOIN ws_customer c ON c.id=t.customer
            LEFT JOIN as_draft_file f ON f.thread=t.id LEFT JOIN as_auth a ON a.account=t.account WHERE t.id=$p0
            """,r=>new {customer=r.GetInt32(0),phone=r.GetString(1),draft=r.GetString(2),file=r.GetString(3),last=r.GetInt32(4),
                mode=r.GetString(5),language=r.GetString(6),model=r.GetBoolean(7)},thread).Single();
        var op=args.Text("op");
        if(op=="states") return TranslationStates(sql,thread,account,current.draft);
        int message=args.Int("messageId");
        bool latest=args.Flag("latest");
        if(latest && (message==0 || current.last!=message || current.draft!="" || current.file!=""))
            throw new InvalidOperationException("最新消息或草稿已变化，请重新选择会话。");
        var original=message==0?null:Originals(sql,thread,ids:[message]).SingleOrDefault()
            ??throw new InvalidOperationException("原文已变化、已清理或属于附件，请重新选择文字消息。");
        bool outgoing=original?.Outgoing??true;
        RequireDirection(current.mode,outgoing);
        string text=original?.Text??Required(current.draft);
        string translation=message==0?"":(string)sql.Scalar("SELECT translation FROM ws_message WHERE id=$p0",message)!;
        var identity=Identity(thread,current.customer,current.phone,account,Maintenance.Generation(sql,account));
        var token=Digest(JsonSerializer.Serialize(new {identity,message,text,outgoing,translation,latest,current.mode,current.language,file=message==0?current.file:null}));
        if(op is "save" or "clear")
        {
            if(args.Text("token",64)!=token)
                throw new InvalidOperationException("原文、译文或草稿已变化，未覆盖。请重新核对。");
            var value=op=="clear" && message>0 && translation!=""?"":Required(args.Text("value",16000));
            if(value.Any(c=>char.IsControl(c) && c is not ('\r' or '\n' or '\t'))) throw new ArgumentException("译文包含无效字符。");
            if(message==0) sql.Exec("UPDATE ws_thread SET draft=$p1 WHERE id=$p0",thread,value);
            else sql.Exec("UPDATE ws_message SET translation=$p1 WHERE id=$p0",message,value);
            return new {value};
        }
        var suggestion=TranslationMemory(sql,thread,[text],message).GetValueOrDefault((outgoing,text));
        return new {token,text,outgoing,translation,suggestion,current.language,current.model,file=message==0?current.file:null};
    }
}
