using FolderDeck.Core.Selection;

namespace FolderDeck.Core.Tests;

public class TypeAheadTests
{
    private static void Is(TypeAheadAction action, string text, TypeAheadStep step)
    {
        Assert.Equal(action, step.Action);
        Assert.Equal(text, step.Text);
    }

    private static void IsNone(TypeAheadStep step) => Assert.Equal(TypeAheadAction.None, step.Action);

    [Fact]
    public void Decide_FirstCharacterJumps_SpaceAloneOrControlDoesNothing_APauseStartsAnew()
    {
        Is(TypeAheadAction.Jump, "a", TypeAhead.Decide("", "a", 0));
        IsNone(TypeAhead.Decide("", " ", 0));
        IsNone(TypeAhead.Decide("", "　", 0));
        IsNone(TypeAhead.Decide("a", "\r", 10));
        IsNone(TypeAhead.Decide("", "", 0));
        Is(TypeAheadAction.Jump, "c", TypeAhead.Decide("ab", "c", TypeAhead.BurstMs + 1));
    }

    [Fact]
    public void Decide_ASecondDifferentCharacterInTheBurstSearchesTheWholeBuffer()
    {
        Is(TypeAheadAction.Search, "ab", TypeAhead.Decide("a", "b", 500));
        Is(TypeAheadAction.Search, "ab", TypeAhead.Decide("a", "b", TypeAhead.BurstMs)); // the boundary is inside
        Is(TypeAheadAction.Jump, "a ", TypeAhead.Decide("a", " ", 10));
        Is(TypeAheadAction.Search, "a b", TypeAhead.Decide("a ", "b", 10));
        Is(TypeAheadAction.Jump, "a　", TypeAhead.Decide("a", "　", 10));
    }

    [Fact]
    public void Decide_TheSameLetterRepeatedKeepsCycling_UntilAnotherFollows()
    {
        Is(TypeAheadAction.Jump, "ss", TypeAhead.Decide("s", "s", 10));
        Is(TypeAheadAction.Jump, "sss", TypeAhead.Decide("ss", "s", 10));
        Is(TypeAheadAction.Search, "ssa", TypeAhead.Decide("ss", "a", 10));
        Is(TypeAheadAction.Jump, "11", TypeAhead.Decide("1", "1", 10));
        Is(TypeAheadAction.Search, "sS", TypeAhead.Decide("s", "S", 10)); // ordinal, as FindByPrefix's fallback
    }

    [Fact]
    public void Decide_CommittedJapaneseSearchesAtOnce_DirectLettersDoNot()
    {
        Is(TypeAheadAction.Search, "会", TypeAhead.Decide("", "会", 0));
        Is(TypeAheadAction.Search, "かいぎ", TypeAhead.Decide("", "かいぎ", 0));
        Is(TypeAheadAction.Search, "a会議", TypeAhead.Decide("a", "会議", 10));
        Is(TypeAheadAction.Search, "あ", TypeAhead.Decide("abc", "あ", 5000));
        Is(TypeAheadAction.Search, "ａ", TypeAhead.Decide("", "ａ", 0)); // full-width alphanumeric mode
        Is(TypeAheadAction.Search, "ｶ", TypeAhead.Decide("", "ｶ", 0));
        Is(TypeAheadAction.Search, "会議", TypeAhead.Decide("", "　会議", 0));
        Is(TypeAheadAction.Jump, "é", TypeAhead.Decide("", "é", 0));
        Assert.False(TypeAhead.IsImeText("　"));
    }
}
