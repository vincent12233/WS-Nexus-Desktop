using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Nexus;

internal static class SeatOnlineChecks
{
    internal static void Run(SqliteConnection db)
    {
        static void Check(bool ok,string message)
        {
            if(!ok)throw new Exception("独立群聊检查失败 · "+message);
        }
        static void Reject(Action action,string message)
        {
            try {action();}
            catch(Exception e) when(e is InvalidOperationException or ArgumentException){return;}
            throw new Exception("独立群聊未拦截 · "+message);
        }
        static JsonElement Json(object value)=>JsonSerializer.SerializeToElement(value);
        JsonElement A(string op,object args)=>Json(Assistant.Run(db,"assistant."+op,Json(args)));
        void Account(object args)=>Maintenance.Run(db,"maintenance.account",Json(args));
        var sql=new ModuleDb(db);
        const string account="客服一",role="support",title="售后小组",jid="120363000000001@g.us",sender="+910000000000";
        const long now=1_800_000_000;
        foreach(var seat in new[]{(account,role),("会员一","vip")})
            Account(new {code=seat.Item1,role=seat.Item2,binding=seat.Item1,operation="bind",scope="all",transport="waha"});
        var support=new SeatOnline.Seat(account,role,1);
        var vip=new SeatOnline.Seat("会员一","vip",1);
        var group=new WahaClient.GroupHeader(jid,title);
        var other=group with {group="98765000000-12345000000@g.us"};
        var local=A("room",new {account,role,op="create",name=title}).Int("id");
        var id=SeatOnline.Bind(sql,support,group);
        var parallel=SeatOnline.Bind(sql,support,other);
        var separate=SeatOnline.Bind(sql,vip,group);
        JsonElement View()=>A("room",new {account,role,id});
        JsonElement List(string filter="",string query="")=>A("rooms",new {account,role,filter,query}).GetProperty("rooms");
        Check(local!=id && id!=parallel && parallel!=local && separate!=id && List().GetArrayLength()==3 &&
            List("unlinked")[0].Int("id")==local && List(query:jid)[0].Int("id")==id,"同名不同群、不同席位与手动记录隔离");
        var manuallyChosen=group with {group="120363000000002@g.us"};
        Reject(()=>SeatOnline.Bind(sql,support,group,local,title),"已连接群重复绑定旧会话");
        Reject(()=>SeatOnline.Bind(sql,support,manuallyChosen,local,"过期名称"),"错误目标名称");
        Reject(()=>SeatOnline.Bind(sql,vip,manuallyChosen,local,title),"跨席位关联旧群");
        Check(SeatOnline.Bind(sql,support,manuallyChosen,local,title)==local && List("unlinked").GetArrayLength()==0,
            "明确选择旧群后建立连接");
        Reject(()=>SeatOnline.Bind(sql,support,group with {group="777777@g.us"},local,title),"已有归属的旧群");
        Reject(()=>A("room",new {account,role,op="create",name=title}),"手工新建不得打开已连接群");
        Check(SeatOnline.Bind(sql,support,group with {title="改名后"})==id && View().Text("title")=="改名后" &&
            List(query:"改名后")[0].Int("id")==id,"改名保持原群");
        Reject(()=>SeatOnline.Read(sql,vip,id),"跨席位读群");
        Reject(()=>SeatOnline.Read(sql,support with {Generation=2},id),"错误代次");
        Reject(()=>SeatOnline.Read(sql,support with {Role="third"},id),"三方席位误用");

        var link=SeatOnline.Read(sql,support,id);
        WahaClient.RoomMessage In(string key,long at,string who=sender)=>new("false_"+jid+"_"+key,"客户 +910000000001",false,at,who);
        WahaClient.RoomMessage Out(string key,string body,int? ack)=>new("true_"+jid+"_"+key,body,true,now+4,"+910000000009",ack);
        (int added,int duplicate,int skipped) Save(IEnumerable<WahaClient.RoomMessage> rows,long liveAfter=0,string? edge=null)
        {
            using var tx=db.BeginTransaction();
            var result=SeatOnline.Save(new ModuleDb(db,tx),support,link,rows,liveAfter,edge,edge==null?0:now);
            tx.Commit();
            return result;
        }
        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES('910000000002','测试'),('+910000000003','测试')");
        var history=Enumerable.Range(1,57).Select(i=>In("H"+i,now-i)).ToArray();
        Check(Save(history)==(57,0,0) && Save(history,now-100)==(0,57,0) && View().Int("unread")==0,
            "首轮历史静默与交叉分页去重");
        int frozen=View().Int("through");
        var live=In("N",now,"777777777@lid");
        Check(Save([live,In("X",now,"+910000000002"),In("Y",now,"+910000000003")],now)==(1,0,2),
            "全局排除含有无加号的号码，保留不透明群身份");
        Save([In("older",now-200)]);
        Save([],edge:"page-token");
        Check(SeatOnline.Read(sql,support,id) is {Edge:"page-token",FullAt:now},"空页推进进度");
        var earlier=A("room",new {account,role,id,through=frozen,offset=50});
        var incoming=A("room",new {account,role,id,unreadOnly=true});
        Check(earlier.GetProperty("messages").GetArrayLength()==7 && List("unread")[0].Int("unread")==1 &&
            incoming.GetProperty("messages").GetArrayLength()==1 && incoming.GetProperty("messages")[0].Text("sender")==live.Sender,
            "分页冻结与历史交错时的未读范围");
        Reject(()=>Save([In("Z",now),live with {Body="冲突"}],now,"wrong"),"相同消息编号不同原文");
        Reject(()=>Save([live with {Id="false_"+other.group+"_BAD"}]),"其他群编号");
        Check(sql.Id("SELECT count(*) FROM seat_seen WHERE room=$p0",id)==59 &&
            SeatOnline.Read(sql,support,id).Edge=="page-token","整页回滚并保留旧游标");
        SeatOnline.Save(sql,vip,SeatOnline.Read(sql,vip,separate),[live],now);
        var memberView=A("room",new {account=vip.Account,role=vip.Role,id=separate});
        Check(memberView.Int("unread")==1,"相同消息编号跨席位隔离");

        string DraftValue()=>View().GetProperty("draft").GetString()!;
        JsonElement Draft(string text)=>A("room",new {account,role,id,op="draft",text,expectedDraft=DraftValue()});
        JsonElement Request(string operation="",string verified="",int quoteId=0)=>Json(new {
            account,role,id,jid,through=View().Int("through"),expectedDraft=DraftValue(),operation,confirm=operation!="",verified,quoteId
        });
        SeatOnline.Outbound Preview()=>SeatOnline.Prepare(db,support,Request());
        SeatOnline.Outbound Begin(string operation,string verified="")=>
            SeatOnline.Prepare(db,support,Request(operation,verified),begin:true,resolve:verified!="");
        int RecoveryCount()=>Json(Workspace.Run(db,"workspace.recovery",Json(new {account,role,id,op="count"}))).Int("total");
        Draft("  回答一\n");
        Reject(()=>Preview(),"未读消息");
        A("room",new {account,role,id,op="read",last=incoming.GetProperty("messages")[0].Int("id")});
        Check(View().Int("unread")==0 && List("unread").GetArrayLength()==0,"静默历史不会出现在未读");
        var original=View().GetProperty("messages").EnumerateArray().First(m=>m.Flag("canQuote")).Int("id");
        var quoted=SeatOnline.Prepare(db,support,Request(quoteId:original));
        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES($p0,'撤销授权')",sender[1..]);
        Check(!View().GetProperty("messages").EnumerateArray().Any(m=>m.Flag("canQuote")),"排除后隐藏群引用入口");
        Reject(()=>SeatOnline.Prepare(db,support,Request(quoted.Operation,quoteId:original),true),"确认前群成员已排除");
        sql.Exec("DELETE FROM crm_excluded WHERE phone=$p0",sender[1..]);
        var approved=Preview();
        Check(approved.Text=="回答一" && Json(approved.Preview()).Text("jid")==jid,"核对目标、正文和群编号");
        var stale=Request(approved.Operation);
        Save([In("another",now-201)]);
        Reject(()=>SeatOnline.Prepare(db,support,stale,true),"预览后又增加历史");
        approved=Preview();
        Draft("回答二");
        Reject(()=>Begin(approved.Operation),"确认前修改草稿");
        Reject(()=>Begin(Guid.NewGuid().ToString("N")),"未经预览直接发送");
        A("room",new {account=vip.Account,role=vip.Role,id=separate,op="read",last=memberView.Int("through")});
        A("room",new {account=vip.Account,role=vip.Role,id=separate,op="draft",text="会员回复"});
        JsonElement MemberRequest(string operation="")=>Json(new {account=vip.Account,role=vip.Role,id=separate,
            jid,through=memberView.Int("through"),expectedDraft="会员回复",operation,confirm=operation!=""});
        approved=Preview();
        var member=SeatOnline.Prepare(db,vip,MemberRequest());
        var sending=Begin(approved.Operation);
        SeatOnline.Finish(db,SeatOnline.Prepare(db,vip,MemberRequest(member.Operation),true),"failed");
        Check(!View().Text("deliveryWarning").Contains("未发出"),"两个席位各自确认，不串用回执");
        Reject(()=>Begin(sending.Operation),"重放确认");
        Check(Draft("更新的草稿").Flag("recovered") && RecoveryCount()==1,"发送期间编辑自动保留原稿");
        var echo=Out("A",sending.Text,3);
        Save([echo]);
        SeatOnline.Finish(db,sending,"sent",new(echo.Id,echo.At,1));
        Save([echo with {Ack=-1}]);
        var preview=List(query:jid)[0];
        Check(preview.Flag("outgoing") && preview.Text("delivery")=="已读" && preview.Text("preview")==sending.Text,
            "群聊末条方向与回执必须对应同一条消息");
        Check(DraftValue()=="更新的草稿" && RecoveryCount()==0 && View().GetProperty("messages").EnumerateArray()
            .Single(m=>m.Flag("outgoing")).Text("delivery")=="已读","回执只前进，轮询先到不重复，保留新稿");
        sending=Begin(Preview().Operation);
        SeatOnline.Finish(db,sending,"failed");
        Check(DraftValue()=="更新的草稿" && View().Text("deliveryWarning").Contains("未发出") && !View().Flag("needsReview"),
            "明确失败后保留草稿");
        sending=Begin(Preview().Operation);
        Reject(()=>SeatOnline.Finish(db,sending,"sent",new("true_"+other.group+"_WRONG",now,null)),"错误群回执");
        SeatOnline.Finish(db,sending,"unknown");
        Check(View().Flag("needsReview") && Preview().UnconfirmedAt!=null,"结果未知须核对");
        Reject(()=>Begin(Preview().Operation),"未知结果禁止重发");
        Draft("另一条内容");
        Reject(()=>Begin(Preview().Operation,"sent"),"不同草稿解除未知结果");
        Check(RecoveryCount()==1,"未知发件原文可通过草稿副本找回");
        Draft("更新的草稿");
        Begin(Preview().Operation,"failed");
        Check(!View().Flag("needsReview") && DraftValue()=="更新的草稿","手机确认未发出后可重试");
        sending=Begin(Preview().Operation);
        long before=sql.Id("SELECT count(*) FROM as_room_message");
        // A fresh connection sees the same interrupted attempt without a replay token.
        using(var reopened=new SqliteConnection(db.ConnectionString))
        {
            reopened.Open();
            var pending=SeatOnline.Prepare(reopened,support,Request());
            Check(pending.UnconfirmedAt!=null,"异常退出后仍明确提示未知结果");
            SeatOnline.Prepare(reopened,support,Request(pending.Operation,"sent"),true,true);
        }
        Check(!View().Flag("needsReview") && DraftValue()=="" &&
            sql.Id("SELECT count(*) FROM as_room_message")==before,"人工核对不伪造平台消息");
        Draft("正常发送");
        sending=Begin(Preview().Operation);
        var sent=Out("B",sending.Text,1);
        SeatOnline.Finish(db,sending,"sent",new(sent.Id,sent.At,1));
        Check(DraftValue()=="" && Save([sent with {Ack=2}])==(0,1,0) && View().GetProperty("messages").EnumerateArray()
            .Single(m=>m.Text("text")=="正常发送").Text("delivery")=="已送达","已确认成功清空同一草稿并跟进回执");
        Draft("撤权前草稿");
        approved=Preview();
        Account(new {code=account,role,operation="revoke",revision=1,confirm=true});
        Reject(()=>Begin(approved.Operation),"确认前撤权");
        Reject(()=>Save([In("after",now)]),"撤权后接收");
        Check(!View().Flag("enabled") && DraftValue()=="撤权前草稿","撤权后历史和原稿只读");
        foreach(string table in new[]{"ws_customer","ws_thread","ws_message","registry_rows","as_pending"})
            Check(sql.Id("SELECT count(*) FROM "+table)==0,"群消息不流入 "+table);
    }
}
