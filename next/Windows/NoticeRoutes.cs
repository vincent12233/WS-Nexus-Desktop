using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nexus.Windows;

// The OS receives a workspace-specific tag, never a phone number, account or message.
internal sealed class NoticeRoutes
{
    public sealed record Route(string Title, string Detail);
    public Dictionary<string, Route>? Current { get; private set; }
    string? pending;
    bool ready;

    public void Update(JsonElement data) => Current = Read(data);

    public void Lock()
    {
        ready = false;
        pending = null;
        Current = null;
    }

    public string? Resolve(string? tag = null, bool mounted = false)
    {
        if (tag != null) pending = tag;
        if (mounted) ready = true;
        if (!ready || Current == null || pending == null) return null;
        var current = pending;
        pending = null;
        return Current.GetValueOrDefault(current)?.Detail;
    }

    public static Dictionary<string, Route> Read(JsonElement data)
    {
        var result = new Dictionary<string, Route>();
        if (!data.GetProperty("notifications").GetBoolean()) return result;
        string origin = data.GetProperty("origin").GetString()!;
        void Add(string title, object target)
        {
            var detail = JsonSerializer.Serialize(target);
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(origin + "/" + detail));
            result[Convert.ToHexString(hash.AsSpan(0, 8))] = new Route(title, detail);
        }
        foreach (var row in data.GetProperty("chats").EnumerateArray())
            Add("新的未读会话", new {threadId=row.GetProperty("threadId").GetInt32(), account=row.GetProperty("account").GetString()});
        foreach (var row in data.GetProperty("events").EnumerateArray())
            Add("有群组提醒待确认", new {groupId=row.GetProperty("groupId").GetInt32(), eventId=row.GetProperty("eventId").GetInt32()});
        if (data.GetProperty("due").GetInt32()>0 && data.GetProperty("dueDay").GetString() is string day)
            Add("有到期跟进待处理", new {dueDay=day});
        return result;
    }
}
