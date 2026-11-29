<#
.SYNOPSIS
  Puts a test image on the clipboard in one chosen format, for "save clipboard image"
  (spec sections 9 and 10).

.DESCRIPTION
  Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File tools\set-clipboard-image.ps1 -Format png
          ... -Format dibv5 -Width 1920 -Height 1080
          ... -Format png -Image E:\tmp\feature-fixture\preview_size\photo_1920x1080.jpg

  Only the formats named below are put on the clipboard (raw Win32, no WinForms extras), so each
  reading path of FolderDeck can be tried on its own:
    png      registered "PNG" format only (browsers, Snipping Tool)
    dib      CF_DIB, 24 bpp, BI_RGB, bottom-up
    dib32    CF_DIB, 32 bpp, BI_RGB, 40-byte header: the 4th byte must be treated as opaque
    dibv5    CF_DIBV5, 32 bpp, BI_BITFIELDS with an alpha mask (semi-transparent pixels kept)
    dibv5td  as dibv5 but top-down (negative height)
    bitmap   CF_BITMAP only (Windows makes CF_DIB / CF_DIBV5 from it, like Paint)
    browser  "PNG" + CF_DIBV5, the way browsers copy an image
    text     CF_UNICODETEXT only: the menu item must be disabled, Ctrl+S says there is no image
    clear    empties the clipboard
  Without -Image a picture with a semi-transparent band and the format name is drawn.
  Large sizes (for example -Width 9000 -Height 8000 with dib32, about 288 MB) check the 256 MB cap.
  Needs a single-threaded apartment: Windows PowerShell 5.1 is STA by default; for pwsh use -STA.
#>
param(
    [ValidateSet('png', 'dib', 'dib32', 'dibv5', 'dibv5td', 'bitmap', 'browser', 'text', 'clear')]
    [string]$Format = 'png',
    [string]$Image,
    [int]$Width = 480,
    [int]$Height = 320
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2

if ([System.Threading.Thread]::CurrentThread.GetApartmentState() -ne [System.Threading.ApartmentState]::STA) {
    [Console]::Error.WriteLine('Run this script in a single-threaded apartment (powershell.exe, or pwsh -STA).')
    exit 1
}

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms

if (-not ('FdClipboardWriter' -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing, System.Windows.Forms -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

public static class FdClipboardWriter
{
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint RegisterClipboardFormatW(string lpszFormat);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalFree(IntPtr hMem);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool DeleteObject(IntPtr hObject);

    public const uint CF_BITMAP = 2;
    public const uint CF_DIB = 8;
    public const uint CF_UNICODETEXT = 13;
    public const uint CF_DIBV5 = 17;

    public static uint PngFormat { get { return RegisterClipboardFormatW("PNG"); } }

    // formats[i] is put with blocks[i]; a null block with CF_BITMAP puts the bitmap's HBITMAP.
    public static void Put(uint[] formats, byte[][] blocks, Bitmap bitmap)
    {
        var owner = new NativeWindow();
        owner.CreateHandle(new CreateParams());
        try
        {
            bool open = false;
            for (int i = 0; i < 20 && !open; i++)
            {
                open = OpenClipboard(owner.Handle);
                if (!open) { Thread.Sleep(50); }
            }
            if (!open) { throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenClipboard"); }
            try
            {
                if (!EmptyClipboard()) { throw new Win32Exception(Marshal.GetLastWin32Error(), "EmptyClipboard"); }
                for (int i = 0; i < formats.Length; i++)
                {
                    if (formats[i] == CF_BITMAP)
                    {
                        IntPtr hbm = bitmap.GetHbitmap();
                        if (SetClipboardData(CF_BITMAP, hbm) == IntPtr.Zero)
                        {
                            int error = Marshal.GetLastWin32Error();
                            DeleteObject(hbm);
                            throw new Win32Exception(error, "SetClipboardData CF_BITMAP");
                        }
                        continue;
                    }
                    byte[] data = blocks[i];
                    IntPtr mem = GlobalAlloc(0x0002, new UIntPtr((ulong)data.LongLength)); // GMEM_MOVEABLE
                    if (mem == IntPtr.Zero) { throw new Win32Exception(Marshal.GetLastWin32Error(), "GlobalAlloc"); }
                    IntPtr p = GlobalLock(mem);
                    Marshal.Copy(data, 0, p, data.Length);
                    GlobalUnlock(mem);
                    if (SetClipboardData(formats[i], mem) == IntPtr.Zero)
                    {
                        int error = Marshal.GetLastWin32Error();
                        GlobalFree(mem);
                        throw new Win32Exception(error, "SetClipboardData " + formats[i]);
                    }
                }
            }
            finally
            {
                CloseClipboard();
            }
        }
        finally
        {
            owner.DestroyHandle();
        }
    }

    public static byte[] Png(Bitmap bitmap)
    {
        using (var ms = new MemoryStream())
        {
            bitmap.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
    }

    // Straight (not premultiplied) BGRA rows, top row first.
    private static byte[] Bgra(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        BitmapData d = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = bitmap.Width * 4;
            byte[] pixels = new byte[(long)stride * bitmap.Height];
            for (int y = 0; y < bitmap.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(d.Scan0, y * d.Stride), pixels, y * stride, stride);
            }
            return pixels;
        }
        finally
        {
            bitmap.UnlockBits(d);
        }
    }

    // CF_DIB / CF_DIBV5 block: header + pixels (no file header). bits 24 or 32.
    public static byte[] Dib(Bitmap bitmap, int bits, bool v5, bool topDown)
    {
        int w = bitmap.Width, h = bitmap.Height;
        byte[] src = Bgra(bitmap);
        int stride = ((w * bits + 31) / 32) * 4;
        int headerSize = v5 ? 124 : 40;
        long imageSize = (long)stride * h;
        byte[] block = new byte[headerSize + imageSize];
        using (var bw = new BinaryWriter(new MemoryStream(block)))
        {
            bw.Write(headerSize);
            bw.Write(w);
            bw.Write(topDown ? -h : h);
            bw.Write((short)1);
            bw.Write((short)bits);
            bw.Write(v5 ? 3 : 0);             // BI_BITFIELDS : BI_RGB
            bw.Write((int)imageSize);
            bw.Write(2835); bw.Write(2835);    // 72 dpi
            bw.Write(0); bw.Write(0);
            if (v5)
            {
                bw.Write(0x00FF0000); bw.Write(0x0000FF00); bw.Write(0x000000FF); bw.Write(unchecked((int)0xFF000000));
                bw.Write(0x73524742);         // LCS_sRGB
                bw.Write(new byte[36]);       // endpoints
                bw.Write(0); bw.Write(0); bw.Write(0); // gamma
                bw.Write(4);                  // LCS_GM_IMAGES
                bw.Write(0); bw.Write(0); bw.Write(0); // profile data, size, reserved
            }
        }
        for (int y = 0; y < h; y++)
        {
            int row = topDown ? y : h - 1 - y;
            long dst = headerSize + (long)row * stride;
            for (int x = 0; x < w; x++)
            {
                int s = (y * w + x) * 4;
                long o = dst + x * (bits / 8);
                block[o] = src[s]; block[o + 1] = src[s + 1]; block[o + 2] = src[s + 2];
                if (bits == 32) { block[o + 3] = src[s + 3]; }
            }
        }
        return block;
    }

    public static byte[] Text(string text)
    {
        return System.Text.Encoding.Unicode.GetBytes(text + "\0");
    }
}
'@
}

function New-TestBitmap([int]$width, [int]$height, [string]$label) {
    $bmp = New-Object System.Drawing.Bitmap $width, $height, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $gfx = [System.Drawing.Graphics]::FromImage($bmp)
    $gfx.Clear([System.Drawing.Color]::FromArgb(255, 37, 99, 235))
    $band = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(110, 255, 160, 0))
    $gfx.FillRectangle($band, 0, [int]($height * 0.55), $width, [int]($height * 0.3))
    $band.Dispose()
    $gfx.CompositingMode = [System.Drawing.Drawing2D.CompositingMode]::SourceCopy
    $clearBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(0, 0, 0, 0))
    $gfx.FillRectangle($clearBrush, [int]($width * 0.75), 0, [int]($width * 0.25), [int]($height * 0.25))
    $clearBrush.Dispose()
    $gfx.CompositingMode = [System.Drawing.Drawing2D.CompositingMode]::SourceOver
    $size = [Math]::Max(10, [int]([Math]::Min($width, $height) / 10))
    $font = New-Object System.Drawing.Font 'Segoe UI', $size, ([System.Drawing.GraphicsUnit]::Pixel)
    $gfx.DrawString($label, $font, [System.Drawing.Brushes]::White, 8, 8)
    $font.Dispose()
    $gfx.Dispose()
    return $bmp
}

$bitmap = $null
try {
    if ($Format -eq 'clear') {
        [FdClipboardWriter]::Put([uint32[]]@(), [byte[][]]@(), $null)
        Write-Output 'clipboard emptied'
        exit 0
    }
    if ($Format -eq 'text') {
        [FdClipboardWriter]::Put([uint32[]]@([FdClipboardWriter]::CF_UNICODETEXT), [byte[][]]@(, [FdClipboardWriter]::Text('FolderDeck: text only, no image')), $null)
        Write-Output 'clipboard: CF_UNICODETEXT only'
        exit 0
    }

    if ($Image) {
        $loaded = [System.Drawing.Image]::FromFile([System.IO.Path]::GetFullPath($Image))
        $bitmap = New-Object System.Drawing.Bitmap $loaded
        $loaded.Dispose()
    } else {
        $bitmap = New-TestBitmap $Width $Height ("$Format $($Width)x$($Height) " + (Get-Date -Format 'HH:mm:ss'))
    }

    $png = [FdClipboardWriter]::PngFormat
    switch ($Format) {
        'png'     { $formats = @($png); $blocks = @(, [FdClipboardWriter]::Png($bitmap)) }
        'dib'     { $formats = @([FdClipboardWriter]::CF_DIB); $blocks = @(, [FdClipboardWriter]::Dib($bitmap, 24, $false, $false)) }
        'dib32'   { $formats = @([FdClipboardWriter]::CF_DIB); $blocks = @(, [FdClipboardWriter]::Dib($bitmap, 32, $false, $false)) }
        'dibv5'   { $formats = @([FdClipboardWriter]::CF_DIBV5); $blocks = @(, [FdClipboardWriter]::Dib($bitmap, 32, $true, $false)) }
        'dibv5td' { $formats = @([FdClipboardWriter]::CF_DIBV5); $blocks = @(, [FdClipboardWriter]::Dib($bitmap, 32, $true, $true)) }
        'bitmap'  { $formats = @([FdClipboardWriter]::CF_BITMAP); $blocks = @(, $null) }
        'browser' { $formats = @($png, [FdClipboardWriter]::CF_DIBV5); $blocks = @([FdClipboardWriter]::Png($bitmap), [FdClipboardWriter]::Dib($bitmap, 32, $true, $false)) }
    }
    [FdClipboardWriter]::Put([uint32[]]$formats, [byte[][]]$blocks, $bitmap)
    $bytes = ($blocks | Where-Object { $_ -ne $null } | ForEach-Object { $_.Length } | Measure-Object -Sum).Sum
    Write-Output ("clipboard: {0} {1}x{2}, {3:N0} bytes" -f $Format, $bitmap.Width, $bitmap.Height, $bytes)
} finally {
    if ($bitmap) { $bitmap.Dispose() }
}
