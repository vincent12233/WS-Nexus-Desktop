using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.System;

namespace Nexus.Windows;

// Display only the in-memory image from this session's desk.avatar reply.
internal sealed class AvatarWindow(Window owner, Action<int> reload)
{
    Window? popup;
    SoftwareBitmapSource? current;
    int customer;
    int epoch;

    public void Clear()
    {
        epoch++;
        customer = 0;
        current?.Dispose();
        current = null;
        if (popup is not { } child) return;
        popup = null;
        child.Closed -= Closed;
        child.Content = null;
        child.Close();
    }

    void Closed(object sender, WindowEventArgs args)
    {
        if (sender is Window child) child.Closed -= Closed;
        popup = null;
        Clear();
    }

    public async Task UpdateAsync(JsonElement result, JsonElement args)
    {
        int id = args.Int("id");
        bool refresh = args.Flag("reload");
        if (refresh && customer != id) return;
        var record = result.GetProperty("customer");
        if (id <= 0 || record.ValueKind != JsonValueKind.Object || record.Int("id") != id || !owner.AppWindow.IsVisible ||
            record.GetProperty("avatarData").GetString() is not {Length:>0} data)
        {
            Clear();
            return;
        }
        var version = epoch;
        var bytes = Convert.FromBase64String(data[(data.IndexOf(',')+1)..]);
        using var stream = new MemoryStream(bytes).AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var transform = new BitmapTransform();
        // Very large, highly compressed photos can otherwise exhaust graphics memory.
        double reduction = Math.Max(decoder.PixelWidth, decoder.PixelHeight) / 6144d;
        if (reduction > 1)
        {
            transform.ScaledWidth = Math.Max(1,(uint)(decoder.PixelWidth/reduction));
            transform.ScaledHeight = Math.Max(1,(uint)(decoder.PixelHeight/reduction));
        }
        using var pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        if (version != epoch) return;
        var source = new SoftwareBitmapSource();
        await source.SetBitmapAsync(pixels);
        if (version != epoch || !owner.AppWindow.IsVisible) { source.Dispose(); return; }
        if (popup == null)
        {
            popup = new Window { Title = "WS Nexus · 客户头像" };
            popup.Closed += Closed;
        }
        customer = id;
        popup.Content = Build(popup, source, decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
        current?.Dispose();
        current = source;
        if (refresh) return;
        if (popup.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen) TrayIcon.Restore(popup);
        else CustomerWindow.Place(owner, popup, 780, 680);
    }

    UIElement Build(Window child, ImageSource source, double width, double height)
    {
        var root = new Grid { RequestedTheme = ElementTheme.Dark };
        var colors = new WindowColors(child, root, dark:true);
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var view = new Canvas { Background = colors.Paper };
        var image = new Image { Source = source, Stretch = Stretch.Fill, IsHitTestVisible = false };
        view.Children.Add(image);
        root.Children.Add(view);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(12) };
        var bar = new ScrollViewer { Content = tools, HorizontalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Center, Background = colors.Paper };
        Grid.SetRow(bar,1);
        root.Children.Add(bar);
        Button Tool(string label, Action click)
        {
            var button = new Button { Content = label, MinHeight = 34 };
            button.Click += (_, _) => click();
            tools.Children.Add(button);
            return button;
        }
        double scale = 1, x = 0, y = 0, dpi = 1;
        bool fit = true;
        Point? pointer = null;
        var ratio = new TextBlock { MinWidth = 68, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Foreground = colors.Quiet };
        void Draw()
        {
            double w = view.ActualWidth, h = view.ActualHeight;
            if (w <= 0 || h <= 0) return;
            dpi = view.XamlRoot?.RasterizationScale ?? 1;
            if (fit) scale = Math.Min(w/width, h/height)*dpi;
            image.Width = width*scale/dpi;
            image.Height = height*scale/dpi;
            double dx = Math.Max(0,(image.Width-w)/2), dy = Math.Max(0,(image.Height-h)/2);
            x = Math.Clamp(x,-dx,dx);
            y = Math.Clamp(y,-dy,dy);
            Canvas.SetLeft(image,(w-image.Width)/2+x);
            Canvas.SetTop(image,(h-image.Height)/2+y);
            ratio.Text = $"{scale*100:0.#}%";
        }
        void Reset(bool adapt)
        {
            x = y = 0;
            scale = 1;
            fit = adapt;
            Draw();
        }
        void Zoom(double factor)
        {
            fit = false;
            double next = Math.Clamp(scale*factor, Math.Min(scale,.02), Math.Max(scale,32));
            x *= next/scale;
            y *= next/scale;
            scale = next;
            Draw();
        }
        Tool("适配", () => Reset(true));
        Tool("原图", () => Reset(false));
        Tool("缩小", () => Zoom(.8));
        tools.Children.Add(ratio);
        Tool("放大", () => Zoom(1.25));
        Tool("重载", () => reload(customer));
        Button? full = null;
        void Toggle()
        {
            bool enter = child.AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen;
            child.AppWindow.SetPresenter(enter ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);
            full!.Content = enter ? "退出全屏" : "全屏";
        }
        full = Tool(child.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen ? "退出全屏" : "全屏", Toggle);
        full.MinWidth = 88;
        root.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape && child.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen) Toggle();
        };
        view.SizeChanged += (_, e) =>
        {
            view.Clip = new RectangleGeometry { Rect = new Rect(0,0,e.NewSize.Width,e.NewSize.Height) };
            Draw();
        };
        // The window can move between monitors without changing its size in DIPs.
        XamlRoot? display = null;
        void Repaint(XamlRoot sender, XamlRootChangedEventArgs args)
        {
            if (sender.RasterizationScale != dpi) Draw();
        }
        view.Loaded += (_, _) => { display = view.XamlRoot; display.Changed += Repaint; };
        view.Unloaded += (_, _) => { if (display != null) display.Changed -= Repaint; };
        view.DoubleTapped += (_, _) => Reset(!fit);
        view.PointerWheelChanged += (_, e) => Zoom(e.GetCurrentPoint(view).Properties.MouseWheelDelta > 0 ? 1.25 : .8);
        view.PointerPressed += (_, e) =>
        {
            if (view.CapturePointer(e.Pointer)) pointer = e.GetCurrentPoint(view).Position;
        };
        view.PointerMoved += (_, e) =>
        {
            if (pointer is not { } start) return;
            var next = e.GetCurrentPoint(view).Position;
            x += next.X-start.X;
            y += next.Y-start.Y;
            pointer = next;
            Draw();
        };
        view.PointerCaptureLost += (_, _) => pointer = null;
        return root;
    }
}
