using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using FolderDeck.Core.Layout;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

/// <summary>
/// One row of the details list: the same item a card shows (<see cref="CardViewModel"/>), drawn
/// as name, modified time, type and size. Clicks, the drag threshold and the right-button gesture
/// are read by the same <see cref="ItemPointerTracker"/> as on a card and go to the same host
/// (<see cref="CardView.Host"/>).
/// <para>
/// Unlike a card the row never realizes its item (<see cref="CardViewModel.Realize"/>): no
/// thumbnail, no cover search, no child counts. That is what keeps a list of thousands of rows
/// cheap, so nothing here may start that loading.
/// </para>
/// </summary>
public partial class DetailsRowView : UserControl
{
    private readonly ItemPointerTracker _pointer;
    private CardViewModel? _vm;

    /// <summary>The item the row shows (its DataContext), or null before it is bound.</summary>
    public CardViewModel? ViewModel => _vm;

    /// <summary>
    /// A button went down on the row (a click, a menu, a drag): moving on the name does not
    /// ask for the folder's list again until the pointer has left the name (as on a sidebar row).
    /// </summary>
    private bool _noRearm;

    /// <summary>One automation element with the item's name, nothing inside (<see cref="ItemViewAutomationPeer"/>).</summary>
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new ItemViewAutomationPeer(this);

    public DetailsRowView()
    {
        InitializeComponent();
        BuildColumns();
        _pointer = new ItemPointerTracker(this, () => _vm, onName: IsOnName);

        // The hint (クリックで開く / ダブルクリックで開く) follows the setting as it is when the tip opens.
        ToolTipOpening += (_, _) =>
        {
            if (_vm is { } vm)
            {
                SetCurrentValue(ToolTipProperty, vm.ToolTipText);
            }
        };

        // Tunnelling, handled or not: every press on the row counts, also one on its buttons.
        AddHandler(
            PreviewMouseRightButtonDownEvent,
            new MouseButtonEventHandler((_, _) =>
            {
                _pointer.RightDown();
                _noRearm = true;
            }),
            handledEventsToo: true);
        AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, _) => _noRearm = true), handledEventsToo: true);
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>The grid column of the first position after 名前 (the movable columns follow it, one position each).</summary>
    internal const int FirstMovableColumn = 1;

    /// <summary>
    /// Inserts one grid column per position after 名前 (<see cref="DetailsColumns.DefaultOrder"/> many),
    /// whose width follows <see cref="DetailsMetrics.Positions"/>, and places every movable column's cell
    /// at the position of its column (<see cref="DetailsMetrics.Slots"/>: the order can change while the
    /// row is shown). The extra columns' cells are made here: a cell whose text is bound only while its
    /// column is shown, so a hidden column reads nothing. The XAML's columns after 名前 (the empty * and the ×) move right.
    /// </summary>
    private void BuildColumns()
    {
        var movable = DetailsColumns.DefaultOrder;
        foreach (UIElement child in RowGrid.Children)
        {
            int column = Grid.GetColumn(child);
            if (column >= FirstMovableColumn)
            {
                Grid.SetColumn(child, column + movable.Count);
            }
            else if (Grid.GetColumnSpan(child) > FirstMovableColumn)
            {
                Grid.SetColumnSpan(child, Grid.GetColumnSpan(child) + movable.Count);
            }
        }

        var listView = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(DetailsListView), 1);
        for (int p = 0; p < movable.Count; p++)
        {
            var definition = new ColumnDefinition();
            BindingOperations.SetBinding(definition, ColumnDefinition.WidthProperty, new Binding($"Metrics.Positions[{p}].Width") { RelativeSource = listView });
            RowGrid.ColumnDefinitions.Insert(FirstMovableColumn + p, definition);
        }

        var cells = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal)
        {
            [DetailsColumns.Modified] = ModifiedCell,
            [DetailsColumns.Type] = TypeCell,
            [DetailsColumns.Size] = SizeCell,
        };
        var cellStyle = (Style)Resources["Cell"];
        foreach (var column in DetailsPropertyColumns.All)
        {
            if (column.IsSyncMark)
            {
                cells[column.Id] = BuildSyncMarkCell(column, listView);
                continue;
            }

            var shown = new DataTrigger { Binding = new Binding($"Metrics.Slots[{column.Id}].IsShown") { RelativeSource = listView }, Value = true };
            shown.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible));
            shown.Setters.Add(new Setter(TextBlock.TextProperty, new Binding($"Props[{column.Id}]")));
            var style = new Style(typeof(TextBlock), cellStyle);
            style.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
            style.Triggers.Add(shown);
            var cell = new TextBlock { Style = style, TextAlignment = column.AlignRight ? TextAlignment.Right : TextAlignment.Left };
            RowGrid.Children.Add(cell);
            cells[column.Id] = cell;
        }

        for (int p = 0; p < movable.Count; p++)
        {
            BindingOperations.SetBinding(cells[movable[p]], Grid.ColumnProperty, new Binding($"Metrics.Slots[{movable[p]}].Column")
            {
                RelativeSource = listView,
                FallbackValue = FirstMovableColumn + p, // the default order until the row is in a list
            });
        }
    }

    /// <summary>
    /// The 状態 column's cell: the item's cloud sync mark (<see cref="CardViewModel.SyncMarkImage"/>, the overlay's
    /// mark without its empty margin, or the app's cloud files mark) at the size of the row's icon, bound only
    /// while the column is shown. Its tool tip is the state in words as Explorer's 可用性の状態 has it
    /// (このデバイスで使用可能, オンライン時に使用可能, 同期保留中…: <see cref="DetailsPropertyColumn.ValueName"/>), read
    /// again each time the pointer comes in (cheap: no file's handler is made, see ShellPropertyCache; the last
    /// state shows until the new one is read, 状態を読み込み中… before the first), also where no mark is drawn;
    /// the row's own tip where the item has no state (not in a sync folder).
    /// </summary>
    private Border BuildSyncMarkCell(DetailsPropertyColumn column, RelativeSource listView)
    {
        var shownBinding = new Binding($"Metrics.Slots[{column.Id}].IsShown") { RelativeSource = listView };
        var shown = new DataTrigger { Binding = shownBinding, Value = true };
        shown.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible));
        shown.Setters.Add(new Setter(Image.SourceProperty, new Binding(nameof(CardViewModel.SyncMarkImage))));
        var style = new Style(typeof(Image));
        style.Triggers.Add(shown);
        var mark = new Image
        {
            Style = style,
            Width = 16,
            Height = 16,
            Margin = new Thickness(8, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        System.Windows.Media.RenderOptions.SetBitmapScalingMode(mark, System.Windows.Media.BitmapScalingMode.HighQuality);

        var cellShown = new DataTrigger { Binding = shownBinding, Value = true };
        cellShown.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible));
        var cellStyle = new Style(typeof(Border));
        cellStyle.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        cellStyle.Triggers.Add(cellShown);
        var cell = new Border
        {
            Style = cellStyle,
            Background = System.Windows.Media.Brushes.Transparent, // the whole cell, not only the 16 px mark, shows the tip
            Child = mark,
        };

        // A ToolTip of its own (not a string), so that a state read after the tip opened still shows in it: moving
        // down the column with a tip open, WPF opens the next one at once, before that row's state is read.
        var tip = new ToolTip { Content = column.Title };
        cell.ToolTip = tip;
        ToolTipService.SetInitialShowDelay(cell, 500);
        ToolTipService.SetPlacement(cell, System.Windows.Controls.Primitives.PlacementMode.Mouse);
        CardViewModel? shownFor = null;
        void Fill(object? sender, System.ComponentModel.PropertyChangedEventArgs? e)
        {
            if (shownFor is { } vm && ReferenceEquals(vm, _vm))
            {
                tip.Content = vm.Props.TryGetValue(column.Id, out string state)
                    ? state.Length > 0 ? state : vm.ToolTipText // no state (not in a sync folder): the row's own tip
                    : "状態を読み込み中…";
            }
        }

        tip.Closed += (_, _) =>
        {
            if (shownFor is { } vm)
            {
                vm.Props.PropertyChanged -= Fill;
                shownFor = null;
            }
        };
        cell.MouseEnter += (_, _) => _vm?.Props.Refresh(column.Id); // read again: the state changes without a write
        cell.ToolTipOpening += (_, e) =>
        {
            if (_vm is not { } vm)
            {
                e.Handled = true;
                return;
            }

            if (!ReferenceEquals(shownFor, vm))
            {
                if (shownFor is { } before)
                {
                    before.Props.PropertyChanged -= Fill;
                }

                shownFor = vm;
                vm.Props.PropertyChanged += Fill;
            }

            Fill(null, null); // the row's handler, as it bubbles, sets only the row's own tip
        };
        RowGrid.Children.Add(cell);
        return cell;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _pointer.Leave(e); // left the row with the button held: that is a drag too
    }

    // The press is not marked handled here (only the gesture's is): see ItemPointerTracker.
    // A press on the empty column is the blank area's (a marquee, MainWindow.OnContentLeftDown): no click, no drag.
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!IsInBlankColumn(e))
        {
            _pointer.LeftDown(e);
        }
    }

    /// <summary>The right edge of the last shown column (row coordinates): where the empty column begins.</summary>
    internal double ContentRight
    {
        get
        {
            // every column but the empty * one and the end one after it (DetailsRowView.xaml)
            var columns = RowGrid.ColumnDefinitions;
            double right = 0;
            for (int i = 0; i < columns.Count - 2; i++)
            {
                right += columns[i].ActualWidth;
            }

            return RowGrid.TranslatePoint(new Point(right, 0), this).X;
        }
    }

    /// <summary>
    /// The pointer is right of the last shown column, on the empty column (or the end gap after it), where
    /// the row shows nothing: as in Explorer, a press there selects no row but starts a marquee.
    /// </summary>
    internal bool IsInBlankColumn(MouseEventArgs e) => e.GetPosition(this).X >= ContentRight;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _pointer.Move(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        _pointer.LeftUp(e);
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        _pointer.RightUp(e);
    }

    // ---- the name cell: where a folder's list hangs -------------------------------------------

    /// <summary>
    /// What a folder's list hangs beside: the name cell (icon + name + 📌), or the whole name column
    /// while 名前列に対してカスケードを表示する is on (<see cref="ICardHost.CascadeOnNameColumn"/>). Both raise
    /// the hover events; only the anchor's count.
    /// </summary>
    public FrameworkElement CascadeAnchor => CardView.Host?.CascadeOnNameColumn == true ? NameColumn : NameCell;

    /// <summary>A press on the name's text (not its icon, the 📌 or the other columns): a slow second click there renames the selected item.</summary>
    private bool IsOnName(DependencyObject? source) => RenameEditor.IsWithin(source, NameText);

    private void OnNameEnter(object sender, MouseEventArgs e)
    {
        if (!ScrollHover.Defer(sender, () => EnterNameNow(sender)))
        {
            EnterNameNow(sender);
        }
    }

    /// <summary>The cascade's hover of the name; while the list scrolls, only once it stops (<see cref="ScrollHover"/>).</summary>
    private void EnterNameNow(object sender)
    {
        if (_vm is { } vm && sender is FrameworkElement { IsMouseOver: true } && ReferenceEquals(sender, CascadeAnchor))
        {
            CardView.Host?.RowMouseEnter(CascadeAnchor, vm);
        }
    }

    private void OnNameLeave(object sender, MouseEventArgs e)
    {
        ScrollHover.Cancel(sender);
        if (!ReferenceEquals(sender, CascadeAnchor))
        {
            return;
        }

        _noRearm = false;
        CardView.Host?.RowMouseLeave(CascadeAnchor);
    }

    /// <summary>
    /// A hover starts when the pointer enters the name cell. After the list was closed under a resting
    /// pointer (the window lost activation, the rows changed under it…) a real move asks again.
    /// </summary>
    private void OnNameMove(object sender, MouseEventArgs e)
    {
        if (!_noRearm
            && ReferenceEquals(sender, CascadeAnchor)
            && e.LeftButton == MouseButtonState.Released
            && e.RightButton == MouseButtonState.Released
            && _vm is { } vm)
        {
            CardView.Host?.RowMouseMove(CascadeAnchor, vm);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_vm is { } vm)
        {
            CardView.Host?.ItemRemove(vm);
        }
    }

    private void OnPinClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_vm is { } vm)
        {
            CardView.Host?.ItemUnpin(vm);
        }
    }

    /// <summary>
    /// The container was given another item (rows are recycled while scrolling) or none. The name
    /// column is the same element as before, so a list that was opened (or is about to open) for the
    /// old item must let go of it: nothing else tells the host that the element changed its item.
    /// </summary>
    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is not null)
        {
            CardView.Host?.RowMouseLeave(NameCell);
            CardView.Host?.RowMouseLeave(NameColumn);
        }

        (e.OldValue as CardViewModel)?.CancelPropertyReads(); // a recycled row: the old item's reads are not wanted
        (e.OldValue as CardViewModel)?.HideOverlay();
        (e.NewValue as CardViewModel)?.ShowOverlay();

        _pointer.ItemChanged();
        _vm = e.NewValue as CardViewModel;
    }
}
