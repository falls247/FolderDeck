namespace FolderDeck.Core.Layout;

/// <summary>
/// One tab of the strip for 自動タブ短縮 (DIP, its margins included): its width with its whole name and
/// shortened. A tab that 自動タブ短縮 does not change (the shown one, one on screen, one shortened by hand,
/// a collapsed group) has <see cref="CanShorten"/> false and its width as it is in both.
/// </summary>
public readonly record struct TabFit(double Full, double Short, bool CanShorten)
{
    /// <summary>What shortening the tab saves (0 for a tab that cannot be shortened or is no wider in full).</summary>
    public double Saving => CanShorten ? Math.Max(0, Full - Short) : 0;
}

/// <summary>
/// Which tabs 自動タブ短縮 (<see cref="Stores.AppSettings.AutoShortenTabs"/>) shortens: none while the strip
/// fits; otherwise the tabs that can be, the one that saves the most first (the left one first among
/// equals), until the rest fits (all of them when even that does not fit). The widths do not depend on
/// what is shortened now, and the order is fixed, so the answer is always the first k tabs of that order
/// and depends only on the room: shortening more happens at once, shortening fewer than before only once
/// the room exceeds the need by the hysteresis (no back and forth while the window is resized at the
/// boundary), and never more than before because of the hysteresis.
/// </summary>
public static class TabAutoShorten
{
    /// <summary>Layout rounding: a strip within this of the room fits.</summary>
    private const double Tolerance = 0.5;

    /// <param name="tabs">The strip's tabs, left to right.</param>
    /// <param name="room">The width the tabs may take.</param>
    /// <param name="shortenedBefore">How many of the tabs that can be shortened are shortened now.</param>
    /// <param name="hysteresis">The room beyond the need that shortening fewer than <paramref name="shortenedBefore"/> waits for.</param>
    /// <returns>For each tab: shorten it.</returns>
    public static bool[] Pick(IReadOnlyList<TabFit> tabs, double room, int shortenedBefore, double hysteresis)
    {
        var order = Enumerable.Range(0, tabs.Count)
            .Where(i => tabs[i].Saving > 0)
            .OrderByDescending(i => tabs[i].Saving)
            .ThenBy(i => i)
            .ToList();
        int need = Needed(tabs, order, room);
        int count = need >= shortenedBefore
            ? need // more (or as many) at once
            : Math.Min(Needed(tabs, order, room - hysteresis), shortenedBefore); // fewer only with room to spare, never more
        var result = new bool[tabs.Count];
        for (int k = 0; k < count; k++)
        {
            result[order[k]] = true;
        }

        return result;
    }

    /// <summary>How many tabs of <paramref name="order"/>, from its start, have to be shortened for the strip to fit <paramref name="room"/>.</summary>
    private static int Needed(IReadOnlyList<TabFit> tabs, List<int> order, double room)
    {
        double total = tabs.Sum(t => t.Full);
        int count = 0;
        foreach (int i in order)
        {
            if (total <= room + Tolerance)
            {
                break;
            }

            total -= tabs[i].Saving;
            count++;
        }

        return count;
    }
}
