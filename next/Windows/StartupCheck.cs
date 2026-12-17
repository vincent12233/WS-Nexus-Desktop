using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace Nexus.Windows;

internal sealed partial class DesktopApp
{
    // A XAML error before the first window cannot be reported through the web view.
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint owner, string text, string caption, uint type);

    // Only fixed stage names and HRESULTs may leave the startup check process.
    private static string launchStage = "WinUI";
    private static string? launchError;

    private static void LaunchFailed(WorkspaceScope scope, Exception error)
    {
        Environment.ExitCode = 70;
        launchError = $"{launchStage} (0x{error.HResult:X8})";
        if (scope.StartupCheck)
            Console.WriteLine(launchError);
        else
            MessageBox(0, $"无法创建桌面窗口。请检查 Windows 版本和安装包完整性。\n{launchError}", "WS Nexus", 0x10);
    }

    // Run only on explicit --check-startup. The first button depends on a session.status
    // reply. The workbench then requires the in-memory demo and a second round trip.
    private bool checkMounted;
    private Task checkStorage = Task.CompletedTask;
    private static Version? checkedWebView;

    private async Task CheckPageAsync(CoreWebView2 core)
    {
        const string openDemo = """
            (() => {
                const button = document.querySelector('.entry form button[type=button]');
                if (!button || button.disabled || !button.textContent.includes('打开示例工作区')) return false;
                button.click();
                return true;
            })()
            """;
        const string rendered = """
            Boolean(document.querySelector('.bar .tabs button[aria-current=page]')?.getClientRects().length
                 && document.querySelector('.stage [data-screen=home]:not([hidden]) .overview h1')?.innerText.trim())
            """;
        // Exercise the actual route listener after mount without registering with the OS.
        const string followReminder = """
            (() => {
                const tab = document.querySelector('[data-screen=tasks]:not([hidden]) .module-tabs [aria-pressed=true]');
                const back = document.querySelector('.desk-back');
                if (!tab?.innerText.includes('已到期') || !back) return false;
                back.click();
                return true;
            })()
            """;
        long limit = Environment.TickCount64 + 45000;
        async Task WaitFor(string script, bool requireMount = false)
        {
            while (!failed && !closeRequested && Environment.TickCount64 < limit)
            {
                await Task.Delay(150);
                if (closeRequested || core.Source != Address || requireMount && !(workspaceOpen && checkMounted)) continue;
                if (await core.ExecuteScriptAsync(script) == "true" && !failed && !closeRequested) return;
            }
            throw new TimeoutException();
        }

        try
        {
            Version.TryParse(core.Environment.BrowserVersionString.Split(' ')[0], out checkedWebView);
            await WaitFor(openDemo);
            Environment.ExitCode = 74;
            await WaitFor(rendered, requireMount:true);
            Environment.ExitCode = 83;
            await OpenTargetAsync("""{"dueDay":"today"}""");
            await WaitFor(followReminder);
            await WaitFor(rendered);
            Environment.ExitCode = 75;
            window.Title = "WS Nexus · 正在检查临时加密资料库";
            // Check-Startup.cmd requests a detailed report. Installation uses the short check.
            bool backup = Environment.GetEnvironmentVariable("WSNEXUS_CHECK_ID") != null;
            var task = Task.Run(() => WorkspaceCheck.Run(backup));
            checkStorage = task;
            int result = await task;
            if (!failed && !closeRequested) Environment.ExitCode = result;
        }
        catch (Exception) { /* The exit code identifies the last unfinished checkpoint. */ }
        await ExitAsync();
    }
}
