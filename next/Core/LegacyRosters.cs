using System.Globalization;
using System.Text.RegularExpressions;

namespace Nexus;

// A roster is an observation, never a join event or a claim of complete coverage.
internal sealed class LegacyRosters
{
    internal sealed record Group(string Key,string Title,int Count);
    string account="";
    bool oldWs;
    readonly HashSet<Group> available=[];

    // Reproduce CrmDeviceRoster.group_roster from tables only. A linked member takes
    // precedence over a second device copy, including a later departure.
    static readonly string Ws=$"""
        WITH entries(gid,identity,phone,name,role,stamp,raw,owner) AS (
            SELECT m.group_id,'',c.phone,c.name,'',m.at,c.raw,c.id
            FROM main.member m JOIN main.customer c ON c.id=m.customer_id
            WHERE m.account=$p0 AND m.present=1 AND NOT EXISTS(
                SELECT 1 FROM main.device_roster r WHERE r.account=m.account AND r.group_id=m.group_id
                AND r.phone=c.phone AND r.present=0 AND r.at>=m.at)
            UNION ALL
            SELECT r.group_id,r.identity,r.phone,'','',r.at,coalesce(c.raw,r.phone),c.id
            FROM main.device_roster r LEFT JOIN main.customer c ON c.phone=r.phone
            WHERE r.account=$p0 AND r.present=1 AND r.phone<>''
              AND NOT EXISTS(SELECT 1 FROM main.member m WHERE m.account=r.account AND m.group_id=r.group_id AND m.customer_id=c.id)
              AND NOT EXISTS(SELECT 1 FROM main.identity_conflict x WHERE x.account=r.account AND x.identity=r.identity)
              AND NOT EXISTS(SELECT 1 FROM main.identity_map x WHERE x.account=r.account AND x.identity=r.identity AND x.phone<>r.phone)
        ), roster AS (
            SELECT e.*,t.title FROM entries e JOIN main.group_title t ON t.account=$p0 AND t.group_id=e.gid
            WHERE NOT EXISTS(SELECT 1 FROM main.archived WHERE customer_id=e.owner)
              AND NOT EXISTS(SELECT 1 FROM main.excluded WHERE phone IN {Maintenance.ExclusionKeys("e.phone")})
              AND NOT EXISTS(SELECT 1 FROM main.group_exclusion WHERE account=$p0 AND phone IN {Maintenance.ExclusionKeys("e.phone")})
              AND NOT EXISTS(SELECT 1 FROM main.group_lifecycle WHERE account=$p0 AND group_id=e.gid AND enabled=0)
              AND NOT EXISTS(SELECT 1 FROM main.preference WHERE name='ws.groups.watch/'||$p0||'/'||e.gid AND value='')
              AND (NOT EXISTS(SELECT 1 FROM main.preference WHERE name='ws.monitor.full/'||$p0)
                  OR EXISTS(SELECT 1 FROM main.monitor_joined WHERE account=$p0 AND group_id=e.gid))
        )
        """;

    // Native monitoring stores the observation in ws_group_members. The relationship
    // ledger can veto it, but its last event time cannot replace the observation time.
    static readonly string Zhike=$"""
        WITH targets AS (
            SELECT t.group_jid,coalesce(nullif(c.group_name,''),t.group_name) title
            FROM main.ws_group_monitor_targets t
            JOIN main.ws_group_monitor_profiles p ON p.id=t.profile_id AND p.account_id=t.account_id
            LEFT JOIN main.ws_group_catalog c ON c.account_id=t.account_id AND c.group_jid=t.group_jid
            WHERE t.account_id=$p0 AND p.enabled=1 AND t.enabled=1 AND (c.group_jid IS NULL OR c.status='active')
            GROUP BY t.group_jid HAVING count(DISTINCT coalesce(nullif(c.group_name,''),t.group_name))=1
        ), roster AS (
            SELECT m.group_jid gid,m.member_jid identity,m.member_phone phone,m.display_name name,m.role,
                m.last_seen_at stamp,'' raw,c.id owner,t.title
            FROM main.ws_group_members m JOIN targets t ON t.group_jid=m.group_jid
            LEFT JOIN main.customer_group_memberships l ON l.account_id=m.account_id AND l.group_jid=m.group_jid
                AND l.member_jid=m.member_jid
            LEFT JOIN main.customers c ON c.phone_normalized=m.member_phone AND c.deleted=0
            WHERE m.account_id=$p0 AND m.source='ws-native-group-monitor' AND m.status='active'
              AND m.manual_locked=0 AND m.member_jid<>'' AND m.member_phone<>''
              AND (l.member_jid IS NULL OR (l.status='在群' AND l.manual_locked=0 AND l.review_reason=''
                  AND l.member_phone=m.member_phone AND (l.customer_id='' OR l.customer_id=c.id)))
              AND NOT EXISTS(SELECT 1 FROM main.ws_group_exclusions WHERE phone IN {Maintenance.ExclusionKeys("m.member_phone")})
              AND m.member_phone NOT IN (SELECT canonical_phone FROM main.crm_identity_conflicts WHERE status='open')
              AND (c.id IS NOT NULL OR m.member_phone NOT IN (SELECT phone_normalized FROM main.customers WHERE deleted<>0))
        )
        """;

    internal List<Group> List(ModuleDb sql,bool ws,string monitor)
    {
        available.Clear();
        account=monitor;
        oldWs=ws;
        if(ws)
        {
            LegacyWs.Check(sql,"member","device_roster","group_title","group_lifecycle","monitor_joined",
                "disabled_account","inbox_group_account","group_exclusion","identity_conflict","identity_map");
            if(Regex.IsMatch(monitor,@"\A(?:客服群专席|VIP群专席)(?: #[0-9]+)?\z") || sql.Id("""
                SELECT 1 FROM main.account WHERE name=$p0 AND kind='专用 WS'
                  AND NOT EXISTS(SELECT 1 FROM main.disabled_account WHERE name=$p0)
                  AND NOT EXISTS(SELECT 1 FROM main.inbox_group_account WHERE account=$p0)
                """,monitor)!=1)return [];
        }
        else
        {
            LegacyZhike.Check(sql);
            if(sql.Id("""
                SELECT count(*) FROM pragma_table_list WHERE schema='main' AND type='table' AND name IN
                  ('ws_accounts','ws_group_members','customer_group_memberships','ws_group_catalog',
                   'ws_group_monitor_targets','ws_group_monitor_profiles')
                """)!=6)throw new InvalidDataException("知客群组名册资料表不完整。");
            if(sql.Id("SELECT 1 FROM main.ws_accounts WHERE id=$p0 AND purpose='group-monitor' AND enabled=1",monitor)!=1)return [];
        }
        var groups=sql.Rows((ws?Ws:Zhike)+" SELECT gid,title,count(*) FROM roster GROUP BY gid,title ORDER BY gid",
            r=>new Group(r[0] as string??"",(r[1] as string??"").Trim(),r.GetInt32(2)),monitor);
        groups.RemoveAll(g=>!GroupsCatalog.GroupId(g.Key) || g.Title.Length is 0 or >120 || g.Title.Any(char.IsControl));
        available.UnionWith(groups);
        return groups;
    }

    internal List<Dictionary<string,object>> Read(ModuleDb sql,bool ws,Group group)
    {
        if(oldWs!=ws || !available.Contains(group) || group.Count is <1 or >10000)
            throw new InvalidOperationException("请重新选择已核对的群组名册。");
        var records=sql.Rows((ws?Ws:Zhike)+"""
             SELECT identity,phone,name,role,stamp,raw,owner FROM roster WHERE gid=$p1 ORDER BY phone,identity
            """,r=>new {identity=r[0] as string??"",phone=r[1] as string??"",name=r[2] as string??"",
                role=r[3] as string??"",time=r[4] as string,raw=r[5] as string??"",owner=r[6] as string},account,group.Key);
        if(records.Count!=group.Count)throw new InvalidDataException("群组名册记录数有变化，请重新选择。");
        var owners=ws?null:LegacyZhike.Owners(sql,records.Select(r=>r.owner).OfType<string>());
        var rows=new List<Dictionary<string,object>>(records.Count);
        foreach(var r in records)
        {
            string issue="",stamp="",phone=r.phone;
            if(ws && (LegacyWs.OriginalPhone(r.raw,r.phone)==null ||
                r.identity!="" && r.identity!=r.phone[1..]+"@s.whatsapp.net" && !Regex.IsMatch(r.identity,@"\A[0-9]{1,22}@lid\z")))
                issue="旧 WS 成员编号、原始号码与标准号码不符。";
            if(!ws && r.owner!=null)
            {
                if(!owners!.TryGetValue(r.owner,out var owner) || !owner.TryGetValue("phone",out var raw))
                    issue="原客户已停用、被排除或号码有冲突。";
                else phone=Registry.PhoneKey(raw.Replace(".",""));
            }
            // Zhike's native collector writes the normalized digits to both columns.
            // An opaque @lid cannot supply digits, even if a manual mapping exists elsewhere.
            if(!ws && (r.identity!=r.phone || !Regex.IsMatch(r.phone,@"\A[0-9]{8,15}\z") ||
                LegacyZhike.Key(r.phone)!=r.phone || Registry.PhoneError(phone)!="" || phone.Length>48))
                issue="知客成员编号与号码不符，请核对。";
            if(r.identity.Length>180 || r.name.Length>120 || r.identity.Any(char.IsControl) || r.name.Any(char.IsControl))
                issue="成员编号或名称格式不符。";
            if(!DateTimeOffset.TryParseExact(r.time,["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'","yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"],
                CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var time) ||
                time<=DateTimeOffset.UnixEpoch || time>DateTimeOffset.UtcNow)
                issue="无法核实原名册观察时间。";
            else if(issue=="") stamp=time.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
            rows.Add(new(){
                ["accountId"]=account,["legacy"]=true,["group"]=group.Key,["title"]=group.Title,
                ["identity"]=issue==""?r.identity:"",["phone"]=issue==""?phone:"",["name"]=issue==""?r.name:"",
                ["role"]=r.role is "admin" or "owner" or "member"?r.role:"",["stamp"]=stamp,["issue"]=issue
            });
        }
        return rows;
    }
}
