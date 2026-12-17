using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nexus;

// Session management and individual sends live in WahaActions. Probing,
// pairing-code display and synchronization remain strictly read-only.
internal sealed partial class WahaClient : IDisposable
{
    internal sealed record State(string Status,string Me)
    {
        public override string ToString()=>"WAHA session";
    }
    internal sealed record Chat(string Id,string Phone,bool? Archived)
    {
        // A phone and its LID can expose distinct pages, even when some messages overlap.
        internal string Route=>Id.EndsWith("@lid",StringComparison.Ordinal)?Id:Phone;
        internal string Cursor=>Route==Phone?Phone:Phone+"|"+Id;
        public override string ToString()=>"WAHA chat";
    }
    internal sealed record Reaction(bool Mine,string Emoji,long At);
    internal sealed record Message(string Id,string Body,bool FromMe,long At,int? Ack=null,
        string Filename="",byte[]? Attachment=null,bool Archived=false,bool Notify=false,bool ReceiptOnly=false,
        string Change="",long ChangedAt=0,Reaction[]? Reactions=null)
    {
        public override string ToString()=>"WAHA message";
    }
    internal sealed record Page<T>(T[] Rows,int RawCount,int Skipped,int Invalid,string Fingerprint,
        IReadOnlyList<string>? RawIds=null);

    readonly HttpClient http;
    readonly HttpClient? nonPersistent;
    volatile bool legacy;
    readonly string session;
    readonly TimeSpan timeout;
    internal class Failure(string message):InvalidOperationException(message);
    internal class Transient(string message):Failure(message);
    internal sealed class Throttled():Transient("WAHA 请求过于频繁，请稍后再试。");
    sealed class AccessDenied():Failure("WAHA 拒绝访问，请检查本机 API 密钥及会话权限。");
    internal sealed class IdentityMismatch(string message):Failure(message);
    sealed class MissingSession():Failure("找不到 WAHA 会话或读取接口，请核对会话名称和服务版本。");
    static Failure InvalidResponse()=>new("WAHA 返回的数据不完整或格式不受支持，请检查服务版本和分页设置。");
    static IdentityMismatch IdentityChanged()=>new("WAHA 会话或账号身份发生变化，已停止读取，请重新核对绑定。");

    internal static void Validate(int port,string session,string key)
    {
        if(port is <1 or >65535) throw new Failure("请填写本机 WAHA 端口，范围为 1 至 65535。");
        if(string.IsNullOrEmpty(session) || session.Length>64 || session is "." or ".." ||
            !session.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            throw new Failure("WAHA 会话名限 1 至 64 个英文字母、数字、点、横线或下划线。");
        if(key==null || key.Length>256 || key.Any(c=>c is <'!' or >'~'))
            throw new Failure("请检查 WAHA API 密钥的格式。");
    }

    internal WahaClient(int port,string session,string key,HttpMessageHandler? handler=null)
        : this(port,session,key,handler,TimeSpan.FromSeconds(20)) { }

    internal WahaClient(int port,string session,string key,HttpMessageHandler? handler,TimeSpan timeout)
    {
        Validate(port,session,key);
        this.session=session;
        this.timeout=timeout;
        http=Create(Timeout.InfiniteTimeSpan);
        if(handler==null)nonPersistent=Create(TimeSpan.Zero);

        HttpClient Create(TimeSpan lifetime)
        {
            var client=new HttpClient(handler??new SocketsHttpHandler {
                AllowAutoRedirect=false,UseCookies=false,UseProxy=false,PooledConnectionLifetime=lifetime,
                AutomaticDecompression=DecompressionMethods.None,ActivityHeadersPropagator=null,
                ConnectTimeout=TimeSpan.FromSeconds(5),MaxResponseHeadersLength=32,MaxResponseDrainSize=0
            }) {
                BaseAddress=new Uri($"http://127.0.0.1:{port}/api/"),Timeout=Timeout.InfiniteTimeSpan
            };
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            if(key.Length>0)client.DefaultRequestHeaders.Add("X-Api-Key",key);
            return client;
        }
    }

    // One cancellation deadline covers both identity probes and the response body.
    // Never propagate response text, request paths, remote exception details or headers.
    async Task<T> Read<T>(Func<CancellationToken,Task<T>> operation,CancellationToken token)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            var value=await operation(deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return value;
        }
        catch(Failure) { throw; }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch(OperationCanceledException) { throw new Transient("读取本机 WAHA 超时或已停止，请检查本机服务。"); }
        catch(Exception e) when(e is HttpRequestException or IOException)
        { throw new Transient("无法读取本机 WAHA，请检查服务和端口。"); }
        catch(Exception e) when(e is JsonException or InvalidOperationException or FormatException or ArgumentException)
        { throw InvalidResponse(); }
        catch(Exception) { throw new Failure("无法读取本机 WAHA，请检查服务和端口。"); }
    }

    // A legacy bridge can close the socket just after its identity response.
    // Avoid reusing that connection for the next write. Never retry a POST.
    async Task<HttpResponseMessage> Request(HttpRequestMessage request,CancellationToken token)
    {
        var transport=legacy?nonPersistent??http:http;
        var response=await transport.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
        if(response.Version==HttpVersion.Version10)legacy=true;
        return response;
    }

    async Task<(ReadOnlyMemory<byte> Body,string? Media)> GetBytes(string path,int max,CancellationToken token)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,path);
        using var response=await Request(request,token).ConfigureAwait(false);
        var status=(int)response.StatusCode;
        if(status==404) throw new MissingSession();
        if(status is 401 or 403) throw new AccessDenied();
        if(status==429) throw new Throttled();
        if(status is 408 or >=500 and <=599) throw new Transient("本机 WAHA 暂时不可用，请稍后再试。");
        if(status!=200) throw new Failure(status switch {
            >=300 and <400=>"WAHA 返回了重定向，已拒绝跟随。",
            _=>"WAHA 未返回完整的成功响应。"
        });
        return await ReadBody(response,max,token).ConfigureAwait(false);
    }

    static async Task<(ReadOnlyMemory<byte> Body,string? Media)> ReadBody(HttpResponseMessage response,int max,CancellationToken token)
    {
        var headers=response.Content.Headers;
        if(headers.Contains("Content-Range") || headers.ContentEncoding.Count!=0) throw InvalidResponse();
        static Failure TooLarge()=>new("WAHA 单次响应超过读取上限，请减小分页或检查本机服务。");
        if(headers.ContentLength>max) throw TooLarge();
        await using var stream=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var bytes=new MemoryStream();
        byte[] buffer=new byte[16384];
        int length;
        while((length=await stream.ReadAsync(buffer.AsMemory(),token).ConfigureAwait(false))>0)
        {
            if(bytes.Length+length>max) throw TooLarge();
            bytes.Write(buffer,0,length);
        }
        if(headers.ContentLength is long expected && bytes.Length!=expected) throw InvalidResponse();
        return (bytes.GetBuffer().AsMemory(0,(int)bytes.Length),headers.ContentType?.MediaType);
    }

    static JsonDocument ParseJson(ReadOnlyMemory<byte> bytes)=>
        JsonDocument.Parse(bytes,new JsonDocumentOptions{AllowDuplicateProperties=false,MaxDepth=48});

    async Task<JsonDocument> Get(string path,int max,CancellationToken token)=>
        ParseJson((await GetBytes(path,max,token).ConfigureAwait(false)).Body);

    internal Task<State> Session(CancellationToken token)=>Read(ct=>Probe(ct),token);

    internal async Task<State> Inspect(CancellationToken token)
    {
        try { return await Session(token).ConfigureAwait(false); }
        catch(MissingSession) { return new("MISSING",""); }
    }

    // Read the existing challenge once. Never start or reconfigure a session.
    internal Task<string> PairingCode(CancellationToken token)=>Read(async ct=>{
        var before=await Probe(ct).ConfigureAwait(false);
        if(before.Status!="SCAN_QR_CODE") throw new Failure("当前 WAHA 会话未在等待扫码，请重新核对会话状态。");
        var response=await GetBytes(session+"/auth/qr?format=base64",512*1024,ct).ConfigureAwait(false);
        var image=PairingImage(response.Body,response.Media);
        if(await Probe(ct).ConfigureAwait(false)!=before)
            throw new Failure("WAHA 扫码状态已变化，请重新核对会话。");
        return image;
    },token);

    const string PngPrefix="data:image/png;base64,";
    static ReadOnlySpan<byte> PngSignature=>[137,80,78,71,13,10,26,10];
    static Failure BadImage()=>new("WAHA 未提供有效的 PNG 配对码，请重新核对会话。");

    internal static string PairingImage(ReadOnlyMemory<byte> body,string? media)
    {
        if(media?.ToLowerInvariant() is not (null or "application/json" or "text/plain" or "application/octet-stream" or "image/png"))
            throw BadImage();
        ReadOnlySpan<byte> png=body.Span;
        if(!png.StartsWith(PngSignature))
        {
            string data=Encoding.UTF8.GetString(png).Trim();
            if(data.StartsWith('{') || data.StartsWith('"'))
            {
                using var json=ParseJson(body);
                var root=json.RootElement;
                foreach(var field in new[]{"mimetype","mimeType","contentType","mime"})
                    if(Present(Field(root,field)) && !Text(root,field).Equals("image/png",StringComparison.OrdinalIgnoreCase))
                        throw BadImage();
                data=root.ValueKind==JsonValueKind.String ? root.GetString()! : Text(root,"data");
            }
            if(data.StartsWith(PngPrefix,StringComparison.OrdinalIgnoreCase)) data=data[PngPrefix.Length..];
            try { png=Convert.FromBase64String(data); }
            catch(FormatException) { throw BadImage(); }
        }
        if(png.Length is <57 or >262144 || !png.StartsWith(PngSignature)) throw BadImage();
        var chunks=png[8..];
        if(BinaryPrimitives.ReadUInt32BigEndian(chunks)!=13 || !chunks.Slice(4,4).SequenceEqual("IHDR"u8) ||
           BinaryPrimitives.ReadUInt32BigEndian(chunks[8..]) is 0 or >2048 ||
           BinaryPrimitives.ReadUInt32BigEndian(chunks[12..]) is 0 or >2048) throw BadImage();
        bool imageData=false;
        chunks=chunks[25..];
        while(chunks.Length>=12)
        {
            var length=BinaryPrimitives.ReadUInt32BigEndian(chunks);
            if(length>chunks.Length-12) throw BadImage();
            var type=chunks.Slice(4,4);
            if(type.SequenceEqual("IHDR"u8)) throw BadImage();
            if(type.SequenceEqual("IDAT"u8) && length>0) imageData=true;
            if(type.SequenceEqual("IEND"u8))
            {
                if(!imageData || length!=0 || chunks.Length!=12) throw BadImage();
                return PngPrefix+Convert.ToBase64String(png);
            }
            chunks=chunks[(12+(int)length)..];
        }
        throw BadImage();
    }

    async Task<State> Probe(CancellationToken token,bool singleRead=false)
    {
        using var response=await Get("sessions/"+session,256*1024,token).ConfigureAwait(false);
        var root=response.RootElement;
        if(root.ValueKind==JsonValueKind.Array)
        {
            var matches=root.EnumerateArray().Where(r=>Text(r,"name")==session).Take(2).ToArray();
            if(matches.Length!=1) throw IdentityChanged();
            root=matches[0];
        }
        if(Text(root,"name")!=session) throw IdentityChanged();
        var status=Text(root,"status").ToUpperInvariant();
        if(status is not ("WORKING" or "STARTING" or "SCAN_QR_CODE" or "FAILED" or "STOPPED" or "STOPPING"
            or "PASSKEY_REQUIRED" or "PASSKEY_CONFIRMATION_REQUIRED"))
            throw InvalidResponse();
        var me=Address(Field(Field(root,"me"),"id"));
        if(status=="WORKING" && me.Phone=="") throw IdentityChanged();
        // WEBJS calls chat.sendSeen() even with an explicit messageId.
        if(singleRead && Text(Field(root,"engine"),"engine") is not ("NOWEB" or "GOWS"))
            throw new Failure("仅 WAHA NOWEB 和 GOWS 支持单条已读回执，未对整个会话标记已读。");
        return new(status,me.Phone);
    }

    async Task RequireSameSession(string expectedMe,CancellationToken token,bool singleRead=false)
    {
        var state=await Probe(token,singleRead).ConfigureAwait(false);
        if(state.Status=="STARTING" && (state.Me=="" || state.Me==expectedMe))
            throw new Transient("WAHA 会话正在启动，请稍后重试。");
        if(state.Status!="WORKING" || state.Me!=expectedMe) throw IdentityChanged();
    }

    internal Task<Page<Chat>> Chats(string expectedMe,int offset,int limit,CancellationToken token) =>
        ReadPage(expectedMe,"chats",offset,limit,node=>ParseChat(node,expectedMe),token);

    internal Task<Page<Message>> Messages(string expectedMe,string chatId,int offset,int limit,CancellationToken token,bool media=false,
        string mappedPhone="")
    {
        var peer=Jid(chatId);
        var directoryLid=Lid(peer);
        if(directoryLid!=null && mappedPhone.StartsWith('+') && Digits(mappedPhone[1..]))peer=new(chatId,mappedPhone);
        if(peer.Phone=="" || peer.Phone==expectedMe) throw new Failure("只能读取有可靠号码的一对一会话。");
        var resource="chats/"+Uri.EscapeDataString(chatId)+"/messages";
        return ReadPage(expectedMe,resource,offset,limit,
            node=>PrivateMessage(node,expectedMe,peer.Phone,media,directoryLid),token,
            media?(row,message,ct)=>DownloadMedia(row,message,resource,expectedMe,peer.Phone,ct,directoryLid:directoryLid):null);
    }

    // A verified delivery can outlive the file. Only an already stored outgoing key may consume it.
    static Message? PrivateReceipt(string id,int? ack,long at)=>ack.HasValue?new(id,"",true,at,ack,ReceiptOnly:true):null;

    // The next offset is offset + RawCount. A WAHA service can cap page size silently,
    // so even a short or fully filtered page must be followed until an empty page.
    async Task<Page<T>> ReadPage<T>(string me,string resource,int offset,int limit,
        Func<JsonElement,Parsed<T>> parse,CancellationToken token,
        Func<JsonElement,T,CancellationToken,Task<T?>>? download=null) where T:class
    {
        if(limit is <1 or >100 || offset is <0 or >1000000) throw new Failure("WAHA 分页范围超出限制。");
        if(string.IsNullOrEmpty(me) || me[0]!='+' || !Digits(me[1..])) throw IdentityChanged();
        return await Read(async ct=>{
            long started=Environment.TickCount64;
            await RequireSameSession(me,ct).ConfigureAwait(false);
            string path=FormattableString.Invariant($"{session}/{resource}?limit={limit}&offset={offset}");
            if(resource!="chats") path+="&downloadMedia=false";
            using var doc=await Get(path,8*1024*1024,ct).ConfigureAwait(false);
            var page=doc.RootElement;
            if(page.ValueKind!=JsonValueKind.Array || page.GetArrayLength()>limit) throw InvalidResponse();
            var ids=new List<string>();
            var rows=new List<T>();
            int invalid=0,skipped=0,files=0,bytes=0;
            foreach(var row in page.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                ids.Add(RawId(row));
                var item=parse(row);
                var value=item.Value;
                if(item.Download && value!=null && download!=null)
                {
                    value=await download(row,value,ct).ConfigureAwait(false);
                    if(value is Message {Attachment: {} data}) bytes+=data.Length;
                    if(value is RoomMessage {Bytes: {} file}) bytes+=file.Length;
                    if(value is not Message {Attachment:null,ReceiptOnly:false}) files++;
                }
                if(value!=null) rows.Add(value);
                else if(item.Skipped) skipped++;
                else invalid++;
                // Stop at a prefix of the page, leaving time for the final identity check.
                if(files>=8 || bytes>=MediaLimit || files>0 && Environment.TickCount64-started>=timeout.TotalMilliseconds/2) break;
            }
            var fingerprint=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(ids)));
            await RequireSameSession(me,ct).ConfigureAwait(false);
            return new Page<T>(rows.ToArray(),ids.Count,skipped,invalid,fingerprint,ids);
        },token).ConfigureAwait(false);
    }

    static JsonElement Field(JsonElement obj,string key)=>
        obj.ValueKind==JsonValueKind.Object && obj.TryGetProperty(key,out var field)?field:default;
    static string Text(JsonElement obj,string key)=>Field(obj,key) is {ValueKind:JsonValueKind.String} s?s.GetString()!:"";
    static bool Present(JsonElement value)=>value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
    static bool Digits(string number)=>number.Length is >=7 and <=15 && number.All(char.IsAsciiDigit);
    readonly record struct Parsed<T>(T? Value,bool Skipped=false,bool Download=false) where T:class;
    readonly record struct Contact(string Id,string Phone,bool Other=false);
    static Contact Jid(string? id)
    {
        if(string.IsNullOrEmpty(id) || id.Length>128) return new("","");
        var at=id.IndexOf('@');
        if(at<=0 || id.LastIndexOf('@')!=at) return new("","");
        string host=id[(at+1)..];
        if(host is not ("c.us" or "s.whatsapp.net"))
            return new(id,"",host is "g.us" or "lid" or "broadcast" or "newsletter");
        string number=id[..at];
        int device=number.IndexOf(':');
        if(device>=0)
        {
            if(number.Length-device>6 || !number[(device+1)..].All(char.IsAsciiDigit) ||
               !ushort.TryParse(number.AsSpan(device+1),NumberStyles.None,CultureInfo.InvariantCulture,out _))
                return new("","");
            number=number[..device];
        }
        if(number.StartsWith('+')) number=number[1..];
        return Digits(number)?new(id,"+"+number):new("","");
    }

    static Contact Address(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.String) return Jid(value.GetString());
        var serial=Text(value,"_serialized");
        var user=Text(value,"user");
        var server=Text(value,"server");
        var result=Jid(serial!=""?serial:user+"@"+server);
        if(serial!="" && user!="" && Jid(user+"@"+(server==""?"c.us":server)).Phone!=result.Phone) return new("","");
        return result;
    }

    static string? Lid(Contact address)=>address.Other && RoomAuthor(address.Id) is {Length:>0} lid?lid:null;

    static Parsed<Chat> ParseChat(JsonElement row,string me)
    {
        var contact=Address(Field(row,"id"));
        // NOWEB may list only the LID route. Apply the same explicit phone mapping as the address book.
        if(contact.Other && Present(Field(row,"phoneNumber")) && BookEntry(row,me) is {} entry)
            contact=new(entry.Uid,entry.Phone);
        if(contact.Other || contact.Phone==me || NonPrivate(row)) return new(null,true);
        if(contact.Phone=="") return new(null);
        bool? archived=null;
        foreach(var field in new[]{"archived","archive","isArchived"})
        {
            var value=Field(row,field);
            if(!Present(value)) continue;
            bool? flag=value.ValueKind switch {
                JsonValueKind.True=>true, JsonValueKind.False=>false,
                JsonValueKind.Number when value.TryGetInt32(out int n) && n is 0 or 1=>n==1,
                _=>null
            };
            if(flag==null || archived!=null && archived!=flag) return new(null);
            archived=flag;
        }
        return new(new Chat(contact.Id,contact.Phone,archived));
    }

    static string RawId(JsonElement row)
    {
        var data=Field(row,"_data");
        foreach(var id in new[]{Field(row,"id"),Field(data,"id"),Field(data,"key")})
        {
            if(id.ValueKind==JsonValueKind.String) return id.GetString()!;
            if(Text(id,"_serialized") is {Length:>0} serial) return serial;
            if(Text(id,"id") is {Length:>0} token) return token;
            if(Text(id,"user") is {Length:>0} user) return user+"@"+Text(id,"server");
        }
        return "";
    }

    static bool NonPrivate(JsonElement obj)
    {
        var participant=Field(obj,"participant");
        return Field(obj,"isGroup").ValueKind==JsonValueKind.True ||
            Field(obj,"isBroadcast").ValueKind==JsonValueKind.True ||
            Present(participant) && (participant.ValueKind!=JsonValueKind.String || participant.GetString()!="");
    }

    static JsonElement MessagePayload(JsonElement data)
    {
        var message=Field(data,"message");
        var inner=Field(Field(message,"ephemeralMessage"),"message");
        return Present(inner)?inner:message;
    }

    // Read only the visible label. A bridge's generic body for these messages
    // can be a button id, coordinates, a vote or serialized selection data.
    static string? InteractiveText(JsonElement payload)
    {
        if(payload.ValueKind!=JsonValueKind.Object)return null;
        foreach(var field in payload.EnumerateObject())
        {
            var content=field.Value;
            var label=field.Name switch {
                "buttonsResponseMessage" or "templateButtonReplyMessage"=>Text(content,"selectedDisplayText"),
                "interactiveResponseMessage" or "interactiveMessage"=>Text(Field(content,"body"),"text"),
                "buttonsMessage"=>Text(content,"contentText"),
                "listResponseMessage"=>Text(content,"title"),
                "listMessage"=>Text(content,"description"),
                "locationMessage"=>Text(content,"comment"),
                "liveLocationMessage" or "groupInviteMessage"=>Text(content,"caption"),
                "pollCreationMessage" or "pollCreationMessageV2" or "pollCreationMessageV3" or "pollCreationMessageV5"=>Text(content,"name"),
                _=>null
            };
            if(label!=null)return label;
        }
        return null;
    }

    // A session probe identifies the reader; an explicit peer and direction must
    // also agree with every available message key and endpoint before we save text.
    static bool ViewOnce(JsonElement payload)=>
        Present(Field(payload,"viewOnceMessage")) || Present(Field(payload,"viewOnceMessageV2")) ||
        Present(Field(payload,"viewOnceMessageV2Extension")) ||
        Field(Field(payload,"imageMessage"),"viewOnce").ValueKind==JsonValueKind.True ||
        Field(Field(payload,"videoMessage"),"viewOnce").ValueKind==JsonValueKind.True ||
        Field(Field(payload,"audioMessage"),"viewOnce").ValueKind==JsonValueKind.True;

    static bool FilePayload(JsonElement payload)=>payload.ValueKind==JsonValueKind.Object &&
        payload.EnumerateObject().Any(p=>Present(p.Value) && p.Name is "imageMessage" or "videoMessage" or
            "audioMessage" or "stickerMessage" or "documentMessage" or "documentWithCaptionMessage" or "ptvMessage");

    static Parsed<Message> ParseMessage(JsonElement row,string me,string peer,bool media,string? directoryLid=null)
    {
        var data=Field(row,"_data");
        bool file=false,interactive=false,revoked=false;
        foreach(var obj in new[]{row,data})
        {
            var flag=Field(obj,"hasMedia");
            if(Present(flag) && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return new(null);
            var type=Field(obj,"type");
            if(Present(type) && type.ValueKind!=JsonValueKind.String) return new(null);
            if(Field(obj,"viewOnce").ValueKind==JsonValueKind.True || Field(obj,"isViewOnce").ValueKind==JsonValueKind.True)
                return new(null,true);
            switch(Text(obj,"type"))
            {
                case "" or "chat" or "text":break;
                case "revoked":revoked=true;break;
                case "image" or "sticker" or "document" or "audio" or "ptt" or "video":file=true;break;
                case "list" or "list_response" or "buttons_response" or "template_button_reply" or
                    "interactive" or "interactive_response" or "location" or "live_location" or "poll_creation":
                    interactive=true;break;
                default:return new(null,true);
            }
            file|=flag.ValueKind==JsonValueKind.True || Present(Field(obj,"media"));
        }
        var payload=MessagePayload(data);
        if(ViewOnce(payload))return new(null,true);
        // Some engines put the caption in body even though hasMedia is absent or false.
        file|=FilePayload(payload);
        // WEBJS keeps the original row for edits. A revoke can instead carry a new envelope ID.
        var edit=Field(data,"latestEditSenderTimestampMs");
        var reference=revoked?Field(data,"protocolMessageKey"):Field(data,"latestEditMsgKey");
        var (id,outgoing,other)=MessageIdentity(row,me,peer,directoryLid,reference,revoked);
        if(id=="") return new(null,other);
        var at=Seconds(Field(row,"timestamp"));
        if(revoked)return file || interactive || at==0?new(null,true):new(new Message(id,"",outgoing,at,Change:"revoke"));
        var ack=outgoing?DeliveryAck(row):null;
        var info=Field(row,"media");
        var filename=file && media?MediaName(info):"";
        if(file && (!media || Field(row,"hasMedia").ValueKind!=JsonValueKind.True ||
            filename=="" && (Text(info,"mimetype")!="" || Text(info,"url")!="")))
            return new(PrivateReceipt(id,ack,at),true);
        var label=InteractiveText(payload);
        if((interactive || label!=null) && (file || string.IsNullOrEmpty(label)))return new(null,true);
        string? body=file?MediaCaption(row,payload):label??Text(row,"body");
        if(body==null)return new(PrivateReceipt(id,ack,at),true);
        if(!file && body=="")body=Text(payload,"conversation");
        if(!file && body=="")body=Text(Field(payload,"extendedTextMessage"),"text");
        if(at==0 || !file && string.IsNullOrWhiteSpace(body) || body.Length>16000 || body.Contains('\0')) return new(null);
        if(!file && label==null && Present(edit))
        {
            long changed=Seconds(edit);
            if(changed<at || body!=Text(row,"body"))return new(null);
            return new(new Message(id,body,outgoing,at,ack,Change:"edit",ChangedAt:changed));
        }
        return new(new Message(id,body,outgoing,at,ack,filename),Download:file);
    }

    static (string Id,bool FromMe,bool Other) MessageIdentity(JsonElement row,string me,string peer,string? directoryLid=null,
        JsonElement reference=default,bool revoked=false,bool ackHint=false)
    {
        var data=Field(row,"_data");
        var rawKey=Field(data,"key");
        // Accept only this message's explicit PN/LID pair. Never infer a phone from the LID digits.
        string? lid=null;
        var alt=Field(rawKey,"remoteJidAlt");
        if(Present(alt) && (alt.ValueKind!=JsonValueKind.String || !alt.ValueEquals("")))
        {
            var remote=Address(Field(rawKey,"remoteJid"));
            var alternate=Address(alt);
            if(remote.Phone==peer)(remote,alternate)=(alternate,remote);
            if(alternate.Phone!=peer)return ("",false,false);
            lid=Lid(remote);
            if(remote.Phone!=peer && (lid==null || directoryLid!=null && directoryLid!=lid))return ("",false,false);
        }
        Contact Resolve(Contact address)=>lid!=null && Lid(address)==lid?new(address.Id,peer):address;
        bool? outgoing=null;
        bool identified=false,other=false;
        string key="";
        bool Direction(bool value)
        {
            outgoing??=value;
            return outgoing==value;
        }
        bool Remote(Contact contact)
        {
            contact=Resolve(contact);
            if(contact.Other) other=true;
            if(contact.Phone!=peer) return false;
            identified=true;
            return true;
        }
        bool Identifier(string value)
        {
            if(value.StartsWith("true_",StringComparison.Ordinal) || value.StartsWith("false_",StringComparison.Ordinal))
            {
                int start=value[0]=='t'?5:6;
                if(!Direction(start==5) || value.Length==start) return false;
                // Some older bridges prefix a bare token with the direction alone.
                // This can establish direction, never the identity of the peer.
                if(value.Contains('@'))
                {
                    int end=value.IndexOf('_',start);
                    if(end<0 || !Remote(Jid(value[start..end]))) return false;
                    value=value[(end+1)..];
                }
            }
            if(value=="" || value.Length>2048 || value.Any(c=>char.IsWhiteSpace(c) || char.IsControl(c))) return false;
            if(key=="") key=value;
            return key==value;
        }
        var rootId=Field(row,"id");
        var rawId=Field(data,"id");
        bool Matches(JsonElement obj)
        {
            if(NonPrivate(obj)) {other=true;return false;}
            var direction=Field(obj,"fromMe");
            if(Present(direction) && (direction.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !Direction(direction.GetBoolean()))) return false;
            foreach(var name in new[]{"chatId","remote","remoteJid"})
            {
                var jid=Field(obj,name);
                if(Present(jid) && !Remote(Address(jid))) return false;
            }
            return true;
        }
        foreach(var obj in new[]{row,data,rootId,rawId,rawKey})
            if(!Matches(obj))return ("",false,other);
        foreach(var id in new[]{rootId,rawId,rawKey})
        {
            if(!Present(id)) continue;
            if(id.ValueKind==JsonValueKind.String)
            {
                if(!Identifier(id.GetString()!)) return ("",false,other);
            }
            else if(id.ValueKind==JsonValueKind.Object)
            {
                if(Text(id,"_serialized") is {Length:>0} serial && !Identifier(serial)) return ("",false,other);
                if(Text(id,"id") is {Length:>0} token && !Identifier(token)) return ("",false,other);
            }
            else return ("",false,false);
        }
        if(key=="") return ("",false,false);
        foreach(var obj in new[]{row,data})
        {
            var from=Field(obj,"from");
            var to=Field(obj,"to");
            var sender=Resolve(Address(from));
            var recipient=Resolve(Address(to));
            if(sender.Other || recipient.Other) return ("",false,true);
            if(Present(from) && Present(to) && !Direction(sender.Phone==me)) return ("",false,false);
            if(outgoing==null) return ("",false,false);
            // NOWEB/GOWS private histories may use the chat JID as "from" for our own rows.
            var info=Field(data,"Info");
            bool remoteChat=outgoing.Value && sender.Phone==peer && !Present(to) &&
                // NOWEB ACK hints omit the raw key. They can only schedule an authorized HTTP read.
                (ackHint && Text(row,"id").Replace("@s.whatsapp.net_","@c.us_",StringComparison.Ordinal)==DirectClient.Key(peer,true,key) ||
                Field(rawKey,"fromMe").ValueKind==JsonValueKind.True && Text(rawKey,"id")==key &&
                    Resolve(Address(Field(rawKey,"remoteJid"))).Phone==peer ||
                Field(info,"IsFromMe").ValueKind==JsonValueKind.True && Field(info,"IsGroup").ValueKind==JsonValueKind.False &&
                    Text(info,"ID")==key && Address(Field(info,"Chat")).Phone==peer);
            if(!remoteChat && Present(from) && sender.Phone!=(outgoing.Value?me:peer)) return ("",false,false);
            if(Present(to) && recipient.Phone!=(outgoing.Value?peer:me)) return ("",false,false);
            if(sender.Phone==peer || recipient.Phone==peer) identified=true;
        }
        if(!identified || outgoing==null) return ("",false,false);
        if(Present(reference))
        {
            string original=key;
            key="";
            if(!Matches(reference) || !Identifier(Text(reference,"id")) ||
                Text(reference,"_serialized") is {Length:>0} serial && !Identifier(serial))return ("",false,other);
            if(!revoked)key=original;
        }
        if(key.Length>160) key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        string stable=(outgoing.Value?"true_":"false_")+peer[1..]+"@c.us_"+key;
        return (stable,outgoing.Value,false);
    }

    static long Seconds(JsonElement time)=>Milliseconds(time)/1000;

    static long Milliseconds(JsonElement time)
    {
        long at;
        if(time.ValueKind==JsonValueKind.String)
        {
            string value=time.GetString()!;
            if(!value.All(char.IsAsciiDigit) || !long.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out at))
            {
                if(value.Length<20 || value[10]!='T' || value[16]!=':' ||
                    !(value.EndsWith('Z') || value[^6] is '+' or '-' && value[^3]==':') ||
                    !time.TryGetDateTimeOffset(out var instant)) return 0;
                at=instant.ToUnixTimeMilliseconds();
            }
        }
        else if(time.ValueKind!=JsonValueKind.Number || !time.TryGetInt64(out at)) return 0;
        if(at is >=1_230_768_000 and <1_000_000_000_000) at*=1000;
        return at>=1_230_768_000_000 && at<=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+86400000?at:0;
    }

    public void Dispose()
    {
        nonPersistent?.Dispose();
        http.Dispose();
    }
}
