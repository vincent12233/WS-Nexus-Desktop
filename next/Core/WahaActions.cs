using System.Text.Json;

namespace Nexus;

internal sealed partial class WahaClient
{
    internal sealed record Sent(string Id,long At,int? Ack)
    {
        public override string ToString()=>"WAHA receipt";
    }
    internal sealed class Uncertain(string message):Failure(message);
    internal sealed class Refused(string message,bool haltBatch=false):Failure(message)
    {
        internal bool HaltBatch=>haltBatch;
    }

    // Only an explicit action may mutate a session. Never fall back to the old
    // /sessions/start endpoint, which can also replace an existing configuration.
    internal async Task<State> Control(string operation,State expected,bool confirm,CancellationToken token)
    {
        if(!confirm) throw new Failure("请先确认本次 WAHA 会话操作。");
        bool allowed=operation switch {
            "create"=>expected.Status=="MISSING",
            "start"=>expected.Status=="STOPPED",
            "restart" or "stop"=>expected.Status is "WORKING" or "FAILED" or "SCAN_QR_CODE" or "STARTING"
                or "PASSKEY_REQUIRED" or "PASSKEY_CONFIRMATION_REQUIRED",
            "logout"=>expected.Status=="WORKING" && expected.Me!="",
            _=>false
        };
        if(!allowed) throw new Failure("当前 WAHA 会话状态不允许此操作，请先重新核对。");
        if(await Inspect(token).ConfigureAwait(false)!=expected) throw IdentityChanged();
        bool create=operation=="create";
        return await Post(create?"sessions":"sessions/"+session+"/"+operation,
            create?new {name=session,start=true}:null,async (_,ct)=>{
                var actual=await Inspect(ct).ConfigureAwait(false);
                if(actual.Status=="MISSING" && operation!="logout") throw InvalidResponse();
                if(actual.Me!="" && expected.Me!="" && actual.Me!=expected.Me) throw IdentityChanged();
                return actual;
            },"会话操作结果未知，请核对本机 WAHA 后再继续。",token).ConfigureAwait(false);
    }

    internal static string Mime(string filename)=>Path.GetExtension(filename).ToLowerInvariant() switch {
        ".jpg" or ".jpeg"=>"image/jpeg", ".png"=>"image/png", ".webp"=>"image/webp",
        ".wav"=>"audio/wav", ".mp3"=>"audio/mpeg", ".mp4"=>"video/mp4", ".pdf"=>"application/pdf", ".txt"=>"text/plain",
        ".xlsx"=>"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        _=>throw new Failure("不支持此附件类型。")
    };

    // Voice notes cannot carry a caption. Use one document instead of a second write.
    internal static string MediaKind(string mime,string text)=>mime switch {
        "image/jpeg" or "image/png" or "image/webp"=>"image",
        "video/mp4"=>"video",
        "audio/wav" or "audio/mpeg" when text==""=>"audio",
        _=>"document"
    };

    internal async Task<Sent> Send(string expectedMe,string peer,string text,string filename,byte[]? attachment,
        bool confirm,CancellationToken token,Action? beforePost=null,Workspace.Quote? replyTo=null)
    {
        if(!confirm) throw new Failure("请先确认本次 WAHA 发送。");
        if(!peer.StartsWith('+') || !Digits(peer[1..]) || peer==expectedMe)
            throw new Failure("请核对收件人的完整国际号码。");
        if(text.Length>16000 || text.Contains('\0')) throw new Failure("请检查发送内容和长度。");
        var quote=replyTo==null?null:DirectClient.Key(peer,replyTo.Outgoing,replyTo.Id);
        var (path,body)=MessagePost(peer[1..]+"@c.us",text,filename,attachment,quote);
        await Read(async ct=>{
            await RequireSameSession(expectedMe,ct).ConfigureAwait(false);
            return true;
        },token).ConfigureAwait(false);
        return await Post(path,body,async (response,ct)=>{
            var data=await ReadBody(response,1024*1024,ct).ConfigureAwait(false);
            using var document=ParseJson(data.Body);
            var row=document.RootElement;
            var identity=MessageIdentity(row,expectedMe,peer);
            if(!identity.FromMe || identity.Id=="" || identity.Other ||
                Present(Field(row,"session")) && Text(row,"session")!=session) throw InvalidResponse();
            await RequireSameSession(expectedMe,ct).ConfigureAwait(false);
            var ack=DeliveryAck(row);
            if(ack==-1) throw new Refused("WAHA 报告发送失败，请核对会话及消息。");
            long at=Seconds(Field(row,"timestamp"));
            return new Sent(identity.Id,at==0?DateTimeOffset.UtcNow.ToUnixTimeSeconds():at,ack);
        },"发送结果未知，请先在手机核对这条消息，避免重复发送。",token,beforePost).ConfigureAwait(false);
    }

    string OriginalPath(string peer,string id)=>
        session+"/chats/"+Uri.EscapeDataString(peer[1..]+"@c.us")+"/messages/"+Uri.EscapeDataString(id);

    async Task<Message> Original(string me,string peer,string id,CancellationToken ct,string? capability=null)
    {
        using var doc=await Get(OriginalPath(peer,id)+"?downloadMedia=false",1024*1024,ct).ConfigureAwait(false);
        var row=doc.RootElement;
        var result=PrivateMessage(row,me,peer,capability is "canReact" or "canRead").Value;
        if(result==null || result.ReceiptOnly || result.Id!=id || result.Ack==-1)throw InvalidResponse();
        if(capability!=null)
            foreach(var obj in new[]{row,Field(row,"_data")})
                if(capability is "canEdit" or "canRevoke" && Text(obj,"type") is not ("" or "chat" or "text") ||
                    Field(obj,capability).ValueKind==JsonValueKind.False)
                    throw new Failure("平台不允许修改这条消息，请到手机核对。");
        await RequireSameSession(me,ct,capability=="canRead").ConfigureAwait(false);
        return result;
    }

    public async Task<Sent> Seen(string expectedMe,string peer,string key,CancellationToken token,Action check,string? expectedText=null)
    {
        if(!peer.StartsWith('+') || !Digits(peer[1..]) || peer==expectedMe)throw new Failure("请核对客户号码。");
        var id=DirectClient.Key(peer,false,key);
        if(DirectClient.ReferenceKey("wa:"+id,peer,false)==null)throw new Failure("无法确认来信编号。");
        var original=await Read(async ct=>{
            await RequireSameSession(expectedMe,ct,true).ConfigureAwait(false);
            return await Original(expectedMe,peer,id,ct,"canRead").ConfigureAwait(false);
        },token).ConfigureAwait(false);
        if(original.Change=="revoke" || expectedText!=null && original.Body!=expectedText)
            throw new Failure("来信已更改或撤回，未发送已读回执。");

        // Older WAHA versions only recognize messageId. Never omit it or retry with a chat-wide request.
        return await Post("sendSeen",new {session,chatId=peer[1..]+"@c.us",messageId=id,type="read"},async (response,ct)=>{
            if((int)response.StatusCode==202 || (await ReadBody(response,4096,ct).ConfigureAwait(false)).Body.Length!=0)
                throw InvalidResponse();
            await RequireSameSession(expectedMe,ct,true).ConfigureAwait(false);
            return new Sent(id,0,null);
        },"未能核实 WAHA 已读回执，请到手机核对，勿重复操作。",token,check).ConfigureAwait(false);
    }

    internal async Task<Sent> Change(string expectedMe,string peer,string originalId,string expectedText,string text,
        CancellationToken token,Action check)
    {
        if(!peer.StartsWith('+') || !Digits(peer[1..]) || peer==expectedMe)
            throw new Failure("请核对收件人的完整国际号码。");
        var id=DirectClient.Key(peer,true,originalId);
        if(DirectClient.ReferenceKey("wa:"+id,peer,true)==null)
            throw new Failure("无法确认原消息编号。");
        bool revoke=text=="";
        var original=await Read(async ct=>{
            await RequireSameSession(expectedMe,ct).ConfigureAwait(false);
            var row=await Original(expectedMe,peer,id,ct,revoke?"canRevoke":"canEdit").ConfigureAwait(false);
            if(row.Change=="revoke" || row.Body!=expectedText ||
                DateTimeOffset.UtcNow.ToUnixTimeSeconds()-row.At>=(revoke?48*3600:15*60))
                throw new Failure("手机原文已变化或超出操作时限，请重新核对。");
            return row;
        },token).ConfigureAwait(false);

        // WEBJS may return an empty 2xx, even for a local-only deletion. Only an
        // explicit change on the same outgoing message confirms the remote result.
        return await Post(OriginalPath(peer,id),revoke?null:new {text,linkPreview=false},async (_,ct)=>{
            var row=await Original(expectedMe,peer,id,ct).ConfigureAwait(false);
            if(revoke?row.Change!="revoke":row.Change!="edit" || row.Body!=text || row.ChangedAt<=original.ChangedAt)
                throw InvalidResponse();
            return new Sent(id,revoke?DateTimeOffset.UtcNow.ToUnixTimeSeconds():row.ChangedAt,null);
        },"未能核实 WAHA 变更结果，请到手机核对，勿重复操作。",token,check,
            revoke?HttpMethod.Delete:HttpMethod.Put).ConfigureAwait(false);
    }

    (string Path,object Body) MessagePost(string chatId,string text,string filename,byte[]? attachment,string? quote=null)
    {
        string path;
        object body;
        if(attachment==null)
        {
            if(filename!="" || string.IsNullOrWhiteSpace(text)) throw new Failure("请填写文字或选择附件。");
            path="sendText";
            body=quote==null?new {session,chatId,text,linkPreview=false}:new {session,chatId,text,linkPreview=false,reply_to=quote};
        }
        else
        {
            if(attachment.Length is 0 or >8*1024*1024 || filename.Length is 0 or >150 ||
                filename.Any(c=>char.IsControl(c) || c is '/' or '\\' or ':'))
                throw new Failure("请检查附件名称及大小，单个文件最大 8 MiB。");
            var mimetype=Mime(filename);
            var file=new {mimetype,filename,data=attachment};
            var kind=MediaKind(mimetype,text);
            path=kind switch {"audio"=>"sendVoice","image"=>"sendImage","video"=>"sendVideo",_=>"sendFile"};
            body=kind=="audio"?new {session,chatId,file,convert=true}:new {session,chatId,file,caption=text};
        }
        return (path,body);
    }

    static int? DeliveryAck(JsonElement row)
    {
        string label=Text(row,"ackName").ToUpperInvariant();
        int? name=(label.StartsWith("ACK_",StringComparison.Ordinal)?label[4..]:label) switch {
            "ERROR"=>-1, "PENDING"=>0, "SERVER"=>1, "DEVICE"=>2, "READ"=>3, "PLAYED"=>4, _=>null
        };
        var ack=Field(row,"ack");
        if(!Present(ack) && name==null)ack=Field(Field(row,"_data"),"ack");
        if(!Present(ack)) return name;
        return ack.ValueKind==JsonValueKind.Number && ack.TryGetInt32(out int value) && value is >=-1 and <=4
            && (name==null || name==value) ? value : null;
    }

    // Never retry a write. A timeout, lost response or identity change after handing
    // off the request cannot prove it failed. Do not leak WAHA response contents.
    async Task<T> Post<T>(string path,object? body,Func<HttpResponseMessage,CancellationToken,Task<T>> finish,
        string unknown,CancellationToken token,Action? beforePost=null,HttpMethod? method=null)
    {
        token.ThrowIfCancellationRequested();
        using var request=new HttpRequestMessage(method??HttpMethod.Post,path);
        if(body!=null)
            request.Content=new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body)) {
                Headers={ContentType=new("application/json")}
            };
        token.ThrowIfCancellationRequested();
        // Recheck after both the identity GET and potentially large media serialization.
        // A denied grant here is a definite non-send, outside the transport error handler.
        beforePost?.Invoke();
        try
        {
            return await Read(async ct=>{
                using var response=await Request(request,ct).ConfigureAwait(false);
                int status=(int)response.StatusCode;
                if(status is 401 or 403) throw new Refused("WAHA 拒绝访问，请检查本机 API 密钥及会话权限。",true);
                if(status==429) throw new Refused("WAHA 请求过于频繁（429），请稍后再试。",true);
                if(status is 400 or 404 or 405 or 409 or 413 or 415 or 422)
                    throw new Refused($"WAHA 拒绝请求（{status}），请核对会话、服务版本及操作内容。");
                if(status is not (200 or 201 or 202 or 204)) throw InvalidResponse();
                return await finish(response,ct).ConfigureAwait(false);
            },token).ConfigureAwait(false);
        }
        catch(Refused) { throw; }
        catch(Exception e) when(e is Failure or OperationCanceledException) { throw new Uncertain(unknown); }
    }
}
