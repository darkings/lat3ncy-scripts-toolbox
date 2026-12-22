using System.Security.Cryptography;
using System.Text;

namespace Lat3ncyToolbox.Core.Config;

/// <summary>
/// Single source of truth for repository discovery and canonical checkout identity.
/// Matches the path-normalized FNV-1a / SHA-256 identity semantics used across AHK, Python and C#.
/// </summary>
public static class RepoLocator
{
    public static string? FindRepositoryRoot(string? startDirectory = null)
    {
        var current = new DirectoryInfo(startDirectory ?? AppContext.BaseDirectory);
        for (int i = 0; i < 10 && current != null; i++, current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "ahk", "main.ahk"))
                && Directory.Exists(Path.Combine(current.FullName, "tools")))
            {
                return CanonicalizePath(current.FullName);
            }
        }
        return null;
    }

    public static string CanonicalizePath(string path)
    {
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (full.Length == 2 && full[1] == ':')
            full += Path.DirectorySeparatorChar;
        return full;
    }

    public static string ComputeRepoHashHex(string repoRoot, int hexLength = 16)
    {
        string normalized = CanonicalizePath(repoRoot).ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        string hex = Convert.ToHexString(hash).ToLowerInvariant();
        return hexLength > 0 && hexLength < hex.Length ? hex[..hexLength] : hex;
    }

    /// <summary>
    /// FNV-1a 32-bit hex digest matching `ToolboxInstance.Hash()` in `shared/notify/toolbox-instance.ahk`
    /// and `Get-ToolboxInstanceHash` in `tools/startup/ToolboxProcess.ps1`.
    /// </summary>
    public static string ComputeInstanceHashHex(string repoRoot) =>
        ComputeFnv1a32(CanonicalizePath(repoRoot).TrimEnd('\\', '/')).ToString("x8");

    public static uint ComputeFnv1a32(string text)
    {
        const uint offsetBasis = 2166136261u;
        const uint prime = 16777619u;
        uint hash = offsetBasis;
        foreach (byte b in Encoding.UTF8.GetBytes(text.ToLowerInvariant()))
        {
            hash ^= b;
            hash *= prime;
        }
        return hash;
    }

    public static string GetLocalAppDataRoot()
    {
        string? local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(local))
            local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "lat3ncy-toolbox");
    }

    public static string GetStateDirectory(string repoRoot) =>
        Path.Combine(CanonicalizePath(repoRoot), ".toolbox-state");
}
