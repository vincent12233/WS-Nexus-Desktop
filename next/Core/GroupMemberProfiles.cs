using System.Text.Json;

namespace Nexus;

public static partial class Groups
{
    // Internal only. A caller cannot submit an arbitrary phone number through the desktop bridge.
    internal sealed record Peer(int GroupId,string Group,string Identity,string Phone);
    internal sealed record ProfileTarget(Peer Peer,int Member,int Customer,int Version,string Stamp,bool Name,bool Photo);

    internal static int SetChannel(ModuleDb sql,int groupId,string channel)=>new Store(sql).SetChannel(groupId,channel);
    internal static int ReconcileRoster(ModuleDb sql,int groupId,string group,WahaClient.GroupMember[] rows) =>
        new Store(sql).ReconcileRoster(groupId,group,rows);
    internal static ProfileTarget? MissingProfile(ModuleDb sql,Peer row)=>new Store(sql).MissingProfile(row);
    internal static (bool Name,bool Photo) CompleteProfile(ModuleDb sql,ProfileTarget expected,string name,string photo)=>
        new Store(sql).CompleteProfile(expected,name,photo);

    sealed partial class Store
    {
        public int SetChannel(int groupId,string channel)
        {
            if(channel=="" || sql.Exec("""
                UPDATE ws_group SET channel=$p2,updated=$p3,version=version+1
                WHERE id=$p0 AND generation=$p1 AND account='' AND watched=1 AND external_id<>'' AND channel=''
                """,groupId,generation,channel,Now())!=1)return 0;
            SyncProfiles(groupId);
            return 1;
        }

        static string ProfileRows=>$"""
            SELECT m.id,c.id,c.version,m.stamp,
                {Workspace.MissingName},
                c.avatar IS NULL AND coalesce(p.avatar_data,'')='' AND NOT EXISTS(
                    SELECT 1 FROM crm_history h WHERE h.customer=c.id AND h.verb='更换头像'),
                m.identity,m.phone
            FROM ws_member m JOIN ws_group g ON g.id=m.group_id JOIN ws_customer c ON c.id=m.customer
            JOIN ws_group_identity i ON i.generation=g.generation AND i.identity=m.identity AND i.phone=m.phone
            LEFT JOIN crm_profile p ON p.customer=c.id
            WHERE g.generation=$p0 AND g.account='' AND g.id=$p1 AND g.external_id=$p2 AND g.watched=1
              AND m.active=1 AND coalesce(p.locked,0)=0 AND {Readable}
            """;

        // A repeated roster may have arrived while a customer was locked. Reapply
        // only the fields from the same verified member, without replaying events.
        public int ReconcileRoster(int groupId,string group,WahaClient.GroupMember[] rows)
        {
            var current=sql.Rows(ProfileRows+"""
                 AND ((c.name IN ('',c.phone) AND m.name NOT IN ('',m.phone))
                    OR (g.channel<>'' AND coalesce(p.channel,'')='')
                    OR ($p3 AND c.avatar IS NULL AND coalesce(p.avatar_data,'')=''))
                """,r=>(Id:r.GetInt64(0),Identity:r.GetString(6),Phone:r.GetString(7)),generation,groupId,group,rows.Any(r=>r.photo!=null))
                .ToDictionary(m=>(m.Identity,m.Phone),m=>m.Id);
            int changed=0;
            using var batch=sql.ReuseCommands();
            foreach(var row in rows)
                if(current.TryGetValue((row.identity,row.phone),out var member))
                    changed+=SyncProfiles(groupId,memberId:member,photo:row.photo??"");
            return changed;
        }

        // Use the same current member, owner and permissions before each remote read
        // and again before saving its response. Never treat a LID as a phone number.
        public ProfileTarget? MissingProfile(Peer row) =>
            sql.Rows(ProfileRows+" AND m.identity=$p3 AND m.phone=$p4",
                r=>new ProfileTarget(row,r.GetInt32(0),r.GetInt32(1),r.GetInt32(2),r.GetString(3),
                    r.GetBoolean(4),r.GetBoolean(5)),generation,row.GroupId,row.Group,row.Identity,row.Phone)
                .SingleOrDefault(t=>t.Name || t.Photo);

        public (bool Name,bool Photo) CompleteProfile(ProfileTarget expected,string name,string photo)
        {
            if(MissingProfile(expected.Peer)!=expected)return (false,false);
            name=expected.Name?WahaClient.GroupLabel(expected.Peer.Phone,name):"";
            photo=expected.Photo?InlinePhoto(photo):"";
            if(name=="" && photo=="")return (false,false);
            if(name!="")sql.Exec("""
                UPDATE ws_member SET name=$p1 WHERE id=$p0 AND name IN ('',phone)
                """,expected.Member,name);
            if(SyncProfiles(expected.Peer.GroupId,memberId:expected.Member,photo:photo)==0)return (false,false);
            return (name!="",photo!="");
        }

        static string PortraitAllowed=>Readable+"""
             AND g.watched=1 AND NOT EXISTS(SELECT 1 FROM maintenance_account a
                LEFT JOIN auto_feed f ON f.account=a.code WHERE a.code='' AND
                (a.role<>'monitor' OR a.enabled=0 OR a.binding='' OR a.scope<>'all' OR a.transport='deleted'
                OR f.paused=1 OR f.generation<>g.generation))
            """;

        // Keep potentially large images out of paged member lists. Re-check the
        // ownership and row version when a visible thumbnail is actually needed.
        public object Portrait(JsonElement args)
        {
            if(args.Int("generation",-1)!=generation)return new {photo=""};
            var photo=sql.Scalar($"""
                SELECT p.avatar_data FROM ws_member m JOIN ws_group g ON g.id=m.group_id
                JOIN ws_customer c ON c.id=m.customer JOIN crm_profile p ON p.customer=c.id
                WHERE g.account='' AND g.generation=$p0 AND g.id=$p1 AND m.id=$p2
                  AND c.id=$p3 AND c.version=$p4 AND {PortraitAllowed}
                """,generation,args.Int("groupId"),args.Int("id"),args.Int("customer"),args.Int("version")) as string;
            return new {photo=photo??""};
        }
    }
}
