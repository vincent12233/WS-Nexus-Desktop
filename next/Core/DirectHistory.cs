using System.Text.Json;

namespace Nexus;

internal sealed partial class DirectClient
{
    internal sealed record HistoryPoint(string key,long at,bool outgoing,string author);
    internal sealed class HistoryRequest(string connection,string target,string grant)
    {
        internal readonly string Id=Guid.NewGuid().ToString("N"), Connection=connection, Target=target, Grant=grant;
        internal readonly TaskCompletionSource<JsonElement> Reply=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // The reader only hands off the requested page. The foreground operation
    // decides whether the workspace and the original conversation can still accept it.
    volatile HistoryRequest? historyRequest;

    internal HistoryRequest RequestHistory(string connectionId,string target,string token,HistoryPoint anchor)
    {
        bool group=token!="";
        if(!active || connectionId=="" || Connection!=connectionId || ArchiveWaiting ||
            (group ? role is not ("support" or "vip") || !Selected(connectionId,target,token)
                   : role!="assistant" || !Includes(target)))
            throw new InvalidOperationException("请重新核对设备和接收范围。");
        var item=new HistoryRequest(connectionId,target,token);
        historyRequest=item;
        const string action="desktop-history";
        var request=item.Id;
        _=WriteHistory(item,group ? new {action,connectionId,request,jid=target,token,anchor}
                                 : new {action,connectionId,request,phone=target,anchor});
        return item;
    }

    async Task WriteHistory(HistoryRequest item,object command)
    {
        try {await Write(command,item.Connection,stop.Token);}
        catch {item.Reply.TrySetResult(default);}
    }

    void ReceiveHistory(JsonElement data)
    {
        var item=historyRequest;
        if(item==null || item.Connection!=Connection || data.Text("connectionId")!=item.Connection ||
            data.Text("request")!=item.Id || data.Text("token")!=item.Grant || ArchiveWaiting)return;
        if(item.Grant=="")
        {
            if(role!="assistant" || data.Text("phone")!=item.Target || data.Text("jid")!="")return;
            // A later snapshot must not retroactively authorize an already received page.
            if(data.Flag("archived") && !ArchiveVerified){item.Reply.TrySetResult(default);return;}
        }
        else if(data.Text("jid")!=item.Target || data.Text("phone")!="" ||
                !Selected(item.Connection,item.Target,item.Grant))return;
        item.Reply.TrySetResult(data.Clone());
    }

    internal void EndHistory(HistoryRequest item)
    {
        if(historyRequest!=item)return;
        historyRequest=null;
        if(Connection==item.Connection && !item.Reply.Task.IsCompleted)
            _=WriteHistory(item,new {action="desktop-history-cancel",request=item.Id,connectionId=item.Connection});
    }
}
