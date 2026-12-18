using System.Text.Json;

namespace Nexus;

internal sealed partial class DeviceImport
{
    sealed partial class Job
    {
        // Device control events can precede the original. The serialized key includes peer and direction.
        readonly Dictionary<string,(WahaClient.Message Row,string? Connection,long Expires)> earlyChanges=new();

        bool HandleChange(ModuleDb sql,string peer,string external,WahaClient.Message message)
        {
            if(ApplyChange(sql,peer,external,message))return true;
            // WAHA can supply a complete edited row on first capture. A control event alone is never a message.
            if(direct==null && message.Change=="edit")return false;
            long now=Environment.TickCount64;
            if(earlyChanges.TryGetValue(message.Id,out var old) && old.Connection==direct?.Connection && old.Expires>now &&
                (old.Row.Change=="revoke" || message.Change=="edit" && old.Row.ChangedAt>=message.ChangedAt))return true;
            if(earlyChanges.Count>=128)earlyChanges.Remove(earlyChanges.Keys.First());
            earlyChanges[message.Id]=(message,direct?.Connection,now+30000);
            return true;
        }

        public void ApplyEarlyChange(ModuleDb sql,string peer,string external,string id)
        {
            if(earlyChanges.Remove(id,out var early) && early.Expires>Environment.TickCount64 &&
                early.Connection==direct?.Connection)ApplyChange(sql,peer,external,early.Row);
            if(earlyReactions.Count==0)return;
            foreach(bool mine in (ReadOnlySpan<bool>)[false,true])
                if(earlyReactions.Remove((id,mine),out var item) && item.Expires>Environment.TickCount64 &&
                    item.Connection==direct?.Connection && external=="wa:"+id)
                    ApplyReaction(sql,peer,external,id.StartsWith("true_",StringComparison.Ordinal),item.Row);
        }

        bool ApplyChange(ModuleDb sql,string peer,string external,WahaClient.Message change)
        {
            var row=sql.Rows("""
                SELECT p.id,p.outgoing,coalesce(p.message,0),coalesce(m.thread,0),CASE WHEN p.message IS NULL THEN p.phone ELSE coalesce(c.phone,'') END,
                    coalesce(v.kind,''),coalesce(v.changed_at,0),coalesce(v.preserved,0),
                    EXISTS(SELECT 1 FROM as_meta WHERE message=p.message AND attachment IS NOT NULL)
                    OR EXISTS(SELECT 1 FROM wa_waiting_media WHERE pending=p.id),
                    EXISTS(SELECT 1 FROM wa_delivery WHERE message=p.message AND phase='observed' AND ack BETWEEN 1 AND 4)
                FROM as_pending p LEFT JOIN ws_message m ON m.id=p.message AND m.outgoing=p.outgoing
                LEFT JOIN ws_thread t ON t.id=m.thread AND t.account=p.account
                LEFT JOIN ws_customer c ON c.id=t.customer LEFT JOIN wa_change v ON v.pending=p.id
                WHERE p.account=$p0 AND p.phone=$p1 AND p.external=$p2
                """,r=>new {pending=r.GetInt64(0),outgoing=r.GetBoolean(1),id=r.GetInt32(2),thread=r.GetInt32(3),
                    phone=r.GetString(4),kind=r.GetString(5),at=r.GetInt64(6),preserved=r.GetBoolean(7),
                    file=r.GetBoolean(8),observed=r.GetBoolean(9)},Account,peer,external).SingleOrDefault();
            if(row==null)return false;
            if(row.phone!=peer || row.outgoing!=change.FromMe || row.kind=="revoke" ||
                change.Change=="edit" && (row.file || row.at>=change.ChangedAt))return true;
            // An unverified bare import ID is not a platform identity.
            if(external!="wa:"+change.Id && external!=change.Id &&
                external!=change.Id.Replace("@c.us_","@s.whatsapp.net_",StringComparison.Ordinal) && !row.observed)return true;
            string access=row.id==0?"pending":Assistant.SelectionAccess(sql,row.thread,JsonSerializer.SerializeToElement(new[]{row.id}));
            if(access=="cleared")return true;
            bool preserve=row.preserved || access=="evidence";
            sql.Exec("""
                INSERT INTO wa_change(pending,kind,changed_at,preserved) VALUES($p0,$p1,$p2,$p3)
                ON CONFLICT(pending) DO UPDATE SET kind=$p1,changed_at=$p2,preserved=$p3
                """,row.pending,change.Change,change.ChangedAt,preserve);
            if(change.Change=="revoke")sql.Exec("""
                DELETE FROM wa_reaction WHERE pending=$p0;
                DELETE FROM wa_waiting_media WHERE pending=$p0;
                """,row.pending);
            if(change.FromMe || change.Change=="revoke")sql.Exec("""
                DELETE FROM wa_delivery WHERE account=$p0 AND peer=$p1 AND digest GLOB $p2 AND phase IN ('sending','unknown')
                    AND ($p3='revoke' OR operation GLOB 'edit:*')
                """,Account,peer,Workspace.ChangeMarker(row.pending,change.Change=="revoke"?null:change.Body),change.Change);
            if(preserve)return true;
            string body=change.Change=="revoke"?"[消息已撤回]":change.Body;
            if(row.id==0)sql.Exec("UPDATE as_pending SET body=$p1 WHERE id=$p0",row.pending,body);
            else
            {
                sql.Exec("UPDATE ws_message SET body=$p1,translation='' WHERE id=$p0",row.id,body);
                if(change.Change=="revoke")sql.Exec("DELETE FROM as_meta WHERE message=$p0",row.id);
            }
            return true;
        }
    }
}
