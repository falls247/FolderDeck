namespace FolderDeck.Core.Layout;

/// <summary>Size of the file preview card (settings dialog, saved in settings.json).</summary>
public enum PreviewSize
{
    Small,

    /// <summary>The size the preview had before the setting existed (the default).</summary>
    Medium,
    Large,

    /// <summary>特大: wider and taller than Large, for big screens.</summary>
    ExtraLarge,

    /// <summary>
    /// フリー: the size the user dragged the preview to (its corner grip), remembered in settings.json
    /// (<c>preview_free_width</c> / <c>preview_free_height</c>); Large's size until one is remembered.
    /// </summary>
    Free,
}

/// <summary>Conversion between <see cref="PreviewSize"/> and its settings.json value, and the sizes behind each choice.</summary>
public static class PreviewSizes
{
    public const string Small = "small";
    public const string Medium = "medium";
    public const string Large = "large";
    public const string ExtraLarge = "extra_large";
    public const string Free = "free";

    /// <summary>Range of the フリー size (DIP): the card width and the most height of its body.</summary>
    public const double FreeMinWidth = 240;

    public const double FreeMaxWidth = 1600;

    public const double FreeMinHeight = 160;

    public const double FreeMaxHeight = 2000;

    public static string ToSetting(PreviewSize size) => size switch
    {
        PreviewSize.Small => Small,
        PreviewSize.Large => Large,
        PreviewSize.ExtraLarge => ExtraLarge,
        PreviewSize.Free => Free,
        _ => Medium,
    };

    /// <summary>Reads a settings value (case-insensitive); missing or unknown values are <see cref="PreviewSize.Medium"/>.</summary>
    public static PreviewSize FromSetting(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Small => PreviewSize.Small,
        Large => PreviewSize.Large,
        ExtraLarge => PreviewSize.ExtraLarge,
        Free => PreviewSize.Free,
        _ => PreviewSize.Medium,
    };

    /// <summary>Visible width of the card (DIP, without the shadow margin). Medium = 320, the width before the setting existed.</summary>
    public static double CardWidth(PreviewSize size) => size switch
    {
        PreviewSize.Small => 240,
        PreviewSize.Large => 480,
        PreviewSize.ExtraLarge => 640,
        PreviewSize.Free => 480,
        _ => 320,
    };

    /// <summary>Most height of the picture / text / table area (DIP). Medium = 420, as before the setting existed.</summary>
    public static double BodyMaxHeight(PreviewSize size) => size switch
    {
        PreviewSize.Small => 300,
        PreviewSize.Large => 640,
        PreviewSize.ExtraLarge => 840,
        PreviewSize.Free => 640,
        _ => 420,
    };

    /// <summary>The フリー card width for a remembered value: none (0 or less) is Large's 480; others are kept in range.</summary>
    public static double FreeWidth(double remembered) =>
        remembered > 0 ? Math.Clamp(Math.Round(remembered), FreeMinWidth, FreeMaxWidth) : CardWidth(PreviewSize.Large);

    /// <summary>The フリー body height for a remembered value: none (0 or less) is Large's 640; others are kept in range.</summary>
    public static double FreeHeight(double remembered) =>
        remembered > 0 ? Math.Clamp(Math.Round(remembered), FreeMinHeight, FreeMaxHeight) : BodyMaxHeight(PreviewSize.Large);

    /// <summary>
    /// Pixel size to decode the preview picture at, for a picture area <paramref name="pixels"/> device pixels wide.
    /// Small and Medium use the card buckets (256 / 512, like <c>ThumbnailService.Bucket</c>), so Medium keeps
    /// the pixels and memory it had before the setting existed; only Large goes on to 768 / 1024 so it stays sharp
    /// at 125 % DPI and above, and Extra large and フリー on to 1536 (Extra large's picture is 618 DIP wide: 927 px at 150 %). The card thumbnails keep their own bucket.
    /// </summary>
    public static int PictureBucket(PreviewSize size, double pixels)
    {
        if (pixels <= 256)
        {
            return 256;
        }

        if (pixels <= 512 || size is not (PreviewSize.Large or PreviewSize.ExtraLarge or PreviewSize.Free))
        {
            return 512;
        }

        if (pixels <= 768)
        {
            return 768;
        }

        return pixels <= 1024 || size == PreviewSize.Large ? 1024 : 1536;
    }
}
