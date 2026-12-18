using System.Net;
using System.Text;
using System.Text.Json;

namespace Nexus;

// No listener and no real WAHA process. Even the failure and cancellation cases
// use an in-memory handler and never open a socket.
public static class WahaClientChecks
{
    const string Session="desk-1";
    const string Secret="fake-local-secret";
    const string Me="+12025550101";
    const string Peer="+12025550102";
    const string SelfId="12025550101:17@s.whatsapp.net";
    const string ChatId="12025550102@c.us";
    const string OtherId="12025550109@c.us";
    const string Alias="12025550102:2@s.whatsapp.net";
    const string Original="  私聊原文 हिन्दी 👋\r\n第二行\t ";
    const long At=1_730_000_000;
    const string Probe="/api/sessions/"+Session;
    const string Qr="/api/"+Session+"/auth/qr?format=base64";
    // A synthetic single pixel. No QR payload, WAHA process or login is involved.
    const string Pixel="iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    static object Working(string id=SelfId)=>new {name=Session,status="working",me=new {id}};
    static HttpResponseMessage Json(object value)=>new(HttpStatusCode.OK) {
        Content=new StringContent(JsonSerializer.Serialize(value),Encoding.UTF8,"application/json")
    };

    sealed class Fake:HttpMessageHandler
    {
        internal object SessionData=Working();
        internal object Chats=Array.Empty<object>();
        internal object Messages=Array.Empty<object>();
        internal Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>>? Reply;
        internal readonly List<string> Paths=[];
        internal bool Safe=true,AllowPosts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var uri=request.RequestUri!;
            Paths.Add(uri.PathAndQuery);
            Safe &= (request.Method==HttpMethod.Get && request.Content==null || AllowPosts && request.Method==HttpMethod.Post) &&
                uri.Scheme=="http" && uri.Host=="127.0.0.1" && uri.Port==3210 &&
                uri.UserInfo=="" && uri.Fragment=="" && !uri.OriginalString.Contains(Secret) &&
                request.Headers.Accept.Any(a=>a.MediaType=="application/json") &&
                request.Headers.TryGetValues("X-Api-Key",out var keys) && keys.Single()==Secret;
            if(Reply!=null) return Reply(request,token);
            return Task.FromResult(Json(uri.AbsolutePath switch {
                Probe=>SessionData,
                "/api/"+Session+"/chats"=>Chats,
                _ when uri.AbsolutePath.EndsWith("/messages",StringComparison.Ordinal)=>Messages,
                _=>throw new Exception("unexpected test route")
            }));
        }
    }

    static void Check(bool condition,string label)
    {
        if(!condition) throw new Exception("WAHA 校验失败："+label);
    }
    static async Task Reject(Func<Task> call,string expected)
    {
        try { await call(); }
        catch(InvalidOperationException e)
        {
            Check(e.InnerException==null && !e.ToString().Contains(Secret) && !e.ToString().Contains(Pixel) &&
                !e.Message.Contains(Me) && !e.Message.Contains(ChatId) && !e.Message.Contains(Original) &&
                e.Message.Contains(expected),"错误提示需要脱敏或应包含 "+expected);
            return;
        }
        throw new Exception("WAHA 未阻止异常输入："+expected);
    }

    static async Task GroupProfiles()
    {
        const string Image="data:image/png;base64,"+Pixel;
        const string Query="?contactId=12025550102%40c.us&session="+Session;
        const string Card="/api/contacts"+Query,Portrait="/api/contacts/profile-picture"+Query;
        var row=WahaClient.MemberInfo(JsonSerializer.SerializeToElement(new {
            name="+1 (202) 555-0102",pushname="bad\nlabel",notify="测试昵称",photo="https://example.invalid/",
            profilePictureUrl=Image
        }),ChatId,Peer,"member");
        Check(row.name=="测试昵称" && row.photo==Image,"成员姓名与内嵌头像别名，跳过号码及非法姓名");
        Check(WahaClient.GroupLabel(Peer,Peer,"12025550102","321@lid",SelfId,ChatId,"123@g.us",new string('x',121))=="",
            "不使用标识和号码作为姓名");

        object card=new {id=Alias,pushName="联系人昵称"};
        Func<HttpResponseMessage> portrait=()=>Json(new {profilePictureURL=Image});
        var handler=new Fake();
        using var client=new WahaClient(3210,Session,Secret,handler);
        handler.Reply=(request,_)=>Task.FromResult(request.RequestUri!.PathAndQuery switch {
            Probe=>Json(handler.SessionData),Card=>Json(card),Portrait=>portrait(),
            _=>throw new Exception("unexpected group profile route")
        });
        foreach(var peer in new[]{Me,ChatId,"1234@lid","+01234567","12345678","+12345678?foo"})
            await Reject(()=>client.VerifiedProfile(Me,peer,true,default),"格式");
        Check(handler.Paths.Count==0,"无效号码、本人或不明确标识不能查询");
        Check(await client.VerifiedProfile(Me,Peer,true,default)==("联系人昵称",Image) &&
            handler.Paths.SequenceEqual([Probe,Card,Portrait,Probe]),"仅查询一个指定联系人，前后核对身份");
        handler.Paths.Clear();
        card=new {id="321@lid",phoneNumber=ChatId,verifiedName="合成企业名",photo=Image};
        Check(await client.VerifiedProfile(Me,Peer,false,default)==("合成企业名","") &&
            handler.Paths.SequenceEqual([Probe,Card,Probe]),"只查姓名不返回头像");
        handler.Paths.Clear();
        Check(await client.VerifiedProfile(Me,Peer,true,default)==("合成企业名",Image) &&
            handler.Paths.SequenceEqual([Probe,Card,Probe]),"已提供头像不再重复请求");
        foreach(var bad in new object[]{new {id=OtherId},new {id="321@lid"},new {id=ChatId,pn=OtherId},
            new {id=ChatId,isBlocked=true},new {id=ChatId,isMe=true},new {id=ChatId,isGroup=true}})
        {
            handler.Paths.Clear();
            card=bad;
            await Reject(()=>client.VerifiedProfile(Me,Peer,true,default),"格式");
            Check(handler.Paths.SequenceEqual([Probe,Card]),"不匹配或不可靠的联系人不查头像");
        }
        card=new {id=ChatId,notify="联系人名",photo="https://example.invalid/"};
        foreach(var missing in new Func<HttpResponseMessage>[] {
            ()=>Json(new {profilePictureURL="https://example.invalid/"}),
            ()=>Json(new {profilePictureURL="data:image/svg+xml;base64,"+Pixel}),
            ()=>Json(new {profilePictureURL="data:image/png;base64,invalid"}),
            ()=>Json(new {id=OtherId,photo=Image}),
            ()=>Json(new {contactId=OtherId,profilePictureURL=Image}),
            ()=>Json(new {phoneNumber=OtherId,profilePictureURL=Image}),
            ()=>new(HttpStatusCode.NotFound),
            ()=>new(HttpStatusCode.Redirect){Headers={Location=new Uri("https://example.invalid/")}}
        })
        {
            handler.Paths.Clear();
            portrait=missing;
            Check(await client.VerifiedProfile(Me,Peer,true,default)==("联系人名","") &&
                handler.Paths.SequenceEqual([Probe,Card,Portrait,Probe]),"头像缺失或格式不支持仍保留姓名，拒绝外链");
        }
        portrait=()=>new(HttpStatusCode.OK) {
            Content=new ByteArrayContent(Convert.FromBase64String(Pixel)){Headers={ContentType=new("image/png")}}
        };
        Check((await client.VerifiedProfile(Me,Peer,true,default)).Photo==Image,"支持本机返回的图片字节");
        portrait=()=>new(HttpStatusCode.TooManyRequests);
        await Reject(()=>client.VerifiedProfile(Me,Peer,true,default),"频繁");
        portrait=()=>{handler.SessionData=Working(OtherId);return Json(new {photo=Image});};
        await Reject(()=>client.VerifiedProfile(Me,Peer,true,default),"身份");
        Check(handler.Safe,"群成员查询限定本机授权会话");
    }

    public static async Task Run()
    {
        await GroupProfiles();
        var handler=new Fake();
        using var client=new WahaClient(3210,Session,Secret,handler);
        foreach(var sample in new[]{"","..",".","session/name","..%2fsecret","x?other","desk\n","a b",new string('x',65)})
            await Reject(()=>{WahaClient.Validate(3210,sample,Secret);return Task.CompletedTask;},"会话名");
        foreach(var port in new[]{0,-1,65536})
            await Reject(()=>{WahaClient.Validate(port,Session,Secret);return Task.CompletedTask;},"端口");
        foreach(var apiKey in new[]{"token\r\nX-Other: a","密钥",new string('s',257)})
            await Reject(()=>{WahaClient.Validate(3210,Session,apiKey);return Task.CompletedTask;},"密钥");
        WahaClient.Validate(65535,"desk.test_01","");
        var state=await client.Session(default);
        Check(state.Status=="WORKING" && state.Me==Me && !state.ToString().Contains(Me),"会话身份与设备编号");
        handler.SessionData=new object[]{new {name="elsewhere"},new {name=Session,status="SCAN_QR_CODE"}};
        state=await client.Session(default);
        Check(state.Status=="SCAN_QR_CODE" && state.Me=="","尚未登录时不推断身份");
        await Reject(()=>client.Chats(Me,0,25,default),"身份");
        foreach(var bad in new object[]{Working("123456789@lid"),Working("abc@c.us"),Working("12025550101:x@c.us"),
            new {name="other",status="WORKING",me=new {id=SelfId}},new[]{Working(),Working()}})
        {
            handler.SessionData=bad;
            await Reject(()=>client.Session(default),"身份");
        }
        handler.SessionData=Working();
        handler.Paths.Clear();
        foreach(var chat in new[]{"123@g.us","1234567@lid","12345678@c.us/../admin",SelfId,"123@c.us","001@x@y"})
            await Reject(()=>client.Messages(Me,chat,0,10,default),"一对一");
        await Reject(()=>client.Chats(Me,-1,20,default),"分页");
        await Reject(()=>client.Chats(Me,1000001,20,default),"分页");
        await Reject(()=>client.Messages(Me,ChatId,0,101,default),"分页");
        await Reject(()=>client.Messages(Me,ChatId,0,0,default),"分页");
        Check(handler.Paths.Count==0,"无效参数不得请求服务");
        handler.Chats=new object[]{
            new {id=Alias,archived=true,unreadCount=3},new {id=new {_serialized=OtherId},archive=0},
            new {id="12025550103@c.us"},new {id="12025550103@g.us"},new {id="12025550103@lid"},
            new {id=SelfId},new {id="status@broadcast"},new {id="malformed"}
        };
        var page=await client.Chats(Me,20,50,default);
        Check(handler.Paths.SequenceEqual([Probe,"/api/desk-1/chats?limit=50&offset=20",Probe]),"读取目录前后校验身份");
        Check(page.RawCount==8 && page.Skipped==4 && page.Invalid==1 && page.Rows.Length==3 &&
            page.Rows[0]==new WahaClient.Chat(Alias,Peer,true) && page.Rows[1].Archived==false &&
            page.Rows[2].Archived==null,"短页计数按原始行，归档范围及非私聊过滤");
        ((object[])handler.Chats)[0]=new {id=Alias,archived=false,unreadCount=0};
        Check((await client.Chats(Me,28,50,default)).Fingerprint==page.Fingerprint,"重复目录页忽略未读数与归档状态");
        Array.Reverse((object[])handler.Chats);
        Check((await client.Chats(Me,28,50,default)).Fingerprint!=page.Fingerprint,"目录顺序变化应改变指纹");
        await Reject(()=>client.Chats(Me,0,2,default),"格式");
        handler.Chats=Array.Empty<object>();
        Check((await client.Chats(Me,28,50,default)).RawCount==0,"空页结束");

        handler.Paths.Clear();
        handler.Messages=new object[]{
            new {id="false_"+Alias+"_M1",from=ChatId,to=SelfId,fromMe=false,timestamp=At,type="chat",body=Original},
            new {id=new {remote=Alias,id="M2",fromMe=true,_serialized="true_"+ChatId+"_M2"},from=SelfId,
                to=ChatId,fromMe=true,timestamp=At*1000+888,body="发件",hasMedia=false},
            new {id="M3",from=ChatId,to=SelfId,fromMe=false,timestamp=DateTimeOffset.FromUnixTimeSeconds(At)
                .ToOffset(TimeSpan.FromHours(8)).ToString("O"),body="历史"},
            new {_data=new {key=new {remoteJid=Alias,fromMe=false,id="M4"}},timestamp=At.ToString(),body="旧消息"},
            new {id=new string('x',199),fromMe=false,from=Alias,timestamp=At,body="长编号"}
        };
        var messages=await client.Messages(Me,Alias,10,25,default);
        Check(handler.Paths.SequenceEqual([Probe,"/api/desk-1/chats/"+Uri.EscapeDataString(Alias)+
            "/messages?limit=25&offset=10&downloadMedia=false",Probe]),"只读取指定会话文字，不下载媒体");
        Check(messages.Rows.Length==5 && messages.RawCount==5 && messages.Rows.All(r=>r.At==At && r.Id.Length<=197) &&
            messages.Rows[0]==new WahaClient.Message("false_"+ChatId+"_M1",Original,false,At) &&
            messages.Rows[1].FromMe && messages.Rows[1].Id=="true_"+ChatId+"_M2" &&
            !messages.Rows[0].ToString().Contains(Original),"双向文字、设备别名、毫秒与时区、长编号及保留原文");
        handler.Messages=new[]{new {id="M1",from=ChatId,fromMe=false,timestamp=At,body=Original}};
        var again=await client.Messages(Me,ChatId,0,10,default);
        Check(again.Rows.Single().Id==messages.Rows[0].Id,"不同编号外形的同消息获得相同来源编号");
        handler.Messages=new object[]{
            new {id="E1",fromMe=true,to=ChatId,timestamp=At,_data=new {ack=2,message=new {extendedTextMessage=new {text="跨设备回复"}}}},
            new {id="E2",fromMe=true,to=ChatId,timestamp=At,body="已读消息",ackName="ACK_READ"},
            new {id="E3",fromMe=false,from=ChatId,timestamp=At,body="来信",ack=3},
            new {id="E4",fromMe=true,to=ChatId,timestamp=At,body="不一致",ack=1,ackName="ACK_READ"},
            new {id="E5",fromMe=false,from=ChatId,timestamp=At,body="阅后即焚",_data=new {message=new {viewOnceMessageV2=new {}}}}
        };
        var expanded=await client.Messages(Me,ChatId,0,10,default);
        Check(expanded.Skipped==1 && expanded.Rows[0].Body=="跨设备回复" &&
            expanded.Rows.Select(m=>m.Ack).SequenceEqual(new int?[]{2,3,null,null}),"跨设备发件正文、仅按明确发件回执标记并忽略一次性内容");
        object Interactive(string id,string type,object message,string body="")=>
            new {id,fromMe=false,from=ChatId,timestamp=At,type,body,_data=new {message}};
        handler.Messages=new[]{
            Interactive("B1","buttons_response",new {buttonsResponseMessage=new {selectedDisplayText="报名"}},"internalId"),
            Interactive("B2","chat",new {ephemeralMessage=new {message=new {listResponseMessage=new {title="资料"}}}}),
            Interactive("B3","location",new {locationMessage=new {comment="店门口",degreesLatitude=53}},"53,11"),
            Interactive("B4","poll_creation",new {pollCreationMessageV3=new {name="投票标题",options=new[]{"私密内容"}}}),
            Interactive("B5","location",new {locationMessage=new {degreesLatitude=53}},"53,11"),
            Interactive("B8","chat",new {locationMessage=new {degreesLatitude=53}},"53,11"),
            Interactive("B6","interactive",new {contextInfo=new {quotedMessage=new {listResponseMessage=new {title="旧回复"}}}}),
            Interactive("B7","interactive",new {viewOnceMessage=new {message=new {interactiveMessage=new {body=new {text="一次性"}}}}})
        };
        var labels=await client.Messages(Me,ChatId,0,10,default);
        Check(labels.Rows.Select(m=>m.Body).SequenceEqual(["报名","资料","店门口","投票标题"]) && labels.Skipped==4,
            "互动消息不采集原始选项、坐标、引用和一次性内容");
        handler.Messages=new object[]{
            new {id="true_echo-1",fromMe=true,to=ChatId,timestamp=At,body="旧版发件"},
            new {id="true_echo-2",fromMe=true,timestamp=At,body="无法验证去向"}
        };
        var old=await client.Messages(Me,ChatId,0,10,default);
        Check(old.Rows.Single().Id=="true_"+ChatId+"_true_echo-1" && old.Invalid==1,
            "旧版带方向的短编号仍需验证聊天对象");

        handler.Messages=new object[]{
            new {id="M",from=ChatId,fromMe=false,timestamp=At,body="媒体说明",hasMedia=true},
            new {id="M",from=ChatId,fromMe=false,timestamp=At,body="图片",type="image"},
            new {id="M",from="12025550102@g.us",fromMe=false,timestamp=At,body="群聊"},
            new {id="M",from="12025550102@lid",fromMe=false,timestamp=At,body="未知"},
            new {id="M",from=ChatId,fromMe=false,timestamp=At,body="群成员",participant=OtherId},
            new {id="M",from=OtherId,fromMe=false,timestamp=At,body="错人"},
            new {id="M",from=ChatId,to=OtherId,fromMe=false,timestamp=At,body="错账号"},
            new {id="M",fromMe=false,timestamp=At,body="无对方"},
            new {id="M",from=ChatId,timestamp=At,body="方向不明"},
            new {id="true_"+ChatId+"_M",from=ChatId,fromMe=false,timestamp=At,body="方向冲突"},
            new {id="false_"+OtherId+"_M",from=ChatId,fromMe=false,timestamp=At,body="编号与目标冲突"},
            new {id="M",from=ChatId,fromMe=false,body="缺时间"},
            new {id="M",from=ChatId,fromMe=false,timestamp="2026-01-01 02:03:04",body="缺时区"},
            new {id="M",from=ChatId,fromMe=false,timestamp=long.MaxValue,body="异常时间"},
            new {id="M",from=ChatId,fromMe=false,timestamp=At,body=new string('x',16001)}
        };
        var refused=await client.Messages(Me,ChatId,0,25,default);
        Check(refused.RawCount==15 && refused.Rows.Length==0 && refused.Skipped==5 && refused.Invalid==10,
            "媒体、非私聊、身份与时序异常不得误入");
        Check(handler.Safe,"所有请求发送到本机指定端口，使用只读 GET 和请求头密钥");

        await Failures();
        await MediaFailures();
        await Pairing();
        await Actions();
    }

    static async Task MediaFailures()
    {
        var handler=new Fake();
        using var client=new WahaClient(3210,Session,Secret,handler,TimeSpan.FromSeconds(2));
        var text=new {id="text",from=ChatId,fromMe=false,timestamp=At,body=Original};
        var detail=new {id="detail",to=ChatId,fromMe=true,timestamp=At,hasMedia=true,ack=3};
        var file=new {id="file",from=ChatId,fromMe=false,timestamp=At,hasMedia=true,
            media=new {mimetype="text/plain",url="http://localhost:3210/api/files/"+Session+"/file.txt"}};
        handler.Messages=new object[]{detail,file,text};
        int status=503;
        using var stop=new CancellationTokenSource();
        handler.Reply=async (request,ct)=>{
            var path=request.RequestUri!.AbsolutePath;
            if(path==Probe)return Json(handler.SessionData);
            if(path.EndsWith("/messages"))return Json(handler.Messages);
            if(status==0)await Task.Delay(Timeout.Infinite,ct);
            if(status==1)stop.Cancel();
            return new((HttpStatusCode)status);
        };
        Task<WahaClient.Page<WahaClient.Message>> Read()=>client.Messages(Me,ChatId,0,10,stop.Token,media:true);
        var page=await Read();
        Check(page.RawCount==3 && page.Invalid==1 && client.MediaIssues==2 &&
            page.Rows is [{ReceiptOnly:true,Ack:3},{Body:Original}] &&
            handler.Paths.Any(p=>p.EndsWith("downloadMedia=true")) && handler.Paths.Any(p=>p.EndsWith("/file.txt")),
            "单个详情或文件 503 不影响同页文字和已知回执");
        foreach(int denied in new[]{401,403,429})
        {
            status=denied;
            await Reject(Read,status==429?"频繁":"拒绝访问");
        }
        status=0;
        handler.Messages=new object[]{text,file,file,file,file};
        page=await Read();
        Check(page.RawCount is >=2 and <5 && page.Rows.Single().Body==Original && page.Invalid==page.RawCount-1 &&
            client.MediaIssues==2+page.Invalid && handler.Paths.Last()==Probe,"连续附件超时按已消费的前缀推进并复核身份");
        status=1;
        try { await Read(); throw new Exception("未取消附件下载"); }
        catch(OperationCanceledException e) when(e.CancellationToken==stop.Token) { }
    }

    static async Task Actions()
    {
        var handler=new Fake {AllowPosts=true};
        using var client=new WahaClient(3210,Session,Secret,handler);
        var working=new WahaClient.State("WORKING",Me);
        var missing=new WahaClient.State("MISSING","");
        var stopped=new WahaClient.State("STOPPED","");
        var state=missing;
        var after=working;
        var posts=new List<(string path,JsonElement body)>();
        const string id="true_"+ChatId+"_S1";
        Func<HttpResponseMessage> reply=()=>Json(new {id,timestamp=At,ackName="SERVER"});
        handler.Reply=async (request,ct)=>{
            if(request.Method==HttpMethod.Get && request.RequestUri!.PathAndQuery==Probe)
                return state==missing?new(HttpStatusCode.NotFound):Json(new {
                    name=Session,status=state.Status,me=state.Me==""?null:new {id=state.Me[1..]+"@c.us"}
                });
            if(request.Method!=HttpMethod.Post) throw new Exception("unexpected read");
            var data=request.Content==null?default:JsonSerializer.Deserialize<JsonElement>(
                await request.Content.ReadAsByteArrayAsync(ct));
            posts.Add((request.RequestUri!.PathAndQuery,data));
            state=after;
            return reply();
        };
        Check(await client.Inspect(default)==missing,"仅探测可把 404 识别为未创建");
        await Reject(()=>client.Session(default),"找不到");
        await Reject(()=>client.Control("create",missing,false,default),"确认");
        await Reject(()=>client.Control("stop",working,true,default),"身份");
        await Reject(()=>client.Control("delete",missing,true,default),"状态");
        Check(posts.Count==0,"没有许可、会话变更或操作不支持时禁止写入");
        foreach(var op in new[]{"create","stop","start","restart","logout"})
        {
            after=op is "stop" or "logout"?stopped:working;
            var count=posts.Count;
            var observed=await client.Control(op,state,true,default);
            Check(observed==after && posts.Count==count+1 &&
                posts[^1].path==(op=="create"?"/api/sessions":Probe+"/"+op),"按确认的会话操作一次并重新核对");
            if(op=="create")Check(posts[^1].body.GetProperty("name").GetString()==Session &&
                posts[^1].body.GetProperty("start").GetBoolean(),"创建会话的名称及启动选项");
        }
        posts.Clear();
        Task<WahaClient.Sent> Send()=>client.Send(Me,Peer,Original,"",null,true,default);
        await Reject(Send,"身份");
        state=after=working;
        await Reject(()=>client.Send(Me,Peer,Original,"",null,false,default),"确认");
        await Reject(()=>client.Send(Me,Me,Original,"",null,true,default),"号码");
        await Reject(()=>client.Send(Me,Peer,"","../f.pdf",[1],true,default),"附件");
        Check(posts.Count==0,"未经确认、错误账号或非法附件不能发送");
        var sent=await Send();
        var text=posts.Single();
        Check(sent==new WahaClient.Sent(id,At,1) && !sent.ToString().Contains(ChatId) &&
            text.path=="/api/sendText" && text.body.GetProperty("session").GetString()==Session &&
            text.body.GetProperty("chatId").GetString()==ChatId && text.body.GetProperty("text").GetString()==Original &&
            !text.body.GetProperty("linkPreview").GetBoolean(),"文字保留原文和目标，回执必须对应当前会话");
        foreach(var (file,caption,path) in new[]{("附件.pdf",Original,"sendFile"),("照片.jpg","图片","sendImage"),
            ("语音.wav","","sendVoice"),("音乐.mp3","说明","sendFile")})
        {
            byte[] bytes=[8,1,3,5];
            await client.Send(Me,Peer,caption,file,bytes,true,default);
            var post=posts[^1];
            var payload=post.body.GetProperty("file");
            Check(post.path=="/api/"+path && payload.GetProperty("filename").GetString()==file &&
                payload.GetProperty("data").GetBytesFromBase64().SequenceEqual(bytes) && !payload.TryGetProperty("url",out _) &&
                (path=="sendVoice"?post.body.GetProperty("convert").GetBoolean():
                    post.body.GetProperty("caption").GetString()==caption),"单次附件请求、语音转换与说明");
        }
        Check(posts.Count==5,"每次操作只发一个请求");
        reply=()=>new(HttpStatusCode.Forbidden);
        await Reject(Send,"拒绝");
        reply=()=>Json(new {id,ack=-1});
        await Reject(Send,"发送失败");
        async Task Unknown()
        {
            int count=posts.Count;
            try { await Send();throw new Exception("未识别发送结果不明"); }
            catch(WahaClient.Uncertain e)
            {
                Check(posts.Count==count+1 && !e.ToString().Contains(Secret),"结果未知不重试、不泄漏");
            }
        }
        foreach(var bad in new Func<HttpResponseMessage>[] {
            ()=>throw new HttpRequestException(Secret),()=>new(HttpStatusCode.BadGateway),
            ()=>new(HttpStatusCode.NoContent),()=>Json(new {id="true_"+OtherId+"_S1"}),
            ()=>Json(new {id="false_"+ChatId+"_S1"}),()=>Json(new {id,session="another"})
        }) { reply=bad; await Unknown(); }
        reply=()=>Json(new {id});
        after=new("WORKING","+12025550109");
        await Unknown();
        try { await Send();throw new Exception("错误登录身份"); }
        catch(WahaClient.IdentityMismatch) { }
        handler.Reply=(_,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        try { await client.Inspect(default);throw new Exception("只读故障应可重试"); }
        catch(WahaClient.Transient) { }
        Check(handler.Safe,"所有会话及发送请求保持本机、密钥仅存请求头");
    }

    static async Task Pairing()
    {
        var handler=new Fake();
        using var client=new WahaClient(3210,Session,Secret,handler);
        var waiting=new {name=Session,status="SCAN_QR_CODE"};
        var png=Convert.FromBase64String(Pixel);
        const string image="data:image/png;base64,"+Pixel;
        static HttpResponseMessage Binary(byte[] data,string mime="image/png")=>new() {
            Content=new ByteArrayContent(data){Headers={ContentType=new(mime)}}
        };
        void Setup(Func<HttpResponseMessage> reply,object? after=null)
        {
            handler.Paths.Clear();
            handler.Reply=(request,_)=>Task.FromResult(request.RequestUri!.PathAndQuery switch {
                Probe=>Json(handler.Paths.Count==1?waiting:after??waiting),
                Qr=>reply(),
                _=>throw new Exception("unexpected test endpoint")
            });
        }
        foreach(var status in new[]{"WORKING","STOPPED","STARTING","FAILED"})
        {
            handler.Paths.Clear();
            handler.SessionData=new {name=Session,status,me=new {id=SelfId}};
            await Reject(()=>client.PairingCode(default),"未在等待扫码");
            Check(handler.Paths.SequenceEqual([Probe]),"未进入扫码状态时只读取会话");
        }
        foreach(var response in new Func<HttpResponseMessage>[] {
            ()=>Json(new {data=Pixel,mimetype="image/png"}),()=>Json(new {data=image}),()=>Json(Pixel),
            ()=>new(){Content=new StringContent(Pixel)},()=>new(){Content=new StringContent(image)},
            ()=>Binary(png),()=>Binary(png,"application/octet-stream")
        })
        {
            Setup(response);
            Check(await client.PairingCode(default)==image && handler.Paths.SequenceEqual([Probe,Qr,Probe]),
                "本机 PNG 配对码只在扫码状态前后相符时可显示");
        }
        Setup(()=>Binary(png),Working());
        await Reject(()=>client.PairingCode(default),"扫码状态已变化");
        Setup(()=>Binary(png),new {name=Session,status="SCAN_QR_CODE",me=new {id=SelfId}});
        await Reject(()=>client.PairingCode(default),"扫码状态已变化");
        Setup(()=>Binary(png),new {name="other",status="SCAN_QR_CODE"});
        await Reject(()=>client.PairingCode(default),"身份");
        var wide=(byte[])png.Clone();
        wide[18]=9;
        var flat=(byte[])png.Clone();
        flat[23]=0;
        foreach(var response in new Func<HttpResponseMessage>[] {
            ()=>Json(new {data=Pixel,mimetype="image/svg+xml"}),()=>Json(new {data="data:image/jpeg;base64,"+Pixel}),
            ()=>Json(new {data="http://example.invalid/"+Secret}),()=>Json(new {data="not a valid image"}),
            ()=>Binary(png,"image/jpeg"),()=>Binary("<svg/>"u8.ToArray(),"image/svg+xml"),
            ()=>Binary(wide),()=>Binary(flat),()=>Binary(png[..^1]),()=>Binary([..png,1]),
            ()=>Binary(png[1..]),()=>Binary(new byte[262145])
        })
        {
            Setup(response);
            await Reject(()=>client.PairingCode(default),"PNG");
            Check(handler.Paths.SequenceEqual([Probe,Qr]),"拒绝其他格式和不完整图片，不跟随返回的地址");
        }
        Setup(()=>new(){Content=new StreamContent(new SyntheticStream(new byte[512*1024+1]))});
        await Reject(()=>client.PairingCode(default),"上限");
        foreach(var status in new[]{401,403,302,307,500})
        {
            Setup(()=>new((HttpStatusCode)status) {
                Headers={Location=new Uri("http://example.invalid/")},Content=new StringContent(Pixel+Secret)
            });
            await Reject(()=>client.PairingCode(default),"WAHA");
            Check(handler.Paths.SequenceEqual([Probe,Qr]),"配对码拒绝及重定向不会触发其他请求");
        }
        using var stop=new CancellationTokenSource();
        handler.Paths.Clear();
        handler.Reply=async (request,ct)=>{
            if(request.RequestUri!.PathAndQuery==Probe) return Json(waiting);
            stop.Cancel();
            await Task.Delay(Timeout.Infinite,ct);
            return Binary(png);
        };
        try { await client.PairingCode(stop.Token); throw new Exception("未取消配对码读取"); }
        catch(OperationCanceledException e) when(e.CancellationToken==stop.Token) { }
        Check(handler.Paths.SequenceEqual([Probe,Qr]) && handler.Safe,"配对读取取消后无额外请求且仅使用授权 GET");
    }

    sealed class SyntheticStream(byte[] buffer,bool wait=false):MemoryStream(buffer)
    {
        public override bool CanSeek=>false;
        public override async ValueTask<int> ReadAsync(Memory<byte> memory,CancellationToken token=default)
        {
            if(wait) await Task.Delay(Timeout.Infinite,token);
            return await base.ReadAsync(memory,token);
        }
    }

    static async Task Failures()
    {
        var handler=new Fake();
        using var client=new WahaClient(3210,Session,Secret,handler);
        int probe=0;
        handler.Reply=(request,_)=>Task.FromResult(request.RequestUri!.AbsolutePath==Probe
            ? Json(Working(++probe==1?SelfId:OtherId)) : Json(new[]{new {id=ChatId}}));
        await Reject(()=>client.Chats(Me,0,10,default),"身份");
        Check(handler.Paths.Count==3,"中途身份更换后丢弃整页");
        handler.Paths.Clear();
        await Reject(()=>client.Messages(Me,ChatId,0,10,default),"身份");
        Check(handler.Paths.SequenceEqual([Probe]),"身份错误时不得查询会话内容");

        foreach(var status in new[]{206,301,302,307,308,401,403,404,429,500})
        {
            handler.Paths.Clear();
            handler.Reply=(_,_)=>Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) {
                Headers={Location=new Uri("http://example.invalid/")},
                Content=new StringContent(Secret+Original+ChatId)
            });
            await Reject(()=>client.Session(default),"WAHA");
            Check(handler.Paths.SequenceEqual([Probe]),"拒绝重定向及异常响应");
        }
        handler.Reply=(_,_)=>throw new HttpRequestException(Secret+ChatId);
        await Reject(()=>client.Session(default),"无法读取");
        handler.Reply=(_,_)=>Task.FromResult(new HttpResponseMessage {
            Content=new StringContent("{\"name\":\"desk-1\",\"name\":\""+Secret+"\"}")
        });
        await Reject(()=>client.Session(default),"格式");
        handler.Reply=(_,_)=>Task.FromResult(new HttpResponseMessage {
            Content=new StringContent("{}"){Headers={ContentLength=400000}}
        });
        await Reject(()=>client.Session(default),"上限");
        handler.Reply=(_,_)=>Task.FromResult(new HttpResponseMessage {
            Content=new StreamContent(new SyntheticStream(new byte[256*1024+1]))
        });
        await Reject(()=>client.Session(default),"上限");
        handler.Reply=(_,_)=>Task.FromResult(new HttpResponseMessage {
            Content=new StringContent("{}"){Headers={ContentLength=10}}
        });
        await Reject(()=>client.Session(default),"不完整");
        handler.Reply=(_,_)=>Task.FromResult(new HttpResponseMessage {
            Content=new StringContent("{}"){Headers={ContentRange=new System.Net.Http.Headers.ContentRangeHeaderValue(0,1,10)}}
        });
        await Reject(()=>client.Session(default),"不完整");
        using var stop=new CancellationTokenSource();
        handler.Reply=async (_,ct)=>{
            stop.Cancel();
            await Task.Delay(Timeout.Infinite,ct);
            return Json(Working());
        };
        try { await client.Session(stop.Token); throw new Exception("WAHA 取消操作未生效"); }
        catch(OperationCanceledException e) when(e.CancellationToken==stop.Token) { }
        Check(handler.Safe,"异常处理不外发");
        using var slow=new WahaClient(3210,Session,Secret,new Fake {
            Reply=(_,_)=>Task.FromResult(new HttpResponseMessage {
                Content=new StreamContent(new SyntheticStream([],wait:true))
            })
        },TimeSpan.FromMilliseconds(80));
        await Reject(()=>slow.Session(default),"超时");
        var blocked=new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hung=new WahaClient(3210,Session,Secret,new Fake {
            Reply=(_,_)=>blocked.Task
        },TimeSpan.FromMilliseconds(80));
        try { await Reject(()=>hung.Session(default).WaitAsync(TimeSpan.FromSeconds(4)),"超时"); }
        finally { blocked.TrySetCanceled(); }
    }
}
