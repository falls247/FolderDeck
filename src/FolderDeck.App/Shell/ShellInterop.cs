using System.Buffers;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FolderDeck.Shell;

/// <summary>Thin wrappers over the CsWin32-generated shell, GDI and monitor APIs.</summary>
internal static class ShellInterop
{
    /// <summary>Releases a COM object's wrapper now; null and non-COM objects are ignored.</summary>
    public static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            Marshal.ReleaseComObject(comObject);
        }
    }

    /// <summary>A file or a folder is at the path.</summary>
    public static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>
    /// <c>IShellItemImageFactory::GetImage</c>. Returns null when the shell cannot produce an image
    /// (no thumbnail handler, path too long, missing file…). Must run on an STA thread.
    /// </summary>
    public static BitmapSource? GetShellImage(string path, int sizePx, SIIGBF flags) => GetShellImage(path, sizePx, flags, out _);

    /// <summary>WTS_E_EXTRACTIONPENDING: the thumbnail is still being made.</summary>
    private const int ExtractionPending = unchecked((int)0x8004B205);

    /// <param name="pending">
    /// The shell answered that the thumbnail is still being made (WTS_E_EXTRACTIONPENDING), as a
    /// cloud sync app's thumbnail provider (OneDrive) may at first for an online-only file: asking
    /// again a moment later can get it.
    /// </param>
    public static BitmapSource? GetShellImage(string path, int sizePx, SIIGBF flags, out bool pending)
    {
        pending = false;
        object? factoryObject = null;
        try
        {
            HRESULT hr = PInvoke.SHCreateItemFromParsingName(path, null, out IShellItemImageFactory factory);
            if (hr.Failed || factory is null)
            {
                return null;
            }

            factoryObject = factory;
            factory.GetImage(new SIZE(sizePx, sizePx), flags, out DeleteObjectHBITMAPSafeHandle bitmap);
            using (bitmap)
            {
                if (bitmap.IsInvalid)
                {
                    return null;
                }

                return FromHBitmap(new HBITMAP(bitmap.DangerousGetHandle()));
            }
        }
        catch (COMException ex) when (ex.HResult == ExtractionPending)
        {
            pending = true;
            return null;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or UnauthorizedAccessException or InvalidCastException or FileNotFoundException or IOException)
        {
            return null;
        }
        finally
        {
            if (factoryObject is not null && Marshal.IsComObject(factoryObject))
            {
                Marshal.ReleaseComObject(factoryObject);
            }
        }
    }

    /// <summary>Converts a 32-bpp bitmap keeping its (premultiplied) alpha channel.</summary>
    /// <remarks>
    /// The rows are read with <c>GetDIBits</c> as a top-down DIB, so GDI resolves the row order.
    /// Reading <c>bmBits</c> directly is not safe: <c>GetObject</c> reports a positive
    /// <c>biHeight</c> (bottom-up) for every shell bitmap, yet real thumbnails are stored
    /// top-down while icons are stored bottom-up — flipping on that sign drew thumbnails upside down.
    /// </remarks>
    public static unsafe BitmapSource? FromHBitmap(HBITMAP hbm)
    {
        BITMAP bm = default;
        int got = PInvoke.GetObject(new HGDIOBJ(hbm.Value), sizeof(BITMAP), &bm);
        if (got >= sizeof(BITMAP) && bm.bmBitsPixel == 32 && bm.bmWidth > 0 && bm.bmHeight != 0)
        {
            int width = bm.bmWidth;
            int height = Math.Abs(bm.bmHeight);
            int stride = width * 4;
            int size = stride * height;

            // Pooled: a thumbnail is 2-4 MB and BitmapSource.Create copies the pixels, so the buffer
            // goes back once the bitmap exists (as in ImageDecoder.ToMemory). The rented array may be
            // longer than size: everything below reads only the first size bytes.
            byte[] pixels = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                if (ReadTopDown32(hbm, width, height, pixels))
                {
                    return FromTopDown32(pixels, width, height, stride, size);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pixels);
            }
        }

        try
        {
            var fallback = Imaging.CreateBitmapSourceFromHBitmap((nint)hbm.Value, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            fallback.Freeze();
            return fallback;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A frozen bitmap from the first <paramref name="size"/> bytes of <paramref name="pixels"/> (top-down 32-bpp rows).</summary>
    private static unsafe BitmapSource FromTopDown32(byte[] pixels, int width, int height, int stride, int size)
    {
        // All-zero alpha = a bitmap without alpha; all-255 = opaque. Shell bitmaps are usually
        // premultiplied, but some (folder thumbnails) carry straight alpha: a color channel above
        // its alpha gives that away, and those must be shown as Bgra32 or they turn white.
        bool anyAlpha = false;
        bool anyTransparent = false;
        bool straight = false;
        for (int i = 0; i + 3 < size; i += 4)
        {
            byte a = pixels[i + 3];
            anyAlpha |= a != 0;
            anyTransparent |= a != 255;
            if (!straight && (pixels[i] > a || pixels[i + 1] > a || pixels[i + 2] > a))
            {
                straight = true;
            }
        }

        var format = !(anyAlpha && anyTransparent)
            ? PixelFormats.Bgr32
            : straight ? PixelFormats.Bgra32 : PixelFormats.Pbgra32;
        fixed (byte* data = pixels)
        {
            var bitmap = BitmapSource.Create(width, height, 96, 96, format, null, (IntPtr)data, size, stride);
            bitmap.Freeze();
            return bitmap;
        }
    }

    /// <summary>Reads the bitmap's pixels into <paramref name="pixels"/> as top-down 32-bpp BGRA rows (stride = width × 4); false on failure.</summary>
    private static unsafe bool ReadTopDown32(HBITMAP hbm, int width, int height, byte[] pixels)
    {
        var info = default(BITMAPINFO);
        info.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
        info.bmiHeader.biWidth = width;
        info.bmiHeader.biHeight = -height; // negative = top-down
        info.bmiHeader.biPlanes = 1;
        info.bmiHeader.biBitCount = 32;
        info.bmiHeader.biCompression = 0; // BI_RGB

        var dc = PInvoke.CreateCompatibleDC(HDC.Null);
        if (dc.IsNull)
        {
            return false;
        }

        try
        {
            fixed (byte* dst = pixels)
            {
                int lines = PInvoke.GetDIBits(dc, hbm, 0, (uint)height, dst, &info, DIB_USAGE.DIB_RGB_COLORS);
                return lines == height;
            }
        }
        finally
        {
            PInvoke.DeleteDC(dc);
        }
    }

    /// <summary>True when all four corner pixels are opaque (an image drawn on a square background).</summary>
    public static bool HasOpaqueCorners(BitmapSource image)
    {
        if (image.Format != PixelFormats.Pbgra32 && image.Format != PixelFormats.Bgra32)
        {
            return true; // no alpha channel at all
        }

        int w = image.PixelWidth;
        int h = image.PixelHeight;
        if (w < 2 || h < 2)
        {
            return true;
        }

        var pixel = new byte[4];
        foreach (var (x, y) in new[] { (0, 0), (w - 1, 0), (0, h - 1), (w - 1, h - 1) })
        {
            image.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
            if (pixel[3] < 250)
            {
                return false;
            }
        }

        return true;
    }

    private static readonly Lazy<bool> SystemImageList = new(InitSystemImageList, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Builds the process's system image list once (<c>FileIconInit</c>, ~20 ms) before any worker
    /// asks <c>SHGetFileInfo</c> for an icon or an overlay. Left to the first calls after start (the
    /// overlay, icon, type name and thumbnail workers at the same time), one of them can come back
    /// with no icon (<c>iIcon</c> -1, no hIcon): the others wait here instead.
    /// </summary>
    public static void EnsureSystemImageList() => _ = SystemImageList.Value;

    private static bool InitSystemImageList()
    {
        try
        {
            return FileIconInit(true);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Documented, but exported by ordinal only (660).</summary>
    [DllImport("shell32.dll", EntryPoint = "#660")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FileIconInit([MarshalAs(UnmanagedType.Bool)] bool restoreCache);

    /// <summary>Small (16 px) or large (32 px) icon via <c>SHGetFileInfo</c>.</summary>
    public static BitmapSource? GetFileInfoIcon(string pathOrName, bool isFolder, bool useAttributesOnly, bool small)
    {
        EnsureSystemImageList();
        var info = default(SHFILEINFOW);
        var flags = SHGFI_FLAGS.SHGFI_ICON | (small ? SHGFI_FLAGS.SHGFI_SMALLICON : SHGFI_FLAGS.SHGFI_LARGEICON);
        var attributes = isFolder ? FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY : FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL;
        if (useAttributesOnly)
        {
            flags |= SHGFI_FLAGS.SHGFI_USEFILEATTRIBUTES;
        }

        nuint ok = PInvoke.SHGetFileInfo(pathOrName, useAttributesOnly ? attributes : 0, ref info, flags);
        if (ok == 0 || info.hIcon.IsNull)
        {
            return null;
        }

        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            PInvoke.DestroyIcon(info.hIcon);
        }
    }

    /// <summary>48 px (extra large) or 256 px (jumbo) system image list icon, by name only.</summary>
    public static unsafe BitmapSource? GetSystemImageListIcon(string name, bool isFolder, bool jumbo)
    {
        EnsureSystemImageList();
        var info = default(SHFILEINFOW);
        var attributes = isFolder ? FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY : FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL;
        nuint ok = PInvoke.SHGetFileInfo(name, attributes, ref info, SHGFI_FLAGS.SHGFI_SYSICONINDEX | SHGFI_FLAGS.SHGFI_USEFILEATTRIBUTES);
        if (ok == 0)
        {
            return null;
        }

        object? listObject = null;
        try
        {
            const int SHIL_EXTRALARGE = 2;
            const int SHIL_JUMBO = 4;
            HRESULT hr = PInvoke.SHGetImageList(jumbo ? SHIL_JUMBO : SHIL_EXTRALARGE, out Windows.Win32.UI.Controls.IImageList list);
            if (hr.Failed || list is null)
            {
                return null;
            }

            listObject = list;
            HICON icon;
            const uint ILD_TRANSPARENT = 0x1;
            list.GetIcon(info.iIcon, ILD_TRANSPARENT, &icon);
            if (icon.IsNull)
            {
                return null;
            }

            try
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                PInvoke.DestroyIcon(icon);
            }
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidCastException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            if (listObject is not null && Marshal.IsComObject(listObject))
            {
                Marshal.ReleaseComObject(listObject);
            }
        }
    }

    /// <summary>
    /// The shell icon overlay of <paramref name="path"/> as Explorer draws it (the cloud sync marks of
    /// OneDrive, Google Drive, Dropbox…, the shortcut arrow): its index in the system image list's
    /// overlays (1–15), or 0 for none. Asks the overlay handlers, which may be slow: a worker only.
    /// </summary>
    public static int GetOverlayIndex(string path)
    {
        EnsureSystemImageList();
        var info = default(SHFILEINFOW);
        var flags = SHGFI_FLAGS.SHGFI_ICON | SHGFI_FLAGS.SHGFI_SMALLICON | SHGFI_FLAGS.SHGFI_OVERLAYINDEX;
        nuint ok = PInvoke.SHGetFileInfo(path, 0, ref info, flags);
        if (!info.hIcon.IsNull)
        {
            PInvoke.DestroyIcon(info.hIcon);
        }

        return ok == 0 ? 0 : (info.iIcon >> 24) & 0xFF;
    }

    /// <summary>PKEY_StorageProviderState (System.StorageProviderState, VT_UI4).</summary>
    private static readonly PROPERTYKEY StorageProviderStateKey = new()
    {
        fmtid = new Guid("E77E90DF-6271-4F5B-834F-2DD1F245DDA4"),
        pid = 3,
    };

    /// <summary>
    /// System.StorageProviderState of <paramref name="path"/> (the state Explorer shows for an item under a
    /// cloud files sync root: OneDrive's Files On-Demand…), null when it has none (not under a sync root) or
    /// it cannot be read. Only the extrinsic properties are asked (GPS_EXTRINSICPROPERTIESONLY): the file's
    /// own property handler is not created, so an online-only file is not opened, nor downloaded. Asks the
    /// sync provider (tens of ms): a worker only.
    /// </summary>
    public static unsafe uint? GetStorageProviderState(string path)
    {
        const Windows.Win32.UI.Shell.PropertiesSystem.GETPROPERTYSTOREFLAGS GPS_EXTRINSICPROPERTIESONLY =
            (Windows.Win32.UI.Shell.PropertiesSystem.GETPROPERTYSTOREFLAGS)0x200;
        Guid storeIid = typeof(Windows.Win32.UI.Shell.PropertiesSystem.IPropertyStore).GUID;
        object raw;
        fixed (char* p = path)
        {
            if (PInvoke.SHGetPropertyStoreFromParsingName(new PCWSTR(p), null, GPS_EXTRINSICPROPERTIESONLY, &storeIid, out raw).Failed)
            {
                return null;
            }
        }

        var store = (Windows.Win32.UI.Shell.PropertiesSystem.IPropertyStore)raw;
        Windows.Win32.System.Com.StructuredStorage.PROPVARIANT value = default;
        try
        {
            store.GetValue(in StorageProviderStateKey, out value);
            return value.Anonymous.Anonymous.vt == Windows.Win32.System.Variant.VARENUM.VT_UI4
                ? value.Anonymous.Anonymous.Anonymous.ulVal
                : null;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or NotImplementedException or InvalidCastException)
        {
            return null;
        }
        finally
        {
            PInvoke.PropVariantClear(ref value);
            Marshal.ReleaseComObject(store);
        }
    }

    /// <summary>
    /// The picture of overlay <paramref name="overlay"/> (from <see cref="GetOverlayIndex"/>) in the
    /// system image list <paramref name="imageList"/> (SHIL_SMALL 1 = 16 px, SHIL_LARGE 0 = 32 px,
    /// SHIL_EXTRALARGE 2 = 48 px): as large as an icon, transparent but for the mark in its lower left
    /// corner. Null when it cannot be had.
    /// </summary>
    public static unsafe BitmapSource? GetOverlayImage(int overlay, int imageList)
    {
        object? listObject = null;
        try
        {
            HRESULT hr = PInvoke.SHGetImageList(imageList, out Windows.Win32.UI.Controls.IImageList list);
            if (hr.Failed || list is null)
            {
                return null;
            }

            listObject = list;
            list.GetOverlayImage(overlay, out int index);
            if (index < 0)
            {
                return null;
            }

            HICON icon;
            const uint ILD_TRANSPARENT = 0x1;
            list.GetIcon(index, ILD_TRANSPARENT, &icon);
            if (icon.IsNull)
            {
                return null;
            }

            try
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                PInvoke.DestroyIcon(icon);
            }
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidCastException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            if (listObject is not null && Marshal.IsComObject(listObject))
            {
                Marshal.ReleaseComObject(listObject);
            }
        }
    }

    /// <summary>8.3 short form of a long path, or null when unavailable.</summary>
    public static string? GetShortPath(string path)
    {
        try
        {
            string input = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : (path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path);
            Span<char> buffer = stackalloc char[1024];
            uint length = PInvoke.GetShortPathName(input, buffer);
            if (length == 0 || length > buffer.Length)
            {
                return null;
            }

            string result = new(buffer[..(int)length]);
            if (result.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            {
                result = @"\\" + result[8..];
            }
            else if (result.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                result = result[4..];
            }

            return result;
        }
        catch (Exception ex) when (ex is ArgumentException or COMException)
        {
            return null;
        }
    }

    // ---- monitors ---------------------------------------------------------------------------

    public readonly record struct MonitorArea(Rect Work, double Scale);

    /// <summary>Work area (physical pixels, taskbar excluded) and DPI scale of the monitor at a point.</summary>
    public static unsafe MonitorArea GetMonitorArea(Point physicalPoint)
    {
        var monitor = PInvoke.MonitorFromPoint(
            new System.Drawing.Point((int)Math.Round(physicalPoint.X), (int)Math.Round(physicalPoint.Y)),
            MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        Rect work;
        if (PInvoke.GetMonitorInfo(monitor, ref info))
        {
            var r = info.rcWork;
            work = new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top);
        }
        else
        {
            work = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        }

        double scale = 1.0;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0) && PInvoke.GetDpiForMonitor(monitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out uint dpiX, out _).Succeeded && dpiX > 0)
        {
            scale = dpiX / 96.0;
        }

        return new MonitorArea(work, scale);
    }

    /// <summary>True when the rectangle (physical pixels) touches some monitor.</summary>
    public static bool IsOnAnyMonitor(Rect physical)
    {
        var r = new RECT((int)physical.Left, (int)physical.Top, (int)physical.Right, (int)physical.Bottom);
        return !PInvoke.MonitorFromRect(r, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONULL).IsNull;
    }

    /// <summary>
    /// True when the title bar strip of a window (its top 40 DIPs, at least 100 px wide) lands on
    /// some monitor: otherwise the window cannot be reached with the mouse. Physical pixels; the
    /// rule of RestorePlacement at startup and of the check after a display change.
    /// </summary>
    public static bool IsTitleStripOnAnyMonitor(double left, double top, double width, double scale) =>
        IsOnAnyMonitor(new Rect(left, top, Math.Max(100, width), 40 * scale));

    /// <summary>
    /// The window above all non-topmost windows again (and its owned dialogs with it: no
    /// SWP_NOOWNERZORDER). Neither moves, resizes nor activates it.
    /// </summary>
    public static void RaiseToTop(IntPtr hwnd)
    {
        PInvoke.SetWindowPos(
            new HWND(hwnd),
            HWND.Null, // HWND_TOP
            0,
            0,
            0,
            0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
    }

    /// <summary>
    /// One line about a top-level window for the <c>display:</c> log lines: its rectangle (physical
    /// pixels), WS_EX_TOPMOST, minimized, whether its title strip is on a monitor, the foreground
    /// window and the first visible window above it in the z-order (with their processes). Never throws.
    /// </summary>
    public static unsafe string DescribeWindow(IntPtr hwnd, double scale)
    {
        try
        {
            var h = new HWND(hwnd);
            PInvoke.GetWindowRect(h, out RECT r);
            long exStyle = (long)PInvoke.GetWindowLongPtr(h, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
            bool topmost = (exStyle & 0x00000008) != 0; // WS_EX_TOPMOST
            bool onMonitor = IsTitleStripOnAnyMonitor(r.left, r.top, r.right - r.left, scale);

            HWND fg = PInvoke.GetForegroundWindow();
            uint fgPid = 0;
            if (!fg.IsNull)
            {
                PInvoke.GetWindowThreadProcessId(fg, &fgPid);
            }

            // Topmost windows (the taskbar) always come first, and cloaked ones (suspended UWP apps)
            // report visible: neither says our window was left behind. 0x0 = nothing above it.
            HWND above = PInvoke.GetWindow(h, GET_WINDOW_CMD.GW_HWNDPREV);
            while (!above.IsNull && IsNotAbove(above, topmost))
            {
                above = PInvoke.GetWindow(above, GET_WINDOW_CMD.GW_HWNDPREV);
            }

            uint abovePid = 0;
            if (!above.IsNull)
            {
                PInvoke.GetWindowThreadProcessId(above, &abovePid);
            }

            string foreground = (nint)fg == hwnd ? "self" : $"0x{(nint)fg:X} pid {fgPid}";
            return $"rect {r.left},{r.top},{r.right},{r.bottom}, topmost {topmost}, iconic {(bool)PInvoke.IsIconic(h)}, onMonitor {onMonitor}, "
                + $"foreground {foreground}, above 0x{(nint)above:X} pid {abovePid} (self pid {Environment.ProcessId})";
        }
        catch (Exception ex)
        {
            return $"(not described: {ex.GetType().Name})";
        }
    }

    private static unsafe bool IsNotAbove(HWND window, bool selfTopmost)
    {
        if (!PInvoke.IsWindowVisible(window))
        {
            return true;
        }

        if (!selfTopmost && ((long)PInvoke.GetWindowLongPtr(window, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE) & 0x00000008) != 0)
        {
            return true; // WS_EX_TOPMOST
        }

        uint cloaked = 0;
        return PInvoke.DwmGetWindowAttribute(window, Windows.Win32.Graphics.Dwm.DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(uint)).Succeeded && cloaked != 0;
    }

    /// <summary>
    /// The restored (not maximized, not minimized) rectangle of a window in physical pixels (workspace coordinates),
    /// and whether it comes back maximized from the taskbar. Null when Windows does not say.
    /// </summary>
    public static (Rect Normal, bool RestoresMaximized)? GetNormalPlacement(IntPtr hwnd)
    {
        var placement = new WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (hwnd == IntPtr.Zero || !PInvoke.GetWindowPlacement(new HWND(hwnd), ref placement))
        {
            return null;
        }

        var r = placement.rcNormalPosition;
        bool maximized = (placement.flags & WINDOWPLACEMENT_FLAGS.WPF_RESTORETOMAXIMIZED) != 0;
        return (new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top), maximized);
    }

    /// <summary>
    /// Gives a window that is not shown yet its restored rectangle in physical pixels (as <see cref="GetNormalPlacement"/>
    /// read it). Keeps it hidden. Set twice: moved to a monitor of another DPI, the window is scaled by WM_DPICHANGED
    /// (Windows' suggested size), and the second call, on that monitor already, puts the exact size back.
    /// </summary>
    public static bool SetHiddenNormalPlacement(IntPtr hwnd, Rect normal)
    {
        var h = new HWND(hwnd);
        var placement = new WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (hwnd == IntPtr.Zero || PInvoke.IsWindowVisible(h) || !PInvoke.GetWindowPlacement(h, ref placement))
        {
            return false;
        }

        placement.flags = 0;
        placement.showCmd = SHOW_WINDOW_CMD.SW_HIDE;
        placement.rcNormalPosition = new RECT((int)normal.Left, (int)normal.Top, (int)normal.Right, (int)normal.Bottom);
        bool done = PInvoke.SetWindowPlacement(h, in placement);
        return PInvoke.SetWindowPlacement(h, in placement) && done;
    }

    public static unsafe Rect? GetWindowRect(IntPtr hwnd)
    {
        if (PInvoke.GetWindowRect(new HWND(hwnd), out RECT r))
        {
            return new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top);
        }

        return null;
    }

    /// <summary>
    /// Makes a top-level window unowned. GWLP_HWNDPARENT sets the owner of a top-level window (not
    /// a parent): WPF's Window.Owner does it the same way.
    /// </summary>
    public static void ClearOwner(IntPtr hwnd)
    {
        var window = new HWND(hwnd);
        if (!PInvoke.GetWindow(window, GET_WINDOW_CMD.GW_OWNER).IsNull)
        {
            PInvoke.SetWindowLongPtr(window, WINDOW_LONG_PTR_INDEX.GWLP_HWNDPARENT, 0);
        }
    }

    /// <summary>
    /// Makes a window of this thread the active one (a popup, which never activates by itself:
    /// WS_EX_NOACTIVATE), so that the keyboard can go into it. False when it still is not the
    /// foreground window.
    /// </summary>
    public static bool ActivateOwnWindow(IntPtr hwnd)
    {
        var window = new HWND(hwnd);
        PInvoke.SetActiveWindow(window);
        return PInvoke.GetForegroundWindow() == window;
    }

    /// <summary>
    /// Asks the window to close as its close button would (a posted WM_SYSCOMMAND SC_CLOSE), so that
    /// it counts as the user's close (MainWindowHook.IsUserClose: 常駐モード hides rather than ends).
    /// </summary>
    public static void PostSysCommandClose(IntPtr hwnd) =>
        PInvoke.PostMessage(new HWND(hwnd), 0x0112 /* WM_SYSCOMMAND */, new WPARAM(0xF060 /* SC_CLOSE */), new LPARAM(0));

    public static void MoveWindow(IntPtr hwnd, int x, int y)
    {
        PInvoke.SetWindowPos(
            new HWND(hwnd),
            HWND.Null,
            x,
            y,
            0,
            0,
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_NOOWNERZORDER);
    }

    public static unsafe void SetDarkTitleBar(IntPtr hwnd, bool dark)
    {
        int value = dark ? 1 : 0;
        // DWMWA_USE_IMMERSIVE_DARK_MODE = 20 (Windows 10 20H1+ / 11)
        PInvoke.DwmSetWindowAttribute(new HWND(hwnd), (Windows.Win32.Graphics.Dwm.DWMWINDOWATTRIBUTE)20, &value, sizeof(int));
    }

    public static void AllowAnyForeground() => PInvoke.AllowSetForegroundWindow(unchecked((uint)-1));

    /// <summary>
    /// DWM cloaking (DWMWA_CLOAK = 13): a shown window that is neither drawn on screen nor given a
    /// taskbar button, as a window on another virtual desktop. False when DWM refused.
    /// </summary>
    public static unsafe bool SetCloaked(IntPtr hwnd, bool cloaked)
    {
        int value = cloaked ? 1 : 0;
        return PInvoke.DwmSetWindowAttribute(new HWND(hwnd), (Windows.Win32.Graphics.Dwm.DWMWINDOWATTRIBUTE)13, &value, sizeof(int)).Succeeded;
    }

    /// <summary>The window the user is working in (0 while Windows switches between two windows).</summary>
    public static nint GetForegroundWindow() => (IntPtr)PInvoke.GetForegroundWindow();

    /// <summary>The pointer in screen coordinates (physical pixels for this per-monitor aware process).</summary>
    public static bool TryGetCursorPos(out int x, out int y)
    {
        bool ok = PInvoke.GetCursorPos(out System.Drawing.Point point);
        x = point.X;
        y = point.Y;
        return ok;
    }

    public static void BringToFront(IntPtr hwnd)
    {
        var h = new HWND(hwnd);
        if (PInvoke.IsIconic(h))
        {
            PInvoke.ShowWindow(h, SHOW_WINDOW_CMD.SW_RESTORE);
        }

        PInvoke.SetForegroundWindow(h);
    }

    public static unsafe void AddToRecentDocs(string path)
    {
        fixed (char* p = path)
        {
            PInvoke.SHAddToRecentDocs((uint)SHARD.SHARD_PATHW, p);
        }
    }
}
