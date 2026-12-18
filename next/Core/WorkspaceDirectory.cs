namespace Nexus;

public static partial class Workspace
{
    // The v12 sync table also stores per-chat keys (including WAHA routes and
    // media). Keep device directory entries in a disjoint namespace so clearing
    // a transport's download progress never strands a draft or a delivery.
    internal const string IsDirectory = "phone GLOB 'directory:+*' AND full_at=0";
    internal const string DirectorySource = $"""
        (SELECT account,generation,phone AS key,substr(phone,11) AS phone,edge,newest
           FROM wa_sync WHERE {IsDirectory})
        """;
    internal const string DirectoryCursor = "w.edge='device:directory'";
    internal const string DirectoryRows = $"""
        FROM {DirectorySource} w JOIN maintenance_account m ON m.code=w.account AND m.generation=w.generation
        WHERE {DirectoryCursor} AND NOT EXISTS (
            SELECT 1 FROM as_pending p INDEXED BY as_waiting
            WHERE p.phone=w.phone AND p.account=w.account AND p.message IS NULL)
        """;

    internal static bool HasDirectory(ModuleDb sql,string account,string phone) =>
        sql.Id($"SELECT 1 {DirectoryRows} AND w.account=$p0 AND w.key='directory:'||$p1",account,phone)==1;

    internal static bool SavePrivateDirectory(ModuleDb sql,string account,long generation,
        IReadOnlyList<(string Phone,long At)> chats)
    {
        // The device job has checked its current connection and grant in this transaction.
        // Check the persisted binding too, including the sender's own phone.
        var me=sql.Scalar("""
            SELECT i.phone FROM maintenance_account m JOIN wa_identity i ON i.account=m.code AND i.generation=m.generation
            JOIN as_auth a ON a.account=m.code AND a.archive=1
            WHERE m.code=$p0 AND m.generation=$p1 AND m.transport='device' AND m.role='assistant'
              AND m.enabled=1 AND m.scope='all' AND m.binding<>''
            """,account,generation) as string;
        if(string.IsNullOrEmpty(me))return false;
        var before=sql.Id("SELECT total_changes()");
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach(var (phone,at) in chats)
        {
            if(phone==me || phone.Length is <8 or >16 || phone[0]!='+' || phone[1]=='0' ||
                !phone[1..].All(char.IsAsciiDigit) || Maintenance.IsExcluded(sql,phone))continue;
            long stamp=at>0 && at<=now+300 ? at : 0;
            int customer=Assistant.Customer(sql,phone);
            if(customer!=0)
            {
                AttachDirectory(sql,account,generation,phone,customer,stamp);
                continue;
            }
            if(!Assistant.UnmatchedNumber(sql,phone))continue;
            sql.Exec("""
                INSERT INTO wa_sync(account,generation,phone,edge,newest,full_at)
                SELECT $p0,$p1,'directory:'||$p2,'device:directory',$p3,0 WHERE NOT EXISTS(
                    SELECT 1 FROM as_pending INDEXED BY as_waiting WHERE account=$p0 AND phone=$p2 AND message IS NULL)
                ON CONFLICT(account,generation,phone) DO UPDATE SET newest=excluded.newest
                WHERE wa_sync.edge='device:directory' AND wa_sync.newest<excluded.newest
                """,account,generation,phone,stamp);
        }
        return sql.Id("SELECT total_changes()")!=before;
    }

    static void AttachDirectory(ModuleDb sql,string account,long generation,string phone,int customer,long at)
    {
        sql.Exec("INSERT OR IGNORE INTO ws_thread(customer,account) VALUES($p0,$p1)",customer,account);
        long id=sql.Id("SELECT id FROM ws_thread WHERE customer=$p0 AND account=$p1",customer,account);
        if(HasDirectory(sql,account,phone))LinkWaiting(sql,account,phone,id);
        if(at<=0)return;
        if(sql.Exec("""
            UPDATE ws_recency SET stamp=datetime($p1,'unixepoch','localtime')
            WHERE thread=$p0 AND message=0 AND stamp<datetime($p1,'unixepoch','localtime')
            """,id,at)>0)
            sql.Exec("""
                INSERT INTO wa_sync(account,generation,phone,edge,newest,full_at)
                VALUES($p0,$p1,'directory:'||$p2,'device:thread:'||$p3,$p4,0)
                ON CONFLICT(account,generation,phone) DO UPDATE SET newest=excluded.newest
                WHERE wa_sync.edge=excluded.edge AND wa_sync.newest<excluded.newest
                """,account,generation,phone,id,at);
    }

    // Called by the same CRM writes as pending message linkage, even for a chat
    // with only an unsent draft. Pending messages take their normal linkage path.
    internal static void LinkPrivateDirectory(ModuleDb sql,string phone,string account)
    {
        if(phone.Length==0 || phone[0]!='+')return;
        var chats=sql.Rows($"""
            SELECT w.account,w.newest,w.generation FROM maintenance_account m
            CROSS JOIN {DirectorySource} w ON w.account=m.code AND w.generation=m.generation AND w.key='directory:'||$p0
            JOIN as_auth a ON a.account=m.code AND a.archive=1
            WHERE {DirectoryCursor} AND ($p1='' OR m.code=$p1) AND m.role='assistant'
              AND m.enabled=1 AND m.scope='all' AND m.binding<>''
              AND NOT EXISTS(SELECT 1 FROM as_pending INDEXED BY as_waiting
                WHERE phone=$p0 AND account=w.account AND message IS NULL)
            """,r=>(Account:r.GetString(0),At:r.GetInt64(1),Generation:r.GetInt64(2)),phone,account);
        if(chats.Count==0)return;
        int customer=Assistant.Customer(sql,phone);
        if(customer==0)return;
        foreach(var chat in chats)AttachDirectory(sql,chat.Account,chat.Generation,phone,customer,chat.At);
    }

    internal static void RelinkDirectory(ModuleDb sql,string account)
    {
        foreach(var phone in sql.Rows($"""
            SELECT w.phone FROM {DirectorySource} w JOIN ws_customer c ON c.phone=w.phone AND c.archived=0 AND c.phone<>''
            WHERE {DirectoryCursor} AND w.account=$p0
            """,r=>r.GetString(0),account))LinkPrivateDirectory(sql,phone,account);
    }

    // Hand an already-open empty chat over only to the same authorized owner.
    internal static long DirectoryThread(ModuleDb sql,string account,string phone,long generation) =>
        sql.Id($"""
            SELECT t.id FROM {DirectorySource} w JOIN maintenance_account m ON m.code=w.account AND m.generation=w.generation
            JOIN ws_customer c ON c.phone=w.phone JOIN ws_thread t ON t.customer=c.id AND t.account=w.account
            WHERE w.account=$p0 AND w.key='directory:'||$p1 AND w.generation=$p2
              AND w.edge='device:thread:'||t.id AND {Assistant.EligiblePhone}
            """,account,phone,generation);
}
