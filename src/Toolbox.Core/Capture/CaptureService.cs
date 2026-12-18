using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Capture;

public enum CaptureMode
{
    Screenshot,
    Record
}

public sealed record CaptureOptions(
    bool Enabled,
    bool CopyToClipboard,
    int WaitTimeoutSeconds,
    string ExtraDirectory,
    string NameTemplate,
    string AfterAction);

public sealed record CaptureOutcome(
    string State,
    string Reason,
    string Clipboard,
    string ExtraCopy,
    string? SourcePath,
    string? ExtraPath);

/// <summary>
/// Native .NET 10 replacement for `CaptureSupport.ps1`, `CaptureRuntime.ps1`, `watch-save.ps1`, and `Apply-CaptureResult.ps1`.
/// Fixes PS 7 DateTime timezone corruption (F03), supports standalone `after_action`, uses GUID temp names,
/// and reveals files via SHOpenFolderAndSelectItems.
/// </summary>
public sealed partial class CaptureService
{
    private static readonly Guid FolderScreenshots = new("B7BEDE81-DF94-4682-A7D8-57A52620B86F");
    private static readonly Guid FolderCaptures = new("EDC0FE71-98D8-4F4A-B920-C8DC90DB7AE9");

    private readonly string _repoRoot;

    public CaptureService(string repoRoot)
    {
        _repoRoot = RepoLocator.CanonicalizePath(repoRoot);
    }

    public string ConfigPath => Path.Combine(_repoRoot, "tools", "raycast-scripts", "capture", "config.toml");

    public CaptureOptions LoadOptions(CaptureMode mode)
    {
        bool moduleEnabled = ControlsStore.IsModuleEnabled(_repoRoot, "capture", defaultWhenMissing: true);
        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        string sec = mode == CaptureMode.Screenshot ? "screenshot" : "record";
        int defaultTimeout = mode == CaptureMode.Screenshot ? 180 : 1800;

        bool enabled = moduleEnabled && cfg.GetBool($"{sec}.enabled", true);
        bool copy = cfg.GetBool($"{sec}.copy_to_clipboard", true);
        int rawTimeout = cfg.Entries.ContainsKey($"{sec}.wait_timeout_s")
            ? cfg.GetInt($"{sec}.wait_timeout_s", defaultTimeout)
            : cfg.GetInt($"{sec}.wait_timeout_seconds", defaultTimeout);
        int maxTimeout = mode == CaptureMode.Screenshot ? 3600 : 86400;
        int minTimeout = mode == CaptureMode.Screenshot ? 5 : 30;
        int timeout = Math.Clamp(rawTimeout, minTimeout, maxTimeout);
        string extraDir = cfg.GetString($"{sec}.extra_directory", "").Trim();
        string template = cfg.GetString($"{sec}.name_template", "{mode}-{yyyyMMdd}-{HHmmss}-{guid8}");
        string afterAction = cfg.GetString($"{sec}.after_action", "none").Trim().ToLowerInvariant();
        if (afterAction is not ("none" or "open" or "reveal")) afterAction = "none";

        return new CaptureOptions(enabled, copy, timeout, extraDir, template, afterAction);
    }

    public string GetWatchDirectory(CaptureMode mode)
    {
        if (mode == CaptureMode.Screenshot)
            return GetKnownFolderPath(FolderScreenshots, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots"));
        return GetKnownFolderPath(FolderCaptures, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Captures"));
    }

    public static string RenderDestinationName(string template, CaptureMode mode, string sourceFilePath, DateTimeOffset? nowLocal = null)
    {
        DateTimeOffset ts = nowLocal ?? DateTimeOffset.Now;
        string ext = Path.GetExtension(sourceFilePath);
        string stem = Path.GetFileNameWithoutExtension(sourceFilePath);
        string modeToken = mode == CaptureMode.Screenshot ? "screenshot" : "record";

        string guid = Guid.NewGuid().ToString("N");
        string raw = string.IsNullOrWhiteSpace(template) ? "{mode}-{yyyyMMdd}-{HHmmss}-{guid8}" : template;
        raw = raw.Replace("{mode}", modeToken, StringComparison.OrdinalIgnoreCase)
                 .Replace("{name}", stem, StringComparison.OrdinalIgnoreCase)
                 .Replace("{yyyyMMdd-HHmmss}", ts.ToString("yyyyMMdd-HHmmss"), StringComparison.Ordinal)
                 .Replace("{yyyyMMdd}", ts.ToString("yyyyMMdd"), StringComparison.Ordinal)
                 .Replace("{HHmmss}", ts.ToString("HHmmss"), StringComparison.Ordinal)
                 .Replace("{guid8}", guid[..8], StringComparison.Ordinal)
                 .Replace("{guid}", guid, StringComparison.Ordinal);

        string safe = InvalidFileCharsRegex().Replace(raw, "_").Trim().Trim('.');
        if (string.IsNullOrEmpty(safe)) safe = $"{modeToken}-{ts:yyyyMMdd-HHmmss}";
        if (safe.Length > 120) safe = safe[..120];
        return safe + ext;
    }

    public async Task<CaptureOutcome> WatchAndProcessAsync(
        CaptureMode mode,
        string? overrideDirectory = null,
        CancellationToken ct = default,
        string? sessionId = null)
    {
        var opts = LoadOptions(mode);
        if (!opts.Enabled)
        {
            if (sessionId != null)
                WriteReceipt(mode, sessionId, "stopped", "module_disabled", "off", "off", null, null);
            return new CaptureOutcome("stopped", "module_disabled", "off", "off", null, null);
        }

        DateTime startUtc = DateTime.UtcNow;
        DateTime deadlineUtc = startUtc.AddSeconds(opts.WaitTimeoutSeconds);
        if (sessionId != null)
        {
            var session = ReadSessionIfActive(mode, sessionId);
            if (session == null)
                return new CaptureOutcome("stopped", "none", "not_attempted", "not_attempted", null, null);
            startUtc = session.Value.StartedUtc;
            deadlineUtc = session.Value.DeadlineUtc;
            opts = session.Value.Options;
        }

        bool needsProcessing = opts.CopyToClipboard || !string.IsNullOrWhiteSpace(opts.ExtraDirectory) || opts.AfterAction != "none";
        if (!needsProcessing)
        {
            if (sessionId != null)
                WriteReceipt(mode, sessionId, "processing_disabled", "none", "off", "off", null, null);
            return new CaptureOutcome("processing_disabled", "none", "off", "off", null, null);
        }

        string watchDir = overrideDirectory ?? GetWatchDirectory(mode);
        Directory.CreateDirectory(watchDir);

        string[] extensions = mode == CaptureMode.Screenshot
            ? [".png", ".jpg", ".jpeg"]
            : [".mp4", ".mov", ".mkv"];

        using var sessionWatchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? supersedeMonitor = null;
        if (sessionId != null)
        {
            supersedeMonitor = Task.Run(async () =>
            {
                while (!sessionWatchCts.IsCancellationRequested)
                {
                    await Task.Delay(350, sessionWatchCts.Token).ConfigureAwait(false);
                    if (!IsSessionStillCurrent(mode, sessionId))
                    {
                        sessionWatchCts.Cancel();
                        break;
                    }
                }
            }, CancellationToken.None);
        }

        string? found;
        try
        {
            found = await WaitForNewFileAsync(watchDir, extensions, startUtc, deadlineUtc, sessionWatchCts.Token);
        }
        finally
        {
            sessionWatchCts.Cancel();
            if (supersedeMonitor != null) { try { await supersedeMonitor; } catch { } }
        }

        if (found == null)
        {
            if (sessionId != null && !IsSessionStillCurrent(mode, sessionId))
                return new CaptureOutcome("stopped", "none", "not_attempted", "not_attempted", null, null);
            string st = ct.IsCancellationRequested ? "stopped" : "timeout";
            string rsn = ct.IsCancellationRequested ? "none" : "no_file";
            WriteReceipt(mode, sessionId, st, rsn, "not_attempted", "not_attempted", null, null);
            return new CaptureOutcome(st, rsn, "not_attempted", "not_attempted", null, null);
        }

        if (sessionId != null)
            WriteReceipt(mode, sessionId, "processing", "none", opts.CopyToClipboard ? "pending" : "off", string.IsNullOrWhiteSpace(opts.ExtraDirectory) ? "off" : "pending", found, null);

        int stableMs = mode == CaptureMode.Screenshot ? 80 : 500;
        int stableChecks = mode == CaptureMode.Screenshot ? 1 : 3;
        bool ready = await WaitForFileStableAsync(found, deadlineUtc, stableMs, stableChecks, ct);
        if (!ready)
        {
            string st = ct.IsCancellationRequested ? "stopped" : "timeout";
            string rsn = ct.IsCancellationRequested ? "none" : "file_not_ready";
            WriteReceipt(mode, sessionId, st, rsn, "not_attempted", "not_attempted", found, null);
            return new CaptureOutcome(st, rsn, "not_attempted", "not_attempted", found, null);
        }

        if (sessionId != null && !IsSessionStillCurrent(mode, sessionId))
            return new CaptureOutcome("stopped", "none", "not_attempted", "not_attempted", found, null);

        string extraStatus = "off";
        string? extraPath = null;
        if (!string.IsNullOrWhiteSpace(opts.ExtraDirectory))
        {
            try
            {
                extraPath = CopyToExtraDirectoryAtomic(found, opts.ExtraDirectory, opts.NameTemplate, mode);
                extraStatus = "success";
            }
            catch
            {
                extraStatus = "failed";
            }
        }

        string clipStatus = opts.CopyToClipboard ? "not_attempted" : "off";
        if (opts.CopyToClipboard)
        {
            clipStatus = TryCopyFileDropToClipboard(extraPath ?? found) ? "success" : "failed";
        }

        bool anyFailed = clipStatus == "failed" || extraStatus == "failed";
        bool anySuccess = clipStatus == "success" || extraStatus == "success";
        string state = !anyFailed ? "completed" : (anySuccess ? "partial" : "failed");

        if (state == "completed" && opts.AfterAction != "none")
        {
            string target = extraPath ?? found;
            if (opts.AfterAction == "open") ShellExplorerService.OpenWithShell(target);
            else if (opts.AfterAction == "reveal") ShellExplorerService.RevealInExplorer(target);
        }

        WriteReceipt(mode, sessionId, state, "none", clipStatus, extraStatus, found, extraPath);
        return new CaptureOutcome(state, "none", clipStatus, extraStatus, found, extraPath);
    }

    public static string CopyToExtraDirectoryAtomic(string sourcePath, string extraDirectory, string nameTemplate, CaptureMode mode)
    {
        Directory.CreateDirectory(extraDirectory);
        string desiredName = RenderDestinationName(nameTemplate, mode, sourcePath);
        string stem = Path.GetFileNameWithoutExtension(desiredName);
        string ext = Path.GetExtension(desiredName);

        for (int suffix = 0; suffix < 1000; suffix++)
        {
            string candidateName = suffix == 0 ? desiredName : $"{stem}-{suffix}{ext}";
            string destination = Path.Combine(extraDirectory, candidateName);
            string temp = destination + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.Copy(sourcePath, temp, overwrite: false);
                if (!File.Exists(destination))
                {
                    File.Move(temp, destination, overwrite: false);
                    return destination;
                }
            }
            catch (IOException) when (File.Exists(destination))
            {
                // Collision with existing file; try next unique suffix.
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
        throw new IOException("Unable to allocate unique capture destination filename.");
    }

    private static async Task<string?> WaitForNewFileAsync(
        string directory,
        string[] extensions,
        DateTime startUtc,
        DateTime deadlineUtc,
        CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(directory)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite
        };

        void HandlePath(string fullPath)
        {
            if (extensions.Any(e => fullPath.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                tcs.TrySetResult(fullPath);
        }

        watcher.Created += (_, e) => HandlePath(e.FullPath);
        watcher.Renamed += (_, e) => HandlePath(e.FullPath);
        watcher.EnableRaisingEvents = true;

        // Check files created in the small window between launch and watcher arming.
        try
        {
            var existing = Directory.EnumerateFiles(directory)
                .Where(f => extensions.Any(e => f.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                .Select(f => new FileInfo(f))
                .Where(fi => fi.CreationTimeUtc >= startUtc.AddSeconds(-1))
                .OrderByDescending(fi => fi.CreationTimeUtc)
                .FirstOrDefault();
            if (existing != null) return existing.FullName;
        }
        catch { }

        TimeSpan remaining = deadlineUtc - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(remaining);
        using var reg = cts.Token.Register(() => tcs.TrySetResult(null));
        return await tcs.Task;
    }

    private static async Task<bool> WaitForFileStableAsync(
        string path,
        DateTime deadlineUtc,
        int pollMs,
        int requiredStableChecks,
        CancellationToken ct)
    {
        long lastLen = -1;
        int stable = 0;
        while (DateTime.UtcNow < deadlineUtc && !ct.IsCancellationRequested)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                long len = fs.Length;
                if (len > 0 && len == lastLen)
                {
                    if (++stable >= requiredStableChecks) return true;
                }
                else
                {
                    lastLen = len;
                    stable = 0;
                }
            }
            catch (IOException)
            {
                stable = 0;
            }
            catch (UnauthorizedAccessException)
            {
                stable = 0;
            }
            await Task.Delay(pollMs, ct);
        }
        return false;
    }

    private (DateTime StartedUtc, DateTime DeadlineUtc, CaptureOptions Options)? ReadSessionIfActive(CaptureMode mode, string sessionId)
    {
        try
        {
            string path = Path.Combine(RepoLocator.GetStateDirectory(_repoRoot), $"capture-{mode.ToString().ToLowerInvariant()}.json");
            if (!File.Exists(path)) return null;
            string text = AtomicFile.ReadTextBounded(path, 16384);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("version", out var vEl) || vEl.GetInt32() != 1) return null;
            if (!root.TryGetProperty("id", out var idEl) || idEl.GetString() != sessionId) return null;
            if (!root.TryGetProperty("mode", out var mEl) || mEl.GetString() != mode.ToString()) return null;

            DateTime started = DateTimeOffset.Parse(root.GetProperty("startedUtc").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).UtcDateTime;
            DateTime deadline = DateTimeOffset.Parse(root.GetProperty("deadlineUtc").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).UtcDateTime;
            if (started > DateTime.UtcNow.AddSeconds(5) || deadline <= DateTime.UtcNow || deadline > started.AddSeconds(86400))
                return null;

            var o = root.GetProperty("options");
            bool copy = o.TryGetProperty("CopyToClipboard", out var cEl) && cEl.GetBoolean();
            string extraDir = o.TryGetProperty("ExtraDirectory", out var eEl) ? (eEl.GetString() ?? "") : "";
            string tmpl = o.TryGetProperty("NameTemplate", out var tEl) ? (tEl.GetString() ?? "{mode}-{yyyyMMdd}-{HHmmss}-{guid8}") : "{mode}-{yyyyMMdd}-{HHmmss}-{guid8}";
            string after = o.TryGetProperty("AfterAction", out var aEl) ? (aEl.GetString() ?? "none") : "none";
            int timeout = Math.Max(5, (int)(deadline - started).TotalSeconds);
            return (started, deadline, new CaptureOptions(true, copy, timeout, extraDir, tmpl, after));
        }
        catch
        {
            return null;
        }
    }

    private bool IsSessionStillCurrent(CaptureMode mode, string sessionId)
    {
        try
        {
            string path = Path.Combine(RepoLocator.GetStateDirectory(_repoRoot), $"capture-{mode.ToString().ToLowerInvariant()}.json");
            if (!File.Exists(path)) return false;
            string text = AtomicFile.ReadTextBounded(path, 16384);
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.TryGetProperty("id", out var idEl) && idEl.GetString() == sessionId;
        }
        catch
        {
            return false;
        }
    }

    private void WriteReceipt(CaptureMode mode, string? sessionId, string state, string reason, string clip, string extra, string? file, string? extraFile)
    {
        try
        {
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(_repoRoot.ToLowerInvariant()));
            string mutexName = @"Local\ToolboxCaptureCommit-" + Convert.ToHexString(digest);
            using var mutex = new Mutex(false, mutexName);
            bool owned = false;
            try
            {
                try { owned = mutex.WaitOne(2000); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned) return;

                if (sessionId != null && !IsSessionStillCurrent(mode, sessionId))
                    return;

                string name = mode == CaptureMode.Screenshot ? "capture-result-screenshot.json" : "capture-result-record.json";
                string receiptPath = Path.Combine(RepoLocator.GetStateDirectory(_repoRoot), name);
                string safeFile = file != null && file.Length <= 1024 && !file.Contains('\r') && !file.Contains('\n') ? file : "";
                string safeExtra = extraFile != null && extraFile.Length <= 1024 && !extraFile.Contains('\r') && !extraFile.Contains('\n') ? extraFile : "";
                var payload = new
                {
                    version = 1,
                    id = sessionId ?? Guid.NewGuid().ToString("N"),
                    mode = mode.ToString(),
                    state,
                    reason,
                    clipboard = clip,
                    extra_copy = extra,
                    updated_utc = DateTimeOffset.UtcNow.ToString("O"),
                    file_path = safeFile,
                    extra_path = safeExtra
                };
                AtomicFile.WriteTextAtomic(receiptPath, JsonSerializer.Serialize(payload));
            }
            finally
            {
                if (owned) mutex.ReleaseMutex();
            }
        }
        catch { }
    }

    public static bool TryCopyFileDropToClipboard(string filePath)
    {
        // CF_HDROP clipboard copy using pure Win32 (no System.Windows.Forms dependency)
        const uint CF_HDROP = 15;
        const uint GMEM_MOVEABLE = 0x0002;
        string full = Path.GetFullPath(filePath);
        byte[] pathBytes = System.Text.Encoding.Unicode.GetBytes(full + "\0\0");
        int dropFilesSize = 20;
        int total = dropFilesSize + pathBytes.Length;

        IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)total);
        if (hGlobal == IntPtr.Zero) return false;
        IntPtr ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero) { GlobalFree(hGlobal); return false; }

        try
        {
            // DROPFILES header: pFiles=20, pt=(0,0), fNC=0, fWide=1
            Marshal.WriteInt32(ptr, 0, dropFilesSize);
            Marshal.WriteInt32(ptr, 4, 0);
            Marshal.WriteInt32(ptr, 8, 0);
            Marshal.WriteInt32(ptr, 12, 0);
            Marshal.WriteInt32(ptr, 16, 1);
            Marshal.Copy(pathBytes, 0, IntPtr.Add(ptr, dropFilesSize), pathBytes.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        for (int i = 0; i < 6; i++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    EmptyClipboard();
                    if (SetClipboardData(CF_HDROP, hGlobal) != IntPtr.Zero)
                        return true;
                }
                finally
                {
                    CloseClipboard();
                }
            }
            Thread.Sleep(20);
        }
        GlobalFree(hGlobal);
        return false;
    }

    private static string GetKnownFolderPath(Guid folderId, string fallback)
    {
        int hr = SHGetKnownFolderPath(ref folderId, 0, IntPtr.Zero, out IntPtr pPath);
        if (hr != 0 || pPath == IntPtr.Zero) return fallback;
        try { return Marshal.PtrToStringUni(pPath) ?? fallback; }
        finally { Marshal.FreeCoTaskMem(pPath); }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalFree(IntPtr hMem);

    [GeneratedRegex(@"[\\/:*?""<>|\x00-\x1F]+")]
    private static partial Regex InvalidFileCharsRegex();
}
