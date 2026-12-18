using System.Text.Json;

namespace Nexus.Windows;

// This policy is for the separate WhatsApp control. The workspace control stays offline.
internal static class WebChatPolicy
{
    internal const string Home = "https://web.whatsapp.com/";

    internal static bool IsView(string? id) =>
        id is { Length: 36 } && Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty &&
        id.Equals(value.ToString("D"), StringComparison.OrdinalIgnoreCase);

    internal static bool IsPage(string? uri) => Host(uri, "https://") == "web.whatsapp.com";

    internal static bool IsSocket(string? uri) => WhatsApp(Host(uri, "wss://"));

    internal static bool IsResource(string? uri)
    {
        if (uri == null) return false;
        if (uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) return IsPage(uri[5..]);
        // Data URLs have no origin. Only accept inline media and fonts as subresources.
        if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var content = uri.AsSpan(5);
            return content.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
                   content.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
                   content.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                   content.StartsWith("font/", StringComparison.OrdinalIgnoreCase);
        }
        var host = Host(uri, "https://");
        return WhatsApp(host) || Domain(host, "fbcdn.net");
    }

    private static bool WhatsApp(string? host) => Domain(host, "whatsapp.com") || Domain(host, "whatsapp.net");
    private static bool Domain(string? host, string root) =>
        host != null && (host == root || host.EndsWith("." + root, StringComparison.Ordinal));

    private static string? Host(string? uri, string prefix)
    {
        if (uri == null || !uri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            uri.Contains('\\') || uri.AsSpan().ContainsAnyInRange('\0', ' ') ||
            !Uri.TryCreate(uri, UriKind.Absolute, out var url) || !url.IsDefaultPort ||
            url.HostNameType != UriHostNameType.Dns || url.UserInfo.Length != 0) return null;

        // Reject ambiguous authorities even when System.Uri canonicalizes them to an
        // approved host. Includes empty userinfo, escaped host labels and empty ports.
        var authority = uri.AsSpan(prefix.Length);
        int end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0) authority = authority[..end];
        if (authority.EndsWith(":443", StringComparison.Ordinal)) authority = authority[..^4];
        if (!authority.Equals(url.Host, StringComparison.OrdinalIgnoreCase) || authority.Length > 253) return null;
        foreach (char c in authority)
            if (!char.IsAsciiLetterOrDigit(c) && c != '.' && c != '-') return null;
        return url.Host;
    }

    // JS reports CSS pixels while the WinUI panel uses device-independent pixels.
    // Reject stale geometry on resize and leave the trusted workspace toolbar visible.
    internal static (double X, double Y, double Width, double Height)? Bounds(JsonElement args, double width, double height)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("rect", out var rect) ||
            rect.ValueKind != JsonValueKind.Object) return null;
        double Read(string name) =>
            rect.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out var n) && double.IsFinite(n) ? n : double.NaN;

        double vw = Read("viewportWidth"), vh = Read("viewportHeight");
        double sx = width / vw, sy = height / vh;
        if (!(vw > 0 && vh > 0 && sx is >= .25 and <= 5 && sy is >= .25 and <= 5) ||
            Math.Abs(sx - sy) > .02 * Math.Max(sx, sy)) return null;
        double x = Read("x"), y = Read("y"), w = Read("width"), h = Read("height");
        if (!(x >= -1 && y * sy >= 35 && w > 0 && h > 0 && x + w <= vw + 1 && y + h <= vh + 1)) return null;
        double left = Math.Max(0, Math.Ceiling(x * sx)), top = Math.Max(36, Math.Ceiling(y * sy));
        double right = Math.Floor(Math.Min(width, (x + w) * sx));
        double bottom = Math.Floor(Math.Min(height, (y + h) * sy));
        if (right - left < 120 || bottom - top < 100) return null;
        return (left, top, right - left, bottom - top);
    }
}
