namespace Nexus.Windows;

// Own the browser instances for one unlocked workspace. Only the selected, placed
// instance may receive focus or use an interactive host capability.
internal sealed class WebChatSessions<T>(Action<T> hide, Action<T> dispose) where T : class
{
    internal sealed class Site(string account, string key, string view, T page, Func<bool> authorized)
    {
        internal readonly string Account = account, Key = key, View = view;
        internal readonly T Page = page;
        internal bool Loaded {get;set;}
        // Queued accounts do not consume this timeout. Once the first page
        // loads, no timeout may evict it or interrupt a draft or QR scan.
        long? navigationStarted;
        internal void BeginNavigation(long now) => navigationStarted ??= now;
        internal bool StartupExpired(long now) =>
            !Loaded && navigationStarted is long start && now - start >= 60_000;
        internal bool Inspecting {get;set;}
        internal string Presence {get;set;}="";
        internal bool Authorized()
        {
            try { return authorized(); }
            catch (Exception) { return false; }
        }
    }

    readonly Dictionary<string, Site> sites = new();
    internal Site? Visible { get; private set; }
    internal int Count => sites.Count;
    internal Site[] Snapshot() => sites.Values.ToArray();
    internal Site? Find(string view) => sites.GetValueOrDefault(view);
    internal bool Live(Site site) => Find(site.View) == site;
    internal bool Matches(string key, string view) => Find(view)?.Key == key;
    internal bool Interactive(Site site) => site == Visible && site.Loaded;

    internal Site Add(string account, string key, string view, T page, Func<bool> authorized)
    {
        if (sites.ContainsKey(view) || sites.Values.Any(s => s.Account == account || s.Key == key))
            throw new InvalidOperationException("该助理的网页已打开。");
        var site = new Site(account, key, view, page, authorized);
        sites.Add(view, site);
        return site;
    }

    internal void Hide()
    {
        var old = Visible;
        Visible = null;
        if (old != null) hide(old.Page);
    }

    internal bool Select(Site site)
    {
        if (!Live(site)) return false;
        if (Visible != site) Hide();
        Visible = site;
        return true;
    }

    internal void Remove(Site site)
    {
        if (!Live(site)) return;
        sites.Remove(site.View);
        if (Visible == site) Hide();
        dispose(site.Page);
    }
}
