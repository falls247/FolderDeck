using FolderDeck.Core.Paths;

namespace FolderDeck.Core.Drives;

/// <summary>
/// A folder pinned to Explorer's navigation pane by a cloud client (Dropbox, OneDrive, Google Drive…):
/// a <c>Desktop\NameSpace</c> entry whose class has <c>System.IsPinnedToNameSpaceTree</c>.
/// <paramref name="Path"/> is the real folder it shows (<c>TargetFolderPath</c>, or the path of its
/// <c>TargetKnownFolder</c>). <paramref name="SortOrder"/> is the class's <c>SortOrderIndex</c>
/// (null when it has none).
/// </summary>
public sealed record CloudFolderEntry(string Clsid, string Name, string Path, int? SortOrder);

/// <summary>Which pinned cloud folders the PC section lists, and in what order. Strings only: no disk access.</summary>
public static class CloudFolderRules
{
    /// <summary>
    /// Entries without a fully qualified path are dropped, and so is a second entry for the same
    /// folder (the first one stays). The rest is sorted as Explorer sorts its pinned folders: by
    /// <see cref="CloudFolderEntry.SortOrder"/> (entries without one last), then by name.
    /// </summary>
    public static IReadOnlyList<CloudFolderEntry> Order(IEnumerable<CloudFolderEntry> entries)
    {
        var seen = new HashSet<string>(PathTools.Comparer);
        var kept = new List<CloudFolderEntry>();
        foreach (var entry in entries)
        {
            string path = entry.Path.Trim();
            if (path.Length == 0 || !System.IO.Path.IsPathFullyQualified(path))
            {
                continue;
            }

            path = PathTools.NormalizeOrSelf(path);
            if (seen.Add(path))
            {
                kept.Add(entry with { Path = path, Name = entry.Name.Trim().Length > 0 ? entry.Name.Trim() : PathTools.DisplayName(path) });
            }
        }

        return kept
            .OrderBy(e => e.SortOrder ?? int.MaxValue)
            .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}
