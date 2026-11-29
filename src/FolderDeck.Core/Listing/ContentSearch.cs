using System.Globalization;
using System.Text;
using System.Threading.Channels;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Ordering;
using FolderDeck.Core.Paths;

namespace FolderDeck.Core.Listing;

/// <summary>
/// How the search of the contents compares: the text and the words are both folded
/// (<see cref="Fold"/>) and then compared ordinally, which is much faster than a linguistic
/// comparison over megabytes of text and can be done once per file (<see cref="ContentTextCache"/>).
/// The rules are those of <see cref="NameSearch"/>: every word anywhere, case, full / half width
/// and hiragana / katakana ignored. White space is ignored as well (removed from the text): a PDF
/// often breaks a line or puts spaces inside a word, so "会議資料" also finds "会議 資\n料".
/// </summary>
public static class ContentMatch
{
    /// <summary>NFKC (width), lower case, katakana to hiragana, white space removed.</summary>
    public static string Fold(string text)
    {
        if (text.Length == 0)
        {
            return text;
        }

        string normalized;
        try
        {
            normalized = text.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            normalized = text; // an unpaired surrogate (a broken document) cannot be normalized
        }

        var folded = new StringBuilder(normalized.Length);
        foreach (char c in normalized)
        {
            if (char.IsWhiteSpace(c))
            {
                continue;
            }

            folded.Append(c is >= 'ァ' and <= 'ヶ' ? (char)(c - 0x60) : char.ToLowerInvariant(c));
        }

        return folded.ToString();
    }

    /// <summary>The folded words of <paramref name="query"/> (empty: nothing to search for).</summary>
    public static string[] Terms(string? query) =>
        NameSearch.Terms(query).Select(Fold).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>Every one of the folded <paramref name="terms"/> is in the folded <paramref name="text"/>.</summary>
    public static bool Matches(string text, IReadOnlyList<string> terms)
    {
        foreach (string term in terms)
        {
            if (!text.Contains(term, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return terms.Count > 0;
    }
}

/// <summary>A file the index says holds the words, with the last write time it was indexed at (null: not told).</summary>
public readonly record struct IndexedFile(string Path, DateTime? ModifiedUtc);

/// <summary>How far a search of the contents got: files read (or found in the index) of the documents seen so far.</summary>
public readonly record struct ContentSearchProgress(int Checked, int Candidates);

/// <summary>
/// The search of the documents' text (<see cref="DocumentText"/>) in the shown folder: its own files
/// only, or every subfolder too (setting <c>search_scope</c> = <c>recursive</c>; the walk is that of
/// <see cref="DeepSearch"/>: no junctions or symbolic links, folders that cannot be read skipped).
/// Unlike the search of the names, the folder's own files are included (the list does not show
/// what their text holds). The walk lists the documents and several pool threads read them at once
/// (<see cref="Parallelism"/>; reading is I/O and parsing). The texts are kept in a
/// <see cref="ContentTextCache"/>. The Windows Search index, when given, is asked at the same time:
/// a file it names whose last write time is the one indexed counts without being read (shown at
/// once); anything else, also a file the index does not name (its word breaking is not ours), is read.
/// Cloud-only files and files over <see cref="DocumentText.MaxFileBytes"/> are not read.
/// </summary>
public static class ContentSearch
{
    /// <summary>Documents read at once: half the processors, 1 to 4 (more mostly makes a disk seek).</summary>
    public static int Parallelism { get; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    /// <summary>An index time this close to the file's counts as the same (the index rounds).</summary>
    private static readonly TimeSpan SameTime = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Runs the search. <paramref name="index"/> (may be null) gets the root, the words and whether
    /// subfolders count and returns candidates; <paramref name="read"/> is <see cref="DocumentText.Read"/>
    /// (or a stand-in). <paramref name="onFound"/> gets the matches in batches and <paramref name="onProgress"/>
    /// the progress, both from pool threads. Throws <see cref="OperationCanceledException"/> when
    /// <paramref name="cancellationToken"/> fires.
    /// </summary>
    public static async Task<DeepSearchEnd> RunAsync(
        IFileSystem fs,
        string root,
        bool recursive,
        string query,
        ListingFilter filter,
        Func<string, IReadOnlyList<string>, bool, CancellationToken, IReadOnlyList<IndexedFile>>? index,
        Func<string, CancellationToken, string?> read,
        ContentTextCache cache,
        Action<IReadOnlyList<FsEntry>> onFound,
        Action<ContentSearchProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        var terms = ContentMatch.Terms(query);
        if (terms.Length == 0)
        {
            return DeepSearchEnd.Complete;
        }

        var sink = new DeepSearch.Sink(path => InScope(root, path, recursive), onFound);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = stop.Token;
        var progress = new Progress(onProgress);
        var queue = Channel.CreateBounded<FsEntry>(new BoundedChannelOptions(256) { SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });

        var indexTask = index is null
            ? Task.CompletedTask
            : Task.Run(() => FromIndex(index(root, NameSearch.Terms(query), recursive, token)), token);
        var walkTask = Task.Run(() => WalkAsync(), token);
        var readTask = Parallel.ForEachAsync(
            queue.Reader.ReadAllAsync(token),
            new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = token },
            (entry, ct) =>
            {
                if (!sink.Contains(entry.FullPath) && ContentMatch.Matches(cache.GetOrRead(entry, read, ct), terms))
                {
                    sink.Add(entry);
                    Full();
                }

                progress.Checked();
                return ValueTask.CompletedTask;
            });
        try
        {
            await Task.WhenAll(IgnoreIndexFailure(indexTask), walkTask, readTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (sink.IsFull && !cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            stop.Cancel();
            queue.Writer.TryComplete();
        }

        cancellationToken.ThrowIfCancellationRequested();
        sink.Flush();
        progress.Report(force: true);
        return sink.IsFull ? DeepSearchEnd.Limit : DeepSearchEnd.Complete;

        void Full()
        {
            if (sink.IsFull)
            {
                stop.Cancel();
            }
        }

        async Task WalkAsync()
        {
            try
            {
                var pending = new Queue<string>();
                pending.Enqueue(root);
                while (pending.Count > 0)
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var entry in DeepSearch.Children(fs, pending.Dequeue(), filter, token))
                    {
                        if (entry.IsDirectory)
                        {
                            if (recursive && !entry.IsReparsePoint)
                            {
                                pending.Enqueue(entry.FullPath);
                            }
                        }
                        else if (IsReadable(entry))
                        {
                            progress.Candidate();
                            await queue.Writer.WriteAsync(entry, token).ConfigureAwait(false);
                        }
                    }
                }
            }
            finally
            {
                queue.Writer.TryComplete();
            }
        }

        void FromIndex(IReadOnlyList<IndexedFile> hits)
        {
            foreach (var hit in hits)
            {
                token.ThrowIfCancellationRequested();
                if (hit.ModifiedUtc is not { } indexed
                    || !InScope(root, hit.Path, recursive)
                    || !DocumentText.IsSearchable(hit.Path)
                    || !DeepSearch.PassesNames(root, hit.Path, filter))
                {
                    continue;
                }

                if (fs.GetEntry(hit.Path) is { IsDirectory: false } entry
                    && DeepSearch.Passes(entry, filter)
                    && IsReadable(entry)
                    && (entry.LastWriteTimeUtc - indexed.ToUniversalTime()).Duration() <= SameTime)
                {
                    sink.Add(entry);
                    Full();
                }
            }
        }

        async Task IgnoreIndexFailure(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLog.Warn("Content search: the index could not be asked; the files are read alone", ex);
            }
        }
    }

    /// <summary>
    /// The Windows Search query for the documents below (<paramref name="recursive"/>) or directly in
    /// <paramref name="root"/> whose text holds every one of <paramref name="terms"/> (one
    /// <c>CONTAINS</c> per word, as a phrase), of the kinds <see cref="DocumentText"/> reads, at most
    /// <paramref name="max"/> rows: the path and the last write time. Quotes are doubled, and double
    /// quotes inside a word dropped (they would end the phrase).
    /// </summary>
    public static string IndexQuery(string root, IReadOnlyList<string> terms, bool recursive, int max)
    {
        static string Quote(string text) => text.Replace("'", "''", StringComparison.Ordinal);

        string folder = Quote(root.TrimEnd('\\') + (recursive ? "\\" : string.Empty));
        string scope = recursive ? $"SCOPE='file:{folder}'" : $"DIRECTORY='file:{folder}'";
        string kinds = string.Join(" OR ", DocumentText.Extensions.Select(e => $"System.FileExtension = '{e}'")); // the provider has no IN
        var where = terms
            .Select(t => t.Replace("\"", string.Empty, StringComparison.Ordinal))
            .Where(t => t.Length > 0)
            .Select(t => $" AND CONTAINS(System.Search.Contents, '\"{Quote(t)}\"')");
        // System.ItemUrl, not System.ItemPathDisplay: the display path has localized folder names
        // ("C:\ユーザー\…\ドキュメント"), the URL the real one ("file:C:/Users/…/Documents"); see PathOfItemUrl.
        return $"SELECT TOP {max.ToString(CultureInfo.InvariantCulture)} System.ItemUrl, System.DateModified FROM SystemIndex WHERE {scope} AND ({kinds}){string.Concat(where)}";
    }

    /// <summary>The file path of an index row's <c>System.ItemUrl</c> (<c>file:C:/a/b.docx</c> → <c>C:\a\b.docx</c>); null for another scheme.</summary>
    public static string? PathOfItemUrl(string? url) =>
        url is not null && url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && url.Length > 5
            ? url[5..].Replace('/', '\\')
            : null;

    /// <summary>A file of the folder itself, or (<paramref name="recursive"/>) anywhere below it.</summary>
    public static bool InScope(string root, string path, bool recursive) =>
        recursive
            ? PathTools.IsSameOrUnder(path, root) && !PathTools.PathEquals(path, root)
            : PathTools.PathEquals(PathTools.ParentOf(path), root);

    private static bool IsReadable(in FsEntry entry) =>
        DocumentText.IsSearchable(entry.Name)
        && entry.Length <= DocumentText.MaxFileBytes
        && !FileContent.IsCloudOnly(entry.Attributes);

    /// <summary>Counts and reports (at most every <see cref="ProgressInterval"/>) from several threads.</summary>
    private sealed class Progress(Action<ContentSearchProgress>? report)
    {
        private int _checked;
        private int _candidates;
        private long _last;

        public void Candidate()
        {
            Interlocked.Increment(ref _candidates);
            Report(force: false);
        }

        public void Checked()
        {
            Interlocked.Increment(ref _checked);
            Report(force: false);
        }

        public void Report(bool force)
        {
            if (report is null)
            {
                return;
            }

            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref _last);
            if (!force && (now - last < ProgressInterval.TotalMilliseconds || Interlocked.CompareExchange(ref _last, now, last) != last))
            {
                return;
            }

            Interlocked.Exchange(ref _last, now);
            report(new ContentSearchProgress(Volatile.Read(ref _checked), Volatile.Read(ref _candidates)));
        }
    }
}
