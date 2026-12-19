using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Nexus;

public static partial class Workspace
{
    // Never keep a copy of the payload in the outbox. A request still marked sending
    // after a crash is treated like an unknown outcome, never a replay instruction.
    internal const string DeliverySchema = """
        CREATE TABLE IF NOT EXISTS wa_delivery(
            id INTEGER PRIMARY KEY, operation TEXT UNIQUE, thread INTEGER NOT NULL REFERENCES ws_thread(id) ON DELETE CASCADE,
            account TEXT NOT NULL, peer TEXT NOT NULL, digest TEXT, phase TEXT NOT NULL,
            stamp TEXT NOT NULL DEFAULT(datetime('now','localtime')),
            message INTEGER UNIQUE REFERENCES ws_message(id) ON DELETE CASCADE, ack INTEGER);
        CREATE UNIQUE INDEX IF NOT EXISTS wa_delivery_pending ON wa_delivery(account,peer,digest)
            WHERE phase IN ('sending','unknown');
        CREATE INDEX IF NOT EXISTS wa_delivery_thread ON wa_delivery(thread,id DESC);
        """;

    internal const string PendingDeliverySchema = """
        CREATE TABLE IF NOT EXISTS wa_pending_ack(
            pending INTEGER PRIMARY KEY REFERENCES as_pending(id) ON DELETE CASCADE,
            ack INTEGER NOT NULL CHECK(ack BETWEEN -1 AND 4));
        """;

    internal static string DeliveryLabel(string phase,int? ack) => ack switch {
        SeatOnline.MemberReceived=>"已有成员收到", SeatOnline.MemberRead=>"已有成员已读",
        -1=>"平台报告失败", 0=>"等待平台确认", 1=>"服务器已接收",
        2=>"已送达", 3=>"已读", 4=>"已播放", _=>phase=="sent"?"已提交 · 待回执":"已同步 · 无回执"
    };

    // A stale server ACK cannot undo a failure. Actual delivery/read receipts take precedence over both.
    internal static int? MergeAck(int? prior,int? next)
    {
        if(prior==null || next==null)return prior??next;
        int best=Math.Max(prior.Value,next.Value);
        return best<2 && (prior==-1 || next==-1)?-1:best;
    }

    internal static int UpdateAck(ModuleDb sql,string account,string phone,string external,int? ack)
    {
        if(ack is not (>= -1 and <=4))return 0;
        const string advance="""
            DO UPDATE SET ack=excluded.ack WHERE ack IS NULL OR (excluded.ack>=2 AND excluded.ack>ack)
                OR (excluded.ack=1 AND ack=0) OR (excluded.ack=-1 AND ack IN (0,1))
            """;
        int changed=sql.Exec($"""
            INSERT INTO wa_delivery(thread,account,peer,phase,message,ack)
            SELECT m.thread,p.account,p.phone,'observed',m.id,$p3
            FROM as_pending p JOIN ws_message m ON m.id=p.message
            WHERE p.account=$p0 AND p.phone=$p1 AND p.external=$p2 AND p.outgoing=1 AND m.outgoing=1
            ON CONFLICT(message) {advance};
            INSERT INTO wa_pending_ack(pending,ack)
            SELECT id,$p3 FROM as_pending
            WHERE account=$p0 AND phone=$p1 AND external=$p2 AND outgoing=1 AND message IS NULL
            ON CONFLICT(pending) {advance};
            """,account,phone,external,ack);
        if(ack>0 && DirectClient.ReferenceKey(external,phone,true) is { } key && Guid.TryParseExact(key,"N",out _))
            changed+=ConfirmEcho(sql,account,phone,external,key)+ConfirmWaitingEcho(sql,account,phone,external,key);
        return changed;
    }

    static string Digest(string text,byte[]? bytes)=>Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new {Text=text,media=bytes==null?null:SHA256.HashData(bytes)})));

    // A linked phone can report a delivery after the request lost its connection.
    // Require the exact device ID, owner and payload. Repeated text alone proves nothing.
    static int ConfirmEcho(ModuleDb sql,string account,string phone,string external,string key)
    {
        var row=sql.Rows("""
            SELECT d.operation,d.digest,m.thread,m.id,m.body,f.attachment
            FROM wa_delivery d INDEXED BY wa_delivery_pending
            JOIN ws_thread t ON t.id=d.thread AND t.account=d.account
            JOIN maintenance_account a ON a.code=t.account
            JOIN as_pending p ON p.account=d.account AND p.phone=d.peer AND p.external=$p2 AND p.outgoing=1
            JOIN ws_message m ON m.id=p.message AND m.thread=t.id AND m.outgoing=1
            JOIN wa_delivery r ON r.message=m.id AND r.phase='observed' AND r.ack BETWEEN 1 AND 4
            LEFT JOIN as_meta f ON f.message=m.id
            WHERE d.account=$p0 AND d.peer=$p1 AND d.phase IN ('sending','unknown')
              AND d.operation GLOB 'device:'||a.generation||':'||t.customer||':'||$p3||':*'
              AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
            """,r=>new{op=r.GetString(0),digest=r.GetString(1),thread=r.GetInt32(2),id=r.GetInt64(3),
                text=r.GetString(4),file=r.IsDBNull(5)?null:(byte[])r[5]},account,phone,external,key).SingleOrDefault();
        if(row==null)return 0;
        var text=row.file!=null && row.text=="[附件]"?"":row.text;
        if(Digest(text,row.file)!=row.digest)return 0;
        Adopt(sql,row.op,row.id);
        ClearDraft(sql,row.thread,text,row.op[(row.op.LastIndexOf(':')+1)..]);
        sql.Log("核实在线回复","已通过手机回显和平台回执确认上次发送",row.thread);
        return 1;
    }

    // Capture, receipts and replies must agree on the same legacy aliases in both directions.
    internal const string ExternalIds = """
        SELECT x.external FROM candidate c CROSS JOIN as_pending x
        WHERE x.account=c.owner AND x.phone=c.peer AND x.external IN (
            c.token,'wa:true_'||c.jid,'true_'||c.jid,'true_'||c.longJid,
            'wa:false_'||c.jid,'false_'||c.jid,'false_'||c.longJid)
        """;

    // Preserve existing evidence without using a removed or superseded original for a new decision.
    internal const string AvailableEvidence = """
        NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
        AND NOT EXISTS(SELECT 1 FROM as_pending p JOIN wa_change ch ON ch.pending=p.id
            WHERE p.message=m.id AND (ch.kind='revoke' OR ch.preserved=1))
        """;

    // Only a positive receipt can link a plain import to the platform. A later conflicting
    // import invalidates that link, including between preview and confirmation.
    internal const string QuoteExternal = $"""
        CASE WHEN EXISTS(SELECT 1 FROM wa_change WHERE pending=p.id AND (kind='revoke' OR preserved=1)) THEN NULL
        WHEN p.external GLOB 'wa:*' THEN p.external
        WHEN p.outgoing=1 AND m.outgoing=1 AND d.thread=m.thread AND d.account=p.account
            AND d.peer=p.phone AND d.phase='observed' AND d.ack BETWEEN 1 AND 4 THEN (
            WITH prefixes(short,long) AS (
                SELECT 'true_'||substr(p.phone,2)||'@c.us_','true_'||substr(p.phone,2)||'@s.whatsapp.net_'),
            raw(token) AS (SELECT CASE
                WHEN instr(p.external,short)=1 THEN substr(p.external,length(short)+1)
                WHEN instr(p.external,long)=1 THEN substr(p.external,length(long)+1)
                ELSE p.external END FROM prefixes),
            candidate(owner,peer,token,jid,longJid) AS (
                SELECT p.account,p.phone,token,substr(p.phone,2)||'@c.us_'||token,
                    substr(p.phone,2)||'@s.whatsapp.net_'||token FROM raw)
            SELECT 'wa:true_'||jid FROM candidate
            WHERE (SELECT count(*)=1 AND max(external)=p.external FROM ({ExternalIds}))
        ) END
        """;

    internal sealed record Quote(string Id,bool Outgoing,string Text);
    internal sealed record Outbound(int ThreadId,string Account,long Generation,string Phone,string Text,
        string Filename,byte[]? Bytes,string Operation,string Name,int CustomerId,string Draft,string FileToken,
        Quote? ReplyTo,string? UnconfirmedAt=null,string? RepeatAt=null)
    {
        internal bool MatchesRecipient(ModuleDb sql)=>ThreadId==0?
            WaitingRecipient(sql,Account,Phone,Generation,Bytes!=null):sql.Id("""
            SELECT 1 FROM ws_thread t JOIN ws_customer c ON t.customer=c.id
            JOIN maintenance_account m ON m.code=t.account AND m.generation=$p4
            JOIN as_auth a ON a.account=m.code AND a.archive=1 AND ($p5=0 OR a.media=1)
            WHERE t.id=$p0 AND t.customer=$p1 AND t.account=$p2 AND c.phone=$p3 AND c.archived=0
            """,ThreadId,CustomerId,Account,Phone,Generation,Bytes!=null)==1;
        public object Preview(string sender)=>new {ThreadId,Account,Generation,Phone,sender,Text,Filename,Operation,Name,UnconfirmedAt,RepeatAt,size=Bytes?.Length??0,
            quote=ReplyTo==null || UnconfirmedAt!=null?null:new {ReplyTo.Text,ReplyTo.Outgoing}};
        public override string ToString()=>"单条回复";
    }

    // Look up captured outgoing messages only. A local note or an incoming
    // message with the same text must never count as an online reply.
    sealed record RecentReply(long Id,string Stamp,bool Pending);
    static RecentReply? FindRepeat(ModuleDb sql,Outbound item)
    {
        var now=DateTime.Now;
        string Stamp(DateTime value)=>value.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
        // Match the actual bytes, even if the attachment was renamed. Keep
        // the comparison inside SQLite and out of the preview and logs.
        return sql.Rows(item.ThreadId==0?"""
            SELECT p.id,p.stamp,coalesce(d.ack,1)=0 pendingAck
            FROM as_pending p INDEXED BY as_waiting
            LEFT JOIN wa_pending_ack d ON d.pending=p.id
            LEFT JOIN wa_waiting_media f ON f.pending=p.id
            WHERE p.account=$p0 AND p.phone=$p1 AND p.message IS NULL AND p.outgoing=1
              AND p.stamp BETWEEN $p2 AND $p3 AND p.external GLOB 'wa:*'
              AND coalesce(d.ack,1)>=0 AND trim(p.body,char(9,10,13,32))=$p4 AND f.attachment IS $p5
              AND NOT EXISTS(SELECT 1 FROM wa_change WHERE pending=p.id AND (kind='revoke' OR preserved=1))
            ORDER BY pendingAck DESC,p.stamp DESC,p.id DESC LIMIT 1
            """:$"""
            SELECT p.id,m.stamp,coalesce(d.ack,1)=0 pendingAck
            FROM ws_message m INDEXED BY as_order CROSS JOIN as_pending p ON p.message=m.id
            LEFT JOIN wa_delivery d ON d.message=m.id
            LEFT JOIN as_meta f ON f.message=m.id
            WHERE m.thread=$p6 AND m.outgoing=1 AND p.account=$p0 AND p.phone=$p1 AND p.outgoing=1
              AND m.stamp BETWEEN $p2 AND $p3 AND p.external GLOB 'wa:*'
              AND coalesce(d.ack,1)>=0 AND trim(m.body,char(9,10,13,32))=$p4 AND f.attachment IS $p5
              AND {AvailableEvidence}
            ORDER BY pendingAck DESC,m.stamp DESC,p.id DESC LIMIT 1
            """,r=>new RecentReply(r.GetInt64(0),r.GetString(1),r.GetBoolean(2)),
            item.Account,item.Phone,Stamp(now.AddMinutes(-5)),Stamp(now.AddMinutes(5)),
            item.Text==""?"[附件]":item.Text,item.Bytes,item.ThreadId).SingleOrDefault();
    }

    sealed record Approval(string Operation,string Fingerprint,long Expires);
    static readonly ConditionalWeakTable<SqliteConnection,Approval> Approvals=new();

    internal static Outbound PrepareSend(SqliteConnection db,JsonElement args,bool begin=false,bool resolve=false)
    {
        Approvals.TryGetValue(db,out var approval);
        Approvals.Remove(db);
        if(begin && (!args.Flag("confirm") || approval==null || approval.Expires<Environment.TickCount64 ||
                     args.Text("operation",32)!=approval.Operation))
            throw new InvalidOperationException("发送确认已失效，请重新核对。");
        using var tx=db.BeginTransaction(deferred:!begin);
        var sql=new ModuleDb(db,tx);
        var operation=begin?approval!.Operation:Guid.NewGuid().ToString("N");
        bool waiting=args.Flag("waiting");
        var item=waiting?CheckWaiting(sql,args,operation):new Session(db,tx).CheckSend(args,operation);
        var digest=Digest(item.Text,item.Bytes);
        var prior=sql.Rows(waiting?"""
            SELECT operation,0,stamp FROM wa_waiting_delivery
            WHERE account=$p0 AND peer=$p1 AND digest=$p2 AND phase IN ('sending','unknown') AND generation=$p3
            """:"""
            SELECT operation,thread,stamp FROM wa_delivery
            WHERE account=$p0 AND peer=$p1 AND digest=$p2 AND phase IN ('sending','unknown')
            """,r=>new {key=r.GetString(0),thread=r.GetInt32(1),stamp=r.GetString(2)},item.Account,item.Phone,digest,item.Generation).SingleOrDefault();
        if(prior!=null)
        {
            if(prior.thread!=item.ThreadId || !(begin?resolve:args.Flag("allowReview")))
                throw new InvalidOperationException("这条消息正在发送或结果未确认，已阻止重复发送。请到手机核对。");
            item=item with {UnconfirmedAt=prior.stamp};
        }
        else if(item.Bytes!=null && item.Text.Length>1024)
            throw new InvalidOperationException("附件说明最多 1024 个字符，请缩短草稿后重新核对。");
        // Unknown submissions are resolved separately and never authorize a resend.
        var repeat=prior==null?FindRepeat(sql,item):null;
        if(repeat?.Pending==true)
            throw new InvalidOperationException("相同内容仍在等待平台确认，请先核对手机，暂不重复发送。");
        if(repeat!=null)item=item with {RepeatAt=repeat.Stamp};
        // Edits and revocations preserve the message ID. Bind the review to
        // the exact state of the current message, ignoring older backfills.
        var headChange=sql.Scalar(waiting?"""
            SELECT kind||changed_at FROM wa_change WHERE pending=$p0
            """:"""
            SELECT ch.kind||ch.changed_at FROM as_pending p JOIN wa_change ch ON ch.pending=p.id WHERE p.message=$p0
            """,waiting?WaitingHead(sql,item.Account,item.Phone):Number(args,"lastId"));
        var fingerprint=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
            item.ThreadId,item.CustomerId,item.Name,item.Account,item.Generation,item.Phone,item.Draft,item.FileToken,item.Filename,
            version=Number(args,"version"),last=Number(args,waiting?"latestPendingId":"lastId"),
            replyHead=waiting?Number(args,"replyHead",-1):-1,item.ReplyTo,digest,prior=prior?.key,repeat,headChange
        })));
        if(begin)
        {
            if(approval!.Fingerprint!=fingerprint)throw Changed();
            if(repeat!=null && !args.Flag("confirmRepeat"))
                throw new InvalidOperationException("该助理刚向此号码发送过相同内容，请核对是否需要重复发送。");
            if(resolve)
            {
                string verified=args.Text("verified",10);
                if(prior==null || verified is not ("sent" or "failed"))
                    throw new InvalidOperationException("请先在手机核对上次发送结果。");
                if(waiting)
                {
                    sql.Exec("DELETE FROM wa_waiting_delivery WHERE operation=$p0",prior.key);
                    if(verified=="sent")ClearWaitingDraft(sql,item.Account,item.Phone,item.Generation,item.Draft,item.FileToken);
                }
                else
                {
                    sql.Exec("UPDATE wa_delivery SET phase=$p1,digest=NULL WHERE operation=$p0",prior.key,
                        verified=="sent"?"checked_sent":"checked_failed");
                    if(verified=="sent")ClearDraft(sql,item.ThreadId,item.Draft,item.FileToken);
                }
                sql.Log("人工核对在线回复",verified=="sent"?"手机显示已发出，非平台回执":"手机确认未发出，保留草稿",waiting?null:item.ThreadId);
            }
            else if(waiting)sql.Exec("""
                INSERT INTO wa_waiting_delivery(operation,account,peer,generation,digest,phase) VALUES($p0,$p1,$p2,$p3,$p4,'sending')
                """,item.Operation,item.Account,item.Phone,item.Generation,digest);
            else sql.Exec("""
                INSERT INTO wa_delivery(operation,thread,account,peer,digest,phase) VALUES($p0,$p1,$p2,$p3,$p4,'sending')
                """,item.Operation,item.ThreadId,item.Account,item.Phone,digest);
        }
        tx.Commit();
        if(!begin) Approvals.Add(db,new(item.Operation,fingerprint,Environment.TickCount64+120_000));
        return item;
    }

    private sealed partial class Session
    {
        (string? Warning,int Pending) DeliveryStatus(int threadId) => Rows("""
            SELECT d.phase,d.stamp,d.id FROM ws_thread t JOIN ws_customer c ON t.customer=c.id
            JOIN wa_delivery d INDEXED BY wa_delivery_pending ON d.account=t.account AND d.peer=c.phone AND d.thread=t.id
            WHERE t.id=$p0 AND d.phase IN ('sending','unknown') AND d.digest NOT GLOB 'change:*'
            UNION ALL
            SELECT phase,stamp,0 FROM (SELECT phase,stamp FROM wa_delivery WHERE thread=$p0 AND coalesce(digest,'') NOT GLOB 'change:*' ORDER BY id DESC LIMIT 1)
            LIMIT 1
            """,r=>(r.GetString(0) switch {
                "unknown" or "sending"=>r.GetString(1)+" 的发送结果尚未确认，请到手机核对。相同内容已禁止重发。可用原草稿点「在线发送」登记核对结果。",
                "failed"=>r.GetString(1)+" 的请求未发出。请重新核对草稿后再发送。",
                _=>null
            },r.GetInt32(2)),threadId).SingleOrDefault();

        // A late import can add rows without changing the chronological last message.
        int LatestInsert(int threadId) => Int("SELECT coalesce(max(id),0) FROM ws_message WHERE thread=$p0",threadId);

        public object DeliveryReceipts(JsonElement args)
        {
            int threadId=Number(args,"threadId");
            bool scoped=args.TryGetProperty("ids",out var ids);
            if(scoped && ids.ValueKind!=JsonValueKind.Array)throw new ArgumentException("请提供消息编号列表。");
            // The open page may be older than a backfill. Probe the unique message index for each loaded id.
            var rows=Rows(scoped ? """
                SELECT d.message,d.phase,d.ack FROM (SELECT DISTINCT value FROM json_each($p1) WHERE type='integer') m
                CROSS JOIN wa_delivery d ON d.message=m.value WHERE d.thread=$p0
                """ : """
                SELECT message,phase,ack FROM wa_delivery WHERE thread=$p0 AND message IS NOT NULL ORDER BY id DESC LIMIT 100
                """,r=>(id:r.GetInt32(0),label:DeliveryLabel(r.GetString(1),r.IsDBNull(2)?null:r.GetInt32(2))),
                scoped ? [threadId,ids.GetRawText()] : [threadId]);
            var (deliveryWarning,pendingReply)=DeliveryStatus(threadId);
            var changes=Rows("""
                SELECT m.id,m.body,c.kind,c.preserved,m.translation FROM json_each($p1) x
                CROSS JOIN ws_message m ON m.id=x.value JOIN as_pending p ON p.message=m.id
                JOIN wa_change c ON c.pending=p.id WHERE x.type='integer' AND m.thread=$p0
                AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
                """,r=>new {id=r.GetInt32(0),text=r.GetString(1),change=r.GetString(2),
                    preserved=r.GetBoolean(3),translation=r.GetString(4)},threadId,scoped?ids.GetRawText():"[]");
            var reactions=Rows($"""
                SELECT m.id,{ReactionFields} FROM json_each($p1) x
                CROSS JOIN ws_message m ON m.id=x.value JOIN as_pending p ON p.message=m.id
                WHERE x.type='integer' AND m.thread=$p0 AND EXISTS(SELECT 1 FROM wa_reaction WHERE pending=p.id)
                """,r=>new {id=r.GetInt32(0),myReaction=r.GetString(1),peerReaction=r.GetString(2)},
                threadId,scoped?ids.GetRawText():"[]");
            int facts=Int("SELECT count(*) FROM as_fact f JOIN ws_message m ON m.id=f.message WHERE f.result IS NULL AND m.thread=$p0",threadId);
            var (readOnly,deleted,_)=ThreadAccess(data,threadId);
            return new {facts,latestInsert=LatestInsert(threadId),deliveryWarning,pendingReply,changes,reactions,readOnly,deleted,
                receipts=rows.ToDictionary(x=>x.id,x=>x.label)};
        }

        public Outbound CheckSend(JsonElement args,string operation)
        {
            var scope=DraftScope.Check(data,args);
            string text=CheckHandoff(args,scope);
            var phone=Text(args,"phone",40);
            if(phone.Length is <8 or >16 || phone[0]!='+' || phone[1]=='0' || !phone[1..].All(char.IsAsciiDigit))
                throw new InvalidOperationException("请先在客户档案核实带 + 及国家区号的完整号码。");
            var row=Rows("""
                SELECT c.name,a.media FROM maintenance_account m
                JOIN as_auth a ON a.account=m.code
                JOIN ws_customer c ON c.id=$p2
                LEFT JOIN auto_feed f ON f.account=m.code AND f.generation=m.generation
                WHERE m.code=$p0 AND m.generation=$p1 AND m.role='assistant' AND m.binding<>'' AND m.enabled=1
                    AND m.scope='all' AND a.archive=1 AND coalesce(f.paused,0)=0
                    AND $p2=coalesce((SELECT t.customer FROM as_pending p JOIN ws_message w ON w.id=p.message
                        JOIN ws_thread t ON t.id=w.thread WHERE p.phone=c.phone AND p.message IS NOT NULL ORDER BY p.id LIMIT 1),$p2)
                """,r=>new{name=r.GetString(0),media=r.GetBoolean(1)},scope.Account,scope.Generation,scope.Customer).SingleOrDefault()
                ?? throw new InvalidOperationException("请检查助理授权、接收状态与号码归属。");
            string token=Text(args,"expectedFile",32),filename="";
            byte[]? bytes=null;
            if(token!="")
            {
                if(!row.media)throw new InvalidOperationException("本次含附件，请先在助理授权中核对媒体权限。");
                (filename,bytes)=Rows("SELECT filename,attachment FROM as_draft_file WHERE thread=$p0 AND token=$p1",
                    r=>(r.GetString(0),(byte[])r[1]),scope.Target,token).Single();
                CheckReply(data,scope.Target,filename);
            }
            Quote? quote=null;
            int source=args.Int("quoteId");
            if(source!=0)
            {
                if(bytes!=null)throw new InvalidOperationException("在线引用目前只支持文字回复。");
                // Only a row id comes from the composer. Resolve the original peer, direction and text again at confirmation.
                var original=Rows($"""
                    SELECT coalesce({QuoteExternal},''),m.outgoing,m.body FROM ws_message m JOIN as_pending p ON p.message=m.id
                    LEFT JOIN wa_delivery d ON d.message=m.id
                    WHERE m.id=$p0 AND m.thread=$p1 AND p.account=$p2 AND p.phone=$p3 AND m.outgoing=p.outgoing
                      AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
                      AND NOT EXISTS(SELECT 1 FROM as_meta WHERE message=m.id AND attachment IS NOT NULL)
                    """,r=>new Quote(r.GetString(0),r.GetBoolean(1),r.GetString(2)),source,scope.Target,scope.Account,phone)
                    .SingleOrDefault()??throw Changed();
                var id=DirectClient.ReferenceKey(original.Id,phone,original.Outgoing)??throw Changed();
                CheckReply(data,scope.Target,original.Text);
                quote=original with {Id=id};
            }
            return new(scope.Target,scope.Account,scope.Generation,phone,text,filename,bytes,operation,row.name,
                scope.Customer,Text(args,"expectedDraft",16000,multiline:true),token,quote);
        }
    }

    static void Adopt(ModuleDb sql,string operation,long message)
    {
        var prior=sql.Scalar("DELETE FROM wa_delivery WHERE message=$p0 AND phase='observed' RETURNING ack",message);
        sql.Exec("UPDATE wa_delivery SET phase='sent',message=$p1,ack=$p2,digest=NULL WHERE operation=$p0",operation,message,prior);
    }

    static void ClearDraft(ModuleDb sql,int thread,string draft,string token)
    {
        // Do not discard a newer draft or an attachment staged by another window while awaiting the reply.
        if(sql.Exec("""
            UPDATE ws_thread SET draft='' WHERE id=$p0 AND draft=$p1 AND
            coalesce((SELECT token FROM as_draft_file WHERE thread=$p0),'')=$p2
            """,thread,draft,token)==1 && token!="")
            sql.Exec("DELETE FROM as_draft_file WHERE thread=$p0 AND token=$p1",thread,token);
    }

    internal static void FinishSend(SqliteConnection db,Outbound item,string outcome,string external="",long at=0,int? ack=null,
        string? submission=null,Action<ModuleDb,string>? onSaved=null,long? fillGeneration=null,bool fillWhenLinked=false)
    {
        if(outcome is not ("sent" or "failed" or "unknown"))throw new ArgumentException("发送结果无效。");
        using var tx=db.BeginTransaction();
        var sql=new ModuleDb(db,tx);
        if(item.ThreadId==0)
        {
            // A roster commit can transfer this operation while the platform is replying.
            var linked=sql.Rows("""
                SELECT d.thread,t.customer FROM wa_delivery d JOIN ws_thread t ON t.id=d.thread AND t.account=d.account
                WHERE d.operation=$p0 AND d.account=$p1 AND d.peer=$p2 AND d.phase='sending'
                """,r=>new {thread=r.GetInt32(0),customer=r.GetInt32(1)},item.Operation,item.Account,item.Phone).SingleOrDefault();
            if(linked!=null)item=item with {ThreadId=linked.thread,CustomerId=linked.customer};
        }
        bool waiting=item.ThreadId==0;
        var operation=outcome=="unknown" && submission!=null
            ?$"device:{item.Generation}:{item.CustomerId}:{submission}:{item.FileToken}" : item.Operation;
        if(sql.Exec(waiting?"""
            UPDATE wa_waiting_delivery SET phase=$p1,operation=$p3 WHERE operation=$p0 AND phase='sending'
            """:"""
            UPDATE wa_delivery SET phase=$p1,operation=$p3 WHERE operation=$p0 AND phase='sending' AND thread=$p2
            """,item.Operation,outcome,item.ThreadId,operation)!=1)throw Changed();
        if(outcome=="sent")
        {
            if(!external.StartsWith("wa:",StringComparison.Ordinal))external="wa:"+external;
            if(!external.StartsWith("wa:true_"+item.Phone[1..]+"@c.us_",StringComparison.Ordinal) ||
                !item.MatchesRecipient(sql)) throw Changed();
            var stamp=(at==0?DateTime.Now:DateTimeOffset.FromUnixTimeSeconds(at).LocalDateTime)
                .ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
            // An inbound poll can win the race. Adopt that same message and its most recent receipt.
            Assistant.Receive(sql,item.Account,item.Phone,external,stamp,true,item.Text==""?"[附件]":item.Text,
                fillGeneration:item.Bytes==null?fillGeneration:null,fillWhenLinked:fillWhenLinked);
            var message=sql.Id(waiting?"""
                SELECT id FROM as_pending WHERE account=$p0 AND phone=$p1 AND external=$p2 AND message IS NULL AND outgoing=1
                """:"""
                SELECT p.message FROM as_pending p JOIN ws_message m ON m.id=p.message
                WHERE p.account=$p0 AND p.phone=$p1 AND p.external=$p2 AND m.thread=$p3 AND m.outgoing=1
                    AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
                """,item.Account,item.Phone,external,item.ThreadId);
            if(message==0)throw Changed();
            if(!waiting)Adopt(sql,item.Operation,message);
            UpdateAck(sql,item.Account,item.Phone,external,ack);
            if(item.Bytes!=null)
                sql.Exec(waiting?"""
                    INSERT OR IGNORE INTO wa_waiting_media(pending,filename,attachment) VALUES($p0,$p1,$p2)
                    """:"""
                    INSERT INTO as_meta(message,filename,attachment) VALUES($p0,$p1,$p2)
                    ON CONFLICT(message) DO UPDATE SET filename=excluded.filename,attachment=excluded.attachment
                    WHERE as_meta.attachment IS NULL
                    """,message,item.Filename,item.Bytes);
            onSaved?.Invoke(sql,external);
            if(waiting)ClearWaitingDraft(sql,item.Account,item.Phone,item.Generation,item.Draft,item.FileToken);
            else ClearDraft(sql,item.ThreadId,item.Draft,item.FileToken);
        }
        if(waiting && outcome!="unknown")sql.Exec("DELETE FROM wa_waiting_delivery WHERE operation=$p0",item.Operation);
        sql.Log("单条在线回复",outcome switch {
            "sent"=>"已提交，送达及阅读以平台回执为准", "failed"=>"未发出，保留草稿", _=>"结果未确认，已阻止重复发送"
        },waiting?null:item.ThreadId);
        tx.Commit();
    }
}
