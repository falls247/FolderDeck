using System.Globalization;
using FolderDeck.Core.Ordering;

namespace FolderDeck.Core.Listing;

/// <summary>A match of <see cref="TextFind.Next"/>: line index, and start and length within that line.</summary>
public readonly record struct TextMatch(int Line, int Start, int Length);

/// <summary>
/// What <see cref="TextFind.Count"/> found: <paramref name="Total"/> matches (at most
/// <see cref="TextFind.MaxCount"/>; <paramref name="IsCapped"/> when there are more), and the
/// current match's place among them, 1-based (0 without a current match).
/// </summary>
public readonly record struct TextMatchCount(int Total, int Index, bool IsCapped);

/// <summary>
/// All the matches of a query, in order (<see cref="TextFind.All"/>): at most
/// <see cref="TextFind.MaxCount"/>, <paramref name="IsCapped"/> when the lines held more.
/// </summary>
public sealed record TextMatchList(IReadOnlyList<TextMatch> Matches, bool IsCapped)
{
    /// <summary>
    /// The place of <paramref name="current"/>, 1-based: the number of matches that start at or
    /// before it (a binary search). A match found backward can lie between two forward ones when
    /// matches overlap ("aa" in "aaa"); it then gets the place of the one before it. A current match
    /// past the cap gets the cap's place. Never 0 when there is a match at all (a current match from
    /// lines that changed meanwhile gets 1).
    /// </summary>
    public int PlaceOf(TextMatch current)
    {
        int low = 0;
        int high = Matches.Count; // ends as the first match that starts after current
        while (low < high)
        {
            int mid = (low + high) >>> 1;
            var m = Matches[mid];
            if (m.Line < current.Line || (m.Line == current.Line && m.Start <= current.Start))
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return Matches.Count == 0 ? 0 : Math.Max(1, low);
    }
}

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
    /// <see cref="All"/> stops here: a one-letter query in 50,000 lines can match millions of
    /// times, and the counter beside the box only needs to say "many".
    /// </summary>
    public const int MaxCount = 99_999;

    /// <summary>
    /// All the matches in <paramref name="lines"/> from the top, taken one after another as
    /// <see cref="Next"/> forward takes them (never overlapping), up to <see cref="MaxCount"/>.
    /// Empty for an empty query. Throws <see cref="OperationCanceledException"/> when
    /// <paramref name="cancellationToken"/> is cancelled (looked at every 256 lines: a scan of 50,000
    /// Japanese lines takes about a fifth of a second). Pure and thread-safe.
    /// </summary>
    public static TextMatchList All(IReadOnlyList<string> lines, string query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var found = new List<TextMatch>();
        if (string.IsNullOrEmpty(query))
        {
            return new TextMatchList(found, false);
        }

        var compare = CultureInfo.InvariantCulture.CompareInfo;
        for (int line = 0; line < lines.Count; line++)
        {
            if ((line & 255) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            string text = lines[line];
            int start = 0;
            while (start <= text.Length)
            {
                int at = compare.IndexOf(text.AsSpan(start), query.AsSpan(), NameSearch.Options, out int length);
                if (at < 0 || length <= 0) // a query of ignorable characters only matches nothing
                {
                    break;
                }

                if (found.Count == MaxCount)
                {
                    return new TextMatchList(found, true);
                }

                found.Add(new TextMatch(line, start + at, length));
                start += at + length;
            }
        }

        return new TextMatchList(found, false);
    }

    /// <summary>
    /// <see cref="All"/>, and the place of <paramref name="current"/> among the matches
    /// (<see cref="TextMatchList.PlaceOf"/>; 0 without one).
    /// </summary>
    public static TextMatchCount Count(IReadOnlyList<string> lines, string query, TextMatch? current)
    {
        var all = All(lines, query);
        int index = current is { } c ? all.PlaceOf(c) : 0;
        return new TextMatchCount(all.Matches.Count, index, all.IsCapped);
    }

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
