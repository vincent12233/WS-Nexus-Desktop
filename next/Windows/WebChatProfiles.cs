using System.Text;

namespace Nexus.Windows;

// WebView2 locks files after a view closes. Only a marker in "active" can
// reopen a profile. Retire that marker synchronously, then reclaim the cache.
internal sealed class WebChatProfiles
{
    static readonly object Gate = new();
    readonly string root, active;
    bool swept;

    internal WebChatProfiles() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WSNexus-Next", "WhatsAppWeb")) { }

    internal WebChatProfiles(string root)
    {
        if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            throw Invalid();
        this.root = Path.GetFullPath(root);
        active = Path.Combine(this.root, "active");
    }

    static InvalidDataException Invalid() => new("网页版登录目录无效，请核对本机工作区。");
    static bool IsKey(string key) => key is { Length: 64 } && key.All(char.IsAsciiHexDigitUpper);
    static bool IsId(string id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigitLower);
    static string NewId() => Guid.NewGuid().ToString("N");

    // Check each component before creating a child, including dangling links.
    static bool Exists(string path, bool directory)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if (attributes.HasFlag(FileAttributes.ReparsePoint) ||
            attributes.HasFlag(FileAttributes.Directory) != directory) throw Invalid();
        return true;
    }

    static bool Folder(string path, bool create)
    {
        if (Directory.GetParent(path) is { } parent && !Folder(parent.FullName, create)) return false;
        if (Exists(path, true)) return true;
        if (!create) return false;
        Directory.CreateDirectory(path);
        return Exists(path, true);
    }

    static string Read(string file)
    {
        if (!Exists(file, false) || new FileInfo(file).Length > 128) throw Invalid();
        return File.ReadAllText(file, Encoding.ASCII);
    }

    static void Write(string file, string text)
    {
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(Encoding.ASCII.GetBytes(text));
        stream.Flush(flushToDisk: true);
    }

    // The ownership record lives outside browser-controlled data. Swapping
    // two active markers must never open or delete another account's folder.
    string Owned(string id, string key)
    {
        if (!IsId(id) || !IsKey(key)) throw Invalid();
        var slot = Path.Combine(root, id);
        if (!Exists(slot, true) || Read(Path.Combine(slot, "owner")) != $"Nexus.Web/1 {id} {key}")
            throw Invalid();
        return slot;
    }

    internal bool HasProfile(string key)
    {
        if (!IsKey(key)) throw Invalid();
        lock (Gate)
        {
            if (!Folder(active, false)) return false;
            var marker = Path.Combine(active, key);
            return Exists(marker, false) && Exists(Path.Combine(Owned(Read(marker),key),"profile"), true);
        }
    }

    internal string Open(string key)
    {
        if (!IsKey(key)) throw Invalid();
        lock (Gate)
        {
            if (!Folder(active, true)) throw Invalid();
            if (!swept)
            {
                // A previous process might have exited before Chromium released its files.
                foreach (var dir in Directory.EnumerateDirectories(root, "retired-*"))
                {
                    var name = Path.GetFileName(dir);
                    if (name.StartsWith("retired-", StringComparison.Ordinal) && IsId(name[8..])) Reclaim(dir);
                }
                swept = true;
            }
            var marker = Path.Combine(active, key);
            if (Exists(marker, false))
            {
                var data = Path.Combine(Owned(Read(marker), key), "profile");
                if (!Exists(data, true)) throw Invalid();
                return data;
            }
            var id = NewId();
            var slot = Path.Combine(root, id);
            if (Exists(slot, true)) throw Invalid();
            Directory.CreateDirectory(slot);
            Write(Path.Combine(slot, "owner"), $"Nexus.Web/1 {id} {key}");
            var profile = Directory.CreateDirectory(Path.Combine(slot, "profile"));
            var pending = Path.Combine(slot, "pending");
            Write(pending, id);
            File.Move(pending, marker);
            return profile.FullName;
        }
    }

    internal void Forget(string key)
    {
        if (!IsKey(key)) throw Invalid();
        lock (Gate)
        {
            var marker = Path.Combine(active, key);
            if (!Folder(active, false) || !Exists(marker, false)) return;
            var slot = Owned(Read(marker), key);
            // A missing cache can still be forgotten. Refuse a redirected cache.
            Exists(Path.Combine(slot, "profile"), true);
            var retired = Path.Combine(root, "retired-" + NewId());
            if (!Folder(retired, true)) throw Invalid();
            File.Move(marker, Path.Combine(retired, key));
            Reclaim(retired);
        }
    }

    internal void ForgetAll()
    {
        lock (Gate)
        {
            if (!Folder(active, false)) return;
            var retired = Path.Combine(root, "retired-" + NewId());
            Directory.Move(active, retired);
            Reclaim(retired);
        }
    }

    void ReclaimProfile(string marker)
    {
        var key = Path.GetFileName(marker);
        if (!IsKey(key)) return;
        var id = Read(marker);
        var slot = Owned(id, key);
        var current = Path.Combine(active, key);
        if (Folder(active, false) && Exists(current, false) && Read(current) == id) return;
        var profile = Path.Combine(slot, "profile");
        // Directory.Delete removes nested links without descending through them.
        if (Exists(profile, true)) Directory.Delete(profile, recursive: true);
        File.Delete(Path.Combine(slot, "owner"));
        Directory.Delete(slot);
        File.Delete(marker);
    }

    void Reclaim(string retired) => _ = Task.Run(async () =>
    {
        foreach (int delay in new[] { 0, 250, 1000, 5000, 30000 })
        {
            await Task.Delay(delay).ConfigureAwait(false);
            try
            {
                if (!Folder(retired, false)) return;
                foreach (var marker in Directory.EnumerateFiles(retired))
                {
                    // One damaged or still-locked account should not retain all others.
                    try { ReclaimProfile(marker); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
                }
                Directory.Delete(retired);
                return;
            }
            catch (InvalidDataException) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    });
}
