namespace FolderDeck.Core.Paths;

/// <summary>
/// The two places of the network that are not folders: ネットワーク itself (<see cref="Root"/>, the
/// computers on the network) and a computer (<c>\\server</c>, its shares). Both are listed by the
/// network browser instead of the file system; a share (<c>\\server\share</c>) and everything below
/// it is an ordinary folder. Strings only: nothing here touches the network.
/// </summary>
public static class NetworkPaths
{
    /// <summary>
    /// ネットワーク, as Explorer's parsing name of its Network folder: Explorer opens it as it is
    /// (「エクスプローラーで表示」), and it can never be a file system path.
    /// </summary>
    public const string Root = "::{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}";

    public const string RootName = "ネットワーク";

    public static bool IsRoot(string? path) =>
        path is not null && PathTools.Comparer.Equals(path.Trim().TrimEnd('\\'), Root);

    /// <summary>
    /// True for a computer: <c>\\server</c> (also <c>\\server\</c>, <c>\\?\UNC\server</c>). Not for
    /// a share, a device path (<c>\\?\C:</c>, <c>\\.\pipe</c>) or a local path.
    /// </summary>
    public static bool IsServer(string? path) => ServerName(path) is not null;

    /// <summary>ネットワーク or a computer: listed by the network browser, never by the file system.</summary>
    public static bool IsVirtual(string? path) => IsRoot(path) || IsServer(path);

    /// <summary>
    /// The place above <paramref name="path"/> that the file system does not know: a computer for
    /// the root of one of its shares (<c>\\server\share</c> → <c>\\server</c>), ネットワーク for a
    /// computer. Null for everything else (ネットワーク itself, a folder: its parent is
    /// <see cref="PathTools.ParentOf"/>'s).
    /// </summary>
    public static string? ParentOf(string? path)
    {
        if (path is null || IsRoot(path))
        {
            return null;
        }

        if (IsServer(path))
        {
            return Root;
        }

        string plain = PathTools.WithoutExtendedPrefix(path.Trim()).TrimEnd('\\', '/');
        if (!plain.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        string[] parts = plain[2..].Split('\\', '/');
        return parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0 && !IsDeviceName(parts[0])
            ? @"\\" + parts[0]
            : null;
    }

    /// <summary>ネットワーク, a computer, or the root of a share (<c>\\server\share</c>): a place whose contents live across the network.</summary>
    public static bool IsNetworkPlaceOrShare(string? path) => IsVirtual(path) || (ParentOf(path) is { } parent && IsServer(parent));

    /// <summary>The computer in its plain form (<c>\\?\UNC\server\</c> → <c>\\server</c>), or null when <paramref name="path"/> is not one.</summary>
    public static string? NormalizeServer(string? path) => ServerName(path) is { } name ? @"\\" + name : null;

    /// <summary>ネットワーク for <see cref="Root"/>, the name of a computer (<c>\\server</c> → <c>server</c>); otherwise <see cref="PathTools.DisplayName"/>.</summary>
    public static string DisplayName(string path) =>
        IsRoot(path) ? RootName : ServerName(path) ?? PathTools.DisplayName(path);

    private static string? ServerName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string plain = PathTools.WithoutExtendedPrefix(path.Trim()).TrimEnd('\\', '/');
        if (!plain.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        string name = plain[2..];
        return name.Length > 0 && name.IndexOfAny(['\\', '/', ':']) < 0 && !IsDeviceName(name) ? name : null;
    }

    /// <summary><c>?</c> and <c>.</c> start a device path (<c>\\?\…</c>, <c>\\.\…</c>), not a computer.</summary>
    private static bool IsDeviceName(string name) => name is "?" or ".";
}
