using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

// The source database is immutable for the lifetime of this reader. List only
// identities and counts. Fetch text solely for a conversation in that list.
internal sealed class LegacyChats(bool includeMedia=false)
{
    internal sealed record Chat(string Account,string Thread,string Phone,int Count);
    internal sealed record Line(string External,string Stamp,string Direction,string Body,string Issue="",long MediaId=0);

    // Keep only ordered SQLite row numbers. Every page then needs at most 200
    // indexed reads, without rechecking or sorting the entire transcript.
    sealed record Index(string Account,string Thread,string Phone,long[] Rows);
    readonly Dictionary<Chat,long[]> allowed=[];
    bool oldWs;

    const string WsMessages="""
        FROM main.message m
        WHERE m.deleted_at='' AND m.deleted_scope='' AND m.body<>''
          AND m.status IN ('','sent','delivered','read')
          AND ((m.source_id NOT LIKE 'WS-MEDIA/%' AND NOT EXISTS(SELECT 1 FROM main.private_media WHERE message_id=m.id))
               OR ($p0 AND m.source_id GLOB 'WS-MEDIA/?*' AND m.source_id NOT LIKE '%@g.us%'))
          AND NOT EXISTS(SELECT 1 FROM main.cleared_message WHERE message_id=m.id)
        """;

    const string ZhikeMessages="""
        FROM main.ws_messages m
        WHERE m.original_text<>'' AND CASE WHEN json_valid(m.data_json) THEN
          json_type(m.data_json)='object'
          AND coalesce(m.data_json->>'$.source','') NOT IN ('ws-list-preview','ws-list-discovery')
          AND coalesce(m.data_json->>'$.previewOnly',0)=0
          AND coalesce(m.data_json->>'$.isGroup',0)=0 AND coalesce(m.data_json->>'$.vipGroup',0)=0
          AND coalesce(m.data_json->>'$.conversationType','direct')='direct'
          AND coalesce(m.data_json->>'$.messageType','text') IN ('text','chat')
          AND coalesce(m.data_json->>'$.hasMedia',0)=0 AND m.data_json->>'$.media' IS NULL
          AND m.data_json->>'$.attachment' IS NULL AND m.data_json->>'$.groupJid' IS NULL
          AND m.data_json->>'$.retentionClearedAt' IS NULL AND m.data_json->>'$.deletedAt' IS NULL
          AND coalesce(m.data_json->>'$.deleted',0)=0 AND m.data_json->>'$.duplicateExternalId' IS NULL
        END
        """;

    const string NonDirect="""
        key IN ('externalId','external_id','conversationKey','jid','remoteJid','chatId')
        AND (value LIKE '%@g.us%' OR value LIKE '%@broadcast%' OR value LIKE '%@newsletter%' OR value LIKE 'status@%')
        """;

    static bool Id(string value)=>value.Length is >0 and <=200 && value.Trim()==value && !value.Any(char.IsControl);

    internal List<Chat> List(ModuleDb sql,bool ws)
    {
        oldWs=ws;
        allowed.Clear();
        var source=ws?Ws(sql):Zhike(sql);
        // A direct number, an @c.us JID and an @s.whatsapp.net JID can name the same peer.
        // The original lookup refuses ambiguous aliases, so do not choose or merge one here.
        foreach(var group in source.Where(c=>Id(c.Account) && Id(c.Thread)).GroupBy(c=>(c.Account,c.Phone.TrimStart('+'))))
        {
            var entry=group.First();
            if(group.Count()==1 && entry.Rows.Length>0)
                allowed.Add(new(entry.Account,entry.Thread,entry.Phone,entry.Rows.Length),entry.Rows);
        }
        return allowed.Keys.OrderBy(c=>c.Account,StringComparer.Ordinal).ThenBy(c=>c.Phone,StringComparer.Ordinal).ToList();
    }

    IEnumerable<Index> Ws(ModuleDb sql)
    {
        LegacyWs.Check(sql,"message","disabled_account","inbox_group_account","private_media","cleared_message");
        return sql.Rows($"""
            SELECT account,phone,json_group_array(id) FROM (
              SELECT m.account,m.phone,m.id {WsMessages}
              AND EXISTS(SELECT 1 FROM main.account WHERE name=m.account AND kind='普通 WS')
              AND NOT EXISTS(SELECT 1 FROM main.disabled_account WHERE name=m.account)
              AND NOT EXISTS(SELECT 1 FROM main.inbox_group_account WHERE account=m.account)
              AND NOT EXISTS(SELECT 1 FROM main.excluded WHERE phone=m.phone)
              AND NOT EXISTS(SELECT 1 FROM main.customer c JOIN main.archived a ON a.customer_id=c.id WHERE c.phone=m.phone)
              ORDER BY m.account,m.phone,m.at,m.id
            ) GROUP BY account,phone
            """,r=>new Index(r.GetString(0),r.GetString(1),r.GetString(1),JsonSerializer.Deserialize<long[]>(r.GetString(2))!),includeMedia)
            .Where(c=>LegacyWs.OriginalPhone(c.Phone,c.Phone)!=null);
    }

    static IEnumerable<Index> Zhike(ModuleDb sql)
    {
        LegacyZhike.Check(sql);
        if(sql.Id("""
            SELECT count(*) FROM pragma_table_list WHERE schema='main' AND type='table'
              AND name IN ('ws_accounts','ws_conversations','ws_messages')
            """)!=3)throw new InvalidDataException("知客私聊资料表不完整。");

        var blocked=sql.Rows("""
            SELECT phone FROM main.ws_group_exclusions
            UNION ALL SELECT canonical_phone FROM main.crm_identity_conflicts WHERE status='open'
            UNION ALL SELECT phone_normalized FROM main.customers WHERE deleted<>0
            """,r=>r.GetString(0)).ToHashSet();
        var rows=sql.Rows($"""
            SELECT c.account_id,c.id,c.external_id,c.customer_id,p.phone_normalized,c.data_json->>'$.conversationType',
                (SELECT json_group_array(row_id) FROM (
                    SELECT m.rowid row_id {ZhikeMessages} AND m.account_id=c.account_id AND m.conversation_id=c.id
                    ORDER BY m.created_at,m.order_no,m.id))
            FROM main.ws_conversations c JOIN main.ws_accounts a ON c.account_id=a.id
            LEFT JOIN main.customers p ON p.id=c.customer_id
            WHERE a.purpose='ordinary' AND a.enabled=1
              AND CASE WHEN json_valid(c.data_json) THEN
                json_type(c.data_json)='object' AND coalesce(c.data_json->>'$.conversationType','direct')='direct'
                AND coalesce(c.data_json->>'$.isGroup',0)=0 AND coalesce(c.data_json->>'$.vipGroup',0)=0
                AND c.data_json->>'$.retentionClearedAt' IS NULL AND c.data_json->>'$.groupJid' IS NULL
                AND NOT EXISTS(SELECT 1 FROM json_each(c.data_json) WHERE {NonDirect})
              END
              AND NOT EXISTS(SELECT 1 FROM main.customer_merges WHERE duplicate_id=c.customer_id AND status='committed')
              AND c.customer_id NOT IN (SELECT ids.value FROM main.crm_identity_conflicts f,json_each(f.customer_ids_json) ids
                  WHERE f.status='open' AND ids.type='text')
            """,r=>new { account=r.GetString(0),id=r.GetString(1),peer=r.GetString(2),customer=r.GetString(3),
                phone=r[4] as string,declared=r[5] as string,messages=JsonSerializer.Deserialize<long[]>(r.GetString(6))! });
        foreach(var row in rows)
        {
            // Titles, manually assigned customer numbers and @lid are not identity evidence.
            var jid=Regex.Match(row.peer,@"\A([1-9][0-9]{7,14})(?::[0-9]+)?@(?:c\.us|s\.whatsapp\.net)\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
            var phone=jid.Success?"+"+jid.Groups[1].Value:row.peer;
            if(!jid.Success && (row.declared!="direct" || !Regex.IsMatch(phone,@"\A\+?[0-9]{8,15}\z")))continue;
            var key=LegacyZhike.Key(phone);
            if(blocked.Contains(key) || row.customer!="" && row.phone!=key)continue;
            yield return new(row.account,row.id,phone,row.messages);
        }
    }

    internal List<Line> Read(ModuleDb sql,bool ws,Chat chat,int offset,int limit,bool linked=false)
    {
        if(ws!=oldWs || !allowed.TryGetValue(chat,out var ids))throw new InvalidOperationException("请重新选择原库会话。");
        // Web captures can have an observation time even when the sent time is unknown.
        // Never substitute it for when the message was written.
        var query=ws?"""
            SELECT m.source_id,m.at,m.direction,
                CASE WHEN $p3 OR m.source_id NOT GLOB 'WS-MEDIA/*' THEN m.body END,m.id
            FROM json_each($p2) e CROSS JOIN main.message m ON m.id=e.value
            WHERE m.account=$p0 AND m.phone=$p1 ORDER BY e.key
            """:$"""
            SELECT m.id,
                CASE WHEN m.data_json->>'$.sentAtKnown'=0 OR m.data_json->>'$.timestampSource'='unparsed' THEN ''
                     WHEN m.data_json->>'$.source'='ws-webview2' THEN m.data_json->>'$.sentAt'
                     ELSE coalesce(m.data_json->>'$.sentAt',m.created_at) END,
                m.direction,m.original_text,m.data_json->>'$.source',m.data_json->>'$.directionSource',m.external_id,
                EXISTS(SELECT 1 FROM json_each(m.data_json)
                    WHERE (key='canonicalExternalMessageId' AND value IS NOT m.external_id)
                       OR ({NonDirect}))
            FROM json_each($p2) e CROSS JOIN main.ws_messages m ON m.rowid=e.value
            WHERE m.account_id=$p0 AND m.conversation_id=$p1 ORDER BY e.key
            """;
        var page=ids.AsSpan(offset,Math.Min(limit,ids.Length-offset)).ToArray();
        return sql.Rows(query,r=>Message(r,ws,chat.Phone),chat.Account,chat.Thread,JsonSerializer.Serialize(page),includeMedia && linked);
    }

    // Read only one blob at a time from the immutable backup. No external paths or URLs.
    internal (string Name,byte[] Data,string Body)? Media(ModuleDb sql,long id,string body="")
    {
        if(!includeMedia || !oldWs || id<=0)return null;
        var file=sql.Rows("""
            SELECT name,mime,payload,kind FROM main.private_media WHERE message_id=$p0
              AND kind IN ('image','audio','document') AND typeof(payload)='blob'
              AND length(payload) BETWEEN 1 AND 8388608
              AND typeof(name)='text' AND length(name) BETWEEN 1 AND 140
              AND typeof(mime)='text' AND length(mime) BETWEEN 1 AND 120
            """,r=>new {name=r.GetString(0),mime=r.GetString(1),data=(byte[])r[2],kind=r.GetString(3)},id).SingleOrDefault();
        if(file==null)return null;
        var name=WahaClient.MediaName(file.name,file.mime);
        if(name=="" || !WahaClient.ValidMedia(file.data,name))return null;
        // WS prepended a generated label to the caption. The new chat shows the file separately.
        var label=(file.kind switch {"image"=>"图片","audio"=>"语音",_=>"文件"})+" · "+file.name;
        if(body==label)body="[附件]";
        else if(body.StartsWith(label+"\n",StringComparison.Ordinal))
        {
            body=body[(label.Length+1)..];
            if(string.IsNullOrWhiteSpace(body))body="[附件]";
        }
        return (name,file.data,body);
    }

    static bool DirectId(string id,string phone,string direction,bool required)
    {
        // Never fall back to an opaque ID when a serialized device ID carries
        // a different peer, a group, or an unverified identity.
        if(!id.StartsWith("true_",StringComparison.OrdinalIgnoreCase) && !id.StartsWith("false_",StringComparison.OrdinalIgnoreCase))
            return !required && !id.Contains('@');
        var peer=Regex.Match(id,@"\A(true|false)_([1-9][0-9]{6,14})(?::[0-9]+)?@(?:c\.us|s\.whatsapp\.net)_[^\s@]+\z",
            RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        return peer.Success && peer.Groups[2].Value==phone.TrimStart('+') &&
            peer.Groups[1].Value.Equals("true",StringComparison.OrdinalIgnoreCase)==(direction=="回复");
    }

    static bool Consistent(SqliteDataReader r,string phone,string direction)
    {
        // Zhike can repair an external ID when later capture proves the direction.
        // Use it only as evidence. The primary message ID stays stable across backups.
        var external=r[6] as string;
        var evidence=r[5] as string;
        bool required=r[4] as string=="ordinary-linked-history" || evidence is "data-id-incoming" or "data-id-outgoing";
        if(r.GetBoolean(7) || external==null || external!="" && !Id(external) || !DirectId(external,phone,direction,required))return false;
        return evidence switch {
            null or ""=>true,
            "class-message-in" or "data-id-incoming" or "icon-tail-in" or "palette-incoming"
                or "geometry-align-incoming" or "geometry-left"=>direction=="来信",
            "class-message-out" or "data-id-outgoing" or "icon-tail-out" or "palette-outgoing"
                or "geometry-align-outgoing" or "geometry-right"=>direction=="回复",
            _=>false
        };
    }

    static Line Message(SqliteDataReader r,bool ws,string phone)
    {
        var external=r[0] as string??"";
        var direction=(ws,r[2] as string) switch {
            (true,"收件") or (false,"receive")=>"来信",
            (true,"发件") or (false,"send")=>"回复",
            _=>""
        };
        if(!Id(external))return new("","","","","原消息编号无效");
        bool media=ws && external.StartsWith("WS-MEDIA/",StringComparison.Ordinal);
        var key=media?external[9..]:ws && external.StartsWith("WS-CHAT/",StringComparison.Ordinal)?external[8..]:external;
        if(direction=="" || !(ws?DirectId(key,phone,direction,false):Consistent(r,phone,direction)))
            return new("","","","","原会话或消息方向不明确");
        if(!DateTimeOffset.TryParseExact(r[1] as string,
            ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'","yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"],
            CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var time))
            return new(external,"",direction,"","无法核实原消息时间");
        var stamp=time.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
        if(media && r.IsDBNull(3))return new(external,stamp,direction,"","请先为此号码关联唯一客户，再迁移附件");
        if(r[3] is not string body || string.IsNullOrWhiteSpace(body) || body.Length>16000 || body.Contains('\0'))
            return new(external,stamp,direction,"","原文为空、格式不符或超过 16000 个字符");
        if(media && r.GetInt64(4)<=0)return new(external,stamp,direction,"","原附件编号无效");
        return new(external,stamp,direction,body,MediaId:media?r.GetInt64(4):0);
    }
}
