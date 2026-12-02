using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Listing;
using FolderDeck.Core.Paths;

namespace FolderDeck.Shell;

/// <summary>
/// The shell icon overlays of items as Explorer draws them (the cloud sync marks of OneDrive,
/// Google Drive…: on Google Drive's streamed drive they are the only sign of the sync state, its
/// files have neither the cloud attributes nor the storage provider properties). Overlay handlers
/// are other apps' code (Google Drive's asks its own process) and may be slow or hang, so they run
/// on workers of their own, with a short timeout, apart from the icons and the thumbnails.
/// The index is cached per path for a short time only: a sync changes it without changing the
/// listing (<see cref="ListingChanges"/> ignores the attributes), so shown items ask again on every
/// poll of the auto refresh once it has expired. The pictures are cached per index and size.
/// </summary>
public sealed class SyncOverlayCache : IDisposable
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Shortcuts: their only overlay is the shell's arrow, which their icon and thumbnail carry already
    /// (and <c>SHGetIconOverlayIndex</c>, which would tell the arrow from a sync mark, answers -1 here).
    /// </summary>
    private static readonly HashSet<string> Shortcuts = new(StringComparer.OrdinalIgnoreCase) { ".lnk", ".url", ".pif", ".appref-ms", ".website" };

    private readonly StaWorkerPool _pool = new(2, "Overlays", ThreadPriority.BelowNormal);
    private readonly TtlCache<string, int> _indexes = new(TimeSpan.FromSeconds(20), 8000, StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<int>> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(int Overlay, int Size), ImageSource?> _images = new();
    private readonly ConcurrentDictionary<int, ImageSource?> _marks = new();
    private readonly ConcurrentDictionary<string, byte> _failuresLogged = new();
    private int _cloudNoteState;  // 1: the line about a cloud file without an overlay is written
    private int _cloudNoteChecks; // items without an overlay looked at for it

    /// <summary>The overlay of <paramref name="path"/> when it was read lately (any thread).</summary>
    public bool TryGet(string path, out int overlay) => _indexes.TryGet(path, out overlay);

    /// <summary>
    /// The overlay index of <paramref name="path"/> (0: none; -1: not known, the call was dropped or
    /// no worker was free: keep what is shown). A call not started when <paramref name="cancellationToken"/>
    /// fires is dropped (an item scrolled away); another caller waiting for it gets -1 too.
    /// </summary>
    public Task<int> GetAsync(string path, CancellationToken cancellationToken)
    {
        if (_indexes.TryGet(path, out int overlay))
        {
            return Task.FromResult(overlay);
        }

        if (Shortcuts.Contains(PathTools.ExtensionOf(path)))
        {
            return Task.FromResult(0);
        }

        return _pending.GetOrAdd(path, p => LoadAsync(p, cancellationToken));
    }

    /// <summary>
    /// The picture of <paramref name="overlay"/> for an icon of <paramref name="sizePx"/> pixels
    /// (16, 32 or 48: the system image lists), null for none. Read once per size (UI thread: the
    /// system image list is in this process, no handler is asked).
    /// </summary>
    public ImageSource? ImageOf(int overlay, int sizePx)
    {
        if (overlay <= 0)
        {
            return null;
        }

        const int SHIL_LARGE = 0;
        const int SHIL_SMALL = 1;
        const int SHIL_EXTRALARGE = 2;
        int size = sizePx <= 16 ? 16 : sizePx <= 32 ? 32 : 48;
        return _images.GetOrAdd((overlay, size), key =>
            ShellInterop.GetOverlayImage(key.Overlay, key.Size == 16 ? SHIL_SMALL : key.Size == 32 ? SHIL_LARGE : SHIL_EXTRALARGE));
    }

    /// <summary>
    /// The mark of <paramref name="overlay"/> alone: its 48 px picture cut to the box of its visible
    /// pixels, so that a small cell (the details view's 状態 column) shows it as large as an icon.
    /// Null for none. Made once per overlay (UI thread).
    /// </summary>
    public ImageSource? MarkOf(int overlay) =>
        overlay <= 0 ? null : _marks.GetOrAdd(overlay, o => ImageOf(o, 48) is BitmapSource full ? CropToMark(full) : null);

    /// <summary>Everything is asked again (F5).</summary>
    public void Forget() => _indexes.Clear();

    public void Dispose() => _pool.Dispose();

    private static ImageSource? CropToMark(BitmapSource full)
    {
        var bgra = full.Format == PixelFormats.Bgra32 || full.Format == PixelFormats.Pbgra32 ? full : new FormatConvertedBitmap(full, PixelFormats.Bgra32, null, 0);
        int width = bgra.PixelWidth, height = bgra.PixelHeight, stride = width * 4;
        var pixels = new byte[stride * height];
        bgra.CopyPixels(pixels, stride, 0);
        int left = width, top = height, right = -1, bottom = -1;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (pixels[(y * stride) + (x * 4) + 3] > 16)
                {
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                    top = Math.Min(top, y);
                    bottom = Math.Max(bottom, y);
                }
            }
        }

        if (right < 0)
        {
            return null;
        }

        int side = Math.Max(right - left, bottom - top) + 1; // square, so that the mark keeps its shape at 16 x 16
        int x0 = Math.Clamp(left, 0, Math.Max(0, width - side));
        int y0 = Math.Clamp(bottom + 1 - side, 0, Math.Max(0, height - side));
        var cropped = new CroppedBitmap(bgra, new Int32Rect(x0, y0, Math.Min(side, width), Math.Min(side, height)));
        cropped.Freeze();
        return cropped;
    }

    private async Task<int> LoadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            int overlay = await _pool.RunAsync(() => ShellInterop.GetOverlayIndex(ShellActions.ShellPath(path)), cancellationToken, CallTimeout)
                .ConfigureAwait(false);
            _indexes.Set(path, overlay);
            if (overlay == 0)
            {
                NoteCloudFileWithoutOverlay(path);
            }

            return overlay;
        }
        catch (QueueTimeoutException)
        {
            return -1; // no worker was free: asked again when shown again
        }
        catch (OperationCanceledException)
        {
            return -1;
        }
        catch (Exception ex)
        {
            _indexes.Set(path, 0); // a handler that hangs or fails is not asked again until the entry expires

            // The pool logs its own timeouts; anything else once per kind (an empty 状態 column says nothing by itself).
            if (ex is not TimeoutException && _failuresLogged.TryAdd(ex.GetType().FullName ?? "?", 0))
            {
                AppLog.Warn($"overlays: reading the overlay failed (logged once per kind of error): {path}", ex);
            }

            return 0;
        }
        finally
        {
            _pending.TryRemove(path, out _);
        }
    }

    /// <summary>
    /// Once per session: a file with a cloud attribute (online only, or always kept on this device)
    /// for which no overlay handler answered. Explorer shows OneDrive's state from the cloud files
    /// API, not from the overlay handlers, so its 状態 column can be filled where this one is empty:
    /// Windows loads only the first 15 registered handlers (by name), and other products' handlers
    /// may push OneDrive's out. The line names the registered ones. Only the first 200 items without
    /// an overlay are looked at (their attributes are read: a pool thread, never the UI thread).
    /// </summary>
    private void NoteCloudFileWithoutOverlay(string path)
    {
        const int PinnedOrUnpinned = 0x80000 | 0x100000;
        if (Volatile.Read(ref _cloudNoteState) != 0 || Interlocked.Increment(ref _cloudNoteChecks) > 200)
        {
            return;
        }

        try
        {
            var attributes = File.GetAttributes(path);
            if (!FileContent.IsCloudOnly(path) && ((int)attributes & PinnedOrUnpinned) == 0)
            {
                return;
            }

            if (Interlocked.Exchange(ref _cloudNoteState, 1) != 0)
            {
                return;
            }

            string[] handlers = [];
            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers"))
            {
                handlers = key?.GetSubKeyNames() ?? [];
            }

            Array.Sort(handlers, StringComparer.OrdinalIgnoreCase);
            AppLog.Info($"overlays: no overlay for a cloud file (attributes 0x{(int)attributes:x}): {path}; "
                + $"{handlers.Length} overlay handlers are registered and Windows loads the first 15: {string.Join(", ", handlers.Select(h => $"\"{h}\""))}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
        }
    }
}
