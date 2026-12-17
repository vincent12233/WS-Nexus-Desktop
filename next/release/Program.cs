using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Nexus.Windows;

namespace Nexus;

internal static class Program
{
    internal const string Index="Nexus.files.sha256", Manifest="update-next.json";
    internal static readonly string[] Binaries=["Nexus.Windows.exe","Nexus.Windows.dll","Nexus.Core.dll"];
    const string Resource="Nexus.ReleaseSigner";

    static async Task<int> Main(string[] args)
    {
        try
        {
            using var cert=X509CertificateLoader.LoadCertificate(Pinned());
            using var key=cert.GetRSAPublicKey()!;
            switch(args)
            {
                case ["readiness"]:
                    if(OperatingSystem.IsWindows())return WindowsSigner.Readiness(cert);
                    Console.Error.WriteLine("请在 Windows 签名机上检查本机条件。当前系统未检查。");
                    return 2;
                case ["sign",var source,var output,var tool,var thumbprint,var timestamp]:
                    if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException(
                        "需要 Windows、Windows SDK SignTool、可信代码签名证书及更新清单签名私钥。未签名。");
                    await WindowsSigner.Sign(source,output,tool,thumbprint,timestamp,cert);
                    break;
                case ["verify",var folder]:
                    await Verify(folder,key,null);
                    Console.WriteLine("更新签名、ZIP 及安装文件通过。尚未核对原生验收报告。");
                    break;
                case ["verify",var release,var report]:
                    await Verify(release,key,report);
                    Console.WriteLine("更新签名、ZIP、安装文件与同版原生验收报告一致。");
                    break;
                case ["report",var build,var result]:
                    var directory=Path.GetFullPath(build);
                    string digest=Hash(Path.Combine(directory,Index));
                    LocalInstall.Verify(directory,digest);
                    VerifyReport(result,Inspect(directory),digest);
                    Console.WriteLine("原生验收报告与本机解压目录一致。本项未检查发布者签名。");
                    break;
                case ["self-test",var sample]:
                    await ReleaseChecks.Run(sample);
                    break;
                default:
                    Console.Error.WriteLine("readiness\nsign <发布目录> <新输出目录> <SignTool 完整路径> <代码证书指纹> <时间戳地址>\n"+
                        "verify <签名输出目录> [原生验收报告]\nreport <解压目录> <原生验收报告>\nself-test <发布目录>");
                    return 2;
            }
            return 0;
        }
        catch(Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    static byte[] Pinned()
    {
        using var input=typeof(Program).Assembly.GetManifestResourceStream(Resource)!;
        using var bytes=new MemoryStream();
        input.CopyTo(bytes);
        return bytes.ToArray();
    }

    internal static string Hash(string path)
    {
        using var input=File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    // Inspect PE metadata only. Never load or execute the build in the signer process.
    internal static (string Version,int Schema) Inspect(string folder)
    {
        string core=Path.Combine(folder,"Nexus.Core.dll");
        var version=AssemblyName.GetAssemblyName(core).Version!;
        if(version.Revision!=0 || version!=AssemblyName.GetAssemblyName(Path.Combine(folder,"Nexus.Windows.dll")).Version)
            throw new InvalidDataException("桌面程序和核心组件版本不一致。");
        using var pe=new PEReader(File.OpenRead(core));
        var meta=pe.GetMetadataReader();
        var pin=meta.ManifestResources.Select(meta.GetManifestResource)
            .Single(row=>meta.GetString(row.Name)==Resource && row.Implementation.IsNil);
        var data=pe.GetSectionData(pe.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress);
        var reader=data.GetReader(checked((int)pin.Offset),data.Length-(int)pin.Offset);
        if(!reader.ReadBytes(reader.ReadInt32()).SequenceEqual(Pinned()))
            throw new InvalidDataException("工作台内置更新证书不符。");
        var desktop=meta.TypeDefinitions.Select(meta.GetTypeDefinition)
            .Single(t=>meta.GetString(t.Namespace)=="Nexus" && meta.GetString(t.Name)=="DesktopSession");
        var schema=desktop.GetFields().Select(meta.GetFieldDefinition)
            .Single(f=>meta.GetString(f.Name)=="SchemaVersion").GetDefaultValue();
        return (version.ToString(3),meta.GetBlobReader(meta.GetConstant(schema).Value).ReadInt32());
    }

    internal static void Pack(string folder,string output,RSA key)
    {
        string version=Inspect(folder).Version;
        var index=Path.Combine(folder,Index);
        string[] lines=File.ReadAllLines(index);
        string[] paths=lines.Select(line=>line[66..].Replace('\\','/')).ToArray();
        // Only Authenticode may change the original PE hashes. Check everything else unchanged.
        File.WriteAllLines(index,paths.Select((path,i)=>Binaries.Contains(path)
            ? Hash(Path.Combine(folder,path))+"  "+path : lines[i]));
        LocalInstall.Verify(folder,Hash(index));
        Directory.CreateDirectory(output);
        string name=$"WS-Nexus-{version}-Windows-x64.zip",file=Path.Combine(output,name);
        using(var zip=ZipFile.Open(file,ZipArchiveMode.Create))
            foreach(var path in paths.Append(Index))zip.CreateEntryFromFile(Path.Combine(folder,path),path);
        long size=new FileInfo(file).Length;
        string sha256=Hash(file).ToLowerInvariant();
        var message=Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"WSNexus/next/update/v1\nwin-x64\n{version}\n{size}\n{sha256}\n"));
        string signature=Convert.ToBase64String(key.SignData(message,HashAlgorithmName.SHA256,RSASignaturePadding.Pss));
        File.WriteAllBytes(Path.Combine(output,Manifest),JsonSerializer.SerializeToUtf8Bytes(new {version,size,sha256,signature}));
        File.WriteAllText(Path.Combine(output,"SHA256.txt"),sha256+"  "+name+"\n");
    }

    // Replay the assets locally through the exact release parser and downloader in the app.
    sealed class Assets(string folder):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var zip=new FileInfo(Directory.EnumerateFiles(folder,"WS-Nexus-*-Windows-x64.zip").Single());
            var manifest=new FileInfo(Path.Combine(folder,Manifest));
            HttpContent content=request.RequestUri!.Segments[^1] switch {
                "latest"=>new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new {
                    draft=false,prerelease=false,tag_name="v"+zip.Name["WS-Nexus-".Length..^"-Windows-x64.zip".Length],
                    assets=new[]{manifest,zip}.Select((asset,i)=>new {id=i+1,name=asset.Name,size=asset.Length,state="uploaded"})
                })),
                "1"=>new StreamContent(manifest.OpenRead()),
                "2"=>new StreamContent(zip.OpenRead()),
                _=>throw new InvalidDataException()
            };
            return Task.FromResult(new HttpResponseMessage{Content=content});
        }
    }

    internal static async Task Verify(string output,RSA key,string? report)
    {
        using var feed=new PackageFeed(new Assets(output),key.ExportParameters(false));
        var release=await feed.LatestAsync("",default);
        var temp=Directory.CreateTempSubdirectory("WSNexus-verify-");
        try
        {
            string file=await feed.DownloadAsync(release,temp.FullName,"",_=>{},default);
            string folder=Path.Combine(temp.FullName,"payload");
            ZipFile.ExtractToDirectory(file,folder);
            string digest=Hash(Path.Combine(folder,Index));
            LocalInstall.Verify(folder,digest);
            var package=Inspect(folder);
            if(package.Version!=release.Version.ToString())throw new InvalidDataException("安装包与签名版本不一致。");
            if(report!=null)VerifyReport(report,package,digest);
        }
        finally{temp.Delete(true);}
    }

    internal static void VerifyReport(string file,(string Version,int Schema) package,string digest)
    {
        var row=JsonElement.Parse(File.ReadAllBytes(file),new JsonDocumentOptions{AllowDuplicateProperties=false});
        string? Text(string field)=>row.GetProperty(field).GetString();
        if(Text("format")!="WSNexus.InstallCheck/1" || !row.GetProperty("passed").GetBoolean() ||
           Text("phase")!="complete" || row.GetProperty("code").GetInt32()!=0 || Text("version")!=package.Version ||
           Text("manifestSha256")!=digest || row.GetProperty("windowsBuild").GetInt32()<22621 ||
           Text("architecture")!="X64" || Text("mode")!="same-version" || row.GetProperty("schema").GetInt32()!=package.Schema ||
           !Version.TryParse(Text("webView2"),out var runtime) || runtime.Major==0)
            throw new InvalidDataException("Windows 原生验收未通过，或报告与当前安装包不符。");
    }
}
