using System.Security.Cryptography;
using System.Text.Json;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;
using Microsoft.Win32;

namespace Lat3ncyToolbox.Core.Ops;

/// <summary>
/// In-process mirror of `tools/toolbox_credentials.py` for the WinUI Settings window.
/// Reads environment/config/DPAPI status without ever returning or logging secret values.
/// Saves new credentials directly into the Windows DPAPI CurrentUser vault (`CredentialStore`)
/// and clears plaintext from `tools/translate/config.toml` (setting `prefer_config_credentials = true`),
/// eliminating plaintext secret writes to Git-tracked TOML.
/// </summary>
public static class CredentialsBridgeService
{
    private const int MaxConfigBytes = 256 * 1024;
    private static readonly object WriteGate = new();

    private sealed record FieldDef(string Id, string Label, string[] EnvNames);
    private sealed record ProviderDef(string Id, string Label, FieldDef[] Fields);

    private static readonly ProviderDef[] Providers =
    [
        new("tencent", "腾讯云",
        [
            new("secret_id", "Secret ID", ["TENCENTCLOUD_SECRET_ID", "TENCENT_SECRET_ID", "QCLOUD_SECRET_ID"]),
            new("secret_key", "Secret Key", ["TENCENTCLOUD_SECRET_KEY", "TENCENT_SECRET_KEY", "QCLOUD_SECRET_KEY"]),
        ]),
        new("aliyun", "阿里云",
        [
            new("access_key_id", "AccessKey ID", ["ALIBABA_CLOUD_ACCESS_KEY_ID", "ALIYUN_ACCESS_KEY_ID", "ALIBABA_ACCESS_KEY_ID"]),
            new("access_key_secret", "AccessKey Secret", ["ALIBABA_CLOUD_ACCESS_KEY_SECRET", "ALIYUN_ACCESS_KEY_SECRET", "ALIBABA_ACCESS_KEY_SECRET"]),
        ]),
        new("openai", "OpenAI / Ollama",
        [
            new("api_key", "API Key", ["OPENAI_API_KEY"]),
        ]),
    ];

    public static string GetSnapshotJson(string repoRoot, string? vaultPathOverride = null)
    {
        var snap = BuildSnapshot(repoRoot, ResolveVaultPath(vaultPathOverride));
        return JsonSerializer.Serialize(new
        {
            status = "ok",
            version = snap.Version,
            revision = snap.Revision,
            providers = snap.Providers
        });
    }

    public static string ApplyRequestJson(string repoRoot, object request, string? vaultPathOverride = null)
    {
        string json = JsonSerializer.Serialize(request);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("invalid_request");

        var root = doc.RootElement;
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name is not ("provider" or "changes" or "revision" or "clear"))
                throw new InvalidOperationException("invalid_request");
        }

        string? providerId = root.TryGetProperty("provider", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;
        string? revision = root.TryGetProperty("revision", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() : null;
        bool clear = false;
        if (root.TryGetProperty("clear", out var cEl))
        {
            if (cEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidOperationException("invalid_request");
            clear = cEl.GetBoolean();
        }

        var changes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("changes", out var chEl))
        {
            if (chEl.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("invalid_request");
            foreach (var prop in chEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException("invalid_credentials");
                changes[prop.Name] = prop.Value.GetString() ?? "";
            }
        }

        if (providerId == null || revision == null)
            throw new InvalidOperationException("invalid_request");

        var provider = Providers.FirstOrDefault(p => p.Id == providerId)
            ?? throw new InvalidOperationException("invalid_request");

        var allowed = provider.Fields.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        if (changes.Keys.Any(k => !allowed.Contains(k)) || (clear && changes.Count > 0))
            throw new InvalidOperationException("invalid_field");

        if (!clear)
        {
            if (changes.Count == 0)
                throw new InvalidOperationException("invalid_credentials");
            foreach (var (k, v) in changes)
            {
                string trimmed = v.Trim();
                if (trimmed.Length < 1 || trimmed.Length > 2048 || v.Any(ch => ch < 32))
                    throw new InvalidOperationException("invalid_credentials");
                changes[k] = trimmed;
            }
        }

        string? vaultPath = ResolveVaultPath(vaultPathOverride);
        string cfgPath = GetTranslateConfigPath(repoRoot);

        lock (WriteGate)
        {
            byte[] raw = ReadConfigBytes(cfgPath);
            if (!string.Equals(ComputeRevision(raw), revision, StringComparison.Ordinal))
                throw new InvalidOperationException("settings_changed_reload");

            var toml = TomlDocumentStore.Parse(raw);
            var vault = LoadVaultSafe(vaultPath);

            if (!clear)
            {
                foreach (string fieldId in allowed)
                {
                    string fullKey = $"{provider.Id}.{fieldId}";
                    bool hasNew = changes.TryGetValue(fieldId, out string? nv) && !string.IsNullOrWhiteSpace(nv);
                    bool hasToml = !string.IsNullOrWhiteSpace(toml.GetString(fullKey, ""));
                    bool hasVault = vault.TryGetValue(fullKey, out string? vv) && !string.IsNullOrWhiteSpace(vv);
                    if (!hasNew && !hasToml && !hasVault)
                        throw new InvalidOperationException("invalid_credentials_pair");
                }

                // Store submitted keys (plus any existing plaintext sibling from TOML) into DPAPI vault.
                foreach (string fieldId in allowed)
                {
                    string fullKey = $"{provider.Id}.{fieldId}";
                    if (changes.TryGetValue(fieldId, out string? nv))
                        vault[fullKey] = nv;
                    else if (!vault.ContainsKey(fullKey))
                    {
                        string existingToml = toml.GetString(fullKey, "").Trim();
                        if (!string.IsNullOrEmpty(existingToml))
                            vault[fullKey] = existingToml;
                    }
                }
                CredentialStore.SaveAll(vault, vaultPath);
            }
            else
            {
                bool changed = false;
                foreach (string fieldId in allowed)
                    changed |= vault.Remove($"{provider.Id}.{fieldId}");
                if (changed || File.Exists(vaultPath ?? CredentialStore.GetVaultPath()))
                    CredentialStore.SaveAll(vault, vaultPath);
            }

            // Clear plaintext entries in config.toml and update prefer_config_credentials atomically.
            var updates = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (string fieldId in allowed)
                updates[$"{provider.Id}.{fieldId}"] = "";
            updates[$"{provider.Id}.prefer_config_credentials"] = !clear;

            byte[] updated = TomlDocumentStore.RenderUpdates(raw, updates);
            if (!ReadConfigBytes(cfgPath).AsSpan().SequenceEqual(raw))
                throw new InvalidOperationException("settings_changed_reload");
            AtomicFile.WriteBytesAtomic(cfgPath, updated);
        }

        return GetSnapshotJson(repoRoot, vaultPathOverride);
    }

    private sealed record SnapshotModel(int Version, string Revision, List<object> Providers);

    private static SnapshotModel BuildSnapshot(string repoRoot, string? vaultPath)
    {
        string cfgPath = GetTranslateConfigPath(repoRoot);
        byte[] raw = ReadConfigBytes(cfgPath);
        string rev = ComputeRevision(raw);
        var toml = TomlDocumentStore.Parse(raw);
        var vault = LoadVaultSafe(vaultPath);

        var providerRows = new List<object>(Providers.Length);
        foreach (var provider in Providers)
        {
            bool localFirst = toml.GetBool($"{provider.Id}.prefer_config_credentials", false);
            var fieldRows = new List<object>(provider.Fields.Length);
            foreach (var field in provider.Fields)
            {
                string fullKey = $"{provider.Id}.{field.Id}";
                bool local = !string.IsNullOrWhiteSpace(toml.GetString(fullKey, ""));
                bool inDpapi = vault.TryGetValue(fullKey, out string? vv) && !string.IsNullOrWhiteSpace(vv);
                bool env = IsEnvironmentPresent(field.EnvNames);
                string source = localFirst
                    ? (local ? "config" : inDpapi ? "dpapi" : "missing")
                    : (env ? "environment" : local ? "config" : inDpapi ? "dpapi" : "missing");
                fieldRows.Add(new
                {
                    id = field.Id,
                    label = field.Label,
                    configured = source != "missing",
                    source,
                    local_configured = local || inDpapi
                });
            }
            providerRows.Add(new
            {
                id = provider.Id,
                label = provider.Label,
                prefer_config = localFirst,
                fields = fieldRows
            });
        }

        return new SnapshotModel(1, rev, providerRows);
    }

    private static bool IsEnvironmentPresent(string[] names)
    {
        foreach (string name in names)
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))
                return true;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey("Environment");
                if (key?.GetValue(name) is string val && !string.IsNullOrWhiteSpace(val))
                    return true;
            }
            catch
            {
                // Ignore registry read failures
            }
        }
        return false;
    }

    private static string? ResolveVaultPath(string? vaultPathOverride)
    {
        if (!string.IsNullOrWhiteSpace(vaultPathOverride))
            return vaultPathOverride;
        string? env = Environment.GetEnvironmentVariable("LAT3NCY_CREDENTIAL_VAULT");
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }

    private static Dictionary<string, string> LoadVaultSafe(string? vaultPath)
    {
        if (string.IsNullOrWhiteSpace(vaultPath) && Environment.GetEnvironmentVariable("LAT3NCY_DISABLE_DPAPI_VAULT") == "1")
            return new Dictionary<string, string>(StringComparer.Ordinal);
        try { return CredentialStore.LoadAll(vaultPath); }
        catch { return new Dictionary<string, string>(StringComparer.Ordinal); }
    }

    private static string GetTranslateConfigPath(string repoRoot) =>
        Path.Combine(RepoLocator.CanonicalizePath(repoRoot), "tools", "translate", "config.toml");

    private static byte[] ReadConfigBytes(string path) =>
        File.Exists(path) ? AtomicFile.ReadBytesBounded(path, MaxConfigBytes) : [];

    private static string ComputeRevision(byte[] raw) =>
        Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
}
