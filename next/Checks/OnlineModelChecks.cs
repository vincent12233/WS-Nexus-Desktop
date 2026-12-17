using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static class OnlineModelChecks
{
    const string Key="sk-teamo-fake-1234";
    const string Reply="仅供核对的合成译文";

    static void Check(bool ok,string label)
    {
        if(!ok) throw new Exception("在线模型模拟检查失败 · "+label);
    }

    static void Reject(Action run,string label)
    {
        try { run(); }
        catch(Exception e) when(e is ArgumentException or InvalidOperationException)
        {
            Check(!e.Message.Contains(Key),"错误提示泄露密钥");
            return;
        }
        throw new Exception("在线模型未拦截 · "+label);
    }

    // Terminal handler: no listener, network socket, provider credentials or customer data.
    sealed class Fake : HttpMessageHandler
    {
        internal int Count;
        internal JsonElement Expected;
        internal bool Hold;
        internal CancellationToken Pending;
        internal HttpStatusCode Status=HttpStatusCode.OK;
        internal string Answer=Reply;
        internal string Base="https://api.teamorouter.com/v1/",Secret=Key;
        internal bool ListOnly,Responses;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Count++;
            Check(request.Headers.Authorization?.ToString()=="Bearer "+Secret,"只用本次密钥");
            if(ListOnly)
            {
                Check(request.Method==HttpMethod.Get && request.RequestUri?.AbsoluteUri==Base+"models" &&
                    request.Content==null,"查询模型不带私聊和正文");
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content=JsonContent.Create(new {data=new[]{new {id="test"},new {id="test"},new {id=Secret},new {id="bad name"}}})
                };
            }
            Check(request.Method==HttpMethod.Post && request.RequestUri?.AbsoluteUri==
                Base+(Responses?"responses":"chat/completions"),"限定 HTTPS 地址");
            var body=await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Check(JsonElement.DeepEquals(body,Expected),"仅提交已核对的原文和指令");
            if(Hold)
            {
                Pending=ct;
                await Task.Delay(Timeout.Infinite,ct);
            }
            if(Responses)return new HttpResponseMessage(Status) {
                Content=JsonContent.Create(new {status="completed",output=new object[]{
                    new {type="reasoning"},new {type="message",role="assistant",content=new[]{new {type="output_text",text=Answer}}}
                }})
            };
            var response=new HttpResponseMessage(Status) {
                Content=JsonContent.Create(new {choices=new[]{new {
                    finish_reason="stop",message=new {role="assistant",content=Answer}
                }}})
            };
            if(Status==HttpStatusCode.Redirect) response.Headers.Location=new Uri("https://blocked.invalid/");
            return response;
        }
    }

    public static void Run(SqliteConnection db)
    {
        using var fake=new Fake();
        var client=new Assistant.LocalModel(fake);
        var sql=new ModuleDb(db);
        JsonElement A(string op,object args)=>JsonSerializer.SerializeToElement(
            Assistant.Run(db,"assistant."+op,JsonSerializer.SerializeToElement(args)));
        JsonElement W(string op,object args)=>JsonSerializer.SerializeToElement(
            Workspace.Run(db,"workspace."+op,JsonSerializer.SerializeToElement(args)));
        JsonElement M(string op,object args)
        {
            var result=JsonSerializer.SerializeToElement(client.Run(db,"model."+op,JsonSerializer.SerializeToElement(args)));
            Check(!result.GetRawText().Contains(Key),"返回内容泄露密钥");
            return result;
        }

        const string account="A",phone="+12025550131",model="TeamoRouter 在线 / test";
        var threadId=Fixtures.Customer(db,new {account,phone,name="合成客户"}).Int("threadId");
        var messageId=W("record",new {threadId,text="translate me",outgoing=false}).Int("id");
        W("draft",new {threadId,text="未选择的草稿"});
        var original=W("thread",new {threadId});
        var input=new {threadId,messageId,model,mode="翻译",prompt="翻译为中文"};
        Reject(()=>A("preview",input),"未授权私聊");
        A("authorize",new {account,model=true});
        Reject(()=>A("preview",new {model,mode="通用问答",prompt="问题"}),"非私聊");
        var preview=A("preview",input);
        var id=A("request",new {threadId,messageId,model,input.mode,input.prompt,preview,confirmed=true}).Int("id");
        var task=new {id,threadId};
        Reject(()=>A("replyFile",new {id,threadId,op="export"}),"在线请求导出为离线文件");
        JsonElement State()=>A("requests",new {threadId}).GetProperty("rows")[0];
        JsonElement Start(string token,string secret=Key,bool confirm=true,bool confirmRemote=true)=>
            M("start",new {id,threadId,token,secret,confirm,confirmRemote,retryLocal=true});
        var plan=M("preview",task);
        var token=plan.Text("token");
        Check(plan.Flag("remote")&&plan.Text("model")=="test"&&plan.Text("text").Contains("translate me")&&
            !plan.GetRawText().Contains(phone)&&!plan.Text("text").Contains("未选择的草稿"),"预览范围");
        fake.Expected=JsonSerializer.SerializeToElement(new {model="test",stream=false,messages=new[]{
            new {role="system",content=plan.Text("instruction")},new {role="user",content=plan.Text("text")}
        }});
        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES($p0,'test')",phone[1..]);
        Reject(()=>Start(token),"号码另一种写法已全局排除");
        sql.Exec("DELETE FROM crm_excluded WHERE phone=$p0",phone[1..]);
        Reject(()=>Start(token,confirm:false),"跳过确认");
        Reject(()=>Start(token,confirmRemote:false),"跳过在线授权");
        Reject(()=>Start(token,""),"空密钥");
        Reject(()=>Start(token,"invalid"),"错密钥格式");
        Reject(()=>Start("stale"),"失效预览");
        Reject(()=>M("start",new {id,threadId,token,confirm=true,port=1234}),"在线请求改投本机");
        Check(fake.Count==0,"确认前零调用");

        foreach(var status in new[]{HttpStatusCode.Redirect,HttpStatusCode.Unauthorized,HttpStatusCode.TooManyRequests,HttpStatusCode.OK})
        {
            fake.Status=status;
            fake.Answer=status==HttpStatusCode.OK?Key:Reply;
            int before=fake.Count;
            var job=Start(token);
            var result=M("poll",job);
            Check(result.Text("error")!=""&&State().Text("status")=="处理失败"&&fake.Count==before+1,"拒绝重定向、鉴权失败、在线自动重试和密钥回显");
            Reject(()=>M("poll",job),"重复完成");
            A("replyFile",new {id,threadId,op="retry"});
            Reject(()=>Start(token),"重试必须重新预览");
            token=M("preview",task).Text("token");
        }
        fake.Answer=Reply;
        var done=M("poll",Start(token));
        Check(done.Text("error")=="" && State().Text("status")=="待核对" && State().Text("answer")==Reply &&
            fake.Count==5 && JsonElement.DeepEquals(original,W("thread",new {threadId})),"一次调用，原会话与草稿不变");

        A("replyFile",new {id,threadId,op="reject"});
        id=A("request",new {threadId,messageId,model,input.mode,input.prompt,preview,confirmed=true}).Int("id");
        fake.Hold=true;
        token=M("preview",new {id,threadId}).Text("token");
        var stopped=Start(token);
        M("stop",stopped);
        Check(fake.Pending.IsCancellationRequested && State().Text("status")=="待接入","主动停止保留请求");
        Reject(()=>Start(token),"已停止任务不能重复提交旧预览");
        var pending=Start(M("preview",new {id,threadId}).Text("token"));
        Check(M("poll",pending).Text("phase")=="waiting","在途请求");
        A("authorize",new {account,model=false});
        Reject(()=>M("poll",pending),"撤权后拒绝保存");
        Check(fake.Pending.IsCancellationRequested && fake.Count==7 && State().Text("status")=="已撤销" &&
            State().Text("answer")=="","撤权立即取消在途请求");
        Check(sql.Id("SELECT count(*) FROM as_request WHERE instr(model||prompt||context||answer||ticket,$p0)",Key)==0 &&
            sql.Id("SELECT count(*) FROM ws_activity WHERE instr(verb||detail,$p0)",Key)==0 &&
            sql.Id("SELECT count(*) FROM as_defaults WHERE instr(model||language,$p0)",Key)==0,"请求、日志和默认设置不留密钥");

        fake.Hold=false;
        var providers=M("providers",new {});
        Check(providers.GetArrayLength()==5,"服务商清单");
        JsonElement Lookup(string provider,string secret,string confirmHost="")=>
            M("discover",new {confirm=true,confirmRemote=true,provider,secret,threadId,confirmHost});
        Reject(()=>Lookup("OpenAI","sk-proj-fixture"),"撤权后查询模型");
        A("authorize",new {account,model=true});
        Reject(()=>Lookup("https://invalid.example","sk-fixture"),"自定义地址");
        Reject(()=>Lookup("DeepSeek","gsk_fixture"),"密钥发往错误的服务商");
        Reject(()=>Lookup("OpenAI",Key,"api.openai.com"),"路由密钥不能发给其他服务商");
        Reject(()=>Lookup("DeepSeek","sk-proj-fixture","api.deepseek.com"),"OpenAI 项目密钥不能交给其他服务商");
        Reject(()=>Lookup("DeepSeek","sk-svcacct-fixture","api.deepseek.com"),"OpenAI 服务密钥不能交给其他服务商");
        Reject(()=>Lookup("OpenAI","sk-admin-fixture","api.openai.com"),"不能使用管理密钥");
        Reject(()=>Lookup("OpenAI","sk-fixture"),"不明确的密钥需要确认服务商");
        Reject(()=>Lookup("DeepSeek","sk-fixture","api.openai.com"),"不能沿用其他域名确认");
        Check(fake.Count==7,"未授权的列表查询没有调用");
        foreach(var (name,url,key) in new[]{
            ("TeamoRouter","https://api.teamorouter.com/v1/",Key),
            ("OpenAI","https://api.openai.com/v1/","sk-proj-fixture"),
            ("DeepSeek","https://api.deepseek.com/","sk-fixture"),
            ("Groq","https://api.groq.com/openai/v1/","gsk_fixture"),
            ("Gemini","https://generativelanguage.googleapis.com/v1beta/openai/","AIzaFixture")
        })
        {
            int before=fake.Count;
            fake.Secret=key;fake.Base=url;fake.ListOnly=true;
            var confirmHost=name=="DeepSeek"?new Uri(url).Host:"";
            var list=M("poll",Lookup(name,key,confirmHost)).GetProperty("models");
            Check(list.GetArrayLength()==1&&list[0].GetString()=="test","服务商模型去重并排除密钥");
            fake.ListOnly=false;
            var selected=name+" 在线 / test";
            Reject(()=>A("defaults",new {model=key,language="中文",save=true}),"默认模型误填密钥");
            Reject(()=>A("preview",new {model=name+" 在线 / "+key,threadId,messageId,input.mode,input.prompt}),"模型误填密钥");
            Reject(()=>A("preview",new {model=selected,mode="通用问答",prompt="问题"}),"扩大范围");
            var range=A("preview",new {model=selected,threadId,messageId,input.mode,input.prompt});
            id=A("request",new {threadId,messageId,model=selected,input.mode,input.prompt,preview=range,confirmed=true}).Int("id");
            var p=M("preview",new {threadId,id});
            Check(p.Text("provider")==name&&p.Text("host")==new Uri(url).Host,"确认前告知目标");
            Reject(()=>A("replyFile",new {id,threadId,op="export"}),"绕过在线确认");
            Reject(()=>M("start",new {id,threadId,token=p.Text("token"),confirm=true,confirmRemote=true,
                provider=name=="Groq"?"TeamoRouter":"Groq",secret=name=="Groq"?Key:"gsk_fixture"}),"更换服务商");
            fake.Responses=name=="OpenAI";
            fake.Expected=JsonSerializer.SerializeToElement<object>(fake.Responses?
                new {model="test",store=false,instructions=p.Text("instruction"),input=p.Text("text"),max_output_tokens=1600}:
                new {model="test",stream=false,messages=new[]{
                    new {role="system",content=p.Text("instruction")},new {role="user",content=p.Text("text")}}});
            if(name is "OpenAI" or "DeepSeek")
                foreach(var wrongHost in new[]{"",name=="OpenAI"?"api.deepseek.com":"api.openai.com"})
                    Reject(()=>M("start",new {id,threadId,token=p.Text("token"),confirm=true,confirmRemote=true,
                        provider=name,secret="sk-fixture",confirmHost=wrongHost}),"单次调用需要重新确认正确域名");
            var started=M("start",new {id,threadId,token=p.Text("token"),confirm=true,confirmRemote=true,
                provider=name,secret=key,confirmHost});
            var result=M("poll",started);
            Check(result.Text("error")=="" && State().Text("answer")==Reply && State().Text("status")=="待核对" &&
                A("requests",new {queue=true,channel="remote"}).GetProperty("rows")[0].Int("id")==id &&
                fake.Count==before+2 && !State().GetRawText().Contains(key) &&
                sql.Id("SELECT count(*) FROM ws_activity WHERE instr(verb||detail,$p0)",key)==0,"逐个核对在线来源及答复");
            A("replyFile",new {id,threadId,op="reject"});
        }
    }
}
