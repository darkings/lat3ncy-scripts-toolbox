using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Lat3ncyToolbox.Core.SystemInfra;

/// <summary>
/// Safe Explorer file reveal via Win32 SHOpenFolderAndSelectItems (handles commas, spaces, quotes, Unicode).
/// Fixes broken `explorer /select,"..."` command-line escaping.
/// </summary>
public static class ShellExplorerService
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ILCreateFromPathW(string pszPath);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);

    public static bool RevealInExplorer(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        string full = Path.GetFullPath(filePath);
        if (!File.Exists(full) && !Directory.Exists(full)) return false;

        IntPtr pidl = ILCreateFromPathW(full);
        if (pidl == IntPtr.Zero) return false;
        try
        {
            int hr = SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0);
            return hr == 0;
        }
        finally
        {
            ILFree(pidl);
        }
    }

    public static bool OpenWithShell(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        string full = Path.GetFullPath(filePath);
        if (!File.Exists(full) && !Directory.Exists(full)) return false;
        using var proc = Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
        return proc != null;
    }
}
