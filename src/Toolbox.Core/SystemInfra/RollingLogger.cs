using System.Text;

namespace Lat3ncyToolbox.Core.SystemInfra;

/// <summary>
/// Thread-safe, size-capped rotating log writer (1 MiB default, single .1 backup).
/// Flattens CR/LF to prevent log forging and drops write contention safely without throwing.
/// </summary>
public sealed class RollingLogger
{
    private readonly string _path;
    private readonly long _maxBytes;
    private readonly object _gate = new();
    private int _writeCount;

    public RollingLogger(string path, long maxBytes = 1024 * 1024)
    {
        _path = path;
        _maxBytes = Math.Max(16 * 1024, maxBytes);
    }

    public string LogPath => _path;

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message) => Write("ERROR", message);

    public void Write(string level, string message)
    {
        string sanitized = Sanitize(message);
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {sanitized}{Environment.NewLine}";
        lock (_gate)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                if ((++_writeCount % 64) == 0)
                    RotateIfNeeded();

                File.AppendAllText(_path, line, new UTF8Encoding(false));
            }
            catch { }
        }
    }

    private void RotateIfNeeded()
    {
        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists || info.Length < _maxBytes)
                return;
            string backup = _path + ".1";
            File.Move(_path, backup, overwrite: true);
        }
        catch { }
    }

    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c is '\r' or '\n' or '\t') sb.Append(' ');
            else if (!char.IsControl(c)) sb.Append(c);
        }
        return sb.ToString();
    }
}
