using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nexus;

internal sealed partial class WahaClient
{
    internal sealed record RoomMessage(string Id,string Body,bool FromMe,long At,string Sender,int? Ack=null,bool ReceiptOnly=false,
        string Filename="",byte[]? Bytes=null)
    {
        internal Message AsFile()=>new(Id,Body,FromMe,At,Filename:Filename);
        public override string ToString()=>"WAHA group message";
    }

    internal Task<Page<RoomMessage>> RoomMessages(string me,string group,int offset,int limit,CancellationToken token,
        Func<RoomMessage,bool>? allowMedia=null)
    {
        if(!GroupsCatalog.GroupId(group)) throw new Failure("请核对完整群编号。");
        var resource="chats/"+Uri.EscapeDataString(group)+"/messages";
        HashSet<string> pending=[];
        Parsed<RoomMessage> Parse(JsonElement row)
        {
            var result=ParseRoom(row,me,group,allowMedia!=null);
            // Keep the page boundary even when its file was already committed.
            if(result.Download && result.Value is {} item && (!pending.Add(item.Id) || !allowMedia!(item)))
                return new(item with {ReceiptOnly=true,Body="",Filename=""});
            return result;
        }
        async Task<RoomMessage?> Download(JsonElement row,RoomMessage item,CancellationToken ct)
        {
            var media=await DownloadMedia(row,item.AsFile(),resource,me,group,ct,item.Sender).ConfigureAwait(false);
            if(media?.Attachment==null)return null;
            var body=SeatOnline.FileBody(media.Filename,media.Body);
            return body.Length>16000?null:item with { Body=body,Filename=media.Filename,Bytes=media.Attachment };
        }
        return ReadPage(me,resource,offset,limit,Parse,token,Download);
    }

    internal async Task<Sent> SendRoom(string me,string group,string text,bool confirm,CancellationToken token,
        Action? beforePost=null,string filename="",byte[]? attachment=null,SeatOnline.Quote? replyTo=null)
    {
        if(!confirm) throw new Failure("请先确认本次群消息发送。");
        if(!GroupsCatalog.GroupId(group)) throw new Failure("请核对完整群编号。");
        if(text.Length>(attachment==null?16000:1024) || text.Contains('\0'))
            throw new Failure("群消息最多 16000 个字符，附件说明最多 1024 个字符。");
        // The stored group key omits the participant. WEBJS needs it when quoting a member.
        var quote=replyTo==null?null:RoomKey(group,replyTo.Outgoing,replyTo.Id)+
            (replyTo.Outgoing?"":"_"+replyTo.Sender[1..]+"@c.us");
        var (path,body)=MessagePost(group,text,filename,attachment,quote);
        await Read(async ct=>{
            await RequireSameSession(me,ct).ConfigureAwait(false);
            return true;
        },token).ConfigureAwait(false);
        return await Post(path,body,async (response,ct)=>{
            var data=await ReadBody(response,1024*1024,ct).ConfigureAwait(false);
            using var document=ParseJson(data.Body);
            var row=document.RootElement;
            if(RoomIdentity(row,me,group) is not {FromMe:true} identity ||
                attachment==null && Present(Field(row,"body")) && Text(row,"body")!=text ||
                attachment!=null && !FileReceipt(row,text)) throw InvalidResponse();
            await RequireSameSession(me,ct).ConfigureAwait(false);
            var ack=DeliveryAck(row);
            if(ack==null && Present(Field(row,"ack"))) throw InvalidResponse();
            if(ack==-1) throw new Refused("WAHA 报告群消息发送失败，请核对会话。");
            long at=Seconds(Field(row,"timestamp"));
            return new Sent(identity.Id,at==0?DateTimeOffset.UtcNow.ToUnixTimeSeconds():at,ack);
        },"发送结果未知，请先在手机核对这条群消息，避免重复发送。",token,beforePost).ConfigureAwait(false);
    }

    static bool RoomMedia(string type)=>type is "image" or "video" or "audio" or "ptt" or "document";

    static bool FileReceipt(JsonElement row,string caption)
    {
        var data=Field(row,"_data");
        bool Mismatch(JsonElement obj)=>Present(Field(obj,"caption")) && Text(obj,"caption")!=caption;
        bool confirmed=false;
        foreach(var part in new[]{row,data})
        {
            if(Mismatch(part))return false;
            var media=Field(part,"hasMedia");
            if(Present(media) && media.ValueKind!=JsonValueKind.True || Text(part,"type") is "chat" or "text")
                return false;
            confirmed|=media.ValueKind==JsonValueKind.True || Field(part,"media").ValueKind==JsonValueKind.Object ||
                RoomMedia(Text(part,"type"));
        }
        var message=MessagePayload(data);
        var inner=Field(Field(message,"documentWithCaptionMessage"),"message");
        if(Present(inner))message=inner;
        if(message.ValueKind==JsonValueKind.Object)
            foreach(var part in message.EnumerateObject())
            {
                if(part.Value.ValueKind!=JsonValueKind.Object ||
                   part.Name is not ("imageMessage" or "documentMessage" or "audioMessage" or "videoMessage"))continue;
                if(Mismatch(part.Value))return false;
                confirmed=true;
            }
        return confirmed;
    }

    Parsed<RoomMessage> ParseRoom(JsonElement row,string me,string group,bool receiveMedia)
    {
        var data=Field(row,"_data");
        bool file=false;
        foreach(var obj in new[]{row,data})
        {
            var media=Field(obj,"hasMedia");
            var type=Field(obj,"type");
            if(Present(media) && media.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                Present(type) && type.ValueKind!=JsonValueKind.String) return new(null);
            var kind=Text(obj,"type");
            bool attachment=RoomMedia(kind) || kind=="sticker";
            file|=media.ValueKind==JsonValueKind.True || Present(Field(obj,"media")) || attachment;
            if(!attachment && kind is not ("" or "chat" or "text") ||
                Field(obj,"viewOnce").ValueKind==JsonValueKind.True ||
                Field(obj,"isViewOnce").ValueKind==JsonValueKind.True) return new(null,true);
        }
        var payload=MessagePayload(data);
        // Some bridges expose a caption in body without setting hasMedia.
        if(ViewOnce(payload))return new(null,true);
        file|=FilePayload(payload);
        if(RoomIdentity(row,me,group) is not {} identity)return new(null,file&&!receiveMedia);
        var at=Seconds(Field(row,"timestamp"));
        if(file)
        {
            // Outgoing media only advance the ACK of an already recorded send.
            if(identity.FromMe && DeliveryAck(row) is int ack)
                return new(new RoomMessage(identity.Id,"",true,0,me,ack,ReceiptOnly:true));
            if(!receiveMedia || identity.FromMe || !identity.Sender.StartsWith('+') || at==0 ||
               Field(row,"hasMedia").ValueKind!=JsonValueKind.True)return new(null,true);
            var info=Field(row,"media");
            var name=MediaName(info);
            var caption=MediaCaption(row,payload);
            if(caption==null || caption.Length>16000 || caption.Contains('\0') ||
               name=="" && (Text(info,"mimetype")!="" || Text(info,"url")!=""))return new(null,true);
            return new(new RoomMessage(identity.Id,caption,false,at,identity.Sender,Filename:name),Download:true);
        }
        string body=Text(row,"body");
        if(body=="")body=Text(payload,"conversation");
        if(body=="")body=Text(Field(payload,"extendedTextMessage"),"text");
        if(at==0 || string.IsNullOrWhiteSpace(body) || body.Length>16000 || body.Contains('\0'))return new(null);
        return new(new RoomMessage(identity.Id,body,identity.FromMe,at,identity.Sender,
            identity.FromMe?DeliveryAck(row):null));
    }

    // Both transports may deliver the same group message after a switch.
    internal static string RoomKey(string group,bool outgoing,string key)
    {
        if(key.Length>140)key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return (outgoing?"true_":"false_")+group+"_"+key;
    }

    internal static string RoomAuthor(string id)
    {
        if(Regex.IsMatch(id,@"\A[0-9]{1,22}(?::[0-9]{1,5})?@lid\z"))
        {
            int split=id.IndexOf(':');
            return split>0?id[..split]+"@lid":id;
        }
        return Jid(id).Phone;
    }

    // A group is the remote chat. Its participant is a separate identity and
    // must agree across the serialized ID, nested keys and message endpoints.
    (string Id,bool FromMe,string Sender)? RoomIdentity(JsonElement row,string me,string group)
    {
        bool? outgoing=null;
        bool matched=false;
        string sender="",key="";
        bool Direction(bool value)=>(outgoing??=value)==value;
        bool Remote(string id)=>matched=id==group;
        bool Participant(string id)
        {
            var name=RoomAuthor(id);
            if(name=="" || sender!="" && sender!=name) return false;
            sender=name;
            return true;
        }
        bool Identifier(string value)
        {
            if(value.StartsWith("true_",StringComparison.Ordinal) || value.StartsWith("false_",StringComparison.Ordinal))
            {
                int start=value[0]=='t'?5:6;
                int end=value.IndexOf('_',start);
                if(!Direction(start==5) || end<0 || !Remote(value[start..end])) return false;
                value=value[(end+1)..];
                // Some engines append the author. Verify it, but use the same
                // message key as a later page or receipt without that suffix.
                if(value.Contains('@'))
                {
                    int suffix=value.LastIndexOf('_');
                    if(suffix<=0 || !Participant(value[(suffix+1)..])) return false;
                    value=value[..suffix];
                }
            }
            if(value.Length is 0 or >2048 || value.Any(c=>c=='@' || char.IsWhiteSpace(c) || char.IsControl(c))) return false;
            if(key=="") key=value;
            return key==value;
        }
        var data=Field(row,"_data");
        var ids=new[]{Field(row,"id"),Field(data,"id"),Field(data,"key"),Field(row,"key")};
        foreach(var obj in ids.Append(row).Append(data))
        {
            if(Field(obj,"isBroadcast").ValueKind==JsonValueKind.True ||
                Field(obj,"isGroup").ValueKind==JsonValueKind.False ||
                Present(Field(obj,"session")) && Text(obj,"session")!=session) return null;
            var direction=Field(obj,"fromMe");
            if(Present(direction) && (direction.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !Direction(direction.GetBoolean()))) return null;
            foreach(string name in new[]{"chatId","remote","remoteJid"})
                if(Present(Field(obj,name)) && !Remote(GroupAddress(Field(obj,name)))) return null;
            foreach(string name in new[]{"author","participant"})
                if(Present(Field(obj,name)) && !Participant(GroupAddress(Field(obj,name)))) return null;
        }
        foreach(var id in ids)
        {
            if(!Present(id)) continue;
            if(id.ValueKind==JsonValueKind.String)
            {
                if(!Identifier(id.GetString()!)) return null;
            }
            else if(id.ValueKind==JsonValueKind.Object)
            {
                if(Present(Field(id,"_serialized")) && !Identifier(Text(id,"_serialized")) ||
                    Present(Field(id,"id")) && !Identifier(Text(id,"id"))) return null;
            }
            else return null;
        }
        foreach(var obj in new[]{row,data})
        {
            var from=Field(obj,"from");
            var to=Field(obj,"to");
            bool fromGroup=GroupAddress(from)==group,toGroup=GroupAddress(to)==group;
            matched|=fromGroup || toGroup;
            if(Present(from) && !fromGroup && (!Participant(GroupAddress(from)) || !Direction(sender==me))) return null;
            if(Present(to) && !toGroup && (Address(to).Phone!=me || !Direction(false))) return null;
            if(Present(from) && Present(to) && !fromGroup && !toGroup) return null;
        }
        if(key=="" || !matched || outgoing==null) return null;
        if(outgoing==true && sender=="") sender=me;
        if(sender=="" || (sender==me)!=outgoing) return null;
        return (RoomKey(group,outgoing.Value,key),outgoing.Value,sender);
    }
}
