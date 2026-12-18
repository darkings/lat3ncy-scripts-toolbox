using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Config;

/// <summary>
/// DPAPI-encrypted (Windows CurrentUser scope) credential store located under
/// `%LOCALAPPDATA%\lat3ncy-toolbox\credentials.dpapi`.
/// Eliminates writing plaintext Tencent/Aliyun/LLM API keys into Git-tracked config.toml files.
/// </summary>
public static class CredentialStore
{
    private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x1;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Lat3ncyToolbox.CredentialStore.v1");

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static string GetVaultPath() =>
        Path.Combine(RepoLocator.GetLocalAppDataRoot(), "credentials.dpapi");

    public static Dictionary<string, string> LoadAll(string? vaultPath = null)
    {
        string path = vaultPath ?? GetVaultPath();
        if (!File.Exists(path))
            return new Dictionary<string, string>(StringComparer.Ordinal);

        byte[] encrypted = AtomicFile.ReadBytesBounded(path, 256 * 1024);
        if (encrypted.Length == 0)
            return new Dictionary<string, string>(StringComparer.Ordinal);

        byte[] plain = Unprotect(encrypted);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(plain)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    public static void SaveAll(IReadOnlyDictionary<string, string> secrets, string? vaultPath = null)
    {
        string path = vaultPath ?? GetVaultPath();
        var cleaned = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in secrets)
        {
            if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
                cleaned[k.Trim()] = v.Trim();
        }
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(cleaned);
        byte[] encrypted = Protect(plain);
        AtomicFile.WriteBytesAtomic(path, encrypted);
    }

    public static void SetSecret(string key, string value, string? vaultPath = null)
    {
        var all = LoadAll(vaultPath);
        if (string.IsNullOrWhiteSpace(value))
            all.Remove(key);
        else
            all[key] = value.Trim();
        SaveAll(all, vaultPath);
    }

    public static string? ResolveSecret(string key, string? envVarName = null, string? vaultPath = null)
    {
        var all = LoadAll(vaultPath);
        if (all.TryGetValue(key, out string? stored) && !string.IsNullOrWhiteSpace(stored))
            return stored;

        if (!string.IsNullOrWhiteSpace(envVarName))
        {
            string? env = Environment.GetEnvironmentVariable(envVarName);
            if (!string.IsNullOrWhiteSpace(env))
                return env.Trim();
        }
        return null;
    }

    public static byte[] Protect(byte[] plainBytes)
    {
        var inBlob = AllocBlob(plainBytes);
        var entBlob = AllocBlob(Entropy);
        DATA_BLOB outBlob = default;
        try
        {
            if (!CryptProtectData(ref inBlob, "Lat3ncyToolbox", ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                throw new InvalidOperationException($"CryptProtectData failed: {Marshal.GetLastWin32Error()}");

            byte[] result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            FreeHGlobalBlob(inBlob);
            FreeHGlobalBlob(entBlob);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    public static byte[] Unprotect(byte[] cipherBytes)
    {
        var inBlob = AllocBlob(cipherBytes);
        var entBlob = AllocBlob(Entropy);
        DATA_BLOB outBlob = default;
        try
        {
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
                throw new InvalidOperationException($"CryptUnprotectData failed: {Marshal.GetLastWin32Error()}");

            byte[] result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            FreeHGlobalBlob(inBlob);
            FreeHGlobalBlob(entBlob);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static DATA_BLOB AllocBlob(byte[] bytes)
    {
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DATA_BLOB { cbData = bytes.Length, pbData = ptr };
    }

    private static void FreeHGlobalBlob(DATA_BLOB blob)
    {
        if (blob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(blob.pbData);
    }
}
