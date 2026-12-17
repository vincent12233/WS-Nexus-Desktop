using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

internal sealed partial class GroupSync
{
    sealed partial class Job
    {
        // The unlocked dialog submits one selected group at a time. The receiver's
        // timer never sends, even after a restart, reconnect or lock.
        bool monitorActions;
        CancellationTokenSource? actionCancel;
        sealed record Operation(string Id,Target Target,string Kind,Task Work);
        Operation? activeAction;
        string actionGrant="";
        readonly HashSet<int> submitted=[];

        void RevokeActions()
        {
            monitorActions=false;
            actionCancel?.Cancel();
            actionCancel?.Dispose();
            actionCancel=null;
            activeAction=null;
        }

        public object Manage(SqliteConnection db,string action,JsonElement args)
        {
            if(!Background || !monitorActions || args.Int("generation")!=generation || args.Text("phone")!=phone)
                throw new ArgumentException("请在同步群组中重新授权专用号批量操作。");
            if(action=="groupSync.actionPoll")
            {
                if(activeAction is not {} current || current.Id!=args.Text("request"))
                    throw new ArgumentException("本次操作已结束，请在手机中核对。");
                if(!current.Work.IsCompleted)return new {pending=true};
                activeAction=null;
                return Finish(db,current);
            }
            if(activeAction is {Work.IsCompleted:false})
                throw new ArgumentException("专用号仍有操作等待确认。");
            if(activeAction!=null){Finish(db,activeAction);activeAction=null;}
            if(phase!="waiting" || NeedsRecovery || direct!=null && (connection=="" || connection!=direct.Connection))
                throw new ArgumentException("请等群目录同步完成后再操作。");
            if(action=="groupSync.actionTargets")
            {
                submitted.Clear();
                actionGrant=Guid.NewGuid().ToString("N");
                return new {grant=actionGrant,groups=directory.Keys};
            }
            var item=new Target(args.Int("id"),args.Text("externalId",180),args.Int("version"));
            string kind=args.Text("operation"),text=args.Text("text",16000);
            var sql=new ModuleDb(db);
            if(!args.Flag("confirm") || actionGrant=="" || args.Text("grant")!=actionGrant ||
                kind is not ("send" or "all" or "admins") || (kind=="send")!=(text!=""))
                throw new ArgumentException("请重新核对本次操作和消息内容。");
            if(!directory.ContainsKey(item.Key) || !Watched(sql,item) || !submitted.Add(item.Id))
                throw new ArgumentException("群编号、监测状态或资料已变更，或本批已提交。请重新核对。");
            actionCancel??=new();
            var token=actionCancel.Token;
            string id=Guid.NewGuid().ToString("N");
            sql.Log("专用号提交"+Label(kind),item.Key);
            Task work=direct!=null ? direct.ManageGroup(connection,item.Key,kind,text,token)
                : kind=="send" ? client!.SendRoom(phone,item.Key,text,true,token)
                : client!.SetPosting(phone,item.Key,kind=="admins",token);
            activeAction=new(id,item,kind,work);
            return new {request=id,pending=true};
        }

        static string Label(string kind)=>kind switch {"admins"=>"关群","all"=>"开群",_=>"群发"};

        object Finish(SqliteConnection db,Operation op)
        {
            string state="ok",message=op.Kind=="send"?"已提交":"已核实";
            bool halt=false;
            var item=op.Target;
            try{op.Work.GetAwaiter().GetResult();}
            catch(WahaClient.Uncertain){state="unknown";message="结果未知，请在手机中核对，勿重复提交。";}
            catch(WahaClient.IdentityMismatch){throw;}
            catch(InvalidOperationException ex)
            {
                state="failed";
                halt=ex is WahaClient.Failure and not WahaClient.Refused {HaltBatch:false};
                message=ex.Message;
            }
            catch(OperationCanceledException){state="unknown";message="操作中断，请在手机中核对。";}
            using var tx=db.BeginTransaction();
            var sql=new ModuleDb(db,tx);
            if(state=="ok" && op.Kind!="send")
            {
                if(sql.Exec("""
                    UPDATE ws_group SET policy=$p0,version=version+1,updated=$p1
                    WHERE account='' AND generation=$p2 AND id=$p3 AND external_id=$p4 AND version=$p5
                    """,op.Kind,Now,generation,item.Id,item.Key,item.Version)==0)
                    message="平台已修改，本地资料已变化，请重新核对。";
                Committed=true;
            }
            sql.Log("专用号"+Label(op.Kind),item.Key+" · "+message);
            tx.Commit();
            if(halt || state=="unknown")actionGrant="";
            return new {pending=false,state,message,halt};
        }
    }
}
