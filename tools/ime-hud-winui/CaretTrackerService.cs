using System.Runtime.InteropServices;

namespace Lat3ncyToolbox.ImeHudWinUi;

/// <summary>
/// Event-driven in-process caret tracker embedded directly inside ImeHudWinUi.
/// Replaces `shared/notify/caret-uia.ps1` (180ms PowerShell polling) and external `anchor-locator.exe`
/// with zero-polling WinEvent `OBJID_CARET` tracking + on-demand Win32 GUIThreadInfo / MSAA OBJID_CARET queries.
/// </summary>
internal sealed class CaretTrackerService : IDisposable
{
    private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const int OBJID_CARET = -8;
    private const uint GA_ROOT = 2;

    private static readonly Guid IidIAccessible = new("618736E0-3C3D-11CF-810C-00AA00389B71");

    private readonly object _gate = new();
    private readonly Native.WinEventDelegate _eventProc;
    private IntPtr _hook;
    private bool _disposed;

    private IntPtr _lastRootHwnd;
    private int _lastX;
    private int _lastY;
    private int _lastHeight;
    private long _lastTickMs;
    private string _lastSource = "";

    public CaretTrackerService()
    {
        _eventProc = OnWinEvent;
        try
        {
            _hook = SetWinEventHook(
                EVENT_OBJECT_LOCATIONCHANGE,
                EVENT_OBJECT_LOCATIONCHANGE,
                IntPtr.Zero,
                _eventProc,
                0,
                0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            HudLog.Line("caret-tracker-hook ok=" + (_hook != IntPtr.Zero));
        }
        catch (Exception ex)
        {
            HudLog.Line("caret-tracker-hook-failed=" + ex.GetType().Name);
        }
    }

    public bool TryResolve(IntPtr targetHwnd, out int x, out int y, out int height, out string source)
    {
        x = y = height = 0;
        source = "";
        if (targetHwnd == IntPtr.Zero) return false;
        IntPtr targetRoot = GetAncestor(targetHwnd, GA_ROOT);
        if (targetRoot == IntPtr.Zero) targetRoot = targetHwnd;

        // 1. Fast fresh event-driven cache bound to the exact target root HWND (<1200ms).
        lock (_gate)
        {
            if (_lastRootHwnd == targetRoot
                && !string.IsNullOrEmpty(_lastSource)
                && Environment.TickCount64 - _lastTickMs <= 1200
                && IsInsideWindow(targetRoot, _lastX, _lastY))
            {
                x = _lastX;
                y = _lastY;
                height = _lastHeight;
                source = _lastSource;
                return true;
            }
        }

        // 2. Direct Win32 GetGUIThreadInfo caret (returns caret bottom-left in screen pixels).
        if (TryWin32Caret(targetHwnd, out x, out y, out height)
            || (targetRoot != targetHwnd && TryWin32Caret(targetRoot, out x, out y, out height)))
        {
            source = "win32-caret";
            Record(targetRoot, x, y, height, source);
            return true;
        }

        // 3. Direct MSAA OBJID_CARET on focused child HWND, Chromium render host, and root.
        foreach (IntPtr candidate in EnumerateMsaaCandidates(targetHwnd, targetRoot))
        {
            if (TryMsaaCaret(candidate, out x, out y, out height))
            {
                source = "text-caret";
                Record(targetRoot, x, y, height, source);
                return true;
            }
        }

        return false;
    }

    private void OnWinEvent(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (_disposed || idObject != OBJID_CARET || hwnd == IntPtr.Zero)
            return;

        try
        {
            IntPtr root = GetAncestor(hwnd, GA_ROOT);
            if (root == IntPtr.Zero) root = hwnd;

            if (TryWin32Caret(hwnd, out int x, out int y, out int h)
                || TryMsaaCaret(hwnd, out x, out y, out h))
            {
                Record(root, x, y, h, "win32-caret");
            }
        }
        catch { }
    }

    private void Record(IntPtr rootHwnd, int x, int y, int height, string source)
    {
        lock (_gate)
        {
            _lastRootHwnd = rootHwnd;
            _lastX = x;
            _lastY = y;
            _lastHeight = Math.Clamp(height, 12, 96);
            _lastSource = source;
            _lastTickMs = Environment.TickCount64;
        }
    }

    private static bool TryWin32Caret(IntPtr hwnd, out int x, out int y, out int height)
    {
        x = y = height = 0;
        uint tid = Native.GetWindowThreadProcessId(hwnd, out _);
        if (tid == 0) return false;

        var gui = new Native.GUITHREADINFO { cbSize = Marshal.SizeOf<Native.GUITHREADINFO>() };
        if (!Native.GetGUIThreadInfo(tid, ref gui) || gui.hwndCaret == IntPtr.Zero)
            return false;

        int w = gui.rcCaret.Right - gui.rcCaret.Left;
        int h = gui.rcCaret.Bottom - gui.rcCaret.Top;
        if (h <= 0 || h > 200 || w > 64) return false;

        var pt = new Native.POINT { X = gui.rcCaret.Left, Y = gui.rcCaret.Bottom };
        if (!ClientToScreen(gui.hwndCaret, ref pt))
            return false;

        x = pt.X;
        y = pt.Y;
        height = h;
        return true;
    }

    private static IEnumerable<IntPtr> EnumerateMsaaCandidates(IntPtr targetHwnd, IntPtr targetRoot)
    {
        var seen = new HashSet<IntPtr>();
        if (targetHwnd != IntPtr.Zero && seen.Add(targetHwnd))
            yield return targetHwnd;

        uint tid = Native.GetWindowThreadProcessId(targetHwnd != IntPtr.Zero ? targetHwnd : targetRoot, out _);
        if (tid != 0)
        {
            var gui = new Native.GUITHREADINFO { cbSize = Marshal.SizeOf<Native.GUITHREADINFO>() };
            if (Native.GetGUIThreadInfo(tid, ref gui))
            {
                if (gui.hwndCaret != IntPtr.Zero && seen.Add(gui.hwndCaret))
                    yield return gui.hwndCaret;
                if (gui.hwndFocus != IntPtr.Zero && seen.Add(gui.hwndFocus))
                    yield return gui.hwndFocus;
            }
        }

        if (targetRoot != IntPtr.Zero)
        {
            IntPtr renderHost = FindWindowExW(targetRoot, IntPtr.Zero, "Chrome_RenderWidgetHostHWND", null);
            if (renderHost != IntPtr.Zero && seen.Add(renderHost))
                yield return renderHost;
            if (seen.Add(targetRoot))
                yield return targetRoot;
        }
    }

    private static bool TryMsaaCaret(IntPtr hwnd, out int x, out int y, out int height)
    {
        x = y = height = 0;
        Guid iid = IidIAccessible;
        if (AccessibleObjectFromWindow(hwnd, OBJID_CARET, ref iid, out object? accObj) != 0 || accObj == null)
            return false;
        try
        {
            var acc = (IAccessibleMinimal)accObj;
            acc.accLocation(out int left, out int top, out int width, out int h, 0);
            if (h <= 0 || h > 200 || width > 64) return false;
            if (left == 0 && top == 0) return false;
            x = left;
            y = top + h;
            height = h;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { Marshal.ReleaseComObject(accObj); } catch { }
        }
    }

    private static bool IsInsideWindow(IntPtr hwnd, int x, int y)
    {
        if (!GetWindowRect(hwnd, out Native.RECT rc)) return true;
        return x >= rc.Left - 8 && x <= rc.Right + 8 && y >= rc.Top - 8 && y <= rc.Bottom + 8;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_hook); } catch { }
            _hook = IntPtr.Zero;
        }
        GC.KeepAlive(_eventProc);
    }

    [ComImport, Guid("618736E0-3C3D-11CF-810C-00AA00389B71"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IAccessibleMinimal
    {
        [DispId(-5000)] object? accParent { get; }
        [DispId(-5001)] int accChildCount { get; }
        [DispId(-5002)] object? get_accChild(object varChild);
        [DispId(-5003)] string? get_accName(object varChild);
        [DispId(-5004)] string? get_accValue(object varChild);
        [DispId(-5005)] string? get_accDescription(object varChild);
        [DispId(-5006)] object? get_accRole(object varChild);
        [DispId(-5007)] object? get_accState(object varChild);
        [DispId(-5008)] string? get_accHelp(object varChild);
        [DispId(-5009)] int get_accHelpTopic(out string pszHelpFile, object varChild);
        [DispId(-5010)] string? get_accKeyboardShortcut(object varChild);
        [DispId(-5011)] object? accFocus { get; }
        [DispId(-5012)] object? accSelection { get; }
        [DispId(-5013)] string? get_accDefaultAction(object varChild);
        [DispId(-5014)] void accSelect(int flagsSelect, object varChild);
        [DispId(-5015)] void accLocation(out int pxLeft, out int pyTop, out int pcxWidth, out int pcyHeight, object varChild);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr hmodWinEventProc, Native.WinEventDelegate lpfnWinEventProc,
        uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref Native.POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Native.RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(
        IntPtr hwnd, int dwId, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppvObject);
}
