using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nexus;

// These legacy directory formats carry names and group IDs only. They cannot prove
// which account was connected or whether a directory was complete.
internal static class GroupsCatalog
{
    internal sealed record Monitor(string name,bool enabled,long revision,bool paused,long feedVersion,bool stale);

    internal static Monitor? Current(ModuleDb sql)=>sql.Rows("""
        SELECT a.binding,a.enabled AND a.scope='all' AND a.binding<>'',a.revision,coalesce(f.paused,0),coalesce(f.version,0),
            f.account IS NOT NULL AND f.generation<>a.generation
        FROM maintenance_account a LEFT JOIN auto_feed f ON a.code=f.account
        WHERE a.code='' AND a.role='monitor' AND a.transport<>'deleted'
        """,r=>new Monitor(r.GetString(0),r.GetBoolean(1),r.GetInt64(2),r.GetBoolean(3),r.GetInt64(4),r.GetBoolean(5))).SingleOrDefault();

    internal static bool GroupId(string key)=>Regex.IsMatch(key,@"\A[0-9]{5,20}(?:-[0-9]{5,20})?@g\.us\z");
    internal static string Title(string value)=>Regex.Replace(value.Normalize(),@"\s+"," ");

    internal static Monitor RequireCurrent(ModuleDb sql,JsonElement args,long generation)
    {
        var monitor=Current(sql);
        if(monitor?.stale==true) throw new InvalidOperationException("专用监控号已更换，请在自动化中心重新授权接收范围。");
        if(generation<1 || monitor is not {enabled:true,paused:false} || args.Int("generation",-1)!=generation
            || args.Int("monitorRevision",-1)!=monitor.revision || args.Int("feedVersion",-1)!=monitor.feedVersion)
            throw new InvalidOperationException("请重新核对专用监控号的绑定和接收授权。");
        return monitor;
    }

    internal static bool FromMonitor(JsonElement row)=>row.Flag("legacy") || row.Flag("legacyMember") || row.TryGetProperty("accountId",out _)
        || row.TryGetProperty("manualLocked",out _) || row.TryGetProperty("isExcluded",out _);

    internal static string SheetIssue(JsonElement row,Monitor? monitor)
    {
        if(row.TryGetProperty("body",out _) || row.TryGetProperty("text",out _))
            return "名册不接收消息正文";
        if(row.TryGetProperty("accountId",out _) && row.Text("accountId")!=monitor?.name)
            return "来源账号与已授权的专用监控号不符";
        if(row.Flag("legacy") && !GroupId(row.Text("group",180)))
            return "群编号缺失或格式不符";
        static bool Marked(string text)=>text is not ("" or "0" or "否") && !text.Equals("false",StringComparison.OrdinalIgnoreCase);
        if(Marked(row.Text("isExcluded")) || Marked(row.Text("manualLocked")))
            return "原表标注为已排除或人工锁定";
        if(!row.Flag("active",true) || row.Text("state") is not ("" or "在群" or "在群中" or "已加入" or "在群成员" or "active" or "1" or "是")
            || row.Text("kind") is not ("" or "baseline"))
            return "仅录入在群观察，进退事件请单独登记";
        var identity=row.Text("identity",180);
        if((identity.EndsWith("@c.us",StringComparison.Ordinal) || identity.EndsWith("@s.whatsapp.net",StringComparison.Ordinal))
            && row.Text("phone",48) is {Length:>0} phone && identity.Split('@')[0]!=Registry.PhoneKey(phone).TrimStart('+'))
            return "成员编号与号码不符，请核对原始名册";
        return row.Text("issue");
    }

    internal static (JsonElement[] Rows,string Source) Read(ModuleDb sql,JsonElement args,long generation)
    {
        RequireCurrent(sql,args,generation);
        if(args.Int("groupId")!=0 || args.Flag("verify") || args.Text("stamp")=="" || args.TryGetProperty("rows",out _))
            throw new ArgumentException("请只提供旧群目录，并填写原目录观察时间。");

        var title=Title(args.Text("onlyTitle",120));
        var pinned=args.Text("onlyJid",180);
        if(pinned!="" && !GroupId(pinned)) throw new ArgumentException("请核对指定群的完整编号，包含 @g.us。");
        using var doc=Parse(args.Text("catalog",2*1024*1024));
        var root=doc.RootElement;
        bool single=root.ValueKind==JsonValueKind.Object && root.Text("op")=="observe";
        bool page=root.ValueKind==JsonValueKind.Object && root.Text("result")=="catalog";
        if(single && title=="") throw new ArgumentException("请填写单群连接器指定的准确群名。");
        if(page && root.EnumerateObject().Count()!=2) throw InvalidFields();
        var list=page && root.TryGetProperty("groups",out var groups)?groups:root;
        if(!single && (list.ValueKind!=JsonValueKind.Array || list.GetArrayLength() is 0 or >5000))
            throw new ArgumentException("请提供单群记录，或 1 至 5,000 行的旧群目录。");
        JsonElement[] entries=single?[root]:list.EnumerateArray().ToArray();
        bool zhike=!single && !page && entries[0].ValueKind==JsonValueKind.Object && entries[0].TryGetProperty("groupJid",out _);
        string idField=single?"jid":zhike?"groupJid":"id",nameField=zhike?"name":"title";
        var records=entries.Select(row=>{
            if(row.ValueKind!=JsonValueKind.Object || row.EnumerateObject().Any(p=>
                p.Name!=idField && p.Name!=nameField && !(single && p.Name=="op"))) throw InvalidFields();
            return (key:row.Text(idField,180),name:row.Text(nameField,120));
        }).ToArray();

        // Name-only selection must be unambiguous across both the file and the local directory.
        var known=sql.Rows("SELECT name,external_id FROM ws_group WHERE account='' AND generation=$p0",
            r=>(key:r.GetString(1),name:Title(r.GetString(0))),generation);
        var unresolved=known.Where(r=>r.key=="").Select(r=>r.name).ToHashSet();
        bool binding=args.Int("bindId")>0;
        if(binding)
        {
            if(title=="" || pinned=="") throw new ArgumentException("补全群标识时，请同时核实原群名和完整群编号。");
            if(!unresolved.Contains(title) || known.Count(r=>r.name==title)!=1 || known.Any(r=>r.key==pinned))
                throw new InvalidOperationException("本机存在同名群、已登记此编号或原群已变化，请重新选择。");
            if(!records.Any(r=>Title(r.name)==title && r.key==pinned) ||
                records.Any(r=>(Title(r.name)==title)!=(r.key==pinned)))
                throw new ArgumentException("原目录中的群名称和编号没有唯一对应，请核实完整目录。");
            unresolved.Remove(title);
        }
        bool ambiguous=!binding && title!="" && (single || pinned=="") && records.Concat(known)
            .Where(r=>Title(r.name)==title).Select(r=>r.key).Distinct().Take(2).Count()>1;
        var seen=new HashSet<string>();
        var rows=records.Select(r=>{
            var name=Title(r.name);
            var issue=!GroupId(r.key)?"缺失或无效的群编号":
                name=="" || name==r.key || r.name.Any(char.IsControl)?"缺少可靠群名称":
                pinned!="" && pinned!=r.key || title!="" && name!=title?"不在指定范围":
                ambiguous?"同名群对应多个编号，请核对来源":
                unresolved.Contains(name)?"本机同名群缺少标识，请打开原群核实编号":
                !seen.Add(r.key)?"重复的群编号":"";
            return new {group=r.key,title=r.name,directory=true,issue};
        });
        return (JsonSerializer.SerializeToElement(rows).EnumerateArray().ToArray(),
            single?"WS-Nexus 单群":zhike?"知客目录":"WS-Nexus 目录");
    }

    static ArgumentException InvalidFields()=>new("仅接收同一来源的群名称和群编号，请移除成员、消息及其他字段。");
    static JsonDocument Parse(string data)
    {
        try { return JsonDocument.Parse(data,new JsonDocumentOptions{AllowDuplicateProperties=false,MaxDepth=5}); }
        catch(JsonException) { throw new ArgumentException("旧群目录 JSON 无效，请检查原始格式和重复字段。"); }
    }
}
