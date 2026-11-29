using System.Globalization;
using FolderDeck.Core.Ordering;

namespace FolderDeck.Core.Listing;

/// <summary>A match of <see cref="TextFind.Next"/>: line index, and start and length within that line.</summary>
public readonly record struct TextMatch(int Line, int Start, int Length);

/// <summary>
/// The search inside a held text preview (F3): the next or previous place a query appears in the
/// shown lines. Case, full / half width and hiragana / katakana are folded as in the list's name
/// search (<see cref="NameSearch"/>), so "ｒｅａｄｍｅ" finds "README", "かいぎ" finds "カイギ" and
/// "ｶﾞ" finds "ガ" (the match's length is the length in the line, not the query's). The whole
/// query is one string: its spaces are matched as they are (unlike the name search's words). A
/// match never spans two lines, and there is no wrapping around here: the caller does that, and
/// the reading on past the loaded lines. Pure and thread-safe.
/// </summary>
public static class TextFind
{
    /// <summary>
    /// The next match after <paramref name="from"/> (forward: from its end; backward: before its
    /// start), looking only in the lines <paramref name="startLine"/> to <paramref name="endLine"/>
    /// (exclusive); without <paramref name="from"/>, from the first line's start (forward) or the last
    /// line's end (backward). A <paramref name="from"/> outside the range starts at the range's edge
    /// it lies beyond, or finds nothing when it lies past the edge the search moves towards. Null
    /// when there is none, or the query is empty.
    /// </summary>
    public static TextMatch? Next(IReadOnlyList<string> lines, string query, TextMatch? from, bool backward, int startLine, int endLine)
    {
        ArgumentNullException.ThrowIfNull(lines);
        int first = Math.Max(0, startLine);
        int last = Math.Min(lines.Count, endLine) - 1;
        if (string.IsNullOrEmpty(query) || first > last)
        {
            return null;
        }

        var compare = CultureInfo.InvariantCulture.CompareInfo;
        if (!backward)
        {
            int line = first;
            int start = 0;
            if (from is { } f && f.Line >= first)
            {
                if (f.Line > last)
                {
                    return null;
                }

                line = f.Line;
                start = Math.Min(lines[line].Length, f.Start + f.Length);
            }

            for (; line <= last; line++, start = 0)
            {
                string text = lines[line];
                if (start > text.Length)
                {
                    continue;
                }

                int at = compare.IndexOf(text.AsSpan(start), query.AsSpan(), NameSearch.Options, out int length);
                if (at >= 0 && length > 0) // a query of ignorable characters only matches nothing
                {
                    return new TextMatch(line, start + at, length);
                }
            }

            return null;
        }
        else
        {
            int line = last;
            int end = lines[last].Length; // exclusive end of the text looked in
            if (from is { } f && f.Line <= last)
            {
                if (f.Line < first)
                {
                    return null;
                }

                line = f.Line;
                end = Math.Min(lines[line].Length, f.Start);
            }

            for (; line >= first; line--, end = line >= first ? lines[line].Length : 0)
            {
                int at = compare.LastIndexOf(lines[line].AsSpan(0, end), query.AsSpan(), NameSearch.Options, out int length);
                if (at >= 0 && length > 0) // a query of ignorable characters only matches nothing
                {
                    return new TextMatch(line, at, length);
                }
            }

            return null;
        }
    }
}
