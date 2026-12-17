using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nexus;

internal sealed partial class WahaClient
{
    const int MediaLimit=8*1024*1024;
    internal int MediaIssues {get;private set;}
    // This is only a shortcut for recent committed IDs. SQL remains the authority on replay.
    readonly HashSet<string> savedFiles=new(StringComparer.Ordinal);
    readonly Queue<string> recentFiles=new();
    internal bool SavedFile(string id)=>savedFiles.Contains(id);

    internal void RememberMedia(IEnumerable<Message> rows)
    {
        foreach(var row in rows)
        {
            if(row.Attachment==null || !savedFiles.Add(row.Id)) continue;
            recentFiles.Enqueue(row.Id);
            if(recentFiles.Count>1024) savedFiles.Remove(recentFiles.Dequeue());
        }
    }

    // Only the current file may supply a caption. Never descend into quoted messages.
    // Keep missing text distinct from a literal "[附件]" until the detail has been checked.
    static string? MediaCaption(JsonElement row,JsonElement payload)
    {
        var body=Text(row,"body");
        if(string.IsNullOrWhiteSpace(body))body="";
        var wrapped=Field(Field(payload,"documentWithCaptionMessage"),"message");
        if(Present(wrapped) && !Present(Field(wrapped,"documentMessage")))return null;
        foreach(var part in new[]{row,Field(row,"_data"),Field(payload,"imageMessage"),Field(payload,"videoMessage"),
            Field(payload,"documentMessage"),Field(wrapped,"documentMessage")})
        {
            if(Field(part,"viewOnce").ValueKind==JsonValueKind.True)return null;
            var caption=Text(part,"caption");
            if(string.IsNullOrWhiteSpace(caption))continue;
            if(body!="" && body!=caption)return null;
            body=caption;
        }
        return body;
    }

    static string MediaName(JsonElement media) => MediaName(Text(media,"filename"),Text(media,"mimetype"));

    // Use a known extension even when the source filename disagrees with the MIME type.
    internal static string MediaName(string raw,string mime)
    {
        string ext=mime.Split(';',2)[0].Trim().ToLowerInvariant() switch {
            "image/jpeg" or "image/jpg"=>"jpg", "image/png"=>"png", "image/webp"=>"webp",
            "audio/ogg" or "audio/opus"=>"ogg", "audio/mpeg" or "audio/mp3"=>"mp3",
            "audio/wav" or "audio/x-wav"=>"wav", "audio/mp4" or "audio/x-m4a"=>"m4a",
            "video/mp4"=>"mp4", "text/plain"=>"txt", "application/pdf"=>"pdf",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"=>"xlsx",
            _=>""
        };
        if(ext=="") return "";
        var name=raw.Length>512?"":raw.Replace('\\','/').Split('/')[^1];
        int dot=name.LastIndexOf('.');
        if(dot>=0) name=name[..dot];
        name=Regex.Replace(name,@"[^\p{L}\p{N} _()（）.\-]","_").Trim(' ','.');
        if(name.Length>140) name=name[..140].TrimEnd(' ','.');
        if(name=="" || Regex.IsMatch(name,@"^(CON|AUX|NUL|PRN|COM[0-9]|LPT[0-9])(\.|$)",RegexOptions.IgnoreCase))
            name=ext switch {"jpg" or "png" or "webp"=>"图片","mp3" or "wav" or "m4a" or "ogg"=>"语音","mp4"=>"视频",_=>"附件"};
        return name+"."+ext;
    }

    internal static bool ValidMedia(ReadOnlySpan<byte> data,string filename) => Path.GetExtension(filename) switch {
        ".jpg" or ".jpeg"=>data.StartsWith((ReadOnlySpan<byte>)[0xff,0xd8,0xff]), ".png"=>data.StartsWith(PngSignature),
        ".webp"=>data.StartsWith("RIFF"u8) && data.Length>=12 && data[8..].StartsWith("WEBP"u8),
        ".wav"=>data.StartsWith("RIFF"u8) && data.Length>=12 && data[8..].StartsWith("WAVE"u8),
        ".mp3"=>data.StartsWith("ID3"u8) || data.Length>=2 && data[0]==255 && (data[1]&224)==224,
        ".ogg"=>data.StartsWith("OggS"u8), ".m4a" or ".mp4"=>data.Length>=12 && data[4..].StartsWith("ftyp"u8),
        ".pdf"=>data.StartsWith("%PDF-"u8), ".xlsx"=>data.StartsWith("PK\x03\x04"u8),
        ".txt"=>data.Length>0 && !data.Contains((byte)0), _=>false
    };

    // WAHA returns a URL even for local media. Never follow it. Rebuild a fixed local
    // route only when the advertised file belongs to this session and this message.
    string? LocalFile(string url,string id,string raw)
    {
        if(!Uri.TryCreate(url,UriKind.Absolute,out var address) || address.Scheme!="http" ||
            address.Host is not ("127.0.0.1" or "localhost") || address.Port!=http.BaseAddress!.Port ||
            address.Query!="" || address.Fragment!="" || address.UserInfo!="" || url.Contains('\\')) return null;
        var parts=address.AbsolutePath.Split('/');
        if(parts.Length is not (4 or 5) || parts[1]!="api" || parts[2]!="files" ||
           parts.Length==5 && parts[3]!=session) return null;
        var file=Uri.UnescapeDataString(parts[^1]);
        int dot=file.LastIndexOf('.');
        if(dot<=0 || dot==file.Length-1 || file.Length>255 ||
            file[..dot]!=id && file[..dot]!=raw ||
            !file.All(c=>char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '@' or '.' or ':'))return null;
        return "files/"+(parts.Length==5?session+"/":"")+Uri.EscapeDataString(file);
    }

    async Task<Message?> DownloadMedia(JsonElement row,Message item,string resource,string me,string peer,CancellationToken token,
        string? roomSender=null,string? directoryLid=null)
    {
        Message? Skip()
        {
            MediaIssues++;
            return PrivateReceipt(item.Id,item.Ack,item.At);
        }
        if(SavedFile(item.Id))return item;
        var media=Field(row,"media");
        var raw=RawId(row);
        string url=Text(media,"url");
        string expected=Text(Field(row,"_data"),"filehash");
        if(Present(Field(media,"error")))return Skip();
        // A slow attachment must not repeatedly stall the same page of messages.
        using var file=CancellationTokenSource.CreateLinkedTokenSource(token);
        file.CancelAfter(timeout/4);
        // One extra GET across metadata and bytes, within the original file deadline.
        bool retried=false;
        async Task<ReadOnlyMemory<byte>> Fetch(string path,int limit)
        {
            try { return (await GetBytes(path,limit,file.Token).ConfigureAwait(false)).Body; }
            catch(Transient ex) when(!retried && ex is not Throttled)
            {
                retried=true;
                return (await GetBytes(path,limit,file.Token).ConfigureAwait(false)).Body;
            }
        }
        try
        {
            // With downloadMedia=false WAHA can omit all metadata. Request a single
            // verified message, never enable downloads for the entire history.
            if(url=="")
            {
                // Keep a verified LID or group author on the wire, but deduplicate by the stable key.
                bool serialized=roomSender!=null ? raw.StartsWith(item.Id+"_",StringComparison.Ordinal)
                    : raw.Split('_',3) is ["true" or "false",var remote,_] && Lid(Jid(remote))!=null;
                var key=serialized?raw:item.Id;
                if(key.IndexOfAny(['/','\\','?','#','%'])>=0)return Skip();
                var details=session+"/"+resource+"/"+Uri.EscapeDataString(key)+"?downloadMedia=true";
                using var response=ParseJson(await Fetch(details,512*1024).ConfigureAwait(false));
                var listed=Field(Field(row,"_data"),"key");
                row=response.RootElement;
                Message checkedItem;
                if(roomSender!=null)
                {
                    var detail=ParseRoom(row,me,peer,true);
                    if(!detail.Download || detail.Value?.Sender!=roomSender)return Skip();
                    checkedItem=detail.Value.AsFile();
                }
                else
                {
                    // A phone route can also supply an explicit LID in either half of the pair.
                    directoryLid??=Lid(Address(Field(listed,"remoteJid")))??Lid(Address(Field(listed,"remoteJidAlt")));
                    var detail=ParseMessage(row,me,peer,true,directoryLid);
                    if(detail.Value==null || !detail.Download && !detail.Value.ReceiptOnly)return Skip();
                    checkedItem=detail.Value;
                }
                if(checkedItem.Id!=item.Id || checkedItem.At!=item.At ||
                    item.Body!="" && checkedItem.Body!="" && checkedItem.Body!=item.Body ||
                    item.Filename!="" && checkedItem.Filename!="" && checkedItem.Filename!=item.Filename) return Skip();
                raw=RawId(row);
                string hash=Text(Field(row,"_data"),"filehash");
                if(expected!="" && hash!="" && expected!=hash)return Skip();
                if(expected=="")expected=hash;
                item=item with {Filename=checkedItem.Filename,Body=item.Body==""?checkedItem.Body:item.Body,
                    Ack=Workspace.MergeAck(item.Ack,checkedItem.Ack)};
                media=Field(row,"media");
                url=Text(media,"url");
                if(item.Filename=="" || Present(Field(media,"error"))) return Skip();
            }
            var path=LocalFile(url,item.Id,raw);
            if(path==null)return Skip();
            var bytes=await Fetch(path,MediaLimit).ConfigureAwait(false);
            if(!ValidMedia(bytes.Span,item.Filename) ||
                expected!="" && expected!=Convert.ToBase64String(SHA256.HashData(bytes.Span)))return Skip();
            return item with {Body=roomSender==null && item.Body==""?"[附件]":item.Body,Attachment=bytes.ToArray()};
        }
        catch(OperationCanceledException) when(file.IsCancellationRequested && !token.IsCancellationRequested) { return Skip(); }
        catch(Failure e) when(e is not (IdentityMismatch or AccessDenied or Throttled)) { return Skip(); }
        catch(Exception e) when(e is JsonException or IOException or HttpRequestException) { return Skip(); }
    }
}
