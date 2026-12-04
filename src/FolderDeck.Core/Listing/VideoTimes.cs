namespace FolderDeck.Core.Listing;

/// <summary>Times of a video's preview (its position and length beside the bar, and the length on the info line).</summary>
public static class VideoTimes
{
    /// <summary>
    /// <paramref name="time"/> as <c>m:ss</c>, or <c>h:mm:ss</c> when <paramref name="length"/> (the video's) reaches an hour,
    /// so that the position and the length line up while it plays. Negative times count as 0; seconds are cut, not rounded
    /// (the position never shows the length before the end).
    /// </summary>
    public static string Format(TimeSpan time, TimeSpan length)
    {
        long seconds = Math.Max(0, (long)Math.Floor(time.TotalSeconds));
        long h = seconds / 3600;
        long m = seconds / 60 % 60;
        long s = seconds % 60;
        return length.TotalHours >= 1 || h > 0 ? $"{h}:{m:00}:{s:00}" : $"{seconds / 60}:{s:00}";
    }
}
