using System.Diagnostics;
using System.Runtime.InteropServices;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Ops;
using Lat3ncyToolbox.Core.Rgb;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Bg;

/// <summary>
/// Windowless WinExe launcher for Windows Task Scheduler (Watchdog / background tasks).
/// Replaces Watchdog-Launch.vbs, SilentRun.vbs, and Toolbox-Launch.vbs with zero console flash and true exit codes.
/// </summary>
internal static class Program
{
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

    public static int Main(string[] args)
    {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
        string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
        if (args.Length == 0 || args[0].Equals("watchdog", StringComparison.OrdinalIgnoreCase))
            return new WatchdogService(repo).RunWatchdogCycle();

        if (args[0].Equals("start", StringComparison.OrdinalIgnoreCase))
            return new WatchdogService(repo).StartAhk() ? 0 : 1;

        if (args[0].Equals("rgb-ambient", StringComparison.OrdinalIgnoreCase))
            return new RgbAmbientService(repo).RunAmbient();

        string cli = Path.Combine(AppContext.BaseDirectory, "toolbox-cli.exe");
        if (!File.Exists(cli)) return 1;

        var psi = new ProcessStartInfo
        {
            FileName = cli,
            Arguments = string.Join(" ", args.Select(ProcessIdentity.QuoteCommandLineArg)),
            WorkingDirectory = repo,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return 1;
        proc.WaitForExit();
        return proc.ExitCode;
    }
}
