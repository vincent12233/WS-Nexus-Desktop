using System.Text.Json;

namespace Nexus.Windows;

internal sealed partial class DesktopApp
{
    WebChatPane? webChat;

    // Only the trusted offline document receives these small, typed status events.
    async Task WebEventAsync(string view,string state)
    {
        try { await OpenTargetAsync(JsonSerializer.Serialize(new {view,state}),"nexus-wa-status"); }
        catch (Exception) { webChat?.Hide(); }
    }

    // Runs on the same serialized queue as workspace calls. The remote control
    // has neither a web-message handler nor a reference to this dispatcher.
    async Task<string?> DispatchWebAsync(string json,int epoch,long? layout)
    {
        if(webChat==null || json.Length>4096 ||
           !json.Contains("\"web.",StringComparison.Ordinal) && !json.Contains("\"maintenance.account\"",StringComparison.Ordinal))
            return null;
        using var request=JsonDocument.Parse(json);
        var root=request.RootElement;
        if(root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("action",out var op) ||
            op.ValueKind!=JsonValueKind.String || !root.TryGetProperty("args",out var args) ||
            args.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("id",out var number) ||
            number.ValueKind!=JsonValueKind.Number || !number.TryGetInt64(out var id) ||
            !root.TryGetProperty("session",out var keyValue) || keyValue.ValueKind!=JsonValueKind.String)return null;
        string? action=op.GetString();
        if(action is not ("web.open" or "web.place" or "web.close" or "web.forget" or "web.number" or "maintenance.account"))
            return null;
        var token=keyValue.GetString()!;
        string Field(string name)=>args.TryGetProperty(name,out var value) &&
            value.ValueKind==JsonValueKind.String?value.GetString()!:"";
        if(action=="maintenance.account")
        {
            var code=Field("code").Trim();
            var operation=Field("operation").Trim();
            if(operation is not ("pause" or "scope" or "revoke" or "delete"))return null;
            string? key=null;
            if(operation is "delete" or "revoke")
            {
                try { key=await Task.Run(()=>session!.WebRemovalProfile(token,code)); }
                catch(Exception) { return Reject("暂时无法核对网页登录，未更改账号。请稍后重试。"); }
            }
            var reply=await Task.Run(()=>session!.Dispatch(json));
            using var result=JsonDocument.Parse(reply);
            if(result.RootElement.TryGetProperty("result",out _))
            {
                if(webChat.Account==code)webChat.Close(notify:true);
                if(key!=null)
                {
                    try { webChat.Forget(key); }
                    catch (Exception) { window.Title=Title+" · 请在手机上解除对应的网页版关联"; }
                }
            }
            return reply;
        }

        string view=Field("view");
        string Reject(string error)=>JsonSerializer.Serialize(new {id,error});
        string Ok(object result)=>JsonSerializer.Serialize(new {id,result});
        bool Allowed()=>localSession && workspaceOpen && !closeRequested && !failed && epoch==workspaceEpoch &&
            browser.CoreWebView2.Source==Address;
        if(!WebChatPolicy.IsView(view))return Reject("网页版窗口已变化，请重新打开。");
        if(action=="web.close")
        {
            if(webChat.View==view)webChat.Close();
            return Ok(new {ok=true});
        }
        try
        {
            if(!Allowed())return Reject("请在解锁的本机工作区打开网页版。");
            var account=args.Text("account",30);
            int generation=args.Int("generation",-1);
            string key=await Task.Run(()=>session!.WebProfile(token,account,generation));
            if(!Allowed())return Reject("工作区已变化，请重新打开网页版。");
            if(action=="web.forget")
            {
                if(!args.Flag("confirm"))return Reject("请确认清除该账号的网页登录。");
                webChat.Forget(key);
                return Ok(new {ok=true});
            }
            // When minimized to the tray the trusted WebView may keep polling.
            // Visibility changes trigger a fresh placement on restore.
            if(!window.AppWindow.IsVisible)
                return Ok(new {hidden=true,reopen=action=="web.open"});
            if(action=="web.open")
            {
                if(WebChatPolicy.Bounds(args,browser.ActualWidth,browser.ActualHeight)==null)
                    return Ok(new {placed=false,reopen=true});
                webChat.Open(account,key,view);
            }
            if(!webChat.Matches(key,view))return Reject("网页版已关闭，请重新打开。");
            if(action=="web.number")
            {
                string phone;
                try { phone=await webChat.CandidateAsync(); }
                catch (Exception) { phone=""; }
                if(!Allowed() || !webChat.Matches(key,view))return Reject("助理已切换，请重新核对。");
                return Ok(new {phone});
            }
            // A hide can overtake a database check. A stale layout must never
            // show the remote control over a confirmation or a lock screen.
            bool placed=window.AppWindow.IsVisible && layout==webChat.LayoutVersion && webChat.Place(args);
            return Ok(new {ok=true,placed});
        }
        catch(Exception)
        {
            if(webChat.View==view)webChat.Close();
            return Reject(action=="web.forget"?"网页登录未能清除，请在手机上检查关联设备。":
                "无法打开网页版，请检查助理绑定、接收权限和本机浏览器配置。");
        }
    }
}
