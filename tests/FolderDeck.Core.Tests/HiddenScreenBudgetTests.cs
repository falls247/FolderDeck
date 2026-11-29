using FolderDeck.Core.Layout;

namespace FolderDeck.Core.Tests;

public class HiddenScreenBudgetTests
{
    [Fact]
    public void OverTheLimit_ScreensHiddenLongestAgoGoFirst_UntilTheRestFits()
    {
        // 50 + 0 + 80 + released + 40 = 170 over 100: the first goes (120 left), the second holds
        // nothing beyond the cache and stays, the third goes (40 left).
        var picked = HiddenScreenBudget.ToRelease([50, 0, 80, null, 40], 100);

        Assert.Equal([0, 2], picked);
    }

    [Fact]
    public void WithinTheLimit_NoneGoes_AndAZeroLimitLetsGoOfAllThatHoldAnything()
    {
        Assert.Empty(HiddenScreenBudget.ToRelease([30, 70], 100));
        Assert.Equal([1], HiddenScreenBudget.ToRelease([0, 1, null], 0));
    }
}
