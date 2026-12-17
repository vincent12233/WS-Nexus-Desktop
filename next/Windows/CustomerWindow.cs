using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace Nexus.Windows;

// A read-only view of the main session. No browser, credentials or database connection of its own.
internal sealed class CustomerWindow(Window owner, Action<int> navigate)
{
    Window? popup;
    string? rendered;

    public void Clear()
    {
        if (popup is not { } child) return;
        child.Closed -= Closed;
        popup = null;
        rendered = null;
        child.Content = null;
        child.Close();
    }

    void Closed(object sender, WindowEventArgs args)
    {
        if (sender is Window child) child.Closed -= Closed;
        popup = null;
        rendered = null;
    }

    public void Update(JsonElement result)
    {
        var customer = result.GetProperty("customer");
        bool open = result.Flag("open");
        if (customer.ValueKind != JsonValueKind.Object || !owner.AppWindow.IsVisible) { Clear(); return; }
        if (popup == null)
        {
            if (!open) return;
            popup = new Window { Title = "WS Nexus · 客户资料" };
            popup.Closed += Closed;
        }
        bool dark = result.Flag("dark"), berry = result.Flag("berry");
        string key = customer.GetRawText() + dark + berry;
        if (key != rendered)
        {
            popup.Content = Build(popup, customer, dark, berry);
            rendered = key;
        }
        if (!open) return;
        Place(owner, popup, 384, 584, alignRight:true);
    }

    public static void Place(Window owner, Window popup, int width, int height, bool alignRight = false)
    {
        // Re-evaluate the owner's current monitor on every explicit open/recover action.
        var area = DisplayArea.GetFromWindowId(owner.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double scale = owner.Content?.XamlRoot?.RasterizationScale ?? 1;
        int w = Math.Min(area.Width, (int)(width * scale)), h = Math.Min(area.Height, (int)(height * scale));
        int margin = Math.Min((int)(24 * scale), Math.Min(area.Width-w, area.Height-h));
        if (popup.AppWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State != OverlappedPresenterState.Restored) presenter.Restore();
        int x = alignRight ? area.Width-w-margin : (area.Width-w)/2;
        int y = alignRight ? margin : (area.Height-h)/2;
        popup.AppWindow.MoveAndResize(new RectInt32(area.X+x, area.Y+y, w, h));
        TrayIcon.Restore(popup);
    }

    UIElement Build(Window child, JsonElement customer, bool dark, bool berry)
    {
        int id = customer.Int("id");
        var scroll = new ScrollViewer { RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var colors = new WindowColors(child, scroll, dark, berry);
        scroll.Background = colors.Paper;
        string Value(string field) => customer.GetProperty(field).GetString() is {Length:>0} text ? text : "—";
        var body = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        body.Children.Add(new TextBlock { Text = Value("name"), FontSize = 22, TextWrapping = TextWrapping.Wrap,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = colors.Accent });
        body.Children.Add(new TextBlock { Text = Value("phone"), IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, FontSize = 16 });
        var open = new Button { Content = "打开主档", HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 36, Margin = new Thickness(0, 4, 0, 8) };
        open.Click += (_, _) => navigate(id);
        body.Children.Add(open);
        foreach (var (key,label) in new[] { ("group","来源群"), ("owner","负责人"), ("phase","阶段"), ("rating","评级"),
                                            ("city","城市"), ("job","职业"), ("years","投资年限"), ("note","备注") })
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(new TextBlock { Text = label, Foreground = colors.Quiet, TextWrapping = TextWrapping.Wrap });
            var value = new TextBlock { Text = Value(key), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetColumn(value, 1);
            row.Children.Add(value);
            body.Children.Add(row);
        }
        scroll.Content = body;
        return scroll;
    }
}
