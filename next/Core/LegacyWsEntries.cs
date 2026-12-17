using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Row=System.Collections.Generic.Dictionary<string,string>;

namespace Nexus;

// V31's Section values and the visible rows behind CrmTableTransfer.TransferRows.
// The stable entry reference is the same one used by the old Excel/CSV exports.
internal static class LegacyWsEntries
{
    const string Visible=LegacyWs.Eligible+"""

          AND e.kind=$p0
          AND NOT EXISTS(SELECT 1 FROM main.preference WHERE name='directory.withdrawn/'||e.ref)
        """;

    static int Kind(ModuleDb sql,string scope)
    {
        LegacyWs.Check(sql,"entry","ledger_sheet","deposit_review","ledger_proof");
        return scope switch {
            "跟票"=>3, "报名"=>4, "开户"=>5, "入金"=>6,
            _=>throw new InvalidDataException("请选择旧 WS 的跟票、报名、开户或入金。")
        };
    }

    internal static (long Total,long Eligible) Inspect(ModuleDb sql,string scope)
    {
        int kind=Kind(sql,scope);
        return (sql.Id("SELECT count(*) FROM main.entry WHERE kind=$p0",kind),
            sql.Id("SELECT count(*) FROM main.entry e JOIN main.customer c ON c.id=e.customer_id "+Visible,kind));
    }

    internal static List<Row> Read(ModuleDb sql,string scope,int offset,int limit)
    {
        int kind=Kind(sql,scope);
        // Follow the V31 (kind,customer_id) index. Join the sheets only for this page.
        return sql.Rows($"""
            WITH page AS MATERIALIZED (
                SELECT e.rowid AS seq,e.ref,c.id,c.name,c.raw,c.phone,e.status,e.day,e.detail,e.amount_minor,e.currency
                FROM main.entry e JOIN main.customer c ON c.id=e.customer_id
                {Visible} ORDER BY e.customer_id,e.rowid LIMIT $p1 OFFSET $p2
            )
            SELECT p.*,ops.assistant,s.fields,d.confirmed_minor,proof.name AS proofName,
                o.ref AS opening,o.day AS openingDay,o.detail AS openingTitle,o.status AS openingStatus
            FROM page p
            LEFT JOIN main.customer_ops ops ON ops.customer_id=p.id
            LEFT JOIN main.ledger_sheet s ON s.ref=p.ref
            LEFT JOIN main.deposit_review d ON $p0=6 AND d.ref=p.ref
            LEFT JOIN main.ledger_proof proof ON $p0=6 AND proof.ref=p.ref
            LEFT JOIN main.entry o ON $p0=6 AND o.status IN ('待办理','办理中','已开户')
                AND o.rowid=(SELECT CASE WHEN count(*)=1 THEN max(rowid) END FROM main.entry
                    WHERE customer_id=p.id AND kind=5)
                AND NOT EXISTS(SELECT 1 FROM main.preference WHERE name='directory.withdrawn/'||o.ref)
            ORDER BY p.id,p.seq
            """,r=>Entry(r,scope,++offset),kind,limit,offset);
    }

    static Row Entry(SqliteDataReader record,string scope,int index)
    {
        string Cell(string column)=>record[column].ToString()??"";
        string reference=Cell("ref"),customer=Cell("id");
        Row Issue(string reason)=>new(){
            ["line"]=reference,["customerSourceId"]=customer,["transferIssue"]=reason
        };
        if(reference.Length is 0 or >128 || reference.Trim()!=reference || reference.Any(char.IsControl))
        {
            reference="第"+index+"条";
            return Issue("旧 WS 业务编号无效。");
        }
        var phone=LegacyWs.OriginalPhone(Cell("raw"),Cell("phone"));
        if(phone==null || string.IsNullOrWhiteSpace(Cell("name")))
            return Issue("原客户姓名缺失或号码不一致，请先核对旧 WS 主档。");
        string status=Cell("status").Trim();
        if(status=="")return Issue("原单缺少业务状态。");

        Row fields=[];
        if(record["fields"] is not DBNull)
        {
            try
            {
                using var doc=JsonDocument.Parse(Cell("fields"));
                if(doc.RootElement.ValueKind!=JsonValueKind.Object)return Issue("旧 WS 业务明细格式无效。");
                foreach(var p in doc.RootElement.EnumerateObject())
                    if(p.Value.ValueKind!=JsonValueKind.String || !fields.TryAdd(p.Name,p.Value.GetString()!))
                        return Issue("旧 WS 业务明细有重复或无效字段。");
            }
            catch(JsonException){return Issue("旧 WS 业务明细无法读取。");}
        }
        string Get(string name)=>fields.GetValueOrDefault(name,"");
        Row row=new(){
            ["line"]=reference,["reference"]=reference,["customerSourceId"]=customer,
            ["name"]=Cell("name"),["phone"]=phone,["owner"]=Cell("assistant"),
            ["day"]=Cell("day"),["title"]=Cell("detail"),["status"]=status
        };
        switch(scope)
        {
            case "跟票":
                row["code"]=Get("标的代码");
                row["quantity"]=Get("申报数量");
                row["unit"]=Get("单位");
                if(row["quantity"]!="" && row["unit"]=="")return Issue("原跟票数量缺少单位。");
                row["reason"]=Get("数量更正原因");
                row["note"]=Get("备注");
                break;
            case "报名":
                row["source"]=Get("报名渠道");
                row["returned"]=Get("回表日期");
                row["note"]=Get("审核备注");
                row["reason"]=Get("取消原因");
                break;
            case "开户":
                row["documents"]=Get("资料状态");
                row["missing"]=Get("待补项目");
                row["note"]=Get("办理结果说明");
                row["reason"]=Get("取消原因");
                break;
            case "入金":
                // Type-check before conversion. SQLite casts a fractional REAL to a
                // truncated integer when accessed through GetInt64.
                static string Money(long minor)=>(minor/100m).ToString("0.00",CultureInfo.InvariantCulture);
                if(record["amount_minor"] is not long amount || amount<=0)
                    return Issue("旧入金申报金额缺失或分值无效。");
                row["currency"]=Cell("currency");
                row["amount"]=Money(amount);
                row["external"]=Get("外部流水号");
                row["reason"]=Get("撤销原因");
                if(Get("关联开户") is {Length:>0} opening)
                {
                    if(opening!=Cell("opening") || opening.Trim()!=opening || Cell("openingTitle")=="" || Cell("openingDay")=="")
                        return Issue("旧入金未匹配该客户唯一有效的开户原单。");
                    row["openingReference"]=opening;
                    row["openingTitle"]=Cell("openingTitle");
                    row["openingDay"]=Cell("openingDay");
                    row["openingStatus"]=Cell("openingStatus");
                }
                List<string> notes=[];
                if(Get("核实说明")!="")notes.Add(Get("核实说明"));
                if(Cell("proofName") is {Length:>0} proof)
                    notes.Add("原凭证文件名 "+Path.GetFileName(proof.Replace('\\','/'))+"（未导入附件）");
                if(status=="已核实")
                {
                    if(record["confirmed_minor"] is not long confirmed || confirmed<=0)
                        return Issue("旧入金核实金额不完整，请在原库核对。");
                    row["status"]="待核实";
                    notes.Add("原表核实金额 "+row["currency"]+" "+Money(confirmed)+"（待复核）");
                    notes.Add("原状态 已核实");
                }
                else if(record["confirmed_minor"] is not DBNull)
                    return Issue("旧入金核实金额与状态不一致。");
                if(Get("差异原因")!="")notes.Add("原差异原因 "+Get("差异原因"));
                row["note"]=string.Join("\n",notes);
                break;
        }
        return row;
    }
}
