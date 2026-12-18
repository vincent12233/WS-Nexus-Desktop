using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static class Desk
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS desk_options(id INTEGER PRIMARY KEY, options TEXT NOT NULL, revision INTEGER NOT NULL);
        INSERT OR IGNORE INTO desk_options VALUES(1,'{}',0);
        CREATE INDEX IF NOT EXISTS ws_review_pending ON ws_review(result,thread);
        CREATE INDEX IF NOT EXISTS ws_unread ON ws_thread(customer) WHERE unread=1;
        CREATE INDEX IF NOT EXISTS ws_draft ON ws_thread(customer) WHERE draft<>'';
        CREATE INDEX IF NOT EXISTS ws_active ON ws_customer(archived,id);
        CREATE INDEX IF NOT EXISTS ws_account_threads ON ws_thread(account,customer);
        CREATE INDEX IF NOT EXISTS ws_active_group ON ws_customer(group_name) WHERE archived=0;
        CREATE INDEX IF NOT EXISTS ws_active_day ON ws_customer(created_day) WHERE archived=0;
        CREATE INDEX IF NOT EXISTS ws_hot ON crm_profile(customer) WHERE hot=1;
        CREATE INDEX IF NOT EXISTS ws_enriched ON ws_activity(stamp) WHERE category='enriched';
        CREATE INDEX IF NOT EXISTS ws_alerts ON ws_group_event(notice,stamp);
        CREATE INDEX IF NOT EXISTS auto_failure ON auto_batch(id) WHERE state='失败';
        CREATE INDEX IF NOT EXISTS ws_visit_time ON ws_visit(stamp);
        """;

    public static object Run(SqliteConnection db,string action,JsonElement args) => Run(db,action,args,0);

    internal static object Run(SqliteConnection db,string action,JsonElement args,int sweepRevision,string? modelAccount=null)
    {
        var sql=new ModuleDb(db);
        return action switch
        {
            "desk.people" => People(sql,args),
            "desk.avatar" => new {
                customer=sql.Rows("""
                    SELECT c.id,c.name,nullif(p.avatar_data,'') FROM ws_customer c
                    LEFT JOIN crm_profile p ON p.customer=c.id WHERE c.id=$p0 AND c.archived=0
                    """, r=>new {id=r.GetInt32(0),name=r.GetString(1),avatarData=r.IsDBNull(2)?null:r.GetString(2)},
                    args.Int("id")).SingleOrDefault()
            },
            "desk.popout" => new {
                open=args.Flag("open"), dark=args.Flag("dark"), berry=args.Flag("berry"),
                customer=args.Int("id")>0 ? People(sql,args).SingleOrDefault() : null
            },
            "desk.options" => sql.Rows("SELECT options,revision FROM desk_options WHERE id=1",
                r=>new { options=JsonSerializer.Deserialize<JsonElement>(r.GetString(0)), revision=r.GetInt64(1) }).Single(),
            "desk.save" => Save(sql,args),
            "desk.version" => new { version=sql.Id("PRAGMA data_version"),sweepRevision,modelAccount,
                changes=args.Flag("export") ? sql.Id("SELECT total_changes()") : 0 },
            "desk.reviews" => Reviews(sql,args),
            "desk.alerts" => Alerts(sql),
            "desk.notices" => new {rows=Notices(sql,args.Int("offset"))},
            _ => throw new ArgumentException("没有这项操作。")
        };
    }

    static object Save(ModuleDb sql, JsonElement args)
    {
        var options=args.GetProperty("options");
        var value=options.GetRawText();
        if (options.ValueKind!=JsonValueKind.Object || value.Length>360000)
            throw new ArgumentException("请检查工作区设置和头像大小。");
        var revision=args.Int("revision");
        if (sql.Exec("UPDATE desk_options SET options=$p0,revision=revision+1 WHERE id=1 AND revision=$p1", value,revision)!=1)
            throw new InvalidOperationException("另一窗口已更新设置。本次未覆盖，请关闭设置等候同步，再重新核对。");
        return new { revision=revision+1 };
    }

    static IEnumerable<object> People(ModuleDb sql,JsonElement args)
    {
        var query=args.Text("query");
        int id=args.Int("id");
        string filter="";
        if (id>0) filter=" AND c.id=$p0";
        else if (query.Length>0) filter=" AND "+Customers.Search(query);
        // The rowid order already gives newest first. Avoid a second lookup via ws_active per candidate.
        return sql.Rows($"""
            SELECT c.id,c.name,c.phone,coalesce(p.phase,''),c.group_name,
                {Workspace.LatestThread},
                coalesce(p.owner,''),c.job,c.city,c.years,coalesce(p.rating,''),coalesce(p.note,'')
            FROM ws_customer c NOT INDEXED LEFT JOIN crm_profile p ON p.customer=c.id
            WHERE c.archived=0 {filter} ORDER BY c.id DESC LIMIT 40
            """,r=>new {
                id=r.GetInt32(0),name=r.GetString(1),phone=r.GetString(2),phase=r.GetString(3),
                group=r.GetString(4),threadId=r.IsDBNull(5)?(int?)null:r.GetInt32(5),
                owner=r.GetString(6),job=r.GetString(7),city=r.GetString(8),years=r.GetString(9),
                rating=r.GetString(10),note=r.GetString(11)
            },id>0 ? [id] : query.Length>0 ? [query] : []);
    }

    static object Reviews(ModuleDb sql,JsonElement args)
    {
        string from="""
             FROM ws_review r JOIN ws_thread t ON t.id=r.thread JOIN ws_customer c ON c.id=t.customer
             JOIN ws_message m ON m.id=r.answer LEFT JOIN ws_message q ON q.id=r.question
             WHERE c.archived=0 AND r.result IS
            """+(args.Flag("history") ? " NOT NULL" : " NULL");
        var query=args.Text("query");
        if(query!="") from+=" AND instr(lower(c.name||' '||c.phone||' '||r.suggestion||' '||m.body),lower($p0))>0";
        object[] values=query==""?[]:[query];
        long total=sql.Id("SELECT count(*) "+from,values);
        var rows=sql.Rows("""
            SELECT r.id,t.id,c.id,c.name,t.account,r.field,r.suggestion,coalesce(r.result,''),
                coalesce(q.body,''),m.body,m.stamp,coalesce(r.original,CASE r.field WHEN 'city' THEN c.city WHEN 'job' THEN c.job ELSE c.years END)
            """+" "+from+" ORDER BY r.id DESC LIMIT 40 OFFSET "+Math.Max(0,args.Int("offset")),r=>new {
                id=r.GetInt32(0),threadId=r.GetInt32(1),customerId=r.GetInt32(2),name=r.GetString(3),account=r.GetString(4),
                field=r.GetString(5),suggestion=r.GetString(6),result=r.GetString(7),question=r.GetString(8),
                answer=r.GetString(9),stamp=r.GetString(10),original=r.GetString(11)
            },values);
        return new {total,rows};
    }

    static object Alerts(ModuleDb sql)
    {
        const string open=" FROM ws_task t LEFT JOIN ws_customer c ON c.id=t.customer WHERE t.status='待跟进' AND coalesce(c.archived,0)=0";
        return new {
            origin=sql.Scalar("SELECT origin FROM maintenance_state WHERE id=1"),
            windowsCloseToTray=sql.Id("SELECT coalesce(json_extract(options,'$.windowsCloseToTray'),1) FROM desk_options WHERE id=1")==1,
            tray=sql.Id("SELECT json_extract(options,'$.tray') FROM desk_options WHERE id=1")==1,
            notifications=sql.Id("SELECT json_extract(options,'$.notifications') FROM desk_options WHERE id=1")==1,
            dueDay=sql.Scalar("""
                SELECT date('now','localtime') FROM desk_options WHERE id=1
                AND coalesce(json_extract(options,'$.deferDue'),0)<=$p0
                """,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            chats=sql.Rows("""
                SELECT t.id,t.account FROM ws_thread t INDEXED BY ws_unread
                CROSS JOIN ws_customer c ON c.id=t.customer CROSS JOIN ws_recency x ON x.thread=t.id
                WHERE t.unread=1 AND c.archived=0 ORDER BY x.stamp DESC,x.message DESC,x.thread DESC LIMIT 30
                """,
                r=>new {threadId=r.GetInt32(0),account=r.GetString(1)}),
            due=sql.Id("SELECT count(*)"+open+" AND due<>'' AND due<=date('now','localtime')"),
            overdue=sql.Id("SELECT count(*)"+open+" AND due<>'' AND due<date('now','localtime')"),
            tasks=sql.Id("SELECT count(*)"+open),
            days=sql.Rows("SELECT due,count(*)"+open+" AND due BETWEEN date('now','localtime') AND date('now','localtime','+6 days') GROUP BY due",
                r=>new {day=r.GetString(0),count=r.GetInt32(1)}),
            visits=sql.Rows("""
                SELECT substr(v.stamp,1,10),count(*) FROM ws_visit v INDEXED BY ws_visit_time CROSS JOIN ws_customer c ON c.id=v.customer
                WHERE c.archived=0 AND v.stamp>=date('now','localtime','-6 days') AND v.stamp<date('now','localtime','+1 day') GROUP BY 1
                """,
                r=>new {day=r.GetString(0),count=r.GetInt32(1)}),
            hot=sql.Id("SELECT count(*) FROM crm_profile p INDEXED BY ws_hot CROSS JOIN ws_customer c ON c.id=p.customer WHERE p.hot=1 AND c.archived=0"),
            memberships=sql.Id("SELECT count(*) FROM ws_member m CROSS JOIN ws_customer c ON c.id=m.customer JOIN ws_group g ON g.id=m.group_id WHERE m.active=1 AND c.archived=0 AND g.watched=1 AND g.generation=coalesce((SELECT generation FROM maintenance_account WHERE code=''),0)"),
            waiting=sql.Id("SELECT count(*) FROM as_pending WHERE message IS NULL"),
            notices=sql.Id("SELECT count(*) "+NoticeSource),
            saved=sql.Id("SELECT count(*) FROM as_pending"),
            analyzed=sql.Id("SELECT count(*) FROM as_request WHERE status IN ('待核对','已核对','已拒绝')"),
            processed=sql.Id("SELECT count(*) FROM as_fact WHERE result IS NOT NULL"),
            latest=sql.Rows("""
                SELECT b.stamp,b.account,b.received,b.applied,b.pending,b.skipped,b.reason
                FROM auto_batch b LEFT JOIN maintenance_account m ON m.code=b.account
                WHERE b.state='已处理' AND b.generation=coalesce(m.generation,0)
                ORDER BY b.id DESC LIMIT 1
                """, r=>new {stamp=r.GetString(0),account=r.GetString(1),received=r.GetInt32(2),applied=r.GetInt32(3),
                    pending=r.GetInt32(4),skipped=r.GetInt32(5),reason=r.GetString(6)}).FirstOrDefault(),
            failed=Automation.Failures(sql),
            backup=sql.Id("SELECT last FROM maintenance_state WHERE id=1"),
            events=Notices(sql,0)
        };
    }

    const string NoticeSource="""
        FROM ws_group_event e JOIN ws_group g ON g.id=e.group_id
        LEFT JOIN maintenance_account a ON a.code=g.account
        WHERE e.notice=1 AND g.watched=1 AND g.generation=coalesce(a.generation,0) AND coalesce(a.enabled,1)=1
        """;

    static object Notices(ModuleDb sql,int offset) =>
        sql.Rows("SELECT e.id,g.id,g.name,e.stamp,e.name,e.kind "+NoticeSource+" ORDER BY e.stamp DESC,e.id DESC LIMIT 30 OFFSET $p0",
            r=>new {eventId=r.GetInt32(0),groupId=r.GetInt32(1),group=r.GetString(2),stamp=r.GetString(3),
                name=r.GetString(4),kind=r.GetString(5)},Math.Max(0,offset));
}
