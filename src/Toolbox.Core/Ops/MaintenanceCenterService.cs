using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Ops;

/// <summary>
/// In-process mirror of `tools/maintenance_center.py` for the WinUI Settings window.
/// Reads `.toolbox-state/maintenance-progress.json` with strict bounds/allowlists and writes
/// `.toolbox-state/maintenance-cancel.flag` only during safe pre-mutation stages (`build`/`verify`).
/// </summary>
public static class MaintenanceCenterService
{
    private const int MaxStateBytes = 16384;

    private static readonly HashSet<string> Stages = new(StringComparer.Ordinal)
        { "idle", "build", "verify", "deploy", "restore" };

    private static readonly HashSet<string> Results = new(StringComparer.Ordinal)
        { "idle", "running", "succeeded", "failed", "cancelled" };

    private static readonly HashSet<string> CancellableStages = new(StringComparer.Ordinal)
        { "build", "verify" };

    private static readonly HashSet<string> Failures = new(StringComparer.Ordinal)
        { "cancelled", "build_failed", "verify_failed", "deploy_failed", "restore_failed", "verification_failed", "stage_not_cancellable" };

    public sealed record MaintenanceState(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("stage")] string Stage,
        [property: JsonPropertyName("result")] string Result,
        [property: JsonPropertyName("updated_utc")] string UpdatedUtc,
        [property: JsonPropertyName("record")] string Record,
        [property: JsonPropertyName("failure")] string Failure,
        [property: JsonPropertyName("cancellable")] bool Cancellable);

    public static MaintenanceState GetState(string repoRoot)
    {
        string path = Path.Combine(RepoLocator.GetStateDirectory(repoRoot), "maintenance-progress.json");
        if (!File.Exists(path))
            return new MaintenanceState(1, "idle", "idle", "", "", "", false);

        byte[] raw = ReadBounded(path, MaxStateBytes);
        if (raw.Length == 0)
            return new MaintenanceState(1, "idle", "idle", "", "", "", false);

        bool hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
        string text;
        try
        {
            text = Encoding.UTF8.GetString(raw, hasBom ? 3 : 0, raw.Length - (hasBom ? 3 : 0));
        }
        catch
        {
            throw new InvalidOperationException("invalid_state");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch
        {
            throw new InvalidOperationException("invalid_state");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("invalid_state");

            // Normalize early PascalCase keys (e.g. UpdatedUtc -> updated_utc).
            var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                string key = prop.Name.ToLowerInvariant();
                if (key == "updatedutc") key = "updated_utc";
                map[key] = prop.Value;
            }

            if (!map.TryGetValue("version", out var verEl) || verEl.ValueKind != JsonValueKind.Number || !verEl.TryGetInt32(out int ver) || ver != 1)
                throw new InvalidOperationException("invalid_state");

            string? stage = map.TryGetValue("stage", out var stEl) && stEl.ValueKind == JsonValueKind.String ? stEl.GetString() : null;
            string? result = map.TryGetValue("result", out var rsEl) && rsEl.ValueKind == JsonValueKind.String ? rsEl.GetString() : null;
            if (stage == null || result == null || !Stages.Contains(stage) || !Results.Contains(result))
                throw new InvalidOperationException("invalid_state");

            string record = ReadBoundedString(map, "record", 128);
            string failure = ReadBoundedString(map, "failure", 128);
            string updated = ReadBoundedString(map, "updated_utc", 128);

            if (!string.IsNullOrEmpty(failure) && !Failures.Contains(failure))
                failure = "";

            bool cancellable = result == "running" && CancellableStages.Contains(stage);
            return new MaintenanceState(1, stage, result, updated, record, failure, cancellable);
        }
    }

    public static string GetSnapshotJson(string repoRoot)
    {
        var state = GetState(repoRoot);
        return JsonSerializer.Serialize(new { status = "ok", state });
    }

    public static string RequestCancelJson(string repoRoot)
    {
        var state = GetState(repoRoot);
        if (!state.Cancellable)
            throw new InvalidOperationException("stage_not_cancellable");

        string path = Path.Combine(RepoLocator.GetStateDirectory(repoRoot), "maintenance-cancel.flag");
        string payload = JsonSerializer.Serialize(new
        {
            version = 1,
            requested_utc = DateTimeOffset.UtcNow.ToString("O")
        });
        AtomicFile.WriteTextAtomic(path, payload);
        return JsonSerializer.Serialize(new { status = "ok", cancelled_stage = state.Stage });
    }

    private static string ReadBoundedString(Dictionary<string, JsonElement> map, string key, int maxLen)
    {
        if (!map.TryGetValue(key, out var el))
            return "";
        if (el.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("invalid_state");
        string val = el.GetString() ?? "";
        if (val.Length > maxLen)
            throw new InvalidOperationException("invalid_state");
        return val;
    }

    private static byte[] ReadBounded(string path, int limit)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > limit)
            throw new InvalidOperationException("invalid_state");
        byte[] buf = new byte[fs.Length];
        int offset = 0;
        while (offset < buf.Length)
        {
            int n = fs.Read(buf, offset, buf.Length - offset);
            if (n == 0) break;
            offset += n;
        }
        return offset == buf.Length ? buf : buf[..offset];
    }
}
