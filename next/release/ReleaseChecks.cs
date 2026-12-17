using System.Security.Cryptography;
using System.Text.Json;
using Nexus.Windows;

namespace Nexus;

internal static class ReleaseChecks
{
    static async Task Reject(Func<Task> action)
    {
        try{await action();}
        catch(InvalidDataException){return;}
        throw new InvalidOperationException("错误的签名、安装包或原生报告未被拒绝。");
    }

    internal static async Task Run(string source)
    {
        var root=Directory.CreateTempSubdirectory("WSNexus-signcheck-");
        try
        {
            var payload=root.CreateSubdirectory("payload").FullName;
            string report=Path.Combine(root.FullName,"test.json"),output=Path.Combine(root.FullName,"assets");
            string index=Path.Combine(payload,Program.Index);
            source=Path.GetFullPath(source);
            LocalInstall.Verify(payload,Program.Hash(Path.Combine(source,Program.Index)),source);
            var package=Program.Inspect(payload);
            // Simulate a changed apphost in a disposable copy. No certificate store or TSA is used.
            File.AppendAllText(Path.Combine(payload,Program.Binaries[0]),"test");
            using var key=RSA.Create(2048);
            Program.Pack(payload,output,key);
            string digest=Program.Hash(index);
            File.WriteAllBytes(report,JsonSerializer.SerializeToUtf8Bytes(new {
                format="WSNexus.InstallCheck/1",passed=true,version=package.Version,manifestSha256=digest,
                windowsBuild=22621,architecture="X64",webView2="1.0.0.0",mode="same-version",schema=package.Schema,phase="complete",code=0
            }));
            await Program.Verify(output,key,report);
            using var other=RSA.Create(2048);
            await Reject(()=>Program.Verify(output,other,null));
            await Reject(()=>{
                Program.VerifyReport(report,package,new string('0',64));
                return Task.CompletedTask;
            });
            string zip=Directory.EnumerateFiles(output,"*.zip").Single();
            using(var stream=File.OpenWrite(zip))stream.WriteByte(0);
            await Reject(()=>Program.Verify(output,key,null));
            File.AppendAllText(Path.Combine(payload,"Install.cmd"),"test");
            await Reject(()=>{
                Program.Pack(payload,Path.Combine(root.FullName,"bad"),key);
                return Task.CompletedTask;
            });
            Console.WriteLine($"版本 {package.Version} 的更新清单、安装清单、原生报告匹配以及错钥和篡改拒绝检查通过。仅使用临时密钥和模拟报告。");
        }
        finally{root.Delete(true);}
    }
}
