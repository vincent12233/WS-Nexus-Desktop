using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace Nexus;

internal sealed partial class DirectClient
{
    internal sealed record Acknowledgement(string Connection,string Target,string Grant,string Id,int Status,long Expires=0);
    readonly Channel<Acknowledgement> acknowledgements=Channel.CreateBounded<Acknowledgement>(256);
    internal string LastSubmission {get;private set;}="";

    ValueTask QueueReceipt(JsonElement data)
    {
        string Field(string name)=>data.TryGetProperty(name,out var value) && value.ValueKind==JsonValueKind.String
            ?value.GetString()!:"";
        string id=Field("id"),connection=Field("connectionId");
        if(role=="monitor" || archiveWaiting || connection=="" || connection!=Connection ||
            !data.TryGetProperty("outgoing",out var sent) || sent.ValueKind!=JsonValueKind.True ||
            Ack(data) is not int ack ||
            id.Length is 0 or >160 || id.Any(c=>c=='@' || char.IsControl(c) || char.IsWhiteSpace(c)))return default;
        string token=Field("token"),target=Field(role=="assistant"?"phone":"jid");
        if(role=="assistant")
        {
            if(!Includes(target) || data.TryGetProperty("jid",out _) || token!="" || data.Flag("archived") && !ArchiveVerified)return default;
        }
        else
        {
            if(data.TryGetProperty("phone",out _) || token=="" || !Selected(connection,target,token))return default;
            // A direct group receipt only tells us that at least one member received or read it.
            if(ack>=2)ack=ack==2?SeatOnline.MemberReceived:SeatOnline.MemberRead;
        }
        return acknowledgements.Writer.WriteAsync(new(connection,target,token,id,ack),stop.Token);
    }

    internal void CollectReceipts(List<Acknowledgement> batch)
    {
        // Give live originals a chance to commit first. History can span many polls,
        // so don't hold live receipts behind it. Early receipts are reconciled below.
        int count=Math.Min(100,acknowledgements.Reader.Count);
        if(role=="assistant" && inbox.Reader.TryPeek(out _))return;
        for(int i=0;i<count && acknowledgements.Reader.TryRead(out var row);i++)batch.Add(row);
    }
}

internal sealed partial class DeviceImport
{
    sealed partial class Job
    {
        readonly List<DirectClient.Acknowledgement> receipts=new();
        public string? Submission=>direct?.LastSubmission;

        WahaClient.Message WithEarlyReceipts(WahaClient.Message message,
            HashSet<DirectClient.Acknowledgement>? deferred=null)
        {
            if(!message.FromMe || receipts.Count==0)return message;
            for(int i=receipts.Count-1;i>=0;i--)
            {
                var row=receipts[i];
                if(row.Id!=message.Id || row.Expires<=Environment.TickCount64)continue;
                message=message with {Ack=Workspace.MergeAck(message.Ack,row.Status)};
                if(deferred==null)receipts.RemoveAt(i);
                else deferred.Add(row);
            }
            return message;
        }

        void DrainReceipts(SqliteConnection db,DirectClient device)
        {
            device.CollectReceipts(receipts);
            if(receipts.Count==0)return;
            string connection=device.Connection;
            if(rooms!=null && (connection=="" || device.ArchiveWaiting)){receipts.Clear();return;}
            if(receipts.TrueForAll(row=>row.Expires>Environment.TickCount64))return;
            using var tx=db.BeginTransaction();
            var sql=new ModuleDb(db,tx);
            Validate(sql);
            int changed=0,keep=0;
            for(int i=0;i<receipts.Count;i++)
            {
                var row=receipts[i];
                // Private ACKs were authenticated on arrival. Group grants belong to one socket.
                if(rooms!=null && row.Connection!=connection)continue;
                if(row.Expires!=0)
                {
                    if(row.Expires>Environment.TickCount64)receipts[keep++]=row;
                    continue;
                }
                // The reader can report delivery before the outgoing message transaction commits.
                // Hold just the distinct statuses for this one in-flight operation.
                if(Sending!=null && row.Id==device.LastSubmission)
                {
                    if(receipts.IndexOf(row,0,keep)<0)receipts[keep++]=row;
                    continue;
                }
                if(rooms!=null)
                {
                    if(!rooms.ByGroup.TryGetValue(row.Target,out var grant) || grant.Token!=row.Grant ||
                        SeatOnline.Read(sql,rooms.Seat,grant.Id).Jid!=row.Target)continue;
                    changed+=SeatOnline.UpdateAck(sql,grant.Id,WahaClient.RoomKey(row.Target,true,row.Id),row.Status);
                }
                else if(Allowed(sql,row.Target))
                {
                    // A receipt has no body to disambiguate conflicting legacy IDs.
                    var id=DirectClient.Key(row.Target,true,row.Id);
                    var matches=ExternalIds(sql,row.Target,id);
                    if(matches is [var external])
                        changed+=Workspace.UpdateAck(sql,Account,row.Target,external,row.Status);
                    // Another linked device can report delivery before its text or media arrives.
                    // Keep at most one batch, keyed by the full outgoing address, without re-querying.
                    else if(matches.Count==0 && keep<100)
                        receipts[keep++]=row with {Id=id,Expires=Environment.TickCount64+30_000};
                }
            }
            receipts.RemoveRange(keep,receipts.Count-keep);
            if(rooms!=null && (device.Connection!=connection || device.ArchiveWaiting))return;
            tx.Commit();
            Committed|=changed>0;
        }
    }
}
