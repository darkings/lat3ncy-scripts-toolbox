using System.Runtime.InteropServices;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;

namespace Lat3ncyToolbox.Core.Rgb;

/// <summary>
/// Optional WinRT Windows.Graphics.Capture screen sampler (zero external NuGet deps).
/// Useful for HDR or exclusive-fullscreen scenarios where GDI BitBlt returns black frames.
/// </summary>
public sealed unsafe class WgcScreenSampler : IScreenSampler
{
    private const uint D3d11CreateDeviceBgraSupport = 0x20;
    private const uint D3d11SdkVersion = 7;
    private const int D3dDriverTypeHardware = 1;
    private const int D3dDriverTypeWarp = 5;
    private const uint MonitorDefaultToPrimary = 1;

    private static readonly Guid IidDxgiDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    private static readonly Guid IidGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidMemoryBufferByteAccess = new("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D");

    private readonly string _region;
    private readonly int _step;
    private readonly AutoResetEvent _frameArrived = new(false);

    private IntPtr _d3dDevicePtr;
    private IntPtr _d3dContextPtr;
    private IntPtr _dxgiDevicePtr;
    private IDirect3DDevice? _d3dDevice;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;

    private SizeInt32 _contentSize;
    private int _x;
    private int _y;
    private int _width;
    private int _height;
    private byte[] _rgbBuffer;
    private int _effectiveStep;
    private int _lastPixelCount;
    private bool _hasFrame;
    private bool _disposed;

    public string BackendName => "wgc";
    public int PixelCount => _lastPixelCount > 0 ? _lastPixelCount : Math.Max(1, ((_width + _effectiveStep - 1) / _effectiveStep) * ((_height + _effectiveStep - 1) / _effectiveStep));
    public CaptureGeometry Geometry { get; private set; } = new(0, 0, 0, 0, 0, 0);

    public static bool IsSupported()
    {
        try
        {
            return GraphicsCaptureSession.IsSupported();
        }
        catch
        {
            return false;
        }
    }

    public WgcScreenSampler(string region = "", int sampleStep = 8, int monitor = 1)
    {
        ScreenSampler.EnsurePerMonitorDpiAwareness();
        if (!IsSupported())
            throw new PlatformNotSupportedException("Windows.Graphics.Capture is not supported in this environment.");

        _region = region ?? "";
        _step = Math.Max(1, sampleStep);
        _effectiveStep = _step;
        _rgbBuffer = [];

        try
        {
            int hr = D3D11CreateDevice(
                IntPtr.Zero, D3dDriverTypeHardware, IntPtr.Zero,
                D3d11CreateDeviceBgraSupport, IntPtr.Zero, 0, D3d11SdkVersion,
                out _d3dDevicePtr, out _, out _d3dContextPtr);
            if (hr < 0)
            {
                hr = D3D11CreateDevice(
                    IntPtr.Zero, D3dDriverTypeWarp, IntPtr.Zero,
                    D3d11CreateDeviceBgraSupport, IntPtr.Zero, 0, D3d11SdkVersion,
                    out _d3dDevicePtr, out _, out _d3dContextPtr);
            }
            Marshal.ThrowExceptionForHR(hr);

            Guid dxgiIid = IidDxgiDevice;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(_d3dDevicePtr, in dxgiIid, out _dxgiDevicePtr));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(_dxgiDevicePtr, out IntPtr winrtDeviceAbi));
            try
            {
                _d3dDevice = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(winrtDeviceAbi);
            }
            finally
            {
                if (winrtDeviceAbi != IntPtr.Zero) Marshal.Release(winrtDeviceAbi);
            }

            IntPtr hMonitor = ScreenSampler.GetMonitorByIndex(monitor);
            if (hMonitor == IntPtr.Zero)
                hMonitor = MonitorFromPoint(default, MonitorDefaultToPrimary);
            if (hMonitor == IntPtr.Zero)
                throw new InvalidOperationException("MonitorFromPoint returned null.");

            _item = CreateCaptureItemForMonitor(hMonitor);
            _contentSize = _item.Size;
            UpdateCropRegion(_contentSize);

            _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                _d3dDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                1,
                _contentSize);
            _framePool.FrameArrived += OnFrameArrived;

            _session = _framePool.CreateCaptureSession(_item);
            try
            {
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)
                    && ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsCursorCaptureEnabled"))
                    _session.IsCursorCaptureEnabled = false;
            }
            catch { }
            try
            {
                if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
                    _session.IsBorderRequired = false;
            }
            catch { }

            _session.StartCapture();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (!_disposed)
            _frameArrived.Set();
    }

    private void UpdateCropRegion(SizeInt32 size)
    {
        int sw = Math.Max(1, size.Width);
        int sh = Math.Max(1, size.Height);
        (_x, _y, _width, _height) = ScreenSampler.ComputeRegion(_region, sw, sh);
        Geometry = new CaptureGeometry(sw, sh, _x, _y, _width, _height);
        _effectiveStep = Math.Max(_step, Math.Max(_width / 64, _height / 36));
        int outW = Math.Max(1, (_width + _effectiveStep - 1) / _effectiveStep);
        int outH = Math.Max(1, (_height + _effectiveStep - 1) / _effectiveStep);
        int needed = outW * outH * 3;
        if (_rgbBuffer.Length != needed)
            _rgbBuffer = new byte[needed];
    }

    public (byte[] Rgb24, int PixelCount) Grab()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(WgcScreenSampler));
        if (_framePool == null || _d3dDevice == null)
            throw new InvalidOperationException("WGC capture pool is not initialized.");

        Direct3D11CaptureFrame? frame = _framePool.TryGetNextFrame();
        if (frame == null)
        {
            int waitMs = _hasFrame ? 40 : 600;
            _frameArrived.WaitOne(waitMs);
            frame = _framePool.TryGetNextFrame();
        }

        if (frame == null)
        {
            if (_hasFrame)
                return (_rgbBuffer, _lastPixelCount);
            throw new InvalidOperationException("WGC initial frame timed out (no interactive desktop?)");
        }

        using (frame)
        {
            if (frame.ContentSize.Width != _contentSize.Width || frame.ContentSize.Height != _contentSize.Height)
            {
                _contentSize = frame.ContentSize;
                UpdateCropRegion(_contentSize);
                _framePool.Recreate(
                    _d3dDevice,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    1,
                    _contentSize);
            }

            using SoftwareBitmap bitmap = SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).AsTask().GetAwaiter().GetResult();
            using BitmapBuffer buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Read);
            using var reference = buffer.CreateReference();
            BitmapPlaneDescription plane = buffer.GetPlaneDescription(0);

            Guid byteAccessIid = IidMemoryBufferByteAccess;
            int qiHr = ((WinRT.IWinRTObject)reference).NativeObject.TryAs(byteAccessIid, out IntPtr byteAccessPtr);
            Marshal.ThrowExceptionForHR(qiHr);
            try
            {
                var vtbl = *(IntPtr**)byteAccessPtr;
                var getBuffer = (delegate* unmanaged[Stdcall]<IntPtr, out byte*, out uint, int>)vtbl[3];
                Marshal.ThrowExceptionForHR(getBuffer(byteAccessPtr, out byte* basePtr, out uint capacity));

                int maxRows = Math.Min(_height, Math.Max(0, plane.Height - _y));
                int maxCols = Math.Min(_width, Math.Max(0, plane.Width - _x));
                int dst = 0;

                for (int row = 0; row < maxRows; row += _effectiveStep)
                {
                    long rowOffset = (long)plane.StartIndex + (long)(_y + row) * plane.Stride;
                    for (int col = 0; col < maxCols; col += _effectiveStep)
                    {
                        long src = rowOffset + (long)(_x + col) * 4;
                        if (src < 0 || src + 2 >= capacity || dst + 2 >= _rgbBuffer.Length)
                            continue;
                        _rgbBuffer[dst++] = basePtr[src + 2]; // R
                        _rgbBuffer[dst++] = basePtr[src + 1]; // G
                        _rgbBuffer[dst++] = basePtr[src];     // B
                    }
                }

                _hasFrame = true;
                _lastPixelCount = dst / 3;
                return (_rgbBuffer, _lastPixelCount);
            }
            finally
            {
                if (byteAccessPtr != IntPtr.Zero) Marshal.Release(byteAccessPtr);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_framePool != null)
            {
                _framePool.FrameArrived -= OnFrameArrived;
                _framePool.Dispose();
                _framePool = null;
            }
        }
        catch { }
        try { _session?.Dispose(); } catch { }
        _session = null;
        _item = null;
        try { _d3dDevice?.Dispose(); } catch { }
        _d3dDevice = null;

        if (_dxgiDevicePtr != IntPtr.Zero) { Marshal.Release(_dxgiDevicePtr); _dxgiDevicePtr = IntPtr.Zero; }
        if (_d3dContextPtr != IntPtr.Zero) { Marshal.Release(_d3dContextPtr); _d3dContextPtr = IntPtr.Zero; }
        if (_d3dDevicePtr != IntPtr.Zero) { Marshal.Release(_d3dDevicePtr); _d3dDevicePtr = IntPtr.Zero; }
        _frameArrived.Dispose();
    }

    private static GraphicsCaptureItem CreateCaptureItemForMonitor(IntPtr hMonitor)
    {
        const string activatableClass = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(activatableClass, activatableClass.Length, out IntPtr hClass));
        IntPtr factoryPtr = IntPtr.Zero;
        IntPtr itemAbi = IntPtr.Zero;
        try
        {
            Guid interopIid = IidGraphicsCaptureItemInterop;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(hClass, in interopIid, out factoryPtr));
            var vtbl = *(IntPtr**)factoryPtr;
            var createForMonitor = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, ref Guid, out IntPtr, int>)vtbl[4];
            Guid itemIid = IidGraphicsCaptureItem;
            Marshal.ThrowExceptionForHR(createForMonitor(factoryPtr, hMonitor, ref itemIid, out itemAbi));
            return WinRT.MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemAbi);
        }
        finally
        {
            if (itemAbi != IntPtr.Zero) Marshal.Release(itemAbi);
            if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
            if (hClass != IntPtr.Zero) WindowsDeleteString(hClass);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(PointStruct pt, uint dwFlags);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        int driverType,
        IntPtr software,
        uint flags,
        IntPtr pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out int pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, in Guid iid, out IntPtr factory);
}

public static class ScreenSamplerFactory
{
    public static IScreenSampler Create(RgbConfig cfg, string? backendOverride = null, bool strict = false)
    {
        string backend = (string.IsNullOrWhiteSpace(backendOverride) ? cfg.CaptureBackend : backendOverride)
            .Trim()
            .ToLowerInvariant();

        if (backend is "wgc" or "dxcam")
        {
            try
            {
                return new WgcScreenSampler(cfg.CaptureRegion, cfg.SampleStep, cfg.CaptureMonitor);
            }
            catch (Exception ex) when (!strict)
            {
                Console.Error.WriteLine($"WARN|wgc-fallback-bitblt|{ex.GetType().Name}|{ex.Message}");
                return new ScreenSampler(cfg.CaptureRegion, cfg.SampleStep, cfg.CaptureMonitor);
            }
        }

        if (backend == "auto")
        {
            try
            {
                return new ScreenSampler(cfg.CaptureRegion, cfg.SampleStep, cfg.CaptureMonitor);
            }
            catch (Exception ex) when (!strict)
            {
                Console.Error.WriteLine($"WARN|bitblt-fallback-wgc|{ex.GetType().Name}|{ex.Message}");
                return new WgcScreenSampler(cfg.CaptureRegion, cfg.SampleStep, cfg.CaptureMonitor);
            }
        }

        return new ScreenSampler(cfg.CaptureRegion, cfg.SampleStep, cfg.CaptureMonitor);
    }
}
