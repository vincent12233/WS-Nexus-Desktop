using System.Diagnostics;
using System.Text.Json;
using Nexus;

static class ScaleChecks
{
    public static void Run(string root,string secret,int seconds)
    {
        using var db=DesktopSession.Connect(Path.Combine(root,"scale.db"),secret,true);
        var process=Process.GetCurrentProcess();
        var sql=new ModuleDb(db);
        sql.Exec("INSERT INTO ws_account(code) VALUES('A')");
        var empty=JsonSerializer.SerializeToElement(new {});
        object Snapshot()=> Workspace.Run(db,"workspace.snapshot",empty);
        void Report(string label,List<double> times)
        {
            times.Sort();
            Console.WriteLine($"{label} n={times.Count} median={times[times.Count/2]:0.00}ms P95={times[(int)(times.Count*0.95)]:0.00}ms");
        }
        double Measure(Func<object> read)
        {
            var watch=Stopwatch.StartNew();
            JsonSerializer.SerializeToUtf8Bytes(read());
            return watch.Elapsed.TotalMilliseconds;
        }
        int previous=0;
        foreach(int size in new[]{1000,10000,100000})
        {
            using var tx=db.BeginTransaction();
            new ModuleDb(db,tx).Exec("""
                WITH RECURSIVE n(i) AS (SELECT $p0+1 UNION ALL SELECT i+1 FROM n WHERE i<$p1)
                INSERT INTO ws_customer(id,name,phone,city,job,years,group_name,created_day)
                SELECT i,'合成客户'||i,printf('%011d',i),'城市'||(i%30),'','','群'||(i%50),date('now','localtime') FROM n;
                INSERT INTO crm_profile(customer,channel) SELECT id,'渠道'||(id%10) FROM ws_customer WHERE id>$p0;
                INSERT INTO ws_thread(id,customer,account) SELECT id,id,'A' FROM ws_customer WHERE id>$p0;
                WITH RECURSIVE n(i) AS (SELECT $p0*10+1 UNION ALL SELECT i+1 FROM n WHERE i<$p1*10)
                INSERT INTO ws_message(id,thread,outgoing,body,translation,stamp)
                SELECT i,(i+9)/10,i%2,'本机合成消息'||i,'',datetime('now','localtime') FROM n;
                UPDATE ws_thread SET last_message=id*10 WHERE id>$p0;
                """,previous,size);
            tx.Commit();
            previous=size;
            var query=JsonSerializer.SerializeToElement(new {query="合成客户1"});
            var page=JsonSerializer.SerializeToElement(new {threadId=size});
            var inbox=JsonSerializer.SerializeToElement(new {account="A",limit=60,inboxPage=true});
            foreach(var (name,read) in new Dictionary<string,Func<object>>{
                ["home"]=Snapshot,["search"]=()=>Desk.Run(db,"desk.people",query),
                ["inbox"]=()=>Workspace.Run(db,"workspace.snapshot",inbox),
                ["open"]=()=>Workspace.Run(db,"workspace.thread",page),
                ["alerts"]=()=>Desk.Run(db,"desk.alerts",empty)})
                Report(size+" "+name,Enumerable.Range(1,20).Select(_=>Measure(read)).ToList());
        }
        var timer=Stopwatch.StartNew();
        var cpu=process.TotalProcessorTime;
        var recent=new List<double>();
        int iterations=0;
        while(timer.Elapsed.TotalSeconds<seconds)
        {
            var args=JsonSerializer.SerializeToElement(new {threadId=iterations%100000+1,text="压力测试"+iterations});
            Workspace.Run(db,"workspace.draft",args);
            var thread=JsonSerializer.SerializeToElement(Workspace.Run(db,"workspace.thread",args));
            if(thread.GetProperty("draft").GetString()!="压力测试"+iterations) throw new Exception("草稿不一致");
            recent.Add(Measure(Snapshot));
            iterations++;
            if(iterations%60==0) Report("loop "+iterations,recent);
            Thread.Sleep(500);
        }
        process.Refresh();
        Console.WriteLine($"elapsed={timer.Elapsed.TotalSeconds:0.0}s peak={process.PeakWorkingSet64/1048576}MiB cpu={(process.TotalProcessorTime-cpu).TotalSeconds:0.0}s");
        if(iterations>0) Report("soak",recent);
        sql.Exec("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<60000)
            INSERT INTO as_pending(account,phone,external,stamp,outgoing,body,archived)
            SELECT 'A',printf('88%08d',(i-1)/10),'pending-'||i,datetime('now','localtime'),0,'暂存消息'||i,0 FROM n;
            """);
        var pending=JsonSerializer.SerializeToElement(new {kind="inbox",account="A"});
        Report("60000 pending",Enumerable.Range(1,20)
            .Select(_=>Measure(()=>Assistant.Run(db,"assistant.coverage",pending))).ToList());
        if(sql.Id("SELECT count(*) FROM ws_message")!=1000000 || sql.Id("SELECT count(*) FROM pragma_foreign_key_check")!=0)
            throw new Exception("合成库完整性错误");
    }
}
