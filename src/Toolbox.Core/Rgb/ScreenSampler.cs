using System.Runtime.InteropServices;

namespace Lat3ncyToolbox.Core.Rgb;

public interface IScreenSampler : IDisposable
{
    string BackendName { get; }
    int PixelCount { get; }
    (byte[] Rgb24, int PixelCount) Grab();
}

/// <summary>
/// Zero-allocation Win32 GDI BitBlt screen sampler reusing a fixed region buffer.
/// Default region is the centered 320x180 area of the primary monitor with stride 8 (~40x23 pixels).
/// </summary>
public sealed class ScreenSampler : IScreenSampler
{
    private const int Srccopy = 0x00CC0020;
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const uint DibRgbColors = 0;

    private readonly int _x;
    private readonly int _y;
    private readonly int _width;
    private readonly int _height;
    private readonly int _step;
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

    public ScreenSampler(string region = "", int sampleStep = 8)
    {
        _step = Math.Max(1, sampleStep);
        int sw = Math.Max(1, GetSystemMetrics(SmCxScreen));
        int sh = Math.Max(1, GetSystemMetrics(SmCyScreen));
        (_x, _y, _width, _height) = ComputeRegion(region, sw, sh);

        _outW = Math.Max(1, (_width + _step - 1) / _step);
        _outH = Math.Max(1, (_height + _step - 1) / _step);
        _bgraBuffer = new byte[_width * _height * 4];
        _rgbBuffer = new byte[_outW * _outH * 3];

        _bmiHeader = new BitmapInfoHeader
        {
            BiSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            BiWidth = _width,
            BiHeight = -_height, // top-down DIB
            BiPlanes = 1,
            BiBitCount = 32,
            BiCompression = 0 // BI_RGB
        };

        _screenDc = GetDC(IntPtr.Zero);
        if (_screenDc == IntPtr.Zero)
            throw new InvalidOperationException("GetDC failed");
        _memDc = CreateCompatibleDC(_screenDc);
        _bitmap = CreateCompatibleBitmap(_screenDc, _width, _height);
        if (_memDc == IntPtr.Zero || _bitmap == IntPtr.Zero)
        {
            Dispose();
            throw new InvalidOperationException("CreateCompatibleDC/Bitmap failed");
        }
        _oldBitmap = SelectObject(_memDc, _bitmap);
    }

    public (byte[] Rgb24, int PixelCount) Grab()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ScreenSampler));
        if (!BitBlt(_memDc, 0, 0, _width, _height, _screenDc, _x, _y, Srccopy))
            throw new InvalidOperationException("BitBlt capture failed (no interactive desktop?)");

        int lines = GetDIBits(_memDc, _bitmap, 0, (uint)_height, _bgraBuffer, ref _bmiHeader, DibRgbColors);
        if (lines <= 0)
            throw new InvalidOperationException("GetDIBits failed");

        int dst = 0;
        for (int row = 0; row < _height; row += _step)
        {
            int rowBase = row * _width * 4;
            for (int col = 0; col < _width; col += _step)
            {
                int src = rowBase + col * 4;
                _rgbBuffer[dst++] = _bgraBuffer[src + 2]; // R
                _rgbBuffer[dst++] = _bgraBuffer[src + 1]; // G
                _rgbBuffer[dst++] = _bgraBuffer[src];     // B
            }
        }
        return (_rgbBuffer, dst / 3);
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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BitmapInfoHeader bmi, uint usage);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);
}
