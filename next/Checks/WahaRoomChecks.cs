using System.Net;
using System.Text;
using System.Text.Json;

namespace Nexus;

public static class WahaRoomChecks
{
    const string Me="+12025550101",Self="12025550101:3@s.whatsapp.net",Peer="12025550102@c.us";
    const string Group="12025550190-123456789@g.us",Other="120363000000000001@g.us";
    const string In="false_"+Group+"_MSG_ONE",Out="true_"+Group+"_SECOND";
    const string Body="  群聊原文 👋\r\n第二行\t ";
    const long At=1_730_000_000;

    static void Check(bool ok,string message)
    {
        if(!ok) throw new Exception("WAHA 群消息校验失败："+message);
    }

    // All responses, including session changes and transport failures, stay in memory.
    sealed class Handler:HttpMessageHandler
    {
        internal int Probes,Reads,Posts,Offset,SwitchAt;
        internal object[] Rows=[];
        internal object Receipt=new {id=Out,fromMe=true,from=Self,to=Group,body=Body,timestamp=At,ackName="SERVER"};
        internal HttpStatusCode Status=HttpStatusCode.OK;
        internal Exception? Error;
        internal string Account=Self;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var uri=request.RequestUri!;
            Check(uri.Host=="127.0.0.1" && uri.Port==3210 && request.Headers.GetValues("X-Api-Key").Single()=="memory-secret",
                "本机请求与密钥");
            static HttpResponseMessage Json(object value,HttpStatusCode status=HttpStatusCode.OK)=>new(status) {
                Content=new StringContent(JsonSerializer.Serialize(value),Encoding.UTF8,"application/json")
            };
            if(request.Method==HttpMethod.Get)
            {
                if(uri.PathAndQuery=="/api/sessions/room")
                {
                    string id=++Probes==SwitchAt?Peer:Account;
                    return Json(new {name="room",status="WORKING",me=new {id}});
                }
                Reads++;
                Check(uri.PathAndQuery==$"/api/room/chats/{Uri.EscapeDataString(Group)}/messages?limit=30&offset={Offset}&downloadMedia=false",
                    "按完整群编号分页且不下载媒体");
                return Json(Rows,Status);
            }
            Posts++;
            Check(request.Method==HttpMethod.Post && uri.PathAndQuery=="/api/sendText","只发送单条文字");
            using var doc=JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            var body=doc.RootElement;
            Check(body.EnumerateObject().Count()==4 && body.GetProperty("session").GetString()=="room" &&
                body.GetProperty("chatId").GetString()==Group && body.GetProperty("text").GetString()==Body &&
                !body.GetProperty("linkPreview").GetBoolean(),"群发送参数");
            if(Error!=null) throw Error;
            return Json(Receipt,Status);
        }
    }

    static async Task Reject(Func<Task> run,bool uncertain=false)
    {
        try { await run(); }
        catch(WahaClient.Failure e)
        {
            Check((e is WahaClient.Uncertain)==uncertain && e.InnerException==null &&
                !e.Message.Contains(Body) && !e.Message.Contains(Group) && !e.Message.Contains("memory-secret"),"错误性质或隐私");
            return;
        }
        throw new Exception("未拒绝异常群请求。");
    }

    public static async Task Run()
    {
        var api=new Handler();
        using var client=new WahaClient(3210,"room","memory-secret",api);
        Task<WahaClient.Page<WahaClient.RoomMessage>> Read()=>client.RoomMessages(Me,Group,api.Offset,30,default);
        Task<WahaClient.Sent> Send()=>client.SendRoom(Me,Group,Body,true,default);
        await Reject(()=>client.RoomMessages(Me,"../"+Group,0,30,default));
        await Reject(()=>client.SendRoom(Me,Peer,Body,true,default));
        await Reject(()=>client.SendRoom(Me,Group,Body,false,default));
        await Reject(()=>client.SendRoom(Me,Group,new string('文',1025),true,default,filename:"文.txt",attachment:[65]));
        foreach(var text in new[]{" ",new string('x',16001),"x\0x"})
            await Reject(()=>client.SendRoom(Me,Group,text,true,default));
        Check(api.Probes+api.Reads+api.Posts==0,"无效请求在访问前拦截");
        var key=new {remoteJid=Group,fromMe=false,id="MSG_ONE",participant="12025550102:2@s.whatsapp.net"};
        var member=new {user="12025550102",server="c.us",_serialized=Peer};
        api.Rows=[
            new {id=In+"_"+Peer,from=Group,to=Self,author=member,body=Body,timestamp=At*1000,ack=3,_data=new {key}},
            new {id="LID",chatId=Group,fromMe=false,participant="101@lid",body=Body,timestamp=At},
            new {id=new {remote=Group,fromMe=true,id="SECOND",_serialized=Out+"_"+Self},type="chat",from=Self,
                to=Group,body=Body,timestamp=At,ack=3,ackName="READ"},
            new {type="image",hasMedia=true,body=Body},new {type="notification"},
            new {id=In,author=Peer,body=Body,timestamp=At,_data=new {message=new {imageMessage=new {caption=Body}}}},
            new {id=In,author=Peer,body=Body,timestamp=At,_data=new {message=new {viewOnceMessageV2=new {}}}}
        ];
        var first=await Read();
        Check(first is {RawCount:7,Skipped:4,Invalid:0,Rows.Length:3} && api.Probes==2,"分页数量及身份复核");
        Check(first.Rows[0]==new WahaClient.RoomMessage(In,Body,false,At,"+12025550102") &&
            first.Rows[1].Sender=="101@lid" && first.Rows[2]==new WahaClient.RoomMessage(Out,Body,true,At,Me,3),
            "群发言人、号码、消息编号与回执");
        Check(first.Fingerprint==(await Read()).Fingerprint && !first.Rows[0].ToString().Contains(Body),"重读同页与日志脱敏");
        api.Offset=first.RawCount;
        api.Rows=[new {id=In,participant=Peer,body=Body,timestamp=At}];
        var next=await Read();
        Check(next.Rows.Single()==first.Rows[0] && next.Fingerprint!=first.Fingerprint,"有无发言人后缀按同一条消息处理");
        api.Rows=[
            new {id=In,participant=Peer,timestamp=At,_data=new {message=new {conversation=Body}}},
            new {id=Out,timestamp=At,_data=new {message=new {ephemeralMessage=new {message=new {extendedTextMessage=new {text=Body}}}}}},
            new {id=In,participant=Peer,timestamp=At,body=Body,
                _data=new {message=new {ephemeralMessage=new {message=new {imageMessage=new {caption=Body}}}}}}
        ];
        var native=await Read();
        Check(native is {Skipped:1,Invalid:0,Rows.Length:2} && native.Rows[0]==first.Rows[0] &&
            native.Rows[1]==new WahaClient.RoomMessage(Out,Body,true,At,Me),"读取原生群文字与扩展文字，排除内嵌媒体说明");
        api.Rows=[
            new {id=Out,body=Body,ack=2,type="video"},
            new {id=Out,body=Body,ack=3,_data=new {message=new {documentWithCaptionMessage=new {caption=Body}}}},
            new {id=In,participant=Peer,body=Body,ack=3,type="video"},
            new {id=Out,to=Other,body=Body,ack=3,type="document"}
        ];
        var media=await Read();
        Check(media is {Skipped:2,Invalid:0,Rows.Length:2} && media.Rows.All(r=>r is {Id:Out,FromMe:true,ReceiptOnly:true,Body:""}) &&
            media.Rows[0].Ack==2 && media.Rows[1].Ack==3,"未标 hasMedia 的群附件仅采集本账号、本群回执，不采集说明");
        api.Rows=[
            new {id=In,participant=Peer,from=Other,body=Body,timestamp=At},
            new {id=In,participant=Peer,body=Body,timestamp=At,_data=new {key=new {remoteJid=Other}}},
            new {id=In,participant=Peer,body=Body,timestamp=At,_data=new {key=new {id="MISMATCH"}}},
            new {id=In+"_"+Self,participant=Peer,body=Body,timestamp=At},
            new {id=In+"_123@lid",participant="124@lid",body=Body,timestamp=At},
            new {id=In,participant=Peer,session="other",body=Body,timestamp=At},
            new {id=In,participant=Peer,fromMe=true,body=Body,timestamp=At},
            new {id=In,author=Self,body=Body,timestamp=At},new {id=In,body=Body,timestamp=At},
            new {id=In,from=Peer,to=Self,body=Body,timestamp=At},
            new {id="unbound",fromMe=false,participant=Peer,body=Body,timestamp=At},
            new {id="false_"+Other+"_ONE",participant=Peer,chatId=Group,body=Body,timestamp=At},
            new {id=In,author=Peer,body=Body,timestamp=0},new {id=In,author=Peer,body=" ",timestamp=At},
        ];
        var bad=await Read();
        Check(bad.Invalid==api.Rows.Length && bad.Rows.Length==0,"拒绝跨群、串号、身份冲突及缺失信息");
        api.SwitchAt=api.Probes+2;
        await Reject(Read);
        api.Account=Peer;
        await Reject(Send);
        Check(api.Posts==0,"换号后不发送");
        api.Account=Self;
        Check(await Send()==new WahaClient.Sent(Out,At,1) && api.Posts==1,"群发送回执");
        int posts=api.Posts;
        async Task Failed(bool unknown=true)
        {
            await Reject(Send,unknown);
            Check(api.Posts==++posts,"失败或未知结果不得自动重发");
        }
        api.SwitchAt=api.Probes+2;
        await Failed();
        foreach(var response in new object[]{new {id=Out,to=Other},new {id=Out,session="other"},new {id=In,participant=Peer},
            new {id=Out,body="other"},new {id=Out,participant=Peer},new {id="bare",fromMe=true},
            new {id=Out,ack=-1,ackName="READ"},new {}})
        {
            api.Receipt=response;
            await Failed();
        }
        api.Receipt=new {id=Out,ack=-1};
        await Failed(false);
        api.Status=HttpStatusCode.Forbidden;
        await Failed(false);
        api.Status=HttpStatusCode.BadGateway;
        await Failed();
        api.Status=HttpStatusCode.Redirect;
        await Failed();
        api.Error=new HttpRequestException("memory-secret "+Body);
        await Failed();
        api.Error=new TaskCanceledException();
        await Failed();
    }
}
