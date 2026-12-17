using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

public static partial class Workspace
{
    internal sealed record ChangeTarget(int Thread,int Customer,int Version,long Generation,string Peer,string Name,
        int Message,long Pending,string Key,string Body,long Updated,DateTime Stamp,bool Outgoing,bool File,
        bool Evidence,string Mine,long ReactedAt)
    {
        internal string Id=>DirectClient.Key(Peer,Outgoing,Key);
        internal bool CanModify=>Outgoing && !File && !Evidence;
        internal bool Within(int minutes)=>Stamp<=DateTime.Now && Stamp>DateTime.Now.AddMinutes(-minutes);
        public override string ToString()=>"私聊消息变更";
    }

    // Keep only a fingerprint. Another phone editing the same original cannot confirm our replacement.
    internal static string ChangeMarker(long pending,string? text=null)=>
        $"change:{pending}:"+(text==null?"*":Digest(text,null));

    // Imported text may contain a platform-looking ID. Require a verified outbound row as well.
    internal static ChangeTarget ChangeSource(ModuleDb sql,JsonElement args)
    {
        var scope=DraftScope.Check(sql,args);
        int id=Number(args,"messageId"),version=Number(args,"version");
        string peer=Text(args,"phone",24);
        if(scope.Kind!="assistant" || scope.Generation!=Number(args,"generation") || Assistant.Customer(sql,peer)!=scope.Customer)
            throw Changed();
        var source=sql.Rows($"""
            SELECT c.name,p.id,p.external,m.body,coalesce(v.changed_at,0),m.stamp,m.outgoing,
                EXISTS(SELECT 1 FROM as_meta WHERE message=m.id AND attachment IS NOT NULL),
                coalesce(r.emoji,''),coalesce(r.at,0)
            FROM ws_message m JOIN ws_thread t ON t.id=m.thread JOIN ws_customer c ON c.id=t.customer
            JOIN as_pending p ON p.message=m.id AND p.account=t.account AND p.phone=c.phone
            LEFT JOIN wa_delivery d ON d.message=m.id AND d.thread=m.thread AND d.account=p.account AND d.peer=p.phone
            LEFT JOIN wa_change v ON v.pending=p.id
            LEFT JOIN wa_reaction r ON r.pending=p.id AND r.mine=1
            WHERE m.id=$p0 AND m.thread=$p1 AND c.version=$p2 AND c.phone=$p3 AND m.outgoing=p.outgoing
              AND CASE WHEN m.outgoing THEN (d.phase='sent' AND coalesce(d.ack,1)>0) OR (d.phase='observed' AND d.ack BETWEEN 1 AND 4)
                       ELSE EXISTS(SELECT 1 FROM wa_incoming WHERE pending=p.id) END
              AND {AvailableEvidence}
            """,r=>new {name=r.GetString(0),pending=r.GetInt64(1),external=r.GetString(2),body=r.GetString(3),
                updated=r.GetInt64(4),stamp=r.GetString(5),outgoing=r.GetBoolean(6),file=r.GetBoolean(7),
                mine=r.GetString(8),reacted=r.GetInt64(9)},id,scope.Target,version,peer).SingleOrDefault();
        if(source==null || source.body!=Text(args,"expectedText",16000,multiline:true) ||
            DirectClient.ReferenceKey(source.external,peer,source.outgoing) is not { } key ||
            !DateTime.TryParseExact(source.stamp,"yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture,DateTimeStyles.AssumeLocal,out var stamp))
            throw new InvalidOperationException("原消息已变化或来源未核实，请重新同步。仅支持设备来信和本人发件。");
        bool evidence=Assistant.SelectionAccess(sql,scope.Target,JsonSerializer.SerializeToElement(new[]{id}))=="evidence";
        return new(scope.Target,scope.Customer,version,scope.Generation,peer,source.name,id,source.pending,key,
            source.body,source.updated,stamp,source.outgoing,source.file,evidence,source.mine,source.reacted);
    }
}

internal sealed partial class DeviceImport
{
    (string Operation,string Digest,long Expires) changeApproval;

    object ChangeAction(SqliteConnection db,Job job,string action,JsonElement args)
    {
        bool start=action=="send.changeStart",resolve=action=="send.changeResolve";
        using var tx=db.BeginTransaction(deferred:!start&&!resolve);
        var sql=new ModuleDb(db,tx);
        var item=job.ChangeSource(sql,args);
        string prior=sql.Scalar("""
            SELECT operation FROM wa_delivery WHERE account=$p0 AND peer=$p1 AND digest GLOB $p2 AND phase IN ('sending','unknown')
            """,job.Account,item.Peer,Workspace.ChangeMarker(item.Pending)) as string??"";
        if(action=="send.changeStatus")return new {edit=item.CanModify&&item.Within(15),revoke=item.CanModify&&item.Within(2880),
            read=!item.Outgoing,react=true,myReaction=item.Mine,pending=prior};
        if(resolve)
        {
            if(!args.Flag("confirm") || args.Text("verified")!="failed" || prior=="" || args.Text("operation")!=prior)throw Changed();
            sql.Exec("DELETE FROM wa_delivery WHERE operation=$p0",prior);
            sql.Log("核对消息变更","手机确认变更未生效",item.Thread);
            tx.Commit();
            return new {phase="resolved"};
        }
        if(prior!="")throw new InvalidOperationException("上次变更结果未确认，请先到手机核对，已阻止重复提交。");
        string kind=args.Text("change"),text=args.Text("text",16000);
        if(kind=="read")
        {
            if(item.Outgoing || text!="" || job.Ticket!=args.Text("connection",32) ||
                job.ApprovalVersion!=args.Int("approval",-1))throw Changed();
        }
        else if(kind=="react")
        {
            if(!Workspace.ValidReaction(text) || text==item.Mine || !args.TryGetProperty("text",out var emoji) || emoji.GetString()!=text)
                throw new ArgumentException("请选择一个不同的表情，或移除自己的在线回应。");
        }
        else if(!item.Outgoing || item.File)throw new InvalidOperationException("只能修改已核实的本人发件文字。");
        else if(item.Evidence)throw new InvalidOperationException("原消息已用于资料核对，不能在线修改。");
        else if(!item.Within(kind=="edit"?15:2880))throw new InvalidOperationException("已超出此操作的时间范围，请在手机核对。");
        else if(kind=="edit")
        {
            if(text=="" || text==item.Body)throw new ArgumentException("请填写与原文不同的消息。");
            if(item.Updated>=DateTimeOffset.UtcNow.ToUnixTimeSeconds())throw new InvalidOperationException("原文刚刚更新，请稍后核对。");
            Workspace.CheckReply(sql,item.Thread,text);
        }
        else if(kind!="revoke" || text!="")throw new ArgumentException("请重新选择编辑或撤回。");
        var digest=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {item,kind,text,job.Ticket,job.ApprovalVersion})));
        if(action=="send.changePrepare")
        {
            string token=kind+":"+Guid.NewGuid().ToString("N");
            changeApproval=(token,digest,Environment.TickCount64+120000);
            approvedConnection=null;
            return new {operation=token,item.Name,item.Peer,item.Body,text,previous=item.Mine,change=kind,sender=job.Phone,direct=job.Direct};
        }
        var approval=changeApproval;
        changeApproval=default;
        if(!start || !args.Flag("confirm") || approval.Digest!=digest ||
            approval.Operation!=args.Text("operation") || approval.Expires<Environment.TickCount64)
            throw new InvalidOperationException("消息、回应或授权已变化，或确认已过期。请重新打开消息菜单核对。");
        // Read receipts are idempotent and have no delivery row or message body to reconcile.
        if(kind=="read")
        {
            tx.Commit();
            return StartTransfer(job,approval.Operation,()=>job.SubmitChange(db,serial,item,kind,text,args.Clone()),
                (db,phase,_)=>new ModuleDb(db).Log("回传已读",phase switch {
                    "sent"=>"连接器已接受","failed"=>"未提交",_=>"结果未知，请在手机核对"},item.Thread));
        }
        // This row prevents a second request after an interrupted write. It never owns the original receipt.
        sql.Exec("""
            INSERT INTO wa_delivery(operation,thread,account,peer,digest,phase,stamp)
            VALUES($p0,$p1,$p2,$p3,$p4,'sending',strftime('%Y-%m-%d %H:%M:%f','now','localtime'))
            """,approval.Operation,item.Thread,job.Account,item.Peer,Workspace.ChangeMarker(item.Pending,text));
        tx.Commit();
        return StartTransfer(job,approval.Operation,()=>job.SubmitChange(db,serial,item,kind,text,args.Clone()),
            (db,phase,result)=>job.FinishChange(db,item,approval.Operation,kind,text,phase,result));
    }

    sealed partial class Job
    {
        public Workspace.ChangeTarget ChangeSource(ModuleDb sql,JsonElement args)
        {
            var source=Workspace.ChangeSource(sql,args);
            if(ExternalIds(sql,source.Peer,source.Id).Count!=1)throw Changed();
            return source;
        }

        public Task<WahaClient.Sent> SubmitChange(SqliteConnection db,object serial,Workspace.ChangeTarget item,string kind,string text,JsonElement args)
        {
            var token=cancelSend.Token;
            bool react=kind=="react";
            if(direct!=null)return direct.SubmitControl(phone,item.Peer,item.Key,item.Outgoing,kind,text,token);
            void Check()
            {
                lock(serial)
                {
                    token.ThrowIfCancellationRequested();
                    CheckPeer(db,item.Peer,true);
                    var sql=new ModuleDb(db);
                    if(ChangeSource(sql,args)!=item || kind is "edit" or "revoke" && !item.Within(text==""?2880:15) ||
                        kind=="read" && args.Int("approval",-1)!=ApprovalVersion)throw Changed();
                    if(kind=="edit")Workspace.CheckReply(sql,item.Thread,text);
                }
            }
            if(kind=="read")return client!.Seen(phone,item.Peer,item.Key,token,Check,item.File?null:item.Body);
            return react?client!.React(phone,item.Peer,item.Key,item.Outgoing,text,token,Check,item.File?null:item.Body,item.Mine)
                :client!.Change(phone,item.Peer,item.Key,item.Body,text,token,Check);
        }

        public void FinishChange(SqliteConnection db,Workspace.ChangeTarget item,string operation,string kind,
            string text,string phase,WahaClient.Sent? result)
        {
            using var tx=db.BeginTransaction();
            var sql=new ModuleDb(db,tx);
            string id=item.Id;
            if(phase=="sent" && result?.Id!=id)throw Changed();
            if(phase=="sent" && kind=="react")
            {
                if(result!.At<=item.ReactedAt || !ApplyReaction(sql,item.Peer,"wa:"+id,item.Outgoing,new(true,text,result.At)) ||
                    sql.Id("SELECT 1 FROM wa_reaction WHERE pending=$p0 AND mine=1 AND emoji=$p1",item.Pending,text)!=1)throw Changed();
            }
            else if(phase=="sent")
            {
                if(kind=="edit" && result!.At<=item.Updated)throw Changed();
                // The same ordering rule handles both earlier echoes and confirmed platform changes.
                ApplyChange(sql,item.Peer,"wa:"+id,new(id,text,true,0,Change:kind,ChangedAt:result!.At));
                if(sql.Id("""
                    SELECT 1 FROM wa_change v JOIN ws_message m ON m.id=$p1
                    WHERE v.pending=$p0 AND v.kind=$p2 AND ($p2='revoke' OR v.preserved OR m.body=$p3)
                    """,item.Pending,item.Message,kind,text)!=1)throw Changed();
            }
            sql.Exec(phase=="unknown"?"UPDATE wa_delivery SET phase='unknown' WHERE operation=$p0":
                "DELETE FROM wa_delivery WHERE operation=$p0",operation);
            sql.Log(kind switch {"edit"=>"在线编辑","react"=>text==""?"移除在线回应":"在线回应",_=>"在线撤回"},phase switch {
                "sent"=>"平台已确认", "failed"=>"未提交", _=>"结果未知，请在手机核对"},item.Thread);
            tx.Commit();
        }
    }
}
