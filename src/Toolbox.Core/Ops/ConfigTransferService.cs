using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Ops;

/// <summary>
/// Pure C# mirror of `tools/toolbox_config_transfer.py` with optional AES-GCM encrypted credential export/import.
/// Produces and consumes v1 JSON bundles compatible with the legacy Python tool.
/// </summary>
public static class ConfigTransferService
{
    public const int FormatVersion = 1;
    public const int MaxBundleBytes = 262144;
    private const int Pbkdf2Iterations = 200_000;
    private const int SaltBytes = 16;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int KeyBytes = 32;

    private static readonly string[] SecretMarkers = ["secret", "password", "token", "credential", "access_key"];

    private static readonly HashSet<(string Module, string Key)> ExcludedTransferKeys =
    [
        ("rgb", "hi75.exe")
    ];

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static bool IsPublicKey(string key) =>
        !SecretMarkers.Any(m => key.Contains(m, StringComparison.OrdinalIgnoreCase));

    private static bool IsTransferable(string module, string key)
    {
        if (!IsPublicKey(key)) return false;
        if (ExcludedTransferKeys.Contains((module, key))) return false;
        if (key.EndsWith(".endpoint", StringComparison.OrdinalIgnoreCase)) return false;
        if (module == "ocr" && key.StartsWith("models.", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    public static string ExportBundleJson(
        string repoRoot,
        bool includeEncryptedSecrets = false,
        string? passphrase = null,
        string? vaultOverride = null)
    {
        var modules = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (name, spec) in ConfigurationBridgeService.Modules)
        {
            using var snapDoc = JsonDocument.Parse(ConfigurationBridgeService.GetSnapshotJson(repoRoot, name));
            var snap = snapDoc.RootElement;
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
            var skipped = new List<string>();
            var readonlyList = new List<string>();

            foreach (var f in snap.GetProperty("fields").EnumerateArray())
            {
                string key = f.GetProperty("key").GetString()!;
                bool ro = f.TryGetProperty("readonly", out var roEl) && roEl.ValueKind == JsonValueKind.True;
                if (ro) readonlyList.Add(key);
                if (!IsTransferable(name, key) || ro)
                {
                    skipped.Add(key);
                    continue;
                }
                fields[key] = JsonElementToObject(f.GetProperty("value"));
            }

            modules[name] = new
            {
                revision = snap.GetProperty("revision").GetString() ?? "",
                config = spec.RelativePath,
                fields,
                skipped,
                @readonly = readonlyList
            };
        }

        using var prefDoc = JsonDocument.Parse(PreferencesBridgeService.GetSnapshotJson(repoRoot));
        var prefRoot = prefDoc.RootElement;
        var prefValues = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var sec in prefRoot.GetProperty("values").EnumerateObject())
        {
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var kv in sec.Value.EnumerateObject())
            {
                if (IsPublicKey(kv.Name))
                    dict[kv.Name] = JsonElementToObject(kv.Value);
            }
            prefValues[sec.Name] = dict;
        }

        using var ctrlDoc = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repoRoot));
        var ctrlRoot = ctrlDoc.RootElement;
        var ctrlValues = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var kv in ctrlRoot.GetProperty("values").EnumerateObject())
        {
            if (kv.Name != "version" && IsPublicKey(kv.Name))
                ctrlValues[kv.Name] = JsonElementToObject(kv.Value);
        }

        object? encryptedCreds = null;
        if (includeEncryptedSecrets)
        {
            if (string.IsNullOrEmpty(passphrase))
                throw new InvalidOperationException("passphrase_required");
            var secrets = CredentialStore.LoadAll(vaultOverride);
            if (secrets.Count > 0)
                encryptedCreds = EncryptSecrets(secrets, passphrase);
        }

        var bundle = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["version"] = FormatVersion,
            ["created_utc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["modules"] = modules,
            ["preferences"] = new
            {
                revision = prefRoot.GetProperty("revision").GetString() ?? "",
                values = prefValues
            },
            ["controls"] = new
            {
                revision = ctrlRoot.GetProperty("revision").GetString() ?? "",
                values = ctrlValues
            }
        };
        if (encryptedCreds != null)
            bundle["encrypted_credentials"] = encryptedCreds;

        return JsonSerializer.Serialize(bundle, PrettyJson);
    }

    public static string PreviewImportJson(string repoRoot, string bundleJson)
    {
        var (report, _, _) = EvaluateImport(repoRoot, bundleJson);
        return JsonSerializer.Serialize(new { status = "ok", preview = report }, CompactJson);
    }

    public static string ApplyImportJson(
        string repoRoot,
        string bundleJson,
        string? passphrase = null,
        string? vaultOverride = null)
    {
        var (report, revisions, payload) = EvaluateImport(repoRoot, bundleJson);
        if (report.Conflicts.Count > 0)
            throw new InvalidOperationException("conflicts");

        // Validate & decrypt encrypted credentials BEFORE mutating any settings file.
        Dictionary<string, string>? decryptedSecrets = null;
        if (report.HasEncryptedCredentials && !string.IsNullOrEmpty(passphrase))
        {
            decryptedSecrets = DecryptSecrets(payload.GetProperty("encrypted_credentials"), passphrase);
        }

        var applied = new List<object>();

        foreach (var group in report.Changes.Where(c => c.Scope == "module").GroupBy(c => c.Id, StringComparer.Ordinal))
        {
            var changes = group.ToDictionary(c => c.Key, c => c.Incoming, StringComparer.Ordinal);
            ConfigurationBridgeService.ApplyRequestJson(repoRoot, group.Key, new
            {
                revision = revisions.Modules[group.Key],
                changes
            });
            applied.Add(new { scope = "module", id = group.Key, fields = changes.Count });
        }

        var prefChanges = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var c in report.Changes.Where(c => c.Scope == "preferences"))
        {
            if (!prefChanges.TryGetValue(c.Id, out var secDict))
                prefChanges[c.Id] = secDict = new Dictionary<string, object?>(StringComparer.Ordinal);
            secDict[c.Key] = c.Incoming;
        }
        if (prefChanges.Count > 0)
        {
            PreferencesBridgeService.ApplyRequestJson(repoRoot, new
            {
                revision = revisions.Preferences,
                changes = prefChanges
            });
            applied.Add(new { scope = "preferences", id = "preferences", sections = prefChanges.Count });
        }

        var ctrlChanges = report.Changes.Where(c => c.Scope == "controls")
            .ToDictionary(c => c.Key, c => c.Incoming, StringComparer.Ordinal);
        if (ctrlChanges.Count > 0)
        {
            ControlsBridgeService.ApplyRequestJson(repoRoot, new
            {
                revision = revisions.Controls,
                changes = ctrlChanges
            });
            applied.Add(new { scope = "controls", id = "controls", fields = ctrlChanges.Count });
        }

        int importedSecrets = 0;
        if (decryptedSecrets is { Count: > 0 })
        {
            var existing = CredentialStore.LoadAll(vaultOverride);
            foreach (var (k, v) in decryptedSecrets)
            {
                if (!string.IsNullOrEmpty(v))
                {
                    existing[k] = v;
                    importedSecrets++;
                }
            }
            CredentialStore.SaveAll(existing, vaultOverride);
            applied.Add(new { scope = "credentials", id = "credentials", fields = importedSecrets });
        }

        return JsonSerializer.Serialize(new
        {
            status = "ok",
            result = new
            {
                applied,
                preview = new
                {
                    changes = report.Changes.Count,
                    conflicts = report.Conflicts.Count,
                    notes = report.Notes.Count,
                    imported_credentials = importedSecrets
                }
            }
        }, CompactJson);
    }

    private sealed record ChangeItem(
        [property: JsonPropertyName("scope")] string Scope,
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("key")] string Key,
        [property: JsonPropertyName("current")] object? Current,
        [property: JsonPropertyName("incoming")] object? Incoming);
    private sealed record ConflictItem(
        [property: JsonPropertyName("scope")] string Scope,
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("reason")] string Reason);
    private sealed record NoteItem(
        [property: JsonPropertyName("scope")] string Scope,
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("key")] string? Key,
        [property: JsonPropertyName("reason")] string Reason);
    private sealed record Revisions(Dictionary<string, string> Modules, string Preferences, string Controls);
    private sealed record PreviewReport(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("has_encrypted_credentials")] bool HasEncryptedCredentials,
        [property: JsonPropertyName("changes")] List<ChangeItem> Changes,
        [property: JsonPropertyName("conflicts")] List<ConflictItem> Conflicts,
        [property: JsonPropertyName("notes")] List<NoteItem> Notes,
        [property: JsonPropertyName("summary")] object Summary);

    private static (PreviewReport Report, Revisions Revisions, JsonElement Payload) EvaluateImport(string repoRoot, string bundleJson)
    {
        if (Encoding.UTF8.GetByteCount(bundleJson) > MaxBundleBytes)
            throw new InvalidOperationException("bundle_too_large");

        using var doc = JsonDocument.Parse(bundleJson);
        JsonElement root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("status", out var sEl) && sEl.ValueKind == JsonValueKind.String && sEl.GetString() == "ok"
            && root.TryGetProperty("bundle", out var bEl) && bEl.ValueKind == JsonValueKind.Object)
        {
            root = bEl;
        }
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("version", out var vEl) || !vEl.TryGetInt32(out int ver) || ver is not (0 or 1))
        {
            throw new InvalidOperationException("unsupported_version");
        }

        JsonElement clonedRoot = root.Clone();
        var changes = new List<ChangeItem>();
        var conflicts = new List<ConflictItem>();
        var notes = new List<NoteItem>();
        var revModules = new Dictionary<string, string>(StringComparer.Ordinal);

        if (clonedRoot.TryGetProperty("modules", out var modsEl) && modsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var modProp in modsEl.EnumerateObject())
            {
                string name = modProp.Name;
                if (!ConfigurationBridgeService.Modules.ContainsKey(name))
                {
                    notes.Add(new("module", name, null, "unknown_module_skipped"));
                    continue;
                }
                if (modProp.Value.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("invalid_bundle");

                using var curDoc = JsonDocument.Parse(ConfigurationBridgeService.GetSnapshotJson(repoRoot, name));
                string curRev = curDoc.RootElement.GetProperty("revision").GetString() ?? "";
                revModules[name] = curRev;

                if (modProp.Value.TryGetProperty("revision", out var incRevEl) && incRevEl.ValueKind == JsonValueKind.String)
                {
                    string incRev = incRevEl.GetString() ?? "";
                    if (!string.IsNullOrEmpty(incRev) && incRev != curRev)
                        conflicts.Add(new("module", name, "revision_changed"));
                }

                var currentValues = new Dictionary<string, object?>(StringComparer.Ordinal);
                var allowed = new HashSet<string>(StringComparer.Ordinal);
                foreach (var f in curDoc.RootElement.GetProperty("fields").EnumerateArray())
                {
                    string fk = f.GetProperty("key").GetString()!;
                    bool ro = f.TryGetProperty("readonly", out var roEl) && roEl.ValueKind == JsonValueKind.True;
                    currentValues[fk] = JsonElementToObject(f.GetProperty("value"));
                    if (!ro && IsTransferable(name, fk)) allowed.Add(fk);
                }

                if (modProp.Value.TryGetProperty("fields", out var fieldsEl) && fieldsEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var kv in fieldsEl.EnumerateObject())
                    {
                        if (!IsTransferable(name, kv.Name)) continue;
                        if (!allowed.Contains(kv.Name))
                        {
                            notes.Add(new("module", name, kv.Name, "readonly_or_unknown_skipped"));
                            continue;
                        }
                        object? incVal = JsonElementToObject(kv.Value);
                        currentValues.TryGetValue(kv.Name, out object? curVal);
                        if (!ValuesEqual(curVal, incVal))
                            changes.Add(new("module", name, kv.Name, curVal, incVal));
                    }
                }
            }
        }
        else if (ver != 0)
        {
            throw new InvalidOperationException("invalid_bundle");
        }

        using var prefSnapDoc = JsonDocument.Parse(PreferencesBridgeService.GetSnapshotJson(repoRoot));
        string prefRev = prefSnapDoc.RootElement.GetProperty("revision").GetString() ?? "";
        if (clonedRoot.TryGetProperty("preferences", out var prefEl) && prefEl.ValueKind == JsonValueKind.Object)
        {
            if (prefEl.TryGetProperty("revision", out var pRevEl) && pRevEl.ValueKind == JsonValueKind.String)
            {
                string incPRev = pRevEl.GetString() ?? "";
                if (!string.IsNullOrEmpty(incPRev) && incPRev != prefRev)
                    conflicts.Add(new("preferences", "preferences", "revision_changed"));
            }
            if (prefEl.TryGetProperty("values", out var pvEl) && pvEl.ValueKind == JsonValueKind.Object)
            {
                var curVals = prefSnapDoc.RootElement.GetProperty("values");
                foreach (var sec in pvEl.EnumerateObject())
                {
                    if (!curVals.TryGetProperty(sec.Name, out var curSec) || sec.Value.ValueKind != JsonValueKind.Object)
                    {
                        notes.Add(new("preferences", sec.Name, null, "unknown_section_skipped"));
                        continue;
                    }
                    foreach (var kv in sec.Value.EnumerateObject())
                    {
                        if (!IsPublicKey(kv.Name) || !curSec.TryGetProperty(kv.Name, out var curValEl)) continue;
                        object? curVal = JsonElementToObject(curValEl);
                        object? incVal = JsonElementToObject(kv.Value);
                        if (!ValuesEqual(curVal, incVal))
                            changes.Add(new("preferences", sec.Name, kv.Name, curVal, incVal));
                    }
                }
            }
        }

        using var ctrlSnapDoc = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repoRoot));
        string ctrlRev = ctrlSnapDoc.RootElement.GetProperty("revision").GetString() ?? "";
        if (clonedRoot.TryGetProperty("controls", out var ctrlEl) && ctrlEl.ValueKind == JsonValueKind.Object)
        {
            if (ctrlEl.TryGetProperty("revision", out var cRevEl) && cRevEl.ValueKind == JsonValueKind.String)
            {
                string incCRev = cRevEl.GetString() ?? "";
                if (!string.IsNullOrEmpty(incCRev) && incCRev != ctrlRev)
                    conflicts.Add(new("controls", "controls", "revision_changed"));
            }
            if (ctrlEl.TryGetProperty("values", out var cvEl) && cvEl.ValueKind == JsonValueKind.Object)
            {
                var curVals = ctrlSnapDoc.RootElement.GetProperty("values");
                foreach (var kv in cvEl.EnumerateObject())
                {
                    if (kv.Name == "version" || !IsPublicKey(kv.Name) || !curVals.TryGetProperty(kv.Name, out var curValEl)) continue;
                    object? curVal = JsonElementToObject(curValEl);
                    object? incVal = JsonElementToObject(kv.Value);
                    if (!ValuesEqual(curVal, incVal))
                        changes.Add(new("controls", "controls", kv.Name, curVal, incVal));
                }
            }
        }

        bool hasEncCreds = clonedRoot.TryGetProperty("encrypted_credentials", out var ecEl)
            && ecEl.ValueKind == JsonValueKind.Object
            && ecEl.TryGetProperty("ciphertext", out _);

        var report = new PreviewReport(
            FormatVersion,
            hasEncCreds,
            changes,
            conflicts,
            notes,
            new { changes = changes.Count, conflicts = conflicts.Count, notes = notes.Count, has_encrypted_credentials = hasEncCreds });

        return (report, new Revisions(revModules, prefRev, ctrlRev), clonedRoot);
    }

    private static object EncryptSecrets(Dictionary<string, string> secrets, string passphrase)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeyBytes);
        byte[] plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(secrets, CompactJson));
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[TagBytes];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Encrypt(nonce, plain, cipher, tag);
            return new
            {
                kdf = "PBKDF2-SHA256",
                iterations = Pbkdf2Iterations,
                cipher = "AES-256-GCM",
                salt = Convert.ToBase64String(salt),
                nonce = Convert.ToBase64String(nonce),
                tag = Convert.ToBase64String(tag),
                ciphertext = Convert.ToBase64String(cipher)
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static Dictionary<string, string> DecryptSecrets(JsonElement encObj, string passphrase)
    {
        byte[] salt = Convert.FromBase64String(encObj.GetProperty("salt").GetString()!);
        byte[] nonce = Convert.FromBase64String(encObj.GetProperty("nonce").GetString()!);
        byte[] tag = Convert.FromBase64String(encObj.GetProperty("tag").GetString()!);
        byte[] cipher = Convert.FromBase64String(encObj.GetProperty("ciphertext").GetString()!);
        int iterations = encObj.TryGetProperty("iterations", out var itEl) && itEl.TryGetInt32(out int it)
            ? Math.Clamp(it, 10_000, 1_000_000)
            : Pbkdf2Iterations;

        byte[] key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, iterations, HashAlgorithmName.SHA256, KeyBytes);
        byte[] plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(nonce, cipher, tag, plain);
            string json = Encoding.UTF8.GetString(plain);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (CryptographicException)
        {
            throw new InvalidOperationException("invalid_passphrase");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static object? JsonElementToObject(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out long l) ? l : el.GetDouble(),
        JsonValueKind.Array => el.EnumerateArray().Select(JsonElementToObject).ToList(),
        JsonValueKind.Object => el.EnumerateObject().ToDictionary(p => p.Name, p => JsonElementToObject(p.Value), StringComparer.Ordinal),
        _ => null
    };

    private static bool ValuesEqual(object? a, object? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null) return false;
        return JsonSerializer.Serialize(a, CompactJson) == JsonSerializer.Serialize(b, CompactJson);
    }
}
