using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Shell;

namespace FolderDeck.Services;

/// <summary>
/// Looks, from a thread of its own, for the ways this process could keep the mouse from the rest of
/// the desktop, and writes what it finds to app.log (lines starting with <c>input:</c>; nothing
/// while all is well). The app installs no hook and blocks no input, but code of other vendors runs
/// in the process (shell extensions on the workers and the menu threads), and
/// <see cref="UiWatchdog"/> sees none of this: a menu loop or a drag loop keeps answering its pings.
/// Every 2 s:
/// <list type="bullet">
/// <item>a thread of this process in a Win32 menu or holding the mouse capture for long
/// (<see cref="InputProbeRules"/>): reported; a menu left open behind another program is closed
/// (<c>WM_CANCELMODE</c>), since it would take every click on the desktop;</item>
/// <item>another program holding the capture or a menu for 30 s: named (the cause may not be this app);</item>
/// <item>a thread other than the UI thread that owns top-level windows and does not answer a
/// message for 10 s: named with the DLL it started in (a program that broadcasts with a plain
/// <c>SendMessage</c> waits for such a window);</item>
/// <item>a topmost window of this process covering a whole monitor.</item>
/// </list>
/// Once a minute it also writes the DLLs of other vendors loaded since (<c>modules:</c>) and, at the
/// first minute and when the private bytes grew by 256 MB, whose threads and which allocations the
/// process holds (<c>memory detail:</c>). Never touches the UI thread; never throws.
/// </summary>
public sealed class DesktopInputProbe : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private const long SilentReportAfterMs = 10_000;
    private const long SilentRecheckMs = 30_000;
    private const long CensusEveryMs = 60_000;
    private const long DetailStepMb = 256;

    private readonly uint _uiThreadId = Native.GetCurrentThreadId();
    private readonly uint _processId = (uint)Environment.ProcessId;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _stop = new();
    private readonly List<(nint Window, uint Thread)> _windows = [];
    private readonly Native.EnumWindowsProc _collect;
    private readonly Dictionary<uint, Hold> _holds = [];
    private readonly Dictionary<uint, Silence> _silences = [];
    private readonly HashSet<nint> _covering = [];     // reported
    private HashSet<nint> _coveringBefore = [];        // covering at the probe before
    private long _elsewhereSince;   // the tick another program's window became the foreground window, 0: none is
    private uint _foreignProcess;   // the other program holding the capture or a menu, 0: none
    private long _foreignSince;
    private bool _foreignReported;
    private long _nextCensus;
    private long _detailPrivateMb = -1;
    private int _failures;

    /// <summary>Create it on the UI thread (its id is remembered: that thread is the watchdog's).</summary>
    public DesktopInputProbe()
    {
        _collect = Collect;
        _thread = new Thread(Watch) { IsBackground = true, Name = "FolderDeck input probe", Priority = ThreadPriority.BelowNormal };
    }

    public void Start() => _thread.Start();

    public void Dispose()
    {
        _stop.Set();
        _thread.Join(TimeSpan.FromMilliseconds(500));
    }

    private sealed class Hold
    {
        public long Since;
        public bool Reported;
        public bool CloseSent;
        public string What = "";
    }

    private sealed class Silence
    {
        public long Since;
        public bool Reported;
        public long NextProbe;
    }

    private void Watch()
    {
        _nextCensus = Environment.TickCount64 + CensusEveryMs;
        while (!_stop.Wait(Interval))
        {
            try
            {
                long now = Environment.TickCount64;
                Probe(now);
                if (now >= _nextCensus)
                {
                    _nextCensus = now + CensusEveryMs;
                    Census();
                }
            }
            catch (Exception ex)
            {
                if (++_failures == 1)
                {
                    AppLog.Warn("input: the probe failed (logged once)", ex);
                }
            }
        }
    }

    private void Probe(long now)
    {
        nint foreground = Native.GetForegroundWindow();
        uint foregroundProcess = 0;
        if (foreground != 0)
        {
            Native.GetWindowThreadProcessId(foreground, out foregroundProcess);
        }

        bool elsewhere = foreground != 0 && foregroundProcess != 0 && foregroundProcess != _processId;
        _elsewhereSince = elsewhere ? (_elsewhereSince == 0 ? now : _elsewhereSince) : 0;
        long elsewhereMs = elsewhere ? now - _elsewhereSince : 0;

        _windows.Clear();
        Native.EnumWindows(_collect, 0);
        var threads = new HashSet<uint>();
        foreach (var (_, thread) in _windows)
        {
            threads.Add(thread);
        }

        CheckOwnHolds(now, threads, elsewhereMs, foregroundProcess);
        CheckForeignHold(now);
        CheckSilentThreads(now, threads);
        CheckCoveringWindows();
    }

    private bool Collect(nint window, nint state)
    {
        uint thread = Native.GetWindowThreadProcessId(window, out uint process);
        if (process == _processId)
        {
            _windows.Add((window, thread));
        }

        return true;
    }

    // ---- a menu or a capture held by a thread of this process ------------------------------

    private void CheckOwnHolds(long now, HashSet<uint> threads, long elsewhereMs, uint foregroundProcess)
    {
        foreach (uint gone in _holds.Keys.Where(t => !threads.Contains(t)).ToList())
        {
            _holds.Remove(gone);
        }

        foreach (uint thread in threads)
        {
            var info = new Native.GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<Native.GUITHREADINFO>() };
            if (!Native.GetGUIThreadInfo(thread, ref info))
            {
                continue;
            }

            bool inMenu = (info.flags & Native.GuiMenuFlags) != 0;
            bool hasCapture = info.hwndCapture != 0 || (info.flags & Native.GuiInMoveSize) != 0;
            if (!inMenu && !hasCapture)
            {
                if (_holds.Remove(thread, out var over) && (over.Reported || over.CloseSent))
                {
                    AppLog.Info($"input: {over.What} ended after {(now - over.Since) / 1000.0:F1} s");
                }

                continue;
            }

            if (!_holds.TryGetValue(thread, out var hold))
            {
                _holds[thread] = hold = new Hold { Since = now };
            }

            switch (InputProbeRules.ForOwnThread(inMenu, hasCapture, now - hold.Since, elsewhereMs, hold.Reported, hold.CloseSent))
            {
                case InputProbeAction.CloseMenu:
                    hold.CloseSent = true;
                    hold.What = DescribeHold(thread, info, inMenu);
                    nint target = info.hwndMenuOwner != 0 ? info.hwndMenuOwner : info.hwndCapture;
                    bool posted = target != 0 && Native.PostMessage(target, Native.WmCancelMode, 0, 0);
                    AppLog.Warn($"input: closed a menu left open for {(now - hold.Since) / 1000} s behind {ProcessName(foregroundProcess)} "
                        + $"(it would take every click on the desktop): {hold.What}{(posted ? "" : "; the message could not be posted")}");
                    break;

                case InputProbeAction.Report:
                    hold.Reported = true;
                    hold.What = DescribeHold(thread, info, inMenu);
                    AppLog.Warn($"input: {hold.What} for {(now - hold.Since) / 1000} s"
                        + $"{(hold.CloseSent ? " (still, after it was asked to close)" : "")}; foreground: {ProcessName(foregroundProcess)}");
                    break;
            }
        }
    }

    private string DescribeHold(uint thread, Native.GUITHREADINFO info, bool inMenu)
    {
        string state = inMenu ? "in a menu" : (info.flags & Native.GuiInMoveSize) != 0 ? "moving or sizing a window" : "holding the mouse capture";
        string who = thread == _uiThreadId ? $"the UI thread ({thread})" : ProcessMemory.ThreadLabel(thread);
        return $"{who} {state} (flags 0x{info.flags:x}, menu owner {DescribeWindow(info.hwndMenuOwner)}, capture {DescribeWindow(info.hwndCapture)})";
    }

    // ---- another program holding the mouse -----------------------------------------------

    private void CheckForeignHold(long now)
    {
        var info = new Native.GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<Native.GUITHREADINFO>() };
        uint holder = 0;
        if (Native.GetGUIThreadInfo(0, ref info) && ((info.flags & Native.GuiMenuFlags) != 0 || info.hwndCapture != 0))
        {
            nint window = info.hwndCapture != 0 ? info.hwndCapture : info.hwndMenuOwner != 0 ? info.hwndMenuOwner : info.hwndActive;
            if (window != 0)
            {
                Native.GetWindowThreadProcessId(window, out holder);
            }
        }

        if (holder == _processId)
        {
            holder = 0; // this process: CheckOwnHolds
        }

        if (holder != _foreignProcess)
        {
            if (_foreignReported)
            {
                AppLog.Info($"input: {ProcessName(_foreignProcess)} let the mouse go after {(now - _foreignSince) / 1000.0:F1} s");
            }

            _foreignProcess = holder;
            _foreignSince = now;
            _foreignReported = false;
            return;
        }

        if (holder != 0 && !_foreignReported && now - _foreignSince >= InputProbeRules.ForeignReportAfterMs)
        {
            _foreignReported = true;
            AppLog.Info($"input: another program has held the mouse for {(now - _foreignSince) / 1000} s: {ProcessName(holder)} "
                + $"(flags 0x{info.flags:x}, capture {DescribeWindow(info.hwndCapture)}, menu owner {DescribeWindow(info.hwndMenuOwner)})");
        }
    }

    // ---- threads with top-level windows that do not answer -------------------------------

    private void CheckSilentThreads(long now, HashSet<uint> threads)
    {
        foreach (uint gone in _silences.Keys.Where(t => !threads.Contains(t)).ToList())
        {
            _silences.Remove(gone);
        }

        foreach (uint thread in threads)
        {
            if (thread == _uiThreadId)
            {
                continue; // UiWatchdog's
            }

            _silences.TryGetValue(thread, out var silence);
            if (silence is not null && now < silence.NextProbe)
            {
                continue;
            }

            nint window = 0;
            foreach (var (candidate, owner) in _windows)
            {
                if (owner == thread)
                {
                    window = candidate;
                    break;
                }
            }

            bool answered = Native.SendMessageTimeout(window, Native.WmNull, 0, 0, Native.SmtoAbortIfHung, 250, out _) != 0;
            if (answered)
            {
                if (silence is not null)
                {
                    _silences.Remove(thread);
                    if (silence.Reported)
                    {
                        AppLog.Info($"input: {ProcessMemory.ThreadLabel(thread)} answers again after {(now - silence.Since) / 1000.0:F1} s");
                    }
                }

                continue;
            }

            if (silence is null)
            {
                _silences[thread] = silence = new Silence { Since = now };
            }

            if (!silence.Reported && now - silence.Since >= SilentReportAfterMs)
            {
                silence.Reported = true;
                int count = _windows.Count(w => w.Thread == thread);
                AppLog.Warn($"input: {ProcessMemory.ThreadLabel(thread)} owns {count} top-level window(s) and has not answered a message for "
                    + $"{(now - silence.Since) / 1000} s (a program that broadcasts a message waits for it): {DescribeWindow(window)}");
            }

            if (silence.Reported)
            {
                silence.NextProbe = now + SilentRecheckMs; // each probe of a silent window costs up to 250 ms
            }
        }
    }

    // ---- a topmost window over a whole monitor -------------------------------------------

    private void CheckCoveringWindows()
    {
        var found = new HashSet<nint>();
        foreach (var (window, _) in _windows)
        {
            if (!Native.IsWindowVisible(window) || (Native.GetWindowLongPtr(window, Native.GwlExStyle) & Native.WsExTopmost) == 0)
            {
                continue;
            }

            nint monitor = Native.MonitorFromWindow(window, Native.MonitorDefaultToNull);
            var screen = new Native.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Native.MONITORINFO>() };
            if (monitor == 0 || !Native.GetMonitorInfo(monitor, ref screen) || !Native.GetWindowRect(window, out var rect))
            {
                continue;
            }

            if (rect.Left <= screen.rcMonitor.Left && rect.Top <= screen.rcMonitor.Top
                && rect.Right >= screen.rcMonitor.Right && rect.Bottom >= screen.rcMonitor.Bottom
                && !(Native.DwmGetWindowAttribute(window, Native.DwmwaCloaked, out int cloaked, sizeof(int)) >= 0 && cloaked != 0))
            {
                found.Add(window);

                // Seen at two probes in a row: BringToFront makes a maximized window topmost for a moment.
                if (_coveringBefore.Contains(window) && _covering.Add(window))
                {
                    AppLog.Warn($"input: a topmost window of this process covers a whole monitor (it takes the clicks there): {DescribeWindow(window)}");
                }
            }
        }

        _covering.IntersectWith(found);
        _coveringBefore = found;
    }

    // ---- once a minute -------------------------------------------------------------------

    private void Census()
    {
        string[] modules = ShellMenuDiagnostics.TakeNewModules();
        if (modules.Length > 0)
        {
            AppLog.Info($"modules: {modules.Length} new from outside Windows, the app and .NET: {string.Join("; ", modules)}");
        }

        long privateMb;
        using (var self = Process.GetCurrentProcess())
        {
            privateMb = self.PrivateMemorySize64 / (1024 * 1024);
        }

        if (_detailPrivateMb < 0 || privateMb - _detailPrivateMb >= DetailStepMb)
        {
            _detailPrivateMb = privateMb;
            AppLog.Info($"memory detail: private {privateMb} MB; {ProcessMemory.DescribeThreads()}; {ProcessMemory.DescribePrivate()}");
        }
    }

    // ---- helpers -------------------------------------------------------------------------

    private static string ProcessName(uint processId)
    {
        if (processId == 0)
        {
            return "(none)";
        }

        try
        {
            using var process = Process.GetProcessById((int)processId);
            return $"{process.ProcessName} ({processId})";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return $"process {processId}";
        }
    }

    /// <summary>"0x1a2b class "#32768" visible topmost layered 0,0 1920x1080", "none" for no window.</summary>
    private static string DescribeWindow(nint window)
    {
        if (window == 0)
        {
            return "none";
        }

        var name = new StringBuilder(128);
        Native.GetClassName(window, name, name.Capacity);
        long ex = Native.GetWindowLongPtr(window, Native.GwlExStyle);
        var text = new StringBuilder($"0x{window:x} class \"{name}\"");
        text.Append(Native.IsWindowVisible(window) ? " visible" : " hidden");
        if ((ex & Native.WsExTopmost) != 0)
        {
            text.Append(" topmost");
        }

        if ((ex & Native.WsExLayered) != 0)
        {
            text.Append(" layered");
        }

        if (Native.GetWindowRect(window, out var rect))
        {
            text.Append($" {rect.Left},{rect.Top} {rect.Right - rect.Left}x{rect.Bottom - rect.Top}");
        }

        return text.ToString();
    }

    private static class Native
    {
        public const uint GuiInMoveSize = 0x2;
        public const uint GuiMenuFlags = 0x4 | 0x8 | 0x10; // GUI_INMENUMODE, GUI_SYSTEMMENUMODE, GUI_POPUPMENUMODE
        public const uint WmNull = 0x0000;
        public const uint WmCancelMode = 0x001F;
        public const uint SmtoAbortIfHung = 0x0002;
        public const int GwlExStyle = -20;
        public const long WsExTopmost = 0x8;
        public const long WsExLayered = 0x80000;
        public const uint MonitorDefaultToNull = 0;
        public const int DwmwaCloaked = 14;

        public delegate bool EnumWindowsProc(nint window, nint state);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct GUITHREADINFO
        {
            public uint cbSize;
            public uint flags;
            public nint hwndActive;
            public nint hwndFocus;
            public nint hwndCapture;
            public nint hwndMenuOwner;
            public nint hwndMoveSize;
            public nint hwndCaret;
            public RECT rcCaret;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public uint cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern nint GetForegroundWindow();

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern uint GetWindowThreadProcessId(nint window, out uint processId);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc callback, nint state);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetGUIThreadInfo(uint threadId, ref GUITHREADINFO info);

        [DllImport("user32.dll", EntryPoint = "PostMessageW", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", ExactSpelling = true)]
        public static extern nint SendMessageTimeout(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeoutMs, out nint result);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(nint window);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", ExactSpelling = true)]
        public static extern nint GetWindowLongPtr(nint window, int index);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(nint window, out RECT rect);

        [DllImport("user32.dll", EntryPoint = "GetClassNameW", ExactSpelling = true, CharSet = CharSet.Unicode)]
        public static extern int GetClassName(nint window, StringBuilder name, int capacity);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern nint MonitorFromWindow(nint window, uint flags);

        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetMonitorInfo(nint monitor, ref MONITORINFO info);

        [DllImport("dwmapi.dll", ExactSpelling = true)]
        public static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    }
}
