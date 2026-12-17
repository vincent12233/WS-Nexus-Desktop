using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Nexus;

// Private trial only. Every tab starts with its own in-memory DesktopSession.
// No account login, file-system workspace, directory watching or portable backups.
var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 17 * 1024 * 1024);
var app = builder.Build();
using var reader = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("WS-Nexus.html")!);
var page = Encoding.UTF8.GetBytes(reader.ReadToEnd()
    .Replace("<html lang=", "<html data-trial lang=")
    .Replace("default-src 'none';", "default-src 'none'; connect-src 'self';")
    .Replace("WS Nexus · 本地工作台", "WS Nexus · 临时工作区"));
app.Use(async (ctx, next) => {
    ctx.Response.Headers.CacheControl = "private, no-store";
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    ctx.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    await next();
});
app.MapMethods("/try", ["GET","HEAD"], () => Results.Bytes(page,"text/html; charset=utf-8"));

// A standalone document. It does not load the trial client or use its command channel.
using var mobileReader = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("WS-Nexus-Mobile.html")!);
var mobile = Encoding.UTF8.GetBytes(mobileReader.ReadToEnd());
app.MapMethods("/phone", ["GET","HEAD"], () => Results.Bytes(mobile,"text/html; charset=utf-8"));
app.MapMethods("/WS-Nexus-Mobile.html", ["GET","HEAD"], () => Results.Bytes(mobile,"text/html; charset=utf-8","WS-Nexus-Mobile.html"));

// Optional allowlisted downloads beside the private preview, never a directory server.
var files = Environment.GetEnvironmentVariable("NEXUS_TRIAL_FILES");
if (string.IsNullOrEmpty(files)) app.MapGet("/", () => Results.Redirect("/try"));
else
{
    void Serve(string path, string file, string mime, bool download=false)
    {
        var source = Path.Combine(files,file);
        if (!File.Exists(source)) return;
        app.MapMethods(path, ["GET","HEAD"], () => Results.File(source, mime,
            download ? file : null, enableRangeProcessing:true));
    }
    Serve("/","index.html","text/html; charset=utf-8");
    Serve("/home.png","home.png","image/png");
    Serve("/guide","Guide.html","text/html; charset=utf-8");
    Serve("/Guide.html","Guide.html","application/octet-stream",true);
    Serve("/SHA256.txt","SHA256.txt","text/plain",true);
    // Keep existing links usable while a newer build is only staged locally.
    string[] versions=["0.2.27","0.2.26","0.2.25","0.2.24","0.2.23","0.2.22","0.2.21","0.2.20","0.2.19","0.2.18","0.2.17","0.2.16","0.2.15","0.2.14","0.2.13","0.2.12","0.2.11","0.2.10","0.2.9","0.2.8","0.2.7","0.2.6","0.2.5","0.2.4","0.2.3","0.2.2","0.2.1","0.2.0"];
    foreach(var platform in new[]{"Source","Windows-x64"})
    {
        bool latest=true;
        foreach(var version in versions)
        {
            var name=$"WS-Nexus-{version}-{platform}.zip";
            if(!File.Exists(Path.Combine(files,name)))continue;
            Serve("/"+name,name,"application/zip",true);
            if(latest)Serve(platform=="Source"?"/Source.zip":"/WS-Nexus.zip",name,"application/zip",true);
            latest=false;
        }
    }
    foreach(var version in versions)
        Serve($"/Guide-{version}.html",$"Guide-{version}.html","application/octet-stream",true);
}

var rooms = new ConcurrentDictionary<string,Room>();
using var sweep = new Timer(state => {
    foreach(var (token,room) in rooms)
        lock(room)
            if (DateTime.UtcNow-room.Last > TimeSpan.FromMinutes(30) && rooms.TryRemove(token,out _))
                room.Session.Dispose();
},null,TimeSpan.FromMinutes(1),TimeSpan.FromMinutes(1));
app.Lifetime.ApplicationStopped.Register(() => {
    foreach(var room in rooms.Values) room.Session.Dispose();
});
app.MapPost("/trial/command", (HttpRequest request, JsonElement payload) =>
{
    if (request.Headers["X-Nexus-Trial"]!="1" || payload.ValueKind!=JsonValueKind.Object ||
        !payload.TryGetProperty("id",out var rid) || rid.ValueKind!=JsonValueKind.Number || !rid.TryGetInt64(out var id) ||
        !payload.TryGetProperty("action",out var method) || method.ValueKind!=JsonValueKind.String ||
        !payload.TryGetProperty("args",out var input) || input.ValueKind!=JsonValueKind.Object)
        return Results.BadRequest();
    IResult Error(string error) => Results.Json(new {id,error});
    IResult Reply(string json) => Results.Text(json,"application/json; charset=utf-8");
    var action = method.GetString()!;
    var token = payload.TryGetProperty("session",out var key) && key.ValueKind==JsonValueKind.String ? key.GetString()! : "";
    if (action=="session.demo")
    {
        lock(rooms)
        {
            if (rooms.Count>=8) return Error("已有多个试用窗口，请先退出不用的工作区。");
            var room = new Room();
            var response = room.Session.Dispatch(payload.GetRawText());
            using var reply = JsonDocument.Parse(response);
            if (reply.RootElement.TryGetProperty("result",out var result))
                rooms[result.Text("session")] = room;
            else room.Session.Dispose();
            return Reply(response);
        }
    }
    if (!rooms.TryGetValue(token,out var current))
        return action=="session.lock" ? Results.Json(new {id,result=new {}}) : Error("试用已结束，请刷新后重新进入。");
    lock(current)
    {
        if (!rooms.ContainsKey(token)) return Error("试用工作区已关闭。");
        if (action=="session.lock")
        {
            rooms.TryRemove(token,out _);
            current.Session.Dispose();
            return Results.Json(new {id,result=new {}});
        }
        if (action.StartsWith("session.",StringComparison.Ordinal) || action.StartsWith("device.",StringComparison.Ordinal) ||
            action.StartsWith("seat.",StringComparison.Ordinal) || action.StartsWith("legacy.",StringComparison.Ordinal) ||
            action.StartsWith("model.",StringComparison.Ordinal) || action.StartsWith("send.",StringComparison.Ordinal) ||
            action.StartsWith("catalogBridge.",StringComparison.Ordinal) ||
            action.StartsWith("groupSync.",StringComparison.Ordinal) || action.StartsWith("update.",StringComparison.Ordinal) ||
            action is "maintenance.prepareReset" or "maintenance.verifyBackup" or "maintenance.export" or "maintenance.directory" or "maintenance.password" ||
            action=="automation.feed" && input.TryGetProperty("folder",out var path) &&
            (path.ValueKind!=JsonValueKind.String || path.GetString()!=""))
            return Error("此操作需要桌面版，网页试用不访问本机目录。");
        if (action is not ("automation.tick" or "maintenance.tick")) current.Last=DateTime.UtcNow;
        return Reply(current.Session.Dispatch(payload.GetRawText()));
    }
});
app.Run();

sealed class Room
{
    public DesktopSession Session { get; } = new();
    public DateTime Last { get; set; } = DateTime.UtcNow;
}
