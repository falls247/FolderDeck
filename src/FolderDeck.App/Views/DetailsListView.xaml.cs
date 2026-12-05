using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using FolderDeck.Core.Layout;
using FolderDeck.Core.Ordering;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

/// <summary>
/// Column widths shared by the header and every row of the details list (the rows bind to them).
/// 名前 is first; after it come positions (<see cref="Positions"/>), one per movable column
/// (<see cref="DetailsColumns.DefaultOrder"/>), and each movable column sits at the position its order gives
/// (<see cref="DetailsColumnSlot.Column"/>), so moving a column changes widths and places, never the grid's columns.
/// </summary>
public sealed partial class DetailsMetrics : ObservableObject
{
    [ObservableProperty]
    private GridLength _nameWidth = new(DetailsColumns.Defaults[DetailsColumns.Name]);

    /// <summary>The last column: room for the × of a removable row, otherwise a little padding.</summary>
    [ObservableProperty]
    private GridLength _endWidth = new(DetailsListView.EndPadding);

    /// <summary>The positions after 名前, left to right: each one's width (0 when the column at it is hidden).</summary>
    public IReadOnlyList<DetailsColumnPosition> Positions { get; } = DetailsColumns.DefaultOrder.Select(_ => new DetailsColumnPosition()).ToList();

    /// <summary>
    /// One slot per movable column (<see cref="DetailsColumns.DefaultOrder"/> keys): where it is and whether it is shown.
    /// A <see cref="Dictionary{TKey, TValue}"/>, so that the rows can bind <c>Slots[key]</c>.
    /// </summary>
    public Dictionary<string, DetailsColumnSlot> Slots { get; } = DetailsColumns.DefaultOrder
        .Select((key, i) => new DetailsColumnSlot(key) { Column = DetailsRowView.FirstMovableColumn + i })
        .ToDictionary(slot => slot.Id, StringComparer.Ordinal);
}

/// <summary>A position after 名前 in the details view: its width (the width of the column at it, 0 while that one is hidden).</summary>
public sealed partial class DetailsColumnPosition : ObservableObject
{
    [ObservableProperty]
    private GridLength _width = new(0);
}

/// <summary>
/// A movable column of the details view as drawn: the grid column of its position, and whether it is shown
/// (the rows bind an extra column's values only then).
/// </summary>
public sealed partial class DetailsColumnSlot(string id) : ObservableObject
{
    public string Id { get; } = id;

    [ObservableProperty]
    private int _column;

    [ObservableProperty]
    private bool _isShown;
}

/// <summary>
/// The details view of a tab's items: a header (a click sorts, the grips resize) and one row per
/// item (<see cref="DetailsRowView"/>). The other view of the same items is <see cref="CardGrid"/>;
/// the main window shows one of them and gives the hidden one no items.
/// </summary>
public partial class DetailsListView : UserControl, IItemsView
{
    /// <summary>
    /// Height of a row as set (every row has it). It follows 文字の大きさ: the same value
    /// <see cref="TextScale.Apply"/> gives the rows (resource Size.Details.Row). Layout rounding may
    /// make the laid-out height differ slightly, so positions are stepped by a realized row's ActualHeight.
    /// </summary>
    public static double RowHeight => TextScale.DetailsRowHeight;

    /// <summary>Width of the last column when the rows can be removed (the ×), and when they cannot.</summary>
    public const double CloseColumn = 28;
    public const double EndPadding = 8;

    /// <summary>
    /// Left and right padding of the rows (ItemsPresenter margin) plus the scroll bar (the width
    /// the app's ScrollBar style gives it). The header's margin in XAML mirrors the same numbers.
    /// </summary>
    private const double HorizontalChrome = 12 + 2 + 10;

    /// <summary>Height of the band at the top / bottom edge that scrolls while dragging, and the height of the drop line.</summary>
    private const double AutoScrollZone = 40;
    private const double MarkerHeight = 3;

    // Segoe Fluent Icons: chevron up (ascending) and chevron down (descending).
    private const string AscendingGlyph = "\uE70E";
    private const string DescendingGlyph = "\uE70D";

    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
        nameof(Items), typeof(IReadOnlyList<CardViewModel>), typeof(DetailsListView),
        new PropertyMetadata(null, (d, _) => ((DetailsListView)d).OnItemsChanged()));

    public static readonly DependencyProperty SortModeProperty = DependencyProperty.Register(
        nameof(SortMode), typeof(CardSortMode), typeof(DetailsListView),
        new PropertyMetadata(CardSortMode.Manual, (d, _) => ((DetailsListView)d).UpdateSortMarks()));

    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.Register(
        nameof(Columns), typeof(IReadOnlyDictionary<string, double>), typeof(DetailsListView),
        new PropertyMetadata(null, (d, _) => ((DetailsListView)d).UpdateColumns()));

    public static readonly DependencyProperty ExtraColumnsProperty = DependencyProperty.Register(
        nameof(ExtraColumns), typeof(IReadOnlyList<string>), typeof(DetailsListView),
        new PropertyMetadata(null, (d, _) => ((DetailsListView)d).UpdateColumns()));

    public static readonly DependencyProperty WidenedColumnProperty = DependencyProperty.Register(
        nameof(WidenedColumn), typeof(string), typeof(DetailsListView),
        new PropertyMetadata(null, (d, _) => ((DetailsListView)d).UpdateColumns()));

    /// <summary>
    /// The column the user widened last (<c>details_widened_column</c>), or null: when the list is too narrow,
    /// it keeps its width and the columns right of it give way first (<see cref="DetailsColumns.Arrange"/>).
    /// </summary>
    public string? WidenedColumn
    {
        get => (string?)GetValue(WidenedColumnProperty);
        set => SetValue(WidenedColumnProperty, value);
    }

    public static readonly DependencyProperty ColumnOrderProperty = DependencyProperty.Register(
        nameof(ColumnOrder), typeof(IReadOnlyList<string>), typeof(DetailsListView),
        new PropertyMetadata(null, (d, _) => ((DetailsListView)d).UpdateColumns()));

    /// <summary>
    /// The order of the columns after 名前 (<c>details_column_order</c>, keys of <see cref="DetailsColumns.DefaultOrder"/>),
    /// or null for the default order. Changed by dragging a title (<see cref="ColumnMoved"/>).
    /// </summary>
    public IReadOnlyList<string>? ColumnOrder
    {
        get => (IReadOnlyList<string>?)GetValue(ColumnOrderProperty);
        set => SetValue(ColumnOrderProperty, value);
    }

    /// <summary>
    /// A title was dragged to another place: the column (a <see cref="DetailsColumns.DefaultOrder"/> key) and
    /// the column it goes in front of (null: after the last one). Raised only when the order changes.
    /// </summary>
    public event Action<string, string?>? ColumnMoved;

    /// <summary>The extra columns shown (ids of <see cref="DetailsPropertyColumns"/>), in <see cref="ColumnOrder"/>.</summary>
    public IReadOnlyList<string>? ExtraColumns
    {
        get => (IReadOnlyList<string>?)GetValue(ExtraColumnsProperty);
        set => SetValue(ExtraColumnsProperty, value);
    }

    /// <summary>The header was right-clicked: the column chooser (the element to open it at).</summary>
    public event Action<FrameworkElement>? HeaderMenuRequested;

    /// <summary>The extra columns' titles in the header (index = <see cref="DetailsPropertyColumns.All"/>).</summary>
    private readonly List<(Button Title, TextBlock Text)> _extraHeaders = [];

    /// <summary>The header's grid columns of the positions after 名前 (<see cref="DetailsMetrics.Positions"/>).</summary>
    private readonly List<ColumnDefinition> _positionColumns = [];

    /// <summary>Every movable column's title and grip in the header, by key; placed at the column's position by <see cref="UpdateColumns"/>.</summary>
    private readonly Dictionary<string, (Button Title, Thumb Grip)> _headers = new(StringComparer.Ordinal);

    /// <summary>
    /// The header's positions after 名前 (before the empty * column) and the extra columns' cells: a title
    /// that does not sort (the values arrive late) and a grip; collapsed while the column is hidden.
    /// Every movable title can be dragged to move its column (<see cref="OnTitlePress"/>).
    /// </summary>
    private void BuildHeaders()
    {
        var movable = DetailsColumns.DefaultOrder;
        foreach (UIElement child in HeaderGrid.Children)
        {
            if (Grid.GetColumn(child) >= DetailsRowView.FirstMovableColumn)
            {
                Grid.SetColumn(child, Grid.GetColumn(child) + movable.Count);
            }
        }

        for (int p = 0; p < movable.Count; p++)
        {
            var definition = new ColumnDefinition { Width = new GridLength(0) };
            HeaderGrid.ColumnDefinitions.Insert(DetailsRowView.FirstMovableColumn + p, definition);
            _positionColumns.Add(definition);
        }

        _headers[DetailsColumns.Modified] = (ModifiedHeader, ModifiedGrip);
        _headers[DetailsColumns.Type] = (TypeHeader, TypeGrip);
        _headers[DetailsColumns.Size] = (SizeHeader, SizeGrip);
        var cellStyle = (Style)Resources["HeaderCell"];
        var gripStyle = (Style)Resources["HeaderGrip"];
        foreach (var column in DetailsPropertyColumns.All)
        {
            var text = new TextBlock { Text = column.Title };
            var title = new Button
            {
                Style = cellStyle,
                Content = text,
                Tag = column.Id,
                Cursor = Cursors.Arrow,
                ToolTip = "ドラッグで列を移動、右クリックで表示する列を選択（この列では並べ替えできません）",
                HorizontalContentAlignment = column.AlignRight ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Visibility = Visibility.Collapsed,
            };
            System.Windows.Automation.AutomationProperties.SetName(title, column.Title);
            HeaderGrid.Children.Add(title);
            var grip = new Thumb { Style = gripStyle, Tag = column.Id, Visibility = Visibility.Collapsed };
            grip.DragStarted += OnGripDragStarted;
            grip.DragDelta += OnGripDragDelta;
            grip.DragCompleted += OnGripDragCompleted;
            HeaderGrid.Children.Add(grip);
            _extraHeaders.Add((title, text));
            _headers[column.Id] = (title, grip);
        }

        foreach (var (title, _) in _headers.Values)
        {
            title.PreviewMouseLeftButtonDown += OnTitlePress;
            title.PreviewMouseMove += OnTitleMove;
        }

        HeaderBar.MouseMove += OnColumnMoveDrag;
        HeaderBar.MouseLeftButtonUp += OnColumnMoveDrop;
        // LostMouseCapture bubbles: the title losing the capture to the header (OnTitleMove) must not end the move.
        HeaderBar.LostMouseCapture += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, HeaderBar))
            {
                EndColumnMove();
            }
        };
        Grid.SetColumnSpan(ColumnDropMarker, HeaderGrid.ColumnDefinitions.Count);

        // Every grip above every title: a grip reaches 4 px into the column on its right (its margin),
        // and the titles added here after the grips of the XAML would otherwise cover that half.
        foreach (var grip in HeaderGrid.Children.OfType<Thumb>())
        {
            Panel.SetZIndex(grip, 1);
            grip.PreviewMouseLeftButtonDown += OnGripPress; // a double-click fits the column (FitColumn)
        }
    }

    /// <summary>Windows' own names of the extra columns (as Explorer's headers), once they are read.</summary>
    public void SetExtraTitles(IReadOnlyDictionary<string, string> titles)
    {
        var columns = DetailsPropertyColumns.All;
        for (int i = 0; i < columns.Count && i < _extraHeaders.Count; i++)
        {
            if (titles.TryGetValue(columns[i].Id, out string? title) && title.Length > 0)
            {
                _extraHeaders[i].Text.Text = title;
                System.Windows.Automation.AutomationProperties.SetName(_extraHeaders[i].Title, title);
            }
        }
    }

    private void OnHeaderRightUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true; // not the blank area's menu (MainWindow.OnContentRightUp)
        HeaderMenuRequested?.Invoke(HeaderBar);
    }

    private readonly ItemsViewScroll _scroller;
    private readonly ReorderDragController _reorder;
    private readonly MarqueeSlot _marquee = new();
    private VirtualizingStackPanel? _rowsPanel;
    private ColumnResize? _resize;

    public DetailsListView()
    {
        InitializeComponent();
        BuildHeaders();
        SizeChanged += (_, _) => UpdateColumns();

        // While collapsed (card modes) the width reads 0, and the items arrive before the list is
        // shown; shown at the size it had before, no SizeChanged follows.
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                UpdateColumns();
            }
            else
            {
                _marquee.End(); // switched to a card view
            }
        };
        _scroller = new ItemsViewScroll(
            RowsHost,
            scrolled: () =>
            {
                ScrollHover.Scrolled(); // the rows crossed meanwhile wait for the scrolling to stop
                Scrolled?.Invoke(this, EventArgs.Empty);
            });
        _reorder = new ReorderDragController(
            this,
            () => _scroller.Viewer,
            HitTestInsertion,
            p => ReorderDragController.ItemInMiddle(this, p, d => d is DetailsRowView { ViewModel: { } c } ? c : null, across: false),
            MarkerHeight,
            AutoScrollZone);
        _scroller.Changed += _reorder.Refresh; // rows moved under the pointer (auto-scroll)
        Loaded += (_, _) => _scroller.Attach();
        UpdateSortMarks();
    }

    /// <summary>Raised when the list scrolled (a list beside a row no longer sits beside it).</summary>
    public event EventHandler? Scrolled;

    /// <summary>A column title was clicked.</summary>
    public event Action<SortColumn>? HeaderClicked;

    /// <summary>A column was resized (the <see cref="DetailsColumns"/> key and the new width), once, when the grip is released.</summary>
    public event Action<string, double>? ColumnResized;

    /// <summary>The items to show, or null while the list is hidden (then it holds no rows).</summary>
    public IReadOnlyList<CardViewModel>? Items
    {
        get => (IReadOnlyList<CardViewModel>?)GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    /// <summary>The sort mode of the shown tab: the title of its column carries the direction mark.</summary>
    public CardSortMode SortMode
    {
        get => (CardSortMode)GetValue(SortModeProperty);
        set => SetValue(SortModeProperty, value);
    }

    /// <summary>
    /// The stored widths of the columns, 名前 included (<see cref="DetailsColumns"/> keys). They are
    /// drawn through <see cref="DetailsColumns.Arrange"/>, so a narrow window shows them smaller
    /// without changing what is stored.
    /// </summary>
    public IReadOnlyDictionary<string, double>? Columns
    {
        get => (IReadOnlyDictionary<string, double>?)GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    public DetailsMetrics Metrics { get; } = new();

    public double VerticalOffset => _scroller.VerticalOffset;

    public FrameworkElement? RealizedItemAt(MouseEventArgs e) => ItemsViewHitTest.Find(_scroller.Viewer, RowsHost, e);

    /// <summary>One row per item: the item's index is the row the panel brings into view.</summary>
    public FrameworkElement? BringItemIntoView(CardViewModel item)
    {
        if (Items is not { } items || !IsVisible)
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

        _rowsPanel ??= VisualSearch.FindDescendant<VirtualizingStackPanel>(RowsHost);
        if (_rowsPanel is null && index >= 0)
        {
            RowsHost.UpdateLayout(); // the items panel exists after the first measure
            _rowsPanel = VisualSearch.FindDescendant<VirtualizingStackPanel>(RowsHost);
        }

        // Grouped: the headings are rows too, so the item's row is further down than its index.
        int row = index < 0 ? -1 : Rows(1).RowOf(index);
        return ItemsViewReveal.Reveal(RowsHost, _rowsPanel, row, item);
    }

    /// <summary>One item per row: ↑ ↓ step one item, as ← → do.</summary>
    public int ItemsPerRow => 1;

    public int PageRows
    {
        get
        {
            _rowsPanel ??= VisualSearch.FindDescendant<VirtualizingStackPanel>(RowsHost);
            return ItemsViewPaging.PageRows(_scroller.Viewer, _rowsPanel, RowHeight);
        }
    }

    public void ScrollTo(double offset) => _scroller.ScrollTo(offset);

    private void OnItemsChanged()
    {
        _marquee.End(); // another list: the box's rows mean nothing any more
        RowsHost.ItemsSource = WithHeadings(Items);
        UpdateColumns(); // the × column is there only for removable rows
    }

    /// <summary>
    /// The rows of <paramref name="items"/>: the items themselves, or for a grouped list each group's heading
    /// (<see cref="CardGroupView"/>) followed by its items (none while collapsed), in the order of <see cref="Rows"/>.
    /// </summary>
    private static System.Collections.IEnumerable? WithHeadings(IReadOnlyList<CardViewModel>? items)
    {
        if (items is not GroupedCards { Groups.Count: > 0 } grouped)
        {
            return items;
        }

        var rows = new List<object>(grouped.Count + grouped.Groups.Count);
        foreach (var group in grouped.Groups)
        {
            rows.Add(group);
            for (int i = group.Start; i < group.Start + group.Count; i++)
            {
                rows.Add(grouped[i]);
            }
        }

        return rows;
    }

    /// <summary>The rows of the shown items (a heading is as high as a row): row i of the map is container i of the rows host.</summary>
    private RowMap Rows(double pitch)
    {
        var items = Items ?? [];
        return RowMap.Build(GroupedCards.SpansOf(items), items.Count, 1, pitch, pitch);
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
    /// The rows now, from a realized row: one column whose cell is the row's shown columns, the pitch is the
    /// row's laid-out height (not <see cref="RowHeight"/>: see <see cref="HitTestInsertion"/>).
    /// </summary>
    private MarqueeLayout? MeasureMarquee()
    {
        _rowsPanel ??= VisualSearch.FindDescendant<VirtualizingStackPanel>(RowsHost);
        if (Items is not { Count: > 0 } items || _rowsPanel is not { } panel)
        {
            return null;
        }

        int count = VisualTreeHelper.GetChildrenCount(panel);
        for (int i = 0; i < count; i++)
        {
            // An item's row (a heading has no columns to measure the cell's width from).
            if (VisualTreeHelper.GetChild(panel, i) is FrameworkElement { IsVisible: true, ActualHeight: > 0, ActualWidth: > 0 } row
                && RowsHost.ItemContainerGenerator.IndexFromContainer(row) is int at and >= 0
                && VisualSearch.FindDescendant<DetailsRowView>(row) is { } view)
            {
                double pitch = row.ActualHeight;
                var rows = Rows(pitch);
                if (at >= rows.Rows.Count)
                {
                    continue;
                }

                Point o = row.TranslatePoint(default, RowsHost);
                // As in Explorer, a row is touched only on its shown columns, not on the empty column right
                // of them: a box started there selects rows once it reaches the columns.
                double width = Math.Clamp(view.TranslatePoint(new Point(view.ContentRight, 0), row).X, 1, row.ActualWidth);
                return new MarqueeLayout(new Point(o.X, o.Y - rows.Rows[at].Top), rows, width, pitch, row.ActualWidth);
            }
        }

        return null;
    }

    // ---- columns: widths, sort marks, resizing ------------------------------------------------

    /// <summary>
    /// Applies the column widths to the header and, through <see cref="Metrics"/>, to the rows:
    /// the stored widths (or the ones of the running resize), fitted to the width of the list. A list
    /// too narrow for every column at its smallest (a narrow pane) hides columns from the right
    /// (<see cref="DetailsColumns.Arrange"/>): 0 wide, without their titles and grips.
    /// </summary>
    private void UpdateColumns()
    {
        // Every item of a list comes from the same place, so the first one tells whether rows have a ×.
        double end = Items is { Count: > 0 } items && items[0].CanRemove ? CloseColumn : EndPadding;
        var widths = _resize?.Widths ?? Columns ?? DetailsColumns.Defaults;
        var extras = ExtraColumns ?? [];
        var order = DetailsColumns.NormalizeOrder(ColumnOrder);
        double available = ActualWidth - HorizontalChrome - end;
        var layout = available > 0
            ? DetailsColumns.Arrange(available, widths, extras, priority: _resize?.Key ?? WidenedColumn, order: order)
            : new DetailsColumnLayout(DetailsColumns.Normalize(widths), new HashSet<string>()); // not laid out yet
        var shown = layout.Widths;

        for (int p = 0; p < order.Count && p < _positionColumns.Count; p++)
        {
            string key = order[p];
            bool on = (DetailsColumns.IsBase(key) || extras.Contains(key)) && !layout.Hidden.Contains(key);
            var width = new GridLength(on ? shown[key] : 0);
            Metrics.Positions[p].Width = _positionColumns[p].Width = width;
            var slot = Metrics.Slots[key];
            slot.Column = DetailsRowView.FirstMovableColumn + p;
            slot.IsShown = on;

            // A hidden column is 0 wide in the rows too (their cells are clipped away); its title and grip go.
            var (title, grip) = _headers[key];
            Grid.SetColumn(title, slot.Column);
            Grid.SetColumn(grip, slot.Column);
            title.Visibility = grip.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        Metrics.NameWidth = HeaderName.Width = new GridLength(shown[DetailsColumns.Name]);
        Metrics.EndWidth = HeaderEnd.Width = new GridLength(end);
    }

    /// <summary>Marks the title of the sorted column with its direction (none in the manual order).</summary>
    private void UpdateSortMarks()
    {
        var mode = SortMode;
        SortColumn? sorted = CardSortModes.ColumnOf(mode);
        string glyph = CardSortModes.IsDescending(mode) ? DescendingGlyph : AscendingGlyph;
        Mark(NameHeader, NameArrow, SortColumn.Name);
        Mark(ModifiedHeader, ModifiedArrow, SortColumn.Modified);
        Mark(TypeHeader, TypeArrow, SortColumn.Type);
        Mark(SizeHeader, SizeArrow, SortColumn.Size);

        void Mark(Button title, TextBlock arrow, SortColumn column)
        {
            bool on = sorted == column;
            arrow.Text = glyph;
            arrow.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            title.SetResourceReference(ForegroundProperty, on ? "Brush.Text" : "Brush.Muted");
        }
    }

    private void OnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (_move is { Started: true })
        {
            return; // the end of a column move, not a click
        }

        SortColumn column =
            ReferenceEquals(sender, ModifiedHeader) ? SortColumn.Modified
            : ReferenceEquals(sender, TypeHeader) ? SortColumn.Type
            : ReferenceEquals(sender, SizeHeader) ? SortColumn.Size
            : SortColumn.Name;
        HeaderClicked?.Invoke(column);
    }

    /// <summary>
    /// A grip is dragged. Each grip sits on the right edge of a column and resizes that column (the
    /// one on its left), as in Explorer: the columns to its left do not move, so the grip follows the
    /// pointer. Only the dragged column's stored width changes. It can grow past the empty space right of
    /// the last column, up to the right edge of the list: the dragged column is the priority of
    /// <see cref="DetailsColumns.Arrange"/>, so the columns right of it are drawn narrower, then hidden
    /// (their stored widths stay, and come back when the column is narrowed or the list grows). The new
    /// width is measured from the width as shown and the pointer against the list (which does not move),
    /// and is reported once at the end (and the column becomes <see cref="WidenedColumn"/> when it grew).
    /// While dragging, the list is drawn exactly as it will be once the width is stored: the stored
    /// widths with only the dragged one replaced, through <see cref="DetailsColumns.Arrange"/>. So when
    /// the window is too narrow for the stored widths (名前 shown narrower than stored), narrowing
    /// another column gives the space back to 名前 first and the grip stays put until 名前 is back to
    /// its stored width; the other stored widths are never changed by a drag.
    /// </summary>
    private void OnGripDragStarted(object sender, DragStartedEventArgs e)
    {
        if (sender is not Thumb { Tag: string key })
        {
            return;
        }

        if (ResizeBounds(key) is not { } bounds)
        {
            return;
        }

        var stored = DetailsColumns.Normalize(Columns ?? DetailsColumns.Defaults);
        _resize = new ColumnResize(key, bounds.Start, Mouse.GetPosition(this).X, bounds.MaxWidth, stored[key], stored);
    }

    /// <summary>
    /// The column's width as shown and the widest it may get: up to the right edge of the list (the columns
    /// left of it stay as shown, the ones right of it give way: Arrange's priority). Null for a hidden column.
    /// </summary>
    private (double Start, double MaxWidth)? ResizeBounds(string key)
    {
        // The width as shown, and what is left of the column (名前 and the positions before it).
        double start, left;
        if (key == DetailsColumns.Name)
        {
            (start, left) = (Metrics.NameWidth.Value, 0);
        }
        else
        {
            int at = DetailsColumns.NormalizeOrder(ColumnOrder).IndexOf(key);
            if (at < 0)
            {
                return null;
            }

            start = Metrics.Positions[at].Width.Value;
            left = Metrics.NameWidth.Value + Metrics.Positions.Take(at).Sum(p => p.Width.Value);
        }

        double room = ActualWidth - HorizontalChrome - Metrics.EndWidth.Value - left;
        return (start, Math.Min(DetailsColumns.MaxOf(key), Math.Max(start, Math.Floor(room))));
    }

    // ---- fitting a column to its content (double-click a grip) ----------------------------------

    /// <summary>The second press of a double-click on a grip fits its column; handled, so that no drag starts from it.</summary>
    private void OnGripPress(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not Thumb { Tag: string key } || _resize is not null)
        {
            return;
        }

        e.Handled = true;
        FitColumn(key);
    }

    /// <summary>
    /// As Explorer: the column becomes as wide as its widest value among the items shown (or its title), within
    /// its min / max and up to the right edge of the list (as far as a drag could). Stored like a drag
    /// (ColumnResized: a column made wider becomes WidenedColumn). Extra columns' values not read yet count as empty.
    /// </summary>
    private void FitColumn(string key)
    {
        if (ResizeBounds(key) is not { } bounds)
        {
            return;
        }

        double min = DetailsColumns.MinOf(key);
        double content = Math.Max(TitleWidth(key), ContentWidth(key, Items ?? []));
        double width = Math.Min(bounds.MaxWidth, Math.Ceiling(Math.Clamp(content, min, Math.Max(min, bounds.MaxWidth))));
        ColumnResized?.Invoke(key, width); // the stored width again changes nothing (SetDetailsColumnWidth)
    }

    /// <summary>The title's own width (its padding and the sort arrow included), measured unconstrained.</summary>
    private double TitleWidth(string key)
    {
        Button? title = key == DetailsColumns.Name ? NameHeader : _headers.TryGetValue(key, out var header) ? header.Title : null;
        if (title is null)
        {
            return 0;
        }

        title.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double width = title.DesiredSize.Width;
        title.InvalidateMeasure(); // measured again at the column's width by the next layout pass
        return width;
    }

    /// <summary>
    /// The widest cell of the column over <paramref name="items"/>, as DetailsRowView draws it: the name cell's
    /// padding, icon and 📌 around the name (Size.Details.NameFont), the other cells' margin around the text
    /// (Size.Details.CellFont). The 状態 column shows a mark, not text: its title decides. A name with a sub line
    /// after it (the place of a match of the search of the subfolders, 「重複 #n（i/k）」, the use of a top list;
    /// Size.Details.SubFont) counts with it: the row draws it in the same column.
    /// </summary>
    private double ContentWidth(string key, IReadOnlyList<CardViewModel> items)
    {
        bool isName = key == DetailsColumns.Name;
        if (items.Count == 0 || DetailsPropertyColumns.All.Any(c => c.Id == key && c.IsSyncMark))
        {
            return 0;
        }

        double size = TryFindResource(isName ? "Size.Details.NameFont" : "Size.Details.CellFont") is double s ? s : FontSize;
        var typeface = new Typeface(FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double subSize = TryFindResource(TextScale.DetailsSubFontKey) is double sub ? sub : size;
        var measured = new Dictionary<string, double>(StringComparer.Ordinal); // many rows share a value (種類, 日付)
        var measuredSub = new Dictionary<string, double>(StringComparer.Ordinal);
        double widest = 0;
        foreach (var item in items)
        {
            string text = key switch
            {
                DetailsColumns.Name => item.Name,
                DetailsColumns.Modified => item.ModifiedText,
                DetailsColumns.Type => item.TypeText,
                DetailsColumns.Size => item.SizeColumnText,
                _ => item.Props.TryGetValue(key, out string value) ? value : string.Empty, // without asking: no reads start
            } ?? string.Empty;
            if (!measured.TryGetValue(text, out double width))
            {
                width = text.Length == 0 ? 0 : new FormattedText(
                    text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, size,
                    Brushes.Black, pixelsPerDip).WidthIncludingTrailingWhitespace;
                measured[text] = width;
            }

            if (isName && item.IsPinned)
            {
                width += PinWidth;
            }

            if (isName && !string.IsNullOrEmpty(item.SubText))
            {
                if (!measuredSub.TryGetValue(item.SubText, out double subWidth))
                {
                    subWidth = new FormattedText(
                        item.SubText, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, subSize,
                        Brushes.Black, pixelsPerDip).WidthIncludingTrailingWhitespace;
                    measuredSub[item.SubText] = subWidth;
                }

                width += SubChrome + subWidth;
            }

            widest = Math.Max(widest, width);
        }

        // + 1: the text's own width is rounded when drawn; without it the fitted text may end in an ellipsis
        return widest + (isName ? NameCellChrome : CellChrome) + 1;
    }

    /// <summary>The name cell around the text (DetailsRowView.xaml): padding 6 + 8, the 16 px icon and its 7 px gap.</summary>
    private const double NameCellChrome = 6 + 16 + 7 + 8;

    /// <summary>📌 after a pinned name: its 8 px gap and the 26 px button (Btn.CardPin).</summary>
    private const double PinWidth = 8 + 26;

    /// <summary>The sub line after the name cell: its margin 4 + 8 (DetailsRowView.xaml) and 1 for its own rounding.</summary>
    private const double SubChrome = 4 + 8 + 1;

    /// <summary>A cell's margin (the Cell style of DetailsRowView.xaml).</summary>
    private const double CellChrome = 8 + 8;

    private void OnGripDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_resize is not { } resize)
        {
            return;
        }

        // Math.Max keeps Clamp's bounds ordered; the outer Min keeps the column inside the empty space.
        double min = DetailsColumns.MinOf(resize.Key);
        double width = resize.StartWidth + (Mouse.GetPosition(this).X - resize.StartX);
        resize.Widths[resize.Key] = Math.Min(
            resize.MaxWidth, Math.Round(Math.Clamp(width, min, Math.Max(min, resize.MaxWidth))));
        UpdateColumns();
    }

    private void OnGripDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_resize is not { } resize)
        {
            return;
        }

        _resize = null;
        if (!e.Canceled && resize.Widths[resize.Key] != resize.StoredWidth)
        {
            ColumnResized?.Invoke(resize.Key, resize.Widths[resize.Key]);
        }

        UpdateColumns(); // back to the stored widths (the new one included, once it is stored)
    }

    // ---- moving a column (drag a title) ---------------------------------------------------------

    /// <summary>The title pressed (its column's key) and where (header coordinates); Started once it moved far enough.</summary>
    private sealed class ColumnMove(string key, double startX)
    {
        public string Key { get; } = key;

        public double StartX { get; } = startX;

        public bool Started { get; set; }
    }

    private ColumnMove? _move;

    /// <summary>
    /// A movable column's title is pressed: it may become a drag (<see cref="OnTitleMove"/>). Not handled,
    /// so that a press that does not move still clicks (sorts).
    /// </summary>
    private void OnTitlePress(object sender, MouseButtonEventArgs e)
    {
        _move = sender is Button { Tag: string key } && _resize is null ? new ColumnMove(key, e.GetPosition(HeaderGrid).X) : null;
    }

    /// <summary>
    /// The pointer moved on a pressed title: past the drag distance, the header takes the mouse capture
    /// (the button loses it, so no click follows) and the drag runs on the header (<see cref="OnColumnMoveDrag"/>).
    /// </summary>
    private void OnTitleMove(object sender, MouseEventArgs e)
    {
        if (_move is not { Started: false } move)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _move = null;
            return;
        }

        if (Math.Abs(e.GetPosition(HeaderGrid).X - move.StartX) < SystemParameters.MinimumHorizontalDragDistance)
        {
            return;
        }

        move.Started = true;
        _headers[move.Key].Title.Opacity = 0.5;
        if (!HeaderBar.CaptureMouse())
        {
            EndColumnMove();
            return;
        }

        ShowDropMarker(e.GetPosition(HeaderGrid).X);
        e.Handled = true;
    }

    private void OnColumnMoveDrag(object sender, MouseEventArgs e)
    {
        if (_move is { Started: true })
        {
            ShowDropMarker(e.GetPosition(HeaderGrid).X);
        }
    }

    private void OnColumnMoveDrop(object sender, MouseButtonEventArgs e)
    {
        if (_move is not { Started: true } move)
        {
            return;
        }

        e.Handled = true;
        var (before, _) = DropTarget(e.GetPosition(HeaderGrid).X);
        var order = DetailsColumns.NormalizeOrder(ColumnOrder);
        bool changed = !DetailsColumns.Move(order, move.Key, before).SequenceEqual(order);
        EndColumnMove(); // releases the capture (LostMouseCapture comes back here and finds nothing)
        if (changed)
        {
            ColumnMoved?.Invoke(move.Key, before);
        }
    }

    /// <summary>Ends a column move (dropped, or the capture was lost): the title and the marker go back.</summary>
    private void EndColumnMove()
    {
        if (_move is not { } move)
        {
            return;
        }

        _move = null;
        _headers[move.Key].Title.Opacity = 1;
        ColumnDropMarker.Visibility = Visibility.Collapsed;
        if (HeaderBar.IsMouseCaptured)
        {
            HeaderBar.ReleaseMouseCapture();
        }
    }

    private void ShowDropMarker(double x)
    {
        var (_, edge) = DropTarget(x);
        ColumnDropMarker.Margin = new Thickness(Math.Max(0, edge - 1), 4, 0, 4);
        ColumnDropMarker.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Where a title dropped at <paramref name="x"/> (header coordinates) goes: in front of the shown column
    /// whose middle is right of <paramref name="x"/>, or after the last one (null), and the boundary's x.
    /// Never in front of 名前, which stays first.
    /// </summary>
    private (string? Before, double Edge) DropTarget(double x)
    {
        var order = DetailsColumns.NormalizeOrder(ColumnOrder);
        double edge = Metrics.NameWidth.Value;
        for (int p = 0; p < order.Count && p < Metrics.Positions.Count; p++)
        {
            double width = Metrics.Positions[p].Width.Value;
            if (width <= 0)
            {
                continue; // a hidden column
            }

            if (x < edge + (width / 2))
            {
                return (order[p], edge);
            }

            edge += width;
        }

        return (null, edge);
    }

    // ---- drag & drop reordering (a fixed tab's top level, a folder tab's folder) ----------------

    /// <summary>
    /// Drags <paramref name="card"/> to a new position (blocks until the drop, Esc or a drop
    /// elsewhere) and returns the insertion index in <see cref="Items"/> (0…Count, counted with the
    /// row still in place), or null when the drag was cancelled or dropped outside the list. A line
    /// between two rows shows where the row would land. The list is the drag source: the row's own
    /// container may be recycled while auto-scrolling. Over the middle of a row
    /// <paramref name="intoFolders"/> accepts, or with a modifier key held, the window's folder drop
    /// takes it (<see cref="ReorderDragController"/>).
    /// </summary>
    public int? RunReorderDrag(
        CardViewModel card,
        Func<DependencyObject, DragDropEffects> doDragDrop,
        Func<CardViewModel, bool>? intoFolders = null,
        Action? yieldEnded = null) =>
        _reorder.Run(card, Items, doDragDrop, intoFolders, yieldEnded);

    /// <summary>
    /// Where a drop at <paramref name="p"/> (list coordinates) inserts: at the row boundary nearest
    /// to the pointer (above the first row = 0, below the last = Count). Every row is as high as
    /// any realized one, so one realized row is enough to know where all of them are
    /// (rows are virtualized: the one under the pointer is realized, the dragged one may be gone).
    /// </summary>
    private (int Index, Rect Marker)? HitTestInsertion(Point p)
    {
        var items = Items;
        _rowsPanel ??= VisualSearch.FindDescendant<VirtualizingStackPanel>(RowsHost);

        // A grouped list cannot be reordered by dragging (PaneViewModel.CanReorder): the rows below assume no headings.
        if (items is null || items.Count == 0 || items is GroupedCards { Groups.Count: > 0 } || _rowsPanel is not { IsVisible: true } panel)
        {
            return null;
        }

        // Where the first row starts (above the view once the list is scrolled), from any row in use.
        // The pitch is that row's laid-out height, not RowHeight: with layout rounding a row of, say,
        // 30 DIP is 30.4 DIP on a 125 % monitor, and the difference adds up over the rows between
        // the realized one and the pointer (every row has the same Height, so they all round alike).
        double rowHeight = RowHeight;
        double? firstTop = null;
        int count = VisualTreeHelper.GetChildrenCount(panel);
        for (int i = 0; i < count && firstTop is null; i++)
        {
            if (VisualTreeHelper.GetChild(panel, i) is FrameworkElement { IsVisible: true } row
                && RowsHost.ItemContainerGenerator.IndexFromContainer(row) is int at and >= 0)
            {
                if (row.ActualHeight > 0)
                {
                    rowHeight = row.ActualHeight;
                }

                firstTop = row.TranslatePoint(default, this).Y - (at * rowHeight);
            }
        }

        if (firstTop is not { } first)
        {
            return null;
        }

        Point origin = panel.TranslatePoint(default, this);
        int index = (int)Math.Clamp(Math.Round((p.Y - first) / rowHeight), 0, items.Count);
        double lineY = first + (index * rowHeight);
        double top = RowsHost.TranslatePoint(default, this).Y; // the part of the list that shows rows
        double bottom = top + RowsHost.ActualHeight;
        if (lineY < top - 1 || lineY > bottom + 1)
        {
            return null; // the boundary is scrolled out of view (the pointer is in the header or the padding)
        }

        lineY = Math.Clamp(lineY, top + (MarkerHeight / 2), Math.Max(top + (MarkerHeight / 2), bottom - (MarkerHeight / 2)));
        return (index, new Rect(origin.X, lineY - (MarkerHeight / 2), panel.ActualWidth, MarkerHeight));
    }

    /// <summary>State of the running column resize.</summary>
    private sealed class ColumnResize(
        string key, double startWidth, double startX, double maxWidth, double storedWidth,
        Dictionary<string, double> widths)
    {
        public string Key { get; } = key;

        public double StartWidth { get; } = startWidth;

        /// <summary>Pointer position (list coordinates) when the grip was pressed.</summary>
        public double StartX { get; } = startX;

        /// <summary>The widest the column may get: up to the right edge of the list (the columns right of it give way).</summary>
        public double MaxWidth { get; } = maxWidth;

        /// <summary>The stored width of the dragged column when the drag began (an unmoved grip reports nothing).</summary>
        public double StoredWidth { get; } = storedWidth;

        /// <summary>
        /// The stored widths (normalized) when the drag began, with the dragged column's changing; drawn
        /// through <see cref="DetailsColumns.Arrange"/> like the stored ones, so the preview matches the result.
        /// </summary>
        public Dictionary<string, double> Widths { get; } = widths;
    }
}
