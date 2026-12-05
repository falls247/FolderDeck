using System.Buffers.Binary;
using System.Text;
using FolderDeck.Core.Listing;
using FolderDeck.Core.Paths;

namespace FolderDeck.Core.Tests;

public class RecycleBinTests
{
    private static readonly DateTime Deleted = new(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);

    private static byte[] InfoV2(string original, long size)
    {
        byte[] name = Encoding.Unicode.GetBytes(original + "\0");
        byte[] data = new byte[28 + name.Length];
        BinaryPrimitives.WriteInt64LittleEndian(data, 2);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(8), size);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(16), Deleted.ToFileTimeUtc());
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(24), original.Length + 1);
        name.CopyTo(data, 28);
        return data;
    }

    private static byte[] InfoV1(string original, long size)
    {
        byte[] data = new byte[24 + 520];
        BinaryPrimitives.WriteInt64LittleEndian(data, 1);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(8), size);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(16), Deleted.ToFileTimeUtc());
        Encoding.Unicode.GetBytes(original).CopyTo(data, 24);
        return data;
    }

    [Fact]
    public void Parse_ReadsBothVersions_AndRefusesBrokenData()
    {
        Assert.Equal((1234L, Deleted, @"E:\tmp\メモ.txt"), RecycleBinIndex.Parse(InfoV2(@"E:\tmp\メモ.txt", 1234)));
        Assert.Equal((5L, Deleted, @"C:\a\b.doc"), RecycleBinIndex.Parse(InfoV1(@"C:\a\b.doc", 5)));

        byte[] cut = InfoV2(@"E:\tmp\long name.txt", 1)[..40];
        Assert.Null(RecycleBinIndex.Parse(cut));
        byte[] unknown = InfoV2(@"E:\x", 1);
        unknown[0] = 3;
        Assert.Null(RecycleBinIndex.Parse(unknown));
        Assert.Null(RecycleBinIndex.Parse(new byte[10]));
    }

    [Fact]
    public void ReadFolder_PairsInfoWithItem_AndSkipsOrphansAndBrokenFiles()
    {
        string folder = Path.Combine(Path.GetTempPath(), "fd-bin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllBytes(Path.Combine(folder, "$IAAA111.txt"), InfoV2(@"E:\tmp\a.txt", 3));
            File.WriteAllText(Path.Combine(folder, "$RAAA111.txt"), "abc");
            File.WriteAllBytes(Path.Combine(folder, "$IBBB222"), InfoV2(@"E:\tmp\フォルダ", 99));
            Directory.CreateDirectory(Path.Combine(folder, "$RBBB222"));
            File.WriteAllBytes(Path.Combine(folder, "$ICCC333.txt"), InfoV2(@"E:\tmp\gone.txt", 1)); // no $R
            File.WriteAllBytes(Path.Combine(folder, "$IDDD444.txt"), [1, 2, 3]); // broken
            File.WriteAllText(Path.Combine(folder, "$RDDD444.txt"), "x");

            var items = RecycleBinIndex.ReadFolder(folder).OrderBy(i => i.BinPath, StringComparer.Ordinal).ToList();

            Assert.Equal(2, items.Count);
            Assert.Equal(new BinInfo(@"E:\tmp\a.txt", Path.Combine(folder, "$RAAA111.txt"), Deleted, 3, false), items[0]);
            Assert.True(items[1].IsDirectory);
            Assert.Equal("フォルダ", items[1].Name);

            var entry = RecycleBinIndex.ToEntry(items[1]);
            Assert.Equal(("フォルダ", items[1].BinPath, 0L), (entry.Name, entry.FullPath, entry.Length));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void ReadFolder_MissingFolder_IsEmpty() =>
        Assert.Empty(RecycleBinIndex.ReadFolder(Path.Combine(Path.GetTempPath(), "fd-bin-missing-" + Guid.NewGuid().ToString("N"))));

    [Theory]
    [InlineData(@"C:\$Recycle.Bin\S-1-5-21-1\$RAB12.txt", @"C:\$Recycle.Bin\S-1-5-21-1\$RAB12.txt", true)]
    [InlineData(@"c:\$recycle.bin\S-1-5-21-1\$RAB12\sub\x.txt", @"c:\$recycle.bin\S-1-5-21-1\$RAB12", false)]
    [InlineData(@"\\?\D:\$Recycle.Bin\S-1\$RX\", @"D:\$Recycle.Bin\S-1\$RX", true)]
    [InlineData(@"C:\$Recycle.Bin\S-1-5-21-1", null, false)]
    [InlineData(@"C:\$Recycle.Bin\S-1-5-21-1\$IAB12.txt", null, false)]
    [InlineData(@"C:\Users\me\$RAB12.txt", null, false)]
    [InlineData(RecycleBinPaths.Root, null, false)]
    public void TopItemOf_FindsTheDeletedItem(string path, string? top, bool isTop)
    {
        Assert.Equal(top, RecycleBinPaths.TopItemOf(path));
        Assert.Equal(isTop, RecycleBinPaths.IsTopItem(path));
        Assert.Equal(isTop ? RecycleBinPaths.Root : null, RecycleBinPaths.ParentOf(path));
        Assert.Equal(top is not null || RecycleBinPaths.IsRoot(path), RecycleBinPaths.IsInBin(path));
    }
}
