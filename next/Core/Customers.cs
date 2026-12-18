using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExcelDataReader;
using Microsoft.Data.Sqlite;

namespace Nexus;

/// <summary>One customer identity, separate profile metadata and reversible local changes.</summary>
public static class Customers
{
    public const string UpgradeV3 = """
        CREATE TABLE IF NOT EXISTS crm_duplicate(
            id INTEGER PRIMARY KEY,batch INTEGER NOT NULL REFERENCES crm_batch(id),
            customer INTEGER REFERENCES ws_customer(id),phone TEXT NOT NULL,name TEXT NOT NULL,
            sheet TEXT NOT NULL,line INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS crm_duplicates ON crm_duplicate(batch,id);
        """;
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS crm_profile(
            customer INTEGER PRIMARY KEY REFERENCES ws_customer(id), raw_phone TEXT NOT NULL DEFAULT '',
            age TEXT NOT NULL DEFAULT '', investor TEXT NOT NULL DEFAULT '',
            channel TEXT NOT NULL DEFAULT '', page TEXT NOT NULL DEFAULT '', owner TEXT NOT NULL DEFAULT '',
            fan_type TEXT NOT NULL DEFAULT '', group_code TEXT NOT NULL DEFAULT '',
            assistant TEXT NOT NULL DEFAULT '', phase TEXT NOT NULL DEFAULT '', rating TEXT NOT NULL DEFAULT '',
            group_status TEXT NOT NULL DEFAULT '', tags TEXT NOT NULL DEFAULT '', note TEXT NOT NULL DEFAULT '',
            hot INTEGER NOT NULL DEFAULT 0, vip INTEGER NOT NULL DEFAULT 0, vip_code TEXT NOT NULL DEFAULT '',
            vip_group TEXT NOT NULL DEFAULT '', locked INTEGER NOT NULL DEFAULT 0, color TEXT NOT NULL DEFAULT '',
            archive_reason TEXT NOT NULL DEFAULT '', merged_into INTEGER REFERENCES ws_customer(id),
            avatar_data TEXT NOT NULL DEFAULT '', checked_phone TEXT NOT NULL DEFAULT '');
        CREATE INDEX IF NOT EXISTS crm_vip_code ON crm_profile(vip_code) WHERE vip_code<>'';
        CREATE INDEX IF NOT EXISTS crm_merged ON crm_profile(merged_into) WHERE merged_into IS NOT NULL;
        CREATE INDEX IF NOT EXISTS crm_phones ON ws_customer(phone,id);
        CREATE INDEX IF NOT EXISTS crm_vip ON crm_profile(customer) WHERE vip=1;
        CREATE TABLE IF NOT EXISTS crm_excluded(phone TEXT PRIMARY KEY, reason TEXT NOT NULL, stamp TEXT NOT NULL DEFAULT(datetime('now','localtime')));
        CREATE TABLE IF NOT EXISTS crm_list(id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE);
        CREATE TABLE IF NOT EXISTS crm_member(list INTEGER REFERENCES crm_list(id) ON DELETE CASCADE,
            customer INTEGER REFERENCES ws_customer(id), PRIMARY KEY(list,customer));
        CREATE INDEX IF NOT EXISTS crm_lists ON crm_member(customer,list);
        CREATE TABLE IF NOT EXISTS crm_view(kind TEXT, name TEXT, value TEXT NOT NULL, PRIMARY KEY(kind,name));
        CREATE TABLE IF NOT EXISTS crm_option(field TEXT, value TEXT, hidden INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY(field,value));
        INSERT OR IGNORE INTO crm_option(field,value) VALUES
            ('phase','初次接触'),('phase','持续跟进'),('phase','意向明确'),('phase','已转化'),('phase','暂停跟进'),
            ('group_status','在群'),('group_status','未进群'),('group_status','已退群'),
            ('rating','A'),('rating','B'),('rating','C'),('rating','D');
        CREATE TABLE IF NOT EXISTS crm_history(id INTEGER PRIMARY KEY, customer INTEGER NOT NULL REFERENCES ws_customer(id),
            verb TEXT NOT NULL, detail TEXT NOT NULL, stamp TEXT NOT NULL DEFAULT(datetime('now','localtime')));
        CREATE INDEX IF NOT EXISTS crm_history_customer ON crm_history(customer,id);
        CREATE TABLE IF NOT EXISTS crm_batch(id INTEGER PRIMARY KEY, verb TEXT NOT NULL, count INTEGER NOT NULL DEFAULT 0,
            stamp TEXT NOT NULL DEFAULT(datetime('now','localtime')), undone INTEGER NOT NULL DEFAULT 0,
            moves TEXT NOT NULL DEFAULT '', fingerprint TEXT NOT NULL DEFAULT '');
        CREATE TABLE IF NOT EXISTS crm_change(batch INTEGER REFERENCES crm_batch(id), customer INTEGER REFERENCES ws_customer(id),
            previous TEXT NOT NULL, version INTEGER NOT NULL, task INTEGER, PRIMARY KEY(batch,customer));
        CREATE INDEX IF NOT EXISTS crm_cleared ON crm_change(customer,version) WHERE previous='封存';
        CREATE TABLE IF NOT EXISTS crm_issue(id INTEGER PRIMARY KEY, batch INTEGER REFERENCES crm_batch(id),
            source TEXT NOT NULL, reason TEXT NOT NULL, status TEXT NOT NULL DEFAULT '待复核');
        CREATE TABLE IF NOT EXISTS crm_request(customer INTEGER PRIMARY KEY REFERENCES ws_customer(id),
            reason TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('待确认','已确认','已撤回')));
        """ + UpgradeV3;

    const int FileLimit=64*1024*1024;
    // Only one unfinished upload per open workspace. Never save unconfirmed rows in the customer database.
    sealed class Upload
    {
        public readonly string Token=Guid.NewGuid().ToString("N");
        public readonly List<JsonElement> Parts=[];
        public IReadOnlyList<object>? Preview;
        public MemoryStream? Workbook;
        public int Offset;
    }
    static readonly ConditionalWeakTable<SqliteConnection,Upload> Uploads=new();
    internal static void DiscardUpload(SqliteConnection db) => Uploads.Remove(db);
    static Upload GetUpload(SqliteConnection db,JsonElement args) =>
        Uploads.TryGetValue(db,out var upload) && upload.Token==args.Text("token")?upload:throw Changed();
    internal static IReadOnlyList<JsonElement> ReadParts(SqliteConnection db,JsonElement args) =>
        GetUpload(db,args).Parts;
    static IEnumerable<object> PreviewPage(Upload upload,int offset) =>
        (upload.Preview??throw Changed()).Skip(offset).Take(50);
    static object Stage(SqliteConnection db,JsonElement args)
    {
        int offset=args.Int("offset");
        if(offset==0) Uploads.Remove(db);
        var file=offset==0 ? Uploads.GetValue(db,_=>new Upload()) : GetUpload(db,args);
        if(file.Offset!=offset) throw Changed();
        if(args.TryGetProperty("rows",out var rows))
        {
            var length=rows.GetArrayLength();
            if(file.Workbook!=null || length is <1 or >1000 || offset+length>100000)
                throw new ArgumentException("请将客户资料拆分为每批 10 万行以内。");
            file.Parts.Add(rows.Clone());
            file.Offset+=length;
        }
        else
        {
            var bytes=args.GetProperty("data").GetBytesFromBase64();
            if(file.Parts.Count!=0 || bytes.Length<1 || offset+bytes.Length>FileLimit)
                throw new ArgumentException("工作簿不能超过 64 MB。");
            file.Workbook??=new MemoryStream(Math.Clamp(args.Int("size"),0,FileLimit));
            file.Workbook.Write(bytes);
            file.Offset+=bytes.Length;
        }
        return new {token=file.Token};
    }

    static object Excel(SqliteConnection db,JsonElement args)
    {
        bool staged=args.Text("token")!="";
        using var stream=staged ? GetUpload(db,args).Workbook??throw Changed()
            : new MemoryStream(args.GetProperty("data").GetBytesFromBase64(),false);
        if(staged) Uploads.Remove(db);
        if(stream.Length is 0 or >FileLimit) throw new ArgumentException("请选择不超过 64 MB 的工作簿。");
        stream.Position=0;
        try
        {
            if (stream.ReadByte() == 'P' && stream.ReadByte() == 'K')
            {
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read, true);
                if (zip.Entries.Count > 2048 || zip.Entries.Sum(entry => entry.Length) > 2*FileLimit)
                    throw new ArgumentException("工作簿展开后超过 128 MB，请拆分导入。");
            }
            stream.Position = 0;
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            using var reader = ExcelReaderFactory.CreateReader(stream);
            List<object> sheets = [];
            int budget = FileLimit, remaining = 100_000;
            do
            {
                List<string[]> rows = [];
                if (reader.FieldCount > 256 || reader.RowCount > remaining+1)
                    throw new ArgumentException("请将表格拆分为每批 256 列、合计 10 万行以内。");
                while (reader.Read())
                {
                    if (rows.Count>0) --remaining;
                    var cells = new string[reader.FieldCount];
                    for (int i = 0; i < cells.Length; i++)
                    {
                        var value = reader.GetValue(i);
                        var text = value is DateTime day ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                            : Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? "";
                        if (value is double n && n >= 0 && n == Math.Truncate(n))
                        {
                            var format = reader.GetNumberFormatString(i) ?? "";
                            if (format.Length is > 1 and < 64 && format.All(c => c == '0'))
                                text = text.PadLeft(format.Length, '0');
                        }
                        budget -= Encoding.UTF8.GetByteCount(text) + 3;
                        if (budget < 0) throw new ArgumentException("表格内容过多，请拆分导入。");
                        cells[i] = text;
                    }
                    rows.Add(cells);
                }
                sheets.Add(new {name = reader.Name, rows});
            } while (reader.NextResult());
            return new {sheets};
        }
        catch (Exception e) when (e is ExcelDataReader.Exceptions.ExcelReaderException or InvalidDataException or System.Xml.XmlException)
        {
            throw new ArgumentException("无法读取工作簿，请确认文件完整且未加密。", e);
        }
    }


    public static void Seed(SqliteConnection db)
    {
        new ModuleDb(db,null).Exec("""
            INSERT OR IGNORE INTO crm_profile(customer,raw_phone,assistant,channel,phase,rating,hot,vip,vip_group)
            SELECT id,phone,(SELECT account FROM ws_thread WHERE customer=c.id LIMIT 1),
                CASE WHEN id IN(1,2,4) THEN '社群' ELSE '转介绍' END,
                CASE WHEN id IN(1,3) THEN '持续跟进' ELSE '初次接触' END,
                CASE WHEN id IN(1,3,6) THEN 'A' ELSE 'B' END,
                id IN(1,3,6),id IN(1,4),CASE WHEN id IN(1,4) THEN group_name ELSE '' END FROM ws_customer c;
            """);
    }

    public static object Run(SqliteConnection db, string action, JsonElement args)
    {
        if (action == "customers.excel") return Excel(db,args);
        if (action == "customers.stage") return Stage(db,args);
        if (action == "customers.previewPage") return new {rows=PreviewPage(GetUpload(db,args),args.Int("offset"))};
        if (action == "customers.discard")
        {
            if (Uploads.TryGetValue(db,out var upload) && upload.Token==args.Text("token")) Uploads.Remove(db);
            return new {};
        }
        if (action=="customers.clear")
        {
            if (!args.Flag("confirm") || args.Text("revision")=="") throw Changed();
            Maintenance.Run(db,"maintenance.backup",args);
        }
        using var tx = db.BeginTransaction(deferred: action is "customers.list" or "customers.detail" or "customers.clearPreview"
            or "customers.draftInfo" or "customers.draftRead"
            or "customers.preview" or "customers.mergePreview" or "customers.vipPreview" or "customers.audit" or "customers.views" or "customers.options");
        var result=action is "customers.clear" or "customers.clearPreview"
            ?new Service(new ModuleDb(db,tx)).Clear(args,action=="customers.clear")
            :InTransaction(db,tx,action,args);
        tx.Commit();
        if(action is "customers.apply" or "customers.draftWrite" && args.Text("token")!="") Uploads.Remove(db);
        return result;
    }

    public static object InTransaction(SqliteConnection db, SqliteTransaction tx,string action,JsonElement args)
    {
        var service = new Service(new ModuleDb(db, tx));
        return action switch
        {
            "customers.list" => service.List(args),
            "customers.detail" => service.Detail(args),
            "customers.save" => service.Save(args),
            "customers.archive" => service.Archive(args),
            "customers.request" => service.Request(args),
            "customers.vipPreview" => service.Vip(args,false),
            "customers.vipResolve" => service.Vip(args,true),
            "customers.category" => service.Category(args),
            "customers.views" => service.Views(args),
            "customers.view" => service.SaveView(args),
            "customers.draftInfo" or "customers.draftRead" or "customers.draftWrite" => service.Draft(action,args,
                args.Text("token")==""?null:GetUpload(db,args)),
            "customers.options" => service.Options(),
            "customers.option" => service.Option(args),
            "customers.preview" or "customers.apply" => service.Apply(args,action=="customers.apply",
                args.Text("token")==""?null:GetUpload(db,args)),
            "customers.audit" => service.Audit(args),
            "customers.ignore" => service.Ignore(args),
            "customers.mergePreview" => service.Merge(args,false),
            "customers.merge" => service.Merge(args,true),
            "customers.undo" => service.Undo(args),
            _ => throw new ArgumentException("未找到客户操作。")
        };
    }

    static readonly string[] Core = ["name","phone","job","city","years","group_name","created_day"];
    static readonly string[] OptionFields = ["channel","page","owner","assistant","phase","rating","group_status","fan_type","group_code"];
    static readonly string[] Profile = ["age","investor",..OptionFields,"tags","note","hot","vip","vip_code","vip_group","locked","color"];
    static readonly string[] Fields = [..Core,..Profile];
    static readonly string[] Kinds = ["跟票","报名","开户","入金"];
    static readonly HashSet<string> Switches = ["hot","vip","locked"];
    static readonly string Columns = "c.id,c.version,c.archived,c.avatar," + string.Join(',',Core.Select(k=>"c."+k)) +
        "," + string.Join(',',Profile.Select(k=>$"coalesce(p.{k},{(Switches.Contains(k)?"0":"''")}) AS {k}")) + """
        ,coalesce(nullif(p.raw_phone,''),c.phone) AS raw_phone,coalesce(p.archive_reason,'') AS archive_reason,
        coalesce(p.merged_into,0) AS merged_into,coalesce(p.checked_phone,'') AS checked_phone,
        (SELECT min(id) FROM ws_thread WHERE customer=c.id) AS threadId
        """;
    const string From = " FROM ws_customer c LEFT JOIN crm_profile p ON c.id=p.customer ";
    const string VisibleArchive = """
        c.archived=1 AND p.merged_into IS NULL AND NOT EXISTS(
            SELECT 1 FROM crm_change h JOIN crm_batch b ON b.id=h.batch
            WHERE h.customer=c.id AND h.version=c.version AND h.previous='封存' AND b.undone=0)
        """;
    const string InGroup = """
        EXISTS(SELECT 1 FROM ws_member m JOIN ws_group g ON m.group_id=g.id WHERE m.customer=c.id AND m.active=1
            AND g.generation=coalesce((SELECT generation FROM maintenance_account WHERE code=''),0))
        """;
    const string Due = "EXISTS(SELECT 1 FROM ws_task WHERE customer=c.id AND status='待跟进')";
    const string Fresh = "c.created_day BETWEEN date('now','localtime','weekday 0','-6 days') AND date('now','localtime')";
    const string Quality = """
        CASE WHEN (length(ltrim(c.phone,'+')) NOT BETWEEN 6 AND 15 OR ltrim(c.phone,'+') GLOB '*[^0-9]*')
                AND coalesce(p.checked_phone,'')<>'已核实' THEN CASE WHEN c.phone='' THEN '缺少号码' ELSE '号码异常' END
             WHEN p.vip=1 AND p.vip_code<>'' AND EXISTS(SELECT 1 FROM crm_profile v JOIN ws_customer d ON d.id=v.customer
                WHERE d.archived=0 AND v.customer<>c.id AND v.vip=1 AND v.vip_code=p.vip_code) THEN '重复 VIP 编号 · '||p.vip_code
             WHEN c.phone<>'' AND EXISTS(SELECT 1 FROM ws_customer d LEFT JOIN crm_profile q ON d.id=q.customer
                WHERE c.phone=d.phone AND c.id<>d.id AND q.merged_into IS NULL) THEN '同号封存档案'
        END
        """;
    static string HasEntry(string kind) => $"EXISTS(SELECT 1 FROM ws_entry WHERE customer=c.id AND removed=0 AND kind='{kind}')";
    static string Normalize(string value) => string.Concat(value.Where(c => !" ()-.".Contains(c)));
    static bool ValidPhone(string phone) => (phone.StartsWith('+') ? phone[1..] : phone) is { Length: >=6 and <=15 } d && d.All(char.IsAsciiDigit);
    static InvalidOperationException Changed() => new("资料已变动，请刷新后重新核对。");
    static Dictionary<string,object?> Read(SqliteDataReader r)
    {
        Dictionary<string,object?> row = [];
        for (int i=0; i<r.FieldCount; i++) row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
        return row;
    }
    static string Value(Dictionary<string,object?> row, string key) => row[key]?.ToString() ?? "";
    static int Id(Dictionary<string,object?> row, string key = "id") => Convert.ToInt32(row[key]);
    static string Hash(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    // Shared by the launcher and the directory so opening all results keeps the same identities.
    internal static string Search(string query,string parameter="$p0")
    {
        var fold=query.Any(char.IsAsciiLetter);
        string Match(string field)=>fold ? $"instr(lower({field}),lower({parameter}))>0" : $"instr({field},{parameter})>0";
        string[] columns=["c.name","c.phone","c.city","c.group_name","p.channel","p.assistant","p.owner","p.note","p.tags",
            "c.job","p.group_code","p.fan_type","p.page","p.vip_code","p.vip_group","p.raw_phone"];
        string text=query.Contains(' ')
            ? Match(string.Join("||' '||",columns.Select(k=>$"coalesce({k},'')")))
            : string.Join(" OR ",columns.Select(Match));
        return $"""
            ({text}
                OR c.id IN (SELECT customer FROM ws_thread WHERE account IN
                    (SELECT code FROM ws_account WHERE lower(code)=lower({parameter})))
                OR c.id IN (SELECT m.customer FROM ws_group g CROSS JOIN ws_member m ON m.group_id=g.id
                    WHERE m.active=1 AND instr(lower(g.external_id||' '||g.name||' '||g.alias),lower({parameter}))>0))
            """;
    }

    internal static Dictionary<int,string> LegacyEntryIssues(ModuleDb sql,JsonElement[] input)=>
        new Service(sql).EntryIssues(input);

    sealed class Service(ModuleDb sql)
    {
        Dictionary<string,object?> Get(int id) =>
            sql.Rows("SELECT "+Columns+From+"WHERE c.id=$p0", Read,id).SingleOrDefault() ?? throw Changed();

        Dictionary<string,object?> Current(JsonElement args, bool archived = false)
        {
            var row = Get(args.Int("id"));
            if (Id(row,"version")!=args.Int("version") || Id(row,"archived")!=(archived?1:0) || Id(row,"merged_into")>0) throw Changed();
            return row;
        }

        void History(int id, string verb, string detail) =>
            sql.Exec("INSERT INTO crm_history(customer,verb,detail) VALUES($p0,$p1,$p2)",id,verb,detail);

        // A checked row is the customer at the revision the operator actually saw.
        // Validate the entire selection in the same transaction as each read or write.
        int[] Selection(JsonElement items,bool archive=false)
        {
            if(items.ValueKind!=JsonValueKind.Array||items.GetArrayLength()==0)
                throw new ArgumentException("请先勾选客户。");
            Dictionary<int,int> versions=[];
            foreach(var item in items.EnumerateArray())
            {
                if(item.ValueKind!=JsonValueKind.Object||item.Int("id")<1||item.Int("version")<1||
                    !versions.TryAdd(item.Int("id"),item.Int("version")))
                    throw new ArgumentException("勾选名单有重复或无效的客户编号，请重新勾选。");
            }
            if(sql.Id("""
                SELECT count(*) FROM json_each($p0) j JOIN ws_customer c ON c.id=CAST(j.key AS INTEGER)
                WHERE c.version=j.value AND c.archived=$p1
                """,JsonSerializer.Serialize(versions),archive)!=versions.Count)
                throw new InvalidOperationException("勾选的客户已变动，请刷新名单后重新勾选。");
            return versions.Keys.ToArray();
        }

        public object List(JsonElement a)
        {
            string section = a.Text("section"), groupBy = a.Text("groupBy");
            int limit = Math.Clamp(a.Int("limit",50),1,1000), offset = a.Int("offset");
            List<string> filters = [section=="封存" ? VisibleArchive : "c.archived=0"];
            List<object> values = [];
            void Where(string condition,object value)
            {
                filters.Add(condition.Replace("?","$p"+values.Count));
                values.Add(value);
            }
            if (section is "热聊" or "VIP") filters.Add(section=="VIP" ? "p.vip=1" : "p.hot=1");
            if (Kinds.Contains(section)) filters.Add(HasEntry(section));
            if (section=="异常") filters.Add(Quality+" IS NOT NULL");
            var q = a.Text("q");
            if (q!="") Where(Search(q,"?"),q);
            if (a.Int("list")>0) Where("EXISTS(SELECT 1 FROM crm_member WHERE list=? AND customer=c.id)",a.Int("list"));
            if (a.TryGetProperty("ids",out var ids)) Where("c.id IN (SELECT value FROM json_each(?))",ids.GetRawText());
            int? expected=null;
            if(a.TryGetProperty("selection",out var selection))
            {
                var checkedIds=Selection(selection,section=="封存");
                expected=checkedIds.Length;
                Where("c.id IN (SELECT value FROM json_each(?))",JsonSerializer.Serialize(checkedIds));
            }
            foreach (string key in new string[]{"city","job","group_name","investor","vip_group"}.Concat(OptionFields))
            {
                string v = a.Text(key);
                if (v!="") Where($"coalesce({(Core.Contains(key)?"c":"p")}.{key},'')=?",v=="未登记"?"":v);
            }
            if (a.Text("tags")!="") Where("instr(p.tags,?)>0",a.Text("tags"));
            if (a.Text("weekly")=="是") filters.Add("""
                EXISTS(SELECT 1 FROM ws_entry e WHERE e.customer=c.id AND e.removed=0 AND e.kind='入金' AND e.status='已核实'
                    AND e.day BETWEEN date('now','localtime','weekday 0','-6 days') AND date('now','localtime'))
                """);
            foreach (string k in new[]{"hot","vip","跟票","报名","开户","入金","due","member","fresh","silent"})
            {
                var check = a.Text(k);
                if (check is not ("是" or "否")) continue;
                var condition = k switch {
                    "hot" or "vip" => $"coalesce(p.{k},0)=1", "due" => Due, "member" => InGroup, "fresh" => Fresh,
                    "silent" => "NOT EXISTS(SELECT 1 FROM ws_visit WHERE customer=c.id AND stamp>=date('now','localtime','-7 days'))",
                    _ => HasEntry(k)
                };
                filters.Add((check=="否"?"NOT ":"")+"("+condition+")");
            }
            var scope = From+"WHERE "+string.Join(" AND ",filters);
            var pars = values.ToArray();
            bool all=filters.Count==1 && section!="封存";
            int total = all ? (int)sql.Id("SELECT count(*) FROM ws_customer WHERE archived=0") :
                (int)sql.Id("SELECT count(*)"+scope,pars);
            if(expected.HasValue && total!=expected.Value)
                throw new InvalidOperationException("部分客户已不在当前分类，请刷新名单后重新勾选。");
            string sort = a.Text("sort");
            var order = sort switch
            {
                "name" or "phone" or "city" or "created_day" => $"c.{sort}",
                "assistant" or "phase" or "rating" => $"p.{sort}",
                _ => "c.id"
            };
            var rows = sql.Rows($"""
                SELECT {Columns},{Due} AS due,{InGroup} AS member,{(section=="异常"?Quality:"NULL")} AS issue,
                    (SELECT group_concat(DISTINCT kind) FROM ws_entry WHERE customer=c.id AND removed=0) AS business
                {scope} ORDER BY {order} {(a.Flag("asc")?"ASC":"DESC")},c.id DESC
                LIMIT $p{values.Count} OFFSET $p{values.Count+1}
                """,Read,[..values,total==0?0:limit,offset]);
            if (a.Flag("export")) return new {total,rows};
            var groups = new List<Dictionary<string,object?>>();
            if (groupBy is "phase" or "city" or "channel" or "assistant" or "group_name")
            {
                string column = (Core.Contains(groupBy) ? "c." : "p.")+groupBy;
                groups = sql.Rows($"SELECT coalesce(nullif({column},''),'未登记') AS label,count(*) AS count {From} WHERE c.archived=0 GROUP BY 1 ORDER BY 2 DESC,1",Read);
            }
            var counts = sql.Rows($"""
                SELECT
                    (SELECT count(*) FROM crm_profile p CROSS JOIN ws_customer c ON p.customer=c.id WHERE p.hot=1 AND c.archived=0) AS 热聊,
                    (SELECT count(*) FROM crm_profile p CROSS JOIN ws_customer c ON p.customer=c.id WHERE p.vip=1 AND c.archived=0) AS VIP,
                    (SELECT count(DISTINCT t.customer) FROM ws_task t CROSS JOIN ws_customer c ON t.customer=c.id
                        WHERE t.status='待跟进' AND c.archived=0) AS due,
                    (SELECT count(DISTINCT m.customer) FROM ws_member m JOIN ws_group g ON m.group_id=g.id
                        CROSS JOIN ws_customer c ON m.customer=c.id WHERE m.active=1 AND c.archived=0
                        AND g.generation=coalesce((SELECT generation FROM maintenance_account WHERE code=''),0)) AS member,
                    (SELECT count(*) FROM ws_customer c INDEXED BY ws_active_day WHERE c.archived=0 AND {Fresh}) AS fresh
                """,Read).Single();
            counts["主档"]=all?total:sql.Id("SELECT count(*) FROM ws_customer WHERE archived=0");
            foreach (var pair in sql.Rows("""
                SELECT kind,count(DISTINCT customer) FROM ws_entry e JOIN ws_customer c ON e.customer=c.id
                WHERE e.removed=0 AND c.archived=0 GROUP BY kind
                """,r=>(kind:r.GetString(0), n:r.GetInt32(1)))) counts[pair.kind] = pair.n;
            var money = sql.Rows("""
                SELECT e.currency,sum(confirmed_minor) AS amount FROM ws_entry e JOIN ws_customer c ON e.customer=c.id
                WHERE c.archived=0 AND e.removed=0 AND e.kind='入金' AND e.status='已核实'
                AND e.day BETWEEN date('now','localtime','weekday 0','-6 days') AND date('now','localtime') GROUP BY e.currency
                """,Read);
            var lists = sql.Rows("""
                SELECT l.id,l.name,count(c.id) AS count FROM crm_list l LEFT JOIN crm_member m ON m.list=l.id
                LEFT JOIN ws_customer c ON c.id=m.customer AND c.archived=0 GROUP BY l.id ORDER BY l.id
                """,Read);
            return new {total,rows,counts,groups,money,lists};
        }


        public object Detail(JsonElement a)
        {
            int id = a.Int("id");
            var row = Get(id);
            if (Id(row,"merged_into")>0) throw new InvalidOperationException("此档案已合并，请打开保留档案。");
            // All joins use stable customer/thread keys. A phone string alone never claims history.
            var history = sql.Rows("""
                SELECT * FROM (
                SELECT stamp,verb,detail,id,'客户 #'||customer AS source FROM crm_history
                    WHERE customer=$p0 OR customer IN(SELECT customer FROM crm_profile WHERE merged_into=$p0)
                UNION ALL SELECT stamp,verb,detail,a.id,'助理 '||t.account FROM ws_activity a JOIN ws_thread t
                    ON a.thread=t.id WHERE t.customer=$p0
                UNION ALL SELECT m.stamp,CASE WHEN m.outgoing THEN '记录回复' ELSE '收到来信' END,
                    substr(m.body,1,240),m.id,'私聊 '||t.account FROM ws_message m JOIN ws_thread t
                    ON m.thread=t.id WHERE t.customer=$p0
                UNION ALL SELECT m.stamp,CASE r.result WHEN 'accept' THEN '已采纳' WHEN 'keep' THEN '保留原值' ELSE '待核对' END,
                    r.field||' · '||r.suggestion||' · '||m.body,r.id,'资料核对 '||t.account FROM ws_review r JOIN ws_thread t
                    ON r.thread=t.id JOIN ws_message m ON m.id=r.answer WHERE t.customer=$p0
                UNION ALL SELECT f.stamp,'补档建议',f.field||' · '||f.suggestion||' · '||f.reason,
                    f.id,'对话证据 '||t.account FROM as_fact f JOIN ws_message m ON m.id=f.message
                    JOIN ws_thread t ON m.thread=t.id WHERE t.customer=$p0
                UNION ALL SELECT day,kind,title||' · '||status,id,'业务' FROM ws_entry WHERE customer=$p0 AND removed=0
                UNION ALL SELECT stamp,'登记回访',details,id,'跟进' FROM ws_visit WHERE customer=$p0
                UNION ALL SELECT e.stamp,CASE e.kind WHEN 'baseline' THEN '初始名册' WHEN 'join' THEN '进群'
                    WHEN 'rejoin' THEN '再次进群' WHEN 'leave' THEN '退群' WHEN 'remove' THEN '移出群' ELSE e.kind END,
                    g.name,e.id,'群组' FROM ws_group_event e JOIN ws_group g ON e.group_id=g.id
                    WHERE e.customer=$p0 AND e.status='applied'
                UNION ALL SELECT created_day,'首次建档',group_name,id,'档案' FROM ws_customer WHERE id=$p0
                ) WHERE $p2='' OR source=$p2 OR instr(source,$p2||' ')=1
                    OR ($p2='对话证据' AND instr(source,'资料核对 ')=1)
                ORDER BY stamp DESC,id DESC,source LIMIT 101 OFFSET $p1
                """,Read,id,Math.Max(0,a.Int("offset")),a.Text("source"));
            var more = history.Count>100;
            if (more) history.RemoveAt(100);
            if(a.Flag("historyOnly")) return new {history,more};
            var related=sql.Rows("""
                SELECT c.id,c.name,c.phone,c.archived,p.vip_code FROM ws_customer c LEFT JOIN crm_profile p ON c.id=p.customer
                WHERE c.id<>$p0 AND p.merged_into IS NULL AND c.id IN(
                    SELECT id FROM ws_customer WHERE phone=$p1 AND phone<>''
                    UNION SELECT v.customer FROM crm_profile v JOIN ws_customer d ON v.customer=d.id
                    WHERE v.vip=1 AND v.vip_code=$p2 AND v.vip_code<>'' AND d.archived=0)
                ORDER BY c.archived,c.id
                """,Read,id,Value(row,"phone"),Id(row,"vip")==1?Value(row,"vip_code"):"");
            var threads = sql.Rows("""
                SELECT t.id,t.account,t.unread,(SELECT count(*) FROM ws_message WHERE thread=t.id) AS messages,
                (SELECT stamp FROM ws_message WHERE id=t.last_message) AS stamp FROM ws_thread t WHERE customer=$p0
                """,Read,id);
            var unlinked=sql.Id("SELECT count(*) FROM as_pending WHERE message IS NULL AND phone=$p0 AND phone<>''",Value(row,"phone"));
            var accounts = sql.Rows("""
                WITH all_codes(code) AS (VALUES('A'),('B'),('C') UNION SELECT code FROM ws_account WHERE code<>'')
                SELECT a.code FROM all_codes a LEFT JOIN maintenance_account m ON a.code=m.code
                WHERE coalesce(m.role,'assistant')='assistant' AND coalesce(m.enabled,1)=1 ORDER BY a.code
                """,r=>r.GetString(0));
            var tasks = sql.Rows("SELECT id,title,status,due,owner FROM ws_task WHERE customer=$p0 ORDER BY id DESC",Read,id);
            var entries = sql.Rows("""
                SELECT id,kind,title,day,status,confirmed_minor,currency FROM ws_entry
                WHERE customer=$p0 AND removed=0 ORDER BY day DESC,id DESC
                """,Read,id);
            var groups = sql.Rows("""
                SELECT g.id,g.name,m.active,m.role,m.stamp,
                    g.generation=coalesce((SELECT generation FROM maintenance_account WHERE code=''),0) AS current
                FROM ws_member m JOIN ws_group g ON g.id=m.group_id
                WHERE m.customer=$p0 ORDER BY m.stamp DESC
                """,Read,id);
            var receipts = sql.Rows("""
                SELECT g.name,t.id,t.message,r.state,r.read_at FROM ws_group_receipt r JOIN ws_group_track t ON t.id=r.track
                JOIN ws_group g ON g.id=t.group_id WHERE r.customer=$p0 ORDER BY r.read_at DESC
                """,Read,id);
            var lists = sql.Rows("SELECT l.* FROM crm_list l JOIN crm_member m ON m.list=l.id WHERE customer=$p0",Read,id);
            var photo = sql.Scalar("SELECT avatar_data FROM crm_profile WHERE customer=$p0",id);
            var request=sql.Rows("SELECT status,reason FROM crm_request WHERE customer=$p0 AND status<>'已撤回'",Read,id).SingleOrDefault();
            return new {row,photo,threads,unlinked,accounts,tasks,entries,groups,receipts,lists,history,more,related,request};
        }

        int Existing(string phone) => phone=="" ? 0 : (int)sql.Id("SELECT id FROM ws_customer WHERE phone=$p0 AND phone<>'' AND archived=0",phone);
        void CheckIdentity(string phone,int id)
        {
            if (phone=="") return;
            if (!ValidPhone(phone)) throw new ArgumentException("号码需为 6 至 15 位数字，可带 + 和区号。");
            if (Maintenance.IsExcluded(sql,phone))
                throw new ArgumentException("号码已排除，请先核对排除范围。");
            int existing = Existing(phone);
            if (existing>0 && existing!=id) throw new ArgumentException($"号码已有客户 #{existing}，请打开已有档案。");
        }

        static string TextField(JsonElement obj,string k,string fallback="")
        {
            if (!obj.TryGetProperty(k,out var item)) return fallback;
            if (Switches.Contains(k)) return item.ToString() switch
            {
                "1" or "True" or "是" or "true" or "有" or "VIP" or "热聊" => "1",
                "0" or "False" or "否" or "false" or "无" or "" => "0",
                _ => throw new ArgumentException("热聊、VIP 和锁定标记请填是或否。")
            };
            return obj.Text(k,k=="note" ? 4000 : k=="tags" ? 500 : k=="phone" ? 40 : k=="group_code" ? 180 : 120);
        }
        static string Date(string value)
        {
            if (value!="" && !DateTime.TryParseExact(value,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))
                throw new ArgumentException("请按年-月-日填写日期。");
            return value;
        }
        static Dictionary<string,string> FieldsOf(Dictionary<string,object?>? row) =>
            Fields.ToDictionary(key=>key,key=>row==null ? (Switches.Contains(key)?"0":"") : Value(row,key=="phone"?"raw_phone":key));

        static readonly string ProfileWrite = $"""
            INSERT INTO crm_profile(customer,raw_phone,{string.Join(',',Profile)})
            VALUES($p0,$p1,{string.Join(',',Profile.Select((k,i)=>"$p"+(i+2)))})
            ON CONFLICT(customer) DO UPDATE SET raw_phone=excluded.raw_phone,
            {string.Join(',',Profile.Select(k=>k+"=excluded."+k))}
            """;

        int Write(Dictionary<string,object?>? old, Dictionary<string,string> next, string verb)
        {
            var id = old==null ? 0 : Id(old);
            string phone = Normalize(next["phone"]);
            if (next["name"]=="") throw new ArgumentException("请填写姓名。");
            Date(next["created_day"]);
            bool newNumber = old==null || phone!=Value(old,"phone");
            if (newNumber) CheckIdentity(phone,id);
            if (old==null)
            {
                id = (int)sql.Id("""
                    INSERT INTO ws_customer(name,phone,job,city,years,group_name,created_day)
                    VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6) RETURNING id
                    """,next["name"],phone,next["job"],next["city"],next["years"],next["group_name"],next["created_day"]);
            }
            else
            {
                if (sql.Exec("""
                    UPDATE ws_customer SET name=$p0,phone=$p1,job=$p2,city=$p3,years=$p4,group_name=$p5,created_day=$p6,
                    version=version+1 WHERE id=$p7 AND version=$p8 AND archived=0
                    """,next["name"],phone,next["job"],next["city"],next["years"],next["group_name"],next["created_day"],
                    id,Id(old,"version"))!=1) throw Changed();
                if (newNumber) sql.Exec("UPDATE crm_profile SET checked_phone='' WHERE customer=$p0",id);
            }
            sql.Exec(ProfileWrite,[id,next["phone"],..Profile.Select(k=>next[k])]);
            var before = FieldsOf(old);
            var delta = next.Where(p=>p.Value!=before[p.Key]).ToDictionary(p=>p.Key,p=>new[]{before[p.Key],p.Value});
            History(id,verb,JsonSerializer.Serialize(delta));
            if (newNumber && phone!="") Assistant.LinkPending(sql,phone);
            return id;
        }

        static void RejectRegistry(JsonElement row)
        {
            if(row.Flag("fromDatabase") && row.Text("kind")=="baseline")
                throw new ArgumentException("旧库名册请从群组监控单独导入。");
            if(row.Text("kind") is "手机号登记" or "号码台账")
                throw new ArgumentException("请从独立的手机号登记入口导入号码。");
        }

        public object Save(JsonElement a)
        {
            RejectRegistry(a);
            var old = a.Int("id")==0 ? null : Current(a);
            var fields = FieldsOf(old);
            foreach (var k in Fields) fields[k]=TextField(a,k,fields[k]);
            if (old==null && fields["created_day"]=="") fields["created_day"]=DateTime.Today.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
            if(a.TryGetProperty("pending",out _))
                throw new InvalidOperationException("私聊只能关联已有客户，请在客户中心或群组监控建档。");
            int duplicate = Existing(Normalize(fields["phone"]));
            if (duplicate!=0 && duplicate!=a.Int("id")) return new { duplicate };
            var verb = old==null ? "新建客户" : "编辑资料";
            int id = Write(old,fields,verb);
            if (a.TryGetProperty("photo",out _))
            {
                var photo = a.Text("photo",3*1024*1024);
                if (photo!="" && !new[]{"jpeg","png","webp","gif"}.Any(t=>photo.StartsWith("data:image/"+t+";base64,",StringComparison.Ordinal)))
                    throw new ArgumentException("请选择 PNG、JPEG、GIF 或 WebP 头像。");
                sql.Exec("UPDATE crm_profile SET avatar_data=$p1 WHERE customer=$p0",id,photo);
                History(id,"更换头像",photo==""?"已移除":"本机导入");
            }
            if (a.TryGetProperty("checked",out _))
            {
                var status = a.Flag("checked") ? "已核实" : "";
                sql.Exec("UPDATE crm_profile SET checked_phone=$p1 WHERE customer=$p0",id,status);
                History(id,"号码复核",status==""?"已撤销":status);
            }
            sql.Log(verb,fields["name"]);
            return new {id};
        }

        public object Archive(JsonElement a)
        {
            bool restore = a.Flag("restore");
            var c = Current(a,restore);
            string reason = a.Text("reason",500);
            if (!restore && reason=="") throw new ArgumentException("请填写封存原因。");
            if (restore) { CheckRequest(Id(c)); CheckIdentity(Value(c,"phone"),Id(c)); }
            var verb = restore ? "恢复客户" : "封存客户";
            sql.Exec("UPDATE ws_customer SET archived=$p1,version=version+1 WHERE id=$p0",Id(c),!restore);
            sql.Exec("""
                INSERT INTO crm_profile(customer,archive_reason) VALUES($p0,$p1)
                ON CONFLICT(customer) DO UPDATE SET archive_reason=excluded.archive_reason
                """,Id(c),restore ? "" : reason);
            History(Id(c),verb,reason);
            sql.Log(verb,Value(c,"name"));
            if (restore) Assistant.LinkPending(sql,Value(c,"phone"));
            return new {id=Id(c)};
        }

        void CheckRequest(int id)
        {
            if (sql.Id("SELECT 1 FROM crm_request WHERE customer=$p0 AND status<>'已撤回'",id)==1)
                throw new ArgumentException("请先撤回永久删除申请。");
        }

        // Clearing only records the visible archive versions in a reversible batch.
        // A later restore or a new archive gets a different version and remains independent.
        public object Clear(JsonElement args,bool commit)
        {
            const string eligible="SELECT c.id,c.version"+From+"WHERE "+VisibleArchive+"""

                AND NOT EXISTS(SELECT 1 FROM crm_request r WHERE r.customer=c.id AND r.status<>'已撤回') ORDER BY c.id
                """;
            var keys=sql.Rows(eligible,r=>new {id=r.GetInt64(0),version=r.GetInt64(1)});
            var held=sql.Id("SELECT count(*)"+From+"WHERE "+VisibleArchive)-keys.Count;
            var links=sql.Rows("WITH items AS MATERIALIZED ("+eligible+") SELECT "+string.Join(",",
                Links.Select(pair=>$"(SELECT count(*) FROM {pair.Key} WHERE customer IN(SELECT id FROM items)) AS [{pair.Value}]")),Read).Single();
            string revision=Hash(new {keys,links,held});
            if (!commit) return new {count=keys.Count,held,links,revision};
            if (keys.Count==0 || args.Text("revision")!=revision) throw Changed();
            int batch=Batch("清空回收站");
            sql.Exec($"""
                INSERT INTO crm_change(batch,customer,version,previous)
                SELECT $p0,id,version,'封存' FROM ({eligible});
                UPDATE crm_batch SET count=$p1 WHERE id=$p0;
                """,batch,keys.Count);
            sql.Log("清空回收站",$"批次 #{batch} · 已备份并收起 {keys.Count} 份封存档案");
            return new {batch,count=keys.Count};
        }

        // An application is an audit record only. Confirming it never deletes a profile or its business data.
        public object Request(JsonElement a)
        {
            int id=Id(Current(a,true));
            string action=a.Text("action"),reason=a.Text("reason",500);
            if (action=="申请")
            {
                CheckRequest(id);
                if (reason=="") throw new ArgumentException("请填写申请原因。");
                sql.Exec("""
                    INSERT INTO crm_request(customer,reason,status) VALUES($p0,$p1,'待确认')
                    ON CONFLICT(customer) DO UPDATE SET reason=excluded.reason,status='待确认'
                    """,id,reason);
            }
            else if (action=="确认")
            {
                if (a.Text("confirm")!=id.ToString()) throw new ArgumentException("客户编号不符。");
                if (sql.Exec("UPDATE crm_request SET status='已确认' WHERE customer=$p0 AND status='待确认'",id)!=1) throw Changed();
            }
            else if (action=="撤回")
            {
                if (sql.Exec("UPDATE crm_request SET status='已撤回' WHERE customer=$p0 AND status<>'已撤回'",id)!=1) throw Changed();
            }
            else throw new ArgumentException("永久删除未开放。");
            sql.Exec("UPDATE ws_customer SET version=version+1 WHERE id=$p0",id);
            History(id,"永久删除申请 · "+action,reason==""?"保留档案和关联记录":reason);
            sql.Log("永久删除申请 · "+action,"客户 #"+id);
            return new {id};
        }

        public object Vip(JsonElement a,bool commit)
        {
            var owner=Current(a);
            string code=Value(owner,"vip_code");
            if (code=="" || Id(owner,"vip")!=1) throw new ArgumentException("当前档案没有有效 VIP 编号。");
            var rows=sql.Rows("""
                SELECT c.id,c.name,c.phone,c.version FROM crm_profile p JOIN ws_customer c ON c.id=p.customer
                WHERE c.archived=0 AND p.vip_code=$p0 AND p.vip=1 ORDER BY c.id
                """,Read,code);
            if (rows.Count<2) throw Changed();
            var revision=Hash(new {owner=Id(owner),code,rows});
            if (!commit) return new {rows,code,revision};
            if (a.Text("revision")!=revision) throw Changed();
            int batch=Batch("VIP 编号归属");
            foreach (var item in rows)
            {
                int id=Id(item);
                Snapshot(batch,id,Get(id));
                if(id!=Id(owner)) sql.Exec("UPDATE crm_profile SET vip_code='' WHERE customer=$p0",id);
                sql.Exec("UPDATE ws_customer SET version=version+1 WHERE id=$p0",id);
                History(id,"核对 VIP 编号",code+" → 客户 #"+Id(owner));
            }
            sql.Exec("UPDATE crm_batch SET count=$p1 WHERE id=$p0",batch,rows.Count);
            sql.Log("核对 VIP 编号","批次 #"+batch);
            return new {batch};
        }

        public object Category(JsonElement a)
        {
            int id = a.Int("list");
            var name = a.Text("name",80);
            var op = a.Text("op");
            if (id>0 && sql.Id("SELECT count(*) FROM crm_list WHERE id=$p0",id)!=1) throw Changed();
            if (op is "add" or "remove")
            {
                if (id==0) throw new ArgumentException("请选择名单。");
                if(a.TryGetProperty("expectedName",out _) &&
                    sql.Id("SELECT count(*) FROM crm_list WHERE id=$p0 AND name=$p1",id,a.Text("expectedName",80))!=1)
                    throw Changed();
                var ids = a.TryGetProperty("selection",out var selection)
                    ? JsonSerializer.Serialize(Selection(selection)) : a.GetProperty("ids").GetRawText();
                var count = sql.Exec(op=="add" ? """
                    INSERT OR IGNORE INTO crm_member(list,customer)
                    SELECT $p0,id FROM ws_customer WHERE archived=0 AND id IN(SELECT value FROM json_each($p1))
                    """ : "DELETE FROM crm_member WHERE list=$p0 AND customer IN(SELECT value FROM json_each($p1))",id,ids);
                sql.Log(op=="add"?"加入名单":"移出名单",$"名单 #{id} · {count} 人");
                return new {count};
            }
            if (op=="delete" && id>0) sql.Exec("DELETE FROM crm_list WHERE id=$p0",id);
            else
            {
                if (name=="") throw new ArgumentException("请填写名单名称。");
                if (sql.Id("SELECT count(*) FROM crm_list WHERE name=$p0 AND id<>$p1",name,id)>0) throw new ArgumentException("已有同名名单。");
                if (id>0) sql.Exec("UPDATE crm_list SET name=$p1 WHERE id=$p0",id,name);
                else id=(int)sql.Id("INSERT INTO crm_list(name) VALUES($p0) RETURNING id",name);
            }
            return new {id};
        }

        public object Views(JsonElement a) => sql.Rows("SELECT name,value FROM crm_view WHERE kind=$p0 ORDER BY name",Read,a.Text("kind"));

        public object Options()
        {
            // Existing customer values are suggested until hidden. Editing suggestions never rewrites history.
            var known = string.Join(" UNION ALL ", OptionFields.Select(k =>
                $"SELECT '{k}' AS field,{k} AS value FROM crm_profile WHERE {k}<>'' GROUP BY {k}"));
            var options = sql.Rows($"""
                SELECT field,value FROM ({known} UNION SELECT field,value FROM crm_option)
                EXCEPT SELECT field,value FROM crm_option WHERE hidden=1 ORDER BY 1,2
                """,r=>(key:r.GetString(0),value:r.GetString(1)));
            return options.GroupBy(p=>p.key).ToDictionary(group=>group.Key,group=>group.Select(p=>p.value).ToArray());
        }

        public object Option(JsonElement a)
        {
            string field=a.Text("field");
            int max=field=="group_code"?180:120;
            string previous=a.Text("previous",max),value=a.Text("value",max);
            if (!OptionFields.Contains(field) || (value=="" && previous=="")) throw new ArgumentException("请填写有效的选项。");
            void Set(string text,bool hidden) => sql.Exec("""
                INSERT INTO crm_option(field,value,hidden) VALUES($p0,$p1,$p2)
                ON CONFLICT(field,value) DO UPDATE SET hidden=excluded.hidden
                """,field,text,hidden);
            if (previous!="") Set(previous,true);
            if (value!="") Set(value,false);
            sql.Log("调整客户字典",previous==""?value:previous+" → "+(value!=""?value:"移除选项"));
            return new {field};
        }
        public object SaveView(JsonElement a)
        {
            string name=a.Text("name",4096),kind=a.Text("kind");
            if (name=="") throw new ArgumentException("请填写名称。");
            if (a.Flag("remove")) sql.Exec("DELETE FROM crm_view WHERE kind=$p0 AND name=$p1",kind,name);
            else sql.Exec("INSERT OR REPLACE INTO crm_view VALUES($p0,$p1,$p2)",kind,name,a.Text("value",16*1024*1024));
            return new {name};
        }

        // Store only parsed cells in the encrypted workspace, never the source workbook or its macros.
        // A version check covers every page, so concurrent saves cannot replace or mix drafts.
        public object Draft(string action,JsonElement args,Upload? staged)
        {
            const string key=" FROM crm_view WHERE kind='draft' AND name='快速录入'";
            string revision=(string?)sql.Scalar("SELECT coalesce(json_extract(value,'$.revision'),'legacy')"+key)??"";
            if(action=="customers.draftInfo") return new {revision};
            if(args.Text("revision")!=revision)
                throw new InvalidOperationException("其他窗口已更新草稿。请读取最新草稿后再保存。");
            if(action=="customers.draftRead")
            {
                int page=args.Int("page",-1);
                object? json=page<0?sql.Scalar("SELECT value"+key):
                    sql.Scalar("SELECT value FROM crm_view WHERE kind='draftRows' AND name=$p0",page.ToString());
                return new {json=(string?)json??throw Changed()};
            }
            var content=args.GetProperty("content");
            int count=content.GetProperty("sheets").EnumerateArray().Sum(s=>s.Int("count"));
            if(count!=(staged?.Offset??0) || staged?.Workbook!=null || (count==0 && content.Text("text",262144)==""))
                throw new ArgumentException("草稿内容不完整，请重新选择文件。");
            revision=Guid.NewGuid().ToString("N");
            int pages=staged?.Parts.Count??0;
            sql.Exec("DELETE FROM crm_view WHERE kind='draftRows'");
            for(int i=0;i<pages;++i)
                sql.Exec("INSERT INTO crm_view VALUES('draftRows',$p0,$p1)",i.ToString(),staged!.Parts[i].GetRawText());
            sql.Exec("INSERT OR REPLACE INTO crm_view VALUES('draft','快速录入',$p0)",
                JsonSerializer.Serialize(new {revision,content,pages}));
            return new {revision};
        }


        record Plan(JsonElement input, Dictionary<string,object?>? old, Dictionary<string,string> fields,
            string status, string reason, string due);

        // Fetch candidate ownership once per page. Only new customers without waiting conversations can take
        // the set-based insert path. Changes to existing profiles retain the normal version and history checks.
        readonly Dictionary<string,Dictionary<string,object?>> existing=[];
        readonly HashSet<string> excluded=[],archived=[],waiting=[];
        // An alternative spelling is a reason to review ownership, never a key to merge on.
        readonly Dictionary<string,string[]> databaseAliases=[];
        static string PhoneOf(JsonElement row)=>row.TryGetProperty("phone",out var p) &&
            p.ValueKind==JsonValueKind.String?Normalize(p.GetString()!):"";

        static string[] Aliases(string phone,bool zhike)
        {
            var digits=phone.TrimStart('+');
            // A WS +91 number can arrive after a ten-digit Zhike record.
            if(!zhike && !(phone.Length==13 && phone.StartsWith("+91",StringComparison.Ordinal)))
                return [phone==digits?"+"+digits:digits];
            if(digits.StartsWith("00",StringComparison.Ordinal)) digits=digits[2..];
            string[] keys=digits.Length==10 ? [digits,"91"+digits] :
                digits.Length==12 && digits.StartsWith("91",StringComparison.Ordinal) ? [digits,digits[2..]] : [digits];
            return keys.SelectMany(key=>new[]{key,"+"+key,"00"+key}).Where(key=>key!=phone).ToArray();
        }

        void CollectAliases(IEnumerable<JsonElement> input)
        {
            foreach(var row in input)
            {
                if(!row.Flag("fromDatabase") || row.Flag("skip")) continue;
                string phone=PhoneOf(row);
                if(ValidPhone(phone)) databaseAliases[phone]=Aliases(phone,row.Flag("zhike"));
            }
        }

        string? PhoneIssue(JsonElement row,string phone)
        {
            if (!ValidPhone(phone)) return "请核对手机号和区号。";
            if (excluded.Contains(phone)) return "号码已排除，请先核对排除范围。";
            if (databaseAliases.Count>0 && row.Flag("fromDatabase") && databaseAliases.TryGetValue(phone,out var aliases))
            {
                if (row.Text("name")=="") return "旧库主档缺少姓名，请先核实归属。";
                if (aliases.Any(excluded.Contains)) return "其他区号写法命中排除号码，请先核对排除范围。";
                if (aliases.Any(archived.Contains)) return "其他区号写法已有封存记录，请先核实归属。";
                if (aliases.Any(existing.ContainsKey)) return "已有疑似同号客户，请先核对号码和区号。";
                if (aliases.Any(databaseAliases.ContainsKey)) return "同批次存在疑似同号客户，请先核对区号。";
            }
            return null;
        }

        // Business history can only attach to an existing, unambiguous profile.
        public Dictionary<int,string> EntryIssues(JsonElement[] input)
        {
            Dictionary<int,string> issues=[];
            var indices=Enumerable.Range(0,input.Length).Where(i=>input[i].Flag("fromDatabase") &&
                !input[i].Flag("skip") && input[i].Text("kind")!="客户").ToArray();
            if(indices.Length==0)return issues;
            var records=indices.Select(i=>input[i]).ToArray();
            CollectAliases(records);
            Lookup(records,ownersOnly:true);
            foreach(int i in indices)
            {
                var row=input[i];
                string phone=PhoneOf(row);
                if(PhoneIssue(row,phone) is string reason)issues[i]=reason;
                else if(archived.Contains(phone))issues[i]="号码有封存记录，请先核实归属。";
                else if(!existing.TryGetValue(phone,out var owner))issues[i]="未匹配客户，请先迁移客户主档。";
                else if(Id(owner,"locked")==1)issues[i]="客户档案已锁定，请人工核实。";
                else if(Value(owner,"name")!=row.Text("name"))issues[i]="号码与客户姓名不符，请先核实归属。";
            }
            return issues;
        }

        void Lookup(JsonElement[] page,bool ownersOnly=false)
        {
            existing.Clear();excluded.Clear();archived.Clear();waiting.Clear();
            var numbers=page.Select(PhoneOf);
            if(databaseAliases.Count>0)
                numbers=numbers.SelectMany(p=>databaseAliases.GetValueOrDefault(p,[]).Prepend(p));
            string phones=JsonSerializer.Serialize(numbers.Distinct());
            string columns=ownersOnly?"c.phone,c.name,c.archived,coalesce(p.locked,0) AS locked":Columns;
            const string keys=" IN (SELECT value FROM json_each($p0) WHERE value<>'')";
            foreach(var row in sql.Rows("SELECT "+columns+From+"WHERE c.phone"+keys,Read,phones))
            {
                string phone=Value(row,"phone");
                if(Id(row,"archived")==1) archived.Add(phone);
                else existing[phone]=row;
            }
            excluded.UnionWith(sql.Rows($"""
                SELECT n.value FROM json_each($p0) n WHERE n.value<>'' AND EXISTS(
                    SELECT 1 FROM crm_excluded WHERE phone IN {Maintenance.ExclusionKeys("n.value")})
                """,r=>r.GetString(0),phones));
            if(!ownersOnly)waiting.UnionWith(sql.Rows($"""
                SELECT DISTINCT phone FROM as_pending WHERE message IS NULL AND phone{keys}
                UNION ALL SELECT w.phone FROM maintenance_account m
                CROSS JOIN {Workspace.DirectorySource} w ON w.account=m.code AND w.generation=m.generation
                    AND w.key IN (SELECT 'directory:'||value FROM json_each($p0) WHERE value<>'')
                WHERE {Workspace.DirectoryCursor}
                """,r=>r.GetString(0),phones));
        }
        Plan Prepare(JsonElement row, HashSet<string> seen, bool bulk)
        {
            Dictionary<string,object?>? old = null;
            Dictionary<string,string> next = [];
            Plan Skip(string reason,string status="异常") => new(row,old,next,status,reason,"");
            try
            {
                if (row.Flag("skip")) return Skip("已手动跳过","跳过");
                if (bulk) old=Current(row);
                else
                {
                    var kind=row.Text("kind");
                    if (kind!="" && kind is not ("客户" or "主档")) return Skip($"请在{kind}中核对原始记录，不直接记入客户。","待分类");
                    var phone=Normalize(row.Text("phone",40));
                    if (PhoneIssue(row,phone) is string problem) return Skip(problem);
                    if (!seen.Add(phone)) return Skip("同批次已出现此号码。","重复");
                    existing.TryGetValue(phone,out old);
                    if (old==null && archived.Contains(phone))
                        return Skip("号码有封存记录，请先核实归属。");
                    if (old!=null && Id(old,"locked")==1) return Skip("此档案已锁定，请人工核实。");
                    if (old!=null && row.Flag("legacy") && row.Text("name") is {Length:>0} name && Value(old,"name")!=name)
                        return Skip("旧表姓名与同号客户不符，请先核实归属。");
                }
                next=FieldsOf(old);
                bool changed=false;
                foreach (var field in row.EnumerateObject())
                {
                    var key=field.Name;
                    if (!next.TryGetValue(key,out var previous)) continue;
                    if (bulk && !OptionFields.Contains(key) && key is not ("tags" or "hot" or "vip" or "vip_group"))
                        throw new ArgumentException("请单独编辑此字段。");
                    if (bulk || old==null || previous=="")
                    {
                        next[key]=TextField(row,key);
                        changed|=next[key]!=previous;
                    }
                }
                if (old==null && next["name"]=="") return Skip("请补充客户姓名。");
                if (old==null && next["created_day"]=="") next["created_day"]=DateTime.Today.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
                Date(next["created_day"]);
                string due=Date(row.Text("due"));
                if (old!=null && !bulk) due="";
                if (!changed && due=="") return Skip(bulk?"保持原值":"已有同号客户，没有空白字段可补。",bulk?"未变":"重复");
                return new(row,old,next,old==null?"新增":bulk?"修改":"补齐",due==""?"":"安排跟进 "+due,due);
            }
            catch (ArgumentException ex) { return Skip(ex.Message); }
        }

        int Batch(string verb) => (int)sql.Id("INSERT INTO crm_batch(verb) VALUES($p0) RETURNING id",verb);
        void Snapshot(int batch,int id,Dictionary<string,object?>? old,int? task=null)
        {
            sql.Exec("INSERT INTO crm_change(batch,customer,previous,version,task) VALUES($p0,$p1,$p2,$p3,$p4)",
                batch,id,old==null?"":JsonSerializer.Serialize(FieldsOf(old)),old==null?1:Id(old,"version")+1,task);
        }

        int InsertNew(List<Plan> plans,int batch)
        {
            if(plans.Count==0) return 0;
            var empty=FieldsOf(null);
            string json=JsonSerializer.Serialize(plans.Select(p=>new {
                p.fields,phone=Normalize(p.fields["phone"]),p.due,
                detail=JsonSerializer.Serialize(p.fields.Where(kv=>empty[kv.Key]!=kv.Value)
                    .ToDictionary(kv=>kv.Key,kv=>new[]{empty[kv.Key],kv.Value}))
            }));
            // The transaction holds the write lock. Reserve IDs by page for the profile, task and undo snapshot.
            long first=sql.Id("SELECT coalesce(max(id),0)+1 FROM ws_customer");
            long task=sql.Id("SELECT coalesce(max(id),0)+1 FROM ws_task");
            string Map(string[] columns)=>string.Join(',',columns.Select(k=>"json_extract(value,'$.fields."+k+"')"));
            sql.Exec($"""
                INSERT INTO ws_customer(id,{string.Join(',',Core)})
                SELECT $p1+key,{Map(Core).Replace("$.fields.phone","$.phone")} FROM json_each($p0);
                INSERT INTO crm_profile(customer,raw_phone,{string.Join(',',Profile)})
                SELECT $p1+key,json_extract(value,'$.fields.phone'),{Map(Profile)} FROM json_each($p0);
                INSERT INTO crm_history(customer,verb,detail)
                SELECT $p1+key,'客户导入 #'||$p2,json_extract(value,'$.detail') FROM json_each($p0);
                INSERT INTO ws_task(id,customer,title,due,owner,source)
                SELECT $p3+key,$p1+key,'客户跟进',json_extract(value,'$.due'),json_extract(value,'$.fields.owner'),'客户导入 #'||$p2
                FROM json_each($p0) WHERE json_extract(value,'$.due')<>'';
                INSERT INTO crm_change(batch,customer,previous,version,task)
                SELECT $p2,$p1+key,'',1,CASE WHEN json_extract(value,'$.due')<>'' THEN $p3+key END FROM json_each($p0);
                """,json,first,batch,task);
            return plans.Count;
        }

        public object Apply(JsonElement args,bool commit,Upload? staged)
        {
            var input=staged==null?args.GetProperty("rows"):default;
            int length=staged?.Offset??input.GetArrayLength();
            if (length is <1 or >100000) throw new ArgumentException("每批可预览 1 至 10 万行。");
            bool bulk=args.Flag("bulk");
            string verb=bulk?"批量修改":"客户导入";
            int batch=commit?Batch(verb):0,count=0,issues=0;
            HashSet<string> seen=[];
            using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            List<object> rows=[];
            if(!bulk && staged==null)CollectAliases(input.EnumerateArray());
            var pages=staged==null?input.EnumerateArray().Chunk(1000):staged.Parts.Select(p=>p.EnumerateArray().ToArray());
            foreach (var page in pages)
            {
                foreach(var row in page)RejectRegistry(row);
                if(!bulk) Lookup(page);
                var plans=page.Select(row=>Prepare(row,seen,bulk)).ToArray();
                var report=plans.Select(p=>new {
                    p.status,p.reason,id=p.old==null?0:Id(p.old),version=p.old==null?0:Id(p.old,"version"),
                    name=p.old==null?p.fields.GetValueOrDefault("name",""):Value(p.old,"name"),
                    changes=p.status is "补齐" or "修改" ? p.fields.Where(kv=>kv.Value!=Value(p.old!,kv.Key=="phone"?"raw_phone":kv.Key))
                        .ToDictionary(x=>x.Key,x=>new[]{Value(p.old!,x.Key),x.Value}) : null
                }).ToArray();
                digest.AppendData(JsonSerializer.SerializeToUtf8Bytes(new {bulk,page,report}));
                if (!commit)
                {
                    rows.AddRange(report);
                    count+=plans.Count(p=>p.status is "新增" or "修改" or "补齐");
                    issues+=plans.Count(p=>p.status is "异常" or "待分类");
                    continue;
                }
                List<Plan> fresh=[];
                foreach (var plan in plans)
                {
                    if (plan.status is "异常" or "待分类")
                    {
                        if (!bulk && plan.input.Int("issueId")==0)
                        {
                            sql.Exec("INSERT INTO crm_issue(batch,source,reason) VALUES($p0,$p1,$p2)",batch,plan.input.GetRawText(),plan.reason);
                            ++issues;
                        }
                        continue;
                    }
                    if (plan.status is not ("新增" or "修改" or "补齐")) continue;
                    int issue=plan.input.Int("issueId");
                    if (page.Length>=50 && plan.old==null && issue==0 && !waiting.Contains(Normalize(plan.fields["phone"])))
                    {
                        fresh.Add(plan);
                        continue;
                    }
                    int id=Write(plan.old,plan.fields,verb+" #"+batch);
                    int? task=null;
                    if (plan.due!="")
                        task=(int)sql.Id("""
                            INSERT INTO ws_task(customer,title,due,owner,source) VALUES($p0,'客户跟进',$p1,$p2,$p3) RETURNING id
                            """,id,plan.due,plan.fields["owner"],verb+" #"+batch);
                    Snapshot(batch,id,plan.old,task);
                    if (issue>0 && sql.Exec("UPDATE crm_issue SET status=$p1 WHERE id=$p0 AND status='待复核'",issue,"已处理 #"+batch)!=1) throw Changed();
                    ++count;
                }
                count+=InsertNew(fresh,batch);
                var duplicates=plans.Where(p=>p.status=="重复").Select(p=>new {
                    phone=Normalize(p.input.Text("phone",40)),sheet=p.input.Text("sheet",512),line=p.input.Int("line")
                }).ToArray();
                if(duplicates.Length>0)
                    sql.Exec("""
                        INSERT INTO crm_duplicate(batch,customer,phone,name,sheet,line)
                        SELECT $p0,c.id,j.value->>'phone',coalesce(c.name,''),j.value->>'sheet',j.value->>'line'
                        FROM json_each($p1) j LEFT JOIN ws_customer c ON c.phone=j.value->>'phone' AND c.archived=0
                        """,batch,JsonSerializer.Serialize(duplicates));
            }
            string revision=Convert.ToHexString(digest.GetHashAndReset());
            if (!commit && staged!=null && args.Flag("paged"))
            {
                staged.Preview=rows;
                return new {rows=PreviewPage(staged,args.Int("offset")),revision,ready=count,issues};
            }
            if (!commit) return new {rows,revision};
            // A stale final page rolls back all preceding inserts in this transaction.
            if (args.Text("revision")!=revision) throw Changed();
            if (count+issues==0) throw new ArgumentException("没有需要写入的变化。");
            sql.Exec("UPDATE crm_batch SET count=$p1 WHERE id=$p0",batch,count);
            sql.Log(verb,$"批次 #{batch} · {count} 人，待复核 {issues} 行");
            return new {batch,count,issues};
        }

        public object Audit(JsonElement a)
        {
            var tab=a.Text("tab");
            var query=tab switch
            {
                "批次" => """
                    SELECT id,verb,count,stamp,undone,EXISTS(SELECT 1 FROM crm_duplicate WHERE batch=b.id) AS duplicates,
                        CASE WHEN verb='混合导入' THEN (SELECT json_extract(summary,'$.sheet') FROM mixed_line
                            WHERE batch=b.id AND position=0 AND json_extract(summary,'$.sourceId')<>'') END AS legacySource
                    FROM crm_batch b
                    """,
                "重复号码" => "SELECT * FROM crm_duplicate WHERE batch=$p0",
                "待复核" => "SELECT * FROM crm_issue WHERE status='待复核'",
                "明细" => "SELECT c.id,c.name,c.phone,x.version,x.previous FROM crm_change x JOIN ws_customer c ON c.id=x.customer WHERE x.batch=$p0",
                _ => "SELECT h.*,c.name FROM crm_history h JOIN ws_customer c ON c.id=h.customer"
            };
            int offset=Math.Max(0,a.Int("offset"));
            object[] values=tab is "明细" or "重复号码"?[a.Int("batch")]:[];
            long total=sql.Id("SELECT count(*) FROM ("+query+")",values);
            var rows=sql.Rows(query+$" ORDER BY id DESC LIMIT 50 OFFSET {offset}",Read,values);
            return new {total,rows};
        }
        public object Ignore(JsonElement a)
        {
            var id=a.Int("id");
            if (sql.Exec("UPDATE crm_issue SET status='已忽略' WHERE id=$p0 AND status='待复核'",id)!=1) throw Changed();
            sql.Log("忽略导入异常",$"原始行 #{id}");
            return new {id};
        }


        // Move explicit ownership links only. Account, message, audit and registry IDs are never rewritten.
        static readonly Dictionary<string,string> Links = new()
        {
            ["ws_thread"]="会话",["ws_task"]="待办",["ws_visit"]="跟进",["ws_entry"]="业务",["ws_proof"]="自述",
            ["ws_first_member"]="首次在群",["ws_member"]="群关系",["ws_group_event"]="群事件",
            ["ws_group_receipt"]="阅读回执",["ws_group_speech"]="群发言",
            ["crm_member"]="自定义名单"
        };
        string Fingerprint(int source,int target)
        {
            var parts=Links.Keys.Select(table=>Hash(sql.Rows($"SELECT rowid,* FROM {table} WHERE customer IN($p0,$p1) ORDER BY rowid",
                Read,source,target))).ToArray();
            var drafts=sql.Rows("""
                SELECT d.thread,d.token FROM as_draft_file d JOIN ws_thread t ON t.id=d.thread
                WHERE t.customer IN($p0,$p1) ORDER BY d.thread
                """,Read,source,target);
            return Hash(new {parts,drafts,a=Get(source),b=Get(target)});
        }
        record Moves(int Source,int Target,Dictionary<string,long[]> References,long? LastMessage=null);

        public object Merge(JsonElement a,bool commit)
        {
            int source=a.Int("source");
            CheckRequest(source);
            var old=Get(source);
            string phone=Value(old,"phone");
            int target=Existing(phone);
            if (Id(old,"archived")!=1 || Id(old,"merged_into")!=0 || !ValidPhone(phone) || target==0)
                throw new ArgumentException("请选择一份已封存且与有效客户同号的档案。");
            CheckIdentity(phone,target);
            if(sql.Id("""
                SELECT 1 FROM ws_thread t JOIN as_draft_file d ON d.thread=t.id WHERE t.customer=$p0 LIMIT 1
                """,source)>0) throw new ArgumentException("封存会话仍有附件草稿，请先核对原会话。");
            if (sql.Id("""
                SELECT EXISTS(SELECT 1 FROM ws_customer c LEFT JOIN crm_profile p ON c.id=p.customer
                WHERE c.phone=$p0 AND c.id NOT IN ($p1,$p2) AND p.merged_into IS NULL
                UNION ALL SELECT 1 FROM ws_group_exclusion WHERE phone=$p0
                UNION ALL SELECT 1 FROM ws_member WHERE customer IN ($p1,$p2) AND phone<>'' AND phone<>$p0)
                """,phone,source,target)>0)
                throw new ArgumentException("存在其他同号档案、监控排除或群身份冲突，请先核实。");
            if (sql.Id("""
                SELECT EXISTS(SELECT 1 FROM ws_entry a JOIN ws_entry b ON a.kind=b.kind
                    WHERE a.customer=$p0 AND b.customer=$p1 AND a.kind IN ('报名','开户'))
                """,source,target)>0) throw new ArgumentException("报名或开户存在重复记录，不能自动合并。");
            foreach (var (table,key) in new[]{("ws_thread","account"),("ws_first_member","group_id"),("ws_member","group_id"),("ws_group_receipt","track"),("crm_member","list")})
                if (sql.Id($"SELECT EXISTS(SELECT 1 FROM {table} a JOIN {table} b ON a.{key}=b.{key} WHERE a.customer=$p0 AND b.customer=$p1)",source,target)>0)
                    throw new ArgumentException(Links[table]+"存在重叠，无法自动合并。");
            var keep=Get(target);
            var fields=FieldsOf(keep);
            var updates=Fields.Where(k=>fields[k]=="" && Value(old,k)!="" && Id(keep,"locked")==0).ToArray();
            foreach (var key in updates) fields[key]=Value(old,key);
            var moves=new Moves(source,target,Links.Keys.ToDictionary(k=>k,k=>sql.Rows($"SELECT rowid FROM {k} WHERE customer=$p0",r=>r.GetInt64(0),source).ToArray()));
            var waiting=sql.Id("SELECT count(*) FROM as_pending WHERE phone=$p0 AND message IS NULL",phone);
            var revision=Hash(new {profiles=Fingerprint(source,target),waiting});
            if (!commit) return new {source,target,from=old,to=keep,updates,revision,waiting,
                counts=moves.References.ToDictionary(p=>Links[p.Key],p=>p.Value.Length)};
            if (a.Text("revision")!=revision) throw Changed();
            int batch=Batch("档案合并");
            Snapshot(batch,target,keep);
            Write(keep,fields,$"合并封存客户 #{source}");
            foreach (var key in Links.Keys) sql.Exec($"UPDATE {key} SET customer=$p1 WHERE customer=$p0",source,target);
            sql.Exec("UPDATE crm_profile SET merged_into=$p1 WHERE customer=$p0",source,target);
            sql.Exec("UPDATE ws_customer SET version=version+1 WHERE id=$p0",source);
            // A backfilled message can predate the thread preview, leaving last_message unchanged.
            moves=moves with {LastMessage=sql.Id("SELECT max(id) FROM ws_message")};
            Assistant.LinkPending(sql,phone);
            sql.Exec("UPDATE crm_batch SET moves=$p1,fingerprint=$p2,count=1 WHERE id=$p0",batch,JsonSerializer.Serialize(moves),Fingerprint(source,target));
            History(source,"合入客户","#"+target);
            sql.Log("档案合并",$"#{source} → #{target}");
            return new {batch,target};
        }

        public object Undo(JsonElement a)
        {
            int batch=a.Int("batch");
            var info=sql.Rows("SELECT * FROM crm_batch WHERE id=$p0 AND undone=0",Read,batch).SingleOrDefault() ?? throw Changed();
            if (Value(info,"verb")==Assistant.FillVerb)
                throw new InvalidOperationException("请从私聊补档的批次记录中确认整批撤销。");
            if (Value(info,"verb")=="清空回收站")
            {
                sql.Exec("UPDATE crm_batch SET undone=1 WHERE id=$p0",batch);
                sql.Log("撤销清空回收站","批次 #"+batch);
                return new {count=Id(info,"count")};
            }
            if (sql.Id("SELECT 1 FROM crm_issue WHERE batch=$p0 AND status LIKE '已处理 #%' LIMIT 1",batch)>0)
                throw new InvalidOperationException("该批次的异常已经另行处理，请先撤销后续操作。");
            if (Value(info,"verb")=="混合导入" && sql.Id("SELECT 1 FROM mixed_batch WHERE batch=$p0 AND active=1",batch)==1)
                throw new InvalidOperationException("请从混合导入批次撤销关联的客户和业务。");
            if (Value(info,"moves")!="")
            {
                var m=JsonSerializer.Deserialize<Moves>(Value(info,"moves"))!;
                if (m.LastMessage is long last && sql.Id("""
                    SELECT 1 FROM ws_thread t JOIN ws_message m ON m.thread=t.id
                    WHERE t.customer=$p0 AND m.id>$p1 LIMIT 1
                    """,m.Target,last)==1)
                    throw new InvalidOperationException("合并后已关联新消息，无法将会话撤回封存档案。");
                if (Fingerprint(m.Source,m.Target)!=Value(info,"fingerprint")) throw Changed();
                foreach (var key in Links.Keys)
                    sql.Exec($"UPDATE {key} SET customer=$p0 WHERE customer=$p1 AND rowid IN(SELECT value FROM json_each($p2))",
                        m.Source,m.Target,JsonSerializer.Serialize(m.References[key]));
                sql.Exec("UPDATE crm_profile SET merged_into=NULL WHERE customer=$p0",m.Source);
                sql.Exec("UPDATE ws_customer SET version=version+1 WHERE id=$p0",m.Source);
                History(m.Source,"撤销合并","恢复封存记录");
            }
            if (sql.Id("""
                SELECT 1 FROM crm_change d JOIN ws_customer c ON d.customer=c.id
                LEFT JOIN ws_task t ON d.task=t.id
                WHERE d.batch=$p0 AND (d.version<>c.version OR c.archived<>0 OR
                    (d.task IS NOT NULL AND (t.id IS NULL OR t.customer<>c.id OR t.version<>1 OR t.status<>'待跟进'))) LIMIT 1
                """,batch)>0) throw Changed();
            sql.Exec("DELETE FROM ws_task WHERE id IN(SELECT task FROM crm_change WHERE batch=$p0 AND task IS NOT NULL)",batch);
            // Check the whole set before reverting any new identity. A failure rolls back tasks too.
            if (sql.Id("""
                SELECT 1 FROM crm_change d WHERE batch=$p0 AND previous='' AND EXISTS(
                    SELECT 1 FROM ws_entry WHERE customer=d.customer UNION ALL SELECT 1 FROM ws_task WHERE customer=d.customer
                    UNION ALL SELECT 1 FROM ws_visit WHERE customer=d.customer UNION ALL SELECT 1 FROM ws_thread WHERE customer=d.customer
                    UNION ALL SELECT 1 FROM ws_member WHERE customer=d.customer UNION ALL SELECT 1 FROM crm_member WHERE customer=d.customer)
                LIMIT 1
                """,batch)>0) throw new InvalidOperationException("新增档案已有会话、名单或业务关联，整批撤销已停止。");
            int archived=sql.Exec("""
                UPDATE ws_customer SET archived=1,version=version+1
                WHERE id IN(SELECT customer FROM crm_change WHERE batch=$p0 AND previous='')
                """,batch);
            sql.Exec("""
                UPDATE crm_profile SET archive_reason='撤销导入 #'||$p0
                WHERE customer IN(SELECT customer FROM crm_change WHERE batch=$p0 AND previous='');
                INSERT INTO crm_history(customer,verb,detail)
                SELECT customer,'撤销导入','批次 #'||$p0 FROM crm_change WHERE batch=$p0 AND previous='';
                """,batch);
            var changes=sql.Rows("SELECT customer,previous FROM crm_change WHERE batch=$p0 AND previous<>''",Read,batch);
            foreach (var row in changes)
                Write(Get(Id(row,"customer")),JsonSerializer.Deserialize<Dictionary<string,string>>(Value(row,"previous"))!,"撤销批次 #"+batch);
            sql.Exec("UPDATE crm_issue SET status='已撤销' WHERE batch=$p0 AND status='待复核'",batch);
            sql.Exec("UPDATE crm_issue SET status='待复核' WHERE status=$p0","已处理 #"+batch);
            sql.Exec("UPDATE crm_batch SET undone=1 WHERE id=$p0",batch);
            sql.Log("撤销"+Value(info,"verb"),"批次 #"+batch);
            return new {count=changes.Count+archived};
        }
    }
}
