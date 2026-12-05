namespace FolderDeck.Core.Layout;

/// <summary>
/// A group of a list as the layout sees it: <see cref="Count"/> items from <see cref="Start"/>
/// (0 when collapsed) and whether a heading row comes first.
/// </summary>
public readonly record struct GroupSpan(int Start, int Count, bool HasHeader);

/// <summary>
/// One row of an item list: a group's heading (<see cref="IsHeader"/>, no items) or up to
/// <c>columns</c> items from <see cref="Start"/>. <see cref="Top"/> and <see cref="Height"/> (the
/// pitch: the row and the gap below it) are in content coordinates; <see cref="Group"/> is the
/// index into the groups the map was built from.
/// </summary>
public readonly record struct LayoutRow(bool IsHeader, int Group, int Start, int Count, double Top, double Height);

/// <summary>
/// The rows of an item list laid out row by row, <see cref="Columns"/> items wide (1 for the
/// details view), with a heading row before each group: the one place that turns an item index
/// into a row and a position, for the views (layout, reveal, hit testing, the marquee) and for
/// <see cref="Selection.GridNavigation"/>. A group always starts a new row, so the last row of
/// every group may be partial. Without groups the list is one group without a heading, and the
/// map is the uniform grid item i at row i / columns.
/// </summary>
public sealed class RowMap
{
    private readonly int[] _itemRowOfItem;

    private RowMap(int columns, int count, List<LayoutRow> rows, List<int> itemRows, int[] itemRowOfItem)
    {
        Columns = columns;
        Count = count;
        Rows = rows;
        ItemRows = itemRows;
        _itemRowOfItem = itemRowOfItem;
        Height = rows.Count == 0 ? 0 : rows[^1].Top + rows[^1].Height;
    }

    public int Columns { get; }

    /// <summary>The number of items.</summary>
    public int Count { get; }

    /// <summary>Every row, headings included, top to bottom.</summary>
    public IReadOnlyList<LayoutRow> Rows { get; }

    /// <summary>The indices into <see cref="Rows"/> of the rows that hold items, top to bottom.</summary>
    public IReadOnlyList<int> ItemRows { get; }

    /// <summary>The height of all rows (the last row's pitch included).</summary>
    public double Height { get; }

    /// <summary>A list without groups: <paramref name="count"/> items in rows of <paramref name="columns"/>.</summary>
    public static RowMap Uniform(int count, int columns, double itemPitch = 1) =>
        Build(null, count, columns, itemPitch, 0);

    /// <summary>
    /// The rows of <paramref name="groups"/> (null or empty: one group of all <paramref name="count"/>
    /// items without a heading). Groups are taken in order and must not overlap; items they leave
    /// out are not placed (<see cref="ItemRowOf"/> returns -1 for them).
    /// </summary>
    public static RowMap Build(IReadOnlyList<GroupSpan>? groups, int count, int columns, double itemPitch, double headerPitch)
    {
        columns = Math.Max(1, columns);
        count = Math.Max(0, count);
        if (groups is null || groups.Count == 0)
        {
            groups = [new GroupSpan(0, count, HasHeader: false)];
        }

        var rows = new List<LayoutRow>();
        var itemRows = new List<int>();
        var itemRowOf = new int[count];
        Array.Fill(itemRowOf, -1);
        double top = 0;
        for (int g = 0; g < groups.Count; g++)
        {
            GroupSpan group = groups[g];
            if (group.HasHeader)
            {
                rows.Add(new LayoutRow(true, g, group.Start, 0, top, headerPitch));
                top += headerPitch;
            }

            int end = Math.Min(count, group.Start + Math.Max(0, group.Count));
            for (int start = Math.Max(0, group.Start); start < end; start += columns)
            {
                int n = Math.Min(columns, end - start);
                for (int i = start; i < start + n; i++)
                {
                    itemRowOf[i] = itemRows.Count;
                }

                itemRows.Add(rows.Count);
                rows.Add(new LayoutRow(false, g, start, n, top, itemPitch));
                top += itemPitch;
            }
        }

        return new RowMap(columns, count, rows, itemRows, itemRowOf);
    }

    /// <summary>The index into <see cref="ItemRows"/> of the row holding item <paramref name="index"/>, or -1.</summary>
    public int ItemRowOf(int index) => index >= 0 && index < _itemRowOfItem.Length ? _itemRowOfItem[index] : -1;

    /// <summary>The index into <see cref="Rows"/> of the row holding item <paramref name="index"/>, or -1.</summary>
    public int RowOf(int index) => ItemRowOf(index) is int r and >= 0 ? ItemRows[r] : -1;

    /// <summary>The item row at <paramref name="itemRow"/> (an index into <see cref="ItemRows"/>).</summary>
    public LayoutRow ItemRow(int itemRow) => Rows[ItemRows[itemRow]];

    /// <summary>The index into <see cref="Rows"/> of the row that covers <paramref name="y"/>, clamped to the first / last row; -1 without rows.</summary>
    public int RowAt(double y)
    {
        if (Rows.Count == 0)
        {
            return -1;
        }

        int lo = 0;
        int hi = Rows.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (Rows[mid].Top <= y)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo;
    }
}
