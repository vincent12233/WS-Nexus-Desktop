using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Nexus.Windows;

internal sealed record WorkspaceScope(string Key, string? Folder)
{
    public bool StartupCheck => Key.StartsWith("check-", StringComparison.Ordinal);

    public static WorkspaceScope Parse(string[] args)
    {
        if (args is ["--check-startup"])
        {
            string name = "check-" + Guid.NewGuid().ToString("N");
            return new(name, Path.Combine(Path.GetTempPath(), name));
        }
        if (args.All(x => x.Equals("----AppNotificationActivated:",StringComparison.OrdinalIgnoreCase) ||
                          x.Equals("-Embedding",StringComparison.OrdinalIgnoreCase) ||
                          x.Equals("/Embedding",StringComparison.OrdinalIgnoreCase)) &&
            Environment.GetEnvironmentVariable("WSNEXUS_QA_ONLY") != "1")
            return new("local", null);

        if (args is not ["--qa-workspace",var path,"--qa-id",var key] || !Guid.TryParseExact(key,"N",out var id))
            throw new InvalidDataException("启动参数无效。");
        key = id.ToString("N");
        var parent = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string expected = Path.Combine(parent,"Temp","WSNexus-Next-QA-"+key);
        if (!string.Equals(path,expected,StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(expected) || expected.StartsWith(@"\\",StringComparison.Ordinal))
            throw new InvalidDataException("合成工作区地址与标识不匹配。");
        ValidateDirectory(path,key);
        return new("qa-"+key, path);
    }

    public DesktopSession OpenSession()
    {
        if (Folder == null) return new DesktopSession();
        if (StartupCheck) return new DesktopSession(Folder);
        // WebView initialization can take several seconds after the command line is parsed.
        ValidateDirectory(Folder,Key[3..]);
        return new DesktopSession(Folder,title=>{
            ValidateDirectory(Folder,Key[3..]);
            return new ChromeCatalog(title);
        });
    }

    static void ValidateDirectory(string path, string key)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("请使用本机独立验收目录。");
        string marker = Path.Combine(path,"qa.identity");
        CheckFile(new FileInfo(marker));
        if (new FileInfo(marker).Length > 128 || File.ReadAllText(marker).Trim() != "WSNexus-Next-QA/1 "+key)
            throw new InvalidDataException("合成工作区标识无效。");
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos("workspace.db*"))
            CheckFile(entry);
    }

    static void CheckFile(FileSystemInfo file)
    {
        if (file is not FileInfo || !file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("合成工作区文件无效。");
        using var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite|FileShare.Delete);
        if (!OperatingSystem.IsWindows() || !GetFileInformationByHandle(handle,out var info) || info.LinkCount != 1)
            throw new InvalidDataException("合成工作区文件不能和其他目录共用。");
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileInfoByHandle
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, High, Low, LinkCount, IndexHigh, IndexLow;
    }
    [DllImport("kernel32")] static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoByHandle info);
}
