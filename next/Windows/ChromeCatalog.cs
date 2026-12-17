using System.IO.Pipes;
using System.Text.Json;
using WSNexus;

namespace Nexus.Windows;

// The legacy Chrome host opens a separate pipe connection for each frame.
// One reader can deliver one candidate to the normal, manual directory review.
internal sealed class ChromeCatalog : ICatalogReader
{
    readonly string title;
    readonly CancellationTokenSource lifetime;
    readonly Task<string> listener;
    volatile string status="等待 Chrome 连接指定群";
    bool scoped,disposed;

    internal ChromeCatalog(string title) : this(title,GroupPipeProtocol.PipeName,TimeSpan.FromSeconds(60)) { }

    internal ChromeCatalog(string title,string name,TimeSpan timeout)
    {
        if(string.IsNullOrWhiteSpace(title) || title.Length>120 || title.Any(char.IsControl))
            throw new ArgumentException("请核对准确群名。");
        this.title=title;
        NamedPipeServerStream pipe;
        try
        {
            pipe=new(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly|PipeOptions.FirstPipeInstance);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("无法独占 Chrome 群目录连接，请先关闭其他群目录核对窗口。");
        }
        lifetime=new(timeout);
        listener=Task.Run(()=>Listen(pipe,lifetime.Token));
    }

    public (string Status,string Jid) Poll()
    {
        if(disposed)throw new InvalidOperationException("此次单群核对已结束。");
        if(!listener.IsCompleted)return (status,"");
        var jid=listener.GetAwaiter().GetResult();
        if(jid=="")throw new InvalidOperationException(status);
        return ("已收到指定群编号，请核对后再导入。",jid);
    }

    public void Dispose()
    {
        if(disposed)return;
        disposed=true;
        lifetime.Cancel();
        // Release the user-scoped pipe before another review can begin.
        listener.GetAwaiter().GetResult();
        lifetime.Dispose();
    }

    async Task<string> Listen(NamedPipeServerStream pipe,CancellationToken stop)
    {
        using var server=pipe;
        string jid="";
        try
        {
            while(jid=="")
            {
                await pipe.WaitForConnectionAsync(stop);
                using var request=CancellationTokenSource.CreateLinkedTokenSource(stop);
                request.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    object reply;
                    try
                    {
                        var frame=await GroupPipeProtocol.Read(pipe,request.Token);
                        request.Token.ThrowIfCancellationRequested();
                        reply=Handle(frame,out jid);
                    }
                    catch(Exception e) when(e is InvalidDataException or JsonException or InvalidOperationException)
                    {
                        status="已拒绝无效请求，请核对指定群名和群编号。";
                        reply=new {state="rejected"};
                    }
                    await GroupPipeProtocol.Send(pipe,JsonSerializer.SerializeToUtf8Bytes(reply),request.Token);
                    // The host closes its handle after reading the reply. Disconnecting
                    // first on Windows can discard a response still in the pipe buffer.
                    _=await pipe.ReadAsync(new byte[1],request.Token);
                }
                catch(Exception e) when(e is IOException or OperationCanceledException) { }
                finally { pipe.Disconnect(); }
            }
        }
        catch(OperationCanceledException) { status="等待 Chrome 群目录超时，请重新核对。"; }
        catch(IOException) { status="Chrome 群目录连接已中断，请重新核对。"; }
        return jid;
    }

    object Handle(byte[] frame,out string jid)
    {
        jid="";
        using var json=JsonDocument.Parse(frame,new JsonDocumentOptions {AllowDuplicateProperties=false});
        var data=json.RootElement;
        if(data.ValueKind!=JsonValueKind.Object)throw new InvalidDataException();
        string Field(string key)=>data.TryGetProperty(key,out var value) && value.ValueKind==JsonValueKind.String
            ?value.GetString()!:throw new InvalidDataException();
        var op=Field("op");
        int fields=data.EnumerateObject().Count();
        if(op=="scope" && fields==1)
        {
            scoped=true;
            status="Chrome 已连接，正在核对群目录。";
            return new {state="ready",title};
        }
        if(!scoped)throw new InvalidDataException();
        if(op=="waiting" && fields is 1 or 2)
        {
            status=fields==1?"等待可核对的群编号。":Field("reason") switch {
                "no-row"=>"列表尚未显示指定群。",
                "row-changed"=>"群目录正在更新。",
                "ambiguous"=>"同名群对应多个编号，请先核对。",
                "no-store"=>"已找到群名，网页缺少可用目录。",
                "no-index"=>"群目录无法按群名精确查询。",
                "no-key"=>"群目录中没有对应的编号。",
                "invalid-key"=>"群目录返回的编号无效。",
                "lookup-error"=>"浏览器查询群目录失败。",
                _=>throw new InvalidDataException()
            };
            return new {state="waiting"};
        }
        if(op!="observe" || fields!=3 || Field("title")!=title)throw new InvalidDataException();
        string candidate=Field("jid");
        if(!GroupsCatalog.GroupId(candidate))throw new InvalidDataException();
        jid=candidate;
        return new {state="saved"};
    }
}
