using System.Runtime.InteropServices;

namespace Lat3ncyToolbox.Core.Rgb;

public sealed record CaptureGeometry(int ScreenWidth, int ScreenHeight, int X, int Y, int Width, int Height);

public interface IScreenSampler : IDisposable
{
    string BackendName { get; }
    int PixelCount { get; }
    CaptureGeometry Geometry { get; }
    (byte[] Rgb24, int PixelCount) Grab();
}

/// <summary>
/// Zero-allocation Win32 GDI screen sampler with Per-Monitor DPI awareness, monitor selection,
/// hardware-friendly StretchBlt downscaling for large/full regions, and spec-compliant GetDIBits.
/// </summary>
public sealed class ScreenSampler : IScreenSampler
{
    private const int Srccopy = 0x00CC0020;
    private const int ColorOnColor = 3;
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const uint DibRgbColors = 0;

    private readonly int _srcX;
    private readonly int _srcY;
    private readonly int _width;
    private readonly int _height;
    private readonly int _outW;
    private readonly int _outH;
    private readonly byte[] _bgraBuffer;
    private readonly byte[] _rgbBuffer;
    private BitmapInfoHeader _bmiHeader;

    private IntPtr _screenDc;
    private IntPtr _memDc;
    private IntPtr _bitmap;
    private IntPtr _oldBitmap;
    private bool _disposed;

    public string BackendName => "bitblt";
    public int PixelCount => _outW * _outH;
    public CaptureGeometry Geometry { get; }

    public static void EnsurePerMonitorDpiAwareness()
    {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
    }

    public static (int X, int Y, int Width, int Height) ComputeRegion(string region, int screenWidth, int screenHeight)
    {
        int sw = Math.Max(1, screenWidth);
        int sh = Math.Max(1, screenHeight);

        if (region.Equals("full", StringComparison.OrdinalIgnoreCase))
            return (0, 0, sw, sh);

        if (!string.IsNullOrWhiteSpace(region))
        {
            string[] parts = region.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 4
                && int.TryParse(parts[0], out int rx)
                && int.TryParse(parts[1], out int ry)
                && int.TryParse(parts[2], out int rw)
                && int.TryParse(parts[3], out int rh)
                && rw > 0 && rh > 0)
            {
                int x = Math.Clamp(rx, 0, sw - 1);
                int y = Math.Clamp(ry, 0, sh - 1);
                int w = Math.Clamp(rw, 1, sw - x);
                int h = Math.Clamp(rh, 1, sh - y);
                return (x, y, w, h);
            }
        }

        int dw = Math.Min(320, sw);
        int dh = Math.Min(180, sh);
        return ((sw - dw) / 2, (sh - dh) / 2, dw, dh);
    }

    public static (int OutW, int OutH) ComputeSampleGrid(int width, int height, int sampleStep, int maxDim = 64)
    {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        int step = Math.Max(1, sampleStep);
        int cap = Math.Max(1, maxDim);

        int outW = Math.Max(1, (w + step - 1) / step);
        int outH = Math.Max(1, (h + step - 1) / step);
        int largest = Math.Max(outW, outH);
        if (largest > cap)
        {
            double scale = (double)cap / largest;
            outW = Math.Max(1, (int)Math.Round(outW * scale));
            outH = Math.Max(1, (int)Math.Round(outH * scale));
        }
        return (outW, outH);
    }

    internal static List<(IntPtr Handle, int X, int Y, int Width, int Height, bool IsPrimary)> EnumerateMonitors()
    {
        var list = new List<(IntPtr, int, int, int, int, bool)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref Rect _, IntPtr _) =>
        {
            var mi = new MonitorInfo { CbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                int w = Math.Max(1, mi.RcMonitor.Right - mi.RcMonitor.Left);
                int h = Math.Max(1, mi.RcMonitor.Bottom - mi.RcMonitor.Top);
                bool isPrimary = (mi.DwFlags & 1u) != 0;
                list.Add((hMon, mi.RcMonitor.Left, mi.RcMonitor.Top, w, h, isPrimary));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    internal static IntPtr GetMonitorByIndex(int monitorIndex)
    {
        var monitors = EnumerateMonitors();
        if (monitors.Count > 0)
        {
            if (monitorIndex >= 2 && monitorIndex - 1 < monitors.Count)
                return monitors[monitorIndex - 1].Handle;
            var primary = monitors.FirstOrDefault(m => m.IsPrimary);
            if (primary.Handle != IntPtr.Zero) return primary.Handle;
            return monitors[0].Handle;
        }
        return IntPtr.Zero;
    }

    private static (int X, int Y, int Width, int Height) GetMonitorBounds(int monitorIndex)
    {
        if (monitorIndex == 0)
        {
            int vx = GetSystemMetrics(SmXVirtualScreen);
            int vy = GetSystemMetrics(SmYVirtualScreen);
            int vw = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
            int vh = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));
            return (vx, vy, vw, vh);
        }

        var monitors = EnumerateMonitors();
        if (monitors.Count > 0)
        {
            if (monitorIndex >= 2 && monitorIndex - 1 < monitors.Count)
            {
                var m = monitors[monitorIndex - 1];
                return (m.X, m.Y, m.Width, m.Height);
            }
            var primary = monitors.FirstOrDefault(m => m.IsPrimary);
            if (primary.Handle != IntPtr.Zero)
                return (primary.X, primary.Y, primary.Width, primary.Height);
            return (monitors[0].X, monitors[0].Y, monitors[0].Width, monitors[0].Height);
        }

        return (0, 0, Math.Max(1, GetSystemMetrics(SmCxScreen)), Math.Max(1, GetSystemMetrics(SmCyScreen)));
    }

    public ScreenSampler(string region = "", int sampleStep = 8, int monitor = 1)
    {
        EnsurePerMonitorDpiAwareness();
        var (monX, monY, monW, monH) = GetMonitorBounds(monitor);
        var (relX, relY, width, height) = ComputeRegion(region, monW, monH);

        _srcX = monX + relX;
        _srcY = monY + relY;
        _width = width;
        _height = height;
        (_outW, _outH) = ComputeSampleGrid(_width, _height, sampleStep);
        Geometry = new CaptureGeometry(monW, monH, _srcX, _srcY, _width, _height);

        _bgraBuffer = new byte[_outW * _outH * 4];
        _rgbBuffer = new byte[_outW * _outH * 3];

        _bmiHeader = new BitmapInfoHeader
        {
            BiSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            BiWidth = _outW,
            BiHeight = -_outH, // top-down DIB
            BiPlanes = 1,
            BiBitCount = 32,
            BiCompression = 0 // BI_RGB
        };

        _screenDc = GetDC(IntPtr.Zero);
        if (_screenDc == IntPtr.Zero)
            throw new InvalidOperationException("GetDC failed");
        _memDc = CreateCompatibleDC(_screenDc);
        _bitmap = CreateCompatibleBitmap(_screenDc, _outW, _outH);
        if (_memDc == IntPtr.Zero || _bitmap == IntPtr.Zero)
        {
            Dispose();
            throw new InvalidOperationException("CreateCompatibleDC/Bitmap failed");
        }
        _oldBitmap = SelectObject(_memDc, _bitmap);
        SetStretchBltMode(_memDc, ColorOnColor);
    }

    public (byte[] Rgb24, int PixelCount) Grab()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ScreenSampler));

        bool copied = (_outW == _width && _outH == _height)
            ? BitBlt(_memDc, 0, 0, _outW, _outH, _screenDc, _srcX, _srcY, Srccopy)
            : StretchBlt(_memDc, 0, 0, _outW, _outH, _screenDc, _srcX, _srcY, _width, _height, Srccopy);
        if (!copied)
            throw new InvalidOperationException("GDI screen capture failed (no interactive desktop?)");

        // Per Win32 contract, deselect the bitmap from the memory DC before calling GetDIBits.
        IntPtr prev = SelectObject(_memDc, _oldBitmap);
        int lines;
        try
        {
            lines = GetDIBits(_memDc, _bitmap, 0, (uint)_outH, _bgraBuffer, ref _bmiHeader, DibRgbColors);
        }
        finally
        {
            if (prev != IntPtr.Zero)
                SelectObject(_memDc, prev);
        }
        if (lines <= 0)
            throw new InvalidOperationException("GetDIBits failed");

        int totalPixels = _outW * _outH;
        int dst = 0;
        for (int i = 0; i < totalPixels; i++)
        {
            int src = i * 4;
            _rgbBuffer[dst++] = _bgraBuffer[src + 2]; // R
            _rgbBuffer[dst++] = _bgraBuffer[src + 1]; // G
            _rgbBuffer[dst++] = _bgraBuffer[src];     // B
        }
        return (_rgbBuffer, totalPixels);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_oldBitmap != IntPtr.Zero && _memDc != IntPtr.Zero)
        {
            SelectObject(_memDc, _oldBitmap);
            _oldBitmap = IntPtr.Zero;
        }
        if (_bitmap != IntPtr.Zero) { DeleteObject(_bitmap); _bitmap = IntPtr.Zero; }
        if (_memDc != IntPtr.Zero) { DeleteDC(_memDc); _memDc = IntPtr.Zero; }
        if (_screenDc != IntPtr.Zero) { ReleaseDC(IntPtr.Zero, _screenDc); _screenDc = IntPtr.Zero; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint CbSize;
        public Rect RcMonitor;
        public Rect RcWork;
        public uint DwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, int rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BitmapInfoHeader bmi, uint usage);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);
}
