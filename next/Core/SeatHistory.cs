using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Nexus;

// Group TXT exports carry no device IDs. Keep repeated lines within one file and match
// the same occurrences in earlier, overlapping exports only inside this seat's room.
internal static class SeatHistory
{
    sealed record Line(string Stamp,string Sender,string Body);
    static string Hash(object input)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input)));

    static object Batches(ModuleDb sql,string account,string role,int id,int before)
    {
        var prefix=$"seat:{role}:{id}:";
        var rows=sql.Rows("""
            SELECT b.id,b.stamp,b.received,b.applied,b.skipped,b.started,b.ended,
                CASE WHEN b.digest GLOB ($p3||'device:*') THEN '手机补收'
                     ELSE substr(b.digest,length($p3)+1,12) END,b.state
            FROM as_room r JOIN maintenance_account a ON a.code=r.account
            JOIN auto_batch b ON b.account=r.account AND b.generation=r.generation
            WHERE r.id=$p0 AND r.account=$p1 AND a.role=$p2 AND b.digest GLOB ($p3||'*')
                AND ($p4=0 OR b.id<$p4)
            ORDER BY b.id DESC LIMIT 21
            """,r=>new {id=r.GetInt64(0),stamp=r.GetString(1),received=r.GetInt32(2),added=r.GetInt32(3),
                skipped=r.GetInt32(4),first=r.GetString(5),last=r.GetString(6),source=r.GetString(7),state=r.GetString(8)},
            id,account,role,prefix,before);
        var more=rows.Count>20;
        if(more)rows.RemoveAt(20);
        return new {rows,more};
    }

    static string Digits(string sender)
    {
        var phone=Registry.PhoneKey(sender.Replace(".",""));
        if(phone.Any(c=>!char.IsAscii(c) && char.IsDigit(c)))
            phone=string.Concat(phone.Select(c=>char.IsDigit(c)?(char)('0'+CharUnicodeInfo.GetDecimalDigitValue(c)):c));
        return Registry.PhoneError(phone)==""?phone.TrimStart('+'):"";
    }

    internal static object Run(ModuleDb sql,JsonElement args)
    {
        var role=args.Text("role");
        var account=args.Text("account",30);
        var id=args.Int("id");
        var op=args.Text("op");
        if(role is not ("vip" or "support") || op is not ("preview" or "save" or "batches"))
            throw new ArgumentException("请选择客服或 VIP 群聊。");
        if(op=="batches")return Batches(sql,account,role,id,args.Int("before"));
        Maintenance.RequireReceiver(sql,account,role);
        var room=sql.Rows("""
            SELECT r.name,r.generation,a.revision,r.last_read,
                coalesce((SELECT max(id) FROM as_room_message WHERE room=r.id),0)
            FROM as_room r JOIN maintenance_account a ON a.code=r.account AND a.generation=r.generation
            WHERE r.id=$p0 AND r.account=$p1 AND a.role=$p2
            """,r=>new {name=r.GetString(0),generation=r.GetInt64(1),revision=r.GetInt64(2),
                last=r.GetInt64(3),latest=r.GetInt64(4)},id,account,role).SingleOrDefault();
        if(room==null || room.name!=args.Text("name",120)) throw new InvalidOperationException("群聊归属已改变，请重新选择。");
        if(sql.Id($"SELECT {SeatOnline.Unread} FROM as_room r WHERE r.id=$p0",id)>0)
            throw new InvalidOperationException("请先返回最新消息，读完未读内容后再导入历史。");

        var self=args.Text("self",120);
        var order=args.Text("order");
        var source=args.Text("source",64).ToLowerInvariant();
        if(!args.TryGetProperty("rows",out var input) || input.ValueKind!=JsonValueKind.Array ||
            input.GetArrayLength() is <1 or >5000 || source.Length!=64 || !source.All(char.IsAsciiHexDigit) ||
            order is not ("dmy" or "mdy") || !args.TryGetProperty("self",out _))
            throw new ArgumentException("请先核对文件、日期和本人的发言，每次最多 5,000 条。");
        var rows=new List<Line>();
        foreach(var item in input.EnumerateArray())
        {
            var stamp=item.Text("stamp",19);
            var sender=item.Text("sender",120);
            var body=item.TryGetProperty("body",out var value) && value.ValueKind==JsonValueKind.String?value.GetString():null;
            if(!DateTime.TryParseExact(stamp,stamp.Length==16?"yyyy-MM-dd HH:mm":"yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture,DateTimeStyles.None,out _) || sender=="" ||
                string.IsNullOrWhiteSpace(body) || body.Length>16000 || body.Contains('\0'))
                throw new ArgumentException($"请检查第 {rows.Count+1} 条的日期、发言人和文字。");
            rows.Add(new(stamp,sender,body));
        }
        var authors=rows.Select(r=>r.Sender).ToHashSet();
        if(authors.Count<3 || self!="" && !authors.Contains(self))
            throw new ArgumentException("请选择至少三位发言人的群聊文字，核对本人在文件中的名称。");
        var prefix=$"seat:{role}:{id}:{source}:";
        var identity=prefix+Hash(new {self,order})+":";
        var previous=sql.Rows("""
            SELECT digest FROM auto_batch WHERE account=$p0 AND generation=$p1 AND lower(digest) GLOB $p2
            """,r=>r.GetString(0),account,room.generation,$"seat:{role}:*:{source}:*");
        foreach(var digest in previous)
        {
            if(!digest.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("此文件已导入当前账号的另一个群，请检查群名和文件来源。");
            if(!digest.StartsWith(identity,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("此文件上次选择的本人或日期顺序不同，请重新核对。");
        }

        var phones=authors.ToDictionary(sender=>sender,Digits);
        var variants=JsonSerializer.Serialize(phones.Values.Where(p=>p!="").Distinct().SelectMany(p=>new[]{p,"+"+p}));
        var excluded=sql.Rows("SELECT phone FROM crm_excluded WHERE phone IN (SELECT value FROM json_each($p0))",
            r=>r.GetString(0).TrimStart('+'),variants).ToHashSet();
        // A plus-prefixed number and its bare equivalent may belong to separate
        // records. Never guess a customer in that case, or include the operator.
        var own=Digits(self);
        var matches=role=="vip" ? sql.Rows("""
            SELECT ltrim(phone,'+'),min(id) FROM ws_customer
            WHERE archived=0 AND phone<>'' AND phone IN (SELECT value FROM json_each($p0))
            GROUP BY ltrim(phone,'+') HAVING count(*)=1 ORDER BY 1
            """,r=>new {phone=r.GetString(0),id=r.GetInt64(1)},variants)
            .Where(c=>c.phone!=own && !excluded.Contains(c.phone)).ToDictionary(c=>c.phone,c=>c.id)
            : new Dictionary<string,long>();
        var matchedSenders=authors.Where(s=>matches.ContainsKey(phones[s])).ToArray();
        var first=rows.Select(x=>x.Stamp).Min(StringComparer.Ordinal)!;
        var last=rows.Select(x=>x.Stamp).Max(StringComparer.Ordinal)!;
        var counts=new Dictionary<Line,int>();
        var incoming=rows.ToHashSet();
        long after=0;
        while(after<room.latest)
        {
            var known=sql.Rows("""
                SELECT id,stamp,sender,body,outgoing FROM as_room_message
                WHERE room=$p0 AND id>$p1 AND stamp BETWEEN $p2 AND $p3 ORDER BY id LIMIT 128
                """,r=>(id:r.GetInt64(0),line:new Line(r.GetString(1),r.GetString(2),r.GetString(3)),outgoing:r.GetBoolean(4)),
                id,after,first,last);
            foreach(var seen in known)
            {
                if(!incoming.Contains(seen.line) || excluded.Contains(phones[seen.line.Sender]))continue;
                if((seen.line.Sender==self)!=seen.outgoing)
                    throw new InvalidOperationException("已保存的同一条文字方向不同，请核对本人发言。");
                counts[seen.line]=counts.GetValueOrDefault(seen.line)+1;
            }
            if(known.Count<128)break;
            after=known[^1].id;
        }
        var added=new List<Line>();
        var skipped=new List<int>();
        var duplicates=new List<int>();
        for(int i=0;i<rows.Count;i++)
        {
            var row=rows[i];
            if(excluded.Contains(phones[row.Sender])) skipped.Add(i);
            else if(counts.GetValueOrDefault(row)>0) {counts[row]--;duplicates.Add(i);}
            else added.Add(row);
        }
        var token=Hash(new {account,id,room,identity,rows,matches,skipped,duplicates});
        if(op=="preview")return new {token,matched=matches.Count,matchedSenders,skipped,duplicates,added=added.Count};
        if(!args.Flag("confirm") || token!=args.Text("token",64))
            throw new InvalidOperationException("授权、预览或群消息已变化，请重新预览并确认。");

        long batch=0;
        if(added.Count>0)
        {
            foreach(var chunk in added.Chunk(256))
                sql.Exec("""
                    INSERT INTO as_room_message(room,outgoing,sender,body,stamp)
                    SELECT $p0,json_extract(value,'$.Sender')=$p1,json_extract(value,'$.Sender'),
                        json_extract(value,'$.Body'),json_extract(value,'$.Stamp')
                    FROM json_each($p2) ORDER BY key
                    """,id,self,JsonSerializer.Serialize(chunk));
            // The room had no unread incoming message when this transaction began.
            sql.Exec("UPDATE as_room SET last_read=(SELECT max(id) FROM as_room_message WHERE room=$p0) WHERE id=$p0",id);
            var title=(role=="vip"?"VIP":"客服")+" 群聊 TXT · "+room.name;
            batch=sql.Id("""
                INSERT INTO auto_batch(account,generation,digest,file,folder,stamp,received,applied,skipped,started,ended)
                VALUES($p0,$p1,$p2,$p3,'',datetime('now','localtime'),$p4,$p5,$p6,$p7,$p8) RETURNING id
                """,account,room.generation,identity+Hash(added),title,rows.Count,added.Count,rows.Count-added.Count,first,last);
        }
        return new {batch,added=added.Count,duplicate=duplicates.Count,skipped=skipped.Count};
    }
}
