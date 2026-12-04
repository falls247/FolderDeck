namespace FolderDeck.Core.Listing;

/// <summary>What a GIF frame asks to be done with its area before the next frame is drawn (<c>/grctlext/Disposal</c>).</summary>
public enum GifDisposal
{
    /// <summary>Not said: left as it is (as <see cref="Keep"/>).</summary>
    None = 0,

    /// <summary>Left as it is: the next frame draws over it.</summary>
    Keep = 1,

    /// <summary>Its area is cleared (to transparent, as browsers do) before the next frame.</summary>
    Background = 2,

    /// <summary>Its area goes back to what was there before it was drawn.</summary>
    Previous = 3,
}

/// <summary>
/// Composes the frames of an animated GIF into whole pictures (the GIF preview, 動画プレビューを有効化する): each frame
/// is a part of the logical screen drawn over what the previous frames and their disposal left. Pixels are 32-bit
/// BGRA as ints (alpha in the top byte); a fully transparent pixel of a frame leaves the pixel under it.
/// </summary>
public sealed class GifCanvas
{
    /// <summary>The most memory the composed frames of one GIF may take (width × height × 4 × frames): past it the GIF stays still.</summary>
    public const long MaxBytes = 160L * 1024 * 1024;

    /// <summary>The most frames played: past it the GIF stays still.</summary>
    public const int MaxFrames = 2000;

    private readonly int[] _pixels;
    private int[]? _saved;
    private (int Left, int Top, int Width, int Height, GifDisposal Disposal)? _last;

    public GifCanvas(int width, int height)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        _pixels = new int[Width * Height];
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Whether <paramref name="frames"/> composed frames of <paramref name="width"/> × <paramref name="height"/> fit the limits.</summary>
    public static bool Fits(int width, int height, int frames) =>
        frames is > 1 and <= MaxFrames && width > 0 && height > 0 && (long)width * height * 4 * frames <= MaxBytes;

    /// <summary>
    /// How long a frame is shown: its delay (<c>/grctlext/Delay</c>, 1/100 s), and 0.1 s for 0 or 1 (as browsers do:
    /// many GIFs say 0 and mean "as fast as you show it", which would spin a CPU).
    /// </summary>
    public static TimeSpan DelayOf(int centiseconds) => TimeSpan.FromMilliseconds(centiseconds <= 1 ? 100 : centiseconds * 10);

    /// <summary>
    /// Draws <paramref name="frame"/> (<paramref name="width"/> × <paramref name="height"/> pixels, row by row) at
    /// <paramref name="left"/>, <paramref name="top"/>, after doing what the previous frame's disposal asked, and
    /// returns a copy of the whole picture. The part outside the canvas is cut off.
    /// </summary>
    public int[] Draw(int[] frame, int left, int top, int width, int height, GifDisposal disposal)
    {
        DisposePrevious();
        if (disposal == GifDisposal.Previous)
        {
            _saved = (int[])_pixels.Clone();
        }

        for (int y = 0; y < height; y++)
        {
            int cy = top + y;
            if (cy < 0 || cy >= Height)
            {
                continue;
            }

            for (int x = 0; x < width; x++)
            {
                int cx = left + x;
                int i = (y * width) + x;
                if (cx < 0 || cx >= Width || i >= frame.Length)
                {
                    continue;
                }

                int pixel = frame[i];
                if (((pixel >> 24) & 0xFF) != 0)
                {
                    _pixels[(cy * Width) + cx] = pixel;
                }
            }
        }

        _last = (left, top, width, height, disposal);
        return (int[])_pixels.Clone();
    }

    private void DisposePrevious()
    {
        if (_last is not { } last)
        {
            return;
        }

        if (last.Disposal == GifDisposal.Previous && _saved is { } saved)
        {
            Array.Copy(saved, _pixels, _pixels.Length);
            _saved = null;
            return;
        }

        if (last.Disposal != GifDisposal.Background)
        {
            return;
        }

        for (int y = Math.Max(0, last.Top); y < Math.Min(Height, last.Top + last.Height); y++)
        {
            int from = Math.Max(0, last.Left);
            int to = Math.Min(Width, last.Left + last.Width);
            if (to > from)
            {
                Array.Clear(_pixels, (y * Width) + from, to - from);
            }
        }
    }
}
