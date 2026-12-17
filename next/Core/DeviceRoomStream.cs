using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

internal sealed partial class DeviceImport
{
    sealed partial class Job
    {
        // Device pushes must never move the WAHA history cursor.
        static void ClearDeviceCatalog(RoomState state)
        {
            if(state.Connection!="")
                foreach(var grant in state.Watching.Values.ToArray())
                    state.Watching[grant.Id]=new(grant.Id,grant.Group,grant.Since,grant.Media);
            state.Ready=false;
            state.Connection=state.Request=state.Approval="";
            state.ByGroup.Clear();
            state.Catalog.Clear();
        }

        void RequestDeviceCatalog(RoomState state,string connection)
        {
            if(connection=="")return;
            if(connection!=state.Connection)ClearDeviceCatalog(state);
            state.Connection=connection;
            state.Request=Guid.NewGuid().ToString("N");
            state.Deadline=Environment.TickCount64+45_000;
            state.Ready=false;
            state.Approval="";
            direct!.RefreshGroups(connection,state.Request);
        }

        void SetDeviceWatches(RoomState state)
        {
            state.ByGroup.Clear();
            if(state.Connection=="" || state.Connection!=direct!.Connection)return;
            foreach(var grant in state.Watching.Values)state.ByGroup.Add(grant.Group.group,grant);
            direct.WatchGroups(state.Connection,state.ByGroup.Select(p=>(p.Key,p.Value.Token)),sendFiles:sendFiles,
                receiveFiles:jid=>state.ByGroup[jid].Media);
        }

        void PollDeviceRooms(SqliteConnection db,RoomState state)
        {
            var device=direct!;
            if(device.Connection!=state.Connection || state.Ready && Environment.TickCount64>=state.RefreshAt)
                RequestDeviceCatalog(state,device.Connection);
            if(state.Request!="" && Environment.TickCount64>=state.Deadline)
                throw new InvalidOperationException("设备未及时返回群目录，请检查手机连接后重试。");

            if(!device.PacketsReady)return;
            var batch=new List<(Subscription Grant,WahaClient.RoomMessage Message,bool Live)>();
            for(int i=0;i<Limit && device.TryPacket(out var packet);i++)
            {
                if(packet.Text("connectionId")!=state.Connection)continue;
                if(packet.Text("state")=="directory")
                {
                    if(state.Request=="" || packet.Text("request")!=state.Request)continue;
                    var headers=DirectClient.Headers(packet);
                    state.Catalog.Clear();
                    foreach(var group in headers)state.Catalog.Add(group.group,group);
                    state.Request="";
                    AcceptCatalog(state);
                    SetDeviceWatches(state);
                    lastComplete=Now;
                    rounds++;
                    continue;
                }
                if(!state.ByGroup.TryGetValue(packet.Text("jid"),out var grant)
                    || packet.Text("token")!=grant.Token)continue;
                var kind=packet.Text("state");
                bool file=kind!="group-text";
                if(file && !grant.Media)continue;
                if(kind=="group-media-error"){device.NoteMediaIssue();continue;}
                var row=DeviceRoomMessage(packet,grant.Group.group,file);
                if(file)
                {
                    // Authorize before downloading. Recheck membership and exclusions on arrival.
                    bool allow=row is {FromMe:false,Filename.Length:>0} &&
                        SeatOnline.CanReceiveFile(new ModuleDb(db),grant.Id,row.Id,row.Sender);
                    if(kind=="group-media-offer"){device.FetchGroupFile(packet,allow);continue;}
                    if(!allow || device.GroupFile(packet,row!.Filename) is not {} bytes)continue;
                    batch.Add((grant,row with {Bytes=bytes},packet.Flag("notify")));
                    break; // Keep at most one decoded attachment in a transaction.
                }
                if(row==null){invalid++;continue;}
                batch.Add((grant,row,packet.Flag("notify")));
            }
            if(batch.Count==0 || state.Connection!=device.Connection)return;

            using var tx=db.BeginTransaction();
            var sql=new ModuleDb(db,tx);
            Validate(sql);
            int inserted=0;
            foreach(var chunk in batch.GroupBy(p=>(p.Grant,p.Live)))
            {
                var grant=chunk.Key.Grant;
                if(!Current(state,grant))continue;
                var link=new SeatOnline.Link(grant.Id,grant.Group.group,grant.Group.title,"",0);
                var count=SeatOnline.Save(sql,state.Seat,link,chunk.Select(p=>p.Message),chunk.Key.Live?grant.Since:0);
                inserted+=count.added;
                skipped+=count.skipped;
                duplicate+=count.duplicate;
            }
            if(state.Connection!=device.Connection)return;
            tx.Commit();
            if(inserted==0)return;
            Committed=true;
            linked+=inserted;
            added=linked;
            lastComplete=Now;
        }

        // History and live messages must agree on the ID and sender of a group message.
        WahaClient.RoomMessage? DeviceRoomMessage(JsonElement packet,string group,bool file=false)
        {
            if(DeviceText(packet,file) is not {} text)return null;
            string author=packet.Text("author",128);
            string sender=text.FromMe && author=="我"?phone:WahaClient.RoomAuthor(author);
            if(sender=="" || (sender==phone)!=text.FromMe)return null;
            var name=file?WahaClient.MediaName(packet.Text("name"),packet.Text("mime")):"";
            var body=file?SeatOnline.FileBody(name,text.Body):text.Body;
            return body.Length>16000?null:new(WahaClient.RoomKey(group,text.FromMe,text.Id),body,text.FromMe,text.At,sender,Filename:name);
        }

        static WahaClient.Message? DeviceText(JsonElement packet)=>DeviceText(packet,false) is { } row
            ?row with {Reactions=DirectClient.Reactions(packet)}:null;

        static WahaClient.Message? DeviceText(JsonElement packet,bool file)
        {
            string id=packet.Text("id",2048);
            if(id.Length==0 || id.Any(c=>c=='@' || char.IsWhiteSpace(c) || char.IsControl(c)) ||
                !packet.TryGetProperty("outgoing",out var direction) || direction.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !packet.TryGetProperty("at",out var time) || time.ValueKind!=JsonValueKind.Number || !time.TryGetInt64(out var at) ||
                at<1_230_768_000 || at>DateTimeOffset.UtcNow.ToUnixTimeSeconds()+86400)return null;
            string body=packet.TryGetProperty(file?"caption":"body",out var value) && value.ValueKind==JsonValueKind.String?value.GetString()!:"";
            if(!file && string.IsNullOrWhiteSpace(body) || body.Length>16000 || body.Contains('\0'))return null;
            bool outgoing=direction.GetBoolean();
            return new(id,body,outgoing,at,outgoing?DirectClient.Ack(packet):null);
        }
    }
}
