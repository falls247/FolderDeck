using System.Security.Principal;
using FolderDeck.Core.Drives;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Listing;
using FolderDeck.Core.Paths;

namespace FolderDeck.Shell;

/// <summary>
/// Lists ごみ箱 (<see cref="RecycleBinPaths.Root"/>): the current user's deleted items of every fixed
/// and removable drive, read from the drives' <c>$Recycle.Bin\&lt;SID&gt;</c> folders
/// (<see cref="RecycleBinIndex"/>), never through the shell. A drive that does not answer within
/// <see cref="DriveTimeout"/> is left out of this listing. Keeps the last listing's items so the app
/// knows where each $R item came from (<see cref="InfoOf"/>).
/// </summary>
public sealed class RecycleBinSource : IVirtualFolderSource
{
    private static readonly TimeSpan DriveTimeout = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private Dictionary<string, BinInfo> _items = new(PathTools.Comparer);
    private string? _sid;

    public async Task<FolderListing> ListAsync(string path, CancellationToken cancellationToken)
    {
        string? sid = Sid();
        if (sid is null)
        {
            return FolderListing.Failed(path, ListingStatus.Error, "ユーザーを確認できません");
        }

        var reads = DriveCatalog.Enumerate()
            .Where(d => d.Kind is DriveKind.Fixed or DriveKind.Removable)
            .Select(d => ReadDriveAsync(Path.Combine(d.Root, "$Recycle.Bin", sid), cancellationToken))
            .ToList();
        var found = (await Task.WhenAll(reads).ConfigureAwait(false)).SelectMany(x => x).ToList();
        cancellationToken.ThrowIfCancellationRequested();

        var byPath = new Dictionary<string, BinInfo>(PathTools.Comparer);
        foreach (var item in found)
        {
            byPath[item.BinPath] = item;
        }

        lock (_gate)
        {
            _items = byPath;
        }

        var entries = found.Select(RecycleBinIndex.ToEntry).ToList();
        FolderLister.Sort(entries);
        return new FolderListing(path, entries);
    }

    /// <summary>The deleted item of a $R path as last listed (where it was, when it was deleted); null when not known.</summary>
    public BinInfo? InfoOf(string? binPath)
    {
        if (binPath is null)
        {
            return null;
        }

        lock (_gate)
        {
            return _items.TryGetValue(PathTools.TrimTrailingSeparators(binPath), out var item) ? item : null;
        }
    }

    private static async Task<IReadOnlyList<BinInfo>> ReadDriveAsync(string folder, CancellationToken cancellationToken)
    {
        var read = Task.Run(() => RecycleBinIndex.ReadFolder(folder, cancellationToken), cancellationToken);
        try
        {
            return await read.WaitAsync(DriveTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            AppLog.Warn($"Recycle Bin: {folder} did not answer within {DriveTimeout.TotalSeconds:0} s");
            return [];
        }
    }

    private string? Sid()
    {
        if (_sid is null)
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                _sid = identity.User?.Value;
            }
            catch (System.Security.SecurityException ex)
            {
                AppLog.Warn("Recycle Bin: the user's SID is unknown", ex);
            }
        }

        return _sid;
    }
}

/// <summary>Hands each place that is not a folder to its lister: ごみ箱 to <see cref="RecycleBinSource"/>, the network to <see cref="NetworkBrowser"/>.</summary>
public sealed class VirtualFolders(NetworkBrowser network, RecycleBinSource recycleBin) : IVirtualFolderSource
{
    public Task<FolderListing> ListAsync(string path, CancellationToken cancellationToken) =>
        RecycleBinPaths.IsRoot(path) ? recycleBin.ListAsync(path, cancellationToken) : network.ListAsync(path, cancellationToken);
}
