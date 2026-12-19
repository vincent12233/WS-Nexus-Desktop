using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Nexus;

/// <summary>Private records and local decisions. There is no network sender in this module.</summary>
public static partial class Assistant
{
    public const string UpgradeV3 = """
        CREATE TABLE IF NOT EXISTS as_draft_file(
            thread INTEGER PRIMARY KEY REFERENCES ws_thread(id),filename TEXT NOT NULL,
            attachment BLOB NOT NULL,token TEXT NOT NULL);
        """;
    public const string Schema = UpgradeV3 + """

        CREATE TABLE IF NOT EXISTS as_room(
            id INTEGER PRIMARY KEY, account TEXT NOT NULL REFERENCES ws_account(code), generation INTEGER NOT NULL,
            name TEXT NOT NULL, draft TEXT NOT NULL DEFAULT '', last_read INTEGER NOT NULL DEFAULT 0,
            UNIQUE(account,generation,name));
        CREATE TABLE IF NOT EXISTS as_room_message(
            id INTEGER PRIMARY KEY, room INTEGER NOT NULL REFERENCES as_room(id), outgoing INTEGER NOT NULL,
            sender TEXT NOT NULL, body TEXT NOT NULL, stamp TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS as_room_order ON as_room_message(room,id DESC);
        CREATE TABLE IF NOT EXISTS as_defaults(
            id INTEGER PRIMARY KEY CHECK(id=1), model TEXT NOT NULL, language TEXT NOT NULL);
        INSERT OR IGNORE INTO as_defaults VALUES(1,'','中文');
        CREATE TABLE IF NOT EXISTS as_auth(
            account TEXT PRIMARY KEY REFERENCES ws_account(code), archive INTEGER NOT NULL DEFAULT 0,
            model INTEGER NOT NULL DEFAULT 0, media INTEGER NOT NULL DEFAULT 0,
            mode TEXT NOT NULL DEFAULT '手动', language TEXT NOT NULL DEFAULT '中文', block INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS as_pending(
            id INTEGER PRIMARY KEY, account TEXT NOT NULL REFERENCES ws_account(code), phone TEXT NOT NULL,
            external TEXT NOT NULL, stamp TEXT NOT NULL, outgoing INTEGER NOT NULL, body TEXT NOT NULL,
            archived INTEGER NOT NULL, message INTEGER UNIQUE REFERENCES ws_message(id),
            UNIQUE(account,phone,external));
        CREATE INDEX IF NOT EXISTS as_waiting ON as_pending(phone,account,stamp) WHERE message IS NULL;
        CREATE INDEX IF NOT EXISTS as_identity ON as_pending(phone,id) WHERE message IS NOT NULL;
        CREATE INDEX IF NOT EXISTS as_order ON ws_message(thread,stamp,id);
        CREATE TABLE IF NOT EXISTS as_meta(
            message INTEGER PRIMARY KEY REFERENCES ws_message(id), star INTEGER NOT NULL DEFAULT 0,
            pin INTEGER NOT NULL DEFAULT 0, reaction TEXT NOT NULL DEFAULT '',
            filename TEXT NOT NULL DEFAULT '', attachment BLOB);
        CREATE TABLE IF NOT EXISTS as_pref(
            thread INTEGER PRIMARY KEY REFERENCES ws_thread(id), pinned INTEGER NOT NULL DEFAULT 0,
            unread_count INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX IF NOT EXISTS as_pins ON as_pref(thread) WHERE pinned=1;
        CREATE TABLE IF NOT EXISTS as_phrase(
            id INTEGER PRIMARY KEY,account TEXT NOT NULL REFERENCES ws_account(code),
            body TEXT NOT NULL, UNIQUE(account,body));
        CREATE TABLE IF NOT EXISTS as_fact(
            id INTEGER PRIMARY KEY, message INTEGER NOT NULL UNIQUE REFERENCES ws_message(id),
            question INTEGER REFERENCES ws_message(id), field TEXT NOT NULL, suggestion TEXT NOT NULL,
            reason TEXT NOT NULL, original TEXT, chosen TEXT, result TEXT, decision_version INTEGER,
            stamp TEXT NOT NULL DEFAULT(datetime('now','localtime')));
        CREATE INDEX IF NOT EXISTS as_result ON as_fact(result,id);
        CREATE TABLE IF NOT EXISTS as_request(
            id INTEGER PRIMARY KEY, thread INTEGER REFERENCES ws_thread(id), account TEXT, mode TEXT NOT NULL,
            prompt TEXT NOT NULL, context TEXT NOT NULL, answer TEXT NOT NULL, status TEXT NOT NULL,
            model TEXT NOT NULL, ticket TEXT NOT NULL DEFAULT (lower(hex(randomblob(16)))), stamp TEXT NOT NULL DEFAULT(datetime('now','localtime')));
        CREATE INDEX IF NOT EXISTS as_requests ON as_request(thread,id);
        """;

    public static object Run(SqliteConnection db,string action,JsonElement args)
    {
        using var tx=db.BeginTransaction(deferred:action is "assistant.replyQueue" or "assistant.coverage" or "assistant.pending" or "assistant.history" or "assistant.lists");
        var sql = new ModuleDb(db,tx);
        var thread = args.Int("threadId");
        if(action is "assistant.file" or "assistant.message") Workspace.RequireIdentity(sql,args);
        object result = action switch
        {
            "assistant.rooms" => Rooms(sql,args),
            "assistant.seatHistory" => SeatHistory.Run(sql,args),
            "assistant.room" => Room(sql,args),
            "assistant.settings" => Settings(sql),
            "assistant.defaults" => Defaults(sql,args),
            "assistant.replyFile" => ReplyFile(sql,args,thread),
            "assistant.export" => Export(sql,args,thread),
            "assistant.lists" => sql.Rows("""
                SELECT l.id,l.name,EXISTS(SELECT 1 FROM crm_member WHERE list=l.id AND customer=$p0)
                FROM crm_list l ORDER BY l.name
                """,r=>new {id=r.GetInt32(0),name=r.GetString(1),member=r.GetBoolean(2)},args.Int("customerId")),
            "assistant.authorize" => Authorize(sql,args),
            "assistant.destination" => Destination(sql,ImportPhone(args)),
            "assistant.import" => Import(sql,args),
            "assistant.pending" => Pending(sql,args),
            "assistant.waitingRead" => Workspace.WaitingRead(sql,args),
            "assistant.waitingDraft" => Workspace.WaitingDraft(sql,args),
            "assistant.waitingFile" => Workspace.WaitingAttachment(sql,args),
            "assistant.link" => RetryLink(sql,args),
            "assistant.replyQueue" => ReplyQueue(sql,args),
            "assistant.coverage" => args.Text("kind")=="inbox" ? Inbox(sql,args) : Coverage(sql,args),
            "assistant.analyze" => Analyze(sql,args),
            "assistant.facts" => Facts(sql,args),
            "assistant.resolve" => Resolve(sql,args),
            "assistant.tools" => Tools(sql,thread),
            "assistant.memory" => Memory(sql,args,thread),
            "assistant.inlineTranslation" => InlineTranslation(sql,args,thread),
            "assistant.fill" => Fill(sql,args),
            "assistant.translations" => LocalTranslations(sql,args,thread),
            "assistant.message" => Change(sql,args,thread),
            "assistant.file" => File(sql,args,thread),
            "assistant.history" => History(sql,args,thread),
            "assistant.preview" => Request(sql,args,thread,true),
            "assistant.request" => Request(sql,args,thread,false),
            "assistant.requests" => Requests(sql,args,thread),
            "assistant.plan" => Plan(sql,args.Int("id")),
            "assistant.cancel" => Cancel(sql,args),
            _ => throw new ArgumentException("未识别的助手操作。")
        };
        tx.Commit();
        return result;
    }

    static string Stamp() => DateTime.Now.ToString("yyyy-MM-dd HH:mm",CultureInfo.InvariantCulture);
    static string Required(string text) => string.IsNullOrWhiteSpace(text) ? throw new ArgumentException("请先填写内容。") : text;
    static string Account(ModuleDb sql,int thread) => sql.Scalar("""
        SELECT t.account FROM ws_thread t JOIN ws_customer c ON c.id=t.customer
        WHERE t.id=$p0 AND c.archived=0
        """,thread) as string ?? throw new InvalidOperationException("会话已停用或不存在。");

    // Support and VIP group records and third-party private messages never enter customer tables.
    static string SeatRole(JsonElement args) => args.Text("role") switch
    {
        "support" or "vip" or "third" => args.Text("role"),
        _ => throw new ArgumentException("请指定客服、VIP 或三方账号。")
    };

    static object Rooms(ModuleDb sql,JsonElement args)
    {
        string role=SeatRole(args);
        var accounts=sql.Rows("""
            SELECT code,enabled AND scope='all' AND binding<>'',nickname,transport='deleted' AS deleted
            FROM maintenance_account a WHERE role=$p0 AND (transport<>'deleted' OR
                ($p1 AND EXISTS(SELECT 1 FROM as_room r WHERE r.account=a.code)))
            ORDER BY deleted,code
            """,r=>new {code=r.GetString(0),enabled=r.GetBoolean(1),nickname=r.GetString(2),deleted=r.GetBoolean(3)},
            role,args.Flag("includeDeleted"));
        var account=args.Text("account");
        if(account=="") account=accounts.FirstOrDefault()?.code??"";
        var filter=args.Text("filter");
        var offset=Math.Max(0,args.Int("offset"));
        var rooms=sql.Rows($"""
            SELECT r.id,r.name,r.draft<>'',coalesce(substr(m.body,1,120),''),coalesce(substr(m.stamp,12),''),
                {SeatOnline.Unread} AS unread,coalesce(l.jid,''),coalesce(l.title,''),coalesce(d.phase,''),coalesce(d.stamp,''),coalesce(substr(d.digest,1,5)='file:',0),
                coalesce(substr(d.operation,34),''),coalesce(m.outgoing,0),s.external,s.ack,coalesce(sent.phase,''),coalesce(m.stamp,'')
            FROM as_room r JOIN maintenance_account a ON r.account=a.code
            {SeatOnline.Join}
            LEFT JOIN as_room_message m ON m.id=(
                SELECT i.id FROM as_room_message i LEFT JOIN seat_seen s ON s.message=i.id
                WHERE i.room=r.id AND i.stamp=(SELECT max(stamp) FROM as_room_message WHERE room=r.id)
                ORDER BY s.quiet IS {SeatOnline.Backfill},i.id DESC LIMIT 1
            )
            LEFT JOIN seat_seen s ON s.message=m.id
            LEFT JOIN seat_delivery sent ON sent.message=m.id
            WHERE a.role=$p0 AND r.account=$p1 AND (instr(lower(r.name),lower($p2)) OR '#'||r.id=$p2
                OR instr(lower(l.title),lower($p2)) OR instr(l.jid,$p2))
                AND ($p3='' OR ($p3='draft' AND r.draft<>'') OR ($p3='unread' AND unread>0)
                    OR ($p3='unlinked' AND l.room IS NULL AND r.generation=a.generation))
            ORDER BY m.stamp DESC,m.id DESC,r.id DESC LIMIT 201 OFFSET $p4
            """,r=>new {id=r.GetInt32(0),name=r.GetString(1),draft=r.GetBoolean(2),preview=r.GetString(3),
                time=r.GetString(4),unread=r.GetInt32(5),jid=r.GetString(6),title=r.GetString(7),
                outgoing=r.GetBoolean(12),delivery=r.GetBoolean(12)?RoomDelivery(r,13):"",last=r.GetString(16),
                deliveryWarning=SeatOnline.Warning(r.GetString(8),r.GetString(9),r.GetBoolean(10),r.GetString(11)),needsReview=r.GetString(8) is "sending" or "unknown"},
                role,account,args.Text("query"),filter,offset);
        bool more=rooms.Count>200;
        if(more) rooms.RemoveAt(200);
        return new {accounts,account,rooms,more};
    }

    static string RoomDelivery(SqliteDataReader row,int index)
    {
        string phase=row.GetString(index+2);
        if(phase=="checked_sent")return "手机核对，非平台回执";
        return row.IsDBNull(index)?"":Workspace.DeliveryLabel(phase,row.IsDBNull(index+1)?null:row.GetInt32(index+1));
    }

    static object Room(ModuleDb sql,JsonElement args)
    {
        string account=Required(args.Text("account",30)),role=SeatRole(args),op=args.Text("op");
        int id=args.Int("id");
        if(op=="create")
        {
            var name=Required(args.Text("name",120));
            Maintenance.RequireReceiver(sql,account,role,role=="third"?Registry.PhoneKey(name):"");
            long generation=Maintenance.Generation(sql,account);
            sql.Exec("INSERT OR IGNORE INTO as_room(account,generation,name) VALUES($p0,$p1,$p2)",account,generation,name);
            var local=sql.Id("""
                SELECT id FROM as_room WHERE account=$p0 AND generation=$p1 AND name=$p2
                    AND NOT EXISTS(SELECT 1 FROM seat_link WHERE room=as_room.id)
                """,account,generation,name);
            if(local==0)throw new InvalidOperationException("已有同名在线群，请选择已有会话或使用其他本地名称。");
            return new {id=local};
        }
        var room=sql.Rows($"""
            SELECT r.name,r.draft,r.generation=a.generation AND a.enabled AND a.scope='all' AND a.binding<>'',r.last_read,
                coalesce(l.jid,''),coalesce(l.title,''),coalesce(d.phase,''),coalesce(d.stamp,''),coalesce(substr(d.digest,1,5)='file:',0),
                coalesce(substr(d.operation,34),'')
            FROM as_room r JOIN maintenance_account a ON r.account=a.code
            {SeatOnline.Join}
            WHERE r.id=$p0 AND a.code=$p1 AND a.role=$p2
            """,r=>new { name=r.GetString(0),draft=r.GetString(1),enabled=r.GetBoolean(2),last=r.GetInt64(3),
                jid=r.GetString(4),title=r.GetString(5),deliveryWarning=SeatOnline.Warning(r.GetString(6),r.GetString(7),r.GetBoolean(8),r.GetString(9)),
                needsReview=r.GetString(6) is "sending" or "unknown",needsFileReview=r.GetBoolean(8) },id,account,role)
            .SingleOrDefault()??throw new InvalidOperationException("找不到本账号的会话。");
        if(!room.enabled && op is "draft" or "record")
            throw new InvalidOperationException("账号已停用或撤权，仅可查看历史。");
        if(op=="file")
            return sql.Rows("""
                SELECT f.filename,f.attachment FROM seat_media f JOIN as_room_message m ON m.id=f.message
                WHERE m.room=$p0 AND f.message=$p1
                """,r=>new {filename=r.GetString(0),data=Convert.ToBase64String((byte[])r[1])},id,args.Int("messageId"))
                .SingleOrDefault()??throw new InvalidOperationException("此群没有该附件。");
        if(op=="draft" || op=="record" && args.Flag("outgoing"))
        {
            var expected=args.TryGetProperty("expectedDraft",out var original)?original.GetString():"";
            if(expected!=room.draft){
                Workspace.SaveConflict(sql,args,op=="draft"?args.GetProperty("text").GetString()??"":expected??"");
                return new {draftConflict=true,room.draft};
            }
        }
        if(op=="draft")
        {
            var draft=args.GetProperty("text").GetString();
            if(draft==null || draft.Length>16000 || draft.Contains('\0')) throw new ArgumentException("请检查草稿，最多 16,000 字。");
            bool recovered=room.needsReview && draft!=room.draft && SeatOnline.PreserveDraft(sql,id,room.draft);
            sql.Exec("UPDATE as_room SET draft=$p1 WHERE id=$p0",id,draft);
            return new {id,recovered};
        }
        if(op=="read")
        {
            if(!room.enabled)return new {id};
            sql.Exec("""
                UPDATE as_room SET last_read=max(last_read,$p1)
                WHERE id=$p0 AND EXISTS(SELECT 1 FROM as_room_message WHERE room=$p0 AND id=$p1)
                """,id,args.Int("last"));
            return new {id};
        }
        if(op=="record")
        {
            Maintenance.RequireReceiver(sql,account,role,role=="third"?Registry.PhoneKey(room.name):"");
            bool outgoing=args.Flag("outgoing");
            var sender=outgoing?account:role=="third"?room.name:Required(args.Text("sender",120));
            sql.Exec("""
                INSERT INTO as_room_message(room,outgoing,sender,body,stamp) VALUES($p0,$p1,$p2,$p3,$p4)
                """,id,outgoing,sender,Required(args.Text("text",16000)),Stamp());
            if(outgoing){
                if(room.needsReview)SeatOnline.PreserveDraft(sql,id,room.draft);
                sql.Exec("UPDATE as_room SET draft='' WHERE id=$p0",id);
            }
            if(args.Flag("receiptOnly"))return new {id};
        }
        // Backfilled records can have high IDs but early timestamps. Freeze membership
        // while paging by date. Read receipts still advance in arrival order.
        var through=args.Int("through");
        if(through<=0 || op=="record")
            through=(int)sql.Id("SELECT coalesce(max(id),0) FROM as_room_message WHERE room=$p0",id);
        var unread=sql.Id($"SELECT {SeatOnline.Unread} FROM as_room r WHERE r.id=$p0",id);
        var unreadOnly=args.Flag("unreadOnly");
        int offset=Math.Max(0,args.Int("offset")),anchor=args.Int("anchor");
        if(anchor>0)
        {
            if(unreadOnly || args.Text("query")!="" || sql.Id(
                "SELECT 1 FROM as_room_message WHERE room=$p0 AND id=$p1 AND id<=$p2",id,anchor,through)!=1)
                throw new InvalidOperationException("找不到此会话的原消息，请重新查找。");
            var newer=sql.Id("""
                SELECT count(*) FROM as_room_message WHERE room=$p0 AND id<=$p1
                AND (stamp,id)>(SELECT stamp,id FROM as_room_message WHERE id=$p2)
                """,id,through,anchor);
            offset=(int)(newer/50)*50;
        }
        const string select=$"""
            SELECT m.id,m.outgoing,m.sender,m.body,m.stamp,coalesce(s.quiet,0),
                   CASE WHEN s.external IS NOT NULL AND {SeatOnline.VisibleSender} THEN s.external END,s.ack,coalesce(d.phase,''),
                   coalesce(f.filename,''),coalesce(length(f.attachment),0)
            FROM as_room_message m LEFT JOIN seat_seen s ON s.message=m.id LEFT JOIN seat_delivery d ON d.message=m.id
            LEFT JOIN seat_media f ON f.message=m.id

            """;
        var messages=sql.Rows(select+(unreadOnly ? """
            WHERE m.room=$p0 AND m.id>$p1 AND m.outgoing=0 AND coalesce(s.quiet,0)=0 ORDER BY m.id LIMIT 51
            """ : """
            WHERE m.id IN (
                SELECT id FROM as_room_message WHERE room=$p0 AND id<=$p1
                AND ($p2='' OR instr(lower(body),lower($p2)) OR instr(lower(sender),lower($p2)))
                ORDER BY stamp DESC,id DESC LIMIT 51 OFFSET $p3
            ) ORDER BY m.stamp DESC,m.id DESC
            """),r=>new {id=r.GetInt32(0),outgoing=r.GetBoolean(1),sender=r.GetString(2),text=r.GetString(3),time=r.GetString(4),
                unread=!r.GetBoolean(1) && !r.GetBoolean(5) && r.GetInt64(0)>room.last,
                delivery=r.GetBoolean(1)?RoomDelivery(r,6):"",filename=r.GetString(9),size=r.GetInt32(10),
                canQuote=!r.IsDBNull(6) && SeatOnline.QuoteKey(room.jid,r.GetString(6),r.GetBoolean(1),r.GetString(3))!=null},
            unreadOnly ? new object[]{id,room.last} : new object[]{id,through,args.Text("query"),offset});
        bool more=messages.Count>50;
        if(more) messages.RemoveAt(50);
        if(!unreadOnly)messages.Reverse();
        return new {room.name,room.enabled,room.jid,room.title,room.deliveryWarning,room.needsReview,room.needsFileReview,
            draft=op=="record"&&args.Flag("outgoing")?"":room.draft,messages,more,through,unread,offset};
    }

    static object Defaults(ModuleDb sql,JsonElement args)
    {
        if(args.Flag("save"))
        {
            var model=args.Text("model",100);
            if(model.Length>0 && !ValidModelName(model))
                throw new ArgumentException("只填写模型名称，不要填写密钥。");
            sql.Exec("UPDATE as_defaults SET model=$p0,language=$p1 WHERE id=1",model,Required(args.Text("language",30)));
        }
        return sql.Rows("SELECT model,language FROM as_defaults",r=>new {model=r.GetString(0),language=r.GetString(1)}).Single();
    }

    static object Export(ModuleDb sql,JsonElement args,int thread)
    {
        string account=Account(sql,thread);
        long max=args.Int("max");
        if(max<=0)max=sql.Id("SELECT max(id) FROM ws_message");
        var rows=sql.Rows($"""
            SELECT m.id,t.id,m.outgoing,m.stamp,m.body,m.translation,coalesce(p.external,''),
                coalesce(p.archived,0),coalesce(a.filename,''),coalesce(length(a.attachment),0)
            FROM ws_message m JOIN ws_thread t ON t.id=m.thread JOIN ws_customer c ON c.id=t.customer
            LEFT JOIN as_pending p ON p.message=m.id LEFT JOIN as_meta a ON a.message=m.id
            WHERE t.account=$p0 AND m.id>$p1 AND m.id<=$p2 AND c.archived=0
              AND NOT {Maintenance.ExcludedCustomer}
              AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
            ORDER BY m.id LIMIT 100
            """,r=>new {account,id=r.GetInt32(0),thread=r.GetInt32(1),outgoing=r.GetBoolean(2),stamp=r.GetString(3),
                body=r.GetString(4),translation=r.GetString(5),external=r.GetString(6),archived=r.GetBoolean(7),
                filename=r.GetString(8),bytes=r.GetInt64(9)},account,args.Int("after"),max);
        return new {rows,max,after=rows.Count==100?rows[^1].id:0};
    }

    static object Settings(ModuleDb sql) => sql.Rows("""
        SELECT a.code,coalesce(p.archive,0),coalesce(p.model,0),coalesce(p.media,0),
            coalesce(p.mode,'手动'),coalesce(p.language,(SELECT language FROM as_defaults)),coalesce(p.block,0),
            (SELECT count(*) FROM as_pending WHERE account=a.code),
            (SELECT count(*) FROM as_pending WHERE account=a.code AND message IS NULL),
            CASE WHEN m.binding='' THEN '已撤权' WHEN m.enabled=0 THEN '已停用'
                WHEN m.scope='none' THEN '接收已暂停' ELSE '允许本机接收' END,coalesce(m.generation,0)
        FROM ws_account a LEFT JOIN as_auth p ON p.account=a.code
        LEFT JOIN maintenance_account m ON m.code=a.code
        WHERE a.code<>'' AND coalesce(m.role,'assistant')='assistant' AND m.transport IS NOT 'deleted' ORDER BY a.code
        """,r => new { account=r.GetString(0),archive=r.GetBoolean(1),model=r.GetBoolean(2),media=r.GetBoolean(3),
            mode=r.GetString(4),language=r.GetString(5),block=r.GetBoolean(6),records=r.GetInt32(7),pending=r.GetInt32(8),state=r.GetString(9),generation=r.GetInt32(10) });

    static object Authorize(ModuleDb sql,JsonElement args)
    {
        var account=Required(args.Text("account",30));
        CheckBinding(sql,args,account);
        bool model=args.Flag("model"), archive=args.Flag("archive"), media=args.Flag("media");
        if(model || archive || media) Maintenance.RequireReceiver(sql,account,"assistant");
        var mode=args.Text("mode",10,"手动");
        if(mode is not ("手动" or "双向" or "只收" or "只发" or "关闭")) throw new ArgumentException("请选择翻译方式。");
        bool revoked=!archive && sql.Id("SELECT archive FROM as_auth WHERE account=$p0",account)==1;
        // A revoke followed by a grant must invalidate any pages already being fetched.
        sql.Exec("""
            UPDATE maintenance_account SET revision=revision+1 WHERE code=$p0 AND transport IN ('waha','device')
            AND (coalesce((SELECT archive FROM as_auth WHERE account=$p0),0)<>$p1
                OR coalesce((SELECT media FROM as_auth WHERE account=$p0),0)<>$p2)
            """,account,archive,media);
        sql.Exec("""
            INSERT INTO as_auth(account,archive,model,media,mode,language,block) VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6)
            ON CONFLICT(account) DO UPDATE SET archive=$p1,model=$p2,media=$p3,mode=$p4,language=$p5,block=$p6
            """,account,archive,model,media,mode,Required(args.Text("language",30,"中文")),args.Flag("block"));
        if(!model) sql.Exec("UPDATE as_request SET status='已撤销' WHERE account=$p0 AND status IN ('待接入','待核对','处理失败','已核对')",account);
        if(archive) Relink(sql,account);
        sql.Log(revoked?"关闭私聊归档":"更新助理授权","助理 "+account);
        return Settings(sql);
    }

    // A missing exact match can also mean a recycled number, an archived owner
    // or the same number stored without '+'. Never treat those as new contacts.
    internal static bool UnmatchedNumber(ModuleDb sql,string phone) =>
        Regex.IsMatch(phone,@"\A\+[1-9][0-9]{6,14}\z") && !Maintenance.IsExcluded(sql,phone) &&
        sql.Id("""
            SELECT 1 WHERE NOT EXISTS(SELECT 1 FROM ws_customer WHERE phone IN ($p0,$p1))
            AND NOT EXISTS(SELECT 1 FROM as_pending WHERE message IS NOT NULL AND phone IN ($p0,$p1))
            """,phone,phone[1..])==1;

    internal static bool CanReceiveMedia(ModuleDb sql,string account,string phone) =>
        sql.Id("SELECT 1 FROM as_auth WHERE account=$p0 AND media=1 AND archive=1",account)==1 &&
        (Customer(sql,phone)!=0 || UnmatchedNumber(sql,phone));

    // Keep unmatched files on the same pending message until the customer is known.
    // Replays cannot overwrite an existing file or rebuild explicitly cleared data.
    internal static int ReceiveDevice(ModuleDb sql,string account,string phone,string external,string stamp,
        WahaClient.Message message,bool archived,bool live=false,long? fillGeneration=null,bool fillWhenLinked=false)
    {
        bool file=message.Filename!="";
        if(file && !CanReceiveMedia(sql,account,phone))
            throw new InvalidOperationException("附件授权或客户归属已变化，请重新核对。");
        int result=Receive(sql,account,phone,external,stamp,message.FromMe,message.Body,archived,live,platform:true,
            fillGeneration:file?null:fillGeneration,fillWhenLinked:fillWhenLinked);
        if(file && result!=0)
        {
            if(message.Attachment is not {Length:>0 and <=8388608})
                throw new InvalidOperationException("附件内容不完整，未保存本批消息。");
            sql.Exec(result==1?"""
                INSERT INTO wa_waiting_media(pending,filename,attachment)
                SELECT id,$p3,$p4 FROM as_pending WHERE account=$p0 AND phone=$p1 AND external=$p2 AND message IS NULL
                """:"""
                INSERT INTO as_meta(message,filename,attachment)
                SELECT message,$p3,$p4 FROM as_pending WHERE account=$p0 AND phone=$p1 AND external=$p2
                """,account,phone,external,message.Filename,message.Attachment);
        }
        if(message.FromMe && message.Ack!=null)
            Workspace.UpdateAck(sql,account,phone,external,message.Ack);
        return result;
    }

    internal sealed class MessageConflict() : InvalidOperationException("同一会话的消息编号已用过，但时间、原文或方向不同。请核对原账号和消息编号后重试。");

    // Matching never creates a customer. Keeping the external id prevents a replay even after cleanup.
    public static int Receive(ModuleDb sql,string account,string phone,string external,string stamp,bool outgoing,string body,
        bool archived=false,bool live=false,bool backfill=false,bool platform=false,long? fillGeneration=null,bool fillWhenLinked=false)
    {
        if (!Regex.IsMatch(phone,@"\A\+?[0-9]{6,15}\z") || !DateTime.TryParseExact(stamp,
            stamp.Length==16?"yyyy-MM-dd HH:mm":"yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture,DateTimeStyles.None,out _) || string.IsNullOrWhiteSpace(body) || body.Length>16000 || body.Contains('\0') ||
            string.IsNullOrWhiteSpace(external) || external.Length>200)
            throw new ArgumentException("请检查号码、编号、时间和私聊正文。");
        Maintenance.RequireReceiver(sql,account,"assistant",phone);
        if(sql.Exec("""
            INSERT INTO as_pending(account,phone,external,stamp,outgoing,body,archived) VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6)
            ON CONFLICT(account,phone,external) DO NOTHING
            """,account,phone,external,stamp,outgoing,body,archived)==0)
        {
            if(sql.Id("""
                SELECT 1 FROM as_pending p LEFT JOIN ws_message m ON p.message=m.id
                WHERE p.account=$p0 AND p.phone=$p1 AND p.external=$p2
                AND (p.outgoing<>$p3 OR (coalesce(m.body,p.body)<>$p4 AND ($p6=0 OR NOT EXISTS(
                    SELECT 1 FROM wa_change WHERE pending=p.id))) OR (p.external GLOB 'txt:*' AND p.stamp<>$p5))
                AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=p.message)
                """,account,phone,external,outgoing,body,stamp,platform||backfill)==1)
                throw new MessageConflict();
            return 0;
        }
        var row=sql.Id("SELECT last_insert_rowid()");
        var customer=Customer(sql,phone);
        // A replay under a different connection cannot opt an older message into analysis.
        if(fillGeneration!=null)
            sql.Exec("INSERT INTO wa_fill_source(pending,generation,auto_fill) VALUES($p0,$p1,$p2)",row,fillGeneration,
                customer==0 && fillWhenLinked);
        if(customer==0)
        {
            if(live && !outgoing)sql.Exec("INSERT INTO wa_waiting_unread(pending) VALUES($p0)",row);
            return 1;
        }
        Link(sql,customer,row,account,stamp,outgoing,body,external,live,backfill);
        return 2;
    }

    // Exact numbers remain the only link key. An unresolved archived owner can
    // exist even before the first private message. A CRM merge resolves that hold.
    internal const string UnresolvedOwner="""
        EXISTS(SELECT 1 FROM ws_customer old LEFT JOIN crm_profile prior ON prior.customer=old.id
            WHERE old.phone=c.phone AND old.archived=1 AND prior.merged_into IS NULL)
        """;

    // A second spelling never authorizes automatic enrichment, even when the
    // exact international number has its own active record.
    internal const string UniqueProfile="""
        NOT EXISTS(SELECT 1 FROM ws_customer other WHERE other.archived=0 AND other.id<>c.id
            AND other.phone<>'' AND other.phone IN (ltrim(c.phone,'+'),'+'||ltrim(c.phone,'+')))
        """;

    // Both the reception grant and the final insert must agree on the original owner.
    internal const string EligiblePhone=$"""
        c.phone<>'' AND c.archived=0
        AND NOT {Maintenance.ExcludedCustomer} AND NOT {UnresolvedOwner}
        AND coalesce((SELECT t.customer FROM as_pending p JOIN ws_message m ON m.id=p.message
            JOIN ws_thread t ON t.id=m.thread WHERE p.phone=c.phone AND p.message IS NOT NULL ORDER BY p.id LIMIT 1),c.id)=c.id
        """;
    internal static int Customer(ModuleDb sql,string phone) => (int)sql.Id(
        "SELECT id FROM ws_customer c WHERE c.phone=$p0 AND "+EligiblePhone,phone);

    static void Link(ModuleDb sql,int customer,long row,string account,string stamp,bool outgoing,string body,string external,bool live=false,bool backfill=false)
    {
        sql.Exec("INSERT OR IGNORE INTO ws_thread(customer,account) VALUES($p0,$p1)",customer,account);
        var thread=sql.Id("SELECT id FROM ws_thread WHERE customer=$p0 AND account=$p1",customer,account);
        var message=sql.Id("""
            INSERT INTO ws_message(thread,outgoing,body,translation,stamp) VALUES($p0,$p1,$p2,'',$p3) RETURNING id
            """,thread,outgoing,body,stamp);
        sql.Exec("UPDATE as_pending SET message=$p1,body='' WHERE id=$p0",row,message);
        if(backfill)return; // A requested earlier page cannot replace the latest preview, even within one second.
        if(live)
        {
            // A live attachment may finish after a newer text. Count it without moving the preview back.
            Workspace.RecordLocal(sql,thread,message,outgoing,clearDraft:false);
            return;
        }
        bool quiet=outgoing || external.StartsWith("wa:",StringComparison.Ordinal) || external.StartsWith("txt:",StringComparison.Ordinal);
        int updated=sql.Exec("""
            UPDATE ws_thread SET last_message=$p1,unread=CASE WHEN $p2 THEN unread ELSE 1 END WHERE id=$p0
            AND (last_message IS NULL OR $p3>=(SELECT stamp FROM ws_message WHERE id=last_message))
            """,thread,message,quiet,stamp);
        if(!quiet && updated==1) Workspace.CountIncoming(sql,thread);
    }

    // Page over distinct waiting numbers before checking ownership. An empty
    // page of matches must not hide later conversations behind unmatched ones.
    internal static List<(string Phone,bool Matched)> WaitingPage(ModuleDb sql,string account,bool directory,string after,int limit)
    {
        string source=directory?$"""
            SELECT w.phone {Workspace.DirectoryRows} AND w.account=$p0 AND w.key>'directory:'||$p1
            ORDER BY w.key LIMIT $p2
            """:"""
            SELECT phone FROM as_pending INDEXED BY as_waiting
            WHERE account=$p0 AND message IS NULL AND phone>$p1 GROUP BY phone ORDER BY phone LIMIT $p2
            """;
        return sql.Rows($"""
            SELECT p.phone,EXISTS(SELECT 1 FROM ws_customer c WHERE c.phone=p.phone AND c.archived=0)
            FROM ({source}) p ORDER BY p.phone
            """,r=>(r.GetString(0),r.GetBoolean(1)),account,after,limit);
    }

    // The customer may have been filed by a monitor while this assistant was paused.
    internal static void Relink(ModuleDb sql,string account)
    {
        Workspace.RelinkDirectory(sql,account);
        var phones=sql.Rows("""
            SELECT DISTINCT p.phone FROM as_pending p INDEXED BY as_waiting JOIN ws_customer c ON c.phone=p.phone
            WHERE p.account=$p0 AND p.message IS NULL AND c.archived=0 AND c.phone<>''
            """,r=>r.GetString(0),account);
        foreach(var phone in phones) LinkPending(sql,phone,account);
    }

    public static int LinkPending(ModuleDb sql,string phone,string account="")
    {
        if(phone=="")return 0;
        Workspace.LinkPrivateDirectory(sql,phone,account);
        if(sql.Id("SELECT 1 FROM as_pending INDEXED BY as_waiting WHERE message IS NULL AND phone=$p0 LIMIT 1",phone)==0)return 0;
        var customer=Customer(sql,phone);
        if(customer==0)return 0;

        // The caller holds the write transaction. Only select IDs and flags here, never all the
        // message bodies or attachments. Preserve the same tie order across assistants and pages.
        int before=checked((int)sql.Id("SELECT max(id) FROM ws_message")),next=before;
        var pending=sql.Rows("""
            SELECT p.id,p.account,f.auto_fill,
                NOT p.outgoing AND (u.pending IS NOT NULL OR (p.external NOT GLOB 'wa:*' AND
                    p.external NOT GLOB 'txt:*' AND p.stamp>=coalesce(last.stamp,'')))
            FROM as_pending p INDEXED BY as_waiting LEFT JOIN wa_waiting_unread u ON u.pending=p.id
            LEFT JOIN maintenance_account m ON m.code=p.account
            LEFT JOIN wa_fill_source f ON f.pending=p.id AND f.generation=m.generation
            LEFT JOIN ws_thread t ON t.customer=$p2 AND t.account=p.account
            LEFT JOIN ws_message last ON last.id=t.last_message
            WHERE p.phone=$p0 AND p.message IS NULL AND ($p1='' OR p.account=$p1)
              AND (m.code IS NULL OR m.enabled=1 AND m.scope='all' AND m.binding<>'' AND m.role='assistant')
              AND ((p.archived=0 AND p.external NOT GLOB 'wa:*' AND p.external NOT GLOB 'txt:*')
                OR EXISTS(SELECT 1 FROM as_auth h WHERE h.account=p.account AND h.archive=1))
            ORDER BY p.stamp,p.id
            """,r=>(id:r.GetInt64(0),account:r.GetString(1),suggest:!r.IsDBNull(2),
                autoFill:!r.IsDBNull(2) && r.GetBoolean(2),unread:r.GetBoolean(3),message:checked(++next)),
            phone,account,customer);
        if(pending.Count==0)return 0;
        var owners=pending.GroupBy(p=>p.account).ToArray();
        foreach(var owner in owners)
            sql.Exec("INSERT OR IGNORE INTO ws_thread(customer,account) VALUES($p0,$p1)",customer,owner.Key);
        foreach(var page in pending.Chunk(256))
            MovePending(sql,customer,JsonSerializer.Serialize(page.Select(p=>p.id)),page[0].message);

        // Transfer the draft and update each preview only once. A delayed live arrival counts
        // as unread even when an existing message is newer. Backfilled WA history stays quiet.
        foreach(var owner in owners)
        {
            var thread=sql.Id("SELECT id FROM ws_thread WHERE customer=$p0 AND account=$p1",customer,owner.Key);
            int unread=owner.Count(p=>p.unread);
            sql.Exec("""
                UPDATE ws_thread SET last_message=CASE WHEN
                    (SELECT stamp FROM ws_message WHERE id=$p1)<(SELECT stamp FROM ws_message WHERE id=last_message)
                    THEN last_message ELSE $p1 END,unread=CASE WHEN $p2>0 THEN 1 ELSE unread END WHERE id=$p0
                """,thread,owner.Last().message,unread);
            if(unread>0)sql.Exec("""
                INSERT INTO as_pref(thread,unread_count) VALUES($p0,$p1)
                ON CONFLICT(thread) DO UPDATE SET unread_count=unread_count+$p1
                """,thread,unread);
            Workspace.LinkWaiting(sql,owner.Key,phone,thread);
            // Only an interrupted device send needs the extra key, owner and payload
            // checks. Do this after moving both the original operation and its echo.
            if(sql.Id("""
                SELECT 1 FROM wa_delivery WHERE account=$p0 AND peer=$p1
                AND phase IN ('sending','unknown') AND operation GLOB 'device:*' LIMIT 1
                """,owner.Key,phone)==1)
                foreach(var receipt in sql.Rows("""
                    SELECT p.external,d.ack FROM wa_delivery d JOIN as_pending p ON p.message=d.message
                    WHERE d.thread=$p0 AND d.message>$p1 AND d.ack>0
                    """,r=>(external:r.GetString(0),ack:r.GetInt32(1)),thread,before))
                    Workspace.UpdateAck(sql,owner.Key,phone,receipt.external,receipt.ack);
            if(owner.Any(p=>p.suggest))SuggestReceived(sql,owner.Key,phone,before);
        }
        if(pending.Any(p=>p.autoFill))FillLinked(sql,customer,before);
        sql.Log("关联已有私聊",pending.Count+" 条");
        return pending.Count;
    }

    // Each page uses one consecutive ID range. Keeping as_pending IDs preserves external
    // deduplication, quote references, delivery state and the original autofill grants.
    static void MovePending(ModuleDb sql,int customer,string ids,int first)
    {
        sql.Exec("""
            INSERT INTO ws_message(id,thread,outgoing,body,translation,stamp)
            SELECT $p1+j.key,t.id,p.outgoing,p.body,'',p.stamp
            FROM json_each($p0) j CROSS JOIN as_pending p ON p.id=j.value
            JOIN ws_thread t ON t.customer=$p2 AND t.account=p.account;
            UPDATE as_pending SET message=$p1+j.key,body='' FROM json_each($p0) j WHERE as_pending.id=j.value;
            INSERT INTO as_meta(message,filename,attachment)
            SELECT $p1+j.key,f.filename,f.attachment FROM json_each($p0) j CROSS JOIN wa_waiting_media f ON f.pending=j.value;
            INSERT INTO wa_delivery(thread,account,peer,phase,message,ack)
            SELECT m.thread,p.account,p.phone,'observed',m.id,a.ack FROM json_each($p0) j
            CROSS JOIN wa_pending_ack a ON a.pending=j.value JOIN as_pending p ON p.id=a.pending AND p.outgoing=1
            JOIN ws_message m ON m.id=p.message;
            DELETE FROM wa_waiting_media WHERE pending IN (SELECT value FROM json_each($p0));
            DELETE FROM wa_waiting_unread WHERE pending IN (SELECT value FROM json_each($p0));
            DELETE FROM wa_pending_ack WHERE pending IN (SELECT value FROM json_each($p0));
            """,ids,first,customer);
    }

    static string ImportPhone(JsonElement args)
    {
        var phone=string.Concat(args.Text("phone",40).Where(c=>!" ()-.".Contains(c)));
        if(!Regex.IsMatch(phone,@"\A\+?[0-9]{6,15}\z")) throw new ArgumentException("请核对对方号码。");
        return phone;
    }

    internal sealed record ImportTarget(int id,string name);
    internal static ImportTarget Destination(ModuleDb sql,string phone)
    {
        int id=Customer(sql,phone);
        return new(id,id==0?"":(string)sql.Scalar("SELECT name FROM ws_customer WHERE id=$p0",id)!);
    }

    static object Import(ModuleDb sql,JsonElement args)
    {
        var account=Required(args.Text("account",30));
        CheckBinding(sql,args,account);
        var phone=ImportPhone(args);
        if(args.TryGetProperty("destination",out var dest) && Destination(sql,phone)!=new ImportTarget(dest.Int("id"),dest.Text("name")))
            throw new InvalidOperationException("此号码的客户归属或姓名已变化，请返回修改并重新预览。");
        if(sql.Id("SELECT archive FROM as_auth WHERE account=$p0",account)!=1)
            throw new InvalidOperationException("请先单独开启此助理的私聊归档。");
        if(!args.Flag("privateConfirmed") || !args.TryGetProperty("rows",out var rows) ||
            rows.ValueKind!=JsonValueKind.Array || rows.GetArrayLength() is <1 or >1000)
            throw new ArgumentException("请确认是双方身份明确的一对一私聊，每批最多 1000 条。");
        int[] counts=new int[3];
        foreach(var row in rows.EnumerateArray())
        {
            var direction=row.Text("direction");
            if(direction is not ("来信" or "回复")) throw new ArgumentException("请核对发言人，只支持「来信」和「回复」。");
            counts[Receive(sql,account,phone,row.Text("external",200),row.Text("stamp"),direction=="回复",
                row.GetProperty("body").GetString()??"",args.Flag("archived"))]++;
        }
        if(counts[1]+counts[2]>0) sql.Log("导入助理 "+account+" 的私聊",$"已关联 {counts[2]} 条，待关联 {counts[1]} 条");
        return new { duplicate=counts[0], pending=counts[1], linked=counts[2] };
    }

    static void CheckBinding(ModuleDb sql,JsonElement args,string account)
    {
        if(Maintenance.IsDeleted(sql,account) ||
            args.TryGetProperty("generation",out _) && Maintenance.Generation(sql,account)!=args.Int("generation"))
            throw new InvalidOperationException("账号绑定已变化，请重新核对来源。");
    }

    static object RetryLink(ModuleDb sql,JsonElement args)
    {
        var phone=Required(args.Text("phone",40));
        var account=args.Text("account",30);
        if(account=="")
            account=sql.Scalar("SELECT min(account) FROM as_pending WHERE phone=$p0 AND message IS NULL HAVING min(account)=max(account)",phone)
                as string ?? throw new InvalidOperationException("请从待关联记录中指定原助理。");
        CheckBinding(sql,args,account);
        if(sql.Id("SELECT 1 FROM as_pending WHERE phone=$p0 AND account=$p1 AND message IS NULL LIMIT 1",phone,account)==0)
            throw new InvalidOperationException("此会话已没有待关联的记录，请刷新后核对。");
        Maintenance.RequireReceiver(sql,account,"assistant",phone);
        int target=Customer(sql,phone);
        if(target==0 || args.Int("customerId",target)!=target)
            throw new InvalidOperationException("没有匹配的有效档案或号码归属已变化，请先核对客户。");
        return new {linked=LinkPending(sql,phone,account)};
    }

    // Keep the chat list on the pending index, independent of the size of the message history.
    static object Inbox(ModuleDb sql,JsonElement args)
    {
        var rows=sql.Rows($"""
            WITH chats AS (
                SELECT p.account,p.phone,count(*) waiting,max(p.stamp) last,count(u.pending) unread,
                    EXISTS(SELECT 1 FROM wa_waiting_draft d WHERE d.account=p.account AND d.peer=p.phone
                        AND d.generation=coalesce((SELECT generation FROM maintenance_account WHERE code=p.account),0)) draft
                FROM as_pending p INDEXED BY as_waiting LEFT JOIN wa_waiting_unread u ON u.pending=p.id
                WHERE p.message IS NULL AND ($p0='' OR p.account=$p0) AND instr(p.phone,$p1)>0
                GROUP BY p.phone,p.account
                UNION ALL
                SELECT w.account,w.phone,0,
                    CASE WHEN w.newest>0 THEN datetime(w.newest,'unixepoch','localtime') ELSE '' END,0,
                    EXISTS(SELECT 1 FROM wa_waiting_draft d WHERE d.account=w.account AND d.peer=w.phone
                        AND d.generation=w.generation)
                {Workspace.DirectoryRows}
                  AND $p3=0 AND $p5=0 AND ($p0='' OR w.account=$p0) AND instr(w.phone,$p1)>0
            ), page AS (
                SELECT *,count(*) OVER() total FROM chats WHERE ($p3=0 OR unread>0) AND ($p4=0 OR draft)
                    AND ($p5=0 OR (
                        SELECT tail.outgoing FROM as_pending tail INDEXED BY as_waiting
                        LEFT JOIN wa_pending_ack ack ON ack.pending=tail.id
                        WHERE tail.message IS NULL AND tail.phone=chats.phone AND tail.account=chats.account
                          AND (tail.outgoing=0 OR coalesce(ack.ack,1)>0)
                          AND NOT EXISTS(SELECT 1 FROM wa_change WHERE pending=tail.id AND kind='revoke')
                        ORDER BY tail.stamp DESC,tail.id DESC LIMIT 1)=0)
                ORDER BY last DESC,account,phone LIMIT 50 OFFSET $p2
            )
            SELECT c.account,c.phone,c.waiting,c.last,c.total,coalesce(p.outgoing,0),coalesce(substr(p.body,1,160),''),
                a.ack,coalesce(p.id,0),c.draft,c.unread,
                CASE WHEN c.waiting=0 THEN (SELECT generation FROM maintenance_account WHERE code=c.account) END,
                coalesce((SELECT v.id FROM {Workspace.WaitingPortraitSource} WHERE v.account=c.account AND v.peer=c.phone),0)
            FROM page c LEFT JOIN as_pending p ON p.id=(
                SELECT id FROM as_pending INDEXED BY as_waiting WHERE message IS NULL AND phone=c.phone AND account=c.account
                    AND stamp=c.last ORDER BY id DESC LIMIT 1)
            LEFT JOIN wa_pending_ack a ON a.pending=p.id AND p.outgoing=1
            ORDER BY c.last DESC,c.account,c.phone
            """,r=>new {
                account=r.GetString(0),phone=r.GetString(1),waiting=r.GetInt32(2),last=r.GetString(3),
                total=r.GetInt32(4),outgoingLast=r.GetBoolean(5),preview=r.GetString(6),
                delivery=r.IsDBNull(7)?"":Workspace.DeliveryLabel("observed",r.GetInt32(7)),lastPendingId=r.GetInt32(8),hasDraft=r.GetBoolean(9),
                unread=r.GetInt32(10)>0,unreadMessages=r.GetInt32(10),
                directoryOnly=r.GetInt32(2)==0,directoryGeneration=r.IsDBNull(11)?(long?)null:r.GetInt64(11),portraitId=r.GetInt64(12)
            },args.Text("account",30),args.Text("query"),args.Int("offset"),args.Flag("unreadOnly"),args.Flag("draftOnly"),args.Flag("replyOnly"));
        return new {rows,total=rows.FirstOrDefault()?.total??0};
    }

    // One source conversation per assistant and original number. Message timestamps are not sync times.
    static object Coverage(ModuleDb sql,JsonElement args)
    {
        var account=args.Text("account",30);
        var filter=args.Text("kind") switch {
            "waiting"=>"waiting>0", "archive"=>"g.archived>0", "review"=>"review>0",
            "cleared"=>"cleared>0", _=>"1"
        };
        var source=account==""?"":"WHERE p.account=$p0";
        var rows=sql.Rows($"""
            WITH grouped AS (
                SELECT p.account,p.phone,min(p.stamp) first,max(p.stamp) last,count(*) received,
                    sum(p.message IS NULL) waiting,sum(p.archived) archived,sum(p.outgoing) outgoing,
                    count(d.message) cleared,min(t.id) thread,min(t.customer) customer,max(t.customer) lastCustomer,
                    count(f.id) FILTER(WHERE f.result IS NULL) review,
                    count(f.id) FILTER(WHERE f.result='accept') accepted,
                    count(f.id) FILTER(WHERE f.result='keep') rejected
                FROM as_pending p
                LEFT JOIN ws_message m ON m.id=p.message LEFT JOIN ws_thread t ON t.id=m.thread AND t.account=p.account
                LEFT JOIN maintenance_cleared d ON d.message=p.message
                LEFT JOIN as_fact f ON f.message=p.message
                {source} GROUP BY p.account,p.phone
            ), matches AS (
                SELECT g.*,coalesce(c.name,'') name,coalesce(c.archived,0) inactive,
                    coalesce(a.generation,0) generation,coalesce(n.id,0) target,
                    CASE WHEN a.binding='' THEN '账号已撤权，仅保留历史'
                         WHEN a.enabled=0 THEN '账号已停用'
                         WHEN a.scope='none' THEN '账号已暂停接收'
                         WHEN EXISTS(SELECT 1 FROM crm_excluded WHERE phone IN (ltrim(g.phone,'+'),'+'||ltrim(g.phone,'+'))) THEN '号码已被全局排除'
                         WHEN c.archived=1 THEN '原客户已移入回收站'
                         WHEN c.phone<>g.phone OR g.customer<>g.lastCustomer THEN '号码归属有变，保留原会话'
                         WHEN waiting=0 THEN ''
                         WHEN n.id IS NULL AND g.phone IN (SELECT old.phone FROM ws_customer old WHERE old.archived=1)
                            THEN '同号档案在回收站'
                         WHEN n.id IS NULL THEN '尚未找到同号客户'
                         WHEN n.id<>(SELECT t.customer FROM as_pending p JOIN ws_message m ON m.id=p.message
                            JOIN ws_thread t ON t.id=m.thread WHERE p.phone=g.phone AND p.message IS NOT NULL ORDER BY p.id LIMIT 1)
                            THEN '原记录归属其他客户，请先核实号码'
                         WHEN g.archived>0 AND coalesce(h.archive,0)=0 THEN '请复核私聊归档授权'
                         ELSE '' END reason
                FROM grouped g LEFT JOIN ws_customer c ON c.id=g.customer
                LEFT JOIN ws_customer n ON n.phone=g.phone AND n.archived=0
                LEFT JOIN maintenance_account a ON a.code=g.account
                LEFT JOIN as_auth h ON h.account=g.account
                WHERE ({filter}) AND instr(lower(g.phone||' '||coalesce(c.name,'')),lower($p1))
            )
            SELECT account,phone,first,last,received,waiting,matches.archived,outgoing,cleared,coalesce(thread,0),
                coalesce(customer,0),name,inactive,generation,target,reason,review,accepted,rejected,
                count(*) OVER(),sum(received) OVER(),sum(waiting) OVER(),sum(matches.archived) OVER(),sum(cleared) OVER()
            FROM matches ORDER BY last DESC,account,phone LIMIT 50 OFFSET $p2
            """,r=>new {
                account=r.GetString(0),phone=r.GetString(1),first=r.GetString(2),last=r.GetString(3),received=r.GetInt32(4),
                waiting=r.GetInt32(5),archived=r.GetInt32(6),outgoing=r.GetInt32(7),cleared=r.GetInt32(8),threadId=r.GetInt32(9),
                customerId=r.GetInt32(10),name=r.GetString(11),inactive=r.GetBoolean(12),generation=r.GetInt32(13),
                target=r.GetInt32(14),reason=r.GetString(15),review=r.GetInt32(16),accepted=r.GetInt32(17),rejected=r.GetInt32(18),
                total=r.GetInt32(19),messages=r.GetInt32(20),pending=r.GetInt32(21),archives=r.GetInt32(22),removed=r.GetInt32(23),canRegister=false
            },account,args.Text("query"),args.Int("offset"));
        var batch=sql.Rows("""
            SELECT stamp,state,reason,received,applied,pending,skipped,generation,
                CASE WHEN digest GLOB 'wa:*' THEN file WHEN folder<>'' THEN '目录接收' ELSE '文件接收' END
            FROM auto_batch
            WHERE account=$p0 AND account<>'' AND generation=coalesce((SELECT generation FROM maintenance_account WHERE code=$p0),0)
            ORDER BY id DESC LIMIT 1
            """,r=>new {stamp=r.GetString(0),state=r.GetString(1),reason=r.GetString(2),received=r.GetInt32(3),
                applied=r.GetInt32(4),pending=r.GetInt32(5),skipped=r.GetInt32(6),generation=r.GetInt32(7),source=r.GetString(8)},account).SingleOrDefault();
        return new {rows,total=rows.FirstOrDefault()?.total??0,batch};
    }

    static object Pending(ModuleDb sql,JsonElement args)
    {
        bool exact=args.Text("phone")!="" && args.Text("account")!="";
        bool all=args.Flag("all");
        var source=exact?"p.account=$p0 AND p.phone=$p1":"($p0='' OR p.account=$p0) AND ($p1='' OR p.phone=$p1)";
        var filter=$"""
             FROM as_pending p {(all?"":"INDEXED BY as_waiting")}
             LEFT JOIN ws_message m ON m.id=p.message LEFT JOIN ws_thread t ON t.id=m.thread
             LEFT JOIN ws_customer c ON t.customer=c.id
             WHERE {source} {(all?"":"AND p.message IS NULL")} AND instr(p.phone,$p2)
            """;
        if(exact)
        {
            if(args.Flag("archivedOnly"))filter+=" AND p.archived=1";
            filter+=args.Text("direction") switch {
                "in"=>" AND p.outgoing=0", "out"=>" AND p.outgoing=1", _=>""
            };
            if(args.Text("text",120)!="")filter+="""
                 AND (instr(lower(p.external),lower($p3)) OR
                    (NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=p.message)
                        AND instr(lower(coalesce(m.body,p.body)),lower($p3))))
                """;
        }
        // Freeze the ID boundary while paging. Newly inserted history can have
        // any timestamp, so a timestamp bound alone would still shift offsets.
        int through=exact&&!all?args.Int("through"):0;
        if(through>0)filter+=" AND p.id<=$p4";
        object[] values=[args.Text("account"),args.Text("phone"),args.Text("query"),args.Text("text",120),through];
        var rows=sql.Rows("""
            SELECT p.id,p.account,p.phone,p.external,p.stamp,p.outgoing,coalesce(m.body,p.body),p.archived,
                coalesce(m.thread,0),coalesce(c.name,''),coalesce(c.archived,0),
                coalesce((SELECT generation FROM maintenance_account WHERE code=p.account),0),
                EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=p.message),coalesce(m.translation,''),
                CASE WHEN p.outgoing=1 THEN CASE WHEN p.message IS NULL
                    THEN (SELECT ack FROM wa_pending_ack WHERE pending=p.id)
                    ELSE (SELECT ack FROM wa_delivery WHERE message=p.message) END END,
                coalesce((SELECT filename FROM wa_waiting_media WHERE pending=p.id),''),
                NOT EXISTS(SELECT 1 FROM wa_change WHERE pending=p.id AND (kind='revoke' OR preserved=1))
            """+filter+" ORDER BY p.stamp DESC,p.id DESC LIMIT 50 OFFSET $p5",
            r=>new {id=r.GetInt32(0),account=r.GetString(1),phone=r.GetString(2),external=r.GetString(3),stamp=r.GetString(4),
                outgoing=r.GetBoolean(5),body=r.GetString(6),archived=r.GetBoolean(7),threadId=r.GetInt32(8),name=r.GetString(9),inactive=r.GetBoolean(10),
                generation=r.GetInt32(11),cleared=r.GetBoolean(12),translation=r.GetString(13),canRegister=false,
                delivery=r.IsDBNull(14)?"":Workspace.DeliveryLabel("observed",r.GetInt32(14)),filename=r.GetString(15),
                canQuote=r.GetBoolean(16)&&r.GetString(15)==""&&r.GetString(3).StartsWith("wa:",StringComparison.Ordinal)&&
                    DirectClient.ReferenceKey(r.GetString(3),r.GetString(2),r.GetBoolean(5))!=null},
            [..values,args.Int("offset")]);
        int last=args.Int("lastPendingId");
        long latestPendingId=exact&&!all?sql.Id("""
            SELECT max(id) FROM as_pending INDEXED BY as_waiting
            WHERE account=$p0 AND phone=$p1 AND message IS NULL
            """,values[0],values[1]):0;
        string account=args.Text("account"),phone=args.Text("phone");
        bool directoryOnly=exact&&!all&&latestPendingId==0&&Workspace.HasDirectory(sql,account,phone);
        long linkedThread=exact&&!all&&latestPendingId==0&&!directoryOnly?
            (last>0?LinkedThread(sql,last,account,phone):Workspace.DirectoryThread(sql,account,phone,args.Int("directoryGeneration",-1))):0;
        bool deleted=exact && Maintenance.IsDeleted(sql,account);
        long replyHead=latestPendingId>0?Workspace.WaitingHead(sql,account,phone):0;
        var composer=latestPendingId>0||directoryOnly?Workspace.WaitingComposer(sql,account,phone,deleted):null;
        bool unread=latestPendingId>0 && sql.Id("""
            SELECT 1 FROM as_pending p INDEXED BY as_waiting JOIN wa_waiting_unread u ON u.pending=p.id
            WHERE p.account=$p0 AND p.phone=$p1 AND p.message IS NULL LIMIT 1
            """,values[0],values[1])!=0;
        long portraitId=composer!=null?Workspace.WaitingPortraitId(sql,account,phone):0;
        return new {rows,total=sql.Id("SELECT count(*)"+filter,values),linkedThread,latestPendingId,replyHead,directoryOnly,composer,unread,deleted,portraitId};
    }

    internal static long LinkedThread(ModuleDb sql,int last,string account,string phone)=>sql.Id($"""
            SELECT t.id FROM as_pending p JOIN ws_message m ON m.id=p.message
            JOIN ws_thread t ON t.id=m.thread AND t.account=p.account
            JOIN ws_customer c ON c.id=t.customer AND c.phone=p.phone
            WHERE p.id=$p0 AND p.account=$p1 AND p.phone=$p2 AND {EligiblePhone}
              AND NOT EXISTS(SELECT 1 FROM as_pending INDEXED BY as_waiting WHERE account=$p1 AND phone=$p2 AND message IS NULL)
            """,last,account,phone);

    // Local hints can be broader than the explicit questions allowed for unattended review.
    record Hint(string Field,string Value,string Reason,int? Question=null);
    static string NumericAnswer(string reply)
    {
        string normalized=Regex.Replace(reply,"[०-९０-９]",m=>char.GetNumericValue(m.Value[0]).ToString(CultureInfo.InvariantCulture));
        return Regex.Replace(normalized,"^([一二两三四五六七八九]?十[一二三四五六七八九]?|[一二两三四五六七八九])(?=[年岁])",m=>{
            static int Digit(string s)=>s=="两"?2:"〇一二三四五六七八九".IndexOf(s,StringComparison.Ordinal);
            var parts=m.Value.Split('十');
            int value=parts.Length==1?Digit(parts[0]):10*(parts[0]==""?1:Digit(parts[0]))+(parts[1]==""?0:Digit(parts[1]));
            return value.ToString(CultureInfo.InvariantCulture);
        });
    }

    static string ExplicitQuestion(string question)
    {
        var q=question.Trim().ToLowerInvariant().TrimStart('¿').TrimEnd('?','？','।','。').TrimEnd();
        if(q.StartsWith("请问",StringComparison.Ordinal))q=q[2..].TrimStart('，',',',' ');
        q=q.Replace('您','你');
        return q switch
        {
            "how old are you" or "your age" or "what is your age" or "what's your age" or
            "你多大" or "你多大了" or "你几岁" or "你今年几岁" or "你的年龄" or "你的年龄是多少" or
            "आपकी उम्र क्या है" or "आपकी उम्र कितनी है" or "aapki age kya hai" or "aapki umar kya hai" or
            "aapki umar kitni hai" or "cuántos años tienes" or "quantos anos você tem" => "age",
            "where do you live" or "which city" or "what city" or "which city do you live in" or "what city do you live in" or
            "你住在哪里" or "你住在哪个城市" or "你住在哪座城市" or "你在哪个城市" or "你的所在地" or
            "आप कहाँ रहते हैं" or "आप कहाँ रहती हैं" or "आप कहां रहते हैं" or "आप किस शहर में रहते हैं" or
            "aap kahan rehte hain" or "aap kis city mein rehte hain" or "aap kis shahar mein rehte hain" or
            "en qué ciudad vives" or "em que cidade você mora" => "city",
            "what do you do" or "what do you do for work" or "your job" or "what is your job" or "what is your occupation" or
            "what is your profession" or "你的职业" or "你的职业是什么" or "你做什么工作" or "你是做什么工作的" or
            "आप क्या काम करते हैं" or "आप क्या काम करती हैं" or "आपका पेशा क्या है" or
            "aap kya kaam karte hain" or "aap kya kaam karte ho" or "aapka profession kya hai" or
            "cuál es tu profesión" or "qual é a sua profissão" => "job",
            "how long have you been investing" or "how long have you been trading stocks" or "how many years have you been investing" or
            "你入市多少年了" or "你入市多久了" or "你投资多久了" or "你炒股几年了" or "投资年限是几年" or
            "आप कब से निवेश कर रहे हैं" or "आप कितने साल से निवेश कर रहे हैं" or "आप कितने साल से निवेश कर रही हैं" or
            "aap kitne saal se invest kar rahe hain" or "aap kab se invest kar rahe ho" or
            "cuántos años llevas invirtiendo" or "há quantos anos você investe" => "years",
            "are you an investor" or "are you a stock investor" or "are you an equity investor" or
            "do you invest in stocks" or "do you trade stocks" or "क्या आप निवेशक हैं" or "क्या आप शेयर बाजार में निवेश करते हैं" or
            "kya aap investor hain" or "kya aap investor ho" or "eres inversionista" or "você é investidor" => "investor",
            _ when Regex.IsMatch(q,"^你?(目前|现在)?((是|是不是|是否是|是否为)(股民|投资者|投资人)吗?|炒股吗)$") => "investor",
            _ => ""
        };
    }

    // A local match for a keyword alone is not permission to send or apply it.
    internal static bool ExplicitPair(string field,string question,string answer)
    {
        if(field=="" || ExplicitQuestion(question)!=field) return false;
        if(answer.StartsWith('>'))
        {
            int end=answer.IndexOf('\n');
            if(end<2 || answer[1..end].Trim()!=question) return false;
            answer=answer[(end+1)..].Trim();
        }
        if(Inspect(question,answer,"") is not Hint hint || hint.Field!=field)return false;
        // Age, duration and investor replies already have anchored numeric or yes/no patterns.
        if(field is not ("city" or "job")) return true;
        string value=hint.Value.ToLowerInvariant();
        const string unclear=@"\b(maybe|or|and|not|don['’]t|unknown|none|nothing|prefer|unsure|probably|perhaps|other|here|later|"+
            @"my|we|our|their|call|whatsapp|nahi|nahin|pata|shayad|no|sí|sim|não|ou|quizás|talvez)\b|"+
            @"[他她或]|不[知是太清想方便确详]|可能|也许|没有|转发|家人|保密|暂无|未填|再说|待补|未知|联系|"+
            @"शायद|पता नहीं|नहीं|लेकिन|और |या |वह |मित्र";
        return Regex.IsMatch(value,@"\A\p{L}[\p{L}\p{M}’' -]{1,59}\z") && value.Count(c=>c==' ')<=4 &&
            !Regex.IsMatch(value,unclear);
    }

    static Hint? Inspect(string question,string reply,string earlier)
    {
        string q=question.Trim().ToLowerInvariant(), a=reply.Trim().TrimEnd('.','。','!','！','।').TrimEnd();
        if(a.Length is 0 or >120 || a.Contains('?') || a.Contains('？')) return null;
        var moved=Regex.Match(a,@"^I moved to ([\p{L} ]+?) last month$",RegexOptions.IgnoreCase);
        if(moved.Success) return new("city",moved.Groups[1].Value,"客户自述搬迁，请核对现居地");
        if(Regex.IsMatch(a,"^我(是|不是)(股民|投资人|投资者)$"))
            return new("investor",a.StartsWith("我不是",StringComparison.Ordinal)?"否":"是","客户本人明确说明");
        if(q=="" || Regex.IsMatch(q,"worked|working|工作多久|工作几年|कितने साल से काम")) return null;
        if(Regex.IsMatch(q+" "+a,@"\b(he|she|his|her|they|their|friend|brother|sister|child|son|daughter|father|mother|forwarded|dost|bhai)\b|दोस्त|भाई|बहन|पिता|बेट[ाी]|转发|朋友|同事|孩子|父亲|母亲|同学|丈夫|妻子|他[是的住]|她[是的住]",RegexOptions.IgnoreCase))
            return null;
        string field=ExplicitQuestion(q);
        bool city=field=="city" || Regex.IsMatch(q,"where do you live|which city|what city|所在地|住在|哪[个座]城市|कहाँ रहते|कहां रहते|किस शहर|kis (city|shahar)");
        bool job=field=="job" || Regex.IsMatch(q,"occupation|profession|what do you do|your job|职业|做什么工作|क्या काम|kya kaam");
        bool ageQuestion=field=="age" || Regex.IsMatch(q,"how old are you|your age|年龄|多大|几岁|उम्र|aapki (age|umar)");
        bool duration=field=="years" || Regex.IsMatch(q,"invest|trad|stock|投资|炒股|入市|निवेश") &&
            Regex.IsMatch(q,"how long|years|多久|几年|多少年|年限|कितने साल|कब से|kitne saal|kab se");
        if(earlier!="" || q.Count(c=>c is '?' or '？')>1 || new[]{city,job,ageQuestion,duration}.Count(x=>x)>1)
            return new("","", ("多条提问，需人工指定资料项和答案。 "+earlier).Trim());
        if(duration)
        {
            var years=Regex.Match(NumericAnswer(a),@"^([1-9][0-9]?)\s*(years?|yrs?|saal|साल|वर्ष|年了?|años?|anos?)$",RegexOptions.IgnoreCase);
            if(years.Success) return new("years",years.Groups[1].Value+" 年","明确回答投资时长");
        }
        if(Regex.IsMatch(a,"^(yes|no|ok|nahi|haan|हां|thanks?|thank you|hello|hi|not sure|n/?a|不知道|不确定|谢谢|好的|你好|是|否|हाँ|नहीं)$",RegexOptions.IgnoreCase) &&
            field!="investor") return null;
        if(Regex.IsMatch(a,"^(maybe|unknown|none|no idea|not yet|not now|not applicable|i don.t know|不清楚|暂不透露|可能|不方便|没有|पता नहीं|शायद)$",RegexOptions.IgnoreCase)) return null;
        if(city &&
            Regex.IsMatch(a,@"^[\p{L}\p{M} .-]{2,60}$"))
            return new("city",a=="मुंबई"?"Mumbai":Regex.Replace(a,"^I live in ","",RegexOptions.IgnoreCase),a=="मुंबई"?"现居孟买":"居住地问答");
        if(job && a.Any(char.IsLetter))
            return new("job",a,"职业问答");
        if(ageQuestion)
        {
            var age=Regex.Match(NumericAnswer(a),@"^([1-9][0-9]?|1[0-1][0-9]|120)\s*(years old|岁|साल|वर्ष|saal|años?|anos?)?$",RegexOptions.IgnoreCase);
            if(age.Success) return new("age",age.Groups[1].Value,"年龄问答");
        }
        if(field=="investor")
        {
            if(a.ToLowerInvariant() is "yes" or "是" or "是的" or "对" or "对的" or "हाँ" or "हां" or "haan" or "sí" or "sim") return new("investor","是","客户明确肯定");
            if(a.ToLowerInvariant() is "no" or "否" or "不是" or "不是的" or "不炒股" or "नहीं" or "nahi" or "nahin" or "não") return new("investor","否","客户明确否定");
        }
        return null;
    }

    // Locate evidence by the original conversation order, independently of import order or scan pages.
    static Hint? Evidence(ModuleDb sql,int thread,string stamp,int id,string body,long? fillGeneration=null)
    {
        if(body.Length>700) return null;
        var direct=Inspect("",body,"");
        if(direct!=null) return direct;
        string quote="",reply=body;
        if(body.StartsWith('>'))
        {
            int line=body.IndexOf('\n');
            if(line<2 || line>502) return null;
            quote=body[1..line].Trim();
            reply=body[(line+1)..].Trim();
            if(quote=="") return null;
        }
        // A row-value inequality only seeks by stamp on SQLite. Split the two ranges so
        // thousands of messages imported with one timestamp still seek by id as well.
        var previous=sql.Rows($"""
            WITH earlier AS (
                SELECT id FROM (SELECT id FROM ws_message WHERE thread=$p0 AND stamp=$p1 AND id<$p2
                    AND ($p3='' OR outgoing AND body=$p3) ORDER BY id DESC LIMIT 2)
                UNION ALL
                SELECT id FROM (SELECT id FROM ws_message WHERE thread=$p0 AND stamp<$p1
                    AND ($p3='' OR outgoing AND body=$p3) ORDER BY stamp DESC,id DESC LIMIT 2)
            )
            SELECT m.id,m.stamp,m.outgoing,m.body,
                coalesce(p.account=t.account AND p.phone=c.phone AND p.outgoing=m.outgoing,1)
                AND ($p4 IS NULL OR p.id IS NULL OR EXISTS(
                    SELECT 1 FROM wa_fill_source WHERE pending=p.id AND generation=$p4)
                    OR EXISTS(SELECT 1 FROM wa_delivery WHERE message=m.id AND phase='sent'))
                AND {Workspace.AvailableEvidence}
                AND NOT EXISTS(SELECT 1 FROM as_meta WHERE message=m.id AND attachment IS NOT NULL)
            FROM earlier e CROSS JOIN ws_message m ON m.id=e.id
            JOIN ws_thread t ON t.id=m.thread JOIN ws_customer c ON c.id=t.customer
            LEFT JOIN as_pending p ON p.message=m.id
            ORDER BY m.stamp DESC,m.id DESC LIMIT 2
            """,r=>new {id=r.GetInt32(0),stamp=r.GetString(1),outgoing=r.GetBoolean(2),body=r.GetString(3),valid=r.GetBoolean(4)},
            thread,stamp,id,quote,fillGeneration);
        var q=previous.FirstOrDefault();
        if(q==null || !q.valid || !q.outgoing || q.body.Length>500 || q.body.StartsWith('>')) return null;
        if(quote!="" && previous.Count!=1) return null;
        if(quote=="" && !Close(q.stamp,stamp)) return null;
        // Local entries retain their operator's order even within the same second.
        // For backfilled messages the insertion order cannot resolve a timestamp tie.
        if((q.stamp.Length>16 || stamp.Length>16) && sql.Id("""
            SELECT 1 FROM ws_message m JOIN as_pending p ON p.message=m.id
            WHERE m.thread=$p0 AND m.stamp IN ($p1,$p2) LIMIT 1
            """,thread,q.stamp,stamp)!=0)
        {
            if(q.stamp.StartsWith(stamp,StringComparison.Ordinal) || stamp.StartsWith(q.stamp,StringComparison.Ordinal)) return null;
            if(quote=="" && sql.Id("""
                SELECT 1 FROM ws_message WHERE thread=$p0 AND stamp IN ($p1,$p2)
                AND length(stamp)>16 AND id NOT IN ($p3,$p4) LIMIT 1
                """,thread,q.stamp,stamp,q.id,id)!=0) return null;
        }
        string earlier="";
        if(quote=="" && previous.Count==2)
        {
            var prior=previous[1];
            if(prior.outgoing && prior.valid && Close(prior.stamp,q.stamp) &&
                (prior.body.IndexOfAny(['?','？'])>=0 || ExplicitQuestion(prior.body)!=""))
                earlier=$"前一问 #{prior.id} · {prior.stamp} · {prior.body}";
        }
        var hint=Inspect(q.body,reply,earlier);
        return hint==null?null:hint with {Question=q.id,Reason=quote==""?hint.Reason:"引用原问 · "+hint.Reason};

        static bool Close(string a,string b) =>
            DateTime.TryParse(a,CultureInfo.InvariantCulture,out var first) &&
            DateTime.TryParse(b,CultureInfo.InvariantCulture,out var last) &&
            (last-first).TotalMinutes is >=0 and <=5;
    }

    static object Analyze(ModuleDb sql,JsonElement args)
    {
        int thread=args.Int("threadId");
        if(thread>0) Workspace.RequireWritable(sql,thread);
        if(args.TryGetProperty("lastPendingId",out _))
        {
            string account=args.Text("account"),phone=args.Text("phone");
            if(thread<=0 || LinkedThread(sql,args.Int("lastPendingId"),account,phone)!=thread)
                throw new InvalidOperationException("私聊关联已变化，请重新核对客户。");
            Maintenance.RequireReceiver(sql,account,"assistant",phone);
        }
        return AnalyzeRange(sql,args.Int("after"),thread,args.Text("account"),int.MaxValue);
    }

    // Called inside the per-phone receive transaction. Reuse the review queue and its
    // evidence checks without creating a profile or writing to any customer fields.
    internal static void SuggestReceived(ModuleDb sql,string account,string phone,int after)
    {
        int owner=Customer(sql,phone);
        if(owner==0 || sql.Id($"SELECT 1 FROM ws_customer c WHERE c.id=$p0 AND {UniqueProfile}",owner)==0)return;
        int thread=(int)sql.Id("SELECT id FROM ws_thread WHERE customer=$p0 AND account=$p1",owner,account);
        if(thread==0)return;
        long generation=sql.Id("""
            SELECT m.generation FROM maintenance_account m JOIN as_auth h ON h.account=m.code
            WHERE m.code=$p0 AND m.enabled=1 AND m.role='assistant' AND m.binding<>'' AND m.scope='all' AND h.archive=1
            """,account);
        if(generation==0)return;
        int through=(int)sql.Id("SELECT max(id) FROM ws_message");
        int cursor=after;
        while(cursor<through)
        {
            cursor=AnalyzeRange(sql,cursor,thread,account,through,generation).after;
            if(cursor==0)break;
        }

        // History can arrive newest page first. Recheck an earlier page's answer
        // when the immediately preceding question has just arrived.
        var answers=sql.Rows("""
            SELECT DISTINCT a.id FROM ws_message q JOIN ws_message a ON a.id=(
                SELECT id FROM ws_message WHERE thread=q.thread AND stamp>q.stamp ORDER BY stamp,id LIMIT 1)
            JOIN as_pending p ON p.message=a.id AND p.external GLOB 'wa:*'
            WHERE q.id>$p0 AND q.thread=$p1 AND q.outgoing=1 AND a.id<=$p0 AND a.outgoing=0
            """,r=>r.GetInt32(0),after,thread);
        foreach(int id in answers)AnalyzeRange(sql,id-1,thread,account,id,generation);
    }

    record ScanResult(int added,int scanned,int after);
    static ScanResult AnalyzeRange(ModuleDb sql,int after,int thread,string account,int through,long? fillGeneration=null)
    {
        int added=0;
        var rows=sql.Rows($"""
            SELECT m.id,m.thread,m.stamp,m.body FROM ws_message m CROSS JOIN ws_thread t ON t.id=m.thread
            CROSS JOIN ws_customer c ON c.id=t.customer
            WHERE m.id>$p0 AND m.id<=$p3 AND m.outgoing=0 AND c.archived=0 AND ($p1=0 OR m.thread=$p1)
            AND ($p2='' OR t.account=$p2)
            AND ($p4 IS NULL OR EXISTS(SELECT 1 FROM as_pending p JOIN wa_fill_source f ON f.pending=p.id
                WHERE p.message=m.id AND f.generation=$p4))
            AND NOT {Maintenance.ExcludedCustomer}
            AND NOT EXISTS(SELECT 1 FROM maintenance_account WHERE code=t.account AND (enabled=0 OR binding='' OR role<>'assistant'))
            AND NOT EXISTS(SELECT 1 FROM as_pending p WHERE p.message=m.id AND (p.account<>t.account OR p.phone<>c.phone OR p.outgoing=1))
            AND NOT EXISTS(SELECT 1 FROM as_meta WHERE message=m.id AND attachment IS NOT NULL)
            AND NOT EXISTS(SELECT 1 FROM ws_review WHERE answer=m.id AND thread=m.thread)
            AND NOT EXISTS(SELECT 1 FROM as_fact WHERE message=m.id)
            AND {Workspace.AvailableEvidence}
            ORDER BY m.id LIMIT 250
            """,r=>new {id=r.GetInt32(0),thread=r.GetInt32(1),stamp=r.GetString(2),body=r.GetString(3)},after,thread,account,through,fillGeneration);
        foreach(var m in rows)
        {
            var hint=Evidence(sql,m.thread,m.stamp,m.id,m.body,fillGeneration);
            if(hint==null) continue;
            added+=sql.Exec("""
                INSERT INTO as_fact(message,question,field,suggestion,reason) VALUES($p0,$p1,$p2,$p3,$p4)
                """,m.id,hint.Question,hint.Field,hint.Value,hint.Reason);
        }
        return new ScanResult(added,rows.Count,rows.Count==250?rows[^1].id:0);
    }

    const string FactFrom="""
         FROM as_fact f JOIN ws_message m ON m.id=f.message
         LEFT JOIN ws_message q ON q.id=f.question AND q.thread=m.thread
         JOIN ws_thread t ON t.id=m.thread JOIN ws_customer c ON c.id=t.customer
         LEFT JOIN crm_profile p ON c.id=p.customer
         WHERE c.archived=0
        """;
    static object Facts(ModuleDb sql,JsonElement args)
    {
        var filter=FactFrom+"""
             AND ($p0='' OR t.account=$p0) AND ($p1=0 OR t.id=$p1) AND (f.result IS NOT NULL)=$p2
             AND ($p3='' OR f.field=$p3) AND instr(lower(c.name||' '||c.phone),lower($p4))
            """;
        object[] values=[args.Text("account"),args.Int("threadId"),args.Flag("done"),args.Text("field"),args.Text("query")];
        var rows=sql.Rows($"""
            SELECT f.id,m.id,f.field,f.suggestion,f.reason,coalesce(f.original,''),coalesce(f.chosen,''),
                coalesce(f.result,''),coalesce(f.decision_version=c.version,0),f.stamp,
                t.id,t.account,c.id,c.version,c.name,m.stamp,m.body,coalesce(q.stamp,''),coalesce(q.body,''),
                c.city,c.job,c.years,coalesce(p.age,''),coalesce(p.investor,''),coalesce(p.locked,0),
                {Maintenance.ExcludedCustomer},m.translation,q.id,
                f.result IS 'accept' AND f.decision_version IS NULL
            """+filter+" ORDER BY f.stamp DESC,f.id DESC LIMIT 50 OFFSET $p5",r=>new {
                id=r.GetInt32(0),messageId=r.GetInt32(1),field=r.GetString(2),suggestion=r.GetString(3),reason=r.GetString(4),
                original=r.GetString(5),chosen=r.GetString(6),result=r.GetString(7),canUndo=r.GetBoolean(8),stamp=r.GetString(9),
                threadId=r.GetInt32(10),account=r.GetString(11),customerId=r.GetInt32(12),version=r.GetInt32(13),name=r.GetString(14),
                time=r.GetString(15),answer=r.GetString(16),asked=r.GetString(17),question=r.GetString(18),city=r.GetString(19),job=r.GetString(20),
                years=r.GetString(21),age=r.GetString(22),investor=r.GetString(23),locked=r.GetBoolean(24),excluded=r.GetBoolean(25),translation=r.GetString(26),questionId=r.IsDBNull(27)?0:r.GetInt32(27),batched=r.GetBoolean(28)
            },[..values,args.Int("offset")]);
        return new {rows,total=sql.Id("SELECT count(*)"+filter,values)};
    }

    sealed record Fact(int id,int customer,int version,string phone,int thread,string field,string original,
        string result,int decision,bool locked,int message,string stamp,string body,int question,string suggestion,
        string reason,bool valid,string account,string name,string asked,string questionText,string current,
        string chosen,bool archived);

    // Retained originals still identify an accepted batch for undo, never a new candidate.
    static List<Fact> ReadFacts(ModuleDb sql,int[] ids) => sql.Rows($"""
        SELECT f.id,c.id,c.version,c.phone,t.id,f.field,coalesce(f.original,''),coalesce(f.result,''),
            coalesce(f.decision_version,0),coalesce(p.locked,0),
            m.id,m.stamp,m.body,coalesce(q.id,0),f.suggestion,f.reason,
            NOT EXISTS(SELECT 1 FROM as_pending a WHERE a.message=m.id AND (a.account<>t.account OR a.phone<>c.phone OR a.outgoing=1))
            AND (f.result IS 'accept' OR ({Workspace.AvailableEvidence}))
            AND NOT EXISTS(SELECT 1 FROM as_meta WHERE message=m.id AND attachment IS NOT NULL)
            AND NOT EXISTS(SELECT 1 FROM ws_review WHERE thread=t.id AND answer=m.id),
            t.account,c.name,coalesce(q.stamp,''),coalesce(q.body,''),
            CASE f.field WHEN 'job' THEN c.job WHEN 'city' THEN c.city WHEN 'years' THEN c.years
                WHEN 'age' THEN coalesce(p.age,'') WHEN 'investor' THEN coalesce(p.investor,'') ELSE '' END,
            coalesce(f.chosen,''),EXISTS(SELECT 1 FROM as_pending WHERE message IN (m.id,q.id)
                AND (archived OR external GLOB 'txt:*' OR external GLOB 'wa:*'))
        """+FactFrom+"""
         AND f.id IN (SELECT value FROM json_each($p0)) AND m.outgoing=0
         AND (f.question IS NULL OR q.outgoing=1 AND (q.stamp,q.id)<(m.stamp,m.id)) ORDER BY f.id
        """,r=>new Fact(r.GetInt32(0),r.GetInt32(1),r.GetInt32(2),r.GetString(3),r.GetInt32(4),
            r.GetString(5),r.GetString(6),r.GetString(7),r.GetInt32(8),r.GetBoolean(9),r.GetInt32(10),
            r.GetString(11),r.GetString(12),r.GetInt32(13),r.GetString(14),r.GetString(15),r.GetBoolean(16),
            r.GetString(17),r.GetString(18),r.GetString(19),r.GetString(20),r.GetString(21),r.GetString(22),
            r.GetBoolean(23)),JsonSerializer.Serialize(ids));


    static Hint? CheckEvidence(ModuleDb sql,Fact item)
    {
        var hint=Evidence(sql,item.thread,item.stamp,item.message,item.body);
        return item.valid && hint!=null && (hint.Question??0)==item.question && hint.Value==item.suggestion &&
            SameEvidence(sql,item.thread,item.message,item.reason,hint) ? hint : null;
    }

    static object Resolve(ModuleDb sql,JsonElement args)
    {
        var id=args.Int("id");
        var item=ReadFacts(sql,[id]).SingleOrDefault() ?? throw new InvalidOperationException("找不到对应的私聊证据。");
        Workspace.RequireWritable(sql,item.thread);
        var result=args.Text("result");
        bool undo=result=="undo";
        if(item.version!=args.Int("version") || item.customer!=args.Int("customerId") ||
           (undo ? item.version!=item.decision || item.result=="" : item.result!=""))
            throw new InvalidOperationException("资料或核对结果已变更，请重新查看。");
        if(result is not ("undo" or "keep" or "accept")) throw new ArgumentException("请选择核对操作。");
        string field=undo?item.field:args.Text("field",20,item.field);
        string chosen=undo?item.original:args.Text("value",120);
        WriteFact(sql,item,result,field,chosen,args.Flag("replace"));
        return new {id};
    }

    static void WriteFact(ModuleDb sql,Fact item,string result,string field,string chosen,bool replace=false,int batch=0)
    {
        int id=item.id;
        string original="";
        bool undo=result=="undo";
        bool write=result=="accept" || undo && item.result=="accept";
        if(write)
        {
            if(item.locked || Maintenance.IsExcluded(sql,item.phone)) throw new InvalidOperationException("资料已锁定或号码受保护。");
            if(field is not ("job" or "city" or "years" or "age" or "investor")) throw new ArgumentException("请选择资料项。");
            if(!undo && (chosen=="" || field=="age" && (!int.TryParse(chosen,out int age) || age is <1 or >120) ||
                field=="investor" && chosen is not ("是" or "否")))
                throw new ArgumentException("请检查新值，年龄应为 1 至 120 的整数，股民仅填是或否。");
            // Batch approval already checked each suggestion against its original evidence in this transaction.
            if(!undo && batch==0)
            {
                if(CheckEvidence(sql,item) is not Hint hint)
                    throw new InvalidOperationException("原问答或来源已变化，请保留原资料并回到会话核实。");
                if(field=="investor" && (hint.Field!=field || hint.Value!=chosen))
                    throw new InvalidOperationException("是否股民需有本人明确回答，请核实后再修改档案。");
                if(field=="years" && !Regex.IsMatch(chosen,@"^[1-9][0-9]?\s*年?$"))
                    throw new ArgumentException("请填写 1 到 99 的投资年数，例如 3 年。");
            }
            var profile=field is "age" or "investor";
            var source=profile?"crm_profile":"ws_customer";
            var key=profile?"customer":"id";
            if(profile) sql.Exec("INSERT OR IGNORE INTO crm_profile(customer) VALUES($p0)",item.customer);
            original=(string)sql.Scalar($"SELECT {field} FROM {source} WHERE {key}=$p0",item.customer)!;
            if(!undo && original==chosen) throw new InvalidOperationException("当前资料与新值相同，无需重复写入。");
            if(!undo && original!="" && !replace) throw new InvalidOperationException("已有资料，需明确确认替换。");
            sql.Exec($"UPDATE {source} SET {field}=$p1 WHERE {key}=$p0",item.customer,chosen);
            // Batch decisions share one customer version and must be undone together.
            if(batch==0) sql.Exec("UPDATE ws_customer SET version=version+1 WHERE id=$p0",item.customer);
            var reference=batch==0?$"核对 #{id}":$"批次 #{batch} · 核对 #{id}";
            sql.Exec("""
                INSERT INTO crm_history(customer,verb,detail) VALUES($p0,$p1,$p2)
                """,item.customer,undo?"撤销私聊补档":"私聊补档",$"{reference} · {original} → {chosen}");
        }
        sql.Exec("""
            UPDATE as_fact SET field=$p1,original=$p2,chosen=$p3,result=$p4,decision_version=$p5,
                stamp=datetime('now','localtime') WHERE id=$p0
            """,id,field,original,chosen,undo?null:result,undo||batch!=0?null:item.version+(write?1:0));
        sql.Exec("""
            INSERT INTO ws_activity(stamp,verb,detail,thread,category) VALUES($p0,$p1,$p2,$p3,$p4)
            """,Stamp(),undo?"撤销补档核对":write?"确认私聊补档":"保留原资料","核对 #"+id,item.thread,write&&!undo?"enriched":"message");
    }

    static object LocalTranslations(ModuleDb sql,JsonElement args,int thread)
    {
        Workspace.RequireIdentity(sql,args);
        Workspace.RequireWritable(sql,thread);
        var account=Account(sql,thread);
        var mode=sql.Scalar("SELECT mode FROM as_auth WHERE account=$p0",account) as string;
        if(mode=="关闭") throw new InvalidOperationException("此助理的翻译已关闭，请在「助理授权」修改。");
        int outgoing=mode=="只发"?1:mode=="只收"?0:-1;
        int message=args.Int("messageId");
        const string eligible=$"""
             WHERE m.thread=$p0 AND ($p1<0 OR m.outgoing=$p1) AND m.translation=''
             AND {CurrentText}
            """;
        if(args.Flag("apply"))
        {
            var value=Required(args.Text("value",16000));
            if(sql.Exec("UPDATE ws_message AS m SET translation=$p4"+eligible+
                " AND m.id=$p2 AND m.body=$p3",thread,outgoing,message,args.Text("text",16000),value)!=1)
                throw new InvalidOperationException("原文、译文或翻译偏好已变化，请重新检查。");
            return new {id=message};
        }
        var rows=sql.Rows("SELECT m.id,m.stamp,m.outgoing,m.body FROM ws_message m"+eligible+"""
             AND ($p2=0 OR m.id=$p2) AND ($p3=0 OR m.id<$p3) ORDER BY m.id DESC LIMIT 11
            """,r=>new {id=r.GetInt32(0),stamp=r.GetString(1),outgoing=r.GetBoolean(2),text=r.GetString(3)},
            thread,outgoing,message,args.Int("before"));
        if(rows.Count==0) return new {rows,before=0};
        var translations=TranslationMemory(sql,thread,rows.Select(x=>x.text));
        return new {rows=rows.Take(10).Select(m=>new {m.id,m.stamp,m.text,m.outgoing,
            suggestion=translations.GetValueOrDefault((m.outgoing,m.text),"")}),before=rows.Count>10?rows[9].id:0};
    }

    static object Memory(ModuleDb sql,JsonElement args,int thread)
    {
        Account(sql,thread);
        var text=Required(args.Text("text",16000));
        var translation=sql.Scalar($"""
            SELECT translation FROM ws_message m WHERE thread=$p0 AND body=$p1 AND translation<>''
            AND outgoing=$p2 AND {CurrentText} ORDER BY stamp DESC,id DESC LIMIT 1
            """,thread,text,args.Flag("outgoing",true));
        return new {translation};
    }

    static object Tools(ModuleDb sql,int thread,bool includePhoto=true)
    {
        var account=Account(sql,thread);
        return new {
            age=sql.Scalar("SELECT age FROM crm_profile p JOIN ws_thread t ON t.customer=p.customer WHERE t.id=$p0",thread),
            investor=sql.Scalar("SELECT investor FROM crm_profile p JOIN ws_thread t ON t.customer=p.customer WHERE t.id=$p0",thread),
            photo=includePhoto?sql.Scalar("SELECT avatar_data FROM crm_profile p JOIN ws_thread t ON t.customer=p.customer WHERE t.id=$p0",thread):null,
            pinned=sql.Id("SELECT pinned FROM as_pref WHERE thread=$p0",thread)==1,
            block=sql.Id("SELECT block FROM as_auth WHERE account=$p0",account)==1,
            media=sql.Id("SELECT media FROM as_auth WHERE account=$p0",account)==1,
            phrases=sql.Rows("SELECT id,body FROM as_phrase WHERE account=$p0 ORDER BY id DESC",
                r=>new {id=r.GetInt32(0),body=r.GetString(1)},account),
            mode=sql.Scalar("SELECT mode FROM as_auth WHERE account=$p0",account)??"手动",
            archive=sql.Id("SELECT archive FROM as_auth WHERE account=$p0",account)==1,
            model=sql.Id("SELECT model FROM as_auth WHERE account=$p0",account)==1,
            feed=sql.Scalar("SELECT CASE WHEN paused THEN '已暂停' WHEN folder='' THEN '未设置目录' ELSE '本机接收' END FROM auto_feed WHERE account=$p0",account)??"未设置目录",
            batches=sql.Id("SELECT count(*) FROM auto_batch WHERE account=$p0",account),
            failed=sql.Id("SELECT count(*) FROM auto_batch WHERE account=$p0 AND state='失败'",account),
            facts=sql.Id("SELECT count(*) FROM as_fact f JOIN ws_message m ON m.id=f.message WHERE f.result IS NULL AND m.thread=$p0",thread)
        };
    }

    // Check only an opened selection, never every row of the scrolling transcript.
    internal static string SelectionAccess(ModuleDb sql,int thread,JsonElement ids) => (string)sql.Scalar("""
        WITH chosen AS (
            SELECT id,outgoing FROM ws_message WHERE thread=$p0 AND id IN (SELECT value FROM json_each($p1))
            AND NOT EXISTS (SELECT 1 FROM maintenance_cleared WHERE message=ws_message.id)
        )
        SELECT CASE
            WHEN (SELECT count(*) FROM chosen)<>$p2 THEN 'cleared'
            WHEN EXISTS (SELECT 1 FROM ws_review WHERE thread=$p0 AND
                    (question IN (SELECT id FROM chosen) OR answer IN (SELECT id FROM chosen)))
                OR EXISTS (SELECT 1 FROM as_fact WHERE message IN (SELECT id FROM chosen) OR question IN (SELECT id FROM chosen))
                OR EXISTS (SELECT 1 FROM ws_proof WHERE message IN (SELECT id FROM chosen)) THEN 'evidence'
            WHEN EXISTS (SELECT 1 FROM chosen WHERE NOT outgoing)
                OR EXISTS (SELECT 1 FROM as_pending WHERE message IN (SELECT id FROM chosen)) THEN 'linked'
            ELSE 'local' END
        """,thread,ids.GetRawText(),ids.GetArrayLength())!;

    static object Change(ModuleDb sql,JsonElement args,int thread)
    {
        Workspace.RequireWritable(sql,thread);
        var account=Account(sql,thread);
        var op=args.Text("op");
        var value=args.Text("value",16000);
        if(op=="pinThread")
            sql.Exec("INSERT INTO as_pref(thread,pinned) VALUES($p0,1) ON CONFLICT(thread) DO UPDATE SET pinned=1-pinned",thread);
        else if(op=="phrase")
            sql.Exec("INSERT OR IGNORE INTO as_phrase(account,body) VALUES($p0,$p1)",account,Required(args.Text("value",500)));
        else if(op=="removePhrase")
            sql.Exec("DELETE FROM as_phrase WHERE account=$p0 AND id=$p1",account,args.Int("id"));
        else if(op=="stage")
        {
            int target=args.Int("target");
            Workspace.RequireWritable(sql,target);
            bool attached=args.TryGetProperty("file",out var file) && file.ValueKind==JsonValueKind.Object;
            bool transfer=args.TryGetProperty("sourceFile",out var source);
            if(transfer)
            {
                if(attached || source.ValueKind!=JsonValueKind.Object || args.Text("account",30)!=account ||
                    source.Int("generation",-1)!=Maintenance.Generation(sql,account) || args.Int("targetVersion")<=0)
                    throw new InvalidOperationException("请重新核对助理账号、来源附件和目标会话。");
                Maintenance.RequireReceiver(sql,account,"assistant");
                if(sql.Id("SELECT 1 FROM as_auth WHERE account=$p0 AND archive=1 AND media=1",account)!=1)
                    throw new InvalidOperationException("请先为此助理开启私聊和附件接收。");
                if(value.Length>1024)throw new ArgumentException("附件说明最多 1024 字。");
            }
            else if(!attached) Required(value);
            var eligible=transfer?EligiblePhone:$"c.archived=0 AND NOT {Maintenance.ExcludedCustomer}";
            if(sql.Exec($"""
                UPDATE ws_thread SET draft=$p0 WHERE id=$p1 AND account=$p2 AND id<>$p3 AND last_message=$p4
                    AND unread=0 AND draft='' AND customer=$p5
                    AND NOT EXISTS(SELECT 1 FROM as_draft_file WHERE thread=$p1)
                    AND customer IN (
                        SELECT id FROM ws_customer c WHERE ($p6=0 OR c.version=$p6) AND {eligible})
                """,value,target,account,thread,args.Int("lastId"),args.Int("targetCustomer"),args.Int("targetVersion"))!=1)
                throw new InvalidOperationException("会话已变化或无法写入。请重新选择同一助理下已读且没有草稿的会话。");
            if(attached) AttachDraftFile(sql,target,file);
            if(transfer)
            {
                string name=source.Text("filename",150);
                WahaClient.Mime(name);
                if(sql.Exec($"""
                    INSERT INTO as_draft_file(thread,filename,attachment,token)
                    SELECT $p0,a.filename,a.attachment,lower(hex(randomblob(16)))
                    FROM ws_thread t JOIN ws_customer c ON c.id=t.customer
                    JOIN ws_message m ON m.thread=t.id JOIN as_meta a ON a.message=m.id
                    WHERE t.id=$p1 AND t.customer=$p2 AND c.version=$p3 AND t.last_message=$p4
                      AND m.id=$p5 AND a.filename=$p6 AND length(a.attachment) BETWEEN 1 AND 8388608
                      AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
                      AND {EligiblePhone}
                    """,target,thread,args.Int("customerId"),source.Int("version"),source.Int("lastId"),source.Int("id"),name)!=1)
                    throw new InvalidOperationException("原消息或客户资料已变化，请重新核对附件。");
            }
        }
        else if(op=="forwardSelected")
        {
            var ids=args.GetProperty("ids");
            var targets=args.GetProperty("targets");
            if(ids.GetArrayLength() is <1 or >200 || targets.GetArrayLength() is <1 or >50)
                throw new ArgumentException("请选择 1 至 200 条文字和 1 至 50 个目标会话。");
            foreach(var target in targets.EnumerateArray()) Workspace.RequireWritable(sql,target.GetInt32());
            var rows=sql.Rows("""
                SELECT body FROM ws_message m WHERE thread=$p0 AND id IN(SELECT value FROM json_each($p1))
                    AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
                    AND NOT EXISTS(SELECT 1 FROM as_meta WHERE message=m.id AND attachment IS NOT NULL)
                ORDER BY stamp,id
                """,r=>r.GetString(0),thread,ids.GetRawText());
            if(rows.Count!=ids.GetArrayLength() || string.Join("\n",rows).Trim()!=Required(value))
                throw new InvalidOperationException("消息已更改或无法转发，请重新选择本会话的文字。");
            if(sql.Exec("""
                UPDATE ws_thread SET draft=$p0 WHERE draft='' AND id<>$p1
                    AND NOT EXISTS(SELECT 1 FROM as_draft_file WHERE thread=ws_thread.id)
                    AND id IN(SELECT value FROM json_each($p2)) AND customer IN(SELECT id FROM ws_customer WHERE archived=0)
                """,value,thread,targets.GetRawText())!=targets.GetArrayLength())
                throw new InvalidOperationException("有会话已停用或已有草稿，所有草稿都保持原样。请重新选择。");
        }
        else if(op=="forward")
        {
            var target=args.Int("target");
            Workspace.RequireWritable(sql,target);
            Account(sql,target);
            if(sql.Exec("UPDATE ws_thread SET draft=$p1 WHERE id=$p0 AND draft='' AND NOT EXISTS(SELECT 1 FROM as_draft_file WHERE thread=$p0)",target,Required(value))!=1)
                throw new InvalidOperationException("对方会话已有草稿，请先处理原稿。");
        }
        else
        {
            if(!args.TryGetProperty("ids",out var ids) || ids.ValueKind!=JsonValueKind.Array || ids.GetArrayLength() is <1 or >200)
                throw new ArgumentException("请选择 1 至 200 条消息。");
            bool modifying=op is "edit" or "delete" or "recall";
            if(modifying)
            {
                var access=SelectionAccess(sql,thread,ids);
                if(access=="cleared")throw new InvalidOperationException("消息不属于当前会话或已清理。");
                if(access=="evidence")throw new InvalidOperationException("消息已用作证据，无法改动。");
                if(op!="delete" && access!="local")throw new InvalidOperationException("只能编辑或撤回本机记录的助理回复。");
            }
            foreach(var key in ids.EnumerateArray())
            {
                var id=key.GetInt32();
                if(!modifying && sql.Id("""
                    SELECT 1 FROM ws_message WHERE thread=$p0 AND id=$p1
                    AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=$p1)
                    """,thread,id)==0)throw new InvalidOperationException("消息不属于当前会话或已清理。");
                sql.Exec("INSERT OR IGNORE INTO as_meta(message) VALUES($p0)",id);
                switch(op)
                {
                    case "star": case "pin": sql.Exec($"UPDATE as_meta SET {op}=1-{op} WHERE message=$p0",id); break;
                    case "reaction": sql.Exec("UPDATE as_meta SET reaction=$p1 WHERE message=$p0",id,args.Text("value",12)); break;
                    case "translate":
                        if(sql.Exec($"UPDATE ws_message AS m SET translation=$p1 WHERE id=$p0 AND {CurrentText}",id,value)!=1)
                            throw new InvalidOperationException("原文已变化，请重新选择消息。");
                        break;
                    case "edit": case "delete": case "recall":
                        if(op!="edit")
                        {
                            sql.Exec("DELETE FROM wa_reaction WHERE pending=(SELECT id FROM as_pending WHERE message=$p0)",id);
                            sql.Exec("DELETE FROM as_meta WHERE message=$p0",id);
                            sql.Exec("INSERT INTO maintenance_cleared(message,stamp) VALUES($p0,$p1)",id,Stamp());
                        }
                        sql.Exec("UPDATE ws_message SET body=$p1,translation='' WHERE id=$p0",id,
                            op=="delete"?"[已从本机删除]":op=="recall"?"[已在本机撤回]":Required(value));
                        break;
                    default: throw new ArgumentException("不支持的消息操作。");
                }
            }
        }
        return Tools(sql,thread,false);
    }

    internal static void CommitDraftFile(ModuleDb sql,int thread,int message)
    {
        Workspace.RequireWritable(sql,thread);
        if(sql.Exec("""
            INSERT INTO as_meta(message,filename,attachment) SELECT $p1,d.filename,d.attachment
            FROM as_draft_file d JOIN ws_message m ON m.thread=d.thread
            WHERE d.thread=$p0 AND m.id=$p1 AND m.outgoing=1
            """,thread,message)!=1) throw new InvalidOperationException("附件草稿已改变，请重新打开会话。");
        sql.Exec("DELETE FROM as_draft_file WHERE thread=$p0",thread);
    }

    internal static void AttachDraftFile(ModuleDb sql,int thread,JsonElement file)
    {
        var (name,bytes)=Attachment(file);
        sql.Exec("""
            INSERT INTO as_draft_file(thread,filename,attachment,token)
            VALUES($p0,$p1,$p2,lower(hex(randomblob(16))))
            """,thread,name,bytes);
    }

    internal static (string name,byte[] bytes) Attachment(JsonElement args)
    {
        var name=args.Text("filename",150);
        var data=args.Text("data",11184812);
        if(!Regex.IsMatch(name,@"\A[\p{L}\p{N} _()（）.\-]+\.(png|jpe?g|webp|mp3|wav|mp4|pdf|txt|xlsx)\z",RegexOptions.IgnoreCase))
            throw new ArgumentException("请检查文件名和文件类型。");
        byte[] bytes;
        try { bytes=Convert.FromBase64String(data); }
        catch(FormatException) { throw new ArgumentException("附件损坏，请重新选择。"); }
        if(bytes.Length is 0 or >8388608) throw new ArgumentException("请选择不超过 8 MiB 的非空附件。");
        if(name.EndsWith(".mp4",StringComparison.OrdinalIgnoreCase) && !WahaClient.ValidMedia(bytes,"video.mp4"))
            throw new ArgumentException("请检查 MP4 文件格式。");
        return (name,bytes);
    }

    static object File(ModuleDb sql,JsonElement args,int thread)
    {
        string account=Account(sql,thread);
        if(args.Flag("draft"))
        {
            var token=args.Text("expectedFile",32);
            if(args.Flag("remove"))
            {
                Workspace.RequireWritable(sql,thread);
                if(sql.Exec("DELETE FROM as_draft_file WHERE thread=$p0 AND token=$p1",thread,token)!=1)
                    throw new InvalidOperationException("附件草稿已改变，请重新打开会话。");
                return new {removed=true};
            }
            return sql.Rows("SELECT filename,attachment FROM as_draft_file WHERE thread=$p0 AND token=$p1",
                r=>new {filename=r.GetString(0),data=(byte[])r[1]},thread,token).SingleOrDefault()
                ?? throw new InvalidOperationException("附件草稿已改变，请重新打开会话。");
        }
        if(args.Int("id") is >0 and var id)
            return sql.Rows("""
                SELECT filename,attachment FROM as_meta a JOIN ws_message m ON a.message=m.id
                WHERE m.id=$p0 AND m.thread=$p1 AND a.attachment IS NOT NULL
                """,r=>new {filename=r.GetString(0),data=(byte[])r[1]},id,thread).SingleOrDefault()
                ?? throw new InvalidOperationException("附件不属于此会话或已清理。");
        Workspace.RequireWritable(sql,thread);
        var outgoing=args.Flag("outgoing",true);
        if(!outgoing)
        {
            Maintenance.RequireReceiver(sql,account,"assistant");
            if(sql.Id("SELECT media FROM as_auth WHERE account=$p0",account)!=1)
                throw new InvalidOperationException("请先为此账号开启附件接收。");
        }
        var (name,bytes)=Attachment(args);
        var message=sql.Id("""
            INSERT INTO ws_message(thread,outgoing,body,translation,stamp) VALUES($p0,$p1,$p2,'',$p3) RETURNING id
            """,thread,outgoing,"[附件] "+name,DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture));
        sql.Exec("INSERT INTO as_meta(message,filename,attachment) VALUES($p0,$p1,$p2)",message,name,bytes);
        Workspace.RecordLocal(sql,thread,message,outgoing,clearDraft:false);
        sql.Log("本机记录附件",name,thread);
        return new {id=message};
    }

    static object History(ModuleDb sql,JsonElement args,int thread)
    {
        Account(sql,thread);
        if(args.TryGetProperty("selection",out var ids))return new {access=SelectionAccess(sql,thread,ids)};
        string filter="""
             FROM ws_message m LEFT JOIN as_meta a ON m.id=a.message
             LEFT JOIN as_pending p ON m.id=p.message
             LEFT JOIN wa_change ch ON ch.pending=p.id
             LEFT JOIN wa_delivery d ON d.message=m.id
             WHERE m.thread=$p0 AND instr(lower(m.body||' '||m.translation||' '||coalesce(a.filename,'')),lower($p1))
             AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
             AND m.stamp>=$p2 AND ($p3='' OR m.stamp<=$p3||' 23:59:59')
             AND ($p4='' OR $p4='star' AND a.star=1 OR $p4='pin' AND a.pin=1 OR $p4='file' AND a.attachment IS NOT NULL)
            """;
        var kind=args.Text("kind");
        object[] values=[thread,args.Text("query"),args.Text("from"),args.Text("to"),kind];
        if(kind=="file" && args.Text("media") is { Length: >0 } media)
        {
            // Filter before paging, without reading the encrypted attachment bodies.
            filter+="""

                 AND CASE
                     WHEN lower(substr(a.filename,-4)) IN ('.png','.jpg') OR lower(substr(a.filename,-5)) IN ('.jpeg','.webp') THEN 'image'
                     WHEN lower(substr(a.filename,-4))='.mp4' THEN 'video'
                     WHEN lower(substr(a.filename,-4)) IN ('.wav','.mp3','.m4a','.ogg') OR lower(substr(a.filename,-5))='.opus' THEN 'audio'
                     ELSE 'document' END=$p5
                """;
            values=[..values,media];
        }
        var rows=sql.Rows($"""
            SELECT m.id,m.outgoing,m.stamp,m.body,m.translation,coalesce(a.star,0),coalesce(a.pin,0),
                coalesce(a.filename,''),coalesce(p.external,''),coalesce(p.archived,0),coalesce(length(a.attachment),0),
                coalesce(a.reaction,''),p.phone,{Workspace.QuoteExternal},coalesce(ch.kind,''),coalesce(ch.preserved,0),{Workspace.ReactionFields}
            """+filter+$" ORDER BY m.stamp DESC,m.id DESC LIMIT 50 OFFSET $p{values.Length}",r=>new {
                id=r.GetInt32(0),outgoing=r.GetBoolean(1),stamp=r.GetString(2),text=r.GetString(3),
                translation=r.GetString(4),star=r.GetBoolean(5),pin=r.GetBoolean(6),filename=r.GetString(7),
                external=r.GetString(8),archived=r.GetBoolean(9),size=r.GetInt32(10),
                change=r.GetString(14),preserved=r.GetBoolean(15),reaction=r.GetString(11),
                myReaction=r.GetString(16),peerReaction=r.GetString(17),
                canQuote=!r.IsDBNull(13) && r.GetString(7)=="" && DirectClient.ReferenceKey(r.GetString(13),r.GetString(12),r.GetBoolean(1))!=null
            },[..values,args.Int("offset")]);
        return new {rows,total=sql.Id("SELECT count(*)"+filter,values)};
    }

    // The JSON is generated locally and kept with its original request, never parsed from an assistant response.
    const string LocalPlan = """
         FROM as_request WHERE thread IS NULL AND mode='自动化管理' AND model='本机汇总'
         AND status='已汇总' AND id=$p0 AND json_valid(context)
        """;
    internal static void RequirePlan(ModuleDb sql,string key,int customer,int version)
    {
        if(!key.StartsWith("assistant:",StringComparison.Ordinal) || !int.TryParse(key.AsSpan(10),out int id) ||
           key!=$"assistant:{id}" || sql.Scalar("SELECT context"+LocalPlan,id) is not string plan)
            throw new InvalidOperationException("请重新选择本机生成的跟进建议。");
        using var data=JsonDocument.Parse(plan);
        var scope=People(data.RootElement,data.RootElement.Text("scope"));
        if(sql.Id(scope+$"""
               SELECT 1 FROM json_each($p0,'$.candidates') j JOIN ws_customer c ON c.id=json_extract(j.value,'$.id')
               JOIN people a ON a.id=c.id
               WHERE c.id=$p1 AND c.archived=0 AND c.version=$p2 AND c.version=json_extract(j.value,'$.version')
               AND json_extract(j.value,'$.task')=0
               AND NOT {Maintenance.ExcludedCustomer}
               AND NOT EXISTS(SELECT 1 FROM ws_task WHERE customer=c.id AND status='待跟进')
               """,plan,customer,version)!=1)
            throw new InvalidOperationException("所选客户或任务已变化，请重新查看助手建议。");
    }

    static string BuildPlan(ModuleDb sql,JsonElement args)
    {
        var scope=args.Text("scope",24,"全部在档");
        var prompt=args.Text("prompt",16000);
        var title=prompt.Contains("资料")||prompt.Contains("补档")?"回访客户，核实待补资料":
            scope=="已报名"||prompt.Contains("报名")?"回访确认报名后的需求":"回访客户，确认需求和下一步安排";
        var due=DateTime.Today.AddDays(prompt.Contains("明天")?1:0).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
        var candidates=sql.Rows(People(args,scope)+"""
            SELECT c.id,c.version,c.name,coalesce(p.owner,''),p.hot=1 OR p.vip=1,
                (SELECT substr(max(stamp),1,10) FROM ws_visit WHERE customer=c.id) visited,
                (SELECT id FROM ws_task WHERE customer=c.id AND status='待跟进'
                    ORDER BY due='',due,id LIMIT 1) task
            FROM people a JOIN ws_customer c ON c.id=a.id LEFT JOIN crm_profile p ON p.customer=c.id
            WHERE c.archived=0 ORDER BY task IS NOT NULL,5 DESC,visited,c.id LIMIT 50
            """,r=>{
                bool hot=!r.IsDBNull(4)&&r.GetBoolean(4);
                var reason=(hot?"重点客户 · ":"")+(r.IsDBNull(5)?"尚无回访记录":"最近回访 "+r.GetString(5));
                return new {id=r.GetInt32(0),version=r.GetInt32(1),name=r.GetString(2),owner=r.GetString(3),hot,reason,
                    task=r.IsDBNull(6)?0:r.GetInt32(6)};
            });
        return JsonSerializer.Serialize(new {title,due,scope,customerId=args.Int("customerId"),candidates});
    }

    static object Plan(ModuleDb sql,int id)
    {
        if(sql.Scalar("SELECT context"+LocalPlan,id) is not string context)
            throw new InvalidOperationException("未找到这份本机建议，请重新生成。");
        var key="assistant:"+id;
        var source="助手建议 · "+key;
        using var data=JsonDocument.Parse(context);
        var plan=data.RootElement;
        var rows=sql.Rows(People(plan,plan.Text("scope"))+"""
            SELECT j.value,coalesce(c.version=json_extract(j.value,'$.version') AND c.archived=0 AND a.id IS NOT NULL,0),
                t.id,t.title,t.status,t.source,t.due,t.owner,substr(t.result,1,200)
            FROM json_each($p0,'$.candidates') j LEFT JOIN ws_customer c ON c.id=json_extract(j.value,'$.id')
            LEFT JOIN people a ON a.id=c.id
            LEFT JOIN ws_task t ON t.id=(
                SELECT id FROM ws_task WHERE customer=c.id AND (source=$p1 OR id=json_extract(j.value,'$.task') OR status='待跟进')
                ORDER BY source=$p1 DESC,status='待跟进' DESC,due='',due,id LIMIT 1)
            ORDER BY j.key
            """,r=>{
                using var row=JsonDocument.Parse(r.GetString(0));
                var x=row.RootElement;
                int taskId=r.IsDBNull(2)?0:r.GetInt32(2);
                return new {id=x.Int("id"),version=x.Int("version"),name=x.Text("name"),owner=x.Text("owner"),
                    hot=x.Flag("hot"),reason=x.Text("reason"),available=r.GetBoolean(1)&&taskId==0&&x.Int("task")==0,
                    taskId,created=taskId>0&&r.GetString(5)==source,taskTitle=taskId>0?r.GetString(3):"",
                    status=taskId>0?r.GetString(4):"",due=taskId>0?r.GetString(6):"",assigned=taskId>0?r.GetString(7):"",result=taskId>0?r.GetString(8):""};
            },context,source);
        return new {key,title=plan.Text("title"),due=plan.Text("due"),scope=plan.Text("scope"),rows};
    }

    static string People(JsonElement args,string scope)
    {
        var where=scope switch {
            "全部在档"=>"c.archived=0",
            "回收站"=>"c.archived=1",
            "当前客户"=>"c.archived=0 AND c.id="+args.Int("customerId"),
            "重点客户"=>"c.archived=0 AND (p.hot=1 OR p.vip=1)",
            "已报名"=>"c.archived=0 AND EXISTS(SELECT 1 FROM ws_entry e WHERE e.customer=c.id AND e.kind='报名' AND e.removed=0 AND e.status='已确认')",
            "逾期未跟进"=>"c.archived=0 AND EXISTS(SELECT 1 FROM ws_task x WHERE x.customer=c.id AND x.due<>'' AND x.due<date('now','localtime') AND x.status='待跟进')",
            _=>throw new ArgumentException("请选择客户范围。")
        };
        return $"""
            WITH people AS (SELECT c.id,c.created_day,c.name FROM ws_customer c LEFT JOIN crm_profile p ON c.id=p.customer
            WHERE NOT {Maintenance.ExcludedCustomer} AND
            """+" "+where+") ";
    }

    static string Brief(ModuleDb sql,JsonElement args,bool cloud)
    {
        var scope=args.Text("scope",24,"全部在档");
        var question=args.Text("prompt",16000);
        bool tasksOnly=Regex.IsMatch(question,"任务|待办|优先|跟进|回访|逾期|tasks?|priority",RegexOptions.IgnoreCase);
        bool business=Regex.IsMatch(question,"业务|入金|报名|跟票|开户|金额|deposit",RegexOptions.IgnoreCase);
        bool diagnostic=Regex.IsMatch(question,"采集|异常|服务|补档|群组|状态|诊断|service",RegexOptions.IgnoreCase);
        bool gaps=!cloud && Regex.IsMatch(question,"资料缺口|待补|资料缺失|未填|缺资料");
        bool all=!(tasksOnly||business||diagnostic||gaps) || args.Text("mode")=="自动化管理";
        var cte=People(args,scope);
        var people=sql.Rows(cte+"SELECT count(*),count(*) FILTER(WHERE created_day=date('now','localtime')) FROM people",
            r=>(count:r.GetInt32(0),added:r.GetInt32(1))).Single();
        if(scope=="当前客户" && people.count==0) throw new InvalidOperationException("请重新选择在档且未排除的客户。");
        var facts=sql.Id(cte+"""
            SELECT count(*) FROM as_fact f JOIN ws_message m ON m.id=f.message JOIN ws_thread t ON t.id=m.thread
            WHERE f.result IS NULL AND t.customer IN(SELECT id FROM people)
            """);
        var lines=new List<string>{$"{scope} · {people.count} 人，今日新增 {people.added} 人，待核对 {facts} 条"};
        if(all || tasksOnly)
        {
            var tasks=sql.Rows(cte+"""
                SELECT priority,count(*),sum(due<>'' AND due<date('now','localtime')) FROM ws_task
                WHERE status='待跟进' AND customer IN(SELECT id FROM people) GROUP BY priority ORDER BY 3 DESC
                """,r=>$"{r.GetString(0)}优先级 {r.GetInt32(1)} 项，其中逾期 {r.GetInt32(2)} 项");
            lines.Add(tasks.Count>0?"待跟进\n"+string.Join("\n",tasks):"暂无客户跟进任务");
            if(!cloud && tasks.Count>0)
            {
                var next=sql.Rows(cte+"""
                    SELECT c.name,t.title,t.priority,t.due FROM ws_task t JOIN people c ON t.customer=c.id
                    WHERE t.status='待跟进'
                    ORDER BY t.due<>'' AND t.due<date('now','localtime') DESC,t.priority='高' DESC,
                        t.due='',t.due,t.id LIMIT 10
                    """,r=>$"{r.GetString(0)} · {r.GetString(1)} · {r.GetString(2)} · {(r.GetString(3)==""?"未定日期":r.GetString(3))}");
                lines.Add("优先处理（逾期在前，最多 10 项）\n"+string.Join("\n",next));
            }
        }
        if(all || business)
        {
            var entries=sql.Rows(cte+"""
                SELECT kind,status,count(*) FROM ws_entry WHERE removed=0 AND customer IN(SELECT id FROM people)
                GROUP BY kind,status ORDER BY kind
                """,r=>$"{r.GetString(0)} · {r.GetString(1)} {r.GetInt32(2)} 笔");
            var deposits=sql.Rows(cte+"""
                SELECT currency,count(DISTINCT customer),count(*),count(*)-count(confirmed_minor),coalesce(sum(confirmed_minor),0)
                FROM ws_entry WHERE removed=0 AND kind='入金' AND status='已核实' AND customer IN(SELECT id FROM people)
                GROUP BY currency ORDER BY currency
                """,r=>$"{r.GetString(0)} {r.GetInt64(4)/100m:N2} · {r.GetInt32(1)} 人 {r.GetInt32(2)} 笔，缺金额 {r.GetInt32(3)} 笔");
            lines.Add(entries.Count>0?"业务登记\n"+string.Join("\n",entries):"暂无业务登记");
            lines.Add(deposits.Count>0?"已核实入金\n"+string.Join("\n",deposits):"暂无已核实入金");
            if(!cloud && deposits.Count>0)
            {
                var roster=sql.Rows(cte+"""
                    SELECT c.id,c.name,e.currency,count(*),count(*)-count(e.confirmed_minor),coalesce(sum(e.confirmed_minor),0)
                    FROM people c JOIN ws_entry e ON e.customer=c.id
                    WHERE e.removed=0 AND e.kind='入金' AND e.status='已核实'
                    GROUP BY c.id,e.currency ORDER BY c.id DESC,e.currency LIMIT 100
                    """,r=>new {id=r.GetInt32(0),row=$"{r.GetString(1)} · {r.GetString(2)} {r.GetInt64(5)/100m:N2} · {r.GetInt32(3)} 笔，缺金额 {r.GetInt32(4)} 笔"});
                var groups=new Dictionary<int,string>();
                try
                {
                    groups=sql.Rows("""
                        SELECT m.customer,group_concat(g.name,'、') FROM ws_member m JOIN ws_group g ON g.id=m.group_id
                        WHERE m.active=1 AND m.customer IN (SELECT value FROM json_each($p0)) GROUP BY m.customer
                        """,r=>(id:r.GetInt32(0),names:r.GetString(1)),JsonSerializer.Serialize(roster.Select(x=>x.id)))
                        .ToDictionary(x=>x.id,x=>x.names);
                }
                catch(SqliteException) { lines.Add("未能读取群关系，请在群组监控核实。"); }
                lines.Add("入金名单与当前群组（按客户和币种，最多 100 行）\n"+
                    string.Join("\n",roster.Select(x=>x.row+" · "+groups.GetValueOrDefault(x.id,"无可用群记录"))));
            }
        }
        if(gaps)
        {
            var missing=sql.Rows(cte+"""
                SELECT c.id,c.name,c.city='',c.job='',c.years='',coalesce(p.age,'')='',coalesce(p.investor,'')='',
                    coalesce(p.locked,0),count(*) OVER()
                FROM people a JOIN ws_customer c ON c.id=a.id LEFT JOIN crm_profile p ON p.customer=c.id
                WHERE c.city='' OR c.job='' OR c.years='' OR coalesce(p.age,'')='' OR coalesce(p.investor,'')=''
                ORDER BY (c.city='')+(c.job='')+(c.years='')+(coalesce(p.age,'')='')+(coalesce(p.investor,'')='') DESC,c.id LIMIT 20
                """,r=>{
                    var fields=new[]{"城市","职业","投资年限","年龄","股民"}.Where((_,i)=>r.GetBoolean(i+2));
                    string row=$"#{r.GetInt32(0)} {r.GetString(1)} · 待补 {string.Join("、",fields)}";
                    return (total:r.GetInt32(8),row:r.GetBoolean(7)?row+" · 人工锁定":row);
                });
            lines.Add(missing.Count>0?$"资料缺口 · {missing[0].total} 人（最多 20 人）\n"+string.Join("\n",missing.Select(x=>x.row))
                :people.count>0?"五项资料均已填写":"所选范围没有客户");
        }
        if(!cloud && question.Contains("回访"))
        {
            var visits=sql.Rows(cte+"""
                SELECT c.name,v.stamp,v.account,substr(v.details,1,200),length(v.details)>200 FROM ws_visit v
                JOIN people c ON v.customer=c.id ORDER BY v.stamp DESC,v.id DESC LIMIT 10
                """,r=>$"{r.GetString(1)} · {r.GetString(0)} · {r.GetString(2)} · {r.GetString(3)}"+(r.GetBoolean(4)?"…":""));
            lines.Add(visits.Count>0?"最近回访（最多 10 条，每条 200 字）\n"+string.Join("\n",visits):"暂无回访记录");
        }
        if(!cloud && (all||diagnostic||scope=="当前客户"&&!gaps))
        {
            long feeds=sql.Id("SELECT count(*) FROM auto_feed WHERE paused=0 AND folder<>''"),
                errors=sql.Id("SELECT count(*) FROM auto_batch WHERE state='失败'"),
                pending=sql.Id("SELECT count(*) FROM as_pending WHERE message IS NULL");
            lines.Add($"本机整体状态 · 接收目录 {feeds} 个，失败批次 {errors} 个，待关联 {pending} 条");
            if(scope=="当前客户"&&!gaps)
            {
                var profile=sql.Rows("""
                    SELECT c.name,c.city,c.job,c.years,coalesce(p.age,''),coalesce(p.investor,'') FROM ws_customer c
                    LEFT JOIN crm_profile p ON c.id=p.customer WHERE c.id=$p0
                    """,r=>new {name=r.GetString(0),values=Enumerable.Range(1,5).Select(i=>r.GetString(i)).ToArray()},args.Int("customerId")).Single();
                var missing=new[]{"城市","职业","投资年限","年龄","股民"}.Where((_,i)=>profile.values[i]=="").ToArray();
                lines.Add(profile.name+" · "+(missing.Length==0?"五项资料已填写":"待补 "+string.Join("、",missing)));
            }
            try
            {
                var groupNames=sql.Rows(cte+"""
                    SELECT g.name,count(DISTINCT m.customer) FROM ws_member m JOIN ws_group g ON g.id=m.group_id
                    WHERE m.active=1 AND m.customer IN(SELECT id FROM people)
                    GROUP BY g.id ORDER BY 2 DESC LIMIT 10
                    """,r=>$"{r.GetString(0)} {r.GetInt32(1)} 人");
                lines.Add(groupNames.Count>0?"当前群关系（前 10 个群）\n"+string.Join("\n",groupNames):"暂无在群关系");
            }
            catch(SqliteException) {lines.Add("未能读取群关系，请在群组监控核实。");}
        }
        return string.Join("\n\n",lines);
    }

    // Only the selected plain-text ranges cross the preview boundary. Workbook bytes never enter a request.
    static string SelectedText(JsonElement args,bool allowed)
    {
        if(!args.TryGetProperty("attachments",out var files)) return "";
        if(files.ValueKind!=JsonValueKind.Array || files.GetArrayLength()>10)
            throw new ArgumentException("一次最多添加 10 份文件。");
        if(files.GetArrayLength()==0) return "";
        if(!allowed) throw new ArgumentException("私聊分析和本机汇总不读取附件。");
        int chars=0,count=0;
        var parts=new List<string>();
        foreach(var file in files.EnumerateArray())
        {
            string name=file.Text("name",255);
            if(!Regex.IsMatch(name,@"\A[^/\\\p{Cc}]+\.(xls[xm]?|txt|md|csv|tsv|json|log|xml|html?|ya?ml)\z",RegexOptions.IgnoreCase) ||
               !file.TryGetProperty("ranges",out var ranges) || ranges.ValueKind!=JsonValueKind.Array || ranges.GetArrayLength()==0)
                throw new ArgumentException("请检查附件名称、格式和选取范围。");
            foreach(var range in ranges.EnumerateArray())
            {
                string sheet=range.Text("sheet",64);
                int from=range.Int("from"),to=range.Int("to");
                string? text=range.GetProperty("text").GetString();
                if(sheet.Any(char.IsControl) || string.IsNullOrWhiteSpace(text) || text.Contains('\0') ||
                   from<1 || to<from || to>100000 || text.Count(c=>c=='\n')!=to-from)
                    throw new ArgumentException("附件的内容和行号不符，请重新选择范围。");
                chars+=text.Length;
                if(++count>100 || chars>60000) throw new ArgumentException("附件合计最多 100 段、6 万字。");
                string title=sheet==""?name:$"{name} · {sheet}";
                parts.Add($"附件 · {title} · 第 {from} 至 {to} 行\n{text}");
            }
        }
        return string.Join("\n\n",parts);
    }
}
