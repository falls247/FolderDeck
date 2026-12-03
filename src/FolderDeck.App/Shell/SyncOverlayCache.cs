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
/// Under a cloud files sync root (OneDrive's Files On-Demand) Windows draws the sync state itself and the
/// sync app's overlay handlers answer "none": there the state comes from System.StorageProviderState and
/// the attributes (<see cref="CloudSyncRules"/>), drawn by <see cref="CloudStateIcons"/>.
/// </summary>
public sealed class SyncOverlayCache : IDisposable
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Shortcuts: their only overlay is the shell's arrow, which their icon and thumbnail carry already
    /// (and <c>SHGetIconOverlayIndex</c>, which would tell the arrow from a sync mark, answers -1 here), so
    /// their overlay is not asked. Their cloud files state is: a .lnk or .url in a OneDrive folder has one of
    /// its own (not its target's), and Explorer shows it.
    /// </summary>
    private static readonly HashSet<string> Shortcuts = new(StringComparer.OrdinalIgnoreCase) { ".lnk", ".url", ".pif", ".appref-ms", ".website" };

    /// <summary>A shortcut file (.lnk, .url…): its icon carries the shell's arrow where a mark would go.</summary>
    public static bool IsShortcut(string path) => Shortcuts.Contains(PathTools.ExtensionOf(path));

    private readonly StaWorkerPool _pool = new(2, "Overlays", ThreadPriority.BelowNormal);
    private readonly TtlCache<string, SyncMark> _indexes = new(TimeSpan.FromSeconds(20), 8000, StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<SyncMark>> _pending = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Folders known to be under a cloud files sync root or not (their own provider state), for a while.</summary>
    private readonly TtlCache<string, bool> _syncRootFolders = new(TimeSpan.FromMinutes(5), 2000, StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(int Overlay, int Size), ImageSource?> _images = new();
    private readonly ConcurrentDictionary<int, ImageSource?> _marks = new();
    private readonly ConcurrentDictionary<string, byte> _failuresLogged = new();
    private int _cloudNoteState;  // 1: the line about a cloud file without a mark is written
    private int _cloudNoteChecks; // items without a mark looked at for it
    private int _providerReads;   // items whose provider state was asked (the first is logged, with the time taken)

    /// <summary>
    /// The sync mark of <paramref name="path"/>: an overlay, a cloud files state, <see cref="SyncMark.None"/>,
    /// or <see cref="SyncMark.Unknown"/> (the call was dropped or no worker was free: keep what is shown). A
    /// call not started when <paramref name="cancellationToken"/> fires is dropped (an item scrolled away);
    /// another caller waiting for it gets Unknown too.
    /// </summary>
    public Task<SyncMark> GetAsync(string path, CancellationToken cancellationToken)
    {
        if (_indexes.TryGet(path, out var mark))
        {
            return Task.FromResult(mark);
        }

        return _pending.GetOrAdd(path, p => LoadAsync(p, cancellationToken));
    }

    /// <summary>
    /// The picture of <paramref name="mark"/> for an icon of <paramref name="sizePx"/> pixels (16, 32 or
    /// 48: the system image lists), the mark in its lower left corner; null for none. Read once per size
    /// (UI thread: the system image list is in this process, no handler is asked).
    /// </summary>
    public ImageSource? ImageOf(SyncMark mark, int sizePx)
    {
        int size = sizePx <= 16 ? 16 : sizePx <= 32 ? 32 : 48;
        if (mark.Overlay <= 0)
        {
            return CloudStateIcons.Corner(mark.Cloud, size);
        }

        const int SHIL_LARGE = 0;
        const int SHIL_SMALL = 1;
        const int SHIL_EXTRALARGE = 2;
        return _images.GetOrAdd((mark.Overlay, size), key =>
            ShellInterop.GetOverlayImage(key.Overlay, key.Size == 16 ? SHIL_SMALL : key.Size == 32 ? SHIL_LARGE : SHIL_EXTRALARGE));
    }

    /// <summary>
    /// The mark of <paramref name="overlay"/> alone: its 48 px picture cut to the box of its visible
    /// pixels, so that a small cell (the details view's 状態 column) shows it as large as an icon.
    /// Null for none. Made once per overlay (UI thread).
    /// </summary>
    public ImageSource? MarkOf(SyncMark mark) =>
        mark.Overlay <= 0
            ? CloudStateIcons.Mark(mark.Cloud)
            : _marks.GetOrAdd(mark.Overlay, o => ImageOf(new SyncMark(o, CloudSyncState.None), 48) is BitmapSource full ? CropToMark(full) : null);

    /// <summary>Everything is asked again (F5).</summary>
    public void Forget()
    {
        _indexes.Clear();
        _syncRootFolders.Clear();
    }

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

    private async Task<SyncMark> LoadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var read = await _pool.RunAsync(() => Read(path), cancellationToken, CallTimeout).ConfigureAwait(false);
            _indexes.Set(path, read.Mark);
            if (read.Mark.IsNone && read.Attributes >= 0)
            {
                NoteCloudFileWithoutMark(path, read.Attributes, read.ProviderState);
            }

            return read.Mark;
        }
        catch (QueueTimeoutException)
        {
            return SyncMark.Unknown; // no worker was free: asked again when shown again
        }
        catch (OperationCanceledException)
        {
            return SyncMark.Unknown;
        }
        catch (Exception ex)
        {
            _indexes.Set(path, SyncMark.None); // a handler that hangs or fails is not asked again until the entry expires

            // The pool logs its own timeouts; anything else once per kind (an empty 状態 column says nothing by itself).
            if (ex is not TimeoutException && _failuresLogged.TryAdd(ex.GetType().FullName ?? "?", 0))
            {
                AppLog.Warn($"overlays: reading the overlay failed (logged once per kind of error): {path}", ex);
            }

            return SyncMark.None;
        }
        finally
        {
            _pending.TryRemove(path, out _);
        }
    }

    /// <summary>
    /// On a worker: the overlay first (Google Drive, Dropbox…: their handlers draw the state), then, for an
    /// item that may be under a cloud files sync root, the provider's state (OneDrive's Files On-Demand: its
    /// handlers answer "none" there), the attributes when that cannot be read. Attributes -1: not read or
    /// not a cloud item.
    /// </summary>
    private (SyncMark Mark, int Attributes, uint? ProviderState) Read(string path)
    {
        string shellPath = ShellActions.ShellPath(path);
        int overlay = IsShortcut(path) ? 0 : ShellInterop.GetOverlayIndex(shellPath);
        if (overlay > 0)
        {
            return (new SyncMark(overlay, CloudSyncState.None), -1, null);
        }

        int attributes;
        try
        {
            // read now, not the listing's: a download or "free up space" changes them without changing the listing
            attributes = (int)File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return (SyncMark.None, -1, null);
        }

        // Windows disguises the placeholders to processes other than Explorer (the placeholder compatibility
        // mode): a downloaded OneDrive file reads as a plain file here, without its reparse point. So an item
        // without a cloud bit is asked only when its folder is under a sync root.
        if (!CloudSyncRules.MayBeCloudItem(attributes) && !IsUnderSyncRoot(Path.GetDirectoryName(path)))
        {
            return (SyncMark.None, -1, null);
        }

        long started = Environment.TickCount64;
        uint? state = ShellInterop.GetStorageProviderState(shellPath);
        if (Interlocked.Increment(ref _providerReads) == 1)
        {
            AppLog.Info($"overlays: cloud files state {StateText(state)} (attributes 0x{attributes:x}, {Environment.TickCount64 - started} ms; "
                + $"the first item asked only): {path}");
        }

        return (new SyncMark(0, CloudSyncRules.Resolve(state, attributes)), attributes, state);
    }

    /// <summary>Whether <paramref name="folder"/> has a cloud files state (is under a sync root); asked once per folder for a while (a worker).</summary>
    private bool IsUnderSyncRoot(string? folder)
    {
        if (string.IsNullOrEmpty(folder))
        {
            return false;
        }

        if (!_syncRootFolders.TryGet(folder, out bool under))
        {
            under = ShellInterop.GetStorageProviderState(ShellActions.ShellPath(folder)) is not null;
            _syncRootFolders.Set(folder, under);
        }

        return under;
    }

    private static string StateText(uint? state) => state is { } s ? s.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none";

    /// <summary>
    /// Once per session: a file with a cloud attribute (online only, always kept on this device, or not
    /// kept) for which neither an overlay handler nor the cloud files state gave a mark: Windows loads only
    /// the first 15 registered overlay handlers (by name), so other products' handlers may push a sync
    /// app's out, and the provider's state may be one the app draws no mark for (none, or a value it does not know). The line names
    /// the state and the registered handlers. Only the first 200 items without a mark are looked at.
    /// </summary>
    private void NoteCloudFileWithoutMark(string path, int attributes, uint? providerState)
    {
        const int PinnedOrUnpinned = 0x80000 | 0x100000;
        if (Volatile.Read(ref _cloudNoteState) != 0 || Interlocked.Increment(ref _cloudNoteChecks) > 200)
        {
            return;
        }

        if (CloudSyncRules.FromAttributes(attributes) == CloudSyncState.None && (attributes & PinnedOrUnpinned) == 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _cloudNoteState, 1) != 0)
        {
            return;
        }

        try
        {
            string[] handlers = [];
            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers"))
            {
                handlers = key?.GetSubKeyNames() ?? [];
            }

            Array.Sort(handlers, StringComparer.OrdinalIgnoreCase);
            AppLog.Info($"overlays: no sync mark for a cloud file (attributes 0x{attributes:x}, cloud files state {StateText(providerState)}): {path}; "
                + $"{handlers.Length} overlay handlers are registered and Windows loads the first 15: {string.Join(", ", handlers.Select(h => $"\"{h}\""))}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
        }
    }
}

/// <summary>
/// What is drawn over an item's icon: a shell overlay (<see cref="Overlay"/> 1–15: Google Drive, Dropbox…),
/// else a cloud files state the app draws (<see cref="Cloud"/>: OneDrive's Files On-Demand), or nothing.
/// <see cref="Overlay"/> -1 is <see cref="Unknown"/>: not read, keep what is shown.
/// </summary>
public readonly record struct SyncMark(int Overlay, CloudSyncState Cloud)
{
    public static SyncMark None => default;

    public static SyncMark Unknown => new(-1, CloudSyncState.None);

    public bool IsUnknown => Overlay < 0;

    public bool IsNone => Overlay == 0 && Cloud == CloudSyncState.None;
}
