using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

internal static class LegacyZhike
{
    // Zhike 6.1, migrations/034-designated-group-reads.sql. Different branches reused version numbers.
    const string Checksum="d39cb271909b9c243848bab46059a181260519b0c9212d0f9a40aeee79647043";
    static readonly string[] Tables=["schema_migrations","app_state","customers","customer_merges",
        "ws_group_exclusions","crm_identity_conflicts"];

    // server.mjs maintains this projection in the same transaction as app_state.
    // Profile-only reads never need the state document.
    const string Eligible="""
        FROM main.customers c
        WHERE c.deleted=0
          AND NOT EXISTS(SELECT 1 FROM main.customer_merges WHERE duplicate_id=c.id AND status='committed')
          AND NOT EXISTS(SELECT 1 FROM main.ws_group_exclusions WHERE phone=c.phone_normalized)
          AND c.phone_normalized NOT IN (SELECT canonical_phone FROM main.crm_identity_conflicts
              WHERE status='open' AND canonical_phone<>'')
          AND c.id NOT IN (SELECT ids.value FROM main.crm_identity_conflicts f,json_each(f.customer_ids_json) ids
              WHERE f.status='open' AND ids.type='text')
        """;

    internal static void Check(ModuleDb sql)
    {
        var tables=sql.Rows("PRAGMA main.table_list",r=>r.GetString(2)=="table"?r.GetString(1):"");
        if(sql.Id("PRAGMA main.user_version")!=34 || !Tables.All(tables.Contains) ||
            sql.Id("SELECT max(version) FROM main.schema_migrations")!=34 ||
            sql.Scalar("SELECT checksum FROM main.schema_migrations WHERE version=34") as string!=Checksum)
            throw new InvalidDataException("请选择知客 6.1 的完整主库副本（第 34 版）。");
    }

    internal static (long Total,long Eligible) Inspect(ModuleDb sql)
    {
        Check(sql);
        return (sql.Id("SELECT count(*) FROM main.customers"),sql.Id("SELECT count(*) "+Eligible));
    }

    internal static List<Dictionary<string,string>> Read(ModuleDb sql,int offset,int limit)
    {
        Check(sql);
        return Profiles(sql,false," ORDER BY c.id LIMIT $p0 OFFSET $p1",limit,offset);
    }

    internal static Dictionary<string,Dictionary<string,string>> Owners(ModuleDb sql,IEnumerable<string> ids)=>
        Profiles(sql,true," AND c.id IN (SELECT value FROM json_each($p0))",JsonSerializer.Serialize(ids.Distinct()))
            .ToDictionary(row=>row["line"]);

    static List<Dictionary<string,string>> Profiles(ModuleDb sql,bool identityOnly,string filter,params object[] args)
    {
        var blocked=sql.Rows("""
            SELECT phone FROM main.ws_group_exclusions
            UNION ALL SELECT canonical_phone FROM main.crm_identity_conflicts WHERE status='open'
            """,r=>r.GetString(0)).ToHashSet();
        return sql.Rows("SELECT c.id,c.phone_normalized,c.data_json "+Eligible+filter,r=>Profile(r,blocked,identityOnly),args);
    }

    // Match the old comparison key only for validation. Never write it over the raw number.
    internal static string Key(string phone)
    {
        var digits=string.Concat(phone.Normalize(NormalizationForm.FormKC).Where(char.IsAsciiDigit));
        if(digits.StartsWith("00",StringComparison.Ordinal))digits=digits[2..];
        return digits.Length==12 && digits.StartsWith("91",StringComparison.Ordinal)?digits[2..]:digits;
    }

    static string Value(JsonElement field)=>field.ValueKind switch {
        JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False=>field.ToString().Trim(),
        _=>""
    };

    static Dictionary<string,string> Profile(SqliteDataReader record,HashSet<string> blocked,bool identityOnly)
    {
        var id=record.GetString(0);
        Dictionary<string,string> Issue(string message)=>new(){["line"]=id,["transferIssue"]=message};
        JsonDocument data;
        try { data=JsonDocument.Parse(record.GetString(2)); }
        catch(JsonException){return Issue("知客主档格式损坏，请在原库核对。");}
        using(data)
        {
            var row=data.RootElement;
            if(row.ValueKind!=JsonValueKind.Object)return Issue("知客主档格式无效。");
            string Get(string key)=>row.TryGetProperty(key,out var v) && Value(v) is string s && s!="—"?s:"";
            IEnumerable<string> Items(string key)=>row.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.Array
                ?v.EnumerateArray().Select(Value).Where(x=>x!=""):[];
            string First(params string[] keys)=>keys.Select(Get).FirstOrDefault(x=>x!="")??"";
            if(Get("id")!=id || Get("deleted") is not ("" or "False" or "0") || Get("duplicateOf")!="")
                return Issue("知客主档编号或回收状态不一致。");
            var phone=First("rawPhone","phone");
            var key=record.GetString(1);
            if(key.Length is <8 or >15 || Key(phone)!=key || Get("phone") is {Length:>0} normalized && Key(normalized)!=key)
                return Issue("知客原始号码与标准号码或索引不一致，请核对号码和区号。");
            if(Items("phones").Concat(Items("phoneNumbers")).Concat(Items("legacyPhones")).Any(n=>blocked.Contains(Key(n))))
                return Issue("知客其他号码命中排除或身份冲突，请先在原库核实。");
            if(identityOnly)return new(){
                ["line"]=id,["name"]=Get("name"),["phone"]=phone,["assistant"]=Get("assistant"),
                ["channel"]=Get("channel"),["group"]=Get("group")
            };

            // A legacy default of investor=false alone does not mean the customer said no.
            string[] aliases=["investor","is_investor","isInvestor"];
            bool confirmed=Get("investorExplicit")=="True" ||
                Items("manualLockedFields").Concat(Items("aiLockedFields")).Any(aliases.Contains);
            var flags=aliases.Select(k=>Get(k).ToLowerInvariant() switch {
                "是" or "有" or "股民" or "是股民" or "投资者" or "true" or "yes" or "y" or "1"=>"是",
                "否" or "无" or "非股民" or "不是股民" or "不是投资者" or "false" or "no" or "n" or "0"
                    when k!="investor" || confirmed=>"否",
                _=>""
            }).Where(v=>v!="").Distinct().ToArray();
            string investor=flags.Length==1?flags[0]:"";
            string date=Get("registered"),vip=Get("vipNumber");
            var notes=new List<string>{Get("note")};
            if(date.Length>10 && date[10] is 'T' or ' '){notes.Add("原登记时间 "+date);date=date[..10];}
            if(Get("lastFollow") is {Length:>0} follow)notes.Add("原表最后跟进 "+follow);
            if(Get("due") is {Length:>0} due)notes.Add("原计划 "+due);
            return new() {
                ["line"]=id,["name"]=Get("name"),["phone"]=phone,["city"]=Get("city"),
                ["job"]=First("occupation","job","work"),["age"]=Get("age"),["investor"]=investor,
                ["years"]=investor=="是"?First("investment_years","investmentYears"):"",
                ["channel"]=First("source","channel"),["page"]=Get("page"),["assistant"]=Get("assistant"),
                ["group_code"]=Get("group"),["group_status"]=Get("status"),["phase"]=Get("phase"),
                ["rating"]=Get("qualification"),["tags"]=string.Join("、",Items("tags")),
                ["hot"]=Get("hot") is "True" or "是" or "1"?"1":"0",["vip_code"]=vip,["vip"]=vip!=""?"1":"0",
                ["created_day"]=date,["note"]=string.Join("\n",notes.Where(n=>n!=""))
            };
        }
    }
}
