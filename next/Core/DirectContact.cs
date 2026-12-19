using System.Buffers.Binary;
using System.Text.Json;

namespace Nexus;

internal sealed partial class DirectClient
{
    sealed class ContactRequest
    {
        public readonly string Id=Guid.NewGuid().ToString("N");
        public readonly TaskCompletionSource<JsonElement> Result=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    // Background capture must never replace a visible preview or an explicit lookup.
    ContactRequest? contactRequest,thumbnailRequest,captureRequest;

    void ReceiveContact(JsonElement data)
    {
        string id=data.Text("request");
        var pending=Volatile.Read(ref contactRequest);
        if(pending?.Id!=id)pending=Volatile.Read(ref thumbnailRequest);
        if(pending?.Id!=id)pending=Volatile.Read(ref captureRequest);
        if(pending?.Id==id)pending.Result.TrySetResult(data.Clone());
    }

    internal async Task<object> LookupContact(string phone,bool photo,bool thumbnail,CancellationToken token)
    {
        var reply=await RequestContact(phone,photo,thumbnail,false,token);
        string name=reply.Text("name",256),pushname=reply.Text("pushname",256);
        string data=reply.Text("data",5_592_408);
        if(!photo && data!="")throw new InvalidOperationException("未授权读取头像。");
        string image=data==""?"":WahaClient.ContactImage(data);
        string note=photo && image==""?"设备未提供头像。":"";
        return new {name,pushname,photo=image,note,transport="device"};
    }

    internal async Task<(string Name,string Photo,string Retry)> CaptureProfile(string phone,bool name,bool photo,CancellationToken token)
    {
        var reply=await RequestContact(phone,photo,photo,true,token,name).ConfigureAwait(false);
        var label=name?WahaClient.GroupLabel(phone,reply.Text("pushname",256)):"";
        if(!photo)return (label,"","");
        string retry=reply.Text("retryPhoto");
        if(retry is "limited" or "transient")return (label,"",retry);
        const int maxBytes=512*1024;
        if(!reply.TryGetProperty("data",out var field) || field.ValueKind!=JsonValueKind.String ||
            field.GetString() is not {Length:>0 and <=(maxBytes+2)/3*4} data)return (label,"","");
        try { return (label,WahaClient.ContactImage(data,maxBytes:maxBytes),""); }
        catch(Exception ex) when(ex is FormatException or InvalidOperationException) { return (label,"",""); }
    }

    async Task<JsonElement> RequestContact(string phone,bool photo,bool thumbnail,bool capture,CancellationToken token,bool publicName=false)
    {
        var connectionId=Connection;
        int approval=ApprovalVersion;
        bool Allowed()=>role=="assistant" && active && connectionId!="" && Connection==connectionId && ApprovalVersion==approval &&
            !ContactsPaused && (!capture || ContactsReady) && Includes(phone) && (!photo || media);
        token.ThrowIfCancellationRequested();
        if(!Allowed())
            throw new InvalidOperationException("请重新核对设备连接、联系人和媒体授权。");
        var pending=new ContactRequest();
        if(capture)Interlocked.Exchange(ref captureRequest,pending);
        else if(thumbnail)Interlocked.Exchange(ref thumbnailRequest,pending);
        else Interlocked.Exchange(ref contactRequest,pending);
        string request=pending.Id;
        try
        {
            await Write(new {action="desktop-contact",connectionId,request,phone,photo,thumbnail,capture,publicName},connectionId,token);
            var reply=await pending.Result.Task.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if(!Allowed() || reply.Text("connectionId")!=connectionId || reply.Text("phone")!=phone ||
                reply.Text("result")!="ok" || reply.Flag("capture")!=capture || capture &&
                (reply.Flag("thumbnail")!=thumbnail || reply.Flag("publicName")!=publicName))
                throw new InvalidOperationException("未能核实该联系人，请检查接收范围、归档状态及设备连接。");
            return reply;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested)
        {
            if(Connection==connectionId && !stop.IsCancellationRequested)
                try { await Write(new {action="desktop-contact",connectionId,request,phone,photo,thumbnail,capture,publicName,cancel=true},connectionId,stop.Token); }
                catch(Exception ex) when(ex is IOException or OperationCanceledException or InvalidOperationException) { }
            throw;
        }
        finally
        {
            if(capture)Interlocked.CompareExchange(ref captureRequest,null,pending);
            else if(thumbnail)Interlocked.CompareExchange(ref thumbnailRequest,null,pending);
            else Interlocked.CompareExchange(ref contactRequest,null,pending);
        }
    }
}

internal sealed partial class WahaClient
{
    // Only display inline raster data. Derive the MIME type from the bytes, never from a device URL.
    internal static string ContactImage(string encoded,string? expected=null,int maxBytes=4*1024*1024)
    {
        var bytes=Convert.FromBase64String(encoded);
        ReadOnlySpan<byte> data=bytes;
        string mime="";
        if(data.Length is >=32 and <=4*1024*1024 && data.Length<=maxBytes)
        {
            if(ValidMedia(data,"a.png") && data[12..].StartsWith("IHDR"u8) && data[^8..].StartsWith("IEND"u8)
                && BinaryPrimitives.ReadUInt32BigEndian(data[16..]) is >0 and <=4096
                && BinaryPrimitives.ReadUInt32BigEndian(data[20..]) is >0 and <=4096)mime="image/png";
            else if(ValidMedia(data,"a.jpg") && data[^2]==0xff && data[^1]==0xd9)mime="image/jpeg";
            else if(ValidMedia(data,"a.webp") && BinaryPrimitives.ReadUInt32LittleEndian(data[4..])==data.Length-8
                && data[12..].StartsWith("VP8"u8))mime="image/webp";
        }
        if(mime=="" || expected!=null && MediaName("",expected)!=MediaName("",mime))
            throw new InvalidOperationException("设备头像格式或大小不受支持。");
        return "data:"+mime+";base64,"+Convert.ToBase64String(bytes);
    }
}
