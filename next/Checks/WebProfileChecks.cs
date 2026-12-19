using System.Text.Json;
using Nexus;

static class WebProfileChecks
{
    static void Check(bool valid,string label)
    {
        if(!valid)throw new Exception("网页版账号隔离检查失败 · "+label);
    }

    static JsonElement Call(DesktopSession host,string action,object args,string? session=null)
    {
        var reply=JsonSerializer.Deserialize<JsonElement>(
            host.Dispatch(JsonSerializer.Serialize(new {id=1,action,args,session})));
        Check(reply.TryGetProperty("result",out var result),action);
        return result;
    }

    static void Denied(DesktopSession host,string token,string code,long generation=1)
    {
        try { host.WebProfile(token,code,generation); }
        catch(InvalidOperationException) { return; }
        throw new Exception("网页版拒绝无效授权检查失败");
    }

    public static void Run(string root,string password)
    {
        static void Bind(DesktopSession host,string token,string code,string role="assistant") =>
            Call(host,"maintenance.account",new {operation="bind",role,code,binding="测试-"+code,scope="all"},token);
        string Create(string folder)
        {
            using var host=new DesktopSession(Path.Combine(root,folder));
            var token=Call(host,"session.create",new {password}).Text("session");
            Bind(host,token,"A");
            return host.WebProfile(token,"A",1);
        }

        var key=Create("web-first");
        Check(key.Length==64 && key.All(char.IsAsciiHexDigitUpper),"配置标识格式");
        Check(key!=Create("web-second"),"跨库同号");
        using var host=new DesktopSession(Path.Combine(root,"web-first"));
        var demo=Call(host,"session.demo",new {empty=true}).Text("session");
        Bind(host,demo,"D");
        Denied(host,demo,"D");
        Check(host.WebRemovalProfile(demo,"D")==null,"演示隔离");
        Call(host,"session.lock",new {},demo);

        string Unlock()=>Call(host,"session.unlock",new {password}).Text("session");
        var old=Unlock();
        Check(host.WebProfile(old,"A",1)==key,"重启");
        Call(host,"session.lock",new {},old);
        Denied(host,old,"A");
        var token=Unlock();
        Denied(host,old,"A");
        Check(host.WebRemovalProfile(old,"A")==null,"过期会话");
        Bind(host,token,"B");
        Bind(host,token,"S","support");
        Check(host.WebProfile(token,"B",1)!=key,"跨助理");
        var profiles=host.WebProfiles(token,["A","B","B","S","unknown"]);
        Check(profiles.Count==2 && profiles["A"]==key && profiles["B"]==host.WebProfile(token,"B",1),"批量校验与单账号一致");
        Check(host.WebProfiles(token,["B"]).Count==1,"只核对打开的助理");
        try { host.WebProfiles(old,["A"]);throw new Exception("旧会话通过批量授权"); }
        catch(InvalidOperationException) { }
        Denied(host,token,"A",0);
        Denied(host,token,"A",2);
        Denied(host,token,"S");
        Denied(host,token,"unknown");
        Check(host.WebRemovalProfile(token,"S")==null,"其他用途账号");

        int revision=1;
        void Change(string operation,string scope="all")=>Call(host,"maintenance.account",
            new {operation,role="assistant",code="A",revision=revision++,nickname="新昵称",scope,confirm=true},token);
        Change("rename");
        Check(host.WebProfile(token,"A",1)==key,"昵称变化");
        foreach(string operation in new[]{"pause","scope"})
        {
            Change(operation,"none");
            Denied(host,token,"A");
            Check(host.WebProfiles(token,["A","B"]).Keys.SequenceEqual(["B"]),"受限账号不影响其他网页");
            Check(host.WebRemovalProfile(token,"A")==key,"暂停后仅可清理");
            Change(operation=="pause"?"resume":"scope");
            Check(host.WebProfile(token,"A",1)==key,"恢复授权");
        }
        Change("revoke");
        Denied(host,token,"A");
        Check(host.WebRemovalProfile(token,"A")==null,"撤权");
        Call(host,"maintenance.account",new {operation="delete",code="B",role="assistant",revision=1,confirm=true},token);
        Denied(host,token,"B");
        Check(host.WebRemovalProfile(token,"B")==null,"删除");
        Check(host.WebProfiles(token,["A","B"]).Count==0,"撤权和删除后不再授权");
        Console.WriteLine("网页版 · 工作区、助理、登录代次和撤权隔离检查通过");
    }
}
