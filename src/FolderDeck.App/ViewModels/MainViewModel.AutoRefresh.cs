using System.Runtime.CompilerServices;
using System.Windows.Threading;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Listing;
using FolderDeck.Core.Paths;
using FolderDeck.Core.Stores;
using FolderDeck.Core.Transfer;
using FolderDeck.Shell;

namespace FolderDeck.ViewModels;

public sealed partial class MainViewModel
{
    // ---- auto refresh ---------------------------------------------------------------------------

    /// <summary>How often the auto refresh looks whether a check is due (the interval itself is the setting).</summary>
    private static readonly TimeSpan AutoRefreshBeat = TimeSpan.FromSeconds(1);

    /// <summary>A check that takes longer is given up (the listing goes on in the cache, and is waited for before the next check).</summary>
    private static readonly TimeSpan AutoRefreshWait = TimeSpan.FromSeconds(15);

    /// <summary>A folder that fails is checked less and less often, at most this far apart (or the interval, if longer).</summary>
    private const long AutoRefreshMaxHoldMs = 300_000;

    private DispatcherTimer? _autoRefreshTimer;

    /// <summary>The interval in milliseconds; 0 while the auto refresh is off.</summary>
    private long _autoRefreshMs;

    /// <summary>
    /// What the auto refresh keeps per pane: the wait of its last check (one check at a time per
    /// pane: it gives up after <see cref="AutoRefreshWait"/>, which also cancels the listing), and the
    /// holds after failures. Per pane, so a folder that does not answer holds back only its own pane.
    /// </summary>
    private sealed class AutoRefreshState
    {
        public Task<FolderListing>? Flight;
        public string? FailPath;
        public int Failures;
        public long HoldUntil;
        public int Missing;
        public string? MissingPath;
    }

    /// <summary>Weak: a closed pane takes its state with it.</summary>
    private readonly ConditionalWeakTable<PaneViewModel, AutoRefreshState> _autoRefresh = new();

    /// <summary>
    /// フォルダの自動更新 (settings <c>auto_refresh</c> / <c>auto_refresh_seconds</c>): a heartbeat
    /// on the UI thread checks once a second whether the shown folder is due (listed longer ago
    /// than the interval); a load, F5 or a file operation count as a listing too.
    /// </summary>
    private void ApplyAutoRefreshSetting(AppSettings settings)
    {
        _autoRefreshMs = settings.AutoRefresh ? settings.AutoRefreshSeconds * 1000L : 0;
        if (_autoRefreshTimer is null)
        {
            _autoRefreshTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = AutoRefreshBeat };
            _autoRefreshTimer.Tick += (_, _) => AutoRefreshTick();
        }

        if (_autoRefreshMs > 0)
        {
            _autoRefreshTimer.Start();
        }
        else
        {
            _autoRefreshTimer.Stop();
        }
    }

    /// <summary>
    /// 常駐モード: the window was hidden to the notification area. The state is saved (the stores
    /// write on their own threads, waited for off the UI thread) and the checks for the screen stop.
    /// </summary>
    public void OnWindowHidden(WindowPlacementSetting? window)
    {
        SaveState(window);
        _autoRefreshTimer?.Stop();
        var stores = _services.Stores;
        _ = Task.Run(stores.FlushAll);
    }

    /// <summary>
    /// 常駐モード, long hidden: the thumbnail cache and the folder listings go (a listing past its
    /// time would otherwise stay until the next one completes). The next show reads them again.
    /// </summary>
    public void ReleaseCaches()
    {
        _services.Thumbnails.Clear();
        _services.Listings.Clear();
    }

    /// <summary>
    /// 常駐モード: the hidden window is shown again. The auto refresh resumes and the shown tab is
    /// brought up to date at once (a folder: compared with a fresh listing, the cards stay where they
    /// are; a list of 最近の履歴 / よく使う項目: read again). The other tabs read again when shown.
    /// </summary>
    public async Task OnWindowShownAsync()
    {
        ApplyAutoRefreshSetting(Settings);
        var shown = VisiblePanes;
        foreach (var tab in AllTabs)
        {
            if (!shown.Contains(tab))
            {
                tab.IsStale = true;
            }
        }

        // Every pane on screen, none waiting for another.
        await Task.WhenAll(shown.Select(p => p.AutoRefreshPath is not null ? AutoRefreshPaneAsync(p, force: true) : LoadTabAsync(p)).ToList());
    }

    /// <summary>The window closes: no more checks.</summary>
    public void StopAutoRefresh()
    {
        _autoRefreshMs = 0;
        _autoRefreshTimer?.Stop();
    }

    /// <summary>
    /// A check may run, and its result may replace the list, now: no file operation, no check of
    /// a cut, no drag of the app, and nothing on screen that a replaced list would break
    /// (<see cref="IMainView.IsAutoRefreshBlocked"/>: a name's edit box, a marquee, the cascade or a
    /// menu, a dialog, a button held, input just now, the window minimized).
    /// </summary>
    private bool CanAutoRefresh(bool force = false) =>
        (force || _autoRefreshMs > 0) && !_fileOpBusy && !_cutCheckBusy && !FileDragOut.IsDragging && View is { IsAutoRefreshBlocked: false };

    /// <summary>One beat: every pane on screen is checked on its own (a pane waiting for its folder does not hold the others).</summary>
    private void AutoRefreshTick()
    {
        foreach (var pane in VisiblePanes)
        {
            _ = AutoRefreshPaneAsync(pane);
        }
    }

    /// <param name="force">Now, whatever the interval and the setting (the window was shown again).</param>
    private async Task AutoRefreshPaneAsync(PaneViewModel tab, bool force = false)
    {
        try
        {
            var state = _autoRefresh.GetValue(tab, _ => new AutoRefreshState());
            if (state.Flight is { IsCompleted: false })
            {
                return; // the previous check still waits for its folder
            }

            if (!IsVisible(tab) || tab.AutoRefreshPath is not { } path)
            {
                return;
            }

            long now = Environment.TickCount64;
            if ((!force && now - tab.LastListedAt < _autoRefreshMs)
                || (PathTools.Comparer.Equals(path, state.FailPath) && now < state.HoldUntil)
                || !CanAutoRefresh(force))
            {
                return; // not due, held back after failures, or busy: the next beat decides again
            }

            int generation = tab.LoadGeneration;
            var filter = _services.Listings.Filter;
            _services.Listings.Invalidate(path); // else the 60 s cache answers

            // The only waiter: giving up cancels the listing (a hung share does not keep a check, or
            // a slot of its volume, forever; the hold below keeps the next checks apart).
            using var wait = new CancellationTokenSource(AutoRefreshWait);
            var flight = _services.Listings.GetAsync(path, wait.Token);
            state.Flight = flight;
            FolderListing fresh;
            try
            {
                fresh = await flight;
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                state.Missing = 0;
                HoldAutoRefresh(state, path, ex is OperationCanceledException ? "timeout" : ex.GetType().Name);
                return;
            }

            if (!fresh.IsOk)
            {
                // A failed check is not left in the cache for 60 s: the next load would show its error banner.
                _services.Listings.Invalidate(path);
            }

            // Checked again after the await: the user may have moved, reloaded or started something.
            if (!CanAutoRefresh(force) || !IsVisible(tab) || tab.LoadGeneration != generation
                || !PathTools.Comparer.Equals(tab.AutoRefreshPath, path) || _services.Listings.Filter != filter)
            {
                return;
            }

            switch (fresh.Status)
            {
                case ListingStatus.Ok:
                    if (state.Failures > 0 && PathTools.Comparer.Equals(path, state.FailPath))
                    {
                        AppLog.Info("Auto refresh: the folder answers again");
                    }

                    state.Failures = 0;
                    state.FailPath = null;
                    state.Missing = 0;
                    state.MissingPath = null;
                    double offset = View?.GetScrollOffset(tab) ?? 0;
                    if (tab.ApplyPolledListing(fresh, now))
                    {
                        View?.ScrollTo(tab, offset); // the items view rebuilt its rows: stay where the user was
                    }

                    RefreshOverlays([tab]); // a sync changes the marks, not the listing (ListingChanges ignores the attributes)

                    break;
                case ListingStatus.NotFound:
                    if (!PathTools.Comparer.Equals(path, state.MissingPath))
                    {
                        state.MissingPath = path;
                        state.Missing = 0;
                    }

                    // Gone twice in a row (this folder, nothing else in between): an ordinary load
                    // shows the "not found" banner (F5 or a move brings it back). A network folder
                    // only waits: an unreachable share also answers "not found".
                    if (++state.Missing >= 2 && !IsOnNetwork(path))
                    {
                        state.Missing = 0;
                        state.MissingPath = null;
                        await LoadTabAsync(tab); // the banner, unless the folder was renamed or moved: then the tab follows it
                    }
                    else
                    {
                        HoldAutoRefresh(state, path, fresh.Status.ToString());
                    }

                    break;
                default:
                    state.Missing = 0;
                    HoldAutoRefresh(state, path, fresh.Status.ToString()); // the cards stay; no banner for a hiccup
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Auto refresh failed", ex);
        }
    }

    /// <summary>A UNC path or a path on a network drive (the drive type is read from the root only: no network I/O).</summary>
    private static bool IsOnNetwork(string path)
    {
        if (TransferRules.IsNetworkPath(path))
        {
            return true;
        }

        try
        {
            return Path.GetPathRoot(path) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// The shown items of <paramref name="panes"/> read their shell icon overlays (cloud sync marks)
    /// again: the items not shown do nothing (<see cref="CardViewModel.RefreshOverlay"/>).
    /// </summary>
    private static void RefreshOverlays(IEnumerable<PaneViewModel> panes)
    {
        foreach (var pane in panes)
        {
            foreach (var card in pane.Cards)
            {
                card.RefreshOverlay();
            }
        }
    }

    /// <summary>A check of <paramref name="path"/> failed: the next one waits longer (doubling, see <see cref="AutoRefreshMaxHoldMs"/>).</summary>
    private void HoldAutoRefresh(AutoRefreshState state, string path, string reason)
    {
        if (!PathTools.Comparer.Equals(path, state.FailPath))
        {
            state.FailPath = path;
            state.Failures = 0;
        }

        if (++state.Failures == 1)
        {
            AppLog.Info($"Auto refresh: the folder did not answer ({reason}); checking less often"); // no path in the log
        }

        long interval = Math.Max(_autoRefreshMs, 1000);
        long hold = Math.Min(interval << Math.Min(state.Failures, 10), Math.Max(interval, AutoRefreshMaxHoldMs));
        state.HoldUntil = Environment.TickCount64 + hold;
    }
}
