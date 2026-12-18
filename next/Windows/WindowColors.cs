using Microsoft.UI.System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Nexus.Windows;

// Keep the system frame, caption buttons and hit testing. Only tint the title bar.
internal sealed class WindowColors
{
    public readonly SolidColorBrush Paper = new(), Accent = new(), Quiet = new();
    readonly AppWindowTitleBar bar;
    readonly FrameworkElement content;
    readonly ThemeSettings settings;
    bool? dark;
    bool berry;

    public WindowColors(Window window, FrameworkElement content, bool? dark = null, bool berry = false)
    {
        TrayIcon.SetWindowIcons(window);
        bar = window.AppWindow.TitleBar;
        this.content = content;
        settings = ThemeSettings.CreateForWindowId(window.AppWindow.Id);
        content.Loaded += (_, _) => { settings.Changed += ContrastChanged; Apply(); };
        content.Unloaded += (_, _) => settings.Changed -= ContrastChanged;
        content.ActualThemeChanged += (_, _) => { if (this.dark == null) Apply(); };
        Set(dark, berry);
    }

    public void Set(bool? dark, bool berry)
    {
        this.dark = dark;
        this.berry = berry;
        Apply();
    }

    void ContrastChanged(ThemeSettings sender, object args) =>
        content.DispatcherQueue.TryEnqueue(() => { if (content.IsLoaded) Apply(); });

    static Color Rgb(int rgb) => Color.FromArgb(255, (byte)(rgb>>16), (byte)(rgb>>8), (byte)rgb);

    void Apply()
    {
        bool night = dark ?? (content.IsLoaded ? content.ActualTheme == ElementTheme.Dark
                                               : Application.Current.RequestedTheme == ApplicationTheme.Dark);
        // Same four combinations as the workbench tokens (paper, ink, accent, quiet).
        var (paper, text, accent, quiet) = (berry, night) switch
        {
            (false, false) => (0xffffff, 0x18203d, 0x354dcc, 0x606b84),
            (false, true)  => (0x181e34, 0xf4f6ff, 0xaabcff, 0xabb7d3),
            (true, false)  => (0xfffefd, 0x342136, 0xaa2658, 0x785e6f),
            (true, true)   => (0x2d1e2b, 0xfff5fa, 0xffadca, 0xccb0bf)
        };
        var contrast = settings.HighContrast ? new UISettings() : null;
        var ink = contrast?.UIElementColor(UIElementType.WindowText) ?? Rgb(text);
        Paper.Color = contrast?.UIElementColor(UIElementType.Window) ?? Rgb(paper);
        Accent.Color = contrast == null ? Rgb(accent) : ink;
        Quiet.Color = contrast == null ? Rgb(quiet) : ink;
        if (content is WebView2 browser) browser.DefaultBackgroundColor = Paper.Color;
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        if (contrast != null) { bar.ResetToDefault(); return; }
        bar.BackgroundColor = bar.ButtonBackgroundColor = Paper.Color;
        bar.InactiveBackgroundColor = bar.ButtonInactiveBackgroundColor = Paper.Color;
        bar.ForegroundColor = bar.ButtonForegroundColor = ink;
        bar.InactiveForegroundColor = bar.ButtonInactiveForegroundColor = Quiet.Color;
    }
}
