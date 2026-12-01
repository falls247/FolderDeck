using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Listing;
using FolderDeck.Core.Paths;

namespace FolderDeck.Shell;

/// <summary>
/// The folder a shortcut (.lnk) leads to, so that the app opens and expands it as that folder
/// instead of handing it to Explorer. The link is read as written (<see cref="WindowsRecent.ReadTarget"/>:
/// its raw path, never <c>IShellLink::Resolve</c>, which is slow and may show UI), on an STA worker
/// of its own (the shared shell worker can be busy for seconds with the Windows recent items).
/// A link to anything but an existing folder (a file, a program, a shell place without a path)
/// gives null and stays a file. Results are cached for a minute (F5 empties the cache).
/// </summary>
public sealed class LinkTargets : IDisposable
{
    public const string Extension = ".lnk";

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long the target may take to say it is a folder (a sleeping server).</summary>
    private static readonly TimeSpan ExistsTimeout = TimeSpan.FromSeconds(2);

    private readonly StaWorkerPool _worker = new(1, "Links");

    /// <summary>Link path → its folder ("" = not a folder).</summary>
    private readonly TtlCache<string, string> _cache = new(FolderListingCache.DefaultTtl, 4000, PathTools.Comparer);

    /// <summary>A file whose name ends in .lnk (any case).</summary>
    public static bool IsLink(string? path) =>
        path is not null && path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>The folder that was found for <paramref name="lnkPath"/> before, without asking again.</summary>
    public bool TryGetCached(string lnkPath, out string? folder)
    {
        if (_cache.TryGet(lnkPath, out string cached))
        {
            folder = cached.Length == 0 ? null : cached;
            return true;
        }

        folder = null;
        return false;
    }

    /// <summary>
    /// The folder <paramref name="lnkPath"/> leads to (normalized), or null when it is not a link to
    /// an existing folder. ネットワーク and a computer (<c>\\server</c>) count as folders. Never throws
    /// but for cancellation.
    /// </summary>
    public async Task<string?> FolderOfAsync(string lnkPath, CancellationToken ct)
    {
        if (!IsLink(lnkPath))
        {
            return null;
        }

        if (TryGetCached(lnkPath, out string? known))
        {
            return known;
        }

        string? target;
        try
        {
            target = await _worker.RunAsync(() => WindowsRecent.ReadTarget(lnkPath), ct, ReadTimeout);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Shortcut could not be read: {lnkPath}", ex);
            return null; // not cached: the worker may only have been busy
        }

        if (target is null)
        {
            _cache.Set(lnkPath, string.Empty);
            return null;
        }

        if (NetworkPaths.IsVirtual(target))
        {
            string place = NetworkPaths.IsRoot(target) ? NetworkPaths.Root : NetworkPaths.NormalizeServer(target)!;
            _cache.Set(lnkPath, place);
            return place;
        }

        bool isFolder;
        try
        {
            isFolder = await Task.Run(() => Directory.Exists(target), ct).WaitAsync(ExistsTimeout, ct);
        }
        catch (TimeoutException)
        {
            return null; // not cached: the target may answer next time
        }

        string folder = isFolder ? PathTools.NormalizeOrSelf(target) : string.Empty;
        _cache.Set(lnkPath, folder);
        return folder.Length == 0 ? null : folder;
    }

    public void Clear() => _cache.Clear();

    public void Dispose() => _worker.Dispose();
}
