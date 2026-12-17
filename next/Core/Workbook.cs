using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace Nexus;

// Local table exchange. All cells are text, including phone numbers, codes and formula-like notes.
public static class Workbook
{
    public static object Export(JsonElement args)
    {
        var header = args.GetProperty("headers").EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
        var rows = args.GetProperty("rows").EnumerateArray().Select(row =>
            row.EnumerateArray().Select(value => value.ToString()).ToArray());
        return new { data = Write(rows.Prepend(header)) };
    }

    public static byte[] Write(IEnumerable<string[]> rows)
    {
        using var buffer = new MemoryStream();
        using (var file = new ZipArchive(buffer,ZipArchiveMode.Create,true))
        {
            void Part(string path, string source)
            {
                using var writer = new StreamWriter(file.CreateEntry(path).Open());
                writer.Write(source);
            }
            Part("[Content_Types].xml","""
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                </Types>
                """);
            Part("_rels/.rels","""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);
            Part("xl/workbook.xml","""
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets><sheet name="工作表" sheetId="1" r:id="rId1"/></sheets>
                </workbook>
                """);
            Part("xl/_rels/workbook.xml.rels","""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                </Relationships>
                """);
            using var stream = file.CreateEntry("xl/worksheets/sheet1.xml",CompressionLevel.Fastest).Open();
            using var xml = XmlWriter.Create(stream,new XmlWriterSettings { Encoding=new UTF8Encoding(false) });
            xml.WriteStartElement("worksheet","http://schemas.openxmlformats.org/spreadsheetml/2006/main");
            xml.WriteStartElement("cols");
            xml.WriteStartElement("col");
            xml.WriteAttributeString("min","1");
            xml.WriteAttributeString("max","256");
            xml.WriteAttributeString("width","22");
            xml.WriteAttributeString("customWidth","1");
            xml.WriteEndElement();
            xml.WriteEndElement();
            xml.WriteStartElement("sheetData");
            int index = 0;
            foreach (var row in rows)
            {
                if (++index > 1048576 || row.Length > 16384) throw new InvalidDataException("数据超过工作表容量，请分批导出");
                xml.WriteStartElement("row");
                xml.WriteAttributeString("r",index.ToString());
                foreach (string value in row)
                {
                    if (value.Length > 32767) throw new InvalidDataException($"第 {index} 行有内容超过 Excel 单元格长度");
                    xml.WriteStartElement("c");
                    xml.WriteAttributeString("t","inlineStr");
                    xml.WriteStartElement("is");
                    xml.WriteStartElement("t");
                    xml.WriteAttributeString("xml","space",null,"preserve");
                    xml.WriteString(value);
                    xml.WriteEndElement();
                    xml.WriteEndElement();
                    xml.WriteEndElement();
                }
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
            xml.WriteEndElement();
        }
        return buffer.ToArray();
    }
}
