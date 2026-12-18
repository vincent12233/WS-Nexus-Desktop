using System.Text.Json;

namespace Nexus;

internal sealed partial class WahaClient
{
    // Keep placeholder numbers and platform identifiers out of customer names.
    internal static string GroupLabel(string phone,params string[] labels)
    {
        foreach(var label in labels)
        {
            if(string.IsNullOrWhiteSpace(label) || label.Any(char.IsControl))continue;
            var name=label.Trim();
            if(name.Length>120 || name==phone ||
                name.All(c=>char.IsDigit(c) || char.IsWhiteSpace(c) || "+-.()（）".Contains(c)) ||
                name.EndsWith("@lid",StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("@c.us",StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("@s.whatsapp.net",StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("@g.us",StringComparison.OrdinalIgnoreCase))continue;
            return name;
        }
        return "";
    }

    static string MemberName(JsonElement card,string phone)=>GroupLabel(phone,
        Text(card,"name"),Text(card,"pushname"),Text(card,"pushName"),Text(card,"notify"),
        Text(card,"displayName"),Text(card,"verifiedName"),Text(card,"verifiedBizName"),
        Text(card,"shortName"),Text(card,"formattedName"));

    static string MemberPhoto(JsonElement card)
    {
        foreach(string field in new[]{"photo","profilePictureURL","profilePictureUrl"})
        {
            string src=Text(card,field);
            if(src.Length>3*1024*1024 || !src.StartsWith("data:image/",StringComparison.OrdinalIgnoreCase))continue;
            int pos=src.IndexOf(";base64,",StringComparison.Ordinal);
            if(pos is <12 or >24)continue;
            try { return ContactImage(src[(pos+8)..],src[5..pos]); }
            catch(Exception ex) when(ex is FormatException or InvalidOperationException) { }
        }
        return "";
    }

    // Picture responses often omit identity fields. If any are provided they
    // must agree with the approved member, just as for the contact itself.
    static bool MatchesMember(JsonElement row,string me,string peer,bool requireId)
    {
        if(requireId || Present(Field(row,"id")))
        {
            if(BookEntry(row,me)?.Phone!=peer)return false;
        }
        else if(NonPrivate(row) || Field(row,"isMe").ValueKind==JsonValueKind.True ||
            Field(row,"isBlocked").ValueKind==JsonValueKind.True ||
            Text(row,"number") is {Length:>0} number && number!=peer && number!=peer[1..] ||
            Present(Field(row,"phoneNumber")) && Address(Field(row,"phoneNumber")).Phone!=peer)return false;
        foreach(var field in new[]{"pn","contactId"})
            if(Present(Field(row,field)) && Address(Field(row,field)).Phone!=peer)return false;
        return true;
    }

    // The caller supplies one verified group member or private peer. Do not read the full
    // address book, chat history or a URL returned by the device.
    internal Task<(string Name,string Photo)> VerifiedProfile(string me,string peer,bool photo,CancellationToken token,bool publicNameOnly=false)=>
        Read(async ct=>{
            if(peer==me || !peer.StartsWith('+') || !Digits(peer[1..]) || peer[1]=='0')throw InvalidResponse();
            await RequireSameSession(me,ct).ConfigureAwait(false);
            string query="?contactId="+Uri.EscapeDataString(peer[1..]+"@c.us")+"&session="+session;
            using var response=await Get("contacts"+query,1024*1024,ct).ConfigureAwait(false);
            var card=response.RootElement;
            if(!MatchesMember(card,me,peer,requireId:true))throw InvalidResponse();
            string name=publicNameOnly?GroupLabel(peer,Text(card,"pushname"),Text(card,"pushName"),
                Text(card,"notify"),Text(card,"verifiedName"),Text(card,"verifiedBizName")):MemberName(card,peer);
            string image=photo?MemberPhoto(card):"";
            if(photo && image=="")
            {
                // Reserve time for the final account check even if the member
                // has hidden their portrait or this WAHA engine lacks the route.
                using var probe=CancellationTokenSource.CreateLinkedTokenSource(ct);
                probe.CancelAfter(timeout/2);
                try
                {
                    var avatar=await GetBytes("contacts/profile-picture"+query,768*1024,probe.Token).ConfigureAwait(false);
                    if(avatar.Media?.StartsWith("image/",StringComparison.OrdinalIgnoreCase)==true)
                        image=ContactImage(Convert.ToBase64String(avatar.Body.Span),avatar.Media);
                    else
                    {
                        using var json=ParseJson(avatar.Body);
                        var value=json.RootElement;
                        if(MatchesMember(value,me,peer,requireId:false))image=MemberPhoto(value);
                    }
                }
                catch(OperationCanceledException) when(!ct.IsCancellationRequested) { }
                catch(Throttled) { throw; }
                catch(Exception ex) when(ex is HttpRequestException or IOException or JsonException
                    or InvalidOperationException or FormatException) { }
            }
            await RequireSameSession(me,ct).ConfigureAwait(false);
            return (name,image);
        }, token);
}
