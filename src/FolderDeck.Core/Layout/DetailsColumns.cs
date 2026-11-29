using System.Collections.ObjectModel;

namespace FolderDeck.Core.Layout;

/// <summary>
/// Widths of the columns of the details view (名前 / 更新日時 / 種類 / サイズ and the extra columns of
/// <see cref="DetailsPropertyColumns"/>), saved in settings.json under <c>details_columns</c>. Every
/// column has its own stored width, as in Explorer (a hidden extra column keeps its width for when it
/// is shown again): the space right of the last column stays empty.
/// </summary>
/// <summary>What <see cref="DetailsColumns.Arrange"/> draws: every column's width (0 for a hidden one) and the columns hidden for lack of room.</summary>
public sealed record DetailsColumnLayout(IReadOnlyDictionary<string, double> Widths, IReadOnlySet<string> Hidden);

public static class DetailsColumns
{
    public const string Name = "name", Modified = "modified", Type = "type", Size = "size";

    /// <summary>Bounds of a stored width of 更新日時 / 種類 / サイズ (device-independent pixels).</summary>
    public const double Min = 48, Max = 600;

    /// <summary>Bounds of the stored width of 名前 (device-independent pixels).</summary>
    public const double NameMin = 120, NameMax = 2000;

    /// <summary>The column keys in display order (left to right); also the order of the normalized dictionary.</summary>
    private static readonly string[] Keys = [Name, Modified, Type, Size, .. DetailsPropertyColumns.All.Select(c => c.Id)];

    /// <summary>The columns <see cref="Fit"/> shrinks in proportion once 名前 is down to its minimum.</summary>
    private static readonly string[] Resizable = [Modified, Type, Size];

    /// <summary>
    /// The columns that can be moved (every one but 名前, which stays first), in their default order:
    /// 更新日時, 種類, サイズ, then the extra columns. Also what <see cref="NormalizeOrder"/> fills in with.
    /// </summary>
    public static IReadOnlyList<string> DefaultOrder { get; } = Array.AsReadOnly(Keys[1..]);

    /// <summary>
    /// The order of the movable columns (<c>details_column_order</c>): every key of <see cref="DefaultOrder"/>
    /// once. The known keys of <paramref name="order"/> come first, in their order (matched as in
    /// <see cref="Normalize"/>; 名前, unknown keys and repeats are dropped), then the missing ones in the
    /// default order (a hand-edited file, or one written before a column existed).
    /// </summary>
    public static List<string> NormalizeOrder(IEnumerable<string?>? order)
    {
        var result = new List<string>(DefaultOrder.Count);
        foreach (string? item in order ?? [])
        {
            if (KnownKey(item) is { } key && key != Name && !result.Contains(key))
            {
                result.Add(key);
            }
        }

        result.AddRange(DefaultOrder.Where(k => !result.Contains(k)));
        return result;
    }

    /// <summary>
    /// <paramref name="order"/> (normalized) with the column <paramref name="key"/> moved in front of
    /// <paramref name="before"/>, or to the end when <paramref name="before"/> is null. Unchanged when
    /// <paramref name="key"/> is not movable or <paramref name="before"/> is <paramref name="key"/> itself or unknown.
    /// </summary>
    public static List<string> Move(IEnumerable<string?>? order, string key, string? before)
    {
        var result = NormalizeOrder(order);
        if (!result.Contains(key) || key == before || (before is not null && !result.Contains(before)))
        {
            return result;
        }

        result.Remove(key);
        result.Insert(before is null ? result.Count : result.IndexOf(before), key);
        return result;
    }

    /// <summary>True for 更新日時 / 種類 / サイズ: always shown (unless the list is too narrow), unlike the extra columns.</summary>
    public static bool IsBase(string key) => Resizable.Contains(key);

    /// <summary>The columns besides 名前 that are drawn, in display order: the base ones and the shown extra ones, as <paramref name="order"/> places them.</summary>
    private static List<string> ShownInOrder(IReadOnlyCollection<string> shownExtras, IReadOnlyList<string>? order) =>
        [.. (order ?? DefaultOrder).Where(k => Resizable.Contains(k) || shownExtras.Contains(k))];

    /// <summary>Default widths: 名前 360, 更新日時 150, 種類 170, サイズ 96, and each extra column's own.</summary>
    public static IReadOnlyDictionary<string, double> Defaults { get; } = BuildDefaults();

    private static ReadOnlyDictionary<string, double> BuildDefaults()
    {
        var defaults = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            [Name] = 360,
            [Modified] = 150,
            [Type] = 170,
            [Size] = 96,
        };
        foreach (var column in DetailsPropertyColumns.All)
        {
            defaults[column.Id] = column.DefaultWidth;
        }

        return new ReadOnlyDictionary<string, double>(defaults);
    }

    /// <summary>The smallest stored width of the column <paramref name="key"/>.</summary>
    public static double MinOf(string key) => key == Name ? NameMin : Min;

    /// <summary>The largest stored width of the column <paramref name="key"/>.</summary>
    public static double MaxOf(string key) => key == Name ? NameMax : Max;

    /// <summary>
    /// Returns a new dictionary that holds exactly the known keys (the four base columns, then the extra ones), in display order.
    /// A missing key or a non-finite value becomes the default (so a file written before 名前 had a
    /// width loads with the default), any other value is clamped into <see cref="MinOf"/>..<see cref="MaxOf"/>,
    /// and unknown keys are dropped. Keys are matched ignoring case and surrounding white space (the
    /// file can be edited by hand); the first match wins.
    /// </summary>
    public static Dictionary<string, double> Normalize(IReadOnlyDictionary<string, double>? widths)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (string key in Keys)
        {
            result[key] = Defaults[key];
        }

        if (widths is null)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in widths)
        {
            string? key = KnownKey(pair.Key);
            if (key is null || !seen.Add(key) || !double.IsFinite(pair.Value))
            {
                continue;
            }

            result[key] = Math.Round(Math.Clamp(pair.Value, MinOf(key), MaxOf(key)), 2);
        }

        return result;
    }

    /// <summary>
    /// The widths to draw with when the list is <paramref name="available"/> wide. When the stored
    /// widths (normalized) fit, they are returned as they are and the rest of the list stays empty to
    /// the right of the last column. Otherwise 名前 gives way first, down to <paramref name="minName"/>
    /// (never wider than stored); if that is not enough, 更新日時 / 種類 / サイズ shrink in proportion
    /// to what each has above <see cref="Min"/>, rounded down to whole pixels. No column goes below
    /// <see cref="Min"/>, so in a very narrow list the row is wider than the list and the caller clips it.
    /// The result is for display only and must not be saved: the stored widths come back when the
    /// window grows again.
    /// </summary>
    public static IReadOnlyDictionary<string, double> Fit(
        double available, IReadOnlyDictionary<string, double> widths, double minName = NameMin) =>
        Fit(available, widths, [], minName);

    /// <summary>
    /// As the other <see cref="Fit(double, IReadOnlyDictionary{string, double}, double)"/>, with the extra
    /// columns <paramref name="shownExtras"/> shown after サイズ: they count and shrink as 更新日時 / 種類 /
    /// サイズ do. The hidden ones keep their stored widths in the result and are not counted (the caller draws them 0 wide).
    /// </summary>
    public static IReadOnlyDictionary<string, double> Fit(
        double available, IReadOnlyDictionary<string, double> widths, IReadOnlyCollection<string> shownExtras, double minName = NameMin)
    {
        var result = Normalize(widths);
        if (!double.IsFinite(available) || !double.IsFinite(minName))
        {
            return result;
        }

        return FitColumns(available, result, [.. Resizable.Concat(DetailsPropertyColumns.All.Select(c => c.Id).Where(shownExtras.Contains))], minName);
    }

    /// <summary>The fitting of <c>Fit</c> over the given shown columns besides 名前 (<paramref name="result"/>: the normalized widths, changed in place and returned).</summary>
    private static Dictionary<string, double> FitColumns(
        double available, Dictionary<string, double> result, IReadOnlyList<string> resizable, double minName)
    {

        // 名前 shrinks to minName before the others give anything (it never grows here).
        double nameFloor = Math.Min(result[Name], Math.Max(0, minName));
        double sum = ShrinkInProportion(result, resizable, available - nameFloor);
        double room = available - sum;
        if (room < result[Name])
        {
            result[Name] = Math.Max(nameFloor, Math.Floor(room));
        }

        return result;
    }

    /// <summary>
    /// Shrinks the columns <paramref name="resizable"/> of <paramref name="result"/> in proportion to what each
    /// has above <see cref="Min"/> until they take at most <paramref name="budget"/> (never below <see cref="Min"/>,
    /// rounded down to whole pixels); returns the width they take.
    /// </summary>
    private static double ShrinkInProportion(Dictionary<string, double> result, IReadOnlyList<string> resizable, double budget)
    {
        double sum = 0;
        double totalSlack = 0;
        foreach (string key in resizable)
        {
            sum += result[key];
            totalSlack += result[key] - Min;
        }

        double excess = sum - budget;
        if (excess > 0)
        {
            sum = 0;
            foreach (string key in resizable)
            {
                double slack = result[key] - Min;
                result[key] = excess >= totalSlack
                    ? Min
                    : Math.Max(Min, Math.Floor(result[key] - slack * excess / totalSlack));
                sum += result[key];
            }
        }

        return sum;
    }

    /// <summary>
    /// The columns that give way when even their smallest widths do not fit, in the order they are
    /// hidden: the shown extra columns from the right (as <paramref name="order"/> places them), then 種類,
    /// サイズ, 更新日時 wherever they are. 名前 is never hidden.
    /// </summary>
    public static IReadOnlyList<string> HideOrder(IReadOnlyCollection<string> shownExtras, IReadOnlyList<string>? order = null) =>
        [.. NormalizeOrder(order).Where(shownExtras.Contains).Where(k => !Resizable.Contains(k)).Reverse(), Type, Size, Modified];

    /// <summary>
    /// The widths to draw with when the list is <paramref name="available"/> wide, and the columns hidden
    /// because the list is too narrow for them (a narrow pane of a split window). As long as 名前 at
    /// <paramref name="minName"/> and every other shown column at <see cref="Min"/> fit, nothing is hidden
    /// and the widths are <see cref="Fit(double, IReadOnlyDictionary{string, double}, IReadOnlyCollection{string}, double)"/>'s.
    /// Otherwise columns are hidden in <see cref="HideOrder"/> until the rest fits (or only 名前 is left,
    /// which is then wider than the list and clipped), and the rest is fitted. A hidden column is 0 wide
    /// in the result. For display only, as <c>Fit</c>: the stored widths, and the columns, come back
    /// when the list grows again.
    /// <para>
    /// <paramref name="priority"/> (the column the user widened last, <see cref="Stores.AppSettings.DetailsWidenedColumn"/>,
    /// or the one being dragged) keeps its stored width as long as it can: when the stored widths do not fit, the
    /// shown columns right of it give way first (in proportion down to <see cref="Min"/>, then hidden in
    /// <see cref="HideOrder"/>) and the columns left of it do not move, so a widened column pushes the
    /// columns after it into less room instead of being held back by them. Only when it and the columns
    /// left of it do not fit even alone do those give way as without a priority (名前 first, then the
    /// others, the priority column among them). Null, or a column that is not shown: no priority.
    /// </para>
    /// </summary>
    /// <para><paramref name="order"/>: the order of the movable columns (<see cref="NormalizeOrder"/>); null is <see cref="DefaultOrder"/>.</para>
    public static DetailsColumnLayout Arrange(
        double available, IReadOnlyDictionary<string, double> widths, IReadOnlyCollection<string> shownExtras,
        double minName = NameMin, string? priority = null, IReadOnlyList<string>? order = null)
    {
        order = order is null ? null : NormalizeOrder(order);
        var stored = Normalize(widths);
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        if (!double.IsFinite(available) || !double.IsFinite(minName))
        {
            return new DetailsColumnLayout(stored, hidden);
        }

        var shown = ShownInOrder(shownExtras, order);
        IReadOnlyList<string> hideOrder = HideOrder(shownExtras, order);
        if (priority is not null && (priority == Name || shown.Contains(priority))
            && stored[Name] + shown.Sum(k => stored[k]) > available)
        {
            // Display order is 名前 then the shown others, so the index of the priority splits them.
            List<string> all = [Name, .. shown];
            int at = all.IndexOf(priority);
            var right = all.Skip(at + 1).ToList();
            double fixedWidth = all.Take(at + 1).Sum(k => stored[k]);
            foreach (string key in hideOrder.Where(right.Contains).ToList())
            {
                if (fixedWidth + (right.Count * Min) <= available)
                {
                    break;
                }

                right.Remove(key);
                hidden.Add(key);
            }

            if (fixedWidth <= available)
            {
                ShrinkInProportion(stored, right, available - fixedWidth);
                return Hide(stored, hidden);
            }

            // Not even the priority column and the ones left of it fit: they give way as without a priority.
            shown = [.. all.Take(at + 1).Where(k => k != Name)];
            hideOrder = [.. hideOrder.Where(shown.Contains)];
        }

        return ArrangeShown(available, stored, shown, hideOrder, hidden, minName);
    }

    /// <summary>
    /// The fitting of <see cref="Arrange"/> without a priority over 名前 and <paramref name="shown"/>:
    /// columns are hidden in <paramref name="order"/> (added to <paramref name="hidden"/>) until 名前 at its
    /// floor and the rest at <see cref="Min"/> fit, and the rest is fitted.
    /// </summary>
    private static DetailsColumnLayout ArrangeShown(
        double available, Dictionary<string, double> stored, List<string> shown, IReadOnlyList<string> order,
        HashSet<string> hidden, double minName)
    {
        double nameFloor = Math.Min(stored[Name], Math.Max(0, minName));
        foreach (string key in order)
        {
            if (nameFloor + (shown.Count * Min) <= available)
            {
                break;
            }

            shown.Remove(key);
            hidden.Add(key);
        }

        return Hide(FitColumns(available, stored, shown, minName), hidden);
    }

    /// <summary>The layout of <paramref name="result"/> with the <paramref name="hidden"/> columns 0 wide.</summary>
    private static DetailsColumnLayout Hide(Dictionary<string, double> result, HashSet<string> hidden)
    {
        foreach (string key in hidden)
        {
            result[key] = 0;
        }

        return new DetailsColumnLayout(result, hidden);
    }

    /// <summary>
    /// The known column key <paramref name="key"/> stands for (matched as in <see cref="Normalize"/>), or null:
    /// what <c>details_widened_column</c> holds after loading.
    /// </summary>
    public static string? NormalizeKey(string? key) => KnownKey(key);

    private static string? KnownKey(string? key)
    {
        string trimmed = key?.Trim() ?? "";
        foreach (string known in Keys)
        {
            if (string.Equals(trimmed, known, StringComparison.OrdinalIgnoreCase))
            {
                return known;
            }
        }

        return null;
    }
}
