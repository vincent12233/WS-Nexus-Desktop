using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Nexus;

// Manual update only. No browser URL, repository or verification key comes from the UI.
internal sealed class PackageFeed : IDisposable
{
    internal sealed record Release(Version Version,long Size,string Digest,long AssetId)
    {
        internal string Filename=>$"WS-Nexus-{Version}-Windows-x64.zip";
    }

    const string Api="https://api.github.com/repos/vincent12233/WS-Nexus-Next/releases/";
    const long MaxZip=1024L*1024*1024;
    readonly HttpClient client;
    readonly RSA publisher;
    Release? verified;

    internal PackageFeed():this(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false},Signer()) { }

    internal PackageFeed(HttpMessageHandler handler,RSAParameters key)
    {
        publisher=RSA.Create(key);
        client=new(handler){Timeout=Timeout.InfiniteTimeSpan};
    }

    static RSAParameters Signer()
    {
        using var input=typeof(PackageFeed).Assembly.GetManifestResourceStream("Nexus.ReleaseSigner")
            ?? throw new InvalidDataException("未找到更新验证证书。");
        using var bytes=new MemoryStream();
        input.CopyTo(bytes);
        using var certificate=X509CertificateLoader.LoadCertificate(bytes.ToArray());
        using var key=certificate.GetRSAPublicKey()??throw new InvalidDataException("更新验证证书无效。");
        return key.ExportParameters(false);
    }

    public void Dispose()
    {
        client.Dispose();
        publisher.Dispose();
    }

    async Task<HttpResponseMessage> Fetch(long? asset,string token,CancellationToken ct)
    {
        if(token.Length>512 || token.Any(c=>!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new InvalidDataException("请核对 GitHub 只读令牌格式。");
        Uri uri=new(Api+(asset==null?"latest":FormattableString.Invariant($"assets/{asset}")));
        for(int step=0;step<5;step++)
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,uri);
            request.Headers.UserAgent.ParseAdd("WS-Nexus-Next/1");
            request.Headers.Accept.ParseAdd(asset==null?"application/vnd.github+json":"application/octet-stream");
            if(step==0 && token!="")request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
            var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            if(response.StatusCode==HttpStatusCode.OK)return response;
            using(response)
            {
                if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if(asset==null || response.Headers.Location is not Uri location ||
                        !Uri.TryCreate(uri,location,out var next) || next.Scheme!="https" || !next.IsDefaultPort ||
                        next.UserInfo!="" || next.Host is not ("release-assets.githubusercontent.com" or
                            "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
                        throw new InvalidDataException("更新地址不属于受信任的 GitHub 发布资源。");
                    uri=next;
                    continue;
                }
                throw new InvalidOperationException(response.StatusCode switch {
                    HttpStatusCode.NotFound=>"未找到可访问的正式版，请检查发布状态及仓库读取权限。",
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden=>"GitHub 拒绝访问，请核对只读权限或稍后再试。",
                    _=>$"GitHub 更新服务返回 {(int)response.StatusCode}。"
                });
            }
        }
        throw new InvalidDataException("更新下载重定向次数过多。");
    }

    static InvalidDataException Invalid()=>new("正式版、更新清单或安装包信息不匹配。");

    async Task<JsonElement> Metadata(long? id,string token,CancellationToken ct,long? expected=null)
    {
        using var response=await Fetch(id,token,ct);
        var content=response.Content;
        int max=id==null?1048576:16384;
        long length=content.Headers.ContentLength??max;
        if(length>max)throw Invalid();
        await using var input=await content.ReadAsStreamAsync(ct);
        var bytes=new byte[length+1];
        int read=await input.ReadAtLeastAsync(bytes,bytes.Length,false,ct);
        if(read>length || content.Headers.ContentLength is long declared && read!=declared || expected!=null && read!=expected)throw Invalid();
        try {return JsonElement.Parse(bytes.AsSpan(0,read),new JsonDocumentOptions{AllowDuplicateProperties=false,MaxDepth=16});}
        catch(JsonException){throw Invalid();}
    }

    static JsonElement Field(JsonElement row,string name,JsonValueKind kind)
    {
        if(row.ValueKind!=JsonValueKind.Object || !row.TryGetProperty(name,out var field) || field.ValueKind!=kind)
            throw Invalid();
        return field;
    }
    static string Text(JsonElement row,string name)=>Field(row,name,JsonValueKind.String).GetString()!;
    static long Number(JsonElement row,string name)=>Field(row,name,JsonValueKind.Number).TryGetInt64(out var n) && n>0?n:throw Invalid();

    static (long Id,long Size) Asset(JsonElement release,string filename)
    {
        var assets=Field(release,"assets",JsonValueKind.Array).EnumerateArray()
            .Where(a=>Text(a,"name")==filename && Text(a,"state")=="uploaded").Take(2).ToArray();
        if(assets.Length!=1)throw new InvalidDataException("此正式版没有唯一可用的 "+filename+"。");
        return (Number(assets[0],"id"),Number(assets[0],"size"));
    }

    internal async Task<Release> LatestAsync(string token,CancellationToken cancellation)
    {
        verified=null;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var release=await Metadata(null,token,deadline.Token);
        Field(release,"draft",JsonValueKind.False);
        Field(release,"prerelease",JsonValueKind.False);
        var manifest=Asset(release,"update-next.json");
        if(manifest.Size>16384)throw Invalid();
        var data=await Metadata(manifest.Id,token,deadline.Token,manifest.Size);
        string v=Text(data,"version"),digest=Text(data,"sha256");
        long size=Number(data,"size");
        if(!Version.TryParse(v,out var version) || version.Build<0 || version.Revision>=0 || version.ToString()!=v ||
            Text(release,"tag_name")!="v"+v || size>MaxZip || digest.Length!=64 || !digest.All(char.IsAsciiHexDigitLower))
            throw Invalid();
        var package=Asset(release,$"WS-Nexus-{v}-Windows-x64.zip");
        if(package.Size!=size || package.Id==manifest.Id)throw Invalid();
        var signed=Encoding.ASCII.GetBytes(FormattableString.Invariant($"WSNexus/next/update/v1\nwin-x64\n{v}\n{size}\n{digest}\n"));
        var signature=new byte[publisher.KeySize/8];
        if(!Convert.TryFromBase64String(Text(data,"signature"),signature,out int length) || length!=signature.Length ||
            !publisher.VerifyData(signed,signature,HashAlgorithmName.SHA256,RSASignaturePadding.Pss))
            throw new InvalidDataException("未通过发布者签名验证，无法下载。");
        deadline.Token.ThrowIfCancellationRequested();
        return verified=new(version,size,digest,package.Id);
    }

    internal async Task<string> DownloadAsync(Release release,string directory,string token,Action<long> progress,CancellationToken cancellation)
    {
        if(!ReferenceEquals(verified,release) || verified==null)throw new InvalidOperationException("请重新检查更新并确认下载。");
        if(release.Version<=typeof(PackageFeed).Assembly.GetName().Version)throw new InvalidOperationException("只能下载更高版本。");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var ct=deadline.Token;
        ct.ThrowIfCancellationRequested();
        string folder=Path.GetFullPath(directory);
        string path=Path.Combine(folder,release.Filename);
        if(File.Exists(path))throw new InvalidOperationException("同名安装包已存在，请先核对原文件。");
        using var response=await Fetch(release.AssetId,token,ct);
        if(response.Content.Headers.ContentLength is long declared && declared!=release.Size)throw Invalid();
        await using var input=await response.Content.ReadAsStreamAsync(ct);
        Directory.CreateDirectory(folder);
        string temp=Path.Combine(folder,Guid.NewGuid().ToString("N")+".part");
        var file=new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,81920,true);
        try
        {
            await using(file)
            {
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var bytes=new byte[81920];
                long total=0;
                int n;
                while((n=await input.ReadAsync(bytes,ct))>0)
                {
                    total+=n;
                    if(total>release.Size)throw Invalid();
                    hash.AppendData(bytes,0,n);
                    await file.WriteAsync(bytes.AsMemory(0,n),ct);
                    progress(total);
                }
                if(total!=release.Size || Convert.ToHexStringLower(hash.GetHashAndReset())!=release.Digest)
                    throw new InvalidDataException("安装包长度或 SHA-256 与签名清单不符，未保存。");
                ct.ThrowIfCancellationRequested();
                file.Position=0;
                if(file.Read(bytes,0,4)!=4 || !bytes.AsSpan(0,4).SequenceEqual("PK\x03\x04"u8))throw Invalid();
                try
                {
                    using var zip=new ZipArchive(file,ZipArchiveMode.Read,leaveOpen:true);
                    if(zip.GetEntry("Nexus.Windows.exe")==null || zip.GetEntry("Install.cmd")==null ||
                       zip.GetEntry("Nexus.files.sha256")==null)throw Invalid();
                }
                catch(InvalidDataException){throw new InvalidDataException("下载的 ZIP 不完整或缺少安装文件。");}
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp,path);
            return path;
        }
        finally {File.Delete(temp);}
    }
}
