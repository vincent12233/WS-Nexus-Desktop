using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static partial class Maintenance
{
    internal const string UpgradeV4 = """
        CREATE TABLE IF NOT EXISTS maintenance_upgrade(
            previous INTEGER NOT NULL, current INTEGER PRIMARY KEY, stamp TEXT NOT NULL,
            operation TEXT NOT NULL DEFAULT '升级');
        """;
    internal const string UpgradeV5 = """
        CREATE TABLE IF NOT EXISTS wa_identity(
            account TEXT PRIMARY KEY REFERENCES maintenance_account(code),generation INTEGER NOT NULL,
            phone TEXT NOT NULL,session TEXT NOT NULL,port INTEGER NOT NULL,stamp TEXT NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS wa_phone ON wa_identity(phone);
        """;
    public const string Schema = UpgradeV4 + """


        CREATE TABLE IF NOT EXISTS maintenance_state (
            id INTEGER PRIMARY KEY CHECK(id=1), origin TEXT NOT NULL,
            minutes INTEGER NOT NULL DEFAULT 0, copies INTEGER NOT NULL DEFAULT 5,
            last INTEGER NOT NULL DEFAULT 0);
        INSERT OR IGNORE INTO maintenance_state(id,origin) VALUES(1,lower(hex(randomblob(16))));
        CREATE TABLE IF NOT EXISTS maintenance_local(
            id INTEGER PRIMARY KEY CHECK(id=1), folder TEXT NOT NULL DEFAULT '',
            owner BLOB NOT NULL, salt BLOB, verifier BLOB,
            initial_version INTEGER NOT NULL, installed TEXT NOT NULL);
        INSERT OR IGNORE INTO maintenance_local(id,owner,initial_version,installed)
            SELECT 1,randomblob(32),user_version,datetime('now','localtime') FROM pragma_user_version;
        CREATE TABLE IF NOT EXISTS maintenance_account (
            code TEXT PRIMARY KEY REFERENCES ws_account(code),
            role TEXT NOT NULL CHECK(role IN ('assistant','monitor','support','vip','third')),
            enabled INTEGER NOT NULL, scope TEXT NOT NULL CHECK(scope IN ('all','none')),
            binding TEXT NOT NULL, nickname TEXT NOT NULL DEFAULT '', generation INTEGER NOT NULL, transport TEXT NOT NULL,
            revision INTEGER NOT NULL, stamp TEXT NOT NULL,
            CHECK ((code='')=(role='monitor')));
        CREATE TABLE IF NOT EXISTS maintenance_log (
            activity INTEGER PRIMARY KEY REFERENCES ws_activity(id), code TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS maintenance_cleared (
            message INTEGER PRIMARY KEY REFERENCES ws_message(id), stamp TEXT NOT NULL);
        """ + "\n" + UpgradeV5;

    // An in-memory demo never creates a workspace folder, backup file or transfer package.
    private sealed class Session
    {
        public readonly Dictionary<string,SqliteConnection> Snapshots = [];
        public string? Preview;
        public readonly CancellationTokenSource Closed=new();
        public (string Ticket, Task<object> Work)? Verification;
    }
    private static readonly ConditionalWeakTable<SqliteConnection,Session> Sessions = new();
    public static void Close(SqliteConnection db)
    {
        if (!Sessions.TryGetValue(db,out var state)) return;
        state.Closed.Cancel();
        state.Closed.Dispose();
        foreach (var snapshot in state.Snapshots.Values) snapshot.Dispose();
        Sessions.Remove(db);
    }

    private static string Stamp => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
    private static string Origin(ModuleDb sql)
    {
        if (sql.Scalar("SELECT origin FROM maintenance_state WHERE id=1") is not string value ||
            value.Length!=32 || !value.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("工作区编号无效，无法访问备份。");
        return value;
    }
    private static bool Memory(SqliteConnection db) => db.DataSource is "" or ":memory:";
    private static string Key(SqliteConnection db) => new SqliteConnectionStringBuilder(db.ConnectionString).Password;
    private static string Folder(ModuleDb sql) => (string)sql.Scalar("SELECT folder FROM maintenance_local WHERE id=1")!;
    private static string ValidateFolder(string value)
    {
        if (!Path.IsPathFullyQualified(value) || value.StartsWith("//") || value.StartsWith(@"\\"))
            throw new ArgumentException("请指定已有的本机目录完整路径。");
        var folder=new DirectoryInfo(value);
        if (folder.Parent==null || !folder.Exists || (OperatingSystem.IsWindows() &&
            new DriveInfo(folder.Root.FullName).DriveType is DriveType.Network or DriveType.Unknown))
            throw new InvalidOperationException("备份目录不可用，请核对本机目录和权限。");
        for (var part=folder;part!=null;part=part.Parent)
            if (part.Attributes.HasFlag(FileAttributes.ReparsePoint) || part.LinkTarget!=null)
                throw new InvalidOperationException("备份目录不能使用符号链接或重解析点。");
        return Path.TrimEndingDirectorySeparator(folder.FullName);
    }
    private static string DirectoryPath(SqliteConnection db,string folder)
    {
        string root=folder=="" ? Path.GetDirectoryName(db.DataSource)! : ValidateFolder(folder);
        var dir=new DirectoryInfo(Path.Combine(root,folder==""?"snapshots":"WSNexus-snapshots",Origin(new ModuleDb(db))));
        foreach (var part in new[]{dir.Parent!,dir})
            if (part.LinkTarget!=null || part.Exists && part.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("备份目录不能使用链接。");
        return dir.FullName;
    }
    // A signed filename binds each copy to its exact kind, digest, location and local workspace.
    // The signing key is never accepted from, or exported with, a portable backup.
    private sealed record Ownership(byte[] Key,string Origin,string Folder)
    {
        public string Mark(string name) => Convert.ToHexString(HMACSHA256.HashData(Key,
            JsonSerializer.SerializeToUtf8Bytes(new[]{Origin,Folder,name})).AsSpan(0,12));
    }
    private static Ownership Owner(SqliteConnection db,string folder)
    {
        var sql=new ModuleDb(db);
        return new((byte[])sql.Scalar("SELECT owner FROM maintenance_local WHERE id=1")!,Origin(sql),folder);
    }
    static bool HasSidecar(string path)=>File.Exists(path+"-wal") || File.Exists(path+"-shm") || File.Exists(path+"-journal");
    private static string HashFile(string path)
    {
        using var stream = File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    private static string Token(params object[] values) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));
    private static string Revision(ModuleDb sql) =>
        Token(Origin(sql),sql.Id("SELECT total_changes()"),sql.Id("PRAGMA data_version"));

    public static long Generation(ModuleDb sql,string code) =>
        sql.Id("SELECT generation FROM maintenance_account WHERE code=$p0",code);
    // A missing maintenance row grants legacy local access. Keep retired codes reserved,
    // with no usable transport, even when there are no conversations referencing them.
    internal static bool IsDeleted(ModuleDb sql,string code) =>
        sql.Id("SELECT 1 FROM maintenance_account WHERE code=$p0 AND transport='deleted'",code)==1;
    // Only exclusion checks equate the two spellings. Never use this to join customers.
    internal static string ExclusionKeys(string column)=>$"(ltrim({column},'+'),'+'||ltrim({column},'+'))";
    internal const string ExcludedCustomer="EXISTS(SELECT 1 FROM crm_excluded WHERE phone IN (ltrim(c.phone,'+'),'+'||ltrim(c.phone,'+')))";

    public static bool IsExcluded(ModuleDb sql,string phone) =>
        phone.Length > 0 && sql.Id("SELECT 1 FROM crm_excluded WHERE phone IN ($p0,'+'||$p0) LIMIT 1",Registry.PhoneKey(phone).TrimStart('+'))==1;
    public static void RequireAssistant(SqliteConnection db,SqliteTransaction tx,string code)
    {
        if (code.Length == 0 || new ModuleDb(db,tx).Id("SELECT count(*) FROM maintenance_account WHERE code=$p0 AND (role<>'assistant' OR enabled=0)",code) > 0)
            throw new InvalidOperationException("请使用已启用的普通助理账号。");
    }
    public static void RequireReceiver(ModuleDb sql,string code,string role,string phone="")
    {
        if (role is not ("assistant" or "monitor" or "support" or "vip" or "third") || (role=="monitor") != (code==""))
            throw new InvalidOperationException("接收账号用途不匹配。");
        if (IsExcluded(sql,phone)) throw new InvalidOperationException("号码已被全局排除。");
        var account = sql.Rows("SELECT role,enabled,scope,binding FROM maintenance_account WHERE code=$p0",
            r => new { role=r.GetString(0),enabled=r.GetBoolean(1),scope=r.GetString(2),binding=r.GetString(3) },code).SingleOrDefault();
        if (account == null)
        {
            if (role is "vip" or "support" or "third") throw new InvalidOperationException("请先绑定对应的独立账号。");
            sql.Exec("INSERT OR IGNORE INTO ws_account(code) VALUES($p0)",code);
            return;
        }
        if (account.role != role || !account.enabled || account.scope != "all" || account.binding.Length == 0)
            throw new InvalidOperationException("账号用途不匹配、已停用、已撤权或未授权当前接收范围。");
    }

    private sealed record DeletedAccount(string Code,long Generation,long PairingGeneration);

    public static object Run(SqliteConnection db,string action,JsonElement args)=>Run(db,action,args,null);

    internal static object Run(SqliteConnection db,string action,JsonElement args,Action<string>? disconnect)
    {
        var state = Sessions.GetValue(db,_=>new Session());
        var view = new ModuleDb(db);
        switch (action)
        {
            case "maintenance.backups": return Backups(db,state);
            case "maintenance.backup": return new {id=CreateBackup(db,state,"manual")};
            case "maintenance.verifyBackup": return VerifyBackup(db,state,args);
            case "maintenance.tick": return Tick(db,state);
            case "maintenance.preview": return Restore(db,state,args,false);
            case "maintenance.restore":
                // Direct calls outside a desktop session have no shared lease to upgrade.
                using (var lease=Memory(db)?null:Lease(db.DataSource,true))
                    return Restore(db,state,args,true);
            case "maintenance.export": return Transfer(db,args);
            case "maintenance.health": return Health(view);
            case "maintenance.upgradeReport": return UpgradeReport(db,view);
            case "maintenance.importReport": return ImportReport(view);
            case "maintenance.links": return Links(view,args);
            case "maintenance.logs":
                using (var read=db.BeginTransaction(deferred:true)) return Logs(new ModuleDb(db,read),args);
            case "maintenance.accounts": return Accounts(view,args.Flag("includeDeleted"));
            case "maintenance.excluded": return Excluded(view,args);
        }
        using var tx=db.BeginTransaction();
        var sql=new ModuleDb(db,tx);
        object result=action switch
        {
            "maintenance.schedule" => Schedule(sql,args),
            "maintenance.directory" => ChangeDirectory(db,sql,args),
            "maintenance.password" => ChangePassword(db,sql,args),
            "maintenance.account" => Account(sql,args),
            "maintenance.exclude" => Exclude(sql,args),
            "maintenance.retention" => Retention(sql,args,false),
            "maintenance.clear" => Retention(sql,args,true),
            _ => throw new ArgumentException("不支持的数据维护操作。")
        };
        tx.Commit();
        if (result is DeletedAccount deleted)
        {
            // A failed transaction must never disconnect a working account or erase
            // its key. After commit the retired generation cannot receive or send.
            bool pairingCleared=true;
            try
            {
                disconnect?.Invoke(deleted.Code);
                if (!Memory(db) && deleted.PairingGeneration>0)
                {
                    using var lease=DeviceImport.Claim(db.DataSource,"account/"+deleted.Code);
                    DirectClient.Forget(db,deleted.Code,deleted.PairingGeneration);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or SqliteException)
            {
                // Another process may still own the device. Its authorization is
                // already invalid, but the operator needs to know cleanup failed.
                pairingCleared=false;
            }
            return new {code=deleted.Code,generation=deleted.Generation,pairingCleared};
        }
        return result;
    }

    private static object Accounts(ModuleDb sql,bool includeDeleted) => new
    {
        rows=sql.Rows("""
            SELECT a.code,coalesce(m.role,iif(a.code='','monitor','assistant')),
                coalesce(m.enabled,1),coalesce(m.scope,'all'),coalesce(m.binding,''),coalesce(m.generation,0),
                coalesce(m.transport,'device'),coalesce(m.revision,0),coalesce(m.stamp,''),
                (SELECT count(*) FROM ws_thread WHERE account=a.code) +
                (SELECT count(*) FROM as_room WHERE account=a.code),a.gap_minutes,coalesce(m.nickname,''),
                coalesce(substr(w.phone,-4),''),coalesce(w.stamp,'')
            FROM ws_account a LEFT JOIN maintenance_account m ON m.code=a.code
            LEFT JOIN wa_identity w ON w.account=m.code AND w.generation=m.generation
            WHERE $p0 OR m.transport IS NOT 'deleted'
            ORDER BY a.code
            """,r=>new { code=r.GetString(0),role=r.GetString(1),enabled=r.GetBoolean(2),scope=r.GetString(3),
                binding=r.GetString(4),generation=r.GetInt64(5),transport=r.GetString(6),revision=r.GetInt64(7),
                stamp=r.GetString(8),threads=r.GetInt64(9),gap=r.GetInt64(10),nickname=r.GetString(11),
                phoneTail=r.GetString(12),identifiedAt=r.GetString(13),deleted=r.GetString(6)=="deleted" },includeDeleted)
    };

    private static object Account(ModuleDb sql,JsonElement args)
    {
        var code=args.Text("code",30);
        var role=args.Text("role",20);
        var operation=args.Text("operation",20);
        if (role is not ("assistant" or "support" or "vip" or "third" or "monitor") || (role=="monitor") != (code==""))
            throw new ArgumentException("普通助理、客服、三方和 VIP 群聊需使用不同的非空账号编号，监控号为独立固定席位。");
        var existing=sql.Rows("SELECT role,enabled,scope,binding,generation,transport,revision,nickname FROM maintenance_account WHERE code=$p0",
            r=>new { role=r.GetString(0),enabled=r.GetBoolean(1),scope=r.GetString(2),binding=r.GetString(3),
                generation=r.GetInt64(4),transport=r.GetString(5),revision=r.GetInt64(6),nickname=r.GetString(7) },code).SingleOrDefault();
        bool known=sql.Id("SELECT count(*) FROM ws_account WHERE code=$p0",code)!=0;
        bool deleted=existing?.transport=="deleted";
        if (deleted && operation=="bind" && code!="")
            throw new InvalidOperationException("已删除的账号编号不能复用，请使用新编号。");
        if (existing != null ? existing.role!=role : known && role is "vip" or "support" or "third")
            throw new InvalidOperationException("已有账号不能更改用途，请使用新的账号编号。");
        var revision=existing?.revision??0;
        // The fixed monitor seat can be registered again from a fresh form. Never
        // reset its stored counters or allow a stale form to act on the new seat.
        var expected=args.Int("revision",operation=="delete" || deleted ? -1 : 0);
        if (deleted ? operation!="bind" || role!="monitor" || expected!=0
                    : revision!=expected || !known && operation!="bind")
            throw new InvalidOperationException("账号已变化，请刷新后核对。");
        bool enabled=existing?.enabled??true;
        var binding=existing?.binding??(code==""?"监控号":code);
        var nickname=existing?.nickname??"";
        var generation=existing?.generation??0;
        var transport=existing?.transport??"device";
        var scope=existing?.scope??"all";
        string verb;
        switch(operation)
        {
            case "bind":
                if (existing?.binding.Length>0) throw new InvalidOperationException("旧绑定仍有效，请先撤权。");
                binding=args.Text("binding",60);
                nickname=args.Text("nickname",40);
                if (binding.Length==0 || sql.Id("SELECT count(*) FROM maintenance_account WHERE binding=$p0",binding)!=0)
                    throw new ArgumentException("请选择独立且未使用的绑定名称。");
                if (known && existing!=null && role!="monitor") throw new InvalidOperationException("撤权后的账号仅保留历史，请使用新编号。");
                if (known && role=="assistant" && !args.Flag("confirm"))
                    throw new InvalidOperationException("此编号已有本机记录。请从原助理的「登记绑定」确认历史归属，换号请使用新编号。");
                transport=args.Text("transport",16,"device");
                if (transport!="device" && !(role is ("assistant" or "monitor" or "support" or "vip") && transport=="waha"))
                    throw new ArgumentException("该账号不支持所选接入方式。");
                generation++;
                enabled=true;
                scope=args.Text("scope",10,"none");
                verb="登记本机绑定";
                break;
            case "rename":
                nickname=args.Text("nickname",40);
                if (existing?.binding.Length==0) throw new InvalidOperationException("该绑定已撤权。");
                verb="更改显示名";
                break;
            case "pause": enabled=false;verb="停用账号";break;
            case "resume":
                if (existing?.binding.Length==0) throw new InvalidOperationException("该绑定已撤权。");
                enabled=true;verb="重新启用";break;
            case "reconnect":
                RequireReceiver(sql,code,role);
                verb="复核本机接收配置（未联网）";break;
            case "scope":
                if (existing?.binding.Length==0) throw new InvalidOperationException("该绑定已撤权。");
                scope=args.Text("scope",10);verb="变更接收范围";break;
            case "revoke":
            case "delete":
                if (operation=="delete")
                {
                    if (!args.Flag("confirm") || !args.TryGetProperty("code",out var target) ||
                        target.ValueKind!=JsonValueKind.String || target.GetString()!=code)
                        throw new InvalidOperationException("请确认删除账号。");
                    sql.Exec("""
                        UPDATE ws_account SET gap_minutes=0,gap_start='',gap_end='' WHERE code=$p0;
                        DELETE FROM as_auth WHERE account=$p0;
                        DELETE FROM wa_fill_source WHERE pending IN (SELECT id FROM as_pending WHERE account=$p0);
                        UPDATE seat_link SET edge='',full_at=0 WHERE account=$p0;
                        """,code);
                    transport="deleted";
                    nickname="";
                    verb="删除账号";
                }
                else
                {
                    if (!args.Flag("confirm") || existing?.binding.Length==0) throw new InvalidOperationException("请确认撤销当前绑定。");
                    verb="撤销账号授权";
                }
                sql.Exec("DELETE FROM wa_identity WHERE account=$p0; DELETE FROM wa_sync WHERE account=$p0; DELETE FROM auto_feed WHERE account=$p0; DELETE FROM auto_file WHERE account=$p0",code);
                scope="none";enabled=false;binding="";generation++;break;
            default: throw new ArgumentException("无效的账号操作。");
        }
        if (scope is not ("all" or "none")) throw new ArgumentException("接收范围无效。");
        sql.Exec("INSERT OR IGNORE INTO ws_account(code) VALUES($p0)",code);
        sql.Exec("""
            INSERT INTO maintenance_account(code,role,enabled,scope,binding,generation,transport,revision,stamp,nickname)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9)
            ON CONFLICT(code) DO UPDATE SET enabled=excluded.enabled,scope=excluded.scope,
                binding=excluded.binding,nickname=excluded.nickname,generation=excluded.generation,transport=excluded.transport,
                revision=excluded.revision,stamp=excluded.stamp
            """,code,role,enabled,scope,binding,generation,transport,revision+1,Stamp,nickname);
        // A pending portrait is scoped to the device generation that supplied it.
        if(operation is "bind" or "revoke" or "delete")
            sql.Exec("DELETE FROM wa_waiting_portrait WHERE account=$p0",code);
        // The first binding of a local assistant explicitly confirms ownership of its history.
        if(operation=="bind" && known && role=="assistant")
            sql.Exec("UPDATE wa_waiting_draft SET generation=$p1 WHERE account=$p0 AND generation=0",code,generation);
        if (!enabled || scope=="none" || operation=="bind" && known) StopReceiving(sql,code);
        else if (role=="assistant" && operation is "resume" or "scope") Assistant.Relink(sql,code);
        Log(sql,code,verb,$"{(code==""?"监控号":code)} · 第 {generation} 代 · {(enabled && scope=="all"?"接收开放":"停止接收")}");
        // Revocation already advanced the counter. In that case only the preceding
        // generation could have owned this binding's local sealed credentials.
        if (operation=="delete") return new DeletedAccount(code,generation,generation-(existing?.binding==""?2:1));
        return new {code,generation};
    }
    private static void Log(ModuleDb sql,string code,string verb,string detail)
    {
        sql.Log(verb,detail);
        sql.Exec("INSERT INTO maintenance_log(activity,code) VALUES(last_insert_rowid(),$p0)",code);
    }
    private static object Excluded(ModuleDb sql,JsonElement args) => new
    {
        rows=sql.Rows("SELECT phone,reason,stamp FROM crm_excluded WHERE instr(phone,$p0)>0 ORDER BY stamp DESC,phone LIMIT 50 OFFSET $p1",
            r=>new{phone=r.GetString(0),reason=r.GetString(1),stamp=r.GetString(2)},args.Text("search"),Math.Max(0,args.Int("offset"))),
        total=sql.Id("SELECT count(*) FROM crm_excluded WHERE instr(phone,$p0)>0",args.Text("search"))
    };
    private static object Exclude(ModuleDb sql,JsonElement args)
    {
        string phone=Registry.PhoneKey(args.Text("phone",36)),reason=args.Text("reason",120);
        if (Registry.PhoneError(phone)!="") throw new ArgumentException("请输入有效的完整号码。");
        bool remove=args.Flag("remove");
        int count=remove?sql.Exec("DELETE FROM crm_excluded WHERE phone=$p0",phone):
            sql.Exec("INSERT OR IGNORE INTO crm_excluded(phone,reason) VALUES($p0,$p1)",phone,reason);
        if (count!=1) throw new InvalidOperationException("排除范围已变化或记录重复，请刷新。");
        if(remove)
        {
            Assistant.LinkPending(sql,phone);
            Assistant.LinkPending(sql,phone.StartsWith('+')?phone[1..]:"+"+phone);
        }
        sql.Log(remove?"解除全局排除":"新增全局排除","号码尾号 "+phone[^4..]);
        return new {count};
    }

    private sealed record Snapshot(string Id,string Stamp,string Kind,string Digest,long Size);
    private static List<Snapshot> List(SqliteConnection db,Session state,string folder)
    {
        var files = new List<Snapshot>();
        bool memory = Memory(db);
        string path=memory?"":DirectoryPath(db,folder);
        if (!memory && !Directory.Exists(path)) return files;
        var owner=memory?null:Owner(db,folder);
        IEnumerable<string> names = memory ? state.Snapshots.Keys :
            Directory.EnumerateFiles(path,"*.wsbackup").Select(p=>Path.GetFileNameWithoutExtension(p));
        foreach (string name in names.OrderDescending(StringComparer.Ordinal))
        {
            var parts=name.Split('-');
            if (parts.Length!=(memory?3:4) || !memory && owner!.Mark(name[..name.LastIndexOf('-')])!=parts[3]
                || parts[1] is not ("manual" or "auto" or "before" or "reset") ||
                parts[2].Length!=64 || !parts[2].All(char.IsAsciiHexDigit) ||
                !DateTime.TryParseExact(parts[0],"yyyyMMddHHmmssfff",CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,out var time)) continue;
            var file=memory?null:new FileInfo(Path.Combine(path,name+".wsbackup"));
            if (file!=null && (!file.Exists || file.LinkTarget!=null || file.Attributes.HasFlag(FileAttributes.ReparsePoint))) continue;
            files.Add(new Snapshot(name,time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),parts[1],parts[2],file?.Length??0));
        }
        return files;
    }
    private static object Backups(SqliteConnection db,Session state)
    {
        var sql=new ModuleDb(db);
        var folder=Folder(sql);
        List<Snapshot> rows=[];
        bool unavailable=false;
        try {rows=List(db,state,folder);}
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            unavailable=true;
        }
        var policy=sql.Rows("SELECT minutes,copies,last FROM maintenance_state WHERE id=1",
            r=>new {minutes=r.GetInt32(0),copies=r.GetInt32(1),last=r.GetInt64(2)}).Single();
        return new {memory=Memory(db),origin=Origin(sql),rows,folder,unavailable,
            directory=Memory(db)||unavailable?"":DirectoryPath(db,folder),
            protectedReset=sql.Id("SELECT verifier IS NOT NULL FROM maintenance_local WHERE id=1")==1,
            policy.minutes,policy.copies,policy.last};
    }
    private static SqliteConnection Open(string path,string key,bool readOnly=false,bool create=true)
    {
        if (path!=":memory:" && key.Length==0) throw new InvalidOperationException("无法使用未加密的备份。");
        var copy=new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource=path,Password=key,Pooling=false,ForeignKeys=true,
            Mode=readOnly ? SqliteOpenMode.ReadOnly : create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite
        }.ToString());
        try
        {
            copy.Open();
            var sql=new ModuleDb(copy);
            sql.Exec("PRAGMA temp_store=MEMORY;");
            if (sql.Scalar("PRAGMA cipher_version") is not string {Length:>0})
                throw new InvalidOperationException("缺少加密支持。");
            return copy;
        }
        catch {copy.Dispose();throw;}
    }
    private static bool Valid(ModuleDb sql) =>
        Equals(sql.Scalar("PRAGMA integrity_check(1)"),"ok") && sql.Scalar("PRAGMA foreign_key_check")==null;
    private static void Copy(SqliteConnection db,SqliteConnection target)
    {
        db.BackupDatabase(target);
        if (!Valid(new ModuleDb(target))) throw new InvalidDataException("备份完整性校验未通过。");
    }
    internal static void KeepOriginal(SqliteConnection db,string file,string password,int version)
    {
        if (version is <1 or >=DesktopSession.SchemaVersion) throw new InvalidDataException("不支持此版本的原库备份。");
        string path=file+".v"+version+"-"+Guid.NewGuid().ToString("N")+".db";
        string stage=path+".part";
        bool created=false;
        try
        {
            using (File.Open(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None)) created=true;
            var source=new ModuleDb(db);
            long revision=source.Id("PRAGMA data_version");
            if (source.Id("PRAGMA user_version")!=version) throw new InvalidDataException("旧库版本已变化。");
            using (var target=Open(stage,password,create:false)) Copy(db,target);
            using (var copy=Open(stage,password,true))
            {
                var saved=new ModuleDb(copy);
                if (saved.Id("PRAGMA user_version")!=version || !Valid(saved) ||
                    !SchemaOf(source).SequenceEqual(SchemaOf(saved)) || source.Id("PRAGMA data_version")!=revision)
                    throw new InvalidDataException("旧库已变化或副本校验失败。");
            }
            File.Move(stage,path);
        }
        catch (Exception error)
        {
            if (created) File.Delete(stage);
            throw new InvalidOperationException($"无法在原目录保存并验证 v{version} 升级前加密副本。请检查空间、权限和其他窗口。",error);
        }
    }

    private static void PrepareForTransfer(SqliteConnection dest,long sourceVersion=0)
    {
        var sql=new ModuleDb(dest);
        sql.Exec("PRAGMA secure_delete=ON");
        using (var tx=dest.BeginTransaction())
        {
            var local=new ModuleDb(dest,tx);
            local.Exec("""
                UPDATE maintenance_local SET owner=randomblob(32),folder='',salt=NULL,verifier=NULL;
                UPDATE maintenance_state SET minutes=0,copies=5,last=0;
                DELETE FROM maintenance_upgrade;
                """);
            if (sourceVersion>0)
            {
                if (sourceVersion>=8) local.Exec(Workspace.RebuildRecency);
                local.Log("从备份创建资料库","来源 "+Origin(local));
                local.Exec("""
                    UPDATE maintenance_state SET origin=lower(hex(randomblob(16)));
                    UPDATE maintenance_local SET installed=datetime('now','localtime'),initial_version=$p0;
                    INSERT INTO maintenance_upgrade(previous,current,stamp,operation)
                    SELECT $p0,$p1,installed,'从备份创建' FROM maintenance_local WHERE id=1;
                    """,sourceVersion,DesktopSession.SchemaVersion);
            }
            DisableAccess(local,true);
            tx.Commit();
        }
        // Remove free pages formerly used by local settings.
        sql.Exec("VACUUM");
    }

    private static string WriteCopy(SqliteConnection db,string path,string key,bool portable=false)
    {
        using (var dest=Open(path,key))
        {
            Copy(db,dest);
            if (portable) PrepareForTransfer(dest);
        }
        using var verified=Open(path,key,true);
        if (!Valid(new ModuleDb(verified)) || Origin(new ModuleDb(db))!=Origin(new ModuleDb(verified)))
            throw new InvalidDataException("备份来源或完整性校验失败。");
        return HashFile(path);
    }
    private static string CreateBackup(SqliteConnection db,Session state,string kind)
    {
        string prefix=DateTime.UtcNow.ToString("yyyyMMddHHmmssfff",CultureInfo.InvariantCulture)+"-"+kind+"-";
        string id;
        if (Memory(db))
        {
            var copy=Open(":memory:","");
            try
            {
                Copy(db,copy);
                id=prefix+Token(Guid.NewGuid());
                state.Snapshots.Add(id,copy);
            }
            catch {copy.Dispose();throw;}
        }
        else
        {
            var folder=Folder(new ModuleDb(db));
            var dir=Directory.CreateDirectory(DirectoryPath(db,folder));
            if (dir.LinkTarget!=null || dir.Parent?.LinkTarget!=null) throw new InvalidOperationException("请使用本地备份目录。");
            string stage=Path.Combine(dir.FullName,Guid.NewGuid().ToString("N")+".part");
            try
            {
                string name=prefix+WriteCopy(db,stage,Key(db));
                id=name+"-"+Owner(db,folder).Mark(name);
                File.Move(stage,Path.Combine(dir.FullName,id+".wsbackup"));
            }
            finally {File.Delete(stage);}
        }
        if (kind is "manual" or "auto") new ModuleDb(db).Log(kind=="manual"?"手动快照":"自动快照","已校验 · "+id[..17]);
        return id;
    }
    private static object Schedule(ModuleDb sql,JsonElement args)
    {
        int minutes=args.Int("minutes"), copies=args.Int("copies");
        if (minutes is not (0 or 15 or 60 or 360 or 1440) || copies is <1 or >30)
            throw new ArgumentException("请检查备份间隔和保留份数。");
        sql.Exec("UPDATE maintenance_state SET minutes=$p0,copies=$p1 WHERE id=1",minutes,copies);
        sql.Log("自动备份设置",minutes==0?"已关闭":$"每 {minutes} 分钟 · 保留 {copies} 份");
        return new {minutes,copies};
    }
    // A separate per-workspace handle coordinates automatic rotation without holding
    // a SQLite write transaction while copying the database. Leave the file in place:
    // closing the handle (including process exit) releases the lock.
    private static FileStream? RotationLease(string file)
    {
        try
        {
            return File.Open(file+".rotation",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        }
        catch (IOException error) when (OperatingSystem.IsWindows()
            ? (error.HResult & 0xffff) is 32 or 33
            : error.HResult is 11 or 35) // EWOULDBLOCK on Linux / macOS
        {
            return null;
        }
    }
    private static object Tick(SqliteConnection db,Session state)
    {
        var sql=new ModuleDb(db);
        var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        const string due=" FROM maintenance_state WHERE id=1 AND minutes>0 AND last+minutes*60<=$p0";
        if (sql.Id("SELECT count(*)"+due,now)==0) return new {created=false};
        bool memory=Memory(db);
        using var lease=memory?null:RotationLease(db.DataSource);
        if (!memory && lease==null) return new {created=false,busy=true};
        // A different window may have completed the same interval before we acquired the lease.
        var policy=sql.Rows("SELECT minutes,copies,last,(SELECT folder FROM maintenance_local WHERE id=1)"+due,
            r=>new {minutes=r.GetInt32(0),copies=r.GetInt32(1),last=r.GetInt64(2),folder=r.GetString(3)},now).SingleOrDefault();
        if (policy==null) return new {created=false};
        int keep=policy.copies;
        string folder=policy.folder;
        string id=CreateBackup(db,state,"auto");
        if (Folder(sql)!=folder) return new {created=true,id};
        var auto=List(db,state,folder).Where(s=>s.Kind=="auto").ToList();
        var created=auto.SingleOrDefault(s=>s.Id==id)??throw new InvalidDataException("新快照不可用，已保留原有副本。");
        string PathOf(Snapshot s)=>Path.Combine(DirectoryPath(db,folder),s.Id+".wsbackup");
        using var latest=memory?null:File.Open(PathOf(created),FileMode.Open,FileAccess.Read,FileShare.Read);
        if (latest!=null && (HasSidecar(latest.Name) || Convert.ToHexString(SHA256.HashData(latest))!=created.Digest))
            throw new InvalidDataException("新快照校验未通过，已保留原有副本。");
        // If another window changed the policy or destination, keep both old and new copies.
        const string same=" WHERE id=1 AND minutes=$p1 AND copies=$p2 AND (SELECT folder FROM maintenance_local WHERE id=1)=$p3";
        if (sql.Exec("UPDATE maintenance_state SET last=$p0"+same+" AND last=$p4",
            now,policy.minutes,keep,folder,policy.last)!=1) return new {created=true,id};
        if (keep is >=1 and <=30 && auto.Count>keep)
        {
            if (memory)
                foreach (var old in auto.Where(s=>s.Id!=id).Skip(keep-1))
                {
                    state.Snapshots[old.Id].Dispose();
                    state.Snapshots.Remove(old.Id);
                }
            else
            {
                var valid=new List<Snapshot>();
                foreach (var entry in auto.Where(s=>s.Id!=id))
                {
                    string path=PathOf(entry);
                    if (File.Exists(path) && !HasSidecar(path) && HashFile(path)==entry.Digest) valid.Add(entry);
                }
                foreach (var old in valid.Skip(keep-1))
                {
                    if (sql.Id("SELECT count(*) FROM maintenance_state"+same+" AND last=$p0",
                        now,policy.minutes,keep,folder)!=1 || !File.Exists(latest!.Name)) break;
                    string path=PathOf(old);
                    var file=new FileInfo(path);
                    if (!file.Exists || file.LinkTarget!=null || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || HasSidecar(path)) continue;
                    using var locked=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete);
                    if (Convert.ToHexString(SHA256.HashData(locked))==old.Digest) File.Delete(path);
                }
            }
        }
        return new {created=true,id};
    }

    // The transfer envelope contains only an independently encrypted database. Its digest travels separately.
    private const int MaxTransferBytes=32*1024*1024;
    private static string TransferKey(JsonElement args)
    {
        var password=args.GetProperty("password").GetString();
        if (string.IsNullOrWhiteSpace(password) || password.Length is <8 or >256 || password.Contains('\0'))
            throw new ArgumentException("换机口令需包含 8 到 256 个字符。");
        return password;
    }
    private static object Transfer(SqliteConnection db,JsonElement args)
    {
        if (Memory(db)) throw new InvalidOperationException("体验工作区不导出换机包。");
        var stage=Path.Combine(Path.GetDirectoryName(db.DataSource)!,Guid.NewGuid().ToString("N")+".part");
        try
        {
            var digest=WriteCopy(db,stage,TransferKey(args),true);
            if (new FileInfo(stage).Length>MaxTransferBytes) throw new InvalidOperationException("换机包超过 32 MB，请使用本机快照。");
            var data=Convert.ToBase64String(File.ReadAllBytes(stage));
            new ModuleDb(db).Log("生成加密换机包","SHA-256 · "+digest);
            return new {data,digest};
        }
        finally {File.Delete(stage);}
    }
    private static FileStream OpenCopy(string path)
    {
        var file=new FileInfo(path);
        if (!file.Exists || file.LinkTarget!=null || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("副本已变化，请刷新列表后重试。");
        // A sidecar can override pages without changing the signed digest of the main file.
        if (HasSidecar(path))
            throw new InvalidDataException("快照存在附加日志，无法确认内容。请选择其他完整快照。");
        return File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
    }
    private static T WithSource<T>(SqliteConnection db,Session state,JsonElement args,Func<SqliteConnection,string,bool,T> check)
    {
        var id=args.Text("id",120);
        if (id!="")
        {
            var folder=Folder(new ModuleDb(db));
            var item=List(db,state,folder).SingleOrDefault(x=>x.Id==id)??throw new InvalidOperationException("快照不存在，请重新选择。");
            if (Memory(db)) return check(state.Snapshots[id],item.Digest,false);
            var path=Path.Combine(DirectoryPath(db,folder),item.Id+".wsbackup");
            using var locked=OpenCopy(path);
            if (Convert.ToHexString(SHA256.HashData(locked))!=item.Digest) throw new InvalidDataException("备份摘要不一致，未修改工作区。");
            using var source=Open(path,Key(db),true);
            return check(source,item.Digest,false);
        }
        if (Memory(db)) throw new InvalidOperationException("体验工作区不能恢复换机包。");
        string digest=args.Text("digest",64).ToUpperInvariant();
        var data=args.GetProperty("data").GetString()??"";
        if (data.Length>MaxTransferBytes*4/3+4 || data.Length<64) throw new ArgumentException("换机包无效或超过 32 MB。");
        var bytes=Convert.FromBase64String(data);
        if (bytes.Length>MaxTransferBytes || Convert.ToHexString(SHA256.HashData(bytes))!=digest)
            throw new InvalidDataException("请从原设备独立核对 SHA-256，摘要不匹配。");
        if (bytes.Length<512 || bytes.Length%512!=0 || bytes.AsSpan().StartsWith("SQLite format 3"u8))
            throw new InvalidDataException("换机包不是受支持的加密资料库。");
        var stage=Path.Combine(Path.GetDirectoryName(db.DataSource)!,Guid.NewGuid().ToString("N")+".part");
        try
        {
            using (var stream=File.Open(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None)) stream.Write(bytes);
            using var source=Open(stage,TransferKey(args),true);
            return check(source,digest,true);
        }
        finally {RemoveTemporaryCopy(stage);}
    }

    private static string[] SchemaOf(ModuleDb sql) => sql.Rows("""
        SELECT type||':'||name||':'||coalesce(sql,'') FROM sqlite_schema
        WHERE name NOT GLOB 'sqlite_*' ORDER BY type,name
        """,r=>r.GetString(0)).Select(statement=>
            statement.StartsWith("table:ws_customer:",StringComparison.Ordinal) ||
            statement.StartsWith("table:appearance:",StringComparison.Ordinal) ?
            string.Concat(statement.Where(c=>!char.IsWhiteSpace(c))) : statement).ToArray();

    // Use a fresh in-memory schema as the reference. Never run migrations against a selected backup.
    private static readonly Lazy<string[]> CurrentSchema=new(()=>
    {
        using var template=DesktopSession.Connect(":memory:","",true);
        return SchemaOf(new ModuleDb(template));
    });

    internal static void ValidateInstalled(ModuleDb installed,SqliteConnection? resume=null)
    {
        if (!SchemaOf(installed).SequenceEqual(CurrentSchema.Value))
            throw new InvalidDataException("资料库结构不完整或版本不兼容，未写入变更。请保留原件和最近备份。");
        var origin=Origin(installed);
        if (resume==null) return;
        var previous=new ModuleDb(resume);
        const string owner="SELECT owner FROM maintenance_local WHERE id=1";
        if (origin!=Origin(previous) || !CryptographicOperations.FixedTimeEquals(
            (byte[])installed.Scalar(owner)!, (byte[])previous.Scalar(owner)!))
            throw new InvalidOperationException("工作区已更换，请完全退出后重新打开。");
    }

    private static int Introduced(string name) => name switch {
        "as_draft_file" or "crm_duplicate" or "crm_duplicates" => 3,
        "maintenance_upgrade" or "auto_receipt" or "auto_failed_packet" or "ws_recovered_draft" or "ws_recovery_scope" => 4,
        "wa_identity" or "wa_phone" => 5,
        "wa_sync" or "wa_delivery" or "wa_delivery_pending" or "wa_delivery_thread" => 6,
        "seat_link" or "seat_seen" or "seat_delivery" or "seat_pending" or "seat_attempts" or "seat_time" => 7,
        "wa_pending_ack" or "ws_recency" or "ws_chronology" or "ws_recency_insert" or "ws_recency_update" => 8,
        "seat_media" => 9,
        "wa_change" => 10,
        "wa_incoming" or "wa_reaction" => 11,
        "wa_waiting_draft" or "wa_waiting_delivery" or "wa_waiting_block" or "wa_waiting_copy" or "wa_waiting_unread" or "wa_waiting_media" or "wa_fill_source" => 12,
        "wa_waiting_portrait" => 13,
        _ => 1
    };

    private static long ValidateBackup(ModuleDb src,long current,string[] schema)
    {
        long version=src.Id("PRAGMA user_version");
        if (version<2 || version>current)
            throw new InvalidDataException($"备份为 v{version}，当前资料库为 v{current}。版本不兼容，未修改工作区。");
        // Do not migrate a signed source in place. Check the schema it actually shipped with.
        var expected=schema.Where(item=>Introduced(item.Split(':',3)[1])<=version);
        if (!SchemaOf(src).SequenceEqual(expected) || !Valid(src))
            throw new InvalidDataException($"v{version} 备份结构或完整性校验失败，未修改工作区。");
        return version;
    }

    private static object Restore(SqliteConnection db,Session state,JsonElement args,bool commit) =>
        WithSource<object>(db,state,args,(source,digest,portable)=>
        {
            var src=new ModuleDb(source);
            var live=new ModuleDb(db);
            long current=live.Id("PRAGMA user_version");
            long version=ValidateBackup(src,current,SchemaOf(live));
            string origin=Origin(src),target=Origin(live);
            if (origin.Length!=32 || (!portable && origin!=target)) throw new InvalidDataException("备份来源与当前工作区不符。");
            string revision=Revision(live);
            bool preserveRegistry = !portable && args.Text("id").Contains("-reset-",StringComparison.Ordinal);
            string preview=Token(origin,target,digest,revision,preserveRegistry);
            if (!commit)
            {
                state.Preview=preview;
                return new {preview,origin,target,digest,portable,preserveRegistry,version,current,before=Summary(live),after=Summary(src)};
            }
            if (args.Text("confirm")!="恢复当前工作区" || args.Text("preview")!=preview || state.Preview!=preview)
                throw new InvalidOperationException("确认语不符或资料已变化，请重新预览。");
            state.Preview=null;
            string fallback=CreateBackup(db,state,"before");
            ReplaceContents(db,source,revision,preserveRegistry,false,"来源 "+origin+" · 回退副本 "+fallback[..17],version,portable);
            return new {restored=true,fallback};
        });

    private static void ReplaceContents(SqliteConnection db,SqliteConnection source,string revision,
        bool preserveRegistry,bool reset,string detail,long version=DesktopSession.SchemaVersion,bool portable=false)
    {
        var live=new ModuleDb(db);
        bool committed=false;
        live.Exec("ATTACH DATABASE ':memory:' AS restoring");
        try
        {
            // Stage immutable pages separately. Copy only into verified local tables, in one rollback boundary.
            source.BackupDatabase(db,"restoring","main");
            using var tx=db.BeginTransaction();
            var sql=new ModuleDb(db,tx);
            if (Revision(sql)!=revision) throw new InvalidOperationException("资料已变化，请重新预览。");
            var remaining=sql.Rows("""
                SELECT name FROM main.sqlite_schema WHERE type='table'
                AND (name NOT GLOB 'sqlite_*' OR name='sqlite_sequence') AND name NOT IN ('maintenance_state','maintenance_local','maintenance_upgrade')
                ORDER BY name='sqlite_sequence',name
                """,r=>r.GetString(0));
            if (preserveRegistry) remaining.RemoveAll(name=>name.StartsWith("registry_",StringComparison.Ordinal));
            var dependencies=remaining.ToDictionary(name=>name,name=>
                sql.Rows("SELECT [table] FROM pragma_foreign_key_list($p0)",r=>r.GetString(0),name));
            var tables=new List<string>();
            while (remaining.Count>0)
            {
                var next=remaining.Find(x=>!dependencies[x].Any(remaining.Contains))
                    ??throw new InvalidDataException("存在循环依赖，无法安全还原。");
                tables.Add(next);
                remaining.Remove(next);
            }
            // A restore replays recorded analytics rather than deriving a new history.
            // Only suspend known local triggers. Transaction rollback restores these too.
            var triggers=sql.Rows("""
                SELECT name,sql FROM main.sqlite_schema WHERE type='trigger'
                  AND name IN ('ws_origin_insert','ws_origin_channel','ws_phase_change','ws_first_join','ws_first_move')
                """,r=>new {name=r.GetString(0),statement=r.GetString(1)});
            foreach (var trigger in triggers) sql.Exec("DROP TRIGGER main."+trigger.name);
            // Delete dependants first. Keep constraint enforcement active throughout.
            foreach (string table in tables.AsEnumerable().Reverse().Where(name=>name!="sqlite_sequence"))
                sql.Exec("DELETE FROM main.\""+table.Replace("\"","\"\"")+"\"");
            foreach (string table in tables)
            {
                if (table=="ws_recency" || Introduced(table)>version) continue;
                string safe="\""+table.Replace("\"","\"\"")+"\"";
                string filter=preserveRegistry && table=="sqlite_sequence" ? " WHERE name NOT GLOB 'registry_*'" : "";
                if (table=="sqlite_sequence") sql.Exec("DELETE FROM main.sqlite_sequence"+filter);
                sql.Exec($"INSERT INTO main.{safe} SELECT * FROM restoring.{safe}"+filter);
            }
            foreach (var trigger in triggers) sql.Exec(trigger.statement);
            sql.Exec(Workspace.RebuildRecency);
            DisableAccess(sql,portable);
            if (!Valid(sql)) throw new InvalidDataException("还原检查未通过，已撤销本次变更。");
            if (reset) sql.Exec("UPDATE maintenance_state SET minutes=0,copies=5,last=0 WHERE id=1");
            sql.Log(reset?"清空客户业务资料":"恢复加密备份",detail);
            tx.Commit();
            committed=true;
        }
        finally
        {
            // A completed transaction must still reach the session lock if SQLite defers detach.
            try {live.Exec("DETACH DATABASE restoring");}
            catch (SqliteException) when (committed && !Memory(db)) { }
        }
    }

    // Export and restore each enforce this boundary. A package created on another device
    // must not supply directory authorizations, even when produced by an earlier version.
    private static void DisableAccess(ModuleDb sql,bool portable)
    {
        sql.Exec("""
            INSERT OR IGNORE INTO maintenance_account(code,role,enabled,scope,binding,generation,transport,revision,stamp)
                SELECT code,iif(code='','monitor','assistant'),0,'none',iif(code='','监控号',code),0,'device',0,$p0 FROM ws_account;
            UPDATE maintenance_account SET enabled=0,scope='none',revision=revision+1,stamp=$p0;
            UPDATE auto_feed SET paused=1,folder='',version=version+1;
            UPDATE auto_config SET background=0;
            DELETE FROM auto_file;
            DELETE FROM wa_identity;
            UPDATE wa_delivery SET phase='unknown' WHERE phase='sending';
            UPDATE wa_waiting_delivery SET phase='unknown' WHERE phase='sending';
            UPDATE seat_delivery SET phase='unknown' WHERE phase='sending';
            UPDATE seat_link SET edge='',full_at=0;
            """,Stamp);
        StopReceiving(sql,null);
        if (portable) sql.Exec($"""
            DELETE FROM wa_sync WHERE NOT ({Workspace.IsDirectory});
            UPDATE wa_fill_source SET auto_fill=0 WHERE auto_fill<>0;
            UPDATE auto_batch SET folder='',digest=iif(digest GLOB 'path/*','local-path/'||id,digest);
            """);
    }

    private static void StopReceiving(ModuleDb sql,string? code)
    {
        sql.Exec("""
            UPDATE ws_account SET online=0 WHERE $p0 IS NULL OR code=$p0;
            UPDATE as_request SET status='已撤销' WHERE status IN ('待接入','待核对','处理失败','已核对') AND ($p0 IS NULL OR account=$p0);
            UPDATE as_auth SET archive=0,model=0,media=0 WHERE $p0 IS NULL OR account=$p0;
            """,code);
    }

    private static object Summary(ModuleDb sql) => new
    {
        customers=sql.Id("SELECT count(*) FROM ws_customer"),
        accounts=sql.Id("SELECT count(*) FROM ws_account w LEFT JOIN maintenance_account m ON m.code=w.code WHERE m.transport IS NOT 'deleted'"),
        threads=sql.Id("SELECT count(*) FROM ws_thread"),
        messages=sql.Id("SELECT count(*) FROM ws_message"),
        rooms=sql.Id("SELECT count(*) FROM as_room"),
        roomMessages=sql.Id("SELECT count(*) FROM as_room_message"),
        pending=sql.Id("SELECT count(*) FROM as_pending WHERE message IS NULL"),
        reviews=sql.Id("SELECT (SELECT count(*) FROM ws_review)+(SELECT count(*) FROM as_fact)"),
        events=sql.Id("SELECT count(*) FROM ws_group_event"),
        entries=sql.Id("SELECT count(*) FROM ws_entry"),
        tasks=sql.Id("SELECT count(*) FROM ws_task"),
        draftCopies=sql.Id("PRAGMA user_version")>=4 ? sql.Id("SELECT count(*) FROM ws_recovered_draft") : 0,
        draftFiles=(sql.Id("PRAGMA user_version")>=3 ? sql.Id("SELECT count(*) FROM as_draft_file") : 0) +
            (sql.Id("PRAGMA user_version")>=12 ? sql.Id("SELECT count(*) FROM wa_waiting_draft WHERE attachment IS NOT NULL")+sql.Id("SELECT count(*) FROM wa_waiting_copy") : 0),
        duplicates=sql.Id("PRAGMA user_version")>=3 ? sql.Id("SELECT count(*) FROM crm_duplicate") : 0,
        registry=sql.Id("SELECT count(*) FROM registry_rows")
    };

    private static object UpgradeHistory(ModuleDb sql) =>
        sql.Rows("SELECT previous,current,stamp,operation FROM maintenance_upgrade ORDER BY current DESC",
            r=>new {previous=r.GetInt32(0),current=r.GetInt32(1),stamp=r.GetString(2),operation=r.GetString(3)});

    private static object Health(ModuleDb sql)
    {
        var integrity=Equals(sql.Scalar("PRAGMA integrity_check(1)"),"ok");
        long missing=sql.Id("SELECT count(*) FROM pragma_foreign_key_check"),
            stale=sql.Id("""
            SELECT count(*) FROM ws_thread t WHERE
                (last_message IS NOT NULL AND NOT EXISTS(SELECT 1 FROM ws_message WHERE id=t.last_message AND thread=t.id))
                OR (last_message IS NULL AND EXISTS(SELECT 1 FROM ws_message WHERE thread=t.id))
            """);
        return new {integrity,missing,stale,upgrades=UpgradeHistory(sql),version=sql.Id("PRAGMA user_version"),origin=Origin(sql),stamp=Stamp,
            bytes=sql.Id("PRAGMA page_size")*sql.Id("PRAGMA page_count"),summary=Summary(sql)};
    }

    private static object Links(ModuleDb sql,JsonElement args)
    {
        var search=args.Text("search");
        int offset=Math.Max(0,args.Int("offset"));
        const string filter=" FROM ws_customer c WHERE instr(c.name,$p0)>0 OR instr(c.phone,$p0)>0 ";
        return new
        {
            rows=sql.Rows($"""
                SELECT c.id,c.name,c.phone,c.archived,
                    (SELECT count(*) FROM ws_thread WHERE customer=c.id),
                    (SELECT count(*) FROM ws_group_event e JOIN ws_group g ON g.id=e.group_id
                     WHERE e.customer=c.id AND g.account='' AND g.generation=coalesce(
                         (SELECT generation FROM maintenance_account WHERE code=''),0)),
                    (SELECT count(*) FROM ws_entry WHERE customer=c.id AND removed=0),
                    (SELECT count(*) FROM ws_task WHERE customer=c.id),
                    {Workspace.LatestThread}
                """+filter+"ORDER BY c.id DESC LIMIT 50 OFFSET $p1",r=>new {
                    id=r.GetInt64(0),name=r.GetString(1),phone=r.GetString(2),archived=r.GetBoolean(3),
                    threads=r.GetInt64(4),events=r.GetInt64(5),entries=r.GetInt64(6),tasks=r.GetInt64(7),
                    threadId=r.IsDBNull(8)?0:r.GetInt64(8)
                },search,offset),
            total=sql.Id("SELECT count(*)"+filter,search)
        };
    }
    // Keep immutable audit entries distinct from current task and intake snapshots. None of
    // these outcomes is inferred from user-entered text or a supposed network delivery.
    private const string Activity = """
        WITH records(kind,id,stamp,category,verb,detail,account,outcome,thread,customer,entry,task,rule,
                     digest,generation,attempts,started,ended) AS (
            SELECT 'activity',a.id,a.stamp,a.category,a.verb,a.detail,coalesce(m.code,t.account),'已记录',
                a.thread,t.customer,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL
            FROM ws_activity a LEFT JOIN maintenance_log m ON m.activity=a.id LEFT JOIN ws_thread t ON t.id=a.thread
            UNION ALL
            SELECT 'batch',id,stamp,'batch','接收文件',
                file||' · 收到 '||received||' · 已处理 '||applied||' · 待关联 '||pending||' · 跳过 '||skipped||
                  CASE WHEN reason='' THEN '' ELSE ' · '||reason END,
                account,state,NULL,NULL,NULL,NULL,NULL,digest,generation,attempts,started,ended
            FROM auto_batch
            UNION ALL
            SELECT 'request',r.id,r.stamp,'request',r.mode,'助手请求 #'||r.id,
                coalesce(r.account,t.account),r.status,r.thread,t.customer,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL
            FROM as_request r LEFT JOIN ws_thread t ON t.id=r.thread
            UNION ALL
            SELECT 'rule',x.task,x.stamp,'rule','自动创建跟进',r.title||' · '||x.source,
                NULL,'已创建',NULL,t.customer,t.entry,t.id,x.rule,NULL,NULL,NULL,NULL,NULL
            FROM auto_run x JOIN auto_rule r ON r.id=x.rule JOIN ws_task t ON t.id=x.task
            UNION ALL
            SELECT 'task',t.id,coalesce((SELECT max(stamp) FROM ws_ledger_log WHERE task=t.id),x.stamp,''),
                'task','跟进任务',t.title||' · '||t.source||
                    CASE WHEN t.due='' THEN '' ELSE ' · 到期 '||t.due END||
                    CASE WHEN t.result='' THEN '' ELSE ' · '||t.result END,
                NULL,t.status,NULL,t.customer,t.entry,t.id,x.rule,NULL,NULL,NULL,NULL,NULL
            FROM ws_task t LEFT JOIN auto_run x ON x.task=t.id
            UNION ALL
            SELECT 'ledger',id,stamp,'ledger',verb,detail,NULL,'已记录',NULL,customer,entry,task,NULL,NULL,NULL,NULL,NULL,NULL
            FROM ws_ledger_log
        )
        """;

    private static object Logs(ModuleDb sql,JsonElement args)
    {
        var conditions=new List<string>();
        var fields=new List<object?>();
        void Add(string clause,object value)
        {
            conditions.Add(clause.Replace("?","$p"+fields.Count));
            fields.Add(value);
        }
        // Receipts, requests and tasks show their current state. The history of edits
        // must not acquire the latest outcome of the entity it refers to.
        string mode=args.Text("mode");
        switch (mode)
        {
            case "": break;
            case "audit": conditions.Add("r.kind IN ('activity','ledger','rule')"); break;
            case "snapshot": conditions.Add("r.kind IN ('batch','request','task')"); break;
            default: throw new ArgumentException("仅可查询本机操作记录或运行状态快照。");
        }
        string from=args.Text("from",10),to=args.Text("to",10);
        foreach (var date in new[]{from,to})
            if (date.Length>0 && !DateOnly.TryParseExact(date,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))
                throw new ArgumentException("日志日期无效。");
        if (to!="" && string.CompareOrdinal(from,to)>0) throw new ArgumentException("起始日期应早于或等于结束日期。");
        if (from!="") Add("r.stamp>=?",from);
        if (to!="") Add("r.stamp<>'' AND substr(r.stamp,1,10)<=?",to);
        if (args.TryGetProperty("account",out var field) && field.ValueKind!=JsonValueKind.Null)
            Add("r.account=?",args.Text("account",30));
        if (args.Text("category") is {Length:>0} category) Add("r.category=?",category);
        if (args.Text("result") is {Length:>0} result) Add("r.outcome=?",result);
        if (args.Text("verb") is {Length:>0} verb) Add("instr(lower(r.verb),lower(?))>0",verb);
        if (args.Text("search") is {Length:>0} search)
            Add("""
                (instr(lower(r.verb||' '||r.detail||' '||coalesce(r.digest,'')),lower(?))>0 OR
                 r.customer IN (SELECT id FROM ws_customer WHERE instr(lower(name),lower(?))>0))
                """,search);
        foreach (var (key,column) in new[]{("customerId","customer"),("threadId","thread"),("entryId","entry"),
                     ("taskId","task"),("ruleId","rule"),("batchId","id"),("requestId","id")})
        {
            if (!args.TryGetProperty(key,out var number) || number.ValueKind==JsonValueKind.Null) continue;
            if (number.ValueKind!=JsonValueKind.Number || !number.TryGetInt32(out int id) || id<1)
                throw new ArgumentException("关联编号应为正整数。");
            if (key=="batchId") conditions.Add("r.kind='batch'");
            if (key=="requestId") conditions.Add("r.kind='request'");
            Add("r."+column+"=?",id);
        }
        string filter=conditions.Count==0?"":" WHERE "+string.Join(" AND ",conditions);
        var revision=Revision(sql);
        bool exporting=args.Flag("export");
        if (exporting && args.Text("revision")!=revision)
            throw new InvalidOperationException("操作记录已更新，本次未导出。请刷新后重新核对。");
        string query=Activity+"""
             SELECT r.id,r.stamp,r.verb,r.detail,coalesce(r.thread,0),r.category,r.account,r.kind,r.outcome,
                 coalesce(r.customer,0),coalesce(c.name,''),coalesce(r.entry,0),coalesce(r.task,0),coalesce(r.rule,0),
                 coalesce(r.digest,''),r.generation,coalesce(r.attempts,0),coalesce(r.started,''),coalesce(r.ended,'')
             FROM records r LEFT JOIN ws_customer c ON c.id=r.customer
            """+filter+" ORDER BY r.stamp DESC,r.kind,r.id DESC LIMIT "+(exporting?500:50)+" OFFSET $p"+fields.Count;
        var rows=sql.Rows(query,r=>new {id=r.GetInt64(0),stamp=r.GetString(1),verb=r.GetString(2),detail=r.GetString(3),
                threadId=r.GetInt64(4),category=r.GetString(5),account=r.IsDBNull(6)?null:r.GetString(6),
                kind=r.GetString(7),result=r.GetString(8),customerId=r.GetInt64(9),customer=r.GetString(10),
                entryId=r.GetInt64(11),taskId=r.GetInt64(12),ruleId=r.GetInt64(13),digest=r.GetString(14),
                generation=r.IsDBNull(15)?(long?)null:r.GetInt64(15),attempts=r.GetInt64(16),
                started=r.GetString(17),ended=r.GetString(18)},[..fields,Math.Max(0,args.Int("offset"))]);
        if (exporting) return new {rows};
        return new {
            rows,revision,mode,
            total=sql.Id(Activity+" SELECT count(*) FROM records r"+filter,fields.ToArray()),
            categories=sql.Rows("""
                SELECT DISTINCT category FROM ws_activity UNION SELECT 'batch' UNION SELECT 'request'
                UNION SELECT 'rule' UNION SELECT 'ledger' UNION SELECT 'task' ORDER BY 1
                """,r=>r.GetString(0)),
            results=sql.Rows("""
                SELECT '已记录' UNION SELECT '已创建' UNION SELECT state FROM auto_batch
                UNION SELECT status FROM as_request UNION SELECT status FROM ws_task ORDER BY 1
                """,r=>r.GetString(0))
        };
    }

    // Eligibility is all-or-nothing per conversation. Keep message identities for replay detection and references.
    private const string Candidates="""
        WITH latest AS (
            SELECT t.id,t.customer,t.unread,t.draft,
              max(m.stamp) AS stamp,
              sum(CASE WHEN datetime(m.stamp,'utc')<$p1 THEN 0 ELSE 1 END) AS recent,
              count(*) AS messages,
              max(CASE WHEN x.attachment IS NOT NULL OR x.star OR x.pin OR x.reaction<>'' OR EXISTS(
                  SELECT 1 FROM as_pending p JOIN wa_reaction r ON r.pending=p.id WHERE p.message=m.id AND r.emoji<>''
              ) THEN 1 ELSE 0 END) AS media
            FROM ws_thread t JOIN ws_message m ON m.thread=t.id
            LEFT JOIN maintenance_cleared d ON d.message=m.id
            LEFT JOIN as_meta x ON x.message=m.id
            WHERE t.account=$p0 AND d.message IS NULL
            GROUP BY t.id
        ), candidates AS (
            SELECT l.id,c.name,l.stamp,l.messages,
              CASE
                WHEN l.recent<>0 THEN '未全部到期或日期未知'
                WHEN l.draft<>'' OR l.unread>0 OR EXISTS(SELECT 1 FROM as_pref WHERE thread=l.id AND pinned)
                    THEN '草稿、未读或置顶'
                WHEN EXISTS(SELECT 1 FROM as_draft_file WHERE thread=l.id) THEN '未发送附件草稿'
                WHEN l.media THEN '附件、标记或表情'
                WHEN EXISTS(SELECT 1 FROM ws_review WHERE thread=l.id)
                  OR EXISTS(SELECT 1 FROM ws_message m JOIN as_fact f ON f.message=m.id OR f.question=m.id WHERE m.thread=l.id)
                    THEN '补档证据'
                WHEN EXISTS(SELECT 1 FROM ws_proof WHERE thread=l.id) THEN '业务凭证'
                WHEN EXISTS(SELECT 1 FROM as_request WHERE thread=l.id) THEN '助手记录'
                ELSE ''
              END AS reason
            FROM latest l JOIN ws_customer c ON c.id=l.customer
        )
        """;

    private static object Retention(ModuleDb sql,JsonElement args,bool commit)
    {
        string account=args.Text("account",30);
        string cutoff=args.Text("cutoff",10);
        if (!DateOnly.TryParseExact(cutoff,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day)
            || day>DateOnly.FromDateTime(DateTime.UtcNow)) throw new ArgumentException("请输入有效的 UTC 截止日期，最晚为今天。");
        if (account.Length==0 || sql.Id("""
            SELECT count(*) FROM maintenance_account WHERE code=$p0 AND role='assistant' AND enabled=0
            """,account)==0) throw new InvalidOperationException("请先停用指定普通助理账号。");
        string token=Token(Revision(sql),account,cutoff);
        var counts=sql.Rows(Candidates+"""
             SELECT count(*),count(*) FILTER(WHERE reason=''),coalesce(sum(messages) FILTER(WHERE reason=''),0)
             FROM candidates
            """,r=>new {total=r.GetInt64(0),eligible=r.GetInt64(1),messages=r.GetInt64(2)},account,cutoff).Single();
        if (!commit)
        {
            var rows=sql.Rows(Candidates+"""
                 SELECT id,name,stamp,messages,reason FROM candidates ORDER BY reason,id LIMIT 50 OFFSET $p2
                """,r=>new {id=r.GetInt64(0),name=r.GetString(1),stamp=r.GetString(2),messages=r.GetInt64(3),
                    reason=r.GetString(4)},account,cutoff,Math.Max(0,args.Int("offset")));
            return new {token,counts,rows};
        }
        if (args.Text("confirm")!="清理聊天原文" || args.Text("token")!=token || counts.messages==0)
            throw new InvalidOperationException("确认语不符、无可清理的消息或数据已变化，请重新预览。");
        sql.Exec(Candidates+"""
             INSERT INTO maintenance_cleared(message,stamp)
             SELECT m.id,$p2 FROM ws_message m JOIN candidates c ON m.thread=c.id
             WHERE c.reason='' AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=m.id)
            """,account,cutoff,Stamp);
        if (sql.Id("SELECT changes()")!=counts.messages) throw new InvalidDataException("清理数量不一致，已回退。");
        sql.Exec("""
            UPDATE ws_message SET body='',translation=''
            WHERE thread IN (SELECT id FROM ws_thread WHERE account=$p0)
              AND id IN (SELECT message FROM maintenance_cleared);
            UPDATE as_pending SET body='' WHERE account=$p0 AND message IN (SELECT message FROM maintenance_cleared);
            DELETE FROM wa_reaction WHERE pending IN (
                SELECT p.id FROM as_pending p JOIN maintenance_cleared c ON c.message=p.message WHERE p.account=$p0
            );
            """,account);
        Log(sql,account,"清理历史私聊",$"{account} · {cutoff} UTC 前 · {counts.eligible} 个会话 · {counts.messages} 条原文和译文");
        return counts;
    }

    // Opening windows share the gate only while taking the lifetime lease. The reset entry
    // takes the same lifetime lease exclusively before opening its own connection.
    internal static FileStream Lease(string file,bool exclusive)
    {
        using var gate=LeaseFile(file,".session.gate",false);
        return LeaseFile(file,".session",exclusive);
    }

    // Serialize lease upgrades across processes. Keep the gate until we hold our shared
    // lease again, even on failure. Two restoring windows must never both drop their leases.
    internal static object RestoreInSession(string file,SqliteConnection db,JsonElement args,ref FileStream? usage) =>
        Exclusive(file,ref usage,()=>Restore(db,Sessions.GetValue(db,_=>new Session()),args,true));

    internal static T Exclusive<T>(string file,ref FileStream? usage,Func<T> action)
    {
        using var gate=LeaseFile(file,".session.gate",true);
        var shared=usage;
        usage=null;
        shared?.Dispose();
        try
        {
            using var only=LeaseFile(file,".session",true);
            return action();
        }
        finally {if (shared!=null) usage=LeaseFile(file,".session",false);}
    }

    private static FileStream LeaseFile(string file,string suffix,bool exclusive)
    {
        if (!File.Exists(file)) throw new InvalidOperationException("当前工作区没有资料库。");
        try
        {
            return File.Open(file+suffix,FileMode.OpenOrCreate,FileAccess.ReadWrite,
                exclusive?FileShare.None:FileShare.ReadWrite);
        }
        catch (IOException)
        {
            throw new InvalidOperationException("资料库正在使用，请锁定或退出使用同一工作区的其他窗口后再试。");
        }
    }

    internal sealed class ResetAccess
    {
        private string? target;
        private string? preview;
        private DateTime deadline;
        public void Cancel() {target=null;preview=null;}
        public object Prepare(SqliteConnection db)
        {
            if (Memory(db)) throw new InvalidOperationException("体验工作区不能进入资料库维护。");
            target=Origin(new ModuleDb(db));
            preview=null;
            deadline=DateTime.UtcNow.AddMinutes(10);
            return new {ready=true};
        }

        public object Run(string file,string action,JsonElement args)
        {
            if (action=="maintenance.resetCancel") {Cancel();return new {};}
            if (target==null || deadline<DateTime.UtcNow)
                throw new InvalidOperationException("请先解锁普通工作区，从数据中心重新进入维护。");
            if (new FileInfo(file).LinkTarget!=null)
                throw new InvalidOperationException("目标必须是本机资料库文件。");
            var password=args.GetProperty("password").GetString();
            if (string.IsNullOrWhiteSpace(password) || password.Length is <8 or >256 || password.Contains('\0'))
                throw new ArgumentException("请输入当前资料库密码。");
            bool commit=action=="maintenance.reset";
            if (commit && (args.Text("origin")!=target || preview==null ||
                args.GetProperty("confirm").GetString()!="清空当前资料库"))
                throw new InvalidOperationException("目标或确认语不正确，资料未清空。");

            using var lease=Lease(file,true);
            using var db=Open(file,password,!commit,false);
            var sql=new ModuleDb(db);
            if (sql.Id("PRAGMA user_version")!=DesktopSession.SchemaVersion || Origin(sql)!=target ||
                !Equals(sql.Scalar("PRAGMA journal_mode"),"delete") || !Valid(sql))
                throw new InvalidDataException("资料库身份、版本或完整性不符，未清空。");
            // The source stays on disk between the two steps. Detect a replacement or intervening write.
            RequirePassword(sql,args);
            string fingerprint=HashFile(file);
            if (!commit)
            {
                preview=Token(Guid.NewGuid(),target,fingerprint);
                return new {origin=target,path=file,counts=Summary(sql),preview=Token(preview,fingerprint)};
            }
            if (args.Text("preview")!=Token(preview!,fingerprint))
                throw new InvalidOperationException("资料库已变化，请返回入口重新核对。");
            var revision=Revision(sql);
            var registry=sql.Id("SELECT count(*) FROM registry_rows");
            bool backup=args.Flag("backup",true);
            using var empty=DesktopSession.Connect(":memory:",password,true);
            var fresh=new ModuleDb(empty);
            if (!SchemaOf(fresh).SequenceEqual(SchemaOf(sql)) || !Valid(fresh))
                throw new InvalidDataException("资料库结构与当前版本不符，未清空。");
            string copy=backup?CreateBackup(db,new Session(),"reset"):"";
            ReplaceContents(db,empty,revision,true,true,backup?"已创建本机加密副本 "+copy[..17]:"未创建新副本");
            Cancel();
            return new {cleared=true,registry,backup,copy};
        }
    }

    private static object ChangeDirectory(SqliteConnection db,ModuleDb sql,JsonElement args)
    {
        if (Memory(db) || !args.Flag("authorize")) throw new InvalidOperationException("请在普通工作区确认备份目录授权。");
        var next=args.Text("folder",2000);
        if (next!="") next=ValidateFolder(next);
        if (sql.Exec("UPDATE maintenance_local SET folder=$p0 WHERE id=1 AND folder=$p1",next,args.Text("previous",2000))!=1)
            throw new InvalidOperationException("目录设置已变化，请刷新后重新确认。");
        sql.Log("备份目录",next==""?"恢复默认目录":"已授权本机目录");
        return new {folder=next};
    }
    private static string PasswordField(JsonElement args,string field)
    {
        if (!args.TryGetProperty(field,out var input) || input.ValueKind!=JsonValueKind.String ||
            input.GetString() is not string text || text.Length is <8 or >256 || string.IsNullOrWhiteSpace(text) || text.Contains('\0'))
            throw new ArgumentException(field=="password"?"请输入当前工作区密码。":"维护密码需为 8 至 256 个字符。");
        return text;
    }
    private static byte[] Derive(string password,byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password,salt,600000,HashAlgorithmName.SHA256,32);
    private static void RequirePassword(ModuleDb sql,JsonElement args)
    {
        var current=sql.Rows("SELECT salt,verifier FROM maintenance_local WHERE id=1 AND verifier IS NOT NULL",
            r=>new {salt=(byte[])r[0],hash=(byte[])r[1]}).SingleOrDefault();
        if (current==null) return;
        var candidate=Derive(PasswordField(args,"maintenancePassword"),current.salt);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(candidate,current.hash)) throw new InvalidOperationException("维护密码不正确。");
        }
        finally {CryptographicOperations.ZeroMemory(candidate);}
    }
    private static object ChangePassword(SqliteConnection db,ModuleDb sql,JsonElement args)
    {
        if (Memory(db)) throw new InvalidOperationException("体验工作区不能设置维护密码。");
        string password=PasswordField(args,"password");
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(password)),
            SHA256.HashData(Encoding.UTF8.GetBytes(Key(db))))) throw new InvalidOperationException("当前工作区密码不正确。");
        RequirePassword(sql,args);
        bool remove=args.Flag("remove");
        if (remove) sql.Exec("UPDATE maintenance_local SET salt=NULL,verifier=NULL WHERE id=1");
        else
        {
            var next=PasswordField(args,"newPassword");
            if (password==next) throw new ArgumentException("请使用与工作区密码不同的维护密码。");
            var salt=RandomNumberGenerator.GetBytes(32);
            var verifier=Derive(next,salt);
            try {sql.Exec("UPDATE maintenance_local SET salt=$p0,verifier=$p1 WHERE id=1",salt,verifier);}
            finally {CryptographicOperations.ZeroMemory(verifier);}
        }
        sql.Log("清空保护",remove?"已取消独立维护密码":"已设置独立维护密码");
        return new {enabled=!remove};
    }

    private static string CopyId(FileInfo file)=>Token(file.Name,file.Length,file.LastWriteTimeUtc.Ticks);

    // Enumerate only this workspace's own upgrade filename format. The UI never supplies a path.
    private static IEnumerable<(FileInfo File,int Version)> Originals(SqliteConnection db,int current)
    {
        if (Memory(db)) yield break;
        var directory=new DirectoryInfo(Path.GetDirectoryName(db.DataSource)!);
        string prefix=Path.GetFileName(db.DataSource)+".v";
        foreach (var file in directory.EnumerateFiles("*.db",SearchOption.TopDirectoryOnly))
        {
            if (!file.Name.StartsWith(prefix,StringComparison.Ordinal) || file.LinkTarget!=null ||
                file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            var suffix=file.Name.AsSpan(prefix.Length);
            int dash=suffix.IndexOf('-');
            if (dash<1 || suffix[0]=='0' || suffix.Length!=dash+36 ||
                !int.TryParse(suffix[..dash],NumberStyles.None,CultureInfo.InvariantCulture,out int version) || version>=current ||
                !Guid.TryParseExact(suffix.Slice(dash+1,32),"N",out _)) continue;
            yield return (file,version);
        }
    }

    // v1 had no workspace identity or signed snapshot support. Build the reference in memory only.
    private static readonly Lazy<string[]> FirstSchema=new(()=>
    {
        using var template=Open(":memory:","");
        var sql=new ModuleDb(template);
        sql.Exec(Workspace.Schema+Registry.Schema+"""
            DROP TABLE ws_recovered_draft;
            DROP TABLE registry_bulk;
            DROP INDEX ws_phone;
            DROP INDEX ws_source_group;
            ALTER TABLE ws_customer DROP COLUMN archived;
            CREATE UNIQUE INDEX ws_phone ON ws_customer(phone) WHERE phone<>'';
            CREATE INDEX ws_group ON ws_customer(group_name);
            CREATE TABLE appearance(id INTEGER PRIMARY KEY,dark INTEGER NOT NULL,berry INTEGER NOT NULL);
            """);
        return SchemaOf(sql);
    });

    private static object VerifyBackup(SqliteConnection db,Session state,JsonElement args)
    {
        if (Memory(db)) throw new InvalidOperationException("仅可在桌面加密工作区校验本机文件。");
        string ticket=args.Text("ticket",32);
        if (ticket!="")
        {
            if (state.Verification is not {} check || check.Ticket!=ticket)
                throw new InvalidOperationException("校验已结束，请重新选择副本。");
            if (!check.Work.IsCompleted) return new {ticket};
            state.Verification=null;
            try {return check.Work.GetAwaiter().GetResult();}
            catch (SqliteException error) when (error.SqliteErrorCode is 11 or 26)
            {
                throw new InvalidDataException("无法用当前密码解锁副本，或文件已损坏。请保留原件。");
            }
        }
        if (state.Verification is {Work.IsCompleted:false}) throw new InvalidOperationException("请等待当前副本校验完成。");
        var sql=new ModuleDb(db);
        string path,original=args.Text("original",64),id=args.Text("id",120);
        if ((original=="")==(id=="")) throw new ArgumentException("请只选择一份本机副本。");
        int expectedVersion=0;
        string? expectedDigest=null;
        if (original!="")
        {
            var copy=Originals(db,DesktopSession.SchemaVersion).SingleOrDefault(f=>CopyId(f.File)==original);
            if (copy.File==null) throw new InvalidOperationException("副本已变化，请重新查看升级前副本。");
            path=copy.File.FullName;
            expectedVersion=copy.Version;
        }
        else
        {
            var folder=Folder(sql);
            var snapshot=List(db,state,folder).SingleOrDefault(f=>f.Id==id)
                ?? throw new InvalidOperationException("快照不存在，请重新选择。");
            path=Path.Combine(DirectoryPath(db,folder),id+".wsbackup");
            expectedDigest=snapshot.Digest;
        }

        // Never hold the desktop command stream or reuse its live connection during a full scan.
        string key=Key(db),target=Origin(sql);
        string selected=original!=""?original:CopyId(new FileInfo(path));
        var closed=state.Closed.Token;
        ticket=Guid.NewGuid().ToString("N");
        state.Verification=(ticket,Task.Run<object>(async ()=>
        {
            using var file=OpenCopy(path);
            string digest=Convert.ToHexString(await SHA256.HashDataAsync(file,closed));
            if (expectedDigest!=null && digest!=expectedDigest)
                throw new InvalidDataException("备份摘要不一致，请保留原件并另选一份快照。");
            closed.ThrowIfCancellationRequested();
            // Read the single encrypted file without allowing SQLite to create sidecar files.
            using var source=Open(new Uri(path).AbsoluteUri+"?immutable=1",key,true);
            using var registration=closed.Register(()=>SQLitePCL.raw.sqlite3_interrupt(source.Handle));
            var saved=new ModuleDb(source);
            long version=saved.Id("PRAGMA user_version");
            if (expectedVersion!=0 && expectedVersion!=version)
                throw new InvalidDataException("副本内容与文件名所示版本不符。");
            if (expectedVersion==1)
            {
                if (!SchemaOf(saved).SequenceEqual(FirstSchema.Value) || !Valid(saved))
                    throw new InvalidDataException("v1 副本结构或完整性校验失败。");
            }
            else
            {
                ValidateBackup(saved,DesktopSession.SchemaVersion,CurrentSchema.Value);
                if (Origin(saved)!=target) throw new InvalidDataException("备份来源与当前工作区不符。");
            }
            if (HasSidecar(path) || CopyId(new FileInfo(path))!=selected)
                throw new InvalidDataException("校验期间副本已变化，请重新选择。");
            return new {version,stamp=Stamp,digest};
        },closed));
        return new {ticket};
    }

    private static object UpgradeReport(SqliteConnection db,ModuleDb sql)
    {
        int current=(int)sql.Id("PRAGMA user_version");
        var copies=Originals(db,current).OrderByDescending(item=>item.File.LastWriteTimeUtc).ToArray();
        bool restored=sql.Id("SELECT count(*) FROM maintenance_upgrade WHERE operation='从备份创建'")>0;
        return sql.Rows("SELECT initial_version,installed FROM maintenance_local WHERE id=1",r=>new {
            工作区=Origin(sql),操作=restored?"从备份创建":r.GetInt32(0)==0?"新建":"升级",原版本=r.GetInt32(0),当前版本=current,
            首次安装时间=r.GetString(1),检查时间=Stamp,
            说明="操作和原版本对应首次安装维护功能。副本清单按文件名列出，需逐份校验。文件修改时间不代表升级完成时间。",
            升级记录=UpgradeHistory(sql),
            副本清单=copies.Select(item=>new {
                标识=CopyId(item.File),版本=item.Version,文件尾号=item.File.Name[^11..^3],容量=item.File.Length,
                修改时间=item.File.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture)
            }).ToArray(),
            升级前副本=Enumerable.Range(1,current-1).Select(version=>new {
                版本=version,数量=copies.Count(c=>c.Version==version),
                最近修改时间=copies.Where(c=>c.Version==version).Max(c=>(DateTime?)c.File.LastWriteTime)?.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture)
            }).ToArray(),
            外键异常=sql.Id("SELECT count(*) FROM pragma_foreign_key_check"),
            存储结构检查=Equals(sql.Scalar("PRAGMA integrity_check(1)"),"ok")?"通过":"异常",
            表数量=sql.Id("SELECT count(*) FROM sqlite_schema WHERE type='table' AND name NOT GLOB 'sqlite_*'"),
            索引数量=sql.Id("SELECT count(*) FROM sqlite_schema WHERE type='index' AND name NOT GLOB 'sqlite_*'")
        }).Single();
    }
    private static object ImportReport(ModuleDb sql) => new
    {
        工作区=Origin(sql),生成时间=Stamp,
        导入批次=sql.Rows("""
            WITH problems AS (
                SELECT batch,count(*) AS issues,sum(status='待复核') AS pending FROM crm_issue GROUP BY batch
            )
            SELECT b.id,b.verb,b.stamp,b.count,coalesce(p.issues,0),coalesce(p.pending,0),b.undone
            FROM crm_batch b LEFT JOIN problems p ON b.id=p.batch
            WHERE b.verb IN ('客户导入','混合导入')
            UNION ALL
            SELECT b.id,'业务导入',b.stamp,count(*),0,0,b.undone
            FROM ws_ledger_batch b JOIN ws_ledger_snapshot s ON s.batch=b.id
            WHERE NOT EXISTS(SELECT 1 FROM mixed_batch m WHERE m.business=b.id)
              AND EXISTS(SELECT 1 FROM ws_activity a WHERE a.verb='批量导入业务'
                      AND a.detail LIKE '批次 #'||b.id||' · %')
            GROUP BY b.id
            ORDER BY 3 DESC,1 DESC
            """,r=>new {编号=r.GetInt64(0),类型=r.GetString(1),时间=r.GetString(2),写入=r.GetInt64(3),
                异常=r.GetInt64(4),待复核=r.GetInt64(5),已撤销=r.GetBoolean(6)}),
        目录接收批次=sql.Rows("""
            SELECT id,stamp,received,applied,pending,skipped,state FROM auto_batch ORDER BY id DESC
            """,r=>new {编号=r.GetInt64(0),时间=r.GetString(1),收到=r.GetInt64(2),处理=r.GetInt64(3),
                待关联=r.GetInt64(4),跳过=r.GetInt64(5),状态=r.GetString(6)})
    };
}
