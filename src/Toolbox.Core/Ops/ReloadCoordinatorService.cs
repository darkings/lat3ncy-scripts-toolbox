using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Ops;

/// <summary>
/// In-process mirror of `tools/toolbox_reload.py` for the WinUI Settings window.
/// Manages `.toolbox-state/reload-{pending,request,result}.json` and submits fixed reload
/// requests to the AHK resident without spawning Python.
/// </summary>
public static partial class ReloadCoordinatorService
{
    private const int MaxStateBytes = 8192;
    private const int MaxConfigBytes = 256 * 1024;
    private static readonly object WriteGate = new();

    private static readonly Dictionary<string, (string Label, string RelativeConfigPath)> Modules = new(StringComparer.Ordinal)
    {
        ["power"] = ("电源与唤醒", Path.Combine("tools", "power-policy", "config.toml")),
        ["theme"] = ("主题切换计划", Path.Combine("tools", "theme-scheduler", "config.toml")),
        ["rgb"] = ("氛围灯", Path.Combine("tools", "rgb", "config.toml")),
    };

    private static readonly HashSet<string> AllowedErrors = new(StringComparer.Ordinal)
        { "busy", "capture_busy", "disabled", "config_changed", "ownership", "operation_failed" };

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Regex();

    public static void MarkPending(string repoRoot, string module, IEnumerable<string> keys, string digest)
    {
        if (!Modules.ContainsKey(module)) return;
        if (module == "theme" && !keys.Any(k => k.StartsWith("schedule.", StringComparison.Ordinal))) return;
        if (!Sha256Regex().IsMatch(digest)) return;
        lock (WriteGate)
        {
            var data = ReadPending(repoRoot);
            data[module] = digest;
            WriteStateObject(repoRoot, "pending", data);
        }
    }

    public static string GetSnapshotJson(string repoRoot)
    {
        var snap = BuildSnapshot(repoRoot);
        return JsonSerializer.Serialize(new
        {
            status = "ok",
            version = 1,
            pending = snap.Pending,
            recording_state = snap.RecordingState,
            result = snap.Result
        });
    }

    public static string ApplyRequestJson(string repoRoot, object request)
    {
        string json = JsonSerializer.Serialize(request);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("invalid_reload_action");

        var root = doc.RootElement;
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name is not ("action" or "modules"))
                throw new InvalidOperationException("invalid_reload_action");
        }
        string? action = root.TryGetProperty("action", out var aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString() : null;
        if (action != "reload")
            throw new InvalidOperationException("invalid_reload_action");

        List<string>? requestedModules = null;
        if (root.TryGetProperty("modules", out var mEl))
        {
            if (mEl.ValueKind != JsonValueKind.Array || mEl.GetArrayLength() != 1)
                throw new InvalidOperationException("invalid_reload_action");
            var item = mEl[0];
            if (item.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("invalid_reload_action");
            string name = item.GetString() ?? "";
            if (!Modules.ContainsKey(name))
                throw new InvalidOperationException("invalid_reload_action");
            requestedModules = [name];
        }

        lock (WriteGate)
        {
            var current = BuildSnapshot(repoRoot);
            using var existingDoc = ReadStateObject(repoRoot, "request");
            using var resultDoc = ReadStateObject(repoRoot, "result");

            if (existingDoc != null)
            {
                var ex = existingDoc.RootElement;
                string? exId = GetString(ex, "id");
                double createdUnix = GetDouble(ex, "created_unix");
                double age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - createdUnix;

                bool running = false;
                bool completed = false;
                if (resultDoc != null)
                {
                    var res = resultDoc.RootElement;
                    string? resId = GetString(res, "id");
                    string? resStatus = GetString(res, "status");
                    if (!string.IsNullOrEmpty(resId) && resId == exId)
                    {
                        completed = resStatus == "completed";
                        if (resStatus == "running" && TryGetInt(res, "worker_pid", out int workerPid))
                        {
                            string? workerTicks = GetString(res, "worker_ticks");
                            var (st, ft) = ProcessIdentity.TryGetCreationFileTime(workerPid);
                            running = st == ProcessIdentity.QueryResult.Alive && ft.ToString() == workerTicks;
                        }
                    }
                }

                if ((age < 180 || running) && !completed)
                    throw new InvalidOperationException("reload_busy");
            }

            var modules = requestedModules ?? current.PendingIds;
            if (modules.Count == 0)
            {
                return JsonSerializer.Serialize(new
                {
                    status = "ok",
                    version = 1,
                    id = "",
                    pending = Array.Empty<object>()
                });
            }

            if (current.RecordingState != "idle")
                throw new InvalidOperationException(current.RecordingState == "active" ? "reload_capture_busy" : "reload_capture_unavailable");

            foreach (string mod in modules)
            {
                if (!ControlsStore.IsModuleEnabled(repoRoot, mod, defaultWhenMissing: true))
                    throw new InvalidOperationException("reload_disabled");
            }

            string token = Guid.NewGuid().ToString("N");
            long ownerTicks = ProcessIdentity.GetCurrentProcessCreationFileTime();
            if (ownerTicks <= 0)
                throw new InvalidOperationException("reload_owner_unavailable");

            var payload = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["version"] = 1,
                ["id"] = token,
                ["actions"] = string.Join(",", modules),
                ["owner_pid"] = Environment.ProcessId,
                ["owner_ticks"] = ownerTicks.ToString(),
                ["created_unix"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };
            foreach (string mod in modules)
                payload[$"{mod}_revision"] = ComputeModuleRevision(repoRoot, mod);

            WriteStateObject(repoRoot, "request", payload);
            return JsonSerializer.Serialize(new
            {
                status = "ok",
                version = 1,
                id = token,
                pending = current.Pending
            });
        }
    }

    private sealed record SnapshotModel(List<object> Pending, List<string> PendingIds, string RecordingState, Dictionary<string, object> Result);

    private static SnapshotModel BuildSnapshot(string repoRoot)
    {
        var resultDict = ReconcileAndReadResult(repoRoot);
        var pending = ReadPending(repoRoot);

        var pendingRows = new List<object>(pending.Count);
        var pendingIds = new List<string>(pending.Count);
        foreach (string mod in pending.Keys)
        {
            pendingIds.Add(mod);
            pendingRows.Add(new
            {
                id = mod,
                label = Modules[mod].Label,
                revision = ComputeModuleRevision(repoRoot, mod),
                enabled = ControlsStore.IsModuleEnabled(repoRoot, mod, defaultWhenMissing: true)
            });
        }

        string recState = CaptureActivityService.GetRecordingState(repoRoot);
        return new SnapshotModel(pendingRows, pendingIds, recState, resultDict);
    }

    private static Dictionary<string, object> ReconcileAndReadResult(string repoRoot)
    {
        using var reqDoc = ReadStateObject(repoRoot, "request");
        using var resDoc = ReadStateObject(repoRoot, "result");

        if (reqDoc != null && resDoc != null)
        {
            var req = reqDoc.RootElement;
            var res = resDoc.RootElement;
            string? reqId = GetString(req, "id");
            if (!string.IsNullOrEmpty(reqId) && reqId == GetString(res, "id") && GetString(res, "status") == "completed")
            {
                lock (WriteGate)
                {
                    var data = ReadPending(repoRoot);
                    string completedRaw = GetString(res, "completed") ?? "";
                    bool mutated = false;
                    foreach (string mod in completedRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (Modules.ContainsKey(mod) && data.ContainsKey(mod)
                            && ComputeModuleRevision(repoRoot, mod) == GetString(req, $"{mod}_revision"))
                        {
                            data.Remove(mod);
                            mutated = true;
                        }
                    }
                    if (mutated)
                        WriteStateObject(repoRoot, "pending", data);
                }
            }
        }

        var safeResult = new Dictionary<string, object>(StringComparer.Ordinal);
        var safeErrors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (resDoc != null)
        {
            var res = resDoc.RootElement;
            foreach (string key in new[] { "id", "status", "completed", "failed" })
            {
                string? val = GetString(res, key);
                if (val != null) safeResult[key] = val;
            }
            if (res.TryGetProperty("errors", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in errEl.EnumerateObject())
                {
                    if ((Modules.ContainsKey(prop.Name) || prop.Name == "busy")
                        && prop.Value.ValueKind == JsonValueKind.String
                        && prop.Value.GetString() is string ev && AllowedErrors.Contains(ev))
                    {
                        safeErrors[prop.Name] = ev;
                    }
                }
            }
        }
        safeResult["errors"] = safeErrors;
        return safeResult;
    }

    private static Dictionary<string, string> ReadPending(string repoRoot)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var doc = ReadStateObject(repoRoot, "pending");
        if (doc == null) return result;
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (!Modules.ContainsKey(prop.Name) || prop.Value.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("invalid_reload_state");
            string val = prop.Value.GetString() ?? "";
            if (!Sha256Regex().IsMatch(val))
                throw new InvalidOperationException("invalid_reload_state");
            result[prop.Name] = val;
        }
        return result;
    }

    private static string StatePath(string repoRoot, string name) =>
        Path.Combine(RepoLocator.GetStateDirectory(repoRoot), $"reload-{name}.json");

    private static JsonDocument? ReadStateObject(string repoRoot, string name)
    {
        string path = StatePath(repoRoot, name);
        if (!File.Exists(path)) return null;
        byte[] raw = AtomicFile.ReadBytesBounded(path, MaxStateBytes);
        bool hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
        string text = Encoding.UTF8.GetString(raw, hasBom ? 3 : 0, raw.Length - (hasBom ? 3 : 0));
        var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            doc.Dispose();
            throw new InvalidOperationException("invalid_reload_state");
        }
        return doc;
    }

    private static void WriteStateObject(string repoRoot, string name, object payload) =>
        AtomicFile.WriteTextAtomic(StatePath(repoRoot, name), JsonSerializer.Serialize(payload));

    private static string ComputeModuleRevision(string repoRoot, string module)
    {
        string path = Path.Combine(RepoLocator.CanonicalizePath(repoRoot), Modules[module].RelativeConfigPath);
        byte[] raw = File.Exists(path) ? AtomicFile.ReadBytesBounded(path, MaxConfigBytes) : [];
        return Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static double GetDouble(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v) ? v : 0.0;

    private static bool TryGetInt(JsonElement obj, string name, out int value)
    {
        if (obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value))
            return true;
        value = 0;
        return false;
    }
}
