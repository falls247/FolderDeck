using CommunityToolkit.Mvvm.ComponentModel;

namespace FolderDeck.ViewModels;

/// <summary>The sidebar sections whose rows can be put in 登録グループ.</summary>
public enum RegisteredSectionKind
{
    /// <summary>登録フォルダ (registered_folders.json).</summary>
    Folders,

    /// <summary>登録ペイン (registered_panes.json).</summary>
    Panes,

    /// <summary>登録ファイル (registered_files.json).</summary>
    Files,
}

/// <summary>
/// The heading row of one 登録グループ in the sidebar: a click on it (the chevron「＞」 and the name) shows
/// or hides the rows of its members, listed under it. The rows that are in no group come first.
/// </summary>
public sealed partial class SidebarGroupViewModel(RegisteredSectionKind section, string id) : ObservableObject
{
    public RegisteredSectionKind Section { get; } = section;

    /// <summary>The group's id in its store (rows are matched by it when the store changes).</summary>
    public string Id { get; } = id;

    [ObservableProperty]
    private string _name = string.Empty;

    /// <summary>The rows of the members are shown (false: the heading only).</summary>
    [ObservableProperty]
    private bool _isExpanded = true;

    /// <summary>A dragged row (or a drop to register) would go into this group: the heading is highlighted.</summary>
    [ObservableProperty]
    private bool _isDropTarget;

    /// <summary>How many entries are in the group (shown after the name).</summary>
    [ObservableProperty]
    private int _count;

    public string CountText => Count.ToString("N0");

    partial void OnCountChanged(int value) => OnPropertyChanged(nameof(CountText));
}
