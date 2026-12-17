using System.Security.Cryptography;
using System.Text.Json;

namespace Nexus.Windows;

// A release lives in a new directory. The Start menu shortcut is the only active-version
// pointer, so a rejected copy or a failed startup check cannot replace the working app.
internal sealed class LocalInstall(string root, string shortcut, Func<string,string> target,
    Action<string,string> createLink, Func<string,int> probe)
{
    const string Exe = "Nexus.Windows.exe", Index = "Nexus.files.sha256", Stamp = "installed.json";
    sealed record Release(Version Version, int Schema, string Digest, string? Previous);

    static string Hash(string file)
    {
        Check(!File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint));
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    static void Check(bool ok, string reason = "程序文件不完整或已变更，请使用完整解压的原始安装包。")
    {
        if (!ok) throw new InvalidDataException(reason);
    }

    internal static void Local(string path)
    {
        Check(Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal) &&
            new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Network, "请在本机磁盘上安装。");
        for (string? part=path; part!=null; part=Path.GetDirectoryName(part))
            if (File.Exists(part) || Directory.Exists(part))
                Check(!File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint), "不能通过目录链接安装。");
    }

    // Ignore unrelated files beside the extracted app. Verify the bytes at the destination.
    internal static void Verify(string folder, string digest, string? source = null)
    {
        string index = Path.Combine(folder,Index);
        if (source!=null) File.Copy(Path.Combine(source,Index),index);
        Check(Hash(index)==digest);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>();
        foreach (var line in File.ReadLines(index))
        {
            Check(line.Length>66 && line[64..66]=="  ");
            var relative = line[66..].Replace('\\','/');
            Check(files.Add(relative) && !relative.Contains(':') &&
                relative.Split('/').All(p=>p is not ("" or "." or "..") && p.TrimEnd(' ','.')==p));
            Check(relative.StartsWith("Device/",StringComparison.OrdinalIgnoreCase)
                ? relative is "Device/login.mjs" or "Device/LICENSES.txt" or "Device/node.exe" or "Device/NODE-LICENSE.txt"
                : Path.GetExtension(relative).ToLowerInvariant() is ".dll" or ".exe" or ".winmd" or
                  ".cmd" or ".json" or ".png" or ".pri" or ".xbf" or ".html" or ".mui" or ".pdb" or ".config");
            var file = Path.Combine(folder,relative);
            var from = Path.Combine(source??folder,relative);
            var parent = Path.GetDirectoryName(from)!;
            if (folders.Add(parent)) Local(parent);
            if (source!=null)
            {
                Check(!File.GetAttributes(from).HasFlag(FileAttributes.ReparsePoint));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.Copy(from,file);
            }
            Check(Hash(file)==line[..64]);
        }
        Check(files.Contains(Exe) && files.Contains("Nexus.Windows.dll") && files.Contains("Nexus.Core.dll") &&
              files.Contains("WebView2Loader.dll") && files.Contains("e_sqlcipher.dll"));
        Check(files.Contains("Device/login.mjs")==files.Contains("Device/LICENSES.txt") &&
              files.Contains("Device/node.exe")==files.Contains("Device/NODE-LICENSE.txt") &&
              (!files.Contains("Device/node.exe") || files.Contains("Device/login.mjs")));
        foreach (var file in Directory.EnumerateFiles(folder))
            if (Path.GetExtension(file).ToLowerInvariant() is ".dll" or ".exe") Check(files.Contains(Path.GetFileName(file)));
        if (source!=null && Directory.Exists(Path.Combine(source,"Notices")))
        {
            Local(Path.Combine(source,"Notices"));
            var notices = Directory.CreateDirectory(Path.Combine(folder,"Notices"));
            foreach (var file in Directory.EnumerateFiles(Path.Combine(source,"Notices")))
                if (Path.GetExtension(file).ToLowerInvariant() is ".txt" or ".md" &&
                    !File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                    File.Copy(file,Path.Combine(notices.FullName,Path.GetFileName(file)));
        }
    }

    string Folder(string? id)
    {
        Check(Guid.TryParseExact(id,"N",out _), "找不到上一次安装记录，未切换版本。");
        var path = Path.Combine(root,id!);
        Local(path);
        return path;
    }

    Release Read(string id)
    {
        var stamp = Path.Combine(Folder(id),Stamp);
        Local(stamp);
        var record = JsonSerializer.Deserialize<Release>(File.ReadAllText(stamp));
        Check(record is {Version:not null,Schema:>0,Digest.Length:64} && record.Digest.All(Uri.IsHexDigit),
            "安装记录无效，请保留原目录。");
        return record!;
    }

    internal string ActiveTarget() => target(shortcut);

    public Version Apply(string source, Version version, int schema, bool rollback,
        Action<Version?,Version,int,string>? confirm = null)
    {
        Local(root);
        Local(shortcut);
        Local(source);
        Directory.CreateDirectory(root);
        using var guard = File.Open(Path.Combine(root,"install.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        string? active = null;
        Release? current = null;
        if (File.Exists(shortcut))
        {
            string path = target(shortcut);
            active = Path.GetFileName(Path.GetDirectoryName(path));
            Check(Guid.TryParseExact(active,"N",out _) && path.Equals(Path.Combine(Folder(active),Exe),StringComparison.OrdinalIgnoreCase),
                "开始菜单已有其他同名快捷方式，未覆盖。");
            current = Read(active!);
        }

        string? candidate = null;
        string pending = Path.Combine(Path.GetDirectoryName(shortcut)!,Guid.NewGuid().ToString("N")+".lnk");
        try
        {
            Release selected;
            string folder;
            if (rollback)
            {
                folder = Folder(current?.Previous);
                selected = Read(current!.Previous!);
                Check(current.Schema==selected.Schema,
                    "两个版本的资料库结构不同，不能直接回退。请保留当前资料库，仅用升级前的加密副本在独立环境核验旧版。");
                confirm?.Invoke(current.Version,selected.Version,selected.Schema,selected.Digest);
                Verify(folder,selected.Digest);
            }
            else
            {
                Check(current==null || (schema>=current.Schema && version>=current.Version),
                    "当前安装的版本更新。请使用回退入口，勿覆盖旧版。");
                var digest = Hash(Path.Combine(source,Index));
                confirm?.Invoke(current?.Version,version,schema,digest);
                if (current?.Digest==digest)
                {
                    folder = Folder(active);
                    selected = current;
                    Verify(folder,digest);
                }
                else
                {
                    folder = Folder(Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(folder);
                    candidate = folder;
                    Verify(folder,digest,source);
                    selected = new(version,schema,digest,active);
                    File.WriteAllText(Path.Combine(folder,Stamp),JsonSerializer.Serialize(selected));
                }
            }

            var exe = Path.Combine(folder,Exe);
            int result = probe(exe);
            Check(result==0,$"新程序未通过本机检查（{result}）。请运行 Check-Startup.cmd 查看原因。");
            // A startup check can take time. Do not activate a release changed while it ran.
            Verify(folder,selected.Digest);
            if (candidate==null && !rollback) return selected.Version;
            createLink(pending,exe);
            Check(target(pending).Equals(exe,StringComparison.OrdinalIgnoreCase), "快捷方式核对失败。");
            Check(current==null || target(shortcut).Equals(Path.Combine(Folder(active),Exe),StringComparison.OrdinalIgnoreCase),
                "检查期间开始菜单快捷方式有变动，未切换版本。");
            File.Move(pending,shortcut,overwrite:current!=null);
            candidate = null;
            return selected.Version;
        }
        finally
        {
            // Never delete a previous installation or follow an arbitrary user-supplied path.
            try { File.Delete(pending); if (candidate!=null) Directory.Delete(candidate,recursive:true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
