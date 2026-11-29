using System.Windows.Threading;

namespace FolderDeck.Views;

/// <summary>
/// While a list of items (the card grid, the details list) scrolls, the items move under a resting pointer and
/// each one it crosses raises MouseEnter. Acting on those (a card's hover border, shadow and lift, arming the
/// cascade) made the scrolling stall at every card: adding or removing a card's <c>DropShadowEffect</c> makes
/// WPF draw it again. So an item that is entered while the list scrolls waits (<see cref="Defer"/>), and only
/// the ones still under the pointer once the scrolling has stopped for <see cref="SettleDelay"/> get their enter.
/// UI thread only.
/// </summary>
internal static class ScrollHover
{
    /// <summary>No scroll for this long: the list has stopped (a wheel notch scrolls in one step, a drag of the scroll bar in many).</summary>
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(120);

    private static readonly Dictionary<object, Action> Pending = new(ReferenceEqualityComparer.Instance);

    private static DispatcherTimer? _timer;

    /// <summary>A list scrolled just now: the items entered from now until it settles wait.</summary>
    public static bool IsScrolling => _timer?.IsEnabled == true;

    /// <summary>The list scrolled (its viewer's offset changed).</summary>
    public static void Scrolled()
    {
        _timer ??= CreateTimer();
        _timer.Stop();
        _timer.Start();
    }

    /// <summary>
    /// While a list scrolls: keeps <paramref name="enter"/> for <paramref name="item"/> (replacing an earlier one)
    /// and returns true; the item checks that the pointer is still on it when it runs. Otherwise false: act now.
    /// </summary>
    public static bool Defer(object item, Action enter)
    {
        if (!IsScrolling)
        {
            return false;
        }

        Pending[item] = enter;
        return true;
    }

    /// <summary>The pointer left <paramref name="item"/>: an enter that was waiting for it is dropped.</summary>
    public static void Cancel(object item) => Pending.Remove(item);

    private static DispatcherTimer CreateTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = SettleDelay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (Pending.Count == 0)
            {
                return;
            }

            var enters = Pending.Values.ToList();
            Pending.Clear();
            foreach (var enter in enters)
            {
                enter();
            }
        };
        return timer;
    }
}
