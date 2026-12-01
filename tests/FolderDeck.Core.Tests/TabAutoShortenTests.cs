using FolderDeck.Core.Layout;

namespace FolderDeck.Core.Tests;

public class TabAutoShortenTests
{
    private const double Hysteresis = 24;

    // Savings: A 60, B 100, C 40, shown 0 (cannot), D 100 (as B: the left one first), E 0 (no wider in full).
    private static readonly TabFit[] Strip =
    [
        new(160, 100, true),
        new(200, 100, true),
        new(140, 100, true),
        new(180, 180, false),
        new(200, 100, true),
        new(90, 90, true),
    ];

    private const double Total = 970;

    private static bool[] Pick(double room, int before = 0) => TabAutoShorten.Pick(Strip, room, before, Hysteresis);

    [Fact]
    public void WhenTheTabsFit_NoneIsShortened_AndWhenTheyDoNot_TheLargestSavingGoesFirstUntilTheyFit()
    {
        Assert.All(Pick(Total), Assert.False);
        Assert.Equal([false, true, false, false, false, false], Pick(Total - 50)); // B (100, left of D) is enough
        Assert.Equal([false, true, false, false, true, false], Pick(Total - 150)); // then D
        Assert.Equal([true, true, false, false, true, false], Pick(Total - 210)); // then A (60); C, the shown tab and E untouched
    }

    [Fact]
    public void WhenEvenAllShortenedDoNotFit_AllThatCanAreShortened()
    {
        Assert.Equal([true, true, true, false, true, false], Pick(100));
    }

    [Fact]
    public void FewerAreShortenedOnlyWithRoomToSpare_AndNeverMoreThanBefore()
    {
        // B and D are shortened; the room grows until B alone would do.
        double oneIsEnough = Total - 100;
        Assert.Equal([false, true, false, false, true, false], Pick(oneIsEnough, before: 2)); // not yet: within the hysteresis
        Assert.Equal([false, true, false, false, false, false], Pick(oneIsEnough + Hysteresis + 1, before: 2));

        // Needing more is at once.
        Assert.Equal([true, true, false, false, true, false], Pick(Total - 201, before: 2));

        // Savings 100, 10, 10: one is enough, the room less the hysteresis would need all three; two were
        // shortened: still two (fewer only once there is room to spare, and never more than before).
        TabFit[] small = [new(200, 100, true), new(110, 100, true), new(110, 100, true)];
        Assert.Equal([true, true, false], TabAutoShorten.Pick(small, 330, 2, Hysteresis));
        Assert.Equal([true, false, false], TabAutoShorten.Pick(small, 330, 0, Hysteresis));
    }
}
