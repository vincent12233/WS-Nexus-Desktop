using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static partial class Assistant
{
    // Owned by a single unlocked desktop session. Only the review candidates persist.
    internal sealed class Sweeps
    {
        sealed class Job(string account,int generation,long revision,bool history,int after,long activity)
        {
            public readonly string Account=account, Id=Guid.NewGuid().ToString("N");
            public readonly int Generation=generation;
            public readonly long Revision=revision;
            public readonly bool History=history;
            public string Phase="running";
            public int After=after, Scanned, Added;
            public long Due, Activity=activity;
            public bool Active => Phase is "running" or "watching";
        }

        readonly Dictionary<string,Job> jobs=[];
        public int Revision { get; private set; }
        public bool HasWork => jobs.Values.Any(j=>j.Active);
        void Remove(string account) => jobs.Remove(account);
        public void Clear() {jobs.Clear();Revision=0;}

        static long? Access(ModuleDb sql,string account,int generation) => sql.Scalar("""
            SELECT coalesce(m.revision,0) FROM as_auth a LEFT JOIN maintenance_account m ON m.code=a.account
            WHERE a.account=$p0 AND a.archive=1 AND coalesce(m.generation,0)=$p1
            AND (m.code IS NULL OR (m.enabled=1 AND m.binding<>'' AND m.role='assistant' AND m.scope='all'))
            """,account,generation) as long?;

        // A local account can have no maintenance row. Detect revoke + regrant in
        // another window even if the archive switch is already back on.
        static bool Valid(ModuleDb sql,Job job)
        {
            long latest=sql.Id("SELECT max(id) FROM ws_activity");
            if(Access(sql,job.Account,job.Generation)!=job.Revision ||
                (latest>job.Activity && sql.Id("""
                    SELECT 1 FROM ws_activity WHERE id>$p0 AND verb='关闭私聊归档' AND detail=$p1 LIMIT 1
                    """,job.Activity,"助理 "+job.Account)!=0)) return false;
            job.Activity=latest;
            return true;
        }

        public object Run(SqliteConnection db,JsonElement args)
        {
            var sql=new ModuleDb(db);
            var op=args.Text("op");
            foreach(var job in jobs.Values)
                if(!Valid(sql,job)) Remove(job.Account);

            if(op=="start")
            {
                string account=Required(args.Text("account",30));
                if(!args.Flag("confirm")) throw new InvalidOperationException("请确认本次解锁期间的检查范围。");
                if(jobs.ContainsKey(account)) throw new InvalidOperationException("该助理已有检查任务，请先停止原任务。");
                int generation=args.Int("generation",-1);
                bool history=args.Flag("history");
                using var read=db.BeginTransaction(deferred:true);
                var view=new ModuleDb(db,read);
                long revision=Access(view,account,generation) ?? throw new InvalidOperationException("请检查助理的接收范围和归档授权。");
                int after=history?0:(int)view.Id("SELECT max(id) FROM ws_message");
                var fresh=new Job(account,generation,revision,history,after,view.Id("SELECT max(id) FROM ws_activity"));
                read.Commit();
                jobs[account]=fresh;
            }
            else if(op!="status")
            {
                if(!jobs.TryGetValue(args.Text("account",30),out var job) || job.Id!=args.Text("id"))
                    throw new InvalidOperationException("任务已停止或更换，请核对当前状态。");
                switch(op)
                {
                    case "pause" when job.Active: job.Phase="paused"; break;
                    case "resume" when !job.Active: job.Phase="running";job.Due=0;break;
                    case "stop": Remove(job.Account);break;
                    default: throw new InvalidOperationException("检查状态已变化，请重新选择操作。");
                }
            }
            return new {rows=jobs.Values.Select(j=>new {
                id=j.Id,account=j.Account,phase=j.Phase,scanned=j.Scanned,added=j.Added,history=j.History
            }).ToArray()};
        }

        // One bounded slice per tick, including rows which do not belong to this account.
        // An idle account only needs an indexed high-water check.
        public void Pump(SqliteConnection db)
        {
            var now=Environment.TickCount64;
            var job=jobs.Values.Where(j=>j.Active && j.Due<=now).MinBy(j=>j.Due);
            if(job==null) return;
            try
            {
                var view=new ModuleDb(db);
                if(!Valid(view,job)) { Remove(job.Account);return; }
                if(view.Id("SELECT max(id) FROM ws_message")<=job.After)
                {
                    job.Phase="watching";
                    job.Due=now+1200;
                    return;
                }
                using var tx=db.BeginTransaction();
                var sql=new ModuleDb(db,tx);
                if(!Valid(sql,job)) { Remove(job.Account);return; }
                var end=(int)sql.Id("""
                    SELECT max(id) FROM (SELECT id FROM ws_message WHERE id>$p0 ORDER BY id LIMIT 100)
                    """,job.After);
                var result=AnalyzeRange(sql,job.After,0,job.Account,end);
                tx.Commit();
                job.After=end;
                job.Scanned+=result.scanned;
                job.Added+=result.added;
                job.Phase="running";
                job.Due=now;
                if(result.added>0) Revision++;
            }
            catch(Exception)
            {
                // Keep the last committed cursor. Never let a scan stop the device receiver.
                job.Phase="failed";
                Revision++;
            }
        }
    }
}
