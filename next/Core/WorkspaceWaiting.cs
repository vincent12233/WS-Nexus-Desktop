using System.Text.Json;

namespace Nexus;

public static partial class Workspace
{
    // Pending history is already keyed by (assistant, phone) in as_pending.
    // These tables hold only conversation state and evidence, never a customer.
    internal const string WaitingSchema = """
        CREATE TABLE IF NOT EXISTS wa_waiting_draft(
            account TEXT NOT NULL REFERENCES ws_account(code), peer TEXT NOT NULL, generation INTEGER NOT NULL,
            body TEXT NOT NULL, token TEXT NOT NULL DEFAULT '', filename TEXT NOT NULL DEFAULT '', attachment BLOB,
            PRIMARY KEY(account,peer));
        CREATE TABLE IF NOT EXISTS wa_waiting_delivery(
            operation TEXT PRIMARY KEY, account TEXT NOT NULL REFERENCES ws_account(code), peer TEXT NOT NULL,
            generation INTEGER NOT NULL, digest TEXT NOT NULL, phase TEXT NOT NULL,
            stamp TEXT NOT NULL DEFAULT(datetime('now','localtime')));
        CREATE UNIQUE INDEX IF NOT EXISTS wa_waiting_block ON wa_waiting_delivery(account,peer,digest)
            WHERE phase IN ('sending','unknown');
        CREATE TABLE IF NOT EXISTS wa_waiting_copy(
            recovery INTEGER PRIMARY KEY REFERENCES ws_recovered_draft(id) ON DELETE CASCADE,
            peer TEXT NOT NULL,filename TEXT NOT NULL,attachment BLOB NOT NULL,token TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS wa_waiting_unread(
            pending INTEGER PRIMARY KEY REFERENCES as_pending(id) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS wa_waiting_media(
            pending INTEGER PRIMARY KEY REFERENCES as_pending(id) ON DELETE CASCADE,
            filename TEXT NOT NULL,attachment BLOB NOT NULL);
        CREATE TABLE IF NOT EXISTS wa_fill_source(
            pending INTEGER PRIMARY KEY REFERENCES as_pending(id) ON DELETE CASCADE,generation INTEGER NOT NULL,
            auto_fill INTEGER NOT NULL DEFAULT 0);
        """;

    static long WaitingLast(ModuleDb sql,string account,string phone)=>sql.Id("""
        SELECT max(id) FROM as_pending INDEXED BY as_waiting
        WHERE account=$p0 AND phone=$p1 AND message IS NULL
        """,account,phone);

    // Paging uses the largest inserted ID. Reviewing a reply follows the newest
    // message in chat order so an older history page cannot cancel the review.
    internal static long WaitingHead(ModuleDb sql,string account,string phone)=>sql.Id("""
        SELECT id FROM as_pending INDEXED BY as_waiting WHERE account=$p0 AND phone=$p1 AND message IS NULL
        ORDER BY stamp DESC,id DESC LIMIT 1
        """,account,phone);

    sealed record DraftFile(string filename,string token);
    sealed record WaitingState(long Generation,string Draft,DraftFile? DraftFile,string? DeliveryWarning,bool CanSend);

    internal static object WaitingComposer(ModuleDb sql,string account,string phone,bool deleted=false)
    {
        var generation=Maintenance.Generation(sql,account);
        var draft=sql.Rows("""
            SELECT body,filename,token FROM wa_waiting_draft WHERE account=$p0 AND peer=$p1 AND generation=$p2
            """,r=>(text:r.GetString(0),file:r.GetString(2)==""?null:new DraftFile(r.GetString(1),r.GetString(2))),
            account,phone,generation).SingleOrDefault();
        var warning=sql.Scalar("""
            SELECT stamp FROM wa_waiting_delivery WHERE account=$p0 AND peer=$p1 AND generation=$p2
              AND phase IN ('sending','unknown') ORDER BY stamp DESC LIMIT 1
            """,account,phone,generation) as string;
        return new WaitingState(generation,draft.text??"",draft.file,
            warning==null?null:warning+" 的发送结果未确认。请先在手机核对，原内容已禁止重发。",
            !deleted && Assistant.UnmatchedNumber(sql,phone));
    }

    // Reading is local. A delayed UI request cannot mark a newer arrival as seen.
    internal static object WaitingRead(ModuleDb sql,JsonElement args)
    {
        string account=Text(args,"account",30),phone=Text(args,"phone",24);
        long latest=Number(args,"latestPendingId");
        if(latest<=0 || WaitingLast(sql,account,phone)!=latest ||
           Maintenance.Generation(sql,account)!=Number(args,"generation",-1))return new {stale=true};
        sql.Exec("""
            DELETE FROM wa_waiting_unread WHERE pending IN (
                SELECT id FROM as_pending INDEXED BY as_waiting WHERE account=$p0 AND phone=$p1 AND message IS NULL)
            """,account,phone);
        return new {stale=false};
    }

    internal static object WaitingDraft(ModuleDb sql,JsonElement args)
    {
        string account=Text(args,"account",30),phone=Text(args,"phone",24);
        string expected=Text(args,"expectedDraft",16000,multiline:true),token=Text(args,"expectedFile",32);
        long generation=Maintenance.Generation(sql,account);
        if(generation!=Number(args,"generation",-1))throw Changed();
        Maintenance.RequireReceiver(sql,account,"assistant",phone);
        bool attach=args.TryGetProperty("file",out var file),remove=Flag(args,"remove");
        var text=Text(args,"text",16000,multiline:true);
        if(!args.TryGetProperty("text",out _) || attach&&remove)throw Changed();
        if(WaitingLast(sql,account,phone)==0 && !HasDirectory(sql,account,phone))
        {
            // The last keystroke can cross a roster commit by another window.
            int last=Number(args,"lastPendingId");
            long linked=last>0 ? Assistant.LinkedThread(sql,last,account,phone) :
                DirectoryThread(sql,account,phone,Number(args,"directoryGeneration",-1));
            if(attach||remove||linked==0||sql.Exec("""
                UPDATE ws_thread SET draft=$p1 WHERE id=$p0 AND draft=$p2
                  AND coalesce((SELECT token FROM as_draft_file WHERE thread=$p0),'')=$p3
                """,linked,text,expected,token)!=1)throw Changed();
            return new {linkedThread=linked};
        }
        sql.Exec("""
            INSERT OR IGNORE INTO wa_waiting_draft(account,peer,generation,body) VALUES($p0,$p1,$p2,'')
            """,account,phone,generation);
        if(sql.Exec("""
            UPDATE wa_waiting_draft SET body=$p3
            WHERE account=$p0 AND peer=$p1 AND generation=$p2 AND body=$p4 AND token=$p5
            """,account,phone,generation,text,expected,token)!=1)
            throw new InvalidOperationException("这份草稿已在其他窗口修改，请先复制保留文字，再重新打开会话。");
        if(attach)
        {
            if(token!="" || sql.Id("SELECT media AND archive FROM as_auth WHERE account=$p0",account)!=1)
                throw new InvalidOperationException("请先移除现有附件，并核对助理媒体授权。");
            var (name,bytes)=Assistant.Attachment(file);
            sql.Exec("""
                UPDATE wa_waiting_draft SET filename=$p2,attachment=$p3,token=lower(hex(randomblob(16)))
                WHERE account=$p0 AND peer=$p1
                """,account,phone,name,bytes);
        }
        if(remove)sql.Exec("""
            UPDATE wa_waiting_draft SET filename='',attachment=NULL,token='' WHERE account=$p0 AND peer=$p1
            """,account,phone);
        sql.Exec("DELETE FROM wa_waiting_draft WHERE account=$p0 AND peer=$p1 AND token='' AND body=''",account,phone);
        return WaitingComposer(sql,account,phone);
    }

    internal static object WaitingAttachment(ModuleDb sql,JsonElement args)
    {
        string account=Text(args,"account",30),phone=Text(args,"phone",24),token=Text(args,"expectedFile",32);
        return sql.Rows(token!=""?"""
            SELECT filename,attachment FROM wa_waiting_draft
            WHERE account=$p0 AND peer=$p1 AND token=$p2 AND generation=$p3
            """:"""
            SELECT f.filename,f.attachment FROM wa_waiting_media f JOIN as_pending p ON p.id=f.pending
            WHERE p.account=$p0 AND p.phone=$p1 AND p.id=$p2 AND p.message IS NULL
              AND NOT EXISTS(SELECT 1 FROM wa_change WHERE pending=p.id AND kind='revoke')
            """,r=>new {filename=r.GetString(0),data=(byte[])r[1]},account,phone,
            token!=""?(object)token:Number(args,"id"),Maintenance.Generation(sql,account)).SingleOrDefault()??throw Changed();
    }

    static bool WaitingRecipient(ModuleDb sql,string account,string phone,long generation,bool media) =>
        Assistant.UnmatchedNumber(sql,phone) && (WaitingLast(sql,account,phone)>0 || HasDirectory(sql,account,phone)) && sql.Id("""
            SELECT 1 FROM maintenance_account m JOIN as_auth a ON a.account=m.code
            LEFT JOIN auto_feed f ON f.account=m.code AND f.generation=m.generation
            WHERE m.code=$p0 AND m.generation=$p1 AND m.role='assistant' AND m.enabled=1
            AND m.binding<>'' AND m.scope='all' AND a.archive=1 AND ($p2=0 OR a.media=1) AND coalesce(f.paused,0)=0
            """,account,generation,media)==1;

    static bool WaitingReviewCurrent(ModuleDb sql,JsonElement args,string account,string phone)
    {
        int latest=Number(args,"latestPendingId");
        if(!args.TryGetProperty("replyHead",out _))return WaitingLast(sql,account,phone)==latest;
        int head=Number(args,"replyHead",-1);
        if(head<0 || head>latest || latest>WaitingLast(sql,account,phone) || WaitingHead(sql,account,phone)!=head)return false;
        // A live message can be timestamped earlier than a message already on screen.
        return sql.Id("""
            SELECT 1 FROM as_pending p INDEXED BY as_waiting JOIN wa_waiting_unread u ON u.pending=p.id
            WHERE p.account=$p0 AND p.phone=$p1 AND p.message IS NULL AND p.id>$p2 LIMIT 1
            """,account,phone,latest)==0;
    }

    static Outbound CheckWaiting(ModuleDb sql,JsonElement args,string operation)
    {
        string account=Text(args,"account",30),phone=Text(args,"phone",24);
        int generation=Number(args,"generation",-1);
        string draft=Text(args,"expectedDraft",16000,multiline:true),token=Text(args,"expectedFile",32);
        string text=draft.Trim();
        if(Number(args,"threadId")!=0 || Number(args,"customerId")!=0 ||
            !WaitingRecipient(sql,account,phone,generation,token!="") ||
            !WaitingReviewCurrent(sql,args,account,phone))
            throw new InvalidOperationException("客户归属、授权或消息已变化，请核对最新会话。");
        var file=sql.Rows("""
            SELECT filename,attachment FROM wa_waiting_draft WHERE account=$p0 AND peer=$p1
            AND generation=$p2 AND body=$p3 AND token=$p4
            """,r=>new {name=r.GetString(0),bytes=r.IsDBNull(1)?null:(byte[])r[1]},
            account,phone,generation,draft,token).SingleOrDefault()??throw Changed();
        if(text==""&&file.bytes==null)throw new InvalidOperationException("请先填写回复或添加附件。");
        CheckReply(sql,0,text,account);
        CheckReply(sql,0,file.name,account);
        Quote? quote=null;
        int source=Number(args,"quoteId");
        if(source!=0)
        {
            if(file.bytes!=null)throw new InvalidOperationException("在线引用目前只支持文字回复。");
            var original=sql.Rows("""
                SELECT external,outgoing,body FROM as_pending p WHERE p.id=$p0 AND account=$p1 AND phone=$p2
                AND message IS NULL AND external GLOB 'wa:*'
                AND NOT EXISTS(SELECT 1 FROM wa_change WHERE pending=p.id AND (kind='revoke' OR preserved=1))
                AND NOT EXISTS(SELECT 1 FROM wa_waiting_media WHERE pending=p.id)
                """,r=>new Quote(r.GetString(0),r.GetBoolean(1),r.GetString(2)),source,account,phone)
                .SingleOrDefault()??throw Changed();
            CheckReply(sql,0,original.Text,account);
            quote=original with {Id=DirectClient.ReferenceKey(original.Id,phone,original.Outgoing)??throw Changed()};
        }
        return new(0,account,generation,phone,text,file.name,file.bytes,operation,"待关联号码",0,draft,token,quote);
    }

    static void ClearWaitingDraft(ModuleDb sql,string account,string phone,long generation,string draft,string token)=>
        sql.Exec("""
            DELETE FROM wa_waiting_draft WHERE account=$p0 AND peer=$p1 AND generation=$p2 AND body=$p3 AND token=$p4
            """,account,phone,generation,draft,token);

    static int ConfirmWaitingEcho(ModuleDb sql,string account,string phone,string external,string key)
    {
        var echo=sql.Rows("""
            SELECT d.operation,d.generation,d.digest,p.body,f.attachment
            FROM wa_waiting_delivery d
            JOIN maintenance_account a ON a.code=d.account AND a.generation=d.generation
            JOIN as_pending p ON p.account=d.account AND p.phone=d.peer AND p.external=$p2
            JOIN wa_pending_ack r ON r.pending=p.id AND r.ack BETWEEN 1 AND 4
            LEFT JOIN wa_waiting_media f ON f.pending=p.id
            WHERE d.account=$p0 AND d.peer=$p1 AND d.phase='unknown'
              AND d.operation GLOB 'device:'||d.generation||':0:'||$p3||':*'
              AND p.message IS NULL AND p.outgoing=1
              AND NOT EXISTS(SELECT 1 FROM wa_change WHERE pending=p.id AND (kind='revoke' OR preserved=1))
            """,r=>new {operation=r.GetString(0),generation=r.GetInt64(1),digest=r.GetString(2),
                body=r.GetString(3),file=r.IsDBNull(4)?null:(byte[])r[4]},account,phone,external,key).SingleOrDefault();
        if(echo==null)return 0;
        string text=echo.file!=null && echo.body=="[附件]"?"":echo.body;
        if(Digest(text,echo.file)!=echo.digest)return 0;
        sql.Exec("DELETE FROM wa_waiting_delivery WHERE operation=$p0",echo.operation);
        ClearWaitingDraft(sql,account,phone,echo.generation,text,echo.operation[(echo.operation.LastIndexOf(':')+1)..]);
        sql.Log("核实在线回复","已通过手机回显和平台回执确认待关联号码的上次发送");
        return 1;
    }

    internal static void LinkWaiting(ModuleDb sql,string account,string phone,long thread)
    {
        long generation=Maintenance.Generation(sql,account);
        LinkWaitingPortrait(sql,account,phone,generation,thread);
        var draft=sql.Rows("""
            SELECT body,token FROM wa_waiting_draft WHERE account=$p0 AND peer=$p1 AND generation=$p2
            """,r=>new {text=r.GetString(0),token=r.GetString(1)},account,phone,generation).SingleOrDefault();
        if(draft!=null)
        {
            bool empty=sql.Exec("""
                UPDATE ws_thread SET draft=$p1 WHERE id=$p0 AND draft='' AND account=$p2
                AND NOT EXISTS(SELECT 1 FROM as_draft_file WHERE thread=$p0)
                """,thread,draft.text,account)==1;
            if(empty && draft.token!="")sql.Exec("""
                INSERT INTO as_draft_file(thread,filename,attachment,token)
                SELECT $p2,filename,attachment,token FROM wa_waiting_draft WHERE account=$p0 AND peer=$p1
                """,account,phone,thread);
            if(!empty)
            {
                long copy=sql.Id("""
                    INSERT INTO ws_recovered_draft(kind,target,account,customer,generation,token,body,stamp)
                    SELECT 'assistant',id,account,customer,$p1,lower(hex(randomblob(16))),$p2,datetime('now','localtime')
                    FROM ws_thread WHERE id=$p0 RETURNING id
                    """,thread,generation,draft.text);
                if(draft.token!="")sql.Exec("""
                    INSERT INTO wa_waiting_copy(recovery,peer,filename,attachment,token)
                    SELECT $p2,peer,filename,attachment,token FROM wa_waiting_draft WHERE account=$p0 AND peer=$p1
                    """,account,phone,copy);
            }
            ClearWaitingDraft(sql,account,phone,generation,draft.text,draft.token);
        }
        sql.Exec("""
            UPDATE wa_sync SET edge='device:thread:'||$p3
            WHERE account=$p0 AND phone='directory:'||$p1 AND generation=$p2 AND edge='device:directory' AND full_at=0
            """,account,phone,generation,thread);
        // Transfer duplicate protection in the same transaction, including in-flight sends.
        sql.Exec("""
            INSERT INTO wa_delivery(operation,thread,account,peer,digest,phase,stamp)
            SELECT CASE WHEN operation GLOB 'device:'||generation||':0:*'
                THEN replace(operation,':0:',':'||(SELECT customer FROM ws_thread WHERE id=$p2)||':')
                ELSE operation END,$p2,account,peer,digest,phase,stamp FROM wa_waiting_delivery
            WHERE account=$p0 AND peer=$p1 AND generation=$p3;
            DELETE FROM wa_waiting_delivery WHERE account=$p0 AND peer=$p1 AND generation=$p3;
            """,account,phone,thread,generation);
    }
}
