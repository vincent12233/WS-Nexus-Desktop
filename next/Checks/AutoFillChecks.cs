using Microsoft.Data.Sqlite;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Nexus;

public static class AutoFillChecks
{
    const string Key="sk-teamo-auto-synthetic";
    const string Model="test/auto";

    static void Check(bool ok,string label)
    {
        if(!ok)throw new Exception("自动补档检查失败 · "+label);
    }

    static void Reject(Action run,string label)
    {
        try { run(); }
        catch(Exception e) when(e is ArgumentException or InvalidOperationException)
        {
            Check(!e.Message.Contains(Key),"错误提示泄露密钥");
            return;
        }
        throw new Exception("自动补档未拦截 · "+label);
    }

    // A terminal HTTP handler. Holding a reply lets the test change permissions or evidence mid-request.
    sealed class Fake : HttpMessageHandler
    {
        internal readonly List<JsonElement> Pages=[];
        internal string Answer="[1]";
        internal string Destination="https://api.teamorouter.com/v1/chat/completions";
        internal string Secret=Key;
        internal HttpStatusCode Status=HttpStatusCode.OK;
        internal CancellationToken Pending;
        internal TaskCompletionSource? Gate;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Check(request.Method==HttpMethod.Post && request.RequestUri?.AbsoluteUri==Destination &&
                request.Headers.Authorization?.ToString()==(Secret==""?null:"Bearer "+Secret),"限定服务商、路径及本次密钥");
            var body=await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Check(body.Text("model")==Model && (Secret=="" || !body.GetRawText().Contains(Secret)),"模型与提交范围");
            bool responses=Destination.EndsWith("/responses",StringComparison.Ordinal);
            JsonElement page;
            if(responses)
            {
                Check(body.GetProperty("store").ValueKind==JsonValueKind.False && body.Text("instructions",4000)!="","OpenAI 请求不保存");
                page=JsonSerializer.Deserialize<JsonElement>(body.Text("input",60000));
            }
            else
            {
                var messages=body.GetProperty("messages");
                Check(messages.GetArrayLength()==2 && messages[0].Text("role")=="system"
                    && messages[1].Text("role")=="user","仅发送模型指令和待核对的问答");
                page=JsonSerializer.Deserialize<JsonElement>(messages[1].Text("content",60000));
            }
            Check(page.GetArrayLength() is >=1 and <=12 && page.EnumerateArray().All(p=>
                p.EnumerateObject().Count()==4 && p.Text("question",500)!="" && p.Text("answer",700)!=""
                && p.Text("field")!="" && p.Text("value")!=""),"只发送问答和候选，不发送客户属性及内部编号");
            Pages.Add(page);
            Pending=ct;
            if(Gate!=null)await Gate.Task.WaitAsync(ct);
            if(responses)return new HttpResponseMessage(Status){Content=JsonContent.Create(new {
                status="completed",output=new[]{new {type="message",role="assistant",content=new[]{new {type="output_text",text=Answer}}}}
            })};
            return new HttpResponseMessage(Status){Content=JsonContent.Create(new {
                choices=new[]{new {finish_reason="stop",message=new {role="assistant",content=Answer}}}
            })};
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
        JsonElement Auto(object args)
        {
            var data=JsonSerializer.SerializeToElement(client.Run(db,"model.auto",JsonSerializer.SerializeToElement(args)));
            Check(!data.GetRawText().Contains(Key) && (fake.Secret=="" || !data.GetRawText().Contains(fake.Secret)),"状态泄露密钥");
            return data;
        }
        JsonElement State()=>Auto(new {op="status"}).GetProperty("job");
        string Preview(bool fill=true,int limit=5,bool history=true,bool watch=false,int generation=0)=>
            Auto(new {op="preview",account="A",generation,model=Model,history,watch,fill,limit}).Text("token");
        JsonElement Start(string token,bool fill=true,bool confirm=true,string secret=Key)=>
            Auto(new {op="start",token,secret,confirm,confirmFill=fill}).GetProperty("job");
        JsonElement Pump(Func<bool>? until=null)
        {
            Check(SpinWait.SpinUntil(()=>{client.Pump(db);return until?.Invoke()??!client.HasWork;},5000),"等待任务超时");
            return State();
        }
        void Authorize(bool model=true,bool archive=true)=>A("authorize",new {account="A",archive,model});
        int Contact(int n,string account="A",string city="")=>Fixtures.Customer(db,new {
            name="合成客户"+n,phone="+120255501"+n,account,city}).Int("threadId");
        void Pair(int threadId,string question,string answer)
        {
            W("record",new {threadId,outgoing=true,text=question});
            W("record",new {threadId,outgoing=false,text=answer});
        }

        int first=Contact(21);
        // The original question is the last message of the first 100-message slice.
        sql.Exec("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<99)
            INSERT INTO ws_message(thread,outgoing,body,translation,stamp)
            SELECT $p0,0,'范围外文字','','2025-01-01 00:00:00' FROM n
            """,first);
        Pair(first,"How long have you been investing?","3 saal");
        Pair(first,"आप कहाँ रहते हैं?","मुंबई");
        Pair(Contact(22),"How old are you?","35");
        Pair(Contact(23,"B"),"Where do you live?","Other");
        Pair(Contact(24,city:"保留"),"Where do you live?","Pune");
        Pair(Contact(25),"How long have you worked here?","3 saal");
        int conflict=Contact(26);
        Pair(conflict,"Which city?","Delhi");
        Pair(conflict,"Which city?","Pune");
        Pair(Contact(27),"Where do you live?","Mumbai");
        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES('12025550127','合成排除')");

        Pair(Contact(30),"What do you do?","sk-private-only");
        Pair(Contact(31),"Which city?","Mumbai");
        Fixtures.Customer(db,new {account="A",name="同号不同归属",phone="12025550131"});

        Authorize(model:false);
        Reject(()=>Preview(),"无模型授权");
        Authorize(archive:false);
        Reject(()=>Preview(),"无归档授权");
        Authorize();
        Reject(()=>Preview(generation:1),"账号代次不符");
        Reject(()=>Preview(limit:101),"超过调用上限");
        Reject(()=>Start(Preview(),confirm:false),"未确认费用和外发");
        Reject(()=>Start(Preview(),fill:false),"未授权自动写入");
        Reject(()=>Start(Preview(),secret:"invalid"),"错误服务商密钥");
        var expired=Preview();
        Authorize(false);
        Authorize();
        Reject(()=>Start(expired),"授权撤回后不能用原预览");
        Check(fake.Pages.Count==0,"预览和拦截均不发请求");

        var beforeRestore=Preview();
        sql.Exec("DELETE FROM crm_excluded WHERE phone='12025550127'");
        Start(beforeRestore);
        Pump();
        Check(fake.Pages.Count==0,"预览后解除排除不得扩大历史授权");
        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES('12025550127','合成排除')");
        var beforeRebind=Preview();
        Start(beforeRebind);
        sql.Exec("UPDATE ws_customer SET phone='+12025550132' WHERE phone='+12025550121'");
        Pump();
        Check(fake.Pages.Count==0,"启动后换号不能复用原号码的历史授权");
        sql.Exec("UPDATE ws_customer SET phone='+12025550121' WHERE phone='+12025550132'");

        fake.Answer="[1,2]";
        var token=Preview(limit:1);
        Start(token);
        var done=Pump();
        Check(fake.Pages.Count==1 && done.Int("requests")==1 && done.Int("filled")==2,"到达上限后停止");
        var page=fake.Pages.Single();
        Check(page.GetArrayLength()==2 && page[0].Text("answer")=="3 saal" && page[1].Text("question")=="आप कहाँ रहते हैं?"
            && page[1].Text("answer")=="मुंबई","跨段原问与多语言原答");
        Check(sql.Id("SELECT count(*) FROM ws_customer WHERE phone='+12025550121' AND years='3 年' AND city='Mumbai'")==1,
            "只补有证据的空白字段");
        Reject(()=>Start(token),"授权不能再次消费");
        A("fill",new {op="undo",batch=done.Int("lastBatch"),confirm=true});
        Check(sql.Id("SELECT 1 FROM ws_customer WHERE phone='+12025550121' AND city='' AND years=''")==1,"整批撤销");
        client.Stop();

        fake.Answer="[1]";
        Start(Preview(fill:false),fill:false);
        done=Pump();
        Check(fake.Pages.Count==2 && fake.Pages[1].GetArrayLength()==1 && fake.Pages[1][0].Text("answer")=="35"
            && done.Int("confirmed")==1 && done.Int("filled")==0 && sql.Id("SELECT count(*) FROM crm_profile WHERE age<>''")==0,
            "撤销不重投，跳过他人、冲突、排除和已填资料，仅核对时不改档");

        int another=Contact(28);
        Pair(another,"Are you an investor?","no");
        foreach(var answer in new[]{"[2]","[1,1]","[]"})
        {
            var before=fake.Pages.Count;
            fake.Answer=answer;
            Start(Preview());
            done=Pump();
            Check(fake.Pages.Count==before+1 && fake.Pages[^1][0].Text("answer")=="no" &&
                done.Int("filled")==0 && (done.Text("phase")=="failed")==(answer!="[]"),"越界、重复或空序号不能写入或重试");
        }

        var unselected=(int)sql.Id("SELECT id FROM as_fact WHERE field='investor' AND result IS NULL");
        var manual=A("fill",new {op="preview",ids=new[]{unselected}}).GetProperty("rows")[0];
        Check(manual.Text("token")!="" && manual.Text("answer")=="no","未确认项仍可定位原文并由人工复核");
        Pair(another,"Which city?","Bhopal");
        fake.Status=HttpStatusCode.TooManyRequests;
        fake.Answer="[1]";
        Start(Preview());
        done=Pump();
        Check(done.Text("phase")=="failed" && done.Int("requests")==1 && fake.Pages[^1][0].Text("answer")=="Bhopal",
            "额度用尽暂停，已核对和未确认项都不自动重投");
        fake.Status=HttpStatusCode.OK;
        void Hold()
        {
            fake.Gate=new(TaskCreationOptions.RunContinuationsAsynchronously);
            int count=fake.Pages.Count;
            Start(Preview());
            Pump(()=>fake.Pages.Count>count);
        }
        Hold();
        var other=new Assistant.LocalModel(fake);
        JsonElement Elsewhere(object args)=>JsonSerializer.SerializeToElement(other.Run(db,"model.auto",JsonSerializer.SerializeToElement(args)));
        var competing=Elsewhere(new {op="preview",account="A",generation=0,model=Model,history=true,limit=1});
        Reject(()=>Elsewhere(new {op="start",token=competing.Text("token"),secret=Key,confirm=true}),"并发任务不能重复扣费");
        Auto(new {op="pause",id=State().Text("id")});
        Check(!client.HasWork && fake.Pending.IsCancellationRequested,"暂停取消进行中的请求");
        Hold();
        client.Stop();
        Check(!client.HasWork && fake.Pending.IsCancellationRequested && State().ValueKind==JsonValueKind.Null,"锁定取消请求并清空工作状态");
        Hold();
        Authorize(false);
        Authorize();
        Pump();
        Check(fake.Pending.IsCancellationRequested,"撤权再授权不能复用在途请求");
        Hold();
        sql.Exec("UPDATE ws_message SET body='Pune' WHERE thread=$p0 AND body='Bhopal'",another);
        fake.Gate!.SetResult();
        Check(Pump().Text("phase")=="failed" && sql.Id("SELECT 1 FROM ws_customer WHERE phone='+12025550128' AND city=''")==1,
            "请求发出后原话变化不能写入");
        sql.Exec("UPDATE ws_message SET body='Bhopal' WHERE thread=$p0 AND body='Pune'",another);
        Hold();
        sql.Exec("UPDATE ws_customer SET city='人工值',version=version+1 WHERE phone='+12025550128'");
        fake.Gate!.SetResult();
        Pump();
        Check(sql.Id("SELECT 1 FROM ws_customer WHERE phone='+12025550128' AND city='人工值'")==1,"请求返回时重验客户版本和人工值");

        int fresh=Contact(29);
        fake.Gate=null;
        int sent=fake.Pages.Count;
        W("record",new {threadId=fresh,outgoing=true,text="How old are you?"});
        Start(Preview(history:false,watch:true,limit:1));
        Pump(()=>State().Text("phase")=="watching");
        W("record",new {threadId=fresh,outgoing=false,text="48"});
        Pair(fresh,"请问您是股民吗？","不是");
        done=Pump();
        Check(fake.Pages.Count==sent+1 && fake.Pages[^1].GetArrayLength()==1 && done.Int("filled")==1 &&
            sql.Id("SELECT count(*) FROM crm_profile WHERE investor='否'")==1,"持续监听只处理新增明确问答");
        client.Stop();
        Check(State().ValueKind==JsonValueKind.Null && sql.Id("SELECT count(*) FROM as_request WHERE instr(model||prompt||context||answer||ticket,$p0)",Key)==0 &&
            sql.Id("SELECT count(*) FROM ws_activity WHERE instr(verb||detail,$p0)",Key)==0 &&
            sql.Id("SELECT count(*) FROM as_fact WHERE instr(reason||suggestion||coalesce(chosen,''),$p0)",Key)==0,
            "锁定后无任务，助手记录、活动及补档依据不持久化密钥");

        // A route is part of the grant, not an independent parameter supplied after preview.
        JsonElement Plan(string provider,int port=0)=>Auto(new {op="preview",account="C",generation=0,model=Model,
            provider,port,history=true,fill=true,limit=1});
        JsonElement Begin(JsonElement grant,string provider,int port,string secret,string confirmHost="")=>
            Auto(new {op="start",token=grant.Text("token"),provider,port,secret,confirmHost,confirm=true,confirmFill=true}).GetProperty("job");
        int number=41;
        foreach(var (provider,port,secret,url) in new[]{
            ("local",11434,"","http://127.0.0.1:11434/v1/chat/completions"),
            ("OpenAI",0,"sk-synthetic-openai","https://api.openai.com/v1/responses"),
            ("DeepSeek",0,"sk-synthetic-deepseek","https://api.deepseek.com/chat/completions"),
            ("Gemini",0,"AIzaSyntheticGemini","https://generativelanguage.googleapis.com/v1beta/openai/chat/completions"),
            ("Groq",0,"gsk_synthetic-groq","https://api.groq.com/openai/v1/chat/completions")
        })
        {
            int thread=Contact(number++,"C");
            Pair(thread,"Which city?","Delhi");
            A("authorize",new {account="C",archive=true,model=true});
            int before=fake.Pages.Count;
            fake.Destination=url;
            fake.Secret=secret;
            Reject(()=>Plan("custom.invalid"),"未列入名单的模型");
            Reject(()=>Plan("local",65536),"本机端口越界");
            Reject(()=>Plan("OpenAI",11434),"在线服务不能指定本机端口");
            var grant=Plan(provider,port);
            string host=new Uri(url).Authority;
            Check(grant.Text("provider")==provider && grant.Int("port",-1)==port && grant.Text("host")==host,"预览实际目的地");
            Reject(()=>Start(grant.Text("token")),"预览后不能切换到默认服务商");
            if(provider=="local")
            {
                Reject(()=>Begin(grant,provider,port,Key),"本机调用禁止传密钥");
                Reject(()=>Begin(grant,provider,port+1,""),"预览后更换端口");
            }
            else
            {
                Reject(()=>Begin(grant,provider,port,secret,"other.invalid"),"密钥发往错误地址");
                if(provider is "OpenAI" or "DeepSeek")
                    Reject(()=>Begin(grant,provider,port,secret),"未确认无法区分服务商的密钥");
            }
            Check(before==fake.Pages.Count,"预览及拒绝启动不发送问答");
            var started=Begin(grant,provider,port,secret,host);
            done=Pump();
            Check(started.Text("host")==host && done.Text("provider")==provider && done.Int("port",-1)==port &&
                done.Text("host")==host && done.Int("requests")==1 && done.Int("filled")==1 && fake.Pages.Count==before+1,"指定模型按授权补空");
            string prefix=provider=="local"?"本机模型 / ":provider+" 在线 / ";
            Check(sql.Id("SELECT count(*) FROM as_request WHERE thread=$p0 AND model=$p1",thread,prefix+Model)==1 &&
                sql.Id("SELECT count(*) FROM as_fact f JOIN ws_message m ON f.message=m.id WHERE m.thread=$p0 AND instr(f.reason,$p1)>0",thread,prefix+Model)==1,
                "助手及问答证据保留实际服务商");
            if(secret!="")Check(sql.Id("SELECT count(*) FROM as_request WHERE instr(model||prompt||context||answer||ticket,$p0)",secret)==0 &&
                sql.Id("SELECT count(*) FROM ws_activity WHERE instr(verb||detail,$p0)",secret)==0,"不持久化在线密钥");
            client.Stop();
        }
    }
}
