using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static class BusinessChecks
{
    public static void Run(SqliteConnection db)
    {
        var sql = new ModuleDb(db);
        JsonElement Run(string action, object args) =>
            JsonSerializer.SerializeToElement(Business.Run(db,"business."+action,JsonSerializer.SerializeToElement(args)));
        void Reject(string action, object args)
        {
            try { Run(action,args); }
            catch(Exception ex) when(ex is InvalidOperationException or ArgumentException) { return; }
            throw new Exception($"业务校验未生效 {action}");
        }
        void Check(bool ok, string detail)
        {
            if (!ok) throw new Exception("业务检查失败 · "+detail);
        }
        string day = DateTime.Now.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture);
        Check(Run("entries",new {}).Int("total")==0,"空库");
        int Customer(string name,string phone) => (int)sql.Id("""
            INSERT INTO ws_customer(name,phone,city,job,years,group_name,created_day)
            VALUES($p0,$p1,'','','','',$p2) RETURNING id
            """,name,phone,day);
        int customer = Customer("本地示例","100001"), other=Customer("本地示例","100002");
        var reg = new {customer,kind="报名",title="说明会",day};
        int id=Run("save",reg).Int("id");
        Reject("save",reg);
        Reject("remove",new {id,version=1});
        Reject("save",new {id,version=1,customer,kind="报名",title="说明会",day,status="已确认"});
        Run("save",new {id,version=1,customer,kind="报名",title="说明会",day,status="已确认",returned=day});
        Reject("save",new {id,version=1,customer,kind="报名",title="说明会",day,status="已取消",reason="改期"});
        Run("save",new {id,version=2,customer,kind="报名",title="说明会",day,status="已取消",reason="改期"});
        Run("remove",new {id,version=3});
        Check(Run("entries",new {removed=1}).Int("total")==1,"移出");
        Check(Run("entries",new {id,includeRemoved=true}).Int("total")==1,"已移出原单深链");
        Run("remove",new {id,version=4,restore=true});
        Reject("save",new {customer,kind="开户",title="模拟",day,documents="待补"});
        int related=Run("save",new {customer,kind="开户",title="模拟",day,documents="待补",missing="资料"}).Int("id");
        var currency="CNY";
        var opening=(string)sql.Scalar("SELECT json_extract(details,'$.reference') FROM ws_entry WHERE id=$p0",related)!;
        object Legacy(string phone,string openingReference)=>new {phone,kind="入金",day,amount="12.03",currency,openingReference};
        object[] incoming=[Legacy("100001",opening),Legacy("100002",opening),Legacy("100001",related.ToString()),
            new {phone="100001",kind="入金",day,amount="4",currency,related},
            new {phone="100001",kind="入金",day,amount="5",currency,related,openingReference="未导入"},
            new {phone="100001",kind="入金",day,amount="2",currency,transferIssue="号码冲突"}];
        foreach(var size in new[]{incoming.Length,251})
        {
            var imported=Run("preview",new {rows=incoming.Concat(Enumerable.Repeat(incoming[2],size-incoming.Length))});
            var ok=imported.GetProperty("rows")[0];
            Check(imported.Int("count")==1 && imported.GetProperty("issues").GetArrayLength()==size-1 &&
                ok.Int("amount_minor")==1203 && JsonSerializer.Deserialize<Dictionary<string,string>>(ok.Text("details"))!["related"]==related.ToString(),
                "旧开户按业务编号与客户精确匹配，不推断本机编号");
        }
        Reject("save",new {customer=other,kind="入金",day,amount=10,currency,related});
        Reject("save",new {customer,kind="入金",day,amount="10.999",currency});
        Reject("save",new {customer,kind="入金",day,amount="10.000000000000000000000000000001",currency});
        Reject("save",new {customer,kind="入金",day,amount="1000000000000.01",currency});
        var maximum=Run("preview",new {rows=new[]{new {phone="100001",kind="入金",day,amount="999999999999.99",currency}}});
        Check(maximum.GetProperty("rows")[0].GetProperty("amount_minor").GetInt64()==99999999999999L,"金额上限保留精确分值");
        Reject("save",new {customer,kind="入金",day,amount=10,currency,status="已核实",confirmed=10});
        Reject("save",new {customer,kind="入金",day,amount=10,currency,status="已核实",confirmed=9,external="DEMO-01"});
        Run("save",new {customer,kind="入金",day,amount=10,currency,related,status="已核实",confirmed="9.05",reason="手续费",external="DEMO-01"});
        Reject("save",new {customer=other,kind="入金",day,amount=1,currency,external="DEMO-01"});
        Run("save",new {customer,kind="入金",day,amount=20,currency});
        Run("save",new {customer,kind="入金",day,amount=10,currency="USD",voucher="凭证",confirmed=10,status="已核实"});
        var totals=Run("entries",new {kind="入金",from=day,to=day}).GetProperty("totals");
        Check(totals.GetArrayLength()==2 && totals[0].Int("amount")==905,"仅核实分币汇总");

        string Link()=>Run("entries",new {kind="入金",q="DEMO-01",export=true}).GetProperty("rows")[0].Text("openingReference");
        Check(Link()==opening,"入金导出带开户业务编号");
        sql.Exec("UPDATE ws_entry SET details=json_remove(details,'$.reference') WHERE id=$p0",related);
        string fallback=Run("entries",new {kind="开户",export=true}).GetProperty("rows")[0].Text("openingKey");
        Check(fallback.Length>32 && fallback==Link(),"旧库无业务编号的开户与入金共用来源编号");
        foreach(int size in new[]{1,251})
        {
            var res=Run("preview",new {rows=Enumerable.Repeat(new {phone="100001",kind="入金",day,
                amount="7.99",currency,related=999,openingReference=fallback},size)});
            Check(res.Int("count")==1 && JsonSerializer.Deserialize<Dictionary<string,string>>(
                res.GetProperty("rows")[0].Text("details"))!["related"]==related.ToString(),"跨库只按开户业务编号关联");
        }
        sql.Exec("UPDATE ws_entry SET details=json_set(details,'$.reference',$p1) WHERE id=$p0",related,opening);
        foreach(string list in new[]{"entries","tasks","proofs","visits"})
        {
            string revision=Run(list,new {export=true,limit=1}).Text("revision");
            var nextPage=new {export=true,limit=1,offset=1,revision};
            Check(revision!="" && Run(list,nextPage).Text("revision")==revision,"未修改资料可继续导出 "+list);
            sql.Exec("INSERT INTO crm_history(customer,verb,detail) VALUES($p0,'核对','导出期间写入')",customer);
            Reject(list,nextPage);
        }

        int ticket=Run("save",new {customer,kind="跟票",title="产品",quantity=2,unit="份",day}).Int("id");
        Reject("save",new {id=ticket,version=1,customer,kind="跟票",title="产品",quantity=4,unit="份",day});
        Run("save",new {id=ticket,version=1,customer,kind="跟票",title="产品",quantity=4,unit="份",day,reason="更正"});
        var row=new {kind="跟票",phone="100002",title="不同产品",direction="买入",day};
        object[] rows=[row,row,new {kind="跟票",name="本地示例",title="名称重复",day},new {kind="跟票",phone="9",title="无客户",day}];
        var preview=Run("preview",new {rows});
        Check(preview.Int("count")==1&&preview.GetProperty("issues").GetArrayLength()==3,"批量去重和匹配");
        string signature=preview.Text("signature");
        Reject("apply",new {rows,signature="过期"});
        int batch=Run("apply",new {rows,signature}).Int("batch");
        Reject("apply",new {rows,signature});
        Run("undo",new {batch});
        Check(Run("entries",new {customer=other}).Int("total")==0,"撤销导入");
        var edits=new[] {new {id=ticket,version=2,customer,kind="跟票",title="产品",quantity=4,unit="份",day,direction="卖出"}};
        signature=Run("preview",new {rows=edits,editing=true}).Text("signature");
        batch=Run("apply",new {rows=edits,editing=true,signature}).Int("batch");
        Check(Run("entries",new {direction="卖出"}).Int("total")==1,"批量更新");
        Run("undo",new {batch});
        Check(Run("entries",new {direction="卖出"}).Int("total")==0,"撤销批量更新");
        signature=Run("preview",new {rows}).Text("signature");
        batch=Run("apply",new {rows,signature}).Int("batch");
        int entry=Run("entries",new {customer=other}).GetProperty("rows")[0].Int("id");
        Run("save",new {customer=other,id=entry,version=1,kind="跟票",title="后续更新",day});
        Reject("undo",new {batch});

        int task=Run("task",new {customer,entry=ticket,title="本单任务",due=day}).Int("id");
        Reject("task",new {customer=other,entry=ticket,title="本单任务"});
        int manual=Run("task",new {title="人工任务"}).Int("id");
        Check(Run("tasks",new {period="今日"}).Int("total")==1,"今日任务");
        Check(Run("tasks",new {period="未安排"}).Int("total")==1,"未安排任务");
        Reject("postpone",new {due=day,rows=new[]{new {id=manual,version=1},new{id=task,version=2}}});
        Run("postpone",new {due=day,rows=new[]{new {id=manual,version=1},new{id=task,version=1}}});
        Run("act",new {id=manual,version=2,action="忽略"});
        Reject("act",new {id=task,version=2,action="完成"});
        Reject("act",new {id=task,version=2,action="完成",result="处理",next="再次跟进"});
        Check(Run("visits",new {customer}).Int("total")==0,"任务回访原子性");
        sql.Exec("INSERT INTO ws_account(code) VALUES('QA')");
        Run("act",new {id=task,version=2,action="完成",result="收到资料",next="再次跟进",nextDay=day,account="QA"});
        var tasks=Run("tasks",new {entry=ticket});
        Check(tasks.Int("total")==2 && tasks.GetProperty("progress").Int("total")==2&&tasks.GetProperty("progress").Int("done")==1,"完成率及下一任务");
        Check(Run("visits",new {q="QA"}).Int("total")==1,"助理回访");
        int TodayVisits() => JsonSerializer.SerializeToElement(Desk.Run(db,"desk.alerts",JsonSerializer.SerializeToElement(new {})))
            .GetProperty("visits").EnumerateArray().Where(v=>v.Text("day")==day).Sum(v=>v.Int("count"));
        var visits=TodayVisits();
        sql.Exec("UPDATE ws_customer SET archived=1 WHERE id=$p0",customer);
        Check(TodayVisits()==visits-1 && TodayVisits()==Run("visits",new {from=day,to=day}).Int("total"),
            "封存客户的回访同时从总览与明细移除");
        sql.Exec("UPDATE ws_customer SET archived=0 WHERE id=$p0",customer);
        Check(TodayVisits()==visits,"恢复客户后回访重新计入总览");
        sql.Exec("INSERT INTO ws_account(code) VALUES('QA3')");
        sql.Exec("""
            INSERT INTO maintenance_account(code,role,enabled,scope,binding,generation,transport,revision,stamp)
            VALUES('QA3','third',1,'all','测试',1,'device',1,'')
            """);
        Reject("visit",new {customer,third=true,account="QA",result="角色错误"});
        Run("visit",new {customer,third=true,account="QA3",result="登记三方回访"});
        Check(Run("visits",new {role="third"}).Int("total")==1,"三方回访");
        sql.Exec("UPDATE maintenance_account SET enabled=0 WHERE code='QA3'");
        Reject("visit",new {customer,third=true,account="QA3",result="停用"});
        Check(Run("visits",new {role="third"}).GetProperty("rows")[0].Int("can_chat")==0,"停用后只读");
        Reject("visit",new {customer,result="未来时间",stamp="9999-12-31 01:00:00"});
        Run("visit",new {customer,result="往期",stamp="2010-01-03 10:20:30"});
        Check(Run("visits",new {from="2010-01-03",to="2010-01-03"}).Int("total")==1,"导入历史回访日期");
        Run("act",new {id=task,version=3,action="重开"});
        Check(Run("history",new {task}).GetProperty("rows").GetArrayLength()>=4,"任务历史");
        int thread=(int)sql.Id("INSERT INTO ws_thread(customer,account) VALUES($p0,'QA') RETURNING id",customer);
        int message=(int)sql.Id("INSERT INTO ws_message(thread,outgoing,body,translation,stamp) VALUES($p0,0,'示例自述','',$p1) RETURNING id",thread,day);
        int cleared=(int)sql.Id("INSERT INTO ws_message(thread,outgoing,body,translation,stamp) VALUES($p0,0,'已清理','',$p1) RETURNING id",thread,day);
        sql.Exec("INSERT INTO maintenance_cleared(message,stamp) VALUES($p0,$p1)",cleared,day);
        Reject("proof",new {customer,message=cleared,kind="跟票"});
        Check(Run("messages",new {customer}).GetProperty("rows")[0].Int("id")==message,"证据候选");
        Reject("proof",new {customer=other,message,kind="跟票"});
        Run("proof",new {customer,message,kind="跟票"});
        Reject("proof",new {customer,message,kind="跟票"});
        int proof=Run("proofs",new {customer,status="待核实"}).GetProperty("rows")[0].Int("id");
        int before=Run("entries",new {}).Int("total");
        Reject("save",new {customer=other,kind="跟票",day,title="验证",proof});
        Check(before==Run("entries",new {}).Int("total"),"客户自述不自动入账");
        Run("save",new {customer,kind="跟票",day,title="验证",proof});
        Check(Run("proofs",new {status="已登记"}).Int("total")==1,"确认自述");
        var confirmed=Run("proofs",new {status="已登记"}).GetProperty("rows")[0];
        Check(Run("history",new {entry=confirmed.Int("entry")}).GetProperty("proofs")[0].Int("thread")==thread,"原单追溯证据");
        Run("stage",new {id=customer,version=1,phase="持续跟进"});
        Reject("stage",new {id=customer,version=1,phase="意向明确"});
        Check(Run("people",new {phase="持续跟进"}).Int("total")==1,"版本保护和阶段筛选");
        foreach (var due in new[] {"2010-01-01",day,"9999-12-31",""})
            Run("task",new {customer=other,title="到期筛选",due});
        Check(Run("tasks",new {customer=other,period="已到期",status="待跟进"}).Int("total")==2,"已到期仅含逾期和今日");
        CheckImport(db,1001);

        // An explicit customer selection is required, including for customers with
        // the same name. Existing registrations and financial records are immutable.
        int fresh=Customer("本地示例","100003"),blocked=Customer("本地示例","100004");
        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES('100004','排除示例')");
        int moved=Customer("已移出","100005");
        int removed=Run("save",new {customer=moved,kind="报名",title="已移出说明会",day,status="已取消",reason="测试"}).Int("id");
        Run("remove",new {id=removed,version=1});
        var selection=new[]{new {id=customer,version=2},new {id=other,version=1},new {id=fresh,version=1},
            new {id=blocked,version=1},new {id=moved,version=1}};
        const string kind="报名", title="本机批量报名";
        var inspect=Run("registrationPreview",new {kind,selection,inspect=true});
        Check(inspect.Int("count")==2&&inspect.Int("unchanged")==3&&inspect.Int("existing")==2&&inspect.Text("token")=="",
            "区分已有、已移出、排除及待新增");
        Check(inspect.GetProperty("rows")[4].Flag("removed")&&inspect.GetProperty("rows")[3].Flag("excluded"),
            "未变原因");
        Reject("registrationPreview",new {kind,title,day,selection=new[]{selection[1],selection[1]}});
        Reject("registrationPreview",new {kind,title,day,selection=new[]{new {name="本地示例"}}});
        Reject("registrationPreview",new {kind,title,day,selection=new[]{new {id=fresh,version=2}}});
        Reject("registrationPreview",new {kind="入金",title,day,selection});
        Reject("registrationPreview",new {kind,title,day,selection,amount=1});
        Reject("registrationPreview",new {kind,title,day,selection,status="已确认",returned=day});
        Reject("registrationPreview",new {kind,title,day,selection,tags="报名"});
        Reject("registrationPreview",new {kind,title,day,selection,message});
        Reject("registrationApply",new {kind,title,day,selection,confirm=true});
        string Preview()=>Run("registrationPreview",new {kind,title,day,selection}).Text("token");
        object Apply(string token)=>new {kind,title,day,selection,confirm=true,token};
        string token=Preview();
        Reject("registrationApply",new {kind,title,day,selection,token});
        Run("registrationDiscard",new {token});
        Reject("registrationApply",Apply(token));
        token=Preview();
        Reject("registrationApply",new {kind,title="其他说明会",day,selection,token,confirm=true});
        token=Preview();
        Reject("registrationApply",new {kind,title,day,selection=selection.Skip(1),token,confirm=true});
        token=Preview();
        sql.Exec("DELETE FROM crm_excluded WHERE phone='100004'");
        Reject("registrationApply",Apply(token));
        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES('100004','排除示例')");
        token=Preview();
        Run("stage",new {id=fresh,version=1,phase="意向明确"});
        Reject("registrationApply",Apply(token));
        selection[2]=new {id=fresh,version=2};
        token=Preview();
        Run("save",new {id,version=5,customer,kind,title="原单调整",day,status="已确认",returned=day});
        Reject("registrationApply",Apply(token));
        Check(Run("entries",new {kind,q=title}).Int("total")==0,"取消、表单篡改及客户或原单变更均不能写入");

        token=Preview();
        batch=Run("registrationApply",Apply(token)).Int("batch");
        var added=Run("entries",new {kind,batch});
        var signups=added.GetProperty("rows").EnumerateArray().ToArray();
        Check(added.Int("total")==2&&added.Int("confirmed")==0&&
            signups.All(r=>r.Text("status")=="待确认"&&r.GetProperty("amount_minor").ValueKind==JsonValueKind.Null)&&
            signups.Select(r=>r.Int("customer")).Order().SequenceEqual(new[]{other,fresh})&&
            signups.Select(r=>JsonSerializer.Deserialize<JsonElement>(r.Text("details")).Text("reference")).Distinct().Count()==2,
            "每个客户独立待确认原单，无金额，编号独立");
        Check(Preview()==""&&Run("entries",new {kind}).Int("confirmed")==1,"无变更不发确认凭据");
        Check(Run("entries",new {kind="入金",from=day,to=day}).GetProperty("totals").GetRawText()==totals.GetRawText(),
            "批量报名不影响金额");
        Check(Run("undo",new {batch}).Int("count")==2,"仅撤销本批新增");
        Reject("registrationApply",Apply(token));
        Check(Run("entries",new {kind}).GetProperty("rows")[0].Text("title")=="原单调整"&&
            Run("entries",new {kind,removed=1}).Int("total")==1,"撤销保留已有及已移出原单");
        batch=Run("registrationApply",Apply(Preview())).Int("batch");
        entry=Run("entries",new {kind,batch,customer=fresh}).GetProperty("rows")[0].Int("id");
        Reject("task",new {customer=other,entry,title="跨客户任务"});
        Run("task",new {customer=fresh,entry,title="催回表"});
        Reject("undo",new {batch});
        Check(Run("entries",new {kind,batch}).Int("total")==2&&Run("tasks",new {entry}).Int("total")==1,
            "本单已关联任务，禁止部分撤销");

        int first=Customer("同名跟进","100006"),second=Customer("同名跟进","100007");
        string tomorrow=DateTime.Today.AddDays(1).ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture);
        JsonElement AssistantCall(string action,object args)=>JsonSerializer.SerializeToElement(
            Assistant.Run(db,"assistant."+action,JsonSerializer.SerializeToElement(args)));
        int request=AssistantCall("request",new {mode="自动化管理",model="本机汇总",scope="全部在档",prompt="安排回访"}).Int("id");
        string key="assistant:"+request;
        var recipients=new[]{new {id=first,version=1},new {id=second,version=1}};
        object Plan(string token="",bool confirm=false,int take=2,string owner="跟进负责人")=>new {
            key,selection=recipients.Take(take),title="本机确认回访",due=day,owner,priority="高",confirm,token
        };
        int afterRequest=Run("tasks",new {}).Int("total");
        Check(Run("tasks",new {customer=first}).Int("total")==0,"助手提议不自动创建");
        Reject("planPreview",new {key="assistant:999999",selection=recipients,title="伪造提议"});
        Reject("planPreview",new {key,selection=new[]{recipients[0],recipients[0]},title="重复勾选"});
        Reject("planPreview",new {key,selection=new[]{new {id=customer,version=2}},title="已有待办"});
        Reject("task",new {customer=first,title="伪造来源",source="助手建议 · "+key});
        string Proposal(int take=2)=>Run("planPreview",Plan(take:take)).Text("token");
        token=Proposal();
        Reject("planApply",Plan(token));
        Run("planDiscard",new {token});
        Reject("planApply",Plan(token,true));
        token=Proposal();
        Reject("planApply",Plan(token,true,owner:"已更换"));
        Check(Run("tasks",new {}).Int("total")==afterRequest,"取消、篡改及预览不产生任务");

        string stale=Proposal();
        token=Proposal(1);
        var created=Run("planApply",Plan(token,true,1));
        int initialTask=created.GetProperty("taskIds")[0].GetInt32();
        Reject("planApply",Plan(token,true,1));
        Reject("planApply",Plan(stale,true));
        Check(Run("tasks",new {customer=second}).Int("total")==0,"同一建议部分先提交，过期计划整批拒绝");
        var rest=Run("planApply",Plan(Proposal(),true));
        var taskIds=rest.GetProperty("taskIds");
        Check(rest.Int("count")==1&&rest.Int("unchanged")==1&&
            Run("tasks",new {taskIds,owner="跟进负责人",priority="高"}).Int("total")==2,"同名客户分批执行和防重复");
        Reject("postpone",new {due=tomorrow,rows=new[]{new {id=initialTask,version=1},new {id=taskIds[1].GetInt32(),version=2}}});
        Check(Run("tasks",new {taskIds,period="今日"}).Int("total")==2,"改期失败整批回退");
        Reject("act",new {id=initialTask,version=1,action="回访改期",result="同日",reschedule=day});
        Reject("act",new {id=initialTask,version=1,action="回访改期",result="",reschedule=tomorrow});
        Reject("act",new {id=initialTask,version=1,customer=second,action="回访改期",result="身份变化",reschedule=tomorrow});
        var move=new {id=initialTask,version=1,action="回访改期",result="已约明日",reschedule=tomorrow};
        Run("act",move);
        Reject("act",move);
        Check(Run("visits",new {customer=first}).Int("total")==1&&
            Run("tasks",new {id=initialTask,status="待跟进",period="七天内"}).GetProperty("rows")[0].Text("lastVisit")=="已约明日",
            "回访改期原任务和结果一次写入");
        Run("act",new {id=initialTask,version=2,action="完成",result="已确认"});
        Check(Proposal()==""&&Run("tasks",new {taskIds}).Int("total")==2&&
            AssistantCall("plan",new {id=request}).GetProperty("rows").EnumerateArray().Count(r=>r.Flag("created"))==2,
            "已完成的建议任务重试不重复，助手可回查");
        key="manual:"+Guid.NewGuid().ToString("N");
        Check(Run("planPreview",Plan()).Int("count")==1,"人工批量安排保留已有同日独立待办");
        token=Proposal();
        Run("stage",new {id=first,version=1,phase="持续跟进"});
        Reject("planApply",Plan(token,true));
        Check(Run("tasks",new {}).Int("total")==afterRequest+2,"客户版本变动不写入");
    }

    public static void CheckImport(SqliteConnection db,int size=100000)
    {
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var sql=new ModuleDb(db);
        var phone="00998877";
        int owner=(int)sql.Id("""
            INSERT INTO ws_customer(name,phone,city,job,years,group_name,created_day)
            VALUES('批次测试',$p0,'','','','','2026-01-01') RETURNING id
            """,phone);
        string token="";
        for(int offset=0;offset<size;offset+=1000)
        {
            var rows=Enumerable.Range(offset,Math.Min(size-offset,1000)).Select(i=>new {
                phone,kind="跟票",day="2026-01-01",title="同日产品"+i,reference="业务测试-"+i
            });
            var response=Customers.Run(db,"customers.stage",JsonSerializer.SerializeToElement(new {offset,token,rows}));
            token=JsonSerializer.SerializeToElement(response).Text("token");
        }
        JsonElement Call(string action,object args)=>JsonSerializer.SerializeToElement(
            Business.Run(db,"business."+action,JsonSerializer.SerializeToElement(args)));
        var preview=Call("preview",new {token});
        if(preview.Int("count")!=size||preview.GetProperty("rows").GetArrayLength()!=100)
            throw new Exception("台账分片预览异常");
        string signature=preview.Text("signature");
        var ms=timer.ElapsedMilliseconds;
        int batch=Call("apply",new {token,signature}).Int("batch");
        if(sql.Id("SELECT count(*) FROM ws_entry WHERE customer=$p0",owner)!=size)
            throw new Exception("台账跨页写入异常");
        var duplicate=Call("preview",new {rows=new[]{new {
            phone,kind="跟票",day="2026-01-02",title="不覆盖原单",reference="业务测试-"+(size-1)
        }}});
        if(duplicate.Int("count")!=0||!duplicate.GetProperty("issues")[0].Text("reason").Contains("编号"))
            throw new Exception("未保留已有业务编号");
        var elapsed=timer.ElapsedMilliseconds;
        if(Call("undo",new {batch}).Int("count")!=size||sql.Id("SELECT count(*) FROM ws_entry WHERE customer=$p0",owner)!=0)
            throw new Exception("台账整批撤销异常");
        Customers.Run(db,"customers.discard",JsonSerializer.SerializeToElement(new {token}));
        Console.WriteLine($"台账 {size} 条 · 分片预览 {ms} ms · 写入与查重 {elapsed-ms} ms · 撤销 {timer.ElapsedMilliseconds-elapsed} ms");
    }
}
