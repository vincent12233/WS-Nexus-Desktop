// .NET Framework on Windows 11. Do not load the installed app's runtime during removal.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class Uninstall
{
    const string Title = "卸载 WS Nexus";
    const string Registration = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WSNexus-Next";
    static readonly string Self = Application.ExecutablePath;

    static bool Same(string a, string b) { return String.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

    static void Local(string path)
    {
        for (string p = path; p != null; p = Path.GetDirectoryName(p))
            if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("不支持目录链接。");
    }

    static string Hash(string file)
    {
        Local(file);
        using (var sha = SHA256.Create())
        using (var input = File.OpenRead(file))
            return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
    }

    // Only files identified by a matching installation receipt are ours.
    internal static List<string> Files(string root, string slot)
    {
        Guid id;
        var files = new List<string>();
        if (!Guid.TryParseExact(Path.GetFileName(slot), "N", out id) || !Same(Path.GetDirectoryName(slot), root))
            return files;
        string index = Path.Combine(slot, "Nexus.files.sha256"), stamp = Path.Combine(slot, "installed.json");
        if (!File.Exists(index) || !File.Exists(stamp)) return files;
        Local(stamp);
        if (!File.ReadAllText(stamp).Contains("\"Digest\":\"" + Hash(index) + "\"")) return files;
        foreach (string row in File.ReadLines(index))
        {
            if (row.Length < 67 || row.Substring(64, 2) != "  ") throw new InvalidDataException();
            string name = row.Substring(66).Replace('/', '\\');
            foreach (string part in name.Split('\\'))
                if (part.Length == 0 || part.TrimEnd(' ', '.') != part || part.Contains(":"))
                    throw new InvalidDataException();
            string file = Path.GetFullPath(Path.Combine(slot, name));
            if (!file.StartsWith(slot + "\\", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            if (File.Exists(file) && Same(Hash(file), row.Substring(0, 64))) files.Add(file);
        }
        if (!files.Exists(f => Same(f, Path.Combine(slot, "Nexus.Windows.exe")))) return new List<string>();
        files.Add(index);
        files.Add(stamp);
        return files;
    }

    [STAThread]
    static int Main()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string root = Path.Combine(home, @"Programs\WSNexus-Next");
            string link = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "WS Nexus.lnk");
            Local(root);
            Local(Self);
            using (var guard = new FileStream(Path.Combine(root, "install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose))
            {
                string current;
                using (var key = Registry.CurrentUser.OpenSubKey(Registration))
                {
                    if (key == null || !Same(key.GetValue("UninstallString") as string, "\"" + Self + "\""))
                        throw new InvalidDataException();
                    current = key.GetValue("InstallLocation") as string;
                }
                if (MessageBox.Show("卸载当前用户的 WS Nexus 及已安装的旧版本？\n\n保留工作区、加密资料和备份。请先从系统托盘完全退出。",
                    Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return 0;
                foreach (var app in Process.GetProcessesByName("Nexus.Windows"))
                    using (app) if (app.SessionId == Process.GetCurrentProcess().SessionId)
                        throw new IOException("请从托盘完全退出 WS Nexus。");

                var files = new List<string>();
                foreach (string slot in Directory.GetDirectories(root)) files.AddRange(Files(root, slot));
                string target = Path.Combine(current, "Nexus.Windows.exe");
                if (!files.Exists(f => Same(f, Self)) || !files.Exists(f => Same(f, target))) throw new InvalidDataException();
                if (File.Exists(link))
                {
                    Local(link);
                    dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
                    if (Same((string)shell.CreateShortcut(link).TargetPath, target)) File.Delete(link);
                }
                var dirs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string file in files)
                {
                    if (!Same(file, Self)) File.Delete(file);
                    for (string d = Path.GetDirectoryName(file); !Same(d, root); d = Path.GetDirectoryName(d))
                        dirs.Add(d);
                }
                // Windows locks this executable until exit. Move only our own file out of the install folder.
                File.Move(Self, Path.Combine(home, "Temp", "WSNexus-uninstall-" + Guid.NewGuid().ToString("N") + ".exe"));
                var ordered = new List<string>(dirs);
                ordered.Sort((a,b) => b.Length.CompareTo(a.Length));
                foreach (string d in ordered)
                    if (Directory.Exists(d) && Directory.GetFileSystemEntries(d).Length == 0) Directory.Delete(d);
                Registry.CurrentUser.DeleteSubKey(Registration, false);
            }
            if (Directory.GetFileSystemEntries(root).Length == 0) Directory.Delete(root);
            MessageBox.Show("WS Nexus 已卸载。工作区和备份已保留。", Title);
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show("未完成卸载。请完全退出程序后重试。\n" + ex.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
    }
}
