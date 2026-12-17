using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Nexus;

// The session owns one immutable source and at most one approved page.
// The browser can skip rows, but cannot supply a different sender, destination or message.
internal sealed class LegacyChatImport(ModuleDb source,bool ws,string digest,bool includeMedia=false,
    (string Account,int Generation)? mediaOwner=null)
{
    internal const int PageSize=200;
    const int BatchBytes=32*1024*1024;
    readonly LegacyChats reader=new(ws && includeMedia);
    List<LegacyChats.Chat>? catalog;
    List<LegacyChats.Chat> Chats=>catalog??=reader.List(source,ws);
    internal int Total=>Chats.Count;
    sealed record Row(string Stamp,string Direction,string Body,string Status,string Reason,
        [property:JsonIgnore] string Key,[property:JsonIgnore] long MediaId=0,string Filename="",int Size=0);
    sealed record Page(string Ticket,string Account,int Generation,long Revision,LegacyChats.Chat Chat,int Offset,
        Assistant.ImportTarget Destination,List<Row> Rows);
    Page? preview;

    // The pending ledger is append-only for account, phone and message identity.
    // Catch other windows' commits without scanning the entire ledger for every page.
    readonly Dictionary<string,(string Account,string Phone)> owners=[];
    long through;
    void CheckOwner(ModuleDb sql,string kind,string prefix,string account,string phone)
    {
        long last=sql.Id("SELECT max(id) FROM as_pending");
        if(last>through)
        {
            foreach(var owner in sql.Rows("""
                SELECT DISTINCT substr(external,1,$p2),account,phone FROM as_pending
                WHERE id>$p0 AND external GLOB $p1
                """,r=>(Key:r.GetString(0),Account:r.GetString(1),Phone:r.GetString(2)),
                through,"txt:"+kind+":*",prefix.Length))
            {
                var candidate=(owner.Account,owner.Phone);
                owners[owner.Key]=owners.TryGetValue(owner.Key,out var known) && known!=candidate ? ("","") : candidate;
            }
            through=last;
        }
        if(!owners.TryGetValue(prefix,out var match))return;
        if(match.Account=="")throw new InvalidOperationException("此旧会话存在多个归属，请先检查原始记录。");
        if(match.Account!=account)throw new InvalidOperationException("此旧会话已归入另一位助理，请核对原账号。");
        if(match.Phone!=phone)throw new InvalidOperationException("此旧会话的原号码已变化，请核对原库和已迁入的号码。");
    }

    static InvalidOperationException Changed()=>new("私聊预览、助理绑定或客户归属有变化，请重新预览。");
    static string Hash(params string[] parts)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));

    public object Run(SqliteConnection db,string action,JsonElement args)
    {
        var saved=preview;
        if(action!="legacy.conversations")preview=null;
        bool apply=action=="legacy.chatApply";
        if(apply && (saved==null || args.Text("ticket")!=saved.Ticket))throw Changed();
        string account=apply?saved!.Account:args.Text("account",30);
        int generation=apply?saved!.Generation:args.Int("generation",-1);
        using var tx=db.BeginTransaction(deferred:!apply);
        var sql=new ModuleDb(db,tx);
        if(generation!=Maintenance.Generation(sql,account) || includeMedia && mediaOwner!=(account,generation))throw Changed();
        if(sql.Id("SELECT archive FROM as_auth WHERE account=$p0",account)!=1)
            throw new InvalidOperationException("请先在助理授权中开启本机私聊归档。");
        if(includeMedia && (!ws || sql.Id("SELECT media FROM as_auth WHERE account=$p0",account)!=1))
            throw new InvalidOperationException("请先开启此助理的附件接收授权，再重新核对。");
        Maintenance.RequireReceiver(sql,account,"assistant");
        if(action=="legacy.conversations")
        {
            var search=args.Text("search",100);
            int start=Math.Max(0,args.Int("offset"));
            var hits=Chats.Select((chat,i)=>new {id=i+1,chat.Account,chat.Phone,chat.Count})
                .Where(x=>x.Account.Contains(search,StringComparison.OrdinalIgnoreCase)||x.Phone.Contains(search)).ToList();
            return new {total=hits.Count,rows=hits.Skip(start).Take(30).ToArray()};
        }

        long revision=sql.Id("SELECT revision FROM maintenance_account WHERE code=$p0",account);
        if(apply && saved!.Revision!=revision)throw Changed();
        int id=args.Int("chatId")-1;
        if(!apply && (id<0 || id>=Total))throw Changed();
        var chat=apply?saved!.Chat:Chats[id];
        int offset=apply?saved!.Offset:args.Int("offset");
        if(offset<0 || offset>=chat.Count || offset%PageSize!=0)throw Changed();
        string phone=chat.Phone;
        if(Maintenance.IsExcluded(sql,phone))
            throw new InvalidOperationException("号码已被全局排除。");
        var destination=Assistant.Destination(sql,phone);
        string kind=ws?"ws":"zhike";
        // Same IDs in a later backup have the same key. Use the existing quiet text-import path.
        string prefix="txt:"+kind+":"+Hash(chat.Account,chat.Thread)+":";
        // Zhike may represent the same conversation by a JID or bare digits in a
        // later backup. Never silently move it to a different local number.
        CheckOwner(sql,kind,prefix,account,phone);
        if(!apply)
        {
            var lines=reader.Read(source,ws,chat,offset,PageSize,destination.id!=0);
            if(lines.Count!=Math.Min(PageSize,chat.Count-offset))throw Changed();
            var rows=lines.Select(line=>{
                if(line.Issue!="")return new Row(line.Stamp,line.Direction,"","异常",line.Issue,"");
                var file=line.MediaId==0?null:reader.Media(source,line.MediaId,line.Body);
                if(line.MediaId!=0 && file==null)
                    return new Row(line.Stamp,line.Direction,"","异常","附件缺失、格式不支持或超过 8 MiB","");
                var row=new Row(line.Stamp,line.Direction,file?.Body??line.Body,"可导入","",prefix+Hash(line.External),
                    line.MediaId,file?.Name??"",file?.Data.Length??0);
                return Review(sql,account,phone,row,file?.Data);
            }).ToList();
            var ticket=Guid.NewGuid().ToString("N");
            preview=new(ticket,account,generation,revision,chat,offset,destination,rows);
            return new {ticket,destination,rows,ready=rows.Count(x=>x.Status=="可导入"),
                duplicate=rows.Count(x=>x.Status=="重复"),invalid=rows.Count(x=>x.Status=="异常")};
        }

        if(!args.Flag("privateConfirmed"))throw new InvalidOperationException("请先确认原助理、对方号码和消息方向。");
        if(saved!.Destination!=destination)throw Changed();
        var skip=args.TryGetProperty("skip",out var indices)
            ?indices.EnumerateArray().Select(x=>x.GetInt32()).ToHashSet():[];
        if(skip.Any(x=>x<0 || x>=saved.Rows.Count))throw Changed();
        if(saved.Rows.Where((r,i)=>r.Status=="可导入" && !skip.Contains(i)).Sum(r=>r.Size)>BatchBytes)
            throw new InvalidOperationException("每次保存附件合计不能超过 32 MiB，请重新预览并分次勾选。");
        int[] counts=new int[3];
        int skipped=0;
        for(int i=0;i<saved.Rows.Count;i++)
        {
            var row=saved.Rows[i];
            if(skip.Contains(i) || row.Status=="异常"){skipped++;continue;}
            if(row.Status=="重复"){counts[0]++;continue;}
            var file=row.MediaId==0?null:reader.Media(source,row.MediaId);
            if(row.MediaId!=0 && (file?.Name!=row.Filename || file?.Data.Length!=row.Size))throw Changed();
            if(Review(sql,account,phone,row,file?.Data)!=row)throw Changed();
            bool outgoing=row.Direction=="回复";
            int result=file is { } f
                ?Assistant.ReceiveDevice(sql,account,phone,row.Key,row.Stamp,
                    new(row.Key,row.Body,outgoing,0,Filename:f.Name,Attachment:f.Data),false)
                :Assistant.Receive(sql,account,phone,row.Key,row.Stamp,outgoing,row.Body);
            counts[result]++;
        }
        if(counts[1]+counts[2]>0)
            sql.Log("迁移助理 "+account+" 的私聊",$"{(ws?"旧 WS":"知客")} · {digest} · 第 {offset+1}–{offset+saved.Rows.Count} 条，已关联 {counts[2]} 条，待关联 {counts[1]} 条");
        tx.Commit();
        return new {duplicate=counts[0],pending=counts[1],linked=counts[2],skipped};
    }

    static Row Review(ModuleDb sql,string account,string phone,Row row,byte[]? data)
    {
        var existing=sql.Scalar("""
            SELECT CASE WHEN EXISTS(SELECT 1 FROM maintenance_cleared WHERE message=p.message) THEN '已清理'
                WHEN p.stamp=$p3 AND p.outgoing=$p4 AND coalesce(m.body,p.body)=$p5
                    AND (($p6='' AND a.attachment IS NULL) OR (a.filename=$p6 AND a.attachment=$p7)) THEN '已导入'
                ELSE '原消息编号相同，但时间、方向或内容不同' END
            FROM as_pending p LEFT JOIN ws_message m ON m.id=p.message
            LEFT JOIN as_meta a ON a.message=p.message
            WHERE p.account=$p0 AND p.phone=$p1 AND p.external=$p2
            """,account,phone,row.Key,row.Stamp,row.Direction=="回复",row.Body,row.Filename,data) as string;
        if(existing==null)return row;
        if(existing=="已清理")return new Row(row.Stamp,row.Direction,"","异常",existing,"");
        return row with {Status=existing=="已导入"?"重复":"异常",Reason=existing};
    }
}
