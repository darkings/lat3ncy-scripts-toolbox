using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Config;

/// <summary>
/// Single source of truth for `.toolbox-controls.json` (feature flags, module switches, hotkeys).
/// Forward-compatible on unknown fields, uses FileShare.ReadWrite|Delete, and canonicalizes `&` whitespace.
/// </summary>
public static partial class ControlsStore
{
    public const string ControlsFileName = ".toolbox-controls.json";

    public static string GetControlsPath(string repoRoot) =>
        Path.Combine(RepoLocator.CanonicalizePath(repoRoot), ControlsFileName);

    public static bool IsModuleEnabled(string repoRoot, string moduleName, bool defaultWhenMissing = true)
    {
        string path = GetControlsPath(repoRoot);
        if (!File.Exists(path))
            return defaultWhenMissing;

        try
        {
            string json = AtomicFile.ReadTextBounded(path, 65536);
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return defaultWhenMissing;
            if (!root.TryGetProperty("version", out var ver) || ver.ValueKind != JsonValueKind.Number || ver.GetInt32() != 1)
                return defaultWhenMissing;

            string key = $"module_{moduleName}_enabled";
            if (root.TryGetProperty(key, out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return flag.GetBoolean();
            return defaultWhenMissing;
        }
        catch
        {
            return defaultWhenMissing;
        }
    }

    public static bool IsTrayIconVisible(string repoRoot)
    {
        string path = GetControlsPath(repoRoot);
        if (!File.Exists(path)) return true;
        try
        {
            string json = AtomicFile.ReadTextBounded(path, 65536);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("tray_visible", out var tv)
                && tv.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return tv.GetBoolean();
            if (doc.RootElement.TryGetProperty("tray_icon_visible", out var v)
                && v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return v.GetBoolean();
            return true;
        }
        catch
        {
            return true;
        }
    }

    public static (Dictionary<string, object> Values, string Revision) ReadSnapshot(string repoRoot)
    {
        string path = GetControlsPath(repoRoot);
        if (!File.Exists(path))
            return (new Dictionary<string, object>(StringComparer.Ordinal) { ["version"] = 1 }, ComputeRevision([]));

        byte[] raw = AtomicFile.ReadBytesBounded(path, 65536);
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(raw);
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            values[prop.Name] = prop.Value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number when prop.Value.TryGetInt32(out int i) => i,
                JsonValueKind.String => prop.Value.GetString() ?? "",
                _ => prop.Value.GetRawText()
            };
        }
        return (values, ComputeRevision(raw));
    }

    public static string SaveChanges(
        string repoRoot,
        IReadOnlyDictionary<string, object> updates,
        string expectedRevision)
    {
        string path = GetControlsPath(repoRoot);
        string lockPath = Path.Combine(RepoLocator.GetStateDirectory(repoRoot), "controls.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);

        using var lockStream = AcquireExclusiveLock(lockPath, TimeSpan.FromSeconds(3));
        byte[] currentRaw = File.Exists(path) ? AtomicFile.ReadBytesBounded(path, 65536) : [];
        string actualRev = ComputeRevision(currentRaw);
        if (!string.IsNullOrEmpty(expectedRevision) && !string.Equals(actualRev, expectedRevision, StringComparison.Ordinal))
            throw new InvalidOperationException("settings_changed_reload");

        var merged = currentRaw.Length > 0 ? ReadSnapshot(repoRoot).Values : new Dictionary<string, object>(StringComparer.Ordinal) { ["version"] = 1 };
        foreach (var (k, v) in updates)
        {
            if (k.StartsWith("binding_", StringComparison.Ordinal) && v is string binding)
                merged[k] = CanonicalizeBinding(binding);
            else
                merged[k] = v;
        }
        merged["version"] = 1;

        var options = new JsonSerializerOptions { WriteIndented = true };
        byte[] updatedBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(merged, options) + "\n");
        AtomicFile.WriteBytesAtomic(path, updatedBytes);
        return ComputeRevision(updatedBytes);
    }

    /// <summary>
    /// Normalizes AHK v2 hotkey binding strings, including whitespace around `&`
    /// so `~CapsLock&s` and `~CapsLock & s` cannot bypass conflict checks.
    /// </summary>
    public static string CanonicalizeBinding(string raw)
    {
        string trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new ArgumentException("invalid_binding");

        var capsMatch = CapsCombinationRegex().Match(trimmed);
        if (capsMatch.Success)
        {
            string key = capsMatch.Groups[1].Value;
            return $"~CapsLock & {NormalizeKeyToken(key)}";
        }

        var modMatch = ModifierBindingRegex().Match(trimmed);
        if (!modMatch.Success)
            throw new ArgumentException("invalid_binding");

        string prefix = modMatch.Groups[1].Value;
        string mods = modMatch.Groups[2].Value;
        string keyToken = NormalizeKeyToken(modMatch.Groups[3].Value);
        string orderedMods = string.Concat(new[] { '^', '!', '+', '#' }.Where(m => mods.Contains(m)));
        return $"{prefix}{orderedMods}{keyToken}";
    }

    private static string NormalizeKeyToken(string token) =>
        token.Equals("escape", StringComparison.OrdinalIgnoreCase) ? "Esc" : token;

    private static string ComputeRevision(byte[] raw) =>
        Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();

    private static FileStream AcquireExclusiveLock(string lockPath, TimeSpan timeout)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (sw.Elapsed < timeout)
            {
                Thread.Sleep(25);
            }
        }
    }

    [GeneratedRegex(@"^~?CapsLock\s*&\s*([A-Za-z0-9`\-=\[\]\\;',./]|F(?:[1-9]|1[0-2])|Space|Tab|Enter|Esc|Escape|Backspace|Delete|Insert|Home|End|PgUp|PgDn|Up|Down|Left|Right)$", RegexOptions.IgnoreCase)]
    private static partial Regex CapsCombinationRegex();

    [GeneratedRegex(@"^([~$]*)([!^+#]+)([A-Za-z0-9`\-=\[\]\\;',./]|F(?:[1-9]|1[0-2])|Space|Tab|Enter|Esc|Escape|Backspace|Delete|Insert|Home|End|PgUp|PgDn|Up|Down|Left|Right)$", RegexOptions.IgnoreCase)]
    private static partial Regex ModifierBindingRegex();
}
