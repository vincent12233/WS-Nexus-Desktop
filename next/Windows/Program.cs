using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppLifecycle;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.XamlTypeInfo;
using Microsoft.Web.WebView2.Core;
using Microsoft.Windows.Storage.Pickers;

namespace Nexus.Windows;

internal sealed partial class DesktopApp : Application, IXamlMetadataProvider
{
    // This code-only application has no App.xaml compiler step to register WinUI types.
    private readonly IXamlMetadataProvider controls = new XamlControlsXamlMetaDataProvider();
    IXamlType IXamlMetadataProvider.GetXamlType(Type type) => controls.GetXamlType(type);
    IXamlType IXamlMetadataProvider.GetXamlType(string name) => controls.GetXamlType(name);
    XmlnsDefinition[] IXamlMetadataProvider.GetXmlnsDefinitions() => controls.GetXmlnsDefinitions();

    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--check-install"])
        {
            Environment.ExitCode = new InstallCheck().Run(RequireExited,Installer,ProbeRelease);
            return;
        }
        if (args is ["--install-local" or "--rollback-local"] && Environment.GetEnvironmentVariable("WSNEXUS_QA_ONLY") != "1")
        {
            Environment.ExitCode = Setup(args[0]=="--rollback-local");
            return;
        }
        WorkspaceScope scope;
        try { scope = WorkspaceScope.Parse(args); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Environment.ExitCode = 64;
            return;
        }
        if (scope.StartupCheck) Environment.ExitCode = 70;
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Start(_ =>
            {
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                new DesktopApp(scope);
            });
        }
        catch (Exception ex) { LaunchFailed(scope, ex); }
        finally
        {
            if (scope.StartupCheck) WorkspaceCheck.Report(Environment.ExitCode, checkedWebView, launchError);
        }
    }

    private const string Address = "https://ws-nexus.invalid/";
    private const string Headers = "Content-Type: text/html; charset=utf-8\r\n" +
        "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n" +
        "Content-Security-Policy: default-src 'none'; script-src 'unsafe-inline'; " +
        "style-src 'unsafe-inline'; img-src data: blob:; media-src blob:; font-src data:; " +
        "form-action 'none'; base-uri 'none'; frame-ancestors 'none'";

    private readonly WorkspaceScope scope;
    private AppInstance? instance;
    private TrayIcon? tray;
    private bool closeToTray = true;
    private CustomerWindow customerWindow = null!;
    private AvatarWindow avatarWindow = null!;
    private DesktopNotices? notices;
    private bool localSession;
    private bool workspaceOpen;
    private bool pickingFolder;
    private int workspaceEpoch;
    private Window window = null!;
    private WindowColors colors = null!;
    private DesktopApp(WorkspaceScope scope) => this.scope = scope;
    private string Title => scope.StartupCheck ? "WS Nexus · 启动检查" : scope.Folder == null ? "WS Nexus" : "WS Nexus · 合成验收";
    private WebView2 browser = null!;
    private DesktopSession? session;
    private DirectoryInfo? profile;
    private readonly TaskCompletionSource browserExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource draftsQueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task startup = Task.CompletedTask;
    private Task pending = Task.CompletedTask;
    private bool closeRequested;
    private bool closing;
    private bool failed;

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try { await LaunchAsync(); }
        catch (Exception ex)
        {
            LaunchFailed(scope, ex);
            Exit();
        }
    }

    private async Task LaunchAsync()
    {
        var queue = DispatcherQueue.GetForCurrentThread();
        launchStage = "AppInstance";
        instance = AppInstance.FindOrRegisterForKey("Nexus.Next." + scope.Key);
        if (!instance.IsCurrent)
        {
            // The process started by the user can grant foreground access to the existing window.
            TrayIcon.AllowSetForegroundWindow(instance.ProcessId);
            try { await instance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs()); }
            catch (Exception) { Environment.ExitCode = 1; }
            Exit();
            return;
        }
        instance.Activated += (_, activation) =>
        {
            var tag = DesktopNotices.Activation(activation.Data);
            queue.TryEnqueue(() => Activate(tag));
        };
        launchStage = "WinUI XAML";
        Resources.MergedDictionaries.Add(new XamlControlsResources());
        launchStage = "WebView2 control";
        browser = new WebView2 { AllowDrop = false, IsHitTestVisible = !scope.StartupCheck };
        launchStage = "Window";
        var surface = new Grid();
        surface.Children.Add(browser);
        window = new Window { Title = Title, Content = surface };
        if (scope.Folder == null) webChat = new WebChatPane(surface, browser, window, WebEventAsync);
        launchStage = "Window theme";
        colors = new WindowColors(window, browser);
        customerWindow = new CustomerWindow(window, id => Activate(null, id));
        avatarWindow = new AvatarWindow(window, ReloadAvatar);
        window.AppWindow.Changed += (sender, change) =>
        {
            if (!change.DidVisibilityChange) return;
            if (!sender.IsVisible) ClearWindows();
            else webChat?.RequestLayout();
        };
        window.Closed += (_, _) => ClearWindows();
        window.AppWindow.Closing += OnClosing;
        launchStage = "Window.Activate";
        window.Activate();
        if (!scope.StartupCheck)
        {
            tray = new TrayIcon(window, () => _ = ExitAsync());
            if (!tray.Installed) window.Title = Title + " · 托盘不可用，关闭时将退出";
        }
        if (scope.Folder == null)
        {
            try
            {
                notices = new DesktopNotices(tag => queue.TryEnqueue(() => Activate(tag)));
                notices.Register();
                notices.Routes.Resolve(DesktopNotices.Activation(AppInstance.GetCurrent().GetActivatedEventArgs().Data));
            }
            catch (Exception) { window.Title = Title + " · 系统通知不可用"; }
        }
        startup = StartAsync();
    }

    private async void Activate(string? tag, int customerId = 0)
    {
        if (closeRequested) return;
        try
        {
            TrayIcon.Restore(window);
            if (customerId > 0) await OpenTargetAsync(JsonSerializer.Serialize(new {customerId}));
            else if (tag != null && notices != null) await OpenTargetAsync(notices.Routes.Resolve(tag));
        }
        catch (Exception) { window.Title = Title + " · 请在工作区查看提醒"; }
    }

    private void ClearWindows()
    {
        webChat?.Hide();
        avatarWindow.Clear();
        customerWindow.Clear();
    }

    private void RemoveTray()
    {
        if (tray == null) return;
        tray.Dispose();
        tray = null;
        if (!closeRequested && !window.AppWindow.IsVisible) TrayIcon.Restore(window);
    }

    private async void ReloadAvatar(int id)
    {
        try { await OpenTargetAsync(JsonSerializer.Serialize(new {id}), "nexus-avatar-reload"); }
        catch (Exception) { avatarWindow.Clear(); }
    }

    private async Task OpenTargetAsync(string? detail, string name = "nexus-activate")
    {
        if (detail == null || closeRequested || closing || failed || !workspaceOpen || browser.CoreWebView2.Source != Address) return;
        await browser.CoreWebView2.ExecuteScriptAsync(
            "window.dispatchEvent(new CustomEvent('" + name + "',{detail:" + detail + "}))");
    }

    private async Task StartAsync()
    {
        try
        {
            if (scope.StartupCheck) Environment.ExitCode = 71;
            profile = Directory.CreateTempSubdirectory("Nexus-WebView-");
            var environment = await CoreWebView2Environment.CreateWithOptionsAsync(
                null, profile.FullName, new CoreWebView2EnvironmentOptions
                {
                    ExclusiveUserDataFolderAccess = true,
                    AdditionalBrowserArguments = "--disable-background-networking --disable-sync"
                });
            environment.BrowserProcessExited += (_, _) => browserExited.TrySetResult();
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await browser.EnsureCoreWebView2Async(environment, options);
            if (closing) return;

            var core = browser.CoreWebView2;
            RestrictBrowser(core, environment);
            if (scope.Folder == null)
                await core.AddScriptToExecuteOnDocumentCreatedAsync("""
                    Object.defineProperty(window,'nexusBackupPicker',{value:true});
                    Object.defineProperty(window,'nexusWhatsAppWeb',{value:true});
                    """);
            await core.AddScriptToExecuteOnDocumentCreatedAsync("""
                (() => {
                  Object.defineProperty(window, 'nexusAvatarWindow', {value: true});
                  let record = 0;
                  document.addEventListener('click', e => {
                    record = e.isTrusted && e.target.closest('[data-nexus-record=true]') ? Date.now() : 0;
                    if (e.isTrusted && e.target.closest('button[data-nexus-backup-folder]:enabled'))
                      window.chrome.webview.postMessage('nexus-backup-folder');
                  }, true);
                  Object.defineProperty(window, 'nexusRecordGesture', {value: () => {
                    const recent = Date.now() - record < 3000;
                    record = 0;
                    return recent && document.hasFocus();
                  }});
                })();
                """);
            if (scope.StartupCheck) Environment.ExitCode = 72;
            session = await Task.Run(scope.OpenSession);
            if (closing) return;
            core.WebMessageReceived += (sender, message) =>
            {
                if (closing || failed || message.Source != Address || sender.Source != Address) return;
                var json = message.WebMessageAsJson;
                if (json == "\"nexus-web-hide\"")
                {
                    webChat?.Hide();
                    return;
                }
                if (closeRequested && json == "\"nexus-drafts-queued\"")
                {
                    draftsQueued.TrySetResult();
                    return;
                }
                if (json == "\"nexus-backup-folder\"")
                {
                    _ = ChooseBackupFolderAsync();
                    return;
                }
                pending = DispatchAsync(pending, json);
            };
            if (scope.StartupCheck) Environment.ExitCode = 73;
            core.Navigate(Address);
            if (scope.StartupCheck) _ = CheckPageAsync(core);
        }
        catch (Exception ex)
        {
            ShowFailure(ex.HResult == unchecked((int)0x80070002)
                ? "缺少运行组件。请确认安装了 Microsoft Edge WebView2 运行时，并完整解压应用。"
                : "启动失败。请检查 WebView2 运行时和本机工作区权限。", ex.HResult);
        }
    }

    private void RestrictBrowser(CoreWebView2 core, CoreWebView2Environment environment)
    {
        var settings = core.Settings;
        settings.IsWebMessageEnabled = true;
        settings.AreHostObjectsAllowed = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;

        // Supply the only document from the assembly. No listener, file origin or DNS lookup.
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, e) =>
        {
            if (e.ResourceContext == CoreWebView2WebResourceContext.Document &&
                e.Request.Uri == Address && e.Request.Method == "GET")
            {
                var html = typeof(DesktopApp).Assembly.GetManifestResourceStream("WS-Nexus.html")!;
                e.Response = environment.CreateWebResourceResponse(html.AsRandomAccessStream(), 200, "OK", Headers);
            }
            else
                e.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
        };
        bool navigated = false;
        core.NavigationStarting += (_, e) =>
        {
            if (navigated || e.Uri != Address) e.Cancel = true;
            else navigated = true;
        };
        core.FrameNavigationStarting += (_, e) => e.Cancel = true;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.PermissionRequested += async (_, e) =>
        {
            e.State = CoreWebView2PermissionState.Deny;
            e.SavesInProfile = false;
            if (!workspaceOpen || closeRequested || failed || !e.IsUserInitiated ||
                e.PermissionKind != CoreWebView2PermissionKind.Microphone || core.Source != Address ||
                !Uri.TryCreate(e.Uri, UriKind.Absolute, out var origin) || origin.AbsoluteUri != Address) return;
            var deferral = e.GetDeferral();
            try
            {
                var clicked = await core.ExecuteScriptAsync("window.nexusRecordGesture()");
                if (clicked == "true" && workspaceOpen && !closeRequested && window.AppWindow.IsVisible)
                    e.State = CoreWebView2PermissionState.Default;
            }
            catch (System.Runtime.InteropServices.COMException) { /* Closing leaves the request denied. */ }
            finally { deferral.Complete(); }
        };
        core.ProcessFailed += (_, e) =>
        {
            if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                or CoreWebView2ProcessFailedKind.RenderProcessExited)
                ShowFailure("界面进程已停止，请重新启动并核对最后一次操作。", (int)e.ProcessFailedKind);
        };
        core.DownloadStarting += SaveExport;
        core.NavigationCompleted += (_, e) =>
        {
            if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                ShowFailure("本地界面加载失败，请重新构建界面和桌面程序。", (int)e.WebErrorStatus);
        };
    }

    private async Task ChooseBackupFolderAsync()
    {
        if (!workspaceOpen || !localSession || pickingFolder || closeRequested || !window.AppWindow.IsVisible) return;
        var epoch = workspaceEpoch;
        pickingFolder = true;
        try
        {
            var folder = await new FolderPicker(window.AppWindow.Id).PickSingleFolderAsync();
            if (folder != null && epoch == workspaceEpoch)
                await OpenTargetAsync(JsonSerializer.Serialize(folder.Path), "nexus-backup-folder");
        }
        catch (Exception)
        {
            if (!closeRequested) window.Title = Title + " · 无法打开文件夹选择器，请手动填写备份目录";
        }
        finally { pickingFolder = false; }
    }

    private async void SaveExport(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs e)
    {
        e.Handled = true;
        e.Cancel = true;
        var extension = Path.GetExtension(e.ResultFilePath).ToLowerInvariant();
        if (!workspaceOpen || closeRequested || failed || !window.AppWindow.IsVisible || sender.Source != Address ||
            !e.DownloadOperation.Uri.StartsWith("blob:" + Address, StringComparison.Ordinal) ||
            extension is not (".csv" or ".tsv" or ".txt" or ".json" or ".vcf" or ".xlsx" or
                ".png" or ".jpg" or ".jpeg" or ".webp" or ".wav" or ".mp3" or ".pdf" or ".wsbackup" or ".wsnx")) return;

        var epoch = workspaceEpoch;
        var deferral = e.GetDeferral();
        try
        {
            var picker = new FileSavePicker(window.AppWindow.Id)
            {
                SuggestedFileName = Path.GetFileNameWithoutExtension(e.ResultFilePath),
                DefaultFileExtension = extension
            };
            picker.FileTypeChoices.Add(extension[1..].ToUpperInvariant(), new[] { extension });
            var file = await picker.PickSaveFileAsync();
            if (file == null || closeRequested || failed || epoch != workspaceEpoch || !window.AppWindow.IsVisible ||
                !file.Path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) return;
            e.ResultFilePath = file.Path;
            e.DownloadOperation.StateChanged += (operation, _) =>
            {
                if (closing) return;
                window.Title = operation.State switch
                {
                    CoreWebView2DownloadState.Completed => Title + " · 已导出",
                    CoreWebView2DownloadState.Interrupted => Title + " · 导出中断，请重试",
                    _ => Title + " · 正在导出"
                };
            };
            e.Cancel = false;
        }
        catch (Exception ex)
        {
            if (!closing) window.Title = $"{Title} · 无法保存导出文件 (0x{ex.HResult:X8})";
        }
        finally { deferral.Complete(); }
    }

    // These tasks are chained on the dispatcher. Only the synchronous database call leaves the UI thread.
    private async Task DispatchAsync(Task previous, string json)
    {
        try
        {
            // Hide native details as soon as lock arrives, even if an earlier database
            // call or bitmap decode is still running. The pipe itself stays ordered.
            if (json.Length <= 4096 && json.Contains("\"session.lock\"", StringComparison.Ordinal))
            {
                using var request = JsonDocument.Parse(json);
                if (request.RootElement.ValueKind == JsonValueKind.Object &&
                    request.RootElement.TryGetProperty("action", out var action) &&
                    action.ValueKind == JsonValueKind.String && action.ValueEquals("session.lock"))
                {
                    workspaceOpen = false;
                    workspaceEpoch++;
                    webChat?.Close();
                    ClearWindows();
                }
            }
            var epoch = workspaceEpoch;
            var layout = webChat?.LayoutVersion;
            await previous;
            if (failed) return;
            var reply = await DispatchWebAsync(json, epoch, layout) ?? await Task.Run(() => session!.Dispatch(json));
            if (!closing && browser.CoreWebView2.Source == Address)
            {
                browser.CoreWebView2.PostWebMessageAsJson(reply);
                if (epoch != workspaceEpoch) return;
                try { await ApplyDesktopReplyAsync(json, reply); }
                catch (Exception)
                {
                    ClearWindows();
                    window.Title = Title + " · 窗口或提醒未更新";
                }
            }
        }
        catch (Exception ex)
        {
            ShowFailure("本机工作区通信中断，请重新启动并核对最后一次操作。", ex.HResult);
        }
    }

    private async Task ApplyDesktopReplyAsync(string request, string response)
    {
        // A device disconnect may also return "cleared". It must never touch the web login.
        if (response.Length < 512 &&
            (response.Contains("\"restored\":true") || response.Contains("\"cleared\":true") ||
             response.Contains("\"created\":true") && request.Contains("\"session.recovery\"")))
        {
            using var restore = JsonDocument.Parse(response);
            var change = restore.RootElement.GetProperty("result");
            using var operation = JsonDocument.Parse(request);
            bool replaced = operation.RootElement.GetProperty("action").GetString() switch
            {
                "maintenance.restore" => change.Flag("restored"),
                "maintenance.reset" => change.Flag("cleared"),
                "session.recovery" => change.Flag("created"),
                _ => false
            };
            if (replaced)
            {
                workspaceEpoch++;
                workspaceOpen = localSession = false;
                ClearWindows();
                try { webChat?.ForgetAll(); }
                catch (Exception) { window.Title = Title + " · 网页缓存清理失败，请在手机上检查关联设备"; }
                if (notices != null) await notices.ClearAsync();
            }
            return;
        }
        if (request.Length > 4096) return;
        using var message = JsonDocument.Parse(request);
        var action = message.RootElement.GetProperty("action").GetString();
        if (action is not ("session.demo" or "session.unlock" or "session.create" or "session.lock"
            or "desk.alerts" or "desk.version" or "desk.popout" or "desk.avatar"
            or "appearance.load" or "appearance.save")) return;
        using var document = JsonDocument.Parse(response);
        bool ok = document.RootElement.TryGetProperty("result", out var result);
        if (action is "appearance.load" or "appearance.save")
        {
            if (!ok) return;
            var theme = action == "appearance.load" ? result : message.RootElement.GetProperty("args");
            colors.Set(theme.TryGetProperty("dark", out var value) ? value.GetBoolean() : null, theme.Flag("berry"));
            return;
        }
        if (action == "desk.avatar")
        {
            if (!ok || !workspaceOpen || closeRequested || failed) avatarWindow.Clear();
            else
            {
                try { await avatarWindow.UpdateAsync(result, message.RootElement.GetProperty("args")); }
                catch (Exception)
                {
                    avatarWindow.Clear();
                    window.Title = Title + " · 头像无法打开，请检查图片格式";
                }
            }
            return;
        }
        if (action == "desk.popout")
        {
            if (ok && workspaceOpen && !closeRequested && !failed) customerWindow.Update(result);
            else customerWindow.Clear();
            return;
        }
        if (action.StartsWith("session.", StringComparison.Ordinal))
        {
            if (ok)
            {
                workspaceEpoch++;
                workspaceOpen = action != "session.lock";
            }
            webChat?.Close();
            ClearWindows();
        }
        if (!ok) return;
        if (scope.StartupCheck && action == "desk.version") checkMounted = true;
        if (action is "session.lock" or "session.demo")
        {
            var wasLocal = localSession;
            localSession = false;
            if (action == "session.demo") closeToTray = true;
            if (wasLocal && notices != null) await notices.ClearAsync();
            else notices?.Routes.Lock();
        }
        else if (action is "session.create" or "session.unlock") localSession = scope.Folder == null;
        else if (action == "desk.alerts")
        {
            if (localSession || scope.Folder != null)
                closeToTray = result.GetProperty("windowsCloseToTray").GetBoolean();
            if (localSession && notices != null)
            {
                // An unavailable Windows notification service must not close customer windows.
                try { await notices.UpdateAsync(result); }
                catch (Exception) { window.Title = Title + " · 系统通知不可用，请在工作区查看提醒"; }
                await OpenTargetAsync(notices.Routes.Resolve());
            }
        }
        else if (localSession && notices != null)
            await OpenTargetAsync(notices.Routes.Resolve(mounted:true));
    }

    private void ShowFailure(string reason, int code)
    {
        if (closing || failed) return;
        failed = true;
        webChat?.Close();
        ClearWindows();
        RemoveTray();
        if (scope.StartupCheck) { _ = ExitAsync(); return; }
        window.Content = new TextBlock
        {
            Margin = new Thickness(36), TextWrapping = TextWrapping.Wrap,
            Text = $"WS Nexus\n{reason}\n错误代码 0x{code:X8}"
        };
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        e.Cancel = true;
        if (closeRequested) return;
        ClearWindows();
        if (!failed && closeToTray && tray is {Installed:true, EndingSession:false})
        {
            sender.Hide();
            return;
        }
        _ = ExitAsync();
    }

    private async Task FlushDraftsAsync()
    {
        // The marker follows all draft writes from this frame on the same ordered channel.
        const string flush = """
            window.dispatchEvent(new Event('nexus-lock'));
            window.chrome.webview.postMessage('nexus-drafts-queued');
            """;
        try
        {
            await browser.CoreWebView2.ExecuteScriptAsync(flush);
            await draftsQueued.Task;
        }
        catch (System.Runtime.InteropServices.COMException) { /* WebView process already exited. */ }
    }

    private async Task ExitAsync()
    {
        if (closeRequested) return;
        closeRequested = true;
        webChat?.Close();
        ClearWindows();
        await Task.Yield();
        try
        {
            await startup;
            await checkStorage;
            if (session != null && !failed)
            {
                // A hidden or unresponsive renderer must not keep the receiver alive on exit.
                await Task.WhenAny(FlushDraftsAsync(), browserExited.Task, Task.Delay(3000));
            }
            closing = true;
            await pending;
            await Task.Run(() => session?.Dispose());
        }
        finally
        {
            browser.Close();
            await Task.WhenAny(browserExited.Task, Task.Delay(3000));
            if (profile != null)
            {
                try { profile.Delete(recursive: true); }
                catch (IOException) { /* The browser can retain a temporary file lock. */ }
                catch (UnauthorizedAccessException) { }
            }
            tray?.Dispose();
            try { notices?.Dispose(); }
            catch (Exception) { /* Windows may have already stopped the notification service. */ }
            window.AppWindow.Closing -= OnClosing;
            window.Close();
        }
    }
}
