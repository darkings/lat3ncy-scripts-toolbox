using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

public sealed class ShakeDetector {
  public struct Sample {
    public double X;
    public double Y;
    public long Tick;
  }

  // KDE Plasma 6 KWin-inspired geometric fold-ratio (L / B) + resampled turning-angle model.
  // All distance/speed thresholds are in logical 96-DPI pixels (scaled by screen DPI at runtime).
  public const int WindowMs = 580;
  public const int IdleResetMs = 260;
  public const double MinDiagonalPx = 65.0;
  public const double MaxDiagonalPx = 650.0;
  public const double MinPathPx = 280.0;
  public const double MinSpeedPxPerMs = 0.65;
  public const double MinFoldRatio = 3.35;       // L / B: straight=1.0, U-turn<=2.0, shake>=3.35
  public const double MinTurnAngleRad = 8.64;    // ~2.75 * PI (~3 reversals or ~1.4 circles)
  public const double AngleSegmentPx = 14.0;     // Resample step to ignore pixel-quantization noise
  public const double MaxNetRatio = 0.45;
  public const double ContinueFoldRatio = 1.80;
  public const double ContinueTurnAngleRad = 3.0;
  public const double ContinuePathPx = 90.0;

  readonly List<Sample> _samples = new List<Sample>(128);
  double _curX = 0.0;
  double _curY = 0.0;
  long _lastMoveTick = 0;
  bool _hasMove = false;
  bool _buttonHeld = false;
  long _lastButtonUpTick = 0;

  public long MoveCount;
  public long ButtonBlocks;
  public long IdleResets;
  public long SpanResets;
  public long SlowRejects;
  public long SmallSpanRejects;
  public long NetRejects;
  public long Triggers;
  public double LastFold;
  public double LastTurnRad;
  public double LastPath;
  public double LastDiagonal;
  public double LastNetRatio;
  public long LastWindowMs;
  public string LastRejectKind = "none";

  public long LastButtonUpTick { get { return _lastButtonUpTick; } }

  public void Reset() {
    _samples.Clear();
    _curX = 0.0;
    _curY = 0.0;
    _lastMoveTick = 0;
    _hasMove = false;
  }

  public bool ObserveDelta(double dx, double dy, long tickMs, bool buttonDown, bool alreadyEnlarged) {
    MoveCount++;
    if (buttonDown) {
      if (!_buttonHeld) {
        ButtonBlocks++;
        _buttonHeld = true;
      }
      Reset();
      return false;
    }
    if (_buttonHeld) {
      _buttonHeld = false;
      _lastButtonUpTick = tickMs;
    }

    if (Math.Abs(dx) < 0.001 && Math.Abs(dy) < 0.001) {
      return false;
    }

    if (_hasMove && (tickMs - _lastMoveTick > IdleResetMs || tickMs < _lastMoveTick)) {
      if (_samples.Count > 1) IdleResets++;
      Reset();
    }

    if (!_hasMove) {
      _hasMove = true;
      _curX = 0.0;
      _curY = 0.0;
      _samples.Add(new Sample { X = 0.0, Y = 0.0, Tick = tickMs });
    }

    _curX += dx;
    _curY += dy;
    _lastMoveTick = tickMs;
    _samples.Add(new Sample { X = _curX, Y = _curY, Tick = tickMs });

    long cutoff = tickMs - WindowMs;
    int removeCount = 0;
    while (removeCount < _samples.Count - 1 && _samples[removeCount].Tick < cutoff) {
      removeCount++;
    }
    if (removeCount > 0) {
      _samples.RemoveRange(0, removeCount);
    }

    if (_samples.Count < 4) return false;

    double minX = _samples[0].X, maxX = _samples[0].X;
    double minY = _samples[0].Y, maxY = _samples[0].Y;
    double path = 0.0;
    for (int i = 1; i < _samples.Count; i++) {
      double sx = _samples[i].X - _samples[i - 1].X;
      double sy = _samples[i].Y - _samples[i - 1].Y;
      path += Math.Sqrt(sx * sx + sy * sy);
      if (_samples[i].X < minX) minX = _samples[i].X;
      if (_samples[i].X > maxX) maxX = _samples[i].X;
      if (_samples[i].Y < minY) minY = _samples[i].Y;
      if (_samples[i].Y > maxY) maxY = _samples[i].Y;
    }

    double spanX = maxX - minX;
    double spanY = maxY - minY;
    double diag = Math.Sqrt(spanX * spanX + spanY * spanY);
    if (diag > MaxDiagonalPx) {
      SpanResets++;
      Reset();
      return false;
    }

    double fold = diag > 1.0 ? (path / diag) : 0.0;
    double turnRad = ComputeTurningAngle(_samples);

    Sample first = _samples[0];
    Sample last = _samples[_samples.Count - 1];
    long dur = last.Tick - first.Tick;
    double netX = last.X - first.X;
    double netY = last.Y - first.Y;
    double net = Math.Sqrt(netX * netX + netY * netY);
    double netRatio = path > 0.0 ? (net / path) : 1.0;

    LastFold = fold;
    LastTurnRad = turnRad;
    LastPath = path;
    LastDiagonal = diag;
    LastNetRatio = netRatio;
    LastWindowMs = dur;

    if (alreadyEnlarged) {
      if (fold >= ContinueFoldRatio && turnRad >= ContinueTurnAngleRad && path >= ContinuePathPx && diag >= MinDiagonalPx * 0.6) {
        Reset();
        return true;
      }
      return false;
    }

    if (fold < MinFoldRatio || turnRad < MinTurnAngleRad) {
      return false;
    }

    if (path < MinPathPx || diag < MinDiagonalPx) {
      SmallSpanRejects++;
      LastRejectKind = "small";
      return false;
    }

    if (dur > 0 && (path / dur) < MinSpeedPxPerMs) {
      SlowRejects++;
      LastRejectKind = "slow";
      return false;
    }

    if (netRatio > MaxNetRatio) {
      NetRejects++;
      LastRejectKind = "net";
      return false;
    }

    Triggers++;
    LastRejectKind = "hit";
    Reset();
    return true;
  }

  // Resamples the trajectory at AngleSegmentPx intervals and sums absolute direction changes.
  // 180-deg reversal = PI rad; 90-deg turn = PI/2 rad; full circle = 2*PI rad.
  static double ComputeTurningAngle(List<Sample> samples) {
    if (samples.Count < 3) return 0.0;
    double anchorX = samples[0].X;
    double anchorY = samples[0].Y;
    bool hasPrevDir = false;
    double prevUx = 0.0, prevUy = 0.0;
    double totalAngle = 0.0;

    for (int i = 1; i < samples.Count; i++) {
      double vx = samples[i].X - anchorX;
      double vy = samples[i].Y - anchorY;
      double len = Math.Sqrt(vx * vx + vy * vy);
      if (len < AngleSegmentPx) continue;

      double ux = vx / len;
      double uy = vy / len;
      if (hasPrevDir) {
        double dot = prevUx * ux + prevUy * uy;
        if (dot > 1.0) dot = 1.0;
        else if (dot < -1.0) dot = -1.0;
        totalAngle += Math.Acos(dot);
      }
      prevUx = ux;
      prevUy = uy;
      hasPrevDir = true;
      anchorX = samples[i].X;
      anchorY = samples[i].Y;
    }
    return totalAngle;
  }

  public static bool RunSelfTests(out string summary) {
    var sb = new StringBuilder();
    bool ok = true;

    // 1. Horizontal shake (2 back-and-forth cycles = 4 strokes) must trigger.
    var d1 = new ShakeDetector();
    bool hit1 = false;
    double[] hx = { 90, -100, 100, -100, 90 };
    for (int i = 0; i < hx.Length; i++) {
      hit1 = d1.ObserveDelta(hx[i], 2, 1000 + i * 55, false, false) || hit1;
    }
    if (!hit1) { ok = false; sb.AppendLine("FAIL: horizontal shake did not trigger"); }
    if (d1.LastNetRatio > 1.0001) { ok = false; sb.AppendLine("FAIL: horizontal netRatio > 1"); }

    // 2. Diagonal 45-degree shake must trigger identically (rotation-invariant).
    var d2 = new ShakeDetector();
    bool hit2 = false;
    for (int i = 0; i < hx.Length; i++) {
      double d = hx[i] * 0.7071;
      hit2 = d2.ObserveDelta(d, d, 2000 + i * 55, false, false) || hit2;
    }
    if (!hit2) { ok = false; sb.AppendLine("FAIL: diagonal shake did not trigger"); }

    // 3. Fast circular shake (~1.75 circles) must trigger.
    var d3 = new ShakeDetector();
    bool hit3 = false;
    double prevX = 55.0, prevY = 0.0;
    for (int step = 1; step <= 22; step++) {
      double angle = step * (Math.PI / 5.0);
      double cx = Math.Cos(angle) * 55.0;
      double cy = Math.Sin(angle) * 55.0;
      hit3 = d3.ObserveDelta(cx - prevX, cy - prevY, 3000 + step * 18, false, false) || hit3;
      prevX = cx; prevY = cy;
    }
    if (!hit3) { ok = false; sb.AppendLine("FAIL: circular shake did not trigger"); }

    // 4. Short up-down movement (e.g. reading / single bounce) must NOT trigger.
    var d4 = new ShakeDetector();
    bool hit4 = false;
    double[] shortVy = { 65, -70, 55 };
    for (int i = 0; i < shortVy.Length; i++) {
      hit4 = d4.ObserveDelta(2, shortVy[i], 4000 + i * 70, false, false) || hit4;
    }
    if (hit4) { ok = false; sb.AppendLine("FAIL: short vertical motion falsely triggered"); }

    // 5. Long travel + small jitter must NOT trigger.
    var d5 = new ShakeDetector();
    bool hit5 = false;
    double[] travel = { 300, -24, 104, -24, 104, -24 };
    for (int i = 0; i < travel.Length; i++) {
      hit5 = d5.ObserveDelta(travel[i], 0, 5000 + i * 40, false, false) || hit5;
    }
    if (hit5) { ok = false; sb.AppendLine("FAIL: travel + jitter falsely triggered"); }
    if (d5.LastNetRatio > 1.0001) { ok = false; sb.AppendLine("FAIL: travel netRatio > 1"); }

    // 6. Move across screen, pause, then genuine in-place shake MUST trigger.
    var d6 = new ShakeDetector();
    d6.ObserveDelta(400, 0, 6000, false, false);
    bool hit6 = false;
    for (int i = 0; i < hx.Length; i++) {
      hit6 = d6.ObserveDelta(hx[i], 0, 6400 + i * 50, false, false) || hit6;
    }
    if (!hit6) { ok = false; sb.AppendLine("FAIL: in-place shake after travel + pause failed"); }

    // 7. Slow aim corrections must NOT trigger.
    var d7 = new ShakeDetector();
    bool hit7 = false;
    for (int i = 0; i < 6; i++) {
      hit7 = d7.ObserveDelta((i % 2 == 0) ? 75 : -75, 0, 7000 + i * 240, false, false) || hit7;
    }
    if (hit7) { ok = false; sb.AppendLine("FAIL: slow aim correction falsely triggered"); }

    // 8. Micro-jitter must NOT trigger.
    var d8 = new ShakeDetector();
    bool hit8 = false;
    for (int i = 0; i < 16; i++) {
      hit8 = d8.ObserveDelta((i % 2 == 0) ? 12 : -12, 0, 8000 + i * 20, false, false) || hit8;
    }
    if (hit8) { ok = false; sb.AppendLine("FAIL: micro-jitter falsely triggered"); }

    // 9. Mouse button held (dragging/selecting) must NOT trigger.
    var d9 = new ShakeDetector();
    bool hit9 = false;
    for (int i = 0; i < hx.Length; i++) {
      hit9 = d9.ObserveDelta(hx[i], 0, 9000 + i * 45, true, false) || hit9;
    }
    if (hit9) { ok = false; sb.AppendLine("FAIL: drag while button held falsely triggered"); }

    // 10. Curved swipe / U-turn / S-curve overshoot must NOT trigger.
    var d10 = new ShakeDetector();
    bool hit10 = false;
    double[,] curve = { { 140, 50 }, { 70, -45 }, { -60, -35 }, { 50, 25 } };
    for (int i = 0; i < curve.GetLength(0); i++) {
      hit10 = d10.ObserveDelta(curve[i, 0], curve[i, 1], 10000 + i * 40, false, false) || hit10;
    }
    if (hit10) { ok = false; sb.AppendLine("FAIL: curved aim adjustment falsely triggered"); }

    if (ok) sb.Append("OK: all 10 ShakeDetector self-tests passed");
    summary = sb.ToString().Trim();
    return ok;
  }
}

public static class Program {
  const uint IMAGE_CURSOR = 2;
  const uint LR_LOADFROMFILE = 0x10;
  const int Port = 47631;
  const uint SPI_SETCURSORS = 0x0057;
  const int HoldMs = 1100;
  const int AnimStepMs = 36;

  const uint WM_INPUT = 0x00FF;
  const uint WM_TIMER = 0x0113;
  const uint WM_DESTROY = 0x0002;
  const uint WM_QUIT = 0x0012;
  const uint RID_INPUT = 0x10000003;
  const uint RIDI_PREPARSEDDATA = 0x20000005;
  const uint RIM_TYPEMOUSE = 0;
  const uint RIM_TYPEHID = 2;
  const uint RIDEV_INPUTSINK = 0x00000100;
  const ushort MOUSE_MOVE_ABSOLUTE = 0x0001;
  const ushort MOUSE_VIRTUAL_DESKTOP = 0x0002;
  const ushort RI_MOUSE_WHEEL = 0x0400;
  const ushort RI_MOUSE_HWHEEL = 0x0800;
  const ushort HID_USAGE_PAGE_DIGITIZER = 0x0D;
  const ushort HID_USAGE_DIGITIZER_TOUCHPAD = 0x05;
  const ushort HID_USAGE_DIGITIZER_CONTACT_COUNT = 0x54;
  const int HIDP_STATUS_SUCCESS = 0x00110000;
  const int MultiTouchSuppressMs = 500;
  const int WheelSuppressMs = 400;
  const int SM_CXSCREEN = 0;
  const int SM_CYSCREEN = 1;
  const int SM_CXVIRTUALSCREEN = 78;
  const int SM_CYVIRTUALSCREEN = 79;
  const uint SYNCHRONIZE = 0x00100000;
  const uint INFINITE = 0xFFFFFFFF;
  static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);
  static readonly IntPtr RestoreTimerId = new IntPtr(1);
  static readonly IntPtr StatusTimerId = new IntPtr(2);
  static readonly IntPtr CursorPollTimerId = new IntPtr(3);
  static readonly IntPtr AnimTimerId = new IntPtr(4);

  // Primary pointer roles: enlarged using their own scheme cursor (fallback to Arrow).
  static readonly uint[] CursorIds = {
    32512, // OCR_NORMAL / Arrow
    32650, // OCR_APPSTARTING
    32651, // OCR_HELP
    32649, // OCR_HAND
    32671, // OCR_PIN
    32672  // OCR_PERSON
  };

  static readonly string[] CursorNames = {
    "Arrow",
    "AppStarting",
    "Help",
    "Hand",
    "Pin",
    "Person"
  };

  // Text/edit/resize roles temporarily mapped to the enlarged Arrow during shake
  // (like macOS, so shaking over text editors or window borders still enlarges visibly).
  static readonly uint[] ArrowFallbackIds = {
    32513, // OCR_IBEAM
    32515, // OCR_CROSS
    32642, // OCR_SIZENWSE
    32643, // OCR_SIZENESW
    32644, // OCR_SIZEWE
    32645, // OCR_SIZENS
    32646  // OCR_SIZEALL
  };

  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  struct WNDCLASSEX {
    public uint cbSize;
    public uint style;
    public WndProcDelegate lpfnWndProc;
    public int cbClsExtra;
    public int cbWndExtra;
    public IntPtr hInstance;
    public IntPtr hIcon;
    public IntPtr hCursor;
    public IntPtr hbrBackground;
    public string lpszMenuName;
    public string lpszClassName;
    public IntPtr hIconSm;
  }

  [StructLayout(LayoutKind.Sequential)]
  struct MSG {
    public IntPtr hwnd;
    public uint message;
    public IntPtr wParam;
    public IntPtr lParam;
    public uint time;
    public int ptX;
    public int ptY;
  }

  [StructLayout(LayoutKind.Sequential)]
  struct RAWINPUTDEVICE {
    public ushort usUsagePage;
    public ushort usUsage;
    public uint dwFlags;
    public IntPtr hwndTarget;
  }

  [StructLayout(LayoutKind.Sequential)]
  struct RAWINPUTHEADER {
    public uint dwType;
    public uint dwSize;
    public IntPtr hDevice;
    public IntPtr wParam;
  }

  [StructLayout(LayoutKind.Sequential)]
  struct RAWMOUSE {
    public ushort usFlags;
    public ushort usPadding;
    public ushort usButtonFlags;
    public ushort usButtonData;
    public uint ulRawButtons;
    public int lLastX;
    public int lLastY;
    public uint ulExtraInformation;
  }

  [StructLayout(LayoutKind.Sequential)]
  struct POINT {
    public int X;
    public int Y;
  }

  delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

  [DllImport("user32.dll")]
  static extern bool SetProcessDpiAwarenessContext(IntPtr value);
  [DllImport("user32.dll")]
  static extern bool GetCursorPos(out POINT lpPoint);
  [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
  static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int cx, int cy, uint flags);
  [DllImport("user32.dll", SetLastError = true)]
  static extern IntPtr CopyIcon(IntPtr hIcon);
  [DllImport("user32.dll", SetLastError = true)]
  static extern bool DestroyCursor(IntPtr cursor);
  [DllImport("user32.dll", SetLastError = true)]
  static extern bool SetSystemCursor(IntPtr cursor, uint id);
  [DllImport("user32.dll")]
  static extern int GetSystemMetrics(int index);
  [DllImport("user32.dll")]
  static extern int GetSystemMetricsForDpi(int index, uint dpi);
  [DllImport("user32.dll", SetLastError = true)]
  static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
  [DllImport("user32.dll")]
  static extern short GetAsyncKeyState(int vKey);
  [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
  static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);
  [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
  static extern IntPtr CreateWindowEx(
    uint exStyle, string className, string windowName, uint style,
    int x, int y, int width, int height,
    IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
  [DllImport("user32.dll", SetLastError = true)]
  static extern bool DestroyWindow(IntPtr hwnd);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  static extern IntPtr DispatchMessage(ref MSG lpMsg);
  [DllImport("user32.dll")]
  static extern void PostQuitMessage(int exitCode);
  [DllImport("user32.dll", SetLastError = true)]
  static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
  [DllImport("user32.dll", SetLastError = true)]
  static extern IntPtr SetTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);
  [DllImport("user32.dll", SetLastError = true)]
  static extern bool KillTimer(IntPtr hWnd, IntPtr uIDEvent);
  [DllImport("user32.dll", SetLastError = true)]
  static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);
  [DllImport("user32.dll", SetLastError = true)]
  static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);
  [DllImport("user32.dll", SetLastError = true)]
  static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, IntPtr pData, ref uint pcbSize);
  [DllImport("hid.dll")]
  static extern int HidP_GetUsageValue(
    int reportType, ushort usagePage, ushort linkCollection, ushort usage,
    out uint usageValue, IntPtr preparsedData, byte[] report, uint reportLength);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
  static extern IntPtr GetModuleHandle(string moduleName);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
  static extern IntPtr OpenMutex(uint access, bool inherit, string name);
  [DllImport("kernel32.dll", SetLastError = true)]
  static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

  sealed class CachedCursor {
    public string Path;
    public long LastWriteTicks;
    public int Size;
    public IntPtr Handle;
  }

  static readonly object ApplyGate = new object();
  static readonly Dictionary<string, CachedCursor> CursorCache = new Dictionary<string, CachedCursor>(StringComparer.OrdinalIgnoreCase);
  static readonly Dictionary<IntPtr, IntPtr> PreparsedCache = new Dictionary<IntPtr, IntPtr>();
  static readonly Queue<string> RecentTraces = new Queue<string>(16);
  static readonly ShakeDetector Detector = new ShakeDetector();
  static readonly Stopwatch Clock = Stopwatch.StartNew();
  static readonly string StatusPath = Path.Combine(Path.GetTempPath(), "lat3ncy-find-mouse-status.txt");
  static readonly string TriggerTracePath = Path.Combine(Path.GetTempPath(), "lat3ncy-find-mouse-triggers.txt");

  static WndProcDelegate _wndProcRoot;
  static IntPtr _rawHwnd = IntPtr.Zero;
  static IntPtr _rawBuffer = IntPtr.Zero;
  static uint _rawBufferSize = 0;
  static bool _hasPrevAbs = false;
  static double _prevAbsX = 0.0;
  static double _prevAbsY = 0.0;
  static bool _hasPrevCursor = false;
  static int _prevCursorX = 0;
  static int _prevCursorY = 0;
  static long _lastRawInputTick = -1000;
  static long _suppressUntilTick = 0;
  static long _rawMoveCount = 0;
  static long _cursorMoveCount = 0;
  static long _ptpReports = 0;
  static long _multiTouchBlocks = 0;
  static long _wheelBlocks = 0;

  // Smooth multi-step scale animation state (0 = restored, 1..ScaleSteps = enlarged steps).
  const int ScaleSteps = 4;
  static int _animStep = 0;
  static int _animTarget = 0;
  static double _dpiScale = 1.0;

  static int parentPid = 0;
  static DateTime parentStarted = DateTime.MinValue;
  static volatile bool _paused = false;
  static volatile bool _enlarged = false;
  static volatile bool _rawInputReady = false;
  static volatile bool _ptpReady = false;
  static volatile int _lastRawError = 0;
  static long _lastTriggerTick = 0;
  static string _lastSizerResult = "idle";

  static int RestSize() {
    int dpi = 96;
    try {
      object value = Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop\WindowMetrics", "AppliedDPI", 96);
      if (value != null) dpi = Convert.ToInt32(value);
    } catch {
      dpi = 96;
    }
    if (dpi < 96) dpi = 96;
    _dpiScale = dpi / 96.0;
    int size = GetSystemMetricsForDpi(13, (uint)dpi);
    return size > 0 ? size : 32;
  }

  static int EnlargeSize() {
    int rest = RestSize();
    int target = Math.Max(128, (int)Math.Round(rest * 2.4));
    return target > 224 ? 224 : target;
  }

  static int StepPixelSize(int step) {
    int rest = RestSize();
    int max = EnlargeSize();
    if (step <= 0) return rest;
    if (step >= ScaleSteps) return max;
    // Ease-out curve for crisp macOS-like grow/shrink feel.
    double t = (double)step / ScaleSteps;
    double eased = 1.0 - (1.0 - t) * (1.0 - t);
    int px = rest + (int)Math.Round((max - rest) * eased);
    // Align to 4px for cleaner bitmap scaling.
    return (px + 2) & ~3;
  }

  static string CursorPath(string name) {
    try {
      object value = Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Cursors", name, "");
      if (value == null) return "";
      string raw = Convert.ToString(value);
      return string.IsNullOrEmpty(raw) ? "" : Environment.ExpandEnvironmentVariables(raw);
    } catch {
      return "";
    }
  }

  static IntPtr GetCachedCursorCopy(string path, int size) {
    if (string.IsNullOrEmpty(path) || !File.Exists(path)) return IntPtr.Zero;
    long mtime = 0;
    try { mtime = File.GetLastWriteTimeUtc(path).Ticks; } catch { return IntPtr.Zero; }
    string key = path + "|" + size.ToString(CultureInfo.InvariantCulture);
    CachedCursor entry;
    if (CursorCache.TryGetValue(key, out entry)) {
      if (entry.LastWriteTicks == mtime && entry.Handle != IntPtr.Zero) {
        IntPtr copied = CopyIcon(entry.Handle);
        if (copied != IntPtr.Zero) return copied;
      }
      if (entry.Handle != IntPtr.Zero) DestroyCursor(entry.Handle);
      CursorCache.Remove(key);
    }
    IntPtr loaded = LoadImage(IntPtr.Zero, path, IMAGE_CURSOR, size, size, LR_LOADFROMFILE);
    if (loaded == IntPtr.Zero) return IntPtr.Zero;
    IntPtr copy = CopyIcon(loaded);
    if (copy != IntPtr.Zero) {
      CursorCache[key] = new CachedCursor { Path = path, LastWriteTicks = mtime, Size = size, Handle = loaded };
      return copy;
    }
    return loaded;
  }

  static bool ApplyOne(string path, uint id, int size) {
    IntPtr copy = GetCachedCursorCopy(path, size);
    if (copy == IntPtr.Zero) return false;
    if (!SetSystemCursor(copy, id)) {
      DestroyCursor(copy);
      return false;
    }
    return true;
  }

  static bool ReloadSystemCursors() {
    try {
      return SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0);
    } catch {
      return false;
    }
  }

  static bool ApplySize(int size) {
    lock (ApplyGate) {
      string arrowPath = CursorPath("Arrow");
      bool arrowOk = ApplyOne(arrowPath, CursorIds[0], size);
      bool anyOk = arrowOk;
      for (int i = 1; i < CursorIds.Length; i++) {
        string p = CursorPath(CursorNames[i]);
        bool ok = ApplyOne(string.IsNullOrEmpty(p) ? arrowPath : p, CursorIds[i], size);
        anyOk = anyOk || ok;
      }
      if (!string.IsNullOrEmpty(arrowPath)) {
        for (int i = 0; i < ArrowFallbackIds.Length; i++) {
          ApplyOne(arrowPath, ArrowFallbackIds[i], size);
        }
      }
      bool success = arrowOk && anyOk;
      if (success) _enlarged = true;
      _lastSizerResult = success ? "ok" : "fail";
      return success;
    }
  }

  static bool Apply(string command) {
    lock (ApplyGate) {
      if (command == "rest") {
        bool restored = ReloadSystemCursors();
        if (!restored) {
          int restSize = RestSize();
          for (int i = 0; i < CursorIds.Length; i++) {
            ApplyOne(CursorPath(CursorNames[i]), CursorIds[i], restSize);
          }
          restored = true;
        }
        _enlarged = false;
        _animStep = 0;
        _animTarget = 0;
        _lastSizerResult = restored ? "ok" : "fail";
        return restored;
      }
      _animStep = ScaleSteps;
      _animTarget = ScaleSteps;
      return ApplySize(EnlargeSize());
    }
  }

  static void WarmCursorCache() {
    try {
      string arrowPath = CursorPath("Arrow");
      if (string.IsNullOrEmpty(arrowPath)) return;
      for (int step = 1; step <= ScaleSteps; step++) {
        int sz = StepPixelSize(step);
        IntPtr copy = GetCachedCursorCopy(arrowPath, sz);
        if (copy != IntPtr.Zero) DestroyCursor(copy);
      }
    } catch {
    }
  }

  static void StartScaleAnimation(IntPtr hwnd, int targetStep) {
    _animTarget = targetStep;
    if (_animStep == _animTarget) {
      KillTimer(hwnd, AnimTimerId);
      return;
    }
    StepScaleAnimation(hwnd);
    if (_animStep != _animTarget) {
      SetTimer(hwnd, AnimTimerId, (uint)AnimStepMs, IntPtr.Zero);
    }
  }

  static void StepScaleAnimation(IntPtr hwnd) {
    if (_animStep < _animTarget) {
      _animStep++;
      ApplySize(StepPixelSize(_animStep));
    } else if (_animStep > _animTarget) {
      _animStep--;
      if (_animStep <= 0) {
        Apply("rest");
      } else {
        ApplySize(StepPixelSize(_animStep));
      }
    }
    if (_animStep == _animTarget) {
      KillTimer(hwnd, AnimTimerId);
    }
  }

  static bool IsAnyMouseButtonDown() {
    return (GetAsyncKeyState(1) & 0x8000) != 0
        || (GetAsyncKeyState(2) & 0x8000) != 0
        || (GetAsyncKeyState(4) & 0x8000) != 0
        || (GetAsyncKeyState(5) & 0x8000) != 0
        || (GetAsyncKeyState(6) & 0x8000) != 0;
  }

  static void RecordTrace(long tickMs, string kind) {
    long btnAgo = Detector.LastButtonUpTick > 0 ? (tickMs - Detector.LastButtonUpTick) : -1;
    string line = string.Format(
      CultureInfo.InvariantCulture,
      "{0} kind={1} t={2:F1}s fold={3:F2} turn={4:F2} path={5} diag={6} net={7:F2} btnAgo={8} winMs={9} dpi={10:F2}",
      DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
      kind,
      tickMs / 1000.0,
      Detector.LastFold,
      Detector.LastTurnRad,
      Math.Round(Detector.LastPath),
      Math.Round(Detector.LastDiagonal),
      Detector.LastNetRatio,
      btnAgo,
      Detector.LastWindowMs,
      _dpiScale);
    lock (ApplyGate) {
      if (RecentTraces.Count >= 12) RecentTraces.Dequeue();
      RecentTraces.Enqueue(line);
    }
    WriteTriggerTraceLine(line);
  }

  static void WriteTriggerTraceLine(string line) {
    try {
      var kept = new List<string>(40);
      kept.Add(line);
      if (File.Exists(TriggerTracePath)) {
        string[] existing = File.ReadAllLines(TriggerTracePath, Encoding.UTF8);
        for (int i = 0; i < existing.Length && kept.Count < 40; i++) {
          if (!string.IsNullOrEmpty(existing[i])) kept.Add(existing[i]);
        }
      }
      File.WriteAllLines(TriggerTracePath, kept.ToArray(), new UTF8Encoding(false));
    } catch {
    }
  }

  static string FormatStatusLine() {
    return string.Format(
      CultureInfo.InvariantCulture,
      "engine=csharp-kde-fold rawReady={0} ptpReady={1} paused={2} pid={3} enlarged={4} animStep={5} rawMoves={6} cursorMoves={7} ptpReports={8} multiTouchBlocks={9} wheelBlocks={10} btnBlocks={11} idle={12} spanResets={13} slow={14} small={15} net={16} triggers={17} lastFold={18:F2} lastTurn={19:F2} lastPath={20} lastDiag={21} lastNet={22:F2} lastSizer={23}",
      _rawInputReady ? 1 : 0,
      _ptpReady ? 1 : 0,
      _paused ? 1 : 0,
      Process.GetCurrentProcess().Id,
      _enlarged ? 1 : 0,
      _animStep,
      _rawMoveCount,
      _cursorMoveCount,
      _ptpReports,
      _multiTouchBlocks,
      _wheelBlocks,
      Detector.ButtonBlocks,
      Detector.IdleResets,
      Detector.SpanResets,
      Detector.SlowRejects,
      Detector.SmallSpanRejects,
      Detector.NetRejects,
      Detector.Triggers,
      Detector.LastFold,
      Detector.LastTurnRad,
      Math.Round(Detector.LastPath),
      Math.Round(Detector.LastDiagonal),
      Detector.LastNetRatio,
      _lastSizerResult);
  }

  static void WriteStatus() {
    try {
      string content = string.Format(
        CultureInfo.InvariantCulture,
        "Engine=csharp-kde-fold\nRawInputReady={0}\nPtpReady={1}\nPaused={2}\nHelperPid={3}\nEnlarged={4}\nLastError={5}\nLastTriggerTick={6}\nLastSizerResult={7}\nHookMoves={8}\nRawMoves={9}\nCursorMoves={10}\nPtpReports={11}\nMultiTouchBlocks={12}\nWheelBlocks={13}\nButtonBlocks={14}\nIdleResets={15}\nSpanResets={16}\nSlowStreaks={17}\nSmallSpanRejects={18}\nNetRejects={19}\nTriggers={20}\nLastFold={21:F2}\nLastTurnRad={22:F2}\nLastDiag={23}\nLastNetRatio={24:F2}\n",
        _rawInputReady ? 1 : 0,
        _ptpReady ? 1 : 0,
        _paused ? 1 : 0,
        Process.GetCurrentProcess().Id,
        _enlarged ? 1 : 0,
        _lastRawError,
        _lastTriggerTick,
        _lastSizerResult,
        Detector.MoveCount,
        _rawMoveCount,
        _cursorMoveCount,
        _ptpReports,
        _multiTouchBlocks,
        _wheelBlocks,
        Detector.ButtonBlocks,
        Detector.IdleResets,
        Detector.SpanResets,
        Detector.SlowRejects,
        Detector.SmallSpanRejects,
        Detector.NetRejects,
        Detector.Triggers,
        Detector.LastFold,
        Detector.LastTurnRad,
        Math.Round(Detector.LastDiagonal),
        Detector.LastNetRatio);
      string temp = StatusPath + ".tmp";
      File.WriteAllText(temp, content, new UTF8Encoding(false));
      if (File.Exists(StatusPath)) File.Delete(StatusPath);
      File.Move(temp, StatusPath);
    } catch {
    }
  }

  static void ProcessMotionDelta(IntPtr hwnd, double dx, double dy, long now, bool btnDown, bool isScreenPixels) {
    if (now < _suppressUntilTick) {
      Detector.Reset();
      return;
    }
    double scale = (isScreenPixels && _dpiScale > 0.5) ? _dpiScale : 1.0;
    bool wasEnlarged = _enlarged;
    if (Detector.ObserveDelta(dx / scale, dy / scale, now, btnDown, wasEnlarged)) {
      _lastTriggerTick = now;
      if (!wasEnlarged || _animTarget < ScaleSteps) {
        StartScaleAnimation(hwnd, ScaleSteps);
        if (!wasEnlarged) RecordTrace(now, "hit");
      }
      SetTimer(hwnd, RestoreTimerId, (uint)HoldMs, IntPtr.Zero);
      WriteStatus();
    }
  }

  static IntPtr GetPreparsedData(IntPtr hDevice) {
    IntPtr cached;
    if (PreparsedCache.TryGetValue(hDevice, out cached)) return cached;
    uint size = 0;
    if (GetRawInputDeviceInfo(hDevice, RIDI_PREPARSEDDATA, IntPtr.Zero, ref size) != 0 || size == 0) {
      return IntPtr.Zero;
    }
    IntPtr buf = Marshal.AllocHGlobal((int)size);
    if (GetRawInputDeviceInfo(hDevice, RIDI_PREPARSEDDATA, buf, ref size) == 0xFFFFFFFF) {
      Marshal.FreeHGlobal(buf);
      return IntPtr.Zero;
    }
    PreparsedCache[hDevice] = buf;
    return buf;
  }

  static void HandleTouchpadHid(IntPtr hDevice, uint headerSize, uint totalSize) {
    if (totalSize < headerSize + 8) return;
    uint sizeHid = (uint)Marshal.ReadInt32(_rawBuffer, (int)headerSize);
    uint count = (uint)Marshal.ReadInt32(_rawBuffer, (int)headerSize + 4);
    if (sizeHid == 0 || count == 0 || headerSize + 8 + sizeHid * count > totalSize) return;
    IntPtr preparsed = GetPreparsedData(hDevice);
    if (preparsed == IntPtr.Zero) return;

    byte[] report = new byte[sizeHid];
    long now = Clock.ElapsedMilliseconds;
    for (uint i = 0; i < count; i++) {
      _ptpReports++;
      Marshal.Copy(new IntPtr(_rawBuffer.ToInt64() + headerSize + 8 + i * sizeHid), report, 0, (int)sizeHid);
      uint contactCount;
      int status = HidP_GetUsageValue(
        0, HID_USAGE_PAGE_DIGITIZER, 0, HID_USAGE_DIGITIZER_CONTACT_COUNT,
        out contactCount, preparsed, report, sizeHid);
      if (status == HIDP_STATUS_SUCCESS && contactCount >= 2) {
        _multiTouchBlocks++;
        _suppressUntilTick = now + MultiTouchSuppressMs;
        Detector.Reset();
      }
    }
  }

  static void HandleCursorPoll(IntPtr hwnd) {
    if (_paused) return;
    POINT pt;
    if (!GetCursorPos(out pt)) return;
    if (!_hasPrevCursor) {
      _prevCursorX = pt.X;
      _prevCursorY = pt.Y;
      _hasPrevCursor = true;
      return;
    }
    int dx = pt.X - _prevCursorX;
    int dy = pt.Y - _prevCursorY;
    _prevCursorX = pt.X;
    _prevCursorY = pt.Y;
    long now = Clock.ElapsedMilliseconds;
    // Precision Touchpad (HID Digitizer) does not emit RIM_TYPEMOUSE WM_INPUT;
    // feed cursor-position deltas whenever WM_INPUT mouse has been idle for >= 40ms.
    if (now - _lastRawInputTick < 40) return;
    if (dx == 0 && dy == 0) return;
    _cursorMoveCount++;
    ProcessMotionDelta(hwnd, dx, dy, now, IsAnyMouseButtonDown(), true);
  }

  static void HandleRawInput(IntPtr hwnd, IntPtr lParam) {
    if (_paused) return;
    uint headerSize = (uint)Marshal.SizeOf(typeof(RAWINPUTHEADER));
    uint size = 0;
    if (GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref size, headerSize) != 0 || size == 0) {
      return;
    }
    if (size > _rawBufferSize) {
      if (_rawBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_rawBuffer);
      _rawBuffer = Marshal.AllocHGlobal((int)size);
      _rawBufferSize = size;
    }
    if (GetRawInputData(lParam, RID_INPUT, _rawBuffer, ref size, headerSize) != size) {
      return;
    }

    RAWINPUTHEADER header = (RAWINPUTHEADER)Marshal.PtrToStructure(_rawBuffer, typeof(RAWINPUTHEADER));
    if (header.dwType == RIM_TYPEHID) {
      HandleTouchpadHid(header.hDevice, headerSize, size);
      return;
    }
    if (header.dwType != RIM_TYPEMOUSE) return;
    if (size < headerSize + (uint)Marshal.SizeOf(typeof(RAWMOUSE))) return;

    IntPtr mousePtr = new IntPtr(_rawBuffer.ToInt64() + headerSize);
    RAWMOUSE mouse = (RAWMOUSE)Marshal.PtrToStructure(mousePtr, typeof(RAWMOUSE));

    long now = Clock.ElapsedMilliseconds;
    if ((mouse.usButtonFlags & (RI_MOUSE_WHEEL | RI_MOUSE_HWHEEL)) != 0) {
      _wheelBlocks++;
      _suppressUntilTick = now + WheelSuppressMs;
      Detector.Reset();
      return;
    }

    double dx = 0.0;
    double dy = 0.0;
    if ((mouse.usFlags & MOUSE_MOVE_ABSOLUTE) != 0) {
      bool virtualDesktop = (mouse.usFlags & MOUSE_VIRTUAL_DESKTOP) != 0;
      int w = GetSystemMetrics(virtualDesktop ? SM_CXVIRTUALSCREEN : SM_CXSCREEN);
      int h = GetSystemMetrics(virtualDesktop ? SM_CYVIRTUALSCREEN : SM_CYSCREEN);
      double ax = (mouse.lLastX / 65535.0) * (w > 0 ? w : 1920);
      double ay = (mouse.lLastY / 65535.0) * (h > 0 ? h : 1080);
      if (_hasPrevAbs) {
        dx = ax - _prevAbsX;
        dy = ay - _prevAbsY;
      }
      _prevAbsX = ax;
      _prevAbsY = ay;
      _hasPrevAbs = true;
    } else {
      _hasPrevAbs = false;
      dx = mouse.lLastX;
      dy = mouse.lLastY;
    }

    _lastRawInputTick = now;
    _rawMoveCount++;
    bool btnDown = IsAnyMouseButtonDown() || (mouse.usButtonFlags & 0x0155) != 0;
    ProcessMotionDelta(hwnd, dx, dy, now, btnDown, (mouse.usFlags & MOUSE_MOVE_ABSOLUTE) != 0);
  }

  static IntPtr RawWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam) {
    if (msg == WM_INPUT) {
      HandleRawInput(hwnd, lParam);
      return IntPtr.Zero;
    }
    if (msg == WM_TIMER) {
      if (wParam == CursorPollTimerId) {
        HandleCursorPoll(hwnd);
        return IntPtr.Zero;
      }
      if (wParam == AnimTimerId) {
        StepScaleAnimation(hwnd);
        return IntPtr.Zero;
      }
      if (wParam == RestoreTimerId) {
        KillTimer(hwnd, RestoreTimerId);
        if (_enlarged || _animStep > 0) {
          StartScaleAnimation(hwnd, 0);
          WriteStatus();
        }
        return IntPtr.Zero;
      }
      if (wParam == StatusTimerId) {
        WriteStatus();
        return IntPtr.Zero;
      }
    }
    if (msg == WM_DESTROY) {
      KillTimer(hwnd, CursorPollTimerId);
      KillTimer(hwnd, AnimTimerId);
      KillTimer(hwnd, RestoreTimerId);
      KillTimer(hwnd, StatusTimerId);
      PostQuitMessage(0);
      return IntPtr.Zero;
    }
    return DefWindowProc(hwnd, msg, wParam, lParam);
  }

  static void StartRawInputLoop() {
    Thread thread = new Thread(delegate() {
      try {
        _wndProcRoot = new WndProcDelegate(RawWndProc);
        IntPtr hInst = GetModuleHandle(null);
        string className = "Lat3ncyFindMouseRawHost-" + Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture);
        WNDCLASSEX wc = new WNDCLASSEX();
        wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX));
        wc.lpfnWndProc = _wndProcRoot;
        wc.hInstance = hInst;
        wc.lpszClassName = className;
        if (RegisterClassEx(ref wc) == 0) {
          _lastRawError = Marshal.GetLastWin32Error();
          WriteStatus();
          return;
        }
        IntPtr hwnd = CreateWindowEx(0, className, "", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, hInst, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) {
          _lastRawError = Marshal.GetLastWin32Error();
          WriteStatus();
          return;
        }
        _rawHwnd = hwnd;

        RAWINPUTDEVICE[] devices = new RAWINPUTDEVICE[1];
        devices[0].usUsagePage = 0x01; // HID_USAGE_PAGE_GENERIC
        devices[0].usUsage = 0x02;     // HID_USAGE_GENERIC_MOUSE
        devices[0].dwFlags = RIDEV_INPUTSINK;
        devices[0].hwndTarget = hwnd;

        if (!RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE)))) {
          _lastRawError = Marshal.GetLastWin32Error();
          DestroyWindow(hwnd);
          _rawHwnd = IntPtr.Zero;
          WriteStatus();
          return;
        }

        RAWINPUTDEVICE[] ptp = new RAWINPUTDEVICE[1];
        ptp[0].usUsagePage = HID_USAGE_PAGE_DIGITIZER;
        ptp[0].usUsage = HID_USAGE_DIGITIZER_TOUCHPAD;
        ptp[0].dwFlags = RIDEV_INPUTSINK;
        ptp[0].hwndTarget = hwnd;
        _ptpReady = RegisterRawInputDevices(ptp, 1, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE)));

        RestSize();
        WarmCursorCache();
        _rawInputReady = true;
        SetTimer(hwnd, CursorPollTimerId, 10, IntPtr.Zero);
        SetTimer(hwnd, StatusTimerId, 2000, IntPtr.Zero);
        WriteStatus();

        MSG message;
        while (GetMessage(out message, IntPtr.Zero, 0, 0) > 0) {
          DispatchMessage(ref message);
        }
      } catch {
      } finally {
        _rawInputReady = false;
        if (_rawBuffer != IntPtr.Zero) {
          Marshal.FreeHGlobal(_rawBuffer);
          _rawBuffer = IntPtr.Zero;
          _rawBufferSize = 0;
        }
      }
    });
    thread.IsBackground = true;
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
  }

  static void StopRawInputLoop() {
    IntPtr hwnd = _rawHwnd;
    if (hwnd != IntPtr.Zero) {
      PostMessage(hwnd, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }
  }

  static bool WatchParent(int pid) {
    if (pid <= 0) return false;
    try {
      Process parent = Process.GetProcessById(pid);
      parentStarted = parent.StartTime;
      parentPid = pid;
      return true;
    } catch {
      return false;
    }
  }

  static bool ParentAlive() {
    if (parentPid <= 0) return false;
    try {
      Process parent = Process.GetProcessById(parentPid);
      if (parent.HasExited) return false;
      return parent.StartTime == parentStarted;
    } catch {
      return false;
    }
  }

  static void RestoreAndExit() {
    _paused = true;
    StopRawInputLoop();
    for (int attempt = 0; attempt < 3; attempt++) {
      if (Apply("rest")) break;
      Thread.Sleep(150);
    }
    WriteStatus();
    Environment.Exit(0);
  }

  static void WatchParentLoop() {
    while (true) {
      Thread.Sleep(500);
      if (!ParentAlive()) {
        RestoreAndExit();
        return;
      }
    }
  }

  static void StartParentWatch(int pid, string mutexName) {
    if (mutexName != null && mutexName.Length > 0) {
      IntPtr mutex = IntPtr.Zero;
      try {
        mutex = OpenMutex(SYNCHRONIZE, false, mutexName);
      } catch {
        mutex = IntPtr.Zero;
      }
      if (mutex == IntPtr.Zero) {
        RestoreAndExit();
        return;
      }
      Thread watcher = new Thread(delegate() {
        try {
          WaitForSingleObject(mutex, INFINITE);
        } catch {
        }
        RestoreAndExit();
      });
      watcher.IsBackground = true;
      watcher.Start();
      return;
    }
    if (WatchParent(pid)) {
      Thread fallback = new Thread(WatchParentLoop);
      fallback.IsBackground = true;
      fallback.Start();
    }
  }

  static int Serve(int pid, string mutexName) {
    TcpListener listener;
    try {
      listener = new TcpListener(IPAddress.Loopback, Port);
      listener.Start();
    } catch (SocketException) {
      return 3;
    }
    try {
      StartParentWatch(pid, mutexName);
      StartRawInputLoop();
      while (true) {
        try {
          using (TcpClient client = listener.AcceptTcpClient())
          using (NetworkStream stream = client.GetStream())
          using (StreamReader reader = new StreamReader(stream, Encoding.UTF8, false, 64, true))
          using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false), 64, true)) {
            client.ReceiveTimeout = 250;
            client.SendTimeout = 2000;
            writer.NewLine = "\n";
            writer.AutoFlush = true;
            string line = reader.ReadLine();
            if (line == "stop") {
              _paused = true;
              StopRawInputLoop();
              Apply("rest");
              WriteStatus();
              writer.WriteLine("ok");
              return 0;
            }
            if (line == "ping") {
              writer.WriteLine(_rawInputReady ? "ok" : "starting");
              continue;
            }
            if (line == "status") {
              writer.WriteLine(FormatStatusLine());
              continue;
            }
            if (line == "trace") {
              string joined;
              lock (ApplyGate) { joined = string.Join(" | ", RecentTraces.ToArray()); }
              writer.WriteLine(joined);
              continue;
            }
            if (line == "pause") {
              _paused = true;
              if (_enlarged || _animStep > 0) Apply("rest");
              Detector.Reset();
              WriteStatus();
              writer.WriteLine("ok");
              continue;
            }
            if (line == "resume") {
              Detector.Reset();
              _paused = false;
              WriteStatus();
              writer.WriteLine("ok");
              continue;
            }
            if (line == "large" || line == "rest") {
              bool ok = Apply(line);
              if (line == "large" && ok && _rawHwnd != IntPtr.Zero) {
                SetTimer(_rawHwnd, RestoreTimerId, (uint)HoldMs, IntPtr.Zero);
              }
              WriteStatus();
              writer.WriteLine(ok ? "ok" : "fail");
              continue;
            }
            writer.WriteLine("fail");
          }
        } catch (IOException) {
        } catch (SocketException) {
        } catch (ObjectDisposedException) {
        }
      }
    } finally {
      listener.Stop();
    }
  }

  public static int Main(string[] args) {
    SetProcessDpiAwarenessContext(new IntPtr(-4));
    string command = args.Length > 0 ? args[0] : "serve";
    if (command == "--self-test") {
      string summary;
      bool passed = ShakeDetector.RunSelfTests(out summary);
      Console.WriteLine(summary);
      return passed ? 0 : 1;
    }
    if (command == "serve") {
      int pid = 0;
      if (args.Length > 1) int.TryParse(args[1], out pid);
      string mutexName = args.Length > 2 ? args[2] : "";
      return Serve(pid, mutexName);
    }
    if (command != "large" && command != "rest") return 2;
    return Apply(command) ? 0 : 1;
  }
}
