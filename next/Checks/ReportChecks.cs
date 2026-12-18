using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static class ReportChecks
{
    public static void Run(SqliteConnection db)
    {
        int checks=0;
        void Check(bool ok,string message)
        {
            if(!ok)throw new Exception("统计失败 · "+message);
            checks++;
        }
        JsonElement Read(object args,string action="analytics.read") =>
            JsonSerializer.SerializeToElement(Analytics.Run(db,action,JsonSerializer.SerializeToElement(args)));
        JsonElement Rows(object args)=>Read(args).GetProperty("rows");
        var sql=new ModuleDb(db);
        string today=DateTime.Today.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
        sql.Exec("""
            INSERT INTO ws_customer(id,name,phone,city,job,years,group_name,created_day) VALUES
                (1,'客户甲','1234567890','南宁','','','最早群',$p0),
                (2,'客户乙','1234567891','','','','',$p0),
                (3,'已封存','1234567892','','','','',$p0);
            UPDATE ws_customer SET archived=1 WHERE id=3;
            INSERT INTO crm_profile(customer,channel,page,owner,assistant,phase,rating,hot) VALUES
                (1,'社群','首页','负责人','A','已登记','A',1),
                (2,'朋友','新页','负责人','B','','B',0);
            UPDATE ws_customer SET group_name='其他群' WHERE id=1;
            UPDATE crm_profile SET channel='当前',phase='跟进' WHERE customer=1;
            UPDATE crm_profile SET channel='修改',phase='跟进' WHERE customer=2;
            INSERT INTO ws_group(id,generation,name,external_id,alias,channel,watched,notify,policy,updated) VALUES
                (1,0,'同名群','A','','社群',1,0,'',$p0),(2,0,'同名群','B','','社群',1,0,'',$p0);
            INSERT INTO ws_member(group_id,identity,name,phone,role,customer,active,stamp,kind) VALUES
                (1,'','','','member',1,1,$p0||' 09:00','join'),(2,'','','','member',1,1,$p0||' 10:00','join'),
                (1,'','','','member',2,1,$p0||' 09:00','join'),(2,'','','','member',2,1,$p0||' 09:00','join');
            UPDATE ws_member SET active=0,stamp=$p0||' 11:00' WHERE group_id=1 AND customer=1;
            INSERT INTO ws_entry(customer,kind,title,day,status,currency,confirmed_minor,removed) VALUES
                (1,'入金','入金甲',$p0,'已核实','USD',101,0),
                (1,'入金','入金乙',$p0,'已核实','USD',120,0),
                (1,'入金','未核实',$p0,'待核实','USD',NULL,0),
                (1,'入金','已移除',$p0,'已核实','USD',20000,1),
                (3,'入金','已封存',$p0,'已核实','USD',50000,0),
                (2,'入金','入金丙',$p0,'已核实','INR',10000,0),
                (1,'报名','报名甲',$p0,'已确认','',NULL,0),
                (1,'跟票','跟票甲',$p0,'跟进中','',NULL,0);
            INSERT INTO ws_task(customer,title,due) VALUES(1,'已到期',date($p0,'-2 days')),(2,'今日',$p0),(NULL,'下周',date($p0,'+3 days'));
            """,today);
        JsonElement DeskCall(string method,object? options=null)=>JsonSerializer.SerializeToElement(
            Desk.Run(db,"desk."+method,JsonSerializer.SerializeToElement(options??new {})));
        sql.Exec("UPDATE crm_profile SET avatar_data='avatar-one' WHERE customer=1");
        JsonElement Avatar(int id)=>DeskCall("avatar",new {id}).GetProperty("customer");
        Check(Avatar(1).Text("avatarData")=="avatar-one" && Avatar(2).GetProperty("avatarData").ValueKind==JsonValueKind.Null &&
            Avatar(3).ValueKind==JsonValueKind.Null && Avatar(0).ValueKind==JsonValueKind.Null,"头像不串档，不加载已封存客户");
        sql.Exec("UPDATE crm_profile SET avatar_data='' WHERE customer=1");
        Check(Avatar(1).GetProperty("avatarData").ValueKind==JsonValueKind.Null,"清除头像后不能重载旧图");
        var opts=new {revision=0,options=new {notifications=true,deferDue=DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeMilliseconds()}};
        DeskCall("save",opts);
        var paused=DeskCall("alerts");
        Check(paused.GetProperty("dueDay").ValueKind==JsonValueKind.Null&&paused.Int("due")==2&&paused.Int("overdue")==1,
            "暂停通知不改动待办");
        bool stale=false;
        try { DeskCall("save",opts); } catch(InvalidOperationException){stale=true;}
        Check(stale,"旧版工作区偏好不能覆盖新值");
        DeskCall("save",new {revision=1,options=new {notifications=true,deferDue=1}});
        Check(DeskCall("alerts").GetProperty("dueDay").GetString()==today,"延后到期后恢复提醒");
        var router=new Windows.NoticeRoutes();
        router.Update(DeskCall("alerts"));
        var tag=router.Current!.Single().Key;
        Check(router.Resolve(tag)==null&&router.Resolve(mounted:true)!.Contains(today),"到期提醒等工作区就绪后再定位");
        router.Update(paused);
        Check(router.Resolve(tag)==null,"已暂停的旧提醒无法定位");
        router.Lock();
        Check(router.Resolve(tag)==null,"锁定清空提醒入口");
        var taskList=Read(new {tab="跟进进度",detail=true,people=true});
        Check(taskList.Int("total")==2 && taskList.GetProperty("summary").Int("people")==2 &&
            Rows(new {tab="跟进进度",detail=true}).GetArrayLength()==3,"未关联跟进保留原单，不计为客户");
        var original=Rows(new {tab="首次来源"}).EnumerateArray().Select(r=>r[0].GetString()).ToArray();
        Check(original.Length==2&&original.Contains("最早群")&&original.Contains("朋友"),"首次来源与当前来源独立");
        var moved=Rows(new {tab="阶段流转"});
        Check(moved.GetArrayLength()==1&&moved[0][1].GetString()=="已登记 → 跟进","没有反推空白阶段");
        var cities=Rows(new {tab="客户分布"});
        Check(cities.GetArrayLength()==2&&cities.EnumerateArray().Any(r=>r[0].GetString()=="未登记"),"空白城市");
        const string groupReport="群组入金明细";
        sql.Exec("""
            INSERT INTO ws_group_exclusion(generation,phone,stamp,note) VALUES
                (0,'+1234567890',$p0,''),(1,'1234567891',$p0,'');
            """,today);
        foreach(var tab in new[]{"群组覆盖",groupReport})
        {
            var scoped=Read(new {tab,detail=true,people=true});
            Check(scoped.Int("total")==1 && scoped.GetProperty("rows")[0][0].GetString()=="2",
                "按当前监控号排除名单匹配加号，旧绑定名单不影响本次统计 · "+tab);
        }
        Check(Read(new {tab=groupReport,matrix=true}).GetProperty("totals").Int("deposits")==1 &&
            Rows(new {tab=groupReport,metric="入金",detail=true,groupId=1}).GetArrayLength()==0,
            "群排除名单同步过滤全部群合计和单群原单");
        Check(Read(new {tab="入金汇总"}).GetProperty("summary").Int("records")==3,"群排除名单不改变普通入金汇总");
        sql.Exec("DELETE FROM ws_group_exclusion WHERE generation=0");
        var coverage=Read(new {tab="群组覆盖"});
        Check(coverage.GetProperty("summary").GetProperty("groups").GetInt32()==2 &&
            coverage.GetProperty("summary").GetProperty("people").GetInt32()==2,"相同群名和跨群客户");
        Check(coverage.GetProperty("rows").EnumerateArray().Any(r=>r[1].GetString()=="已退"),"退群状态");
        var amounts=Rows(new {tab="入金汇总",from=today,to=today});
        Check(amounts.GetArrayLength()==2&&amounts[0][4].GetString()=="1"&&amounts[0][5].GetString()=="2"&&
            amounts[0][7].GetString()=="2.21"&&amounts[1][7].GetString()=="100.00","只有在用且已核实原单按币种计入");
        var attribution=Read(new {tab="群组入金明细",groupChannel="社群"});
        Check(attribution.GetProperty("metrics").GetProperty("接粉").GetInt32()==2&&
            attribution.GetProperty("metrics").GetProperty("回表").GetInt32()==1&&
            attribution.GetProperty("metrics").GetProperty("报名").GetInt32()==1,"首次在群按群统计，回表与报名独立");
        var groups=Rows(new {tab="群组入金明细",metric="入金"});
        Check(groups.GetArrayLength()==2&&groups[0][2].GetString()=="1"&&groups[0][7].GetString()=="2.21"&&
            groups[1][0].GetString()=="待归属","以建单当时首个来源计一次，并列待归属");
        Read(new {groupId=1,value="重点"},"analytics.tier");
        Check(Rows(new {tab="群组入金明细",tier="重点"})[0][3].GetString()=="重点","群组梯队筛选");
        sql.Exec("""
            INSERT INTO ws_group_event(group_id,source,kind,stamp,identity,name,phone,role,evidence,status) VALUES
                (1,'one','join',date($p0,'-1 days'),'M','甲','','','','pending'),
                (1,'two','baseline',$p0,'M','甲','','','','pending'),
                (2,'three','join',$p0,'M','甲','','','','pending'),
                (1,'four','leave',$p0,'X','乙','','','','pending'),
                (1,'five','join',$p0,'','丙','','','','pending'),
                (1,'six','join',$p0,'Y','丁','','','','ignored');
            """,today);
        var unlinked=new {tab=groupReport,identities=true,detail=true,from=today};
        Check(Read(new {tab=groupReport}).Int("pendingCount")==2 && Read(new {tab=groupReport,tier="重点"}).Int("pendingCount")==1
            && Read(unlinked).Int("total")==1 && Rows(unlinked)[0][1].GetString()=="2","按群和标识去重，再按日期过滤");
        Check(Read(unlinked,"analytics.export").GetProperty("data").GetBytesFromBase64().AsSpan().StartsWith("PK"u8)
            && Read(new {tab=groupReport}).GetProperty("metrics").Int("接粉")==2,"待核对可导出，不并入客户");
        sql.Exec("INSERT INTO ws_group_identity VALUES(0,'M','1234567890',$p0)",today);
        Check(Read(new {tab=groupReport}).Int("pendingCount")==0,"已核对号码不再视为无主标识");
        var usd=new {label="USD",metric="入金",currency="USD",gid=0};
        var scope=new {tab="入金汇总",row=usd,detail=true};
        Check(Rows(scope).GetArrayLength()==2&&Rows(new {tab="入金汇总",row=usd,detail=true,people=true}).GetArrayLength()==1,"下钻原单与人数一致");
        Check(Read(scope,"analytics.export").GetProperty("data").GetBytesFromBase64().AsSpan().StartsWith("PK"u8),"筛选结果导出");
        var multi=Read(new {tab="多维转化",channel="当前",page="首页",assistant="A",rating="A",owner="负责人",from=today,to=today});
        Check(multi.GetProperty("summary").GetProperty("people").GetInt32()==1&&
            multi.GetProperty("summary").GetProperty("records").GetInt32()==5,"转化筛选独立去重");
        var weeks=Read(new {tab="业务走势",weeks=4,kind="入金"}).GetProperty("series");
        Check(weeks.GetArrayLength()==4&&weeks[0].GetProperty("total").GetInt32()==0&&
            weeks[3].GetProperty("close").GetInt32()==4,"每日登记笔数与已核实实绩分开");
        sql.Exec("""
            INSERT INTO ws_entry(customer,kind,title,day,status,currency,confirmed_minor,removed) VALUES
                (1,'入金','另一币种',$p0,'已核实','INR',4321,0);
            UPDATE ws_entry SET details=json_object('returned',date($p0,'-1 day')) WHERE kind='报名';
            """,today);
        foreach(var tab in new[]{"多维转化","群组入金明细"})
            Check(Read(new {tab}).GetProperty("metrics").GetProperty("入金").GetInt32()==2&&
                Rows(new {tab,detail=true,people=true,metric="入金"}).GetArrayLength()==2,"两种币种人数去重 · "+tab);
        Check(Rows(new {tab="群组入金明细",from=today,metric="回表"}).GetArrayLength()==0,"按回表日期筛选");
        Check(Rows(new {tab="跟进进度"}).GetArrayLength()==3,"含未绑定客户任务");
        Check(Rows(new {tab="运营日报",threshold=1}).EnumerateArray().Any(r=>r[0].GetString()=="优先处理"),"逾期等级");
        Check(!Rows(new {tab="运营日报",threshold=3}).EnumerateArray().Any(r=>r[0].GetString()=="优先处理"),"提醒阈值改变");
        sql.Exec("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<70)
            INSERT INTO ws_customer(name,phone,city,job,years,group_name,created_day)
            SELECT '客户'||i,'','城市'||i,'','','',$p0 FROM n;
            """,today);
        Check(Read(new {tab="客户分布"}).GetProperty("total").GetInt32()==72&&Rows(new {tab="客户分布",offset=60}).GetArrayLength()==12,
            "跨页分组");
        sql.Exec("""
            INSERT INTO ws_group(generation,name,external_id,alias,channel,watched,notify,policy,updated) VALUES
                (0,'待运营','room-Z','新群','线下',1,0,'',$p0),(1,'旧绑定','room-old','','线下',1,0,'',$p0);
            INSERT INTO ws_entry(customer,kind,title,day,status,currency,confirmed_minor,details) VALUES
                (1,'开户','未办妥',$p0,'办理中','',NULL,'{}'),(2,'开户','已办妥',$p0,'已开户','',NULL,'{}'),
                (1,'报名','取消',$p0,'已取消','',NULL,'{}'),
                (1,'入金','早于接粉',date($p0,'-1 day'),'已核实','USD',54,'{"reference":"USD-54"}'),
                (4,'入金','无群',$p0,'已核实','EUR',500,'{}');
            INSERT INTO ws_group_event(group_id,source,kind,stamp,identity,name,phone,role,evidence,status)
                VALUES(3,'待核对','baseline',$p0,'unverified','匿名','','','','pending');
            """,today);
        var matrix=new {tab=groupReport,matrix=true};
        var report=Read(matrix);
        JsonElement Group(JsonElement table,int id)=>table.GetProperty("rows").EnumerateArray().Single(g=>g.Int("id")==id);
        var group=Group(report,1);
        Check(report.Int("total")==4 && Group(report,3).Int("pending")==1 && Group(report,3).GetProperty("counts")[0].GetInt32()==0,
            "空群可设置梯队，未核对身份独立，其他绑定空群不混入");
        Check(group.Int("deposits")==3 && group.GetProperty("counts").GetRawText()=="[2,1,1,0,1]" &&
            group.GetProperty("amounts").Text("USD")=="2.21" && group.GetProperty("amounts").Text("INR")=="43.21",
            "同一行展示五项人数和两种币种，不重复统计入金人");
        var sums=report.GetProperty("totals");
        Check(sums.GetProperty("counts").GetRawText()=="[4,1,1,1,4]" && sums.Int("deposits")==6 &&
            sums.GetProperty("amounts").Text("USD")=="2.75" && sums.GetProperty("amounts").Text("INR")=="143.21" &&
            report.GetProperty("metrics").Int("入金")==3,"各行人数与全局去重分开，各币种按原单只计一次");
        Check(Read(new {tab=groupReport,metric="接粉",detail=true,people=true,byGroup=true}).Int("total")==4 &&
            Read(new {tab=groupReport,metric="接粉",detail=true,people=true}).Int("total")==2,"合计接粉按群和客户追溯");
        Check(Rows(new {tab=groupReport,metric="报名",groupId=1,detail=true,people=true})[0][7].GetString()=="7",
            "报名名单可追原单确认回表");
        var orders=Rows(new {tab=groupReport,detail=true,metric="入金",currency="USD",groupId=1});
        Check(orders.GetArrayLength()==2 && orders[0][4].GetString()=="同名群" && orders[0][13].GetString()=="A" &&
            orders[0][14].GetString()=="社群" && orders[0][15].GetString()=="重点","明细展示实际归属群及渠道梯队");
        var missing=Rows(new {tab=groupReport,detail=true,unassigned=true,metric="入金"});
        Check(missing.GetArrayLength()==3 && missing.EnumerateArray().Select(x=>x[11].GetString()).ToHashSet()
            .SetEquals(["首次在群晚于登记日","多个群首次记录时间相同","没有在群记录"]) &&
            missing[2][16].GetString()=="USD-54","待归属区分三种原因，原业务编号可查");
        var search=new {tab=groupReport,matrix=true,groupQuery="room-z"};
        Check(Read(search).Int("pendingCount")==1 && Read(search).Int("total")==1 &&
            Read(new {tab=groupReport,matrix=true,groupQuery="#2"}).Int("total")==1,"按稳定标识及本机群号查同名群");
        Read(new {groupId=3,value="新客",previous=""},"analytics.tier");
        foreach(var groupId in new[]{3,4})
        {
            bool error=false;
            try{Read(new {groupId,previous="",value="旧值"},"analytics.tier");}
            catch(InvalidOperationException){error=true;}
            Check(error,"旧窗口和旧绑定不覆盖梯队");
        }
        Check(Read(new {tab=groupReport,matrix=true,groupChannel="线下",tier="新客"}).Int("total")==1,"空群渠道和梯队筛选");
        Read(new {groupId=3,value="",previous="新客"},"analytics.tier");
        Check(Group(Read(search),3).Text("tier")=="","清除梯队");
        sql.Exec("INSERT INTO crm_excluded(phone,reason) VALUES('1234567890','测试')");
        Check(Read(matrix).GetProperty("totals").Int("deposits")==2 &&
            Read(new {tab="群组覆盖"}).GetProperty("summary").Int("people")==1,"全局排除不计入群报表");
        sql.Exec("DELETE FROM crm_excluded WHERE phone='1234567890'");
        sql.Exec("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<62)
            INSERT INTO ws_group(generation,name,external_id,alias,channel,watched,notify,policy,updated)
                SELECT 0,'空群','empty-'||i,'','线下',1,0,'',$p0 FROM n;
            """,today);
        Check(Rows(new {tab=groupReport,matrix=true,offset=60}).GetArrayLength()==6,"汇总表按群分页");
        using(var book=new System.IO.Compression.ZipArchive(new MemoryStream(Read(matrix,"analytics.export").GetProperty("data").GetBytesFromBase64())))
        using(var sheet=book.GetEntry("xl/worksheets/sheet1.xml")!.Open())
        {
            var lines=System.Xml.Linq.XDocument.Load(sheet).Descendants().Where(x=>x.Name.LocalName=="row").ToArray();
            Check(lines.Length==68 && lines[0].Value.Contains("USD 已核实金额") && lines[^1].Value.Contains("各行合计") &&
                lines[^1].Value.Contains("143.21"),"跨页导出含群渠道、梯队与分币种合计");
        }
        Console.WriteLine($"数据分析 · {checks} 项通过");
    }

    public static void Upgrade(string root,string secret)
    {
        var folder=Directory.CreateDirectory(Path.Combine(root,"upgrade")).FullName;
        var v2=Path.Combine(folder,"workspace.db");
        using(var previous=DesktopSession.Connect(v2,secret,true))
            new ModuleDb(previous).Exec(MaintenanceChecks.PreviousSchema(2)+"""
                INSERT INTO appearance VALUES(1,0,1);
                """);
        using(var host=new DesktopSession(folder))
        {
            JsonElement Request(string action)=>JsonDocument.Parse(host.Dispatch(JsonSerializer.Serialize(
                new {id=1,action,args=new {password=secret,id=1}}))).RootElement;
            using(Maintenance.Lease(v2,false))
            {
                if(!Request("session.unlock").Text("error").Contains("其他窗口") || Directory.GetFiles(folder,"*.v2-*.db").Length>0)
                    throw new Exception("其他窗口正在使用资料库时不应升级");
            }
            if(!Request("session.unlock").TryGetProperty("result",out _) || !Request("desk.avatar").Text("error").Contains("锁定"))
                throw new Exception("新版解锁或头像访问权限异常");
        }
        using(var reopened=DesktopSession.Connect(v2,secret,false))
        {
            var sql=new ModuleDb(reopened);
            if(sql.Id("PRAGMA user_version")!=DesktopSession.SchemaVersion || sql.Id("SELECT berry FROM appearance")!=1 ||
               sql.Id("SELECT count(*) FROM maintenance_upgrade WHERE previous=2 AND current=$p0",DesktopSession.SchemaVersion)!=1 ||
               sql.Id("SELECT count(*) FROM wa_identity")!=0 || sql.Id("SELECT count(*) FROM wa_sync")!=0 ||
               sql.Id("SELECT count(*) FROM wa_delivery")!=0 || sql.Id("SELECT count(*) FROM wa_pending_ack")!=0 ||
               sql.Id("SELECT count(*) FROM ws_recency")!=0 || sql.Id("SELECT count(*) FROM wa_change")!=0 ||
               sql.Id("SELECT count(*) FROM wa_incoming")!=0 || sql.Id("SELECT count(*) FROM wa_reaction")!=0 ||
               sql.Id("SELECT count(*) FROM wa_waiting_draft")!=0 || sql.Id("SELECT count(*) FROM wa_waiting_delivery")!=0 ||
               sql.Id("SELECT count(*) FROM wa_waiting_portrait")!=0 ||
               sql.Id("SELECT count(*) FROM wa_waiting_media")!=0 || sql.Id("SELECT count(*) FROM wa_fill_source")!=0 ||
               sql.Id("SELECT count(*) FROM seat_link")!=0 || sql.Id("SELECT count(*) FROM seat_seen")!=0 ||
               sql.Id("SELECT count(*) FROM seat_delivery")!=0 ||
               sql.Id("SELECT count(*) FROM crm_duplicate")!=0 || sql.Id("SELECT count(*) FROM as_draft_file")!=0)
                throw new Exception("v2 升级未保留设置或未建立新表");
        }
        using(var previous=new SqliteConnection(new SqliteConnectionStringBuilder{
            DataSource=Directory.GetFiles(folder,"workspace.db.v2-*.db").Single(),Password=secret,Pooling=false,Mode=SqliteOpenMode.ReadOnly}.ToString()))
        {
            previous.Open();
            var saved=new ModuleDb(previous);
            if(saved.Id("PRAGMA user_version")!=2 || saved.Id("SELECT berry FROM appearance")!=1 ||
               saved.Id("""
                   SELECT count(*) FROM sqlite_schema WHERE name IN ('as_draft_file','crm_duplicate','wa_identity','wa_phone','wa_sync','wa_delivery','wa_pending_ack','ws_recency','wa_change','wa_incoming','wa_reaction')
                       OR name GLOB 'seat_*' OR name GLOB 'wa_waiting_*' OR name='wa_fill_source'
                   """)!=0)
                throw new Exception("v2 升级前副本异常");
        }
        foreach(int version in Enumerable.Range(2,DesktopSession.SchemaVersion-1))
        {
            var missing=Path.Combine(root,$"incomplete-{version}.db");
            using(var broken=DesktopSession.Connect(missing,secret,true))
                new ModuleDb(broken).Exec(MaintenanceChecks.PreviousSchema(version)+(version switch {
                    13=>"DROP TABLE wa_waiting_portrait;",12=>"DROP INDEX wa_waiting_block;",11=>"DROP TABLE wa_reaction;",10=>"DROP TABLE wa_change;",9=>"DROP TABLE seat_media;",
                    8=>"DROP INDEX ws_chronology;",7=>"DROP INDEX seat_pending;",_=>"DROP TABLE ws_visit;"
                }));
            try
            {
                using var invalid=DesktopSession.Connect(missing,secret,false);
                throw new Exception("不应打开缺少业务表或索引的资料库");
            }
            catch(InvalidDataException) { }
            using var verify=new SqliteConnection(new SqliteConnectionStringBuilder{
                DataSource=missing,Password=secret,Pooling=false,Mode=SqliteOpenMode.ReadOnly}.ToString());
            verify.Open();
            var saved=new ModuleDb(verify);
            if(saved.Id("PRAGMA user_version")!=version ||
                version<13 && saved.Id("SELECT count(*) FROM sqlite_schema WHERE name='wa_waiting_portrait'")!=0 ||
                version<12 && saved.Id("SELECT count(*) FROM sqlite_schema WHERE name GLOB 'wa_waiting_*' OR name='wa_fill_source'")!=0 ||
                version<11 && saved.Id("SELECT count(*) FROM sqlite_schema WHERE name IN ('wa_incoming','wa_reaction')")!=0 ||
                version<10 && saved.Id("SELECT count(*) FROM sqlite_schema WHERE name='wa_change'")!=0 ||
                version<9 && saved.Id("SELECT count(*) FROM sqlite_schema WHERE name='seat_media'")!=0 ||
                version<8 && saved.Id("SELECT count(*) FROM sqlite_schema WHERE name IN ('wa_pending_ack','ws_recency')")!=0 ||
                version<7 && saved.Id("SELECT count(*) FROM sqlite_schema WHERE name GLOB 'seat_*'")!=0)
                throw new Exception("结构缺失时不应推进版本号或留下部分新版表");
        }
        var file=Path.Combine(root,"legacy.db");
        using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=file,Password=secret,Pooling=false}.ToString()))
        {
            db.Open();
            var sql=new ModuleDb(db);
            sql.Exec(Workspace.Schema+Registry.Schema+"""
                DROP TABLE ws_recovered_draft;
                DROP TABLE registry_bulk;
                DROP INDEX ws_phone;
                DROP INDEX ws_source_group;
                ALTER TABLE ws_customer DROP COLUMN archived;
                CREATE UNIQUE INDEX ws_phone ON ws_customer(phone) WHERE phone<>'';
                CREATE INDEX ws_group ON ws_customer(group_name);
                CREATE TABLE appearance(id INTEGER PRIMARY KEY,dark INTEGER NOT NULL,berry INTEGER NOT NULL);
                INSERT INTO appearance VALUES(1,1,0);
                INSERT INTO ws_customer VALUES(1,'旧档','1234567890','','','','来源群',2,NULL,'2025-09-01');
                INSERT INTO ws_account(code) VALUES('A');
                INSERT INTO ws_thread(id,customer,account,draft) VALUES(1,1,'A','旧草稿');
                PRAGMA user_version=1;
                """);
            Registry.Run(db,"registry.save",JsonSerializer.SerializeToElement(new {
                row=new {phone="1234567890",device="设备1",slot="007",role="助理",channel="",note=""}
            }));
        }
        using(var upgraded=DesktopSession.Connect(file,secret,false))
        {
            var sql=new ModuleDb(upgraded);
            if(sql.Id("PRAGMA user_version")!=DesktopSession.SchemaVersion||
                sql.Id("SELECT count(*) FROM ws_customer WHERE archived=0 AND version=2")!=1||
                sql.Id("SELECT count(*) FROM ws_recency WHERE thread=1 AND stamp='' AND message=0")!=1||
                sql.Id("SELECT dark FROM appearance WHERE id=1")!=1||
                sql.Id("SELECT count(*) FROM registry_rows WHERE slot='007'")!=1||
                sql.Id("SELECT count(*) FROM ws_group")!=0||
                sql.Scalar("SELECT draft FROM ws_thread WHERE id=1") as string!="旧草稿"||
                sql.Id("SELECT count(*) FROM pragma_foreign_key_check")!=0)
                throw new Exception("旧版资料升级未保留记录");
            sql.Exec("PRAGMA user_version=999");
        }
        var backup=Directory.GetFiles(root,"legacy.db.v1-*.db").Single();
        using(var copy=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=backup,Password=secret,Pooling=false,Mode=SqliteOpenMode.ReadOnly}.ToString()))
        {
            copy.Open();
            var old=new ModuleDb(copy);
            if(old.Id("PRAGMA user_version")!=1 || old.Scalar("SELECT draft FROM ws_thread") as string!="旧草稿" ||
                old.Id("SELECT count(*) FROM registry_rows")!=1)
                throw new Exception("升级前加密副本不完整");
        }
        try { using var invalid=DesktopSession.Connect(file,secret,false); }
        catch(InvalidOperationException) { Console.WriteLine("旧工作区升级和未来版本拒绝检查通过");return; }
        throw new Exception("不应允许打开未来版本");
    }
}
