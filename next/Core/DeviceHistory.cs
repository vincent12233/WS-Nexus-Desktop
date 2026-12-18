using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

internal sealed partial class DeviceImport
{
    object HistoryAction(SqliteConnection db,string action,JsonElement args)
    {
        if(!jobs.TryGetValue(args.Text("ticket",40),out var job) || !job.Background || !job.Direct ||
            job.Account!=args.Text("account",30) || job.Role!=args.Text("role",20))
            throw new InvalidOperationException("请先为当前账号开启设备直连，并确认接收范围。");
        var result=job.History(db,action,args);
        if(job.Committed){revision++;job.Committed=false;}
        return result;
    }

    sealed partial class Job
    {
        sealed record HistoryScope(string Connection,int Approval,int Id,string Target,string Grant,int Customer,int Version);
        sealed record PageRequest(HistoryScope Scope,DirectClient.HistoryPoint Point,DirectClient.HistoryRequest Request,long Deadline);
        PageRequest? history;

        static string LocalStamp(long seconds)=>DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime
            .ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);

        HistoryScope HistoryTarget(ModuleDb sql,JsonElement args)
        {
            Validate(sql);
            var connection=direct!.Connection;
            if(phase!="online" || connection=="" || direct.ArchiveWaiting)
                throw new InvalidOperationException("请等待设备重连并核对归档状态。");
            if(rooms is {} state)
            {
                if(!Ready(state) || !state.Watching.TryGetValue(args.Int("id"),out var grant) ||
                    grant.Group.group!=args.Text("jid",64))throw Changed();
                return new(connection,ApprovalVersion,grant.Id,grant.Group.group,grant.Token,0,0);
            }
            var peer=args.Text("phone",24);
            int thread=args.Int("threadId"),customer=args.Int("customerId"),version=args.Int("version",-1);
            if(!ValidPhone(peer) || peer==phone || !Allowed(sql,peer) ||
                sql.Id("""
                    SELECT 1 FROM ws_thread t JOIN ws_customer c ON t.customer=c.id
                    WHERE t.account=$p0 AND t.id=$p1 AND c.id=$p2 AND c.phone=$p3 AND c.version=$p4 AND c.archived=0
                    """,Account,thread,customer,peer,version)!=1)throw Changed();
            return new(connection,ApprovalVersion,thread,peer,"",customer,version);
        }

        DirectClient.HistoryPoint? Oldest(ModuleDb sql,HistoryScope scope)
        {
            // Never send a local, imported or redacted record to the device as an anchor.
            // A later page can add more messages at the same second. Prefer its last
            // inserted key in a tie so that a subsequent request can advance.
            bool group=scope.Grant!="";
            var item=sql.Rows(group?"""
                SELECT s.external,m.stamp,m.outgoing,m.sender FROM as_room_message m
                CROSS JOIN seat_seen s ON s.message=m.id AND s.room=m.room
                WHERE m.room=$p0 ORDER BY m.stamp,m.id DESC LIMIT 1
                """:"""
                SELECT p.external,m.stamp,m.outgoing,'' FROM ws_message m CROSS JOIN as_pending p ON p.message=m.id
                WHERE m.thread=$p0 AND p.account=$p1 AND p.phone=$p2 AND (p.archived=0 OR $p3) AND p.external GLOB 'wa:*'
                  AND NOT EXISTS(SELECT 1 FROM maintenance_cleared d WHERE d.message=m.id)
                ORDER BY m.stamp,m.id DESC LIMIT 1
                """,r=>new {id=r.GetString(0),stamp=r.GetString(1),outgoing=r.GetBoolean(2),author=r.GetString(3)},
                group?[scope.Id]:[scope.Id,Account,scope.Target,direct!.ArchiveVerified]).SingleOrDefault();
            if(item==null)return null;
            var key=DirectClient.ReferenceKey(item.id,scope.Target,item.outgoing,group);
            if(key==null || !DateTimeOffset.TryParseExact(item.stamp,"yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal,out var time))return null;
            string author=group && !item.outgoing?item.author:"";
            if(author.StartsWith('+'))author=author[1..]+"@s.whatsapp.net";
            return new(key,time.ToUnixTimeSeconds(),item.outgoing,author);
        }

        void CancelHistory()
        {
            if(history==null)return;
            direct!.EndHistory(history.Request);
            history=null;
        }

        void ExpireHistory()
        {
            if(history is {} page && (page.Deadline<=Environment.TickCount64 ||
                page.Scope.Approval!=ApprovalVersion || page.Scope.Connection!=direct!.Connection ||
                rooms!=null && rooms.Watching.GetValueOrDefault(page.Scope.Id)?.Token!=page.Scope.Grant))
                CancelHistory();
        }

        string HistoryAnchor(HistoryScope target,DirectClient.HistoryPoint point)=>Convert.ToHexString(
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {Ticket,target,point})));

        public object History(SqliteConnection db,string action,JsonElement args)
        {
            ExpireHistory();
            var sql=new ModuleDb(db);
            if(action is "device.historyInfo" or "device.history")
            {
                var target=HistoryTarget(sql,args);
                var point=Oldest(sql,target);
                string anchor=point==null?"":HistoryAnchor(target,point);
                if(action=="device.historyInfo")return new {anchor,anchorAt=point==null?"":LocalStamp(point.at)};
                if(point==null || !args.Flag("confirm") || anchor!=args.Text("anchor",64))throw Changed();
                if(history!=null)throw new InvalidOperationException("此账号正在补收历史，请稍后再试。");
                var request=direct!.RequestHistory(target.Connection,target.Target,target.Grant,point);
                history=new(target,point,request,Environment.TickCount64+55_000);
                return new {phase="waiting",operation=request.Id};
            }
            if(history is not {} current || args.Text("operation",32)!=current.Request.Id)
                throw new InvalidOperationException("本次补收已结束，请重新核对接收范围。");
            if(action=="device.historyCancel"){CancelHistory();return new {phase="cancelled"};}
            if(action!="device.historyPoll")throw new ArgumentException("没有此补收操作。");
            var task=current.Request.Reply.Task;
            bool waiting=false;
            try
            {
                if(!task.IsCompleted)
                {
                    if(HistoryTarget(sql,args)!=current.Scope)throw Changed();
                    waiting=true;
                    return new {phase="waiting"};
                }
                var data=task.GetAwaiter().GetResult();
                string result=data.ValueKind==JsonValueKind.Object?data.Text("result"):"error";
                if(result!="returned")throw new InvalidOperationException(result switch {
                    "timeout"=>"手机没有及时返回历史记录，请检查手机网络后重试。",
                    "unavailable"=>"设备暂时无法提供这段历史，请核对授权及归档状态。",
                    _=>"设备未能读取历史记录，请稍后再试。"
                });
                return SaveHistory(db,args,current,data);
            }
            finally {if(!waiting)CancelHistory();}
        }

        object SaveHistory(SqliteConnection db,JsonElement args,PageRequest page,JsonElement data)
        {
            if(!data.TryGetProperty("texts",out var texts) || texts.ValueKind!=JsonValueKind.Array || texts.GetArrayLength()>50)
                throw new InvalidOperationException("设备返回的历史记录范围不符，未保存。");
            using var tx=db.BeginTransaction();
            var sql=new ModuleDb(db,tx);
            using var commands=sql.ReuseCommands();
            var target=HistoryTarget(sql,args);
            if(target!=page.Scope)throw Changed();
            bool group=rooms!=null;
            long before=sql.Id(group?"SELECT max(id) FROM as_room_message":"SELECT max(id) FROM ws_message");
            long previousChanges=sql.Id("SELECT total_changes()");
            // A late conflict or permission change can roll back the entire page. Keep its receipts until commit.
            var deferred=!group && receipts.Count>0?new HashSet<DirectClient.Acknowledgement>():null;
            int inserted=0,repeated=0;
            if(rooms is {} state)
            {
                var link=SeatOnline.Read(sql,state.Seat,target.Id);
                if(link.Jid!=target.Target)throw Changed();
                var rows=texts.EnumerateArray().Select(row=>DeviceRoomMessage(row,link.Jid))
                    .OfType<WahaClient.RoomMessage>().Where(m=>m.At<=page.Point.at);
                var counts=SeatOnline.Save(sql,state.Seat,link,rows,0,backfill:true);
                inserted=counts.added;
                repeated=counts.duplicate;
            }
            else
            {
                string peer=target.Target;
                bool archived=data.Flag("archived");
                if(archived && !direct!.ArchiveVerified)throw Changed();
                foreach(var row in texts.EnumerateArray().Select(DeviceText).OfType<WahaClient.Message>()
                    .Where(m=>m.At<=page.Point.at && m.Id.Length<=160).OrderBy(m=>m.At))
                {
                    var message=row with {Id=DirectClient.Key(peer,row.FromMe,row.Id)};
                    string external=External(sql,peer,message);
                    int saved=Assistant.Receive(sql,Account,peer,external,LocalStamp(row.At),
                        row.FromMe,row.Body,archived,backfill:true,fillGeneration:suggestFill?access.Generation:null);
                    ObserveOriginal(sql,peer,external,message);
                    if(saved==1)throw Changed(); // The original customer must still own this number.
                    Workspace.UpdateAck(sql,Account,peer,external,WithEarlyReceipts(message,deferred).Ack);
                    if(saved==2)inserted++;
                    else repeated++;
                }
            }
            var savedRows=sql.Rows(group?"""
                SELECT id,stamp FROM as_room_message WHERE id>$p0 AND room=$p1 ORDER BY stamp,id
                """:"""
                SELECT id,stamp FROM ws_message WHERE id>$p0 AND thread=$p1 ORDER BY stamp,id
                """,r=>(id:r.GetInt32(0),stamp:r.GetString(1)),before,target.Id);
            if(savedRows.Count!=inserted || direct!.Connection!=target.Connection || ApprovalVersion!=target.Approval)
                throw Changed();
            int ignored=texts.GetArrayLength()-inserted-repeated;
            string from=inserted==0?"":savedRows[0].stamp,through=inserted==0?"":savedRows[^1].stamp;
            if(inserted>0)
            {
                if(!group && suggestFill)Assistant.SuggestReceived(sql,Account,target.Target,(int)before);
                string source=group?$"seat:{Role}:{target.Id}:device:":"wa:history:";
                sql.Exec("""
                    INSERT INTO auto_batch(account,generation,digest,file,folder,stamp,received,applied,pending,skipped,started,ended)
                    VALUES($p0,$p1,$p2,$p3,'',$p4,$p5,$p6,0,$p7,$p8,$p9)
                    """,Account,access.Generation,source+page.Request.Id,group?"设备直连 · 群聊补收":"设备直连 · 私聊补收",
                    Now,texts.GetArrayLength(),inserted,ignored+repeated,from,through);
            }
            // Bind continuation to the same connection and authorization as the committed page.
            // A new historyInfo between pages could silently accept a reconnected device.
            string nextAnchor="";
            // A private burst can fill a page within one second. Its oldest key still advances.
            if(inserted>0 && args.Flag("continueHistory") && Oldest(sql,target) is {} next &&
                (next.at<page.Point.at || !group && next.at==page.Point.at && next.key!=page.Point.key) && LocalStamp(next.at)==from)
                nextAnchor=HistoryAnchor(target,next);
            bool changed=sql.Id("SELECT total_changes()")!=previousChanges;
            tx.Commit();
            if(deferred!=null)receipts.RemoveAll(deferred.Contains);
            linked+=inserted;
            added+=inserted;
            duplicate+=repeated;
            skipped+=ignored;
            Committed|=changed;
            lastComplete=Now;
            return new {phase="done",added=inserted,duplicate=repeated,skipped=ignored,from,through,nextAnchor,
                firstId=inserted==0?0:savedRows[0].id};
        }
    }
}
