using FolderDeck.Core.Text;

namespace FolderDeck.Core.Tests;

public class TabTitlesTests
{
    [Theory]
    [InlineData("Documents", 4, "Docu")]
    [InlineData("Doc", 4, "Doc")] // shorter: whole, no 「…」
    [InlineData("ドキュメント", 3, "ドキュ")]
    [InlineData("My Documents", 3, "My")] // the cut's trailing space goes
    [InlineData("", 4, "")]
    public void Abbreviate_TakesTheFirstCharacters_ShorterTitlesWhole_TrailingSpaceTrimmed(string title, int length, string expected)
    {
        Assert.Equal(expected, TabTitles.Abbreviate(title, length));
    }

    [Theory]
    [InlineData("\U00020BB7野家", 2, "\U00020BB7野")] // a surrogate pair is one character
    [InlineData("école", 1, "é")] // a letter with its combining mark
    [InlineData("\U0001F468‍\U0001F469‍\U0001F467x", 1, "\U0001F468‍\U0001F469‍\U0001F467")] // a ZWJ emoji sequence
    [InlineData("ガス", 1, "ガ")] // a combining voiced sound mark
    public void Abbreviate_CountsTextElements(string title, int length, string expected)
    {
        Assert.Equal(expected, TabTitles.Abbreviate(title, length));
    }

    [Fact]
    public void ZeroOrLess_IsEmpty_AndJoinGroupSeparatesWithBars()
    {
        Assert.Equal("", TabTitles.Abbreviate("Docs", 0)); // the icon only
        Assert.Equal("", TabTitles.Abbreviate("Docs", -1));
        Assert.Equal("Doc | Pic | Mus", TabTitles.JoinGroup(["Documents", "Pictures", "Music"], 3));
        Assert.Equal("", TabTitles.JoinGroup(["Documents", "Pictures"], 0));
    }
}
