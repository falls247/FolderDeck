using FolderDeck.Core.Listing;
using Xunit;

namespace FolderDeck.Core.Tests;

public class GifCanvasTests
{
    private const int Red = unchecked((int)0xFFFF0000);
    private const int Blue = unchecked((int)0xFF0000FF);
    private const int Clear = 0;

    [Fact]
    public void Draw_PlacesTheFrame_TransparentPixelsKeepWhatIsUnder()
    {
        var canvas = new GifCanvas(3, 2);
        canvas.Draw([Red, Red, Red, Red, Red, Red], 0, 0, 3, 2, GifDisposal.Keep);
        int[] whole = canvas.Draw([Blue, Clear], 1, 1, 2, 1, GifDisposal.Keep); // at (1,1); its second pixel is transparent

        Assert.Equal([Red, Red, Red, Red, Blue, Red], whole);
    }

    [Fact]
    public void Disposal_Background_ClearsTheArea_Previous_RestoresIt()
    {
        var canvas = new GifCanvas(2, 1);
        canvas.Draw([Red, Red], 0, 0, 2, 1, GifDisposal.Keep);
        canvas.Draw([Blue], 0, 0, 1, 1, GifDisposal.Previous);
        Assert.Equal([Red, Red], canvas.Draw([Clear], 1, 0, 1, 1, GifDisposal.Background)); // blue gone: red back under it

        // the last frame asked for its area (1,0) to be cleared; a part outside the canvas is cut off
        Assert.Equal([Red, Clear], canvas.Draw([Blue, Blue], 2, 0, 2, 1, GifDisposal.Keep));
    }

    [Theory]
    [InlineData(0, 100)] // 0 and 1 mean "as fast as possible": shown 0.1 s, as browsers do
    [InlineData(1, 100)]
    [InlineData(2, 20)]
    [InlineData(50, 500)]
    public void DelayOf(int centiseconds, int milliseconds)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), GifCanvas.DelayOf(centiseconds));
    }

    [Fact]
    public void Fits_AnimatedOnly_WithinTheMemoryAndFrameLimits()
    {
        Assert.False(GifCanvas.Fits(100, 100, 1)); // a still GIF stays as it is
        Assert.True(GifCanvas.Fits(480, 270, 300));
        Assert.False(GifCanvas.Fits(4000, 4000, 10)); // 640 MB composed
        Assert.False(GifCanvas.Fits(10, 10, GifCanvas.MaxFrames + 1));
    }
}
