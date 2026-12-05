using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

public partial class SettingsWindow : Window
{
    /// <summary>The tab shown last: the next opening (in this run) starts there.</summary>
    private static int s_lastPage;

    private readonly SettingsViewModel _vm;
    private readonly RadioButton[] _tabs;
    private readonly FrameworkElement[] _pages;
    private int _page = -1;

    /// <summary>The window's height is fixed (to the tallest page's): the pages not shown are Collapsed from then on.</summary>
    private bool _heightFixed;

    public SettingsWindow(SettingsViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        _tabs = [TabView, TabActions, TabFolders, TabPanes, TabHistory, TabData];
        _pages = [PageView, PageActions, PageFolders, PagePanes, PageHistory, PageData];
        ShowPage(s_lastPage);
        PreviewKeyDown += OnWindowKeyDown;
        ContentRendered += (_, _) => FixHeight();
        SourceInitialized += (_, _) => (Application.Current as App)?.Theme?.ApplyTitleBar(this);
    }

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        int index = Array.IndexOf(_tabs ?? [], sender);
        if (index >= 0)
        {
            ShowPage(index);
        }
    }

    /// <summary>
    /// After the first layout, with every page laid out (Hidden), the window is as tall as the tallest page
    /// (at most MaxHeight): that height is kept (no jump when the tab changes) and the other pages are
    /// Collapsed, so the scroll bar follows the shown page only. Hidden pages would keep the scroller's
    /// extent at the tallest page's, and a short page would scroll over empty space.
    /// </summary>
    private void FixHeight()
    {
        if (_heightFixed)
        {
            return;
        }

        _heightFixed = true;
        double height = ActualHeight;
        SizeToContent = SizeToContent.Manual;
        Height = height;
        ApplyPageVisibility();
    }

    private void ApplyPageVisibility()
    {
        for (int i = 0; i < _pages.Length; i++)
        {
            _pages[i].Visibility = i == _page ? Visibility.Visible : _heightFixed ? Visibility.Collapsed : Visibility.Hidden;
        }
    }

    /// <summary>Shows one page (until the height is fixed the others stay laid out, Hidden: see <see cref="FixHeight"/>).</summary>
    private void ShowPage(int index)
    {
        index = Math.Clamp(index, 0, _pages.Length - 1);
        if (index == _page)
        {
            return;
        }

        _page = index;
        s_lastPage = index;
        ApplyPageVisibility();
        _tabs[index].IsChecked = true;
        PageScroller.ScrollToTop();
    }

    /// <summary>このアプリについて (データ): read-only, so it opens from here without the view model.</summary>
    private void OnAbout(object sender, RoutedEventArgs e) => new AboutDialog { Owner = this }.ShowDialog();

    /// <summary>Ctrl+Tab / Ctrl+PageDown: the next tab; with Shift / Ctrl+PageUp: the previous one.</summary>
    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key is Key.Tab or Key.PageDown or Key.PageUp)
        {
            bool back = e.Key == Key.PageUp || (e.Key == Key.Tab && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            ShowPage((_page + (back ? _pages.Length - 1 : 1)) % _pages.Length);
            _tabs[_page].Focus();
            e.Handled = true;
        }
    }

    /// <summary>
    /// Enter in the name of a new 登録ペイン registers it (when it can be) and never presses OK:
    /// handled here, before the default button sees the key.
    /// </summary>
    private void OnPaneNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        if (_vm.RegisterPanesCommand.CanExecute(null))
        {
            _vm.RegisterPanesCommand.Execute(null);
        }
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (_vm.Validate())
        {
            DialogResult = true;
            return;
        }

        // The invalid field may be on another tab: show it, with its text selected.
        (int page, TextBox box)? field = _vm.ErrorField switch
        {
            nameof(SettingsViewModel.CascadeNameLinesText) => (0, NameLinesBox),
            nameof(SettingsViewModel.ShortTabCharsText) => (0, ShortTabCharsBox),
            nameof(SettingsViewModel.AutoRefreshSecondsText) => (2, IntervalBox),
            nameof(SettingsViewModel.RecentLimitText) => (4, RecentBox),
            nameof(SettingsViewModel.FrequentLimitText) => (4, FrequentBox),
            nameof(SettingsViewModel.ThumbCacheMbText) => (5, CacheBox),
            nameof(SettingsViewModel.ThumbMemoryMbText) => (5, MemoryBox),
            nameof(SettingsViewModel.HiddenTabsMemoryMbText) => (5, HiddenBox),
            _ => null,
        };
        if (field is { } f)
        {
            ShowPage(f.page);
            f.box.Focus();
            f.box.SelectAll();
        }
    }
}
