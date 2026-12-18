namespace Nexus;

public static partial class Automation
{
    sealed partial class Store
    {
        // Compute only on request. Reduce the archive to one row per original conversation
        // before joining customer records. The combined row counts a shared customer once.
        public object Filing()
        {
            var rows=sql.Rows($"""
                WITH accounts AS (
                    SELECT w.code,coalesce(m.nickname,'') nickname,coalesce(h.archive,0) archive,
                        CASE WHEN m.binding='' THEN '已撤权'
                             WHEN m.enabled=0 THEN '已停用'
                             WHEN m.scope='none' THEN '接收已暂停'
                             WHEN f.generation<>m.generation THEN '本地接收需重新授权'
                             WHEN f.paused=1 THEN '本地接收已暂停'
                             ELSE '' END blocked,coalesce(m.generation,0) generation,coalesce(m.transport,'device') transport
                    FROM ws_account w LEFT JOIN maintenance_account m ON m.code=w.code
                    LEFT JOIN auto_feed f ON f.account=w.code LEFT JOIN as_auth h ON h.account=w.code
                    WHERE w.code<>'' AND coalesce(m.role,'assistant')='assistant' AND m.transport IS NOT 'deleted'
                ), jobs AS (
                    SELECT b.account,count(*) batches,sum(b.state='失败') failed,max(b.stamp) latest,
                        sum(b.digest GLOB 'wa:*') wa
                    FROM auto_batch b JOIN accounts a ON a.code=b.account AND a.generation=b.generation
                    GROUP BY b.account
                ), chats AS (
                    SELECT p.account,p.phone,count(*) messages,sum(p.message IS NULL) waiting,
                        sum(p.archived) archived,min(p.stamp) first,max(p.stamp) last
                    FROM as_pending p
                    WHERE p.account IN (SELECT code FROM accounts)
                    GROUP BY p.account,p.phone
                    HAVING NOT EXISTS(SELECT 1 FROM crm_excluded WHERE phone IN {Maintenance.ExclusionKeys("p.phone")})
                ), matched AS (
                    SELECT h.*,c.id customer FROM chats h
                    LEFT JOIN ws_customer c ON c.archived=0 AND c.phone=h.phone AND EXISTS(
                        SELECT 1 FROM as_pending p JOIN ws_message m ON m.id=p.message
                        JOIN ws_thread t ON t.id=m.thread AND t.account=p.account
                        WHERE p.account=h.account AND p.phone=h.phone AND t.customer=c.id)
                ), levels(combined) AS (VALUES(0),(1)), counts AS (
                    SELECT iif(combined,'',account) owner,count(*) conversations,sum(messages) messages,
                        sum(waiting) waiting,sum(archived) archived,min(first) first,max(last) last,
                        count(DISTINCT customer) customers
                    FROM matched CROSS JOIN levels GROUP BY owner
                ), decisions AS (
                    SELECT iif(combined,'',p.account) owner,h.customer,f.field,
                        max(f.result IS 'accept') adopted,sum(f.result IS NULL) review,sum(f.result IS 'keep') kept
                    FROM as_fact f JOIN as_pending p ON p.message=f.message
                    JOIN matched h ON h.account=p.account AND h.phone=p.phone
                    JOIN ws_message m ON m.id=p.message JOIN ws_thread t
                        ON t.id=m.thread AND t.account=p.account AND t.customer=h.customer
                    CROSS JOIN levels
                    WHERE p.outgoing=0 AND m.outgoing=0
                    GROUP BY owner,h.customer,f.field
                ), outcomes AS (
                    SELECT owner,count(DISTINCT customer) FILTER(WHERE adopted) filed,sum(adopted) fields,
                        sum(review) review,sum(kept) kept FROM decisions GROUP BY owner
                )
                SELECT a.code,a.nickname,a.archive,a.blocked,coalesce(c.conversations,0),coalesce(c.messages,0),coalesce(c.waiting,0),
                    coalesce(c.archived,0),coalesce(c.first,''),coalesce(c.last,''),
                    coalesce(c.customers,0),coalesce(f.filed,0),coalesce(f.fields,0),coalesce(f.review,0),coalesce(f.kept,0),
                    a.generation,a.transport,coalesce(j.batches,0),coalesce(j.failed,0),coalesce(j.latest,''),coalesce(j.wa,0),
                    coalesce(w.stamp,'')
                FROM (SELECT * FROM accounts UNION ALL SELECT '','',0,'',0,'') a
                LEFT JOIN counts c ON c.owner=a.code LEFT JOIN outcomes f ON f.owner=a.code
                LEFT JOIN jobs j ON j.account=a.code
                LEFT JOIN wa_identity w ON w.account=a.code AND w.generation=a.generation
                ORDER BY a.code
                """,r=>new {
                    account=r.GetString(0),nickname=r.GetString(1),archive=r.GetBoolean(2),blocked=r.GetString(3),
                    conversations=r.GetInt64(4),messages=r.GetInt64(5),waiting=r.GetInt64(6),archived=r.GetInt64(7),
                    first=r.GetString(8),last=r.GetString(9),customers=r.GetInt64(10),filed=r.GetInt64(11),fields=r.GetInt64(12),
                    review=r.GetInt64(13),kept=r.GetInt64(14),generation=r.GetInt64(15),transport=r.GetString(16),
                    batches=r.GetInt64(17),failed=r.GetInt64(18),latest=r.GetString(19),wa=r.GetInt64(20),identityStamp=r.GetString(21)
                });
            return new {totals=rows[0],rows=rows.Skip(1)};
        }
    }
}
