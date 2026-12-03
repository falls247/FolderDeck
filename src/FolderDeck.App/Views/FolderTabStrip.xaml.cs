using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using FolderDeck.Core.Transfer;
using FolderDeck.Core.Layout;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

/// <summary>
/// The tab strip (every open tab: 最近の履歴, よく使う項目 and the folder tabs): a press shows the
/// tab, dragging it sideways moves it among the others (they swap as the pointer passes the middle
/// of a neighbour), dragging it down onto a pane of the group on screen puts it in that pane
/// (<see cref="TabDraggedOverPanes"/> / <see cref="TabDroppedOnPanes"/>), a middle click or × closes it.
/// A press on a tab that is not on screen (outside the group on screen, or any other tab than the one
/// shown alone) shows it at once too; when the press becomes a drag down to the panes, what was on
/// screen at the press comes back (<see cref="_shownAtPress"/>), so that the tab can be dropped on a
/// pane of it or on a snap layout, and the tab is then shown on release as far as the drop leaves it
/// to. While an empty pane, the blank page or no tab is on screen, and for a drag by a group's bar,
/// the tab is shown on release only (a press must not fill the empty pane before a drag is told
/// from a click).
/// The bar over a pane group's tabs, dragged, moves the whole group past the tabs and groups beside it.
/// A drag shows a see-through picture of what it holds under the pointer (<see cref="DragGhost"/>). When the tabs do not fit, ◀ / ▶ appear on the
/// left (next to the sidebar button) and step one tab at a time, and the wheel (vertical or
/// horizontal) over the strip scrolls it; there is no scroll bar. Resting on a tab that is not shown
/// lists its folder under it: the hover events go to the main window's cascade (<see cref="TabEntered"/>).
/// </summary>
public partial class FolderTabStrip : UserControl
{
    private MainViewModel? _vm;
    private TabLayoutViewModel? _pressed;
    private Point _pressedAt;
    private bool _moving;

    /// <summary>The pressed tab is shown on release (see the class summary).</summary>
    private bool _selectOnRelease;

    /// <summary>
    /// The tab that was shown when the press showed the pressed one instead (null: the press did not
    /// change the screen). A drag down to the panes brings it back, with its group.
    /// </summary>
    private TabLayoutViewModel? _shownAtPress;

    /// <summary>The dragged tab is over the panes (not the strip): moving it does not reorder the strip.</summary>
    private bool _overPanes;

    /// <summary>The press was on the bar over a pane group: the drag moves the whole group (<see cref="MoveGroupTowards"/>).</summary>
    private bool _groupDrag;

    /// <summary>The press was on a group's bar: released without a drag, it collapses or expands the group (<see cref="EndPress"/>).</summary>
    private bool _pressOnBar;

    /// <summary>The press was on a name in a collapsed group's item: released without a drag, it shows that tab (else the group's active one).</summary>
    private bool _pressOnName;

    /// <summary>The picture under the pointer while a drag runs.</summary>
    private DragGhost? _ghost;

    public FolderTabStrip()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Tabs.PreviewMouseLeftButtonDown += OnLeftDown;
        Tabs.MouseMove += OnMouseMove;
        Tabs.MouseLeave += (_, _) =>
        {
            if (!(_groupDrag && _moving)) // a press on the bar that left the strip before a drag began is no drag
            {
                UpdateHotGroup(null);
            }
        };
        Tabs.PreviewMouseLeftButtonUp += (_, e) => EndPress(e);
        Tabs.LostMouseCapture += (_, _) =>
        {
            // Taken away mid-drag (Alt+Tab, a dialog): the moves so far stand, no drop on a pane.
            if (_moving && _pressed is { } tab)
            {
                _moving = false;
                EndOverPanes(tab);
                if (_groupDrag)
                {
                    _vm?.CommitGroupMove();
                }
                else
                {
                    _vm?.CommitTabMove(tab);
                }
            }

            EndDragVisuals();
            _moving = false;
            _pressed = null;
            _selectOnRelease = false;
            _shownAtPress = null;
            _groupDrag = false;
            _pressOnBar = _pressOnName = false;
            UpdateHotGroup(null);
            QueueFit(); // a drag held the widths
        };
        Tabs.PreviewMouseDown += OnMouseDown;
        Tabs.MouseRightButtonUp += OnRightUp;

        // The blank page's tab: a middle click closes it, as a tab's does.
        BlankTab.PreviewMouseDown += (_, e) =>
        {
            _quietAt = e.GetPosition(this);
            if (e.ChangedButton == MouseButton.Middle && _vm is not null)
            {
                e.Handled = true;
                Interacted?.Invoke();
                _vm.CloseActivePaneCommand.Execute(null);
            }
        };

        // Over the whole strip (the arrows too): the wheel up / down scrolls left / right.
        PreviewMouseWheel += (_, e) =>
        {
            if (Scroller.ScrollableWidth > 0)
            {
                ScrollBy(-e.Delta);
                e.Handled = true;
            }
        };
        Scroller.ScrollChanged += (_, e) =>
        {
            _pendingOffset = null;
            UpdateArrows();
            TabsShifted?.Invoke(); // scrolled, or a title got wider or narrower: the tabs moved under the pointer
            if (e.ExtentWidthChange != 0 || e.ViewportWidthChange != 0)
            {
                QueueFit(); // a tab got wider or narrower (a new tab is laid out, a group collapsed, …)
            }
        };
        SizeChanged += (_, _) => QueueFit();
        LeftArrow.Click += (_, _) => Step(-1);
        RightArrow.Click += (_, _) => Step(1);
        Loaded += (_, _) => AttachWheelHook();
        Unloaded += (_, _) => DetachWheelHook();
    }

    // ---- scrolling: ◀ / ▶, the wheel and the horizontal wheel ----

    private const int WM_MOUSEHWHEEL = 0x020E;

    /// <summary>
    /// Where the last scroll asked to go, until the scroller has applied it (<see cref="ScrollViewer.ScrollToHorizontalOffset"/>
    /// takes effect at the next layout, so wheel messages in between would otherwise start from the old offset and be lost).
    /// </summary>
    private double? _pendingOffset;

    private HwndSource? _hookSource;

    private double CurrentOffset => _pendingOffset ?? Scroller.HorizontalOffset;

    private void ScrollTo(double offset)
    {
        double target = Math.Clamp(offset, 0, Scroller.ScrollableWidth);
        _pendingOffset = target;
        Scroller.ScrollToHorizontalOffset(target);
    }

    private void ScrollBy(double delta) => ScrollTo(CurrentOffset + delta);

    /// <summary>
    /// ◀ / ▶: brings the next tab that is cut off (or hidden) on that side fully into view, aligned
    /// with that edge of the strip, like the sheet tabs of Excel.
    /// </summary>
    private void Step(int direction)
    {
        if (_vm is null)
        {
            return;
        }

        double offset = CurrentOffset;
        double view = Scroller.ViewportWidth;
        if (direction > 0)
        {
            foreach (var tab in _vm.Tabs)
            {
                if (!tab.IsCollapsedHidden && EdgesOf(tab) is { } edges && edges.Right > offset + view + 0.5) // a collapsed group's other tabs have no width
                {
                    ScrollTo(edges.Right - view);
                    return;
                }
            }

            ScrollTo(Scroller.ScrollableWidth);
        }
        else
        {
            for (int i = _vm.Tabs.Count - 1; i >= 0; i--)
            {
                if (!_vm.Tabs[i].IsCollapsedHidden && EdgesOf(_vm.Tabs[i]) is { } edges && edges.Left < offset - 0.5)
                {
                    ScrollTo(edges.Left);
                    return;
                }
            }

            ScrollTo(0);
        }
    }

    /// <summary>Left and right edge of a tab in the scrolled content's coordinates (null: not realized).</summary>
    private (double Left, double Right)? EdgesOf(TabLayoutViewModel tab)
    {
        if (Tabs.ItemContainerGenerator.ContainerFromItem(tab) is not FrameworkElement container)
        {
            return null;
        }

        double left = container.TranslatePoint(default, Tabs).X;
        return (left, left + container.ActualWidth);
    }

    /// <summary>
    /// Shows ◀ / ▶ only while the tabs do not fit, and greys out the side that is at its end. The
    /// width the arrows take is added back before judging, so showing them never makes the tabs
    /// fit again (and hiding them never makes them overflow): no flip-flop at the boundary.
    /// </summary>
    private void UpdateArrows()
    {
        bool shown = Arrows.Visibility == Visibility.Visible;
        double room = Scroller.ViewportWidth + (shown ? Arrows.ActualWidth + Arrows.Margin.Left + Arrows.Margin.Right : 0);
        bool overflow = Scroller.ExtentWidth > room + 0.5;
        Arrows.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        LeftArrow.IsEnabled = Scroller.HorizontalOffset > 0.5;
        RightArrow.IsEnabled = Scroller.HorizontalOffset < Scroller.ScrollableWidth - 0.5;
        if (overflow && !shown)
        {
            RevealSelected(); // the arrows narrowed the strip: the shown tab may now be cut off on the right
        }
    }

    // WPF has no event for the horizontal wheel (tilt wheel, touchpad): the window procedure gets
    // WM_MOUSEHWHEEL and the strip scrolls when the pointer is over it.
    private void AttachWheelHook()
    {
        if (_hookSource is null && PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(OnWindowMessage);
            _hookSource = source;
        }
    }

    private void DetachWheelHook()
    {
        if (_hookSource is { } source)
        {
            if (!source.IsDisposed)
            {
                source.RemoveHook(OnWindowMessage);
            }

            _hookSource = null;
        }
    }

    private nint OnWindowMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg != WM_MOUSEHWHEEL || Scroller.ScrollableWidth <= 0 || !IsVisible)
        {
            return 0;
        }

        // lParam: the pointer in screen coordinates (physical pixels); wParam's high word: the
        // distance, positive when tilted to the right (the strip moves to show what is on the right).
        var screen = new Point((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
        Point p = PointFromScreen(screen);
        if (p.X < 0 || p.Y < 0 || p.X > ActualWidth || p.Y > ActualHeight)
        {
            return 0;
        }

        ScrollBy((short)((wParam >> 16) & 0xFFFF));
        handled = true;
        return 1; // TRUE, as browsers do: some mouse drivers keep repeating the tilt only for a window that answers TRUE
    }

    /// <summary>A tab is about to be shown, moved or closed (the main window closes the cascade).</summary>
    public event Action? Interacted;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.Tabs.CollectionChanged -= OnTabsChanged;
        }

        _vm = e.NewValue as MainViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
            _vm.Tabs.CollectionChanged += OnTabsChanged;
        }

        WatchTabs();
        QueueFit();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.AutoShortenTabs) or nameof(MainViewModel.ShortTabChars)
            or nameof(MainViewModel.SelectedTab) or nameof(MainViewModel.IsBlankPane))
        {
            QueueFit();
        }

        if (e.PropertyName == nameof(MainViewModel.SelectedTab))
        {
            RevealSelected();
        }
        else if (e.PropertyName == nameof(MainViewModel.IsBlankPane) && _vm?.IsBlankPane == true)
        {
            // the blank page's tab after the last tab: scrolled into view once it is laid out
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => BlankTab.BringIntoView());
        }
    }

    private void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        WatchTabs();
        QueueFit();
        RevealSelected();
        TabsShifted?.Invoke(); // a tab was added, closed or moved
    }

    /// <summary>
    /// Scrolls the strip so the shown tab is in view (after layout: a new tab has no element yet). A tab of a
    /// collapsed group is not on the strip: its group's item is brought into view instead. Not while a press on
    /// a tab is held: scrolling under the pointer would read as a drag (<see cref="OnMouseMove"/>); its release asks
    /// again (<see cref="EndPress"/>).
    /// </summary>
    private void RevealSelected()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_vm?.SelectedTab is { IsPlaceholder: false } selected && !_moving
                && !(_pressed is not null && Mouse.LeftButton == MouseButtonState.Pressed)
                && (selected.IsCollapsedHidden ? _vm.Tabs.FirstOrDefault(t => t.IsCollapsedHead && t.CollapsedMembers.Contains(selected)) ?? selected : selected) is var tab
                && Tabs.ItemContainerGenerator.ContainerFromItem(tab) is FrameworkElement container)
            {
                container.BringIntoView();
            }
        });
    }

    // ---- 自動タブ短縮: tabs that do not fit the strip are shortened (AppSettings.AutoShortenTabs) ----

    /// <summary>The numbers of the tab template (FolderTabStrip.xaml): keep them in step with it (TabContent's margin, Glyph and its margin, TitleText's margin, CloseButton, Tab's MinWidth / MaxWidth).</summary>
    private const double TabPadding = 10 + 4, GlyphGap = 7, TitleGap = 4, CloseWidth = 22, TabMinWidth = 76, TabMaxWidth = 200;

    /// <summary>The tab template's text (TitleText: 13 DIP; the shown tab's is SemiBold).</summary>
    private const double TitleFontSize = 13;

    /// <summary>Fewer tabs are shortened only once the room is this much more than they need (no back and forth while the window is resized).</summary>
    private const double AutoShortenHysteresis = 24;

    private bool _fitQueued;

    /// <summary>The tabs whose title and marks <see cref="OnTabPropertyChanged"/> follows (<see cref="WatchTabs"/>).</summary>
    private readonly HashSet<TabLayoutViewModel> _watched = [];

    /// <summary>
    /// Judges 自動タブ短縮 again once the layout is done. Asked for by whatever changes the tabs' widths or the
    /// room (a tab added, closed, renamed, shown, collapsed; the strip resized; the setting) — not on
    /// LayoutUpdated, which comes for every layout of the whole window. Several asks make one judgement.
    /// </summary>
    private void QueueFit()
    {
        if (_fitQueued)
        {
            return;
        }

        _fitQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _fitQueued = false;
            ApplyAutoShorten();
        });
    }

    /// <summary>Follows the tabs on the strip: the ones added are watched, the ones gone no longer.</summary>
    private void WatchTabs()
    {
        var tabs = _vm?.Tabs.ToHashSet() ?? [];
        foreach (var tab in _watched.Where(t => !tabs.Contains(t)).ToList())
        {
            tab.PropertyChanged -= OnTabPropertyChanged;
            _watched.Remove(tab);
        }

        foreach (var tab in tabs)
        {
            if (_watched.Add(tab))
            {
                tab.PropertyChanged += OnTabPropertyChanged;
            }
        }
    }

    /// <summary>
    /// What changes a tab's width as 自動タブ短縮 counts it: its name (an auto-shortened tab whose name changes
    /// may keep its width, so the strip's extent does not tell), and what makes it a tab that is not shortened.
    /// </summary>
    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TabLayoutViewModel.Title) or nameof(TabLayoutViewModel.IsSelected)
            or nameof(TabLayoutViewModel.IsOnScreen) or nameof(TabLayoutViewModel.IsShortened)
            or nameof(TabLayoutViewModel.IsCollapsedHead) or nameof(TabLayoutViewModel.IsCollapsedHidden)
            or nameof(TabLayoutViewModel.IsGroupStart) or nameof(TabLayoutViewModel.IsGroupEnd))
        {
            QueueFit();
        }
    }

    /// <summary>
    /// 自動タブ短縮: while the tabs do not fit, the tabs that are not on screen (not the shown one, nor the other
    /// tabs of the group on screen: switching panes in it must not move the strip), not shortened by hand and
    /// not in a collapsed group are shortened, the one that saves the most first, until the rest fits
    /// (<see cref="TabAutoShorten.Pick"/>). Neither the room nor the widths it counts depend on what is
    /// shortened now, so the answer does not flip back and forth; it waits while a drag runs (its end asks
    /// again). Off: no tab stays auto-shortened. Not saved.
    /// </summary>
    private void ApplyAutoShorten()
    {
        if (_vm is null || _moving || (_pressed is not null && Mouse.LeftButton == MouseButtonState.Pressed))
        {
            return; // a drag, or a press that may become one, keeps the widths (its end asks again)
        }

        var tabs = _vm.Tabs;
        if (!_vm.AutoShortenTabs)
        {
            foreach (var tab in tabs)
            {
                tab.IsAutoShortened = false;
            }

            return;
        }

        if (!IsLoaded || ActualWidth <= 0)
        {
            return; // laid out later: SizeChanged asks again
        }

        // The strip fills what the window leaves it; ◀ / ▶ are left out (they show only while the tabs do not fit).
        double room = ActualWidth
            - (BlankTab.IsVisible ? BlankTab.ActualWidth + BlankTab.Margin.Left + BlankTab.Margin.Right : 0)
            - (AddPaneButton.ActualWidth + AddPaneButton.Margin.Left + AddPaneButton.Margin.Right);
        double pixelsPerDip = System.Windows.Media.VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double glyph = TextWidth("\uE8B7", (System.Windows.Media.FontFamily)FindResource("Font.Icons"), FontWeights.Normal, pixelsPerDip); // Glyph (a folder)
        var fits = tabs.Select(tab => FitOf(tab, glyph, pixelsPerDip)).ToList();
        int before = tabs.Where((tab, i) => tab.IsAutoShortened && fits[i].CanShorten).Count();
        var picked = TabAutoShorten.Pick(fits, room, before, AutoShortenHysteresis);
        bool changed = false;
        for (int i = 0; i < tabs.Count; i++)
        {
            changed |= tabs[i].IsAutoShortened != picked[i];
            tabs[i].IsAutoShortened = picked[i];
        }

        if (changed)
        {
            RevealSelected(); // after the new widths are laid out: the shown tab stays in view
        }
    }

    /// <summary>
    /// A tab's width for <see cref="ApplyAutoShorten"/>, margins included. A tab that may be shortened: its whole
    /// and its shortened name measured with the template's numbers (not its element's width, which is the one of
    /// its state now). A collapsed group's item and a tab shortened by hand: their element's width (auto does not
    /// change them). The shown tab and the others on screen: their whole width (they are never auto-shortened).
    /// </summary>
    private TabFit FitOf(TabLayoutViewModel tab, double glyph, double pixelsPerDip)
    {
        if (tab.IsCollapsedHidden)
        {
            return new TabFit(0, 0, false); // no width: its group's item stands for it
        }

        if (tab.IsCollapsedHead || tab.IsShortened)
        {
            double now = EdgesOf(tab) is { } edges ? edges.Right - edges.Left : 0;
            return new TabFit(now, now, false);
        }

        double margin = (tab.IsGroupStart ? 4 : 0) + (tab.IsGroupEnd ? 5 : 1);
        var weight = tab.IsSelected ? FontWeights.SemiBold : FontWeights.Normal;
        double full = Math.Clamp(TabPadding + glyph + GlyphGap + TextWidth(tab.Title, FontFamily, weight, pixelsPerDip) + TitleGap + CloseWidth,
            TabMinWidth, TabMaxWidth) + margin;
        bool fixedWidth = tab.IsSelected || tab.IsOnScreen;
        if (fixedWidth)
        {
            return new TabFit(full, full, false);
        }

        // Shortened and not shown: no ×; short_tab_chars 0: the icon only (the glyph's gap is the title's).
        double shortened = Math.Min(TabMaxWidth, TabPadding + glyph
            + (TabLayoutViewModel.ShortLength > 0 ? GlyphGap + TextWidth(tab.ShortTitle, FontFamily, weight, pixelsPerDip) + TitleGap : TitleGap)) + margin;
        return new TabFit(full, Math.Min(full, shortened), true);
    }

    private static double TextWidth(string text, System.Windows.Media.FontFamily family, FontWeight weight, double pixelsPerDip) =>
        string.IsNullOrEmpty(text)
            ? 0
            : Math.Ceiling(new System.Windows.Media.FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new System.Windows.Media.Typeface(family, FontStyles.Normal, weight, FontStretches.Normal), TitleFontSize,
                System.Windows.Media.Brushes.Black, pixelsPerDip).WidthIncludingTrailingWhitespace);

    // ---- hover: a tab that is not shown is a cascade anchor (MainWindow) ----

    /// <summary>
    /// Where a press (left, middle, right, × too) on the strip left the pointer: until it moves the drag
    /// distance away, nothing opens. Closing or moving a tab slides another one under the still pointer
    /// (WPF raises MouseEnter on layout), and that tab's list must not pop up (as MainWindow._crumbQuiet).
    /// </summary>
    private Point? _quietAt;

    public event Action<FrameworkElement, TabLayoutViewModel>? TabEntered;

    /// <summary>A move with no button held; the position is in the strip's coordinates (they do not scroll with the tabs).</summary>
    public event Action<FrameworkElement, TabLayoutViewModel, Point>? TabMoved;

    public event Action<FrameworkElement>? TabLeft;

    /// <summary>The tabs moved under the pointer without it moving (scrolled; a tab added, closed or moved; a title changed width).</summary>
    public event Action? TabsShifted;

    private bool HoverAllowed(MouseEventArgs e)
    {
        if (_pressed is not null && !_moving && e.LeftButton == MouseButtonState.Released)
        {
            _pressed = null; // released outside the strip: no button up / lost capture reached Tabs
            QueueFit(); // the press held the auto-shortening's answer
        }

        if (_quietAt is { } at)
        {
            Point p = e.GetPosition(this);
            if (Math.Abs(p.X - at.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(p.Y - at.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return false;
            }

            _quietAt = null;
        }

        return _pressed is null && !_moving
            && e.LeftButton == MouseButtonState.Released
            && e.RightButton == MouseButtonState.Released
            && e.MiddleButton == MouseButtonState.Released;
    }

    private void OnTabEnter(object sender, MouseEventArgs e)
    {
        if (HoverAllowed(e) && sender is FrameworkElement { DataContext: TabLayoutViewModel tab } element)
        {
            TabEntered?.Invoke(element, tab);
        }
    }

    private void OnTabMove(object sender, MouseEventArgs e)
    {
        if (HoverAllowed(e) && sender is FrameworkElement { DataContext: TabLayoutViewModel tab } element)
        {
            TabMoved?.Invoke(element, tab, e.GetPosition(this));
        }
    }

    private void OnTabLeave(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            TabLeft?.Invoke(element);
        }
    }

    private static TabLayoutViewModel? TabAt(object? source) =>
        CardView.FindAncestor<ButtonBase>(source as DependencyObject) is null
            ? (source as FrameworkElement)?.DataContext as TabLayoutViewModel
            : null; // the × button handles its own clicks

    private void OnLeftDown(object sender, MouseButtonEventArgs e)
    {
        _quietAt = e.GetPosition(this); // before TabAt: a press on × too
        if (TabAt(e.OriginalSource) is not { } tab || _vm is null)
        {
            return;
        }

        e.Handled = true;
        _pressed = tab;
        _pressedAt = e.GetPosition(Tabs);
        _moving = false;
        _overPanes = false;
        Interacted?.Invoke();
        bool onBar = tab.IsGrouped && OnGroupHandle(e.OriginalSource);
        bool inCollapsed = InCollapsedItem(tab, e.OriginalSource);
        _pressOnBar = onBar;
        _pressOnName = inCollapsed && IsIn(e.OriginalSource, "Segment");
        // A collapsed group is one item: pressed anywhere, it drags the whole group (a click picks a tab on release).
        _groupDrag = onBar || inCollapsed;
        _shownAtPress = null;
        bool offScreen = !tab.IsOnScreen && !ReferenceEquals(tab, _vm.SelectedTab);
        if (_groupDrag)
        {
            _selectOnRelease = true;
        }
        else if (offScreen && _vm.Tabs.Contains(_vm.SelectedTab))
        {
            // Shown at the press, as a click expects (the time the button is held is not waited for).
            // What is on screen now is needed again if this becomes a drag down to the panes: a drop on
            // a pane or a snap layout lays it out with the dragged tab (OnMouseMove brings it back).
            _selectOnRelease = false;
            _shownAtPress = _vm.SelectedTab;
            _vm.SelectTabCommand.Execute(tab);
        }
        else if (offScreen)
        {
            // An empty pane is active (the tab would fill it), the blank page or no tab is on screen:
            // nothing to bring back to as it was, so the tab is shown on release, a click only.
            _selectOnRelease = true;
        }
        else
        {
            _selectOnRelease = false;
            _vm.SelectTabCommand.Execute(tab);
        }
    }

    /// <summary>
    /// Thickens the bar over the whole group of <paramref name="tab"/> (null: no group's bar), as one
    /// bar: each tab draws its own piece of it, so the pointer over one piece marks them all.
    /// </summary>
    private void UpdateHotGroup(TabLayoutViewModel? tab)
    {
        if (_vm is null)
        {
            return;
        }

        var block = tab is { IsGrouped: true } && _vm.StripBlocks().FirstOrDefault(b => b.Contains(tab)) is { } tabs ? tabs : [];
        foreach (var each in _vm.Tabs)
        {
            each.IsGroupBarHot = block.Contains(each);
        }
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        // The bar stays thick over the group dragged by it, whatever is under the pointer meanwhile.
        UpdateHotGroup(_groupDrag && _moving ? _pressed : OnGroupHandle(e.OriginalSource) ? TabAt(e.OriginalSource) : null);
        if (_pressed is not { } tab || _vm is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        Point p = e.GetPosition(Tabs);
        if (!_moving)
        {
            if (!FileDrag.IsDragGesture(p.X - _pressedAt.X, p.Y - _pressedAt.Y, SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance)
                || !Tabs.CaptureMouse())
            {
                return;
            }

            _moving = true; // after CaptureMouse: taking the capture resets the press state of a previous one
            _pressed = tab;
            StartGhost(tab);
        }

        _ghost?.MoveTo(Tabs.PointToScreen(p));
        if (_groupDrag)
        {
            MoveGroupTowards(tab, p.X); // along the strip only: a group is not dropped on a pane
            return;
        }

        // Below the strip: over the panes (the window marks the pane it would go in). Back on the strip: reordering again.
        bool overPanes = p.Y > Tabs.ActualHeight + DragOutMargin;
        if (overPanes)
        {
            if (_shownAtPress is { } before)
            {
                // The press showed the tab; the drop is on what was on screen then: it comes back
                // (kept built: MainWindow.BuildPanes), and the tab is shown on release, as before.
                _shownAtPress = null;
                _selectOnRelease = true;
                _vm.RestoreShown(before);
            }

            _overPanes = true;
            bool target = TabDraggedOverPanes?.Invoke(tab, Tabs.PointToScreen(p)) ?? false;
            Tabs.Cursor = target ? Cursors.Hand : Cursors.No;
            return;
        }

        EndOverPanes(tab);
        MoveTowards(tab, p.X);
    }

    /// <summary>The element pressed is (in) the bar over a pane group's tabs.</summary>
    private static bool OnGroupHandle(object? source)
    {
        for (var node = source as DependencyObject; node is not null and not ContentPresenter; node = System.Windows.Media.VisualTreeHelper.GetParent(node))
        {
            if (node is FrameworkElement { Name: "GroupHandle" })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The element pressed is (in) the element named <paramref name="name"/> of a tab's template, its inner
    /// templates too (the collapsed item's names: <see cref="OnGroupHandle"/> stops at the first ContentPresenter,
    /// so it cannot be used there); the walk ends at the tab's root.
    /// </summary>
    private static bool IsIn(object? source, string name)
    {
        for (var node = source as DependencyObject; node is not null; node = System.Windows.Media.VisualTreeHelper.GetParent(node))
        {
            if (node is FrameworkElement element)
            {
                if (element.Name == name)
                {
                    return true;
                }

                if (element.Name == "Tab")
                {
                    return false;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The press is on a collapsed group's item: <paramref name="tab"/> (from <see cref="TabAt"/>) is the item's
    /// tab, or the tab of the name pressed (another tab of the group, not on the strip itself).
    /// </summary>
    private static bool InCollapsedItem(TabLayoutViewModel tab, object? source) =>
        tab.IsCollapsedHead || tab.IsCollapsedHidden || IsIn(source, "CollapsedPanel");

    /// <summary>The see-through picture of the dragged tab (or of the whole group for a drag by its bar).</summary>
    private void StartGhost(TabLayoutViewModel tab)
    {
        EndDragVisuals();
        var block = _groupDrag && _vm?.StripBlocks().FirstOrDefault(b => b.Contains(tab)) is { } tabs ? tabs : [tab];
        if (EdgesOf(block[0]) is { } first && EdgesOf(block[^1]) is { } last)
        {
            _ghost = DragGhost.Start(Tabs, new Rect(first.Left, 0, Math.Max(0, last.Right - first.Left), Tabs.ActualHeight), _pressedAt);
        }

        if (_groupDrag)
        {
            Tabs.Cursor = Cursors.SizeAll;
        }
    }

    private void EndDragVisuals()
    {
        _ghost?.End();
        _ghost = null;
        if (_groupDrag)
        {
            Tabs.ClearValue(CursorProperty);
        }
    }

    /// <summary>
    /// A group dragged by its bar moves past the block beside it (a tab, or another group as a whole)
    /// once the pointer is past that block's middle, as a single tab does.
    /// </summary>
    private void MoveGroupTowards(TabLayoutViewModel tab, double x)
    {
        if (_vm is null)
        {
            return;
        }

        for (int guard = 0; guard < 64; guard++)
        {
            var blocks = _vm.StripBlocks();
            int at = -1;
            for (int i = 0; i < blocks.Count && at < 0; i++)
            {
                at = blocks[i].Contains(tab) ? i : -1;
            }

            if (at < 0)
            {
                return;
            }

            bool right = at + 1 < blocks.Count && MiddleOf(blocks[at + 1]) is { } r && x > r;
            bool left = !right && at > 0 && MiddleOf(blocks[at - 1]) is { } l && x < l;
            if (!(right || left) || !_vm.MoveGroupBlock(tab, right))
            {
                return;
            }

            Tabs.UpdateLayout(); // the next move is judged against the new positions
        }
    }

    /// <summary>Horizontal middle of a block of tabs, in the strip's coordinates (null: not realized).</summary>
    private double? MiddleOf(IReadOnlyList<TabLayoutViewModel> block) =>
        EdgesOf(block[0]) is { } first && EdgesOf(block[^1]) is { } last ? (first.Left + last.Right) / 2 : null;

    /// <summary>How far below the strip a dragged tab is still over it (DIP).</summary>
    private const double DragOutMargin = 8;

    /// <summary>
    /// The pointer is over the panes while a tab is dragged (in screen coordinates): the window marks
    /// the pane the tab would go in; true when there is one. Null: the pointer left the panes (back on
    /// the strip, or the drag ended): the mark goes.
    /// </summary>
    public event Func<TabLayoutViewModel, Point?, bool>? TabDraggedOverPanes;

    /// <summary>A dragged tab was released over the panes (screen coordinates): true when a pane took it.</summary>
    public event Func<TabLayoutViewModel, Point, bool>? TabDroppedOnPanes;

    private void EndOverPanes(TabLayoutViewModel tab)
    {
        if (_overPanes)
        {
            _overPanes = false;
            Tabs.ClearValue(CursorProperty);
            TabDraggedOverPanes?.Invoke(tab, null);
        }
    }

    /// <summary>
    /// Swaps the dragged tab with a neighbour once the pointer is past that neighbour's middle
    /// (so tabs of different widths do not flip back and forth).
    /// </summary>
    private void MoveTowards(TabLayoutViewModel tab, double x)
    {
        if (_vm is null)
        {
            return;
        }

        var tabs = _vm.Tabs;
        int from = tabs.IndexOf(tab);
        if (from < 0)
        {
            return;
        }

        int to = from;
        while (to + 1 < tabs.Count && MiddleOf(tabs[to + 1]) is { } right && x > right)
        {
            to++;
        }

        if (to == from)
        {
            while (to - 1 >= 0 && MiddleOf(tabs[to - 1]) is { } left && x < left)
            {
                to--;
            }
        }

        if (to != from)
        {
            _vm.MoveTab(tab, to);
            Tabs.UpdateLayout(); // the next move is judged against the new positions
        }
    }

    /// <summary>Horizontal middle of a tab, in the strip's coordinates (null: not realized).</summary>
    private double? MiddleOf(TabLayoutViewModel tab) =>
        Tabs.ItemContainerGenerator.ContainerFromItem(tab) is FrameworkElement container
            ? container.TranslatePoint(new Point(container.ActualWidth / 2, 0), Tabs).X
            : null;

    private void EndPress(MouseButtonEventArgs e)
    {
        bool moving = _moving;
        bool select = _selectOnRelease;
        bool group = _groupDrag;
        bool onBar = _pressOnBar;
        bool onName = _pressOnName;
        var tab = _pressed;
        _pressOnBar = _pressOnName = false;
        _moving = false; // before the capture goes: LostMouseCapture must not end the drag a second time
        _pressed = null;
        _selectOnRelease = false;
        _shownAtPress = null;
        EndDragVisuals();
        _groupDrag = false;
        UpdateHotGroup(null); // the next move marks the bar under the pointer again
        QueueFit(); // a drag held the widths; a click may have shown another tab or collapsed a group
        if (tab is null || _vm is null)
        {
            return;
        }

        if (moving && group)
        {
            Tabs.ReleaseMouseCapture();
            _vm.CommitGroupMove();
            RevealSelected();
            return;
        }

        if (!moving)
        {
            if (group && onBar)
            {
                // A click on a group's bar collapses or expands it (the tab is not picked, the screen stays).
                _vm.ToggleGroupCollapsed(tab);
                RevealSelected();
            }
            else if (select)
            {
                // On a collapsed group's item: a name shows its tab, the rest of the item the group (its active pane stays).
                if (group && !onName && InCollapsedItem(tab, null))
                {
                    _ = _vm.ShowCollapsedGroupAsync(tab);
                }
                else
                {
                    _vm.SelectTabCommand.Execute(tab);
                }
            }

            // A click on a tab cut off at an edge of the strip (its × too) brings it fully into view: also the
            // tab shown already, and the one shown at the press (RevealSelected waits while the button is held).
            if (!(group && onBar))
            {
                RevealSelected();
            }

            return;
        }

        bool overPanes = _overPanes;
        Point at = Tabs.PointToScreen(e.GetPosition(Tabs));
        Tabs.ReleaseMouseCapture();
        if (overPanes)
        {
            // The drop first, while the window still shows what the drag was over: ending the drag over
            // the panes first would close the snap bar, and committing the strip's moves first could take
            // the tab out of its group and change the screen under the drop. A drop that lands lays the
            // panes and the strip out itself; one that does not leaves the strip's moves to CommitTabMove.
            bool dropped = TabDroppedOnPanes?.Invoke(tab, at) ?? false;
            EndOverPanes(tab);
            if (!dropped)
            {
                _vm.CommitTabMove(tab);
            }

            return;
        }

        EndOverPanes(tab);
        _vm.CommitTabMove(tab); // the moves on the strip stand

        if (select && _vm.Tabs.Contains(tab))
        {
            _vm.SelectTabCommand.Execute(tab);
        }

        RevealSelected();
    }

    /// <summary>
    /// Middle click closes the tab under the pointer. Not on a collapsed group's item (TabAt gives the name's
    /// tab there: which tab would close is unclear; the menu closes the group).
    /// </summary>
    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _quietAt = e.GetPosition(this);
        if (e.ChangedButton == MouseButton.Middle && TabAt(e.OriginalSource) is { } tab && _vm is not null)
        {
            e.Handled = true;
            if (InCollapsedItem(tab, e.OriginalSource))
            {
                return;
            }

            Interacted?.Invoke();
            _vm.CloseTabCommand.Execute(tab);
        }
    }

    private void OnRightUp(object sender, MouseButtonEventArgs e)
    {
        _quietAt = e.GetPosition(this);
        if (TabAt(e.OriginalSource) is not { } tab || _vm is not { } vm || e.OriginalSource is not UIElement target)
        {
            return;
        }

        e.Handled = true;
        Interacted?.Invoke();
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.MousePoint };

        // As Explorer's tab menu: タブの複製 first. A fixed tab at its list cannot be copied (it exists once).
        var duplicate = new MenuItem { Header = "タブを複製", IsEnabled = MainViewModel.CanDuplicate(tab) };
        duplicate.Click += (_, _) => _ = vm.DuplicateTabAsync(tab);
        menu.Items.Add(duplicate);

        // 短縮表示: the name cut to 短縮タブに表示する文字数 (the tooltip keeps the full path).
        var shorten = new MenuItem { Header = tab.IsShortened ? "短縮表示を解除" : "タブを短縮表示" };
        shorten.Click += (_, _) => vm.ToggleTabShortened(tab);
        menu.Items.Add(shorten);

        // Panes: any tab splits (it is shown first; the new pane is empty); a tab goes into the active
        // pane of the group (the one on screen, else the one shown last); a tab of the group on screen
        // can leave it (the tab stays on the strip).
        menu.Items.Add(new Separator());
        bool canSplit = vm.CanSplitTab(tab);
        var columns = new MenuItem { Header = "左右に分割", IsEnabled = canSplit, InputGestureText = ShortcutCatalog.MainKeysOf(ShortcutId.SplitColumns) };
        columns.Click += (_, _) => _ = vm.SplitTabAsync(tab, SplitAxis.Columns);
        menu.Items.Add(columns);
        var rows = new MenuItem { Header = "上下に分割", IsEnabled = canSplit, InputGestureText = ShortcutCatalog.MainKeysOf(ShortcutId.SplitRows) };
        rows.Click += (_, _) => _ = vm.SplitTabAsync(tab, SplitAxis.Rows);
        menu.Items.Add(rows);
        var putIn = new MenuItem { Header = "選択中のペインに入れる", IsEnabled = vm.CanPutInActivePane(tab) };
        putIn.Click += (_, _) => _ = vm.PutInActivePaneAsync(tab);
        menu.Items.Add(putIn);
        if (tab.IsOnScreen)
        {
            var closePane = new MenuItem { Header = "ペインを閉じる" };
            closePane.Click += (_, _) => vm.ClosePane(tab.ActivePane);
            menu.Items.Add(closePane);
        }

        menu.Items.Add(new Separator());
        var close = new MenuItem { Header = "タブを閉じる" };
        close.Click += (_, _) => vm.CloseTabCommand.Execute(tab);
        menu.Items.Add(close);
        var others = new MenuItem { Header = "ほかのタブを閉じる", IsEnabled = vm.Tabs.Count > 1 };
        others.Click += (_, _) => _ = vm.CloseOtherTabsAsync(tab);
        menu.Items.Add(others);
        var right = new MenuItem { Header = "右側のタブを閉じる", IsEnabled = vm.HasTabsRightOf(tab) };
        right.Click += (_, _) => _ = vm.CloseTabsRightOfAsync(tab);
        menu.Items.Add(right);
        if (vm.IsInGroup(tab))
        {
            // As a click on the group's bar (which is narrow).
            var collapse = new MenuItem { Header = vm.IsGroupCollapsed(tab) ? "グループを展開" : "グループを折りたたむ" };
            collapse.Click += (_, _) =>
            {
                vm.ToggleGroupCollapsed(tab);
                RevealSelected();
            };
            menu.Items.Add(collapse);
            var closeGroup = new MenuItem { Header = "現在のグループを閉じる" };
            closeGroup.Click += (_, _) => _ = vm.CloseGroupOfAsync(tab);
            menu.Items.Add(closeGroup);
        }

        menu.Items.Add(new Separator());

        // The key acts on the last closed tab whatever tab was right-clicked: its keys belong here.
        var reopen = new MenuItem
        {
            Header = "閉じたタブを開き直す",
            IsEnabled = vm.CanReopenClosedTab,
            InputGestureText = ShortcutCatalog.MainKeysOf(ShortcutId.ReopenTab),
        };
        reopen.Click += (_, _) => vm.ReopenClosedTabCommand.Execute(null);
        menu.Items.Add(reopen);
        menu.IsOpen = true;
    }
}
