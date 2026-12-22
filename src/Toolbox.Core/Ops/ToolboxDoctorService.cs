using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Rgb;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Ops;

public sealed record DoctorCheck(string Id, string Category, string Status, string Summary, string Detail);

public sealed record DoctorReport(
    int Version,
    string CollectedUtc,
    string RepoRoot,
    string Commit,
    int OkCount,
    int WarnCount,
    int FailCount,
    DoctorCheck[] Checks);

/// <summary>
/// Unified privacy-safe health diagnostics shared by `toolbox-cli doctor`,
/// Named Pipe RPC (`doctor`), and WinUI `DiagnosticSettingsForm`.
/// Never exports secret values, TOML contents, or private user text.
/// </summary>
public static class ToolboxDoctorService
{
    private const string PowerPolicyCertSubject = "CN=Lat3ncyToolbox Local PowerPolicy Maintainer";

    private static readonly string[] RequiredBinaries =
    [
        @"out\toolbox-cli.exe",
        @"out\toolbox-bg.exe",
        @"out\CursorSizeHost.exe",
        @"out\power-policy\PowerPolicyHost.exe",
        @"tools\ime-hud-winui\out\ImeHudWinUi.exe",
    ];

    private static readonly string[] ConfigFiles =
    [
        @"tools\translate\config.toml",
        @"tools\tts\config.toml",
        @"tools\raycast-scripts\ocr\config.toml",
        @"tools\power-policy\config.toml",
        @"tools\theme-scheduler\config.toml",
        @"tools\rgb\config.toml",
        @"tools\rdp\profiles.toml",
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static DoctorReport Run(
        string repoRoot,
        bool probeRpc = true,
        string? programFilesOverride = null,
        string? vaultPathOverride = null)
    {
        string root = RepoLocator.CanonicalizePath(repoRoot);
        var checks = new List<DoctorCheck>
        {
            CheckBinaries(root),
            CheckWinUiStamp(root),
            CheckResidents(root, checkHostTasks: string.IsNullOrWhiteSpace(programFilesOverride)),
            CheckRpc(root, probeRpc),
            CheckPowerPolicySync(root, programFilesOverride),
            CheckPythonRuntimes(root),
            CheckConfigs(root),
            CheckCredentials(vaultPathOverride)
        };

        int okCount = checks.Count(c => c.Status == "ok");
        int warnCount = checks.Count(c => c.Status == "warn");
        int failCount = checks.Count(c => c.Status == "fail");
        string commit = StatusBridgeService.ReadGitCommit(root);

        return new DoctorReport(
            Version: 1,
            CollectedUtc: DateTimeOffset.UtcNow.ToString("O"),
            RepoRoot: root,
            Commit: commit,
            OkCount: okCount,
            WarnCount: warnCount,
            FailCount: failCount,
            Checks: [.. checks]);
    }

    public static string ToJson(DoctorReport report) =>
        JsonSerializer.Serialize(report, JsonOptions);

    public static string FormatText(DoctorReport report)
    {
        var sb = new StringBuilder();
        string commitLabel = report.Commit.Length >= 8 ? report.Commit[..8] : "unknown";
        sb.AppendLine($"Lat3ncyToolbox Doctor (commit: {commitLabel})");
        foreach (var check in report.Checks)
        {
            string tag = check.Status.ToUpperInvariant() switch
            {
                "OK" => "OK  ",
                "WARN" => "WARN",
                "FAIL" => "FAIL",
                _ => "INFO"
            };
            sb.Append($"[{tag}] {check.Category}/{check.Id}: {check.Summary}");
            if (!string.IsNullOrEmpty(check.Detail))
                sb.Append($" ({check.Detail})");
            sb.AppendLine();
        }
        sb.AppendLine($"Summary: {report.OkCount} ok, {report.WarnCount} warn, {report.FailCount} fail");
        return sb.ToString().TrimEnd();
    }

    private static DoctorCheck CheckBinaries(string root)
    {
        var missing = new List<string>();
        foreach (string rel in RequiredBinaries)
        {
            if (!File.Exists(Path.Combine(root, rel)))
                missing.Add(rel.Replace('\\', '/'));
        }
        if (missing.Count == 0)
            return new DoctorCheck("binaries", "build", "ok", $"All {RequiredBinaries.Length} native binaries present", "");
        return new DoctorCheck("binaries", "build", "fail", $"{missing.Count} missing binary(ies)", string.Join(", ", missing));
    }

    private static DoctorCheck CheckWinUiStamp(string root)
    {
        string outStampPath = Path.Combine(root, "tools", "ime-hud-winui", "out", ".source-stamp");
        string testStampPath = Path.Combine(root, "tools", "ime-hud-winui", "test-out", ".source-stamp");
        string outStamp = ReadStampFile(outStampPath);
        string testStamp = ReadStampFile(testStampPath);

        if (string.IsNullOrEmpty(outStamp))
            return new DoctorCheck("winui-stamp", "build", "warn", "No deployed WinUI source stamp", "run Deploy-Toolbox.ps1");

        string shortOut = outStamp.Length >= 12 ? outStamp[..12] : outStamp;
        if (!string.IsNullOrEmpty(testStamp) && !string.Equals(outStamp, testStamp, StringComparison.OrdinalIgnoreCase))
        {
            string shortTest = testStamp.Length >= 12 ? testStamp[..12] : testStamp;
            return new DoctorCheck("winui-stamp", "build", "warn", "WinUI test-out differs from deployed out", $"out={shortOut}, test-out={shortTest}");
        }

        return new DoctorCheck("winui-stamp", "build", "ok", "WinUI build stamp matches", shortOut);
    }

    private static DoctorCheck CheckResidents(string root, bool checkHostTasks = true)
    {
        var wd = new WatchdogService(root);
        bool ahk = wd.IsAhkRunning();
        bool lease = wd.IsDeployLeaseHeld();
        var pp = wd.CheckPowerPolicyHeartbeat();
        string hud = StatusBridgeService.CheckHudState(root, 0, limited: false);

        bool allOk = ahk && hud == "running" && pp.State == "running" && !lease;
        string summary = $"ahk={(ahk ? "running" : "stopped")}, hud={hud}, power={pp.State}";
        if (checkHostTasks
            && ControlsStore.IsModuleEnabled(root, "rgb", defaultWhenMissing: true)
            && QueryScheduledTaskExists(@"\RGB-Ambient"))
        {
            bool rgbRunning = RgbAmbientService.IsWriterMutexHeld();
            bool lightsOff = File.Exists(RgbAmbientService.GetLightsDisabledFlagPath());
            summary += $", rgb={(rgbRunning ? (lightsOff ? "paused-off" : "running") : "stopped")}";
            allOk = allOk && rgbRunning;
        }

        string status = allOk ? "ok" : "warn";
        string detail = lease ? "deploy_lease_held" : (pp.Pid.HasValue ? $"powerPid={pp.Pid.Value}" : pp.Detail);
        return new DoctorCheck("residents", "runtime", status, summary, detail);
    }

    private static DoctorCheck CheckRpc(string root, bool probeRpc)
    {
        if (!probeRpc)
            return new DoctorCheck("rpc", "runtime", "ok", "Inside RPC host", $"pid={Environment.ProcessId}");

        var (connected, resp) = ToolboxRpcClient.TryCall(root, "ping", timeoutMs: 250);
        if (connected && !string.IsNullOrWhiteSpace(resp))
        {
            try
            {
                using var doc = JsonDocument.Parse(resp);
                if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                {
                    int pid = doc.RootElement.TryGetProperty("pid", out var pidEl) && pidEl.TryGetInt32(out int p) ? p : 0;
                    return new DoctorCheck("rpc", "runtime", "ok", "Named Pipe RPC reachable", pid > 0 ? $"hudPid={pid}" : "");
                }
            }
            catch { }
        }
        return new DoctorCheck("rpc", "runtime", "warn", "Named Pipe RPC unreachable", "CLI falls back to direct execution");
    }

    private static DoctorCheck CheckPowerPolicySync(string root, string? programFilesOverride)
    {
        string powerOut = Path.Combine(root, "out", "power-policy");
        string stampFile = Path.Combine(powerOut, ".source-stamp");
        bool hasStamp = File.Exists(stampFile);
        string certDetail = HasValidPowerPolicyCert() ? "cert=valid" : "cert=missing";
        string updaterDetail = string.IsNullOrWhiteSpace(programFilesOverride) ? QueryUpdaterTaskStatus() : "";
        string suffix = string.IsNullOrEmpty(updaterDetail)
            ? $"stamp={(hasStamp ? "yes" : "no")}, {certDetail}"
            : $"stamp={(hasStamp ? "yes" : "no")}, {certDetail}, {updaterDetail}";

        string pfRoot = !string.IsNullOrWhiteSpace(programFilesOverride)
            ? programFilesOverride
            : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string stageDir = Path.Combine(pfRoot, "Lat3ncyToolbox", "PowerPolicy");
        string stageExe = Path.Combine(stageDir, "PowerPolicyHost.exe");

        if (!Directory.Exists(powerOut) || !File.Exists(Path.Combine(powerOut, "PowerPolicyHost.exe")))
            return new DoctorCheck("power-policy-sync", "security", "warn", "out/power-policy not published yet", suffix);

        if (!File.Exists(stageExe))
            return new DoctorCheck("power-policy-sync", "security", "warn", "PowerPolicyHost not staged in Program Files", suffix);

        var drifted = new List<string>();
        foreach (string srcFile in Directory.EnumerateFiles(powerOut))
        {
            string ext = Path.GetExtension(srcFile).ToLowerInvariant();
            if (ext is not (".exe" or ".dll" or ".json")) continue;
            string name = Path.GetFileName(srcFile);
            string dstFile = Path.Combine(stageDir, name);
            if (!File.Exists(dstFile) || !string.Equals(ComputeSha256Hex(srcFile), ComputeSha256Hex(dstFile), StringComparison.OrdinalIgnoreCase))
                drifted.Add(name);
        }

        if (drifted.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(programFilesOverride))
            {
                string ppXml = QueryTaskXml(@"\PowerPolicy");
                if (!string.IsNullOrEmpty(ppXml) && IsSystemPrincipalXml(ppXml))
                    return new DoctorCheck("power-policy-sync", "security", "warn", "PowerPolicy task principal is SYSTEM (Session 0)", "re-run Install-Toolbox.ps1 or Updater");
            }
            return new DoctorCheck("power-policy-sync", "security", "ok", "PowerPolicyHost synced with Program Files", suffix);
        }

        return new DoctorCheck(
            "power-policy-sync",
            "security",
            "warn",
            $"drift: {string.Join(", ", drifted)}",
            suffix);
    }

    public static (bool PackageInstalled, bool ModelsReady, string ModelDir) GetSherpaTtsStatus(string repoRoot)
    {
        string root = RepoLocator.CanonicalizePath(repoRoot);
        string ttsRel = Path.Combine("tools", "tts");
        string modelDir = Path.Combine(root, ttsRel, "models", "sherpa");
        bool pkgInstalled = false;
        try
        {
            string? ttsSite = StatusBridgeService.FindSitePackages(root, ttsRel, "tts");
            if (ttsSite != null && Directory.Exists(ttsSite))
                pkgInstalled = Directory.EnumerateDirectories(ttsSite, "sherpa_onnx-*.dist-info").Any();
        }
        catch
        {
            pkgInstalled = false;
        }

        bool hasModel = IsNonEmptyFile(Path.Combine(modelDir, "model.int8.onnx"))
            || IsNonEmptyFile(Path.Combine(modelDir, "model.onnx"));
        bool hasVoices = IsNonEmptyFile(Path.Combine(modelDir, "voices.bin"));
        bool hasTokens = IsNonEmptyFile(Path.Combine(modelDir, "tokens.txt"));
        return (pkgInstalled, hasModel && hasVoices && hasTokens, modelDir);
    }

    private static bool IsNonEmptyFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsSystemPrincipalXml(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return false;
        int start = xml.IndexOf("<UserId>", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return false;
        start += "<UserId>".Length;
        int end = xml.IndexOf("</UserId>", start, StringComparison.OrdinalIgnoreCase);
        if (end < 0) return false;
        string userId = xml[start..end].Trim();
        return userId.Equals("S-1-5-18", StringComparison.OrdinalIgnoreCase)
            || userId.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase)
            || userId.EndsWith(@"\SYSTEM", StringComparison.OrdinalIgnoreCase);
    }

    private static bool QueryScheduledTaskExists(string taskName)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                Arguments = $"/Query /TN \"{taskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(1500))
            {
                try { proc.Kill(); } catch { }
                return false;
            }
            _ = outTask.Result;
            _ = errTask.Result;
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string QueryTaskXml(string taskName)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                Arguments = $"/Query /TN \"{taskName}\" /XML",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return "";
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(1500))
            {
                try { proc.Kill(); } catch { }
                return "";
            }
            string xml = outTask.Result;
            _ = errTask.Result;
            return proc.ExitCode == 0 ? xml : "";
        }
        catch
        {
            return "";
        }
    }

    private static string QueryUpdaterTaskStatus()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                Arguments = "/Query /TN \"\\Lat3ncyToolbox-PowerPolicy-Updater\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return "updater=unknown";
            if (!proc.WaitForExit(1500))
            {
                try { proc.Kill(); } catch { }
                return "updater=unknown";
            }
            return proc.ExitCode == 0 ? "updater=registered" : "updater=not-registered";
        }
        catch
        {
            return "updater=unknown";
        }
    }

    private static DoctorCheck CheckPythonRuntimes(string root)
    {
        var issues = new List<string>();
        var notes = new List<string>();

        string pyVerPath = Path.Combine(root, ".python-version");
        if (File.Exists(pyVerPath))
        {
            string ver = ReadStampFile(pyVerPath);
            if (!ver.StartsWith("3.14", StringComparison.Ordinal))
                issues.Add($".python-version={ver}");
            else
                notes.Add($"pin={ver}");
        }
        else
        {
            issues.Add(".python-version missing");
        }

        string ocrRel = Path.Combine("tools", "raycast-scripts", "ocr");
        string ocrCfg = Path.Combine(root, ocrRel, ".venv314", "pyvenv.cfg");
        if (File.Exists(ocrCfg))
        {
            var (is314, baseExists) = InspectPyvenvCfg(ocrCfg);
            int mismatches = StatusBridgeService.CountLockMismatchesInVenv(root, ocrRel, "ocr");
            if (!is314) issues.Add("ocr!=3.14");
            if (!baseExists) issues.Add("ocr base python missing");
            if (mismatches > 0) issues.Add($"ocr mismatches={mismatches}");
            notes.Add(mismatches == 0 && is314 && baseExists ? "ocr=ready" : "ocr=attention");
        }
        else
        {
            issues.Add("ocr .venv314 missing");
        }

        string ttsRel = Path.Combine("tools", "tts");
        string? ttsSite = StatusBridgeService.FindSitePackages(root, ttsRel, "tts");
        if (ttsSite != null)
        {
            string? ttsVenvRoot = Directory.GetParent(ttsSite)?.Parent?.FullName;
            string ttsCfg = ttsVenvRoot != null ? Path.Combine(ttsVenvRoot, "pyvenv.cfg") : "";
            bool is314 = false;
            if (!string.IsNullOrEmpty(ttsCfg) && File.Exists(ttsCfg))
                is314 = InspectPyvenvCfg(ttsCfg).Is314;
            int mismatches = StatusBridgeService.CountLockMismatchesInVenv(root, ttsRel, "tts");
            var (sherpaPkg, sherpaModels, _) = GetSherpaTtsStatus(root);
            string sherpaState = sherpaPkg && sherpaModels ? "ready" : (sherpaPkg ? "pkg-only" : "optional");
            if (!is314) issues.Add("tts!=3.14");
            if (mismatches > 0) issues.Add($"tts mismatches={mismatches}");
            notes.Add($"tts={(mismatches == 0 && is314 ? "ready" : "attention")}, sherpa={sherpaState}");
        }
        else
        {
            issues.Add("tts runtime missing");
        }

        if (issues.Count == 0)
            return new DoctorCheck("python-runtimes", "python", "ok", "Python 3.14 runtimes ready", string.Join(", ", notes));
        return new DoctorCheck("python-runtimes", "python", "warn", string.Join("; ", issues), string.Join(", ", notes));
    }

    private static DoctorCheck CheckConfigs(string root)
    {
        int parsed = 0;
        int defaults = 0;
        var invalid = new List<string>();

        foreach (string rel in ConfigFiles)
        {
            string full = Path.Combine(root, rel);
            if (!File.Exists(full))
            {
                defaults++;
                continue;
            }
            try
            {
                bool literalBs = rel.Contains("power-policy", StringComparison.OrdinalIgnoreCase);
                string text = AtomicFile.ReadTextBounded(full);
                if (HasTomlSyntaxError(text, literalBs))
                {
                    invalid.Add(rel.Replace('\\', '/'));
                    continue;
                }
                _ = TomlDocumentStore.LoadFile(full, literalBackslashStrings: literalBs);
                parsed++;
            }
            catch
            {
                invalid.Add(rel.Replace('\\', '/'));
            }
        }

        if (invalid.Count == 0)
            return new DoctorCheck("configs", "config", "ok", $"{parsed} TOML valid, {defaults} default", "");
        return new DoctorCheck("configs", "config", "fail", $"{invalid.Count} invalid TOML file(s)", string.Join(", ", invalid));
    }

    private static bool HasTomlSyntaxError(string text, bool literalBackslashStrings)
    {
        if (text.StartsWith('\uFEFF')) text = text[1..];
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        int bracketDepth = 0;
        bool inTripleDouble = false;
        bool inTripleSingle = false;

        foreach (string rawLine in lines)
        {
            if (inTripleDouble || inTripleSingle)
            {
                string delim = inTripleDouble ? "\"\"\"" : "'''";
                if (rawLine.Contains(delim, StringComparison.Ordinal))
                {
                    inTripleDouble = false;
                    inTripleSingle = false;
                }
                continue;
            }

            string trimmed = rawLine.Trim();
            if (bracketDepth == 0 && (trimmed.Length == 0 || trimmed.StartsWith('#')))
                continue;

            if (bracketDepth == 0 && trimmed.StartsWith('['))
            {
                bool isArray = trimmed.StartsWith("[[", StringComparison.Ordinal);
                string closeToken = isArray ? "]]" : "]";
                int commentIdx = trimmed.IndexOf('#');
                string header = (commentIdx >= 0 ? trimmed[..commentIdx] : trimmed).Trim();
                if (!header.EndsWith(closeToken, StringComparison.Ordinal) || header.Length <= closeToken.Length * 2)
                    return true;
                continue;
            }

            string scan = trimmed;
            if (bracketDepth == 0)
            {
                int eq = trimmed.IndexOf('=');
                if (eq <= 0)
                    return true;
                scan = trimmed[(eq + 1)..].TrimStart();
                if (scan.StartsWith("\"\"\"", StringComparison.Ordinal))
                {
                    if (!scan[3..].Contains("\"\"\"", StringComparison.Ordinal))
                        inTripleDouble = true;
                    continue;
                }
                if (scan.StartsWith("'''", StringComparison.Ordinal))
                {
                    if (!scan[3..].Contains("'''", StringComparison.Ordinal))
                        inTripleSingle = true;
                    continue;
                }
            }

            bool inDouble = false;
            bool inSingle = false;
            for (int i = 0; i < scan.Length; i++)
            {
                char ch = scan[i];
                if (inDouble)
                {
                    if (!literalBackslashStrings && ch == '\\' && i + 1 < scan.Length)
                    {
                        i++;
                        continue;
                    }
                    if (ch == '"') inDouble = false;
                }
                else if (inSingle)
                {
                    if (ch == '\'') inSingle = false;
                }
                else
                {
                    if (ch == '#') break;
                    if (ch == '"') inDouble = true;
                    else if (ch == '\'') inSingle = true;
                    else if (ch == '[') bracketDepth++;
                    else if (ch == ']')
                    {
                        bracketDepth--;
                        if (bracketDepth < 0) return true;
                    }
                }
            }
            if (inDouble || inSingle)
                return true;
        }

        return bracketDepth != 0 || inTripleDouble || inTripleSingle;
    }

    private static DoctorCheck CheckCredentials(string? vaultPathOverride)
    {
        try
        {
            int count = CredentialStore.LoadAll(vaultPathOverride).Count;
            return new DoctorCheck("credentials", "security", "ok", $"{count} stored credential(s)", "DPAPI vault readable");
        }
        catch (Exception ex)
        {
            return new DoctorCheck("credentials", "security", "warn", "Vault unreadable", ex.GetType().Name);
        }
    }

    private static (bool Is314, bool BaseExists) InspectPyvenvCfg(string cfgPath)
    {
        string? home = null;
        bool is314 = false;
        try
        {
            foreach (string rawLine in File.ReadLines(cfgPath))
            {
                string line = rawLine.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim();
                if (key.Equals("home", StringComparison.OrdinalIgnoreCase))
                    home = val;
                else if (key.Equals("version_info", StringComparison.OrdinalIgnoreCase) || key.Equals("version", StringComparison.OrdinalIgnoreCase))
                {
                    if (val.StartsWith("3.14", StringComparison.Ordinal))
                        is314 = true;
                }
            }
        }
        catch
        {
            return (false, false);
        }
        bool baseExists = !string.IsNullOrEmpty(home) && File.Exists(Path.Combine(home, "python.exe"));
        return (is314, baseExists);
    }

    private static bool HasValidPowerPolicyCert()
    {
        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            DateTime now = DateTime.Now;
            foreach (var cert in store.Certificates)
            {
                if (string.Equals(cert.Subject, PowerPolicyCertSubject, StringComparison.OrdinalIgnoreCase)
                    && cert.NotAfter > now)
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string ReadStampFile(string path)
    {
        try
        {
            return File.Exists(path) ? AtomicFile.ReadTextBounded(path, 256).Trim() : "";
        }
        catch
        {
            return "";
        }
    }

    private static string ComputeSha256Hex(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
