using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

internal sealed partial class DeviceImport
{
    sealed record Lookup(string Ticket,string Account,string Peer,int Customer,int Thread,int Version,bool Photo,
        Job Owner,int Approval,CancellationTokenSource Cancel,Task<object> Task);
    // Visible thumbnails use their own slot so scrolling cannot cancel an explicit check.
    Lookup? manualLookup,thumbnailLookup;

    static void StopContact(ref Lookup? lookup)
    {
        if(lookup==null) return;
        lookup.Cancel.Cancel();
        lookup.Cancel.Dispose();
        lookup=null;
    }

    object ContactAction(SqliteConnection db,string action,JsonElement args)
    {
        var sql=new ModuleDb(db);
        bool thumbnail=action=="device.contact"?args.Flag("thumbnail"):thumbnailLookup?.Ticket==args.Text("ticket",32);
        ref var lookup=ref (thumbnail?ref thumbnailLookup:ref manualLookup);
        void Check(string account,string peer,int customer,int thread,int version,bool photo)
        {
            if(!ValidPhone(peer) || Maintenance.IsExcluded(sql,peer) ||
                sql.Id("""
                    SELECT 1 FROM ws_thread t JOIN ws_customer c ON c.id=t.customer
                    WHERE t.account=$p0 AND t.id=$p1 AND c.id=$p2 AND c.phone=$p3 AND c.version=$p4 AND c.archived=0
                    """,account,thread,customer,peer,version)!=1)
                throw new InvalidOperationException("请核对助理、客户及带国家区号的完整号码。");
            if(photo && !Assistant.CanReceiveMedia(sql,account,peer))
                throw new InvalidOperationException("请先核对媒体接收权限，或取消查询头像。");
        }
        if(action=="device.contact")
        {
            if(!args.Flag("confirm"))throw new InvalidOperationException("请确认本次查询。");
            var account=args.Text("account",30);
            var peer=args.Text("peer",24);
            int customer=args.Int("customerId"),thread=args.Int("threadId"),version=args.Int("version");
            bool photo=args.Flag("photo");
            Check(account,peer,customer,thread,version,photo);
            var owner=Online(db,account,peer,false);
            if(thumbnail && !photo ||
                (thumbnail || args.TryGetProperty("connection",out _)) &&
                (owner.Ticket!=args.Text("connection",32) || owner.ApprovalVersion!=args.Int("approval",-1)))throw Changed();
            var token=owner.ContactToken(photo);
            StopContact(ref lookup);
            var cancel=CancellationTokenSource.CreateLinkedTokenSource(token);
            cancel.CancelAfter(TimeSpan.FromMinutes(1));
            lookup=new(Guid.NewGuid().ToString("N"),account,peer,customer,thread,version,photo,owner,owner.ApprovalVersion,
                cancel,owner.LookupContact(peer,photo,thumbnail,cancel.Token));
            return new {ticket=lookup.Ticket};
        }
        var job=lookup;
        if(job==null || job.Ticket!=args.Text("ticket",32) || job.Cancel.IsCancellationRequested)
            throw new InvalidOperationException("联系人查询已结束。");
        if(action=="device.contactCancel"){ StopContact(ref lookup);return new {cancelled=true}; }
        if(action!="device.contactPoll")throw new ArgumentException("未知联系人操作。");
        try
        {
            var owner=Online(db,job.Account,job.Peer,false);
            if(owner!=job.Owner || owner.ApprovalVersion!=job.Approval)throw Changed();
            Check(job.Account,job.Peer,job.Customer,job.Thread,job.Version,job.Photo);
        }
        catch { StopContact(ref lookup);throw; }
        if(!job.Task.IsCompleted)return new {ticket=job.Ticket};
        try { return job.Task.GetAwaiter().GetResult(); }
        finally { StopContact(ref lookup); }
    }
}

internal sealed partial class WahaClient
{
    internal Task<object> LookupContact(string me,string peer,bool photo,CancellationToken token) =>
        Read<object>(async ct=>{
            await RequireSameSession(me,ct).ConfigureAwait(false);
            string query="?contactId="+Uri.EscapeDataString(peer[1..]+"@c.us")+"&session="+session;
            using var response=await Get("contacts"+query,128*1024,ct).ConfigureAwait(false);
            var card=response.RootElement;
            if(Address(Field(card,"id")).Phone!=peer || NonPrivate(card) ||
                Text(card,"number") is {Length:>0} number && "+"+number.TrimStart('+')!=peer ||
                Field(card,"isMe").ValueKind==JsonValueKind.True) throw InvalidResponse();
            string name=Text(card,"name"),pushname=Text(card,"pushname");
            if(name.Length>256 || pushname.Length>256)throw InvalidResponse();
            string image="",note="";
            if(photo)
            {
                // No request is made to a remote profile URL, even when WAHA supplies one.
                using var avatar=await Get("contacts/profile-picture"+query,512*1024,ct).ConfigureAwait(false);
                var src=Text(avatar.RootElement,"profilePictureURL");
                int pos=src.IndexOf(";base64,",StringComparison.Ordinal);
                if(src.StartsWith("data:image/",StringComparison.OrdinalIgnoreCase) && pos is >11 and <24)
                    image=ContactImage(src[(pos+8)..],src[5..pos]);
                else note=src==""?"设备未提供头像。":"设备仅提供外部链接，未加载头像。";
            }
            await RequireSameSession(me,ct).ConfigureAwait(false);
            return new {name,pushname,photo=image,note,transport="waha"};
        }, token);
}
