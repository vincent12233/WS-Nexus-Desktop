namespace Nexus.Windows;

// Own the browser instances for one unlocked workspace. Only the selected, placed
// instance may receive focus or use an interactive host capability.
internal sealed class WebChatSessions<T>(Action<T> hide, Action<T> dispose) where T : class
{
    internal sealed class Site(string account, string key, string view, T page, string folder, int slot)
    {
        internal readonly string Account = account, Key = key, View = view, Folder = folder;
        internal readonly T Page = page;
        internal readonly int Slot = slot;
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly TaskCompletionSource FirstLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Loaded => FirstLoad.Task.IsCompletedSuccessfully;
        internal long HiddenSince = Environment.TickCount64;
        internal bool ReducedMemory {get;set;}
        // Queued accounts do not consume this timeout. Once the first page
        // loads, no timeout may evict it or interrupt a draft or QR scan.
        long? navigationStarted;
        internal void BeginNavigation(long now) => navigationStarted ??= now;
        internal bool StartupExpired(long now) =>
            !Loaded && navigationStarted is long start && now - start >= 60_000;
        internal bool Inspecting {get;set;}
        internal bool ReadingOwner {get;set;}
        internal int Login {get;set;}
        internal string OwnerPhone {get;set;}="";
        internal string Presence {get;set;}="";
        internal bool Authorized(IReadOnlyDictionary<string,string>? profiles) =>
            profiles!=null && profiles.TryGetValue(Account,out var key) && Key==key;
    }

    readonly Dictionary<string, Site> sites = new();
    readonly LinkedList<Site> pending = new();
    readonly HashSet<Site> starting = new();
    const int ProbePeriod = 10;
    int nextSlot;
    internal Site? Visible { get; private set; }
    internal int Count => sites.Count;
    internal Site[] Snapshot() => sites.Values.ToArray();
    internal Site? Find(string view) => sites.GetValueOrDefault(view);
    internal bool Live(Site site) => Find(site.View) == site;
    internal bool Matches(string key, string view) => Find(view)?.Key == key;
    internal bool Interactive(Site site) => site == Visible && site.Loaded;
    internal bool CanReduce(Site site,long now) => Live(site) && site!=Visible && site.Loaded &&
        !site.ReducedMemory && now-site.HiddenSince>=15_000;

    internal Site Add(string account, string key, string view, T page, string folder)
    {
        if (sites.ContainsKey(view) || sites.Values.Any(s => s.Account == account || s.Key == key))
            throw new InvalidOperationException("该助理的网页已打开。");
        var site = new Site(account,key,view,page,folder,nextSlot);
        nextSlot=(nextSlot+1)%ProbePeriod;
        sites.Add(view, site);
        pending.AddLast(site);
        return site;
    }

    // Two normal startups. Allow a single foreground bypass when both are
    // occupied. Switching again cannot create an unbounded number of engines.
    internal Site? TakeStart()
    {
        if (pending.Count==0 || starting.Count>=3) return null;
        var node = Visible==null ? null : pending.Find(Visible);
        if (node==null && starting.Count>=2) return null;
        node ??= pending.First!;
        pending.Remove(node);
        starting.Add(node.Value);
        return node.Value;
    }
    internal void Started(Site site) => starting.Remove(site);

    internal Site[] Background(int tick) => sites.Values.Where(site =>
        site!=Visible && site.Loaded && site.Slot==tick%ProbePeriod).ToArray();

    internal void Hide()
    {
        var old = Visible;
        Visible = null;
        if (old != null)
        {
            old.HiddenSince=Environment.TickCount64;
            hide(old.Page);
        }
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
        pending.Remove(site);
        starting.Remove(site);
        if (Visible == site) Hide();
        site.Lifetime.Cancel();
        site.Lifetime.Dispose();
        dispose(site.Page);
    }
}
