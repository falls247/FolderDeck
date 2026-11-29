using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using FolderDeck.Core.Paths;
using UglyToad.PdfPig;

namespace FolderDeck.Core.Listing;

/// <summary>
/// The text of a document for the search of the contents (<see cref="ContentSearch"/>): Open XML
/// Word / Excel / PowerPoint files and PDF. The legacy binary formats (.doc, .xls, .ppt) are not
/// read. Formatting and order of reading are not kept: only what a word search needs. Files are
/// opened shared; a cloud-only file (<see cref="FileContent.IsCloudOnly(string)"/>) is not opened
/// (it would be downloaded), nor a file over <see cref="MaxFileBytes"/>. Never throws: a missing,
/// locked, broken or encrypted file gives null. Blocks: pool threads only.
/// </summary>
public static class DocumentText
{
    /// <summary>A bigger file is not read (its text would cost too much memory and time).</summary>
    public const long MaxFileBytes = 100L * 1024 * 1024;

    /// <summary>Upper bound of decompressed bytes read per Open XML file (zip bombs; bigger than the preview's).</summary>
    public const long MaxDecompressedBytes = 128L * 1024 * 1024;

    /// <summary>The text kept per file is cut at this length (characters).</summary>
    public const int MaxChars = 8 * 1024 * 1024;

    private static readonly HashSet<string> PdfExtensions = new(StringComparer.OrdinalIgnoreCase) { ".pdf" };

    /// <summary>The extensions read (with the dot), for the index query.</summary>
    public static IReadOnlyList<string> Extensions { get; } =
    [
        ".docx", ".docm", ".dotx", ".dotm",
        ".xlsx", ".xlsm", ".xltx", ".xltm",
        ".pptx", ".pptm", ".ppsx", ".ppsm", ".potx", ".potm",
        ".pdf",
    ];

    /// <summary>The file is of a kind whose text is read (by its name only).</summary>
    public static bool IsSearchable(string name) =>
        PreviewKinds.IsOpenXml(name) || PdfExtensions.Contains(Path.GetExtension(name));

    /// <summary>The text of <paramref name="path"/>; null when it is not read (see the class).</summary>
    public static string? Read(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxFileBytes || FileContent.IsCloudOnly(info.Attributes))
            {
                return null;
            }

            string name = info.Name;
            if (PdfExtensions.Contains(Path.GetExtension(name)))
            {
                return ReadPdf(path, cancellationToken);
            }

            if (!PreviewKinds.IsOpenXml(name))
            {
                return null;
            }

            using var package = OpenXmlPackage.Open(path, MaxDecompressedBytes, cancellationToken);
            return ReadOpenXml(package, name, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (OfficeText.IsReadFailure(ex) || IsPdfFailure(ex))
        {
            return null;
        }
    }

    // ---- Open XML ------------------------------------------------------------------------------

    /// <summary>Parts that hold the text, by the kind of document (matched on the part name).</summary>
    private static readonly Regex WordParts = new(@"^word/(document|header\d*|footer\d*|footnotes|endnotes|comments)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SheetParts = new(@"^xl/(sharedStrings|worksheets/sheet\d+|comments\d*)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SlideParts = new(@"^ppt/(slides/slide\d+|notesSlides/notesSlide\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Elements whose content is not text of the document: tracked deletions (their text is in
    /// <c>delText</c>, which is not collected anyway), field instructions, phonetic guides (Word
    /// <c>rt</c>, Excel <c>rPh</c>) and the VML copy of drawings (<c>mc:Fallback</c>: the same text twice).
    /// </summary>
    private static readonly HashSet<string> Skipped = new(StringComparer.Ordinal)
    {
        "del", "moveFrom", "instrText", "delInstrText", "rt", "rPh", "Fallback",
    };

    /// <summary>Paragraph-like elements: a line break is put after each.</summary>
    private static readonly HashSet<string> Breaks = new(StringComparer.Ordinal) { "p", "si", "c", "tc", "br" };

    internal static string? ReadOpenXml(OpenXmlPackage package, string name, CancellationToken cancellationToken)
    {
        var parts = PreviewKinds.IsWordDocument(name) ? WordParts
            : PreviewKinds.IsSpreadsheet(name) ? SheetParts
            : SlideParts;
        var text = new StringBuilder();
        foreach (string part in package.Parts.Where(p => parts.IsMatch(p)).OrderBy(p => p, NaturalComparer.Instance /* slide2 before slide10 */).ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var reader = package.OpenXml(part);
            if (reader is not null)
            {
                Collect(reader, text);
            }

            if (text.Length >= MaxChars)
            {
                break;
            }
        }

        return Cut(text);
    }

    /// <summary>
    /// The text of one part: the content of every <c>t</c> element (Word <c>w:t</c>, DrawingML
    /// <c>a:t</c>, the strings of a workbook) and, in a worksheet, the value <c>v</c> of a cell that
    /// is not a shared string (numbers, formula strings; shared strings come from their own part).
    /// </summary>
    private static void Collect(XmlReader reader, StringBuilder text)
    {
        bool sharedCell = false;
        reader.Read();
        while (!reader.EOF && text.Length < MaxChars)
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                string local = reader.LocalName;
                if (Skipped.Contains(local))
                {
                    reader.Skip();
                    continue;
                }

                if (local == "c")
                {
                    sharedCell = reader.GetAttribute("t") == "s";
                }

                if (local == "t" || (local == "v" && !sharedCell))
                {
                    text.Append(reader.ReadElementContentAsString());
                    continue;
                }

                if (local is "tab" or "br" && reader.IsEmptyElement)
                {
                    text.Append(local == "tab" ? '\t' : '\n');
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && Breaks.Contains(reader.LocalName))
            {
                text.Append('\n');
            }

            reader.Read();
        }
    }


    // ---- PDF -----------------------------------------------------------------------------------

    private static string? ReadPdf(string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.RandomAccess);
        using var document = PdfDocument.Open(stream, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
        var text = new StringBuilder();
        for (int number = 1; number <= document.NumberOfPages && text.Length < MaxChars; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                text.Append(document.GetPage(number).Text).Append('\n');
            }
            catch (Exception ex) when (IsPdfFailure(ex) && ex is not OperationCanceledException)
            {
                // one damaged page does not lose the others
            }
        }

        return Cut(text);
    }

    /// <summary>What PdfPig throws for a damaged, encrypted or unsupported file (its own exception types and the usual ones).</summary>
    private static bool IsPdfFailure(Exception ex) =>
        OfficeText.IsReadFailure(ex) || ex is NullReferenceException or KeyNotFoundException or InvalidCastException
        || ex.GetType().Namespace?.StartsWith("UglyToad.PdfPig", StringComparison.Ordinal) == true;

    private static string Cut(StringBuilder text) =>
        text.Length <= MaxChars ? text.ToString() : text.ToString(0, MaxChars);
}
