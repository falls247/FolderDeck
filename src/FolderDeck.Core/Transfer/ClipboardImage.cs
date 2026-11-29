using System.Buffers.Binary;
using System.Globalization;

namespace FolderDeck.Core.Transfer;

/// <summary>
/// The parts of a DIB (a <c>BITMAPINFOHEADER</c> or one of its larger versions, as CF_DIB / CF_DIBV5
/// hold it) that its conversion needs. <see cref="Height"/> is the row count (always positive);
/// <see cref="TopDown"/> says the first row is the top one. <see cref="PixelOffset"/> is where the
/// pixels start, counted from the start of the header.
/// </summary>
public readonly record struct DibHeader(
    int HeaderSize,
    int Width,
    int Height,
    bool TopDown,
    int BitCount,
    uint Compression,
    int PaletteBytes,
    int MaskBytes,
    int PixelOffset,
    uint RedMask,
    uint GreenMask,
    uint BlueMask,
    uint AlphaMask)
{
    /// <summary>Bytes per row of uncompressed pixels (rows are padded to 4 bytes).</summary>
    public long Stride => (((long)Width * BitCount) + 31) / 32 * 4;
}

/// <summary>
/// The clipboard image saved as a PNG file (the blank area's 「クリップボードの画像を保存」, Ctrl + S):
/// its file name, the checks of the clipboard's PNG and DIB blocks, and the conversion of a DIB
/// into a BMP file or 32-bit pixels. Pure: no I/O (the clipboard and the encoder are in the App
/// project). Never throws on foreign data: a block it cannot read is null / false.
/// </summary>
public static class ClipboardImage
{
    public const string Stem = "クリップボードの画像";

    public const string Extension = ".png";

    /// <summary>A larger clipboard block is not read (one 8K 32bpp DIB is about 133 MB).</summary>
    public const long MaxBytes = 256L * 1024 * 1024;

    /// <summary>The start of the name of the app's temporary folder for one save (then 32 hex digits).</summary>
    public const string TempFolderPrefix = "clipboard-";

    private const uint BiRgb = 0;
    private const uint BiRle8 = 1;
    private const uint BiRle4 = 2;
    private const uint BiBitfields = 3;
    private const uint BiAlphaBitfields = 6;

    private const int FileHeaderSize = 14; // BITMAPFILEHEADER

    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// 「クリップボードの画像 2026-11-29 153012.png」 for <paramref name="now"/> (local time), or with
    /// 「 (2)」, 「 (3)」… while <paramref name="isTaken"/> says the name is in use.
    /// </summary>
    public static string FileName(DateTime now, Func<string, bool> isTaken)
    {
        ArgumentNullException.ThrowIfNull(isTaken);
        string stem = $"{Stem} {now.ToString("yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture)}";
        string name = stem + Extension;

        // Bounded: past it the copy's own rename-on-collision still keeps both.
        for (int n = 2; n <= 1000 && isTaken(name); n++)
        {
            name = $"{stem} ({n}){Extension}";
        }

        return name;
    }

    /// <summary>The name of the temporary folder of one save: 「clipboard-」 and the id in 32 hex digits.</summary>
    public static string TempFolderName(Guid id) => TempFolderPrefix + id.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>
    /// True for a name <see cref="TempFolderName"/> makes: the sweep of left-over temporary folders
    /// deletes only these (nothing else the app did not make).
    /// </summary>
    public static bool IsTempFolderName(string? name)
    {
        if (name is null || name.Length != TempFolderPrefix.Length + 32 || !name.StartsWith(TempFolderPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        for (int i = TempFolderPrefix.Length; i < name.Length; i++)
        {
            if (!char.IsAsciiHexDigit(name[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The length of the PNG file in <paramref name="data"/>, up to the end of its IEND chunk (a
    /// clipboard block may be rounded up past what its owner wrote), or null: no PNG signature, the
    /// first chunk is not IHDR, a chunk runs past the end, or there is no IEND. The CRCs are not checked.
    /// </summary>
    public static int? PngLength(ReadOnlySpan<byte> data)
    {
        if (data.Length < PngSignature.Length || !data[..PngSignature.Length].SequenceEqual(PngSignature))
        {
            return null;
        }

        long pos = PngSignature.Length;
        bool first = true;
        while (pos + 12 <= data.Length)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(data[(int)pos..]);
            long end = pos + 12 + length;
            if (length > int.MaxValue || end > data.Length)
            {
                return null;
            }

            ReadOnlySpan<byte> type = data.Slice((int)pos + 4, 4);
            if (first && !type.SequenceEqual("IHDR"u8))
            {
                return null;
            }

            if (type.SequenceEqual("IEND"u8))
            {
                return (int)end;
            }

            first = false;
            pos = end;
        }

        return null;
    }

    /// <summary>
    /// The header of the DIB in <paramref name="dib"/>, or null when it is not one this app saves:
    /// a header of 40, 52, 56, 108 or 124 bytes (not the 12-byte core header), one plane, a width
    /// and height, 1 / 4 / 8 / 16 / 24 / 32 bits, uncompressed, RLE or bitfields (not JPEG or PNG),
    /// at most <see cref="MaxBytes"/> as 32-bit pixels, and the whole of the uncompressed pixels in the block.
    /// </summary>
    public static DibHeader? ParseDib(ReadOnlySpan<byte> dib)
    {
        if (dib.Length < 40)
        {
            return null;
        }

        int headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib);
        if (headerSize is not (40 or 52 or 56 or 108 or 124) || dib.Length < headerSize)
        {
            return null;
        }

        int width = BinaryPrimitives.ReadInt32LittleEndian(dib[4..]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(dib[8..]);
        ushort planes = BinaryPrimitives.ReadUInt16LittleEndian(dib[12..]);
        ushort bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib[14..]);
        uint compression = BinaryPrimitives.ReadUInt32LittleEndian(dib[16..]);
        uint colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib[32..]);
        if (width <= 0 || height is 0 or int.MinValue || planes != 1 || bitCount is not (1 or 4 or 8 or 16 or 24 or 32))
        {
            return null;
        }

        bool bitfields = compression is BiBitfields or BiAlphaBitfields;
        bool valid = compression switch
        {
            BiRgb => true,
            BiRle8 => bitCount == 8,
            BiRle4 => bitCount == 4,
            BiBitfields or BiAlphaBitfields => bitCount is 16 or 32,
            _ => false, // BI_JPEG, BI_PNG, CMYK
        };
        int rows = Math.Abs(height);
        if (!valid || (long)width * rows * 4 > MaxBytes)
        {
            return null;
        }

        long palette = colorsUsed > 0 ? colorsUsed * 4L : bitCount <= 8 ? (1L << bitCount) * 4 : 0;
        long stride = (((long)width * bitCount) + 31) / 32 * 4;
        long pixels = compression is BiRle8 or BiRle4 ? 1 : stride * rows;

        // A 40-byte header with bitfields has its masks after it. Windows' own CF_DIB made from a
        // CF_DIBV5 sometimes leaves them out: a block too short for them is read without.
        int maskBytes = headerSize == 40 && bitfields ? (compression == BiAlphaBitfields ? 16 : 12) : 0;
        if (maskBytes > 0 && headerSize + maskBytes + palette + pixels > dib.Length && headerSize + palette + pixels <= dib.Length)
        {
            maskBytes = 0;
        }

        long offset = headerSize + maskBytes + palette;
        if (offset + pixels > dib.Length)
        {
            return null;
        }

        // The masks are at the same place in every version: after a 40-byte header, or in the larger ones.
        uint red, green, blue, alpha;
        bool masksThere = bitfields && (headerSize > 40 || maskBytes > 0);
        if (masksThere)
        {
            red = BinaryPrimitives.ReadUInt32LittleEndian(dib[40..]);
            green = BinaryPrimitives.ReadUInt32LittleEndian(dib[44..]);
            blue = BinaryPrimitives.ReadUInt32LittleEndian(dib[48..]);
        }
        else if (bitCount == 16)
        {
            (red, green, blue) = (0x7C00u, 0x03E0u, 0x001Fu); // 5-5-5, what BI_RGB means at 16 bits
        }
        else
        {
            (red, green, blue) = (0x00FF0000u, 0x0000FF00u, 0x000000FFu);
        }

        alpha = headerSize >= 56 || maskBytes == 16 ? BinaryPrimitives.ReadUInt32LittleEndian(dib[52..]) : 0;
        return new DibHeader(headerSize, width, rows, height < 0, bitCount, compression, (int)palette, maskBytes, (int)offset, red, green, blue, alpha);
    }

    /// <summary>
    /// The DIB as a .bmp file (a <c>BITMAPFILEHEADER</c> in front), for a decoder. A 40-byte header
    /// whose masks were left out is marked uncompressed, so the decoder does not read pixels as masks.
    /// </summary>
    public static byte[] ToBmpFile(ReadOnlySpan<byte> dib, DibHeader header)
    {
        var file = new byte[FileHeaderSize + dib.Length];
        file[0] = (byte)'B';
        file[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(2), (uint)file.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(10), (uint)(FileHeaderSize + header.PixelOffset));
        dib.CopyTo(file.AsSpan(FileHeaderSize));
        if (header.HeaderSize == 40 && header.MaskBytes == 0 && header.Compression is BiBitfields or BiAlphaBitfields)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(FileHeaderSize + 16), BiRgb);
        }

        return file;
    }

    /// <summary>
    /// The pixels of a 32-bit DIB (uncompressed, or bitfields in the usual B-G-R order) as BGRA rows
    /// from the top, <c>Width * 4</c> bytes each. The alpha is used only when the header declares it
    /// (mask FF000000) and some pixel has one; otherwise every pixel is opaque and
    /// <paramref name="hasAlpha"/> is false (most programs leave the fourth byte 0). False for any
    /// other DIB (the decoder reads those).
    /// </summary>
    public static bool TryToBgra32(ReadOnlySpan<byte> dib, DibHeader header, out byte[] pixels, out bool hasAlpha)
    {
        pixels = [];
        hasAlpha = false;
        bool usualMasks = header.RedMask == 0x00FF0000 && header.GreenMask == 0x0000FF00 && header.BlueMask == 0x000000FF;
        if (header.BitCount != 32 || header.Compression is not (BiRgb or BiBitfields or BiAlphaBitfields) || !usualMasks)
        {
            return false;
        }

        int rowBytes = header.Width * 4;
        if (header.PixelOffset + ((long)rowBytes * header.Height) > dib.Length)
        {
            return false;
        }

        var result = new byte[rowBytes * header.Height];
        for (int y = 0; y < header.Height; y++)
        {
            int source = header.PixelOffset + ((header.TopDown ? y : header.Height - 1 - y) * rowBytes);
            dib.Slice(source, rowBytes).CopyTo(result.AsSpan(y * rowBytes, rowBytes));
        }

        bool declared = header.AlphaMask == 0xFF000000;
        bool any = false;
        for (int i = 3; declared && i < result.Length; i += 4)
        {
            if (result[i] != 0)
            {
                any = true;
                break;
            }
        }

        if (!any)
        {
            for (int i = 3; i < result.Length; i += 4)
            {
                result[i] = 0xFF;
            }
        }

        pixels = result;
        hasAlpha = any;
        return true;
    }
}
