using System.Globalization;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Nexus;

// A monitor binding has its own directory. A group name or a missing observation is never an identity or a departure.
public static partial class Groups
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS ws_group(
            id INTEGER PRIMARY KEY,account TEXT NOT NULL DEFAULT '',generation INTEGER NOT NULL,
            name TEXT NOT NULL,external_id TEXT NOT NULL,alias TEXT NOT NULL,channel TEXT NOT NULL,
            watched INTEGER NOT NULL,notify INTEGER NOT NULL,policy TEXT NOT NULL,version INTEGER NOT NULL DEFAULT 1,
            updated TEXT NOT NULL,observed TEXT NOT NULL DEFAULT '',observed_name TEXT NOT NULL DEFAULT '');
        CREATE UNIQUE INDEX IF NOT EXISTS ws_group_key ON ws_group(account,generation,external_id) WHERE external_id<>'';
        CREATE TABLE IF NOT EXISTS ws_group_view(generation INTEGER PRIMARY KEY,state TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS ws_group_name(group_id INTEGER REFERENCES ws_group(id),name TEXT,stamp TEXT);
        CREATE INDEX IF NOT EXISTS ws_names ON ws_group_name(group_id);
        CREATE TABLE IF NOT EXISTS ws_member(
            id INTEGER PRIMARY KEY,group_id INTEGER NOT NULL REFERENCES ws_group(id),identity TEXT NOT NULL,
            name TEXT NOT NULL,phone TEXT NOT NULL,role TEXT NOT NULL,customer INTEGER NOT NULL REFERENCES ws_customer(id),
            active INTEGER NOT NULL,stamp TEXT NOT NULL,kind TEXT NOT NULL,UNIQUE(group_id,customer));
        CREATE INDEX IF NOT EXISTS ws_memberships ON ws_member(customer,active);
        CREATE INDEX IF NOT EXISTS ws_observed_phone ON ws_member(phone);
        CREATE INDEX IF NOT EXISTS ws_member_identity ON ws_member(identity,active) WHERE identity<>'';
        CREATE INDEX IF NOT EXISTS ws_roster ON ws_member(group_id,active,stamp);
        CREATE TABLE IF NOT EXISTS ws_group_identity(
            generation INTEGER,identity TEXT,phone TEXT NOT NULL,stamp TEXT,PRIMARY KEY(generation,identity));
        CREATE INDEX IF NOT EXISTS ws_identity_phone ON ws_group_identity(generation,phone);
        CREATE TABLE IF NOT EXISTS ws_group_event(
            id INTEGER PRIMARY KEY,group_id INTEGER NOT NULL REFERENCES ws_group(id),
            source TEXT NOT NULL,kind TEXT NOT NULL,stamp TEXT NOT NULL,identity TEXT NOT NULL,
            name TEXT NOT NULL,phone TEXT NOT NULL,role TEXT NOT NULL,evidence TEXT NOT NULL,
            member INTEGER REFERENCES ws_member(id),customer INTEGER REFERENCES ws_customer(id),
            resolved TEXT NOT NULL DEFAULT '',status TEXT NOT NULL DEFAULT 'pending',
            reason TEXT NOT NULL DEFAULT '',notice INTEGER NOT NULL DEFAULT 0,cross_groups TEXT NOT NULL DEFAULT '',
            UNIQUE(group_id,source));
        CREATE INDEX IF NOT EXISTS ws_events ON ws_group_event(group_id,stamp DESC,id DESC);
        CREATE INDEX IF NOT EXISTS ws_events_by_customer ON ws_group_event(customer,stamp);
        CREATE INDEX IF NOT EXISTS ws_event_pending ON ws_group_event(group_id,status);
        CREATE INDEX IF NOT EXISTS ws_event_notices ON ws_group_event(group_id,notice);
        CREATE TABLE IF NOT EXISTS ws_group_exclusion(
            generation INTEGER,phone TEXT,stamp TEXT,note TEXT,PRIMARY KEY(generation,phone));
        CREATE TABLE IF NOT EXISTS ws_group_exclusion_log(
            id INTEGER PRIMARY KEY,generation INTEGER,phone TEXT,stamp TEXT,action TEXT,note TEXT);
        CREATE TABLE IF NOT EXISTS ws_group_track(
            id INTEGER PRIMARY KEY,group_id INTEGER REFERENCES ws_group(id),message TEXT NOT NULL,
            label TEXT NOT NULL,stamp TEXT NOT NULL,active INTEGER NOT NULL,UNIQUE(group_id,message));
        CREATE TABLE IF NOT EXISTS ws_group_receipt(
            track INTEGER REFERENCES ws_group_track(id),customer INTEGER REFERENCES ws_customer(id),
            phone TEXT NOT NULL,state TEXT NOT NULL DEFAULT 'unknown',read_at TEXT NOT NULL DEFAULT '',PRIMARY KEY(track,customer));
        CREATE INDEX IF NOT EXISTS ws_receipts_customer ON ws_group_receipt(customer,track);
        CREATE TABLE IF NOT EXISTS ws_group_speech(
            id INTEGER PRIMARY KEY,group_id INTEGER REFERENCES ws_group(id),source TEXT NOT NULL,
            customer INTEGER REFERENCES ws_customer(id),phone TEXT NOT NULL,stamp TEXT NOT NULL,body TEXT NOT NULL,
            UNIQUE(group_id,source));
        """;

    public static void Seed(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        var sql = new ModuleDb(db,tx);
        if (new SqliteConnectionStringBuilder(db.ConnectionString).DataSource!=":memory:")
            throw new InvalidOperationException("只能在体验库加载示例群。");
        var generation = Maintenance.Generation(sql,"");
        sql.Exec("""
            INSERT OR IGNORE INTO ws_group(generation,name,external_id,alias,channel,watched,notify,policy,updated)
            SELECT DISTINCT $p0,group_name,'demo-'||group_name,'','演示',1,1,'unknown',datetime('now','localtime')
            FROM ws_customer WHERE group_name<>''
            """,generation);
        for (int i=1; i<=33; i++)
            sql.Exec("""
                INSERT OR IGNORE INTO ws_group(generation,name,external_id,alias,channel,watched,notify,policy,updated)
                VALUES ($p0,$p1,$p2,'','演示',1,1,'unknown',datetime('now','localtime','-1 day'))
                """,generation,$"体验群 {i:00}",$"demo-{i}");
        sql.Exec("""
            INSERT OR IGNORE INTO ws_member(group_id,customer,name,phone,identity,role,active,stamp,kind)
            SELECT g.id,c.id,c.name,c.phone,'','member',1,c.created_day||' 00:00:00','baseline'
            FROM ws_customer c JOIN ws_group g ON g.external_id='demo-'||c.group_name
            """);
        tx.Commit();
    }

    public static object Run(SqliteConnection db, string action, JsonElement args)
    {
        using var tx = db.BeginTransaction(deferred: action is "groups.directory" or "groups.list" or "groups.portrait" or "groups.coverage");
        var result = InTransaction(db,tx,action,args);
        if (action is "groups.preview" or "groups.trackPreview" or "groups.previewExclusions" or "groups.importPreview") tx.Rollback();
        else tx.Commit();
        return result;
    }

    public static object InTransaction(SqliteConnection db, SqliteTransaction tx, string action, JsonElement args)
    {
        var sql = new ModuleDb(db,tx);
        using var batch = action is "groups.importPreview" or "groups.import" or "groups.roster" or "groups.preview" or "groups.save"
            ? sql.ReuseCommands() : null;
        var store = new Store(sql);
        if (action!="groups.remember" && args.TryGetProperty("generation",out _) && args.Int("generation")!=store.Generation)
            throw new InvalidOperationException("监控号绑定已变化，请刷新后重试。");
        return action switch
        {
            "groups.view" or "groups.remember" => store.View(args,action=="groups.remember"),
            "groups.directory" => store.Directory(args),
            "groups.batchTargets" => store.BatchTargets(),
            "groups.watch" => store.Watch(args),
            "groups.coverage" => store.Coverage(),
            "groups.receiveDirectory" => store.ReceiveDirectory(args),
            "groups.list" => store.List(args),
            "groups.portrait" => store.Portrait(args),
            "groups.save" => store.Save(args),
            "groups.importPreview" or "groups.import" => store.Import(args,action=="groups.import"),
            "groups.roster" or "groups.preview" => store.Receive(args,true),
            "groups.event" => store.Receive(args,false),
            "groups.resolve" or "groups.retry" or "groups.ignore" or "groups.ack" => store.Handle(action,args),
            "groups.exclude" or "groups.previewExclusions" or "groups.restore" => store.Exclusions(action,args),
            "groups.trackPreview" or "groups.track" or "groups.toggle" or "groups.receipt" => store.Reading(action,args),
            "groups.speech" => store.Speech(args),
            _ => throw new ArgumentException("未知群组操作。")
        };
    }

    static string Required(JsonElement args,string key,string label,int length=120)
    {
        var value = args.Text(key,length);
        return value == "" ? throw new ArgumentException("请填写"+label+"。") : value;
    }
    const string Clock = "yyyy-MM-dd HH:mm:ss";
    static string Now() => DateTime.Now.ToString(Clock,CultureInfo.InvariantCulture);
    static string Stamp(JsonElement args)
    {
        var value = args.Text("stamp").Replace('T',' ');
        if (value == "") return Now();
        if (!DateTime.TryParseExact(value,[Clock,"yyyy-MM-dd HH:mm"],CultureInfo.InvariantCulture,DateTimeStyles.None,out var date))
            throw new ArgumentException("请检查记录时间。");
        return date.ToString(Clock,CultureInfo.InvariantCulture);
    }

    static string Phone(string raw) => Registry.PhoneError(raw)=="" ? Registry.PhoneKey(raw) : raw;

    static string InlinePhoto(string value)
    {
        if(!value.StartsWith("data:image/",StringComparison.Ordinal))return "";
        int pos=value.IndexOf(";base64,",StringComparison.Ordinal);
        if(pos is <12 or >24)return "";
        try { return WahaClient.ContactImage(value[(pos+8)..],value[5..pos]); }
        catch(Exception ex) when(ex is FormatException or InvalidOperationException) { return ""; }
    }

    // Exclusion lists accept both spellings. Keep customer and identity joins exact,
    // and transform only the candidate value so the exclusion indexes stay usable.
    static JsonElement.ArrayEnumerator Items(JsonElement args,string key,int limit=10_000)
    {
        if (!args.TryGetProperty(key,out var items) || items.ValueKind!=JsonValueKind.Array ||
            items.GetArrayLength()==0 || items.GetArrayLength()>limit)
            throw new ArgumentException($"请提供 1 至 {limit} 条记录。");
        return items.EnumerateArray();
    }

    sealed record Group(int Id,string Name,string Channel,bool Notify,string Key);
    sealed record Observation(int Id,string Kind,string Stamp,string Identity,string Name,string Phone,string Role,bool Undated);
    sealed class Totals
    {
        public int count {get;set;}
        public int created {get;set;}
        public int pending {get;set;}
        public int excluded {get;set;}
        public int duplicates {get;set;}
        public int stale {get;set;}
    }

    sealed partial class Store(ModuleDb sql)
    {
        readonly long generation = Maintenance.Generation(sql,"");
        public long Generation => generation;

        public object View(JsonElement args,bool save)
        {
            if (save)
            {
                if (args.Int("generation",-1)!=generation) return new {saved=false};
                var state=args.GetProperty("state");
                if (state.ValueKind!=JsonValueKind.Object || state.GetRawText().Length>4096)
                    throw new ArgumentException("请检查群组视图设置。");
                sql.Exec("""
                    INSERT INTO ws_group_view VALUES($p0,$p1)
                    ON CONFLICT(generation) DO UPDATE SET state=$p1 WHERE state<>$p1
                    """,generation,state.GetRawText());
                return new {saved=true};
            }
            var data=sql.Scalar("SELECT state FROM ws_group_view WHERE generation=$p0",generation) as string ?? "{}";
            return new {generation,state=JsonSerializer.Deserialize<JsonElement>(data)};
        }

        Group Monitor(JsonElement args)
        {
            Maintenance.RequireReceiver(sql,"","monitor");
            var group = sql.Rows("""
                SELECT id,name,channel,notify,external_id FROM ws_group
                WHERE id=$p0 AND account='' AND generation=$p1 AND watched=1 AND external_id<>''
                """,r=>new Group(r.GetInt32(0),r.GetString(1),r.GetString(2),r.GetBoolean(3),r.GetString(4)),args.Int("groupId"),generation);
            return group.SingleOrDefault() ?? throw new InvalidOperationException("请核对当前监控号、群组标识和监测范围。");
        }

        public object BatchTargets() => sql.Rows("""
            SELECT id,name,alias,channel,external_id AS externalId,watched,version,policy FROM ws_group
            WHERE account='' AND generation=$p0 ORDER BY name,id
            """,Row,generation);

        public object Watch(JsonElement args)
        {
            if(!args.Flag("confirm") || args.Int("generation",-1)!=generation)
                throw new ArgumentException("请核实监控号并确认本次监测范围。");
            bool watch=args.Flag("watched");
            if(watch)Maintenance.RequireReceiver(sql,"","monitor");
            string stamp=Now();
            int count=0;
            using var commands=sql.ReuseCommands();
            foreach(var row in Items(args,"targets"))
            {
                if(sql.Exec("""
                    UPDATE ws_group SET watched=$p0,updated=$p1,version=version+1
                    WHERE account='' AND generation=$p2 AND id=$p3 AND version=$p4 AND watched<>$p0
                    AND ($p0=0 OR external_id<>'')
                    """,watch,stamp,generation,row.Int("id"),row.Int("version"))!=1)
                    throw new InvalidOperationException("群组已变化或缺少群编号，本批未修改。请刷新后再试。");
                count++;
            }
            sql.Log(watch?"批量恢复监测":"批量暂停监测",count+" 个群");
            return new {count};
        }

        public object Save(JsonElement a)
        {
            int id = a.Int("id");
            int synced=0;
            string name=Required(a,"name","群名称"), alias=a.Text("alias",120), key=a.Text("externalId",180);
            string channel=a.Text("channel",120), policy=a.Text("policy",20,"unknown");
            bool watched=a.Flag("watched",true), notify=a.Flag("notify",true);
            if (policy is not ("unknown" or "all" or "admins")) throw new ArgumentException("请选择发言权限。");
            if (key!="" && sql.Id("SELECT count(*) FROM ws_group WHERE generation=$p0 AND external_id=$p1 AND id<>$p2",generation,key,id)>0)
                throw new InvalidOperationException("该标识已登记，请打开已有群组。");
            if (id==0)
                id=(int)sql.Id("""
                    INSERT INTO ws_group(generation,name,external_id,alias,channel,watched,notify,policy,updated)
                    VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8) RETURNING id
                    """,generation,name,key,alias,channel,watched,notify,policy,Now());
            else
            {
                var previous=sql.Scalar("SELECT channel FROM ws_group WHERE id=$p0",id) as string ?? "";
                sql.Exec("INSERT INTO ws_group_name SELECT id,name,$p0 FROM ws_group WHERE id=$p1 AND name<>$p2",Now(),id,name);
                if (sql.Exec("""
                    UPDATE ws_group SET name=$p0,external_id=$p1,alias=$p2,channel=$p3,watched=$p4,notify=$p5,
                    policy=$p6,updated=$p7,version=version+1 WHERE id=$p8 AND generation=$p9 AND version=$p10 AND
                    (external_id='' OR external_id=$p1)
                    """,name,key,alias,channel,watched,notify,policy,Now(),id,generation,a.Int("version"))!=1)
                    throw new InvalidOperationException("群组资料已变化或尝试更改已登记的稳定标识，请刷新后重试。");
                if(channel!="" && key!="" && channel!=previous)
                {
                    Maintenance.RequireReceiver(sql,"","monitor");
                    synced=SyncProfiles(id,previous);
                }
            }
            sql.Log("登记本地群组",name);
            return new {id,synced};
        }

        // A new observation targets one validated membership. A channel edit revisits
        // the whole group, including customers filed before a channel was configured.
        int SyncProfiles(int groupId,string previousChannel="",long memberId=0,string photo="")
        {
            var scope=memberId==0?"m.group_id=$p0 AND "+Readable:"m.id=$p0";
            var profiles=sql.Rows($"""
                SELECT c.id,c.phone,c.name,c.group_name,m.name,g.name,g.external_id,g.channel,
                    coalesce(p.group_code,''),coalesce(p.channel,''),c.avatar IS NULL AND coalesce(p.avatar_data,'')='',
                    {Workspace.MissingName}
                FROM ws_member m JOIN ws_group g ON g.id=m.group_id JOIN ws_customer c ON c.id=m.customer
                LEFT JOIN crm_profile p ON p.customer=c.id WHERE coalesce(p.locked,0)=0 AND {scope}
                """,r=>new {customer=r.GetInt32(0),phone=r.GetString(1),name=r.GetString(2),source=r.GetString(3),
                    observed=r.GetString(4),group=r.GetString(5),key=r.GetString(6),channel=r.GetString(7),
                    code=r.GetString(8),current=r.GetString(9),missingPhoto=r.GetBoolean(10),missingName=r.GetBoolean(11)},memberId==0?groupId:memberId);
            int changed=0;
            foreach(var p in profiles)
            {
                var observed=p.missingName?WahaClient.GroupLabel(p.phone,p.observed):"";
                var name=observed!=""?observed:p.name;
                var image=p.missingPhoto && photo!="" && sql.Id(
                    "SELECT 1 FROM crm_history WHERE customer=$p0 AND verb='更换头像' LIMIT 1",p.customer)==0
                    ?InlinePhoto(photo):"";
                // A different group or a manually corrected channel wins over later observations.
                bool source=p.code==p.key || p.code=="" && (p.source=="" || p.source==p.group);
                var code=source?p.key:p.code;
                var group=source && p.source==""?p.group:p.source;
                var channel=p.current;
                if(source && p.channel!="" && p.channel!=p.current && (p.current=="" || p.code==p.key && p.current==previousChannel)
                    && sql.Id("""
                        SELECT 1 FROM crm_history WHERE customer=$p0 AND
                            CASE WHEN json_valid(detail) THEN detail->>'$.channel[1]' END=$p1 LIMIT 1
                        """,p.customer,p.current)==0)channel=p.channel;
                if(name==p.name && group==p.source && channel==p.current && code==p.code && image=="")continue;
                sql.Exec("UPDATE ws_customer SET name=$p1,group_name=$p2,version=version+1 WHERE id=$p0",p.customer,name,group);
                sql.Exec("""
                    INSERT INTO crm_profile(customer,raw_phone,group_code,channel,avatar_data) VALUES($p0,$p1,$p2,$p3,$p4)
                    ON CONFLICT(customer) DO UPDATE SET group_code=excluded.group_code,channel=excluded.channel,
                        avatar_data=coalesce(nullif(excluded.avatar_data,''),avatar_data)
                    """,p.customer,p.phone,code,channel,image);
                sql.Exec("INSERT INTO crm_history(customer,verb,detail) VALUES($p0,'群组同步',$p1)",p.customer,p.group+" · "+p.key);
                changed++;
            }
            return changed;
        }

        public object ReceiveDirectory(JsonElement a)
        {
            Maintenance.RequireReceiver(sql,"","monitor");
            string stamp=Stamp(a);
            int count=0;
            foreach (var row in Items(a,"rows"))
            {
                string key=Required(row,"group","稳定群标识",180), name=Required(row,"title","群名称");
                var old=sql.Rows("""
                    SELECT id,name,observed,observed_name FROM ws_group WHERE account='' AND generation=$p0 AND external_id=$p1
                    """,r=>new {id=r.GetInt32(0),name=r.GetString(1),observed=r.GetString(2),source=r.GetString(3)},generation,key).SingleOrDefault();
                if (old==null)
                    sql.Exec("""
                        INSERT INTO ws_group(generation,external_id,name,alias,channel,watched,notify,policy,observed,updated,observed_name)
                        VALUES($p0,$p1,$p2,'','',1,1,'unknown',$p3,$p3,$p2)
                        """,generation,key,name,stamp);
                else
                {
                    if (old.observed==stamp && old.source!=name)
                        throw new ArgumentException("同一时间的群目录名称冲突，请核对来源。");
                    if (string.CompareOrdinal(old.observed,stamp)>=0) continue;
                    if (old.name!=name) sql.Exec("INSERT INTO ws_group_name VALUES($p0,$p1,$p2)",old.id,old.name,stamp);
                    sql.Exec("""
                        UPDATE ws_group SET name=$p0,observed_name=$p0,observed=$p1,updated=max(updated,$p1),version=version+1 WHERE id=$p2
                        """,name,stamp,old.id);
                }
                count++;
            }
            if (count>0) sql.Log("读取授权群目录",count+" 个群组");
            return new {count};
        }

        bool Excluded(string phone) => phone!="" && sql.Id("""
            SELECT EXISTS(SELECT 1 FROM crm_excluded WHERE phone IN ($p1,'+'||$p1))
                OR EXISTS(SELECT 1 FROM ws_group_exclusion WHERE generation=$p0 AND phone IN ($p1,'+'||$p1))
            """,generation,Registry.PhoneKey(phone).TrimStart('+'))!=0;

        // A conflicting snapshot cannot safely establish the first identity it contains.
        static (HashSet<string> ids,HashSet<string> phones) Conflicts(IEnumerable<JsonElement> rows)
        {
            var pairs=rows.Select(r=>(key:r.Text("identity",180),phone:Phone(r.Text("phone",48))))
                .Where(p=>p.key!="" && Registry.PhoneError(p.phone)=="").Distinct().ToArray();
            return (pairs.GroupBy(p=>p.key).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet(),
                pairs.GroupBy(p=>p.phone).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet());
        }

        public object Receive(JsonElement args,bool roster)
        {
            var group=Monitor(args);
            var stamp=Stamp(args);
            var total=new Totals();
            var source=roster ? "名单/"+Required(args,"batch","名单批次") : "事件/"+Required(args,"source","来源事件编号");
            if (!roster) Observe(group,args,source,stamp,roster,total);
            else
            {
                var rows=Items(args,"rows").ToArray();
                bool complete=args.Flag("complete"),undated=args.Text("stamp")=="";
                if (complete && args.Int("expected",-1)!=rows.Length)
                    throw new ArgumentException("来源声明人数与实际名册行数不符。");
                bool Recorded(int line) => sql.Id("SELECT id FROM ws_group_event WHERE group_id=$p0 AND source=$p1",
                    group.Id,source+"/"+line)!=0;
                if (Recorded(1) && (!Recorded(rows.Length) || Recorded(rows.Length+1)))
                    throw new ArgumentException("同一个名册批次的行数发生变化，请核对来源编号。");
                var (ambiguous,shared)=Conflicts(rows);
                var extent=(complete?"来源声明完整":"未声明完整")+" · "+rows.Length+" 行";
                int index=0;
                foreach (var row in rows)
                {
                    if (row.TryGetProperty("body",out _) || row.TryGetProperty("text",out _) ||
                        !row.Flag("active",true) || row.Text("state") is not ("" or "在群" or "active") ||
                        row.Text("kind") is not ("" or "baseline"))
                        throw new ArgumentException("名册只接收在群成员资料，不能包含消息正文或进退事件。");
                    bool conflict=ambiguous.Contains(row.Text("identity",180)) || shared.Contains(Phone(row.Text("phone",48)));
                    Observe(group,row,source+"/"+(++index),stamp,true,total,conflict?Ambiguous:"",undated,extent);
                }
            }
            if (total.duplicates==0 || total.count>0) sql.Log(roster?"录入成员名册":"登记进退群",group.Name);
            return total;
        }

        const string Ambiguous="同批号码和成员标识存在冲突";
        const string UndatedRoster="名册未提供观察时间";
        const string RequireTime="已有退群记录，请提供新的在群观察时间";
        string KnownPhone(string identity)=>identity=="" ? "" : sql.Scalar(
            "SELECT phone FROM ws_group_identity WHERE generation=$p0 AND identity=$p1",generation,identity) as string ?? "";

        int Observe(Group group,JsonElement row,string key,string stamp,bool roster,Totals total,string hold="",bool undated=false,string extent="")
        {
            var identity=row.Text("identity",180);
            var phone=Phone(row.Text("phone",48));
            var name=row.Text("name",120);
            var kind=roster ? "baseline" : row.Text("kind");
            var role=row.Text("role",20);
            var evidence=row.Text("evidence",500);
            if (extent!="") evidence=evidence==""?extent:extent+" · "+evidence;
            // Keep the distinction between import and observation time when a missing identity is retried.
            if(undated) evidence=evidence==""?UndatedRoster:UndatedRoster+" · "+evidence;
            if (!roster && kind is not ("leave" or "join" or "remove")) throw new ArgumentException("请选择明确的进退群事件。");
            if (kind=="remove" && evidence=="") throw new ArgumentException("被移除必须填写明确依据。");
            if (role is not ("" or "member" or "admin" or "owner")) throw new ArgumentException("请检查成员角色。");
            if (phone=="" && identity=="" && name=="") throw new ArgumentException("请填写来源号码、成员标识或姓名。");
            var id = (int)sql.Id("""
                INSERT INTO ws_group_event(group_id,source,kind,stamp,identity,name,phone,role,evidence)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8)
                ON CONFLICT(group_id,source) DO NOTHING RETURNING id
                """,group.Id,key,kind,stamp,identity,name,phone,role,evidence);
            if (id==0)
            {
                if (sql.Id("""
                    SELECT 1 FROM ws_group_event WHERE group_id=$p0 AND source=$p1 AND phone=$p2 AND identity=$p3
                    AND (kind=$p4 OR ($p4='join' AND kind='rejoin'))
                    AND name=$p5 AND role=$p6 AND ($p7 OR evidence=$p8)
                    AND ($p9 OR stamp=$p10)
                    """,group.Id,key,phone,identity,kind,name,role,roster,evidence,
                    roster?undated:row.Text("stamp")=="",stamp)==0)
                    throw new ArgumentException("同一来源编号对应的成员或事件不一致，请核对原记录。");
                total.duplicates++;
                return 0;
            }
            Apply(group,new(id,kind,stamp,identity,name,phone,role,undated),total,hold:hold,photo:row.Text("photo",3*1024*1024));
            return id;
        }

        static string Digest(object value)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
        sealed record Target(int Id,string Name,string Channel,string Alias,bool Watched,bool Notify,int Version,string Observed);
        Target? Find(string key)=>sql.Rows("""
            SELECT id,name,channel,alias,watched,notify,version,observed FROM ws_group
            WHERE generation=$p0 AND account='' AND external_id=$p1
            """,r=>new Target(r.GetInt32(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetBoolean(4),
                r.GetBoolean(5),r.GetInt32(6),r.GetString(7)),generation,key).SingleOrDefault();

        // Both phases replay the same observations in one transaction. Preview is always rolled back.
        public object Import(JsonElement args,bool commit)
        {
            Maintenance.RequireReceiver(sql,"","monitor");
            var selected=args.Int("groupId")>0?Monitor(args):null;
            bool verify=args.Flag("verify");
            var stamp=Stamp(args);
            bool catalog=args.TryGetProperty("catalog",out _);
            var (rows,origin)=catalog?GroupsCatalog.Read(sql,args,generation):(Items(args,"rows").ToArray(),"");
            int bindId=catalog?args.Int("bindId"):0;
            var monitor=!catalog && rows.Any(GroupsCatalog.FromMonitor)?GroupsCatalog.RequireCurrent(sql,args,generation):null;
            var issues=rows.Select(r=>catalog || verify?r.Text("issue"):GroupsCatalog.SheetIssue(r,monitor)).ToArray();
            var eligible=rows.Where((_,i)=>issues[i]=="").ToArray();
            var results=new List<object>();
            var total=new Totals();
            Dictionary<string,Target> groups=[];
            HashSet<string> seen=[];
            int first=0,focus=0,changed=0,skipped=0;
            var (ambiguous,shared)=Conflicts(eligible.Where(r=>!r.Flag("directory")));
            var titles=(catalog?rows:eligible).Where(r=>r.Text("title")!="").GroupBy(r=>r.Text("group",180))
                .ToDictionary(g=>g.Key,g=>g.Select(r=>r.Text("title",120)).Distinct().ToArray());
            for(int i=0;i<rows.Length;i++)
            {
                var row=rows[i];
                string key=row.Text("group",180),title=row.Text("title",120),identity=row.Text("identity",180);
                string phone=Phone(row.Text("phone",48)),role=row.Text("role",20),name=row.Text("name",120);
                bool directory=row.Flag("directory");
                if(key=="" && !directory) key=selected?.Key??"";
                void Report(string status,string reason="",int owner=0,string customer="")
                {
                    results.Add(new {status,reason,owner,customer,key,title,phone,name});
                    if(status=="跳过") ++skipped;
                }
                if(issues[i]!=""){Report("跳过",issues[i]);continue;}
                if(key==""){Report("跳过","缺少稳定群标识，不能用群名匹配");continue;}
                if(selected!=null && directory){Report("跳过","群目录请从导入群表核对，录入名册不变更群组资料");continue;}
                if(selected!=null && selected.Key!=key){Report("跳过","与当前所选群标识不符");continue;}
                if(row.Text("group")=="" && title!="" && sql.Id("""
                    SELECT count(*) FROM ws_group WHERE generation=$p0 AND (name=$p1 OR alias=$p1)
                    """,generation,title)>1)
                {Report("跳过","存在同名群，请补充稳定群标识");continue;}
                if(titles.TryGetValue(key,out var names))
                {
                    if(names.Length>1){Report("跳过","同一群标识对应多个群名");continue;}
                    if(title=="") title=names[0];
                }
                if(!directory && !verify && name=="" && phone=="" && identity==""){Report("跳过","缺少成员信息");continue;}
                if(role is not ("" or "member" or "admin" or "owner")){Report("跳过","无法识别成员角色");continue;}
                if(bindId>0)
                {
                    // A confirmed directory match supplies a missing ID only. Keep the existing row and settings.
                    if(sql.Exec("""
                        UPDATE ws_group SET external_id=$p0,observed_name=$p1,observed=$p2,updated=max(updated,$p2),version=version+1
                        WHERE id=$p3 AND account='' AND generation=$p4 AND version=$p5 AND name=$p6
                          AND external_id='' AND observed<$p2
                        """,key,title,stamp,bindId,generation,args.Int("bindVersion"),args.Text("onlyTitle"))!=1)
                        throw new InvalidOperationException("原群或观察时间已变化，请重新打开群组核对。");
                    var bound=Find(key)!;
                    groups[key]=bound;
                    first=bound.Id;
                    ++changed;
                    Report("补全标识",bound.Watched?"保留本机设置":"保留暂停监测");
                    continue;
                }
                if(!groups.TryGetValue(key,out var target)) target=Find(key);
                if(target==null && title==""){Report("跳过","未登记此群，请同时提供群名");continue;}
                if(!directory && target?.Watched==false){Report("跳过","该群已暂停监测");continue;}
                if(!directory && target!=null && title!="" && title!=target.Name && title!=target.Alias)
                {Report("跳过","群名与登记信息不符，请先核对群目录");continue;}
                string action="";
                string basis=catalog && target!=null?(target.Name!=title?"原群名 · "+target.Name:"同一群编号")+(target.Watched?"":" · 保留暂停"):"";
                if(target==null || directory)
                {
                    string channel=row.Text("channel",120),alias=row.Text("alias",120);
                    if(title=="")title=target!.Name;
                    if(channel=="")channel=target?.Channel??"";
                    if(alias=="")alias=target?.Alias??"";
                    bool unchanged=target!=null && target.Name==title && target.Channel==channel && target.Alias==alias;
                    if(unchanged && (!catalog || target!.Observed==stamp))
                    {Report("跳过","群目录已有相同记录");continue;}
                    if(target!=null && string.CompareOrdinal(stamp,target.Observed)<=0)
                    {Report("跳过",target.Observed==stamp?"同一时刻目录存在冲突":"群目录已有更新的记录");continue;}
                    action=target==null?"新增群组":unchanged?"更新观察时间":"更新群组";
                    ReceiveDirectory(JsonSerializer.SerializeToElement(new {stamp,rows=new[]{new {group=key,title}}}));
                    sql.Exec("UPDATE ws_group SET alias=$p0,channel=$p1 WHERE generation=$p2 AND external_id=$p3",alias,channel,generation,key);
                    if(target!=null && target.Channel!=channel)SyncProfiles(target.Id,target.Channel);
                    target=Find(key)!;
                    ++changed;
                }
                groups[key]=target;
                if(first==0)first=target.Id;
                title=target.Name;
                if(directory){Report(action,catalog?basis:target.Channel);continue;}
                var group=new Group(target.Id,title,target.Channel,target.Notify,key);
                var before=total.created;
                int eventId;
                if(verify)
                {
                    if(selected==null || Registry.PhoneError(phone)!="" || !seen.Add(phone))
                        throw new ArgumentException("请输入每位成员单独核实的有效号码，不可重复。");
                    eventId=row.Int("eventId");
                    var ev=Pending(group.Id,eventId);
                    if(ev.Identity!=identity || ambiguous.Contains(identity))
                        throw new InvalidOperationException("成员标识冲突，请逐条核对。");
                    Apply(group,ev,total,phone);
                    name=ev.Name;
                }
                else
                {
                    var when=row.Text("stamp")!=""?Stamp(row):stamp;
                    var explicitTime=row.Text("stamp")!=""||args.Flag("dated");
                    var place=identity=="" && phone==""?row.Text("sheet",256)+"#"+row.Int("line"):"";
                    var source="名册/"+Digest(new {key,identity,name,phone,role,place,time=explicitTime?when:""});
                    if(row.Text("photo",3*1024*1024) is {Length:>0} photo)source+="/"+Digest(photo);
                    if(!seen.Add(source) || sql.Id("SELECT 1 FROM ws_group_event WHERE group_id=$p0 AND source=$p1",target.Id,source)>0)
                    {Report("跳过","重复的名册记录");continue;}
                    string hold=ambiguous.Contains(identity)||shared.Contains(phone)?Ambiguous:"";
                    if(!explicitTime && sql.Id("""
                        SELECT 1 FROM ws_member WHERE group_id=$p0 AND active=0
                        AND ((phone=$p1 AND phone<>'') OR (identity=$p2 AND identity<>''))
                        """,target.Id,phone==""?KnownPhone(identity):phone,identity)>0)
                    {Report("跳过",RequireTime);continue;}
                    eventId=Observe(group,row,source,when,true,total,hold,!explicitTime);
                }
                var state=sql.Rows("""
                    SELECT e.status,e.reason,coalesce(e.customer,0),coalesce(c.name,'')
                    FROM ws_group_event e LEFT JOIN ws_customer c ON c.id=e.customer WHERE e.id=$p0
                    """,r=>new {status=r.GetString(0),reason=r.GetString(1),owner=r.GetInt32(2),name=r.GetString(3)},eventId).Single();
                if(state.status=="pending" && focus==0) focus=target.Id;
                Report(state.status switch {"pending"=>"待核对","excluded"=>"已排除","stale"=>"保留历史",
                    _=>total.created>before?"新建客户":verify?"核实关联":"关联已有客户"},
                    string.Join(" · ",new[]{action,state.reason}.Where(v=>v!="")),state.owner,state.name);
            }
            var revision=Digest(new {generation,stamp,verify,rows,groups,results,origin,bindId,
                monitor=GroupsCatalog.Current(sql),onlyTitle=args.Text("onlyTitle"),onlyJid=args.Text("onlyJid")});
            if(commit && revision!=args.Text("revision")) throw new InvalidOperationException("群组或成员资料已变化，请重新预览。");
            if(commit && (catalog || monitor!=null) && !args.Flag("confirmed"))
                throw new InvalidOperationException("请确认原始资料来自当前专用监控号。");
            if(commit && skipped<rows.Length)sql.Log(catalog?"核验"+origin:verify?"批量核实群成员":"导入群目录与名册",$"群组变更 {changed}，处理 {rows.Length-skipped} 行");
            return new {revision,stamp,origin,confirmMonitor=catalog || monitor!=null,groupId=focus>0?focus:first,results,changed,skipped,total.created,total.count,total.pending,total.excluded,total.stale,total.duplicates};
        }

        Observation Pending(int group,int id)=>sql.Rows("""
            SELECT id,kind,stamp,identity,name,phone,role,evidence FROM ws_group_event WHERE group_id=$p0 AND id=$p1 AND status='pending'
            """,r=>new Observation(r.GetInt32(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),
                r.GetString(5),r.GetString(6),r.GetString(7).StartsWith(UndatedRoster,StringComparison.Ordinal)),
                group,id).SingleOrDefault()??throw new InvalidOperationException("事件状态已变化，请刷新后重试。");

        void Apply(Group group, Observation e, Totals total,string? verified=null,string hold="",string photo="")
        {
            void Hold(string reason,string status="pending")
            {
                sql.Exec("UPDATE ws_group_event SET status=$p0,reason=$p1 WHERE id=$p2",status,reason,e.Id);
                if (status=="excluded") total.excluded++;
                else if (status=="stale") total.stale++;
                else total.pending++;
            }
            string known=KnownPhone(e.Identity);
            string phone=verified ?? (e.Phone==""?known:e.Phone);
            if (Excluded(phone) || e.Phone!=phone && Excluded(e.Phone) ||
                known!=phone && known!=e.Phone && Excluded(known))
            { Hold("号码在排除范围内","excluded"); return; }
            if (hold!="") { Hold(hold); return; }
            if (phone=="" || Registry.PhoneError(phone)!="") { Hold("缺少可靠号码"); return; }
            if (verified==null && (known!="" && known!=phone || e.Identity!="" && known=="" &&
                sql.Id("SELECT 1 FROM ws_group_identity WHERE generation=$p0 AND phone=$p1",generation,phone)>0))
            { Hold("来源标识与已核对的号码冲突"); return; }

            bool active=e.Kind is "baseline" or "join";
            int customer=(int)sql.Id("SELECT id FROM ws_customer WHERE phone=$p0 AND phone<>'' AND archived=0",phone);
            if (verified!=null && known!="" && known!=phone && sql.Id("""
                SELECT 1 FROM ws_member m JOIN ws_group g ON g.id=m.group_id
                WHERE m.identity=$p0 AND m.identity<>'' AND m.active=1 AND m.phone<>$p1 AND g.generation=$p2
                """,e.Identity,phone,generation)>0)
                throw new InvalidOperationException("此标识仍有其他在群号码，请先核实原记录。");
            if (verified!=null && sql.Id("""
                SELECT 1 FROM ws_member WHERE group_id=$p0 AND active=1 AND phone=$p1 AND customer<>$p2
                """,group.Id,phone,customer)>0)
                throw new InvalidOperationException("该号码仍在本群的其他档案中，请先核对旧档案和在群关系。");
            if (verified==null && sql.Id("""
                SELECT 1 FROM ws_member m JOIN ws_group g ON g.id=m.group_id
                WHERE m.phone=$p0 AND g.generation=$p1 AND m.customer<>$p2
                """,phone,generation,customer)>0)
            { Hold("原成员档案号码已变更，请核对号码归属"); return; }
            bool create=customer==0;
            if(create)
            {
                if (!active) { Hold("未找到对应的成员档案"); return; }
                if (sql.Id("SELECT 1 FROM ws_customer WHERE phone=$p0 AND archived=1",phone)>0)
                { Hold("同号档案已归档，请先核查原档案"); return; }
                customer=(int)sql.Id("""
                    INSERT INTO ws_customer(name,phone,job,city,years,group_name,created_day)
                    VALUES($p0,$p1,'','','',$p2,date('now','localtime')) RETURNING id
                    """,WahaClient.GroupLabel(phone,e.Name) is {Length:>0} label?label:phone,phone,group.Name);
                sql.Exec("INSERT INTO crm_profile(customer,raw_phone,channel,group_code,avatar_data) VALUES($p0,$p1,$p2,$p3,$p4)",
                    customer,phone,group.Channel,group.Key,InlinePhoto(photo));
                Assistant.LinkPending(sql,phone);
                total.created++;
            }
            var previous=sql.Rows("""
                SELECT active,stamp,kind,phone,role,id FROM ws_member WHERE group_id=$p0 AND customer=$p1
                """,r=>new { active=r.GetBoolean(0),stamp=r.GetString(1),kind=r.GetString(2),phone=r.GetString(3),role=r.GetString(4),id=r.GetInt64(5) },
                group.Id,customer).SingleOrDefault();
            if (previous==null && !active && verified==null) { Hold("本群没有在群记录，请核对离群依据"); return; }
            if (previous!=null)
            {
                if (!previous.active && e.Kind=="baseline" && e.Undated) { Hold(RequireTime,"stale"); return; }
                if (previous.phone!=phone && verified==null) { Hold("原成员号码与客户档案不一致"); return; }
                int order=string.CompareOrdinal(e.Stamp,previous.stamp);
                // A roster may arrive in the same second as a join. Supplement the
                // existing identity without replacing the join or emitting a second alert.
                if(order==0 && e.Kind=="baseline" && previous.active && previous.phone==phone && (e.Name!="" || photo!=""))
                {
                    var filled=e.Name!="" && e.Name!=phone &&
                        sql.Exec("UPDATE ws_member SET name=$p1 WHERE id=$p0 AND name IN ('',phone)",previous.id,e.Name)>0;
                    if(SyncProfiles(group.Id,memberId:previous.id,photo:photo)>0 || filled)
                    {
                        sql.Exec("""
                            UPDATE ws_group_event SET member=$p0,customer=$p1,resolved=$p2,status='applied',
                                reason='同刻名册补充资料，保留原在群记录' WHERE id=$p3
                            """,previous.id,customer,phone,e.Id);
                        total.count++;
                        return;
                    }
                }
                if (order<0 || (order==0 && (e.Kind=="baseline" || previous.active==active)))
                { Hold("早于或重复现有成员记录","stale"); return; }
                if (order==0 && previous.kind!="baseline" && verified==null)
                { Hold("同一时间出现不同的进退群记录"); return; }
            }
            if (e.Identity!="")
                sql.Exec("""
                    INSERT INTO ws_group_identity VALUES($p0,$p1,$p2,$p3)
                    ON CONFLICT(generation,identity) DO UPDATE SET phone=excluded.phone,stamp=excluded.stamp
                    """,generation,e.Identity,phone,Now());
            string kind=e.Kind=="join" && previous?.active==false?"rejoin":e.Kind;
            bool changed=e.Kind!="baseline" && previous?.active!=active;
            long member=sql.Id("""
                INSERT INTO ws_member(group_id,identity,name,phone,role,customer,active,stamp,kind)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8)
                ON CONFLICT(group_id,customer) DO UPDATE SET active=excluded.active,
                identity=coalesce(nullif(excluded.identity,''),identity),name=coalesce(nullif(excluded.name,''),name),
                role=excluded.role,stamp=excluded.stamp,kind=excluded.kind,phone=excluded.phone RETURNING id
                """,group.Id,e.Identity,e.Name,phone,e.Role==""?previous?.role??"member":e.Role,customer,active,e.Stamp,kind);
            if(active && !create)SyncProfiles(group.Id,memberId:member,photo:photo);
            var other = changed && active ? sql.Scalar("""
                SELECT group_concat(coalesce(nullif(g.alias,''),g.name),'、') FROM ws_member m
                JOIN ws_group g ON g.id=m.group_id
                WHERE g.generation=$p0 AND g.id<>$p1 AND g.watched=1 AND m.customer=$p2
                  AND CASE WHEN m.stamp<=$p3 THEN m.active ELSE (
                    SELECT kind IN ('baseline','join','rejoin') FROM ws_group_event
                    WHERE group_id=g.id AND customer=m.customer AND stamp<=$p3 AND status='applied'
                    ORDER BY stamp DESC,id DESC LIMIT 1) END
                """,generation,group.Id,customer,e.Stamp) : null;
            sql.Exec("""
                UPDATE ws_group_event SET member=$p0,customer=$p1,resolved=$p2,kind=$p3,status=$p4,
                notice=$p5,cross_groups=$p6,reason=$p7 WHERE id=$p8
                """,member,customer,phone,kind,changed || e.Kind=="baseline"?"applied":"stale",changed && group.Notify,
                other ?? "",changed || e.Kind=="baseline"?"":"成员状态无变化",e.Id);
            if (changed || e.Kind=="baseline") total.count++; else total.stale++;
        }

        public object Handle(string action,JsonElement args)
        {
            var group=Monitor(args);
            var total=new Totals();
            var ids=action=="groups.resolve"?[args.Int("eventId")]:Items(args,"ids").Select(x=>x.GetInt32()).Distinct().ToArray();
            foreach (int id in ids)
            {
                if (action=="groups.ack")
                {
                    total.count+=sql.Exec("UPDATE ws_group_event SET notice=2 WHERE group_id=$p0 AND id=$p1 AND notice=1",group.Id,id);
                    continue;
                }
                if (action=="groups.ignore")
                {
                    total.count+=sql.Exec("UPDATE ws_group_event SET status='ignored' WHERE group_id=$p0 AND id=$p1 AND status='pending'",group.Id,id);
                    continue;
                }
                var e=Pending(group.Id,id);
                bool conflict=action=="groups.retry" && sql.Id("SELECT 1 FROM ws_group_event WHERE id=$p0 AND reason=$p1",id,Ambiguous)>0;
                string? verified = action=="groups.resolve" ? Phone(Required(args,"phone","已核实的号码",48)) : null;
                if (verified!=null && Registry.PhoneError(verified)!="") throw new ArgumentException("请核实号码和区号。");
                Apply(group,e,total,verified,conflict?Ambiguous:"");
            }
            sql.Log(action=="groups.ack"?"确认群提醒":"处理群成员事件",group.Name);
            return total;
        }

        public object Exclusions(string action,JsonElement args)
        {
            int count=0,duplicates=0,invalid=0;
            bool remove=action=="groups.restore";
            string note=args.Text("note");
            foreach (var item in Items(args,"phones"))
            {
                var phone=Phone(item.GetString()?.Trim()??"");
                if (Registry.PhoneError(phone)!="") { invalid++; continue; }
                int changed=remove
                    ? sql.Exec("DELETE FROM ws_group_exclusion WHERE generation=$p0 AND phone=$p1",generation,phone)
                    : sql.Exec("""
                        INSERT INTO ws_group_exclusion SELECT $p0,$p1,$p2,$p3
                        WHERE NOT EXISTS(SELECT 1 FROM ws_group_exclusion WHERE generation=$p0 AND phone IN ($p4,'+'||$p4))
                        """,generation,phone,Now(),note,phone.TrimStart('+'));
                if (changed==0) { duplicates++; continue; }
                sql.Exec("""
                    INSERT INTO ws_group_exclusion_log(generation,phone,stamp,action,note) VALUES($p0,$p1,$p2,$p3,$p4)
                    """,generation,phone,Now(),remove?"解除":"排除",note);
                count++;
            }
            if (count>0) sql.Log(remove?"解除群建档排除":"排除群建档号码",count+" 个号码");
            return new {count,duplicates,invalid};
        }

        // Targets are a snapshot. An absent receipt carries no evidence of an unread message.
        static readonly string Allowed = $"""
            c.archived=0 AND c.phone=m.phone AND NOT EXISTS(SELECT 1 FROM crm_excluded x WHERE x.phone IN {Maintenance.ExclusionKeys("c.phone")})
            AND NOT EXISTS(SELECT 1 FROM ws_group_exclusion x WHERE x.generation=g.generation AND x.phone IN {Maintenance.ExclusionKeys("c.phone")})
            """;

        // Keep the original recipient, even after a departure. Pending identity conflicts suspend attribution.
        static readonly string Readable = Allowed + """
             AND (g.id,m.phone) NOT IN (
                SELECT group_id,phone FROM ws_group_event WHERE status='pending' AND phone<>''
                UNION ALL
                SELECT e.group_id,i.phone FROM ws_group_event e JOIN ws_group d ON d.id=e.group_id
                JOIN ws_group_identity i ON i.generation=d.generation AND i.identity=e.identity
                WHERE e.status='pending' AND e.identity<>'')
            """;

        public object Reading(string action, JsonElement args)
        {
            var group=Monitor(args);
            string stamp=Stamp(args);
            int track=args.Int("trackId");
            if (action is "groups.track" or "groups.trackPreview")
            {
                if (!args.Flag("own")) throw new ArgumentException("仅能指定监控号本人发出的消息。");
                string message=Required(args,"message","来源消息编号",180);
                if (sql.Id("SELECT id FROM ws_group_track WHERE group_id=$p0 AND message=$p1",group.Id,message)>0)
                    throw new InvalidOperationException("已登记该消息，请查看原追踪记录。");
                var selected = args.TryGetProperty("targets",out _) ? Items(args,"targets").Select(id=>id.GetInt32()).Distinct().ToArray() : null;
                var recipients=sql.Rows($"""
                    SELECT m.customer,c.phone,c.name FROM ws_member m JOIN ws_group g ON g.id=m.group_id
                    JOIN ws_customer c ON c.id=m.customer WHERE g.id=$p0 AND m.active=1 AND {Readable}
                    AND ($p1 IS NULL OR m.customer IN (SELECT value FROM json_each($p1))) ORDER BY m.customer
                    """,r=>new {customer=r.GetInt32(0),phone=r.GetString(1),name=r.GetString(2)},group.Id,
                    selected==null?null:JsonSerializer.Serialize(selected));
                int count=recipients.Count;
                if (count==0 || selected!=null && selected.Length!=count)
                    throw new InvalidOperationException("请选择已核实、未排除且身份无冲突的在群成员。");
                var revision=Digest(new {generation,group.Id,message,stamp,recipients});
                if (action=="groups.trackPreview") return new {revision,stamp,count,sample=recipients.Take(5)};
                if (args.TryGetProperty("revision",out _) && args.Text("revision")!=revision)
                    throw new InvalidOperationException("目标或消息已变化，请重新预览。");
                track=(int)sql.Id("""
                    INSERT INTO ws_group_track(group_id,message,label,stamp,active) VALUES($p0,$p1,$p2,$p3,1) RETURNING id
                    """,group.Id,message,args.Text("label"),stamp);
                sql.Exec("""
                    INSERT INTO ws_group_receipt(track,customer,phone)
                    SELECT $p0,value->>'customer',value->>'phone' FROM json_each($p1)
                    """,track,JsonSerializer.Serialize(recipients));
                sql.Log("登记指定消息",group.Name);
                return new {trackId=track,count};
            }
            if (action=="groups.toggle")
            {
                int changed=sql.Exec("UPDATE ws_group_track SET active=$p0 WHERE id=$p1 AND group_id=$p2",args.Flag("active"),track,group.Id);
                if (changed!=1) throw new InvalidOperationException("未找到指定的消息。");
                return new {count=changed};
            }
            string state=args.Text("state");
            if (state is not ("read" or "delivered" or "unread")) throw new ArgumentException("请指定明确的阅读回执。");
            int customer=args.Int("customerId");
            var target=sql.Rows($"""
                SELECT t.stamp,m.state,m.read_at FROM ws_group_receipt m JOIN ws_group_track t ON t.id=m.track
                JOIN ws_group g ON g.id=t.group_id JOIN ws_customer c ON c.id=m.customer
                WHERE g.id=$p0 AND t.id=$p1 AND m.customer=$p2 AND t.active=1 AND {Readable}
                """,r=>new{ sent=r.GetString(0),state=r.GetString(1),time=r.GetString(2) },group.Id,track,customer).SingleOrDefault();
            if (target==null) throw new InvalidOperationException("请检查追踪状态、目标成员和号码排除范围。");
            if (string.CompareOrdinal(stamp,target.sent)<0) throw new ArgumentException("回执时间不能早于消息时间。");
            int order=string.CompareOrdinal(stamp,target.time);
            if (target.state=="read" ? state!="read" || order>=0 : order<0 || order==0 && target.state==state)
                return new {count=0};
            if (order==0 && state!="read")
                throw new ArgumentException("同一时刻的回执状态不一致，请核对原记录。");
            sql.Exec("UPDATE ws_group_receipt SET state=$p0,read_at=$p1 WHERE track=$p2 AND customer=$p3",state,stamp,track,customer);
            return new {count=1};
        }

        public object Speech(JsonElement args)
        {
            var group=Monitor(args);
            if (!args.Flag("authorized")) throw new ArgumentException("请先确认有权登记该条发言。");
            var id=args.Int("customerId");
            var source=Required(args,"source","来源消息编号",180);
            var body=Required(args,"body","发言内容",16000);
            var phone=sql.Scalar($"""
                SELECT c.phone FROM ws_member m JOIN ws_group g ON m.group_id=g.id JOIN ws_customer c ON m.customer=c.id
                WHERE g.id=$p0 AND m.active=1 AND c.id=$p1 AND {Allowed}
                AND NOT EXISTS(SELECT 1 FROM ws_group_event e WHERE e.group_id=g.id AND e.status='pending'
                       AND e.identity<>'' AND e.identity=m.identity)
                """,group.Id,id) as string;
            if (phone==null) throw new ArgumentException("仅可登记已核实且未排除的在群客户发言。");
            int count=sql.Exec("""
                INSERT INTO ws_group_speech(group_id,source,customer,phone,stamp,body) VALUES($p0,$p1,$p2,$p3,$p4,$p5)
                ON CONFLICT(group_id,source) DO NOTHING
                """,group.Id,source,id,phone,Stamp(args),body);
            return new {count};
        }

        static Dictionary<string,object?> Row(SqliteDataReader r)
        {
            var result = new Dictionary<string,object?>(r.FieldCount);
            for (int i=0;i<r.FieldCount;i++) result[r.GetName(i)] = r.IsDBNull(i)?null:r.GetValue(i);
            return result;
        }

        const string DatedRoster="kind='baseline' AND evidence NOT LIKE '"+UndatedRoster+"%'";

        // Local evidence only: roster rows are observations, not a denominator for platform coverage.
        public object Coverage()
        {
            var rows=sql.Rows($"""
                SELECT g.id,g.name,g.alias,g.external_id AS externalId,g.channel,g.watched,g.observed,
                    g.observed_name AS observedName,count(*) OVER(PARTITION BY g.name) AS sameName,
                    (SELECT count(*) FROM ws_member m WHERE m.group_id=g.id AND m.active=1) AS members,
                    (SELECT count(*) FROM ws_group_event e WHERE e.group_id=g.id AND e.status='pending') AS pending,
                    (SELECT count(*) FROM ws_group_event e WHERE e.group_id=g.id AND e.status='excluded') AS excluded,
                    d.stamp AS lastDated,
                    (SELECT count(*) FROM ws_member m WHERE m.group_id=g.id AND m.active=1 AND m.stamp<d.stamp) AS earlier,
                    (SELECT max(stamp) FROM ws_group_event e WHERE e.group_id=g.id AND kind<>'baseline'
                        AND status='applied') AS lastEvent,
                    b.stamp AS lastRoster,b.source AS rosterSource,b.evidence AS evidence
                FROM ws_group g LEFT JOIN ws_group_event b ON b.id=(
                    SELECT id FROM ws_group_event WHERE group_id=g.id AND kind='baseline' ORDER BY stamp DESC,id DESC LIMIT 1)
                LEFT JOIN ws_group_event d ON d.id=(
                    SELECT id FROM ws_group_event WHERE group_id=g.id AND {DatedRoster} ORDER BY stamp DESC,id DESC LIMIT 1)
                WHERE g.account='' AND g.generation=$p0 ORDER BY g.name,g.id
                """,Row,generation);
            return new {rows,generation};
        }

        public object Directory(JsonElement a)
        {
            const string fields = """
                g.id,g.name,g.external_id AS externalId,g.alias,g.channel,g.watched,g.notify,g.policy,g.updated,g.observed,g.version,
                (SELECT count(*) FROM ws_member m WHERE m.group_id=g.id AND m.active=1) AS members,
                (SELECT count(*) FROM ws_group_event e WHERE e.group_id=g.id AND e.status='pending') AS pending,
                (SELECT count(*) FROM ws_group_event e WHERE e.group_id=g.id AND e.notice=1) AS notices,
                coalesce((SELECT max(stamp) FROM ws_group_event e WHERE e.group_id=g.id),g.updated) AS recent,
                (SELECT count(*) FROM ws_member m JOIN crm_profile p ON m.customer=p.customer WHERE m.group_id=g.id AND m.active=1 AND p.hot=1) AS hot,
                (SELECT count(*) FROM ws_member m WHERE m.group_id=g.id AND m.active=1 AND EXISTS(
                    SELECT 1 FROM ws_entry b WHERE b.customer=m.customer AND b.kind='入金' AND b.status='已核实' AND b.removed=0)) AS converted
                """;
            const string scope = " FROM ws_group g WHERE g.account='' AND g.generation=$p0";
            var filter = scope + """
                 AND ($p1='' OR instr(lower(g.name||' '||g.alias||' '||g.external_id||' '||g.channel),lower($p1)))
                 AND ($p2=0 OR g.external_id='' OR EXISTS(
                    SELECT 1 FROM ws_group_event e WHERE e.group_id=g.id AND (e.notice=1 OR e.status='pending')))
                """;
            string order=a.Text("sort") switch
            {
                "name" => "g.name", "members" => "members DESC", "pending" => "(pending+notices) DESC", _ => "recent DESC"
            };
            string query=a.Text("query");
            bool pendingOnly=a.Flag("pendingOnly");
            int offset=Math.Max(0,a.Int("offset")),limit=Math.Clamp(a.Int("limit",50),1,500);
            long total=sql.Id("SELECT count(*)"+filter,generation,query,pendingOnly);
            var rows=sql.Rows($"SELECT {fields}{filter} ORDER BY {order},g.id DESC LIMIT $p3 OFFSET $p4",Row,
                generation,query,pendingOnly,limit,offset);
            var selected=a.Int("groupId")==0 ? rows.FirstOrDefault() :
                sql.Rows($"SELECT {fields}{scope} AND g.id=$p1",Row,generation,a.Int("groupId")).SingleOrDefault();
            if (selected!=null)
            {
                selected["history"]=sql.Rows("SELECT name,stamp FROM ws_group_name WHERE group_id=$p0 ORDER BY rowid DESC",
                    Row,selected["id"]);
                var totals=sql.Rows("""
                    SELECT count(*) FILTER(WHERE kind IN ('join','rejoin')) AS joined,
                           count(*) FILTER(WHERE kind IN ('leave','remove')) AS departed
                    FROM ws_group_event WHERE group_id=$p0 AND status='applied' AND stamp>=date('now','localtime')
                        AND stamp<date('now','localtime','+1 day')
                    """,Row,selected["id"]).Single();
                foreach (var field in totals) selected[field.Key]=field.Value;
            }
            var monitor=GroupsCatalog.Current(sql);
            long failed=sql.Id("SELECT count(*) FROM auto_batch WHERE account='' AND generation=$p0 AND state='失败'",generation);
            return new {rows,total,selected,generation,monitor,failed};
        }

        public object List(JsonElement a)
        {
            string tab=a.Text("tab",24,"members"),query=a.Text("query"),status=a.Text("status");
            int group=a.Int("groupId"),offset=Math.Max(0,a.Int("offset")),limit=Math.Clamp(a.Int("limit",50),1,500);
            int focusId=tab=="events"?a.Int("focusId"):0;
            if (focusId>0 && a.Flag("noticeOnly"))
                status=sql.Id("SELECT notice FROM ws_group_event WHERE group_id=$p0 AND id=$p1",group,focusId)==2?"ack":"notice";
            string columns,from,search,order="stamp DESC,id DESC",stamp="",compareAt="";
            var values = new List<object?> {generation};
            var filters = new List<string>();
            void Filter(string clause,object value)
            {
                filters.Add(clause.Replace("?", "$p"+values.Count));
                values.Add(value);
            }
            if (tab is not ("exclusions" or "log"))
            {
                filters.Add("g.generation=$p0 AND g.account=''");
                Filter("g.id=?",group);
            }
            switch(tab)
            {
                case "members":
                    columns=$"""
                        m.id AS id,m.customer,c.name,coalesce(nullif(m.name,''),c.name) AS observedName,
                        g.external_id AS groupKey,g.name AS title,m.phone,m.identity,m.active,m.role,m.kind,m.stamp AS stamp,
                        coalesce(p.vip,0) AS vip,coalesce(p.hot,0) AS hot,c.archived,c.version,c.avatar,
                        coalesce(p.channel,'') AS channel,
                        CASE WHEN p.avatar_data<>'' THEN ({PortraitAllowed}) ELSE 0 END AS hasAvatar
                        """;
                    from="""
                        ws_member m JOIN ws_group g ON g.id=m.group_id JOIN ws_customer c ON c.id=m.customer
                        LEFT JOIN crm_profile p ON p.customer=m.customer
                        """;
                    search="c.name||' '||m.name||' '||m.phone||' '||m.identity||' '||coalesce(p.channel,'')";
                    if (status=="active") filters.Add("m.active=1");
                    if (status=="left") filters.Add("m.active=0");
                    if (status=="earlier")
                    {
                        compareAt=sql.Scalar($"""
                            SELECT max(stamp) FROM ws_group_event WHERE group_id=(
                                SELECT id FROM ws_group WHERE id=$p0 AND account='' AND generation=$p1) AND {DatedRoster}
                            """,group,generation) as string ?? "";
                        Filter("m.active=1 AND m.stamp<?",compareAt);
                    }
                    if (a.Flag("vip")) filters.Add("p.vip=1");
                    else if (a.Flag("nonVip")) filters.Add("coalesce(p.vip,0)=0");
                    if (a.Text("role")!="") Filter("m.role=?",a.Text("role"));
                    if (a.Text("sort")=="name") order="c.name,m.id";
                    if (a.Int("customerId")>0) Filter("m.customer=?",a.Int("customerId"));
                    break;
                case "events": case "identity":
                    columns="""
                        e.id AS id,g.external_id AS groupKey,g.name AS title,e.customer,e.stamp AS stamp,e.source,e.name,
                        e.identity,e.phone,e.resolved,e.kind,e.status,e.reason,
                        e.notice,e.cross_groups AS other,e.evidence,coalesce(b.phone,'') AS known,coalesce(c.name,'') AS customerName
                        """;
                    from="""
                        ws_group_event e JOIN ws_group g ON g.id=e.group_id LEFT JOIN ws_customer c ON c.id=e.customer
                        LEFT JOIN ws_group_identity b ON b.generation=g.generation AND b.identity=e.identity
                        """;
                    search="e.name||' '||e.phone||' '||e.resolved||' '||e.identity||' '||e.source||' '||coalesce(c.name,'')";
                    stamp="e.stamp";
                    if (tab=="identity") filters.Add("e.status='pending'");
                    if (status=="notice") filters.Add("e.notice=1");
                    else if (status=="ack") filters.Add("e.notice=2");
                    else if (status!="") Filter("e.status=?",status);
                    if (a.Text("kind")!="") Filter("e.kind=?",a.Text("kind"));
                    if (a.Int("eventId")>0) Filter("e.id=?",a.Int("eventId"));
                    if (a.Int("customerId")>0) Filter("e.customer=?",a.Int("customerId"));
                    break;
                case "tracks":
                    columns=$"""
                        t.id AS id,g.external_id AS groupKey,g.name AS title,t.stamp AS stamp,t.label,t.message,t.active,
                        (SELECT count(*) FROM ws_group_receipt m JOIN ws_customer c ON m.customer=c.id
                         WHERE m.track=t.id AND {Readable}) AS targets,
                        (SELECT nullif(count(*),0) FROM ws_group_receipt m JOIN ws_customer c ON m.customer=c.id
                         WHERE m.track=t.id AND m.state='read' AND {Readable}) AS confirmed
                        """;
                    from="ws_group_track t JOIN ws_group g ON t.group_id=g.id";
                    search="t.label||' '||t.message"; stamp="t.stamp";
                    break;
                case "targets":
                    columns="""
                        m.customer AS id,m.customer,c.name,m.phone,m.state,m.read_at AS stamp,t.active,t.message,
                        t.label,t.stamp AS sent,g.name AS title,g.external_id AS groupKey
                        """;
                    from="""
                        ws_group_receipt m JOIN ws_group_track t ON m.track=t.id JOIN ws_group g ON t.group_id=g.id
                        JOIN ws_customer c ON c.id=m.customer
                        """;
                    filters.Add(Readable);
                    stamp="m.read_at";
                    if (a.Text("from")!="" || a.Text("to")!="") filters.Add("m.read_at<>''");
                    Filter("m.track=?",a.Int("trackId"));
                    if (status!="") Filter("m.state=?",status);
                    search="c.name||' '||m.phone";
                    break;
                case "speech":
                    columns="m.id AS id,m.customer,c.name,m.phone,m.body,m.stamp AS stamp,m.source";
                    from="ws_group_speech m JOIN ws_group g ON g.id=m.group_id JOIN ws_customer c ON c.id=m.customer";
                    filters.Add(Allowed);
                    filters.Add("g.watched=1");
                    search="c.name||' '||m.phone||' '||m.body||' '||m.source";
                    stamp="m.stamp";
                    break;
                case "exclusions": case "log":
                    columns=tab=="log"?"id,phone,note,stamp,action":"rowid AS id,phone,note,stamp";
                    from=tab=="log"?"ws_group_exclusion_log":"ws_group_exclusion";
                    filters.Add("generation=$p0");
                    search="phone||' '||note";
                    break;
                default: throw new ArgumentException("请指定群组列表。");
            }
            if (query!="") Filter("instr(lower("+search+"),lower(?))>0",query);
            if (stamp!="" && a.Text("from")!="") Filter(stamp+">=?",a.Text("from",10));
            if (stamp!="" && a.Text("to")!="") Filter(stamp+"<=?",a.Text("to",10)+" 23:59:59");
            var where=" FROM "+from+" WHERE "+string.Join(" AND ",filters);
            var total=sql.Id("SELECT count(*)"+where,values.ToArray());
            if (focusId>0)
            {
                long preceding=sql.Id($"SELECT count(*){where} AND (e.stamp,e.id)>(SELECT stamp,id FROM ws_group_event WHERE group_id=g.id AND id=$p{values.Count})",
                    [..values,focusId]);
                offset=(int)(preceding/limit*limit);
            }
            if (offset>=total) offset=0;
            var rows=sql.Rows($"SELECT {columns}{where} ORDER BY {order} LIMIT $p{values.Count} OFFSET $p{values.Count+1}",
                Row,[..values,limit,offset]);
            if(tab=="targets")
            {
                var receipt=sql.Rows($"""
                    WITH eligible AS (
                        SELECT m.track,m.customer,m.state FROM {from} WHERE m.track=$p2 AND {Readable}
                    )
                    SELECT t.message,t.label,t.stamp AS sent,t.active,count(m.customer) AS total,
                        count(*) FILTER(WHERE m.state='unknown') AS unknown,
                        nullif(count(*) FILTER(WHERE m.state='read'),0) AS confirmed,
                        nullif(count(*) FILTER(WHERE m.state='unread'),0) AS unread,
                        count(*) FILTER(WHERE m.state='delivered') AS delivered
                    FROM ws_group_track t JOIN ws_group g ON g.id=t.group_id
                    LEFT JOIN eligible m ON m.track=t.id
                    WHERE g.account='' AND g.generation=$p0 AND g.id=$p1 AND t.id=$p2
                    GROUP BY t.id
                    """,Row,generation,group,a.Int("trackId")).SingleOrDefault();
                return new {total,rows,offset,status,receipt};
            }
            return new {total,rows,offset,status,compareAt};
        }
    }
}
