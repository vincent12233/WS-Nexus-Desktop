using System.Text.Json;
using Nexus;

static class CatalogBridgeChecks
{
    sealed class Reader : ICatalogReader
    {
        public string Jid="";
        public bool Closed;
        public (string Status,string Jid) Poll() => ("核对",Jid);
        public void Dispose() => Closed=true;
    }

    public static void Run(string root,string password)
    {
        Reader? reader=null;
        using var host=new DesktopSession(Path.Combine(root,"catalog"),title=>reader=new Reader());
        string? session=null;
        JsonElement Call(string action,object? args=null,bool reject=false)
        {
            string text=host.Dispatch(JsonSerializer.Serialize(new {id=1,action,args=args??new {},session}));
            var reply=JsonSerializer.Deserialize<JsonElement>(text);
            if(reject!=reply.TryGetProperty("error",out _))throw new Exception("单群连接器检查失败 "+action+" "+text);
            if(reject)return default;
            var result=reply.GetProperty("result");
            if(result.TryGetProperty("session",out var key))session=key.GetString();
            return result;
        }

        var ask=new {title="验收群",confirm=true,generation=1,monitorRevision=1,feedVersion=0};
        Call("session.demo",new {empty=true});
        if(Call("catalogBridge.info").Flag("available"))throw new Exception("演示应停用连接器");
        Call("catalogBridge.start",ask,true);
        Call("session.lock");
        Call("session.create",new {password});
        Call("catalogBridge.start",ask,true);
        Call("maintenance.account",new {operation="bind",code="",role="monitor",scope="all",binding="专用 A"});
        Call("catalogBridge.start",new {ask.title,ask.generation,ask.monitorRevision,ask.feedVersion},true);
        var ticket=Call("catalogBridge.start",ask);
        Call("catalogBridge.stop",new {ticket="expired"},true);
        if(Call("catalogBridge.poll",ticket).Text("jid")!="" || reader!.Closed)throw new Exception("等待状态异常");
        reader.Jid="12345678@g.us";
        var result=Call("catalogBridge.poll",ticket);
        if(!reader.Closed || result.Text("jid")!=reader.Jid || result.Text("title")!=ask.title ||
            Call("groups.coverage",new {generation=1}).GetProperty("rows").GetArrayLength()!=0)
            throw new Exception("预览不得写入资料库");
        Call("catalogBridge.poll",ticket,true);
        Call("catalogBridge.start",ask);
        Call("session.lock");
        if(!reader.Closed)throw new Exception("锁定未停止核对");
        Call("session.unlock",new {password});
        ticket=Call("catalogBridge.start",ask);
        Call("maintenance.account",new {operation="pause",role="monitor",code="",revision=1});
        Call("catalogBridge.poll",ticket,true);
        if(!reader.Closed)throw new Exception("监控变更后未停止核对");
        Console.WriteLine("单群连接器 · 演示隔离、确认、只读、票据、锁定与撤权通过");
    }
}
