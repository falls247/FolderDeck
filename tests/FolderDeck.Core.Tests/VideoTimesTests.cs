using FolderDeck.Core.Listing;
using Xunit;

namespace FolderDeck.Core.Tests;

public class VideoTimesTests
{
    [Theory]
    [InlineData(0, 30, "0:00")]
    [InlineData(9.99, 30, "0:09")] // cut, not rounded: the position never shows the length early
    [InlineData(75, 600, "1:15")]
    [InlineData(3599, 3599, "59:59")]
    [InlineData(65, 3600, "0:01:05")] // a video of an hour or more: the position lines up with the length
    [InlineData(3725, 7200, "1:02:05")]
    [InlineData(-3, 30, "0:00")]
    public void Format(double seconds, double lengthSeconds, string expected)
    {
        Assert.Equal(expected, VideoTimes.Format(TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(lengthSeconds)));
    }
}
