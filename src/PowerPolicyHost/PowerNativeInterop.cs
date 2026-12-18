using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Lat3ncyToolbox.PowerPolicyHost;

/// <summary>
/// Thread-safe Win32 Power Setting Notification, PowerRequest, and PowrProf scheme read/write interop.
/// Fixes P2 #21 from audit: synchronizes Hold/Release &amp; notification state under Gate, caps Events queue at 512,
/// and resets state cleanly on StopNotifications().
/// </summary>
internal static class PowerNativeInterop
{
    public const int DEVICE_NOTIFY_CALLBACK = 2;
    public const int PBT_POWERSETTINGCHANGE = 0x8013;
    public const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    public const int PBT_APMRESUMESUSPEND = 0x0007;
    public const int PowerRequestSystemRequired = 1;
    private const int MaxQueuedEvents = 512;

    public static readonly Guid SubButtons = new("4f971e89-eebd-4455-a8de-9e59040e7347");
    public static readonly Guid SubSleep = new("238c9fa8-0aad-41ed-83f4-97be242c8f20");
    public static readonly Guid SubVideo = new("7516b95f-f776-4464-8c53-06167f40cc99");
    public static readonly Guid LidAction = new("5ca83367-6e45-459f-a27b-476b1d01c936");
    public static readonly Guid StandbyIdle = new("29f6c1db-86da-48c5-9fdb-f2b67b1f44da");
    public static readonly Guid HibernateIdle = new("9d7815a6-7ee4-497e-8888-515a05f02364");
    public static readonly Guid VideoIdle = new("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e");
    public static readonly Guid RtcWake = new("bd3b718a-0680-4d9d-8ab2-e1d2b4ac806d");

    private static readonly Guid GuidLidSwitchStateChange = new("ba3e0f4d-b817-4094-a2d1-d56379e6a0f3");
    private static readonly Guid GuidAcDcPowerSource = new("5d3e9a59-e9d5-4b00-a6bd-ff34ff516548");
    private static readonly Guid GuidConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    private static readonly object Gate = new();
    private static readonly ConcurrentQueue<string> Events = new();

    private static IntPtr _lidHandle;
    private static IntPtr _powerHandle;
    private static IntPtr _displayHandle;
    private static IntPtr _resumeHandle;
    private static IntPtr _requestHandle;
    private static bool _held;

    private static int _lidState = -1;
    private static int _displayState = -1;
    private static uint _lidError;
    private static uint _powerError;
    private static uint _displayError;
    private static uint _resumeError;

    // Pin delegate to prevent GC collection while native callbacks are registered.
    private static readonly DeviceNotifyCallback CallbackDelegate = OnNotify;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint DeviceNotifyCallback(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct REASON_CONTEXT
    {
        public uint Version;
        public uint Flags;
        public string SimpleReasonString;
    }

    public sealed record Snapshot(
        int Lid,
        int DisplayState,
        bool Held,
        uint LidError,
        uint PowerError,
        uint DisplayError,
        uint ResumeError);

    public static Snapshot StartNotifications()
    {
        IntPtr cbPtr = Marshal.GetFunctionPointerForDelegate(CallbackDelegate);
        var sub = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS { Callback = cbPtr, Context = IntPtr.Zero };

        lock (Gate)
        {
            if (_lidHandle == IntPtr.Zero)
            {
                Guid g = GuidLidSwitchStateChange;
                _lidError = PowerSettingRegisterNotification(ref g, DEVICE_NOTIFY_CALLBACK, ref sub, out IntPtr h);
                _lidHandle = _lidError == 0 ? h : IntPtr.Zero;
            }
            if (_powerHandle == IntPtr.Zero)
            {
                Guid g = GuidAcDcPowerSource;
                _powerError = PowerSettingRegisterNotification(ref g, DEVICE_NOTIFY_CALLBACK, ref sub, out IntPtr h);
                _powerHandle = _powerError == 0 ? h : IntPtr.Zero;
            }
            if (_displayHandle == IntPtr.Zero)
            {
                Guid g = GuidConsoleDisplayState;
                _displayError = PowerSettingRegisterNotification(ref g, DEVICE_NOTIFY_CALLBACK, ref sub, out IntPtr h);
                _displayHandle = _displayError == 0 ? h : IntPtr.Zero;
            }
            if (_resumeHandle == IntPtr.Zero)
            {
                _resumeError = PowerRegisterSuspendResumeNotification(DEVICE_NOTIFY_CALLBACK, ref sub, out IntPtr h);
                _resumeHandle = _resumeError == 0 ? h : IntPtr.Zero;
            }
            return GetSnapshotLocked();
        }
    }

    public static void StopNotifications()
    {
        IntPtr lid, power, display, resume;
        lock (Gate)
        {
            lid = _lidHandle; _lidHandle = IntPtr.Zero;
            power = _powerHandle; _powerHandle = IntPtr.Zero;
            display = _displayHandle; _displayHandle = IntPtr.Zero;
            resume = _resumeHandle; _resumeHandle = IntPtr.Zero;
        }

        // Unregister outside Gate to prevent callback re-entrancy deadlock.
        if (lid != IntPtr.Zero) PowerSettingUnregisterNotification(lid);
        if (power != IntPtr.Zero) PowerSettingUnregisterNotification(power);
        if (display != IntPtr.Zero) PowerSettingUnregisterNotification(display);
        if (resume != IntPtr.Zero) PowerUnregisterSuspendResumeNotification(resume);

        lock (Gate)
        {
            _lidState = -1;
            _displayState = -1;
            _lidError = _powerError = _displayError = _resumeError = 0;
        }
    }

    public static bool HoldSystemRequired(string reason)
    {
        lock (Gate)
        {
            if (_held) return true;
            if (_requestHandle == IntPtr.Zero)
            {
                var ctx = new REASON_CONTEXT { Version = 0, Flags = 1, SimpleReasonString = reason };
                _requestHandle = PowerCreateRequest(ref ctx);
                if (_requestHandle == IntPtr.Zero || _requestHandle == new IntPtr(-1))
                {
                    _requestHandle = IntPtr.Zero;
                    return false;
                }
            }
            if (PowerSetRequest(_requestHandle, PowerRequestSystemRequired))
            {
                _held = true;
                return true;
            }
            return false;
        }
    }

    public static void ReleaseSystemRequired()
    {
        lock (Gate)
        {
            if (_held && _requestHandle != IntPtr.Zero)
            {
                PowerClearRequest(_requestHandle, PowerRequestSystemRequired);
                _held = false;
            }
            if (_requestHandle != IntPtr.Zero)
            {
                CloseHandle(_requestHandle);
                _requestHandle = IntPtr.Zero;
            }
        }
    }

    public static Snapshot GetSnapshot()
    {
        lock (Gate) return GetSnapshotLocked();
    }

    public static List<string> DrainEvents()
    {
        var list = new List<string>();
        while (Events.TryDequeue(out string? ev)) list.Add(ev);
        return list;
    }

    public static bool TryGetActiveScheme(out Guid scheme)
    {
        scheme = Guid.Empty;
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr pGuid) != 0 || pGuid == IntPtr.Zero)
            return false;
        try
        {
            scheme = Marshal.PtrToStructure<Guid>(pGuid);
            return true;
        }
        finally
        {
            LocalFree(pGuid);
        }
    }

    public static bool TryReadSetting(Guid scheme, Guid subGroup, Guid setting, out uint acValue, out uint dcValue)
    {
        acValue = 0;
        dcValue = 0;
        uint r1 = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, out acValue);
        uint r2 = PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, out dcValue);
        return r1 == 0 && r2 == 0;
    }

    public static bool WriteSetting(Guid scheme, Guid subGroup, Guid setting, uint? acValue, uint? dcValue)
    {
        bool ok = true;
        if (acValue is { } ac)
            ok &= PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, ac) == 0;
        if (dcValue is { } dc)
            ok &= PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, dc) == 0;
        if (ok)
            PowerSetActiveScheme(IntPtr.Zero, ref scheme);
        return ok;
    }

    private static Snapshot GetSnapshotLocked() =>
        new(_lidState, _displayState, _held, _lidError, _powerError, _displayError, _resumeError);

    private static uint OnNotify(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            if (type == PBT_POWERSETTINGCHANGE && setting != IntPtr.Zero)
            {
                var pbs = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(setting);
                int val = pbs.DataLength >= 4
                    ? Marshal.ReadInt32(setting, Marshal.OffsetOf<POWERBROADCAST_SETTING>(nameof(POWERBROADCAST_SETTING.Data)).ToInt32())
                    : pbs.Data;

                if (pbs.PowerSetting == GuidLidSwitchStateChange)
                {
                    lock (Gate) _lidState = val;
                    EnqueueBounded($"lid={val}");
                }
                else if (pbs.PowerSetting == GuidConsoleDisplayState)
                {
                    lock (Gate) _displayState = val;
                    EnqueueBounded($"display={val}");
                }
                else if (pbs.PowerSetting == GuidAcDcPowerSource)
                {
                    EnqueueBounded($"power={val}");
                }
            }
            else if (type is PBT_APMRESUMEAUTOMATIC or PBT_APMRESUMESUSPEND)
            {
                EnqueueBounded($"resume={type}");
            }
        }
        catch { }
        return 0;
    }

    private static void EnqueueBounded(string item)
    {
        while (Events.Count >= MaxQueuedEvents && Events.TryDequeue(out _)) { }
        Events.Enqueue(item);
    }

    [DllImport("powrprof.dll")] private static extern uint PowerSettingRegisterNotification(ref Guid settingGuid, uint flags, ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient, out IntPtr registrationHandle);
    [DllImport("powrprof.dll")] private static extern uint PowerSettingUnregisterNotification(IntPtr registrationHandle);
    [DllImport("powrprof.dll")] private static extern uint PowerRegisterSuspendResumeNotification(uint flags, ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient, out IntPtr registrationHandle);
    [DllImport("powrprof.dll")] private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);
    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);
    [DllImport("powrprof.dll")] private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, out uint acValueIndex);
    [DllImport("powrprof.dll")] private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, out uint dcValueIndex);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint acValueIndex);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint dcValueIndex);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr PowerCreateRequest(ref REASON_CONTEXT context);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool PowerSetRequest(IntPtr powerRequest, int requestType);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool PowerClearRequest(IntPtr powerRequest, int requestType);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr hObject);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr LocalFree(IntPtr hMem);
}
