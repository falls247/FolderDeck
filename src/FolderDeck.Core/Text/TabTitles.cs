using System.Globalization;

namespace FolderDeck.Core.Text;

/// <summary>
/// Shortened tab titles (a tab's 短縮表示, a collapsed pane group; 設定 short_tab_chars): the first characters as
/// the user sees them (text elements: a surrogate pair, a base letter with its combining marks or an emoji
/// sequence counts as one).
/// </summary>
public static class TabTitles
{
    /// <summary>Between the names of a collapsed group's tabs.</summary>
    public const string GroupSeparator = " | ";

    /// <summary>
    /// The first <paramref name="length"/> text elements of <paramref name="title"/>, without trailing white space
    /// (no 「…」); the whole title when it is that short; empty for 0 or less (the icon only).
    /// </summary>
    public static string Abbreviate(string? title, int length)
    {
        if (length <= 0 || string.IsNullOrEmpty(title))
        {
            return string.Empty;
        }

        var elements = StringInfo.GetTextElementEnumerator(title);
        int count = 0;
        while (elements.MoveNext())
        {
            if (count == length)
            {
                return title[..elements.ElementIndex].TrimEnd();
            }

            count++;
        }

        return title;
    }

    /// <summary>A collapsed group's names: each abbreviated, joined by " | " (empty for 0 or less).</summary>
    public static string JoinGroup(IEnumerable<string?> titles, int length) =>
        length <= 0 ? string.Empty : string.Join(GroupSeparator, titles.Select(t => Abbreviate(t, length)));
}
