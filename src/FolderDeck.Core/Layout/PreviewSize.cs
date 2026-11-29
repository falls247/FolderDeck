namespace FolderDeck.Core.Layout;

/// <summary>Size of the file preview card (settings dialog, saved in settings.json).</summary>
public enum PreviewSize
{
    Small,

    /// <summary>The size the preview had before the setting existed (the default).</summary>
    Medium,
    Large,
}

/// <summary>Conversion between <see cref="PreviewSize"/> and its settings.json value, and the sizes behind each choice.</summary>
public static class PreviewSizes
{
    public const string Small = "small";
    public const string Medium = "medium";
    public const string Large = "large";

    public static string ToSetting(PreviewSize size) => size switch
    {
        PreviewSize.Small => Small,
        PreviewSize.Large => Large,
        _ => Medium,
    };

    /// <summary>Reads a settings value (case-insensitive); missing or unknown values are <see cref="PreviewSize.Medium"/>.</summary>
    public static PreviewSize FromSetting(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Small => PreviewSize.Small,
        Large => PreviewSize.Large,
        _ => PreviewSize.Medium,
    };

    /// <summary>Visible width of the card (DIP, without the shadow margin). Medium = 320, the width before the setting existed.</summary>
    public static double CardWidth(PreviewSize size) => size switch
    {
        PreviewSize.Small => 240,
        PreviewSize.Large => 480,
        _ => 320,
    };

    /// <summary>Most height of the picture / text / table area (DIP). Medium = 420, as before the setting existed.</summary>
    public static double BodyMaxHeight(PreviewSize size) => size switch
    {
        PreviewSize.Small => 300,
        PreviewSize.Large => 640,
        _ => 420,
    };

    /// <summary>
    /// Pixel size to decode the preview picture at, for a picture area <paramref name="pixels"/> device pixels wide.
    /// Small and Medium use the card buckets (256 / 512, like <c>ThumbnailService.Bucket</c>), so Medium keeps
    /// the pixels and memory it had before the setting existed; only Large goes on to 768 / 1024 so it stays sharp
    /// at 125 % DPI and above. The card thumbnails keep their own bucket.
    /// </summary>
    public static int PictureBucket(PreviewSize size, double pixels)
    {
        if (pixels <= 256)
        {
            return 256;
        }

        if (pixels <= 512 || size != PreviewSize.Large)
        {
            return 512;
        }

        return pixels <= 768 ? 768 : 1024;
    }
}
