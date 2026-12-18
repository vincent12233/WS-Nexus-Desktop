using System.Text.Json;
using static Nexus.Windows.WebChatPolicy;

int count = 0;
void Check(bool ok, string reason)
{
    if (!ok) throw new InvalidOperationException(reason);
    count++;
}

Check(Home == "https://web.whatsapp.com/" && IsPage(Home) && IsResource(Home), "Home");
Check(IsPage("HTTPS://Web.WhatsApp.com:443/send?text=hello%20world#ok"), "Canonical origin");
Check(IsResource("https://static.whatsapp.net/assets/app.js"), "Static assets");
Check(IsResource("https://media.example.cdn.whatsapp.net/image"), "Media");
Check(IsResource("https://s.fbcdn.net/font"), "CDN");
Check(IsSocket("wss://web.whatsapp.com/ws/chat") && IsSocket("wss://g.whatsapp.net:443/"), "WSS");
foreach (var subresource in new[] {
    "https://whatsapp.com", "https://www.whatsapp.com/", "https://web.whatsapp.com.whatsapp.net/",
    "https://static.whatsapp.net/", "https://media.fbcdn.net/",
    "data:image/png;base64,YQ==", "data:audio/ogg;base64,YQ==", "data:video/mp4;base64,YQ==",
    "data:font/woff2;base64,YQ==", "blob:https://web.whatsapp.com/01020304"
})
{
    Check(IsResource(subresource) && !IsPage(subresource) && !IsSocket(subresource), subresource);
}
foreach (var bad in new string?[] {
    null, "", " ", "https:///web.whatsapp.com/", "//web.whatsapp.com", "file:///tmp/whatsapp.com",
    "javascript:alert(1)", "data:text/html,<p>inactive</p>", "blob:null/123",
    "blob:https://web.whatsapp.com.invalid/id", "blob:https://static.whatsapp.net/id",
    "http://web.whatsapp.com/", "https://ws-nexus.invalid/", "https://127.0.0.1/",
    "https://[::1]/", "https://localhost/", "https://web.whatsapp.com.evil.test/",
    "https://xwhatsapp.net/", "https://examplefbcdn.net/", "https://whatsapp.com@evil.test/",
    "https://evil.test@web.whatsapp.com/", "https://@web.whatsapp.com/",
    "https://web.whatsapp.com:8443/", "https://web.whatsapp.com:/", "https://web.whatsapp.com./",
    "https://web.whatsapp.com\\@evil.test/", "https://evil.test\\@web.whatsapp.com/",
    "https://web.whatsаpp.com/", "https://web%2ewhatsapp.com/", "https://web.whatsapp.com\n/",
    "https://..whatsapp.net/", "https://-invalid.whatsapp.com/",
    "ws://web.whatsapp.com/", "wss://evil.test/", "wss://s.fbcdn.net/", "wss://web.whatsapp.com:8443/",
    "wss://web.whatsapp.com@local.test/", "wss://127.0.0.1/", "wss://evil.test@web.whatsapp.com/"
})
{
    Check(!IsPage(bad) && !IsResource(bad) && !IsSocket(bad), "Unexpected access " + bad);
}

var view = Guid.NewGuid();
Check(IsView(view.ToString("D")) && IsView(view.ToString("D").ToUpperInvariant()), "View id");
foreach (var id in new[] { null, "", Guid.Empty.ToString(), view.ToString("N"), view.ToString("B"), " " + view, "../work" })
    Check(!IsView(id), "Invalid view id");

JsonElement Box(double x = 0, double y = 68, double w = 1100, double h = 532, double vw = 1100, double vh = 600) =>
    JsonSerializer.SerializeToElement(new { rect = new {x, y, width = w, height = h, viewportWidth = vw, viewportHeight = vh} });

Check(Bounds(Box(), 1100, 600) == (0d, 68d, 1100d, 532d), "Identity scale");
Check(Bounds(Box(), 1375, 750) == (0d, 85d, 1375d, 665d), "125% zoom");
Check(Bounds(Box(100.1, 80.5, 300.3, 110.5), 1100, 600) == (101d, 81d, 299d, 110d), "Round inwards");
Check(Bounds(Box(-.5, 35.9, 1100.8, 565), 1100, 600) == (0d, 36d, 1100d, 564d), "Clamp slight overhang");
Check(Bounds(Box(w:120, h:100), 1100, 600) != null, "Minimum usable size");
foreach (var rect in new[] {
    default, Box(y:0, h:600), Box(x:-2), Box(y:34), Box(w:0), Box(h:-1),
    Box(w:119), Box(h:99), Box(w:1102), Box(h:534), Box(vw:0), Box(vh:-1),
    Box(x:double.MaxValue), Box(h:double.MaxValue), Box(vw:1e290, vh:1e290)
})
    Check(Bounds(rect, 1100, 600) == null, "Invalid rectangle");
foreach (var json in new[] {
    "null", "[]", "{}", """{"rect":false}""",
    """{"rect":{"x":0,"y":50,"width":"800","height":450,"viewportWidth":1100,"viewportHeight":600}}""",
    """{"rect":{"x":0,"y":50,"width":800,"height":1e800,"viewportWidth":1100,"viewportHeight":600}}"""
})
    Check(Bounds(JsonSerializer.Deserialize<JsonElement>(json), 1100, 600) == null, "Malformed rectangle");
Check(Bounds(Box(), 0, 0) == null && Bounds(Box(), double.NaN, 600) == null &&
      Bounds(Box(), 1100, double.PositiveInfinity) == null, "Invalid host size");
Check(Bounds(Box(), 1200, 600) == null, "Stale viewport after resize");
var hidden = new List<string>();
var disposed = new List<string>();
var tabs = new Nexus.Windows.WebChatSessions<string>(hidden.Add, disposed.Add);
bool authorized = true;
var first = tabs.Add("A", "profile-a", "a", "page A", () => authorized);
first.Loaded = true;
Check(tabs.Select(first) && tabs.Interactive(first), "First tab ready");
var second = tabs.Add("B", "profile-b", "b", "page B", () => true);
Check(tabs.Visible == first && !tabs.Interactive(second), "Background open never takes focus");
Check(tabs.Select(second) && !tabs.Interactive(second), "Loading page cannot request permissions");
Check(!second.StartupExpired(300_000), "Queued page has no navigation deadline");
second.BeginNavigation(300_000);
Check(!second.StartupExpired(359_999), "Allow slow first navigation");
Check(second.StartupExpired(360_000), "Stalled first navigation times out");
Check(!first.StartupExpired(360_000), "Other account remains active");
second.Loaded = true;
Check(!second.StartupExpired(900_000), "Never expire a loaded page");
Check(tabs.Interactive(second) && !tabs.Interactive(first) && hidden.SequenceEqual(["page A"]), "Switch isolates controls");
tabs.Hide();
Check(tabs.Visible == null && tabs.Count == 2 && disposed.Count == 0, "Hide retains both");
Check(tabs.Select(first) && tabs.Interactive(first) && tabs.Matches("profile-b","b"), "Reuse original pages");
foreach (var (account, key, duplicate) in new[] { ("A", "other", "c"), ("C", "profile-b", "c"), ("C", "other", "b") })
{
    try { tabs.Add(account,key,duplicate,"wrong",()=>true); throw new Exception("Duplicate tab accepted"); }
    catch (InvalidOperationException) { }
}
Check(tabs.Select(second) && !tabs.Matches("profile-b","a"), "Reject cross-account access");
authorized = false;
foreach (var site in tabs.Snapshot().Where(s => !s.Authorized())) tabs.Remove(site);
Check(tabs.Interactive(second) && disposed.SequenceEqual(["page A"]), "Revocation in background");
var replacement = tabs.Add("A","profile-a","new-a","new A",()=>true);
tabs.Remove(first);
Check(!tabs.Select(first) && tabs.Live(replacement) && tabs.Interactive(second), "Ignore stale callbacks");
foreach (var site in tabs.Snapshot()) tabs.Remove(site);
Check(tabs.Visible == null && tabs.Count == 0 && disposed.Count == 3, "Lock closes all");
Console.WriteLine($"Web chat policy passed {count} offline checks.");
