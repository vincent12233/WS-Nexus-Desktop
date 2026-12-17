using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ExcelDataReader;
using ExcelDataReader.Exceptions;

namespace Nexus;

public static class Spreadsheets
{
    const int FileLimit = 12 * 1024 * 1024;
    const int BatchLimit = 10_000;
    static readonly Regex Device = new(@"^(?:多开手机|手机|设备)\s*[a-zA-Z0-9一二三四五六七八九十]+号?[：:]?$");

    public static object Read(JsonElement args)
    {
        var ext = Path.GetExtension(args.GetProperty("name").GetString())?.ToLowerInvariant();
        if (ext is not (".xlsx" or ".xls" or ".xlsm" or ".xlsb"))
            throw new InvalidDataException("请选择 Excel 工作簿。");
        var data = args.GetProperty("data").GetString();
        if (string.IsNullOrEmpty(data) || data.Length > FileLimit / 3 * 4)
            throw new InvalidDataException("请选择非空且不超过 12 MB 的工作簿。");

        try
        {
            var bytes = Convert.FromBase64String(data);
            using var stream = ext == ".xlsb" ? new MemoryStream(bytes.Length) : new MemoryStream(bytes, false);
            if (ext == ".xlsb")
            {
                stream.Write(bytes);
                stream.Position = 0;
            }
            if (bytes.AsSpan().StartsWith("PK"u8))
            {
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
                {
                    if (archive.Entries.Count > 2048 || archive.Entries.Sum(e => e.Length) > 64 * 1024 * 1024)
                        throw new InvalidDataException("展开后的工作簿过大，请拆分后导入。");
                }
                if (ext == ".xlsb") ExpandShortCells(stream);
                stream.Position = 0;
            }
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            using var reader = ExcelReaderFactory.CreateReader(stream);
            var rows = new List<object>();
            int remaining = 25_000, textBudget = FileLimit;
            do
            {
                if (reader.FieldCount > 256 || reader.RowCount > remaining)
                    throw new InvalidDataException("工作簿超过 256 列或共 25000 行，请清理空行、空列后分批导入。");
                remaining -= reader.RowCount;
                ReadSheet(reader, rows, ref textBudget);
            } while (reader.NextResult());
            if (rows.Count == 0) throw new InvalidDataException("未找到号码，请检查表头或设备分区。");
            return new { rows };
        }
        catch (Exception e) when (e is ExcelReaderException or FormatException or System.Xml.XmlException or EndOfStreamException)
        {
            throw new InvalidDataException("工作簿无法读取，请确认文件完整且未加密。", e);
        }
    }

    // ExcelDataReader 3.8 跳过 XLSB 中省略列号的 BrtShort* 单元格。
    // 只在内存副本上按 MS-XLSB 的相邻列规则补回列号，保留格式索引和单元格值。
    static void ExpandShortCells(Stream stream)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true);
        foreach (var part in archive.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase)
                                                     && e.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)))
        {
            using var sheet = part.Open();
            using var reader = new BinaryReader(sheet, Encoding.UTF8, leaveOpen: true);
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            int column = -1;
            while (sheet.Position < sheet.Length)
            {
                int type = reader.Read7BitEncodedInt(), length = reader.Read7BitEncodedInt();
                if (length < 0 || length > sheet.Length - sheet.Position)
                    throw new InvalidDataException("XLSB 单元格记录不完整。");
                var value = reader.ReadBytes(length);
                if (type == 0) column = -1;
                if (type is >= 1 and <= 11 or 62) column = BitConverter.ToInt32(value);
                bool adjacent = type is >= 12 and <= 18;
                writer.Write7BitEncodedInt(adjacent ? type - 11 : type);
                writer.Write7BitEncodedInt(adjacent ? length + 4 : length);
                if (adjacent) writer.Write(++column);
                writer.Write(value);
            }
            if (buffer.Length == sheet.Length) continue;
            sheet.SetLength(0);
            buffer.WriteTo(sheet);
        }
    }

    readonly record struct Cell(string Text, string Issue = "");
    static readonly Cell Empty = new("");

    static Cell Value(IExcelDataReader reader, int column)
    {
        var value = reader.GetValue(column);
        if (value == null) return Empty;
        var culture = CultureInfo.InvariantCulture;
        if (value is DateTime or TimeSpan)
            return new(Convert.ToString(value, culture)!, "日期或时间不能作为号码或编号");
        if (value is not (double or int)) return new(value.ToString()!.Trim());
        var number = Convert.ToDouble(value, culture);
        var text = number.ToString("R", culture);
        if (Math.Abs(number) >= 1e15)
            return new(text, "Excel 数字超过 15 位，精度可能已丢失，请核实原始数据并改用文本");
        var format = reader.GetNumberFormatString(column) ?? "";
        if (number < 0 || number != Math.Truncate(number) || format.IndexOfAny(['$', '¥', '￥', '€', '£', '₹', '%', '.', ',']) >= 0)
            return new(text, "金额、百分比或小数不能作为号码或编号");
        if (format.Length is > 1 and <= 64 && format.All(c => c == '0'))
            text = text.PadLeft(format.Length, '0');
        return new(text);
    }

    static string Field(string name) => name.ToLowerInvariant() switch
    {
        "号码" or "手机号" or "手机号码" or "电话" or "电话号码" or "联系电话" or "原始号码" or "标准号码" or "phone" or "mobile" or "tel" => "phone",
        "手机位置" or "设备位置" or "设备" or "手机" or "设备名称" or "device" => "device",
        "编号" or "设备编号" or "手机编号" or "序号" or "slot" or "code" => "slot",
        "角色" or "所属角色" or "role" => "role",
        "渠道" or "接码渠道" or "channel" => "channel",
        "备注" or "说明" or "note" or "notes" => "note",
        "日期" or "金额" or "订单号" or "订单编号" or "订单号码" or "date" or "amount" or "order" or "order id" => "excluded",
        _ => ""
    };

    // 每个横向设备块独立记住自己的表头，换分区或换工作表时重新识别。
    sealed class Block(int start, int end, string device)
    {
        Dictionary<string,int>? columns;

        public IEnumerable<object> Parse(Cell[] cells, string sheet, int line)
        {
            int first = start;
            while (first < end && cells[first].Text.Length == 0) first++;
            if (first == end) yield break;
            if (columns == null || !columns.TryGetValue("phone", out int p) || Field(cells[p].Text) == "phone")
            {
                var map = new Dictionary<string,int>();
                int phones=0;
                for (int i = first; i < end; i++)
                {
                    var field = Field(cells[i].Text);
                    if (field == "phone") phones++;
                    if (field != "" && (cells[i].Text == "原始号码" || !map.ContainsKey(field))) map[field] = i;
                }
                if (phones>1 && !(phones==2 && cells[map["phone"]].Text=="原始号码"
                    && cells[first..end].Any(c=>c.Text=="标准号码")))
                    throw new InvalidDataException($"「{sheet}」第 {line} 行有多个号码表头，请按设备分区。");
                if (map.ContainsKey("phone") || map.ContainsKey("excluded"))
                {
                    columns = map;
                    yield break;
                }
            }

            Cell At(int i) => i < 0 || i >= end ? Empty : cells[i];
            Cell Get(string key) => At(columns!.GetValueOrDefault(key, -1));
            Cell phone, slot, role, channel, note;
            var location = device;
            if (columns != null)
            {
                if (!columns.ContainsKey("phone")) yield break;
                if (Get("device").Text.Length > 0) location = Get("device").Text;
                slot = Get("slot"); phone = Get("phone"); role = Get("role"); channel = Get("channel"); note = Get("note");
            }
            else
            {
                // 无表头只按清单顺序读取，不在任意备注或金额栏中搜寻数字。
                if (Device.IsMatch(cells[first].Text)) location = cells[first++].Text;
                // 只有整块都是独立号码时才拆分，避免把编号和备注当成第二个号码。
                if (end-first>1)
                {
                    var numbers=cells[first..end].Where(c=>c.Text!="").ToArray();
                    if (numbers.Length>1 && numbers.All(c=>c.Issue=="" && Registry.PhoneError(c.Text)==""))
                    {
                        foreach (var value in numbers)
                            yield return new { device=location,slot="",phone=value.Text,role="",channel="",note="",sheet,line,issue="" };
                        yield break;
                    }
                }
                var item = At(first).Text;
                if (!item.Any(char.IsDigit) && At(first + 1).Text.Length == 0) yield break;
                var hasSlot = item.Length is > 0 and <= 5 && item.All(char.IsAsciiLetterOrDigit)
                    && (location.Length > 0 || At(first+1).Text.Length >= 7);
                slot = hasSlot ? At(first++) : Empty;
                phone = At(first); role = At(first+1); channel = At(first+2); note = At(first+3);
            }

            if (phone.Text.Length == 0 && slot.Text.Length == 0) yield break;
            var issue = phone.Issue.Length > 0 ? phone.Issue : slot.Issue;
            if (issue == "" && (phone.Text.Length > 0 || location.Length == 0))
                issue = Registry.PhoneError(phone.Text);
            yield return new { device = location, slot = slot.Text, phone = phone.Text, role = role.Text,
                channel = channel.Text, note = note.Text, sheet, line, issue };
        }
    }

    static void ReadSheet(IExcelDataReader reader, List<object> rows, ref int textBudget)
    {
        var width = reader.FieldCount;
        var name = reader.Name ?? "";
        var cells = new Cell[width];
        Block[] blocks = [new(0, width, Device.IsMatch(name) ? name : "")];
        int line = 0;
        while (reader.Read())
        {
            line++;
            for (int i = 0; i < width; i++)
            {
                cells[i] = Value(reader, i);
                // Excel 的共享字符串可能只存一份，预览时会展开到各行。
                textBudget -= cells[i].Text.Length;
                if (textBudget < 0) throw new InvalidDataException("表格文字过多，请拆分后导入。");
            }
            // 普通表中的“多开手机1”也是合法字段，只有整行均为设备名时才切换分区。
            var nonEmpty = Enumerable.Range(0, width).Where(i => cells[i].Text != "").ToArray();
            if (nonEmpty.Length == 0) continue;
            if (nonEmpty.All(i => Device.IsMatch(cells[i].Text)))
            {
                blocks = nonEmpty.Select((i, n) => new Block(i, n+1 < nonEmpty.Length ? nonEmpty[n+1] : width,
                    cells[i].Text.TrimEnd(':', '：'))).ToArray();
                continue;
            }
            foreach (var block in blocks)
            foreach (var record in block.Parse(cells, name, line))
            {
                if (rows.Count >= BatchLimit) throw new InvalidDataException("每批最多导入 10000 条号码，请拆分工作簿。");
                rows.Add(record);
            }
        }
    }
}
