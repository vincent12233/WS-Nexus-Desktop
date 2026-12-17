using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nexus;

internal sealed record BookContact(string Phone,string Name,string Pushname,string Uid)
{
    public override string ToString()=>"设备联系人";
}

internal sealed record BookResult(BookContact[] Rows,bool Truncated);

internal sealed partial class WahaClient
{
    internal Task<BookResult> ReadBook(string me,CancellationToken token)=>Read<BookResult>(async ct=>{
        const int maximum=10000;
        var rows=new List<BookContact>();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var pages=new HashSet<string>();
        int offset=0;
        await RequireSameSession(me,ct).ConfigureAwait(false);
        while(true)
        {
            // Some engines silently shorten pages. Advance by the raw count, even
            // when a whole page is filtered, and check for an extra row at the cap.
            int limit=Math.Min(500,maximum+1-offset);
            string path=FormattableString.Invariant($"contacts/all?session={session}&limit={limit}&offset={offset}&sortBy=id&sortOrder=asc");
            using var doc=await Get(path,8*1024*1024,ct).ConfigureAwait(false);
            var page=doc.RootElement;
            if(page.ValueKind!=JsonValueKind.Array || page.GetArrayLength()>limit)throw InvalidResponse();
            await RequireSameSession(me,ct).ConfigureAwait(false);
            int count=page.GetArrayLength();
            if(count==0)return new(rows.ToArray(),false);
            var ids=page.EnumerateArray().Select(RawId);
            if(!pages.Add(Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(ids)))))
                throw new Failure("WAHA 重复返回同一页联系人，请检查服务的分页设置。");
            foreach(var item in page.EnumerateArray())
            {
                if(offset++==maximum)return new(rows.ToArray(),true);
                if(BookEntry(item,me) is {} row && seen.Add(row.Uid))rows.Add(row);
            }
        }
    },token);

    static BookContact? BookEntry(JsonElement item,string me)
    {
        var address=Address(Field(item,"id"));
        if(address.Id=="" || NonPrivate(item) || Field(item,"isMe").ValueKind==JsonValueKind.True ||
            Field(item,"isBlocked").ValueKind==JsonValueKind.True)return null;
        string phone=address.Phone;
        var mapped=Field(item,"phoneNumber");
        if(Present(mapped))
        {
            // NOWEB can supply a real phone JID alongside the opaque LID.
            // Digits in a LID (or a group ID) are never a phone number.
            string pn=Address(mapped).Phone;
            if(pn=="" || (phone==""?!Regex.IsMatch(address.Id,@"\A[0-9]{1,22}@lid\z"):pn!=phone))return null;
            phone=pn;
        }
        if(phone=="" || phone==me || phone[1]=='0' ||
            Text(item,"number") is {Length:>0} number && number!=phone && number!=phone[1..])return null;
        static string Label(string text)=>text.Length<=256 && !text.Any(char.IsControl)?text.Trim():"";
        return new(phone,Label(Text(item,"name")),Label(Text(item,"pushname")),address.Id);
    }
}
