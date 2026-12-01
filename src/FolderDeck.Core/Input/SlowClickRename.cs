using FolderDeck.Core.Paths;

namespace FolderDeck.Core.Input;

/// <summary>
/// One left press on an item as its view saw it: on the item's name or not, the click count WPF gave
/// it (2 and more: a quick press after the one before, never slow), its time
/// (<c>InputEventArgs.Timestamp</c>, ms) and that of the press before it on the same view (null: none
/// since the view shows this item).
/// </summary>
public readonly record struct ItemPress(bool OnName, int ClickCount, int Time, int? PreviousTime);

/// <summary>
/// Explorer's slow second click: a plain click on the name of the item that is selected alone renames
/// it, once the double-click time has passed without another press.
/// <para>
/// The selected item is the one the last plain click selected alone, or the one a change of the
/// selection left alone (<see cref="NoteSelected"/>: the keys, a marquee, Ctrl + click). The view feeds
/// every click and every change of the selection; whatever could make the rename a surprise cancels the
/// wait (<see cref="Cancel"/>: a press, a key, the wheel, a scroll) or forgets the item
/// (<see cref="Forget"/>: the window lost activation, another pane became active). Like
/// <see cref="RockerGesture{T}"/>, it waits with a flag, not with mouse capture.
/// </para>
/// </summary>
public sealed class SlowClickRename
{
    private object? _scope;
    private string? _selected;

    /// <summary>The item whose edit box opens when the wait is over (null: nothing armed).</summary>
    public string? Pending { get; private set; }

    /// <summary>
    /// A click on <paramref name="key"/> in <paramref name="scope"/> (decided on the release).
    /// <paramref name="plain"/>: no Ctrl / Shift and items open on a double click (setting ダブルクリックで開く).
    /// <paramref name="soleSelection"/>: the key alone was selected before this click. Returns true when
    /// the rename is armed: the caller waits the double-click time, then calls <see cref="Take"/>.
    /// </summary>
    public bool Click(object scope, string key, ItemPress press, bool plain, bool doubleClick, bool soleSelection, bool canRename, int doubleClickTime)
    {
        bool arms = plain && !doubleClick && press.OnName && press.ClickCount == 1 && soleSelection && canRename
            && ReferenceEquals(scope, _scope) && PathTools.PathEquals(key, _selected)
            && IsSlow(press.Time, press.PreviousTime, doubleClickTime);
        Pending = arms ? key : null;

        // A plain click selects the key alone; a double click opens it and a Ctrl / Shift click only
        // selects (a selection it leaves alone comes through NoteSelected).
        bool selects = plain && !doubleClick;
        _scope = selects ? scope : null;
        _selected = selects ? key : null;
        return arms;
    }

    /// <summary>
    /// The selection of <paramref name="scope"/> changed: <paramref name="soleKey"/> is the item it
    /// holds alone (null: none, or several). An armed rename is left to the caller's last check.
    /// </summary>
    public void NoteSelected(object scope, string? soleKey)
    {
        _scope = soleKey is null ? null : scope;
        _selected = soleKey;
    }

    /// <summary>A press, a key, the wheel, a scroll: the armed rename is dropped; the selected item is kept.</summary>
    public void Cancel() => Pending = null;

    /// <summary>The window lost activation or another pane became active: the next click selects anew.</summary>
    public void Forget()
    {
        Pending = null;
        _scope = null;
        _selected = null;
    }

    /// <summary>The wait is over: the armed item, once.</summary>
    public string? Take()
    {
        var key = Pending;
        Pending = null;
        return key;
    }

    /// <summary>
    /// The press came longer than the double-click time after the one before it (exactly the
    /// double-click time is a double click). None, or a clock that went back, counts as slow.
    /// </summary>
    public static bool IsSlow(int pressTime, int? previousPressTime, int doubleClickTime)
    {
        if (previousPressTime is not int previous)
        {
            return true;
        }

        int elapsed = unchecked(pressTime - previous); // the tick count wraps around
        return elapsed < 0 || elapsed > doubleClickTime;
    }
}
