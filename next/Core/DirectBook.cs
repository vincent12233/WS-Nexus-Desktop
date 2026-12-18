using System.Text.Json;

namespace Nexus;

internal sealed partial class DirectClient
{
    sealed class BookPage(string request,string connection,int offset)
    {
        internal readonly string Id=request,Connection=connection;
        internal readonly int Offset=offset;
        internal readonly TaskCompletionSource<JsonElement> Result=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    BookPage? bookPage;

    void ReceiveBook(JsonElement data)
    {
        var page=Volatile.Read(ref bookPage);
        if(page==null || Connection!=page.Connection || data.Text("connectionId")!=page.Connection ||
            data.Text("request")!=page.Id || data.Int("offset",-1)!=page.Offset)return;
        page.Result.TrySetResult(data.Clone());
    }

    internal async Task<BookResult> ReadBook(CancellationToken token)
    {
        string request=Guid.NewGuid().ToString("N"),connectionId=Connection;
        int approval=ApprovalVersion;
        bool Ready()=>active && AllPrivate && !ContactsPaused && connectionId!="" &&
            Connection==connectionId && ApprovalVersion==approval;
        var rows=new List<BookContact>();
        int offset=0;
        while(Ready())
        {
            var page=new BookPage(request,connectionId,offset);
            // A cancelled continuation must not replace a newer request's reply slot.
            if(offset==0)Interlocked.Exchange(ref bookPage,page);
            else if(Interlocked.CompareExchange(ref bookPage,page,null)!=null)throw new OperationCanceledException(token);
            try
            {
                await Write(new {action="desktop-book",request,connectionId,offset},connectionId,token);
                var reply=await page.Result.Task.WaitAsync(token);
                if(!Ready() || reply.Text("result")!="ok" || !reply.TryGetProperty("rows",out var items) ||
                    items.ValueKind!=JsonValueKind.Array || items.GetArrayLength()>200 ||
                    offset+items.GetArrayLength()>10000 || reply.Flag("more") && items.GetArrayLength()==0)
                    throw new InvalidOperationException("设备未能提供此账号的通讯录，请核对授权和连接后重试。");
                foreach(var item in items.EnumerateArray())
                {
                    string phone=item.Text("phone",24);
                    if(!Includes(phone))continue;
                    rows.Add(new(phone,item.Text("name",256),item.Text("pushname",256),item.Text("uid",96)));
                }
                offset+=items.GetArrayLength();
                if(!reply.Flag("more") || offset==10000)
                    return new(rows.ToArray(),reply.Flag("truncated") || reply.Flag("more"));
            }
            catch
            {
                if(Connection==connectionId && !stop.IsCancellationRequested)
                    try { await Write(new {action="desktop-book",connectionId,request,cancel=true},connectionId,stop.Token); }
                    catch(Exception ex) when(ex is IOException or OperationCanceledException or InvalidOperationException) { }
                throw;
            }
            finally { Interlocked.CompareExchange(ref bookPage,null,page); }
        }
        throw new InvalidOperationException("设备连接已变化，请重新核对通讯录。");
    }
}
