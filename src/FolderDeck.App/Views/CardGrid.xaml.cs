using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using FolderDeck.Core.Input;
using FolderDeck.Core.Layout;
using FolderDeck.Core.Transfer;
using FolderDeck.Shell;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

/// <summary>A row of cards (the unit the grid virtualizes).</summary>
public sealed class CardRow(CardViewModel[] cards)
{
    public CardViewModel[] Cards { get; } = cards;

    /// <summary>The row holds exactly <paramref name="count"/> cards of <paramref name="items"/> from <paramref name="start"/>, the same instances in the same places.</summary>
    public bool Holds(IReadOnlyList<CardViewModel> items, int start, int count)
    {
        if (Cards.Length != count)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            if (!ReferenceEquals(Cards[i], items[start + i]))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Sizes shared by every card of the grid.</summary>
public sealed partial class GridMetrics : ObservableObject
{
    [ObservableProperty]
    private double _cardWidth = 200;

    [ObservableProperty]
    private double _thumbHeight = 266;

    [ObservableProperty]
    private double _iconSize = 80;
}

public partial class CardGrid : UserControl, IItemsView
{
    public const double Gap = 12;

    /// <summary>
    /// Effect the grid reports for a reorder drop. The drag also carries the file drop for other
    /// apps and offers Copy | Link (a top-level card cannot be cut, so never Move: see
    /// <see cref="FileDragOut.EffectsFor"/>), so the grid answers Copy and shows a plain arrow
    /// instead of the copy cursor (GiveFeedback). The source reads the drop index, not the effect.
    /// </summary>
    private const DragDropEffects ReorderEffect = DragDropEffects.Copy;

    /// <summary>Left/right padding of the rows (ItemsPresenter margin) plus the scroll bar.</summary>
    private const double HorizontalChrome = 16 + 4 + 12;

    /// <summary>Height of the band at the top / bottom edge that scrolls while dragging, and the fastest step.</summary>
    private const double AutoScrollZone = 56;
    private const double AutoScrollMaxStep = 24;
    private const double MarkerWidth = 3;

    /// <summary>
    /// More changed rows than this (a card added at the top shifts every row) and the rows are
    /// built anew in one go: one Reset instead of a change notification per row.
    /// </summary>
    private const int MaxReplacedRows = 64;

    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
        nameof(Items), typeof(IReadOnlyList<CardViewModel>), typeof(CardGrid),
        new PropertyMetadata(null, (d, _) => ((CardGrid)d).Rebuild(force: true)));

    public static readonly DependencyProperty CardSizeProperty = DependencyProperty.Register(
        nameof(CardSize), typeof(int), typeof(CardGrid),
        new PropertyMetadata(200, (d, _) => ((CardGrid)d).Rebuild(force: false)));

    public static readonly DependencyProperty CardShapeProperty = DependencyProperty.Register(
        nameof(CardShape), typeof(CardShape), typeof(CardGrid),
        new PropertyMetadata(CardShape.Portrait, (d, _) => ((CardGrid)d).Rebuild(force: false)));

    private readonly DispatcherTimer _autoScrollTimer;
    private ScrollViewer? _scroll;
    private int _columns;
    private double? _pendingOffset;
    private ReorderDrag? _drag;
    private VirtualizingStackPanel? _rowsPanel;

    /// <summary>The rows on screen (the rows host's items source), built with <see cref="_columns"/> cards each.</summary>
    private ObservableCollection<CardRow> _rows = [];

    public CardGrid()
    {
        InitializeComponent();
        SizeChanged += (_, _) => Rebuild(force: false);

        // While collapsed (details mode) the width reads 0, and the items come back before the
        // grid is shown again; shown at the size it had before, no SizeChanged follows.
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                Rebuild(force: false);
            }
            else
            {
                _marquee?.End(); // switched to the details view
            }
        };
        Loaded += (_, _) => AttachScroll();
        PreviewMouseWheel += OnPreviewMouseWheel;
        _autoScrollTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(30) };
        _autoScrollTimer.Tick += (_, _) => AutoScrollStep();
        DragEnter += OnReorderDragOver;
        DragOver += OnReorderDragOver;
        DragLeave += OnReorderDragLeave;
        Drop += OnReorderDrop;
        GiveFeedback += OnReorderGiveFeedback;
    }

    /// <summary>Raised when the grid scrolled (the cascade closes, §9.6 rule 5).</summary>
    public event EventHandler? Scrolled;

    /// <summary>Ctrl + wheel over the grid: +1 grows, -1 shrinks the cards (§6.9).</summary>
    public event Action<int>? CardSizeStepRequested;

    public IReadOnlyList<CardViewModel>? Items
    {
        get => (IReadOnlyList<CardViewModel>?)GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public int CardSize
    {
        get => (int)GetValue(CardSizeProperty);
        set => SetValue(CardSizeProperty, value);
    }

    /// <summary>Portrait (3:4 thumbnail) or square (1:1) cards; the width rule (§6.1) is the same.</summary>
    public CardShape CardShape
    {
        get => (CardShape)GetValue(CardShapeProperty);
        set => SetValue(CardShapeProperty, value);
    }

    public GridMetrics Metrics { get; } = new();

    public double VerticalOffset => _scroll?.VerticalOffset ?? 0;

    public FrameworkElement? RealizedItemAt(MouseEventArgs e) => ItemsViewHitTest.Find(_scroll, RowsHost, e);

    /// <summary>The row of the card (its index divided by the columns) is what the panel brings into view.</summary>
    public FrameworkElement? BringItemIntoView(CardViewModel item)
    {
        if (Items is not { } items || _columns < 1 || !IsVisible)
        {
            return null;
        }

        int index = -1;
        for (int i = 0; i < items.Count; i++)
        {
            if (ReferenceEquals(items[i], item))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return null; // tested before dividing: -1 / n is 0
        }

        _rowsPanel ??= FindDescendant<VirtualizingStackPanel>(RowsHost);
        if (_rowsPanel is null)
        {
            RowsHost.UpdateLayout(); // the items panel exists after the first measure
            _rowsPanel = FindDescendant<VirtualizingStackPanel>(RowsHost);
        }

        return ItemsViewReveal.Reveal(RowsHost, _rowsPanel, index / _columns, item);
    }

    /// <summary>The columns of the last layout (§6.1); the rows are built with exactly this many cards.</summary>
    public int ItemsPerRow => Math.Max(1, _columns);

    /// <summary>A row's pitch includes the gap below it (the row's bottom margin).</summary>
    public int PageRows
    {
        get
        {
            _rowsPanel ??= FindDescendant<VirtualizingStackPanel>(RowsHost);
            return ItemsViewPaging.PageRows(_scroll, _rowsPanel, Metrics.ThumbHeight + Gap);
        }
    }

    public void ScrollTo(double offset)
    {
        if (_scroll is null)
        {
            _pendingOffset = offset;
            return;
        }

        if (offset <= 0)
        {
            _pendingOffset = null; // a later move to the top wins over an offset still waiting for layout
            _scroll.ScrollToTop();
            return;
        }

        // Rows may not be measured yet: apply after layout.
        _pendingOffset = offset;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_pendingOffset is { } o)
            {
                _pendingOffset = null;
                _scroll?.ScrollToVerticalOffset(o);
            }
        });
    }

    /// <summary>Thumbnail request size in pixels for the current card width and DPI (§6.4).</summary>
    public int ThumbPixels => ThumbnailService.Bucket(Metrics.CardWidth * DpiScale);

    public int IconPixels => (int)Math.Min(256, Math.Ceiling(Metrics.IconSize * DpiScale / 48.0) * 48);

    private double DpiScale => VisualTreeHelper.GetDpi(this).DpiScaleX;

    private void AttachScroll()
    {
        if (_scroll is not null)
        {
            return;
        }

        RowsHost.ApplyTemplate();
        _scroll = RowsHost.Template.FindName("PART_Scroll", RowsHost) as ScrollViewer;
        if (_scroll is not null)
        {
            _scroll.ScrollChanged += (_, e) =>
            {
                // ScrollChanged bubbles: the overlay's own list (inside a card) scrolling must not
                // count as the grid scrolling, or the wheel over the overlay would close it.
                if (ReferenceEquals(e.OriginalSource, _scroll) && e.VerticalChange != 0)
                {
                    Scrolled?.Invoke(this, EventArgs.Empty);
                }

                if (_drag is not null)
                {
                    UpdateDropTarget(); // rows moved under the pointer (auto-scroll)
                }
            };
            if (_pendingOffset is { } o)
            {
                ScrollTo(o);
            }
        }
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            return;
        }

        if (_marquee is not null)
        {
            e.Handled = true; // the card size does not change under a marquee (the wheel alone still scrolls)
            return;
        }

        e.Handled = true;
        CardSizeStepRequested?.Invoke(e.Delta > 0 ? 1 : -1);
    }

    /// <summary>
    /// §6.1: columns = max(1, floor((width + 12) / (size + 12))); card width =
    /// (width − 12 × (columns − 1)) / columns.
    /// </summary>
    private void Rebuild(bool force)
    {
        double available = Math.Max(0, ActualWidth - HorizontalChrome);
        if (available <= 0)
        {
            available = Math.Max(CardSize, 1);
        }

        int size = Math.Max(1, CardSize);
        int columns = Math.Max(1, (int)Math.Floor((available + Gap) / (size + Gap)));
        double width = Math.Floor((available - (Gap * (columns - 1))) / columns * 100) / 100;
        width = Math.Max(40, width);

        Metrics.CardWidth = width;
        Metrics.ThumbHeight = CardShapes.ThumbHeight(width, CardShape);
        Metrics.IconSize = Math.Clamp(Math.Round(width * 0.4), 48, 96);

        if (!force && columns == _columns)
        {
            return;
        }

        // A row that holds the same cards in the same places stays, and so do its views (thumbnails,
        // counts and covers): an auto refresh, a batch of the subfolders' matches or a pin redraws
        // only the rows that changed. Other columns change every row: they are built anew.
        bool sameColumns = columns == _columns && ReferenceEquals(RowsHost.ItemsSource, _rows);
        _columns = columns;
        var items = Items ?? [];
        int rowCount = (items.Count + columns - 1) / columns;
        int changed = sameColumns ? ChangedRows(items, columns, rowCount) : int.MaxValue;
        if (changed == 0)
        {
            return; // the same rows: the views, the scroll position and a running marquee stay
        }

        // The rows move or change: the box's content coordinates mean nothing any more. (With no row
        // changed the marquee's list holds the same cards in the same order, so it keeps going.)
        _marquee?.End();
        if (changed > MaxReplacedRows)
        {
            var rows = new List<CardRow>(rowCount);
            for (int r = 0; r < rowCount; r++)
            {
                rows.Add(NewRow(items, columns, r));
            }

            _rows = new ObservableCollection<CardRow>(rows);
            RowsHost.ItemsSource = _rows;
            return;
        }

        // Only the changed rows get new containers (the panel recreates a replaced row's container alone).
        for (int r = 0; r < rowCount; r++)
        {
            int start = r * columns;
            if (r < _rows.Count && _rows[r].Holds(items, start, Math.Min(columns, items.Count - start)))
            {
                continue;
            }

            var row = NewRow(items, columns, r);
            if (r < _rows.Count)
            {
                _rows[r] = row;
            }
            else
            {
                _rows.Add(row);
            }
        }

        while (_rows.Count > rowCount)
        {
            _rows.RemoveAt(_rows.Count - 1);
        }
    }

    /// <summary>How many rows of <see cref="_rows"/> differ from the rows <paramref name="items"/> makes (added and removed ones included).</summary>
    private int ChangedRows(IReadOnlyList<CardViewModel> items, int columns, int rowCount)
    {
        int changed = Math.Abs(rowCount - _rows.Count);
        int common = Math.Min(rowCount, _rows.Count);
        for (int r = 0; r < common && changed <= MaxReplacedRows; r++)
        {
            int start = r * columns;
            if (!_rows[r].Holds(items, start, Math.Min(columns, items.Count - start)))
            {
                changed++;
            }
        }

        return changed;
    }

    private static CardRow NewRow(IReadOnlyList<CardViewModel> items, int columns, int r)
    {
        int start = r * columns;
        var cards = new CardViewModel[Math.Min(columns, items.Count - start)];
        for (int i = 0; i < cards.Length; i++)
        {
            cards[i] = items[start + i];
        }

        return new CardRow(cards);
    }

    // ---- marquee (rubber-band) selection -------------------------------------------------------

    private MarqueeSelector? _marquee;

    public bool IsMarqueeRunning => _marquee is not null;

    public bool BeginMarquee(MouseButtonEventArgs e, MarqueeHandlers handlers)
    {
        AttachScroll();
        if (_marquee is not null || _drag is not null || _scroll is null || !IsVisible || Items is not { } items)
        {
            return false;
        }

        var marquee = MarqueeSelector.TryStart(_scroll, RowsHost, items, MeasureMarquee, e, handlers);
        if (marquee is null)
        {
            return false;
        }

        _marquee = marquee;
        marquee.Finished += () =>
        {
            if (ReferenceEquals(_marquee, marquee))
            {
                _marquee = null;
            }
        };
        return true;
    }

    public void CancelMarquee() => _marquee?.Cancel();

    /// <summary>
    /// The cells now, from a realized row: its laid-out height is the row pitch (the 12 px gap
    /// included) and its first card's width the cell width, so layout rounding at 125 % and more
    /// does not add up over the rows and columns. The rows host's padding does not scroll: the
    /// origin comes from the row's position, never from a constant.
    /// </summary>
    private MarqueeLayout? MeasureMarquee()
    {
        _rowsPanel ??= FindDescendant<VirtualizingStackPanel>(RowsHost);
        if (Items is not { Count: > 0 } items || _columns < 1 || _rowsPanel is not { } panel)
        {
            return null;
        }

        int count = VisualTreeHelper.GetChildrenCount(panel);
        for (int i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(panel, i) is FrameworkElement { IsVisible: true, DataContext: CardRow, ActualHeight: > Gap } row
                && RowsHost.ItemContainerGenerator.IndexFromContainer(row) is int r and >= 0)
            {
                double pitchY = row.ActualHeight;
                double cellWidth = FindDescendant<CardView>(row)?.ActualWidth ?? 0;
                if (cellWidth <= 0)
                {
                    cellWidth = Metrics.CardWidth;
                }

                Point at = row.TranslatePoint(default, RowsHost);
                return new MarqueeLayout(
                    new Point(at.X, at.Y - (r * pitchY)),
                    new CellGrid(_columns, items.Count, cellWidth, pitchY - Gap, cellWidth + Gap, pitchY));
            }
        }

        return null;
    }

    // ---- drag & drop reordering (top level) ---------------------------------------------------

    /// <summary>
    /// Drags <paramref name="card"/> to a new position (blocks until the drop, Esc or a drop
    /// elsewhere) and returns the insertion index in <see cref="Items"/> (0…Count, counted with the
    /// card still in place), or null when the drag was cancelled or dropped outside the grid.
    /// <paramref name="doDragDrop"/> runs the drag with the given source (the grid) and data that
    /// carries <see cref="FileDrag.ReorderFormat"/> next to the file drop: released over the grid it
    /// reorders, released over another app (Explorer, PowerPoint…) that app gets the file.
    /// </summary>
    public int? RunReorderDrag(CardViewModel card, Func<DependencyObject, DragDropEffects> doDragDrop)
    {
        if (_drag is not null || Items is not { Count: > 1 } items || !items.Contains(card))
        {
            return null;
        }

        var layer = AdornerLayer.GetAdornerLayer(this);
        var marker = new DropMarkerAdorner(this, TryFindResource("Brush.Accent") as Brush ?? Brushes.DodgerBlue);
        layer?.Add(marker);
        var drag = new ReorderDrag(marker);
        _drag = drag;
        card.IsDragged = true;
        try
        {
            // The grid is the drag source: the card's own container may be recycled while auto-scrolling.
            doDragDrop(this);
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

    private void OnReorderDragOver(object sender, DragEventArgs e)
    {
        if (_drag is not { } drag || !e.Data.GetDataPresent(FileDrag.ReorderFormat))
        {
            return; // files from Explorer, or a card dragged inside a folder: the window handles them
        }

        e.Effects = ReorderEffect & e.AllowedEffects;
        e.Handled = true;
        drag.Pointer = e.GetPosition(this);
        drag.Inside = true;
        UpdateDropTarget();
        UpdateAutoScroll();
    }

    private void OnReorderDragLeave(object sender, DragEventArgs e)
    {
        if (_drag is not { } drag || !e.Data.GetDataPresent(FileDrag.ReorderFormat))
        {
            return;
        }

        // Every leave counts as leaving: moving from one element of the grid to another raises
        // DragLeave on the old one and then DragEnter on the new one (OnReorderDragOver), which marks
        // the drag inside again. A pointer that really left the grid (toolbar, another window, Esc)
        // gets no DragEnter here, so the marker stays hidden and the auto-scroll stays stopped.
        drag.Inside = false;
        _autoScrollTimer.Stop();
        UpdateDropTarget();
    }

    private void OnReorderDrop(object sender, DragEventArgs e)
    {
        if (_drag is not { } drag || !e.Data.GetDataPresent(FileDrag.ReorderFormat))
        {
            return;
        }

        e.Handled = true;
        drag.Pointer = e.GetPosition(this);
        drag.Inside = true;
        UpdateDropTarget();
        drag.DropIndex = drag.Target;
        e.Effects = drag.DropIndex is null ? DragDropEffects.None : ReorderEffect & e.AllowedEffects;
    }

    /// <summary>
    /// The grid is the source of a reorder drag: over the grid it shows a plain arrow (the accent
    /// bar tells where the card lands) rather than the copy cursor of the Copy effect it answers.
    /// Elsewhere (other apps) the system cursors apply.
    /// </summary>
    private void OnReorderGiveFeedback(object sender, GiveFeedbackEventArgs e)
    {
        if (_drag is { Inside: true } && e.Effects != DragDropEffects.None)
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

        var hit = drag.Inside ? HitTestInsertion(drag.Pointer) : null;
        drag.Target = hit?.Index;
        drag.Marker.Show(hit?.Marker);
    }

    /// <summary>
    /// Where a drop at <paramref name="p"/> (grid coordinates) inserts: the card under the pointer
    /// (left half = before it, right half = after it), the end below the last card. Only realized
    /// row containers are used (rows are virtualized; the dragged card's own row may be gone).
    /// </summary>
    private (int Index, Rect Marker)? HitTestInsertion(Point p)
    {
        var items = Items;
        _rowsPanel ??= FindDescendant<VirtualizingStackPanel>(RowsHost);
        if (items is null || items.Count == 0 || _columns < 1 || _rowsPanel is not { } panel)
        {
            return null;
        }

        int lastRow = (items.Count - 1) / _columns;
        FrameworkElement? hitRow = null;
        FrameworkElement? firstRow = null;
        FrameworkElement? lastRealized = null;
        int hitIndex = -1;
        int firstIndex = int.MaxValue;
        int lastIndex = -1;
        int count = VisualTreeHelper.GetChildrenCount(panel);
        for (int i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(panel, i) is not FrameworkElement { IsVisible: true, DataContext: CardRow } row)
            {
                continue;
            }

            int r = RowsHost.ItemContainerGenerator.IndexFromContainer(row);
            if (r < 0)
            {
                continue;
            }

            double top = row.TranslatePoint(default, this).Y;
            if (p.Y >= top && p.Y < top + row.ActualHeight)
            {
                (hitRow, hitIndex) = (row, r);
                break;
            }

            if (r < firstIndex)
            {
                (firstRow, firstIndex) = (row, r);
            }

            if (r > lastIndex)
            {
                (lastRealized, lastIndex) = (row, r);
            }
        }

        bool toEnd = false;
        if (hitRow is null)
        {
            if (lastRealized is not null && lastIndex == lastRow && p.Y >= lastRealized.TranslatePoint(default, this).Y)
            {
                (hitRow, hitIndex, toEnd) = (lastRealized, lastIndex, true); // empty area after the last card
            }
            else if (firstRow is not null && p.Y < firstRow.TranslatePoint(default, this).Y)
            {
                (hitRow, hitIndex) = (firstRow, firstIndex); // top padding
            }
            else if (lastRealized is not null)
            {
                (hitRow, hitIndex) = (lastRealized, lastIndex);
            }
            else
            {
                return null;
            }
        }

        var cards = ((CardRow)hitRow.DataContext).Cards;
        if (cards.Length == 0)
        {
            return null;
        }

        var origin = hitRow.TranslatePoint(default, this);
        double width = Metrics.CardWidth;
        double pitch = width + Gap;
        int col;
        bool after;
        if (toEnd)
        {
            (col, after) = (cards.Length - 1, true);
        }
        else
        {
            double x = p.X - origin.X;
            col = x <= 0 ? 0 : (int)(x / pitch);
            after = x > (col * pitch) + (width / 2);
            if (col >= cards.Length)
            {
                (col, after) = (cards.Length - 1, true);
            }
        }

        int index = Math.Min(items.Count, (hitIndex * _columns) + col + (after ? 1 : 0));
        double cardLeft = origin.X + (col * pitch);
        double markerX = after ? cardLeft + width + (Gap / 2) : cardLeft - (Gap / 2);
        double height = Math.Max(0, hitRow.ActualHeight - Gap); // the row's bottom margin is the gap
        return (index, new Rect(markerX - (MarkerWidth / 2), origin.Y, MarkerWidth, height));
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
        if (_drag is not { Inside: true } drag || _scroll is null || _scroll.ScrollableHeight <= 0)
        {
            return 0;
        }

        double y = TranslatePoint(drag.Pointer, _scroll).Y;
        double height = _scroll.ActualHeight;
        double zone = Math.Min(AutoScrollZone, height / 4);
        return EdgeScroll.OutsideStep(y, height, inset: zone, ramp: zone, AutoScrollMaxStep);
    }

    private void AutoScrollStep()
    {
        double step = AutoScrollStepSize();
        if (step == 0 || _scroll is null)
        {
            _autoScrollTimer.Stop();
            return;
        }

        _scroll.ScrollToVerticalOffset(Math.Clamp(_scroll.VerticalOffset + step, 0, _scroll.ScrollableHeight));
    }

    private static T? FindDescendant<T>(DependencyObject root)
        where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            if (FindDescendant<T>(child) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    /// <summary>State of the running reorder drag.</summary>
    private sealed class ReorderDrag(DropMarkerAdorner marker)
    {
        public DropMarkerAdorner Marker { get; } = marker;

        /// <summary>Last pointer position in grid coordinates.</summary>
        public Point Pointer { get; set; }

        public bool Inside { get; set; }

        /// <summary>Insertion index under the pointer right now.</summary>
        public int? Target { get; set; }

        /// <summary>Set by the drop; null = cancelled.</summary>
        public int? DropIndex { get; set; }
    }

    /// <summary>The accent bar drawn between cards where the dragged card would land.</summary>
    private sealed class DropMarkerAdorner : Adorner
    {
        private readonly Brush _brush;
        private Rect? _rect;

        public DropMarkerAdorner(UIElement adorned, Brush brush)
            : base(adorned)
        {
            _brush = brush;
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
                drawingContext.DrawRoundedRectangle(_brush, null, r, MarkerWidth / 2, MarkerWidth / 2);
            }
        }
    }
}
