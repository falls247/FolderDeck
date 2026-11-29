using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;

namespace FolderDeck.Shell;

/// <summary>
/// The first page of a PDF, drawn by Windows itself (the WinRT API <c>Windows.Data.Pdf</c>, part of Windows 10 and
/// later): what a PDF's card and preview show when no thumbnail provider is installed (Edge registers none, so the
/// shell has only the icon). <see cref="ThumbnailService"/> calls it after the shell, and keeps the result in its
/// disk cache, as drawing a page takes far longer than reading a thumbnail.
/// </summary>
/// <remarks>
/// <para>
/// Called through the raw WinRT ABI (activation factory + vtable slots), not the C# projection: the projection
/// needs a Windows SDK target framework, whose Microsoft.Windows.SDK.NET.dll (25 MB of IL) made the
/// framework-dependent exe grow from 5 MB to over 200 MB with ReadyToRun. The slots below are the declaration
/// order in Windows.winmd (after IInspectable's 6). Change them only against that file.
/// </para>
/// <para>
/// Synchronous on the calling thread (a thread-pool thread, which joins the MTA here): the async operations are
/// polled through IAsyncInfo, so no WinRT delegate is needed. Password-protected and broken files give null.
/// Nothing here bypasses Windows: a file Windows will not open keeps its icon. Callers check online-only files
/// first (opening one would download it).
/// </para>
/// </remarks>
internal static class PdfThumbnail
{
    /// <summary>Pages drawn at the same time: each one holds the whole document open and a page bitmap.</summary>
    private static readonly SemaphoreSlim Gate = new(2);

    /// <summary>Opening the document and drawing the page: each step that takes longer is cancelled.</summary>
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(10);

    private static readonly Guid IidPdfDocumentStatics = new("433A0B5F-C007-4788-90F2-08143D922599");
    private static readonly Guid IidPdfPageRenderOptions = new("3C98056F-B7CF-4C29-9A04-52D90267F425");
    private static readonly Guid IidRandomAccessStream = new("905A0FE1-BC53-11DF-8C49-001E4FC686DA");
    private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-C000-000000000046");

    // Vtable slots (Windows.winmd declaration order; 0-2 IUnknown, 3-5 IInspectable).
    private const int PdfDocumentStatics_LoadFromStreamAsync = 8;
    private const int PdfDocument_GetPage = 6;
    private const int PdfDocument_GetPageCount = 7;
    private const int PdfPage_RenderWithOptionsToStreamAsync = 7;
    private const int PdfPage_GetSize = 10;
    private const int RenderOptions_PutSourceRect = 7;
    private const int RenderOptions_PutDestinationWidth = 9;
    private const int RenderOptions_PutDestinationHeight = 11;
    private const int AsyncInfo_GetStatus = 7;
    private const int AsyncInfo_Cancel = 9;
    private const int Async_GetResults = 8; // IAsyncOperation<T> and IAsyncAction: put_Completed, get_Completed, GetResults
    private const int Stream_Read = 3; // IStream (COM): IUnknown + Read, Write, Seek
    private const int Stream_Seek = 5;

    private const int AsyncStarted = 0;
    private const int AsyncCompleted = 1;

    /// <summary>
    /// The first page with its shorter side <paramref name="shortSidePx"/> pixels (its longer side at most 4 times
    /// that: the top of a long receipt, as the card cuts it anyway), on white, as a frozen 96-DPI bitmap; or null.
    /// Never throws but for <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task<BitmapSource?> RenderAsync(string path, int shortSidePx, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Render(path, Math.Max(16, shortSidePx), cancellationToken);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static unsafe BitmapSource? Render(string path, int shortSidePx, CancellationToken cancellationToken)
    {
        int init = CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
        IntPtr input = 0, statics = 0, loading = 0, document = 0, page = 0, options = 0, memory = 0, output = 0, rendering = 0;
        try
        {
            var iidStream = IidRandomAccessStream;
            if (CreateRandomAccessStreamOnFile(path, 0 /* FileAccessMode.Read */, ref iidStream, out input) < 0
                || !GetFactory("Windows.Data.Pdf.PdfDocument", IidPdfDocumentStatics, out statics)
                || ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(statics, PdfDocumentStatics_LoadFromStreamAsync))(statics, input, &loading) < 0
                || !Await(loading, cancellationToken)
                || ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(loading, Async_GetResults))(loading, &document) < 0 || document == 0)
            {
                return null;
            }

            uint count;
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(document, PdfDocument_GetPageCount))(document, &count) < 0 || count == 0
                || ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(document, PdfDocument_GetPage))(document, 0, &page) < 0 || page == 0)
            {
                return null;
            }

            PageSize size;
            if (((delegate* unmanaged[Stdcall]<IntPtr, PageSize*, int>)Slot(page, PdfPage_GetSize))(page, &size) < 0 || !(size.Width > 0) || !(size.Height > 0))
            {
                return null;
            }

            double scale = shortSidePx / Math.Min(size.Width, size.Height);
            double longest = shortSidePx * 4.0;
            uint width = (uint)Math.Clamp(Math.Round(size.Width * scale), 1, longest);
            uint height = (uint)Math.Clamp(Math.Round(size.Height * scale), 1, longest);
            if (!CreateOptions(out options)
                || ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Slot(options, RenderOptions_PutDestinationWidth))(options, width) < 0
                || ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Slot(options, RenderOptions_PutDestinationHeight))(options, height) < 0)
            {
                return null;
            }

            if (width == (uint)longest || height == (uint)longest)
            {
                // Clamped: the top of the page at the scale of its shorter side, not the whole page squeezed.
                var top = new PageRect { Width = (float)(width / scale), Height = (float)(height / scale) };
                if (((delegate* unmanaged[Stdcall]<IntPtr, PageRect, int>)Slot(options, RenderOptions_PutSourceRect))(options, top) < 0)
                {
                    return null;
                }
            }

            memory = SHCreateMemStream(IntPtr.Zero, 0);
            if (memory == 0
                || CreateRandomAccessStreamOverStream(memory, 0 /* BSOS_DEFAULT */, ref iidStream, out output) < 0
                || ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)Slot(page, PdfPage_RenderWithOptionsToStreamAsync))(page, output, options, &rendering) < 0
                || !Await(rendering, cancellationToken)
                || ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(rendering, Async_GetResults))(rendering) < 0)
            {
                return null;
            }

            byte[]? bytes = ReadAll(memory);
            return bytes is null ? null : OfficeCover.FromBytes(bytes);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return null;
        }
        finally
        {
            foreach (var pointer in new[] { rendering, output, memory, options, page, document, loading, statics, input })
            {
                if (pointer != 0)
                {
                    Marshal.Release(pointer);
                }
            }

            if (init >= 0)
            {
                CoUninitialize(); // S_OK or S_FALSE: this call joined the MTA, so it leaves it
            }
        }
    }

    /// <summary>Waits for a WinRT async operation or action: true when it completed, false on error, cancel or timeout.</summary>
    private static unsafe bool Await(IntPtr operation, CancellationToken cancellationToken)
    {
        var iid = IidAsyncInfo;
        if (Marshal.QueryInterface(operation, in iid, out IntPtr info) < 0)
        {
            return false;
        }

        try
        {
            long deadline = Environment.TickCount64 + (long)StepTimeout.TotalMilliseconds;
            int status = AsyncStarted;
            int delay = 1;
            while (((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(info, AsyncInfo_GetStatus))(info, &status) >= 0 && status == AsyncStarted)
            {
                if (cancellationToken.IsCancellationRequested || Environment.TickCount64 > deadline)
                {
                    _ = ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(info, AsyncInfo_Cancel))(info);
                    cancellationToken.ThrowIfCancellationRequested();
                    return false;
                }

                Thread.Sleep(delay);
                delay = Math.Min(delay * 2, 20);
            }

            return status == AsyncCompleted;
        }
        finally
        {
            Marshal.Release(info);
        }
    }

    private static bool GetFactory(string className, Guid iid, out IntPtr factory)
    {
        factory = 0;
        if (WindowsCreateString(className, (uint)className.Length, out IntPtr name) < 0)
        {
            return false;
        }

        try
        {
            return RoGetActivationFactory(name, ref iid, out factory) >= 0 && factory != 0;
        }
        finally
        {
            _ = WindowsDeleteString(name);
        }
    }

    private static bool CreateOptions(out IntPtr options)
    {
        options = 0;
        const string ClassName = "Windows.Data.Pdf.PdfPageRenderOptions";
        if (WindowsCreateString(ClassName, (uint)ClassName.Length, out IntPtr name) < 0)
        {
            return false;
        }

        try
        {
            if (RoActivateInstance(name, out IntPtr instance) < 0 || instance == 0)
            {
                return false;
            }

            var iid = IidPdfPageRenderOptions;
            int hr = Marshal.QueryInterface(instance, in iid, out options);
            Marshal.Release(instance);
            return hr >= 0 && options != 0;
        }
        finally
        {
            _ = WindowsDeleteString(name);
        }
    }

    /// <summary>The bytes the page was rendered into (an IStream from SHCreateMemStream), or null.</summary>
    private static unsafe byte[]? ReadAll(IntPtr stream)
    {
        ulong length;
        if (((delegate* unmanaged[Stdcall]<IntPtr, long, uint, ulong*, int>)Slot(stream, Stream_Seek))(stream, 0, 2 /* STREAM_SEEK_END */, &length) < 0
            || length == 0 || length > int.MaxValue
            || ((delegate* unmanaged[Stdcall]<IntPtr, long, uint, ulong*, int>)Slot(stream, Stream_Seek))(stream, 0, 0 /* STREAM_SEEK_SET */, null) < 0)
        {
            return null;
        }

        var bytes = new byte[(int)length];
        uint read;
        fixed (byte* data = bytes)
        {
            if (((delegate* unmanaged[Stdcall]<IntPtr, byte*, uint, uint*, int>)Slot(stream, Stream_Read))(stream, data, (uint)bytes.Length, &read) < 0 || read != bytes.Length)
            {
                return null;
            }
        }

        return bytes;
    }

    /// <summary>The function in vtable slot <paramref name="slot"/> of the COM / WinRT object <paramref name="self"/>.</summary>
    private static unsafe void* Slot(IntPtr self, int slot) => (*(void***)self)[slot];

    /// <summary>Windows.Foundation.Size.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PageSize
    {
        public float Width;
        public float Height;
    }

    /// <summary>Windows.Foundation.Rect.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PageRect
    {
        public float X;
        public float Y;
        public float Width;
        public float Height;
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoActivateInstance(IntPtr activatableClassId, out IntPtr instance);

    [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("shcore.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int CreateRandomAccessStreamOnFile(string filePath, uint accessMode, ref Guid riid, out IntPtr stream);

    [DllImport("shcore.dll", ExactSpelling = true)]
    private static extern int CreateRandomAccessStreamOverStream(IntPtr stream, uint options, ref Guid riid, out IntPtr randomAccessStream);

    [DllImport("shlwapi.dll", ExactSpelling = true)]
    private static extern IntPtr SHCreateMemStream(IntPtr init, uint length);
}
