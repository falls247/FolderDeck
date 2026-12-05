using System.Text;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Listing;
using FolderDeck.Core.Ordering;
using FolderDeck.Core.Paths;
using FolderDeck.Core.Text;
using FolderDeck.Services;
using FolderDeck.Shell;

namespace FolderDeck.ViewModels;

public enum CardKind
{
    Folder,
    File,

    /// <summary>
    /// An item that no longer exists (§6.3). No list makes such a card today (missing history items
    /// are left out; a missing 登録フォルダ is a sidebar row), but a card of this kind is drawn and
    /// handled as disabled everywhere.
    /// </summary>
    Missing,

    /// <summary>An item whose existence check timed out (§6.3). See <see cref="Missing"/>.</summary>
    NoResponse,
}

public enum BadgeMode
{
    Pending,
    Folder,
    File,
    Missing,
    NoResponse,
    Error,
}

/// <summary>
/// One item of a tab, shown as a card (§6) or as a row of the details list. Created with only a
/// name and kind; details (counts, child list, cover and thumbnail) load when the card is realized
/// on screen and are cancelled when it scrolls away (§7.4.1). A row of the details list never
/// realizes its item: it shows only what is known already or cached per extension.
/// </summary>
public sealed partial class CardViewModel : ObservableObject
{
    private readonly AppServices _services;
    private CancellationTokenSource? _cts;
    private int _realized;
    private int _thumbPx;
    private int _iconPx;

    /// <summary>カード内にプレビューを表示する, as the card grid said at <see cref="Realize"/> (<see cref="SetTextPreview"/> follows changes).</summary>
    private bool _textPreview = true;
    private string? _coverPath;
    private bool _coverSearched;
    private ImageSource? _icon;
    private bool _iconRequested;
    private SyncMark _syncMark;
    private int _overlayViews;
    private CancellationTokenSource? _overlayCts;
    private string? _typeText;
    private bool _typeRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFolderLike), nameof(IsDisabled), nameof(BadgeMode), nameof(ActionText), nameof(ToolTipText), nameof(ShowWarning))]
    private CardKind _kind;

    [ObservableProperty]
    private string? _subText;

    [ObservableProperty]
    private ImageSource? _thumbnail;

    [ObservableProperty]
    private ThumbMode _thumbMode;

    /// <summary>
    /// The first lines of a text file (<see cref="PreviewKind.Text"/>) whose thumbnail is only its icon:
    /// the card draws them in place of the icon. Null for every other card, and while not realized.
    /// </summary>
    [ObservableProperty]
    private string? _thumbText;

    /// <summary>Pinned (📌 badge on every tab, kept in sync with pins.json).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoveToolTip))]
    private bool _isPinned;

    /// <summary>The card is being dragged to a new position (drawn semi-transparent).</summary>
    [ObservableProperty]
    private bool _isDragged;

    /// <summary>Part of the tab's selection (set by <see cref="PaneViewModel"/> from its <c>Selection</c>).</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>
    /// The tab's keyboard cursor is on this card and the keys moved it last (set by
    /// <see cref="PaneViewModel"/>): drawn as a dashed frame, as Explorer's focus rectangle.
    /// </summary>
    [ObservableProperty]
    private bool _isCursor;

    /// <summary>On the clipboard as this app's pending cut (drawn dimmed until it is pasted or replaced).</summary>
    [ObservableProperty]
    private bool _isCut;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isHoverHeld;

    /// <summary>
    /// A drag would drop into this folder (set by MainWindow: IsMouseOver does not follow a drag).
    /// </summary>
    [ObservableProperty]
    private bool _isDropTarget;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BadgeMode), nameof(ShowFolderCount), nameof(ShowFileCount), nameof(FolderCountText), nameof(FileCountText))]
    private bool _countsLoaded;

    private int _folderCount;
    private int _fileCount;

    /// <summary>The shortcut was read once (a link to a file is not read again on every realize).</summary>
    private bool _linkRead;
    private string? _errorBadge;

    /// <param name="name">The name when the caller has it already (a listed entry's <c>FsEntry.Name</c>); null = from the path.</param>
    public CardViewModel(AppServices services, string path, CardKind kind, NavLocation? target, ItemContext context, string? name = null)
    {
        _services = services;
        Path = path;
        Name = name ?? PathTools.DisplayName(path);
        _kind = kind;
        Target = target;
        Context = context;
        Extension = kind == CardKind.File ? ShareExtension(PathTools.ExtensionOf(path)) : string.Empty;
    }

    /// <summary>
    /// One string per extension for all cards (a folder of 100,000 files has a few extensions).
    /// Bounded: odd names (<c>log.20261129</c>) could make up endless "extensions".
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> SharedExtensions = new(StringComparer.Ordinal);

    private const int SharedExtensionLimit = 1024;

    private static string ShareExtension(string ext) =>
        ext.Length == 0 ? string.Empty
        : SharedExtensions.TryGetValue(ext, out string? shared) ? shared
        : SharedExtensions.Count < SharedExtensionLimit ? SharedExtensions.GetOrAdd(ext, ext)
        : ext;

    /// <summary>Raised on the UI thread once counts and the child list are known.</summary>
    public event Action<CardViewModel>? DetailsLoaded;

    public string Path { get; }

    public string Name { get; }

    /// <summary>Where clicking a folder card navigates (null for files).</summary>
    public NavLocation? Target { get; }

    public ItemContext Context { get; }

    public bool IsTopLevel => Context == ItemContext.TopCard;

    public TabKind Tab => Target?.Tab ?? OwnerTab;

    public TabKind OwnerTab { get; init; }

    public string Extension { get; }

    public long? Length { get; set; }

    public DateTime ModifiedUtc { get; set; }

    public DateTimeOffset? LastUsed { get; init; }

    public FolderListing? Listing { get; private set; }

    public bool IsFolderLike => Kind == CardKind.Folder;

    public bool IsFolder => Kind == CardKind.Folder;

    public bool IsFile => Kind == CardKind.File;

    /// <summary>
    /// The folder this shortcut (.lnk) leads to, once read (<see cref="LinkTargets"/>, when the card
    /// is first realized); null for anything else. The card stays a file (its look, its menu, what
    /// is copied, moved or deleted is the .lnk): only opening and the cascade go to the folder.
    /// </summary>
    public string? LinkFolder { get; private set; }

    /// <summary>A shortcut (.lnk) whose target has not been read yet: <see cref="OpensAsFolder"/> may still turn true.</summary>
    public bool NeedsLinkRead => IsFile && LinkFolder is null && !_linkRead && LinkTargets.IsLink(Path);

    /// <summary>
    /// Reads the target of this shortcut now, when it has not been read: a details row is never
    /// realized (<see cref="LoadFileAsync"/> does not run for it), and a card can be rested on before
    /// its realize got that far. True when the card turned out to open as a folder. Never throws.
    /// </summary>
    public async Task<bool> EnsureLinkAsync()
    {
        if (!NeedsLinkRead)
        {
            return LinkFolder is not null;
        }

        try
        {
            SetLinkRead(await _services.Links.FolderOfAsync(Path, CancellationToken.None));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Shortcut target failed for {Path}", ex);
        }

        return LinkFolder is not null;
    }

    private void SetLinkRead(string? folder)
    {
        _linkRead = true;
        if (folder is not null && LinkFolder is null)
        {
            LinkFolder = folder;
            OnPropertyChanged(nameof(LinkFolder));
            OnPropertyChanged(nameof(OpensAsFolder));
        }
    }

    /// <summary>A folder, or a shortcut to one: opening it navigates, resting on it lists the folder.</summary>
    public bool OpensAsFolder => IsFolderLike || LinkFolder is not null;

    /// <summary>The folder that is listed and opened: <see cref="LinkFolder"/> for a shortcut, else the card's own path.</summary>
    public string FolderPath => LinkFolder ?? Path;

    /// <summary>Where the folder opens: a folder tab rooted at <see cref="LinkFolder"/> for a shortcut, else <see cref="Target"/>.</summary>
    public NavLocation? FolderTarget => LinkFolder is { } folder ? new NavLocation(TabKind.Folder, folder, string.Empty) : Target;

    public bool IsDisabled => Kind is CardKind.Missing or CardKind.NoResponse;

    public bool ShowWarning => IsDisabled;

    public bool CanRemove => IsTopLevel;

    public string RemoveToolTip => OwnerTab switch
    {
        TabKind.Recent => "履歴から外す（ファイルは削除されません）",
        _ => IsPinned ? "ピン留めを外す" : "一覧から外す",
    };

    public BadgeMode BadgeMode => Kind switch
    {
        CardKind.Missing => BadgeMode.Missing,
        CardKind.NoResponse => BadgeMode.NoResponse,
        CardKind.File => BadgeMode.File,
        _ when !CountsLoaded => BadgeMode.Pending,
        _ when _errorBadge is not null => BadgeMode.Error,
        _ => BadgeMode.Folder,
    };

    public bool ShowFolderCount => CountsLoaded && _folderCount > 0;

    /// <summary>Zero counts are hidden; when both are zero "📄 0" is shown (§6.5).</summary>
    public bool ShowFileCount => CountsLoaded && (_fileCount > 0 || _folderCount == 0);

    public string FolderCountText => _folderCount.ToString("N0");

    public string FileCountText => _fileCount.ToString("N0");

    public string? ErrorBadgeText => _errorBadge;

    public string ExtensionText => Extension.Length > 1 ? Extension[1..].ToUpperInvariant() : "ファイル";

    public string? SizeText => Length is { } l ? Formatting.FileSize(l) : null;

    // ---- details list: what a row shows. Read by bindings only, so cards never pay for it. --------

    /// <summary>16 px shell icon. Loaded lazily: only the rows the virtualized list realizes ask for one.</summary>
    public ImageSource? Icon
    {
        get
        {
            if (!_iconRequested)
            {
                _iconRequested = true;
                if (_services.Icons.TryGet(Path, IsFolderLike, out var cached))
                {
                    _icon = cached;
                }
                else
                {
                    _ = LoadIconAsync();
                }
            }

            return _icon;
        }
    }

    // ---- the shell icon overlay (cloud sync marks of OneDrive, Google Drive…) ----------------------

    /// <summary>
    /// クラウドの同期状態を表示する (<see cref="AppSettings.ShowSyncOverlays"/>): set by <see cref="MainViewModel"/>
    /// at startup and after the settings' OK, which then calls <see cref="RefreshOverlay"/> on the cards.
    /// </summary>
    public static bool ShowsSyncOverlay { get; set; } = true;

    /// <summary>The overlay for a 16 px icon (details rows), null for none (and for a shortcut: see <see cref="OverlaysIcon"/>).</summary>
    public ImageSource? SyncOverlaySmall => OverlaysIcon ? _services.Overlays.ImageOf(_syncMark, 16) : null;

    /// <summary>The overlay for a 32 px corner of a card, null for none (and for a shortcut).</summary>
    public ImageSource? SyncOverlayLarge => OverlaysIcon ? _services.Overlays.ImageOf(_syncMark, 32) : null;

    /// <summary>
    /// False for a shortcut file: the mark would cover the shell's arrow in the same corner of its icon. Its
    /// cloud files state still shows in the details view's 状態 column (<see cref="SyncMarkImage"/>).
    /// </summary>
    private bool OverlaysIcon => !(IsFile && SyncOverlayCache.IsShortcut(Path));

    /// <summary>The mark alone (the overlay without its empty margin), for the details view's 状態 column; null for none.</summary>
    public ImageSource? SyncMarkImage => _services.Overlays.MarkOf(_syncMark);

    /// <summary>
    /// A view shows this item (a realized card, a details row bound to it): its overlay is read, and
    /// read again by <see cref="RefreshOverlay"/> while it is shown. Paired with <see cref="HideOverlay"/>.
    /// </summary>
    public void ShowOverlay()
    {
        if (++_overlayViews == 1)
        {
            _overlayCts = new CancellationTokenSource();
            _ = LoadOverlayAsync(_overlayCts.Token);
        }
    }

    public void HideOverlay()
    {
        if (_overlayViews == 0 || --_overlayViews != 0)
        {
            return;
        }

        _overlayCts?.Cancel();
        _overlayCts?.Dispose();
        _overlayCts = null;
    }

    /// <summary>
    /// Reads the overlay again when the item is shown (a poll of the auto refresh, the setting changed):
    /// a sync changes it without changing the listing. The cache answers until its entry expires.
    /// </summary>
    public void RefreshOverlay()
    {
        if (_overlayCts is { } cts)
        {
            _ = LoadOverlayAsync(cts.Token);
        }
        else if (!ShowsSyncOverlay)
        {
            SetSyncMark(SyncMark.None);
        }
    }

    private async Task LoadOverlayAsync(CancellationToken ct)
    {
        if (!ShowsSyncOverlay || IsDisabled)
        {
            SetSyncMark(SyncMark.None);
            return;
        }

        var mark = await _services.Overlays.GetAsync(Path, ct);
        if (!mark.IsUnknown && !ct.IsCancellationRequested && ShowsSyncOverlay)
        {
            SetSyncMark(mark);
        }
    }

    private void SetSyncMark(SyncMark mark)
    {
        if (_syncMark == mark)
        {
            return;
        }

        _syncMark = mark;
        OnPropertyChanged(nameof(SyncOverlaySmall));
        OnPropertyChanged(nameof(SyncOverlayLarge));
        OnPropertyChanged(nameof(SyncMarkImage));
    }

    /// <summary>更新日時 column: <c>yyyy/MM/dd HH:mm</c> in local time, empty when the time is not known.</summary>
    public string ModifiedText => CardOrdering.KnownTime(ModifiedUtc) is { } utc
        ? Formatting.DateTimeText(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)))
        : string.Empty;

    /// <summary>
    /// 種類 column: the shell's type name of the extension. Until the shell has answered (once per
    /// extension) it is the built-in text ("JPG ファイル"), then the name arrives as a change.
    /// </summary>
    public string TypeText
    {
        get
        {
            if (!_typeRequested)
            {
                _typeRequested = true;
                bool known = _services.TypeNames.TryGet(Extension, IsFolderLike, out string name);

                // Assign before asking: the request can complete at once (another row's request for
                // the same extension has just filled the cache) and must not be overwritten.
                _typeText = name;
                if (!known)
                {
                    _ = LoadTypeTextAsync();
                }
            }

            return _typeText ?? string.Empty;
        }
    }

    private DetailsPropertyValues? _props;

    /// <summary>The values of the details view's extra columns (<see cref="DetailsPropertyValues"/>), bound as Props[id]; made on first use.</summary>
    public DetailsPropertyValues Props => _props ??= new DetailsPropertyValues(this, _services.Properties);

    /// <summary>The details row showing this item shows another one now: its property reads not started yet are dropped.</summary>
    public void CancelPropertyReads() => _props?.CancelPending();

    /// <summary>サイズ column: whole kilobytes as in Explorer; empty for a folder and while the size is not known.</summary>
    public string SizeColumnText => IsFile && Length is { } l ? DetailsText.FileSizeKb(l) : string.Empty;

    /// <summary>
    /// ダブルクリックで開く (<see cref="AppSettings.OpenOnDoubleClick"/>), for the click the hint names: set by
    /// <see cref="MainViewModel"/> at startup and after the settings' OK. The views build the tool tip when it
    /// opens (<c>ToolTipOpening</c>), so a change shows on the next tip without touching every card.
    /// </summary>
    public static bool OpensOnDoubleClick { get; set; } = true;

    public string ActionText => Kind switch
    {
        CardKind.Folder => OpensOnDoubleClick ? "ダブルクリックでこのフォルダに移動" : "クリックでこのフォルダに移動",
        CardKind.File => OpensOnDoubleClick ? "ダブルクリックで開く" : "クリックで開く",
        CardKind.Missing => "フォルダが見つかりません",
        _ => "応答がありません",
    };

    public string ToolTipText
    {
        get
        {
            var sb = new StringBuilder();
            if (RecycleBinPaths.IsTopItem(Path) && _services.RecycleBin.InfoOf(Path) is { } deleted)
            {
                // A deleted item: where it was and when, not its $R path.
                sb.Append("元の場所: ").Append(PathTools.ParentOf(deleted.Original)).Append('\n');
                sb.Append("削除日時: ").Append(Formatting.DateTimeText(new DateTimeOffset(DateTime.SpecifyKind(deleted.DeletedUtc, DateTimeKind.Utc)))).Append('\n');
                return sb.Append(ActionText).ToString();
            }

            sb.Append(Path).Append('\n').Append(ActionText);
            if (LastUsed is { } used && IsTopLevel)
            {
                sb.Append('\n').Append("最終利用: ").Append(Formatting.DateTimeText(used));
            }

            return sb.ToString();
        }
    }

    public int FolderCount => _folderCount;

    public int FileCount => _fileCount;

    /// <summary>
    /// The card as an item. A folder of a top level (最近の履歴・よく使う項目) opens in a folder tab of
    /// its own, as a sidebar row does; a folder inside a tab navigates in it.
    /// </summary>
    public ItemRef ToItemRef() => new(Path, IsFolderLike, Target, Context, this) { NewTab = IsTopLevel };

    /// <summary>The card became visible (or its container was recycled onto it).</summary>
    public void Realize(int thumbPx, int iconPx, bool textPreview = true)
    {
        _thumbPx = thumbPx;
        _iconPx = iconPx;
        _textPreview = textPreview;
        if (++_realized != 1)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        _ = LoadAsync(_cts.Token);
        ShowOverlay();
    }

    public void Unrealize()
    {
        if (_realized == 0 || --_realized != 0)
        {
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        Thumbnail = null;
        ThumbMode = ThumbMode.None;
        ThumbText = null;
        Listing = null;
        HideOverlay();
    }

    /// <summary>The card got wider than its thumbnail bucket: fetch a larger one.</summary>
    public void UpdateThumbSize(int thumbPx, int iconPx)
    {
        if (thumbPx <= _thumbPx || _realized == 0)
        {
            _thumbPx = Math.Max(_thumbPx, thumbPx);
            return;
        }

        _thumbPx = thumbPx;
        _iconPx = iconPx;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        _ = LoadAsync(_cts.Token);
    }

    /// <summary>Makes sure <see cref="Listing"/> is available (used when the overlay opens).</summary>
    public async Task<FolderListing?> EnsureListingAsync(CancellationToken cancellationToken)
    {
        if (Listing is not null)
        {
            return Listing;
        }

        if (!OpensAsFolder)
        {
            return null;
        }

        bool realized = _realized > 0;
        var listing = await _services.Listings.GetAsync(FolderPath, cancellationToken);
        ApplyListing(listing);
        if (realized && _realized == 0)
        {
            // Unrealized meanwhile (scrolled away, tab switched): keep the counts, not the entries,
            // which Unrealize let go of (a hidden tab's cards would hold them until shown again).
            Listing = null;
        }

        return listing;
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        try
        {
            if (IsDisabled)
            {
                return;
            }

            if (IsFolderLike)
            {
                await LoadFolderAsync(ct);
            }
            else
            {
                await LoadFileAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (QueueTimeoutException)
        {
            // Every shell worker is stuck (logged once by the pool): the card keeps what it shows,
            // without a warning per card on the UI thread.
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Card details failed for {Path}", ex);
        }
    }

    private async Task LoadFolderAsync(CancellationToken ct)
    {
        if (Listing is null || !_coverSearched)
        {
            await _services.DetailGate.WaitAsync(ct);
            try
            {
                var listing = Listing ?? await _services.Listings.GetAsync(Path, ct);
                ct.ThrowIfCancellationRequested();
                ApplyListing(listing);
                if (!_coverSearched && NetworkPaths.IsNetworkPlaceOrShare(Path))
                {
                    _coverSearched = true; // a computer or a whole share: no search for a cover across the network
                }

                if (!_coverSearched)
                {
                    _coverPath = await FindCoverAsync(listing, ct);
                    _coverSearched = true;
                }
            }
            finally
            {
                _services.DetailGate.Release();
            }
        }

        ThumbResult result = ThumbResult.Empty;
        if (_coverPath is not null)
        {
            result = await _services.Thumbnails.GetAsync(_coverPath, ThumbSource.CoverImage, _thumbPx, _iconPx, default, 0, ct);
        }

        if (result.Image is null)
        {
            result = await _services.Thumbnails.GetAsync(Path, ThumbSource.Folder, _thumbPx, _iconPx, ModifiedUtc, 0, ct);
        }

        ct.ThrowIfCancellationRequested();
        Thumbnail = result.Image;
        ThumbMode = result.Mode;
    }

    private async Task LoadFileAsync(CancellationToken ct)
    {
        if (NeedsLinkRead)
        {
            string? folder = await _services.Links.FolderOfAsync(Path, ct);
            SetLinkRead(folder); // after the read: a card scrolled away meanwhile reads it on its next realize
        }

        if (Length is null)
        {
            var entry = await Task.Run(() => _services.FileSystem.GetEntry(Path), ct);
            ct.ThrowIfCancellationRequested();
            if (entry is { } e)
            {
                Length = e.Length;
                ModifiedUtc = e.LastWriteTimeUtc;
                OnPropertyChanged(nameof(SizeText));
                OnPropertyChanged(nameof(SizeColumnText));
                OnPropertyChanged(nameof(ModifiedText));
            }
        }

        // An online-only picture is downloaded for its thumbnail: meanwhile the card shows its icon.
        var downloading = new Progress<ThumbResult>(icon =>
        {
            if (!ct.IsCancellationRequested)
            {
                Thumbnail = icon.Image;
                ThumbMode = icon.Mode;
            }
        });
        var result = await _services.Thumbnails.GetAsync(Path, ThumbSource.File, _thumbPx, _iconPx, ModifiedUtc, Length ?? 0, ct, downloading);
        ct.ThrowIfCancellationRequested();
        Thumbnail = result.Image;
        ThumbMode = result.Mode;
        if (WantsText(result.Mode))
        {
            ThumbText = await ReadCardTextAsync(ct);
        }

        if (LinkFolder is { } linked && Listing is null)
        {
            // The counts of the folder a shortcut leads to: the cascade's hover waits for them, as for a folder.
            var listing = await _services.Listings.GetAsync(linked, ct);
            ct.ThrowIfCancellationRequested();
            ApplyListing(listing);
        }
    }

    /// <summary>A text file whose thumbnail is only its icon, while カード内にプレビューを表示する is on.</summary>
    private bool WantsText(ThumbMode mode) =>
        _textPreview && mode != ThumbMode.Image && mode != ThumbMode.Shell && IsFile && PreviewKinds.KindOf(Name) == PreviewKind.Text;

    /// <summary>
    /// カード内にプレビューを表示する was switched (the settings' OK) while the card is realized: off drops
    /// the lines at once, on reads them for a card that already has its thumbnail.
    /// </summary>
    public async void SetTextPreview(bool on)
    {
        if (_textPreview == on)
        {
            return;
        }

        _textPreview = on;
        if (!on)
        {
            ThumbText = null;
            return;
        }

        if (_realized == 0 || _cts is not { } cts || Thumbnail is null || ThumbText is not null || !WantsText(ThumbMode))
        {
            return; // not shown, or still loading: LoadFileAsync reads them at its end
        }

        try
        {
            string? text = await ReadCardTextAsync(cts.Token);
            if (!cts.IsCancellationRequested)
            {
                ThumbText = text;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Lines the thumbnail area of a portrait card at the largest size can hold.</summary>
    private const int CardTextLines = 40;

    /// <summary>
    /// The start of this text file for its card (<see cref="ThumbText"/>): a few KB only, on the thread pool,
    /// given up after 5 s like a shell thumbnail (a stalled drive). An online-only file is not opened
    /// (<see cref="TextPreview.Read"/> gives null), so the card keeps its icon and nothing is downloaded.
    /// </summary>
    private async Task<string?> ReadCardTextAsync(CancellationToken ct)
    {
        try
        {
            var excerpt = await Task.Run(() => TextPreview.Read(Path, CardTextLines, 8 * 1024, ct), ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
            ct.ThrowIfCancellationRequested();
            return excerpt?.CardText(CardTextLines);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private async Task<string?> FindCoverAsync(FolderListing listing, CancellationToken ct)
    {
        if (!listing.IsOk)
        {
            return null;
        }

        if (_services.Covers.TryGet(Path, out string cached))
        {
            return cached.Length == 0 ? null : cached;
        }

        var filter = _services.Filter;
        string? cover = await Task.Run(() => CoverFinder.Find(_services.FileSystem, Path, listing.Entries, filter, ct), ct);
        _services.Covers.Set(Path, cover ?? string.Empty);
        return cover;
    }

    private async Task LoadIconAsync()
    {
        var icon = await _services.Icons.GetAsync(Path, IsFolderLike);
        _icon = icon;
        OnPropertyChanged(nameof(Icon));
    }

    private async Task LoadTypeTextAsync()
    {
        string name = await _services.TypeNames.GetAsync(Extension, IsFolderLike);
        if (!string.Equals(name, _typeText, StringComparison.Ordinal))
        {
            _typeText = name;
            OnPropertyChanged(nameof(TypeText));
        }
    }

    private void ApplyListing(FolderListing listing)
    {
        Listing = listing;
        _folderCount = listing.FolderCount;
        _fileCount = listing.FileCount;
        _errorBadge = listing.IsOk ? null : listing.StatusMessage;
        if (CountsLoaded)
        {
            OnPropertyChanged(nameof(BadgeMode));
            OnPropertyChanged(nameof(ShowFolderCount));
            OnPropertyChanged(nameof(ShowFileCount));
            OnPropertyChanged(nameof(FolderCountText));
            OnPropertyChanged(nameof(FileCountText));
        }
        else
        {
            CountsLoaded = true;
        }

        OnPropertyChanged(nameof(ErrorBadgeText));
        DetailsLoaded?.Invoke(this);
    }
}
