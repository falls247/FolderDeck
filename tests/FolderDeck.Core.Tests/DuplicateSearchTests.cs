using System.Text;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Listing;

namespace FolderDeck.Core.Tests;

public class DuplicateSearchTests
{
    /// <summary>A fake tree whose files have contents (the length of each entry is that of its text).</summary>
    private sealed class Tree
    {
        public FakeFileSystem Fs { get; } = new();

        private readonly Dictionary<string, byte[]> _data = new(StringComparer.OrdinalIgnoreCase);

        public Tree Add(string path, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            _data[path] = bytes;
            Fs.AddFile(path, bytes.Length);
            return this;
        }

        public Stream Open(string path) => _data.TryGetValue(path, out var d) ? new MemoryStream(d) : throw new FileNotFoundException(path);
    }

    private static async Task<List<List<string>>> Run(Tree tree, bool recursive, IReadOnlyCollection<string>? targets = null)
    {
        var result = await DuplicateSearch.RunAsync(tree.Fs, @"C:\r", recursive, ListingFilter.None, targets, tree.Open, null, CancellationToken.None);
        return result.Groups
            .Select(g => g.Files.Select(f => f.FullPath).Order(StringComparer.OrdinalIgnoreCase).ToList())
            .ToList();
    }

    private static Tree Sample() => new Tree()
        .Add(@"C:\r\a.txt", "hello")
        .Add(@"C:\r\b.txt", "hello") // same as a
        .Add(@"C:\r\c.txt", "world") // same size, other contents
        .Add(@"C:\r\e1.txt", string.Empty) // empty files are never duplicates
        .Add(@"C:\r\e2.txt", string.Empty)
        .Add(@"C:\r\sub\a copy.txt", "hello")
        .Add(@"C:\r\sub\x.bin", "xyz")
        .Add(@"C:\r\sub\deep\x.bin", "xyz");

    [Fact]
    public async Task SameContents_AreGrouped_SameSizeOtherContentsAndEmptyFilesAreNot()
    {
        var groups = await Run(Sample(), recursive: false);

        Assert.Equal([[@"C:\r\a.txt", @"C:\r\b.txt"]], groups);
    }

    [Fact]
    public async Task Recursive_LooksIntoTheSubfolders()
    {
        var groups = await Run(Sample(), recursive: true);

        Assert.Equal(2, groups.Count);
        Assert.Contains([@"C:\r\a.txt", @"C:\r\b.txt", @"C:\r\sub\a copy.txt"], groups);
        Assert.Contains([@"C:\r\sub\deep\x.bin", @"C:\r\sub\x.bin"], groups);
    }

    [Fact]
    public async Task Targets_KeepOnlyTheirGroups()
    {
        var groups = await Run(Sample(), recursive: true, targets: [@"C:\r\sub\x.bin"]);

        Assert.Equal([[@"C:\r\sub\deep\x.bin", @"C:\r\sub\x.bin"]], groups);
    }

    [Fact]
    public async Task LongFiles_DifferingAfterTheHead_AreNotGrouped()
    {
        string head = new('a', DuplicateSearch.HeadLength);
        var tree = new Tree()
            .Add(@"C:\r\1.dat", head + "x")
            .Add(@"C:\r\2.dat", head + "y")
            .Add(@"C:\r\3.dat", head + "x");

        Assert.Equal([[@"C:\r\1.dat", @"C:\r\3.dat"]], await Run(tree, recursive: false));
    }

    [Fact]
    public void KeeperOrder_OldestFirst_ThenTheShallowest()
    {
        var t0 = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        static FsEntry File(string path, DateTime time) => new(Path.GetFileName(path), path, false, false, 5, time, FileAttributes.Archive);

        var order = DuplicateSearch.KeeperOrder(@"C:\r",
        [
            File(@"C:\r\new.txt", t0.AddDays(1)),
            File(@"C:\r\sub\old.txt", t0),
            File(@"C:\r\old.txt", t0),
        ]).Select(f => f.FullPath);

        Assert.Equal([@"C:\r\old.txt", @"C:\r\sub\old.txt", @"C:\r\new.txt"], order);
    }
}
