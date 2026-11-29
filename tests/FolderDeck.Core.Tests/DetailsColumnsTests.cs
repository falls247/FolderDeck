using FolderDeck.Core.Layout;
using FolderDeck.Core.Text;

namespace FolderDeck.Core.Tests;

public class DetailsColumnsTests
{
    [Fact]
    public void Normalize_FillsDefaults_Clamps_AndDropsUnknownKeys()
    {
        var defaults = DetailsColumns.Normalize(null);
        Assert.Equal(4 + DetailsPropertyColumns.All.Count, defaults.Count); // the extra columns keep widths while hidden
        Assert.Equal(140, defaults["date_taken"]);
        Assert.Equal(360, defaults[DetailsColumns.Name]);
        Assert.Equal(150, defaults[DetailsColumns.Modified]);
        Assert.Equal(170, defaults[DetailsColumns.Type]);
        Assert.Equal(96, defaults[DetailsColumns.Size]);

        var normalized = DetailsColumns.Normalize(new Dictionary<string, double>
        {
            [DetailsColumns.Modified] = 10,     // below Min
            [" Type "] = 5000,                  // hand-edited key, above Max
            [DetailsColumns.Size] = double.NaN, // garbage -> default
            ["NAME"] = 50,                      // below the name's own minimum
            ["bogus"] = 300,                    // unknown key
        });
        Assert.Equal(4 + DetailsPropertyColumns.All.Count, normalized.Count);
        Assert.Equal(DetailsColumns.NameMin, normalized[DetailsColumns.Name]);
        Assert.Equal(DetailsColumns.Min, normalized[DetailsColumns.Modified]);
        Assert.Equal(DetailsColumns.Max, normalized[DetailsColumns.Type]);
        Assert.Equal(96, normalized[DetailsColumns.Size]);
        Assert.False(normalized.ContainsKey("bogus"));
    }

    [Fact]
    public void Arrange_HidesColumnsFromTheRight_OnlyWhenEvenTheirSmallestWidthsDoNotFit()
    {
        var stored = DetailsColumns.Normalize(null);
        double allAtMinimum = DetailsColumns.NameMin + (3 * DetailsColumns.Min); // 264

        // Room for every column at its minimum: nothing hidden, the widths are Fit's.
        var fits = DetailsColumns.Arrange(allAtMinimum, stored, []);
        Assert.Empty(fits.Hidden);
        Assert.Equal(DetailsColumns.Fit(allAtMinimum, stored, []), fits.Widths);

        // One pixel less: 種類 goes first, and the rest is fitted into the width.
        var narrow = DetailsColumns.Arrange(allAtMinimum - 1, stored, []);
        Assert.Equal([DetailsColumns.Type], narrow.Hidden);
        Assert.Equal(0, narrow.Widths[DetailsColumns.Type]);
        Assert.True(narrow.Widths[DetailsColumns.Name] + narrow.Widths[DetailsColumns.Modified] + narrow.Widths[DetailsColumns.Size] <= allAtMinimum - 1);

        // Then サイズ, then 更新日時; 名前 stays, clipped when even it does not fit.
        Assert.True(DetailsColumns.Arrange(DetailsColumns.NameMin + DetailsColumns.Min, stored, []).Hidden.SetEquals([DetailsColumns.Type, DetailsColumns.Size]));
        var nameOnly = DetailsColumns.Arrange(60, stored, []);
        Assert.Equal(3, nameOnly.Hidden.Count);
        Assert.Equal(DetailsColumns.NameMin, nameOnly.Widths[DetailsColumns.Name]);

        // A wide stored width does not hide anything while the minimums fit (Fit shrinks it).
        Assert.Empty(DetailsColumns.Arrange(300, stored, []).Hidden);
    }

    [Fact]
    public void Arrange_WithAWidenedName_ShrinksAndHidesTheOtherColumnsBeforeName()
    {
        var stored = DetailsColumns.Normalize(new Dictionary<string, double> { [DetailsColumns.Name] = 600 });

        // 600 + 150 + 170 + 96 does not fit in 700: without a priority 名前 gives way first.
        Assert.True(DetailsColumns.Arrange(700, stored, []).Widths[DetailsColumns.Name] < 600);

        // With 名前 as the priority it keeps 600; 種類 is hidden, 更新日時 and サイズ share the rest.
        var widened = DetailsColumns.Arrange(700, stored, [], priority: DetailsColumns.Name);
        Assert.Equal(600, widened.Widths[DetailsColumns.Name]);
        Assert.Equal([DetailsColumns.Type], widened.Hidden);
        Assert.True(widened.Widths[DetailsColumns.Modified] >= DetailsColumns.Min && widened.Widths[DetailsColumns.Size] >= DetailsColumns.Min);
        Assert.True(widened.Widths[DetailsColumns.Name] + widened.Widths[DetailsColumns.Modified] + widened.Widths[DetailsColumns.Size] <= 700);

        // Narrower than 名前 alone: every other column is hidden and 名前 takes the list.
        var nameOnly = DetailsColumns.Arrange(500, stored, [], priority: DetailsColumns.Name);
        Assert.Equal(3, nameOnly.Hidden.Count);
        Assert.Equal(500, nameOnly.Widths[DetailsColumns.Name]);
    }

    [Fact]
    public void Arrange_WithAWidenedMiddleColumn_LeavesTheColumnsLeftOfItAlone()
    {
        var stored = DetailsColumns.Normalize(new Dictionary<string, double> { [DetailsColumns.Type] = 300 });

        // 360 + 150 + 300 + 96 = 906 in 900: only サイズ (right of 種類) gives way.
        var layout = DetailsColumns.Arrange(900, stored, [], priority: DetailsColumns.Type);
        Assert.Empty(layout.Hidden);
        Assert.Equal(360, layout.Widths[DetailsColumns.Name]);
        Assert.Equal(150, layout.Widths[DetailsColumns.Modified]);
        Assert.Equal(300, layout.Widths[DetailsColumns.Type]);
        Assert.Equal(90, layout.Widths[DetailsColumns.Size]);

        // The setting keeps a known key only.
        var settings = new FolderDeck.Core.Stores.AppSettings { DetailsWidenedColumn = " NAME " };
        settings.Normalize();
        Assert.Equal(DetailsColumns.Name, settings.DetailsWidenedColumn);
        settings.DetailsWidenedColumn = "bogus";
        settings.Normalize();
        Assert.Null(settings.DetailsWidenedColumn);
    }

    [Fact]
    public void NormalizeOrder_KeepsKnownKeysOnce_AndAppendsTheMissingOnesInTheDefaultOrder()
    {
        var order = DetailsColumns.NormalizeOrder([" SIZE ", "name", "bogus", null, "rating", "size"]);
        Assert.Equal(DetailsColumns.DefaultOrder.Count, order.Count);
        Assert.Equal([DetailsColumns.Size, "rating", DetailsColumns.Modified, DetailsColumns.Type], order.Take(4));
        Assert.DoesNotContain(DetailsColumns.Name, order);
        Assert.Equal(DetailsColumns.DefaultOrder, DetailsColumns.NormalizeOrder(null));

        var settings = new FolderDeck.Core.Stores.AppSettings { DetailsColumnOrder = ["type"] };
        settings.Normalize();
        Assert.Equal(DetailsColumns.Type, settings.DetailsColumnOrder![0]);
        var copy = settings.Clone();
        copy.DetailsColumnOrder!.Clear();
        Assert.Equal(DetailsColumns.DefaultOrder.Count, settings.DetailsColumnOrder.Count);
    }

    [Fact]
    public void Move_PutsTheColumnInFrontOfAnother_OrAtTheEnd()
    {
        var order = DetailsColumns.DefaultOrder;
        Assert.Equal([DetailsColumns.Size, DetailsColumns.Modified, DetailsColumns.Type], DetailsColumns.Move(order, DetailsColumns.Size, DetailsColumns.Modified).Take(3));
        Assert.Equal(DetailsColumns.Modified, DetailsColumns.Move(order, DetailsColumns.Modified, null)[^1]);
        Assert.Equal(order, DetailsColumns.Move(order, DetailsColumns.Name, DetailsColumns.Type)); // 名前 does not move
        Assert.Equal(order, DetailsColumns.Move(order, DetailsColumns.Type, "bogus"));
    }

    [Fact]
    public void Arrange_FollowsTheOrder_ForThePriorityAndTheExtraColumnsToHide()
    {
        // サイズ first: widening it squeezes 更新日時 and 種類, which are now right of it.
        var order = DetailsColumns.Move(null, DetailsColumns.Size, DetailsColumns.Modified);
        var stored = DetailsColumns.Normalize(new Dictionary<string, double> { [DetailsColumns.Size] = 400 });
        var layout = DetailsColumns.Arrange(900, stored, [], priority: DetailsColumns.Size, order: order);
        Assert.Equal(360, layout.Widths[DetailsColumns.Name]);
        Assert.Equal(400, layout.Widths[DetailsColumns.Size]);
        Assert.True(layout.Widths[DetailsColumns.Modified] + layout.Widths[DetailsColumns.Type] <= 140);

        // The rightmost shown extra column as placed by the order is hidden first.
        string[] extras = ["date_taken", "rating"];
        var moved = DetailsColumns.Move(null, "rating", DetailsColumns.Modified);
        Assert.Equal(["date_taken", "rating"], DetailsColumns.HideOrder(extras, moved).Take(2));
    }

    [Fact]
    public void Arrange_HidesTheShownExtraColumnsFirst_RightmostFirst()
    {
        var extras = DetailsPropertyColumns.All.Take(2).Select(c => c.Id).ToList();
        var stored = DetailsColumns.Normalize(null);
        double allAtMinimum = DetailsColumns.NameMin + (5 * DetailsColumns.Min);
        var layout = DetailsColumns.Arrange(allAtMinimum - 1, stored, extras);
        Assert.Equal([extras[1]], layout.Hidden);
        Assert.Equal(0, layout.Widths[extras[1]]);
        Assert.Equal([extras[1], extras[0], DetailsColumns.Type, DetailsColumns.Size, DetailsColumns.Modified], DetailsColumns.HideOrder(extras));
    }

    [Fact]
    public void Fit_CountsOnlyTheShownExtraColumns_AndShrinksThemWithTheOthers()
    {
        var widths = DetailsColumns.Normalize(new Dictionary<string, double> { ["date_taken"] = 200, ["authors"] = 300 });
        double baseSum = 360 + 150 + 170 + 96;

        // Room for the base columns and 撮影日時: nothing changes; 作成者 (hidden) is not counted.
        var fitted = DetailsColumns.Fit(baseSum + 200, widths, ["date_taken"]);
        Assert.Equal(200, fitted["date_taken"]);
        Assert.Equal(360, fitted[DetailsColumns.Name]);

        // 100 too narrow: 名前 gives way first (down to its minimum), the shown extra keeps its width.
        fitted = DetailsColumns.Fit(baseSum + 100, widths, ["date_taken"]);
        Assert.Equal(260, fitted[DetailsColumns.Name]);
        Assert.Equal(200, fitted["date_taken"]);

        // Far too narrow: the extra column shrinks in proportion with 更新日時 / 種類 / サイズ, never below Min.
        fitted = DetailsColumns.Fit(300, widths, ["date_taken"]);
        Assert.True(fitted["date_taken"] < 200 && fitted["date_taken"] >= DetailsColumns.Min);
        Assert.Equal(300, fitted["authors"]); // hidden: its stored width, untouched
    }

    [Fact]
    public void NormalizeShown_KnownIdsOnce_InTheFixedOrder_AndTheSettingIsCopied()
    {
        Assert.Equal(
            ["date_taken", "authors", "rating"],
            DetailsPropertyColumns.NormalizeShown(["rating", " AUTHORS ", "bogus", null, "date_taken", "rating"]));

        var settings = new FolderDeck.Core.Stores.AppSettings { DetailsExtraColumns = ["Rating", "x"] };
        settings.Normalize();
        Assert.Equal(["rating"], settings.DetailsExtraColumns);
        var copy = settings.Clone();
        copy.DetailsExtraColumns!.Add("authors");
        Assert.Single(settings.DetailsExtraColumns);
    }

    [Fact]
    public void Fit_KeepsStoredWidths_WhenTheyFit()
    {
        var widths = new Dictionary<string, double>
        {
            [DetailsColumns.Name] = 300,
            [DetailsColumns.Modified] = 200,
            [DetailsColumns.Type] = 100,
            [DetailsColumns.Size] = 80,
        };

        // 300 + 200 + 100 + 80 = 680: the 120 px left of 800 stay empty right of the last column.
        var fitted = DetailsColumns.Fit(800, widths);
        Assert.Equal(300, fitted[DetailsColumns.Name]);
        Assert.Equal(200, fitted[DetailsColumns.Modified]);
        Assert.Equal(100, fitted[DetailsColumns.Type]);
        Assert.Equal(80, fitted[DetailsColumns.Size]);
    }

    [Fact]
    public void Fit_ShrinksTheNameFirst_ThenTheOthers()
    {
        var widths = new Dictionary<string, double>(DetailsColumns.Defaults) { [DetailsColumns.Name] = 500 };

        // The others take 416; of 700 the name gets the remaining 284, the others keep their widths.
        var fitted = DetailsColumns.Fit(700, widths);
        Assert.Equal(284, fitted[DetailsColumns.Name]);
        Assert.Equal(150, fitted[DetailsColumns.Modified]);
        Assert.Equal(170, fitted[DetailsColumns.Type]);
        Assert.Equal(96, fitted[DetailsColumns.Size]);

        // A wide list does not stretch the name past its stored width.
        Assert.Equal(500, DetailsColumns.Fit(1000, widths)[DetailsColumns.Name]);
    }

    private static IEnumerable<KeyValuePair<string, double>> BaseOnly(IReadOnlyDictionary<string, double> widths) =>
        widths.Where(pair => DetailsPropertyColumns.ById(pair.Key) is null);

    [Fact]
    public void Fit_ShrinksColumnsToLeaveTheNameWidth_ButNeverBelowMin()
    {
        // The others sum to 416; 400 wide leaves 280 for them once the name is down to 120:
        // each gives up half of what it has above Min.
        var fitted = DetailsColumns.Fit(400, DetailsColumns.Defaults);
        Assert.Equal(120, fitted[DetailsColumns.Name]);
        Assert.Equal(99, fitted[DetailsColumns.Modified]);
        Assert.Equal(109, fitted[DetailsColumns.Type]);
        Assert.Equal(72, fitted[DetailsColumns.Size]);
        Assert.Equal(400, BaseOnly(fitted).Sum(pair => pair.Value)); // the hidden extra columns are not drawn

        var narrow = DetailsColumns.Fit(100, DetailsColumns.Defaults);
        Assert.Equal(DetailsColumns.NameMin, narrow[DetailsColumns.Name]);
        Assert.All(
            BaseOnly(narrow).Where(pair => pair.Key != DetailsColumns.Name),
            pair => Assert.Equal(DetailsColumns.Min, pair.Value));

        // With no name minimum the same 416 px are enough for the stored widths.
        var custom = DetailsColumns.Fit(416, DetailsColumns.Defaults, minName: 0);
        Assert.Equal(150, custom[DetailsColumns.Modified]);
        Assert.Equal(96, custom[DetailsColumns.Size]);
    }

    [Theory]
    [InlineData(0L, "0 KB")]
    [InlineData(1L, "1 KB")]
    [InlineData(1024L, "1 KB")]
    [InlineData(1025L, "2 KB")]
    [InlineData(1263616L, "1,234 KB")]
    [InlineData(long.MaxValue, "9,007,199,254,740,992 KB")]
    public void FileSizeKb_RoundsUpToWholeKilobytes_WithThousandsSeparators(long bytes, string expected)
    {
        Assert.Equal(expected, DetailsText.FileSizeKb(bytes));
    }

    [Theory]
    [InlineData(".jpg", false, "JPG ファイル")]
    [InlineData("Docx", false, "DOCX ファイル")]
    [InlineData("", false, "ファイル")]
    [InlineData(".", false, "ファイル")]
    [InlineData(".d", true, "ファイル フォルダー")]
    public void TypeFallback_NamesTheExtension_OrTheFolder(string extension, bool isFolder, string expected)
    {
        Assert.Equal(expected, DetailsText.TypeFallback(extension, isFolder));
    }
}
