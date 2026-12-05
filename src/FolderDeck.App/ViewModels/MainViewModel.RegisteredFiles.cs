using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.Input;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Listing;
using FolderDeck.Core.Paths;
using FolderDeck.Core.Stores;

namespace FolderDeck.ViewModels;

// ---- 登録ファイル: files opened straight from the sidebar (registered_files.json) -------------------------
//
// The section above 登録フォルダ. The store is a RegisteredFoldersStore of PathKind.File (same format as
// registered_folders.json). A row opens its file with the file's program (OpenFileAsync: the same
// confirmation for programs, the same use record as a card); it has no cascade and is not dragged.
// The order changes with the row menu's 上に移動 / 下に移動 (among the rows of the same 登録グループ). A renamed or moved folder takes the files
// under it along (ApplyRename); a file renamed by itself is not followed and shows as missing.

public sealed partial class MainViewModel
{
    /// <summary>The rows of the sidebar section 登録ファイル, in the order of registered_files.json.</summary>
    public ObservableCollection<RegisteredFileItemViewModel> RegisteredFiles { get; } = [];

    /// <summary>Sidebar section 登録ファイル: the rows of <see cref="RegisteredFiles"/>.</summary>
    public SidebarSectionViewModel FilesSection { get; }

    public bool HasNoRegisteredFiles => RegisteredFiles.Count == 0;

    public string RegisteredFilesCountText => RegisteredFiles.Count.ToString("N0");

    private RegisteredFoldersStore FilesStore => _services.Stores.Files;

    /// <summary>
    /// The rows follow the store (same order; the rows that stay keep their instances and states) and
    /// the new ones are checked. <paramref name="recheck"/> (F5) checks every file again.
    /// </summary>
    private void RefreshRegisteredFiles(bool recheck = false)
    {
        var files = FilesStore.Folders;
        var ids = files.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        for (int i = RegisteredFiles.Count - 1; i >= 0; i--)
        {
            if (!ids.Contains(RegisteredFiles[i].Id) || !PathTools.PathEquals(RegisteredFiles[i].Path, files.First(f => f.Id == RegisteredFiles[i].Id).Path))
            {
                RegisteredFiles.RemoveAt(i); // gone, or moved with its folder (the row's path is fixed)
            }
        }

        var check = new List<RegisteredFileItemViewModel>();
        for (int i = 0; i < files.Count; i++)
        {
            var entry = files[i];
            int at = IndexOfFileRow(entry.Id);
            RegisteredFileItemViewModel row;
            if (at < 0)
            {
                row = new RegisteredFileItemViewModel(entry.Id, entry.Path, _services.Icons);
                RegisteredFiles.Insert(i, row);
            }
            else
            {
                row = RegisteredFiles[at];
                if (at != i)
                {
                    RegisteredFiles.Move(at, i);
                }
            }

            if (recheck || row.State == SidebarItemState.Checking)
            {
                check.Add(row);
            }
        }

        OnPropertyChanged(nameof(HasNoRegisteredFiles));
        OnPropertyChanged(nameof(RegisteredFilesCountText));
        ArrangeRegisteredFileRows();
        foreach (var row in check)
        {
            _ = CheckRegisteredFileAsync(row);
        }
    }

    private int IndexOfFileRow(string id)
    {
        for (int i = 0; i < RegisteredFiles.Count; i++)
        {
            if (RegisteredFiles[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>A file that is gone, or does not answer within 2 s, is shown as such (as a 登録フォルダ is).</summary>
    private async Task CheckRegisteredFileAsync(RegisteredFileItemViewModel row)
    {
        try
        {
            var probe = await Existence.ProbeAsync(_services.FileSystem, row.Path, RegisteredCheckTimeout, CancellationToken.None);
            row.State = probe.State switch
            {
                ExistState.File => SidebarItemState.Ok,
                ExistState.Timeout => SidebarItemState.NoResponse,
                _ => SidebarItemState.Missing,
            };
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Existence check of {row.Path} failed", ex);
        }
    }

    /// <summary>
    /// A click on a 登録ファイル row: opens the file with its program. A row shown as missing or not
    /// responding is checked again first (the file may be back, the drive connected).
    /// </summary>
    public async Task OpenRegisteredFileAsync(RegisteredFileItemViewModel row)
    {
        if (row.IsDisabled)
        {
            await CheckRegisteredFileAsync(row);
            if (row.IsDisabled)
            {
                Message.Error(row.State == SidebarItemState.NoResponse
                    ? $"応答がありません: {row.Path}"
                    : string.Format(PathTools.MsgFileNotFound, row.Path));
                return;
            }
        }

        await OpenFileAsync(row.Path, card: null);
    }

    /// <summary>The path is a 登録ファイル already (the item menus offer 登録ファイルに追加 only for the others).</summary>
    public bool IsRegisteredFile(string path) => FilesStore.FindByPath(path) is not null;

    /// <summary>「登録ファイルに追加」 of a file's menu.</summary>
    public async Task AddToRegisteredFilesAsync(ItemRef item)
    {
        var result = await Task.Run(() => FilesStore.Register(item.Path, _services.FileSystem));
        ReportRegisterResult(result, () => RefreshRegisteredFiles());
    }

    /// <summary>The header's button: files picked in the open dialog.</summary>
    [RelayCommand]
    private async Task BrowseFiles()
    {
        Message.ClearPersistent();
        var files = View?.PickFiles();
        if (files is null || files.Count == 0)
        {
            Message.Info("ファイルは選択されませんでした。");
            return;
        }

        var summary = await Task.Run(() => FilesStore.RegisterMany(files, _services.FileSystem));
        ReportSummary(summary, extra: null, () => RefreshRegisteredFiles());
    }

    /// <summary>
    /// Items dropped on the 登録ファイル section (from Explorer, or the app's own drag once it ended:
    /// <see cref="FinishDrag"/>). Folders are ignored and counted. <paramref name="insertIndex"/>: where among
    /// <see cref="RegisteredFileRows"/> they were dropped (as a dragged row: into the group of the row above, a
    /// heading: first in that group); the files go there in their order, also those registered already. Null: the
    /// new ones go after the others, in no group.
    /// </summary>
    public async Task RegisterDroppedFilesAsync(IReadOnlyList<string> paths, int? insertIndex = null)
    {
        Message.ClearPersistent();
        var (files, folders) = await Task.Run(() =>
        {
            var found = new List<string>();
            int folderCount = 0;
            foreach (string p in paths)
            {
                if (Directory.Exists(p))
                {
                    folderCount++;
                }
                else
                {
                    found.Add(p);
                }
            }

            return (found, folderCount);
        });

        string? extra = folders > 0 ? $"フォルダ {folders} 件は無視しました。" : null;
        if (files.Count == 0)
        {
            Message.Info(extra ?? "ファイルは選択されませんでした。");
            return;
        }

        var summary = await Task.Run(() => FilesStore.RegisterMany(files, _services.FileSystem));
        if (insertIndex is int at && PlaceDropped(FilesStore, summary, at))
        {
            RefreshRegisteredFiles();
        }

        ReportSummary(summary, extra, () => RefreshRegisteredFiles());
    }

    /// <summary>Takes a file off the sidebar after a confirmation. The file itself stays.</summary>
    public void UnregisterFile(RegisteredFileItemViewModel row)
    {
        bool ok = View?.Confirm("登録を解除しますか？", "一覧から外すだけで、ファイルは削除されません。", row.Path, "登録を解除", danger: true) ?? false;
        if (!ok)
        {
            return;
        }

        if (FilesStore.Remove(row.Id))
        {
            Message.Success($"「{row.Name}」の登録を解除しました。");
        }

        RefreshRegisteredFiles();
    }

    /// <summary>
    /// A 登録ファイル row was dragged to <paramref name="insertIndex"/> of <see cref="RegisteredFileRows"/> (0…Count,
    /// counted with the row still in place; the headings count): it goes into the group of the row above the drop
    /// (<see cref="RegisteredGrouping.Drop"/>, as a 登録フォルダ row), and the new order and group are saved.
    /// </summary>
    public void MoveRegisteredFile(RegisteredFileItemViewModel row, int insertIndex) =>
        MoveRegisteredEntry(RegisteredSectionKind.Files, row.Id, insertIndex, order => FilesStore.Reorder(order));

    /// <summary>
    /// The ids of the 登録ファイル in the row's 登録グループ (none: those in no group), in the store's order:
    /// what 上に移動 / 下に移動 step through, as the rows are shown.
    /// </summary>
    private List<string> FileGroupMates(RegisteredFileItemViewModel row)
    {
        var entries = FilesStore.GroupedEntries;
        string? group = entries.FirstOrDefault(e => e.Id == row.Id).GroupId;
        return entries.Where(e => string.Equals(e.GroupId, group, StringComparison.Ordinal)).Select(e => e.Id).ToList();
    }

    /// <summary>Where the row is among the 登録ファイル of its group (for the menu's 上に移動 / 下に移動).</summary>
    public (int Index, int Count) RegisteredFilePosition(RegisteredFileItemViewModel row)
    {
        var mates = FileGroupMates(row);
        return (mates.IndexOf(row.Id), mates.Count);
    }

    /// <summary>Moves a 登録ファイル one place up (<paramref name="step"/> -1) or down (+1) within its group; saved at once.</summary>
    public void StepRegisteredFile(RegisteredFileItemViewModel row, int step)
    {
        var mates = FileGroupMates(row);
        int at = mates.IndexOf(row.Id);
        if (at < 0 || at + step < 0 || at + step >= mates.Count)
        {
            return;
        }

        // Swap with the neighbour of the same group in the whole order (rows of other groups stay where they are).
        var ids = FilesStore.Folders.Select(f => f.Id).ToList();
        int from = ids.IndexOf(row.Id);
        int to = ids.IndexOf(mates[at + step]);
        (ids[from], ids[to]) = (ids[to], ids[from]);
        if (FilesStore.Reorder(ids))
        {
            RefreshRegisteredFiles();
        }
    }
}
