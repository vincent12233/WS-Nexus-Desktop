using System.Globalization;
using System.Text;
using System.Text.Json;
using Row=System.Collections.Generic.Dictionary<string,string>;

namespace Nexus;

internal static class LegacyZhikeEntries
{
    // Only the explicitly selected array can cross the SQLite boundary.
    static (string Path,string Prefix) Scope(string scope)=>scope switch {
        "跟票"=>("$.tickets","ZK-T-"), "报名"=>("$.registrations","ZK-R-"),
        "入金"=>("$.deposits","ZK-D-"), "跟进"=>("$.followups","ZK-F-"),
        _=>throw new ArgumentException("请选择知客跟票、报名、入金或跟进。")
    };

    internal static (long Total,long Eligible) Inspect(ModuleDb sql,string scope)
    {
        var (path,_)=Scope(scope);
        LegacyZhike.Check(sql);
        var type=sql.Scalar("SELECT json_type(json,$p0) FROM main.app_state WHERE id=1",path) as string;
        if(type==null)return (0,0);
        if(type!="array")throw new InvalidDataException("知客"+scope+"明细格式有误，请检查旧库。");
        // Zhike requires a unique id per array. Check across page boundaries too.
        var total=sql.Id("""
            SELECT CASE WHEN count(ref)=count(DISTINCT ref) THEN count(*) ELSE -1 END
            FROM (SELECT CASE WHEN e.type='object' THEN nullif(trim(json_extract(e.value,'$.id')),'') END ref
                  FROM main.app_state a,json_each(a.json,$p0) e WHERE a.id=1)
            """,path);
        if(total<0)throw new InvalidDataException("知客"+scope+"存在重复业务编号，请先在旧库核对。");
        return (total,total);
    }

    internal static List<Row> Read(ModuleDb sql,string scope,int offset,int limit)
    {
        var (path,prefix)=Scope(scope);
        LegacyZhike.Check(sql);
        var page=sql.Rows("""
            SELECT CASE WHEN e.type='object' THEN e.value ELSE '{}' END
            FROM main.app_state a,json_each(a.json,$p0) e
            WHERE a.id=1 AND e.key>=$p1 AND e.key<$p2 ORDER BY e.key
            """,r=>JsonSerializer.Deserialize<JsonElement>(r.GetString(0)),path,offset,(long)offset+limit);
        var owners=LegacyZhike.Owners(sql,page.Select(item=>Field(item,"customerId")));
        var rows=new List<Row>(page.Count);
        int capacity=5000-page.Count;
        foreach(var item in page)
        {
            var customer=Field(item,"customerId");
            owners.TryGetValue(customer,out var owner);
            var entries=Convert(item,scope,prefix,customer,owner,++offset,capacity+1);
            capacity-=entries.Count-1;
            rows.AddRange(entries);
        }
        return rows;
    }

    static string Field(JsonElement item,string key)
    {
        if(!item.TryGetProperty(key,out var v) || v.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))return "";
        var text=v.ToString().Trim();
        return text=="—"?"":text;
    }

    static string Join(params string[] parts)=>string.Join("\n",parts.Where(s=>s!=""));
    static (string Day,string Stamp) When(string value)
    {
        var culture=CultureInfo.InvariantCulture;
        if(DateOnly.TryParseExact(value,["yyyy-MM-dd","yyyy-M-d","yyyy/M/d","yyyy.MM.dd"],culture,DateTimeStyles.None,out var date))
        {
            var day=date.ToString("yyyy-MM-dd",culture);
            return (day,day);
        }
        // Preserve the wall time printed by Zhike, even when migrating in a different time zone.
        if(DateTimeOffset.TryParseExact(value.Replace(' ','T'),["yyyy-MM-ddTHH:mm:ss.FFFFFFFK","yyyy-MM-ddTHH:mmK"],
            culture,DateTimeStyles.None,out var stamp))
            return (value[..10],stamp.ToString("yyyy-MM-ddTHH:mm:ss",culture));
        return ("","");
    }

    static List<Row> Convert(JsonElement item,string scope,string prefix,string customer,Row? owner,int index,int capacity)
    {
        string Get(string key)=>Field(item,key);
        string First(params string[] keys)=>keys.Select(Get).FirstOrDefault(x=>x!="")??"";
        string Label(string label,string value)=>value!=""?label+" "+value:"";
        var id=Get("id");
        List<Row> Issue(string message)=>[new(){["line"]=id,["transferIssue"]=message}];
        if(id.Length is 0 or >120 || id.Any(char.IsControl) || item.GetProperty("id").ToString()!=id)
        {
            id="第"+index+"条";
            return Issue("知客业务编号缺失或无效。");
        }
        if(customer=="" || owner==null)return Issue("知客客户主档不存在、已移除、已合并、被排除或有身份冲突。");
        if(owner.TryGetValue("transferIssue",out var issue))return Issue(issue);
        if(owner["name"]=="" || new[]{"customer","customerName"}.Select(Get).Any(n=>n!="" && n!=owner["name"]))
            return Issue("知客客户姓名缺失或与主档不一致。");
        if(new[]{"phone","rawPhone"}.Select(Get).Any(n=>n!="" && LegacyZhike.Key(n)!=LegacyZhike.Key(owner["phone"])))
            return Issue("知客业务号码与主档号码不一致。");

        var status=Get("status");
        if(item.TryGetProperty("deleted",out var deleted) && deleted.ToString() is not ("" or "False" or "0"))
            return Issue("知客业务已移除。");
        if(status=="客户自述" || Get("verificationSource")=="ws-customer-statement")
            return Issue("客户自述未核实，不能作为业务记录。");
        var date=Get("date");
        var (day,stamp)=When(date);
        var row=new Row{["line"]=id,["customerSourceId"]=customer,["reference"]=prefix+id,
            ["name"]=owner["name"],["phone"]=owner["phone"],["day"]=day};
        var time=date.Length>10?"原时间 "+date:"";
        if(scope!="跟票" && day=="")return Issue("知客业务日期缺失或无效。");
        if(scope=="跟进")
        {
            if(status is not ("" or "completed" or "已完成"))return Issue("知客跟进未完成或状态不明确。");
            var result=First("result","note");
            if(result=="")return Issue("知客跟进缺少实际结果或备注。");
            row["stamp"]=stamp;
            row["result"]=Join(result,Label("方式",Get("method")),Label("原计划",Get("nextDate")),date==stamp?"":time);
            return [row];
        }

        row["owner"]=First("owner","assistant") is {Length:>0} assistant?assistant:owner["assistant"];
        row["source"]=scope=="报名"?Get("source"):Get("channel") is {Length:>0} channel?channel:owner["channel"];
        var group=scope=="报名"?"":Get("group") is {Length:>0} code?code:owner["group"];
        string external=Get("externalRef"),trade=Get("tradeRef");
        row["note"]=Join(Get("note"),Label("原群编号",group),Label("原状态",status),time,
            scope!="入金"?Label("原外部流水号",external):"",
            trade!=external && (scope!="入金" || external!="")?Label("原交易编号",trade):"");
        if(scope=="报名")
        {
            if(status!="已报名")return Issue("仅迁移知客中明确为已报名的记录。");
            row["status"]="待确认";
            return [row];
        }

        bool confirmed=status is "已确认" or "已核实" or "已完成" or "confirmed" or "verified" or "completed";
        if(scope=="入金")
        {
            if(!confirmed && status is not ("已入金" or "待核实" or "待确认"))return Issue("知客入金状态不明确。");
            string amount=Get("amount"),currency=Get("currency").ToUpperInvariant();
            if(currency.Length!=3 || !currency.All(char.IsAsciiLetter))return Issue("知客入金缺少有效的三位币种。");
            int dot=amount.IndexOf('.');
            if(dot>=0 && amount.Length-dot>3 ||
               !decimal.TryParse(amount,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var n) ||
               n<=0 || n>999999999999.99m)return Issue("知客入金金额应为正数，整数不超过十二位，最多两位小数。");
            row["amount"]=amount;
            row["currency"]=currency;
            row["external"]=external!=""?external:trade;
            row["status"]="待核实";
            return [row];
        }

        if(!confirmed && status!="已跟票")return Issue("知客跟票尚未确认或状态不明确。");
        var title=First("product","productCode","stockCode","stock_code","stock","symbol","securityCode","code","ticketProduct");
        if(title is "" or "未指定")return Issue("知客跟票缺少产品或代码。");
        var products=Products(title);
        if(products.Length==0 || products.Any(p=>p=="未指定" || p.Length>150))return Issue("知客跟票产品名缺失或过长。");
        if(products.Length>1 && First("quantity","qty","volume")!="")
            return Issue("多个产品共用申报数量，请先按产品拆分确认。");
        var buy=First("buyDate","purchaseDate","buy_time");
        var sell=First("sellDate","saleDate","sell_time");
        var direction=Get("direction").ToLowerInvariant();
        if(buy=="" && direction is "买入" or "购买" or "购入" or "买" or "buy" or "b")buy=date;
        if(sell=="" && direction is "卖出" or "卖" or "sell" or "s")sell=date;
        if(buy=="" && sell=="")return Issue("知客跟票缺少明确的买入或卖出日期。");
        if(products.Length*(buy!="" && sell!=""?2:1)>capacity)
            return Issue("本批拆分后超过 5000 条，请通过导出表单独迁移该原单。");
        row["status"]="跟进中";
        var entries=new List<Row>(2);
        foreach(var (value,part,suffix) in new[]{(buy,"买入","-B"),(sell,"卖出","-S")})
        {
            if(value=="")continue;
            var (when,_)=When(value);
            if(when=="")return Issue("知客跟票"+part+"日期无效，请核对整单。");
            for(int i=0;i<products.Length;i++)
            {
                var reference=prefix+id+(i==0?"":"-P"+(i+1))+suffix;
                if(reference.Length>128)return Issue("知客跟票拆分后的编号过长，请通过导出表单独迁移。");
                entries.Add(new(row){["reference"]=reference,["direction"]=part,["sourcePart"]=part,
                    ["day"]=when,["title"]=products[i]});
            }
        }
        return entries;
    }

    // ticket-record-core.js splits explicit separators and whitespace-separated ticker codes.
    static string[] Products(string title)
    {
        var text=title.Normalize(NormalizationForm.FormKC);
        var parts=text.Split(['\r','\n',',','、',';','|','/','\\','+'],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        if(parts.Length==1)
        {
            var words=text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            if(words.Length>1 && words.All(w=>char.IsAsciiLetterOrDigit(w[0]) &&
                w.All(ch=>char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-')))parts=words;
        }
        return parts.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
