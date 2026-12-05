using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Layout;
using FolderDeck.Core.Ordering;
using FolderDeck.Core.Paths;
using FolderDeck.Core.Transfer;
using FolderDeck.Shell;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

/// <summary>
/// The app's own right-click menu (§11), shared by cards, overlay rows, flyout rows, headers and
/// sidebar rows. The entries of an item are built once (<see cref="MenuEntry"/>) and shown either as
/// a WPF menu or, with the setting 「Windows のメニュー」, on top of Explorer's own menu. The blank
/// area of the item list gets the menu of the folder shown the same way (on top of Explorer's
/// background menu of that folder).
/// </summary>
public sealed class ContextMenuFactory
{
    private readonly MainViewModel _vm;

    public ContextMenuFactory(MainViewModel vm)
    {
        _vm = vm;
    }

    /// <summary>Raised when a menu opens / closes (the cascade stays open meanwhile, §9.6 rule 8).</summary>
    public event Action? MenuOpened;

    public event Action? MenuClosed;

    /// <summary>Called before a menu command runs that leaves the cascade (open, navigate…).</summary>
    public Action? BeforeNavigate { get; set; }

    /// <summary>名前の変更 of a card: the window opens the card's edit box (F2 does the same).</summary>
    public Action<CardViewModel>? RenameRequested { get; set; }

    /// <summary>新しいフォルダー of the blank area: the window creates it and opens its edit box (Ctrl+Shift+N does the same).</summary>
    public Action? NewFolderRequested { get; set; }

    /// <summary>クリップボードの画像を保存 of the blank area, with the folder it saves into: the window saves it and opens its edit box (Ctrl + S does the same).</summary>
    public Action<string>? SaveClipboardImageRequested { get; set; }

    /// <summary>
    /// Explorer's own menu opens (true) or has closed (false). True is raised synchronously, before
    /// the menu is built: from the Click of 「その他のメニュー（Windows）」, or, with the setting
    /// 「Windows のメニュー」, from the right click itself (<see cref="Show"/>). False follows every
    /// outcome (also a menu that never showed or timed out), before the result is acted on (also
    /// before a picked app entry runs or the WPF menu is shown instead).
    /// </summary>
    public event Action<bool>? NativeMenuChanged;

    /// <summary>Explorer menus asked for and not finished yet (normally 0 or 1).</summary>
    private int _nativeMenus;

    /// <summary>How long a path whose Explorer menu timed out gets the WPF menu directly (「Windows のメニュー」).</summary>
    private static readonly TimeSpan TimedOutSkip = TimeSpan.FromMinutes(5);

    /// <summary>Paths whose Explorer menu timed out, with Environment.TickCount64 at the timeout (UI thread only).</summary>
    private readonly Dictionary<string, long> _timedOut = new(PathTools.Comparer);

    /// <summary>
    /// As <see cref="_timedOut"/>, for folders whose background menu timed out. Kept apart: the item
    /// menu of a folder and its background menu are built by different extensions (Directory and
    /// Directory\Background), so one timing out says nothing about the other.
    /// </summary>
    private readonly Dictionary<string, long> _timedOutBackground = new(PathTools.Comparer);

    /// <summary>
    /// The menu of one item, or with <paramref name="group"/> (more than one item: the selection the
    /// clicked item is part of, in display order) the short menu of the whole group: 切り取り,
    /// コピー, パスをコピー, 「…で開く」 (for the folder they are in) and 削除. The caller decides the
    /// group (cascade rows and headers have none).
    /// With the setting 「Windows のメニュー」 an item Explorer's menu can be shown for gets that menu
    /// with these entries on top (built off the UI thread; the cascade is frozen meanwhile).
    /// <paramref name="keyPoint"/>: opened from the keyboard (Shift+F10, the Apps key), the menu's
    /// corner in <paramref name="target"/>'s coordinates instead of the pointer, which may be anywhere.
    /// </summary>
    public void Show(ItemRef item, FrameworkElement target, IReadOnlyList<ItemRef>? group = null, Point? keyPoint = null)
    {
        // Where Explorer's menu will appear, and whether it gets the extended entries: read now, at
        // the right click, not when its item is clicked.
        var at = NativeMenuPoint.Capture(target, keyPoint);
        var entries = group is { Count: > 1 }
            ? GroupEntries(group, out var nativePaths, out bool nativeEnabled)
            : ItemEntries(item, out nativePaths, out nativeEnabled);
        ShowEntries(entries, target, at, nativePaths, nativeEnabled, keyPoint: keyPoint);
    }

    /// <summary>
    /// The entries of one item. <paramref name="nativePaths"/>: what Explorer's menu is for (null
    /// for a drive: its menu would offer フォーマット); <paramref name="nativeEnabled"/>: whether it
    /// can be shown (a usable item that is not a root).
    /// </summary>
    private List<MenuEntry> ItemEntries(ItemRef item, out IReadOnlyList<string>? nativePaths, out bool nativeEnabled)
    {
        var card = item.Card;

        // The 登録フォルダ row of the sidebar this menu is for (null for cards, rows and headers).
        var registered = item.Context == ItemContext.Sidebar ? _vm.FindRegistered(item.Path) : null;
        bool disabled = card?.IsDisabled == true || registered?.IsDisabled == true || item.IsDisabled;

        // A drive of the PC section: open, Explorer, copy the path, register. A drive is not pinned,
        // deleted or unregistered. One that is not connected can still be shown in Explorer (which
        // offers to reconnect it) and have its path copied; only opening it here is off.
        bool drive = item.Context == ItemContext.Drive;
        bool topCard = card?.IsTopLevel == true;

        // ネットワーク and a computer (\\server) are places, not folders: nothing is copied, pasted,
        // registered or opened in a terminal there; ネットワーク has no path to copy either.
        bool network = NetworkPaths.IsVirtual(item.Path);

        // ごみ箱 (the PC section's row) and everything in it: read-only but for 元の場所に戻す and
        // 完全に削除 of a deleted item itself; no pin, registration, terminal or Explorer's menu
        // (whose 削除 / 名前の変更 on a $R file would go around these rules).
        bool binRoot = RecycleBinPaths.IsRoot(item.Path);
        bool inBin = RecycleBinPaths.IsInBin(item.Path);
        var entries = new List<MenuEntry>();

        // The keys act on the selection: shown only when this card is the whole of it (a right click
        // on another item clears the selection first; a cascade row or sidebar row is never selected,
        // but a details row's preview carries the tab's own card, maybe one of several selected).
        bool keys = card is not null && _vm.HasTab
            && _vm.ActivePane.Selection is { Count: 1 } selection && selection.Contains(card.Path);

        // The default entry of Explorer's menu (in place of the shell's open).
        entries.Add(new("開く", OpenGlyph, !disabled, () =>
        {
            BeforeNavigate?.Invoke();
            _ = card is not null ? _vm.ActivateCardAsync(card) : _vm.OpenItemAsync(item);
        }, IsDefault: true, Keys: keys ? ShortcutId.Open : null));
        entries.Add(new("エクスプローラーで表示", ExplorerGlyph, !disabled || drive, () => _ = _vm.ShowInExplorerAsync(item)));
        if (!NetworkPaths.IsRoot(item.Path) && !binRoot)
        {
            entries.Add(new("パスをコピー", CopyGlyph, !disabled || drive, () => _vm.CopyPath(item)));
        }

        if (!network && !binRoot)
        {
            AddClipboardEntries(entries, [item], item, keys: keys);
        }

        if (card is not null && _vm.IsShownCard(card))
        {
            entries.Add(TypeSelectEntry());
            AddDuplicateEntries(entries, card.Kind == CardKind.File && !disabled ? [card.Path] : null);
        }

        // 「…で開く」 as on the blank area (in the details view nearly every right click lands on a
        // row): a folder (also a drive row, a registered folder, a flyout header) opens in itself, a
        // file in the folder it is in. Not for an item that cannot be used now (missing, no answer, a
        // drive that is not connected): the program would only fail.
        string openInFolder = item.IsFolder ? item.Path : PathTools.ParentOf(item.Path);
        if (!disabled && !network && !inBin && openInFolder.Length > 0)
        {
            AddOpenInEntries(entries, openInFolder);
        }

        bool pinned = _vm.IsPinned(item.Path);
        bool canRegister = item.IsFolder && !network && !inBin && item.Context != ItemContext.Sidebar && !_vm.IsRegistered(item.Path);

        // A file (a card, a row of a list, a cascade row) that is not a 登録ファイル yet.
        bool canRegisterFile = !item.IsFolder && !drive && !network && !inBin && item.Context != ItemContext.Sidebar && !_vm.IsRegisteredFile(item.Path);
        if ((!drive && !inBin) || canRegister || canRegisterFile)
        {
            entries.Add(MenuEntry.Separator);
        }

        if (!drive && !inBin)
        {
            entries.Add(new(pinned ? "ピン留めを外す" : "ピン留めする", pinned ? UnpinGlyph : PinGlyph, !disabled, () => _vm.TogglePin(item)));
        }

        if (canRegister)
        {
            // Any folder that is not on the sidebar yet (a card of 最近の履歴 / よく使う項目, a card or
            // row inside a folder, a flyout header) can be put there.
            entries.Add(new("登録フォルダに追加", AddGlyph, !disabled, () => _ = _vm.AddToRegisteredAsync(item)));
        }

        if (canRegisterFile)
        {
            entries.Add(new("登録ファイルに追加", AddGlyph, !disabled, () => _ = _vm.AddToRegisteredFilesAsync(item)));
        }

        if (MainViewModel.CanDelete(item))
        {
            entries.Add(MenuEntry.Separator);
            entries.Add(new("削除（ごみ箱へ移動）", DeleteGlyph, true, () =>
            {
                BeforeNavigate?.Invoke(); // the confirmation and the reload replace the cascade
                _ = _vm.DeleteAsync([item]);
            }, Keys: keys ? ShortcutId.Delete : null));

            // Only a card of the tab has an edit box (not a row of the cascade).
            if (card is not null && MainViewModel.CanRename(item))
            {
                entries.Add(new("名前の変更", RenameGlyph, true, () =>
                {
                    BeforeNavigate?.Invoke(); // the edit box needs the items uncovered
                    RenameRequested?.Invoke(card);
                }, Keys: keys ? ShortcutId.Rename : null));
            }
        }

        if (MainViewModel.IsBinItem(item))
        {
            AddBinEntries(entries, [item], keys);
        }

        if (binRoot)
        {
            entries.Add(MenuEntry.Separator);
            entries.Add(EmptyBinEntry());
        }

        if (registered is not null)
        {
            // Also for a missing folder: that is how it gets off the sidebar.
            entries.Add(MenuEntry.Separator);
            entries.Add(MoveToGroupEntry(RegisteredSectionKind.Folders, registered.Id));
            entries.Add(new("登録を解除", RemoveGlyph, true, () =>
            {
                BeforeNavigate?.Invoke();
                _vm.Unregister(registered);
            }));
        }

        if (topCard && card is not null)
        {
            switch (card.OwnerTab)
            {
                case TabKind.Recent:
                    entries.Add(MenuEntry.Separator);
                    entries.Add(new("履歴から外す", RemoveGlyph, true, () => _vm.ExcludeFromRecent(card)));
                    break;
                case TabKind.Frequent when !pinned:
                    entries.Add(MenuEntry.Separator);
                    entries.Add(new("一覧から外す", RemoveGlyph, true, () => _vm.RemoveFromFrequent(card)));
                    break;
            }
        }

        // Not on a drive row: a drive's menu would offer フォーマット.
        nativePaths = drive || inBin ? null : [item.Path];
        nativeEnabled = !disabled && TransferRules.IsTransferable(item.Path);
        return entries;
    }

    /// <summary>
    /// Several selected items: only what applies to all of them at once (切り取り, コピー, パスをコピー,
    /// 「…で開く」 for the one folder they are in, 削除). No default entry: Explorer's menu keeps the
    /// shell's open (the app cannot open several).
    /// </summary>
    private List<MenuEntry> GroupEntries(IReadOnlyList<ItemRef> group, out IReadOnlyList<string>? nativePaths, out bool nativeEnabled)
    {
        var entries = new List<MenuEntry>();
        AddClipboardEntries(entries, group, pasteItem: null, separator: false, keys: true); // the group is the selection
        entries.Add(new("パスをコピー", CopyGlyph, true, () => _vm.CopyPaths(group)));
        entries.Add(TypeSelectEntry());
        AddDuplicateEntries(entries, [.. group.Where(i => !i.IsFolder).Select(i => i.Path)]);

        // 「…で開く」 for the folder the selection is in (always one inside a folder tab; the cards
        // of 最近の履歴 / よく使う項目 may be in several, then there is none to offer), as for one
        // file. Not when an item of it cannot be used now (as for one item).
        bool inBin = group.Any(i => RecycleBinPaths.IsInBin(i.Path));
        if (!inBin && OneParentOf(group) is { } parent)
        {
            AddOpenInEntries(entries, parent);
        }

        if (group.All(MainViewModel.IsBinItem))
        {
            AddBinEntries(entries, group, keys: true);
        }

        if (group.All(MainViewModel.CanDelete))
        {
            // One confirmation and one Recycle Bin operation for the whole selection.
            entries.Add(MenuEntry.Separator);
            entries.Add(new("削除（ごみ箱へ移動）", DeleteGlyph, true, () =>
            {
                BeforeNavigate?.Invoke(); // the confirmation and the reload replace the cascade
                _ = _vm.DeleteAsync(group);
            }, Keys: ShortcutId.Delete));
        }

        // Explorer's menu of the whole selection (one menu for every item, as with a selection in
        // Explorer): only when every item is usable and not a root.
        nativePaths = inBin ? null : group.Select(i => i.Path).ToList();
        nativeEnabled = group.All(MainViewModel.CanCopy);
        return entries;
    }

    /// <summary>元の場所に戻す and 完全に削除 of deleted items (the top of ごみ箱). <paramref name="keys"/>: they are the selection (Delete deletes them for good).</summary>
    private void AddBinEntries(List<MenuEntry> entries, IReadOnlyList<ItemRef> items, bool keys)
    {
        entries.Add(MenuEntry.Separator);
        entries.Add(new("元の場所に戻す", RestoreGlyph, !_vm.IsFileOperationRunning, () =>
        {
            BeforeNavigate?.Invoke(); // the reload replaces the cascade
            _ = _vm.RestoreFromBinAsync(items);
        }));
        entries.Add(new("完全に削除", DeleteGlyph, !_vm.IsFileOperationRunning, () =>
        {
            BeforeNavigate?.Invoke(); // the confirmation and the reload replace the cascade
            _ = _vm.DeleteForeverAsync(items);
        }, Keys: keys ? ShortcutId.Delete : null));
    }

    /// <summary>ごみ箱を空にする (after its own confirmation).</summary>
    private MenuEntry EmptyBinEntry() => new("ごみ箱を空にする", DeleteGlyph, !_vm.IsFileOperationRunning, () =>
    {
        BeforeNavigate?.Invoke();
        _ = _vm.EmptyRecycleBinAsync();
    });

    /// <summary>
    /// The one folder every item of <paramref name="group"/> is in, or null when they are in several,
    /// one is at a root (no folder above it) or one cannot be used now (missing, no answer).
    /// </summary>
    private static string? OneParentOf(IReadOnlyList<ItemRef> group)
    {
        string? parent = null;
        foreach (var item in group)
        {
            if (item.IsDisabled || item.Card?.IsDisabled == true)
            {
                return null;
            }

            string folder = PathTools.ParentOf(item.Path);
            if (folder.Length == 0 || (parent is not null && !PathTools.PathEquals(parent, folder)))
            {
                return null;
            }

            parent ??= folder;
        }

        return parent;
    }

    /// <summary>
    /// Explorer's menu with the entries on top when the setting asks for it and the items allow it;
    /// else the WPF menu (with 「その他のメニュー（Windows）」 last in the app's mode only). With
    /// <paramref name="background"/> Explorer's menu is the background menu of the one folder in
    /// <paramref name="nativePaths"/> (the blank area), not the menu of those items.
    /// </summary>
    private void ShowEntries(
        List<MenuEntry> entries, FrameworkElement target, NativeMenuPoint at, IReadOnlyList<string>? nativePaths, bool nativeEnabled,
        bool background = false, Point? keyPoint = null)
    {
        bool windowsMenu = _vm.UsesWindowsItemMenu;
        if (nativePaths is not null && nativeEnabled && windowsMenu && !TimedOutRecently(nativePaths, background))
        {
            if (_nativeMenus > 0)
            {
                // A second right click while Explorer's menu is being built: the shell would answer
                // 「別のメニューを表示中」 and the WPF menu would open on top of the native one.
                return;
            }

            _ = ShowNativeAsync(nativePaths, at, entries, target, background);
            return;
        }

        var menu = Render(entries, target, keyPoint);
        if (nativePaths is not null && !windowsMenu)
        {
            AddNativeItem(menu, nativePaths, nativeEnabled, at, background);
        }

        Open(menu);
    }

    /// <summary>
    /// The WPF menu of <paramref name="entries"/> (IsDefault is not shown there), submenus included:
    /// at the pointer, or with <paramref name="keyPoint"/> at that point of <paramref name="target"/>.
    /// </summary>
    private static ContextMenu Render(IReadOnlyList<MenuEntry> entries, FrameworkElement target, Point? keyPoint = null)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.MousePoint };
        if (keyPoint is { } point)
        {
            menu.Placement = PlacementMode.Relative;
            menu.HorizontalOffset = point.X;
            menu.VerticalOffset = point.Y;
        }

        foreach (var entry in entries)
        {
            menu.Items.Add(RenderEntry(entry));
        }

        return menu;
    }

    private static object RenderEntry(MenuEntry entry)
    {
        if (entry.IsSeparator)
        {
            return new Separator();
        }

        if (!entry.IsSubmenu)
        {
            var item = Item(entry.Header!, entry.Glyph, entry.Enabled, entry.Action!);
            if (entry.Keys is { } keys)
            {
                item.InputGestureText = ShortcutCatalog.MainKeysOf(keys);
            }

            if (entry.Checked is { } isChecked)
            {
                item.IsCheckable = true; // UI Automation: Toggle (as the toolbar's sort menu)
                item.IsChecked = isChecked;
            }

            return item;
        }

        // No Click here: Click bubbles, a child's would run it too. The template shows ▶ and the submenu.
        var parent = new MenuItem { Header = entry.Header, Tag = entry.Glyph, IsEnabled = entry.Enabled };
        foreach (var child in entry.Children!)
        {
            parent.Items.Add(RenderEntry(child));
        }

        return parent;
    }

    /// <summary>
    /// The entries depth first for Explorer's menu, each with the index of the submenu entry it is in
    /// (-1: the top). <see cref="ShellMenuResult.AppIndex"/> counts in this list.
    /// </summary>
    private static List<(MenuEntry Entry, int Parent)> Flatten(IReadOnlyList<MenuEntry> entries)
    {
        var flat = new List<(MenuEntry Entry, int Parent)>();
        void Add(IReadOnlyList<MenuEntry> list, int parent)
        {
            foreach (var entry in list)
            {
                int index = flat.Count;
                flat.Add((entry, parent));
                if (entry.IsSubmenu)
                {
                    Add(entry.Children!, index);
                }
            }
        }

        Add(entries, -1);
        return flat;
    }

    /// <summary>
    /// The menu of the blank area of the item list: the menu of the folder shown, as Explorer's
    /// blank area. 貼り付け (into that folder), クリップボードの画像を保存 (a PNG file in it),
    /// 新しいフォルダー, 元に戻す（…） / やり直し（…） (the app's own history, Ctrl+Z / Ctrl+Y; only when
    /// there is something to undo / redo, also without a folder on screen), 並べ替え ▶ (the shown tab's sort mode) and 最新の情報に更新, then エクスプローラーで表示,
    /// パスをコピー and 登録フォルダに追加 for the folder itself, and Explorer's background menu of it
    /// (新規作成, プロパティ…): last as 「その他のメニュー（Windows）」, or with the setting
    /// 「Windows のメニュー」 below these entries. Without a folder on screen (the top lists, while it
    /// loads, a failed load) only 貼り付け (off), 並べ替え and 最新の情報に更新, in the WPF menu.
    /// <paramref name="keyPoint"/>: opened from the keyboard, as in <see cref="Show"/>.
    /// </summary>
    public void ShowBlank(FrameworkElement target, Point? keyPoint = null)
    {
        var at = NativeMenuPoint.Capture(target, keyPoint);
        var entries = BlankEntries(out var nativePaths);
        ShowEntries(entries, target, at, nativePaths, nativeEnabled: nativePaths is not null, background: true, keyPoint: keyPoint);
    }

    /// <summary>
    /// The entries of the blank area. <paramref name="nativePaths"/>: the folder shown, whose
    /// background menu Explorer's menu is (null without one). No default entry: a background has none.
    /// The actions keep the folder of the right click (RunEntry may run them after the menu closed).
    /// </summary>
    private List<MenuEntry> BlankEntries(out IReadOnlyList<string>? nativePaths)
    {
        string? folder = _vm.PasteFolderOf(null);
        var entries = new List<MenuEntry>
        {
            new("貼り付け", PasteGlyph, _vm.CanPaste(folder), () =>
            {
                BeforeNavigate?.Invoke(); // the transfer reloads the list
                _vm.LeaveDuplicates(); // as Ctrl + V
                _ = _vm.PasteAsync(folder!);
            }, Keys: ShortcutId.Paste), // the folder of Ctrl + V too (PasteFolderOf(null))
        };

        var shown = _vm.ShownFolderItem();
        if (shown is not null)
        {
            // Beside 貼り付け: the other way to put what the clipboard holds into the folder. The
            // folder is the one of the right click (shown.Path, the same as Ctrl + S's PasteFolderOf(null)).
            entries.Add(new("クリップボードの画像を保存", ImageGlyph, _vm.CanSaveClipboardImage(folder), () =>
            {
                BeforeNavigate?.Invoke(); // the reload replaces the cascade
                SaveClipboardImageRequested?.Invoke(folder!);
            }, Keys: ShortcutId.SaveClipboardImage));

            // Explorer's Ctrl+Shift+N: the new folder opens its edit box (the shell's 新規作成 cannot,
            // without a view of its own to edit in).
            entries.Add(new("新しいフォルダー", NewFolderGlyph, !_vm.IsFileOperationRunning, () =>
            {
                BeforeNavigate?.Invoke(); // the reload replaces the cascade
                NewFolderRequested?.Invoke();
            }, Keys: ShortcutId.NewFolder));
        }

        // Ctrl+Z / Ctrl+Y: the app's own history (app-wide, so also beside a top list); absent when empty.
        // The step named in the label is kept: RunEntry may run the action later (Explorer's menu
        // takes a while), and a step recorded meanwhile must not be the one reversed.
        if (_vm.NextUndoStep is { } undo)
        {
            entries.Add(new($"元に戻す（{undo.Label}）", UndoGlyph, !_vm.IsFileOperationRunning, () =>
            {
                BeforeNavigate?.Invoke(); // the reload replaces the cascade
                _vm.LeaveDuplicates(); // as Ctrl + Z
                _ = _vm.UndoAsync(undo);
            }, Keys: ShortcutId.Undo));
        }

        if (_vm.NextRedoStep is { } redo)
        {
            entries.Add(new($"やり直し（{redo.Label}）", RedoGlyph, !_vm.IsFileOperationRunning, () =>
            {
                BeforeNavigate?.Invoke();
                _vm.LeaveDuplicates(); // as Ctrl + Y
                _ = _vm.RedoAsync(redo);
            }, Keys: ShortcutId.Redo));
        }

        entries.Add(MenuEntry.Separator);
        entries.Add(SortEntry());
        entries.Add(GroupEntry());
        entries.Add(TypeSelectEntry());
        AddDuplicateEntries(entries, files: null);
        entries.Add(new("最新の情報に更新", RefreshGlyph, true, () => _vm.RefreshCommand.Execute(null), Keys: ShortcutId.Refresh));
        AddPaneEntries(entries);

        if (_vm.HasTab && _vm.ActivePane.IsRecycleBinPlace)
        {
            entries.Add(MenuEntry.Separator);
            entries.Add(EmptyBinEntry());
        }

        if (shown is not null)
        {
            entries.Add(MenuEntry.Separator);
            entries.Add(new("エクスプローラーで表示", ExplorerGlyph, true, () => _ = _vm.ShowInExplorerAsync(shown)));
            entries.Add(new("パスをコピー", CopyGlyph, true, () => _vm.CopyPath(shown)));
            if (!_vm.IsRegistered(shown.Path))
            {
                entries.Add(new("登録フォルダに追加", AddGlyph, true, () => _ = _vm.AddToRegisteredAsync(shown)));
            }

            AddOpenInEntries(entries, shown.Path);
        }

        nativePaths = shown is null ? null : [shown.Path];
        return entries;
    }

    /// <summary>An empty pane of a group (the press made it the active one): only its pane entries.</summary>
    public void ShowEmptyPane(FrameworkElement target)
    {
        var entries = new List<MenuEntry>();
        AddPaneEntries(entries);
        if (entries.Count > 0 && ReferenceEquals(entries[0], MenuEntry.Separator))
        {
            entries.RemoveAt(0);
        }

        Open(Render(entries, target));
    }

    /// <summary>
    /// The menu of a 登録ファイル row of the sidebar: 開く, エクスプローラーで表示, パスをコピー, 上に移動 / 下に移動,
    /// 登録の解除 (also for a missing file: that is how it gets off the sidebar), 登録グループへ移動 ▶.
    /// </summary>
    public void ShowRegisteredFile(RegisteredFileItemViewModel row, FrameworkElement target)
    {
        var (index, count) = _vm.RegisteredFilePosition(row);
        var item = row.ToItemRef();
        var entries = new List<MenuEntry>
        {
            new("開く", OpenGlyph, true, () => _ = _vm.OpenRegisteredFileAsync(row), IsDefault: true),
            new("エクスプローラーで表示", ExplorerGlyph, !row.IsDisabled, () => _ = _vm.ShowInExplorerAsync(item)),
            new("パスをコピー", CopyGlyph, true, () => _vm.CopyPath(item)),
            MenuEntry.Separator,
            new("上に移動", MoveUpGlyph, index > 0, () => _vm.StepRegisteredFile(row, -1)),
            new("下に移動", MoveDownGlyph, index >= 0 && index < count - 1, () => _vm.StepRegisteredFile(row, +1)),
            MenuEntry.Separator,
            new("登録の解除", RemoveGlyph, true, () => _vm.UnregisterFile(row)),
            MenuEntry.Separator,
            MoveToGroupEntry(RegisteredSectionKind.Files, row.Id),
        };
        Open(Render(entries, target));
    }

    /// <summary>
    /// The menu of a 登録ペイン row of the sidebar: 開く, 現在のペインで上書き (a group on screen and 自動記録
    /// off), 現在のグループを閉じる (its group is open), 名前の変更, 削除.
    /// </summary>
    public void ShowRegisteredPane(RegisteredPaneItemViewModel row, FrameworkElement target)
    {
        var entries = new List<MenuEntry>
        {
            new("開く", OpenGlyph, true, () => _ = _vm.OpenRegisteredPaneAsync(row)),
            new("現在のペインで上書き", SaveGlyph, _vm.CanOverwriteRegisteredPane(row), () => _vm.OverwriteRegisteredPane(row)),
            new("現在のグループを閉じる", ClosePaneGlyph, _vm.HasOpenGroup(row), () => _ = _vm.CloseGroupOfAsync(row)),
            MenuEntry.Separator,
            new("名前の変更", RenameGlyph, true, () => _vm.RenameRegisteredPane(row)),
            new("削除", DeleteGlyph, true, () => _vm.DeleteRegisteredPane(row)),
            MenuEntry.Separator,
            MoveToGroupEntry(RegisteredSectionKind.Panes, row.Id),
        };
        Open(Render(entries, target));
    }

    /// <summary>
    /// The menu of a section's header or blank area (<paramref name="group"/> null): 登録グループ追加, 登録グループ削除 ▶
    /// (each group). Of a 登録グループ heading: 登録グループ追加, グループを上に移動 / 下に移動, 名前の変更, 登録グループ削除 (that group).
    /// </summary>
    public void ShowRegisteredGroups(RegisteredSectionKind kind, SidebarGroupViewModel? group, FrameworkElement target)
    {
        var entries = new List<MenuEntry> { new("登録グループ追加", AddGlyph, true, () => _vm.AddRegisteredGroup(kind)) };
        if (group is not null)
        {
            var (index, count) = _vm.RegisteredGroupPosition(group);
            entries.Add(new("グループを上に移動", MoveUpGlyph, index > 0, () => _vm.StepRegisteredGroup(group, -1)));
            entries.Add(new("グループを下に移動", MoveDownGlyph, index >= 0 && index < count - 1, () => _vm.StepRegisteredGroup(group, +1)));
            entries.Add(new("名前の変更", RenameGlyph, true, () => _vm.RenameRegisteredGroup(group)));
            entries.Add(new("登録グループ削除", DeleteGlyph, true, () => _vm.DeleteRegisteredGroup(group)));
        }
        else
        {
            var children = _vm.RegisteredGroupsOf(kind)
                .Select(g => new MenuEntry(g.Name, FolderGlyph, true, () => _vm.DeleteRegisteredGroup(g)))
                .ToList();
            entries.Add(new("登録グループ削除", DeleteGlyph, children.Count > 0, null, Children: children));
        }

        Open(Render(entries, target));
    }

    /// <summary>
    /// 「登録グループへ移動」 ▶ of a 登録フォルダ / 登録ペイン row: each group of its section (a check at the one it
    /// is in), 新しいグループ… (adds one and puts the row in it), グループから外す.
    /// </summary>
    private MenuEntry MoveToGroupEntry(RegisteredSectionKind kind, string entryId)
    {
        string? current = _vm.RegisteredGroupIdOf(kind, entryId);
        var children = new List<MenuEntry>();
        foreach (var group in _vm.RegisteredGroupsOf(kind))
        {
            string id = group.Id;
            children.Add(new(group.Name, id == current ? CheckGlyph : FolderGlyph, id != current, () => _vm.MoveToRegisteredGroup(kind, entryId, id)));
        }

        if (children.Count > 0)
        {
            children.Add(MenuEntry.Separator);
        }

        children.Add(new("新しいグループ…", AddGlyph, true, () => _vm.AddRegisteredGroup(kind, entryId)));
        children.Add(new("グループから外す", RemoveGlyph, current is not null, () => _vm.MoveToRegisteredGroup(kind, entryId, null)));
        return new("登録グループへ移動", FolderGlyph, true, null, Children: children);
    }

    /// <summary>
    /// The pane entries of the blank area: 「左右に分割」 / 「上下に分割」 of the pane of the right click
    /// (it is the active one: the press made it so; any pane, the new half is empty), and 「ペインを閉じる」
    /// while a group is on screen (the tab stays on the strip unless the setting closes it). For that
    /// pane only (RunEntry may run the action after the menu closed).
    /// </summary>
    private void AddPaneEntries(List<MenuEntry> entries)
    {
        if (!_vm.HasPanes)
        {
            return;
        }

        var pane = _vm.ActivePane;
        entries.Add(MenuEntry.Separator);
        entries.Add(new("左右に分割", SplitColumnsGlyph, _vm.CanSplit, () => Split(SplitAxis.Columns), Keys: ShortcutId.SplitColumns));
        entries.Add(new("上下に分割", SplitRowsGlyph, _vm.CanSplit, () => Split(SplitAxis.Rows), Keys: ShortcutId.SplitRows));

        if (_vm.IsSplit)
        {
            entries.Add(new("ペインを閉じる", ClosePaneGlyph, true, () =>
            {
                BeforeNavigate?.Invoke(); // the panes are laid out again
                _vm.ClosePane(pane);
            }));
        }

        void Split(SplitAxis axis)
        {
            if (ReferenceEquals(pane, _vm.ActivePane))
            {
                BeforeNavigate?.Invoke();
                _ = _vm.SplitActivePaneAsync(axis);
            }
        }
    }

    /// <summary>
    /// 「ターミナルで開く」 (Windows Terminal, else cmd) and 「PowerShell で開く」 (pwsh, else Windows
    /// PowerShell), each with 開く / 管理者として開く, then 「Code で開く」 and 「WSL で開く」 when installed,
    /// for <paramref name="folder"/> (the folder shown, an item's folder, a file's parent). What is
    /// installed is the last look of <see cref="OpenInTools"/>, kept in the actions (RunEntry may run
    /// them after the menu closed).
    /// </summary>
    private void AddOpenInEntries(List<MenuEntry> entries, string folder)
    {
        var programs = OpenInTools.Current;
        OpenInTools.Refresh(); // the next right click sees an install / uninstall
        entries.Add(MenuEntry.Separator);
        entries.Add(Elevatable("ターミナルで開く", TerminalGlyph, OpenInTool.Terminal, folder, programs));
        entries.Add(Elevatable("PowerShell で開く", TerminalGlyph, OpenInTool.PowerShell, folder, programs));
        if (programs.Code is not null)
        {
            entries.Add(new("Code で開く", CodeGlyph, true, () => _ = _vm.OpenInAsync(OpenInTool.Code, elevated: false, folder, programs)));
        }

        if (programs.Wsl)
        {
            entries.Add(new("WSL で開く", TerminalGlyph, true, () => _ = _vm.OpenInAsync(OpenInTool.Wsl, elevated: false, folder, programs)));
        }
    }

    private MenuEntry Elevatable(string header, string glyph, OpenInTool tool, string folder, OpenInPrograms programs) =>
        new(header, glyph, true, null, Children:
        [
            new("開く", OpenGlyph, true, () => _ = _vm.OpenInAsync(tool, elevated: false, folder, programs)),
            new("管理者として開く", AdminGlyph, true, () => _ = _vm.OpenInAsync(tool, elevated: true, folder, programs)),
        ]);

    /// <summary>
    /// 「並べ替え」 ▶ of the blank area: the modes of the toolbar's sort menu (<see cref="CardSortModes.All"/>),
    /// the shown tab's one checked, and on 最近の履歴 / よく使う項目 and folder tabs 「手動の並びをリセット」. For the tab of
    /// the right click only (RunEntry may run the action after the menu closed; a tab switch meanwhile drops it).
    /// </summary>
    private MenuEntry SortEntry()
    {
        var tab = _vm.ActivePane;
        var current = tab.SortMode;
        var children = new List<MenuEntry>();
        foreach (var mode in CardSortModes.All)
        {
            bool selected = mode == current;
            children.Add(new(SortModeLabels.Long(mode), selected ? CheckGlyph : string.Empty, true, () =>
            {
                if (ReferenceEquals(tab, _vm.ActivePane))
                {
                    _vm.SetSortMode(mode);
                }
            }, Checked: selected));
        }

        if (_vm.ShowResetManualOrder)
        {
            children.Add(MenuEntry.Separator);
            children.Add(new(SortModeLabels.ResetManual, UndoGlyph, _vm.CanResetManualOrder, () =>
            {
                if (ReferenceEquals(tab, _vm.ActivePane))
                {
                    _ = _vm.ResetManualOrderAsync();
                }
            }));
        }

        return new("並べ替え", SortGlyph, _vm.HasTab, null, Children: children);
    }

    /// <summary>
    /// 「グループで表示」 ▶ of the blank area's menu: the groupings of the tab right-clicked (the same check as
    /// <see cref="SortEntry"/>: nothing when another tab is shown by the time the item runs).
    /// </summary>
    private MenuEntry GroupEntry()
    {
        var tab = _vm.ActivePane;
        var children = new List<MenuEntry>();
        foreach (var mode in CardGroupModes.All)
        {
            bool selected = mode == tab.GroupMode;
            children.Add(new(SortModeLabels.Group(mode, tab.IsTopList), selected ? CheckGlyph : string.Empty, true,
                () => _vm.SetGroupMode(tab, mode), Checked: selected));
        }

        return new(SortModeLabels.GroupMenu, GroupGlyph, _vm.HasTab, null, Children: children);
    }

    /// <summary>
    /// 「ファイル種別選択」 ▶: the kinds in the shown list (フォルダ, each extension, 拡張子なし) with
    /// their counts; choosing one selects exactly the items of that kind (<see cref="MainViewModel.SelectByType"/>).
    /// For the tab of the right click only (RunEntry may run the action after the menu closed).
    /// </summary>
    private MenuEntry TypeSelectEntry()
    {
        var tab = _vm.ActivePane;
        var children = new List<MenuEntry>();
        foreach (var group in _vm.TypeGroupsShown())
        {
            string label = group.IsFolder ? "フォルダ" : group.IsNoExtension ? "拡張子なし" : group.Key;
            string key = group.Key;
            children.Add(new($"{label}（{group.Count}）", group.IsFolder ? FolderGlyph : FileGlyph, true, () =>
            {
                if (ReferenceEquals(tab, _vm.ActivePane))
                {
                    _vm.SelectByType(key);
                }
            }));
        }

        return new("ファイル種別選択", SelectGlyph, children.Count > 0, null, Children: children);
    }

    /// <summary>
    /// The duplicates (files with the same contents): 「重複ファイルを探す」 on the blank area,
    /// 「同じ中身のファイルを探す」 for <paramref name="files"/> (the item or the selection's files);
    /// while they are shown, 「各グループで 1 件を残して選択」 and 「重複の表示を終える」 instead. Only in a
    /// folder of the disk (<see cref="PaneViewModel.CanFindDuplicates"/>; not a network place or
    /// share). For the tab of the right click only (RunEntry may run the action after the menu closed).
    /// </summary>
    private void AddDuplicateEntries(List<MenuEntry> entries, IReadOnlyList<string>? files)
    {
        if (!_vm.HasTab)
        {
            return;
        }

        var tab = _vm.ActivePane;
        void Run(Action action)
        {
            if (ReferenceEquals(tab, _vm.ActivePane))
            {
                action();
            }
        }

        if (tab.IsShowingDuplicates)
        {
            entries.Add(new("各グループで 1 件を残して選択", SelectGlyph, true, () => Run(_vm.SelectDuplicatesExceptKept)));
            entries.Add(new("重複の表示を終える", DuplicateGlyph, true, () => Run(tab.EndDuplicates)));
            return;
        }

        if (!tab.CanFindDuplicates)
        {
            return;
        }

        if (files is null)
        {
            entries.Add(new("重複ファイルを探す", DuplicateGlyph, true, () => Run(() => _vm.FindDuplicates()), Keys: ShortcutId.FindDuplicates));
        }
        else if (files.Count > 0)
        {
            entries.Add(new("同じ中身のファイルを探す", DuplicateGlyph, true, () => Run(() => _vm.FindDuplicates(files)), Keys: ShortcutId.FindDuplicates));
        }
    }

    /// <summary>The menu of the PC section header: エクスプローラーで開く (This PC).</summary>
    /// <summary>
    /// The details view's header menu, as Explorer's column chooser: 名前 / 更新日時 / 種類 / サイズ
    /// (always shown, checked and greyed), then the extra columns (<see cref="DetailsPropertyColumns"/>)
    /// to show or hide, with <paramref name="titles"/> (Windows' names, when read). One pick closes it.
    /// </summary>
    public void ShowDetailsColumns(FrameworkElement target, IReadOnlyDictionary<string, string>? titles)
    {
        var entries = new List<MenuEntry>();
        foreach (string fixedTitle in new[] { "名前", "更新日時", "種類", "サイズ" })
        {
            entries.Add(new(fixedTitle, CheckGlyph, false, null, Checked: true));
        }

        entries.Add(MenuEntry.Separator);
        var shownNow = _vm.DetailsExtraColumns;
        foreach (var column in DetailsPropertyColumns.All)
        {
            bool shown = shownNow.Contains(column.Id);
            string id = column.Id;
            string title = titles is not null && titles.TryGetValue(id, out string? t) && t.Length > 0 ? t : column.Title;
            entries.Add(new(title, shown ? CheckGlyph : string.Empty, true, () => _vm.SetDetailsColumnShown(id, !shown), Checked: shown));
        }

        Open(Render(entries, target));
    }

    public void ShowPcSection(FrameworkElement target)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.MousePoint };
        menu.Items.Add(Item("エクスプローラーで開く", ExplorerGlyph, true, () => _ = _vm.OpenPcInExplorerAsync()));
        Open(menu);
    }

    /// <summary>
    /// The last item: 「その他のメニュー（Windows）」, Explorer's own menu for <paramref name="paths"/>
    /// (entries of shell extensions such as 7-Zip, 送る, プログラムから開く, プロパティ). The shell's
    /// delete, rename, cut, copy and paste are left out of it by <see cref="ShellContextMenu"/>
    /// (the app has its own; the shell's delete can be permanent). With <paramref name="background"/>
    /// it is the background menu of the folder in <paramref name="paths"/> (新規作成, プロパティ…).
    /// </summary>
    private void AddNativeItem(ContextMenu menu, IReadOnlyList<string> paths, bool enabled, NativeMenuPoint at, bool background = false)
    {
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("その他のメニュー（Windows）", NativeMenuGlyph, enabled, () => _ = ShowNativeAsync(paths, at, background: background)));
    }

    /// <summary>
    /// Explorer's menu for <paramref name="paths"/>; with <paramref name="app"/> (the setting
    /// 「Windows のメニュー」) those entries go on top of it, and a picked one runs here, on the UI
    /// thread. When Explorer's menu cannot be shown before it appears (unavailable, failed before
    /// showing, or timed out while being built), the WPF menu of <paramref name="app"/> opens at the
    /// same point instead; after a timeout with a short notice, and those paths then get the WPF
    /// menu directly for <see cref="TimedOutSkip"/>. With <paramref name="background"/> it is the
    /// background menu of the one folder in <paramref name="paths"/>.
    /// </summary>
    private async Task ShowNativeAsync(
        IReadOnlyList<string> paths, NativeMenuPoint at, IReadOnlyList<MenuEntry>? app = null, FrameworkElement? target = null,
        bool background = false)
    {
        // Synchronously, before anything is awaited: the cascade must be frozen before the menu
        // thread can take the foreground (the window's Deactivated would close it).
        if (_nativeMenus++ == 0)
        {
            NativeMenuChanged?.Invoke(true);
        }

        var flat = app is null ? null : Flatten(app); // submenus as entries with a Parent: AppIndex counts in it
        ShellMenuResult result;
        try
        {
            var appEntries = flat?.Select(f => new ShellMenuAppEntry(f.Entry.Header ?? "", f.Entry.Enabled, f.Entry.IsSeparator, f.Entry.IsDefault, f.Parent, f.Entry.IsSubmenu, f.Entry.Checked == true)).ToArray();
            nint mainWindow = _vm.View?.WindowHandle ?? 0;
            result = await (background
                ? ShellContextMenu.ShowBackgroundAsync(paths[0], at.X, at.Y, at.Extended, mainWindow, appEntries)
                : ShellContextMenu.ShowAsync(paths, at.X, at.Y, at.Extended, mainWindow, appEntries));
        }
        catch (Exception ex)
        {
            result = new ShellMenuResult(ShellMenuOutcome.Failed, null, ex.Message); // not expected: the task never faults
        }
        finally
        {
            if (--_nativeMenus == 0)
            {
                NativeMenuChanged?.Invoke(false);
            }
        }

        if (app is not null)
        {
            // After the unfreeze, as a WPF entry's Click: its BeforeNavigate closes the cascade.
            if (result.Outcome == ShellMenuOutcome.AppCommand)
            {
                if (result.AppIndex >= 0 && result.AppIndex < flat!.Count
                    && flat[result.AppIndex].Entry is { IsSeparator: false, Enabled: true, Action: not null } entry)
                {
                    RunEntry(entry);
                }

                return;
            }

            if (result.Outcome == ShellMenuOutcome.TimedOut)
            {
                // Never shown and it will not appear later (the stage is cancelled before
                // TrackPopupMenuEx). The paths skip Explorer's menu for a while, so that each right
                // click does not freeze the cascade again and leave one more hung thread.
                AppLog.Info("Explorer's menu timed out, the app's menu instead");
                RememberTimedOut(paths, background);
                _vm.Message.Info("エクスプローラーのメニューが時間内に準備できなかったため、アプリのメニューを出しました。");
                OpenFallback(app, target, at);
                return;
            }

            if (result.Outcome == ShellMenuOutcome.Unavailable
                || (result.Outcome == ShellMenuOutcome.Failed && !result.Shown))
            {
                // Nothing appeared: the user still gets a menu, without a warning.
                AppLog.Info($"Explorer's menu not shown ({result.Error}), the app's menu instead");
                OpenFallback(app, target, at);
                return;
            }
        }

        // After the unfreeze: the reload after a command closes the cascade, which a frozen one ignores.
        await _vm.OnShellMenuClosedAsync(result);
    }

    /// <summary>
    /// Runs an entry picked in Explorer's menu. Outside a Click, an exception would not reach the
    /// dispatcher's handler but vanish in the discarded task.
    /// </summary>
    private void RunEntry(MenuEntry entry)
    {
        try
        {
            entry.Action!();
        }
        catch (Exception ex)
        {
            AppLog.Error("App menu entry failed", ex);
            _vm.Message.Error("操作できませんでした。");
        }
    }

    private void RememberTimedOut(IReadOnlyList<string> paths, bool background)
    {
        var timedOut = background ? _timedOutBackground : _timedOut;
        long now = Environment.TickCount64;
        foreach (var path in paths)
        {
            timedOut[path] = now;
        }
    }

    /// <summary>
    /// Whether one of <paramref name="paths"/> timed out within <see cref="TimedOutSkip"/> (expired
    /// entries are dropped, so a shell extension that was only slow at startup gets another try).
    /// </summary>
    private bool TimedOutRecently(IReadOnlyList<string> paths, bool background)
    {
        var timedOut = background ? _timedOutBackground : _timedOut;
        if (timedOut.Count == 0)
        {
            return false;
        }

        long now = Environment.TickCount64;
        foreach (var expired in timedOut.Where(p => now - p.Value >= (long)TimedOutSkip.TotalMilliseconds).Select(p => p.Key).ToList())
        {
            timedOut.Remove(expired);
        }

        return paths.Any(timedOut.ContainsKey);
    }

    /// <summary>
    /// The WPF menu of <paramref name="entries"/> at the screen point of the right click (without
    /// 「その他のメニュー（Windows）」), opened at once, without an await after the unfreeze.
    /// </summary>
    private void OpenFallback(IReadOnlyList<MenuEntry> entries, FrameworkElement? target, NativeMenuPoint at)
    {
        FrameworkElement? anchor = target is { IsVisible: true } && PresentationSource.FromVisual(target) is not null
            ? target
            : Application.Current.MainWindow;
        if (anchor is null || PresentationSource.FromVisual(anchor) is null)
        {
            return;
        }

        var menu = Render(entries, anchor);
        menu.Placement = PlacementMode.Relative;

        // Physical pixels to DIP of the anchor.
        var offset = anchor.PointFromScreen(new Point(at.X, at.Y));
        menu.HorizontalOffset = offset.X;
        menu.VerticalOffset = offset.Y;
        Open(menu);
    }

    /// <summary>
    /// 切り取り and コピー when every item allows them, and 貼り付け into <paramref name="pasteItem"/>
    /// when that is a folder (or a usable drive row), enabled while the clipboard offers files.
    /// <paramref name="keys"/>: <paramref name="items"/> is the selection, so 切り取り and コピー show
    /// Ctrl + X / Ctrl + C. 貼り付け never does here: Ctrl + V pastes into the folder shown, not into the item.
    /// </summary>
    private void AddClipboardEntries(List<MenuEntry> entries, IReadOnlyList<ItemRef> items, ItemRef? pasteItem, bool separator = true, bool keys = false)
    {
        bool cut = items.All(MainViewModel.CanCut);
        bool copy = items.All(MainViewModel.CanCopy);
        string? pasteFolder = pasteItem is null ? null : _vm.PasteFolderOf(pasteItem);
        if (!cut && !copy && pasteFolder is null)
        {
            return;
        }

        if (separator)
        {
            entries.Add(MenuEntry.Separator);
        }

        if (cut)
        {
            entries.Add(new("切り取り", CutGlyph, true, () => _vm.CopyToClipboard(items, cut: true), Keys: keys ? ShortcutId.Cut : null));
        }

        if (copy)
        {
            entries.Add(new("コピー", CopyGlyph, true, () => _vm.CopyToClipboard(items, cut: false), Keys: keys ? ShortcutId.Copy : null));
        }

        if (pasteFolder is not null)
        {
            entries.Add(new("貼り付け", PasteGlyph, _vm.CanPaste(pasteFolder), () =>
            {
                BeforeNavigate?.Invoke(); // the transfer reloads the list the cascade hangs on
                _ = _vm.PasteAsync(pasteFolder);
            }));
        }
    }

    private void Open(ContextMenu menu)
    {
        menu.Opened += (_, _) => MenuOpened?.Invoke();
        menu.Closed += (_, _) => MenuClosed?.Invoke();
        menu.IsOpen = true;
    }

    // Segoe Fluent Icons (named in the comments where the constant's name does not say it).
    private const string OpenGlyph = "\uE8E5"; // Open
    private const string PinGlyph = "\uE718"; // Pin
    private const string UnpinGlyph = "\uE77A"; // Unpin
    private const string AddGlyph = "\uE710"; // Add
    private const string RemoveGlyph = "\uE711"; // Cancel (remove from a list)
    private const string CutGlyph = "\uE8C6";
    private const string CopyGlyph = "\uE8C8";
    private const string PasteGlyph = "\uE77F";
    private const string RefreshGlyph = "\uE72C";
    private const string DeleteGlyph = "\uE74D"; // Delete
    private const string RestoreGlyph = "\uE777"; // UpdateRestore (元の場所に戻す)
    private const string RenameGlyph = "\uE8AC"; // Rename
    private const string NewFolderGlyph = "\uE8F4"; // NewFolder
    private const string ImageGlyph = "\uE91B"; // Photo
    private const string ExplorerGlyph = "\uEC50"; // File Explorer
    private const string NativeMenuGlyph = "\uE712"; // More (…)
    private const string TerminalGlyph = "\uE756"; // CommandPrompt
    private const string CodeGlyph = "\uE943"; // Code
    private const string AdminGlyph = "\uEA18"; // Shield
    private const string SortGlyph = "\uE8CB"; // Sort (as the toolbar's sort button)
    private const string CheckGlyph = "\uE73E"; // CheckMark
    private const string GroupGlyph = "\uE8FD"; // BulletedList (グループで表示)
    private const string SelectGlyph = "\uE762"; // MultiSelect
    private const string DuplicateGlyph = "\uF413"; // CopyTo (重複ファイル)
    private const string FolderGlyph = "\uE8B7"; // Folder
    private const string MoveUpGlyph = "\uE74A"; // Up (グループを上に移動)
    private const string MoveDownGlyph = "\uE74B"; // Down (グループを下に移動)
    private const string FileGlyph = "\uE8A5"; // Document
    private const string UndoGlyph = "\uE7A7"; // Undo (\u5143\u306B\u623B\u3059; the reset of the manual order, as the toolbar)
    private const string RedoGlyph = "\uE7A6"; // Redo (\u3084\u308A\u76F4\u3057)

    /// <summary>
    /// One entry of an item's menu, rendered as a WPF <see cref="MenuItem"/> or handed to Explorer's
    /// menu (text only). A null <see cref="Header"/> is a separator. <see cref="IsDefault"/> is the
    /// default (bold) entry of Explorer's menu (top level only). With <see cref="Children"/> it is a
    /// submenu (▶): <see cref="Action"/> is null, the children run. <see cref="Checked"/> (not null) is
    /// a checkable entry, checked when true: in WPF shown by a check glyph in <see cref="Glyph"/>, in
    /// Explorer's menu by MF_CHECKED. <see cref="Keys"/>: the shortcut that does the same, shown on the
    /// right of the WPF entry (not in Explorer's menu); only where the key acts on the same items.
    /// </summary>
    private const string SplitColumnsGlyph = "\uE90D"; // DockRight
    private const string SplitRowsGlyph = "\uE90E"; // DockBottom
    private const string ClosePaneGlyph = "\uE711"; // Cancel
    private const string SaveGlyph = "\uE74E"; // Save (\u767B\u9332\u30DA\u30A4\u30F3\u306E\u4E0A\u66F8\u304D)

    private sealed record MenuEntry(
        string? Header, string Glyph, bool Enabled, Action? Action, bool IsDefault = false, IReadOnlyList<MenuEntry>? Children = null,
        bool? Checked = null, ShortcutId? Keys = null)
    {
        public static MenuEntry Separator { get; } = new(null, "", false, null);

        public bool IsSeparator => Header is null;

        public bool IsSubmenu => Children is { Count: > 0 };
    }

    /// <summary>The pointer in screen pixels and the Shift state when the app's menu was asked for.</summary>
    private readonly record struct NativeMenuPoint(int X, int Y, bool Extended)
    {
        /// <summary>
        /// The pointer, or with <paramref name="keyPoint"/> (the keyboard) that point of
        /// <paramref name="target"/>. A keyboard menu is never the extended one: Shift is part of
        /// Shift+F10 there, not Explorer's Shift + right click.
        /// </summary>
        public static NativeMenuPoint Capture(FrameworkElement target, Point? keyPoint = null)
        {
            if (keyPoint is { } point && target.IsVisible && PresentationSource.FromVisual(target) is not null)
            {
                var screen = target.PointToScreen(point); // device pixels, as TrackPopupMenuEx wants
                return new NativeMenuPoint((int)screen.X, (int)screen.Y, Extended: false);
            }

            bool extended = keyPoint is null && (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            if (ShellInterop.TryGetCursorPos(out int x, out int y))
            {
                return new NativeMenuPoint(x, y, extended);
            }

            // Fallback: the target's top-left corner (PointToScreen gives device pixels).
            var corner = target.IsVisible ? target.PointToScreen(new Point(0, 0)) : default;
            return new NativeMenuPoint((int)corner.X, (int)corner.Y, extended);
        }
    }

    private static MenuItem Item(string header, string glyph, bool enabled, Action action)
    {
        var item = new MenuItem { Header = header, Tag = glyph, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }
}
