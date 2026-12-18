using System.Text.Json;
using Nexus;

var root = Directory.CreateTempSubdirectory("ws-nexus-check-").FullName;
var secret = Guid.NewGuid().ToString("N");
try
{
    using var host = new DesktopSession(root);
    if(args.FirstOrDefault()=="--registry-scale")
    {
        using var large=DesktopSession.Connect(Path.Combine(root,"phones.db"),secret,true);
        RegistryChecks.Scale(large);
        return;
    }
    if(args.FirstOrDefault()=="--scale")
    {
        ScaleChecks.Run(root,secret,args.Length>1 ? int.Parse(args[1]) : 0);
        return;
    }
    string? session = null;
    int id = 0;
    JsonElement Call(string action, object? args = null, bool rejected = false)
    {
        var json = host.Dispatch(JsonSerializer.Serialize(new { id = ++id, action, args = args ?? new { }, session }));
        var reply = JsonSerializer.Deserialize<JsonElement>(json);
        if (reply.GetProperty("id").GetInt32()!=id || rejected != reply.TryGetProperty("error", out _))
            throw new Exception($"RPC failure for {action} at step {id}: {json}");
        if (rejected) return default;
        var result = reply.GetProperty("result");
        if (result.TryGetProperty("session", out var handle)) session = handle.GetString();
        return result;
    }
    static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
    }
    Call("workspace.snapshot", rejected:true);
    Call("session.demo");
    var demo = session;
    Check(Call("workspace.snapshot").GetProperty("trend")[14].Int("created")==7, "今日示例客户");
    Call("session.lock");
    Check(!Directory.EnumerateFiles(root).Any(),"体验库不能落盘");
    Call("session.create",new { password = "" },true);
    Call("session.create",new { password = secret });
    var real = session;
    session = demo;
    Call("workspace.snapshot",rejected:true);
    session = real;
    Check(Call("workspace.snapshot").GetProperty("total").GetInt32()==0,"初始工作区为空");
    var row = new { name="CheckPerson-100",phone="0987654321",account="A" };
    Call("workspace.save",row,rejected:true);
    Call("customers.save",new {row.name,row.phone,pending=new {row.account,row.phone}},rejected:true);
    var customer = Fixtures.GroupChat((op,a)=>Call(op,a),row.name,row.phone,row.account);
    var threadId = customer.GetProperty("threadId").GetInt32();
    Call("workspace.draft",new { threadId,text="draft-check-0001" });
    var before = Call("workspace.snapshot");
    var preview = Call("registry.preview", new { rows = new[]{new {row.phone,device="设备1",slot="001"}} });
    var batch = Call("registry.import", preview);
    Check(batch.GetProperty("count").GetInt32()==1,"独立台账允许同号");
    Check(Call("workspace.snapshot").GetRawText()==before.GetRawText(),"号码导入不得改变客户");
    Call("session.lock");
    var bytes = File.ReadAllBytes(Path.Combine(root,"workspace.db"));
    Check(!bytes.AsSpan().StartsWith("SQLite format 3"u8) && bytes.AsSpan().IndexOf("CheckPerson-100"u8)<0,"加密资料库");
    Call("session.create",new {password=secret},true);
    Call("session.unlock",new {password="wrong-key"},true);
    Call("session.unlock",new {password=secret});
    Check(Call("workspace.thread",new {threadId}).GetProperty("draft").GetString()=="draft-check-0001","重启保留草稿");
    Check(Call("registry.list").GetProperty("total").GetInt32()==1,"重启保留号码");
    Call("registry.undo",batch);
    Check(Call("registry.list").GetProperty("total").GetInt32()==0,"撤销批次");
    Check(Call("workspace.snapshot").GetRawText()==before.GetRawText(),"撤销不得改变客户");
    Call("session.lock");
    Console.WriteLine($"桌面会话 · {id} 次调用通过");
    WebProfileChecks.Run(root,secret);
    using (var db = DesktopSession.Connect(":memory:", "", true)) WorkspaceChecks.Run(db);
    using (var db = DesktopSession.Connect(Path.Combine(root,"numbers.db"),secret,true)) RegistryChecks.Run(db);
    foreach(var run in new Action<Microsoft.Data.Sqlite.SqliteConnection>[] { ConversationPortraitChecks.Run, CustomersChecks.Run, GroupsChecks.Run, BusinessChecks.Run, AssistantChecks.Run, IntegrationChecks.Run, ReportChecks.Run, MixedImportChecks.Run })
    {
        using var suite = DesktopSession.Connect(":memory:", "", true);
        run(suite);
    }
    using (var db = DesktopSession.Connect(Path.Combine(root,"maintenance.db"),secret,true)) MaintenanceChecks.Run(db);
    ReportChecks.Upgrade(root,secret);
    using (var db = DesktopSession.Connect(":memory:", "", true)) AutomationChecks.Run(db);
    CatalogBridgeChecks.Run(root,secret);
    PackageFeedChecks.Run().GetAwaiter().GetResult();
    using (var db = DesktopSession.Connect(Path.Combine(root,"online-model.db"),secret,true)) OnlineModelChecks.Run(db);
    using (var db = DesktopSession.Connect(Path.Combine(root,"auto-model.db"),secret,true)) AutoFillChecks.Run(db);
    using (var db = DesktopSession.Connect(Path.Combine(root,"inbox-model.db"),secret,true)) InboxAiChecks.Run(db);
    SpreadsheetChecks.Run();
    WahaClientChecks.Run().GetAwaiter().GetResult();
    WahaRoomChecks.Run().GetAwaiter().GetResult();
    using(var seats=DesktopSession.Connect(Path.Combine(root,"seats.db"),secret,true)) SeatOnlineChecks.Run(seats);
    Console.WriteLine("独立工作区检查通过");
}
finally { Directory.Delete(root,true); }
