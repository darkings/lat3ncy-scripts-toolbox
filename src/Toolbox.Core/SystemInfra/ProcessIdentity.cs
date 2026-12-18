using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Lat3ncyToolbox.Core.SystemInfra;

/// <summary>
/// Single source of truth for Windows process identity (PID + creation FILETIME),
/// preventing PID reuse false positives across AHK, Host, PowerPolicy, and Watchdog.
/// </summary>
public static class ProcessIdentity
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint SYNCHRONIZE = 0x00100000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(
        IntPtr hProcess,
        out long creationTime,
        out long exitTime,
        out long kernelTime,
        out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, char[] lpExeName, ref uint lpdwSize);

    private const uint STILL_ACTIVE = 259;

    public static (QueryResult Status, string? ImagePath, long CreationFileTimeUtc) TryGetIdentity(int pid)
    {
        if (pid <= 0)
            return (QueryResult.Exited, null, 0);

        IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return err == 5 ? (QueryResult.AccessDenied, null, 0) : (QueryResult.Exited, null, 0);
        }

        try
        {
            if (GetExitCodeProcess(hProcess, out uint exitCode) && exitCode != STILL_ACTIVE)
                return (QueryResult.Exited, null, 0);

            char[] buf = new char[1024];
            uint len = (uint)buf.Length;
            if (!QueryFullProcessImageNameW(hProcess, 0, buf, ref len))
                return (QueryResult.AccessDenied, null, 0);

            if (!GetProcessTimes(hProcess, out long creation, out _, out _, out _))
                return (QueryResult.AccessDenied, null, 0);

            return (QueryResult.Alive, new string(buf, 0, (int)len), creation);
        }
        finally
        {
            CloseHandle(hProcess);
        }
    }

    public enum QueryResult
    {
        Alive,
        Exited,
        AccessDenied
    }

    public static (QueryResult Status, long CreationFileTimeUtc) TryGetCreationFileTime(int pid)
    {
        if (pid <= 0)
            return (QueryResult.Exited, 0);

        IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return err == 5 ? (QueryResult.AccessDenied, 0) : (QueryResult.Exited, 0);
        }

        try
        {
            if (GetExitCodeProcess(hProcess, out uint exitCode) && exitCode != STILL_ACTIVE)
                return (QueryResult.Exited, 0);

            if (!GetProcessTimes(hProcess, out long creation, out _, out _, out _))
                return (QueryResult.AccessDenied, 0);

            return (QueryResult.Alive, creation);
        }
        finally
        {
            CloseHandle(hProcess);
        }
    }

    public static bool MatchesRunningProcess(int pid, long expectedCreationFileTimeUtc)
    {
        var (status, actual) = TryGetCreationFileTime(pid);
        return status == QueryResult.Alive && actual == expectedCreationFileTimeUtc;
    }

    public static long GetCurrentProcessCreationFileTime()
    {
        var (_, creation) = TryGetCreationFileTime(Environment.ProcessId);
        return creation;
    }

    public static IntPtr OpenForSync(int pid) =>
        pid > 0 ? OpenProcess(SYNCHRONIZE, false, pid) : IntPtr.Zero;

    public static void CloseNativeHandle(IntPtr handle)
    {
        if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            CloseHandle(handle);
    }

    public static string QuoteCommandLineArg(string value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        bool needsQuotes = false;
        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c) || c == '"') { needsQuotes = true; break; }
        }
        if (!needsQuotes) return value;

        var sb = new System.Text.StringBuilder(value.Length + 8);
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in value)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                sb.Append(c);
            }
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    public static bool TryKillVerifiedProcess(int pid, long expectedCreationFileTimeUtc, int waitMs = 2000)
    {
        if (!MatchesRunningProcess(pid, expectedCreationFileTimeUtc))
            return true;
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!MatchesRunningProcess(pid, expectedCreationFileTimeUtc))
                return true;
            proc.Kill(entireProcessTree: true);
            return proc.WaitForExit(waitMs);
        }
        catch
        {
            return !MatchesRunningProcess(pid, expectedCreationFileTimeUtc);
        }
    }
}
