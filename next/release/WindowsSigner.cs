using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Nexus.Windows;

namespace Nexus;

[SupportedOSPlatform("windows")]
internal static class WindowsSigner
{
    const string CodeSigning="1.3.6.1.5.5.7.3.3";

    static bool Current(X509Certificate2 cert)=>
        cert.NotBefore<=DateTime.Now && cert.NotAfter>=DateTime.Now && cert.HasPrivateKey;

    static bool Code(X509Certificate2 cert)=>cert.Subject!=cert.Issuer &&
        cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(ext=>
            ext.EnhancedKeyUsages.Cast<Oid>().Any(usage=>usage.Value==CodeSigning)) && Current(cert);

    static X509Certificate2? UpdateKey(X509Certificate2Collection certificates,X509Certificate2 pinned)=>
        certificates.FirstOrDefault(c=>c.PublicKey.Oid.Value==pinned.PublicKey.Oid.Value &&
            c.GetPublicKey().AsSpan().SequenceEqual(pinned.GetPublicKey()) && Current(c));

    static bool HasSdk()
    {
        var installed=Microsoft.Win32.Registry.GetValue(
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows Kits\Installed Roots","KitsRoot10",null) as string;
        var fallback=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),"Windows Kits","10");
        foreach(string? root in new[]{installed,fallback})
        {
            if(root==null || !Path.IsPathFullyQualified(root) || Path.GetPathRoot(root) is not {Length:3} drive ||
                new DriveInfo(drive).DriveType!=DriveType.Fixed)continue;
            string bin=Path.Combine(root,"bin");
            if(!Directory.Exists(bin))continue;
            if(Directory.EnumerateDirectories(bin,"10.*").Append(bin)
                .Any(dir=>File.Exists(Path.Combine(dir,"x64","signtool.exe"))))return true;
        }
        return false;
    }

    // Keep this separate from chain building, key acquisition and all signing operations.
    internal static int Readiness(X509Certificate2 pinned)
    {
        bool? code=null,update=null,tool=null;
        try
        {
            using var store=new X509Store(StoreName.My,StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly|OpenFlags.OpenExistingOnly);
            var certificates=store.Certificates;
            code=certificates.Any(Code);
            update=UpdateKey(certificates,pinned)!=null;
        }
        catch(Exception){ /* Never print certificate or provider diagnostics. */ }
        try { tool=HasSdk(); }
        catch(Exception){ /* An inaccessible SDK directory is not proof that the tool is missing. */ }
        static string Status(bool? found)=>found switch {true=>"已找到",false=>"未找到",null=>"无法检查"};
        Console.WriteLine($"代码签名证书及私钥标志　{Status(code)}");
        Console.WriteLine($"匹配的更新公钥及私钥标志　{Status(update)}");
        Console.WriteLine($"Windows SDK 的 x64 SignTool　{Status(tool)}");
        Console.WriteLine("仅核对本机条件。未读取私钥、验证信任链、请求时间戳或签名。");
        if(code==null || update==null || tool==null)return 2;
        return code==true && update==true && tool==true ? 0 : 1;
    }

    static void Run(string tool,params string[] args)
    {
        var start=new ProcessStartInfo(tool){UseShellExecute=false};
        foreach(var arg in args)start.ArgumentList.Add(arg);
        using var process=Process.Start(start)!;
        process.WaitForExit();
        // With /tw, a missing timestamp is a warning (exit 2), not a successful release.
        if(process.ExitCode!=0)throw new InvalidOperationException($"SignTool 未通过，返回码 {process.ExitCode}。");
    }

    internal static async Task Sign(string source,string output,string tool,string id,string timestamp,X509Certificate2 pinned)
    {
        if(!Path.IsPathFullyQualified(tool) || !File.Exists(tool) ||
           !Path.GetFileName(tool).Equals("signtool.exe",StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请指定 Windows SDK 的 SignTool 完整路径。");
        if(!Uri.TryCreate(timestamp,UriKind.Absolute,out var uri) || uri.Scheme is not ("https" or "http") ||
           uri.UserInfo!="")throw new ArgumentException("请指定受信任的 RFC 3161 时间戳服务地址。");
        source=Path.GetFullPath(source);
        string dest=Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        LocalInstall.Local(source);
        LocalInstall.Local(dest);
        if(dest.StartsWith(Path.TrimEndingDirectorySeparator(source)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("签名输出需放在原发布目录之外。");
        if(Directory.Exists(dest) || File.Exists(dest))throw new IOException("输出路径已占用，请另选新目录。");
        using var store=new X509Store(StoreName.My,StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly|OpenFlags.OpenExistingOnly);
        var certificates=store.Certificates;
        using var code=certificates.Find(X509FindType.FindByThumbprint,id,false).SingleOrDefault(Code)
            ??throw new InvalidOperationException("缺少有效的代码签名证书或对应私钥。");
        using var chain=new X509Chain();
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(CodeSigning));
        if(!chain.Build(code))
            throw new InvalidOperationException("请选择通过 Windows 信任检查的代码签名证书。");
        using var publisher=UpdateKey(certificates,pinned)
            ??throw new InvalidOperationException("缺少匹配的更新清单签名证书或对应私钥。");
        using var privateKey=publisher.GetRSAPrivateKey()??throw new InvalidOperationException("更新签名需要 RSA 私钥。");
        using var publicKey=pinned.GetRSAPublicKey()!;

        string work=Path.Combine(Path.GetDirectoryName(dest)!,"WSNexus-stage-"+Guid.NewGuid().ToString("N"));
        string payload=Path.Combine(work,"payload"),assets=Path.Combine(work,"assets");
        Directory.CreateDirectory(payload);
        try
        {
            LocalInstall.Verify(payload,Program.Hash(Path.Combine(source,Program.Index)),source);
            Program.Inspect(payload);
            if(!File.Exists(Path.Combine(payload,"Check-Install.cmd")))
                throw new InvalidDataException("缺少原生安装验收入口。");
            string node=Path.Combine(payload,"Device","node.exe");
            if(File.Exists(node))Run(tool,"verify","/pa","/all",node);
            foreach(var item in Program.Binaries)
            {
                string file=Path.Combine(payload,item);
                Run(tool,"sign","/fd","SHA256","/sha1",code.Thumbprint,"/tr",timestamp,"/td","SHA256",file);
                Run(tool,"verify","/pa","/all","/tw",file);
                // X509CertificateLoader accepts a DER/PEM certificate, not an Authenticode PE.
#pragma warning disable SYSLIB0057
                using var actual=X509Certificate.CreateFromSignedFile(file);
#pragma warning restore SYSLIB0057
                if(!actual.GetRawCertData().SequenceEqual(code.RawData))
                    throw new InvalidDataException("程序签名身份与所选证书不一致。");
            }
            Program.Pack(payload,assets,privateKey);
            await Program.Verify(assets,publicKey,null);
            Directory.Move(assets,dest);
            Console.WriteLine("代码签名、时间戳及更新签名验证通过。待原生验收，尚未发布。");
        }
        finally{Directory.Delete(work,true);}
    }
}
