using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public sealed class ModuleDb(SqliteConnection db, SqliteTransaction? tx = null)
{
    // Roster pages run the same parameterized statements for thousands of people.
    // Reuse only within one serialized transaction, never across users or files.
    sealed class Batch(ModuleDb owner) : IDisposable
    {
        internal readonly Dictionary<string,SqliteCommand> Commands=[];
        public void Dispose()
        {
            owner.batch=null;
            foreach(var command in Commands.Values) command.Dispose();
        }
    }
    Batch? batch;
    internal IDisposable ReuseCommands() => batch=new Batch(this);

    SqliteCommand Command(string query, object?[] values)
    {
        if (batch!=null && batch.Commands.TryGetValue(query,out var prepared))
        {
            for (var i=0; i<values.Length; i++)
                prepared.Parameters[i].Value=values[i] ?? DBNull.Value;
            return prepared;
        }
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = query;
        for (var i=0; i<values.Length; i++)
            command.Parameters.AddWithValue("$p"+i, values[i] ?? DBNull.Value);
        batch?.Commands.Add(query,command);
        return command;
    }

    public int Exec(string query, params object?[] values)
    {
        var command = Command(query, values);
        using var release = batch==null ? command : null;
        return command.ExecuteNonQuery();
    }

    public object? Scalar(string query, params object?[] values)
    {
        var command = Command(query, values);
        using var release = batch==null ? command : null;
        var result = command.ExecuteScalar();
        return result is DBNull ? null : result;
    }

    public long Id(string query, params object?[] values) => Convert.ToInt64(Scalar(query,values));

    public List<T> Rows<T>(string query, Func<SqliteDataReader,T> read, params object?[] values)
    {
        var command = Command(query, values);
        using var release = batch==null ? command : null;
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(read(reader));
        return rows;
    }

    public void Log(string verb, string detail, int? threadId = null) =>
        Exec("INSERT INTO ws_activity(stamp,verb,detail,thread,category) VALUES($p0,$p1,$p2,$p3,$p4)",
            DateTime.Now.ToString("yyyy-MM-dd HH:mm",System.Globalization.CultureInfo.InvariantCulture),
            verb,detail,threadId,threadId == null ? "operation" : "message");
}

public static class InputFields
{
    public static string Text(this JsonElement args, string key, int max=240, string fallback="")
    {
        if (!args.TryGetProperty(key,out var field) || field.ValueKind==JsonValueKind.Null) return fallback;
        if (field.ValueKind!=JsonValueKind.String) throw new ArgumentException($"请检查 {key} 的文本格式。");
        var text = field.GetString()!.Trim();
        if (text.Length>max || text.Contains('\0')) throw new ArgumentException($"{key} 内容无效或超过 {max} 个字符。");
        return text;
    }

    public static int Int(this JsonElement args, string key, int fallback=0)
    {
        if (!args.TryGetProperty(key,out var field) || field.ValueKind==JsonValueKind.Null) return fallback;
        if (field.ValueKind==JsonValueKind.Number && field.TryGetInt32(out int number)) return number;
        throw new ArgumentException($"请检查 {key} 的数字格式。");
    }

    public static bool Flag(this JsonElement args, string key, bool fallback=false)
    {
        if (!args.TryGetProperty(key,out var field) || field.ValueKind==JsonValueKind.Null) return fallback;
        if (field.ValueKind is JsonValueKind.True or JsonValueKind.False) return field.GetBoolean();
        throw new ArgumentException($"请检查 {key} 的开关设置。");
    }
}
