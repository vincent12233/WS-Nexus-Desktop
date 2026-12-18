using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace Nexus.Windows;

// Owned by the workspace window. Hiding is safe only while Explorer has accepted the icon.
internal sealed class TrayIcon : IDisposable
{
    const uint Callback = 0x8000 + 174;
    readonly Window window;
    readonly Action exit;
    readonly WindowProc hook;
    readonly uint explorer = RegisterWindowMessage("TaskbarCreated");
    IconData icon;
    bool modern;
    public bool Installed { get; private set; }
    public bool EndingSession { get; private set; }

    // WM_SETICON does not take ownership. Keep one pair for all WinUI windows.
    static readonly nint largeIcon, smallIcon;
    static TrayIcon()
    {
        ExtractIconEx(Environment.ProcessPath!, 0, out largeIcon, out smallIcon, 1);
    }

    public static void SetWindowIcons(Window owner)
    {
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        if (largeIcon != 0) SendMessage(handle, 0x80, 1, largeIcon);
        if (smallIcon != 0) SendMessage(handle, 0x80, 0, smallIcon);
    }

    public TrayIcon(Window window, Action exit)
    {
        this.window = window;
        this.exit = exit;
        hook = Handle;
        icon = new IconData
        {
            Size = (uint)Marshal.SizeOf<IconData>(), Handle = WinRT.Interop.WindowNative.GetWindowHandle(window),
            Id = 1, Flags = 1|2|4|128, Message = Callback, Tip = window.Title + " · 单击恢复，右键退出"
        };
        icon.Image = smallIcon != 0 ? smallIcon : largeIcon;
        if (icon.Image != 0 && SetWindowSubclass(icon.Handle, hook, 1, 0)) Install();
    }

    void Install()
    {
        icon.Version = 0;
        Installed = Shell_NotifyIcon(0, ref icon) || Shell_NotifyIcon(1, ref icon);
        icon.Version = 4;
        modern = Installed && Shell_NotifyIcon(4, ref icon);
        if (!Installed && !window.AppWindow.IsVisible) Restore(window);
    }

    public static void Restore(Window owner)
    {
        owner.AppWindow.Show();
        if (owner.AppWindow.Presenter is OverlappedPresenter {State:OverlappedPresenterState.Minimized} app)
            app.Restore();
        owner.Activate();
        SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(owner));
    }

    nint Handle(nint handle, uint message, nuint w, nint l, nuint id, nuint data)
    {
        if (message == explorer && explorer != 0) Install();
        if (message == 0x11) EndingSession = true; // WM_QUERYENDSESSION
        if (message == 0x16 && w == 0) EndingSession = false;
        if (message != Callback) return DefSubclassProc(handle, message, w, l);
        switch ((int)(l & 0xffff))
        {
            case 0x400: case 0x401: case 0x202 when !modern: Restore(window); break;
            case 0x7b: case 0x205 when !modern: Menu(); break;
        }
        return 0;
    }

    void Menu()
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) { Restore(window); return; }
        try
        {
            AppendMenu(menu, 0, 1, "打开工作区");
            AppendMenu(menu, 0, 2, "完全退出");
            GetCursorPos(out var point);
            SetForegroundWindow(icon.Handle);
            int command = TrackPopupMenu(menu, 0x102, point.X, point.Y, 0, icon.Handle, 0);
            PostMessage(icon.Handle, 0, 0, 0);
            if (command == 1) Restore(window);
            if (command == 2) window.DispatcherQueue.TryEnqueue(() => exit());
        }
        finally { DestroyMenu(menu); }
    }

    public void Dispose()
    {
        if (icon.Handle == 0) return;
        if (Installed) Shell_NotifyIcon(2, ref icon);
        Installed = false;
        RemoveWindowSubclass(icon.Handle, hook, 1);
        icon = default;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct IconData
    {
        public uint Size;
        public nint Handle;
        public uint Id, Flags, Message;
        public nint Image;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string Tip;
        public uint State, Mask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=64)] public string Title;
        public uint InfoFlags;
        public Guid Guid;
        public nint Balloon;
    }

    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    delegate nint WindowProc(nint handle, uint message, nuint w, nint l, nuint id, nuint data);
    [DllImport("comctl32")] static extern bool SetWindowSubclass(nint window, WindowProc proc, nuint id, nuint data);
    [DllImport("comctl32")] static extern bool RemoveWindowSubclass(nint window, WindowProc proc, nuint id);
    [DllImport("comctl32")] static extern nint DefSubclassProc(nint window, uint message, nuint w, nint l);
    [DllImport("shell32", CharSet=CharSet.Unicode)] static extern bool Shell_NotifyIcon(uint operation, ref IconData icon);
    [DllImport("shell32", CharSet=CharSet.Unicode)] static extern uint ExtractIconEx(string file, int index, out nint large, out nint small, uint count);
    [DllImport("user32")] static extern nint SendMessage(nint window, uint message, nuint w, nint l);
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern uint RegisterWindowMessage(string message);
    [DllImport("user32")] internal static extern bool AllowSetForegroundWindow(uint processId);
    [DllImport("user32")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] static extern nint CreatePopupMenu();
    [DllImport("user32")] static extern bool DestroyMenu(nint menu);
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern bool AppendMenu(nint menu, uint flags, nuint id, string text);
    [DllImport("user32")] static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint window, nint bounds);
    [DllImport("user32")] static extern bool GetCursorPos(out Point point);
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern bool PostMessage(nint window, uint message, nuint w, nint l);
}
