using System.IO;
using FolderDeck.Core.Listing;

namespace FolderDeck.Services;

/// <summary>
/// The entry lists of the last few zip archives the cascade showed (<see cref="ArchiveListing.Read"/>),
/// keyed by path, time and size: going deeper into an archive does not read its central directory again,
/// and a changed archive is read anew. Called on the thread pool, never on the UI thread (a big archive's
/// directory takes a while). Thread-safe.
/// </summary>
public sealed class ArchiveTreeCache
{
    private const int Capacity = 4;

    private readonly object _gate = new();
    private readonly LinkedList<(string Key, ArchiveTree Tree)> _trees = new();

    /// <summary>The direct children of <paramref name="place"/>, and whether the archive had more entries than were read.</summary>
    public (FolderListing Listing, bool Truncated) List(ArchiveEntryRef place, CancellationToken cancellationToken)
    {
        string display = place.DisplayPath;
        FileInfo info;
        try
        {
            info = new FileInfo(place.ArchivePath);
            if (!info.Exists)
            {
                return (FolderListing.Failed(display, ListingStatus.NotFound), false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (FolderListing.Failed(display, ListingStatus.Error, ex.Message), false);
        }

        if (FileContent.IsCloudOnly(place.ArchivePath))
        {
            return (FolderListing.Failed(display, ListingStatus.Error, "オンラインのみのファイルのため中身を読みません"), false);
        }

        string key = $"{info.FullName.ToUpperInvariant()}|{info.LastWriteTimeUtc.Ticks}|{info.Length}";
        ArchiveTree? tree = Find(key);
        if (tree is null)
        {
            tree = ArchiveListing.Read(place.ArchivePath, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (tree is null)
            {
                return (FolderListing.Failed(display, ListingStatus.Error, "ZIP として読めません"), false);
            }

            Add(key, tree);
        }

        return (tree.List(place.Inner), tree.Truncated);
    }

    private ArchiveTree? Find(string key)
    {
        lock (_gate)
        {
            for (var node = _trees.First; node is not null; node = node.Next)
            {
                if (node.Value.Key == key)
                {
                    _trees.Remove(node);
                    _trees.AddFirst(node);
                    return node.Value.Tree;
                }
            }

            return null;
        }
    }

    private void Add(string key, ArchiveTree tree)
    {
        lock (_gate)
        {
            _trees.AddFirst((key, tree));
            while (_trees.Count > Capacity)
            {
                _trees.RemoveLast();
            }
        }
    }
}
