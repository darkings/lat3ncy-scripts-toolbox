using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Lat3ncyToolbox.PowerPolicyHost;

/// <summary>
/// Self-contained infrastructure helpers for PowerPolicyHost so the elevated daemon
/// does not depend on `Toolbox.Core.dll`. Unrelated edits to translation, UI, scenes,
/// or RDP never alter the staged `%ProgramFiles%\Lat3ncyToolbox\PowerPolicy\` artifacts.
/// </summary>
internal static class PowerPolicyInfra
{
    public const int DefaultMaxBytes = 256 * 1024;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    public static string CanonicalizePath(string path)
    {
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (full.Length == 2 && full[1] == ':')
            full += Path.DirectorySeparatorChar;
        return full;
    }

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

    public static string GetLocalAppDataRoot()
    {
        string? local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(local))
            local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "lat3ncy-toolbox");
    }

    public static string ReadTextBounded(string path, int maxBytes = DefaultMaxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > maxBytes)
            throw new InvalidDataException($"File exceeds size limit ({maxBytes} bytes): {Path.GetFileName(path)}");

        byte[] buf = new byte[fs.Length];
        int total = 0;
        while (total < buf.Length)
        {
            int n = fs.Read(buf, total, buf.Length - total);
            if (n == 0) break;
            total += n;
        }
        int offset = total >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(buf, offset, total - offset);
    }

    public static void WriteTextAtomic(string destinationPath, string content)
    {
        string fullDest = Path.GetFullPath(destinationPath);
        string? dir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        byte[] data = Encoding.UTF8.GetBytes(content);
        string tempPath = fullDest + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(data, 0, data.Length);
                fs.Flush(flushToDisk: true);
            }
            MoveWithRetry(tempPath, fullDest);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch { }
        }
    }

    private static void MoveWithRetry(string source, string destination)
    {
        int[] delaysMs = [10, 20, 30, 30];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < delaysMs.Length && IsTransientSharingError(ex))
            {
                Thread.Sleep(delaysMs[attempt]);
            }
        }
    }

    private static bool IsTransientSharingError(Exception ex)
    {
        if (ex is UnauthorizedAccessException) return true;
        if (ex is IOException io)
        {
            int win32 = io.HResult & 0xFFFF;
            return win32 is 5 or 32 or 33;
        }
        return false;
    }

    public static bool IsPowerModuleEnabled(string repoRoot, bool defaultWhenMissing = true)
    {
        string path = Path.Combine(CanonicalizePath(repoRoot), ".toolbox-controls.json");
        if (!File.Exists(path)) return defaultWhenMissing;
        try
        {
            using var doc = JsonDocument.Parse(ReadTextBounded(path, 32768));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return defaultWhenMissing;
            if (doc.RootElement.TryGetProperty("module_power_enabled", out var el))
            {
                if (el.ValueKind == JsonValueKind.True) return true;
                if (el.ValueKind == JsonValueKind.False) return false;
            }
        }
        catch { }
        return defaultWhenMissing;
    }

    public sealed class LiteralToml
    {
        private readonly Dictionary<string, object> _entries = new(StringComparer.Ordinal);

        public string GetString(string key, string fallback = "") =>
            _entries.TryGetValue(key, out var v) && v is string s ? s : fallback;

        public bool GetBool(string key, bool fallback = false) =>
            _entries.TryGetValue(key, out var v) && v is bool b ? b : fallback;

        public int GetInt(string key, int fallback = 0) =>
            _entries.TryGetValue(key, out var v) && v is int i ? i : fallback;

        public string[] GetStringArray(string key, string[]? fallback = null) =>
            _entries.TryGetValue(key, out var v) && v is string[] arr ? arr : (fallback ?? []);

        public void Set(string key, object value) => _entries[key] = value;
    }

    public static LiteralToml ParseLiteralToml(string path)
    {
        var result = new LiteralToml();
        if (!File.Exists(path)) return result;

        string text = ReadTextBounded(path, DefaultMaxBytes);
        string section = "";
        foreach (string rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            string trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;
            if (trimmed.StartsWith("[[")) { section = "\0__array__"; continue; }
            if (trimmed.StartsWith('['))
            {
                int close = trimmed.IndexOf(']');
                if (close > 1) section = trimmed[1..close].Trim();
                continue;
            }
            if (section == "\0__array__") continue;

            int eq = FindTopLevelEquals(rawLine);
            if (eq <= 0) continue;
            string leaf = rawLine[..eq].Trim().Trim('"', '\'');
            if (string.IsNullOrEmpty(leaf)) continue;
            string key = string.IsNullOrEmpty(section) ? leaf : $"{section}.{leaf}";

            string valueRaw = StripTrailingComment(rawLine[(eq + 1)..]).Trim();
            if (valueRaw == "true") { result.Set(key, true); continue; }
            if (valueRaw == "false") { result.Set(key, false); continue; }
            if (valueRaw.Length >= 2 && ((valueRaw[0] == '"' && valueRaw[^1] == '"') || (valueRaw[0] == '\'' && valueRaw[^1] == '\'')))
            {
                result.Set(key, valueRaw[1..^1]);
                continue;
            }
            if (valueRaw.StartsWith('[') && valueRaw.EndsWith(']'))
            {
                var items = new List<string>();
                string inner = valueRaw[1..^1].Trim();
                if (!string.IsNullOrEmpty(inner))
                {
                    foreach (string token in SplitQuotedList(inner))
                    {
                        string t = token.Trim();
                        if (t.Length >= 2 && ((t[0] == '"' && t[^1] == '"') || (t[0] == '\'' && t[^1] == '\'')))
                            items.Add(t[1..^1]);
                    }
                }
                result.Set(key, items.ToArray());
                continue;
            }
            if (int.TryParse(valueRaw.Replace("_", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out int num))
                result.Set(key, num);
        }
        return result;
    }

    private static int FindTopLevelEquals(string line)
    {
        char quote = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c == '#') return -1;
            else if (c == '=') return i;
        }
        return -1;
    }

    private static string StripTrailingComment(string text)
    {
        char quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c == '#') return text[..i];
        }
        return text;
    }

    private static List<string> SplitQuotedList(string inner)
    {
        var parts = new List<string>();
        int start = 0;
        char quote = '\0';
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c == ',') { parts.Add(inner[start..i]); start = i + 1; }
        }
        if (start < inner.Length) parts.Add(inner[start..]);
        return parts;
    }

    public static string QuoteCommandLineArg(string arg)
    {
        if (string.IsNullOrEmpty(arg)) return "\"\"";
        var sb = new StringBuilder();
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\') backslashes++;
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                sb.Append(c);
            }
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    public enum QueryResult { Alive, Exited, Unknown }

    public static long GetCurrentProcessCreationFileTime()
    {
        var (_, ft) = TryGetCreationFileTime(Environment.ProcessId);
        return ft;
    }

    public static (QueryResult Status, long CreationFileTimeUtc) TryGetCreationFileTime(int pid)
    {
        if (pid <= 0) return (QueryResult.Exited, 0);
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (hProc == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return err == 87 ? (QueryResult.Exited, 0) : (QueryResult.Unknown, 0);
        }
        try
        {
            if (!GetExitCodeProcess(hProc, out uint exitCode) || exitCode != 259 /* STILL_ACTIVE */)
                return (QueryResult.Exited, 0);
            if (!GetProcessTimes(hProc, out long creation, out _, out _, out _))
                return (QueryResult.Unknown, 0);
            return (QueryResult.Alive, creation);
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    public static bool MatchesRunningProcess(int pid, long expectedCreationFileTimeUtc)
    {
        var (status, actual) = TryGetCreationFileTime(pid);
        return status == QueryResult.Alive && actual == expectedCreationFileTimeUtc;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public sealed class RollingLog
    {
        private const long MaxBytes = 256 * 1024;
        private readonly string _path;
        private readonly object _gate = new();

        public RollingLog(string path) => _path = path;

        public void Info(string msg) => Write("INFO", msg);
        public void Warn(string msg) => Write("WARN", msg);
        public void Error(string msg) => Write("ERROR", msg);

        private void Write(string level, string msg)
        {
            try
            {
                lock (_gate)
                {
                    string? dir = Path.GetDirectoryName(_path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    if (File.Exists(_path) && new FileInfo(_path).Length > MaxBytes)
                    {
                        string bak = _path + ".1";
                        File.Move(_path, bak, overwrite: true);
                    }
                    string line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {msg}{Environment.NewLine}";
                    File.AppendAllText(_path, line, Encoding.UTF8);
                }
            }
            catch { }
        }
    }
}
