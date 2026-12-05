using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace FolderDeck.Core.Listing;

public enum ArchiveExtractError
{
    None,

    /// <summary>The entry is bigger than the limit (declared, or found while writing).</summary>
    TooLarge,

    /// <summary>Encrypted, or a compression method that cannot be read (Deflate64, LZMA…).</summary>
    Unsupported,

    /// <summary>The name could reach outside the temporary folder (<see cref="ArchiveListing.Normalize"/>).</summary>
    Unsafe,

    /// <summary>The archive has no such entry (any more).</summary>
    NotFound,

    /// <summary>The archive is cloud-only: it is not opened, so as not to download it.</summary>
    CloudOnly,

    ReadFailed,
}

/// <summary>The extracted file, or why there is none.</summary>
public readonly record struct ArchiveExtractResult(string? Path, ArchiveExtractError Error)
{
    public bool Ok => Path is not null;

    /// <summary>The reason for the user (empty when it worked).</summary>
    public string ErrorText => Error switch
    {
        ArchiveExtractError.None => string.Empty,
        ArchiveExtractError.TooLarge => "ファイルが大きすぎます",
        ArchiveExtractError.Unsupported => "暗号化されているか、対応していない圧縮形式です",
        ArchiveExtractError.Unsafe => "名前に使えない文字が含まれています",
        ArchiveExtractError.NotFound => "ZIP の中に見つかりません",
        ArchiveExtractError.CloudOnly => "オンラインのみのファイルのため中身を読みません",
        _ => "ZIP から取り出せません",
    };
}

/// <summary>
/// Extracts one entry of a zip archive into a temporary folder of its own (preview, opening from the
/// cascade): <c>&lt;tempRoot&gt;\zip-&lt;16 hex&gt;\&lt;inner path&gt;</c>, the folder named for the archive's path, time
/// and size, so the same version of an archive reuses what was extracted before. The written bytes
/// are counted against the limit (a declared size may lie), the file is written as ".part" and then
/// renamed, and made read-only (an edit does not go back into the archive). Never throws but for
/// cancellation.
/// </summary>
public static class ArchiveExtractor
{
    /// <summary>Largest entry extracted for a preview.</summary>
    public const long PreviewLimit = 64L * 1024 * 1024;

    /// <summary>Largest entry extracted to be opened with its app.</summary>
    public const long OpenLimit = 512L * 1024 * 1024;

    private const string TempFolderPrefix = "zip-";
    private const int HashDigits = 16;

    /// <summary>The temporary folder of one version of an archive: 「zip-」 and 16 hex digits.</summary>
    public static string TempFolderName(string archivePath, DateTime modifiedUtc, long length)
    {
        string key = archivePath.ToUpperInvariant() + "|" + modifiedUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "|" + length.ToString(CultureInfo.InvariantCulture);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return TempFolderPrefix + Convert.ToHexString(hash, 0, HashDigits / 2);
    }

    /// <summary>True only for names <see cref="TempFolderName"/> makes: the sweep deletes nothing else.</summary>
    public static bool IsTempFolderName(string? name)
    {
        if (name is null || name.Length != TempFolderPrefix.Length + HashDigits || !name.StartsWith(TempFolderPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        for (int i = TempFolderPrefix.Length; i < name.Length; i++)
        {
            if (!char.IsAsciiHexDigit(name[i]))
            {
                return false;
            }
        }

        return true;
    }

    public static ArchiveExtractResult Extract(ArchiveEntryRef entry, string tempRoot, long maxBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(tempRoot);
        if (ArchiveListing.Normalize(entry.Inner) is not { IsFolder: false } normal || normal.Inner != entry.Inner)
        {
            return new(null, ArchiveExtractError.Unsafe);
        }

        if (FileContent.IsCloudOnly(entry.ArchivePath))
        {
            return new(null, ArchiveExtractError.CloudOnly);
        }

        string? part = null;
        try
        {
            var info = new FileInfo(entry.ArchivePath);
            string folder = Path.GetFullPath(Path.Combine(tempRoot, TempFolderName(info.FullName, info.LastWriteTimeUtc, info.Length)));
            string target = Path.GetFullPath(Path.Combine(folder, entry.Inner.Replace('/', '\\')));
            if (!target.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return new(null, ArchiveExtractError.Unsafe);
            }

            using var stream = new FileStream(entry.ArchivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            var found = Find(zip, entry.Inner, cancellationToken);
            if (found is null)
            {
                return new(null, ArchiveExtractError.NotFound);
            }

            if (found.Length > maxBytes)
            {
                return new(null, ArchiveExtractError.TooLarge);
            }

            var existing = new FileInfo(target);
            if (existing.Exists && existing.Length == found.Length)
            {
                Touch(folder);
                return new(target, ArchiveExtractError.None);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            part = target + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..8] + ".part";
            using (var input = found.Open())
            using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                long written = 0;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    written += read;
                    if (written > maxBytes)
                    {
                        output.Dispose();
                        TryDelete(part);
                        part = null;
                        return new(null, ArchiveExtractError.TooLarge);
                    }

                    output.Write(buffer, 0, read);
                }
            }

            if (existing.Exists)
            {
                existing.Attributes &= ~FileAttributes.ReadOnly;
            }

            File.Move(part, target, overwrite: true);
            part = null;
            CopyZone(entry.ArchivePath, target);
            File.SetAttributes(target, File.GetAttributes(target) | FileAttributes.ReadOnly);
            Touch(folder);
            return new(target, ArchiveExtractError.None);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            return new(null, ArchiveExtractError.Unsupported);
        }
        catch (Exception ex) when (OfficeText.IsReadFailure(ex) || ex is UnauthorizedAccessException)
        {
            return new(null, ArchiveExtractError.ReadFailed);
        }
        finally
        {
            if (part is not null)
            {
                TryDelete(part);
            }
        }
    }

    /// <summary>The first file entry whose safe name is <paramref name="inner"/> (the one <see cref="ArchiveListing"/> lists).</summary>
    private static ZipArchiveEntry? Find(ZipArchive zip, string inner, CancellationToken cancellationToken)
    {
        int i = 0;
        foreach (var candidate in zip.Entries)
        {
            if ((++i & 1023) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (ArchiveListing.Normalize(candidate.FullName) is { IsFolder: false } normal
                && string.Equals(normal.Inner, inner, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// The archive's Mark of the Web (its Zone.Identifier stream, as a download has) goes on the
    /// extracted file too, as Explorer does: Office opens it in Protected View, SmartScreen still asks.
    /// </summary>
    private static void CopyZone(string archive, string target)
    {
        try
        {
            string zone = File.ReadAllText(archive + ":Zone.Identifier");
            File.WriteAllText(target + ":Zone.Identifier", zone);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // no mark on the archive (or a file system without streams): nothing to carry
        }
    }

    /// <summary>The folder was used now: the sweep of old temporary folders goes by this time.</summary>
    private static void Touch(string folder)
    {
        try
        {
            Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // left for the sweep of old temporary folders
        }
    }
}
