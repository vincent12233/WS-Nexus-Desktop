using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Windows.Storage.Pickers;

namespace Nexus.Windows;

// A sibling of the offline app WebView, never a frame in it. Only one account
// is mounted. Switching closes the previous renderer before opening a new one.
internal sealed class WebChatPane
{
    readonly Grid surface;
    readonly WebView2 workspace;
    readonly Window owner;
    readonly Func<string,string,Task> report;
    // A redirected or inaccessible browser folder must not prevent local startup.
    readonly Lazy<WebChatProfiles> profiles=new(()=>new WebChatProfiles());
    readonly DispatcherTimer activity=new() {Interval=TimeSpan.FromSeconds(1)};
    uint lastInput;
    WebView2? control;
    string profile="";
    bool loaded,placed,cleanupPending;
    internal long LayoutVersion { get; private set; }
    internal string View { get; private set; }="";
    internal string Account { get; private set; }="";

    internal WebChatPane(Grid surface,WebView2 workspace,Window owner,Func<string,string,Task> report)
    {
        this.surface=surface;
        this.workspace=workspace;
        this.owner=owner;
        this.report=report;
        workspace.SizeChanged+=(_,_)=>{ Hide(); RequestLayout(); };
        activity.Tick+=(_,_)=>CheckActivity();
    }

    // The remote document has no bridge. Only report a change in the Windows
    // idle timestamp while this control is visible, focused and in the foreground.
    [StructLayout(LayoutKind.Sequential)]
    struct LastInput { public uint Size,Time; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    void CheckActivity()
    {
        var input=new LastInput {Size=(uint)Marshal.SizeOf<LastInput>()};
        if(!GetLastInputInfo(ref input) || input.Time==lastInput)return;
        uint before=lastInput;
        lastInput=input.Time;
        if(before!=0 && loaded && placed && control!=null && control.FocusState!=FocusState.Unfocused &&
            owner.AppWindow.IsVisible && GetForegroundWindow()==WinRT.Interop.WindowNative.GetWindowHandle(owner))
            _=report(View,"activity");
    }

    internal bool Matches(string key,string view)=>control!=null && profile==key && View==view;
    internal void RequestLayout()
    {
        if(control!=null)_=report(View,"layout");
    }

    internal void Hide()
    {
        LayoutVersion++;
        placed=false;
        if(control!=null)control.Visibility=Visibility.Collapsed;
    }

    internal bool Place(JsonElement args)
    {
        placed=false;
        if(control==null)return false;
        if(WebChatPolicy.Bounds(args,workspace.ActualWidth,workspace.ActualHeight) is not {} bounds)
        {
            Hide();
            return false;
        }
        control.Margin=new Thickness(bounds.X,bounds.Y,0,0);
        control.Width=bounds.Width;
        control.Height=bounds.Height;
        placed=true;
        // Give WebView2 its real layout during startup. A collapsed browser may
        // defer painting. Keep it transparent and non-interactive until ready.
        control.Visibility=Visibility.Visible;
        return true;
    }

    internal void Close(bool notify=false)
    {
        var previous=control;
        var id=View;
        control=null;
        Account=View=profile="";
        placed=loaded=false;
        activity.Stop();
        lastInput=0;
        if(previous==null)return;
        previous.Visibility=Visibility.Collapsed;
        surface.Children.Remove(previous);
        try { previous.Close(); }
        catch (System.Runtime.InteropServices.COMException) { /* Process already exited. */ }
        if(notify)_=report(id,"closed");
    }

    internal void Forget(string key)
    {
        if(profile==key)Close();
        profiles.Value.Forget(key);
    }

    internal void ForgetAll()
    {
        Close();
        cleanupPending=true;
        profiles.Value.ForgetAll();
        cleanupPending=false;
    }

    internal void Open(string account,string key,string view)
    {
        Close();
        if(cleanupPending)ForgetAll();
        var folder=profiles.Value.Open(key);
        var next=new WebView2 {
            HorizontalAlignment=HorizontalAlignment.Left, VerticalAlignment=VerticalAlignment.Top,
            Visibility=Visibility.Collapsed, AllowDrop=true, Opacity=0, IsHitTestVisible=false, IsTabStop=false
        };
        control=next;
        profile=key;
        Account=account;
        View=view;
        surface.Children.Add(next);
        _=InitializeAsync(next,folder);
    }

    void Failed(WebView2 page)
    {
        if(control!=page)return;
        var view=View;
        Close();
        _=report(view,"failed");
    }

    async Task InitializeAsync(WebView2 page,string folder)
    {
        try
        {
            var env=await CoreWebView2Environment.CreateWithOptionsAsync(null,folder,
                new CoreWebView2EnvironmentOptions { ExclusiveUserDataFolderAccess=true });
            if(page!=control)return;
            // A machine policy can override the requested data directory. Do
            // not load the site if the runtime substituted a shared profile.
            if(!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(env.UserDataFolder)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),StringComparison.OrdinalIgnoreCase))
            {
                Failed(page);
                return;
            }
            var options=env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled=false;
            await page.EnsureCoreWebView2Async(env,options);
            if(page!=control)return;
            var core=page.CoreWebView2;
            core.Settings.IsWebMessageEnabled=false;
            core.Settings.AreHostObjectsAllowed=false;
            core.Settings.IsPasswordAutosaveEnabled=false;
            core.Settings.IsGeneralAutofillEnabled=false;
            core.Settings.AreDevToolsEnabled=false;
            core.Settings.IsBuiltInErrorPageEnabled=false;
            ulong? navigation=null;
            core.NavigationStarting+=(_,e)=>{
                if(page!=control || !WebChatPolicy.IsPage(e.Uri))
                {
                    e.Cancel=true;
                    return;
                }
                navigation=e.NavigationId;
            };
            core.FrameNavigationStarting+=(_,e)=>{
                if(e.Uri!="about:blank" && !WebChatPolicy.IsPage(e.Uri))e.Cancel=true;
            };
            core.NewWindowRequested+=(_,e)=>e.Handled=true;
            core.LaunchingExternalUriScheme+=(_,e)=>e.Cancel=true;
            core.AddWebResourceRequestedFilter("*",CoreWebView2WebResourceContext.All,CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested+=(_,e)=>{
                string url=e.Request.Uri;
                if(WebChatPolicy.IsResource(url) || (e.ResourceContext==CoreWebView2WebResourceContext.Websocket &&
                    WebChatPolicy.IsSocket(url)))return;
                e.Response=env.CreateWebResourceResponse(null,403,"Forbidden","");
            };
            core.PermissionRequested+=(_,e)=>{
                e.SavesInProfile=false;
                if(page!=control || !placed || !loaded || !owner.AppWindow.IsVisible || !WebChatPolicy.IsPage(e.Uri) ||
                    !e.IsUserInitiated || e.PermissionKind is not (CoreWebView2PermissionKind.Microphone or CoreWebView2PermissionKind.Camera))
                    e.State=CoreWebView2PermissionState.Deny;
            };
            core.DownloadStarting+=SaveFile;
            core.ProcessFailed+=(_,e)=>{
                if(e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                    page.DispatcherQueue.TryEnqueue(()=>Failed(page));
            };
            core.NavigationCompleted+=(sender,e)=>{
                // Blocked external links can finish with ConnectionAborted. An
                // unrelated navigation must not close an existing conversation.
                var id=e.NavigationId;
                if(page!=control || id!=navigation || !e.IsSuccess && e.WebErrorStatus==CoreWebView2WebErrorStatus.OperationCanceled)return;
                if(!e.IsSuccess || !WebChatPolicy.IsPage(core.Source))
                {
                    page.DispatcherQueue.TryEnqueue(()=>{ if(navigation==id)Failed(page); });
                    return;
                }
                loaded=true;
                activity.Start();
                page.Opacity=1;
                page.IsHitTestVisible=page.IsTabStop=true;
                _=report(View,"ready");
            };
            core.Navigate(WebChatPolicy.Home);
        }
        catch(Exception) { Failed(page); }
    }

    // Explicit lookup only. Return a phone-shaped visible heading as an editable
    // suggestion. No account credentials, messages or contact lists cross this boundary.
    internal async Task<string> CandidateAsync()
    {
        var page=control;
        if(page==null || !loaded || !placed || !WebChatPolicy.IsPage(page.CoreWebView2.Source))return "";
        var value=await page.CoreWebView2.ExecuteScriptAsync("""
            (() => {
              const header=document.querySelector('#main header');
              if(!header || !header.getClientRects().length)return '';
              const first=header.innerText.trim().split('\n')[0].trim().replace(/[ ()\u00a0\u200e\u200f-]/g,'');
              return /^\+[1-9]\d{6,14}$/.test(first)?first:'';
            })()
            """).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        if(page!=control || value.Length>20)return "";
        string? phone=JsonSerializer.Deserialize<string>(value);
        return phone is {Length:>=8 and <=16} && phone[0]=='+' && phone[1]!='0' &&
            phone[1..].All(char.IsAsciiDigit)?phone:"";
    }

    async void SaveFile(CoreWebView2 sender,CoreWebView2DownloadStartingEventArgs e)
    {
        e.Handled=true;
        e.Cancel=true;
        var page=control;
        if(page==null || page.CoreWebView2!=sender || !placed || !loaded ||
            !WebChatPolicy.IsPage(sender.Source) || !WebChatPolicy.IsResource(e.DownloadOperation.Uri))return;
        string ext=Path.GetExtension(e.ResultFilePath).ToLowerInvariant();
        if(ext is not (".png" or ".jpeg" or ".jpg" or ".webp" or ".gif" or ".pdf" or ".txt" or ".docx" or ".xlsx" or
                       ".mp4" or ".mov" or ".mp3" or ".ogg" or ".opus" or ".m4a" or ".wav"))return;
        var deferral=e.GetDeferral();
        try
        {
            var picker=new FileSavePicker(owner.AppWindow.Id) {SuggestedFileName="WhatsApp"};
            picker.FileTypeChoices.Add(ext[1..].ToUpperInvariant(),new[]{ext});
            var file=await picker.PickSaveFileAsync();
            if(file==null || control!=page || !placed || !owner.AppWindow.IsVisible ||
               !file.Path.EndsWith(ext,StringComparison.OrdinalIgnoreCase))return;
            e.ResultFilePath=file.Path;
            e.Cancel=false;
        }
        catch(Exception) { /* Cancellation leaves the download denied. */ }
        finally { deferral.Complete(); }
    }
}
