using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Paths;
using FolderDeck.Core.Stores;
using FolderDeck.Shell;

namespace FolderDeck.ViewModels;

public sealed partial class MainViewModel
{
    // ---- following renamed and moved folders --------------------------------------------------

    /// <summary>
    /// A folder was renamed or moved (<paramref name="oldPath"/> → <paramref name="newPath"/>): the
    /// 登録フォルダ at or below it and every tab whose location, or a back / forward entry, is at or
    /// below it follow (in place: same row order, same tab). A tab that moved keeps its folder's
    /// identity and is listed again when shown; the caller lists the shown one. The folder drag
    /// orders (card_order.json) follow too: an item renamed in place keeps its slot in its folder's
    /// order, and the orders of the folder and of those below it move with it. Pins, the history and
    /// the fixed tabs' manual orders keep their old paths. True when anything moved (the drag orders
    /// do not count: they change nothing on screen).
    /// </summary>
    private bool ApplyRename(string oldPath, string newPath)
    {
        _services.Stores.CardOrders.Repath(oldPath, newPath);
        bool moved = false;
        if (_services.Stores.Registered.Repath(oldPath, newPath) > 0)
        {
            RefreshRegistered();
            moved = true;
        }

        if (_services.Stores.Files.Repath(oldPath, newPath) > 0)
        {
            RefreshRegisteredFiles(); // the files under a renamed or moved folder go along
        }

        if (_services.Stores.Panes.Repath(oldPath, newPath))
        {
            RefreshRegisteredPanes(); // their tooltips name the folders
        }

        NavLocation? Rebased(NavLocation location) =>
            PathRebase.RebaseLocation(location.Root, location.Rel, oldPath, newPath) is { } at
                ? location with { Root = at.Root, Rel = at.Rel }
                : null;

        foreach (var tab in AllTabs)
        {
            if (Rebased(tab.Location) is { } location)
            {
                tab.MoveTo(location);
                tab.IsStale = true;
                moved = true;
            }

            foreach (var stack in new[] { tab.BackStack, tab.ForwardStack })
            {
                for (int i = 0; i < stack.Count; i++)
                {
                    if (Rebased(stack[i].Location) is { } entry)
                    {
                        stack[i] = stack[i] with { Location = entry };
                    }
                }
            }
        }

        // The closed tabs follow too (their history has no identity to be found by).
        _closedTabs.ReplaceAll(c => new ClosedTab(c.Pane with
        {
            Location = Rebased(c.Pane.Location) ?? c.Pane.Location,
            Back = c.Pane.Back.Select(e => Rebased(e.Location) is { } at ? e with { Location = at } : e).ToList(),
            Forward = c.Pane.Forward.Select(e => Rebased(e.Location) is { } at ? e with { Location = at } : e).ToList(),
        }));

        if (moved)
        {
            AppLog.Info($"Followed {oldPath} => {newPath}");
            View?.CloseCascade(); // its rows (and the sidebar row it may hang on) show the old paths
            SaveLocations();
        }

        return moved;
    }

    /// <summary>
    /// The folder last seen at <paramref name="oldPath"/> was found at <paramref name="newPath"/> by its
    /// identity: <see cref="ApplyRename"/>. When it looks like an ancestor was renamed in place (the
    /// names below it are the same), everything below that ancestor follows too, but only when that is
    /// proven: the old ancestor is gone and an identity known for it (a 登録フォルダ or a tab there) is
    /// the new folder's. Names alone do not tell a rename from a move into an existing folder whose
    /// old parent was deleted afterwards.
    /// </summary>
    private async Task<bool> FollowAsync(string oldPath, string newPath)
    {
        var (from, to) = PathRebase.WidestRename(oldPath, newPath);
        if (!PathTools.PathEquals(from, oldPath))
        {
            string? known = IdentityKnownAt(from);
            bool proven = known is not null
                && await OffThreadAsync(() => !Directory.Exists(from) && FolderIdentity.Capture(to) == known, RegisteredCheckTimeout);
            if (!proven)
            {
                (from, to) = (oldPath, newPath);
            }
        }

        return ApplyRename(from, to);
    }

    /// <summary>The identity last seen at <paramref name="path"/>: a 登録フォルダ's, or a tab's that shows that folder.</summary>
    private string? IdentityKnownAt(string path) =>
        _services.Stores.Registered.FindByPath(path)?.FileId
        ?? AllTabs.Where(t => t.CurrentFolderPath is { } shown && PathTools.PathEquals(shown, path))
            .Select(t => t.Identity)
            .FirstOrDefault(identity => identity is not null);

    /// <summary>
    /// The folder of <paramref name="tab"/> is not found: looked for by the identity it had there, or
    /// by the identity of the 登録フォルダ that holds it (the tab was opened from it, or below it).
    /// Found, the tab and everything else at or below the old path follow. True when the tab moved
    /// (the caller lists it again).
    /// </summary>
    private async Task<bool> FollowMovedFolderAsync(PaneViewModel tab)
    {
        var location = tab.Location;
        int generation = tab.LoadGeneration;
        if (location.IsTop || tab.CurrentFolderPath is not { } oldPath)
        {
            return false;
        }

        (string From, string To)? move = null;
        if (tab.IdentityOf(location) is { } identity && await LocateAsync(identity, oldPath) is { } found)
        {
            move = (oldPath, found);
        }
        else if (RegisteredHolding(oldPath) is { FileId: { } rootIdentity } registered
            && await OffThreadAsync(() => !Directory.Exists(registered.Path), RegisteredCheckTimeout) // still there: its rename explains nothing
            && await LocateAsync(rootIdentity, registered.Path) is { } foundRoot)
        {
            move = (registered.Path, foundRoot);
        }

        if (move is not { } m || tab.Location != location
            || PathRebase.RebaseLocation(location.Root, location.Rel, m.From, m.To) is null)
        {
            return false;
        }

        await FollowAsync(m.From, m.To);
        if (tab.Location == location || tab.LoadGeneration != generation)
        {
            return false; // nothing moved it, or the user went elsewhere meanwhile (that load is theirs)
        }

        Message.Info($"フォルダの名前か場所が変わっていたため、新しい場所を開きました：{tab.CurrentFolderPath}");
        return true;
    }

    /// <summary>The deepest 登録フォルダ with a known identity at or above <paramref name="path"/>.</summary>
    private RegisteredFolder? RegisteredHolding(string path) =>
        _services.Stores.Registered.Folders
            .Where(f => f.FileId is not null && PathTools.RelativeTo(f.Path, path) is not null)
            .MaxBy(f => f.Path.Length);

    /// <summary>
    /// A 登録フォルダ was found missing: looked for by its identity. Found, it (and what else was at or
    /// below its old path) follows, and its row is replaced by one at the new path. True when it moved.
    /// </summary>
    private async Task<bool> FollowRegisteredAsync(SidebarItemViewModel item)
    {
        var registered = _services.Stores.Registered;
        if (registered.FindById(item.Id) is not { FileId: { } identity } folder || !PathTools.PathEquals(folder.Path, item.Path)
            || await LocateAsync(identity, folder.Path) is not { } found)
        {
            return false;
        }

        if (registered.FindById(item.Id) is not { } now || !PathTools.PathEquals(now.Path, folder.Path))
        {
            return false; // moved by another check meanwhile, or unregistered
        }

        if (!await FollowAsync(folder.Path, found))
        {
            return false;
        }

        Message.Info($"登録フォルダ「{PathTools.DisplayName(folder.Path)}」の名前か場所が変わっていたため、新しい場所に合わせました：{found}");
        return true;
    }

    /// <summary>Remembers the identity of a 登録フォルダ that was just found where it is registered (saved only when it changed).</summary>
    private async Task RememberRegisteredIdentityAsync(SidebarItemViewModel item)
    {
        string? identity = await OffThreadAsync(() => FolderIdentity.Capture(item.Path), RegisteredCheckTimeout);
        if (identity is not null && _services.Stores.Registered.FindById(item.Id) is { } folder && PathTools.PathEquals(folder.Path, item.Path))
        {
            _services.Stores.Registered.SetFileId(item.Id, identity);
        }
    }

    private static Task<string?> LocateAsync(string identity, string lastKnownPath) =>
        OffThreadAsync(() => FolderIdentity.Locate(identity, lastKnownPath), LocateTimeout);

    /// <summary>Runs blocking file system work on the thread pool; gives up waiting after <paramref name="timeout"/> (default value then).</summary>
    private static async Task<T?> OffThreadAsync<T>(Func<T> work, TimeSpan timeout)
    {
        try
        {
            return await Task.Run(work).WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            return default;
        }
        catch (Exception ex)
        {
            AppLog.Warn("A folder check failed", ex);
            return default;
        }
    }
}
