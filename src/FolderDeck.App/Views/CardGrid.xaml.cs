using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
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

    /// <summary>Left/right padding of the rows (ItemsPresenter margin) plus the scroll bar.</summary>
    private const double HorizontalChrome = 16 + 4 + 12;

    /// <summary>Height of the band at the top / bottom edge that scrolls while dragging, and the width of the drop bar.</summary>
    private const double AutoScrollZone = 56;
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

    public static readonly DependencyProperty ShowTextPreviewsProperty = DependencyProperty.Register(
        nameof(ShowTextPreviews), typeof(bool), typeof(CardGrid),
        new PropertyMetadata(true, (d, e) => ((CardGrid)d).ForEachCard(card => card.SetTextPreview((bool)e.NewValue))));

    /// <summary>
    /// カード内にプレビューを表示する: text files' cards show their first lines (true) or their icon. The cards
    /// pass it to their VM when realized; a change reaches the realized ones at once.
    /// </summary>
    public bool ShowTextPreviews
    {
        get => (bool)GetValue(ShowTextPreviewsProperty);
        set => SetValue(ShowTextPreviewsProperty, value);
    }

    public static readonly DependencyProperty CropThumbnailsProperty = DependencyProperty.Register(
        nameof(CropThumbnails), typeof(bool), typeof(CardGrid),
        new PropertyMetadata(false, (d, _) => ((CardGrid)d).ApplyCrop()));

    private readonly ItemsViewScroll _scroller;
    private readonly ReorderDragController _reorder;
    private readonly MarqueeSlot _marquee = new();
    private int _columns;
    private VirtualizingStackPanel? _rowsPanel;

    /// <summary>
    /// The rows on screen (the rows host's items source), in the order of <see cref="Rows"/>: a <see cref="CardRow"/>
    /// of up to <see cref="_columns"/> cards, or a group's heading (<see cref="CardGroupView"/>) when the list is grouped.
    /// </summary>
    private ObservableCollection<object> _rows = [];

    /// <summary>The height of a group's heading row (an integer number of device pixels at 100, 125, 150 and 175 %).</summary>
    public static double HeaderHeight => 32;

    /// <summary>The rows of the shown items in <paramref name="columns"/> columns, card rows <paramref name="itemPitch"/> apart.</summary>
    private RowMap Rows(int columns, double itemPitch)
    {
        var items = Items ?? [];
        return RowMap.Build(GroupedCards.SpansOf(items), items.Count, columns, itemPitch, HeaderHeight);
    }

    /// <summary>The object the rows host shows for <paramref name="row"/>: the heading, or the row of cards.</summary>
    private static object RowItem(IReadOnlyList<CardViewModel> items, LayoutRow row) =>
        row.IsHeader ? ((GroupedCards)items).Groups[row.Group] : NewRow(items, row.Start, row.Count);

    /// <summary>The shown <paramref name="current"/> row is already <paramref name="row"/> (the same heading, the same cards in the same places).</summary>
    private static bool Same(object current, IReadOnlyList<CardViewModel> items, LayoutRow row) =>
        row.IsHeader
            ? current is CardGroupView shown && shown == ((GroupedCards)items).Groups[row.Group]
            : current is CardRow cards && cards.Holds(items, row.Start, row.Count);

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
                _marquee.End(); // switched to the details view
            }
        };

        // ScrollChanged bubbles: the overlay's own list (inside a card) scrolling must not count as
        // the grid scrolling, or the wheel over the overlay would close it (ItemsViewScroll checks).
        _scroller = new ItemsViewScroll(
            RowsHost,
            scrolled: () =>
            {
                ScrollHover.Scrolled(); // the cards crossed meanwhile wait for the scrolling to stop
                Scrolled?.Invoke(this, EventArgs.Empty);
            });
        _reorder = new ReorderDragController(
            this,
            () => _scroller.Viewer,
            HitTestInsertion,
            p => ReorderDragController.ItemInMiddle(this, p, d => d is CardView { ViewModel: { } c } ? c : null, across: true),
            MarkerWidth,
            AutoScrollZone);
        _scroller.Changed += _reorder.Refresh; // rows moved under the pointer (auto-scroll)
        Loaded += (_, _) => _scroller.Attach();
        PreviewMouseWheel += OnPreviewMouseWheel;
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

    /// <summary>
    /// カード表示でクロップする: pictures fill the thumbnail area and are cut off (true), or fit inside it
    /// (false). The cards read it when they show a picture (<see cref="CardView"/>).
    /// </summary>
    public bool CropThumbnails
    {
        get => (bool)GetValue(CropThumbnailsProperty);
        set => SetValue(CropThumbnailsProperty, value);
    }

    public GridMetrics Metrics { get; } = new();

    /// <summary>The cards already realized take the new crop at once (the recycled ones on their next bind).</summary>
    private void ApplyCrop() => ForEachCard(card => card.ApplyCrop(CropThumbnails));

    /// <summary>Runs <paramref name="action"/> on every card view in the visual tree (the realized cards).</summary>
    private void ForEachCard(Action<CardView> action)
    {
        var pending = new Stack<DependencyObject>();
        pending.Push(this);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node is CardView card)
            {
                action(card);
                continue;
            }

            for (int i = 0, n = VisualTreeHelper.GetChildrenCount(node); i < n; i++)
            {
                pending.Push(VisualTreeHelper.GetChild(node, i));
            }
        }
    }

    public double VerticalOffset => _scroller.VerticalOffset;

    public FrameworkElement? RealizedItemAt(MouseEventArgs e) => ItemsViewHitTest.Find(_scroller.Viewer, RowsHost, e);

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

        _rowsPanel ??= VisualSearch.FindDescendant<VirtualizingStackPanel>(RowsHost);
        if (_rowsPanel is null)
        {
            RowsHost.UpdateLayout(); // the items panel exists after the first measure
            _rowsPanel = VisualSearch.FindDescendant<VirtualizingStackPanel>(RowsHost);
        }

        return ItemsViewReveal.Reveal(RowsHost, _rowsPanel, Rows(_columns, 1).RowOf(index), item);
    }

    /// <summary>The columns of the last layout (§6.1); the rows are built with exactly this many cards.</summary>
    public int ItemsPerRow => Math.Max(1, _columns);

    /// <summary>A row's pitch includes the gap below it (the row's bottom margin).</summary>
    public int PageRows
    {
        get
        {
            _rowsPanel ??= VisualSearch.FindDescendant<VirtualizingStackPanel>(RowsHost);
            return ItemsViewPaging.PageRows(_scroller.Viewer, _rowsPanel, Metrics.ThumbHeight + Gap);
        }
    }

    public void ScrollTo(double offset) => _scroller.ScrollTo(offset);

    /// <summary>Thumbnail request size in pixels for the current card width and DPI (§6.4).</summary>
    public int ThumbPixels => ThumbnailService.Bucket(Metrics.CardWidth * DpiScale);

    public int IconPixels => (int)Math.Min(256, Math.Ceiling(Metrics.IconSize * DpiScale / 48.0) * 48);

    private double DpiScale => VisualTreeHelper.GetDpi(this).DpiScaleX;

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            return;
        }

        if (_marquee.IsRunning)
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

        // Other columns (the sidebar shown or hidden, the window resized, Ctrl + wheel): the viewer
        // keeps its pixel offset, which now shows other cards, and with fewer rows it is cut to the
        // end (after End and a scroll back up, hiding the sidebar showed the last cards again). The
        // card at the top of the view stays there. Read before the metrics change: the old row pitch.
        var anchor = !force && _columns > 0 && columns != _columns ? TopRowAnchor() : null;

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
        var map = Rows(columns, 1);
        int rowCount = map.Rows.Count;
        int changed = sameColumns ? ChangedRows(items, map) : int.MaxValue;
        if (changed == 0)
        {
            return; // the same rows: the views, the scroll position and a running marquee stay
        }

        // The rows move or change: the box's content coordinates mean nothing any more. (With no row
        // changed the marquee's list holds the same cards in the same order, so it keeps going.)
        _marquee.End();
        if (changed > MaxReplacedRows)
        {
            var rows = new List<object>(rowCount);
            foreach (var row in map.Rows)
            {
                rows.Add(RowItem(items, row));
            }

            _rows = new ObservableCollection<object>(rows);
            RowsHost.ItemsSource = _rows;
            if (anchor is { } a && _scroller.Viewer is { } viewer)
            {
                // Card rows are all the same height: the thumbnail's plus the rest of the card and the gap.
                var placed = Rows(columns, Metrics.ThumbHeight + a.PitchWithoutThumb);
                int at = a.Header ? IndexOfHeader(placed, a.Group) : placed.RowOf(a.Item);
                if (at >= 0)
                {
                    LayoutRow top = placed.Rows[at];
                    viewer.ScrollToVerticalOffset(top.Top + (a.Into * top.Height) + a.Lead);
                }
            }

            return;
        }

        // Only the changed rows get new containers (the panel recreates a replaced row's container alone).
        for (int r = 0; r < rowCount; r++)
        {
            if (r < _rows.Count && Same(_rows[r], items, map.Rows[r]))
            {
                continue;
            }

            var row = RowItem(items, map.Rows[r]);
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

    /// <summary>
    /// The row across the top edge of the view, kept through a change of the columns: the row the first
    /// card of it is in (or the heading of a group), how far (0…1 of a row) it is scrolled past, the card
    /// rows' pitch less the thumbnail (the same at every width) and the offset above the first row (the padding).
    /// </summary>
    private readonly record struct ScrollAnchor(bool Header, int Group, int Item, double Into, double PitchWithoutThumb, double Lead);

    /// <summary>The <see cref="ScrollAnchor"/> of the realized rows; null at the top or before the rows are laid out.</summary>
    private ScrollAnchor? TopRowAnchor()
    {
        if (_scroller.Viewer is not { VerticalOffset: > 0 } viewer || _rowsPanel is null || !IsVisible)
        {
            return null;
        }

        // The card rows' laid-out pitch, from any realized one (a heading is lower).
        double cardPitch = 0;
        foreach (UIElement child in _rowsPanel.Children)
        {
            if (child is FrameworkElement { IsVisible: true, ActualHeight: > 0, DataContext: CardRow } cards)
            {
                cardPitch = cards.ActualHeight;
                break;
            }
        }

        if (cardPitch <= 0)
        {
            return null;
        }

        var map = Rows(_columns, cardPitch);
        foreach (UIElement child in _rowsPanel.Children)
        {
            if (child is not FrameworkElement { IsVisible: true, ActualHeight: > 0 } row)
            {
                continue;
            }

            double top = row.TranslatePoint(default, viewer).Y;
            int index = RowsHost.ItemContainerGenerator.IndexFromContainer(row);
            if (top > 0 || top + row.ActualHeight <= 0 || index < 0 || index >= map.Rows.Count)
            {
                continue;
            }

            LayoutRow at = map.Rows[index];
            double into = -top / row.ActualHeight;
            return new ScrollAnchor(
                at.IsHeader, at.Group, at.Start, into, cardPitch - Metrics.ThumbHeight,
                viewer.VerticalOffset - (at.Top + (into * at.Height)));
        }

        return null;
    }

    private static int IndexOfHeader(RowMap map, int group)
    {
        for (int r = 0; r < map.Rows.Count; r++)
        {
            if (map.Rows[r].IsHeader && map.Rows[r].Group == group)
            {
                return r;
            }
        }

        return -1;
    }

    /// <summary>How many rows of <see cref="_rows"/> differ from the rows of <paramref name="map"/> (added and removed ones included).</summary>
    private int ChangedRows(IReadOnlyList<CardViewModel> items, RowMap map)
    {
        int rowCount = map.Rows.Count;
        int changed = Math.Abs(rowCount - _rows.Count);
        int common = Math.Min(rowCount, _rows.Count);
        for (int r = 0; r < common && changed <= MaxReplacedRows; r++)
        {
            if (!Same(_rows[r], items, map.Rows[r]))
            {
                changed++;
            }
        }

        return changed;
    }

    private static CardRow NewRow(IReadOnlyList<CardViewModel> items, int start, int count)
    {
        var cards = new CardViewModel[count];
        for (int i = 0; i < cards.Length; i++)
        {
            cards[i] = items[start + i];
        }

        return new CardRow(cards);
    }

    // ---- marquee (rubber-band) selection -------------------------------------------------------

    public bool IsMarqueeRunning => _marquee.IsRunning;

    public bool BeginMarquee(MouseButtonEventArgs e, MarqueeHandlers handlers)
    {
        _scroller.Attach();
        if (_reorder.IsRunning || _scroller.Viewer is not { } scroll || !IsVisible || Items is not { } items)
        {
            return false;
        }

        return _marquee.Begin(scroll, RowsHost, items, MeasureMarquee, e, handlers);
    }

    public void CancelMarquee() => _marquee.Cancel();

    /// <summary>
    /// The cells now, from a realized row: its laid-out height is the row pitch (the 12 px gap
    /// included) and its first card's width the cell width, so layout rounding at 125 % and more
    /// does not add up over the rows and columns. The rows host's padding does not scroll: the
    /// origin comes from the row's position, never from a constant.
    /// </summary>
    private MarqueeLayout? MeasureMarquee()
    {
        _rowsPanel ??= VisualSearch.FindDescendant<VirtualizingStackPanel>(RowsHost);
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
                double cellWidth = VisualSearch.FindDescendant<CardView>(row)?.ActualWidth ?? 0;
                if (cellWidth <= 0)
                {
                    cellWidth = Metrics.CardWidth;
                }

                var map = Rows(_columns, pitchY);
                if (r >= map.Rows.Count)
                {
                    continue;
                }

                Point at = row.TranslatePoint(default, RowsHost);
                return new MarqueeLayout(new Point(at.X, at.Y - map.Rows[r].Top), map, cellWidth, pitchY - Gap, cellWidth + Gap);
            }
        }

        return null;
    }

    // ---- drag & drop reordering (a fixed tab's top level, a folder tab's folder) ----------------

    /// <summary>
    /// Drags <paramref name="card"/> to a new position (blocks until the drop, Esc or a drop
    /// elsewhere) and returns the insertion index in <see cref="Items"/> (0…Count, counted with the
    /// card still in place), or null when the drag was cancelled or dropped outside the grid.
    /// <paramref name="doDragDrop"/> runs the drag with the given source (the grid) and data that
    /// carries <see cref="FileDrag.ReorderFormat"/> next to the file drop: released over the grid it
    /// reorders, released over another app (Explorer, PowerPoint…) that app gets the file. Over
    /// the middle of a card <paramref name="intoFolders"/> accepts, or with a modifier key held, the
    /// window's folder drop takes it (<see cref="ReorderDragController"/>).
    /// </summary>
    public int? RunReorderDrag(
        CardViewModel card,
        Func<DependencyObject, DragDropEffects> doDragDrop,
        Func<CardViewModel, bool>? intoFolders = null,
        Action? yieldEnded = null) =>
        _reorder.Run(card, Items, doDragDrop, intoFolders, yieldEnded);

    /// <summary>
    /// Where a drop at <paramref name="p"/> (grid coordinates) inserts: the card under the pointer
    /// (left half = before it, right half = after it), the end below the last card. Only realized
    /// row containers are used (rows are virtualized; the dragged card's own row may be gone).
    /// </summary>
    private (int Index, Rect Marker)? HitTestInsertion(Point p)
    {
        var items = Items;
        _rowsPanel ??= VisualSearch.FindDescendant<VirtualizingStackPanel>(RowsHost);

        // A grouped list cannot be reordered by dragging (PaneViewModel.CanReorder): the rows below assume no headings.
        if (items is null || items.Count == 0 || _columns < 1 || items is GroupedCards { Groups.Count: > 0 } || _rowsPanel is not { } panel)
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
}
