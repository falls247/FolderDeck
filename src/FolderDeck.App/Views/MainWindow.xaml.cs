using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Input;
using FolderDeck.Core.Layout;
using FolderDeck.Core.Ordering;
using FolderDeck.Core.Paths;
using FolderDeck.Core.Selection;
using FolderDeck.Core.Stores;
using FolderDeck.Core.Transfer;
using FolderDeck.Shell;
using FolderDeck.ViewModels;
using Microsoft.Win32;

namespace FolderDeck.Views;

public partial class MainWindow : Window, IMainView, ICardHost
{
    /// <summary>Check mark of the selected menu item (Segoe Fluent Icons).</summary>
    private const string CheckGlyph = "";

    private readonly MainViewModel _vm;
    private readonly ThemeManager _theme;
    private readonly CascadeController _cascade;
    private readonly ContextMenuFactory _menus;

    /// <summary>The edit box of an item's name (F2, 名前の変更, a new folder).</summary>
    private readonly RenameEditor _rename;

    /// <summary>
    /// The window was activated while a name was being edited (or a folder made for it): the
    /// activation's checks (<see cref="MainViewModel.OnActivatedAsync"/>) run once that is over,
    /// because their reload would end the edit box with a half-typed name.
    /// </summary>
    private bool _activationPending;

    /// <summary>
    /// Ctrl+Shift+N is making the folder, or Ctrl + S saving the clipboard image, whose edit box
    /// opens next (<see cref="CreateAndRenameAsync"/>): keys do nothing meanwhile, text is kept for the box.
    /// </summary>
    private bool _creatingItem;

    /// <summary>
    /// A committed name is being handled (<see cref="CommitRenameAsync"/>: its confirmation, the
    /// shell, the reload, maybe the box again). Closing the confirmation activates the window: its
    /// reload must not end a box that opens again meanwhile.
    /// </summary>
    private bool _committingRename;

    /// <summary>
    /// The paths F2 renames together (several selected, display order) while the edit box is open;
    /// null for one item. Taken when the name is committed, dropped when the box is cancelled.
    /// </summary>
    private IReadOnlyList<string>? _renameBatch;

    /// <summary>
    /// The slow second click on the selected item's name (Explorer's way into its edit box): the item
    /// selected alone and the armed rename. Its timer waits the double-click time after that click.
    /// </summary>
    private readonly SlowClickRename _slowRename = new();

    private DispatcherTimer? _slowRenameTimer;

    /// <summary>The pane whose selection <see cref="_slowRename"/> follows (the active one).</summary>
    private PaneViewModel? _selectionWatched;

    private readonly System.Text.StringBuilder _typeAhead = new();

    /// <summary>
    /// Set when the sidebar was just shown or hidden: the toggle sits right of the sidebar and moves
    /// with it, so the further presses of a double click would land on whatever took its place.
    /// </summary>
    private bool _sidebarJustToggled;

    /// <summary>Window messages the app reacts to (a drive came or went); created once the window has its handle.</summary>
    private MainWindowHook? _hook;

    /// <summary>The last Activated came from the held preview (F3): the hook's Activated after it (OnHookActivated) does nothing.</summary>
    private bool _activatedFromHeldPreview;

    /// <summary>
    /// When the drives were last read because the window was activated (<see cref="Environment.TickCount64"/>).
    /// Starts at the creation of the window: the list is read at startup anyway.
    /// </summary>
    private long _drivesReadAt = Environment.TickCount64;

    public MainWindow(MainViewModel vm, ThemeManager theme)
    {
        InitializeComponent();
        _vm = vm;
        _theme = theme;
        DataContext = vm;
        _menus = new ContextMenuFactory(vm);
        _cascade = new CascadeController(this, vm, _menus);
        vm.View = this;
        CardView.Host = this;
        _hiddenTabsMemoryBytes = vm.Services.Stores.Settings.Current.HiddenTabsMemoryMb * 1024L * 1024;
        vm.Services.Thumbnails.Evicted += RequestHiddenBudgetCheck; // any thread

        // The edit box ends synchronously; the rename runs after the input that ended it (a press
        // elsewhere, a lost focus) has been dealt with, so its confirmation never opens inside a
        // mouse or focus event.
        _rename = new RenameEditor(this, text => vm.Message.Info(text));
        _rename.Ended += committed =>
        {
            _cascade.SetEditing(IsAddressEditing);
            if (!committed)
            {
                _renameBatch = null;
                RunPendingActivation();
            }
        };
        _rename.Committed += (card, text) =>
        {
            // Ended(true) comes first and keeps the batch: it is taken here.
            var batch = _renameBatch;
            _renameBatch = null;
            _committingRename = true; // before the dispatch: an activation may come before it runs
            Dispatcher.BeginInvoke(() => _ = CommitRenameAsync(card, text, batch));
        };
        _menus.RenameRequested = card => BeginRename(card);
        _menus.NewFolderRequested = () => _ = CreateFolderAndRenameAsync();
        _menus.SaveClipboardImageRequested = folder => _ = CreateAndRenameAsync(() => _vm.SaveClipboardImageAsync(folder));

        // The stores are loaded before the window is created: the sidebar opens as it was saved
        // (shown at its width, or hidden).
        ApplySidebarLayout();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsSidebarCollapsed))
            {
                ApplySidebarLayout();
                _sidebarJustToggled = true;
            }
            else if (e.PropertyName == nameof(MainViewModel.ShownLayout))
            {
                BuildPanes(); // announced before ActivePane: the views are there when it is
            }
            else if (e.PropertyName == nameof(MainViewModel.ActivePane))
            {
                MarkActivePane();
                EndAddressEdit(); // the path in the box is the other pane's
                WatchCrumbs(vm.ActivePane); // the other pane's crumbs replace these

                // Another tab or pane: its kept selection was not picked just now, so the first click there
                // selects anew (no edit box for a click that only comes back to it).
                CancelSlowRename(forget: true);
                WatchSelection(vm.ActivePane);
            }
        };
        BuildPanes();
        WatchCrumbs(vm.ActivePane);
        WatchSelection(vm.ActivePane);

        // A closed tab's kept views go with it, not at the next change of the screen (they hold its cards).
        vm.Tabs.CollectionChanged += (_, e) =>
        {
            if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Move)
            {
                TrimKeptScreens();
            }
        };

        // Windows' names of the details view's extra columns are read once off the UI thread (the
        // built-in titles show until then; NewPaneView gives them to every pane's list).
        _ = LoadColumnTitlesAsync();

        // A click in a cascade opened from an item of a pane that is not the active one: that pane
        // becomes active first, so that what the click does (navigate, open, the menu) acts on it.
        _cascade.ContentActivated = element => ActivatePaneOf(element);

        // A sidebar row is one element: the pointer rests on it and its list goes beside it.
        Sidebar.ItemEntered += (row, item) => _cascade.AnchorMouseEnter(row, row, item);
        Sidebar.ItemMoved += (row, item, position) => _cascade.AnchorMouseMove(row, row, item, position);
        Sidebar.ItemLeft += row => _cascade.AnchorMouseLeave(row);
        Sidebar.ItemClicked += OnSidebarClicked;
        Sidebar.ItemContextMenu += (item, row) => _menus.Show(item.ToItemRef(), row);
        Sidebar.PcHeaderContextMenu += OnPcHeaderContextMenu;
        Sidebar.ItemExplorerRequested += OnSidebarExplorer;
        Sidebar.ItemDragRequested += OnSidebarDrag;
        Sidebar.Scrolled += () => _cascade.CloseAll();
        vm.DriveList.RowRemoved += row => _cascade.AnchorRemoved(row);
        vm.DriveList.Drives.CollectionChanged += (_, _) =>
        {
            // A drive came or went above the row a list hangs on: the row moved, the list did not.
            if (vm.DriveList.Drives.Any(d => d.IsHoverHeld))
            {
                _cascade.CloseAll();
            }
        };
        TabStrip.Interacted += () => _cascade.CloseAll();

        // A tab that is not shown is an anchor too: resting on its header lists its folder under it (TabLayoutViewModel as ICascadeAnchor).
        TabStrip.TabEntered += (element, tab) => _cascade.AnchorMouseEnter(element, element, tab);
        TabStrip.TabMoved += (element, tab, position) => _cascade.AnchorMouseMove(element, element, tab, position);
        TabStrip.TabLeft += element => _cascade.AnchorMouseLeave(element);
        TabStrip.TabsShifted += () => _cascade.AnchorsMoved<TabLayoutViewModel>();
        TabStrip.TabDraggedOverPanes += OnTabDraggedOverPanes;
        TabStrip.TabDroppedOnPanes += OnTabDroppedOnPanes;
        Sidebar.FileItemClicked += row =>
        {
            _cascade.CloseAll();
            _ = _vm.OpenRegisteredFileAsync(row);
        };
        Sidebar.PaneMoveRequested += (row, insertIndex) =>
        {
            _cascade.CloseAll(); // the rows below move
            _vm.MoveRegisteredPane(row, insertIndex);
        };
        Sidebar.FileMoveRequested += (row, insertIndex) =>
        {
            _cascade.CloseAll(); // the rows below move
            _vm.MoveRegisteredFile(row, insertIndex);
        };
        Sidebar.FileItemContextMenu += (row, element) =>
        {
            _cascade.CloseAll();
            _menus.ShowRegisteredFile(row, element);
        };
        Sidebar.PaneItemClicked += row =>
        {
            _cascade.CloseAll();
            _ = _vm.OpenRegisteredPaneAsync(row);
        };
        Sidebar.PaneItemContextMenu += (row, element) =>
        {
            _cascade.CloseAll();
            _menus.ShowRegisteredPane(row, element);
        };
        Sidebar.GroupClicked += group =>
        {
            _cascade.CloseAll(); // the rows below the heading move
            _vm.ToggleRegisteredGroup(group);
        };
        Sidebar.GroupMoveRequested += (group, insertIndex) =>
        {
            _cascade.CloseAll(); // the rows move
            _vm.MoveRegisteredGroup(group, insertIndex);
        };
        Sidebar.GroupAreaContextMenu += (kind, group, element) =>
        {
            _cascade.CloseAll();
            _menus.ShowRegisteredGroups(kind, group, element);
        };

        // §9.6 rule 5: these close every flyout at once (Popups are topmost windows). Not when the
        // activation goes to the held preview (F3: its search box takes the keyboard).
        Deactivated += (_, _) =>
        {
            CancelSlowRename(forget: true); // the click that brings the window back only selects
            if (!_cascade.IsFocusingHeldPreview && !_cascade.IsHeldPreviewWindow(_hook?.DeactivatedTo ?? 0))
            {
                _cascade.CloseAll();
            }
        };
        LocationChanged += (_, _) => _cascade.CloseAll();
        SizeChanged += (_, _) => _cascade.CloseAll();
        StateChanged += (_, _) => _cascade.CloseAll();
        _placementSave = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = PlacementSaveDelay };
        _placementSave.Tick += (_, _) => SavePlacementNow();
        LocationChanged += (_, _) => QueuePlacementSave();
        SizeChanged += (_, _) => QueuePlacementSave();
        StateChanged += (_, _) => QueuePlacementSave();
        SourceInitialized += (_, _) => ApplyPendingPlacement();
        Application.Current.Deactivated += (_, _) => _cascade.CloseAll();

        SourceInitialized += (_, _) => _theme.ApplyTitleBar(this);
        SourceInitialized += (_, _) => WatchWindowMessages();
        Activated += (_, _) =>
        {
            // What was selected while the window was inactive (a drop or paste from another app, a reload's prune)
            // is not a first click: the click that brings the window back only selects (before the press, WM_ACTIVATE).
            _slowRename.Forget();

            // Back from the held preview (a click here, or its hand-back): not a return to the app,
            // so nothing is read again; the hold ends.
            if (_cascade.IsHeldPreviewWindow(_hook?.ActivatedFrom ?? 0))
            {
                _activatedFromHeldPreview = true;
                _cascade.OnActivatedFromHeldPreview();
                return;
            }

            OnActivatedReadDrives();

            // A cut of ours may have been pasted in Explorer. Not under a name being edited (see _activationPending).
            if (IsNameBusy)
            {
                _activationPending = true;
                return;
            }

            _ = vm.OnActivatedAsync();
        };
        PreviewTextInput += OnPreviewTextInput;
        Closed += (_, _) =>
        {
            _vm.StopAutoRefresh();
            _hook?.Dispose();
        };
        PreviewMouseWheel += (_, e) =>
        {
            NoteInput();
            CancelSlowRename();
            ZoomTextByWheel(e);
        };

        // A pointer on its way to a click counts as input (the list must not move under it). Only a
        // real move: WPF raises a MouseMove of its own when the layout under a still pointer changes.
        PreviewMouseMove += (_, e) =>
        {
            var at = e.GetPosition(this);
            if (at != _lastPointer)
            {
                _lastPointer = at;
                NoteInput();

                // After a drop on a crumb WPF may never raise MouseEnter / MouseLeave for it (the OLE
                // drag hid the pointer from it): the first real move off the crumbs arms them again.
                if (_crumbQuiet && !IsOverCrumb(e.OriginalSource))
                {
                    _crumbQuiet = false;
                }
            }
        };
        theme.ThemeChanged += () => _theme.ApplyTitleBar(this);
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
        PreviewMouseDown += OnPreviewMouseDown;
        DragEnter += OnDragEnter;
        DragOver += OnDragOver;
        DragLeave += (_, _) =>
        {
            HideDropHint();
            SetDropMark(null);
            MarkDropView(null);
        };
        Drop += OnDrop;
        Closing += OnClosing;
        IsVisibleChanged += OnVisibleChanged;
        PreviewGotKeyboardFocus += (_, e) =>
        {
            if (_staleButton is not null && !ReferenceEquals(e.NewFocus, _staleButton))
            {
                _staleButton = null; // another element (a text box, a button clicked) has the focus now
            }
        };
        Closed += (_, _) => _closed = true;

        // The blank part of the item list: a press clears the selection, a right click offers paste.
        // The cards' own presses are not handled (ItemPointerTracker), and the scroll viewer may
        // mark a press handled when it takes the focus: handledEventsToo, then OriginalSource decides.
        ContentHost.AddHandler(MouseLeftButtonDownEvent, new MouseButtonEventHandler(OnContentLeftDown), handledEventsToo: true);
        ContentHost.MouseRightButtonUp += OnContentRightUp;
        ContentHost.AddHandler(GroupHeaderView.ToggleEvent, new EventHandler<GroupToggleEventArgs>(OnGroupToggle));
    }

    /// <summary>A click on a group's heading (▼ / ▶): collapses or expands that group of the pane it is in.</summary>
    private void OnGroupToggle(object? sender, GroupToggleEventArgs e)
    {
        e.Handled = true;
        _cascade.CloseAll();
        for (var node = e.OriginalSource as DependencyObject; node is not null; node = ParentOf(node))
        {
            if (node is PaneView { DataContext: PaneViewModel pane })
            {
                pane.ToggleGroupCollapsed(e.Key);
                return;
            }
        }
    }

    /// <summary>
    /// The window refuses to close silently while a paste copies or moves files or a delete moves
    /// them to the Recycle Bin: the operation runs on a background thread and would be cut off
    /// halfway. Asks first (default: キャンセル).
    /// </summary>
    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // 常駐モード: the user's close only hides (a program's WM_CLOSE, 終了 and the sign-out quit).
        if (!_exitRequested && !_sessionEnding && _vm.KeepRunningOnClose && _hook?.IsUserClose == true)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        if (!_sessionEnding && _vm.IsFileOperationRunning
            && !Confirm("終了しますか？", "ファイルの移動・コピー・削除が実行中です。終了すると途中で中断されます。", null, "終了する", danger: true))
        {
            e.Cancel = true;
            _exitRequested = false;
            return;
        }

        _vm.SaveState(CapturePlacement());
    }

    // ---- 常駐モード: hidden in the notification area ------------------------------------------

    /// <summary>Windows' names of the details view's extra columns, once read (null until then).</summary>
    private IReadOnlyDictionary<string, string>? _columnTitles;

    private async Task LoadColumnTitlesAsync()
    {
        try
        {
            _columnTitles = await _vm.Services.Properties.TitlesAsync();
            foreach (var view in _paneViews)
            {
                view.DetailsList.SetExtraTitles(_columnTitles);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("The titles of the extra details columns could not be read", ex);
        }
    }

    /// <summary>The next close quits (終了 in the tray, a request of another program).</summary>
    private bool _exitRequested;

    /// <summary>Windows ends the session: nothing may refuse or ask.</summary>
    private bool _sessionEnding;

    /// <summary>Closed already (the exit event can come right after a CloseMainWindow of the same script).</summary>
    private bool _closed;

    /// <summary>Hidden (or never shown: --background): the next show resumes the checks and refreshes the shown tab.</summary>
    private bool _resumeOnShow;

    /// <summary>Started with --background: the handle exists (hooks, tray, session monitor), the window is not shown.</summary>
    public void PrepareHidden()
    {
        _resumeOnShow = true;
        new WindowInteropHelper(this).EnsureHandle();
    }

    /// <summary>The window is shown cloaked once (laid out and drawn, nothing on screen) until <see cref="EndPrewarm"/>.</summary>
    private bool _prewarming;

    /// <summary>
    /// Started with --background, the first tab loaded: the window is laid out and drawn once while
    /// cloaked (no picture, no taskbar button), then hidden again. A window never drawn took about
    /// 400 ms to come up at the first reveal; after this it takes as long as the later ones.
    /// Not for a maximized window: WPF refuses to show it without activation (InvalidOperationException
    /// "ShowActivated が false で…"), and activating would take the focus at sign-in. It comes up a little
    /// slower at the first reveal instead.
    /// </summary>
    public void PrewarmHidden()
    {
        if (IsVisible || WindowState == WindowState.Maximized)
        {
            return;
        }

        nint hwnd = new WindowInteropHelper(this).EnsureHandle();
        if (!ShellInterop.SetCloaked(hwnd, true))
        {
            return;
        }

        _prewarming = true;
        bool activate = ShowActivated;
        ShowActivated = false;
        try
        {
            Show();
        }
        catch (InvalidOperationException ex)
        {
            AppLog.Warn("resident: could not draw the hidden window in advance", ex);
            _prewarming = false;
            ShellInterop.SetCloaked(hwnd, false);
            return;
        }
        finally
        {
            ShowActivated = activate; // never left false: every later Show of a maximized window would throw
        }

        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (_prewarming)
            {
                Hide();
                EndPrewarm();
                ArmResidentRelease(); // the first tab's caches go too if it is never shown
            }
        });
    }

    private void EndPrewarm()
    {
        _prewarming = false;
        ShellInterop.SetCloaked(new WindowInteropHelper(this).Handle, false);
    }

    /// <summary>Windows ends the session: the close must go through, without a question.</summary>
    public void AllowClose()
    {
        _sessionEnding = true;
        _exitRequested = true;
    }

    /// <summary>The state for an exit that WPF's shutdown may not reach (the session ends).</summary>
    public void SaveForExit() => _vm.SaveState(CapturePlacement());

    /// <summary>終了 in the tray, or another program asked to quit: closes for real (asks while a file operation runs).</summary>
    public void RequestExit(string by)
    {
        if (_closed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        AppLog.Info($"resident: exit requested by {by}");
        _exitRequested = true;
        if (_vm.IsFileOperationRunning && !IsVisible)
        {
            BringToFront(); // the question needs a visible owner
        }

        Close();
    }

    /// <summary>
    /// Shows the window (from hidden, minimized or behind others) and brings it to the front.
    /// <paramref name="askedAt"/>: when the request came (a second launch's signal), for the log.
    /// </summary>
    public void Reveal(string by, long? askedAt = null)
    {
        bool wasHidden = !IsVisible || _prewarming;
        long start = askedAt ?? Environment.TickCount64;
        if (_prewarming)
        {
            EndPrewarm(); // asked for while being drawn: it stays shown
            _resumeOnShow = false;
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => _ = _vm.OnWindowShownAsync());
        }

        BringToFront();
        if (wasHidden)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
                AppLog.Info($"resident: shown from hidden by {by} in {Environment.TickCount64 - start} ms"));
        }
    }

    private void HideToTray()
    {
        _cascade.CloseAll();
        var placement = CapturePlacement();
        Hide();
        _resumeOnShow = true;
        _vm.OnWindowHidden(placement);
        ArmResidentRelease();
        AppLog.Info("resident: window hidden to the notification area");
    }

    /// <summary>Starts (again) the wait of <see cref="ResidentReleaseAfter"/> before <see cref="ReleaseWhileResident"/>.</summary>
    private void ArmResidentRelease()
    {
        if (_residentReleaseTimer is null)
        {
            _residentReleaseTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = ResidentReleaseAfter };
            _residentReleaseTimer.Tick += (_, _) => ReleaseWhileResident();
        }

        _residentReleaseTimer.Stop();
        _residentReleaseTimer.Start();
    }

    private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            _residentReleaseTimer?.Stop(); // shown within the wait: nothing is let go
        }

        if (e.NewValue is true && _resumeOnShow && !_prewarming)
        {
            _resumeOnShow = false;

            // After the first frame: the refresh must not delay the window coming up.
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => _ = _vm.OnWindowShownAsync());
        }
    }

    // ---- window placement (§5.5) ------------------------------------------------------------

    /// <summary>How long after the last move, resize or maximize the placement is saved (a crash or a kill keeps it).</summary>
    private static readonly TimeSpan PlacementSaveDelay = TimeSpan.FromSeconds(1);

    private readonly DispatcherTimer _placementSave;

    /// <summary>The saved restored rectangle (physical pixels) to give the window once it has a handle (null: none).</summary>
    private Rect? _pendingNormal;

    /// <summary>
    /// Before the window has a handle: the DIPs (on a monitor of another DPI they land elsewhere, so they only place
    /// the window when the saved physical rectangle is missing or on no monitor), the physical rectangle for
    /// <see cref="ApplyPendingPlacement"/>, and maximized.
    /// </summary>
    public void RestorePlacement(WindowPlacementSetting? placement)
    {
        placement ??= new WindowPlacementSetting();
        _pendingNormal = placement.Normal is { IsPlausible: true } n
            && ShellInterop.IsTitleStripOnAnyMonitor(n.Left, n.Top, n.Width, 1.0)
            ? new Rect(n.Left, n.Top, n.Width, n.Height)
            : null;
        if (_pendingNormal is { } physical)
        {
            // Before the handle WPF turns DIPs into pixels at the system DPI: so the window is created on the saved
            // monitor (a maximized one is maximized there), and ApplyPendingPlacement gives it the exact rectangle.
            double system = Math.Max(1.0, System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX);
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = physical.Left / system;
            Top = physical.Top / system;
            Width = physical.Width / system;
            Height = physical.Height / system;
            if (placement.Maximized)
            {
                WindowState = WindowState.Maximized;
            }

            return;
        }

        Width = placement.Width;
        Height = placement.Height;
        var work = SystemParameters.WorkArea; // primary monitor, DIP
        bool visible = false;
        if (placement.Left is double left && placement.Top is double top)
        {
            double scale = Math.Max(1.0, System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX);
            // The title bar strip must land on some monitor, or the window would be unreachable.
            visible = ShellInterop.IsTitleStripOnAnyMonitor(left * scale, top * scale, placement.Width * scale, scale);
            if (visible)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }

        if (!visible)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Width = Math.Min(Width, work.Width);
            Height = Math.Min(Height, work.Height);
            Left = work.Left + ((work.Width - Width) / 2);
            Top = work.Top + ((work.Height - Height) / 2);
        }

        if (placement.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    /// <summary>The handle exists, the window is not shown yet: it gets the saved rectangle in physical pixels.</summary>
    private void ApplyPendingPlacement()
    {
        if (_pendingNormal is not { } normal)
        {
            return;
        }

        _pendingNormal = null;
        if (!ShellInterop.SetHiddenNormalPlacement(new WindowInteropHelper(this).Handle, normal))
        {
            AppLog.Warn($"window: could not restore the placement {normal}; the DIPs place it");
        }
    }

    /// <summary>Saves the placement <see cref="PlacementSaveDelay"/> after the last change, while the window is shown.</summary>
    private void QueuePlacementSave()
    {
        if (!IsVisible || _prewarming || _closed)
        {
            return;
        }

        _placementSave.Stop();
        _placementSave.Start();
    }

    private void SavePlacementNow()
    {
        _placementSave.Stop();
        if (!IsVisible || _prewarming || _closed)
        {
            return;
        }

        try
        {
            _vm.SaveWindowPlacement(CapturePlacement());
        }
        catch (Exception ex)
        {
            AppLog.Warn("window: could not save the placement", ex);
        }
    }

    private WindowPlacementSetting CapturePlacement()
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        var native = ShellInterop.GetNormalPlacement(new WindowInteropHelper(this).Handle);
        PixelRect? normal = native is { Normal: var r } && r.Width > 0 && r.Height > 0
            ? new PixelRect((int)r.Left, (int)r.Top, (int)r.Width, (int)r.Height)
            : null;
        return new WindowPlacementSetting
        {
            Left = double.IsFinite(bounds.Left) ? Math.Round(bounds.Left) : null,
            Top = double.IsFinite(bounds.Top) ? Math.Round(bounds.Top) : null,
            Width = double.IsFinite(bounds.Width) ? Math.Round(bounds.Width) : 1280,
            Height = double.IsFinite(bounds.Height) ? Math.Round(bounds.Height) : 800,
            // Minimized: as it comes back from the taskbar.
            Maximized = WindowState == WindowState.Maximized || (WindowState == WindowState.Minimized && native?.RestoresMaximized == true),
            Normal = normal is { IsPlausible: true } ? normal : null,
        };
    }

    /// <summary>A second instance asked us to come to the front (§4.4).</summary>
    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        ShowActivated = true; // a maximized window cannot be shown without it
        Show();
        Activate();
        Topmost = true;
        Topmost = false;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            ShellInterop.BringToFront(hwnd);
        }

        Focus();
    }

    // ---- keyboard and mouse (§8.2) ----------------------------------------------------------

    /// <summary>
    /// The menu key (<see cref="Key.Apps"/> or <see cref="Key.F10"/> of Shift+F10) whose press opened
    /// the list's menu; <see cref="Key.None"/> otherwise. Its release is swallowed too.
    /// </summary>
    private Key _menuKeyDown;

    /// <summary>
    /// The release of a menu key whose press the list used: neither WPF's keyboard context menu
    /// (raised on the release of Shift+F10 / Apps for the focused element) nor DefWindowProc
    /// (WM_SYSKEYUP of F10: the system menu's menu mode; WM_KEYUP of Apps: WM_CONTEXTMENU) gets it.
    /// Not reached while the focus is inside the menu that opened (a popup); nothing there acts on it.
    /// </summary>
    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_menuKeyDown != Key.None && key == _menuKeyDown)
        {
            _menuKeyDown = Key.None;
            e.Handled = true;
        }

        if (_altDropUp && key is Key.LeftAlt or Key.RightAlt)
        {
            // The Alt of an Alt + drop (a shortcut) is released after the drop: unhandled, its
            // WM_SYSKEYUP reaches DefWindowProc, which enters the system menu's mode, and the next
            // press only leaves that mode (the next drag did not start).
            _altDropUp = false;
            e.Handled = true;
        }
    }

    /// <summary>An Alt + drop just made shortcuts: the release of its Alt is swallowed (<see cref="OnPreviewKeyUp"/>).</summary>
    private bool _altDropUp;

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        NoteInput();
        CancelSlowRename(); // a key while the slow second click waits: no edit box under it
        if (e.Key == Key.Tab)
        {
            _staleButton = null; // Tab goes to the controls on purpose: a button it lands on takes Space again
        }
        if (_menuKeyDown != Key.None
            && (e.Key == Key.System ? e.SystemKey : e.Key) is var pressed
            && pressed != _menuKeyDown && pressed is not (Key.LeftShift or Key.RightShift))
        {
            _menuKeyDown = Key.None; // its release went to the menu's popup: a later one is not ours
        }

        if (ActiveList.IsMarqueeRunning)
        {
            // Esc puts the selection back; no other key may reload or change the list under the
            // box (F5, Ctrl+W, Delete, Ctrl+A, Backspace…). Alt+F4 still closes the window.
            if (e.Key == Key.Escape)
            {
                ActiveList.CancelMarquee();
            }

            e.Handled = !(e.Key == Key.System && e.SystemKey == Key.F4);
            return;
        }

        if (_rename.IsOpen)
        {
            // Every key belongs to the name's edit box (Enter, Esc and the text): no F5, Ctrl+W,
            // Alt+← or cascade key reloads or leaves the list from under it.
            return;
        }

        if (_creatingItem)
        {
            // The new item's edit box is about to open: typing goes to it (OnPreviewTextInput),
            // Backspace takes back what was typed, and no key navigates or deletes meanwhile.
            // Letters are not marked handled: that would drop their text input.
            if (e.Key == Key.Back && _typeAhead.Length > 0)
            {
                _typeAhead.Length--;
            }

            e.Handled = e.Key is Key.Enter or Key.Back;
            return;
        }

        bool inTextBox = Keyboard.FocusedElement is TextBox;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift)
        {
            _cascade.CloseForSelectionKeys(); // a Ctrl / Shift click is coming: nothing may cover the items
            return;
        }

        if (_cascade.IsOpen && (!inTextBox || key == Key.Escape) && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (_cascade.HandleKey(key))
            {
                e.Handled = true;
                return;
            }
        }

        if (!inTextBox && HandleSelectionKey(key, e))
        {
            e.Handled = true;
            return;
        }

        if (key == Key.Space && _staleButton is not null && ReferenceEquals(Keyboard.FocusedElement, _staleButton))
        {
            e.Handled = true; // nothing in the list took it (no cursor yet): still not the stale button's
            return;
        }

        switch (key)
        {
            case Key.F5:
                e.Handled = true;
                EndAddressEdit(); // not open over a reload of the whole list (see MainWindow.xaml)
                _vm.RefreshCommand.Execute(null);
                break;
            case Key.Back when !inTextBox && Keyboard.Modifiers == ModifierKeys.None:
                e.Handled = true;
                _vm.GoUpCommand.Execute(null);
                break;
            case Key.L when Keyboard.Modifiers == ModifierKeys.Control:
            case Key.D when Keyboard.Modifiers == ModifierKeys.Alt:
            case Key.F4 when Keyboard.Modifiers == ModifierKeys.None:
                e.Handled = true; // like Explorer: the address bar's path, selected (empty with no folder: no tab, an empty pane)
                BeginAddressEdit();
                break;
            case Key.F when Keyboard.Modifiers == ModifierKeys.Control && _vm.HasTab:
            case Key.E when Keyboard.Modifiers == ModifierKeys.Control && _vm.HasTab:
            case Key.F3 when Keyboard.Modifiers == ModifierKeys.None && _vm.HasTab:
                e.Handled = true; // like Explorer: the search box, its text selected
                BeginSearch();
                break;
            case Key.Tab when (Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.Control && _vm.Tabs.Count > 0 && !IsMenuTakingKeys():
                // Also in the search / address box, as in Explorer. Handled here, at the window's
                // preview, before WPF's focus traversal would move the focus (Ctrl+Tab's old effect).
                e.Handled = true;
                EndAddressEdit(); // the box shows the tab left (the search box closes with the tab)
                _vm.SelectAdjacentTab(back: (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
                break;
            case >= Key.D1 and <= Key.D9 when Keyboard.Modifiers == ModifierKeys.Control && _vm.Tabs.Count > 0 && !IsMenuTakingKeys():
            case >= Key.NumPad1 and <= Key.NumPad9 when Keyboard.Modifiers == ModifierKeys.Control && _vm.Tabs.Count > 0 && !IsMenuTakingKeys():
                e.Handled = true; // Ctrl+1…8: that tab; Ctrl+9: the last one (as Explorer)
                EndAddressEdit();
                int digit = key >= Key.NumPad1 ? key - Key.NumPad1 : key - Key.D1;
                _vm.SelectTabAt(digit == 8 ? int.MaxValue : digit);
                break;
            case Key.F1 or Key.OemQuestion or Key.Divide when ShortcutHelpWindow.IsToggleKey(e) && !IsMenuTakingKeys():
                // §3.3-2: the shortcut list. Also in the search / address box (neither key types text);
                // not while a name is edited (that branch returned above). The list closes itself.
                e.Handled = true;
                if (!e.IsRepeat)
                {
                    ShowShortcutHelp();
                }

                break;
            case Key.W when Keyboard.Modifiers == ModifierKeys.Control && _vm.HasPanes:
                e.Handled = true; // like Explorer: closes the shown tab (in a split, the active pane's tab), whatever its kind; an empty pane closes
                if (_vm.HasTab)
                {
                    _vm.CloseTabCommand.Execute(_vm.SelectedTab);
                }
                else
                {
                    _vm.CloseActivePaneCommand.Execute(null); // an empty pane; the blank page of ＋ goes back to the tab before it
                }

                break;
            case Key.Oem5 or Key.OemBackslash when (Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.Control && _vm.HasPanes && !IsMenuTakingKeys():
                // Ctrl + \ (the ¥ key and the ろ key of a Japanese keyboard, \ of others): left | right;
                // with Shift, top / bottom. Also in the search / address box (neither types with Ctrl).
                e.Handled = true;
                if (!e.IsRepeat)
                {
                    EndAddressEdit();
                    var axis = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? SplitAxis.Rows : SplitAxis.Columns;
                    if (_vm.SplitPaneCommand.CanExecute(axis))
                    {
                        _vm.SplitPaneCommand.Execute(axis); // as the toolbar's buttons: at the pane limit, closes the pane beside
                    }
                }

                break;
            case Key.F6 when (Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.None && _vm.HasPanes && !IsMenuTakingKeys():
                // the next / previous pane of the split (as Windows Terminal's focus moves); nothing otherwise
                if (_vm.IsSplit)
                {
                    e.Handled = true;
                    EndAddressEdit();
                    _vm.SelectAdjacentPane(back: (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
                }

                break;
            case Key.Left or Key.Right or Key.Up or Key.Down when Keyboard.Modifiers == (ModifierKeys.Alt | ModifierKeys.Shift) && _vm.IsSplit && !IsMenuTakingKeys():
                // the pane that way (Windows Terminal's Alt + arrow; here with Shift: Alt + ← → ↑ ↓ are back / forward / up / into)
                e.Handled = true;
                EndAddressEdit();
                _vm.MoveToPane(key switch
                {
                    Key.Left => PaneDirection.Left,
                    Key.Right => PaneDirection.Right,
                    Key.Up => PaneDirection.Up,
                    _ => PaneDirection.Down,
                });
                break;
            case Key.T when Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && !IsMenuTakingKeys():
                e.Handled = true; // as the browsers: the last closed tab comes back (also with no tab open)
                if (!e.IsRepeat)
                {
                    EndAddressEdit();
                    _vm.ReopenClosedTabCommand.Execute(null);
                }

                break;
            case Key.N when !inTextBox && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift):
                e.Handled = true; // like Explorer: a new folder in the folder shown, in its edit box
                if (!e.IsRepeat)
                {
                    _ = CreateFolderAndRenameAsync();
                }

                break;
            case Key.D when !inTextBox && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && !IsMenuTakingKeys():
                e.Handled = true; // the duplicates of the selected files, or of the whole folder
                if (!e.IsRepeat)
                {
                    _cascade.CloseAll();
                    _vm.FindDuplicatesFromKeys();
                }

                break;
            case Key.S when !inTextBox && Keyboard.Modifiers == ModifierKeys.Control:
                e.Handled = true; // the clipboard image as a PNG file in the folder shown, in its edit box
                if (!e.IsRepeat)
                {
                    _ = SaveClipboardImageFromKeysAsync();
                }

                break;
            case Key.Left when Keyboard.Modifiers == ModifierKeys.Alt:
            case Key.BrowserBack:
                e.Handled = true;
                _vm.GoBackCommand.Execute(null);
                break;
            case Key.Right when Keyboard.Modifiers == ModifierKeys.Alt:
            case Key.BrowserForward:
                e.Handled = true;
                _vm.GoForwardCommand.Execute(null);
                break;
            case Key.Up when !inTextBox && Keyboard.Modifiers == ModifierKeys.Alt && !IsMenuTakingKeys():
                e.Handled = true; // like Explorer: the parent folder (as Backspace and the toolbar's ↑)
                _vm.GoUpCommand.Execute(null);
                break;
            case Key.Down when !inTextBox && Keyboard.Modifiers == ModifierKeys.Alt && !IsMenuTakingKeys():
                if (e.IsRepeat)
                {
                    e.Handled = true; // a held Alt+↓ enters once (the old selection is still there while the folder loads)
                }
                else if (_vm.FolderToEnter() is { } folder)
                {
                    e.Handled = true;
                    _cascade.CloseAll(); // as Enter: OpenFolderTabAsync (a top-list folder) does not close it
                    _ = _vm.ActivateCardAsync(folder);
                }

                break;
        }
    }

    /// <summary>
    /// A menu takes the keys: the app's menu or Explorer's (shown or being prepared), or the focus in a
    /// ContextMenu (the toolbar's sort / filter menus). Alt+↑ ↓ then navigate nothing under it.
    /// </summary>
    private bool IsMenuTakingKeys() =>
        _cascade.IsMenuOpen
        || (Keyboard.FocusedElement is DependencyObject focused && RenameEditor.IsInContextMenu(focused));

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        NoteInput();
        CancelSlowRename(); // any press (a double click, a drag, a menu, another item); before the early returns below
        _typedName.Clear(); // a click ends the typed name, as a key move does
        _vm.HideKeyboardCursor(); // the cursor's frame is for the keys only (a click moves the cursor itself)
        _cascade.WindowPressed(e.OriginalSource as DependencyObject); // a list the keys opened closes on a press outside it
        ReleaseButtonFocus(e.OriginalSource as DependencyObject);
        // A press anywhere else commits the name being edited (first: the branches below may handle
        // the press). The items have no focus to take, so a lost focus alone would not end it.
        _rename.CommitIfOutside(e.OriginalSource);
        if (IsAddressEditing && !RenameEditor.IsWithin(e.OriginalSource as DependencyObject, AddressEdit))
        {
            EndAddressEdit();
        }

        if (IsSearchEditing && !RenameEditor.IsWithin(e.OriginalSource as DependencyObject, SearchBox))
        {
            // A press outside closes the search box (the items take no focus, so its lost focus would
            // not), keeping the search. After the press is handled: closing now filters the list
            // under the press, and the click could land on another item.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => EndSearch());
        }

        if (e.ChangedButton == MouseButton.Left && _sidebarJustToggled)
        {
            // ClickCount > 1: same spot and within the double-click time of the press that toggled
            // the sidebar. That press is dropped (a section header or a tab is there now); the first
            // press of a new click ends the guard.
            if (e.ClickCount > 1)
            {
                e.Handled = true;
                return;
            }

            _sidebarJustToggled = false;
        }

        // The mouse's back / forward buttons act on the pane under the pointer (handled here, at the
        // window's preview, before PaneView's own preview would make it active).
        if (e.ChangedButton is MouseButton.XButton1 or MouseButton.XButton2
            && PaneViewOf(e.OriginalSource as DependencyObject)?.Pane is { } pressed)
        {
            _vm.ActivatePane(pressed);
        }

        if (e.ChangedButton == MouseButton.XButton1)
        {
            e.Handled = true;
            _vm.GoBackCommand.Execute(null);
        }
        else if (e.ChangedButton == MouseButton.XButton2)
        {
            e.Handled = true;
            _vm.GoForwardCommand.Execute(null);
        }
    }

    /// <summary>
    /// The selection keys (not in a text box): the cursor's arrows, Home / End and Page keys (with
    /// Shift / Ctrl; → on a folder of the details list opens its cascade), Space / Ctrl+Space (a
    /// plain Space on a folder opens or closes its cascade instead), Ctrl+A, Esc (after the cascade had its turn), Shift+F10 / Apps
    /// (the selection's menu), Alt+Enter (プロパティ), Ctrl+C / Ctrl+X / Ctrl+V (and Ctrl+Insert /
    /// Shift+Insert), Delete (and Ctrl+D), F2 (rename), Enter (open) and Ctrl+Z / Ctrl+Y / Ctrl+Shift+Z
    /// (the app's undo / redo of its own file operations; not while a menu takes the keys). Copy, cut, delete, rename and open act on the selection only, never on
    /// the item under the pointer (nor the row the cascade's keys highlight); a held key repeats
    /// nothing (one paste or one delete confirmation per press). Delete only recycles: Shift+Delete
    /// (Explorer's permanent delete) and Ctrl+Delete are not used. Returns true when the key was used.
    /// </summary>
    private bool HandleSelectionKey(Key key, KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        if (key == Key.Escape && modifiers == ModifierKeys.None)
        {
            _typedName.Clear();
            if (_vm.ClearSelection())
            {
                return true;
            }

            if (_vm.HasTab && _vm.ActivePane.IsShowingDuplicates)
            {
                _vm.ActivePane.EndDuplicates(); // the next Esc: the folder's own list comes back
                return true;
            }

            return false;
        }

        // Arrows, Home / End, PageUp / PageDown move the keyboard cursor (ADR-1: the items never take
        // the focus; the cursor is the tab's SelectionModel.Cursor). Alt + arrows stay back / forward /
        // up / enter (the switch of OnPreviewKeyDown). The cascade had the plain arrows first.
        if (NavKeyOf(key) is { } nav && (modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) == 0)
        {
            if (IsMenuTakingKeys() || FocusedControlTakes(key))
            {
                return false;
            }

            // ADR-2: in the details list (one column, ← → move nothing sideways) a plain → on a folder
            // opens its list, like a tree's expand, and on a file its preview (← or Esc closes it).
            // The cards keep → for the move. A folder that has nothing to open moves on.
            if (nav == NavKey.Right && modifiers == ModifierKeys.None && ActiveList is DetailsListView
                && _vm.CursorCard() is { } item && (item.IsFolderLike || item.IsFile) && OpenCascadeFromKeys(item, toggle: false))
            {
                return true;
            }

            MoveCursorByKey(nav, modifiers);
            return true;
        }

        // Space: the cursor's item alone is selected; Ctrl+Space flips it. Not while a focused
        // button would be pressed by it (a toolbar button keeps the focus after a click).
        if (key == Key.Space && (modifiers & ~ModifierKeys.Control) == ModifierKeys.None)
        {
            if (IsMenuTakingKeys() || FocusedControlTakes(key))
            {
                return false;
            }

            if (modifiers == ModifierKeys.None && IsTypingName)
            {
                return false; // a space inside a typed name: its text input goes on to HandleTypedName
            }

            if (e.IsRepeat)
            {
                return true; // a held Ctrl+Space flips once
            }

            // After Ctrl + arrows (the dotted cursor off the selection) a plain Space flips the
            // cursor's item into the selection too, a folder as well, instead of selecting it alone
            // or opening its list: Ctrl + arrows and Space pick items one by one, as Ctrl + click does.
            if (modifiers == ModifierKeys.None && IsCtrlMoveMode())
            {
                return _vm.SelectAtCursor(toggle: true);
            }

            // ADR-2: a plain Space on a folder opens (or, open, closes) its list instead of selecting
            // it; the selection stays as it is. Ctrl+Space always flips. A folder that has nothing to
            // open is selected, as a file is.
            if (modifiers == ModifierKeys.None && _vm.CursorCard() is { OpensAsFolder: true } folder
                && OpenCascadeFromKeys(folder, toggle: true))
            {
                return true;
            }

            return _vm.SelectAtCursor(toggle: modifiers == ModifierKeys.Control);
        }

        // Shift+F10 / the Apps key: the selection's menu. Always used, also when it shows nothing:
        // an unhandled Shift+F10 (WM_SYSKEYDOWN) reaches DefWindowProc, which opens the window's
        // system menu (F10 enters its menu mode). The release is swallowed too (OnPreviewKeyUp).
        if ((key == Key.Apps && modifiers == ModifierKeys.None) || (key == Key.F10 && modifiers == ModifierKeys.Shift))
        {
            _menuKeyDown = key;
            if (!e.IsRepeat && _vm.HasTab && !IsMenuTakingKeys())
            {
                ShowMenuFromKeys();
            }

            return true;
        }

        // Alt+Enter: Explorer's プロパティ of the selection (nothing selected: of the folder shown).
        if (key == Key.Enter && modifiers == ModifierKeys.Alt)
        {
            if (IsMenuTakingKeys())
            {
                return false;
            }

            if (e.IsRepeat)
            {
                return true; // a held Alt+Enter opens one sheet
            }

            _cascade.CloseAll(); // as Enter: the sheet takes the foreground
            return _vm.ShowProperties();
        }

        if (key == Key.F2 && modifiers == ModifierKeys.None)
        {
            // The selected item (as Delete, never the item under the pointer); several: all of them
            // as "name (1)", "name (2)"…, the box on the focused one; nothing selected: nothing.
            if (!e.IsRepeat && _vm.RenameCandidate(out var batch) is { } card)
            {
                BeginRename(card, batch: batch);
            }

            return true;
        }

        // Ctrl+D is Explorer's other key for Delete: the same path (Recycle Bin, with the confirmation).
        if ((key == Key.Delete && modifiers == ModifierKeys.None) || (key == Key.D && modifiers == ModifierKeys.Control))
        {
            if (e.IsRepeat)
            {
                return true; // a held Delete asks once
            }

            var selected = _vm.SelectedItems();
            if (selected.Count == 0)
            {
                return false; // nothing selected: not used (never the item under the pointer)
            }

            e.Handled = true; // before the modal confirmation
            _cascade.CloseAll(); // as BeforeNavigate: the reload replaces the cascade
            _ = _vm.DeleteAsync(selected);
            return true;
        }

        if (key == Key.Enter && modifiers == ModifierKeys.None)
        {
            // A menu item takes Enter (the app's menu, Explorer's menu being prepared or shown).
            if (_cascade.IsMenuOpen
                || (Keyboard.FocusedElement is DependencyObject focused && RenameEditor.IsInContextMenu(focused)))
            {
                return false;
            }

            if (e.IsRepeat)
            {
                return true; // a held Enter opens once
            }

            if (_vm.SelectedItems().Count == 0)
            {
                return false; // nothing selected: not used (never the item under the pointer)
            }

            e.Handled = true; // before a modal confirmation (a program, many items)
            _cascade.CloseAll(); // as Delete: what opens replaces the cascade
            return _vm.OpenSelection();
        }

        // Ctrl+Z / Ctrl+Y / Ctrl+Shift+Z: the app's own history of its file operations (never
        // Explorer's, see RemovedVerbs in ShellContextMenu). Text boxes keep their own undo: this
        // method is not called while one has the focus.
        bool redoKeys = (key == Key.Y && modifiers == ModifierKeys.Control)
            || (key == Key.Z && modifiers == (ModifierKeys.Control | ModifierKeys.Shift));
        if ((key == Key.Z && modifiers == ModifierKeys.Control) || redoKeys)
        {
            if (IsMenuTakingKeys())
            {
                return false; // a menu has the keys
            }

            if (!e.IsRepeat) // a held key undoes once
            {
                _cascade.CloseAll(); // as Delete: the reload replaces the cascade
                _vm.LeaveDuplicates(); // what comes back is shown in the folder's own list
                _ = redoKeys ? _vm.RedoAsync() : _vm.UndoAsync();
            }

            return true;
        }

        // Ctrl+Insert / Shift+Insert: the old keys of コピー / 貼り付け, taken as Ctrl+C / Ctrl+V.
        if (key == Key.Insert && modifiers is (ModifierKeys.Control or ModifierKeys.Shift))
        {
            key = modifiers == ModifierKeys.Control ? Key.C : Key.V;
            modifiers = ModifierKeys.Control;
        }

        if (modifiers != ModifierKeys.Control || key is not (Key.A or Key.C or Key.X or Key.V))
        {
            return false;
        }

        if (e.IsRepeat)
        {
            return true; // swallowed: a held Ctrl+V must not start one paste per repeat
        }

        switch (key)
        {
            case Key.A:
                _cascade.CloseAll();
                _vm.SelectAll();
                break;
            case Key.C:
            case Key.X:
                var items = _vm.SelectedItems();
                if (items.Count > 0)
                {
                    _vm.CopyToClipboard(items, cut: key == Key.X);
                }

                break;
            case Key.V:
                if (!_vm.HasTab && !ShellClipboard.HasFiles() && ShellClipboard.HasText())
                {
                    // no folder to paste into (no tab, an empty pane, the blank page of ＋): a copied path goes to
                    // the address bar, for Enter to open (nothing opens or runs on the paste itself)
                    BeginAddressEdit();
                    if (IsAddressEditing)
                    {
                        AddressEdit.Paste(); // the box's own paste: replaces the selection (all of the box), the caret at its end
                    }

                    break;
                }

                if (_vm.PasteFolderOf(null) is { } folder)
                {
                    _vm.LeaveDuplicates(); // the pasted items are shown in the folder's own list
                    _ = _vm.PasteAsync(folder);
                }
                else
                {
                    _vm.Message.Info(_vm.HasTab && _vm.ActivePane.FolderTargetPath is not null && _vm.ActivePane.IsLoading
                        ? "フォルダの読み込みが終わってから貼り付けてください。"
                        : "この一覧には貼り付けできません。");
                }

                break;
        }

        return true;
    }

    private static NavKey? NavKeyOf(Key key) => key switch
    {
        Key.Left => NavKey.Left,
        Key.Right => NavKey.Right,
        Key.Up => NavKey.Up,
        Key.Down => NavKey.Down,
        Key.Home => NavKey.Home,
        Key.End => NavKey.End,
        Key.PageUp => NavKey.PageUp,
        Key.PageDown => NavKey.PageDown,
        _ => null,
    };

    /// <summary>
    /// The focused control uses <paramref name="key"/> itself, so the list's cursor leaves it alone:
    /// Space presses a focused button or ticks a box; a list, a slider or a scroll bar keeps its
    /// arrows. Text boxes never get here (HandleSelectionKey is not called in one).
    /// </summary>
    /// <summary>
    /// The button that still holds the keyboard focus although the list was used since (see
    /// <see cref="ReleaseButtonFocus"/>): Space is the list's, not that button's. Cleared by Tab (the
    /// user goes to the controls on purpose) and when another element takes the focus.
    /// </summary>
    private ButtonBase? _staleButton;

    /// <summary>
    /// A button keeps the keyboard focus after its click (and its frame is not drawn: the toolbar's
    /// and the sidebar's icon buttons have no focus visual), and the items never take the focus
    /// (ADR-1). Without this, after a click on e.g. the sidebar's 登録 button every Space went to it
    /// (<see cref="FocusedControlTakes"/>) and opened the folder dialog again, also after Ctrl +
    /// arrows. So a press on anything but that button (an item, the blank list, a sidebar row) and a
    /// move of the list's cursor by the keys mark the button stale. The focus itself is not moved:
    /// the window is a focus scope, and focusing it hands the focus straight back to the button
    /// (seen with Window.Focus), as does the activation after a dialog. A button reached with Tab
    /// still takes Space until the list is used. Text boxes are left alone.
    /// </summary>
    private void ReleaseButtonFocus(DependencyObject? pressed = null)
    {
        if (Keyboard.FocusedElement is ButtonBase button && (pressed is null || !RenameEditor.IsWithin(pressed, button)))
        {
            _staleButton = button;
        }
    }

    private bool FocusedControlTakes(Key key) => Keyboard.FocusedElement switch
    {
        ButtonBase button => key == Key.Space && !ReferenceEquals(button, _staleButton),
        Selector or Slider or ScrollBar => true,
        _ => false,
    };

    /// <summary>
    /// Space (any view) or → (the details list) on the cursor's folder: the list the hover would open
    /// (the card's overlay, the flyout beside the row's name), at once. The item is scrolled into view
    /// and laid out first (its row may not be realized: the card or the name cell is the element the
    /// list hangs on); that scroll closes whatever list was open. With <paramref name="toggle"/> a
    /// list already open on this folder closes instead. False when nothing opens (the key then acts
    /// as on a file). The selection is left alone: the cursor may be off it after Ctrl + arrows.
    /// </summary>
    private bool OpenCascadeFromKeys(CardViewModel folder, bool toggle)
    {
        // (a file row of the details list: its preview, see the → in HandleSelectionKey)
        _typedName.Clear(); // → in the details list: a move like the arrows (Space gets here only when no name is typed)
        if (_cascade.IsOpenOn(folder))
        {
            if (toggle)
            {
                _cascade.CloseAll();
            }

            return true;
        }

        return ActiveList.BringItemIntoView(folder) switch
        {
            CardView card => _cascade.OpenFromKeys(card),
            DetailsRowView row when CardAnchor.For(folder, _vm.Services.Icons) is { } anchor => anchor.File is not null
                ? _cascade.OpenPreviewFromKeys(row.CascadeAnchor, anchor)
                : _cascade.OpenFromKeys(row.CascadeAnchor, anchor),
            _ => false,
        };
    }

    /// <summary>
    /// The tab and the cursor item of the last Ctrl + arrow (Ctrl without Shift): while the cursor is
    /// still there, in that tab, with its frame drawn, a plain Space adds instead of replacing.
    /// </summary>
    private (PaneViewModel Tab, string Path)? _ctrlMovedTo;

    private bool IsCtrlMoveMode() =>
        _ctrlMovedTo is { } moved && ReferenceEquals(moved.Tab, _vm.ActivePane) && _vm.ActivePane.ShowsCursor
        && _vm.ActivePane.Selection.Cursor is { } cursor && PathTools.PathEquals(cursor, moved.Path);

    /// <summary>
    /// Moves the cursor of the shown list: a plain key selects the target alone, Shift the range from
    /// the anchor, Ctrl only moves the cursor (Ctrl+Shift adds the range). The target is scrolled
    /// into view through the virtualizing panel (its row may not be realized yet).
    /// </summary>
    private void MoveCursorByKey(NavKey nav, ModifierKeys modifiers)
    {
        ReleaseButtonFocus(); // the keys work the list now: the Space that follows must not press a button
        _typedName.Clear(); // as in Explorer, a move ends the typed name: a Space now selects, a letter starts anew
        _cascade.CloseAll(); // the cursor leaves the item a list or a preview may hang on
        _cascade.NoteKeyMove(); // the scroll below moves items under a resting pointer: not a hover
        var list = ActiveList;
        if (_vm.MoveCursor(nav, list.ItemsPerRow, list.PageRows,
                select: (modifiers & ModifierKeys.Control) == 0,
                extend: (modifiers & ModifierKeys.Shift) != 0) is { } card)
        {
            list.BringItemIntoView(card);
        }

        _ctrlMovedTo = (modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == ModifierKeys.Control
            && _vm.ActivePane.Selection.Cursor is { } at
            ? (_vm.ActivePane, at)
            : null;
    }

    /// <summary>
    /// A left press in the item area clears the selection, unless it is on an item (its click
    /// decides on release), on a scroll bar, a button or a grip, or a Ctrl / Shift click is meant.
    /// On the blank part of the list it also arms a marquee (rubber-band selection, as in Explorer):
    /// dragged past the system drag distance, the items the box touches are selected (Ctrl: flipped
    /// against the selection of the press, Shift: added to it). Not while the tab loads or a name
    /// is being edited.
    /// </summary>
    private void OnContentLeftDown(object sender, MouseButtonEventArgs e)
    {
        // A details row's empty column (right of the last shown column) is blank area too, as in Explorer:
        // the row ignores the press there (DetailsRowView.OnMouseLeftButtonDown).
        var list = ActiveList;
        bool blankColumn = _vm.HasTab && list.RealizedItemAt(e) is DetailsRowView row && row.IsInBlankColumn(e);
        if ((!blankColumn && IsOnItemOrControl(e.OriginalSource)) || IsOnPaneBanner(e.OriginalSource))
        {
            return;
        }

        var modifiers = Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift);
        if (modifiers == 0)
        {
            _vm.ClearSelection();
        }

        // Any press (a quick second one too: nothing on the blank part reacts to a double click).
        if (e.RightButton == MouseButtonState.Pressed || !_vm.HasTab
            || _vm.ActivePane.IsLoading || IsNameBusy || list.IsMarqueeRunning
            || (!blankColumn && list.RealizedItemAt(e) is not null)
            || _vm.BeginMarquee(modifiers) is not { } marquee)
        {
            return;
        }

        list.BeginMarquee(e, new MarqueeHandlers(
            Started: () => _cascade.BeginDrag(), // hidden and no hover while the box is dragged
            BoxChanged: box => _vm.UpdateMarquee(marquee, box),
            Ended: (cancelled, started) =>
            {
                if (cancelled)
                {
                    _vm.CancelMarquee(marquee);
                }

                if (started)
                {
                    _cascade.EndDrag();
                }
            }));
    }

    /// <summary>
    /// A right click on the blank area that nothing else took: the menu of the folder shown
    /// (貼り付け, 最新の情報に更新, its own entries and Explorer's background menu of it; only the first
    /// two without a folder on screen, see <see cref="ContextMenuFactory.ShowBlank"/>). A click
    /// that only reached the blank area because the items view does not hit test (while the tab
    /// loads) but lies on a realized item still gets that item's menu.
    /// </summary>
    private void OnContentRightUp(object sender, MouseButtonEventArgs e)
    {
        if (ActiveList.IsMarqueeRunning)
        {
            e.Handled = true; // the captured list sees the release: no menu, it would take the capture
            return;
        }

        if (e.Handled || !_vm.HasPanes || IsOnItemOrControl(e.OriginalSource) || IsOnPaneBanner(e.OriginalSource))
        {
            return;
        }

        e.Handled = true;
        if (!_vm.HasTab)
        {
            // an empty pane (the press made it the active one): only the pane entries
            _cascade.CloseAll();
            _menus.ShowEmptyPane(ActivePaneView.ItemsHost);
            return;
        }

        if (ActiveList.RealizedItemAt(e) is { } view
            && ((view as CardView)?.ViewModel ?? (view as DetailsRowView)?.ViewModel) is { } item)
        {
            // No path in the log: the type of the source and the load state tell why it fell through.
            FolderDeck.Core.Infrastructure.AppLog.Info(
                $"Item right click reached the blank area: source {e.OriginalSource?.GetType().Name ?? "null"}, "
                + $"view {view.GetType().Name}, loading {_vm.ActivePane.IsLoading}");
            ItemContextMenu(item, view);
            return;
        }

        _cascade.CloseAll();
        _menus.ShowBlank(ActivePaneView.ItemsHost);
    }

    /// <summary>
    /// The element pressed is (inside) a card, a details row, a scroll bar, a button, a grip or a
    /// text box (the name's edit box: it sits in the list's adorner layer, outside the item view,
    /// and its own presses and context menu are its business).
    /// </summary>
    private static bool IsOnItemOrControl(object source)
    {
        for (var node = source as DependencyObject; node is not null; node = ParentOf(node))
        {
            if (node is CardView or DetailsRowView or ScrollBar or ButtonBase or Thumb or TextBoxBase)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The parent of an element; text runs are not visuals: they are walked up through the logical tree.</summary>
    private static DependencyObject? ParentOf(DependencyObject node) =>
        node is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
            ? System.Windows.Media.VisualTreeHelper.GetParent(node)
            : LogicalTreeHelper.GetParent(node);

    private void OnHideMessage(object sender, RoutedEventArgs e) => _vm.Message.Hide();

    // The popups of the cascade are placed in screen coordinates: they close before the sidebar moves.
    private void OnSplitterDragStarted(object sender, DragStartedEventArgs e) => _cascade.CloseAll();

    private void OnSplitterDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!_vm.IsSidebarCollapsed)
        {
            _vm.SidebarWidth = SidebarColumn.ActualWidth; // never the 0 of a hidden sidebar
        }
    }

    /// <summary>
    /// Shows the sidebar at its saved width, or hides it together with the splitter. The column's
    /// minimum goes first: a width below the minimum is not applied, and a minimum left behind would
    /// keep an empty strip where the sidebar was.
    /// </summary>
    private void ApplySidebarLayout()
    {
        _cascade.CloseAll(); // a list beside a sidebar row loses its row, the others move
        bool collapsed = _vm.IsSidebarCollapsed;
        if (collapsed)
        {
            SidebarColumn.MinWidth = 0;
            SidebarColumn.Width = new GridLength(0);
            HideDropHint();
        }
        else
        {
            SidebarColumn.MinWidth = AppSettings.SidebarWidthMin;
            SidebarColumn.Width = new GridLength(AppSettings.ClampSidebarWidth(_vm.SidebarWidth));
        }

        SidebarPane.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        SidebarSplitter.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// A view mode button became the checked one. After a click the command sets the same value
    /// again, and when the view model changed first this is its own value coming back: both do
    /// nothing. What is left is a button checked from outside (UI Automation's "select"), which
    /// runs no command.
    /// </summary>
    private void OnViewModeChecked(object sender, RoutedEventArgs e)
    {
        // DataContext, not _vm: the buttons exist before the constructor has set the field.
        if (sender is RadioButton { CommandParameter: CardShape shape } && DataContext is MainViewModel vm)
        {
            vm.CardShape = shape;
        }
    }

    /// <summary>
    /// Toolbar filter button (top level of 最近の履歴 / よく使う項目): everything, folders only or
    /// files only, the current one checked.
    /// </summary>
    private void OnFilterClick(object sender, RoutedEventArgs e)
    {
        _cascade.CloseAll();
        var current = _vm.ActivePane.Filter;
        var menu = new ContextMenu
        {
            PlacementTarget = (UIElement)sender,
            Placement = PlacementMode.Bottom,
        };
        foreach (var filter in ItemFilters.Values)
        {
            bool selected = filter == current;
            var item = new MenuItem
            {
                Header = FilterLabels.Long(filter),
                Tag = selected ? CheckGlyph : string.Empty, // the menu style draws Tag as a glyph
                IsCheckable = true,
                IsChecked = selected,
            };
            item.Click += (_, _) => _vm.SetFilter(filter);
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    /// <summary>
    /// Toolbar sort button: a menu of every mode, the current one checked, and on 最近の履歴 /
    /// よく使う項目 and folder tabs 「手動の並びをリセット」 (enabled when cards were dragged there).
    /// </summary>
    private void OnSortClick(object sender, RoutedEventArgs e)
    {
        _cascade.CloseAll();
        var current = _vm.ActivePane.SortMode;
        var menu = new ContextMenu
        {
            PlacementTarget = (UIElement)sender,
            Placement = PlacementMode.Bottom,
        };
        foreach (var mode in CardSortModes.All)
        {
            bool selected = mode == current;
            var item = new MenuItem
            {
                Header = SortModeLabels.Long(mode),
                Tag = selected ? "" : string.Empty, // check mark (the menu style draws Tag as a glyph)
                IsCheckable = true,
                IsChecked = selected,
            };
            item.Click += (_, _) => _vm.SetSortMode(mode);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var pane = _vm.ActivePane;
        var groups = new MenuItem { Header = SortModeLabels.GroupMenu, IsEnabled = _vm.HasTab };
        foreach (var mode in CardGroupModes.All)
        {
            bool selected = mode == pane.GroupMode;
            var item = new MenuItem
            {
                Header = SortModeLabels.Group(mode, pane.IsTopList),
                Tag = selected ? "\uE73E" : string.Empty, // CheckMark
                IsCheckable = true,
                IsChecked = selected,
            };
            item.Click += (_, _) => _vm.SetGroupMode(pane, mode);
            groups.Items.Add(item);
        }

        menu.Items.Add(groups);

        if (_vm.ShowResetManualOrder)
        {
            menu.Items.Add(new Separator());
            var reset = new MenuItem
            {
                Header = SortModeLabels.ResetManual,
                Tag = "", // undo glyph
                IsEnabled = _vm.CanResetManualOrder,
                ToolTip = SortModeLabels.ResetManualTipFor(_vm.ActivePane.Kind),
            };
            ToolTipService.SetShowOnDisabled(reset, true);
            reset.Click += (_, _) => _ = _vm.ResetManualOrderAsync();
            menu.Items.Add(reset);
        }

        menu.IsOpen = true;
    }

    // ---- drag & drop: registration and drops on folders (§10.1, P1) ----------------------------

    // Folders dropped from Explorer on the window are registered (the hint shows at the top of the
    // sidebar; no hint while the sidebar is hidden). Over a folder (a folder card or row, a
    // 登録フォルダ or drive row, a folder name of the address bar) a drop is a move or copy into it
    // instead, also for the app's own drags (FolderDropOf); so is the rest of the list area of a
    // tab that shows a folder (the shown folder, FolderTargetAt). Refused there, it is no registration
    // either, and nowhere in the address bar is (IsInAddressBar). Drags the app started itself
    // (cards, rows, previews, sidebar rows) carry a file drop too, for other apps: released elsewhere
    // over the window they are never a registration.
    private static bool CanDrop(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) && !IsOwnDrag(e.Data);

    private static bool IsOwnDrag(IDataObject data) => FileDragOut.IsDragging || FileDrag.IsFromThisApp(data.GetDataPresent);

    /// <summary>
    /// The folder under the pointer during a drag, and what to highlight (a <see cref="CardViewModel"/>,
    /// <see cref="SidebarItemViewModel"/> or <see cref="BreadcrumbItem"/>; null for the list itself).
    /// <paramref name="ShownFolder"/>: the blank part of the shown folder's list or one of its files,
    /// which drops into that folder (Explorer's rule; Ctrl may duplicate in place there).
    /// <paramref name="OnFile"/>: the path of the file card or row under the pointer (a release on a
    /// dragged item itself does nothing, as in Explorer). <paramref name="Refused"/>: a part of a real
    /// folder's list that takes no drop now (loading, a failed load, a busy or missing folder item);
    /// it refuses the drop instead of making it a registration, so the list has no registering holes.
    /// </summary>
    private readonly record struct FolderTarget(string Folder, object? Mark, bool ShownFolder = false, string? OnFile = null, bool Refused = false);

    /// <summary>
    /// A drag over a folder: the folder, the dragged paths, the effect a release would have there,
    /// and whether that release duplicates items already in the shown folder (<see cref="FileDrag.CopiesInPlace"/>).
    /// </summary>
    private readonly record struct FolderDrop(FolderTarget Target, IReadOnlyList<string> Sources, DropEffects Effect, bool CopyInPlace);

    /// <summary>The folder highlighted as the drop target (null: none).</summary>
    private object? _dropMark;

    /// <summary>The file drop of another app's drag, read once per drag (DragOver comes many times a second).</summary>
    private (IDataObject Data, string[]? Paths)? _externalDrop;

    /// <summary>
    /// A drag from another app comes in: the cascade closes (its popups would cover the folders and
    /// are not drop targets). The app's own drags have hidden it already (<see cref="CascadeController.BeginDrag"/>).
    /// </summary>
    private void OnDragEnter(object sender, DragEventArgs e)
    {
        if (!FileDragOut.IsDragging)
        {
            _cascade.CloseAll();
        }

        OnDragOver(sender, e);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        NoteInput(); // OLE calls it over and over during a drag over the window
        if (RegisterKindAt(e.OriginalSource) is null)
        {
            Sidebar.HideRegisterDropTargets(); // left the sections that place a registration: their line (or heading mark) goes
        }

        if (DragOverEmptyPane(e))
        {
            return; // a folder onto an empty pane: it opens there
        }

        if (FolderDropOf(e) is { } drop)
        {
            Sidebar.HideRegisterDropTargets(); // into a 登録フォルダ row now: no line between the rows
            e.Effects = ToWpf(drop.Effect);
            SetDropMark(drop.Effect == DropEffects.None ? null : drop.Target.Mark);
            string name = PathTools.DisplayName(drop.Target.Folder);
            ShowDropHint(drop.Effect switch
            {
                DropEffects.Move => $"「{name}」へ移動",
                DropEffects.Copy => $"「{name}」へコピー",
                DropEffects.Link => $"「{name}」にショートカットを作成",
                _ => null,
            });
            e.Handled = true;
            return;
        }

        SetDropMark(null);
        bool ok = (CanDrop(e) && !IsInAddressBar(e.OriginalSource)) || RegistersOwnDrag(e);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        var kind = ok ? RegisterKindAt(e.OriginalSource) : null;
        string? group = kind is { } section ? Sidebar.ShowRegisterDropTarget(section, e, out _) : null;
        if (kind is null)
        {
            Sidebar.HideRegisterDropTargets();
        }

        ShowDropHint(!ok ? null
            : group is not null ? $"ドロップして「{group}」に登録"
            : kind == RegisteredSectionKind.Files ? "ドロップしてファイルを登録" : "ドロップして登録");
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (DropOnEmptyPane(e))
        {
            SetDropMark(null);
            return;
        }

        var drop = FolderDropOf(e); // the position and the keys at the release decide again
        SetDropMark(null);
        HideDropHint();
        _externalDrop = null;
        if (drop is { } d)
        {
            e.Handled = true;
            if (d.Target.Mark is BreadcrumbItem)
            {
                _crumbQuiet = true; // the pointer rests on the crumb after the drop: no list under it until it leaves (OnCrumbMouseLeave)
            }

            if (d.Effect is not (DropEffects.Move or DropEffects.Copy or DropEffects.Link))
            {
                e.Effects = DragDropEffects.None;
                return;
            }

            if (d.Effect == DropEffects.Link)
            {
                // Alt: shortcuts, made by the app after the drop (the source keeps its items).
                e.Effects = DragDropEffects.Link;
                _altDropUp = Keyboard.IsKeyDown(Key.LeftAlt) || Keyboard.IsKeyDown(Key.RightAlt);
                if (FileDragOut.Current is { } linker)
                {
                    linker.Dropped = new InAppDrop(d.Target.Folder, TransferKind.Copy, Link: true);
                    return;
                }

                string[] linked = [.. d.Sources];
                string linkFolder = d.Target.Folder;
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _ = _vm.LinkDropAsync(linked, linkFolder, fromOtherApp: true));
                return;
            }

            var kind = d.Effect == DropEffects.Move ? TransferKind.Move : TransferKind.Copy;

            // Copy, never Move: the app moves the items itself, after the drop. Move would let the
            // source delete the originals, also those then skipped in the shell's dialogs.
            e.Effects = ToWpf(FileDrag.DropResult(d.Effect));
            if (FileDragOut.Current is { } own)
            {
                own.Dropped = new InAppDrop(d.Target.Folder, kind, d.CopyInPlace); // run by FinishDrag once DoDragDrop returned
                return;
            }

            // Another app's drag: let its DoDragDrop return first (Explorer waits for this Drop).
            string[] paths = [.. d.Sources];
            string folder = d.Target.Folder;
            bool copyInPlace = d.CopyInPlace;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _ = _vm.DropAsync(paths, folder, kind, fromOtherApp: true, copyInPlace));
            return;
        }

        if (RegistersOwnDrag(e) && FileDragOut.Current is { } registering)
        {
            e.Handled = true;
            e.Effects = DragDropEffects.Copy; // nothing leaves its place: FinishDrag registers the folders
            registering.RegisterOnDrop = true;
            registering.RegisterAsFiles = IsInFilesArea(e.OriginalSource);
            if (RegisterKindAt(e.OriginalSource) is { } placeIn)
            {
                Sidebar.ShowRegisterDropTarget(placeIn, e, out int? at);
                registering.RegisterIndex = at;
            }

            Sidebar.HideRegisterDropTargets();
            return;
        }

        if (!CanDrop(e) || IsInAddressBar(e.OriginalSource) || e.Data.GetData(DataFormats.FileDrop) is not string[] dropped)
        {
            return;
        }

        e.Handled = true;
        int? insertIndex = null;
        var registerKind = RegisterKindAt(e.OriginalSource);
        if (registerKind is { } section)
        {
            Sidebar.ShowRegisterDropTarget(section, e, out insertIndex);
            Sidebar.HideRegisterDropTargets();
        }

        await (registerKind == RegisteredSectionKind.Files ? _vm.RegisterDroppedFilesAsync(dropped, insertIndex) : _vm.RegisterDroppedAsync(dropped, insertIndex));
    }

    /// <summary>
    /// The section a drop that registers is placed in by its position (<see cref="SidebarView.ShowRegisterDropTarget"/>):
    /// 登録ファイル or 登録フォルダ under the pointer; null elsewhere (a drop elsewhere on the window adds folders at the end).
    /// </summary>
    private RegisteredSectionKind? RegisterKindAt(object? originalSource) =>
        IsInFilesArea(originalSource) ? RegisteredSectionKind.Files
        : IsInRegisteredArea(originalSource) ? RegisteredSectionKind.Folders
        : null;

    /// <summary>The element under the pointer is in the 登録ファイル section of the sidebar (its header or rows): a drop there registers files.</summary>
    private bool IsInFilesArea(object? originalSource)
    {
        for (var node = originalSource as DependencyObject; node is not null; node = ParentOf(node))
        {
            if (Sidebar.IsFilesArea(node))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The element under the pointer is in the 登録フォルダ section of the sidebar (its header, or the room
    /// below the rows; the rows are folder targets and take the drop first, <see cref="FolderDropOf"/>).
    /// </summary>
    private bool IsInRegisteredArea(object? originalSource)
    {
        for (var node = originalSource as DependencyObject; node is not null; node = ParentOf(node))
        {
            if (Sidebar.IsRegisteredArea(node))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The app's own drag (cards, rows, previews; not a 登録フォルダ row, which only reorders) over the
    /// 登録フォルダ section: released there its folders are registered once the drag has ended (files are
    /// ignored and counted, as in a drop from Explorer). Over the 登録ファイル section its files are (folders ignored).
    /// </summary>
    private bool RegistersOwnDrag(DragEventArgs e) =>
        FileDragOut.Current is { IntoFolders: true } && (IsInRegisteredArea(e.OriginalSource) || IsInFilesArea(e.OriginalSource));

    /// <summary>
    /// The element under the pointer is in the address bar. Its folder names take drops
    /// (<see cref="FolderTargetAt"/>); the rest of it (separators, 「…」, the room after the crumbs,
    /// the edit box) is no registration either, or the hint would flicker while a drag crosses the crumbs.
    /// </summary>
    private bool IsInAddressBar(object? originalSource)
    {
        for (var node = originalSource as DependencyObject; node is not null; node = ParentOf(node))
        {
            if (ReferenceEquals(node, AddressBar))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The folder a drag is over and the effect a release would have, or null when it is not over a
    /// folder (then the drop is a registration outside the address bar, or nothing for the app's own drags). A 登録フォルダ
    /// row dragged for reordering never drops into a folder. Strings only: DragOver runs it often.
    /// </summary>
    private FolderDrop? FolderDropOf(DragEventArgs e)
    {
        var own = FileDragOut.Current;
        if (own is { IntoFolders: false } || FolderTargetAt(e.OriginalSource) is not { } target)
        {
            return null;
        }

        // the top or bottom edge of a 登録フォルダ row: between the rows, where the drop registers (not into the folder)
        if (target.Mark is SidebarItemViewModel { IsPcRow: false } && Sidebar.IsBetweenRegisteredRows(e))
        {
            return null;
        }

        IReadOnlyList<string>? sources = own is not null ? own.Paths : ExternalPaths(e.Data);
        if (sources is not { Count: > 0 })
        {
            return null;
        }

        // the last crumb is the shown folder: the items are there already (no import into it either);
        // the shown folder's list takes them, and duplicates what is there with Ctrl
        var keys = KeysOf(e.KeyStates);
        var allowed = FromWpf(e.AllowedEffects);
        var effect = target.Refused || _vm.IsFileOperationRunning || IsNameBusy || target.Mark is BreadcrumbItem { IsLast: true }
                || (target.OnFile is { } onFile && sources.Any(s => PathTools.PathEquals(s, onFile)))
            ? DropEffects.None
            : target.ShownFolder
                ? FileDrag.DropEffectForShownFolder(sources, target.Folder, keys, allowed)
                : FileDrag.DropEffectFor(sources, target.Folder, keys, allowed);
        bool copyInPlace = target.ShownFolder && effect == DropEffects.Copy && FileDrag.CopiesInPlace(keys);
        return new FolderDrop(target, sources, effect, copyInPlace);
    }

    /// <summary>
    /// The usable folder item the element under the pointer belongs to: a folder card or details
    /// row (not busy), a 登録フォルダ or drive row, a folder name of the address bar (its path, not
    /// checked here: the transfer does). Anywhere else in the list area (<see cref="ContentHost"/>:
    /// between and after the items, a file card or row, the column titles, the scroll bars) it is
    /// the shown folder, when the tab shows one that is on screen (<see cref="MainViewModel.PasteFolderOf"/>
    /// with no item: not the top lists, not while loading or after a failed load), with no mark.
    /// In a real folder's list that takes no drop now (loading, a failed load, an unusable folder
    /// item: busy, missing) it is a refused target, never null, so an Explorer drag there is no
    /// registration. Null for those on the top lists, headers, クイック アクセス, the crumbs'
    /// separators and everything else. While a tab loads its items do not hit test, so they are not
    /// found (the blank area is refused then).
    /// </summary>
    private FolderTarget? FolderTargetAt(object? originalSource)
    {
        var pane = PaneViewOf(originalSource as DependencyObject)?.Pane; // a drop on a pane that is not the active one is that pane's
        for (var node = originalSource as DependencyObject; node is not null; node = ParentOf(node))
        {
            switch (node)
            {
                case CardView { ViewModel: { IsFile: true } file }:
                    return ShownFolderTarget(file.Path); // Explorer: a drop on a file goes into its folder
                case DetailsRowView { ViewModel: { IsFile: true } file }:
                    return ShownFolderTarget(file.Path);
                case CardView { ViewModel: { } card }:
                    return FolderCard(card);
                case DetailsRowView { ViewModel: { } row }:
                    return FolderCard(row);
                case PaneView view when pane is not null && IsInItemsHost(view, originalSource as DependencyObject):
                    return ShownFolderTarget();
                case GridSplitter splitter when _splitOf.ContainsKey(splitter):
                    return RefusedInFolder(); // between two panes: no registration, no transfer
                case Button { DataContext: BreadcrumbItem crumb }:
                    // a folder of the address bar (not a fixed tab's list or （不明）); the last one is the shown folder (FolderDropOf)
                    return crumb.ToolTip is { } path && PathTools.IsFullyQualified(path) && !NetworkPaths.IsVirtual(path) ? new FolderTarget(path, crumb) : null;
                case FrameworkElement { DataContext: SidebarItemViewModel item }:
                    return _vm.PasteFolderOf(item.ToItemRef()) is { } folder ? new FolderTarget(folder, item) : null;
            }
        }

        return null;

        FolderTarget? FolderCard(CardViewModel card) =>
            !card.IsBusy && _vm.PasteFolderOf(card.ToItemRef()) is { } folder ? new FolderTarget(folder, card) : RefusedInFolder();

        // no highlight: the whole list is the target, and a card's mark would say "into this folder"
        FolderTarget? ShownFolderTarget(string? onFile = null) =>
            HasTabIn(pane) && _vm.PasteFolderOf(null, pane) is { } shown ? new FolderTarget(shown, null, ShownFolder: true, onFile) : RefusedInFolder();

        // a real folder's list that takes no drop now refuses it; only the top lists (最近の履歴 /
        // よく使う項目 / PC) and the placeholder keep the old null (a registration for Explorer drags)
        FolderTarget? RefusedInFolder() =>
            HasTabIn(pane) && (pane ?? _vm.ActivePane).FolderTargetPath is { } real ? new FolderTarget(real, null, Refused: true) : null;

        // the pane of the drop shows a tab (not an empty pane, not the placeholder); the active one off the panes
        bool HasTabIn(PaneViewModel? target) => !(target ?? _vm.ActivePane).IsPlaceholder;
    }

    /// <summary>The paths of another app's file drop (null when it carries none or cannot be read).</summary>
    private string[]? ExternalPaths(IDataObject data)
    {
        if (_externalDrop is { } known && ReferenceEquals(known.Data, data))
        {
            return known.Paths;
        }

        string[]? paths;
        try
        {
            paths = data.GetDataPresent(DataFormats.FileDrop) ? data.GetData(DataFormats.FileDrop) as string[] : null;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            paths = null;
        }

        _externalDrop = (data, paths);
        return paths;
    }

    /// <summary>Highlights the folder a release would drop into (IsMouseOver does not follow a drag).</summary>
    private void SetDropMark(object? mark)
    {
        if (ReferenceEquals(mark, _dropMark))
        {
            return;
        }

        Mark(_dropMark, false);
        _dropMark = mark;
        Mark(mark, true);

        static void Mark(object? target, bool on)
        {
            switch (target)
            {
                case CardViewModel card:
                    card.IsDropTarget = on;
                    break;
                case SidebarItemViewModel item:
                    item.IsDropTarget = on;
                    break;
                case BreadcrumbItem crumb:
                    crumb.IsDropTarget = on;
                    break;
            }
        }
    }

    /// <summary>Shows what a release does at the top of the sidebar (null hides it; never while the sidebar is hidden).</summary>
    private void ShowDropHint(string? text)
    {
        if (text is null || _vm.IsSidebarCollapsed)
        {
            DropHint.Visibility = Visibility.Collapsed;
            return;
        }

        DropHintText.Text = text;
        DropHint.Visibility = Visibility.Visible;
    }

    private void HideDropHint()
    {
        ShowDropHint(null);
        Sidebar.HideRegisterDropTargets();
    }

    private static DropKeys KeysOf(DragDropKeyStates keys)
    {
        var result = DropKeys.None;
        if ((keys & DragDropKeyStates.ShiftKey) != 0)
        {
            result |= DropKeys.Shift;
        }

        if ((keys & DragDropKeyStates.ControlKey) != 0)
        {
            result |= DropKeys.Control;
        }

        if ((keys & DragDropKeyStates.AltKey) != 0)
        {
            result |= DropKeys.Alt;
        }

        if ((keys & DragDropKeyStates.RightMouseButton) != 0)
        {
            result |= DropKeys.RightButton;
        }

        return result;
    }

    private static DragDropEffects ToWpf(DropEffects effects) => (DragDropEffects)(int)effects;

    private static DropEffects FromWpf(DragDropEffects effects) =>
        (DropEffects)(int)(effects & (DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link));

    // ---- ICardHost ----------------------------------------------------------------------------

    /// <summary>
    /// The view that shows the items of the tab right now, by the view mode: the card grid or the
    /// details list. Scroll position and reorder drag go through it. The other one is hidden and
    /// has no items (MainWindow.xaml), so its scroll position is never read or set.
    /// </summary>
    private IItemsView ActiveList => ActivePaneView.ActiveList;

    /// <summary>
    /// A folder card opens its overlay; a file card whose kind the app previews itself (Office, text, PDF, zip:
    /// <see cref="CardAnchor.ForCard"/>) is an anchor like a file row of the details list, and resting on it
    /// shows its preview beside the card. Pictures and the rest show what they are on the card already.
    /// </summary>
    public void CardMouseEnter(CardView card)
    {
        if (card.ViewModel is { } vm && CardAnchor.ForCard(vm, _vm.Services.Icons) is { } anchor)
        {
            _cascade.AnchorMouseEnter(card, card, anchor);
            return;
        }

        _cascade.CardMouseEnter(card);
        if (card.ViewModel is { NeedsLinkRead: true } link)
        {
            _ = EnterWhenLinkReadAsync(link, card, () => _cascade.CardMouseEnter(card));
        }
    }

    /// <summary>
    /// A shortcut whose target is not read yet was entered: once it turns out to lead to a folder,
    /// the enter is played again while the pointer is still on the same item, so its list opens as a
    /// folder's does (a details row is never realized; a card may be entered before its realize read it).
    /// </summary>
    private static async Task EnterWhenLinkReadAsync(CardViewModel vm, FrameworkElement element, Action enter)
    {
        if (await vm.EnsureLinkAsync() && element.IsMouseOver && ReferenceEquals(element.DataContext, vm))
        {
            enter();
        }
    }

    public void CardMouseLeave(CardView card)
    {
        _cascade.CardMouseLeave(card);
        _cascade.AnchorMouseLeave(card); // a file card's preview (CardMouseEnter); nothing when it was not the anchor
    }

    /// <summary>
    /// A row of the details list: the name cell (icon + name + 📌) is both what the pointer rests on
    /// and what the list is placed beside (right after the name), so resting on the blank after the
    /// name or on the other columns opens nothing. A folder opens its list, a previewable file its preview; on any other row nothing is
    /// armed and a list that is open closes as on leaving its row.
    /// </summary>
    public void RowMouseEnter(FrameworkElement nameColumn, CardViewModel vm)
    {
        if (CardAnchor.For(vm, _vm.Services.Icons) is { } anchor)
        {
            _cascade.AnchorMouseEnter(nameColumn, nameColumn, anchor);
        }
        else if (vm.NeedsLinkRead)
        {
            _ = EnterWhenLinkReadAsync(vm, nameColumn, () => RowMouseEnter(nameColumn, vm));
        }
    }

    /// <summary>The pointer moved on a name column without a button held: arms the row again after everything was closed under it.</summary>
    public void RowMouseMove(FrameworkElement nameColumn, CardViewModel vm)
    {
        if (CardAnchor.For(vm, _vm.Services.Icons) is { } anchor)
        {
            _cascade.AnchorMouseMove(nameColumn, nameColumn, anchor, Mouse.GetPosition(this));
        }
    }

    public void RowMouseLeave(FrameworkElement nameColumn) => _cascade.AnchorMouseLeave(nameColumn);

    /// <summary>
    /// A click with Ctrl and / or Shift selects (Ctrl flips the item, Shift takes the range, both add
    /// the range); a plain click clears the selection and opens the item. With the setting
    /// ダブルクリックで開く a plain click selects the item alone and a double click opens it (the
    /// item stays selected, as in Explorer, and a program runs without 実行形式の確認). Then a plain
    /// click on the name of the item selected alone, slower than a double click, opens its edit box
    /// once the double-click time passes without another press (<see cref="SlowClickRename"/>).
    /// </summary>
    public void ItemClick(CardViewModel vm, FrameworkElement element, ModifierKeys modifiers, bool doubleClick, ItemPress press)
    {
        _cascade.CloseAll();

        // Decided before the click selects: by the selection as it was when the press came.
        bool plain = (modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0 && _vm.OpensOnDoubleClick;
        bool renames = _vm.HasTab && _slowRename.Click(
            _vm.ActivePane,
            vm.Path,
            press,
            plain,
            doubleClick,
            soleSelection: _vm.IsSoleSelection(vm),
            canRename: MainViewModel.CanRename(vm.ToItemRef()),
            ItemPointerTracker.DoubleClickTime);
        if (_vm.ClickSelect(vm, modifiers))
        {
            return;
        }

        if (_vm.OpensOnDoubleClick)
        {
            if (doubleClick)
            {
                _ = _vm.ActivateCardAsync(vm, askBeforeProgram: false); // a double click is deliberate: no 実行形式の確認
            }
            else
            {
                _vm.SelectOnly(vm);
                if (renames)
                {
                    RestartSlowRename();
                }
            }

            return;
        }

        _vm.ClearSelection();
        _ = _vm.ActivateCardAsync(vm);
    }

    public bool OpensOnDoubleClick => _vm.OpensOnDoubleClick;

    public bool CascadeOnNameColumn => _vm.CascadeOnNameColumn;

    // ---- the name's edit box (F2, 名前の変更, 新しいフォルダー) -------------------------------------

    /// <summary>The slow second click on a name armed the rename: the edit box waits the double-click time (a press meanwhile is a double click).</summary>
    private void RestartSlowRename()
    {
        if (_slowRenameTimer is null)
        {
            _slowRenameTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(ItemPointerTracker.DoubleClickTime),
            };
            _slowRenameTimer.Tick += (_, _) => OnSlowRenameDue();
        }

        _slowRenameTimer.Stop();
        _slowRenameTimer.Start();
    }

    /// <summary>
    /// Drops an armed slow-click rename (a press, a key, the wheel, a scroll); <paramref name="forget"/>:
    /// also the item selected alone, so the next click selects anew (another pane, the window deactivated).
    /// Never from NoteInput: a real move of the pointer runs it, and moving does not cancel (as in Explorer).
    /// </summary>
    private void CancelSlowRename(bool forget = false)
    {
        _slowRenameTimer?.Stop();
        if (forget)
        {
            _slowRename.Forget();
        }
        else
        {
            _slowRename.Cancel();
        }
    }

    /// <summary>Follows the selection of the active pane: an item selected alone by any means (keys, a marquee, Ctrl + click) is the selected item of the slow second click.</summary>
    private void WatchSelection(PaneViewModel pane)
    {
        if (_selectionWatched is { } old)
        {
            old.Selection.Changed -= OnWatchedSelectionChanged;
        }

        _selectionWatched = pane;
        pane.Selection.Changed += OnWatchedSelectionChanged;
    }

    private void OnWatchedSelectionChanged()
    {
        if (_selectionWatched is { } pane)
        {
            var selection = pane.Selection;
            _slowRename.NoteSelected(pane, selection.Count == 1 ? selection.Snapshot().Keys.First() : null);
        }
    }

    /// <summary>
    /// No press came within the double-click time after the slow second click: the edit box opens,
    /// if nothing changed meanwhile (the item is still shown and selected alone, nothing else is being
    /// edited or held). Says nothing when it cannot.
    /// </summary>
    private void OnSlowRenameDue()
    {
        _slowRenameTimer?.Stop();
        if (_slowRename.Take() is not { } path
            || !IsActive || IsNameBusy || IsAddressEditing || IsSearchEditing
            || IsMenuTakingKeys() || _cascade.IsPreviewHeld || ActiveList.IsMarqueeRunning
            || Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed
            || _vm.ShownCard(path) is not { } card || !_vm.IsSoleSelection(card))
        {
            return;
        }

        BeginRename(card, quiet: true);
    }

    /// <summary>
    /// Opens the edit box over <paramref name="card"/>'s name (scrolled into view first), with
    /// <paramref name="text"/> or its name. Nothing opens for a card that cannot be renamed now
    /// (said on the message line) or that the shown view does not have. With a <paramref name="batch"/>
    /// of several paths (F2 on a selection) the committed name renames all of them. <paramref name="quiet"/>:
    /// nothing is said when the box cannot open (the slow second click on a name).
    /// </summary>
    private void BeginRename(CardViewModel card, string? text = null, string? typeAhead = null, IReadOnlyList<string>? batch = null, bool quiet = false)
    {
        // The card shown now for the same item: a card held since a menu opened, or from before a
        // reload, has been replaced by an equal one.
        card = _vm.ShownCard(card.Path) ?? card;
        if (_rename.IsOpen || !_vm.CanStartRename(card, say: !quiet))
        {
            return;
        }

        _cascade.CloseAll();

        // The scroll happens inside this call (Scrolled closes what hangs on the items): the box comes after it.
        if (ActiveList.BringItemIntoView(card) is not { } view)
        {
            return;
        }

        if (_rename.Begin(view, card, text ?? card.Name, typeAhead))
        {
            _renameBatch = batch is { Count: > 1 } ? batch : null;
            _cascade.SetEditing(true);
            if (_renameBatch is { } many)
            {
                _vm.Message.Info($"選択した {many.Count} 個の項目の名前を「名前 (1)」「名前 (2)」…に変更します。");
            }
        }
    }

    /// <summary>
    /// The edit box closed with a commit: renames, and opens the box again when the name has to
    /// change (taken, extension declined) and the item is still shown (if not, the message of the
    /// rename stays and the typed name is dropped). A <paramref name="batch"/> is renamed together
    /// and never opens the box again.
    /// </summary>
    private async Task CommitRenameAsync(CardViewModel card, string text, IReadOnlyList<string>? batch = null)
    {
        try
        {
            if (batch is { Count: > 1 })
            {
                await _vm.RenameManyAsync(card, text, batch);
            }
            else if (await _vm.RenameAsync(card, text) && _vm.ShownCard(card.Path) is not null)
            {
                BeginRename(card, text);
            }
        }
        finally
        {
            _committingRename = false;
            RunPendingActivation();
        }
    }

    /// <summary>Ctrl+Shift+N and 新しいフォルダー: creates the folder, then opens its edit box with what was typed meanwhile.</summary>
    private Task CreateFolderAndRenameAsync() => CreateAndRenameAsync(_vm.CreateFolderAsync);

    /// <summary>Ctrl + S: saves the clipboard image into the folder shown (as 「クリップボードの画像を保存」 of the blank area).</summary>
    private Task SaveClipboardImageFromKeysAsync()
    {
        string? folder = _vm.PasteFolderOf(null); // taken now: the save is for the folder of the key press
        return CreateAndRenameAsync(() => _vm.SaveClipboardImageAsync(folder));
    }

    /// <summary>
    /// Makes an item (a new folder, a saved clipboard image) with <paramref name="create"/>, which
    /// returns its selected card or null, then opens its edit box with what was typed meanwhile
    /// (the name without its extension selected, <see cref="ItemNames.EditSelection"/>).
    /// </summary>
    private async Task CreateAndRenameAsync(Func<Task<CardViewModel?>> create)
    {
        if (_creatingItem)
        {
            return;
        }

        _cascade.CloseAll();
        _vm.LeaveDuplicates(); // the new item and its edit box are in the folder's own list

        // The keys typed meanwhile must reach no control: a toolbar button keeps the focus after a
        // click (Space would press it, arrows would switch the view) and would eat the text input.
        RenameEditor.FocusWindowItself(this);
        _creatingItem = true;
        _typeAhead.Clear();
        try
        {
            if (await create() is not { } card)
            {
                return;
            }

            // The reload puts the scroll position back at Loaded priority: bring the item into view after that.
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            string typed = _typeAhead.ToString();
            _creatingItem = false;
            BeginRename(card, typeAhead: typed);
        }
        finally
        {
            _creatingItem = false;
            _typeAhead.Clear();
            RunPendingActivation();
        }
    }

    /// <summary>
    /// While Ctrl+Shift+N makes its folder (or Ctrl + S saves its image), typed text waits for the
    /// item's edit box. Otherwise text typed on the list jumps to a name or opens the search box
    /// (<see cref="HandleTypedName"/>).
    /// </summary>
    private void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_creatingItem && !_rename.IsOpen)
        {
            _typeAhead.Append(e.Text);
            e.Handled = true;
            return;
        }

        if (HandleTypedName(e.Text))
        {
            e.Handled = true;
        }
    }

    /// <summary>The text of the jump to a typed name, joined while each piece comes within <see cref="TypeAhead.BurstMs"/> of the last.</summary>
    private readonly System.Text.StringBuilder _typedName = new();
    private long _typedNameAt;

    /// <summary>A typed name is still being joined: a Space now is part of it, not the selection key.</summary>
    private bool IsTypingName => _typedName.Length > 0 && Environment.TickCount64 - _typedNameAt <= TypeAhead.BurstMs;

    /// <summary>
    /// Text typed on the list, as <see cref="TypeAhead.Decide"/> says: the first letter (and the same
    /// letter again) moves the cursor to the next item whose name starts with it, as in Explorer, and
    /// selects it alone; a different letter within a second, or committed Japanese, opens the search
    /// box with all the text typed (<see cref="BeginSearchWith"/>). Not in a text box or a list with
    /// its own search, not while a name is edited, a marquee runs, a menu has the keys or a preview is held (F3), nor for
    /// Ctrl / Alt chords. Only committed text reaches TextInput (an IME's composition raises
    /// TextInputUpdate, and its keys arrive as ImeProcessed), so a converted word comes as a whole.
    /// Returns true when the text was used.
    /// </summary>
    private bool HandleTypedName(string text)
    {
        if (!_vm.HasTab || IsNameBusy || ActiveList.IsMarqueeRunning || IsMenuTakingKeys() || _cascade.IsPreviewHeld
            || Keyboard.FocusedElement is TextBoxBase or Selector
            || (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0)
        {
            return false;
        }

        long now = Environment.TickCount64;
        var step = TypeAhead.Decide(_typedName.ToString(), text, now - _typedNameAt);
        switch (step.Action)
        {
            case TypeAheadAction.Jump:
                _typedName.Clear().Append(step.Text);
                _typedNameAt = now;
                _cascade.CloseAll(); // as the arrows: the cursor leaves the item a list may hang on
                _cascade.NoteKeyMove();
                if (_vm.MoveCursorToName(step.Text) is { } card)
                {
                    ActiveList.BringItemIntoView(card);
                }

                return true;
            case TypeAheadAction.Search:
                // No burst lives on behind the box: once it closes, a Space selects again.
                _typedName.Clear();
                BeginSearchWith(step.Text);
                return true;
            default:
                return false;
        }
    }

    /// <summary>A name is edited, or an item made for its edit box, or a committed name handled: an activation's reload waits.</summary>
    private bool IsNameBusy => _rename.IsOpen || _creatingItem || _committingRename;

    bool IMainView.IsNameBusy => IsNameBusy;

    /// <summary>The activation's checks held back while a name was edited (<see cref="_activationPending"/>) run now, if nothing is edited any more.</summary>
    private void RunPendingActivation()
    {
        if (_activationPending && !IsNameBusy)
        {
            _activationPending = false;
            _ = _vm.OnActivatedAsync();
        }
    }

    /// <summary>
    /// The menu of an item that is part of a selection of several applies to the whole selection;
    /// a right click outside the selection clears it and shows the item's own menu.
    /// </summary>
    public void ItemContextMenu(CardViewModel vm, FrameworkElement element) => ShowItemMenu(vm, element, keyPoint: null);

    /// <summary>
    /// <see cref="ItemContextMenu"/>; with <paramref name="keyPoint"/> (Shift+F10, the Apps key) the
    /// menu opens at that point of <paramref name="element"/> rather than at the pointer.
    /// </summary>
    private void ShowItemMenu(CardViewModel vm, FrameworkElement element, Point? keyPoint)
    {
        var item = vm.ToItemRef();
        var targets = _vm.SelectionTargets(item);
        if (targets.Count == 1 && !_vm.ActivePane.Selection.Contains(vm.Path))
        {
            _vm.ClearSelection();
        }

        _menus.Show(item, element, targets, keyPoint);
    }

    /// <summary>
    /// Shift+F10 / the Apps key: the menu a right click on the selection shows, at the bottom-left
    /// corner of the cursor's item (or of the first selected one when the cursor is not on the
    /// selection), scrolled into view first; nothing selected: the menu of the blank area (the
    /// folder shown) at the list's top-left corner. Whether it is the app's menu or Explorer's
    /// follows the setting, as for the mouse (the same <see cref="ContextMenuFactory"/> calls).
    /// </summary>
    private void ShowMenuFromKeys()
    {
        _cascade.CloseAll(); // the menu is the list's, not the row a list's keys highlight
        var tab = _vm.ActivePane;
        var selected = tab.SelectedCards();
        if (selected.Count > 0)
        {
            var card = _vm.CursorCard() is { } cursor && tab.Selection.Contains(cursor.Path) ? cursor : selected[0];
            if (ActiveList.BringItemIntoView(card) is { } element)
            {
                ShowItemMenu(card, element, new Point(0, element.ActualHeight));
            }
            else
            {
                ShowItemMenu(card, ActivePaneView.ItemsHost, new Point(0, 0)); // not laid out yet: still the selection's menu
            }

            return;
        }

        _menus.ShowBlank(ActivePaneView.ItemsHost, new Point(0, 0));
    }

    public void ItemRemove(CardViewModel vm) => _vm.RemoveCard(vm);

    public void ItemUnpin(CardViewModel vm)
    {
        if (!vm.IsDisabled && _vm.IsPinned(vm.Path))
        {
            _cascade.CloseAll(); // the card may move to its sorted place
            _vm.TogglePin(vm.ToItemRef());
        }
    }

    public void ItemShowInExplorer(CardViewModel vm)
    {
        if (!vm.IsDisabled)
        {
            _cascade.CloseAll();
            _ = _vm.ShowInExplorerAsync(vm.ToItemRef());
        }
    }

    // ---- sidebar rows (登録フォルダ, drives) ---------------------------------------------------

    private void OnSidebarClicked(SidebarItemViewModel item)
    {
        _cascade.CloseAll();
        _ = item.IsPcRow ? _vm.OpenDriveAsync(item) : _vm.OpenRegisteredAsync(item);
    }

    /// <summary>Right click on the PC header: 「エクスプローラーで開く」 (This PC). The cascade of a row is closed first (the menu is not about it).</summary>
    private void OnPcHeaderContextMenu(FrameworkElement header)
    {
        _cascade.CloseAll();
        _menus.ShowPcSection(header);
    }

    private void OnSidebarExplorer(SidebarItemViewModel item)
    {
        // A drive that is not connected is still handed to Explorer, which offers to reconnect it (as in its menu).
        if (!item.IsDisabled || item.IsPcRow)
        {
            _cascade.CloseAll();
            _ = _vm.ShowInExplorerAsync(item.ToItemRef());
        }
    }

    /// <summary>
    /// A 登録フォルダ row is dragged (a drive row never is): released among the 登録フォルダ rows it
    /// moves the row (a section header, a quick row or a drive row refuses it), released over
    /// another app that app gets the folder (a missing folder can only be moved).
    /// </summary>
    private void OnSidebarDrag(SidebarItemViewModel item)
    {
        if (item.IsPcRow)
        {
            return;
        }

        DataObject? data = item.IsDisabled ? null : FileDragOut.CreateData([item.Path], reorder: false);
        if (data is null)
        {
            data = new DataObject();
            data.SetData(FileDrag.SourceFormat, FileDrag.SourceFormat);
        }

        data.SetData(FileDrag.SidebarReorderFormat, FileDrag.SidebarReorderFormat);

        // Only reorders inside the app (never dropped into a folder), and never offers Move.
        var drag = new OutgoingDrag(data, item.IsDisabled ? [] : [item.Path], moveAllowed: false, intoFolders: false);
        int? index;
        _cascade.BeginDrag();
        try
        {
            index = Sidebar.RunReorderDrag(item, source => FileDragOut.Run(source, drag, "sidebar row"));
        }
        finally
        {
            _cascade.EndDrag();
            SetDropMark(null);
            HideDropHint();
        }

        if (index is { } i)
        {
            _vm.MoveRegistered(item, i);
        }
    }

    public bool CanDragItem(CardViewModel vm) => !vm.IsDisabled && !vm.IsBusy && FileDragOut.CanDrag(vm.Path);

    /// <summary>
    /// A drag of an item that is part of the selection carries the whole selection (in display
    /// order), else the item alone. Where the list can be ordered (a fixed tab's top level, a folder
    /// tab's folder: <see cref="MainViewModel.CanReorder"/>) a drag of one card also carries the
    /// reorder format: released over the list it moves the card; in a folder tab, released over the
    /// middle of a folder item or with a modifier key held, it goes to the folder drop below instead
    /// (<see cref="ReorderDragController"/>). Released over a folder of the app
    /// (a folder card or row, a 登録フォルダ or drive row) the items are moved or copied into it once
    /// the drag has ended (<see cref="MainViewModel.FinishDrag"/>); released over another app, that
    /// app gets the files. Move is offered only when every item can be cut (items of a folder).
    /// </summary>
    public void ItemDrag(CardViewModel vm)
    {
        if (!CanDragItem(vm))
        {
            return;
        }

        var targets = _vm.SelectionTargets(vm.ToItemRef());
        var usable = targets
            .Where(t => !t.IsDisabled && t.Card is not ({ IsDisabled: true } or { IsBusy: true }) && FileDragOut.CanDrag(t.Path))
            .ToList();
        var paths = usable.Select(t => t.Path).ToList();
        bool reorder = targets.Count == 1 && _vm.CanReorder(vm);
        bool move = usable.Count > 0 && !_vm.IsFileOperationRunning && usable.All(MainViewModel.CanCut);
        if (FileDragOut.CreateData(paths, reorder) is not { } data)
        {
            return;
        }

        var drag = new OutgoingDrag(data, paths, move, intoFolders: true);

        var list = ActiveList; // the view the drag started in, also once it has ended
        int? index = null;
        _cascade.BeginDrag();
        try
        {
            if (reorder)
            {
                // a folder tab: the folder items the window's folder drop takes (FolderTargetAt's
                // test), never while a file operation or a rename runs (FolderDropOf refuses then)
                Func<CardViewModel, bool>? intoFolders = _vm.ActivePane.IsFolderTab
                    ? c => !c.IsBusy && !_vm.IsFileOperationRunning && !IsNameBusy && _vm.PasteFolderOf(c.ToItemRef()) is not null
                    : null;
                index = list.RunReorderDrag(
                    vm,
                    source => FileDragOut.Run(source, drag, "top card"),
                    intoFolders,
                    () =>
                    {
                        SetDropMark(null);
                        HideDropHint();
                    });
            }
            else
            {
                FileDragOut.Run(this, drag, targets.Count > 1 ? "selection" : "card"); // the window outlives any item container
            }
        }
        finally
        {
            _cascade.EndDrag();
            SetDropMark(null);
            HideDropHint();
        }

        // A drop on the list itself reorders; the grid handles it, so the window records no folder drop.
        if (index is { } i)
        {
            double offset = list.VerticalOffset;
            _vm.MoveCard(vm, i);
            list.ScrollTo(offset); // the list rebuilds its rows: stay where the item was dropped
        }

        _vm.FinishDrag(drag, reordered: index is not null); // a reorder drop: nothing went to another app
    }

    // ---- drives of the PC section --------------------------------------------------------------

    /// <summary>How often, at most, an activation of the window reads the drives again.</summary>
    private const long DrivesActivationIntervalMs = 5000;

    /// <summary>
    /// A volume came or went (USB drive, card, disc): the list is read again and every drive is
    /// asked again (a card reader keeps its letter while the card changes). The clipboard changed:
    /// a pending cut of this app ends when the clipboard holds something else.
    /// </summary>
    private void WatchWindowMessages()
    {
        _hook = new MainWindowHook(this);
        _hook.DrivesChanged += () => _ = _vm.DriveList.RefreshAsync(recheck: true);
        _hook.ClipboardChanged += _vm.OnClipboardChanged;
        _hook.DisplayChanged += OnDisplayChanged;
        _hook.Activated += OnHookActivated;
    }

    /// <summary>
    /// Windows sends no message when a network drive is mapped, unmapped or reconnected: coming back
    /// to the window is when the list is brought up to date, at most once in 5 s. Only new drives
    /// and drives that were not usable are asked again (F5 asks all of them).
    /// </summary>
    private void OnActivatedReadDrives()
    {
        long now = Environment.TickCount64;
        if (now - _drivesReadAt < DrivesActivationIntervalMs)
        {
            return;
        }

        _drivesReadAt = now;
        _ = _vm.DriveList.RefreshAsync(recheck: false);
    }

    // ---- display changes (a monitor plugged in or out, Win + P, resolution, work area) ------------

    /// <summary>How long after a display change an activation also puts the window on top of the z-order.</summary>
    private const long RaiseAfterDisplayChangeMs = 120_000;

    /// <summary>When the last display change was reported (null: none yet).</summary>
    private long? _displayChangedAt;

    /// <summary>The activation after a display change was logged (once per change).</summary>
    private bool _raiseLogged;

    /// <summary>
    /// The monitors changed while the app runs (HDMI unplugged or moved to another monitor, a
    /// projection mode, a resolution, the taskbar). The cause of "the window no longer comes to
    /// the front" afterwards is not known: one display: line records what is needed to tell, then
    /// the cascade (topmost popups placed for the old layout) is closed, windows whose title bar is
    /// on no monitor are brought back, and WPF is made to build its render target again.
    /// </summary>
    private void OnDisplayChanged()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        _displayChangedAt = Environment.TickCount64;
        _raiseLogged = false;
        AppLog.Info($"display: changed; state {WindowState}, active {IsActive}, enabled {IsEnabled}, render tier {System.Windows.Media.RenderCapability.Tier >> 16}, "
            + $"{_cascade.DiagnosticState}; main {ShellInterop.DescribeWindow(hwnd, DpiScaleOf(this))}");
        foreach (Window owned in OwnedWindows)
        {
            var ownedHwnd = new WindowInteropHelper(owned).Handle;
            if (ownedHwnd != IntPtr.Zero)
            {
                AppLog.Info($"display: owned {owned.GetType().Name}, state {owned.WindowState}, visible {owned.IsVisible}; {ShellInterop.DescribeWindow(ownedHwnd, DpiScaleOf(owned))}");
            }
        }

        _cascade.CloseAll(); // skipped while Explorer's menu or a drag is on (they close it when they end)
        EnsureOnScreen(this, hwnd, new Point(0, 0)); // the primary monitor holds (0, 0)
        var main = ShellInterop.GetWindowRect(hwnd);
        var ownerCenter = main is { } m ? new Point(m.Left + (m.Width / 2), m.Top + (m.Height / 2)) : new Point(0, 0);
        foreach (Window owned in OwnedWindows)
        {
            var ownedHwnd = new WindowInteropHelper(owned).Handle;
            if (ownedHwnd != IntPtr.Zero && owned.IsVisible)
            {
                EnsureOnScreen(owned, ownedHwnd, ownerCenter);
            }
        }

        RefreshRendering(hwnd);
    }

    private static double DpiScaleOf(System.Windows.Media.Visual visual) => Math.Max(1.0, System.Windows.Media.VisualTreeHelper.GetDpi(visual).DpiScaleX);

    /// <summary>
    /// A normal window whose title bar strip is on no monitor (RestorePlacement's rule) is centred
    /// in the work area of the monitor nearest to <paramref name="target"/>. Everything in physical
    /// pixels: Left / Top are DIPs of the window's own monitor and SystemParameters.WorkArea those of
    /// the primary one, which differ under per-monitor DPI. Maximized and minimized windows are left
    /// to Windows (moving them would spoil RestoreBounds).
    /// </summary>
    private static void EnsureOnScreen(Window window, IntPtr hwnd, Point target)
    {
        if (window.WindowState != WindowState.Normal || ShellInterop.GetWindowRect(hwnd) is not { } rect)
        {
            return;
        }

        double scale = DpiScaleOf(window);
        if (ShellInterop.IsTitleStripOnAnyMonitor(rect.Left, rect.Top, rect.Width, scale))
        {
            return;
        }

        var area = ShellInterop.GetMonitorArea(target);
        var work = area.Work;

        // Moving to a monitor of another DPI makes Windows scale the window (WM_DPICHANGED): centre the size it will have.
        double ratio = area.Scale / scale;
        double width = Math.Min(rect.Width * ratio, work.Width);
        double height = Math.Min(rect.Height * ratio, work.Height);
        int x = (int)Math.Round(work.Left + ((work.Width - width) / 2));
        int y = (int)Math.Round(work.Top + ((work.Height - height) / 2));
        ShellInterop.MoveWindow(hwnd, x, y);
        AppLog.Info($"display: {window.GetType().Name} was on no monitor ({rect.Left},{rect.Top}); moved to {x},{y}");
    }

    /// <summary>
    /// Makes WPF build the window's render target again: after the output moved to another
    /// adapter it may stop presenting. One frame is drawn in software. Nothing when the process
    /// draws in software anyway.
    /// </summary>
    private void RefreshRendering(IntPtr hwnd)
    {
        if (System.Windows.Media.RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly
            || HwndSource.FromHwnd(hwnd) is not { IsDisposed: false, CompositionTarget: { } target }
            || target.RenderMode == RenderMode.SoftwareOnly)
        {
            return;
        }

        target.RenderMode = RenderMode.SoftwareOnly;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (HwndSource.FromHwnd(hwnd) is { IsDisposed: false, CompositionTarget: { } again })
            {
                again.RenderMode = RenderMode.Default;
            }

            InvalidateVisual();
        });
    }

    /// <summary>
    /// Within 2 minutes of a display change, an activation also puts the window on top of the
    /// z-order (with its dialogs), in case Windows activated it without raising it. Only when it
    /// really is the foreground window: nothing here takes the foreground from another program.
    /// </summary>
    private void OnHookActivated()
    {
        if (_activatedFromHeldPreview)
        {
            _activatedFromHeldPreview = false; // this activation came from the held preview (Activated above): the window is in front already
            return;
        }

        if (_displayChangedAt is not { } changedAt || Environment.TickCount64 - changedAt > RaiseAfterDisplayChangeMs)
        {
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || ShellInterop.GetForegroundWindow() != hwnd)
        {
            return;
        }

        if (!_raiseLogged)
        {
            _raiseLogged = true;
            AppLog.Info($"display: activated after a change; raised to the top; {ShellInterop.DescribeWindow(hwnd, DpiScaleOf(this))}");
        }

        ShellInterop.RaiseToTop(hwnd);
    }

    // ---- the search box (Ctrl+F) ------------------------------------------------------------------

    /// <summary>The search box is open (typing).</summary>
    private bool IsSearchEditing => SearchBox.Visibility == Visibility.Visible;

    /// <summary>The tab the box searches: when it moves or another tab is shown, the box closes.</summary>
    private PaneViewModel? _searchTab;

    /// <summary>The box is being closed (its lost focus must not close it a second time).</summary>
    private bool _searchEnding;

    /// <summary>
    /// What is typed reaches the list after a short pause: a folder of thousands of items is not
    /// filtered again on every key.
    /// </summary>
    private DispatcherTimer? _searchDelay;

    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>Opens the search box over the chip with the shown tab's search, all of it selected.</summary>
    private void BeginSearch()
    {
        if (!_vm.HasTab || _rename.IsOpen || ActiveList.IsMarqueeRunning)
        {
            return;
        }

        EndAddressEdit();
        _cascade.SetEditing(true); // no hover opens a list over the items, and Esc reaches the box
        if (!IsSearchEditing)
        {
            _searchTab = _vm.ActivePane;
            _searchTab.PropertyChanged += OnSearchTabChanged;
            _vm.PropertyChanged += OnSearchMainChanged;
            SearchEdit.Text = _searchTab.SearchText;
            SearchBox.Visibility = Visibility.Visible;
        }

        SearchEdit.Focus();
        SearchEdit.SelectAll();
    }

    /// <summary>
    /// Opens the search box with <paramref name="text"/> in place of the tab's search, the caret at
    /// its end (text typed on the list: <see cref="HandleTypedName"/>). The focus moves at once, so
    /// the next keys already go to the box; the list is filtered after the usual pause.
    /// </summary>
    private void BeginSearchWith(string text)
    {
        BeginSearch();
        if (!IsSearchEditing || !SearchEdit.IsKeyboardFocusWithin)
        {
            return; // refused (the caller's guards make this practically unreachable)
        }

        SearchEdit.Text = text;
        SearchEdit.CaretIndex = text.Length;
    }

    /// <summary>Closes the box; what was typed stays the tab's search (the chip shows it).</summary>
    private void EndSearch()
    {
        if (!IsSearchEditing || _searchEnding)
        {
            return;
        }

        _searchEnding = true;
        try
        {
            ApplySearchNow();
            if (_searchTab is not null)
            {
                _searchTab.PropertyChanged -= OnSearchTabChanged;
                _searchTab = null;
            }

            _vm.PropertyChanged -= OnSearchMainChanged;
            if (SearchEdit.IsKeyboardFocusWithin && IsActive)
            {
                RenameEditor.FocusWindowItself(this); // the keys act on the list again
            }

            SearchBox.Visibility = Visibility.Collapsed; // out of the layout: no layout news for the IME (see MainWindow.xaml)
            _cascade.SetEditing(_rename.IsOpen || IsAddressEditing);
        }
        finally
        {
            _searchEnding = false;
        }
    }

    /// <summary>Hands what is typed to the tab at once (a pending pause is dropped).</summary>
    private void ApplySearchNow()
    {
        _searchDelay?.Stop();
        if (_searchTab is { } tab && tab.SearchText != SearchEdit.Text)
        {
            tab.SearchText = SearchEdit.Text;
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsSearchEditing || _searchTab is null)
        {
            return;
        }

        if (_searchDelay is null)
        {
            _searchDelay = new DispatcherTimer(DispatcherPriority.Input, Dispatcher) { Interval = SearchDelay };
            _searchDelay.Tick += (_, _) => ApplySearchNow();
        }

        _searchDelay.Stop();
        _searchDelay.Start();
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
            case Key.Down:
                e.Handled = true; // the matches are shown: the keys go to the list
                var tab = _searchTab;
                EndSearch();
                if (e.Key == Key.Enter)
                {
                    tab?.UpdateContentSearch(now: true); // the contents are searched without the pause
                }

                break;
            case Key.Escape:
                e.Handled = true; // like Explorer: the search goes away, the whole list is back
                SearchEdit.Text = string.Empty;
                EndSearch();
                break;
        }
    }

    private void OnSearchLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Focus inside the box (its own menu) keeps it open.
        if (!SearchEdit.IsKeyboardFocusWithin)
        {
            EndSearch();
        }
    }

    /// <summary>The searched tab moved (another folder: its search is cleared) or changed its search otherwise.</summary>
    private void OnSearchTabChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PaneViewModel.Location))
        {
            EndSearch();
        }
    }

    private void OnSearchMainChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActivePane))
        {
            EndSearch();
        }
    }

    private void OnDuplicateClearClick(object sender, RoutedEventArgs e)
    {
        if (_vm.HasTab)
        {
            _vm.ActivePane.EndDuplicates();
        }
    }

    private void OnSearchChipClick(object sender, MouseButtonEventArgs e)
    {
        if (!e.Handled && e.ChangedButton == MouseButton.Left)
        {
            e.Handled = true;
            BeginSearch();
        }
    }

    private void OnSearchClearClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        EndSearch();
        if (_vm.HasTab)
        {
            _vm.ActivePane.SearchText = string.Empty;
        }
    }

    // ---- the address bar ------------------------------------------------------------------------

    /// <summary>The address bar shows its edit box (the path, to type over or copy).</summary>
    private bool IsAddressEditing => AddressEdit.Visibility == Visibility.Visible;

    /// <summary>The tab whose path the edit box holds: when it moves, the edit ends.</summary>
    private PaneViewModel? _addressTab;

    /// <summary>The edit box is being closed (its lost focus must not close it a second time).</summary>
    private bool _addressEnding;

    /// <summary>
    /// Counts the openings and closings of the edit box: an Enter belongs to the one it was pressed in
    /// (a later box is not closed by it, a box closed meanwhile drops what it asked for).
    /// </summary>
    private int _addressSession;

    /// <summary>The session whose Enter is being handled (-1: none): another Enter of that session waits for it (one terminal per Enter).</summary>
    private int _addressCommittingSession = -1;

    /// <summary>A press on the blank part of the address bar (a crumb's own click is handled by its button).</summary>
    private void OnAddressBarClick(object sender, MouseButtonEventArgs e)
    {
        if (!e.Handled && !IsAddressEditing && e.ChangedButton == MouseButton.Left)
        {
            e.Handled = true;
            BeginAddressEdit();
        }
    }

    /// <summary>
    /// Opens the address bar's edit box with the shown folder's path, all of it selected: typing
    /// replaces it, Ctrl+C (or the box's menu) copies it. At a top list, with no tab or in an empty pane
    /// the box starts empty (a typed folder opens in a folder tab: MainViewModel.GoToAddressAsync).
    /// </summary>
    private void BeginAddressEdit()
    {
        if (_rename.IsOpen || ActiveList.IsMarqueeRunning)
        {
            return;
        }

        EndSearch();
        _cascade.SetEditing(true); // no hover opens a list over the items, and Esc reaches the box
        if (!IsAddressEditing)
        {
            _addressSession++;
            _addressTab = _vm.ActivePane;
            _addressTab.PropertyChanged += OnAddressTabChanged;
            AddressEdit.Text = _addressTab.CurrentFolderPath ?? string.Empty;

            // The count beside the bar keeps its width while the box is open: a load or a selection
            // that changes the count would otherwise resize the box, and every new layout of the box
            // is news for the IME (TSF), whose answer lays out the whole window under its lock.
            CountPanel.Width = CountPanel.ActualWidth;
            AddressEdit.Visibility = Visibility.Visible;
            Crumbs.Visibility = Visibility.Hidden;
            AddressBar.SetResourceReference(Border.BorderBrushProperty, "Brush.Accent");
        }

        AddressEdit.Focus();
        AddressEdit.SelectAll();
    }

    /// <summary>Closes the edit box (what was typed is dropped); the keys go back to the list.</summary>
    private void EndAddressEdit()
    {
        if (!IsAddressEditing || _addressEnding)
        {
            return;
        }

        _addressEnding = true;
        _addressSession++;
        try
        {
            if (_addressTab is not null)
            {
                _addressTab.PropertyChanged -= OnAddressTabChanged;
                _addressTab = null;
            }

            if (AddressEdit.IsKeyboardFocusWithin && IsActive)
            {
                RenameEditor.FocusWindowItself(this); // Backspace, Delete, Ctrl+C act on the list again
            }

            AddressEdit.Visibility = Visibility.Collapsed; // out of the layout: no layout news for the IME (see MainWindow.xaml)
            Crumbs.Visibility = Visibility.Visible;
            CountPanel.ClearValue(WidthProperty);
            AddressBar.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
            _cascade.SetEditing(_rename.IsOpen);
        }
        finally
        {
            _addressEnding = false;
        }
    }

    /// <summary>The tab of the edit box moved (a navigation, a reload that followed a rename): its path in the box is stale.</summary>
    private void OnAddressTabChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PaneViewModel.Location))
        {
            EndAddressEdit();
        }
    }

    private void OnAddressKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                if (!e.IsRepeat && _addressCommittingSession != _addressSession)
                {
                    _ = CommitAddressAsync(AddressEdit.Text);
                }

                break;
            case Key.Escape:
                e.Handled = true;
                EndAddressEdit();
                break;
            case Key.C when Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift):
                e.Handled = true;
                ToggleAddressWslPath();
                break;
        }
    }

    /// <summary>
    /// Ctrl + Shift + C in the box: its text becomes the same place seen from WSL (<c>C:\temp</c> →
    /// <c>/mnt/c/temp</c>), or back from <c>/mnt/x/…</c>, and is copied to the clipboard (either way;
    /// it stays selected too). The whole text, not the selection. Text that has no other form stays,
    /// said on the message line, and the clipboard is left alone.
    /// </summary>
    private void ToggleAddressWslPath()
    {
        if (WslPath.Toggle(AddressEdit.Text) is not { } other)
        {
            _vm.Message.Info("WSL のパスに変換できません（ドライブ文字のパス・WSL のフォルダ・/mnt/ドライブ/… だけ）。");
            return;
        }

        AddressEdit.Text = other;
        AddressEdit.SelectAll();
        if (ShellActions.CopyPath(other))
        {
            _vm.Message.Success(other.StartsWith('/') ? "WSL のパスに変換してコピーしました。" : "Windows のパスに戻してコピーしました。");
        }
        else
        {
            _vm.Message.Error("パスは変換しましたが、クリップボードにコピーできませんでした。");
        }
    }

    /// <summary>Enter: goes to the typed path or runs the command. When that fails (said on the message line) the box stays, with the text selected.</summary>
    private async Task CommitAddressAsync(string text)
    {
        int session = _addressSession;
        _addressCommittingSession = session;
        bool done;
        try
        {
            // The box closes before a folder loads (not after): a box with the keyboard while thousands
            // of cards are laid out is the IME's way into that layout (see MainWindow.xaml).
            done = await _vm.GoToAddressAsync(text, () => session == _addressSession, leaving: () =>
            {
                if (session == _addressSession)
                {
                    EndAddressEdit();
                }
            });
        }
        finally
        {
            if (_addressCommittingSession == session)
            {
                _addressCommittingSession = -1;
            }
        }

        if (!IsAddressEditing || session != _addressSession)
        {
            return; // ended meanwhile (Esc, another tab, a press elsewhere, the tab moved)
        }

        if (done)
        {
            EndAddressEdit();
        }
        else
        {
            AddressEdit.Focus();
            AddressEdit.SelectAll();
        }
    }

    private void OnAddressLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!IsAddressEditing || _addressEnding)
        {
            return;
        }

        if (e.NewFocus is DependencyObject next && (RenameEditor.IsWithin(next, AddressEdit) || RenameEditor.IsInContextMenu(next)))
        {
            return; // the box's own parts, or its menu (切り取り / コピー / 貼り付け): focus comes back
        }

        if (e.NewFocus is null && !IsActive)
        {
            return; // another window took over (to copy a path from it): the edit waits for the return
        }

        EndAddressEdit();
    }

    // ---- crumbs as cascade anchors: resting on one lists its subfolders under it -----------------

    /// <summary>
    /// A crumb was pressed: nothing opens under the pointer until it leaves a crumb. The click
    /// navigates, and the new crumb that comes under the still pointer raises a MouseEnter.
    /// </summary>
    private bool _crumbQuiet;

    /// <summary>The tab whose crumbs are watched (<see cref="WatchCrumbs"/>).</summary>
    private PaneViewModel? _crumbTab;

    /// <summary>The crumbs last shown: when they are replaced, each is an anchor that went away.</summary>
    private IReadOnlyList<BreadcrumbItem> _crumbs = [];

    private void OnCrumbMouseEnter(object sender, MouseEventArgs e)
    {
        if (!_crumbQuiet && sender is FrameworkElement { DataContext: BreadcrumbItem crumb } element)
        {
            _cascade.AnchorMouseEnter(element, element, crumb);
        }
    }

    /// <summary>A move without a button held: arms the crumb again after everything was closed under it.</summary>
    private void OnCrumbMouseMove(object sender, MouseEventArgs e)
    {
        if (!_crumbQuiet
            && e.LeftButton == MouseButtonState.Released
            && e.RightButton == MouseButtonState.Released
            && sender is FrameworkElement { DataContext: BreadcrumbItem crumb } element)
        {
            _cascade.AnchorMouseMove(element, element, crumb, e.GetPosition(this));
        }
    }

    private void OnCrumbMouseLeave(object sender, MouseEventArgs e)
    {
        _crumbQuiet = false;
        if (sender is FrameworkElement element)
        {
            _cascade.AnchorMouseLeave(element);
        }
    }

    /// <summary>The element under the pointer belongs to a crumb (its template inherits the crumb as DataContext).</summary>
    private static bool IsOverCrumb(object? source) =>
        source is FrameworkElement { DataContext: BreadcrumbItem } or FrameworkContentElement { DataContext: BreadcrumbItem };

    private void OnCrumbMouseDown(object sender, MouseButtonEventArgs e)
    {
        _crumbQuiet = true;
        _cascade.CloseAll(); // the click navigates (on the last crumb it does nothing): the list goes either way
    }

    /// <summary>
    /// Follows the crumbs of the shown tab. They are rebuilt without input (the path changes, the tab
    /// changes), and an element that goes away raises no MouseLeave: the list under it, or a hover
    /// waiting to open it, is called off here instead.
    /// </summary>
    private void WatchCrumbs(PaneViewModel tab)
    {
        if (_crumbTab is { } old)
        {
            old.PropertyChanged -= OnCrumbTabChanged;
        }

        _crumbTab = tab;
        tab.PropertyChanged += OnCrumbTabChanged;
        DropCrumbs(tab.Breadcrumbs);
    }

    private void OnCrumbTabChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PaneViewModel.Breadcrumbs) && sender is PaneViewModel tab)
        {
            DropCrumbs(tab.Breadcrumbs);
        }
    }

    private void DropCrumbs(IReadOnlyList<BreadcrumbItem> next)
    {
        foreach (var crumb in _crumbs)
        {
            _cascade.AnchorRemoved(crumb);
        }

        _crumbs = next;
    }

    // ---- panes: one PaneView per pane of the shown tab; the layouts shown before stay built ----------

    /// <summary>
    /// A layout as it was built: the views of its panes under one root. The one on screen is
    /// <see cref="_screen"/>. When another tab or group comes on screen it is hidden, not taken apart
    /// (<see cref="_keptScreens"/>), and comes back as it was left: showing it takes about a
    /// millisecond, building it again 60 ms and more (its cards are made anew). As Explorer keeps a
    /// window per tab.
    /// </summary>
    private sealed class PaneScreen
    {
        /// <summary>The root in <c>PaneArea</c>: visible on screen, collapsed while kept.</summary>
        public required PaneScreenHost Host { get; init; }

        /// <summary>The layout the views are laid out by (to tell a moved splitter from a new shape).</summary>
        public required PaneLayout<PaneViewModel> Layout { get; set; }

        public required Dictionary<PaneViewModel, PaneView> Views { get; init; }

        /// <summary>The split each of its splitters drags.</summary>
        public Dictionary<GridSplitter, PaneSplit<PaneViewModel>> Splits { get; } = [];

        /// <summary>
        /// Set while its views have let go of their items (<see cref="ReleaseCards"/>): the scroll
        /// position each had, given back when the screen is shown again.
        /// </summary>
        public Dictionary<PaneView, double>? ReleasedOffsets { get; set; }
    }

    /// <summary>
    /// The most the kept screens' cards may hold in thumbnails beyond the memory cache (設定
    /// hidden_tabs_memory_mb). Over it, the screens hidden longest ago keep their views but let go
    /// of their items (<see cref="CheckHiddenBudget"/>): the rows leave the tree (CardView.Unloaded →
    /// Unrealize: the thumbnails and subfolder listings go), and shown again the screen makes its
    /// rows anew, the thumbnails from the caches. Under it, a screen comes back as it was left,
    /// however long it was hidden.
    /// </summary>
    private long _hiddenTabsMemoryBytes;

    /// <summary>A <see cref="CheckHiddenBudget"/> is queued (1) or not (0): the cache's evictions come in bursts, from any thread.</summary>
    private int _hiddenBudgetCheckQueued;

    /// <summary>
    /// 常駐モード: hidden to the notification area this long, the window lets go of the caches
    /// (thumbnails, folder listings) and of the kept screens (the one shown stays). Shown sooner, nothing goes.
    /// </summary>
    private static readonly TimeSpan ResidentReleaseAfter = TimeSpan.FromMinutes(5);

    /// <summary>Fires once, <see cref="ResidentReleaseAfter"/> after the window is hidden to the notification area; stopped when it is shown.</summary>
    private DispatcherTimer? _residentReleaseTimer;

    /// <summary>
    /// The pane views kept hidden at most: past it, the screens left longest ago are taken apart
    /// (their tabs are built again when shown). A view holds the cards of about two screenfuls and,
    /// within <see cref="_hiddenTabsMemoryBytes"/>, their thumbnails.
    /// </summary>
    private const int KeptViewBudget = 12;

    /// <summary>Every pane view made so far: on screen, kept hidden, or free (empty, outside the tree).</summary>
    private readonly List<PaneView> _paneViews = [];

    /// <summary>The screen shown (null only before the first one is built).</summary>
    private PaneScreen? _screen;

    /// <summary>The screens hidden, oldest first: each still the layout of a tab or a group that can come back.</summary>
    private readonly List<PaneScreen> _keptScreens = [];

    /// <summary>The views on screen, by the pane they show (the panes of <see cref="MainViewModel.ShownLayout"/>): <see cref="_screen"/>'s.</summary>
    private Dictionary<PaneViewModel, PaneView> _shownViews = [];

    /// <summary>The split each splitter on screen drags: <see cref="_screen"/>'s.</summary>
    private Dictionary<GridSplitter, PaneSplit<PaneViewModel>> _splitOf = [];

    /// <summary>The view of the active pane (the first view while nothing is built yet).</summary>
    private PaneView ActivePaneView =>
        _shownViews.TryGetValue(_vm.ActivePane, out var view) ? view
        : _shownViews.Count > 0 ? _shownViews.Values.First()
        : _paneViews.Count > 0 ? _paneViews[0] : NewPaneView();

    /// <summary>
    /// Shows the views of the shown tab's layout (<see cref="MainViewModel.ShownLayout"/>).
    /// <list type="bullet">
    /// <item>The same panes in the same shape as on screen (a moved splitter): the sizes change in place.</item>
    /// <item>A layout shown before and still built (<see cref="_keptScreens"/>): the screen on screen is
    /// hidden and that one is shown, cards, scroll positions and all.</item>
    /// <item>The layout on screen changed (a split, a pane closed or filled): its views stay with their
    /// panes and move to the new splits; they get their scroll positions back.</item>
    /// <item>Anything else is built: the screen on screen is hidden and kept, each pane gets a free
    /// view, and takes it only after the layout (its cards are made once, for the width it has there).</item>
    /// </list>
    /// </summary>
    private void BuildPanes()
    {
        var layout = _vm.ShownLayout;
        if (_screen is { } on && SameShape(on.Layout.Root, layout.Root))
        {
            on.Layout = layout;
            UpdateSplits(on);
            MarkActivePane();
            return;
        }

        if (_keptScreens.Find(k => SameShape(k.Layout.Root, layout.Root)) is { } back)
        {
            _keptScreens.Remove(back);
            back.Layout = layout;
            UpdateSplits(back); // the layout's nodes are new objects
            HideScreen();
            _screen = back;
            _shownViews = back.Views;
            _splitOf = back.Splits;
            back.Host.Visibility = Visibility.Visible;
            if (GiveCardsBack(back) is { } released)
            {
                foreach (var (view, offset) in released)
                {
                    view.ScrollWhenReady(offset); // its rows are made anew: the position comes back after the layout
                }
            }

            MarkActivePane();
            TrimKeptScreens();
            return;
        }

        // A kept screen that has a pane of this layout has another shape (its group changed while it
        // was hidden): it cannot come back, and a pane has one view.
        foreach (var stale in _keptScreens.Where(k => layout.Panes.Any(k.Views.ContainsKey)).ToList())
        {
            _keptScreens.Remove(stale);
            TakeApart(stale);
        }

        var shown = new Dictionary<PaneViewModel, PaneView>();
        var offsets = new Dictionary<PaneViewModel, double>();
        PaneScreen? changed = null;
        if (_screen is { } before && layout.Panes.Any(before.Views.ContainsKey))
        {
            // The layout on screen changed: the views of the panes that stay move with them. Views
            // that move to another split lose their layout: their positions come back after it.
            changed = before;
            foreach (var (pane, view) in before.Views)
            {
                if (layout.Contains(pane))
                {
                    shown[pane] = view;
                    offsets[pane] = view.ActiveList.VerticalOffset;
                }
                else
                {
                    Detach(view);
                    view.DataContext = null; // its cards go with its pane
                }
            }

            _screen = null;
        }
        else
        {
            HideScreen();
        }

        var free = new Queue<PaneView>(_paneViews.Where(v => !shown.ContainsValue(v) && !_keptScreens.Any(k => k.Views.ContainsValue(v))));
        var arriving = new List<(PaneViewModel Pane, PaneView View)>(); // the panes new on screen: given to their views below
        foreach (var pane in layout.Panes.Where(p => !shown.ContainsKey(p)))
        {
            var view = free.Count > 0 ? free.Dequeue() : NewPaneView();
            view.DataContext = null; // a free view is empty already; a new one must not take the window's
            arriving.Add((pane, view));
            shown[pane] = view;
        }

        var screen = new PaneScreen { Host = new PaneScreenHost(), Layout = layout, Views = shown };
        _screen = screen;
        _shownViews = shown;
        _splitOf = screen.Splits;
        screen.Host.Child = Build(layout.Root); // takes the views that stay out of the old splits
        if (changed is not null)
        {
            PaneArea.Children.Remove(changed.Host);
            changed.Host.Child = null;
        }

        PaneArea.Children.Add(screen.Host);

        // A view that takes a pane here also takes a size. Its card grid counts its columns from the
        // width it has: given the pane first, it would make the cards for the old width and make them
        // again after the layout. So the views are laid out in their places while empty (cheap: no
        // items), and only then given their panes.
        if (PaneArea.IsLoaded)
        {
            PaneArea.UpdateLayout();
        }

        foreach (var (pane, view) in arriving)
        {
            view.DataContext = pane;
        }

        foreach (var (pane, offset) in offsets)
        {
            shown[pane].ScrollWhenReady(offset);
        }

        MarkActivePane();
        TrimKeptScreens();
    }

    /// <summary>The screen on screen leaves it as it is, to come back (<see cref="_keptScreens"/>).</summary>
    private void HideScreen()
    {
        if (_screen is not { } screen)
        {
            return;
        }

        _cascade.CloseCardCascade(); // it hangs on an item of a view that leaves the screen (the item stays, unlike before)
        screen.Host.Visibility = Visibility.Collapsed;
        _keptScreens.Add(screen);
        _screen = null;
        _shownViews = [];
        _splitOf = [];
        RequestHiddenBudgetCheck(); // its images that the cache let go of now count
    }

    /// <summary>A screen that will not be shown again: its views are emptied and free for other panes.</summary>
    private void TakeApart(PaneScreen screen)
    {
        PaneArea.Children.Remove(screen.Host);
        foreach (var view in screen.Views.Values)
        {
            Detach(view);
            view.DataContext = null; // its cards go with its pane
        }

        // A free view must show the next pane's items. After the DataContext is gone the styles'
        // bindings yield null, so no rows are built for the pane let go.
        GiveCardsBack(screen);
        screen.Host.Child = null;
    }

    /// <summary>
    /// A kept screen lets go of its cards (<see cref="CheckHiddenBudget"/>): its lists get no items (a
    /// local value over the styles' bindings, as the hidden list of a pane has none). The rows leave
    /// the tree, which stays loaded while collapsed, so each card's Unloaded unrealizes it.
    /// </summary>
    private static void ReleaseCards(PaneScreen screen)
    {
        if (screen.ReleasedOffsets is not null)
        {
            return;
        }

        var offsets = new Dictionary<PaneView, double>();
        foreach (var view in screen.Views.Values)
        {
            offsets[view] = view.ActiveList.VerticalOffset;
            view.CardGrid.Items = null;
            view.DetailsList.Items = null;
        }

        screen.ReleasedOffsets = offsets;
    }

    /// <summary>
    /// Undoes <see cref="ReleaseCards"/>: the lists take their items from the styles again. Returns
    /// the scroll positions to give back, or null when the screen had kept its cards.
    /// </summary>
    private static Dictionary<PaneView, double>? GiveCardsBack(PaneScreen screen)
    {
        if (screen.ReleasedOffsets is not { } offsets)
        {
            return null;
        }

        screen.ReleasedOffsets = null;
        foreach (var view in screen.Views.Values)
        {
            // The lists scroll by pixels and their rows are made anew: laid out at the old offset with
            // no row measured yet, the panel guesses the rows' height and lands a row off. From the top
            // (as a new view starts) the rows are measured first and the offset given back is exact.
            view.CardGrid.ScrollTo(0);
            view.DetailsList.ScrollTo(0);
            view.CardGrid.ClearValue(CardGrid.ItemsProperty);
            view.DetailsList.ClearValue(DetailsListView.ItemsProperty);
        }

        return offsets;
    }

    /// <summary>
    /// Queues one <see cref="CheckHiddenBudget"/> (callable from any thread): a screen was hidden,
    /// the cache let go of thumbnails, or a limit changed. Runs after the layout and the input waiting.
    /// </summary>
    private void RequestHiddenBudgetCheck()
    {
        if (Interlocked.Exchange(ref _hiddenBudgetCheckQueued, 1) == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, CheckHiddenBudget);
        }
    }

    /// <summary>
    /// Counts what each kept screen's cards hold outside the thumbnail cache (images not among
    /// <see cref="ThumbnailService.HeldImages"/>, weighed as the cache weighs them) and, over
    /// <see cref="_hiddenTabsMemoryBytes"/>, lets the screens hidden longest ago go of their cards
    /// (<see cref="HiddenScreenBudget.ToRelease"/>). A walk over the hidden screens' cards; only the
    /// realized ones have an image. The subfolder listings are not counted (small next to the
    /// images, and the listing cache bounds its own).
    /// </summary>
    private void CheckHiddenBudget()
    {
        Interlocked.Exchange(ref _hiddenBudgetCheckQueued, 0);
        if (!_keptScreens.Any(k => k.ReleasedOffsets is null))
        {
            return;
        }

        var held = _vm.Services.Thumbnails.HeldImages();
        var outside = new List<long?>(_keptScreens.Count);
        foreach (var kept in _keptScreens)
        {
            outside.Add(kept.ReleasedOffsets is null ? OutsideCacheBytes(kept, held) : null);
        }

        long total = outside.Sum(b => b ?? 0);
        foreach (int i in HiddenScreenBudget.ToRelease(outside, _hiddenTabsMemoryBytes))
        {
            var kept = _keptScreens[i];
            long bytes = outside[i] ?? 0;
            total -= bytes;
            ReleaseCards(kept);
            AppLog.Info($"hidden tabs: released [{string.Join(" | ", kept.Views.Keys.Select(p => p.Title))}] holding {Mb(bytes)} MB outside the thumbnail cache; {Mb(total)} MB left, limit {Mb(_hiddenTabsMemoryBytes)} MB");
        }

        static string Mb(long bytes) => (bytes / (1024.0 * 1024)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The bytes of the images the screen's cards hold that the caches do not (each image once).</summary>
    private static long OutsideCacheBytes(PaneScreen screen, HashSet<ImageSource> held)
    {
        var counted = new HashSet<ImageSource>(ReferenceEqualityComparer.Instance);
        long bytes = 0;
        foreach (var pane in screen.Views.Keys)
        {
            foreach (var card in pane.Cards)
            {
                if (card.Thumbnail is { } image && !held.Contains(image) && counted.Add(image))
                {
                    bytes += ThumbnailService.EstimateBytes(image);
                }
            }
        }

        return bytes;
    }

    public void ApplyHiddenTabsMemory(int megabytes)
    {
        _hiddenTabsMemoryBytes = megabytes * 1024L * 1024;
        RequestHiddenBudgetCheck();
    }

    /// <summary>
    /// 常駐モード, <see cref="ResidentReleaseAfter"/> after hiding: the caches go (the next show reads
    /// again through the usual paths) and so do the kept screens; the screen shown keeps its cards.
    /// </summary>
    private void ReleaseWhileResident()
    {
        _residentReleaseTimer?.Stop();
        if (IsVisible)
        {
            return; // shown meanwhile (the stop came too late)
        }

        foreach (var kept in _keptScreens)
        {
            TakeApart(kept);
        }

        _keptScreens.Clear();
        _vm.ReleaseCaches();
        AppLog.Info($"resident: hidden {ResidentReleaseAfter.TotalMinutes:0} min, caches and kept screens let go");
    }

    /// <summary>
    /// Drops the kept screens that cannot come back (a pane of theirs is closed: the view would hold
    /// its cards for nothing) and, over <see cref="KeptViewBudget"/>, the ones left longest ago.
    /// </summary>
    private void TrimKeptScreens()
    {
        foreach (var gone in _keptScreens.Where(k => k.Views.Keys.Any(p => !_vm.IsOpenPane(p))).ToList())
        {
            _keptScreens.Remove(gone);
            TakeApart(gone);
        }

        while (_keptScreens.Count > 0 && _keptScreens.Sum(k => k.Views.Count) > KeptViewBudget)
        {
            var oldest = _keptScreens[0];
            _keptScreens.RemoveAt(0);
            TakeApart(oldest);
        }

        RequestHiddenBudgetCheck();
    }

    private UIElement Build(PaneNode<PaneViewModel> node)
    {
        if (node is PaneLeaf<PaneViewModel> leaf)
        {
            var view = _shownViews[leaf.Pane];
            Detach(view);
            return view;
        }

        var split = (PaneSplit<PaneViewModel>)node;
        bool columns = split.Axis == SplitAxis.Columns;
        var grid = new Grid();
        var splitter = new GridSplitter
        {
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            ResizeDirection = columns ? GridResizeDirection.Columns : GridResizeDirection.Rows,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Focusable = false,
            Cursor = columns ? Cursors.SizeWE : Cursors.SizeNS,
            ToolTip = "ドラッグでペインの大きさを変更",
        };
        splitter.SetResourceReference(BackgroundProperty, "Brush.Border");
        splitter.DragStarted += OnPaneSplitterDragStarted;
        splitter.DragCompleted += OnPaneSplitterDragCompleted;
        _splitOf[splitter] = split;
        var first = Build(split.First);
        var second = Build(split.Second);

        // A view is reused across layouts: the cell it had in its last grid must not carry over (a
        // former second part keeps Grid.Column / Grid.Row = 2 and would cover the other part, leaving
        // its own cell empty and dead to clicks).
        foreach (var part in new[] { first, second })
        {
            part.ClearValue(Grid.ColumnProperty);
            part.ClearValue(Grid.RowProperty);
        }

        if (columns)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(PaneRules.SplitterThickness) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(splitter, 1);
            Grid.SetColumn(second, 2);
        }
        else
        {
            grid.RowDefinitions.Add(new RowDefinition());
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(PaneRules.SplitterThickness) });
            grid.RowDefinitions.Add(new RowDefinition());
            Grid.SetRow(splitter, 1);
            Grid.SetRow(second, 2);
        }

        grid.Children.Add(first);
        grid.Children.Add(splitter);
        grid.Children.Add(second);
        SetRatio(grid, split);
        return grid;
    }

    /// <summary>The first part's share of a split grid as star sizes (the splitter between them is fixed).</summary>
    private static void SetRatio(Grid grid, PaneSplit<PaneViewModel> split)
    {
        var a = new GridLength(split.Ratio, GridUnitType.Star);
        var b = new GridLength(1 - split.Ratio, GridUnitType.Star);
        if (split.Axis == SplitAxis.Columns)
        {
            grid.ColumnDefinitions[0].Width = a;
            grid.ColumnDefinitions[2].Width = b;
        }
        else
        {
            grid.RowDefinitions[0].Height = a;
            grid.RowDefinitions[2].Height = b;
        }
    }

    /// <summary>The same panes in the same places (only ratios may differ).</summary>
    private static bool SameShape(PaneNode<PaneViewModel> a, PaneNode<PaneViewModel> b) => (a, b) switch
    {
        (PaneLeaf<PaneViewModel> x, PaneLeaf<PaneViewModel> y) => ReferenceEquals(x.Pane, y.Pane),
        (PaneSplit<PaneViewModel> x, PaneSplit<PaneViewModel> y) => x.Axis == y.Axis && SameShape(x.First, y.First) && SameShape(x.Second, y.Second),
        _ => false,
    };

    /// <summary>A splitter moved, or a kept screen comes back: its grids take the layout's nodes and ratios (they are new objects).</summary>
    private static void UpdateSplits(PaneScreen screen)
    {
        var splits = screen.Splits;
        var byGrid = splits.ToDictionary(s => (Grid)s.Key.Parent, s => s.Key);
        splits.Clear();
        Walk(screen.Host.Child, screen.Layout.Root);

        void Walk(UIElement? element, PaneNode<PaneViewModel> node)
        {
            if (node is not PaneSplit<PaneViewModel> split || element is not Grid grid || !byGrid.TryGetValue(grid, out var splitter))
            {
                return;
            }

            splits[splitter] = split;
            SetRatio(grid, split);
            Walk(grid.Children[0], split.First);
            Walk(grid.Children[2], split.Second);
        }
    }

    private static void Detach(UIElement element)
    {
        switch (VisualTreeHelper.GetParent(element) ?? LogicalTreeHelper.GetParent(element))
        {
            case Panel panel:
                panel.Children.Remove(element);
                break;
            case Decorator decorator when ReferenceEquals(decorator.Child, element):
                decorator.Child = null;
                break;
        }
    }

    private PaneView NewPaneView()
    {
        var view = new PaneView();
        view.ActivationRequested += v =>
        {
            if (v.Pane is { } pane)
            {
                _vm.ActivatePane(pane);
            }
        };

        // A list's scrolling only concerns what hangs on its own items.
        view.CardGrid.Scrolled += (_, _) =>
        {
            _cascade.CloseCardCascade();
            CancelSlowRename(); // the name moved from under the click
        };
        view.CardGrid.CardSizeStepRequested += step => _vm.StepCardSize(view.Pane, step); // the pane under the wheel, active or not
        view.DetailsList.Scrolled += (_, _) =>
        {
            _cascade.CloseCardCascade();
            CancelSlowRename();
        };

        // The press on a column title made the pane active (PaneView.ActivationRequested): its sort mode changes.
        view.DetailsList.HeaderClicked += column => _vm.SetSortMode(CardSortModes.Next(_vm.ActivePane.SortMode, column));
        view.DetailsList.ColumnResized += (key, width) => _vm.SetDetailsColumnWidth(view.Pane, key, width); // that pane's tab only
        view.DetailsList.ColumnMoved += (key, before) => _vm.MoveDetailsColumn(key, before);

        // The header's right click: Explorer's column chooser.
        view.DetailsList.HeaderMenuRequested += target =>
        {
            _cascade.CloseAll();
            _menus.ShowDetailsColumns(target, _columnTitles);
        };
        if (_columnTitles is not null)
        {
            view.DetailsList.SetExtraTitles(_columnTitles);
        }

        _paneViews.Add(view);
        return view;
    }

    /// <summary>
    /// Each view's look: whether the window is split, the frame of the active pane, and the pane's
    /// colour, the same as its tab's (<see cref="TabLayoutViewModel.PaneSlot"/>).
    /// </summary>
    private void MarkActivePane()
    {
        bool split = _shownViews.Count > 1;
        foreach (var (pane, view) in _shownViews)
        {
            view.IsSplit = split;
            view.ShowsEmptyHint = _vm.IsEmptyPane(pane);
            view.IsActive = ReferenceEquals(pane, _vm.ActivePane);
            view.Slot = split ? _vm.SlotOf(pane) : -1;
        }
    }

    /// <summary>The pane view <paramref name="node"/> is in, or null (outside the panes: the toolbar, the sidebar, a popup).</summary>
    private PaneView? PaneViewOf(DependencyObject? node)
    {
        for (; node is not null; node = ParentOf(node))
        {
            if (node is PaneView view)
            {
                return _shownViews.ContainsValue(view) ? view : null;
            }
        }

        return null;
    }

    /// <summary><paramref name="node"/> is in the items area of <paramref name="view"/> (not its notice or banner).</summary>
    private static bool IsInItemsHost(PaneView view, DependencyObject? node)
    {
        for (; node is not null && !ReferenceEquals(node, view); node = ParentOf(node))
        {
            if (ReferenceEquals(node, view.ItemsHost))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A cascade opened from an item of a pane was clicked: that pane becomes active (nothing for
    /// other anchors). The cascade stays: it is that pane's, and a right click on its row opens a menu over it.
    /// </summary>
    private void ActivatePaneOf(FrameworkElement element)
    {
        if (PaneViewOf(element)?.Pane is { } pane)
        {
            _vm.ActivatePane(pane, closeCardCascade: false);
        }
    }

    /// <summary>
    /// <paramref name="source"/> is in a pane but above its items (its notice or error banner): not
    /// the blank area (no clearing of the selection, no marquee, no blank menu), as when they were
    /// above the items area of the window.
    /// </summary>
    private bool IsOnPaneBanner(object? source)
    {
        var node = source as DependencyObject;
        return PaneViewOf(node) is { } view && !IsInItemsHost(view, node);
    }

    /// <summary>
    /// A splitter is grabbed: neither side can be dragged below what its panes need
    /// (<see cref="PaneRules.MinExtent"/>), unless the window is too small for both, then the
    /// splitter moves freely (the panes share what there is).
    /// </summary>
    private void OnPaneSplitterDragStarted(object sender, DragStartedEventArgs e)
    {
        _cascade.CloseAll();
        if (sender is not GridSplitter { Parent: Grid grid } splitter || !_splitOf.TryGetValue(splitter, out var split))
        {
            return;
        }

        bool columns = split.Axis == SplitAxis.Columns;
        double extent = columns ? grid.ActualWidth : grid.ActualHeight;
        double first = PaneRules.MinExtent(split.First, split.Axis);
        double second = PaneRules.MinExtent(split.Second, split.Axis);
        if (first + second + PaneRules.SplitterThickness > extent)
        {
            return;
        }

        if (columns)
        {
            grid.ColumnDefinitions[0].MinWidth = first;
            grid.ColumnDefinitions[2].MinWidth = second;
        }
        else
        {
            grid.RowDefinitions[0].MinHeight = first;
            grid.RowDefinitions[2].MinHeight = second;
        }
    }

    /// <summary>A splitter is let go: the split keeps its new ratio (saved with the tab).</summary>
    private void OnPaneSplitterDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (sender is not GridSplitter { Parent: Grid grid } splitter || !_splitOf.TryGetValue(splitter, out var split))
        {
            return;
        }

        bool columns = split.Axis == SplitAxis.Columns;
        double a = columns ? grid.ColumnDefinitions[0].ActualWidth : grid.RowDefinitions[0].ActualHeight;
        double b = columns ? grid.ColumnDefinitions[2].ActualWidth : grid.RowDefinitions[2].ActualHeight;
        if (columns)
        {
            grid.ColumnDefinitions[0].MinWidth = 0;
            grid.ColumnDefinitions[2].MinWidth = 0;
        }
        else
        {
            grid.RowDefinitions[0].MinHeight = 0;
            grid.RowDefinitions[2].MinHeight = 0;
        }

        if (a + b <= 0)
        {
            return;
        }

        double extent = a + b + PaneRules.SplitterThickness;
        _vm.SetSplitRatio(split, PaneRules.ClampRatio(split, extent, a / (a + b)));
    }

    // ---- IMainView ----------------------------------------------------------------------------

    public void CloseCascade() => _cascade.CloseAll();

    public void CloseCardCascade() => _cascade.CloseCardCascade();

    public double GetScrollOffset() => ActiveList.VerticalOffset;

    public void ScrollTo(double offset) => ActiveList.ScrollTo(offset);

    public double GetScrollOffset(PaneViewModel pane) =>
        _shownViews.TryGetValue(pane, out var view) ? view.ActiveList.VerticalOffset : pane.SavedScrollOffset;

    public void ScrollTo(PaneViewModel pane, double offset)
    {
        if (_shownViews.TryGetValue(pane, out var view))
        {
            view.ScrollWhenReady(offset);
        }
    }

    public void RevealItem(PaneViewModel pane, CardViewModel card)
    {
        // After the reload: the list lays out its new items first. The scroll moves items under a
        // resting pointer, which must not open a list or a preview (as the arrow keys).
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_shownViews.TryGetValue(pane, out var view) && pane.Cards.Contains(card))
            {
                _cascade.NoteKeyMove();
                view.ActiveList.BringItemIntoView(card);
            }
        });
    }

    public nint WindowHandle => new WindowInteropHelper(this).Handle;

    public bool Confirm(string title, string body, string? path, string primaryText, bool danger, bool focusPrimary = false)
    {
        _cascade.CloseAll();
        var dialog = new ConfirmDialog(title, body, path, primaryText, danger, focusPrimary) { Owner = this };
        _modalDepth++;
        try
        {
            return dialog.ShowDialog() == true;
        }
        finally
        {
            _modalDepth--;
        }
    }

    public string? AskName(string title, string body, string initial)
    {
        _cascade.CloseAll();
        var dialog = new NameInputDialog(title, body, initial) { Owner = this };
        _modalDepth++;
        try
        {
            return dialog.ShowDialog() == true ? dialog.Result : null;
        }
        finally
        {
            _modalDepth--;
        }
    }

    // (a tab dragged from the strip onto the panes, a folder onto an empty pane: MainWindow.PaneDrag.cs)

    // ---- auto refresh: what a replaced item list would break ------------------------------------

    /// <summary>Dialogs of the window are open (ShowDialog runs a nested loop in which the auto refresh's timer still ticks).</summary>
    private int _modalDepth;

    /// <summary>The last keyboard, mouse, wheel or drag input over the window (<c>Environment.TickCount64</c>).</summary>
    private long _lastInputAt;

    /// <summary>The auto refresh leaves the list alone this long after input (a click about to land, a hover about to open).</summary>
    private const long AutoRefreshQuietMs = 800;

    private Point _lastPointer = new(double.NaN, double.NaN);

    private void NoteInput() => _lastInputAt = Environment.TickCount64;

    bool IMainView.IsAutoRefreshBlocked =>
        WindowState == WindowState.Minimized
        || IsNameBusy
        || IsAddressEditing // a list swapped under the edit box is the IME's way into a big layout (see MainWindow.xaml)
        || IsSearchEditing // the same for the search box (typing on the list opens it often)
        || _shownViews.Values.Any(v => v.ActiveList.IsMarqueeRunning)
        || _cascade.IsOpen || _cascade.IsMenuOpen || _cascade.IsHoverPending
        || _modalDepth > 0
        || Mouse.LeftButton == MouseButtonState.Pressed
        || Mouse.RightButton == MouseButtonState.Pressed
        || Mouse.MiddleButton == MouseButtonState.Pressed
        || Environment.TickCount64 - _lastInputAt < AutoRefreshQuietMs;

    public IReadOnlyList<string>? PickFiles()
    {
        _cascade.CloseAll();
        var dialog = new OpenFileDialog
        {
            Multiselect = true,
            Title = "登録するファイルを選択",
            DereferenceLinks = false, // a shortcut is registered as itself
        };
        _modalDepth++;
        try
        {
            return dialog.ShowDialog(this) == true ? dialog.FileNames : null;
        }
        finally
        {
            _modalDepth--;
        }
    }

    public IReadOnlyList<string>? PickFolders()
    {
        _cascade.CloseAll();
        var dialog = new OpenFolderDialog
        {
            Multiselect = true,
            Title = "登録するフォルダを選択",
        };
        _modalDepth++;
        try
        {
            return dialog.ShowDialog(this) == true ? dialog.FolderNames : null;
        }
        finally
        {
            _modalDepth--;
        }
    }

    /// <summary>The list of every shortcut (F1 / Ctrl + /), modal over the window as the other dialogs.</summary>
    private void ShowShortcutHelp()
    {
        _cascade.CloseAll();
        var window = new ShortcutHelpWindow { Owner = this };
        if (ActualHeight > 0)
        {
            window.MaxHeight = ActualHeight; // the list scrolls beyond that
        }

        _modalDepth++;
        try
        {
            window.ShowDialog();
        }
        finally
        {
            _modalDepth--;
        }
    }

    public bool ShowSettings(SettingsViewModel settings)
    {
        _cascade.CloseAll();

        // No taller than the main window (it fits its height to the settings, which scroll beyond that).
        var window = new SettingsWindow(settings) { Owner = this };
        if (ActualHeight > 0)
        {
            window.MaxHeight = ActualHeight;
        }

        _modalDepth++;
        try
        {
            return window.ShowDialog() == true;
        }
        finally
        {
            _modalDepth--;
        }
    }

    public void ApplyTheme(AppTheme theme)
    {
        _cascade.CloseAll();
        _theme.Apply(theme); // swaps the colour dictionary and the title bars
    }

    /// <summary>
    /// Ctrl + wheel over a details list (詳細表示) steps 文字の大きさ (<see cref="MainViewModel.StepTextScale"/>)
    /// instead of scrolling. Not over the card views (they have no such zoom) nor with other keys held.
    /// </summary>
    private void ZoomTextByWheel(MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || Keyboard.Modifiers != ModifierKeys.Control
            || CardView.FindAncestor<DetailsListView>(e.OriginalSource as DependencyObject) is null)
        {
            return;
        }

        e.Handled = true;
        _vm.StepTextScale(e.Delta > 0);
    }

    public void ApplyTextScale(int percent, int nameLines)
    {
        _cascade.CloseAll(); // its lists are placed by the rows, which change height
        TextScale.Apply(percent, nameLines);
    }
}
