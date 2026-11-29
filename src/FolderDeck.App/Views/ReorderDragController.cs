using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FolderDeck.Core.Input;
using FolderDeck.Core.Transfer;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

/// <summary>
/// The reorder drag of a list (a fixed tab's top level, a folder tab's folder), shared by
/// <see cref="CardGrid"/> and <see cref="DetailsListView"/>: the drag events on the view (the view
/// is the drag source), the accent mark where the item would land, and the auto-scroll near the top
/// and bottom edges. What differs between the views is passed in: where a drop inserts
/// (<c>hitTestInsertion</c>, a bar between cards or a line between rows, in the view's
/// coordinates), which item's middle the pointer is over (<c>itemInMiddleAt</c>), the mark's
/// thickness (its corner radius is half of it) and the height of the band that scrolls.
/// In a folder tab the drag yields to the window's folder drop (MainWindow.FolderDropOf: into a
/// folder, Ctrl's duplicate in place) over the middle of a usable folder item and while a modifier
/// key is held: those events are left unhandled and bubble up to the window.
/// </summary>
internal sealed class ReorderDragController
{
    /// <summary>
    /// Effect the view reports for a reorder drop. The drag also carries the file drop for other
    /// apps and offers Copy | Link, plus Move in a folder tab (its items can be cut: see
    /// <see cref="FolderDeck.Shell.FileDragOut.EffectsFor"/>). Copy is the one answer that is safe in
    /// both: the source never deletes anything after a Copy, whereas a Move answer would ask it to
    /// remove the item. The view shows a plain arrow instead of the copy cursor (GiveFeedback); the
    /// source reads the drop index, not the effect.
    /// </summary>
    private const DragDropEffects ReorderEffect = DragDropEffects.Copy;

    private const DragDropKeyStates ModifierKeys = DragDropKeyStates.ControlKey | DragDropKeyStates.ShiftKey | DragDropKeyStates.AltKey;

    /// <summary>The fastest auto-scroll step (pixels per tick).</summary>
    private const double AutoScrollMaxStep = 24;

    private readonly FrameworkElement _owner;
    private readonly Func<ScrollViewer?> _scroll;
    private readonly Func<Point, (int Index, Rect Marker)?> _hitTestInsertion;
    private readonly Func<Point, CardViewModel?> _itemInMiddleAt;
    private readonly double _markerThickness;
    private readonly double _autoScrollZone;
    private readonly DispatcherTimer _autoScrollTimer;
    private ReorderDrag? _drag;

    /// <param name="owner">The view: the drag source, the element whose coordinates the pointer and the mark use, and the adorned element.</param>
    /// <param name="scroll">The view's scroll viewer (null before its template is applied).</param>
    /// <param name="hitTestInsertion">Where a drop at a point (owner coordinates) inserts, and the mark's rectangle; null = nowhere.</param>
    /// <param name="itemInMiddleAt">
    /// The item whose middle a point (owner coordinates) is over, or null (its edge bands, a gap,
    /// nothing): see <see cref="ItemInMiddle"/>.
    /// </param>
    /// <param name="markerThickness">Thickness of the mark; its corners are rounded by half of it.</param>
    /// <param name="autoScrollZone">Height of the band at the top / bottom edge that scrolls while dragging.</param>
    public ReorderDragController(
        FrameworkElement owner,
        Func<ScrollViewer?> scroll,
        Func<Point, (int Index, Rect Marker)?> hitTestInsertion,
        Func<Point, CardViewModel?> itemInMiddleAt,
        double markerThickness,
        double autoScrollZone)
    {
        _owner = owner;
        _scroll = scroll;
        _hitTestInsertion = hitTestInsertion;
        _itemInMiddleAt = itemInMiddleAt;
        _markerThickness = markerThickness;
        _autoScrollZone = autoScrollZone;
        _autoScrollTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(30) };
        _autoScrollTimer.Tick += (_, _) => AutoScrollStep();
        owner.DragEnter += OnDragOver;
        owner.DragOver += OnDragOver;
        owner.DragLeave += OnDragLeave;
        owner.Drop += OnDrop;
        owner.GiveFeedback += OnGiveFeedback;
    }

    public bool IsRunning => _drag is not null;

    /// <summary>
    /// Drags <paramref name="card"/> to a new position (blocks until the drop, Esc or a drop
    /// elsewhere) and returns the insertion index in <paramref name="items"/> (0…Count, counted with
    /// the item still in place), or null when the drag was cancelled or dropped outside the view.
    /// <paramref name="doDragDrop"/> runs the drag with the given source (the view) and data that
    /// carries <see cref="FileDrag.ReorderFormat"/> next to the file drop: released over the view it
    /// reorders, released over another app (Explorer, PowerPoint…) that app gets the file.
    /// <paramref name="intoFolders"/> (null: never) tells the folder items a drop goes into instead
    /// (the window's folder drop, also with a modifier key held); <paramref name="yieldEnded"/> runs
    /// when the drag takes over again from the window, which then left its folder mark and hint.
    /// </summary>
    public int? Run(
        CardViewModel card,
        IReadOnlyList<CardViewModel>? items,
        Func<DependencyObject, DragDropEffects> doDragDrop,
        Func<CardViewModel, bool>? intoFolders = null,
        Action? yieldEnded = null)
    {
        if (_drag is not null || items is not { Count: > 1 } || !items.Contains(card))
        {
            return null;
        }

        var layer = AdornerLayer.GetAdornerLayer(_owner);
        var marker = new DropMarkerAdorner(_owner, _owner.TryFindResource("Brush.Accent") as Brush ?? Brushes.DodgerBlue, _markerThickness / 2);
        layer?.Add(marker);
        var drag = new ReorderDrag(marker, card, intoFolders, yieldEnded);
        _drag = drag;
        card.IsDragged = true;
        try
        {
            // The view is the drag source: the item's own container may be recycled while auto-scrolling.
            doDragDrop(_owner);
        }
        finally
        {
            _drag = null;
            _autoScrollTimer.Stop();
            card.IsDragged = false;
            layer?.Remove(marker);
        }

        return drag.DropIndex;
    }

    /// <summary>The items moved under the pointer (the view scrolled): the mark follows.</summary>
    public void Refresh() => UpdateDropTarget();

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (_drag is not { } drag || !e.Data.GetDataPresent(FileDrag.ReorderFormat))
        {
            return; // files from Explorer, or a drag that does not reorder: the window handles them
        }

        drag.Pointer = e.GetPosition(_owner);
        drag.Modifier = (e.KeyStates & ModifierKeys) != 0;
        drag.Inside = true;
        UpdateDropTarget();
        UpdateAutoScroll(); // also while yielded
        if (drag.Yielded)
        {
            return; // not handled: MainWindow.OnDragOver → FolderDropOf
        }

        e.Effects = ReorderEffect & e.AllowedEffects;
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        if (_drag is not { } drag || !e.Data.GetDataPresent(FileDrag.ReorderFormat))
        {
            return;
        }

        // Every leave counts as leaving: moving from one element of the view to another raises
        // DragLeave on the old one and then DragEnter on the new one (OnDragOver), which marks the
        // drag inside again. A pointer that really left the view (toolbar, another window, Esc)
        // gets no DragEnter here, so the mark stays hidden and the auto-scroll stays stopped.
        drag.Inside = false;
        _autoScrollTimer.Stop();
        UpdateDropTarget();
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (_drag is not { } drag || !e.Data.GetDataPresent(FileDrag.ReorderFormat))
        {
            return;
        }

        drag.Pointer = e.GetPosition(_owner);
        drag.Modifier = (e.KeyStates & ModifierKeys) != 0;
        drag.Inside = true;
        UpdateDropTarget();
        if (drag.Yielded)
        {
            return; // the window's folder drop takes it (DropIndex stays null: no reorder)
        }

        e.Handled = true;
        drag.DropIndex = drag.Target;
        e.Effects = drag.DropIndex is null ? DragDropEffects.None : ReorderEffect & e.AllowedEffects;
    }

    /// <summary>
    /// The view is the source of a reorder drag: over the view it shows a plain arrow (the accent
    /// mark tells where the item lands) rather than the copy cursor of the Copy effect it answers.
    /// Elsewhere (other apps) and while yielded to the window's folder drop the system cursors apply.
    /// </summary>
    private void OnGiveFeedback(object sender, GiveFeedbackEventArgs e)
    {
        if (_drag is { Inside: true, Yielded: false } && e.Effects != DragDropEffects.None)
        {
            e.UseDefaultCursors = false;
            Mouse.SetCursor(Cursors.Arrow);
            e.Handled = true;
        }
    }

    private void UpdateDropTarget()
    {
        if (_drag is not { } drag)
        {
            return;
        }

        if (drag.Inside)
        {
            // Outside the view the state stays: moving between the view's own elements raises a
            // DragLeave before the DragEnter, and the window's mark would flicker.
            bool yielded = drag.IntoFolders is { } into
                && (drag.Modifier || (_itemInMiddleAt(drag.Pointer) is { } item && !ReferenceEquals(item, drag.Card) && into(item)));
            bool ended = drag.Yielded && !yielded;
            drag.Yielded = yielded;
            if (ended)
            {
                drag.YieldEnded?.Invoke(); // the window's folder mark and hint go: the drag reorders again
            }
        }

        var hit = drag.Inside && !drag.Yielded ? _hitTestInsertion(drag.Pointer) : null;
        drag.Target = hit?.Index;
        drag.Marker.Show(hit?.Marker);
    }

    /// <summary>
    /// The item of the view under <paramref name="p"/> (owner coordinates) when the point is over its
    /// middle: a card without the quarter of its width at either side, a row without the quarter of
    /// its height at the top and bottom (those bands insert before / after it). Null elsewhere.
    /// </summary>
    /// <param name="itemOf">The item an element of the view shows (a card or a row), or null.</param>
    /// <param name="across">True for cards (the bands are left / right), false for rows (top / bottom).</param>
    public static CardViewModel? ItemInMiddle(FrameworkElement owner, Point p, Func<DependencyObject, CardViewModel?> itemOf, bool across)
    {
        if (owner.InputHitTest(p) is not DependencyObject hit)
        {
            return null;
        }

        for (var node = hit; node is not null && !ReferenceEquals(node, owner); node = VisualTreeHelper.GetParent(node))
        {
            if (node is FrameworkElement element && itemOf(element) is { } item)
            {
                var at = element.TranslatePoint(default, owner);
                double offset = across ? p.X - at.X : p.Y - at.Y;
                double size = across ? element.ActualWidth : element.ActualHeight;
                return size > 0 && offset >= size / 4 && offset <= size * 3 / 4 ? item : null;
            }

            if (node is not Visual)
            {
                return null; // a run of text and the like: no visual parent to walk
            }
        }

        return null;
    }

    private void UpdateAutoScroll()
    {
        if (AutoScrollStepSize() == 0)
        {
            _autoScrollTimer.Stop();
        }
        else if (!_autoScrollTimer.IsEnabled)
        {
            _autoScrollTimer.Start();
        }
    }

    /// <summary>Pixels per tick near the top (negative) or bottom (positive) edge; faster closer to the edge.</summary>
    private double AutoScrollStepSize()
    {
        if (_drag is not { Inside: true } drag || _scroll() is not { ScrollableHeight: > 0 } scroll)
        {
            return 0;
        }

        double y = _owner.TranslatePoint(drag.Pointer, scroll).Y;
        double height = scroll.ActualHeight;
        double zone = Math.Min(_autoScrollZone, height / 4);
        return EdgeScroll.OutsideStep(y, height, inset: zone, ramp: zone, AutoScrollMaxStep);
    }

    private void AutoScrollStep()
    {
        double step = AutoScrollStepSize();
        if (step == 0 || _scroll() is not { } scroll)
        {
            _autoScrollTimer.Stop();
            return;
        }

        scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + step, 0, scroll.ScrollableHeight));
    }

    /// <summary>State of the running reorder drag.</summary>
    private sealed class ReorderDrag(DropMarkerAdorner marker, CardViewModel card, Func<CardViewModel, bool>? intoFolders, Action? yieldEnded)
    {
        public DropMarkerAdorner Marker { get; } = marker;

        /// <summary>The dragged item (never a target of its own drop).</summary>
        public CardViewModel Card { get; } = card;

        /// <summary>The folder items a drop goes into (the window's folder drop); null: the drag never yields.</summary>
        public Func<CardViewModel, bool>? IntoFolders { get; } = intoFolders;

        public Action? YieldEnded { get; } = yieldEnded;

        /// <summary>Ctrl, Shift or Alt was held at the last DragOver.</summary>
        public bool Modifier { get; set; }

        /// <summary>The window's folder drop handles the events now (the events are left unhandled).</summary>
        public bool Yielded { get; set; }

        /// <summary>Last pointer position in the owner's coordinates.</summary>
        public Point Pointer { get; set; }

        public bool Inside { get; set; }

        /// <summary>Insertion index under the pointer right now.</summary>
        public int? Target { get; set; }

        /// <summary>Set by the drop; null = cancelled.</summary>
        public int? DropIndex { get; set; }
    }

    /// <summary>The accent bar (between cards) or line (between rows) drawn where the dragged item would land.</summary>
    private sealed class DropMarkerAdorner : Adorner
    {
        private readonly Brush _brush;
        private readonly double _radius;
        private Rect? _rect;

        public DropMarkerAdorner(UIElement adorned, Brush brush, double radius)
            : base(adorned)
        {
            _brush = brush;
            _radius = radius;
            IsHitTestVisible = false;
            IsClipEnabled = true;
        }

        public void Show(Rect? rect)
        {
            if (rect == _rect)
            {
                return;
            }

            _rect = rect;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (_rect is { } r)
            {
                drawingContext.DrawRoundedRectangle(_brush, null, r, _radius, _radius);
            }
        }
    }
}
