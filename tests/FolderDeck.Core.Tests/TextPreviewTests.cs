using System.Text;
using FolderDeck.Core.Listing;

namespace FolderDeck.Core.Tests;

public sealed class TextPreviewTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fd-text-" + Guid.NewGuid().ToString("N"));

    public TextPreviewTests()
    {
        Directory.CreateDirectory(_dir);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private static Encoding ShiftJis => Encoding.GetEncoding(932);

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
    public void CardText_skips_leading_and_trailing_blank_lines_and_keeps_at_most_the_limit()
    {
        var excerpt = new TextExcerpt(["", "  ", "@echo off", "", "set A=1", "echo %A%", "", ""], false, "UTF-8");
        Assert.Equal("@echo off\n\nset A=1", excerpt.CardText(3));
        Assert.Equal("@echo off\n\nset A=1\necho %A%", excerpt.CardText(40));
        Assert.Null(new TextExcerpt(["", " \t"], false, "UTF-8").CardText(40)); // nothing to draw: the card keeps its icon
    }

    [Fact]
    public void Utf8_with_bom()
    {
        var excerpt = TextPreview.Read(Write("bom.txt", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("héllo\r\nworld\n")]));

        Assert.NotNull(excerpt);
        Assert.Equal(["héllo", "world"], excerpt.Lines);
        Assert.Equal("UTF-8", excerpt.EncodingName);
        Assert.False(excerpt.Truncated);
    }

    [Fact]
    public void Utf8_japanese_without_bom()
    {
        var excerpt = TextPreview.Read(Write("ja.md", Encoding.UTF8.GetBytes("# 日本語のメモ\n\n本文です。\r最後")));

        Assert.NotNull(excerpt);
        Assert.Equal(["# 日本語のメモ", string.Empty, "本文です。", "最後"], excerpt.Lines);
        Assert.Equal("UTF-8", excerpt.EncodingName);
    }

    [Fact]
    public void Utf16_with_bom_little_and_big_endian()
    {
        var le = TextPreview.Read(Write("le.reg", [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("テスト\r\nline2")]));
        Assert.NotNull(le);
        Assert.Equal(["テスト", "line2"], le.Lines);
        Assert.Equal("UTF-16 LE", le.EncodingName);

        var be = TextPreview.Read(Write("be.txt", [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes("ビッグ\nエンディアン")]));
        Assert.NotNull(be);
        Assert.Equal(["ビッグ", "エンディアン"], be.Lines);
        Assert.Equal("UTF-16 BE", be.EncodingName);
    }

    [Fact]
    public void Shift_jis_japanese()
    {
        var excerpt = TextPreview.Read(Write("sjis.txt", ShiftJis.GetBytes("日本語テキスト\r\n二行目：ｶﾀｶﾅ")));

        Assert.NotNull(excerpt);
        Assert.Equal(["日本語テキスト", "二行目：ｶﾀｶﾅ"], excerpt.Lines);
        Assert.Equal("Shift_JIS", excerpt.EncodingName);
    }

    [Fact]
    public void Binary_content_gives_null()
    {
        Assert.Null(TextPreview.Read(Write("nul.log", [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0x41, 0x42])));

        byte[] controls = [.. Enumerable.Range(0, 200).Select(i => (byte)(i % 2 == 0 ? 0x01 : 0x41))];
        Assert.Null(TextPreview.Read(Write("controls.txt", controls)));

        Assert.Null(TextPreview.Read(Write("utf16nul.txt", [0xFF, 0xFE, 0x41, 0x00, 0x00, 0x00, 0x42, 0x00])));
    }

    [Fact]
    public void Escape_sequences_and_a_few_controls_are_still_text()
    {
        var excerpt = TextPreview.Read(Write("color.log", Encoding.UTF8.GetBytes("\u001b[32mOK\u001b[0m done\fnext\n")));

        Assert.NotNull(excerpt);
        Assert.Equal(["[32mOK[0m donenext"], excerpt.Lines);
    }

    [Fact]
    public void Tabs_expand_and_long_lines_are_cut()
    {
        string longLine = new('x', TextPreview.MaxLineChars + 100);
        var excerpt = TextPreview.Read(Write("code.cs", Encoding.UTF8.GetBytes("a\tb\n\tx\nabcd\te\n" + longLine)));

        Assert.NotNull(excerpt);
        Assert.Equal("a   b", excerpt.Lines[0]);
        Assert.Equal("    x", excerpt.Lines[1]);
        Assert.Equal("abcd    e", excerpt.Lines[2]);
        Assert.Equal(new string('x', TextPreview.MaxLineChars) + "…", excerpt.Lines[3]);
    }

    [Fact]
    public void Line_limit()
    {
        string text = string.Join("\n", Enumerable.Range(1, 100).Select(i => "line " + i));

        var excerpt = TextPreview.Read(Write("many.txt", Encoding.UTF8.GetBytes(text)), maxLines: 10);

        Assert.NotNull(excerpt);
        Assert.True(excerpt.Truncated);
        Assert.Equal(10, excerpt.Lines.Count);
        Assert.Equal("line 10", excerpt.Lines[^1]);

        var exact = TextPreview.Read(Write("ten.txt", Encoding.UTF8.GetBytes(string.Join("\n", Enumerable.Range(1, 10)) + "\n")), maxLines: 10);
        Assert.NotNull(exact);
        Assert.False(exact.Truncated);
        Assert.Equal(10, exact.Lines.Count);
    }

    [Fact]
    public void Byte_limit_never_splits_a_character()
    {
        // 10 ASCII bytes + あ (3 bytes each): 17 bytes end one byte into the third あ.
        var utf8 = TextPreview.Read(Write("cut.txt", Encoding.UTF8.GetBytes("abcdefghij" + "あいうえお")), maxBytes: 17);
        Assert.NotNull(utf8);
        Assert.True(utf8.Truncated);
        Assert.Equal("UTF-8", utf8.EncodingName);
        Assert.Equal(["abcdefghijあい"], utf8.Lines);

        // Shift_JIS: 4 + 11 bytes, then the lead byte of あ at the cut.
        var sjis = TextPreview.Read(Write("cut-sjis.txt", ShiftJis.GetBytes("日本abcdefghijkあいう")), maxBytes: 16);
        Assert.NotNull(sjis);
        Assert.True(sjis.Truncated);
        Assert.Equal("Shift_JIS", sjis.EncodingName);
        Assert.Equal(["日本abcdefghijk"], sjis.Lines);

        // UTF-16: a surrogate pair cut in half is dropped.
        byte[] emoji = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(new string('a', 6) + "😀b")];
        var utf16 = TextPreview.Read(Write("cut-16.txt", emoji), maxBytes: 16);
        Assert.NotNull(utf16);
        Assert.Equal(["aaaaaa"], utf16.Lines);
        Assert.DoesNotContain('�', utf16.Lines[0]);
    }

    [Fact]
    public void Empty_missing_and_shared_files()
    {
        var empty = TextPreview.Read(Write("empty.txt", []));
        Assert.NotNull(empty);
        Assert.True(empty.IsEmpty);
        Assert.False(empty.Truncated);

        Assert.Null(TextPreview.Read(Path.Combine(_dir, "missing.txt")));

        string log = Write("app.log", Encoding.UTF8.GetBytes("first\nsecond\n"));
        using var writer = new FileStream(log, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        Assert.Equal(["first", "second"], TextPreview.Read(log)!.Lines);
    }

    [Fact]
    public void Cloud_only_files_are_not_read()
    {
        string path = Write("cloud.txt", Encoding.UTF8.GetBytes("only in the cloud\n"));
        File.SetAttributes(path, FileAttributes.Archive | FileAttributes.Offline);
        try
        {
            Assert.Null(TextPreview.Read(path));
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }

        Assert.Equal(["only in the cloud"], TextPreview.Read(path)!.Lines);
    }

    [Fact]
    public void Line_count_of_a_whole_file_is_exact_and_counts_every_kind_of_break()
    {
        // CR LF, LF, a lone CR, and a last line without a break: 4 lines, beyond the 2 shown.
        var excerpt = TextPreview.Read(Write("breaks.txt", Encoding.UTF8.GetBytes("a\r\nb\nc\rd")), maxLines: 2);

        Assert.NotNull(excerpt);
        Assert.Equal(4, excerpt.LineCount);
        Assert.True(excerpt.LineCountComplete);
        Assert.Equal("4 行", excerpt.LineCountText);
    }

    [Fact]
    public void Line_count_of_a_file_longer_than_the_bytes_read_is_a_lower_bound()
    {
        var excerpt = TextPreview.Read(Write("long.log", Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("line\n", 3000)))), maxBytes: 1000);

        Assert.NotNull(excerpt);
        Assert.False(excerpt.LineCountComplete);
        Assert.Equal(200, excerpt.LineCount); // 1000 bytes = 200 whole lines; the file goes on
        Assert.Equal("200 行以上", excerpt.LineCountText);
    }

    [Theory]
    [InlineData("utf-8 bom")]
    [InlineData("utf-8")]
    [InlineData("shift_jis")]
    [InlineData("ascii, then shift_jis")]
    [InlineData("utf-16 le")]
    [InlineData("utf-16 be")]
    public void Excerpt_and_chunks_join_to_the_whole_file(string coding)
    {
        // CR LF, LF, lone CRs, empty lines and characters of 2 to 4 bytes (😀 is not in Shift_JIS: "?").
        const string text = "first\r\nsecond\n\nthird\rあい😀 end\r\n\r\nlast but one\rlast";
        byte[] bytes = coding switch
        {
            "utf-8 bom" => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text)],
            "utf-8" => Encoding.UTF8.GetBytes(text),
            "shift_jis" => ShiftJis.GetBytes(text),
            // more ASCII than any excerpt below reads: the chunks find out it is Shift_JIS
            "ascii, then shift_jis" => [.. Encoding.ASCII.GetBytes("ascii 1\nascii 2\r\nascii 3\rascii four\n\nascii 6\r\nascii seven\n"), .. ShiftJis.GetBytes(text)],
            "utf-16 le" => [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(text)],
            _ => [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes(text)],
        };
        string path = Write("join.txt", bytes);
        var whole = TextPreview.Read(path, maxLines: int.MaxValue, maxBytes: bytes.Length)!.Lines;

        for (int maxBytes = 16; maxBytes <= 48; maxBytes++)
        {
            foreach (int chunkBytes in (int[])[16, 17, 19, 24, 33, 48])
            {
                var excerpt = TextPreview.Read(path, maxLines: 3, maxBytes: maxBytes);
                Assert.NotNull(excerpt);
                var lines = excerpt.Lines.ToList();
                if (excerpt.LastLineContinues)
                {
                    lines.RemoveAt(lines.Count - 1); // the first line read on is that line, whole
                }

                for (TextPosition? next = excerpt.Continuation; next is { } from;)
                {
                    var chunk = TextPreview.ReadFrom(path, from, chunkBytes);
                    Assert.NotNull(chunk);
                    lines.AddRange(chunk.Lines);
                    next = chunk.Next;
                }

                Assert.True(whole.SequenceEqual(lines), $"{coding}, excerpt {maxBytes} B, chunks {chunkBytes} B: {string.Join(" | ", lines)}");
            }
        }
    }

    [Fact]
    public void A_line_longer_than_a_chunk_is_cut_once_and_reading_goes_on()
    {
        string longLine = "a" + new string('あ', 1000); // 3001 bytes: past a chunk, and past what is read on before cutting
        string path = Write("one-line.json", Encoding.UTF8.GetBytes($"{longLine}\r\nnext\nlast"));

        var lines = new List<string>();
        int calls = 0;
        for (TextPosition? next = new TextPosition(0, TextCoding.AsciiSoFar); next is { } from;)
        {
            var chunk = TextPreview.ReadFrom(path, from, maxBytes: 64);
            Assert.NotNull(chunk);
            lines.AddRange(chunk.Lines);
            next = chunk.Next;
            Assert.True(++calls < 100);
        }

        Assert.Equal(["a" + new string('あ', TextPreview.MaxLineChars - 1) + "…", "next", "last"], lines);
        Assert.Equal(TextPreview.Read(path, maxLines: int.MaxValue)!.Lines, lines);
    }

    [Fact]
    public void Reading_stops_when_the_file_shrank_and_never_opens_cloud_only_files()
    {
        byte[] content = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("0123456789\n", 20)));
        string path = Write("shrink.log", content);
        var from = TextPreview.Read(path, maxLines: 10)!.Continuation!.Value;
        Assert.Equal(10, TextPreview.ReadFrom(path, from)!.Lines.Count);

        File.WriteAllBytes(path, Encoding.UTF8.GetBytes("short\n"));
        Assert.Null(TextPreview.ReadFrom(path, from));

        File.WriteAllBytes(path, content);
        File.SetAttributes(path, FileAttributes.Archive | FileAttributes.Offline);
        try
        {
            Assert.Null(TextPreview.ReadFrom(path, from));
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    public void Continuation_is_null_when_the_excerpt_is_the_whole_file_and_set_after_the_last_shown_line()
    {
        var small = TextPreview.Read(Write("small.txt", Encoding.UTF8.GetBytes("a\nb\n")));
        Assert.NotNull(small);
        Assert.Null(small.Continuation);

        // 61 lines of 9 bytes after a UTF-8 BOM: offsets count from the start of the file.
        string path = Write("61.txt", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(1, 61).Select(i => $"line {i:D2}\r\n")))]);
        var excerpt = TextPreview.Read(path);
        Assert.NotNull(excerpt);
        Assert.Equal(60, excerpt.Lines.Count);
        Assert.Equal(new TextPosition(3 + (60 * 9), TextCoding.Utf8), excerpt.Continuation);
        Assert.False(excerpt.LastLineContinues);

        // The bytes read stop inside the second line: it is read again from its start.
        var cut = TextPreview.Read(path, maxBytes: 3 + 9 + 4);
        Assert.NotNull(cut);
        Assert.Equal(["line 01", "line"], cut.Lines);
        Assert.Equal(new TextPosition(3 + 9, TextCoding.Utf8), cut.Continuation);
        Assert.True(cut.LastLineContinues);
    }

    private string Write(string name, byte[] bytes)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }
}
