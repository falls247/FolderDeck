using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FolderDeck.Core.Input;
using FolderDeck.Core.Transfer;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

/// <summary>
/// The sidebar: the sections クイック アクセス (rows that open 最近の履歴 / よく使う項目), 登録フォルダ,
/// 登録ペイン (saved pane layouts) and PC (the drives), each folded to its header or open. For the
/// 登録フォルダ rows and the drive rows alike it reports hover (the cascade opens beside the row),
/// clicks, right-clicks and the "right button held + left click" gesture; the main window decides
/// what they do. Only a 登録フォルダ row reports a drag. A 登録ペイン row reports its click and its
/// right-click only (<see cref="PaneItemClicked"/>, <see cref="PaneItemContextMenu"/>). The headers
/// and the quick rows are plain buttons bound to the view model.
/// </summary>
public partial class SidebarView : UserControl
{
    private const DragDropEffects ReorderEffect = DragDropEffects.Copy;

    /// <summary>
    /// Share of the sidebar's height the drives may take while the 登録フォルダ rows are shown too
    /// (more drives than that scroll): the registered folders keep most of the column.
    /// </summary>
    private const double PcMaxShare = 0.4;

    /// <summary>
    /// Share of the sidebar's height the 登録ペイン rows may take while another section stretches
    /// (more rows than that scroll): the list is usually short and the folders keep the column.
    /// </summary>
    private const double PanesMaxShare = 0.25;

    /// <summary>As <see cref="PanesMaxShare"/>, for the 登録ファイル rows (above 登録フォルダ: they must not push the folders down far).</summary>
    private const double FilesMaxShare = 0.25;

    /// <summary>The 登録ファイル row pressed with the left button (a release on it is a click).</summary>
    private RegisteredFileItemViewModel? _pressedFile;

    /// <summary>Where <see cref="_pressedFile"/> or <see cref="_pressedPane"/> was pressed (this control's coordinates): past the drag distance it is dragged.</summary>
    private Point _rowPressedAt;

    /// <summary>The 登録ファイル or 登録ペイン row being dragged within its section (the row holds the mouse capture).</summary>
    private RowDrag? _rowDrag;

    /// <summary>The 登録グループ heading a dragged row would go into (highlighted; null: none).</summary>
    private SidebarGroupViewModel? _dropHeading;

    private SidebarItemViewModel? _pressed;
    private Point _pressedAt;

    /// <summary>The 登録ペイン row pressed with the left button (a release on it is a click).</summary>
    private RegisteredPaneItemViewModel? _pressedPane;

    /// <summary>The 登録グループ heading pressed with the left button (a release on it folds or unfolds the group).</summary>
    private SidebarGroupViewModel? _pressedGroup;

    /// <summary>Where <see cref="_pressedGroup"/> was pressed (this control's coordinates): past the drag distance it is dragged.</summary>
    private Point _groupPressedAt;

    /// <summary>The 登録グループ heading being dragged among its section's headings (the row holds the mouse capture).</summary>
    private GroupDrag? _groupDrag;

    /// <summary>
    /// A 登録ペイン row was left-clicked with the right button held: that is no gesture of these rows,
    /// so the release of the right button shows no menu either.
    /// </summary>
    private bool _paneRocker;

    /// <summary>
    /// Right button held + left click on a row: the folder is shown in Explorer when the right
    /// button is released.
    /// </summary>
    private readonly RockerGesture<SidebarItemViewModel> _rocker = new();

    /// <summary>
    /// The row that was just clicked, right-clicked or dragged: moving on it does not ask for its
    /// list again (<see cref="ItemMoved"/>) until the pointer has left it.
    /// </summary>
    private FrameworkElement? _noRearm;
    private ReorderDrag? _drag;

    /// <summary>The view model whose sections are watched (<see cref="ApplyRowHeights"/>).</summary>
    private MainViewModel? _vm;

    public SidebarView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => Attach(e.NewValue as MainViewModel);
        AddHandler(PreviewMouseRightButtonDownEvent, new MouseButtonEventHandler((_, _) =>
        {
            _rocker.RightDown();
            _paneRocker = false;
        }), handledEventsToo: true);
        MouseLeave += (_, _) =>
        {
            _rocker.Cancel();
            _paneRocker = false;
            _pressedPane = null;
            _pressedFile = null;
            _pressedGroup = null;
        };
        Scroller.ScrollChanged += OnRowsScrolled;
        PanesScroller.ScrollChanged += OnRowsScrolled;
        FilesScroller.ScrollChanged += OnRowsScrolled;
        PcScroller.ScrollChanged += OnRowsScrolled;
        SizeChanged += (_, e) =>
        {
            if (e.HeightChanged)
            {
                ApplyRowHeights(); // the share of the drives follows the height
            }
        };

        // A dragged row lands among the 登録フォルダ rows only: over a header or a quick row the drag
        // is the window's business (which refuses the app's own drags).
        RegisteredBody.DragEnter += OnReorderDragOver;
        RegisteredBody.DragOver += OnReorderDragOver;
        RegisteredBody.DragLeave += OnReorderDragLeave;
        RegisteredBody.Drop += OnReorderDrop;
        GiveFeedback += OnReorderGiveFeedback; // raised on the drag source, which is this control
    }

    /// <summary>The pointer entered a row.</summary>
    public event Action<FrameworkElement, SidebarItemViewModel>? ItemEntered;

    /// <summary>
    /// The pointer moved on a row with no button held (position in this control's coordinates): a
    /// hover that was dropped or closed while the pointer rested there can start again.
    /// </summary>
    public event Action<FrameworkElement, SidebarItemViewModel, Point>? ItemMoved;

    public event Action<FrameworkElement>? ItemLeft;

    public event Action<SidebarItemViewModel>? ItemClicked;

    public event Action<SidebarItemViewModel, FrameworkElement>? ItemContextMenu;

    /// <summary>A row was left-clicked with the right button held, and the right button was then released.</summary>
    public event Action<SidebarItemViewModel>? ItemExplorerRequested;

    /// <summary>The PC section header was right-clicked (its menu: エクスプローラーで開く).</summary>
    public event Action<FrameworkElement>? PcHeaderContextMenu;

    /// <summary>A row was pressed and the pointer moved past the system drag distance.</summary>
    public event Action<SidebarItemViewModel>? ItemDragRequested;

    /// <summary>The rows of a section scrolled: anything anchored to a row is in the wrong place now.</summary>
    public event Action? Scrolled;

    /// <summary>A 登録ペイン row was clicked (one left click: pressed and released on it).</summary>
    public event Action<RegisteredPaneItemViewModel>? PaneItemClicked;

    /// <summary>
    /// A 登録ペイン row was dragged and released among the section's rows: it goes to that insertion index of
    /// <see cref="MainViewModel.RegisteredPaneRows"/> (0…Count, counted with the row still in place; headings count).
    /// </summary>
    public event Action<RegisteredPaneItemViewModel, int>? PaneMoveRequested;

    /// <summary>A 登録ファイル row was clicked (the file opens).</summary>
    public event Action<RegisteredFileItemViewModel>? FileItemClicked;

    /// <summary>A 登録ファイル row was right-clicked (its menu).</summary>
    public event Action<RegisteredFileItemViewModel, FrameworkElement>? FileItemContextMenu;

    /// <summary>
    /// A 登録ファイル row was dragged and released among the section's rows: it goes to that insertion index of
    /// <see cref="MainViewModel.RegisteredFileRows"/> (0…Count, counted with the row still in place; headings count).
    /// </summary>
    public event Action<RegisteredFileItemViewModel, int>? FileMoveRequested;

    /// <summary>A 登録ペイン row was right-clicked (its menu: 開く / 現在のペインで上書き / 名前の変更 / 削除), placed at the row.</summary>
    public event Action<RegisteredPaneItemViewModel, FrameworkElement>? PaneItemContextMenu;

    /// <summary>A 登録グループ heading was clicked (its members are shown or hidden).</summary>
    public event Action<SidebarGroupViewModel>? GroupClicked;

    /// <summary>
    /// A 登録グループ heading was dragged and released among its section's rows: the group goes to the insertion index
    /// of the section's groups (0…Count, counted with the group still in place).
    /// </summary>
    public event Action<SidebarGroupViewModel, int>? GroupMoveRequested;

    /// <summary>
    /// The 登録フォルダ or 登録ペイン section was right-clicked: its header or blank area (group null), or a
    /// 登録グループ heading (the menu: 登録グループ追加 / 登録グループ削除…).
    /// </summary>
    public event Action<RegisteredSectionKind, SidebarGroupViewModel?, FrameworkElement>? GroupAreaContextMenu;

    private void OnRowsScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0)
        {
            Scrolled?.Invoke();
        }
    }

    // ---- sections -----------------------------------------------------------------------------

    private void Attach(MainViewModel? vm)
    {
        if (_vm is not null)
        {
            _vm.FilesSection.PropertyChanged -= OnSectionChanged;
            _vm.RegisteredSection.PropertyChanged -= OnSectionChanged;
            _vm.PanesSection.PropertyChanged -= OnSectionChanged;
            _vm.PcSection.PropertyChanged -= OnSectionChanged;
        }

        _vm = vm;
        if (vm is not null)
        {
            vm.FilesSection.PropertyChanged += OnSectionChanged;
            vm.RegisteredSection.PropertyChanged += OnSectionChanged;
            vm.PanesSection.PropertyChanged += OnSectionChanged;
            vm.PcSection.PropertyChanged += OnSectionChanged;
        }

        ApplyRowHeights();
    }

    private void OnSectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SidebarSectionViewModel.IsExpanded))
        {
            ApplyRowHeights();
        }
    }

    /// <summary>
    /// Hands the height that is left to one section (its rows scroll inside it): the 登録フォルダ
    /// rows while they are shown; else the drives; else the 登録ペイン rows (a short list, so it
    /// stretches only when it is the one section open); else the 登録ファイル rows. The sections that do not stretch are as
    /// high as their rows need, the 登録ファイル rows up to <see cref="FilesMaxShare"/>, the 登録ペイン rows up to <see cref="PanesMaxShare"/> of the sidebar
    /// and the drives up to <see cref="PcMaxShare"/>. While all four are folded nothing stretches:
    /// the filler row takes the rest, so the headers stay stacked at the top. (The rows themselves
    /// are hidden by bindings in the XAML.)
    /// </summary>
    private void ApplyRowHeights()
    {
        bool registered = _vm?.RegisteredSection.IsExpanded ?? true;
        bool panes = _vm?.PanesSection.IsExpanded ?? true;
        bool pc = _vm?.PcSection.IsExpanded ?? true;
        bool pcStretches = !registered && pc;
        bool panesStretch = !registered && !pc && panes;
        bool files = _vm?.FilesSection.IsExpanded ?? true;
        bool filesStretch = !registered && !pc && !panes && files;
        var star = new GridLength(1, GridUnitType.Star);
        FilesBodyRow.Height = filesStretch ? star : GridLength.Auto;
        RegisteredBodyRow.Height = registered ? star : GridLength.Auto;
        PanesBodyRow.Height = panesStretch ? star : GridLength.Auto;
        PcBodyRow.Height = pcStretches ? star : GridLength.Auto;
        FillerRow.Height = registered || panes || pc || files ? new GridLength(0) : star;

        // The limit is on the scroller, not on the row: an Auto row measures its content without a
        // limit, so the scroller would never learn that it has to scroll.
        PanesScroller.MaxHeight = panesStretch ? double.PositiveInfinity : Math.Max(0, ActualHeight * PanesMaxShare);
        FilesScroller.MaxHeight = filesStretch ? double.PositiveInfinity : Math.Max(0, ActualHeight * FilesMaxShare);
        PcScroller.MaxHeight = pcStretches ? double.PositiveInfinity : Math.Max(0, ActualHeight * PcMaxShare);
    }

    // ---- pointer ------------------------------------------------------------------------------

    private static SidebarItemViewModel? ItemOf(object sender) => (sender as FrameworkElement)?.DataContext as SidebarItemViewModel;

    private void OnRowEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement row && ItemOf(sender) is { } item)
        {
            ItemEntered?.Invoke(row, item);
        }
    }

    private void OnRowLeave(object sender, MouseEventArgs e)
    {
        TryStartDrag(sender, e); // left the row with the button held: that is a drag too
        _pressed = null;
        if (sender is FrameworkElement row)
        {
            if (ReferenceEquals(row, _noRearm))
            {
                _noRearm = null;
            }

            ItemLeft?.Invoke(row);
        }
    }

    private void OnRowLeftDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        bool rightHeld = e.RightButton == MouseButtonState.Pressed;
        if (_rocker.LeftDown(rightHeld, ItemOf(sender)) || rightHeld)
        {
            // Right button held + left click: shown in Explorer once the right button is released.
            // Neither a click nor the start of a drag.
            _pressed = null;
            return;
        }

        // A double click must not open twice (§6.8): only the first press counts.
        _pressed = e.ClickCount == 1 ? ItemOf(sender) : null;
        _pressedAt = e.GetPosition(this);
    }

    private void OnRowMove(object sender, MouseEventArgs e)
    {
        TryStartDrag(sender, e);
        if (sender is FrameworkElement row
            && !ReferenceEquals(row, _noRearm)
            && e.LeftButton == MouseButtonState.Released
            && e.RightButton == MouseButtonState.Released
            && ItemOf(sender) is { } item)
        {
            ItemMoved?.Invoke(row, item, e.GetPosition(this));
        }
    }

    private void OnRowLeftUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_rocker.LeftUp())
        {
            _pressed = null;
            return; // the left click of the gesture: waits for the right button
        }

        var item = ItemOf(sender);
        bool clicked = item is not null && ReferenceEquals(item, _pressed);
        _pressed = null;
        if (clicked)
        {
            _noRearm = sender as FrameworkElement; // the folder opens in a tab: its list does not come back under the pointer
            ItemClicked?.Invoke(item!);
        }
    }

    private void OnRowRightUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _noRearm = sender as FrameworkElement; // Explorer or the menu takes over
        if (_rocker.RightUp() is { } armed)
        {
            ItemExplorerRequested?.Invoke(armed); // the row that was clicked, wherever the release lands
            return;
        }

        if (sender is FrameworkElement row && ItemOf(sender) is { } item)
        {
            ItemContextMenu?.Invoke(item, row);
        }
    }

    private void OnPcHeaderRightUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_rocker.RightUp() is { } armed)
        {
            // A row was left-clicked with the right button held: released here, the row is still shown in Explorer, no menu.
            ItemExplorerRequested?.Invoke(armed);
            return;
        }

        if (sender is FrameworkElement header)
        {
            PcHeaderContextMenu?.Invoke(header);
        }
    }

    // ---- 登録ペイン rows ---------------------------------------------------------------------------

    private static RegisteredPaneItemViewModel? PaneOf(object sender) => (sender as FrameworkElement)?.DataContext as RegisteredPaneItemViewModel;

    private void OnPaneRowLeftDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        bool rightHeld = e.RightButton == MouseButtonState.Pressed;
        _rocker.LeftDown(rightHeld, null); // never arms on these rows; a press without the right button disarms
        if (rightHeld)
        {
            _paneRocker = true; // neither a click nor (on the right release) the menu
            _pressedPane = null;
            return;
        }

        // A double click must not open twice: only the first press counts.
        _pressedPane = e.ClickCount == 1 ? PaneOf(sender) : null;
        _rowPressedAt = e.GetPosition(this);
    }

    private void OnPaneRowMove(object sender, MouseEventArgs e)
    {
        if (_rowDrag is null && _pressedPane is { } item && ReferenceEquals(item, PaneOf(sender))
            && TryStartRowDrag(sender, e, item, PaneRowList, PanesBody, PanesDropLine))
        {
            _pressedPane = null; // a drag never opens the layout on release
        }

        MoveRowDrag(e);
    }

    private void OnPaneRowLeftUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (FinishRowDrag(e))
        {
            _pressedPane = null;
            return;
        }

        var pressed = _pressedPane;
        _pressedPane = null;
        if (_rocker.LeftUp() || _paneRocker)
        {
            return; // the left click of a gesture (begun on a folder row, or here): no click
        }

        if (PaneOf(sender) is { } item && ReferenceEquals(item, pressed))
        {
            PaneItemClicked?.Invoke(item);
        }
    }

    private void OnPaneRowRightUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _pressedPane = null;
        if (_rocker.RightUp() is { } armed)
        {
            // A folder row was left-clicked with the right button held: released here, it is still shown in Explorer, no menu.
            ItemExplorerRequested?.Invoke(armed);
            _paneRocker = false;
            return;
        }

        if (_paneRocker)
        {
            _paneRocker = false;
            return;
        }

        if (sender is FrameworkElement row && PaneOf(sender) is { } item)
        {
            PaneItemContextMenu?.Invoke(item, row);
        }
    }

    // ---- 登録ファイル rows (a click and a right-click, as the 登録ペイン rows) -------------------------------

    private static RegisteredFileItemViewModel? FileOf(object sender) => (sender as FrameworkElement)?.DataContext as RegisteredFileItemViewModel;

    private void OnFileRowLeftDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        bool rightHeld = e.RightButton == MouseButtonState.Pressed;
        _rocker.LeftDown(rightHeld, null); // never arms on these rows; a press without the right button disarms
        if (rightHeld)
        {
            _paneRocker = true; // neither a click nor (on the right release) the menu
            _pressedFile = null;
            return;
        }

        // A double click must not open the file twice: only the first press counts.
        _pressedFile = e.ClickCount == 1 ? FileOf(sender) : null;
        _rowPressedAt = e.GetPosition(this);
    }

    private void OnFileRowMove(object sender, MouseEventArgs e)
    {
        if (_rowDrag is null && _pressedFile is { } item && ReferenceEquals(item, FileOf(sender))
            && TryStartRowDrag(sender, e, item, FileRowList, FilesBody, FilesDropLine))
        {
            _pressedFile = null; // a drag never opens the file on release
        }

        MoveRowDrag(e);
    }

    private void OnFileRowLeftUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (FinishRowDrag(e))
        {
            _pressedFile = null;
            return;
        }

        var pressed = _pressedFile;
        _pressedFile = null;
        if (_rocker.LeftUp() || _paneRocker)
        {
            return;
        }

        if (FileOf(sender) is { } item && ReferenceEquals(item, pressed))
        {
            FileItemClicked?.Invoke(item);
        }
    }

    private void OnFileRowRightUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _pressedFile = null;
        if (_rocker.RightUp() is { } armed)
        {
            ItemExplorerRequested?.Invoke(armed); // a folder row's gesture released here
            _paneRocker = false;
            return;
        }

        if (_paneRocker)
        {
            _paneRocker = false;
            return;
        }

        if (sender is FrameworkElement row && FileOf(sender) is { } item)
        {
            FileItemContextMenu?.Invoke(item, row);
        }
    }

    // ---- dragging a 登録ファイル / 登録ペイン row within its section ------------------------------------------

    /// <summary>
    /// Past the drag distance with the left button held, the pressed <paramref name="item"/> is dragged (no click on
    /// release): its row takes the mouse capture and the line (or a heading's highlight) shows where it lands. Within
    /// the section only (no OLE drag: the row is not handed to other apps). True when the drag started.
    /// </summary>
    private bool TryStartRowDrag(object sender, MouseEventArgs e, object item, ItemsControl list, FrameworkElement body, FrameworkElement line)
    {
        if (e.LeftButton != MouseButtonState.Pressed || sender is not FrameworkElement row)
        {
            return false;
        }

        Vector moved = e.GetPosition(this) - _rowPressedAt;
        if (!FileDrag.IsDragGesture(moved.X, moved.Y, SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance))
        {
            return false;
        }

        var drag = new RowDrag(item, row, list, body, line);
        _rowDrag = drag;
        row.Opacity = 0.5;
        if (!row.CaptureMouse())
        {
            EndRowDrag();
        }

        return true;
    }

    private void MoveRowDrag(MouseEventArgs e)
    {
        if (_rowDrag is { } drag)
        {
            drag.Target = ShowRowTarget(drag.List, drag.Body, drag.Line, e.GetPosition(drag.Body), refuseOutside: true);
        }
    }

    /// <summary>The release of a row drag: the row goes where the line (or the heading) said. False when no row was dragged.</summary>
    private bool FinishRowDrag(MouseButtonEventArgs e)
    {
        if (_rowDrag is not { } drag)
        {
            return false;
        }

        int? target = ShowRowTarget(drag.List, drag.Body, drag.Line, e.GetPosition(drag.Body), refuseOutside: true);
        EndRowDrag();
        _rocker.LeftUp();
        if (target is int index)
        {
            switch (drag.Item)
            {
                case RegisteredFileItemViewModel file:
                    FileMoveRequested?.Invoke(file, index);
                    break;
                case RegisteredPaneItemViewModel pane:
                    PaneMoveRequested?.Invoke(pane, index);
                    break;
            }
        }

        return true;
    }

    /// <summary>The capture went elsewhere (another window, Alt + Tab, a menu) before the release: the row stays.</summary>
    private void OnRowDragLostCapture(object sender, MouseEventArgs e)
    {
        if (_rowDrag is { } drag && ReferenceEquals(drag.Row, sender))
        {
            EndRowDrag();
        }
    }

    private void EndRowDrag()
    {
        if (_rowDrag is not { } drag)
        {
            return;
        }

        _rowDrag = null; // first: releasing the capture raises LostMouseCapture
        drag.Row.Opacity = 1;
        drag.Line.Visibility = Visibility.Collapsed;
        MarkDropHeading(null);
        if (drag.Row.IsMouseCaptured)
        {
            drag.Row.ReleaseMouseCapture();
        }
    }

    /// <summary>Highlights the 登録グループ heading a dragged row would go into (null: none).</summary>
    private void MarkDropHeading(SidebarGroupViewModel? heading)
    {
        if (ReferenceEquals(heading, _dropHeading))
        {
            return;
        }

        if (_dropHeading is not null)
        {
            _dropHeading.IsDropTarget = false;
        }

        _dropHeading = heading;
        if (heading is not null)
        {
            heading.IsDropTarget = true;
        }
    }

    /// <summary>
    /// Share of a 登録フォルダ row's height, at its top and at its bottom, where a drag that registers is between the
    /// rows (it lands there) instead of on the folder (into which it is moved or copied).
    /// </summary>
    private const double RowEdgeShare = 0.25;

    /// <summary>
    /// A drag that registers is over the 登録ファイル or 登録フォルダ section (<paramref name="kind"/>): shows where
    /// it lands as a row drag would (the line, or a heading's highlight) and gives the insertion index of the
    /// section's rows (<see cref="MainViewModel.RegisteredFileRows"/> / <see cref="MainViewModel.RegisteredRows"/>; null:
    /// over the header, no rows or the section folded: after the others) and the name of the group it goes into (null: none).
    /// </summary>
    public string? ShowRegisterDropTarget(RegisteredSectionKind kind, DragEventArgs e, out int? insertIndex)
    {
        bool files = kind == RegisteredSectionKind.Files;
        var list = files ? FileRowList : Rows;
        var body = files ? FilesBody : RegisteredBody;
        bool expanded = files ? _vm?.FilesSection.IsExpanded == true : _vm?.RegisteredSection.IsExpanded == true;
        HideRegisterDropTargets(); // the other section's line
        insertIndex = expanded ? ShowRowTarget(list, body, files ? FilesDropLine : DropLine, e.GetPosition(body), refuseOutside: true) : null;
        if (insertIndex is not int index || _vm is null)
        {
            HideRegisterDropTargets();
            return null;
        }

        // the group of the row above the drop (a heading: that group), as RegisteredGrouping.Drop decides
        for (int i = index - 1; i >= 0; i--)
        {
            if (list.Items[i] is SidebarGroupViewModel heading)
            {
                return heading.Name;
            }

            string? entryId = list.Items[i] switch
            {
                RegisteredFileItemViewModel file => file.Id,
                SidebarItemViewModel folder => folder.Id,
                _ => null,
            };
            if (entryId is not null)
            {
                return _vm.RegisteredGroupIdOf(kind, entryId) is { } id
                    ? _vm.RegisteredGroupsOf(kind).FirstOrDefault(g => g.Id == id)?.Name
                    : null;
            }
        }

        return null;
    }

    /// <summary>Hides what <see cref="ShowRegisterDropTarget"/> showed (not while a row of a section is dragged: its own line).</summary>
    public void HideRegisterDropTargets()
    {
        if (_rowDrag is not null || _drag is not null)
        {
            return;
        }

        FilesDropLine.Visibility = Visibility.Collapsed;
        DropLine.Visibility = Visibility.Collapsed;
        MarkDropHeading(null);
    }

    /// <summary>
    /// The pointer of <paramref name="e"/> is on the top or bottom edge of a 登録フォルダ row (<see cref="RowEdgeShare"/>):
    /// a drag that registers lands between the rows there, not in the folder. False while the section is folded.
    /// </summary>
    public bool IsBetweenRegisteredRows(DragEventArgs e)
    {
        if (_vm?.RegisteredSection.IsExpanded != true)
        {
            return false;
        }

        Point p = e.GetPosition(RegisteredBody);
        if (p.X < 0 || p.X > RegisteredBody.ActualWidth || p.Y < 0 || p.Y > RegisteredBody.ActualHeight)
        {
            return false;
        }

        for (int i = 0; i < Rows.Items.Count; i++)
        {
            if (Rows.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement { DataContext: SidebarItemViewModel } container)
            {
                continue;
            }

            double top = container.TranslatePoint(new Point(0, 0), RegisteredBody).Y;
            double bottom = top + container.ActualHeight;
            if (p.Y >= top && p.Y < bottom)
            {
                double edge = container.ActualHeight * RowEdgeShare;
                return p.Y - top < edge || bottom - p.Y <= edge;
            }
        }

        return false;
    }

    /// <summary><paramref name="node"/> is the 登録ファイル section (its header or body): a drop there registers files (<c>MainWindow.IsInFilesArea</c>).</summary>
    public bool IsFilesArea(DependencyObject node) =>
        ReferenceEquals(node, FilesBody) || ReferenceEquals(node, FilesHeader);

    // ---- 登録グループ headings and the sections' blank area ---------------------------------------------

    private static SidebarGroupViewModel? GroupOf(object sender) => (sender as FrameworkElement)?.DataContext as SidebarGroupViewModel;

    private void OnGroupLeftDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        bool rightHeld = e.RightButton == MouseButtonState.Pressed;
        _rocker.LeftDown(rightHeld, null); // never arms on a heading
        if (rightHeld)
        {
            _paneRocker = true; // neither a click nor (on the right release) the menu
        }

        _pressedGroup = !rightHeld && e.ClickCount == 1 ? GroupOf(sender) : null;
        _groupPressedAt = e.GetPosition(this);
    }

    /// <summary>
    /// Past the drag distance with the left button held, a pressed heading is dragged (no click on release): the row
    /// takes the mouse capture and the line shows where the group lands among the section's groups.
    /// </summary>
    private void OnGroupMove(object sender, MouseEventArgs e)
    {
        if (_groupDrag is { } drag)
        {
            ShowGroupTarget(drag, e);
            return;
        }

        if (_pressedGroup is not { } group || !ReferenceEquals(group, GroupOf(sender)) || e.LeftButton != MouseButtonState.Pressed
            || sender is not FrameworkElement row)
        {
            return;
        }

        Vector moved = e.GetPosition(this) - _groupPressedAt;
        if (!FileDrag.IsDragGesture(moved.X, moved.Y, SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance))
        {
            return;
        }

        _pressedGroup = null; // a drag never folds the group on release
        drag = group.Section switch
        {
            RegisteredSectionKind.Folders => new GroupDrag(group, row, Rows, RegisteredBody, DropLine),
            RegisteredSectionKind.Files => new GroupDrag(group, row, FileRowList, FilesBody, FilesDropLine),
            _ => new GroupDrag(group, row, PaneRowList, PanesBody, PanesDropLine),
        };
        _groupDrag = drag;
        row.Opacity = 0.5;
        if (!row.CaptureMouse())
        {
            EndGroupDrag();
            return;
        }

        ShowGroupTarget(drag, e);
    }

    /// <summary>The capture went elsewhere (another window, Alt + Tab, a menu) before the release: the group stays.</summary>
    private void OnGroupLostCapture(object sender, MouseEventArgs e)
    {
        if (_groupDrag is { } drag && ReferenceEquals(drag.Row, sender))
        {
            EndGroupDrag();
        }
    }

    private void EndGroupDrag()
    {
        if (_groupDrag is not { } drag)
        {
            return;
        }

        _groupDrag = null; // first: releasing the capture raises LostMouseCapture
        drag.Row.Opacity = 1;
        drag.Line.Visibility = Visibility.Collapsed;
        if (drag.Row.IsMouseCaptured)
        {
            drag.Row.ReleaseMouseCapture();
        }
    }

    /// <summary>
    /// The insertion index among the section's groups for the pointer of <paramref name="e"/>: before the first group
    /// whose block (its heading and the members shown under it) has its middle below the pointer, else after the
    /// last group. The line is drawn at that heading's top (after the last row for the end); none while the pointer
    /// is outside the section's rows or the line would leave them.
    /// </summary>
    private static void ShowGroupTarget(GroupDrag drag, MouseEventArgs e)
    {
        Point p = e.GetPosition(drag.Body);
        var tops = new List<double>(); // each heading's top, in the groups' order
        double bottom = 0;
        for (int i = 0; i < drag.List.Items.Count; i++)
        {
            if (drag.List.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container)
            {
                continue;
            }

            double top = container.TranslatePoint(new Point(0, 0), drag.Body).Y;
            bottom = top + container.ActualHeight;
            if (container.DataContext is SidebarGroupViewModel)
            {
                tops.Add(top);
            }
        }

        int index = tops.Count;
        double lineY = bottom;
        for (int g = 0; g < tops.Count; g++)
        {
            double end = g + 1 < tops.Count ? tops[g + 1] : bottom;
            if (p.Y < (tops[g] + end) / 2)
            {
                index = g;
                lineY = tops[g];
                break;
            }
        }

        bool inside = p.X >= 0 && p.X <= drag.Body.ActualWidth && p.Y >= 0 && p.Y <= drag.Body.ActualHeight;
        drag.Target = inside && tops.Count > 0 ? index : null;
        if (drag.Target is null || lineY < 0 || lineY > drag.Body.ActualHeight)
        {
            drag.Line.Visibility = Visibility.Collapsed;
            return;
        }

        drag.Line.Margin = new Thickness(8, Math.Max(0, lineY - 1), 8, 0);
        drag.Line.Visibility = Visibility.Visible;
    }

    private void OnGroupLeftUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_groupDrag is { } drag)
        {
            ShowGroupTarget(drag, e);
            int? target = drag.Target;
            EndGroupDrag();
            _rocker.LeftUp();
            if (target is int index)
            {
                GroupMoveRequested?.Invoke(drag.Group, index);
            }

            return;
        }

        var pressed = _pressedGroup;
        _pressedGroup = null;
        if (_rocker.LeftUp() || _paneRocker)
        {
            return;
        }

        if (GroupOf(sender) is { } group && ReferenceEquals(group, pressed))
        {
            GroupClicked?.Invoke(group);
        }
    }

    private void OnGroupRightUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!TakeRockerRelease() && sender is FrameworkElement row && GroupOf(sender) is { } group)
        {
            GroupAreaContextMenu?.Invoke(group.Section, group, row);
        }
    }

    private void OnRegisteredAreaRightUp(object sender, MouseButtonEventArgs e) => AreaRightUp(RegisteredSectionKind.Folders, sender, e);

    private void OnPanesAreaRightUp(object sender, MouseButtonEventArgs e) => AreaRightUp(RegisteredSectionKind.Panes, sender, e);

    private void OnFilesAreaRightUp(object sender, MouseButtonEventArgs e) => AreaRightUp(RegisteredSectionKind.Files, sender, e);

    /// <summary>A right-click on a section's header or on the blank area around its rows (the rows handle their own).</summary>
    private void AreaRightUp(RegisteredSectionKind kind, object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!TakeRockerRelease() && sender is FrameworkElement area)
        {
            GroupAreaContextMenu?.Invoke(kind, null, area);
        }
    }

    /// <summary>
    /// The release of the right button after a left click with it held: on a folder row that click shows
    /// the folder in Explorer (wherever the release lands), elsewhere it is no gesture. Either way no menu.
    /// </summary>
    private bool TakeRockerRelease()
    {
        if (_rocker.RightUp() is { } armed)
        {
            ItemExplorerRequested?.Invoke(armed);
            _paneRocker = false;
            return true;
        }

        if (_paneRocker)
        {
            _paneRocker = false;
            return true;
        }

        return false;
    }

    private void TryStartDrag(object sender, MouseEventArgs e)
    {
        if (_pressed is not { } item || !ReferenceEquals(item, ItemOf(sender)) || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        if (item.IsPcRow)
        {
            return; // a drive (a cloud folder, ネットワーク) is neither moved nor handed to another app: the press stays a click
        }

        Vector moved = e.GetPosition(this) - _pressedAt;
        if (!FileDrag.IsDragGesture(moved.X, moved.Y, SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance))
        {
            return;
        }

        _pressed = null; // a drag never opens the row on mouse up
        _noRearm = sender as FrameworkElement;
        ItemDragRequested?.Invoke(item);
    }

    /// <summary>
    /// <paramref name="node"/> is the 登録フォルダ section (its header, or the body around and below its
    /// rows): the app's own folder drags released there are registered (<c>MainWindow.IsInRegisteredArea</c>).
    /// </summary>
    public bool IsRegisteredArea(DependencyObject node) =>
        ReferenceEquals(node, RegisteredBody) || ReferenceEquals(node, RegisteredHeader);

    // ---- drag & drop reordering ---------------------------------------------------------------

    /// <summary>
    /// Drags <paramref name="item"/> to a new position (blocks until the drop, Esc or a drop
    /// elsewhere) and returns the insertion index (0…Count, counted with the row still in place),
    /// or null when the drag was cancelled or dropped outside the 登録フォルダ rows.
    /// <paramref name="doDragDrop"/> runs the drag with the given source (this control, which
    /// outlives the rows) and data that carries <see cref="FileDrag.SidebarReorderFormat"/>.
    /// </summary>
    public int? RunReorderDrag(SidebarItemViewModel item, Func<DependencyObject, DragDropEffects> doDragDrop)
    {
        if (_drag is not null)
        {
            return null;
        }

        var drag = new ReorderDrag();
        _drag = drag;
        item.IsDragged = true;
        try
        {
            doDragDrop(this);
        }
        finally
        {
            _drag = null;
            item.IsDragged = false;
            DropLine.Visibility = Visibility.Collapsed;
            MarkDropHeading(null);
        }

        return drag.DropIndex;
    }

    private bool IsReorder(DragEventArgs e) => _drag is not null && e.Data.GetDataPresent(FileDrag.SidebarReorderFormat);

    private void OnReorderDragOver(object sender, DragEventArgs e)
    {
        if (!IsReorder(e))
        {
            return; // folders from Explorer: the window registers them
        }

        e.Effects = ReorderEffect & e.AllowedEffects;
        e.Handled = true;
        _drag!.Inside = true;
        ShowTarget(e.GetPosition(RegisteredBody));
    }

    private void OnReorderDragLeave(object sender, DragEventArgs e)
    {
        if (!IsReorder(e))
        {
            return;
        }

        // Moving from one row to another raises DragLeave, then DragEnter (which shows the line again).
        _drag!.Inside = false;
        _drag.Target = null;
        DropLine.Visibility = Visibility.Collapsed;
        MarkDropHeading(null);
    }

    private void OnReorderDrop(object sender, DragEventArgs e)
    {
        if (!IsReorder(e))
        {
            return;
        }

        e.Handled = true;
        ShowTarget(e.GetPosition(RegisteredBody));
        _drag!.DropIndex = _drag.Target;
        e.Effects = _drag.DropIndex is null ? DragDropEffects.None : ReorderEffect & e.AllowedEffects;
    }

    /// <summary>Over the 登録フォルダ rows the line tells where the row lands: a plain arrow, not the copy cursor.</summary>
    private void OnReorderGiveFeedback(object sender, GiveFeedbackEventArgs e)
    {
        if (_drag is { Inside: true } && e.Effects != DragDropEffects.None)
        {
            e.UseDefaultCursors = false;
            Mouse.SetCursor(Cursors.Arrow);
            e.Handled = true;
        }
    }

    /// <summary>
    /// The insertion index for a drop at <paramref name="p"/> (coordinates of the 登録フォルダ body,
    /// which is also what the drop line is placed in): before the row whose upper half the pointer
    /// is on or above, else after the last row. The line never leaves the body.
    /// </summary>
    private void ShowTarget(Point p)
    {
        if (_drag is { } drag)
        {
            drag.Target = ShowRowTarget(Rows, RegisteredBody, DropLine, p);
        }
        else
        {
            MarkDropHeading(null);
        }
    }

    /// <summary>
    /// The insertion index among the rows of <paramref name="list"/> for a drop at <paramref name="p"/> (coordinates of
    /// <paramref name="body"/>, which the line is placed in): before the row whose upper half the pointer is on or
    /// above, else after the last row; null without rows. Over a 登録グループ heading (anywhere on it, also a folded
    /// one) the row goes first into that group: the index right below the heading, shown by highlighting the heading
    /// instead of the line. The line never leaves the body. A file row dragged out of
    /// its section (<paramref name="refuseOutside"/>: the capture follows the pointer anywhere) lands nowhere.
    /// </summary>
    private int? ShowRowTarget(ItemsControl list, FrameworkElement body, FrameworkElement line, Point p, bool refuseOutside = false)
    {
        int count = list.Items.Count;
        int index = count;
        double lineY = 0;
        SidebarGroupViewModel? heading = null;
        for (int i = 0; i < count; i++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container)
            {
                continue;
            }

            Point top = container.TranslatePoint(new Point(0, 0), body);
            lineY = top.Y + container.ActualHeight;
            if (container.DataContext is SidebarGroupViewModel group && p.Y >= top.Y && p.Y < lineY)
            {
                heading = group;
                index = i + 1;
                break;
            }

            if (p.Y < top.Y + (container.ActualHeight / 2))
            {
                index = i;
                lineY = top.Y;
                break;
            }
        }

        bool outside = refuseOutside && (p.X < 0 || p.X > body.ActualWidth || p.Y < 0 || p.Y > body.ActualHeight);
        int? target = count == 0 || outside ? null : index;
        MarkDropHeading(target is null ? null : heading);
        if (target is null || heading is not null || lineY < 0 || lineY > body.ActualHeight)
        {
            line.Visibility = Visibility.Collapsed;
            return target;
        }

        line.Margin = new Thickness(8, Math.Max(0, lineY - 1), 8, 0);
        line.Visibility = Visibility.Visible;
        return target;
    }

    /// <summary>A 登録グループ heading being dragged: its row (with the capture), its section's list, body and drop line.</summary>
    private sealed class GroupDrag(SidebarGroupViewModel group, FrameworkElement row, ItemsControl list, FrameworkElement body, FrameworkElement line)
    {
        public SidebarGroupViewModel Group { get; } = group;

        public FrameworkElement Row { get; } = row;

        public ItemsControl List { get; } = list;

        public FrameworkElement Body { get; } = body;

        public FrameworkElement Line { get; } = line;

        /// <summary>Where the group lands (null: outside the section's rows, the drop changes nothing).</summary>
        public int? Target { get; set; }
    }

    /// <summary>A 登録ファイル / 登録ペイン row being dragged within its section: the row (with the capture), its section's list, body and line.</summary>
    private sealed class RowDrag(object item, FrameworkElement row, ItemsControl list, FrameworkElement body, FrameworkElement line)
    {
        public object Item { get; } = item;

        public FrameworkElement Row { get; } = row;

        public ItemsControl List { get; } = list;

        public FrameworkElement Body { get; } = body;

        public FrameworkElement Line { get; } = line;

        /// <summary>The insertion index (null: outside the section's rows, the release changes nothing).</summary>
        public int? Target { get; set; }
    }

    private sealed class ReorderDrag
    {
        /// <summary>The pointer is over the 登録フォルダ rows.</summary>
        public bool Inside { get; set; }

        public int? Target { get; set; }

        public int? DropIndex { get; set; }
    }
}
