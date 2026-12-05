using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using FolderDeck.Core.Drives;
using FolderDeck.Core.Paths;
using FolderDeck.Shell;
using FolderDeck.Views;

namespace FolderDeck.ViewModels;

public enum SidebarItemState
{
    /// <summary>The existence check (a drive: the probe) is still running; the row looks usable.</summary>
    Checking,
    Ok,

    /// <summary>The folder no longer exists (§6.3). A drive: it is not ready (a network drive that is not connected).</summary>
    Missing,

    /// <summary>The existence check (a drive: the probe) took longer than 2 s (§6.3).</summary>
    NoResponse,
}

/// <summary>What a row of the sidebar stands for.</summary>
public enum SidebarRowKind
{
    /// <summary>A 登録フォルダ.</summary>
    Registered,

    /// <summary>A drive of the PC section.</summary>
    Drive,

    /// <summary>A cloud folder pinned to Explorer's navigation pane (Dropbox, OneDrive…), above the drives.</summary>
    Cloud,

    /// <summary>ネットワーク (the computers on the network), below the drives.</summary>
    Network,

    /// <summary>ごみ箱 (the deleted items of every drive), the last row.</summary>
    RecycleBin,
}

/// <summary>
/// One row of the sidebar (name only): a 登録フォルダ, or a drive of the PC section
/// (<see cref="ForDrive"/>). Resting on it opens the cascade, a click opens the folder in a new tab.
/// A drive row differs in what it is called (<see cref="Name"/> follows the volume label), in its
/// icon (<see cref="Glyph"/>) and in what its menu offers (<see cref="ItemContext.Drive"/>); it is
/// never dragged.
/// <para>
/// As an <see cref="ICascadeAnchor"/> it is the same for both kinds: the folders of its cascade open
/// in a tab of their own, and Ctrl / Shift mean nothing on a sidebar row.
/// </para>
/// </summary>
public sealed partial class SidebarItemViewModel : ObservableObject, ICascadeAnchor
{
    // Segoe Fluent Icons: hard drive, USB stick, disc, network drive.
    private const string FixedGlyph = "\uEDA2";
    private const string RemovableGlyph = "\uE88E";
    private const string OpticalGlyph = "\uE958";
    private const string NetworkGlyph = "\uE8CE";

    // Segoe Fluent Icons: delete (the waste basket).
    private const string RecycleBinGlyph = "\uE74D";

    // Segoe Fluent Icons: cloud, network (escaped: the glyphs are private-use characters).
    private const string CloudGlyph = "";
    private const string NetworkPlacesGlyph = "";

    private readonly IconCache _icons;
    private readonly DriveKind? _driveKind;
    private ImageSource? _icon;
    private bool _iconRequested;

    /// <summary>Shown name. Fixed for a 登録フォルダ; a drive's follows its label (<see cref="UpdateDrive"/>).</summary>
    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDisabled), nameof(ToolTipText))]
    private SidebarItemState _state = SidebarItemState.Checking;

    /// <summary>The cascade opened from this row is showing (the row stays highlighted).</summary>
    [ObservableProperty]
    private bool _isHoverHeld;

    /// <summary>The row is being dragged to a new position (drawn semi-transparent).</summary>
    [ObservableProperty]
    private bool _isDragged;

    /// <summary>
    /// A drag would drop into this folder or drive (set by MainWindow: IsMouseOver does not follow a drag).
    /// </summary>
    [ObservableProperty]
    private bool _isDropTarget;

    /// <summary>A 登録フォルダ listed under a 登録グループ (indented). Never for a drive.</summary>
    [ObservableProperty]
    private bool _isGrouped;

    public SidebarItemViewModel(string id, string path, IconCache icons)
        : this(id, path, PathTools.DisplayName(path), SidebarRowKind.Registered, null, icons)
    {
    }

    private SidebarItemViewModel(string id, string path, string name, SidebarRowKind kind, DriveKind? driveKind, IconCache icons)
    {
        _icons = icons;
        Kind = kind;
        _driveKind = driveKind;
        _name = name;
        Id = id;
        Path = path;
        Target = new NavLocation(TabKind.Folder, PathTools.NormalizeOrSelf(path), string.Empty);
    }

    /// <summary>Registration id (registered_folders.json). A drive row: its root.</summary>
    public string Id { get; }

    /// <summary>The folder. A drive row: the root of the drive.</summary>
    public string Path { get; }

    /// <summary>Where the folder opens: the root of a folder tab.</summary>
    public NavLocation Target { get; }

    public SidebarRowKind Kind { get; }

    /// <summary>A drive of the PC section (not a 登録フォルダ, a cloud folder or ネットワーク).</summary>
    public bool IsDrive => Kind == SidebarRowKind.Drive;

    /// <summary>
    /// A row of the PC section (drive, cloud folder, ネットワーク): always listed, so it is never
    /// dragged or recorded as a use, and its menu is a drive's (<see cref="ItemContext.Drive"/>).
    /// </summary>
    public bool IsPcRow => Kind != SidebarRowKind.Registered;

    /// <summary>Icon of a PC section row, by the kind of drive or row (a font glyph, not the shell's icon); null for a 登録フォルダ.</summary>
    public string? Glyph => _driveKind switch
    {
        DriveKind.Fixed => FixedGlyph,
        DriveKind.Removable => RemovableGlyph,
        DriveKind.Optical => OpticalGlyph,
        DriveKind.Network => NetworkGlyph,
        _ => Kind switch
        {
            SidebarRowKind.Cloud => CloudGlyph,
            SidebarRowKind.Network => NetworkPlacesGlyph,
            SidebarRowKind.RecycleBin => RecycleBinGlyph,
            _ => null,
        },
    };

    /// <summary>
    /// Missing or not responding (a drive: not connected, not ready or not responding): no cascade,
    /// no tab. A 登録フォルダ can still be unregistered and moved.
    /// </summary>
    public bool IsDisabled => State is SidebarItemState.Missing or SidebarItemState.NoResponse;

    public bool OpensInNewTab => true;

    public bool YieldsToModifiers => false;

    public string ToolTipText => State switch
    {
        SidebarItemState.Missing when _driveKind == DriveKind.Network => Path + "\n接続されていません",
        SidebarItemState.Missing when IsDrive => Path + "\nドライブを使用できません",
        SidebarItemState.Missing => Path + "\nフォルダが見つかりません",
        SidebarItemState.NoResponse => Path + "\n応答がありません",
        _ when Kind == SidebarRowKind.Network => "ネットワーク上の PC\nクリックで新しいタブに開く",
        _ when Kind == SidebarRowKind.RecycleBin => "削除した項目\nクリックで新しいタブに開く",
        _ => Path + "\nクリックで新しいタブに開く",
    };

    /// <summary>
    /// The generic folder icon (shared by every folder), loaded on first use. Always null for a
    /// drive row, which draws <see cref="Glyph"/> instead.
    /// </summary>
    public ImageSource? Icon
    {
        get
        {
            if (IsPcRow)
            {
                return null;
            }

            if (!_iconRequested)
            {
                _iconRequested = true;
                if (_icons.TryGet(Path, isFolder: true, out var cached))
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

    /// <summary>
    /// The row of a drive, named as Explorer names it (<see cref="DriveRules.DisplayName"/>). Its
    /// state stays <see cref="SidebarItemState.Checking"/> until the caller has probed the drive.
    /// </summary>
    public static SidebarItemViewModel ForDrive(DriveEntry drive, IconCache icons) =>
        new(drive.Root, drive.Root, DriveRules.DisplayName(drive), SidebarRowKind.Drive, drive.Kind, icons);

    /// <summary>The row of a pinned cloud folder, under the name Explorer shows. Its state stays <see cref="SidebarItemState.Checking"/> until the caller has checked the folder.</summary>
    public static SidebarItemViewModel ForCloudFolder(CloudFolderEntry folder, IconCache icons) =>
        new(folder.Path, folder.Path, folder.Name, SidebarRowKind.Cloud, null, icons);

    /// <summary>The row ネットワーク: its path is <see cref="NetworkPaths.Root"/>, listed by the network browser; never probed.</summary>
    public static SidebarItemViewModel ForNetwork(IconCache icons) =>
        new(NetworkPaths.Root, NetworkPaths.Root, NetworkPaths.RootName, SidebarRowKind.Network, null, icons) { State = SidebarItemState.Ok };

    /// <summary>The row ごみ箱: its path is <see cref="RecycleBinPaths.Root"/>, listed from the drives' $I files; never probed.</summary>
    public static SidebarItemViewModel ForRecycleBin(IconCache icons) =>
        new(RecycleBinPaths.Root, RecycleBinPaths.Root, RecycleBinPaths.RootName, SidebarRowKind.RecycleBin, null, icons) { State = SidebarItemState.Ok };

    /// <summary>A drive row takes the name of what the drive is now (a label that was read or changed, the mapped path).</summary>
    public void UpdateDrive(DriveEntry drive)
    {
        if (IsDrive)
        {
            Name = DriveRules.DisplayName(drive);
        }
    }

    public ItemRef ToItemRef() =>
        new(Path, true, Target, IsPcRow ? ItemContext.Drive : ItemContext.Sidebar) { NewTab = true, IsDisabled = IsDisabled };

    private async Task LoadIconAsync()
    {
        _icon = await _icons.GetAsync(Path, isFolder: true);
        OnPropertyChanged(nameof(Icon));
    }
}
