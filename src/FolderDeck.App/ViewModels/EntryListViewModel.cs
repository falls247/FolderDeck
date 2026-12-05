using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Listing;
using FolderDeck.Core.Paths;
using FolderDeck.Core.Text;
using FolderDeck.Shell;

namespace FolderDeck.ViewModels;

/// <summary>One row of the overlay or a flyout (§9.4).</summary>
public sealed partial class EntryRowViewModel : ObservableObject
{
    private readonly IconCache _icons;
    private ImageSource? _icon;
    private bool _iconRequested;
    private string? _toolTip;
    private bool? _isPreviewable;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private bool _isKeySelected;

    public EntryRowViewModel(FsEntry entry, NavLocation target, IconCache icons, ArchiveEntryRef? archive = null)
    {
        _icons = icons;
        Name = entry.Name;
        Path = entry.FullPath;
        IsFolder = entry.IsDirectory;
        Length = entry.Length;
        ModifiedUtc = entry.LastWriteTimeUtc;
        Target = target;
        Archive = archive;
    }

    /// <summary>
    /// The entry this row is inside a zip archive; null for a row of the file system. Such a row has no
    /// file of its own (<see cref="Path"/> is only for showing): it is never made an item
    /// (<see cref="ToItemRef"/>), dragged or given a menu; its preview and its click use a copy extracted
    /// into a temporary folder (<see cref="ArchiveExtractor"/>).
    /// </summary>
    public ArchiveEntryRef? Archive { get; }

    /// <summary>The row is an entry of a zip archive (<see cref="Archive"/>).</summary>
    public bool IsInArchive => Archive is not null;

    /// <summary>
    /// A zip archive of the file system whose contents its child list shows (setting ZIP の中身を一覧で表示,
    /// set by the cascade once the list is shown, like <see cref="LinkFolder"/>); null for anything else.
    /// The row stays a file: its click, menu and drag are the archive's.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OpensAsFolder), nameof(IsPreviewable), nameof(ChildArchive))]
    private ArchiveEntryRef? _archiveFolder;

    /// <summary>The place in a zip archive the child list of this row shows: the archive's root, or a folder inside it; null otherwise.</summary>
    public ArchiveEntryRef? ChildArchive => ArchiveFolder ?? (IsFolder ? Archive : null);

    /// <summary>A stand-in for the preview: the same name, size and time, read from <paramref name="path"/> (the extracted copy).</summary>
    public EntryRowViewModel WithFile(string path) =>
        new(new FsEntry(Name, path, false, false, Length, ModifiedUtc, FileAttributes.ReadOnly), Target, _icons);

    public string Name { get; }

    public string Path { get; }

    public bool IsFolder { get; }

    /// <summary>
    /// The folder this shortcut (.lnk) leads to, once read (the cascade reads the links of a list
    /// after showing it); null for anything else. The row stays a file: only opening its child list
    /// and the click go to the folder.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OpensAsFolder), nameof(FolderPath), nameof(FolderTarget))]
    private string? _linkFolder;

    /// <summary>A folder, or a shortcut to one: resting on the row opens its list.</summary>
    public bool OpensAsFolder => IsFolder || LinkFolder is not null || ArchiveFolder is not null;

    /// <summary>The folder that is listed: <see cref="LinkFolder"/> for a shortcut, else the row's own path.</summary>
    public string FolderPath => LinkFolder ?? (ChildArchive is { } archive ? archive.DisplayPath : Path);

    /// <summary>Where the folder opens: a folder tab rooted at <see cref="LinkFolder"/> for a shortcut, else <see cref="Target"/>.</summary>
    public NavLocation FolderTarget => LinkFolder is { } folder ? new NavLocation(TabKind.Folder, folder, string.Empty) : Target;

    public long Length { get; }

    public DateTime ModifiedUtc { get; }

    /// <summary>
    /// An image, Office file, text file, or a file Windows draws a thumbnail of: resting on the row
    /// shows a preview beside the list. Decided on first use (the shell is asked once per extension).
    /// </summary>
    public bool IsPreviewable => ArchiveFolder is null && (_isPreviewable ??= !IsFolder && ShellPreviewSupport.IsPreviewable(Name));

    /// <summary>How the preview is made (<see cref="PreviewKind.None"/> = the shell's thumbnail).</summary>
    public PreviewKind PreviewKind => IsFolder ? PreviewKind.None : PreviewKinds.KindOf(Name);

    /// <summary>Location of this row inside the app (folder rows navigate here).</summary>
    public NavLocation Target { get; }

    /// <summary>Loaded lazily: only rows that the virtualized list realizes ask for an icon.</summary>
    public ImageSource? Icon
    {
        get
        {
            if (!_iconRequested)
            {
                _iconRequested = true;
                if (IsInArchive && !IsFolder ? _icons.TryGetGeneric(Name, out var cached) : _icons.TryGet(Path, IsFolder, out cached))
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

    public string ToolTipText => _toolTip ??= IsFolder
        ? (IsInArchive ? Name : $"{Name}\nクリックでこのフォルダに移動")
        : $"{Name}\n{Formatting.FileSize(Length)} · {Formatting.DateTimeText(new DateTimeOffset(DateTime.SpecifyKind(ModifiedUtc, DateTimeKind.Utc)))}\n{(IsInArchive ? "クリックでコピーを開く（読み取り専用）" : "クリックで開く")}";

    public ItemRef ToItemRef() => new(Path, IsFolder, IsFolder ? Target : null, ItemContext.Row);

    private async Task LoadIconAsync()
    {
        var icon = IsInArchive && !IsFolder ? await _icons.GetGenericAsync(Name) : await _icons.GetAsync(Path, IsFolder);
        _icon = icon;
        OnPropertyChanged(nameof(Icon));
    }
}

public enum ListState
{
    Loading,
    Ready,
    Empty,
    Error,
}

/// <summary>Contents of one cascade level: the overlay (level 0) or a flyout.</summary>
public sealed partial class EntryListViewModel : ObservableObject
{
    private readonly IconCache _icons;

    [ObservableProperty]
    private IReadOnlyList<EntryRowViewModel> _rows = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoading), nameof(ShowStatus), nameof(IsError))]
    private ListState _state = ListState.Loading;

    [ObservableProperty]
    private string _statusText = "読み込み中…";

    [ObservableProperty]
    private string _headerCounts = string.Empty;

    [ObservableProperty]
    private int _folderCount;

    [ObservableProperty]
    private int _fileCount;

    [ObservableProperty]
    private bool _countsKnown;

    /// <summary>
    /// The list shows the folder's subfolders only (the list under a crumb, <see cref="Views.ICascadeAnchor.FoldersOnly"/>).
    /// The counts in the header stay those of the whole folder.
    /// </summary>
    private readonly bool _foldersOnly;

    public EntryListViewModel(string path, NavLocation location, IconCache icons, bool foldersOnly = false, ArchiveEntryRef? archive = null)
    {
        _icons = icons;
        _foldersOnly = foldersOnly;
        Path = path;
        Location = location;
        Archive = archive;
        Title = archive?.Name ?? PathTools.DisplayName(path);
    }

    /// <summary>
    /// The place in a zip archive this list shows (setting ZIP の中身を一覧で表示); null for a folder.
    /// <see cref="Location"/> is then only a placeholder: nothing navigates into an archive.
    /// </summary>
    public ArchiveEntryRef? Archive { get; }

    public string Path { get; }

    public string Title { get; }

    /// <summary>Where this folder is inside the app (the flyout header navigates here).</summary>
    public NavLocation Location { get; }

    public bool IsLoading => State == ListState.Loading;

    public bool IsError => State == ListState.Error;

    public bool ShowStatus => State != ListState.Ready;

    public bool ShowFolderCount => CountsKnown && FolderCount > 0;

    public bool ShowFileCount => CountsKnown && (FileCount > 0 || FolderCount == 0);

    public string ToolTipText => Archive is { } archive
        ? $"{archive.DisplayPath}\nクリックで {System.IO.Path.GetFileName(archive.ArchivePath)} を開く"
        : $"{Path}\nクリックでこのフォルダに移動";

    public void MarkSlow()
    {
        if (State == ListState.Loading)
        {
            StatusText = NetworkPaths.IsRoot(Path) ? "ネットワーク上の PC を探しています…" : "応答がありません（待機中…）";
        }
    }

    public void Apply(FolderListing listing)
    {
        if (!listing.IsOk)
        {
            Rows = [];
            StatusText = listing.StatusMessage;
            State = ListState.Error;
            return;
        }

        IReadOnlyList<FsEntry> entries = _foldersOnly ? listing.Entries.Where(e => e.IsDirectory).ToList() : listing.Entries;
        var rows = new EntryRowViewModel[entries.Count];
        bool network = Location.Rel.Length == 0 && (NetworkPaths.IsVirtual(Location.Root) || RecycleBinPaths.IsRoot(Location.Root));
        for (int i = 0; i < rows.Length; i++)
        {
            var e = entries[i];
            // In ネットワーク and on a computer the entries are computers and shares, in ごみ箱 deleted items ($R): each opens as a root of its own.
            var target = network ? new NavLocation(Location.Tab, e.FullPath, string.Empty) : Location with { Rel = PathTools.JoinRel(Location.Rel, e.Name) };
            rows[i] = Archive is { } archive
                ? new EntryRowViewModel(e, Location, _icons, archive.Child(e.Name))
                : new EntryRowViewModel(e, target, _icons);
        }

        FolderCount = listing.FolderCount;
        FileCount = listing.FileCount;
        CountsKnown = true;
        HeaderCounts = $"フォルダ {listing.FolderCount:N0} / ファイル {listing.FileCount:N0}";
        OnPropertyChanged(nameof(ShowFolderCount));
        OnPropertyChanged(nameof(ShowFileCount));
        Rows = rows;
        if (rows.Length == 0)
        {
            StatusText = _foldersOnly && listing.FileCount > 0 ? "サブフォルダはありません" : Archive is not null ? "空の ZIP" : "空のフォルダ";
            State = ListState.Empty;
        }
        else
        {
            State = ListState.Ready;
        }
    }
}
