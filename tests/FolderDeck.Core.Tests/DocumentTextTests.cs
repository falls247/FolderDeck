using System.IO.Compression;
using System.Text;
using FolderDeck.Core.Listing;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace FolderDeck.Core.Tests;

public sealed class DocumentTextTests : IDisposable
{
    private const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string SheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string DrawingNs = "http://schemas.openxmlformats.org/drawingml/2006/main";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fd-doctext-" + Guid.NewGuid().ToString("N"));

    public DocumentTextTests() => Directory.CreateDirectory(_dir);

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
    public void Word_ReadsTheWholeBodyAndHeaders_NotDeletionsOrPhoneticGuides()
    {
        var body = new StringBuilder();
        for (int i = 0; i < 200; i++)
        {
            body.Append($"<w:p><w:r><w:t>paragraph {i}</w:t></w:r></w:p>");
        }

        body.Append("<w:p><w:r><w:t>最後の段落</w:t></w:r><w:del><w:r><w:delText>消した語</w:delText></w:r></w:del>");
        body.Append("<w:r><w:ruby><w:rt><w:r><w:t>ふりがな</w:t></w:r></w:rt><w:rubyBase><w:r><w:t>漢字</w:t></w:r></w:rubyBase></w:ruby></w:r></w:p>");
        string path = Zip("a.docx",
            ("word/document.xml", $"<w:document xmlns:w=\"{WordNs}\"><w:body>{body}</w:body></w:document>"),
            ("word/header1.xml", $"<w:hdr xmlns:w=\"{WordNs}\"><w:p><w:r><w:t>社外秘</w:t></w:r></w:p></w:hdr>"));

        string text = DocumentText.Read(path)!;

        Assert.Contains("paragraph 199", text);
        Assert.Contains("最後の段落", text);
        Assert.Contains("漢字", text);
        Assert.Contains("社外秘", text);
        Assert.DoesNotContain("消した語", text);
        Assert.DoesNotContain("ふりがな", text);
    }

    [Fact]
    public void Sheet_AndSlides_ReadEverySheetSlideAndNote()
    {
        string xlsx = Zip("b.xlsx",
            ("xl/sharedStrings.xml", $"<sst xmlns=\"{SheetNs}\"><si><t>共有の文字列</t></si></sst>"),
            ("xl/worksheets/sheet1.xml", $"<worksheet xmlns=\"{SheetNs}\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c></row></sheetData></worksheet>"),
            ("xl/worksheets/sheet2.xml", $"<worksheet xmlns=\"{SheetNs}\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>二枚目</t></is></c><c r=\"B1\"><v>12345</v></c></row></sheetData></worksheet>"));
        string pptx = Zip("c.pptx",
            ("ppt/slides/slide10.xml", $"<p:sld xmlns:p=\"p\" xmlns:a=\"{DrawingNs}\"><a:p><a:r><a:t>十枚目</a:t></a:r></a:p></p:sld>"),
            ("ppt/slides/slide2.xml", $"<p:sld xmlns:p=\"p\" xmlns:a=\"{DrawingNs}\"><a:p><a:r><a:t>二枚目</a:t></a:r></a:p></p:sld>"),
            ("ppt/notesSlides/notesSlide1.xml", $"<p:notes xmlns:p=\"p\" xmlns:a=\"{DrawingNs}\"><a:p><a:r><a:t>話す内容</a:t></a:r></a:p></p:notes>"));

        string sheet = DocumentText.Read(xlsx)!;
        string slides = DocumentText.Read(pptx)!;

        Assert.Contains("共有の文字列", sheet);
        Assert.Contains("二枚目", sheet);
        Assert.Contains("12345", sheet);
        Assert.DoesNotContain("0", sheet.Replace("12345", string.Empty)); // a shared-string index is not text
        Assert.Contains("話す内容", slides);
        Assert.True(slides.IndexOf("二枚目", StringComparison.Ordinal) < slides.IndexOf("十枚目", StringComparison.Ordinal));
    }

    [Fact]
    public void Pdf_ReadsEveryPage_BrokenFilesGiveNull()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(PageSize.A4).AddText("Quarterly budget", 12, new UglyToad.PdfPig.Core.PdfPoint(50, 700), font);
        builder.AddPage(PageSize.A4).AddText("Second page minutes", 12, new UglyToad.PdfPig.Core.PdfPoint(50, 700), font);
        string pdf = Path.Combine(_dir, "d.pdf");
        File.WriteAllBytes(pdf, builder.Build());
        string broken = Path.Combine(_dir, "broken.pdf");
        File.WriteAllText(broken, "%PDF-1.7 not really");
        string brokenDocx = Path.Combine(_dir, "broken.docx");
        File.WriteAllText(brokenDocx, "not a zip");

        string text = ContentMatch.Fold(DocumentText.Read(pdf)!);

        Assert.Contains("quarterlybudget", text);
        Assert.Contains("secondpageminutes", text);
        Assert.Null(DocumentText.Read(broken));
        Assert.Null(DocumentText.Read(brokenDocx));
        Assert.Null(DocumentText.Read(Path.Combine(_dir, "missing.pdf")));
    }

    [Fact]
    public void Fold_IgnoresCaseWidthKanaAndWhiteSpace()
    {
        string text = ContentMatch.Fold("ＲＥＡＤＭＥ の カイギ 資\n料");

        Assert.True(ContentMatch.Matches(text, ContentMatch.Terms("readme かいぎ資料")));
        Assert.False(ContentMatch.Matches(text, ContentMatch.Terms("readme 予算")));
        Assert.False(ContentMatch.Matches(text, ContentMatch.Terms("   ")));
    }

    private string Zip(string name, params (string Entry, string Xml)[] parts)
    {
        string path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entry, xml) in parts)
        {
            using var stream = zip.CreateEntry(entry).Open();
            stream.Write(Encoding.UTF8.GetBytes(xml));
        }

        return path;
    }
}
