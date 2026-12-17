using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nexus.Windows;

// The diagnostic deliberately has no path, credential or open session parameter.
internal static class WorkspaceCheck
{
    static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException();
    }

    static JsonElement Call(DesktopSession db, string action, string? session = null, object? args = null, bool denied = false)
    {
        var request = JsonSerializer.Serialize(new { id=1, action, session, args=args ?? new {} });
        var reply = JsonSerializer.Deserialize<JsonElement>(db.Dispatch(request));
        if (!denied) return reply.GetProperty("result");
        Require(reply.TryGetProperty("error", out _) && !reply.TryGetProperty("result", out _));
        return default;
    }

    public static int Run(bool backup)
    {
        int stage = 75;
        DirectoryInfo? root = null;
        try
        {
            root = Directory.CreateTempSubdirectory("nc-");
            string folder = Path.Combine(root.FullName, "a");
            var credentials = new { password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) };
            string marker = Guid.NewGuid().ToString("N");
            const string phone = "+12025550101";
            string previous;
            int threadId;
            using (var first = new DesktopSession(folder))
            {
                previous = Call(first,"session.create",args:credentials).Text("session");
                stage = 76;
                var row = new { phone, slot="001", device="检查设备", note=marker };
                Call(first,"registry.save",previous,new {row});
                Require(Call(first,"desk.people",previous).GetArrayLength() == 0);
                int customerId = Call(first,"customers.save",previous,new {name="检查客户",phone}).Int("id");
                threadId = Call(first,"workspace.start",previous,new {customerId,account="A"}).Int("threadId");
                Call(first,"workspace.draft",previous,new {threadId,text=marker});

                stage = 77;
                Call(first,"session.lock",previous);
                Call(first,"registry.list",previous,denied:true);
            }

            var bytes = File.ReadAllBytes(Path.Combine(folder,"workspace.db"));
            Require(bytes.Length > 512 && !bytes.AsSpan().StartsWith("SQLite format 3"u8) &&
                bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)) < 0);

            stage = 78;
            using var reopened = new DesktopSession(folder);
            Call(reopened,"session.unlock",args:new {password=Guid.NewGuid().ToString("N")},denied:true);
            stage = 79;
            string current = Call(reopened,"session.unlock",args:credentials).Text("session");
            Call(reopened,"registry.list",previous,denied:true);
            var saved = Call(reopened,"registry.list",current).GetProperty("rows").EnumerateArray().Single();
            var customer = Call(reopened,"desk.people",current).EnumerateArray().Single();
            Require(saved.Text("phone")==phone && saved.Text("slot")=="001" && saved.Text("note")==marker &&
                customer.Text("name")=="检查客户" && customer.Text("phone")==phone &&
                Call(reopened,"workspace.thread",current,new {threadId}).Text("draft")==marker);

            stage = 80;
            using var other = new DesktopSession(Path.Combine(root.FullName,"b"));
            string token = Call(other,"session.create",args:credentials).Text("session");
            Call(other,"registry.list",current,denied:true);
            Require(Call(other,"registry.list",token).Int("total")==0 && Call(other,"desk.people",token).GetArrayLength()==0);
            Call(other,"session.lock",token);

            if (backup)
            {
                stage = 84;
                Call(reopened,"maintenance.schedule",current,new {minutes=15,copies=1});
                var job = Call(reopened,"maintenance.tick",current);
                Require(job.Flag("created") && !Call(reopened,"maintenance.tick",current).Flag("created"));
                var id = job.Text("id");
                var copy = Call(reopened,"maintenance.backups",current).GetProperty("rows").EnumerateArray().Single();
                Require(copy.Text("id")==id && copy.Text("kind")=="auto");

                stage = 85;
                const string confirm="恢复当前工作区";
                string Preview() => Call(reopened,"maintenance.preview",current,new {id}).Text("preview");
                var stale = Preview();
                Call(reopened,"workspace.draft",current,new {threadId,expectedDraft=marker,text="第二份草稿"});
                Call(reopened,"maintenance.restore",current,new {id,preview=stale,confirm},denied:true);
                Require(Call(reopened,"workspace.thread",current,new {threadId}).Text("draft")=="第二份草稿");
                var result = Call(reopened,"maintenance.restore",current,new {id,preview=Preview(),confirm});
                Require(result.Flag("restored"));
                Call(reopened,"registry.list",current,denied:true);
                Call(reopened,"session.lock",current);

                stage = 86;
                current = Call(reopened,"session.unlock",args:credentials).Text("session");
                var health = Call(reopened,"maintenance.health",current);
                Require(health.Flag("integrity") && health.Int("missing")==0 && health.Int("stale")==0 &&
                    health.Int("version")==DesktopSession.SchemaVersion &&
                    Call(reopened,"workspace.thread",current,new {threadId}).Text("draft")==marker &&
                    Call(reopened,"registry.list",current).GetProperty("rows").EnumerateArray().Single().Text("note")==marker);
                var fallback = result.Text("fallback");
                Require(Call(reopened,"maintenance.preview",current,new {id=fallback}).Text("preview")!="");
            }
            Call(reopened,"session.lock",current);
            stage = 0;
        }
        catch (Exception) { if (stage==0) stage = 81; }
        finally
        {
            try { root?.Delete(recursive:true); }
            catch (Exception) { if (stage==0) stage = 81; }
        }
        return stage;
    }

    // The launcher supplies only a random numeric suffix. Never overwrite an existing report.
    public static void Report(int code, Version? webView, string? launchError = null)
    {
        var id = Environment.GetEnvironmentVariable("WSNEXUS_CHECK_ID");
        if (id is not {Length: > 0 and <= 20} || !id.All(char.IsAsciiDigit)) return;
        (int Code,string Name)[] checks = [
            (70,"打开 Windows 窗口和界面资源"), (71,"启动 Edge WebView2"), (72,"加载 SQLCipher 数据组件"),
            (73,"收到工作区页面的首次响应"), (74,"打开示例并显示运行总览"), (83,"打开模拟到期提醒并返回总览"),
            (75,"创建临时加密资料库"), (76,"分别写入同号的独立登记、客户和草稿"),
            (77,"锁定后拒绝读取，检查文件加密状态"), (78,"拒绝错误密码"),
            (79,"重新打开并核对记录，拒绝旧会话"), (80,"确认另一份资料库独立且为空"),
            (84,"自动备份并避免重复"), (85,"拒绝过时预览，生成恢复前副本并还原"),
            (86,"检查恢复后的草稿、号码、库版本、完整性与回退副本"), (81,"清理临时测试库")
        ];
        try
        {
            if (Environment.GetEnvironmentVariable("WSNEXUS_INSTALL_PROBE")==id &&
                Environment.GetEnvironmentVariable("WSNEXUS_QA_ONLY")=="1")
            {
                using var result = new FileStream(Path.Combine(Path.GetTempPath(), $"WS-Nexus-probe-{id}.json"),
                    FileMode.CreateNew,FileAccess.Write,FileShare.None);
                JsonSerializer.Serialize(result,new {code,webView,launchError,version=typeof(WorkspaceCheck).Assembly.GetName().Version,
                    schema=DesktopSession.SchemaVersion});
                return;
            }
            var path = Path.Combine(Path.GetTempPath(), $"WS-Nexus-check-{id}.txt");
            using var file = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            using var text = new StreamWriter(file,new UTF8Encoding(true));
            text.WriteLine($"WS Nexus {typeof(WorkspaceCheck).Assembly.GetName().Version?.ToString(3)} · 本机检查");
            text.WriteLine($"Windows 版本号 {Environment.OSVersion.Version.Build} · WebView2 {webView?.ToString() ?? "未获取"}");
            text.WriteLine(code==0 ? "全部通过，可以打开 Nexus.Windows.exe。" : $"检查未完成，返回码 {code}。");
            if (launchError!=null) text.WriteLine($"启动失败于 {launchError}");
            if (code!=0 && !checks.Any(c=>c.Code==code)) return;
            foreach (var check in checks)
            {
                bool done = code!=check.Code;
                text.WriteLine($"{(done ? "通过" : "未完成")}  {check.Name}");
                if (!done) break;
            }
            text.WriteLine("本次仅使用合成数据，未打开日常资料库。");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
