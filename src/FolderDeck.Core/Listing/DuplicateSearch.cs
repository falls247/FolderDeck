using System.Collections.Concurrent;
using System.Security.Cryptography;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Ordering;
using FolderDeck.Core.Paths;

namespace FolderDeck.Core.Listing;

/// <summary>Files with the same contents (the same SHA-256): kept first, then the rest (<see cref="DuplicateSearch.KeeperOrder"/>).</summary>
public sealed record DuplicateGroup(string Hash, IReadOnlyList<FsEntry> Files)
{
    public long TotalLength => Files.Sum(f => f.Length);
}

/// <summary>What a running duplicate search has done: the files listed, then the candidates hashed.</summary>
public readonly record struct DuplicateProgress(bool Hashing, int Listed, int Checked, int Candidates);

/// <summary>The result of <see cref="DuplicateSearch.RunAsync"/>.</summary>
public sealed record DuplicateResult(IReadOnlyList<DuplicateGroup> Groups, DeepSearchEnd End, int Unreadable);

/// <summary>
/// The search for files with the same contents below a folder (the shown one; its subfolders only
/// when <c>recursive</c>, the setting <c>search_scope</c>). Files are grouped by size, then by a
/// hash of their first <see cref="HeadLength"/> bytes, then by the SHA-256 of the whole file: only
/// files that share a size are ever read. Empty files are left out (they would all match). With
/// <c>targets</c> only the groups that hold one of them are returned (「同じ中身のファイルを探す」).
/// The walk follows the rules of <see cref="DeepSearch"/> (no junctions or links, unreadable folders
/// skipped, the listing filter). Hashes are cached by path, size and time, so a search run again
/// (after a refresh or a delete) reads only what changed. Pool threads only: every member may block.
/// </summary>
public static class DuplicateSearch
{
    /// <summary>The bytes of the first hash (most files that share a size differ early).</summary>
    public const int HeadLength = 64 * 1024;

    private const int MaxCached = 100_000;

    private static readonly ConcurrentDictionary<string, (long Length, DateTime Time, string? Head, string? Full)> s_cache = new(PathTools.Comparer);

    public static async Task<DuplicateResult> RunAsync(
        IFileSystem fs,
        string root,
        bool recursive,
        ListingFilter filter,
        IReadOnlyCollection<string>? targets,
        Func<string, Stream> open,
        Action<DuplicateProgress>? progress,
        CancellationToken cancellationToken)
    {
        return await Task.Run(() => Run(fs, root, recursive, filter, targets, open, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static DuplicateResult Run(
        IFileSystem fs, string root, bool recursive, ListingFilter filter, IReadOnlyCollection<string>? targets,
        Func<string, Stream> open, Action<DuplicateProgress>? progress, CancellationToken ct)
    {
        var end = DeepSearchEnd.Complete;
        var files = new List<FsEntry>();
        var pending = new Queue<string>();
        pending.Enqueue(root);
        long lastReport = 0;
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var entry in DeepSearch.Children(fs, pending.Dequeue(), filter, ct))
            {
                if (entry.IsDirectory)
                {
                    if (recursive && !entry.IsReparsePoint)
                    {
                        pending.Enqueue(entry.FullPath);
                    }
                }
                else if (entry.Length > 0 && !entry.IsReparsePoint)
                {
                    files.Add(entry);
                }
            }

            Report(new DuplicateProgress(false, files.Count, 0, 0));
        }

        var targetSet = targets is null ? null : new HashSet<string>(targets, PathTools.Comparer);
        var targetSizes = targetSet is null ? null
            : files.Where(f => targetSet.Contains(f.FullPath)).Select(f => f.Length).ToHashSet();
        var candidates = files
            .GroupBy(f => f.Length)
            .Where(g => g.Skip(1).Any() && (targetSizes is null || targetSizes.Contains(g.Key)))
            .SelectMany(g => g)
            .ToList();
        if (candidates.Count > DeepSearch.MaxResults)
        {
            // Keep whole sizes, the largest first (they free the most), up to the limit.
            candidates = files
                .GroupBy(f => f.Length)
                .Where(g => g.Skip(1).Any() && (targetSizes is null || targetSizes.Contains(g.Key)))
                .OrderByDescending(g => g.Key)
                .Aggregate(new List<FsEntry>(), (taken, g) =>
                {
                    if (taken.Count + g.Count() <= DeepSearch.MaxResults)
                    {
                        taken.AddRange(g);
                    }

                    return taken;
                });
            end = DeepSearchEnd.Limit;
        }

        int done = 0;
        int unreadable = 0;
        var heads = new Dictionary<FsEntry, string>();
        foreach (var file in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (Hash(file, open, full: false, ct) is { } head)
            {
                heads[file] = head;
            }
            else
            {
                unreadable++;
            }

            done++;
            Report(new DuplicateProgress(true, files.Count, done, candidates.Count));
        }

        var groups = new List<DuplicateGroup>();
        foreach (var same in heads.GroupBy(p => (p.Key.Length, p.Value)).Where(g => g.Skip(1).Any()))
        {
            var byFull = new Dictionary<string, List<FsEntry>>(StringComparer.Ordinal);
            foreach (var (file, _) in same)
            {
                ct.ThrowIfCancellationRequested();
                // A file not longer than the head was hashed whole already.
                string? full = file.Length <= HeadLength ? same.Key.Value : Hash(file, open, full: true, ct);
                if (full is null)
                {
                    unreadable++;
                    continue;
                }

                if (!byFull.TryGetValue(full, out var list))
                {
                    byFull[full] = list = [];
                }

                list.Add(file);
            }

            foreach (var (hash, list) in byFull)
            {
                if (list.Count > 1 && (targetSet is null || list.Any(f => targetSet.Contains(f.FullPath))))
                {
                    groups.Add(new DuplicateGroup(hash, KeeperOrder(root, list)));
                }
            }
        }

        TrimCache();
        var sorted = groups
            .OrderByDescending(g => g.TotalLength)
            .ThenBy(g => g.Files[0].FullPath, NaturalComparer.Instance)
            .ToList();
        return new DuplicateResult(sorted, end, unreadable);

        void Report(DuplicateProgress p)
        {
            long now = Environment.TickCount64;
            if (progress is not null && (now - lastReport >= 200 || (p.Hashing && p.Checked == p.Candidates)))
            {
                lastReport = now;
                progress(p);
            }
        }
    }

    /// <summary>
    /// The order of a group: the file to keep first (「各グループで 1 件を残して選択」 selects the
    /// rest) — the oldest by modified time, then the one nearest to <paramref name="root"/>, then by
    /// path in natural order.
    /// </summary>
    public static IReadOnlyList<FsEntry> KeeperOrder(string root, IEnumerable<FsEntry> files) => files
        .OrderBy(f => f.LastWriteTimeUtc)
        .ThenBy(f => Depth(root, f.FullPath))
        .ThenBy(f => f.FullPath, NaturalComparer.Instance)
        .ToList();

    private static int Depth(string root, string path) =>
        Path.GetRelativePath(root, path).Count(c => c == Path.DirectorySeparatorChar);

    /// <summary>The hash of the head (or of the whole file); null when it cannot be read.</summary>
    private static string? Hash(in FsEntry file, Func<string, Stream> open, bool full, CancellationToken ct)
    {
        if (s_cache.TryGetValue(file.FullPath, out var known) && known.Length == file.Length && known.Time == file.LastWriteTimeUtc)
        {
            if ((full ? known.Full : known.Head) is { } cached)
            {
                return cached;
            }
        }

        try
        {
            using var stream = open(file.FullPath);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[full ? 1024 * 1024 : HeadLength];
            long left = full ? long.MaxValue : HeadLength;
            int read;
            while (left > 0 && (read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, left))) > 0)
            {
                ct.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
                left -= read;
            }

            string value = Convert.ToHexString(hash.GetHashAndReset());
            var entry = file;
            bool whole = full || entry.Length <= HeadLength; // the head of a short file is all of it
            (long, DateTime, string?, string?) Fresh() => (entry.Length, entry.LastWriteTimeUtc, whole && entry.Length <= HeadLength || !full ? value : null, whole ? value : null);
            s_cache.AddOrUpdate(
                file.FullPath,
                _ => Fresh(),
                (_, old) => old.Length != entry.Length || old.Time != entry.LastWriteTimeUtc ? Fresh()
                    : full ? old with { Full = value }
                    : old with { Head = value, Full = whole ? value : old.Full });
            return value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // locked, denied or gone: left out, as an unreadable folder is
        }
    }

    private static void TrimCache()
    {
        if (s_cache.Count > MaxCached)
        {
            s_cache.Clear();
        }
    }
}
