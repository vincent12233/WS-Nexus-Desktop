using System.Text.Json;
using Microsoft.Data.Sqlite;
using Row=System.Collections.Generic.Dictionary<string,string>;

namespace Nexus;

// The source belongs to one unlocked window. Keep only duplicate positions
// between pages, never another copy of the original directory.
internal sealed class LegacyRegistry
{
    readonly Dictionary<int,(string type,string message)> issues=[];

    // Only project registration fields, even if a backup also contains private
    // messages or settings. An invalid type cannot masquerade as an empty slot.
    static string Columns(params string[] fields)=>string.Join(',',fields.Select(field=>$"""
        CASE WHEN e.type='object' THEN
            CASE coalesce(json_type(e.value,'$.{field}'),'null')
              WHEN 'null' THEN '' WHEN 'text' THEN e.value->'$.{field}'
              WHEN 'integer' THEN e.value->'$.{field}' END END
        """));
    static readonly string Identity=Columns("phone","device","code");
    static readonly string Details=Columns("role","channel","note","id","createdAt","updatedAt");
    const string Numbers=" FROM main.app_state a,json_each(a.json,'$.phoneRegistry') e WHERE a.id=1";

    static string? Text(SqliteDataReader reader,int index,bool ws=false)
    {
        if(reader[index] is not string text)return null;
        // SQLite's ->> can truncate a string at an embedded NUL. Decode -> as
        // JSON instead, so a partial phone number can never look valid.
        if(!ws && text.StartsWith('"'))
        {
            try {text=JsonSerializer.Deserialize<string>(text)!;}
            catch(JsonException){return null;}
        }
        return text.Contains('\0')?null:text;
    }

    internal long Count(ModuleDb sql,bool ws)
    {
        issues.Clear();
        if(ws)
        {
            // CrmPhoneRegistry stores one row per international number, without a rowid.
            if(sql.Id("""
                SELECT 1 FROM pragma_table_list WHERE schema='main' AND name='phone_registry'
                    AND type='table' AND wr=1 AND
                    (SELECT count(*) FROM pragma_table_info('phone_registry','main')
                      WHERE name IN ('phone','device','code','role','channel','updated')
                        AND pk=(name='phone'))=6
                """)!=1)throw new InvalidDataException("旧 WS 手机号登记表缺失或格式不符。");
            return sql.Id("SELECT count(*) FROM main.phone_registry");
        }

        var type=sql.Scalar("SELECT json_type(json,'$.phoneRegistry') FROM main.app_state WHERE id=1");
        if(type==null)return 0;
        if(type as string!="array")throw new InvalidDataException("知客手机号登记清单格式有误，请检查原库。");

        // A later page must never overwrite an earlier row, even when opened first.
        // As in Registry.Batch, two filled rows may share a position but a vacancy may not.
        Dictionary<string,int> seen=[];
        Dictionary<(string,string),(int line,bool empty)> slots=[];
        return sql.Rows($"SELECT e.key+1,{Identity}"+Numbers+" ORDER BY e.key",r=>{
            int line=r.GetInt32(0);
            if(Text(r,1) is not string phone || Text(r,2) is not string location || Text(r,3) is not string code)return 0;
            string key=Registry.PhoneKey(phone),device=location.Trim(),slot=code.Trim();
            if(key!="" && seen.TryGetValue(key,out int first))
                issues[line]=("phone",$"号码与原库第 {first} 行重复，请核对。");
            else if(device!="" && slot!="" && slots.TryGetValue((device,slot),out var prior) && (prior.empty || key==""))
                issues[line]=("position",$"待补位置与原库第 {prior.line} 行重复，请核对。");
            else
            {
                if(key!="")seen.Add(key,line);
                if(device!="" && slot!="")slots.TryAdd((device,slot),(line,key==""));
            }
            return 0;
        }).Count;
    }

    internal List<Row> Read(ModuleDb sql,bool ws,int offset,int limit)
    {
        if(ws)return sql.Rows("""
            SELECT phone,device,code,role,channel,'',phone,'',updated
            FROM main.phone_registry ORDER BY phone LIMIT $p0 OFFSET $p1
            """,r=>Record(r,true,++offset),limit,offset);
        return sql.Rows($"SELECT {Identity},{Details}"+Numbers+
            " AND e.key>=$p0 AND e.key<$p1 ORDER BY e.key",
            r=>Record(r,false,++offset),offset,(long)offset+limit);
    }

    static readonly string[] Fields=["phone","device","slot","role","channel","note","sourceId","sourceCreated","sourceUpdated"];

    Row Record(SqliteDataReader reader,bool ws,int line)
    {
        Row row=[];
        for(int i=0;i<Fields.Length;i++)
        {
            string? text=Text(reader,i,ws);
            if(text==null)
            {
                row["issue"]="原登记字段格式有误，请回原库核对后重新导入。";
                text="";
            }
            row[Fields[i]]=text;
        }
        if(row["sourceId"]=="")row["sourceId"]="第"+line+"行";
        if(row.ContainsKey("issue"))row["rule"]="unreadable";
        else if(ws)
        {
            row["rule"]="international";
            if(LegacyWs.OriginalPhone(row["phone"],row["phone"])==null)row["issue"]=International;
        }
        else if(issues.TryGetValue(line,out var issue))
        {
            row["rule"]=issue.type;
            row["issue"]=issue.message;
        }
        return row;
    }

    const string International="旧 WS 登记需为含 + 和区号的国际号码，请核对原行。";

    // Corrections and repeated previews must still respect the original source conflict.
    internal static string Review(JsonElement rule,string phone,string device,string slot)
    {
        var kind=rule.GetProperty("type").GetString();
        if(kind=="international")return LegacyWs.OriginalPhone(phone,phone)==null?International:"";
        if(kind=="phone" && phone!="" && Registry.PhoneKey(phone)!=rule.GetProperty("phone").GetString())return "";
        if(kind=="position" && (device!=rule.GetProperty("device").GetString() || slot!=rule.GetProperty("slot").GetString()))return "";
        return rule.GetProperty("issue").GetString()!;
    }
}
