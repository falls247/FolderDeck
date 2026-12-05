using System.Text.Json.Serialization;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Layout;
using FolderDeck.Core.Ordering;

namespace FolderDeck.Core.Stores;

/// <summary>
/// Where the main window was (<c>window</c>). <see cref="Left"/> … <see cref="Height"/> are DIPs as WPF reports them,
/// which depend on the DPI of the monitor the window was on; <see cref="Normal"/> is the restored (not maximized)
/// rectangle in physical pixels, which the window gets back exactly on any monitor. Older versions read the DIPs only.
/// </summary>
public sealed class WindowPlacementSetting
{
    public double? Left { get; set; }

    public double? Top { get; set; }

    public double Width { get; set; } = 1280;

    public double Height { get; set; } = 800;

    public bool Maximized { get; set; }

    /// <summary>The restored rectangle in physical pixels (workspace coordinates, as GetWindowPlacement); null: unknown.</summary>
    public PixelRect? Normal { get; set; }
}

/// <summary>A rectangle in physical pixels.</summary>
public sealed record PixelRect(int Left, int Top, int Width, int Height)
{
    /// <summary>Too small or too large to be a window (a broken file): not used.</summary>
    [JsonIgnore]
    public bool IsPlausible => Width >= 100 && Height >= 100 && Width <= 100_000 && Height <= 100_000
        && Math.Abs((long)Left) <= 1_000_000 && Math.Abs((long)Top) <= 1_000_000;
}

public sealed class LocationSetting
{
    public string Root { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;
}

/// <summary>
/// One open tab of the tab strip (<c>open_tabs</c>): its kind (<see cref="AppSettings.TabRecent"/>,
/// <see cref="AppSettings.TabFrequent"/> or <see cref="AppSettings.TabFolder"/>), its root folder
/// (a normalized path; "" = the top level of 最近の履歴 / よく使う項目) and the path below that root.
/// </summary>
public sealed class OpenTabSetting
{
    /// <summary>An entry without a kind is a folder tab: that is what the version 1 files hold.</summary>
    public string? Kind { get; set; } = AppSettings.TabFolder;

    public string Root { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    /// <summary>
    /// The <see cref="Paths.FolderIdentity"/> of the folder the tab shows (null while unknown, and at a
    /// top level): the tab follows the folder when it was renamed or moved while the app was closed.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FileId { get; set; }

    /// <summary>
    /// How the tab shows its items (<see cref="CardShapes"/>: portrait / square / details). Null in files
    /// written before it was kept per tab: <see cref="AppSettings.Normalize"/> fills it from <see cref="AppSettings.CardShape"/>.
    /// </summary>
    public string? CardShape { get; set; }

    /// <summary>
    /// The tab's sort mode (<see cref="CardSortModes"/>). Null in files written before it was kept per tab:
    /// <see cref="AppSettings.Normalize"/> fills it from the kind's <see cref="AppSettings.SortModes"/>.
    /// </summary>
    public string? SortMode { get; set; }

    /// <summary>
    /// The tab's grouping (<see cref="CardGroupModes"/>: none / type / day / week / month). Missing in files written
    /// before grouping existed: <see cref="AppSettings.Normalize"/> makes it <c>none</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupMode { get; set; }

    /// <summary>
    /// The tab's card size (<see cref="AppSettings.CardSizeMin"/>〜<see cref="AppSettings.CardSizeMax"/>). Null in files
    /// written before it was kept per tab: <see cref="AppSettings.Normalize"/> fills it from <see cref="AppSettings.CardSize"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? CardSize { get; set; }

    /// <summary>
    /// The tab's widths of the details list's columns (<see cref="Layout.DetailsColumns"/> keys). Null in files written
    /// before they were kept per tab: <see cref="AppSettings.Normalize"/> fills it (and <see cref="DetailsWidenedColumn"/>)
    /// from <see cref="AppSettings.DetailsColumns"/>. Always present once normalized: it tells a new entry from an old one.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, double>? DetailsColumns { get; set; }

    /// <summary>The tab's column widened last (<see cref="AppSettings.DetailsWidenedColumn"/>, per tab), or null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DetailsWidenedColumn { get; set; }

    /// <summary>
    /// 短縮表示 (the tab's menu): the strip shows the first <see cref="AppSettings.ShortTabChars"/> characters of
    /// its name. Written only when true; missing in older files (not shortened). Not kept in registered_panes.json.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Shortened { get; set; }

    /// <summary>A copy of every member (what <see cref="AppSettings.Clone"/> and <see cref="PaneNodeSetting.Clone"/> hand out).</summary>
    public OpenTabSetting Clone() => new()
    {
        Kind = Kind,
        Root = Root,
        Path = Path,
        FileId = FileId,
        CardShape = CardShape,
        SortMode = SortMode,
        GroupMode = GroupMode,
        CardSize = CardSize,
        DetailsColumns = DetailsColumns is null ? null : new Dictionary<string, double>(DetailsColumns),
        DetailsWidenedColumn = DetailsWidenedColumn,
        Shortened = Shortened,
    };
}

/// <summary>
/// A node of a pane layout (see <see cref="PaneLayoutSettings"/>): a split <c>{ "split": "columns", "ratio": 0.5, "first": …, "second": … }</c>
/// (<c>columns</c>: side by side, <c>rows</c>: stacked; <c>ratio</c> is the first part's share) or a leaf
/// holding exactly one of <c>{ "pane": 0 }</c> (an index into <see cref="AppSettings.OpenTabs"/>: the tab that
/// pane shows; settings.json), <c>{ "tab": { … } }</c> (the tab itself; registered_panes.json) or
/// <c>{ "empty": true }</c> (an empty pane; both files).
/// </summary>
public sealed class PaneNodeSetting
{
    /// <summary><see cref="PaneLayoutSettings.Columns"/> or <see cref="PaneLayoutSettings.Rows"/>; null for a leaf.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Split { get; set; }

    /// <summary>Of a split: the share of <see cref="First"/>. Missing: <see cref="PaneRules.DefaultRatio"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Ratio { get; set; }

    /// <summary>Of a leaf: the index in <see cref="AppSettings.OpenTabs"/> of the tab the pane shows.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Pane { get; set; }

    /// <summary>Of a leaf: true for an empty pane (one that shows no tab). Not written otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Empty { get; set; }

    /// <summary>Of a leaf of a registered pane: the tab the pane opens (its location and view).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpenTabSetting? Tab { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PaneNodeSetting? First { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PaneNodeSetting? Second { get; set; }

    /// <summary>A leaf for an empty pane: <c>{ "empty": true }</c>.</summary>
    public static PaneNodeSetting EmptyLeaf() => new() { Empty = true };

    public PaneNodeSetting Clone() => new()
    {
        Split = Split,
        Ratio = Ratio,
        Pane = Pane,
        Empty = Empty,
        Tab = Tab?.Clone(),
        First = First?.Clone(),
        Second = Second?.Clone(),
    };
}

/// <summary>
/// One pane group of <c>pane_groups</c>: a window layout of 2 to <see cref="PaneRules.MaxPanes"/> panes, each
/// showing an open tab (<c>pane</c>, a tab is in at most one group) or empty, at least one of them a tab.
/// </summary>
public sealed class PaneGroupSetting
{
    /// <summary>The tree (see <see cref="PaneLayoutSettings.IsValidGroup"/>).</summary>
    public PaneNodeSetting? Layout { get; set; }

    /// <summary>The active pane: its index among the leaves in reading order (0-based).</summary>
    public int Active { get; set; }

    /// <summary>
    /// Id in registered_panes.json (<see cref="RegisteredPanesStore"/>) of the registered pane the group
    /// was opened from; null when it was not (or is no longer known to come from one).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RegisteredPane { get; set; }

    /// <summary>
    /// The group is collapsed on the tab strip (one item: the folder icon and its tabs' shortened names; a
    /// click on its bar). Written only when true; missing in older files (expanded).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Collapsed { get; set; }

    public PaneGroupSetting Clone() => new()
    {
        Layout = Layout?.Clone(),
        Active = Active,
        RegisteredPane = RegisteredPane,
        Collapsed = Collapsed,
    };
}

/// <summary>Ids of the sidebar's collapsible sections (<c>sidebar_collapsed_sections</c>).</summary>
public static class SidebarSections
{
    /// <summary>クイック アクセス: 最近の履歴 and よく使う項目.</summary>
    public const string Quick = "quick";

    /// <summary>登録ファイル (registered_files.json), above 登録フォルダ.</summary>
    public const string Files = "files";

    /// <summary>登録フォルダ.</summary>
    public const string Registered = "registered";

    /// <summary>登録ペイン (registered_panes.json), below 登録フォルダ.</summary>
    public const string Panes = "panes";

    /// <summary>PC: the drives.</summary>
    public const string Pc = "pc";

    public static IReadOnlyList<string> All { get; } = [Quick, Files, Registered, Panes, Pc];
}

/// <summary>settings.json (§13.2). Missing keys keep these defaults.</summary>
public sealed class AppSettings
{
    public const int CardSizeMin = 120;
    public const int CardSizeMax = 400;
    public const int CardSizeStep = 20;
    public const int CardSizeDefault = 200;

    /// <summary>Range of <see cref="TextScale"/> (percent of the standard text size).</summary>
    public const int TextScaleMin = 100;
    public const int TextScaleMax = 150;
    public const int TextScaleStep = 10;
    public const int TextScaleDefault = 100;

    /// <summary>
    /// Range of <see cref="CascadeNameLines"/>. The maximum lets a 255-character (NTFS per-name limit)
    /// full-width name show whole in a flyout at 100 %: the name column is about
    /// 280 − 2×(10+1) − 6 row padding − 8 scroll bar − 22 icon − ~17 chevron ≈ 205 DIP, a full-width
    /// character of the 12 DIP font is about 12 DIP wide → ~17 characters a line → 255 / 17 = 15.
    /// </summary>
    public const int CascadeNameLinesMin = 1;
    public const int CascadeNameLinesMax = 15;
    public const int CascadeNameLinesDefault = 1;

    /// <summary>Range of <see cref="ShortTabChars"/> (短縮タブに表示する文字数): 0 shows the icon only.</summary>
    public const int ShortTabCharsMin = 0;
    public const int ShortTabCharsMax = 30;
    public const int ShortTabCharsDefault = 4;

    public const int ThumbCacheMbDefault = 512;
    public const int ThumbCacheMbMax = 8192;

    /// <summary>Range of <see cref="ThumbMemoryMb"/>: the default is the size the memory cache had before it was a setting.</summary>
    public const int ThumbMemoryMbMin = 32;
    public const int ThumbMemoryMbMax = 4096;
    public const int ThumbMemoryMbDefault = 192;

    /// <summary>Range of <see cref="HiddenTabsMemoryMb"/>.</summary>
    public const int HiddenTabsMemoryMbMax = 4096;
    public const int HiddenTabsMemoryMbDefault = 128;

    /// <summary>Range of <see cref="AutoRefreshSeconds"/>: below 2 s a share would not answer faster (redirector cache) and big folders would be listed all the time.</summary>
    public const int AutoRefreshSecondsMin = 2;
    public const int AutoRefreshSecondsMax = 3600;
    public const int AutoRefreshSecondsDefault = 5;

    public const double SidebarWidthMin = 140;
    public const double SidebarWidthMax = 480;
    public const double SidebarWidthDefault = 220;

    /// <summary>
    /// Version of the file layout. 3: the window may be split into panes, each showing one open tab or
    /// empty (<see cref="PaneGroups"/>; 0.8.0 wrote one split as <see cref="SplitLayout"/>, migrated when
    /// <c>pane_groups</c> is missing; a file with neither is not split, so a version 2 file needs no conversion). 2: one tab
    /// strip (<see cref="OpenTabs"/> holds every tab and <see cref="SelectedTab"/> says which is shown).
    /// 1: two fixed tabs plus folder tabs (<see cref="LastTab"/>, <see cref="Locations"/>, <see cref="SelectedFolderTab"/>).
    /// </summary>
    public const int CurrentVersion = 3;

    /// <summary>The first version with one tab strip: files below it go through <see cref="MigrateLegacyTabs"/>.</summary>
    private const int TabStripVersion = 2;

    /// <summary>Folder tabs remembered across restarts (more are simply not saved).</summary>
    public const int OpenTabsMax = 50;

    public const string TabRecent = "recent";
    public const string TabFrequent = "frequent";

    /// <summary>The folder tabs: one key for all of them.</summary>
    public const string TabFolder = "folder";

    /// <summary>Key of the former 登録フォルダ tab (now the sidebar): only read to carry its sort mode over.</summary>
    private const string LegacyTabRegistered = "registered";

    /// <summary>A file without the key is one this layout wrote (the version 1 program always wrote 1).</summary>
    public int Version { get; set; } = CurrentVersion;

    public WindowPlacementSetting? Window { get; set; } = new();

    /// <summary>
    /// The open tabs, left to right: 最近の履歴 and よく使う項目 (each at most once) and the folder
    /// tabs. Null only until <see cref="Normalize"/>: settings that never held the key open
    /// 最近の履歴; a saved empty list stays empty (every tab was closed).
    /// </summary>
    public List<OpenTabSetting>? OpenTabs { get; set; }

    /// <summary>Index in <see cref="OpenTabs"/> of the shown tab; -1 when no tab is open.</summary>
    public int SelectedTab { get; set; }

    /// <summary>
    /// Read for migration only: how 0.8.0 split the window (each leaf's <c>pane</c> the index in
    /// <see cref="OpenTabs"/> of the tab that pane shows, <see cref="SelectedTab"/> the active pane). When
    /// <see cref="PaneGroups"/> is missing, <see cref="Normalize"/> turns it into the one group; after
    /// <see cref="Normalize"/> it is always null, so it is no longer written.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PaneNodeSetting? SplitLayout { get; set; }

    /// <summary>
    /// The pane groups, each a window layout of 2 to <see cref="PaneRules.MaxPanes"/> panes (see
    /// <see cref="PaneGroupSetting"/>); a tab is in at most one of them. Null only until <see cref="Normalize"/>
    /// (a file without the key migrates <see cref="SplitLayout"/>), then a list, empty when nothing is split.
    /// An exe that does not know it drops the key and shows <see cref="SelectedTab"/> alone.
    /// </summary>
    public List<PaneGroupSetting>? PaneGroups { get; set; }

    /// <summary>Index in <see cref="PaneGroups"/> of the group on screen; -1: none (<see cref="SelectedTab"/> is shown alone).</summary>
    public int ShownGroup { get; set; } = -1;

    /// <summary>
    /// Version 1 only: which tab was shown (<see cref="TabRecent"/>, <see cref="TabFrequent"/> or
    /// <see cref="TabFolder"/>). Read by <see cref="MigrateLegacyTabs"/>, then null and not written.
    /// The version 1 program writes it back when it saves a file of this layout, which is how an
    /// upgrade after a downgrade is noticed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastTab { get; set; }

    /// <summary>Version 1 only: where 最近の履歴 and よく使う項目 were (root "" = their top level).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, LocationSetting>? Locations { get; set; }

    /// <summary>
    /// Version 1 only: index of the shown folder tab among the folder tabs. Never written as null:
    /// the version 1 program reads it as a plain number and would reject the whole file.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SelectedFolderTab { get; set; }

    /// <summary>Width of the sidebar (DIP); kept while the sidebar is hidden.</summary>
    public double SidebarWidth { get; set; } = SidebarWidthDefault;

    /// <summary>The whole sidebar is hidden (the toggle at the left end of the tab row).</summary>
    public bool SidebarCollapsed { get; set; }

    /// <summary>
    /// The sidebar sections that are folded to their header (<see cref="SidebarSections"/> ids).
    /// A section that is not listed is expanded, so a section added later starts expanded.
    /// </summary>
    public List<string>? SidebarCollapsedSections { get; set; }

    /// <summary>
    /// Card size of the tab used last. Each tab keeps its own (<see cref="OpenTabSetting.CardSize"/>); a tab
    /// that is opened (not restored) starts with this one, and open_tabs entries without one take it.
    /// </summary>
    public int CardSize { get; set; } = CardSizeDefault;

    /// <summary>
    /// View mode of the tab used last: cards, <c>portrait</c> (3:4 thumbnail) or <c>square</c> (1:1),
    /// or the <c>details</c> list. Each tab keeps its own (<see cref="OpenTabSetting.CardShape"/>); a tab
    /// that is opened (not restored) starts with this one, and open_tabs entries without one take it.
    /// </summary>
    public string? CardShape { get; set; } = CardShapes.Portrait;

    /// <summary>
    /// Widths (DIP) of the columns of the details list: <c>name</c>, <c>modified</c>, <c>type</c>,
    /// <c>size</c> (see <see cref="Layout.DetailsColumns"/>; a missing key loads as its default), of the tab used last.
    /// Each tab keeps its own (<see cref="OpenTabSetting.DetailsColumns"/>); a tab that is opened (not restored)
    /// starts with these, and open_tabs entries without them take them.
    /// </summary>
    public Dictionary<string, double>? DetailsColumns { get; set; }

    /// <summary>
    /// The column of the details list the user widened last (a <see cref="Layout.DetailsColumns"/> key), or null:
    /// when the list is too narrow for the stored widths, it keeps its width and the columns right of it give way
    /// first (<see cref="Layout.DetailsColumns.Arrange"/>). An unknown key loads as null. Of the tab used last, as
    /// <see cref="DetailsColumns"/> (each tab keeps its own: <see cref="OpenTabSetting.DetailsWidenedColumn"/>).
    /// </summary>
    public string? DetailsWidenedColumn { get; set; }

    /// <summary>
    /// The order of the columns of the details list after 名前 (keys of <see cref="Layout.DetailsColumns.DefaultOrder"/>,
    /// hidden extra columns included), changed by dragging a title. Every movable key once after loading
    /// (<see cref="Layout.DetailsColumns.NormalizeOrder"/>: a missing one goes to its default place at the end).
    /// </summary>
    public List<string>? DetailsColumnOrder { get; set; }

    /// <summary>
    /// The extra columns shown in the details view (ids of <see cref="Layout.DetailsPropertyColumns"/>,
    /// chosen with the header's right-click menu). Empty by default: only the four base columns.
    /// </summary>
    public List<string>? DetailsExtraColumns { get; set; }

    /// <summary>Colour theme: <c>system</c> (follow Windows), <c>light</c> or <c>dark</c>.</summary>
    public string? Theme { get; set; } = AppThemes.System;

    /// <summary>
    /// 文字の大きさ in percent of the standard size (<see cref="TextScaleMin"/>–<see cref="TextScaleMax"/>,
    /// steps of <see cref="TextScaleStep"/>): the text of the sidebar, the cards, the details list
    /// and the cascade lists, and the rows that hold it. Applied at startup and on OK in the settings.
    /// </summary>
    public int TextScale { get; set; } = TextScaleDefault;

    /// <summary>
    /// Most lines a name takes in the cascade lists (the card overlay and every flyout),
    /// <see cref="CascadeNameLinesMin"/>–<see cref="CascadeNameLinesMax"/>. 1 keeps one line with 「…」;
    /// more wraps a long name up to that many lines. Applied at startup and on OK in the settings.
    /// </summary>
    public int CascadeNameLines { get; set; } = CascadeNameLinesDefault;

    /// <summary>
    /// プレビューの大きさ: <c>small</c>, <c>medium</c> (the size before the setting existed), <c>large</c>, <c>extra_large</c> or <c>free</c>
    /// (<see cref="PreviewSizes"/>). Read when a preview opens, so a change applies from the next one.
    /// </summary>
    public string? PreviewSize { get; set; } = PreviewSizes.Medium;

    /// <summary>
    /// The フリー preview size the user dragged to (DIP): the card width and the most height of its body.
    /// 0: none remembered yet (Large's size is used: <see cref="PreviewSizes.FreeWidth"/> / <see cref="PreviewSizes.FreeHeight"/>).
    /// </summary>
    public double PreviewFreeWidth { get; set; }

    public double PreviewFreeHeight { get; set; }

    /// <summary>
    /// Sort mode per kind of tab, as earlier versions kept it: <see cref="TabRecent"/> / <see cref="TabFrequent"/> /
    /// <see cref="TabFolder"/> → <c>manual</c>, <c>name_asc</c>, <c>name_desc</c>, <c>modified_asc</c>, <c>modified_desc</c>,
    /// <c>size_asc</c>, <c>size_desc</c>, <c>type_asc</c>, <c>type_desc</c>. Each tab keeps its own now
    /// (<see cref="OpenTabSetting.SortMode"/>): this is read only to fill open_tabs entries without one, and
    /// still written (the last sort mode set in a tab of that kind) for an earlier exe.
    /// </summary>
    public Dictionary<string, string>? SortModes { get; set; } = new();

    /// <summary>
    /// Sort mode of the tab used last (the shown one; the last shown while no tab is open): a tab that is
    /// opened, not restored, starts with it and with <see cref="CardShape"/>. Missing: the selected open tab's.
    /// </summary>
    public string? LastSortMode { get; set; }

    /// <summary>Grouping of the tab used last (as <see cref="LastSortMode"/>): a tab that is opened, not restored, starts with it. Missing: <c>none</c>.</summary>
    public string? LastGroupMode { get; set; }

    /// <summary>
    /// What the top level of <see cref="TabRecent"/> / <see cref="TabFrequent"/> shows:
    /// <c>all</c>, <c>folders</c> or <c>files</c>.
    /// </summary>
    public Dictionary<string, string>? FilterModes { get; set; } = new();

    public bool ShowHidden { get; set; }

    /// <summary>
    /// List names starting with '.' (.vscode, .gitignore). Independent of <see cref="ShowHidden"/>: a '.'
    /// entry that is also hidden (Git for Windows marks .git so) needs both.
    /// </summary>
    public bool ShowDotItems { get; set; }

    /// <summary>What folder listings include, from <see cref="ShowHidden"/> and <see cref="ShowDotItems"/>.</summary>
    public ListingFilter ToListingFilter() =>
        (ShowHidden ? ListingFilter.Hidden : ListingFilter.None) | (ShowDotItems ? ListingFilter.DotNames : ListingFilter.None);

    /// <summary>
    /// Ask before a program (ShellActions.IsExecutable) runs. Not asked for the double click of
    /// <see cref="OpenOnDoubleClick"/> (on a card / details row); every other way of opening still asks.
    /// </summary>
    public bool ConfirmExecutables { get; set; } = true;

    public bool IncludeWindowsRecent { get; set; } = true;

    public int RecentLimit { get; set; } = 100;

    public int FrequentLimit { get; set; } = 50;

    public DateTimeOffset? RecentClearedAt { get; set; }

    public bool AddToWindowsRecent { get; set; }

    /// <summary>"Show in Explorer" uses a new tab of the running File Explorer window (Windows 11 22H2+).</summary>
    public bool OpenExplorerInNewTab { get; set; }

    /// <summary>
    /// Items of a tab (cards, rows of the details list) open on a double click; a single click
    /// without Ctrl / Shift selects only that item (the default, as Explorer). Off: a single click opens.
    /// Read at every click, so OK in the settings applies without a restart. A settings.json that
    /// already has the key keeps its value (a missing key is on).
    /// </summary>
    public bool OpenOnDoubleClick { get; set; } = true;

    /// <summary>
    /// Right-click menu of items: <c>app</c> (the app's own menu) or <c>windows</c> (Explorer's
    /// menu with the app's entries on top of it).
    /// </summary>
    public string? ItemMenu { get; set; } = ItemMenuStyles.App;

    /// <summary>
    /// Where the message line is shown: <c>top</c> (under the toolbar), <c>bottom</c> (under the
    /// items) or <c>off</c> (success messages are not shown; info, warnings and errors still are, at
    /// the top). Applied on OK in the settings, without a restart.
    /// </summary>
    public string? MessagePosition { get; set; } = MessagePlacements.Top;

    /// <summary>
    /// Upper limit, in megabytes, of the thumbnail cache kept in the data folder (<c>thumbs</c>);
    /// 0 turns the disk cache off. Read at startup.
    /// </summary>
    public int ThumbCacheMb { get; set; } = ThumbCacheMbDefault;

    /// <summary>
    /// Upper limit, in megabytes, of the decoded thumbnails kept in memory (the thumbnail service's
    /// LRU). Applied on OK.
    /// </summary>
    public int ThumbMemoryMb { get; set; } = ThumbMemoryMbDefault;

    /// <summary>
    /// Upper limit, in megabytes, of the thumbnails that the cards of hidden tabs hold beyond the
    /// memory cache (<see cref="ThumbMemoryMb"/>): past it the screens hidden longest ago let go of
    /// their cards. 0 = a hidden screen holds nothing beyond the cache. Applied on OK.
    /// </summary>
    public int HiddenTabsMemoryMb { get; set; } = HiddenTabsMemoryMbDefault;

    /// <summary>
    /// The folder shown is listed again every <see cref="AutoRefreshSeconds"/> and its list is
    /// updated when something changed (off: only F5 and the app's own operations reload it).
    /// Applied on OK in the settings, without a restart. On by default; a settings.json that already
    /// has the key keeps its value (a missing key is on).
    /// </summary>
    public bool AutoRefresh { get; set; } = true;

    /// <summary>The interval of <see cref="AutoRefresh"/>, in seconds (kept while it is off).</summary>
    public int AutoRefreshSeconds { get; set; } = AutoRefreshSecondsDefault;

    /// <summary>
    /// 常駐モード: start at the Windows sign-in, hidden in the notification area (the Run key of
    /// HKCU holds the exe and <c>--background</c>, see <see cref="Infrastructure.LoginStartup"/>).
    /// Off by default. The registry is the truth: at startup this follows what is registered
    /// (not with <c>--data-dir</c>, which never touches the Run key).
    /// </summary>
    public bool StartAtLogin { get; set; }

    /// <summary>
    /// 常駐モード: closing the window hides it in the notification area instead of quitting (the
    /// tray's 終了 quits). Off by default.
    /// </summary>
    public bool KeepRunningOnClose { get; set; }

    /// <summary>名前で検索 (Ctrl+F) looks only in the shown folder.</summary>
    public const string SearchScopeFolder = "folder";

    /// <summary>名前で検索 (Ctrl+F) also looks in the subfolders (Windows Search and a walk, see <see cref="Listing.DeepSearch"/>).</summary>
    public const string SearchScopeRecursive = "recursive";

    /// <summary>
    /// Where the search of a folder looks: <see cref="SearchScopeFolder"/> (the default, the list
    /// shown) or <see cref="SearchScopeRecursive"/>. Unknown values are the default.
    /// </summary>
    public string? SearchScope { get; set; } = SearchScopeFolder;

    [JsonIgnore]
    public bool SearchesRecursively => SearchScope == SearchScopeRecursive;

    /// <summary>
    /// The search of a folder also looks in the text of Office documents and PDFs (the 本文 switch
    /// of the search box, see <see cref="Listing.ContentSearch"/>), where <see cref="SearchScope"/> says. Off by default.
    /// </summary>
    public bool SearchContents { get; set; }

    /// <summary>
    /// タブバーの重複を許可する: opening a folder (a 登録フォルダ, a drive, the cascade opened from them) always
    /// opens a new folder tab. Off by default: a folder tab that already shows that folder is shown instead.
    /// </summary>
    public bool AllowDuplicateTabs { get; set; }

    /// <summary>
    /// 短縮タブに表示する文字数: how many characters a shortened tab (its menu's 「タブを短縮表示」, 自動タブ短縮)
    /// and each tab of a collapsed pane group show; 0 the icon only.
    /// </summary>
    public int ShortTabChars { get; set; } = ShortTabCharsDefault;

    /// <summary>
    /// 自動タブ短縮: while the tabs do not fit the strip, tabs other than the shown ones are shortened (the
    /// longest first) until they fit; pane groups are never collapsed by it. Off by default.
    /// </summary>
    public bool AutoShortenTabs { get; set; }

    /// <summary>
    /// 登録ペインの内容を自動記録する: a pane group opened from a registered pane writes its layout back to
    /// it whenever it changes (現在のペインを上書きする is then not needed). Off by default.
    /// </summary>
    public bool PaneAutoRecord { get; set; }

    /// <summary>
    /// 登録ペインを開くとき同じ場所のタブを使う: opening a registered pane uses an open folder tab at the same
    /// location instead of opening a new one (最近の履歴 / よく使う項目 are always reused). On by default.
    /// </summary>
    public bool PaneReuseOpenTabs { get; set; } = true;

    /// <summary>ペインを閉じたときにタブも閉じる: closing a pane closes its tab too (off: the tab stays on the strip).</summary>
    public bool PaneCloseClosesTab { get; set; }

    /// <summary>
    /// 名前列に対してカスケードを表示する: in the details view, resting anywhere on a folder's name column
    /// (not only on its name) opens its list, beside the column. Off by default.
    /// </summary>
    public bool DetailsCascadeOnNameColumn { get; set; }

    /// <summary>
    /// カード表示でクロップする: a picture fills the card's thumbnail area and the overflow is cut off
    /// (on), or the whole picture shows inside the area (off, the default: a square picture on a
    /// square card loses nothing).
    /// </summary>
    public bool CropCardThumbnails { get; set; }

    /// <summary>
    /// カード内にプレビューを表示する: a text file's card shows its first lines in its thumbnail area
    /// (on, the default), or only its icon (off: nothing of the file is read for its card).
    /// </summary>
    public bool ShowCardPreviews { get; set; } = true;

    /// <summary>
    /// クラウドの同期状態を表示する: cards and details rows show the shell icon overlay of their item as
    /// Explorer does (the sync marks of OneDrive, Google Drive…) (on, the default), or none (off: the
    /// overlay handlers are not asked).
    /// </summary>
    public bool ShowSyncOverlays { get; set; } = true;

    /// <summary>
    /// MD プレビューを有効化する: the preview of a Markdown file (.md / .markdown) is the rendered document
    /// (headings, lists, tables, code, local pictures; it scrolls and Ctrl + wheel zooms it) (on), or its
    /// lines in colour like any text file (off, the default).
    /// </summary>
    public bool MarkdownPreview { get; set; }

    /// <summary>
    /// 動画プレビューを有効化する: the preview of a video plays it (muted, looping; a bar and 10-second steps move it, a click
    /// on the picture pauses it and a double-click opens the file) (on), or shows the shell's frame of it and a click opens
    /// it (off, the default). Also whether an animated GIF's preview moves (on) or shows its first frame (off).
    /// </summary>
    public bool VideoPreview { get; set; }

    /// <summary>
    /// ZIP の中身を一覧で表示する: resting on a zip archive (.zip / .jar / .nupkg) opens its contents as a
    /// cascade list, folders in it open deeper lists, a file in it previews and a click opens a read-only copy
    /// of it from a temporary folder (on, the default), or the preview shows only its file count (off).
    /// </summary>
    public bool ArchiveBrowse { get; set; } = true;

    public static int ClampCardSize(int value) => Snap(value, CardSizeMin, CardSizeMax, CardSizeStep);

    public static int ClampTextScale(int value) => Snap(value, TextScaleMin, TextScaleMax, TextScaleStep);

    public static int ClampCascadeNameLines(int value) => Math.Clamp(value, CascadeNameLinesMin, CascadeNameLinesMax);

    public static int ClampShortTabChars(int value) => Math.Clamp(value, ShortTabCharsMin, ShortTabCharsMax);

    /// <summary>Pulls <paramref name="value"/> into min…max, onto the nearest step from min.</summary>
    private static int Snap(int value, int min, int max, int step)
    {
        int clamped = Math.Clamp(value, min, max);
        int steps = (int)Math.Round((clamped - min) / (double)step);
        return min + (steps * step);
    }

    /// <summary>Sort mode of a tab; missing or unknown values are <see cref="CardSortMode.Manual"/>.</summary>
    public CardSortMode SortModeOf(string tab) =>
        SortModes is not null && SortModes.TryGetValue(tab, out string? mode) ? CardSortModes.FromSetting(mode) : CardSortMode.Manual;

    public void SetSortMode(string tab, CardSortMode mode)
    {
        SortModes ??= new Dictionary<string, string>();
        SortModes[tab] = CardSortModes.ToSetting(mode);
    }

    /// <summary>Filter of a tab's top level; missing or unknown values are <see cref="ItemFilter.All"/>.</summary>
    public ItemFilter FilterOf(string tab) =>
        FilterModes is not null && FilterModes.TryGetValue(tab, out string? filter) ? ItemFilters.FromSetting(filter) : ItemFilter.All;

    public void SetFilter(string tab, ItemFilter filter)
    {
        FilterModes ??= new Dictionary<string, string>();
        FilterModes[tab] = ItemFilters.ToSetting(filter);
    }

    public static double ClampSidebarWidth(double value) =>
        double.IsFinite(value) ? Math.Clamp(Math.Round(value), SidebarWidthMin, SidebarWidthMax) : SidebarWidthDefault;

    /// <summary>The sidebar section <paramref name="id"/> (<see cref="SidebarSections"/>) is folded to its header.</summary>
    public bool IsSectionCollapsed(string id) => SidebarCollapsedSections?.Contains(id) == true;

    public void SetSectionCollapsed(string id, bool collapsed)
    {
        SidebarCollapsedSections ??= [];
        SidebarCollapsedSections.Remove(id);
        if (collapsed)
        {
            SidebarCollapsedSections.Add(id);
        }
    }

    /// <summary>
    /// Turns the version 1 tab keys into <see cref="OpenTabs"/> / <see cref="SelectedTab"/>: 最近の履歴
    /// and よく使う項目 (both were always there, at their saved locations), then the folder tabs, with
    /// the tab that was shown selected. Every entry of a version 1 <c>open_tabs</c> is a folder tab,
    /// whatever kind it carries. Does nothing to settings that are already in the current layout.
    /// </summary>
    public void MigrateLegacyTabs()
    {
        if (Version >= TabStripVersion && LastTab is null)
        {
            return;
        }

        // Same order as version 1: entries without a root go first, then the index is clamped.
        var folders = (OpenTabs ?? [])
            .Where(t => t is not null && !string.IsNullOrWhiteSpace(t.Root))
            .Take(OpenTabsMax)
            .Select(t => new OpenTabSetting { Kind = TabFolder, Root = t.Root, Path = t.Path ?? string.Empty })
            .ToList();
        int selectedFolder = Math.Clamp(SelectedFolderTab ?? 0, 0, Math.Max(0, folders.Count - 1));

        OpenTabSetting Fixed(string kind)
        {
            LocationSetting? loc = null;
            Locations?.TryGetValue(kind, out loc);
            return loc is null || string.IsNullOrWhiteSpace(loc.Root)
                ? new OpenTabSetting { Kind = kind }
                : new OpenTabSetting { Kind = kind, Root = loc.Root, Path = loc.Path ?? string.Empty };
        }

        OpenTabs = [Fixed(TabRecent), Fixed(TabFrequent), .. folders];
        SelectedTab = LastTab switch
        {
            TabFrequent => 1,
            TabFolder when folders.Count > 0 => 2 + selectedFolder,
            _ => 0,
        };
        LastTab = null;
        Locations = null;
        SelectedFolderTab = null;
        SplitLayout = null; // its indexes were into the tabs that are now rebuilt
        PaneGroups = null;
        ShownGroup = -1;
        Version = CurrentVersion;
    }

    /// <summary>
    /// Turns the split of 0.8.0 (<see cref="SplitLayout"/>) into one pane group when the file has no
    /// <see cref="PaneGroups"/>: the selected tab's pane is the active one and the group is shown. 0.8.0 never
    /// wrote a split without the selected tab; such a group is kept but not shown (the tab is shown alone, as
    /// 0.8.0 did). Runs before the open tabs are normalized: the leaves are still indexes into the tabs as
    /// written. <see cref="SplitLayout"/> is null afterwards in every case.
    /// </summary>
    private void MigrateSplitLayout()
    {
        var split = SplitLayout;
        SplitLayout = null;
        if (PaneGroups is not null || OpenTabs is null || !PaneLayoutSettings.IsValid(split, OpenTabs.Count))
        {
            return;
        }

        int active = PaneLayoutSettings.LeavesOf(split!).FindIndex(leaf => leaf.Pane == SelectedTab);
        PaneGroups = [new PaneGroupSetting { Layout = split, Active = Math.Max(active, 0) }];
        ShownGroup = active >= 0 ? 0 : -1;
    }

    /// <summary>
    /// Brings <see cref="OpenTabs"/> into shape and keeps <see cref="SelectedTab"/> on the entry it
    /// pointed at while entries are dropped (when that very entry goes: on the one after it). Returns,
    /// for each entry it was given, its index now (-1: dropped); null on a first run (there were none).
    /// </summary>
    private int[]? NormalizeOpenTabs()
    {
        if (OpenTabs is null)
        {
            OpenTabs = [new OpenTabSetting { Kind = TabRecent }]; // first run
            SelectedTab = 0;
            return null;
        }

        var newIndex = new int[OpenTabs.Count];
        Array.Fill(newIndex, -1);
        var kept = new List<OpenTabSetting>(OpenTabs.Count);
        int selected = -1;
        bool recent = false;
        bool frequent = false;
        int folders = 0;

        // The folder tabs in a pane group are kept whatever their place: the cap of OpenTabsMax drops
        // folder tabs from the right, which would otherwise take the groups' panes with them.
        var shown = new HashSet<int>();
        foreach (var group in PaneGroups ?? [])
        {
            if (group is not null && PaneLayoutSettings.IsGroupShape(group.Layout))
            {
                foreach (var leaf in PaneLayoutSettings.LeavesOf(group.Layout!))
                {
                    if (leaf.Pane is int pane && pane >= 0 && pane < OpenTabs.Count)
                    {
                        shown.Add(pane);
                    }
                }
            }
        }

        int reserved = shown.Count(i => OpenTabs[i] is { } t && !string.IsNullOrWhiteSpace(t.Root)
            && t.Kind?.Trim().ToLowerInvariant() is not (TabRecent or TabFrequent));
        for (int i = 0; i < OpenTabs.Count; i++)
        {
            if (i == SelectedTab)
            {
                selected = kept.Count;
            }

            var tab = OpenTabs[i];
            if (tab is null)
            {
                continue;
            }

            // An entry of unknown kind is a folder tab (with a root) or nothing, never 最近の履歴.
            string kind = tab.Kind?.Trim().ToLowerInvariant() switch
            {
                TabRecent => TabRecent,
                TabFrequent => TabFrequent,
                _ => TabFolder,
            };
            bool blankRoot = string.IsNullOrWhiteSpace(tab.Root);
            bool keep = kind switch
            {
                TabRecent => !recent,
                TabFrequent => !frequent,
                _ => !blankRoot && (shown.Contains(i) || folders < OpenTabsMax - reserved),
            };
            if (!keep)
            {
                continue;
            }

            recent |= kind == TabRecent;
            frequent |= kind == TabFrequent;
            folders += kind == TabFolder && !shown.Contains(i) ? 1 : 0;
            tab.Kind = kind;
            tab.Root = blankRoot ? string.Empty : tab.Root;
            tab.Path = blankRoot ? string.Empty : tab.Path ?? string.Empty;
            tab.FileId = blankRoot || string.IsNullOrWhiteSpace(tab.FileId) ? null : tab.FileId;
            newIndex[i] = kept.Count;
            kept.Add(tab);
        }

        OpenTabs = kept;
        SelectedTab = kept.Count == 0 ? -1 : Math.Clamp(selected < 0 ? SelectedTab : selected, 0, kept.Count - 1);
        return newIndex;
    }

    /// <summary>
    /// Makes <see cref="PaneGroups"/> point at the entries <see cref="NormalizeOpenTabs"/> kept
    /// (<paramref name="newIndex"/>: where each entry it was given is now; null on a first run: no groups).
    /// A leaf whose tab was dropped, or whose tab an earlier group or leaf shows already, becomes an empty
    /// pane; a group of the wrong shape or without any tab left is dropped (see
    /// <see cref="PaneLayoutSettings.NormalizeGroup"/>). <see cref="PaneGroupSetting.Active"/> out of range is
    /// the first pane, a blank <see cref="PaneGroupSetting.RegisteredPane"/> none, and <see cref="ShownGroup"/>
    /// follows its group (-1 when that group was dropped).
    /// </summary>
    private void NormalizePaneGroups(int[]? newIndex)
    {
        var groups = PaneGroups ?? [];
        int shownGroup = ShownGroup;
        PaneGroups = [];
        ShownGroup = -1;
        if (newIndex is null)
        {
            return;
        }

        var used = new HashSet<int>();
        for (int i = 0; i < groups.Count; i++)
        {
            if (groups[i] is not { } group || PaneLayoutSettings.NormalizeGroup(group.Layout, newIndex, used) is not { } layout)
            {
                continue;
            }

            int leaves = PaneLayoutSettings.LeavesOf(layout).Count;
            if (i == shownGroup)
            {
                ShownGroup = PaneGroups.Count;
            }

            PaneGroups.Add(new PaneGroupSetting
            {
                Layout = layout,
                Active = group.Active >= 0 && group.Active < leaves ? group.Active : 0,
                RegisteredPane = string.IsNullOrWhiteSpace(group.RegisteredPane) ? null : group.RegisteredPane,
                Collapsed = group.Collapsed == true ? true : null, // rebuilt here: a member left out is lost on every load
            });
        }
    }

    /// <summary>Fills gaps and pulls out-of-range values back into range.</summary>
    public void Normalize()
    {
        if (Version < TabStripVersion || LastTab is not null)
        {
            MigrateLegacyTabs();
        }

        LastTab = null;
        Locations = null;
        SelectedFolderTab = null;
        Version = CurrentVersion;
        MigrateSplitLayout(); // before the open tabs: its leaves are indexes into them as written
        NormalizePaneGroups(NormalizeOpenTabs());
        Window ??= new WindowPlacementSetting();
        if (Window.Width < 200 || double.IsNaN(Window.Width))
        {
            Window.Width = 1280;
        }

        if (Window.Height < 150 || double.IsNaN(Window.Height))
        {
            Window.Height = 800;
        }

        if (Window.Width > 100_000 || double.IsInfinity(Window.Width))
        {
            Window.Width = 1280;
        }

        if (Window.Height > 100_000 || double.IsInfinity(Window.Height))
        {
            Window.Height = 800;
        }

        if (Window.Left is not double left || !double.IsFinite(left) || Window.Top is not double top || !double.IsFinite(top))
        {
            Window.Left = null; // centred on the primary monitor
            Window.Top = null;
        }

        if (Window.Normal is { IsPlausible: false })
        {
            Window.Normal = null;
        }

        SortModes ??= new Dictionary<string, string>();
        if (SortModes.Remove(LegacyTabRegistered, out string? legacy) && !SortModes.ContainsKey(TabFolder))
        {
            SortModes[TabFolder] = legacy; // folders opened from 登録フォルダ keep their sort mode
        }

        foreach (string tab in new[] { TabRecent, TabFrequent, TabFolder })
        {
            SortModes.TryGetValue(tab, out string? mode);
            SortModes[tab] = CardSortModes.ToSetting(CardSortModes.FromSetting(mode));
        }

        FilterModes ??= new Dictionary<string, string>();
        foreach (string tab in new[] { TabRecent, TabFrequent })
        {
            FilterModes.TryGetValue(tab, out string? filter);
            FilterModes[tab] = ItemFilters.ToSetting(ItemFilters.FromSetting(filter));
        }

        SidebarWidth = ClampSidebarWidth(SidebarWidth);

        // Known ids only, each once, in the order of the sections (a typed-in "Quick " still counts).
        var collapsed = (SidebarCollapsedSections ?? []).Select(id => id?.Trim().ToLowerInvariant()).ToHashSet();
        SidebarCollapsedSections = SidebarSections.All.Where(collapsed.Contains).ToList();
        CardSize = ClampCardSize(CardSize);
        CardShape = CardShapes.ToSetting(CardShapes.FromSetting(CardShape));
        DetailsColumns = Layout.DetailsColumns.Normalize(DetailsColumns);
        DetailsWidenedColumn = Layout.DetailsColumns.NormalizeKey(DetailsWidenedColumn);
        DetailsColumnOrder = Layout.DetailsColumns.NormalizeOrder(DetailsColumnOrder);
        DetailsExtraColumns = Layout.DetailsPropertyColumns.NormalizeShown(DetailsExtraColumns);
        Theme = AppThemes.ToSetting(AppThemes.FromSetting(Theme));
        TextScale = ClampTextScale(TextScale);
        CascadeNameLines = ClampCascadeNameLines(CascadeNameLines);
        ShortTabChars = ClampShortTabChars(ShortTabChars);
        PreviewSize = PreviewSizes.ToSetting(PreviewSizes.FromSetting(PreviewSize));
        PreviewFreeWidth = PreviewFreeWidth > 0 ? PreviewSizes.FreeWidth(PreviewFreeWidth) : 0;
        PreviewFreeHeight = PreviewFreeHeight > 0 ? PreviewSizes.FreeHeight(PreviewFreeHeight) : 0;
        ItemMenu = ItemMenuStyles.ToSetting(ItemMenuStyles.FromSetting(ItemMenu));
        MessagePosition = MessagePlacements.ToSetting(MessagePlacements.FromSetting(MessagePosition));
        RecentLimit = Math.Clamp(RecentLimit, 10, 500);
        FrequentLimit = Math.Clamp(FrequentLimit, 10, 200);
        ThumbCacheMb = Math.Clamp(ThumbCacheMb, 0, ThumbCacheMbMax);
        ThumbMemoryMb = Math.Clamp(ThumbMemoryMb, ThumbMemoryMbMin, ThumbMemoryMbMax);
        HiddenTabsMemoryMb = Math.Clamp(HiddenTabsMemoryMb, 0, HiddenTabsMemoryMbMax);
        AutoRefreshSeconds = Math.Clamp(AutoRefreshSeconds, AutoRefreshSecondsMin, AutoRefreshSecondsMax);
        SearchScope = string.Equals(SearchScope?.Trim(), SearchScopeRecursive, StringComparison.OrdinalIgnoreCase) ? SearchScopeRecursive : SearchScopeFolder;
        NormalizeTabViews(); // last: reads the normalized open_tabs, card_shape and sort_modes
    }

    /// <summary>
    /// Gives every open tab its own view mode and sort mode. Entries written before they were kept per tab
    /// take the shared card_shape and the sort mode of their kind (sort_modes).
    /// </summary>
    private void NormalizeTabViews()
    {
        foreach (var tab in OpenTabs!)
        {
            tab.CardShape = CardShapes.ToSetting(CardShapes.FromSetting(string.IsNullOrWhiteSpace(tab.CardShape) ? CardShape : tab.CardShape));
            tab.SortMode = CardSortModes.ToSetting(tab.SortMode is null ? SortModeOf(tab.Kind!) : CardSortModes.FromSetting(tab.SortMode));
            tab.GroupMode = CardGroupModes.ToSetting(CardGroupModes.FromSetting(tab.GroupMode));
            tab.CardSize = ClampCardSize(tab.CardSize ?? CardSize);
            (tab.DetailsColumns, tab.DetailsWidenedColumn) = tab.DetailsColumns is null
                ? (new Dictionary<string, double>(DetailsColumns!), DetailsWidenedColumn) // an older entry: the shared widths
                : (Layout.DetailsColumns.Normalize(tab.DetailsColumns), Layout.DetailsColumns.NormalizeKey(tab.DetailsWidenedColumn));
            tab.Shortened = tab.Shortened == true ? true : null; // false is not written
        }

        LastSortMode ??= SelectedTab >= 0 && SelectedTab < OpenTabs.Count ? OpenTabs[SelectedTab].SortMode : SortModes![TabFolder];
        LastSortMode = CardSortModes.ToSetting(CardSortModes.FromSetting(LastSortMode));
        LastGroupMode = CardGroupModes.ToSetting(CardGroupModes.FromSetting(LastGroupMode));
    }

    public AppSettings Clone()
    {
        var copy = (AppSettings)MemberwiseClone();
        copy.Window = Window is null ? null : new WindowPlacementSetting
        {
            Left = Window.Left,
            Top = Window.Top,
            Width = Window.Width,
            Height = Window.Height,
            Maximized = Window.Maximized,
            Normal = Window.Normal, // a record: never changed in place
        };
        copy.Locations = Locations?.ToDictionary(kv => kv.Key, kv => new LocationSetting { Root = kv.Value.Root, Path = kv.Value.Path });
        // Every member of OpenTabSetting: Current is handed out through this copy.
        copy.OpenTabs = OpenTabs?.Select(t => t.Clone()).ToList();
        copy.SplitLayout = SplitLayout?.Clone();
        copy.PaneGroups = PaneGroups?.Select(g => g?.Clone()!).ToList();
        copy.SidebarCollapsedSections = SidebarCollapsedSections?.ToList();
        copy.DetailsColumns = DetailsColumns is null ? null : new Dictionary<string, double>(DetailsColumns);
        copy.DetailsExtraColumns = DetailsExtraColumns?.ToList();
        copy.DetailsColumnOrder = DetailsColumnOrder?.ToList();
        copy.SortModes = SortModes is null ? null : new Dictionary<string, string>(SortModes);
        copy.FilterModes = FilterModes is null ? null : new Dictionary<string, string>(FilterModes);
        return copy;
    }
}

public sealed class SettingsStore : StoreBase
{
    public const string DefaultFileName = "settings.json";

    private AppSettings _settings = new();

    public SettingsStore(string filePath, IClock clock)
        : base(filePath, clock)
    {
        _settings.Normalize();
    }

    /// <summary>A copy of the current settings.</summary>
    public AppSettings Current
    {
        get
        {
            lock (Gate)
            {
                return _settings.Clone();
            }
        }
    }

    public override void Load()
    {
        var result = JsonFile.Load(FilePath, () => new AppSettings(), null, Clock);
        ApplyLoad(result);
        var loaded = result.Data;
        loaded.Normalize();
        lock (Gate)
        {
            _settings = loaded;
        }
    }

    /// <summary>Applies <paramref name="change"/> to the stored settings and schedules a save.</summary>
    public void Update(Action<AppSettings> change)
    {
        lock (Gate)
        {
            change(_settings);
            _settings.Normalize();
        }

        RequestSave();
    }

    protected override byte[] Serialize() => JsonFile.Serialize(_settings);
}
