using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Nexus;

public static class MaintenanceChecks
{
    static JsonElement Run(SqliteConnection db,string command,object? args=null) => JsonSerializer.SerializeToElement(
        Maintenance.Run(db,"maintenance."+command,JsonSerializer.SerializeToElement(args??new {})),JsonSerializerOptions.Web);
    static void Ensure(bool condition,string test)
    {
        if (!condition) throw new InvalidOperationException("维护验证失败 · "+test);
    }
    static void Reject(Action action,string test)
    {
        try {action();}
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or InvalidDataException
                                   or SqliteException or FormatException) {return;}
        throw new InvalidOperationException("未阻止 · "+test);
    }
    static void AddIdentity(ModuleDb sql,string account) => Ensure(sql.Exec("""
        INSERT INTO wa_identity(account,generation,phone,session,port,stamp)
        SELECT code,generation,'+12025550198','synthetic',3000,'2026-01-01' FROM maintenance_account
        WHERE code=$p0 AND enabled=1
        """,account)==1,"合成设备归属");

    static void AddProgress(ModuleDb sql,string account) => Ensure(sql.Exec("""
        INSERT INTO wa_sync(account,generation,phone,edge,newest,full_at)
        SELECT code,generation,'+12025550100','synthetic',1710000000,1710000001 FROM maintenance_account
        WHERE code=$p0 AND enabled=1
        """,account)==1,"合成同步进度");

    internal static string PreviousSchema(int version) =>
        (version<13 ? "DROP TABLE wa_waiting_portrait;" : "") +
        (version<12 ? "DROP TABLE wa_waiting_copy; DROP TABLE wa_waiting_unread; DROP TABLE wa_waiting_draft; DROP TABLE wa_waiting_delivery; DROP TABLE wa_waiting_media; DROP TABLE wa_fill_source;" : "") +
        (version<11 ? "DROP TABLE wa_reaction; DROP TABLE wa_incoming;" : "") +
        (version<10 ? "DROP TABLE wa_change;" : "") +
        (version<9 ? "DROP TABLE seat_media;" : "") +
        (version<8 ? """
            DROP TRIGGER ws_recency_insert;
            DROP TRIGGER ws_recency_update;
            DROP TABLE ws_recency;
            DROP TABLE wa_pending_ack;
            """ : "") +
        (version<7 ? "DROP TABLE seat_delivery; DROP TABLE seat_seen; DROP TABLE seat_link; DROP INDEX seat_time;" : "") +
        (version<6 ? "DROP TABLE wa_sync; DROP TABLE wa_delivery;" : "") +
        (version<5 ? "DROP TABLE wa_identity;" : "") +
        (version<4 ? "DROP TABLE ws_recovered_draft; DROP TABLE auto_failed_packet; DROP TABLE auto_receipt; DROP TABLE maintenance_upgrade;" : "") +
        (version<3 ? "DROP TABLE as_draft_file; DROP TABLE crm_duplicate;" : "") +
        $"PRAGMA user_version={version};";

    static void AddWaiting(ModuleDb sql,string account) => sql.Exec("""
        INSERT INTO as_pending(id,account,phone,external,stamp,outgoing,body,archived)
            VALUES(11,$p0,'+12025550166','wa:document','2025-01-02 12:15',0,'[附件]',0),
                  (12,$p0,'+12025550166','wa:answer','2025-01-02 12:16',0,'教师',0);
        INSERT INTO wa_waiting_unread(pending) VALUES(11);
        INSERT INTO wa_waiting_media(pending,filename,attachment) VALUES(11,'received.txt',X'4869');
        INSERT INTO wa_fill_source(pending,generation,auto_fill) VALUES(12,1,1);
        INSERT INTO wa_waiting_draft(account,peer,generation,body,token,filename,attachment)
            VALUES($p0,'+12025550166',1,'未发回复','test','reply.txt',X'4F4B');
        INSERT INTO wa_waiting_delivery(operation,account,peer,generation,digest,phase)
            VALUES('waiting-op',$p0,'+12025550166',1,'waiting-digest','sending');
        """,account);

    static bool WaitingRestored(ModuleDb sql,bool portable) => sql.Id("""
        SELECT count(*) FROM wa_waiting_draft d JOIN wa_waiting_delivery r USING(account,peer,generation)
        WHERE d.body='未发回复' AND d.token='test' AND d.filename='reply.txt' AND d.attachment=X'4F4B'
          AND r.operation='waiting-op' AND r.digest='waiting-digest' AND r.phase='unknown'
          AND EXISTS (SELECT 1 FROM wa_waiting_unread WHERE pending=11)
          AND EXISTS (SELECT 1 FROM wa_waiting_media WHERE pending=11 AND filename='received.txt' AND attachment=X'4869')
          AND EXISTS (SELECT 1 FROM wa_fill_source WHERE pending=12 AND generation=1 AND auto_fill=$p0)
        """,!portable)==1;

    const string Pixel="data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    static long AddPortrait(ModuleDb sql,string account,long generation=1) => sql.Id("""
        INSERT INTO wa_waiting_portrait(account,peer,generation,photo) VALUES($p0,'+12025550166',$p1,$p2) RETURNING id
        """,account,generation,Pixel);
    static bool HasPortrait(ModuleDb sql,string account,long id) => sql.Id("""
        SELECT count(*) FROM wa_waiting_portrait WHERE account=$p0 AND peer='+12025550166' AND generation=1 AND photo=$p1 AND id=$p2
        """,account,Pixel,id)==1;

    static void PortraitLifecycle()
    {
        using var db=DesktopSession.Connect(":memory:","",true);
        try
        {
            var sql=new ModuleDb(db);
            void Change(string code,string operation,int revision=0) =>
                Run(db,"account",new{code,role="assistant",operation,binding="助理"+code,scope="all",confirm=true,revision});
            sql.Exec("INSERT INTO ws_account(code) VALUES('A')");
            long old=AddPortrait(sql,"A",0);
            Change("A","bind");
            Change("B","bind");
            long first=AddPortrait(sql,"A"),second=AddPortrait(sql,"B");
            Ensure(old<first && first<second,"重新绑定不保留待关联头像或复用编号");
            Reject(()=>AddPortrait(sql,"A"),"同一助理同一号码重复缓存头像");
            string id=Run(db,"backup").Text("id");
            Change("A","revoke",1);
            Ensure(sql.Id("SELECT count(*) FROM wa_waiting_portrait")==1 && HasPortrait(sql,"B",second),"撤权仅清理本账号的待关联头像");
            Change("B","delete",1);
            Ensure(sql.Id("SELECT count(*) FROM wa_waiting_portrait")==0,"删除账号清理待关联头像");
            Run(db,"restore",new{id,preview=Preview(db,id),confirm=Confirm});
            Ensure(HasPortrait(sql,"A",first) && HasPortrait(sql,"B",second) &&
                sql.Id("SELECT seq FROM sqlite_sequence WHERE name='wa_waiting_portrait'")==second,"本机快照还原头像及编号");
        }
        finally {Maintenance.Close(db);}
    }

    static void AddDirectory(SqliteConnection db)
    {
        const string account="D",phone="+12025550100";
        Run(db,"account",new {code=account,role="assistant",operation="bind",binding="目录助理",scope="all",transport="device"});
        using var tx=db.BeginTransaction();
        var sql=new ModuleDb(db,tx);
        sql.Exec("""
            INSERT INTO wa_identity(account,generation,phone,session,port,stamp)
                VALUES('D',1,'+12025550199','device',0,'2026-01-01');
            INSERT INTO as_auth(account,archive) VALUES('D',1);
            INSERT INTO ws_customer(name,phone,city,job,years,group_name,created_day)
                VALUES('已匹配','+12025550101','','','','','2025-01-01');
            """);
        // A prior WAHA cursor for the same peer must not hide the empty direct chat.
        AddProgress(sql,account);
        Ensure(Workspace.SavePrivateDirectory(sql,account,1,[(phone,1710000002L),("+12025550101",1710000003L)]) &&
            Workspace.HasDirectory(sql,account,phone),"已有同步游标时也能保存同号空会话");
        Workspace.WaitingDraft(sql,JsonSerializer.SerializeToElement(new {
            account,phone,generation=1,expectedDraft="",expectedFile="",text="目录草稿"
        }));
        sql.Exec("""
            INSERT INTO wa_waiting_delivery(operation,account,peer,generation,digest,phase)
                VALUES('directory-op',$p0,$p1,1,'directory-digest','sending')
            """,account,phone);
        tx.Commit();
    }

    static bool DirectoryRestored(ModuleDb sql) => sql.Id("SELECT count(*) FROM wa_sync")==2 && sql.Id("""
        SELECT count(*) FROM wa_sync w JOIN wa_waiting_draft d USING(account,generation)
        JOIN wa_waiting_delivery r USING(account,generation,peer)
        WHERE w.account='D' AND w.generation=1 AND w.phone='directory:'||d.peer AND d.peer='+12025550100'
          AND w.edge='device:directory' AND w.newest=1710000002 AND w.full_at=0 AND d.body='目录草稿'
          AND r.operation='directory-op' AND r.digest='directory-digest' AND r.phase='unknown'
          AND NOT EXISTS(SELECT 1 FROM as_pending WHERE account='D')
        """)==1 && sql.Id("""
        SELECT count(*) FROM ws_thread t JOIN ws_customer c ON c.id=t.customer
        JOIN ws_recency x ON x.thread=t.id JOIN wa_sync w ON w.account=t.account AND w.phone='directory:'||c.phone
        WHERE t.account='D' AND c.phone='+12025550101' AND t.last_message IS NULL AND x.message=0
          AND w.generation=1 AND w.edge='device:thread:'||t.id AND w.full_at=0
          AND x.stamp=datetime(1710000003,'unixepoch','localtime')
        """)==1;

    static void AddSeat(SqliteConnection db)
    {
        Run(db,"account",new {code="V7",role="vip",operation="bind",binding="测试席位",scope="all",transport="waha"});
        new ModuleDb(db).Exec("""
            INSERT INTO as_room(id,account,generation,name,draft) VALUES(1,'V7',1,'合成群','未发群稿');
            INSERT INTO as_room_message(id,room,outgoing,sender,body,stamp) VALUES(1,1,1,'V7','原文','2026-01-01');
            INSERT INTO seat_link(room,account,generation,jid,title,edge,full_at)
                VALUES(1,'V7',1,'123456789@g.us','合成群','old-edge',1710000001);
            INSERT INTO seat_seen(room,external,message,ack,quiet) VALUES(1,'historic',1,2,1);
            INSERT INTO as_room_message(id,room,outgoing,sender,body,stamp) VALUES(2,1,0,'成员','[附件] 资料.txt','2026-01-02');
            INSERT INTO seat_media VALUES(2,'资料.txt',X'6869');
            INSERT INTO seat_delivery(operation,room,digest,phase,stamp,message)
                VALUES('pending',1,'outgoing','sending','2026-01-02',NULL),('done',1,'previous','sent','2026-01-01',1);
            """);
    }

    static bool SeatRestored(ModuleDb sql)=>sql.Id("""
        SELECT count(*) FROM seat_link l JOIN as_room r ON r.id=l.room
        JOIN seat_seen s ON s.room=l.room JOIN seat_delivery d ON d.room=l.room AND d.message=s.message
        WHERE l.jid='123456789@g.us' AND l.edge='' AND l.full_at=0 AND r.draft='未发群稿'
          AND EXISTS (SELECT 1 FROM seat_media WHERE message=2 AND filename='资料.txt' AND attachment=X'6869')
          AND s.external='historic' AND s.ack=2 AND s.quiet=1 AND d.operation='done' AND d.phase='sent'
          AND EXISTS (SELECT 1 FROM seat_delivery WHERE room=l.room AND operation='pending' AND phase='unknown')
        """)==1;

    private const string Confirm="恢复当前工作区";
    private static string Preview(SqliteConnection db,string id) =>
        Run(db,"preview",new {id}).GetProperty("preview").GetString()!;
    public static void Run(SqliteConnection db)
    {
        var sql=new ModuleDb(db);
        JsonElement Api(string name,object? args=null) => Run(db,name,args);
        void Change(string code,string role,string operation,int revision=0,string scope="all") =>
            Api("account",new{code,role,operation,revision,scope,binding="名称"+code,confirm=true});

        try
        {
            sql.Exec("""
                INSERT INTO ws_account(code) VALUES('A');
                INSERT INTO as_auth(account,archive,model,media) VALUES('A',1,1,1);
                INSERT INTO as_request(account,mode,prompt,context,answer,status,model)
                    VALUES('A','本机测试','','','','待接入','');
                """);
            Reject(()=>Api("account",new {code="A",role="assistant",operation="bind",binding="错误的设备"}),"已有助理首次绑定必须确认同一账号");
            Change("A","assistant","bind");
            Ensure(sql.Id("SELECT archive+model+media FROM as_auth WHERE account='A'")==0 &&
                Equals(sql.Scalar("SELECT status FROM as_request"),"已撤销"),"首次绑定不沿用旧授权");
            sql.Exec("DELETE FROM as_request; DELETE FROM as_auth");
            Change("V","vip","bind");
            Change("K","support","bind");
            Change("T","third","bind");
            Api("account",new {code="T",role="third",operation="rename",nickname="回访",revision=1});
            Ensure(Maintenance.Generation(sql,"T")==1 && Equals(
                sql.Scalar("SELECT nickname FROM maintenance_account WHERE code='T'"),"回访"),"三方改名保留身份");
            Maintenance.RequireReceiver(sql,"T","third");
            Reject(()=>Maintenance.RequireReceiver(sql,"T","assistant"),"三方接入普通私聊");
            Change("","monitor","bind");
            Reject(()=>Change("V","assistant","bind",1),"跨用途复用");
            Reject(()=>Change("","monitor","bind",1),"第二个监控号");
            Reject(()=>Maintenance.RequireReceiver(sql,"K","assistant"),"客服接入私聊");
            Maintenance.RequireReceiver(sql,"A","assistant");
            AddProgress(sql,"");
            Change("","monitor","revoke",1);
            Ensure(sql.Id("SELECT count(*) FROM wa_sync WHERE account=''")==0,"撤销绑定时清除同步进度");
            Reject(()=>Maintenance.RequireReceiver(sql,"","monitor"),"已撤权接收");
            Change("","monitor","bind",2);
            Ensure(Maintenance.Generation(sql,"")==3,"监控世代隔离");
            Change("A","assistant","scope",1,"none");
            Reject(()=>Maintenance.RequireReceiver(sql,"A","assistant"),"未授权接收");
            Reject(()=>Change("A","assistant","scope",1),"旧版本设置");
            Change("A","assistant","scope",2);
            Change("A","assistant","reconnect",3);
            Api("exclude",new {phone="+12025550100",reason="测试"});
            Reject(()=>Maintenance.RequireReceiver(sql,"A","assistant","+1 202 555 0100"),"已排除号码接收");
            Ensure(Api("excluded").GetProperty("total").GetInt32()==1,"全局排除");
            Api("exclude",new {phone="+12025550100",remove=true});
            Maintenance.RequireReceiver(sql,"A","assistant","+12025550100");
            sql.Exec("""
                INSERT INTO ws_customer(id,name,phone,city,job,years,group_name,created_day)
                VALUES(1,'甲','+12025550100','','','','','2020-01-01'),(2,'乙','+12025550101','','','','','2020-01-01'),
                  (3,'丙','+12025550102','','','','','2020-01-01'),(4,'丁','+12025550103','','','','','2020-01-01');
                UPDATE ws_origin SET source='初次渠道' WHERE customer=1;
                INSERT INTO ws_thread(id,customer,account,last_message) VALUES(1,1,'A',1),(2,2,'A',2),(3,3,'A',3),(4,4,'A',5);
                INSERT INTO ws_message VALUES(1,1,1,'原文','译文','2020-01-01 12:15'),
                   (2,2,0,'事实','','2020-01-01 12:15'),(3,3,0,'文件','','2020-01-01 12:15'),
                   (4,4,0,'旧消息','','2020-01-01 12:15'),(5,4,0,'新消息','','2025-01-01 12:15');
                INSERT INTO ws_review(thread,field,suggestion,keyword,answer) VALUES(2,'job','测试','职业',2);
                INSERT INTO as_meta(message,attachment) VALUES(3,X'001122FF');
                INSERT INTO as_auth(account,archive,model,media) VALUES('A',1,1,1);
                INSERT INTO as_request(account,mode,prompt,context,answer,status,model) VALUES('A','测试','','','','待接入','');
                INSERT INTO ws_entry(customer,kind,title,day,status) VALUES(1,'测试','保留','2020-01-01','登记');
                """);
            var criteria=new{account="A",cutoff="2022-01-01"};
            Reject(()=>Api("retention",criteria),"未停用清理");
            AddIdentity(sql,"T");
            Reject(()=>AddIdentity(sql,"K"),"同一个号码同时属于两个账号");
            AddProgress(sql,"A");
            AddSeat(db);
            sql.Exec("""
                INSERT INTO wa_delivery(operation,thread,account,peer,digest,phase,message,ack)
                VALUES ('sending-op',1,'A','+12025550100','sample','sending',NULL,NULL),
                       ('sent-op',1,'A','+12025550100',NULL,'sent',1,2);
                INSERT INTO as_pending(id,account,phone,external,stamp,outgoing,body,archived)
                    VALUES(1,'A','+12025550104','wa:pending','2025-01-02 12:15',1,'待关联回复',0);
                INSERT INTO wa_pending_ack VALUES(1,3);
                INSERT INTO wa_change(pending,kind,changed_at) VALUES(1,'edit',1710000000);
                INSERT INTO as_pending(id,account,phone,external,stamp,outgoing,body,archived,message)
                    VALUES(2,'A','+12025550100','wa:sent','2020-01-01 12:15',1,'',0,1),
                          (3,'A','+12025550101','wa:received','2020-01-01 12:15',0,'',0,2);
                INSERT INTO wa_incoming VALUES(3);
                INSERT INTO wa_reaction VALUES(2,0,'👍',1710000000234),(2,1,'',1710000000567);
                UPDATE ws_recency SET stamp='stale' WHERE thread=4;
                """);
            var id=Api("backup").GetProperty("id").GetString()!;
            sql.Exec("DELETE FROM wa_change WHERE pending=1");
            var stale=Preview(db,id);
            Change("A","assistant","pause",4);
            Ensure(sql.Id("SELECT archive+model+media FROM as_auth WHERE account='A'")==0 &&
                Equals(sql.Scalar("SELECT status FROM as_request"),"已撤销"),"停用时撤权");
            Reject(()=>Api("restore",new{id,preview=stale,confirm=Confirm}),"陈旧备份预览");
            Ensure(Api("retention",criteria).GetProperty("counts").GetProperty("eligible").GetInt32()==0,
                "保留含在线回应的会话");
            sql.Exec("UPDATE wa_reaction SET emoji='' WHERE pending=2");
            sql.Exec("INSERT INTO as_draft_file VALUES(1,'test.pdf',X'0102','token')");
            Ensure(Api("retention",criteria).GetProperty("counts").GetProperty("eligible").GetInt32()==0,
                "保留含附件草稿的会话");
            sql.Exec("DELETE FROM as_draft_file");
            var preview=Api("retention",criteria);
            Ensure(preview.GetProperty("counts").GetProperty("eligible").GetInt32()==1,"保护附件、补档和未到期会话");
            var token=preview.GetProperty("token").GetString();
            Reject(()=>Api("clear",new{criteria.account,criteria.cutoff,token,confirm="清理"}),"清理缺少确认");
            Api("clear",new{criteria.account,criteria.cutoff,token,confirm="清理聊天原文"});
            Ensure(sql.Id("SELECT count(*) FROM wa_reaction")==0,"清理已移除的回应");
            Ensure(sql.Id("SELECT count(*) FROM ws_message WHERE body='' AND translation=''")==1 &&
                sql.Id("SELECT count(*) FROM ws_message")==5 && sql.Id("SELECT count(*) FROM ws_entry")==1,"原文清理及身份保留");
            Ensure(Api("logs",new{account="A",search="清理历史"}).GetProperty("total").GetInt32()==1,"账号日志筛选");
            Ensure(Api("links",new{search="甲"}).GetProperty("total").GetInt32()==1,"档案链路");
            Ensure(Api("health").GetProperty("integrity").GetBoolean(),"完整性检查");
            sql.Exec("CREATE TEMP TRIGGER failure AFTER INSERT ON ws_customer BEGIN SELECT RAISE(ABORT,'rollback'); END;");
            Reject(()=>Api("restore",new{id,preview=Preview(db,id),confirm=Confirm}),"中途写入失败");
            Ensure(sql.Id("SELECT count(*) FROM ws_message WHERE body=''")==1 && sql.Id("SELECT count(*) FROM ws_customer")==4 &&
                sql.Id("SELECT count(*) FROM wa_identity")==1 &&
                sql.Id("SELECT count(*) FROM seat_delivery WHERE phase='sending'")==1,"失败原子回退");
            sql.Exec("DROP TRIGGER temp.failure");
            var restored=Api("restore",new{id,preview=Preview(db,id),confirm=Confirm});
            Ensure(Equals(sql.Scalar("SELECT body FROM ws_message WHERE id=1"),"原文") &&
                Equals(sql.Scalar("SELECT hex(attachment) FROM as_meta"),"001122FF") &&
                sql.Id("SELECT count(*) FROM sqlite_sequence WHERE name='ws_entry'")==1,"备份保留正文、附件及递增序号");
            Ensure(sql.Id("SELECT full_at FROM wa_sync WHERE account='A'")==1710000001 &&
                sql.Id("SELECT ack FROM wa_delivery WHERE operation='sent-op' AND phase='sent'")==2 &&
                sql.Id("SELECT count(*) FROM wa_delivery WHERE phase='unknown' AND digest='sample'")==1,
                "本机恢复保留同步边界与平台回执，未确认发送不得重放");
            Ensure(sql.Id("SELECT ack FROM wa_pending_ack WHERE pending=1")==3 &&
                sql.Id("SELECT changed_at FROM wa_change WHERE pending=1 AND kind='edit' AND preserved=0")==1710000000 &&
                Equals(sql.Scalar("SELECT stamp FROM ws_recency WHERE thread=4 AND message=5"),"2025-01-01 12:15"),
                "恢复暂存回执和消息变更并以会话末条重建时间索引");
            Ensure(sql.Id("SELECT count(*) FROM wa_incoming WHERE pending=3")==1 &&
                sql.Id("SELECT at FROM wa_reaction WHERE pending=2 AND mine=0 AND emoji='👍'")==1710000000234 &&
                sql.Id("SELECT at FROM wa_reaction WHERE pending=2 AND mine=1 AND emoji=''")==1710000000567,
                "恢复设备来信来源、双向回应和已移除时间");
            Ensure(SeatRestored(sql),"本机恢复保留群标识、群稿和回执，清空同步进度并挂起未确认发送");
            Ensure(Equals(sql.Scalar("SELECT source FROM ws_origin WHERE customer=1"),"初次渠道") &&
                sql.Id("SELECT count(*) FROM sqlite_schema WHERE type='trigger' AND name='ws_origin_insert'")==1,
                "来源历史和触发器保留");
            Reject(()=>Maintenance.RequireReceiver(sql,"A","assistant"),"恢复后越权接收");
            Ensure(sql.Id("SELECT background FROM auto_config")==0 && sql.Id("SELECT count(*) FROM wa_identity")==0,
                "恢复后后台任务暂停，设备归属须重新核对");
            var before=restored.GetProperty("fallback").GetString()!;
            Api("restore",new{id=before,preview=Preview(db,before),confirm=Confirm});
            Ensure(Equals(sql.Scalar("SELECT body FROM ws_message WHERE id=1"),""),"回退到还原前副本");
            LocalActivity(sql,db);
            Api("schedule",new{minutes=15,copies=1});
            Ensure(Api("tick").GetProperty("created").GetBoolean() && !Api("tick").GetProperty("created").GetBoolean(),"定时备份间隔");
            sql.Exec("UPDATE maintenance_state SET last=0");
            Api("tick");
            var list=Api("backups").GetProperty("rows").EnumerateArray().ToList();
            Ensure(list.Count(x=>x.GetProperty("kind").GetString()=="auto")==1 &&
                list.Any(x=>x.GetProperty("id").GetString()==id),"仅轮替自动快照");
        }
        finally {Maintenance.Close(db);}
        PortraitLifecycle();
        for(int version=2;version<DesktopSession.SchemaVersion;version++) OlderBackup(version);
        Disk();
        ResetWorkspace();
        ConcurrentRestore();
    }

    private static void LocalActivity(ModuleDb sql,SqliteConnection db)
    {
        sql.Exec("""
            INSERT INTO auto_batch(account,generation,digest,file,folder,stamp,state,reason,attempts,started,ended)
              VALUES('A',1,'hash-xyz','sample.csv','private-folder','2025-02-02 05:00','失败','格式错误',2,'05:00','05:01');
            INSERT INTO as_request(thread,account,mode,prompt,context,answer,status,model)
              VALUES(1,'A','测试模式','private-prompt','private-context','private-answer','待接入','private-model');
            INSERT INTO ws_task(id,customer,title,due,status,result) VALUES(1,1,'回访','2025-04-05','已完成','核对完毕');
            INSERT INTO auto_run(rule,origin,task,source) VALUES(1,'local',1,'客户回访');
            INSERT INTO ws_ledger_log(customer,task,verb,detail) VALUES(1,1,'完成跟进','回访');
            """);
        JsonElement Logs(object filter)=>Run(db,"logs",filter);
        var batch=Logs(new {account="A",category="batch",result="失败",batchId=1,verb="接收",
            from="2025-02-02",to="2025-02-02",search="HASH-XYZ"});
        var row=batch.GetProperty("rows")[0];
        Ensure(row.GetProperty("attempts").GetInt32()==2 && row.GetProperty("generation").GetInt32()==1 &&
            row.GetProperty("detail").GetString()!.Contains("格式错误") && !batch.GetRawText().Contains("private-folder"),"接收批次筛选");
        Ensure(Logs(new {category="batch",account=""}).GetProperty("total").GetInt32()==0,"监控号日志隔离");
        int request=(int)sql.Id("SELECT max(id) FROM as_request");
        var activity=Logs(new {customerId=1,requestId=request,threadId=1,result="待接入",search="甲"});
        Ensure(activity.GetProperty("rows")[0].GetProperty("kind").GetString()=="request" &&
            !activity.GetRawText().Contains("private-"),"助手记录隐藏私聊内容");
        Ensure(Logs(new {taskId=1}).GetProperty("total").GetInt32()==3 &&
            Logs(new {taskId=1,ruleId=1,result="已创建"}).GetProperty("total").GetInt32()==1 &&
            Logs(new {taskId=1,result="已完成",search="核对完毕"}).GetProperty("total").GetInt32()==1,"跟进任务与来源关联");
        var history=Logs(new {taskId=1,mode="audit"});
        Ensure(history.Int("total")==2 && Logs(new {taskId=1,mode="snapshot"}).Int("total")==1,"审计历史与当前任务状态分开");
        Reject(()=>Logs(new {mode="diagnostic"}),"未开放的运行诊断");
        var export=new {taskId=1,mode="audit",revision=history.Text("revision"),export=true};
        Ensure(Logs(export).GetProperty("rows").GetArrayLength()==2,"按相同版本导出操作历史");
        sql.Log("复核","核对数据变更");
        Reject(()=>Logs(export),"导出时资料已变更");
        Ensure(Logs(new {taskId=1,offset=1}).GetProperty("rows").GetArrayLength()==2,"任务日志翻页");
        Reject(()=>Logs(new {from="2025-02-30"}),"错误日志日期");
        Reject(()=>Logs(new {to="2025-01-01",from="2025-01-02"}),"颠倒日志日期");
    }

    private static void OlderBackup(int version)
    {
        using var db=DesktopSession.Connect(":memory:","",true);
        try
        {
            var sql=new ModuleDb(db);
            sql.Exec(PreviousSchema(version)+"""
                INSERT INTO ws_account(code) VALUES('A');
                INSERT INTO ws_customer(id,name,phone,city,job,years,group_name,created_day)
                  VALUES(1,'旧客户','+12025550100','','','','','2020-01-01');
                INSERT INTO ws_thread(id,customer,account) VALUES(1,1,'A');
                """);
            string id=Run(db,"backup").GetProperty("id").GetString()!;
            sql.Exec(DesktopSession.Upgrade(version));
            AddSeat(db);
            long portrait=AddPortrait(sql,"A");
            sql.Exec("""
                UPDATE ws_customer SET name='新客户';
                INSERT INTO as_draft_file VALUES(1,'test.pdf',X'0011','token');
                INSERT INTO crm_batch(id,verb) VALUES(1,'测试');
                INSERT INTO crm_duplicate(batch,customer,phone,name,sheet,line) VALUES(1,1,'+12025550100','测试','客户',2);
                """);
            bool Original()=>HasPortrait(sql,"A",portrait) && Equals(sql.Scalar("SELECT hex(attachment) FROM as_draft_file"),"0011") &&
                sql.Id("SELECT count(*) FROM crm_duplicate")==1 && Equals(sql.Scalar("SELECT name FROM ws_customer"),"新客户");
            var plan=Run(db,"preview",new{id});
            Ensure(plan.GetProperty("version").GetInt32()==version && plan.GetProperty("current").GetInt32()==DesktopSession.SchemaVersion &&
                plan.GetProperty("before").GetProperty("draftFiles").GetInt32()==1 &&
                plan.GetProperty("after").GetProperty("duplicates").GetInt32()==0,"旧版本快照预览");
            sql.Exec("CREATE TEMP TRIGGER failure AFTER INSERT ON ws_customer BEGIN SELECT RAISE(ABORT,'rollback'); END;");
            JsonElement Restore(string snapshot)=>Run(db,"restore",new{id=snapshot,preview=Preview(db,snapshot),confirm=Confirm});
            Reject(()=>Restore(id),"旧版本中途失败");
            Ensure(Original() && sql.Id("SELECT count(*) FROM seat_link")==1,"旧版本恢复失败保留新版资料");
            sql.Exec("DROP TRIGGER temp.failure");
            string fallback=Restore(id).GetProperty("fallback").GetString()!;
            Ensure(sql.Id("PRAGMA user_version")==DesktopSession.SchemaVersion && sql.Id("SELECT count(*) FROM as_draft_file")==0 &&
                sql.Id("SELECT count(*) FROM crm_duplicate")==0 &&
                sql.Id("SELECT count(*) FROM seat_link")==0 &&
                sql.Id("SELECT count(*) FROM seat_media")==0 &&
                sql.Id("SELECT count(*) FROM ws_recency WHERE thread=1 AND stamp='' AND message=0")==1 &&
                sql.Id("SELECT count(*) FROM wa_pending_ack")==0 && sql.Id("SELECT count(*) FROM wa_change")==0 &&
                sql.Id("SELECT count(*) FROM wa_incoming")==0 && sql.Id("SELECT count(*) FROM wa_reaction")==0 &&
                sql.Id("SELECT count(*) FROM wa_waiting_draft")==0 && sql.Id("SELECT count(*) FROM wa_waiting_delivery")==0 &&
                sql.Id("SELECT count(*) FROM wa_waiting_media")==0 && sql.Id("SELECT count(*) FROM wa_fill_source")==0 &&
                sql.Id("SELECT count(*) FROM wa_waiting_portrait")==0 &&
                Equals(sql.Scalar("SELECT name FROM ws_customer"),"旧客户"),"恢复旧版本后沿用新版结构");
            Restore(fallback);
            Ensure(Original() && SeatRestored(sql),"旧版本恢复可回退");
            sql.Exec($"PRAGMA user_version={DesktopSession.SchemaVersion+1}");
            string future=Run(db,"backup").GetProperty("id").GetString()!;
            sql.Exec($"PRAGMA user_version={DesktopSession.SchemaVersion}");
            Reject(()=>Preview(db,future),"未知版本快照");
            sql.Exec("PRAGMA user_version=6");
            string mismatch=Run(db,"backup").Text("id");
            sql.Exec($"PRAGMA user_version={DesktopSession.SchemaVersion}");
            Reject(()=>Preview(db,mismatch),"含新版席位表的伪 v6 快照");
            Ensure(Original() && SeatRestored(sql),"不兼容快照不修改本机资料");
        }
        finally {Maintenance.Close(db);}
    }

    private static void Version4Snapshot(string file,string password)
    {
        string id;
        using(var existing=DesktopSession.Connect(file,password,true))
        {
            new ModuleDb(existing).Exec(PreviousSchema(4)+"""
                INSERT INTO maintenance_upgrade(previous,current,stamp) VALUES(2,4,'2026-01-01');
                INSERT INTO ws_recovered_draft VALUES(1,'token','chat',1,'A',1,0,'待恢复','2026-01-01');
                INSERT INTO auto_batch(id,account,generation,digest,file,folder,stamp) VALUES(1,'A',0,'hash','in.json','','2026-01-01');
                INSERT INTO auto_receipt VALUES('A',0,'test',1,3,3,'synthetic',1);
                """);
            id=Run(existing,"backup").Text("id");
        }
        using var db=DesktopSession.Connect(file,password,false);
        var sql=new ModuleDb(db);
        var history=Run(db,"upgradeReport").GetProperty("升级记录");
        Ensure(history.GetArrayLength()==2 && history[0].Int("previous")==4 && history[0].Int("current")==DesktopSession.SchemaVersion &&
            history[1].Int("previous")==2 && history[1].Int("current")==4,"跨版本保留已有升级历史");
        sql.Exec("DELETE FROM auto_receipt; DELETE FROM ws_recovered_draft");
        Run(db,"restore",new{id,preview=Preview(db,id),confirm=Confirm});
        Ensure(sql.Id("SELECT last_seq FROM auto_receipt")==3 && Equals(sql.Scalar("SELECT body FROM ws_recovered_draft"),"待恢复") &&
            Run(db,"upgradeReport").GetProperty("升级记录").GetRawText()==history.GetRawText(),"v4 恢复保留回执、冲突草稿及本机升级记录");
    }

    private static void Version12Snapshot(string file,string password)
    {
        string id;
        using(var previous=DesktopSession.Connect(file,password,true))
        {
            Run(previous,"account",new{code="A",role="assistant",operation="bind",binding="测试助理",scope="all"});
            var old=new ModuleDb(previous);
            old.Exec(PreviousSchema(12));
            AddWaiting(old,"A");
            id=Run(previous,"backup").Text("id");
        }
        using var db=DesktopSession.Connect(file,password,false);
        var sql=new ModuleDb(db);
        Ensure(sql.Id("PRAGMA user_version")==DesktopSession.SchemaVersion && sql.Id("SELECT count(*) FROM wa_waiting_portrait")==0 &&
            Equals(sql.Scalar("SELECT body FROM wa_waiting_draft"),"未发回复"),"v12 升级保留原草稿并创建空头像表");
        string path=Directory.GetFiles(Path.GetDirectoryName(file)!,Path.GetFileName(file)+".v12-*.db").Single();
        using(var original=new SqliteConnection(new SqliteConnectionStringBuilder
            {DataSource=path,Password=password,Pooling=false,Mode=SqliteOpenMode.ReadOnly}.ToString()))
        {
            original.Open();
            var saved=new ModuleDb(original);
            Ensure(saved.Id("PRAGMA user_version")==12 && saved.Id("SELECT count(*) FROM sqlite_schema WHERE name='wa_waiting_portrait'")==0 &&
                Equals(saved.Scalar("SELECT phase FROM wa_waiting_delivery"),"sending"),"升级前加密副本保留 v12 结构与发送状态");
        }
        AddPortrait(sql,"A");
        Run(db,"restore",new{id,preview=Preview(db,id),confirm=Confirm});
        Ensure(WaitingRestored(sql,portable:false) && sql.Id("SELECT count(*) FROM wa_waiting_portrait")==0,"v12 备份恢复待关联资料并清除新版头像");
    }

    private static void Disk()
    {
        var folder=Directory.CreateTempSubdirectory("ws-maint-");
        try
        {
            string NewKey()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            string password=NewKey(),localKey=NewKey();
            using var source=DesktopSession.Connect(Path.Combine(folder.FullName,"test.db"),localKey,true);
            new ModuleDb(source).Exec("INSERT INTO ws_account(code) VALUES('encrypted-marker-verify')");
            var id=Run(source,"backup").GetProperty("id").GetString()!;
            string file=Directory.EnumerateFiles(folder.FullName,"*.wsbackup",SearchOption.AllDirectories).Single();
            byte[] bytes=File.ReadAllBytes(file);
            Ensure(!bytes.AsSpan().StartsWith("SQLite format 3"u8) &&
                !Encoding.UTF8.GetString(bytes).Contains("encrypted-marker-verify"),"磁盘快照保密");
            File.WriteAllText(file+"-wal","unverified");
            Reject(()=>Preview(source,id),"快照含未签名附加页");
            File.Delete(file+"-wal");
            Run(source,"restore",new{id,preview=Preview(source,id),confirm=Confirm});
            bytes[bytes.Length/2]^=1;
            File.WriteAllBytes(file,bytes);
            Reject(()=>Preview(source,id),"快照摘要错误");
            var view=new ModuleDb(source);
            view.Exec("""
                INSERT INTO crm_batch(id,verb,count) VALUES(1,'客户导入',1);
                INSERT INTO crm_issue(batch,source,reason) VALUES(1,'private-content','待核对');
                """);
            var report=Run(source,"importReport");
            Ensure(report.GetProperty("导入批次")[0].GetProperty("待复核").GetInt32()==1 &&
                !report.GetRawText().Contains("private-content"),"导入报告汇总且不带原始数据");
            var installation=Run(source,"upgradeReport");
            Ensure(installation.GetProperty("操作").GetString()=="新建" &&
                installation.GetProperty("升级前副本")[1].GetProperty("数量").GetInt32()==0,"新建报告");
            string sample=source.DataSource+".v2-"+Guid.NewGuid().ToString("N")+".db";
            File.Copy(file,sample);
            File.Copy(file,source.DataSource+".v2-not-a-copy.db");
            File.Copy(file,sample.Replace(".v2-",".v02-"));
            File.Copy(file,sample.Replace(".v2-",".v10-"));
            File.Copy(file,sample.Replace(".v2-",$".v{DesktopSession.SchemaVersion}-"));
            File.Copy(file,Path.Combine(folder.FullName,"other.db.v2-"+Guid.NewGuid().ToString("N")+".db"));
            var upgrades=Run(source,"upgradeReport");
            Ensure(upgrades.GetProperty("升级前副本")[1].GetProperty("数量").GetInt32()==1 &&
                upgrades.GetProperty("升级前副本")[9].GetProperty("数量").GetInt32()==1 &&
                upgrades.GetProperty("副本清单").GetArrayLength()==2 &&
                !upgrades.GetRawText().Contains(folder.Name),"升级报告限定当前资料库同名副本且不含路径");
            string chosen=folder.CreateSubdirectory("selected").FullName;
            if (OperatingSystem.IsMacOS() && (chosen.StartsWith("/var/") || chosen.StartsWith("/tmp/")))
                chosen="/private"+chosen;
            Reject(()=>Run(source,"directory",new {folder=chosen}),"缺少目录确认");
            Reject(()=>Run(source,"directory",new {folder="../backup",authorize=true}),"相对目录");
            Run(source,"directory",new {folder=chosen,authorize=true});
            Ensure(Run(source,"backups").GetProperty("rows").GetArrayLength()==0,"不混入默认目录副本");
            Run(source,"schedule",new {minutes=15,copies=1});
            using (File.Open(source.DataSource+".rotation",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
            {
                var waiting=Run(source,"tick");
                Ensure(!waiting.GetProperty("created").GetBoolean() && waiting.GetProperty("busy").GetBoolean() &&
                    view.Id("SELECT last FROM maintenance_state")==0,"另一窗口正在轮替时跳过且不推进备份时间");
            }
            Ensure(Run(source,"tick").GetProperty("created").GetBoolean() &&
                !Run(source,"tick").GetProperty("created").GetBoolean(),"轮替锁释放后补建一次");
            string snapshot=Directory.EnumerateFiles(chosen,"*.wsbackup",SearchOption.AllDirectories).Single();
            string unknown=snapshot.Replace("-auto-","-manual-");
            File.Copy(snapshot,unknown);
            Reject(()=>Preview(source,Path.GetFileNameWithoutExtension(unknown)),"伪造副本类型");
            File.WriteAllText(snapshot+"-wal","unverified");
            view.Exec("UPDATE maintenance_state SET last=0");
            Run(source,"tick");
            Ensure(File.Exists(snapshot) && File.Exists(snapshot+"-wal"),"轮替保留带未核验附加日志的副本");
            File.Delete(snapshot+"-wal");
            File.WriteAllText(snapshot,"invalid");
            view.Exec("UPDATE maintenance_state SET last=0");
            Run(source,"tick");
            Ensure(File.Exists(unknown) && File.Exists(snapshot),"轮替保留未知文件和被修改的副本");
            Ensure(Directory.EnumerateFiles(chosen,"*.wsbackup",SearchOption.AllDirectories).Count()==3,
                "轮替后仅保留一份已核实的自动快照及两份不参与轮替的文件");
            Directory.Move(chosen,chosen+"-paused");
            view.Exec("UPDATE maintenance_state SET last=0");
            Reject(()=>Run(source,"tick"),"备份目录失联");
            Ensure(Run(source,"backups").GetProperty("unavailable").GetBoolean(),"提示备份目录不可用");
            Directory.Move(chosen+"-paused",chosen);
            Ensure(File.Exists(unknown) && File.Exists(snapshot),"恢复访问后原文件保留");
            Run(source,"password",new{password=localKey,newPassword=NewKey()});
            view.Exec("""
                UPDATE maintenance_account SET enabled=1,scope='all';
                UPDATE auto_config SET background=1;
                INSERT INTO auto_feed(account,generation,folder,paused) VALUES('encrypted-marker-verify',0,'private-folder',0);
                INSERT INTO auto_batch(account,generation,digest,file,folder,stamp)
                  VALUES('encrypted-marker-verify',0,'path/private-folder/test.json','test.json','private-folder','2025-03-09');
                INSERT INTO auto_file VALUES('encrypted-marker-verify',0,'private-file',1,1);
                INSERT INTO as_auth(account,archive,model,media) VALUES('encrypted-marker-verify',1,1,1);
                INSERT INTO as_request(account,mode,prompt,context,answer,status,model)
                  VALUES('encrypted-marker-verify','样例','','','','待接入','');
                """);
            AddIdentity(view,"encrypted-marker-verify");
            AddProgress(view,"encrypted-marker-verify");
            AddWaiting(view,"encrypted-marker-verify");
            long portrait=AddPortrait(view,"encrypted-marker-verify");
            AddDirectory(source);
            AddSeat(source);
            bool Isolated(ModuleDb db)=>db.Id("""
                SELECT (SELECT count(*) FROM maintenance_account WHERE enabled<>0 OR scope<>'none')+
                    (SELECT count(*) FROM auto_feed WHERE paused<>1 OR folder<>'')+
                    (SELECT count(*) FROM auto_batch WHERE folder<>'' OR digest GLOB 'path/*')+(SELECT count(*) FROM auto_file)+
                    (SELECT background FROM auto_config)+(SELECT count(*) FROM as_auth WHERE archive+model+media<>0)+
                    (SELECT count(*) FROM as_request WHERE status='待接入')+(SELECT count(*) FROM wa_identity)+
                    (SELECT count(*) FROM wa_sync WHERE full_at<>0 OR phone NOT GLOB 'directory:+*')+
                    (SELECT count(*) FROM wa_delivery WHERE phase='sending')
                """)==0 && SeatRestored(db) && WaitingRestored(db,portable:true) && HasPortrait(db,"encrypted-marker-verify",portrait);
            var package=Run(source,"export",new{password});
            Ensure(!Isolated(view) && view.Id("SELECT count(*) FROM auto_file")==1 &&
                view.Id("SELECT count(*) FROM wa_identity")==2 && view.Id("SELECT count(*) FROM wa_sync WHERE full_at=1710000001")==2 &&
                view.Id("SELECT count(*) FROM seat_delivery WHERE phase='sending'")==1 &&
                view.Id("SELECT count(*) FROM wa_waiting_delivery WHERE phase='sending'")==2 &&
                view.Id("SELECT auto_fill FROM wa_fill_source WHERE pending=12")==1 &&
                view.Id("SELECT full_at FROM seat_link WHERE edge='old-edge'")==1710000001,
                "导出不改变原库授权、设备归属、接收目录和同步进度");
            string data=package.GetProperty("data").GetString()!,digest=package.GetProperty("digest").GetString()!;
            string copy=Path.Combine(folder.FullName,"transfer.db");
            File.WriteAllBytes(copy,Convert.FromBase64String(data));
            using (var check=DesktopSession.Connect(copy,password,false))
            {
                var exported=new ModuleDb(check);
                Ensure(Isolated(exported) && exported.Id("SELECT count(*) FROM maintenance_local WHERE folder='' AND verifier IS NULL AND salt IS NULL")==1 &&
                    exported.Id("SELECT minutes FROM maintenance_state")==0,"换机包不附带目录、后台、接收授权或维护密码校验值");
                Ensure(DirectoryRestored(exported),"换机包保留空会话时间、草稿和未确认发送");
                // Simulate an earlier package with active receiving permissions. Import must enforce the same boundary.
                exported.Exec("""
                    UPDATE maintenance_local SET folder='other-device';
                    UPDATE maintenance_account SET enabled=1,scope='all';
                    UPDATE auto_feed SET folder='other-device',paused=0;
                    UPDATE auto_batch SET folder='other-device',digest='path/other-device/test.json';
                    UPDATE auto_config SET background=1;
                    UPDATE as_auth SET archive=1,model=1,media=1;
                    UPDATE as_request SET status='待接入';
                    UPDATE seat_link SET edge='other-device',full_at=1710000001;
                    UPDATE seat_delivery SET phase='sending' WHERE operation='pending';
                    UPDATE wa_waiting_delivery SET phase='sending' WHERE operation IN ('waiting-op','directory-op');
                    UPDATE wa_fill_source SET auto_fill=1 WHERE pending=12;
                    """);
                AddIdentity(exported,"encrypted-marker-verify");
                AddProgress(exported,"encrypted-marker-verify");
                AddProgress(exported,"D");
            }
            bytes=File.ReadAllBytes(copy);
            data=Convert.ToBase64String(bytes);
            digest=Convert.ToHexString(SHA256.HashData(bytes));
            var targetKey=NewKey();
            var guard=NewKey();
            using var target=DesktopSession.Connect(Path.Combine(folder.FullName,"other.db"),targetKey,true);
            Run(target,"password",new {password=targetKey,newPassword=guard});
            string? origin=Run(target,"backups").GetProperty("origin").GetString();
            var plain=new byte[512];
            "SQLite format 3"u8.CopyTo(plain);
            Reject(()=>Run(target,"preview",new{data=Convert.ToBase64String(plain),password,
                digest=Convert.ToHexString(SHA256.HashData(plain))}),"明文换机包");
            Reject(()=>Run(target,"preview",new{data,password,digest="00"}),"错误换机摘要");
            Reject(()=>Run(target,"preview",new{data,digest,password=localKey}),"错误换机口令");
            var plan=Run(target,"preview",new{data,digest,password});
            Ensure(plan.GetProperty("origin").GetString()!=origin,"来源身份");
            Run(target,"restore",new{data,digest,password,preview=plan.GetProperty("preview"),confirm=Confirm});
            Ensure(Run(target,"backups").GetProperty("origin").GetString()==origin &&
                new ModuleDb(target).Id("SELECT count(*) FROM ws_account WHERE code='encrypted-marker-verify'")==1,
                "换机还原保留目标身份");
            Ensure(Isolated(new ModuleDb(target)),"导入时再次拒绝旧包中携带的权限与接收目录");
            Ensure(DirectoryRestored(new ModuleDb(target)),"换机还原重建已匹配空会话的时间并保留待关联草稿");
            var first=new Maintenance.FirstRestore();
            var path=Path.Combine(folder.FullName,"first.db");
            JsonElement Receive(object args)=>JsonSerializer.SerializeToElement(first.Run(path,JsonSerializer.SerializeToElement(args)));
            const int size=256*1024;
            for (int offset=0;offset<bytes.Length;offset+=size)
                Receive(new{op="chunk",offset,data=Convert.ToBase64String(bytes,offset,Math.Min(size,bytes.Length-offset))});
            var preview=Receive(new{op="preview",digest,password});
            Receive(new{op="create",confirm=true,password=targetKey,preview=preview.Text("preview")});
            using (var created=DesktopSession.Connect(path,targetKey,false))
            {
                var initialized=new ModuleDb(created);
                Ensure(Isolated(initialized),"从换机包创建也需重新核对设备归属");
                Ensure(DirectoryRestored(initialized),"从换机包创建保留空会话、草稿和防重记录");
            }
            var current=Run(target,"backups");
            Ensure(current.GetProperty("folder").GetString()=="" && current.GetProperty("protectedReset").GetBoolean(),
                "换机包不改变本机备份目录和独立密码");
            Run(target,"password",new {password=targetKey,maintenancePassword=guard,remove=true});
            Ensure(!folder.EnumerateFiles("*.part",SearchOption.AllDirectories).Any(),"无临时文件残留");
            Maintenance.Close(source);
            Maintenance.Close(target);
            Version4Snapshot(Path.Combine(folder.FullName,"prior.db"),localKey);
            Version12Snapshot(Path.Combine(folder.FullName,"waiting.db"),localKey);
        }
        finally {folder.Delete(true);}
    }

    private static void ResetWorkspace()
    {
        var folder=Directory.CreateTempSubdirectory("ws-reset-");
        try
        {
            using var host=new DesktopSession(folder.FullName);
            string password=Guid.NewGuid().ToString("N");
            string? session=null;
            int counter=0;
            JsonElement Command(string action,object? args=null,bool reject=false)
            {
                var text=host.Dispatch(JsonSerializer.Serialize(new {id=++counter,session,action,args=args??new {}}));
                var response=JsonSerializer.Deserialize<JsonElement>(text);
                if (response.TryGetProperty("error",out var error))
                {
                    if (!reject) throw new InvalidOperationException(action+" · "+error.GetString());
                    return default;
                }
                Ensure(!reject,"应拦截 "+action);
                var result=response.GetProperty("result");
                if (result.TryGetProperty("session",out var token)) session=token.GetString();
                return result;
            }
            JsonElement AddNumber(string phone,string slot) =>
                Command("registry.import",Command("registry.preview",new{rows=new[]{new{phone,device="测试机",slot}}}));
            Command("session.demo");
            Command("maintenance.prepareReset",reject:true);
            Command("session.lock");
            Command("session.create",new{password});
            Fixtures.GroupChat((op,a)=>Command(op,a),"独立测试","0987654321","A");
            Command("maintenance.account",new{code="A",role="assistant",operation="bind",scope="all",binding="合成设备",confirm=true});
            string local=Path.Combine(folder.FullName,"workspace.db");
            long portrait;
            using(var db=DesktopSession.Connect(local,password,false))
            {
                var sql=new ModuleDb(db);
                AddIdentity(sql,"A");
                AddProgress(sql,"A");
                AddWaiting(sql,"A");
                portrait=AddPortrait(sql,"A");
                AddSeat(db);
                sql.Exec("""
                    INSERT INTO as_pending(id,account,phone,external,stamp,outgoing,body,archived)
                        VALUES(1,'A','+12025550104','wa:pending','2025-01-02 12:15',0,'待关联来信',0);
                    INSERT INTO wa_incoming VALUES(1);
                    INSERT INTO wa_reaction VALUES(1,1,'❤️',1710000000123);
                    """);
            }
            AddNumber("0987654321","001");
            Command("maintenance.prepareReset");
            Command("maintenance.resetPreview",new{password},true);
            Command("session.lock");
            Command("maintenance.resetPreview",new{password="wrong-pass"},true);
            var plan=Command("maintenance.resetPreview",new{password});
            Ensure(plan.GetProperty("counts").Int("draftFiles")==1,"待关联附件草稿计入清空预览");
            var origin=plan.GetProperty("origin");
            var preview=plan.GetProperty("preview");
            const string confirm="清空当前资料库";
            Command("maintenance.reset",new{password,origin,preview,confirm="清空"},true);
            Command("maintenance.reset",new{password,origin="other",preview,confirm},true);
            using (var other=new DesktopSession(folder.FullName))
            {
                var result=other.Dispatch(JsonSerializer.Serialize(new{id=1,action="session.unlock",args=new{password}}));
                var token=JsonSerializer.Deserialize<JsonElement>(result).GetProperty("result").GetProperty("session");
                Command("maintenance.reset",new{password,origin,preview,confirm},true);
                result=other.Dispatch(JsonSerializer.Serialize(new{id=2,session=token,action="groups.roster",
                    args=new{groupId=1,batch="另一窗口",rows=new[]{new{name="另一窗口",phone="0987654322"}}}}));
                Ensure(!JsonSerializer.Deserialize<JsonElement>(result).TryGetProperty("error",out _),"另一窗口写入");
            }
            Command("maintenance.reset",new{password,origin,preview,confirm},true);
            plan=Command("maintenance.resetPreview",new{password});
            preview=plan.GetProperty("preview");
            Ensure(plan.GetProperty("counts").GetProperty("customers").GetInt32()==2,"旧确认被拦截且未误清资料");
            var reset=Command("maintenance.reset",new{password,origin,preview,confirm,backup=true});
            var id=reset.GetProperty("copy");
            using(var db=DesktopSession.Connect(local,password,false))
                Ensure(new ModuleDb(db).Id("""
                    SELECT (SELECT count(*) FROM wa_identity)+(SELECT count(*) FROM wa_sync)+
                        (SELECT count(*) FROM wa_incoming)+(SELECT count(*) FROM wa_reaction)+
                        (SELECT count(*) FROM wa_waiting_copy)+(SELECT count(*) FROM wa_waiting_unread)+(SELECT count(*) FROM wa_waiting_draft)+(SELECT count(*) FROM wa_waiting_delivery)+
                        (SELECT count(*) FROM wa_waiting_media)+(SELECT count(*) FROM wa_fill_source)+(SELECT count(*) FROM wa_waiting_portrait)+
                        (SELECT count(*) FROM seat_link)+(SELECT count(*) FROM seat_seen)+(SELECT count(*) FROM seat_delivery)
                    """)==0,
                    "清空后不保留设备归属和同步进度");
            Ensure(reset.GetProperty("registry").GetInt32()==1 && id.GetString()!.Contains("-reset-"),"清空前加密副本");
            Command("maintenance.reset",new{password,origin,preview,confirm},true);
            Command("session.unlock",new{password});
            Ensure(Command("workspace.snapshot").GetProperty("customerCount").GetInt32()==0 &&
                Command("registry.list").GetProperty("total").GetInt32()==1,"独立号码不随客户清空");
            var batch=AddNumber("0987654322","002");
            var back=Command("maintenance.preview",new{id});
            Ensure(back.GetProperty("preserveRegistry").GetBoolean(),"恢复明确保留登记");
            Command("maintenance.restore",new{id,preview=back.GetProperty("preview"),confirm=Confirm});
            Command("session.lock");
            Command("session.unlock",new{password});
            Ensure(Command("workspace.snapshot").GetProperty("customerCount").GetInt32()==2 &&
                Command("registry.list").GetProperty("total").GetInt32()==2,"恢复不覆盖新增号码");
            using(var db=DesktopSession.Connect(local,password,false))
            {
                var sql=new ModuleDb(db);
                Ensure(SeatRestored(sql) && sql.Id("SELECT count(*) FROM wa_reaction JOIN wa_incoming USING(pending)")==1,
                    "清空前副本可恢复历史群资料和在线回应");
                Ensure(WaitingRestored(sql,portable:false) && HasPortrait(sql,"A",portrait),"恢复待关联头像、草稿、附件与补档设置，挂起未确认发送");
                sql.Exec("DELETE FROM as_pending WHERE id IN (1,11,12)");
                Ensure(sql.Id("SELECT count(*) FROM wa_waiting_media")==0 && sql.Id("SELECT count(*) FROM wa_fill_source")==0,
                    "删除原件时清理待关联附件和补档来源");
                Ensure(sql.Id("SELECT count(*) FROM wa_reaction")==0 && sql.Id("SELECT count(*) FROM wa_incoming")==0,
                    "删除原件时清理关联来源和在线回应");
            }
            Command("registry.undo",batch);
            Ensure(Command("registry.list").GetProperty("total").GetInt32()==1,"独立台账可撤销批次");
            var maintenancePassword=Guid.NewGuid().ToString("N");
            Command("maintenance.password",new{password="incorrect",newPassword=maintenancePassword},true);
            Command("maintenance.password",new{password,newPassword=maintenancePassword});
            Command("maintenance.password",new{password,maintenancePassword="incorrect",remove=true},true);
            Command("maintenance.prepareReset");
            Command("session.lock");
            Command("maintenance.resetPreview",new{password},true);
            preview=Command("maintenance.resetPreview",new{password,maintenancePassword}).GetProperty("preview");
            Command("maintenance.reset",new{password,maintenancePassword="incorrect",origin,preview,confirm},true);
            var noCopy=Command("maintenance.reset",new{password,maintenancePassword,origin,preview,confirm,backup=false});
            Ensure(noCopy.GetProperty("copy").GetString()=="","可选备份");
            Command("session.unlock",new{password});
            Ensure(Command("maintenance.backups").GetProperty("protectedReset").GetBoolean(),"清空后仍保留维护密码");
            Command("maintenance.password",new{password,maintenancePassword,remove=true});
            Ensure(Command("maintenance.backups").GetProperty("rows").EnumerateArray()
                .Any(r=>r.GetProperty("id").GetString()==id.GetString()),"已有备份保留");
        }
        finally {folder.Delete(true);}
    }

    private sealed class Window(string directory) : IDisposable
    {
        private readonly DesktopSession host=new(directory);
        private string? token;
        private int serial;
        public JsonElement Call(string action,object? args=null,string? expectedError=null)
        {
            var request=JsonSerializer.Serialize(new {id=++serial,session=token,action,args=args??new {}});
            var response=JsonSerializer.Deserialize<JsonElement>(host.Dispatch(request));
            if (response.TryGetProperty("error",out var error))
            {
                if (expectedError==null || !error.GetString()!.Contains(expectedError))
                    throw new InvalidOperationException(action+" · "+error.GetString());
                return default;
            }
            Ensure(expectedError==null,"应阻止旧窗口执行 "+action);
            var result=response.GetProperty("result");
            if (result.ValueKind==JsonValueKind.Object && result.TryGetProperty("session",out var next))
                token=next.GetString();
            return result;
        }
        public void Dispose()=>host.Dispose();
    }

    private static void ConcurrentRestore()
    {
        var root=Directory.CreateTempSubdirectory("ws-window-");
        try
        {
            var password=Guid.NewGuid().ToString("N");
            string directory=Path.Combine(root.FullName,"local");
            using var first=new Window(directory);
            using var sibling=new Window(directory);
            using var source=new Window(Path.Combine(root.FullName,"source"));
            first.Call("session.create",new {password});
            source.Call("session.create",new {password});
            var oldId=Fixtures.GroupChat((op,a)=>first.Call(op,a),"客户甲","0960100000","A").Int("threadId");
            var newId=Fixtures.GroupChat((op,a)=>source.Call(op,a),"客户乙","0960200000","B").Int("threadId");
            Ensure(oldId==newId,"两个工作区含有相同的会话编号");
            first.Call("registry.save",new {row=new {phone="0980000000",device="原设备"}});
            source.Call("registry.save",new {row=new {phone="0980000001",device="新设备"}});
            var id=first.Call("maintenance.backup").Text("id");
            var package=source.Call("maintenance.export",new {password});
            var data=package.GetProperty("data");
            var digest=package.GetProperty("digest");
            var preview=first.Call("maintenance.preview",new {password,data,digest}).Text("preview");

            // The second window may arrive after a valid preview, before the actual replacement.
            sibling.Call("session.unlock",new {password});
            var oldRow=sibling.Call("registry.list").GetProperty("rows")[0];
            first.Call("maintenance.restore",new {password,data,digest,preview,confirm=Confirm},"其他窗口");
            foreach (var window in new[]{sibling,first})
            {
                var local=window.Call("maintenance.preview",new {id}).Text("preview");
                window.Call("maintenance.restore",new {id,preview=local,confirm=Confirm},"其他窗口");
            }
            var draft=new {threadId=oldId,text="仅客户甲"};
            sibling.Call("workspace.draft",draft);
            Ensure(first.Call("workspace.thread",new {threadId=oldId}).Text("draft")==draft.text,
                "恢复被拦截后仍可正常多窗口工作");
            sibling.Call("session.lock");
            preview=first.Call("maintenance.preview",new {password,data,digest}).Text("preview");
            first.Call("maintenance.restore",new {password,data,digest,preview,confirm=Confirm});
            foreach (var window in new[]{first,sibling})
            {
                window.Call("workspace.draft",draft,"重新打开");
                window.Call("registry.delete",oldRow,"重新打开");
            }
            first.Call("session.lock");
            sibling.Call("session.unlock",new {password});
            var current=sibling.Call("registry.list").GetProperty("rows")[0];
            Ensure(current.Text("phone")=="0980000001" && current.Int("id")==oldRow.Int("id") &&
                current.Int("version")==oldRow.Int("version"),"旧编号和版本不能删除另一个号码");
            Ensure(sibling.Call("workspace.thread",new {threadId=newId}).Text("draft")=="",
                "旧窗口草稿不能进入同编号的新会话");
            first.Call("session.unlock",new {password});
            Ensure(first.Call("registry.list").Int("total")==1,"还原并重新登录后仍支持多窗口");
        }
        finally {root.Delete(true);}
    }
}
