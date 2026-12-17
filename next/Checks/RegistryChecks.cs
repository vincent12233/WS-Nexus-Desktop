using System.Diagnostics;
using System.IO.Compression;
using System.Xml;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static class RegistryChecks
{
    public static void Run(SqliteConnection db)
    {
        JsonElement Call(string action, object args) => JsonSerializer.SerializeToElement(
            Registry.Run(db, "registry." + action, JsonSerializer.SerializeToElement(args)));
        JsonElement List(string search = "") => Call("list",new { search });
        JsonElement History(JsonElement batch,int offset=0) => Call("history",new {batchId=Num(batch,"batchId"),offset});
        JsonElement Preview(object rows) => Call("preview",new { rows });
        JsonElement Import(object rows) => Call("import",Preview(rows));
        static long Num(JsonElement item,string key) => item.GetProperty(key).GetInt64();
        static string Value(JsonElement row,string key) => row.GetProperty(key).GetString()!;
        static JsonElement First(JsonElement result) => result.GetProperty("rows")[0];
        static void Check(bool ok,string message)
        {
            if (!ok) throw new Exception("手机号登记校验失败：" + message);
        }
        static void Reject(Action act,string expected)
        {
            try { act(); }
            catch (Exception ex) when (ex.Message.Contains(expected)) { return; }
            throw new Exception("未阻止操作：" + expected);
        }

        Check(Num(List(),"total") == 0, "初次打开应为空");
        var bad = new[] {"2026-12-15","20261215","2026-1-15","15-12-2026","12-15-2026",
            "订单号：0980001234","123","1.2E+10","¥12650000","0000000000000000"};
        var invalid = Preview(bad.Select(phone => new { phone }));
        Check(invalid.GetProperty("rows").EnumerateArray().All(x => Value(x,"status") == "异常"), "过滤日期、订单和金额");
        Check(Num(Import(new[] { new { phone="0980001234", issue="精度丢失" } }),"count") == 0, "源文件异常");
        var row = new { device="多开手机2", slot="001", phone="0960003321", role="助理", channel="手动", note="保留" };
        var original = Call("save",new { row });
        var sample = new object[] {
            new { device="多开手机1", slot="001", phone="0980001234", role="助理" },
            new { device="多开手机1", slot="002", phone="0980005678", role="客服" },
            new { device="多开手机1", slot="003", phone="0970009012", role="监控" },
            new { device="多开手机2", slot="001", phone="096-000-3321", role="助理" },
            new { device="多开手机2", slot="002", phone="0980001234", role="助理", line=8 },
            new { device="多开手机2", slot="003", phone="0970000846", role="客服" }
        };
        var first = Preview(sample);
        var rows = first.GetProperty("rows");
        Check(rows.EnumerateArray().Select(x => Value(x,"status")).SequenceEqual(["新增","新增","新增","重复","冲突","新增"]),
            "批内及已有号码比对");
        Check(Num(rows[4],"line") == 8 && !rows[4].GetProperty("canTransfer").GetBoolean(), "来源行及同批冲突");
        var batch = Call("import",first);
        Check(Num(batch,"count") == 4 && Num(List(),"total") == 5, "只导入新增号码");
        var summary = batch.GetProperty("summary");
        Check(Num(summary,"added")==4 && Num(summary,"duplicate")==1 && Num(summary,"conflict")==1,"导入结果仅统计实际写入及跳过");
        Check(Num(History(batch),"total")==4 && Num(First(Call("history",new {})),"added")==4,"历史仅含实际影响");
        Reject(() => Call("import",first), "重新预览");
        Check(Num(Import(sample),"count") == 0, "重复导入");
        var filter = new { search="000", role="助理", channel="手动", device="多开手机2" };
        var subset = Call("list",filter);
        var revision = Num(subset,"revision");
        Check(Num(subset,"total")==1 && Num(subset,"devices")==1 && Num(subset,"valid")==1 && Num(subset,"duplicates")==0, "组合筛选与统计");
        Check(Call("filters",new {}).GetProperty("device").GetArrayLength()==2,"设备筛选");
        var ids = new[]{Num(original,"id")};
        var bulk = Call("bulk",new { operation="编辑",count=1,ids,revision,patch=new {channel="接码",note="=1+2"} });
        Reject(()=>Call("bulk",new { operation="删除",count=1,ids,revision }),"台账已变更");
        var sheet=Call("excel",new {channel="接码",revision=Num(List(),"revision")});
        var workbook=Spreadsheets.Read(JsonSerializer.SerializeToElement(new {name="测试.xlsx",data=Value(sheet,"data")}));
        var roundtrip=JsonSerializer.SerializeToElement(workbook);
        Check(roundtrip.GetProperty("rows").GetArrayLength()==1 && Value(First(roundtrip),"phone")==row.phone
            && Value(First(roundtrip),"slot")=="001" && Value(First(roundtrip),"note")=="=1+2","筛选表格导出保留文本");
        var removed=Call("bulk",new { operation="删除",count=1,channel="接码",all=true,revision=Num(List(),"revision") });
        Check(Num(List(),"total")==4 && Num(List(),"lastBatch")==Num(removed,"batchId"),"筛选批删");
        Check(Value(First(History(removed)),"change")=="恢复删除" && Num(History(bulk).GetProperty("batch"),"blocked")==1,"批删预览与被覆盖的编辑");
        Reject(()=>Call("undo",new { batchId=Num(removed,"batchId"),revision }),"台账已变更");
        Call("undo",removed);
        Call("undo",bulk);
        Check(First(List(row.phone)).GetRawText()==original.GetRawText(), "批量编辑和删除快照恢复");
        var move = new { phone="096 000 3321", role="客服", device="手机3", slot="008", transfer=true };
        var conflict = Preview(new[] {move});
        Check(First(conflict).GetProperty("canTransfer").GetBoolean() && Num(Call("import",conflict),"count") == 0, "未确认时不转移");
        var transfer = Call("import", new { rows = new[] {move}, revision = Num(conflict,"revision") });
        var reversal = First(History(transfer));
        Check(Value(reversal,"change")=="撤回转移" && Value(reversal,"diff").Contains("手机3 → 多开手机2") &&
            Num(transfer.GetProperty("summary"),"moved")==1, "仅显示实际转移与撤销方向");
        var moved = First(List("096-000"));
        Check(Value(moved,"slot") == "008" && Value(moved,"phone") == row.phone && Value(moved,"note") == "保留", "转移保留原值");
        var update = Import(new[] {new { phone=row.phone, role="监控" }});
        Check(Value(First(List("手机3")),"role") == "监控", "同位置更新");
        Reject(() => Call("undo",transfer), "后来");
        Call("undo",update);
        Call("undo",transfer);
        Check(First(List("096000")).GetRawText() == original.GetRawText(), "撤销恢复快照");
        Check(Num(List(),"lastBatch") == Num(batch,"batchId") && Num(Call("undo",batch),"count") == 4, "撤销新增批次");

        var edit = new { id=Num(original,"id"), version=Num(original,"version"), phone=row.phone, device="手机5", slot="001" };
        Reject(() => Call("save",new { row=edit }),"转移");
        var saved = Call("save",new { row=edit, transfer=true });
        Reject(() => Call("delete",original),"已变更");
        var removedAgain=Call("bulk",new {operation="删除",all=true,count=1,revision=Num(List(),"revision")});
        var replacement=Call("save",new {row});
        Reject(()=>Call("undo",removedAgain),"已重新登记");
        Check(Num(List(),"total")==1 && Num(First(List()),"id")==Num(replacement,"id"),"撤销不覆盖重登号");
        Call("delete",replacement);
        Call("undo",removedAgain);
        Call("delete",saved);
        Check(Num(List(),"total") == 0, "删除");
        var empty = Import(new[] { new { device="手机1", slot="001" } });
        var ambiguous = Preview(new[] {
            new {device="手机1", slot="001", phone="0980001234"},
            new {device="手机1", slot="001", phone="0980005678"}
        });
        Check(Value(ambiguous.GetProperty("rows")[1],"status") == "异常", "待补位置不可重复写入");
        var filled = Import(new[] {new {device="手机1", slot="001", phone="+91 90000-00000"}});
        Check(Num(List(),"total") == 1 && Value(First(List()),"phone") == "+91 90000-00000", "待补号码及国际区号");
        var possible = First(Preview(new[] {new {phone="9000000000"}}));
        Check(Value(possible,"status") == "新增" && Value(possible,"reason") != "", "区号差异只提示");
        var relocate = new { phone="+91 90000-00000", device="手机2", slot="001", transfer=true };
        var moving = Call("import",new {rows=new[]{relocate}, revision=Num(List(),"revision")});
        var reserved = Import(new[] { new {device="手机1",slot="001"} });
        var later = List();
        var occupied = History(moving);
        Check(Num(occupied.GetProperty("batch"),"blocked")==1 && Value(First(occupied),"change")=="原位置已有新登记",
            "撤销转移前发现原位置已再次登记待补");
        Reject(()=>Call("undo",new {batchId=Num(moving,"batchId"),revision=Num(later,"revision")}),"原位置");
        Check(List().GetRawText()==later.GetRawText(),"拒绝撤销后两个位置均不变");
        var movedRow=First(List(relocate.phone));
        var returnRow=new {id=Num(movedRow,"id"),version=Num(movedRow,"version"),device="手机1",slot="001",phone=relocate.phone};
        Reject(()=>Call("save",new {row=returnRow,transfer=true}),"待补");
        Reject(()=>Call("bulk",new {operation="编辑",ids=new[]{returnRow.id},count=1,revision=Num(later,"revision"),
            patch=new{device="手机1"},transfer=true}),"待补");
        Check(Value(First(Preview(new[]{returnRow})),"status")=="异常","导入转移不能占用现有待补位置");
        Call("undo",reserved);
        Call("undo",moving);
        var occupiedAgain=Import(new[] {new {device="手机1",slot="001",phone="0980008765"}});
        Reject(()=>Call("undo",filled),"原位置");
        var restored=First(List(relocate.phone));
        Reject(()=>Call("save",new {row=new {id=Num(restored,"id"), version=Num(restored,"version"),
            phone="",device="手机1",slot="001"}}),"待补");
        Call("undo",occupiedAgain);
        Call("undo",filled);
        Call("undo",empty);
        var regional = Preview(new[] {new {phone="919801234567"},new {phone="9801234567"}});
        var second = regional.GetProperty("rows")[1];
        Check(Value(second,"status")=="新增" && Value(second,"reason")!="" && Value(second,"phone")=="9801234567",
            "无加号的区号差异也只提示，不截断原号");

        // 让第二行在写入阶段失败，确认首行和批次记录一起回滚。
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TEMP TRIGGER registry_write_failure BEFORE INSERT ON registry_rows
                WHEN NEW.phone='0980005678' BEGIN SELECT raise(ABORT, 'registry-failed'); END;
                """;
            cmd.ExecuteNonQuery();
            try { Reject(() => Import(sample), "registry-failed"); }
            finally { cmd.CommandText = "DROP TRIGGER registry_write_failure"; cmd.ExecuteNonQuery(); }
            Check(Num(List(),"total") == 0 && Num(List(),"lastBatch") == 0, "整批回滚");
        }

        var large = Enumerable.Range(0,10_000).Select(i => new {phone=$"012345{i:D5}",slot=$"{i:D5}"}).ToArray();
        Reject(() => Preview(large.Append(large[0])), "10000");
        var bigBatch = Import(large);
        var page = Call("list",new { offset=9998, limit=10 });
        Check(Num(page,"total") == 10000 && page.GetProperty("rows").GetArrayLength() == 2 &&
            Value(First(page),"slot") == "00001", "万条导入及分页");
        var end=History(bigBatch,9980);
        Check(Num(end,"total")==10000 && end.GetProperty("rows").GetArrayLength()==20,"大批历史按页返回，不展开整批");
        Call("delete",First(page));
        Check(Num(History(bigBatch).GetProperty("batch"),"blocked")==1,"撤销预览检查全批，保护后续删除");
        Reject(() => Call("undo",bigBatch),"后来");
        Check(Num(List(),"total") == 9999 && Num(List(),"lastBatch") == 0, "保护后续删除，撤销失败无部分写入");
    }

    public static void Scale(SqliteConnection db)
    {
        var sql = new ModuleDb(db);
        JsonElement Call(string action,object args) => JsonSerializer.SerializeToElement(
            Registry.Run(db,"registry."+action,JsonSerializer.SerializeToElement(args)));
        JsonElement Crm(string action,object args) => JsonSerializer.SerializeToElement(
            Customers.Run(db,"customers."+action,JsonSerializer.SerializeToElement(args)));
        static void Check(bool ok,string step)
        {
            if (!ok) throw new Exception("台账隔离与规模测试失败："+step);
        }
        const string phone="09876000000";
        var source=Crm("save",new {phone,name="同号客户"}).Int("id");
        sql.Exec("INSERT INTO ws_entry(customer,kind,title,day,status) VALUES($p0,'报名','原单','2026-01-01','已确认')",source);
        JsonElement Details()=>Crm("detail",new {id=source});
        var customer=Details();
        void Isolated(string label) => Check(Details().GetRawText()==customer.GetRawText() &&
            sql.Id("SELECT count(*) FROM ws_customer")==1 && sql.Id("SELECT count(*) FROM ws_entry")==1,label);
        JsonElement Preview(string device)=>Call("preview",new {rows=new[]{new{phone,device,slot="001"}}});
        var initial=Call("import",Preview("设备1"));
        Isolated("同号导入");
        var move=Call("import",new{rows=new[]{new{phone,device="设备2",transfer=true}},revision=Preview("设备2").Int("revision")});
        Isolated("号码转移");
        var deletion=Call("bulk",new{operation="删除",all=true,count=1,revision=move.Int("batchId")});
        Isolated("号码删除");
        Call("undo",deletion);
        Isolated("撤销删除");
        Call("undo",move);
        Isolated("撤销转移");
        var ledger=Call("list",new {}).GetRawText();
        Crm("archive",new {id=source,version=customer.GetProperty("row").Int("version"),reason="重档核对"});
        Crm("save",new {phone,name="新档案"});
        var revision=Crm("mergePreview",new {source}).Text("revision");
        var merge=Crm("merge",new {source,revision});
        Check(Call("list",new {}).GetRawText()==ledger,"客户合并不得影响台账");
        Crm("undo",new {batch=merge.Int("batch")});
        Check(Call("list",new {}).GetRawText()==ledger,"客户合并撤销不得影响台账");
        Call("undo",initial);

        var timer=Stopwatch.StartNew();
        for(int i=0;i<10;i++)
        {
            var rows=Enumerable.Range(0,10000).Select(n=>new {
                device="设备"+i,slot=$"{n:D4}",phone=$"09876{i}{n:D5}",role="助理",channel="渠道"+(i%2)
            });
            var plan=Call("preview",new {rows});
            Check(Call("import",plan).Int("count")==10000,"单批一万条");
        }
        Console.WriteLine($"台账 · 同号客户隔离通过，累计十万条预览及导入 {timer.Elapsed.TotalSeconds:0.00}s");
        void Times(string label,object scope,int count)
        {
            var samples=new List<double>();
            for(int i=0;i<20;i++)
            {
                timer.Restart();
                var page=Call("list",scope);
                samples.Add(timer.Elapsed.TotalMilliseconds);
                Check(page.Int("total")==count && page.GetProperty("rows").GetArrayLength()==50,label);
            }
            samples.Sort();
            Console.WriteLine($"台账 · {label} n=20 median={samples[10]:0.00}ms P95={samples[18]:0.00}ms");
        }
        Times("末页",new {offset=99950},100000);
        Times("设备筛选",new {device="设备7"},10000);
        Times("搜索",new {search="098769"},10000);
        int before=0;
        timer.Restart();
        for(int page=0;page<100;page++)
        {
            var rows=Call("list",new {exporting=true,before,limit=1000}).GetProperty("rows");
            Check(rows.GetArrayLength()==1000 && rows[0].Text("phone")==$"09876{9-page/10}{9999-page%10*1000:D5}","全量导出分页");
            before=rows[999].Int("id");
        }
        Console.WriteLine($"台账 · 读取全量导出一百页 {timer.Elapsed.TotalSeconds:0.00}s");
        timer.Restart();
        var sheet=Call("excel",new {revision=Call("list",new {exporting=true}).Int("revision")});
        var bytes=sheet.GetProperty("data").GetBytesFromBase64();
        Console.WriteLine($"台账 · 导出十万条 Excel {timer.Elapsed.TotalSeconds:0.00}s，文件 {bytes.Length} 字节");
        using var zip=new ZipArchive(new MemoryStream(bytes),ZipArchiveMode.Read);
        using var stream=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        using var xml=XmlReader.Create(stream);
        var lines=0;
        while (xml.Read()) if (xml.NodeType==XmlNodeType.Element && xml.LocalName=="row") lines++;
        Check(lines==100001,"导出行数含表头");
    }
}
