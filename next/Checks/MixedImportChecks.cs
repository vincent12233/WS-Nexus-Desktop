using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static class MixedImportChecks
{
    public static void Run(SqliteConnection db)
    {
        var sql=new ModuleDb(db);
        JsonElement Call(string op,object args)=>JsonSerializer.SerializeToElement(
            MixedImport.Run(db,"mixed."+op,JsonSerializer.SerializeToElement(args)));
        static void Check(bool ok,string step)
        {
            if(!ok) throw new Exception("混合导入校验失败："+step);
        }
        static void Reject(Action act,string message)
        {
            try {act();}
            catch(Exception e) when(e.Message.Contains(message)) {return;}
            throw new Exception("混合导入未拒绝："+message);
        }
        const string phone="0990000001",other="0990000002",day="2025-02-01";
        var original=JsonSerializer.SerializeToElement(Customers.Run(db,"customers.save",
            JsonSerializer.SerializeToElement(new {phone,name="保留姓名"}))).Int("id");
        object[] rows=[
            new {kind="跟票",phone=other,title="合成产品",day,line=7,sheet="跟票"},
            new {kind="客户",phone=other,name="新客户"},
            new {kind="客户",phone,name="不要覆盖",city="广州"},
            new {kind="入金",phone,amount="123.45",currency="INR",day},
            new {kind="入金",phone,amount="123.45",currency="INR",day},
            new {kind="报名",phone,title="报名",day},
            new {kind="跟进",phone=other,day,result="实际回访"},
            new {kind="任务",phone=other,due=day,title="下一次联系"},
            new {kind="未知",raw="原始行"},
            new {kind="跟进",phone=other,day,result="实际回访"},
            new {kind="入金",phone,amount="123",currency="INR",day,status="已核实"},
            new {kind="开户",phone="0999999999",day,title="未找到"},
            new {kind="跟票",phone,skip=true}
        ];
        var preview=Call("preview",new {rows});
        var plan=preview.GetProperty("rows");
        Check(plan.EnumerateArray().Select(p=>p.Text("status")).SequenceEqual(
            ["新增","新增","补齐","新增","重复","新增","新增","新增","待分类","重复","异常","异常","跳过"]),"按行分类、查重与金额核实");
        Check(plan[0].Text("name")=="新客户" && plan[2].Text("name")=="保留姓名","跨表匹配及空白补齐");
        void Clean()
        {
            Check(sql.Id("""
                SELECT (SELECT count(*) FROM ws_customer)+(SELECT count(*) FROM ws_entry)
                 +(SELECT count(*) FROM ws_task)+(SELECT count(*) FROM ws_visit)
                 +(SELECT count(*) FROM crm_batch)+(SELECT count(*) FROM ws_ledger_batch)
                """)==1,"预览和失败写入不留资料");
        }
        Clean();
        sql.Exec("UPDATE ws_customer SET version=version+1 WHERE id=$p0",original);
        Reject(()=>Call("apply",new {rows,revision=preview.Text("revision")}),"重新预览");
        Clean();
        var revision=Call("preview",new{rows}).Text("revision");
        sql.Exec("CREATE TEMP TRIGGER fail_late BEFORE INSERT ON mixed_line BEGIN SELECT raise(ABORT,'late failure'); END");
        Reject(()=>Call("apply",new {rows,revision}),"late failure");
        sql.Exec("DROP TRIGGER temp.fail_late");
        Clean();
        var result=Call("apply",new {rows,revision});
        int batch=result.Int("batch");
        Check(result.Int("count")==7 && result.Int("issues")==3,"统一回执");
        var detail=Call("details",new {batch});
        Check(detail.Int("total")==rows.Length && detail.GetProperty("rows")[0].Int("line")==7,"工作表和行号");
        Check(sql.Id("SELECT count(*) FROM ws_entry")==3 &&
            sql.Id("SELECT amount_minor FROM ws_entry WHERE kind='入金' AND status='待核实' AND confirmed_minor IS NULL")==12345 &&
            sql.Id("SELECT count(*) FROM ws_visit WHERE stamp='2025-02-01 00:00:00'")==1 &&
            sql.Id("SELECT count(*) FROM registry_rows")==0,"按类型落账，保持待核实及独立台账");
        Check(sql.Id("SELECT count(*) FROM crm_issue WHERE batch=$p0",batch)==3,"待复核");
        var issue=(int)sql.Id("SELECT id FROM crm_issue WHERE source LIKE '%0999999999%'");
        var fix=new[] {new {kind="开户",issueId=issue,phone,day,title="已找到"}};
        var corrected=Call("apply",new {rows=fix,revision=Call("preview",new {rows=fix}).Text("revision")});
        Reject(()=>Call("undo",new {batch}),"资料已经变化");
        Call("undo",corrected);
        Check(sql.Id("SELECT 1 FROM crm_issue WHERE id=$p0 AND status='待复核'",issue)==1,"复核撤销后恢复原状态");
        Reject(()=>Customers.Run(db,"customers.undo",result),"混合导入");
        Reject(()=>Business.Run(db,"business.undo",JsonSerializer.SerializeToElement(new {
            batch=sql.Id("SELECT business FROM mixed_batch WHERE batch=$p0",batch)})),"混合导入");
        sql.Exec("UPDATE ws_task SET version=2 WHERE title='下一次联系'");
        Reject(()=>Call("undo",result),"资料已经变化");
        Check(sql.Id("SELECT count(*) FROM ws_entry")==3 && sql.Id("SELECT count(*) FROM ws_visit")==1,"撤销保护后续跟进");
        sql.Exec("UPDATE ws_task SET version=1 WHERE title='下一次联系'");
        Check(Call("undo",result).Int("count")==7 && sql.Id("SELECT count(*) FROM ws_customer WHERE archived=0")==1 &&
            sql.Id("SELECT count(*) FROM ws_entry")==0 && sql.Id("SELECT count(*) FROM ws_visit")==0 &&
            sql.Id("SELECT count(*) FROM ws_task")==0 && sql.Id("SELECT 1 FROM ws_customer WHERE id=$p0 AND city=''",original)==1,
            "整批撤销恢复已有客户和关联业务");
        Reject(()=>Call("preview",new {rows=new[]{new {kind="手机号登记",phone}}}),"独立");
        Console.WriteLine("混合导入 · 跨表复验、业务去重、异常复核和整批回退通过");
    }
}
