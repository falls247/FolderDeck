using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

/// <summary>
/// What the main window needs from the view that shows a tab's items, whichever view that is (the
/// card grid or the details list): the scroll position it saves and restores per location, and the
/// reorder drag of the top level. Everything else (items, sizes) is bound in XAML.
/// </summary>
public interface IItemsView
{
    /// <summary>The vertical scroll position, in the view's own unit (not comparable between views).</summary>
    double VerticalOffset { get; }

    /// <summary>Scrolls to <paramref name="offset"/> (a value of <see cref="VerticalOffset"/>), also before the items are laid out.</summary>
    void ScrollTo(double offset);

    /// <summary>Raised when the view scrolled: whatever hangs on one of its items no longer sits beside it.</summary>
    event EventHandler? Scrolled;

    /// <summary>
    /// Drags <paramref name="card"/> to a new position (blocks until the drag ends) and returns the
    /// insertion index among the items (0…Count, counted with the item still in place), or null when
    /// the drag was cancelled or released outside the view, or into a folder.
    /// <paramref name="doDragDrop"/> runs the drag with the source the view gives it.
    /// <paramref name="intoFolders"/> (a folder tab; null in a fixed tab) tells the folder items whose
    /// middle takes the drop into them instead (the window's folder drop, also while Ctrl, Shift or
    /// Alt is held); <paramref name="yieldEnded"/> runs when the drag reorders again after that.
    /// </summary>
    int? RunReorderDrag(
        CardViewModel card,
        Func<DependencyObject, DragDropEffects> doDragDrop,
        Func<CardViewModel, bool>? intoFolders = null,
        Action? yieldEnded = null);

    /// <summary>
    /// The realized item view (<see cref="CardView"/> / <see cref="DetailsRowView"/>) under the
    /// pointer, found by position alone: it does not depend on IsHitTestVisible (the views stop
    /// hit testing while a tab loads). Null outside the scroll area.
    /// </summary>
    FrameworkElement? RealizedItemAt(MouseEventArgs e);

    /// <summary>
    /// Scrolls <paramref name="item"/> into view and returns its realized item view
    /// (<see cref="CardView"/> / <see cref="DetailsRowView"/>), or null (not one of the view's items,
    /// the view is hidden or not laid out yet). The scroll happens inside this call, so
    /// <see cref="Scrolled"/> is raised before it returns.
    /// </summary>
    FrameworkElement? BringItemIntoView(CardViewModel item);

    /// <summary>
    /// How many items one row holds (the card grid's columns, 1 for the details list): what the
    /// keyboard's ↑ ↓ step by (<see cref="FolderDeck.Core.Selection.GridNavigation"/>).
    /// </summary>
    int ItemsPerRow { get; }

    /// <summary>How many whole rows the viewport shows (1 at least): what PageUp / PageDown step by.</summary>
    int PageRows { get; }

    /// <summary>A marquee (rubber-band selection) is pressed or being dragged in this view.</summary>
    bool IsMarqueeRunning { get; }

    /// <summary>
    /// Starts a marquee for a left press on the blank part of the view's viewport (see
    /// <see cref="MarqueeSelector"/>). False when the press is not there, the view is hidden or
    /// busy with a reorder drag, or a marquee is already running.
    /// </summary>
    bool BeginMarquee(MouseButtonEventArgs e, MarqueeHandlers handlers);

    /// <summary>Cancels a running marquee (Esc): the window restores the selection of the press.</summary>
    void CancelMarquee();
}

/// <summary>The common part of <see cref="IItemsView.BringItemIntoView"/>.</summary>
internal static class ItemsViewReveal
{
    /// <summary>
    /// Brings the container at <paramref name="index"/> of <paramref name="rowsHost"/> (a row of
    /// cards, a row of the details list) into view through its virtualizing panel, lays it out and
    /// returns the item view of <paramref name="item"/> inside it.
    /// </summary>
    public static FrameworkElement? Reveal(ItemsControl rowsHost, VirtualizingStackPanel? panel, int index, CardViewModel item)
    {
        // BringIndexIntoViewPublic throws outside 0…Count-1.
        if (panel is null || index < 0 || index >= rowsHost.Items.Count)
        {
            return null;
        }

        panel.BringIndexIntoViewPublic(index);
        rowsHost.UpdateLayout(); // runs the scroll viewer's queued MakeVisible and realizes the container
        return rowsHost.ItemContainerGenerator.ContainerFromIndex(index) is DependencyObject container
            ? FindView(container, item)
            : null;
    }

    private static FrameworkElement? FindView(DependencyObject node, CardViewModel item)
    {
        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            switch (child)
            {
                case CardView card:
                    if (ReferenceEquals(card.ViewModel, item))
                    {
                        return card;
                    }

                    continue; // an item view holds no other item views
                case DetailsRowView row:
                    if (ReferenceEquals(row.ViewModel, item))
                    {
                        return row;
                    }

                    continue;
            }

            if (FindView(child, item) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}

/// <summary>The common part of <see cref="IItemsView.PageRows"/>.</summary>
internal static class ItemsViewPaging
{
    /// <summary>
    /// The whole rows of <paramref name="rowsPanel"/> that fit in <paramref name="scroll"/>'s viewport
    /// (pixel scrolling: the viewport is in device-independent pixels). The pitch is a realized row's
    /// laid-out height, as the reorder drag measures it (layout rounding makes it differ from the
    /// nominal height); <paramref name="fallbackPitch"/> before any row is realized.
    /// </summary>
    public static int PageRows(ScrollViewer? scroll, Panel? rowsPanel, double fallbackPitch)
    {
        if (scroll is not { ViewportHeight: > 0 } viewer)
        {
            return 1;
        }

        // The tallest realized row: a grouped list mixes its rows with lower group headings.
        double pitch = 0;
        if (rowsPanel is not null)
        {
            foreach (UIElement child in rowsPanel.Children)
            {
                pitch = Math.Max(pitch, child.RenderSize.Height);
            }
        }

        if (pitch <= 0)
        {
            pitch = fallbackPitch;
        }

        return pitch > 0 ? Math.Max(1, (int)Math.Floor(viewer.ViewportHeight / pitch)) : 1;
    }
}

/// <summary>The geometric search behind <see cref="IItemsView.RealizedItemAt"/>.</summary>
internal static class ItemsViewHitTest
{
    /// <summary>
    /// The pointer lies inside the visible scroll viewer: not on the details header above it, nor
    /// on items the virtualizing panel keeps realized just outside it.
    /// </summary>
    public static bool InViewport(ScrollViewer? scroll, MouseEventArgs e)
    {
        if (scroll is not { IsVisible: true })
        {
            return false;
        }

        var inScroll = e.GetPosition(scroll);
        return inScroll.X >= 0 && inScroll.Y >= 0 && inScroll.X < scroll.ActualWidth && inScroll.Y < scroll.ActualHeight;
    }

    public static FrameworkElement? Find(ScrollViewer? scroll, Visual root, MouseEventArgs e)
    {
        if (!InViewport(scroll, e))
        {
            return null;
        }

        return Search(root, e);

        static FrameworkElement? Search(DependencyObject node, MouseEventArgs e)
        {
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child is CardView or DetailsRowView)
                {
                    var view = (FrameworkElement)child;
                    if (view.IsVisible)
                    {
                        var p = e.GetPosition(view);
                        if (p.X >= 0 && p.Y >= 0 && p.X < view.ActualWidth && p.Y < view.ActualHeight)
                        {
                            return view;
                        }
                    }

                    continue; // an item view holds no other item views
                }

                if (Search(child, e) is { } found)
                {
                    return found;
                }
            }

            return null;
        }
    }
}
