using System.IO.Compression;
using System.Text;
using FolderDeck.Core.Listing;

namespace FolderDeck.Core.Tests;

/// <summary>The zip archive as a list in the cascade (<see cref="ArchiveListing"/>) and its entries taken out for preview / opening (<see cref="ArchiveExtractor"/>).</summary>
public sealed class ArchiveListingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fd-zip-" + Guid.NewGuid().ToString("N"));

    public ArchiveListingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal); // extracted files are read-only
            }

            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Lists_the_direct_children_with_folders_implied_by_entry_paths()
    {
        string path = MakeZip("a.zip", ("docs/sub/notes.txt", "notes"), ("top.txt", "hello"), ("empty/", null));

        var tree = ArchiveListing.Read(path);
        Assert.NotNull(tree);
        var root = tree.List(string.Empty);

        Assert.True(root.IsOk);
        Assert.Equal(["docs", "empty", "top.txt"], root.Entries.Select(e => e.Name));
        Assert.Equal([true, true, false], root.Entries.Select(e => e.IsDirectory));
        Assert.Equal(5, root.Entries[2].Length);
        Assert.Equal(path + "\\top.txt", root.Entries[2].FullPath);
        Assert.Equal(["sub"], tree.List("docs").Entries.Select(e => e.Name)); // no "docs/" entry in the zip
        Assert.Equal(["notes.txt"], tree.List("docs/sub").Entries.Select(e => e.Name));
        Assert.Equal(2, tree.FileCount);
        Assert.False(tree.List("missing").IsOk);
    }

    [Fact]
    public void Leaves_out_unsafe_names_and_stops_at_the_entry_cap()
    {
        string path = MakeZip("bad.zip", ("../evil.txt", "x"), ("C:/x.txt", "x"), ("a/../b.txt", "x"), ("/root.txt", "x"), ("CON.txt", "x"), ("ok.txt", "x"));

        var tree = ArchiveListing.Read(path);
        Assert.NotNull(tree);
        Assert.Equal(["ok.txt"], tree.List(string.Empty).Entries.Select(e => e.Name));
        Assert.False(tree.Truncated);

        var capped = ArchiveListing.Read(path, maxEntries: 2);
        Assert.True(capped?.Truncated);
        Assert.Null(ArchiveListing.Read(Save("fake.zip", [1, 2, 3, 4])));
    }

    [Fact]
    public void Extracts_into_its_own_folder_reuses_it_and_refuses_what_is_too_large()
    {
        string path = MakeZip("x.zip", ("sub/a.txt", "hello"), ("big.bin", new string('z', 4096)));
        string temp = Path.Combine(_dir, "temp");

        var first = ArchiveExtractor.Extract(new ArchiveEntryRef(path, "sub/a.txt"), temp, ArchiveExtractor.PreviewLimit);
        Assert.True(first.Ok, first.ErrorText);
        Assert.Equal("hello", File.ReadAllText(first.Path!));
        Assert.True(File.GetAttributes(first.Path!).HasFlag(FileAttributes.ReadOnly));
        string folder = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(first.Path!)))!;
        Assert.True(ArchiveExtractor.IsTempFolderName(folder));

        var again = ArchiveExtractor.Extract(new ArchiveEntryRef(path, "sub/a.txt"), temp, ArchiveExtractor.PreviewLimit);
        Assert.Equal(first.Path, again.Path); // same version of the archive: the same file, not written again

        Assert.Equal(ArchiveExtractError.TooLarge, ArchiveExtractor.Extract(new ArchiveEntryRef(path, "big.bin"), temp, 1024).Error);
        Assert.Equal(ArchiveExtractError.Unsafe, ArchiveExtractor.Extract(new ArchiveEntryRef(path, "../a.txt"), temp, 1024).Error);
        Assert.Equal(ArchiveExtractError.NotFound, ArchiveExtractor.Extract(new ArchiveEntryRef(path, "none.txt"), temp, 1024).Error);
        Assert.Empty(Directory.EnumerateFiles(temp, "*.part", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("zip-0123456789ABCDEF", true)]
    [InlineData("zip-0123456789abcdef", true)]
    [InlineData("zip-0123456789ABCDE", false)]
    [InlineData("zip-0123456789ABCDEG", false)]
    [InlineData("clipboard-0123456789ABCDEF", false)]
    [InlineData(null, false)]
    public void Only_its_own_temporary_folder_names_are_swept(string? name, bool expected) =>
        Assert.Equal(expected, ArchiveExtractor.IsTempFolderName(name));

    private string MakeZip(string name, params (string Entry, string? Text)[] entries)
    {
        string path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entry, text) in entries)
        {
            var created = zip.CreateEntry(entry);
            if (text is not null)
            {
                using var stream = created.Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
        }

        return path;
    }

    private string Save(string name, byte[] bytes)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }
}
