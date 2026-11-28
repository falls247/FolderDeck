using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace FolderDeck.Core.Listing;

/// <summary>What the preview tells of a PDF (see <see cref="PdfInfo.Read"/>).</summary>
public sealed record PdfSummary(int PageCount)
{
    /// <summary>"N ページ".</summary>
    public string PageCountText => $"{PageCount:N0} ページ";
}

/// <summary>
/// The page count of a PDF for the hover preview, read the way a viewer finds it: <c>startxref</c> at
/// the end → the cross-reference sections (tables or streams, newest first through <c>/Prev</c>) →
/// the trailer's <c>/Root</c> → the catalog's <c>/Pages</c> → its <c>/Count</c>. Only those few
/// objects are read (an object inside an object stream costs that stream). When that fails (a damaged
/// file), the first-page hint of a linearized file (<c>/Linearized … /N</c>) is used. Encrypted files
/// work while the objects needed are not inside encrypted streams. A cloud-only file
/// (<see cref="FileContent.IsCloudOnly(string)"/>) is not opened. Never throws.
/// </summary>
public static class PdfInfo
{
    /// <summary>Null when the file is missing, unreadable, not a PDF, damaged beyond the reader, or cloud-only.</summary>
    public static PdfSummary? Read(string path, CancellationToken cancellationToken = default)
    {
        if (FileContent.IsCloudOnly(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
            return Read(stream, cancellationToken);
        }
        catch (Exception ex) when (OfficeText.IsReadFailure(ex))
        {
            return null;
        }
    }

    /// <summary>The page count of the PDF in <paramref name="stream"/> (seekable); null when it cannot be told.</summary>
    internal static PdfSummary? Read(Stream stream, CancellationToken cancellationToken = default)
    {
        try
        {
            return new Reader(stream, cancellationToken).PageCount() is int pages ? new PdfSummary(pages) : null;
        }
        catch (Exception ex) when (OfficeText.IsReadFailure(ex) || ex is KeyNotFoundException)
        {
            return null;
        }
    }

    private sealed record Name(string Value);

    private sealed record Ref(int Number, int Generation);

    private sealed record Keyword(string Value);

    /// <summary>Thrown by a <see cref="Lexer"/> that ran off its window while the file goes on: read a larger one.</summary>
    private sealed class NeedMoreException : Exception;

    /// <summary>An xref entry: type 1 = at byte <c>A</c>; type 2 = object <c>B</c> of object stream <c>A</c>; type 0 = free.</summary>
    private readonly record struct XrefEntry(byte Type, long A, int B);

    /// <summary>The objects of PDF syntax this reader needs, over a window of bytes.</summary>
    private sealed class Lexer(byte[] data, int start, int end, bool more, CancellationToken cancellationToken = default)
    {
        private const int MaxDepth = 64;

        /// <summary>Objects read; the token is checked every 4096 (a huge array must not outlive a closed preview).</summary>
        private int _objects;

        public int Pos { get; set; } = start;

        public byte[] Data => data;

        public int End => end;

        public Exception Short() => more ? new NeedMoreException() : new InvalidDataException("PDF: unexpected end");

        private static bool IsWhite(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;

        private static bool IsDelimiter(byte b) => b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']'
            or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

        private static bool IsRegular(byte b) => !IsWhite(b) && !IsDelimiter(b);

        public void SkipWhite()
        {
            while (Pos < end)
            {
                byte b = data[Pos];
                if (IsWhite(b))
                {
                    Pos++;
                }
                else if (b == '%')
                {
                    while (Pos < end && data[Pos] is not (10 or 13))
                    {
                        Pos++;
                    }
                }
                else
                {
                    return;
                }
            }
        }

        public object? ReadObject(int depth = 0)
        {
            if (depth > MaxDepth)
            {
                throw new InvalidDataException("PDF: nested too deep");
            }

            if ((++_objects & 4095) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            SkipWhite();
            if (Pos >= end)
            {
                throw Short();
            }

            byte b = data[Pos];
            switch (b)
            {
                case (byte)'/':
                    return new Name(ReadName());
                case (byte)'[':
                {
                    Pos++;
                    var list = new List<object?>();
                    while (true)
                    {
                        SkipWhite();
                        if (Pos >= end)
                        {
                            throw Short();
                        }

                        if (data[Pos] == ']')
                        {
                            Pos++;
                            return list;
                        }

                        list.Add(ReadObject(depth + 1));
                    }
                }

                case (byte)'<' when Pos + 1 < end && data[Pos + 1] == '<':
                {
                    Pos += 2;
                    var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                    while (true)
                    {
                        SkipWhite();
                        if (Pos + 1 >= end)
                        {
                            throw Short();
                        }

                        if (data[Pos] == '>' && data[Pos + 1] == '>')
                        {
                            Pos += 2;
                            return dict;
                        }

                        if (data[Pos] != '/')
                        {
                            throw new InvalidDataException("PDF: dictionary key is not a name");
                        }

                        string key = ReadName();
                        dict[key] = ReadObject(depth + 1);
                    }
                }

                case (byte)'<':
                    SkipHexString();
                    return string.Empty;
                case (byte)'(':
                    SkipLiteralString();
                    return string.Empty;
                case (byte)')' or (byte)'>' or (byte)']' or (byte)'{' or (byte)'}':
                    throw new InvalidDataException("PDF: unexpected delimiter");
                default:
                    return ReadNumberOrKeyword();
            }
        }

        /// <summary>A keyword (<c>obj</c>, <c>stream</c>, <c>xref</c>, <c>trailer</c>…) must come next.</summary>
        public void Expect(string keyword)
        {
            if (ReadObject() is not Keyword k || k.Value != keyword)
            {
                throw new InvalidDataException($"PDF: '{keyword}' expected");
            }
        }

        private string ReadName()
        {
            Pos++; // '/'
            var name = new StringBuilder();
            while (Pos < end && IsRegular(data[Pos]))
            {
                byte b = data[Pos++];
                if (b == '#' && Pos + 1 < end && IsHex(data[Pos]) && IsHex(data[Pos + 1]))
                {
                    name.Append((char)((HexValue(data[Pos]) << 4) | HexValue(data[Pos + 1])));
                    Pos += 2;
                }
                else
                {
                    name.Append((char)b);
                }
            }

            if (Pos >= end && more)
            {
                throw Short(); // the name may go on past the window
            }

            return name.ToString();
        }

        private static bool IsHex(byte b) => b is (>= (byte)'0' and <= (byte)'9') or (>= (byte)'a' and <= (byte)'f') or (>= (byte)'A' and <= (byte)'F');

        private static int HexValue(byte b) => b <= '9' ? b - '0' : (b | 0x20) - 'a' + 10;

        private void SkipHexString()
        {
            int close = Array.IndexOf(data, (byte)'>', Pos + 1, end - Pos - 1);
            if (close < 0)
            {
                throw Short();
            }

            Pos = close + 1;
        }

        private void SkipLiteralString()
        {
            int nesting = 0;
            while (Pos < end)
            {
                byte b = data[Pos++];
                if (b == '\\')
                {
                    Pos++;
                }
                else if (b == '(')
                {
                    nesting++;
                }
                else if (b == ')' && --nesting == 0)
                {
                    return;
                }
            }

            throw Short();
        }

        private string ReadToken()
        {
            int from = Pos;
            while (Pos < end && IsRegular(data[Pos]))
            {
                Pos++;
            }

            if (Pos >= end && more)
            {
                throw Short();
            }

            return Encoding.ASCII.GetString(data, from, Pos - from);
        }

        /// <summary>A number, an indirect reference (<c>n g R</c>) or a keyword.</summary>
        private object? ReadNumberOrKeyword()
        {
            string token = ReadToken();
            if (token.Length == 0)
            {
                throw new InvalidDataException("PDF: empty token");
            }

            if (!(char.IsAsciiDigit(token[0]) || token[0] is '+' or '-' or '.'))
            {
                return token switch
                {
                    "true" => true,
                    "false" => false,
                    "null" => null,
                    _ => new Keyword(token),
                };
            }

            if (!long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number))
            {
                return double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double real) ? real : 0d;
            }

            // "n g R": look ahead for a second integer and R; otherwise the integer stands alone.
            int after = Pos;
            SkipWhite();
            if (Pos < end && char.IsAsciiDigit((char)data[Pos]))
            {
                string second = ReadToken();
                SkipWhite();
                if (Pos >= end && more)
                {
                    throw Short();
                }

                if (Pos < end && data[Pos] == 'R' && (Pos + 1 >= end || !IsRegular(data[Pos + 1]))
                    && int.TryParse(second, NumberStyles.None, CultureInfo.InvariantCulture, out int generation)
                    && number is >= 0 and <= int.MaxValue)
                {
                    Pos++;
                    return new Ref((int)number, generation);
                }
            }
            else if (Pos >= end && more)
            {
                throw Short();
            }

            Pos = after;
            return number;
        }
    }

    private sealed class Reader(Stream stream, CancellationToken cancellationToken)
    {
        private const int FirstWindow = 16 * 1024;
        private const int MaxWindow = 32 * 1024 * 1024;

        /// <summary>
        /// Window limit for an object that is not a stream (the catalog, the page tree's root): real ones
        /// are small; a huge one is not parsed again and again up to <see cref="MaxWindow"/>.
        /// </summary>
        private const int MaxObjectWindow = 1024 * 1024;
        private const int MaxSections = 64;
        private const int MaxDecoded = 64 * 1024 * 1024;
        private const int MaxResolve = 256;

        private readonly long _length = stream.Length;
        private readonly Dictionary<int, XrefEntry> _xref = [];
        private readonly HashSet<long> _sectionsRead = [];
        private readonly Dictionary<int, (byte[] Data, int First, Dictionary<int, int> Offsets)> _objectStreams = [];
        private long _header;
        private Ref? _root;
        private int _resolves;

        public int? PageCount()
        {
            _header = FindHeader();
            try
            {
                if (CountFromTree() is int pages)
                {
                    return pages;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or NeedMoreException or KeyNotFoundException or FormatException or OverflowException)
            {
                // damaged: try the linearization hint
            }

            return LinearizedCount();
        }

        private int? CountFromTree()
        {
            long? at = StartXref() ?? throw new InvalidDataException("PDF: no startxref");
            int sections = 0;
            // Each section (a /Prev or the /XRefStm of a hybrid file's table) counts against one limit; no recursion.
            while (at is long offset && sections++ < MaxSections && _sectionsRead.Add(offset))
            {
                cancellationToken.ThrowIfCancellationRequested();
                at = ReadSection(offset, out long? hybrid);
                if (hybrid is long stm && sections++ < MaxSections && _sectionsRead.Add(stm))
                {
                    ReadSection(stm, out _);
                }
            }

            if (_root is not { } root
                || Resolve(root) is not Dictionary<string, object?> catalog
                || Resolve(catalog.GetValueOrDefault("Pages")) is not Dictionary<string, object?> pages
                || Resolve(pages.GetValueOrDefault("Count")) is not long count
                || count is < 0 or > int.MaxValue)
            {
                return null;
            }

            return (int)count;
        }

        /// <summary>Where "%PDF-" starts (bytes before it shift every offset of a file with junk in front).</summary>
        private long FindHeader()
        {
            byte[] head = ReadAt(0, (int)Math.Min(_length, 1024));
            int at = head.AsSpan().IndexOf("%PDF-"u8);
            return at < 0 ? throw new InvalidDataException("PDF: no header") : at;
        }

        private long? StartXref()
        {
            int tail = (int)Math.Min(_length, 4096);
            byte[] bytes = ReadAt(_length - tail, tail);
            int at = bytes.AsSpan().LastIndexOf("startxref"u8);
            if (at < 0)
            {
                return null;
            }

            var lexer = new Lexer(bytes, at + "startxref".Length, bytes.Length, more: false);
            return lexer.ReadObject() is long offset and >= 0 ? offset : null;
        }

        /// <summary>
        /// Reads the xref section at <paramref name="offset"/> into the map; returns its <c>/Prev</c>.
        /// <paramref name="hybrid"/>: the <c>/XRefStm</c> of a classic table's trailer (a hybrid file: the
        /// objects the table marks free may be in that stream), for the caller to read next; never taken
        /// from an xref stream's own dictionary.
        /// </summary>
        private long? ReadSection(long offset, out long? hybrid)
        {
            bool table = false;
            var trailer = AtOffset(offset, lexer =>
            {
                lexer.SkipWhite();
                if (lexer.Pos + 4 <= lexer.End && lexer.Data.AsSpan(lexer.Pos, 4).SequenceEqual("xref"u8))
                {
                    lexer.Expect("xref");
                    table = true;
                    return ReadTable(lexer);
                }

                var (dict, data) = ReadStreamObject(lexer);
                if (dict.GetValueOrDefault("Type") is not Name { Value: "XRef" })
                {
                    throw new InvalidDataException("PDF: not an xref stream");
                }

                ReadXrefStream(dict, data);
                return dict;
            });

            if (_root is null && trailer.GetValueOrDefault("Root") is Ref root)
            {
                _root = root;
            }

            hybrid = table && trailer.GetValueOrDefault("XRefStm") is long stm ? stm : null;
            return trailer.GetValueOrDefault("Prev") is long prev ? prev : null;
        }

        /// <summary>A classic table ("start count" then "offset generation n|f" lines) and the trailer after it.</summary>
        private Dictionary<string, object?> ReadTable(Lexer lexer)
        {
            var found = new List<(int Number, long Offset)>();
            while (true)
            {
                var first = lexer.ReadObject();
                if (first is Keyword { Value: "trailer" })
                {
                    break;
                }

                if (first is not long start || lexer.ReadObject() is not long count || start < 0 || count is < 0 or > 10_000_000)
                {
                    throw new InvalidDataException("PDF: bad xref subsection");
                }

                for (long i = 0; i < count; i++)
                {
                    if (lexer.ReadObject() is not long at || lexer.ReadObject() is not long || lexer.ReadObject() is not Keyword type)
                    {
                        throw new InvalidDataException("PDF: bad xref entry");
                    }

                    if (type.Value == "n" && start + i <= int.MaxValue)
                    {
                        found.Add(((int)(start + i), at));
                    }
                }
            }

            if (lexer.ReadObject() is not Dictionary<string, object?> trailer)
            {
                throw new InvalidDataException("PDF: no trailer");
            }

            // Only once the whole section parsed: a retry with a larger window must not see half of it.
            foreach (var (number, at) in found)
            {
                _xref.TryAdd(number, new XrefEntry(1, at, 0)); // the newest section is read first: it wins
            }

            return trailer;
        }

        private void ReadXrefStream(Dictionary<string, object?> dict, byte[] data)
        {
            if (dict.GetValueOrDefault("W") is not List<object?> w || w.Count < 3 || w.Any(x => x is not long n || n is < 0 or > 8))
            {
                throw new InvalidDataException("PDF: bad /W");
            }

            int[] widths = w.Take(3).Select(x => (int)(long)x!).ToArray();
            int entry = widths.Sum();
            if (entry == 0)
            {
                throw new InvalidDataException("PDF: empty /W");
            }

            var index = dict.GetValueOrDefault("Index") as List<object?>
                ?? new List<object?> { 0L, dict.GetValueOrDefault("Size") is long size ? size : throw new InvalidDataException("PDF: no /Size") };
            int pos = 0;
            for (int i = 0; i + 1 < index.Count; i += 2)
            {
                if (index[i] is not long start || index[i + 1] is not long count || start < 0 || count < 0)
                {
                    throw new InvalidDataException("PDF: bad /Index");
                }

                for (long k = 0; k < count && pos + entry <= data.Length; k++, pos += entry)
                {
                    long type = widths[0] == 0 ? 1 : Field(data, pos, widths[0]);
                    long a = Field(data, pos + widths[0], widths[1]);
                    long b = Field(data, pos + widths[0] + widths[1], widths[2]);
                    long number = start + k;
                    if (number > int.MaxValue || type is < 0 or > 2)
                    {
                        continue;
                    }

                    _xref.TryAdd((int)number, new XrefEntry((byte)type, a, type == 2 ? (int)Math.Clamp(b, 0, int.MaxValue) : 0));
                }
            }
        }

        private static long Field(byte[] data, int at, int width)
        {
            long value = 0;
            for (int i = 0; i < width; i++)
            {
                value = (value << 8) | data[at + i];
            }

            return value;
        }

        /// <summary>The object behind <paramref name="value"/> when it is a reference (followed through chains), else the value.</summary>
        private object? Resolve(object? value)
        {
            for (int hops = 0; value is Ref r && hops < 8; hops++)
            {
                if (++_resolves > MaxResolve)
                {
                    throw new InvalidDataException("PDF: too many references");
                }

                cancellationToken.ThrowIfCancellationRequested();
                value = _xref.TryGetValue(r.Number, out var e) ? e.Type switch
                {
                    1 => ObjectAt(e.A, r.Number),
                    2 => FromObjectStream((int)Math.Clamp(e.A, 0, int.MaxValue), r.Number),
                    _ => null,
                } : null;
            }

            return value is Ref ? null : value;
        }

        private object? ObjectAt(long offset, int number) => AtOffset(offset, MaxObjectWindow, lexer =>
        {
            if (lexer.ReadObject() is not long n || n != number || lexer.ReadObject() is not long)
            {
                throw new InvalidDataException("PDF: object not at its offset");
            }

            lexer.Expect("obj");
            return lexer.ReadObject();
        });

        private object? FromObjectStream(int streamNumber, int number)
        {
            if (!_objectStreams.TryGetValue(streamNumber, out var objectStream))
            {
                if (!_xref.TryGetValue(streamNumber, out var e) || e.Type != 1)
                {
                    return null;
                }

                var (dict, data) = AtOffset(e.A, ReadStreamObject);
                if (dict.GetValueOrDefault("N") is not long n || dict.GetValueOrDefault("First") is not long first || n < 0 || first < 0 || first > data.Length)
                {
                    throw new InvalidDataException("PDF: bad object stream");
                }

                var offsets = new Dictionary<int, int>();
                var header = new Lexer(data, 0, (int)first, more: false, cancellationToken);
                for (long i = 0; i < n; i++)
                {
                    if (header.ReadObject() is not long objectNumber || header.ReadObject() is not long at)
                    {
                        break;
                    }

                    if (objectNumber is >= 0 and <= int.MaxValue && at is >= 0 and <= int.MaxValue)
                    {
                        offsets.TryAdd((int)objectNumber, (int)at);
                    }
                }

                objectStream = (data, (int)first, offsets);
                _objectStreams[streamNumber] = objectStream;
            }

            if (!objectStream.Offsets.TryGetValue(number, out int offset) || objectStream.First + (long)offset >= objectStream.Data.Length)
            {
                return null;
            }

            return new Lexer(objectStream.Data, objectStream.First + offset, objectStream.Data.Length, more: false, cancellationToken).ReadObject();
        }

        /// <summary>"n g obj &lt;&lt; … &gt;&gt; stream … " at the lexer: the dictionary and the decoded data.</summary>
        private (Dictionary<string, object?> Dict, byte[] Data) ReadStreamObject(Lexer lexer)
        {
            if (lexer.ReadObject() is not long || lexer.ReadObject() is not long)
            {
                throw new InvalidDataException("PDF: object expected");
            }

            lexer.Expect("obj");
            if (lexer.ReadObject() is not Dictionary<string, object?> dict)
            {
                throw new InvalidDataException("PDF: stream dictionary expected");
            }

            lexer.Expect("stream");
            if (lexer.Pos < lexer.End && lexer.Data[lexer.Pos] == '\r')
            {
                lexer.Pos++;
            }

            if (lexer.Pos < lexer.End && lexer.Data[lexer.Pos] == '\n')
            {
                lexer.Pos++;
            }

            if (Resolve(dict.GetValueOrDefault("Length")) is not long length || length is < 0 or > MaxWindow)
            {
                throw new InvalidDataException("PDF: bad stream /Length");
            }

            if (lexer.Pos + length > lexer.End)
            {
                throw lexer.Short();
            }

            byte[] raw = lexer.Data.AsSpan(lexer.Pos, (int)length).ToArray();
            lexer.Pos += (int)length;
            return (dict, Decode(dict, raw));
        }

        /// <summary>The data of a stream: Flate (with PNG predictors) or none; any other filter is not read.</summary>
        private static byte[] Decode(Dictionary<string, object?> dict, byte[] raw)
        {
            var filter = dict.GetValueOrDefault("Filter");
            if (filter is List<object?> { Count: 1 } single)
            {
                filter = single[0];
            }

            if (filter is null)
            {
                return raw;
            }

            if (filter is not Name { Value: "FlateDecode" or "Fl" })
            {
                throw new InvalidDataException("PDF: unsupported filter");
            }

            byte[] data = Inflate(raw);
            var parms = dict.GetValueOrDefault("DecodeParms") switch
            {
                Dictionary<string, object?> d => d,
                List<object?> { Count: 1 } list => list[0] as Dictionary<string, object?>,
                _ => null,
            };
            long predictor = parms?.GetValueOrDefault("Predictor") as long? ?? 1;
            if (predictor <= 1)
            {
                return data;
            }

            if (predictor < 10)
            {
                throw new InvalidDataException("PDF: TIFF predictor");
            }

            var given = parms!; // a predictor came from it
            long columns = given.GetValueOrDefault("Columns") as long? ?? 1;
            long colors = given.GetValueOrDefault("Colors") as long? ?? 1;
            long bits = given.GetValueOrDefault("BitsPerComponent") as long? ?? 8;
            if (columns is < 1 or > 1 << 20 || colors is < 1 or > 32 || bits is not (1 or 2 or 4 or 8 or 16))
            {
                throw new InvalidDataException("PDF: bad predictor parameters");
            }

            return Unpredict(data, (int)((columns * colors * bits + 7) / 8), (int)Math.Max(1, colors * bits / 8));
        }

        private static byte[] Inflate(byte[] raw)
        {
            using var input = new ZLibStream(new MemoryStream(raw), CompressionMode.Decompress);
            using var output = new MemoryStream();
            byte[] buffer = new byte[81920];
            try
            {
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    output.Write(buffer, 0, read);
                    if (output.Length > MaxDecoded)
                    {
                        throw new InvalidDataException("PDF: stream too large");
                    }
                }
            }
            catch (InvalidDataException) when (output.Length > 0 && output.Length <= MaxDecoded)
            {
                // a stream cut short or with a bad checksum: keep what came out, as viewers do
            }

            return output.ToArray();
        }

        /// <summary>Undoes the PNG predictors (each row: a filter byte, then <paramref name="row"/> bytes).</summary>
        private static byte[] Unpredict(byte[] data, int row, int bpp)
        {
            int rows = data.Length / (row + 1);
            byte[] output = new byte[rows * row];
            byte[] previous = new byte[row];
            for (int r = 0; r < rows; r++)
            {
                int src = r * (row + 1);
                byte filter = data[src];
                var line = output.AsSpan(r * row, row);
                data.AsSpan(src + 1, row).CopyTo(line);
                for (int i = 0; i < row; i++)
                {
                    int left = i >= bpp ? line[i - bpp] : 0;
                    int up = previous[i];
                    int upLeft = i >= bpp ? previous[i - bpp] : 0;
                    line[i] = filter switch
                    {
                        0 => line[i],
                        1 => (byte)(line[i] + left),
                        2 => (byte)(line[i] + up),
                        3 => (byte)(line[i] + ((left + up) >> 1)),
                        4 => (byte)(line[i] + Paeth(left, up, upLeft)),
                        _ => throw new InvalidDataException("PDF: bad PNG filter"),
                    };
                }

                line.CopyTo(previous);
            }

            return output;
        }

        private static int Paeth(int a, int b, int c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }

        /// <summary>The /N of the linearization dictionary, the first object of a linearized file.</summary>
        private int? LinearizedCount()
        {
            try
            {
                byte[] head = ReadAt(_header, (int)Math.Min(_length - _header, 2048));
                var lexer = new Lexer(head, 0, head.Length, more: false); // the header line is a comment: skipped as white space
                if (lexer.ReadObject() is long && lexer.ReadObject() is long)
                {
                    lexer.Expect("obj");
                    if (lexer.ReadObject() is Dictionary<string, object?> dict && dict.ContainsKey("Linearized")
                        && dict.GetValueOrDefault("N") is long n && n is >= 0 and <= int.MaxValue)
                    {
                        return (int)n;
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or NeedMoreException)
            {
            }

            return null;
        }

        /// <summary>
        /// Parses at <paramref name="offset"/> with a window that grows while the parse runs off it. An
        /// offset that does not parse is tried again shifted by the junk before the header, if any.
        /// </summary>
        private T AtOffset<T>(long offset, Func<Lexer, T> parse) => AtOffset(offset, MaxWindow, parse);

        private T AtOffset<T>(long offset, int maxWindow, Func<Lexer, T> parse)
        {
            try
            {
                return InWindow(offset, maxWindow, parse);
            }
            catch (InvalidDataException) when (_header > 0 && offset + _header < _length)
            {
                return InWindow(offset + _header, maxWindow, parse);
            }
        }

        private T InWindow<T>(long offset, int maxWindow, Func<Lexer, T> parse)
        {
            if (offset < 0 || offset >= _length)
            {
                throw new InvalidDataException("PDF: offset out of the file");
            }

            for (int size = Math.Min(FirstWindow, maxWindow); ; size = Math.Min(size * 4, maxWindow))
            {
                int count = (int)Math.Min(size, _length - offset);
                bool more = offset + count < _length && size < maxWindow;
                byte[] window = ReadAt(offset, count);
                try
                {
                    return parse(new Lexer(window, 0, count, more, cancellationToken));
                }
                catch (NeedMoreException) when (more)
                {
                    // read a larger window
                }
            }
        }

        private byte[] ReadAt(long offset, int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] buffer = new byte[count];
            stream.Position = offset;
            stream.ReadExactly(buffer);
            return buffer;
        }
    }
}
