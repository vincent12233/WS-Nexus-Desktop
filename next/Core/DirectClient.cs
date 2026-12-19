using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace Nexus;

// The linked-device helper is never loaded in the web trial. Only the desktop command
// thread inspects the database. The child communicates over its own redirected pipes.
internal sealed partial class DirectClient : IDisposable
{
    static readonly string Runtime=Path.Combine(AppContext.BaseDirectory,"Device");
    static readonly string Script=Path.Combine(Runtime,"login.mjs");
    static string? Metadata(string key)=>Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a=>a.Key==key)?.Value;
    static readonly string? Digest=Metadata("DeviceScriptSHA256"),NodeDigest=Metadata("DeviceNodeSHA256");
    static string Node => NodeDigest!=null ? Path.Combine(Runtime,"node.exe")
        : OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"nodejs","node.exe")
        : OperatingSystem.IsLinux() && File.Exists(Path.Combine(Runtime,"node")) ? Path.Combine(Runtime,"node")
        : OperatingSystem.IsMacOS() && File.Exists("/opt/homebrew/bin/node") ? "/opt/homebrew/bin/node"
        : File.Exists("/usr/local/bin/node") ? "/usr/local/bin/node" : "/usr/bin/node";
    internal static bool Installed => Digest?.Length==64 && File.Exists(Script) && File.Exists(Node);

    readonly Process child=new();
    readonly FileStream lease;
    readonly CancellationTokenSource stop=new();
    readonly SemaphoreSlim writer=new(1,1);
    readonly Channel<(JsonElement Data,bool Archive)> inbox=Channel.CreateBounded<(JsonElement,bool)>(8);
    // The helper waits for a credit before writing another history page. Keep one
    // extra window for authenticated pages received just before a socket rotates.
    // Neither history nor directory packets occupy slots needed by live messages.
    const int HistoryWindow=4;
    readonly Channel<(JsonElement Data,bool Archive)> historyPages=Channel.CreateBounded<(JsonElement,bool)>(HistoryWindow*2);
    readonly Channel<(JsonElement Data,bool Archive)> historyOffers=Channel.CreateBounded<(JsonElement,bool)>(64);
    // Some devices deliver one chat at a time. Drain up to 100 metadata rows
    // together so a directory of individual updates cannot monopolize the pipe.
    readonly Channel<(string Phone,long At)> directory=
        Channel.CreateBounded<(string,long)>(10000);
    internal int HistoryQueued=>historyPages.Reader.Count;
    internal bool PacketsReady=>inbox.Reader.TryPeek(out _) || historyPages.Reader.TryPeek(out _) ||
        historyOffers.Reader.TryPeek(out _) || directory.Reader.TryPeek(out _);
    readonly string self,identity,scope,role;
    readonly bool offeredMedia;
    volatile IReadOnlySet<string>? known;
    bool followCustomers;
    string? customerRequest;
    internal bool CheckingCustomers=>Volatile.Read(ref customerRequest)!=null;
    internal string? TakeCustomerRequest()=>Interlocked.Exchange(ref customerRequest,null);
    bool AllPrivate=>role=="assistant" && scope=="" && known==null;
    // Full-inbox packets and directory rows were authenticated at enqueue.
    // Roster-bound sessions keep waiting for the renewed contact scope.
    internal bool CanDrain=>Status=="WORKING" || (AllPrivate && active && Status=="RECONNECTING");
    internal string CheckedStatus(string expected)=>expected==self ? state.Status :
        throw new InvalidOperationException("设备本人号码已变化，请重新核对。");
    volatile bool active,media,archiveWaiting,archiveLimited,includeArchived;
    volatile string verifiedArchive="";
    sealed record HistoryState(string Result="",int Attempt=0,int Progress=-1,bool Gap=false,long Due=0);
    HistoryState history=new();
    // Only the reader advances this counter. A fast reconnect or archive
    // recheck must invalidate confirmations even between two desktop polls.
    volatile int approvalVersion;
    internal int ApprovalVersion=>approvalVersion;
    sealed record View(string Status,string Error="",string Image="",string Connection="");
    volatile View state=new("STARTING");
    internal string Status=>state.Status;
    internal string Me=>Status=="WORKING"?self:"";
    internal string Image=>state.Image;
    internal string Error=>state.Error;
    internal string Connection=>state.Connection;
    internal bool ArchiveWaiting=>archiveWaiting;
    internal bool ArchiveLimited=>archiveLimited;
    internal bool ContactsPaused=>archiveWaiting || archiveLimited;
    internal bool ContactsReady=>!ContactsPaused && Connection!="" && verifiedArchive==Connection;
    internal int MediaIssues {get;private set;}
    internal int InvalidRows {get;private set;}
    internal int FilteredRows {get;private set;}
    internal bool ArchiveVerified=>includeArchived && !archiveWaiting && Connection!="" && verifiedArchive==Connection;

    sealed class Pending(string target,string grant="",string text="",string originalId="",string control="",bool outgoing=true)
    {
        internal readonly string Control=control;
        internal readonly bool Outgoing=outgoing;
        internal readonly string Target=target, Grant=grant, Text=text, OriginalId=originalId, Id=Guid.NewGuid().ToString("N").ToUpperInvariant();
        internal readonly TaskCompletionSource<WahaClient.Sent> Result=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long Echo;
        internal int? Ack;
    }
    Pending? sending;
    static WahaClient.Uncertain Unknown()=>new("设备未确认发送结果，请在手机中核对后再处理。");

    static bool Phone(string value)=>value.Length is >=8 and <=16 && value[0]=='+' && value[1]!='0' && value[1..].All(char.IsAsciiDigit);
    internal static string Folder(SqliteConnection db,string account,long generation)
    {
        if(!Path.IsPathFullyQualified(db.DataSource) || generation<=0)
            throw new InvalidOperationException("请先在本机加密工作区绑定账号。");
        var name=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {account,generation})));
        var folder=db.DataSource+".device-"+name;
        if(new DirectoryInfo(folder).LinkTarget!=null) throw new InvalidOperationException("设备目录不能使用链接。");
        return folder;
    }
    static FileStream Lock(string folder)
    {
        if(OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        foreach(var file in new[]{"device.lock","device.sealed","device.sealed.tmp"})
            if(new FileInfo(Path.Combine(folder,file)).LinkTarget!=null)throw new InvalidOperationException("设备文件不能使用链接。");
        try{return File.Open(Path.Combine(folder,"device.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}
        catch(IOException){throw new InvalidOperationException("此账号的设备连接正在使用，请先停止连接。");}
    }
    internal static bool HasSession(SqliteConnection db,string account,long generation)=>
        File.Exists(Path.Combine(Folder(db,account,generation),"device.sealed"));

    internal static void Forget(SqliteConnection db,string account,long generation)
    {
        string folder=Folder(db,account,generation);
        if(!Directory.Exists(folder))return;
        using var held=Lock(folder);
        File.Delete(Path.Combine(folder,"receive.sealed"));
        File.Delete(Path.Combine(folder,"device.sealed"));
        File.Delete(Path.Combine(folder,"device.sealed.tmp"));
        foreach(var file in Directory.EnumerateFiles(folder,"device.sealed.revoked-*"))File.Delete(file);
    }

    internal DirectClient(SqliteConnection db,string account,long generation,string expectedMe,bool media,string peer="",string role="assistant",bool monitorActions=false)
    {
        if(role is not ("assistant" or "support" or "vip" or "monitor") || (role=="monitor")!=(account=="")
            || role!="assistant" && (media || peer!=""))
            throw new InvalidOperationException("请核对当前账号用途和接收范围。");
        this.role=role;
        if(!Installed)throw new InvalidOperationException("此安装包缺少设备组件或 Node.js 22 以上运行环境。");
        if(!Phone(expectedMe) || peer!=""&&(!Phone(peer)||peer==expectedMe))
            throw new ArgumentException("请核对本机号码和联系人号码，均需包含 + 和国家区号。");
        // Pin both handles through process start. A missing bundled runtime never falls back to the system one.
        using var script=File.OpenRead(Script);
        using var node=NodeDigest==null?null:File.OpenRead(Node);
        if(Convert.ToHexString(SHA256.HashData(script))!=Digest ||
            node!=null && Convert.ToHexString(SHA256.HashData(node))!=NodeDigest)
            throw new InvalidOperationException("设备组件校验失败，请重新安装完整程序。");
        self=expectedMe;
        scope=peer;
        offeredMedia=media;
        identity=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("WSNexus/inbox/1/"+self[1..])));
        var folder=Folder(db,account,generation);
        var sql=new ModuleDb(db);
        lease=Lock(folder);
        try
        {
            if(HasSession(db,account,generation) && sql.Id("""
                SELECT 1 FROM wa_identity WHERE account=$p0 AND generation=$p1 AND phone=$p2
                """,account,generation,self)!=1)
                throw new InvalidOperationException("本机有未确认的旧配对，未读取。请核对本人号码，或清除本机配对后重新扫码。");
            var owner=(byte[])sql.Scalar("SELECT owner FROM maintenance_local WHERE id=1")!;
            var key=HMACSHA256.HashData(owner,JsonSerializer.SerializeToUtf8Bytes(new {purpose="direct-v1",account,generation}));
            CryptographicOperations.ZeroMemory(owner);
            try
            {
                var start=new ProcessStartInfo(Node){
                    WorkingDirectory=folder,CreateNoWindow=true,UseShellExecute=false,
                    RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
                    StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=new UTF8Encoding(false)
                };
                start.ArgumentList.Add(Script);
                foreach(var name in start.Environment.Keys.Where(k=>k.StartsWith("NODE_",StringComparison.OrdinalIgnoreCase)).ToArray())
                    start.Environment.Remove(name);
                start.Environment.Remove("SSLKEYLOGFILE");
                child.StartInfo=start;
                child.Start();
                child.ErrorDataReceived+=(_,_)=>{};
                child.BeginErrorReadLine();
                child.StandardInput.AutoFlush=true;
                // No discovery, media or history until the operator confirms the verified identity.
                child.StandardInput.WriteLine(role=="assistant"
                    ?JsonSerializer.Serialize(new {key,desktopPrivate=true,privateAccounts=Array.Empty<object>(),privateHistoryWindow=HistoryWindow})
                    :JsonSerializer.Serialize(new {key,desktopGroups=true,allGroups=true,groupChat=role!="monitor",monitorActions}));
                _=Task.Run(ReadLoop);
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        catch { Dispose();throw; }
    }

    HistoryState History=>Volatile.Read(ref history);
    internal string HistorySync=>History.Result;
    internal int HistoryAttempt=>History.Attempt;
    internal int HistoryProgress=>History.Progress;
    internal bool HistoryGap=>History.Gap;
    internal long HistoryWaitSeconds=>Math.Max(0,(History.Due-Environment.TickCount64+999)/1000);
    internal bool CanRetryArchive=>AllPrivate && active && Status=="WORKING" &&
        !archiveWaiting && (verifiedArchive==Connection || ArchiveLimited) &&
        HistorySync is "partial" or "directory-error" or "scheduled" or "recent" or "expired" or "declined" or "phone-offline" or "error" or "timeout" or "empty" or "busy";

    internal void RetryArchive(int approval)
    {
        var id=Connection;
        var previous=History;
        var retrying=new HistoryState("retrying");
        if(!CanRetryArchive || approval!=ApprovalVersion || id!=Connection ||
            !ReferenceEquals(Interlocked.CompareExchange(ref history,retrying,previous),previous))
            throw new InvalidOperationException("当前无法重试历史接收，请重新核对连接和接收状态。");
        _=Retry(id);

        async Task Retry(string connection)
        {
            try { await Write(new {action="desktop-retry-sync",connectionId=connection},connection,stop.Token); }
            catch { if(Connection==connection)Interlocked.CompareExchange(ref history,new("error"),retrying); }
        }
    }

    internal void Activate(bool media,bool includeArchived=false,IReadOnlySet<string>? known=null,bool followCustomers=false)
    {
        if(Status!="WORKING" || media&&!offeredMedia)throw new InvalidOperationException("请重新核对设备登录与媒体授权。");
        if(known!=null && (!AllPrivate || known.Count==0&&!followCustomers || known.Count>10000 || known.Any(p=>!Phone(p)||p==self)))
            throw new InvalidOperationException("请重新核对本机已有私聊范围。");
        this.known=known;
        this.followCustomers=followCustomers;
        this.media=media;
        this.includeArchived=includeArchived;
        active=true;
        if(role=="assistant")_=Configure(initialSync:true);
    }

    async Task Write(object command,string connection,CancellationToken token,CancellationToken? writing=null)
    {
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if(connection=="" || state.Connection!=connection || !active)throw new InvalidOperationException("连接已改变，请重新核对账号。");
            var line=JsonSerializer.Serialize(command);
            token.ThrowIfCancellationRequested();
            await child.StandardInput.WriteLineAsync(line.AsMemory(),writing??token).ConfigureAwait(false);
        }
        finally { writer.Release(); }
    }

    internal async Task Configure(IReadOnlySet<string>? update=null,string? request=null,bool initialSync=false)
    {
        if(update!=null)known=update;
        if(Status!="WORKING")return;
        string id=state.Connection;
        try
        {
            if(update==null && request!=null)
            {
                await Write(new {action="customer-checked",connectionId=id,request},id,stop.Token);
                return;
            }
            if(update==null)await Write(new {action="media-setting",enabled=media},id,stop.Token);
            if(known!=null)await Write(new {action="sync-settings",directory=false,discover=false,automatic=false,
                connectionId=id,includeArchived,known,followCustomers,request},id,stop.Token);
            else if(scope=="")await Write(new {action="sync-settings",directory=true,discover=true,automatic=true,initialSync,
                connectionId=id,includeArchived,historyMedia=media},id,stop.Token);
            else await Write(new {action="add",phone=scope,connectionId=id,includeArchived},id,stop.Token);
        }
        catch { if(state.Connection==id)Fail("设备接收设置未生效，请重新连接。"); }
    }

    void Fail(string reason,string status="FAILED")
    {
        archiveWaiting=archiveLimited=false;
        verifiedArchive="";
        state=new(status,reason);
        sending?.Result.TrySetException(Unknown());
        if(!stop.IsCancellationRequested)stop.Cancel();
    }

    async Task ReadLoop()
    {
        try
        {
            while(await child.StandardOutput.ReadLineAsync(stop.Token) is { } line)
            {
                if(!line.StartsWith("WSN1 ",StringComparison.Ordinal))continue;
                if(line.Length>12*1024*1024)throw new InvalidDataException();
                using var packet=JsonDocument.Parse(line.AsMemory(5));
                var data=packet.RootElement;
                string kind=data.Text("state");
                if(kind=="qr")
                {
                    if(active){Fail("手机需要重新配对，请重新打开设备连接。","REVOKED");return;}
                    string qr=WahaClient.PairingImage(data.GetProperty("image").GetBytesFromBase64(),"image/png");
                    state=new("SCAN_QR_CODE",Image:qr);
                    continue;
                }
                if(kind is "connecting" or "paired" or "reconnecting")
                {
                    TakeCustomerRequest();
                    archiveWaiting=archiveLimited=false;
                    verifiedArchive="";
                    Volatile.Write(ref history,new());
                    selection=null;
                    state=new(kind=="reconnecting"?"RECONNECTING":"STARTING");
                    sending?.Result.TrySetException(Unknown());
                    continue;
                }
                if(kind=="revoked"){Fail("关联已在手机上解除，请重新配对。","REVOKED");return;}
                if(kind is "store-error" or "session-error" or "offline" or "failed" or "replaced")
                {Fail("设备会话不可用，请核对手机关联和本机配对。");return;}
                if(data.Text("sourceIdentity")!=identity)
                {Fail("手机登录身份与本人号码不符，接收和发送均已停止。");return;}
                if(kind=="online")
                {
                    var id=data.Text("connectionId");
                    if(!Guid.TryParseExact(id,"D",out _))throw new InvalidDataException();
                    archiveWaiting=archiveLimited=false;
                    verifiedArchive="";
                    Volatile.Write(ref history,new());
                    approvalVersion++;
                    state=new("WORKING",Connection:id);
                    if(active && role=="assistant")await Configure();
                    continue;
                }
                var packetConnection=data.Text("connectionId");
                if(packetConnection!="" && packetConnection!=Connection)continue;
                if(kind=="archive-limited")
                {
                    // The helper acknowledged the private message scope on this socket.
                    // Contact data and explicitly archived packets still need an actual index.
                    if(active && role=="assistant" && includeArchived && Status=="WORKING" &&
                        packetConnection!="" && packetConnection==Connection)
                    {
                        if(verifiedArchive==packetConnection)approvalVersion++;
                        verifiedArchive="";
                        archiveLimited=true;
                        archiveWaiting=false;
                    }
                    continue;
                }
                if(kind is "archive-wait" or "archive-ready")
                {
                    if(Status=="WORKING" && (role=="assistant" || data.Text("connectionId")==Connection))
                    {
                        archiveWaiting=kind=="archive-wait";
                        verifiedArchive=archiveWaiting?"":packetConnection;
                        archiveLimited=false;
                        if(archiveWaiting)approvalVersion++;
                    }
                    continue;
                }
                if(!active || Status!="WORKING")continue;
                if(kind=="customer-refresh" && followCustomers && packetConnection==Connection)
                {
                    var request=data.Text("request",36);
                    if(Guid.TryParseExact(request,"D",out _))Volatile.Write(ref customerRequest,request);
                    continue;
                }
                if(kind=="private-sync" && AllPrivate && packetConnection==Connection)
                {
                    var result=data.Text("result",32);
                    if(result is "partial" or "receiving" or "recent" or "scheduled" or "requested" or "accepted" or "received" or "expired" or "declined" or
                        "unsupported" or "phone-offline" or "error" or "timeout" or "empty" or "busy" or "directory-error")
                    {
                        int attempt=result is "accepted" or "receiving" ? HistoryAttempt : Math.Clamp(data.Int("attempt"),0,2);
                        int progress=result=="receiving"?Math.Clamp(data.Int("progress",-1),-1,100):-1;
                        long due=result=="scheduled"?Environment.TickCount64+1000L*Math.Clamp(data.Int("delaySeconds"),0,1800):0;
                        Volatile.Write(ref history,new(result,attempt,progress,data.Flag("gap"),due));
                    }
                    continue;
                }
                if(archiveWaiting && kind is "desktop-change" or "desktop-reaction")continue;
                if(kind=="desktop-history"){ReceiveHistory(data);continue;}
                if(kind=="desktop-book"){ReceiveBook(data);continue;}
                if(kind=="desktop-contact"){ReceiveContact(data);continue;}
                if(kind=="desktop-ack"){await QueueReceipt(data);continue;}
                if(role!="assistant")
                {
                    if(GroupPacket(kind,data))await inbox.Writer.WriteAsync((data.Clone(),false),stop.Token);
                    continue;
                }
                if(kind is "private-sent" or "private-uploaded" or "private-changed" or "private-reacted" or "private-read" or "private-command-error")
                {
                    if(sending is not { } pending || PacketKey(data,"id")!=pending.Id)continue;
                    if(kind is "private-changed" or "private-reacted" or "private-read")
                    {
                        if(pending.OriginalId=="" || packetConnection=="" || archiveWaiting || !Includes(pending.Target) ||
                            data.Text("phone")!=pending.Target || PacketKey(data,"originalId")!=pending.OriginalId)continue;
                        string key=Key(pending.Target,pending.Outgoing,pending.OriginalId);
                        if(kind=="private-read")
                        {
                            if(pending.Control=="read")pending.Result.TrySetResult(new(key,0,null));
                            continue;
                        }
                        bool reaction=kind=="private-reacted";
                        if(!TryFlag(data,"outgoing",out var direction) || pending.Outgoing!=direction ||
                            (reaction ? pending.Control!="react" || !data.TryGetProperty("emoji",out var emoji) ||
                                        emoji.ValueKind!=JsonValueKind.String || !emoji.ValueEquals(pending.Text)
                                      : pending.Control is not ("edit" or "revoke") || data.Text("change")!=pending.Control))continue;
                        long at=data.GetProperty("at").GetInt64();
                        if(reaction?ReactionTime(at):at>0)pending.Result.TrySetResult(new(key,at,null));
                        else pending.Result.TrySetException(Unknown());
                    }
                    else if(kind=="private-command-error")
                        pending.Result.TrySetException(data.Flag("dispatched",true)?Unknown():new InvalidOperationException("设备未发出消息，请核对连接、联系人及归档状态。"));
                    else if(pending.OriginalId=="")
                    {
                        long at=kind=="private-sent"?pending.Echo:data.GetProperty("at").GetInt64();
                        if(at>0)pending.Result.TrySetResult(new(Key(pending.Target,true,pending.Id),at,pending.Ack));
                        else pending.Result.TrySetException(Unknown());
                    }
                }
                else if(kind=="private-text" && sending is { } current && data.Text("key")==current.Id &&
                    data.Text("phone")==current.Target && data.Flag("outgoing"))
                {
                    if(data.Flag("archived") && (!ArchiveVerified || packetConnection!=Connection))continue;
                    current.Echo=data.GetProperty("at").GetInt64();
                    current.Ack=Workspace.MergeAck(current.Ack,Ack(data));
                }
                else if(kind=="private-directory")
                    await QueueDirectory(data,packetConnection);
                else if(kind=="private-batch")
                {
                    if(data.TryGetProperty("texts",out var texts) && texts.ValueKind==JsonValueKind.Array &&
                        texts.GetArrayLength() is >0 and <=100)
                        await historyPages.Writer.WriteAsync((data.Clone(),ArchiveVerified && Connection==packetConnection),stop.Token);
                    else if(data.Flag("flow"))_=ReturnHistoryCredit(packetConnection);
                }
                else if(kind=="private-media-offer" && data.Flag("history"))
                    await historyOffers.Writer.WriteAsync((data.Clone(),ArchiveVerified && Connection==packetConnection),stop.Token);
                else if(kind is "desktop-change" or "desktop-reaction" or "private-text" or "private-media-offer" or "private-media" or "private-media-error")
                    await inbox.Writer.WriteAsync((data.Clone(),ArchiveVerified && Connection==packetConnection),stop.Token);
            }
            Fail("设备进程已结束，请重新连接。");
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested){}
        catch { if(!stop.IsCancellationRequested)Fail("设备进程未能返回有效状态，请重新连接。"); }
        finally { Terminate(); }
    }

    internal static string Key(string phone,bool outgoing,string id)=>(outgoing?"true_":"false_")+phone[1..]+"@c.us_"+id;
    // A digest of an overlong WAHA ID can deduplicate a message, but cannot identify it on the phone.
    internal static string? ReferenceKey(string external,string address,bool outgoing,bool group=false)
    {
        var prefix=group?(outgoing?"true_":"false_")+address+"_":"wa:"+Key(address,outgoing,"");
        if(!external.StartsWith(prefix,StringComparison.Ordinal))return null;
        var key=external[prefix.Length..];
        return key.Length is 0 or >160 || key.Any(c=>c=='@' || char.IsWhiteSpace(c) || char.IsControl(c)) ||
            key.Length==64 && key.All(char.IsAsciiHexDigitUpper)?null:key;
    }
    internal static int? Ack(JsonElement packet)=>packet.TryGetProperty("ack",out var status) && status.ValueKind==JsonValueKind.Number &&
        status.TryGetInt32(out int ack) && ack is >=-1 and <=4 ? ack : null;
    // The helper sends bare keys. Never trim a different key into an existing ID.
    static string PacketKey(JsonElement item,string field="key")=>item.TryGetProperty(field,out var key) &&
        key.ValueKind==JsonValueKind.String && key.GetString() is {Length:>0 and <=160} id &&
        !id.Any(c=>c=='@' || char.IsWhiteSpace(c) || char.IsControl(c))?id:"";
    static bool TryFlag(JsonElement row,string field,out bool value)
    {
        row.TryGetProperty(field,out var flag);
        value=flag.ValueKind==JsonValueKind.True;
        return flag.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }
    static bool ReactionTime(long at)=>at>=1_230_768_000_000 && at<=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+86_400_000;
    static WahaClient.Reaction? Reaction(JsonElement row)=>
        row.ValueKind==JsonValueKind.Object && TryFlag(row,"mine",out var mine) &&
        row.TryGetProperty("at",out var stamp) && stamp.ValueKind==JsonValueKind.Number && stamp.TryGetInt64(out var at) &&
        row.TryGetProperty("emoji",out var emoji) && emoji.ValueKind==JsonValueKind.String &&
        emoji.GetString() is {} text?new(mine,text,at):null;

    internal static WahaClient.Reaction[]? Reactions(JsonElement row)=>
        row.TryGetProperty("reactions",out var items) && items.ValueKind==JsonValueKind.Array && items.GetArrayLength() is 1 or 2
            ?items.EnumerateArray().Select(Reaction).OfType<WahaClient.Reaction>().ToArray():null;

    bool Includes(string number)=>Phone(number)&&number!=self&&(known?.Contains(number)??(scope==""||number==scope));

    // Only a verified full-inbox grant can discover a peer without a message.
    // Do not retain names, contact cards or arbitrary fields from the helper.
    async ValueTask QueueDirectory(JsonElement data,string connection)
    {
        if(!AllPrivate || connection=="" || connection!=Connection || archiveWaiting ||
            verifiedArchive!=connection && !ArchiveLimited ||
            !data.TryGetProperty("chats",out var chats) || chats.ValueKind!=JsonValueKind.Array ||
            chats.GetArrayLength() is 0 or >100)return;
        long limit=DateTimeOffset.UtcNow.ToUnixTimeSeconds()+300;
        foreach(var row in chats.EnumerateArray())
        {
            if(row.ValueKind!=JsonValueKind.Object || row.TryGetProperty("jid",out _) ||
                !row.TryGetProperty("phone",out var peer) || peer.ValueKind!=JsonValueKind.String ||
                peer.GetString() is not {} phone || !Includes(phone) ||
                !row.TryGetProperty("at",out var stamp) || stamp.ValueKind!=JsonValueKind.Number ||
                !stamp.TryGetInt64(out long at) || at!=0 && (at<1_230_768_000 || at>limit) ||
                row.TryGetProperty("archived",out _) && (!TryFlag(row,"archived",out bool archived) || archived && !ArchiveVerified))
                continue;
            await directory.Writer.WriteAsync((phone,at),stop.Token);
        }
    }

    internal IReadOnlyList<(string Phone,long At)> PollDirectory()
    {
        if(!active || !AllPrivate || !CanDrain)return [];
        var rows=new List<(string Phone,long At)>();
        while(rows.Count<100 && directory.Reader.TryRead(out var row))
            rows.Add(row);
        return rows;
    }

    async Task ReturnHistoryCredit(string connection)
    {
        if(connection=="" || Connection!=connection)return;
        try { await Write(new {action="desktop-history-drained",connectionId=connection},connection,stop.Token); }
        catch { if(!stop.IsCancellationRequested && connection==Connection)Fail("设备历史接收中断，请重新连接。"); }
    }

    internal IReadOnlyList<(string Phone,WahaClient.Message Message)> Poll(
        Func<string,bool> allowed,Func<string,bool> mediaAllowed,Func<string,string,bool,int> matchCount)
    {
        var rows=new List<(string,WahaClient.Message)>();
        if(role!="assistant" || !active || !CanDrain)return rows;
        bool CanFetch(string phone)=>media && Includes(phone) && allowed(phone) && mediaAllowed(phone);
        void Add(JsonElement item,bool verified,bool file=false,bool batch=false)
        {
            // A malformed history entry must not cancel the whole connection or
            // roll back unrelated live messages in the same poll.
            bool archived=false;
            if(item.ValueKind!=JsonValueKind.Object ||
                !item.TryGetProperty("phone",out var address) || address.ValueKind!=JsonValueKind.String ||
                address.GetString() is not {} phone || !Phone(phone) ||
                !item.TryGetProperty("at",out var stamp) || stamp.ValueKind!=JsonValueKind.Number ||
                !stamp.TryGetInt64(out long at) || at<1_230_768_000 || at>DateTimeOffset.UtcNow.ToUnixTimeSeconds()+86400 ||
                !TryFlag(item,"outgoing",out bool outgoing) ||
                item.TryGetProperty("archived",out _) && !TryFlag(item,"archived",out archived) ||
                !item.TryGetProperty(file?"caption":"body",out var caption) || caption.ValueKind!=JsonValueKind.String)
            {InvalidRows++;return;}
            var id=PacketKey(item);
            var body=caption.GetString()!;
            if(id=="" || body.Length>16000 || body.Contains('\0')){InvalidRows++;return;}
            if(archived && !verified || !Includes(phone) || !allowed(phone)){FilteredRows++;return;}
            byte[]? bytes=null;
            string name="";
            if(file)
            {
                if(!CanFetch(phone) || item.Flag("history")&&!AllPrivate)return;
                name=WahaClient.MediaName(item.Text("name"),item.Text("mime"));
                if(name==""){MediaIssues++;return;}
                if(!item.TryGetProperty("data",out var encoded) || encoded.ValueKind!=JsonValueKind.String ||
                    !encoded.TryGetBytesFromBase64(out bytes) || bytes.Length is 0 or >8*1024*1024 ||
                    !WahaClient.ValidMedia(bytes,name)){MediaIssues++;return;}
                if(string.IsNullOrWhiteSpace(body))body="[附件]";
            }
            if(!string.IsNullOrWhiteSpace(body))
                rows.Add((phone,new(Key(phone,outgoing,id),body,outgoing,at,outgoing?Ack(item):null,name,bytes,archived,
                    !batch && !item.Flag("history") && item.Flag("notify"),Reactions:Reactions(item))));
        }
        bool Consume((JsonElement Data,bool Archive) packet)
        {
            var payload=packet.Data;
            string connection=payload.Text("connectionId");
            // ReadLoop verified the session before enqueue. A reconnect can precede this poll.
            // Recheck the current contact grant, but never reuse a download token on another socket.
            bool verified=packet.Archive;
            switch(payload.Text("state"))
            {
                case "desktop-reaction":
                case "desktop-change":
                    string peer=payload.Text("phone"),original=PacketKey(payload,"id"),change=payload.Text("change");
                    if(connection=="" || payload.Flag("archived")&&!verified ||
                        original=="" || !Includes(peer) || !allowed(peer) || payload.TryGetProperty("jid",out _) ||
                        !TryFlag(payload,"outgoing",out var sent))break;
                    string keyId=Key(peer,sent,original);
                    if(payload.Text("state")=="desktop-reaction")
                    {
                        if(Reaction(payload) is {} reaction)
                            rows.Add((peer,new(keyId,"",sent,0,ReceiptOnly:true,Reactions:[reaction])));
                        break;
                    }
                    if(change is not ("edit" or "revoke"))break;
                    string text=change=="edit"?payload.GetProperty("body").GetString()??"":"";
                    long at=payload.GetProperty("at").GetInt64();
                    if(change=="edit" && (at<1_230_768_000 || at>DateTimeOffset.UtcNow.ToUnixTimeSeconds()+86400 ||
                        string.IsNullOrWhiteSpace(text) || text.Length>16000 || text.Contains('\0')))break;
                    rows.Add((peer,new(keyId,text,sent,0,Change:change,ChangedAt:at)));
                    break;
                case "private-media-offer":
                    if(Status!="WORKING")break;
                    if(connection=="")connection=Connection;
                    if(connection!=Connection)break;
                    string phone=payload.Text("phone"),key=PacketKey(payload);
                    bool outgoing=payload.Flag("outgoing");
                    bool allow=key!="" && (!payload.Flag("archived") || verified) &&
                        (!payload.Flag("history") || AllPrivate) && CanFetch(phone);
                    if(allow)
                    {
                        var id=Key(phone,outgoing,key);
                        int matches=matchCount(phone,id,outgoing);
                        allow=matches==0;
                        if(matches==1)
                        {
                            int? ack=outgoing?Ack(payload):null;
                            var reactions=Reactions(payload);
                            if(ack!=null || reactions!=null)
                                rows.Add((phone,new(id,"",outgoing,0,ack,ReceiptOnly:true,Reactions:reactions)));
                        }
                    }
                    _=Fetch(payload.Text("token"),allow,connection);
                    break;
                case "private-media-error":
                    if(CanFetch(payload.Text("phone")))MediaIssues++;
                    break;
                case "private-media": Add(payload,verified,file:true);return false;
                default: Add(payload,verified);break;
            }
            return true;
        }
        // Service live traffic first, then a bounded share of pending downloads
        // and one history page. Continuous arrivals must not starve backfill.
        for(int i=0;i<8 && inbox.Reader.TryRead(out var live);i++)
            if(!Consume(live))return rows; // One attachment per commit, ahead of later history.
        for(int i=0;i<8 && historyOffers.Reader.TryRead(out var offer);i++)Consume(offer);
        if(historyPages.Reader.TryRead(out var page))
        {
            if(page.Data.Flag("flow"))_=ReturnHistoryCredit(page.Data.Text("connectionId"));
            foreach(var row in page.Data.GetProperty("texts").EnumerateArray())Add(row,page.Archive,batch:true);
        }
        return rows;
    }

    async Task Fetch(string token,bool allow,string connection)
    {
        try {await Write(new {action="media-fetch",token,allow},connection,stop.Token);}
        catch { if(!stop.IsCancellationRequested && connection==Connection && Status=="WORKING")Fail("设备附件接收中断，请重新连接。"); }
    }

    internal Task<WahaClient.Sent> Send(string expectedMe,string peer,string text,string filename,
        byte[]? attachment,bool confirm,CancellationToken token,Workspace.Quote? replyTo=null)
    {
        var connection=state.Connection;
        if(role!="assistant" || !confirm || !active || connection=="" || expectedMe!=self || !Includes(peer))
            throw new InvalidOperationException("请重新核对账号、接收范围及发送对象。");
        if(attachment!=null && !media)throw new InvalidOperationException("请先授权媒体并重新连接。");
        if(attachment==null && string.IsNullOrWhiteSpace(text))throw new InvalidOperationException("请填写回复。");
        var pending=new Pending(peer);
        string mime=attachment==null?"":WahaClient.Mime(filename);
        string kind=WahaClient.MediaKind(mime,text);
        var quote=replyTo==null?null:new {id=replyTo.Id,outgoing=replyTo.Outgoing,text=replyTo.Text};
        return Submit(pending,new {action=attachment==null?"send":"media-send",phone=peer,id=pending.Id,text,quote,
            connectionId=connection,kind,name=filename,mime,data=attachment},connection,token);
    }

    internal Task<WahaClient.Sent> SubmitControl(string expectedMe,string peer,string originalId,bool outgoing,
        string kind,string text,CancellationToken token)
    {
        var connection=Connection;
        if(role!="assistant" || !active || archiveWaiting || connection=="" || expectedMe!=self || !Includes(peer) || originalId=="")
            throw new InvalidOperationException("请重新核对账号、接收范围及发送对象。");
        var pending=new Pending(peer,text:text,originalId:originalId,control:kind,outgoing:outgoing);
        string id=pending.Id;
        object command=kind switch {
            "read"=>new {action="desktop-read",phone=peer,id,originalId,connectionId=connection},
            "react"=>new {action="desktop-react",phone=peer,id,originalId,outgoing,emoji=text,connectionId=connection},
            _=>new {action="desktop-change",phone=peer,id,originalId,text,connectionId=connection}
        };
        return Submit(pending,command,connection,token);
    }

    async Task<WahaClient.Sent> Submit(Pending pending,object command,string connection,CancellationToken token)
    {
        if(Interlocked.CompareExchange(ref sending,pending,null)!=null)
            throw new InvalidOperationException("本账号仍有待确认的发送。");
        LastSubmission=pending.Id;
        bool started=false;
        try
        {
            // A lock cancels queued sends and receipt waits. Once a line starts,
            // truncating it would corrupt the next command on this receiver's pipe.
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            using var activeSend=CancellationTokenSource.CreateLinkedTokenSource(token,deadline.Token);
            if(role=="assistant")await Write(new {action="add",phone=pending.Target,connectionId=connection},connection,activeSend.Token,deadline.Token);
            started=true;
            await Write(command,connection,activeSend.Token,deadline.Token);
            return await pending.Result.Task.WaitAsync(activeSend.Token);
        }
        catch(InvalidOperationException ex) when(ex is not ObjectDisposedException){throw;}
        catch {throw started?Unknown():new InvalidOperationException("未发送，请重新核对设备连接。");}
        finally {Interlocked.CompareExchange(ref sending,null,pending);}
    }

    void Terminate()
    {
        try { if(!child.HasExited){child.Kill();child.WaitForExit(500);} }
        catch(Exception e) when(e is InvalidOperationException or Win32Exception) { }
    }

    int disposed;
    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        active=false;
        try
        {
            Fail("设备已停止。");
            Terminate();
            child.Dispose();
        }
        // A broken child pipe must not prevent releasing this account or stop other receivers.
        catch(Exception e) when(e is IOException or InvalidOperationException or Win32Exception) { }
        finally { lease.Dispose(); }
    }
}
