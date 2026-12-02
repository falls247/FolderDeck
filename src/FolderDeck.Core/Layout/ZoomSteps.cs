namespace FolderDeck.Core.Layout;

/// <summary>
/// The zoom levels the preview's wheel steps through (Ctrl + wheel on text and a rendered Markdown
/// file, the wheel on a picture). Fixed levels rather than a factor per notch: multiplying by 1.25
/// from a clamped end (0.5 → 0.625 → 0.78 → 0.98) never came back to exactly 100 %.
/// </summary>
public static class ZoomSteps
{
    /// <summary>The levels, in order; 1 (100 %) is one of them.</summary>
    public static readonly IReadOnlyList<double> Levels =
        [0.5, 0.67, 0.75, 0.8, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2, 2.5, 3, 4, 5, 6, 8];

    private const double Tolerance = 0.001;

    /// <summary>
    /// The level after <paramref name="current"/> (<paramref name="up"/>: the next larger one, else the
    /// next smaller one) within <paramref name="min"/>…<paramref name="max"/>; <paramref name="current"/>
    /// itself when there is none that way. A value between levels goes to the neighbouring level.
    /// </summary>
    public static double Next(double current, bool up, double min, double max)
    {
        if (up)
        {
            foreach (double level in Levels)
            {
                if (level > current + Tolerance)
                {
                    return level <= max + Tolerance ? level : current;
                }
            }

            return current;
        }

        for (int i = Levels.Count - 1; i >= 0; i--)
        {
            if (Levels[i] < current - Tolerance)
            {
                return Levels[i] >= min - Tolerance ? Levels[i] : current;
            }
        }

        return current;
    }
}
