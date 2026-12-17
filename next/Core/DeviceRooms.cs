using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Nexus;

internal sealed partial class DeviceImport
{
    object SeatAction(SqliteConnection db,string action,JsonElement args)
    {
        string role=args.Text("role",20),account=args.Text("account",30);
        if(role is not ("support" or "vip"))throw Changed();
        if(action=="seat.poll")
        {
            string operation=args.Text("operation",32);
            if(!receipts.TryGetValue(operation,out var r)||r.Role!=role||r.Account!=account)
                throw new InvalidOperationException("本次发送结果已失效，请核对手机与群聊记录。");
            return new {operation,r.Phase,r.Error};
        }
        if(!jobs.TryGetValue(args.Text("ticket",40),out var job) || !job.Background ||
            job.Role!=role || job.Account!=account)throw Changed();
        job.CheckAccess(db);
        switch(action)
        {
            case "seat.directory": return job.Directory(new ModuleDb(db),args);
            case "seat.refresh": return job.RefreshRooms();
            case "seat.watch":
            case "seat.unwatch":
                var result=job.Subscribe(db,args,action=="seat.watch",serial);
                revision++;
                return result;
            case "seat.prepare": return job.Review(db,args,action).Preview();
            case "seat.resolve":
                var resolved=job.Review(db,args,action);
                revision++;
                return new {operation=resolved.Operation,phase="checked_"+args.Text("verified"),error=""};
            case "seat.send":
                var item=job.Review(db,args,action);
                StartTransfer(job,item.Operation,()=>job.Send(item,serial,db),(connection,phase,sent)=>
                    SeatOnline.Finish(connection,item,phase,sent),item.Id);
                return new {operation=item.Operation,phase="sending",error=""};
            default: throw new ArgumentException("没有此群聊操作。");
        }
    }

    sealed partial class Job
    {
        // A new subscription is a new grant, including when the same room is
        // immediately reselected. Never commit a late page under a later grant.
        sealed record Subscription(int Id,WahaClient.GroupHeader Group,long Since,bool Media)
        {
            public Func<WahaClient.RoomMessage,bool>? AllowMedia;
            public readonly string Token=Guid.NewGuid().ToString("N");
            public SeatOnline.Link? Link;
            public readonly PageScan Pages=new();
            public int Position;
            public long Previous,Newest,Boundary;
            public string Head="",Edge="";
            public bool Scanned,Chronological;

            public void Reset()
            {
                Link=null;
                Position=0;
            }
        }

        sealed class RoomState(SeatOnline.Seat seat)
        {
            public readonly SeatOnline.Seat Seat=seat;
            public readonly Dictionary<string,WahaClient.GroupHeader> Catalog=new();
            public readonly Dictionary<int,Subscription> Watching=new();
            public readonly Queue<Subscription> Queue=new();
            public readonly Dictionary<string,Subscription> ByGroup=new();
            public string Connection="",Request="";
            public long Deadline;
            public long RefreshAt;
            public bool Ready;
            public string Approval="",Notice="";
            public int ApprovedVersion;
        }
        RoomState? rooms;

        bool Ready(RoomState state)=>state.Ready && (direct==null || state.Connection!="" && state.Connection==direct.Connection);

        public object Directory(ModuleDb sql,JsonElement args)
        {
            var state=rooms??throw Changed();
            if(!Ready(state))return new {ready=false,rows=Array.Empty<object>(),total=0};
            var query=args.Text("query",120);
            var items=state.Catalog.Values.Where(g=>g.title.Contains(query,StringComparison.OrdinalIgnoreCase) ||
                g.group.Contains(query,StringComparison.OrdinalIgnoreCase)).ToList();
            var links=sql.Rows("SELECT jid,room FROM seat_link WHERE account=$p0 AND generation=$p1",
                r=>(jid:r.GetString(0),id:r.GetInt32(1)),Account,access.Generation).ToDictionary(x=>x.jid,x=>x.id);
            var rows=items.Skip(Math.Max(0,args.Int("offset"))).Take(50).Select(g=>{
                int id=links.GetValueOrDefault(g.group);
                var grant=state.Watching.GetValueOrDefault(id);
                return new {jid=g.group,g.title,id,watching=grant!=null,media=grant?.Media==true};
            }).ToArray();
            return new {ready=true,rows,total=items.Count};
        }

        public object RefreshRooms()
        {
            var state=rooms??throw Changed();
            if(phase=="reconnecting")throw new InvalidOperationException("请等待本机连接恢复。");
            if(direct!=null)
            {
                if(Ready(state))RequestDeviceCatalog(state,state.Connection);
            }
            else if(state.Ready)
            {
                state.Ready=false;
                state.Catalog.Clear();
                state.Approval="";
                offset=0;
                if(phase=="waiting")resumeAt=nextCheck=0;
            }
            return new {ready=false};
        }

        public object Subscribe(SqliteConnection db,JsonElement args,bool watch,object serial)
        {
            var state=rooms??throw Changed();
            int id=args.Int("id",-1);
            if(!watch)
            {
                if(Sending?.Room==id)throw new InvalidOperationException("此群正在发送消息，请等结果返回后再停止接收。");
                if(!state.Watching.Remove(id))throw Changed();
                if(history?.Scope.Id==id)CancelHistory();
                state.Approval="";
                if(direct!=null)SetDeviceWatches(state);
                return new {id};
            }
            string jid=args.Text("jid",64);
            bool media=args.Flag("media");
            if(!args.Flag("confirm") || id<0 || !Ready(state) || phase is not ("waiting" or "syncing" or "online") ||
               !state.Catalog.TryGetValue(jid,out var group) || group.title!=args.Text("title",120))throw Changed();
            using(var tx=db.BeginTransaction())
            {
                var sql=new ModuleDb(db,tx);
                Validate(sql);
                int known=(int)sql.Id("SELECT room FROM seat_link WHERE account=$p0 AND generation=$p1 AND jid=$p2",
                    Account,access.Generation,jid);
                if(known!=0 && (known!=id || state.Watching.ContainsKey(id)))throw Changed();
                id=SeatOnline.Bind(sql,state.Seat,group,known==0?id:0,args.Text("expectedName",120));
                sql.Log(media?"授权接收群聊文字和附件":"授权接收群聊文字",(Role=="vip"?"VIP ":"客服 ")+Account+" · 会话 #"+id);
                tx.Commit();
            }
            var grant=new Subscription(id,group,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),media);
            if(media && direct==null)grant.AllowMedia=row=>{
                lock(serial)
                {
                    if(!Current(state,grant)||cancel.IsCancellationRequested)return false;
                    CheckAccess(db);
                    return SeatOnline.CanReceiveFile(new ModuleDb(db),id,row.Id,row.Sender);
                }
            };
            state.Watching.Add(id,grant);
            if(direct!=null)SetDeviceWatches(state);
            else if(phase=="waiting")resumeAt=nextCheck=0;
            else state.Queue.Enqueue(grant);
            return new {id};
        }

        public SeatOnline.Outbound Review(SqliteConnection db,JsonElement args,string action)
        {
            var state=rooms??throw Changed();
            int version=ApprovalVersion;
            if(direct?.ArchiveWaiting==true)throw new InvalidOperationException("设备仍在核对归档状态，请稍后再试。");
            if(!send)throw new InvalidOperationException("本次连接只允许接收，请重新连接并勾选允许逐条发送。");
            if(Sending!=null)throw new InvalidOperationException("此账号有一条消息正在发送，请等待结果。");
            bool begin=action!="seat.prepare";
            if(!Ready(state) || phase is not ("waiting" or "syncing" or "online") ||
                !state.Watching.TryGetValue(args.Int("id"),out var grant) || grant.Group.group!=args.Text("jid",64) ||
                begin && (state.ApprovedVersion!=version || state.Approval=="" || state.Approval!=args.Text("operation",32)))throw Changed();
            state.Approval="";
            var item=SeatOnline.Prepare(db,state.Seat,args,begin,action=="seat.resolve",sendFiles);
            if(!begin){state.Approval=item.Operation;state.ApprovedVersion=version;}
            return item;
        }

        public Task<WahaClient.Sent> Send(SeatOnline.Outbound item,object serial,SqliteConnection db)
        {
            var token=cancelSend.Token;
            if(direct!=null)
            {
                var state=rooms!;
                return direct.SendRoom(state.Connection,state.Watching[item.Id].Token,item,token);
            }
            // The identity GET can outlive a pause or revocation in another window.
            // Recheck the grant under the desktop lock without holding it over I/O.
            return client!.SendRoom(phone,item.Jid,item.Text,true,token,()=>{
                lock(serial)
                {
                    token.ThrowIfCancellationRequested();
                    CheckAccess(db);
                }
            },item.Filename,item.Bytes,item.ReplyTo);
        }

        void QueueRooms(RoomState state)
        {
            if(!state.Ready)state.Catalog.Clear();
            else if(recovering || Environment.TickCount64>=state.RefreshAt)RefreshRooms();
            state.Queue.Clear();
            foreach(var grant in state.Watching.Values)
            {
                grant.Reset();
                grant.Pages.Clear();
                state.Queue.Enqueue(grant);
            }
        }

        static bool Current(RoomState state,Subscription grant)=>
            ReferenceEquals(state.Watching.GetValueOrDefault(grant.Id),grant);

        void RestartRooms(RoomState state)
        {
            // Interleaved groups may all have an unfinished page when the connection drops.
            foreach(var grant in state.Queue)
                if(grant.Position>0 && grant.Pages.Restart())grant.Reset();
            if(!state.Ready && offset>0 && directories.Restart())
            {
                offset=0;
                state.Catalog.Clear();
            }
        }

        void FetchRooms(ModuleDb sql,RoomState state)
        {
            if(!state.Ready)
            {
                request=client!.GroupHeaders(phone,offset,cancel.Token);
                return;
            }
            while(state.Queue.TryPeek(out var grant))
            {
                if(!Current(state,grant)){ state.Queue.Dequeue(); continue; }
                if(grant.Link==null)
                {
                    var link=SeatOnline.Read(sql,state.Seat,grant.Id);
                    if(link.Jid!=grant.Group.group)throw Changed();
                    grant.Link=link;
                    // A stopped subscription may have missed changes behind its old edge.
                    grant.Edge=!recovering && grant.Scanned && link.FullAt>DateTimeOffset.UtcNow.ToUnixTimeSeconds()-86400?link.Edge:"";
                    grant.Head="";
                    grant.Previous=long.MaxValue;
                    grant.Chronological=true;
                    grant.Newest=grant.Boundary=0;
                }
                request=client!.RoomMessages(phone,grant.Group.group,grant.Position,Limit,cancel.Token,grant.AllowMedia);
                return;
            }
            Complete();
        }

        void AcceptCatalog(RoomState state)
        {
            state.Ready=true;
            state.RefreshAt=Environment.TickCount64+300_000;
            state.Notice="";
            foreach(var grant in state.Watching.Values.ToArray())
            {
                if(state.Catalog.GetValueOrDefault(grant.Group.group)==grant.Group)continue;
                state.Watching.Remove(grant.Id);
                state.Notice="部分群已改名或不在最新目录中，已暂停这些群，请重新核对。";
                Committed=true;
            }
        }

        void AdvanceRooms(SqliteConnection db,ModuleDb sql,RoomState state)
        {
            if(request is Task<WahaClient.Headers> catalog)
            {
                var page=catalog.GetAwaiter().GetResult();
                if(page.Count>0)
                {
                    int before=state.Catalog.Count;
                    foreach(var group in page.Rows)
                        if(!state.Catalog.TryAdd(group.group,group) && state.Catalog[group.group]!=group)
                            throw new InvalidOperationException("同一群编号返回了不同群名，请重新核对。");
                    offset+=page.Count;
                    invalid+=page.Count-page.Rows.Length;
                    if(before==state.Catalog.Count || offset>10000)
                        throw new InvalidOperationException("群目录重复或超过一万条，已停止接收，请核对本机服务。");
                }
                else AcceptCatalog(state);
            }
            else if(request is Task<WahaClient.Page<WahaClient.RoomMessage>> messages)
            {
                var grant=state.Queue.Peek();
                if(!Current(state,grant))
                {
                    _=messages.Exception;
                    state.Queue.Dequeue();
                }
                else SaveRoom(db,state,grant,messages.GetAwaiter().GetResult());
            }
            FetchRooms(sql,state);
        }

        void SaveRoom(SqliteConnection db,RoomState state,Subscription grant,WahaClient.Page<WahaClient.RoomMessage> page)
        {
            if(page.RawCount>0 && grant.Pages.Rewind(page))
            {
                grant.Reset();
                state.Queue.Enqueue(state.Queue.Dequeue());
                return;
            }
            if(page.RawCount>0)grant.Position=Advance(grant.Pages.Seen,grant.Position,page);
            foreach(var item in page.Rows)
            {
                if(item.At==0)continue;
                if(item.At>grant.Previous)grant.Chronological=false;
                grant.Previous=item.At;
                if(item.Id==grant.Edge)grant.Boundary=item.At;
                else if(item.ReceiptOnly)continue;
                if(item.At>grant.Newest){ grant.Head=item.Id; grant.Newest=item.At; }
            }
            var link=grant.Link!;
            // WAHA can place another message from this same second on the next page.
            bool boundary=grant.Chronological && grant.Previous<grant.Boundary;
            bool done=page.RawCount==0 || boundary;
            long stamp=boundary?link.FullAt:DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            // Interrupted history scans must replay from the last complete boundary.
            string head=grant.Chronological?grant.Head:"";
            bool move=done && (grant.Chronological ? head!="" && (head!=link.Edge || link.FullAt!=stamp) : link.Edge!="");
            if(move || page.Rows.Length!=0)
            {
                using var tx=db.BeginTransaction();
                var sql=new ModuleDb(db,tx);
                Validate(sql);
                long before=sql.Id("SELECT total_changes()");
                using var commands=page.Rows.Length>1?sql.ReuseCommands():null;
                var count=SeatOnline.Save(sql,state.Seat,link,page.Rows,grant.Since,move?head:null,stamp);
                bool changed=sql.Id("SELECT total_changes()")!=before;
                tx.Commit();
                Committed|=changed;
                linked+=count.added;
                duplicate+=count.duplicate;
                skipped+=count.skipped;
            }
            // Let other groups receive their latest page during a long backfill.
            state.Queue.Dequeue();
            if(!done)state.Queue.Enqueue(grant);
            else
            {
                completed++;
                grant.Scanned=true;
                grant.Pages.Clear();
                grant.Reset();
            }
        }
    }
}
