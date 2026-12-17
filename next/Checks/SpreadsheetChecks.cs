using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Nexus;

public static class SpreadsheetChecks
{
    public static void Run()
    {
        var rows = Read(Workbook(
            [
                ["角色","手机号码","手机位置","编号","渠道","备注","订单号"],
                ["客服","+91 098-000-1234","多开手机1","001","短信","原样保留","9999999999"],
                ["助理","0980004321","多开手机2","002"],
                ["","", "多开手机2","003"],
                ["",9876543210987654L],
                ["",12345678.5],
                ["","20261215"],
                ["","123"],
                ["","订单号 0981234567"]
            ],
            [
                ["多开手机1","","","","手机10号"],
                ["编号","号码","角色","接码渠道","手机号码","所属角色","编号","渠道"],
                ["001","0980000001","客服","手动","0980000002","监控","002","短信"],
                ["多开手机3"],
                ["003","0980000003","助理","语音"]
            ],
            [
                ["0980000004"],
                ["+91 980000005"]
            ],
            [
                ["订单号","金额"],
                ["0980000005",12000000]
            ]
        ));
        string Field(int i, string name) => rows[i].GetProperty(name).GetString()!;
        static void Check(bool valid, string test)
        {
            if (!valid) throw new Exception("Excel 号码识别失败：" + test);
        }

        Check(rows.GetArrayLength() == 13, "多表行数与排除订单表");
        Check(Field(0,"phone")=="+91 098-000-1234" && Field(0,"slot")=="001" && Field(0,"note")=="原样保留", "保留原文");
        Check(Field(1,"device")=="多开手机2" && Field(1,"role")=="助理", "普通行的设备名称不是区块标题");
        Check(Field(2,"phone")=="" && Field(2,"issue")=="", "待补号码");
        Check(Field(3,"issue").Contains("精度") && Enumerable.Range(4,4).All(i => Field(i,"issue")!=""), "精度、金额、日期和其他非号码");
        Check(Field(8,"sheet")=="清单2" && rows[8].GetProperty("line").GetInt32()==3, "来源追溯");
        Check(Field(9,"device")=="手机10号" && Field(9,"slot")=="002" && Field(9,"channel")=="短信", "横向分区和乱序表头");
        Check(Field(10,"device")=="多开手机3" && Field(10,"phone")=="0980000003", "纵向分区");
        Check(Field(11,"device")=="" && Field(12,"phone")=="+91 980000005", "无表头，换表不串设备");
        rows = Read(Workbook(
            [["设备位置","设备编号","标准号码","原始号码"],["设备1","0022","+919800111111","09800111111"]],
            [["设备B","09800111112","09800111113"],["09800111114","","09800111115"]]
        ));
        Check(Field(0,"phone")=="09800111111" && Field(0,"slot")=="0022" && Field(0,"device")=="设备1","旧表有标准号码时原始号码优先");
        Check(rows.GetArrayLength()==5 && Field(1,"device")=="设备B" && Field(2,"phone")=="09800111113"
            && Field(4,"phone")=="09800111115","无表头横向号码");
        bool ambiguous=false;
        try { Read(Workbook([["号码","联系电话"],["0980000001","0980000002"]])); }
        catch (InvalidDataException e) when (e.Message.Contains("多个号码表头")) { ambiguous=true; }
        Check(ambiguous,"歧义列需人工核对");
        try { Read(Workbook(Enumerable.Repeat(new object[]{"0980000000"}, 10_001).ToArray())); }
        catch (InvalidDataException e) when (e.Message.Contains("10000")) { return; }
        throw new Exception("未阻止超出单批限制的 Excel 文件");
    }

    static JsonElement Read(string data) => JsonSerializer.SerializeToElement(
        Spreadsheets.Read(JsonSerializer.SerializeToElement(new {name="示例.xlsx",data}))).GetProperty("rows");

    // 仅使用测试常量，在内存中构造最小 Open XML，多平台检查无需安装 Excel。
    static string Workbook(params object[][][] tables)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            const string pkg = "http://schemas.openxmlformats.org/package/2006/relationships";
            void Part(string path,string xml)
            {
                using var output = new StreamWriter(zip.CreateEntry(path).Open());
                output.Write(xml);
            }
            var book = new StringBuilder($"<workbook xmlns='{ns}' xmlns:r='{rel}'><sheets>");
            var links = new StringBuilder($"<Relationships xmlns='{pkg}'>");
            for (int i=1; i<=tables.Length; i++)
            {
                string part = $"worksheets/sheet{i}.xml";
                book.Append($"<sheet name='清单{i}' sheetId='{i}' r:id='rId{i}'/>");
                links.Append($"<Relationship Id='rId{i}' Type='{rel}/worksheet' Target='{part}'/>");
                var xml = new StringBuilder($"<worksheet xmlns='{ns}'><sheetData>");
                foreach (var row in tables[i-1])
                {
                    xml.Append("<row>");
                    foreach (var value in row)
                        xml.Append(value is string s ? $"<c t='inlineStr'><is><t>{s}</t></is></c>"
                            : FormattableString.Invariant($"<c><v>{value}</v></c>"));
                    xml.Append("</row>");
                }
                Part("xl/" + part, xml.Append("</sheetData></worksheet>").ToString());
            }
            Part("xl/workbook.xml",book.Append("</sheets></workbook>").ToString());
            Part("xl/_rels/workbook.xml.rels", links.Append("</Relationships>").ToString());
        }
        return Convert.ToBase64String(stream.ToArray());
    }
}
