using System.Text;

namespace FolderDeck.Core.Listing;

/// <summary>The first lines of a text file (see <see cref="TextPreview.Read"/>).</summary>
/// <param name="Lines">Lines as shown: tabs expanded, other control characters removed, long lines cut with "…".</param>
/// <param name="Truncated">The file goes on past the excerpt.</param>
/// <param name="EncodingName">How the bytes were decoded: UTF-8, UTF-16 LE / BE or Shift_JIS.</param>
/// <param name="LineCount">
/// Lines in the bytes read (CR, LF and CR LF each end one, as <see cref="Lines"/> splits them): all the
/// lines of the file when <paramref name="LineCountComplete"/>, else at least that many (the file goes on).
/// </param>
/// <param name="LineCountComplete">The whole file was read: <paramref name="LineCount"/> is exact.</param>
public sealed record TextExcerpt(IReadOnlyList<string> Lines, bool Truncated, string EncodingName, int LineCount = 0, bool LineCountComplete = false)
{
    public bool IsEmpty => Lines.Count == 0;

    /// <summary>The line count for the preview: "N 行", or "N 行以上" when the file goes on past the bytes read.</summary>
    public string LineCountText => LineCountComplete ? $"{LineCount:N0} 行" : $"{LineCount:N0} 行以上";

    /// <summary>
    /// Where the file goes on after <see cref="Lines"/>, for <see cref="TextPreview.ReadFrom"/>; null when
    /// they are the whole file.
    /// </summary>
    public TextPosition? Continuation { get; init; }

    /// <summary>
    /// The last of <see cref="Lines"/> is only the start of its line (the bytes read stop inside it):
    /// <see cref="Continuation"/> is that line's start, and the first line read from there replaces it.
    /// </summary>
    public bool LastLineContinues { get; init; }

    /// <summary>
    /// What a file card draws in its thumbnail area: up to <paramref name="maxLines"/> lines from the first
    /// one with something on it (blank lines before it are skipped, those at the end dropped), joined by
    /// line feeds. Null when the excerpt has nothing but blank lines: the card keeps its icon.
    /// </summary>
    public string? CardText(int maxLines)
    {
        var shown = Lines.SkipWhile(string.IsNullOrWhiteSpace).Take(Math.Max(0, maxLines)).ToList();
        while (shown.Count > 0 && string.IsNullOrWhiteSpace(shown[^1]))
        {
            shown.RemoveAt(shown.Count - 1);
        }

        return shown.Count == 0 ? null : string.Join("\n", shown);
    }
}

/// <summary>How the bytes of a text file are decoded (<see cref="TextPosition.Coding"/>).</summary>
public enum TextCoding
{
    /// <summary>
    /// Every byte so far was ASCII (shown as UTF-8): each later chunk is judged again, UTF-8 when its
    /// bytes are valid UTF-8, else Shift_JIS, and stays so from then on.
    /// </summary>
    AsciiSoFar,

    Utf8,

    Utf16Le,

    Utf16Be,

    ShiftJis,
}

/// <summary>
/// Where <see cref="TextPreview.ReadFrom"/> goes on: an offset from the start of the file (after
/// the BOM: offsets count it), at the start of a line, in the file's <paramref name="Coding"/>.
/// </summary>
/// <param name="SkipToBreak">
/// The offset is inside a line whose start was already shown (a line longer than a chunk): its rest
/// is skipped up to and past its line break without being decoded.
/// </param>
public readonly record struct TextPosition(long Offset, TextCoding Coding, bool SkipToBreak = false);

/// <summary>Lines read by <see cref="TextPreview.ReadFrom"/>, cleaned as <see cref="TextExcerpt.Lines"/>.</summary>
/// <param name="Next">Where to go on; null at the end of the file.</param>
/// <param name="BytesRead">Bytes of the file this chunk took (skipped ones included).</param>
public sealed record TextChunk(IReadOnlyList<string> Lines, TextPosition? Next, long BytesRead);

/// <summary>A whole text file (up to a size; see <see cref="TextPreview.ReadDocument"/>), for a rendered preview (Markdown).</summary>
/// <param name="Text">The decoded text as it is (line breaks, tabs and all), without a BOM.</param>
/// <param name="Truncated">The file goes on past the bytes read.</param>
/// <param name="LineCount">Lines in <paramref name="Text"/> (as <see cref="TextExcerpt.LineCount"/> counts them).</param>
public sealed record TextDocument(string Text, bool Truncated, string EncodingName, int LineCount)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(Text);
}

/// <summary>
/// Reads the start of a plain-text file for the hover preview. Only the first bytes are read;
/// the encoding is the BOM's (UTF-8 / UTF-16), else UTF-8 when the bytes are valid UTF-8, else
/// Shift_JIS (code page 932). Binary content gives null, and so does a cloud-only file
/// (<see cref="FileContent.IsCloudOnly(string)"/>), which is not opened so as not to download it.
/// <see cref="ReadFrom"/> then reads on, chunk by chunk, from the excerpt's
/// <see cref="TextExcerpt.Continuation"/> in the same encoding. Never throws.
/// </summary>
public static class TextPreview
{
    /// <summary>Lines longer than this are cut and end with "…" (the preview scrolls long lines sideways up to here).</summary>
    public const int MaxLineChars = 1000;

    private const int TabWidth = 4;

    /// <summary>
    /// A chunk with no line break is read on to this many bytes before its line is cut: at most 4
    /// bytes a character, so the cut line always reaches the "…" of <see cref="MaxLineChars"/> and
    /// looks as the whole line would.
    /// </summary>
    private const int LongLineBytes = (MaxLineChars * 4) + 4;

    private const byte Lf = 0x0A;

    private const byte Cr = 0x0D;

    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private static readonly byte[] Utf16LeBom = [0xFF, 0xFE];

    private static readonly byte[] Utf16BeBom = [0xFE, 0xFF];

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly Lazy<Encoding> ShiftJis = new(() =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(932);
    });

    /// <summary>
    /// At most <paramref name="maxLines"/> lines from the first <paramref name="maxBytes"/> bytes of the
    /// file, or null when it is missing, unreadable or binary.
    /// </summary>
    public static TextExcerpt? Read(string path, int maxLines = 60, int maxBytes = 64 * 1024, CancellationToken cancellationToken = default)
    {
        if (FileContent.IsCloudOnly(path))
        {
            return null;
        }

        try
        {
            maxBytes = Math.Clamp(maxBytes, 16, Array.MaxLength - 1); // + 1 below must not overflow
            byte[] buffer = new byte[maxBytes + 1]; // one more byte tells whether the file goes on
            int count = 0;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan))
            {
                int read;
                while (count < buffer.Length && (read = stream.Read(buffer, count, buffer.Length - count)) > 0)
                {
                    count += read;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            bool cut = count > maxBytes;
            var bytes = new ReadOnlySpan<byte>(buffer, 0, Math.Min(count, maxBytes));
            if (Decode(bytes, cut) is not { } decoded)
            {
                return null;
            }

            var (lines, more) = SplitLines(decoded.Text, Math.Max(1, maxLines));
            var excerpt = new TextExcerpt(lines, cut || more, decoded.EncodingName, CountLines(decoded.Text), LineCountComplete: !cut);
            if (!cut && !more)
            {
                return excerpt;
            }

            var (continuation, lastLineContinues) = ContinuationOf(bytes[decoded.BodyStart..], decoded.Coding, decoded.BodyStart, lines.Count, cut);
            return excerpt with { Continuation = continuation, LastLineContinues = lastLineContinues };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or OperationCanceledException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// The first <paramref name="maxBytes"/> bytes of the file decoded as a whole (as <see cref="Read"/> judges
    /// the encoding), or null when it is cloud-only (not opened), missing, unreadable or binary. Never throws.
    /// </summary>
    public static TextDocument? ReadDocument(string path, int maxBytes = 1024 * 1024, CancellationToken cancellationToken = default)
    {
        if (FileContent.IsCloudOnly(path))
        {
            return null;
        }

        try
        {
            maxBytes = Math.Clamp(maxBytes, 16, Array.MaxLength - 1);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            byte[] buffer = new byte[(int)Math.Min(maxBytes + 1L, Math.Max(16, stream.Length + 1))];
            int count = 0;
            int read;
            while (count < buffer.Length && (read = stream.Read(buffer, count, buffer.Length - count)) > 0)
            {
                count += read;
            }

            cancellationToken.ThrowIfCancellationRequested();
            bool cut = count > maxBytes;
            return Decode(new ReadOnlySpan<byte>(buffer, 0, Math.Min(count, maxBytes)), cut) is { } decoded
                ? new TextDocument(decoded.Text, cut, decoded.EncodingName, CountLines(decoded.Text))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or OperationCanceledException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// The lines that follow <paramref name="from"/> in at most about <paramref name="maxBytes"/> bytes
    /// (a chunk), for reading a preview on past its excerpt. The chunk ends after its last line break,
    /// so the next one starts at a line; at the end of the file it takes the rest. A line longer than
    /// the chunk is cut as <see cref="TextExcerpt.Lines"/> cuts it, and its rest is skipped next time.
    /// The coding is <paramref name="from"/>'s (decoded leniently; <see cref="TextCoding.AsciiSoFar"/> is
    /// judged again on each chunk). Null when the file is cloud-only (not opened), cannot be read, or
    /// is shorter than the offset (it shrank or was replaced). Never throws.
    /// </summary>
    public static TextChunk? ReadFrom(string path, TextPosition from, int maxBytes = 128 * 1024, CancellationToken cancellationToken = default)
    {
        if (FileContent.IsCloudOnly(path))
        {
            return null;
        }

        try
        {
            maxBytes = Math.Clamp(maxBytes, 16, Array.MaxLength);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            long length = stream.Length;
            if (from.Offset < 0 || from.Offset > length)
            {
                return null;
            }

            var coding = from.Coding;
            int unit = UnitOf(coding);
            long offset = from.Offset == 0 ? BomLength(stream, coding) : from.Offset;
            long skipped = 0;
            if (from.SkipToBreak)
            {
                var (after, scanned, atEnd) = SkipLine(stream, offset, coding, maxBytes, cancellationToken);
                if (after is not { } next)
                {
                    // no break yet: the rest of the file, or more of the line to skip next time
                    return new TextChunk([], atEnd ? null : new TextPosition(offset + scanned, coding, SkipToBreak: true), scanned);
                }

                skipped = next - offset;
                offset = next;
            }

            for (int size = maxBytes; ; size = LongLineBytes)
            {
                byte[] buffer = new byte[size];
                int count = Fill(stream, offset, buffer, size);
                cancellationToken.ThrowIfCancellationRequested();
                var bytes = new ReadOnlySpan<byte>(buffer, 0, count);
                if (count < size || offset + count >= length)
                {
                    // the end of the file: the last line counts without a break
                    var last = Resolve(coding, bytes, cut: false);
                    return new TextChunk(SplitLines(Lenient(last).GetString(bytes), int.MaxValue).Lines, null, skipped + count);
                }

                int end = LastBreakEnd(bytes, coding);
                if (end > 0)
                {
                    var body = bytes[..end];
                    var resolved = Resolve(coding, body, cut: false);
                    return new TextChunk(SplitLines(Lenient(resolved).GetString(body), int.MaxValue).Lines, new TextPosition(offset + end, resolved), skipped + end);
                }

                if (size >= LongLineBytes)
                {
                    // A line longer than the chunk: its start, cut with "…", and the rest skipped next time.
                    // A CR at the end may be the start of a CR LF: it is left for the skip to find.
                    int keep = count - (count % unit);
                    if (keep >= unit && IsUnit(bytes, keep - unit, coding, Cr))
                    {
                        keep -= unit;
                    }

                    var resolvedLong = Resolve(coding, bytes[..keep], cut: true);
                    keep = Boundary(bytes[..keep], resolvedLong);
                    string line = Clean(Lenient(resolvedLong).GetString(bytes[..keep]));
                    return new TextChunk([line], new TextPosition(offset + keep, resolvedLong, SkipToBreak: true), skipped + keep);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or OperationCanceledException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// Where the file goes on after the <paramref name="shown"/> lines of an excerpt read from
    /// <paramref name="body"/> (the bytes read after the BOM, which is <paramref name="bodyStart"/> long):
    /// after the last shown line's break, or at that line's start when it has none in the bytes (it
    /// goes on past them) or its break is a CR that ends them (the LF of a CR LF may follow).
    /// </summary>
    private static (TextPosition Position, bool LastLineContinues) ContinuationOf(ReadOnlySpan<byte> body, TextCoding coding, int bodyStart, int shown, bool cut)
    {
        int unit = UnitOf(coding);
        int aligned = body.Length - (body.Length % unit);
        int after = shown == 0 ? 0 : OffsetAfterBreaks(body, coding, shown);
        bool partial = shown > 0 && (after < 0 || (cut && after == aligned && IsUnit(body, after - unit, coding, Cr)));
        if (partial)
        {
            after = shown == 1 ? 0 : OffsetAfterBreaks(body, coding, shown - 1);
        }

        return (new TextPosition(bodyStart + after, coding), partial);
    }

    /// <summary>
    /// The index in <paramref name="body"/> just after its <paramref name="breaks"/>-th line break,
    /// counted as <see cref="SplitLines"/> counts them in the decoded text (CR LF is one), or -1.
    /// Bytes, not text: 0x0A and 0x0D are never part of a multi-byte character in UTF-8 or Shift_JIS,
    /// and UTF-16 is read in whole units.
    /// </summary>
    private static int OffsetAfterBreaks(ReadOnlySpan<byte> body, TextCoding coding, int breaks)
    {
        int unit = UnitOf(coding);
        int end = body.Length - (body.Length % unit);
        int count = 0;
        for (int i = 0; i < end; i += unit)
        {
            bool lf = IsUnit(body, i, coding, Lf);
            if (!lf && !IsUnit(body, i, coding, Cr))
            {
                continue;
            }

            int next = i + unit;
            if (!lf && next < end && IsUnit(body, next, coding, Lf))
            {
                next += unit; // CR LF
            }

            if (++count == breaks)
            {
                return next;
            }

            i = next - unit;
        }

        return -1;
    }

    /// <summary>
    /// The index just after the last line break of a chunk that does not end the file, or -1: a CR
    /// in the last unit does not count (an LF may follow it in the next chunk).
    /// </summary>
    private static int LastBreakEnd(ReadOnlySpan<byte> bytes, TextCoding coding)
    {
        int unit = UnitOf(coding);
        int end = bytes.Length - (bytes.Length % unit);
        for (int i = end - unit; i >= 0; i -= unit)
        {
            if (IsUnit(bytes, i, coding, Lf) || (IsUnit(bytes, i, coding, Cr) && i + unit < end))
            {
                return i + unit;
            }
        }

        return -1;
    }

    /// <summary>
    /// Skips the rest of a line from <paramref name="offset"/>, reading at most about <paramref name="budget"/>
    /// bytes: the offset just after its break (a CR LF counts whole), or null with the bytes scanned and
    /// whether the file ended.
    /// </summary>
    private static (long? After, long Scanned, bool AtEnd) SkipLine(FileStream stream, long offset, TextCoding coding, int budget, CancellationToken cancellationToken)
    {
        int unit = UnitOf(coding);
        byte[] block = new byte[Math.Min(budget, 64 * 1024) & ~1];
        long pos = offset;
        while (pos - offset < budget)
        {
            int count = Fill(stream, pos, block, block.Length);
            cancellationToken.ThrowIfCancellationRequested();
            int end = count - (count % unit);
            for (int i = 0; i < end; i += unit)
            {
                bool lf = IsUnit(block, i, coding, Lf);
                if (!lf && !IsUnit(block, i, coding, Cr))
                {
                    continue;
                }

                long after = pos + i + unit;
                byte[] next = new byte[unit];
                if (!lf && Fill(stream, after, next, unit) == unit && IsUnit(next, 0, coding, Lf))
                {
                    after += unit; // CR LF
                }

                return (after, after - offset, false);
            }

            if (count < block.Length)
            {
                return (null, pos + count - offset, true);
            }

            pos += count;
        }

        return (null, pos - offset, false);
    }

    /// <summary>Reads up to <paramref name="count"/> bytes at <paramref name="offset"/>; fewer only at the end of the file.</summary>
    private static int Fill(FileStream stream, long offset, byte[] buffer, int count)
    {
        stream.Position = offset;
        int total = 0;
        int read;
        while (total < count && (read = stream.Read(buffer, total, count - total)) > 0)
        {
            total += read;
        }

        return total;
    }

    /// <summary>Length of the BOM of <paramref name="coding"/> at the start of the file (0 when there is none).</summary>
    private static int BomLength(FileStream stream, TextCoding coding)
    {
        byte[] head = new byte[3];
        var start = new ReadOnlySpan<byte>(head, 0, Fill(stream, 0, head, head.Length));
        return coding switch
        {
            TextCoding.Utf8 or TextCoding.AsciiSoFar when start.StartsWith(Utf8Bom) => 3,
            TextCoding.Utf16Le when start.StartsWith(Utf16LeBom) => 2,
            TextCoding.Utf16Be when start.StartsWith(Utf16BeBom) => 2,
            _ => 0,
        };
    }

    /// <summary>
    /// The coding for <paramref name="bytes"/>: <paramref name="coding"/> itself, except that
    /// <see cref="TextCoding.AsciiSoFar"/> becomes UTF-8 or Shift_JIS at the first bytes that are not ASCII.
    /// </summary>
    private static TextCoding Resolve(TextCoding coding, ReadOnlySpan<byte> bytes, bool cut)
    {
        if (coding != TextCoding.AsciiSoFar || Ascii.IsValid(bytes))
        {
            return coding;
        }

        try
        {
            StrictUtf8.GetCharCount(bytes[..(cut ? Utf8Boundary(bytes) : bytes.Length)]);
            return TextCoding.Utf8;
        }
        catch (DecoderFallbackException)
        {
            return TextCoding.ShiftJis;
        }
    }

    /// <summary>Length of <paramref name="bytes"/> without a trailing, incomplete character of <paramref name="coding"/>.</summary>
    private static int Boundary(ReadOnlySpan<byte> bytes, TextCoding coding) => coding switch
    {
        TextCoding.ShiftJis => ShiftJisBoundary(bytes),
        TextCoding.Utf16Le => Utf16Boundary(bytes, bigEndian: false),
        TextCoding.Utf16Be => Utf16Boundary(bytes, bigEndian: true),
        _ => Utf8Boundary(bytes),
    };

    /// <summary>The decoder of a chunk: never throws (invalid bytes become U+FFFD).</summary>
    private static Encoding Lenient(TextCoding coding) => coding switch
    {
        TextCoding.Utf16Le => Encoding.Unicode,
        TextCoding.Utf16Be => Encoding.BigEndianUnicode,
        TextCoding.ShiftJis => ShiftJis.Value,
        _ => Encoding.UTF8,
    };

    private static int UnitOf(TextCoding coding) => coding is TextCoding.Utf16Le or TextCoding.Utf16Be ? 2 : 1;

    /// <summary>The code unit at <paramref name="index"/> is the ASCII control <paramref name="value"/>.</summary>
    private static bool IsUnit(ReadOnlySpan<byte> bytes, int index, TextCoding coding, byte value) => coding switch
    {
        TextCoding.Utf16Le => bytes[index] == value && bytes[index + 1] == 0,
        TextCoding.Utf16Be => bytes[index] == 0 && bytes[index + 1] == value,
        _ => bytes[index] == value,
    };

    /// <summary>
    /// Decodes the bytes; <paramref name="cut"/> = they stop mid-file, so a split last character is dropped.
    /// <c>BodyStart</c> is the BOM's length.
    /// </summary>
    private static (string Text, string EncodingName, TextCoding Coding, int BodyStart)? Decode(ReadOnlySpan<byte> bytes, bool cut)
    {
        if (bytes.StartsWith(Utf8Bom))
        {
            var body = bytes[3..];
            return Checked(Encoding.UTF8.GetString(body[..(cut ? Utf8Boundary(body) : body.Length)]), "UTF-8", TextCoding.Utf8, 3);
        }

        if (bytes.StartsWith(Utf16LeBom))
        {
            return Checked(Utf16(bytes[2..], Encoding.Unicode, bigEndian: false, cut), "UTF-16 LE", TextCoding.Utf16Le, 2);
        }

        if (bytes.StartsWith(Utf16BeBom))
        {
            return Checked(Utf16(bytes[2..], Encoding.BigEndianUnicode, bigEndian: true, cut), "UTF-16 BE", TextCoding.Utf16Be, 2);
        }

        if (LooksBinary(bytes))
        {
            return null;
        }

        var utf8 = bytes[..(cut ? Utf8Boundary(bytes) : bytes.Length)];
        try
        {
            return (StrictUtf8.GetString(utf8), "UTF-8", Ascii.IsValid(utf8) ? TextCoding.AsciiSoFar : TextCoding.Utf8, 0);
        }
        catch (DecoderFallbackException)
        {
            // not UTF-8: the usual legacy encoding of Japanese Windows
        }

        var sjis = bytes[..(cut ? ShiftJisBoundary(bytes) : bytes.Length)];
        return (ShiftJis.Value.GetString(sjis), "Shift_JIS", TextCoding.ShiftJis, 0);
    }

    private static string Utf16(ReadOnlySpan<byte> body, Encoding encoding, bool bigEndian, bool cut) =>
        encoding.GetString(body[..(cut ? Utf16Boundary(body, bigEndian) : body.Length & ~1)]);

    /// <summary>Length of whole UTF-16 units of <paramref name="body"/>, without a high surrogate whose pair was cut off.</summary>
    private static int Utf16Boundary(ReadOnlySpan<byte> body, bool bigEndian)
    {
        int length = body.Length & ~1;
        if (length >= 2)
        {
            int unit = bigEndian ? (body[length - 2] << 8) | body[length - 1] : body[length - 2] | (body[length - 1] << 8);
            if (unit is >= 0xD800 and <= 0xDBFF)
            {
                length -= 2;
            }
        }

        return length;
    }

    /// <summary>Decoded text with NUL or many control characters is binary.</summary>
    private static (string Text, string EncodingName, TextCoding Coding, int BodyStart)? Checked(string text, string encodingName, TextCoding coding, int bodyStart)
    {
        int control = 0;
        foreach (char c in text)
        {
            if (c == '\0')
            {
                return null;
            }

            if (IsSuspiciousControl(c))
            {
                control++;
            }
        }

        return TooManyControls(control, text.Length) ? null : (text, encodingName, coding, bodyStart);
    }

    /// <summary>NUL bytes (UTF-16 has been ruled out) or many control characters.</summary>
    private static bool LooksBinary(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Contains((byte)0))
        {
            return true;
        }

        int control = 0;
        foreach (byte b in bytes)
        {
            if (IsSuspiciousControl((char)b))
            {
                control++;
            }
        }

        return TooManyControls(control, bytes.Length);
    }

    /// <summary>C0 controls other than tab, line breaks, form feed and escape (ANSI colors in logs), and DEL.</summary>
    private static bool IsSuspiciousControl(char c) =>
        (c < 0x20 && c is not ('\t' or '\n' or '\r' or '\f' or '\v' or '\x1B')) || c == '\x7F';

    private static bool TooManyControls(int control, int length) => control > Math.Max(4, length / 10);

    /// <summary>Length of <paramref name="bytes"/> without a trailing, incomplete UTF-8 sequence.</summary>
    private static int Utf8Boundary(ReadOnlySpan<byte> bytes)
    {
        int n = bytes.Length;
        for (int back = 1; back <= Math.Min(4, n); back++)
        {
            byte b = bytes[n - back];
            if ((b & 0xC0) == 0x80)
            {
                continue; // continuation byte
            }

            int needed = b < 0x80 ? 1 : (b & 0xE0) == 0xC0 ? 2 : (b & 0xF0) == 0xE0 ? 3 : (b & 0xF8) == 0xF0 ? 4 : 1;
            return back < needed ? n - back : n;
        }

        return n;
    }

    /// <summary>Length of <paramref name="bytes"/> without a trailing lead byte whose trail byte was cut off.</summary>
    private static int ShiftJisBoundary(ReadOnlySpan<byte> bytes)
    {
        int i = 0;
        int last = 0;
        while (i < bytes.Length)
        {
            last = i;
            byte b = bytes[i];
            i += b is (>= 0x81 and <= 0x9F) or (>= 0xE0 and <= 0xFC) ? 2 : 1;
        }

        return i > bytes.Length ? last : bytes.Length;
    }

    /// <summary>The lines of <paramref name="text"/> by the rule of <see cref="SplitLines"/> (a last line without a break counts; an empty text has none).</summary>
    internal static int CountLines(ReadOnlySpan<char> text)
    {
        int count = 0;
        int start = 0;
        while (start < text.Length)
        {
            int i = text[start..].IndexOfAny('\r', '\n');
            if (i < 0)
            {
                return count + 1;
            }

            i += start;
            count++;
            start = text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? i + 2 : i + 1;
        }

        return count;
    }

    private static (List<string> Lines, bool More) SplitLines(string text, int maxLines)
    {
        var lines = new List<string>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c != '\r' && c != '\n')
            {
                continue;
            }

            if (lines.Count == maxLines)
            {
                return (lines, true);
            }

            lines.Add(Clean(text.AsSpan(start, i - start)));
            if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                i++;
            }

            start = i + 1;
        }

        if (start < text.Length)
        {
            if (lines.Count == maxLines)
            {
                return (lines, true);
            }

            lines.Add(Clean(text.AsSpan(start)));
        }

        return (lines, false);
    }

    /// <summary>Tabs → spaces (4-column stops), other control characters removed, cut at <see cref="MaxLineChars"/>.</summary>
    private static string Clean(ReadOnlySpan<char> line)
    {
        var text = new StringBuilder(Math.Min(line.Length, MaxLineChars + 1));
        foreach (char c in line)
        {
            if (text.Length >= MaxLineChars)
            {
                if (char.IsHighSurrogate(text[^1]))
                {
                    text.Length--;
                }

                text.Append('…');
                break;
            }

            if (c == '\t')
            {
                text.Append(' ', TabWidth - (text.Length % TabWidth));
            }
            else if (!char.IsControl(c) && c != '﻿')
            {
                text.Append(c);
            }
        }

        return text.ToString();
    }
}
