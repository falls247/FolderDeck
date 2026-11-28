using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Layout;
using FolderDeck.Core.Paths;
using FolderDeck.Shell;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

// ---- drags onto the panes: a tab from the strip (onto a pane, or onto a layout of the snap bar) and a
// folder onto an empty pane ------------------------------------------------------------------------------

public partial class MainWindow
{
    /// <summary>The pane view marked as where the drag would go (null: none).</summary>
    private PaneView? _tabDropView;

    /// <summary>The zones of the snap bar's layouts (<see cref="PanePresets"/>), built when it is first shown.</summary>
    private readonly List<(int Preset, int Zone, Border View)> _snapZones = [];

    /// <summary>The zone of the snap bar under the dragged tab (null: none).</summary>
    private (int Preset, int Zone)? _snapTarget;

    /// <summary>How far down into the panes a dragged tab brings up the snap bar (DIP; above the panes too: the toolbar).</summary>
    private const double SnapTriggerHeight = 40;

    /// <summary>How far outside the snap bar the pointer may go before it closes (DIP).</summary>
    private const double SnapKeepMargin = 24;

    private const double SnapPictureWidth = 72;
    private const double SnapPictureHeight = 46;
    private const double SnapZoneGap = 3;

    /// <summary>
    /// The tab strip's drag is over the panes (<paramref name="screen"/>; null: it left them). At the top
    /// of the panes the snap bar comes down (as Windows 11's snap layouts) and the zone under the pointer
    /// is marked; elsewhere the pane of the group on screen under the pointer is marked, unless it is the
    /// dragged tab's own. True when there is something to drop on.
    /// </summary>
    private bool OnTabDraggedOverPanes(TabLayoutViewModel tab, Point? screen)
    {
        if (screen is { } at && SnapWanted(at))
        {
            MarkDropView(null);
            ShowSnapBar(true);
            SetSnapTarget(SnapZoneAt(at));
            return _snapTarget is not null;
        }

        ShowSnapBar(false);
        var view = screen is { } point && (_vm.IsSplit || _vm.IsBlankPane) ? PaneViewAtScreen(point) : null;
        if (view?.Pane is not { } pane || ReferenceEquals(pane, tab.ActivePane))
        {
            view = null;
        }

        MarkDropView(view);
        return view is not null;
    }

    /// <summary>
    /// The dragged tab was released over the panes: a zone of the snap bar lays the panes out with the
    /// tab there (MainViewModel.PlaceInPresetAsync); a pane under the pointer takes it (PutInPaneAsync).
    /// </summary>
    private bool OnTabDroppedOnPanes(TabLayoutViewModel tab, Point screen)
    {
        bool target = OnTabDraggedOverPanes(tab, screen);
        var pane = _tabDropView?.Pane;
        var snap = _snapTarget;
        OnTabDraggedOverPanes(tab, null);
        if (!target)
        {
            return false;
        }

        _cascade.CloseAll();
        if (snap is { } zone)
        {
            _ = _vm.PlaceInPresetAsync(tab, zone.Preset, zone.Zone);
            return true;
        }

        if (pane is null)
        {
            return false;
        }

        _ = _vm.PutInPaneAsync(tab, pane);
        return true;
    }

    private void MarkDropView(PaneView? view)
    {
        if (ReferenceEquals(view, _tabDropView))
        {
            return;
        }

        if (_tabDropView is not null)
        {
            _tabDropView.IsTabDropTarget = false;
        }

        _tabDropView = view;
        if (view is not null)
        {
            view.IsTabDropTarget = true;
        }
    }

    /// <summary>The pane view under a point of the screen (not a splitter), or null.</summary>
    private PaneView? PaneViewAtScreen(Point screen)
    {
        if (!PaneArea.IsVisible || PresentationSource.FromVisual(PaneArea) is null)
        {
            return null;
        }

        Point p = PaneArea.PointFromScreen(screen);
        if (p.X < 0 || p.Y < 0 || p.X > PaneArea.ActualWidth || p.Y > PaneArea.ActualHeight)
        {
            return null;
        }

        return PaneArea.InputHitTest(p) is DependencyObject hit ? PaneViewOf(hit) : null;
    }

    // ---- the snap bar ----

    /// <summary>The dragged tab is at the top of the panes (or above them, below the strip), or still around the snap bar.</summary>
    private bool SnapWanted(Point screen)
    {
        if (!PaneArea.IsVisible || PresentationSource.FromVisual(PaneArea) is null)
        {
            return false;
        }

        if (SnapBar.Visibility == Visibility.Visible && PresentationSource.FromVisual(SnapBar) is not null)
        {
            Point b = SnapBar.PointFromScreen(screen);
            if (b.X >= -SnapKeepMargin && b.X <= SnapBar.ActualWidth + SnapKeepMargin
                && b.Y <= SnapBar.ActualHeight + SnapKeepMargin)
            {
                return true;
            }
        }

        Point p = PaneArea.PointFromScreen(screen);
        return p.X >= 0 && p.X <= PaneArea.ActualWidth && p.Y < SnapTriggerHeight;
    }

    private void ShowSnapBar(bool show)
    {
        if (show && _snapZones.Count == 0)
        {
            BuildSnapBar();
        }

        if (!show)
        {
            SetSnapTarget(null);
        }

        SnapBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>One small picture per layout of <see cref="PanePresets"/>, its zones as boxes.</summary>
    private void BuildSnapBar()
    {
        for (int preset = 0; preset < PanePresets.Count; preset++)
        {
            var picture = new Canvas
            {
                Width = SnapPictureWidth,
                Height = SnapPictureHeight,
                Margin = new Thickness(preset == 0 ? 0 : 10, 0, 0, 0),
            };
            var zones = PanePresets.ZonesOf(preset);
            for (int zone = 0; zone < zones.Count; zone++)
            {
                var (x, y, width, height) = zones[zone];
                var box = new Border
                {
                    Width = Math.Max(1, width * SnapPictureWidth - SnapZoneGap),
                    Height = Math.Max(1, height * SnapPictureHeight - SnapZoneGap),
                    CornerRadius = new CornerRadius(3),
                    BorderThickness = new Thickness(1),
                };
                box.SetResourceReference(Border.BackgroundProperty, "Brush.Surface3");
                box.SetResourceReference(Border.BorderBrushProperty, "Brush.BorderStrong");
                Canvas.SetLeft(box, x * SnapPictureWidth + SnapZoneGap / 2);
                Canvas.SetTop(box, y * SnapPictureHeight + SnapZoneGap / 2);
                picture.Children.Add(box);
                _snapZones.Add((preset, zone, box));
            }

            SnapLayouts.Children.Add(picture);
        }
    }

    /// <summary>The zone under a point of the screen (the gaps between zones count as theirs), or null.</summary>
    private (int Preset, int Zone)? SnapZoneAt(Point screen)
    {
        foreach (var (preset, zone, box) in _snapZones)
        {
            if (PresentationSource.FromVisual(box) is null)
            {
                return null;
            }

            Point p = box.PointFromScreen(screen);
            double slack = SnapZoneGap / 2 + 0.5;
            if (p.X >= -slack && p.Y >= -slack && p.X <= box.ActualWidth + slack && p.Y <= box.ActualHeight + slack)
            {
                return (preset, zone);
            }
        }

        return null;
    }

    private void SetSnapTarget((int Preset, int Zone)? target)
    {
        if (target == _snapTarget)
        {
            return;
        }

        foreach (var (preset, zone, box) in _snapZones)
        {
            bool on = target is { } t && t.Preset == preset && t.Zone == zone;
            box.SetResourceReference(Border.BackgroundProperty, on ? "Brush.Accent" : "Brush.Surface3");
        }

        _snapTarget = target;
    }

    // ---- a folder dropped on an empty pane ----

    /// <summary>At most this many of a drag's items are looked at for a folder, for at most <see cref="EmptyPaneProbeMs"/> in all.</summary>
    private const int EmptyPaneProbeItems = 64;

    private const int EmptyPaneProbeMs = 2000;

    /// <summary>
    /// The check for a folder among the drag's items (a drag lists the same items on every DragOver):
    /// it runs off the UI thread (<see cref="FindFirstFolderAsync"/>).
    /// </summary>
    private (IReadOnlyList<string> Sources, Task<FolderProbe> Probe)? _emptyPaneFolder;

    /// <summary>
    /// The answer of <see cref="FindFirstFolderAsync"/>: the first folder, or none. <c>Unsure</c>: the time ran
    /// out (or items were left unchecked) before a folder was found. The empty pane then refuses the drop rather than let it fall through to
    /// the drop that registers (a folder on a slow share would be registered instead of opened).
    /// </summary>
    private readonly record struct FolderProbe(string? Folder, bool Unsure);

    /// <summary>
    /// A drag over an empty pane that carries a folder (a folder card or row of another pane, a 登録フォルダ,
    /// a folder from Explorer): the pane, the check that finds the folder (the first of the items; it may
    /// still run), and the effect to answer (Link, else Copy: never Move, which would let another app
    /// delete what it dragged). Null otherwise, and once the check is sure there is no folder.
    /// </summary>
    private (PaneView View, Task<FolderProbe> Probe, DragDropEffects Effect)? EmptyPaneDropOf(DragEventArgs e)
    {
        if (PaneViewOf(e.OriginalSource as DependencyObject) is not { Pane: { } pane } view || !_vm.IsEmptyPane(pane))
        {
            return null;
        }

        var effect = (e.AllowedEffects & DragDropEffects.Link) != 0 ? DragDropEffects.Link
            : (e.AllowedEffects & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy
            : DragDropEffects.None;
        IReadOnlyList<string>? sources = FileDragOut.Current is { } own ? own.Paths : ExternalPaths(e.Data);
        if (effect == DragDropEffects.None || FolderProbeOf(sources) is not { } probe
            || (AnswerOf(probe) is { Folder: null, Unsure: false }))
        {
            return null;
        }

        return (view, probe, effect);
    }

    /// <summary>The answer once the check is done; null while it runs (a faulted check counts as no folder).</summary>
    private static FolderProbe? AnswerOf(Task<FolderProbe> probe) =>
        probe.IsCompletedSuccessfully ? probe.Result
        : probe.IsCompleted ? new FolderProbe(null, Unsure: false)
        : null;

    private Task<FolderProbe>? FolderProbeOf(IReadOnlyList<string>? sources)
    {
        if (sources is not { Count: > 0 })
        {
            return null;
        }

        if (_emptyPaneFolder is { } known && ReferenceEquals(known.Sources, sources))
        {
            return known.Probe;
        }

        var probe = FindFirstFolderAsync(sources);
        _emptyPaneFolder = (sources, probe);
        return probe;
    }

    /// <summary>
    /// The first folder of a drag's items, looked for off the UI thread: a share that does not answer
    /// must not hold the window and the app the drag comes from. Only the first
    /// <see cref="EmptyPaneProbeItems"/> items, for <see cref="EmptyPaneProbeMs"/> in all. Never faults.
    /// </summary>
    private static async Task<FolderProbe> FindFirstFolderAsync(IReadOnlyList<string> sources)
    {
        bool unsure = false;
        long until = Environment.TickCount64 + EmptyPaneProbeMs;
        foreach (string path in sources.Take(EmptyPaneProbeItems))
        {
            long left = until - Environment.TickCount64;
            if (left <= 0)
            {
                unsure = true;
                break;
            }

            if (await SourceProbe.FolderExistsAsync(path, TimeSpan.FromMilliseconds(left)).ConfigureAwait(false))
            {
                return new FolderProbe(path, Unsure: false);
            }
        }

        // FolderExistsAsync says false on a timeout too: a check that used up the time is not sure, nor one
        // that left items unchecked (a folder further on would otherwise be registered instead of opened).
        return new FolderProbe(null, unsure || Environment.TickCount64 >= until || sources.Count > EmptyPaneProbeItems);
    }

    /// <summary>
    /// DragOver on an empty pane with a folder (or while the check for one still runs): marks the pane.
    /// False when the drag is something else.
    /// </summary>
    private bool DragOverEmptyPane(DragEventArgs e)
    {
        if (EmptyPaneDropOf(e) is not { } open)
        {
            MarkDropView(null);
            return false;
        }

        SetDropMark(null);
        e.Handled = true;
        if (AnswerOf(open.Probe) is { Folder: null })
        {
            MarkDropView(null); // the time ran out: no drop here (OLE then sends no Drop)
            e.Effects = DragDropEffects.None;
            ShowDropHint("フォルダを確かめられませんでした");
            return true;
        }

        MarkDropView(open.View);
        e.Effects = open.Effect;
        ShowDropHint(AnswerOf(open.Probe) is { Folder: { } folder }
            ? $"「{PathTools.DisplayName(folder)}」をこのペインで開く"
            : "フォルダを確かめています…");
        return true;
    }

    /// <summary>
    /// Drop on an empty pane with a folder: it opens there once the drag is over (and the check is
    /// done: a drop while it runs is taken too, and opens nothing if no folder is found; a check whose
    /// time ran out takes the drop and opens nothing). False when the drop is something else.
    /// </summary>
    private bool DropOnEmptyPane(DragEventArgs e)
    {
        var open = EmptyPaneDropOf(e);
        MarkDropView(null);
        _emptyPaneFolder = null;
        if (open is not { View.Pane: { } pane } found)
        {
            return false;
        }

        HideDropHint();
        _externalDrop = null;
        e.Effects = AnswerOf(found.Probe) is { Folder: null } ? DragDropEffects.None : found.Effect;
        e.Handled = true;
        if (FileDragOut.Current is { } own)
        {
            own.OpenedInPane = true; // nothing to move or watch afterwards
        }

        var probe = found.Probe;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _ = OpenWhenFoundAsync(pane, probe));
        return true;
    }

    private async Task OpenWhenFoundAsync(PaneViewModel pane, Task<FolderProbe> probe)
    {
        var answer = await probe;
        if (answer.Folder is { } folder)
        {
            await _vm.OpenInEmptyPaneAsync(pane, folder);
            return;
        }

        AppLog.Info($"Empty pane drop: {(answer.Unsure ? "the items did not answer in time" : "no folder among the items")}.");
        _vm.Message.Info(answer.Unsure ? "フォルダを確かめられなかったため、ペインで開きませんでした。" : "ドラッグした項目にフォルダがないため、ペインで開きませんでした。");
    }
}
