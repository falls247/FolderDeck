using System.Buffers.Binary;
using FolderDeck.Core.Transfer;

namespace FolderDeck.Core.Tests;

public class ClipboardImageTests
{
    private const uint BiRgb = 0;
    private const uint BiBitfields = 3;
    private const uint BiPng = 5;

    [Fact]
    public void FileName_UsesTheTimestamp_AndNumbersTakenNames()
    {
        var now = new DateTime(2026, 11, 29, 15, 30, 12);
        Assert.Equal("クリップボードの画像 2026-11-29 153012.png", ClipboardImage.FileName(now, _ => false));

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "クリップボードの画像 2026-11-29 153012.PNG" };
        Assert.Equal("クリップボードの画像 2026-11-29 153012 (2).png", ClipboardImage.FileName(now, taken.Contains));

        taken.Add("クリップボードの画像 2026-11-29 153012 (2).png");
        Assert.Equal("クリップボードの画像 2026-11-29 153012 (3).png", ClipboardImage.FileName(now, taken.Contains));

        // The sweep of left-over temporary folders deletes only names the app made.
        string made = ClipboardImage.TempFolderName(Guid.NewGuid());
        Assert.True(ClipboardImage.IsTempFolderName(made));
        Assert.False(ClipboardImage.IsTempFolderName("clipboard-"));
        Assert.False(ClipboardImage.IsTempFolderName("clipboard-" + new string('g', 32)));
        Assert.False(ClipboardImage.IsTempFolderName(made + "0"));
        Assert.False(ClipboardImage.IsTempFolderName("Clipboard-" + made[10..]));
        Assert.False(ClipboardImage.IsTempFolderName("thumbs"));
        Assert.False(ClipboardImage.IsTempFolderName(null));
    }

    [Fact]
    public void PngLength_StopsAfterIend_AndRejectsBadData()
    {
        byte[] png = [.. Png(Chunk("IHDR", 13), Chunk("IEND", 0))];
        byte[] padded = [.. png, .. new byte[16]];
        Assert.Equal(png.Length, ClipboardImage.PngLength(padded));

        Assert.Null(ClipboardImage.PngLength([0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0])); // JPEG
        Assert.Null(ClipboardImage.PngLength(png.AsSpan(0, 8 + 8 + 5)));                         // IHDR cut short
        Assert.Null(ClipboardImage.PngLength([.. Png(Chunk("IHDR", 13))]));                      // no IEND
        Assert.Null(ClipboardImage.PngLength([.. Png(Chunk("IDAT", 2), Chunk("IEND", 0))]));     // not IHDR first
    }

    public static TheoryData<string, byte[], int?> Dibs() => new()
    {
        { "40 + bitfields masks", Dib(40, 2, 2, 32, BiBitfields, masks: 12), 52 },
        { "8 bpp, full palette", Dib(40, 2, 2, 8, BiRgb, palette: 1024), 40 + 1024 },
        { "V5, bitfields", Dib(124, 2, 2, 32, BiBitfields), 124 },
        { "width 0", Dib(40, 0, 2, 32, BiRgb), null },
        { "BI_PNG", Dib(40, 2, 2, 32, BiPng), null },
        { "core header", Dib(12, 2, 2, 24, BiRgb), null },
        { "1 byte short", Dib(40, 2, 2, 24, BiRgb, trim: 1), null },
    };

    [Theory]
    [MemberData(nameof(Dibs))]
    public void ParseDib_PixelOffset(string name, byte[] dib, int? offset)
    {
        var header = ClipboardImage.ParseDib(dib);
        Assert.True(offset == header?.PixelOffset, name);
        if (header is not { } h)
        {
            return;
        }

        byte[] file = ClipboardImage.ToBmpFile(dib, h);
        Assert.Equal((byte)'B', file[0]);
        Assert.Equal((byte)'M', file[1]);
        Assert.Equal((uint)(14 + dib.Length), BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(2)));
        Assert.Equal((uint)(14 + h.PixelOffset), BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(10)));
        Assert.Equal(dib, file[14..]);
    }

    [Theory]
    [InlineData(40, 0x00u, false)] // the fourth byte left 0, no alpha declared: opaque
    [InlineData(124, 0x80u, true)] // V5 with an alpha mask: kept
    public void TryToBgra32_FlipsBottomUp_AndChoosesAlpha(int headerSize, uint alpha, bool expectAlpha)
    {
        // 2 x 2, bottom-up: the first row in the block is the bottom one.
        byte[] dib = Dib(headerSize, 2, 2, 32, headerSize == 40 ? BiRgb : BiBitfields);
        int at = headerSize;
        for (int i = 0; i < 4; i++)
        {
            dib[at + (i * 4)] = (byte)(i + 1);  // blue: 1, 2 bottom row; 3, 4 top row
            dib[at + (i * 4) + 3] = (byte)alpha;
        }

        var header = ClipboardImage.ParseDib(dib)!.Value;
        Assert.True(ClipboardImage.TryToBgra32(dib, header, out byte[] pixels, out bool hasAlpha));
        Assert.Equal(expectAlpha, hasAlpha);
        Assert.Equal(new byte[] { 3, 4, 1, 2 }, new[] { pixels[0], pixels[4], pixels[8], pixels[12] });
        Assert.All(new[] { pixels[3], pixels[7], pixels[11], pixels[15] }, a => Assert.Equal(expectAlpha ? (byte)alpha : (byte)0xFF, a));

        // Other depths go to the decoder.
        byte[] rgb24 = Dib(40, 2, 2, 24, BiRgb);
        Assert.False(ClipboardImage.TryToBgra32(rgb24, ClipboardImage.ParseDib(rgb24)!.Value, out _, out _));
    }

    private static IEnumerable<byte> Png(params byte[][] chunks) =>
        new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }.Concat(chunks.SelectMany(c => c));

    /// <summary>A chunk with <paramref name="length"/> zero bytes of data and a fake CRC.</summary>
    private static byte[] Chunk(string type, int length)
    {
        var chunk = new byte[12 + length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)length);
        for (int i = 0; i < 4; i++)
        {
            chunk[4 + i] = (byte)type[i];
        }

        return chunk;
    }

    /// <summary>
    /// A DIB block: the header (the usual masks in a header of 52 bytes or more, and alpha FF000000
    /// in one of 56 or more), <paramref name="masks"/> bytes of masks after a 40-byte header, the
    /// palette and the pixels, less <paramref name="trim"/> bytes.
    /// </summary>
    private static byte[] Dib(int headerSize, int width, int height, int bitCount, uint compression, int masks = 0, int palette = 0, int trim = 0)
    {
        long stride = ((((long)width * bitCount) + 31) / 32) * 4;
        int size = Math.Max(headerSize, 40) + masks + palette + (int)(stride * Math.Abs(height)) - trim;
        var dib = new byte[size];
        BinaryPrimitives.WriteInt32LittleEndian(dib, headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), height);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14), (ushort)bitCount);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16), compression);
        if (headerSize >= 52 || masks > 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(40), 0x00FF0000);
            BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(44), 0x0000FF00);
            BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(48), 0x000000FF);
        }

        if (headerSize >= 56)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(52), 0xFF000000);
        }

        return dib;
    }
}
