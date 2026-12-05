using FolderDeck.Core.Layout;
using FolderDeck.Core.Ordering;
using FolderDeck.Core.Selection;
using FolderDeck.Core.Stores;

namespace FolderDeck.Core.Tests;

public class CardGroupingTests
{
    private sealed record Item(string Name, string Type, DateTime? Time, bool Folder = false);

    private static IReadOnlyList<ItemGroup<Item>> Group(IReadOnlyList<Item> items, CardGroupMode mode, CardSortMode sort = CardSortMode.NameAsc) =>
        CardGrouping.Group(items, mode, sort, i => i.Folder, i => i.Type, i => i.Time);

    private static string[] Describe(IReadOnlyList<ItemGroup<Item>> groups) =>
        [.. groups.Select(g => g.Label + ":" + string.Join(",", g.Items.Select(i => i.Name)))];

    [Fact]
    public void Type_GroupsByName_KeepsItemOrder_FoldersFirstOrLast()
    {
        Item[] sorted =
        [
            new("b.jpg", "JPG ファイル", null), new("報告書.docx", "Microsoft Word 文書", null),
            new("a.jpg", "JPG ファイル", null), new("写真", "ファイル フォルダー", null, Folder: true),
            new("集計.xlsx", "Microsoft Excel ワークシート", null), new("議事録.docx", "microsoft word 文書", null),
        ];

        Assert.Equal(
            ["ファイル フォルダー:写真", "JPG ファイル:b.jpg,a.jpg", "Microsoft Excel ワークシート:集計.xlsx", "Microsoft Word 文書:報告書.docx,議事録.docx"],
            Describe(Group(sorted, CardGroupMode.Type)));

        // 種類の降順: the type names reversed, the folders last.
        Assert.Equal(
            ["Microsoft Word 文書", "Microsoft Excel ワークシート", "JPG ファイル", "ファイル フォルダー"],
            Group(sorted, CardGroupMode.Type, CardSortMode.TypeDesc).Select(g => g.Label));
        Assert.Empty(Group(sorted, CardGroupMode.None));
    }

    [Fact]
    public void Dates_DayWeekMonth_NewestFirst_NoDateLast()
    {
        Item[] sorted =
        [
            new("sun", "", new DateTime(2026, 12, 6, 23, 0, 0)),  // Sunday: the week of Monday 11/30
            new("none", "", null),
            new("mon", "", new DateTime(2026, 12, 7, 0, 30, 0)),  // Monday: a new week
            new("sat", "", new DateTime(2026, 12, 5, 8, 0, 0)),
            new("nov", "", new DateTime(2026, 11, 2, 12, 0, 0)),
        ];

        Assert.Equal(
            ["2026/12/07（月）:mon", "2026/12/06（日）:sun", "2026/12/05（土）:sat", "2026/11/02（月）:nov", "日付なし:none"],
            Describe(Group(sorted, CardGroupMode.Day)));
        Assert.Equal(
            ["2026/12/07 – 12/13:mon", "2026/11/30 – 12/06:sun,sat", "2026/11/02 – 11/08:nov", "日付なし:none"],
            Describe(Group(sorted, CardGroupMode.Week)));
        Assert.Equal(
            ["2026年11月:nov", "2026年12月:sun,mon,sat", "日付なし:none"],
            Describe(Group(sorted, CardGroupMode.Month, CardSortMode.ModifiedAsc))); // oldest first; 日付なし still last
    }

    [Fact]
    public void WeekLabel_RepeatsTheYear_AcrossNewYear()
    {
        DateTime monday = CardGrouping.WeekStart(new DateTime(2027, 1, 1));
        Assert.Equal(new DateTime(2026, 12, 28), monday);
        Assert.Equal("2026/12/28 – 2027/01/03", CardGrouping.WeekLabel(monday));
    }

    [Fact]
    public void RowMap_GroupsStartNewRows_HeadersOffsetTops()
    {
        // 3 columns; groups of 4 (header) and 2 (header), then a collapsed group (header, no items).
        var map = RowMap.Build([new(0, 4, true), new(4, 2, true), new(6, 0, true)], count: 6, columns: 3, itemPitch: 100, headerPitch: 30);

        Assert.Equal(
            ["H0@0", "0+3@30", "3+1@130", "H1@230", "4+2@260", "H2@360"],
            map.Rows.Select(r => r.IsHeader ? $"H{r.Group}@{r.Top}" : $"{r.Start}+{r.Count}@{r.Top}"));
        Assert.Equal(390, map.Height);
        Assert.Equal(4, map.RowOf(4));
        Assert.Equal(2, map.ItemRowOf(5));
        Assert.Equal(3, map.RowAt(240)); // the second heading
        Assert.Equal(0, map.RowAt(-5));

        // Without groups: the uniform grid.
        var uniform = RowMap.Uniform(7, 3, itemPitch: 92);
        Assert.Equal([0, 3, 6], uniform.Rows.Select(r => r.Start));
        Assert.Equal([0, 92, 184], uniform.Rows.Select(r => r.Top));
    }

    [Theory]
    [InlineData(2, NavKey.Down, 3)]     // into the group's short last row: its last item
    [InlineData(3, NavKey.Down, 4)]     // across the heading into the next group, same column
    [InlineData(5, NavKey.Up, 3)]       // up into a short row: its last item
    [InlineData(4, NavKey.Up, 3)]
    [InlineData(1, NavKey.PageDown, 5)] // two item rows down, same column
    [InlineData(5, NavKey.PageDown, 6)] // already this column's last: the last item
    [InlineData(6, NavKey.PageUp, 2)]   // column 2 two item rows up
    public void Navigation_OverGroups(int current, NavKey key, int expected)
    {
        // Groups 0..3 and 4..6 in 3 columns:  [0 1 2] [3] | [4 5 6]
        var map = RowMap.Build([new(0, 4, true), new(4, 3, true)], count: 7, columns: 3, itemPitch: 100, headerPitch: 30);
        Assert.Equal(expected, GridNavigation.Move(current, key, map, pageRows: 2));
    }

    [Fact]
    public void Marquee_OverGroups_SkipsHeadingsAndMissingCells()
    {
        // [0 1 2] [3] | heading | [4 5]; cells 100 × 80, pitch 112 × 92, heading 30.
        var map = RowMap.Build([new(0, 4, true), new(4, 2, true)], count: 6, columns: 3, itemPitch: 92, headerPitch: 30);
        int[] Selected(MarqueeRect rect) => [.. MarqueeGrid.Indices(MarqueeGrid.Span(rect, map, 100, 80, 112), map)];

        Assert.Equal([1, 2, 5], Selected(new MarqueeRect(150, 50, 300, 250))); // rows 0..2, columns 1..2
        Assert.Empty(Selected(new MarqueeRect(0, 215, 300, 240)));             // only the second heading
        Assert.Equal([3, 4], Selected(new MarqueeRect(0, 150, 50, 300)));
    }

    [Fact]
    public void Settings_GroupMode_MissingOrUnknown_IsNone()
    {
        var s = new AppSettings
        {
            OpenTabs =
            [
                new OpenTabSetting { Kind = "folder", Root = @"E:\a" },
                new OpenTabSetting { Kind = "folder", Root = @"E:\b", GroupMode = " WEEK " },
                new OpenTabSetting { Kind = "folder", Root = @"E:\c", GroupMode = "bogus" },
            ],
            LastGroupMode = "month",
        };
        s.Normalize();
        Assert.Equal(["none", "week", "none"], s.OpenTabs!.Select(t => t.GroupMode));
        Assert.Equal("month", s.LastGroupMode);
    }
}
