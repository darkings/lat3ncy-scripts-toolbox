using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Lat3ncyToolbox.Core.Capture;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Ops;

/// <summary>
/// In-process mirror of `tools/toolbox_capture_activity.py` for the WinUI Settings window.
/// Reads bounded capture session/result receipts without exporting local file paths or content,
/// and runs `open` / `reveal` / `copy` actions natively with zero Python/PowerShell subprocesses.
/// </summary>
public static partial class CaptureActivityService
{
    private const int MaxSessionBytes = 16384;
    private const int MaxResultBytes = 8192;

    private static readonly HashSet<string> States = new(StringComparer.Ordinal)
        { "waiting", "processing", "completed", "partial", "failed", "timeout", "stopped", "processing_disabled" };

    private static readonly HashSet<string> Reasons = new(StringComparer.Ordinal)
        { "none", "launch_failed", "watcher_failed", "no_file", "file_not_ready", "module_disabled", "internal" };

    private static readonly HashSet<string> Outcomes = new(StringComparer.Ordinal)
        { "pending", "off", "success", "failed", "not_attempted" };

    private static readonly HashSet<string> ScreenshotExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg" };

    private static readonly HashSet<string> RecordExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".mkv" };

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex TokenRegex();

    public sealed record ActivityItem(
        [property: JsonPropertyName("mode")] string Mode,
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("reason")] string Reason,
        [property: JsonPropertyName("clipboard")] string Clipboard,
        [property: JsonPropertyName("extra_copy")] string ExtraCopy,
        [property: JsonPropertyName("updated_utc")] string UpdatedUtc,
        [property: JsonPropertyName("has_file")] bool HasFile);

    public static string GetRecordingState(string repoRoot, DateTimeOffset? nowUtc = null)
    {
        DateTimeOffset now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        try
        {
            string dir = RepoLocator.GetStateDirectory(repoRoot);
            using var sessionDoc = ReadObject(Path.Combine(dir, "capture-record.json"), MaxSessionBytes);
            if (sessionDoc == null) return "idle";
            var s = sessionDoc.RootElement;
            string? id = GetString(s, "id");
            if (GetInt(s, "version") != 1 || GetString(s, "mode") != "Record" || id == null || !TokenRegex().IsMatch(id))
                return "unknown";
            DateTimeOffset deadline = ParseUtcInstant(GetString(s, "deadlineUtc"));
            if (now >= deadline) return "idle";

            using var resultDoc = ReadObject(Path.Combine(dir, "capture-result-record.json"), MaxResultBytes);
            if (resultDoc != null)
            {
                var r = resultDoc.RootElement;
                string? state = GetString(r, "state");
                if (GetInt(r, "version") == 1 && GetString(r, "id") == id && GetString(r, "mode") == "Record"
                    && state != null && States.Contains(state) && state is not ("waiting" or "processing"))
                    return "idle";
            }
            return "active";
        }
        catch
        {
            return "unknown";
        }
    }

    public static string GetSnapshotJson(string repoRoot, DateTimeOffset? nowUtc = null)
    {
        DateTimeOffset now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        string dir = RepoLocator.GetStateDirectory(repoRoot);
        var items = new List<ActivityItem>(2);

        foreach (string mode in new[] { "Screenshot", "Record" })
        {
            string lower = mode.ToLowerInvariant();
            string state = "none", reason = "none", clipboard = "not_attempted", extraCopy = "not_attempted", updatedUtc = "";
            bool hasFile = false;

            try
            {
                using var sessionDoc = ReadObject(Path.Combine(dir, $"capture-{lower}.json"), MaxSessionBytes);
                using var resultDoc = ReadObject(Path.Combine(dir, $"capture-result-{lower}.json"), MaxResultBytes);

                if (sessionDoc != null)
                {
                    var s = sessionDoc.RootElement;
                    string? token = GetString(s, "id");
                    if (GetInt(s, "version") != 1 || GetString(s, "mode") != mode || token == null || !TokenRegex().IsMatch(token))
                        throw new InvalidOperationException("invalid_session");
                    DateTimeOffset deadline = ParseUtcInstant(GetString(s, "deadlineUtc"));

                    if (resultDoc == null || GetString(resultDoc.RootElement, "id") != token)
                    {
                        state = now < deadline ? "waiting" : "interrupted";
                        reason = "no_result";
                    }
                    else
                    {
                        var r = resultDoc.RootElement;
                        string? rState = GetString(r, "state");
                        string? rReason = GetString(r, "reason");
                        string? rClip = GetString(r, "clipboard");
                        string? rExtra = GetString(r, "extra_copy");
                        if (GetInt(r, "version") != 1 || GetString(r, "mode") != mode
                            || rState == null || !States.Contains(rState)
                            || rReason == null || !Reasons.Contains(rReason)
                            || rClip == null || !Outcomes.Contains(rClip)
                            || rExtra == null || !Outcomes.Contains(rExtra))
                            throw new InvalidOperationException("invalid_result");

                        DateTimeOffset updated = ParseUtcInstant(GetString(r, "updated_utc"));
                        if ((updated - now).TotalSeconds > 5)
                            throw new InvalidOperationException("future_result");

                        state = rState;
                        reason = rReason;
                        clipboard = rClip;
                        extraCopy = rExtra;
                        updatedUtc = updated.ToString("O");
                        hasFile = HasUsableFile(mode, r);

                        if (now >= deadline && state is "waiting" or "processing")
                        {
                            state = "interrupted";
                            reason = "no_result";
                        }
                    }
                }
            }
            catch
            {
                state = "unavailable";
                reason = "unavailable";
                clipboard = "not_attempted";
                extraCopy = "not_attempted";
                updatedUtc = "";
                hasFile = false;
            }

            items.Add(new ActivityItem(mode, state, reason, clipboard, extraCopy, updatedUtc, hasFile));
        }

        return JsonSerializer.Serialize(new { version = 1, status = "ok", items });
    }

    public static string? TryGetLatestScreenshotPath(string repoRoot)
    {
        try
        {
            string path = Path.Combine(RepoLocator.GetStateDirectory(repoRoot), "capture-result-screenshot.json");
            using var resultDoc = ReadObject(path, MaxResultBytes);
            if (resultDoc == null || GetInt(resultDoc.RootElement, "version") != 1 || GetString(resultDoc.RootElement, "mode") != "Screenshot")
                return null;
            string? state = GetString(resultDoc.RootElement, "state");
            if (state is not ("completed" or "partial"))
                return null;
            return FindUsablePath("Screenshot", resultDoc.RootElement, preferExtra: true);
        }
        catch { return null; }
    }

    public static string ApplyActionJson(string repoRoot, string mode, string action)
    {
        if (mode is not ("Screenshot" or "Record") || action is not ("open" or "reveal" or "copy"))
            throw new InvalidOperationException("invalid_request");

        string path = Path.Combine(RepoLocator.GetStateDirectory(repoRoot), $"capture-result-{mode.ToLowerInvariant()}.json");
        using var resultDoc = ReadObject(path, MaxResultBytes);
        if (resultDoc == null || GetInt(resultDoc.RootElement, "version") != 1 || GetString(resultDoc.RootElement, "mode") != mode)
            throw new InvalidOperationException("no_recent_result");

        string? state = GetString(resultDoc.RootElement, "state");
        if (state is not ("completed" or "partial"))
            throw new InvalidOperationException("result_not_delivered");

        string? target = FindUsablePath(mode, resultDoc.RootElement, preferExtra: action != "copy");
        if (target == null)
            throw new InvalidOperationException("recent_file_missing");

        bool ok = action switch
        {
            "open" => ShellExplorerService.OpenWithShell(target),
            "reveal" => ShellExplorerService.RevealInExplorer(target),
            "copy" => CaptureService.TryCopyFileDropToClipboard(target),
            _ => false
        };
        if (!ok)
            throw new InvalidOperationException("capture_action_failed");

        return JsonSerializer.Serialize(new { status = "ok", applied = action });
    }

    private static bool HasUsableFile(string mode, JsonElement result)
    {
        string? state = GetString(result, "state");
        return state is ("completed" or "partial") && FindUsablePath(mode, result, preferExtra: true) != null;
    }

    private static string? FindUsablePath(string mode, JsonElement result, bool preferExtra)
    {
        var allowed = mode == "Screenshot" ? ScreenshotExtensions : RecordExtensions;
        string[] keys = preferExtra ? ["extra_path", "file_path"] : ["file_path", "extra_path"];
        foreach (string key in keys)
        {
            string? val = GetString(result, key);
            if (string.IsNullOrEmpty(val) || val.Length > 1024 || val.Contains('\r') || val.Contains('\n'))
                continue;
            try
            {
                string ext = Path.GetExtension(val);
                if (allowed.Contains(ext) && File.Exists(val))
                    return val;
            }
            catch
            {
                // Ignore malformed paths
            }
        }
        return null;
    }

    private static JsonDocument? ReadObject(string path, int limit)
    {
        if (!File.Exists(path)) return null;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > limit)
            throw new InvalidOperationException("invalid_state");
        byte[] raw = new byte[fs.Length];
        int offset = 0;
        while (offset < raw.Length)
        {
            int n = fs.Read(raw, offset, raw.Length - offset);
            if (n == 0) break;
            offset += n;
        }
        bool hasBom = offset >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
        string text = Encoding.UTF8.GetString(raw, hasBom ? 3 : 0, offset - (hasBom ? 3 : 0));
        var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            doc.Dispose();
            throw new InvalidOperationException("invalid_state");
        }
        return doc;
    }

    private static DateTimeOffset ParseUtcInstant(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64)
            throw new InvalidOperationException("invalid_time");
        // Require an explicit timezone offset ('Z', '+HH:MM', or '-HH:MM').
        if (!value.EndsWith('Z') && !value.EndsWith('z') && !(value.Length >= 6 && (value[^6] is '+' or '-')))
            throw new InvalidOperationException("invalid_time");
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            throw new InvalidOperationException("invalid_time");
        return dto.ToUniversalTime();
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int? GetInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) ? v : null;
}
