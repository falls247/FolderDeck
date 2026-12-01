<#
.SYNOPSIS
  Creates the verification folder for the name-lines, preview-size, type-to-search, progressive
  text preview and preview-search features (spec sections 6.1, 14, 15).

.DESCRIPTION
  Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File tools\make-feature-fixture.ps1 -OutputDir E:\tmp\feature-fixture
          add -SkipLarge to leave out the 40 MB file (text_preview\caps\bytes_40mb.log)

  The output folder must not exist yet (nothing is ever deleted or overwritten).
  Works on Windows PowerShell 5.1 and PowerShell 7. Non-ASCII names and text are written as
  \u escapes inside U '...' so the file reads the same under any code page.
  Clipboard images for "save clipboard image" come from tools\set-clipboard-image.ps1.

  Contents (relative to OutputDir):
    long_names\        names of 20 .. 255 UTF-16 units: Japanese, Latin with spaces, no break
                       chance, mixed, emoji at the end, long extension; folders too (cascade_name_lines)
    long_names_mixed\  1,200 files + 300 folders of mixed name lengths (scroll thumb with tall rows)
    type_ahead\        names for jump / cycle / search: apple, apricot, s, ss, sss, Japanese,
                       kana variants, full width, accents, Hangul
    text_preview\      small / 60 / 61 lines, 5,000-line .md, 100,000-line .log with search markers,
                       encodings, line endings, long lines, binary, empty, search cases, caps
    preview_size\      pictures of several sizes and shapes, wide text, for small / medium / large
    clipboard_target\  empty folder to save clipboard images into, and one with a long name
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$OutputDir,
    [switch]$SkipLarge
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2

function U([string]$text) { return [regex]::Unescape($text) }

$root = [System.IO.Path]::GetFullPath($OutputDir)
if (Test-Path -LiteralPath $root) {
    [Console]::Error.WriteLine("Output folder already exists, nothing was changed: $root")
    exit 1
}

$watch = [System.Diagnostics.Stopwatch]::StartNew()
$utf8 = New-Object System.Text.UTF8Encoding($false)
$utf8Bom = New-Object System.Text.UTF8Encoding($true)
$utf16Le = New-Object System.Text.UnicodeEncoding($false, $true)
$utf16Be = New-Object System.Text.UnicodeEncoding($true, $true)
try {
    $sjis = [System.Text.Encoding]::GetEncoding(932)
} catch {
    [System.Text.Encoding]::RegisterProvider([System.Text.CodePagesEncodingProvider]::Instance)
    $sjis = [System.Text.Encoding]::GetEncoding(932)
}
Add-Type -AssemblyName System.Drawing

if (-not ('FdFeatureIo' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class FdFeatureIo
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string lpPathName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    // Plain paths get the \\?\ prefix so names near 255 characters work without the
    // LongPathsEnabled policy. CREATE_NEW: an existing file is never overwritten.
    private static string Long(string path)
    {
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;
    }

    public static void CreateDirectory(string path)
    {
        if (!CreateDirectoryW(Long(path), IntPtr.Zero))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != 183) { throw new Win32Exception(error, path); }
        }
    }

    public static void WriteAllBytes(string path, byte[] data)
    {
        using (SafeFileHandle handle = CreateFileW(Long(path), 0x40000000u, 0u, IntPtr.Zero, 1u, 0x80u, IntPtr.Zero))
        {
            if (handle.IsInvalid) { throw new Win32Exception(Marshal.GetLastWin32Error(), path); }
            using (FileStream stream = new FileStream(handle, FileAccess.Write))
            {
                stream.Write(data, 0, data.Length);
            }
        }
    }
}
'@
}

function J([string]$a, [string]$b) { return [System.IO.Path]::Combine($a, $b) }

function New-Dir([string]$path) {
    [FdFeatureIo]::CreateDirectory($path)
    return $path
}

function New-Bytes([string]$path, [byte[]]$bytes) {
    [FdFeatureIo]::WriteAllBytes($path, $bytes)
}

function New-Text([string]$path, [string]$text) {
    New-Bytes $path $utf8.GetBytes($text)
}

# Writes lines from a script block with the given encoding (BOM as the encoding says) and line end.
function New-Lines([string]$path, [System.Text.Encoding]$encoding, [string]$eol, [scriptblock]$lines) {
    if ([System.IO.File]::Exists($path)) { throw "Refusing to overwrite $path" }
    $writer = New-Object System.IO.StreamWriter($path, $false, $encoding, 1048576)
    try {
        $writer.NewLine = $eol
        & $lines $writer
    } finally {
        $writer.Dispose()
    }
}

# Pads (by repeating $fill) or cuts $stem so that stem + ext is exactly $length UTF-16 units.
# A cut never splits a surrogate pair.
function Fit-Name([string]$stem, [string]$fill, [string]$ext, [int]$length) {
    $want = $length - $ext.Length
    $sb = New-Object System.Text.StringBuilder $stem
    while ($sb.Length -lt $want) { [void]$sb.Append($fill) }
    $s = $sb.ToString()
    if ($s.Length -gt $want) {
        $cut = $want
        if ($cut -gt 0 -and [char]::IsHighSurrogate($s[$cut - 1])) { $cut-- }
        $s = $s.Substring(0, $cut)
        while ($s.Length -lt $want) { $s += '_' }
    }
    $s = $s.TrimEnd(' ', '.')
    while ($s.Length -lt $want) { $s += '_' }
    return $s + $ext
}

function New-Png([int]$width, [int]$height, [int]$a, [int]$r, [int]$g, [int]$b, [string]$label) {
    $bmp = New-Object System.Drawing.Bitmap $width, $height, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $gfx = [System.Drawing.Graphics]::FromImage($bmp)
    $gfx.Clear([System.Drawing.Color]::FromArgb($a, $r, $g, $b))
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), ([Math]::Max(2, [int]($width / 100)))
    $gfx.DrawRectangle($pen, 1, 1, $width - 3, $height - 3)
    $gfx.DrawLine($pen, 0, 0, $width, $height)
    $pen.Dispose()
    $size = [Math]::Max(8, [int]([Math]::Min($width, $height) / 12))
    $font = New-Object System.Drawing.Font 'Segoe UI', $size, ([System.Drawing.GraphicsUnit]::Pixel)
    $gfx.DrawString($label, $font, [System.Drawing.Brushes]::White, 6, 6)
    $font.Dispose()
    $gfx.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return , $ms.ToArray()
}

function New-Jpeg([int]$width, [int]$height, [string]$label) {
    $bmp = New-Object System.Drawing.Bitmap $width, $height
    $gfx = [System.Drawing.Graphics]::FromImage($bmp)
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.Rectangle 0, 0, $width, $height), ([System.Drawing.Color]::SteelBlue), ([System.Drawing.Color]::Orange), 45.0
    $gfx.FillRectangle($brush, 0, 0, $width, $height)
    $brush.Dispose()
    $font = New-Object System.Drawing.Font 'Segoe UI', ([Math]::Max(8, [int]($height / 10))), ([System.Drawing.GraphicsUnit]::Pixel)
    $gfx.DrawString($label, $font, [System.Drawing.Brushes]::White, 6, 6)
    $font.Dispose()
    $gfx.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Jpeg)
    $bmp.Dispose()
    return , $ms.ToArray()
}

# Japanese sample text (written as escapes).
$jpSentence = U '\u9577\u3044\u30D5\u30A1\u30A4\u30EB\u540D\u306E\u6298\u308A\u8FD4\u3057\u3092\u78BA\u304B\u3081\u308B\u305F\u3081\u306E\u540D\u524D\u3067\u3059\u3002'
$jpMeeting = U '\u4F1A\u8B70\u8CC7\u6599'
$jpMinutes = U '\u8B70\u4E8B\u9332'
$jpReport = U '\u5831\u544A\u66F8'
$jpLine = U '\u3053\u308C\u306F\u65E5\u672C\u8A9E\u306E\u884C\u3067\u3059\u3002\u6F22\u5B57\u3068\u3072\u3089\u304C\u306A\u3068\u30AB\u30BF\u30AB\u30CA\u3092\u542B\u307F\u307E\u3059\u3002'
$enSentence = 'The quick brown fox jumps over the lazy dog and keeps on running '
$emoji = U '\uD83D\uDE00\uD83C\uDF89\uD83D\uDCC1'  # grinning face, party popper, folder

New-Dir $root | Out-Null

# --- long_names: names of 20 .. 255 characters ---------------------------------------------
$long = New-Dir (J $root 'long_names')
$lengths = @(20, 40, 60, 100, 150, 200, 255)
$made = New-Object System.Collections.ArrayList
foreach ($len in $lengths) {
    $tag = '{0:D3}' -f $len
    $names = @(
        (Fit-Name "jp_${tag}_" $jpSentence '.txt' $len),
        (Fit-Name "en_${tag}_" $enSentence '.txt' $len),
        (Fit-Name "mix_${tag}_" ("${jpMeeting}_2026-11-29_v12 " + "${jpMinutes} Draft ") '.docx' $len)
    )
    foreach ($n in $names) {
        New-Text (J $long $n) "name length $($n.Length)`r`n$n`r`n"
        [void]$made.Add($n)
    }
}
# No break chance at all: one long token of Latin letters, and one of digits.
foreach ($len in @(100, 255)) {
    $n = Fit-Name ('nobreak_{0:D3}_' -f $len) 'abcdefghij' '.txt' $len
    New-Text (J $long $n) "name length $($n.Length)"
    [void]$made.Add($n)
    $n = Fit-Name ('digits_{0:D3}_' -f $len) '0123456789' '.log' $len
    New-Text (J $long $n) "name length $($n.Length)"
    [void]$made.Add($n)
}
# Emoji (surrogate pairs) close to the 255 limit, and a long extension.
$n = Fit-Name 'emoji_255_' ($jpSentence + $emoji) '.txt' 255
New-Text (J $long $n) "name length $($n.Length)"
[void]$made.Add($n)
$n = Fit-Name 'longext_200_' $jpSentence '.backup-2026-11-29-final' 200
New-Text (J $long $n) "name length $($n.Length)"
[void]$made.Add($n)
# Short names next to the long ones keep their one-line row height.
foreach ($s in @('a.txt', 'short.txt', ($jpReport + '.txt'))) {
    New-Text (J $long $s) 'short'
}
# Folders with long names: hover them for a flyout whose own rows are long, too.
foreach ($len in @(60, 150, 255)) {
    $dir = New-Dir (J $long (Fit-Name ('dir_jp_{0:D3}_' -f $len) $jpSentence '' $len))
    foreach ($inner in @(40, 120, 255)) {
        New-Text (J $dir (Fit-Name ('inner_{0:D3}_' -f $inner) $jpSentence '.txt' $inner)) 'inner'
    }
    New-Text (J $dir 'short.txt') 'short'
    $sub = New-Dir (J $dir (Fit-Name 'sub_en_' $enSentence '' 120))
    New-Text (J $sub (Fit-Name 'leaf_' $enSentence '.txt' 200)) 'leaf'
}
$dir = New-Dir (J $long (Fit-Name 'dir_en_255_' $enSentence '' 255))
New-Text (J $dir (Fit-Name 'inner_en_255_' $enSentence '.txt' 255)) 'inner'
New-Text (J $dir 'short.txt') 'short'
$maxNameLength = ($made | ForEach-Object { $_.Length } | Measure-Object -Maximum).Maximum

# --- long_names_mixed: 1,200 files and 300 folders of mixed lengths -------------------------
$mixed = New-Dir (J $root 'long_names_mixed')
$rand = New-Object System.Random 20261129
for ($i = 1; $i -le 1200; $i++) {
    $roll = $rand.Next(100)
    if ($roll -lt 55) { $len = $rand.Next(10, 30) }
    elseif ($roll -lt 85) { $len = $rand.Next(30, 120) }
    else { $len = $rand.Next(120, 256) }
    if ($rand.Next(2) -eq 0) { $fill = $jpSentence } else { $fill = $enSentence }
    New-Text (J $mixed (Fit-Name ('{0:D4}_' -f $i) $fill '.txt' $len)) "$i"
}
$mixedFolders = New-Dir (J $mixed '_folders_300')
for ($i = 1; $i -le 300; $i++) {
    $len = $rand.Next(8, 256)
    if ($rand.Next(2) -eq 0) { $fill = $jpSentence } else { $fill = $enSentence }
    $d = New-Dir (J $mixedFolders (Fit-Name ('f{0:D3}_' -f $i) $fill '' $len))
    if ($i % 25 -eq 1) { New-Text (J $d 'readme.txt') "$i" }
}

# --- type_ahead: jump, cycle and search ----------------------------------------------------
$type = New-Dir (J $root 'type_ahead')
$typeNames = @(
    'apple.txt', 'apricot.txt', 'avocado.txt', 'banana.txt', 'blueberry.txt', 'cherry.txt',
    'Apple Pie.txt', 'APPLE_UPPER.txt',
    's1.txt', 's2.txt', 's3.txt', 'sa.txt', 'ssa.txt', 'sss.txt', 'ss.txt',
    'a b.txt', 'a_b.txt', 'ab.txt', 'abc.txt', 'b a.txt',
    '10.txt', '2.txt', '1x.txt',
    (U '\u4F1A\u8B70\u8CC7\u6599.txt'),
    (U '\u4F1A\u8B70\u5BA4\u4E88\u7D04.txt'),
    (U '\u5B9A\u4F8B\u4F1A\u8B70\u30E1\u30E2.txt'),   # (match in the middle)
    (U '\u8B70\u4E8B\u9332.txt'),
    (U '\u304B\u3044\u304E.txt'),   # (hiragana)
    (U '\u30AB\u30A4\u30AE.txt'),   # (katakana)
    (U '\uFF76\uFF72\uFF77\uFF9E.txt'),   # (half-width katakana)
    (U '\u6253\u5408\u305B.txt'),
    (U '\uFF41\uFF42\uFF43.txt'),   # (full-width)
    (U '\uFF21\uFF22\uFF23_upper.txt'),   # (full-width)
    (U 'caf\u00E9.txt'),   # cafe with an acute accent
    'cafe.txt',
    (U '\u00C9bauche.txt'),   # Ebauche with an acute accent
    (U '\uD68C\uC758.txt'),   # (Hangul)
    (U '\u3000leading ideographic space.txt')
)
foreach ($n in $typeNames) { New-Text (J $type $n) $n }
$typeSub = New-Dir (J $type 'subfolder')
New-Text (J $typeSub (U '\u4F1A\u8B70_in_subfolder.txt')) 'found by the subfolder search'
New-Text (J $typeSub 'apple_in_subfolder.txt') 'found by the subfolder search'
foreach ($d in @('alpha_folder', 'beta_folder', (U '\u4F1A\u8B70_folder'))) { New-Dir (J $type $d) | Out-Null }

# --- text_preview ----------------------------------------------------------------------------
$text = New-Dir (J $root 'text_preview')

New-Lines (J $text 'small_2_lines.txt') $utf8 "`r`n" { param($w) $w.WriteLine('first line'); $w.Write('second line, no break at the end') }
New-Lines (J $text 'lines_060.txt') $utf8 "`r`n" { param($w) for ($i = 1; $i -le 60; $i++) { $w.WriteLine("line $i of 60") } }
New-Lines (J $text 'lines_061.txt') $utf8 "`r`n" { param($w) for ($i = 1; $i -le 61; $i++) { $w.WriteLine("line $i of 61") } }
New-Lines (J $text 'lines_3000_jp.txt') $utf8 "`r`n" { param($w) for ($i = 1; $i -le 3000; $i++) { $w.WriteLine(('{0:D4} ' -f $i) + $jpLine) } }

New-Lines (J $text 'readme_5000.md') $utf8 "`n" {
    param($w)
    $n = 0
    $section = 0
    while ($n -lt 5000) {
        $section++
        $w.WriteLine("## Section $section"); $n++
        $w.WriteLine(''); $n++
        $w.WriteLine("Paragraph for section $section. " + $jpLine); $n++
        $w.WriteLine(''); $n++
        $w.WriteLine("- item $section.1"); $w.WriteLine("- item $section.2"); $w.WriteLine("  - nested $section.2.1"); $n += 3
        $w.WriteLine('```powershell'); $w.WriteLine("Get-ChildItem -Path C:\section$section"); $w.WriteLine('```'); $n += 3
        $w.WriteLine('| col A | col B |'); $w.WriteLine('|---|---|'); $w.WriteLine("| $section | value |"); $n += 3
        $w.WriteLine(''); $n++
    }
}

# 100,000 lines: more than the 50,000-line cap. Search markers at known lines.
$markers = @{
    5     = 'NEEDLE-START first marker (upper case)'
    12    = 'needle-lower marker in lower case'
    20    = (U '\uFF2E\uFF25\uFF25\uFF24\uFF2C\uFF25 full-width marker')
    1500  = 'NEEDLE-AFTER-EXCERPT (beyond the first 60 lines)'
    25000 = 'needle-middle marker'
    30000 = (U '\uFF76\uFF9E\uFF72\uFF84\uFF9E half-width katakana guide')
    31000 = (U '\u30AC\u30A4\u30C9 full-width katakana guide')
    32000 = (U '\u304C\u3044\u3069 hiragana guide')
    49990 = 'NEEDLE-END near the 50,000-line cap'
    60000 = 'NEEDLE-BEYOND-CAP must not be found (past 50,000 lines)'
}
$levels = @('INFO ', 'DEBUG', 'WARN ', 'INFO ', 'ERROR', 'INFO ')
New-Lines (J $text 'app_100k.log') $utf8 "`r`n" {
    param($w)
    $t0 = New-Object DateTime 2026, 11, 29, 9, 0, 0
    for ($i = 1; $i -le 100000; $i++) {
        $stamp = $t0.AddMilliseconds($i * 137).ToString('yyyy-MM-dd HH:mm:ss.fff')
        if ($markers.ContainsKey($i)) {
            $w.WriteLine("$stamp [INFO ] line $i $($markers[$i])")
        } else {
            $w.WriteLine("$stamp [$($levels[$i % 6])] line $i worker-$($i % 8) processed item $($i * 7) in $($i % 97) ms")
        }
    }
}

# Encodings: the same Japanese content, 2,000 lines each (crosses the 64 KB excerpt and 128 KB chunks).
$enc = New-Dir (J $text 'encodings')
$encBody = { param($w) for ($i = 1; $i -le 2000; $i++) { $w.WriteLine(('{0:D4} ' -f $i) + $jpLine + ' ABC abc 123') } }
New-Lines (J $enc 'utf8_bom.txt') $utf8Bom "`r`n" $encBody
New-Lines (J $enc 'utf8_no_bom.txt') $utf8 "`r`n" $encBody
New-Lines (J $enc 'shift_jis.txt') $sjis "`r`n" $encBody
New-Lines (J $enc 'utf16le_bom.txt') $utf16Le "`r`n" $encBody
New-Lines (J $enc 'utf16be_bom.txt') $utf16Be "`r`n" $encBody
# ASCII for the first ~300 KB, then Japanese: the encoding is decided only in a later chunk.
$asciiThen = {
    param($w, $label)
    for ($i = 1; $i -le 5000; $i++) { $w.WriteLine(('{0:D5} plain ASCII line before the {1} part, padded to make it long enough' -f $i, $label)) }
    for ($i = 1; $i -le 1000; $i++) { $w.WriteLine(('{0:D5} ' -f $i) + $jpLine) }
}
New-Lines (J $enc 'ascii_then_shift_jis.txt') $sjis "`r`n" { param($w) & $asciiThen $w 'Shift_JIS' }
New-Lines (J $enc 'ascii_then_utf8.txt') $utf8 "`r`n" { param($w) & $asciiThen $w 'UTF-8' }

# Line ends.
$eol = New-Dir (J $text 'line_endings')
$eolBody = { param($w) for ($i = 1; $i -le 3000; $i++) { $w.WriteLine("line $i of 3000") } }
New-Lines (J $eol 'crlf.txt') $utf8 "`r`n" $eolBody
New-Lines (J $eol 'lf.txt') $utf8 "`n" $eolBody
New-Lines (J $eol 'cr_only.txt') $utf8 "`r" $eolBody
New-Lines (J $eol 'mixed.txt') $utf8 "`n" {
    param($w)
    for ($i = 1; $i -le 3000; $i++) {
        $end = @("`r`n", "`n", "`r")[$i % 3]
        $w.Write("line $i of 3000 (mixed line ends)$end")
    }
}

# Long lines: no break at all, lines longer than a 128 KB chunk, tabs, wide Japanese lines.
$ll = New-Dir (J $text 'long_lines')
New-Lines (J $ll 'one_line_500kb.txt') $utf8 "`n" {
    param($w)
    $piece = 'no-line-break-' * 10
    for ($i = 0; $i -lt 3600; $i++) { $w.Write($piece) }
}
New-Lines (J $ll 'chunk_long_lines.txt') $utf8 "`r`n" {
    param($w)
    for ($k = 1; $k -le 5; $k++) {
        $w.WriteLine("short line before long line $k")
        $w.WriteLine(("LONG-$k-" + ('x' * 300000)))
    }
    for ($i = 1; $i -le 200; $i++) { $w.WriteLine("short line $i after the long lines") }
}
New-Lines (J $ll 'tabs.tsv') $utf8 "`r`n" {
    param($w)
    $w.WriteLine("id`tname`tcity`tnote")
    for ($i = 1; $i -le 3000; $i++) { $w.WriteLine("$i`tname $i`tcity $($i % 50)`t" + ("`t" * ($i % 4)) + 'tab-indented') }
}
New-Lines (J $ll 'wide_jp_lines.txt') $utf8 "`r`n" {
    param($w)
    $wide = $jpLine * 20
    for ($i = 1; $i -le 2000; $i++) { $w.WriteLine(('{0:D4} ' -f $i) + $wide) }
}

# Odd files: empty, BOM only, binary (NUL bytes: no text preview), one huge line in .log.
$odd = New-Dir (J $text 'odd')
New-Bytes (J $odd 'empty.txt') ([byte[]]@())
New-Bytes (J $odd 'bom_only.txt') ([byte[]](0xEF, 0xBB, 0xBF))
$bin = New-Object byte[] 4096
for ($i = 0; $i -lt $bin.Length; $i++) { $bin[$i] = [byte]($i % 256) }
New-Bytes (J $odd 'binary.log') $bin
New-Lines (J $odd 'only_blank_lines.txt') $utf8 "`r`n" { param($w) for ($i = 1; $i -le 5000; $i++) { $w.WriteLine('') } }

# Search cases for F3 (preview search): case, width, kana, long-line positions.
$find = New-Dir (J $text 'search')
New-Lines (J $find 'find_cases.txt') $utf8 "`r`n" {
    param($w)
    $w.WriteLine('Error at the start (title case)')
    $w.WriteLine('ERROR in upper case')
    $w.WriteLine('error in lower case')
    $w.WriteLine((U '\uFF45\uFF52\uFF52\uFF4F\uFF52 in full width'))
    $w.WriteLine((U '\u30A8\u30E9\u30FC katakana'))
    $w.WriteLine((U '\uFF74\uFF97\uFF70 half-width katakana'))
    $w.WriteLine((U '\u3048\u3089\u30FC hiragana'))
    $w.WriteLine((U '\u30AC and \uFF76\uFF9E (voiced mark joined and split)'))
    $w.WriteLine(('.' * 30) + 'error at column 31')
    $w.WriteLine(('.' * 150) + 'error at column 151')
    $w.WriteLine(('.' * 250) + 'error at column 251 (inside the 1,000-character cut: scroll sideways)')
    $w.WriteLine(('.' * 1050) + 'error at column 1051 (cut away: not shown)')
    $w.WriteLine('error error error three times on one line')
    $w.WriteLine("tab`tseparated`terror")
    for ($i = 1; $i -le 3000; $i++) {
        if ($i % 500 -eq 0) { $w.WriteLine("filler $i with error inside") } else { $w.WriteLine("filler $i") }
    }
    $w.WriteLine('LAST-LINE error at the end of the file')
}

# Caps: bytes before lines (40 MB of 1,000-character lines), and a file that is easy to append to.
$caps = New-Dir (J $text 'caps')
if (-not $SkipLarge) {
    New-Lines (J $caps 'bytes_40mb.log') $utf8 "`r`n" {
        param($w)
        $pad = 'y' * 980
        for ($i = 1; $i -le 40000; $i++) { $w.WriteLine(('{0:D6} ' -f $i) + $pad) }
    }
}
$growing = J $caps 'growing.log'
New-Lines $growing $utf8 "`r`n" { param($w) for ($i = 1; $i -le 200; $i++) { $w.WriteLine("seed line $i") } }

# --- preview_size: pictures and text to compare small / medium / large ----------------------
$ps = New-Dir (J $root 'preview_size')
New-Bytes (J $ps 'landscape_4000x3000.png') (New-Png 4000 3000 255 40 110 170 'landscape 4000x3000')
New-Bytes (J $ps 'portrait_1000x4000.png') (New-Png 1000 4000 255 150 70 40 'portrait 1000x4000')
New-Bytes (J $ps 'square_1024.png') (New-Png 1024 1024 255 60 140 60 'square 1024')
New-Bytes (J $ps 'wide_3000x300.png') (New-Png 3000 300 255 120 60 150 'wide 3000x300')
New-Bytes (J $ps 'tiny_16x16.png') (New-Png 16 16 255 200 30 30 '')
New-Bytes (J $ps 'small_200x150.png') (New-Png 200 150 255 30 90 200 '200x150')
New-Bytes (J $ps 'transparent_600x400.png') (New-Png 600 400 96 0 120 255 'semi-transparent')
New-Bytes (J $ps 'photo_1920x1080.jpg') (New-Jpeg 1920 1080 'photo 1920x1080')
New-Lines (J $ps 'wide_text.txt') $utf8 "`r`n" { param($w) for ($i = 1; $i -le 400; $i++) { $w.WriteLine(('{0:D3} ' -f $i) + ('0123456789' * 19)) } }
New-Lines (J $ps 'short_text.txt') $utf8 "`r`n" { param($w) $w.WriteLine('three'); $w.WriteLine('short'); $w.WriteLine('lines') }

# --- clipboard_target: where clipboard images are saved ----------------------------------------
$clip = New-Dir (J $root 'clipboard_target')
New-Dir (J $clip 'save_here') | Out-Null
New-Dir (J $clip (Fit-Name 'save_here_long_' $jpSentence '' 120)) | Out-Null
$existing = New-Dir (J $clip 'with_existing_files')
New-Bytes (J $existing 'existing.png') (New-Png 64 64 255 90 90 90 'old')

# --- summary ---------------------------------------------------------------------------------
$largeNote = 'caps\bytes_40mb.log (40,000 lines x 1,000 chars: the 32 MB cap comes first)'
if ($SkipLarge) { $largeNote = 'caps\bytes_40mb.log skipped (-SkipLarge)' }
$info = @"
FolderDeck feature fixture
created : $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')
root    : $root

long_names        names of 20, 40, 60, 100, 150, 200, 255 characters (jp_ / en_ / mix_),
                  nobreak_ / digits_ (no break chance), emoji_255 (surrogates), longext_200,
                  short names, and folders dir_jp_060 / 150 / 255, dir_en_255 with long inner names
                  longest name: $maxNameLength characters (Windows limit: 255)
long_names_mixed  1,200 files + _folders_300 of mixed lengths (scroll with cascade_name_lines 3 / 15)
type_ahead        a / ab / aa / ssa / sss / a<space>b, Japanese (IME), kana and width variants,
                  subfolder\ for the subfolder search
text_preview      small_2_lines (no continuation), lines_060 / lines_061 (excerpt boundary),
                  lines_3000_jp, readme_5000.md, app_100k.log (50,000-line cap, NEEDLE markers at
                  lines 5, 12, 20, 1500, 25000, 30000-32000 kana, 49990, 60000 = beyond the cap),
                  encodings\ (UTF-8 +-BOM, Shift_JIS, UTF-16 LE/BE, ASCII then Shift_JIS / UTF-8),
                  line_endings\ (CRLF, LF, CR, mixed), long_lines\ (500 KB single line,
                  300 KB lines, tabs, wide Japanese), odd\ (empty, BOM only, binary, blank lines),
                  search\find_cases.txt (F3: case / width / kana / column 31, 151, 251, 1051),
                  $largeNote,
                  caps\growing.log (append while the preview reads, see below)
preview_size      pictures 4000x3000, 1000x4000, 1024, 3000x300, 16x16, 200x150, semi-transparent,
                  JPEG 1920x1080, wide_text.txt, short_text.txt
clipboard_target  save_here\, a folder with a long name, with_existing_files\

Put an image on the clipboard (PNG / DIB / DIBV5 / bitmap / text):
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\set-clipboard-image.ps1 -Format png

Append to growing.log every 0.5 s (Ctrl+C to stop):
  powershell -NoProfile -Command "while (`$true) { Add-Content -LiteralPath '$growing' ('{0:HH:mm:ss.fff} appended' -f (Get-Date)); Start-Sleep -Milliseconds 500 }"
"@
New-Bytes (J $root '_fixture_info.txt') $utf8.GetBytes($info)

$watch.Stop()
Write-Output $info
Write-Output ("done in {0:N1} s" -f $watch.Elapsed.TotalSeconds)
