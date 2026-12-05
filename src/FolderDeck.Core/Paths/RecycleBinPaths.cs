namespace FolderDeck.Core.Paths;

/// <summary>
/// ごみ箱 as a place of the app: <see cref="Root"/> (the items of every drive's Recycle Bin, listed by
/// the app's own reader of the $I files instead of the file system) and the $R items under
/// <c>X:\$Recycle.Bin\&lt;SID&gt;\</c>, whose contents are ordinary folders and files the app shows
/// read-only. Strings only: nothing here touches the disk.
/// </summary>
public static class RecycleBinPaths
{
    /// <summary>ごみ箱, as Explorer's parsing name of its Recycle Bin folder (「エクスプローラーで表示」 opens it); never a file system path.</summary>
    public const string Root = "::{645FF040-5081-101B-9F08-00AA002F954E}";

    public const string RootName = "ごみ箱";

    private const string BinFolderName = "$Recycle.Bin";

    public static bool IsRoot(string? path) =>
        path is not null && PathTools.Comparer.Equals(path.Trim().TrimEnd('\\'), Root);

    /// <summary>True for <see cref="Root"/> and for everything inside a drive's Recycle Bin (<c>X:\$Recycle.Bin\…</c>).</summary>
    public static bool IsInBin(string? path) => IsRoot(path) || TopItemOf(path) is not null;

    /// <summary>
    /// The item of the Recycle Bin that holds <paramref name="path"/> (<c>X:\$Recycle.Bin\&lt;SID&gt;\$R…</c>:
    /// a deleted file or folder), <paramref name="path"/> itself when it is one; null outside the bin and
    /// for the bin's own folders (<c>$Recycle.Bin</c>, <c>&lt;SID&gt;</c>).
    /// </summary>
    public static string? TopItemOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string plain = PathTools.WithoutExtendedPrefix(path.Trim()).TrimEnd('\\', '/');
        string[] parts = plain.Split('\\', '/');
        if (parts.Length < 4 || parts[0].Length != 2 || parts[0][1] != ':' || !char.IsAsciiLetter(parts[0][0])
            || !PathTools.Comparer.Equals(parts[1], BinFolderName) || parts[2].Length == 0
            || !parts[3].StartsWith("$R", StringComparison.OrdinalIgnoreCase) || parts[3].Length <= 2)
        {
            return null;
        }

        return string.Join('\\', parts, 0, 4);
    }

    /// <summary>True for a deleted file or folder itself (<c>X:\$Recycle.Bin\&lt;SID&gt;\$R…</c>), not for what lies inside one.</summary>
    public static bool IsTopItem(string? path) =>
        TopItemOf(path) is { } top && PathTools.PathEquals(top, PathTools.WithoutExtendedPrefix(path!.Trim()).TrimEnd('\\', '/'));

    /// <summary><see cref="Root"/> for a deleted item (<see cref="IsTopItem"/>); null for everything else (its parent is <see cref="PathTools.ParentOf"/>'s).</summary>
    public static string? ParentOf(string? path) => IsTopItem(path) ? Root : null;

    /// <summary>The $I file that describes a $R item (same folder, <c>$R</c> → <c>$I</c>).</summary>
    public static string InfoFileOf(string binPath)
    {
        string folder = PathTools.ParentOf(binPath);
        string name = Path.GetFileName(PathTools.TrimTrailingSeparators(binPath));
        return Path.Combine(folder, "$I" + name[2..]);
    }
}
