using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Nexus;

internal static class Fixtures
{
    public static JsonElement Customer(SqliteConnection db, object values)
    {
        var fields=JsonSerializer.SerializeToElement(values);
        var args=fields.EnumerateObject().ToDictionary(x=>x.Name=="group"?"group_name":x.Name,x=>x.Value);
        var customer=JsonSerializer.SerializeToElement(Customers.Run(db,"customers.save",JsonSerializer.SerializeToElement(args)));
        int id=customer.Int("id");
        var start=JsonSerializer.SerializeToElement(new {customerId=id,account=fields.Text("account")});
        var chat=JsonSerializer.SerializeToElement(Workspace.Run(db,"workspace.start",start));
        return JsonSerializer.SerializeToElement(new {id,threadId=chat.Int("threadId"),version=1});
    }

    public static JsonElement GroupChat(Func<string,object,JsonElement> call,string name,string phone,string account)
    {
        int groupId=call("groups.save",new {name="班级",externalId="group-"+phone}).Int("id");
        var roster=call("groups.roster",new {groupId,batch="名单",rows=new[]{new {name,phone}}});
        if(roster.Int("created")!=1)throw new Exception("群名册建档失败");
        int customerId=call("customers.list",new {q=phone}).GetProperty("rows")[0].Int("id");
        return call("workspace.start",new {customerId,account});
    }
}
