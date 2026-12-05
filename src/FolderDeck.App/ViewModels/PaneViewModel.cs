using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Layout;
using FolderDeck.Core.Listing;
using FolderDeck.Core.Ordering;
using FolderDeck.Core.Paths;
using FolderDeck.Core.Ranking;
using FolderDeck.Core.Selection;
using FolderDeck.Core.Stores;
using FolderDeck.Core.Text;
using FolderDeck.Services;
using FolderDeck.Shell;
using FolderDeck.Views;

namespace FolderDeck.ViewModels;

public enum LoadOutcome
{
    Ok,
    Cancelled,
    NotFound,
    Error,
}

/// <summary>
/// One pane of a tab (§5.2, §10): its location, its cards, and how to load them (the class was
/// <c>TabViewModel</c> while a tab had exactly one). The tab on the strip is <see cref="TabLayoutViewModel"/>:
/// how its panes are laid out and which one is active. 最近の履歴 and よく使う項目 are fixed tabs
/// with a top level (one pane each for the whole session, on the tab strip only while their tab
/// <see cref="TabLayoutViewModel.IsOpen"/>); the panes of a folder tab (<see cref="TabKind.Folder"/>)
/// always show a folder. The placeholder (<see cref="TabKind.None"/>) is the pane of the tab that is
/// selected while no tab is open: it has no title, no crumb, no cards and no commands.
/// </summary>
public sealed partial class PaneViewModel : ObservableObject
{
    private static readonly TimeSpan RecentCheckTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SlowAfter = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan IdentityTimeout = TimeSpan.FromSeconds(2);

    private readonly AppServices _services;
    private readonly DispatcherTimer _slowTimer = new() { Interval = SlowAfter };
    private CancellationTokenSource? _loadCts;

    /// <summary>
    /// The order before sorting: the manual order at the top level and in a folder tab's folder
    /// with a saved drag order, the default order inside other folders.
    /// </summary>
    private IReadOnlyList<CardViewModel> _baseCards = [];

    /// <summary>The listing the folder's cards were made from (null: no folder listed), compared by the auto refresh.</summary>
    private FolderListing? _shownListing;
    private bool _baseIsTop = true;

    /// <summary>The base order with the sort mode applied, before the filter (<see cref="Cards"/> is what the filter leaves).</summary>
    private IReadOnlyList<CardViewModel> _orderedCards = [];

    /// <summary>The paths of the pending cut of this app (dimmed), or null; the same set on every tab.</summary>
    private IReadOnlySet<string>? _cutPaths;

    /// <summary>
    /// The location whose last load ended well (Ok, no banner); null after a change of location and
    /// while nothing was loaded there yet. Paste goes only into a folder that is really on screen.
    /// </summary>
    private NavLocation? _loadedLocation;

    /// <summary>
    /// The <see cref="FolderIdentity"/> of the folder at <see cref="_identityLocation"/>: taken after
    /// each load that listed it, kept when the location follows a rename (<see cref="MoveTo"/>).
    /// </summary>
    private string? _identity;
    private NavLocation? _identityLocation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTop), nameof(ShowClearHistory), nameof(ShowFilter), nameof(CanGoUp), nameof(Title), nameof(ToolTipText))]
    private NavLocation _location;

    /// <summary>The shown cards: sorted, at the top level filtered (<see cref="Filter"/>), and searched (<see cref="SearchText"/>).</summary>
    [ObservableProperty]
    private IReadOnlyList<CardViewModel> _cards = [];

    [ObservableProperty]
    private bool _isLoading;

    /// <summary>
    /// What the search box (Ctrl+F) holds: only the items whose name has every word of it are shown
    /// (<see cref="NameSearch"/>). Not saved; cleared when the tab goes to another location.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearching), nameof(ShownCountText), nameof(ShownEmptyText))]
    private string _searchText = string.Empty;

    /// <summary>The location changes to the same folder under its new name (<see cref="MoveTo"/>): the search is kept.</summary>
    private bool _keepSearch;

    /// <summary>
    /// The search is being cleared by a move to another location: the old cards are not shown again
    /// unsearched (they would flash before the new location's load replaces them).
    /// </summary>
    private bool _quietSearch;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SlowText))]
    private bool _isSlow;

    /// <summary>What the slow banner says: ネットワーク is slow by nature (discovery); anything else is not answering.</summary>
    public string SlowText => NetworkPaths.IsRoot(CurrentFolderPath)
        ? "ネットワーク上の PC を探しています（30 秒ほどかかることがあります）…"
        : "応答がありません（待機中…）";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownEmptyText))]
    private string? _emptyText;

    [ObservableProperty]
    private string? _bannerText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownCountText))]
    private string _countText = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<BreadcrumbItem> _breadcrumbs = [];

    [ObservableProperty]
    private string? _noticeText;

    /// <summary>「3 個を選択」 while items are selected, else null (toolbar, beside the count).</summary>
    [ObservableProperty]
    private string? _selectionText;

    /// <summary>
    /// This tab's sort mode (top level and every folder opened in it). Kept per tab and saved in its
    /// open_tabs entry; a tab that is opened (not restored) starts with the one of the tab used last.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortModeText))]
    private CardSortMode _sortMode;

    /// <summary>
    /// This tab's grouping (種類 / 日 / 週 / 月 under headings, or none). Kept per tab and saved in its
    /// open_tabs entry like <see cref="SortMode"/>; the shown cards are then a <see cref="GroupedCards"/>.
    /// </summary>
    [ObservableProperty]
    private CardGroupMode _groupMode;

    /// <summary>The keys of the collapsed groups (not saved: a new location opens them all; a refresh keeps them).</summary>
    private readonly HashSet<string> _collapsedGroups = new(StringComparer.Ordinal);

    /// <summary>The group key of every card of the last grouping (collapsed ones included), to open the group of a card.</summary>
    private Dictionary<CardViewModel, string> _groupKeyOf = new(ReferenceEqualityComparer.Instance);

    /// <summary>The type names asked for so far for the 種類 grouping (once per type: a failed name is not asked again).</summary>
    private readonly HashSet<string> _typeNamesAsked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the top level of 最近の履歴 / よく使う項目 shows (all, folders only, files only).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilterText))]
    private ItemFilter _filter;

    /// <summary>
    /// A fixed tab (最近の履歴 / よく使う項目), a folder tab at <paramref name="location"/>, or the
    /// placeholder (<see cref="TabKind.None"/>: no saved sort mode or filter).
    /// </summary>
    public PaneViewModel(AppServices services, TabKind kind, NavLocation? location = null)
    {
        _services = services;
        Kind = kind;
        _location = location ?? NavLocation.Top(kind);
        if (kind != TabKind.None)
        {
            var settings = services.Stores.Settings.Current;
            _sortMode = settings.SortModeOf(TabKinds.ToSetting(kind));
            _filter = kind == TabKind.Folder ? ItemFilter.All : settings.FilterOf(TabKinds.ToSetting(kind));
        }

        _slowTimer.Tick += (_, _) =>
        {
            _slowTimer.Stop();
            if (IsLoading)
            {
                IsSlow = true;
            }
        };
        Selection.Changed += ApplyItemFlags; // also rewrites SelectionText (count and size)
        Selection.CursorChanged += ApplyCursorFlag; // a cursor-only move (Ctrl + arrow) raises no Changed
        UpdateBreadcrumbs();
    }

    /// <summary>
    /// The selected items of the shown list, by path (cards are recreated on every load). Only
    /// enabled cards of <see cref="Cards"/> can be in it: <see cref="Show"/> prunes the rest. Cleared
    /// when the tab moves to another location.
    /// </summary>
    public SelectionModel Selection { get; } = new();

    /// <summary>
    /// The paths of this app's pending cut (dimmed cards), or null. <c>MainViewModel</c> sets the same
    /// set on every tab; the cards follow at once.
    /// </summary>
    public IReadOnlySet<string>? CutPaths
    {
        get => _cutPaths;
        set
        {
            _cutPaths = value;
            ApplyItemFlags();
        }
    }

    /// <summary>The paths of the cards that can be selected, in display order (enabled cards of <see cref="Cards"/>).</summary>
    public IReadOnlyList<string> SelectableKeys() =>
        Cards.Where(c => !c.IsDisabled).Select(c => c.Path).ToList();

    /// <summary>The selected cards in display order.</summary>
    public IReadOnlyList<CardViewModel> SelectedCards() =>
        Selection.Count == 0 ? [] : Cards.Where(c => Selection.Contains(c.Path)).ToList();

    /// <summary>
    /// The folder this tab shows, when it is a real folder (inside a folder tab, or a folder opened
    /// inside 最近の履歴 / よく使う項目); null on the top lists and the placeholder.
    /// </summary>
    public string? FolderTargetPath => IsPlaceholder || Location.IsTop || IsNetworkPlace || IsInRecycleBin ? null : CurrentFolderPath;

    /// <summary>
    /// The pane shows ネットワーク or a computer (<see cref="NetworkPaths.IsVirtual"/>): listed like a
    /// folder, but no folder. <see cref="FolderTargetPath"/> is null there, which turns off at once
    /// what needs a folder: paste, new folder, drops on the list, the search of the subfolders, the
    /// auto refresh, the shown folder's menu and the saved order.
    /// </summary>
    public bool IsNetworkPlace => !Location.IsTop && Location.Rel.Length == 0 && NetworkPaths.IsVirtual(Location.Root);

    /// <summary>
    /// The pane shows ごみ箱 itself (<see cref="RecycleBinPaths.Root"/>): the deleted items of every
    /// drive, each a $R item that opens as a root of its own (as the shares of a computer do).
    /// </summary>
    public bool IsRecycleBinPlace => !Location.IsTop && Location.Rel.Length == 0 && RecycleBinPaths.IsRoot(Location.Root);

    /// <summary>
    /// The pane shows ごみ箱 or a folder inside a deleted folder (<see cref="RecycleBinPaths.IsInBin"/>):
    /// read-only. <see cref="FolderTargetPath"/> is null, as in ネットワーク, so nothing is pasted,
    /// dropped, made or searched for there and the list is not refreshed by itself.
    /// </summary>
    public bool IsInRecycleBin => !Location.IsTop && RecycleBinPaths.IsInBin(CurrentFolderPath);

    /// <summary>What a place is called: ごみ箱, a deleted folder by the name it had, ネットワーク, a computer, a folder.</summary>
    private string PlaceName(string path) =>
        RecycleBinPaths.IsRoot(path) ? RecycleBinPaths.RootName
        : RecycleBinPaths.IsTopItem(path) ? _services.RecycleBin.InfoOf(path)?.Name ?? PathTools.DisplayName(path)
        : NetworkPaths.DisplayName(path);

    /// <summary>
    /// <see cref="FolderTargetPath"/> only while that folder is what is on screen: its last load
    /// ended well and no load is running. Where a paste without a folder item goes (Ctrl+V, the
    /// menu of the blank area). IsStale is deliberately not tested: RecordUse / TogglePin mark the
    /// 最近の履歴 / よく使う項目 tabs stale while one of them shows a folder inside them, and every
    /// path that really changes the shown folder reloads it at once (IsLoading covers that time).
    /// </summary>
    public string? TransferTargetPath =>
        _loadedLocation is { } loaded && loaded == Location && !IsLoading ? FolderTargetPath : null;

    /// <summary>Counts the loads (<see cref="LoadAsync"/>): an auto refresh that started before one drops its result.</summary>
    public int LoadGeneration { get; private set; }

    /// <summary>When the shown folder was last listed (<c>Environment.TickCount64</c>): a load or an auto refresh.</summary>
    public long LastListedAt { get; private set; }

    /// <summary>
    /// The folder the auto refresh checks: the shown folder while it is really on screen
    /// (<see cref="TransferTargetPath"/>: not a top list, not loading, not an error banner) and was
    /// listed. Null otherwise.
    /// </summary>
    public string? AutoRefreshPath => TransferTargetPath is null ? null : _shownListing?.Path;

    /// <summary>
    /// The keyboard moved <see cref="SelectionModel.Cursor"/> since the last mouse press: its frame is
    /// drawn (<c>IsCursor</c>). Set by <c>MainViewModel</c>; a press hides the frame (as Explorer's
    /// focus rectangle, which a mouse user does not see) while the cursor itself stays, so a
    /// following Shift + arrow still spans from the clicked item.
    /// </summary>
    public bool ShowsCursor
    {
        get => _showsCursor;
        set
        {
            if (_showsCursor != value)
            {
                _showsCursor = value;
                ApplyCursorFlag();
            }
        }
    }

    private bool _showsCursor;

    /// <summary>
    /// Mirrors the selection, the cursor and the cut onto the shown cards (<c>IsSelected</c> /
    /// <c>IsCursor</c> / <c>IsCut</c>) and rewrites <see cref="SelectionText"/>. The selected files'
    /// total size is summed in the same pass over <see cref="Cards"/> (one set lookup per card, no
    /// I/O), so it also follows a reload or an auto refresh that brings new cards with new sizes:
    /// <see cref="Show"/> calls this even when its prune changes nothing.
    /// </summary>
    private void ApplyItemFlags()
    {
        var cut = _cutPaths;
        int sizedFiles = 0;
        long bytes = 0;
        bool hasFolders = false;
        foreach (var card in Cards)
        {
            bool selected = Selection.Contains(card.Path);
            card.IsSelected = selected;
            card.IsCut = cut is not null && cut.Contains(card.Path);
            if (selected && !card.IsFile)
            {
                hasFolders = true;
            }
            else if (selected && card.Length is { } length)
            {
                // A file whose size is not known (Length null until a top-list card has loaded) is left out.
                sizedFiles++;
                bytes += length;
            }
        }

        SelectionText = Selection.Count > 0 ? SelectionSummary.Format(Selection.Count, sizedFiles, bytes, hasFolders) : null;
        ApplyCursorFlag();
    }

    private void ApplyCursorFlag()
    {
        string? cursor = _showsCursor ? Selection.Cursor : null;
        foreach (var card in Cards)
        {
            card.IsCursor = cursor is not null && PathTools.Comparer.Equals(card.Path, cursor); // as the selection compares keys
        }
    }

    public TabKind Kind { get; }

    public bool IsFolderTab => Kind == TabKind.Folder;

    /// <summary>The stand-in that is selected while no tab is open (<see cref="TabKind.None"/>).</summary>
    public bool IsPlaceholder => Kind == TabKind.None;

    /// <summary>A fixed tab: 最近の履歴 or よく使う項目 (a top level, a filter, a manual order of the top level).</summary>
    private bool IsFixedTab => Kind is TabKind.Recent or TabKind.Frequent;

    /// <summary>
    /// Tab strip text: the fixed tab's name, or the name of the folder a folder pane shows (the tab
    /// shows its active pane's, <see cref="TabLayoutViewModel.Title"/>).
    /// </summary>
    public string Title => IsFolderTab
        ? (CurrentFolderPath is { } path ? PlaceName(path) : "（不明）")
        : TabKinds.Title(Kind);

    /// <summary>The folder a pane shows, whatever its kind (null at a top level: the title says it all).</summary>
    public string? ToolTipText => CurrentFolderPath;

    public bool IsTop => Location.IsTop;

    public bool ShowClearHistory => Kind == TabKind.Recent && IsTop;

    /// <summary>The filter is offered where it applies: the top level of 最近の履歴 / よく使う項目.</summary>
    public bool ShowFilter => IsFixedTab && IsTop;

    /// <summary>The top level of 最近の履歴 / よく使う項目 (its dates are when the items were used).</summary>
    public bool IsTopList => IsFixedTab && IsTop;

    public string FilterText => FilterLabels.Short(Filter);

    public string SortModeText => SortModeLabels.Short(SortMode);

    /// <summary>
    /// How this tab shows its items (cards of a shape, or the details list); kept per tab and saved in its
    /// open_tabs entry. <see cref="MainViewModel.CardShape"/> mirrors the shown tab's.
    /// </summary>
    /// <remarks>Observable: each pane's view (<c>PaneView</c>) shows the cards or the details list by it.</remarks>
    [ObservableProperty]
    private CardShape _cardShape = CardShape.Portrait;

    /// <summary>
    /// This tab's card size (Ctrl + wheel, the toolbar's slider); kept per tab and saved in its open_tabs
    /// entry. <see cref="MainViewModel.CardSize"/> mirrors the shown tab's.
    /// </summary>
    /// <remarks>Observable: each pane's card grid (<c>PaneView</c>) is sized by it, so split panes keep their own.</remarks>
    [ObservableProperty]
    private int _cardSize = AppSettings.CardSizeDefault;

    /// <summary>
    /// The view a tab starts with (saved, or inherited from the tab used last). Only for a tab without cards
    /// (new, restored, or a fixed tab reset by <see cref="ResetToTop"/> when closed), so nothing needs re-ordering.
    /// </summary>
    public void SetViewState(CardShape shape, CardSortMode sort, CardGroupMode group, int cardSize, DetailsWidths details)
    {
        CardShape = shape;
        SortMode = sort;
        GroupMode = group;
        CardSize = AppSettings.ClampCardSize(cardSize);
        DetailsColumns = details.Columns;
        DetailsWidenedColumn = details.Widened;
    }

    /// <summary>
    /// This tab's widths of the details list's columns (<c>details_columns</c> of its open_tabs entry: always the
    /// known keys). Replaced, never changed in place (<see cref="MainViewModel.SetDetailsColumnWidth"/>): the
    /// other tabs and panes keep theirs.
    /// </summary>
    /// <remarks>Observable: each pane's details list (<c>PaneView</c>) is laid out by it.</remarks>
    [ObservableProperty]
    private IReadOnlyDictionary<string, double> _detailsColumns = Core.Layout.DetailsColumns.Defaults;

    /// <summary>
    /// This tab's column widened last (a <c>DetailsColumns</c> key, or null): it keeps its width in a narrow
    /// list, the columns right of it give way.
    /// </summary>
    [ObservableProperty]
    private string? _detailsWidenedColumn;

    /// <summary>The details list's widths of a tab and the column it widened last: copied as one, from tab to tab.</summary>
    public DetailsWidths Details => new(DetailsColumns, DetailsWidenedColumn);

    /// <summary>
    /// 「1つ上へ」: inside a folder of a fixed tab (its root goes back to the list), anywhere in a folder
    /// tab but at the root of a drive or share (above its root folder, the parent becomes the root).
    /// </summary>
    public bool CanGoUp => IsFolderTab
        ? Location.Rel.Length > 0 || PathTools.ParentOf(Location.Root).Length > 0 || NetworkPaths.ParentOf(Location.Root) is not null
        : IsFixedTab && !IsTop;

    /// <summary>Text of the button on the error banner (a folder tab has no list to go back to).</summary>
    public string BackText => IsFolderTab ? "タブを閉じる" : IsFixedTab ? TabKinds.Title(Kind) + "の一覧に戻る" : string.Empty;

    /// <summary>
    /// Cards can be dragged to a new position: the top level of a fixed tab, or the folder a folder
    /// tab shows (<see cref="OrderFolder"/>, not while its subfolders are searched); never while loading.
    /// </summary>
    public bool CanReorder => !IsLoading && GroupMode == CardGroupMode.None && (IsFixedTab
        ? IsTop && _baseIsTop
        : OrderFolder is not null && _deepRoot is null && _deepCards.Count == 0 && _contentRoot is null && _contentCards.Count == 0 && _dupRoot is null);

    /// <summary>
    /// The folder whose drag order (card_order.json) this pane shows and saves: a folder tab's
    /// listed folder while it is the tab's location (the guard of <see cref="DeepSearchRoot"/>); null
    /// for the fixed tabs (also the folders opened inside them), while nothing is listed, and while a
    /// new location has not been listed yet.
    /// </summary>
    public string? OrderFolder => IsFolderTab ? DeepSearchRoot : null;

    /// <summary>The tab's data changed while hidden: reload when shown.</summary>
    public bool IsStale { get; set; } = true;

    /// <summary>Back / forward history of this tab (§8.3), newest last.</summary>
    public List<NavEntry> BackStack { get; } = [];

    public List<NavEntry> ForwardStack { get; } = [];

    /// <summary>Scroll position when the tab was left for another one (a folder tab comes back to it).</summary>
    public double SavedScrollOffset { get; set; }

    /// <summary>
    /// Forgets every remembered scroll position (the saved one and those of the back / forward
    /// history): they are offsets of the view that showed the items, and mean nothing in another
    /// view (cards ↔ details list).
    /// </summary>
    public void ResetScrollOffsets()
    {
        SavedScrollOffset = 0;
        foreach (var stack in new[] { BackStack, ForwardStack })
        {
            for (int i = 0; i < stack.Count; i++)
            {
                stack[i] = stack[i] with { ScrollOffset = 0 };
            }
        }
    }

    /// <summary>Absolute path of the current location, or null at the top level.</summary>
    public string? CurrentFolderPath => ResolvePath(Location);

    /// <summary>The identity of the folder at <paramref name="location"/> when it is known (see <see cref="FolderIdentity"/>), else null.</summary>
    public string? IdentityOf(NavLocation location) => _identityLocation == location ? _identity : null;

    /// <summary>The identity of the shown folder, when it is known.</summary>
    public string? Identity => IdentityOf(Location);

    /// <summary>Gives the folder at <paramref name="location"/> its identity (a restored tab, a 登録フォルダ opened in a new tab).</summary>
    public void SetIdentity(NavLocation location, string? identity)
    {
        _identityLocation = identity is null ? null : location;
        _identity = identity;
    }

    /// <summary>
    /// The shown folder (or one of its ancestors) was renamed or moved: the tab goes to where it is
    /// now, still the same folder, so it keeps its identity. The caller reloads it or marks it stale.
    /// </summary>
    public void MoveTo(NavLocation location)
    {
        string? identity = Identity;
        _keepSearch = true; // still the same folder: its search stays
        try
        {
            Location = location;
        }
        finally
        {
            _keepSearch = false;
        }

        if (identity is not null)
        {
            SetIdentity(location, identity);
        }
    }

    public string? ResolveRootPath(string root) => root.Length == 0 ? null : root;

    public string? ResolvePath(NavLocation location)
    {
        string? root = ResolveRootPath(location.Root);
        if (root is null)
        {
            return null;
        }

        return PathTools.IsSafeRel(location.Rel) ? PathTools.Combine(root, location.Rel) : null;
    }

    public void CancelLoad()
    {
        _loadCts?.Cancel();
        CancelDeepSearch(); // a closed tab keeps its Location: nothing else would stop the search of its subfolders
        CancelContentSearch();
        CancelDuplicateSearch();
    }

    /// <summary>
    /// A fixed tab was closed: it goes back to its top level and forgets its history, cards and
    /// scroll position, so opening it again starts fresh (the instance lives on for the session).
    /// The caller cancels a running load first.
    /// </summary>
    public void ResetToTop()
    {
        Location = NavLocation.Top(Kind);
        BackStack.Clear();
        ForwardStack.Clear();
        ClearCards();
        _baseIsTop = true;
        EmptyText = null;
        BannerText = null;
        NoticeText = null;
        CountText = string.Empty;
        SavedScrollOffset = 0;
        IsStale = true;
    }

    public async Task<LoadOutcome> LoadAsync()
    {
        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;
        LoadGeneration++;
        _shownListing = null;

        IsLoading = true;
        IsSlow = false;
        BannerText = null;
        _slowTimer.Stop();
        _slowTimer.Start();
        UpdateBreadcrumbs();
        IsStale = false;
        try
        {
            var location = Location;
            LoadOutcome outcome = location.IsTop ? await LoadTopAsync(ct) : await LoadFolderAsync(ct);
            if (ReferenceEquals(_loadCts, cts))
            {
                // A paste target only once its folder is really listed (not an error banner, not an older load).
                _loadedLocation = outcome == LoadOutcome.Ok && BannerText is null && location == Location ? location : null;
            }

            return outcome;
        }
        catch (OperationCanceledException)
        {
            return LoadOutcome.Cancelled;
        }
        catch (Exception ex)
        {
            AppLog.Error($"Loading {Kind} {Location} failed", ex);
            ClearCards();
            BannerText = "読み込めません：" + ex.Message;
            return LoadOutcome.Error;
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsLoading = false;
                IsSlow = false;
                _slowTimer.Stop();
            }
        }
    }

    // ---- folder -----------------------------------------------------------------------------

    private async Task<LoadOutcome> LoadFolderAsync(CancellationToken ct)
    {
        NoticeText = null;
        string? path = ResolvePath(Location);
        if (path is null)
        {
            ClearCards();
            EmptyText = null;
            CountText = string.Empty;
            BannerText = "フォルダが見つかりません：" + (ResolveRootPath(Location.Root) ?? Location.Root);
            return LoadOutcome.NotFound;
        }

        var listing = await _services.Listings.GetAsync(path, ct);
        ct.ThrowIfCancellationRequested();
        if (!listing.IsOk)
        {
            ClearCards();
            EmptyText = null;
            CountText = string.Empty;
            string shownPath = NetworkPaths.IsRoot(path) ? NetworkPaths.RootName : path;
            BannerText = listing.Status == ListingStatus.NotFound
                ? (NetworkPaths.IsServer(path) ? "PC が見つかりません：" : "フォルダが見つかりません：") + shownPath
                : listing.StatusMessage + "：" + shownPath;
            return listing.Status == ListingStatus.NotFound ? LoadOutcome.NotFound : LoadOutcome.Error;
        }

        var pins = PinSet();
        var cards = new List<CardViewModel>(listing.Entries.Count);
        foreach (var e in listing.Entries)
        {
            cards.Add(NewEntryCard(e, pins));
        }

        ShowCards(WithSavedOrder(cards, listing.Path), isTop: false); // _shownListing is set below: the path is passed
        ReadLinks(cards);
        ApplyFolderSummary(listing, cards.Count);
        _shownListing = listing;
        LastListedAt = Environment.TickCount64;
        if (!IsNetworkPlace && !IsInRecycleBin)
        {
            _ = CaptureIdentityAsync(Location, path);
        }

        if (_dupRoot is not null)
        {
            _ = Dispatcher.CurrentDispatcher.BeginInvoke(RefreshDuplicates); // once the load is over (DeepSearchRoot)
        }

        if (IsSearching)
        {
            _ = Dispatcher.CurrentDispatcher.BeginInvoke(() =>
            {
                UpdateDeepSearch(restart: true); // once the load is over (TransferTargetPath)
                UpdateContentSearch(restart: true);
            });
        }

        return LoadOutcome.Ok;
    }

    /// <summary>
    /// Takes the identity of the folder just listed (off the UI thread, 2 s at most), for following it
    /// if it is renamed or moved later. Kept only while the tab is still there; a failure keeps none.
    /// </summary>
    private async Task CaptureIdentityAsync(NavLocation location, string path)
    {
        try
        {
            string? identity = await Task.Run(() => FolderIdentity.Capture(path)).WaitAsync(IdentityTimeout);
            if (Location == location)
            {
                SetIdentity(location, identity);
            }
        }
        catch (TimeoutException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Identity of {path} could not be read", ex);
        }
    }

    /// <summary>The card of one entry of the shown folder.</summary>
    /// <summary>
    /// Reads the targets of the shortcuts (.lnk) just listed, at most 256, off the UI thread: a
    /// details row is never realized, so without this a link to a folder would not open its list
    /// (resting, Space, →) until hovered once; cards get there sooner than their realize.
    /// </summary>
    private static void ReadLinks(List<CardViewModel> cards)
    {
        const int MaxLinks = 256;
        int count = 0;
        foreach (var card in cards)
        {
            if (card.NeedsLinkRead && ++count <= MaxLinks)
            {
                _ = card.EnsureLinkAsync();
            }
        }
    }

    private CardViewModel NewEntryCard(in FsEntry e, PathSet pins)
    {
        // The target only for a folder; the name as listed (the same string the shown listing holds).
        // In ネットワーク and on a computer the entries are computers and shares, not subfolders: each
        // opens as a root of its own, and is never cut, deleted, renamed or recorded (a drive's context).
        // In ごみ箱 a deleted folder opens as a root too (its $R path: a name of the bin, not a subfolder).
        bool network = IsNetworkPlace;
        var target = !e.IsDirectory ? null
            : network || IsRecycleBinPlace ? new NavLocation(Location.Tab, e.FullPath, string.Empty)
            : Location with { Rel = PathTools.JoinRel(Location.Rel, e.Name) };
        var card = new CardViewModel(_services, e.FullPath, e.IsDirectory ? CardKind.Folder : CardKind.File, target, network ? ItemContext.Drive : ItemContext.InnerCard, e.Name)
        {
            OwnerTab = Kind,
            IsPinned = pins.Contains(e.FullPath),
        };
        card.ModifiedUtc = e.LastWriteTimeUtc;
        if (!e.IsDirectory)
        {
            card.Length = e.Length;
        }

        return card;
    }

    private void ApplyFolderSummary(FolderListing listing, int cardCount)
    {
        CountText = $"フォルダ {listing.FolderCount:N0} / ファイル {listing.FileCount:N0}";
        EmptyText = cardCount == 0
            ? IsNetworkPlace ? "共有フォルダはありません（C$ などの隠し共有は表示しません）。"
            : IsRecycleBinPlace ? "ごみ箱は空です。"
            : "このフォルダは空です。"
            : null;
    }

    /// <summary>
    /// The auto refresh listed the shown folder again (UI thread). Unchanged entries keep their
    /// cards (thumbnails, counts and covers stay), new and changed ones get new cards, and the
    /// list goes through the tab's sort mode and filter as a load does; the selection keeps what
    /// is still there. Nothing else changes: no loading state, no banner, no breadcrumb. A
    /// subfolder whose own write time changed is listed again for its counts and cover. Returns
    /// true when <see cref="Cards"/> was replaced (the caller restores the scroll position).
    /// </summary>
    public bool ApplyPolledListing(FolderListing fresh, long listedAt)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        if (IsLoading || _shownListing is not { } shown || !fresh.IsOk || !PathTools.Comparer.Equals(fresh.Path, shown.Path))
        {
            return false;
        }

        var delta = ListingChanges.Compare(shown.Entries, fresh.Entries);
        LastListedAt = listedAt;
        if (delta.IsEmpty)
        {
            // The shown listing stays: the cards hold its strings, and the fresh copy differs at
            // most in attributes, which neither the next compare nor the path readers look at.
            return false;
        }

        _shownListing = fresh;

        foreach (string folder in delta.ChangedFolders)
        {
            _services.Listings.Invalidate(folder);
            _services.Covers.Remove(folder);
        }

        var old = new Dictionary<string, CardViewModel>(_baseCards.Count, StringComparer.Ordinal);
        foreach (var card in _baseCards)
        {
            old.TryAdd(card.Path, card);
        }

        var pins = PinSet();
        var cards = new List<CardViewModel>(fresh.Entries.Count);
        foreach (var e in fresh.Entries)
        {
            if (delta.Reusable.Contains(e.FullPath) && old.TryGetValue(e.FullPath, out var kept))
            {
                kept.IsPinned = pins.Contains(kept.Path);
                cards.Add(kept);
            }
            else
            {
                cards.Add(NewEntryCard(e, pins));
            }
        }

        ShowCards(WithSavedOrder(cards, fresh.Path), isTop: false);
        ApplyFolderSummary(fresh, cards.Count);
        RefreshDuplicates(); // a file of a group may be gone (the shown ones stay until the new result)
        return true;
    }

    /// <summary>
    /// A folder tab's listed cards in the folder's saved drag order (an entry that is not saved goes
    /// right after the one before it in the default order: <see cref="ManualOrder.Apply"/>). The
    /// fixed tabs' folders keep the default order.
    /// </summary>
    private IReadOnlyList<CardViewModel> WithSavedOrder(List<CardViewModel> cards, string folder) =>
        IsFolderTab && _services.Stores.CardOrders.GetFolder(folder) is { Count: > 0 } saved
            ? ManualOrder.Apply(cards, saved, c => c.Name)
            : cards;

    /// <summary>
    /// The saved drag order of the shown folder (<see cref="OrderFolder"/>) changed in another tab:
    /// the base order is rebuilt from the listing's default order and that saved order (the same
    /// cards), so a later drag or pin here does not save this tab's older order over it. Returns
    /// true when <see cref="Cards"/> was replaced (the caller restores the scroll position).
    /// </summary>
    public bool ApplySavedOrder()
    {
        if (IsLoading || OrderFolder is null || _shownListing is not { } shown)
        {
            return false;
        }

        var rank = new Dictionary<string, int>(shown.Entries.Count, StringComparer.Ordinal);
        for (int i = 0; i < shown.Entries.Count; i++)
        {
            rank.TryAdd(shown.Entries[i].FullPath, i);
        }

        var byDefault = _baseCards.OrderBy(c => rank.TryGetValue(c.Path, out int i) ? i : int.MaxValue).ToList();
        var before = Cards;
        SetBaseOrder(WithSavedOrder(byDefault, shown.Path));
        return !ReferenceEquals(before, Cards);
    }

    // ---- top level --------------------------------------------------------------------------

    private Task<LoadOutcome> LoadTopAsync(CancellationToken ct) => Kind switch
    {
        TabKind.Recent => LoadRecentAsync(ct),
        TabKind.Frequent => LoadFrequentAsync(ct),
        TabKind.None => LoadPlaceholderAsync(),
        _ => LoadNothingAsync(),
    };

    /// <summary>The placeholder has nothing to list and nothing to say: no cards, no texts, no error.</summary>
    private Task<LoadOutcome> LoadPlaceholderAsync()
    {
        NoticeText = null;
        ClearCards();
        return Task.FromResult(LoadOutcome.Ok);
    }

    /// <summary>A folder tab without a folder (never created that way): an error banner, not a crash.</summary>
    private Task<LoadOutcome> LoadNothingAsync()
    {
        NoticeText = null;
        ClearCards();
        EmptyText = null;
        CountText = string.Empty;
        BannerText = "フォルダが見つかりません。";
        return Task.FromResult(LoadOutcome.NotFound);
    }

    private async Task<LoadOutcome> LoadRecentAsync(CancellationToken ct)
    {
        var settings = _services.Stores.Settings.Current;
        IReadOnlyList<WindowsRecentItem> windowsItems = [];
        bool tracking = true;
        if (settings.IncludeWindowsRecent)
        {
            tracking = WindowsRecent.IsTrackingEnabled();
            try
            {
                windowsItems = await _services.Shell.RunAsync(() => WindowsRecent.Read(ct), ct, TimeSpan.FromSeconds(20));
            }
            catch (TimeoutException ex)
            {
                AppLog.Warn("Reading Windows recent items timed out", ex);
            }
        }

        var history = _services.Stores.History.Items;
        var excluded = _services.Stores.Excluded.Items;
        var candidates = await Task.Run(() => RecentMerger.Merge(windowsItems, history, excluded, settings.RecentClearedAt), ct);
        var kept = await Existence.FilterProbedAsync(
            candidates,
            c => c.Path,
            settings.RecentLimit,
            (p, t) => Existence.ProbeAsync(_services.FileSystem, p, RecentCheckTimeout, t),
            ct);
        ct.ThrowIfCancellationRequested();

        var now = _services.Clock.UtcNow;
        var pins = PinSet();
        var cards = kept.Select(k => MakeTopCard(k.Item.Path, KindOf(k.Probe.State, k.Item.Kind), k.Item.LastUsed, pins.Contains(k.Item.Path), k.Probe,
            sub: $"{Formatting.RelativeTime(k.Item.LastUsed, now)} · {PathTools.ParentOf(k.Item.Path)}")).ToList();

        ShowCards(ManualOrder.Apply(cards, _services.Stores.CardOrders.Get(CardOrderList.Recent), c => c.Path), isTop: true);
        NoticeText = settings.IncludeWindowsRecent && !tracking
            ? "Windows の設定で最近使った項目の記録が無効になっているため、このアプリで開いた項目だけを表示しています。"
            : null;
        return LoadOutcome.Ok;
    }

    private async Task<LoadOutcome> LoadFrequentAsync(CancellationToken ct)
    {
        NoticeText = null;
        var settings = _services.Stores.Settings.Current;
        var now = _services.Clock.UtcNow;
        var ranking = FrequentRanker.Rank(_services.Stores.History.Items, _services.Stores.Pins.Pins, now);

        Task<ExistProbe> Check(string p, CancellationToken t) => Existence.ProbeAsync(_services.FileSystem, p, RecentCheckTimeout, t);
        var pinned = await Existence.FilterProbedAsync(ranking.Pinned, e => e.Path, int.MaxValue, Check, ct);
        var ranked = await Existence.FilterProbedAsync(ranking.Ranked, e => e.Path, settings.FrequentLimit, Check, ct);
        ct.ThrowIfCancellationRequested();

        var cards = new List<CardViewModel>(pinned.Count + ranked.Count);
        foreach (var (entry, probe) in pinned.Concat(ranked))
        {
            cards.Add(MakeTopCard(entry.Path, KindOf(probe.State, entry.Kind), entry.LastUsed, entry.IsPinned, probe, sub: PathTools.ParentOf(entry.Path)));
        }

        ShowCards(ManualOrder.Apply(cards, _services.Stores.CardOrders.Get(CardOrderList.Frequent), c => c.Path), isTop: true);
        return LoadOutcome.Ok;
    }

    /// <summary>
    /// A card of a top level. The probe that found the item also gives what the sort modes and the
    /// details list show (modified time; the size of a file), so they need no second look at the disk.
    /// </summary>
    private CardViewModel MakeTopCard(string path, CardKind kind, DateTimeOffset? lastUsed, bool pinned, ExistProbe probe, string sub)
    {
        string normalized = PathTools.NormalizeOrSelf(path);
        return new CardViewModel(_services, normalized, kind, kind == CardKind.Folder ? new NavLocation(Kind, normalized, string.Empty) : null, ItemContext.TopCard)
        {
            OwnerTab = Kind,
            SubText = sub,
            LastUsed = lastUsed,
            IsPinned = pinned,
            ModifiedUtc = probe.LastWriteTimeUtc ?? default,
            Length = kind == CardKind.File ? probe.Length : null,
        };
    }

    private static CardKind KindOf(ExistState state, ItemKind? known) => state switch
    {
        ExistState.Folder => CardKind.Folder,
        ExistState.File => CardKind.File,
        _ => known == ItemKind.Folder ? CardKind.Folder : CardKind.File,
    };

    // ---- order: manual order, sort mode, pinned cards fixed ---------------------------------

    /// <summary>Re-applies the sort mode and the filter to the cards (same card instances, no disk access).</summary>
    public void ApplyOrder()
    {
        if (IsLoading)
        {
            return; // the running load applies the current mode when it finishes
        }

        ShowInPlace(Ordered(_baseCards));
    }

    /// <summary>The order before sorting (the manual order at the top level and in a folder tab's ordered folder, else the default order).</summary>
    public IReadOnlyList<CardViewModel> BaseCards => _baseCards;

    /// <summary>
    /// Every card in sorted order, including the ones the filter hides. Pinned cards sit at the same
    /// index here and in <see cref="BaseCards"/>.
    /// </summary>
    public IReadOnlyList<CardViewModel> OrderedCards => _orderedCards;

    /// <summary>The filter hides this card right now (top level of 最近の履歴 / よく使う項目 only).</summary>
    public bool IsShown(CardViewModel card) =>
        (!FilterApplies || ItemFilters.Matches(Filter, card.IsFolderLike))
        && (!IsSearching || NameSearch.Matches(card.Name, NameSearch.Terms(SearchText)));

    /// <summary>The search box holds a word: the list shows only the matching items.</summary>
    public bool IsSearching => NameSearch.Terms(SearchText).Length > 0;

    /// <summary>The count beside the address bar: while searching, the matches of all items.</summary>
    public string ShownCountText => _dupRoot is not null ? DuplicateCountText()
        : !IsSearching ? CountText
        : _deepRoot is null && _contentRoot is null ? $"一致 {Cards.Count:N0} / {_orderedCards.Count:N0}"
        : $"一致 {Cards.Count:N0}（{string.Join("・", SearchNotes())}）";

    /// <summary>What the count tells of the running searches of the subfolders and of the contents.</summary>
    private IEnumerable<string> SearchNotes()
    {
        if (_deepRoot is not null)
        {
            yield return "サブフォルダを含む" + (IsDeepSearching ? "・検索中…" : _deepEnd == DeepSearchEnd.Limit ? $"・上限 {DeepSearch.MaxResults:N0} 件" : string.Empty);
        }

        if (_contentRoot is not null)
        {
            yield return IsContentSearching
                ? (_contentCts is null ? "本文を検索します…" : $"本文を検索中… {_contentProgress.Checked:N0} / {_contentProgress.Candidates:N0}")
                : _contentEnd == DeepSearchEnd.Limit ? $"本文・上限 {DeepSearch.MaxResults:N0} 件" : "本文を含む";
        }
    }

    /// <summary>The text over an empty list: while searching with no match, that nothing matched.</summary>
    public string? ShownEmptyText =>
        _dupRoot is not null && Cards.Count == 0 ? (IsDupSearching ? "重複するファイルを探しています…" : "重複するファイルはありません。")
        : IsSearching && Cards.Count == 0 && IsDeepSearching ? "サブフォルダを検索しています…"
        : IsSearching && Cards.Count == 0 && IsContentSearching ? "本文を検索しています…"
        : IsSearching && Cards.Count == 0 && (_orderedCards.Count > 0 || _deepRoot is not null || _contentRoot is not null) ? $"「{SearchText.Trim()}」に一致する項目はありません。"
        : EmptyText;

    // ---- the search of the subfolders (setting search_scope = recursive) ----------------------

    /// <summary>The matches below the shown folder's children, sorted by their folder, then name (after the folder's own matches in <see cref="Cards"/>).</summary>
    private IReadOnlyList<CardViewModel> _deepCards = [];

    /// <summary>The running (or finished) search of the subfolders: its folder, words and cancellation; null when none.</summary>
    private string? _deepRoot;
    private string? _deepQuery;
    private CancellationTokenSource? _deepCts;
    private DeepSearchEnd? _deepEnd;

    /// <summary>The subfolders are still being searched (the count says so).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownCountText), nameof(ShownEmptyText))]
    private bool _isDeepSearching;

    /// <summary>The folder the search of the subfolders starts from: the listed folder while it is on screen.</summary>
    private string? DeepSearchRoot =>
        !IsPlaceholder && !_baseIsTop && _shownListing is { } shown && PathTools.PathEquals(shown.Path, FolderTargetPath) ? shown.Path : null;

    /// <summary>
    /// Starts, keeps or stops the search of the subfolders for what the search box holds: it runs
    /// while the box has words, the setting says <c>recursive</c> and a folder is on screen.
    /// <paramref name="restart"/>: the folder was listed again (a file operation, F5): the old matches may be gone.
    /// </summary>
    public void UpdateDeepSearch(bool restart = false)
    {
        string? root = DeepSearchRoot;
        string query = SearchText.Trim();
        bool wanted = root is not null && IsSearching && _services.Stores.Settings.Current.SearchesRecursively;
        if (wanted && !restart && _deepCts is not null && PathTools.PathEquals(root, _deepRoot) && query == _deepQuery)
        {
            return; // the same search runs or ran already
        }

        bool hadCards = _deepCards.Count > 0 || _deepRoot is not null;
        CancelDeepSearch();
        if (wanted)
        {
            var cts = new CancellationTokenSource();
            _deepCts = cts;
            _deepRoot = root;
            _deepQuery = query;
            IsDeepSearching = true;
            _ = RunDeepSearchAsync(root!, query, cts);
        }

        if (hadCards || wanted)
        {
            Show(_orderedCards);
        }
    }

    private void CancelDeepSearch()
    {
        _deepCts?.Cancel();
        _deepCts = null;
        _deepRoot = null;
        _deepQuery = null;
        _deepEnd = null;
        _deepCards = [];
        IsDeepSearching = false;
    }

    private async Task RunDeepSearchAsync(string root, string query, CancellationTokenSource cts)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var filter = _services.Listings.Filter;
        var fs = _services.FileSystem;
        var pins = PinSet();
        var location = Location;
        long started = Environment.TickCount64;
        try
        {
            var end = await Task.Run(() => DeepSearch.RunAsync(
                fs, root, query, filter, WindowsSearchIndex.Find,
                batch => dispatcher.BeginInvoke(() => AddDeepCards(cts, location, root, batch, pins)),
                cts.Token));
            if (ReferenceEquals(cts, _deepCts))
            {
                _deepEnd = end;
                IsDeepSearching = false;
                AppLog.Info($"Deep search: {_deepCards.Count} matches below the children of {root} in {Environment.TickCount64 - started} ms ({end})");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Deep search of {root} failed", ex);
            if (ReferenceEquals(cts, _deepCts))
            {
                IsDeepSearching = false;
            }
        }
    }

    /// <summary>A batch of matches of the running search (UI thread); dropped when another search took its place.</summary>
    private void AddDeepCards(CancellationTokenSource cts, NavLocation location, string root, IReadOnlyList<FsEntry> batch, PathSet pins)
    {
        if (!ReferenceEquals(cts, _deepCts) || Location != location)
        {
            return;
        }

        var added = new List<CardViewModel>(batch.Count);
        foreach (var e in batch)
        {
            added.Add(NewSearchCard(e, root, location, pins, Path.GetDirectoryName(Path.GetRelativePath(root, e.FullPath)))); // the folder it is in, below the shown one
        }

        // Only the batch is sorted; the matches so far are sorted already and the two are merged (a
        // stable sort of the whole list would give the same order: on a tie the earlier match first).
        _deepCards = MergeDeep(_deepCards, SortedBatch(added));
        ShowSearchBatch();
    }

    /// <summary>A card of a match found by a search of the subfolders or of the contents.</summary>
    private CardViewModel NewSearchCard(in FsEntry e, string root, NavLocation location, PathSet pins, string? subText)
    {
        string rel = Path.GetRelativePath(root, e.FullPath);
        var card = new CardViewModel(_services, e.FullPath, e.IsDirectory ? CardKind.Folder : CardKind.File,
            e.IsDirectory ? location with { Rel = PathTools.JoinRel(location.Rel, rel) } : null, ItemContext.InnerCard, e.Name)
        {
            OwnerTab = Kind,
            IsPinned = pins.Contains(e.FullPath),
            SubText = subText,
        };
        card.ModifiedUtc = e.LastWriteTimeUtc;
        if (!e.IsDirectory)
        {
            card.Length = e.Length;
        }

        return card;
    }

    private static List<CardViewModel> SortedBatch(List<CardViewModel> added) => added
        .OrderBy(c => c.SubText ?? string.Empty, NaturalComparer.Instance)
        .ThenBy(c => c.Name, NaturalComparer.Instance)
        .ToList();

    /// <summary>Shows a batch of a search; the folder's own matches are those of the last Show: the batch does not change them.</summary>
    private void ShowSearchBatch()
    {
        if (AroundDeepBatch is { } around)
        {
            around(() => Show(_orderedCards, reuseDirect: true));
        }
        else
        {
            Show(_orderedCards, reuseDirect: true);
        }
    }

    /// <summary>Merges two lists sorted by <see cref="CompareDeep"/>; on a tie the card of <paramref name="sorted"/> comes first.</summary>
    private static List<CardViewModel> MergeDeep(IReadOnlyList<CardViewModel> sorted, IReadOnlyList<CardViewModel> batch)
    {
        var merged = new List<CardViewModel>(sorted.Count + batch.Count);
        int i = 0;
        int j = 0;
        while (i < sorted.Count && j < batch.Count)
        {
            merged.Add(CompareDeep(sorted[i], batch[j]) <= 0 ? sorted[i++] : batch[j++]);
        }

        for (; i < sorted.Count; i++)
        {
            merged.Add(sorted[i]);
        }

        for (; j < batch.Count; j++)
        {
            merged.Add(batch[j]);
        }

        return merged;
    }

    /// <summary>The order of <see cref="_deepCards"/>: by the folder they are in, then by name.</summary>
    private static int CompareDeep(CardViewModel a, CardViewModel b)
    {
        int byFolder = NaturalComparer.Instance.Compare(a.SubText ?? string.Empty, b.SubText ?? string.Empty);
        return byFolder != 0 ? byFolder : NaturalComparer.Instance.Compare(a.Name, b.Name);
    }

    /// <summary>
    /// Wraps the replacement of <see cref="Cards"/> by a batch of the subfolders' matches (set by
    /// <c>MainViewModel</c>: the items view rebuilds its rows, the scroll position is put back).
    /// </summary>
    public Action<Action>? AroundDeepBatch { get; set; }

    // ---- the search of the contents (setting search_contents, the 本文 switch) ----------------------

    /// <summary>The texts read, shared by every pane: searching again with other words does not read the files again.</summary>
    private static readonly ContentTextCache s_contentCache = new();

    /// <summary>Typing waits this long before the contents are searched (reading is heavy; Enter starts at once).</summary>
    private static readonly TimeSpan ContentSearchDelay = TimeSpan.FromMilliseconds(600);

    /// <summary>The documents whose text matches, sorted like <see cref="_deepCards"/> (after them in <see cref="Cards"/>).</summary>
    private IReadOnlyList<CardViewModel> _contentCards = [];

    /// <summary>The running (or finished) search of the contents: its folder, words, scope and cancellation; null when none.</summary>
    private string? _contentRoot;
    private string? _contentQuery;
    private bool _contentRecursive;
    private CancellationTokenSource? _contentCts;
    private DeepSearchEnd? _contentEnd;
    private ContentSearchProgress _contentProgress;
    private DispatcherTimer? _contentTimer;

    /// <summary>The documents are still being read (the count says so).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownCountText), nameof(ShownEmptyText))]
    private bool _isContentSearching;

    /// <summary>
    /// Starts, keeps or stops the search of the contents for what the search box holds: it runs while
    /// the box has words, the 本文 switch is on and a folder is on screen, in the folder only or in its
    /// subfolders too as <c>search_scope</c> says. It starts <see cref="ContentSearchDelay"/> after the
    /// last change, or at once with <paramref name="now"/> (Enter). <paramref name="restart"/>: the
    /// folder was listed again or the settings changed.
    /// </summary>
    public void UpdateContentSearch(bool restart = false, bool now = false)
    {
        var settings = _services.Stores.Settings.Current;
        string? root = DeepSearchRoot;
        string query = SearchText.Trim();
        bool recursive = settings.SearchesRecursively;
        bool wanted = root is not null && IsSearching && settings.SearchContents && ContentMatch.Terms(query).Length > 0;
        bool same = wanted && _contentRoot is not null && PathTools.PathEquals(root, _contentRoot) && query == _contentQuery && recursive == _contentRecursive;
        if (same && !restart)
        {
            if (now && _contentTimer?.IsEnabled == true)
            {
                StartContentSearch();
            }

            return; // the same search waits, runs or ran already
        }

        bool hadCards = _contentCards.Count > 0 || _contentRoot is not null;
        CancelContentSearch();
        if (wanted)
        {
            _contentRoot = root;
            _contentQuery = query;
            _contentRecursive = recursive;
            IsContentSearching = true;
            if (now)
            {
                StartContentSearch();
            }
            else
            {
                _contentTimer ??= NewContentTimer();
                _contentTimer.Start();
            }
        }

        if (hadCards || wanted)
        {
            Show(_orderedCards);
        }
    }

    private DispatcherTimer NewContentTimer()
    {
        var timer = new DispatcherTimer { Interval = ContentSearchDelay };
        timer.Tick += (_, _) => StartContentSearch();
        return timer;
    }

    private void StartContentSearch()
    {
        _contentTimer?.Stop();
        if (_contentRoot is not { } root || _contentQuery is not { } query || _contentCts is not null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _contentCts = cts;
        _ = RunContentSearchAsync(root, query, _contentRecursive, cts);
    }

    private void CancelContentSearch()
    {
        _contentTimer?.Stop();
        _contentCts?.Cancel();
        _contentCts = null;
        _contentRoot = null;
        _contentQuery = null;
        _contentEnd = null;
        _contentProgress = default;
        _contentCards = [];
        IsContentSearching = false;
    }

    private async Task RunContentSearchAsync(string root, string query, bool recursive, CancellationTokenSource cts)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var filter = _services.Listings.Filter;
        var fs = _services.FileSystem;
        var pins = PinSet();
        var location = Location;
        long started = Environment.TickCount64;
        try
        {
            var end = await Task.Run(() => ContentSearch.RunAsync(
                fs, root, recursive, query, filter, WindowsSearchIndex.FindContents, DocumentText.Read, s_contentCache,
                batch => dispatcher.BeginInvoke(() => AddContentCards(cts, location, root, batch, pins)),
                progress => dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(cts, _contentCts))
                    {
                        _contentProgress = progress;
                        OnPropertyChanged(nameof(ShownCountText));
                    }
                }),
                cts.Token));
            if (ReferenceEquals(cts, _contentCts))
            {
                _contentEnd = end;
                IsContentSearching = false;
                AppLog.Info($"Content search: {_contentCards.Count} matches of {_contentProgress.Candidates} documents in {root} ({(recursive ? "recursive" : "folder")}) in {Environment.TickCount64 - started} ms ({end})");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Content search of {root} failed", ex);
            if (ReferenceEquals(cts, _contentCts))
            {
                IsContentSearching = false;
            }
        }
    }

    /// <summary>A batch of documents whose text matches (UI thread); dropped when another search took its place.</summary>
    private void AddContentCards(CancellationTokenSource cts, NavLocation location, string root, IReadOnlyList<FsEntry> batch, PathSet pins)
    {
        if (!ReferenceEquals(cts, _contentCts) || Location != location)
        {
            return;
        }

        var added = new List<CardViewModel>(batch.Count);
        foreach (var e in batch)
        {
            string? folder = Path.GetDirectoryName(Path.GetRelativePath(root, e.FullPath));
            added.Add(NewSearchCard(e, root, location, pins, string.IsNullOrEmpty(folder) ? "本文に一致" : $"{folder} ・本文に一致"));
        }

        _contentCards = MergeDeep(_contentCards, SortedBatch(added));
        ShowSearchBatch();
    }

    /// <summary>The given order becomes the base (manual) order: after a drop (top level or a folder tab's folder).</summary>
    public void SetBaseOrder(IReadOnlyList<CardViewModel> order)
    {
        _baseCards = order.ToList();
        ShowInPlace(Ordered(_baseCards));
    }

    /// <summary>
    /// Moves the not-yet-pinned <paramref name="card"/> to <paramref name="slot"/> of the base order
    /// and nothing else: every pinned card keeps its slot, the other cards keep their relative order
    /// in the remaining slots. Called right before the card is pinned in a sort mode with its shown
    /// index as <paramref name="slot"/> (always free: pinned cards sit at the same index in both
    /// orders), so once pinned it stays where it is. Nothing is re-shown here: the pin re-sorts, to
    /// the very order on screen. Returns false (base order unchanged) when the move does not apply.
    /// </summary>
    public bool PlaceInBase(CardViewModel card, int slot)
    {
        var source = _baseCards;
        if (card.IsPinned || slot < 0 || slot >= source.Count || !source.Contains(card)
            || (source[slot].IsPinned && !ReferenceEquals(source[slot], card)))
        {
            return false;
        }

        var others = new Queue<CardViewModel>(source.Where(c => !c.IsPinned && !ReferenceEquals(c, card)));
        var placed = new List<CardViewModel>(source.Count);
        for (int i = 0; i < source.Count; i++)
        {
            var at = source[i];
            if (at.IsPinned)
            {
                placed.Add(at);
            }
            else if (i == slot)
            {
                placed.Add(card);
            }
            else
            {
                placed.Add(others.Dequeue());
            }
        }

        _baseCards = placed;
        return true;
    }

    /// <summary>Takes one card off the list (unregistered, excluded from the history…).</summary>
    public void RemoveCard(CardViewModel card)
    {
        _baseCards = _baseCards.Where(c => c != card).ToList();

        // In a sort mode the slots shift with the removal: re-sort so pinned cards stay on their base slot
        // (later pins and drops rely on the sorted order being exactly the sorted base order).
        Show(IsLoading || SortMode == CardSortMode.Manual
            ? _orderedCards.Where(c => c != card).ToList()
            : Ordered(_baseCards));
    }

    /// <summary>
    /// Pins changed (from any tab, row or header): refreshes every card's 📌 and, in a sort mode,
    /// re-sorts (a pinned card takes its base-order slot, an unpinned one its sorted place).
    /// Returns true when the shown order changed.
    /// </summary>
    public bool ApplyPins(PathSet pins)
    {
        bool changed = false;
        foreach (var card in _baseCards)
        {
            bool pinned = pins.Contains(card.Path);
            if (card.IsPinned != pinned)
            {
                card.IsPinned = pinned;
                changed = true;
            }
        }

        if (!changed || SortMode == CardSortMode.Manual || IsLoading)
        {
            return false;
        }

        var before = Cards;
        ApplyOrder();
        return !ReferenceEquals(before, Cards);
    }

    /// <summary>Pinned paths right now (pins.json).</summary>
    private PathSet PinSet() => new(_services.Stores.Pins.Pins.Select(p => p.Path));

    private void ClearCards()
    {
        _shownListing = null;
        _baseCards = [];
        _orderedCards = [];
        (_direct, _directSource) = (null, null); // the old cards are let go
        Cards = [];
        Selection.Clear();
    }

    /// <summary>
    /// Shows a freshly loaded list. <paramref name="baseOrder"/> is the manual order (top level, a
    /// folder tab's folder with a saved drag order) or the default order (inside other folders); the
    /// tab's sort mode and filter are applied on top of it.
    /// </summary>
    private void ShowCards(IReadOnlyList<CardViewModel> baseOrder, bool isTop)
    {
        _baseCards = baseOrder;
        _baseIsTop = isTop;
        Show(Ordered(baseOrder));
    }

    /// <summary>The filter applies to what is loaded: the top level of 最近の履歴 / よく使う項目.</summary>
    private bool FilterApplies => IsFixedTab && _baseIsTop && Filter != ItemFilter.All;

    /// <summary>The folder's own matches of the last <see cref="Show"/>, and what they were taken from (the list, the words, the filter).</summary>
    private IReadOnlyList<CardViewModel>? _direct;
    private IReadOnlyList<CardViewModel>? _directSource;
    private string? _directQuery;
    private ItemFilter? _directFilter;

    /// <summary>
    /// Shows <paramref name="ordered"/> (every card, sorted) through the filter.
    /// <paramref name="reuseDirect"/>: only the subfolders' matches changed (a batch of the search),
    /// so the folder's own matches of the last call are taken again while the list, the words and
    /// the filter are the same (names never change on a card).
    /// </summary>
    private void Show(IReadOnlyList<CardViewModel> ordered, bool reuseDirect = false)
    {
        _orderedCards = ordered;
        ItemFilter? filter = FilterApplies ? Filter : null;
        IReadOnlyList<CardViewModel> direct;
        if (reuseDirect && _direct is { } last && ReferenceEquals(ordered, _directSource)
            && SearchText == _directQuery && filter == _directFilter)
        {
            direct = last;
        }
        else
        {
            var filtered = filter is { } f ? ItemFilters.Apply(ordered, f, c => c.IsFolderLike) : ordered;
            direct = NameSearch.Apply(filtered, SearchText, c => c.Name);
            (_direct, _directSource, _directQuery, _directFilter) = (direct, ordered, SearchText, filter);
        }

        IReadOnlyList<CardViewModel> shown = _dupRoot is not null ? _dupCards // the duplicates replace the folder's cards (no filter, no search)
            : _deepCards.Count == 0 && _contentCards.Count == 0 ? direct
            : _contentCards.Count == 0 ? [.. direct, .. _deepCards] // the subfolders' matches after the folder's own
            : WithContentMatches([.. direct, .. _deepCards]);
        Cards = _dupRoot is not null ? shown : Grouped(shown); // the duplicates are their own grouping (重複 #n)

        // The selection keeps the items still shown (a reload, a re-sort, the filter); new card
        // instances get their flags here, since a prune that removes nothing raises nothing.
        // The cursor may rest on a missing / not responding card (it is never selected): it stays
        // while that card is still shown. With nothing selected, no anchor and no cursor there is
        // nothing to prune: the key lists are not built.
        if (Selection.Count > 0 || Selection.Anchor is not null || Selection.Cursor is not null)
        {
            Selection.Prune(SelectableKeys(), Cards.Select(c => c.Path).ToList());
        }

        ApplyItemFlags();
        UpdateTopSummary();
        OnPropertyChanged(nameof(ShownCountText));
        OnPropertyChanged(nameof(ShownEmptyText));
    }

    // ---- grouping (種類 / 日 / 週 / 月) ------------------------------------------------------------

    /// <summary>
    /// <paramref name="shown"/> under the headings of <see cref="GroupMode"/> (a <see cref="GroupedCards"/>),
    /// without the items of the collapsed groups; as it is when not grouped. Sorting already happened:
    /// the groups keep the order of the items.
    /// </summary>
    private IReadOnlyList<CardViewModel> Grouped(IReadOnlyList<CardViewModel> shown)
    {
        if (GroupMode == CardGroupMode.None || shown.Count == 0)
        {
            _groupKeyOf = new(ReferenceEqualityComparer.Instance);
            return shown;
        }

        var types = _services.TypeNames;
        List<(string Extension, bool Folder)>? missing = null;
        string TypeOf(CardViewModel c)
        {
            if (!types.TryGet(c.Extension, c.IsFolderLike, out string name) && _typeNamesAsked.Add(c.IsFolderLike ? "<folder>" : c.Extension))
            {
                (missing ??= []).Add((c.Extension, c.IsFolderLike));
            }

            return name;
        }

        var groups = CardGrouping.Group(shown, GroupMode, SortMode, c => c.IsFolderLike, TypeOf, LocalTimeOf);
        var items = new List<CardViewModel>(shown.Count);
        var views = new List<CardGroupView>(groups.Count);
        var keyOf = new Dictionary<CardViewModel, string>(ReferenceEqualityComparer.Instance);
        foreach (var g in groups)
        {
            bool collapsed = _collapsedGroups.Contains(g.Key);
            views.Add(new CardGroupView(g.Key, g.Label, g.Items.Count, collapsed, items.Count, collapsed ? 0 : g.Items.Count));
            foreach (var card in g.Items)
            {
                keyOf[card] = g.Key;
            }

            if (!collapsed)
            {
                items.AddRange(g.Items);
            }
        }

        _groupKeyOf = keyOf;
        if (missing is not null)
        {
            _ = RegroupWhenTypeNamesArriveAsync(missing);
        }

        return new GroupedCards(items, views);
    }

    /// <summary>The time a date grouping goes by, in local time: when it was used at a top level (最近の履歴 / よく使う項目), else modified.</summary>
    private static DateTime? LocalTimeOf(CardViewModel c) =>
        c.IsTopLevel && c.LastUsed is { } used ? used.LocalDateTime
        : CardOrdering.KnownTime(c.ModifiedUtc) is { } utc ? DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime()
        : null;

    /// <summary>
    /// The 種類 headings were made with built-in names ("DOCX ファイル") for types the shell has not named yet:
    /// once the names arrive, the list is grouped again (once; the rows may move then).
    /// </summary>
    private async Task RegroupWhenTypeNamesArriveAsync(List<(string Extension, bool Folder)> missing)
    {
        var before = _orderedCards;
        await Task.WhenAll(missing.Select(m => _services.TypeNames.GetAsync(m.Extension, m.Folder)));
        if (GroupMode == CardGroupMode.Type && !IsLoading && ReferenceEquals(before, _orderedCards))
        {
            Show(_orderedCards, reuseDirect: true);
        }
    }

    partial void OnGroupModeChanged(CardGroupMode value)
    {
        _collapsedGroups.Clear();
        if (!IsLoading)
        {
            Show(_orderedCards, reuseDirect: true);
        }
    }

    /// <summary>The ▼ / ▶ of a heading: collapses or expands the group of <paramref name="key"/>.</summary>
    public void ToggleGroupCollapsed(string key)
    {
        if (GroupMode == CardGroupMode.None)
        {
            return;
        }

        if (!_collapsedGroups.Remove(key))
        {
            _collapsedGroups.Add(key);
        }

        Show(_orderedCards, reuseDirect: true);
    }

    /// <summary>
    /// Expands the collapsed groups that hold one of <paramref name="paths"/>, so that an item made or
    /// pasted there can be selected and scrolled to (it is not among <see cref="Cards"/> while collapsed).
    /// </summary>
    public void ExpandGroupsOf(IEnumerable<string> paths)
    {
        if (_collapsedGroups.Count == 0)
        {
            return;
        }

        var wanted = new HashSet<string>(paths, PathTools.Comparer);
        bool changed = false;
        foreach (var (card, key) in _groupKeyOf)
        {
            if (wanted.Contains(card.Path) && _collapsedGroups.Remove(key))
            {
                changed = true;
            }
        }

        if (changed)
        {
            Show(_orderedCards, reuseDirect: true);
        }
    }

    /// <summary>The matches by name, then the documents whose text matches that are not among them.</summary>
    private List<CardViewModel> WithContentMatches(List<CardViewModel> byName)
    {
        var shown = new HashSet<string>(byName.Select(c => c.Path), PathTools.Comparer);
        byName.AddRange(_contentCards.Where(c => !shown.Contains(c.Path)));
        return byName;
    }

    /// <summary>
    /// Count and empty text of a top level (they depend on the filter); a folder sets its own and
    /// the placeholder has neither.
    /// </summary>
    private void UpdateTopSummary()
    {
        if (!IsFixedTab || !_baseIsTop)
        {
            return;
        }

        int total = _orderedCards.Count;
        int shown = Cards.Count;
        string label = Kind == TabKind.Recent ? "履歴" : "項目";
        CountText = FilterApplies ? $"{label} {shown:N0} / {total:N0}" : $"{label} {total:N0}";
        EmptyText = (total, shown) switch
        {
            (0, _) => Kind == TabKind.Recent
                ? "最近の履歴はありません。"
                : "よく使う項目はまだありません。ファイルやフォルダを開くと、ここに並びます。右クリックの「ピン留め」でも追加できます。",
            (_, 0) => Filter == ItemFilter.Folders
                ? "フォルダはありません（表示：フォルダのみ）。"
                : "ファイルはありません（表示：ファイルのみ）。",
            _ => null,
        };
    }

    partial void OnSearchTextChanged(string value)
    {
        if (!IsLoading && !_quietSearch)
        {
            Show(_orderedCards); // the running load shows through the search when it finishes
            UpdateDeepSearch();
            UpdateContentSearch();
        }
    }

    partial void OnFilterChanged(ItemFilter value)
    {
        if (!IsLoading)
        {
            Show(_orderedCards); // the running load shows through the new filter when it finishes
        }
    }

    private IReadOnlyList<CardViewModel> Ordered(IReadOnlyList<CardViewModel> baseOrder)
    {
        // A folder has no size, and 種類 goes by the extension (a folder has none): see CardOrdering.
        var comparer = CardOrdering.ComparerFor<CardViewModel>(
            SortMode,
            c => c.Name,
            c => CardOrdering.KnownTime(c.ModifiedUtc),
            c => c.IsFolderLike ? null : c.Length,
            c => c.Extension);
        if (comparer is null || baseOrder.Count < 2)
        {
            return baseOrder;
        }

        if (!_baseIsTop)
        {
            // folders before files ascending, after them descending (Explorer); by modified time they interleave by their own time
            comparer = CardOrdering.InsideFolder(SortMode, c => c.IsFolderLike, comparer);
        }

        return CardOrdering.SortKeepingPinned(baseOrder, c => c.IsPinned, comparer);
    }

    /// <summary>Shows <paramref name="ordered"/> unless it is already the sorted order (avoids rebuilding the grid).</summary>
    private void ShowInPlace(IReadOnlyList<CardViewModel> ordered)
    {
        var current = _orderedCards;
        if (current.Count == ordered.Count)
        {
            bool same = true;
            for (int i = 0; i < current.Count && same; i++)
            {
                same = ReferenceEquals(current[i], ordered[i]);
            }

            if (same)
            {
                _orderedCards = ordered;
                return;
            }
        }

        Show(ordered);
    }

    // ---- duplicates: files with the same contents (「重複ファイルを探す」、Ctrl + Shift + D) --------

    /// <summary>The found duplicates, group after group (the one to keep first in each); shown instead of the folder's cards.</summary>
    private IReadOnlyList<CardViewModel> _dupCards = [];

    /// <summary>The paths of each group of <see cref="_dupCards"/>, the one to keep first.</summary>
    private IReadOnlyList<IReadOnlyList<string>> _dupGroups = [];

    /// <summary>The folder the duplicates are looked for in, while they are shown; null otherwise.</summary>
    private string? _dupRoot;
    private IReadOnlyCollection<string>? _dupTargets;
    private bool _dupRecursive;
    private CancellationTokenSource? _dupCts;
    private DuplicateProgress _dupProgress;
    private DuplicateResult? _dupResult;

    /// <summary>The duplicates are being looked for (the count tells how far).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownCountText), nameof(ShownEmptyText))]
    private bool _isDupSearching;

    /// <summary>The list shows the duplicates (the bar 「重複」 is shown; Esc or its ✕ ends it).</summary>
    public bool IsShowingDuplicates => _dupRoot is not null;

    /// <summary>The duplicates can be looked for here: a folder of the disk is listed and on screen (not a network place, not the top level).</summary>
    public bool CanFindDuplicates => DeepSearchRoot is { } root && !IsNetworkPlace && !OnNetwork(root);

    /// <summary>A share or a mapped network drive: every candidate would cross the network (GetDriveType does not touch it).</summary>
    private static bool OnNetwork(string path)
    {
        if (FolderDeck.Core.Transfer.TransferRules.IsNetworkPath(path))
        {
            return true;
        }

        try
        {
            return Path.GetPathRoot(path) is { Length: > 0 } drive && new DriveInfo(drive).DriveType == DriveType.Network;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Shows the files of the shown folder (its subfolders too when the setting says
    /// <c>recursive</c>) that have the same contents as another; with <paramref name="targets"/>
    /// only the groups of those files. The search by name is cleared: the two do not mix.
    /// </summary>
    public void FindDuplicates(IReadOnlyCollection<string>? targets)
    {
        if (!CanFindDuplicates)
        {
            return;
        }

        string root = DeepSearchRoot!;
        if (SearchText.Length > 0)
        {
            _quietSearch = true;
            try
            {
                SearchText = string.Empty;
            }
            finally
            {
                _quietSearch = false;
            }
        }

        CancelDeepSearch();
        CancelContentSearch();
        CancelDuplicateSearch();
        _dupRoot = root;
        _dupTargets = targets;
        _dupRecursive = _services.Stores.Settings.Current.SearchesRecursively;
        Selection.Clear();
        StartDuplicateSearch(root);
        OnPropertyChanged(nameof(IsShowingDuplicates));
        Show(_orderedCards);
    }

    /// <summary>Ends the list of duplicates (Esc, the bar's ✕, another folder): the folder's cards come back.</summary>
    public void EndDuplicates()
    {
        if (_dupRoot is null)
        {
            return;
        }

        CancelDuplicateSearch();
        Selection.Clear();
        Show(_orderedCards);
    }

    /// <summary>
    /// The folder was listed again (a refresh, a file operation): the duplicates are looked for
    /// again (the hashes are cached, so only what changed is read). The shown ones stay until then.
    /// </summary>
    private void RefreshDuplicates()
    {
        if (_dupRoot is { } root && DeepSearchRoot is { } shown && PathTools.PathEquals(root, shown))
        {
            StartDuplicateSearch(root);
        }
    }

    /// <summary>「各グループで 1 件を残して選択」: every duplicate but the one kept (the oldest), as paths.</summary>
    public IReadOnlyList<string> DuplicatesExceptKept()
    {
        var usable = Cards.Where(c => !c.IsDisabled).Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        return [.. _dupGroups.SelectMany(g => g.Skip(1)).Where(usable.Contains)];
    }

    private void CancelDuplicateSearch()
    {
        _dupCts?.Cancel();
        _dupCts = null;
        bool was = _dupRoot is not null;
        _dupRoot = null;
        _dupTargets = null;
        _dupResult = null;
        _dupProgress = default;
        _dupCards = [];
        _dupGroups = [];
        IsDupSearching = false;
        if (was)
        {
            OnPropertyChanged(nameof(IsShowingDuplicates));
        }
    }

    private void StartDuplicateSearch(string root)
    {
        _dupCts?.Cancel();
        var cts = new CancellationTokenSource();
        _dupCts = cts;
        _dupProgress = default;
        IsDupSearching = true;
        _ = RunDuplicateSearchAsync(root, _dupTargets, _dupRecursive, cts);
    }

    private async Task RunDuplicateSearchAsync(string root, IReadOnlyCollection<string>? targets, bool recursive, CancellationTokenSource cts)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var filter = _services.Listings.Filter;
        var fs = _services.FileSystem;
        var pins = PinSet();
        var location = Location;
        long started = Environment.TickCount64;
        try
        {
            var result = await DuplicateSearch.RunAsync(
                fs, root, recursive, filter, targets,
                path => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan),
                p => dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(cts, _dupCts))
                    {
                        _dupProgress = p;
                        OnPropertyChanged(nameof(ShownCountText));
                    }
                }),
                cts.Token);
            if (!ReferenceEquals(cts, _dupCts) || Location != location)
            {
                return;
            }

            ShowDuplicates(result, root, location, pins);
            IsDupSearching = false;
            AppLog.Info($"Duplicate search: {result.Groups.Count} groups ({_dupCards.Count} files) in {root} in {Environment.TickCount64 - started} ms ({result.End}, {result.Unreadable} unreadable)");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Duplicate search of {root} failed", ex);
            if (ReferenceEquals(cts, _dupCts))
            {
                IsDupSearching = false;
            }
        }
    }

    private void ShowDuplicates(DuplicateResult result, string root, NavLocation location, PathSet pins)
    {
        var cards = new List<CardViewModel>();
        var groups = new List<IReadOnlyList<string>>(result.Groups.Count);
        int number = 0;
        foreach (var group in result.Groups)
        {
            number++;
            int index = 0;
            foreach (var file in group.Files)
            {
                index++;
                string? folder = Path.GetDirectoryName(Path.GetRelativePath(root, file.FullPath));
                string note = $"重複 #{number}（{index}/{group.Files.Count}）";
                cards.Add(NewSearchCard(file, root, location, pins, string.IsNullOrEmpty(folder) ? note : $"{note}・{folder}"));
            }

            groups.Add([.. group.Files.Select(f => f.FullPath)]);
        }

        _dupResult = result;
        _dupCards = cards;
        _dupGroups = groups;
        Show(_orderedCards);
    }

    /// <summary>What the count tells of the duplicates.</summary>
    private string DuplicateCountText()
    {
        string scope = _dupRecursive ? "サブフォルダを含む" : "このフォルダ";
        string state = IsDupSearching
            ? (_dupProgress.Hashing ? $"確認中 {_dupProgress.Checked:N0} / {_dupProgress.Candidates:N0}" : $"一覧中 {_dupProgress.Listed:N0} 件")
            : _dupResult?.End == DeepSearchEnd.Limit ? $"上限 {DeepSearch.MaxResults:N0} 件" : string.Empty;
        string head = _dupResult is null ? "重複" : $"重複 {_dupGroups.Count:N0} 組・{_dupCards.Count:N0} 件";
        return state.Length == 0 ? $"{head}（{scope}）" : $"{head}（{scope}・{state}）";
    }

    // ---- breadcrumbs (§5.3) -----------------------------------------------------------------

    public void UpdateBreadcrumbs()
    {
        // The whole path of the shown folder, its drive or share first, so the crumbs read as the
        // path (E:\ 仕事 \ 案件); a fixed tab's list comes before it. A crumb above the tab's root makes
        // that folder the root (as ↑ does in a folder tab; a fixed tab stays where it is instead of
        // going back to its list, as its ↑ does); the placeholder has no crumb. Nothing is left out here:
        // when the bar is too narrow, TrailPanel keeps the end of the path in view.
        var items = new List<(string Text, NavLocation Target, string? Tip)>();
        if (IsFixedTab)
        {
            items.Add((TabKinds.Title(Kind), NavLocation.Top(Kind), null));
        }

        string? fullPath = null;
        if (!Location.IsTop)
        {
            string? rootPath = ResolveRootPath(Location.Root);
            if (rootPath is null)
            {
                items.Add(("（不明）", Location with { Rel = string.Empty }, null));
            }
            else
            {
                // A drive keeps its separator ("E:\"), a share is its server and name ("\\nas\share"), a folder is its name.
                // Above a share: its computer and ネットワーク (NetworkPaths.ParentOf), which the file system does not know.
                // Above a deleted folder: ごみ箱, not $Recycle.Bin and the SID. No crumb of the bin has a path (nothing is dropped there).
                bool inBin = RecycleBinPaths.IsInBin(rootPath);
                var ancestors = inBin ? (RecycleBinPaths.IsRoot(rootPath) ? [] : [RecycleBinPaths.Root]) : PathTools.AncestorsAndSelf(PathTools.ParentOf(rootPath));
                var network = new List<string>();
                for (string? up = inBin ? null : NetworkPaths.ParentOf(ancestors.Count > 0 ? ancestors[0] : rootPath); up is not null && network.Count < 4; up = NetworkPaths.ParentOf(up))
                {
                    network.Insert(0, up);
                }

                foreach (string folder in network.Concat(ancestors))
                {
                    // ネットワーク has no path to show or drop on: no tooltip
                    items.Add((PlaceName(folder), new NavLocation(Location.Tab, folder, string.Empty), NetworkPaths.IsRoot(folder) || inBin ? null : folder));
                }

                items.Add((PlaceName(rootPath), Location with { Rel = string.Empty }, NetworkPaths.IsRoot(rootPath) || inBin ? null : rootPath));
                fullPath = rootPath;
            }

            string rel = string.Empty;
            foreach (string part in PathTools.SplitRel(Location.Rel))
            {
                rel = PathTools.JoinRel(rel, part);
                string? path = rootPath is null ? null : PathTools.Combine(rootPath, rel);
                items.Add((part, Location with { Rel = rel }, RecycleBinPaths.IsInBin(path) ? null : path));
                fullPath = path ?? fullPath;
            }
        }

        var next = items.Select((c, i) => new BreadcrumbItem(c.Text, c.Target, c.Tip, SeparatorAfter(i), i == items.Count - 1)).ToList();
        if (next.Count != Breadcrumbs.Count || !next.Zip(Breadcrumbs).All(p => p.First.SameAs(p.Second)))
        {
            // The same path keeps its crumbs (every load starts here): a crumb is a cascade anchor,
            // and a replaced one would take the list under it away (MainWindow.DropCrumbs).
            Breadcrumbs = next;
        }

        AddressText = NetworkPaths.IsRoot(fullPath) ? NetworkPaths.RootName : RecycleBinPaths.IsRoot(fullPath) ? RecycleBinPaths.RootName : fullPath;

        string SeparatorAfter(int i) =>
            i == items.Count - 1 ? string.Empty
            : i == 0 && IsFixedTab ? "›"
            : items[i].Text.EndsWith('\\') ? string.Empty
            : "\\";
    }

    /// <summary>The shown folder's full path (null at a top list or for the placeholder): the tooltip of the address bar's "…".</summary>
    [ObservableProperty]
    private string? _addressText;

    partial void OnLocationChanged(NavLocation value)
    {
        _loadedLocation = null; // nothing of the new location is listed yet
        _collapsedGroups.Clear(); // as in Explorer, a new folder shows every group
        Selection.Clear();
        CancelDeepSearch(); // a search of the subfolders belongs to the folder it started from
        CancelContentSearch();
        CancelDuplicateSearch(); // so do the duplicates
        if (!_keepSearch && SearchText.Length > 0)
        {
            // As in Explorer, a search belongs to the folder it was typed in.
            _quietSearch = true;
            try
            {
                SearchText = string.Empty;
            }
            finally
            {
                _quietSearch = false;
            }
        }
        UpdateBreadcrumbs();
    }
}

/// <summary>
/// A tab's widths of the details list's columns (<see cref="FolderDeck.Core.Layout.DetailsColumns"/> keys, normalized) and the
/// column it widened last (or null): what <see cref="PaneViewModel.SetViewState"/> takes and a new tab inherits.
/// </summary>
public sealed record DetailsWidths(IReadOnlyDictionary<string, double> Columns, string? Widened);
