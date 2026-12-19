using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Nexus;

/// <summary>Local contacts, conversation records and human review. No network or model calls.</summary>
public static partial class Workspace
{
    // Backfills can have newer row IDs than live messages. Index one timestamp per
    // conversation, including empty threads, without scanning message bodies on refresh.
    internal const string LatestThread = """
        (SELECT x.thread FROM ws_thread t JOIN ws_recency x ON x.thread=t.id
         WHERE t.customer=c.id ORDER BY x.stamp DESC,x.message DESC,x.thread DESC LIMIT 1)
        """;

    internal const string RebuildRecency = $"""
        DELETE FROM ws_recency;
        UPDATE ws_thread AS t SET last_message=(
            SELECT id FROM ws_message WHERE thread=t.id ORDER BY stamp DESC,id DESC LIMIT 1)
        WHERE coalesce((SELECT stamp FROM ws_message WHERE id=t.last_message AND thread=t.id),'')
            < (SELECT stamp FROM ws_message WHERE thread=t.id ORDER BY stamp DESC,id DESC LIMIT 1);
        INSERT INTO ws_recency(thread,stamp,message)
        SELECT t.id,coalesce(m.stamp,''),coalesce(m.id,0) FROM ws_thread t
        LEFT JOIN ws_message m ON m.id=t.last_message AND m.thread=t.id;
        UPDATE ws_recency AS x SET stamp=datetime(w.newest,'unixepoch','localtime')
        FROM {DirectorySource} w JOIN maintenance_account a ON a.code=w.account AND a.generation=w.generation
        JOIN ws_customer c ON c.phone=w.phone JOIN ws_thread t ON t.customer=c.id AND t.account=w.account
        WHERE w.edge='device:thread:'||t.id AND x.thread=t.id AND x.message=0 AND w.newest>0
          AND datetime(w.newest,'unixepoch','localtime') IS NOT NULL;
        """;

    internal const string RecentSchema = """
        CREATE TABLE IF NOT EXISTS ws_recency(
            thread INTEGER PRIMARY KEY REFERENCES ws_thread(id) ON DELETE CASCADE,
            stamp TEXT NOT NULL, message INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS ws_chronology ON ws_recency(stamp DESC,message DESC,thread DESC);
        CREATE TRIGGER IF NOT EXISTS ws_recency_insert AFTER INSERT ON ws_thread BEGIN
            INSERT INTO ws_recency VALUES(new.id,coalesce((SELECT stamp FROM ws_message WHERE id=new.last_message),''),coalesce(new.last_message,0));
        END;
        CREATE TRIGGER IF NOT EXISTS ws_recency_update AFTER UPDATE OF last_message ON ws_thread BEGIN
            UPDATE ws_recency SET stamp=coalesce((SELECT stamp FROM ws_message WHERE id=new.last_message),''),
                message=coalesce(new.last_message,0) WHERE thread=new.id;
        END;
        """ + "\n" + RebuildRecency;

    // Deliberately retain the original identities across CRM merges. Only that exact active
    // account, generation, conversation and owner may see or restore an unsaved text copy.
    public const string UpgradeV4 = """
        CREATE TABLE IF NOT EXISTS ws_recovered_draft(
            id INTEGER PRIMARY KEY, token TEXT NOT NULL UNIQUE, kind TEXT NOT NULL,
            target INTEGER NOT NULL, account TEXT NOT NULL, customer INTEGER NOT NULL,
            generation INTEGER NOT NULL, body TEXT NOT NULL, stamp TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS ws_recovery_scope ON ws_recovered_draft(kind,target,account,customer,generation,id);
        """;

    public const string Schema = """
        CREATE TABLE IF NOT EXISTS ws_customer(
            id INTEGER PRIMARY KEY, name TEXT NOT NULL, phone TEXT NOT NULL,
            city TEXT NOT NULL, job TEXT NOT NULL, years TEXT NOT NULL, group_name TEXT NOT NULL,
            version INTEGER NOT NULL DEFAULT 1, avatar INTEGER, created_day TEXT NOT NULL,
            archived INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX IF NOT EXISTS ws_created ON ws_customer(created_day);
        CREATE UNIQUE INDEX IF NOT EXISTS ws_phone ON ws_customer(phone) WHERE phone<>'' AND archived=0;
        CREATE INDEX IF NOT EXISTS ws_source_group ON ws_customer(group_name);
        CREATE TABLE IF NOT EXISTS ws_account(
            code TEXT PRIMARY KEY, online INTEGER NOT NULL DEFAULT 0,
            gap_minutes INTEGER NOT NULL DEFAULT 0, gap_start TEXT NOT NULL DEFAULT '', gap_end TEXT NOT NULL DEFAULT '');
        CREATE TABLE IF NOT EXISTS ws_thread(
            id INTEGER PRIMARY KEY, customer INTEGER NOT NULL REFERENCES ws_customer(id),
            account TEXT NOT NULL REFERENCES ws_account(code), last_message INTEGER,
            unread INTEGER NOT NULL DEFAULT 0, draft TEXT NOT NULL DEFAULT '',
            UNIQUE(customer,account));
        CREATE INDEX IF NOT EXISTS ws_recent ON ws_thread(last_message DESC,id DESC);
        CREATE TABLE IF NOT EXISTS ws_message(
            id INTEGER PRIMARY KEY, thread INTEGER NOT NULL REFERENCES ws_thread(id),
            outgoing INTEGER NOT NULL, body TEXT NOT NULL, translation TEXT NOT NULL, stamp TEXT NOT NULL,
            UNIQUE(thread,id));
        CREATE TABLE IF NOT EXISTS ws_review(
            id INTEGER PRIMARY KEY, thread INTEGER NOT NULL REFERENCES ws_thread(id),
            field TEXT NOT NULL CHECK(field IN ('city','job','years')), suggestion TEXT NOT NULL,
            keyword TEXT NOT NULL, question INTEGER, answer INTEGER NOT NULL, original TEXT,
            result TEXT CHECK(result IN ('accept','keep')), decision_version INTEGER,
            FOREIGN KEY(thread,question) REFERENCES ws_message(thread,id),
            FOREIGN KEY(thread,answer) REFERENCES ws_message(thread,id));
        CREATE INDEX IF NOT EXISTS ws_review_thread ON ws_review(thread,id DESC);
        CREATE UNIQUE INDEX IF NOT EXISTS ws_review_open ON ws_review(thread) WHERE result IS NULL;
        CREATE TABLE IF NOT EXISTS ws_activity(
            id INTEGER PRIMARY KEY, stamp TEXT NOT NULL, verb TEXT NOT NULL, detail TEXT NOT NULL,
            thread INTEGER REFERENCES ws_thread(id), category TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS ws_activity_type ON ws_activity(category,stamp);
        """ + "\n" + UpgradeV4;

    public static object Run(SqliteConnection db, string action, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("需要提供工作区参数。");
        using var tx = db.BeginTransaction(deferred: action is "workspace.snapshot" or "workspace.thread" or "workspace.receipts" or "workspace.summary" or "workspace.directory" or "workspace.cards" or "workspace.portrait" or "workspace.waitingPortrait" or "workspace.handoff");
        var sql=new ModuleDb(db,tx);
        RequireIdentity(sql,args);
        if (action is "workspace.draft" or "workspace.record" or "workspace.suggest" or "workspace.decide")
            RequireWritable(sql,Number(args,"threadId"));
        var work = new Session(db, tx);
        object response = action switch
        {
            "workspace.snapshot" => work.Snapshot(args),
            "workspace.directory" => work.Directory(args),
            "workspace.cards" => work.Cards(args),
            "workspace.portrait" => work.Portrait(args),
            "workspace.waitingPortrait" => WaitingPortrait(sql,args),
            "workspace.recovery" => Recovery(sql,args),
            "workspace.thread" => work.Thread(args),
            "workspace.receipts" => work.DeliveryReceipts(args),
            "workspace.summary" => work.Summary(args),
            "workspace.start" => work.Start(args),
            "workspace.save" => work.Save(args),
            "workspace.draft" => work.Draft(args),
            "workspace.attachDraft" => work.AttachDraft(args),
            "workspace.handoff" => work.Handoff(args),
            "workspace.record" => work.Record(args),
            "workspace.read" => work.Read(args),
            "workspace.suggest" => work.Suggest(args),
            "workspace.decide" => work.Decide(args),
            _ => throw new ArgumentException("不支持的工作区操作。")
        };
        tx.Commit();
        work.Remember?.Invoke();
        return response;
    }

    public static void Seed(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        new Session(db, tx).AddExamples();
        tx.Commit();
    }

    private static string Text(JsonElement args, string key, int max = 120, string fallback = "", bool multiline = false)
    {
        if (!args.TryGetProperty(key, out var element)) return fallback;
        if (element.ValueKind != JsonValueKind.String) throw new ArgumentException($"字段 {key} 需要文本。");
        var value = element.GetString()!;
        if (value.Length > max || value.Any(c => char.IsControl(c) && !(multiline && c is '\r' or '\n' or '\t')))
            throw new ArgumentException($"字段 {key} 超过 {max} 个字符或包含无效字符。");
        return multiline ? value : value.Trim();
    }

    private static int Number(JsonElement args, string key, int fallback = 0)
    {
        if (!args.TryGetProperty(key, out var el) || el.ValueKind == JsonValueKind.Null) return fallback;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n) && n >= 0) return n;
        throw new ArgumentException($"无效的数字参数 {key}。");
    }

    private static bool Flag(JsonElement args, string key, bool fallback = false)
    {
        if (!args.TryGetProperty(key, out var el)) return fallback;
        if (el.ValueKind is JsonValueKind.True or JsonValueKind.False) return el.GetBoolean();
        throw new ArgumentException($"无效的开关 {key}。");
    }

    private static string FieldLabel(string field) => field switch
    {
        "city" => "所在城市", "job" => "职业", "years" => "投资年限",
        _ => throw new ArgumentException("仅支持核对城市、职业、投资年限。")
    };

    // An imported message may be ahead of the computer clock. Keep the same
    // ordering as the transcript, even when an earlier local reply clears a draft.
    internal static void RecordLocal(ModuleDb sql,long thread,long message,bool outgoing,bool clearDraft)
    {
        sql.Exec("""
            UPDATE ws_thread SET last_message=CASE WHEN
                (SELECT stamp FROM ws_message WHERE id=$p1)<(SELECT stamp FROM ws_message WHERE id=last_message)
                THEN last_message ELSE $p1 END,
                unread=CASE WHEN $p2 THEN unread ELSE 1 END, draft=CASE WHEN $p3 THEN '' ELSE draft END
            WHERE id=$p0
            """,thread,message,outgoing,clearDraft);
        if(!outgoing)CountIncoming(sql,thread);
    }

    internal static string AppendReviewed(ModuleDb sql,int thread,string reply,JsonElement proof)
    {
        string draft=Text(proof,"expectedDraft",16000,multiline:true);
        string next=draft==""?reply:draft+"\n"+reply;
        if(next.Length>16000)throw new ArgumentException("追加后草稿超过 16000 字，请缩短建议。");
        if(sql.Exec("""
            UPDATE ws_thread SET draft=$p1 WHERE id=$p0 AND draft=$p2 AND coalesce(last_message,0)=$p3
                AND coalesce((SELECT token FROM as_draft_file WHERE thread=$p0),'')=$p4
            """,thread,next,draft,Number(proof,"lastId"),Text(proof,"expectedFile",32))!=1)
            throw new InvalidOperationException("已有新消息或草稿已变化。请返回会话核对，建议仍保留在助手中。");
        return next;
    }

    internal static void CountIncoming(ModuleDb sql,long thread) =>
        sql.Exec("""
            INSERT INTO as_pref(thread,unread_count) VALUES($p0,1)
            ON CONFLICT(thread) DO UPDATE SET unread_count=unread_count+1
            """,thread);

    private static string Day(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Stamp() => DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    private static InvalidOperationException Changed() => new("资料已变化，请刷新后重新核对。");
    private static InvalidOperationException Missing() => new("找不到该会话，请刷新。");

    static (bool readOnly,bool deleted,long generation) ThreadAccess(ModuleDb sql,int threadId)=>sql.Rows("""
        SELECT a.enabled=0 OR a.binding='' OR a.role<>'assistant',a.transport='deleted',a.generation
        FROM ws_thread t JOIN maintenance_account a ON a.code=t.account WHERE t.id=$p0
        """,r=>(r.GetBoolean(0),r.GetBoolean(1),r.GetInt64(2)),threadId).SingleOrDefault();

    internal static void RequireIdentity(ModuleDb sql,JsonElement args)
    {
        if (!args.TryGetProperty("customerId",out _) || !args.TryGetProperty("threadId",out _)) return;
        if (sql.Id("""
            SELECT 1 FROM ws_thread t JOIN ws_customer c ON t.customer=c.id
            WHERE t.id=$p0 AND t.customer=$p1 AND c.archived=0 AND ($p2='' OR t.account=$p2)
            """,args.Int("threadId"),args.Int("customerId"),args.Text("account",30))==0)
            throw new InvalidOperationException("会话所属客户或账号已变化，请刷新后重新核对。");
    }

    internal static void RequireWritable(ModuleDb sql,int threadId)
    {
        if (ThreadAccess(sql,threadId).readOnly) throw new InvalidOperationException("账号已停用或撤权，仅可查看历史。");
    }

    internal static void CheckReply(ModuleDb data,int threadId,string text,string? account=null)
    {
        static bool ContainsHan(string text)
        {
            foreach(var rune in text.EnumerateRunes())
                if(rune.Value is 0x3007 or (>=0x3400 and <=0x4DBF) or (>=0x4E00 and <=0x9FFF) or
                    (>=0xF900 and <=0xFAFF) or (>=0x20000 and <=0x2FA1F) or (>=0x30000 and <=0x3347F))return true;
            return false;
        }

        if(ContainsHan(text) && data.Id("""
            SELECT block FROM as_auth WHERE account=coalesce($p1,(SELECT account FROM ws_thread WHERE id=$p0))
            """,threadId,account)==1)
            throw new InvalidOperationException("此助理已拦截中文回复。请修改文字或调整授权偏好。");
    }

    private sealed record DraftScope(string Kind,int Target,string Account,int Customer,long Generation)
    {
        public const string Match="kind=$p0 AND target=$p1 AND account=$p2 AND customer=$p3 AND generation=$p4";
        public object[] Values(params object[] more)=>[Kind,Target,Account,Customer,Generation,..more];
        public static DraftScope Check(ModuleDb sql,JsonElement args)
        {
            string account=Text(args,"account",30), kind=Text(args,"role",20,"assistant");
            int target=Number(args,kind=="assistant"?"threadId":"id");
            int customer=Number(args,"customerId");
            long generation=Maintenance.Generation(sql,account);
            if(account=="" || target==0)throw Missing();
            if(kind=="assistant"){
                if(customer==0)throw Missing();
                RequireIdentity(sql,args);
                RequireWritable(sql,target);
            }else if(kind is not ("support" or "vip" or "third") || customer!=0 || sql.Id("""
                SELECT 1 FROM as_room r JOIN maintenance_account a ON r.account=a.code
                WHERE r.id=$p0 AND a.code=$p1 AND a.role=$p2 AND r.generation=a.generation
                    AND a.enabled=1 AND a.binding<>'' AND a.scope='all'
                """,target,account,kind)!=1)throw Missing();
            return new(kind,target,account,customer,generation);
        }
    }

    internal static void SaveConflict(ModuleDb sql,JsonElement args,string text)
    {
        string token=Text(args,"recoveryKey",32);
        if(token==""||text.Length==0)return;
        if(!Guid.TryParseExact(token,"N",out _)||text.Length>16000||text.Contains('\0'))
            throw new ArgumentException("请检查草稿副本。");
        var scope=DraftScope.Check(sql,args);
        if(sql.Exec("""
            INSERT INTO ws_recovered_draft(kind,target,account,customer,generation,token,body,stamp)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,datetime('now','localtime'))
            ON CONFLICT(token) DO UPDATE SET body=excluded.body,stamp=excluded.stamp WHERE
            """+" "+DraftScope.Match,scope.Values(token,text))!=1)throw Changed();
    }

    static object Recovery(ModuleDb sql,JsonElement args)
    {
        string op=Text(args,"op",20,"list");
        var scope=DraftScope.Check(sql,args);
        if(op=="save"){
            if(Text(args,"recoveryKey",32)=="")throw Missing();
            SaveConflict(sql,args,Text(args,"text",16000,multiline:true));
            return new {saved=true};
        }
        const string source=" FROM ws_recovered_draft WHERE "+DraftScope.Match;
        if(op=="count")return new {total=sql.Id("SELECT count(*)"+source,scope.Values())};
        if(op=="list"){
            var rows=sql.Rows("""
                SELECT token,body,stamp,(SELECT filename FROM wa_waiting_copy WHERE recovery=ws_recovered_draft.id)
                """+source+" ORDER BY id DESC LIMIT 10 OFFSET $p5",
                r=>new{token=r.GetString(0),text=r.GetString(1),stamp=r.GetString(2),filename=r.IsDBNull(3)?null:r.GetString(3)},
                scope.Values(Number(args,"offset")));
            return new {rows,total=sql.Id("SELECT count(*)"+source,scope.Values())};
        }
        if(op is not ("discard" or "restore"))throw new ArgumentException("请选择草稿副本操作。");
        string text=Text(args,"text",16000,multiline:true);
        long copy=sql.Id("SELECT id"+source+" AND token=$p5 AND body=$p6",scope.Values(Text(args,"recoveryKey",32),text));
        if(copy==0)throw new InvalidOperationException("草稿副本已有变化，请重新查看。");
        if(op=="restore" && sql.Exec(scope.Kind=="assistant"
            ? "UPDATE ws_thread SET draft=$p1 WHERE id=$p0 AND draft='' AND NOT EXISTS(SELECT 1 FROM as_draft_file WHERE thread=$p0)"
            : "UPDATE as_room SET draft=$p1 WHERE id=$p0 AND draft=''",scope.Target,text)!=1)
            throw new InvalidOperationException("已有文字或附件，请先核对当前草稿。副本仍保留。");
        DraftFile? draftFile=null;
        if(op=="restore" && scope.Kind=="assistant")
        {
            draftFile=sql.Rows("""
                SELECT filename,token FROM wa_waiting_copy WHERE recovery=$p0
                """,r=>new DraftFile(r.GetString(0),r.GetString(1)),copy).SingleOrDefault();
            if(draftFile!=null && sql.Exec("""
                INSERT INTO as_draft_file(thread,filename,attachment,token)
                SELECT $p0,f.filename,f.attachment,f.token FROM wa_waiting_copy f JOIN ws_customer c ON c.phone=f.peer
                WHERE f.recovery=$p1 AND c.id=$p2 AND c.archived=0
                """,scope.Target,copy,scope.Customer)!=1)throw Changed();
        }
        sql.Exec("DELETE FROM ws_recovered_draft WHERE id=$p0",copy);
        return new {op,draftFile};
    }

    // Only a live composer can retry a lost reply. Keep a bounded set of hashes per unlocked
    // connection, never a second copy of message text or a receipt for a rolled-back write.
    private sealed record Receipt(string Hash,int Message);
    private sealed class RecentWrites
    {
        readonly Queue<Guid> order=new();
        public readonly Dictionary<Guid,Receipt> Items=new();
        public void Add(Guid token,Receipt value)
        {
            if(order.Count>=256)Items.Remove(order.Dequeue());
            Items[token]=value;
            order.Enqueue(token);
        }
    }
    private static readonly ConditionalWeakTable<SqliteConnection,RecentWrites> Receipts=new();

    private sealed partial class Session(SqliteConnection db, SqliteTransaction tx)
    {
        public Action? Remember { get; private set; }
        private readonly ModuleDb data = new(db,tx);
        private int RunSql(string sql, params object?[] values) => data.Exec(sql,values);
        private int Int(string sql, params object?[] values) => checked((int)data.Id(sql,values));
        private List<T> Rows<T>(string sql, Func<SqliteDataReader,T> map, params object?[] values) =>
            data.Rows(sql,map,values);

        private void Event(int? thread, string verb, string detail, string type = "message", string? at = null) =>
            RunSql("INSERT INTO ws_activity(stamp,verb,detail,thread,category) VALUES($p0,$p1,$p2,$p3,$p4)",
                at ?? Stamp(), verb, detail, thread, type);

        public object Snapshot(JsonElement args)
        {
            int limit = Math.Clamp(Number(args, "limit", 200), 1, 500);
            int offset = Number(args, "offset");
            int threadId = Number(args, "threadId");
            string query = Text(args, "query", 240);
            string group = Text(args, "group");
            // Select a page of IDs before loading the last message and its review evidence.
            List<string> filters = ["c.archived=0"];
            List<object> values = [];
            void Add(string clause, object value)
            {
                filters.Add(clause.Replace("?", "$p" + values.Count));
                values.Add(value);
            }
            if (threadId > 0) Add("t.id=?", threadId);
            if (query != "") Add("instr(lower(c.name||' '||c.phone||' '||c.group_name||' 助理 '||t.account),lower(?))>0", query);
            if (group != "") Add("c.group_name=?", group);
            if (args.Text("account",30) is { Length: > 0 } account) Add("t.account=?",account);
            var category=args.Text("category");
            if(category is "进群" or "未进群")
                Add((category=="未进群"?"NOT ":"")+"""
                    EXISTS(SELECT 1 FROM ws_member w JOIN ws_group g ON g.id=w.group_id
                        WHERE w.customer=c.id AND w.phone=c.phone AND w.active=1
                        AND g.watched=1 AND g.account='' AND g.generation=?)
                    """,Maintenance.Generation(data,""));
            if(category is "报名" or "开户" or "入金" or "跟票")
                Add("""
                    EXISTS(SELECT 1 FROM ws_entry e WHERE e.customer=c.id AND e.kind=? AND e.removed=0
                        AND (e.kind='跟票' OR e.kind='报名' AND e.status<>'已取消'
                            OR e.kind='开户' AND e.status='已开户'
                            OR e.kind='入金' AND e.status='已核实' AND e.confirmed_minor IS NOT NULL))
                    """,category);
            int listId=args.Int("listId");
            if (listId>0) Add("t.customer IN (SELECT customer FROM crm_member WHERE list=?)",listId);
            if (Flag(args,"draftOnly")) filters.Add("t.id IN(SELECT id FROM ws_thread WHERE draft<>'' UNION SELECT thread FROM as_draft_file)");
            if (Flag(args,"replyOnly")) filters.Add("""
                (SELECT m.outgoing FROM ws_message m INDEXED BY as_order
                    LEFT JOIN wa_delivery d ON d.message=m.id
                    WHERE m.thread=t.id AND (m.outgoing=0 OR coalesce(d.ack,1)>0)
                      AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
                      AND NOT EXISTS(SELECT 1 FROM as_pending p JOIN wa_change ch ON ch.pending=p.id
                          WHERE p.message=m.id AND ch.kind='revoke')
                    ORDER BY m.stamp DESC,m.id DESC LIMIT 1)=0
                """);
            if (Flag(args, "unreadOnly")) filters.Add("t.unread=1");
            if (Flag(args, "pending")) filters.Add("t.id IN(SELECT thread FROM ws_review WHERE result IS NULL)");
            const string from = " FROM ws_thread t JOIN ws_customer c ON c.id=t.customer";
            string where = " WHERE "+string.Join(" AND ",filters);
            bool inboxPage=Flag(args,"inboxPage");
            string take="$p"+values.Count, skip="$p"+(values.Count+1);
            const string order = " ORDER BY coalesce(s.pinned,0) DESC,x.stamp DESC,x.message DESC,x.thread DESC";
            string page = $"SELECT t.id{from} JOIN ws_recency x ON x.thread=t.id LEFT JOIN as_pref s ON s.thread=t.id{where}{order} LIMIT {take} OFFSET {skip}";
            // Use the selective indexes for IDs, drafts, unread and reviews. Other inbox
            // filters can stop as soon as a page is full, even with many matching rows.
            if(filters.Count==1 || inboxPage && threadId==0 && listId==0 && !Flag(args,"draftOnly")
                && !Flag(args,"unreadOnly") && !Flag(args,"pending"))
                page = $"""
                    SELECT id FROM (
                        SELECT * FROM (
                            SELECT t.id,x.stamp,x.message,0 AS pinned FROM ws_recency x INDEXED BY ws_chronology
                            CROSS JOIN ws_thread t ON t.id=x.thread
                            CROSS JOIN ws_customer c ON c.id=t.customer
                            {where} AND t.id NOT IN (SELECT thread FROM as_pref WHERE pinned=1)
                            ORDER BY x.stamp DESC,x.message DESC,x.thread DESC LIMIT ({take}+{skip}))
                        UNION ALL
                        SELECT t.id,x.stamp,x.message,1 FROM as_pref s CROSS JOIN ws_thread t ON t.id=s.thread
                            JOIN ws_recency x ON x.thread=t.id
                            JOIN ws_customer c ON c.id=t.customer {where} AND s.pinned=1
                    ) ORDER BY pinned DESC,stamp DESC,message DESC,id DESC LIMIT {take} OFFSET {skip}
                    """;
            var contacts = Rows($"""
                WITH page AS MATERIALIZED ({page})
                SELECT c.id,t.id,c.version,c.name,c.phone,c.job,c.city,c.years,c.group_name,t.account,c.avatar,
                    substr(x.stamp,12),coalesce(substr(m.body,1,160),''),t.unread,
                    t.draft<>'' OR EXISTS(SELECT 1 FROM as_draft_file WHERE thread=t.id),
                    r.id,r.field,r.suggestion,r.keyword,r.result,substr(a.body,1,240),substr(a.translation,1,240),
                    substr(a.stamp,12),m.outgoing,coalesce(r.decision_version=c.version,0),coalesce(s.pinned,0),coalesce(t.last_message,0),max(coalesce(s.unread_count,0),t.unread),
                    EXISTS(SELECT 1 FROM crm_profile p WHERE p.customer=c.id AND p.avatar_data<>''),
                    coalesce(substr(m.translation,1,160),''),x.stamp,d.phase,d.ack,coalesce(ch.kind,''),coalesce(ch.preserved,0),
                    CASE WHEN r.answer IS NOT NULL THEN (SELECT v.kind FROM as_pending x JOIN wa_change v ON v.pending=x.id
                        WHERE x.message=r.answer AND v.preserved=1) END
                FROM page JOIN ws_thread t ON t.id=page.id JOIN ws_customer c ON c.id=t.customer
                JOIN ws_recency x ON x.thread=t.id
                LEFT JOIN as_pref s ON s.thread=t.id
                LEFT JOIN ws_message m ON m.id=t.last_message AND m.thread=t.id
                LEFT JOIN as_pending p ON p.message=m.id AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
                LEFT JOIN wa_change ch ON ch.pending=p.id
                LEFT JOIN wa_delivery d ON d.message=m.id
                LEFT JOIN ws_review r ON r.id=(SELECT id FROM ws_review WHERE thread=t.id ORDER BY id DESC LIMIT 1)
                LEFT JOIN ws_message a ON a.id=r.answer AND a.thread=t.id
                {order}
                """, r => new
                {
                    id = r.GetInt32(0), threadId = r.GetInt32(1), version = r.GetInt32(2),
                    name = r.GetString(3), phone = r.GetString(4), job = r.GetString(5), city = r.GetString(6),
                    years = r.GetString(7), group = r.GetString(8), account = r.GetString(9),
                    avatar = r.IsDBNull(10) ? (int?)null : r.GetInt32(10),
                    time = r.GetString(11), preview = r.GetString(12), unread = r.GetBoolean(13), hasDraft = r.GetBoolean(14),
                    reviewId = r.IsDBNull(15) ? (int?)null : r.GetInt32(15),
                    field = r.IsDBNull(16) ? null : r.GetString(16), label = r.IsDBNull(16) ? "" : FieldLabel(r.GetString(16)),
                    suggestion = r.IsDBNull(17) ? "" : r.GetString(17), keyword = r.IsDBNull(18) ? "" : r.GetString(18),
                    result = r.IsDBNull(19) ? null : r.GetString(19),
                    answer = r.IsDBNull(20) ? Array.Empty<string>() : new[] { r.GetString(20), r.GetString(21) },
                    evidenceTime = r.IsDBNull(22) ? "" : r.GetString(22), outgoing = !r.IsDBNull(23) && r.GetBoolean(23),
                    canUndo = r.GetBoolean(24), pinned = r.GetBoolean(25), lastId = r.GetInt32(26), unreadMessages = r.GetInt32(27),
                    hasPhoto=r.GetBoolean(28), previewTranslation=r.GetString(29), last=r.GetString(30),
                    change=r.GetString(33), preserved=r.GetBoolean(34), evidenceChange=r.IsDBNull(35)?"":r.GetString(35),
                    delivery=r.IsDBNull(31)?null:DeliveryLabel(r.GetString(31),r.IsDBNull(32)?null:r.GetInt32(32))
                }, [..values, inboxPage?limit+1:limit, offset]);

            if(inboxPage)
            {
                bool more=contacts.Count>limit;
                if(more)contacts.RemoveAt(limit);
                return new {contacts,more};
            }
            int total = filters.Count==1
                ? Int("SELECT (SELECT count(*) FROM ws_thread) - (SELECT count(*) FROM ws_customer c JOIN ws_thread t ON t.customer=c.id WHERE c.archived=1)")
                : Int("SELECT count(*)"+from+where, values.ToArray());
            if(Flag(args,"contactsOnly"))return new {contacts,total};
            var accounts = Rows("SELECT a.code,online,gap_minutes,gap_start,gap_end FROM ws_account a LEFT JOIN maintenance_account m ON m.code=a.code WHERE (a.code='' OR coalesce(m.role,'assistant')='assistant') AND coalesce(m.enabled,1)=1 ORDER BY a.code",
                r => new { name = r.GetString(0) == "" ? "监控号" : "助理 " + r.GetString(0), online = r.GetBoolean(1),
                    gapMinutes = r.GetInt32(2), gapStart = r.GetString(3), gapEnd = r.GetString(4) });
            // A customer source label is not a monitored group.
            var groups=Rows("""
                SELECT coalesce(nullif(alias,''),name) FROM ws_group WHERE account='' AND watched=1
                  AND generation=coalesce((SELECT generation FROM maintenance_account WHERE code=''),0) ORDER BY 1
                """,r=>r.GetString(0));
            var activity = Rows("SELECT substr(stamp,12),verb,detail,coalesce(thread,category) FROM ws_activity ORDER BY id DESC LIMIT 50",
                r => new object[] { r.GetString(0), r.GetString(1), r.GetString(2), r.GetValue(3) });
            var today = DateTime.Today;
            string since = Day(today.AddDays(-14));
            var created = Rows("SELECT created_day,count(*) FROM ws_customer INDEXED BY ws_active_day WHERE archived=0 AND created_day >= $p0 GROUP BY created_day",
                r => (day:r.GetString(0), count:r.GetInt32(1)), since).ToDictionary(x => x.day, x => x.count);
            // The day buckets already include every recent active customer. Count only the older range.
            int customerCount = created.Values.Sum() + Int(
                "SELECT count(*) FROM ws_customer INDEXED BY ws_active_day WHERE archived=0 AND created_day<$p0",since);
            var enriched = Rows("SELECT substr(stamp,1,10),count(*) FROM ws_activity WHERE category='enriched' AND stamp >= $p0 GROUP BY 1",
                r => (day:r.GetString(0), count:r.GetInt32(1)), since).ToDictionary(x => x.day, x => x.count);
            var trend = Enumerable.Range(-14, 15).Select(i => Day(today.AddDays(i))).Select(day =>
                new { day, created = created.GetValueOrDefault(day), enriched = enriched.GetValueOrDefault(day) }).ToArray();
            return new
            {
                contacts, total, accounts, groups, groupCount = groups.Count, activity, trend,
                customerCount, waitingCount = Int("SELECT count(*) FROM as_pending WHERE message IS NULL"),
                directoryOnlyCount = Int("SELECT count(*) "+DirectoryRows),
                // Counts cover the whole inbox, including unlinked chats beyond the first page.
                unreadByAssistant = Rows("""
                    SELECT account,count(*) FROM (
                        SELECT t.account FROM ws_thread t INDEXED BY ws_unread JOIN ws_customer c
                            ON c.id=t.customer WHERE t.unread=1 AND c.archived=0
                        UNION ALL
                        SELECT p.account FROM wa_waiting_unread u JOIN as_pending p ON p.id=u.pending
                            WHERE p.message IS NULL GROUP BY p.account,p.phone
                    ) GROUP BY account
                    """,r=>new {account=r.GetString(0),count=r.GetInt32(1)}),
                unreadCount = Int("""
                    SELECT (SELECT count(*) FROM ws_thread t INDEXED BY ws_unread CROSS JOIN ws_customer c
                        ON c.id=t.customer WHERE t.unread=1 AND c.archived=0)
                    + (SELECT count(*) FROM (SELECT 1 FROM wa_waiting_unread u CROSS JOIN as_pending p ON p.id=u.pending
                        WHERE p.message IS NULL GROUP BY p.account,p.phone))
                    """),
                pendingCount = Int("SELECT count(*) FROM ws_review r CROSS JOIN ws_thread t ON t.id=r.thread CROSS JOIN ws_customer c ON c.id=t.customer WHERE r.result IS NULL AND c.archived=0"),
                factCount = Int("SELECT count(*) FROM as_fact f CROSS JOIN ws_message m ON m.id=f.message CROSS JOIN ws_thread t ON t.id=m.thread CROSS JOIN ws_customer c ON c.id=t.customer WHERE f.result IS NULL AND c.archived=0")
            };
        }

        sealed record ThreadState(string Draft,int LastId);
        ThreadState CurrentThread(int threadId) =>
            Rows("SELECT draft,coalesce(last_message,0) FROM ws_thread t JOIN ws_customer c ON c.id=t.customer WHERE t.id=$p0 AND c.archived=0",
                r => new ThreadState(r.GetString(0),r.GetInt32(1)), threadId)
                .SingleOrDefault() ?? throw Missing();

        DraftFile? FileFor(int threadId) => Rows("SELECT filename,token FROM as_draft_file WHERE thread=$p0",
            r=>new DraftFile(r.GetString(0),r.GetString(1)),threadId).SingleOrDefault();

        // Fetch only the latest related records. No history is inferred from the phone or the group name.
        public object Summary(JsonElement args)
        {
            int id=Int("""
                SELECT c.id FROM ws_thread t JOIN ws_customer c ON t.customer=c.id
                WHERE t.id=$p0 AND c.archived=0
                """,args.Int("threadId"));
            if(id==0) throw Missing();
            return new {
                customerId=id,
                profile=Rows("SELECT phase,rating,owner FROM crm_profile WHERE customer=$p0",
                    r=>new {phase=r.GetString(0),rating=r.GetString(1),owner=r.GetString(2)},id).SingleOrDefault(),
                group=Rows("""
                    SELECT g.id,g.name,m.active,m.stamp FROM ws_member m JOIN ws_group g ON g.id=m.group_id
                    WHERE m.customer=$p0 AND g.generation=$p1 AND g.watched=1
                      AND m.phone=(SELECT phone FROM ws_customer WHERE id=$p0)
                    ORDER BY m.stamp DESC,m.id DESC LIMIT 1
                    """,r=>new {id=r.GetInt32(0),name=r.GetString(1),active=r.GetBoolean(2),stamp=r.GetString(3)},
                    id,Maintenance.Generation(data,"")).SingleOrDefault(),
                entry=Rows("""
                    SELECT id,kind,title,status,day FROM ws_entry WHERE customer=$p0 AND removed=0
                    ORDER BY day DESC,id DESC LIMIT 1
                    """,r=>new {id=r.GetInt32(0),kind=r.GetString(1),title=r.GetString(2),status=r.GetString(3),day=r.GetString(4)},id)
                    .SingleOrDefault(),
                task=Rows("""
                    SELECT id,title,due FROM ws_task WHERE customer=$p0 AND status='待跟进'
                    ORDER BY due='',due,id LIMIT 1
                    """,r=>new {id=r.GetInt32(0),title=r.GetString(1),due=r.GetString(2)},id).SingleOrDefault()
            };
        }

        public object Portrait(JsonElement args) => Rows("""
            SELECT coalesce(p.avatar_data,'') FROM ws_thread t JOIN ws_customer c ON c.id=t.customer
            LEFT JOIN crm_profile p ON p.customer=c.id
            WHERE t.id=$p0 AND t.customer=$p1 AND t.account=$p2 AND c.version=$p3 AND c.archived=0
            """,r=>new{photo=r.GetString(0)},Number(args,"threadId"),Number(args,"customerId"),
                Text(args,"account",30),Number(args,"version")).SingleOrDefault() ?? throw Changed();

        // The file stays in the UI. Compare only exact, normalized numbers with active
        // CRM records. No thread creation, fuzzy matching or independent phone registry.
        public object Cards(JsonElement args)
        {
            var account=Text(args,"account",30);
            if(account=="" || Int("""
                SELECT 1 FROM ws_account a LEFT JOIN maintenance_account m ON m.code=a.code
                WHERE a.code=$p0 AND (m.code IS NULL OR (m.role='assistant' AND m.enabled=1 AND m.binding<>''))
                """,account)==0) throw new InvalidOperationException("请选择已启用的普通助理。");
            if(!args.TryGetProperty("phones",out var phones) || phones.ValueKind!=JsonValueKind.Array ||
                phones.GetArrayLength()>10000 || phones.EnumerateArray().Any(p=>p.ValueKind!=JsonValueKind.String ||
                    !System.Text.RegularExpressions.Regex.IsMatch(p.GetString()!,@"\A\+?[0-9]{6,15}\z")))
                throw new ArgumentException("名片核对仅接受一万条以内的规范号码。");
            return Rows($"""
                SELECT c.phone,c.id,c.version,c.name,coalesce(p.checked_phone,''),coalesce(t.id,0)
                FROM ws_customer c LEFT JOIN crm_profile p ON p.customer=c.id
                LEFT JOIN ws_thread t ON t.customer=c.id AND t.account=$p0
                WHERE c.archived=0 AND c.phone<>'' AND c.phone IN (SELECT value FROM json_each($p1))
                    AND NOT {Maintenance.ExcludedCustomer}
                """,r=>new{phone=r.GetString(0),customerId=r.GetInt32(1),version=r.GetInt32(2),name=r.GetString(3),
                    checkedPhone=r.GetString(4),threadId=r.GetInt32(5),account},account,phones.GetRawText());
        }

        // A row identifies one assistant and one thread. An unlinked private message is not a
        // contact. Only the explicit "new" view can show a profile without a thread for this seat.
        public object Directory(JsonElement args)
        {
            string view=Text(args,"view",20,"contacts"), query=Text(args,"query",240);
            string account=Text(args,"account",30);
            bool history=view is "messages" or "files";
            bool exact=view=="new"&&Flag(args,"exact");
            if (!history && view is not ("contacts" or "drafts" or "copies" or "new")) throw new ArgumentException("请选择查找范围。");
            if (view=="new" && account=="") throw new ArgumentException("请先选择助理账号。");
            string from=view=="new"
                ? " FROM ws_customer c LEFT JOIN ws_thread t ON c.id=t.customer AND t.account=$p0"
                : " FROM ws_thread t JOIN ws_customer c ON c.id=t.customer";
            from+=" LEFT JOIN crm_profile p ON p.customer=c.id LEFT JOIN maintenance_account ma ON ma.code="+(view=="new"?"$p0":"t.account");
            var filters=new List<string>{"c.archived=0"};
            var values=new List<object>();
            string Bind(string value){values.Add(value);return "$p"+(values.Count-1);}
            if(view=="new"){
                Bind(account);
                if(!exact)filters.Add("t.id IS NULL");
            } else {
                filters.Add("t.account<>'' AND coalesce(ma.role,'assistant')='assistant'");
                if(account!="")filters.Add("t.account="+Bind(account));
            }
            if(history){
                from+=" JOIN ws_message m ON m.thread=t.id LEFT JOIN as_meta a ON a.message=m.id LEFT JOIN as_pending src ON src.message=m.id";
                filters.Add("NOT EXISTS(SELECT 1 FROM maintenance_cleared d WHERE d.message=m.id)");
                if(view=="files")filters.Add("a.filename<>'' AND a.attachment IS NOT NULL");
                if(Flag(args,"star"))filters.Add("a.star=1");
                if(Flag(args,"archive"))filters.Add("src.archived=1");
                if(Flag(args,"pin"))filters.Add("a.pin=1");
                switch(Text(args,"direction",10)){
                    case "incoming": filters.Add("m.outgoing=0");break;
                    case "outgoing": filters.Add("m.outgoing=1");break;
                }
                switch(Text(args,"source",10)){
                    case "local": filters.Add("src.message IS NULL");break;
                    case "import": filters.Add("src.message IS NOT NULL");break;
                }
                var start=Text(args,"from",10);
                var end=Text(args,"to",10);
                if(new[]{start,end}.Any(x=>x!=""&&!DateOnly.TryParseExact(x,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))
                    || end!=""&&string.CompareOrdinal(start,end)>0)throw new ArgumentException("请检查日期范围。");
                if(start!="")filters.Add("m.stamp>="+Bind(start));
                if(end!="")filters.Add("m.stamp<="+Bind(end+" 23:59:59"));
            } else if(view=="drafts"){
                from+=" LEFT JOIN as_draft_file f ON f.thread=t.id";
                filters.Add("(t.draft<>'' OR f.thread IS NOT NULL)");
            } else if(view=="copies"){
                from+=" JOIN ws_recovered_draft d ON d.kind='assistant' AND d.target=t.id AND d.customer=c.id AND d.account=t.account AND d.generation=coalesce(ma.generation,0)";
                filters.Add("coalesce(ma.enabled,1)=1 AND coalesce(ma.binding,t.account)<>''");
            }
            const string seats="(SELECT count(*) FROM ws_thread s WHERE s.customer=c.id)";
            if(Flag(args,"shared"))filters.Add(seats+">1");
            if(exact){
                string number=Registry.PhoneKey(query).Replace(".","");
                if(number.StartsWith('+'))number=number[1..];
                if(number.Length is <6 or >15 || !number.All(char.IsAsciiDigit))
                    throw new ArgumentException("请填写含区号的完整号码，支持 6 至 15 位数字。");
                string numbers="("+Bind(number)+","+Bind("+"+number)+")";
                filters.Add("c.phone<>'' AND c.phone IN "+numbers);
                filters.Add("NOT EXISTS(SELECT 1 FROM crm_excluded WHERE phone IN "+numbers+")");
            } else if(query!=""){
                string term="lower("+Bind(query)+")";
                var fields=new List<string>{"c.name","c.phone","p.raw_phone","c.group_name","'#'||c.id"};
                if(!history && view!="new")fields.AddRange(["'助理 '||t.account","ma.nickname"]);
                if(history)fields.AddRange(["m.body","m.translation","a.filename","src.external","src.phone"]);
                if(view=="drafts")fields.AddRange(["t.draft","f.filename"]);
                if(view=="copies")fields.Add("d.body");
                string match=string.Join(" OR ",fields.Select(f=>$"instr(lower({f}),{term})>0"));
                string normalized=string.Concat(query.Where(c=>!" ()-.".Contains(c)));
                if(normalized!=query && normalized.Length>0 && normalized.All(c=>c=='+'||char.IsAsciiDigit(c)))
                    match+=" OR instr(c.phone,"+Bind(normalized)+")>0";
                filters.Add("("+match+")");
            }
            from+=" WHERE "+string.Join(" AND ",filters);
            int total=Int("SELECT count(*)"+from,values.ToArray());
            string detail=history?"m.id,m.stamp,m.outgoing,m.body,m.translation,a.filename,src.archived,src.external":
                view=="copies"?"0,d.stamp,1,d.body,'','',0,cast(d.id AS TEXT)":
                view=="drafts"?"0,'',1,t.draft,'',f.filename,0,''":"0,'',0,'','','',0,''";
            string order=history?"m.stamp DESC,m.id DESC":view=="copies"?"d.stamp DESC,d.id DESC":"c.name COLLATE NOCASE,c.id,t.account";
            var rows=Rows($"""
                SELECT c.id,c.version,c.name,c.phone,coalesce(p.raw_phone,''),coalesce(p.checked_phone,''),c.group_name,c.avatar,
                    coalesce(t.id,0),coalesce(t.account,''),coalesce(ma.enabled=0 OR ma.binding='',0),{seats},
                    coalesce(t.draft<>'',0) OR EXISTS(SELECT 1 FROM as_draft_file WHERE thread=t.id),{detail},
                    coalesce(p.avatar_data<>'',0),coalesce(t.last_message,0),coalesce(t.unread,0),coalesce(ma.generation,0)
                {from} ORDER BY {order} LIMIT 40 OFFSET $p{values.Count}
                """,r=>new{
                    customerId=r.GetInt32(0),version=r.GetInt32(1),name=r.GetString(2),phone=r.GetString(3),rawPhone=r.GetString(4),
                    checkedPhone=r.GetString(5),group=r.GetString(6),avatar=r.IsDBNull(7)?(int?)null:r.GetInt32(7),
                    threadId=r.GetInt32(8),account=view=="new"?account:r.GetString(9),readOnly=r.GetBoolean(10),accounts=r.GetInt32(11),
                    hasDraft=r.GetBoolean(12),messageId=r.GetInt32(13),stamp=r.GetString(14),outgoing=r.GetBoolean(15),
                    text=Snippet(r.GetString(16),query),translation=Snippet(r.GetString(17),query),
                    filename=r.IsDBNull(18)?"":r.GetString(18),archived=!r.IsDBNull(19)&&r.GetBoolean(19),
                    external=r.IsDBNull(20)?"":r.GetString(20),hasPhoto=r.GetBoolean(21),
                    lastId=r.GetInt32(22),unread=r.GetBoolean(23),generation=r.GetInt32(24)
                },[..values,Number(args,"offset")]);
            return new {total,rows};
        }

        static string Snippet(string text,string query)
        {
            if (text.Length<=180) return text;
            int start=Math.Max(0,text.IndexOf(query,StringComparison.OrdinalIgnoreCase)-36);
            return (start>0?"…":"")+text.Substring(start,Math.Min(text.Length-start,180))+(text.Length>start+180?"…":"");
        }

        public object Thread(JsonElement args)
        {
            int threadId = Number(args, "threadId"), before = Number(args, "before");
            var (draft,lastId) = CurrentThread(threadId);
            const string fields = $"""
                SELECT m.id,m.body,m.translation,m.outgoing,m.stamp,coalesce(m.id=r.answer,0),
                    coalesce(a.star,0),coalesce(a.pin,0),coalesce(a.reaction,''),coalesce(a.filename,''),d.phase,d.ack,
                    {QuoteExternal},p.phone,coalesce(ch.kind,''),coalesce(ch.preserved,0),{ReactionFields}
                """;
            const string sql = fields+"\n"+"""
                FROM ws_message m LEFT JOIN as_meta a ON a.message=m.id
                LEFT JOIN as_pending p ON p.message=m.id AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
                LEFT JOIN wa_change ch ON ch.pending=p.id
                LEFT JOIN wa_delivery d ON d.message=m.id
                LEFT JOIN ws_review r ON r.id=(SELECT id FROM ws_review WHERE thread=$p0 ORDER BY id DESC LIMIT 1)
                WHERE m.thread=$p0
                """;
            static object AsMessage(SqliteDataReader r) => new
            {
                id = r.GetInt32(0), text = r.GetString(1), translation = r.GetString(2),
                outgoing = r.GetBoolean(3), time = r.GetString(4)[11..], day = r.GetString(4)[..10],
                evidence = r.GetBoolean(5), star=r.GetBoolean(6), pin=r.GetBoolean(7),
                myReaction=r.GetString(16), peerReaction=r.GetString(17),
                reaction=r.GetString(8), filename=r.GetString(9), change=r.GetString(14), preserved=r.GetBoolean(15),
                canQuote=!r.IsDBNull(12) && r.GetString(9)=="" && DirectClient.ReferenceKey(r.GetString(12),r.GetString(13),r.GetBoolean(3))!=null,
                delivery=r.IsDBNull(10)?null:DeliveryLabel(r.GetString(10),r.IsDBNull(11)?null:r.GetInt32(11))
            };
            // An older page can arrive later within the same second. Use the same
            // last-message tie breaker for the visible order and both paging directions.
            const string cursor = " AND (m.stamp,m.id=$p1,m.id)<(SELECT stamp,id=$p1,id FROM ws_message WHERE id=$p2 AND thread=$p0)";
            int anchor=Number(args,"anchor"),after=Number(args,"after");
            int focus=anchor>0?anchor:after;
            if(focus>0 && (before>0 || anchor>0 && after>0 || Int("""
                SELECT 1 FROM ws_message m WHERE m.thread=$p0 AND m.id=$p1
                AND NOT EXISTS(SELECT 1 FROM maintenance_cleared d WHERE d.message=m.id)
                """,threadId,focus)!=1))throw new ArgumentException("原消息不存在或已清理，请重新查找。");
            var next=focus>0?Rows(sql+cursor.Replace("<",">")+" ORDER BY m.stamp,m.id=$p1,m.id LIMIT 51",AsMessage,threadId,lastId,focus):null;
            bool hasNext=next is {Count:>50};
            if(hasNext)next!.RemoveAt(50);
            if(after>0)return new {messages=next,hasNext};
            int limit=anchor>0?50:100;
            var messages = Rows(sql+(anchor>0?cursor.Replace("<","<="):before>0?cursor:"")+
                " ORDER BY m.stamp DESC,m.id=$p1 DESC,m.id DESC LIMIT "+(limit+1),
                AsMessage, anchor>0?[threadId,lastId,anchor]:before>0 ? [threadId,lastId,before] : [threadId,lastId]);
            bool hasMore = messages.Count > limit;
            if (hasMore) messages.RemoveAt(limit);
            messages.Reverse();
            if(next!=null)messages.AddRange(next);
            var evidence = Rows(fields+"\n"+"""
                FROM ws_review r JOIN ws_message m ON m.thread=r.thread AND m.id IN(r.question,r.answer)
                LEFT JOIN as_meta a ON a.message=m.id
                LEFT JOIN as_pending p ON p.message=m.id AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
                LEFT JOIN wa_change ch ON ch.pending=p.id
                LEFT JOIN wa_delivery d ON d.message=m.id
                WHERE r.id=(SELECT id FROM ws_review WHERE thread=$p0 ORDER BY id DESC LIMIT 1)
                ORDER BY m.id
                """, AsMessage, threadId);
            var (deliveryWarning,pendingReply)=DeliveryStatus(threadId);
            var (readOnly,deleted,generation)=ThreadAccess(data,threadId);
            return new { threadId, messages, anchor, draft, lastId, latestInsert=LatestInsert(threadId), draftFile=FileFor(threadId), hasMore, hasNext, evidence,
                generation,readOnly,deleted,
                deliveryWarning,pendingReply };
        }

        private int OpenThread(int customer, string account)
        {
            Maintenance.RequireAssistant(db,tx,account);
            RunSql("INSERT INTO ws_account(code) VALUES($p0) ON CONFLICT(code) DO NOTHING", account);
            RunSql("INSERT INTO ws_thread(customer,account) VALUES($p0,$p1) ON CONFLICT(customer,account) DO NOTHING", customer, account);
            return Int("SELECT id FROM ws_thread WHERE customer=$p0 AND account=$p1", customer, account);
        }

        public object Start(JsonElement args)
        {
            int id = args.Int("customerId");
            if (Int("SELECT count(*) FROM ws_customer WHERE id=$p0 AND archived=0 AND ($p1=0 OR version=$p1)", id,Number(args,"version"))!=1) throw Changed();
            bool attach=args.TryGetProperty("document",out var file);
            string account=Text(args,"account",30,attach?"":"A");
            // A new recipient and an attachment are one write. Never reuse a thread created since the review.
            if(attach && Int("SELECT 1 FROM ws_thread WHERE customer=$p0 AND account=$p1",id,account)!=0)
                throw new InvalidOperationException("此助理已有该客户的会话，请刷新通讯录并重新核对。");
            int threadId=OpenThread(id,account);
            if(attach)
            {
                RequireWritable(data,threadId);
                var scope=new DraftScope("assistant",threadId,account,id,Maintenance.Generation(data,account));
                CheckHandoff(args,scope,addingFile:true);
                Assistant.AttachDraftFile(data,threadId,file);
            }
            return new {threadId};
        }

        void RequireEditable(int id)
        {
            if (Int("SELECT count(*) FROM crm_profile WHERE customer=$p0 AND locked=1",id)>0)
                throw new InvalidOperationException("客户档案已锁定。请先在客户中心解锁。");
        }

        public object Save(JsonElement args)
        {
            int id = Number(args, "id"), version = Number(args, "version");
            string name = Text(args, "name"), account = Text(args, "account", 30, "A");
            string raw = Text(args, "phone", 40);
            string phone = string.Concat(raw.Where(c => !" ()-.".Contains(c)));
            var digits = phone.AsSpan(phone.StartsWith('+') ? 1 : 0);
            if (name == "" || account == "") throw new ArgumentException("请填写客户姓名和助理。");
            if (raw.Length != 0 && (digits.Length is < 6 or > 15 || digits.ContainsAnyExceptInRange('0','9')))
                throw new ArgumentException("请填写 6 至 15 位号码，可带 + 和区号。");
            if (phone != "" && Int("SELECT EXISTS(SELECT 1 FROM ws_customer WHERE archived=0 AND phone<>'' AND phone=$p0 AND id<>$p1)", phone, id) != 0)
                throw new InvalidOperationException("该号码已有客户档案，请打开已有客户。");
            var city = Text(args, "city");
            var job = Text(args, "job");
            var years = Text(args, "years");
            var group = Text(args, "group");
            if (id==0) throw new InvalidOperationException("请在客户中心或群组监控建档，私聊只能关联已有客户。");
            RequireEditable(id);
            // Preserve the same evidence of deliberate edits as the customer
            // center, including fields cleared while correcting the phone.
            var before=Rows("SELECT name,phone,job,city,years FROM ws_customer WHERE id=$p0",r=>
                new Dictionary<string,string> {["name"]=r.GetString(0),["phone"]=r.GetString(1),
                    ["job"]=r.GetString(2),["city"]=r.GetString(3),["years"]=r.GetString(4)},id).SingleOrDefault() ?? throw Changed();
            bool changedPhone = phone!="" && before["phone"]!=phone;
            if (changedPhone && Maintenance.IsExcluded(data,phone)) throw new InvalidOperationException("此号码已被全局排除。");
            if (RunSql("""
                UPDATE ws_customer SET name=$p0,phone=$p1,job=$p2,city=$p3,years=$p4,group_name=$p5,version=version+1
                WHERE id=$p6 AND version=$p7 AND archived=0
                """, name,phone,job,city,years,group,id,version) != 1) throw Changed();
            ++version;
            RunSql("""
                INSERT INTO crm_profile(customer,raw_phone) VALUES($p0,$p1)
                ON CONFLICT(customer) DO UPDATE SET raw_phone=excluded.raw_phone,
                    checked_phone=CASE WHEN $p2 THEN '' ELSE checked_phone END
                """,id,raw,changedPhone||phone=="");
            var after=new Dictionary<string,string> {["name"]=name,["phone"]=phone,["job"]=job,["city"]=city,["years"]=years};
            var delta=after.Where(p=>p.Value!=before[p.Key]).ToDictionary(p=>p.Key,p=>new[]{before[p.Key],p.Value});
            if(delta.Count>0)RunSql("INSERT INTO crm_history(customer,verb,detail) VALUES($p0,'工作台编辑资料',$p1)",
                id,JsonSerializer.Serialize(delta));
            var threadId = OpenThread(id, account);
            if(changedPhone && Assistant.LinkPending(data,phone)>0)
                version=Int("SELECT version FROM ws_customer WHERE id=$p0",id);
            Event(threadId, "更新客户 · " + name, "助理 " + account);
            return new { id, threadId, version };
        }

        public object Draft(JsonElement args)
        {
            int threadId = Number(args, "threadId");
            if (!args.TryGetProperty("text", out _)) throw new ArgumentException("请提供草稿。");
            string text = Text(args, "text", 16000, multiline:true);
            var draftFile=FileFor(threadId);
            string expected=Text(args,"expectedDraft",16000,multiline:true);
            int pending=Number(args,"pendingReply");
            // A verified phone echo can clear the previous draft during the editor debounce.
            if(pending>0 && draftFile==null && expected!="" && text!=expected && Int("""
                SELECT count(*) FROM wa_delivery d JOIN ws_message m ON m.id=d.message
                WHERE d.id=$p0 AND d.thread=$p1 AND d.phase='sent' AND d.operation GLOB 'device:*:'
                  AND m.thread=$p1 AND m.body=$p2
                """,pending,threadId,expected)==1)expected="";
            if ((draftFile?.token??"")!=args.Text("expectedFile") || RunSql("""
                UPDATE ws_thread SET draft=$p1 WHERE id=$p0 AND draft=$p2
                AND EXISTS(SELECT 1 FROM ws_customer WHERE archived=0 AND id=ws_thread.customer)
                """,threadId,text,expected)!=1)
            {
                SaveConflict(data,args,text);
                return new {draftConflict=true,draft=CurrentThread(threadId).Draft,draftFile};
            }
            return new { threadId };
        }

        public object Read(JsonElement args)
        {
            int threadId = Number(args, "threadId");
            int last=Number(args,"lastId");
            // A delayed live file may leave the chronological last message unchanged.
            int seen=Number(args,"latestInsert");
            if (seen>0 && LatestInsert(threadId)>seen) return new { threadId, stale=true };
            if (RunSql("UPDATE ws_thread SET unread=0 WHERE id=$p0 AND ($p1=0 OR last_message=$p1)", threadId,last) != 1)
                throw new InvalidOperationException("收到新消息，请重新打开会话。");
            RunSql("UPDATE as_pref SET unread_count=0 WHERE thread=$p0",threadId);
            return new { threadId };
        }

        private int Append(int thread, bool outgoing, string text, string translation, string stamp)
        {
            int id = Int("""
                INSERT INTO ws_message(thread,outgoing,body,translation,stamp)
                VALUES($p0,$p1,$p2,$p3,$p4) RETURNING id
                """, thread,outgoing,text,translation,stamp);
            RecordLocal(data,thread,id,outgoing,clearDraft:outgoing);
            return id;
        }

        // Each explicit copy, attachment export and manual confirmation uses a fresh snapshot.
        // A successful export alone never clears the draft or creates a message.
        string CheckHandoff(JsonElement args,bool addingFile=false) => CheckHandoff(args,DraftScope.Check(data,args),addingFile);

        string CheckHandoff(JsonElement args,DraftScope scope,bool addingFile=false)
        {
            var phone=Text(args,"phone",80);
            string draft=Text(args,"expectedDraft",16000,multiline:true);
            string token=Text(args,"expectedFile",32);
            if(phone=="" || Maintenance.IsExcluded(data,phone))
                throw new InvalidOperationException("请先核对客户号码。无号码或已排除的客户不能带出草稿。");
            if(scope.Kind!="assistant" || scope.Generation!=Number(args,"generation") ||
                Int("""
                    SELECT 1 FROM ws_thread t JOIN ws_customer c ON c.id=t.customer
                    LEFT JOIN as_draft_file f ON f.thread=t.id
                    WHERE t.id=$p0 AND c.version=$p1 AND c.phone=$p2 AND t.unread=0
                        AND coalesce(t.last_message,0)=$p3 AND t.draft=$p4 AND coalesce(f.token,'')=$p5
                    """,scope.Target,Number(args,"version"),phone,Number(args,"lastId"),draft,token)!=1)
                throw new InvalidOperationException("客户、账号、消息或草稿已变化，请回到最新会话重新核对。");
            var text=draft.Trim();
            if(!addingFile && text=="" && token=="")throw new ArgumentException("请先填写回复或添加附件。");
            CheckReply(data,scope.Target,text);
            return text;
        }

        public object AttachDraft(JsonElement args)
        {
            CheckHandoff(args,addingFile:true);
            if(Text(args,"expectedFile",32)!="")throw new InvalidOperationException("请先核对并移除现有草稿附件。");
            int threadId=Number(args,"threadId");
            Assistant.AttachDraftFile(data,threadId,args);
            return new {draftFile=FileFor(threadId)};
        }

        public object Handoff(JsonElement args)
        {
            var text=CheckHandoff(args);
            if(!Flag(args,"attachment"))return new {text};
            return Rows("SELECT filename,attachment FROM as_draft_file WHERE thread=$p0 AND token=$p1",
                r=>new {filename=r.GetString(0),data=(byte[])r[1]},Number(args,"threadId"),Text(args,"expectedFile",32))
                .SingleOrDefault() ?? throw Changed();
        }

        public object Record(JsonElement args)
        {
            int threadId = Number(args, "threadId");
            string text = Text(args, "text", 16000, multiline:true).Trim();
            bool outgoing = Flag(args, "outgoing", true);
            bool manual=Flag(args,"manual");
            var expectedFile=args.Text("expectedFile");
            if (text.Length==0 && (!outgoing || expectedFile=="")) throw new ArgumentException("请填写消息内容。");
            var thread = Rows("SELECT c.name,t.draft FROM ws_thread t JOIN ws_customer c ON c.id=t.customer WHERE t.id=$p0 AND c.archived=0",
                r => new {name=r.GetString(0),draft=r.GetString(1)}, threadId).SingleOrDefault() ?? throw Missing();
            var draftFile=outgoing?FileFor(threadId):null;
            Action<int>? remember=null;
            string operation=Text(args,"operation",32);
            if(operation!=""){
                if(!Guid.TryParseExact(operation,"N",out var token))throw new ArgumentException("请重新核对这次保存操作。");
                var recent=Receipts.GetOrCreateValue(db);
                string hash=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
                    threadId,customerId=Number(args,"customerId"),account=Text(args,"account",30),text,outgoing,expectedFile,
                    expectedDraft=Text(args,"expectedDraft",16000,multiline:true),manual,
                    phone=Text(args,"phone",80),version=Number(args,"version"),generation=Number(args,"generation"),lastId=Number(args,"lastId")
                })));
                if(recent.Items.TryGetValue(token,out var previous)){
                    if(previous.Hash!=hash || Int("SELECT 1 FROM ws_message WHERE id=$p0 AND thread=$p1",previous.Message,threadId)!=1)
                        throw new InvalidOperationException("保存内容已变化，请核对记录。");
                    return new {id=previous.Message,threadId,repeated=true,thread.draft,draftFile};
                }
                remember=message=>recent.Add(token,new Receipt(hash,message));
            }
            if (outgoing && (thread.draft!=Text(args,"expectedDraft",16000,multiline:true) ||
                (draftFile?.token??"")!=expectedFile))
            {
                SaveConflict(data,args,Text(args,"expectedDraft",16000,multiline:true));
                return new {draftConflict=true,thread.draft,draftFile};
            }
            if(manual){
                if(!outgoing || text!=CheckHandoff(args))throw Changed();
            } else if(outgoing)CheckReply(data,threadId,text);
            if (text.Length==0) text="[附件] "+draftFile!.filename;
            // Match the precision of online receipts so a local reply in the same minute stays last.
            int id=Append(threadId,outgoing,text,"",DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture));
            if(remember!=null) Remember=()=>remember(id);
            if (draftFile!=null) Assistant.CommitDraftFile(data,threadId,id);
            Event(threadId, thread.name + " · 本地会话记录", manual ? $"人工核对回复 #{id}，无平台回执" :
                outgoing ? "记下回复，未发送" : "录入来信");
            return new { id, threadId };
        }

        public object Suggest(JsonElement args)
        {
            int threadId = Number(args, "threadId"), messageId = Number(args, "messageId");
            string field = Text(args, "field"), label = FieldLabel(field);
            string suggestion = Text(args, "suggestion");
            if (suggestion.Length == 0) throw new ArgumentException("请填写待核对的内容。");
            if (Int($"""
                SELECT 1 FROM ws_message m JOIN ws_thread t ON t.id=m.thread JOIN ws_customer c ON c.id=t.customer
                WHERE m.thread=$p0 AND m.id=$p1 AND m.outgoing=0 AND c.archived=0 AND {AvailableEvidence}
                AND ($p2 IS NULL OR m.body=$p2)
                """,threadId,messageId,args.TryGetProperty("expectedText",out var text)?text.GetString():null)!=1)
                throw new ArgumentException("请选择本次会话的来信作为证据。消息有变化时请重新选择。");
            if (Int("SELECT count(*) FROM ws_review WHERE thread=$p0 AND result IS NULL", threadId) != 0)
                throw new InvalidOperationException("请先处理本次会话中待核对的建议。");
            int reviewId = Int("""
                INSERT INTO ws_review(thread,field,suggestion,keyword,answer)
                VALUES($p0,$p1,$p2,'',$p3) RETURNING id
                """, threadId,field,suggestion,messageId);
            Event(threadId, label+"待核对", suggestion);
            return new { threadId, reviewId };
        }

        public object Decide(JsonElement args)
        {
            int threadId = Number(args, "threadId"), reviewId = Number(args, "reviewId"), version = Number(args, "version");
            string result = Text(args, "result");
            if (result is not ("accept" or "keep" or "undo")) throw new ArgumentException("请选择核对操作。");
            var item = Rows($"""
                SELECT r.field,r.suggestion,r.result,r.decision_version,r.original,c.id,c.name,c.city,c.job,c.years,
                    EXISTS(SELECT 1 FROM ws_message m LEFT JOIN as_pending p ON p.message=m.id
                        WHERE m.id IN (r.question,r.answer) AND (m.thread<>t.id OR p.account<>t.account
                            OR p.phone<>c.phone OR p.outgoing<>m.outgoing OR NOT ({AvailableEvidence})))
                FROM ws_review r JOIN ws_thread t ON t.id=r.thread JOIN ws_customer c ON c.id=t.customer
                WHERE r.id=$p0 AND t.id=$p1 AND c.version=$p2 AND c.archived=0 AND
                    r.id=(SELECT id FROM ws_review WHERE thread=t.id ORDER BY id DESC LIMIT 1)
                """, r => new {
                    field=r.GetString(0), suggestion=r.GetString(1), result=r.IsDBNull(2)?null:r.GetString(2),
                    decidedAt=r.IsDBNull(3)?0:r.GetInt32(3), original=r.IsDBNull(4)?"":r.GetString(4),
                    customer=r.GetInt32(5), name=r.GetString(6), current=r.GetString(r.GetOrdinal(r.GetString(0))),
                    changed=r.GetBoolean(10)
                }, reviewId,threadId,version).SingleOrDefault() ?? throw Changed();
            RequireEditable(item.customer);
            string label = FieldLabel(item.field);
            bool undo = result == "undo";
            if (undo ? item.result == null || item.decidedAt != version : item.result != null) throw Changed();
            if (result=="accept" && item.changed)
                throw new InvalidOperationException("原问答或来源已变化，请保留原资料并回到会话核实。");

            // Increment even for keep/undo so replaying a stale decision cannot revive a dismissed suggestion.
            var next = undo ? item.original : result == "accept" ? item.suggestion : item.current;
            if (RunSql($"UPDATE ws_customer SET {item.field}=$p0,version=version+1 WHERE id=$p1 AND version=$p2",
                next,item.customer,version) != 1) throw Changed();
            RunSql("UPDATE ws_review SET result=$p1,decision_version=$p2,original=$p3 WHERE id=$p0",
                reviewId,undo?null:result,undo?null:version+1,undo?null:item.current);
            string verb = undo ? "撤销核对" : result == "accept" ? "确认更新" : "保留原值";
            Event(threadId, item.name+" · "+verb, label+" · "+item.current+" → "+next,
                result=="accept" && next!=item.current ? "enriched" : "message");
            return new { threadId, reviewId, version = version+1, result = undo ? null : result };
        }

        // Demo data lives only for the lifetime of the separate in-memory connection.
        public void AddExamples()
        {
            if (new SqliteConnectionStringBuilder(db.ConnectionString).DataSource != ":memory:" ||
                Int("SELECT count(*) FROM ws_customer") > 0)
                throw new InvalidOperationException("请在独立的空白体验库中加载示例。");
            string day = Day(DateTime.Today);
            RunSql("INSERT INTO ws_account(code,online) VALUES('',1),('A',1),('B',1),('C',1)");
            RunSql("UPDATE ws_account SET gap_minutes=12,gap_start='09:58',gap_end='10:10' WHERE code='B'");
            const string mumbai = "孟买交流 02", delhi = "新德里交流 01", bangalore = "班加罗尔 03";
            var people = new (string name,string account,string group,string job,string city,string years,string time,
                string q,string qt,string a,string at,string field,string value,string keyword)[]
            {
                ("Riya Shah","B",mumbai,"设计师","新德里","3 年","09:31",
                    "Which city do you live in now?","你现在住在哪个城市？","I moved to Mumbai last month.","我上个月搬到了孟买。","city","孟买","Mumbai"),
                ("Vikram Rao","A",delhi,"分析师","新德里","5 年","09:20",
                    "Are you still working as an analyst?","你现在还在做分析师吗？","I’m a product manager now.","我现在是产品经理。","job","产品经理","product manager"),
                ("Neha Singh","B",mumbai,"会计师","孟买","2 年","09:18",
                    "How long have you been investing?","你投资多久了？","3 saal","3 年。","years","3 年","3 saal"),
                ("Aarav Patel","A",bangalore,"插画师","班加罗尔","1 年","09:12",
                    "Did you see the notes?","你看到笔记了吗？","I’ll review them after work.","下班后我会看。","","",""),
                ("Diya Gupta","C",delhi,"教师","新德里","4 年","09:05",
                    "Let’s catch up after lunch.","午饭后我们聊一下吧。","Does 2 pm work for you?","下午两点方便吗？","","",""),
                ("Karan Das","B",bangalore,"建筑师","班加罗尔","5 年","08:58",
                    "Can you join us on Friday?","周五能来吗？","Let me check my calendar.","我看一下日程。","","",""),
                ("Dev Verma","C",mumbai,"工程师","孟买","1 年","08:47",
                    "I sent the file this morning.","我今天上午发了文件。","Got it, thank you!","收到了，谢谢！","","","")
            };
            var threads = new int[people.Length];
            for (int i=0; i<people.Length; i++)
            {
                var p = people[i];
                int customer = Int("""
                    INSERT INTO ws_customer(name,phone,job,city,years,group_name,avatar,created_day)
                    VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7) RETURNING id
                    """, p.name, "+1202555010"+i,p.job,p.city,p.years,p.group,i,day);
                threads[i] = OpenThread(customer,p.account);
            }
            // Historical examples are real rows: each point opens the corresponding list or evidence.
            int[] daily=[1,2,2,3,2,4,4,2,3,5,5,4,5,6];
            int number=people.Length;
            for(int i=0;i<daily.Length;i++)
            {
                var date=Day(DateTime.Today.AddDays(i-daily.Length));
                for(int j=0;j<daily[i];j++)
                {
                    var name=$"示例客户 {++number:D2}";
                    var city=j%2==0?"新德里":"孟买";
                    var customer=Int("""
                        INSERT INTO ws_customer(name,phone,job,city,years,group_name,created_day)
                        VALUES($p0,$p1,'',$p2,'',$p3,$p4) RETURNING id
                        """,name,$"+120255501{number:D2}",city,j%2==0?delhi:mumbai,date);
                    var thread=OpenThread(customer,j%2==0?"A":"B");
                    if(j<daily[i]/2)
                    {
                        var question=Append(thread,true,"你现在住在哪个城市？","",date+" 08:10");
                        var answer=Append(thread,false,"我住在"+city+"。","",date+" 08:11");
                        RunSql("""
                            INSERT INTO ws_review(thread,field,suggestion,keyword,question,answer,original,result,decision_version)
                            VALUES($p0,'city',$p1,$p1,$p2,$p3,'','accept',1)
                            """,thread,city,question,answer);
                        Event(thread,name+" · 确认更新","城市 · 未登记 → "+city,"enriched",date+" 08:12");
                        RunSql("UPDATE ws_thread SET unread=0 WHERE id=$p0; UPDATE as_pref SET unread_count=0 WHERE thread=$p0",thread);
                    }
                    else Append(thread,true,"欢迎参加本周的交流会。","",date+" 08:30");
                }
            }
            for (int i=people.Length-1; i>=0; i--)
            {
                int thread = threads[i];
                var p = people[i];
                if (i == 2)
                {
                    int q=Append(thread,true,"What do you do?","你的工作是什么？",day+" 09:10");
                    int a=Append(thread,false,"I'm an accountant.","我是会计师。",day+" 09:11");
                    RunSql("""
                        INSERT INTO ws_review(thread,field,suggestion,keyword,question,answer,original,result,decision_version)
                        VALUES($p0,'job','会计师','accountant',$p1,$p2,'','accept',1)
                        """,thread,q,a);
                }
                if (i == 0)
                {
                    Append(thread,false,"Hi, good morning!","早上好！",day+" 09:27");
                    Append(thread,true,"Good morning, Riya!","早上好，Riya！",day+" 09:28");
                }
                string asked = DateTime.ParseExact(p.time, "HH:mm", CultureInfo.InvariantCulture)
                    .AddMinutes(-1).ToString("HH:mm", CultureInfo.InvariantCulture);
                int question = Append(thread,true,p.q,p.qt,day+" "+asked);
                int answer = Append(thread,false,p.a,p.at,day+" "+p.time);
                if (p.field != "")
                    RunSql("""
                        INSERT INTO ws_review(thread,field,suggestion,keyword,question,answer)
                        VALUES($p0,$p1,$p2,$p3,$p4,$p5)
                        """, thread,p.field,p.value,p.keyword,question,answer);
                if (i is not (1 or 2 or 4)) RunSql("UPDATE ws_thread SET unread=0 WHERE id=$p0; UPDATE as_pref SET unread_count=0 WHERE thread=$p0",thread);
            }
            Event(threads[3],"Aarav Patel 加入群组",bangalore,"group",day+" 09:12");
            Event(threads[0],"Riya Shah 提到搬家","新德里 → 孟买","message",day+" 09:31");
            Event(threads[2],"补录 Neha Singh 的职业","会计师 · 来自助理 B 的对话","enriched",day+" 09:42");
            Event(null,"新建 7 份客户档案","今日示例名单","operation",day+" 10:08");
            Event(null,"助理 B 恢复连接","09:58 至 10:10 的记录待补回","connection",day+" 10:10");

        }
    }
}
