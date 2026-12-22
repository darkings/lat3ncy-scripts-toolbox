using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Lat3ncyToolbox.Core.Rgb;

public sealed record HidDeviceInfo(
    string Path,
    ushort VendorId,
    ushort ProductId,
    ushort UsagePage,
    ushort Usage,
    ushort FeatureReportByteLength);

/// <summary>
/// Pure Win32 HID driver for Leobog Hi75 (VID_258A:PID_010C, UsagePage 0xFF00, Col06).
/// Replaces vendored `hid.pyd` and PyInstaller `hi75.exe` with zero external dependencies.
/// </summary>
public static class Hi75HidDriver
{
    public const ushort Vid = 0x258A;
    public const ushort Pid = 0x010C;
    public const ushort UsagePageRgb = 0xFF00;
    public const int ReportLength = 520;
    public const byte ReportId = 0x06;
    public const byte InitCmd = 0x84;
    public const byte DirectCmd = 0x08;
    public const int DirectLedOffset = 8;
    public const int DefaultLedCount = 120;
    public const int TakeoverBurstOff = 5;
    public const int TakeoverBurstColor = 2;

    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    public static byte[] BuildInitReport()
    {
        byte[] buf = new byte[ReportLength];
        buf[0] = ReportId;
        buf[1] = InitCmd;
        buf[4] = 0x01;
        buf[6] = 0x80;
        return buf;
    }

    public static byte[] BuildDirectReport(byte r, byte g, byte b, int ledCount = DefaultLedCount)
    {
        int count = Math.Clamp(ledCount, 1, (ReportLength - DirectLedOffset) / 3);
        byte[] buf = new byte[ReportLength];
        buf[0] = ReportId;
        buf[1] = DirectCmd;
        buf[4] = 0x01;
        buf[6] = 0x7A;
        buf[7] = 0x01;
        for (int i = 0; i < count; i++)
        {
            int off = DirectLedOffset + i * 3;
            buf[off] = r;
            buf[off + 1] = g;
            buf[off + 2] = b;
        }
        return buf;
    }

    public static List<HidDeviceInfo> Enumerate(ushort vid = Vid, ushort pid = Pid)
    {
        var results = new List<HidDeviceInfo>();
        HidD_GetHidGuid(out Guid hidGuid);

        IntPtr devInfo = SetupDiGetClassDevsW(ref hidGuid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
            return results;

        try
        {
            uint idx = 0;
            int ifaceSize = Marshal.SizeOf<SpDeviceInterfaceData>();
            while (true)
            {
                var iface = new SpDeviceInterfaceData { CbSize = (uint)ifaceSize };
                if (!SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, idx++, ref iface))
                    break;

                uint needed = 0;
                SetupDiGetDeviceInterfaceDetailW(devInfo, ref iface, IntPtr.Zero, 0, out needed, IntPtr.Zero);
                if (needed <= 4 || needed > 65536) continue;

                IntPtr detailBuf = Marshal.AllocHGlobal((int)needed);
                try
                {
                    int cbSize = IntPtr.Size == 8 ? 8 : 6;
                    Marshal.WriteInt32(detailBuf, cbSize);
                    if (!SetupDiGetDeviceInterfaceDetailW(devInfo, ref iface, detailBuf, needed, out _, IntPtr.Zero))
                        continue;

                    string? path = Marshal.PtrToStringUni(detailBuf + 4);
                    if (string.IsNullOrEmpty(path)) continue;

                    using var handle = CreateFileW(path, 0, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                    if (handle.IsInvalid) continue;

                    var attrs = new HiddAttributes { Size = (uint)Marshal.SizeOf<HiddAttributes>() };
                    if (!HidD_GetAttributes(handle, ref attrs)) continue;
                    if (vid != 0 && attrs.VendorId != vid) continue;
                    if (pid != 0 && attrs.ProductId != pid) continue;

                    ushort usagePage = 0, usage = 0, featureLen = 0;
                    if (HidD_GetPreparsedData(handle, out IntPtr preparsed) && preparsed != IntPtr.Zero)
                    {
                        try
                        {
                            if (HidP_GetCaps(preparsed, out HidpCaps caps) >= 0)
                            {
                                usagePage = caps.UsagePage;
                                usage = caps.Usage;
                                featureLen = caps.FeatureReportByteLength;
                            }
                        }
                        finally
                        {
                            HidD_FreePreparsedData(preparsed);
                        }
                    }

                    results.Add(new HidDeviceInfo(path, attrs.VendorId, attrs.ProductId, usagePage, usage, featureLen));
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }

        return results;
    }

    public static SafeFileHandle OpenPath(string path)
    {
        var handle = CreateFileW(path, GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Failed to open HID interface (Win32 error {err})");
        }
        return handle;
    }

    public static void SendFeatureReport(SafeFileHandle handle, byte[] report)
    {
        if (report.Length != ReportLength)
            throw new ArgumentException($"Feature report must be {ReportLength} bytes, got {report.Length}", nameof(report));
        if (!HidD_SetFeature(handle, report, (uint)report.Length))
        {
            int err = Marshal.GetLastWin32Error();
            throw new IOException($"HidD_SetFeature failed (Win32 error {err})");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public uint CbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HiddAttributes
    {
        public uint Size;
        public ushort VendorId;
        public ushort ProductId;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, ref HiddAttributes attributes);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HidpCaps capabilities);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_SetFeature(SafeFileHandle hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
}

/// <summary>
/// Stateful Hi75 Direct 0x08 controller with Col06 filtering, reconnect backoff, and keepalive.
/// </summary>
public sealed class Hi75Controller : IDisposable
{
    private readonly bool _enabled;
    private readonly string _preferredPath;
    private readonly int _brightness;
    private readonly int _ledCount;
    private readonly double _keepaliveS;
    private readonly double _minIntervalS;
    private readonly double _minDelta;

    private SafeFileHandle? _handle;
    private RgbByteColor? _lastColor;
    private bool _lastOff;
    private double _lastSendMonotonic;
    private double _nextOpenMonotonic;
    private int _openFailures;

    public bool Enabled => _enabled;
    public bool IsConnected => _handle is { IsInvalid: false, IsClosed: false };

    public Hi75Controller(RgbConfig cfg)
        : this(cfg.Hi75Enabled, cfg.Hi75Path, cfg.Hi75Brightness, cfg.Hi75LedCount, cfg.Hi75KeepaliveS, cfg.Hi75MinIntervalS, cfg.Hi75MinDelta)
    {
    }

    public Hi75Controller(
        bool enabled,
        string preferredPath = "auto",
        int brightness = 100,
        int ledCount = Hi75HidDriver.DefaultLedCount,
        double keepaliveS = 0.70,
        double minIntervalS = 0.08,
        double minDelta = 8.0)
    {
        _enabled = enabled;
        _preferredPath = preferredPath.Trim();
        _brightness = Math.Clamp(brightness, 0, 100);
        _ledCount = Math.Clamp(ledCount, 1, 170);
        _keepaliveS = Math.Max(0.2, keepaliveS);
        _minIntervalS = Math.Max(0.02, minIntervalS);
        _minDelta = Math.Max(0.0, minDelta);
    }

    private static double MonotonicSeconds() => Environment.TickCount64 / 1000.0;

    private bool EnsureConnected(bool isOffTarget)
    {
        if (!_enabled) return false;
        if (IsConnected) return true;
        double now = MonotonicSeconds();
        if (now < _nextOpenMonotonic) return false;

        try
        {
            var all = Hi75HidDriver.Enumerate();
            HidDeviceInfo? candidate;
            if (!string.IsNullOrEmpty(_preferredPath) && !_preferredPath.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                candidate = all.FirstOrDefault(d => string.Equals(d.Path, _preferredPath, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                candidate = all.FirstOrDefault(d =>
                    d.UsagePage == Hi75HidDriver.UsagePageRgb
                    && d.Path.Contains("COL06", StringComparison.OrdinalIgnoreCase));
            }

            if (candidate == null)
            {
                _nextOpenMonotonic = now + 0.05;
                return false;
            }

            _handle = Hi75HidDriver.OpenPath(candidate.Path);
            _openFailures = 0;
            _nextOpenMonotonic = 0.0;
            _lastColor = null;
            _lastOff = false;

            // Takeover handshake + burst so onboard rainbow is suppressed immediately.
            Hi75HidDriver.SendFeatureReport(_handle, Hi75HidDriver.BuildInitReport());
            byte[] burst = isOffTarget
                ? Hi75HidDriver.BuildDirectReport(0, 0, 0, _ledCount)
                : Hi75HidDriver.BuildDirectReport(0, 0, 0, _ledCount);
            int burstCount = isOffTarget ? Hi75HidDriver.TakeoverBurstOff : Hi75HidDriver.TakeoverBurstColor;
            for (int i = 0; i < burstCount; i++)
                Hi75HidDriver.SendFeatureReport(_handle, burst);
            _lastSendMonotonic = MonotonicSeconds();
            return true;
        }
        catch
        {
            CloseHandle();
            _openFailures++;
            double delay = Math.Min(30.0, Math.Pow(2.0, Math.Min(_openFailures - 1, 5)));
            _nextOpenMonotonic = MonotonicSeconds() + delay;
            return false;
        }
    }

    public bool Push(RgbByteColor color, bool force = false)
    {
        if (!_enabled) return false;
        if (!EnsureConnected(isOffTarget: false)) return false;

        double now = MonotonicSeconds();
        double elapsed = now - _lastSendMonotonic;
        if (!force && !_lastOff && _lastColor.HasValue)
        {
            double delta = RgbAmbientMath.ColorDelta(color, _lastColor);
            if (delta < _minDelta && elapsed < _keepaliveS) return false;
            if (elapsed < _minIntervalS) return false;
        }

        RgbByteColor scaled = RgbAmbientMath.ScaleBrightness(color, _brightness);
        try
        {
            Hi75HidDriver.SendFeatureReport(_handle!, Hi75HidDriver.BuildDirectReport(scaled.R, scaled.G, scaled.B, _ledCount));
            _lastColor = color;
            _lastOff = false;
            _lastSendMonotonic = now;
            return true;
        }
        catch
        {
            CloseHandle();
            return false;
        }
    }

    public bool Off(bool force = false)
    {
        if (!_enabled) return false;
        if (!EnsureConnected(isOffTarget: true)) return false;

        double now = MonotonicSeconds();
        if (!force && _lastOff && (now - _lastSendMonotonic) < _keepaliveS)
            return false;

        try
        {
            Hi75HidDriver.SendFeatureReport(_handle!, Hi75HidDriver.BuildDirectReport(0, 0, 0, _ledCount));
            _lastColor = new RgbByteColor(0, 0, 0);
            _lastOff = true;
            _lastSendMonotonic = now;
            return true;
        }
        catch
        {
            CloseHandle();
            return false;
        }
    }

    public void TickKeepalive()
    {
        if (!_enabled || !IsConnected) return;
        double now = MonotonicSeconds();
        if (now - _lastSendMonotonic < _keepaliveS) return;
        if (_lastOff) Off(force: true);
        else if (_lastColor.HasValue) Push(_lastColor.Value, force: true);
    }

    private void CloseHandle()
    {
        try { _handle?.Dispose(); } catch { }
        _handle = null;
    }

    public void Dispose() => CloseHandle();
}
