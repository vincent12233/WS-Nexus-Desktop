using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Nexus.Windows;

// Exercise the production installer and Windows shortcut API without selecting any
// of the normal data, program or Start menu paths. Launch installed copies only.
internal sealed class InstallCheck
{
    readonly Version version = typeof(InstallCheck).Assembly.GetName().Version!;
    string phase = "platform", manifest = "";
    Version? webView;
    int probeCode;
    string? launchError;

    public int Run(Action requireExited, Func<string,string,Func<string,int>,LocalInstall> installer,
        Func<string,string,string,int> start)
    {
        var id = Environment.GetEnvironmentVariable("WSNEXUS_CHECK_ID");
        if (Environment.GetEnvironmentVariable("WSNEXUS_QA_ONLY")!="1" ||
            id is not {Length: >0 and <=20} || !id.All(char.IsAsciiDigit)) return 64;
        try
        {
            string path = Path.Combine(Path.GetTempPath(), $"WS-Nexus-install-{id}.json");
            LocalInstall.Local(path);
            using var report = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            DirectoryInfo? scratch = null;
            int code = 87;
            try
            {
                if (!OperatingSystem.IsWindowsVersionAtLeast(10,0,22621) ||
                    RuntimeInformation.OSArchitecture!=Architecture.X64 || !Environment.UserInteractive)
                    throw new PlatformNotSupportedException();
                phase = "running";
                requireExited();
                phase = "temporary";
                // The child creates another temp directory here, then opens long SQLCipher backup names.
                scratch = Directory.CreateTempSubdirectory("ni-");
                Exercise(AppContext.BaseDirectory,scratch,installer,start);
                code = 0;
            }
            catch (Exception) { if (probeCode!=0) code = probeCode; }
            finally
            {
                try { scratch?.Delete(true); }
                catch (Exception) { phase = "cleanup"; code = 81; }
            }
            if (code==0) phase = "complete";
            JsonSerializer.Serialize(report,new {
                format="WSNexus.InstallCheck/1",passed=code==0,version=version.ToString(3),manifestSha256=manifest,
                windowsBuild=Environment.OSVersion.Version.Build,architecture=RuntimeInformation.OSArchitecture.ToString(),
                webView2=webView?.ToString(),schema=DesktopSession.SchemaVersion,mode="same-version",phase,code,launchError
            });
            return code;
        }
        catch (Exception) { return 82; }
    }

    static void Require(bool ok)
    {
        if (!ok) throw new InvalidDataException();
    }

    internal void Exercise(string source, DirectoryInfo scratch,
        Func<string,string,Func<string,int>,LocalInstall> installer,Func<string,string,string,int> start)
    {
        const string index = "Nexus.files.sha256";
        const int schema = DesktopSession.SchemaVersion;
        phase = "manifest";
        LocalInstall.Local(source);
        manifest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(source,index))));
        LocalInstall.Verify(source,manifest);

        string root = Path.Combine(scratch.FullName,"Programs");
        string shortcut = Path.Combine(scratch.FullName,"WS Nexus.lnk");
        int probes = 0;
        int Probe(string exe)
        {
            probes++;
            string id = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)).ToString();
            probeCode = start(exe,scratch.FullName,id);
            var file = Path.Combine(scratch.FullName,$"WS-Nexus-probe-{id}.json");
            if (probeCode!=0 && !File.Exists(file)) return probeCode;
            var result = JsonElement.Parse(File.ReadAllBytes(file));
            if (probeCode!=0)
            {
                if (result.TryGetProperty("launchError",out var failure)) launchError = failure.GetString();
                return probeCode;
            }
            var runtime = result.GetProperty("webView").Deserialize<Version>();
            Require(result.GetProperty("code").GetInt32()==0 && result.GetProperty("schema").GetInt32()==schema &&
                result.GetProperty("version").Deserialize<Version>()==version && runtime is {Major:>0});
            webView = runtime;
            return 0;
        }

        phase = "install";
        var setup = installer(root,shortcut,Probe);
        setup.Apply(source,version,schema,false);
        string first = setup.ActiveTarget();
        Require(probes==1);

        // The second slot uses the same binaries and version. Change only the order
        // of rows in an isolated copy of the index so the installer stages a new slot.
        phase = "prepare";
        var sample = scratch.CreateSubdirectory("合成 发布包").FullName;
        LocalInstall.Verify(sample,manifest,source);
        string staged = Path.Combine(sample,index);
        var rows = File.ReadAllLines(staged).Reverse().ToArray();
        phase = "reject-damaged";
        File.WriteAllLines(staged,rows.Select((row,i)=>i==0 ? new string('0',64)+row[64..] : row));
        bool rejected = false;
        try { setup.Apply(sample,version,schema,false); }
        catch (InvalidDataException) { rejected = true; }
        Require(rejected && probes==1 && setup.ActiveTarget()==first && Directory.EnumerateDirectories(root).Count()==1);

        phase = "switch";
        File.WriteAllLines(staged,rows);
        setup.Apply(sample,version,schema,false);
        Require(probes==2 && setup.ActiveTarget()!=first);
        phase = "rollback";
        setup.Apply(source,version,schema,true);
        Require(probes==3 && setup.ActiveTarget()==first);
        LocalInstall.Verify(Path.GetDirectoryName(first)!,manifest);
        LocalInstall.Verify(source,manifest);
    }
}
