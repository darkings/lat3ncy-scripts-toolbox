using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Ops;

/// <summary>
/// In-process mirror of `tools/toolbox_preferences.py` for the WinUI Settings window.
/// Manages repository-scoped non-secret preferences in `.toolbox-state/preferences.json`
/// with optimistic revision checks, section/full default reset, and zero Python subprocesses.
/// </summary>
public static partial class PreferencesBridgeService
{
    private const int MaxPrefBytes = 16384;
    private static readonly object WriteGate = new();

    private static readonly JsonSerializerOptions UnescapedJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Dictionary<string, Dictionary<string, object>> Defaults = new(StringComparer.Ordinal)
    {
        ["translate"] = new(StringComparer.Ordinal)
        {
            ["engine"] = "tencent",
            ["source_language"] = "auto",
            ["target_language"] = "auto",
            ["fallback_without_credentials"] = false,
            ["fallback_on_auth_error"] = false,
            ["long_text_enabled"] = false,
        },
        ["tts"] = new(StringComparer.Ordinal)
        {
            ["engine"] = "auto",
            ["zh_voice"] = "Microsoft Yaoyao",
            ["en_voice"] = "Microsoft Zira",
            ["rate"] = "+0%",
            ["pitch"] = "+0Hz",
            ["volume"] = "+0%",
        },
    };

    private static readonly Dictionary<string, string> TranslateAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["google"] = "google_gtx",
        ["gtx"] = "google_gtx",
        ["ali"] = "aliyun",
        ["alibaba"] = "aliyun",
        ["alimt"] = "aliyun",
        ["aliyun_mt"] = "aliyun",
        ["tmt"] = "tencent",
        ["qcloud"] = "tencent",
        ["tencentcloud"] = "tencent",
        ["tencent_mt"] = "tencent",
    };

    private static readonly Dictionary<(string Section, string Key), HashSet<string>> Enums = new()
    {
        [("translate", "engine")] = new(StringComparer.Ordinal) { "tencent", "aliyun", "google_gtx", "mymemory", "openai", "ollama" },
        [("translate", "source_language")] = new(StringComparer.Ordinal) { "auto", "zh", "en" },
        [("translate", "target_language")] = new(StringComparer.Ordinal) { "auto", "zh", "en" },
        [("tts", "engine")] = new(StringComparer.Ordinal) { "auto", "sherpa", "winrt", "edge" },
    };

    [GeneratedRegex(@"^[+-]\d{1,3}%$")]
    private static partial Regex PercentRegex();

    [GeneratedRegex(@"^[+-]\d{1,3}Hz$")]
    private static partial Regex HertzRegex();

    public static string GetSnapshotJson(string repoRoot, bool defaultsOnly = false)
    {
        var snap = BuildSnapshot(repoRoot, defaultsOnly ? new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal) : null);
        return SerializeOk(snap);
    }

    public static string ApplyRequestJson(string repoRoot, object request)
    {
        string json = JsonSerializer.Serialize(request);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("invalid_request");

        var root = doc.RootElement;
        bool hasChanges = false, hasRevision = false;
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name == "changes") hasChanges = true;
            else if (prop.Name == "revision") hasRevision = true;
            else if (prop.Name is not ("reset" or "base_revision" or "reset_section"))
                throw new InvalidOperationException("invalid_request");
        }
        if (!hasChanges || !hasRevision)
            throw new InvalidOperationException("invalid_request");

        string? expectedRev = root.GetProperty("revision").ValueKind == JsonValueKind.String
            ? root.GetProperty("revision").GetString()
            : null;
        if (expectedRev == null)
            throw new InvalidOperationException("invalid_request");

        bool reset = false;
        if (root.TryGetProperty("reset", out var resetEl))
        {
            if (resetEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidOperationException("invalid_request");
            reset = resetEl.GetBoolean();
        }

        string? expectedBaseRev = null;
        if (root.TryGetProperty("base_revision", out var baseEl) && baseEl.ValueKind != JsonValueKind.Null)
        {
            if (baseEl.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("invalid_request");
            expectedBaseRev = baseEl.GetString();
        }

        string? resetSection = null;
        if (root.TryGetProperty("reset_section", out var rsEl) && rsEl.ValueKind != JsonValueKind.Null)
        {
            if (rsEl.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("invalid_request");
            resetSection = rsEl.GetString();
        }

        if (reset && expectedBaseRev == null)
            throw new InvalidOperationException("invalid_request");
        if (resetSection != null && (!Defaults.ContainsKey(resetSection) || reset || expectedBaseRev == null))
            throw new InvalidOperationException("invalid_request");

        var changes = ValidateOverlay(ParseSectionMap(root.GetProperty("changes")));

        lock (WriteGate)
        {
            var (overlay, revision) = ReadOverlay(repoRoot);
            if (!string.Equals(revision, expectedRev, StringComparison.Ordinal))
                throw new InvalidOperationException("settings_changed_reload");

            if (resetSection != null)
            {
                var defSnap = BuildSnapshot(repoRoot, new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal));
                if (!string.Equals(defSnap.BaseRevision, expectedBaseRev, StringComparison.Ordinal))
                    throw new InvalidOperationException("settings_changed_reload");
                overlay.Remove(resetSection);
                changes = FilterNonDefaults(changes, defSnap.Values);
            }

            if (reset)
            {
                var defSnap = BuildSnapshot(repoRoot, new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal));
                if (!string.Equals(defSnap.BaseRevision, expectedBaseRev, StringComparison.Ordinal))
                    throw new InvalidOperationException("settings_changed_reload");
                overlay.Clear();
                changes = FilterNonDefaults(changes, defSnap.Values);
            }

            foreach (var (section, fields) in changes)
            {
                if (fields.Count == 0) continue;
                if (!overlay.TryGetValue(section, out var target))
                {
                    target = new Dictionary<string, object>(StringComparer.Ordinal);
                    overlay[section] = target;
                }
                foreach (var (k, v) in fields)
                    target[k] = v;
            }

            // Validate effective result before writing.
            BuildSnapshot(repoRoot, overlay);

            string path = GetPreferencePath(repoRoot);
            string payload = JsonSerializer.Serialize(new { version = 1, values = overlay }, UnescapedJson);
            AtomicFile.WriteTextAtomic(path, payload);
        }

        return GetSnapshotJson(repoRoot);
    }

    private sealed record SnapshotModel(
        string Revision,
        string BaseRevision,
        Dictionary<string, Dictionary<string, object>> Values,
        Dictionary<string, Dictionary<string, object>> Defaults);

    private static SnapshotModel BuildSnapshot(string repoRoot, Dictionary<string, Dictionary<string, object>>? proposed)
    {
        var baseVals = LoadBaseValues(repoRoot);
        var validatedDefaults = ValidateOverlay(CloneMap(baseVals));
        string baseline = ComputeBaseRevision(baseVals);
        var (overlay, revision) = ReadOverlay(repoRoot);
        var effectiveOverlay = proposed ?? overlay;
        var merged = CloneMap(baseVals);
        foreach (var (section, fields) in effectiveOverlay)
        {
            if (!merged.TryGetValue(section, out var target)) continue;
            foreach (var (k, v) in fields)
                target[k] = v;
        }
        return new SnapshotModel(revision, baseline, ValidateOverlay(merged), validatedDefaults);
    }

    private static string SerializeOk(SnapshotModel snap) =>
        JsonSerializer.Serialize(new
        {
            status = "ok",
            version = 1,
            revision = snap.Revision,
            base_revision = snap.BaseRevision,
            values = snap.Values,
            defaults = snap.Defaults
        }, UnescapedJson);

    private static Dictionary<string, Dictionary<string, object>> LoadBaseValues(string repoRoot)
    {
        string root = RepoLocator.CanonicalizePath(repoRoot);
        var result = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (var (section, defs) in Defaults)
        {
            var fields = new Dictionary<string, object>(defs, StringComparer.Ordinal);
            string cfgPath = Path.Combine(root, "tools", section, "config.toml");
            if (File.Exists(cfgPath))
            {
                try
                {
                    var doc = TomlDocumentStore.LoadFile(cfgPath);
                    foreach (string key in defs.Keys)
                    {
                        if (doc.Entries.TryGetValue(key, out var entry))
                            fields[key] = entry.Value;
                    }
                }
                catch
                {
                    throw new InvalidOperationException($"invalid_{section}_config");
                }
            }

            if (section == "translate")
            {
                string eng = fields["engine"] is string es ? es.Trim().ToLowerInvariant() : "";
                fields["engine"] = TranslateAliases.TryGetValue(eng, out string? mapped) ? mapped : eng;
                foreach (string langKey in new[] { "source_language", "target_language" })
                {
                    string lang = fields[langKey] is string ls ? ls.Trim().ToLowerInvariant() : "";
                    fields[langKey] = lang is "zh-cn" or "zh-hans" ? "zh" : lang;
                }
            }
            result[section] = fields;
        }
        return result;
    }

    private static (Dictionary<string, Dictionary<string, object>> Overlay, string Revision) ReadOverlay(string repoRoot)
    {
        string path = GetPreferencePath(repoRoot);
        if (!File.Exists(path))
            path = GetLegacyPreferencePath(repoRoot);

        byte[] raw;
        if (!File.Exists(path))
        {
            raw = [];
        }
        else
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > MaxPrefBytes)
                throw new InvalidOperationException("invalid_preferences");
            raw = new byte[fs.Length];
            int total = 0;
            while (total < raw.Length)
            {
                int n = fs.Read(raw, total, raw.Length - total);
                if (n == 0) break;
                total += n;
            }
            if (total != raw.Length) Array.Resize(ref raw, total);
        }

        string revision = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
        if (raw.Length == 0)
            return (new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal), revision);

        try
        {
            bool hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
            string text = Encoding.UTF8.GetString(raw, hasBom ? 3 : 0, raw.Length - (hasBom ? 3 : 0));
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("invalid_preferences");
            int count = 0;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                count++;
                if (p.Name is not ("version" or "values"))
                    throw new InvalidOperationException("invalid_preferences");
            }
            if (count != 2 || !doc.RootElement.TryGetProperty("version", out var vEl)
                || vEl.ValueKind != JsonValueKind.Number || !vEl.TryGetInt32(out int ver) || ver != 1)
                throw new InvalidOperationException("invalid_preferences");

            var parsed = ValidateOverlay(ParseSectionMap(doc.RootElement.GetProperty("values")));
            return (parsed, revision);
        }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException("invalid_preferences");
        }
        catch
        {
            throw new InvalidOperationException("invalid_preferences");
        }
    }

    private static Dictionary<string, Dictionary<string, object>> ParseSectionMap(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("invalid_section");
        var result = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (var secProp in el.EnumerateObject())
        {
            if (!Defaults.ContainsKey(secProp.Name))
                throw new InvalidOperationException("invalid_section");
            if (secProp.Value.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("invalid_field");
            var fields = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var fProp in secProp.Value.EnumerateObject())
            {
                if (!Defaults[secProp.Name].ContainsKey(fProp.Name))
                    throw new InvalidOperationException("invalid_field");
                fields[fProp.Name] = fProp.Value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String => fProp.Value.GetString() ?? "",
                    _ => new object()
                };
            }
            result[secProp.Name] = fields;
        }
        return result;
    }

    private static Dictionary<string, Dictionary<string, object>> ValidateOverlay(Dictionary<string, Dictionary<string, object>> values)
    {
        var result = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (var (section, fields) in values)
        {
            if (!Defaults.TryGetValue(section, out var secDefaults))
                throw new InvalidOperationException("invalid_section");
            var clean = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (key, value) in fields)
            {
                if (!secDefaults.TryGetValue(key, out var defVal))
                    throw new InvalidOperationException("invalid_field");
                bool valid;
                if (Enums.TryGetValue((section, key), out var allowed))
                {
                    valid = value is string s && allowed.Contains(s);
                }
                else if (defVal is bool)
                {
                    valid = value is bool;
                }
                else if (key is "zh_voice" or "en_voice")
                {
                    valid = value is string s && s.Length is > 0 and <= 128 && !s.Any(c => c < 32);
                }
                else
                {
                    string suffix = key == "pitch" ? "Hz" : "%";
                    var regex = key == "pitch" ? HertzRegex() : PercentRegex();
                    if (value is string s && regex.IsMatch(s)
                        && int.TryParse(s[..^suffix.Length], out int num))
                    {
                        int min = key == "rate" ? -90 : -100;
                        valid = num >= min && num <= 100;
                    }
                    else
                    {
                        valid = false;
                    }
                }
                if (!valid)
                    throw new InvalidOperationException($"invalid_{section}.{key}");
                clean[key] = value;
            }
            result[section] = clean;
        }
        return result;
    }

    private static Dictionary<string, Dictionary<string, object>> FilterNonDefaults(
        Dictionary<string, Dictionary<string, object>> changes,
        Dictionary<string, Dictionary<string, object>> defaultValues)
    {
        var filtered = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (var (section, fields) in changes)
        {
            var keep = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (k, v) in fields)
            {
                if (!Equals(v, defaultValues[section][k]))
                    keep[k] = v;
            }
            if (keep.Count > 0)
                filtered[section] = keep;
        }
        return filtered;
    }

    private static string ComputeBaseRevision(Dictionary<string, Dictionary<string, object>> values)
    {
        var sorted = new SortedDictionary<string, SortedDictionary<string, object>>(StringComparer.Ordinal);
        foreach (var (sec, fields) in values)
            sorted[sec] = new SortedDictionary<string, object>(fields, StringComparer.Ordinal);
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(sorted, UnescapedJson));
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static Dictionary<string, Dictionary<string, object>> CloneMap(Dictionary<string, Dictionary<string, object>> src)
    {
        var copy = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (var (k, v) in src)
            copy[k] = new Dictionary<string, object>(v, StringComparer.Ordinal);
        return copy;
    }

    private static string GetPreferencePath(string repoRoot) =>
        Path.Combine(RepoLocator.GetStateDirectory(repoRoot), "preferences.json");

    private static string GetLegacyPreferencePath(string repoRoot)
    {
        string hash = RepoLocator.ComputeRepoHashHex(repoRoot, 24);
        return Path.Combine(RepoLocator.GetLocalAppDataRoot(), "preferences", hash, "preferences.json");
    }
}
