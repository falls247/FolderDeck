using System.Buffers;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FolderDeck.Core.Listing;

namespace FolderDeck.Shell;

/// <summary>Decodes the thumbnail embedded in an Open XML file — a presentation's cover, a document's first page (see <see cref="OfficeThumbnail"/>).</summary>
internal static class OfficeCover
{
    /// <summary>The cover as a frozen 96-DPI bitmap, or null. Safe on any thread.</summary>
    public static BitmapSource? Load(string path)
    {
        var bytes = OfficeThumbnail.ReadEmbedded(path);
        return bytes is null ? null : FromBytes(bytes);
    }

    /// <summary>
    /// An encoded picture (JPEG, PNG, BMP…) as a frozen 96-DPI Bgr32 / Bgra32 bitmap, or null when it does not
    /// decode. Also what <see cref="PdfThumbnail"/> turns its rendered page into. Safe on any thread.
    /// </summary>
    public static unsafe BitmapSource? FromBytes(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
            {
                return null;
            }

            // Re-create at 96 DPI: the JPEG's own DPI (often 72 or 300) would change its size on screen.
            BitmapSource frame = decoder.Frames[0];
            if (frame.Format != PixelFormats.Bgra32 && frame.Format != PixelFormats.Bgr32)
            {
                frame = new FormatConvertedBitmap(frame, PixelFormats.Bgr32, null, 0);
            }

            int width = frame.PixelWidth;
            int height = frame.PixelHeight;
            int stride = width * 4;
            int size = stride * height;

            // Pooled as in ImageDecoder.ToMemory: Create copies the pixels, and the rented array may
            // be longer than size, so the length is passed explicitly.
            byte[] pixels = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                frame.CopyPixels(new Int32Rect(0, 0, width, height), pixels, stride, 0);
                fixed (byte* data = pixels)
                {
                    var bitmap = BitmapSource.Create(width, height, 96, 96, frame.Format, null, (IntPtr)data, size, stride);
                    bitmap.Freeze();
                    return bitmap;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pixels);
            }
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or InvalidOperationException or ArgumentException or OverflowException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
}
