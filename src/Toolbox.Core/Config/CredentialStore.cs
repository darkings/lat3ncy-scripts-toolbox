using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, (long LastWriteTicks, long Length, Dictionary<string, string> Values)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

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
        string path = Path.GetFullPath(vaultPath ?? GetVaultPath());
        if (!File.Exists(path))
        {
            lock (CacheGate) Cache.Remove(path);
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var fi = new FileInfo(path);
        long mtime = fi.LastWriteTimeUtc.Ticks;
        long len = fi.Length;
        lock (CacheGate)
        {
            if (Cache.TryGetValue(path, out var hit) && hit.LastWriteTicks == mtime && hit.Length == len)
                return new Dictionary<string, string>(hit.Values, StringComparer.Ordinal);
        }

        byte[] encrypted = AtomicFile.ReadBytesBounded(path, 256 * 1024);
        if (encrypted.Length == 0)
            return new Dictionary<string, string>(StringComparer.Ordinal);

        byte[] plain = Unprotect(encrypted);
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(plain)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
            lock (CacheGate)
            {
                Cache[path] = (mtime, len, new Dictionary<string, string>(dict, StringComparer.Ordinal));
            }
            return dict;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static void SaveAll(IReadOnlyDictionary<string, string> secrets, string? vaultPath = null)
    {
        string path = Path.GetFullPath(vaultPath ?? GetVaultPath());
        var cleaned = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in secrets)
        {
            if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
                cleaned[k.Trim()] = v.Trim();
        }
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(cleaned);
        try
        {
            byte[] encrypted = Protect(plain);
            WithVaultMutex(path, () =>
            {
                AtomicFile.WriteBytesAtomic(path, encrypted);
                lock (CacheGate) Cache.Remove(path);
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static void SetSecret(string key, string value, string? vaultPath = null)
    {
        string path = Path.GetFullPath(vaultPath ?? GetVaultPath());
        WithVaultMutex(path, () =>
        {
            var all = LoadAll(path);
            if (string.IsNullOrWhiteSpace(value))
                all.Remove(key);
            else
                all[key] = value.Trim();
            SaveAll(all, path);
        });
    }

    private static void WithVaultMutex(string fullPath, Action action)
    {
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToLowerInvariant())))[..16];
        using var mutex = new Mutex(false, $"Local\\Lat3ncyToolbox-CredVault-{hash}");
        bool acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                throw new TimeoutException("Timed out acquiring credential vault lock.");
            action();
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    public static string? ResolveSecret(string key, string? envVarName = null, string? vaultPath = null, bool allowEnvFallback = true)
    {
        var all = LoadAll(vaultPath);
        if (all.TryGetValue(key, out string? stored) && !string.IsNullOrWhiteSpace(stored))
            return stored;

        if (allowEnvFallback && !string.IsNullOrWhiteSpace(envVarName))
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
            ZeroAndFreeHGlobalBlob(inBlob);
            ZeroAndFreeHGlobalBlob(entBlob);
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
            ZeroAndFreeHGlobalBlob(inBlob);
            ZeroAndFreeHGlobalBlob(entBlob);
            if (outBlob.pbData != IntPtr.Zero)
            {
                ZeroNativeMemory(outBlob.pbData, outBlob.cbData);
                LocalFree(outBlob.pbData);
            }
        }
    }

    private static DATA_BLOB AllocBlob(byte[] bytes)
    {
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DATA_BLOB { cbData = bytes.Length, pbData = ptr };
    }

    private static void ZeroAndFreeHGlobalBlob(DATA_BLOB blob)
    {
        if (blob.pbData == IntPtr.Zero) return;
        ZeroNativeMemory(blob.pbData, blob.cbData);
        Marshal.FreeHGlobal(blob.pbData);
    }

    private static void ZeroNativeMemory(IntPtr ptr, int length)
    {
        if (ptr == IntPtr.Zero || length <= 0) return;
        unsafe
        {
            CryptographicOperations.ZeroMemory(new Span<byte>((void*)ptr, length));
        }
    }
}
