using System.Text.Json;
using Microsoft.Data.Sqlite;
using Nexus;

static class ConversationPortraitChecks
{
    public static void Run(SqliteConnection db)
    {
        string[] accounts=["A","B"];
        const string peer="+12025550110", extra="+12025550112";
        const string image="data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLttAAAAABJRU5ErkJggg==";
        var sql=new ModuleDb(db);
        static void Check(bool ok,string test)
        {
            if(!ok)throw new InvalidOperationException("会话头像检查失败 · "+test);
        }
        static JsonElement Args(object args)=>JsonSerializer.SerializeToElement(args);
        string Photo(string account,long portraitId)=>Args(Workspace.Run(db,"workspace.waitingPortrait",
            Args(new {account,phone=peer,portraitId}))).Text("photo",1024);
        long Listed(string account)=>Args(Assistant.Run(db,"assistant.coverage",Args(new {account,kind="inbox"})))
            .GetProperty("rows").EnumerateArray().Single(r=>r.Text("phone")==peer).Int("portraitId");
        foreach(string account in accounts)
        {
            Maintenance.Run(db,"maintenance.account",Args(new {operation="bind",code=account,role="assistant",
                scope="all",binding="合成设备"+account,transport="device"}));
            Assistant.Run(db,"assistant.authorize",Args(new {account,archive=true,media=true}));
            sql.Exec("""
                INSERT INTO wa_identity(account,generation,phone,session,port,stamp)
                VALUES($p0,1,$p1,'device',0,'2026-01-01')
                """,account,account=="A"?"+12025550120":"+12025550121");
            Check(Workspace.MissingConversationPortrait(sql,account,peer)==null,"没有会话不查号");
            Check(Workspace.SavePrivateDirectory(sql,account,1,[(peer,1),(extra,2)]),"模拟设备目录");
            var target=Workspace.MissingConversationPortrait(sql,account,peer)!;
            Check(target.Customer==0 && target.Thread==0,"仅目录的待关联会话");
            Workspace.SaveConversationPortrait(sql,account,1,target,image);
            Check(Workspace.MissingConversationPortrait(sql,account,peer)==null,"不重复读取");
        }
        long first=Listed("A"),second=Listed("B");
        Check(first!=second && Photo("A",first)==image && Photo("B",second)==image &&
            Photo("A",second)=="" && Photo("B",first)=="","同号码不同助理不可串用");
        Check(sql.Id("SELECT count(*) FROM ws_customer")==0,"目录和头像不建档");
        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES($p0,'检查')",peer[1..]);
        Check(Listed("A")==0 && Photo("A",first)=="","排除后隐藏");
        sql.Exec("DELETE FROM crm_excluded WHERE phone=$p0",peer[1..]);
        Assistant.Run(db,"assistant.authorize",Args(new {account="A",archive=true,media=false}));
        Check(Listed("A")==0 && Photo("A",first)=="" && Photo("B",second)==image,"媒体权限隔离");
        Maintenance.Run(db,"maintenance.account",Args(new {operation="revoke",code="A",role="assistant",revision=sql.Id("SELECT revision FROM maintenance_account WHERE code='A'"),confirm=true}));
        Check(sql.Id("SELECT count(*) FROM wa_waiting_portrait")==1 && Listed("B")==second,"撤权仅清理所属助理");
        Customers.Run(db,"customers.save",Args(new {name="目录客户",phone=peer}));
        Check(sql.Id("SELECT count(*) FROM ws_customer")==1 && Photo("B",second)=="" &&
            sql.Id("SELECT count(*) FROM wa_waiting_portrait")==0 &&
            sql.Id("SELECT count(*) FROM crm_profile WHERE avatar_data=$p0",image)==1,"空会话建档后移交头像");
        var next=Workspace.MissingConversationPortrait(sql,"B",extra)!;
        Workspace.SaveConversationPortrait(sql,"B",1,next,image);
        Customers.Run(db,"customers.save",Args(new {name="人工清除",phone=extra,photo=""}));
        Check(Workspace.MissingConversationPortrait(sql,"B",extra)==null &&
            sql.Id("SELECT count(*) FROM crm_profile WHERE avatar_data<>''")==1,"以人工选择为准");
        const string revoked="+12025550113";
        Workspace.SavePrivateDirectory(sql,"B",1,[(revoked,3)]);
        Workspace.SaveConversationPortrait(sql,"B",1,Workspace.MissingConversationPortrait(sql,"B",revoked)!,image);
        Assistant.Run(db,"assistant.authorize",Args(new {account="B",archive=true,media=false}));
        Customers.Run(db,"customers.save",Args(new {name="撤权后匹配",phone=revoked}));
        Check(sql.Id("SELECT count(*) FROM wa_waiting_portrait")==0 &&
            sql.Id("SELECT count(*) FROM crm_profile WHERE avatar_data<>''")==1,"撤销媒体权限后不再转存头像");
        // Simulate an older workspace where the customer write did not
        // notify the receiver. No photo or name consent is needed to link.
        const string last="+12025550888",directory="+12025550889";
        for(int i=0;i<128;i++)
            Assistant.Receive(sql,"B",$"+12025540{i:000}","first","2026-01-02 10:00",false,"历史记录");
        Assistant.Receive(sql,"B",last,"last","2026-01-02 11:00",false,"最后一页");
        Workspace.SavePrivateDirectory(sql,"B",1,[(directory,5)]);
        foreach(string phone in new[]{last,directory})
            sql.Exec("INSERT INTO ws_customer(name,phone,city,job,years,group_name,created_day) VALUES('已有客户',$p0,'','','','','2026-01-02')",phone);
        var page=Assistant.WaitingPage(sql,"B",false,"",128);
        Check(page.Count==128 && page.All(p=>!p.Matched),"首批没有同号档案");
        var tail=Assistant.WaitingPage(sql,"B",false,page[^1].Phone,128);
        Check(tail.Count==1 && tail[0]==(last,true) &&
            Assistant.WaitingPage(sql,"B",true,"",128).Contains((directory,true)),"次页和仅目录的待关联会话");
        Check(Assistant.WaitingPage(sql,"A",false,"",128).Count==0,"账号隔离");
        using(var tx=db.BeginTransaction())
        {
            var write=new ModuleDb(db,tx);
            Check(Assistant.LinkPending(write,last,"B")==1 && Assistant.LinkPending(write,last,"B")==0,"只移交一次");
            Assistant.LinkPending(write,directory,"B");
            tx.Commit();
        }
        Check(!Workspace.HasDirectory(sql,"B",directory) &&
            sql.Id("SELECT count(*) FROM as_pending WHERE message IS NULL")==128,"保留未匹配消息");
        Console.WriteLine("会话头像 · 目录、同号跨助理隔离、撤权及补档检查通过");
    }
}
