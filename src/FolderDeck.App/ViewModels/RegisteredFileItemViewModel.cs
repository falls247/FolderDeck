using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using FolderDeck.Core.Paths;
using FolderDeck.Shell;

namespace FolderDeck.ViewModels;

/// <summary>
/// A row of the sidebar section 登録ファイル: one file of registered_files.json. Not a folder row (no
/// cascade, no drag): a click opens the file with its program, the right click its menu.
/// </summary>
public sealed partial class RegisteredFileItemViewModel : ObservableObject
{
    private readonly IconCache _icons;
    private ImageSource? _icon;
    private bool _iconRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDisabled), nameof(ToolTipText))]
    private SidebarItemState _state = SidebarItemState.Checking;

    /// <summary>The row is listed under a 登録グループ (indented).</summary>
    [ObservableProperty]
    private bool _isGrouped;

    public RegisteredFileItemViewModel(string id, string path, IconCache icons)
    {
        Id = id;
        Path = path;
        Name = PathTools.DisplayName(path);
        _icons = icons;
    }

    /// <summary>The entry's id in registered_files.json (rows are matched by it when the store changes).</summary>
    public string Id { get; }

    public string Path { get; }

    /// <summary>The file name with its extension.</summary>
    public string Name { get; }

    /// <summary>Missing or not responding: the row is struck through; a click looks for the file again first.</summary>
    public bool IsDisabled => State is SidebarItemState.Missing or SidebarItemState.NoResponse;

    public string ToolTipText => State switch
    {
        SidebarItemState.Missing => Path + "\nファイルが見つかりません",
        SidebarItemState.NoResponse => Path + "\n応答がありません",
        _ => Path + "\nクリックで開く",
    };

    /// <summary>The file's own icon (by its kind; an exe or a shortcut its own), loaded on first use.</summary>
    public ImageSource? Icon
    {
        get
        {
            if (!_iconRequested)
            {
                _iconRequested = true;
                if (_icons.TryGet(Path, isFolder: false, out var cached))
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

    /// <summary>The file as an item of the menus' shared actions (エクスプローラーで表示, パスをコピー).</summary>
    public ItemRef ToItemRef() => new(Path, false, null, ItemContext.Sidebar) { IsDisabled = IsDisabled };

    private async Task LoadIconAsync()
    {
        _icon = await _icons.GetAsync(Path, isFolder: false);
        OnPropertyChanged(nameof(Icon));
    }
}
