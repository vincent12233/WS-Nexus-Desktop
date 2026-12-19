using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

internal sealed partial class DeviceImport
{
    sealed record Transfer(string Operation,Task<WahaClient.Sent> Task,
        Action<SqliteConnection,string,WahaClient.Sent?> Persist,int Room,bool PrivateReply);
    sealed record Receipt(string Account,string Role,string Ticket,string Phase,string Error);
    readonly Dictionary<string,Receipt> receipts=new();
    (string Ticket,int Version,string Sender)? approvedConnection;

    Job Online(SqliteConnection db,string account,string peer,bool outgoing)
    {
        var job=jobs.Values.FirstOrDefault(j=>j.Account==account&&j.Background)
            ?? throw new InvalidOperationException("请在账号管理为此助理开启在线连接。");
        job.CheckPeer(db,peer,outgoing);
        if(outgoing && job.Sending!=null)throw new InvalidOperationException("此助理有一条消息等待确认。");
        return job;
    }

    object SendAction(SqliteConnection db,string action,JsonElement args)
    {
        var account=args.Text("account",30);
        if(action=="send.poll")
        {
            var ticket=args.Text("ticket",40);
            if(!receipts.TryGetValue(ticket,out var receipt)||receipt.Role!="assistant"||receipt.Account!=account)
                throw new InvalidOperationException("本次发送信息已失效，请先核对手机和会话记录。");
            return receipt;
        }
        if(action=="send.available")
        {
            try
            {
                var current=Online(db,account,args.Text("peer",24),true);
                return new {available=true,phone=current.Phone,reason=""};
            }
            catch(InvalidOperationException e) { return new {available=false,phone="",reason=e.Message}; }
        }
        var job=Online(db,account,args.Text("phone",24),true);
        if(action.StartsWith("send.change",StringComparison.Ordinal))return ChangeAction(db,job,action,args);
        changeApproval=default;
        var approval=(job.Ticket,job.ApprovalVersion,job.Phone);
        if(args.TryGetProperty("expectedSender",out _) && args.Text("expectedSender",24)!=job.Phone)
        {
            approvedConnection=null;
            throw new InvalidOperationException("发件号码已变化，请重新核对当前助理。");
        }
        job.CheckPayload(args);
        if(action=="send.prepare")
        {
            var preview=Workspace.PrepareSend(db,args);
            approvedConnection=approval;
            return preview.Preview(job.Phone);
        }
        if(action is not ("send.start" or "send.resolve") || !args.Flag("confirm") || approvedConnection!=approval)
            throw new InvalidOperationException("当前连接或发送确认已变化，请重新核对。");
        approvedConnection=null;
        if(action=="send.resolve")
        {
            Workspace.PrepareSend(db,args,true,resolve:true);
            revision++;
            return new {phase="resolved"};
        }
        var item=Workspace.PrepareSend(db,args,true);
        var previous=job.Submission;
        return StartTransfer(job,item.Operation,()=>job.Send(item,serial,db),(connection,phase,result)=>
            Workspace.FinishSend(connection,item,phase,result?.Id??"",result?.At??0,result?.Ack,
                job.Submission==previous?null:job.Submission,
                (sql,external)=>job.ApplyEarlyChange(sql,item.Phone,external,result!.Id),
                job.SuggestFill?item.Generation:null,job.FillWhenLinked),privateReply:true);
    }

    Receipt StartTransfer(Job job,string operation,Func<Task<WahaClient.Sent>> send,
        Action<SqliteConnection,string,WahaClient.Sent?> persist,int room=0,bool privateReply=false)
    {
        var pending=new Receipt(job.Account,job.Role,operation,"sending","");
        if(receipts.Count>=128)
        {
            var old=receipts.Values.FirstOrDefault(r=>r.Phase!="sending");
            if(old!=null)receipts.Remove(old.Ticket);
        }
        receipts[operation]=pending;
        try { job.Sending=new(operation,send(),persist,room,privateReply); }
        catch(Exception e) { job.Sending=new(operation,Task.FromException<WahaClient.Sent>(e),persist,room,privateReply); }
        return pending;
    }

    void Finish(SqliteConnection db,Job job,bool stopping)
    {
        if(job.Sending is not { } transfer || (!stopping&&!transfer.Task.IsCompleted))return;
        job.Sending=null;
        WahaClient.Sent? result=null;
        string phase="unknown",error="连接已中断，无法确定消息是否发出。请先到手机核对。";
        if(transfer.Task.IsCompleted)
        {
            try
            {
                result=transfer.Task.GetAwaiter().GetResult();
                job.CheckAccess(db);
                phase="sent";error="";
            }
            catch(WahaClient.Uncertain e){error=e.Message;}
            catch(InvalidOperationException e) when(result==null){phase="failed";error=e.Message;}
            catch(Exception){ /* Loss of authority or cancellation is not proof of non-delivery. */ }
        }
        try { transfer.Persist(db,phase,result); }
        catch
        {
            phase="unknown";
            error="发送结果未能安全记入会话，请在手机核对，勿重复发送。";
            // An unfinished record also blocks duplicates after process termination.
            try { transfer.Persist(db,phase,null); } catch { }
        }
        receipts[transfer.Operation]=new(job.Account,job.Role,transfer.Operation,phase,error);
        revision++;
    }
}
