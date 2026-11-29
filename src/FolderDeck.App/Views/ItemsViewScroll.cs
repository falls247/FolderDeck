using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

/// <summary>
/// The scroll viewer of an items view (<see cref="CardGrid"/>, <see cref="DetailsListView"/>): found
/// in the rows host's template (PART_Scroll), with <see cref="IItemsView.ScrollTo"/> that also works
/// before the viewer exists or the rows are laid out.
/// </summary>
/// <param name="rowsHost">The items control whose template holds PART_Scroll.</param>
/// <param name="scrolled">The viewer itself scrolled vertically (a list inside an item scrolling does not count: ScrollChanged bubbles).</param>
internal sealed class ItemsViewScroll(ItemsControl rowsHost, Action scrolled)
{
    private double? _pendingOffset;

    /// <summary>The viewer, null until <see cref="Attach"/> found it.</summary>
    public ScrollViewer? Viewer { get; private set; }

    public double VerticalOffset => Viewer?.VerticalOffset ?? 0;

    /// <summary>Any ScrollChanged reached the viewer (the items may have moved under the pointer).</summary>
    public event Action? Changed;

    public void Attach()
    {
        if (Viewer is not null)
        {
            return;
        }

        rowsHost.ApplyTemplate();
        var viewer = rowsHost.Template.FindName("PART_Scroll", rowsHost) as ScrollViewer;
        if (viewer is null)
        {
            return;
        }

        Viewer = viewer;
        viewer.ScrollChanged += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, viewer) && e.VerticalChange != 0)
            {
                scrolled();
            }

            Changed?.Invoke();
        };
        if (_pendingOffset is { } o)
        {
            ScrollTo(o);
        }
    }

    public void ScrollTo(double offset)
    {
        if (Viewer is not { } viewer)
        {
            _pendingOffset = offset;
            return;
        }

        if (offset <= 0)
        {
            _pendingOffset = null; // a later move to the top wins over an offset still waiting for layout
            viewer.ScrollToTop();
            return;
        }

        // Rows may not be measured yet: apply after layout.
        _pendingOffset = offset;
        rowsHost.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_pendingOffset is { } o)
            {
                _pendingOffset = null;
                Viewer?.ScrollToVerticalOffset(o);
            }
        });
    }
}

/// <summary>The running marquee of an items view, if any: started through <see cref="MarqueeSelector.TryStart"/>, forgotten when it finishes.</summary>
internal sealed class MarqueeSlot
{
    private MarqueeSelector? _running;

    public bool IsRunning => _running is not null;

    /// <summary>Starts a marquee (see <see cref="MarqueeSelector.TryStart"/>) unless one is running; false when none started.</summary>
    public bool Begin(
        ScrollViewer scroll, FrameworkElement surface, IReadOnlyList<CardViewModel> items,
        Func<MarqueeLayout?> measure, MouseButtonEventArgs e, MarqueeHandlers handlers)
    {
        if (_running is not null)
        {
            return false;
        }

        var marquee = MarqueeSelector.TryStart(scroll, surface, items, measure, e, handlers);
        if (marquee is null)
        {
            return false;
        }

        _running = marquee;
        marquee.Finished += () =>
        {
            if (ReferenceEquals(_running, marquee))
            {
                _running = null;
            }
        };
        return true;
    }

    /// <summary>Ends the running marquee, keeping its selection.</summary>
    public void End() => _running?.End();

    /// <summary>Ends the running marquee; the window puts the selection back.</summary>
    public void Cancel() => _running?.Cancel();
}

/// <summary>Depth-first search of the visual tree, shared by the items views and the marquee.</summary>
internal static class VisualSearch
{
    public static T? FindDescendant<T>(DependencyObject root)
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
}
