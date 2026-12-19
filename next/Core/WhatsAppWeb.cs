using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

internal static class WhatsAppWeb
{
    internal static InvalidOperationException Changed()=>new("助理账号或授权已变化，请重新核对绑定和接收范围。");
    sealed record Binding(long Generation,string Name);

    // A null generation is reserved for removing a login after account revocation.
    // Legacy local accounts without an explicit binding cannot own a browser login.
    static Binding? FindBinding(ModuleDb sql,string account,long? generation)
    {
        if(account.Length is 0 or >30)return null;
        return sql.Rows("""
            SELECT generation,binding FROM maintenance_account WHERE code=$p0 AND generation>0
            AND role='assistant' AND binding<>'' AND transport<>'deleted'
            AND ($p1 IS NULL OR generation=$p1 AND enabled=1 AND scope='all')
            """,r=>new Binding(r.GetInt64(0),r.GetString(1)),account,generation).SingleOrDefault();
    }

    internal static string? Profile(SqliteConnection db,string account,long? generation)
    {
        using var tx=db.BeginTransaction(deferred:true);
        var sql=new ModuleDb(db,tx);
        var binding=FindBinding(sql,account,generation);
        if(binding==null)return null;
        var owner=(byte[])sql.Scalar("SELECT owner FROM maintenance_local WHERE id=1")!;
        try { return ProfileKey(owner,account,binding); }
        finally { CryptographicOperations.ZeroMemory(owner); }
    }

    static string ProfileKey(byte[] owner,string account,Binding binding)
    {
        var context=JsonSerializer.SerializeToUtf8Bytes(new {purpose="whatsapp-web-v1",account,binding});
        return Convert.ToHexString(HMACSHA256.HashData(owner,context));
    }

    // One read snapshot and one workspace key for the native periodic check.
    // Opening, placing and removal still verify the individual account directly.
    internal static IReadOnlyDictionary<string,string> Profiles(SqliteConnection db,string[] accounts)
    {
        using var tx=db.BeginTransaction(deferred:true);
        var sql=new ModuleDb(db,tx);
        var rows=sql.Rows("""
            SELECT code,generation,binding FROM maintenance_account
            WHERE code IN (SELECT value FROM json_each($p0)) AND generation>0
            AND role='assistant' AND binding<>'' AND transport<>'deleted' AND enabled=1 AND scope='all'
            """,r=>(Account:r.GetString(0),Binding:new Binding(r.GetInt64(1),r.GetString(2))),JsonSerializer.Serialize(accounts));
        var owner=(byte[])sql.Scalar("SELECT owner FROM maintenance_local WHERE id=1")!;
        try { return rows.ToDictionary(r=>r.Account,r=>ProfileKey(owner,r.Account,r.Binding),StringComparer.Ordinal); }
        finally { CryptographicOperations.ZeroMemory(owner); }
    }

    // A stopped receiver still owns its identity. Never disclose the other
    // account or return a stored phone to the caller.
    internal static object CheckOwner(SqliteConnection db,JsonElement args)
    {
        string account=args.Text("account",30);
        int generation=args.Int("generation",-1);
        using var tx=db.BeginTransaction(deferred:true);
        var sql=new ModuleDb(db,tx);
        if(FindBinding(sql,account,generation)==null || !args.TryGetProperty("phone",out var field) ||
           field.ValueKind!=JsonValueKind.String || field.GetString() is not {Length:>=8 and <=16} phone ||
           phone[0]!='+' || phone[1]=='0' || !phone[1..].All(char.IsAsciiDigit))throw Changed();
        bool conflict=sql.Id("""
            SELECT 1 FROM wa_identity WHERE (account=$p0 AND generation=$p1 AND phone<>$p2)
                OR (phone=$p2 AND account<>$p0) LIMIT 1
            """,account,generation,phone)!=0;
        return new {conflict};
    }

    internal static object Phrases(SqliteConnection db,JsonElement args)
    {
        string account=args.Text("account",30);
        using var tx=db.BeginTransaction();
        var sql=new ModuleDb(db,tx);
        if(FindBinding(sql,account,args.Int("generation",-1))==null)throw Changed();
        switch(args.Text("operation"))
        {
            case "add":
                string text=args.Text("body",500);
                if(text.Length==0)throw new ArgumentException("请输入回复文字。");
                sql.Exec("INSERT OR IGNORE INTO as_phrase(account,body) VALUES($p0,$p1)",account,text);
                break;
            case "remove":
                sql.Exec("DELETE FROM as_phrase WHERE account=$p0 AND id=$p1",account,args.Int("id"));
                break;
            case "": break;
            default: throw new ArgumentException("无效的常用语操作。");
        }
        var rows=sql.Rows("SELECT id,body FROM as_phrase WHERE account=$p0 ORDER BY id DESC",
            r=>new {id=r.GetInt64(0),body=r.GetString(1)},account);
        tx.Commit();
        return rows;
    }

    // One read snapshot covers the binding, exact CRM owner and this assistant's
    // existing thread. A lookup never creates a customer, thread or pending message.
    internal static object Peer(SqliteConnection db,JsonElement args)
    {
        static string Text(JsonElement obj,string key)=>obj.TryGetProperty(key,out var value) &&
            value.ValueKind==JsonValueKind.String?value.GetString()!:"";
        var account=Text(args,"account");
        var phone=Text(args,"phone");
        if(phone.Length is <8 or >16 || phone[0]!='+' || phone[1]=='0' || !phone[1..].All(char.IsAsciiDigit))
            throw new ArgumentException("请核对带 + 和国家区号的完整号码。");
        var generation=args.Int("generation",-1);
        using var tx=db.BeginTransaction(deferred:true);
        var sql=new ModuleDb(db,tx);
        if(FindBinding(sql,account,generation)==null)throw Changed();
        bool details=args.Flag("details");
        object Blocked(string reason)=>details?new {status="blocked",reason}:new {status="blocked"};
        if(sql.Id("SELECT 1 FROM wa_identity WHERE account=$p0 AND generation=$p1 AND phone=$p2",account,generation,phone)==1)
            return Blocked("self");
        int customer=Assistant.Customer(sql,phone);
        if(customer==0)
        {
            if(!Assistant.UnmatchedNumber(sql,phone))
            {
                if(!details)return Blocked("ownership");
                if(Maintenance.IsExcluded(sql,phone))return Blocked("excluded");
                if(sql.Id("SELECT 1 FROM ws_customer WHERE phone=$p0 AND archived=0",phone)==0 &&
                    sql.Id("SELECT 1 FROM ws_customer WHERE phone=$p0 AND archived=1",phone)==1)
                    return Blocked("archived");
                return Blocked("ownership");
            }
            long portraitId=Workspace.WaitingPortraitId(sql,account,phone);
            if(!details)return new {status="waiting",portraitId};
            long pending=sql.Id("""
                SELECT count(*) FROM as_pending INDEXED BY as_waiting
                WHERE phone=$p0 AND account=$p1 AND message IS NULL
                """,phone,account);
            return new {status="waiting",portraitId,pending};
        }
        return sql.Rows("""
            SELECT c.name,c.city,c.job,c.years,coalesce(t.id,0),c.version,
                coalesce(p.avatar_data,'')<>'',coalesce(p.channel,''),c.group_name
            FROM ws_customer c LEFT JOIN ws_thread t ON t.customer=c.id AND t.account=$p1
            LEFT JOIN crm_profile p ON p.customer=c.id WHERE c.id=$p0
            """,r=>new {status="matched",customerId=customer,name=r.GetString(0),city=r.GetString(1),
                job=r.GetString(2),years=r.GetString(3),threadId=r.GetInt32(4),version=r.GetInt32(5),hasPhoto=r.GetBoolean(6),
                channel=r.GetString(7),groupName=r.GetString(8)},customer,account).Single();
    }
}
