using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Lat3ncyToolbox.Core.Audio;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Ocr;
using Lat3ncyToolbox.Core.Rgb;
using Lat3ncyToolbox.Core.Theme;
using Lat3ncyToolbox.Core.Translate;

namespace Lat3ncyToolbox.Core.Ops;

/// <summary>
/// Current-User SID protected Named Pipe RPC server hosted inside the resident `ImeHudWinUi.exe`.
/// Allows `toolbox-cli` or AHK scripts to execute fast operations without cold-starting separate workers.
/// </summary>
public sealed class ToolboxRpcServer : IDisposable
{
    private const int MaxMessageBytes = 256 * 1024;
    private readonly string _repoRoot;
    private readonly string _pipeName;
    private readonly Func<CancellationToken, Task<bool>>? _onThemeReload;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _concurrency = new(4, 4);
    private readonly Thread _thread;
    private bool _disposed;

    public string PipeName => _pipeName;

    public ToolboxRpcServer(
        string repoRoot,
        string? pipeNameOverride = null,
        Func<CancellationToken, Task<bool>>? onThemeReload = null)
    {
        _repoRoot = RepoLocator.CanonicalizePath(repoRoot);
        _pipeName = !string.IsNullOrWhiteSpace(pipeNameOverride)
            ? pipeNameOverride
            : GetDefaultPipeName(_repoRoot);
        _onThemeReload = onThemeReload;

        _thread = new Thread(RunLoop)
        {
            IsBackground = true,
            Name = "ToolboxRpcServer"
        };
        _thread.Start();
    }

    public static string GetDefaultPipeName(string repoRoot) =>
        $"Lat3ncyToolbox-Rpc-{RepoLocator.ComputeRepoHashHex(repoRoot, 16)}";

    private void RunLoop()
    {
        var security = new PipeSecurity();
        var userSid = WindowsIdentity.GetCurrent().User;
        if (userSid != null)
            security.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.FullControl, AccessControlType.Allow));

        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            bool slotAcquired = false;
            try
            {
                _concurrency.Wait(_cts.Token);
                slotAcquired = true;

                server = NamedPipeServerStreamAcl.Create(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 4096,
                    outBufferSize: 4096,
                    security);

                server.WaitForConnectionAsync(_cts.Token).GetAwaiter().GetResult();

                NamedPipeServerStream accepted = server;
                server = null;
                slotAcquired = false;
                _ = Task.Run(() => HandleClient(accepted));
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                if (slotAcquired) _concurrency.Release();
                if (_cts.IsCancellationRequested) break;
            }
            catch
            {
                server?.Dispose();
                if (slotAcquired) _concurrency.Release();
                if (!_cts.IsCancellationRequested)
                    Thread.Sleep(50);
            }
        }
    }

    private void HandleClient(NamedPipeServerStream server)
    {
        try
        {
            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            ioCts.CancelAfter(1500);

            string? requestLine = ReadBoundedLine(server, ioCts.Token);
            if (string.IsNullOrWhiteSpace(requestLine)) return;

            // Extend deadline for slow commands (audio A2DP renegotiation / cloud translation / OCR / wallpaper).
            int writeTimeoutMs = 1500;
            if (requestLine.Contains("\"audio-toggle\"", StringComparison.OrdinalIgnoreCase)
                || requestLine.Contains("\"audio-ensure-headset\"", StringComparison.OrdinalIgnoreCase))
                writeTimeoutMs = 45000;
            else if (requestLine.Contains("\"translate\"", StringComparison.OrdinalIgnoreCase))
                writeTimeoutMs = 20000;
            else if (requestLine.Contains("\"ocr-winrt\"", StringComparison.OrdinalIgnoreCase)
                || requestLine.Contains("\"theme-next-wallpaper\"", StringComparison.OrdinalIgnoreCase)
                || requestLine.Contains("\"theme-reload\"", StringComparison.OrdinalIgnoreCase))
                writeTimeoutMs = 15000;
            else if (requestLine.Contains("\"doctor\"", StringComparison.OrdinalIgnoreCase))
                writeTimeoutMs = 5000;

            using var respCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            respCts.CancelAfter(writeTimeoutMs);

            string response = DispatchJson(requestLine, respCts.Token);
            byte[] outBytes = Encoding.UTF8.GetBytes(response + "\n");
            server.WriteAsync(outBytes, 0, outBytes.Length, respCts.Token).GetAwaiter().GetResult();
            server.FlushAsync(respCts.Token).GetAwaiter().GetResult();
        }
        catch
        {
            // Ignore disconnected/timed-out clients without tearing down the listener.
        }
        finally
        {
            server.Dispose();
            if (!_disposed)
            {
                try { _concurrency.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private string DispatchJson(string line, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return JsonSerializer.Serialize(new { ok = false, error = "invalid_request" });

            string cmd = doc.RootElement.TryGetProperty("cmd", out var cEl) && cEl.ValueKind == JsonValueKind.String
                ? cEl.GetString()!.Trim().ToLowerInvariant()
                : "";
            string? arg = doc.RootElement.TryGetProperty("arg", out var aEl) && aEl.ValueKind == JsonValueKind.String
                ? aEl.GetString()
                : null;

            switch (cmd)
            {
                case "ping":
                    return JsonSerializer.Serialize(new { ok = true, pid = Environment.ProcessId, host = "ImeHudWinUi" });

                case "status":
                {
                    var wd = new WatchdogService(_repoRoot);
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        ahk = wd.IsAhkRunning() ? "running" : "not-running",
                        deployLease = wd.IsDeployLeaseHeld(),
                        powerPolicy = wd.CheckPowerPolicyHeartbeat()
                    });
                }

                case "scene-list":
                    return SceneProfileService.GetSnapshotJson(_repoRoot);

                case "scene-apply":
                    if (string.IsNullOrWhiteSpace(arg))
                        return JsonSerializer.Serialize(new { ok = false, error = "missing_scene" });
                    return SceneProfileService.ApplySceneJson(_repoRoot, arg);

                case "scene-restore":
                    return SceneProfileService.RestoreJson(_repoRoot);

                case "rdp-list":
                {
                    var (def, profiles) = RdpProfileService.LoadProfiles(_repoRoot);
                    return JsonSerializer.Serialize(new { ok = true, default_profile = def, profiles });
                }

                case "rdp-resolve":
                {
                    string? target = doc.RootElement.TryGetProperty("target", out var rtEl) && rtEl.ValueKind == JsonValueKind.String
                        ? rtEl.GetString()
                        : arg;
                    var (profile, resolvedPath) = RdpProfileService.ResolveProfile(_repoRoot, target);
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        status = "ok",
                        name = profile.Name,
                        rdp_file = profile.RdpFile,
                        full_path = resolvedPath,
                        title_match = profile.TitleMatch,
                        fullscreen = profile.Fullscreen,
                        clipboard_consent_timeout_ms = profile.ClipboardConsentTimeoutMs,
                        is_default = profile.IsDefault
                    });
                }

                case "ocr-winrt":
                {
                    string? image = doc.RootElement.TryGetProperty("image", out var imgEl) && imgEl.ValueKind == JsonValueKind.String
                        ? imgEl.GetString()
                        : arg;
                    if (string.IsNullOrWhiteSpace(image) || !File.Exists(image))
                        return JsonSerializer.Serialize(new { ok = false, error = "missing_image" });
                    string? lang = doc.RootElement.TryGetProperty("lang", out var lEl) && lEl.ValueKind == JsonValueKind.String
                        ? lEl.GetString()
                        : null;
                    string text = WindowsNativeOcrService.RecognizeImageFileAsync(image, lang).GetAwaiter().GetResult();
                    return JsonSerializer.Serialize(new { ok = true, text });
                }

                case "theme-next-wallpaper":
                {
                    var r = new ThemeSchedulerEngine(_repoRoot).NextWallpaperAsync(ct).GetAwaiter().GetResult();
                    return JsonSerializer.Serialize(new
                    {
                        ok = r.Ok,
                        wallpaperPath = r.WallpaperPath,
                        lockScreenSynced = r.LockScreenSynced,
                        error = r.Error
                    });
                }

                case "theme-reload":
                {
                    if (_onThemeReload != null)
                    {
                        bool ok = _onThemeReload(ct).GetAwaiter().GetResult();
                        return JsonSerializer.Serialize(new { ok, hosted = true });
                    }
                    var res = new ThemeSchedulerEngine(_repoRoot).ReconcileCurrentAsync(force: false, ct).GetAwaiter().GetResult();
                    return JsonSerializer.Serialize(new { ok = true, hosted = false, mode = res.Mode.ToString() });
                }

                case "doctor":
                    return ToolboxDoctorService.ToJson(ToolboxDoctorService.Run(_repoRoot, probeRpc: false));

                case "rgb-status":
                    return new RgbAmbientService(_repoRoot).GetStatusJson();

                case "rgb-toggle":
                {
                    var (lightsEnabled, flagPath) = RgbAmbientService.ToggleLights(_repoRoot);
                    return JsonSerializer.Serialize(new { ok = true, lightsEnabled, flagPath });
                }

                case "audio-get":
                {
                    var cur = new AudioSwitcherService(_repoRoot).ListDevices(1, out _).FirstOrDefault(d => d.IsDefault);
                    return JsonSerializer.Serialize(new { ok = true, current = cur?.Name ?? "" });
                }

                case "audio-toggle":
                {
                    var r = new AudioSwitcherService(_repoRoot).Toggle();
                    return JsonSerializer.Serialize(new { ok = r.Code is "SWITCHED" or "ONLY_ONE", code = r.Code, detail = r.Detail });
                }

                case "audio-ensure-headset":
                {
                    var r = new AudioSwitcherService(_repoRoot).EnsureHeadset();
                    return JsonSerializer.Serialize(new { ok = r.Code is "SWITCHED" or "ALREADY", code = r.Code, detail = r.Detail });
                }

                case "translate":
                {
                    string text = doc.RootElement.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String
                        ? tEl.GetString()!
                        : (arg ?? "");
                    string? src = doc.RootElement.TryGetProperty("source", out var sEl) && sEl.ValueKind == JsonValueKind.String
                        ? sEl.GetString()
                        : null;
                    string? tgt = doc.RootElement.TryGetProperty("target", out var tgEl) && tgEl.ValueKind == JsonValueKind.String
                        ? tgEl.GetString()
                        : null;
                    var outcome = new TranslationEngine(_repoRoot).TranslateAsync(text, src, tgt, ct).GetAwaiter().GetResult();
                    return JsonSerializer.Serialize(outcome);
                }

                default:
                    return JsonSerializer.Serialize(new { ok = false, error = "unknown_command" });
            }
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.GetType().Name, detail = ex.Message });
        }
    }

    private static string? ReadBoundedLine(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] single = new byte[1024];
        while (ms.Length < MaxMessageBytes)
        {
            int n = stream.ReadAsync(single, 0, single.Length, ct).GetAwaiter().GetResult();
            if (n <= 0) break;
            int nl = Array.IndexOf(single, (byte)'\n', 0, n);
            if (nl >= 0)
            {
                ms.Write(single, 0, nl);
                break;
            }
            ms.Write(single, 0, n);
        }
        return ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.ToArray()).Trim();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _thread.Join(1000); } catch { }
        _concurrency.Dispose();
        _cts.Dispose();
    }
}

public static class ToolboxRpcClient
{
    public static (bool Connected, string? ResponseJson) TryCall(
        string repoRoot,
        string cmd,
        string? arg = null,
        int timeoutMs = 200,
        string? pipeNameOverride = null) =>
        TryCallPayload(repoRoot, new { cmd, arg }, timeoutMs, Math.Max(500, timeoutMs * 2), pipeNameOverride);

    public static (bool Connected, string? ResponseJson) TryCallPayload(
        string repoRoot,
        object payload,
        int connectTimeoutMs = 150,
        int readTimeoutMs = 1500,
        string? pipeNameOverride = null)
    {
        string pipeName = !string.IsNullOrWhiteSpace(pipeNameOverride)
            ? pipeNameOverride
            : ToolboxRpcServer.GetDefaultPipeName(RepoLocator.CanonicalizePath(repoRoot));
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            client.Connect(connectTimeoutMs);

            string json = JsonSerializer.Serialize(payload) + "\n";
            byte[] outBytes = Encoding.UTF8.GetBytes(json);
            using var cts = new CancellationTokenSource(Math.Max(readTimeoutMs, connectTimeoutMs));
            client.WriteAsync(outBytes, 0, outBytes.Length, cts.Token).GetAwaiter().GetResult();
            client.FlushAsync(cts.Token).GetAwaiter().GetResult();

            using var reader = new StreamReader(client, Encoding.UTF8);
            string? line = reader.ReadLineAsync(cts.Token).GetAwaiter().GetResult();
            return (true, line);
        }
        catch
        {
            return (false, null);
        }
    }
}
