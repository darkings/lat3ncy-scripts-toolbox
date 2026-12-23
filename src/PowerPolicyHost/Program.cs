using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace Lat3ncyToolbox.PowerPolicyHost;

/// <summary>
/// Standalone compiled .NET 10 elevated power-policy daemon designed to be staged under
/// `%ProgramFiles%\Lat3ncyToolbox\PowerPolicy\` (read-only for standard users).
/// Permanently eliminates S01 (UAC bypass via user-writable PowerShell scripts), Run-PowerPolicy.vbs,
/// runtime Add-Type compilation, PS 5.1/7 timezone drift, and Get-Process handle leaks.
/// </summary>
internal static class Program
{
    private const string ResidentMutexName = @"Global\Lat3ncyToolbox-PowerPolicy-v2";

    private static readonly string[] DefaultWakeWhitelist =
    [
        "键盘", "Keyboard", "鼠标", "Mouse", "HID"
    ];

    public static int Main(string[] args)
    {
        bool dryRun = args.Contains("--dry-run", StringComparer.OrdinalIgnoreCase);
        bool selfTest = args.Contains("--self-test", StringComparer.OrdinalIgnoreCase);
        bool restore = args.Contains("--restore", StringComparer.OrdinalIgnoreCase);
        string? configArg = GetArgValue(args, "--config");
        string? repoArg = GetArgValue(args, "--repo");

        if (selfTest)
        {
            var snap = PowerNativeInterop.StartNotifications();
            PowerNativeInterop.StopNotifications();
            bool ok = snap.LidError == 0 && snap.PowerError == 0 && snap.DisplayError == 0 && snap.ResumeError == 0;
            Console.WriteLine(ok ? "PASS: PowerPolicyHost native self-test" : $"FAIL: errors={snap.LidError},{snap.PowerError},{snap.DisplayError},{snap.ResumeError}");
            return ok ? 0 : 1;
        }

        string localRoot = PowerPolicyInfra.GetLocalAppDataRoot();
        var logger = new PowerPolicyInfra.RollingLog(Path.Combine(localRoot, "power-policy.log"));
        string configPath = ResolveConfigPath(configArg, repoArg);
        string repoRoot = repoArg ?? PowerPolicyInfra.FindRepositoryRoot() ?? AppContext.BaseDirectory;

        if (restore)
        {
            RestoreBackups(localRoot, logger);
            RestoreDisabledWakeDevices(localRoot, logger);
            return 0;
        }

        using var residentMutex = new Mutex(true, ResidentMutexName, out bool created);
        if (!created && !dryRun)
        {
            logger.Info("PowerPolicyHost already running; exiting duplicate.");
            return 0;
        }

        string statusFile = Path.Combine(localRoot, "power-policy-status.json");
        string stopFile = Path.Combine(localRoot, "power-policy.stop");
        long creationFt = PowerPolicyInfra.GetCurrentProcessCreationFileTime();
        var cfg = LoadConfig(configPath);

        if (dryRun)
        {
            bool caf = IsCaffeineActive(cfg.CoffeeDir);
            Console.WriteLine($"DRY-RUN config={configPath} caffeine={caf} acHibernateSec={cfg.AcHibernateSec} dcHibernateSec={cfg.DcHibernateSec}");
            return 0;
        }

        var reg = PowerNativeInterop.StartNotifications();
        logger.Info($"started pid={Environment.ProcessId} lidErr={reg.LidError} pwrErr={reg.PowerError} dispErr={reg.DisplayError} resErr={reg.ResumeError}");

        DateTime lastWakeSweepUtc = DateTime.MinValue;
        DateTime lastDriftCheckUtc = DateTime.MinValue;
        DateTime lastHeartbeatUtc = DateTime.MinValue;
        bool? lastCaffeine = null;
        bool? lastEnabled = null;
        string? lastConfigHash = null;
        string controlsPath = Path.Combine(PowerPolicyInfra.CanonicalizePath(repoRoot), ".toolbox-controls.json");
        long lastControlsMtime = -1, lastControlsSize = -1;
        bool cachedEnabled = true;
        long lastConfigMtime = -1, lastConfigSize = -1;
        string cachedConfigHash = "";
        TimeSpan heartbeatInterval = TimeSpan.FromSeconds(25);

        try
        {
            while (true)
            {
                if (File.Exists(stopFile))
                {
                    logger.Info("graceful stop requested via stop file");
                    try { File.Delete(stopFile); } catch { }
                    break;
                }

                try
                {
                    // Cache controls enable flag by file mtime/size (avoids 1Hz JSON parsing)
                    var ctrlInfo = new FileInfo(controlsPath);
                    long cMtime = ctrlInfo.Exists ? ctrlInfo.LastWriteTimeUtc.Ticks : 0;
                    long cSize = ctrlInfo.Exists ? ctrlInfo.Length : 0;
                    if (cMtime != lastControlsMtime || cSize != lastControlsSize)
                    {
                        cachedEnabled = PowerPolicyInfra.IsPowerModuleEnabled(repoRoot, defaultWhenMissing: true);
                        lastControlsMtime = cMtime;
                        lastControlsSize = cSize;
                    }

                    if (!cachedEnabled)
                    {
                        PowerNativeInterop.ReleaseSystemRequired();
                        bool enabledChanged = lastEnabled != false;
                        lastEnabled = false;
                        if (enabledChanged || DateTime.UtcNow - lastHeartbeatUtc >= heartbeatInterval)
                        {
                            WriteHeartbeat(statusFile, repoRoot, creationFt, caffeine: false, enabled: false, configHash: cachedConfigHash);
                            lastHeartbeatUtc = DateTime.UtcNow;
                        }
                        Thread.Sleep(2000);
                        continue;
                    }

                    // Cache config.toml and SHA256 fingerprint by file mtime/size (avoids 1Hz double file reads)
                    var cfgInfo = new FileInfo(configPath);
                    long cfgMtime = cfgInfo.Exists ? cfgInfo.LastWriteTimeUtc.Ticks : 0;
                    long cfgSize = cfgInfo.Exists ? cfgInfo.Length : 0;
                    bool configChanged = false;
                    if (cfgMtime != lastConfigMtime || cfgSize != lastConfigSize)
                    {
                        cfg = LoadConfig(configPath);
                        cachedConfigHash = ComputeConfigFingerprint(configPath);
                        configChanged = lastConfigHash != null && !string.Equals(lastConfigHash, cachedConfigHash, StringComparison.Ordinal);
                        lastConfigMtime = cfgMtime;
                        lastConfigSize = cfgSize;
                    }

                    bool caffeine = IsCaffeineActive(cfg.CoffeeDir);
                    if (caffeine)
                        PowerNativeInterop.HoldSystemRequired("Lat3ncyToolbox Caffeine active");
                    else
                        PowerNativeInterop.ReleaseSystemRequired();

                    var events = PowerNativeInterop.DrainEvents();
                    bool enabledFlip = lastEnabled != true;
                    bool stateChanged = configChanged || enabledFlip || lastCaffeine != caffeine || events.Count > 0;
                    if (stateChanged || DateTime.UtcNow - lastDriftCheckUtc >= TimeSpan.FromMinutes(2))
                    {
                        ReconcilePowerScheme(localRoot, cfg, caffeine, logger);
                        lastDriftCheckUtc = DateTime.UtcNow;
                        if (lastCaffeine != caffeine)
                            logger.Info($"caffeine changed: {lastCaffeine} -> {caffeine}");
                        lastCaffeine = caffeine;
                    }
                    lastEnabled = true;

                    if (configChanged || DateTime.UtcNow - lastWakeSweepUtc >= TimeSpan.FromMinutes(5))
                    {
                        ReconcileWakePolicy(localRoot, cfg, logger);
                        lastWakeSweepUtc = DateTime.UtcNow;
                    }

                    if (configChanged)
                    {
                        logger.Info($"config hot-reloaded hash={cachedConfigHash[..Math.Min(12, cachedConfigHash.Length)]}");
                        WriteHeartbeat(statusFile, repoRoot, creationFt, caffeine, enabled: true, configHash: cachedConfigHash);
                        lastHeartbeatUtc = DateTime.UtcNow;
                    }
                    else if (stateChanged || DateTime.UtcNow - lastHeartbeatUtc >= heartbeatInterval)
                    {
                        WriteHeartbeat(statusFile, repoRoot, creationFt, caffeine, enabled: true, configHash: cachedConfigHash);
                        lastHeartbeatUtc = DateTime.UtcNow;
                    }
                    lastConfigHash = cachedConfigHash;
                }
                catch (Exception ex)
                {
                    // Exception-safe resident loop: never die on transient scheme/IO errors.
                    logger.Error($"tick error kind={ex.GetType().Name} msg={ex.Message}");
                }

                Thread.Sleep(cfg.IntervalSeconds * 1000);
            }
        }
        finally
        {
            if (lastCaffeine == true && PowerNativeInterop.TryGetActiveScheme(out Guid activeScheme))
            {
                try
                {
                    EnsureSetting(activeScheme, PowerNativeInterop.SubButtons, PowerNativeInterop.LidAction, 1u, 1u);
                    logger.Info("restored LIDACTION=Sleep on exit");
                }
                catch (Exception ex)
                {
                    logger.Warn($"failed to restore LIDACTION on exit: {ex.Message}");
                }
            }
            PowerNativeInterop.ReleaseSystemRequired();
            PowerNativeInterop.StopNotifications();
            logger.Info("stopped cleanly");
        }
        return 0;
    }

    internal sealed record PolicyConfig(
        int IntervalSeconds,
        string CoffeeDir,
        uint AcStandbySec,
        uint DcStandbySec,
        uint AcHibernateSec,
        uint DcHibernateSec,
        uint AcVideoSec,
        uint DcVideoSec,
        bool DisableWakeDevices,
        bool DisableWakeTimers,
        string[] WakeWhitelist);

    internal static PolicyConfig LoadConfig(string path)
    {
        var doc = PowerPolicyInfra.ParseLiteralToml(path);
        int interval = Math.Clamp(doc.GetInt("general.interval_seconds", 1), 1, 60);
        string coffeeRaw = doc.GetString("caffeine.coffee_dir", @"%LOCALAPPDATA%\coffee");
        string coffeeDir = Environment.ExpandEnvironmentVariables(coffeeRaw);

        string[] keep = doc.GetStringArray("wake.keep", []);
        if (keep.Length == 0)
        {
            string keepRaw = doc.GetString("wake.keep", "");
            if (!string.IsNullOrWhiteSpace(keepRaw))
                keep = keepRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        if (keep.Length == 0) keep = DefaultWakeWhitelist;

        return new PolicyConfig(
            IntervalSeconds: interval,
            CoffeeDir: coffeeDir,
            AcStandbySec: (uint)Math.Max(0, doc.GetInt("power.ac_standby_seconds", 0)),
            DcStandbySec: (uint)Math.Max(0, doc.GetInt("power.dc_standby_seconds", 1800)),
            AcHibernateSec: (uint)Math.Max(0, doc.GetInt("power.ac_hibernate_seconds", 0)),
            DcHibernateSec: (uint)Math.Max(0, doc.GetInt("power.dc_hibernate_seconds", 3600)),
            AcVideoSec: (uint)Math.Max(0, doc.GetInt("power.ac_video_idle_seconds", 600)),
            DcVideoSec: (uint)Math.Max(0, doc.GetInt("power.dc_video_idle_seconds", 600)),
            DisableWakeDevices: doc.GetBool("wake.disable_devices", true),
            DisableWakeTimers: doc.GetBool("wake.disable_timers", true),
            WakeWhitelist: keep);
    }

    private static bool IsCaffeineActive(string coffeeDir)
    {
        if (string.IsNullOrWhiteSpace(coffeeDir) || !Directory.Exists(coffeeDir))
            return false;
        if (File.Exists(Path.Combine(coffeeDir, "stop.flag")))
            return false;

        string stateFile = Path.Combine(coffeeDir, "state.json");
        if (!File.Exists(stateFile))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(PowerPolicyInfra.ReadTextBounded(stateFile, 16384));
            var root = doc.RootElement;
            if (!root.TryGetProperty("pid", out var pidEl) || !pidEl.TryGetInt32(out int pid) || pid <= 0)
                return false;

            if (root.TryGetProperty("expiresAt", out var expEl) && expEl.ValueKind == JsonValueKind.Number)
            {
                long expMs = expEl.GetInt64();
                if (expMs > 0 && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= expMs)
                    return false;
            }

            if (root.TryGetProperty("startTicks", out var ticksEl) && ticksEl.TryGetInt64(out long expectedFt) && expectedFt > 0)
                return PowerPolicyInfra.MatchesRunningProcess(pid, expectedFt);

            var (status, _) = PowerPolicyInfra.TryGetCreationFileTime(pid);
            return status == PowerPolicyInfra.QueryResult.Alive;
        }
        catch
        {
            return false;
        }
    }

    private static void ReconcilePowerScheme(string localRoot, PolicyConfig cfg, bool caffeine, PowerPolicyInfra.RollingLog logger)
    {
        if (!PowerNativeInterop.TryGetActiveScheme(out Guid scheme))
            return;

        EnsureSchemeBackup(localRoot, scheme);

        uint desiredLid = caffeine ? 0u : 1u; // 0 = Do Nothing, 1 = Sleep
        EnsureSetting(scheme, PowerNativeInterop.SubButtons, PowerNativeInterop.LidAction, desiredLid, desiredLid);
        EnsureSetting(scheme, PowerNativeInterop.SubSleep, PowerNativeInterop.StandbyIdle, cfg.AcStandbySec, cfg.DcStandbySec);
        EnsureSetting(scheme, PowerNativeInterop.SubSleep, PowerNativeInterop.HibernateIdle, cfg.AcHibernateSec, cfg.DcHibernateSec);
        EnsureSetting(scheme, PowerNativeInterop.SubVideo, PowerNativeInterop.VideoIdle, cfg.AcVideoSec, cfg.DcVideoSec);
        if (cfg.DisableWakeTimers)
            EnsureSetting(scheme, PowerNativeInterop.SubSleep, PowerNativeInterop.RtcWake, 0u, 0u);
    }

    private static void EnsureSetting(Guid scheme, Guid sub, Guid setting, uint ac, uint dc)
    {
        if (PowerNativeInterop.TryReadSetting(scheme, sub, setting, out uint curAc, out uint curDc)
            && curAc == ac && curDc == dc)
            return;
        PowerNativeInterop.WriteSetting(scheme, sub, setting, ac, dc);
    }

    private static void EnsureSchemeBackup(string localRoot, Guid scheme)
    {
        string backupPath = Path.Combine(localRoot, $"power-policy-backup-{scheme:D}.json");
        if (File.Exists(backupPath)) return;

        var data = new Dictionary<string, uint[]>();
        void Capture(string name, Guid sub, Guid set)
        {
            if (PowerNativeInterop.TryReadSetting(scheme, sub, set, out uint ac, out uint dc))
                data[name] = [ac, dc];
        }
        Capture("LIDACTION", PowerNativeInterop.SubButtons, PowerNativeInterop.LidAction);
        Capture("STANDBYIDLE", PowerNativeInterop.SubSleep, PowerNativeInterop.StandbyIdle);
        Capture("HIBERNATEIDLE", PowerNativeInterop.SubSleep, PowerNativeInterop.HibernateIdle);
        Capture("VIDEOIDLE", PowerNativeInterop.SubVideo, PowerNativeInterop.VideoIdle);
        Capture("RTCWAKE", PowerNativeInterop.SubSleep, PowerNativeInterop.RtcWake);

        PowerPolicyInfra.WriteTextAtomic(backupPath, JsonSerializer.Serialize(new { version = 2, scheme = scheme.ToString("D"), values = data }));
    }

    private static void RestoreBackups(string localRoot, PowerPolicyInfra.RollingLog logger)
    {
        if (!Directory.Exists(localRoot)) return;
        foreach (string file in Directory.EnumerateFiles(localRoot, "power-policy-backup-*.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(PowerPolicyInfra.ReadTextBounded(file, 32768));
                if (!Guid.TryParse(doc.RootElement.GetProperty("scheme").GetString(), out Guid scheme)) continue;
                var values = doc.RootElement.GetProperty("values");

                void RestoreOne(string name, Guid sub, Guid set)
                {
                    if (values.TryGetProperty(name, out var arr) && arr.GetArrayLength() == 2)
                        PowerNativeInterop.WriteSetting(scheme, sub, set, arr[0].GetUInt32(), arr[1].GetUInt32());
                }
                RestoreOne("LIDACTION", PowerNativeInterop.SubButtons, PowerNativeInterop.LidAction);
                RestoreOne("STANDBYIDLE", PowerNativeInterop.SubSleep, PowerNativeInterop.StandbyIdle);
                RestoreOne("HIBERNATEIDLE", PowerNativeInterop.SubSleep, PowerNativeInterop.HibernateIdle);
                RestoreOne("VIDEOIDLE", PowerNativeInterop.SubVideo, PowerNativeInterop.VideoIdle);
                RestoreOne("RTCWAKE", PowerNativeInterop.SubSleep, PowerNativeInterop.RtcWake);

                File.Delete(file);
                logger.Info($"restored scheme backup {scheme:D}");
            }
            catch (Exception ex)
            {
                logger.Warn($"restore backup failed {Path.GetFileName(file)}: {ex.Message}");
            }
        }
    }

    private static void ReconcileWakePolicy(string localRoot, PolicyConfig cfg, PowerPolicyInfra.RollingLog logger)
    {
        if (!cfg.DisableWakeDevices) return;
        string armedOut = RunPowerCfg("/devicequery wake_armed");
        if (string.IsNullOrWhiteSpace(armedOut)) return;

        var candidates = armedOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l) && !l.Equals("NONE", StringComparison.OrdinalIgnoreCase) && l != "无")
            .Where(l => !cfg.WakeWhitelist.Any(w => l.Contains(w.Trim('*'), StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (candidates.Count == 0) return;

        string archivePath = Path.Combine(localRoot, "wake-disabled-devices.json");
        var recorded = RecordWakeDisabledJournal(archivePath, candidates);
        _ = recorded;

        foreach (string dev in candidates)
        {
            RunPowerCfg($"/devicedisablewake {PowerPolicyInfra.QuoteCommandLineArg(dev)}");
            logger.Info($"disabled wake device={dev}");
        }
    }

    public static List<string> RecordWakeDisabledJournal(string archivePath, IEnumerable<string> candidates)
    {
        var recorded = LoadStrictStringList(archivePath);
        bool dirty = false;
        foreach (string dev in candidates)
        {
            if (!recorded.Contains(dev, StringComparer.OrdinalIgnoreCase))
            {
                recorded.Add(dev);
                dirty = true;
            }
        }
        if (dirty)
            PowerPolicyInfra.WriteTextAtomic(archivePath, JsonSerializer.Serialize(recorded));
        return recorded;
    }

    public static void ReconcileWakeRestoreJournal(string archivePath, Func<string, bool> restoreDevice)
    {
        if (!File.Exists(archivePath)) return;
        var recorded = LoadStrictStringList(archivePath);
        var failed = new List<string>();
        foreach (string dev in recorded)
        {
            if (!restoreDevice(dev))
                failed.Add(dev);
        }
        if (failed.Count == 0) File.Delete(archivePath);
        else PowerPolicyInfra.WriteTextAtomic(archivePath, JsonSerializer.Serialize(failed));
    }

    private static List<string> LoadStrictStringList(string path)
    {
        if (!File.Exists(path)) return [];
        string text = PowerPolicyInfra.ReadTextBounded(path, 65536);
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("wake_journal_invalid");
        return doc.RootElement.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => x.GetString()!)
            .ToList();
    }

    private static void RestoreDisabledWakeDevices(string localRoot, PowerPolicyInfra.RollingLog logger)
    {
        string archivePath = Path.Combine(localRoot, "wake-disabled-devices.json");
        if (!File.Exists(archivePath)) return;
        ReconcileWakeRestoreJournal(archivePath, dev =>
        {
            int rc = RunPowerCfgExitCode($"/deviceenablewake {PowerPolicyInfra.QuoteCommandLineArg(dev)}");
            if (rc == 0) logger.Info($"restored wake device={dev}");
            return rc == 0;
        });
    }

    internal static string ComputeConfigFingerprint(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > PowerPolicyInfra.DefaultMaxBytes) return "";
            byte[] buf = new byte[fs.Length];
            int total = 0;
            while (total < buf.Length)
            {
                int n = fs.Read(buf, total, buf.Length - total);
                if (n == 0) break;
                total += n;
            }
            return Convert.ToHexString(SHA256.HashData(buf.AsSpan(0, total))).ToLowerInvariant();
        }
        catch
        {
            return "";
        }
    }

    private static void WriteHeartbeat(string statusFile, string repoRoot, long creationFt, bool caffeine, bool enabled, string configHash = "")
    {
        var snap = PowerNativeInterop.GetSnapshot();
        var payload = new
        {
            version = 2,
            pid = Environment.ProcessId,
            creationFileTimeUtc = creationFt,
            updatedUtc = DateTimeOffset.UtcNow.ToString("O"),
            repoRoot = PowerPolicyInfra.CanonicalizePath(repoRoot),
            enabled,
            caffeine,
            held = snap.Held,
            lid = snap.Lid,
            display = snap.DisplayState,
            configHash,
            host = "PowerPolicyHost.exe"
        };
        PowerPolicyInfra.WriteTextAtomic(statusFile, JsonSerializer.Serialize(payload));
    }

    private static string RunPowerCfg(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "powercfg.exe"),
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            using var cts = new CancellationTokenSource(5000);
            try
            {
                string output = p.StandardOutput.ReadToEndAsync(cts.Token).GetAwaiter().GetResult();
                p.WaitForExitAsync(cts.Token).GetAwaiter().GetResult();
                return output;
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return "";
            }
        }
        catch { return ""; }
    }

    private static int RunPowerCfgExitCode(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "powercfg.exe"),
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return 1;
            if (!p.WaitForExit(5000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return 1;
            }
            return p.ExitCode;
        }
        catch { return 1; }
    }

    private static string ResolveConfigPath(string? configArg, string? repoArg)
    {
        if (!string.IsNullOrWhiteSpace(configArg) && File.Exists(configArg))
            return configArg;
        if (!string.IsNullOrWhiteSpace(repoArg))
        {
            string repoCfg = Path.Combine(repoArg, "tools", "power-policy", "config.toml");
            if (File.Exists(repoCfg)) return repoCfg;
        }
        string? repo = PowerPolicyInfra.FindRepositoryRoot();
        if (repo != null)
        {
            string discoveredCfg = Path.Combine(repo, "tools", "power-policy", "config.toml");
            if (File.Exists(discoveredCfg)) return discoveredCfg;
        }
        return Path.Combine(AppContext.BaseDirectory, "config.toml");
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
