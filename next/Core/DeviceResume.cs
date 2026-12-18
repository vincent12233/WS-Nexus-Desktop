using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

internal sealed partial class DeviceImport
{
    // This grant stays beside the local pairing, outside backups. Authenticate it
    // against the exact workspace, account, device identity and authorization revision.
    // Never serialize a session token, WAHA secret or permission to send.
    sealed record ReceivePlan(string Scope,string Peer,bool Media,bool Portraits,bool IncludeArchived,
        bool SuggestFill,bool FillWhenLinked,bool ProfileNames=false)
    {
        internal JsonElement Args(string phone)=>JsonSerializer.SerializeToElement(new {
            scope=Scope,peer=Peer,media=Media,portraits=Portraits,profileNames=ProfileNames,includeArchived=IncludeArchived,
            suggestFill=SuggestFill,fillWhenLinked=FillWhenLinked,me=phone,confirm=true,background=true
        });
    }

    static string PlanFile(SqliteConnection db,Access a)=>
        Path.Combine(DirectClient.Folder(db,a.Account,a.Generation),"receive.sealed");

    // Disconnect also cancels plans whose receiver failed or has not started yet.
    // Walk only assistants in this workspace, never unrelated directories.
    internal static void ForgetReceivePlans(SqliteConnection db)
    {
        var accounts=new ModuleDb(db).Rows("""
            SELECT code,generation FROM maintenance_account
            WHERE role='assistant' AND transport='device' AND generation>0
            """,r=>(Code:r.GetString(0),Generation:r.GetInt64(1)));
        foreach(var account in accounts)
        {
            var folder=DirectClient.Folder(db,account.Code,account.Generation);
            if(Directory.Exists(folder))File.Delete(Path.Combine(folder,"receive.sealed"));
        }
    }

    static AesGcm Cipher(SqliteConnection db,Access a)
    {
        var owner=(byte[])new ModuleDb(db).Scalar("SELECT owner FROM maintenance_local WHERE id=1")!;
        try
        {
            var key=HMACSHA256.HashData(owner,JsonSerializer.SerializeToUtf8Bytes(new {purpose="auto-receive-v1",a}));
            try { return new AesGcm(key,16); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        finally { CryptographicOperations.ZeroMemory(owner); }
    }

    static void SavePlan(SqliteConnection db,Access a,ReceivePlan plan)
    {
        var path=PlanFile(db,a);
        var plain=JsonSerializer.SerializeToUtf8Bytes(plan);
        var bytes=new byte[28+plain.Length];
        RandomNumberGenerator.Fill(bytes.AsSpan(0,12));
        using var cipher=Cipher(db,a);
        cipher.Encrypt(bytes.AsSpan(0,12),plain,bytes.AsSpan(28),bytes.AsSpan(12,16));
        var temp=path+"."+Guid.NewGuid().ToString("N");
        try
        {
            using(var file=File.Open(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                file.Write(bytes);
            File.Move(temp,path,true);
        }
        finally { File.Delete(temp); }
    }

    object Resume(SqliteConnection db,JsonElement args)
    {
        var code=args.Text("account",30);
        var a=Read(new ModuleDb(db),code);
        if(a.Role!="assistant" || a.Generation!=args.Int("generation",-1) || a.Transport!="device" ||
           !a.Archive || a.Paused || a.Phone=="" || jobs.Values.Any(j=>j.Account==code) ||
           !DirectClient.HasSession(db,code,a.Generation))return new {started=false};
        var file=new FileInfo(PlanFile(db,a));
        if(!file.Exists || file.LinkTarget!=null || file.Length is <29 or >2048)return new {started=false};
        var bytes=File.ReadAllBytes(file.FullName);
        var plain=new byte[bytes.Length-28];
        using var cipher=Cipher(db,a);
        try { cipher.Decrypt(bytes.AsSpan(0,12),bytes.AsSpan(28),bytes.AsSpan(12,16),plain); }
        catch(CryptographicException) { return new {started=false}; }
        var plan=JsonSerializer.Deserialize<ReceivePlan>(plain)??throw Changed();
        if(plan.Scope is not ("all" or "customers" or "single"))throw Changed();
        var job=new Job(db,a,plan.Args(a.Phone),true);
        job.BeginResume(plan);
        jobs.Add(job.Ticket,job);
        errors.Remove(code);
        revision++;
        return new {started=true};
    }

    sealed partial class Job
    {
        ReceivePlan? plan;
        long deadline;
        public bool Restoring=>plan!=null;
        public bool AutoResume {get;private set;}
        public void BeginResume(ReceivePlan saved)
        {
            AutoResume=true;
            plan=saved;
            deadline=Environment.TickCount64+60_000;
        }
        public void Restore(SqliteConnection db)
        {
            if(Environment.TickCount64>=deadline)throw new InvalidOperationException("自动连接超时，请重新核对设备。");
            Poll(db);
            if(phase=="offline")throw new InvalidOperationException("请重新扫码连接设备。");
            if(phase!="ready")return;
            Start(db,plan!.Args(access.Phone));
            plan=null;
        }
        public void ClearPlan(SqliteConnection db)
        {
            if(Direct && !access.IsSeat)File.Delete(PlanFile(db,access));
        }
        public void Remember(SqliteConnection db,bool enabled)
        {
            if(!Direct || access.IsSeat)return;
            // "known" is a frozen set of threads. Rebuilding that set could broaden consent.
            if(enabled && Background && (known==null||followCustomers))
            {
                var scope=followCustomers?"customers":contact==null?"all":"single";
                SavePlan(db,access,new(scope,contact?.Phone??"",receiveMedia,portraits,
                    includeArchived,suggestFill,FillWhenLinked,profileNames));
                AutoResume=true;
            }
            else
            {
                ClearPlan(db);
                AutoResume=false;
            }
        }
        public void SetAutoResume(SqliteConnection db,JsonElement args)
        {
            if(!Background || !Direct || access.IsSeat || (known!=null&&!followCustomers) ||
               args.Text("account",30)!=Account || args.Int("generation",-1)!=access.Generation ||
               !args.Flag("confirm"))throw Changed();
            CheckAccess(db);
            // Use the live receiver's scope exclusively, ignoring any caller-supplied options.
            Remember(db,args.Flag("enabled"));
        }
    }
}
