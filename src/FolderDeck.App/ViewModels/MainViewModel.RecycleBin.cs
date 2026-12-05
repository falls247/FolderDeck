using FolderDeck.Core.Paths;
using FolderDeck.Core.Transfer;
using FolderDeck.Shell;

namespace FolderDeck.ViewModels;

/// <summary>
/// ごみ箱 (the PC section's row, <see cref="RecycleBinPaths.Root"/>): 「元の場所に戻す」, 「完全に削除」 and
/// 「ごみ箱を空にする」. Inside the bin the items are read-only otherwise (no rename, cut, pin, delete to
/// the bin); a folder of the bin can be opened and copied from, but its contents are never restored
/// or deleted one by one (only the deleted item as a whole).
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>A deleted item itself, listed at the top of ごみ箱 (not what lies inside a deleted folder), usable now.</summary>
    public static bool IsBinItem(ItemRef item) =>
        item.Context is ItemContext.InnerCard or ItemContext.Row
        && !item.IsDisabled && item.Card?.IsDisabled != true
        && RecycleBinPaths.IsTopItem(item.Path);

    /// <summary>
    /// 「元の場所に戻す」: moves the deleted items back where they were (an original folder that is gone
    /// is made again). An item whose place is taken stays in the bin and the message line says so.
    /// One step of the app's undo history (Ctrl+Z recycles them again).
    /// </summary>
    public async Task RestoreFromBinAsync(IReadOnlyList<ItemRef> items)
    {
        if (items.Count == 0 || !items.All(IsBinItem))
        {
            Message.Info("元の場所に戻せるのは、ごみ箱の一覧の項目だけです。");
            return;
        }

        var entries = new List<BinEntry>();
        foreach (var item in items)
        {
            if (_services.RecycleBin.InfoOf(item.Path) is { } info)
            {
                entries.Add(new BinEntry(info.Original, info.BinPath));
            }
        }

        if (entries.Count == 0)
        {
            Message.Info("ごみ箱の項目が見つかりません。一覧を更新してください。");
            return;
        }

        using var op = TryBeginFileOp();
        if (op is null)
        {
            return;
        }

        RestoreResult result;
        var cards = items.Select(i => i.Card).OfType<CardViewModel>().ToList();
        try
        {
            foreach (var card in cards)
            {
                card.IsBusy = true;
            }

            result = await RecycleBin.RestoreAsync(entries, View?.WindowHandle ?? 0, createFolders: true);
        }
        finally
        {
            foreach (var card in cards)
            {
                card.IsBusy = false;
            }

            op.Dispose();
        }

        RecordFileOp(FileOpStep.Restored(result.Restored), changed: result.Restored.Count > 0);
        int done = result.Restored.Count;
        if (result.Error is { } error)
        {
            Message.Warning(done > 0 ? $"{done:N0} 個を元の場所に戻しました。{error}。" : $"元の場所に戻せませんでした：{error}。");
        }
        else if (result.Canceled)
        {
            Message.Info(done > 0 ? $"{done:N0} 個を元の場所に戻しました（途中で取り消しました）。" : "元の場所に戻すのを取り消しました。");
        }
        else if (done == 1)
        {
            Message.Success($"「{PathTools.DisplayName(result.Restored[0].Original)}」を {PathTools.ParentOf(result.Restored[0].Original)} に戻しました。");
        }
        else
        {
            Message.Success($"{done:N0} 個を元の場所に戻しました。");
        }

        await ReloadAfterFileChangeAsync();
    }

    /// <summary>
    /// 「完全に削除」 (also the Delete key in ごみ箱): after a confirmation that says it cannot be undone,
    /// deletes the deleted items for good. Not on the app's undo history (nothing can bring them back).
    /// </summary>
    public async Task DeleteForeverAsync(IReadOnlyList<ItemRef> items)
    {
        if (items.Count == 0 || !items.All(IsBinItem))
        {
            Message.Info("完全に削除できるのは、ごみ箱の一覧の項目だけです（ごみ箱の中のフォルダの項目は削除できません）。");
            return;
        }

        if (_fileOpBusy)
        {
            Message.Info("前の操作が終わってから実行してください。");
            return;
        }

        int n = items.Count;
        string body = (n == 1 ? $"「{items[0].Name}」を完全に削除します。" : $"{n:N0} 個の項目を完全に削除します。")
            + "\nこの操作は元に戻せません。";
        string paths = string.Join("\n", items.Take(DeleteConfirmPathLimit).Select(i => _services.RecycleBin.InfoOf(i.Path)?.Original ?? i.Name));
        if (n > DeleteConfirmPathLimit)
        {
            paths += $"\n…ほか {n - DeleteConfirmPathLimit:N0} 個";
        }

        if (View?.Confirm("完全に削除しますか？", body, paths, "完全に削除", danger: true) != true)
        {
            return;
        }

        using var op = TryBeginFileOp();
        if (op is null)
        {
            return;
        }

        IReadOnlyList<string> gone;
        try
        {
            gone = await RecycleBin.DeleteForeverAsync(items.Select(i => i.Path).ToList(), View?.WindowHandle ?? 0);
        }
        finally
        {
            op.Dispose();
        }

        if (gone.Count == n)
        {
            Message.Success(n == 1 ? $"「{items[0].Name}」を完全に削除しました。" : $"{n:N0} 個の項目を完全に削除しました。");
        }
        else
        {
            Message.Warning(gone.Count == 0 ? "完全に削除できませんでした。" : $"{n:N0} 個のうち {gone.Count:N0} 個を完全に削除しました。");
        }

        await ReloadAfterFileChangeAsync();
    }

    /// <summary>「ごみ箱を空にする」: every drive's Recycle Bin, after a confirmation that says it cannot be undone.</summary>
    public async Task EmptyRecycleBinAsync()
    {
        if (_fileOpBusy)
        {
            Message.Info("前の操作が終わってから実行してください。");
            return;
        }

        if (View?.Confirm("ごみ箱を空にしますか？", "すべてのドライブのごみ箱の項目を完全に削除します。\nこの操作は元に戻せません。", null, "ごみ箱を空にする", danger: true) != true)
        {
            return;
        }

        using var op = TryBeginFileOp();
        if (op is null)
        {
            return;
        }

        string? error;
        try
        {
            error = await RecycleBin.EmptyAsync(View?.WindowHandle ?? 0);
        }
        finally
        {
            op.Dispose();
        }

        if (error is null)
        {
            Message.Success("ごみ箱を空にしました。");
        }
        else
        {
            Message.Warning($"ごみ箱を空にできませんでした：{error}。");
        }

        await ReloadAfterFileChangeAsync();
    }
}
