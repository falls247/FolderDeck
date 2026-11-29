using FolderDeck.Core.Listing;

namespace FolderDeck.Core.Tests;

public class TextFindTests
{
    [Fact]
    public void Next_FindsForwardAndBackward_FoldsCaseWidthAndKana_WithoutWrapping()
    {
        string[] lines = ["see README first", "", "ｒｅａｄｍｅ and readme", "かいぎ", "ガイド"];
        TextMatch? Find(string query, TextMatch? from = null, bool backward = false, int start = 0, int end = int.MaxValue) =>
            TextFind.Next(lines, query, from, backward, start, end);

        // forward from the start, then each next match after the previous one (never overlapping), then none
        var first = Find("readme");
        Assert.Equal(new TextMatch(0, 4, 6), first);
        var second = Find("readme", first);
        Assert.Equal(new TextMatch(2, 0, 6), second); // full width counts
        var third = Find("readme", second);
        Assert.Equal(new TextMatch(2, 11, 6), third);
        Assert.Null(Find("readme", third)); // no wrapping: the caller starts again from the top

        // backward: before the match's start, and from the end without one
        Assert.Equal(second, Find("README", third, backward: true));
        Assert.Equal(first, Find("README", second, backward: true));
        Assert.Null(Find("README", first, backward: true));
        Assert.Equal(third, Find("readme", backward: true));

        // the range: only lines startLine..endLine (exclusive), and a from before the range starts at its edge
        Assert.Equal(second, Find("readme", first, start: 1, end: 3));
        Assert.Null(Find("readme", start: 3));
        Assert.Null(Find("readme", third, start: 0, end: 2)); // from past the end, going forward

        // kana and width folding as in the name search; the length is the one in the line
        Assert.Equal(new TextMatch(3, 0, 3), Find("カイギ"));
        Assert.Equal(new TextMatch(4, 0, 1), Find("ｶﾞ")); // two half-width characters find one ガ

        // spaces are part of the query; an empty query finds nothing
        Assert.Equal(new TextMatch(0, 3, 7), Find(" readme"));
        Assert.Null(Find("readmefirst"));
        Assert.Null(Find(""));
    }
}
