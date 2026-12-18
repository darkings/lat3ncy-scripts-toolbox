using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Ops;

/// <summary>
/// In-process mirror of `tools/toolbox_status.py` (fast status mode, 0 Python / 0 PowerShell / 0 git.exe).
/// Exports only fixed component states, commit SHA, and source stamp — never logs, paths, or credentials.
/// </summary>
public static partial class StatusBridgeService
{
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly (string Id, string Label)[] Components =
    [
        ("ahk", "快捷键主进程"),
        ("hud", "界面与主托盘"),
        ("caret", "光标定位"),
        ("powerPolicy", "电源管理"),
        ("rgb", "氛围灯进程"),
    ];

    private static readonly string[] PowerPolicyV1Files =
    [
        "PowerPolicy.ps1",
        "PowerPolicy.Core.ps1",
        "PowerNative.cs",
        "PowerPolicy.Identity.ps1",
        "Repair-TaskHost.ps1",
        "Run-PowerPolicy.vbs",
        "config.toml",
        @"..\ToolboxControls.ps1",
    ];

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex CommitHexRegex();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex StampHexRegex();

    [GeneratedRegex(@"^AutoHotkey(?:32|64|UX)?\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex AhkExeRegex();

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenMutexW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public static string GetStatusJson(string repoRoot, int ownerPid = 0, DateTimeOffset? nowUtc = null)
    {
        string root = RepoLocator.CanonicalizePath(repoRoot);
        DateTimeOffset now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        bool limited = ownerPid > 0;

        bool powerEnabled = ControlsStore.IsModuleEnabled(root, "power", defaultWhenMissing: true);
        bool rgbEnabled = ControlsStore.IsModuleEnabled(root, "rgb", defaultWhenMissing: true);

        var states = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ahk"] = CheckAhkState(root, limited),
            ["hud"] = CheckHudState(root, ownerPid, limited),
            ["caret"] = CheckCaretState(root, now, limited),
            ["powerPolicy"] = powerEnabled ? CheckPowerPolicyState(root, now, limited) : "disabled",
            ["rgb"] = rgbEnabled ? CheckRgbState(limited) : "disabled",
        };

        var rows = Components.Select(c => new
        {
            id = c.Id,
            label = c.Label,
            state = states[c.Id],
            evidence = c.Id == "rgb" ? "process-only" : "metadata"
        }).ToArray();

        string commit = ReadGitCommit(root);
        string stamp = ReadSourceStamp(root);

        return JsonSerializer.Serialize(new
        {
            version = 1,
            status = "ok",
            collected_utc = now.ToString("O"),
            commit = CommitHexRegex().IsMatch(commit) ? commit : "",
            source_stamp = StampHexRegex().IsMatch(stamp) ? stamp : "",
            components = rows
        }, CompactJson);
    }

    private static string CheckAhkState(string repoRoot, bool limited)
    {
        var wd = new WatchdogService(repoRoot);
        if (wd.IsAhkRunning())
            return "running";
        return limited ? "query-failed" : "not-running";
    }

    private static string CheckHudState(string repoRoot, int ownerPid, bool limited)
    {
        if (ownerPid > 0)
        {
            var (st, img, _) = ProcessIdentity.TryGetIdentity(ownerPid);
            if (st == ProcessIdentity.QueryResult.Alive && !string.IsNullOrEmpty(img))
            {
                string expected = Path.GetFullPath(Path.Combine(repoRoot, "tools", "ime-hud-winui", "out", "ImeHudWinUi.exe"));
                if (string.Equals(Path.GetFullPath(img), expected, StringComparison.OrdinalIgnoreCase))
                    return "running";
            }
        }
        return limited ? "query-failed" : "not-running";
    }

    private static string CheckCaretState(string repoRoot, DateTimeOffset now, bool limited)
    {
        string path = Path.Combine(RepoLocator.GetStateDirectory(repoRoot), "caret-status.json");
        try
        {
            if (File.Exists(path))
            {
                string text = AtomicFile.ReadTextBounded(path, 4096);
                using var doc = JsonDocument.Parse(text);
                var b = doc.RootElement;
                if (b.ValueKind == JsonValueKind.Object
                    && b.TryGetProperty("version", out var vEl) && vEl.ValueKind == JsonValueKind.Number && vEl.TryGetInt32(out int ver) && ver == 1
                    && b.TryGetProperty("updated_unix", out var uEl) && uEl.ValueKind == JsonValueKind.Number && uEl.TryGetInt64(out long updatedUnix)
                    && b.TryGetProperty("repo_hash", out var hEl) && hEl.ValueKind == JsonValueKind.String
                    && b.TryGetProperty("owner_pid", out var opEl) && opEl.ValueKind == JsonValueKind.Number && opEl.TryGetInt32(out int ownerPid) && ownerPid > 0
                    && b.TryGetProperty("pid", out var pEl) && pEl.ValueKind == JsonValueKind.Number && pEl.TryGetInt32(out int childPid) && childPid > 0
                    && b.TryGetProperty("owner_ticks", out var otEl) && otEl.ValueKind == JsonValueKind.String
                    && b.TryGetProperty("start_ticks", out var stEl) && stEl.ValueKind == JsonValueKind.String)
                {
                    double age = now.ToUnixTimeSeconds() - updatedUnix;
                    string expectedHash = RepoLocator.ComputeFnv1a32(repoRoot).ToString("x8", CultureInfo.InvariantCulture);
                    if (age is >= -5 and <= 20 && string.Equals(hEl.GetString(), expectedHash, StringComparison.OrdinalIgnoreCase))
                    {
                        var owner = ProcessIdentity.TryGetIdentity(ownerPid);
                        var child = ProcessIdentity.TryGetIdentity(childPid);
                        if (owner.Status == ProcessIdentity.QueryResult.Alive
                            && child.Status == ProcessIdentity.QueryResult.Alive
                            && owner.ImagePath != null && child.ImagePath != null
                            && AhkExeRegex().IsMatch(Path.GetFileName(owner.ImagePath))
                            && Path.GetFileName(child.ImagePath).ToLowerInvariant() is "powershell.exe" or "pwsh.exe"
                            && owner.CreationFileTimeUtc.ToString(CultureInfo.InvariantCulture) == otEl.GetString()
                            && child.CreationFileTimeUtc.ToString(CultureInfo.InvariantCulture) == stEl.GetString())
                        {
                            return "running";
                        }
                    }
                }
            }
        }
        catch
        {
            // Fall through to query-failed / not-running
        }
        return limited ? "query-failed" : "not-running";
    }

    private static string CheckPowerPolicyState(string repoRoot, DateTimeOffset now, bool limited)
    {
        string path = Path.Combine(RepoLocator.GetLocalAppDataRoot(), "power-policy-status.json");
        try
        {
            if (File.Exists(path))
            {
                string text = AtomicFile.ReadTextBounded(path, 65536);
                using var doc = JsonDocument.Parse(text);
                var beat = doc.RootElement;
                if (beat.ValueKind == JsonValueKind.Object)
                {
                    // v2 native PowerPolicyHost.exe heartbeat
                    if (beat.TryGetProperty("version", out var v2El) && v2El.ValueKind == JsonValueKind.Number && v2El.TryGetInt32(out int v2) && v2 == 2
                        && beat.TryGetProperty("host", out var hostEl) && hostEl.GetString() == "PowerPolicyHost.exe"
                        && beat.TryGetProperty("repoRoot", out var rrEl) && rrEl.ValueKind == JsonValueKind.String
                        && string.Equals(RepoLocator.CanonicalizePath(rrEl.GetString()!), repoRoot, StringComparison.OrdinalIgnoreCase)
                        && beat.TryGetProperty("updatedUtc", out var updEl) && updEl.ValueKind == JsonValueKind.String
                        && DateTimeOffset.TryParse(updEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var upd)
                        && beat.TryGetProperty("pid", out var pidEl) && pidEl.TryGetInt32(out int pid)
                        && beat.TryGetProperty("creationFileTimeUtc", out var ftEl) && ftEl.TryGetInt64(out long ft))
                    {
                        double age = (now - upd.ToUniversalTime()).TotalSeconds;
                        if (age is >= -5 and <= 60)
                        {
                            var id = ProcessIdentity.TryGetIdentity(pid);
                            if (id.Status == ProcessIdentity.QueryResult.Alive
                                && id.ImagePath != null
                                && Path.GetFileName(id.ImagePath).Equals("PowerPolicyHost.exe", StringComparison.OrdinalIgnoreCase)
                                && id.CreationFileTimeUtc == ft)
                            {
                                return "running";
                            }
                        }
                    }

                    // v1 PowerPolicy.ps1 heartbeat
                    if (beat.TryGetProperty("identityVersion", out var v1El) && v1El.ValueKind == JsonValueKind.Number && v1El.TryGetInt32(out int v1) && v1 == 1
                        && beat.TryGetProperty("repoRoot", out var rr1) && rr1.ValueKind == JsonValueKind.String
                        && string.Equals(RepoLocator.CanonicalizePath(rr1.GetString()!), repoRoot, StringComparison.OrdinalIgnoreCase)
                        && beat.TryGetProperty("scriptPath", out var sp1) && sp1.ValueKind == JsonValueKind.String
                        && string.Equals(Path.GetFullPath(sp1.GetString()!), Path.GetFullPath(Path.Combine(repoRoot, "tools", "power-policy", "PowerPolicy.ps1")), StringComparison.OrdinalIgnoreCase)
                        && beat.TryGetProperty("updatedUtc", out var upd1) && upd1.ValueKind == JsonValueKind.String
                        && DateTimeOffset.TryParse(upd1.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var updDto1)
                        && beat.TryGetProperty("pid", out var pid1El) && pid1El.TryGetInt32(out int pid1)
                        && beat.TryGetProperty("startTicks", out var ticks1El) && ticks1El.ValueKind == JsonValueKind.String
                        && beat.TryGetProperty("sourceFingerprint", out var fpEl) && fpEl.ValueKind == JsonValueKind.String)
                    {
                        double age = (now - updDto1.ToUniversalTime()).TotalSeconds;
                        if (age is >= -5 and <= 60)
                        {
                            var id = ProcessIdentity.TryGetIdentity(pid1);
                            if (id.Status == ProcessIdentity.QueryResult.Alive
                                && id.ImagePath != null
                                && Path.GetFileName(id.ImagePath).ToLowerInvariant() is "powershell.exe" or "pwsh.exe"
                                && id.CreationFileTimeUtc.ToString(CultureInfo.InvariantCulture) == ticks1El.GetString())
                            {
                                string? fp = ComputePowerV1Fingerprint(repoRoot);
                                if (fp != null)
                                    return string.Equals(fp, fpEl.GetString(), StringComparison.OrdinalIgnoreCase) ? "running" : "outdated";
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed heartbeat
        }
        return limited ? "query-failed" : "not-running";
    }

    private static string? ComputePowerV1Fingerprint(string repoRoot)
    {
        try
        {
            string powerDir = Path.Combine(repoRoot, "tools", "power-policy");
            var lines = new List<string>(PowerPolicyV1Files.Length);
            foreach (string name in PowerPolicyV1Files)
            {
                string p = Path.GetFullPath(Path.Combine(powerDir, name));
                string digest;
                if (File.Exists(p))
                {
                    byte[] bytes = AtomicFile.ReadBytesBounded(p, 2 * 1024 * 1024);
                    digest = Convert.ToHexString(SHA256.HashData(bytes));
                }
                else
                {
                    digest = "missing";
                }
                lines.Add($"{name}|{digest}");
            }
            byte[] joined = Encoding.UTF8.GetBytes(string.Join("\n", lines));
            return Convert.ToHexString(SHA256.HashData(joined)).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    private static string CheckRgbState(bool limited)
    {
        // Fast mutex probe matching tools/rgb/rgb_runtime.py WRITER_MUTEX (no WMI/Python spawn).
        IntPtr h = OpenMutexW(0x00100000 /* SYNCHRONIZE */, false, @"Global\Lat3ncyRgbHardwareWriter-v1");
        if (h != IntPtr.Zero)
        {
            CloseHandle(h);
            return "running";
        }
        return limited ? "query-failed" : "not-running";
    }

    private static string ReadSourceStamp(string repoRoot)
    {
        try
        {
            string path = Path.Combine(repoRoot, "tools", "ime-hud-winui", "out", ".source-stamp");
            if (!File.Exists(path)) return "";
            string text = AtomicFile.ReadTextBounded(path, 256).Trim();
            return text.Length > 128 ? text[..128] : text;
        }
        catch
        {
            return "";
        }
    }

    private static string ReadGitCommit(string repoRoot)
    {
        try
        {
            string gitDir = Path.Combine(repoRoot, ".git");
            if (File.Exists(gitDir))
            {
                string ptr = AtomicFile.ReadTextBounded(gitDir, 1024).Trim();
                if (ptr.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                    gitDir = Path.GetFullPath(Path.Combine(repoRoot, ptr[7..].Trim()));
            }
            string headPath = Path.Combine(gitDir, "HEAD");
            if (!File.Exists(headPath)) return "";
            string head = AtomicFile.ReadTextBounded(headPath, 512).Trim();
            if (CommitHexRegex().IsMatch(head)) return head;
            if (!head.StartsWith("ref:", StringComparison.OrdinalIgnoreCase)) return "";
            string refRel = head[4..].Trim();
            string refFile = Path.Combine(gitDir, refRel.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(refFile))
                return AtomicFile.ReadTextBounded(refFile, 128).Trim();
            string packed = Path.Combine(gitDir, "packed-refs");
            if (File.Exists(packed))
            {
                foreach (string line in AtomicFile.ReadTextBounded(packed, 256 * 1024).Split('\n'))
                {
                    string t = line.Trim();
                    if (t.Length > 41 && t[40] == ' ' && string.Equals(t[41..].Trim(), refRel, StringComparison.Ordinal))
                        return t[..40];
                }
            }
            return "";
        }
        catch
        {
            return "";
        }
    }
}
