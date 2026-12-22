using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Ops;

public sealed record RdpProfile(
    string Name,
    string RdpFile,
    string TitleMatch,
    bool Fullscreen,
    int ClipboardConsentTimeoutMs,
    bool IsDefault);

/// <summary>
/// Native .NET 10 RDP profile manager backed by `resources/rdp/profiles.toml`.
/// Reuses `TomlDocumentStore` and enforces strict profile name allowlisting and path containment.
/// </summary>
public static partial class RdpProfileService
{
    private static readonly object WriteGate = new();

    [GeneratedRegex("^[a-z0-9_-]{1,64}$")]
    private static partial Regex ProfileNameRegex();

    public static bool IsValidProfileName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && ProfileNameRegex().IsMatch(name.Trim().ToLowerInvariant());

    public static string GetRdpDirectory(string repoRoot) =>
        Path.Combine(RepoLocator.CanonicalizePath(repoRoot), "resources", "rdp");

    public static string GetProfilesPath(string repoRoot) =>
        Path.Combine(GetRdpDirectory(repoRoot), "profiles.toml");

    public static (string DefaultProfile, List<RdpProfile> Profiles) LoadProfiles(string repoRoot)
    {
        string path = GetProfilesPath(repoRoot);
        if (!File.Exists(path))
            return ("", []);

        var doc = TomlDocumentStore.LoadFile(path, literalBackslashStrings: true);
        string defaultName = doc.GetString("default_profile", "").Trim().ToLowerInvariant();
        var names = new HashSet<string>(StringComparer.Ordinal);
        const string prefix = "profiles.";
        foreach (string key in doc.Entries.Keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string rest = key[prefix.Length..];
            int dot = rest.IndexOf('.');
            if (dot <= 0) continue;
            string name = rest[..dot].Trim().ToLowerInvariant();
            if (IsValidProfileName(name))
                names.Add(name);
        }

        var list = names.OrderBy(n => n, StringComparer.Ordinal).Select(name =>
        {
            string sec = $"profiles.{name}.";
            return new RdpProfile(
                Name: name,
                RdpFile: doc.GetString(sec + "rdp_file", name + ".rdp"),
                TitleMatch: doc.GetString(sec + "title_match", name),
                Fullscreen: doc.GetBool(sec + "fullscreen", true),
                ClipboardConsentTimeoutMs: Math.Clamp(doc.GetInt(sec + "clipboard_consent_timeout_ms", 2000), 0, 30000),
                IsDefault: string.Equals(name, defaultName, StringComparison.Ordinal));
        }).ToList();

        return (defaultName, list);
    }

    public static (RdpProfile Profile, string ResolvedPath) ResolveProfile(string repoRoot, string? profileName = null)
    {
        string rdpDir = GetRdpDirectory(repoRoot);
        var (defaultProfile, profiles) = LoadProfiles(repoRoot);

        string selected = !string.IsNullOrWhiteSpace(profileName)
            ? profileName.Trim().ToLowerInvariant()
            : !string.IsNullOrWhiteSpace(defaultProfile)
                ? defaultProfile
                : profiles.FirstOrDefault()?.Name ?? "";

        if (string.IsNullOrWhiteSpace(selected))
            throw new InvalidOperationException("rdp_profile_missing");
        if (!IsValidProfileName(selected))
            throw new InvalidOperationException("invalid_rdp_profile_name");

        RdpProfile? profile = profiles.FirstOrDefault(p => string.Equals(p.Name, selected, StringComparison.Ordinal));
        if (profile == null)
        {
            string fallback = Path.Combine(rdpDir, selected + ".rdp");
            if (!File.Exists(fallback))
                throw new InvalidOperationException($"rdp_profile_not_found:{selected}");
            profile = new RdpProfile(selected, selected + ".rdp", selected, true, 2000, false);
        }

        string resolved = Path.IsPathRooted(profile.RdpFile)
            ? Path.GetFullPath(profile.RdpFile)
            : EnsureContainedPath(rdpDir, profile.RdpFile);

        return (profile, resolved);
    }

    public static void SaveProfile(
        string repoRoot,
        string name,
        string rdpFile,
        string? titleMatch = null,
        bool fullscreen = true,
        int clipboardConsentTimeoutMs = 2000,
        bool setAsDefault = false)
    {
        string normalized = name?.Trim().ToLowerInvariant() ?? "";
        if (!IsValidProfileName(normalized))
            throw new ArgumentException("Profile name must match ^[a-z0-9_-]{1,64}$.", nameof(name));

        string fileVal = rdpFile?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(fileVal))
            throw new ArgumentException("RDP file path cannot be empty.", nameof(rdpFile));

        string rdpDir = GetRdpDirectory(repoRoot);
        if (!Path.IsPathRooted(fileVal))
            _ = EnsureContainedPath(rdpDir, fileVal);

        string path = GetProfilesPath(repoRoot);
        int clampedTimeout = Math.Clamp(clipboardConsentTimeoutMs, 0, 30000);
        string title = string.IsNullOrWhiteSpace(titleMatch) ? normalized : titleMatch.Trim();

        lock (WriteGate)
        {
            byte[] raw = File.Exists(path) ? AtomicFile.ReadBytesBounded(path, 256 * 1024) : [];
            var updates = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [$"profiles.{normalized}.rdp_file"] = fileVal,
                [$"profiles.{normalized}.title_match"] = title,
                [$"profiles.{normalized}.fullscreen"] = fullscreen,
                [$"profiles.{normalized}.clipboard_consent_timeout_ms"] = clampedTimeout
            };
            if (setAsDefault)
                updates["default_profile"] = normalized;

            byte[] updated = TomlDocumentStore.RenderUpdates(raw, updates, literalBackslashStrings: true);
            AtomicFile.WriteBytesAtomic(path, updated);
        }
    }

    public static bool DeleteProfile(string repoRoot, string name)
    {
        string normalized = name?.Trim().ToLowerInvariant() ?? "";
        if (!IsValidProfileName(normalized))
            return false;

        string path = GetProfilesPath(repoRoot);
        if (!File.Exists(path))
            return false;

        lock (WriteGate)
        {
            byte[] raw = AtomicFile.ReadBytesBounded(path, 256 * 1024);
            bool hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
            string text = Encoding.UTF8.GetString(raw, hasBom ? 3 : 0, raw.Length - (hasBom ? 3 : 0));
            string nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var lines = text.Replace("\r\n", "\n").Split('\n').ToList();

            string targetHeader = $"[profiles.{normalized}]";
            bool removed = false;
            bool insideTarget = false;
            var kept = new List<string>(lines.Count);

            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith('['))
                {
                    if (string.Equals(trimmed, targetHeader, StringComparison.OrdinalIgnoreCase))
                    {
                        insideTarget = true;
                        removed = true;
                        continue;
                    }
                    insideTarget = false;
                }
                if (insideTarget) continue;

                // Clear default_profile if it referenced the deleted profile.
                if (trimmed.StartsWith("default_profile", StringComparison.Ordinal))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0)
                    {
                        string val = line[(eq + 1)..].Split('#')[0].Trim().Trim('"', '\'');
                        if (string.Equals(val, normalized, StringComparison.OrdinalIgnoreCase))
                        {
                            kept.Add("default_profile = \"\"");
                            continue;
                        }
                    }
                }
                kept.Add(line);
            }

            if (!removed) return false;
            var enc = new UTF8Encoding(hasBom);
            byte[] pre = enc.GetPreamble();
            byte[] body = enc.GetBytes(string.Join(nl, kept));
            byte[] outBytes = new byte[pre.Length + body.Length];
            Buffer.BlockCopy(pre, 0, outBytes, 0, pre.Length);
            Buffer.BlockCopy(body, 0, outBytes, pre.Length, body.Length);
            AtomicFile.WriteBytesAtomic(path, outBytes);
            return true;
        }
    }

    public static bool LaunchProfile(string repoRoot, string? profileName, out string detail)
    {
        try
        {
            var (profile, resolvedPath) = ResolveProfile(repoRoot, profileName);
            if (!File.Exists(resolvedPath))
            {
                detail = $"RDP file not found: {resolvedPath}";
                return false;
            }
            string mstsc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "mstsc.exe");
            var psi = new ProcessStartInfo
            {
                FileName = File.Exists(mstsc) ? mstsc : "mstsc.exe",
                Arguments = ProcessIdentity.QuoteCommandLineArg(resolvedPath),
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                detail = "failed_to_launch_mstsc";
                return false;
            }
            detail = $"launched:{profile.Name}:{proc.Id}";
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    private static string EnsureContainedPath(string baseDir, string relativePath)
    {
        string fullBase = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullCandidate = Path.GetFullPath(Path.Combine(fullBase, relativePath));
        string prefix = fullBase + Path.DirectorySeparatorChar;
        if (!fullCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("rdp_path_traversal");
        return fullCandidate;
    }
}
