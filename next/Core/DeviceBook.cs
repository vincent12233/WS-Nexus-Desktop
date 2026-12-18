using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Nexus;

internal sealed partial class DeviceImport
{
    object BookAction(SqliteConnection db,string action,JsonElement args)
    {
        if(!jobs.TryGetValue(args.Text("ticket",32),out var job) || job.Account!=args.Text("account",30) ||
            job.Role!="assistant" || !job.Background)
            throw new InvalidOperationException("请先为该助理开启全部私聊的在线连接。");
        return job.Book(db,action,args);
    }

    sealed partial class Job
    {
        sealed class BookRequest(int approval,CancellationTokenSource cancel,Task<BookResult> result)
        {
            internal readonly string Id=Guid.NewGuid().ToString("N");
            internal readonly int Approval=approval;
            internal readonly CancellationTokenSource Cancel=cancel;
            internal readonly Task<BookResult> Result=result;
            internal int Offset;
        }
        BookRequest? book;

        void StopBook()
        {
            if(book==null)return;
            book.Cancel.Cancel();
            book.Cancel.Dispose();
            book=null;
        }

        public void ExpireBook()
        {
            if(book is {} current && (current.Cancel.IsCancellationRequested || current.Approval!=ApprovalVersion ||
                phase=="reconnecting" || direct!=null && (direct.Status!="WORKING" || direct.ContactsPaused)))StopBook();
        }

        public object Book(SqliteConnection db,string action,JsonElement args)
        {
            ExpireBook();
            if(action=="device.book")
            {
                CheckAccess(db);
                if(!args.Flag("confirm") || args.Int("approval",-1)!=ApprovalVersion)
                    throw new InvalidOperationException("请重新核对助理并确认读取通讯录。");
                if(contact!=null || known!=null || phone=="" || phase is not ("online" or "waiting" or "syncing") ||
                    direct!=null && (direct.Status!="WORKING" || direct.ContactsPaused))
                    throw new InvalidOperationException("请确认助理已在线，接收范围为全部私聊，并等待归档核对完成。");
                if(book!=null)throw new InvalidOperationException("正在读取此助理的通讯录，请稍后再试。");
                var cts=CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                cts.CancelAfter(TimeSpan.FromMinutes(1));
                book=new(ApprovalVersion,cts,direct!=null?direct.ReadBook(cts.Token):client!.ReadBook(phone,cts.Token));
                return new {operation=book.Id};
            }
            if(book is not {} current || current.Id!=args.Text("operation",32))
                throw new InvalidOperationException("本次通讯录读取已结束，请重新核对。");
            if(action=="device.bookCancel"){StopBook();return new {cancelled=true};}
            if(action!="device.bookPoll")throw new ArgumentException("未知通讯录操作。");
            try
            {
                CheckAccess(db);
                if(!current.Result.IsCompleted)return new {phase="waiting"};
                var result=current.Result.GetAwaiter().GetResult();
                // Bound each UI response, including for very long display names.
                var page=result.Rows.AsSpan(current.Offset,Math.Min(500,result.Rows.Length-current.Offset)).ToArray();
                var sql=new ModuleDb(db);
                var excluded=sql.Rows("""
                    SELECT value FROM json_each($p0)
                    WHERE EXISTS(SELECT 1 FROM crm_excluded WHERE phone IN (value,substr(value,2)))
                    """,r=>r.GetString(0),JsonSerializer.Serialize(page.Select(r=>r.Phone))).ToHashSet();
                var rows=page.Where(row=>row.Phone!=phone && !excluded.Contains(row.Phone)).ToArray();
                if(current.Approval!=ApprovalVersion || direct!=null && (direct.Status!="WORKING" || direct.ContactsPaused))
                    throw Changed();
                current.Offset+=page.Length;
                bool more=current.Offset<result.Rows.Length;
                if(!more)StopBook();
                return new {phase=more?"reading":"done",rows,result.Truncated,transport=Direct?"device":"waha"};
            }
            catch {StopBook();throw;}
        }
    }
}
