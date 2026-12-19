using System.Globalization;
using System.Text.Json;

namespace Nexus;

public static partial class Assistant
{
    // Only captured WhatsApp events count. A draft, local note or read flag is
    // not evidence of a reply. Use the original pending ID across CRM linkage.
    static object ReplyQueue(ModuleDb sql,JsonElement args)
    {
        if(!args.TryGetProperty("bindings",out var bindings) || bindings.ValueKind!=JsonValueKind.Array)
            throw new ArgumentException("请先核对助理登录账号。");
        var scope=bindings.EnumerateArray().Select(b=>new {
            account=b.Text("account",30),generation=b.Int("generation",-1),owner=b.Text("owner",24),
            peer=b.Text("peer",24),knownOnly=b.Flag("knownOnly")
        }).DistinctBy(b=>(b.account,b.generation,b.owner)).ToArray();
        var now=DateTime.Now;
        string StampAt(DateTime value)=>value.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
        var account=args.Text("account",30);
        var phone=args.Text("phone",24);
        int anchor=args.Int("lastPendingId");
        if(anchor!=0 && (account=="" || phone==""))throw new ArgumentException("请重新选择待回复会话。");

        // Use the recency and message order indexes for linked chats, and only
        // the waiting index for unlinked chats. No message bodies cross the pipe.
        var items=sql.Rows($"""
            WITH allowed AS MATERIALIZED (
                SELECT m.code account,m.generation,i.phone owner,j.value->>'peer' peer,j.value->>'knownOnly' knownOnly
                FROM json_each($p0) j
                JOIN maintenance_account m ON m.code=j.value->>'account' AND m.generation=j.value->>'generation'
                JOIN wa_identity i ON i.account=m.code AND i.generation=m.generation AND i.phone=j.value->>'owner'
                JOIN as_auth h ON h.account=m.code AND h.archive=1
                WHERE m.enabled=1 AND m.scope='all' AND m.role='assistant' AND m.binding<>'' AND m.transport<>'deleted'
                    AND ($p3='' OR m.code=$p3)
                    AND NOT EXISTS(SELECT 1 FROM auto_feed f WHERE f.account=m.code AND f.generation=m.generation AND f.paused=1)
            ), events AS (
                SELECT p.id,p.account,p.phone,p.stamp,p.outgoing,t.id thread,d.ack
                FROM ws_recency x INDEXED BY ws_chronology
                CROSS JOIN ws_thread t ON t.id=x.thread
                CROSS JOIN ws_message m INDEXED BY as_order ON m.thread=t.id AND m.stamp>=$p1
                CROSS JOIN as_pending p ON p.message=m.id AND p.account=t.account
                LEFT JOIN wa_delivery d ON d.message=m.id
                WHERE x.stamp>=$p1 AND t.account IN (SELECT account FROM allowed)
                    AND p.external GLOB 'wa:*' AND ($p4='' OR p.phone=$p4)
                    AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
                UNION ALL
                SELECT p.id,p.account,p.phone,p.stamp,p.outgoing,0,d.ack
                FROM as_pending p INDEXED BY as_waiting LEFT JOIN wa_pending_ack d ON d.pending=p.id
                WHERE p.message IS NULL AND p.stamp>=$p1 AND p.account IN (SELECT account FROM allowed)
                    AND p.external GLOB 'wa:*' AND ($p4='' OR p.phone=$p4)
            ), ordered AS (
                SELECT e.*,sum(outgoing AND coalesce(ack,1)>0) OVER recent replies,
                    first_value(CASE WHEN outgoing THEN ack END) OVER recent latestAck
                FROM events e WHERE stamp<=$p2
                  AND NOT EXISTS(SELECT 1 FROM wa_change ch WHERE ch.pending=e.id AND ch.kind='revoke')
                WINDOW recent AS (PARTITION BY account,phone ORDER BY stamp DESC,id DESC ROWS UNBOUNDED PRECEDING)
            ), waiting AS (
                SELECT account,phone,max(thread) thread,min(stamp) since,max(id) anchor,count(*) messages,max(latestAck) latestAck
                FROM ordered WHERE replies=0 AND outgoing=0 GROUP BY account,phone
            )
            SELECT w.account,a.generation,w.phone,w.thread,coalesce(c.name,''),w.anchor,w.messages,w.since,
                CASE WHEN w.latestAck=0 OR EXISTS(
                    SELECT 1 FROM wa_delivery d INDEXED BY wa_delivery_pending
                    WHERE d.thread=w.thread AND d.peer=w.phone AND d.account=w.account AND d.phase IN ('sending','unknown')
                      AND d.digest NOT GLOB 'change:*'
                ) OR EXISTS(
                    SELECT 1 FROM wa_waiting_delivery d WHERE d.account=w.account AND d.generation=a.generation
                    AND d.peer=w.phone AND d.phase IN ('sending','unknown')
                ) THEN 'unconfirmed' WHEN w.latestAck=-1 THEN 'failed' ELSE '' END
            FROM waiting w JOIN allowed a ON a.account=w.account
            LEFT JOIN ws_thread t ON t.id=w.thread AND t.account=w.account
            LEFT JOIN ws_customer c ON c.id=t.customer AND c.phone=w.phone
            WHERE length(w.phone) BETWEEN 8 AND 16 AND w.phone GLOB '+[1-9]*'
                AND substr(w.phone,2) NOT GLOB '*[^0-9]*' AND w.phone<>a.owner
                AND (a.peer='' OR w.phone=a.peer) AND (NOT a.knownOnly OR w.thread<>0)
                AND ($p5=0 OR w.anchor=$p5) AND (
                (w.thread<>0 AND {EligiblePhone}) OR (w.thread=0 AND
                    NOT EXISTS(SELECT 1 FROM crm_excluded WHERE phone IN (w.phone,substr(w.phone,2))) AND
                    NOT EXISTS(SELECT 1 FROM ws_customer WHERE phone IN (w.phone,substr(w.phone,2))) AND
                    NOT EXISTS(SELECT 1 FROM as_pending p WHERE p.message IS NOT NULL AND p.phone IN (w.phone,substr(w.phone,2)))))
            ORDER BY w.since,w.account,w.phone
            """,r=>new {
                account=r.GetString(0),generation=r.GetInt64(1),phone=r.GetString(2),threadId=r.GetInt32(3),
                name=r.GetString(4),lastPendingId=r.GetInt32(5),messages=r.GetInt32(6),delivery=r.GetString(8),
                minutes=Math.Max(0,(int)(now-DateTime.Parse(r.GetString(7),CultureInfo.InvariantCulture)).TotalMinutes)
            },JsonSerializer.Serialize(scope),StampAt(now.AddHours(-24)),StampAt(now.AddMinutes(5)),anchor!=0?account:"",phone,anchor);
        // Filtering the dialog must not change the totals on other account cards.
        var selected=account==""?items:items.Where(x=>x.account==account).ToList();
        int offset=Math.Max(0,args.Int("offset"));
        return new {
            total=selected.Count,
            counts=items.GroupBy(x=>x.account).Select(g=>new {account=g.Key,count=g.Count(),minutes=g.First().minutes}),
            rows=selected.Skip(offset).Take(anchor!=0?1:args.Flag("details")?30:0)
        };
    }
}
