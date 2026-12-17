using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static class AutomationChecks
{
    public static void Run(SqliteConnection db)
    {
        var sql=new ModuleDb(db);
        JsonElement Call(string op,object? args=null) => JsonSerializer.SerializeToElement(
            Automation.Run(db,"automation."+op,JsonSerializer.SerializeToElement(args??new {})));
        static void Check(bool value,string step)
        {
            if(!value) throw new Exception("自动化校验失败："+step);
        }
        static void Refuse(Action action,string message)
        {
            try { action(); }
            catch(InvalidOperationException ex) when(ex.Message.Contains(message)) { return; }
            catch(InvalidDataException ex) when(ex.Message.Contains(message)) { return; }
            throw new Exception("未阻止操作："+message);
        }
        sql.Exec("""
            INSERT INTO ws_account(code) VALUES(''),('A'),('B');
            INSERT INTO ws_customer(id,name,phone,city,job,years,group_name,created_day) VALUES
                (1,'齐一','0910000001','','','','','2025-01-01'),(2,'乔二','0910000002','上海','','','','2025-01-02');
            INSERT INTO crm_profile(customer,vip,page,assistant,rating) VALUES(1,1,'页面甲','A','A'),(2,0,'页面甲','','B');
            INSERT INTO ws_entry(customer,kind,title,day,status) VALUES(1,'报名','测试','2025-01-02','已确认');
            """);
        var rule=Call("rule",new {title="客户回访",segment="VIP",days=1});
        int id=rule.Int("id");
        Check(Call("preview",rule).Int("count")==1,"预览");
        Refuse(()=>Call("execute",rule),"启用");
        Call("enable",new {id,enabled=true});
        Call("config",new {background=false,suggest=true});
        Check(Call("tick").Int("created")==0,"暂停");
        Call("config",new {background=true});
        Check(Call("tick").Int("created")==1 && Call("execute",rule).Int("created")==0,"恢复和去重");
        var history=Call("history",new {rule=id,status="待跟进"});
        var task=history.GetProperty("rows")[0];
        Call("link",new {entryId=1,taskId=task.Int("taskId"),version=task.Int("version")});
        Refuse(()=>Call("link",new {entryId=1,taskId=task.Int("taskId"),version=task.Int("version")}),"变更");
        Check(Call("history").GetProperty("rows")[0].Int("entryId")==1,"原单和历史");
        var template=Call("template",new{title="回访",body="已联系"}).GetProperty("rows")[0];
        Call("template",new{id=template.Int("id"),title="联系",body="待联系"});
        Check(Call("templates").GetProperty("rows")[0].Text("title")=="联系","模板修改");
        Call("template",new{id=template.Int("id"),remove=true});
        Check(Call("templates").GetProperty("rows").GetArrayLength()==0,"模板删除");

        sql.Exec("UPDATE crm_profile SET hot=1 WHERE customer=1");
        Check(Call("preview",new {id=1}).Int("count")==1, "首次跟进排除已有任务");
        void VerifyRule(string segment)
        {
            var item=Call("rule",new {title=segment+"检查",segment});
            Check(Call("preview",item).Int("count")==1,segment+"筛选");
            Call("enable",new {id=item.Int("id"),enabled=true});
            Check(Call("execute",item).Int("created")==1 && Call("execute",item).Int("created")==0,segment+"只触发一次");
        }
        foreach(var segment in new[]{"热聊","待补城市","高评级未跟进","已报名未跟进"}) VerifyRule(segment);

        Check(Call("suggestions").Int("total")==0,"同来源样本不足");
        Call("config",new {quick=true,stale=true});
        Check(Call("status").Flag("quick") && Call("reminders").Int("total")==1,"快速录入默认项和超过三天热聊提醒");
        sql.Exec("""
            INSERT INTO ws_customer(id,name,phone,city,job,years,group_name,created_day)
            SELECT value,'样本'||value,'098000000'||value,'上海','','','','2025-01-01' FROM json_each('[3,4,5,6]');
            INSERT INTO crm_profile(customer,page,assistant) SELECT id,'页面甲',iif(id=6,'B','A') FROM ws_customer WHERE id>2;
            """);
        var advice=Call("suggestions",new {search="乔二"}).GetProperty("rows")[0];
        Call("assign",advice);
        Check(Call("suggestions").Int("total")==0 && sql.Id("SELECT 1 FROM crm_profile WHERE customer=2 AND assistant='A'")==1,"建议确认");
        Refuse(()=>Call("assign",advice),"变更");

        const string delivery="""
            [{"id":"a1","phone":"0910000001","direction":"收件","body":"仅本机","at":"2025-03-04 14:22"}]
            """;
        JsonElement Send(string account,string content) => Call("receive",new {account,generation=0,file="消息.json",content});
        var bad=delivery.Replace("}]", "},{\"account\":\"B\"}]");
        Check(Send("A",bad).Text("reason")!="" && sql.Id("SELECT count(*) FROM ws_message")==0,"跨账号整批回滚");
        Check(Send("A",delivery).Int("applied")==1 && Send("A",delivery).Flag("duplicate"),"按文件去重");
        Check(Send("B",delivery).Int("applied")==1 && Send("A",delivery+" ").Int("skipped")==1,"账号隔离与来源去重");
        Check(Call("status").Int("failed")==1,"手选同名文件不能自动清除旧失败");
        var fault=Call("batches",new {state="失败",account="A"}).GetProperty("rows")[0];
        object RetryFile(JsonElement failure,string content,string account="A") => new {account,generation=0,
            id=failure.Int("id"),digest=failure.Text("digest"),attempts=failure.Int("attempts"),file="修订.json",content};
        Refuse(()=>Call("retry",RetryFile(fault,delivery,"B")),"批次");
        Refuse(()=>Call("retry",new {account="A",generation=0,id=fault.Int("id"),attempts=1,digest="旧摘要"}),"批次");
        Check(Call("retry",RetryFile(fault,"[")).Text("reason")!="" && Call("status").Int("failed")==1,"失败重试只计一次，不增加新批次");
        Refuse(()=>Call("retry",RetryFile(fault,delivery)),"批次");
        fault=Call("batches",new {state="失败",account="A"}).GetProperty("rows")[0];
        Check(fault.Int("attempts")==2 && Call("retry",RetryFile(fault,delivery)).Flag("duplicate") &&
              Call("batches",new {state="已恢复"}).Int("total")==1,"明确选定原批次后恢复");
        Refuse(()=>Call("retry",RetryFile(fault,delivery)),"批次");
        Check(Call("batches",new {account="A",generation=1}).Int("total")==0,"按账号绑定代次查看批次");
        Check(Send("A",delivery.Replace("a1","a3").Replace("}]",",\"archived\":true}]")).Text("reason").Contains("归档"),"归档需要另行授权");
        fault=Call("batches",new {state="失败",account="A"}).GetProperty("rows")[0];
        Check(Call("retry",RetryFile(fault,delivery)).Flag("duplicate") && Call("status").Int("failed")==0,"恢复为已处理内容");
        Call("feed",new {account="A",generation=0,paused=true});
        Refuse(()=>Send("A",delivery),"暂停");

        const string directory="""
            [{"type":"群目录页","groups":[{"group":"g1","title":"群甲"}],"at":"2025-03-05 09:00"},
             {"type":"群目录","group":"g2","title":"群乙","at":"2025-03-05 09:01"},
             {"type":"群组事件","event":"成员快照","group":"g2","id":"b1","complete":true,"phones":["0910000001"],"count":1,"at":"2025-03-05 09:02"}]
            """;
        Check(Send("",directory.Replace("count\":1","count\":2")).Text("reason").Contains("人数") &&
            sql.Id("SELECT count(*) FROM ws_group")==0,"人数不符整批回滚");
        var invalidRoster=Call("batches",new {state="失败",account=""}).GetProperty("rows")[0];
        Check(Call("retry",RetryFile(invalidRoster,directory,"")).Int("applied")==3 && sql.Id("SELECT count(*) FROM ws_member")==1,"监控目录及旧快照");
        var join=Call("rule",new {title="群内联系",segment="进群"});
        Call("enable",new {id=join.Int("id"),enabled=true});
        const string group="""
            [{"type":"进群","group":"g1","id":"e1","phone":"0910000002","at":"2025-03-05 12:28"}]
            """;
        Check(Send("",group).Int("applied")==1 && Call("tick").Int("created")==1,"群成员事件");
        Check(Send("",group+" ").Int("skipped")==1 && Call("tick").Int("created")==0,"重放群事件只创建一次任务");

        Groups.Run(db,"groups.track",JsonSerializer.SerializeToElement(new {
            groupId=1,message="消息甲",stamp="2025-03-05 12:30",own=true,targets=new[]{2}
        }));
        const string read="""
            [{"type":"回执","status":"read","group":"g1","id":"消息甲","phone":"0910000002","at":"2025-03-05 12:31"}]
            """;
        Check(Send("",read).Int("applied")==1,"接收阅读回执");
        VerifyRule("确认阅读");
        var leave=group.Replace("进群","退群").Replace("e1","e2").Replace("12:28","12:33");
        Check(Send("",leave).Int("applied")==1,"接收退群事件");
        VerifyRule("退群");
        sql.Exec("UPDATE ws_customer SET phone='0919000002' WHERE id=2");
        foreach (var segment in new[]{"进群","退群","确认阅读"})
            Check(Call("preview",Call("rule",new {segment,title="旧号核对"})).Int("count")==0,"换号后不再触发"+segment);
        sql.Exec("UPDATE ws_customer SET phone='0910000002' WHERE id=2");

        var path=Directory.CreateTempSubdirectory("nexus-feed-");
        try
        {
            var initialDirectory=path.FullName;
            if(OperatingSystem.IsMacOS() && (initialDirectory.StartsWith("/tmp/") || initialDirectory.StartsWith("/var/")))
                initialDirectory="/private"+initialDirectory;
            string file=Path.Combine(initialDirectory,"batch.json");
            File.WriteAllText(file,"[]");
            Call("feed",new {account="B",generation=0,folder=initialDirectory,authorize=true});
            Check(Call("tick").Int("failed")==1,"接收目录记录失败");
            Check(Call("tick").Int("failed")==0,"不自动重复处理未修复的失败文件");
            var failed=Call("batches",new {state="失败",account="B"}).GetProperty("rows")[0];
            Check(failed.Int("attempts")==1,"失败文件只记一次");
            File.WriteAllText(file,delivery.Replace("a1","a2"));
            Check(Call("retry",failed).Int("applied")==1 && Call("tick").Int("received")==0,"重试和断点续收");
            Check(Call("status").Int("failed")==0,"失败记录恢复");
            var files=new[]{file, Path.Combine(path.FullName,"b.json"), Path.Combine(path.FullName,"c.json")};
            for(int i=1;i<files.Length;i++) File.WriteAllText(files[i],delivery.Replace("a1","b"+i));
            Check(Call("tick").Int("received")==2,"新文件优先");
            for(int i=0;i<files.Length;i++)
            {
                var stamp=File.GetLastWriteTimeUtc(files[i]);
                File.WriteAllText(files[i],delivery.Replace("a1","c"+i));
                File.SetLastWriteTimeUtc(files[i],stamp);
            }
            foreach(var _ in files) Check(Call("tick").Int("received")==1,"每轮复核一个同名、同大小、同时间的替换文件");
            long before=sql.Id("SELECT total_changes()");
            foreach(var _ in files) Check(Call("tick").Int("received")==0,"未变化文件不重复接收");
            Check(sql.Id("SELECT total_changes()")==before,"轮巡空闲时不改数据库和历史");
            string empty=Path.Combine(initialDirectory,"00.json");
            File.WriteAllText(empty,"");
            File.WriteAllText(Path.Combine(initialDirectory,"01.json"),delivery.Replace("a1","after-empty"));
            var round=Call("tick");
            Check(round.Int("failed")==1 && round.Int("received")==1,"空文件不阻塞同轮其他批次");
            before=sql.Id("SELECT total_changes()");
            Check(Call("tick").Int("failed")==0 && sql.Id("SELECT total_changes()")==before,"相同读取失败不重复计数");
            File.WriteAllText(empty,delivery.Replace("a1","fixed-empty"));
            Check(Call("tick").Int("received")==1 && Call("status").Int("failed")==0,"空文件补全后自动恢复");
        }
        finally { path.Delete(true); }
        sql.Exec("INSERT INTO auto_batch(account,generation,digest,file,folder,stamp,state) VALUES('A',12,'other','old.json','','','失败')");
        Check(Call("status").Int("failed")==0 && Call("batches",new {state="失败",current=true}).Int("total")==0 &&
            Call("batches",new {state="失败"}).Int("total")==1,"历次绑定失败单独追溯，不混入当前账号提醒");
        var queueDir=Directory.CreateTempSubdirectory("nexus-retry-");
        try
        {
            var directoryPath=queueDir.FullName;
            if(OperatingSystem.IsMacOS() && (directoryPath.StartsWith("/tmp/") || directoryPath.StartsWith("/var/")))
                directoryPath="/private"+directoryPath;
            string BadFile(int i)=>Path.Combine(directoryPath,$"{i:D3}.json");
            // The first broken file must not indefinitely hide later arrivals.
            for(int i=0;i<53;i++)File.WriteAllText(BadFile(i),"[null]"+new string(' ',i));
            Call("feed",new {account="B",generation=0,version=1,folder=directoryPath,authorize=true});
            for(int i=0;i<14;i++)Call("tick");
            Check(Call("batches",new {account="B",state="失败"}).Int("total")==53,"断点扫描覆盖后续失败文件");
            Check(Send("B","[false]").Text("reason")!="","手选失败");
            JsonElement Plan()=>Call("retryPlan",new {all=true,account="B",state="失败"});
            JsonElement Next(JsonElement plan,int index=0)=>Call("retryNext",new {token=plan.Text("token"),index,confirm=true});
            var first=Plan();
            Check(first.Int("manual")==1 && first.Int("total")==53 &&
                Call("retryPage",new {token=first.Text("token"),offset=50}).GetProperty("rows").GetArrayLength()==3,
                "目录清单跨页，手选文件排除");
            Refuse(()=>Call("retryNext",new {token=first.Text("token"),index=0}),"进度");
            var rows=Call("batches",new {account="B",state="失败"}).GetProperty("rows");
            var selected=Call("retryPlan",new {items=new[]{rows[1],rows[2]}});
            Refuse(()=>Next(first),"失效");
            Check(selected.Int("total")==2,"选择重试范围");
            Call("feed",new {account="B",generation=0,version=2,paused=true});
            Check(Next(selected).Text("status")=="已跳过" && Plan().Int("blocked")==54,"暂停后清单不可执行");
            Call("feed",new {account="B",generation=0,version=3,folder=directoryPath});
            Refuse(()=>Call("retryPlan",new {items=new[]{rows[1]}}),"授权已变化");
            var edits=Plan();
            int attempts=(int)sql.Id("SELECT attempts FROM auto_batch WHERE file='052.json'");
            File.WriteAllText(BadFile(52),delivery.Replace("a1","new1").Replace("[{","[{\"account\":\"A\","));
            Check(Next(edits).Text("status")=="仍失败" &&
                sql.Id("SELECT attempts FROM auto_batch WHERE file='052.json'")==attempts+1,"同名换错账号文件无法写入");
            Refuse(()=>Next(edits),"进度");
            File.Delete(BadFile(51));
            Check(Next(edits,1).Text("status")=="已跳过","不可读文件不推进断点");
            File.WriteAllText(BadFile(50),delivery.Replace("a1","new2"));
            Check(Next(edits,2).Text("status")=="已恢复","目录中用户修正的同名文件可恢复");
            if(!OperatingSystem.IsWindows())
            {
                File.Delete(BadFile(49));
                File.CreateSymbolicLink(BadFile(49),BadFile(50));
                Check(Next(edits,3).Text("status")=="已跳过","原文件被链接替换");
            }
            var older=Plan();
            Call("feed",new {account="B",generation=0,version=4,folder="",authorize=true});
            Check(Next(older).Text("status")=="已跳过" && Plan().Int("total")==0,"改用手选后原目录授权作废");
            Check(Call("retryPlan",new {all=true,account="A"}).Int("blocked")==1,"历史账号代次不可重试");
        }
        finally {queueDir.Delete(true);}
        CaptureChecks(Check,Refuse);
    }

    static void CaptureChecks(Action<bool,string> check,Action<Action,string> refuse)
    {
        using var db=DesktopSession.Connect(":memory:","",true);
        var sql=new ModuleDb(db);
        static JsonElement Json(object data)=>JsonSerializer.SerializeToElement(data);
        JsonElement Call(string op,object args)=>Json(Automation.Run(db,"automation."+op,Json(args)));
        void Grant(string code,string operation,int revision,string scope="all") =>
            Maintenance.Run(db,"maintenance.account",Json(new {code,role=code==""?"monitor":"assistant",
                operation,revision,binding="test-"+code,scope,confirm=true}));
        foreach(string code in new[]{"A","B",""}) Grant(code,"bind",0);
        sql.Exec("""
            INSERT INTO ws_customer(id,name,phone,city,job,years,group_name,created_day)
                VALUES(1,'齐一','0910000001','','','','','2025-01-01');
            INSERT INTO crm_excluded(phone,reason) VALUES('0910000003','测试排除');
            """);
        var sync=Call("sync",new {account="A"});
        var format=sync.Text("format");
        var workspace=sync.Text("workspace");
        check(sync.GetProperty("accounts").GetArrayLength()==3 && format=="ws-nexus-capture-1","账号列表及包格式");
        const string at="2026-01-20T09:00:00+08:00";
        object Message(int seq,string phone="0910000001",string body="原文",bool archived=false) =>
            new {seq,at=$"2026-01-20T09:{seq%60:D2}:00+08:00",id="m"+seq,phone,body,archived,direction="收件"};
        object Packet(string account,int first,int last,int through,object[]? items=null,string stream="main",
            int revision=1,int generation=1,int feedVersion=0) =>
            new {format,workspace,account,role=account==""?"monitor":"assistant",generation,revision,feedVersion,
                stream,first,last,through,events=items??Enumerable.Range(first,last-first+1).Select(i=>Message(i)).ToArray()};
        JsonElement Receive(string account,object packet,int generation=1) =>
            Call("capture",new {account,generation,packet});
        JsonElement Upload(string account,string text,int generation=1) =>
            Call("receive",new {account,generation,file="fixture.json",content=text});
        JsonElement Gaps(string account="A",string stream="main",int offset=0) =>
            Call("gaps",new {account,generation=1,stream,offset});
        JsonElement Current(string account)=>
            Call("sync",new {account,detail=true}).GetProperty("accounts").EnumerateArray().Single(a=>a.Text("account")==account);
        var packet3=Packet("A",3,3,5);
        var first=Receive("A",packet3);
        var progress=first.GetProperty("coverage");
        check(first.Int("applied")==1 && progress.Int("checkpoint")==0 && progress.Int("missing")==4,
            "收到第三条不能越过前两条");
        var batch=Call("batches",new {account="A",search="main"}).GetProperty("rows")[0].GetProperty("receipt");
        check(batch.Int("first")==3 && batch.Int("last")==3 && batch.Int("through")==5,"按来源定位原批次并核对序号");
        var holes=Gaps().GetProperty("rows");
        check(holes.GetArrayLength()==2 && holes[0].Int("first")==1 && holes[0].Int("last")==2 &&
            holes[1].Int("first")==4 && holes[1].Int("last")==5,"首部及尾部缺口");
        check(Receive("A",packet3).Flag("duplicate"),"相同包按摘要回执");
        var compact=JsonSerializer.Serialize(packet3);
        sql.Exec("INSERT INTO ws_account(code) VALUES('old')");
        check(!Current("old").Flag("bound") &&
            Upload("old",JsonSerializer.Serialize(Packet("old",1,1,1,revision:0,generation:0)),0).Text("reason").Contains("登记"),
            "旧账号登记前不得接收有序包");
        check(Upload("A",compact.Replace("\"first\":3","\"first\":3,\"first\":3")).Text("reason").Contains("JSON") &&
            Receive("A",Packet("A",4,4,5,[new {seq=4,at="2026-01-20T09:00:00"}])).Text("reason").Contains("时区"),
            "拒绝重复字段和不完整时间");
        var replay=Upload("A",JsonSerializer.Serialize(packet3,new JsonSerializerOptions {WriteIndented=true}));
        check(replay.Flag("duplicate") && replay.Int("batchId")==first.Int("batchId") &&
            sql.Id("SELECT count(*) FROM auto_batch WHERE state='已处理'")==1,"不同排版沿用原回执");
        check(Receive("B",Packet("B",3,3,3)).Int("applied")==1 && Current("B").Int("missing")==2,
            "同一来源和消息编号按账号隔离");
        check(Upload("B",compact).Text("reason").Contains("账号"),"跨账号拒收");
        check(Upload("A",compact.Replace(workspace,new string('x',32))).Text("reason").Contains("工作区"),"跨工作区拒收");
        check(Receive("A",Packet("A",2,3,5)).Text("reason").Contains("重叠") &&
            Receive("A",Packet("A",3,3,5,[Message(3,body:"不同内容")])).Text("reason").Contains("内容不同"),
            "重叠及冲突不写入");
        check(Receive("A",Packet("A",1,2,5,[Message(2),Message(1)])).Text("reason").Contains("序号"),"包内必须连续");
        check(Receive("A",Packet("A",1,2,5,[Message(1),Message(2,archived:true)])).Text("reason").Contains("归档") &&
            sql.Id("SELECT count(*) FROM ws_message")==2 && Current("A").Int("missing")==4,
            "无归档权限时消息与断点原子回滚");
        var bad=Call("batches",new {account="A",state="失败",search="归档"}).GetProperty("rows")[0];
        JsonElement RetryFile(JsonElement row,string text)=>Call("retry",new {account=row.Text("account"),
            generation=row.Int("generation"),id=row.Int("id"),digest=row.Text("digest"),
            attempts=sql.Id("SELECT attempts FROM auto_batch WHERE id=$p0",row.Int("id")),
            file="fixed.json",content=text});
        refuse(()=>RetryFile(bad,compact),"同一来源");
        check(RetryFile(bad,JsonSerializer.Serialize(packet3,new JsonSerializerOptions {WriteIndented=true})).Text("reason").Contains("同一来源") &&
            RetryFile(bad,JsonSerializer.Serialize(Packet("A",1,2,5,stream:"other"))).Text("reason").Contains("同一来源") &&
            RetryFile(bad,JsonSerializer.Serialize(new[]{Message(1)})).Text("reason").Contains("同一来源") &&
            sql.Id("SELECT count(*) FROM auto_receipt")==2 &&
            sql.Id("SELECT 1 FROM auto_batch WHERE id=$p0 AND state='失败'",bad.Int("id"))==1,
            "已收原包、重编码旧包、其他来源及普通数组不能替代失败序号包");
        foreach(var mismatch in new[]{("A","工作区"),("B","用途或绑定代次")})
        {
            var rejected=Call("batches",new {account=mismatch.Item1,state="失败",search=mismatch.Item2}).GetProperty("rows")[0];
            refuse(()=>RetryFile(rejected,compact),"来源无法核实");
        }
        refuse(()=>Call("receive",new {account="B",generation=1,file="legacy.json",packetOnly=true,
            content=JsonSerializer.Serialize(new[]{Message(2)})}),"只接收带序号");
        check(sql.Id("SELECT count(*) FROM as_pending WHERE account='B'")==1,"事件包入口拒收未声明账号的普通数组");
        var corrected=Call("retry",new {account="A",generation=1,id=bad.Int("id"),digest=bad.Text("digest"),
            attempts=sql.Id("SELECT attempts FROM auto_batch WHERE id=$p0",bad.Int("id")),
            file="fixed.json",content=JsonSerializer.Serialize(Packet("A",1,2,5))});
        check(corrected.Int("applied")==2 && corrected.GetProperty("coverage").Int("checkpoint")==3 &&
            Gaps().Int("total")==1,"后补第一、二条，断点续至第三条");
        var complete=Receive("A",Packet("A",4,5,5,[Message(4,"0910000002"),Message(5,"0910000003")]));
        check(complete.Int("pending")==1 && complete.Int("skipped")==1 &&
            Current("A").Int("pending")==1 && Current("A").Int("missing")==0 && Gaps().Int("total")==0,
            "排除与待关联均有处理结论，未重复制造缺口");
        check(Upload("A",JsonSerializer.Serialize(new[]{Message(6)})).Int("applied")==1 &&
            Current("A").Int("streams")==1,"旧数组不推算序号");
        var oldTime=new {at="2026-01-20 9:01:15",id="legacy-seconds",direction="收件",phone="0910000001",body="早"};
        check(Upload("A",JsonSerializer.Serialize(new[]{oldTime})).Int("applied")==1 &&
            sql.Id("SELECT count(*) FROM as_pending WHERE external='legacy-seconds' AND stamp='2026-01-20 09:01:15'")==1,
            "旧数组的单数字小时时间也保留秒");
        var question=new {seq=2,at="2026-01-20T10:01:20+08:00",id="late-question",direction="发件",phone="0910000001",body="投资多久？"};
        var answer=new {seq=1,at="2026-01-20T02:01:10Z",id="early-answer",direction="收件",phone="0910000001",body="3 saal"};
        check(Receive("A",Packet("A",2,2,2,[question],"clock")).Int("applied")==1 &&
            Receive("A",Packet("A",1,1,2,[answer],"clock")).Int("applied")==1 &&
            sql.Id("""
                SELECT count(*) FROM as_pending p JOIN ws_message m ON p.message=m.id
                WHERE p.stamp=m.stamp AND (
                  (p.external='early-answer' AND p.stamp=datetime('2026-01-20 02:01:10','localtime')) OR
                  (p.external='late-question' AND p.stamp=datetime('2026-01-20 02:01:20','localtime')))
                """)==2,"逆序到达且不同时区的消息按本地秒保存");
        check(Receive("A",Packet("A",3,3,3,[new {seq=3,at="2026-01-20T10:01Z"}],"clock")).Text("reason").Contains("精确到秒"),
            "有序包拒绝缺少秒的时间");
        for(int i=2;i<=102;i+=2)
            Receive("A",Packet("A",i,i,102,[Message(i,"0910000003")],"many"));
        check(Gaps("A","many").Int("total")==51 &&
            Gaps("A","many",50).GetProperty("rows")[0].Int("first")==101,"跨页缺口");
        var directory=Packet("",1,1,1,[new {seq=1,type="群目录",group="G",title="一群",at}]);
        check(Receive("",directory).Int("applied")==1 && Current("").Int("streams")==1,"监控号目录回执");
        Grant("","revoke",1);
        Grant("","bind",2);
        check(Current("").Int("streams")==0 && Upload("",JsonSerializer.Serialize(directory),3).Text("reason").Contains("代次"),
            "监控号换代隔离历史断点");
        Grant("B","scope",1,"none");
        refuse(()=>Receive("B",Packet("B",1,1,3)),"未授权");
        Grant("B","scope",2);
        refuse(()=>Upload("B",JsonSerializer.Serialize(Packet("B",3,3,3))),"已变更");
        check(Upload("B",JsonSerializer.Serialize(Packet("B",1,1,3))).Text("reason").Contains("已变更"),
            "重新授权不接受旧权限新包");
        check(Receive("B",Packet("B",1,1,3,revision:3)).GetProperty("coverage").Int("checkpoint")==1,
            "新权限能接续原断点");
        Call("feed",new {account="B",generation=1,version=0,paused=true});
        refuse(()=>Receive("B",Packet("B",2,2,3,revision:3)),"暂停");
        Call("feed",new {account="B",generation=1,version=1,paused=false});
        check(Upload("B",JsonSerializer.Serialize(Packet("B",2,2,3,revision:3))).Text("reason").Contains("已变更") &&
            Receive("B",Packet("B",2,2,3,revision:3,feedVersion:2)).GetProperty("coverage").Int("checkpoint")==3,
            "暂停恢复需刷新来源权限");
        var folder=Directory.CreateTempSubdirectory("receipt-repair-");
        try
        {
            var path=Path.Combine(folder.FullName,"events.json");
            Call("feed",new {account="B",generation=1,version=2,folder=folder.FullName,authorize=true});
            object DirectoryPacket(int seq,string body)=>Packet("B",seq,seq,3,
                [new {seq,at,id="dir-"+seq,phone="0910000001",direction="收件",body}],"directory",3,1,3);
            void Replace(object packet)
            {
                File.WriteAllText(path,JsonSerializer.Serialize(packet));
                Call("tick",new {});
            }
            var two=DirectoryPacket(2,"第二条");
            Replace(two);
            Replace(DirectoryPacket(3,""));
            var failed=Call("batches",new {account="B",state="失败",search="events.json"}).GetProperty("rows")[0];
            Replace(two);
            refuse(()=>Call("retry",failed),"同一来源");
            check(sql.Id("SELECT 1 FROM auto_batch WHERE id=$p0 AND state='失败'",failed.Int("id"))==1,
                "目录同名旧包不能替代失败的第三条");
            Replace(DirectoryPacket(3,"第三条"));
            check(sql.Id("SELECT 1 FROM auto_batch WHERE id=$p0 AND state='已恢复'",failed.Int("id"))==1,
                "目录同名同范围修正后才可恢复");
        }
        finally {folder.Delete(true);}
        Grant("B","revoke",3);
        refuse(()=>Receive("B",Packet("B",2,2,3)),"绑定");
    }
}
