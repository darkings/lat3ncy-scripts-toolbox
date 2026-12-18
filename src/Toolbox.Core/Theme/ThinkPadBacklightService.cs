using System.Runtime.InteropServices;

namespace Lat3ncyToolbox.Core.Theme;

/// <summary>
/// Direct native ThinkPad keyboard backlight control via Lenovo Keyboard_Core / `\\.\IBMPMDRV` or WMI-free DLL lookup.
/// Safely no-ops on non-ThinkPad machines without compiling C# at runtime via PowerShell Add-Type.
/// </summary>
public static class ThinkPadBacklightService
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 1;
    private const uint FILE_SHARE_WRITE = 2;
    private const uint OPEN_EXISTING = 3;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint GetKeyboardBackLightStatusDelegate(out uint level);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint SetKeyboardBackLightStatusDelegate(uint level);

    private static readonly string[] CandidateDllPaths =
    [
        @"C:\ProgramData\Lenovo\ImController\Plugins\ThinkKeyboardPlugin\x64\Keyboard_Core.dll",
        @"C:\ProgramData\Lenovo\ImController\Plugins\ThinkKeyboardPlugin\x86\Keyboard_Core.dll",
        @"C:\Program Files\Lenovo\Hotkey\Keyboard_Core.dll",
        @"C:\Windows\System32\drivers\Lenovo\Keyboard_Core.dll"
    ];

    private static IntPtr _moduleHandle;
    private static bool _probed;
    private static readonly object Gate = new();

    public static bool IsAvailable()
    {
        EnsureLoaded();
        return _moduleHandle != IntPtr.Zero;
    }

    public static int? GetLevel()
    {
        EnsureLoaded();
        if (_moduleHandle == IntPtr.Zero) return null;
        if (!NativeLibrary.TryGetExport(_moduleHandle, "GetKeyboardBackLightStatus", out IntPtr sym))
            return null;
        try
        {
            var fn = Marshal.GetDelegateForFunctionPointer<GetKeyboardBackLightStatusDelegate>(sym);
            uint rc = fn(out uint level);
            return rc == 0 ? (int)(level & 0x3) : null;
        }
        catch
        {
            return null;
        }
    }

    public static bool SetLevel(int level)
    {
        if (level is < 0 or > 2) return false;
        EnsureLoaded();
        if (_moduleHandle == IntPtr.Zero) return false;
        if (!NativeLibrary.TryGetExport(_moduleHandle, "SetKeyboardBackLightStatus", out IntPtr sym))
            return false;
        try
        {
            var fn = Marshal.GetDelegateForFunctionPointer<SetKeyboardBackLightStatusDelegate>(sym);
            return fn((uint)level) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureLoaded()
    {
        if (_probed) return;
        lock (Gate)
        {
            if (_probed) return;
            _probed = true;
            foreach (string path in CandidateDllPaths)
            {
                if (!File.Exists(path)) continue;
                if (NativeLibrary.TryLoad(path, out IntPtr handle))
                {
                    _moduleHandle = handle;
                    return;
                }
            }
        }
    }
}
