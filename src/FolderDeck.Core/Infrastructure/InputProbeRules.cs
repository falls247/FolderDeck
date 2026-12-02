namespace FolderDeck.Core.Infrastructure;

/// <summary>What the input probe does about a thread of this process that holds the mouse.</summary>
public enum InputProbeAction
{
    None,

    /// <summary>Write the state to app.log (once per hold).</summary>
    Report,

    /// <summary>Close the menu left open (once per hold), and write that to app.log.</summary>
    CloseMenu,
}

/// <summary>
/// When a thread of this process that is in a Win32 menu (<c>TrackPopupMenuEx</c>: the tray menu,
/// Explorer's menu) or holds the mouse capture is worth a line in app.log, and when its menu is
/// closed for it. A menu takes every click on the desktop until it ends; one left open behind
/// another program (its thread busy in an extension, the click that would end it never seen) leaves
/// the taskbar and every other window deaf to the mouse while the keyboard still works. No I/O
/// here: the app reads the states (<c>GetGUIThreadInfo</c>) and asks these rules.
/// </summary>
public static class InputProbeRules
{
    /// <summary>Another program in front for this long while a menu of this process is open: the menu is closed.</summary>
    public const long CloseMenuAfterMs = 5_000;

    /// <summary>A menu or a capture held this long with another program in front is reported.</summary>
    public const long ReportAfterMs = 10_000;

    /// <summary>Held this long it is reported whoever is in front (a drag or a menu is over long before).</summary>
    public const long ReportAnywayAfterMs = 60_000;

    /// <summary>Another program holding the capture or a menu this long is reported (a hint when the cause is not this app).</summary>
    public const long ForeignReportAfterMs = 30_000;

    /// <summary>
    /// For a thread of this process. <paramref name="heldMs"/>: how long it has been in the menu or
    /// has held the capture; <paramref name="elsewhereMs"/>: how long a window of another program
    /// has been the foreground window (0 when this process is in front, or nothing is).
    /// A capture alone is never taken away: a drag to another program holds it on purpose.
    /// </summary>
    public static InputProbeAction ForOwnThread(bool inMenu, bool hasCapture, long heldMs, long elsewhereMs, bool reported, bool closeSent)
    {
        if (!inMenu && !hasCapture)
        {
            return InputProbeAction.None;
        }

        if (inMenu && !closeSent && elsewhereMs >= CloseMenuAfterMs && heldMs >= CloseMenuAfterMs)
        {
            return InputProbeAction.CloseMenu;
        }

        if (!reported && ((heldMs >= ReportAfterMs && elsewhereMs >= CloseMenuAfterMs) || heldMs >= ReportAnywayAfterMs))
        {
            return InputProbeAction.Report;
        }

        return InputProbeAction.None;
    }
}
