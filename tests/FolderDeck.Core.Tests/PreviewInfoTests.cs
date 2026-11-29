using System.IO.Compression;
using System.Text;
using FolderDeck.Core.Listing;

namespace FolderDeck.Core.Tests;

/// <summary>The counts the hover preview shows for PDFs (<see cref="PdfInfo"/>) and zip archives (<see cref="ArchiveInfo"/>).</summary>
public sealed class PreviewInfoTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fd-info-" + Guid.NewGuid().ToString("N"));

    public PreviewInfoTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Pdf_with_an_xref_table_gives_the_count_of_its_page_tree()
    {
        var pdf = new PdfBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /T (a (nested\\) string) /H <414243> >>");
        pdf.Object(4, "<< /Type /Page /Parent 2 0 R >>");
        pdf.Object(5, "<< /Type /Page /Parent 2 0 R >>");
        pdf.Table(root: 1);

        Assert.Equal(3, PdfInfo.Read(Save("table.pdf", pdf.Bytes))?.PageCount);
    }

    [Fact]
    public void Pdf_updated_incrementally_gives_the_newest_count()
    {
        var pdf = new PdfBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R >>");
        long first = pdf.Table(root: 1);

        // The update: a new version of object 2 and a section with /Prev to the first one.
        pdf.Object(2, "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>");
        pdf.Object(4, "<< /Type /Page /Parent 2 0 R >>");
        pdf.Table(root: 1, prev: first, only: [2, 4]);

        Assert.Equal(2, PdfInfo.Read(Save("updated.pdf", pdf.Bytes))?.PageCount);
    }

    [Fact]
    public void Pdf_with_an_xref_stream_and_an_object_stream_is_read_through_them()
    {
        // Objects 1 (catalog) and 2 (pages) are inside object stream 3; the xref stream (4) is
        // compressed with the PNG Up predictor, as most writers of PDF 1.5+ do.
        var pdf = new PdfBuilder();
        const string catalog = "<< /Type /Catalog /Pages 2 0 R >>";
        const string pages = "<< /Type /Pages /Kids [] /Count 12 >>";
        string header = $"1 0 2 {catalog.Length + 1} ";
        byte[] objects = Encoding.ASCII.GetBytes(header + catalog + " " + pages);
        byte[] packed = Deflate(objects);
        long objStm = pdf.Stream(3, $"<< /Type /ObjStm /N 2 /First {header.Length} /Filter /FlateDecode /Length {packed.Length} >>", packed);

        // Rows of /W [1 4 2]: object 0 free, 1 and 2 in stream 3 (index 0, 1), 3 at objStm, 4 = the xref stream itself.
        long xrefAt = pdf.Position;
        var rows = new List<byte[]>
        {
            Row(0, 0, 65535),
            Row(2, 3, 0),
            Row(2, 3, 1),
            Row(1, objStm, 0),
            Row(1, xrefAt, 0),
        };
        byte[] predicted = PngUp(rows, 7);
        byte[] data = Deflate(predicted);
        pdf.Stream(4, $"<< /Type /XRef /Size 5 /W [1 4 2] /Root 1 0 R /Filter /FlateDecode /DecodeParms << /Columns 7 /Predictor 12 >> /Length {data.Length} >>", data);
        pdf.StartXref(xrefAt);

        Assert.Equal(12, PdfInfo.Read(Save("stream.pdf", pdf.Bytes))?.PageCount);
    }

    [Fact]
    public void Damaged_linearized_pdf_falls_back_to_the_first_page_hint()
    {
        var pdf = new PdfBuilder();
        pdf.Object(1, "<< /Linearized 1 /L 999 /N 7 /T 0 >>");
        pdf.Object(2, "<< /Type /Catalog /Pages 3 0 R >>");
        pdf.StartXref(123456); // points nowhere

        Assert.Equal(7, PdfInfo.Read(Save("broken.pdf", pdf.Bytes))?.PageCount);
    }

    [Fact]
    public void Not_a_pdf_gives_null()
    {
        Assert.Null(PdfInfo.Read(Save("fake.pdf", Encoding.ASCII.GetBytes("hello, not a pdf"))));
        Assert.Null(PdfInfo.Read(Path.Combine(_dir, "missing.pdf")));
    }

    [Fact]
    public void Hybrid_pdf_finds_the_objects_its_table_leaves_to_the_xref_stream()
    {
        // The table lists only object 3; the catalog (1) and the pages (2) are in the stream /XRefStm points to.
        var pdf = new PdfBuilder();
        pdf.Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        long pagesAt = pdf.Position;
        pdf.Object(2, "<< /Type /Pages /Kids [] /Count 4 >>");
        long catalogAt = pdf.OffsetOf(1);
        byte[] rows = [.. Row(1, catalogAt, 0), .. Row(1, pagesAt, 0)];
        long stmAt = pdf.Stream(4, $"<< /Type /XRef /Size 3 /Index [1 2] /W [1 4 2] /Length {rows.Length} >>", rows);
        pdf.Object(3, "<< /Unused true >>");
        pdf.Table(root: 1, only: [3], xrefStm: stmAt);

        Assert.Equal(4, PdfInfo.Read(Save("hybrid.pdf", pdf.Bytes))?.PageCount);
    }

    [Fact]
    public void Long_chain_of_xref_streams_is_cut_off_without_crashing()
    {
        // Each xref stream names the previous one as /XRefStm: followed recursively, 10,000 of them
        // overflowed the stack (which no catch can stop). The chain is now bounded like /Prev.
        var pdf = new PdfBuilder();
        long previous = -1;
        for (int i = 0; i < 10_000; i++)
        {
            string link = previous < 0 ? string.Empty : $" /XRefStm {previous} /Prev {previous}";
            previous = pdf.Stream(i + 1, $"<< /Type /XRef /W [1 1 1] /Size 0 /Length 0{link} >>", []);
        }

        pdf.StartXref(previous);

        Assert.Null(PdfInfo.Read(Save("chain.pdf", pdf.Bytes))); // no /Root: no count, and no crash
    }

    [Fact]
    public void Zip_counts_its_files_in_all_folders_but_not_the_folder_entries()
    {
        string path = Path.Combine(_dir, "a.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            zip.CreateEntry("docs/");
            zip.CreateEntry("docs/readme.md");
            zip.CreateEntry("docs/sub/notes.txt");
            zip.CreateEntry("top.bin");
        }

        var summary = ArchiveInfo.Read(path);

        Assert.Equal(3, summary?.FileCount);
        Assert.Equal("3 個のファイル", summary?.FileCountText);
        Assert.Null(ArchiveInfo.Read(Save("fake.zip", [1, 2, 3, 4])));
    }

    private string Save(string name, byte[] bytes)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    private static byte[] Row(byte type, long a, int b) =>
        [type, (byte)(a >> 24), (byte)(a >> 16), (byte)(a >> 8), (byte)a, (byte)(b >> 8), (byte)b];

    /// <summary>PNG "Up" (filter 2) on rows of <paramref name="columns"/> bytes.</summary>
    private static byte[] PngUp(List<byte[]> rows, int columns)
    {
        var output = new List<byte>();
        byte[] previous = new byte[columns];
        foreach (byte[] row in rows)
        {
            output.Add(2);
            for (int i = 0; i < columns; i++)
            {
                output.Add((byte)(row[i] - previous[i]));
            }

            previous = row;
        }

        return [.. output];
    }

    /// <summary>Writes a PDF file by hand, keeping the offsets of the objects for its xref tables.</summary>
    private sealed class PdfBuilder
    {
        private readonly MemoryStream _bytes = new();
        private readonly Dictionary<int, long> _offsets = [];

        public PdfBuilder() => Text("%PDF-1.7\n%âã\n");

        public long Position => _bytes.Position;

        public long OffsetOf(int number) => _offsets[number];

        public byte[] Bytes => _bytes.ToArray();

        public void Object(int number, string body)
        {
            _offsets[number] = Position;
            Text($"{number} 0 obj\n{body}\nendobj\n");
        }

        public long Stream(int number, string dict, byte[] data)
        {
            long at = Position;
            _offsets[number] = at;
            Text($"{number} 0 obj\n{dict}\nstream\r\n");
            _bytes.Write(data);
            Text("\nendstream\nendobj\n");
            return at;
        }

        /// <summary>A classic xref section (all objects, or <paramref name="only"/>) with its trailer; returns where it starts.</summary>
        public long Table(int root, long? prev = null, int[]? only = null, long? xrefStm = null)
        {
            long at = Position;
            var numbers = (only ?? [.. _offsets.Keys]).Order().ToList();
            var text = new StringBuilder("xref\n");
            if (only is null)
            {
                text.Append($"0 {numbers.Max() + 1}\n0000000000 65535 f\r\n");
                for (int n = 1; n <= numbers.Max(); n++)
                {
                    text.Append(_offsets.TryGetValue(n, out long o) ? $"{o:D10} 00000 n\r\n" : "0000000000 00001 f\r\n");
                }
            }
            else
            {
                foreach (int n in numbers)
                {
                    text.Append($"{n} 1\n{_offsets[n]:D10} 00000 n\r\n");
                }
            }

            text.Append($"trailer\n<< /Size {_offsets.Keys.Max() + 1} /Root {root} 0 R{(prev is long p ? $" /Prev {p}" : string.Empty)}{(xrefStm is long x ? $" /XRefStm {x}" : string.Empty)} >>\n");
            Text(text.ToString());
            StartXref(at);
            return at;
        }

        public void StartXref(long at) => Text($"startxref\n{at}\n%%EOF\n");

        private void Text(string text) => _bytes.Write(Encoding.Latin1.GetBytes(text));
    }
}
