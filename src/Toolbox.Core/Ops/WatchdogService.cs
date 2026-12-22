using System.Diagnostics;
using System.Text.Json;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Rgb;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Ops;

public sealed record ResidentStatus(string Name, string State, int? Pid, string Detail);

/// <summary>
/// Unified native watchdog, launcher, and repo-scoped process supervisor.
/// Replaces `Ensure-ToolboxRunning.ps1`, `Start-Toolbox.ps1`, `ToolboxProcess.ps1`,
/// `Watchdog-Launch.vbs`, and `SilentRun.vbs` — zero VBS shims and real exit codes.
/// </summary>
public sealed class WatchdogService
{
    private readonly string _repoRoot;
    private readonly RollingLogger _logger;

    public WatchdogService(string repoRoot, RollingLogger? logger = null)
    {
        _repoRoot = RepoLocator.CanonicalizePath(repoRoot);
        _logger = logger ?? new RollingLogger(Path.Combine(RepoLocator.GetLocalAppDataRoot(), "startup.log"));
    }

    public string RepoHash => RepoLocator.ComputeRepoHashHex(_repoRoot, 16);
    public string InstanceHash => RepoLocator.ComputeInstanceHashHex(_repoRoot);
    public string AhkInstanceMutexName => $"Local\\Lat3ncyToolboxInstance-{InstanceHash}";
    public string DeployLeaseMutexName => $"Local\\Lat3ncyToolboxInstance-{InstanceHash}-Deployment";

    public bool IsDeployLeaseHeld()
    {
        Mutex? mutex = null;
        bool owned = false;
        try
        {
            if (!Mutex.TryOpenExisting(DeployLeaseMutexName, out mutex) || mutex == null)
                return false;
            try { owned = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { owned = true; }
            return !owned;
        }
        catch (UnauthorizedAccessException)
        {
            // Lease exists in kernel namespace and is held by a higher-IL process.
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (owned && mutex != null)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
            mutex?.Dispose();
        }
    }

    public bool IsAhkRunning()
    {
        if (TryOpenAhkMutex(AhkInstanceMutexName))
            return true;

        // From SSH Session 0, `Local\` resolves to Session 0 rather than the interactive desktop session.
        if (Process.GetCurrentProcess().SessionId == 0)
        {
            var sessions = new HashSet<int>();
            foreach (string procName in new[] { "AutoHotkey64", "AutoHotkey32", "AutoHotkeyUX" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        using (p)
                        {
                            if (p.SessionId > 0) sessions.Add(p.SessionId);
                        }
                    }
                }
                catch { }
            }
            foreach (int sid in sessions)
            {
                if (TryOpenAhkMutex($@"Session\{sid}\Lat3ncyToolboxInstance-{InstanceHash}"))
                    return true;
            }
        }
        return false;
    }

    private static bool TryOpenAhkMutex(string name)
    {
        try
        {
            if (Mutex.TryOpenExisting(name, out var m))
            {
                m.Dispose();
                return true;
            }
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // Mutex exists in kernel namespace and is owned by a higher-IL main.ahk process.
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    public ResidentStatus CheckPowerPolicyHeartbeat(string? customStatusFile = null)
    {
        string path = customStatusFile ?? Path.Combine(RepoLocator.GetLocalAppDataRoot(), "power-policy-status.json");
        if (!File.Exists(path))
            return new ResidentStatus("powerPolicy", "not-running", null, "no_heartbeat");

        try
        {
            using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(path, 16384));
            var root = doc.RootElement;
            int pid = root.TryGetProperty("pid", out var p) && p.TryGetInt32(out int pidVal) ? pidVal : 0;
            long createdFt = root.TryGetProperty("creationFileTimeUtc", out var ft) && ft.TryGetInt64(out long ftVal) ? ftVal : 0;
            string updatedRaw = root.TryGetProperty("updatedUtc", out var u) ? u.GetString() ?? "" : "";

            if (!DateTimeOffset.TryParse(updatedRaw, null, System.Globalization.DateTimeStyles.RoundtripKind, out var updatedUtc))
                return new ResidentStatus("powerPolicy", "unknown", pid, "invalid_timestamp");

            TimeSpan age = DateTimeOffset.UtcNow - updatedUtc.ToUniversalTime();
            if (age > TimeSpan.FromSeconds(45) || age < TimeSpan.FromMinutes(-5))
                return new ResidentStatus("powerPolicy", "not-running", pid, "stale_heartbeat");

            if (root.TryGetProperty("repoRoot", out var rrEl) && rrEl.ValueKind == JsonValueKind.String)
            {
                string hbRepo = rrEl.GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(hbRepo)
                    && !string.Equals(RepoLocator.CanonicalizePath(hbRepo), _repoRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return new ResidentStatus("powerPolicy", "not-running", pid, "repo_mismatch");
                }
            }

            if (createdFt > 0)
            {
                var (status, actualFt) = ProcessIdentity.TryGetCreationFileTime(pid);
                if (status == ProcessIdentity.QueryResult.Exited)
                    return new ResidentStatus("powerPolicy", "not-running", pid, "process_exited");
                if (status == ProcessIdentity.QueryResult.Alive && actualFt != createdFt)
                    return new ResidentStatus("powerPolicy", "not-running", pid, "pid_reused");
            }
            return new ResidentStatus("powerPolicy", "running", pid, "heartbeat_fresh");
        }
        catch (Exception ex)
        {
            return new ResidentStatus("powerPolicy", "unknown", null, ex.GetType().Name);
        }
    }

    public string? FindAutoHotkeyV2()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AutoHotkey", "v2", "AutoHotkey64.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AutoHotkey", "v2", "AutoHotkeyU64.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "AutoHotkey", "v2", "AutoHotkey64.exe"),
            Path.Combine(userProfile, "scoop", "apps", "autohotkey", "current", "v2", "AutoHotkey64.exe"),
            Path.Combine(userProfile, "scoop", "apps", "autohotkey", "current", "v2", "AutoHotkeyU64.exe")
        ];
        string? direct = candidates.FirstOrDefault(File.Exists);
        if (direct != null) return direct;

        try
        {
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (string dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    foreach (string exe in new[] { "AutoHotkey64.exe", "AutoHotkeyU64.exe" })
                    {
                        string p = Path.Combine(dir, exe);
                        if (File.Exists(p)) return p;
                    }
                }
            }
        }
        catch { }

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\AutoHotkey");
            string? installDir = key?.GetValue("InstallDir") as string;
            if (!string.IsNullOrWhiteSpace(installDir))
            {
                foreach (string exe in new[] { "AutoHotkey64.exe", "AutoHotkeyU64.exe" })
                {
                    string p = Path.Combine(installDir, "v2", exe);
                    if (File.Exists(p)) return p;
                }
            }
        }
        catch { }

        return null;
    }

    public bool StartAhk()
    {
        string? ahk = FindAutoHotkeyV2();
        string mainAhk = Path.Combine(_repoRoot, "ahk", "main.ahk");
        if (string.IsNullOrEmpty(ahk) || !File.Exists(mainAhk))
        {
            _logger.Error("StartAhk failed: AutoHotkey v2 or main.ahk missing");
            return false;
        }

        var psi = new ProcessStartInfo
        {
            FileName = ahk,
            Arguments = ProcessIdentity.QuoteCommandLineArg(mainAhk),
            WorkingDirectory = _repoRoot,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return false;
        _logger.Info($"StartAhk launched pid={proc.Id}");
        return true;
    }

    public int RunWatchdogCycle()
    {
        if (IsDeployLeaseHeld())
        {
            _logger.Info("watchdog skipped: deploy lease active");
            return 0;
        }

        int exitCode = 0;
        if (!IsAhkRunning())
        {
            _logger.Warn("AHK not running; restarting");
            if (!StartAhk()) exitCode = 1;
        }

        if (ControlsStore.IsModuleEnabled(_repoRoot, "power", defaultWhenMissing: true))
        {
            var pp = CheckPowerPolicyHeartbeat();
            if (pp.State == "not-running")
            {
                _logger.Warn($"PowerPolicy not running ({pp.Detail}); requesting scheduled task start");
                TryStartScheduledTask("PowerPolicy");
            }
        }
        TryRecoverPausedRgb();
        return exitCode;
    }

    public bool TryRecoverPausedRgb(
        TimeSpan? staleAge = null,
        Action<string>? startTaskOverride = null,
        Func<bool>? isWriterHeldOverride = null)
    {
        string marker = Path.Combine(_repoRoot, ".tmp", "rgb-paused-by-build.flag");
        if (!File.Exists(marker))
            return false;

        bool writerHeld = (isWriterHeldOverride ?? RgbAmbientService.IsWriterMutexHeld)();
        if (writerHeld)
        {
            try { File.Delete(marker); } catch { }
            return false;
        }

        if (!ControlsStore.IsModuleEnabled(_repoRoot, "rgb", defaultWhenMissing: true))
        {
            try { File.Delete(marker); } catch { }
            return false;
        }

        TimeSpan age = DateTime.UtcNow - File.GetLastWriteTimeUtc(marker);
        if (age < (staleAge ?? TimeSpan.FromSeconds(30)))
            return false;

        _logger.Warn("RGB-Ambient pause marker is stale; recovering scheduled task");
        (startTaskOverride ?? TryStartScheduledTask)("RGB-Ambient");
        try { File.Delete(marker); } catch { }
        return true;
    }

    private static void TryStartScheduledTask(string taskName)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe"),
                Arguments = $"/Run /TN {ProcessIdentity.QuoteCommandLineArg(taskName)}",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(5000);
        }
        catch { }
    }
}
