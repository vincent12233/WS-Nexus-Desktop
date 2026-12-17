using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static class Analytics
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS ws_origin(customer INTEGER PRIMARY KEY REFERENCES ws_customer(id), source TEXT NOT NULL, day TEXT NOT NULL);
        CREATE TRIGGER IF NOT EXISTS ws_origin_insert AFTER INSERT ON ws_customer BEGIN
            INSERT INTO ws_origin VALUES(NEW.id,NEW.group_name,NEW.created_day);
        END;
        CREATE TRIGGER IF NOT EXISTS ws_origin_channel AFTER INSERT ON crm_profile WHEN NEW.channel<>'' BEGIN
            UPDATE ws_origin SET source=NEW.channel WHERE customer=NEW.customer AND source='';
        END;
        CREATE TABLE IF NOT EXISTS ws_phase_log(id INTEGER PRIMARY KEY, customer INTEGER NOT NULL REFERENCES ws_customer(id),
            day TEXT NOT NULL, previous TEXT NOT NULL, phase TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS ws_phase_date ON ws_phase_log(day);
        CREATE TRIGGER IF NOT EXISTS ws_phase_change AFTER UPDATE OF phase ON crm_profile
        WHEN NEW.phase<>OLD.phase AND trim(NEW.phase)<>'' AND trim(OLD.phase)<>'' BEGIN
            INSERT INTO ws_phase_log(customer,day,previous,phase) VALUES(NEW.customer,date('now','localtime'),OLD.phase,NEW.phase);
        END;
        CREATE TABLE IF NOT EXISTS ws_first_member(customer INTEGER REFERENCES ws_customer(id), group_id INTEGER REFERENCES ws_group(id),
            stamp TEXT NOT NULL, PRIMARY KEY(customer,group_id));
        INSERT OR IGNORE INTO ws_first_member SELECT customer,group_id,stamp FROM ws_member WHERE active=1;
        CREATE TRIGGER IF NOT EXISTS ws_first_join AFTER INSERT ON ws_member WHEN NEW.active=1 BEGIN
            INSERT INTO ws_first_member VALUES(NEW.customer,NEW.group_id,NEW.stamp) ON CONFLICT DO NOTHING;
        END;
        CREATE TRIGGER IF NOT EXISTS ws_first_move AFTER UPDATE OF customer,active ON ws_member WHEN NEW.active=1 BEGIN
            INSERT INTO ws_first_member VALUES(NEW.customer,NEW.group_id,NEW.stamp) ON CONFLICT DO NOTHING;
        END;
        CREATE INDEX IF NOT EXISTS ws_first_day ON ws_first_member(customer,stamp);
        CREATE TABLE IF NOT EXISTS ws_tier(group_id INTEGER PRIMARY KEY REFERENCES ws_group(id), value TEXT NOT NULL);
        """;

    static readonly Dictionary<string,string> Dimensions=new()
    {
        ["城市"]="c.city", ["当前渠道"]="p.channel", ["页面"]="p.page", ["助理"]="p.assistant",
        ["阶段"]="p.phase", ["评级"]="p.rating", ["负责人"]="p.owner", ["来源群"]="c.group_name",
        ["热聊"]="CASE WHEN p.hot THEN '热聊' ELSE '非热聊' END",
        ["首次来源"]="o.source", ["建档日期"]="c.created_day"
    };

    static string Day(DateTime day)=>day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
    static string Date(JsonElement args,string key)
    {
        var day=args.Text(key,10);
        if(day!=""&&!DateOnly.TryParseExact(day,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))
            throw new ArgumentException("请选择有效日期。");
        return day;
    }

    public static object Run(SqliteConnection db,string action,JsonElement args)
    {
        using var tx=db.BeginTransaction(deferred:action!="analytics.tier");
        var sql=new ModuleDb(db,tx);
        if(action=="analytics.tier")
        {
            int id=args.Int("groupId");
            var tier=args.Text("value",48);
            var previous=sql.Scalar("""
                SELECT coalesce(t.value,'') FROM ws_group g LEFT JOIN ws_tier t ON t.group_id=g.id
                WHERE g.id=$p0 AND g.account='' AND g.generation=$p1
                """,id,Maintenance.Generation(sql,"")) as string;
            if(previous==null) throw new InvalidOperationException("群组不属于当前监控号，请刷新后核对。");
            if(args.TryGetProperty("previous",out _) && args.Text("previous")!=previous)
                throw new InvalidOperationException("其他窗口已更改梯队，请刷新后核对。");
            if(previous!=tier)
            {
                if(tier=="")sql.Exec("DELETE FROM ws_tier WHERE group_id=$p0",id);
                else sql.Exec("INSERT OR REPLACE INTO ws_tier(group_id,value) VALUES($p0,$p1)",id,tier);
                sql.Log("设置群组梯队","#"+id+" · "+previous+" → "+tier);
            }
            tx.Commit();
            return new {};
        }
        if(action is not ("analytics.read" or "analytics.export")) throw new ArgumentException("未知报表。");
        var result=Read(sql,args,action=="analytics.export");
        tx.Commit();
        return result;
    }

    const string SearchGroup = """
        (instr(lower(g.name),lower($search)) OR instr(lower(g.alias),lower($search))
            OR instr(lower(g.external_id),lower($search)) OR '#'||g.id=$search)
        """;
    // An unresolved group identity can be reviewed, but it cannot own a financial record.
    static readonly string Pending = $"""
        WITH observations AS (
          SELECT coalesce(nullif(g.alias,''),g.name) label,g.id gid,e.identity,e.stamp,e.name,e.reason,e.id,
            g.external_id,g.channel,coalesce(v.value,'') tier,
            row_number() OVER(PARTITION BY g.id,e.identity ORDER BY e.stamp,e.id) occurrence
          FROM ws_group_event e JOIN ws_group g ON g.id=e.group_id
          LEFT JOIN ws_tier v ON v.group_id=g.id
          WHERE g.account='' AND g.generation=$p0 AND e.status='pending' AND e.kind IN ('join','baseline')
            AND e.identity<>'' AND e.customer IS NULL
            AND NOT EXISTS(SELECT 1 FROM crm_excluded x WHERE x.phone IN {Maintenance.ExclusionKeys("e.phone")})
            AND NOT EXISTS(SELECT 1 FROM ws_group_exclusion x WHERE x.phone IN {Maintenance.ExclusionKeys("e.phone")} AND x.generation=g.generation)
            AND NOT EXISTS(SELECT 1 FROM ws_group_identity i WHERE i.generation=g.generation AND i.identity=e.identity)
            AND ($p1='' OR g.channel=$p1) AND ($p2='' OR v.value=$p2) AND ($p3=0 OR g.id=$p3)
            AND $match
        ), unresolved AS (
          SELECT * FROM observations WHERE occurrence=1 AND ($p4='' OR substr(stamp,1,10)>=$p4)
            AND ($p5='' OR substr(stamp,1,10)<=$p5)
        )
        """.Replace("$match",SearchGroup.Replace("$search","$p6"));

    static readonly string[] GroupMetrics=["接粉","报名","回表","开户","入金"];
    sealed record GroupLine(int id,string name,string key,string channel,string tier,bool current)
    {
        public int[] counts {get;}=new int[GroupMetrics.Length];
        public SortedDictionary<string,string> amounts {get;}=new();
        public int pending {get;set;}
        public int deposits {get;set;}
    }

    static object GroupTable(ModuleDb db,JsonElement args,bool export,string facts,object[] parameters,
        Dictionary<int,int>? pending,bool includeEmpty)
    {
        // A group with no activity still needs a tier. Old bindings retain their historical attribution.
        var groups=db.Rows("""
            SELECT g.id,coalesce(nullif(g.alias,''),g.name),g.external_id,g.channel,coalesce(t.value,''),
                g.account='' AND g.generation=$p0
            FROM ws_group g LEFT JOIN ws_tier t ON t.group_id=g.id
            WHERE ($p1='' OR g.channel=$p1) AND ($p2='' OR t.value=$p2) AND ($p3=0 OR g.id=$p3) AND
            """+" "+SearchGroup.Replace("$search","$p4")+" ORDER BY 2,g.external_id,g.id",
            r=>new GroupLine(r.GetInt32(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetBoolean(5)),
            Maintenance.Generation(db,""),args.Text("groupChannel"),args.Text("tier"),args.Int("groupId"),args.Text("groupQuery"))
            .ToDictionary(x=>x.id);
        groups[0]=new GroupLine(0,"待归属","","","",false);
        var totals=new GroupLine(-1,"各行合计","","","",false);
        Dictionary<string,int> metrics=[];
        Dictionary<string,decimal> money=[];
        int people=0,records=0;
        // Count depositors across all currencies before splitting the money by currency.
        var series=db.Rows(facts+"""
             SELECT gid,metric,count(DISTINCT customer),count(*),'',0 FROM facts GROUP BY gid,metric
             UNION ALL SELECT gid,'',0,0,currency,sum(amount) FROM facts WHERE amount IS NOT NULL GROUP BY gid,currency
             UNION ALL SELECT -1,metric,count(DISTINCT customer),0,'',0 FROM facts GROUP BY metric
             UNION ALL SELECT -1,'',count(DISTINCT customer),count(*),'',0 FROM facts
            """,r=>(id:r.GetInt32(0),metric:r.GetString(1),n:r.GetInt32(2),count:r.GetInt32(3),currency:r.GetString(4),amount:r.GetInt64(5)),parameters);
        static string Money(decimal n)=>(n/100).ToString("0.00",CultureInfo.InvariantCulture);
        foreach(var item in series)
        {
            if(item.id==-1)
            {
                if(item.metric==""){people=item.n;records=item.count;}
                else metrics[item.metric]=item.n;
                continue;
            }
            var group=groups[item.id];
            if(item.currency!="")
            {
                group.amounts[item.currency]=Money(item.amount);
                money[item.currency]=money.GetValueOrDefault(item.currency)+item.amount;
                continue;
            }
            int index=Array.IndexOf(GroupMetrics,item.metric);
            group.counts[index]=item.n;
            totals.counts[index]+=item.n;
            if(item.metric=="入金"){group.deposits=item.count;totals.deposits+=item.count;}
        }
        foreach(var pair in money)totals.amounts[pair.Key]=Money(pair.Value);
        if(pending!=null)foreach(var (id,n) in pending){groups[id].pending=n;totals.pending+=n;}
        var all=groups.Values.Where(g=>includeEmpty&&g.current||g.counts.Any(n=>n>0)).ToArray();
        if(export)
        {
            string[] headers=["群组","群标识","本机群编号","群渠道","梯队","接粉人数","报名人数","回表人数","开户人数","入金人数",
                "入金笔数","待核对标识",..totals.amounts.Keys.Select(c=>c+" 已核实金额")];
            string[] Cells(GroupLine g)=>[g.name,g.key,g.id>0?g.id.ToString():"",g.channel,g.tier,
                ..g.counts.Select(n=>n.ToString()),g.deposits.ToString(),pending==null?"":g.pending.ToString(),
                ..totals.amounts.Keys.Select(c=>g.amounts.GetValueOrDefault(c,"0.00"))];
            return new {data=Workbook.Write(all.Append(totals).Select(Cells).Prepend(headers))};
        }
        var rows=all.Skip(Math.Max(0,args.Int("offset"))).Take(60).ToArray();
        var summary=new {people,records,groups=all.Count(g=>g.id>0),currencies=money.Count};
        return new {rows,total=all.Length,summary,metrics,totals,pendingCount=pending?.Values.Sum()};
    }

    static object Read(ModuleDb db, JsonElement args,bool export)
    {
        string tab=args.Text("tab",30,"客户分布"), dimension=args.Text("dimension",30,"城市");
        if(!Dimensions.TryGetValue(dimension,out string? bucket)) throw new ArgumentException("请选择统计维度。");
        var today=DateTime.Today;
        string from=Date(args,"from"),to=Date(args,"to");
        if(from!=""&&to!=""&&string.CompareOrdinal(from,to)>0) throw new ArgumentException("开始日期不能晚于结束日期。");
        var parameters=new List<object>();
        string Param(object v) { parameters.Add(v);return "$p"+(parameters.Count-1); }
        var conditions=new List<string>{"c.archived=0"};
        void Filter(string field,string column)
        {
            var v=args.Text(field);
            if(v!="") conditions.Add(column+"="+Param(v));
        }
        foreach(var field in new[]{"channel","page","assistant","rating","owner","phase"}) Filter(field,field=="owner"&&tab=="跟进进度"?"t.owner":"p."+field);
        Filter("group","c.group_name");
        bool grouped=tab=="群组入金明细",matrix=grouped && args.Flag("matrix") && !args.Flag("detail");
        string search=grouped?args.Text("groupQuery",180):"";
        bool includeEmpty=conditions.Count==1 && args.Text("currency")=="" && args.Text("metric")=="" && !args.Flag("unassigned");
        Dictionary<int,int>? pending=null;
        if(grouped && includeEmpty && (args.Flag("identities") || !args.Flag("detail") && (!export || matrix)))
        {
            object[] scope=[Maintenance.Generation(db,""),args.Text("groupChannel"),args.Text("tier"),args.Int("groupId"),from,to,search];
            pending=db.Rows(Pending+" SELECT gid,count(*) FROM unresolved GROUP BY gid",scopeReader=>(
                id:scopeReader.GetInt32(0),n:scopeReader.GetInt32(1)),scope).ToDictionary(x=>x.id,x=>x.n);
            if(args.Flag("identities"))
            {
                string[] headers=["群组","本机群编号","成员标识","姓名","首次待核对时间","原因","事件编号","群标识","群渠道","梯队"];
                var records=db.Rows(Pending+" SELECT label,gid,identity,name,stamp,reason,id,external_id,channel,tier FROM unresolved ORDER BY stamp DESC,id DESC"+
                    (export?"":" LIMIT 60 OFFSET "+Math.Max(0,args.Int("offset"))),
                    r=>Enumerable.Range(0,headers.Length).Select(i=>r.GetValue(i).ToString()!).ToArray(),scope);
                if(export) return new {data=Workbook.Write(records.Prepend(headers))};
                return new {columns=headers,rows=records,total=pending.Values.Sum()};
            }
        }
        if(args.Flag("identities")) throw new ArgumentException("请清除客户和币种筛选后再核对群成员。");
        if(grouped || tab=="群组覆盖")
        {
            conditions.Add("NOT "+Maintenance.ExcludedCustomer);
            conditions.Add($"""
                NOT EXISTS(SELECT 1 FROM ws_group_exclusion x
                    WHERE x.generation={Param(Maintenance.Generation(db,""))} AND x.phone IN {Maintenance.ExclusionKeys("c.phone")})
                """);
        }
        int? pendingCount=pending?.Values.Sum();
        var common="""
            SELECT c.id customer,c.name,c.phone,c.created_day,coalesce(p.owner,'') owner,c.group_name,
            """;
        var source=" FROM ws_customer c LEFT JOIN crm_profile p ON p.customer=c.id LEFT JOIN ws_origin o ON o.customer=c.id";
        string stamp="c.created_day",measure="'客户'",reference="0",description="coalesce(p.phase,'')",
            currency="''",amount="NULL",groupId="0",tier="''",extra="",prefix="";
        string verified="e.kind='入金' AND e.status='已核实' AND e.confirmed_minor IS NOT NULL";
        int weeks=args.Int("weeks",8);
        DateTime monday=today.AddDays(-(((int)today.DayOfWeek+6)%7));
        switch(tab)
        {
            case "首次来源":
                bucket="o.source";
                break;
            case "客户分布":break;
            case "阶段流转":
                extra=" JOIN ws_phase_log h ON h.customer=c.id";
                reference="h.id"; bucket=stamp="h.day";measure=description="h.previous||' → '||h.phase";
                break;
            case "群组覆盖":
                extra=" JOIN ws_member m ON m.customer=c.id JOIN ws_group g ON g.id=m.group_id";
                bucket="coalesce(nullif(g.alias,''),g.name)";groupId="g.id";stamp="substr(m.stamp,1,10)";
                measure="CASE WHEN m.active THEN '在群' ELSE '已退' END";description="g.external_id";
                break;
            case "跟进进度":
                source=" FROM ws_task t LEFT JOIN ws_customer c ON t.customer=c.id LEFT JOIN crm_profile p ON c.id=p.customer";
                conditions[0]="coalesce(c.archived,0)=0";
                common="SELECT coalesce(c.id,0) customer,coalesce(c.name,'未关联客户') name,coalesce(c.phone,'') phone,coalesce(c.created_day,'') created_day,t.owner,coalesce(c.group_name,'') group_name,";
                reference="t.id";stamp="t.due";description="t.title";measure="t.status";
                bucket="""
                    CASE WHEN t.status<>'待跟进' THEN t.status WHEN t.due='' THEN '未安排'
                     WHEN t.due<date('now','localtime') THEN '已逾期' WHEN t.due=date('now','localtime') THEN '今日' ELSE '后续' END
                    """;
                break;
            case "运营日报":
                int threshold=Math.Clamp(args.Int("threshold",1),1,365);
                extra=$"""
                     LEFT JOIN (SELECT customer,count(*) n FROM ws_task WHERE status='待跟进'
                     AND due<>'' AND due<=date('now','localtime','-{threshold} days') GROUP BY customer) d ON d.customer=c.id
                    """;
                bucket="CASE WHEN d.n>0 THEN '优先处理' WHEN p.hot=1 OR p.rating='A' THEN '重点联系' WHEN coalesce(p.owner,'')='' THEN '待分配' ELSE '常规' END";
                measure="coalesce(nullif(p.owner,''),'未分配')";
                stamp="date('now','localtime')";
                description="printf('逾期 %d 项 · %s · %s',coalesce(d.n,0),coalesce(nullif(p.rating,''),'未评级'),CASE WHEN p.hot THEN '热聊' ELSE '普通' END)";
                break;
            case "业务走势":
            case "业务转化":
            case "入金汇总":
            case "多维转化":
            case "群组入金明细":
                if(tab=="业务走势")
                {
                    if(weeks is not (4 or 8 or 12)) throw new ArgumentException("请选择 4、8 或 12 周。");
                    from=Day(monday.AddDays(7*(1-weeks))); to=Day(today);
                }
                extra=" JOIN ws_entry e ON e.customer=c.id";
                conditions.Add("e.removed=0");
                stamp="e.day";reference="e.id";description="e.title||' · '||e.status";
                measure="e.kind";
                amount="CASE WHEN "+verified+" THEN e.confirmed_minor END";
                currency="CASE WHEN "+verified+" THEN e.currency ELSE '' END";
                if(tab=="业务转化"){bucket="e.kind";measure="e.status";}
                if(tab=="入金汇总"){conditions.Add(verified);bucket="e.currency";}
                if(tab=="业务走势") bucket="e.day";
                if(tab is "业务转化" or "业务走势") { Filter("kind","e.kind"); Filter("status","e.status"); }
                if(tab is "入金汇总" or "群组入金明细") Filter("currency","e.currency");
                if(tab=="多维转化")
                {
                    extra=" LEFT JOIN (SELECT id,customer,title,day,status,kind,currency,confirmed_minor,removed FROM ws_entry UNION ALL SELECT 0,id,'新建客户',created_day,'','新增','',NULL,0 FROM ws_customer) e ON e.customer=c.id";
                    conditions.Add("(e.kind<>'入金' OR ("+verified+"))");
                    conditions.Add("e.status NOT IN ('已取消','已撤销')");
                }
                if(tab=="群组入金明细")
                {
                    // The first observation must already exist on the operation day. Ties remain unassigned.
                    prefix="""
                        first AS (SELECT customer,min(stamp) stamp FROM ws_first_member GROUP BY customer),
                        attribution AS (
                          SELECT f.customer,f.stamp,CASE WHEN count(*)=1 THEN min(m.group_id) END g
                          FROM first f JOIN ws_first_member m ON m.customer=f.customer AND m.stamp=f.stamp
                          GROUP BY f.customer
                        ),
                        attributed AS (
                          SELECT e.*,CASE WHEN substr(a.stamp,1,10)<=e.day THEN a.g END g,
                            CASE WHEN a.stamp IS NULL THEN '没有在群记录'
                                 WHEN substr(a.stamp,1,10)>e.day THEN '首次在群晚于登记日'
                                 WHEN a.g IS NULL THEN '多个群首次记录时间相同'
                                 ELSE '首次在群' END reason,a.stamp
                          FROM ws_entry e LEFT JOIN attribution a ON a.customer=e.customer
                          WHERE e.removed=0 AND ((e.kind='报名' AND e.status<>'已取消') OR (e.kind='开户' AND e.status='已开户')
                            OR (e.kind='入金' AND e.status='已核实' AND e.confirmed_minor IS NOT NULL))
                        ),
                        activity(customer,g,day,kind,id,title,status,currency,confirmed_minor,removed,reason,stamp,reference) AS (
                          SELECT customer,group_id,substr(stamp,1,10),'接粉',0,'首次在群记录','已记录','',NULL,0,
                            '本群首次在群',stamp,'' FROM ws_first_member
                          UNION ALL SELECT customer,g,day,kind,id,title,status,currency,confirmed_minor,0,
                            reason,stamp,json_extract(details,'$.reference') FROM attributed
                          UNION ALL SELECT customer,g,coalesce(nullif(json_extract(details,'$.returned'),''),day),
                            '回表',id,title,status,'',NULL,0,reason,stamp,json_extract(details,'$.reference')
                          FROM attributed WHERE kind='报名' AND status='已确认'
                        ),
                        """;
                    extra=" JOIN activity e ON e.customer=c.id LEFT JOIN ws_group g ON g.id=e.g LEFT JOIN ws_tier v ON v.group_id=g.id";
                    Filter("groupChannel","g.channel");
                    bucket="coalesce(nullif(g.alias,''),g.name,'待归属')";groupId="coalesce(g.id,0)";
                    tier="coalesce(v.value,'')"; Filter("tier","v.value");
                    if(search!="")conditions.Add(SearchGroup.Replace("$search",Param(search)));
                    if(args.Flag("unassigned"))conditions.Add("e.g IS NULL");
                    common="SELECT c.id customer,c.name,c.phone,c.created_day,coalesce(p.owner,'') owner,"+bucket+"""
                         group_name,coalesce(g.external_id,'') external_id,coalesce(g.channel,'') group_channel,
                         e.reason attribution,e.stamp observed,e.reference,
                        """;
                }
                break;
            default:throw new ArgumentException("请选择报表。");
        }
        bool conversion=tab is "群组入金明细" or "多维转化";
        if(conversion) Filter("metric","e.kind");
        if(from!="") conditions.Add(stamp+">="+Param(from));
        if(to!="") conditions.Add(stamp+"<="+Param(to));
        if(args.Int("groupId")>0) conditions.Add(groupId+"="+Param(args.Int("groupId")));
        bool detail=args.Flag("detail"),people=args.Flag("people");
        if(detail && people && tab=="跟进进度") conditions.Add("c.id IS NOT NULL");
        var facts=$"""
            WITH {prefix} facts AS (
              {common} coalesce(nullif({bucket},''),'未登记') label,{measure} metric,{reference} ref,
                  {stamp} day,{description} description,{currency} currency,{amount} amount,{groupId} gid,{tier} tier
              {source} {extra} WHERE {string.Join(" AND ",conditions)}
            )
            """;
        if(tab=="业务走势")
        {
            var counts=db.Rows(facts+" SELECT day,count(*) FROM facts GROUP BY day",r=>(day:r.GetString(0),n:r.GetInt32(1)),parameters.ToArray()).ToDictionary(x=>x.day,x=>x.n);
            var series=Enumerable.Range(1-weeks,weeks).Select(i=>{
                var date=monday.AddDays(i*7);
                var n=Enumerable.Range(0,Math.Min(7,(today-date).Days+1)).Select(j=>counts.GetValueOrDefault(Day(date.AddDays(j)))).ToArray();
                return new {from=Day(date),to=Day(date.AddDays(n.Length-1)),open=n[0],close=n[^1],high=n.Max(),low=n.Min(),total=n.Sum(),days=n};
            }).ToArray();
            return new {series};
        }
        if(matrix) return GroupTable(db,args,export,facts,parameters.ToArray(),pending,includeEmpty);
        if(detail&&args.TryGetProperty("row",out var row)&&row.ValueKind==JsonValueKind.Object)
        {
            facts+=" , selected AS (SELECT * FROM facts WHERE label="+Param(row.Text("label",300))+
                " AND metric="+Param(row.Text("metric",300))+" AND currency="+Param(row.Text("currency"))+" AND gid="+Param(row.Int("gid"))+")";
        }
        else facts+=" , selected AS (SELECT * FROM facts)";
        var query=detail ? people ? """
            SELECT customer,name,phone,owner,group_name,count(*),max(day) FROM selected
            GROUP BY customer ORDER BY name,customer
            """ : """
            SELECT customer,name,phone,owner,group_name,ref,day,metric,description,currency,amount FROM selected
            ORDER BY day DESC,ref DESC,customer DESC
            """ : """
            SELECT label,metric,gid,tier,count(DISTINCT nullif(customer,0)),count(*),currency,sum(amount),count(DISTINCT customer) FILTER(WHERE amount IS NOT NULL)
            FROM selected GROUP BY label,metric,gid,tier,currency ORDER BY 6 DESC,label,metric,gid,currency
            """;
        string[] columns=detail ? people ? ["客户编号","姓名","号码","负责人","来源群","记录数","最近日期"] :
            ["客户编号","姓名","号码","负责人","来源群","记录编号","日期","指标","说明","币种","已核实金额"] :
            ["分组","指标","群编号","梯队","客户数","记录数","币种","已核实金额","核实人数"];
        if(grouped && detail)
        {
            if(people)
            {
                bool byGroup=args.Flag("byGroup");
                var unique=byGroup?"gid,customer":"customer";
                query=$"""
                    SELECT customer,name,phone,owner,CASE WHEN count(DISTINCT gid)>1 THEN count(DISTINCT gid)||' 个群组' ELSE group_name END,
                        count(*),min(day),CASE WHEN count(*)=1 AND ref>0 THEN ref END,
                        CASE WHEN count(DISTINCT gid)=1 THEN external_id END
                    FROM selected GROUP BY {unique} ORDER BY name,customer,min(gid)
                    """;
                columns=["客户编号","姓名","号码","负责人","归属群","记录数","最早日期","原单","群标识"];
            }
            else
            {
                query="""
                    SELECT customer,name,phone,owner,group_name,nullif(ref,0),day,metric,description,currency,amount,
                        attribution,observed,external_id,group_channel,tier,reference
                    FROM selected ORDER BY day DESC,ref DESC,customer DESC,gid
                    """;
                columns[4]="归属群";
                columns=[..columns,"归属依据","首次在群时间","群标识","群渠道","梯队","业务编号"];
            }
        }
        static string Format(SqliteDataReader row,int i,int monetary)
        {
            if(row.IsDBNull(i)) return "";
            return i==monetary?(row.GetInt64(i)/100m).ToString("0.00",CultureInfo.InvariantCulture):row.GetValue(i).ToString()!;
        }
        var limited=export?"":" LIMIT 60 OFFSET "+Math.Max(0,args.Int("offset"));
        var rows=db.Rows(facts+" "+query+limited,
            r=>Enumerable.Range(0,r.FieldCount).Select(i=>Format(r,i,detail?(people?-1:10):7)).ToArray(),parameters.ToArray());
        if(export)return new {data=Workbook.Write(rows.Prepend(columns))};
        var total=rows.Count<60?args.Int("offset")+rows.Count:db.Id(facts+" SELECT count(*) FROM ("+query+")",parameters.ToArray());
        var summary=db.Rows(facts+" SELECT count(DISTINCT nullif(customer,0)),count(*),count(DISTINCT gid),count(DISTINCT currency) FILTER(WHERE amount IS NOT NULL) FROM selected",
            r=>new {people=r.GetInt32(0),records=r.GetInt32(1),groups=r.GetInt32(2),currencies=r.GetInt32(3)},parameters.ToArray()).Single();
        var metrics=conversion&&!detail ? db.Rows(facts+" SELECT metric,count(DISTINCT customer) FROM selected GROUP BY metric",
            r=>(key:r.GetString(0),value:r.GetInt32(1)),parameters.ToArray()).ToDictionary(x=>x.key,x=>x.value) : null;
        return new {columns,rows,total,summary,metrics,pendingCount};
    }
}
