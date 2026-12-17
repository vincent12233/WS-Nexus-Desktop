using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Nexus;

// One source per unlocked window. The original file is never opened by path,
// and an unencrypted Zhike database never becomes a local temporary file.
internal sealed class LegacyDatabase
{
    const int PageSize=500, MaxBytes=512*1024*1024;
    byte[]? bytes;
    GCHandle pin;
    string token="",kind="",digest="",scope="客户",domain="";
    int received;
    long eligible;
    SqliteConnection? source;
    LegacyRegistry? registry;
    LegacyChatImport? chats;
    LegacyRosters? rosters;
    List<LegacyRosters.Group>? groups;
    GroupsCatalog.Monitor? monitor;
    long monitorGeneration;
    const string Numbers="手机号登记";

    internal void Cancel()
    {
        source?.Dispose();
        source=null;
        registry=null;
        chats=null;
        rosters=null;
        groups=null;
        monitor=null;
        if(pin.IsAllocated)pin.Free();
        if(bytes!=null)CryptographicOperations.ZeroMemory(bytes);
        bytes=null;
        received=0;
        token=kind=digest=domain="";
        scope="客户";
    }

    static InvalidOperationException Again()=>new("读取已结束或资料有变化，请重新选择旧资料库。");

    internal object Run(string action,JsonElement args,SqliteConnection workspace)
    {
        bool begin=action=="legacy.chunk" && args.Int("offset")==0 && args.Text("token")=="";
        if(!begin && (token=="" || args.Text("token")!=token))throw Again();
        if(action=="legacy.roster")
        {
            if(source==null || rosters==null || groups==null)
                throw new InvalidOperationException("请从独立的旧库名册入口重新选择资料。");
            var sql=new ModuleDb(workspace);
            if(Maintenance.Generation(sql,"")!=monitorGeneration ||
                GroupsCatalog.RequireCurrent(sql,args,monitorGeneration)!=monitor)
                throw new InvalidOperationException("监控号或授权有变化，请重新选择旧库。");
            return ReadRoster(new ModuleDb(source),args.Int("rosterId"));
        }
        if(action is "legacy.conversations" or "legacy.chatPreview" or "legacy.chatApply")
        {
            if(source==null || chats==null)throw new InvalidOperationException("请从独立的私聊迁移入口重新选择旧库。");
            return chats.Run(workspace,action,args);
        }
        // A failed selection leaves the current scope (and its count) unchanged.
        if(action is "legacy.scope" or "legacy.page")
        {
            if(source==null)throw Again();
            string requested=args.Text("scope",20,"客户");
            if(chats!=null || rosters!=null || requested is "私聊文字" or "在群名册")
                throw new InvalidOperationException("私聊、名册与其他资料相互独立，请从相应入口重新选择旧库。");
            var sql=new ModuleDb(source);
            try
            {
                if(action=="legacy.page")
                {
                    if(requested!=scope)throw Again();
                    return registry!=null?ReadNumbers(sql,args.Int("offset")):Read(sql,args);
                }
                if(registry!=null || requested==Numbers)
                    throw new InvalidOperationException("手机号登记与客户资料相互独立，请从相应入口重新选择旧库。");
                bool ws=kind=="ws";
                var stats=requested=="客户"
                    ?ws?LegacyWs.Inspect(sql):LegacyZhike.Inspect(sql)
                    :ws?LegacyWsEntries.Inspect(sql,requested):LegacyZhikeEntries.Inspect(sql,requested);
                return Select(sql,requested,stats);
            }
            catch(SqliteException){throw new InvalidDataException("无法读取所选内容，请核对旧库或选择其他类型。");}
        }
        try
        {
            switch(action)
            {
                case "legacy.cancel": Cancel(); return new {};
                case "legacy.chunk": return Append(args,begin);
                case "legacy.inspect": return Inspect(args,workspace);
                default: throw Again();
            }
        }
        catch(SqliteException)
        {
            bool ws=kind=="ws";
            Cancel();
            throw new InvalidDataException(ws?"无法读取旧 WS 换机包，请核对换机口令及文件完整性。":
                "无法读取知客资料库，请完全退出旧版后重新复制完整的 workspace.sqlite。");
        }
        catch {Cancel();throw;}
    }

    object Append(JsonElement args,bool begin)
    {
        int size=args.Int("size"),offset=args.Int("offset");
        var format=args.Text("kind");
        var requested=args.Text("domain",20,"crm");
        var part=Convert.FromBase64String(args.Text("data",1024*1024));
        if(begin)
        {
            Cancel();
            if(size is <512 or >MaxBytes)throw new InvalidDataException("请选择完整的旧资料库，最大 512 MB。更大文件请用旧版导出表迁移。");
            if(format is not ("ws" or "zhike"))throw Again();
            if(requested is not ("crm" or "registry" or "chats" or "rosters"))throw Again();
            domain=requested;
            if(domain=="registry")registry=new LegacyRegistry();
            bytes=new byte[size];
            token=Guid.NewGuid().ToString("N");
            kind=format;
        }
        if(requested!=domain || bytes==null || source!=null || offset!=received || format!=kind || size!=bytes.Length ||
            part.Length==0 || part.Length>size-offset)throw Again();
        part.CopyTo(bytes,offset);
        received+=part.Length;
        return new {token,offset=received};
    }

    object Inspect(JsonElement args,SqliteConnection workspace)
    {
        if(bytes==null || source!=null || received!=bytes.Length)throw Again();
        digest=Convert.ToHexString(SHA256.HashData(bytes));
        bool ws=kind=="ws";
        if(ws)
        {
            if(!digest.Equals(args.Text("digest",64),StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("文件摘要与来源 SHA-256 不符，请核对旧 WS 导出记录。");
        }
        else
        {
            if(!bytes.AsSpan().StartsWith("SQLite format 3\0"u8))
                throw new InvalidDataException("未识别知客资料库，请选择 workspace.sqlite 副本。");
            // sqlite3_deserialize cannot open WAL mode. A checkpointed single-file
            // backup still has 2/2 in its header. Change only our in-memory copy.
            if(bytes[18]==2 && bytes[19]==2)bytes[18]=bytes[19]=1;
        }

        source=new SqliteConnection("Data Source=:memory:;Pooling=False");
        source.Open();
        pin=GCHandle.Alloc(bytes,GCHandleType.Pinned);
        if(raw.sqlite3_deserialize(source.Handle,"main",pin.AddrOfPinnedObject(),received,received,
            raw.SQLITE_DESERIALIZE_READONLY)!=raw.SQLITE_OK)throw Again();
        if(ws)
        {
            var password=args.GetProperty("password").GetString()??"";
            if(password.Length<12 || password.Contains('\0'))throw new InvalidDataException("请填写旧 WS 导出时设置的换机口令，至少 12 个字符。");
            var key=Encoding.UTF8.GetBytes(password);
            try
            {
                if(raw.sqlite3_key(source.Handle,key)!=raw.SQLITE_OK)throw new InvalidDataException("请核对旧 WS 换机口令。");
            }
            finally {CryptographicOperations.ZeroMemory(key);}
        }
        var sql=new ModuleDb(source);
        // This SQLCipher build rejects the legacy CHECK(json_valid(...)) clauses
        // if trusted_schema is disabled before parsing the catalog.
        sql.Exec("PRAGMA query_only=ON; PRAGMA temp_store=MEMORY;");
        sql.Scalar("SELECT name FROM main.sqlite_schema LIMIT 1");
        sql.Exec("PRAGMA trusted_schema=OFF;");
        // Check the pages without evaluating expressions from the external schema.
        // The adapters validate the actual source records separately.
        sql.Exec("PRAGMA ignore_check_constraints=ON;");
        if(sql.Scalar("PRAGMA quick_check(1)") as string!="ok")
            throw new InvalidDataException("旧资料库未通过完整性检查，请重新选择完整副本。");
        if(domain=="rosters")
        {
            var local=new ModuleDb(workspace);
            monitorGeneration=Maintenance.Generation(local,"");
            monitor=GroupsCatalog.RequireCurrent(local,args,monitorGeneration);
            rosters=new();
            groups=rosters.List(sql,ws,monitor.name);
            return new {version=sql.Id("PRAGMA user_version"),scope="在群名册",total=groups.Count,digest,
                groups=groups.Select((g,i)=>new {id=i+1,g.Key,g.Title,g.Count}).ToArray()};
        }
        if(domain=="chats")
        {
            bool media=args.Flag("includeMedia");
            if(media)
            {
                var local=new ModuleDb(workspace);
                var account=args.Text("account",30);
                if(!ws || Maintenance.Generation(local,account)!=args.Int("generation",-1) ||
                    local.Id("SELECT archive AND media FROM as_auth WHERE account=$p0",account)!=1)
                    throw new InvalidOperationException("请核对旧 WS 来源和本机助理的私聊归档及附件授权。");
                Maintenance.RequireReceiver(local,account,"assistant");
            }
            chats=new LegacyChatImport(sql,ws,digest[..12],media,
                media?(args.Text("account",30),args.Int("generation",-1)):null);
            return new {version=sql.Id("PRAGMA user_version"),scope="私聊文字",total=chats.Total,digest,pageSize=LegacyChatImport.PageSize};
        }
        if(registry!=null)
        {
            // Validate the source format without counting or selecting any customer records.
            if(ws)LegacyWs.Check(sql,"phone_registry");
            else LegacyZhike.Check(sql);
            long count=registry.Count(sql,ws);
            return Select(sql,Numbers,(count,count));
        }
        return Select(sql,"客户",ws?LegacyWs.Inspect(sql):LegacyZhike.Inspect(sql));
    }

    object Select(ModuleDb sql,string requested,(long Total,long Eligible) stats)
    {
        long version=sql.Id("PRAGMA user_version");
        scope=requested;
        eligible=stats.Eligible;
        return new {version,scope,total=stats.Total,eligible,digest,pageSize=PageSize};
    }

    // Keep all identities in the same group together for the existing conflict checks.
    object ReadRoster(ModuleDb sql,int id)
    {
        if(id<1 || id>groups!.Count)throw Again();
        var group=groups[id-1];
        if(group.Count is <1 or >10000)throw new InvalidDataException("单群名册限 1 至 10000 行，请核对原库。");
        var rows=rosters!.Read(sql,kind=="ws",group);
        if(rows.Count!=group.Count)throw Again();
        string sheet=(kind=="ws"?"旧 WS":"知客 6.1")+" · "+digest[..12], stamp="";
        int line=0;
        foreach(var row in rows)
        {
            row["sheet"]=sheet;
            row["line"]=++line;
            row["fromDatabase"]=true;
            row["kind"]="baseline";
            if(row.GetValueOrDefault("stamp") is string at && string.CompareOrdinal(stamp,at)<0)stamp=at;
        }
        return new {rows,stamp};
    }

    object ReadNumbers(ModuleDb sql,int offset)
    {
        if(offset<0 || offset>=eligible || offset%PageSize!=0)throw Again();
        bool ws=kind=="ws";
        var page=registry!.Read(sql,ws,offset,PageSize);
        if(page.Count!=Math.Min(PageSize,eligible-offset))throw Again();
        string sheet=$"{(ws?"旧 WS":"知客 6.1")} · {digest[..12]} · 第 {offset+1}–{offset+page.Count} 条";
        var rows=page.Select((item,i)=>{
            var row=item.ToDictionary(p=>p.Key,p=>(object)p.Value);
            if(item.TryGetValue("rule",out var type))
                row["rule"]=type=="international" ? new {type} : (object)new {
                    type,issue=item["issue"],phone=Registry.PhoneKey(item["phone"]),
                    device=item["device"].Trim(),slot=item["slot"].Trim()
                };
            row["kind"]=Numbers;
            row["fromDatabase"]=true;
            row["sheet"]=sheet;
            row["line"]=offset+i+1;
            return row;
        }).ToArray();
        return new {rows};
    }

    // Never truncate a business fact to fit the destination. A single overlong
    // field must not interrupt an otherwise valid page or its audit record.
    static bool FitsEntry(KeyValuePair<string,string> field)
    {
        int max=field.Key switch {
            "result"=>2000,"note"=>1000,"reason"=>500,"phone"=>40,
            "line" or "reference" or "openingReference"=>128,_=>150
        };
        return field.Value.Length<=max && !field.Value.Contains('\0');
    }

    object Read(ModuleDb sql,JsonElement args)
    {
        int offset=args.Int("offset");
        if(offset<0 || offset>=eligible || offset%PageSize!=0)throw Again();
        bool ws=kind=="ws",customers=scope=="客户";
        bool registration=!ws && scope=="报名";
        string activity=registration?args.Text("activity",150):"";
        if(registration && activity=="")throw new ArgumentException("请填写本批报名的活动名称。");
        var page=customers
            ?ws?LegacyWs.Read(sql,offset,PageSize):LegacyZhike.Read(sql,offset,PageSize)
            :ws?LegacyWsEntries.Read(sql,scope,offset,PageSize):LegacyZhikeEntries.Read(sql,scope,offset,PageSize);
        var sheet=(ws?"旧 WS 换机包":"知客 6.1 资料库")+" · "+digest[..12]+(customers?"":" · "+scope);
        int line=offset;
        string? ticket=null;
        List<Dictionary<string,object>> rows=new(page.Count);
        foreach(var item in page)
        {
            string id=item["line"];
            // Products and directions of one ticket share the source line and page.
            var part=item.GetValueOrDefault("sourcePart");
            if(part==null || ticket!=id)line++;
            ticket=part==null?null:id;
            if(!customers && !item.All(FitsEntry))
            {
                item.Clear();
                item["transferIssue"]="原单字段过长或格式异常，请按原编号核对后用导出表单独迁移。";
                if(part!=null)item["sourcePart"]=part;
            }
            var row=item.ToDictionary(p=>p.Key,p=>(object)p.Value);
            row["sheet"]=sheet;
            row["sourceId"]=id;
            row["line"]=line;
            row["kind"]=scope;
            row["legacy"]=row["fromDatabase"]=true;
            row["zhike"]=!ws;
            if(item.ContainsKey("transferIssue"))row["skip"]=true;
            else if(registration)row["title"]=activity;
            row["raw"]=sheet+" · 原编号 "+id+" · "+string.Join(" ",
                new[]{"name","phone","title","sourcePart","day","stamp","currency","amount"}
                    .Select(k=>row.GetValueOrDefault(k)).Where(v=>v is string {Length:>0}));
            rows.Add(row);
        }
        if(line-offset!=Math.Min(PageSize,eligible-offset))throw Again();
        return new {rows};
    }
}
