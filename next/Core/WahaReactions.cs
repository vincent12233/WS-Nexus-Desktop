using System.Text.Json;

namespace Nexus;

internal sealed partial class WahaClient
{
    // A private reaction's author is independent of the direction of the original.
    static (string Peer,string Id,bool Outgoing,Reaction Value)? ReactionEvent(JsonElement row,string me)
    {
        var reaction=Field(row,"reaction");
        string target=Text(reaction,"messageId").Replace("@s.whatsapp.net_","@c.us_",StringComparison.Ordinal);
        var parts=target.Split('_',3);
        if(parts.Length!=3 || Field(row,"fromMe") is not {ValueKind:JsonValueKind.True or JsonValueKind.False} direction ||
            Field(reaction,"text") is not {ValueKind:JsonValueKind.String} text)return null;
        string peer=Jid(parts[1]).Phone,emoji=text.GetString()!;
        bool outgoing=parts[0]=="true",mine=direction.GetBoolean();
        string sender=mine?me:peer;
        string id=Text(row,"id").Replace("@s.whatsapp.net_","@c.us_",StringComparison.Ordinal);
        if(peer=="" || peer==me || DirectClient.ReferenceKey("wa:"+target,peer,outgoing)==null ||
            DirectClient.ReferenceKey("wa:"+id,peer,mine)==null || !Workspace.ValidReaction(emoji) ||
            Field(row,"isGroup").ValueKind==JsonValueKind.True || Field(row,"isBroadcast").ValueKind==JsonValueKind.True)return null;
        // WEBJS gives the actual sender as participant even for a private reaction.
        // NOWEB and GOWS instead use the chat address in "from" with no "to".
        var from=Address(Field(row,"from")).Phone;
        var to=Field(row,"to");
        var actor=Field(row,"participant");
        if(from!=sender && !(mine && !Present(to) && from==peer) ||
            Present(to) && Address(to).Phone!=(mine || Present(actor)?peer:me) ||
            Present(actor) && Address(actor).Phone!=sender)return null;

        // When an engine includes protocol keys, the envelope must agree with them.
        var data=Field(row,"_data");
        var raw=Field(MessagePayload(data),"reactionMessage");
        if(!Present(raw))raw=Field(Field(data,"Message"),"reactionMessage");
        bool Matches(JsonElement key,bool own,string expected)
        {
            if(!Present(key))return true;
            var remote=Field(key,"remoteJid");
            string token=Text(key,"id");
            return !NonPrivate(key) && Address(Present(remote)?remote:Field(key,"remoteJID")).Phone==peer &&
                Field(key,"fromMe").ValueKind==(own?JsonValueKind.True:JsonValueKind.False) &&
                DirectClient.Key(peer,own,token!=""?token:Text(key,"ID"))==expected;
        }
        if(!Matches(Field(data,"key"),mine,id) || !Matches(Field(raw,"key"),outgoing,target) ||
            Present(Field(raw,"text")) && Text(raw,"text")!=emoji)return null;
        long at=Milliseconds(Field(raw,"senderTimestampMs"));
        if(at==0)at=Milliseconds(Field(row,"timestamp"));
        if(at==0)return null;
        return (peer,target,outgoing,new(mine,emoji,at));
    }

    MessageStream? stream;

    Parsed<Message> PrivateMessage(JsonElement row,string me,string peer,bool media,string? lid=null)
    {
        if(Present(Field(row,"session")) && Text(row,"session")!=session)return new(null,true);
        if(Present(Field(row,"reaction")))
            return ReactionEvent(row,me) is {} e && e.Peer==peer
                ?new(new(e.Id,"",e.Outgoing,0,ReceiptOnly:true,Reactions:[e.Value])):new(null,true);
        var data=Field(row,"_data");
        if(Present(Field(MessagePayload(data),"reactionMessage")) ||
            Present(Field(Field(data,"Message"),"reactionMessage")))return new(null,true);
        var parsed=ParseMessage(row,me,peer,media,lid);
        if(parsed.Value is not {} message || message.Change=="revoke")return parsed;

        // An absent list is not a removal. Only retain dated, attributed values on this original.
        List<Reaction>? reactions=null;
        var history=Field(data,"reactions");
        if(history.ValueKind==JsonValueKind.Array)
        {
            // MessageIdentity already checked this original's explicit phone/LID pair.
            var origin=Field(data,"key");
            var remote=Address(Field(origin,"remoteJid"));
            var alt=Address(Field(origin,"remoteJidAlt"));
            var paired=remote.Phone==peer?Lid(alt):alt.Phone==peer?Lid(remote):null;
            bool Matches(Contact address)=>address.Phone==peer || paired!=null && Lid(address)==paired;
            foreach(var item in history.EnumerateArray())
            {
                var key=Field(item,"key");
                if(Field(key,"fromMe") is not {ValueKind:JsonValueKind.True or JsonValueKind.False} mine ||
                    !Matches(Address(Field(key,"remoteJid"))) || NonPrivate(key) ||
                    Text(key,"remoteJidAlt")!="" && !Matches(Address(Field(key,"remoteJidAlt"))) ||
                    Field(item,"text") is not {ValueKind:JsonValueKind.String} emoji || !Workspace.ValidReaction(emoji.GetString()!))continue;
                long at=Milliseconds(Field(item,"senderTimestampMs"));
                if(at>=message.At*1000 && at>0)(reactions??=[]).Add(new(mine.GetBoolean(),emoji.GetString()!,at));
            }
        }
        stream?.Append(message,ref reactions);
        return reactions==null?parsed:parsed with {Value=message with {Reactions=reactions.ToArray()}};
    }

    internal async Task<Sent> React(string expectedMe,string peer,string originalId,bool outgoing,string emoji,
        CancellationToken token,Action check,string? expectedText=null,string? previous=null)
    {
        if(!peer.StartsWith('+') || !Digits(peer[1..]) || peer==expectedMe || !Workspace.ValidReaction(emoji))
            throw new Failure("请核对表情和收件人。");
        var id=DirectClient.Key(peer,outgoing,originalId);
        if(DirectClient.ReferenceKey("wa:"+id,peer,outgoing)==null)throw new Failure("无法确认原消息编号。");

        async Task<Reaction?> Current(CancellationToken ct)
        {
            var row=await Original(expectedMe,peer,id,ct,"canReact").ConfigureAwait(false);
            if(row.Change=="revoke" || expectedText!=null && row.Body!=expectedText)
                throw new Failure("手机原文已变化，请重新核对。");
            return row.Reactions?.Where(r=>r.Mine).MaxBy(r=>(r.At,r.Emoji==""));
        }

        var before=await Read(async ct=>{
            await RequireSameSession(expectedMe,ct).ConfigureAwait(false);
            return await Current(ct).ConfigureAwait(false);
        },token).ConfigureAwait(false);
        if(before==null?emoji=="":before.Emoji==emoji || previous!=null && before.Emoji!=previous)
            throw new Failure("手机回应已变化或无法核对，请刷新会话。");
        // A delayed history snapshot can already contain the same emoji from an earlier operation.
        long submitted=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return await Post("reaction",new {session,messageId=id,reaction=emoji},async (_,ct)=>{
            var after=await Current(ct).ConfigureAwait(false);
            if(after==null || after.Emoji!=emoji || after.At<submitted || after.At<=(before?.At??0))throw InvalidResponse();
            return new Sent(id,after.At,null);
        },"未能核实 WAHA 回应，请到手机核对，勿重复操作。",token,check,HttpMethod.Put).ConfigureAwait(false);
    }
}
