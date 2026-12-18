using Nexus.Windows;

static void Reject(Action operation)
{
    try { operation(); }
    catch (InvalidDataException) { return; }
    throw new Exception("An invalid browser profile was accepted.");
}

static void Check(bool ok)
{
    if (!ok) throw new Exception("Unexpected profile mapping or contents.");
}

var temp = Directory.CreateTempSubdirectory("ws-web-profiles-");
var root = Path.Combine(temp.FullName, "web");
var a = new string('A', 64);
var b = new string('B', 64);
var active = Path.Combine(root, "active");
var marker = Path.Combine(active, a);
try
{
    var store = new WebChatProfiles(root);
    foreach (var bad in new[] { "", "a", new string('a', 64), new string('G', 64), a + "1", "../" + a[3..] })
    {
        Reject(() => store.Open(bad));
        Reject(() => store.Forget(bad));
    }
    store.ForgetAll();
    store.Forget(a);
    Check(!Directory.Exists(root));
    Check(!store.HasProfile(a) && !Directory.Exists(root));
    var first = store.Open(a);
    Check(store.HasProfile(a) && !store.HasProfile(b));
    var second = store.Open(b);
    Check(first != second && Directory.Exists(first) && Directory.Exists(second));
    File.WriteAllText(Path.Combine(first, "session"), "fixture");
    Check(new WebChatProfiles(root).Open(a) == first);
    Check(File.ReadAllText(Path.Combine(store.Open(a), "session")) == "fixture");
    Parallel.For(0, 20, _ => Check(store.Open(b) == second));

    string id = File.ReadAllText(marker);
    foreach (string bad in new[] { "../", File.ReadAllText(Path.Combine(active, b)), new string('X', 256) })
    {
        File.WriteAllText(marker, bad);
        Reject(() => store.Open(a));
        Reject(() => store.Forget(a));
        Check(store.Open(b) == second);
    }
    File.WriteAllText(marker, id);
    var keep = Path.Combine(temp.FullName, "external");
    Directory.CreateDirectory(keep);
    var sentinel = Path.Combine(keep, "keep.txt");
    File.WriteAllText(sentinel, "safe");
    if (!OperatingSystem.IsWindows())
    {
        // Windows unprivileged hosts may lack symlink creation permission.
        var link = Path.Combine(temp.FullName, "linked");
        Directory.CreateSymbolicLink(link, keep);
        var redirected = new WebChatProfiles(Path.Combine(link, "other"));
        Reject(() => redirected.Open(a));
        Reject(redirected.ForgetAll);
        Check(!Directory.Exists(Path.Combine(keep, "other")));
        File.Delete(marker);
        File.CreateSymbolicLink(marker, sentinel);
        Reject(() => store.Open(a));
        Reject(() => store.Forget(a));
        File.Delete(marker);
        File.WriteAllText(marker, id);
        Directory.Move(first, first + ".saved");
        Directory.CreateSymbolicLink(first, keep);
        Reject(() => store.Open(a));
        Reject(() => store.Forget(a));
        Directory.Delete(first);
        Directory.Move(first + ".saved", first);
        Directory.CreateSymbolicLink(Path.Combine(first, "link"), keep);
    }

    using (File.Open(Path.Combine(first, "session"), FileMode.Open, FileAccess.Read, FileShare.None))
    {
        store.Forget(a);
        Check(!File.Exists(marker));
        var fresh = store.Open(a);
        Check(fresh != first && !File.Exists(Path.Combine(fresh, "session")));
        Check(store.Open(b) == second);
    }
    var reopened = store.Open(a);
    store.ForgetAll();
    Check(!Directory.Exists(active));
    var last = store.Open(a);
    Check(last != reopened && last != first && store.Open(b) != second);
    Check(SpinWait.SpinUntil(() => !Directory.EnumerateDirectories(root, "retired-*").Any(), 5000));
    Check(!Directory.Exists(first) && !Directory.Exists(second) && !Directory.Exists(reopened));
    Check(Directory.Exists(last) && File.ReadAllText(sentinel) == "safe");
    Console.WriteLine("Web profile persistence, account isolation, path checks and rotation passed.");
}
finally
{
    temp.Delete(recursive: true);
}
