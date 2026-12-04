using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FolderDeck.Core.Listing;

namespace FolderDeck.Shell;

/// <summary>
/// The frames of an animated GIF for its preview (動画プレビューを有効化する): decoded with WIC (GifBitmapDecoder), composed
/// into whole pictures by <see cref="GifCanvas"/> (each frame's place, transparency and disposal) and frozen, so they can
/// be made off the UI thread. Null for a still GIF, a file past <see cref="MaxFileBytes"/> or one past the canvas's limits
/// (<see cref="GifCanvas.Fits"/>), and for one that cannot be read: the preview then keeps its still picture.
/// </summary>
public static class GifAnimation
{
    /// <summary>A composed frame and how long it shows.</summary>
    public sealed record Frame(BitmapSource Picture, TimeSpan Delay);

    /// <summary>GIF files larger than this are not animated (decoding them would take long and much memory).</summary>
    public const long MaxFileBytes = 64L * 1024 * 1024;

    public static bool IsGif(string name) => string.Equals(Path.GetExtension(name), ".gif", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<Frame>? Load(string path, CancellationToken token)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxFileBytes)
            {
                return null;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            int count = decoder.Frames.Count;
            if (count < 2)
            {
                return null;
            }

            var first = decoder.Frames[0];
            int width = Query(decoder.Metadata, "/logscrdesc/Width") is int w and > 0 ? w : first.PixelWidth;
            int height = Query(decoder.Metadata, "/logscrdesc/Height") is int h and > 0 ? h : first.PixelHeight;
            if (!GifCanvas.Fits(width, height, count))
            {
                return null;
            }

            var canvas = new GifCanvas(width, height);
            var frames = new List<Frame>(count);
            foreach (var frame in decoder.Frames)
            {
                token.ThrowIfCancellationRequested();
                var meta = frame.Metadata as BitmapMetadata;
                var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                int fw = bgra.PixelWidth;
                int fh = bgra.PixelHeight;
                var pixels = new int[fw * fh];
                bgra.CopyPixels(pixels, fw * 4, 0);
                var disposal = (GifDisposal)Math.Clamp(Query(meta, "/grctlext/Disposal") ?? 0, 0, 3);
                int[] whole = canvas.Draw(pixels, Query(meta, "/imgdesc/Left") ?? 0, Query(meta, "/imgdesc/Top") ?? 0, fw, fh, disposal);
                var picture = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, whole, width * 4);
                picture.Freeze();
                frames.Add(new Frame(picture, GifCanvas.DelayOf(Query(meta, "/grctlext/Delay") ?? 0)));
            }

            return frames;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null; // not a GIF WIC can read (a broken or renamed file): the still picture stays
        }
    }

    /// <summary>A number from the GIF's metadata (ushort / byte in WIC), or null when it is not there.</summary>
    private static int? Query(ImageMetadata? metadata, string query)
    {
        try
        {
            return metadata is BitmapMetadata meta && meta.ContainsQuery(query) && meta.GetQuery(query) is { } value
                ? Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture)
                : null;
        }
        catch (Exception)
        {
            return null; // NotSupportedException for a container without that block
        }
    }
}
