using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

internal sealed partial class DeviceImport
{
    sealed partial class Job : IDisposable
    {
        const int Limit=100;
        readonly WahaClient? client;
        WahaClient.MessageStream? events;
        Dictionary<string,HashSet<string>>? changedChats;
        readonly DirectClient? direct;
        readonly CancellationTokenSource cancel=new();
        CancellationTokenSource cancelSend=new();
        readonly FileStream accountLease;
        readonly FileStream? sessionLease;
        readonly int port;
        readonly bool manage;
        readonly string source;
        readonly Queue<WahaClient.Chat> chats=new();
        readonly HashSet<string> visited=new(StringComparer.Ordinal);
        readonly PageScan directories=new(),pages=new();
        Access access;
        Task? request;
        string phone="",phase="checking",status="";
        int offset,position,completed,linked,pending,duplicate,skipped,invalid,excluded;
        long codeShown,nextCheck,resumeAt;
        WahaClient.Chat? contact;
        Dictionary<string,(int Thread,int Customer)>? known;
        bool followCustomers;
        long checkCustomers;
        (long Local,long Other) customerVersion;
        int interval,rounds,added,retries;
        string lastComplete="";
        bool receiveMedia,send,sendFiles,recovering,suggestFill;
        readonly bool includeArchived;
        readonly string? webPhone;
        static InvalidOperationException WrongWebLogin()=>new("网页版与采集号码不一致，未开始接收。请核对本人号码。");
        int archivedReceived,liveReceived,historyReceived;
        readonly HashSet<string> directoryPhones=new(StringComparer.Ordinal);
        string lastHistory="",lastLive="";
        long startedAt;
        public string Ticket { get;private set; }=Guid.NewGuid().ToString("N");
        public string Account=>access.Account;
        public string Role=>access.Role;
        public string Phone=>phone;
        public bool Committed {get;set;}
        public bool Background {get;private set;}
        public bool Direct=>direct!=null;
        public bool SuggestFill=>suggestFill;
        public bool FillWhenLinked {get;private set;}
        int wahaApproval;
        public int ApprovalVersion=>direct?.ApprovalVersion??wahaApproval;
        bool LiveWake=>phase=="waiting" && events?.Pending==true;
        public bool PageReady=>phase=="syncing" && request is {IsCompletedSuccessfully:true} ||
            phase is "online" or "reconnecting" && rooms==null && direct is {CanDrain:true,PacketsReady:true};
        public bool Due=>Environment.TickCount64>=nextCheck || LiveWake || direct is {CanDrain:true,PacketsReady:true} or {CheckingCustomers:true};
        public bool Finished=>phase=="done" || (!manage && phase=="offline" && status!="SCAN_QR_CODE");
        public Transfer? Sending {get;set;}
        public object Progress(string? image=null)=>new {
            ticket=Ticket,approval=ApprovalVersion,account=Account,generation=access.Generation,role=Role,image,phase=Restoring?"reconnecting":phase,status,phone,completed,discovered=rooms?.Catalog.Count??visited.Count,
            watching=rooms?.Watching.Keys.ToArray(),catalogReady=rooms!=null&&Ready(rooms),notice=rooms?.Notice,
            mediaRooms=rooms?.Watching.Values.Where(g=>g.Media).Select(g=>g.Id).ToArray(),
            linked,pending,duplicate,skipped=skipped+(direct?.FilteredRows??0),invalid=invalid+(direct?.InvalidRows??0),
            excluded,rounds,lastComplete,added,liveStatus=events?.Status,recovering=recovering&&phase=="syncing",
            includeArchived,archivedReceived,lastHistory,lastLive,historySync=direct?.HistorySync,mediaIssues=direct?.MediaIssues??client?.MediaIssues??0,
            historyAttempt=direct?.HistoryAttempt,historyProgress=direct?.HistoryProgress,historyGap=direct?.HistoryGap,
            historyWaitSeconds=direct?.HistoryWaitSeconds,directoryCount=directoryPhones.Count,historyQueued=direct?.HistoryQueued??0,liveReceived,historyReceived,
            canRetryArchive=direct?.CanRetryArchive??false,followCustomers,customerCount=known?.Count,
            archiveWaiting=direct?.ArchiveWaiting??false,archiveLimited=direct?.ArchiveLimited??false,
            autoResume=AutoResume,fillWhenLinked=FillWhenLinked,portraits,portraitsSaved,profileNames,namesSaved,background=Background,interval,retries,peer=contact?.Phone??"",knownOnly=known!=null,send,sendFiles,media=receiveMedia,transport=Direct?"device":"waha",
            waitSeconds=phase is "waiting" or "reconnecting"?Math.Max(0,(resumeAt-Environment.TickCount64+999)/1000):0
        };

        static WahaClient.Chat? Scope(JsonElement args,string me)
        {
            string scope=args.Text("scope"),peer=args.Text("peer",24);
            if(scope is "all" or "known" or "customers" && peer=="")return null;
            if(scope!="single" || !ValidPhone(peer) || peer==me)
                throw new InvalidOperationException("请确认读取范围。指定号码需带 + 和国家区号，不能是本人号码。");
            return new(peer[1..]+"@c.us",peer,null);
        }

        // A frozen grant needs both the original thread and owner. Following the customer
        // center is a separate opt-in and can start before the first private message.
        Dictionary<string,(int Thread,int Customer)> Known(ModuleDb sql)
        {
            string source=followCustomers?"0,c.id FROM ws_customer c WHERE":
                "t.id,c.id FROM ws_thread t JOIN ws_customer c ON c.id=t.customer WHERE t.account=$p0 AND";
            var rows=sql.Rows($"""
                SELECT c.phone,{source} {Assistant.EligiblePhone} AND c.phone<>$p1 AND length(c.phone) BETWEEN 8 AND 16
                  AND c.phone GLOB '+[1-9]*' AND substr(c.phone,2) NOT GLOB '*[^0-9]*'
                LIMIT 10001
                """,r=>(Phone:r.GetString(0),Thread:r.GetInt32(1),Customer:r.GetInt32(2)),Account,phone);
            if(!followCustomers && rows.Count==0)throw new InvalidOperationException("此助理没有可接收的已有私聊，请先核实带国家区号的号码并建立会话。");
            if(rows.Count>10000)throw new InvalidOperationException("接收范围超过一万位，请选择单个联系人或核对其他接收范围。");
            return rows.ToDictionary(r=>r.Phone,r=>(r.Thread,r.Customer));
        }

        void RefreshCustomers(ModuleDb sql)
        {
            var probe=direct?.TakeCustomerRequest();
            long now=Environment.TickCount64;
            // A first incoming message can race the periodic refresh of the approved list.
            if(probe==null && now<checkCustomers && (direct!=null || now<resumeAt))return;
            checkCustomers=now+1500;
            var version=(sql.Id("SELECT total_changes()"),sql.Id("PRAGMA data_version"));
            if(customerVersion!=version)
            {
                customerVersion=version;
                var updated=Known(sql);
                if(updated.Count!=known!.Count || updated.Any(p=>known.GetValueOrDefault(p.Key)!=p.Value))
                {
                    known=updated;
                    if(direct!=null)_=direct.Configure(known.Keys.ToHashSet(),probe);
                    else if(phase=="waiting" && interval==15)resumeAt=0;
                    return;
                }
            }
            if(probe!=null)_=direct!.Configure(request:probe);
        }

        bool Allowed(ModuleDb sql,string peer)
        {
            if(contact!=null && contact.Phone!=peer)return false;
            if(followCustomers)return known!.TryGetValue(peer,out var current) && Assistant.Customer(sql,peer)==current.Customer;
            if(known!=null)return known.TryGetValue(peer,out var owner) && sql.Id($"""
                SELECT 1 FROM ws_thread t JOIN ws_customer c ON c.id=t.customer
                WHERE t.id=$p0 AND t.customer=$p1 AND t.account=$p2 AND c.phone=$p3 AND {Assistant.EligiblePhone}
                """,owner.Thread,owner.Customer,Account,peer)==1;
            return !Maintenance.IsExcluded(sql,peer);
        }

        public Job(SqliteConnection db,Access access,JsonElement args,bool useDevice)
        {
            this.access=access;
            if(args.TryGetProperty("webPhone",out var owner))
            {
                if(access.Role!="assistant" || owner.ValueKind!=JsonValueKind.String ||
                   owner.GetString() is not string number || !ValidPhone(number) ||
                   access.Phone!="" && access.Phone!=number || useDevice && args.Text("me",24)!=number)
                    throw WrongWebLogin();
                webPhone=number;
            }
            includeArchived=args.Flag("includeArchived");
            if(includeArchived && (!useDevice || !access.Archive || access.IsSeat))throw Changed();
            manage=args.Flag("manage") || useDevice;
            accountLease=Claim(db.DataSource,"account/"+access.Account);
            try
            {
                if(useDevice)
                {
                    phone=args.Text("me",24);
                    if(!ValidPhone(phone))throw new InvalidOperationException("请填写带国家区号的本人号码。");
                    contact=access.IsSeat?null:Scope(args,phone);
                    followCustomers=args.Text("scope")=="customers";
                    CheckAccess(db);
                    if(!access.IsSeat && args.Text("scope")=="known")known=Known(new ModuleDb(db));
                    source="device";
                    receiveMedia=args.Flag("media")&&access.Media;
                    direct=new DirectClient(db,Account,access.Generation,phone,receiveMedia,contact?.Phone??"",role:Role);
                }
                else
                {
                    port=args.Int("port");
                    source=args.Text("source",64);
                    var secret=args.Text("secret",256);
                    WahaClient.Validate(port,source,secret);
                    sessionLease=Claim(db.DataSource,$"session/{port}/{source}");
                    if(new ModuleDb(db).Id("SELECT 1 FROM wa_identity WHERE account<>$p0 AND port=$p1 AND session=$p2",Account,port,source)==1)
                        throw new InvalidOperationException("此会话已属于其他助理或专用账号，请核对会话名称和端口。");
                    client=new WahaClient(port,source,secret);
                    request=manage?client.Inspect(cancel.Token):client.Session(cancel.Token);
                }
            }
            catch { Dispose(); throw; }
        }

        void Validate(ModuleDb sql)
        {
            if(phase=="code" && Environment.TickCount64-codeShown>=30_000)
                throw new InvalidOperationException("配对码已隐藏，请重新核对。");
            if(Read(sql,access.Account)!=access) throw Changed();
            if(phone=="") return;
            if(webPhone!=null && phone!=webPhone)throw WrongWebLogin();
            if(access.Phone!="" && access.Phone!=phone)
                throw new InvalidOperationException("登录身份与原账号不符。换号请使用新账号编号。");
            if(sql.Id("SELECT 1 FROM wa_identity WHERE phone=$p0 AND account<>$p1",phone,access.Account)==1)
                throw new InvalidOperationException("此登录身份已属于其他账号，请核对账号。");
            if(contact!=null && Maintenance.IsExcluded(sql,contact.Phone))
                throw new InvalidOperationException("该号码已被排除，接收授权已变化。");
        }

        public void CheckAccess(SqliteConnection db)=>Validate(new ModuleDb(db));

        public void Start(SqliteConnection db,JsonElement args)
        {
            if(args.Flag("includeArchived")!=includeArchived)throw Changed();
            if(!args.Flag("confirm") || phase!="ready") throw new InvalidOperationException("请核对当前登录身份及读取范围。");
            // A foreground web comparison cannot replace device authentication.
            // Check both again before granting access or saving a resume plan.
            if(webPhone!=null || args.TryGetProperty("webPhone",out _))
            {
                if(webPhone==null || phone!=webPhone || !args.TryGetProperty("webPhone",out var owner) ||
                   owner.ValueKind!=JsonValueKind.String || owner.GetString()!=webPhone)throw WrongWebLogin();
            }
            if(access.IsSeat && (args.Text("role")!=Role || args.Text("scope")!="rooms" || args.Text("peer")!="" ||
                !args.Flag("background") || args.Int("interval")!=0))throw Changed();
            var scope=access.IsSeat?null:Scope(args,phone);
            bool existing=args.Text("scope")=="known";
            bool follow=args.Text("scope")=="customers";
            if(direct!=null && (scope!=contact || existing!=(known!=null) || follow!=followCustomers || direct.Status!="WORKING" || direct.Me!=phone))throw Changed();
            followCustomers=follow;
            contact=scope;
            bool background=args.Flag("background");
            int minutes=args.Int("interval");
            bool live=args.Flag("liveEvents");
            if(live && (direct!=null || !background || minutes!=0))throw Changed();
            if(minutes is not (0 or 5 or 15 or 30))throw new InvalidOperationException("请重新选择接收频率。");
            interval=minutes*60;
            if(background && direct==null && interval==0)interval=contact==null?15:5;
            if(!background && (direct!=null||args.Flag("send"))) throw new InvalidOperationException("请先确认保持在线连接。");
            suggestFill=!access.IsSeat && args.Flag("suggestFill");
            FillWhenLinked=suggestFill && !existing && !follow && args.Flag("fillWhenLinked");
            send=args.Flag("send");
            sendFiles=args.Flag("sendFiles");
            if(sendFiles && (!access.IsSeat || !send))throw Changed();
            if(args.Flag("media") && !access.Media)throw Changed();
            if(direct!=null && args.Flag("media")!=receiveMedia)throw Changed();
            receiveMedia=args.Flag("media");
            profileNames=args.Flag("profileNames");
            if(profileNames && (!background || access.IsSeat))throw Changed();
            portraits=args.Flag("portraits");
            if(portraits && (!background || !receiveMedia || access.IsSeat))throw Changed();
            startedAt=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using(var tx=db.BeginTransaction())
            {
                var sql=new ModuleDb(db,tx);
                Validate(sql);
                if(existing || followCustomers)known=Known(sql);
                sql.Exec("""
                    INSERT INTO wa_identity(account,generation,phone,session,port,stamp) VALUES($p0,$p1,$p2,$p3,$p4,$p5)
                    ON CONFLICT(account) DO UPDATE SET generation=$p1,phone=$p2,session=$p3,port=$p4,stamp=$p5
                    """,access.Account,access.Generation,phone,source,port,Now);
                access=Read(sql,access.Account);
                sql.Log(direct==null?"核对 WAHA 登录身份":"核对设备登录身份",
                    (access.IsSeat?(Role=="vip"?"VIP ":"客服 ")+Account+" · 群目录及逐个授权的群聊":
                        "助理 "+Account+(contact!=null?" · 指定一位联系人":followCustomers?" · 跟随客户中心":known!=null?" · 仅本机已有私聊":" · 全部可用私聊"))+
                    (background?" · 锁定后继续后台接收":interval==0?" · 单次":$" · 每 {minutes} 分钟")+
                    (includeArchived?" · 含已归档私聊":"")+(receiveMedia?" · 允许媒体":"")+(send?" · 允许逐条确认发送":"")+
                    (profileNames?" · 补齐客户显示名":"")+(portraits?" · 自动采集会话头像":"")+(suggestFill?" · 对照客户中心生成补档建议":"")+(FillWhenLinked?" · 关联后自动补空":"")+
                    (live?" · WAHA 实时通知":"")+(sendFiles?" · 允许发送群附件":""));
                tx.Commit();
            }
            if(access.IsSeat)rooms=new(new(Account,Role,access.Generation));
            if(live)events=new(client!,phone,cancel.Token);
            if(direct!=null)
            {
                direct.Activate(receiveMedia,includeArchived,known?.Keys.ToHashSet(),followCustomers);
                phase="online";
                if(rooms!=null)RequestDeviceCatalog(rooms,direct.Connection);
            }
            else Begin(new ModuleDb(db));
            Background=background;
        }

        public void RetryArchive(SqliteConnection db,JsonElement args)
        {
            if(!Background || direct==null || !args.Flag("confirm") || args.Int("approval",-1)!=ApprovalVersion)
                throw new InvalidOperationException("请重新确认助理和历史接收范围。");
            CheckAccess(db);
            direct.RetryArchive(args.Int("approval"));
        }

        public void Code(SqliteConnection db,bool confirm)
        {
            if(!confirm || phase!="offline" || status!="SCAN_QR_CODE")
                throw new InvalidOperationException("请先确认需要扫码的本机会话。");
            CheckAccess(db);
            phase="loadingCode";
            if(client!=null)request=client.PairingCode(cancel.Token);
        }

        public void Check(SqliteConnection db)
        {
            if(phase!="code" && !(manage&&phase=="offline")) throw new InvalidOperationException("请重新核对会话。");
            CheckAccess(db);
            phase="checking";
            if(client!=null)request=client.Inspect(cancel.Token);
        }

        public void Control(SqliteConnection db,JsonElement args)
        {
            if(!manage||client==null||phase is not ("ready" or "offline") || !args.Flag("confirm"))
                throw new InvalidOperationException("请先核对身份并确认会话操作。");
            CheckAccess(db);
            string op=args.Text("operation",16);
            if(op is "stop" or "restart" or "logout" && (access.Phone==""||phone!=access.Phone))
                throw new InvalidOperationException("仅允许管理曾核对过的本人账号。请到本机 WAHA 管理其他会话。");
            phase="checking";
            request=client.Control(op,new(status,phone),true,cancel.Token);
        }

        public void Wake(SqliteConnection db)
        {
            CheckAccess(db);
            if(!Background || phase is not ("waiting" or "reconnecting") || direct!=null)
                throw new InvalidOperationException("请等待当前一轮完成。");
            resumeAt=nextCheck=0;
        }

        void Begin(ModuleDb sql)
        {
            recovering=false;
            changedChats=events?.TakeChanges(out recovering);
            linked=pending=duplicate=skipped=invalid=excluded=0;
            phase="syncing";
            QueueRound();
            FetchNext(sql);
        }

        void QueueRound()
        {
            offset=position=completed=0;
            visited.Clear();
            chats.Clear();
            directories.Clear();
            pages.Clear();
            if(rooms!=null)QueueRooms(rooms);
            else if(contact is { } chat)
            {
                visited.Add(chat.Phone);
                chats.Enqueue(chat);
            }
        }

        void Complete()
        {
            lastComplete=Now;
            rounds++;
            added+=linked+pending;
            request=null;
            phase=interval==0?"done":"waiting";
            resumeAt=Environment.TickCount64+interval*1000;
        }

        public string? Poll(SqliteConnection db)
        {
            var sql=new ModuleDb(db);
            Validate(sql);
            if(events?.Error is {} error)throw error;
            if(LiveWake)resumeAt=0;
            if(followCustomers && (phase is "waiting" or "reconnecting" || direct!=null && Background))RefreshCustomers(sql);
            if(direct!=null)
            {
                var picture=PollDevice(db,sql);
                if(Background)DrainReceipts(db,direct);
                return picture;
            }
            if(phase is "waiting" or "reconnecting")
            {
                if(Environment.TickCount64>=resumeAt)
                {
                    if(phase=="reconnecting")
                    {
                        phase="syncing";
                        FetchNext(sql);
                    }
                    else Begin(sql);
                }
                else nextCheck=Math.Min(resumeAt,Environment.TickCount64+1500);
                return null;
            }
            if(request==null||!request.IsCompleted)return null;
            try
            {
                string? image=AdvanceRequest(db,sql);
                retries=0;
                return image;
            }
            catch(WahaClient.Transient failure) when(Background)
            {
                // An outage can hide late rows behind old cursors, even in chats already visited.
                // Reconcile once per interrupted round. Repeated failures only rewind the affected list.
                if(!recovering && failure is not WahaClient.Throttled)
                {
                    recovering=true;
                    QueueRound();
                }
                else if(rooms==null)
                {
                    if(position>0 && pages.Restart())position=0;
                    if(offset>0 && directories.Restart())offset=0;
                }
                else RestartRooms(rooms);
                request=null;
                wahaApproval++;
                phase="reconnecting";
                retries++;
                var delay=Math.Min(120,2<<Math.Min(retries-1,6));
                resumeAt=Environment.TickCount64+delay*1000;
                return null;
            }
        }

        string? AdvanceRequest(SqliteConnection db,ModuleDb sql)
        {
            if(rooms!=null){ AdvanceRooms(db,sql,rooms); return null; }
            switch(request)
            {
                case Task<string> code:
                    request=null;
                    phase="code";
                    codeShown=Environment.TickCount64;
                    return code.GetAwaiter().GetResult();
                case Task<WahaClient.State> identity:
                    var state=identity.GetAwaiter().GetResult();
                    status=state.Status;
                    phone=state.Me;
                    phase=status=="WORKING" && phone!=""?"ready":"offline";
                    Validate(sql);
                    request=null;
                    return null;
                case Task<WahaClient.Page<WahaClient.Chat>> directory:
                    var list=directory.GetAwaiter().GetResult();
                    if(list.RawCount==0)
                    {
                        Complete();
                        return null;
                    }
                    if(directories.Rewind(list)) {offset=0;break;}
                    offset=Advance(directories.Seen,offset,list);
                    foreach(var chat in list.Rows)
                    {
                        if(chat.Phone==phone || known!=null && !known.ContainsKey(chat.Phone) || !visited.Add(chat.Route)) { skipped++; continue; }
                        chats.Enqueue(chat);
                    }
                    break;
                case Task<WahaClient.Page<WahaClient.Message>> messages:
                    var page=messages.GetAwaiter().GetResult();
                    var chatRow=chats.Peek();
                    if(page.RawCount>0)
                    {
                        if(pages.Rewind(page)) {position=0;break;}
                        int next=Advance(pages.Seen,position,page);
                        Save(db,chatRow,page);
                        position=next;
                    }
                    if(page.RawCount==0 || reached)
                    {
                        // A nonempty page that reached the previous boundary already
                        // moved the marker in the same transaction as its messages.
                        if(!reached && head!="")
                        {
                            using var tx=db.BeginTransaction();
                            var end=new ModuleDb(db,tx);
                            if(Allowed(end,chatRow.Phone))CommitEdge(end);
                            tx.Commit();
                        }
                        completed++;
                        chats.Dequeue();
                        position=0;
                        pages.Clear();
                    }
                    break;
            }
            FetchNext(sql);
            return null;
        }

        void FetchNext(ModuleDb sql)
        {
            if(rooms!=null){ FetchRooms(sql,rooms); return; }
            while(chats.TryPeek(out var chat))
            {
                if(Allowed(sql,chat.Phone))
                {
                    FetchMessages(sql,chat);
                    return;
                }
                excluded++;
                chats.Dequeue();
                position=0;
                pages.Clear();
            }
            if(contact!=null) Complete();
            else request=client!.Chats(phone,offset,Limit,cancel.Token);
        }

        // New arrivals can shift either list. Keep visited contacts and committed messages
        // across one restart, then let Advance reject a persistently repeated page.
        sealed class PageScan
        {
            internal readonly HashSet<string> Seen=new(StringComparer.Ordinal);
            readonly HashSet<string> starts=new(StringComparer.Ordinal);
            bool replayed;
            string tail="";
            internal void Clear(){ Seen.Clear(); starts.Clear(); replayed=false; tail=""; }
            internal bool Restart()
            {
                if(replayed)return false;
                Clear();
                replayed=true;
                return true;
            }
            internal bool Rewind<T>(WahaClient.Page<T> page)
            {
                if(replayed)return false;
                // A burst can push the previous tail several pages forward. Keep one raw
                // anchor per page, including groups and attachments that count towards the offset.
                var ids=page.RawIds;
                if(Seen.Contains(page.Fingerprint) || ids!=null && (starts.Overlaps(ids) || tail!="" && ids.Contains(tail)))
                    return Restart();
                if(ids?.FirstOrDefault(id=>id.Length is >0 and <=4096) is { } first)starts.Add(first);
                tail=ids?.LastOrDefault()??"";
                return false;
            }
        }

        // Only a completed history pass advances the top message. A crash or
        // transient failure replays at most previously accepted, idempotent rows.
        string cursor="",edge="",head="",headKey="";
        long newest,fullAt;
        bool reached,chronological;
        long previousTime,boundary;
        void FetchMessages(ModuleDb sql,WahaClient.Chat chat)
        {
            bool media=receiveMedia&&Assistant.CanReceiveMedia(sql,Account,chat.Phone);
            if(position==0)
            {
                // A new grant has no visibility into changes made while the app was closed.
                cursor=chat.Cursor+(media?"|media":"");
                head=headKey=edge="";
                newest=fullAt=boundary=0;
                reached=false;
                chronological=true;
                previousTime=long.MaxValue;
                if(!recovering && rounds>0)
                {
                    var saved=sql.Rows("""
                        SELECT edge,full_at FROM wa_sync WHERE account=$p0 AND generation=$p1 AND phone=$p2
                        """,r=>(Id:r.GetString(0),Full:r.GetInt64(1)),Account,access.Generation,cursor).SingleOrDefault();
                    if(saved.Full>DateTimeOffset.UtcNow.ToUnixTimeSeconds()-86400)
                    {
                        edge=saved.Id;
                        fullAt=saved.Full;
                    }
                }
            }
            request=client!.Messages(phone,chat.Id,position,Limit,cancel.Token,media,chat.Phone);
        }

        void CommitEdge(ModuleDb sql)
        {
            if(head=="")return;
            Validate(sql);
            sql.Exec("""
                INSERT INTO wa_sync(account,generation,phone,edge,newest,full_at)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5)
                ON CONFLICT(account,generation,phone) DO UPDATE SET
                    edge=excluded.edge,newest=excluded.newest,full_at=excluded.full_at
                WHERE wa_sync.edge<>excluded.edge OR wa_sync.full_at<>excluded.full_at
                """,Account,access.Generation,cursor,chronological?head:"",newest,reached?fullAt:DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }

        int Advance<T>(HashSet<string> seen,int at,WahaClient.Page<T> page)
        {
            if(!seen.Add(page.Fingerprint))
                throw new InvalidOperationException("服务返回了重复页面，已停止接收。此前保存的记录仍在。");
            if(at+page.RawCount>1_000_000)
                throw new InvalidOperationException("单个列表已达到本轮读取上限，请核对已收到的范围。");
            invalid+=page.Invalid;
            skipped+=page.Skipped;
            return at+page.RawCount;
        }

        string? PollDevice(SqliteConnection db,ModuleDb sql)
        {
            var device=direct!;
            ExpireHistory();
            status=device.CheckedStatus(phone);
            if(status is "FAILED" or "REVOKED")
                throw new InvalidOperationException(device.Error.Length==0?"设备已退出，请重新配对。":device.Error);
            if(status!="WORKING")
            {
                if(Background)
                {
                    if(status=="SCAN_QR_CODE")throw new InvalidOperationException("设备已退出，请重新配对。");
                    phase="reconnecting";
                    if(rooms!=null)ClearDeviceCatalog(rooms);
                    nextCheck=Environment.TickCount64+1000;
                    if(rooms==null && device.CanDrain)DrainInbox(db,sql,device);
                }
                else if(status=="SCAN_QR_CODE")
                {
                    if(phase=="loadingCode" && device.Image.Length>0)
                    {
                        phase="code";
                        codeShown=Environment.TickCount64;
                        return device.Image;
                    }
                    if(phase!="code")phase="offline";
                }
                return null;
            }
            if(!Background)
            {
                phase="ready";
                return null;
            }
            phase="online";
            nextCheck=Environment.TickCount64+1000;
            if(rooms!=null)
            {
                PollDeviceRooms(db,rooms);
                return null;
            }
            DrainInbox(db,sql,device);
            return null;
        }

        void DrainInbox(SqliteConnection db,ModuleDb sql,DirectClient device)
        {
            if(!device.PacketsReady)return;
            var batch=device.Poll(
                p=>Allowed(sql,p),
                p=>receiveMedia && Assistant.CanReceiveMedia(sql,Account,p),
                (p,id,_)=>ExternalIds(sql,p,id).Count);
            var directory=device.PollDirectory();
            if(batch.Count==0 && directory.Count==0)return;
            // One short transaction for the whole page rather than a disk commit per
            // phone. The UI shares this connection, so yield before another page.
            using var tx=db.BeginTransaction();
            var write=new ModuleDb(db,tx);
            Validate(write);
            using(var commands=write.ReuseCommands())
            {
                foreach(var group in batch.GroupBy(r=>r.Phone))
                {
                    if(!Allowed(write,group.Key))continue;
                    visited.Add(group.Key);
                    var rows=group.Select(r=>r.Message).ToArray();
                    SavePage(write,new(group.Key[1..]+"@c.us",group.Key,null),new(rows,rows.Length,0,0,""));
                }
                if(directory.Count>0)
                {
                    var granted=directory.Where(row=>Allowed(write,row.Phone)).ToArray();
                    if(granted.Length>0)
                    {
                        Committed|=Workspace.SavePrivateDirectory(write,Account,access.Generation,granted);
                        foreach(var row in granted)
                        {
                            directoryPhones.Add(row.Phone);
                            QueuePortrait(row.Phone);
                            visited.Add(row.Phone);
                        }
                    }
                }
            }
            tx.Commit();
            completed=visited.Count;
            added=linked+pending;
            if(batch.Count>0)lastComplete=Now;
        }

        void Save(SqliteConnection db,WahaClient.Chat chat,WahaClient.Page<WahaClient.Message> page)
        {
            if(page.Rows.Length==0)return;
            using var tx=db.BeginTransaction();
            var sql=new ModuleDb(db,tx);
            Validate(sql);
            if(!Allowed(sql,chat.Phone))return;
            using var commands=page.Rows.Length>1?sql.ReuseCommands():null;
            SavePage(sql,chat,page);
            tx.Commit();
            client?.RememberMedia(page.Rows);
        }

        void SavePage(ModuleDb sql,WahaClient.Chat chat,WahaClient.Page<WahaClient.Message> page)
        {
            long before=sql.Id("SELECT total_changes()");
            long keepLast=0;
            string preserve="";
            var targets=changedChats?.GetValueOrDefault(chat.Phone);
            if(direct==null)
            {
                WahaClient.Message? latest=null;
                bool tied=false;
                foreach(var message in page.Rows)
                {
                    if(message.At>0)targets?.Remove(message.Id);
                    // A text-only replay can still identify the last stored attachment.
                    if(message.ReceiptOnly && (message.At==0 || ExistingExternal(sql,chat.Phone,message)==null))continue;
                    // An out-of-order history cannot supply a safe stopping point for the next pass.
                    if(message.At>previousTime)chronological=false;
                    previousTime=message.At;
                    if(message.At>newest)
                    {
                        newest=message.At;
                        head=message.Id;
                        headKey="";
                        latest=message;
                        tied=false;
                    }
                    else if(message.At==newest && message.Id!=head)tied=true;
                }
                // WAHA lists newest first. If the head is already stored, a late row in its
                // second must not displace it or a newer local reply that arrived between pages.
                if(tied && latest!=null)headKey=ExistingExternal(sql,chat.Phone,latest)??"";
                if(tied)preserve=headKey;
            }
            else if(page.Rows.Length>1)
            {
                // Direct history is oldest first. A replayed tail outranks a late row in its second.
                long at=page.Rows.Max(m=>m.At);
                var tail=page.Rows.Last(m=>m.At==at);
                if(at>0 && page.Rows.Any(m=>m.Id!=tail.Id && m.At==at) && !page.Rows.Any(m=>m.At==at && m.Notify))
                    preserve=ExistingExternal(sql,chat.Phone,tail)??"";
            }
            if(preserve!="")
                keepLast=sql.Id("""
                    SELECT t.last_message FROM as_pending p JOIN ws_message m ON m.id=p.message
                    JOIN ws_thread t ON t.id=m.thread AND t.account=p.account
                    WHERE p.account=$p0 AND p.phone=$p1 AND p.external=$p2
                    """,Account,chat.Phone,preserve);
            int beforeMessages=suggestFill?(int)sql.Id("SELECT max(id) FROM ws_message"):0;
            var count=new int[3];
            int archived=0,incremental=0;
            var saved=new List<string>();
            string first="",last="";
            var ordered=direct==null?page.Rows.Reverse():page.Rows;
            foreach(var message in ordered.OrderBy(x=>x.At))
            {
                var external=message.Id==head && headKey!=""?headKey:External(sql,chat.Phone,message);
                if(external==""){skipped++;continue;}
                if(message.Id==head)headKey=external;
                if(message.Change!="" && HandleChange(sql,chat.Phone,external,message))
                {
                    if(message.FromMe)Workspace.UpdateAck(sql,Account,chat.Phone,external,message.Ack);
                    if(message.Change=="edit" && message.At>0)ObserveOriginal(sql,chat.Phone,external,message);
                    if(message.Id==edge)boundary=message.At;
                    count[0]++;
                    continue;
                }
                // A second in-flight copy or a replay after reconnect can lose the caption.
                // A replay of an already stored file may advance its receipt, never replace it.
                bool replay=client?.SavedFile(message.Id)==true || message.Attachment!=null && sql.Id("""
                    SELECT 1 FROM as_pending p LEFT JOIN as_meta a ON a.message=p.message
                    WHERE p.account=$p0 AND p.phone=$p1 AND p.external=$p2 AND p.outgoing=$p3
                      AND (a.attachment IS NOT NULL OR EXISTS(SELECT 1 FROM wa_waiting_media WHERE pending=p.id))
                    """,Account,chat.Phone,external,message.FromMe)==1;
                if(message.ReceiptOnly || replay)
                {
                    Workspace.UpdateAck(sql,Account,chat.Phone,external,message.Ack);
                    if(message.ReceiptOnly)
                    {
                        ReceiveReactions(sql,chat.Phone,external,message);
                        if(message.At==0 && message.Reactions!=null)continue;
                        skipped++;
                    }
                    else
                    {
                        ObserveOriginal(sql,chat.Phone,external,message);
                        count[0]++;
                    }
                    if(message.Id==edge)boundary=message.At;
                    continue;
                }
                var stamp=DateTimeOffset.FromUnixTimeSeconds(message.At).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
                if(first=="") first=stamp;
                last=stamp;
                // A single device page can mix archived history with new messages from the same person.
                bool fromArchive=direct==null?chat.Archived==true:message.Archived;
                bool live=direct==null?Background&&message.At>startedAt:message.Notify;
                int result;
                try
                {
                    result=Assistant.ReceiveDevice(sql,Account,chat.Phone,external,stamp,WithEarlyReceipts(message),fromArchive,live,
                        fillGeneration:suggestFill?access.Generation:null,fillWhenLinked:FillWhenLinked);
                }
                // A conflicting replay cannot replace a verified original. Keep other
                // conversations online. Permission, storage and identity errors still stop the job.
                catch(Assistant.MessageConflict) when(direct!=null){invalid++;continue;}
                if(message.Change=="edit")ApplyChange(sql,chat.Phone,external,message);
                ObserveOriginal(sql,chat.Phone,external,message);
                if(result!=0)
                {
                    saved.Add(message.Id);
                    if(fromArchive)archived++;
                    if(live)incremental++;
                }
                count[result]++;
                if(message.Id==edge && result==0)boundary=message.At;
            }
            if(saved.Count>0)QueuePortrait(chat.Phone);
            if(suggestFill && count[2]>0)Assistant.SuggestReceived(sql,Account,chat.Phone,beforeMessages);
            if(keepLast>0 && count[2]>0)
                sql.Exec("UPDATE ws_thread SET last_message=$p0 WHERE id=(SELECT thread FROM ws_message WHERE id=$p0) AND last_message<>$p0",keepLast);
            // Several messages can share the cursor's second and span multiple pages.
            // Follow named changes to the actual HTTP row. Untargeted hints only extend the normal scan by a few pages.
            reached=chronological && edge!="" && previousTime<boundary &&
                (targets==null || targets.Count==0 || pages.Seen.Count>=3 && targets.Count==1 && targets.Contains(""));
            if(saved.Count>0)
            {
                var digest="wa:"+Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(saved)));
                sql.Exec("""
                    INSERT INTO auto_batch(account,generation,digest,file,folder,stamp,received,applied,pending,skipped,started,ended)
                    VALUES($p0,$p1,$p2,$p3,'',$p4,$p5,$p6,$p7,$p8,$p9,$p10)
                    """,Account,access.Generation,digest,direct!=null?"设备直连 · 私聊":receiveMedia?"WAHA · 私聊与附件":"WAHA · 私聊文字",
                    Now,page.RawCount,count[2],count[1],page.RawCount-count[2]-count[1],first,last);
            }
            bool changed=sql.Id("SELECT total_changes()")!=before;
            if(reached)CommitEdge(sql);
            if(changed)Committed=true;
            archivedReceived+=archived;
            if(direct!=null)
            {
                liveReceived+=incremental;
                historyReceived+=saved.Count-incremental;
            }
            if(incremental>0)lastLive=Now;
            if(incremental<saved.Count)lastHistory=Now;
            duplicate+=count[0];
            pending+=count[1];
            linked+=count[2];
        }

        string External(ModuleDb sql,string peer,WahaClient.Message message)=>
            ExistingExternal(sql,peer,message)??"wa:"+message.Id;

        string? ExistingExternal(ModuleDb sql,string peer,WahaClient.Message message)
        {
            var matches=ExternalIds(sql,peer,message.Id);
            // Ambiguous aliases cannot establish a message identity. Do not replace
            // either original or stop the direct inbox on a single bad replay.
            if(matches.Count>1 && (direct!=null || message.Change!="" || message.Reactions!=null))return "";
            if(matches.Count>1) throw new InvalidOperationException("同一消息存在多个旧编号，请核对原会话。");
            return matches.SingleOrDefault();
        }

        List<string> ExternalIds(ModuleDb sql,string peer,string id)
        {
            // The old bridge could save a bare ID or either serialized JID spelling.
            var rest=id[(id.IndexOf('_')+1)..];
            var bare=rest[(rest.IndexOf('_')+1)..];
            return sql.Rows("WITH candidate(owner,peer,token,jid,longJid) AS (VALUES ($p0,$p1,$p2,$p3,$p4)) "+Workspace.ExternalIds,
                r=>r.GetString(0),access.Account,peer,bare,rest,rest.Replace("@c.us_","@s.whatsapp.net_",StringComparison.Ordinal));
        }

        public void EnableSend(SqliteConnection db,JsonElement args)
        {
            if(!args.Flag("confirm") || args.Text("account",30)!=Account || args.Text("phone",24)!=Phone ||
                args.Int("approval",-1)!=ApprovalVersion || Role!="assistant" || send || Sending!=null)
                throw new InvalidOperationException("请重新核对当前助理连接并确认发送授权。");
            CheckPeer(db,args.Text("peer",24),false);
            new ModuleDb(db).Log("授权逐条发送","助理 "+Account+" · 当前在线连接");
            if(cancelSend.IsCancellationRequested)
            {
                cancelSend.Dispose();
                cancelSend=new();
            }
            send=true;
        }

        public void CheckPeer(SqliteConnection db,string peer,bool outgoing)
        {
            CheckAccess(db);
            if(access.IsSeat||!Background||phase=="reconnecting" || (direct!=null&&direct.Status!="WORKING"))
                throw new InvalidOperationException("请先在账号管理开启在线连接。");
            if(direct?.ArchiveWaiting==true)throw new InvalidOperationException("设备仍在核对归档状态，请稍后再试。");
            if(!ValidPhone(peer)||peer==phone || !Allowed(new ModuleDb(db),peer))
                throw new InvalidOperationException("请核对客户完整号码、排除名单及当前连接范围。");
            if(outgoing && !send)throw new InvalidOperationException("当前连接只允许接收。请在会话中点击「在线发送」并确认授权。");
        }

        public CancellationToken ContactToken(bool photo)
        {
            if(direct?.ContactsPaused==true)throw new InvalidOperationException("请等待设备核对归档状态后再查询联系人。");
            if(photo&&!receiveMedia)throw new InvalidOperationException("请先在本次连接中开启媒体权限。");
            return cancel.Token;
        }

        public Task<object> LookupContact(string peer,bool photo,bool thumbnail,CancellationToken token)=>direct!=null
            ?direct.LookupContact(peer,photo,thumbnail,token)
            :client!.LookupContact(phone,peer,photo,token);

        public void CheckPayload(JsonElement args)
        {
            if(args.Text("expectedFile",32)=="")return;
            if(!receiveMedia)throw new InvalidOperationException("请先在本次连接中开启媒体权限。");
        }

        public Task<WahaClient.Sent> Send(Workspace.Outbound item,object serial,SqliteConnection db)
        {
            var token=cancelSend.Token;
            if(direct!=null)return direct.Send(phone,item.Phone,item.Text,item.Filename,item.Bytes,true,token,item.ReplyTo);
            // Excluding one recipient need not change the all-chat grant.
            return client!.Send(phone,item.Phone,item.Text,item.Filename,item.Bytes,true,token,()=>{
                lock(serial)
                {
                    token.ThrowIfCancellationRequested();
                    CheckPeer(db,item.Phone,true);
                    if(!item.MatchesRecipient(new ModuleDb(db)))
                        throw new InvalidOperationException("客户归属、状态或收件号码已变化，请重新核对。");
                }
            },item.ReplyTo);
        }

        public void Lock()
        {
            // Invalidate the previous UI's handles and history anchors without
            // changing the stream or its group subscription tokens.
            cancelSend.Cancel();
            CancelHistory();
            StopBook();
            bool revokeFiles=sendFiles && direct!=null;
            send=sendFiles=false;
            if(rooms!=null)
            {
                rooms.Approval="";
                if(revokeFiles && (rooms.Ready || rooms.ByGroup.Count>0))SetDeviceWatches(rooms);
            }
            Ticket=Guid.NewGuid().ToString("N");
        }

        public void Dispose()
        {
            StopBook();
            CancelPortrait();
            cancelSend.Cancel();
            cancelSend.Dispose();
            cancel.Cancel();
            cancel.Dispose();
            client?.Dispose();
            direct?.Dispose();
            sessionLease?.Dispose();
            accountLease.Dispose();
        }
    }
}
