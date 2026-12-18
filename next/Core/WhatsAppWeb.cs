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
        try
        {
            var context=JsonSerializer.SerializeToUtf8Bytes(new {purpose="whatsapp-web-v1",account,binding});
            return Convert.ToHexString(HMACSHA256.HashData(owner,context));
        }
        finally { CryptographicOperations.ZeroMemory(owner); }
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
        if(sql.Id("SELECT 1 FROM wa_identity WHERE account=$p0 AND generation=$p1 AND phone=$p2",account,generation,phone)==1)
            return new {status="blocked"};
        int customer=Assistant.Customer(sql,phone);
        if(customer==0)return new {status=Assistant.UnmatchedNumber(sql,phone)?"waiting":"blocked"};
        return sql.Rows("""
            SELECT c.name,c.city,c.job,c.years,coalesce(t.id,0)
            FROM ws_customer c LEFT JOIN ws_thread t ON t.customer=c.id AND t.account=$p1
            WHERE c.id=$p0
            """,r=>new {status="matched",customerId=customer,name=r.GetString(0),city=r.GetString(1),
                job=r.GetString(2),years=r.GetString(3),threadId=r.GetInt32(4)},customer,account).Single();
    }
}
