using System;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static class WorkspaceChecks
{
    public static void Run(SqliteConnection db)
    {
        int count = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new Exception("工作区回归失败 · " + label);
            count++;
        }
        void Reject(Action work, string label)
        {
            try { work(); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                count++;
                return;
            }
            throw new Exception("意外接受操作 · " + label);
        }

        static JsonElement CallOn(SqliteConnection db, string name, object args) =>
            JsonSerializer.SerializeToElement(Workspace.Run(db,"workspace."+name,JsonSerializer.SerializeToElement(args)));
        JsonElement Call(string name, object args) => CallOn(db,name,args);
        JsonElement Snapshot() => Call("snapshot",new {});
        JsonElement Contact(int threadId) => Call("snapshot",new {threadId}).GetProperty("contacts")[0];
        JsonElement Thread(int threadId) => Call("thread",new {threadId});
        static int N(JsonElement x, string field) => x.GetProperty(field).GetInt32();
        static string? S(JsonElement x, string field) => x.GetProperty(field).GetString();

        var empty = Snapshot();
        Check(N(empty,"total")==0 && N(empty,"groupCount")==0 && N(empty,"pendingCount")==0, "空库");
        Check(empty.GetProperty("trend").GetArrayLength()==15 && empty.GetProperty("trend").EnumerateArray()
            .All(x=>N(x,"created")==0 && N(x,"enriched")==0), "空库趋势补零");
        Reject(()=>Call("save",new {name="  "}), "空白姓名");
        Reject(()=>Call("save",new {name="测试",phone="+91usd"}), "无效号码");

        const string name = "林女士", phone = "0960003321", group = "独立合成群";
        var saved = Fixtures.Customer(db,new {name,phone,group,account="A",city="新德里"});
        int id = N(saved,"id"), a = N(saved,"threadId");
        Check(S(Contact(a),"phone")==phone && Contact(a).GetProperty("avatar").ValueKind==JsonValueKind.Null,
            "保留前导零，正式库不使用演示头像");
        Reject(()=>Call("save",new {name,phone="096-000-3321"}), "重复客户");
        int b = N(Call("save",new {id,version=1,name,phone,group,account="B",city="新德里"}),"threadId");
        var snapshot = Snapshot();
        Check(a!=b && N(snapshot,"total")==2 && N(snapshot,"customerCount")==1 && N(snapshot,"groupCount")==0,
            "两个助理共享主档，客户来源群名不能计作监控群");
        Check(N(snapshot.GetProperty("trend")[14],"created")==1, "按实际新增计数");
        Reject(()=>Call("save",new {id,name,phone,version=1}), "旧版本不能覆盖资料");
        Call("draft",new {threadId=a,text="A 草稿\n"});
        Call("draft",new {threadId=b,text="B 草稿"});
        Check(S(Thread(a),"draft")=="A 草稿\n" && S(Thread(b),"draft")=="B 草稿", "草稿隔离");
        Assistant.Run(db,"assistant.authorize",JsonSerializer.SerializeToElement(new{account="A",block=true}));
        foreach(string text in new[]{"回复","〇","𠮷","豈"})
            Reject(()=>Call("record",new {threadId=a,text,expectedDraft="A 草稿\n",outgoing=true}),"跨窗口中文拦截");
        Check(Thread(a).GetProperty("messages").GetArrayLength()==0&&S(Thread(a),"draft")=="A 草稿\n","拦截保留原草稿");
        Assistant.Run(db,"assistant.authorize",JsonSerializer.SerializeToElement(new{account="A",block=false}));
        var phones=new[]{phone,phone,"+12025550188"};
        foreach(var (account,expected) in new[]{("A",a),("B",b)}){
            var cards=Call("cards",new {account,phones});
            Check(cards.GetArrayLength()==1 && N(cards[0],"customerId")==id &&
                N(cards[0],"threadId")==expected && S(cards[0],"account")==account,"名片按助理核对，保留规范号码");
        }
        Reject(()=>Call("cards",new {account="",phones}),"专用账号不能核对名片");
        Reject(()=>Call("cards",new {account="A",phones=new[]{""}}),"空号不能匹配");
        Reject(()=>Call("cards",new {account="A",phones=Enumerable.Repeat(phone,10001)}),"名片数量限制");
        Check(N(Snapshot(),"total")==2 && N(Snapshot(),"customerCount")==1,"核对名片不建客户和会话");
        JsonElement Directory(object args)=>Call("directory",args);
        var book=Directory(new{account="B",query="096-000 3321",shared=true});
        var linked=book.GetProperty("rows")[0];
        Check(N(book,"total")==1 && N(linked,"accounts")==2 && N(linked,"threadId")==b &&
            S(linked,"text")=="" && linked.Flag("hasDraft"),"通讯录按号码和助理查找，同客分列不传草稿正文");
        Check(N(Directory(new{view="drafts",query="B 草稿",account="A"}),"total")==0 &&
            N(Directory(new{view="drafts",query="B 草稿"}),"total")==1,"跨会话检索待处理草稿");
        Reject(()=>Directory(new{view="new"}),"新会话需要指定助理");
        Reject(()=>Directory(new{view="messages",from="2025-01-01",to="2024-01-01"}),"检查消息搜索日期");
        Reject(()=>Call("start",new{customerId=id,account="C",version=1}),"已有档案变化后重新选人");
        Check(!Contact(a).TryGetProperty("draft",out _) && Contact(a).GetProperty("hasDraft").GetBoolean(),
            "快照不传草稿正文");
        Reject(()=>Call("thread",new {threadId=9999}), "不存在会话");
        Reject(()=>Call("record",new {threadId=b,text=" "}), "空消息");
        const string original = "A 草稿\n", changed = "第二窗口的草稿\n ";
        Call("draft",new {threadId=a,text=changed,expectedDraft=original});
        var stale = new {threadId=a,text="旧窗口的草稿",expectedDraft=original};
        Check(S(Call("draft",stale),"draft")==changed && Call("record",stale).Flag("draftConflict") &&
              S(Thread(a),"draft")==changed && Thread(a).GetProperty("messages").GetArrayLength()==0,
            "过期草稿不能覆盖其他窗口，更不能在记下回复时清空新草稿");
        Check(Call("draft",new {threadId=a,text=""}).Flag("draftConflict"), "未读过现有草稿不能清空");
        int ask = N(Call("record",new {threadId=a,text="Where are you?",outgoing=true,expectedDraft=changed}),"id");
        Check(Call("record",new {threadId=a,text="Where are you?",expectedDraft=changed}).Flag("draftConflict") &&
              Thread(a).GetProperty("messages").GetArrayLength()==1, "同一份已提交草稿不会重复记入");
        int answer = N(Call("record",new {threadId=b,text="Mumbai",outgoing=false}),"id");
        Check(S(Thread(a),"draft")=="" && S(Thread(b),"draft")=="B 草稿", "本地回复清空本会话草稿，来信保留");
        void SetAccount(string operation,int revision) => Maintenance.Run(db,"maintenance.account",
            JsonSerializer.SerializeToElement(new {operation,revision,code="B",role="assistant"}));
        SetAccount("pause",0);
        Check(Directory(new{account="B"}).GetProperty("rows")[0].Flag("readOnly"),"已停用助理的通讯录仅查看");
        Check(Thread(b).Flag("readOnly") && !Thread(a).Flag("readOnly"), "仅停用的席位只读");
        var staleWindow=new {threadId=b,expectedDraft="B 草稿",text="窗口仍打开"};
        Reject(()=>Call("draft",staleWindow),"停用后不覆盖原草稿");
        Reject(()=>Call("record",staleWindow),"停用后不记录回复");
        Reject(()=>Call("record",new {threadId=b,text="新消息",outgoing=false}),"停用后不记录来信");
        SetAccount("resume",1);
        Check(!Thread(b).Flag("readOnly") && S(Thread(b),"draft")=="B 草稿" &&
            Thread(b).GetProperty("messages").GetArrayLength()==1,"重新启用后仍保留草稿和原消息");
        Check(N(Call("snapshot",new {unreadOnly=true}),"total")==1 && N(Snapshot(),"unreadCount")==1, "未读会话");
        Call("read",new {threadId=b});
        Check(N(Snapshot(),"unreadCount")==0, "本地已读");
        Reject(()=>Call("suggest",new {threadId=a,messageId=answer,field="city",suggestion="孟买"}), "证据禁止跨助理");
        Reject(()=>Call("suggest",new {threadId=a,messageId=ask,field="city",suggestion="孟买"}), "发件不能作为客户来信");
        Reject(()=>Call("suggest",new {threadId=b,messageId=answer,field="name",suggestion="改名"}), "核对字段白名单");
        var proposed = new {threadId=b,messageId=answer,field="city",suggestion="孟买"};
        int reviewId = N(Call("suggest",proposed),"reviewId");
        Reject(()=>Call("suggest",proposed), "同一会话一次核对一项");
        Check(N(Call("snapshot",new {pending=true,group}),"total")==1 && S(Contact(b),"city")=="新德里",
            "加入待核对不直接写客户资料");
        Check(Thread(b).GetProperty("evidence").GetArrayLength()==1, "另一会话提问不进入证据");
        JsonElement Decide(int threadId,int version,string result) => Call("decide",new {threadId,reviewId,version,result});
        Reject(()=>Decide(a,2,"accept"), "不可从其它助理提交");
        Reject(()=>Decide(b,1,"accept"), "拒绝过期核对");
        Decide(b,2,"keep");
        Check(S(Contact(b),"result")=="keep" && S(Contact(a),"city")=="新德里", "保留原值");
        Decide(b,3,"undo");
        Check(N(Snapshot(),"pendingCount")==1, "撤销保留后回队列");
        Decide(b,4,"accept");
        Check(S(Contact(a),"city")=="孟买" && N(Snapshot(),"pendingCount")==0 &&
            Contact(b).GetProperty("canUndo").GetBoolean(), "确认后共享主档更新");
        Check(N(Snapshot().GetProperty("trend")[14],"enriched")==1,"只计实际确认变更，保留原值不算补档");
        Decide(b,5,"undo");
        Check(S(Contact(a),"city")=="新德里", "可恢复审核前旧值");
        Decide(b,6,"accept");
        Call("save",new {id,name,phone,version=7,account="A",group,city="班加罗尔"});
        Reject(()=>Decide(b,8,"undo"), "撤销不能覆盖之后的人工更新");
        Check(S(Contact(b),"city")=="班加罗尔" && !Contact(b).GetProperty("canUndo").GetBoolean(), "并发修改保护");
        for (int i=0; i<101; i++) Call("record",new {threadId=b,text="本地记录 "+i,outgoing=true,expectedDraft=i==0?"B 草稿":""});
        var latest = Thread(b);
        Check(latest.GetProperty("messages").GetArrayLength()==100 && latest.GetProperty("hasMore").GetBoolean(),
            "限制消息页面长度");
        var older = Call("thread",new {threadId=b,before=N(latest.GetProperty("messages")[0],"id")});
        Check(older.GetProperty("messages").GetArrayLength()==2 && N(older.GetProperty("messages")[0],"id")==answer &&
            N(latest.GetProperty("evidence")[0],"id")==answer, "旧页与首页证据定位一致");
        var hit=Directory(new{view="messages",query="mumbai"}).GetProperty("rows")[0];
        var context=Call("thread",new{threadId=b,anchor=answer}).GetProperty("messages");
        Check(N(hit,"messageId")==answer && N(hit,"threadId")==b && N(context[0],"id")==answer &&
            context.GetArrayLength()==51 && N(context[1],"id")==answer+1,"跨页定位历史消息与后文");
        Reject(()=>Call("thread",new{threadId=a,anchor=answer}),"不可跨助理定位原文");
        Check(N(Directory(new{view="messages",query="本地记录",offset=40}),"total")==101 &&
            Directory(new{view="messages",query="本地记录",offset=80}).GetProperty("rows").GetArrayLength()==21,
            "跨会话消息搜索分页");
        Fixtures.Customer(db,new {account="A",name="无号码甲"});
        Fixtures.Customer(db,new {account="A",name="无号码乙"});
        Check(N(Call("snapshot",new {query="无号码",offset=1,limit=1}),"total")==2, "空号不误合并，查找可翻页");
        Reject(()=>Workspace.Seed(db), "不向已有资料库混入示例");

        using var demo = DesktopSession.Connect(":memory:", "", true);
        Workspace.Seed(demo);
        Groups.Seed(demo);
        var example = CallOn(demo,"snapshot",new {});
        Check(N(example,"total")==N(example,"customerCount") && N(example,"pendingCount")==3 && N(example,"groupCount")==36,
            "体验数据独立");
        var fixtures=new ModuleDb(demo);
        foreach(var row in example.GetProperty("trend").EnumerateArray())
        {
            var date=S(row,"day");
            Check(N(row,"created")==fixtures.Id("SELECT count(*) FROM ws_customer WHERE created_day=$p0",date) &&
                N(row,"enriched")==fixtures.Id("SELECT count(*) FROM ws_activity WHERE category='enriched' AND substr(stamp,1,10)=$p0",date),
                "趋势逐日对应客户与补档原记录");
        }
        var first = example.GetProperty("contacts")[0];
        Check(S(first,"account")=="B" && S(first,"city")=="新德里" && S(first,"suggestion")=="孟买",
            "体验库按原型展示证据");
        var demoThread = CallOn(demo,"thread",new {threadId=N(first,"threadId")});
        Check(demoThread.GetProperty("evidence").GetArrayLength()==2 && N(example.GetProperty("trend")[14],"created")==7,
            "体验库原始问答和趋势");
        Check(N(Snapshot(),"customerCount")==3 && N(Snapshot(),"groupCount")==0, "真实库总览不受模拟数据影响");
        Reject(()=>Call("summary",new {threadId=a,customerId=id+1}),"拒绝查看已转移会话的客户摘要");
        Reject(()=>Call("draft",new {threadId=a,customerId=id+1,text="旧客户草稿"}),"客户已改变不写入旧草稿");
        Reject(()=>Call("record",new {threadId=b,customerId=id,account="A",text="另一账号的回复"}),"账号不符不写回复");
        var sql=new ModuleDb(db);
        sql.Exec("""
            UPDATE crm_profile SET owner='本机负责人' WHERE customer=$p0;
            INSERT INTO ws_task(customer,title,status,due) VALUES
                ($p0,'最近待办','待跟进','2026-06-10'),($p0,'已完成项','已完成','2026-05-10'),
                ($p0,'后续待办','待跟进','2026-07-01'),($p0,'未排期','待跟进','');
            INSERT INTO ws_entry(customer,kind,title,day,status,removed) VALUES
                ($p0,'开户','已登记的业务','2026-05-01','待确认',0),($p0,'报名','已删除业务','2026-06-01','已取消',1);
            INSERT INTO ws_group(generation,name,external_id,alias,channel,watched,notify,policy,updated)
                VALUES(0,'已核对群','test-group','','',1,1,'','2026-06-01');
            INSERT INTO ws_member(group_id,identity,name,phone,role,customer,active,stamp,kind)
                VALUES(last_insert_rowid(),'','',$p1,'member',$p0,1,'2026-06-06 09:00:00','join');
            """,id,phone);
        JsonElement Summary(int threadId) => Call("summary",new {threadId,customerId=id});
        var profile=Summary(a);
        Check(S(profile.GetProperty("task"),"title")=="最近待办" && S(profile.GetProperty("entry"),"title")=="已登记的业务"
              && S(profile.GetProperty("group"),"name")=="已核对群" && S(profile.GetProperty("profile"),"owner")=="本机负责人",
            "只显示匹配客户的有效业务、最近待办、群关系和主档摘要");
        Check(profile.GetRawText()==Summary(b).GetRawText(),"同一客户的不同助理只共享客户摘要");
        Check(N(Directory(new{view="new",account="B"}),"total")==2,"列出尚未与此助理建立会话的档案");
        string operation=Guid.NewGuid().ToString("N");
        var write=new{threadId=a,text="保存返回丢失",outgoing=false,operation};
        var before=N(Directory(new{view="messages",account="A"}),"total");
        var savedMessage=Call("record",write);
        var retry=Call("record",write);
        Check(retry.Flag("repeated")&&N(savedMessage,"id")==N(retry,"id")&&
            N(Directory(new{view="messages",account="A"}),"total")==before+1,"本窗口丢失成功回复后重试不重复落账");
        Reject(()=>Call("record",new{threadId=b,text=write.text,outgoing=false,operation}),"重试标识不能转到另一会话");
        Reject(()=>Call("record",new{threadId=a,text="不同内容",outgoing=false,operation}),"重试不得更换原文");
        Call("draft",new{threadId=a,text="已确认稿"});
        var outgoing=new{threadId=a,text="已确认稿",expectedDraft="已确认稿",operation=Guid.NewGuid().ToString("N")};
        Call("record",outgoing);
        Call("draft",new{threadId=a,text="另一窗口的新稿"});
        Check(S(Call("record",outgoing),"draft")=="另一窗口的新稿"&&S(Thread(a),"draft")=="另一窗口的新稿",
            "已提交重试时返回原结果并保留其他窗口现有草稿");
        string recoveryKey=Guid.NewGuid().ToString("N");
        JsonElement Copy(string op="list",string text="副本乙")=>Call("recovery",new{threadId=a,customerId=id,account="A",recoveryKey,op,text});
        Check(Call("draft",new{threadId=a,customerId=id,account="A",text="副本甲",recoveryKey}).Flag("draftConflict")&&
            S(Copy().GetProperty("rows")[0],"text")=="副本甲","首次冲突同一事务保留未提交文字");
        Copy("save");
        Check(N(Copy(),"total")==1&&S(Copy().GetProperty("rows")[0],"text")=="副本乙"&&
            N(Directory(new{view="copies",query="副本乙"}),"total")==1,"最后编辑保留在同一份副本");
        Reject(()=>Copy("restore"),"不可直接覆盖已有草稿");
        Reject(()=>Copy("discard","副本甲"),"副本改变后不可按旧内容清除");
        Reject(()=>Call("recovery",new{threadId=b,customerId=id,account="B",recoveryKey,op="discard",text="副本乙"}),"跨助理拒绝删除副本");
        Check(S(Thread(a),"draft")=="另一窗口的新稿"&&N(Copy(),"total")==1,"拒绝后共享稿和冲突稿均保留");
        var mergedInto=N(Fixtures.Customer(db,new{name="合并后",account="B"}),"id");
        sql.Exec("UPDATE ws_thread SET customer=$p1 WHERE id=$p0",a,mergedInto);
        Reject(()=>Copy("restore"),"原会话被合并后不能恢复副本");
        Check(N(Directory(new{view="copies"}),"total")==0,"合并到新客户的会话不可见原副本");
        sql.Exec("UPDATE ws_thread SET customer=$p1 WHERE id=$p0",a,id);
        Call("draft",new{threadId=a,text="",expectedDraft="另一窗口的新稿"});
        sql.Exec("INSERT INTO as_draft_file(thread,filename,attachment,token) VALUES($p0,'file.txt',X'01','f')",a);
        Reject(()=>Copy("restore"),"不能覆盖仅有附件的草稿");
        sql.Exec("DELETE FROM as_draft_file WHERE thread=$p0",a);
        Copy("restore");
        Check(S(Thread(a),"draft")=="副本乙"&&N(Copy(),"total")==0,"恢复到空白草稿并删除原副本");
        var revoked=new{threadId=b,customerId=id,account="B",recoveryKey,text="受保护",op="discard"};
        Call("draft",new{threadId=b,text="正式稿"});
        Call("draft",revoked);
        SetAccount("pause",2);
        Reject(()=>Call("recovery",revoked),"停用后不可清除副本");
        SetAccount("resume",3);
        Check(N(Call("recovery",new{threadId=b,customerId=id,account="B"}),"total")==1,"复用原授权可继续找回");
        Maintenance.Run(db,"maintenance.account",JsonSerializer.SerializeToElement(
            new {operation="revoke",revision=4,code="B",role="assistant",confirm=true}));
        Reject(()=>Call("recovery",revoked),"撤权后不可删除副本");
        Reject(()=>Call("cards",new {account="B",phones}),"撤权后不可核对名片");
        Check(N(Directory(new{view="copies"}),"total")==0,"撤权后跨会话搜索排除副本");
        sql.Exec("UPDATE crm_profile SET avatar_data='data:image/png;base64,YQ==' WHERE customer=$p0",id);
        Check(Contact(a).Flag("hasPhoto")&&!Contact(a).GetRawText().Contains("data:image")&&
            S(Call("portrait",new{customerId=id,threadId=a,account="A",version=8}),"photo")=="data:image/png;base64,YQ==",
            "快照只标记是否有头像，读取原图按会话身份核验");
        Reject(()=>Call("portrait",new{customerId=id,threadId=a,account="B",version=8}),"拒绝跨助理读取头像");
        Reject(()=>Call("portrait",new{customerId=id,threadId=a,account="A",version=7}),"拒绝取回旧版头像");
        sql.Exec("INSERT INTO maintenance_cleared(message,stamp) VALUES($p0,'2026-01-01')",N(savedMessage,"id"));
        Check(N(Directory(new{view="messages",query=write.text}),"total")==0,"不检索清理记录");
        Reject(()=>Call("thread",new{threadId=a,anchor=N(savedMessage,"id")}),"拒绝定位已清理消息");
        sql.Exec("UPDATE ws_customer SET phone='0960000000' WHERE id=$p0",id);
        Check(Summary(a).GetProperty("group").ValueKind==JsonValueKind.Null,"换号不展示旧号码的群关系");
        Console.WriteLine($"Workspace · {count} checks passed");
    }
}
