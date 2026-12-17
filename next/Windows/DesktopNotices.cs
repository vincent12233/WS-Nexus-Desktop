using System.Text.Json;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Nexus.Windows;

internal sealed class DesktopNotices(Action<string> onOpen) : IDisposable
{
    const string Group = "ws-nexus-next";
    readonly AppNotificationManager manager = AppNotificationManager.Default;
    public NoticeRoutes Routes { get; } = new();
    bool registered;

    public void Register()
    {
        manager.NotificationInvoked += Invoked;
        manager.Register();
        registered = true;
    }

    static string? Tag(IDictionary<string,string> args) =>
        args.TryGetValue("next", out var tag) && tag.Length == 16 && tag.All(Uri.IsHexDigit) ? tag : null;

    void Invoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        if (Tag(args.Arguments) is { } tag) onOpen(tag);
    }

    public static string? Activation(object? data) =>
        data is AppNotificationActivatedEventArgs notice ? Tag(notice.Arguments) : null;

    public async Task ClearAsync()
    {
        Routes.Lock();
        if (registered) await manager.RemoveByGroupAsync(Group);
    }

    public async Task UpdateAsync(JsonElement data)
    {
        var previous = Routes.Current;
        Routes.Update(data);
        var current = Routes.Current!;
        if (!registered) return;
        if (previous == null)
        {
            // The first snapshot after unlock is a baseline, never a burst of old alerts.
            foreach (var item in await manager.GetAllAsync())
                if (item.Group == Group && !current.ContainsKey(item.Tag))
                    await manager.RemoveByIdAsync(item.Id);
            return;
        }
        foreach (var tag in previous.Keys.Except(current.Keys))
            await manager.RemoveByTagAndGroupAsync(tag, Group);
        var arrivals = current.Where(pair => !previous.ContainsKey(pair.Key)).DistinctBy(pair => pair.Value.Title);
        foreach (var (tag, route) in arrivals)
        {
            if (manager.Setting != AppNotificationSetting.Enabled)
                throw new InvalidOperationException("系统通知已停用。");
            var notice = new AppNotificationBuilder().AddArgument("next",tag)
                .AddText("WS Nexus · " + route.Title)
                .AddText("打开本机工作区查看。").BuildNotification();
            notice.Tag = tag;
            notice.Group = Group;
            notice.Expiration = DateTimeOffset.Now.AddDays(1);
            manager.Show(notice);
        }
    }

    public void Dispose()
    {
        manager.NotificationInvoked -= Invoked;
        if (registered) manager.Unregister();
        registered = false;
    }
}
