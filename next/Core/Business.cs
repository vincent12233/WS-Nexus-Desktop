using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static class Business
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS ws_entry(
            id INTEGER PRIMARY KEY AUTOINCREMENT, customer INTEGER NOT NULL REFERENCES ws_customer(id), kind TEXT NOT NULL,
            title TEXT NOT NULL, day TEXT NOT NULL, status TEXT NOT NULL, amount_minor INTEGER, confirmed_minor INTEGER,
            currency TEXT NOT NULL DEFAULT '', owner TEXT NOT NULL DEFAULT '', source TEXT NOT NULL DEFAULT '',
            note TEXT NOT NULL DEFAULT '', details TEXT NOT NULL DEFAULT '{}', removed INTEGER NOT NULL DEFAULT 0,
            version INTEGER NOT NULL DEFAULT 1);
        CREATE INDEX IF NOT EXISTS ws_entry_cust ON ws_entry(customer,kind);
        CREATE INDEX IF NOT EXISTS ws_entry_scope ON ws_entry(removed,kind,status,day);
        CREATE INDEX IF NOT EXISTS ws_entry_external ON ws_entry(json_extract(details,'$.external')) WHERE kind='入金';
        CREATE INDEX IF NOT EXISTS ws_entry_reference ON ws_entry(json_extract(details,'$.reference'));
        CREATE TABLE IF NOT EXISTS ws_task(
            id INTEGER PRIMARY KEY, customer INTEGER REFERENCES ws_customer(id), entry INTEGER REFERENCES ws_entry(id),
            title TEXT NOT NULL, due TEXT NOT NULL DEFAULT '', owner TEXT NOT NULL DEFAULT '',
            priority TEXT NOT NULL DEFAULT '普通', status TEXT NOT NULL DEFAULT '待跟进', source TEXT NOT NULL DEFAULT '手工',
            result TEXT NOT NULL DEFAULT '', version INTEGER NOT NULL DEFAULT 1);
        CREATE INDEX IF NOT EXISTS ws_task_due ON ws_task(status,due);
        CREATE INDEX IF NOT EXISTS ws_task_cust ON ws_task(customer);
        CREATE INDEX IF NOT EXISTS ws_task_entry ON ws_task(entry);
        CREATE TABLE IF NOT EXISTS ws_visit(
            id INTEGER PRIMARY KEY, customer INTEGER NOT NULL REFERENCES ws_customer(id), task INTEGER REFERENCES ws_task(id),
            account TEXT NOT NULL DEFAULT '',details TEXT NOT NULL,stamp TEXT NOT NULL DEFAULT(datetime('now','localtime')));
        CREATE INDEX IF NOT EXISTS ws_visit_customer ON ws_visit(customer,stamp);
        CREATE TABLE IF NOT EXISTS ws_proof(
            id INTEGER PRIMARY KEY, customer INTEGER NOT NULL REFERENCES ws_customer(id),
            thread INTEGER NOT NULL REFERENCES ws_thread(id),message INTEGER NOT NULL REFERENCES ws_message(id),
            kind TEXT NOT NULL,note TEXT NOT NULL,status TEXT NOT NULL DEFAULT '待核实',entry INTEGER REFERENCES ws_entry(id),
            UNIQUE(message,kind));
        CREATE TABLE IF NOT EXISTS ws_ledger_log(
            id INTEGER PRIMARY KEY, entry INTEGER, task INTEGER, customer INTEGER, verb TEXT NOT NULL, detail TEXT NOT NULL,
            stamp TEXT NOT NULL DEFAULT(datetime('now','localtime')));
        CREATE INDEX IF NOT EXISTS ws_history_entry ON ws_ledger_log(entry);
        CREATE INDEX IF NOT EXISTS ws_history_task ON ws_ledger_log(task);
        CREATE TABLE IF NOT EXISTS ws_ledger_batch(
            id INTEGER PRIMARY KEY, undone INTEGER NOT NULL DEFAULT 0,
            stamp TEXT NOT NULL DEFAULT(datetime('now','localtime')));
        CREATE TABLE IF NOT EXISTS ws_ledger_snapshot(
            batch INTEGER REFERENCES ws_ledger_batch(id),entry INTEGER,customer INTEGER NOT NULL,
            original TEXT NOT NULL, applied_version INTEGER NOT NULL,PRIMARY KEY(batch,entry));
        """;

    static readonly Dictionary<string,string[]> States = new()
    {
        ["跟票"]=["跟进中","已结束"], ["报名"]=["待确认","已确认","已取消"],
        ["开户"]=["待办理","办理中","已开户","已取消"], ["入金"]=["待核实","已核实","已撤销"]
    };
    static string Today(int offset=0) => DateTime.Today.AddDays(offset).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
    static string Text(JsonElement args,string key,int max=150)
    {
        if (!args.TryGetProperty(key,out var el) || el.ValueKind is JsonValueKind.Null) return "";
        string s=el.ToString().Trim();
        if(s.Length>max || s.Contains('\0')) throw new ArgumentException($"字段 {key} 内容太长或格式错误。");
        return s;
    }
    static int Id(JsonElement args,string key="id")
    {
        string s=Text(args,key,12);
        if(s=="")return 0;
        return int.TryParse(s,out var n)&&n>=0?n:throw new ArgumentException("编号格式不正确。");
    }
    static string Date(string s,bool optional=false)
    {
        if(optional && s=="")return "";
        if(DateOnly.TryParseExact(s,["yyyy-MM-dd","yyyy-M-d","yyyy/M/d","yyyy.MM.dd"],CultureInfo.InvariantCulture,
            DateTimeStyles.None,out var d))return d.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
        throw new ArgumentException("请填写有效日期，如 2026-01-15。");
    }
    static long Minor(string s)
    {
        int dot=s.IndexOf('.');
        if(dot>=0 && s.Length-dot>3 ||
            !decimal.TryParse(s,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var n) ||
            n<=0 || n>999999999999.99m)
            throw new ArgumentException("金额应为正数，整数部分不超过 12 位，最多两位小数。");
        return (long)(100*n);
    }
    static string Need(string s,string label)=>s!=""?s:throw new ArgumentException("请填写"+label+"。");
    static InvalidOperationException Changed()=>new("记录已变更，请刷新后重新操作。");

    public static object Run(SqliteConnection db,string action,JsonElement args)
    {
        if(action=="business.match")throw new ArgumentException("未识别的业务操作。");
        using var tx=db.BeginTransaction();
        var result=InTransaction(db,tx,action,args);
        tx.Commit();
        return result;
    }

    public static object InTransaction(SqliteConnection db,SqliteTransaction tx,string action,JsonElement args,int? ledgerBatch=null)
    {
        var s=new Store(db,tx);
        return action switch
        {
            "business.match"=>s.Match(args),
            "business.entries"=>s.List(args,"entry"),
            "business.tasks"=>s.List(args,"task"),
            "business.visits"=>s.List(args,"visit"),
            "business.proofs"=>s.List(args,"proof"),
            "business.history"=>s.History(args),
            "business.people"=>s.People(args),
            "business.messages"=>s.Messages(args),
            "business.stage"=>s.Stage(args),
            "business.save"=>s.Save(args),
            "business.remove"=>s.Remove(args),
            "business.preview"=>s.Batch(args,false),
            "business.apply"=>s.Batch(args,true,ledgerBatch),
            "business.registrationPreview"=>s.Registration(args,false),
            "business.registrationApply"=>s.Registration(args,true),
            "business.registrationDiscard"=>s.DiscardRegistration(args),
            "business.undo"=>s.Undo(args),
            "business.task"=>s.Task(args),
            "business.planPreview"=>s.Plan(args,false),
            "business.planApply"=>s.Plan(args,true),
            "business.planDiscard"=>s.DiscardPlan(args),
            "business.act"=>s.Act(args),
            "business.postpone"=>s.Postpone(args),
            "business.visit"=>s.Visit(args),
            "business.proof"=>s.Proof(args),
            "business.dismiss"=>s.Dismiss(args),
            _=>throw new ArgumentException("未识别的业务操作。")
        };
    }

    sealed class Store(SqliteConnection db,SqliteTransaction tx)
    {
        readonly ModuleDb sql=new(db,tx);
        int Exec(string query,params object?[] values)=>sql.Exec(query,values);
        int Num(string query,params object?[] values)=>checked((int)sql.Id(query,values));
        int LatestBatch()=>Num("SELECT coalesce(max(id),0) FROM ws_ledger_batch WHERE undone=0");
        bool Mixed(int batch)=>batch>0 &&
            Num("SELECT count(*) FROM sqlite_schema WHERE name='mixed_batch' AND type='table'")>0 &&
            Num("SELECT EXISTS(SELECT 1 FROM mixed_batch WHERE business=$p0 AND active=1)",batch)>0;
        List<Dictionary<string,object?>> Query(string query,params object?[] values)=>sql.Rows(query,reader=>
        {
            Dictionary<string,object?> row=new();
            for(int i=0;i<reader.FieldCount;i++)row.Add(reader.GetName(i),reader.IsDBNull(i)?null:reader.GetValue(i));
            return row;
        },values);
        void Log(int customer,int entry,int task,string verb,string detail)
        {
            Exec("INSERT INTO ws_ledger_log(customer,entry,task,verb,detail) VALUES(NULLIF($p0,0),NULLIF($p1,0),NULLIF($p2,0),$p3,$p4)",
                customer,entry,task,verb,detail);
            if(customer!=0)
                Exec("INSERT INTO crm_history(customer,verb,detail) VALUES($p0,$p1,$p2)",customer,verb,detail);
        }
        void Customer(int id)
        {
            if(Num("SELECT count(*) FROM ws_customer WHERE id=$p0 AND archived=0",id)!=1)
                throw new ArgumentException("请选择有效客户。");
        }

        public object People(JsonElement args)
        {
            string query=Text(args,"q"),phase=Text(args,"phase");
            int id=Id(args),offset=Id(args,"offset");
            const string from="""
                FROM ws_customer c LEFT JOIN crm_profile p ON p.customer=c.id
                WHERE c.archived=0 AND ($p0=0 OR c.id=$p0)
                AND instr(lower(c.name||' '||c.phone||' '||coalesce(p.owner,'')),lower($p1))>0
                AND ($p2='' OR coalesce(nullif(p.phase,''),'未分类')=$p2)
                """;
            return new {
                rows=Query("""
                    SELECT c.id,c.name,c.phone,c.version,coalesce(p.owner,'') owner,
                        coalesce(nullif(p.phase,''),'未分类') phase,
                        (SELECT min(nullif(due,'')) FROM ws_task WHERE customer=c.id AND status='待跟进') due
                    """+" "+from+" ORDER BY c.id DESC LIMIT 80 OFFSET $p3",id,query,phase,offset),
                total=Num("SELECT count(*) "+from,id,query,phase),
                phases=Query("""
                    SELECT coalesce(nullif(p.phase,''),'未分类') phase,count(*) n
                    FROM ws_customer c LEFT JOIN crm_profile p ON p.customer=c.id WHERE c.archived=0 GROUP BY 1
                    """),
                moves=Num("SELECT count(*) FROM crm_history WHERE verb='调整客户阶段'")
            };
        }
        public object Stage(JsonElement args)
        {
            int id=Id(args);
            string phase=Need(Text(args,"phase",64),"阶段");
            if(Exec("UPDATE ws_customer SET version=version+1 WHERE id=$p0 AND version=$p1 AND archived=0",id,Id(args,"version"))!=1)
                throw Changed();
            var before=Query("SELECT coalesce(nullif(phase,''),'未分类') phase FROM crm_profile WHERE customer=$p0",id)
                .SingleOrDefault()?["phase"]?.ToString()??"未分类";
            if(before==phase)throw new ArgumentException("客户已在该阶段。");
            Exec("INSERT INTO crm_profile(customer,phase) VALUES($p0,$p1) ON CONFLICT(customer) DO UPDATE SET phase=excluded.phase",id,phase);
            Log(id,0,0,"调整客户阶段",before+" → "+phase);
            return new {id};
        }

        // Pre-reference openings need a portable key as well. A bare row id belongs only to its source database.
        const string OpeningKey = "coalesce(nullif(json_extract(o.details,'$.reference'),''),'WSN-'||(SELECT origin FROM maintenance_state WHERE id=1)||'-'||o.id)";

        public object List(JsonElement args,string mode)
        {
            string select=mode switch {
                "visit"=>"""
                    x.*,coalesce(a.role,'assistant') role,coalesce(a.nickname,'') nickname,
                    x.account<>'' AND coalesce(a.enabled,1)=1 AND coalesce(a.role,'assistant') IN ('assistant','third') can_chat
                    """,
                "task"=>"""
                    x.*,(SELECT v.details FROM ws_visit v WHERE v.customer=x.customer AND v.task=x.id
                    ORDER BY v.stamp DESC,v.id DESC LIMIT 1) lastVisit
                    """,
                "proof"=>"x.*,m.body,m.stamp,t.account", _=>"x.*" };
            string extra=mode switch {
                "proof"=>" JOIN ws_message m ON m.id=x.message JOIN ws_thread t ON t.id=m.thread",
                "visit"=>" LEFT JOIN maintenance_account a ON a.code=x.account",
                _=>"" };
            string from=$" FROM ws_{mode} x LEFT JOIN ws_customer c ON c.id=x.customer"+extra+
                " WHERE (x.customer IS NULL OR c.archived=0)";
            List<object> values=[];
            void Filter(string comparison,object value)
            {
                if(value.ToString() is not {Length:>0})return;
                from+=" AND "+comparison.Replace("?", "$p"+values.Count);
                values.Add(value);
            }
            if(Id(args,"customer")>0)Filter("x.customer=?",Id(args,"customer"));
            if(Id(args)>0)Filter("x.id=?",Id(args));
            string q=Text(args,"q");
            string expr=mode switch {
                "visit"=>"x.account||' '||x.details","proof"=>"m.body||' '||x.note",
                "task"=>"x.title||' '||x.result||' '||x.source",
                _=>"x.title||' '||x.details||' '||x.note"};
            Filter("instr(lower(coalesce(c.name,'')||' '||coalesce(c.phone,'')||' '||"+expr+"),lower(?))>0",q);
            string date=mode switch {"task"=>"x.due","visit"=>"substr(x.stamp,1,10)","proof"=>"substr(m.stamp,1,10)",_=>"x.day"};
            Filter(date+">=?",Date(Text(args,"from"),true));
            Filter(date+"<=?",Date(Text(args,"to"),true));
            if(mode!="visit")Filter("x.status=?",Text(args,"status"));
            if(mode=="visit")Filter("a.role=?",Text(args,"role"));
            if(mode is "entry" or "proof")Filter("x.kind=?",Text(args,"kind"));
            if(mode is "entry" or "task")
            {
                Filter("instr(lower(x.owner),lower(?))>0",Text(args,"owner"));
                Filter("instr(lower(x.source),lower(?))>0",Text(args,"source"));
            }
            if(mode=="entry")
            {
                if(Id(args,"batch")>0)Filter("x.id IN (SELECT entry FROM ws_ledger_snapshot WHERE batch=?)",Id(args,"batch"));
                if(Id(args)==0||!args.Flag("includeRemoved"))Filter("x.removed=?",Id(args,"removed"));
                Filter("x.currency=?",Text(args,"currency").ToUpperInvariant());
                Filter("json_extract(x.details,'$.direction')=?",Text(args,"direction"));
            }
            if(mode=="task")
            {
                if(args.TryGetProperty("taskIds",out var taskIds))
                {
                    if(taskIds.ValueKind!=JsonValueKind.Array||taskIds.GetArrayLength()>500||
                        taskIds.EnumerateArray().Any(v=>v.ValueKind!=JsonValueKind.Number||!v.TryGetInt32(out int n)||n<1))
                        throw new ArgumentException("任务范围无效。");
                    Filter("x.id IN (SELECT value FROM json_each(?))",taskIds.GetRawText());
                }
                if(Id(args,"entry")>0)Filter("x.entry=?",Id(args,"entry"));
                Filter("x.priority=?",Text(args,"priority"));
                switch(Text(args,"period"))
                {
                    case "已到期":Filter("x.due<>'' AND x.due<=?",Today());break;
                    case "已逾期":Filter("x.due<>'' AND x.due<?",Today());break;
                    case "今日":Filter("x.due=?",Today());break;
                    case "七天内":Filter("x.due>?",Today());Filter("x.due<=?",Today(7));break;
                    case "未安排":from+=" AND x.due=''";break;
                }
            }
            int limit=Math.Clamp(args.Int("limit",50),1,500);
            string order=mode=="task"?"x.due='',x.due,x.id DESC":date+" DESC,x.id DESC";
            int offset=Id(args,"offset");
            List<Dictionary<string,object?>> Page()=>Query($"SELECT {select},c.name,c.phone"+from+
                $" ORDER BY {order} LIMIT {limit} OFFSET {offset}",values.ToArray());
            if(args.Flag("export"))
            {
                // Read the marker and the page inside the same transaction. Relative due filters also change at midnight.
                string revision=$"{sql.Id("PRAGMA data_version")}/{sql.Id("SELECT total_changes()")}/{Today()}";
                if(offset>0 && Text(args,"revision")!=revision)
                    throw new InvalidOperationException("导出期间资料已变化，未生成文件。请刷新后重新导出。");
                if(mode=="entry")
                    select+=$"""
                        ,(SELECT {OpeningKey} FROM ws_entry o WHERE o.id=x.id AND o.kind='开户') AS openingKey
                        ,(SELECT {OpeningKey} FROM ws_entry o WHERE o.id=json_extract(x.details,'$.related')
                          AND o.kind='开户' AND o.customer=x.customer) AS openingReference
                        """;
                return new {rows=Page(),revision};
            }
            var rows=Page();
            var totals=mode!="entry"?null:Query("SELECT x.currency,sum(x.confirmed_minor) amount,count(*) n"+from+
                " AND x.status='已核实' AND x.kind='入金' AND x.removed=0 GROUP BY x.currency",values.ToArray());
            var progress=mode!="task"?null:Query("""
                SELECT count(*) total,count(*) FILTER (WHERE x.status='已完成') done
                FROM ws_task x LEFT JOIN ws_customer c ON c.id=x.customer
                WHERE x.status<>'已忽略' AND (x.customer IS NULL OR c.archived=0)
                """)[0];
            var confirmed=mode=="entry"&&Text(args,"kind")=="报名"?Num("SELECT count(*)"+from+
                " AND x.status='已确认' AND x.removed=0",values.ToArray()):0;
            int latest=mode=="entry"?LatestBatch():0;
            return new {rows,total=Num("SELECT count(*)"+from,values.ToArray()),totals,progress,confirmed,
                batch=Mixed(latest)?0:latest};
        }

        public object History(JsonElement args)
        {
            int entry=Id(args,"entry"),task=Id(args,"task");
            if(entry==0&&task==0)throw new ArgumentException("请选择原单或任务。");
            return new {rows=Query("""
                SELECT * FROM ws_ledger_log WHERE ($p0=0 OR entry=$p0) AND ($p1=0 OR task=$p1)
                ORDER BY id DESC LIMIT 200
                """,entry,task),
                proofs=Query("""
                    SELECT p.id,p.thread,m.body,m.stamp,t.account FROM ws_proof p
                    JOIN ws_message m ON m.id=p.message JOIN ws_thread t ON t.id=p.thread
                    WHERE p.entry=$p0 ORDER BY p.id DESC LIMIT 40
                    """,entry)};
        }
        public object Messages(JsonElement args)
        {
            int id=Id(args,"customer");
            Customer(id);
            return new { rows=Query($"""
                SELECT m.id,m.body,m.stamp,m.thread,t.account FROM ws_message m JOIN ws_thread t ON m.thread=t.id
                WHERE t.customer=$p0 AND m.outgoing=0 AND instr(lower(m.body),lower($p1))>0
                AND {Workspace.AvailableEvidence}
                ORDER BY m.id DESC LIMIT 80 OFFSET $p2
                """,id,Text(args,"q"),Id(args,"offset"))};
        }
        public object Proof(JsonElement args)
        {
            int customer=Id(args,"customer"), message=Id(args,"message");
            Customer(customer);
            string kind=Text(args,"kind");
            if(!States.ContainsKey(kind))throw new ArgumentException("请指定关联业务。");
            if(Exec($"""
                INSERT OR IGNORE INTO ws_proof(customer,thread,message,kind,note)
                SELECT t.customer,t.id,m.id,$p0,$p1 FROM ws_thread t JOIN ws_message m ON m.thread=t.id
                WHERE m.id=$p2 AND t.customer=$p3 AND m.outgoing=0
                AND {Workspace.AvailableEvidence} AND ($p4 IS NULL OR m.body=$p4)
                """,kind,Text(args,"note",1000),message,customer,args.TryGetProperty("expectedText",out var text)?text.GetString():null)!=1)
                throw new ArgumentException("该消息与客户不匹配或已加入核实列表。");
            Log(customer,0,0,"登记客户自述",kind+" · 消息 #"+message);
            return new { message };
        }
        public object Dismiss(JsonElement args)
        {
            int id=Id(args);
            if(Exec("UPDATE ws_proof SET status='已忽略' WHERE id=$p0 AND status='待核实'",id)!=1)throw Changed();
            Log(Num("SELECT customer FROM ws_proof WHERE id=$p0",id),0,0,"忽略业务自述","自述 #"+id);
            return new {id};
        }

        sealed record Entry(int id,int version,int customer,string kind,string title,string day,string status,
            long? amount_minor,long? confirmed_minor,string currency,string owner,string source,string note,string details);
        Entry? Find(int id)
        {
            if(id==0)return null;
            var row=Query("SELECT * FROM ws_entry WHERE id=$p0 AND removed=0",id).SingleOrDefault()??throw Changed();
            return JsonSerializer.Deserialize<Entry>(JsonSerializer.Serialize(row))!;
        }
        static string Detail(Entry e,string field)=>JsonSerializer.Deserialize<Dictionary<string,string>>(e.details)!.GetValueOrDefault(field,"");
        const string ByReference="""
            SELECT id FROM ws_entry WHERE json_extract(details,'$.reference')=$p0
            UNION ALL SELECT id FROM ws_entry WHERE id=cast(substr($p0,5) AS INTEGER)
                AND 'WSN-'||id=$p0 AND json_extract(details,'$.reference') IS NULL
            """;

        static ArgumentException Replay(Entry item,Entry original)
        {
            // Compare the normalized ledger fields, including the resolved local opening.
            // SQLite may have rewritten the JSON without changing the underlying values.
            if(item==original with {id=item.id,version=item.version,details=item.details} &&
                (item.details==original.details || JsonElement.DeepEquals(
                    JsonSerializer.Deserialize<JsonElement>(item.details),JsonSerializer.Deserialize<JsonElement>(original.details))))
                return new("业务编号和内容重复，保留原单。");
            return new("业务编号已被占用，客户、类型或内容与原单不符，请核对旧库。");
        }

        // The old WS ledger compares transaction numbers without regard to case.
        // Build the lookup once per import without changing the signed v7 schema.
        HashSet<string>? databaseNumbers;
        bool ExternalExists(string external,int id,bool database,ImportIndex? index)
        {
            if(database)
            {
                databaseNumbers??=(index!=null
                    ?index.Keys.Where(k=>k.StartsWith("流水:",StringComparison.Ordinal))
                    :sql.Rows("""
                        SELECT '流水:'||json_extract(details,'$.external') FROM ws_entry
                        WHERE kind='入金' AND json_extract(details,'$.external')>''
                        """,r=>r.GetString(0))).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return databaseNumbers.Contains("流水:"+external);
            }
            return index!=null?index.Keys.Contains("流水:"+external):Num("""
                SELECT EXISTS(SELECT 1 FROM ws_entry WHERE kind='入金' AND id<>$p1
                    AND json_extract(details,'$.external')=$p0)
                """,external,id)>0;
        }

        Entry Parse(JsonElement args,int matched=0,ImportIndex? index=null)
        {
            int id=matched==0?Id(args):0,customer=matched==0?Id(args,"customer"):matched;
            if(matched==0)Customer(customer);
            string kind=Text(args,"kind"),status=Text(args,"status"),title=Text(args,"title"),day=Date(Text(args,"day"));
            if(!States.TryGetValue(kind,out var allowed))throw new ArgumentException("请指定台账类型。");
            if(status=="")status=allowed[0];
            if(!allowed.Contains(status))throw new ArgumentException("状态与台账不符。");
            var old=Find(id);
            int version=Id(args,"version");
            if(old!=null&&(old.customer!=customer||old.kind!=kind||old.version!=version))throw Changed();
            string reason=Text(args,"reason",500);
            if(status is "已撤销" or "已取消")Need(reason,"取消或撤销原因");
            Dictionary<string,string> details=new() {["reason"]=reason};
            bool database=args.Flag("fromDatabase");
            if(database && matched==0)throw new ArgumentException("旧库业务请先预览后导入。");
            if(database && status=="已核实")throw new ArgumentException("旧库入金需导入后逐笔核实。");
            string reference=old!=null?Detail(old,"reference"):matched==0?"":Text(args,"reference",128);
            if(id==0&&matched==0)reference=Guid.NewGuid().ToString("N");
            if(database)Need(reference,"旧库业务编号");
            if(reference.Any(char.IsControl))throw new ArgumentException("业务编号包含无效字符。");
            Entry? prior=null;
            if(reference!="")
            {
                if(matched>0 && (index==null || index.References.Contains(reference)))
                {
                    if(database)
                    {
                        var hits=Query($"SELECT * FROM ws_entry WHERE id IN ({ByReference}) LIMIT 2",reference);
                        if(hits.Count>1 || hits.Count==1 && Convert.ToBoolean(hits[0]["removed"]))
                            throw new ArgumentException("业务编号对应多张原单或原单已移出，请先核对。");
                        if(hits.Count==1)prior=JsonSerializer.Deserialize<Entry>(JsonSerializer.Serialize(hits[0]));
                    }
                    else if(index!=null || Num($"SELECT EXISTS({ByReference})",reference)>0)
                        throw new ArgumentException("业务编号重复，保留原单。");
                }
                details["reference"]=reference;
            }
            string currency="";
            long? amount=null,confirmed=null;
            if(kind=="跟票")
            {
                string direction=Text(args,"direction"),code=Text(args,"code").ToUpperInvariant();
                if(direction is not ("" or "买入" or "卖出"))throw new ArgumentException("方向须为买入或卖出。");
                if(title=="")title=code;
                details["code"]=code;
                details["direction"]=direction;
                string quantity=details["quantity"]=Text(args,"quantity"),unit=details["unit"]=Text(args,"unit");
                if(quantity!=""&&(!decimal.TryParse(quantity,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var qty)||qty<=0))
                    throw new ArgumentException("请填写正数数量。");
                if(old!=null&&(quantity!=Detail(old,"quantity")||unit!=Detail(old,"unit")))Need(reason,"数量或单位变动原因");
            }
            if(kind is "报名" or "开户")
            {
                if(prior==null && (index!=null?index.Keys.Contains(customer+":"+kind):
                    Num("SELECT count(*) FROM ws_entry WHERE kind=$p0 AND customer=$p1 AND id<>$p2",kind,customer,id)>0))
                {
                    // Zhike registration exports have no portable business reference.
                    if(!database && kind=="报名" && args.Flag("zhike") && Num("""
                        SELECT EXISTS(SELECT 1 FROM ws_entry WHERE customer=$p0 AND kind='报名'
                            AND day=$p1 AND title=$p2 AND removed=0)
                        """,customer,day,title)>0)throw new ArgumentException("已有相同活动和日期的报名。");
                    throw new ArgumentException("该客户已有"+kind+"登记，请打开原单，含已移出名单。");
                }
                if(kind=="报名" && status=="已确认")
                {
                    string returned=Date(Text(args,"returned"));
                    if(String.CompareOrdinal(returned,Today())>0)throw new ArgumentException("实际回表日不能晚于今天。");
                    details["returned"]=returned;
                }
                if(kind=="开户")
                {
                    details["documents"]=Text(args,"documents");
                    details["missing"]=Text(args,"missing");
                    if(details["documents"]=="待补")Need(details["missing"],"待补材料");
                }
            }
            if(kind=="入金")
            {
                currency=Text(args,"currency").ToUpperInvariant();
                if(currency.Length!=3||currency.Any(x=>x is <'A' or >'Z'))throw new ArgumentException("请填写三位币种。");
                amount=Minor(Text(args,"amount"));
                if(title=="")title="入金 · "+currency;
                string external=details["external"]=Text(args,"external");
                details["voucher"]=Text(args,"voucher",500);
                if(prior==null && external!="" && ExternalExists(external,id,database,index))
                    throw new ArgumentException("流水号已存在，请核实原单。");
                string opening=Text(args,"openingReference",128);
                if(database && opening=="" && (Text(args,"openingTitle")!="" || Text(args,"openingDay")!="" || Text(args,"openingStatus")!=""))
                    throw new ArgumentException("旧库入金缺少关联开户业务编号。");
                // On import the numeric column is for visual comparison only, even when its id happens to exist here.
                if(matched!=0 && opening=="" && Text(args,"related")!="")
                    throw new ArgumentException("关联开户单号仅供本机核对。请补充关联开户业务编号，或清空单号后手工关联。");
                int related=matched==0?Id(args,"related"):0;
                if(opening!="")
                {
                    if(related!=0)throw new ArgumentException("请勿同时填写本机开户单号与旧开户业务编号。");
                    // Modern references use ws_entry_reference. Only legacy keys can require the workspace fallback.
                    string lookup=opening.StartsWith("WSN-",StringComparison.Ordinal)?OpeningKey:"json_extract(o.details,'$.reference')";
                    related=index!=null?index.OpeningReferences.GetValueOrDefault(opening):Num($"""
                        SELECT CASE WHEN count(*)=1 THEN max(o.id) ELSE 0 END FROM ws_entry o
                        WHERE o.kind='开户' AND o.removed=0 AND {lookup}=$p0
                        """,opening);
                    if(related==0)throw new ArgumentException("关联开户编号未匹配唯一有效原单，请先导入开户表。");
                }
                if(related>0)
                {
                    var (owner,platform,opened,state)=index!=null?index.Openings.GetValueOrDefault(related):sql.Rows("""
                        SELECT customer,title,day,status FROM ws_entry WHERE id=$p0 AND kind='开户' AND removed=0
                        """,r=>(r.GetInt32(0),r.GetString(1),r.GetString(2),r.GetString(3)),related).SingleOrDefault();
                    if(owner!=customer)throw new ArgumentException("只能关联该客户的开户原单。");
                    if(database && (state is not ("待办理" or "办理中" or "已开户") ||
                        state!=Text(args,"openingStatus") || platform!=Text(args,"openingTitle") ||
                        opened!=Date(Need(Text(args,"openingDay"),"旧开户日期"))))
                        throw new ArgumentException("关联开户的状态、名称或日期与旧库不符，请核对开户原单。");
                    details["related"]=related.ToString();
                }
                if(status=="已核实")
                {
                    if(external=="" && details["voucher"]=="")throw new ArgumentException("请填写外部流水号或凭证索引。");
                    confirmed=Minor(Text(args,"confirmed"));
                    if(confirmed!=amount)Need(reason,"核实金额差异原因");
                }
            }
            Need(title,"业务名称或产品代码");
            var item=new Entry(id,version,customer,kind,title,day,status,amount,confirmed,currency,Text(args,"owner"),Text(args,"source"),
                Text(args,"note",1000),JsonSerializer.Serialize(details));
            if(prior!=null)throw Replay(item,prior);
            return item;
        }

        int Write(Entry row,int batch=0)
        {
            var old=Find(row.id);
            object?[] parameters=[row.customer,row.kind,row.title,row.day,row.status,row.amount_minor,row.confirmed_minor,
                row.currency,row.owner,row.source,row.note,row.details];
            int id=row.id;
            if(id==0)
                id=Num("""
                    INSERT INTO ws_entry(customer,kind,title,day,status,amount_minor,confirmed_minor,currency,owner,source,note,details)
                    VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11) RETURNING id
                    """,parameters);
            else if(Exec("""
                UPDATE ws_entry SET title=$p2,day=$p3,status=$p4,amount_minor=$p5,confirmed_minor=$p6,currency=$p7,
                    owner=$p8,source=$p9,note=$p10,details=$p11,version=version+1
                WHERE id=$p12 AND version=$p13 AND customer=$p0 AND kind=$p1 AND removed=0
                """,[..parameters,id,row.version])!=1)throw Changed();
            if(batch>0)Exec("INSERT INTO ws_ledger_snapshot VALUES($p0,$p1,$p2,$p3,$p4)",
                batch,id,row.customer,JsonSerializer.Serialize(old),old==null?1:row.version+1);
            string info=$"{row.kind} #{id} · {row.title} · {row.day} · {row.status}";
            if(old!=null)info+="（原 "+old.status+"）";
            if(row.kind=="入金")info+=$" · {row.currency} 申报 {row.amount_minor/100m} 核实 {row.confirmed_minor/100m}";
            if(Detail(row,"reason")!="")info+=" · "+Detail(row,"reason");
            Log(row.customer,id,0,old==null?"新增登记":"更新登记",info);
            return id;
        }

        public object Save(JsonElement args)
        {
            var row=Parse(args);
            int id=Write(row);
            int proof=Id(args,"proof");
            if(proof!=0)
            {
                if(Exec("""
                    UPDATE ws_proof SET entry=$p0,status='已登记' WHERE id=$p1 AND status='待核实' AND kind=$p2 AND customer=$p3
                    """,id,proof,row.kind,row.customer)!=1)throw Changed();
                Log(row.customer,id,0,"确认业务自述","自述 #"+proof);
            }
            return new {id};
        }

        public object Remove(JsonElement args)
        {
            int id=Id(args);
            bool restore=args.Flag("restore");
            var row=Query("SELECT * FROM ws_entry WHERE id=$p0 AND version=$p1 AND removed=$p2",id,Id(args,"version"),restore)
                .SingleOrDefault()??throw Changed();
            int customer=Convert.ToInt32(row["customer"]);
            Customer(customer);
            var kind=(string)row["kind"]!;
            if(!restore&&States[kind][^1]!=(string)row["status"]!)throw new ArgumentException("请先结束、取消或撤销该笔业务。");
            Exec("UPDATE ws_entry SET removed=1-removed,version=version+1 WHERE id=$p0",id);
            Log(customer,id,0,restore?"恢复登记":"移出名单",kind+" #"+id);
            return new {id};
        }

        sealed class ImportIndex
        {
            public readonly Dictionary<string,(int id,string name)> Phones=[];
            public readonly Dictionary<string,int> Names=[];
            public readonly Dictionary<int,(int customer,string title,string day,string status)> Openings=[];
            public readonly Dictionary<string,int> OpeningReferences=[];
            public readonly Dictionary<(int,string,string,long?),(bool missing,bool legacy)> Deposits=[];
            public readonly HashSet<string> References=[];
            public readonly HashSet<string> Keys=[];
        }
        ImportIndex BuildIndex()
        {
            // One snapshot prevents repeated scans when many rows share a customer, day or product.
            var index=new ImportIndex();
            sql.Rows($"""
                SELECT id,name,phone FROM ws_customer c WHERE archived=0
                AND NOT {Maintenance.ExcludedCustomer}
                """,r=>{
                    int id=r.GetInt32(0);
                    string name=r.GetString(1),phone=r.GetString(2);
                    if(phone!="")index.Phones[phone]=(id,name);
                    if(!index.Names.TryAdd(name,id))index.Names[name]=0;
                    return 0;
                });
            sql.Rows($"""
                SELECT id,customer,kind,title,day,amount_minor,currency,details,removed,
                    CASE WHEN kind='开户' THEN {OpeningKey} END,status FROM ws_entry o
                """,r=>{
                    var item=new Entry(r.GetInt32(0),0,r.GetInt32(1),r.GetString(2),r.GetString(3),r.GetString(4),"",
                        r.IsDBNull(5)?null:r.GetInt64(5),null,r.GetString(6),"","","",r.GetString(7));
                    string reference=Detail(item,"reference");
                    index.References.Add(reference==""?"WSN-"+item.id:reference);
                    var key=Key(item);
                    index.Keys.Add(key);
                    if(item.kind=="入金")
                    {
                        var amount=(item.customer,item.day,item.currency,item.amount_minor);
                        if(key.StartsWith("流水:",StringComparison.Ordinal))index.Deposits.TryAdd(amount,(false,false));
                        else index.Deposits[amount]=(true,false);
                    }
                    if(item.kind=="开户" && !r.GetBoolean(8))
                    {
                        index.Openings[item.id]=(item.customer,item.title,item.day,r.GetString(10));
                        string opening=r.GetString(9);
                        if(!index.OpeningReferences.TryAdd(opening,item.id))index.OpeningReferences[opening]=0;
                    }
                    return 0;
                });
            return index;
        }
        int MatchCustomer(JsonElement input,ImportIndex? index=null)
        {
            string phone=string.Concat(Text(input,"phone").TrimStart('\'').Where(c=>!" ()-.".Contains(c)));
            string name=Text(input,"name");
            if(phone=="" && name=="")throw new ArgumentException("需要手机号或唯一客户姓名。");
            int id;
            string current;
            if(index!=null)
            {
                if(phone!="")(id,current)=index.Phones.GetValueOrDefault(phone,(-1,""));
                else { id=index.Names.GetValueOrDefault(name,-1); current=name; }
            }
            else
            {
                var hits=sql.Rows($"""
                    SELECT id,name FROM ws_customer c WHERE archived=0
                    AND NOT {Maintenance.ExcludedCustomer} AND
                    """+" "+(phone!=""?"phone":"name")+"=$p0 LIMIT 2",
                    r=>(id:r.GetInt32(0),name:r.GetString(1)),phone!=""?phone:name);
                id=hits.Count==0?-1:hits.Count==1?hits[0].id:0;
                current=hits.Count==1?hits[0].name:"";
            }
            if(id<=0)throw new ArgumentException(id<0?"未匹配客户或号码已排除":"同名客户，请提供手机号");
            if(name!=""&&phone!=""&&current!=name)throw new ArgumentException("号码和姓名与档案不符。");
            return id;
        }
        public JsonElement Match(JsonElement input) => JsonSerializer.SerializeToElement(new {customer=MatchCustomer(input)});
        static string Key(Entry item)
        {
            string root=item.customer+":"+item.kind;
            if(item.kind=="跟票")
            {
                string code=Detail(item,"code");
                string product=(code==""?item.title:code).Replace(" ","").ToUpperInvariant();
                return JsonSerializer.Serialize(new[]{root,item.day,product,Detail(item,"direction")});
            }
            if(item.kind=="入金")
            {
                string external=Detail(item,"external");
                return external!=""?"流水:"+external:root+":"+item.day+":"+item.currency+":"+item.amount_minor;
            }
            return root;
        }
        // Insert a page in SQL, including its rollback links and audit trail. IDs are contiguous
        // within this one write transaction and come from SQLite's AUTOINCREMENT sequence.
        void InsertPage(int batch,Entry[] page,string label="导入批次")
        {
            int inserted=Exec("""
                INSERT INTO ws_entry(customer,kind,title,day,status,amount_minor,currency,owner,source,note,details)
                SELECT value->>'customer',value->>'kind',value->>'title',value->>'day',value->>'status',
                       value->>'amount_minor',value->>'currency',value->>'owner',value->>'source',value->>'note',
                       CASE WHEN json_extract(value->>'details','$.reference') IS NULL
                         THEN json_set(value->>'details','$.reference',lower(hex(randomblob(16))))
                         ELSE value->>'details' END
                FROM json_each($p0)
                """,JsonSerializer.Serialize(page));
            if(inserted!=page.Length)throw Changed();
            int last=Num("SELECT last_insert_rowid()");
            int first=last-inserted+1;
            Exec("""
                INSERT INTO ws_ledger_snapshot(batch,entry,customer,original,applied_version)
                    SELECT $p0,id,customer,'null',version FROM ws_entry WHERE id BETWEEN $p1 AND $p2;
                INSERT INTO ws_ledger_log(customer,entry,verb,detail)
                    SELECT customer,id,'新增登记',kind||' #'||id||' · '||title||' · '||day||' · '||status||
                    CASE WHEN kind='入金' THEN ' · '||currency||' 申报 '||printf('%.2f',amount_minor/100.0) ELSE '' END||
                    ' · '||$p3||' #'||$p0 FROM ws_entry WHERE id BETWEEN $p1 AND $p2;
                INSERT INTO crm_history(customer,verb,detail)
                    SELECT customer,verb,detail FROM ws_ledger_log WHERE entry BETWEEN $p1 AND $p2;
                """,batch,first,last,label);
        }

        // Each pane may hold a different preview. Keep only one-use digests for the open
        // database, never a copy of the selected customers or a durable pending operation.
        static readonly ConditionalWeakTable<SqliteConnection,Dictionary<string,string>> Registrations=new();
        sealed record RegistrationRow(int id,int version,string name,string phone,int entryId,int entryVersion,
            string title,string day,string status,bool removed,bool excluded)
        {
            public bool create=>entryId==0&&!excluded;
        }
        public object DiscardRegistration(JsonElement args)
        {
            if(Registrations.TryGetValue(db,out var pending))pending.Remove(args.Text("token"));
            return new {};
        }
        static List<(int id,int version)> SelectedCustomers(JsonElement args,int limit)
        {
            if(!args.TryGetProperty("selection",out var selected)||selected.ValueKind!=JsonValueKind.Array||
                selected.GetArrayLength()<1||selected.GetArrayLength()>limit)
                throw new ArgumentException($"请勾选客户，单次最多 {limit} 人。");
            var identities=new List<(int id,int version)>();
            HashSet<int> ids=[];
            foreach(var item in selected.EnumerateArray())
            {
                if(item.ValueKind!=JsonValueKind.Object||item.EnumerateObject().Any(p=>p.Name is not ("id" or "version"))||
                    item.Int("id")<=0||item.Int("version")<=0||!ids.Add(item.Int("id")))
                    throw new ArgumentException("名单包含重复客户或无效编号，请重新勾选。");
                identities.Add((item.Int("id"),item.Int("version")));
            }
            return identities;
        }
        public object Registration(JsonElement args,bool apply)
        {
            if(args.Text("kind")!="报名" || args.EnumerateObject().Any(p=>p.Name is not
                ("kind" or "selection" or "title" or "day" or "owner" or "source" or "note" or "inspect" or "token" or "confirm")))
                throw new ArgumentException("批量报名只允许填写报名内容。");
            var identities=SelectedCustomers(args,100000);
            bool inspect=args.Flag("inspect");
            string token=args.Text("token");
            var pending=Registrations.GetOrCreateValue(db);
            string? expected=null;
            if(apply&&(inspect||!args.Flag("confirm")||!pending.Remove(token,out expected)))
                throw new ArgumentException("请先预览报名名单，再明确确认新增。");

            var rows=sql.Rows($"""
                SELECT c.id,c.version,c.name,c.phone,coalesce(e.id,0),coalesce(e.version,0),coalesce(e.title,''),
                    coalesce(e.day,''),coalesce(e.status,''),coalesce(e.removed,0),
                    {Maintenance.ExcludedCustomer}
                FROM json_each($p0) s JOIN ws_customer c ON c.id=s.value AND c.archived=0
                LEFT JOIN ws_entry e ON e.customer=c.id AND e.kind='报名' ORDER BY s.key
                """,r=>new RegistrationRow(r.GetInt32(0),r.GetInt32(1),r.GetString(2),r.GetString(3),
                    r.GetInt32(4),r.GetInt32(5),r.GetString(6),r.GetString(7),r.GetString(8),r.GetBoolean(9),r.GetBoolean(10)),
                JsonSerializer.Serialize(identities.Select(i=>i.id)));
            if(!rows.Select(r=>(r.id,r.version)).SequenceEqual(identities))
                throw new InvalidOperationException("名单中的客户已变更或原单冲突，请返回客户中心重新勾选。");
            int count=rows.Count(r=>r.create),unchanged=rows.Count-count;
            string title=inspect?"":Need(args.Text("title",150),"业务名称"),day=inspect?"":Date(args.Text("day"));
            string owner=args.Text("owner",150),source=args.Text("source",150),note=args.Text("note",1000);
            string Fingerprint()
            {
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new {title,day,owner,source,note}));
                foreach(var page in rows.Chunk(500))hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(page));
                return Convert.ToHexString(hash.GetHashAndReset());
            }
            if(!apply)
            {
                token="";
                if(!inspect&&count>0)
                {
                    if(pending.Count>=64)pending.Remove(pending.Keys.First());
                    token=Guid.NewGuid().ToString("N");
                    pending.Add(token,Fingerprint());
                }
                return new {rows,count,unchanged,existing=rows.Count(r=>r.entryId>0),token,title,day,owner,source,note};
            }
            if(count==0||expected!=Fingerprint())
                throw new InvalidOperationException("报名名单、原单或填写内容已变化，请返回修改并重新预览。");
            int batch=Num("INSERT INTO ws_ledger_batch DEFAULT VALUES RETURNING id");
            var entries=rows.Where(r=>r.create).Select(r=>new Entry(0,0,r.id,"报名",title,day,"待确认",
                null,null,"",owner,source,note,"{}"));
            foreach(var page in entries.Chunk(500))InsertPage(batch,page,"批量报名");
            sql.Log("批量报名",$"批次 #{batch} · 新增 {count} 张待确认原单 · 未变 {unchanged} 人");
            return new {batch,count,unchanged};
        }

        public object Batch(JsonElement args,bool apply,int? ledgerBatch=null)
        {
            bool edit=args.Flag("editing"),mixed=args.Flag("mixed");
            IReadOnlyList<JsonElement> parts=args.Text("token")!=""?Customers.ReadParts(db,args):[args.GetProperty("rows")];
            int length=parts.Sum(p=>p.GetArrayLength());
            if(length is <1 or >100000)throw new ArgumentException("请一次导入 1 至 10 万条业务记录。");
            if((edit||mixed)&&length>5000)throw new ArgumentException("混合导入与批量编辑最多 5000 条。");
            var lookup=!edit&&length>250?BuildIndex():null;
            var deposits=lookup?.Deposits ?? [];
            List<object> issues=[];
            List<Entry> accepted=[];
            HashSet<string> keys=[];
            Dictionary<string,Entry> references=[];
            Dictionary<string,bool> externalNumbers=new(StringComparer.OrdinalIgnoreCase);
            HashSet<int> ids=[];
            int index=0;
            foreach(var part in parts)
            foreach(var input in part.EnumerateArray())
            {
                index++;
                try
                {
                    if(input.Text("transferIssue") is {Length:>0} issue)throw new ArgumentException(issue);
                    bool database=input.Flag("fromDatabase");
                    var item=edit?Parse(input):Parse(input,MatchCustomer(input,lookup),lookup);
                    if(edit && (item.id<=0||!ids.Add(item.id)||item.kind is not ("跟票" or "入金")))
                        throw new ArgumentException("请选择不同的跟票或入金原单。");
                    if(item.status=="已核实"||edit&&Find(item.id)?.status=="已核实")
                        throw new ArgumentException("请逐笔核实入金或修改已核实记录。");
                    var key=Key(item);
                    bool external=key.StartsWith("流水:",StringComparison.Ordinal);
                    var reference=Detail(item,"reference");
                    if(database && references.TryGetValue(reference,out var original))throw Replay(item,original);
                    const string conflict="业务编号不同，但登记内容相似，请核对原单。";
                    const string ambiguous="该客户当日已有同币种同金额入金，至少一笔缺少流水号，请核对原单。";
                    // Zhike's table export drops the transaction number kept in its database.
                    // Keep both representations in the comparison until the batch is complete.
                    bool deposit=!edit && item.kind=="入金";
                    bool legacy=deposit && (database || input.Flag("zhike"));
                    var amount=(item.customer,item.day,item.currency,item.amount_minor);
                    (bool missing,bool legacy) prior=default;
                    if(deposit && deposits.TryGetValue(amount,out prior) && (legacy || prior.legacy) && (!external || prior.missing))
                        throw new ArgumentException(ambiguous);
                    bool exists=lookup!=null && lookup.Keys.Contains(key);
                    // Parse already checked nonempty external numbers globally. For a small
                    // page, keep same-day amount matching in SQLite rather than loading every deposit.
                    if(lookup==null && item.kind=="入金" && (!external || legacy))
                        exists=Num("""
                            SELECT EXISTS(SELECT 1 FROM ws_entry WHERE customer=$p0 AND kind='入金' AND day=$p1
                                AND currency=$p2 AND amount_minor=$p3 AND id<>$p4
                                AND ($p5 OR coalesce(json_extract(details,'$.external'),'')=''))
                            """,item.customer,item.day,item.currency,item.amount_minor,item.id,legacy && !external)>0;
                    if(lookup==null && item.kind=="跟票")
                    {
                        var others=Query("SELECT * FROM ws_entry WHERE customer=$p0 AND kind=$p1 AND day=$p2 AND id<>$p3",
                            item.customer,item.kind,item.day,item.id);
                        exists=others.Any(r=>Key(JsonSerializer.Deserialize<Entry>(JsonSerializer.Serialize(r))!)==key);
                    }
                    if(exists)throw new ArgumentException(legacy?ambiguous:database?conflict:"已有相同登记。");
                    if(reference!=""&&references.ContainsKey(reference))throw new ArgumentException("批内业务编号重复。");
                    if(external && !externalNumbers.TryAdd(key,database) && (database || externalNumbers[key]))
                        throw new ArgumentException("批内流水号已被其他业务占用，请核对原单。");
                    if(!keys.Add(key))throw new ArgumentException(database?conflict:"批内重复。");
                    if(deposit)deposits[amount]=(!external || prior.missing,legacy || prior.legacy);
                    if(reference!="")references.Add(reference,item);
                    accepted.Add(item);
                }
                catch(Exception ex) when(ex is ArgumentException or InvalidOperationException)
                {
                    issues.Add(new {line=index,reason=ex.Message});
                }
            }
            using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach(var page in accepted.Chunk(500))digest.AppendData(JsonSerializer.SerializeToUtf8Bytes(page));
            foreach(var page in issues.Chunk(500))digest.AppendData(JsonSerializer.SerializeToUtf8Bytes(page));
            string signature=Convert.ToHexString(digest.GetHashAndReset());
            int count=accepted.Count;
            if(!apply)return new {signature,count,issues,rows=accepted.Take(mixed?5000:100)};
            if(signature!=Text(args,"signature"))throw Changed();
            if(count==0||edit&&issues.Count>0)throw new ArgumentException("批量编辑需处理全部异常后再确认。");
            int batch=ledgerBatch??Num("INSERT INTO ws_ledger_batch DEFAULT VALUES RETURNING id");
            if(edit)foreach(var item in accepted)Write(item,batch);
            else foreach(var page in accepted.Chunk(500))InsertPage(batch,page);
            sql.Log(edit?"批量编辑业务":"批量导入业务",$"批次 #{batch} · {count} 条");
            return new {batch,count};
        }

        int UndoImported(int batch)
        {
            if(Num("""
                SELECT EXISTS(SELECT 1 FROM ws_ledger_snapshot s
                LEFT JOIN ws_entry e ON e.id=s.entry LEFT JOIN ws_customer c ON c.id=e.customer
                WHERE s.batch=$p0 AND (e.id IS NULL OR c.id IS NULL OR c.archived=1 OR e.removed=1
                  OR e.version<>s.applied_version OR e.customer<>s.customer))
                """,batch)>0)throw Changed();
            if(Num("""
                WITH originals AS (SELECT entry FROM ws_ledger_snapshot WHERE batch=$p0)
                SELECT EXISTS(SELECT 1 FROM ws_task WHERE entry IN originals
                  UNION ALL SELECT 1 FROM ws_proof WHERE entry IN originals
                  UNION ALL SELECT 1 FROM ws_entry WHERE cast(json_extract(details,'$.related') AS INTEGER) IN originals
                    AND id NOT IN originals)
                """,batch)>0)throw new InvalidOperationException("已有关联任务、证据或后续业务，无法撤销。");
            Exec("""
                INSERT INTO ws_ledger_log(customer,entry,verb,detail)
                  SELECT customer,entry,'撤销批次登记','批次 #'||$p0 FROM ws_ledger_snapshot WHERE batch=$p0;
                INSERT INTO crm_history(customer,verb,detail)
                  SELECT customer,'撤销批次登记','批次 #'||$p0||' · 原单 #'||entry FROM ws_ledger_snapshot WHERE batch=$p0;
                """,batch);
            return Exec("DELETE FROM ws_entry WHERE id IN (SELECT entry FROM ws_ledger_snapshot WHERE batch=$p0)",batch);
        }
        public object Undo(JsonElement args)
        {
            int batch=Id(args,"batch");
            if(Mixed(batch))throw new InvalidOperationException("混合导入请到数据治理整批撤销。");
            int latest=LatestBatch();
            if(batch>0 && batch<latest)
                throw new InvalidOperationException("请先撤销更新的业务导入批次，再重新预览。");
            if(batch==0 || batch!=latest)throw Changed();
            int count=0;
            if(Num("SELECT EXISTS(SELECT 1 FROM ws_ledger_snapshot WHERE batch=$p0 AND original<>'null')",batch)==0)
                count=UndoImported(batch);
            else foreach(var snap in Query("SELECT * FROM ws_ledger_snapshot WHERE batch=$p0",batch))
            {
                int id=Convert.ToInt32(snap["entry"]);
                var current=Find(id)??throw Changed();
                Customer(current.customer);
                if(current.version!=Convert.ToInt32(snap["applied_version"])||
                    current.customer!=Convert.ToInt32(snap["customer"]))throw Changed();
                var previous=JsonSerializer.Deserialize<Entry>((string)snap["original"]!)??throw Changed();
                if(previous.customer!=current.customer)throw Changed();
                Write(previous with {version=current.version});
                Log(current.customer,id,0,"撤销批次登记","批次 #"+batch);
                count++;
            }
            Exec("UPDATE ws_ledger_batch SET undone=1 WHERE id=$p0",batch);
            return new {count};
        }

        // A source key survives restarts and status changes. A preview token is valid
        // only in this connection, for this exact set of customers and reviewed fields.
        static readonly ConditionalWeakTable<SqliteConnection,Dictionary<string,string>> Plans=new();
        sealed record PlanRow(int id,int version,string name,string phone,bool excluded,int pending,
            int taskId,int taskVersion,string title,string due,string status,string owner)
        {
            public bool create=>taskId==0&&!excluded;
        }
        public object DiscardPlan(JsonElement args)
        {
            if(Plans.TryGetValue(db,out var plans))plans.Remove(args.Text("token"));
            return new {};
        }
        public object Plan(JsonElement args,bool apply)
        {
            var key=args.Text("key",64);
            bool assistant=key.StartsWith("assistant:",StringComparison.Ordinal);
            if(assistant? !int.TryParse(key.AsSpan(10),out int n)||n<1||key!="assistant:"+n :
                !key.StartsWith("manual:",StringComparison.Ordinal)||!Guid.TryParseExact(key.AsSpan(7),"N",out _))
                throw new ArgumentException("请重新打开任务安排。");
            var selected=SelectedCustomers(args,assistant?50:500);
            bool inspect=args.Flag("inspect");
            string title=inspect?"":Need(args.Text("title",150),"任务名称");
            string due=inspect?"":Date(args.Text("due"),true),owner=args.Text("owner",150);
            var priority=args.Text("priority",10,"普通");
            if(priority is not ("普通" or "高" or "低"))throw new ArgumentException("请选择优先级。");
            string source=(assistant?"助手建议 · ":"批量安排 · ")+key;
            var plans=Plans.GetOrCreateValue(db);
            string token=args.Text("token");
            string? expected=null;
            if(apply&&(inspect||!args.Flag("confirm")||!plans.Remove(token,out expected)))
                throw new ArgumentException("请重新预览任务并确认。");

            var rows=sql.Rows($"""
                SELECT c.id,c.version,c.name,c.phone,{Maintenance.ExcludedCustomer},
                    (SELECT count(*) FROM ws_task WHERE customer=c.id AND status='待跟进'),
                    coalesce(t.id,0),coalesce(t.version,0),coalesce(t.title,''),coalesce(t.due,''),
                    coalesce(t.status,''),coalesce(t.owner,'')
                FROM json_each($p0) s JOIN ws_customer c ON c.id=s.value AND c.archived=0
                LEFT JOIN ws_task t ON t.id=(
                    SELECT a.id FROM ws_task a WHERE a.customer=c.id AND
                    (a.source=$p1 OR ($p2=1 AND a.status='待跟进' AND a.title=$p3 AND a.due=$p4 AND a.entry IS NULL))
                    ORDER BY a.source=$p1 DESC,a.id LIMIT 1)
                ORDER BY s.key
                """,r=>new PlanRow(r.GetInt32(0),r.GetInt32(1),r.GetString(2),r.GetString(3),r.GetBoolean(4),
                    r.GetInt32(5),r.GetInt32(6),r.GetInt32(7),r.GetString(8),r.GetString(9),r.GetString(10),r.GetString(11)),
                JsonSerializer.Serialize(selected.Select(c=>c.id)),source,!assistant&&!inspect,title,due);
            if(!rows.Select(r=>(r.id,r.version)).SequenceEqual(selected))
                throw new InvalidOperationException("客户档案已变更，请刷新名单后重新选择。");
            var additions=rows.Where(r=>r.create).ToList();
            if(assistant&&!inspect)
                foreach(var row in additions)Assistant.RequirePlan(sql,key,row.id,row.version);
            string Fingerprint()=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new {source,title,due,owner,priority,rows})));
            var taskIds=rows.Where(r=>r.taskId>0).Select(r=>r.taskId).ToList();
            int count=additions.Count,unchanged=rows.Count-count;
            if(!apply)
            {
                token="";
                if(!inspect&&count>0)
                {
                    if(plans.Count>=64)plans.Remove(plans.Keys.First());
                    token=Guid.NewGuid().ToString("N");
                    plans.Add(token,Fingerprint());
                }
                return new {rows,count,unchanged,token,taskIds,title,due,owner,priority};
            }
            if(count==0||Fingerprint()!=expected)
                throw new InvalidOperationException("客户、任务或安排已变化，请重新预览。");
            foreach(var row in additions)taskIds.Add(NewTask(row.id,0,title,due,owner,priority,source));
            sql.Log(assistant?"采纳助手跟进建议":"批量安排跟进",$"新增 {count} 项 · 未变 {unchanged} 人");
            return new {taskIds,count,unchanged};
        }

        int NewTask(int customer,int entry,string title,string due,string owner,string priority,string source)
        {
            if(customer>0)Customer(customer);
            if(entry>0 && Num("SELECT count(*) FROM ws_entry WHERE customer=$p0 AND id=$p1 AND removed=0",customer,entry)!=1)
                throw new ArgumentException("原单与跟进客户不一致。");
            if(priority=="")priority="普通";
            if(priority is not ("高" or "普通" or "低"))throw new ArgumentException("请选择优先级。");
            int id=Num("""
                INSERT INTO ws_task(customer,entry,title,due,owner,priority,source)
                VALUES(nullif($p0,0),nullif($p1,0),$p2,$p3,$p4,$p5,$p6) RETURNING id
                """,customer,entry,Need(title,"任务名称"),Date(due,true),owner,priority,source==""?"手工":source);
            Log(customer,entry,id,"新建跟进",$"任务 #{id} · {title} · {(due==""?"未安排":due)} · {owner} · {priority}");
            return id;
        }
        public object Task(JsonElement args)
        {
            var source=Text(args,"source");
            if(source.StartsWith("助手建议 · ",StringComparison.Ordinal)||source.StartsWith("批量安排 · ",StringComparison.Ordinal))
                throw new ArgumentException("请从对应的任务预览确认。");
            return new {id=NewTask(Id(args,"customer"),Id(args,"entry"),Text(args,"title"),
                Text(args,"due"),Text(args,"owner"),Text(args,"priority"),source)};
        }

        int RecordVisit(int customer,int task,JsonElement args,int entry=0)
        {
            Customer(customer);
            string details=Need(Text(args,"result",2000),"实际跟进结果"),account=Text(args,"account");
            if(args.Flag("third")&&Num("SELECT count(*) FROM maintenance_account WHERE role='third' AND code=$p0",account)!=1)
                throw new ArgumentException("请选择三方账号。");
            if(account!="" && Num("""
                SELECT count(*) FROM ws_account a LEFT JOIN maintenance_account m ON m.code=a.code
                WHERE a.code=$p0 AND coalesce(m.role,'assistant') IN ('assistant','third') AND coalesce(m.enabled,1)=1
                """,account)!=1)
                throw new ArgumentException("请选择已启用的助理或三方账号。");
            var stamp=task==0?Text(args,"stamp",19):"";
            if(stamp!=""&&(!DateTime.TryParseExact(stamp,"yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture,
                DateTimeStyles.None,out var time)||time>DateTime.Now))
                throw new ArgumentException("回访时间应为 yyyy-MM-dd HH:mm:ss，且不能晚于当前时间。");
            int visit=Num("""
                INSERT INTO ws_visit(customer,task,account,details,stamp)
                VALUES($p0,nullif($p1,0),$p2,$p3,coalesce(nullif($p4,''),datetime('now','localtime'))) RETURNING id
                """,customer,task,account,details,stamp);
            Log(customer,entry,task,account==""?"登记回访":"账号跟进 · "+account,details);
            string next=Text(args,"next"),nextDay=Text(args,"nextDay");
            if(next!=""||nextDay!="")
                NewTask(customer,entry,next,Date(nextDay),Text(args,"owner"),Text(args,"priority"),"回访 #"+visit);
            return visit;
        }
        public object Visit(JsonElement args)=>new{id=RecordVisit(Id(args,"customer"),0,args)};
        public object Act(JsonElement args)
        {
            int id=Id(args);
            string action=Text(args,"action");
            var row=Query("SELECT * FROM ws_task WHERE id=$p0 AND version=$p1",id,Id(args,"version")).SingleOrDefault()??throw Changed();
            int customer=Convert.ToInt32(row["customer"]),entry=Convert.ToInt32(row["entry"]);
            if(customer>0)Customer(customer);
            if(args.TryGetProperty("customer",out _)&&Id(args,"customer")!=customer)throw Changed();
            if(action=="回访改期")
            {
                if(customer==0||row["status"]?.ToString()!="待跟进")throw Changed();
                string due=Date(args.Text("reschedule"));
                if(due==row["due"]?.ToString())throw new ArgumentException("请选择不同的跟进日期。");
                if(Text(args,"next")!=""||Text(args,"nextDay")!="")
                    throw new ArgumentException("改期时保留原任务，无需另建下次任务。");
                int visit=RecordVisit(customer,id,args,entry);
                Exec("UPDATE ws_task SET due=$p0,version=version+1 WHERE id=$p1",due,id);
                Log(customer,entry,id,"回访后改期",$"任务 #{id} · {row["due"]} → {due}");
                return new {id,visit};
            }
            string status=(string)row["status"]!,result="";
            string next=(status,action) switch
            {
                ("待跟进","完成")=>"已完成",("待跟进","忽略")=>"已忽略",
                ("已完成" or "已忽略","重开")=>"待跟进",_=>throw Changed()
            };
            if(action=="完成")
            {
                result=Text(args,"result",2000);
                if(customer>0)RecordVisit(customer,id,args,entry);
            }
            Exec("UPDATE ws_task SET status=$p0,result=$p1,version=version+1 WHERE id=$p2",next,result,id);
            Log(customer,entry,id,action+"任务",(string)row["title"]!);
            return new {id};
        }
        public object Postpone(JsonElement args)
        {
            string due=Date(Text(args,"due"));
            int count=0;
            foreach(var item in args.GetProperty("rows").EnumerateArray())
            {
                int id=Id(item);
                var row=Query("""
                    SELECT * FROM ws_task WHERE id=$p0 AND version=$p1 AND status='待跟进'
                    """,id,Id(item,"version")).SingleOrDefault()??throw Changed();
                int owner=Convert.ToInt32(row["customer"]);
                if(owner!=0)Customer(owner);
                Exec("UPDATE ws_task SET due=$p0,version=version+1 WHERE id=$p1",due,id);
                Log(owner,Convert.ToInt32(row["entry"]),id,"调整跟进日期",row["due"]+" → "+due);
                count++;
            }
            if(count==0)throw new ArgumentException("请选择待跟进任务。");
            return new {count};
        }
    }

    public static void Seed(SqliteConnection db)
    {
        if(new SqliteConnectionStringBuilder(db.ConnectionString).DataSource!=":memory:")throw new InvalidOperationException("仅支持独立体验库。");
        using var tx=db.BeginTransaction();
        var s=new Store(db,tx);
        var people=new ModuleDb(db,tx).Rows("SELECT id FROM ws_customer ORDER BY id LIMIT 4",r=>r.GetInt32(0));
        if(people.Count==4)
        {
            // Use normal ledger writes so every example point can be opened and traced to an original.
            var random=new Random(42);
            for(int ago=82;ago>=5;ago--)
            {
                int n=random.Next(0,6);
                for(int j=0;j<n;j++)
                    s.Save(JsonSerializer.SerializeToElement(new {
                        customer=people[(ago+j)%4],kind="跟票",day=Today(-ago),
                        title="示例产品 "+(char)('A'+j),code="EX"+(j+1),
                        direction=ago%3==0?"卖出":"买入",quantity="100",unit="份",status="已结束",source="历史示例"
                    }));
            }
            for(int i=0;i<3;i++)
            {
                var value=new[]{"680","1200","3650"}[i];
                s.Save(JsonSerializer.SerializeToElement(new {
                    customer=people[i/2],kind="入金",day=Today(),title="示例凭证 "+(i+1),
                    currency=i==2?"INR":"USD",amount=value,confirmed=value,external="EX-0"+i,
                    status="已核实",owner=i==2?"助理 A":"助理 B"
                }));
            }
            s.Save(JsonSerializer.SerializeToElement(new {customer=people[0],kind="报名",day=Today(-4),title="新客说明会",owner="助理 B",source="社群"}));
            s.Save(JsonSerializer.SerializeToElement(new {customer=people[1],kind="跟票",day=Today(-3),title="示例产品 A",direction="买入",quantity="100",unit="份",owner="助理 A"}));
            s.Save(JsonSerializer.SerializeToElement(new {customer=people[2],kind="开户",day=Today(-2),title="模拟平台",status="办理中",owner="助理 B"}));
            s.Save(JsonSerializer.SerializeToElement(new {customer=people[3],kind="入金",day=Today(),title="模拟登记",currency="INR",amount="1000",owner="助理 A"}));
            for(int i=0;i<people.Count;i++)
                s.Task(JsonSerializer.SerializeToElement(new {customer=people[i],title=new[]{"邀请参加说明会","确认收到资料","补齐开户材料","核对入金凭证"}[i],
                    owner=i%2==0?"助理 B":"助理 A",due=i==3?"":Today(i-1),priority=i==0?"高":"普通"}));
        }
        tx.Commit();
    }
}
