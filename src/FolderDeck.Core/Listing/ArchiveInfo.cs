using System.IO.Compression;

namespace FolderDeck.Core.Listing;

/// <summary>What the preview tells of a zip archive (see <see cref="ArchiveInfo.Read"/>).</summary>
/// <param name="FileCount">Files in the archive, in all its folders (folder entries are not counted).</param>
public sealed record ArchiveSummary(int FileCount)
{
    /// <summary>"N 個のファイル".</summary>
    public string FileCountText => $"{FileCount:N0} 個のファイル";
}

/// <summary>
/// The file count of a zip archive (.zip / .jar / .nupkg) for the hover preview. Only the central
/// directory at the end of the file is read (no entry is decompressed). A cloud-only file
/// (<see cref="FileContent.IsCloudOnly(string)"/>) is not opened, so as not to download it. Never throws.
/// </summary>
public static class ArchiveInfo
{
    /// <summary>Null when the file is missing, unreadable, not a zip, or cloud-only.</summary>
    public static ArchiveSummary? Read(string path, CancellationToken cancellationToken = default)
    {
        if (FileContent.IsCloudOnly(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            cancellationToken.ThrowIfCancellationRequested();
            int files = 0;
            foreach (var entry in zip.Entries)
            {
                if (!IsFolder(entry.FullName))
                {
                    files++;
                }
            }

            return new ArchiveSummary(files);
        }
        catch (Exception ex) when (OfficeText.IsReadFailure(ex))
        {
            return null;
        }
    }

    /// <summary>A folder entry: its name ends with a separator (zip tools write "/"; a few write "\").</summary>
    private static bool IsFolder(string name) => name.EndsWith('/') || name.EndsWith('\\');
}
