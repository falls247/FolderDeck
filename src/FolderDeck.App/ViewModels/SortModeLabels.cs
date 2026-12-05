using FolderDeck.Core.Ordering;

namespace FolderDeck.ViewModels;

/// <summary>User-facing names of the sort modes (toolbar button and its menu).</summary>
public static class SortModeLabels
{
    /// <summary>Last menu item on 最近の履歴 / よく使う項目 and folder tabs: forgets the drag &amp; drop order.</summary>
    public const string ResetManual = "手動の並びをリセット";

    /// <summary>Tooltip of <see cref="ResetManual"/> on 最近の履歴 / よく使う項目.</summary>
    public const string ResetManualTip = "ドラッグで並べた順を破棄して、既定の順（最近の履歴は使った順、よく使う項目はピン留め→よく使う順）に戻します。";

    /// <summary>Tooltip of <see cref="ResetManual"/> in a folder tab.</summary>
    public const string ResetManualFolderTip = "このフォルダでドラッグで並べた順を破棄して、既定の順（フォルダ→ファイル、名前順）に戻します。";

    /// <summary>The tooltip of <see cref="ResetManual"/> for a tab of <paramref name="kind"/>.</summary>
    public static string ResetManualTipFor(TabKind kind) => kind == TabKind.Folder ? ResetManualFolderTip : ResetManualTip;
    /// <summary>The submenu of the groupings (the toolbar's 並べ替え menu, the blank area's menu).</summary>
    public const string GroupMenu = "グループで表示";

    /// <summary>
    /// Menu item text of a grouping. At a top level (最近の履歴 / よく使う項目) the dates are when the
    /// items were used, elsewhere when they were modified.
    /// </summary>
    public static string Group(CardGroupMode mode, bool topLevel) => mode switch
    {
        CardGroupMode.Type => "種類",
        CardGroupMode.Day => topLevel ? "使った日" : "更新日（日ごと）",
        CardGroupMode.Week => topLevel ? "使った週" : "更新日（週ごと）",
        CardGroupMode.Month => topLevel ? "使った月" : "更新日（月ごと）",
        _ => "なし",
    };

    /// <summary>Short text on the toolbar button.</summary>
    public static string Short(CardSortMode mode) => mode switch
    {
        CardSortMode.NameAsc => "名前 ↑",
        CardSortMode.NameDesc => "名前 ↓",
        CardSortMode.ModifiedAsc => "更新日 ↑",
        CardSortMode.ModifiedDesc => "更新日 ↓",
        CardSortMode.SizeAsc => "サイズ ↑",
        CardSortMode.SizeDesc => "サイズ ↓",
        CardSortMode.TypeAsc => "種類 ↑",
        CardSortMode.TypeDesc => "種類 ↓",
        _ => "手動",
    };

    /// <summary>Menu item text.</summary>
    public static string Long(CardSortMode mode) => mode switch
    {
        CardSortMode.NameAsc => "名前（昇順）",
        CardSortMode.NameDesc => "名前（降順）",
        CardSortMode.ModifiedAsc => "更新日（昇順）",
        CardSortMode.ModifiedDesc => "更新日（降順）",
        CardSortMode.SizeAsc => "サイズ（昇順）",
        CardSortMode.SizeDesc => "サイズ（降順）",
        CardSortMode.TypeAsc => "種類（昇順）",
        CardSortMode.TypeDesc => "種類（降順）",
        _ => "手動（ドラッグで並べた順）",
    };
}

/// <summary>User-facing names of the item filter (toolbar button left of the sort button, and its menu).</summary>
public static class FilterLabels
{
    /// <summary>Short text on the toolbar button.</summary>
    public static string Short(ItemFilter filter) => filter switch
    {
        ItemFilter.Folders => "フォルダのみ",
        ItemFilter.Files => "ファイルのみ",
        _ => "すべて",
    };

    /// <summary>Menu item text.</summary>
    public static string Long(ItemFilter filter) => filter switch
    {
        ItemFilter.Folders => "フォルダのみ表示",
        ItemFilter.Files => "ファイルのみ表示",
        _ => "すべて表示",
    };
}
