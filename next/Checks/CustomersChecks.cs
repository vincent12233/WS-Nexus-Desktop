using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static class CustomersChecks
{
    public static void Run(SqliteConnection db)
    {
        var sql = new ModuleDb(db);
        int count=0;
        JsonElement Call(string action,object args) =>
            JsonSerializer.SerializeToElement(Customers.Run(db,"customers."+action,JsonSerializer.SerializeToElement(args)));
        void Check(bool value,string test)
        {
            if(!value) throw new Exception("客户中心 · "+test);
            ++count;
        }
        void Reject(Action work,string test)
        {
            try { work(); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { ++count;return; }
            throw new Exception("客户中心意外接受 · "+test);
        }
        static int N(JsonElement r,string field="id") => r.GetProperty(field).GetInt32();
        static string S(JsonElement r,string field) => r.GetProperty(field).GetString()!;
        int Total(object filters) => N(Call("list",filters),"total");
        JsonElement Detail(int id) => Call("detail",new {id});
        JsonElement Row(int id) => Detail(id).GetProperty("row");
        int Version(int id) => N(Row(id),"version");
        Check(Total(new {})==0,"空名单");
        int id=N(Call("save",new {name="测试客户一",phone="+12 025-550101",hot=true,vip=true,
            channel="社群",assistant="B",phase="持续跟进",vip_code="001",investor="是",age="30"}));
        Check(S(Row(id),"raw_phone")=="+12 025-550101" && S(Row(id),"phone")=="+12025550101","原始号码和规范号码");
        Check(N(Call("save",new {name="重复",phone="+12025550101"}),"duplicate")==id,"同号定位");
        Check(Call("options",new {}).GetProperty("channel")[0].GetString()=="社群","复用档案中的选项");
        Call("option",new {field="channel",previous="社群",value="公开课"});
        Check(Call("options",new {}).GetProperty("channel")[0].GetString()=="公开课" && S(Row(id),"channel")=="社群",
            "字典改名不覆盖原始来源");
        Call("option",new {field="channel",previous="公开课"});
        Check(!Call("options",new {}).TryGetProperty("channel",out _),"移除常用选项");
        Reject(()=>Call("option",new {field="phone",value="12345"}),"仅允许维护字典字段");
        Check(Total(new {section="热聊",vip="是",assistant="B",channel="社群",phase="持续跟进",investor="是"})==1,"标签共存与组合筛选");
        Check(Total(new {section="VIP",member="是"})==0,"未入群");
        Check(Total(new {section="热聊",q="测试客户",offset=1})==1,"搜索总量独立于分页");
        Check(Call("list",new {groupBy="city"}).GetProperty("groups")[0].GetProperty("label").GetString()=="未登记","空值分组");
        var list=N(Call("category",new {name="一组"}));
        var selected=new[]{new {id,version=Version(id)}};
        Reject(()=>Call("list",new {selection=Array.Empty<int>()}),"空勾选不得扩大为全部");
        Reject(()=>Call("list",new {selection=selected.Concat(selected)}),"重复勾选");
        Reject(()=>Call("list",new {selection=selected,section="封存"}),"在档与封存不可互串");
        Reject(()=>Call("category",new {list,op="add",selection=selected,expectedName="其他名单"}),"防止名单已切换");
        Check(Total(new {selection=selected,section="热聊",export=true})==1,"按当前分类校验原勾选");
        Call("category",new {list,op="add",ids=new[]{id}});
        Check(Total(new {list})==1,"自定义名单");
        Call("category",new {list,name="二组"});
        Call("category",new {list,op="delete"});
        Check(Total(new {list})==0 && Total(new {})==1,"删除名单不删除客户");
        Call("view",new {name="搜索",kind="filters",value="{}"});
        Check(Call("views",new {kind="filters"}).GetArrayLength()==1,"保存视图");
        Call("save",new {id,version=1,job="教师",note="保留人工值"});
        Reject(()=>Call("list",new {selection=selected,export=true}),"过期勾选禁止复制及导出");
        Reject(()=>Call("save",new {id,version=1,job="覆盖"}),"过期资料保护");
        var input=new object[]{
            new {name="第二位",phone="0999888777",due="2027-01-01",vip=true,vip_code="001"},
            new {name="覆盖",phone="+12025550101",job="覆盖",city="孟买"},
            new {name="重复",phone="0999888777"},
            new {name="异常",phone="123"},
            new {name="业务",kind="入金",phone="0123456789"}};
        var preview=Call("preview",new {rows=input});
        Check(preview.GetProperty("rows").EnumerateArray().Select(x=>S(x,"status")).SequenceEqual(["新增","补齐","重复","异常","待分类"]),"逐行预览");
        var revision=S(preview,"revision");
        Reject(()=>Call("apply",new {rows=input,revision="stale"}),"必须复验");
        var batch=N(Call("apply",new {rows=input,revision}),"batch");
        var repeated=Call("audit",new {tab="重复号码",batch}).GetProperty("rows");
        Check(repeated.GetArrayLength()==1 && S(repeated[0],"name")=="第二位" && N(repeated[0],"customer")>0,
            "批次内重复号码按写入当时的客户归属留存");
        Check(Total(new {due="是"})==1 && Total(new {section="异常"})==2,"首跟进与重复 VIP");
        int second=N(Call("list",new {due="是"}).GetProperty("rows")[0]);
        var both=new[]{new {id=second,version=Version(second)},new {id,version=Version(id)}};
        var selectedPage=Call("list",new {selection=both,sort="phone",asc=true,limit=1,export=true});
        var secondPage=Call("list",new {selection=both,sort="phone",asc=true,limit=1,offset=1,export=true});
        Check(N(selectedPage,"total")==2&&N(selectedPage.GetProperty("rows")[0])==id&&
            N(secondPage.GetProperty("rows")[0])==second,"勾选名单按显示排序跨页读取");
        list=N(Call("category",new {name="勾选复验"}));
        var stale=new[]{both[0],selected[0]};
        Reject(()=>Call("list",new {selection=stale,limit=1,export=true}),"首屏之外也校验版本");
        Reject(()=>Call("category",new {op="add",list,selection=stale}),"名单写入防止部分成功");
        Check(Total(new {list})==0,"版本失效不写名单");
        Check(N(Call("category",new {op="add",list,selection=both}),"count")==2,"勾选客户加入名单");
        Check(N(Call("category",new {op="remove",list,selection=both}),"count")==2,"勾选客户移出名单");
        Call("category",new {op="delete",list});
        Check(Detail(id).GetProperty("related").GetArrayLength()==1,"重复 VIP 并列核对");
        Check(S(Row(id),"city")=="孟买" && S(Row(id),"job")=="教师" && S(Row(id),"name")=="测试客户一","只补空白");
        Check(N(Call("audit",new {tab="待复核"}),"total")==2 && N(Call("audit",new {tab="明细",batch}),"total")==2,"异常和批次历史");
        Call("undo",new {batch});
        Check(S(Row(id),"city")=="" && Total(new {})==1 && Total(new {section="封存"})==1,"导入撤销");
        Reject(()=>Call("undo",new {batch}),"不可重复撤销");
        var rows=new[]{new {id,version=Version(id),assistant="C",hot=false}};
        revision=S(Call("preview",new {bulk=true,rows}),"revision");
        batch=N(Call("apply",new {rows,bulk=true,revision}),"batch");
        Check(Total(new {assistant="C",hot="否"})==1,"批量修改");
        Call("save",new {id,version=Version(id),city="上海"});
        Reject(()=>Call("undo",new {batch}),"后改保护");
        sql.Exec("INSERT INTO ws_task(customer,title) VALUES($p0,'跟进客户')",id);
        sql.Exec("INSERT INTO ws_entry(customer,kind,title,day,status,currency,confirmed_minor) VALUES($p0,'入金','测试',date('now','localtime'),'已核实','INR',1500)",id);
        Check(Total(new {weekly="是"})==1,"本周入金下钻");
        Check(Total(new {section="入金"})==1 && N(Call("list",new {}).GetProperty("money")[0],"amount")==1500,"按业务和币种统计");
        Call("archive",new {id,version=Version(id),reason="已停用"});
        Check(Total(new {})==0 && Total(new {section="入金"})==0,"封存隐藏");
        Call("archive",new {id,version=Version(id),restore=true});
        Check(Total(new {section="入金"})==1,"恢复关联业务");
        Call("archive",new {id,version=Version(id),reason="双档核对"});
        int target=N(Call("save",new {name="保留档",phone="+12025550101"}));
        Reject(()=>Call("archive",new {id,version=Version(id),restore=true}),"同号冲突不能直接恢复");
        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES('+12025550101','排除')");
        Reject(()=>Call("mergePreview",new {source=id}),"排除号码不能合并");
        sql.Exec("DELETE FROM crm_excluded");
        sql.Exec("""
            INSERT INTO ws_account(code) VALUES('A');
            INSERT INTO ws_thread(customer,account) VALUES($p0,'A'),($p1,'A');
            """,id,target);
        Reject(()=>Call("mergePreview",new {source=id}),"同账号双会话冲突");
        sql.Exec("DELETE FROM ws_thread WHERE customer=$p0",target);
        sql.Exec("""
            INSERT INTO as_pending(account,phone,external,stamp,outgoing,body,archived)
            VALUES('A','+12025550101','待核对','2026-01-01',0,'未关联的原文',0)
            """);
        var pending=Detail(target);
        Check(N(pending,"unlinked")==1 && pending.GetProperty("threads").GetArrayLength()==0 &&
            !pending.GetRawText().Contains("未关联的原文"),"身份待核对的私聊只显示数量");
        sql.Exec("DELETE FROM as_pending WHERE external='待核对'");
        sql.Exec("INSERT INTO as_draft_file SELECT id,'测试附件',X'01','a' FROM ws_thread WHERE customer=$p0",id);
        Reject(()=>Call("mergePreview",new {source=id}),"禁止跨档移动附件草稿");
        sql.Exec("DELETE FROM as_draft_file");
        sql.Exec("""
            INSERT INTO ws_entry(customer,kind,title,day,status) VALUES($p0,'报名','一','2025-01-01','待确认'),($p1,'报名','二','2025-02-01','待确认');
            """,id,target);
        Reject(()=>Call("mergePreview",new {source=id}),"保留唯一报名记录");
        sql.Exec("DELETE FROM ws_entry WHERE customer=$p0",target);
        sql.Exec("""
            INSERT INTO ws_group(generation,name,external_id,alias,channel,watched,notify,policy,updated)
            VALUES(0,'示例群','demo','','',1,1,'unknown','2025-01-01');
            INSERT INTO ws_member(group_id,identity,name,phone,role,customer,active,stamp,kind)
            VALUES(1,'合成用户','客户一','+12025550101','成员',$p0,1,'2025-01-01','baseline');
            """,id);
        Registry.Run(db,"registry.save",JsonSerializer.SerializeToElement(new {row=new {phone="+12025550101",device="合成设备"}}));
        string RegistryState() => JsonSerializer.Serialize(Registry.Run(db,"registry.list",JsonSerializer.SerializeToElement(new {})));
        string independent=RegistryState();
        var before=S(Call("mergePreview",new {source=id}),"revision");
        Call("save",new {id=target,version=Version(target),channel="门店"});
        Reject(()=>Call("merge",new {source=id,revision=before}),"预览后发生修改");
        int Merge()
        {
            var version=S(Call("mergePreview",new {source=id}),"revision");
            return N(Call("merge",new {source=id,revision=version}),"batch");
        }
        batch=Merge();
        Check(Detail(target).GetProperty("tasks").GetArrayLength()==1 && S(Row(target),"city")=="上海","合并关联和空白字段");
        Check(Detail(target).GetProperty("threads").GetArrayLength()==1 && Detail(target).GetProperty("groups").GetArrayLength()==1,
            "会话与群关系归属");
        Check(sql.Id("SELECT customer FROM ws_first_member")==target && RegistryState()==independent,"首次群关系随主档移动，独立号码不变");
        Call("undo",new {batch});
        Check(Detail(id).GetProperty("tasks").GetArrayLength()==1 && S(Row(target),"city")=="","撤销合并");
        Check(sql.Id("SELECT customer FROM ws_first_member")==id && RegistryState()==independent,"撤销后群关系和独立台账");
        batch=Merge();
        sql.Exec("UPDATE ws_task SET status='已完成' WHERE customer=$p0",target);
        Reject(()=>Call("undo",new {batch}),"保护后续业务修改");
        Check(sql.Id("SELECT count(*) FROM pragma_foreign_key_check")==0,"关联完整性");
        Call("save",new {id=target,version=Version(target),locked=true});
        Check(S(Call("preview",new {rows=new[]{new {phone="+12025550101",page="网页"}}}).GetProperty("rows")[0],"status")=="异常",
            "导入尊重手工锁定");
        int other=N(Call("save",new {name="另一位会员",phone="0991111999",vip=true,vip_code="VIP-02",group_code="渠道组992"}));
        int owner=N(Call("save",new {name="确认归属",phone="0991111000",vip=true,vip_code="VIP-02"}));
        Check(Total(new {q="渠道组992"})==1 && Total(new {q="合成设备"})==0,"群编号检索和手机号台账隔离");
        var vip=S(Call("vipPreview",new {id=owner,version=1}),"revision");
        Call("save",new {id=other,version=1,note="有新内容"});
        Reject(()=>Call("vipResolve",new {id=owner,version=1,revision=vip}),"会员状态复验");
        vip=S(Call("vipPreview",new {id=owner,version=1}),"revision");
        batch=N(Call("vipResolve",new {id=owner,version=1,revision=vip}),"batch");
        Check(S(Row(owner),"vip_code")=="VIP-02" && S(Row(other),"vip_code")=="" && N(Row(other),"vip")==1,
            "清除重复编号不移除会员标签");
        Call("undo",new {batch});
        Check(S(Row(other),"vip_code")=="VIP-02","撤销编号归属");
        Call("archive",new {id=other,version=Version(other),reason="测试封存"});
        Call("request",new {id=other,version=Version(other),action="申请",reason="测试复核"});
        Reject(()=>Call("request",new {id=other,version=Version(other),action="确认",confirm="0"}),"拒绝错误编号");
        Call("request",new {id=other,version=Version(other),action="确认",confirm=other.ToString()});
        Check(N(Row(other),"archived")==1 && S(Detail(other).GetProperty("request"),"status")=="已确认","二次确认后仍只保留申请");
        Reject(()=>Call("archive",new {id=other,version=Version(other),restore=true}),"恢复前撤回申请");
        Call("request",new {id=other,version=Version(other),action="撤回"});
        Call("archive",new {id=other,version=Version(other),restore=true});
        Check(N(Row(other),"archived")==0,"撤回后按原编号恢复");
        Check(N(Call("audit",new {tab="记录"}),"total")>5,"历史记录");
        var workbook=Workbook.Write([["姓名","手机号"],["测试","0001234567"]]);
        Check(Call("excel",new {data=workbook}).GetProperty("sheets")[0].GetProperty("rows")[1][1].GetString()=="0001234567","工作簿保留文本");
        var history=Call("detail",new {id=target,source="业务",historyOnly=true}).GetProperty("history");
        Check(history.GetArrayLength()>0 && history.EnumerateArray().All(x=>S(x,"source")=="业务"),"按来源导出历史");
        var token=S(Call("stage",new {offset=0,data=workbook[..100]}),"token");
        Call("stage",new {token,offset=100,data=workbook[100..]});
        Check(Call("excel",new {token}).GetProperty("sheets")[0].GetProperty("rows")[1][1].GetString()=="0001234567","工作簿分片重组");
        Reject(()=>Call("excel",new {token}),"读取后释放工作簿");
        int initial=Total(new {});
        Call("archive",new {id=other,version=Version(other),reason="等待核对"});
        Call("request",new {id=other,version=Version(other),action="申请",reason="复核中"});
        Call("archive",new {id=target,version=Version(target),reason="移入回收站"});
        int archived=Total(new {section="封存"}), oldVersion=Version(target);
        var clear=Call("clearPreview",new {});
        Check(N(clear,"count")==archived-1 && N(clear,"held")==1 && N(clear.GetProperty("links"),"业务")>0,
            "清空前提示关联数量并跳过待确认申请");
        Reject(()=>Call("clear",new {revision=S(clear,"revision")}),"清空必须明确确认");
        Call("request",new {id=other,version=Version(other),action="撤回"});
        Reject(()=>Call("clear",new {confirm=true,revision=S(clear,"revision")}),"清空前复验范围");
        int Snapshots()=>JsonSerializer.SerializeToElement(Maintenance.Run(db,"maintenance.backups",JsonSerializer.SerializeToElement(new {})))
            .GetProperty("rows").GetArrayLength();
        int snapshots=Snapshots();
        int ClearBatch()=>N(Call("clear",new {confirm=true,revision=S(Call("clearPreview",new {}),"revision")}),"batch");
        var clearBatch=ClearBatch();
        Check(Snapshots()==snapshots+1 && Total(new {section="封存"})==0 && Total(new {})==initial-2,"清空前自动备份");
        Check(Version(target)==oldVersion && N(Row(target),"archived")==1 && Detail(target).GetProperty("entries").GetArrayLength()>0 &&
            RegistryState()==independent,"清空不改身份、业务和号码台账");
        Check(N(Call("audit",new {tab="明细",batch=clearBatch}),"total")==archived,"批次保留封存明细");
        Call("archive",new {id=target,version=oldVersion,restore=true});
        Check(Total(new {section="入金"})==1,"通过批次明细恢复客户和业务");
        Call("archive",new {id=target,version=Version(target),reason="再次封存"});
        Check(Total(new {section="封存"})==1,"重新封存时自动重显");
        var secondClear=ClearBatch();
        Call("undo",new {batch=clearBatch});
        Check(Total(new {section="封存"})==archived-1 && S(Row(target),"archive_reason")=="再次封存","逐批撤销保留新批次");
        Call("undo",new {batch=secondClear});
        Check(Total(new {section="封存"})==archived,"整批恢复封存列表");
        Reject(()=>Call("undo",new {batch=secondClear}),"不能重复撤销清空");
        Call("archive",new {id=target,version=Version(target),restore=true});
        Call("archive",new {id=other,version=Version(other),restore=true});
        var people=Enumerable.Range(0,1000).Select(i=>new {name="测试"+i,phone="180 0000-"+i.ToString("0000"),
            channel="测试渠道",owner="测试负责人",due=i%2==0?"2027-05-01":""}).ToArray();
        token=S(Call("stage",new {offset=0,rows=people}),"token");
        Reject(()=>Call("stage",new {token,offset=999,rows=people}),"拒绝缺页和重叠上传");
        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES('+18000001001','测试'),('18000001002','测试')");
        Call("stage",new {token,offset=1000,rows=new object[]{people[0],new {name="末行",phone="18000001000"},
            new {name="排除一",phone="18000001001"},new {name="排除二",phone="+18000001002"}}});
        preview=Call("preview",new {token});
        Check(S(preview.GetProperty("rows")[1000],"status")=="重复","分片间同号只收一次");
        Check(S(preview.GetProperty("rows")[1002],"status")=="异常" && S(preview.GetProperty("rows")[1003],"status")=="异常",
            "分段导入预览核对排除号码的两种写法");
        revision=S(preview,"revision");
        var firstPage=Call("preview",new {token,paged=true});
        Check(firstPage.GetProperty("rows").GetArrayLength()==50 && N(firstPage,"ready")==1001 &&
            S(firstPage,"revision")==revision && S(Call("previewPage",new {token,offset=1000}).GetProperty("rows")[0],"status")=="重复",
            "大表分段预览与原始批次复验一致");
        Reject(()=>Call("apply",new {token,revision="stale"}),"过期预览撤回先写入的上一页");
        Check(Total(new {})==initial && sql.Id("SELECT COUNT(*) FROM ws_task WHERE owner='测试负责人'")==0,"多页任务和档案完整回滚");
        batch=N(Call("apply",new {token,revision}),"batch");
        Reject(()=>Call("preview",new {token}),"提交后释放暂存行");
        Check(sql.Id("SELECT count(*) FROM ws_customer WHERE phone IN ('18000001001','+18000001002')")==0,
            "批量导入快速写入也不能跳过排除");
        sql.Exec("DELETE FROM crm_excluded WHERE phone IN ('+18000001001','18000001002')");
        Check(Total(new {})==initial+1001 && sql.Id("SELECT COUNT(*) FROM ws_task WHERE owner='测试负责人'")==500,"多页新增和首跟进");
        Check(sql.Id("SELECT COUNT(*) FROM ws_customer c JOIN crm_profile p ON c.id=p.customer WHERE p.raw_phone='180 0000-0001' AND c.phone='18000000001'")==1,
            "批量导入保留原始号码");
        sql.Exec("UPDATE ws_task SET version=2 WHERE owner='测试负责人'");
        Reject(()=>Call("undo",new {batch}),"已有任务改动时整批保护");
        sql.Exec("UPDATE ws_task SET version=1 WHERE owner='测试负责人'");
        Check(N(Call("undo",new {batch}),"count")==1001 && Total(new {})==initial && sql.Id("SELECT COUNT(*) FROM ws_task WHERE owner='测试负责人'")==0,
            "多页撤销和首跟进");
        Check(sql.Id("SELECT count(*) FROM pragma_foreign_key_check")==0,"批量撤销后外键完整");
        var oldDraft=JsonSerializer.Serialize(new {text="原版文本",defaults=new {assistant="A"}});
        sql.Exec("INSERT INTO crm_view VALUES('draft','快速录入',$p0)",oldDraft);
        string draftVersion=S(Call("draftInfo",new {}),"revision");
        Check(S(Call("draftRead",new {revision=draftVersion}),"json")==oldDraft,"旧版纯文本草稿");
        token=S(Call("stage",new {offset=0,rows=people}),"token");
        Call("stage",new {offset=1000,token,rows=people[..2]});
        var content=new {sheets=new[]{new {name="工作表",count=1002}},maps=new {phone="电话"},defaults=new {channel="手工渠道"}};
        var saved=S(Call("draftWrite",new {revision=draftVersion,token,content}),"revision");
        Reject(()=>Call("draftRead",new {revision=draftVersion,page=0}),"不能跨窗口混读过期草稿");
        Reject(()=>Call("draftWrite",new {revision=draftVersion,content}),"不能覆盖其他人的草稿");
        Check(S(Call("draftRead",new {revision=saved,page=1}),"json").Contains("180 0000-0001"),"跨页草稿按原文恢复");
        Reject(()=>Call("draftWrite",new {revision=saved,content}),"拒绝缺页覆盖已有草稿");
        Check(S(Call("draftInfo",new {}),"revision")==saved && Total(new {})==initial,"拒绝覆盖后草稿和档案不变");
        Console.WriteLine($"客户中心 · {count} 项通过");
    }
}
