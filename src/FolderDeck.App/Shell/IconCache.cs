using System.Collections.Concurrent;
using System.Windows.Media;
using FolderDeck.Core.Listing;
using FolderDeck.Core.Paths;

namespace FolderDeck.Shell;

/// <summary>
/// 16 px shell icons for list rows (§9.4). Cached per extension; files whose icon is their own
/// (<c>.exe .lnk .ico</c>…) are cached per path, in a bounded LRU that F5 empties
/// (<see cref="ForgetOwnIcons"/>): an exe or a shortcut may have been replaced.
/// A shared (per extension / folder) icon that the shell did not give is asked once more a moment
/// later, then not again for <see cref="MissTtl"/>: never cached as null for good, since one miss
/// would otherwise blank every row of that kind for the rest of the session.
/// </summary>
public sealed class IconCache : IDisposable
{
    private static readonly HashSet<string> PerPathExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".lnk", ".ico", ".url", ".cur", ".ani", ".scr", ".msc", ".appref-ms",
    };

    private const int MaxOwnIcons = 4000;

    /// <summary>How long a shared icon the shell did not give is not asked for again.</summary>
    private static readonly TimeSpan MissTtl = TimeSpan.FromSeconds(30);

    /// <summary>Wait before asking once more for a shared icon that came back empty.</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(300);

    private readonly StaWorkerPool _pool = new(1, "Icons");

    /// <summary>Per extension and the folder: as many as there are kinds of file, so never trimmed.</summary>
    private readonly ConcurrentDictionary<string, ImageSource?> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Icons of files that carry their own (.exe, .lnk…): one per path, so bounded.</summary>
    private readonly LruCache<string, ImageSource?> _ownIcons = new(MaxOwnIcons, long.MaxValue, _ => 0, StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<ImageSource?>> _pending = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Shared keys whose icon the shell did not give lately (shown without an icon until it expires).</summary>
    private readonly TtlCache<string, bool> _misses = new(MissTtl, 512, StringComparer.OrdinalIgnoreCase);

    /// <summary>True for extensions whose files carry their own icon (.exe, .lnk, .ico…).</summary>
    public static bool HasOwnIcon(string extension) => PerPathExtensions.Contains(extension);

    public static string KeyOf(string path, bool isFolder)
    {
        if (isFolder)
        {
            return "<folder>";
        }

        string ext = PathTools.ExtensionOf(path);
        return PerPathExtensions.Contains(ext) ? "path:" + path : "ext:" + ext;
    }

    /// <summary>How many per-path icons are held (for the memory line of app.log).</summary>
    public int OwnIconCount => _ownIcons.Count;

    public bool TryGet(string path, bool isFolder, out ImageSource? icon) => TryGetByKey(KeyOf(path, isFolder), out icon);

    /// <summary>The icon of the kind of <paramref name="name"/> only (an entry inside a zip archive: there is no file to ask).</summary>
    public bool TryGetGeneric(string name, out ImageSource? icon) => TryGetByKey("ext:" + PathTools.ExtensionOf(name), out icon);

    /// <summary>Reads <see cref="TryGetGeneric"/>'s icon: the file is never touched (also for .exe, .lnk…).</summary>
    public Task<ImageSource?> GetGenericAsync(string name)
    {
        string ext = PathTools.ExtensionOf(name);
        string key = "ext:" + ext;
        if (TryGetByKey(key, out var icon))
        {
            return Task.FromResult(icon);
        }

        return _pending.GetOrAdd(key, k => LoadAsync(k, "x" + ext, false));
    }

    /// <summary>The files' own icons are read again when shown next (F5).</summary>
    public void ForgetOwnIcons() => _ownIcons.Clear();

    public Task<ImageSource?> GetAsync(string path, bool isFolder)
    {
        string key = KeyOf(path, isFolder);
        if (TryGetByKey(key, out var icon))
        {
            return Task.FromResult(icon);
        }

        return _pending.GetOrAdd(key, k => LoadAsync(k, path, isFolder));
    }

    public void Dispose() => _pool.Dispose();

    private static bool IsOwn(string key) => key.StartsWith("path:", StringComparison.Ordinal);

    private bool TryGetByKey(string key, out ImageSource? icon)
    {
        if (IsOwn(key))
        {
            return _ownIcons.TryGet(key, out icon);
        }

        if (_cache.TryGetValue(key, out icon))
        {
            return true;
        }

        icon = null;
        return _misses.TryGet(key, out _);
    }

    private void Remember(string key, ImageSource? icon)
    {
        if (IsOwn(key))
        {
            _ownIcons.Set(key, icon); // F5 empties these
        }
        else if (icon is null)
        {
            _misses.Set(key, true);
        }
        else
        {
            _cache[key] = icon;
            _misses.Remove(key);
        }
    }

    private async Task<ImageSource?> LoadAsync(string key, string path, bool isFolder)
    {
        try
        {
            var icon = await ReadAsync(key, path, isFolder).ConfigureAwait(false);
            if (icon is null && !IsOwn(key))
            {
                // Shared by every row of the kind: one empty answer (the shell busy building its image
                // list just after start) is not taken as the answer. The rows wait for this second try.
                await Task.Delay(RetryDelay).ConfigureAwait(false);
                icon = await ReadAsync(key, path, isFolder).ConfigureAwait(false);
            }

            Remember(key, icon);
            return icon;
        }
        catch (QueueTimeoutException)
        {
            return null; // no worker was free (all stuck): not the icon's fault, so asked again when shown again
        }
        catch (Exception)
        {
            Remember(key, null);
            return null;
        }
        finally
        {
            _pending.TryRemove(key, out _);
        }
    }

    private Task<ImageSource?> ReadAsync(string key, string path, bool isFolder) =>
        _pool.RunAsync<ImageSource?>(
            () =>
            {
                if (isFolder)
                {
                    return ShellInterop.GetFileInfoIcon("folder", isFolder: true, useAttributesOnly: true, small: true);
                }

                if (IsOwn(key))
                {
                    return ShellInterop.GetFileInfoIcon(path, isFolder: false, useAttributesOnly: false, small: true)
                        ?? ShellInterop.GetFileInfoIcon("x" + PathTools.ExtensionOf(path), isFolder: false, useAttributesOnly: true, small: true);
                }

                return ShellInterop.GetFileInfoIcon("x" + PathTools.ExtensionOf(path), isFolder: false, useAttributesOnly: true, small: true);
            },
            CancellationToken.None,
            TimeSpan.FromSeconds(5));
}
