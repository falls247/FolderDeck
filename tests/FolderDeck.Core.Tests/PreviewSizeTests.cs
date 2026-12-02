using FolderDeck.Core.Layout;
using FolderDeck.Core.Stores;

namespace FolderDeck.Core.Tests;

public class PreviewSizeTests
{
    [Theory]
    [InlineData("small", PreviewSize.Small)]
    [InlineData(" Large ", PreviewSize.Large)]
    [InlineData("medium", PreviewSize.Medium)]
    [InlineData("extra_large", PreviewSize.ExtraLarge)]
    [InlineData("free", PreviewSize.Free)]
    [InlineData("huge", PreviewSize.Medium)]
    [InlineData(null, PreviewSize.Medium)]
    public void FromSetting_UnknownIsMedium_AndRoundTrips(string? value, PreviewSize expected)
    {
        Assert.Equal(expected, PreviewSizes.FromSetting(value));
        Assert.Equal(expected, PreviewSizes.FromSetting(PreviewSizes.ToSetting(expected)));
    }

    [Theory]
    [InlineData(PreviewSize.Medium, 298, 512)]
    [InlineData(PreviewSize.Medium, 900, 512)]
    [InlineData(PreviewSize.Small, 200, 256)]
    [InlineData(PreviewSize.Large, 458, 512)]
    [InlineData(PreviewSize.Large, 687, 768)]
    [InlineData(PreviewSize.Large, 916, 1024)]
    [InlineData(PreviewSize.Large, 5000, 1024)]
    [InlineData(PreviewSize.ExtraLarge, 927, 1024)]
    [InlineData(PreviewSize.ExtraLarge, 1236, 1536)]
    public void PictureBucket_OnlyLargeSizesGoPast512(PreviewSize size, double pixels, int expected)
    {
        Assert.Equal(expected, PreviewSizes.PictureBucket(size, pixels));

        // Medium is the size the preview had before the setting; the sizes grow from Small to Large.
        Assert.Equal(320, PreviewSizes.CardWidth(PreviewSize.Medium));
        Assert.Equal(420, PreviewSizes.BodyMaxHeight(PreviewSize.Medium));
        Assert.True(PreviewSizes.CardWidth(PreviewSize.Small) < PreviewSizes.CardWidth(PreviewSize.Medium));
        Assert.True(PreviewSizes.CardWidth(PreviewSize.Medium) < PreviewSizes.CardWidth(PreviewSize.Large));
        Assert.True(PreviewSizes.CardWidth(PreviewSize.Large) < PreviewSizes.CardWidth(PreviewSize.ExtraLarge));
        Assert.True(PreviewSizes.BodyMaxHeight(PreviewSize.Large) < PreviewSizes.BodyMaxHeight(PreviewSize.ExtraLarge));
        Assert.True(PreviewSizes.BodyMaxHeight(PreviewSize.Small) < PreviewSizes.BodyMaxHeight(PreviewSize.Large));
    }

    [Fact]
    public void Settings_PreviewSize_DefaultsMedium_InvalidReplaced_RoundTrips()
    {
        using var tmp = new TempDir();
        string file = tmp.Combine("settings.json");
        File.WriteAllText(file, """{"version":3,"preview_size":"huge"}""");
        var store = new SettingsStore(file, FakeClock.Fixed());
        store.Load();
        Assert.Equal(PreviewSizes.Medium, store.Current.PreviewSize);
        Assert.Equal(PreviewSizes.Medium, new AppSettings().PreviewSize);

        store.Update(s => s.PreviewSize = PreviewSizes.Large);
        store.Flush();
        Assert.Contains("\"preview_size\": \"large\"", File.ReadAllText(file));

        var reloaded = new SettingsStore(file, FakeClock.Fixed());
        reloaded.Load();
        Assert.Equal(PreviewSizes.Large, reloaded.Current.PreviewSize);
    }

    [Fact]
    public void FreeSize_NoneIsLarge_RangeKept_AndRemembered()
    {
        Assert.Equal(PreviewSizes.CardWidth(PreviewSize.Large), PreviewSizes.FreeWidth(0));
        Assert.Equal(PreviewSizes.BodyMaxHeight(PreviewSize.Large), PreviewSizes.FreeHeight(0));
        Assert.Equal(PreviewSizes.FreeMinWidth, PreviewSizes.FreeWidth(10));
        Assert.Equal(PreviewSizes.FreeMaxHeight, PreviewSizes.FreeHeight(99999));

        using var tmp = new TempDir();
        string file = tmp.Combine("settings.json");
        File.WriteAllText(file, """{"version":3,"preview_size":"free","preview_free_width":700.4,"preview_free_height":-5}""");
        var store = new SettingsStore(file, FakeClock.Fixed());
        store.Load();
        Assert.Equal(PreviewSizes.Free, store.Current.PreviewSize);
        Assert.Equal(700, store.Current.PreviewFreeWidth);
        Assert.Equal(0, store.Current.PreviewFreeHeight); // invalid: none remembered

        store.Update(s => s.PreviewFreeHeight = 500);
        store.Flush();
        var reloaded = new SettingsStore(file, FakeClock.Fixed());
        reloaded.Load();
        Assert.Equal(500, reloaded.Current.PreviewFreeHeight);
    }

    [Theory]
    [InlineData(0.5, true, 0.67)]
    [InlineData(0.9, true, 1.0)]
    [InlineData(1.1, false, 1.0)]
    [InlineData(0.98, true, 1.0)] // between levels: to the next level, not past 100 %
    [InlineData(3.0, true, 3.0)] // at the top of the range: stays
    [InlineData(0.5, false, 0.5)]
    public void ZoomSteps_StepThroughFixedLevels(double current, bool up, double expected)
    {
        Assert.Equal(expected, ZoomSteps.Next(current, up, 0.5, 3), 3);
    }
}
