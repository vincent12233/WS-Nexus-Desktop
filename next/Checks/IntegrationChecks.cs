using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static class IntegrationChecks
{
    public static void Run(SqliteConnection db)
    {
        var sql = new ModuleDb(db);
        JsonElement Call(Func<SqliteConnection,string,JsonElement,object> run, string action, object? args=null) =>
            JsonSerializer.SerializeToElement(run(db,action,JsonSerializer.SerializeToElement(args ?? new {})));
        static void Check(bool ok,string step)
        {
            if (!ok) throw new Exception("跨模块检查失败："+step);
        }
        static void Reject(Action write,string step)
        {
            try { write(); }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException) { return; }
            throw new Exception("应阻止："+step);
        }
        const string phone="0911234567";
        Call(Registry.Run,"registry.save",new {row=new {phone,device="设备乙",slot="001"}});
        string Numbers() => Call(Registry.Run,"registry.list").GetRawText();
        var numbers=Numbers();
        foreach (string account in new[]{"A","B"})
        {
            Call(Assistant.Run,"assistant.authorize",new {account,archive=true});
            var rows=new[]{new {external="m1",stamp="2025-01-01 10:00",direction="来信",body="来自 "+account}};
            var input=new {account,phone,rows,privateConfirmed=true,archived=true};
            Check(Call(Assistant.Run,"assistant.import",input).Int("pending")==1 &&
                  Call(Assistant.Run,"assistant.import",input).Int("duplicate")==1,"台账同号仅暂存，各助理独立去重");
        }
        int Group(string externalId) =>
            Call(Groups.Run,"groups.save",new {name="同名群",externalId,channel="渠道甲"}).Int("id");
        int first=Group("group-1"), second=Group("group-2");
        var roster=new {groupId=first,batch="新名单",stamp="2025-01-02 10:00",rows=new[]{new {phone,name="客户甲"}}};
        Call(Groups.Run,"groups.preview",roster);
        Check(sql.Id("SELECT count(*) FROM ws_customer")==0 && sql.Id("SELECT count(*) FROM ws_message")==0 &&
            sql.Id("SELECT count(*) FROM as_pending WHERE message IS NULL")==2,"名册预览不改变历史消息归属");
        Call(Groups.Run,"groups.roster",roster);
        Call(Groups.Run,"groups.event",new {groupId=second,kind="join",phone,source="e1",stamp="2025-01-03 10:00"});
        var snapshot=Call(Workspace.Run,"workspace.snapshot");
        Check(snapshot.Int("customerCount")==1 && snapshot.Int("groupCount")==2 && snapshot.Int("total")==2,
            "一个主档、两个同名群、两条独立会话");
        int customer=(int)sql.Id("SELECT id FROM ws_customer");
        Check(sql.Id("""
            SELECT count(*) FROM as_pending p JOIN ws_message m ON m.id=p.message JOIN ws_thread t ON t.id=m.thread
            WHERE t.customer=$p0 AND p.account=t.account AND m.body='来自 '||t.account
            """,customer)==2,"历史自动挂接到正确助理");
        var coverage=Call(Analytics.Run,"analytics.read",new {tab="群组覆盖"}).GetProperty("summary");
        Check(coverage.Int("people")==1 && coverage.Int("records")==2,"跨群人数按主档去重");
        int threadId=(int)sql.Id("SELECT id FROM ws_thread WHERE account='A'");
        int attachment=Call(Assistant.Run,"assistant.file",new {threadId,filename="历史.txt",data="YQ=="}).Int("id");
        Call(Workspace.Run,"workspace.draft",new {threadId,text="草稿甲"});
        int messageId=Call(Workspace.Run,"workspace.record",new {threadId,text="待删除",outgoing=false}).Int("id");
        Call(Assistant.Run,"assistant.message",new {threadId,op="delete",ids=new[]{messageId}});
        Reject(()=>Call(Business.Run,"business.proof",new {customer,message=messageId,kind="入金"}),"已删消息作为业务凭证");
        Reject(()=>Call(Workspace.Run,"workspace.suggest",new {threadId,messageId,field="city",suggestion="上海"}),"已删消息作为资料证据");

        int trackId=Call(Groups.Run,"groups.track",new {groupId=first,message="阅读确认",own=true,stamp="2025-01-03 11:00"}).Int("trackId");
        Call(Groups.Run,"groups.receipt",new {groupId=first,trackId,customerId=customer,state="read",stamp="2025-01-03 11:01"});
        int rule=Call(Automation.Run,"automation.rule",new {title="阅读跟进",segment="确认阅读"}).Int("id");
        Call(Automation.Run,"automation.enable",new {id=rule,enabled=true});
        Check(Call(Automation.Run,"automation.execute",new {id=rule}).Int("created")==1,"回执触发一次跟进");
        Call(Business.Run,"business.save",new {kind="入金",customer,day="2025-01-04",status="已核实",
            amount="23.45",confirmed="23.45",currency="USD",external="流水001"});
        void CheckOwner(int id)
        {
            foreach (var table in new[]{"ws_entry","ws_task","ws_group_receipt","ws_group_event","ws_member","ws_first_member","ws_thread"})
            {
                int expected=table is "ws_entry" or "ws_task" or "ws_group_receipt"?1:2;
                Check(sql.Id($"SELECT count(*) FROM {table} WHERE customer=$p0",id)==expected,"所有权一致 "+table);
            }
            Check((string?)sql.Scalar("SELECT draft FROM ws_thread WHERE account='A'")=="草稿甲" &&
                  (string?)sql.Scalar("SELECT draft FROM ws_thread WHERE account='B'")=="","草稿不跨助理");
            Check(Numbers()==numbers,"客户合并和业务写入不改变独立台账");
        }
        Call(Customers.Run,"customers.archive",new {id=customer,version=1,reason="合成重复档"});
        int target=Call(Customers.Run,"customers.save",new {name="保留档",phone}).Int("id");
        var plan=Call(Customers.Run,"customers.mergePreview",new {source=customer});
        int batch=Call(Customers.Run,"customers.merge",plan).Int("batch");
        CheckOwner(target);
        var ledger=Call(Analytics.Run,"analytics.read",new {tab="群组入金明细",metric="入金"}).GetProperty("rows");
        Check(ledger.GetArrayLength()==1 && ledger[0][2].GetString()==first.ToString() && ledger[0][7].GetString()=="23.45",
            "合并后首次在群与核实金额保持一致");
        Check(Call(Automation.Run,"automation.preview",new {id=rule}).Int("count")==0,"合并后同一回执不重复触发");
        Call(Customers.Run,"customers.undo",new {batch});
        CheckOwner(customer);
        var attempt=Call(Groups.Run,"groups.event",new {groupId=first,kind="join",phone,source="phone-change"});
        Check(attempt.Int("pending")==1,"同号另有旧档时先核对");
        int conflict=(int)sql.Id("SELECT id FROM ws_group_event WHERE status='pending'");
        Reject(()=>Call(Groups.Run,"groups.resolve",new {groupId=first,eventId=conflict,phone}),"同一群同号重复建在群关系");
        plan=Call(Customers.Run,"customers.mergePreview",new {source=customer});
        foreach(string account in new[]{"A","B"})
        {
            var rows=new[]{new {external="m0",stamp="2024-12-31 10:00",direction="来信",body="较早记录 "+account}};
            Check(Call(Assistant.Run,"assistant.import",new {account,phone,rows,privateConfirmed=true,archived=true})
                .Int("pending")==1,"同号档案归属变化后先暂存");
        }
        Call(Assistant.Run,"assistant.authorize",new {account="B",archive=false});
        Reject(()=>Call(Customers.Run,"customers.merge",plan),"新增待关联私聊后重新预览");
        plan=Call(Customers.Run,"customers.mergePreview",new {source=customer});
        Check(plan.Int("waiting")==2,"预览显示同号待关联消息数");
        batch=Call(Customers.Run,"customers.merge",plan).Int("batch");
        CheckOwner(target);
        Check(sql.Id("""
            SELECT count(*) FROM as_pending p JOIN ws_message m ON m.id=p.message
            WHERE p.external='m0' AND p.account='A' AND m.thread=$p0 AND m.body='较早记录 A'
            """,threadId)==1 && Call(Assistant.Run,"assistant.pending",new {account="B"}).Int("total")==1,
            "合并时只关联仍获授权的同号私聊");
        Reject(()=>Call(Customers.Run,"customers.undo",new {batch}),"合并时补入旧消息后不可把会话撤回封存档");
        Check(Call(Assistant.Run,"assistant.file",new {threadId,id=attachment,customerId=target,account="A"}).Text("data")=="YQ==",
            "合并后原会话的附件仍可按新主档读取");
        Call(Automation.Run,"automation.receive",new {account="",generation=0,file="群目录.json",content="[{}]"});
        Check(Call(Groups.Run,"groups.directory").Int("failed")==1 &&
            Call(Automation.Run,"automation.batches",new {account="",generation=0,state="失败"}).Int("total")==1,
            "本机监控失败次数与处理批次一致");
        Call(Maintenance.Run,"maintenance.account",new {code="",role="monitor",operation="revoke",revision=0,confirm=true});
        Reject(()=>Call(Groups.Run,"groups.roster",roster),"撤权后旧群接收");
        Reject(()=>Call(Groups.Run,"groups.exclude",new {generation=0,phones=new[]{phone}}),"旧绑定更改新监控号排除项");
        Check(Call(Groups.Run,"groups.directory").Int("failed")==0 && Call(Desk.Run,"desk.alerts").Int("notices")==0 &&
              Call(Workspace.Run,"workspace.snapshot").Int("groupCount")==0,"旧监控号目录和提醒隔离");
        Check(sql.Id("SELECT count(*) FROM pragma_foreign_key_check")==0,"跨表引用");
        Console.WriteLine("跨模块 · 号码、历史、群组、证据、业务、合并撤销和提醒检查通过");
    }
}
