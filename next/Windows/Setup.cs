using System.Diagnostics;

namespace Nexus.Windows;

internal sealed partial class DesktopApp
{
    private static void RequireExited()
    {
        using var self = Process.GetCurrentProcess();
        foreach (var app in Process.GetProcessesByName(self.ProcessName))
            using (app)
                if (app.Id != self.Id && app.SessionId == self.SessionId)
                    throw new InvalidDataException("请先退出其他 WS Nexus 窗口，包括托盘中的程序，再重试。");
    }

    private static int ProbeRelease(string exe, string? temp, string? id)
    {
        var info = new ProcessStartInfo(exe,"--check-startup")
        {
            WorkingDirectory=Path.GetDirectoryName(exe)!, UseShellExecute=false, RedirectStandardOutput=true
        };
        info.Environment["WSNEXUS_QA_ONLY"] = "1";
        info.Environment.Remove("WSNEXUS_CHECK_ID");
        info.Environment.Remove("WSNEXUS_INSTALL_PROBE");
        if (temp!=null && id!=null)
        {
            info.Environment["TMP"] = info.Environment["TEMP"] = temp;
            info.Environment["WSNEXUS_CHECK_ID"] = info.Environment["WSNEXUS_INSTALL_PROBE"] = id;
        }
        using var child = Process.Start(info)!;
        var output = child.StandardOutput.ReadToEndAsync();
        if (!child.WaitForExit(150000)) throw new InvalidDataException("本机检查超时，未切换版本。请关闭检查窗口并重试。");
        RequireExited();
        if (child.ExitCode==70 && temp==null && output.Wait(1000) && output.Result.Trim() is {Length: >0} stage)
            throw new InvalidDataException($"本机检查未通过（70）。启动失败于 {stage}。");
        return child.ExitCode;
    }

    private static LocalInstall Installer(string root,string shortcut,Func<string,int> probe)
    {
        // Use the Windows shortcut API solely to read and save a .lnk, never to run scripts.
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell",true)!)!;
        return new LocalInstall(root,shortcut,
            link=>(string)shell.CreateShortcut(link).TargetPath, (link,path)=>
            {
                var entry = shell.CreateShortcut(link);
                entry.TargetPath = path;
                entry.WorkingDirectory = Path.GetDirectoryName(path);
                entry.IconLocation = path + ",0";
                entry.Save();
            },probe);
    }

    private static void RegisterInstall(string active, string? previous, Version version)
    {
        var folder = Path.GetDirectoryName(active)!;
        string helper = Path.Combine(folder, "Nexus.Uninstall.exe");
        // Older versions have no uninstaller. Keep the newer helper on rollback.
        if (!File.Exists(helper) && previous != null)
            helper = Path.Combine(Path.GetDirectoryName(previous)!, "Nexus.Uninstall.exe");
        if (!File.Exists(helper)) return;
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WSNexus-Next");
        key.SetValue("DisplayName", "WS Nexus");
        key.SetValue("DisplayVersion", version.ToString(3));
        key.SetValue("DisplayIcon", "\"" + active + "\",0");
        key.SetValue("Publisher", "WS Nexus");
        key.SetValue("InstallLocation", folder);
        key.SetValue("UninstallString", "\"" + helper + "\"");
        key.SetValue("NoModify", 1);
        key.SetValue("NoRepair", 1);
        key.SetValue("URLInfoAbout", "https://github.com/vincent12233/WS-Nexus-Desktop/releases/latest");
        key.SetValue("InstallDate", DateTime.Today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture));
        var bytes = new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        key.SetValue("EstimatedSize", (int)((bytes + 1023) / 1024));
    }

    private static int Setup(bool rollback)
    {
        var title = rollback ? "WS Nexus · 回退程序版本" : "WS Nexus · 安装或升级";
        string plan = rollback ? "切回上一次安装且资料库结构相同的程序版本。"
            : "将本次解压的程序安装到当前用户的应用目录，并在开始菜单添加或更新 WS Nexus。";
        void Confirm(Version? current,Version next,int schema,string digest)
        {
            string change = current == null ? $"首次安装 {next}" : $"当前 {current} → 目标 {next}";
            var summary = $"{change} · 资料库格式 v{schema}\n程序文件清单 SHA-256\n{digest}";
            if (MessageBox(0,$"{plan}\n\n{summary}\n\n请确认已备份资料并核对安装包来源。\n仅切换程序，资料库不会随版本回退。\n\n继续并运行隔离检查吗？",title,0x124)!=6)
                throw new OperationCanceledException();
        }
        try
        {
            RequireExited();
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var menu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            var setup = Installer(Path.Combine(root,"Programs","WSNexus-Next"),Path.Combine(menu,"WS Nexus.lnk"),
                exe=>ProbeRelease(exe,null,null));
            string? previous = rollback ? setup.ActiveTarget() : null;
            var version = setup.Apply(AppContext.BaseDirectory,typeof(DesktopApp).Assembly.GetName().Version!,
                DesktopSession.SchemaVersion,rollback,Confirm);
            try { RegisterInstall(setup.ActiveTarget(),previous,version); }
            catch (Exception)
            {
                MessageBox(0,"程序已安装，但未能登记到 Windows 的“安装的应用”。请检查当前用户权限后重新安装。",title,0x30);
                return 1;
            }
            MessageBox(0,$"WS Nexus {version.ToString(3)} 已通过检查。\n请从开始菜单打开 WS Nexus。\n日常资料库未修改。",title,0x40);
            return 0;
        }
        catch (OperationCanceledException) { return 0; }
        catch (Exception ex)
        {
            string why = ex is InvalidDataException ? ex.Message :
                $"请检查解压文件、磁盘空间及开始菜单权限。错误代码 0x{ex.HResult:X8}";
            MessageBox(0,why+"\n原程序和资料库已保留。",title,0x10);
            return 1;
        }
    }
}
