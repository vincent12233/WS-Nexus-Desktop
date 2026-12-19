using System.Text.Json;

namespace Nexus;

public static partial class Workspace
{
    // A private photo belongs either to an existing customer or to one pending
    // conversation on the current assistant binding. Never create a customer here.
    internal sealed record PortraitTarget(string Peer,long Thread,long Customer,long Version,
        bool Name=false,bool Photo=true);

    // A user who changed a name back to the number deliberately chose that label.
    internal const string MissingName = """
        c.name IN ('',c.phone) AND NOT EXISTS(
            SELECT 1 FROM crm_history h WHERE h.customer=c.id
            AND CASE WHEN json_valid(h.detail) THEN h.detail->>'$.name[0]' END<>'')
        """;

    const string MissingPortrait = """
        c.avatar IS NULL AND coalesce(p.avatar_data,'')='' AND coalesce(p.locked,0)=0
        AND NOT EXISTS(SELECT 1 FROM crm_history h WHERE h.customer=c.id AND h.verb='更换头像')
        """;

    static PortraitTarget? LinkedPortraitTarget(ModuleDb sql,string account,string peer,bool photo=true,bool name=false) =>
        sql.Rows($"""
            SELECT t.id,c.id,c.version,($p3 AND {MissingName}),($p2 AND {MissingPortrait})
            FROM ws_customer c JOIN ws_thread t ON t.customer=c.id
            LEFT JOIN crm_profile p ON p.customer=c.id
            WHERE t.account=$p0 AND c.phone=$p1 AND {Assistant.EligiblePhone}
              AND {Assistant.UniqueProfile} AND coalesce(p.locked,0)=0
            """,r=>new PortraitTarget(peer,r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),
                r.GetBoolean(3),r.GetBoolean(4)),account,peer,photo,name).SingleOrDefault(t=>t.Name || t.Photo);

    internal static PortraitTarget? MissingConversationPortrait(ModuleDb sql,string account,string peer,bool photo=true,bool name=false)
    {
        var linked=LinkedPortraitTarget(sql,account,peer,photo,name);
        if(linked!=null)return linked;
        if(!photo || !Assistant.UnmatchedNumber(sql,peer) ||
            sql.Id("SELECT 1 FROM wa_waiting_portrait WHERE account=$p0 AND peer=$p1",account,peer)!=0 ||
            WaitingLast(sql,account,peer)==0 && !HasDirectory(sql,account,peer))return null;
        return new(peer,0,0,0);
    }

    static void FillPortrait(ModuleDb sql,PortraitTarget target,string photo,bool versionAdvanced)
    {
        // A synchronous link or a combined name update already advanced the version.
        if(!versionAdvanced)sql.Exec("UPDATE ws_customer SET version=version+1 WHERE id=$p0",target.Customer);
        sql.Exec("""
            INSERT INTO crm_profile(customer,raw_phone,avatar_data) VALUES($p0,$p1,$p2)
            ON CONFLICT(customer) DO UPDATE SET avatar_data=excluded.avatar_data
            """,target.Customer,target.Peer,photo);
        sql.Exec("INSERT INTO crm_history(customer,verb,detail) VALUES($p0,'私聊同步','补齐会话头像')",target.Customer);
    }

    // Call only with the revalidated target, inside the receiver's write transaction.
    internal static void SaveConversationPortrait(ModuleDb sql,string account,long generation,PortraitTarget target,string photo,string name="")
    {
        if(target.Name && target.Customer!=0 && name!="")
        {
            sql.Exec("UPDATE ws_customer SET name=$p1,version=version+1 WHERE id=$p0",target.Customer,name);
            sql.Exec("INSERT INTO crm_history(customer,verb,detail) VALUES($p0,'私聊同步','补齐 WhatsApp 显示名')",target.Customer);
        }
        if(!target.Photo || photo=="")return;
        if(target.Customer!=0)FillPortrait(sql,target,photo,target.Name && name!="");
        else sql.Exec("""
            INSERT INTO wa_waiting_portrait(account,peer,generation,photo) VALUES($p0,$p1,$p2,$p3)
            """,account,target.Peer,generation,photo);
    }

    static void LinkWaitingPortrait(ModuleDb sql,string account,string peer,long generation,long thread)
    {
        if(sql.Scalar("""
            SELECT photo FROM wa_waiting_portrait WHERE account=$p0 AND peer=$p1 AND generation=$p2
            """,account,peer,generation) is not string photo)return;
        if(Assistant.CanReceiveMedia(sql,account,peer) && LinkedPortraitTarget(sql,account,peer) is {} target && target.Thread==thread)
            FillPortrait(sql,target,photo,true);
        // The matched profile (including an intentional blank) is authoritative.
        sql.Exec("DELETE FROM wa_waiting_portrait WHERE account=$p0 AND peer=$p1",account,peer);
    }

    internal const string WaitingPortraitSource = """
        wa_waiting_portrait v JOIN maintenance_account b ON b.code=v.account AND b.generation=v.generation
        AND b.role='assistant' AND b.enabled=1 AND b.scope='all' AND b.binding<>'' AND b.transport<>'deleted'
        JOIN as_auth h ON h.account=v.account AND h.media=1 AND h.archive=1
        AND NOT EXISTS(SELECT 1 FROM crm_excluded WHERE phone IN (v.peer,substr(v.peer,2)))
        AND NOT EXISTS(SELECT 1 FROM ws_customer WHERE phone IN (v.peer,substr(v.peer,2)))
        AND NOT EXISTS(SELECT 1 FROM as_pending WHERE message IS NOT NULL AND phone IN (v.peer,substr(v.peer,2)))
        """;

    internal static long WaitingPortraitId(ModuleDb sql,string account,string peer) =>
        sql.Id($"SELECT v.id FROM {WaitingPortraitSource} WHERE v.account=$p0 AND v.peer=$p1",account,peer);

    static object WaitingPortrait(ModuleDb sql,JsonElement args)
    {
        string account=Text(args,"account",30),peer=Text(args,"phone",24);
        int id=Number(args,"portraitId");
        string? photo=null;
        if(id>0 && Assistant.UnmatchedNumber(sql,peer) && (WaitingLast(sql,account,peer)>0 || HasDirectory(sql,account,peer)))
            photo=sql.Scalar($"""
                SELECT v.photo FROM {WaitingPortraitSource}
                WHERE v.account=$p0 AND v.peer=$p1 AND v.id=$p2
                """,account,peer,id) as string;
        return new {photo=photo??""};
    }
}
