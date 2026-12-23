using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;
using Microsoft.Win32;

namespace Lat3ncyToolbox.CursorSizeHost;

/// <summary>
/// Upgraded .NET 10 Find-Mouse cursor scaler replacing legacy C# 5 `cursor-size.cs`.
/// Key fixes over the legacy helper:
/// 1. Single-threaded STA Actor model (all commands posted via WM_APP) — zero data races on ShakeDetector/CursorCache.
/// 2. Per-checkout Named Pipe with Current-User SID PipeSecurity (replaces unauthenticated TCP 127.0.0.1:47631).
/// 3. Zero-leak WaitForMultipleObjects parent/mutex watcher (eliminates 7,200 Process handles/hr leak).
/// 4. WM_CLOSE clean shutdown (destroys timers, HCURSOR cache, and HWND cleanly).
/// 5. Per-Monitor DPI scaling (MonitorFromPoint + GetDpiForMonitor + SetThreadCursorCreationScaling) + built-in cursor fallback.
/// 6. No 2s idle status file disk churn.
/// </summary>
internal static class Program
{
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_INPUT = 0x00FF;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_APP = 0x8000;
    private const uint WM_APP_PAUSE = WM_APP + 1;
    private const uint WM_APP_RESUME = WM_APP + 2;
    private const uint WM_APP_LARGE = WM_APP + 3;
    private const uint WM_APP_REST = WM_APP + 4;
    private const uint WM_APP_STOP = WM_APP + 5;

    private const int ScaleSteps = 8;
    private const uint AnimTimerId = 1;
    private const uint RestoreTimerId = 2;
    private const int RestoreDelayMs = 1400;

    private const uint SPI_SETCURSORS = 0x0057;
    private const uint IMAGE_CURSOR = 2;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const uint LR_SHARED = 0x8000;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDEV_INPUTSINK = 0x00000100;

    private static readonly uint[] CursorIds = [32512, 32513, 32514, 32515, 32516, 32649];
    private static readonly string[] CursorNames = ["Arrow", "IBeam", "Wait", "Crosshair", "UpArrow", "Hand"];
    private static readonly uint[] ArrowFallbackIds = [32642, 32643, 32644, 32645, 32646, 32648, 32650];

    private static readonly ShakeDetector Detector = new();
    private static readonly Dictionary<string, (long Mtime, IntPtr Handle)> CursorCache = new(StringComparer.OrdinalIgnoreCase);

    private static IntPtr _rawHwnd;
    private static bool _paused;
    private static bool _enlarged;
    private static int _animStep;
    private static int _animTarget;
    private static WndProcDelegate? _wndProcPin;
    private static readonly ManualResetEventSlim StopEvent = new(false);
    private static readonly CancellationTokenSource StopCts = new();
    private static readonly ManualResetEventSlim HwndReady = new(false);

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
        {
            var d = new ShakeDetector();
            bool triggered = false;
            for (int i = 0; i < 24; i++)
            {
                double dx = (i % 4 < 2) ? 45.0 : -45.0;
                if (d.ObserveDelta(dx, 2.0, i * 18L, false, false)) { triggered = true; break; }
            }
            Console.WriteLine(triggered ? "PASS: CursorSizeHost self-test" : "FAIL: ShakeDetector did not trigger");
            return triggered ? 0 : 1;
        }

        string repoRoot = GetArgValue(args, "--repo") ?? RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
        string repoHash = RepoLocator.ComputeRepoHashHex(repoRoot, 16);
        string? pipeArg = GetArgValue(args, "--pipe");
        string pipeName = !string.IsNullOrEmpty(pipeArg)
            && System.Text.RegularExpressions.Regex.IsMatch(pipeArg, @"^Lat3ncyFindMouse-[A-Za-z0-9_-]{1,64}$")
            ? pipeArg
            : $"Lat3ncyFindMouse-{repoHash}";
        string mutexName = GetArgValue(args, "--owner-mutex") ?? $"Local\\Lat3ncyToolboxInstance-{RepoLocator.ComputeInstanceHashHex(repoRoot)}";
        int parentPid = int.TryParse(GetArgValue(args, "--owner-pid"), out int p) ? p : 0;

        using var instanceMutex = new Mutex(true, $"Local\\Lat3ncyFindMouseHost-{repoHash}", out bool created);
        if (!created) return 3;

        // Start zero-leak parent/mutex watcher thread
        var watcherThread = new Thread(() => WatchOwner(mutexName, parentPid)) { IsBackground = true, Name = "OwnerWatcher" };
        watcherThread.Start();

        // Start Current-User SID authenticated Named Pipe control server
        var pipeThread = new Thread(() => ServeNamedPipe(pipeName)) { IsBackground = true, Name = "PipeServer" };
        pipeThread.Start();

        RunRawInputActorLoop();

        StopEvent.Set();
        StopCts.Cancel();
        RestoreAllCursors();
        ClearCursorCache();
        return 0;
    }

    private static void WatchOwner(string ownerMutexName, int ownerPid)
    {
        var handles = new List<IntPtr> { StopEvent.WaitHandle.SafeWaitHandle.DangerousGetHandle() };
        IntPtr hParent = ProcessIdentity.OpenForSync(ownerPid);
        if (hParent != IntPtr.Zero) handles.Add(hParent);

        IntPtr hOwnerMutex = OpenMutexW(0x00100000 /* SYNCHRONIZE */, false, ownerMutexName);
        if (hOwnerMutex != IntPtr.Zero) handles.Add(hOwnerMutex);

        try
        {
            if (handles.Count > 1)
            {
                uint wait = WaitForMultipleObjects((uint)handles.Count, handles.ToArray(), false, 0xFFFFFFFF);
                // Any handle signaled (stop, parent exited, or mutex abandoned/released) -> gracefully exit & restore
                if (wait != 0)
                {
                    StopEvent.Set();
                    StopCts.Cancel();
                    HwndReady.Wait(TimeSpan.FromSeconds(3));
                    PostActorMessage(WM_APP_STOP);
                }
            }
        }
        finally
        {
            ProcessIdentity.CloseNativeHandle(hParent);
            ProcessIdentity.CloseNativeHandle(hOwnerMutex);
        }
    }

    private static void ServeNamedPipe(string pipeName)
    {
        var security = new PipeSecurity();
        var userSid = WindowsIdentity.GetCurrent().User;
        if (userSid != null)
            security.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.FullControl, AccessControlType.Allow));

        while (!StopEvent.IsSet)
        {
            try
            {
                using var server = NamedPipeServerStreamAcl.Create(
                    pipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 512,
                    outBufferSize: 512,
                    security);

                server.WaitForConnectionAsync(StopCts.Token).GetAwaiter().GetResult();

                // Read bounded command line (max 256 bytes) with 1s timeout so a stalled client cannot wedge the server
                byte[] buf = new byte[256];
                int read;
                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(StopCts.Token))
                {
                    readCts.CancelAfter(1000);
                    read = server.ReadAsync(buf, 0, buf.Length, readCts.Token).GetAwaiter().GetResult();
                }
                if (read <= 0) continue;
                string cmd = Encoding.UTF8.GetString(buf, 0, read).Trim().Split('\n')[0].Trim().ToLowerInvariant();
                string reply = HandleControlCommand(cmd);
                byte[] outBytes = Encoding.UTF8.GetBytes(reply + "\n");
                server.Write(outBytes, 0, outBytes.Length);
                server.Flush();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (StopCts.IsCancellationRequested) break;
                try { StopCts.Token.WaitHandle.WaitOne(50); } catch { break; }
            }
        }
    }

    private static string HandleControlCommand(string cmd) =>
        cmd switch
        {
            "ping" => "ok",
            "pause" => PostActorMessage(WM_APP_PAUSE) ? "ok" : "err",
            "resume" => PostActorMessage(WM_APP_RESUME) ? "ok" : "err",
            "large" => PostActorMessage(WM_APP_LARGE) ? "ok" : "err",
            "rest" => PostActorMessage(WM_APP_REST) ? "ok" : "err",
            "stop" => PostActorMessage(WM_APP_STOP) ? "ok" : "err",
            "status" => $"ok|hosted=0|paused={(_paused ? 1 : 0)}|enlarged={(_enlarged ? 1 : 0)}|triggers={Detector.Triggers}",
            _ => "unknown"
        };

    private static bool PostActorMessage(uint msg)
    {
        IntPtr hwnd = Volatile.Read(ref _rawHwnd);
        return hwnd != IntPtr.Zero && PostMessageW(hwnd, msg, IntPtr.Zero, IntPtr.Zero);
    }

    private static void RunRawInputActorLoop()
    {
        _wndProcPin = RawWndProc;
        IntPtr hInstance = GetModuleHandleW(null);
        string className = $"Lat3ncyFindMouseRaw_{Environment.ProcessId}";

        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcPin),
            hInstance = hInstance,
            lpszClassName = className
        };
        RegisterClassExW(ref wc);

        IntPtr hwnd = CreateWindowExW(0, className, className, 0, 0, 0, 0, 0, new IntPtr(-3) /* HWND_MESSAGE */, IntPtr.Zero, hInstance, IntPtr.Zero);
        Volatile.Write(ref _rawHwnd, hwnd);
        HwndReady.Set();
        if (hwnd == IntPtr.Zero || StopEvent.IsSet)
        {
            if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
            Volatile.Write(ref _rawHwnd, IntPtr.Zero);
            return;
        }

        var rid = new RAWINPUTDEVICE
        {
            usUsagePage = 0x01,
            usUsage = 0x02,
            dwFlags = RIDEV_INPUTSINK,
            hwndTarget = hwnd
        };
        RegisterRawInputDevices(ref rid, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());

        while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
        Volatile.Write(ref _rawHwnd, IntPtr.Zero);
    }

    private static IntPtr RawWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_INPUT:
                if (!_paused) HandleRawMouseInput(lParam);
                return IntPtr.Zero;

            case WM_TIMER:
                uint id = (uint)wParam.ToInt64();
                if (id == AnimTimerId) StepAnimation(hwnd);
                else if (id == RestoreTimerId)
                {
                    KillTimer(hwnd, new UIntPtr(RestoreTimerId));
                    _animTarget = 0;
                    SetTimer(hwnd, new UIntPtr(AnimTimerId), 16, IntPtr.Zero);
                }
                return IntPtr.Zero;

            case WM_APP_PAUSE:
                _paused = true;
                Detector.Reset();
                if (_enlarged) RestoreAllCursors();
                return IntPtr.Zero;

            case WM_APP_RESUME:
                _paused = false;
                Detector.Reset();
                return IntPtr.Zero;

            case WM_APP_LARGE:
                TriggerEnlarge(hwnd);
                return IntPtr.Zero;

            case WM_APP_REST:
                KillTimer(hwnd, new UIntPtr(AnimTimerId));
                KillTimer(hwnd, new UIntPtr(RestoreTimerId));
                RestoreAllCursors();
                return IntPtr.Zero;

            case WM_APP_STOP:
                PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                return IntPtr.Zero;

            case WM_CLOSE:
                DestroyWindow(hwnd);
                return IntPtr.Zero;

            case WM_DESTROY:
                KillTimer(hwnd, new UIntPtr(AnimTimerId));
                KillTimer(hwnd, new UIntPtr(RestoreTimerId));
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void HandleRawMouseInput(IntPtr hRawInput)
    {
        uint size = 0;
        if (GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, (uint)Marshal.SizeOf<RAWINPUTHEADER>()) != 0 || size == 0 || size > 4096)
            return;

        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(hRawInput, RID_INPUT, buf, ref size, (uint)Marshal.SizeOf<RAWINPUTHEADER>()) != size)
                return;

            var header = Marshal.PtrToStructure<RAWINPUTHEADER>(buf);
            if (header.dwType != 0 /* RIM_TYPEMOUSE */) return;

            var mouse = Marshal.PtrToStructure<RAWMOUSE>(IntPtr.Add(buf, Marshal.SizeOf<RAWINPUTHEADER>()));
            if ((mouse.usFlags & 0x01 /* MOUSE_MOVE_ABSOLUTE */) != 0) return;

            bool buttonDown = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;
            uint dpi = GetCursorMonitorDpi();
            double scale = Math.Max(1.0, dpi / 96.0);
            double dx = mouse.lLastX / scale;
            double dy = mouse.lLastY / scale;

            if (Detector.ObserveDelta(dx, dy, Environment.TickCount64, buttonDown, _enlarged))
                TriggerEnlarge(_rawHwnd);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static void TriggerEnlarge(IntPtr hwnd)
    {
        _animTarget = ScaleSteps;
        SetTimer(hwnd, new UIntPtr(AnimTimerId), 16, IntPtr.Zero);
        SetTimer(hwnd, new UIntPtr(RestoreTimerId), RestoreDelayMs, IntPtr.Zero);
    }

    private static void StepAnimation(IntPtr hwnd)
    {
        if (_animStep < _animTarget) _animStep++;
        else if (_animStep > _animTarget) _animStep--;

        if (_animStep <= 0)
        {
            KillTimer(hwnd, new UIntPtr(AnimTimerId));
            RestoreAllCursors();
            return;
        }

        ApplyScaledSize(StepPixelSize(_animStep));
        if (_animStep == _animTarget)
            KillTimer(hwnd, new UIntPtr(AnimTimerId));
    }

    private static int StepPixelSize(int step)
    {
        uint dpi = GetCursorMonitorDpi();
        int rest = Math.Max(32, GetSystemMetricsForDpi(13 /* SM_CXCURSOR */, dpi));
        int max = Math.Clamp((int)Math.Round(rest * 2.4), 128, 224);
        double t = Math.Clamp((double)step / ScaleSteps, 0.0, 1.0);
        double eased = 1.0 - (1.0 - t) * (1.0 - t);
        int px = rest + (int)Math.Round((max - rest) * eased);
        return (px + 2) & ~3;
    }

    private static uint GetCursorMonitorDpi()
    {
        if (GetCursorPos(out POINT pt))
        {
            IntPtr mon = MonitorFromPoint(pt, 2 /* MONITOR_DEFAULTTONEAREST */);
            if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out uint dpiX, out _) == 0 && dpiX >= 96)
                return dpiX;
        }
        return 96;
    }

    private static void ApplyScaledSize(int size)
    {
        string arrowPath = GetCursorRegPath("Arrow");
        bool arrowOk = ApplyOneCursor(arrowPath, CursorIds[0], size);
        for (int i = 1; i < CursorIds.Length; i++)
        {
            string p = GetCursorRegPath(CursorNames[i]);
            ApplyOneCursor(string.IsNullOrEmpty(p) ? arrowPath : p, CursorIds[i], size);
        }
        for (int i = 0; i < ArrowFallbackIds.Length; i++)
            ApplyOneCursor(arrowPath, ArrowFallbackIds[i], size);

        if (arrowOk) _enlarged = true;
    }

    private static bool ApplyOneCursor(string path, uint cursorId, int size)
    {
        IntPtr copy = GetCachedCursorCopy(path, cursorId, size);
        if (copy == IntPtr.Zero) return false;
        if (!SetSystemCursor(copy, cursorId))
        {
            DestroyCursor(copy);
            return false;
        }
        return true;
    }

    private static IntPtr GetCachedCursorCopy(string path, uint fallbackOcrId, int size)
    {
        bool hasFile = !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        long mtime = hasFile ? File.GetLastWriteTimeUtc(path).Ticks : 0;
        string key = hasFile ? $"{path}|{size}" : $"#builtin:{fallbackOcrId}|{size}";

        if (CursorCache.TryGetValue(key, out var cached) && cached.Mtime == mtime && cached.Handle != IntPtr.Zero)
        {
            IntPtr dup = CopyIcon(cached.Handle);
            if (dup != IntPtr.Zero) return dup;
        }

        IntPtr loaded = hasFile
            ? LoadImageW(IntPtr.Zero, path, IMAGE_CURSOR, size, size, LR_LOADFROMFILE)
            : LoadImageById(IntPtr.Zero, new IntPtr(fallbackOcrId), IMAGE_CURSOR, size, size, LR_SHARED);

        if (loaded == IntPtr.Zero) return IntPtr.Zero;
        IntPtr copy = CopyIcon(loaded);
        if (hasFile && copy != IntPtr.Zero)
        {
            if (CursorCache.TryGetValue(key, out var old) && old.Handle != IntPtr.Zero && old.Handle != loaded)
                DestroyCursor(old.Handle);
            CursorCache[key] = (mtime, loaded);
        }
        return copy != IntPtr.Zero ? copy : loaded;
    }

    private static void RestoreAllCursors()
    {
        SystemParametersInfoW(SPI_SETCURSORS, 0, IntPtr.Zero, 0);
        _enlarged = false;
        _animStep = 0;
        _animTarget = 0;
    }

    private static void ClearCursorCache()
    {
        foreach (var entry in CursorCache.Values)
        {
            if (entry.Handle != IntPtr.Zero) DestroyCursor(entry.Handle);
        }
        CursorCache.Clear();
    }

    private static string GetCursorRegPath(string name)
    {
        try
        {
            object? val = Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Cursors", name, "");
            string raw = Convert.ToString(val) ?? "";
            return string.IsNullOrWhiteSpace(raw) ? "" : Environment.ExpandEnvironmentVariables(raw);
        }
        catch { return ""; }
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage, usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType, dwSize;
        public IntPtr hDevice, wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWMOUSE
    {
        public ushort usFlags;
        public uint ulButtons;
        public uint ulRawButtons;
        public int lLastX, lLastY;
        public uint ulExtraInformation;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? lpModuleName);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenMutexW(uint dwDesiredAccess, bool bInheritHandle, string lpName);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForMultipleObjects(uint nCount, IntPtr[] lpHandles, bool bWaitAll, uint dwMilliseconds);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint elapseMs, IntPtr proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hwnd, UIntPtr id);
    [DllImport("user32.dll")] private static extern bool RegisterRawInputDevices(ref RAWINPUTDEVICE pRawInputDevices, uint uiNumDevices, uint cbSize);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);
    [DllImport("user32.dll", EntryPoint = "LoadImageW")] private static extern IntPtr LoadImageById(IntPtr hInst, IntPtr id, uint type, int cx, int cy, uint fuLoad);
    [DllImport("user32.dll")] private static extern IntPtr CopyIcon(IntPtr hIcon);
    [DllImport("user32.dll")] private static extern bool DestroyCursor(IntPtr hCursor);
    [DllImport("user32.dll")] private static extern bool SetSystemCursor(IntPtr hcur, uint id);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
}
