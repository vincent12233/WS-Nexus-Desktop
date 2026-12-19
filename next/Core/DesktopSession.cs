using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

// One window owns one serial request stream and one non-pooled SQLCipher connection.
public sealed class DesktopSession : IDisposable
{
    public const int SchemaVersion = 13;
    const string WaitingPortraitSchema = """
        CREATE TABLE IF NOT EXISTS wa_waiting_portrait(
            id INTEGER PRIMARY KEY AUTOINCREMENT,account TEXT NOT NULL REFERENCES ws_account(code),
            peer TEXT NOT NULL,generation INTEGER NOT NULL,photo TEXT NOT NULL,UNIQUE(account,peer));
        """;
    const string ChangeSchema = """
        CREATE TABLE IF NOT EXISTS wa_change(
            pending INTEGER PRIMARY KEY REFERENCES as_pending(id) ON DELETE CASCADE,
            kind TEXT NOT NULL CHECK(kind IN ('edit','revoke')),
            changed_at INTEGER NOT NULL, preserved INTEGER NOT NULL DEFAULT 0);
        """;
    const string ReactionSchema = """
        CREATE TABLE IF NOT EXISTS wa_incoming(
            pending INTEGER PRIMARY KEY REFERENCES as_pending(id) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS wa_reaction(
            pending INTEGER NOT NULL REFERENCES as_pending(id) ON DELETE CASCADE,
            mine INTEGER NOT NULL CHECK(mine IN (0,1)), emoji TEXT NOT NULL, at INTEGER NOT NULL,
            PRIMARY KEY(pending,mine));
        """;
    internal const string UpgradeV3 = Customers.UpgradeV3 + "\n" + Assistant.UpgradeV3 + "\nPRAGMA user_version=3;";
    const string UpgradeV4 = Workspace.UpgradeV4 + "\n" + Maintenance.UpgradeV4 + "\n" + Automation.UpgradeV4 + "\nPRAGMA user_version=4;";
    const string UpgradeV5 = Maintenance.UpgradeV5 + "\nPRAGMA user_version=5;";
    const string UpgradeV6 = Workspace.DeliverySchema + "\n" + DeviceImport.SyncSchema + "\nPRAGMA user_version=6;";
    const string UpgradeV7 = SeatOnline.Schema + "\nPRAGMA user_version=7;";
    const string UpgradeV8 = Workspace.PendingDeliverySchema + "\n" + Workspace.RecentSchema + "\nPRAGMA user_version=8;";
    const string UpgradeV9 = SeatOnline.MediaSchema + "\nPRAGMA user_version=9;";
    internal static string Upgrade(long version) => version switch {
        2 => UpgradeV3 + "\n" + Upgrade(3),
        3 => UpgradeV4 + "\n" + Upgrade(4),
        4 => UpgradeV5 + "\n" + Upgrade(5),
        5 => UpgradeV6 + "\n" + Upgrade(6),
        6 => UpgradeV7 + "\n" + Upgrade(7),
        7 => UpgradeV8 + "\n" + Upgrade(8),
        8 => UpgradeV9 + "\n" + Upgrade(9),
        9 => ChangeSchema + "\nPRAGMA user_version=10;\n" + Upgrade(10),
        10 => ReactionSchema + "\nPRAGMA user_version=11;\n" + Upgrade(11),
        11 => Workspace.WaitingSchema + "\nPRAGMA user_version=12;\n" + Upgrade(12),
        12 => WaitingPortraitSchema + "\nPRAGMA user_version=13;",
        SchemaVersion => "",
        _ => throw new InvalidDataException("不支持此版本的资料库。")
    };
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly string file;
    SqliteConnection? db;
    string? token;
    readonly Maintenance.ResetAccess reset = new();
    FileStream? usage;
    readonly Maintenance.FirstRestore recovery=new();
    readonly LegacyDatabase legacy=new();
    readonly CatalogBridge catalog;
    readonly UpdateJob updates=new();
    readonly DeviceImport device;
    readonly GroupSync groups = new();
    readonly Assistant.Sweeps sweeps = new();
    readonly object serial = new();
    Timer? receiver;
    readonly Assistant.LocalModel model = new();
    bool mustLock;

    public DesktopSession() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
        "WSNexus-Next")) { }

    internal DesktopSession(string folder,Func<string,ICatalogReader>? catalogReader=null)
    {
        SQLitePCL.Batteries_V2.Init();
        device = new(serial);
        catalog = new(catalogReader);
        file = Path.Combine(folder, "workspace.db");
    }

    // The background receiver and the desktop pipe share this connection. Network
    // tasks run outside the lock. Only a completed page is committed here.
    void Pump(object? state)
    {
        if(!Monitor.TryEnter(serial)) return;
        try
        {
            if(db==null || usage==null || mustLock || receiver==null) return;
            // Yield the shared connection to interactive commands before continuing a busy round.
            int delay=device.Pump(db);
            if(delay>0)receiver.Change(delay,200);
            groups.Pump(db);
            if(token!=null)
            {
                sweeps.Pump(db);
                model.Pump(db);
            }
            if(!device.HasWork && !groups.HasWork && !sweeps.HasWork && !model.HasWork)
            {
                if(token==null) Close();
                else { receiver.Dispose(); receiver=null; }
            }
        }
        finally { Monitor.Exit(serial); }
    }

    object Device(string action,JsonElement args)
    {
        if(usage==null)throw new InvalidOperationException("设备连接仅限桌面版的加密工作区。");
        var result=action.StartsWith("groupSync.",StringComparison.Ordinal)
            ? groups.Run(db!,action,args) : device.Run(db!,action,args);
        if(device.HasWork || groups.HasWork) receiver??=new Timer(Pump,null,100,200);
        return result;
    }

    public string Dispatch(string json)
    {
        lock(serial) return DispatchSerial(json);
    }

    // Only the native host can select a browser profile. Its key is never a web RPC result.
    internal string WebProfile(string session,string account,long generation)
    {
        lock(serial)
        {
            if(db==null || token==null || token!=session || mustLock || usage==null)
                throw new InvalidOperationException("请先解锁桌面版加密工作区。");
            return WhatsAppWeb.Profile(db,account,generation)??throw WhatsAppWeb.Changed();
        }
    }

    internal IReadOnlyDictionary<string,string> WebProfiles(string session,string[] accounts)
    {
        lock(serial)
        {
            if(db==null || token==null || token!=session || mustLock || usage==null)
                throw new InvalidOperationException("请先解锁桌面版加密工作区。");
            return WhatsAppWeb.Profiles(db,accounts);
        }
    }

    // Capture the old key before a successful revoke/delete erases the binding.
    // This never authorizes opening the profile, including for a paused assistant.
    internal string? WebRemovalProfile(string session,string account)
    {
        lock(serial)
        {
            if(db==null || token==null || token!=session || mustLock || usage==null)return null;
            return WhatsAppWeb.Profile(db,account,null);
        }
    }

    string DispatchSerial(string json)
    {
        long id = 0;
        try
        {
            using var request = JsonDocument.Parse(json);
            var root = request.RootElement;
            id = root.GetProperty("id").GetInt64();
            var action = root.GetProperty("action").GetString()!;
            var key = root.TryGetProperty("session", out var value) ? value.GetString() : null;
            var result = Invoke(action, root.GetProperty("args"), key);
            return JsonSerializer.Serialize(new { id, result }, Json);
        }
        catch (Exception e)
        {
            var error = e switch {
                SqliteException { SqliteErrorCode: 26 } => "无法解锁，请检查密码和资料库。",
                SqliteException { SqliteErrorCode: 5 or 6 } => "资料库正在使用，请稍后重试。",
                SqliteException { SqliteErrorCode: 13 } => "磁盘空间不足，无法保存。",
                JsonException or KeyNotFoundException or FormatException => "请检查输入格式。",
                ArgumentException or InvalidOperationException or InvalidDataException => e.Message,
                _ => "操作未完成，请检查本机存储空间和访问权限。"
            };
            return JsonSerializer.Serialize(new { id, error }, Json);
        }
    }

    object Invoke(string action, JsonElement args, string? key)
    {
        if (db==null && action is "maintenance.resetPreview" or "maintenance.reset" or "maintenance.resetCancel")
            return reset.Run(file,action,args);
        if (action=="session.recovery" && db==null) return recovery.Run(file,args);
        if (action == "session.status") return Status();
        if (action is "session.create" or "session.unlock" or "session.demo")
        {
            bool demo = action == "session.demo";
            if (db != null)
            {
                if (token != null || action != "session.unlock")
                    throw new InvalidOperationException("请先解锁或退出当前工作区。");
                // New connection, same lease and receiver. Session-bound confirmations
                // and staged edits cannot be reused across the lock boundary.
                string password=args.GetProperty("password").GetString() ?? "";
                ValidatePassword(password);
                var fresh=Connect(file,password,false,resume:db);
                db.Dispose();
                db=fresh;
            }
            else
            {
                reset.Cancel();
                recovery.Cancel();
                db = demo ? OpenDemo(args.Flag("empty")) : OpenFile(args.GetProperty("password").GetString() ?? "", action == "session.create");
            }
            token = Guid.NewGuid().ToString("N");
            return new { session = token, demo, dataVersion=new ModuleDb(db).Id("PRAGMA data_version") };
        }
        if (db == null || token == null || token != key) throw new InvalidOperationException("工作区已锁定，请重新打开。");
        if (mustLock && action!="session.lock")
            throw new InvalidOperationException("工作区已替换或失去占用权限，请锁定后重新打开。");
        switch (action)
        {
            case "web.phrases":
                if(usage==null)throw WhatsAppWeb.Changed();
                return WhatsAppWeb.Phrases(db,args);
            case "web.checkOwner":
                if(usage==null)throw WhatsAppWeb.Changed();
                return WhatsAppWeb.CheckOwner(db,args);
            case "web.peer":
                if(usage==null)throw new InvalidOperationException("网页版客户核对仅限桌面版加密工作区。");
                return WhatsAppWeb.Peer(db,args);
            case "catalogBridge.info" or "catalogBridge.start" or "catalogBridge.poll" or "catalogBridge.stop":
                return catalog.Run(db,action,args,usage!=null);
            case "update.check" or "update.download" or "update.poll" or "update.stop":
                if(usage==null || !OperatingSystem.IsWindows() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture!=System.Runtime.InteropServices.Architecture.X64)
                    throw new InvalidOperationException("在线更新仅适用于 Windows x64 桌面版的加密工作区。");
                return updates.Run(action,args);
            case "legacy.chunk" or "legacy.inspect" or "legacy.scope" or "legacy.page" or "legacy.cancel":
            case "legacy.roster":
            case "legacy.conversations" or "legacy.chatPreview" or "legacy.chatApply":
                if(usage==null)throw new InvalidOperationException("读取旧资料库仅限桌面版加密工作区。");
                return legacy.Run(action,args,db);
            case "maintenance.restore" when usage!=null:
                legacy.Cancel();
                StopDevices();
                model.Stop();
                try
                {
                    var result=Maintenance.RestoreInSession(file,db,args,ref usage);
                    // Reject pending writes from the previous workspace before the UI locks.
                    mustLock=true;
                    return result;
                }
                finally {if (usage==null) mustLock=true;}
            case "maintenance.prepareReset":
                return reset.Prepare(db);
            case "session.lock":
                if(args.Flag("disconnect") && usage!=null && !mustLock)
                {
                    try { DeviceImport.ForgetReceivePlans(db); }
                    catch { Close(); throw; }
                }
                if (usage==null || mustLock || args.Flag("disconnect") || !(device.HasWork || groups.HasWork))
                    Close();
                else
                {
                    token=null;
                    try
                    {
                        reset.Cancel();
                        model.Stop();
                        updates.Stop();
                        sweeps.Clear();
                        legacy.Cancel();
                        catalog.Stop();
                        Maintenance.Close(db);
                        Customers.DiscardUpload(db);
                        device.Lock(db);
                        groups.Lock();
                    }
                    catch { Close(); return Status(); }
                    if (!device.HasWork && !groups.HasWork) Close();
                }
                return Status();
            case "appearance.load":
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "SELECT dark, berry FROM appearance WHERE id=1";
                    using var reader = cmd.ExecuteReader();
                    return reader.Read() ? new { dark = reader.GetBoolean(0), berry = reader.GetBoolean(1) } : new { };
                }
            case "appearance.save":
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "INSERT OR REPLACE INTO appearance VALUES(1,$dark,$berry)";
                    cmd.Parameters.AddWithValue("$dark",args.GetProperty("dark").GetBoolean());
                    cmd.Parameters.AddWithValue("$berry",args.GetProperty("berry").GetBoolean());
                    cmd.ExecuteNonQuery();
                    return new { };
                }
            case "model.inbox":
            case "model.auto":
                if(usage==null)throw new InvalidOperationException("多语言自动补档和来信助手仅限桌面版加密工作区。");
                var task=model.Run(db,action,args);
                if(model.HasWork)receiver??=new Timer(Pump,null,100,200);
                return task;
            case "assistant.sweep":
                if(usage==null) throw new InvalidOperationException("持续检查仅限桌面版加密工作区。");
                var status=sweeps.Run(db,args);
                if(sweeps.HasWork) receiver??=new Timer(Pump,null,100,200);
                return status;
            case "groups.watch":
            case "groups.save":
                var saved=Groups.Run(db,action,args);
                groups.Changed();
                return saved;
            case "workbook.export": return Workbook.Export(args);
            case "registry.spreadsheet": return Spreadsheets.Read(args);
        }
        return action.Split('.',2)[0] switch
        {
            "model" => usage==null
                ? throw new InvalidOperationException("本机模型仅限桌面版的加密工作区。")
                : model.Run(db,action,args),
            "device" or "seat" or "send" or "groupSync" => Device(action,args),
            "registry" => Registry.Run(db,action,args),
            "workspace" => Workspace.Run(db,action,args),
            "customers" => Customers.Run(db,action,args),
            "groups" => Groups.Run(db,action,args),
            "business" => Business.Run(db,action,args),
            "maintenance" => Maintenance.Run(db,action,args,code=>{
                if(code=="")groups.Stop();
                else device.StopAccount(db,code);
            }),
            "assistant" => Assistant.Run(db,action,args),
            "desk" => Desk.Run(db,action,args,sweeps.Revision+model.Revision,model.ActiveAccount),
            "analytics" => Analytics.Run(db,action,args),
            "mixed" => MixedImport.Run(db,action,args),
            "automation" => Automation.Run(db,action,args),
            _ => throw new ArgumentException("没有这项操作。")
        };
    }

    object Status() => new { exists = File.Exists(file), background = db!=null && token==null };

    internal static SqliteConnection Connect(string path, string password, bool create, DesktopSession? owner=null, SqliteConnection? resume=null)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = path, Password = password, Pooling = false, ForeignKeys = true, DefaultTimeout = 5,
            Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite
        }.ToString());
        try
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA cipher_version";
            if (cmd.ExecuteScalar() is not string { Length: > 0 })
                throw new InvalidOperationException("未加载本机加密组件，无法打开资料库。");
            cmd.CommandText = "PRAGMA temp_store=MEMORY; PRAGMA cache_size=-32768; PRAGMA user_version";
            var version = Convert.ToInt32(cmd.ExecuteScalar());
            if (resume!=null && version!=SchemaVersion)
                throw new InvalidOperationException("资料库版本已改变，请完全退出后重新打开。");
            if (version==SchemaVersion && !create)
            {
                Maintenance.ValidateInstalled(new ModuleDb(connection),resume);
                return connection;
            }
            if (create ? version!=0 : version is <1 or >=SchemaVersion)
                throw new InvalidOperationException("资料库版本不匹配，未修改原文件。");

            // V1 used ws_group as an index. V2 already has the full directory.
            var schema = version>=2 ? Upgrade(version) : string.Join("\n",
                create ? "CREATE TABLE appearance(id INTEGER PRIMARY KEY, dark INTEGER NOT NULL, berry INTEGER NOT NULL);" : """
                    ALTER TABLE ws_customer ADD COLUMN archived INTEGER NOT NULL DEFAULT 0;
                    DROP INDEX IF EXISTS ws_phone;
                    DROP INDEX IF EXISTS ws_group;
                    """,
                Workspace.Schema, Registry.Schema, Customers.Schema, Maintenance.Schema, Business.Schema,
                Groups.Schema, Assistant.Schema, Automation.Schema, Desk.Schema, Analytics.Schema, MixedImport.Schema,
                Workspace.DeliverySchema, DeviceImport.SyncSchema, SeatOnline.Schema, Workspace.PendingDeliverySchema, Workspace.RecentSchema,
                SeatOnline.MediaSchema, ChangeSchema, ReactionSchema, Workspace.WaitingSchema, WaitingPortraitSchema, $"PRAGMA user_version={SchemaVersion};");
            SqliteConnection Install()
            {
                if (!create) Maintenance.KeepOriginal(connection,path,password,version);
                using var tx=connection.BeginTransaction();
                cmd.Transaction=tx;
                cmd.CommandText=schema;
                cmd.ExecuteNonQuery();
                if (!create)
                {
                    var sql=new ModuleDb(connection,tx);
                    Maintenance.ValidateInstalled(sql);
                    sql.Exec("INSERT INTO maintenance_upgrade(previous,current,stamp) VALUES($p0,$p1,datetime('now','localtime'))",version,SchemaVersion);
                }
                tx.Commit();
                return connection;
            }
            return owner==null ? Install() : Maintenance.Exclusive(path,ref owner.usage,Install);
        }
        catch { connection.Dispose(); throw; }
    }

    internal static void ValidatePassword(string password)
    {
        if (password.Length is < 8 or > 256 || string.IsNullOrWhiteSpace(password) || password.Contains('\0'))
            throw new ArgumentException("请使用 8 到 256 个字符的密码。");
    }

    SqliteConnection OpenFile(string password, bool create)
    {
        ValidatePassword(password);
        if (create)
        {
            if (File.Exists(file)) throw new InvalidOperationException("本机已有资料库，请使用原密码解锁。");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            // Publish only a complete encrypted schema. Concurrent first starts cannot overwrite one another.
            var staging = file + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (Connect(staging, password, true)) { }
                File.Move(staging, file);
            }
            finally { File.Delete(staging); }
        }
        usage = Maintenance.Lease(file,false);
        try {return Connect(file,password,false,this);}
        catch {usage?.Dispose();usage=null;throw;}
    }

    static SqliteConnection OpenDemo(bool empty)
    {
        var connection = Connect(":memory:", "", true);
        if (empty) return connection;
        try
        {
            Workspace.Seed(connection);
            Customers.Seed(connection);
            Groups.Seed(connection);
            Business.Seed(connection);
            var row = new { device = "多开手机2", slot = "001", phone = "0960003321", role = "助理", channel = "", note = "" };
            Registry.Run(connection, "registry.save", JsonSerializer.SerializeToElement(new { row }));
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    void StopDevices()
    {
        receiver?.Dispose();
        receiver=null;
        catalog.Stop();
        updates.Stop();
        device.Stop(db);
        groups.Stop();
        sweeps.Clear();
    }

    public void Dispose()
    {
        lock(serial) Close();
    }

    void Close()
    {
        StopDevices();
        model.Stop();
        recovery.Cancel();
        legacy.Cancel();
        if(db!=null) Maintenance.Close(db);
        db?.Dispose();
        db = null;
        usage?.Dispose();
        usage=null;
        mustLock=false;
        token = null;
    }
}
