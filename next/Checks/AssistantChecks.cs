using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Nexus;

public static class AssistantChecks
{
    public static void Run(SqliteConnection db)
    {
        var sql=new ModuleDb(db);
        JsonElement A(string op,object args) => JsonSerializer.SerializeToElement(
            Assistant.Run(db,"assistant."+op,JsonSerializer.SerializeToElement(args)));
        JsonElement W(string op,object args) => JsonSerializer.SerializeToElement(
            Workspace.Run(db,"workspace."+op,JsonSerializer.SerializeToElement(args)));
        static void Check(bool ok,string label)
        {
            if(!ok) throw new Exception("私聊助手检查失败 · "+label);
        }
        static void Reject(Action action,string label)
        {
            try { action(); }
            catch(Exception ex) when(ex is InvalidOperationException or ArgumentException) { return; }
            throw new Exception("私聊助手未拦截 · "+label);
        }
        const string phone="+910000000000", account="A", model="TeamoRouter / test";
        object Line(string external,string direction,string body) =>
            new {external,stamp="2026-01-01 10:00",direction,body};
        var rows=new[]{Line("1","回复","How long have you been investing?"),Line("2","来信","3 saal")};
        var file=new {phone,account,rows,privateConfirmed=true,archived=true};
        Reject(()=>A("import",file),"无归档授权");
        A("authorize",new {account,archive=true});
        Reject(()=>A("import",new {phone,account,privateConfirmed=true,rows=new[]{rows[0],Line("2","群成员","3 saal")}}),"不明身份");
        Check(sql.Id("SELECT count(*) FROM as_pending")==0,"失败不写入");
        Check(A("import",file).GetProperty("pending").GetInt32()==2,"缺档暂存");
        Check(A("import",file).GetProperty("duplicate").GetInt32()==2,"重复导入");
        Reject(()=>A("import",new {phone,account,privateConfirmed=true,rows=new[]{Line("2","来信","冲突")}}),"同编号原文冲突");
        Check(A("pending",new {}).GetProperty("total").GetInt32()==2 && sql.Id("SELECT count(*) FROM ws_customer")==0,"收件不建档");
        var waiting=A("coverage",new {account,kind="waiting"}).GetProperty("rows")[0];
        Check(waiting.Int("received")==2 && waiting.Int("waiting")==2 && waiting.Int("archived")==2 &&
            waiting.Text("reason").Contains("同号客户"),"归档统计与未匹配依据");
        var inbox=A("coverage",new {account,kind="inbox"}).GetProperty("rows")[0];
        Check(inbox.Int("waiting")==2 && inbox.Text("preview")=="3 saal" && !inbox.Flag("outgoingLast") &&
            W("snapshot",new {}).Int("waitingCount")==2 && !waiting.Flag("canRegister"),"私聊只显示最新暂存消息，不可建档");
        var beforeMatch=A("destination",new {phone});
        var customer=Fixtures.Customer(db,new {name="示例甲",phone,account,city="新德里"});
        int customerId=customer.GetProperty("id").GetInt32(),threadId=customer.GetProperty("threadId").GetInt32();
        var destination=A("destination",new {phone});
        Check(beforeMatch.Int("id")==0 && destination.Int("id")==customerId && destination.Text("name")=="示例甲","预览客户归属");
        Reject(()=>A("import",new {phone,account,rows,privateConfirmed=true,destination=beforeMatch}),"预览后发生关联");
        Check(A("import",new {phone,account,rows,privateConfirmed=true,destination}).Int("duplicate")==2,"重新预览后核对");
        int second=W("start",new {customerId,account="B"}).GetProperty("threadId").GetInt32();
        Check(A("pending",new {}).GetProperty("total").GetInt32()==0,"建档后关联");
        Reject(()=>A("import",new {phone,account,privateConfirmed=true,rows=new[]{Line("2","回复","3 saal")}}),"归档后方向冲突");
        Check(A("import",file).GetProperty("duplicate").GetInt32()==2,"已关联重复导入");
        void Write(int threadId,string text,bool outgoing) => W("record",new {threadId,text,outgoing});
        Write(threadId,"How long have you worked here?",true);
        Write(threadId,"3 saal",false);
        Write(threadId,"आप कहाँ रहते हैं?",true);
        Write(threadId,"मुंबई",false);
        Write(threadId,"How old are you?",true);
        Write(second,"35",false);
        Check(A("analyze",new {}).GetProperty("added").GetInt32()==2,"职业时长不等于投资时长，证据不跨助理");
        Check(A("analyze",new {}).GetProperty("added").GetInt32()==0,"重复扫描");
        int Fact(string field)=>A("facts",new {field}).GetProperty("rows")[0].GetProperty("id").GetInt32();
        var cover=A("coverage",new {}).GetProperty("rows")[0];
        Check(cover.Int("threadId")==threadId && cover.Int("review")==1 && cover.Int("pending")==0 &&
            cover.Int("outgoing")==1,"归档会话只含接收原文及其核对线索");
        int id=Fact("years");
        var accept=new {id,customerId,result="accept",version=1,value="3 年"};
        sql.Exec("INSERT OR REPLACE INTO crm_profile(customer,locked) VALUES($p0,1)",customerId);
        Reject(()=>A("resolve",accept),"人工锁");
        sql.Exec("UPDATE crm_profile SET locked=0");
        A("resolve",accept);
        Check((string?)sql.Scalar("SELECT years FROM ws_customer")=="3 年","核对后更新");
        Reject(()=>A("resolve",accept),"旧版本");
        A("resolve",new {id,customerId,result="undo",version=2});
        Check((string?)sql.Scalar("SELECT years FROM ws_customer")=="","撤销补档");
        Reject(()=>A("resolve",new {id=Fact("city"),customerId,result="accept",version=3,value="Mumbai"}),"不覆盖旧值");
        var aid=sql.Id("SELECT min(id) FROM ws_message");
        Reject(()=>A("message",new {threadId,op="delete",ids=new[]{aid}}),"保护证据");
        Reject(()=>A("message",new {threadId=second,op="star",ids=new[]{aid}}),"跨会话星标");
        A("message",new {threadId,op="star",ids=new[]{aid}});
        Check(A("history",new {threadId,kind="star",query="invest"}).GetProperty("total").GetInt32()==1,"星标与查找");
        A("message",new {threadId,op="phrase",value="Hello"});
        Check(A("tools",new {threadId=second}).GetProperty("phrases").GetArrayLength()==0,"常用语隔离");
        Reject(()=>A("file",new {threadId,filename="a.txt",data="YQ==",outgoing=false}),"接收附件授权");
        var attachment=A("file",new {threadId,filename="a.txt",data="YQ=="}).GetProperty("id").GetInt32();
        Reject(()=>A("file",new {threadId=second,id=attachment}),"附件越权读取");
        Check(A("file",new {threadId,id=attachment}).GetProperty("data").GetString()=="YQ==","附件内容");
        var request=new {threadId,model,mode="资料提取",prompt="核对客户回答"};
        Reject(()=>A("preview",request),"单独的模型授权");
        A("authorize",new {account,model=true});
        var preview=A("preview",request);
        Check(!preview.GetProperty("context").GetString()!.Contains("a.txt"),"会话外发范围排除附件");
        Reject(()=>A("request",request),"禁止跳过预览");
        var ask=new {threadId,model,request.mode,request.prompt,preview,confirmed=true};
        A("request",ask);
        Write(threadId,"更新原文",false);
        Reject(()=>A("request",ask),"预览时效");
        A("authorize",new {account,model=false});
        Check(A("requests",new {threadId}).GetProperty("rows")[0].GetProperty("status").GetString()=="已撤销","撤权停止任务");
        A("request",new {mode="运营分析",model="本机汇总",prompt="今日简报"});
        Check(A("requests",new {}).GetProperty("rows")[0].GetProperty("answer").GetString()!.Contains("1 人"),"本机按客户计数");
        sql.Exec("INSERT INTO crm_list(id,name) VALUES(811,'名单甲'),(812,'名单乙')");
        sql.Exec("INSERT INTO crm_member(list,customer) VALUES(811,$p0),(812,$p0)",customerId);
        Check(A("lists",new {}).GetArrayLength()>=2 && W("snapshot",new {listId=811,account}).GetProperty("total").GetInt32()==1 &&
            W("snapshot",new {listId=812,account="B"}).GetProperty("total").GetInt32()==1 &&
            W("snapshot",new {listId=813}).GetProperty("total").GetInt32()==0,"同一会话多名单和账号筛选");
        A("message",new {threadId,op="translate",ids=new[]{aid},value="您投资多久了？"});
        Check(A("memory",new {threadId,text="How long have you been investing?"}).GetProperty("translation").GetString()=="您投资多久了？","本机译文查找");
        Reject(()=>A("message",new {threadId,op="delete",ids=new[]{attachment,aid}}),"批量删除含证据整批撤回");
        Check(A("file",new {threadId,id=attachment}).GetProperty("data").GetString()=="YQ==","验证删除回滚保留附件");
        var transfer=new {mode="通用问答",model,prompt="请做本机核对"};
        var ranges=new[] {new {sheet="客户",from=2,to=3,text="甲\n乙"},new {sheet="合计",from=1,to=1,text="2"}};
        var docs=new[] {new {name="表格.xlsx",ranges},new {name="消息.txt",ranges=new[] {new {sheet="",from=3,to=3,text="一行"}}}};
        var bundle=new {transfer.mode,model,transfer.prompt,attachments=docs};
        var check=A("preview",bundle);
        var scope=check.GetProperty("context").GetString()!;
        Check(scope.Contains("客户 · 第 2 至 3 行\n甲\n乙") && scope.Contains("合计 · 第 1 至 1 行\n2") &&
            scope.Contains("消息.txt · 第 3 至 3 行\n一行"),"跨文档选取的表、行号和原文");
        Reject(()=>A("request",new {transfer.mode,model,transfer.prompt,attachments=docs.Take(1),confirmed=true,preview=check}),"范围变更后重新预览");
        Reject(()=>A("preview",new {transfer.mode,model,transfer.prompt,attachments=Enumerable.Repeat(docs[0],11)}),"文件数量限制");
        Reject(()=>A("preview",new {transfer.mode,model,transfer.prompt,attachments=new[]{new {name="文件.exe",ranges}}}),"禁止可执行附件");
        Reject(()=>A("preview",new {transfer.mode,model,transfer.prompt,attachments=new[] {new {name="表.xlsx",
            ranges=new[] {new {sheet="过长",from=1,to=1,text=new string('a',60001)}}}}}),"分析附件字数限制");
        Reject(()=>A("preview",new {transfer.mode,model,transfer.prompt,attachments=new[] {new {name="表.xlsx",
            ranges=new[] {new {sheet="标签",from=2,to=3,text="一行"}}}}}),"选区行号与内容不符");
        A("authorize",new {account,model=true,mode="只收"});
        Reject(()=>A("preview",new {threadId,request.mode,model,request.prompt,attachments=docs}),"私聊分析禁止附带文件");
        var repeated=W("record",new {threadId,text="How long have you been investing?"}).GetProperty("id").GetInt32();
        JsonElement Translations()=>A("translations",new {threadId,customerId,messageId=repeated});
        Check(Translations().GetProperty("rows").GetArrayLength()==0,"只收模式排除助理回复");
        A("authorize",new {account,mode="手动"});
        var untranslated=Translations().GetProperty("rows")[0];
        Check(untranslated.GetProperty("suggestion").GetString()=="您投资多久了？","本机重查同方向同原文");
        var apply=new {threadId,customerId,messageId=repeated,text=untranslated.GetProperty("text").GetString(),value="请问您投资多久了？",apply=true};
        A("translations",apply);
        Reject(()=>A("translations",apply),"已写译文不可覆盖");
        A("authorize",new {account,mode="关闭"});
        Reject(()=>Translations(),"关闭后停止重查");
        var promptPreview=A("preview",transfer);
        int ticketId=A("request",new {transfer.mode,transfer.model,transfer.prompt,confirmed=true,preview=promptPreview}).GetProperty("id").GetInt32();
        var package=A("replyFile",new {id=ticketId,op="export"});
        var answerFile=JsonSerializer.Deserialize<Dictionary<string,object>>(package)!;
        answerFile["answer"]="本机答复";
        answerFile["ticket"]="不匹配";
        Reject(()=>A("replyFile",new {id=ticketId,op="import",file=answerFile}),"拒绝错配答复");
        answerFile["ticket"]=package.Text("ticket");
        A("replyFile",new {id=ticketId,op="import",file=answerFile});
        A("replyFile",new {id=ticketId,op="approve"});
        Reject(()=>A("replyFile",new {id=ticketId,op="approve"}),"答复不可重复核对");
        Check(A("defaults",new {save=true,model="my/model",language="中文"}).GetProperty("model").GetString()=="my/model","默认模型");
        Reject(()=>A("defaults",new {save=true,model="sk-example",language="中文"}),"禁止把密钥当模型名");
        var export=A("export",new {threadId}).GetProperty("rows");
        Check(export.EnumerateArray().All(x=>x.GetProperty("account").GetString()==account&&!x.TryGetProperty("data",out _))
            && export.EnumerateArray().Any(x=>x.GetProperty("filename").GetString()=="a.txt"),"导出账号隔离与媒体索引");
        sql.Exec("INSERT INTO ws_entry(customer,kind,title,day,status,currency,confirmed_minor) VALUES($p0,'入金','笔一','2026-03-01','已核实','INR',12345),($p0,'入金','笔二','2026-03-01','待核实','INR',56789)",customerId);
        var brief=A("preview",new {mode="运营分析",model="本机汇总",scope="当前客户",customerId,prompt="入金名单"}).GetProperty("context").GetString()!;
        Check(brief.Contains("示例甲") && brief.Contains("INR 123.45") && !brief.Contains("567.89"),"入金只统计已核实金额");
        var restricted=A("preview",new {mode="运营分析",model,scope="当前客户",customerId,prompt="入金名单"}).GetProperty("context").GetString()!;
        Check(!restricted.Contains("示例甲")&&!restricted.Contains(phone),"云端预览不夹带客户名单");
        var requestPlan=new {mode="自动化管理",model="本机汇总",scope="当前客户",customerId,prompt="明天安排资料回访"};
        var planId=A("request",requestPlan).GetProperty("id").GetInt32();
        JsonElement Suggest()=>A("plan",new {id=planId});
        var suggestion=Suggest();
        var proposalKey=suggestion.GetProperty("key").GetString()!;
        Check(suggestion.GetProperty("rows").GetArrayLength()==1 && suggestion.GetProperty("rows")[0].GetProperty("available").GetBoolean()
            && suggestion.GetProperty("title").GetString()!.Contains("资料") && !sql.Rows("SELECT * FROM ws_task",r=>1).Any(),"助手建议无隐式写入");
        Assistant.RequirePlan(sql,proposalKey,customerId,3);
        Reject(()=>Assistant.RequirePlan(sql,proposalKey,customerId,1),"过期客户版本");
        Reject(()=>Assistant.RequirePlan(sql,proposalKey,customerId+1,3),"不在建议范围");
        Reject(()=>A("plan",new {id=ticketId}),"普通模型答复不生成跟进计划");
        sql.Exec("INSERT INTO ws_task(customer,title,due,priority) VALUES($p0,'先核实','2020-01-01','高')",customerId);
        Reject(()=>Assistant.RequirePlan(sql,proposalKey,customerId,3),"已有待跟进任务");
        Check(!Suggest().GetProperty("rows")[0].GetProperty("available").GetBoolean(),"已有跟进直达原任务");
        var tasks=A("preview",new {mode="运营分析",model="本机汇总",prompt="逾期任务优先级"}).GetProperty("context").GetString()!;
        Check(tasks.Contains("先核实")&&tasks.Contains("逾期 1 项")&&!tasks.Contains("入金名单"),"按本机问题筛出逾期任务");
        sql.Exec("INSERT INTO ws_visit(customer,account,details) VALUES($p0,'A','合成回访备注')",customerId);
        var gaps=A("preview",new {mode="运营分析",model="本机汇总",prompt="资料缺口与回访"}).GetProperty("context").GetString()!;
        Check(gaps.Contains("待补 职业、投资年限、年龄、股民")&&gaps.Contains("合成回访备注"),"档案缺口和回访明细");
        var summary=A("preview",new {mode="运营分析",model,prompt="资料缺口与回访"}).GetProperty("context").GetString()!;
        Check(!summary.Contains("示例甲")&&!summary.Contains("合成回访备注"),"回访内容仅在本机展示");
        int other=W("start",new {customerId,account="C"}).GetProperty("threadId").GetInt32();
        W("draft",new {threadId=second,text="保留原稿"});
        var selected=new {op="forwardSelected",threadId,ids=new[]{aid+1,aid},targets=new[]{other,second},value="How long have you been investing?\n3 saal"};
        Reject(()=>A("message",selected),"批量转发不覆盖已有草稿");
        Check(W("thread",new {threadId=other}).GetProperty("draft").GetString()=="","批量转发事务回退");
        W("draft",new {threadId=second,text="",expectedDraft="保留原稿"});
        A("message",selected);
        Check(W("thread",new {threadId=other}).GetProperty("draft").GetString()==selected.value,"按原时间顺序转为草稿");
        Reject(()=>A("message",new {op="forwardSelected",threadId,ids=new[]{attachment},targets=new[]{second},value="文本"}),"附件不能伪装文字转发");
        Write(other,"来信一",false);Write(other,"来信二",false);
        var unread=W("snapshot",new {threadId=other}).GetProperty("contacts")[0];
        int last=unread.GetProperty("lastId").GetInt32();
        Check(unread.GetProperty("unreadMessages").GetInt32()==2,"未读累计");
        Reject(()=>W("read",new {threadId=other,lastId=last-1}),"旧阅读位置不确认新来信");
        W("read",new {threadId=other,lastId=last});
        Check(W("snapshot",new {threadId=other}).GetProperty("contacts")[0].GetProperty("unreadMessages").GetInt32()==0,"已读归零");
        var targetRow=Fixtures.Customer(db,new {name="示例乙",account,city="新德里",phone="+910000000001"});
        int dest=targetRow.GetProperty("threadId").GetInt32(),targetCustomer=targetRow.GetProperty("id").GetInt32();
        var received=W("record",new {threadId=dest,outgoing=false,text="来信"}).GetProperty("id").GetInt32();
        var plan=new {op="stage",threadId,target=dest,targetCustomer,lastId=received,value="手工译文"};
        Reject(()=>A("message",plan),"未读会话不加入计划");
        W("read",new {threadId=dest,lastId=received});
        Reject(()=>A("message",new {op="stage",threadId=second,target=dest,targetCustomer,lastId=received,value="跨账号"}),"计划限制同账号");
        Reject(()=>A("message",new {op="stage",threadId,target=dest,targetCustomer=customerId,lastId=received,value="错误目标"}),"客户已变不暂存");
        Reject(()=>A("message",new {plan.op,threadId,target=dest,targetCustomer,targetVersion=2,lastId=received,plan.value}),"号码等客户资料变更后停止计划");
        Reject(()=>A("message",new {plan.op,threadId,target=dest,targetCustomer,lastId=received,plan.value,file=new {filename="a.exe",data="YQ=="}}),"非法附件计划整体回退");
        var media=new {plan.op,threadId,target=dest,targetCustomer,lastId=received,file=new {filename="a.txt",data="YQ=="}};
        string DraftToken()=>W("thread",new {threadId=dest}).GetProperty("draftFile").GetProperty("token").GetString()!;
        A("message",media);
        string old=DraftToken();
        Check(A("file",new {threadId=dest,draft=true,expectedFile=old}).GetProperty("data").GetString()=="YQ==","空正文可保留附件草稿");
        Reject(()=>A("message",plan),"附件草稿不可覆盖");
        Reject(()=>A("message",new {op="forward",threadId,target=dest,value="原文"}),"附件草稿不可转发覆盖");
        Reject(()=>A("file",new {threadId,draft=true,expectedFile=old}),"跨会话读取附件草稿");
        A("file",new {threadId=dest,draft=true,expectedFile=old,remove=true});
        A("message",media);
        Reject(()=>A("file",new {threadId=dest,draft=true,expectedFile=old,remove=true}),"同名附件删除冲突");
        Check(W("record",new {threadId=dest,text="",expectedFile=old}).GetProperty("draftConflict").GetBoolean(),"同名附件写入冲突");
        var recorded=W("record",new {threadId=dest,text="",expectedFile=DraftToken()}).GetProperty("id").GetInt32();
        Check(A("file",new {threadId=dest,id=recorded}).GetProperty("data").GetString()=="YQ==" &&
            sql.Id("SELECT count(*) FROM as_draft_file")==0,"本机确认时才关联附件");
        Reject(()=>A("message",plan),"最后消息已变更");
        plan=new {plan.op,threadId,target=dest,targetCustomer,lastId=recorded,plan.value};
        A("message",plan);
        Reject(()=>A("message",plan),"已有草稿不重复写入");
        Check(W("thread",new {threadId=dest}).GetProperty("draft").GetString()==plan.value &&
            W("thread",new {threadId=dest}).GetProperty("messages").GetArrayLength()==2,"已读计划只写草稿，不生成消息");
        // The first page ends with an older arrival. The answer on page two must use the original order.
        sql.Exec("""
            WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<248)
            INSERT INTO ws_message(thread,outgoing,body,translation,stamp)
            SELECT $p0,0,'问候','','2024-01-01 09:00' FROM seq
            """,dest);
        int Turn(string time,bool outgoing,string text)=>(int)sql.Id("""
            INSERT INTO ws_message(thread,outgoing,body,translation,stamp) VALUES($p0,$p1,$p2,'',$p3) RETURNING id
            """,dest,outgoing,text,"2024-01-01 "+time);
        int q=Turn("10:00",true,"How long have you been investing?");
        int end=Turn("09:50",false,"较早来信");
        int answer=Turn("10:02",false,"3 saal");
        int quoted=Turn("10:03",true,"How old are you?");
        Turn("10:04",true,"Are you an investor?");
        Turn("10:45",false,"> How old are you?\n35");
        Turn("11:02",true,"请问，您现在是股民吗？");
        Turn("11:03",false,"不是的");
        int older=Turn("11:04",true,"您的年龄？");
        Turn("11:05",true,"投资年限是几年？");
        Turn("11:06",false,"3");
        Turn("12:01",false,"I moved to Mumbai last month.");
        Turn("12:03",true,"How old are you?");
        Turn("18:10",false,"56");
        Turn("18:11",false,"> How old are you?\n33");
        Turn("18:12",true,"Which city does your friend live in?");
        Turn("18:13",false,"Delhi");
        var first=A("analyze",new {threadId=dest});
        int after=first.GetProperty("after").GetInt32();
        Check(after==end && first.GetProperty("added").GetInt32()==0,"跨页检查点");
        Check(A("analyze",new {threadId=dest,after}).GetProperty("added").GetInt32()==5,"排除跨时段猜测、重复引用和他人资料");
        var found=A("facts",new {threadId=dest}).GetProperty("rows").EnumerateArray()
            .ToDictionary(f=>f.GetProperty("field").GetString()!);
        Check(found["years"].GetProperty("messageId").GetInt32()==answer && found["years"].GetProperty("questionId").GetInt32()==q &&
            found["age"].GetProperty("questionId").GetInt32()==quoted,"跨段原问、原答和明确引用");
        Check(found[""].GetProperty("reason").GetString()!.Contains("#"+older) &&
            found["investor"].GetProperty("suggestion").GetString()=="否","连续提问保留两问，否定仅认原文");
        void Decide(string original,string field,string value)=>A("resolve",new {id=found[original].GetProperty("id").GetInt32(),
            customerId=targetCustomer,result="accept",replace=true,version=1,field,value});
        Reject(()=>Decide("","investor","否"),"歧义不能标成非股民");
        Reject(()=>Decide("age","age","130"),"年龄范围");
        Reject(()=>Decide("years","years","未知"),"投资年限类型");
        Turn("10:01",true,"How long have you worked here?");
        Reject(()=>Decide("years","years","3 年"),"后到的历史改变证据，禁止旧建议写入");
        Check(found["city"].GetProperty("city").GetString()=="新德里" && found["city"].GetProperty("suggestion").GetString()=="Mumbai",
            "城市冲突保留原值与新值");
        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES('+910000000001','合成例子')");
        Reject(()=>Decide("city","city","Mumbai"),"采纳前复查受保护号码");
        sql.Exec("DELETE FROM crm_excluded WHERE phone='+910000000001'");
        Decide("city","city","Mumbai");
        sql.Exec("UPDATE ws_customer SET city='修改后',version=version+1 WHERE id=$p0",targetCustomer);
        Reject(()=>A("resolve",new {id=found["city"].GetProperty("id").GetInt32(),customerId=targetCustomer,result="undo",version=3}),
            "不能撤销后续人工改动");
        static void ReadOnly(Action action)
        {
            try {action();}
            catch(InvalidOperationException e) when(e.Message=="账号已停用或撤权，仅可查看历史。"){ return; }
            throw new Exception("停用账号仍可写入");
        }
        W("draft",new {threadId=second,text="",expectedDraft=selected.value});
        Maintenance.Run(db,"maintenance.account",JsonSerializer.SerializeToElement(new {code="B",role="assistant",operation="pause"}));
        ReadOnly(()=>A("message",new {threadId,op="forward",value="目标停用",target=second}));
        ReadOnly(()=>A("message",new {threadId,op="forwardSelected",ids=selected.ids,targets=new[]{second},selected.value}));
        Check(W("thread",new {threadId=second}).GetProperty("draft").GetString()=="","停用的转发目标保持空草稿");
        Maintenance.Run(db,"maintenance.account",JsonSerializer.SerializeToElement(new {code=account,role="assistant",operation="revoke",confirm=true}));
        ReadOnly(()=>A("message",new {threadId,op="star",ids=new[]{aid}}));
        ReadOnly(()=>A("message",plan));
        ReadOnly(()=>A("message",selected));
        ReadOnly(()=>A("file",new {threadId,filename="b.txt",data="YQ=="}));
        ReadOnly(()=>A("analyze",new {threadId}));
        Check(A("file",new {threadId,id=attachment}).GetProperty("data").GetString()=="YQ==" &&
            W("thread",new {threadId=dest}).GetProperty("draft").GetString()==plan.value,"撤权仍可查看原附件及已有草稿");
        var roles=new[]{"support","vip","third"};
        foreach(var role in roles)
        {
            Maintenance.Run(db,"maintenance.account",JsonSerializer.SerializeToElement(new {
                code=role,role,operation="bind",scope="all",binding=role
            }));
            int room=A("room",new {role,account=role,op="create",name="单独记录"}).GetProperty("id").GetInt32();
            A("room",new {role,account=role,op="draft",id=room,text="独立草稿"});
            A("room",new {role,account=role,op="record",id=room,text="你好",sender="发言人",outgoing=false});
            var content=A("room",new {role,account=role,id=room,query="你好"});
            Check(content.GetProperty("messages").GetArrayLength()==1 && content.GetProperty("draft").GetString()=="独立草稿","各自记录和草稿");
            Check(A("rooms",new {role}).GetProperty("rooms")[0].GetProperty("unread").GetInt32()==1,"独立未读");
            Reject(()=>A("room",new {role,account="A",id=room}),"账号跨用");
            string retained="  保留换行\n";
            A("room",new {role,account=role,id=room,op="draft",expectedDraft="独立草稿",text=retained});
            var conflict=A("room",new {role,account=role,id=room,op="record",outgoing=true,text="不写入",expectedDraft="独立草稿"});
            Check(conflict.GetProperty("draftConflict").GetBoolean() && conflict.GetProperty("draft").GetString()==retained,
                "拒绝跨窗口清空草稿");
            Check(A("room",new {role,account=role,id=room,op="draft",text="旧窗口"}).GetProperty("draftConflict").GetBoolean(),
                "拒绝跨窗口覆盖草稿");
            var saved=A("room",new {role,account=role,id=room,op="record",outgoing=true,text="核对后保存",expectedDraft=retained});
            Check(saved.GetProperty("draft").GetString()=="" && saved.GetProperty("messages").GetArrayLength()==2,
                "冲突无重复记录，确认后仅清空对应草稿");
            A("room",new {role,account=role,id=room,op="draft",text=retained});
            Maintenance.Run(db,"maintenance.account",JsonSerializer.SerializeToElement(new {
                code=role,role,operation="pause",revision=1
            }));
            ReadOnly(()=>A("room",new {role,account=role,id=room,op="draft",expectedDraft=retained,text="不覆盖"}));
            ReadOnly(()=>A("room",new {role,account=role,id=room,op="record",outgoing=true,text="不提交",expectedDraft=retained}));
            Check(A("room",new {role,account=role,id=room}).GetProperty("draft").GetString()==retained,"停用后保留原草稿");
        }
        Check(sql.Id("SELECT count(*) FROM ws_customer")==2,"三方和群聊不建档");
        const string shared="0962000077";
        foreach(var code in new[]{"X","Y"})
        {
            A("authorize",new {account=code,archive=true});
            A("import",new {account=code,phone=shared,rows,privateConfirmed=true,archived=true});
            A("authorize",new {account=code,archive=false});
        }
        int targetId=Fixtures.Customer(db,new {name="同号来源",account="X",phone=shared}).Int("id");
        var pending=A("coverage",new {kind="archive",query=shared});
        Check(pending.Int("total")==2 && pending.GetProperty("rows")[0].Text("reason").Contains("归档授权"),"归档权限关闭保留待关联历史");
        Reject(()=>A("link",new {phone=shared}),"同号多账号不混合重试");
        Reject(()=>A("link",new {phone=shared,account="X",generation=1}),"拒绝旧绑定");
        Reject(()=>A("link",new {phone=shared,account="X",customerId=targetId+1}),"拒绝错误归属");
        A("authorize",new {account="X",archive=true});
        Check(A("pending",new {phone=shared,account="X"}).Int("total")==0 &&
            A("pending",new {phone=shared,account="Y"}).Int("total")==2,"恢复授权只自动关联该助理的私聊");
        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES($p0,'测试')",shared);
        A("authorize",new {account="Y",archive=true});
        Check(A("coverage",new {account="Y"}).GetProperty("rows")[0].Text("reason").Contains("排除") &&
            A("pending",new {phone=shared,account="Y"}).Int("total")==2,"排除号码不自动关联");
        Reject(()=>A("link",new {phone=shared,account="Y"}),"禁止关联排除号码");
        sql.Exec("DELETE FROM crm_excluded WHERE phone=$p0",shared);
        Maintenance.Run(db,"maintenance.account",JsonSerializer.SerializeToElement(new {code="Y",role="assistant",operation="revoke",confirm=true}));
        Check(A("coverage",new {account="Y"}).GetProperty("rows")[0].Text("reason").Contains("撤权"),"撤权保留来源");
        Reject(()=>A("link",new {phone=shared,account="Y"}),"撤权后不转移旧账号消息");
        // A returned file is untrusted. Re-check its account, target and evidence on every transition.
        var sample=Fixtures.Customer(db,new {account="C",name="离线检查",phone="0962000078"});
        int conversation=sample.Int("threadId"),owner=sample.Int("id");
        A("authorize",new {account="C",model=true});
        var transcript=new[]{
            "您入市多少年了？","十一年了","आपकी उम्र क्या है?","३५ साल",
            "क्या आप निवेशक हैं?","नहीं","Aap kitne saal se invest kar rahe hain?","2 saal",
            "Which city do you live in and what is your job?","Mumbai",
            "आपके दोस्त की उम्र?","३०"
        };
        for(int i=0;i<transcript.Length;i++) Write(conversation,transcript[i],i%2==0);
        int lastLine=(int)sql.Id("SELECT max(id) FROM ws_message WHERE thread=$p0",conversation);
        JsonElement Step(int id,string op,object? file=null)=>A("replyFile",new {id,op,file,threadId=conversation});
        int Prepare(string mode,string prompt,int messageId=0,bool useDraft=false)
        {
            var preview=A("preview",new {threadId=conversation,customerId=owner,model,mode,prompt,messageId,useDraft});
            return A("request",new {threadId=conversation,customerId=owner,model,mode,prompt,messageId,useDraft,
                confirmed=true,preview}).Int("id");
        }
        Dictionary<string,object> Export(int id)=>JsonSerializer.Deserialize<Dictionary<string,object>>(Step(id,"export"))!;
        int review=Prepare("资料提取","核对原文证据");
        Reject(()=>Prepare("资料提取","核对原文证据"),"不重复准备同一片段");
        Reject(()=>A("replyFile",new {id=review,op="export",threadId}),"不能从另一个助理导出");
        var document=Export(review);
        var hints=Step(review,"pair",document).GetProperty("options");
        Check(hints.GetArrayLength()==4 && hints[0].Text("value")=="11 年" && hints[1].Text("value")=="35" &&
            hints[2].Text("value")=="否" && hints[3].Text("value")=="2 年","中文年限、印地语问答及同问多义保护");
        document["fields"]=new[]{new {question=3,reply=2,field="years",value="11 年"}};
        Reject(()=>Step(review,"import",document),"禁止错配提问");
        document["fields"]=new[]{new {question=1,reply=2,field="years",value="13 年"}};
        Reject(()=>Step(review,"import",document),"禁止无依据的建议值");
        document["fields"]=hints;
        document["model"]="TeamoRouter / changed";
        Reject(()=>Step(review,"import",document),"禁止替换模型名称");
        document["model"]=model;
        Step(review,"import",document);
        Reject(()=>Step(review,"import",document),"防止重复回传");
        sql.Exec("UPDATE ws_customer SET phone='0962000079' WHERE id=$p0",owner);
        Reject(()=>Step(review,"approve"),"原客户号码已变更");
        sql.Exec("UPDATE ws_customer SET phone='0962000078' WHERE id=$p0",owner);
        Step(review,"approve");
        Check(A("facts",new {threadId=conversation}).Int("total")==4 &&
            (string?)sql.Scalar("SELECT years FROM ws_customer WHERE id=$p0",owner)=="","核对后仅转入待确认列表");
        Check(A("analyze",new {threadId=conversation}).Int("added")==1,"同问多义只产生一条人工核对项，不重复添加明确证据");
        var ageRow=A("facts",new {threadId=conversation,field="age"}).GetProperty("rows")[0];
        sql.Exec("UPDATE ws_message SET body='३५' WHERE id=$p0",ageRow.Int("messageId"));
        Reject(()=>A("resolve",new {id=ageRow.Int("id"),customerId=owner,result="accept",version=1,value="35"}),"原文虽同义但已改动");
        int translation=Prepare("翻译","翻译为中文",lastLine);
        var receipt=Export(translation);
        receipt["error"]="合成失败";
        Step(translation,"import",receipt);
        Check(A("requests",new {queue=true,account="C",mode="翻译",status="处理失败"}).Int("total")==1,"离线任务按账号、状态和类型筛选");
        A("authorize",new {account="C",model=true,mode="只发"});
        Reject(()=>Step(translation,"retry"),"失败重试必须复验方向");
        A("authorize",new {account="C",model=true});
        Step(translation,"retry");
        Reject(()=>Step(translation,"import",receipt),"重试后旧文件失效");
        var again=Export(translation);
        again["answer"]="30";
        Step(translation,"import",again);
        Step(translation,"approve");
        sql.Exec("UPDATE ws_message SET translation='人工译文' WHERE id=$p0",lastLine);
        Reject(()=>Step(translation,"apply"),"已有人工译文不得覆盖");
        W("draft",new {threadId=conversation,text=" Keep\n"});
        int draftJob=Prepare("翻译","翻译为中文\nKeep",useDraft:true);
        var draftReply=Export(draftJob);
        draftReply["answer"]="保留";
        Step(draftJob,"import",draftReply);
        Step(draftJob,"approve");
        Step(draftJob,"apply");
        W("draft",new {threadId=conversation,text="新草稿",expectedDraft="保留"});
        Reject(()=>Step(draftJob,"restore"),"还原译稿不能覆盖新草稿");
        int suggestionJob=Prepare("回复建议","写一句问候",lastLine);
        var proposed=Export(suggestionJob);
        proposed["answer"]="你好";
        Step(suggestionJob,"import",proposed);
        Step(suggestionJob,"approve");
        Reject(()=>Step(suggestionJob,"apply"),"回复建议不能覆盖已有草稿");
        A("authorize",new {account="C",model=false});
        A("authorize",new {account="C",model=true});
        W("draft",new {threadId=conversation,text="",expectedDraft="新草稿"});
        Reject(()=>Step(suggestionJob,"apply"),"新授权不继承已撤销的旧答复");
        int replyJob=Prepare("回复建议","写一句问候",lastLine);
        var reply=Export(replyJob);
        reply["answer"]="你好";
        Step(replyJob,"import",reply);
        Step(replyJob,"approve");
        Step(replyJob,"apply");
        Check(W("thread",new {threadId=conversation}).Text("draft")=="你好" &&
            sql.Id("SELECT count(*) FROM ws_message WHERE thread=$p0",conversation)==transcript.Length,"只填空白草稿，不发送");

        int local=Fixtures.Customer(db,new {account="C",name="本机同秒问答",phone="0962000079"}).Int("threadId");
        W("record",new {threadId=local,outgoing=true,text="How old are you?"});
        W("record",new {threadId=local,outgoing=false,text="35"});
        sql.Exec("UPDATE ws_message SET stamp='2026-02-01 10:00:00' WHERE thread=$p0",local);
        Check(A("analyze",new {threadId=local}).Int("added")==1,"本机顺序录入的同秒问答可定位");

        const string sequencePhone="0962000080";
        var sequence=Fixtures.Customer(db,new {account="C",name="补收顺序检查",phone=sequencePhone});
        int ordered=sequence.Int("threadId");
        int Arrive(string key,string time,bool outgoing,string body)
        {
            Assistant.Receive(sql,"C",sequencePhone,key,"2026-02-01 "+time,outgoing,body);
            return (int)sql.Id("SELECT message FROM as_pending WHERE account='C' AND phone=$p0 AND external=$p1",sequencePhone,key);
        }
        int lateQuestion=Arrive("2","10:01:20",true,"How long have you been investing?");
        Arrive("1","10:01:10",false,"3 saal");
        Check(sql.Id("SELECT last_message FROM ws_thread WHERE id=$p0",ordered)==lateQuestion,"秒级补收不倒退会话最新消息");
        Arrive("3","10:02:00",true,"你入市多久了？");
        Arrive("4","10:02:00",false,"三年");
        Arrive("5","10:03",true,"您几岁？");
        Arrive("6","10:03:45",false,"32");
        Check(A("analyze",new {threadId=ordered}).Int("added")==0,"先答后问、同秒和同分钟不同精度不可推定先后");
        int earlyAnswer=Arrive("8","10:04:36",false,"35");
        int earlyQuestion=Arrive("7","10:04:21",true,"How old are you?");
        Check(A("analyze",new {threadId=ordered}).Int("added")==1,"补收早到的原问可按秒定位回答");
        var match=A("facts",new {threadId=ordered}).GetProperty("rows")[0];
        Check(match.Int("questionId")==earlyQuestion && match.Int("messageId")==earlyAnswer &&
            match.Text("asked").EndsWith("10:04:21") && match.Text("time").EndsWith("10:04:36"),"提问编号虽大于答复编号仍保留真实先后和方向");
        var oneAnswer=A("preview",new {threadId=ordered,messageId=earlyAnswer,mode="资料提取",prompt="查找原问",model});
        Check(oneAnswer.Int("count")==2 && oneAnswer.Text("context").Contains("跨段提问"),"所选答复带回另段原问");
        Arrive("9","10:04:36",false,"36");
        Reject(()=>A("resolve",new {id=match.Int("id"),customerId=sequence.Int("id"),version=1,result="accept",value="35"}),
            "补收到同秒其他答复后停止采用旧建议");

        Assistant.Receive(sql,"C",sequencePhone,"ahead","2099-02-01 10:00:00",false,"设备时间较晚");
        int ahead=W("thread",new {threadId=ordered}).Int("lastId");
        W("draft",new {threadId=ordered,text="已回复"});
        int earlier=W("record",new {threadId=ordered,outgoing=true,text="已回复",expectedDraft="已回复"}).Int("id");
        var localReply=W("thread",new {threadId=ordered});
        Check(localReply.Int("lastId")==ahead && localReply.Text("draft")=="","设备时间偏快时本机回复不改变最新来信");
        sql.Exec("UPDATE ws_thread SET last_message=$p1 WHERE id=$p0",ordered,earlier);
        sql.Exec(Workspace.RebuildRecency);
        Check(sql.Id("SELECT message FROM ws_recency WHERE thread=$p0",ordered)==ahead,"重建时恢复实际最后消息");

        int multilingual=Fixtures.Customer(db,new {account="C",name="混合语言",phone="0962000081"}).Int("threadId");
        (string field,string question,string answer,string value)[] translations=[
            ("years","How long have you been investing?","३ saal","3 年"),
            ("age","Aapki umar kitni hai?","３５","35"),
            ("city","आप कहाँ रहती हैं?","मुंबई","Mumbai"),
            ("job","आपका पेशा क्या है?","工程师","工程师"),
            ("investor","请问您是股民吗？","不是","否"),
            ("age","¿Cuántos años tienes?","29 años","29"),
            ("years","Há quantos anos você investe?","4 anos","4 年"),
            ("city","Where do you live?","> Where do you live?\nPune","Pune")
        ];
        foreach(var (field,question,replyText,_) in translations)
        {
            Write(multilingual,question,true);
            Write(multilingual,replyText,false);
            Check(Assistant.ExplicitPair(field,question,replyText),"明确问答 "+question);
        }
        Write(multilingual,"Your age",true);
        Write(multilingual,"Your job?",true);
        Write(multilingual,"Doctor",false);
        A("analyze",new {threadId=multilingual});
        var matches=A("facts",new {threadId=multilingual}).GetProperty("rows").EnumerateArray().ToArray();
        Check(matches.Length==translations.Length+1 && matches.Single(m=>m.Text("answer")=="Doctor").Text("field")=="",
            "连续提问即使首问没有问号也需人工核对");
        foreach(var (field,question,replyText,value) in translations)
            Check(matches.Any(m=>m.Text("field")==field && m.Text("question")==question && m.Text("answer")==replyText &&
                m.Text("suggestion")==value),"混合语言保留问答依据 "+question);
        Check(!Assistant.ExplicitPair("years","How long have you worked in investments?","3 saal") &&
            !Assistant.ExplicitPair("age","Your age?","121") &&
            !Assistant.ExplicitPair("investor","Are you an investor?","Maybe") &&
            !Assistant.ExplicitPair("city","Which city?","> Your job?\nDelhi") &&
            !Assistant.ExplicitPair("city","Which city and what is your job?","Delhi") &&
            !Assistant.ExplicitPair("city","Which city?", "Maybe Mumbai") &&
            !Assistant.ExplicitPair("city","你住在哪里？","北京或上海") &&
            !Assistant.ExplicitPair("job","आपका पेशा क्या है?","वह शिक्षक है") &&
            !Assistant.ExplicitPair("job","您的职业是什么？","暂未填写") &&
            !Assistant.ExplicitPair("job","What is your job?","My brother is a doctor") &&
            !Assistant.ExplicitPair("job","What do you do?","Teacher +12025550100"),
            "工作时长、含糊问答、无效年龄、错引、第三人和联系方式不能自动采用");
        const string customerPhone="0962000082";
        int active=Fixtures.Customer(db,new {account="甲",name="分类",phone=customerPhone,group="旧来源"}).Int("id");
        W("start",new {customerId=active,account="乙"});
        int Chats(string category,string account="")=>W("snapshot",new {category,account,query=customerPhone}).Int("total");
        Check(Chats("未进群")==2 && Chats("进群")==0,"不能把来源名称当做入群记录");
        sql.Exec("""
            INSERT INTO ws_entry(customer,kind,title,day,status,confirmed_minor) VALUES
            ($p0,'报名','测试','2026-01-01','已取消',NULL),
            ($p0,'开户','测试','2026-01-01','办理中',NULL),
            ($p0,'入金','测试','2026-01-01','待核实',NULL),
            ($p0,'跟票','测试','2026-01-01','跟进中',NULL)
            """,active);
        Check(Chats("报名")==0 && Chats("开户")==0 && Chats("入金")==0 && Chats("跟票")==2,
            "未核实、已取消和办理中的业务不计入转化分类");
        sql.Exec("""
            UPDATE ws_entry SET status='待确认' WHERE kind='报名' AND customer=$p0;
            UPDATE ws_entry SET status='已开户' WHERE kind='开户' AND customer=$p0;
            UPDATE ws_entry SET status='已核实',confirmed_minor=100 WHERE kind='入金' AND customer=$p0;
            UPDATE ws_entry SET removed=1 WHERE kind='跟票' AND customer=$p0;
            """,active);
        Check(Chats("报名")==2 && Chats("开户","甲")==1 && Chats("入金")==2 && Chats("跟票")==0,
            "同一主档的各助理共享有效业务分类，按账号独立筛选");
        const string digits="12025550190",international="+"+digits;
        A("authorize",new {account="甲",archive=true});
        var plain=Fixtures.Customer(db,new {account="甲",name="本地号码",phone=digits});
        JsonElement Incoming(string number,string key)=>A("import",new {account="甲",phone=number,privateConfirmed=true,
            rows=new[]{Line(key,"来信","测试")},archived=true});
        Check(Incoming("+1 (202) 555-0190","1").Int("pending")==1,"未匹配的国际号码不能挂在本地号码下");
        var overseas=Fixtures.Customer(db,new {account="甲",name="国际号码",phone=international});
        int Owner(string number)=>A("coverage",new {account="甲",query=number}).GetProperty("rows")
            .EnumerateArray().Single(row=>row.Text("phone")==number).Int("customerId");
        Check(Incoming(digits,"1").Int("linked")==1 && Owner(digits)==plain.Int("id") &&
            Owner(international)==overseas.Int("id"),"有无加号的原号码分别关联，外部消息号互不影响");
        W("save",new {id=overseas.Int("id"),version=1,account="甲",name="原持有人",phone="+12025550191"});
        Fixtures.Customer(db,new {account="甲",name="新持有人",phone=international});
        Check(Incoming(international,"2").Int("pending")==1 && Owner(international)==overseas.Int("id"),
            "换号后保留原会话，不把来信分给新持有人");
        const string peer="+12025550192",external="wa:true_12025550192@c.us_OUT";
        foreach(string seat in new[]{"甲","乙"})
        {
            A("authorize",new {account=seat,archive=true});
            Assistant.ReceiveDevice(sql,seat,peer,external,"2026-02-01 10:00",new(external,"同号回执",true,1,1),false);
        }
        int Update(string seat,int status)=>Workspace.UpdateAck(sql,seat,peer,external,status);
        Check(Update("甲",3)==1 && Update("甲",3)==0 && Update("甲",-1)==0 &&
            Update("乙",2)==1 && Update("乙",0)==0 && Update("丙",4)==0,"同号同编号按助理单独推进回执");
        string Receipt(string seat)=>A("pending",new {account=seat,phone=peer,all=true}).GetProperty("rows")[0].Text("delivery");
        Check(Receipt("甲")=="已读" && Receipt("乙")=="已送达","待关联回执不串助理");
        Fixtures.Customer(db,new {account="甲",phone=peer,name="同号多助理"});
        Check(sql.Id("SELECT count(*) FROM wa_pending_ack")==0 && sql.Id("SELECT count(*) FROM wa_delivery WHERE peer=$p0",peer)==2 &&
            Update("甲",1)==0 && Update("乙",4)==1 && Receipt("甲")=="已读" && Receipt("乙")=="已播放",
            "关联后回执转移到原会话，后续回执不能倒退");
        Console.WriteLine("私聊归档、消息、补档和助手权限检查通过。");
    }
}
