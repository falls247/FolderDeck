using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FolderDeck.Core.Layout;
using FolderDeck.Core.Listing;
using FolderDeck.Core.Transfer;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

/// <summary>Preview popup content: name, size · date, and a picture, the first lines of the file, or a sheet's first cells.</summary>
public partial class PreviewView : UserControl
{
    /// <summary>Transparent margin around the visible card (room for the shadow), in DIP.</summary>
    public const double ShadowMargin = 16;

    /// <summary>Card padding (10 each side) + border (1 each side), in DIP.</summary>
    private const double CardChrome = 20 + 2;

    /// <summary>Sheet cells are cut (with "…") past this width.</summary>
    public const double CellMaxWidth = 90;

    private PreviewSize _size = PreviewSize.Medium;

    /// <summary>
    /// The card's size (setting プレビューの大きさ), set once when the preview is made; the XAML holds the
    /// Medium values. Sets the card width and the most height of the picture and the text / table area.
    /// </summary>
    public PreviewSize Size
    {
        get => _size;
        set
        {
            _size = value;
            _cardWidth = PreviewSizes.CardWidth(value);
            _bodyMaxHeight = PreviewSizes.BodyMaxHeight(value);
            ApplySize();
            ResizeGrip.Visibility = value == PreviewSize.Free ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private double _cardWidth = 320;
    private double _bodyMaxHeight = 420;

    /// <summary>The フリー size (<see cref="PreviewSizes.FreeWidth"/> / <see cref="PreviewSizes.FreeHeight"/>): set after <see cref="Size"/>, and while the corner is dragged.</summary>
    public void SetFreeSize(double width, double bodyMaxHeight)
    {
        _cardWidth = width;
        _bodyMaxHeight = bodyMaxHeight;
        ApplySize();
    }

    private void ApplySize()
    {
        Root.Width = CardWidth;
        Picture.MaxHeight = BodyMaxHeight;
        Document.MaxHeight = BodyMaxHeight;
        LinesClip.MaxHeight = BodyMaxHeight;
        MarkdownClip.MaxHeight = BodyMaxHeight;
        SearchStatusText.MaxWidth = SearchStatusMaxWidth;
        FitPictureFrame();
        if (IsVideoShown)
        {
            FitVideo(); // フリー: the corner is dragged
        }
    }

    /// <summary>
    /// フリー with a picture shown: the picture area is the dragged size itself (the card's inner width ×
    /// <see cref="BodyMaxHeight"/>), and the picture fits inside it keeping its aspect ratio, centred, also
    /// grown past its pixels. Otherwise the area is as tall as the fitted picture, which kept a wide
    /// picture's preview from growing downwards. The other sizes keep their picture-sized area.
    /// </summary>
    private void FitPictureFrame()
    {
        bool free = _size == PreviewSize.Free && Picture.Source is not null;
        double width = free ? ImageWidth : double.NaN;
        double height = free ? BodyMaxHeight : double.NaN;
        if (!SameLength(PictureFrame.Width, width) || !SameLength(PictureFrame.Height, height))
        {
            PictureFrame.Width = width;
            PictureFrame.Height = height;
        }

        Picture.StretchDirection = free ? StretchDirection.Both : StretchDirection.DownOnly;
        Picture.VerticalAlignment = free ? VerticalAlignment.Center : VerticalAlignment.Top;
    }

    private static bool SameLength(double a, double b) => (double.IsNaN(a) && double.IsNaN(b)) || Math.Abs(a - b) < 0.01;

    /// <summary>
    /// Most width of the count and message beside the search box: the card width less 136 (card
    /// padding, the frame, and the box's least width), up to 220. Medium: 184, room for
    /// "99999/99999+ 末尾から検索しました"; small: 104, where a long message ends in "…".
    /// </summary>
    private double SearchStatusMaxWidth => Math.Min(220, CardWidth - 136);

    /// <summary>Visible card width (DIP, without <see cref="ShadowMargin"/>).</summary>
    public double CardWidth => _cardWidth;

    /// <summary>Width available to the picture: card width − padding − border.</summary>
    public double ImageWidth => CardWidth - CardChrome;

    /// <summary>The wrap width of a rendered Markdown file: the picture's width less room for the vertical scroll bar.</summary>
    public double MarkdownWidth => ImageWidth - 14;

    /// <summary>Most height of the picture / text / table area (DIP).</summary>
    public double BodyMaxHeight => _bodyMaxHeight;

    public static readonly DependencyProperty IsOverflowingProperty =
        DependencyProperty.Register(nameof(IsOverflowing), typeof(bool), typeof(PreviewView), new PropertyMetadata(false));

    private bool _pressed;
    private Point _pressedAt;

    /// <summary>The text lines scroll (<see cref="BeginReading"/>).</summary>
    private bool _reading;

    /// <summary>Held by F3 (<see cref="BeginHold"/>): the keys and a press on the lines belong to the search.</summary>
    private bool _held;

    /// <summary>The frame grew by the search row once (<see cref="BeginHold"/>); it keeps that height after.</summary>
    private bool _searchRoom;

    /// <summary>The message beside the search box without the count (<see cref="SetSearchStatus"/>).</summary>
    private string _searchMessage = string.Empty;

    /// <summary>The search box, only while it is open (<see cref="OpenSearch"/>): in the tree only then (overview §7).</summary>
    private TextBox? _searchBox;

    /// <summary>The search row over the lines: SearchRow's height and gap below it (PreviewView.xaml).</summary>
    private const double SearchRowHeight = 26 + 4;

    public PreviewView()
    {
        InitializeComponent();
        PictureFrame.PreviewMouseWheel += OnPictureWheel;
        PictureFrame.MouseLeftButtonDown += OnPicturePress; // before Card's: a press on a zoomed picture moves it
        PictureFrame.MouseMove += OnPictureMove;
        PictureFrame.MouseLeftButtonUp += OnPictureRelease;
        PictureFrame.LostMouseCapture += (_, _) => _panning = false;
        Picture.SizeChanged += (_, _) =>
        {
            ResetZoom(); // another picture (a larger one arrived): back to the whole of it
            FitPictureFrame(); // the first picture arrived: フリー gives it the whole dragged area
        };
        MarkdownClip.PreviewMouseWheel += OnMarkdownWheel;
        MarkdownFrame.MouseLeftButtonDown += OnMarkdownPress; // before Card's: a press on a zoomed page pans it
        MarkdownFrame.MouseMove += OnMarkdownMove;
        MarkdownFrame.MouseLeftButtonUp += OnMarkdownRelease;
        MarkdownFrame.LostMouseCapture += (_, _) => _markdownPanning = false;
        MarkdownClip.ScrollChanged += (_, e) => e.Handled = true; // its own scrolling: not the card's
        Loaded += (_, _) => AttachWheelHooks();
        Unloaded += (_, _) => DetachWheelHooks();
        AddHandler(MouseWheelEvent, new MouseWheelEventHandler((_, e) => e.Handled = true), handledEventsToo: true);
        Card.MouseLeftButtonDown += (_, e) =>
        {
            if (_held && RenameEditor.IsWithin(e.OriginalSource as DependencyObject, LinesClip) && !IsOnScrollBar(e.OriginalSource))
            {
                // held: a press on the lines goes back to the search box (the title and the info line still open the file)
                _pressed = false;
                e.Handled = true;
                SearchRequested?.Invoke(this);
                return;
            }

            if (OnVideoPress(e))
            {
                return; // a shown video: its picture pauses / opens on a double click, its bar is its own (PreviewView.Video.cs)
            }

            // a double click must not open twice; a press on the lines' scroll bar only scrolls
            _pressed = e.ClickCount == 1 && !IsOnScrollBar(e.OriginalSource);
            _pressedAt = e.GetPosition(Card);
        };
        Card.PreviewKeyDown += OnHeldKeyDown;
        Card.MouseLeftButtonUp += (_, e) =>
        {
            if (OnVideoRelease())
            {
                e.Handled = true; // the video's click: paused or played, not opened
                return;
            }

            if (_pressed)
            {
                e.Handled = true;
                _pressed = false;
                Clicked?.Invoke(this);
            }
        };
        Card.MouseMove += (_, e) => TryStartDrag(e);
        ResizeGrip.MouseLeftButtonDown += OnResizePress;
        ResizeGrip.MouseMove += OnResizeMove;
        ResizeGrip.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            EndResize();
        };
        ResizeGrip.LostMouseCapture += (_, _) => EndResize();
        Card.MouseLeave += (_, e) =>
        {
            TryStartDrag(e); // left the card with the button held: that is a drag too
            _pressed = false;
        };
        Card.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            ContextMenuRequested?.Invoke(this);
        };

        // The text / table area only clips: no wheel scrolling, and its size changes stay here.
        Document.PreviewMouseWheel += (_, e) => e.Handled = true;
        Document.ScrollChanged += (_, e) =>
        {
            e.Handled = true;
            IsOverflowing = e.ExtentHeight > e.ViewportHeight + 0.5;
        };

        // The text lines clip the same way until reading on; then the wheel scrolls the lines (their
        // own scroll viewer takes it), and nearing their end asks for more.
        LinesClip.PreviewMouseWheel += OnLinesWheel;
        LinesClip.ScrollChanged += (_, e) =>
        {
            e.Handled = true;
            IsOverflowing = e.ExtentHeight > e.ViewportHeight + 0.5;
        };
        LinesList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            e.Handled = true; // the lines' own scrolling: not LinesClip's
            if (_reading && e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - (NearEndScreens * e.ViewportHeight))
            {
                NearEnd?.Invoke(this);
            }
        }));
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is PreviewViewModel old)
            {
                old.PropertyChanged -= OnModelPropertyChanged;
            }

            if (e.NewValue is PreviewViewModel model)
            {
                model.PropertyChanged += OnModelPropertyChanged;
                BuildTable(model.Sheet);
            }
        };
    }

    /// <summary>Left click: open the file, like clicking its row.</summary>
    public event Action<PreviewView>? Clicked;

    public event Action<PreviewView>? ContextMenuRequested;

    /// <summary>
    /// The card was pressed and the pointer moved past the system drag distance: drag the previewed
    /// file out to other apps. The press no longer counts as a click.
    /// </summary>
    public event Action<PreviewView>? DragRequested;

    /// <summary>While reading on: the lines were scrolled to within <see cref="NearEndScreens"/> screens of their end.</summary>
    public event Action<PreviewView>? NearEnd;

    /// <summary>How close (in heights of the shown lines) to the end of the lines asks for more.</summary>
    private const double NearEndScreens = 2;

    /// <summary>Held: the text in the search box changed (typed, pasted, an IME's commit or composition).</summary>
    public event Action<string>? SearchChanged;

    /// <summary>Held: Enter / F3 in the search box, true with Shift (the previous match).</summary>
    public event Action<bool>? SearchStepRequested;

    /// <summary>Held: F3 or a press on the lines with the search box closed (it opens again), or a press on the lines (the box takes the keys again).</summary>
    public event Action<PreviewView>? SearchRequested;

    /// <summary>Held: Esc closed the search box (the hold stays; the keys stay in the card).</summary>
    public event Action? SearchClosed;

    /// <summary>Held: Esc with the search box closed: the hold ends and the preview closes.</summary>
    public event Action? HoldReleaseRequested;

    /// <summary>Held: Alt + F4 in the preview, which means the main window's.</summary>
    public event Action? CloseWindowRequested;

    /// <summary>The search box is open (<see cref="OpenSearch"/>).</summary>
    public bool IsSearchOpen => _searchBox is not null;

    /// <summary>What the search says beside its box (wrapped around, not found, reading on); the count before it stays.</summary>
    public string SearchStatus
    {
        set => SetSearchStatus(SearchCountRun.Text, value);
    }

    /// <summary>
    /// Beside the search box: <paramref name="count"/> ("3/12", empty for none) and then
    /// <paramref name="message"/>, a space between them when both are there. The two runs stay in
    /// the text block: setting its Text would replace them.
    /// </summary>
    public void SetSearchStatus(string count, string message)
    {
        _searchMessage = message;
        SearchCountRun.Text = count;
        SearchMessageRun.Text = count.Length > 0 && message.Length > 0 ? " " + message : message;
    }

    /// <summary>The count beside the search box ("3/12"; empty for none).</summary>
    public string SearchCount => SearchCountRun.Text;

    /// <summary>Puts <paramref name="count"/> beside the search box; the message after it stays.</summary>
    public void SetSearchCount(string count) => SetSearchStatus(count, _searchMessage);

    /// <summary>
    /// F3 held the preview (after <see cref="BeginReading"/>, which fixed the frame's height): the
    /// keys and a press on the lines go to the search from now on. The frame grows once by the search
    /// row, up to the most the lines may take, so the row never hides the lines of a short file; at
    /// the most, the lines give the row their room instead. Done before the box takes the keyboard
    /// (CascadeController places the card at its new size first).
    /// </summary>
    public void BeginHold()
    {
        _held = true;
        Card.Focusable = true; // the keys (Esc, F3) still reach the card after the box closes
        Card.FocusVisualStyle = null; // no dotted frame round the card when the keys come back to it
        if (!_searchRoom && !double.IsNaN(LinesFrame.Height))
        {
            _searchRoom = true;
            LinesFrame.Height = Math.Max(LinesFrame.Height, Math.Min(LinesFrame.Height + SearchRowHeight, LinesClip.MaxHeight - LinesFrame.Margin.Top - LinesFrame.Margin.Bottom));
        }
    }

    /// <summary>The hold ended: the search box goes, and the card no longer takes the keyboard.</summary>
    public void EndHold()
    {
        _held = false;
        CloseSearch();
        Card.Focusable = false;
    }

    /// <summary>
    /// Opens the search box over the lines with <paramref name="text"/> selected (the query of the
    /// last search). It is created here and taken out of the tree again by <see cref="CloseSearch"/>:
    /// an input box left in the layout keeps talking to the IME (overview §7). It takes the keyboard
    /// only once laid out (<see cref="FocusSearch"/>, called by CascadeController).
    /// </summary>
    public void OpenSearch(string text)
    {
        if (_searchBox is null)
        {
            var box = new TextBox
            {
                MaxLength = TextPreview.MaxLineChars, // a line shows at most this many characters
                FontSize = 12,
                Padding = new Thickness(6, 1, 6, 1),
                Tag = "プレビュー内を検索",
            };
            box.SetResourceReference(StyleProperty, "Input");
            box.SetResourceReference(BackgroundProperty, "Overlay.Hover");
            box.SetResourceReference(ForegroundProperty, "Overlay.Text");
            box.SetResourceReference(TextBox.CaretBrushProperty, "Overlay.Text");
            box.SetResourceReference(BorderBrushProperty, "Overlay.Divider");
            AutomationProperties.SetName(box, "プレビュー内を検索");
            box.TextChanged += OnSearchTextChanged;
            _searchBox = box;
            SearchSlot.Child = box;
            SearchRow.Visibility = Visibility.Visible;
        }

        _searchBox.TextChanged -= OnSearchTextChanged;
        _searchBox.Text = text;
        _searchBox.SelectAll();
        _searchBox.TextChanged += OnSearchTextChanged;
    }

    /// <summary>Gives the keyboard to the search box (or, closed, to the card); false when it did not take it.</summary>
    public bool FocusSearch()
    {
        UIElement target = _searchBox ?? (UIElement)Card;
        target.Focus();
        return target.IsKeyboardFocusWithin;
    }

    /// <summary>Takes the search box out of the tree (the row collapses; the frame keeps its height).</summary>
    public void CloseSearch()
    {
        if (_searchBox is not { } box)
        {
            return;
        }

        if (box.IsKeyboardFocusWithin && _held)
        {
            Card.Focus(); // the keys stay in the preview (Esc again ends the hold)
        }

        box.TextChanged -= OnSearchTextChanged;
        _searchBox = null;
        SearchSlot.Child = null;
        SearchRow.Visibility = Visibility.Collapsed;
        SetSearchStatus(string.Empty, string.Empty);
    }

    /// <summary>Scrolls the lines so that line <paramref name="index"/> shows (the current match's).</summary>
    public void ScrollToLine(int index)
    {
        if (FindChild<VirtualizingStackPanel>(LinesList) is { } panel && index >= 0 && index < LinesList.Items.Count)
        {
            panel.BringIndexIntoViewPublic(index);
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox box)
        {
            SearchChanged?.Invoke(box.Text);
        }
    }

    /// <summary>
    /// The keys of a held preview, in the box and on the card (RenameEditor's pattern: an IME's keys
    /// come as ImeProcessed and are left to it; a held Esc ends one step, not two).
    /// </summary>
    private void OnHeldKeyDown(object sender, KeyEventArgs e)
    {
        if (!_held)
        {
            return;
        }

        bool shift = (e.KeyboardDevice.Modifiers & ModifierKeys.Shift) != 0;
        switch (e.Key)
        {
            case Key.Escape when e.IsRepeat:
                e.Handled = true;
                break;
            case Key.Escape:
                e.Handled = true;
                if (_searchBox is not null)
                {
                    CloseSearch();
                    SearchClosed?.Invoke();
                }
                else
                {
                    HoldReleaseRequested?.Invoke();
                }

                break;
            case Key.Enter or Key.F3 when _searchBox is not null:
                e.Handled = true;
                SearchStepRequested?.Invoke(shift);
                break;
            case Key.Enter or Key.F3:
                e.Handled = true;
                SearchRequested?.Invoke(this);
                break;
            case Key.Up or Key.Down or Key.PageUp or Key.PageDown:
                e.Handled = true;
                ScrollLines(e.Key);
                break;
            case Key.Tab:
                e.Handled = true; // no focus moves out of the preview
                break;
            case Key.System when e.SystemKey == Key.F4:
                e.Handled = true;
                CloseWindowRequested?.Invoke();
                break;
        }
    }

    private void ScrollLines(Key key)
    {
        if (LinesList.Template?.FindName("PART_Scroll", LinesList) is not ScrollViewer scroll)
        {
            return;
        }

        switch (key)
        {
            case Key.Up:
                scroll.LineUp();
                break;
            case Key.Down:
                scroll.LineDown();
                break;
            case Key.PageUp:
                scroll.PageUp();
                break;
            default:
                scroll.PageDown();
                break;
        }
    }

    private static T? FindChild<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found)
            {
                return found;
            }

            if (FindChild<T>(child) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    /// <summary>
    /// The text starts reading on: its frame keeps the height it shows now (so the card neither grows
    /// nor moves; the footer line already shows), and the lines scroll inside it. Once per preview.
    /// </summary>
    public void BeginReading()
    {
        if (_reading)
        {
            return;
        }

        _reading = true;
        double shown = LinesClip.ActualHeight - LinesFrame.Margin.Top - LinesFrame.Margin.Bottom;
        LinesFrame.Height = Math.Max(0, Math.Min(LinesFrame.ActualHeight, shown));
    }

    /// <summary>
    /// The wheel over the text lines: Ctrl + wheel changes their font size (<see cref="SetLinesZoom"/>);
    /// Shift + wheel scrolls long lines sideways (always); the plain wheel scrolls them up and down once
    /// reading on (their own scroll viewer takes it), and before that does nothing.
    /// </summary>
    private void OnLinesWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            double to = ZoomSteps.Next(_linesZoom, e.Delta > 0, LinesMinZoom, LinesMaxZoom);
            if (Math.Abs(to - _linesZoom) > 0.0001)
            {
                SetLinesZoom(to);
            }

            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && LinesList.Template?.FindName("PART_Scroll", LinesList) is ScrollViewer scroll)
        {
            e.Handled = true;
            scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - (e.Delta * LinesWheelPixels / 120.0));
            return;
        }

        e.Handled = !_reading;
    }

    /// <summary>One Shift + wheel notch scrolls the lines sideways this far (DIP).</summary>
    private const double LinesWheelPixels = 60;

    // ---- the horizontal wheel (tilt wheel, touchpad) --------------------------------------------

    private const int WM_MOUSEHWHEEL = 0x020E;

    /// <summary>The windows hooked by <see cref="AttachWheelHooks"/>: the popup's own and the main window's.</summary>
    private readonly List<System.Windows.Interop.HwndSource> _wheelSources = [];

    /// <summary>
    /// WPF has no event for the horizontal wheel: the window procedure gets WM_MOUSEHWHEEL. It goes to the
    /// window under the pointer (the popup) or, with Windows' "scroll inactive windows" off, to the focused
    /// one (the main window), so both are hooked; the pointer's position decides (as FolderTabStrip does).
    /// </summary>
    private void AttachWheelHooks()
    {
        DetachWheelHooks();
        foreach (var visual in new Visual?[] { this, Application.Current?.MainWindow })
        {
            if (visual is not null && PresentationSource.FromVisual(visual) is System.Windows.Interop.HwndSource source
                && !source.IsDisposed && !_wheelSources.Contains(source))
            {
                source.AddHook(OnWindowMessage);
                _wheelSources.Add(source);
            }
        }
    }

    private void DetachWheelHooks()
    {
        foreach (var source in _wheelSources)
        {
            if (!source.IsDisposed)
            {
                source.RemoveHook(OnWindowMessage);
            }
        }

        _wheelSources.Clear();
    }

    private nint OnWindowMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg != WM_MOUSEHWHEEL || !IsVisible || handled)
        {
            return 0;
        }

        // lParam: the pointer in screen coordinates (physical pixels); wParam's high word: the distance,
        // positive when tilted to the right (the content moves to show what is on the right).
        var screen = new Point((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
        if (HorizontalScrollerAt(screen) is not { } scroll)
        {
            return 0;
        }

        double pixels = ReferenceEquals(scroll, MarkdownClip) ? MarkdownWheelPixels : LinesWheelPixels;
        scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset + ((short)((wParam >> 16) & 0xFFFF) * pixels / 120.0));
        handled = true;
        return 1; // TRUE, as browsers do: some mouse drivers keep repeating the tilt only for a window that answers TRUE
    }

    /// <summary>
    /// What the horizontal wheel at <paramref name="screen"/> scrolls, as Shift + wheel does there: the text
    /// lines (<see cref="OnLinesWheel"/>) or the Markdown page (<see cref="OnMarkdownWheel"/>); null elsewhere
    /// or when it has nothing to scroll sideways.
    /// </summary>
    private ScrollViewer? HorizontalScrollerAt(Point screen)
    {
        if (MarkdownHost.Content is not null && Contains(MarkdownClip, screen) && MarkdownClip.ScrollableWidth > 0)
        {
            return MarkdownClip;
        }

        return Contains(LinesClip, screen) && LinesList.Template?.FindName("PART_Scroll", LinesList) is ScrollViewer lines
            && lines.ScrollableWidth > 0 ? lines : null;

        static bool Contains(FrameworkElement element, Point screen)
        {
            if (!element.IsVisible || PresentationSource.FromVisual(element) is null)
            {
                return false;
            }

            Point p = element.PointFromScreen(screen);
            return p.X >= 0 && p.Y >= 0 && p.X <= element.ActualWidth && p.Y <= element.ActualHeight;
        }
    }

    /// <summary>The lines' font size at 100 % (as in the XAML).</summary>
    private const double LinesFontSize = 11.5;

    /// <summary>Zoom range of the text lines (font size × this).</summary>
    private const double LinesMinZoom = 0.5;

    private const double LinesMaxZoom = 3;

    private double _linesZoom = 1;

    /// <summary>
    /// Sets the text lines' font size to <paramref name="scale"/> × <see cref="LinesFontSize"/>. The frame is
    /// fixed first (<see cref="BeginReading"/>), so the card neither grows nor moves; what no longer fits
    /// scrolls (the vertical bar shows from here on, the horizontal one as before when a line is too long).
    /// The zoom lasts as long as this preview.
    /// </summary>
    private void SetLinesZoom(double scale)
    {
        BeginReading();
        LinesList.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        _linesZoom = scale;
        LinesList.FontSize = LinesFontSize * scale;
        bool zoomed = Math.Abs(scale - 1) > 0.001;
        LinesZoomBadge.Visibility = zoomed ? Visibility.Visible : Visibility.Collapsed;
        LinesZoomText.Text = $"{scale * 100:0}%";
    }

    // ---- フリー: dragging the corner -------------------------------------------------------------

    private bool _resizing;
    private Point _resizeFrom;
    private double _resizeWidth;
    private double _resizeBody;
    private double _resizeFrame;

    /// <summary>The corner is being dragged: the preview stays open and in place until it is let go.</summary>
    public bool IsResizing => _resizing;

    /// <summary>A drag of the corner ended (<see cref="CardWidth"/> / <see cref="BodyMaxHeight"/> hold the new size).</summary>
    public event Action<PreviewView>? FreeSizeChanged;

    private void OnResizePress(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true; // not the card's click or drag
        if (_size != PreviewSize.Free || !ResizeGrip.CaptureMouse())
        {
            return;
        }

        _resizing = true;
        _resizeFrom = e.GetPosition(this); // the popup does not move during the drag: its own coordinates hold
        _resizeWidth = CardWidth;
        _resizeBody = BodyMaxHeight;
        _resizeFrame = _reading ? LinesFrame.Height : double.NaN;
    }

    private void OnResizeMove(object sender, MouseEventArgs e)
    {
        if (!_resizing)
        {
            return;
        }

        e.Handled = true;
        Vector moved = e.GetPosition(this) - _resizeFrom;
        double width = Math.Clamp(_resizeWidth + moved.X, PreviewSizes.FreeMinWidth, PreviewSizes.FreeMaxWidth);
        double body = Math.Clamp(_resizeBody + moved.Y, PreviewSizes.FreeMinHeight, PreviewSizes.FreeMaxHeight);
        SetFreeSize(width, body);
        if (!double.IsNaN(_resizeFrame))
        {
            // reading on, the lines' frame has a fixed height (BeginReading): it follows the body
            LinesFrame.Height = Math.Max(40, _resizeFrame + (body - _resizeBody));
        }
    }

    private void EndResize()
    {
        if (!_resizing)
        {
            return;
        }

        _resizing = false;
        if (ResizeGrip.IsMouseCaptured)
        {
            ResizeGrip.ReleaseMouseCapture();
        }

        FreeSizeChanged?.Invoke(this);
    }

    /// <summary>The visible card (without the shadow margin).</summary>
    public FrameworkElement CardElement => Card;

    public double CardMaxHeight
    {
        get => Card.MaxHeight;
        set => Card.MaxHeight = value;
    }

    /// <summary>The text / table is taller than the card shows (the "以下省略" line appears).</summary>
    public bool IsOverflowing
    {
        get => (bool)GetValue(IsOverflowingProperty);
        private set => SetValue(IsOverflowingProperty, value);
    }

    // ---- zooming the picture ------------------------------------------------------------------

    /// <summary>The picture is drawn at most this many times its fitted size (it is a thumbnail: more is only blur).</summary>
    private const double MaxZoom = 8;

    private bool _panning;
    private bool _panMoved;
    private Point _panFrom;
    private Matrix _panStart;

    /// <summary>The picture is zoomed in: a press moves it instead of opening or dragging the file.</summary>
    private bool IsZoomed => PictureZoom.Matrix.M11 > 1.001;

    /// <summary>
    /// The wheel over the picture (not a text file: the lines have no picture) zooms it in or out around the
    /// pointer, between its fitted size and <see cref="MaxZoom"/> times that.
    /// </summary>
    private void OnPictureWheel(object sender, MouseWheelEventArgs e)
    {
        if (Picture.Source is null || Picture.ActualWidth < 1 || Picture.ActualHeight < 1)
        {
            return;
        }

        e.Handled = true;
        var m = PictureZoom.Matrix;
        double from = m.M11;
        double to = ZoomSteps.Next(from, e.Delta > 0, 1, MaxZoom);
        if (Math.Abs(to - from) < 0.0001)
        {
            return;
        }

        if (to <= 1.001)
        {
            ResetZoom();
            return;
        }

        var at = e.GetPosition(Picture); // the picture's own (untransformed) coordinates
        m.ScaleAt(to / from, to / from, at.X, at.Y);
        SetZoom(m);
    }

    private void OnPicturePress(object sender, MouseButtonEventArgs e)
    {
        if (!IsZoomed || _held)
        {
            return; // fitted: the card's press opens or drags the file as before
        }

        e.Handled = true;
        _pressed = false;
        _panning = PictureFrame.CaptureMouse();
        _panMoved = false;
        _panFrom = e.GetPosition(PictureFrame);
        _panStart = PictureZoom.Matrix;
    }

    private void OnPictureMove(object sender, MouseEventArgs e)
    {
        if (!_panning)
        {
            return;
        }

        e.Handled = true; // not the card's drag gesture
        Vector moved = e.GetPosition(PictureFrame) - _panFrom;
        if (!_panMoved && FileDrag.IsDragGesture(moved.X, moved.Y, SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance))
        {
            _panMoved = true;
        }

        var m = _panStart;
        m.OffsetX += moved.X;
        m.OffsetY += moved.Y;
        SetZoom(m);
    }

    private void OnPictureRelease(object sender, MouseButtonEventArgs e)
    {
        if (!_panning)
        {
            return;
        }

        e.Handled = true;
        bool click = !_panMoved;
        _panning = false;
        PictureFrame.ReleaseMouseCapture();
        if (click)
        {
            Clicked?.Invoke(this); // a press and release without moving still opens the file
        }
    }

    /// <summary>Applies a zoom, keeping the picture over the whole frame (no empty band at an edge).</summary>
    private void SetZoom(Matrix m)
    {
        double scale = m.M11;
        double w = Picture.ActualWidth;
        double h = Picture.ActualHeight;
        m.OffsetX = Math.Clamp(m.OffsetX, w - (w * scale), 0);
        m.OffsetY = Math.Clamp(m.OffsetY, h - (h * scale), 0);
        PictureZoom.Matrix = m;
        bool zoomed = scale > 1.001;
        PictureFrame.Cursor = zoomed ? Cursors.SizeAll : null;
        ZoomBadge.Visibility = zoomed ? Visibility.Visible : Visibility.Collapsed;
        ZoomText.Text = $"{scale * 100:0}%";
    }

    private void ResetZoom()
    {
        if (_panning)
        {
            _panning = false;
            PictureFrame.ReleaseMouseCapture();
        }

        SetZoom(Matrix.Identity);
    }

    // ---- the rendered Markdown file --------------------------------------------------------------

    /// <summary>Zoom range of a rendered Markdown file (1 = the wrap width fits the card).</summary>
    private const double MarkdownMinZoom = 0.5;

    private const double MarkdownMaxZoom = 4;

    /// <summary>One wheel notch scrolls the page this far (DIP), as a list scrolls three lines.</summary>
    private const double MarkdownWheelPixels = 48;

    private bool _markdownPanning;
    private bool _markdownMoved;
    private Point _markdownFrom;
    private Vector _markdownStart;

    /// <summary>The rendered file is zoomed in: a press pans it instead of opening or dragging the file.</summary>
    private bool IsMarkdownZoomed => MarkdownZoom.ScaleX > 1.001;

    /// <summary>Shows a rendered Markdown file (MarkdownRenderer's panel), from the top at 100 %.</summary>
    public void SetMarkdown(FrameworkElement page)
    {
        MarkdownHost.Content = page;
        SetMarkdownZoom(1);
        MarkdownClip.ScrollToHome();
    }

    /// <summary>The wheel scrolls the page; Shift + wheel scrolls it sideways; Ctrl + wheel zooms it around the pointer (the pointed place stays under it).</summary>
    private void OnMarkdownWheel(object sender, MouseWheelEventArgs e)
    {
        if (MarkdownHost.Content is null)
        {
            return;
        }

        e.Handled = true;
        ModifierKeys modifiers = Keyboard.Modifiers;
        if ((modifiers & ModifierKeys.Control) == 0 && (modifiers & ModifierKeys.Shift) != 0)
        {
            // Shift + wheel scrolls sideways (a wide table or code block, or a zoomed page)
            MarkdownClip.ScrollToHorizontalOffset(MarkdownClip.HorizontalOffset - (e.Delta * MarkdownWheelPixels / 120.0));
            return;
        }

        if ((modifiers & ModifierKeys.Control) == 0)
        {
            MarkdownClip.ScrollToVerticalOffset(MarkdownClip.VerticalOffset - (e.Delta * MarkdownWheelPixels / 120.0));
            return;
        }

        double from = MarkdownZoom.ScaleX;
        double to = ZoomSteps.Next(from, e.Delta > 0, MarkdownMinZoom, MarkdownMaxZoom);
        if (Math.Abs(to - from) < 0.0001)
        {
            return;
        }

        Point inView = e.GetPosition(MarkdownClip);
        Point at = e.GetPosition(MarkdownHost); // the page's own (untransformed) coordinates
        SetMarkdownZoom(to);
        MarkdownClip.UpdateLayout();
        MarkdownClip.ScrollToHorizontalOffset((at.X * to) - inView.X);
        MarkdownClip.ScrollToVerticalOffset((at.Y * to) - inView.Y);
    }

    private void SetMarkdownZoom(double scale)
    {
        MarkdownZoom.ScaleX = scale;
        MarkdownZoom.ScaleY = scale;
        bool zoomed = Math.Abs(scale - 1) > 0.001;
        MarkdownFrame.Cursor = scale > 1.001 ? Cursors.SizeAll : null;
        MarkdownZoomBadge.Visibility = zoomed ? Visibility.Visible : Visibility.Collapsed;
        MarkdownZoomText.Text = $"{scale * 100:0}%";
    }

    private void OnMarkdownPress(object sender, MouseButtonEventArgs e)
    {
        if (!IsMarkdownZoomed || IsOnScrollBar(e.OriginalSource))
        {
            return; // at 100 % or smaller: the card's press opens or drags the file as before
        }

        e.Handled = true;
        _pressed = false;
        _markdownPanning = MarkdownFrame.CaptureMouse();
        _markdownMoved = false;
        _markdownFrom = e.GetPosition(MarkdownFrame);
        _markdownStart = new Vector(MarkdownClip.HorizontalOffset, MarkdownClip.VerticalOffset);
    }

    private void OnMarkdownMove(object sender, MouseEventArgs e)
    {
        if (!_markdownPanning)
        {
            return;
        }

        e.Handled = true; // not the card's drag gesture
        Vector moved = e.GetPosition(MarkdownFrame) - _markdownFrom;
        if (!_markdownMoved && FileDrag.IsDragGesture(moved.X, moved.Y, SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance))
        {
            _markdownMoved = true;
        }

        MarkdownClip.ScrollToHorizontalOffset(_markdownStart.X - moved.X);
        MarkdownClip.ScrollToVerticalOffset(_markdownStart.Y - moved.Y);
    }

    private void OnMarkdownRelease(object sender, MouseButtonEventArgs e)
    {
        if (!_markdownPanning)
        {
            return;
        }

        e.Handled = true;
        bool click = !_markdownMoved;
        _markdownPanning = false;
        MarkdownFrame.ReleaseMouseCapture();
        if (click)
        {
            Clicked?.Invoke(this); // a press and release without moving still opens the file
        }
    }

    private void TryStartDrag(MouseEventArgs e)
    {
        if (!_pressed || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        Vector moved = e.GetPosition(Card) - _pressedAt;
        if (!FileDrag.IsDragGesture(moved.X, moved.Y, SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance))
        {
            return;
        }

        _pressed = false; // a drag never opens the file on mouse up
        DragRequested?.Invoke(this);
    }

    /// <summary>
    /// The press is inside a scroll bar: its thumb and page buttons take the press themselves, but
    /// not the edge around its track, which would otherwise open (or drag) the file.
    /// </summary>
    private static bool IsOnScrollBar(object source)
    {
        for (var d = source as DependencyObject; d is Visual; d = VisualTreeHelper.GetParent(d))
        {
            if (d is System.Windows.Controls.Primitives.ScrollBar)
            {
                return true;
            }
        }

        return false;
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PreviewViewModel.Sheet) && sender is PreviewViewModel model)
        {
            BuildTable(model.Sheet);
        }
    }

    /// <summary>Lays the sheet out as a compact grid: column letters on top, row numbers on the left.</summary>
    private void BuildTable(SheetExcerpt? sheet)
    {
        Table.Children.Clear();
        Table.RowDefinitions.Clear();
        Table.ColumnDefinitions.Clear();
        TableFrame.Visibility = sheet is { IsEmpty: false } ? Visibility.Visible : Visibility.Collapsed;
        if (sheet is not { IsEmpty: false })
        {
            return;
        }

        var lines = (Brush)FindResource("Overlay.Divider");
        var muted = (Brush)FindResource("Overlay.Muted");
        Table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int c = 0; c < sheet.ColumnCount; c++)
        {
            Table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 24, MaxWidth = CellMaxWidth });
        }

        for (int r = 0; r <= sheet.Rows.Count; r++)
        {
            Table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        AddCell(0, 0, string.Empty, TextAlignment.Left, header: true);
        for (int c = 0; c < sheet.ColumnCount; c++)
        {
            AddCell(0, c + 1, SheetExcerpt.ColumnName(c), TextAlignment.Center, header: true);
        }

        for (int r = 0; r < sheet.Rows.Count; r++)
        {
            AddCell(r + 1, 0, (r + 1).ToString(CultureInfo.InvariantCulture), TextAlignment.Right, header: true);
            var row = sheet.Rows[r];
            for (int c = 0; c < sheet.ColumnCount; c++)
            {
                AddCell(r + 1, c + 1, row[c].Text, row[c].IsNumber ? TextAlignment.Right : TextAlignment.Left, header: false);
            }
        }

        void AddCell(int row, int column, string text, TextAlignment alignment, bool header)
        {
            var block = new TextBlock
            {
                Text = text,
                FontSize = header ? 10 : 11,
                TextAlignment = alignment,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };
            if (header)
            {
                block.Foreground = muted;
            }

            var cell = new Border
            {
                BorderBrush = lines,
                BorderThickness = new Thickness(0, 0, 1, 1),
                Padding = new Thickness(4, 1, 4, 1),
                Background = header ? lines : null,
                Child = block,
            };
            Grid.SetRow(cell, row);
            Grid.SetColumn(cell, column);
            Table.Children.Add(cell);
        }
    }
}
