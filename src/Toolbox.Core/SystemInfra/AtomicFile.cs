using System.Text;

namespace Lat3ncyToolbox.Core.SystemInfra;

/// <summary>
/// Unified bounded file I/O and atomic replacement with retry on transient Windows sharing violations
/// (WinError 5 / 32 / 33), preventing partial reads and lock races across Toolbox processes.
/// </summary>
public static class AtomicFile
{
    public const int DefaultMaxBytes = 1024 * 1024;

    public static byte[] ReadBytesBounded(string path, int maxBytes = DefaultMaxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > maxBytes)
            throw new InvalidDataException($"File exceeds size limit ({maxBytes} bytes): {Path.GetFileName(path)}");

        byte[] buffer = new byte[stream.Length];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer, total, buffer.Length - total);
            if (read == 0) break;
            total += read;
        }
        if (total != buffer.Length)
            Array.Resize(ref buffer, total);
        return buffer;
    }

    public static string ReadTextBounded(string path, int maxBytes = DefaultMaxBytes, Encoding? encoding = null)
    {
        byte[] bytes = ReadBytesBounded(path, maxBytes);
        encoding ??= Encoding.UTF8;
        int offset = 0;
        byte[] preamble = encoding.GetPreamble();
        if (preamble.Length > 0 && bytes.Length >= preamble.Length)
        {
            bool match = true;
            for (int i = 0; i < preamble.Length; i++)
            {
                if (bytes[i] != preamble[i]) { match = false; break; }
            }
            if (match) offset = preamble.Length;
        }
        return encoding.GetString(bytes, offset, bytes.Length - offset);
    }

    public static void WriteBytesAtomic(string destinationPath, byte[] data)
    {
        string fullDest = Path.GetFullPath(destinationPath);
        string? dir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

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
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch { }
        }
    }

    public static void WriteTextAtomic(string destinationPath, string content, Encoding? encoding = null)
    {
        encoding ??= new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        byte[] preamble = encoding.GetPreamble();
        byte[] body = encoding.GetBytes(content);
        if (preamble.Length == 0)
        {
            WriteBytesAtomic(destinationPath, body);
            return;
        }
        byte[] combined = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, combined, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, combined, preamble.Length, body.Length);
        WriteBytesAtomic(destinationPath, combined);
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
}
