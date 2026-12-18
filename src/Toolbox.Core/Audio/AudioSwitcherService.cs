using System.Runtime.InteropServices;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Audio;

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault, int State);

public sealed record AudioSwitchOutcome(string Code, string Detail);

/// <summary>
/// Clean .NET 10 CoreAudio + Bluetooth A2DP switcher replacing legacy C# 5 `AudioSwitcher.cs`.
/// Fixes M02: verifies VT_LPWSTR (31), releases all COM RCWs in finally, queries IID_IPolicyConfigVista,
/// uses configurable headset/speaker keywords, and waits via IMMNotificationClient events instead of blind COM polling.
/// </summary>
public sealed class AudioSwitcherService
{
    private const int DataFlowRender = 0;
    private const int DeviceStateActive = 1;
    private const int DeviceStateAll = 0x0F;
    private const ushort VtLpwstr = 31;
    private const uint CrNoSuchDevinst = 0xE000020B;

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid ClsidPolicyConfig = new("294935CE-F637-4E7C-A41B-AB255460B862");
    private static readonly Guid IidPolicyConfigVista = new("568B9108-44BF-40B4-9006-86AFE5B5A620");
    private static readonly Guid A2dpSinkUuid = new("0000110B-0000-1000-8000-00805F9B34FB");

    private static PropertyKey PkeyFriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    private static PropertyKey PkeyDeviceDesc = new(new Guid("B3F8FA53-0004-438E-9003-51A46E139BFC"), 6);

    private readonly string _repoRoot;
    private readonly RollingLogger _logger;

    public AudioSwitcherService(string repoRoot, RollingLogger? logger = null)
    {
        _repoRoot = RepoLocator.CanonicalizePath(repoRoot);
        _logger = logger ?? new RollingLogger(Path.Combine(RepoLocator.GetLocalAppDataRoot(), "audio-switcher.log"));
    }

    public string ConfigPath => Path.Combine(_repoRoot, "tools", "audio-switcher", "config.toml");

    public List<AudioDeviceInfo> ListDevices(int stateMask, out string defaultId)
    {
        var result = new List<AudioDeviceInfo>();
        defaultId = "";
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        try
        {
            Type? type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (type == null) return result;
            enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(type);
            if (enumerator == null) return result;

            try
            {
                if (enumerator.GetDefaultAudioEndpoint(DataFlowRender, 1, out IMMDevice? defDev) == 0 && defDev != null)
                {
                    try { defDev.GetId(out defaultId); }
                    finally { Marshal.ReleaseComObject(defDev); }
                }
            }
            catch { }

            if (enumerator.EnumAudioEndpoints(DataFlowRender, stateMask, out collection) != 0 || collection == null)
                return result;

            if (collection.GetCount(out int count) != 0)
                return result;

            for (int i = 0; i < count; i++)
            {
                IMMDevice? dev = null;
                IPropertyStore? props = null;
                try
                {
                    if (collection.Item(i, out dev) != 0 || dev == null) continue;
                    if (dev.GetState(out int state) != 0) continue;
                    if (dev.GetId(out string id) != 0 || string.IsNullOrWhiteSpace(id)) continue;

                    string name = "Unknown";
                    if (dev.OpenPropertyStore(0, out props) == 0 && props != null)
                    {
                        name = ReadPropString(props, ref PkeyFriendlyName)
                            ?? ReadPropString(props, ref PkeyDeviceDesc)
                            ?? "Unknown";
                    }

                    result.Add(new AudioDeviceInfo(
                        id,
                        name,
                        !string.IsNullOrEmpty(defaultId) && string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase),
                        state));
                }
                catch { }
                finally
                {
                    if (props != null) try { Marshal.ReleaseComObject(props); } catch { }
                    if (dev != null) try { Marshal.ReleaseComObject(dev); } catch { }
                }
            }
            return result;
        }
        finally
        {
            if (collection != null) try { Marshal.ReleaseComObject(collection); } catch { }
            if (enumerator != null) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }
    }

    public bool SetDefaultEndpoint(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        Guid clsid = ClsidPolicyConfig;
        Guid iid = IidPolicyConfigVista;
        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out IntPtr pPolicy);
        if (hr != 0 || pPolicy == IntPtr.Zero) return false;
        try
        {
            IntPtr vtable = Marshal.ReadIntPtr(pPolicy);
            IntPtr funcPtr = Marshal.ReadIntPtr(vtable, 12 * IntPtr.Size);
            var setDef = Marshal.GetDelegateForFunctionPointer<SetDefaultEndpointDelegate>(funcPtr);
            int r1 = setDef(pPolicy, deviceId, 0);
            int r2 = setDef(pPolicy, deviceId, 1);
            int r3 = setDef(pPolicy, deviceId, 2);
            if (r1 == unchecked((int)CrNoSuchDevinst) || r2 == unchecked((int)CrNoSuchDevinst) || r3 == unchecked((int)CrNoSuchDevinst))
                return false;
            return r1 == 0 || r2 == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.Release(pPolicy);
        }
    }

    public AudioSwitchOutcome Toggle()
    {
        if (!ControlsStore.IsModuleEnabled(_repoRoot, "audio", defaultWhenMissing: true))
            return new AudioSwitchOutcome("DISABLED", "音频切换已在工具箱设置中关闭");

        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        string[] headsetKw = cfg.GetStringArray("preferred.headset_keywords", ["AirPods"]);
        string[] headsetEx = cfg.GetStringArray("preferred.headset_exclude", ["Hands-Free", "iPhone"]);
        string[] speakerKw = cfg.GetStringArray("preferred.speaker_keywords", ["G27Q2", "NVIDIA", "Realtek", "扬声器"]);
        string[] speakerEx = cfg.GetStringArray("preferred.speaker_exclude", ["Hands-Free"]);
        int connectWaitMs = Math.Clamp(cfg.GetInt("behavior.connect_wait_ms", 12000), 1000, 45000);

        var active = ListDevices(DeviceStateActive, out string defaultId);
        var current = active.FirstOrDefault(d => d.IsDefault);
        var headset = FindMatch(active, headsetKw, headsetEx);
        var speaker = FindMatch(active, speakerKw, speakerEx);

        if (current != null && headset != null && string.Equals(current.Id, headset.Id, StringComparison.OrdinalIgnoreCase))
        {
            if (speaker == null)
                return new AudioSwitchOutcome("ONLY_ONE", current.Name);
            return SetDefaultEndpoint(speaker.Id)
                ? new AudioSwitchOutcome("SWITCHED", speaker.Name)
                : new AudioSwitchOutcome("ERROR", "切换到扬声器失败");
        }

        if (headset != null)
        {
            return SetDefaultEndpoint(headset.Id)
                ? new AudioSwitchOutcome("SWITCHED", headset.Name)
                : new AudioSwitchOutcome("ERROR", "切换到耳机失败");
        }

        // Headset not currently active: attempt A2DP wake/enable and wait for ACTIVE state via events
        _logger.Info("headset not active; attempting A2DP enable/recovery");
        TryBounceBluetoothA2dp(headsetKw, headsetEx, bounceDisable: false);
        var woken = WaitForActiveHeadset(headsetKw, headsetEx, Math.Min(4000, connectWaitMs));
        if (woken == null)
        {
            TryBounceBluetoothA2dp(headsetKw, headsetEx, bounceDisable: true);
            woken = WaitForActiveHeadset(headsetKw, headsetEx, connectWaitMs);
        }

        if (woken != null && SetDefaultEndpoint(woken.Id))
            return new AudioSwitchOutcome("SWITCHED", woken.Name);

        return new AudioSwitchOutcome("ERROR", "耳机未就绪");
    }

    public AudioSwitchOutcome EnsureHeadset()
    {
        if (!ControlsStore.IsModuleEnabled(_repoRoot, "audio", defaultWhenMissing: true))
            return new AudioSwitchOutcome("DISABLED", "音频切换已在工具箱设置中关闭");

        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        string[] headsetKw = cfg.GetStringArray("preferred.headset_keywords", ["AirPods"]);
        string[] headsetEx = cfg.GetStringArray("preferred.headset_exclude", ["Hands-Free", "iPhone"]);
        int connectWaitMs = Math.Clamp(cfg.GetInt("behavior.connect_wait_ms", 12000), 1000, 45000);

        var active = ListDevices(DeviceStateActive, out _);
        var headset = FindMatch(active, headsetKw, headsetEx);
        if (headset != null)
        {
            if (headset.IsDefault) return new AudioSwitchOutcome("ALREADY", headset.Name);
            return SetDefaultEndpoint(headset.Id)
                ? new AudioSwitchOutcome("SWITCHED", headset.Name)
                : new AudioSwitchOutcome("ERROR", "切换到耳机失败");
        }

        TryBounceBluetoothA2dp(headsetKw, headsetEx, bounceDisable: false);
        var woken = WaitForActiveHeadset(headsetKw, headsetEx, connectWaitMs);
        if (woken != null && SetDefaultEndpoint(woken.Id))
            return new AudioSwitchOutcome("SWITCHED", woken.Name);

        return new AudioSwitchOutcome("ERROR", "耳机未就绪");
    }

    private AudioDeviceInfo? WaitForActiveHeadset(string[] keywords, string[] exclude, int timeoutMs)
    {
        using var signal = new AutoResetEvent(false);
        IMMDeviceEnumerator? enumerator = null;
        EndpointChangeWatcher? watcher = null;
        try
        {
            Type? type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (type != null)
            {
                enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(type);
                if (enumerator != null)
                {
                    watcher = new EndpointChangeWatcher(signal);
                    enumerator.RegisterEndpointNotificationCallback(watcher);
                }
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                var active = ListDevices(DeviceStateActive, out _);
                var match = FindMatch(active, keywords, exclude);
                if (match != null) return match;

                int remaining = (int)Math.Max(50, Math.Min(500, timeoutMs - sw.ElapsedMilliseconds));
                signal.WaitOne(remaining);
            }
            return null;
        }
        finally
        {
            if (enumerator != null && watcher != null)
            {
                try { enumerator.UnregisterEndpointNotificationCallback(watcher); } catch { }
            }
            if (enumerator != null) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }
    }

    private bool TryBounceBluetoothA2dp(string[] keywords, string[] exclude, bool bounceDisable)
    {
        var radioParams = new BLUETOOTH_FIND_RADIO_PARAMS { dwSize = Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>() };
        IntPtr hFindRadio = BluetoothFindFirstRadio(ref radioParams, out IntPtr hRadio);
        if (hFindRadio == IntPtr.Zero) return false;

        bool touched = false;
        try
        {
            do
            {
                try
                {
                    var search = new BLUETOOTH_DEVICE_SEARCH_PARAMS
                    {
                        dwSize = Marshal.SizeOf<BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
                        fReturnAuthenticated = true,
                        fReturnRemembered = true,
                        fReturnConnected = true,
                        hRadio = hRadio
                    };
                    var info = new BLUETOOTH_DEVICE_INFO { dwSize = Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>() };
                    IntPtr hFindDev = BluetoothFindFirstDevice(ref search, ref info);
                    if (hFindDev != IntPtr.Zero)
                    {
                        try
                        {
                            do
                            {
                                if (info.Address == 0) continue;
                                if (!MatchesName(info.szName, keywords, exclude)) continue;

                                Guid a2dp = A2dpSinkUuid;
                                if (bounceDisable)
                                {
                                    uint dis = BluetoothSetServiceState(hRadio, ref info, ref a2dp, 0);
                                    _logger.Info($"A2DP bounce disable dev={info.szName} err={dis}");
                                    Thread.Sleep(700);
                                }
                                uint en = BluetoothSetServiceState(hRadio, ref info, ref a2dp, 1);
                                _logger.Info($"A2DP enable dev={info.szName} err={en}");
                                if (en is 0 or 87) touched = true;
                            } while (BluetoothFindNextDevice(hFindDev, ref info));
                        }
                        finally
                        {
                            BluetoothFindDeviceClose(hFindDev);
                        }
                    }
                }
                finally
                {
                    if (hRadio != IntPtr.Zero) CloseHandle(hRadio);
                }
            } while (BluetoothFindNextRadio(hFindRadio, out hRadio));
        }
        finally
        {
            BluetoothFindRadioClose(hFindRadio);
        }
        return touched;
    }

    public static AudioDeviceInfo? FindMatch(IEnumerable<AudioDeviceInfo> devices, string[] keywords, string[] exclude)
    {
        foreach (string kw in keywords)
        {
            if (string.IsNullOrWhiteSpace(kw)) continue;
            var hit = devices.FirstOrDefault(d =>
                d.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                && !exclude.Any(ex => !string.IsNullOrWhiteSpace(ex) && d.Name.Contains(ex, StringComparison.OrdinalIgnoreCase)));
            if (hit != null) return hit;
        }
        return null;
    }

    private static bool MatchesName(string? name, string[] keywords, string[] exclude)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (exclude.Any(ex => !string.IsNullOrWhiteSpace(ex) && name.Contains(ex, StringComparison.OrdinalIgnoreCase)))
            return false;
        return keywords.Any(kw => !string.IsNullOrWhiteSpace(kw) && name.Contains(kw, StringComparison.OrdinalIgnoreCase));
    }

    private static string? ReadPropString(IPropertyStore props, ref PropertyKey key)
    {
        if (props.GetValue(ref key, out PropVariant pv) != 0)
            return null;
        try
        {
            return pv.vt == VtLpwstr && pv.pwszVal != IntPtr.Zero
                ? Marshal.PtrToStringUni(pv.pwszVal)
                : null;
        }
        finally
        {
            PropVariantClear(ref pv);
        }
    }

    private sealed class EndpointChangeWatcher(AutoResetEvent signal) : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, int newState) => signal.Set();
        public void OnDeviceAdded(string deviceId) => signal.Set();
        public void OnDeviceRemoved(string deviceId) { }
        public void OnDefaultDeviceChanged(int flow, int role, string defaultDeviceId) => signal.Set();
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int SetDefaultEndpointDelegate(IntPtr pThis, [MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);

    [StructLayout(LayoutKind.Sequential)]
    public struct PropertyKey(Guid fmtid, uint pid)
    {
        public Guid fmtid = fmtid;
        public uint pid = pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pwszVal;
        [FieldOffset(16)] public long unionTail;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_FIND_RADIO_PARAMS { public int dwSize; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_DEVICE_SEARCH_PARAMS
    {
        public int dwSize;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnAuthenticated;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnUnknown;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fIssueInquiry;
        public byte cTimeoutMultiplier;
        public IntPtr hRadio;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BLUETOOTH_DEVICE_INFO
    {
        public int dwSize;
        public ulong Address;
        public uint ulClassofDevice;
        [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
        public SYSTEMTIME stLastSeen;
        public SYSTEMTIME stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection? devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMNotificationClient
    {
        void OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, int dwNewState);
        void OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
        void OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
        void OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string pwstrDefaultDeviceId);
        void OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PropertyKey key);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice? device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, out IntPtr iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore? props);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint clsCtx, ref Guid iid, out IntPtr ppv);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS pbtfrp, out IntPtr phRadio);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern bool BluetoothFindNextRadio(IntPtr hFind, out IntPtr phRadio);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern bool BluetoothFindRadioClose(IntPtr hFind);

    [DllImport("bthprops.cpl", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr BluetoothFindFirstDevice(ref BLUETOOTH_DEVICE_SEARCH_PARAMS pbtsp, ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("bthprops.cpl", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool BluetoothFindNextDevice(IntPtr hFind, ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern bool BluetoothFindDeviceClose(IntPtr hFind);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern uint BluetoothSetServiceState(IntPtr hRadio, ref BLUETOOTH_DEVICE_INFO pbtdi, ref Guid pGuidService, uint dwServiceFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
