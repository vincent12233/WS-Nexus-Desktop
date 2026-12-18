using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Windows.Storage.Pickers;

using Site = Nexus.Windows.WebChatSessions<Microsoft.UI.Xaml.Controls.WebView2>.Site;

namespace Nexus.Windows;

// Each assistant owns a separate sibling WebView2, never a frame inside the
// offline app. A hidden control stays attached and keeps its own network session.
internal sealed class WebChatPane
{
    readonly Grid surface;
    readonly WebView2 workspace;
    readonly Window owner;
    readonly Func<string,string,Task> report;
    // A redirected or inaccessible browser folder must not prevent local startup.
    readonly Lazy<WebChatProfiles> profiles=new(()=>new WebChatProfiles());
    readonly DispatcherTimer activity=new() {Interval=TimeSpan.FromSeconds(1)};
    readonly WebChatSessions<WebView2> sites;
    readonly SemaphoreSlim starting=new(2);
    uint lastInput;
    int elapsed;
    bool checking,cleanupPending;
    internal long LayoutVersion { get; private set; }

    internal WebChatPane(Grid surface,WebView2 workspace,Window owner,Func<string,string,Task> report)
    {
        this.surface=surface;
        this.workspace=workspace;
        this.owner=owner;
        this.report=report;
        sites=new(Collapse,DisposePage);
        workspace.SizeChanged+=(_,_)=>{ Hide(); RequestLayout(); };
        activity.Tick+=(_,_)=>{
            CheckActivity();
            if(++elapsed>=10) { elapsed=0; CheckSessions(); }
        };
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
        if(before!=0 && sites.Visible is {Loaded:true} site && site.Page.FocusState!=FocusState.Unfocused &&
            owner.AppWindow.IsVisible && GetForegroundWindow()==WinRT.Interop.WindowNative.GetWindowHandle(owner))
            _=report(site.View,"activity");
    }

    // The offline page can be hidden or throttled. Keep checking all bindings
    // on the native clock, even when no chat is in the foreground.
    async void CheckSessions()
    {
        if(checking)return;
        checking=true;
        try
        {
            var snapshot=sites.Snapshot();
            var expired=await Task.Run(()=>snapshot.Where(s=>!s.Authorized()).ToHashSet());
            foreach(var site in snapshot)
            {
                if(!sites.Live(site))continue;
                if(expired.Contains(site)) { Remove(site,"closed"); continue; }
                try
                {
                    if(site.StartupExpired(Environment.TickCount64)) { Failed(site); continue; }
                    if(site.Loaded && site.Page.CoreWebView2 is { IsSuspended:true } core)core.Resume();
                    if(site.Loaded)Inspect(site);
                }
                catch(Exception) { Failed(site); }
            }
        }
        finally { checking=false; }
    }

    internal bool Saved(string key)=>!cleanupPending && profiles.Value.HasProfile(key);

    internal bool Matches(string key,string view)=>sites.Matches(key,view);
    internal void RequestLayout()
    {
        // The foreground selection may have changed while minimized.
        if(sites.Count!=0)_=report("","layout");
    }

    static void Collapse(WebView2 page)
    {
        page.IsHitTestVisible=page.IsTabStop=false;
        page.Visibility=Visibility.Collapsed;
    }

    internal void Hide()
    {
        LayoutVersion++;
        sites.Hide();
    }

    internal bool Place(string view,JsonElement args)
    {
        if(sites.Find(view) is not {} site)return false;
        if(WebChatPolicy.Bounds(args,workspace.ActualWidth,workspace.ActualHeight) is not {} bounds)
        {
            if(sites.Visible==site)Hide();
            return false;
        }
        if(!sites.Select(site))return false;
        var page=site.Page;
        page.Margin=new Thickness(bounds.X,bounds.Y,0,0);
        page.Width=bounds.Width;
        page.Height=bounds.Height;
        page.IsHitTestVisible=page.IsTabStop=site.Loaded;
        page.Visibility=Visibility.Visible;
        return true;
    }

    void DisposePage(WebView2 page)
    {
        surface.Children.Remove(page);
        try { page.Close(); }
        catch(COMException) { /* Process already exited. */ }
    }

    void Remove(Site site,string? state=null)
    {
        if(!sites.Live(site))return;
        sites.Remove(site);
        if(sites.Count==0)
        {
            activity.Stop();
            lastInput=0;
        }
        if(state!=null)_=report(site.View,state);
    }

    internal void CloseView(string view,bool notify=false)
    {
        if(sites.Find(view) is {} site)Remove(site,notify?"closed":null);
    }

    internal void CloseAccount(string account)
    {
        foreach(var site in sites.Snapshot().Where(s=>s.Account==account))Remove(site,"closed");
    }

    internal void Close()
    {
        LayoutVersion++;
        foreach(var site in sites.Snapshot())Remove(site);
    }

    internal void Forget(string key)
    {
        foreach(var site in sites.Snapshot().Where(s=>s.Key==key))Remove(site,"closed");
        profiles.Value.Forget(key);
    }

    internal void ForgetAll()
    {
        Close();
        cleanupPending=true;
        profiles.Value.ForgetAll();
        cleanupPending=false;
    }

    internal void Open(string account,string key,string view,Func<bool> authorized)
    {
        if(sites.Matches(key,view))return;
        if(cleanupPending)ForgetAll();
        var folder=profiles.Value.Open(key);
        var page=new WebView2 {
            HorizontalAlignment=HorizontalAlignment.Left, VerticalAlignment=VerticalAlignment.Top,
            Visibility=Visibility.Collapsed, AllowDrop=true, Opacity=0, IsHitTestVisible=false, IsTabStop=false
        };
        var site=sites.Add(account,key,view,page,authorized);
        surface.Children.Add(page);
        activity.Start();
        _=InitializeAsync(site,folder);
    }

    void Failed(Site site)=>Remove(site,"failed");

    async Task InitializeAsync(Site site,string folder)
    {
        // Stagger browser creation on unlock without evicting other pages.
        await starting.WaitAsync();
        var page=site.Page;
        try
        {
            if(!sites.Live(site))return;
            // A blocked WebView2 startup must not hold up every other assistant.
            var env=await CoreWebView2Environment.CreateWithOptionsAsync(null,folder,
                new CoreWebView2EnvironmentOptions { ExclusiveUserDataFolderAccess=true })
                .AsTask().WaitAsync(TimeSpan.FromSeconds(45));
            if(!sites.Live(site))return;
            // A machine policy can override the requested data directory. Do
            // not load the site if the runtime substituted a shared profile.
            if(!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(env.UserDataFolder)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),StringComparison.OrdinalIgnoreCase))
            {
                Failed(site);
                return;
            }
            var options=env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled=false;
            await page.EnsureCoreWebView2Async(env,options).AsTask().WaitAsync(TimeSpan.FromSeconds(45));
            if(!sites.Live(site))return;
            var core=page.CoreWebView2;
            core.Settings.IsWebMessageEnabled=false;
            core.Settings.AreHostObjectsAllowed=false;
            core.Settings.IsPasswordAutosaveEnabled=false;
            core.Settings.IsGeneralAutofillEnabled=false;
            core.Settings.AreDevToolsEnabled=false;
            core.Settings.IsBuiltInErrorPageEnabled=false;
            ulong? navigation=null;
            core.NavigationStarting+=(_,e)=>{
                if(!sites.Live(site) || !WebChatPolicy.IsPage(e.Uri))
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
                if(!sites.Interactive(site) || !owner.AppWindow.IsVisible || !WebChatPolicy.IsPage(e.Uri) ||
                    !e.IsUserInitiated || e.PermissionKind is not (CoreWebView2PermissionKind.Microphone or CoreWebView2PermissionKind.Camera))
                    e.State=CoreWebView2PermissionState.Deny;
            };
            core.DownloadStarting+=SaveFile;
            core.ProcessFailed+=(_,e)=>{
                if(e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                    page.DispatcherQueue.TryEnqueue(()=>Failed(site));
            };
            core.NavigationCompleted+=(sender,e)=>{
                // Blocked external links can finish with ConnectionAborted. An
                // unrelated navigation must not close an existing conversation.
                var id=e.NavigationId;
                if(!sites.Live(site) || id!=navigation || !e.IsSuccess && e.WebErrorStatus==CoreWebView2WebErrorStatus.OperationCanceled)return;
                if(!e.IsSuccess || !WebChatPolicy.IsPage(core.Source))
                {
                    page.DispatcherQueue.TryEnqueue(()=>{ if(navigation==id)Failed(site); });
                    return;
                }
                site.Loaded=true;
                page.Opacity=1;
                page.IsHitTestVisible=page.IsTabStop=sites.Visible==site;
                _=report(site.View,"ready");
                Inspect(site);
            };
            site.BeginNavigation(Environment.TickCount64);
            core.Navigate(WebChatPolicy.Home);
        }
        catch(Exception) { Failed(site); }
        finally { starting.Release(); }
    }

    // Only a fixed state and an optional unread count cross this boundary. Never extract a QR value,
    // phone, cookie, message or contact from a background page.
    async void Inspect(Site site)
    {
        if(site.Inspecting || !sites.Live(site))return;
        site.Inspecting=true;
        try
        {
            var core=site.Page.CoreWebView2;
            if(!WebChatPolicy.IsPage(core.Source))return;
            var value=await core.ExecuteScriptAsync("""
                (() => {
                  if(!navigator.onLine)return 'offline';
                  if(document.querySelector('[data-ref] canvas, [data-testid="qrcode"], [data-testid="link-device-phone-number-code-screen"]'))return 'pair';
                  if(!document.querySelector('#pane-side'))return 'unknown';
                  const count=/^\(([0-9]{1,6})\)\s*WhatsApp(?: Web)?$/.exec(document.title);
                  if(count)return 'signed-'+count[1];
                  return /^WhatsApp(?: Web)?$/.test(document.title)?'signed-0':'signed';
                })()
                """).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            var state=value switch { "\"signed\""=>"signed","\"offline\""=>"offline","\"pair\""=>"pair",_=>"unknown" };
            if(value.Length is >=10 and <=15 && value.StartsWith("\"signed-",StringComparison.Ordinal) &&
                value[^1]=='"' && value[8..^1].All(char.IsAsciiDigit))state=value[1..^1];
            if(sites.Live(site) && WebChatPolicy.IsPage(core.Source) && site.Presence!=state)
            {
                site.Presence=state;
                await report(site.View,state);
            }
        }
        catch(Exception) { if(sites.Live(site)) { site.Presence=""; await report(site.View,"unknown"); } }
        finally { site.Inspecting=false; }
    }

    // While the user has the lookup panel open, return a visible phone-shaped heading as an editable
    // suggestion. No account credentials, messages or contact lists cross this boundary.
    internal async Task<string> CandidateAsync(string view)
    {
        if(sites.Visible is not {Loaded:true} site || site.View!=view)return "";
        var page=site.Page;
        if(!WebChatPolicy.IsPage(page.CoreWebView2.Source))return "";
        var value=await page.CoreWebView2.ExecuteScriptAsync("""
            (() => {
              const header=document.querySelector('#main header');
              if(!header || !header.getClientRects().length)return '';
              const first=header.innerText.trim().split('\n')[0].trim().replace(/[ ()\u00a0\u200e\u200f-]/g,'');
              return /^\+[1-9]\d{6,14}$/.test(first)?first:'';
            })()
            """).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        if(!sites.Interactive(site) || value.Length>20)return "";
        string? phone=JsonSerializer.Deserialize<string>(value);
        return phone is {Length:>=8 and <=16} && phone[0]=='+' && phone[1]!='0' &&
            phone[1..].All(char.IsAsciiDigit)?phone:"";
    }

    async void SaveFile(CoreWebView2 sender,CoreWebView2DownloadStartingEventArgs e)
    {
        e.Handled=true;
        e.Cancel=true;
        if(sites.Visible is not {Loaded:true} site || site.Page.CoreWebView2!=sender || !owner.AppWindow.IsVisible ||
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
            if(file==null || !sites.Interactive(site) || !owner.AppWindow.IsVisible ||
               !file.Path.EndsWith(ext,StringComparison.OrdinalIgnoreCase))return;
            e.ResultFilePath=file.Path;
            e.Cancel=false;
        }
        catch(Exception) { /* Cancellation leaves the download denied. */ }
        finally { deferral.Complete(); }
    }
}
