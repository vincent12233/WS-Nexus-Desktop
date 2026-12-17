using System.Globalization;
using System.Text;

namespace Nexus;

public static partial class Workspace
{
    internal const string ReactionFields = """
        coalesce((SELECT emoji FROM wa_reaction WHERE pending=p.id AND mine=1),''),
        coalesce((SELECT emoji FROM wa_reaction WHERE pending=p.id AND mine=0),'')
        """;

    internal static bool ValidReaction(string emoji)
    {
        if(emoji=="")return true;
        if(emoji.Length>32 || StringInfo.GetNextTextElementLength(emoji)!=emoji.Length)return false;
        int first=Rune.GetRuneAt(emoji,0).Value;
        return first is >=0x1F000 and <=0x1FAFF or >=0x2190 and <=0x2BFF or 0x00A9 or 0x00AE or
            0x203C or 0x2049 or 0x2122 or 0x2139 or 0x3030 or 0x303D or 0x3297 or 0x3299 ||
            (first is >= '0' and <= '9' or '#' or '*' && emoji.EndsWith('\u20e3'));
    }
}

internal sealed partial class DeviceImport
{
    sealed partial class Job
    {
        // A reaction can arrive before its original. Keep the two authors independent.
        readonly Dictionary<(string Id,bool Mine),(WahaClient.Reaction Row,string? Connection,long Expires)> earlyReactions=new();

        void ObserveOriginal(ModuleDb sql,string peer,string external,WahaClient.Message message)
        {
            // A manual import may have the same ID format. Only a device read proves an incoming target.
            if(external=="wa:"+message.Id)
                sql.Exec("""
                    INSERT OR IGNORE INTO wa_incoming(pending)
                    SELECT id FROM as_pending WHERE account=$p0 AND phone=$p1 AND external=$p2 AND outgoing=$p3
                    """,Account,peer,external,message.FromMe);
            ReceiveReactions(sql,peer,external,message);
            ApplyEarlyChange(sql,peer,external,message.Id);
        }

        void ReceiveReactions(ModuleDb sql,string peer,string external,WahaClient.Message message)
        {
            if(message.Reactions==null || external!="wa:"+message.Id)return;
            foreach(var reaction in message.Reactions)
            {
                if(!Workspace.ValidReaction(reaction.Emoji) || reaction.At<1_230_768_000_000 ||
                    reaction.At>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+86400000)continue;
                if(ApplyReaction(sql,peer,external,message.FromMe,reaction))continue;
                var key=(message.Id,reaction.Mine);
                long now=Environment.TickCount64;
                if(earlyReactions.TryGetValue(key,out var old) && old.Connection==direct?.Connection && old.Expires>now &&
                    (old.Row.At>reaction.At || old.Row.At==reaction.At && reaction.Emoji!=""))continue;
                if(earlyReactions.Count>=128)earlyReactions.Remove(earlyReactions.Keys.First());
                earlyReactions[key]=(reaction,direct?.Connection,now+30000);
            }
        }

        bool ApplyReaction(ModuleDb sql,string peer,string external,bool outgoing,WahaClient.Reaction row)
        {
            var pending=sql.Scalar("""
                SELECT p.id FROM as_pending p LEFT JOIN ws_message m ON m.id=p.message AND m.outgoing=p.outgoing
                LEFT JOIN ws_thread t ON t.id=m.thread AND t.account=p.account
                LEFT JOIN ws_customer c ON c.id=t.customer
                WHERE p.account=$p0 AND p.phone=$p1 AND p.external=$p2 AND p.outgoing=$p3
                    AND (p.message IS NULL OR c.phone=p.phone)
                    AND (EXISTS(SELECT 1 FROM wa_incoming WHERE pending=p.id) OR
                        (p.outgoing AND EXISTS(SELECT 1 FROM wa_delivery WHERE message=p.message
                            AND (phase='sent' OR (phase='observed' AND ack BETWEEN 1 AND 4)))))
                    AND NOT EXISTS(SELECT 1 FROM wa_change WHERE pending=p.id AND kind='revoke')
                    AND NOT EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=p.message)
                """,Account,peer,external,outgoing);
            if(pending is not long id)return false;
            // Keep an empty value as a tombstone. Replaying a history page must not restore a removed emoji.
            if(sql.Exec("""
                INSERT INTO wa_reaction(pending,mine,emoji,at) VALUES($p0,$p1,$p2,$p3)
                ON CONFLICT(pending,mine) DO UPDATE SET emoji=$p2,at=$p3
                WHERE at<$p3 OR (at=$p3 AND $p2='' AND emoji<>'')
                """,id,row.Mine,row.Emoji,row.At)!=0 && row.Mine)
                sql.Exec("""
                    DELETE FROM wa_delivery WHERE account=$p0 AND peer=$p1 AND digest=$p2
                        AND operation GLOB 'react:*' AND phase IN ('sending','unknown')
                        AND stamp<=strftime('%Y-%m-%d %H:%M:%f',$p3/1000.0,'unixepoch','localtime')
                """,Account,peer,Workspace.ChangeMarker(id,row.Emoji),row.At);
            return true;
        }
    }
}
