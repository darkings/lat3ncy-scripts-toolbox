using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Lat3ncyToolbox.Core.Config;
using Microsoft.Win32;

namespace Lat3ncyToolbox.Core.Input;

/// <summary>
/// KDE Plasma 6 KWin-inspired geometric fold-ratio (L / B) + resampled turning-angle shake detector.
/// Pure logic, thread-confined to the RawInput STA actor thread, and 100% unit-testable.
/// </summary>
public sealed class FindMouseShakeDetector
{
    public struct Sample
    {
        public double X;
        public double Y;
        public long Tick;
    }

    public const int WindowMs = 580;
    public const int IdleResetMs = 260;
    public const double MinDiagonalPx = 65.0;
    public const double MaxDiagonalPx = 650.0;
    public const double MinPathPx = 280.0;
    public const double MinSpeedPxPerMs = 0.65;
    public const double MinFoldRatio = 3.35;
    public const double MinTurnAngleRad = 8.64;
    public const double AngleSegmentPx = 14.0;
    public const double MaxNetRatio = 0.45;
    public const double ContinueFoldRatio = 1.80;
    public const double ContinueTurnAngleRad = 3.0;
    public const double ContinuePathPx = 90.0;

    private readonly List<Sample> _samples = new(128);
    private double _curX;
    private double _curY;
    private long _lastMoveTick;
    private bool _hasMove;
    private bool _buttonHeld;

    public long MoveCount { get; private set; }
    public long Triggers { get; private set; }
    public double LastFold { get; private set; }
    public double LastTurnRad { get; private set; }
    public double LastPath { get; private set; }

    public void Reset()
    {
        _samples.Clear();
        _curX = 0;
        _curY = 0;
        _lastMoveTick = 0;
        _hasMove = false;
    }

    public bool ObserveDelta(double dx, double dy, long tickMs, bool buttonDown, bool alreadyEnlarged)
    {
        MoveCount++;
        if (buttonDown)
        {
            _buttonHeld = true;
            Reset();
            return false;
        }
        if (_buttonHeld)
            _buttonHeld = false;

        if (Math.Abs(dx) < 0.001 && Math.Abs(dy) < 0.001)
            return false;

        if (_hasMove && (tickMs - _lastMoveTick > IdleResetMs || tickMs < _lastMoveTick))
            Reset();

        if (!_hasMove)
        {
            _hasMove = true;
            _curX = 0;
            _curY = 0;
            _samples.Add(new Sample { X = 0, Y = 0, Tick = tickMs });
        }

        _curX += dx;
        _curY += dy;
        _lastMoveTick = tickMs;
        _samples.Add(new Sample { X = _curX, Y = _curY, Tick = tickMs });

        long cutoff = tickMs - WindowMs;
        int removeCount = 0;
        while (removeCount < _samples.Count - 1 && _samples[removeCount].Tick < cutoff)
            removeCount++;
        if (removeCount > 0)
            _samples.RemoveRange(0, removeCount);

        if (_samples.Count < 4) return false;

        double minX = _samples[0].X, maxX = _samples[0].X;
        double minY = _samples[0].Y, maxY = _samples[0].Y;
        double path = 0;
        for (int i = 1; i < _samples.Count; i++)
        {
            var a = _samples[i - 1];
            var b = _samples[i];
            path += double.Hypot(b.X - a.X, b.Y - a.Y);
            if (b.X < minX) minX = b.X;
            if (b.X > maxX) maxX = b.X;
            if (b.Y < minY) minY = b.Y;
            if (b.Y > maxY) maxY = b.Y;
        }

        double diag = double.Hypot(maxX - minX, maxY - minY);
        long spanMs = Math.Max(1, _samples[^1].Tick - _samples[0].Tick);
        double speed = path / spanMs;
        double fold = diag > 1e-6 ? path / diag : 0;
        double net = double.Hypot(_samples[^1].X - _samples[0].X, _samples[^1].Y - _samples[0].Y);
        double netRatio = path > 1e-6 ? net / path : 1.0;
        double turnRad = ComputeResampledTurnAngle();

        LastFold = fold;
        LastTurnRad = turnRad;
        LastPath = path;

        if (alreadyEnlarged)
            return path >= ContinuePathPx && (fold >= ContinueFoldRatio || turnRad >= ContinueTurnAngleRad);

        if (diag < MinDiagonalPx || diag > MaxDiagonalPx) return false;
        if (path < MinPathPx || speed < MinSpeedPxPerMs) return false;
        if (netRatio > MaxNetRatio) return false;
        if (fold < MinFoldRatio && turnRad < MinTurnAngleRad) return false;

        Triggers++;
        return true;
    }

    private double ComputeResampledTurnAngle()
    {
        double total = 0;
        double lastX = _samples[0].X;
        double lastY = _samples[0].Y;
        bool hasPrevDir = false;
        double prevDx = 0, prevDy = 0;

        for (int i = 1; i < _samples.Count; i++)
        {
            double dx = _samples[i].X - lastX;
            double dy = _samples[i].Y - lastY;
            double len = double.Hypot(dx, dy);
            if (len < AngleSegmentPx) continue;

            double nx = dx / len;
            double ny = dy / len;
            if (hasPrevDir)
            {
                double dot = Math.Clamp(prevDx * nx + prevDy * ny, -1.0, 1.0);
                total += Math.Acos(dot);
            }
            prevDx = nx;
            prevDy = ny;
            hasPrevDir = true;
            lastX = _samples[i].X;
            lastY = _samples[i].Y;
        }
        return total;
    }
}

/// <summary>
/// Zero-wakeup Find-Mouse cursor scaler hostable directly inside `ImeHudWinUi` (saving 1 CLR process / ~30MB WS)
/// or runnable standalone. Uses `WaitForConnectionAsync(CancellationToken)` for zero idle CPU wakeups.
/// </summary>
public sealed class FindMouseService : IDisposable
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

    private readonly FindMouseShakeDetector _detector = new();
    private readonly Dictionary<string, (long Mtime, IntPtr Handle)> _cursorCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stopCts = new();
    private readonly ManualResetEventSlim _hwndReady = new(false);
    private readonly bool _hostedInHud;
    private readonly string _pipeName;

    private Mutex? _instanceMutex;
    private Thread? _staThread;
    private Thread? _pipeThread;
    private IntPtr _rawHwnd;
    private volatile bool _paused;
    private volatile bool _enlarged;
    private int _animStep;
    private int _animTarget;
    private WndProcDelegate? _wndProcPin;
    private bool _disposed;

    public bool IsActive { get; }

    public static string ComputeAhkPipeName(string repoRoot)
    {
        string normalized = Path.GetFullPath(repoRoot).TrimEnd('\\', '/').ToLowerInvariant();
        byte[] utf8 = Encoding.UTF8.GetBytes(normalized);
        uint hash = 2166136261u;
        foreach (byte b in utf8)
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return $"Lat3ncyFindMouse-{hash:x8}";
    }

    public FindMouseService(string repoRoot, bool hostedInHud = true, string? pipeNameOverride = null)
    {
        _hostedInHud = hostedInHud;
        string canonical = RepoLocator.CanonicalizePath(repoRoot);
        string repoHash = RepoLocator.ComputeRepoHashHex(canonical, 16);
        _pipeName = string.IsNullOrWhiteSpace(pipeNameOverride) ? ComputeAhkPipeName(canonical) : pipeNameOverride;
        bool findMouseEnabled = true;
        try
        {
            var (values, _) = ControlsStore.ReadSnapshot(canonical);
            if (values.TryGetValue("feature_FindMouse_enabled", out object? val) && val is bool b)
                findMouseEnabled = b;
        }
        catch { }
        _paused = !findMouseEnabled;

        string mutexName = $"Local\\Lat3ncyFindMouseHost-{repoHash}";
        var mutex = new Mutex(true, mutexName, out bool created);
        if (!created && hostedInHud)
        {
            mutex.Dispose();
            TryStopStandalonePipe(_pipeName);
            for (int attempt = 0; attempt < 12; attempt++)
            {
                Thread.Sleep(100);
                var retry = new Mutex(true, mutexName, out created);
                if (created)
                {
                    mutex = retry;
                    break;
                }
                retry.Dispose();
            }
        }
        if (!created)
        {
            if (!_hostedInHud) mutex.Dispose();
            IsActive = false;
            return;
        }

        _instanceMutex = mutex;
        IsActive = true;

        _staThread = new Thread(RunRawInputActorLoop)
        {
            IsBackground = true,
            Name = "FindMouseActor"
        };
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();

        _pipeThread = new Thread(ServeNamedPipe)
        {
            IsBackground = true,
            Name = "FindMousePipe"
        };
        _pipeThread.Start();
    }

    private static void TryStopStandalonePipe(string pipeName)
    {
        try
        {
            string status;
            using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
            {
                client.Connect(300);
                byte[] cmd = Encoding.UTF8.GetBytes("status\n");
                client.Write(cmd, 0, cmd.Length);
                client.Flush();
                byte[] buf = new byte[256];
                int n = client.Read(buf, 0, buf.Length);
                status = n > 0 ? Encoding.UTF8.GetString(buf, 0, n) : "";
            }
            if (status.Contains("hosted=1", StringComparison.OrdinalIgnoreCase))
                return;

            using var stopClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
            stopClient.Connect(300);
            byte[] stopCmd = Encoding.UTF8.GetBytes("stop\n");
            stopClient.Write(stopCmd, 0, stopCmd.Length);
            stopClient.Flush();
        }
        catch { }
    }

    private void ServeNamedPipe()
    {
        var security = new PipeSecurity();
        var userSid = WindowsIdentity.GetCurrent().User;
        if (userSid != null)
            security.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.FullControl, AccessControlType.Allow));

        while (!_stopCts.IsCancellationRequested)
        {
            try
            {
                using var server = NamedPipeServerStreamAcl.Create(
                    _pipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 512,
                    outBufferSize: 512,
                    security);

                server.WaitForConnectionAsync(_stopCts.Token).GetAwaiter().GetResult();

                byte[] buf = new byte[256];
                int read;
                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(_stopCts.Token))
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
                if (_stopCts.IsCancellationRequested) break;
                try { _stopCts.Token.WaitHandle.WaitOne(50); } catch { break; }
            }
        }
    }

    private string HandleControlCommand(string cmd) =>
        cmd switch
        {
            "ping" => "ok",
            "pause" => PostActorMessage(WM_APP_PAUSE) ? "ok" : "err",
            "resume" => PostActorMessage(WM_APP_RESUME) ? "ok" : "err",
            "large" => PostActorMessage(WM_APP_LARGE) ? "ok" : "err",
            "rest" => PostActorMessage(WM_APP_REST) ? "ok" : "err",
            "stop" => PostActorMessage(_hostedInHud ? WM_APP_PAUSE : WM_APP_STOP) ? "ok" : "err",
            "status" => $"ok|hosted={(_hostedInHud ? 1 : 0)}|paused={(_paused ? 1 : 0)}|enlarged={(_enlarged ? 1 : 0)}|triggers={_detector.Triggers}",
            _ => "unknown"
        };

    private bool PostActorMessage(uint msg)
    {
        IntPtr hwnd = Volatile.Read(ref _rawHwnd);
        return hwnd != IntPtr.Zero && PostMessageW(hwnd, msg, IntPtr.Zero, IntPtr.Zero);
    }

    private void RunRawInputActorLoop()
    {
        try
        {
            _wndProcPin = RawWndProc;
            IntPtr hInstance = GetModuleHandleW(null);
            string className = $"Lat3ncyFindMouseHosted_{Environment.ProcessId}_{Environment.CurrentManagedThreadId}";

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
            _hwndReady.Set();
            if (hwnd == IntPtr.Zero || _stopCts.IsCancellationRequested)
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
        }
        finally
        {
            Volatile.Write(ref _rawHwnd, IntPtr.Zero);
            _hwndReady.Set();
            if (_enlarged) RestoreAllCursors();
            ClearCursorCache();
        }
    }

    private IntPtr RawWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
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
                _detector.Reset();
                if (_enlarged) RestoreAllCursors();
                return IntPtr.Zero;

            case WM_APP_RESUME:
                _paused = false;
                _detector.Reset();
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

    private void HandleRawMouseInput(IntPtr hRawInput)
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

            if (_detector.ObserveDelta(dx, dy, Environment.TickCount64, buttonDown, _enlarged))
                TriggerEnlarge(_rawHwnd);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private void TriggerEnlarge(IntPtr hwnd)
    {
        _animTarget = ScaleSteps;
        SetTimer(hwnd, new UIntPtr(AnimTimerId), 16, IntPtr.Zero);
        SetTimer(hwnd, new UIntPtr(RestoreTimerId), RestoreDelayMs, IntPtr.Zero);
    }

    private void StepAnimation(IntPtr hwnd)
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

    private void ApplyScaledSize(int size)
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

    private bool ApplyOneCursor(string path, uint cursorId, int size)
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

    private IntPtr GetCachedCursorCopy(string path, uint fallbackOcrId, int size)
    {
        bool hasFile = !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        long mtime = hasFile ? File.GetLastWriteTimeUtc(path).Ticks : 0;
        string key = hasFile ? $"{path}|{size}" : $"#builtin:{fallbackOcrId}|{size}";

        if (_cursorCache.TryGetValue(key, out var cached) && cached.Mtime == mtime && cached.Handle != IntPtr.Zero)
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
            if (_cursorCache.TryGetValue(key, out var old) && old.Handle != IntPtr.Zero && old.Handle != loaded)
                DestroyCursor(old.Handle);
            _cursorCache[key] = (mtime, loaded);
        }
        return copy != IntPtr.Zero ? copy : loaded;
    }

    private void RestoreAllCursors()
    {
        SystemParametersInfoW(SPI_SETCURSORS, 0, IntPtr.Zero, 0);
        _enlarged = false;
        _animStep = 0;
        _animTarget = 0;
    }

    private void ClearCursorCache()
    {
        foreach (var entry in _cursorCache.Values)
        {
            if (entry.Handle != IntPtr.Zero) DestroyCursor(entry.Handle);
        }
        _cursorCache.Clear();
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopCts.Cancel();
        if (_staThread != null)
        {
            _hwndReady.Wait(TimeSpan.FromMilliseconds(500));
            PostActorMessage(WM_APP_STOP);
            try { _staThread.Join(1500); } catch { }
        }
        try { _pipeThread?.Join(500); } catch { }
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        try { _instanceMutex?.Dispose(); } catch { }
        _instanceMutex = null;
        _hwndReady.Dispose();
        _stopCts.Dispose();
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
