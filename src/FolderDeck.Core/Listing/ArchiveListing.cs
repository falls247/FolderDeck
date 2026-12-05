using System.IO.Compression;
using FolderDeck.Core.Infrastructure;

namespace FolderDeck.Core.Listing;

/// <summary>
/// A place inside a zip archive: the archive file and the path inside it ("/" separators, no leading
/// or trailing separator; "" is the archive's root). Carried as a typed value, never as a path string
/// to split again: a real folder may be named "b.zip", and a path that looks like a folder of the file
/// system would reach navigation, rename, delete and drag, which take any fully qualified path.
/// </summary>
public sealed record ArchiveEntryRef(string ArchivePath, string Inner)
{
    /// <summary>The archive's root.</summary>
    public static ArchiveEntryRef Root(string archivePath) => new(archivePath, string.Empty);

    /// <summary>"C:\x\b.zip\sub\a.txt": for names, tool tips and cache keys only (nothing splits it).</summary>
    public string DisplayPath => Inner.Length == 0 ? ArchivePath : ArchivePath + "\\" + Inner.Replace('/', '\\');

    /// <summary>The last segment (the archive's file name at the root).</summary>
    public string Name => Inner.Length == 0 ? Path.GetFileName(ArchivePath) : Inner[(Inner.LastIndexOf('/') + 1)..];

    public ArchiveEntryRef Child(string name) => new(ArchivePath, Inner.Length == 0 ? name : Inner + "/" + name);
}

/// <summary>
/// The folders and files of one zip archive, read from its central directory once
/// (<see cref="ArchiveListing.Read"/>); <see cref="List"/> gives the direct children of a folder in it
/// as an ordinary <see cref="FolderListing"/>. Immutable after it is built.
/// </summary>
public sealed class ArchiveTree
{
    private readonly Dictionary<string, List<FsEntry>> _children;

    internal ArchiveTree(string archivePath, Dictionary<string, List<FsEntry>> children, int fileCount, bool truncated)
    {
        ArchivePath = archivePath;
        _children = children;
        FileCount = fileCount;
        Truncated = truncated;
    }

    public string ArchivePath { get; }

    /// <summary>Files in all its folders (folder entries are not counted).</summary>
    public int FileCount { get; }

    /// <summary>The archive had more than <see cref="ArchiveListing.MaxEntries"/> entries: only those were read.</summary>
    public bool Truncated { get; }

    /// <summary>The direct children of <paramref name="inner"/>, sorted as a folder is; not found for a folder the archive does not have.</summary>
    public FolderListing List(string inner)
    {
        string display = new ArchiveEntryRef(ArchivePath, inner).DisplayPath;
        if (!_children.TryGetValue(inner, out var entries))
        {
            return FolderListing.Failed(display, ListingStatus.NotFound);
        }

        var sorted = new List<FsEntry>(entries);
        FolderLister.Sort(sorted);
        return new FolderListing(display, sorted);
    }
}

/// <summary>
/// Reads the entry list of a zip archive (.zip / .jar / .nupkg) for the cascade: only the central
/// directory at the end of the file (no entry is decompressed). A cloud-only file is not opened, so
/// as not to download it. Entries with an unsafe name (<see cref="Normalize"/>) are left out, not
/// renamed. Never throws (a cancelled read gives null).
/// </summary>
public static class ArchiveListing
{
    /// <summary>At most this many entries are read; the rest are left out (<see cref="ArchiveTree.Truncated"/>).</summary>
    public const int MaxEntries = 50_000;

    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    /// <summary>Null when the file is missing, unreadable, not a zip, or cloud-only.</summary>
    public static ArchiveTree? Read(string path, CancellationToken cancellationToken = default, int maxEntries = MaxEntries)
    {
        if (FileContent.IsCloudOnly(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            cancellationToken.ThrowIfCancellationRequested();
            return Build(path, zip.Entries, maxEntries, cancellationToken);
        }
        catch (Exception ex) when (OfficeText.IsReadFailure(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// The safe inner path of an entry name ("/" separators, no trailing separator), and whether it
    /// names a folder; null for a name that could reach outside a folder or that Windows cannot hold:
    /// empty, "." or ".." segments, a rooted path, a drive letter, characters not allowed in a file
    /// name, a segment ending in "." or " ", a reserved device name (CON, NUL, COM1…).
    /// </summary>
    public static (string Inner, bool IsFolder)? Normalize(string fullName)
    {
        if (string.IsNullOrEmpty(fullName))
        {
            return null;
        }

        string name = fullName.Replace('\\', '/');
        bool folder = name.EndsWith('/');
        if (folder)
        {
            name = name[..^1];
        }

        if (name.Length == 0)
        {
            return null;
        }

        foreach (string segment in name.Split('/'))
        {
            if (!IsSafeSegment(segment))
            {
                return null;
            }
        }

        return (name, folder);
    }

    private static bool IsSafeSegment(string segment)
    {
        if (segment.Length == 0 || segment is "." or ".." || segment.EndsWith('.') || segment.EndsWith(' ')
            || segment.IndexOfAny(InvalidNameChars) >= 0)
        {
            return false;
        }

        int dot = segment.IndexOf('.');
        string stem = (dot < 0 ? segment : segment[..dot]).TrimEnd(' ').ToUpperInvariant();
        return stem switch
        {
            "CON" or "PRN" or "AUX" or "NUL" => false,
            _ when stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]) => false,
            _ => true,
        };
    }

    private static ArchiveTree Build(string archivePath, IReadOnlyList<ZipArchiveEntry> entries, int maxEntries, CancellationToken cancellationToken)
    {
        var children = new Dictionary<string, List<FsEntry>>(StringComparer.Ordinal) { [string.Empty] = [] };
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // inner paths already placed (folders and files)
        bool truncated = entries.Count > maxEntries;
        int count = Math.Min(entries.Count, maxEntries);
        int files = 0;
        for (int i = 0; i < count; i++)
        {
            if ((i & 1023) == 1023)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var entry = entries[i];
            if (Normalize(entry.FullName) is not { } normal)
            {
                continue;
            }

            int slash = normal.Inner.LastIndexOf('/');
            string parent = slash < 0 ? string.Empty : normal.Inner[..slash];
            if (!EnsureFolder(archivePath, parent, children, taken))
            {
                continue; // a file of that name holds the place of the folder
            }

            if (normal.IsFolder)
            {
                EnsureFolder(archivePath, normal.Inner, children, taken);
                continue;
            }

            if (!taken.Add(normal.Inner))
            {
                continue; // the first entry of a name wins
            }

            DateTime modified;
            try
            {
                modified = entry.LastWriteTime.UtcDateTime;
            }
            catch (ArgumentOutOfRangeException)
            {
                modified = DateTime.MinValue;
            }

            var reference = new ArchiveEntryRef(archivePath, normal.Inner);
            children[parent].Add(new FsEntry(reference.Name, reference.DisplayPath, false, false, entry.Length, modified, FileAttributes.ReadOnly));
            files++;
        }

        return new ArchiveTree(archivePath, children, files, truncated);
    }

    /// <summary>Makes <paramref name="inner"/> and the folders above it; false when a file already holds one of those names.</summary>
    private static bool EnsureFolder(string archivePath, string inner, Dictionary<string, List<FsEntry>> children, HashSet<string> taken)
    {
        if (children.ContainsKey(inner))
        {
            return true;
        }

        int slash = inner.LastIndexOf('/');
        string parent = slash < 0 ? string.Empty : inner[..slash];
        if (!EnsureFolder(archivePath, parent, children, taken) || !taken.Add(inner))
        {
            return false;
        }

        var reference = new ArchiveEntryRef(archivePath, inner);
        children[parent].Add(new FsEntry(reference.Name, reference.DisplayPath, true, false, 0, DateTime.MinValue, FileAttributes.Directory));
        children[inner] = [];
        return true;
    }
}
