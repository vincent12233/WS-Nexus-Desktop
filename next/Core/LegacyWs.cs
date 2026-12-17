using Microsoft.Data.Sqlite;

namespace Nexus;

// CrmGovernance.ExportPortable leaves the V31 customer tables intact. Read only the
// master data behind reporting_customer, without executing any views in the file.
internal static class LegacyWs
{
    static readonly string[] Tables=["customer","customer_ops","customer_created","archived","excluded",
        "workspace_origin","preference","account","feed_state","reaction"];
    internal const string Eligible = """
        WHERE NOT EXISTS(SELECT 1 FROM main.archived a WHERE a.customer_id=c.id)
          AND NOT EXISTS(SELECT 1 FROM main.excluded e WHERE e.phone=c.phone)
        """;

    internal static void Check(ModuleDb sql,params string[] extra)
    {
        if(sql.Id("PRAGMA main.user_version")!=31)
            throw new InvalidDataException("请选择旧 WS 第 31 版导出的换机资料包。");
        var tables=sql.Rows("PRAGMA main.table_list",r=>r.GetString(2)=="table"?r.GetString(1):"");
        if(!Tables.All(tables.Contains) || !extra.All(tables.Contains))
            throw new InvalidDataException("旧 WS 换机资料包缺少必要的资料表。");
        if(sql.Id("""
            SELECT 1 FROM main.workspace_origin
            WHERE singleton=1 AND kind='普通' AND length(id)=32 AND id NOT GLOB '*[^0-9A-Fa-f]*'
              AND NOT EXISTS(SELECT 1 FROM main.preference WHERE name='demo-seeded')
              AND NOT EXISTS(SELECT 1 FROM main.account WHERE folder<>'')
              AND NOT EXISTS(SELECT 1 FROM main.feed_state)
            """)!=1)
            throw new InvalidDataException("请从旧 WS 普通工作区重新导出换机资料包，不能导入演示或仍绑定接收目录的资料。");
    }

    internal static (long Total,long Eligible) Inspect(ModuleDb sql)
    {
        Check(sql);
        return (sql.Id("SELECT count(*) FROM main.customer"),sql.Id("SELECT count(*) FROM main.customer c "+Eligible));
    }

    internal static List<Dictionary<string,string>> Read(ModuleDb sql,int offset,int limit)
    {
        Check(sql);
        return sql.Rows($"""
            SELECT c.phone AS standard,c.id AS line,c.name,c.raw AS phone,c.profession AS job,c.city,c.age,c.investor,c.years,
                c.notes AS note,c.active AS hot,c.vip,o.owner,o.stage AS phase,o.qualification AS rating,
                o.channel,o.source_page AS page,o.assistant,substr(b.at,1,10) AS created_day
            FROM main.customer c LEFT JOIN main.customer_ops o ON o.customer_id=c.id
            LEFT JOIN main.customer_created b ON b.customer_id=c.id
            {Eligible}
            ORDER BY c.id LIMIT $p0 OFFSET $p1
            """,Profile,limit,offset);
    }

    internal static string? OriginalPhone(string raw,string standard)
    {
        // CrmStore.Normalize accepted all whitespace. The current normalizer removes ordinary spaces.
        raw=string.Concat(raw.Select(c=>char.IsWhiteSpace(c)?' ':c));
        var phone=string.Concat(raw.Where(c=>!" ()-.".Contains(c)));
        return phone.Length is >=8 and <=16 && phone[0]=='+' && phone[1]!='0' &&
            phone[1..].All(char.IsAsciiDigit) && phone==standard ? raw : null;
    }

    static Dictionary<string,string> Profile(SqliteDataReader r)
    {
        Dictionary<string,string> row=new(StringComparer.Ordinal);
        for(int i=1;i<r.FieldCount;i++)row[r.GetName(i)]=r.IsDBNull(i)?"":r.GetString(i);
        Dictionary<string,string> Issue(string message)=>new(){["line"]=row["line"],["transferIssue"]=message};
        if(OriginalPhone(row["phone"],r.GetString(0)) is not {} phone)
            return Issue("原始号码与标准号码不一致或区号无效，请核对旧 WS 主档。");
        row["phone"]=phone;
        if(row["investor"] is not ("" or "0" or "1") || row["hot"] is not ("0" or "1") || row["vip"] is not ("0" or "1"))
            return Issue("股民、热聊或 VIP 标记无效，请核对旧 WS 主档。");
        if(row["age"]!="" && (!int.TryParse(row["age"],out int age) || age is <0 or >120) ||
           row["years"]!="" && (!int.TryParse(row["years"],out int years) || years<0))
            return Issue("年龄或投资年限无效，请核对旧 WS 主档。");
        row["investor"]=row["investor"] switch {"1"=>"是","0"=>"否",_=>""};
        return row;
    }
}
