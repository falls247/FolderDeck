using System.Security.Cryptography;

namespace FolderDeck.Core.Stores;

/// <summary>
/// One 登録グループ of the sidebar (登録フォルダ or 登録ペイン, each section has its own): a named heading the
/// rows of its members are listed under. <paramref name="Collapsed"/>: only the heading is shown.
/// </summary>
public sealed record RegisteredGroup(string Id, string Name, bool Collapsed = false);

/// <summary>A store whose entries can be put in 登録グループ (登録フォルダ, 登録ペイン).</summary>
public interface IRegisteredGroupStore
{
    IReadOnlyList<RegisteredGroup> Groups { get; }

    /// <summary>Every entry in the file's order, with its group.</summary>
    IReadOnlyList<GroupedEntry> GroupedEntries { get; }

    string AddGroup(string name);

    bool RemoveGroup(string id);

    bool RenameGroup(string id, string name);

    bool SetGroupCollapsed(string id, bool collapsed);

    /// <summary>
    /// Moves the group <paramref name="id"/> to <paramref name="insertIndex"/> of <see cref="Groups"/> (0…Count, counted
    /// with the group still in place). False when the id is unknown or the order did not change; saves only when it changed.
    /// </summary>
    bool MoveGroup(string id, int insertIndex);

    bool SetGroup(string entryId, string? groupId);
}

/// <summary>A registered entry as the grouping sees it: its id and the group it is in (null: none).</summary>
public readonly record struct GroupedEntry(string Id, string? GroupId);

/// <summary>
/// One row of a grouped section: a group's heading (<see cref="ItemId"/> null) or an entry
/// (<see cref="GroupId"/> is the group it is listed under, null for none).
/// </summary>
public readonly record struct GroupedRow(string? GroupId, string? ItemId)
{
    public bool IsHeader => ItemId is null;
}

/// <summary>Where a dropped entry goes: into <see cref="GroupId"/> (null: none), with every entry in <see cref="Order"/>.</summary>
public sealed record GroupedDrop(string? GroupId, IReadOnlyList<string> Order);

/// <summary>
/// How a section with 登録グループ is listed, and where a row dropped among them lands. The entries keep
/// one order (the file's); a group lists its members in that order.
/// </summary>
public static class RegisteredGrouping
{
    /// <summary>
    /// The rows of a section: first the entries in no group, then each group's heading followed by its
    /// members (none while it is collapsed). An entry whose group is not listed counts as in none.
    /// </summary>
    public static IReadOnlyList<GroupedRow> Arrange(IReadOnlyList<GroupedEntry> entries, IReadOnlyList<RegisteredGroup> groups)
    {
        var known = groups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        var rows = new List<GroupedRow>(entries.Count + groups.Count);
        foreach (var entry in entries)
        {
            if (entry.GroupId is null || !known.Contains(entry.GroupId))
            {
                rows.Add(new GroupedRow(null, entry.Id));
            }
        }

        foreach (var group in groups)
        {
            rows.Add(new GroupedRow(group.Id, null));
            if (group.Collapsed)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (string.Equals(entry.GroupId, group.Id, StringComparison.Ordinal))
                {
                    rows.Add(new GroupedRow(group.Id, entry.Id));
                }
            }
        }

        return rows;
    }

    /// <summary>
    /// <paramref name="movedId"/> was dropped at <paramref name="insertIndex"/> of <paramref name="rows"/>
    /// (0…Count, counted with the row still in place). It goes into the group of the row above the drop
    /// (a heading: first in that group; an entry: right after it; nothing above: first of the entries
    /// in no group). Null when <paramref name="movedId"/> is not an entry.
    /// </summary>
    public static GroupedDrop? Drop(IReadOnlyList<GroupedRow> rows, IReadOnlyList<GroupedEntry> entries, string movedId, int insertIndex)
    {
        if (!entries.Any(e => e.Id == movedId))
        {
            return null;
        }

        insertIndex = Math.Clamp(insertIndex, 0, rows.Count);
        GroupedRow? above = null;
        for (int i = insertIndex - 1; i >= 0; i--)
        {
            if (rows[i].ItemId != movedId)
            {
                above = rows[i];
                break;
            }
        }

        string? group = above?.GroupId;
        var order = entries.Select(e => e.Id).Where(id => id != movedId).ToList();
        if (above is { IsHeader: false, ItemId: { } after })
        {
            order.Insert(order.IndexOf(after) + 1, movedId);
        }
        else
        {
            // First of the group: before its first member in the order (at the end when it has none).
            var members = entries.Where(e => e.Id != movedId && string.Equals(GroupOf(e, rows), group, StringComparison.Ordinal)).ToList();
            order.Insert(members.Count > 0 ? order.IndexOf(members[0].Id) : order.Count, movedId);
        }

        return new GroupedDrop(group, order);
    }

    /// <summary>The group an entry is listed under (null: none, also for a group that is not listed).</summary>
    private static string? GroupOf(GroupedEntry entry, IReadOnlyList<GroupedRow> rows) =>
        entry.GroupId is { } id && rows.Any(r => r.IsHeader && r.GroupId == id) ? id : null;
}

/// <summary>
/// The 登録グループ of one store (kept under the store's lock; the store saves). Names are trimmed and
/// never blank; ids are unique.
/// </summary>
internal sealed class RegisteredGroupList
{
    private readonly List<RegisteredGroup> _groups = [];

    public IReadOnlyList<RegisteredGroup> Items => _groups.ToArray();

    public bool Contains(string? id) => id is not null && _groups.Any(g => g.Id == id);

    /// <summary><paramref name="id"/> when it is a group, else null (an entry whose group is gone is in none).</summary>
    public string? Known(string? id) => Contains(id) ? id : null;

    public void Load(IEnumerable<RegisteredGroupDto?>? dtos)
    {
        _groups.Clear();
        foreach (var dto in dtos ?? [])
        {
            if (dto is null || string.IsNullOrWhiteSpace(dto.Id) || TrimName(dto.Name) is not { } name || Contains(dto.Id))
            {
                continue;
            }

            _groups.Add(new RegisteredGroup(dto.Id, name, dto.Collapsed));
        }
    }

    /// <summary>The groups as written (null while there are none: the file keeps its older shape).</summary>
    public List<RegisteredGroupDto>? ToDtos() =>
        _groups.Count == 0 ? null : _groups.Select(g => new RegisteredGroupDto { Id = g.Id, Name = g.Name, Collapsed = g.Collapsed }).ToList();

    /// <summary>Adds a group at the end and returns its id; ArgumentException for a blank name.</summary>
    public string Add(string name)
    {
        string trimmed = TrimName(name) ?? throw new ArgumentException("A group needs a name.", nameof(name));
        string id;
        do
        {
            id = RandomNumberGenerator.GetHexString(12, lowercase: true);
        }
        while (Contains(id));

        _groups.Add(new RegisteredGroup(id, trimmed));
        return id;
    }

    public bool Remove(string id) => _groups.RemoveAll(g => g.Id == id) > 0;

    /// <summary>True when the group's name changed (a blank name changes nothing).</summary>
    public bool Rename(string id, string name) =>
        TrimName(name) is { } trimmed && Replace(id, g => g with { Name = trimmed });

    /// <summary>
    /// True when the group moved to <paramref name="insertIndex"/> (0…Count, counted with the group still in place;
    /// clamped). Just above or below itself it stays where it is.
    /// </summary>
    public bool Move(string id, int insertIndex)
    {
        int from = _groups.FindIndex(g => g.Id == id);
        if (from < 0)
        {
            return false;
        }

        int to = Math.Clamp(insertIndex, 0, _groups.Count);
        if (to > from)
        {
            to--; // the group itself is taken out first
        }

        if (to == from)
        {
            return false;
        }

        var group = _groups[from];
        _groups.RemoveAt(from);
        _groups.Insert(to, group);
        return true;
    }

    /// <summary>True when the group was folded or unfolded.</summary>
    public bool SetCollapsed(string id, bool collapsed) => Replace(id, g => g with { Collapsed = collapsed });

    private bool Replace(string id, Func<RegisteredGroup, RegisteredGroup> change)
    {
        int i = _groups.FindIndex(g => g.Id == id);
        if (i < 0)
        {
            return false;
        }

        var changed = change(_groups[i]);
        if (changed == _groups[i])
        {
            return false;
        }

        _groups[i] = changed;
        return true;
    }

    private static string? TrimName(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();
}
