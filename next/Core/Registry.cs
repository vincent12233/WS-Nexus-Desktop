using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static class Registry
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS registry_state (id INTEGER PRIMARY KEY CHECK(id=1), revision INTEGER NOT NULL);
        INSERT OR IGNORE INTO registry_state VALUES (1,0);
        CREATE TABLE IF NOT EXISTS registry_rows (
            id INTEGER PRIMARY KEY AUTOINCREMENT, phone_key TEXT NOT NULL, phone TEXT NOT NULL,
            device TEXT NOT NULL, slot TEXT NOT NULL, role TEXT NOT NULL, channel TEXT NOT NULL,
            note TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL,
            batch_id INTEGER NOT NULL, version INTEGER NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS registry_number ON registry_rows(phone_key) WHERE phone_key<>'';
        CREATE INDEX IF NOT EXISTS registry_position ON registry_rows(device,slot);
        CREATE INDEX IF NOT EXISTS registry_suffix ON registry_rows(substr(phone_key,-7));
        CREATE TABLE IF NOT EXISTS registry_bulk (batch_id INTEGER PRIMARY KEY, operation TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS registry_history (
            batch_id INTEGER NOT NULL, row_id INTEGER NOT NULL, previous TEXT,
            PRIMARY KEY(batch_id,row_id)) WITHOUT ROWID;
        """;

    public static string PhoneKey(string value) =>
        string.Concat(value.Where(c => !char.IsWhiteSpace(c) && c is not ('-' or '(' or ')' or '（' or '）')));

    public static string PhoneError(string value)
    {
        var key = PhoneKey(value);
        var digits = key.StartsWith('+') ? key[1..] : key;
        if (digits.Length is < 7 or > 15 || !digits.All(char.IsAsciiDigit))
            return "请检查号码，需包含 7 至 15 位数字";
        if ((key.StartsWith("19") || key.StartsWith("20")) &&
            (DateOnly.TryParseExact(value, "yyyy-M-d", CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out _) ||
             DateOnly.TryParseExact(key, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
            return "该内容看起来是日期";
        return "";
    }

    static string Text(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) ? v.GetString()?.Trim() ?? "" : "";
    static long Number(JsonElement obj, string name, long fallback = 0) =>
        obj.TryGetProperty(name, out var v) ? v.GetInt64() : fallback;
    static bool Flag(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    sealed record Row(string phone, string device, string slot, string role, string channel, string note,
        long id = 0, long version = 0, long batchId = 0, string createdAt = "", string updatedAt = "")
    {
        public static Row Read(JsonElement obj) => new(Text(obj,"phone"), Text(obj,"device"), Text(obj,"slot"),
            Text(obj,"role"), Text(obj,"channel"), Text(obj,"note"));

        public string Error()
        {
            if (phone.Length > 64 || device.Length > 120 || slot.Length > 120 ||
                role.Length > 120 || channel.Length > 120 || note.Length > 2000)
                return "号码或登记内容过长";
            if (phone == "") return device != "" && slot != "" ? "" : "请填写号码，或指定待补号码的手机位置和编号";
            if (phone.Count(c => c == '-')==2 && DateOnly.TryParseExact(phone, ["d-M-yyyy","M-d-yyyy"],
                CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out _)) return "该内容看起来是日期";
            return PhoneError(phone);
        }

        public Row Merge(Row source) => this with {
            phone = phone == "" ? source.phone : phone,
            device = source.device == "" ? device : source.device,
            slot = source.slot == "" ? slot : source.slot,
            role = source.role == "" ? role : source.role,
            channel = source.channel == "" ? channel : source.channel,
            note = source.note == "" ? note : source.note
        };
        public bool MovesTo(Row target) => device != "" && target.device != "" && device != target.device;

        public string DescribeChanges(Row target)
        {
            static string Show(string value) => value.Length switch {
                0 => "未填",
                > 24 => value[..24] + "…",
                _ => value
            };
            (string label,string before,string after)[] fields = [
                ("手机位置",device,target.device), ("编号",slot,target.slot), ("号码",phone,target.phone),
                ("角色",role,target.role), ("接码渠道",channel,target.channel), ("备注",note,target.note)
            ];
            return string.Join("、",fields.Where(f => f.before != f.after)
                .Select(f => $"{f.label} {Show(f.before)} → {Show(f.after)}"));
        }
    }

    public static object Run(SqliteConnection db, string action, JsonElement args)
    {
        using var tx = db.BeginTransaction(deferred: action is "registry.list" or "registry.preview" or "registry.excel" or "registry.filters" or "registry.history");
        var store = new Store(db, tx);
        object result = action switch {
            "registry.list" => store.List(args),
            "registry.filters" => store.Filters(),
            "registry.bulk" => store.Bulk(args),
            "registry.excel" => store.Excel(args),
            "registry.preview" => store.Batch(args, false),
            "registry.import" => store.Batch(args, true),
            "registry.save" => store.Save(args),
            "registry.delete" => store.Delete(args),
            "registry.history" => store.History(args),
            "registry.undo" => store.Undo(args),
            _ => throw new ArgumentException("未知手机号登记操作")
        };
        tx.Commit();
        return result;
    }

    sealed class Store(SqliteConnection db, SqliteTransaction tx)
    {
        const string Fields = "phone,device,slot,role,channel,note,id,version,batch_id,created_at,updated_at";
        readonly string now = DateTime.UtcNow.ToString("O");

        SqliteCommand Command(string sql, params object[] values)
        {
            var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            for (var i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue("$" + i, values[i]);
            return cmd;
        }

        long Scalar(string sql, params object[] values)
        {
            using var cmd = Command(sql, values);
            return (long)cmd.ExecuteScalar()!;
        }

        long Advance() => Scalar("UPDATE registry_state SET revision=revision+1 RETURNING revision");
        static Row Read(SqliteDataReader r) => new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),
            r.GetString(4),r.GetString(5),r.GetInt64(6),r.GetInt64(7),r.GetInt64(8),r.GetString(9),r.GetString(10));

        public object Filters()
        {
            string[] Options(string field)
            {
                using var query = Command($"SELECT DISTINCT {field} FROM registry_rows WHERE {field}<>'' ORDER BY 1 COLLATE NOCASE");
                using var reader = query.ExecuteReader();
                var values = new List<string>();
                while (reader.Read()) values.Add(reader.GetString(0));
                return values.ToArray();
            }
            return new { device=Options("device"), role=Options("role"), channel=Options("channel") };
        }

        static (string where, object[] filter) Scope(JsonElement args)
        {
            var search = Text(args,"search");
            var filter = new List<object>();
            var parts = new List<string>();
            if (search != "")
            {
                filter.Add(search);
                filter.Add(PhoneKey(search));
                parts.Add(search.All(char.IsAsciiDigit)
                    ? "(instr(phone_key,$1) OR instr(slot,$0) OR instr(device,$0) OR instr(role,$0) OR instr(channel,$0) OR instr(note,$0))"
                    : """
                    (instr(lower(phone||' '||device||' '||slot||' '||role||' '||channel||' '||note),lower($0))
                     OR ($1<>'' AND instr(phone_key,$1)))
                    """);
            }
            foreach (var field in new[]{"device","role","channel"})
            {
                var value = Text(args,field);
                if (value == "") continue;
                parts.Add($"{field}=${filter.Count}");
                filter.Add(value);
            }
            if (Flag(args,"missing")) parts.Add("phone=''");
            return (parts.Count == 0 ? "" : " WHERE " + string.Join(" AND ",parts), filter.ToArray());
        }

        // 待补位置与号码互斥。撤销还要检查本批以外后来占用原位置的登记。
        const string PositionTaken = """
            CASE WHEN h.previous IS NULL OR h.previous->>'slot'='' OR h.previous->>'device'='' THEN 0
            ELSE EXISTS (
              SELECT 1 FROM registry_rows x
              WHERE x.device=(h.previous->>'device') AND x.slot=(h.previous->>'slot')
              AND (x.phone_key='' OR h.previous->>'phone'='')
              AND NOT EXISTS (SELECT 1 FROM registry_history y WHERE y.batch_id=h.batch_id AND y.row_id=x.id))
            END
            """;
        const string Changed = "CASE WHEN b.operation='删除' THEN r.id IS NOT NULL ELSE r.version IS NOT h.batch_id END";
        const string RegisteredAgain = """
            CASE WHEN b.operation='删除' AND h.previous->>'phone'<>'' THEN EXISTS(
              SELECT 1 FROM registry_rows x
              WHERE x.phone_key<>'' AND x.phone_key=registry_phone_key(h.previous->>'phone'))
            ELSE 0 END
            """;

        public object List(JsonElement args)
        {
            var (where,filter) = Scope(args);
            var revision = Scalar("SELECT revision FROM registry_state");
            bool exporting = Flag(args,"exporting");
            if (exporting && Number(args,"before") is > 0 and var before)
            {
                where += (where == "" ? " WHERE " : " AND ") + $"id<${filter.Length}";
                filter = [..filter,before];
            }
            using var cmd = Command($"SELECT {Fields} FROM registry_rows {where} ORDER BY id DESC LIMIT @limit OFFSET @offset", filter);
            cmd.Parameters.AddWithValue("@limit", Math.Clamp(Number(args,"limit",50),1,1000));
            cmd.Parameters.AddWithValue("@offset", Math.Max(0,Number(args,"offset")));
            var rows = new List<Row>();
            using (var readerRows = cmd.ExecuteReader())
                while (readerRows.Read()) rows.Add(Read(readerRows));
            if (exporting) return new { rows, revision };
            long total,valid,devices,duplicates;
            if (where == "")
            {
                total = Scalar("SELECT count(*) FROM registry_rows");
                valid = Scalar("SELECT count(*) FROM registry_rows WHERE phone_key<>''");
                devices = Scalar("SELECT count(DISTINCT device) FROM registry_rows WHERE device<>''");
                duplicates = valid - Scalar("SELECT count(*) FROM (SELECT DISTINCT phone_key FROM registry_rows WHERE phone_key<>'')");
            }
            else
            {
                using var stats = Command("""
                    SELECT count(*),count(nullif(phone_key,'')),count(DISTINCT nullif(device,'')),
                        count(nullif(phone_key,''))-count(DISTINCT nullif(phone_key,''))
                    FROM registry_rows
                    """ + where, filter);
                using var reader = stats.ExecuteReader();
                reader.Read();
                (total,valid,devices,duplicates) = (reader.GetInt64(0),reader.GetInt64(1),reader.GetInt64(2),reader.GetInt64(3));
            }
            var lastBatch = Scalar($"""
                SELECT coalesce((SELECT max(h.batch_id) FROM registry_history h
                    LEFT JOIN registry_rows r ON r.id=h.row_id
                    LEFT JOIN registry_bulk b ON b.batch_id=h.batch_id
                    WHERE h.batch_id=(SELECT max(batch_id) FROM registry_history)
                    HAVING sum({Changed})=0),0)
                """);
            using var kind = Command("SELECT operation FROM registry_bulk WHERE batch_id=$0",lastBatch);
            var lastKind = kind.ExecuteScalar() as string ?? "导入";
            if(lastKind.StartsWith("旧库迁移 · ",StringComparison.Ordinal))lastKind="旧库迁移";
            return new { rows, total, valid, devices, duplicates, lastBatch, lastKind, revision };
        }

        // 只使用现有撤销快照。后续版本的内容和时间不能算作本批的写入结果。
        public object History(JsonElement args)
        {
            // A re-registered number has a new row ID. Compare the saved raw phone with the same key as Undo.
            db.CreateFunction<string,string>("registry_phone_key", PhoneKey, isDeterministic:true);
            long id = Number(args,"batchId"), offset = Math.Max(0, Number(args,"offset"));
            var revision = Scalar("SELECT revision FROM registry_state");
            var batches = new List<object>();
            using var summary = Command($"""
                SELECT h.batch_id,coalesce(b.operation,'导入'),count(*),sum(h.previous IS NULL),
                    max(r.updated_at) FILTER(WHERE r.version=h.batch_id),
                    sum(CASE WHEN {Changed} OR {RegisteredAgain} THEN 1 ELSE {PositionTaken} END)
                FROM registry_history h LEFT JOIN registry_bulk b ON b.batch_id=h.batch_id
                LEFT JOIN registry_rows r ON r.id=h.row_id
                {(id==0 ? "" : "WHERE h.batch_id=$1")}
                GROUP BY h.batch_id ORDER BY h.batch_id DESC LIMIT 20 OFFSET $0
                """, id==0 ? [offset] : [0L,id]);
            long count = 0, blocked = 0;
            string operation = "";
            using (var reader = summary.ExecuteReader())
            {
                while (reader.Read())
                {
                    operation = reader.GetString(1);
                    count = reader.GetInt64(2);
                    blocked = reader.GetInt64(5);
                    batches.Add(new { batchId=reader.GetInt64(0), operation, count, added=reader.GetInt64(3),
                        stamp=reader.IsDBNull(4) ? "" : reader.GetString(4), blocked });
                }
            }
            if (id == 0) return new { rows=batches, total=Scalar("SELECT count(DISTINCT batch_id) FROM registry_history"), revision };
            if (count == 0) throw new InvalidOperationException("找不到此批次，可能已经撤销");
            var rows = new List<object>();
            using var details = Command($"""
                SELECT h.row_id,h.previous,r.phone,r.device,r.slot,r.role,r.channel,r.note,r.version,later.previous,
                    {PositionTaken},{RegisteredAgain}
                FROM registry_history h LEFT JOIN registry_rows r ON r.id=h.row_id
                LEFT JOIN registry_bulk b ON b.batch_id=h.batch_id
                LEFT JOIN registry_history later ON later.batch_id=r.batch_id AND later.row_id=h.row_id AND r.batch_id>h.batch_id
                WHERE h.batch_id=$0 ORDER BY h.row_id LIMIT 20 OFFSET $1
                """,id,offset);
            using var records = details.ExecuteReader();
            while (records.Read())
            {
                var before = records.IsDBNull(1) ? null : JsonSerializer.Deserialize<Row>(records.GetString(1));
                var after = records.IsDBNull(8) || records.GetInt64(8)!=id ? null : new Row(records.GetString(2),records.GetString(3),
                    records.GetString(4),records.GetString(5),records.GetString(6),records.GetString(7));
                // 后续批次恰好保存了本版资料时，可据此辨认已变更的号码。
                var archived = records.IsDBNull(9) ? null : JsonSerializer.Deserialize<Row>(records.GetString(9));
                var item = after ?? (archived?.version==id ? archived : before);
                var change = records.GetBoolean(11) ? "原号码已重新登记" :
                    records.GetBoolean(10) ? "原位置已有新登记" : operation=="删除" ? "恢复删除" :
                    after==null ? "后续已变更" : before==null ? "移除新增" :
                    after.MovesTo(before) ? "撤回转移" : "还原资料";
                rows.Add(new { id=records.GetInt64(0), item, change, diff=before!=null && after!=null ? after.DescribeChanges(before) : "" });
            }
            return new { rows, total=count, batch=batches[0], revision };
        }

        public object Excel(JsonElement args)
        {
            CheckRevision(args);
            var (where,filter) = Scope(args);
            IEnumerable<string[]> Rows()
            {
                yield return ["手机位置","编号","手机号码","所属角色","接码渠道","备注","登记时间 (UTC)","更新时间 (UTC)","最近批次"];
                using var cmd = Command($"SELECT {Fields} FROM registry_rows {where} ORDER BY id DESC",filter);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var row = Read(reader);
                    yield return [row.device,row.slot,row.phone,row.role,row.channel,row.note,row.createdAt,row.updatedAt,
                        row.batchId == 0 ? "" : row.batchId.ToString()];
                }
            }
            return new { data=Workbook.Write(Rows()) };
        }

        void CheckRevision(JsonElement args)
        {
            if (Number(args,"revision",-1) != Scalar("SELECT revision FROM registry_state"))
                throw new InvalidOperationException("台账已变更，请刷新后重试");
        }

        public object Bulk(JsonElement args)
        {
            CheckRevision(args);
            var operation = Text(args,"operation");
            bool remove = operation == "删除";
            if (operation is not ("编辑" or "删除")) throw new ArgumentException("请选择编辑或删除");
            var patch = remove ? null : Row.Read(args.GetProperty("patch"));
            if (patch != null && (patch.phone != "" || patch.slot != "")) throw new ArgumentException("号码与编号请逐行编辑");
            var (where,filter) = Scope(args);
            if (!Flag(args,"all"))
            {
                var ids = args.GetProperty("ids").EnumerateArray().Select(x=>x.GetInt64()).ToHashSet();
                where += (where == "" ? " WHERE " : " AND ") + $"id IN (SELECT value FROM json_each(${filter.Length}))";
                filter = [..filter,JsonSerializer.Serialize(ids)];
            }
            var changes = new List<(Row? before, Row after)>();
            int count = 0;
            using (var cmd = Command($"SELECT {Fields} FROM registry_rows {where}",filter))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    count++;
                    var old = Read(reader);
                    var next = patch == null ? old : old.Merge(patch);
                    if (!remove && old == next) continue;
                    if (old.MovesTo(next) && !Flag(args,"transfer")) throw new ArgumentException("请先确认跨设备转移");
                    if (next.Error() != "") throw new ArgumentException(next.Error());
                    if (old.phone == "" && old.device != next.device) throw new ArgumentException("待补号码的位置请单独编辑");
                    if (old.device != next.device && Reserved(next)) throw new ArgumentException(Occupied);
                    changes.Add((old,next));
                }
            }
            if (count == 0 || count != Number(args,"count")) throw new ArgumentException("所选范围已变更，请重新选择");
            if (changes.Count == 0) throw new ArgumentException("没有需要更新的字段");
            return Apply(changes,operation);
        }

        // 仅将空号码按位置匹配，有号码时首选号码本身。区号差异只提示。
        SqliteCommand Lookup() => Command($"""
            SELECT {Fields} FROM registry_rows WHERE phone_key<>'' AND phone_key=$0
            UNION ALL SELECT {Fields} FROM registry_rows
                WHERE device=$1 AND slot=$2 AND $1<>'' AND $2<>'' AND (phone_key='' OR $0='')
            LIMIT 1
            """, "", "", "");

        static Row? Find(SqliteCommand cmd, Row row)
        {
            cmd.Parameters[0].Value = PhoneKey(row.phone);
            cmd.Parameters[1].Value = row.device;
            cmd.Parameters[2].Value = row.slot;
            using var r = cmd.ExecuteReader();
            return r.Read() ? Read(r) : null;
        }

        const string Occupied = "待补位置与现有登记冲突，请先核对手机位置和编号";
        bool Reserved(Row row) => row.device!="" && row.slot!="" && Scalar("""
            SELECT EXISTS(SELECT 1 FROM registry_rows WHERE device=$0 AND slot=$1 AND id<>$2 AND (phone_key='' OR $3=''))
            """,row.device,row.slot,row.id,row.phone)!=0;

        SqliteCommand Writer() => Command("""
            INSERT INTO registry_rows(id,phone_key,phone,device,slot,role,channel,note,created_at,updated_at,batch_id,version)
            VALUES(nullif($0,0),$1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
            ON CONFLICT(id) DO UPDATE SET phone_key=$1,phone=$2,device=$3,slot=$4,role=$5,channel=$6,
                note=$7,updated_at=$9,batch_id=$10,version=$11 RETURNING id
            """, 0L, "", "", "", "", "", "", "", "", "", 0L, 0L);

        static long Write(SqliteCommand cmd, Row row)
        {
            object[] values = [row.id,PhoneKey(row.phone),row.phone,row.device,row.slot,row.role,row.channel,
                row.note,row.createdAt,row.updatedAt,row.batchId,row.version];
            for (var i = 0; i < values.Length; i++) cmd.Parameters[i].Value = values[i];
            return (long)cmd.ExecuteScalar()!;
        }

        static bool FromRegistry(JsonElement input)
        {
            if(!Flag(input,"fromDatabase"))return false;
            if(Text(input,"kind")!="手机号登记")
                throw new ArgumentException("独立手机号登记不能导入客户主档或业务明细。");
            return true;
        }

        public object Save(JsonElement args)
        {
            var input = args.GetProperty("row");
            FromRegistry(input);
            var row = Row.Read(input);
            var error = row.Error();
            if (error != "") throw new ArgumentException(error);
            var id = Number(input,"id");
            if (id != 0)
            {
                using var cmd = Command($"SELECT {Fields} FROM registry_rows WHERE id=$0 AND version=$1", id, Number(input,"version"));
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) throw new InvalidOperationException("登记已变更，请刷新后再编辑");
                var previous = Read(reader);
                if (previous.MovesTo(row) && !Flag(args,"transfer"))
                    throw new InvalidOperationException("请先确认跨设备转移");
                row = row with { id = id, createdAt = previous.createdAt, batchId = previous.batchId };
                if ((row.phone=="" || previous.device!=row.device || previous.slot!=row.slot) && Reserved(row))
                    throw new InvalidOperationException(Occupied);
            }
            using var lookup = Lookup();
            if (Find(lookup,row) is Row match && match.id != id)
                throw new InvalidOperationException("号码或待补位置已登记，请编辑原记录");
            using var write = Writer();
            var saved = row with { version = Advance(), createdAt = id == 0 ? now : row.createdAt, updatedAt = now };
            return saved with { id = Write(write,saved) };
        }

        public object Delete(JsonElement args)
        {
            using var cmd = Command("DELETE FROM registry_rows WHERE id=$0 AND version=$1", Number(args,"id"), Number(args,"version"));
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("登记已变更，请刷新后再删除");
            Advance();
            return new { count = 1 };
        }

        readonly record struct Plan(string Status, string Reason = "", Row? Before = null, Row? After = null);

        public object Batch(JsonElement args, bool commit)
        {
            var rows = args.GetProperty("rows");
            if (rows.GetArrayLength() is < 1 or > 10000) throw new ArgumentException("每批需包含 1 至 10000 行");
            var revision = Scalar("SELECT revision FROM registry_state");
            if (commit && Number(args,"revision",-1) != revision)
                throw new InvalidOperationException("台账已变更，请重新预览");
            using var lookup = Lookup();
            using var similar = Command("""
                SELECT 1 FROM registry_rows WHERE substr(phone_key,-7)=substr($0,-7)
                    AND (length(phone_key)<>length($0) OR (substr(phone_key,1,1)='+')<>(substr($0,1,1)='+')) LIMIT 1
                """, "");
            var tails = new Dictionary<string,(int length,bool plus)>();
            var seen = new Dictionary<string, Row>();
            var positions = new Dictionary<(string, string), string>();
            Plan Assess(Row row, string issue)
            {
                var error = issue == "" ? row.Error() : issue;
                if (error != "") return new("异常", error);
                var key = PhoneKey(row.phone);
                if (key != "" && seen.TryGetValue(key,out var first))
                    return first.MovesTo(row)
                        ? new("冲突", "同一批次中号码出现在不同设备，请修正原始清单", first)
                        : new("重复", "本批已有该号码");

                var old = Find(lookup,row);
                var after = old?.Merge(row) ?? row;
                if (old!=null && (old.device!=after.device || old.slot!=after.slot) && Reserved(after))
                    return new("异常",Occupied);
                // 同一待补位置只能填一次，避免两行清单更新同一条登记。
                if (after.device != "" && after.slot != "")
                {
                    var position = (after.device,after.slot);
                    if (positions.TryGetValue(position,out var prior))
                    {
                        if (key == "") return new("重复","本批已有该位置");
                        if (prior == "" || old?.phone == "") return new("异常","待补位置在本批中出现多次，请核对号码");
                    }
                    positions[position] = key;
                }
                if (key != "") seen.Add(key,after);
                string hint = "";
                if (!commit && key != "" && (old == null || old.phone == ""))
                {
                    similar.Parameters[0].Value = key;
                    var suffix = key[^7..];
                    var format = (key.Length,key.StartsWith('+'));
                    if (tails.TryGetValue(suffix,out var prior) && prior != format || similar.ExecuteScalar() != null)
                    {
                        hint = "另有相同尾号，区号格式可能不同，请核对";
                        // 已见多种格式，同尾的后续行也需要提醒。有效号码长度不可能为零。
                        tails[suffix] = default;
                    }
                    else tails[suffix] = format;
                }
                if (old == null) return new("新增",hint,null,after);
                if (old.MovesTo(row))
                    return new("冲突",$"号码已登记在{old.device}，转移后将变更手机位置",old,after);
                if (after == old || row.phone == "" && old.phone != "")
                    return new("重复","台账已有该号码或位置");
                return new("更新",commit ? "" : old.DescribeChanges(after)+(hint==""?"":"。"+hint),old,after);
            }

            bool migration=FromRegistry(rows[0]);
            string source=migration?rows[0].Text("sheet",120):"";
            var preview = new List<object>();
            var changes = new List<(Row? before, Row after)>();
            int duplicate=0, conflict=0, invalid=0, skipped=0, moved=0, added=0;
            foreach (var input in rows.EnumerateArray())
            {
                if(FromRegistry(input)!=migration || migration && input.Text("sheet",120)!=source)
                    throw new ArgumentException("请按原批次单独核对旧库号码。");
                var row = Row.Read(input);
                JsonElement? rule=migration && input.TryGetProperty("rule",out var restriction)
                    && restriction.ValueKind==JsonValueKind.Object ? restriction : null;
                var issue = rule.HasValue ? LegacyRegistry.Review(rule.Value,row.phone,row.device,row.slot) : Text(input,"issue");
                var (status,reason,before,after) = Assess(row,issue);
                var canTransfer = status == "冲突" && after != null;
                if (!commit)
                {
                    var line=Number(input,"line",preview.Count+1);
                    var sheet=Text(input,"sheet");
                    var previousDevice=before?.device??"";
                    preview.Add(migration
                        ?new { row.phone,row.device,row.slot,row.role,row.channel,row.note,line,sheet,issue,status,
                            reason,previousDevice,canTransfer,rule,fromDatabase=true,kind="手机号登记",
                            sourceId=Text(input,"sourceId"),sourceCreated=Text(input,"sourceCreated"),sourceUpdated=Text(input,"sourceUpdated") }
                        :new { row.phone,row.device,row.slot,row.role,row.channel,row.note,line,sheet,issue,status,
                            reason,previousDevice,canTransfer });
                }
                else if (after != null && !Flag(input,"skip") && (!canTransfer || Flag(input,"transfer")))
                {
                    // Only an explicit timestamp with a zone can establish the original creation time.
                    // Filling a reserved position never changes its local creation date.
                    if(migration && before==null && DateTimeOffset.TryParseExact(Text(input,"sourceCreated"),
                        ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'","yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"],
                        CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var created) && created<=DateTimeOffset.UtcNow)
                        after=after with {createdAt=created.UtcDateTime.ToString("O",CultureInfo.InvariantCulture)};
                    changes.Add((before,after));
                    if (before==null) added++;
                    if (canTransfer) moved++;
                }
                else if (status=="重复") duplicate++;
                else if (status=="异常") invalid++;
                else if (status=="冲突") conflict++;
                else skipped++;
            }
            if (!commit) return new { rows = preview, revision };
            var summary = new { added, moved, updated=changes.Count-added-moved, duplicate, conflict, invalid, skipped };
            if (changes.Count == 0) return new { batchId = 0, count = 0, summary };
            return Apply(changes,migration?"旧库迁移 · "+source:"导入",summary);
        }

        object Apply(List<(Row? before,Row after)> changes, string operation, object? summary=null)
        {
            long batchId = Advance();
            if (operation != "导入")
            {
                using var kind = Command("INSERT INTO registry_bulk VALUES($0,$1)",batchId,operation);
                kind.ExecuteNonQuery();
            }
            using var write = Writer();
            using var delete = Command("DELETE FROM registry_rows WHERE id=$0",0L);
            using var history = Command("INSERT INTO registry_history(batch_id,row_id,previous) VALUES($0,$1,$2)", batchId,0L,"");
            foreach (var (before,after) in changes)
            {
                long id = after.id;
                if (operation == "删除")
                {
                    delete.Parameters[0].Value = id;
                    delete.ExecuteNonQuery();
                }
                else id = Write(write, after with { batchId = batchId, version = batchId, createdAt = after.createdAt==""?now:after.createdAt, updatedAt = now });
                history.Parameters[1].Value = id;
                history.Parameters[2].Value = before == null ? DBNull.Value : JsonSerializer.Serialize(before);
                history.ExecuteNonQuery();
            }
            return new { batchId, count = changes.Count, summary };
        }

        public object Undo(JsonElement args)
        {
            if (args.TryGetProperty("revision",out _)) CheckRevision(args);
            long batchId = Number(args,"batchId");
            using var kind = Command("SELECT operation FROM registry_bulk WHERE batch_id=$0",batchId);
            bool deleted = kind.ExecuteScalar() as string == "删除";
            using var history = Command($"""
                SELECT h.previous,r.version,{PositionTaken} FROM registry_history h
                LEFT JOIN registry_rows r ON r.id=h.row_id WHERE h.batch_id=$0
                """, batchId);
            var restore = new List<Row>();
            int count = 0;
            using (var reader = history.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (deleted ? !reader.IsDBNull(1) : reader.IsDBNull(1) || reader.GetInt64(1) != batchId)
                        throw new InvalidOperationException("本批登记后来已被修改或删除，无法整批撤销");
                    if (reader.GetBoolean(2)) throw new InvalidOperationException("原位置已重新登记，无法整批撤销");
                    if (!reader.IsDBNull(0)) restore.Add(JsonSerializer.Deserialize<Row>(reader.GetString(0))!);
                    count++;
                }
            }
            if (count == 0) throw new InvalidOperationException("找不到可撤销的批次");
            using var write = Writer();
            using var lookup = Lookup();
            foreach (var row in restore)
            {
                if (deleted && Find(lookup,row) != null)
                    throw new InvalidOperationException("已重新登记同一号码或位置，无法整批撤销");
                Write(write,row);
            }
            using var remove = Command("""
                DELETE FROM registry_rows WHERE id IN (SELECT row_id FROM registry_history WHERE batch_id=$0 AND previous IS NULL);
                DELETE FROM registry_history WHERE batch_id=$0;
                DELETE FROM registry_bulk WHERE batch_id=$0;
                """, batchId);
            remove.ExecuteNonQuery();
            Advance();
            return new { count };
        }
    }
}
