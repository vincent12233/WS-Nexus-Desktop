using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexus;

internal interface ICatalogReader : IDisposable
{
    (string Status,string Jid) Poll();
}

// Only the isolated Windows QA host supplies a reader. No pipe request can write
// to the workspace. Review and commit still go through the ordinary catalog import.
internal sealed class CatalogBridge(Func<string,ICatalogReader>? open)
{
    sealed record Request(string Ticket,string Title,long Generation,GroupsCatalog.Monitor Monitor,ICatalogReader Reader);
    Request? current;

    public void Stop()
    {
        var reader=current?.Reader;
        current=null;
        reader?.Dispose();
    }

    internal object Run(SqliteConnection db,string action,JsonElement args,bool local)
    {
        if(action=="catalogBridge.info") return new {available=local && open!=null};
        if(!local || open==null)throw new InvalidOperationException("此连接器仅用于 Windows 独立验收工作区。");
        var sql=new ModuleDb(db);
        if(action=="catalogBridge.start")
        {
            string title=args.Text("title",120);
            if(!args.Flag("confirm") || title=="" || title.Any(char.IsControl))
                throw new ArgumentException("请核实准确群名并确认连接。");
            long generation=Maintenance.Generation(sql,"");
            var monitor=GroupsCatalog.RequireCurrent(sql,args,generation);
            Maintenance.RequireReceiver(sql,"","monitor");
            Stop();
            string ticket=Guid.NewGuid().ToString("N");
            current=new(ticket,title,generation,monitor,open(title));
            return new {ticket};
        }
        if(current is not { } request || request.Ticket!=args.Text("ticket",32))
            throw new InvalidOperationException("此次单群核对已结束。");
        if(action=="catalogBridge.stop"){Stop();return new {};}
        try
        {
            if(request.Generation!=Maintenance.Generation(sql,"") || request.Monitor!=GroupsCatalog.Current(sql))
                throw new InvalidOperationException("监控号或接收授权已变化，请重新连接。");
            Maintenance.RequireReceiver(sql,"","monitor");
            var (status,jid)=request.Reader.Poll();
            if(jid!="")
            {
                if(!GroupsCatalog.GroupId(jid)) throw new InvalidDataException("群编号无效，请重新核对。");
                Stop();
            }
            return new {status,jid,title=request.Title,stamp=jid==""?"":DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss",System.Globalization.CultureInfo.InvariantCulture)};
        }
        catch { Stop(); throw; }
    }
}
