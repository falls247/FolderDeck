using FolderDeck.Core.Paths;
using System.Globalization;

namespace FolderDeck.Core.Ordering;

/// <summary>One heading of a grouped list: a stable <see cref="Key"/> (collapsing is remembered by it), the text, and its items in list order.</summary>
public sealed record ItemGroup<T>(string Key, string Label, IReadOnlyList<T> Items);

/// <summary>
/// Splits an already sorted list under headings, as Explorer's 「グループで表示」 does. The items
/// keep their order inside a group (the sort mode orders the items; grouping only splits them).
/// Pure: the caller passes the type name, the local time and whether an item is a folder.
/// </summary>
public static class CardGrouping
{
    public const string FolderKey = "folder";
    public const string NoDateKey = "none";
    public const string NoDateLabel = "日付なし";

    private static readonly string[] DayNames = ["日", "月", "火", "水", "木", "金", "土"];

    /// <summary>
    /// The groups of <paramref name="sorted"/>, or an empty list for <see cref="CardGroupMode.None"/>.
    /// <list type="bullet">
    /// <item>
    /// Type: one group per type name (case-insensitive), in natural order of the name (reversed for
    /// <see cref="CardSortMode.TypeDesc"/>). The folders are one group, first, or last when the sort
    /// is descending, as folders are inside a folder.
    /// </item>
    /// <item>
    /// Day / Week / Month: by the local calendar value of <paramref name="localTimeOf"/>, newest
    /// first (oldest first for <see cref="CardSortMode.ModifiedAsc"/>); items without a time are in
    /// 「日付なし」, always last. Weeks start on Monday.
    /// </item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<ItemGroup<T>> Group<T>(
        IReadOnlyList<T> sorted, CardGroupMode mode, CardSortMode sortMode,
        Func<T, bool> isFolder, Func<T, string> typeNameOf, Func<T, DateTime?> localTimeOf)
    {
        if (mode == CardGroupMode.None || sorted.Count == 0)
        {
            return [];
        }

        // Key -> (label, sort key, items), in first-seen order.
        var order = new List<string>();
        var groups = new Dictionary<string, (string Label, string TypeKey, DateTime? Date, List<T> Items)>(StringComparer.Ordinal);
        foreach (T item in sorted)
        {
            (string key, string label, string typeKey, DateTime? date) = mode == CardGroupMode.Type
                ? TypeOf(item, isFolder, typeNameOf)
                : DateOf(localTimeOf(item), mode);
            if (!groups.TryGetValue(key, out var group))
            {
                group = (label, typeKey, date, []);
                groups[key] = group;
                order.Add(key);
            }

            group.Items.Add(item);
        }

        var keys = order.ToList();
        if (mode == CardGroupMode.Type)
        {
            bool descending = CardSortModes.IsDescending(sortMode);
            bool typeDescending = sortMode == CardSortMode.TypeDesc;
            keys.Sort((a, b) =>
            {
                bool fa = a == FolderKey;
                bool fb = b == FolderKey;
                if (fa != fb)
                {
                    return fa != descending ? -1 : 1;
                }

                int c = NaturalComparer.Instance.Compare(groups[a].TypeKey, groups[b].TypeKey);
                if (c == 0)
                {
                    c = string.CompareOrdinal(a, b);
                }

                return typeDescending ? -c : c;
            });
        }
        else
        {
            bool oldestFirst = sortMode == CardSortMode.ModifiedAsc;
            keys.Sort((a, b) =>
            {
                DateTime? x = groups[a].Date;
                DateTime? y = groups[b].Date;
                if (x is null || y is null)
                {
                    return x is null ? (y is null ? 0 : 1) : -1;
                }

                int c = x.Value.CompareTo(y.Value);
                return oldestFirst ? c : -c;
            });
        }

        return keys.Select(k => new ItemGroup<T>(k, groups[k].Label, groups[k].Items)).ToList();
    }

    private static (string Key, string Label, string TypeKey, DateTime? Date) TypeOf<T>(T item, Func<T, bool> isFolder, Func<T, string> typeNameOf)
    {
        string name = typeNameOf(item) ?? string.Empty;
        if (isFolder(item))
        {
            return (FolderKey, name.Length > 0 ? name : "ファイル フォルダー", string.Empty, null);
        }

        string label = name.Length > 0 ? name : "ファイル";
        return ("t:" + label.ToUpperInvariant(), label, label, null);
    }

    private static (string Key, string Label, string TypeKey, DateTime? Date) DateOf(DateTime? time, CardGroupMode mode)
    {
        if (time is not { } t)
        {
            return (NoDateKey, NoDateLabel, string.Empty, null);
        }

        DateTime day = t.Date;
        switch (mode)
        {
            case CardGroupMode.Day:
                return ("d:" + Stamp(day), DayLabel(day), string.Empty, day);
            case CardGroupMode.Week:
                DateTime monday = WeekStart(day);
                return ("w:" + Stamp(monday), WeekLabel(monday), string.Empty, monday);
            default:
                var first = new DateTime(day.Year, day.Month, 1);
                return ("m:" + Stamp(first), MonthLabel(first), string.Empty, first);
        }
    }

    /// <summary>The Monday on or before <paramref name="day"/>.</summary>
    public static DateTime WeekStart(DateTime day)
    {
        int back = ((int)day.DayOfWeek + 6) % 7; // Monday 0 ... Sunday 6
        return day.Date.AddDays(-back);
    }

    /// <summary>"2026/12/05（土）".</summary>
    public static string DayLabel(DateTime day) =>
        day.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture) + "（" + DayNames[(int)day.DayOfWeek] + "）";

    /// <summary>"2026/11/30 – 12/06"; the year is repeated when the week runs into the next one ("2026/12/28 – 2027/01/03").</summary>
    public static string WeekLabel(DateTime monday)
    {
        DateTime sunday = monday.AddDays(6);
        string end = sunday.Year == monday.Year
            ? sunday.ToString("MM/dd", CultureInfo.InvariantCulture)
            : sunday.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);
        return monday.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture) + " – " + end;
    }

    /// <summary>"2026年12月".</summary>
    public static string MonthLabel(DateTime month) =>
        month.Year.ToString(CultureInfo.InvariantCulture) + "年" + month.Month.ToString(CultureInfo.InvariantCulture) + "月";

    private static string Stamp(DateTime day) => day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
}
