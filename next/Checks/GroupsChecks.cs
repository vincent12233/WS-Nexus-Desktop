using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static class GroupsChecks
{
    public static void Run(SqliteConnection db)
    {
        var sql=new ModuleDb(db);
        JsonElement Call(string action,object args) => JsonSerializer.SerializeToElement(
            Groups.Run(db,"groups."+action,JsonSerializer.SerializeToElement(args)));
        static int N(JsonElement result,string key="count") => result.GetProperty(key).GetInt32();
        static string Text(JsonElement row,string key) => row.GetProperty(key).GetString()!;
        static void Assert(bool ok,string label) { if(!ok) throw new Exception("群组检查失败："+label); }
        void Reject(string action,object args)
        {
            try { Call(action,args); }
            catch(Exception e) when(e is InvalidOperationException or ArgumentException) { return; }
            throw new Exception("群组检查未阻止："+action);
        }
        int Create(string key) => N(Call("save",new{name="同名群",externalId=key,channel="转介"}),"id");
        int a=Create("room-A"), b=Create("room-B"), unknown=Create("");
        Reject("save",new {name="重复",externalId="room-A"});
        Reject("event",new {groupId=unknown,source="1",kind="join",phone="0980004321"});
        Call("save",new {id=unknown,version=1,name="暂不纳入",externalId="room-C",watched=false});
        Reject("event",new {groupId=unknown,source="2",kind="join",phone="0980004321"});
        Assert(N(Call("directory",new{query="room-",sort="pending"}),"total")==3,"稳定群标识与搜索");

        const string phone="0980001234", second="0980005678", before="2026-02-02 10:00:00";
        object Roster(int groupId) => new {groupId,stamp=before,batch="名单-A",rows=new[]{new{name="甲",identity="A",role="admin",phone}}};
        Assert(N(Call("preview",Roster(a)),"created")==1 && sql.Id("SELECT count(*) FROM ws_customer")==0,"预览不写入");
        Assert(N(Call("roster",Roster(a)),"created")==1 && N(Call("roster",Roster(a)),"duplicates")==1,"初始名单和重放");
        Assert(N(Call("roster",Roster(b)),"created")==0 && sql.Id("SELECT count(*) FROM ws_customer")==1,"跨群共享主档");
        Assert(sql.Id("SELECT count(*) FROM ws_group_event WHERE kind<>'baseline' OR notice>0")==0,"不推断进群日期");
        Assert((string?)sql.Scalar("SELECT channel||group_code FROM crm_profile")=="转介room-A","首次来源渠道和群标识");
        Reject("roster",new {groupId=a,batch="名单-A",rows=new[]{new{phone=second}}});
        var customer=(int)sql.Id("SELECT id FROM ws_customer");
        Call("roster",new {groupId=a,batch="补充",stamp=before,rows=new[]{new{phone=second}}});
        Assert(sql.Id("SELECT sum(active) FROM ws_member WHERE customer=$p0",customer)==2,"缺页不退群");
        object Event(string source,string kind,string stamp) => new {groupId=a,phone,source,kind,stamp};
        Reject("event",Event("remove","remove",before));
        Assert(N(Call("event",Event("leave","leave","2026-02-02 10:02"))) == 1,"退群");
        Assert(sql.Id("SELECT active FROM ws_member WHERE group_id=$p0 AND customer=$p1",b,customer)==1,"不影响别群");
        Assert(N(Call("event",Event("old","join","2026-02-02 10:01")),"stale")==1,"乱序");
        Call("event",Event("new","join","2026-02-02 10:03"));
        var events=Call("list",new{groupId=a,tab="events",query=phone,status="notice",from="2026-02-02",to="2026-02-02"}).GetProperty("rows");
        Assert(events.GetArrayLength()==2 && Text(events[0],"kind")=="rejoin" && Text(events[0],"other")=="同名群","重入和跨群提醒");
        var ids=events.EnumerateArray().Select(x=>N(x,"id")).ToArray();
        Assert(N(Call("ack",new{groupId=a,ids}))==2 && N(Call("ack",new{groupId=a,ids}))==0,"批量确认幂等");

        var pending=new {groupId=b,source="missing",kind="join",identity="X"};
        Assert(N(Call("event",pending),"pending")==1,"缺失号码");
        int unresolved=N(Call("list",new{groupId=b,tab="identity"}).GetProperty("rows")[0],"id");
        Assert(N(Call("resolve",new{groupId=b,eventId=unresolved,phone="0980009999"}),"created")==1,"核实身份");
        Assert(N(Call("event",new{groupId=b,source="conflict",kind="join",identity="X",phone}),"pending")==1,"碰撞待核对");
        int conflict=N(Call("list",new{groupId=b,tab="identity"}).GetProperty("rows")[0],"id");
        Assert(N(Call("retry",new{groupId=b,ids=new[]{conflict}}),"pending")==1,"冲突仍待核对");
        Reject("resolve",new {groupId=b,eventId=conflict,phone});
        Assert(N(Call("ignore",new{groupId=b,ids=new[]{conflict}}))==1,"忽略事件");

        var track=new{groupId=a,message="指定消息",own=true,stamp="2026-02-02 11:00",targets=new[]{customer}};
        Reject("track",new{groupId=a,message="非本人"});
        int trackId=N(Call("track",track),"trackId");
        Reject("track",track);
        JsonElement Target() => Call("list",new{groupId=a,trackId,tab="targets"}).GetProperty("rows")[0];
        Assert(Text(Target(),"state")=="unknown" && Text(Target(),"stamp")=="","无回执保持未知");
        object Receipt(string state) => new{groupId=a,trackId,customerId=customer,state,stamp="2026-02-02 11:04"};
        Call("receipt",Receipt("read"));
        Assert(N(Call("receipt",Receipt("delivered")))==0 && Text(Target(),"state")=="read","已读不倒退");
        Call("toggle",new{groupId=a,trackId,active=false});
        Reject("receipt",Receipt("read"));
        var speech=new{groupId=a,source="message-1",customerId=customer,authorized=true,body="本地示例"};
        Assert(N(Call("speech",speech))==1 && N(Call("speech",speech))==0,"核实后登记和来源去重");
        var blocked=new{phones=new[]{phone,"098-000-1234","123"}};
        var preview=Call("previewExclusions",blocked);
        Assert(N(preview)==1 && N(preview,"invalid")==1 && N(preview,"duplicates")==1,"排除预览");
        Assert(N(Call("exclude",blocked))==1,"应用排除");
        var blockedTrack=Call("list",new{groupId=a,tab="tracks"}).GetProperty("rows")[0];
        Assert(N(blockedTrack,"targets")==0 && blockedTrack.GetProperty("confirmed").ValueKind==JsonValueKind.Null,"统计排除号码并保留未知");
        var noTargets=Call("list",new{groupId=a,trackId,tab="targets"}).GetProperty("receipt");
        Assert(N(noTargets,"total")==0 && Text(noTargets,"message")==track.message,"无可见目标时保留消息和追踪状态");
        Reject("speech",speech);
        Assert(N(Call("list",new{groupId=a,tab="speech"}),"total")==0,"排除后隐藏发言");
        Assert(N(Call("event",Event("x","leave","2026-02-02 12:00")),"excluded")==1 &&
            sql.Id("SELECT active FROM ws_member WHERE group_id=$p0 AND customer=$p1",a,customer)==1,"保留排除事件，不改状态");
        Assert(N(Call("restore",blocked))==1 && N(Call("list",new{tab="log"}),"total")==2,"解除排除和操作历史");
        Assert(N(Call("list",new{groupId=a,tab="members",role="admin"}),"total")==1,"保留角色及筛选");
        Assert(N(Call("list",new{groupId=a,tab="tracks"}),"total")==1,"指定追踪列表");
        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES($p0,'排除')",second);
        Assert(N(Call("event",new {groupId=b,source="excluded",kind="join",phone=second}),"excluded")==1,"全局排除");
        sql.Exec("UPDATE ws_customer SET phone='0980003333' WHERE id=$p0",customer);
        Assert(N(Call("event",Event("changed","join","2026-02-02 12:01")),"pending")==1,"疑似号码换人不得自动建档");
        var many=Enumerable.Range(0,52).Select(i=>new {phone="09610000"+i.ToString("00")}).ToArray();
        Call("roster",new {groupId=b,batch="分页",stamp=before,rows=many});
        Assert(Call("list",new{groupId=b,tab="events",query="09610000",offset=50})
            .GetProperty("rows").GetArrayLength()==2,"批量事件分页");
        object Directory(string title,string stamp) => new {stamp,rows=new[] {new {group="room-C",title},new {group="room-D",title}}};
        Assert(N(Call("receiveDirectory",Directory("更新群名","2026-02-03 10:00")))==2,"加入新群且按标识更新旧群");
        Assert(N(Call("receiveDirectory",Directory("旧名","2026-02-02 10:00")))==0,"旧目录不覆盖");
        Reject("receiveDirectory",Directory("同刻冲突","2026-02-03 10:00"));
        Assert(sql.Id("SELECT watched FROM ws_group WHERE id=$p0",unknown)==0 &&
            sql.Id("SELECT count(*) FROM ws_group_name WHERE group_id=$p0",unknown)==2,"目录保留暂停状态和历史名");
        Assert(N(Call("event",new {groupId=b,source="date",kind="join",phone="2025-5-20"}),"pending")==1,"日期不是可靠号码");
        var focused=Call("list",new{groupId=a,tab="events",focusId=ids[1],noticeOnly=true,limit=1});
        Assert(N(focused,"offset")==1 && Text(focused,"status")=="ack" &&
            N(focused.GetProperty("rows")[0],"id")==ids[1],"按最新提醒状态定位旧页");
        int generation=N(Call("view",new{}),"generation");
        Call("remember",new {generation,state=new {width=270,criteria=new {groupId=b}}});
        Call("remember",new {generation=generation+1,state=new {width=310}});
        Assert(N(Call("view",new{}).GetProperty("state"),"width")==270,"旧绑定不能改变当前群视图");
        var late="0914441234";
        Call("event",new {groupId=b,phone=late,kind="join",source="source-1",stamp="2026-02-07 10:00"});
        Call("event",new {groupId=b,phone=late,kind="leave",source="source-2",stamp="2026-02-07 10:35"});
        Call("event",new {groupId=a,phone=late,kind="join",source="source-3",stamp="2026-02-07 10:03"});
        Assert((string?)sql.Scalar("SELECT cross_groups FROM ws_group_event WHERE source='事件/source-3'")=="同名群","按发生时刻回查跨群关系");
        var sameTime=new {groupId=a,phone=late,kind="leave",source="source-4",stamp="2026-02-07 10:03"};
        Assert(N(Call("event",sameTime),"pending")==1,"同一时刻相反事件等待确认");
        const string picture="data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
        const string member="0997700001", blank="0997700002", blockedMember="0997700003";
        int sourceGroup=N(Call("save",new {name="来源群",externalId="source"}),"id");
        void Channel(int version,string channel)=>Call("save",new {id=sourceGroup,version,name="来源群",externalId="source",channel});
        string Profile(string number)=>(string)sql.Scalar("""
            SELECT c.name||'/'||p.channel||'/'||p.group_code||'/'||c.version||'/'||p.avatar_data
            FROM ws_customer c JOIN crm_profile p ON p.customer=c.id WHERE phone=$p0
            """,number)!;
        Call("event",new {groupId=sourceGroup,source="进群",kind="join",phone=member,name="初次观察",photo=picture,stamp=before});
        Assert(Profile(member)=="初次观察//source/1/"+picture,"进群姓名和头像写入客户中心");
        Call("roster",new {groupId=sourceGroup,batch="初始",stamp=before,rows=new[]{new {phone=blank},new {phone=blockedMember}}});
        Call("exclude",new {phones=new[]{blockedMember}});
        Channel(1,"转介绍");
        Assert(Profile(member)=="初次观察/转介绍/source/2/"+picture && Profile(blockedMember)==blockedMember+"//source/1/",
            "设置渠道后同步原有成员，跳过排除号码");
        sql.Exec("UPDATE crm_profile SET channel='手工渠道',avatar_data='用户头像' WHERE raw_phone=$p0",member);
        Channel(2,"活动");
        Call("roster",new {groupId=sourceGroup,batch="补资料",stamp="2026-02-03 12:00",rows=new[]{
            new {phone=blank,name="有昵称",photo=picture},new {phone=member,name="新昵称",photo=picture}}});
        Assert(Profile(blank)=="有昵称/活动/source/4/"+picture && Profile(member)=="初次观察/手工渠道/source/2/用户头像",
            "补齐号码占位名、头像和本群渠道，保留客户中心已有资料");
        Call("event",new {groupId=b,source="跨群渠道",kind="join",phone=blank,name="另一个昵称"});
        Assert(Profile(blank)=="有昵称/活动/source/4/"+picture,"同一客户跨群保持首个来源，重复资料不改变版本");
        sql.Exec("UPDATE crm_profile SET locked=1 WHERE raw_phone=$p0",blank);
        Channel(3,"下期");
        Assert(Profile(blank)=="有昵称/活动/source/4/"+picture,"锁定的客户资料不能被群设置覆盖");
        var memberId=sql.Id("SELECT id FROM ws_customer WHERE phone=$p0",member);
        Customers.Run(db,"customers.save",JsonSerializer.SerializeToElement(new {
            id=memberId,version=2,channel="人工确认",photo=""}));
        Call("roster",new {groupId=sourceGroup,batch="重新观察",stamp="2026-02-04 12:00",rows=new[]{new {phone=member,photo=picture}}});
        Assert(Profile(member)=="初次观察/人工确认/source/3/","名册不能补回人工移除的头像");
        Channel(4,"人工确认");
        Channel(5,"渠道调整");
        Assert(Profile(member)=="初次观察/人工确认/source/3/","群渠道短暂与手工值同名也不能覆盖人工确认的渠道");
        const string immediate="0997700004";
        Call("event",new {groupId=sourceGroup,source="同秒进群",kind="join",phone=immediate,stamp=before});
        var supplement=Call("roster",new {groupId=sourceGroup,batch="同秒补全",stamp=before,rows=new[]{
            new {phone=immediate,name="小何",photo=picture}}});
        Assert(N(supplement)==1 && Profile(immediate)=="小何/渠道调整/source/2/"+picture &&
            (string?)sql.Scalar("SELECT kind FROM ws_member WHERE phone=$p0",immediate)=="join",
            "同秒名册可补姓名和头像，保留进群事件");
        // The visible import and the live receiver share identity, ownership and history rules.
        JsonElement Preview(object[] rows,int groupId=0,bool verify=false) =>
            Call("importPreview",new {rows,groupId,verify,generation,stamp="2026-04-02 12:00"});
        JsonElement Commit(object[] rows,JsonElement preview,int groupId=0,bool verify=false)=>
            Call("import",new {rows,groupId,verify,generation,stamp=Text(preview,"stamp"),revision=Text(preview,"revision")});
        object[] directory=[
            new {directory=true,group="a-21",title="线下班",alias="早班",channel="活动"},
            new {directory=true,group="b-21",title="线下班"},
            new {directory=true,title="线下班"}];
        var directoryPreview=Preview(directory);
        Assert(N(directoryPreview,"changed")==2 && N(directoryPreview,"skipped")==1 &&
            sql.Id("SELECT count(*) FROM ws_group WHERE name='线下班'")==0,"同名群按编号预览且无残留");
        Reject("import",new {rows=directory,generation,revision="invalid"});
        Assert(sql.Id("SELECT count(*) FROM ws_group WHERE name='线下班'")==0,"无效预览整批回滚");
        int g=N(Commit(directory,directoryPreview),"groupId");
        Assert(N(Preview(directory),"skipped")==3,"重复群表跳过");
        Assert(N(Preview([new {directory=true,group="a-21",title="改名"}],g),"skipped")==1,"录入名册不变更群组资料");
        object[] roster=[
            new {phone="0998800001",name="学员一",role="admin",identity="i1"},
            new {phone="0998800001",name="学员一",role="admin",identity="i1"},
            new {identity="i2",name="学员二"},new {identity="i3",name="学员三"},
            new {phone="0998800004",name="无效",issue="已退群"},
            new {phone="0998800005",name="学员五",group="b-21"}];
        var report=Preview(roster,g);
        Assert(N(report,"created")==1 && N(report,"pending")==2 && N(report,"skipped")==3 &&
            sql.Id("SELECT count(*) FROM ws_member WHERE group_id=$p0",g)==0,"逐行预览无写入");
        Call("exclude",new {phones=new[]{"0998800001"}});
        Reject("import",new {groupId=g,rows=roster,stamp=Text(report,"stamp"),revision=Text(report,"revision")});
        Assert(sql.Id("SELECT count(*) FROM ws_group_event WHERE group_id=$p0",g)==0,"排除变化阻止整批提交");
        Call("restore",new {phones=new[]{"0998800001"}});
        Commit(roster,Preview(roster,g),g);
        Assert(N(Preview(roster,g),"skipped")==6,"重放名册不重复记事件");
        Assert(sql.Id("SELECT count(*) FROM crm_profile WHERE channel='活动' AND group_code='a-21'")==1,"名册沿用群来源");
        var holds=Call("list",new {tab="identity",groupId=g}).GetProperty("rows");
        object[] identities=holds.EnumerateArray().Select((e,i)=>(object)new {
            identity=Text(e,"identity"),eventId=N(e,"id"),phone="099880002"+i}).ToArray();
        var confirm=Preview(identities,g,true);
        Assert(N(confirm,"created")==2 && sql.Id("SELECT count(*) FROM ws_member WHERE group_id=$p0",g)==1,"身份预览不提前关联");
        Commit(identities,confirm,g,true);
        Reject("import",new {rows=identities,groupId=g,verify=true,revision=Text(confirm,"revision")});
        Assert(sql.Id("SELECT sum(active) FROM ws_member WHERE group_id=$p0",g)==3,"逐项核实原事件");
        Call("event",new {groupId=g,kind="leave",source="明确离群",stamp="2026-04-03 12:00",phone="0998800001"});
        object[] uncertain=[new {phone="0998800001",name="更新昵称"}];
        Assert(N(Preview(uncertain,g),"skipped")==1,"无时间名册不能覆盖明确离群");
        object[] later=[new {phone="0998800001",name="更新昵称",stamp="2026-04-04 12:00"}];
        Commit(later,Preview(later,g),g);
        Assert(sql.Id("SELECT sum(active) FROM ws_member WHERE group_id=$p0",g)==3 &&
            sql.Id("SELECT count(*) FROM ws_group_event WHERE group_id=$p0 AND kind<>'baseline'",g)==1,
            "明确观察可以更新名册，保留缺席成员，不推断再次进群");
        object[] ambiguous=[new {identity="amb",phone="0998811111"},new {identity="amb",phone="0998822222"}];
        var blockedRows=Commit(ambiguous,Preview(ambiguous,g),g);
        Assert(N(blockedRows,"created")==0 && N(blockedRows,"pending")==2,"冲突的两行都等待核实");
        var pendingIds=Call("list",new {tab="identity",groupId=g}).GetProperty("rows").EnumerateArray().Select(e=>N(e,"id")).ToArray();
        Assert(N(Call("retry",new {groupId=g,ids=pendingIds}),"pending")==2,"批量重试不能替用户选择冲突身份");
        object[] namesOnly=[new {title="线下班",phone="0998000001"},new {title="误更新",directory=true}];
        Assert(N(Preview(namesOnly,g),"skipped")==2,"同名和目录更新必须提供群标识");
        const string linked="0998833333", memberKey="跨群成员";
        Call("event",new {groupId=a,kind="join",source="仅号码",phone=linked,stamp="2026-04-01 09:00"});
        Call("event",new {groupId=a,kind="leave",source="已离群",phone=linked,stamp="2026-04-01 10:00"});
        object[] waiting=[new {identity=memberKey}];
        Assert(N(Commit(waiting,Preview(waiting,a),a),"pending")==1,"未关联的名册标识先待核对");
        int waitingId=(int)sql.Id("SELECT id FROM ws_group_event WHERE group_id=$p0 AND identity=$p1",a,memberKey);
        Call("event",new {groupId=b,kind="join",source="跨群关联",phone=linked,identity=memberKey,stamp="2026-04-02 13:00"});
        object[] undated=[new {identity=memberKey,name="别名"}];
        Assert(N(Commit(undated,Preview(undated,a),a),"skipped")==1,"按跨群已知号码保护明确离群");
        Assert(N(Call("retry",new {groupId=a,ids=new[]{waitingId}}),"stale")==1 &&
            sql.Id("SELECT active FROM ws_member WHERE group_id=$p0 AND phone=$p1",a,linked)==0,
            "稍后才关联的标识也不能通过重试恢复在群");
        object[] dated=[new {identity=memberKey,stamp="2026-04-03 10:00"}];
        Assert(N(Commit(dated,Preview(dated,a),a))==1 &&
            sql.Id("SELECT active FROM ws_member WHERE group_id=$p0 AND phone=$p1",a,linked)==1,
            "有明确新观察时间时可按跨群标识更新名册");
        int review=Create("audit"), otherGroup=Create("other");
        object[] collision=[new {identity="共用",phone="0905500001"},new {identity="共用",phone="0905500002"}];
        Reject("roster",new {groupId=review,batch="冲突",rows=collision,complete=true,expected=3});
        Reject("roster",new {groupId=review,batch="夹带",rows=new[]{new{phone="0905500001",body="非名册"}}});
        Reject("roster",new {groupId=review,batch="离群",rows=new[]{new{phone="0905500001",active=false}}});
        var imported=Call("roster",new {groupId=review,batch="冲突",rows=collision,stamp=before,complete=true,expected=2});
        Assert(N(imported,"pending")==2 && N(imported,"created")==0,"自动接收不能先按冲突的第一行建档");
        Reject("roster",new {groupId=review,batch="冲突",rows=collision.Take(1)});
        var audit=Call("coverage",new {generation}).GetProperty("rows").EnumerateArray().Single(r=>N(r,"id")==review);
        Assert(N(audit,"members")==0 && N(audit,"pending")==2 && Text(audit,"evidence").Contains("来源声明完整 · 2 行") &&
            Text(audit,"lastDated")==before,"行数相符与身份待核实分别列出");
        Reject("coverage",new {generation=generation+1});

        const string receiver="0905510000", unknownPeer="0905510001";
        var recipients=new[]{new {phone=receiver,identity="reader"},new {phone=unknownPeer,identity="other-reader"}};
        Call("roster",new {groupId=review,batch="真实目标",rows=recipients,stamp=before});
        var message=new {groupId=review,message="notice-1",stamp="2026-02-03 12:00",own=true};
        var plan=Call("trackPreview",message);
        Assert(N(plan)==2 && sql.Id("SELECT count(*) FROM ws_group_track WHERE group_id=$p0",review)==0,"只核查目标，不开启追踪");
        Call("exclude",new {phones=new[]{unknownPeer}});
        object Confirm()=>new {groupId=review,message=message.message,stamp=message.stamp,own=true,revision=Text(plan,"revision")};
        Reject("track",Confirm());
        Call("restore",new {phones=new[]{unknownPeer}});
        int notice=N(Call("track",Confirm()),"trackId");
        int readerId=(int)sql.Id("SELECT id FROM ws_customer WHERE phone=$p0",receiver);
        JsonElement Read(string to="")=>Call("list",new {tab="targets",groupId=review,trackId=notice,to});
        object ReceiptAt(string stamp,string state="read")=>new {groupId=review,trackId=notice,customerId=readerId,state,stamp};
        var noEvidence=Read().GetProperty("receipt");
        Assert(N(noEvidence,"unknown")==2 && noEvidence.GetProperty("unread").ValueKind==JsonValueKind.Null &&
            N(Read("2026-02-04"),"total")==0,"没有回执时不捏造明确未读、收到时间");
        Reject("receipt",ReceiptAt("2026-02-03 11:59"));
        Reject("receipt",new {groupId=otherGroup,trackId=notice,customerId=readerId,state="read"});
        Call("receipt",ReceiptAt("2026-02-03 12:02","delivered"));
        Reject("receipt",ReceiptAt("2026-02-03 12:02","unread"));
        Call("receipt",ReceiptAt("2026-02-03 12:07"));
        Call("receipt",ReceiptAt("2026-02-03 12:05"));
        Assert(N(Read().GetProperty("receipt"),"confirmed")==1 && N(Read().GetProperty("receipt"),"unknown")==1 &&
            Text(Read().GetProperty("rows")[0],"stamp")=="2026-02-03 12:05:00","最早可信阅读时间，未知不补成未读");
        var wrong=new {groupId=review,kind="leave",source="冲突身份",identity="reader",phone="0905522222",stamp="2026-02-03 13:00"};
        Assert(N(Call("event",wrong),"pending")==1 && N(Read(),"total")==1,"身份冲突时暂停关联回执");
        Reject("receipt",ReceiptAt("2026-02-03 12:04"));
        Reject("event",new {groupId=review,kind="leave",source=wrong.source,identity=wrong.identity,phone=wrong.phone,stamp="2026-02-03 13:01"});
        var unresolvedId=(int)sql.Id("SELECT id FROM ws_group_event WHERE group_id=$p0 AND source='事件/冲突身份'",review);
        Call("ignore",new {groupId=review,ids=new[]{unresolvedId}});
        Assert(N(Read(),"total")==2,"忽略冲突后恢复原目标，不重建回执");
        Assert(N(Call("list",new {tab="members",groupId=review,nonVip=true}),"total")==2,"无标签成员可独立筛选");

        // Original WS-Nexus one-group frame, native headers and Zhike linked directory.
        const string jid="1234567890@g.us", other="12345-67890@g.us", title="授权目录";
        string single=JsonSerializer.Serialize(new {op="observe",title,jid});
        object Catalog(string raw,string onlyTitle="",string onlyJid="",string revision="",bool confirmed=false,
            string stamp="2026-05-12 11:00",int monitorRevision=1,int feedVersion=0) =>
            new {generation=1,catalog=raw,stamp,onlyTitle,onlyJid,monitorRevision,feedVersion,revision,confirmed};
        Reject("importPreview",new {generation,catalog=single,stamp=before});
        void Monitor(string operation,int revision,string binding="专用测试") =>
            Maintenance.Run(db,"maintenance.account",JsonSerializer.SerializeToElement(
                new {operation,revision,code="",role="monitor",binding,scope="all",confirm=true}));
        Monitor("bind",0);
        var identity=Call("directory",new {}).GetProperty("monitor");
        Assert(Text(identity,"name")=="专用测试" && identity.Flag("enabled") && N(identity,"revision")==1,"专用号状态");
        Reject("importPreview",Catalog(single));
        Reject("importPreview",Catalog("""[{"groupJid":"1234567890@g.us","name":"甲","body":"拒绝正文"}]"""));
        Reject("importPreview",Catalog("""[{"id":"1234567890@g.us","title":"错名","title":"重复字段"}]"""));
        Assert(N(Call("importPreview",Catalog(single,"指定的其他群")),"skipped")==1,"单群名称精确核对");
        var singlePlan=Call("importPreview",Catalog(single,title));
        string token=Text(singlePlan,"revision");
        Assert(N(singlePlan,"changed")==1 && N(Call("directory",new{}),"total")==0,"跨绑定隔离和预览回滚");
        Reject("import",Catalog(single,title,revision:token));
        Reject("import",Catalog(single,title,other,token,true));
        Assert(N(Call("directory",new{}),"total")==0,"缺少确认或改变范围时不写入");
        var receipt=Call("import",Catalog(single,title,revision:token,confirmed:true));
        var firstId=N(receipt,"groupId");
        Assert(N(receipt,"changed")==1 && N(Call("importPreview",Catalog(single,title)),"skipped")==1,"单群落库及重放");
        Call("event",new {groupId=firstId,source="暂停前入群",kind="join",phone="0997700005",name="小陆"});
        Call("save",new {id=firstId,version=1,name=title,externalId=jid,alias="本地别名",channel="报名",watched=false});
        var headers=JsonSerializer.Serialize(new {result="catalog",groups=new[]{new{id=jid,title="更名"},new{id=other,title="更名"}}});
        Assert(N(Call("importPreview",Catalog(headers,"更名")),"changed")==0,"同名群无指定编号禁止猜测");
        const string laterStamp="2026-05-13 11:00";
        var byKey=Call("importPreview",Catalog(headers,onlyJid:jid,stamp:laterStamp));
        Assert(N(byKey,"changed")==1 && N(byKey,"skipped")==1,"指定群编号独立选取");
        Call("import",Catalog(headers,onlyJid:jid,revision:Text(byKey,"revision"),confirmed:true,stamp:laterStamp));
        var renamed=Call("directory",new{groupId=firstId}).GetProperty("selected");
        Assert(Text(renamed,"name")=="更名" && Text(renamed,"alias")=="本地别名" && Text(renamed,"channel")=="报名" &&
            N(renamed,"watched")==0 && Text(renamed.GetProperty("history")[0],"name")==title,"保留暂停、渠道、别名和改名前记录");
        Assert(N(Call("importPreview",Catalog(single,title)),"changed")==0,"旧观察时间不覆盖新目录");
        string linkedRows=JsonSerializer.Serialize(new[]{new {groupJid=other,name="更名"},new {groupJid=other,name="更名"},
            new {groupJid="1234567890@c.us",name="非群编号"},new {groupJid="",name="缺号"}});
        var linkedPlan=Call("importPreview",Catalog(linkedRows));
        Assert(N(linkedPlan,"changed")==1 && N(linkedPlan,"skipped")==3,"知客重复和缺少证据只入报告");
        Monitor("pause",1);
        Reject("importPreview",Catalog(linkedRows));
        Reject("save",new {id=firstId,version=N(renamed,"version"),name="更名",externalId=jid,channel="停用后"});
        Assert(Profile("0997700005")=="小陆/报名/"+jid+"/2/","停用后不能通过群设置改写客户来源");
        Monitor("resume",2);
        Reject("import",Catalog(linkedRows,revision:Text(linkedPlan,"revision"),confirmed:true));
        Reject("import",Catalog(linkedRows,revision:Text(linkedPlan,"revision"),confirmed:true,monitorRevision:3));
        sql.Exec("INSERT INTO auto_feed(account,generation,folder,paused,version) VALUES('',1,'',1,1)");
        Reject("importPreview",Catalog(linkedRows,monitorRevision:3,feedVersion:1));
        sql.Exec("UPDATE auto_feed SET paused=0,version=2 WHERE account=''");
        linkedPlan=Call("importPreview",Catalog(linkedRows,monitorRevision:3,feedVersion:2));
        Call("import",Catalog(linkedRows,revision:Text(linkedPlan,"revision"),confirmed:true,monitorRevision:3,feedVersion:2));
        Assert(N(Call("directory",new{}),"total")==2 && sql.Id("SELECT count(*) FROM ws_group WHERE generation=1 AND name='更名'")==2,
            "知客按稳定群号恢复，不删除本机其他群");
        var conflicting=JsonSerializer.Serialize(new{op="observe",title="更名",jid});
        Assert(N(Call("importPreview",Catalog(conflicting,"更名",monitorRevision:3,feedVersion:2)),"changed")==0,
            "本机其他同名群不能覆盖单群来源");
        Monitor("revoke",3);
        Monitor("bind",4,"另一专用测试");
        Reject("importPreview",Catalog(single,title));
        Assert(N(Call("directory",new{}),"total")==0,"专用号换绑不显示旧代目录");

        Assert(sql.Id("SELECT count(*) FROM pragma_foreign_key_check")==0,"外键完整");
        Console.WriteLine("群组 · 名册、事件、核对、排除、回执与发言检查通过");
    }
}
