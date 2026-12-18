using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Lat3ncyToolbox.Core.Theme;

/// <summary>
/// Switches Windows Apps/System light &amp; dark mode and broadcasts `ImmersiveColorSet` without PowerShell Add-Type.
/// </summary>
public static class WindowsColorModeService
{
    private const string PersonalizeSubKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint WM_THEMECHANGED = 0x031A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd, uint msg, UIntPtr wParam, string? lParam,
        uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

    [DllImport("uxtheme.dll", EntryPoint = "#104")]
    private static extern void RefreshImmersiveColorPolicyState();

    public sealed record ColorState(bool AppsUseLightTheme, bool SystemUsesLightTheme);

    public static ColorState GetCurrentState()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PersonalizeSubKey, writable: false);
        int apps = key?.GetValue("AppsUseLightTheme") is int a ? a : 1;
        int sys = key?.GetValue("SystemUsesLightTheme") is int s ? s : 1;
        return new ColorState(apps != 0, sys != 0);
    }

    /// <summary>
    /// Applies Windows Light/Dark mode. Returns true if any registry value actually changed.
    /// </summary>
    public static bool ApplyColorMode(ThemeMode mode, bool switchApps, bool switchSystem, bool forceBroadcast = false)
    {
        int targetValue = mode == ThemeMode.Light ? 1 : 0;
        var current = GetCurrentState();
        bool changed = false;

        using var key = Registry.CurrentUser.CreateSubKey(PersonalizeSubKey, writable: true);
        if (key == null)
            throw new InvalidOperationException("Unable to open Personalize registry key.");

        if (switchApps && (current.AppsUseLightTheme ? 1 : 0) != targetValue)
        {
            key.SetValue("AppsUseLightTheme", targetValue, RegistryValueKind.DWord);
            changed = true;
        }
        if (switchSystem && (current.SystemUsesLightTheme ? 1 : 0) != targetValue)
        {
            key.SetValue("SystemUsesLightTheme", targetValue, RegistryValueKind.DWord);
            changed = true;
        }

        if (changed || forceBroadcast)
            BroadcastThemeRefresh();

        return changed;
    }

    public static void BroadcastThemeRefresh()
    {
        try { RefreshImmersiveColorPolicyState(); } catch { }
        SendMessageTimeoutW(HWND_BROADCAST, WM_SETTINGCHANGE, UIntPtr.Zero, "ImmersiveColorSet", SMTO_ABORTIFHUNG, 1500, out _);
        SendMessageTimeoutW(HWND_BROADCAST, WM_SETTINGCHANGE, UIntPtr.Zero, "WindowsThemeElement", SMTO_ABORTIFHUNG, 1500, out _);
        SendMessageTimeoutW(HWND_BROADCAST, WM_THEMECHANGED, UIntPtr.Zero, null, SMTO_ABORTIFHUNG, 1500, out _);
    }
}
