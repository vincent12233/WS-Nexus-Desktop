using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

// Only explicitly authorized receivers survive a workspace lock in this process.
// No secret is stored in the job list.
internal sealed partial class DeviceImport(object serial)
{
    internal const string SyncSchema = """
        CREATE TABLE IF NOT EXISTS wa_sync(
            account TEXT NOT NULL REFERENCES maintenance_account(code),generation INTEGER NOT NULL,
            phone TEXT NOT NULL,edge TEXT NOT NULL,newest INTEGER NOT NULL,full_at INTEGER NOT NULL,
            PRIMARY KEY(account,generation,phone)) WITHOUT ROWID;
        """;
    sealed record Access(string Account,long Generation,long Revision,long Feed,bool Archive,
        bool Paused,string Phone,string Source,int Port,string Transport,bool Media,string Role)
    {
        public bool IsSeat=>Role is "support" or "vip";
    }

    static Access Read(ModuleDb sql,string account) => sql.Rows("""
        SELECT m.generation,m.revision,coalesce(f.version,0),m.role='assistant' AND coalesce(a.archive,0),
            coalesce(f.paused,0),coalesce(w.phone,''),coalesce(w.session,'default'),coalesce(w.port,0),
            m.transport,
            m.role='assistant' AND coalesce(a.media,0),m.role
        FROM maintenance_account m
        LEFT JOIN auto_feed f ON m.role='assistant' AND f.account=m.code AND f.generation=m.generation
        LEFT JOIN as_auth a ON a.account=m.code
        LEFT JOIN wa_identity w ON w.account=m.code AND w.generation=m.generation
        WHERE m.code=$p0 AND m.role IN ('assistant','support','vip') AND m.enabled=1 AND m.scope='all'
            AND m.transport IN ('waha','device') AND m.binding<>''
        """,r=>new Access(account,r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetBoolean(3),
            r.GetBoolean(4),r.GetString(5),r.GetString(6),r.GetInt32(7),r.GetString(8),r.GetBoolean(9),r.GetString(10)),account).SingleOrDefault()
        ?? throw Changed();

    static InvalidOperationException Changed()=>new("账号或接收授权已变化，请重新核对。");
    static string Now=>DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss",System.Globalization.CultureInfo.InvariantCulture);
    static bool ValidPhone(string phone)=>phone.Length is >=8 and <=16 && phone[0]=='+' && phone[1..].All(char.IsAsciiDigit);

    internal static FileStream Claim(string database,string owner)
    {
        var suffix=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner)));
        try { return File.Open(database+".wa-"+suffix,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None); }
        catch(IOException){ throw new InvalidOperationException("无法独占此账号或本机会话，请关闭其他接收窗口，并检查本机目录是否可写。"); }
    }

    readonly Dictionary<string,Job> jobs=new();
    readonly Dictionary<string,(string Role,string Error)> errors=new();
    long revision;
    int nextReceiver;
    public bool HasWork=>jobs.Values.Any(j=>j.Background||j.Restoring);

    void Remove(SqliteConnection? db,Job job)
    {
        jobs.Remove(job.Ticket);
        if(manualLookup?.Owner==job)StopContact(ref manualLookup);
        if(thumbnailLookup?.Owner==job)StopContact(ref thumbnailLookup);
        if(approvedConnection?.Ticket==job.Ticket)approvedConnection=null;
        try { job.Dispose(); }
        finally { if(db!=null) Finish(db,job,true); }
    }

    internal void Lock(SqliteConnection db)
    {
        approvedConnection=null;
        StopContact(ref manualLookup);
        StopContact(ref thumbnailLookup);
        foreach(var job in jobs.Values.ToArray())
        {
            if(!job.Background){Remove(db,job);continue;}
            string previous=job.Ticket;
            job.Lock();
            jobs.Remove(previous);
            jobs.Add(job.Ticket,job);
            Finish(db,job,true);
        }
        revision++;
    }

    public void Stop(SqliteConnection? db)
    {
        foreach(var job in jobs.Values.ToArray()) Remove(db,job);
        approvedConnection=null;
        receipts.Clear();
        errors.Clear();
    }

    internal void StopAccount(SqliteConnection db,string account)
    {
        errors.Remove(account);
        foreach(var job in jobs.Values.Where(j=>j.Account==account).ToArray())Remove(db,job);
        revision++;
    }

    // The foreground command pipe uses this same connection. Yield between
    // accounts during heavy history imports, never halfway through a write.
    // The return value is the next wake delay in ms, or zero for normal cadence.
    public int Pump(SqliteConnection db)
    {
        long started=Environment.TickCount64;
        bool advanced=false;
        if(manualLookup?.Cancel.IsCancellationRequested==true)StopContact(ref manualLookup);
        if(thumbnailLookup?.Cancel.IsCancellationRequested==true)StopContact(ref thumbnailLookup);
        var active=jobs.Values.Where(j=>j.Background||j.Restoring).ToArray();
        for(int i=0;i<active.Length;i++)
        {
            if(i>0 && Environment.TickCount64-started>=25)return 15;
            if(nextReceiver>=active.Length)nextReceiver=0;
            var job=active[nextReceiver++];
            try
            {
                if(job.Restoring){ job.Restore(db); if(job.Background)revision++; continue; }
                if(job.Sending!=null)
                {
                    Finish(db,job,false);
                    if(job.Sending is { } pending&&!job.Direct)
                    {
                        job.CheckAccess(db);
                        // FinishSend can adopt a private echo that arrives before the HTTP response.
                        // Keep group sends and message edits serialized with their receive pass.
                        if(!pending.PrivateReply)continue;
                    }
                }
                job.ExpireBook();
                if(job.Due)
                {
                    advanced|=job.PageReady;
                    job.Poll(db);
                }
                job.PollCustomers(db);
                if(job.Committed){ revision++; job.Committed=false; }
            }
            catch(Exception e)
            {
                errors[job.Account]=(job.Role,e is InvalidOperationException ? e.Message : "本机保存未完成，请核对接收记录后重连。");
                Remove(db,job);
                revision++;
            }
        }
        return advanced?75:0;
    }

    public object Run(SqliteConnection db,string action,JsonElement args)
    {
        if(action.StartsWith("seat.",StringComparison.Ordinal))return SeatAction(db,action,args);
        if(action.StartsWith("send.",StringComparison.Ordinal))return SendAction(db,action,args);
        if(action.StartsWith("device.history",StringComparison.Ordinal))return HistoryAction(db,action,args);
        if(action.StartsWith("device.book",StringComparison.Ordinal))return BookAction(db,action,args);
        if(action.StartsWith("device.contact",StringComparison.Ordinal))return ContactAction(db,action,args);
        if(action=="device.resume")return Resume(db,args);
        if(action=="device.list") return new {
            revision,rows=jobs.Values.Where(j=>j.Background||j.Restoring).Select(j=>j.Progress()).ToArray(),
            errors=errors.Select(p=>new {account=p.Key,role=p.Value.Role,error=p.Value.Error}).ToArray()
        };
        if(action=="device.dismiss") return new {removed=errors.Remove(args.Text("account",30))};
        if(action is "device.info" or "device.probe" or "device.forget" or "device.transport")
        {
            var a=Read(new ModuleDb(db),args.Text("account",30));
            if(a.Role!=args.Text("role",20,"assistant") || a.Generation!=args.Int("generation",-1) || a.Revision!=args.Int("revision",-1)) throw Changed();
            // The seat can choose a transport per connection. Its persisted grant,
            // identity and generation are still checked independently on each write.
            string method=a.IsSeat?args.Text("transport",16,"waha"):a.Transport;
            if(method is not ("waha" or "device"))throw Changed();
            bool direct=method=="device";
            if(action=="device.info") return new {
                a.Account,a.Generation,a.Revision,a.Feed,a.Archive,a.Paused,a.Phone,a.Port,a.Media,transport=method,
                source=a.IsSeat&&!direct&&a.Port==0?"default":a.Source,
                installed=!direct||DirectClient.Installed,
                remembered=direct&&DirectClient.HasSession(db,a.Account,a.Generation)
            };
            if(a.IsSeat && action!="device.forget" &&
                (action!="device.probe" || !args.Flag("manage") || !args.Flag("consent") ||
                 direct && (args.Text("scope")!="rooms" || args.Text("peer")!="" || args.Flag("media"))))
                throw new InvalidOperationException("请确认授权核对此群聊账号的本机会话。");
            if(action=="device.transport")
            {
                string transport=direct?"waha":"device";
                if(!args.Flag("confirm")||args.Text("transport")!=transport)throw Changed();
                using var lease=Claim(db.DataSource,"account/"+a.Account);
                using var tx=db.BeginTransaction();
                var sql=new ModuleDb(db,tx);
                if(Read(sql,a.Account)!=a)throw Changed();
                sql.Exec("UPDATE maintenance_account SET transport=$p1,revision=revision+1,stamp=$p2 WHERE code=$p0",a.Account,transport,Now);
                sql.Exec($"DELETE FROM wa_sync WHERE account=$p0 AND NOT ({Workspace.IsDirectory})",a.Account);
                sql.Log("切换助理接入方式","助理 "+a.Account+" · "+(direct?"本机 WAHA":"设备直连"));
                tx.Commit();
                return new {transport};
            }
            if(action=="device.forget")
            {
                if(!direct || !args.Flag("confirm"))throw Changed();
                using var lease=Claim(db.DataSource,"account/"+a.Account);
                DirectClient.Forget(db,a.Account,a.Generation);
                return new {cleared=true};
            }
            if(!a.IsSeat && (!args.Flag("consent") || !a.Archive || a.Paused))
                throw new InvalidOperationException("请先开启私聊归档、恢复接收并确认核对身份的授权。");
            var existing=jobs.Values.FirstOrDefault(j=>j.Account==a.Account);
            if(existing!=null)
            {
                if(existing.Background||existing.Restoring) throw new InvalidOperationException("此账号已在后台接收，请先停止该连接。");
                Remove(db,existing);
            }
            var newJob=new Job(db,a,args,direct);
            jobs.Add(newJob.Ticket,newJob);
            errors.Remove(a.Account);
            return newJob.Progress();
        }
        if(!jobs.TryGetValue(args.Text("ticket",40),out var job))
            throw new InvalidOperationException("本次接收已结束，请重新核对。");
        if(job.Restoring && action!="device.stop")throw Changed();
        try
        {
            string? image=null;
            switch(action)
            {
                case "device.stop":
                    if(job.Background||job.Restoring)job.ClearPlan(db);
                    Remove(db,job);
                    return new {phase="stopped"};
                case "device.autoResume":
                    job.SetAutoResume(db,args);
                    revision++;
                    break;
                case "device.poll": if(!job.Background)image=job.Poll(db); break;
                case "device.code": job.Code(db,args.Flag("confirm")); break;
                case "device.check": job.Check(db); break;
                case "device.control": job.Control(db,args); break;
                case "device.start":
                    job.Start(db,args);
                    try { job.Remember(db,args.Flag("resume")); }
                    catch { Remove(db,job); throw new InvalidOperationException("无法保存本机接收设置，已停止连接。"); }
                    break;
                case "device.enableSend": job.EnableSend(db,args); revision++; break;
                case "device.now": job.Wake(db); break;
                case "device.retryArchive": job.RetryArchive(db,args); break;
                default: throw new ArgumentException("没有此接收操作。");
            }
            if(job.Finished)Remove(db,job);
            return job.Progress(image);
        }
        catch { if(!job.Background && jobs.ContainsKey(job.Ticket))Remove(db,job); throw; }
    }
}
