namespace FolderDeck.Core.Layout;

/// <summary>
/// Which hidden screens let go of their cards (設定 hidden_tabs_memory_mb): the cards of a kept
/// screen hold their thumbnails, and those the memory cache has let go of weigh only on that
/// screen. Over the limit, the screens hidden longest ago go first, until the rest fits. The
/// screen shown is never among them (the caller does not pass it).
/// </summary>
public static class HiddenScreenBudget
{
    /// <param name="outsideBytes">
    /// For each kept screen, hidden longest ago first: the bytes its cards hold outside the cache,
    /// or null for one that let go of its cards already (it holds nothing and is skipped).
    /// </param>
    /// <param name="limitBytes">The most the kept screens may hold outside the cache together.</param>
    /// <returns>The positions of the screens to let go, in that order.</returns>
    public static List<int> ToRelease(IReadOnlyList<long?> outsideBytes, long limitBytes)
    {
        long total = 0;
        foreach (long? bytes in outsideBytes)
        {
            total += bytes ?? 0;
        }

        var picked = new List<int>();
        for (int i = 0; i < outsideBytes.Count && total > limitBytes; i++)
        {
            if (outsideBytes[i] is > 0 and { } bytes)
            {
                picked.Add(i); // one that holds nothing outside the cache would free nothing: kept
                total -= bytes;
            }
        }

        return picked;
    }
}
