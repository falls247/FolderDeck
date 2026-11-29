using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Paths;

namespace FolderDeck.Core.Stores;

/// <summary>Which top-level list a saved card order belongs to.</summary>
public enum CardOrderList
{
    Recent,
    Frequent,
}

/// <summary>
/// card_order.json: the drag &amp; drop orders of the cards. The top level of "最近の履歴" and
/// "よく使う項目" (normalized paths, no duplicates, at most <see cref="MaxEntries"/> per list), and
/// the folders shown in folder tabs while their sort mode is 手動 (per folder: the entry names,
/// most recently ordered folder first, capped by <see cref="MaxFolders"/>,
/// <see cref="MaxFolderEntries"/> and <see cref="MaxTotalFolderEntries"/>).
/// "登録フォルダ" keeps its order in registered_folders.json instead.
/// </summary>
public sealed class CardOrderStore : StoreBase
{
    public const string DefaultFileName = "card_order.json";
    public const int MaxEntries = 1000;

    /// <summary>Folders with a saved order; the one ordered longest ago is forgotten first.</summary>
    public const int MaxFolders = 100;

    /// <summary>Names saved for one folder (the first ones of its order).</summary>
    public const int MaxFolderEntries = 3000;

    /// <summary>
    /// Names saved for all folders together: keeps the file small (it is rewritten on every drag and
    /// encoded under the lock the UI thread reads through). The oldest folders go first; the most
    /// recently ordered one is always kept.
    /// </summary>
    public const int MaxTotalFolderEntries = 30000;

    private List<string> _recent = [];
    private List<string> _frequent = [];

    // Most recently set first. An entry is never changed in place (the save worker reads it under
    // Gate, the UI thread gets copies): a change replaces it.
    private List<FolderOrder> _folders = [];

    public CardOrderStore(string filePath, IClock clock)
        : base(filePath, clock)
    {
    }

    public IReadOnlyList<string> Get(CardOrderList list)
    {
        lock (Gate)
        {
            return ListOf(list).ToArray();
        }
    }

    /// <summary>True when <paramref name="list"/> has a saved order (cards were dragged in that tab).</summary>
    public bool HasOrder(CardOrderList list)
    {
        lock (Gate)
        {
            return ListOf(list).Count > 0;
        }
    }

    /// <summary>Forgets one list's saved order (「手動の並びをリセット」). Returns false when there was none.</summary>
    public bool Clear(CardOrderList list) => Set(list, []);

    /// <summary>The saved entry names of <paramref name="folder"/> in order (a copy; empty when none).</summary>
    public IReadOnlyList<string> GetFolder(string folder)
    {
        string key = PathTools.NormalizeOrSelf(folder);
        lock (Gate)
        {
            int i = IndexOfFolder(key);
            return i < 0 ? [] : _folders[i].Names.ToArray();
        }
    }

    /// <summary>True when cards were dragged in <paramref name="folder"/> (its order is saved).</summary>
    public bool HasFolderOrder(string folder)
    {
        string key = PathTools.NormalizeOrSelf(folder);
        lock (Gate)
        {
            return IndexOfFolder(key) >= 0;
        }
    }

    /// <summary>
    /// Replaces the order of one folder (names cleaned: no empty ones, none with a separator, no
    /// duplicates ignoring case, at most <see cref="MaxFolderEntries"/>) and makes it the most recent
    /// one; the oldest folders over the caps are dropped. An empty list removes the folder. Returns
    /// false when nothing changed (the folder then keeps its place among the recent ones).
    /// </summary>
    public bool SetFolder(string folder, IEnumerable<string> names)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return false;
        }

        string key = PathTools.NormalizeOrSelf(folder);
        var cleaned = CleanNames(names);
        lock (Gate)
        {
            int i = IndexOfFolder(key);
            if (i < 0 ? cleaned.Length == 0 : _folders[i].Names.SequenceEqual(cleaned, StringComparer.Ordinal))
            {
                return false;
            }

            var folders = new List<FolderOrder>(_folders);
            if (i >= 0)
            {
                folders.RemoveAt(i);
            }

            if (cleaned.Length > 0)
            {
                folders.Insert(0, new FolderOrder(key, cleaned));
            }

            _folders = Capped(folders);
        }

        RequestSave();
        return true;
    }

    /// <summary>Forgets one folder's saved order (「手動の並びをリセット」). Returns false when there was none.</summary>
    public bool ClearFolder(string folder) => SetFolder(folder, []);

    /// <summary>
    /// An item was renamed or moved (<paramref name="oldPath"/> → <paramref name="newPath"/>): renamed
    /// in place, it keeps its slot in its folder's saved order; when it is a folder, the saved orders
    /// of it and of the folders below it follow it (a stale order already at the new path is
    /// dropped). The fixed tabs' lists keep their paths (like the pins and the history). Returns true
    /// when anything changed.
    /// </summary>
    public bool Repath(string oldPath, string newPath)
    {
        if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath))
        {
            return false;
        }

        string from = PathTools.NormalizeOrSelf(oldPath);
        string to = PathTools.NormalizeOrSelf(newPath);
        bool changed = false;
        lock (Gate)
        {
            var folders = new List<FolderOrder>(_folders);

            // the entry in its folder's order, when renamed in place
            string parent = PathTools.ParentOf(from);
            string oldName = Path.GetFileName(from);
            string newName = Path.GetFileName(to);
            int p = PathTools.PathEquals(parent, PathTools.ParentOf(to)) && oldName.Length > 0 && newName.Length > 0
                ? IndexOfFolder(folders, parent)
                : -1;
            if (p >= 0 && Array.FindIndex(folders[p].Names, n => PathTools.Comparer.Equals(n, oldName)) is int at and >= 0
                && !string.Equals(folders[p].Names[at], newName, StringComparison.Ordinal))
            {
                var names = new List<string>(folders[p].Names.Length);
                for (int i = 0; i < folders[p].Names.Length; i++)
                {
                    string name = folders[p].Names[i];
                    if (i == at)
                    {
                        names.Add(newName);
                    }
                    else if (!PathTools.Comparer.Equals(name, newName))
                    {
                        names.Add(name); // a stale entry of the new name gives way
                    }
                }

                folders[p] = folders[p] with { Names = [.. names] };
                changed = true;
            }

            // the orders of the folder itself and of the folders below it
            var movedKeys = new HashSet<string>(PathTools.Comparer);
            var moved = new HashSet<FolderOrder>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < folders.Count; i++)
            {
                if (PathRebase.Rebase(folders[i].Path, from, to) is { } path)
                {
                    if (!string.Equals(path, folders[i].Path, StringComparison.Ordinal))
                    {
                        folders[i] = folders[i] with { Path = path };
                        changed = true;
                    }

                    movedKeys.Add(path);
                    moved.Add(folders[i]);
                }
            }

            if (movedKeys.Count > 0)
            {
                folders.RemoveAll(f => !moved.Contains(f) && movedKeys.Contains(f.Path));
            }

            if (changed)
            {
                _folders = folders;
            }
        }

        if (changed)
        {
            RequestSave();
        }

        return changed;
    }

    public override void Load()
    {
        var result = JsonFile.Load(FilePath, () => new CardOrderDocument(), d => d.Recent is not null && d.Frequent is not null, Clock);
        ApplyLoad(result);
        var recent = Clean(result.Data.Recent);
        var frequent = Clean(result.Data.Frequent);
        var folders = CleanFolders(result.Data.Folders); // not part of the check: files of earlier versions have none
        lock (Gate)
        {
            _recent = recent;
            _frequent = frequent;
            _folders = folders;
        }
    }

    /// <summary>Replaces one list (normalized, deduplicated, capped). Returns false when nothing changed.</summary>
    public bool Set(CardOrderList list, IEnumerable<string> paths)
    {
        var cleaned = Clean(paths);
        lock (Gate)
        {
            if (ListOf(list).SequenceEqual(cleaned, StringComparer.Ordinal))
            {
                return false;
            }

            if (list == CardOrderList.Recent)
            {
                _recent = cleaned;
            }
            else
            {
                _frequent = cleaned;
            }
        }

        RequestSave();
        return true;
    }

    protected override byte[] Serialize()
    {
        var doc = new CardOrderDocument
        {
            Version = 1,
            Recent = [.. _recent],
            Frequent = [.. _frequent],
            Folders = [.. _folders.Select(f => new FolderCardOrder { Path = f.Path, Names = [.. f.Names] })],
        };
        return JsonFile.Serialize(doc);
    }

    private static List<string> Clean(IEnumerable<string?>? paths)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(PathTools.Comparer);
        foreach (string? raw in paths ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string path = PathTools.NormalizeOrSelf(raw);
            if (seen.Add(path))
            {
                result.Add(path);
                if (result.Count >= MaxEntries)
                {
                    break;
                }
            }
        }

        return result;
    }

    /// <summary>Entry names: none empty, none with a separator, no duplicates ignoring case (the first wins), capped.</summary>
    private static string[] CleanNames(IEnumerable<string?>? names)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(PathTools.Comparer);
        foreach (string? name in names ?? [])
        {
            if (string.IsNullOrWhiteSpace(name) || name.Contains('\\') || name.Contains('/'))
            {
                continue;
            }

            if (seen.Add(name))
            {
                result.Add(name);
                if (result.Count >= MaxFolderEntries)
                {
                    break;
                }
            }
        }

        return [.. result];
    }

    /// <summary>The folders of a loaded file: keys normalized, the first (most recent) of a folder wins, empty ones dropped, capped.</summary>
    private static List<FolderOrder> CleanFolders(List<FolderCardOrder?>? folders)
    {
        var result = new List<FolderOrder>();
        var seen = new HashSet<string>(PathTools.Comparer);
        foreach (var folder in folders ?? [])
        {
            if (folder?.Path is not { } raw || string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string key = PathTools.NormalizeOrSelf(raw);
            var names = CleanNames(folder.Names);
            if (names.Length > 0 && seen.Add(key))
            {
                result.Add(new FolderOrder(key, names));
            }
        }

        return Capped(result);
    }

    /// <summary>Drops the oldest folders over <see cref="MaxFolders"/> and <see cref="MaxTotalFolderEntries"/> (never the most recent one).</summary>
    private static List<FolderOrder> Capped(List<FolderOrder> folders)
    {
        if (folders.Count > MaxFolders)
        {
            folders.RemoveRange(MaxFolders, folders.Count - MaxFolders);
        }

        int total = 0;
        for (int i = 0; i < folders.Count; i++)
        {
            total += folders[i].Names.Length;
            if (i > 0 && total > MaxTotalFolderEntries)
            {
                folders.RemoveRange(i, folders.Count - i);
                break;
            }
        }

        return folders;
    }

    private int IndexOfFolder(string key) => IndexOfFolder(_folders, key);

    private static int IndexOfFolder(List<FolderOrder> folders, string key) =>
        folders.FindIndex(f => PathTools.Comparer.Equals(f.Path, key));

    private List<string> ListOf(CardOrderList list) => list == CardOrderList.Recent ? _recent : _frequent;

    /// <summary>One folder's saved order (normalized path, cleaned names).</summary>
    private sealed record FolderOrder(string Path, string[] Names);
}

/// <summary>On-disk shape of card_order.json.</summary>
public sealed class CardOrderDocument
{
    public int Version { get; set; } = 1;

    public List<string?>? Recent { get; set; } = [];

    public List<string?>? Frequent { get; set; } = [];

    /// <summary>The drag orders of folders shown in folder tabs, most recently set first (absent in files of earlier versions).</summary>
    public List<FolderCardOrder?>? Folders { get; set; } = [];
}

/// <summary>On-disk shape of one folder's drag order in card_order.json.</summary>
public sealed class FolderCardOrder
{
    public string? Path { get; set; }

    public List<string?>? Names { get; set; } = [];
}
