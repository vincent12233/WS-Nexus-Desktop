using Microsoft.Data.Sqlite;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Nexus;

public static class InboxAiChecks
{
    const string Advice="""{"summary":"询问时间","priority":"高","followUp":"核实营业时间","reply":"我来确认。"}""";

    static void Check(bool ok,string label)
    {
        if(!ok)throw new Exception("来信助手检查失败 · "+label);
    }

    static void Reject(Action run,string label)
    {
        try { run(); }
        catch(Exception e) when(e is ArgumentException or InvalidOperationException) { return; }
        throw new Exception("来信助手未拦截 · "+label);
    }

    sealed class Fake : HttpMessageHandler
    {
        internal readonly List<string> Texts=[];
        internal string Answer=Advice;
        internal HttpStatusCode Status=HttpStatusCode.OK;
        internal CancellationToken Pending;
        internal TaskCompletionSource? Gate;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Check(request.Method==HttpMethod.Post && request.RequestUri?.AbsoluteUri=="http://127.0.0.1:11434/v1/chat/completions"
                && request.Headers.Authorization==null,"仅使用已确认的本机服务");
            var body=await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var messages=body.GetProperty("messages");
            Check(body.Text("model")=="test" && messages.GetArrayLength()==2 && messages[0].Text("role")=="system"
                && messages[1].Text("role")=="user","模型与对话范围");
            var item=JsonSerializer.Deserialize<JsonElement>(messages[1].Text("content",60000));
            Check(item.EnumerateObject().Count()==1 && item.Text("text")!="","仅发来信原文");
            Pending=ct;
            Texts.Add(item.Text("text"));
            if(Gate!=null)await Gate.Task.WaitAsync(ct);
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
        JsonElement W(string op,object args)=>JsonSerializer.SerializeToElement(
            Workspace.Run(db,"workspace."+op,JsonSerializer.SerializeToElement(args)));
        JsonElement Inbox(object args)=>JsonSerializer.SerializeToElement(client.Run(db,"model.inbox",JsonSerializer.SerializeToElement(args)));
        JsonElement State()=>Inbox(new {op="status"}).GetProperty("job");
        JsonElement Rows(string account="A")=>Inbox(new {op="list",account}).GetProperty("rows");
        JsonElement Preview(bool autoTask=false,int limit=1,int generation=0)=>
            Inbox(new {op="preview",account="A",generation,provider="local",port=11434,model="test",limit,autoTask});
        JsonElement Start(JsonElement plan,bool confirmTask=false,bool confirm=true,int port=11434,string? host=null,string secret="")=>
            Inbox(new {op="start",token=plan.Text("token"),provider="local",port,confirmHost=host??plan.Text("host"),
                confirm,confirmTask,secret}).GetProperty("job");
        JsonElement Pump(Func<bool>? until=null)
        {
            Check(SpinWait.SpinUntil(()=>{client.Pump(db);return until?.Invoke()??!client.HasWork;},5000),"等待任务超时");
            return State();
        }
        void Authorize(bool model=true,bool archive=true,string account="A")=>Assistant.Run(db,"assistant.authorize",
            JsonSerializer.SerializeToElement(new {account,model,archive}));
        int Contact(int n,string account="A")=>Fixtures.Customer(db,new {name="合成客户"+n,phone="+120255501"+n,account}).Int("threadId");
        int Add(int threadId,string text,bool outgoing=false)=>W("record",new {threadId,text,outgoing}).Int("id");

        int first=Contact(41),other=Contact(42,"B"),history=Contact(43),stale=Contact(44);
        int own=Contact(45),sensitive=Contact(46),file=Contact(47),excluded=Contact(48);
        Authorize(account:"B");
        Authorize(model:false);
        Reject(()=>Preview(),"无模型授权");
        Authorize(archive:false);
        Reject(()=>Preview(),"无归档授权");
        Authorize();
        Reject(()=>Preview(generation:1),"账号代次不符");
        Reject(()=>Preview(limit:0),"零额度");
        Reject(()=>Preview(limit:101),"超额");
        Reject(()=>Start(Preview(),confirm:false),"未确认调用");
        Reject(()=>Start(Preview(true)),"未另行允许自动安排跟进");
        Reject(()=>Start(Preview(),host:"other"),"确认地址不符");
        Reject(()=>Start(Preview(),port:11435),"替换端口");
        Reject(()=>Start(Preview(),secret:"synthetic"),"向本机发送密钥");
        var expired=Preview();
        Authorize(false);
        Authorize();
        Reject(()=>Start(expired),"撤权后重新授权不得复用预览");
        Check(fake.Texts.Count==0,"预览和拦截均不发送");

        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES('12025550148','合成排除')");
        var plan=Preview();
        Add(history,"预览后启动前");
        const string phone="+12025550149";
        Check(Assistant.Receive(sql,"A",phone,"old",(string)sql.Scalar("SELECT datetime('now','localtime')")!,
            false,"授权前待关联",live:true)==1 && sql.Id("SELECT count(*) FROM ws_customer WHERE phone=$p0",phone)==0,
            "未匹配号码不单独建档");
        Check(Start(plan).Text("phase")=="watching","启动监听");
        int linked=Contact(49);
        Check(sql.Id("SELECT count(*) FROM ws_message WHERE thread=$p0",linked)==1,"旧来信在开启监听后才关联");
        Add(other,"其他助理");
        Add(own,"主动回复",true);
        Add(sensitive,"我的验证码是 123456");
        sql.Exec("INSERT INTO as_meta(message,filename,attachment) VALUES($p0,'test.txt',X'01')",Add(file,"附件说明"));
        Add(excluded,"已排除的客户");
        W("draft",new {threadId=first,text="保留草稿"});
        Add(first,"被更新的来信");
        Add(first,"今天几点开门？");
        var done=Pump();
        Check(done.Text("phase")=="limit" && done.Int("requests")==1 && done.Int("completed")==1 && done.Int("skipped")>0
            && fake.Texts.SequenceEqual(["今天几点开门？"]),"仅分析启动后最新合规来信，达到上限停止");
        var row=Rows().EnumerateArray().Single();
        Check(Rows("B").GetArrayLength()==0 && row.Int("threadId")==first && row.Text("summary")=="询问时间" && row.Text("priority")=="高"
            && row.Text("followUp")=="核实营业时间" && row.Text("reply")=="我来确认。" && row.Int("taskId")==0
            && sql.Id("SELECT 1 FROM as_request WHERE id=$p0 AND status='待核对'",row.Int("id"))==1,"建议待核对");
        Check(sql.Id("SELECT count(*) FROM ws_task")==0 && sql.Id("SELECT count(*) FROM ws_message WHERE thread=$p0 AND outgoing=1",first)==0
            && sql.Scalar("SELECT draft FROM ws_thread WHERE id=$p0",first) as string=="保留草稿","不发消息、不改草稿、不建任务");
        Reject(()=>Start(plan),"不能复用已消费的预览");
        Add(first,"周末呢？");
        Pump();
        Check(Rows().GetArrayLength()==0 && fake.Texts.Count==1,"过期建议隐藏，调用额度耗尽后不再分析");
        void Review(string op)=>Assistant.Run(db,"assistant.replyFile",
            JsonSerializer.SerializeToElement(new {threadId=first,id=row.Int("id"),op}));
        Reject(()=>Review("approve"),"旧建议不能通过核对");
        Review("reject");
        Check(sql.Id("SELECT 1 FROM as_request WHERE id=$p0 AND status='已拒绝'",row.Int("id"))==1,
            "可拒绝过期建议");

        Start(Preview(true,2),true);
        Add(first,"周六几点开门？");
        Pump(()=>State().Int("completed")==1);
        int task=Rows().EnumerateArray().Single().Int("taskId");
        Check(task>0 && sql.Id("""
            SELECT 1 FROM ws_task WHERE id=$p0 AND due=date('now','localtime') AND priority='高' AND status='待跟进'
            AND customer=(SELECT customer FROM ws_thread WHERE id=$p1)
            """,task,first)==1,"另行确认后高优先级安排当日跟进");
        Add(first,"周日几点开门？");
        done=Pump();
        Check(done.Int("completed")==2 && done.Int("tasks")==1 && sql.Id("SELECT count(*) FROM ws_task")==1
            && Rows().GetArrayLength()==1 && fake.Texts.Skip(1).SequenceEqual(["周六几点开门？","周日几点开门？"]),
            "同一客户不重复建任务，不重发旧消息，仅展示最新建议");

        var latest=Rows().EnumerateArray().Single();
        Authorize(false);
        Check(Rows().GetArrayLength()==0,"撤回授权后隐藏建议");
        Authorize();
        Check(Rows().GetArrayLength()==0 && sql.Id("SELECT 1 FROM as_request WHERE id=$p0 AND status='已撤销'",latest.Int("id"))==1,
            "重新授权不能恢复已撤销的建议");

        fake.Answer=Advice.Replace("高","普通");
        var since=Start(Preview(true),true).Text("since");
        Check(Assistant.Receive(sql,"A",phone,"new",since,false,"关联后的新来信",live:true)==2,"已匹配号码接收实时来信");
        Check(Pump().Int("completed")==1 && fake.Texts.Last()=="关联后的新来信" && sql.Id("SELECT count(*) FROM ws_task")==1,
            "启动同秒的实时消息可分析，普通优先级不建任务");
        fake.Answer=Advice;

        string Hold()
        {
            fake.Gate=new(TaskCreationOptions.RunContinuationsAsynchronously);
            int before=fake.Texts.Count;
            var run=Start(Preview(true),true);
            Add(stale,"明天开门吗？");
            Pump(()=>fake.Texts.Count>before);
            return run.Text("id");
        }
        var id=Hold();
        Reject(()=>Inbox(new {op="pause",id="other"}),"错误任务编号");
        Inbox(new {op="pause",id});
        Check(State().Text("phase")=="paused" && !client.HasWork && fake.Pending.IsCancellationRequested,"暂停取消在途请求");
        Inbox(new {op="stop",id});
        Check(State().ValueKind==JsonValueKind.Null,"停止清空任务");
        Hold();
        client.Stop();
        Check(!client.HasWork && fake.Pending.IsCancellationRequested && State().ValueKind==JsonValueKind.Null,"锁定时取消请求");
        Hold();
        Authorize(false);
        Authorize();
        Check(Pump().Text("phase")=="failed" && fake.Pending.IsCancellationRequested,"撤权再授权仍须取消旧请求");
        Hold();
        Add(stale,"已人工回复",true);
        fake.Gate!.SetResult();
        Check(Pump().Int("skipped")==1,"在途已人工回复则丢弃旧建议");
        fake.Gate=null;
        foreach(var status in new[]{HttpStatusCode.TooManyRequests,HttpStatusCode.OK})
        {
            int before=fake.Texts.Count;
            fake.Status=status;
            fake.Answer=Advice.Replace("}",",\"action\":\"send\"}");
            Start(Preview(true,3),true);
            Add(stale,"请确认营业时间");
            Check(Pump().Text("phase")=="failed" && fake.Texts.Count==before+1,"限流或非法输出停止，不重试");
        }
        Check(sql.Id("SELECT count(*) FROM as_request WHERE thread=$p0",stale)==0 && sql.Id("SELECT count(*) FROM ws_task")==1,
            "撤权、过期和错误都不产生建议或任务");
        client.Stop();
    }
}
