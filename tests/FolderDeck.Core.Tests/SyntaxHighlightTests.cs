using FolderDeck.Core.Listing;

namespace FolderDeck.Core.Tests;

public class SyntaxHighlightTests
{
    /// <summary>The coloured parts of each line as (text, kind), the state carried from line to line.</summary>
    private static List<(string Text, SyntaxKind Kind)>[] Colour(SyntaxLanguage language, params string[] lines)
    {
        var state = default(LexState);
        return lines.Select(line => SyntaxHighlight.Tokenize(line, language, ref state)
            .Select(span => (line.Substring(span.Start, span.Length), span.Kind)).ToList()).ToArray();
    }

    [Fact]
    public void LanguageOf_MapsExtensions_AndJsonLinesIsAPreviewableText()
    {
        Assert.Equal(SyntaxLanguage.Json, SyntaxHighlight.LanguageOf(@"C:\a\data.JSONL"));
        Assert.Equal(SyntaxLanguage.Markup, SyntaxHighlight.LanguageOf("index.html"));
        Assert.Equal(SyntaxLanguage.Yaml, SyntaxHighlight.LanguageOf("ci.yml"));
        Assert.Equal(SyntaxLanguage.Hash, SyntaxHighlight.LanguageOf("Dockerfile"));
        Assert.Equal(SyntaxLanguage.None, SyntaxHighlight.LanguageOf("notes.txt"));
        Assert.Equal(PreviewKind.Text, PreviewKinds.KindOf("data.jsonl"));
    }

    [Fact]
    public void Json_KeysStringsNumbersAndLiterals()
    {
        var line = Colour(SyntaxLanguage.Json, """{"id": -12.5e3, "name": "a \"b\"", "ok": true, "x": null}""")[0];
        Assert.Equal(
            [("\"id\"", SyntaxKind.Key), ("-12.5e3", SyntaxKind.Number), ("\"name\"", SyntaxKind.Key), ("\"a \\\"b\\\"\"", SyntaxKind.String),
             ("\"ok\"", SyntaxKind.Key), ("true", SyntaxKind.Keyword), ("\"x\"", SyntaxKind.Key), ("null", SyntaxKind.Keyword)],
            line);
    }

    [Fact]
    public void Log_DatesTimesAndLevels_NotPlainNumbers()
    {
        var line = Colour(SyntaxLanguage.Log, "2026-12-01 10:00:00.123 ERROR Boom: NullReferenceException id=123456789 WARN 20261201 info")[0];
        Assert.Equal(
            [("2026-12-01", SyntaxKind.Date), ("10:00:00.123", SyntaxKind.Date), ("ERROR", SyntaxKind.Error), ("NullReferenceException", SyntaxKind.Error),
             ("WARN", SyntaxKind.Warning), ("20261201", SyntaxKind.Date), ("info", SyntaxKind.Meta)],
            line);
        Assert.Empty(Colour(SyntaxLanguage.Log, "build 20261399 and 123")[0]); // not a date: month 13
    }

    [Fact]
    public void MultiLineConstructs_CarryOverToTheNextLines()
    {
        var html = Colour(SyntaxLanguage.Markup, "<p class=\"a\"><!-- open", "still -->", "<img", "  src='x.png' />");
        Assert.Equal([("<p", SyntaxKind.Tag), ("class", SyntaxKind.Attribute), ("\"a\"", SyntaxKind.String), (">", SyntaxKind.Tag), ("<!-- open", SyntaxKind.Comment)], html[0]);
        Assert.Equal([("still -->", SyntaxKind.Comment)], html[1]);
        Assert.Equal([("src", SyntaxKind.Attribute), ("'x.png'", SyntaxKind.String), ("/>", SyntaxKind.Tag)], html[3]); // the tag went on

        var toml = Colour(SyntaxLanguage.Toml, "[server]", "text = \"\"\"a", "b\"\"\" # c", "port = 8080");
        Assert.Equal([("[server]", SyntaxKind.Heading)], toml[0]);
        Assert.Equal([("b\"\"\"", SyntaxKind.String), ("# c", SyntaxKind.Comment)], toml[2]);
        Assert.Equal([("port", SyntaxKind.Key), ("8080", SyntaxKind.Number)], toml[3]);

        var md = Colour(SyntaxLanguage.Markdown, "# Title", "```json", "# not a heading", "```", "- [x] **done** `code`");
        Assert.Equal([("# Title", SyntaxKind.Heading)], md[0]);
        Assert.Equal([("# not a heading", SyntaxKind.Code)], md[2]);
        Assert.Equal([("- [x]", SyntaxKind.Keyword), ("**done**", SyntaxKind.Emphasis), ("`code`", SyntaxKind.Code)], md[4]);

        var cs = Colour(SyntaxLanguage.CLike, "int a = 1; /* x", "y */ return a;");
        Assert.Equal([("int", SyntaxKind.Keyword), ("1", SyntaxKind.Number), ("/* x", SyntaxKind.Comment)], cs[0]);
        Assert.Equal([("y */", SyntaxKind.Comment), ("return", SyntaxKind.Keyword)], cs[1]);
    }

    [Fact]
    public void YamlAndDiff_KeysValuesBlockScalarsAndChanges()
    {
        var yaml = Colour(SyntaxLanguage.Yaml, "name: build # ci", "on: true", "run: |", "  echo: hi", "steps:", "  - id: 3");
        Assert.Equal([("name", SyntaxKind.Key), ("build", SyntaxKind.String), ("# ci", SyntaxKind.Comment)], yaml[0]);
        Assert.Equal([("on", SyntaxKind.Key), ("true", SyntaxKind.Keyword)], yaml[1]);
        Assert.Equal([("echo: hi", SyntaxKind.String)], yaml[3]); // inside the block scalar: not a key
        Assert.Equal([("steps", SyntaxKind.Key)], yaml[4]); // back to the mapping
        Assert.Equal([("-", SyntaxKind.Keyword), ("id", SyntaxKind.Key), ("3", SyntaxKind.Number)], yaml[5]);

        var diff = Colour(SyntaxLanguage.Diff, "--- a/x", "@@ -1 +1 @@", "-old", "+new", " same");
        Assert.Equal([SyntaxKind.Heading, SyntaxKind.Meta, SyntaxKind.Deleted, SyntaxKind.Inserted], diff.Take(4).Select(line => line.Single().Kind));
        Assert.Empty(diff[4]);
    }
}
