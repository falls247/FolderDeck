using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Listing;

namespace FolderDeck.Core.Tests;

public class ContentSearchTests
{
    private static readonly Dictionary<string, string> Texts = new(StringComparer.OrdinalIgnoreCase)
    {
        [@"C:\r\top.docx"] = "今期の予算案",
        [@"C:\r\other.pdf"] = "議事録",
        [@"C:\r\a\deep.xlsx"] = "予算 の 内訳",
        [@"C:\r\a\b\deeper.pdf"] = "ＰＤＦの改行で\n予\n算", // width and white space are ignored
        [@"C:\r\note.txt"] = "予算", // not a kind that is read
        [@"C:\r\link\loop.pdf"] = "予算",
        [@"C:\r\cloud.pdf"] = "予算",
    };

    private static FakeFileSystem Tree() => new FakeFileSystem()
        .AddFile(@"C:\r\top.docx")
        .AddFile(@"C:\r\other.pdf")
        .AddFile(@"C:\r\note.txt")
        .AddFile(@"C:\r\a\deep.xlsx")
        .AddFile(@"C:\r\a\b\deeper.pdf")
        .AddFile(@"C:\r\cloud.pdf", extra: FileAttributes.Offline)
        .AddFolder(@"C:\r\link", reparse: true)
        .AddFile(@"C:\r\link\loop.pdf");

    private static async Task<(List<string> Found, int Reads)> Run(
        FakeFileSystem fs,
        bool recursive,
        Func<string, IReadOnlyList<string>, bool, CancellationToken, IReadOnlyList<IndexedFile>>? index = null,
        ContentTextCache? cache = null,
        string query = "予算")
    {
        var found = new List<string>();
        int reads = 0;
        var end = await ContentSearch.RunAsync(fs, @"C:\r", recursive, query, ListingFilter.None, index,
            (path, _) =>
            {
                Interlocked.Increment(ref reads);
                return Texts.GetValueOrDefault(path);
            },
            cache ?? new ContentTextCache(),
            batch =>
            {
                lock (found)
                {
                    found.AddRange(batch.Select(e => e.FullPath));
                }
            },
            onProgress: null,
            CancellationToken.None);
        Assert.Equal(DeepSearchEnd.Complete, end);
        return (found.Order(StringComparer.OrdinalIgnoreCase).ToList(), reads);
    }

    [Fact]
    public async Task Scope_FolderReadsItsOwnFiles_RecursiveAlsoSubfolders_NoJunctionsOrCloudFiles()
    {
        var fs = Tree();

        var (inFolder, _) = await Run(fs, recursive: false);
        var (everywhere, _) = await Run(fs, recursive: true);

        Assert.Equal([@"C:\r\top.docx"], inFolder);
        Assert.Equal([@"C:\r\a\b\deeper.pdf", @"C:\r\a\deep.xlsx", @"C:\r\top.docx"], everywhere);
    }

    [Fact]
    public async Task Index_CurrentHitCountsUnread_StaleHitIsLeftToTheText()
    {
        var fs = Tree().AddFile(@"C:\r\scan.pdf"); // no text of its own (the stand-in reader gives null)
        var scan = fs.GetEntry(@"C:\r\scan.pdf")!.Value;
        var other = fs.GetEntry(@"C:\r\other.pdf")!.Value;
        IReadOnlyList<IndexedFile> Index(string root, IReadOnlyList<string> terms, bool recursive, CancellationToken ct) =>
        [
            new(@"C:\r\scan.pdf", scan.LastWriteTimeUtc), // current: counts whatever the reader says
            new(@"C:\r\other.pdf", other.LastWriteTimeUtc.AddHours(-1)), // changed since indexed: its text decides (no match)
            new(@"C:\r\gone.pdf", DateTime.UtcNow), // not on the disk
            new(@"C:\r\a\deep.xlsx", DateTime.UtcNow), // in a subfolder: out of scope
        ];

        var (found, _) = await Run(fs, recursive: false, Index);

        Assert.Equal([@"C:\r\scan.pdf", @"C:\r\top.docx"], found);
    }

    [Fact]
    public async Task Cache_SecondSearchReadsNothing_ChangedFileIsReadAgain()
    {
        var fs = Tree();
        var cache = new ContentTextCache();

        var (_, reads) = await Run(fs, recursive: true, cache: cache);
        var (again, rereads) = await Run(fs, recursive: true, cache: cache, query: "議事録");
        var changed = new FakeFileSystem().AddFile(@"C:\r\top.docx", length: 2); // a new size: changed

        var (_, afterChange) = await Run(changed, recursive: false, cache: cache);

        Assert.Equal(4, reads); // top, other, deep, deeper (not the .txt, the junction or the cloud file)
        Assert.Equal([@"C:\r\other.pdf"], again);
        Assert.Equal(0, rereads);
        Assert.Equal(1, afterChange);
    }

    [Fact]
    public async Task Cancellation_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ContentSearch.RunAsync(
            Tree(), @"C:\r", true, "予算", ListingFilter.None, null, (_, _) => "予算", new ContentTextCache(), _ => { }, null, cts.Token));
    }

    [Fact]
    public void IndexQuery_ScopesAndQuotes()
    {
        string deep = ContentSearch.IndexQuery(@"C:\o'neil\", ["say \"hi\"", "予算"], recursive: true, 50);
        string flat = ContentSearch.IndexQuery(@"C:\docs", ["x"], recursive: false, 50);

        Assert.Equal(@"C:\Users\a b\x.pdf", ContentSearch.PathOfItemUrl("file:C:/Users/a b/x.pdf"));
        Assert.Null(ContentSearch.PathOfItemUrl("mapi://x"));
        Assert.StartsWith(@"SELECT TOP 50 System.ItemUrl, System.DateModified FROM SystemIndex WHERE SCOPE='file:C:\o''neil\' AND (System.FileExtension = '.docx' OR System.FileExtension = '.docm' OR", deep);
        Assert.EndsWith(" AND CONTAINS(System.Search.Contents, '\"say hi\"') AND CONTAINS(System.Search.Contents, '\"予算\"')", deep);
        Assert.Contains(@"WHERE DIRECTORY='file:C:\docs' AND", flat);
    }
}
