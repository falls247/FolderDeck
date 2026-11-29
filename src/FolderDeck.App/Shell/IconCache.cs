using System.Collections.Concurrent;
using System.Windows.Media;
using FolderDeck.Core.Paths;

namespace FolderDeck.Shell;

/// <summary>
/// 16 px shell icons for list rows (§9.4). Cached per extension; files whose icon is their own
/// (<c>.exe .lnk .ico</c>…) are cached per path, in a bounded LRU that F5 empties
/// (<see cref="ForgetOwnIcons"/>): an exe or a shortcut may have been replaced.
/// </summary>
public sealed class IconCache : IDisposable
{
    private static readonly HashSet<string> PerPathExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".lnk", ".ico", ".url", ".cur", ".ani", ".scr", ".msc", ".appref-ms",
    };

    private const int MaxOwnIcons = 4000;

    private readonly StaWorkerPool _pool = new(1, "Icons");

    /// <summary>Per extension and the folder: as many as there are kinds of file, so never trimmed.</summary>
    private readonly ConcurrentDictionary<string, ImageSource?> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Icons of files that carry their own (.exe, .lnk…): one per path, so bounded.</summary>
    private readonly LruCache<string, ImageSource?> _ownIcons = new(MaxOwnIcons, long.MaxValue, _ => 0, StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<ImageSource?>> _pending = new(StringComparer.OrdinalIgnoreCase);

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

    private bool TryGetByKey(string key, out ImageSource? icon) =>
        IsOwn(key) ? _ownIcons.TryGet(key, out icon) : _cache.TryGetValue(key, out icon);

    private void Remember(string key, ImageSource? icon)
    {
        if (IsOwn(key))
        {
            _ownIcons.Set(key, icon);
        }
        else
        {
            _cache[key] = icon;
        }
    }

    private async Task<ImageSource?> LoadAsync(string key, string path, bool isFolder)
    {
        try
        {
            var icon = await _pool.RunAsync<ImageSource?>(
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
                TimeSpan.FromSeconds(5)).ConfigureAwait(false);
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
}
