using System.Security.Cryptography;
using System.Text.Json;
using System.IO.Pipes;
using Nexus;
using Nexus.Windows;
using WSNexus;

[assembly:System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability","CA1416",
    Scope="member",Target="~P:WSNexus.GroupPipeProtocol.PipeName",
    Justification="The platform-neutral tests use a unique synthetic pipe, never the current Windows identity.")]

static void Require(bool condition)
{
    if (!condition) throw new Exception("检查失败。");
}

static void Reject(Action test)
{
    try { test(); }
    catch (Exception error) when (error is InvalidDataException or IOException) { return; }
    throw new Exception("应当拒绝这次操作。");
}

// Real files and SQLCipher, fake Start menu and exit codes. Never launch the supplied package.
var scratch = Directory.CreateTempSubdirectory("Nexus-Setup-");
try
{
    var root = Path.Combine(scratch.FullName,"Programs","WSNexus-Next");
    var link = Path.Combine(scratch.FullName,"WS Nexus.lnk");
    var db = Path.Combine(scratch.FullName,"WSNexus-Next","workspace.db");
    Directory.CreateDirectory(Path.GetDirectoryName(db)!);
    File.WriteAllText(db,"sentinel");
    var source = Directory.CreateDirectory(Path.Combine(scratch.FullName,"合成 发布包")).FullName;
    var index = Path.Combine(source,"Nexus.files.sha256");
    const string exe = "Nexus.Windows.exe";
    void Publish(string version,params string[] extra)
    {
        string[] names = [exe,"Nexus.Windows.dll","Nexus.Core.dll","WebView2Loader.dll","e_sqlcipher.dll","zh-CN/sample.dll.mui",..extra];
        File.WriteAllLines(index,names.Select(name=>{
            var path = Path.Combine(source,name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path,version);
            return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))+"  "+name.Replace('/','\\');
        }));
    }
    int calls=0, status=0;
    bool badLink=false, altered=false;
    var install = new LocalInstall(root,link,File.ReadAllText,
        (path,value)=>File.WriteAllText(path,badLink ? "wrong" : value),
        path=> {
            Require(File.Exists(path));
            calls++;
            if (altered) File.AppendAllText(path,"changed");
            return status;
        });
    Version Apply(int release=1,int schema=DesktopSession.SchemaVersion-1,bool rollback=false) =>
        install.Apply(source,new Version(0,2,release),schema,rollback);
    string Active() => File.ReadAllText(link);
    int Count() => Directory.EnumerateDirectories(root).Count();
    Publish("a");
    File.WriteAllText(Path.Combine(source,"private.db"),"skip");
    File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(source,"Notices")).FullName,"UI.txt"),"license");
    File.WriteAllText(link,"foreign");
    Reject(()=>Apply());
    Require(Active()=="foreign" && calls==0);
    File.Delete(link);
    Reject(()=>Apply(rollback:true));
    using (File.Open(Path.Combine(root,"install.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
        Reject(()=>Apply());
    Apply();
    var first = Active();
    var firstFolder = Path.GetDirectoryName(first)!;
    Require(!File.Exists(Path.Combine(firstFolder,"private.db")) && File.Exists(Path.Combine(firstFolder,"Notices","UI.txt")));
    Apply();
    Require(Active()==first && Count()==1 && calls==2);
    Publish("b");
    File.AppendAllText(index,new string('F',64)+"  ../escape.dll\n");
    Reject(()=>Apply(2));
    Publish("b");
    File.WriteAllText(Path.Combine(source,exe),"bad");
    Reject(()=>Apply(2));
    Require(Active()==first && Count()==1 && calls==2);
    Publish("b");
    status=71; Reject(()=>Apply(2)); status=0;
    badLink=true; Reject(()=>Apply(2)); badLink=false;
    Require(Active()==first && Count()==1 && calls==4);
    altered=true; Reject(()=>Apply(2)); altered=false;
    Require(Active()==first && Count()==1 && calls==5);
    Apply(2);
    var second = Active();
    Require(second!=first && File.ReadAllText(second)=="b");
    Reject(()=>Apply(1));
    File.WriteAllText(first,"invalid");
    Reject(()=>Apply(rollback:true));
    Require(Active()==second);
    File.WriteAllText(first,"a");
    Apply(rollback:true);
    Require(Active()==first && File.ReadAllText(second)=="b");
    Publish("c","Device/start.mjs");
    Reject(()=>Apply(6,DesktopSession.SchemaVersion));
    Publish("c","Device/login.mjs","Device/LICENSES.txt");
    Apply(6,DesktopSession.SchemaVersion);
    var device = Path.Combine(Path.GetDirectoryName(Active())!,"Device");
    Require(File.Exists(Path.Combine(device,"login.mjs")) && File.Exists(Path.Combine(device,"LICENSES.txt")) &&
        !File.Exists(Path.Combine(device,"start.mjs")));
    Reject(()=>Apply(rollback:true));
    Require(File.ReadAllText(Active())=="c");
    string[] helper=["Device/login.mjs","Device/LICENSES.txt"];
    foreach (string file in new[]{"Device/node.exe","Device/NODE-LICENSE.txt","device/other.exe"})
    {
        Publish("d",[..helper,file]);
        Reject(()=>Apply(7,DesktopSession.SchemaVersion));
    }
    Publish("d","Device/node.exe","Device/NODE-LICENSE.txt");
    Reject(()=>Apply(7,DesktopSession.SchemaVersion));
    Publish("d",[..helper,"Device/node.exe","Device/NODE-LICENSE.txt"]);
    File.AppendAllText(Path.Combine(source,"Device","node.exe"),"changed");
    Reject(()=>Apply(7,DesktopSession.SchemaVersion));
    Publish("d",[..helper,"Device/node.exe","Device/NODE-LICENSE.txt"]);
    Apply(7,DesktopSession.SchemaVersion);
    var runtime=Path.Combine(Path.GetDirectoryName(Active())!,"Device");
    Require(File.ReadAllText(Path.Combine(runtime,"node.exe"))=="d" && File.Exists(Path.Combine(runtime,"NODE-LICENSE.txt")));
    Apply(rollback:true);
    Require(File.ReadAllText(Active())=="c");
    if (args.Length==1)
    {
        install.Apply(Path.GetFullPath(args[0]),new Version(1,0,0),DesktopSession.SchemaVersion,false);
        Require(File.Exists(Path.Combine(Path.GetDirectoryName(Active())!,"Microsoft.UI.pri")));
    }
    // Test the native acceptance sequence against real copies, without emulating Windows success.
    // The test process never starts any binary from the supplied folder.
    void Rehearse(string package,string fault="")
    {
        var qa = scratch.CreateSubdirectory("验收 "+Guid.NewGuid().ToString("N"));
        var version = typeof(InstallCheck).Assembly.GetName().Version!;
        var originalBytes = File.ReadAllBytes(Path.Combine(package,"Nexus.files.sha256"));
        int probes = 0;
        LocalInstall Factory(string at,string shortcut,Func<string,int> test)
        {
            Require(Path.GetDirectoryName(at)==qa.FullName && Path.GetDirectoryName(shortcut)==qa.FullName);
            return new(at,shortcut,File.ReadAllText,File.WriteAllText,test);
        }
        int Probe(string path,string temp,string id)
        {
            probes++;
            Require(temp==qa.FullName && path.StartsWith(temp+Path.DirectorySeparatorChar) && File.Exists(path));
            if (fault=="exit" && probes==2) return 71;
            var response = new {code=0,version,schema=DesktopSession.SchemaVersion,webView=fault=="missing" ? null : new Version(143,0,1,0)};
            File.WriteAllText(Path.Combine(temp,$"WS-Nexus-probe-{id}.json"),JsonSerializer.Serialize(response));
            return 0;
        }
        var runner = new InstallCheck();
        if (fault=="") runner.Exercise(package,qa,Factory,Probe);
        else Reject(()=>runner.Exercise(package,qa,Factory,Probe));
        Require(probes==(fault=="exit"?2:fault=="missing"?1:3));
        Require(originalBytes.SequenceEqual(File.ReadAllBytes(Path.Combine(package,"Nexus.files.sha256"))));
        qa.Delete(true);
    }
    Rehearse(source);
    Rehearse(source,"exit");
    Rehearse(source,"missing");
    if (args.Length==1)
    {
        var release = Path.GetFullPath(args[0]);
        var script = File.ReadAllText(Path.Combine(release,"Check-Install.cmd"));
        Require(script.Contains("--check-install") && script.Contains("WSNEXUS_QA_ONLY=1") && script.Contains("WSNEXUS_CHECK_ID"));
        Rehearse(release);
    }
    Console.WriteLine("隔离安装演练、清单损坏拒绝、临时快捷方式、同版切换、回退和无效自检结果拒绝通过。");
    Require(File.ReadAllText(db)=="sentinel");
    Console.WriteLine("本机安装、失败保留、版本切换、跨结构拦截和资料隔离通过。");
}
finally { scratch.Delete(true); }

Environment.SetEnvironmentVariable("WSNEXUS_QA_ONLY","1");
Reject(()=>WorkspaceScope.Parse([]));
Reject(()=>WorkspaceScope.Parse(["--qa-workspace","bad","--qa-id",Guid.NewGuid().ToString("N")]));
var old=Directory.CreateTempSubdirectory("WSNexusQA-");
try
{
    var key=Guid.NewGuid().ToString("N");
    File.WriteAllText(Path.Combine(old.FullName,"qa.identity"),"WSNexusQA/1 "+key);
    Reject(()=>WorkspaceScope.Parse(["--qa-workspace",old.FullName,"--qa-id",key]));
    Reject(()=>WorkspaceScope.Parse(["--web-group-session","--qa-workspace",old.FullName,"--qa-id",key]));
}
finally { old.Delete(true); }
var check = WorkspaceScope.Parse(["--check-startup"]);
Require(check.StartupCheck && check.Folder!=null && check.Key!=WorkspaceScope.Parse(["--check-startup"]).Key);
var result = WorkspaceCheck.Run(backup:true);
if (result!=0) throw new Exception($"临时资料库检查失败，返回码 {result}。");
Console.WriteLine("隔离启动、临时加密库、自动备份、恢复及草稿回读通过。");

var original = Environment.GetEnvironmentVariable("WSNEXUS_CHECK_ID");
try
{
    foreach (var code in new[]{0,70,71,83,85,81})
    {
        var suffix = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)).ToString();
        var report=Path.Combine(Path.GetTempPath(),$"WS-Nexus-check-{suffix}.txt");
        Require(!File.Exists(report));
        Environment.SetEnvironmentVariable("WSNEXUS_CHECK_ID",suffix);
        WorkspaceCheck.Report(code,new Version(123,4),code==70 ? "WinUI XAML (0x80004005)" : null);
        try
        {
            var content=File.ReadAllText(report);
            Require(!content.Contains("检查客户") && !content.Contains("1202555") && !content.Contains(Path.GetTempPath()));
            Require(content.Contains("WinUI XAML (0x80004005)")==(code==70));
            if (code==0) Require(content.Contains("全部通过") && content.Contains("自动备份") && content.Contains("恢复后") && content.Contains("到期提醒"));
            else
            {
                var failed=File.ReadLines(report).Single(line=>line.StartsWith("未完成"));
                Require(failed.Contains(code switch {70=>"Windows 窗口",71=>"WebView2",83=>"到期提醒",85=>"恢复前",_=>"清理"}));
            }
            WorkspaceCheck.Report(70,null);
            Require(File.ReadAllText(report)==content);
        }
        finally { File.Delete(report); }
    }
}
finally { Environment.SetEnvironmentVariable("WSNEXUS_CHECK_ID",original); }
var priorProbe = Environment.GetEnvironmentVariable("WSNEXUS_INSTALL_PROBE");
var suffixId = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)).ToString();
var nativeReport = Path.Combine(Path.GetTempPath(),$"WS-Nexus-probe-{suffixId}.json");
var acceptance = Path.Combine(Path.GetTempPath(),$"WS-Nexus-install-{suffixId}.json");
Require(!File.Exists(nativeReport) && !File.Exists(acceptance));
try
{
    int RunNative() => new InstallCheck().Run(()=>throw new Exception(),(_,_,_)=>throw new Exception(),
        (_,_,_)=>throw new Exception());
    Environment.SetEnvironmentVariable("WSNEXUS_CHECK_ID","../invalid");
    Require(RunNative()==64);
    Environment.SetEnvironmentVariable("WSNEXUS_CHECK_ID",suffixId);
    Environment.SetEnvironmentVariable("WSNEXUS_INSTALL_PROBE",suffixId);
    WorkspaceCheck.Report(0,new Version(143,0,1,0));
    var receipt = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(nativeReport));
    Require(receipt.GetProperty("code").GetInt32()==0 && receipt.GetProperty("webView").GetString()=="143.0.1.0");
    Require(RunNative()==87);
    var json = File.ReadAllText(acceptance);
    var failed = JsonSerializer.Deserialize<JsonElement>(json);
    Require(!failed.GetProperty("passed").GetBoolean() && failed.GetProperty("format").GetString()=="WSNexus.InstallCheck/1"
        && !json.Contains(Path.GetTempPath()) && !json.Contains("1202555"));
    Require(RunNative()==82 && File.ReadAllText(acceptance)==json);
}
finally
{
    Environment.SetEnvironmentVariable("WSNEXUS_CHECK_ID",original);
    Environment.SetEnvironmentVariable("WSNEXUS_INSTALL_PROBE",priorProbe);
    File.Delete(nativeReport);
    File.Delete(acceptance);
}
Console.WriteLine("自检报告阶段、隐私及同名保护通过。");

static JsonElement Alerts(string origin="a",string account="A",bool notifications=true) =>
    JsonSerializer.SerializeToElement(new {origin, notifications, chats=new[]{new {threadId=1,account}},
        events=new[]{new {groupId=2,eventId=3}}, due=1, dueDay="2026-10-01"});
var routes = new NoticeRoutes();
var firstTag = NoticeRoutes.Read(Alerts()).Single(x=>x.Value.Detail.Contains("threadId")).Key;
Require(routes.Resolve(firstTag)==null);
routes.Update(Alerts());
Require(routes.Resolve()==null && routes.Resolve(mounted:true)?.Contains("threadId")==true && routes.Resolve()==null);
routes.Lock();
routes.Update(Alerts());
Require(routes.Resolve(mounted:true)==null);
foreach (var data in new[]{Alerts("b"),Alerts(account:"B"),Alerts(notifications:false)})
{
    routes.Update(data);
    Require(routes.Resolve(firstTag)==null);
}
// A notification can arrive either before the snapshot or before the page listener.
var all=NoticeRoutes.Read(Alerts());
foreach (var pair in all)
{
    routes.Lock();
    Require(routes.Resolve(pair.Key,mounted:true)==null);
    routes.Update(Alerts());
    Require(routes.Resolve()==pair.Value.Detail && routes.Resolve()==null);
    routes.Lock();
    routes.Update(Alerts());
    Require(routes.Resolve(pair.Key)==null);
    routes.Update(Alerts(notifications:false));
    Require(routes.Resolve(mounted:true)==null);
    routes.Update(Alerts());
    Require(routes.Resolve()==null);
}
Console.WriteLine("通知冷启动等待、三类目标、撤回、锁定清理、账号和工作区隔离通过。");

static async Task CheckCatalogPipe()
{
    const string title="合成目录群",jid="123456789-123456@g.us";
    var name="WSNexus-Test-"+Guid.NewGuid().ToString("N");
    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var stop=timeout.Token;
    ChromeCatalog Open()=>new(title,name,TimeSpan.FromSeconds(30));
    NamedPipeClientStream Client()=>new(".",name,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
    async Task<JsonElement> Send(object frame,string expected)
    {
        using var client=Client();
        await client.ConnectAsync(stop);
        await GroupPipeProtocol.Send(client,frame as byte[]??JsonSerializer.SerializeToUtf8Bytes(frame),stop);
        var response=JsonSerializer.Deserialize<JsonElement>(await GroupPipeProtocol.Read(client,stop));
        Require(response.Text("state")==expected);
        Require(response.EnumerateObject().Count()==(expected=="ready"?2:1));
        return response;
    }
    using var reader=Open();
    try
    {
        using var other=Open();
        throw new Exception("同名管道不应允许重复监听。");
    }
    catch(InvalidOperationException e) when(e.Message.Contains("独占")) { }
    var observe=new {op="observe",title,jid};
    await Send(observe,"rejected");
    Require((await Send(new {op="scope"},"ready")).Text("title")==title);
    await Send(new {op="waiting"},"waiting");
    await Send(new {op="waiting",reason="ambiguous"},"waiting");
    Require(reader.Poll().Status.Contains("多个编号") && reader.Poll().Jid=="");
    foreach(var invalid in new object[]{
        """{"op":"\uD800"}"""u8.ToArray(),"""{"op":"observe","jid":"a","jid":"b"}"""u8.ToArray(),
        new {op="waiting",reason="unknown"},new {op="scope",members=Array.Empty<string>()},
        new {op="observe",title=title+" ",jid},new {op="observe",title,jid="123456@c.us"},
        new {op="observe",title,jid=new[]{jid,"999999@g.us"}},new {op="observe",title,jid,body="模拟"},
        new {op="observe",title,jid,members=Array.Empty<string>()}
    }) await Send(invalid,"rejected");
    Require(reader.Poll().Jid=="");
    await Send(new {op="scope"},"ready");
    await Send(observe,"saved");
    while(reader.Poll().Jid=="")await Task.Delay(10,stop);
    Require(reader.Poll().Jid==jid);

    // A completed review releases the pipe even before disposal. A partial
    // request on the next review must also release it immediately upon close.
    using(var pending=Open())
    using(var partial=Client())
    {
        await partial.ConnectAsync(stop);
        await partial.WriteAsync(new byte[]{1},stop);
        pending.Dispose();
    }
    using var expired=new ChromeCatalog(title,name,TimeSpan.FromMilliseconds(100));
    try
    {
        while(expired.Poll().Jid=="")await Task.Delay(10,stop);
        throw new Exception("超时不能返回群编号。");
    }
    catch(InvalidOperationException e) when(e.Message.Contains("超时")) { }
    using var reopened=Open();
    await Send(observe,"rejected");
    Require(reopened.Poll().Jid=="" && reader.Poll().Jid==jid);
}
await CheckCatalogPipe();
Console.WriteLine("单群目录管道独占、精确群名、只收编号、超时及关闭释放通过。");
