namespace FolderDeck.Core.Stores;

public enum ItemKind
{
    File,
    Folder,
}

public static class ItemKinds
{
    public static string ToJson(ItemKind kind) => kind == ItemKind.Folder ? "folder" : "file";

    public static ItemKind? FromJson(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "folder" => ItemKind.Folder,
        "file" => ItemKind.File,
        _ => null,
    };
}

/// <summary>
/// One 登録フォルダ. <paramref name="FileId"/> is the folder's <see cref="Paths.FolderIdentity"/> (null until
/// it was seen): it finds the folder again after a rename or move outside the app. <paramref name="GroupId"/>
/// is the 登録グループ it is listed under (null: none).
/// </summary>
public sealed record RegisteredFolder(string Id, string Path, string AddedAt, string? FileId = null, string? GroupId = null);

/// <summary>
/// One 登録ペイン (registered_panes.json): a saved pane group. <paramref name="Layout"/> is a tree whose leaves
/// are tabs or empty panes (<see cref="PaneLayoutSettings.IsValidSaved"/>), <paramref name="Active"/> the index
/// of the active pane among its leaves in reading order. The store hands out copies of the layout.
/// <paramref name="GroupId"/> is the 登録グループ it is listed under (null: none).
/// </summary>
public sealed record RegisteredPane(string Id, string Name, PaneNodeSetting Layout, int Active, string AddedAt, string UpdatedAt, string? GroupId = null);

/// <summary>One usage record (history.json). <see cref="RecentOpens"/> is newest first, at most 10.</summary>
public sealed record HistoryItem(
    string Path,
    ItemKind Kind,
    int OpenCount,
    DateTimeOffset LastOpenedAt,
    IReadOnlyList<DateTimeOffset> RecentOpens);

public sealed record PinItem(string Path, ItemKind Kind, DateTimeOffset PinnedAt);

public sealed record ExcludedItem(string Path, DateTimeOffset ExcludedAt);

// ---- on-disk shapes -------------------------------------------------------------------------

public sealed class RegisteredFoldersDocument
{
    public int Version { get; set; } = 1;

    public List<RegisteredFolderDto>? Folders { get; set; } = [];

    /// <summary>The 登録グループ (not written while there are none).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<RegisteredGroupDto>? Groups { get; set; }
}

public sealed class RegisteredFolderDto
{
    public string? Id { get; set; }

    public string? Path { get; set; }

    public string? AddedAt { get; set; }

    /// <summary>Not written while unknown: the file stays as imgtool writes it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FileId { get; set; }

    /// <summary>The id of its 登録グループ (not written while it is in none).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Group { get; set; }
}

public sealed class RegisteredGroupDto
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    /// <summary>Only the heading is shown (not written while false).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Collapsed { get; set; }
}

public sealed class RegisteredPanesDocument
{
    public int Version { get; set; } = 1;

    public List<RegisteredPaneDto>? Panes { get; set; } = [];

    /// <summary>The 登録グループ (not written while there are none).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<RegisteredGroupDto>? Groups { get; set; }
}

public sealed class RegisteredPaneDto
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public string? AddedAt { get; set; }

    public string? UpdatedAt { get; set; }

    public PaneNodeSetting? Layout { get; set; }

    public int Active { get; set; }

    /// <summary>The id of its 登録グループ (not written while it is in none).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Group { get; set; }
}

public sealed class HistoryDocument
{
    public int Version { get; set; } = 1;

    public List<HistoryItemDto>? Items { get; set; } = [];
}

public sealed class HistoryItemDto
{
    public string? Path { get; set; }

    public string? Kind { get; set; }

    public int OpenCount { get; set; }

    public DateTimeOffset? LastOpenedAt { get; set; }

    public List<DateTimeOffset?>? RecentOpens { get; set; } = [];
}

public sealed class PinsDocument
{
    public int Version { get; set; } = 1;

    public List<PinItemDto>? Pins { get; set; } = [];
}

public sealed class PinItemDto
{
    public string? Path { get; set; }

    public string? Kind { get; set; }

    public DateTimeOffset? PinnedAt { get; set; }
}

public sealed class ExcludedDocument
{
    public int Version { get; set; } = 1;

    public List<ExcludedItemDto>? Excluded { get; set; } = [];
}

public sealed class ExcludedItemDto
{
    public string? Path { get; set; }

    public DateTimeOffset? ExcludedAt { get; set; }
}
