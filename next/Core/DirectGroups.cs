using System.Text.Json;

namespace Nexus;

internal sealed partial class DirectClient
{
    // Each watch replaces the whole selection. Rechecking on dequeue also
    // discards buffered packets after unwatch or a connection change.
    sealed record Selection(string Connection,Dictionary<string,string> Tokens,bool Members,bool Events,bool SendFiles,bool Profiles);
    volatile Selection? selection;

    // A disconnect can race a scheduled refresh. Each new connection
    // requests its own directory and never inherits an earlier watch.
    bool GroupConnection(string id)=>role!="assistant" && active && id!="" && Connection==id;

    async Task WriteGroups(object command,string connectionId)
    {
        try {await Write(command,connectionId,stop.Token);}
        catch {if(Connection==connectionId)Fail("设备未能更新群组范围，请重新连接。");}
    }

    internal void RefreshGroups(string connectionId,string request)
    {
        if(!GroupConnection(connectionId))return;
        _=WriteGroups(new {action="groups-refresh",connectionId,request},connectionId);
    }

    internal bool WatchGroups(string connectionId,IEnumerable<(string jid,string token)> groups,bool members=false,bool events=false,bool sendFiles=false,
        Func<string,bool>? receiveFiles=null,bool profiles=false)
    {
        if(!GroupConnection(connectionId))return false;
        if(role!="monitor" && (members || events) || profiles && !(members || events))
            throw new InvalidOperationException("仅专用监控号可接收名册和成员变动。");
        if(role=="monitor" && sendFiles)throw new InvalidOperationException("专用监控号不允许发送附件。");
        var rows=groups.Select(x=>new {x.jid,x.token,media=receiveFiles?.Invoke(x.jid)==true}).ToArray();
        selection=new(connectionId,rows.ToDictionary(x=>x.jid,x=>x.token),members,events,sendFiles,profiles);
        _=WriteGroups(new {action="watch-groups",connectionId,groups=rows,members,events,sendFiles,profiles},connectionId);
        return true;
    }

    bool Selected(string connectionId,string jid,string token)=>selection is {} current &&
        current.Connection==connectionId && current.Tokens.GetValueOrDefault(jid)==token;

    ContactRequest? groupProfile;

    // A profile is a reply to a single desktop-authorized roster row, never an unsolicited update.
    internal async Task<(string Name,string Photo)> GroupProfile(string connectionId,string jid,string token,
        string identity,string phone,bool name,bool photo,CancellationToken cancellation)
    {
        bool Allowed()=>role=="monitor" && GroupConnection(connectionId) && selection?.Profiles==true &&
            Selected(connectionId,jid,token) && Phone(phone) && phone!=self;
        if(!Allowed())return ("","");
        var pending=new ContactRequest();
        Interlocked.Exchange(ref groupProfile,pending);
        var request=pending.Id;
        try
        {
            await Write(new {action="group-profile",connectionId,request,jid,token,identity,phone,name,photo},connectionId,cancellation);
            var data=await pending.Result.Task.WaitAsync(cancellation).ConfigureAwait(false);
            if(!Allowed() || data.Text("connectionId")!=connectionId || data.Text("jid")!=jid ||
                data.Text("token")!=token || data.Text("identity")!=identity || data.Text("phone")!=phone ||
                data.Text("result")!="ok")throw new InvalidOperationException("无法核对成员资料。");
            string label=name?WahaClient.GroupLabel(phone,data.Text("name",256)):"";
            string image="";
            if(photo && data.TryGetProperty("data",out var bytes) && bytes.ValueKind==JsonValueKind.String)
            {
                var encoded=bytes.GetString()!;
                if(encoded.Length is >0 and <=699052)
                    try { image=WahaClient.ContactImage(encoded,maxBytes:512*1024); }
                    catch(Exception ex) when(ex is FormatException or InvalidOperationException) { }
            }
            return (label,image);
        }
        catch(OperationCanceledException) when(cancellation.IsCancellationRequested)
        {
            if(GroupConnection(connectionId) && !stop.IsCancellationRequested)
                try { await Write(new {action="group-profile",connectionId,request,jid,token,identity,phone,cancel=true},connectionId,stop.Token); }
                catch(Exception ex) when(ex is IOException or InvalidOperationException or OperationCanceledException) { }
            throw;
        }
        finally { Interlocked.CompareExchange(ref groupProfile,null,pending); }
    }

    internal void FetchGroupFile(JsonElement packet,bool allow)
    {
        string connectionId=packet.Text("connectionId"),request=packet.Text("request");
        _=WriteGroups(new {action="group-media-fetch",connectionId,request,allow},connectionId);
    }

    internal void NoteMediaIssue()=>MediaIssues++;

    internal byte[]? GroupFile(JsonElement packet,string name)
    {
        if(packet.TryGetProperty("data",out var field) && field.ValueKind==JsonValueKind.String &&
            field.TryGetBytesFromBase64(out var bytes) && bytes.Length is >0 and <=8*1024*1024 && WahaClient.ValidMedia(bytes,name))
            return bytes;
        NoteMediaIssue();
        return null;
    }

    internal Task<WahaClient.Sent> SendRoom(string connectionId,string token,SeatOnline.Outbound item,CancellationToken cancellation)
    {
        string jid=item.Jid,text=item.Text;
        var reply=item.ReplyTo;
        if(!GroupConnection(connectionId) || role=="monitor" || !GroupsCatalog.GroupId(jid) || !Selected(connectionId,jid,token) ||
            item.Seat.Role!=role || (item.Bytes!=null ? reply!=null || selection?.SendFiles!=true || text.Length>1024 : string.IsNullOrWhiteSpace(text)))
            throw new InvalidOperationException("请核对群聊、消息和接收授权。");
        object? file=null;
        if(item.Bytes!=null)
        {
            string mime=WahaClient.Mime(item.Filename);
            string kind=WahaClient.MediaKind(mime,text);
            file=new {kind,name=item.Filename,mime,data=item.Bytes};
        }
        var quote=reply==null?null:new {id=reply.Id,outgoing=reply.Outgoing,sender=reply.Outgoing?self:reply.Sender,text=reply.Text};
        var pending=new Pending(jid,token,item.Body);
        return Submit(pending,new {action="group-send",connectionId,jid,token,text,file,quote,id=pending.Id},connectionId,cancellation);
    }

    internal Task ManageGroup(string connectionId,string jid,string operation,string text,CancellationToken token)
    {
        if(role!="monitor" || !GroupConnection(connectionId) || !GroupsCatalog.GroupId(jid))
            throw new InvalidOperationException("请核对当前专用号和群编号。");
        var pending=new Pending(jid,operation);
        return Submit(pending,new {action="monitor-action",connectionId,jid,operation,text,id=pending.Id},connectionId,token);
    }

    bool Accepts(string kind,JsonElement data)
    {
        if(kind=="directory")return true;
        if(!Selected(Connection,data.Text("jid"),data.Text("token")))return false;
        if(role!="monitor")return kind is "group-text" or "group-media-offer" or "group-media" or "group-media-error";
        return kind switch {
            "roster"=>selection?.Members==true,
            "group-profile-name"=>selection?.Profiles==true,
            "member-error"=>data.Flag("event")?selection?.Events==true:selection?.Members==true,
            "member-event"=>selection?.Events==true,
            "member-unavailable"=>true,
            _=>false
        };
    }

    bool GroupPacket(string kind,JsonElement data)
    {
        if(data.Text("connectionId")!=Connection)return false;
        if(kind=="group-profile")
        {
            var pending=Volatile.Read(ref groupProfile);
            if(role=="monitor" && pending!=null && data.Text("request")==pending.Id)
                pending.Result.TrySetResult(data.Clone());
            return false;
        }
        if(kind=="monitor-result" && role=="monitor" && sending is {} action && data.Text("id")==action.Id)
        {
            if(data.Text("jid")==action.Target && data.Text("operation")==action.Grant && data.Flag("ok"))
                action.Result.TrySetResult(new(action.Id,0,null));
            else if(!data.Flag("dispatched",true))
                action.Result.TrySetException(new InvalidOperationException("设备未提交操作，请核对授权与群组。"));
            else action.Result.TrySetException(new WahaClient.Uncertain("设备未确认结果，请在手机中核对。"));
            return false;
        }
        if(kind!="group-send-error" && !(kind=="group-text" && data.Flag("submitted")))return Accepts(kind,data);
        if(sending is not {} item || data.Text("id")!=item.Id)return false;
        bool matches=data.Text("jid")==item.Target && data.Text("token")==item.Grant;
        if(matches && kind=="group-send-error" && !data.Flag("dispatched",true))
            item.Result.TrySetException(new InvalidOperationException("设备未发出群消息，请核对连接、群聊和归档状态。"));
        else if(matches && kind=="group-text" && Selected(Connection,item.Target,item.Grant) &&
            data.Flag("outgoing") && data.GetProperty("body").GetString()==item.Text &&
            data.GetProperty("at").TryGetInt64(out long at) && at>=1_230_768_000 && at<=DateTimeOffset.UtcNow.ToUnixTimeSeconds()+86400)
            item.Result.TrySetResult(new("true_"+item.Target+"_"+item.Id,at,null));
        else item.Result.TrySetException(Unknown());
        return false;
    }

    internal bool TryPacket(out JsonElement packet)
    {
        if(role!="assistant" && active && Status=="WORKING")
            while(inbox.Reader.TryRead(out var next))
            {
                packet=next.Data;
                if(packet.Text("connectionId")==Connection && Accepts(packet.Text("state"),packet))return true;
            }
        packet=default;
        return false;
    }

    internal static WahaClient.GroupHeader[] Headers(JsonElement packet)
    {
        static InvalidOperationException Invalid()=>new("设备未能提供完整、可核对的群目录，请重试。");
        if(packet.Text("state")!="directory" || packet.Text("result")!="catalog" ||
            !packet.TryGetProperty("groups",out var groups) || groups.ValueKind!=JsonValueKind.Array ||
            groups.GetArrayLength()>5000)throw Invalid();
        var seen=new HashSet<string>();
        var rows=new List<WahaClient.GroupHeader>(groups.GetArrayLength());
        foreach(var group in groups.EnumerateArray())
        {
            string jid=group.Text("id"),title=group.Text("title",256);
            if(!GroupsCatalog.GroupId(jid) || !seen.Add(jid) || title.Length is 0 or >120 ||
                title==jid || title.Any(char.IsControl))throw Invalid();
            rows.Add(new(jid,GroupsCatalog.Title(title)));
        }
        return rows.ToArray();
    }
}
