using System.Buffers.Binary;
using System.Text;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Paths;

namespace FolderDeck.Core.Listing;

/// <summary>A deleted item: where it was, its $R file or folder in the Recycle Bin, when it was deleted and its size (the $I file's).</summary>
public sealed record BinInfo(string Original, string BinPath, DateTime DeletedUtc, long Size, bool IsDirectory)
{
    /// <summary>The name the item had (what the app shows instead of the $R name).</summary>
    public string Name => Path.GetFileName(PathTools.TrimTrailingSeparators(Original));
}

/// <summary>
/// Reads one user's folder of a drive's Recycle Bin (<c>X:\$Recycle.Bin\&lt;SID&gt;</c>) from its files:
/// each deleted item is a <c>$R…</c> file or folder (the contents) and a <c>$I…</c> file with the same
/// suffix (original path, size, deletion time). Not through the shell: listing the shell's Recycle
/// Bin is slow and fails on drives that are not connected (0x800701B1).
/// </summary>
public static class RecycleBinIndex
{
    /// <summary>$I files are a few hundred bytes; a larger one is not one.</summary>
    private const int MaxInfoSize = 64 * 1024;

    /// <summary>Windows Vista – 8.1: the path is a fixed 260-character field.</summary>
    private const int Version1NameChars = 260;

    /// <summary>
    /// The size, deletion time and original path in a $I file, or null when <paramref name="data"/> is
    /// not one (unknown version, cut short, no path). Version 1: header + 520 bytes of path; version 2
    /// (Windows 10 and later): header + character count + path.
    /// </summary>
    public static (long Size, DateTime DeletedUtc, string Original)? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 24)
        {
            return null;
        }

        long version = BinaryPrimitives.ReadInt64LittleEndian(data);
        long size = BinaryPrimitives.ReadInt64LittleEndian(data[8..]);
        long fileTime = BinaryPrimitives.ReadInt64LittleEndian(data[16..]);
        ReadOnlySpan<byte> name;
        if (version == 1)
        {
            name = data[24..];
            if (name.Length > Version1NameChars * 2)
            {
                name = name[..(Version1NameChars * 2)];
            }
        }
        else if (version == 2)
        {
            if (data.Length < 28)
            {
                return null;
            }

            int chars = BinaryPrimitives.ReadInt32LittleEndian(data[24..]);
            if (chars <= 0 || 28L + (chars * 2L) > data.Length)
            {
                return null;
            }

            name = data.Slice(28, chars * 2);
        }
        else
        {
            return null;
        }

        string original = Encoding.Unicode.GetString(name);
        int end = original.IndexOf('\0');
        if (end >= 0)
        {
            original = original[..end];
        }

        if (original.Length == 0 || size < 0)
        {
            return null;
        }

        DateTime deleted = fileTime > 0 && fileTime < DateTime.MaxValue.ToFileTimeUtc() ? DateTime.FromFileTimeUtc(fileTime) : DateTime.MinValue;
        return (size, deleted, original);
    }

    /// <summary>
    /// The deleted items of one bin folder. A $I file without its $R item, or one that cannot be read,
    /// is left out (Explorer drops those too). A missing or unreadable folder is empty.
    /// </summary>
    public static List<BinInfo> ReadFolder(string folder, CancellationToken cancellationToken = default)
    {
        var items = new List<BinInfo>();
        IEnumerable<string> infos;
        try
        {
            infos = Directory.EnumerateFiles(folder, "$I*");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return items;
        }

        try
        {
            foreach (string info in infos)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string name = Path.GetFileName(info);
                if (name.Length <= 2 || !name.StartsWith("$I", StringComparison.OrdinalIgnoreCase))
                {
                    continue; // the 8.3 form of a long name can match the pattern
                }

                string binPath = Path.Combine(folder, "$R" + name[2..]);
                bool isDirectory = Directory.Exists(binPath);
                if (!isDirectory && !File.Exists(binPath))
                {
                    continue;
                }

                if (ReadInfo(info) is not { } parsed)
                {
                    continue;
                }

                items.Add(new BinInfo(parsed.Original, binPath, parsed.DeletedUtc, parsed.Size, isDirectory));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // What was read so far stands.
        }

        return items;
    }

    /// <summary>The entry the app lists for a deleted item: its old name, its $R path (opened, previewed as the file it is), the deletion time as the date.</summary>
    public static FsEntry ToEntry(BinInfo item) => new(
        item.Name,
        item.BinPath,
        item.IsDirectory,
        false,
        item.IsDirectory ? 0 : item.Size,
        item.DeletedUtc,
        item.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal);

    private static (long Size, DateTime DeletedUtc, string Original)? ReadInfo(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxInfoSize)
            {
                return null;
            }

            byte[] data = new byte[stream.Length];
            stream.ReadExactly(data);
            return Parse(data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
