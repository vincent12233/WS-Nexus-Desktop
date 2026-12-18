using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nexus;

public static partial class Automation
{
    sealed partial class Store
    {
        const string Format="ws-nexus-capture-1";
        string Origin=>(string)sql.Scalar("SELECT origin FROM maintenance_state WHERE id=1")!;
        sealed record Packet(string Stream,int First,int Last,int Through,string Fingerprint,JsonElement Events,long Replay);
        sealed record PacketRange(string Stream,int First,int Last,int Through);
        // An invalid account, workspace or header has no trustworthy range. Keep it blocked,
        // distinct from an ordinary array failure which has no auto_failed_packet record.
        static readonly PacketRange Unidentified=new("",0,0,0);

        PacketRange? FailureRange(long batch)=>sql.Rows("""
            SELECT stream,first_seq,last_seq,through_seq FROM auto_failed_packet WHERE batch=$p0
            """,r=>new PacketRange(r.GetString(0),r.GetInt32(1),r.GetInt32(2),r.GetInt32(3)),batch).SingleOrDefault();

        void RequireReplacement(int retryId,PacketRange? range)
        {
            if(retryId==0) return;
            var required=FailureRange(retryId);
            if(required==Unidentified)
                throw new InvalidOperationException("原事件包来源无法核实，请核对工作区和账号后重新接收。");
            if(required!=range) throw new InvalidOperationException(required==null
                ? "普通文件重试不能使用带序号的事件包。"
                : $"请使用同一来源 {required.Stream}、序号 {required.First}–{required.Last}、声明上限 {required.Through} 的修正事件包。");
        }

        void RecordFailure(long id,PacketRange range)
        {
            sql.Exec("""
                INSERT INTO auto_failed_packet(batch,stream,first_seq,last_seq,through_seq)
                VALUES($p0,$p1,$p2,$p3,$p4) ON CONFLICT(batch) DO NOTHING
                """,id,range.Stream,range.First,range.Last,range.Through);
        }

        // Both the device adapter and user-selected JSON go through the same transaction.
        // A packet cannot register an account or grant itself access to a conversation.
        public object Capture(JsonElement args)
        {
            var source=SourceFor(args);
            Authorized(source);
            var packet=args.GetProperty("packet");
            CheckGrant(source,packet);
            string text=packet.GetRawText();
            if(Encoding.UTF8.GetByteCount(text)>16*1024*1024) throw new ArgumentException("单个事件包上限为 16 MB");
            return Process(source with {Folder=""},"离线事件入口",Encoding.UTF8.GetBytes(text));
        }

        void CheckGrant(Source source,JsonElement packet)
        {
            if(packet.ValueKind!=JsonValueKind.Object || packet.Text("format")!=Format)
                throw new InvalidDataException("请使用本机事件包或 JSON 数组。");
            if(packet.Text("workspace",32)!=Origin)
                throw new InvalidDataException("事件包不属于当前工作区。");
            if(packet.GetProperty("account").GetString()!=source.Account ||
               packet.Text("role")!=(source.Account==""?"monitor":"assistant") ||
               packet.Int("generation",-1)!=source.Generation)
                throw new InvalidDataException("事件包和当前账号、用途或绑定代次不一致。");
            long revision=sql.Id("SELECT revision FROM maintenance_account WHERE code=$p0",source.Account);
            if(revision==0)
                throw new InvalidDataException("请在账号管理登记并授权此账号，再接收带序号的事件包。");
            if(packet.Int("revision",-1)!=revision || packet.Int("feedVersion",-1)!=source.Version)
                throw new InvalidDataException("账号授权或接收设置已变更，请使用最新接收模板。");
        }

        static string StreamName(JsonElement args)
        {
            var stream=Required(args,"stream","来源标识",80);
            if(stream!=args.GetProperty("stream").GetString() ||
               !stream.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch is '-' or '_' or '.' or ':'))
                throw new ArgumentException("来源标识限 1 至 80 个英文字母、数字、点、横线、下划线或冒号。");
            return stream;
        }

        // Ignore formatting and object key ordering. Preserve event order, types and message text.
        static string Fingerprint(JsonElement rows)
        {
            using var bytes=new MemoryStream();
            using var writer=new Utf8JsonWriter(bytes);
            void Write(JsonElement value)
            {
                if(value.ValueKind==JsonValueKind.Object)
                {
                    writer.WriteStartObject();
                    foreach(var p in value.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal))
                    {
                        writer.WritePropertyName(p.Name);
                        Write(p.Value);
                    }
                    writer.WriteEndObject();
                }
                else if(value.ValueKind==JsonValueKind.Array)
                {
                    writer.WriteStartArray();
                    foreach(var item in value.EnumerateArray()) Write(item);
                    writer.WriteEndArray();
                }
                else value.WriteTo(writer);
            }
            Write(rows);
            writer.Flush();
            return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0,(int)bytes.Length)));
        }

        Packet ReadPacket(Source source,JsonElement packet,ref PacketRange? range)
        {
            range=Unidentified;
            CheckGrant(source,packet);
            var stream=StreamName(packet);
            int first=packet.Int("first"),last=packet.Int("last"),through=packet.Int("through");
            if(first>=1 && last>=first && through>=last) range=new(stream,first,last,through);
            var rows=packet.GetProperty("events");
            if(first<1 || last<first || through<last || rows.ValueKind!=JsonValueKind.Array ||
               rows.GetArrayLength()!=last-first+1 || rows.GetArrayLength()>10000)
                throw new InvalidDataException("范围与事件数量不符。每包 1 至 10000 条，来源上限须覆盖本包。");
            int index=0;
            foreach(var row in rows.EnumerateArray())
            {
                if(row.ValueKind!=JsonValueKind.Object || row.Int("seq")!=first+index)
                    throw new InvalidDataException($"第 {index+1} 条应为序号 {first+index}，请补齐并按序排列。");
                string at=row.Text("at",80);
                if(at.Length<20 || at[10]!='T' || at[16]!=':' || !(at.EndsWith('Z') || at[^6] is '+' or '-' && at[^3]==':')
                    || !row.GetProperty("at").TryGetDateTimeOffset(out _))
                    throw new InvalidDataException($"第 {index+1} 条请用带时区且精确到秒的时间，例如 2026-01-20T09:00:00+08:00。");
                index++;
            }
            var fingerprint=Fingerprint(rows);
            var previous=sql.Rows("""
                SELECT first_seq,last_seq,through_seq,fingerprint,batch FROM auto_receipt
                WHERE account=$p0 AND generation=$p1 AND stream=$p2 AND first_seq<=$p3
                ORDER BY first_seq DESC LIMIT 1
                """,r=>new {first=r.GetInt32(0),last=r.GetInt32(1),through=r.GetInt32(2),
                    fingerprint=r.GetString(3),id=r.GetInt64(4)},source.Account,source.Generation,stream,last).SingleOrDefault();
            long replay=0;
            if(previous!=null && previous.last>=first)
            {
                if(previous.first!=first || previous.last!=last || previous.through!=through || previous.fingerprint!=fingerprint)
                    throw new InvalidDataException($"与批次 #{previous.id} 的序号 {previous.first}–{previous.last} 重叠或内容不同。请核对原包或只补缺失范围。");
                replay=previous.id;
            }
            return new(stream,first,last,through,fingerprint,rows,replay);
        }

        void CommitReceipt(Source source,Packet packet,long id)
        {
            if(sql.Exec("""
                INSERT INTO auto_receipt(account,generation,stream,first_seq,last_seq,through_seq,fingerprint,batch)
                SELECT account,generation,$p0,$p1,$p2,$p3,$p4,id FROM auto_batch
                WHERE id=$p5 AND account=$p6 AND generation=$p7 AND state='已处理'
                    AND received=$p2-$p1+1 AND received=applied+pending+skipped
                """,packet.Stream,packet.First,packet.Last,packet.Through,packet.Fingerprint,id,source.Account,source.Generation)!=1)
                throw new InvalidOperationException("事件回执与写入结果不符，已撤销本批次。");
        }

        // The first hole, not the highest observed sequence, determines the resume point.
        // Never infer gaps from wall clock silence or from legacy files without sequence numbers.
        const string Ordered="""
            WITH ordered AS (
                SELECT stream,first_seq,last_seq,through_seq,batch,
                    lag(last_seq,1,0) OVER (PARTITION BY stream ORDER BY first_seq) AS prior
                FROM auto_receipt
                WHERE account=$p0 AND generation=$p1
            """;
        const string Rollup="""
            ), coverage AS (
                SELECT stream, count(*) AS packets, max(batch) AS latest,
                    coalesce(min(CASE WHEN first_seq>prior+1 THEN prior END),max(last_seq)) AS checkpoint,
                    max(through_seq) AS ceiling, sum(last_seq-first_seq+1) AS accepted,
                    min(CASE WHEN first_seq>prior+1 THEN first_seq-1 END) AS hole_end
                FROM ordered GROUP BY stream
            )
            """;
        const string ReadCoverage="""
            SELECT c.stream,c.packets,c.checkpoint,c.ceiling,c.accepted,c.ceiling-c.accepted,
                   coalesce(c.hole_end,c.ceiling),b.id,b.stamp,b.digest
            FROM coverage c JOIN auto_batch b ON b.id=c.latest
            """;
        static object Coverage(Microsoft.Data.Sqlite.SqliteDataReader r)=>new {
            stream=r.GetString(0),packets=r.GetInt64(1),checkpoint=r.GetInt64(2),through=r.GetInt64(3),
            accepted=r.GetInt64(4),missing=r.GetInt64(5),next=r.GetInt64(2)+1,until=r.GetInt64(6),
            batchId=r.GetInt64(7),stamp=r.GetString(8),digest=r.GetString(9)
        };

        Receipt Acknowledged(Source source,long id)
        {
            var coverage=sql.Rows(Ordered+" AND stream=(SELECT stream FROM auto_receipt WHERE batch=$p2)"+
                Rollup+ReadCoverage,Coverage,source.Account,source.Generation,id).SingleOrDefault();
            return new Receipt(id,duplicate:true,coverage:coverage);
        }

        public object Sync(JsonElement args)
        {
            var accounts=sql.Rows("""
                WITH ranges AS (
                    SELECT account,generation,stream,max(through_seq)-sum(last_seq-first_seq+1) AS missing
                    FROM auto_receipt GROUP BY account,generation,stream
                ), streams AS (
                    SELECT account,generation,count(*) AS streams,sum(missing) AS missing
                    FROM ranges GROUP BY account,generation
                ), waiting AS (
                    SELECT account,count(*) AS pending FROM as_pending WHERE message IS NULL GROUP BY account
                ), batches AS (
                    SELECT account,generation,max(stamp) AS latest,
                        max(CASE WHEN state='已处理' THEN stamp END) AS success,
                        sum(state='失败') AS failed,
                        max(CASE WHEN state='失败' THEN id END) AS failure
                    FROM auto_batch GROUP BY account,generation
                )
                SELECT w.code,coalesce(a.generation,0),coalesce(a.revision,0),coalesce(f.version,0),
                    a.code IS NULL OR (a.enabled AND a.scope='all' AND a.binding<>''),
                    coalesce(f.paused OR f.generation<>coalesce(a.generation,0),0),coalesce(f.folder<>'',0),
                    coalesce(h.archive,0),coalesce(b.latest,''),coalesce(b.success,''),coalesce(b.failed,0),
                    CASE WHEN w.code='' THEN (
                        SELECT count(*) FROM ws_group_event e JOIN ws_group g ON g.id=e.group_id
                        WHERE g.generation=coalesce(a.generation,0) AND e.status='pending'
                    ) ELSE coalesce(p.pending,0) END,
                    coalesce(s.streams,0),coalesce(s.missing,0),coalesce(b.failure,0),coalesce(bad.reason,''),
                    coalesce(a.nickname,'')
                FROM ws_account w LEFT JOIN maintenance_account a ON a.code=w.code
                    LEFT JOIN auto_feed f ON f.account=w.code LEFT JOIN as_auth h ON h.account=w.code
                    LEFT JOIN waiting p ON p.account=w.code
                    LEFT JOIN streams s ON s.account=w.code AND s.generation=coalesce(a.generation,0)
                    LEFT JOIN batches b ON b.account=w.code AND b.generation=coalesce(a.generation,0)
                    LEFT JOIN auto_batch bad ON bad.id=b.failure
                WHERE a.code IS NULL OR a.role IN ('assistant','monitor') AND a.transport<>'deleted' ORDER BY w.code
                """,r=>new {
                    account=r.GetString(0),role=r.GetString(0)==""?"monitor":"assistant",
                    generation=r.GetInt64(1),revision=r.GetInt64(2),version=r.GetInt32(3),
                    bound=r.GetInt64(2)>0,
                    allowed=r.GetBoolean(4),paused=r.GetBoolean(5),directory=r.GetBoolean(6),archive=r.GetBoolean(7),
                    last=r.GetString(8),lastSuccess=r.GetString(9),failed=r.GetInt64(10),pending=r.GetInt64(11),
                    streams=r.GetInt64(12),missing=r.GetInt64(13),failure=r.GetInt64(14),
                    reason=r.GetString(15),nickname=r.GetString(16)
                });
            var selected=args.TryGetProperty("account",out var code)
                ? accounts.SingleOrDefault(a=>a.account==code.GetString()) : accounts.FirstOrDefault();
            var rows=selected!=null && args.Flag("detail")
                ? sql.Rows(Ordered+Rollup+ReadCoverage+
                    " ORDER BY c.ceiling-c.accepted DESC,c.latest DESC LIMIT 50 OFFSET $p2",
                    Coverage,selected.account,selected.generation,Math.Max(0,args.Int("offset")))
                : new List<object>();
            return new {format=Format,workspace=Origin,background=Background,accounts,selected=selected?.account,
                rows,total=selected?.streams??0};
        }

        public object Gaps(JsonElement args)
        {
            var source=SourceFor(args);
            var stream=StreamName(args);
            var offset=Math.Max(0,args.Int("offset"));
            const string filter=Ordered+" AND stream=$p2"+Rollup+"""
                , holes AS (
                    SELECT prior+1 AS first,first_seq-1 AS last FROM ordered WHERE first_seq>prior+1 UNION ALL
                    SELECT max(last_seq)+1,max(through_seq) FROM ordered HAVING max(last_seq)<max(through_seq)
                )
                """;
            var total=sql.Id(filter+"SELECT count(*) FROM holes",source.Account,source.Generation,stream);
            var rows=sql.Rows(filter+"SELECT first,last FROM holes ORDER BY first LIMIT 50 OFFSET $p3",
                r=>new {first=r.GetInt64(0),last=r.GetInt64(1),count=r.GetInt64(1)-r.GetInt64(0)+1},
                source.Account,source.Generation,stream,offset);
            return new {total,rows,offset,stream};
        }
    }
}
