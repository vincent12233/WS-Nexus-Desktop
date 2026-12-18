using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static partial class Automation
{
    const string CurrentBinding = "auto_batch.generation=coalesce((SELECT generation FROM maintenance_account WHERE code=auto_batch.account),0)";

    internal static long Failures(ModuleDb sql) =>
        sql.Id("SELECT count(*) FROM auto_batch WHERE state='失败' AND "+CurrentBinding);

    public const string UpgradeV4 = """
        CREATE TABLE IF NOT EXISTS auto_receipt(
            account TEXT NOT NULL, generation INTEGER NOT NULL, stream TEXT NOT NULL,
            first_seq INTEGER NOT NULL CHECK(first_seq>=1), last_seq INTEGER NOT NULL CHECK(last_seq>=first_seq),
            through_seq INTEGER NOT NULL CHECK(through_seq>=last_seq), fingerprint TEXT NOT NULL,
            batch INTEGER NOT NULL UNIQUE REFERENCES auto_batch(id),
            PRIMARY KEY(account,generation,stream,first_seq)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS auto_failed_packet(
            batch INTEGER PRIMARY KEY REFERENCES auto_batch(id), stream TEXT NOT NULL,
            first_seq INTEGER NOT NULL, last_seq INTEGER NOT NULL, through_seq INTEGER NOT NULL);
        """;
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS auto_config(id INTEGER PRIMARY KEY, background INTEGER NOT NULL,
            suggest INTEGER NOT NULL,quick INTEGER NOT NULL,stale INTEGER NOT NULL);
        INSERT OR IGNORE INTO auto_config VALUES(1,1,0,0,0);
        CREATE TABLE IF NOT EXISTS auto_rule(
            id INTEGER PRIMARY KEY, title TEXT NOT NULL, segment TEXT NOT NULL, days INTEGER NOT NULL,
            enabled INTEGER NOT NULL DEFAULT 0, UNIQUE(title,segment));
        INSERT OR IGNORE INTO auto_rule(id,title,segment,days) VALUES
            (1,'安排首次联系','首次跟进',1),(2,'热聊回访','热聊',0);
        CREATE TABLE IF NOT EXISTS auto_run(
            rule INTEGER NOT NULL REFERENCES auto_rule(id), origin TEXT NOT NULL, task INTEGER NOT NULL UNIQUE REFERENCES ws_task(id),
            source TEXT NOT NULL, stamp TEXT DEFAULT(datetime('now','localtime')), PRIMARY KEY(rule,origin));
        CREATE TABLE IF NOT EXISTS auto_template(id INTEGER PRIMARY KEY, title TEXT NOT NULL UNIQUE, body TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS auto_feed(
            account TEXT PRIMARY KEY REFERENCES ws_account(code), generation INTEGER NOT NULL, folder TEXT NOT NULL,
            paused INTEGER NOT NULL, version INTEGER NOT NULL DEFAULT 1);
        CREATE UNIQUE INDEX IF NOT EXISTS auto_folder ON auto_feed(folder COLLATE NOCASE) WHERE folder<>'';
        CREATE TABLE IF NOT EXISTS auto_batch(
            id INTEGER PRIMARY KEY, account TEXT NOT NULL, generation INTEGER NOT NULL, digest TEXT NOT NULL,
            file TEXT NOT NULL, folder TEXT NOT NULL, stamp TEXT NOT NULL, received INTEGER NOT NULL DEFAULT 0,
            applied INTEGER NOT NULL DEFAULT 0, pending INTEGER NOT NULL DEFAULT 0, skipped INTEGER NOT NULL DEFAULT 0,
            started TEXT NOT NULL DEFAULT '', ended TEXT NOT NULL DEFAULT '', reason TEXT NOT NULL DEFAULT '',
            state TEXT NOT NULL DEFAULT '已处理', attempts INTEGER NOT NULL DEFAULT 1,
            UNIQUE(account,generation,digest));
        CREATE INDEX IF NOT EXISTS auto_batches ON auto_batch(account,id);
        CREATE TABLE IF NOT EXISTS auto_file(
            account TEXT NOT NULL,generation INTEGER NOT NULL,path TEXT NOT NULL,modified INTEGER NOT NULL,
            size INTEGER NOT NULL,PRIMARY KEY(account,generation,path)) WITHOUT ROWID;
        """ + "\n" + UpgradeV4;

    static readonly string[] Segments = ["首次跟进","热聊","VIP","待补城市","进群","退群","确认阅读","高评级未跟进","已报名未跟进"];
    // Keep the verification cursor per open workspace. Idle checks must not change the database.
    static readonly ConditionalWeakTable<SqliteConnection,Dictionary<string,string>> Verified = new();
    static readonly ConditionalWeakTable<SqliteConnection,Dictionary<string,string>> Inspected = new();
    static string Required(JsonElement args, string key, string label, int max=120)
    {
        var value = args.Text(key,max);
        return value.Length > 0 ? value : throw new ArgumentException("请填写" + label);
    }
    static string Stamp => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);

    // A plan lives only for the open connection. Snapshot identifiers and permissions,
    // never file contents. The UI explicitly requests each next item after confirmation.
    sealed record Target(int id,string account,long generation,string file,string folder,string digest,int attempts,int version,long revision);
    sealed record Outcome(string status,string reason,long batchId=0,int applied=0,int pending=0,int skipped=0);
    sealed class RetryPlan
    {
        public readonly string Token=Guid.NewGuid().ToString("N");
        public readonly List<Target> Items=[];
        public readonly List<Outcome> Results=[];
        public int Manual,Blocked,Repeated;
        public object Page(int offset) => new {
            token=Token,total=Items.Count,manual=Manual,blocked=Blocked,repeated=Repeated,offset,
            rows=Items.Skip(offset).Take(50).Select((t,i)=>new {
                t.id,t.account,t.file,t.attempts,t.generation,t.folder,outcome=Results.ElementAtOrDefault(i+offset)
            }).ToArray()
        };
    }
    static readonly ConditionalWeakTable<SqliteConnection,RetryPlan> Plans=new();
    static RetryPlan CurrentPlan(SqliteConnection db,JsonElement args)
    {
        if(!Plans.TryGetValue(db,out var plan) || plan.Token!=args.Text("token"))
            throw new InvalidOperationException("重试清单已失效，请重新核对。");
        return plan;
    }
    static object RetryNext(SqliteConnection db,JsonElement args)
    {
        var plan=CurrentPlan(db,args);
        int index=args.Int("index",-1);
        if(index!=plan.Results.Count || index>=plan.Items.Count || !args.Flag("confirm"))
            throw new InvalidOperationException("请核对重试进度，不能重复提交。");
        Outcome result;
        try
        {
            // Limit each transaction to one independently recoverable file.
            using var tx=db.BeginTransaction();
            result=new Store(db,tx,new ModuleDb(db,tx)).Next(plan.Items[index]);
            tx.Commit();
        }
        catch(Exception ex) when(ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            result=new("已跳过",ex is InvalidOperationException or InvalidDataException
                ? ex.Message : "文件不可读，请检查本机目录与访问权限");
        }
        plan.Results.Add(result);
        return result;
    }

    public static object Run(SqliteConnection db, string action, JsonElement args)
    {
        if(action=="automation.retryNext") return RetryNext(db,args);
        if(action=="automation.retryPage") return CurrentPlan(db,args).Page(Math.Max(0,args.Int("offset")));
        using var tx = db.BeginTransaction(deferred: action is "automation.status" or "automation.history"
            or "automation.sync" or "automation.gaps" or "automation.filing"
            or "automation.reminders" or "automation.templates" or "automation.preview" or "automation.suggestions" or "automation.batches" or "automation.retryPlan");
        var sql = new ModuleDb(db,tx);
        var store = new Store(db,tx,sql);
        object result = action switch {
            "automation.status" => store.Status(),
            "automation.config" => store.Configure(args),
            "automation.rule" => store.Rule(args),
            "automation.enable" => store.Enable(args),
            "automation.preview" => store.Preview(args),
            "automation.execute" => new {created=store.Execute(args.Int("id"))},
            "automation.history" => store.History(args),
            "automation.link" => store.Link(args),
            "automation.entries" => store.Entries(args),
            "automation.suggestions" => store.Suggestions(args),
            "automation.reminders" => store.Reminders(args),
            "automation.assign" => store.Assign(args),
            "automation.templates" => store.Templates(),
            "automation.template" => store.Template(args),
            "automation.feed" => store.Feed(args),
            "automation.sync" => store.Sync(args),
            "automation.filing" => store.Filing(),
            "automation.gaps" => store.Gaps(args),
            "automation.capture" => store.Capture(args),
            "automation.receive" => store.Receive(args),
            "automation.batches" => store.Batches(args),
            "automation.retryPlan" => store.Plan(args),
            "automation.retry" => store.Retry(args),
            "automation.tick" => store.Tick(),
            _ => throw new ArgumentException("未知自动化操作")
        };
        tx.Commit();
        return result;
    }

    sealed partial class Store(SqliteConnection db, SqliteTransaction tx, ModuleDb sql)
    {
        bool Background => sql.Id("SELECT background FROM auto_config WHERE id=1")==1;
        bool Suggest => sql.Id("SELECT suggest FROM auto_config WHERE id=1")==1;
        bool Quick => sql.Id("SELECT quick FROM auto_config WHERE id=1")==1;
        bool Stale => sql.Id("SELECT stale FROM auto_config WHERE id=1")==1;
        const string Untouched=$"""
            FROM crm_profile p JOIN ws_customer c ON p.customer=c.id
            WHERE p.hot AND c.archived=0 AND NOT {Maintenance.ExcludedCustomer}
            AND coalesce((SELECT max(stamp) FROM ws_visit WHERE customer=c.id),c.created_day)<date('now','localtime','-3 days')
            """;
        public object Reminders(JsonElement a)
        {
            if(!Stale) throw new InvalidOperationException("请先启用热聊提醒");
            var rows=sql.Rows("""
                SELECT c.id,c.name,c.phone,coalesce((SELECT max(stamp) FROM ws_visit WHERE customer=c.id),c.created_day)
                """+" "+Untouched+" ORDER BY 4,1 LIMIT 50 OFFSET $p0",r=>new {
                    customerId=r.GetInt32(0),name=r.GetString(1),phone=r.GetString(2),day=r.GetString(3)},a.Int("offset"));
            return new {rows,total=sql.Id("SELECT count(*) "+Untouched)};
        }
        public object Status() => new {
            background=Background, suggest=Suggest, quick=Quick, stale=Stale, segments=Segments,
            backupMinutes=sql.Id("SELECT minutes FROM maintenance_state WHERE id=1"),
            overdue=sql.Id("SELECT count(*) FROM ws_task WHERE status='待跟进' AND due<>'' AND due<date('now','localtime')"),
            untouched=Stale?sql.Id("SELECT count(*) "+Untouched):0,
            rules=sql.Rows("""
                SELECT r.id,r.title,r.segment,r.days,r.enabled,(SELECT count(*) FROM auto_run WHERE rule=r.id)
                FROM auto_rule r ORDER BY r.id
                """,r=>new {id=r.GetInt32(0),title=r.GetString(1),segment=r.GetString(2),days=r.GetInt32(3),
                    enabled=r.GetBoolean(4),count=r.GetInt32(5)}),
            feeds=sql.Rows("""
                SELECT w.code,coalesce(a.generation,0),coalesce(f.folder,''),coalesce(f.paused,0),coalesce(f.version,0),
                    coalesce(f.generation,-1),a.code IS NULL OR (a.enabled AND a.scope='all' AND a.binding<>'')
                FROM ws_account w LEFT JOIN maintenance_account a ON w.code=a.code
                LEFT JOIN auto_feed f ON w.code=f.account
                WHERE a.code IS NULL OR a.role IN ('assistant','monitor') AND a.transport<>'deleted' ORDER BY w.code
                """,r=>new {account=r.GetString(0),generation=r.GetInt64(1),folder=r.GetString(2),paused=r.GetBoolean(3),
                    version=r.GetInt64(4),stale=r.GetInt64(5)>=0&&r.GetInt64(1)!=r.GetInt64(5),allowed=r.GetBoolean(6)}),
            seats=sql.Rows("""
                SELECT code,role FROM maintenance_account WHERE role IN ('vip','support') AND transport<>'deleted' ORDER BY role,code
                """,r=>new {account=r.GetString(0),role=r.GetString(1)}),
            failed=Automation.Failures(sql)
        };
        public object Configure(JsonElement a)
        {
            sql.Exec("UPDATE auto_config SET background=$p0,suggest=$p1,quick=$p2,stale=$p3 WHERE id=1",
                a.Flag("background",Background),a.Flag("suggest",Suggest),a.Flag("quick",Quick),a.Flag("stale",Stale));
            sql.Log("变更自动化设置",Background?"后台执行已启用":"后台执行已暂停");
            return Status();
        }

        public object Rule(JsonElement a)
        {
            var condition=Required(a,"segment","触发条件");
            var title=Required(a,"title","跟进事项");
            var days=a.Int("days");
            if (!Segments.Contains(condition)||days is <0 or >90) throw new ArgumentException("请检查触发条件和到期天数（0 至 90）");
            if(sql.Exec("INSERT OR IGNORE INTO auto_rule(title,segment,days) VALUES($p0,$p1,$p2)",title,condition,days)==0)
                throw new ArgumentException("此条件下已存在同名规则");
            return new {id=sql.Id("SELECT last_insert_rowid()")};
        }
        public object Enable(JsonElement a)
        {
            if (sql.Exec("UPDATE auto_rule SET enabled=$p1 WHERE id=$p0",a.Int("id"),a.Flag("enabled"))!=1)
                throw new ArgumentException("找不到该规则");
            sql.Log(a.Flag("enabled")?"启用自动化规则":"暂停自动化规则","#"+a.Int("id"));
            return Status();
        }

        sealed record Match(int customerId,string name,string phone,string owner,string origin,string source);
        List<Match> Matches(int id,int limit)
        {
            string condition = sql.Scalar("SELECT segment FROM auto_rule WHERE id=$p0",id) as string ??
                throw new ArgumentException("找不到该规则");
            var (join,where,origin,source)=condition switch {
                "进群" or "退群"=>("JOIN ws_group_event e ON e.customer=c.id JOIN ws_group g ON g.id=e.group_id",
                    "e.status='applied' AND e.resolved=c.phone AND e.kind IN "+(condition=="进群"?"('join','rejoin')":"('leave','remove')"),
                    "'event/'||e.id","g.name||' · '||e.source"),
                "确认阅读"=>("JOIN ws_group_receipt e ON e.customer=c.id JOIN ws_group_track t ON t.id=e.track JOIN ws_group g ON g.id=t.group_id",
                    "e.state='read' AND e.phone=c.phone AND t.active=1","'read/'||e.track||'/'||e.phone","g.name||' · '||t.message"),
                _=>("",condition switch {
                    "VIP"=>"p.vip=1","热聊"=>"p.hot=1","待补城市"=>"trim(c.city)=''",
                    "首次跟进"=>"NOT EXISTS(SELECT 1 FROM ws_task WHERE customer=c.id) AND NOT EXISTS(SELECT 1 FROM ws_visit WHERE customer=c.id)",
                    "高评级未跟进"=>"p.rating IN ('A','A+','S','高','五星','5') AND NOT EXISTS(SELECT 1 FROM ws_visit WHERE customer=c.id)",
                    "已报名未跟进"=>"EXISTS(SELECT 1 FROM ws_entry WHERE customer=c.id AND kind='报名' AND status='已确认' AND removed=0) AND NOT EXISTS(SELECT 1 FROM ws_visit WHERE customer=c.id)",
                    _=>throw new ArgumentException("未知规则条件")
                },"'person/'||c.id","'"+condition+"'")
            };
            if (join!="")
            {
                long generation=Maintenance.Generation(sql,"");
                where += $" AND g.watched=1 AND g.generation={generation} AND NOT EXISTS(SELECT 1 FROM ws_group_exclusion WHERE generation=g.generation AND phone IN {Maintenance.ExclusionKeys("c.phone")})";
            }
            else
            {
                // 客户合并会迁移旧任务的归属，仍按原规则查重。
                where += " AND c.id NOT IN (SELECT t.customer FROM auto_run x JOIN ws_task t ON t.id=x.task WHERE x.rule=$p0 AND t.customer IS NOT NULL)";
            }
            return sql.Rows($"""
                SELECT c.id,c.name,c.phone,coalesce(p.owner,''),{origin},{source}
                FROM ws_customer c LEFT JOIN crm_profile p ON p.customer=c.id {join}
                WHERE c.archived=0 AND {where}
                AND NOT {Maintenance.ExcludedCustomer}
                AND NOT EXISTS(SELECT 1 FROM auto_run WHERE rule=$p0 AND origin={origin})
                ORDER BY c.id LIMIT $p1
                """,r=>new Match(r.GetInt32(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5)),id,limit);
        }
        public object Preview(JsonElement a)
        {
            var matches=Matches(a.Int("id"),501);
            return new { rows=matches.Take(50), count=Math.Min(500,matches.Count), more=matches.Count>500 };
        }
        public int Execute(int id)
        {
            var rule=sql.Rows("SELECT title,days FROM auto_rule WHERE id=$p0 AND enabled=1",
                r=>new {title=r.GetString(0),days=r.GetInt32(1)},id).SingleOrDefault() ??
                throw new InvalidOperationException("请先启用这条规则");
            var due=DateTime.Today.AddDays(rule.days).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
            var matches=Matches(id,500);
            foreach(var m in matches)
            {
                var task=sql.Id("""
                    INSERT INTO ws_task(customer,title,due,owner,source) VALUES($p0,$p1,$p2,$p3,$p4) RETURNING id
                    """,m.customerId,rule.title,due,m.owner,"自动化 #"+id);
                sql.Exec("INSERT INTO auto_run(rule,origin,task,source) VALUES($p0,$p1,$p2,$p3)",id,m.origin,task,m.source);
            }
            if(matches.Count>0) sql.Log("自动创建跟进",rule.title+" · "+matches.Count+" 项");
            return matches.Count;
        }
        public object History(JsonElement a)
        {
            const string scope="""
                FROM auto_run x JOIN auto_rule r ON r.id=x.rule JOIN ws_task t ON t.id=x.task
                JOIN ws_customer c ON c.id=t.customer LEFT JOIN ws_entry e ON e.id=t.entry
                WHERE ($p0=0 OR r.id=$p0) AND ($p1='' OR r.segment=$p1) AND ($p2='' OR t.status=$p2)
                  AND ($p3='' OR instr(c.name||c.phone||x.source||r.title,$p3))
                """;
            object[] filter=[a.Int("rule"),a.Text("segment"),a.Text("status"),a.Text("search")];
            long total=sql.Id("SELECT count(*) "+scope,filter);
            var rows=sql.Rows("""
                SELECT r.id,r.title,r.segment,x.source,x.stamp,t.id,t.due,t.status,c.id,c.name,c.phone,
                coalesce(t.entry,0),coalesce(e.title,''),t.version
                """+" "+scope+" ORDER BY x.task DESC LIMIT 50 OFFSET $p4",
                r=>new {rule=r.GetInt32(0),title=r.GetString(1),segment=r.GetString(2),source=r.GetString(3),stamp=r.GetString(4),
                    taskId=r.GetInt32(5),due=r.GetString(6),status=r.GetString(7),customerId=r.GetInt32(8),name=r.GetString(9),
                    phone=r.GetString(10),entryId=r.GetInt32(11),entry=r.GetString(12),version=r.GetInt32(13)},
                [..filter,a.Int("offset")]);
            return new {rows,total};
        }
        public object Entries(JsonElement a) => new {
            rows=sql.Rows("""
                SELECT id,kind,title,day FROM ws_entry WHERE customer=$p0 AND removed=0 ORDER BY day DESC,id DESC
                """,r=>new {id=r.GetInt32(0),kind=r.GetString(1),title=r.GetString(2),day=r.GetString(3)},a.Int("customerId"))
        };
        public object Link(JsonElement a)
        {
            if(sql.Exec("""
                UPDATE ws_task SET entry=$p0,version=version+1
                WHERE id=$p1 AND version=$p2 AND status='待跟进' AND entry IS NULL
                AND EXISTS(SELECT 1 FROM auto_run WHERE task=ws_task.id)
                AND EXISTS(SELECT 1 FROM ws_entry e JOIN ws_customer c ON c.id=e.customer
                           WHERE e.id=$p0 AND e.customer=ws_task.customer AND e.removed=0 AND c.archived=0)
                """,a.Int("entryId"),a.Int("taskId"),a.Int("version"))!=1)
                throw new InvalidOperationException("任务或原单已变更，请核对客户和关联状态");
            return new {count=1};
        }
        const string Candidates = $"""
            WITH totals AS (
                SELECT p.channel,p.page,p.assistant,count(*) AS hits,
                    sum(count(*)) OVER (PARTITION BY p.channel,p.page) AS samples
                FROM crm_profile p JOIN ws_customer c ON c.id=p.customer
                WHERE c.archived=0 AND p.page<>'' AND p.assistant NOT IN ('','未分配')
                AND NOT {Maintenance.ExcludedCustomer}
                GROUP BY p.channel,p.page,p.assistant
            )
            SELECT c.id,c.name,p.page,h.assistant,h.hits,c.version,p.channel,h.samples
            FROM ws_customer c JOIN crm_profile p ON p.customer=c.id
            JOIN totals h ON h.channel=p.channel AND h.page=p.page AND h.samples>=5 AND h.hits*10>=h.samples*7
            WHERE c.archived=0 AND p.locked=0 AND p.assistant IN ('','未分配')
            AND NOT {Maintenance.ExcludedCustomer}
            """;
        public object Suggestions(JsonElement a)
        {
            if(!Suggest) throw new InvalidOperationException("请先启用助理分配建议");
            string scope=" AND ($p0='' OR instr(c.name||p.channel||p.page||h.assistant,$p0))";
            var search=a.Text("search");
            var rows=sql.Rows(Candidates+scope+" ORDER BY c.id LIMIT 50 OFFSET $p1",r=>new {
                customerId=r.GetInt32(0),name=r.GetString(1),page=r.GetString(2),assistant=r.GetString(3),
                hits=r.GetInt32(4),version=r.GetInt32(5),channel=r.GetString(6),samples=r.GetInt32(7)},search,a.Int("offset"));
            return new {rows,total=sql.Id($"SELECT count(*) FROM ({Candidates+scope})",search)};
        }
        public object Assign(JsonElement a)
        {
            if(!Suggest) throw new InvalidOperationException("助理分配建议已关闭");
            var id=a.Int("customerId");
            var assistant=Required(a,"assistant","助理");
            if(sql.Id(Candidates+" AND c.id=$p0 AND c.version=$p1 AND h.assistant=$p2 AND p.page=$p3 AND p.channel=$p4 AND h.hits=$p5 AND h.samples=$p6",
                id,a.Int("version"),assistant,a.Text("page"),a.Text("channel"),a.Int("hits"),a.Int("samples"))==0) throw new InvalidOperationException("归属建议或客户已变更，请刷新");
            sql.Exec("UPDATE crm_profile SET assistant=$p0 WHERE customer=$p1",assistant,id);
            sql.Exec("UPDATE ws_customer SET version=version+1 WHERE id=$p0",id);
            sql.Exec("INSERT INTO crm_history(customer,verb,detail) VALUES($p0,'确认助理建议',$p1)",id,assistant);
            return new {count=1};
        }
        public object Templates() => new {
            rows=sql.Rows("SELECT id,title,body FROM auto_template ORDER BY id DESC",r=>new {id=r.GetInt32(0),title=r.GetString(1),body=r.GetString(2)})
        };
        public object Template(JsonElement a)
        {
            int id=a.Int("id");
            if(a.Flag("remove"))
            {
                if(sql.Exec("DELETE FROM auto_template WHERE id=$p0",id)!=1) throw new InvalidOperationException("模板已变更");
            }
            else
            {
                var title=Required(a,"title","模板名称");
                var body=Required(a,"body","跟进结果",1000);
                if(sql.Id("SELECT 1 FROM auto_template WHERE title=$p0 AND id<>$p1",title,id)>0) throw new ArgumentException("模板名称已存在");
                if(id==0) sql.Exec("INSERT INTO auto_template(title,body) VALUES($p0,$p1)",title,body);
                else if(sql.Exec("UPDATE auto_template SET title=$p0,body=$p1 WHERE id=$p2",title,body,id)!=1)
                    throw new InvalidOperationException("模板已变更");
            }
            return Templates();
        }

        // A directory is trusted only for the account binding that explicitly selected it.
        sealed record Source(string Account,long Generation,string Folder,bool Paused,int Version);
        public sealed record Receipt(long batchId,int received=0,int applied=0,int pending=0,int skipped=0,
            string reason="",bool duplicate=false,object? coverage=null);
        Source SourceFor(JsonElement a)
        {
            var account=a.GetProperty("account").GetString() ?? throw new ArgumentException("请指定接收账号");
            var current=Maintenance.Generation(sql,account);
            if (current!=a.Int("generation",-1) || sql.Id("SELECT 1 FROM ws_account WHERE code=$p0",account)!=1 ||
                Maintenance.IsDeleted(sql,account))
                throw new InvalidOperationException("账号绑定已变化，请重新选择");
            var source=sql.Rows("""
                SELECT generation,folder,paused,version FROM auto_feed WHERE account=$p0
                """,r=>new Source(account,r.GetInt64(0),r.GetString(1),r.GetBoolean(2),r.GetInt32(3)),account).SingleOrDefault();
            return source??new(account,current,"",false,0);
        }
        void Authorized(Source source)
        {
            if(source.Paused) throw new InvalidOperationException("此账号已暂停接收");
            if(source.Generation!=Maintenance.Generation(sql,source.Account))
                throw new InvalidOperationException("账号已重新绑定，请先重新授权接收范围");
            Maintenance.RequireReceiver(sql,source.Account,source.Account==""?"monitor":"assistant");
        }

        static string DirectoryName(string folder)
        {
            if(!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\") || folder.StartsWith("//"))
                throw new InvalidDataException("请填写本机目录的完整路径");
            var info=new DirectoryInfo(folder);
            if (!info.Exists || info.Parent==null || (OperatingSystem.IsWindows() &&
                new DriveInfo(info.Root.FullName).DriveType is DriveType.Network or DriveType.Unknown))
                throw new InvalidDataException("请选择本机存在的独立目录，不能使用根目录或网络盘");
            for(var part=info;part!=null;part=part.Parent)
                if(part.Attributes.HasFlag(FileAttributes.ReparsePoint) || part.LinkTarget!=null)
                    throw new InvalidDataException("接收目录及上级目录不能使用链接。");
            return Path.TrimEndingDirectorySeparator(info.FullName);
        }
        public object Feed(JsonElement a)
        {
            var source=SourceFor(a);
            if(a.Int("version")!=source.Version) throw new InvalidOperationException("接收设置已变更，请刷新后重试");
            var folder=a.Text("folder",2000);
            bool paused=a.Flag("paused");
            var generation=Maintenance.Generation(sql,source.Account);
            if(!paused)
            {
                if((source.Generation!=generation || folder!=source.Folder) && !a.Flag("authorize"))
                    throw new ArgumentException("请确认此账号及本地目录的授权");
                Authorized(new(source.Account,generation,folder,false,source.Version));
                if(folder!="")
                {
                    folder=DirectoryName(folder);
                    if(sql.Id("SELECT 1 FROM auto_feed WHERE folder=$p0 COLLATE NOCASE AND account<>$p1",folder,source.Account)>0)
                        throw new ArgumentException("该目录已分配给另一个账号");
                }
            }
            else {folder=source.Folder;generation=source.Generation;}
            sql.Exec("""
                INSERT INTO auto_feed(account,generation,folder,paused) VALUES($p0,$p1,$p2,$p3)
                ON CONFLICT(account) DO UPDATE SET generation=$p1,folder=$p2,paused=$p3,version=version+1
                """,source.Account,generation,folder,paused);
            sql.Log(paused?"暂停文件接收":"更新本地接收范围",source.Account==""?"监控号":source.Account);
            return Status();
        }

        public object Receive(JsonElement a)
        {
            var source=SourceFor(a);
            Authorized(source);
            return Manual(source,a,packetOnly:a.Flag("packetOnly"));
        }

        Receipt Manual(Source source,JsonElement a,int retryId=0,bool packetOnly=false)
        {
            var file=Path.GetFileName(Required(a,"file","文件名",255));
            if(!file.EndsWith(".json",StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("只接收 JSON 文件");
            var text=a.GetProperty("content").GetString()??"";
            if(Encoding.UTF8.GetByteCount(text)>16*1024*1024) throw new ArgumentException("单个文件上限为 16 MB");
            if(packetOnly)
            {
                using var envelope=JsonDocument.Parse(text,new JsonDocumentOptions{AllowDuplicateProperties=false});
                if(envelope.RootElement.ValueKind!=JsonValueKind.Object)
                    throw new InvalidDataException("此处只接收带序号的事件包。普通 JSON 数组请在「本地接收」中核对账号后导入。");
                CheckGrant(source,envelope.RootElement);
            }
            return Process(source with {Folder=""},file,Encoding.UTF8.GetBytes(text),retryId:retryId);
        }

        Receipt Process(Source source,string file,byte[] content,bool retry=true,int retryId=0)
        {
            var digest=Convert.ToHexString(SHA256.HashData(content));
            var bytes=content.AsMemory(content.AsSpan().StartsWith(Encoding.UTF8.Preamble)?3:0);
            var existing=sql.Rows("""
                SELECT id,state,reason FROM auto_batch WHERE account=$p0 AND generation=$p1 AND digest=$p2
                """,r=>new {id=r.GetInt32(0),state=r.GetString(1),reason=r.GetString(2)},
                source.Account,source.Generation,digest).SingleOrDefault();
            if(existing?.state=="已处理")
            {
                var original=sql.Rows("""
                    SELECT stream,first_seq,last_seq,through_seq FROM auto_receipt WHERE batch=$p0
                    """,r=>new PacketRange(r.GetString(0),r.GetInt32(1),r.GetInt32(2),r.GetInt32(3)),existing.id).SingleOrDefault();
                RequireReplacement(retryId,original);
                if(original!=null)
                {
                    using var replay=JsonDocument.Parse(bytes);
                    CheckGrant(source,replay.RootElement);
                }
                if(source.Folder!="") Recovered(source,file,existing.id);
                else if(original!=null) return Acknowledged(source,existing.id);
                return new(existing.id,duplicate:true);
            }
            if(existing?.state=="失败" && !retry) return new(existing.id,reason:existing.reason,duplicate:true);
            int received=0,applied=0,pending=0,skipped=0;
            string reason="",first="",last="";
            Packet? packet=null;
            PacketRange? range=null;
            tx.Save("receive");
            try
            {
                using var json=JsonDocument.Parse(bytes,new JsonDocumentOptions{AllowDuplicateProperties=false});
                var events=json.RootElement;
                if(events.ValueKind==JsonValueKind.Object)
                {
                    packet=ReadPacket(source,events,ref range);
                    events=packet.Events;
                }
                RequireReplacement(retryId,range);
                if(events.ValueKind!=JsonValueKind.Array || events.GetArrayLength() is <1 or >10000)
                    throw new InvalidDataException("每批需含 1 至 10000 条 JSON 数组记录");
                foreach(var row in events.EnumerateArray())
                {
                    if(packet is {Replay: >0}) break;
                    received++;
                    var account=source.Account;
                    if(row.ValueKind!=JsonValueKind.Object) throw new InvalidDataException("每条记录都应为 JSON 对象");
                    if(row.TryGetProperty("account",out var declared) &&
                        (declared.ValueKind!=JsonValueKind.String || declared.GetString()!=account))
                        throw new InvalidDataException("记录与接收账号不匹配");
                    var time=row.Text("at",80);
                    DateTimeOffset at;
                    if(packet!=null) at=row.GetProperty("at").GetDateTimeOffset();
                    else if(!DateTimeOffset.TryParse(time,CultureInfo.InvariantCulture,DateTimeStyles.AssumeLocal,out at))
                        throw new InvalidDataException("请检查 at 时间字段");
                    var stamp=at.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
                    if(first=="" || string.CompareOrdinal(stamp,first)<0) first=stamp;
                    if(string.CompareOrdinal(stamp,last)>0) last=stamp;
                    if(account=="")
                    {
                        var result=Group(row,source.Generation,stamp);
                        if(result.Int("pending")>0) pending++;
                        else if(result.Int("count")>0) applied++;
                        else skipped++;
                        continue;
                    }
                    var phone=Registry.PhoneKey(Required(row,"phone","手机号",64));
                    if(Maintenance.IsExcluded(sql,phone)){skipped++;continue;}
                    if(row.Flag("edit")) throw new InvalidDataException("不能通过文件覆盖已保存的私聊原文");
                    var outgoing=row.Text("direction") switch {
                        "in" or "incoming" or "收件" or "来信"=>false,
                        "out" or "outgoing" or "发件" or "回复"=>true,
                        _=>throw new InvalidDataException("私聊方向须为收件或发件")
                    };
                    var body=row.GetProperty("body").GetString()??"";
                    var archived=row.Flag("archived");
                    if (archived && sql.Id("SELECT archive FROM as_auth WHERE account=$p0",account)!=1)
                        throw new InvalidOperationException("请先在助理授权中开启此账号的私聊归档");
                    var privateStamp=packet==null && at.Second==0 &&
                        !System.Text.RegularExpressions.Regex.IsMatch(time,@"[0-9]:[0-9]{2}:[0-9]{2}")
                        ? at.LocalDateTime.ToString("yyyy-MM-dd HH:mm",CultureInfo.InvariantCulture) : stamp;
                    var status=Assistant.Receive(sql,account,phone,Required(row,"id","来源编号",200),privateStamp,outgoing,body,archived);
                    if(status==0) skipped++;
                    else if(status==1) pending++;
                    else applied++;
                }
            }
            catch(Exception ex) when(ex is JsonException or ArgumentException or InvalidOperationException or InvalidDataException or KeyNotFoundException or FormatException)
            {
                tx.Rollback("receive");
                reason=ex switch {
                    JsonException=>"JSON 格式错误，请检查文件内容",
                    KeyNotFoundException or FormatException=>"记录字段缺失或格式有误",
                    _=>ex.Message
                };
                if(received>0) reason=$"第 {received} 行 · {reason}";
                applied=pending=skipped=0;
                first=last="";
            }
            tx.Release("receive");
            if(reason!="" && retryId>0)
            {
                sql.Exec("UPDATE auto_batch SET attempts=attempts+1,reason=$p1,stamp=$p2 WHERE id=$p0",retryId,reason,Stamp);
                sql.Log(source.Folder==""?"手动重试失败":"目录重试失败",$"批次 #{retryId} · {file} · {reason}");
                return new(retryId,received,reason:reason);
            }
            if(reason=="" && packet is { Replay: >0 })
            {
                if(source.Folder=="") return Acknowledged(source,packet.Replay);
                Recovered(source,file,packet.Replay);
                return new(packet.Replay,duplicate:true);
            }
            var state=reason==""?"已处理":"失败";
            var id=sql.Id("""
                INSERT INTO auto_batch(account,generation,digest,file,folder,stamp,received,applied,pending,skipped,started,ended,reason,state)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11,$p12,$p13)
                ON CONFLICT(account,generation,digest) DO UPDATE SET attempts=attempts+1,file=$p3,folder=$p4,stamp=$p5,
                    received=$p6,applied=$p7,pending=$p8,skipped=$p9,started=$p10,ended=$p11,reason=$p12,state=$p13 RETURNING id
                """,source.Account,source.Generation,digest,file,source.Folder,Stamp,received,applied,pending,skipped,first,last,reason,state);
            if(reason!="" && range!=null) RecordFailure(id,range);
            if(reason=="" && packet!=null) CommitReceipt(source,packet,id);
            if(reason=="" && source.Folder!="") Recovered(source,file,id);
            sql.Log("本地接收"+state,"批次 #"+id+" · "+file);
            return new(id,received,applied,pending,skipped,reason,coverage:
                reason=="" && packet!=null && source.Folder==""?Acknowledged(source,id).coverage:null);
        }

        JsonElement Group(JsonElement row,long generation,string stamp)
        {
            JsonElement Deliver(string action,object data) =>
                JsonSerializer.SerializeToElement(Groups.InTransaction(db,tx,"groups."+action,JsonSerializer.SerializeToElement(data)));
            if (row.TryGetProperty("body",out _)||row.TryGetProperty("text",out _))
                throw new InvalidDataException("监控号只接收群目录、成员和回执元数据");
            var type=row.Text("type");
            if (type=="群组事件") type=Required(row,"event","事件类型");
            if (type=="群目录页") return Deliver("receiveDirectory",new {stamp,rows=row.GetProperty("groups")});
            var group=Required(row,"group","群标识",180);
            if (type is "群目录" or "群组登记")
            {
                var title=Required(row,type=="群目录"?"title":"value","群名称");
                return Deliver("receiveDirectory",new {stamp,rows=new[]{new {group,title}}});
            }
            var groupId=sql.Id("SELECT id FROM ws_group WHERE account='' AND generation=$p0 AND external_id=$p1",generation,group);
            if(groupId==0) throw new InvalidDataException("请先登记对应稳定群标识，或在文件开头提供群目录");
            var source=Required(row,"id","来源编号");
            switch(type)
            {
                case "成员快照":
                    var rows=row.TryGetProperty("phones",out var phones)
                        ? JsonSerializer.SerializeToElement(phones.EnumerateArray().Select(p=>new {phone=p.GetString()}))
                        : row.GetProperty("members");
                    if (row.Flag("complete") && row.Int("count",-1)!=rows.GetArrayLength())
                        throw new InvalidDataException("完整名单与来源人数不符");
                    return Deliver("roster",new {groupId,batch=source,stamp,rows,
                        complete=row.Flag("complete"),expected=row.Int("count",-1)});
                case "回执" or "阅读回执":
                    var phone=Registry.PhoneKey(Required(row,"phone","回执号码",64));
                    var message=type=="回执"?source:Required(row,"message","消息编号",180);
                    var trackId=sql.Id("SELECT id FROM ws_group_track WHERE message=$p0 AND group_id=$p1",message,groupId);
                    var customerId=sql.Id("SELECT customer FROM ws_group_receipt WHERE track=$p0 AND phone=$p1",trackId,phone);
                    var state=Required(row,type=="回执"?"status":"value","回执状态") switch {
                        "已读"=>"read","已送达"=>"delivered","明确未读"=>"unread",var text=>text
                    };
                    return Deliver("receipt",new {groupId,trackId,customerId,stamp,state});
                default:
                    var kind=type switch {
                        "进群" or "join"=>"join","退群" or "leave"=>"leave","移除" or "remove"=>"remove",
                        _=>throw new InvalidDataException("仅支持群目录、进群、退群、移除、成员快照及回执")
                    };
                    return Deliver("event",new {groupId,source,stamp,kind,phone=row.Text("phone"),identity=row.Text("member"),
                        name=row.Text("name"),role=row.Text("role",20),evidence=row.Text("evidence")});
            }
        }

        void Recovered(Source source,string file,long replacement=0) => sql.Exec("""
            UPDATE auto_batch SET state='已恢复' WHERE account=$p0 AND generation=$p1 AND folder=$p2 AND file=$p3 AND state='失败'
              AND (
                (NOT EXISTS(SELECT 1 FROM auto_failed_packet WHERE batch=auto_batch.id)
                  AND (digest LIKE 'local/%' OR NOT EXISTS(SELECT 1 FROM auto_receipt WHERE batch=$p4)))
                OR EXISTS(SELECT 1 FROM auto_failed_packet f JOIN auto_receipt r ON r.batch=$p4
                    WHERE f.batch=auto_batch.id AND f.stream=r.stream AND f.first_seq=r.first_seq
                      AND f.last_seq=r.last_seq AND f.through_seq=r.through_seq))
            """,source.Account,source.Generation,source.Folder,file,replacement);

        Receipt ReadFile(Source source, FileInfo file,int retryId=0)
        {
            if(DirectoryName(source.Folder)!=source.Folder || !file.Exists ||
                !file.Extension.Equals(".json",StringComparison.OrdinalIgnoreCase) || file.LinkTarget!=null ||
                file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.DirectoryName!=source.Folder)
                throw new InvalidDataException("找不到原目录内的本地 JSON 文件，或文件为链接");
            if(file.Length>16*1024*1024) throw new InvalidDataException("文件超过 16 MB");
            var stamp=file.LastWriteTimeUtc;
            if(file.Length==0) throw new InvalidDataException("文件为空，请补全后再试");
            var bytes=new byte[(int)file.Length];
            using(var stream=File.Open(file.FullName,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                if(stream.Length!=bytes.Length) throw new InvalidDataException("文件长度已变化，请待写入结束后重试");
                stream.ReadExactly(bytes);
                file.Refresh();
                if(!file.Exists || file.LinkTarget!=null || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    file.LastWriteTimeUtc!=stamp || file.Length!=bytes.Length || stream.Length!=bytes.Length ||
                    DirectoryName(source.Folder)!=source.Folder)
                    throw new InvalidDataException("文件或目录在读取期间已变化，请重新检查");
            }
            var result=Process(source,file.Name,bytes,retryId>0,retryId);
            if(retryId>0 && result.reason=="" && result.batchId!=retryId)
            {
                sql.Exec("UPDATE auto_batch SET attempts=attempts+1 WHERE id=$p0",retryId);
                sql.Log("目录重试成功",$"批次 #{retryId} → #{result.batchId}");
            }
            if(result.reason=="")
                sql.Exec("""
                    INSERT INTO auto_file VALUES($p0,$p1,$p2,$p3,$p4)
                    ON CONFLICT(account,generation,path) DO UPDATE SET modified=$p3,size=$p4
                    WHERE modified<>$p3 OR size<>$p4
                    """,
                    source.Account,source.Generation,file.FullName,file.LastWriteTimeUtc.Ticks,file.Length);
            return result;
        }
        public Receipt Retry(JsonElement a)
        {
            var source=SourceFor(a);
            Authorized(source);
            if(a.TryGetProperty("revision",out _) &&
                (a.Int("revision")!=sql.Id("SELECT revision FROM maintenance_account WHERE code=$p0",source.Account)
                || a.Int("version",-1)!=source.Version))
                throw new InvalidOperationException("接收授权已变化，请重新核对批次。");
            var row=sql.Rows("""
                SELECT file,folder,digest,attempts FROM auto_batch WHERE account=$p0 AND generation=$p1 AND id=$p2 AND state='失败'
                """,r=>new {file=r.GetString(0),folder=r.GetString(1),digest=r.GetString(2),attempts=r.GetInt32(3)},source.Account,source.Generation,a.Int("id")).SingleOrDefault();
            if(row==null || row.digest!=a.Text("digest",2400) || row.attempts!=a.Int("attempts") ||
                a.TryGetProperty("folder",out var original) && original.GetString()!=row.folder)
                throw new InvalidOperationException("原批次已变化，请刷新后重试");
            if(FailureRange(a.Int("id"))==Unidentified)
                throw new InvalidOperationException("原事件包来源无法核实，请按正确的工作区和账号重新接收。");
            if(row.folder=="")
            {
                // Hand-picked files do not have a persistent path. Equal basenames do not identify a batch.
                var result=Manual(source,a,a.Int("id"));
                if(result.reason=="" && result.batchId!=a.Int("id"))
                {
                    sql.Exec("UPDATE auto_batch SET state='已恢复',attempts=attempts+1 WHERE id=$p0",a.Int("id"));
                    sql.Log("手动重试成功",$"批次 #{a.Int("id")} → #{result.batchId}");
                }
                return result;
            }
            if(row.folder!=source.Folder || source.Version!=a.Int("version",-1) ||
                row.file!=a.GetProperty("file").GetString() || original.ValueKind!=JsonValueKind.String)
                throw new InvalidOperationException("接收范围已变更，请重新核对目录");
            DirectoryName(source.Folder);
            if(row.file=="")
            {
                Recovered(source,"");
                sql.Exec("UPDATE auto_batch SET attempts=attempts+1 WHERE id=$p0",a.Int("id"));
                return new Receipt(a.Int("id"));
            }
            if(row.file!=Path.GetFileName(row.file) || row.file.Contains('\\') || row.file.Contains(':'))
                throw new InvalidDataException("原批次的文件名不安全，请重新选择");
            return ReadFile(source,new FileInfo(Path.Combine(source.Folder,row.file)),a.Int("id"));
        }
        // Preserve the channel recorded at intake even if the account changes role later.
        const string BatchChannel="""
            CASE WHEN digest GLOB 'seat:vip:*' THEN 'vip'
                 WHEN digest GLOB 'seat:support:*' THEN 'support'
                 WHEN digest GLOB 'wa:*' THEN 'waha'
                 WHEN folder<>'' THEN 'directory'
                 WHEN EXISTS(SELECT 1 FROM auto_receipt WHERE batch=auto_batch.id)
                   OR EXISTS(SELECT 1 FROM auto_failed_packet WHERE batch=auto_batch.id) THEN 'packet'
                 ELSE 'file' END
            """;
        const string BatchFilter="""
            FROM auto_batch WHERE ($p0='*' OR account=$p0) AND ($p1='' OR state=$p1)
                AND ($p2='' OR instr(file||reason||digest||stamp,$p2)
                    OR EXISTS (SELECT 1 FROM auto_receipt WHERE batch=auto_batch.id AND instr(stream,$p2))
                    OR EXISTS (SELECT 1 FROM auto_failed_packet WHERE batch=auto_batch.id AND instr(stream,$p2)))
                AND ($p3<0 OR generation=$p3)
                AND ($p5='' OR EXISTS(SELECT 1 FROM auto_failed_packet WHERE batch=auto_batch.id AND stream=$p5
                    AND first_seq<=$p7 AND last_seq>=$p6))
                AND ($p4='' OR $p4=
            """+BatchChannel+")";
        static string Where(JsonElement a)=>BatchFilter+(a.Flag("current")?" AND "+CurrentBinding:"");
        static object[] Filters(JsonElement a)=>[a.Text("account",120,"*"),a.Text("state"),a.Text("search",2000),
            a.Int("generation",-1),a.Text("channel"),a.Text("gapStream",80),a.Int("gapFirst"),a.Int("gapLast")];
        // Classify from the live account and its feed. An empty folder identifies a
        // hand-picked batch; it never inherits a directory from another upload.
        const string Permission="""
            ,coalesce((SELECT f.version FROM auto_feed f WHERE f.account=b.account),0),
             CASE WHEN EXISTS(SELECT 1 FROM auto_failed_packet x WHERE x.batch=b.id AND x.stream='') THEN '原事件包来源无法核实，请按正确的工作区和账号重新接收'
             WHEN NOT EXISTS(SELECT 1 FROM ws_account w WHERE w.code=b.account) THEN '账号不存在'
             WHEN b.generation<>coalesce((SELECT generation FROM maintenance_account WHERE code=b.account),0) THEN '历史绑定，只读'
             WHEN EXISTS(SELECT 1 FROM maintenance_account m WHERE m.code=b.account AND
                 (m.enabled=0 OR m.scope<>'all' OR m.binding='' OR m.role<>iif(b.account='','monitor','assistant')))
                 THEN '账号未授权接收'
             WHEN EXISTS(SELECT 1 FROM auto_feed f WHERE f.account=b.account AND
                 (f.paused<>0 OR f.generation<>b.generation)) THEN '接收已暂停或授权已变化'
             WHEN b.folder<>'' AND NOT EXISTS(SELECT 1 FROM auto_feed f WHERE f.account=b.account AND f.folder=b.folder)
                 THEN '原目录已更换'
             ELSE '' END,coalesce((SELECT revision FROM maintenance_account WHERE code=b.account),0)
            """;
        public object Batches(JsonElement a)
        {
            var filter=Filters(a);
            var where=Where(a);
            var rows=sql.Rows("""
                SELECT id,b.account,b.generation,file,folder,stamp,received,applied,pending,skipped,started,ended,reason,state,attempts,digest
                """+Permission+",r.stream,r.first_seq,r.last_seq,r.through_seq,b.channel,f.stream,f.first_seq,f.last_seq,f.through_seq "+
                    "FROM (SELECT *, "+BatchChannel+" AS channel "+where+
                    " ORDER BY id DESC LIMIT 50 OFFSET $p8) b LEFT JOIN auto_receipt r ON r.batch=b.id "+
                    "LEFT JOIN auto_failed_packet f ON f.batch=b.id AND f.stream<>'' ORDER BY id DESC",
                r=>new {id=r.GetInt32(0),account=r.GetString(1),generation=r.GetInt32(2),file=r.GetString(3),folder=r.GetString(4),
                    stamp=r.GetString(5),received=r.GetInt32(6),applied=r.GetInt32(7),pending=r.GetInt32(8),skipped=r.GetInt32(9),
                    started=r.GetString(10),ended=r.GetString(11),reason=r.GetString(12),state=r.GetString(13),attempts=r.GetInt32(14),
                    digest=r.GetString(15),version=r.GetInt32(16),blocked=r.GetString(17),
                    revision=r.GetInt64(18),receipt=r.IsDBNull(19)?null:new {stream=r.GetString(19),first=r.GetInt32(20),
                        last=r.GetInt32(21),through=r.GetInt32(22)},channel=r.GetString(23),
                    failedPacket=r.IsDBNull(24)||!r.IsDBNull(19)?null:new {stream=r.GetString(24),first=r.GetInt32(25),
                        last=r.GetInt32(26),through=r.GetInt32(27)}},[..filter,a.Int("offset")]);
            var totals=sql.Rows("""
                SELECT count(*),coalesce(sum(state='失败'),0),coalesce(sum(applied),0),coalesce(sum(pending),0),
                       coalesce(sum(skipped),0),coalesce(max(CASE WHEN state='已处理' THEN stamp END),'')
                """+" "+where,r=>new {total=r.GetInt64(0),failures=r.GetInt64(1),applied=r.GetInt64(2),
                    pending=r.GetInt64(3),skipped=r.GetInt64(4),latest=r.GetString(5)},filter).Single();
            return new {rows,totals.total,totals.failures,totals};
        }
        public object Plan(JsonElement a)
        {
            var plan=new RetryPlan();
            var filter=Filters(a);
            string where=Where(a)+" AND state='失败'";
            Dictionary<int,JsonElement>? selected=null;
            if(!a.Flag("all"))
            {
                if(!a.TryGetProperty("items",out var items) || items.ValueKind!=JsonValueKind.Array || items.GetArrayLength()==0)
                    throw new InvalidOperationException("请先选择要重试的目录批次。");
                selected=items.EnumerateArray().ToDictionary(r=>r.Int("id"));
                where+=" AND id IN (SELECT value FROM json_each($p8))";
                filter=[..filter,JsonSerializer.Serialize(selected.Keys)];
            }
            var paths=new HashSet<(string,long,string,string)>();
            var rows=sql.Rows("SELECT id,account,generation,file,folder,digest,attempts"+Permission+
                " FROM (SELECT * "+where+") b ORDER BY id DESC",
                r=>(entry:new Target(r.GetInt32(0),r.GetString(1),r.GetInt64(2),r.GetString(3),r.GetString(4),
                    r.GetString(5),r.GetInt32(6),r.GetInt32(7),r.GetInt64(9)),blocked:r.GetString(8)),filter);
            foreach(var (entry,blocked) in rows)
            {
                if(selected!=null)
                {
                    var chosen=selected[entry.id];
                    if(chosen.Text("account")!=entry.account || chosen.Int("generation",-1)!=entry.generation ||
                        chosen.Text("digest",2400)!=entry.digest || chosen.Int("attempts")!=entry.attempts ||
                        chosen.Int("version",-1)!=entry.version || chosen.Int("revision")!=entry.revision)
                        throw new InvalidOperationException("选中批次或授权已变化，请刷新后重新勾选。");
                }
                if(blocked!="") {plan.Blocked++;continue;}
                if(entry.folder=="") {plan.Manual++;continue;}
                if(!paths.Add((entry.account,entry.generation,entry.folder,entry.file))) {plan.Repeated++;continue;}
                plan.Items.Add(entry);
            }
            if(selected!=null && rows.Count!=selected.Count)
                throw new InvalidOperationException("所选批次状态已变化，请刷新后重新勾选。");
            Plans.AddOrUpdate(db,plan);
            return plan.Page(0);
        }

        public Outcome Next(Target target)
        {
            var result=Retry(JsonSerializer.SerializeToElement(target));
            return new(result.reason==""?"已恢复":"仍失败",result.reason,result.batchId,result.applied,result.pending,result.skipped);
        }

        int FileFailure(Source source,string name,Exception error)
        {
            var reason=error is InvalidOperationException or InvalidDataException
                ? error.Message : "无法读取文件，请检查本机目录和访问权限";
            var key="local/"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.Combine(source.Folder,name))));
            return sql.Exec("""
                INSERT INTO auto_batch(account,generation,digest,file,folder,stamp,reason,state)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,'失败')
                ON CONFLICT(account,generation,digest) DO UPDATE SET attempts=attempts+1,stamp=$p5,reason=$p6,state='失败'
                WHERE state<>'失败' OR reason<>$p6
                """,source.Account,source.Generation,key,name,source.Folder,Stamp,reason);
        }

        public object Tick()
        {
            int created=0,received=0,failed=0;
            if(!Background) return new {created,received,failed};
            var sources=sql.Rows("""
                SELECT f.account,f.generation,f.folder,f.paused,f.version FROM auto_feed f
                LEFT JOIN maintenance_account a ON a.code=f.account
                WHERE f.paused=0 AND f.folder<>'' AND f.generation=coalesce(a.generation,0)
                  AND (a.code IS NULL OR (a.enabled AND a.binding<>'' AND a.scope='all'))
                """,r=>new Source(r.GetString(0),r.GetInt64(1),r.GetString(2),r.GetBoolean(3),r.GetInt32(4)));
            foreach(var source in sources)
            {
                try
                {
                    Authorized(source);
                    DirectoryName(source.Folder);
                    Recovered(source,"");
                    var seen=sql.Rows("SELECT path,modified,size FROM auto_file WHERE account=$p0 AND generation=$p1",
                        r=>(path:r.GetString(0),stamp:r.GetInt64(1),size:r.GetInt64(2)),source.Account,source.Generation)
                        .ToDictionary(x=>x.path,x=>(x.stamp,x.size));
                    // Reserve one of the four slots for cached files. A sync tool may preserve size and time.
                    var cursor=Verified.GetOrCreateValue(db);
                    string? previous=cursor.GetValueOrDefault(source.Account);
                    var files=new DirectoryInfo(source.Folder).EnumerateFiles()
                        .Where(f=>f.Extension.Equals(".json",StringComparison.OrdinalIgnoreCase))
                        .OrderBy(f=>f.Name,StringComparer.Ordinal)
                        .ToLookup(f=>seen.TryGetValue(f.FullName,out var cached)&&cached==(f.LastWriteTimeUtc.Ticks,f.Length));
                    var verify=files[true].FirstOrDefault(f=>string.CompareOrdinal(f.Name,previous)>0)??files[true].FirstOrDefault();
                    var inspected=Inspected.GetOrCreateValue(db);
                    var last=inspected.GetValueOrDefault(source.Account);
                    // Incomplete files must not starve later arrivals or advance the durable checkpoint.
                    var pending=files[false].Where(f=>string.CompareOrdinal(f.Name,last)>0)
                        .Concat(files[false].Where(f=>string.CompareOrdinal(f.Name,last)<=0));
                    foreach(var file in pending.Take(verify==null?4:3).Append(verify))
                    {
                        if(file==null)continue;
                        if(file==verify)cursor[source.Account]=file.Name;
                        else inspected[source.Account]=file.Name;
                        Receipt result;
                        try { result=ReadFile(source,file); }
                        catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException)
                        {
                            failed+=FileFailure(source,file.Name,e);
                            continue;
                        }
                        if(result.reason!="") { if(!result.duplicate) failed++; continue; }
                        received+=result.applied+result.pending;
                    }
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
                {
                    failed+=FileFailure(source,"",ex);
                }
            }
            foreach(var rule in sql.Rows("SELECT id FROM auto_rule WHERE enabled=1",r=>r.GetInt32(0))) created+=Execute(rule);
            return new {created,received,failed};
        }
    }
}
