using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FolderDeck.Core.Stores;
using FolderDeck.Core.Text;
using FolderDeck.Views;

namespace FolderDeck.ViewModels;

/// <summary>
/// A tab of the tab strip and the one pane (<see cref="PaneViewModel"/>) that holds what it shows:
/// its location, cards, selection, view and history. (The name is from a first design in which a
/// tab held a layout of panes; the split now belongs to the window: <c>MainViewModel.ShownLayout</c>,
/// whose leaves are the panes of the tabs on screen.) What a tab shows on the strip (its title, its
/// kind, its folder) is its pane's. Fixed tabs (最近の履歴 / よく使う項目) and the placeholder are
/// one tab each for the whole session.
/// </summary>
public sealed partial class TabLayoutViewModel : ObservableObject, ICascadeAnchor
{
    public TabLayoutViewModel(PaneViewModel pane)
    {
        ActivePane = pane;
        // The pane lives as long as its tab: nothing to unsubscribe.
        pane.PropertyChanged += OnPanePropertyChanged;
    }

    /// <summary>The tab's pane (one per tab, for the tab's whole life).</summary>
    public PaneViewModel ActivePane { get; }

    public TabKind Kind => ActivePane.Kind;

    public bool IsFolderTab => ActivePane.IsFolderTab;

    /// <summary>The stand-in that is selected while no tab is open (<see cref="TabKind.None"/>).</summary>
    public bool IsPlaceholder => ActivePane.IsPlaceholder;

    /// <summary>Tab strip text: the pane's (<see cref="PaneViewModel.Title"/>).</summary>
    public string Title => ActivePane.Title;

    /// <summary>The pane shows ごみ箱 or a folder inside it (<see cref="PaneViewModel.IsInRecycleBin"/>): the tab strip shows the waste basket. Changes with <see cref="Title"/>.</summary>
    public bool IsRecycleBin => ActivePane.IsInRecycleBin;

    /// <summary>The folder the pane shows (null at a top level).</summary>
    public string? ToolTipText => ActivePane.ToolTipText;

    /// <summary>The tab is the one shown (tab strip highlight); while the window is split, the one in the active pane.</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>The tab is on the tab strip. Set by <c>MainViewModel</c> together with its <c>Tabs</c>.</summary>
    [ObservableProperty]
    private bool _isOpen;

    /// <summary>
    /// While this tab is in a pane group (on screen or not): its pane's colour (0 to
    /// <c>PaneRules.MaxPanes</c> − 1), the same on the tab and on the pane; −1 otherwise. Kept while the
    /// tab stays in its group (set by <c>MainViewModel.UpdatePaneSlots</c>).
    /// </summary>
    [ObservableProperty]
    private int _paneSlot = -1;

    /// <summary>The tab is in the pane group on screen (its content is in a pane now).</summary>
    [ObservableProperty]
    private bool _isOnScreen;

    /// <summary>The tab is the first (<see cref="IsGroupStart"/>) / last (<see cref="IsGroupEnd"/>) of its pane group on the strip (a gap marks the group).</summary>
    [ObservableProperty]
    private bool _isGroupStart;

    [ObservableProperty]
    private bool _isGroupEnd;

    /// <summary>
    /// The bar over its pane group is thick: the pointer is on the bar of any tab of the group, or the
    /// group is being dragged by it (set for every tab of the group together by <c>FolderTabStrip</c>).
    /// </summary>
    [ObservableProperty]
    private bool _isGroupBarHot;

    /// <summary>The tab is in a pane group (on screen or not): it has a pane colour.</summary>
    public bool IsGrouped => PaneSlot >= 0;

    partial void OnPaneSlotChanged(int value) => OnPropertyChanged(nameof(IsGrouped));

    private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PaneViewModel.Title) or nameof(PaneViewModel.ToolTipText))
        {
            OnPropertyChanged(e.PropertyName);
            OnPropertyChanged(nameof(IsRecycleBin)); // the place changed with the title
            OnPropertyChanged(nameof(ShortTitle));
            OnPropertyChanged(nameof(StripTitle));
            OnPropertyChanged(nameof(StripToolTip));
            OnPropertyChanged(nameof(MemberToolTip));
        }
    }

    // ---- 短縮表示 and collapsed pane groups (short_tab_chars) ----

    /// <summary>
    /// 短縮タブに表示する文字数 (<see cref="AppSettings.ShortTabChars"/>) for every tab: set at startup and after
    /// the settings' OK (<c>MainViewModel.ShortTabChars</c>), as <see cref="CardViewModel.OpensOnDoubleClick"/>.
    /// </summary>
    public static int ShortLength { get; set; } = AppSettings.ShortTabCharsDefault;

    /// <summary>短縮表示 (the tab's menu): saved in open_tabs (<c>shortened</c>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTitleShort), nameof(IsTitleHidden), nameof(StripTitle), nameof(StripToolTip))]
    private bool _isShortened;

    /// <summary>
    /// Shortened by 自動タブ短縮 (<c>FolderTabStrip.ApplyAutoShorten</c>) while the tabs do not fit the strip; not
    /// saved. Never on the shown tab, a tab of the group on screen, a tab shortened by hand or a collapsed group.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTitleShort), nameof(IsTitleHidden), nameof(StripTitle), nameof(StripToolTip))]
    private bool _isAutoShortened;

    /// <summary>The strip shows the tab shortened, by hand or by 自動タブ短縮 (narrower, × only while it is shown).</summary>
    public bool IsTitleShort => IsShortened || IsAutoShortened;

    /// <summary>Shortened to no character (<see cref="ShortLength"/> 0): the icon only.</summary>
    public bool IsTitleHidden => IsTitleShort && ShortLength <= 0;

    /// <summary>The first <see cref="ShortLength"/> characters of the title (no 「…」).</summary>
    public string ShortTitle => TabTitles.Abbreviate(Title, ShortLength);

    /// <summary>What the strip shows: the title, or its first <see cref="ShortLength"/> characters.</summary>
    public string StripTitle => IsTitleShort ? ShortTitle : Title;

    /// <summary>The tab's tooltip: its folder's path as before; a shortened tab at a top level (no path) shows its whole name.</summary>
    public string? StripToolTip => ToolTipText ?? (IsTitleShort && ShortTitle != Title ? Title : null);

    /// <summary>One name of a collapsed group (its tooltip): the tab's name and its folder's path.</summary>
    public string MemberToolTip => ToolTipText is { } path ? $"{Title}\n{path}" : Title;

    /// <summary>A collapsed group's item shows its tabs' names (none for <see cref="ShortLength"/> 0: the icon only).</summary>
    public bool ShowsShortNames => ShortLength > 0;

    /// <summary>After <see cref="ShortLength"/> changed: the bindings read the shortened names again.</summary>
    public void RefreshShortTitle()
    {
        OnPropertyChanged(nameof(ShortTitle));
        OnPropertyChanged(nameof(StripTitle));
        OnPropertyChanged(nameof(StripToolTip));
        OnPropertyChanged(nameof(IsTitleHidden));
        OnPropertyChanged(nameof(ShowsShortNames));
    }

    /// <summary>
    /// The first tab of a collapsed pane group on the strip: it stands for the whole group. Set only by
    /// <c>MainViewModel.ArrangeGroupTabs</c> (with <see cref="IsGroupStart"/>).
    /// </summary>
    [ObservableProperty]
    private bool _isCollapsedHead;

    /// <summary>Another tab of a collapsed group: not on the strip (its container is collapsed, no width).</summary>
    [ObservableProperty]
    private bool _isCollapsedHidden;

    /// <summary>Of a collapsed head: the group's tabs in strip order (itself first); empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CollapsedTitle))]
    private IReadOnlyList<TabLayoutViewModel> _collapsedMembers = [];

    /// <summary>The collapsed item's automation name: its tabs' whole names.</summary>
    public string CollapsedTitle => string.Join(TabTitles.GroupSeparator, CollapsedMembers.Select(t => t.Title));

    // ---- cascade anchor: the header of a tab that is not shown (FolderTabStrip → CascadeController) ----

    /// <summary>Set by the cascade while the list under this tab's header is showing (the header stays highlighted, its tooltip off).</summary>
    [ObservableProperty]
    private bool _isHoverHeld;

    string ICascadeAnchor.Path => ActivePane.CurrentFolderPath ?? string.Empty;

    NavLocation? ICascadeAnchor.Target => ActivePane.CurrentFolderPath is null ? null : ActivePane.Location;

    /// <summary>
    /// Nothing to list: a tab on screen (the shown tab, or one in a pane of the split: its content is
    /// there), the top list of 最近の履歴 / よく使う項目, an unknown root, or a tab whose last load
    /// failed (its banner says why; it is read again when shown). A collapsed group's item lists nothing
    /// either (it stands for several tabs).
    /// </summary>
    bool ICascadeAnchor.IsDisabled => IsSelected || IsOnScreen || IsCollapsedHead || IsCollapsedHidden
        || ActivePane.CurrentFolderPath is null || ActivePane.BannerText is not null;

    /// <summary>
    /// Outside the shown tab, as a sidebar row: picked folders open in a folder tab (an open tab of that
    /// folder is selected), and the list outlives the shown tab's content (<see cref="ICascadeAnchor.OutlivesContent"/>).
    /// </summary>
    bool ICascadeAnchor.OpensInNewTab => true;

    bool ICascadeAnchor.YieldsToModifiers => false;

    /// <summary>The strip is at the top: the list goes under the header (files too: a look into the tab).</summary>
    bool ICascadeAnchor.OpensBelow => true;
}
