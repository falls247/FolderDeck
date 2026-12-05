namespace FolderDeck.Core.Ordering;

/// <summary>How a tab groups its cards under headings (one mode per tab, saved in settings.json as <c>group_mode</c>).</summary>
public enum CardGroupMode
{
    None,

    /// <summary>By the type name the details list shows ("Microsoft Word 文書", "ファイル フォルダー").</summary>
    Type,

    /// <summary>By the local calendar day of the time (modified, or last used at a top level).</summary>
    Day,

    /// <summary>By the local calendar week (Monday to Sunday).</summary>
    Week,

    /// <summary>By the local calendar month.</summary>
    Month,
}

/// <summary>Conversion between <see cref="CardGroupMode"/> and its settings.json value.</summary>
public static class CardGroupModes
{
    public const string None = "none";
    public const string Type = "type";
    public const string Day = "day";
    public const string Week = "week";
    public const string Month = "month";

    /// <summary>Every mode in menu order.</summary>
    public static IReadOnlyList<CardGroupMode> All { get; } =
        [CardGroupMode.None, CardGroupMode.Type, CardGroupMode.Day, CardGroupMode.Week, CardGroupMode.Month];

    public static string ToSetting(CardGroupMode mode) => mode switch
    {
        CardGroupMode.Type => Type,
        CardGroupMode.Day => Day,
        CardGroupMode.Week => Week,
        CardGroupMode.Month => Month,
        _ => None,
    };

    /// <summary>Reads a settings value (case-insensitive); missing or unknown values are <see cref="CardGroupMode.None"/>.</summary>
    public static CardGroupMode FromSetting(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Type => CardGroupMode.Type,
        Day => CardGroupMode.Day,
        Week => CardGroupMode.Week,
        Month => CardGroupMode.Month,
        _ => CardGroupMode.None,
    };

    public static bool IsByDate(CardGroupMode mode) => mode is CardGroupMode.Day or CardGroupMode.Week or CardGroupMode.Month;
}
