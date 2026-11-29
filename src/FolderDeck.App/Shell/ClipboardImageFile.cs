using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Transfer;

namespace FolderDeck.Shell;

/// <summary>
/// The PNG file of a save of the clipboard image, made in a temporary folder of its own
/// (<c>%TEMP%\FolderDeck\clipboard-&lt;id&gt;\</c>) under the name it gets in the target folder; the
/// save then copies it there with <see cref="FileTransfer"/>, the only code that writes into the
/// user's folders. Deletes only folders it named itself (<see cref="ClipboardImage.IsTempFolderName"/>).
/// </summary>
internal static class ClipboardImageFile
{
    /// <summary>A temporary folder older than this was left by a save that never ended (the app was ended meanwhile).</summary>
    private static readonly TimeSpan LeftOverAge = TimeSpan.FromDays(1);

    private static string TempRoot => Path.Combine(Path.GetTempPath(), "FolderDeck");

    /// <summary>
    /// Writes <paramref name="image"/> (a read that is Ok) as a PNG file in a new temporary folder,
    /// named for <paramref name="folder"/> (「クリップボードの画像 … .png」, with 「 (2)」 when that
    /// name is taken there, hidden items included). A PNG is written as it is; a DIB is encoded
    /// (WIC, on an STA thread of its own: never the UI thread). Returns the file's path, or null and
    /// the error text (nothing is left behind then). Never throws.
    /// </summary>
    public static Task<(string? Path, string? Error)> WriteTempPngAsync(ClipboardImageRead image, string folder, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(folder);
        return StaThread.Run<(string?, string?)>(
            "FolderDeck clipboard image write",
            () => Write(image, folder, now),
            ex =>
            {
                AppLog.Warn("Clipboard image: the PNG file could not be written.", ex);
                return (null, ex.Message);
            });
    }

    /// <summary>
    /// Deletes the temporary folder of <paramref name="path"/> (one <see cref="WriteTempPngAsync"/>
    /// made), and the app's temporary folders left by earlier saves. Not for the UI thread (it
    /// touches the disk); never throws.
    /// </summary>
    public static void DeleteTemp(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (dir is not null && IsOwnFolder(dir))
        {
            TryDelete(dir);
        }

        try
        {
            if (!Directory.Exists(TempRoot))
            {
                return;
            }

            DateTime cutoff = DateTime.UtcNow - LeftOverAge;
            foreach (string old in Directory.EnumerateDirectories(TempRoot))
            {
                if (ClipboardImage.IsTempFolderName(Path.GetFileName(old)) && Directory.GetLastWriteTimeUtc(old) < cutoff)
                {
                    TryDelete(old);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Info($"Clipboard image: the temporary folders could not be listed ({ex.Message}).");
        }
    }

    private static (string? Path, string? Error) Write(ClipboardImageRead image, string folder, DateTime now)
    {
        if (image.Bytes is not { } bytes)
        {
            return (null, "画像のデータがありません。");
        }

        string name = ClipboardImage.FileName(now, n => ShellInterop.Exists(Path.Combine(folder, n)));

        // The copy keeps the source's name (FileTransfer gives it no new one), so the file has its final name here.
        string dir = Path.Combine(TempRoot, ClipboardImage.TempFolderName(Guid.NewGuid()));
        string path = Path.Combine(dir, name);
        Directory.CreateDirectory(dir);
        try
        {
            if (image.Format == ClipboardImageFormat.Png)
            {
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                file.Write(bytes);
            }
            else
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(Decode(bytes)));
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                encoder.Save(file);
            }

            return (path, null);
        }
        catch
        {
            TryDelete(dir);
            throw;
        }
    }

    /// <summary>The DIB as a bitmap: 32-bit pixels directly (the fourth byte as alpha only when declared), others through the BMP decoder.</summary>
    private static BitmapSource Decode(byte[] dib)
    {
        if (ClipboardImage.ParseDib(dib) is not { } header)
        {
            throw new InvalidDataException("対応していない形式の画像です。");
        }

        if (ClipboardImage.TryToBgra32(dib, header, out byte[] pixels, out bool hasAlpha))
        {
            var bitmap = BitmapSource.Create(header.Width, header.Height, 96, 96, hasAlpha ? PixelFormats.Bgra32 : PixelFormats.Bgr32, null, pixels, header.Width * 4);
            bitmap.Freeze();
            return bitmap;
        }

        var decoder = new BmpBitmapDecoder(new MemoryStream(ClipboardImage.ToBmpFile(dib, header)), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        return decoder.Frames[0];
    }

    /// <summary>A folder this class made: named by <see cref="ClipboardImage.TempFolderName"/>, right in <see cref="TempRoot"/>.</summary>
    private static bool IsOwnFolder(string dir) =>
        ClipboardImage.IsTempFolderName(Path.GetFileName(dir))
        && string.Equals(Path.GetDirectoryName(dir)?.TrimEnd('\\'), TempRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(string dir)
    {
        try
        {
            // A link with one of these names is not followed (nothing outside is deleted).
            var info = new DirectoryInfo(dir);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return;
            }

            info.Delete(recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Info($"Clipboard image: the temporary folder could not be deleted ({ex.Message}).");
        }
    }
}
