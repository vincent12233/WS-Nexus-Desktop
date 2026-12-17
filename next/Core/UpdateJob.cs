using System.Text.Json;

namespace Nexus;

// A checked release belongs to one unlocked window. No package is executed,
// and the update client has no access to the workspace connection or its contents.
internal sealed class UpdateJob(Func<PackageFeed>? create=null,string? folder=null)
{
    static readonly Version Current=Version.Parse(typeof(UpdateJob).Assembly.GetName().Version!.ToString(3));
    sealed class Check(PackageFeed feed) : IDisposable
    {
        internal string Ticket {get;}=Guid.NewGuid().ToString("N");
        internal readonly PackageFeed Feed=feed;
        internal readonly CancellationTokenSource Cancel=new(TimeSpan.FromSeconds(45));
        internal Task<PackageFeed.Release> Request=null!;
        internal Task<string>? Transfer;
        internal long Bytes;

        public void Dispose()
        {
            Cancel.Cancel();
            Feed.Dispose();
            Cancel.Dispose();
        }
    }

    Check? current;
    public void Stop()
    {
        current?.Dispose();
        current=null;
    }

    public object Run(string action,JsonElement args)
    {
        if(action=="update.check")
        {
            if(!args.Flag("confirmed"))throw new ArgumentException("请确认从本项目的 GitHub 发行页检查版本。");
            var token=args.Text("token",512);
            Stop();
            var job=current=new Check(create?.Invoke()??new PackageFeed());
            var ct=job.Cancel.Token;
            job.Request=Task.Run(()=>job.Feed.LatestAsync(token,ct),ct);
            return new {ticket=job.Ticket};
        }
        var item=current;
        if(item==null || item.Ticket!=args.Text("ticket"))throw new InvalidOperationException("本次检查已结束，请重新检查。");
        if(action=="update.stop"){Stop();return new {};}
        if(action=="update.download")
        {
            if(!args.Flag("confirmed") || !item.Request.IsCompletedSuccessfully || item.Transfer!=null)
                throw new InvalidOperationException("请先检查版本，再单独确认下载。");
            var selected=item.Request.Result;
            if(selected.Version<=Current || args.Text("digest")!=selected.Digest)
                throw new InvalidOperationException("版本不适用或校验信息有变，请重新检查。");
            var destination=folder??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads","WS Nexus");
            var token=args.Text("token",512);
            item.Cancel.CancelAfter(TimeSpan.FromMinutes(15));
            var ct=item.Cancel.Token;
            item.Transfer=Task.Run(()=>item.Feed.DownloadAsync(selected,destination,token,
                n=>Interlocked.Exchange(ref item.Bytes,n),ct),ct);
            return new {ticket=item.Ticket};
        }

        if(!item.Request.IsCompleted)return new {state="checking"};
        try
        {
            var release=item.Request.GetAwaiter().GetResult();
            if(item.Transfer==null)
            {
                item.Cancel.CancelAfter(Timeout.Infinite);
                return new {state="checked",newer=release.Version>Current,version=release.Version.ToString(),
                    release.Filename,release.Digest,release.Size};
            }
            if(!item.Transfer.IsCompleted)return new {state="downloading",bytes=Interlocked.Read(ref item.Bytes)};
            string path=item.Transfer.GetAwaiter().GetResult();
            Stop();
            return new {state="saved",path};
        }
        catch(Exception error)
        {
            Stop();
            throw new InvalidOperationException(error switch {
                InvalidDataException or InvalidOperationException=>error.Message,
                OperationCanceledException=>"请求超时或已取消。",
                UnauthorizedAccessException=>"无法写入下载目录，请检查本机权限。",
                IOException=>"读取更新资料或写入文件失败，请检查网络及磁盘空间。",
                _=>"无法核对发布信息，请检查网络或稍后重试。"
            });
        }
    }
}
