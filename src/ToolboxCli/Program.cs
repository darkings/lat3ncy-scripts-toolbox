using System.Text;
using System.Text.Json;
using Lat3ncyToolbox.Core.Audio;
using Lat3ncyToolbox.Core.Capture;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Ocr;
using Lat3ncyToolbox.Core.Ops;
using Lat3ncyToolbox.Core.Rgb;
using Lat3ncyToolbox.Core.SystemInfra;
using Lat3ncyToolbox.Core.Theme;
using Lat3ncyToolbox.Core.Translate;

namespace Lat3ncyToolbox.Cli;

/// <summary>
/// Unified .NET 10 CLI replacing scattered PowerShell scripts for audio, theme, capture,
/// toast, clipboard image save, translate, native WinRT OCR, credentials, and watchdog.
/// </summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        string repo = GetOption(args, "--repo") ?? RepoLocator.FindRepositoryRoot() ?? Environment.CurrentDirectory;
        string command = args[0].ToLowerInvariant();
        string[] sub = args.Skip(1).ToArray();

        try
        {
            return command switch
            {
                "audio" => HandleAudio(repo, sub),
                "theme" => await HandleThemeAsync(repo, sub),
                "capture" => await HandleCaptureAsync(repo, sub),
                "toast" => HandleToast(sub),
                "clipboard-save-image" => await HandleClipboardSaveImageAsync(sub),
                "translate" => await HandleTranslateAsync(repo, sub),
                "ai-vision" => await HandleAiVisionAsync(repo, sub),
                "ocr-winrt" => await HandleOcrWinRtAsync(repo, sub),
                "ocr-tiered" => await HandleOcrTieredAsync(repo, sub),
                "credentials" => HandleCredentials(repo, sub),
                "scene" => HandleScene(repo, sub),
                "rdp" => HandleRdp(repo, sub),
                "rgb" => HandleRgb(repo, sub),
                "doctor" => HandleDoctor(repo, sub),
                "rpc-ping" => HandleRpcPing(repo),
                "watchdog" => new WatchdogService(repo).RunWatchdogCycle(),
                "start" => new WatchdogService(repo).StartAhk() ? 0 : 1,
                "status" => HandleStatus(repo),
                "reveal" => sub.Length > 0 && ShellExplorerService.RevealInExplorer(sub[0]) ? 0 : 1,
                "open" => sub.Length > 0 && ShellExplorerService.OpenWithShell(sub[0]) ? 0 : 1,
                _ => UnknownCommand(command)
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR|{ex.GetType().Name}|{ex.Message}");
            return 1;
        }
    }

    private static int HandleAudio(string repo, string[] args)
    {
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        if (!noRpc && !args.Contains("--list"))
        {
            if (args.Contains("--get"))
            {
                var (ok, json) = ToolboxRpcClient.TryCall(repo, "audio-get", timeoutMs: 150);
                if (ok && !string.IsNullOrWhiteSpace(json))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                        {
                            string name = doc.RootElement.TryGetProperty("current", out var curEl) ? curEl.GetString() ?? "" : "";
                            Console.WriteLine(!string.IsNullOrEmpty(name) ? $"CURRENT|{name}" : "NO_DEFAULT");
                            return 0;
                        }
                    }
                    catch { }
                }
            }
            else
            {
                string rpcCmd = args.Contains("--ensure-headset") ? "audio-ensure-headset" : "audio-toggle";
                var (ok, json) = ToolboxRpcClient.TryCallPayload(repo, new { cmd = rpcCmd }, connectTimeoutMs: 150, readTimeoutMs: 45000);
                if (ok && !string.IsNullOrWhiteSpace(json))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("code", out var cEl) && cEl.ValueKind == JsonValueKind.String)
                        {
                            string code = cEl.GetString() ?? "";
                            string detail = doc.RootElement.TryGetProperty("detail", out var dEl) ? dEl.GetString() ?? "" : "";
                            Console.WriteLine($"{code}|{detail}");
                            return doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True ? 0 : 1;
                        }
                    }
                    catch { }
                }
            }
        }

        var svc = new AudioSwitcherService(repo);
        if (args.Contains("--list"))
        {
            foreach (var d in svc.ListDevices(1, out _))
                Console.WriteLine($"{(d.IsDefault ? "*" : " ")}|{d.Name}|{d.Id}");
            return 0;
        }
        if (args.Contains("--get"))
        {
            var cur = svc.ListDevices(1, out _).FirstOrDefault(d => d.IsDefault);
            Console.WriteLine(cur != null ? $"CURRENT|{cur.Name}" : "NO_DEFAULT");
            return 0;
        }
        if (args.Contains("--ensure-headset"))
        {
            var r = svc.EnsureHeadset();
            Console.WriteLine($"{r.Code}|{r.Detail}");
            return r.Code is "SWITCHED" or "ALREADY" ? 0 : 1;
        }

        var toggle = svc.Toggle();
        Console.WriteLine($"{toggle.Code}|{toggle.Detail}");
        return toggle.Code is "SWITCHED" or "ONLY_ONE" ? 0 : 1;
    }

    private static async Task<int> HandleThemeAsync(string repo, string[] args)
    {
        var engine = new ThemeSchedulerEngine(repo);
        string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "apply";
        bool force = args.Contains("--force");

        switch (sub)
        {
            case "light":
            {
                var r = await engine.ApplyModeAsync(ThemeMode.Light, force);
                Console.WriteLine(JsonSerializer.Serialize(r));
                return r.Applied ? 0 : 1;
            }
            case "dark":
            {
                var r = await engine.ApplyModeAsync(ThemeMode.Dark, force);
                Console.WriteLine(JsonSerializer.Serialize(r));
                return r.Applied ? 0 : 1;
            }
            case "apply":
            {
                var r = await engine.ReconcileCurrentAsync(force);
                Console.WriteLine(JsonSerializer.Serialize(r));
                return r.Applied ? 0 : 1;
            }
            case "cursors":
            {
                bool ok = await engine.ApplyCursorsForCurrentModeAsync();
                Console.WriteLine(ok ? "OK|cursors" : "SKIP|cursors");
                return ok ? 0 : 1;
            }
            case "next-wallpaper":
            {
                bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
                if (!noRpc)
                {
                    var (connected, rpcJson) = ToolboxRpcClient.TryCallPayload(
                        repo,
                        new { cmd = "theme-next-wallpaper" },
                        connectTimeoutMs: 150,
                        readTimeoutMs: 15000);
                    if (connected && !string.IsNullOrWhiteSpace(rpcJson))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(rpcJson);
                            bool rpcOk = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                            string? wp = doc.RootElement.TryGetProperty("wallpaperPath", out var wpEl) && wpEl.ValueKind == JsonValueKind.String ? wpEl.GetString() : null;
                            bool lockOk = doc.RootElement.TryGetProperty("lockScreenSynced", out var lsEl) && lsEl.ValueKind == JsonValueKind.True;
                            string? err = doc.RootElement.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String ? eEl.GetString() : null;
                            if (rpcOk)
                            {
                                string file = Path.GetFileName(wp ?? "");
                                if (!lockOk)
                                    ToastService.Show("壁纸已切换（锁屏同步失败）", $"{file}: {err}");
                                Console.WriteLine($"OK|{wp}|lock={lockOk}");
                                return 0;
                            }
                            ToastService.Show("切换壁纸失败", err ?? "unknown");
                            Console.WriteLine($"ERROR|{err}");
                            return 1;
                        }
                        catch { }
                    }
                }
                var r = await engine.NextWallpaperAsync();
                if (r.Ok)
                {
                    string file = Path.GetFileName(r.WallpaperPath ?? "");
                    if (!r.LockScreenSynced)
                        ToastService.Show("壁纸已切换（锁屏同步失败）", $"{file}: {r.Error}");
                    Console.WriteLine($"OK|{r.WallpaperPath}|lock={r.LockScreenSynced}");
                    return 0;
                }
                ToastService.Show("切换壁纸失败", r.Error ?? "unknown");
                Console.WriteLine($"ERROR|{r.Error}");
                return 1;
            }
            case "reload":
            {
                bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
                if (!noRpc)
                {
                    var (connected, rpcJson) = ToolboxRpcClient.TryCallPayload(
                        repo,
                        new { cmd = "theme-reload" },
                        connectTimeoutMs: 250,
                        readTimeoutMs: 15000);
                    if (connected && !string.IsNullOrWhiteSpace(rpcJson))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(rpcJson);
                            bool rpcOk = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                            if (rpcOk)
                            {
                                bool hosted = doc.RootElement.TryGetProperty("hosted", out var hEl) && hEl.ValueKind == JsonValueKind.True;
                                Console.WriteLine($"OK|theme-reload|hosted={hosted}");
                                return 0;
                            }
                        }
                        catch { }
                    }
                }
                var r = await engine.ReconcileCurrentAsync(force: false);
                Console.WriteLine($"OK|theme-reload|fallback|mode={r.Mode}");
                return 0;
            }
            case "status":
            {
                var (today, tomorrow) = await engine.ComputeSchedulePairAsync(DateTimeOffset.Now);
                var desired = SunScheduleCalculator.GetDesiredMode(DateTimeOffset.Now, today);
                var next = SunScheduleCalculator.GetNextTransitionUtc(DateTimeOffset.Now, today, tomorrow);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    enabled = engine.IsEnabled(),
                    desired = desired.ToString(),
                    source = today.Source,
                    sunrise = today.SunriseLocal.ToString("HH:mm"),
                    sunset = today.SunsetLocal.ToString("HH:mm"),
                    nextTransitionUtc = next.ToString("O")
                }));
                return 0;
            }
            default:
                return UnknownCommand("theme " + sub);
        }
    }

    private static async Task<int> HandleCaptureAsync(string repo, string[] args)
    {
        var svc = new CaptureService(repo);
        string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "watch";
        string modeArg = GetOption(args, "--mode") ?? "screenshot";
        var mode = modeArg.Equals("record", StringComparison.OrdinalIgnoreCase) ? CaptureMode.Record : CaptureMode.Screenshot;

        if (sub == "watch")
        {
            string? dir = GetOption(args, "--dir");
            string? sessionId = GetOption(args, "--session-id");
            var outcome = await svc.WatchAndProcessAsync(mode, dir, sessionId: sessionId);
            Console.WriteLine(JsonSerializer.Serialize(outcome));
            return outcome.State is "completed" or "partial" or "processing_disabled" or "stopped" ? 0 : 1;
        }
        if (sub == "copy" && args.Length >= 2)
        {
            string target = GetOption(args, "--path") ?? args[1];
            return CaptureService.TryCopyFileDropToClipboard(target) ? 0 : 1;
        }
        return UnknownCommand("capture " + sub);
    }

    private static int HandleToast(string[] args)
    {
        string title = GetOption(args, "--title") ?? (args.Length > 0 ? args[0] : "Toolbox");
        string message = GetOption(args, "--message") ?? (args.Length > 1 ? args[1] : "");
        bool sound = args.Contains("--sound");
        return ToastService.Show(title, message, silent: !sound) ? 0 : 1;
    }

    private static async Task<int> HandleClipboardSaveImageAsync(string[] args)
    {
        string? outPath = GetOption(args, "--out") ?? (args.Length > 0 ? args[0] : null);
        if (string.IsNullOrWhiteSpace(outPath)) return 2;
        bool saved = await ClipboardImageService.SaveImageAsync(outPath);
        Console.WriteLine(saved ? $"OK|{outPath}" : "NO_IMAGE");
        return saved ? 0 : 1;
    }

    private static async Task<int> HandleTranslateAsync(string repo, string[] args)
    {
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        string? text = GetOption(args, "--text");
        string? inputFile = GetOption(args, "--input-file");
        if (string.IsNullOrEmpty(text) && !string.IsNullOrEmpty(inputFile) && File.Exists(inputFile))
            text = AtomicFile.ReadTextBounded(inputFile, 256 * 1024);
        if (string.IsNullOrEmpty(text) && Console.IsInputRedirected)
            text = await Console.In.ReadToEndAsync();

        string? src = GetOption(args, "--source") ?? GetOption(args, "--source-language");
        string? tgt = GetOption(args, "--target") ?? GetOption(args, "--target-language");
        string? outputFile = GetOption(args, "--output-file");
        string? requestId = GetOption(args, "--request-id");
        string? resumeFile = GetOption(args, "--resume-file");
        string? traceFile = GetOption(args, "--trace-file");
        if (!string.IsNullOrWhiteSpace(traceFile) && !string.IsNullOrWhiteSpace(inputFile))
        {
            try
            {
                if (string.Equals(Path.GetFullPath(traceFile), Path.GetFullPath(inputFile), StringComparison.OrdinalIgnoreCase))
                    traceFile = null;
            }
            catch { traceFile = null; }
        }
        _ = GetOption(args, "--config"); // accepted for CLI compatibility with translate.py

        string effectiveText = text ?? "";
        TranslationOutcome? outcome = null;

        // Fast-path through resident Named Pipe RPC for short non-checkpointed requests.
        if (!noRpc && string.IsNullOrWhiteSpace(resumeFile) && string.IsNullOrWhiteSpace(traceFile) && effectiveText.Length <= 1800)
        {
            var (connected, rpcJson) = ToolboxRpcClient.TryCallPayload(
                repo,
                new { cmd = "translate", text = effectiveText, source = src, target = tgt },
                connectTimeoutMs: 150,
                readTimeoutMs: 15000);
            if (connected && !string.IsNullOrWhiteSpace(rpcJson))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<TranslationOutcome>(rpcJson);
                    if (parsed != null && !string.IsNullOrWhiteSpace(parsed.Engine))
                        outcome = parsed;
                }
                catch { }
            }
        }

        if (outcome == null)
        {
            var engine = new TranslationEngine(repo);
            outcome = !string.IsNullOrWhiteSpace(resumeFile) || !string.IsNullOrWhiteSpace(requestId) || !string.IsNullOrWhiteSpace(traceFile) || effectiveText.Length > 1800
                ? await engine.TranslateWithProgressAsync(effectiveText, src, tgt, resumeFile, outputFile, requestId, traceFilePath: traceFile)
                : await engine.TranslateAsync(effectiveText, src, tgt);
        }

        if (!string.IsNullOrWhiteSpace(outputFile))
        {
            var sb = new StringBuilder();
            sb.Append("version=1\n");
            if (!string.IsNullOrWhiteSpace(requestId))
                sb.Append($"request_id={requestId}\n");

            string status = outcome.Ok ? "ok" : (outcome.Partial ? "partial" : "error");
            sb.Append($"status={status}\n");
            sb.Append($"engine={outcome.Engine}\n");
            if (!string.IsNullOrEmpty(outcome.FallbackFrom))
            {
                sb.Append($"preferred_engine={outcome.FallbackFrom}\n");
                sb.Append($"fallback={outcome.FallbackFrom}\n");
                sb.Append($"fallback_reason={outcome.FallbackReason ?? "network"}\n");
            }
            else
            {
                sb.Append("fallback=none\n");
            }
            sb.Append($"source={outcome.SourceLang}\n");
            sb.Append($"target={outcome.TargetLang}\n");
            sb.Append($"cached={(outcome.Cached ? 1 : 0)}\n");
            sb.Append($"total={outcome.TotalSegments}\n");
            sb.Append($"completed={outcome.CompletedSegments}\n");
            sb.Append($"failed={outcome.FailedSegments}\n");
            sb.Append($"resumed={outcome.ResumedSegments}\n");
            if (!outcome.Ok)
            {
                sb.Append($"code={outcome.ErrorCode ?? "internal"}\n");
                sb.Append($"message={outcome.ErrorMessage ?? "翻译失败"}\n");
                sb.Append($"detail={outcome.ErrorMessage ?? ""}\n");
            }
            sb.Append($"text={outcome.Text}");
            AtomicFile.WriteTextAtomic(outputFile, sb.ToString());
            return 0;
        }
        Console.WriteLine(JsonSerializer.Serialize(outcome));
        return outcome.Ok ? 0 : 1;
    }

    private static async Task<int> HandleAiVisionAsync(string repo, string[] args)
    {
        string? imagePath = GetOption(args, "--image") ?? (args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0] : null);
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            Console.Error.WriteLine("ERROR|missing_image");
            return 2;
        }
        string prompt = GetOption(args, "--prompt") ?? "";
        string ext = Path.GetExtension(imagePath).ToLowerInvariant();
        string mime = ext switch { ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", _ => "image/png" };
        byte[] bytes = await File.ReadAllBytesAsync(imagePath);

        var engine = new TranslationEngine(repo);
        int written = 0;
        var (ok, text) = await engine.AnalyzeImageStreamAsync(bytes, mime, prompt, partial =>
        {
            if (partial.Length > written)
            {
                Console.Write(partial[written..]);
                written = partial.Length;
            }
            return Task.CompletedTask;
        });
        if (!ok)
        {
            Console.Error.WriteLine($"ERROR|{text}");
            return 1;
        }
        if (written < text.Length) Console.Write(text[written..]);
        Console.WriteLine();
        return 0;
    }

    private static async Task<int> HandleOcrWinRtAsync(string repo, string[] args)
    {
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        string? file = GetOption(args, "--image") ?? args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(file)) return 2;
        string? lang = GetOption(args, "--lang");
        if (!noRpc && File.Exists(file))
        {
            var (connected, rpcJson) = ToolboxRpcClient.TryCallPayload(
                repo,
                new { cmd = "ocr-winrt", image = file, lang },
                connectTimeoutMs: 150,
                readTimeoutMs: 15000);
            if (connected && !string.IsNullOrWhiteSpace(rpcJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rpcJson);
                    if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True
                        && doc.RootElement.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                    {
                        Console.WriteLine(tEl.GetString() ?? "");
                        return 0;
                    }
                }
                catch { }
            }
        }
        string text = await WindowsNativeOcrService.RecognizeImageFileAsync(file, lang);
        Console.WriteLine(text);
        return 0;
    }

    private static async Task<int> HandleOcrTieredAsync(string repo, string[] args)
    {
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        string? file = GetOption(args, "--image") ?? args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) return 2;
        string? lang = GetOption(args, "--lang");
        bool fallbackRapid = args.Contains("--fallback-rapidocr", StringComparer.OrdinalIgnoreCase);
        bool winRtTried = false;

        if (!noRpc)
        {
            var rpcSw = System.Diagnostics.Stopwatch.StartNew();
            var (connected, rpcJson) = ToolboxRpcClient.TryCallPayload(
                repo,
                new { cmd = "ocr-winrt", image = file, lang },
                connectTimeoutMs: 150,
                readTimeoutMs: 10000);
            rpcSw.Stop();
            if (connected && !string.IsNullOrWhiteSpace(rpcJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rpcJson);
                    if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True
                        && doc.RootElement.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                    {
                        string rpcText = tEl.GetString() ?? "";
                        winRtTried = true;
                        if (!string.IsNullOrWhiteSpace(rpcText) || !fallbackRapid)
                        {
                            Console.WriteLine(JsonSerializer.Serialize(new { ok = !string.IsNullOrWhiteSpace(rpcText), engine = "winrt", viaRpc = true, elapsedMs = rpcSw.ElapsedMilliseconds, text = rpcText }));
                            return string.IsNullOrWhiteSpace(rpcText) ? 1 : 0;
                        }
                    }
                }
                catch { }
            }
        }

        if (!winRtTried)
        {
            try
            {
                byte[] bytes = await File.ReadAllBytesAsync(file);
                var (text, lines, elapsedMs) = await WindowsNativeOcrService.RecognizeWithMetricsAsync(bytes, lang);
                if (!string.IsNullOrWhiteSpace(text) || !fallbackRapid)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = !string.IsNullOrWhiteSpace(text), engine = "winrt", lines, elapsedMs, text }));
                    return string.IsNullOrWhiteSpace(text) ? 1 : 0;
                }
            }
            catch when (fallbackRapid)
            {
                // Fall through to RapidOCR
            }
        }

        string ocrDir = Path.Combine(repo, "tools", "raycast-scripts", "ocr");
        string ocrScript = Path.Combine(ocrDir, "ocr.py");
        string ocrHost = Path.Combine(ocrDir, "ocr_host.py");
        string pyvenvCfg = Path.Combine(ocrDir, ".venv314", "pyvenv.cfg");
        string venvPy = Path.Combine(ocrDir, ".venv314", "Scripts", "python.exe");
        string pythonExe = File.Exists(venvPy) ? venvPy : "python.exe";
        string launchArgs = $"\"{ocrScript}\" --image \"{file}\" --stdout";

        // Prefer the matching Python 3.14 base host (-I -S ocr_host.py) when declared in pyvenv.cfg.
        if (File.Exists(ocrHost) && File.Exists(pyvenvCfg))
        {
            string? homeDir = null;
            bool is314 = false;
            foreach (string rawLine in File.ReadLines(pyvenvCfg))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("home", StringComparison.OrdinalIgnoreCase) && line.Contains('='))
                    homeDir = line[(line.IndexOf('=') + 1)..].Trim();
                else if ((line.StartsWith("version_info", StringComparison.OrdinalIgnoreCase) || line.StartsWith("version", StringComparison.OrdinalIgnoreCase))
                    && line.Contains('='))
                {
                    string v = line[(line.IndexOf('=') + 1)..].Trim();
                    if (v.StartsWith("3.14", StringComparison.Ordinal))
                        is314 = true;
                }
            }
            if (is314 && !string.IsNullOrEmpty(homeDir))
            {
                string basePy = Path.Combine(homeDir, "python.exe");
                if (File.Exists(basePy))
                {
                    pythonExe = basePy;
                    launchArgs = $"-I -S \"{ocrHost}\" --image \"{file}\" --stdout";
                }
            }
        }

        if (!File.Exists(ocrScript))
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, engine = "rapidocr", error = "ocr_script_missing" }));
            return 1;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = pythonExe,
            Arguments = launchArgs,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        using var proc = System.Diagnostics.Process.Start(psi);
        if (proc == null)
            return 1;
        string stdout = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();
        sw.Stop();
        Console.WriteLine(JsonSerializer.Serialize(new { ok = proc.ExitCode == 0, engine = "rapidocr", elapsedMs = sw.ElapsedMilliseconds, text = stdout.Trim() }));
        return proc.ExitCode;
    }

    private static int HandleCredentials(string repo, string[] args)
    {
        if (args.Length == 0) return 2;
        string action = args[0].ToLowerInvariant();
        string? vaultOverride = GetOption(args, "--vault");
        if (action == "list")
        {
            var keys = CredentialStore.LoadAll(vaultOverride).Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
            Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", keys }));
            return 0;
        }
        if (action == "set" && args.Length >= 2)
        {
            string key = args[1];
            string value = Console.In.ReadToEnd().Trim();
            CredentialStore.SetSecret(key, value, vaultOverride);
            Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", key }));
            return 0;
        }
        if (action == "clear" && args.Length >= 2)
        {
            CredentialStore.SetSecret(args[1], "", vaultOverride);
            Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", key = args[1] }));
            return 0;
        }
        if (action == "migrate")
        {
            bool clearPlaintext = args.Contains("--clear-plaintext", StringComparer.OrdinalIgnoreCase);
            string cfgPath = Path.Combine(repo, "tools", "translate", "config.toml");
            if (!File.Exists(cfgPath))
            {
                Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", migrated = Array.Empty<string>(), clearedPlaintext = false }));
                return 0;
            }
            string[] candidateKeys =
            [
                "tencent.secret_id",
                "tencent.secret_key",
                "aliyun.access_key_id",
                "aliyun.access_key_secret",
                "openai.api_key"
            ];
            var doc = TomlDocumentStore.LoadFile(cfgPath);
            var existing = CredentialStore.LoadAll(vaultOverride);
            var migrated = new List<string>();
            var clears = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (string key in candidateKeys)
            {
                string val = doc.GetString(key, "").Trim();
                if (string.IsNullOrEmpty(val)) continue;
                existing[key] = val;
                migrated.Add(key);
                clears[key] = "";
            }
            bool cleared = false;
            if (migrated.Count > 0)
            {
                CredentialStore.SaveAll(existing, vaultOverride);
                if (clearPlaintext)
                {
                    byte[] updated = TomlDocumentStore.RenderUpdates(doc.RawBytes, clears);
                    AtomicFile.WriteBytesAtomic(cfgPath, updated);
                    cleared = true;
                }
            }
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = "ok",
                migrated,
                clearedPlaintext = cleared,
                vaultPath = vaultOverride ?? CredentialStore.GetVaultPath()
            }));
            return 0;
        }
        return 2;
    }

    private static int HandleScene(string repo, string[] args)
    {
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        string action = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "list";
        if (action == "list")
        {
            if (!noRpc)
            {
                var (ok, json) = ToolboxRpcClient.TryCall(repo, "scene-list", timeoutMs: 150);
                if (ok && !string.IsNullOrWhiteSpace(json)) { Console.WriteLine(json); return 0; }
            }
            Console.WriteLine(SceneProfileService.GetSnapshotJson(repo));
            return 0;
        }
        if (action == "apply" && args.Length >= 2)
        {
            string target = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ElementAtOrDefault(1) ?? args[1];
            if (!noRpc)
            {
                var (ok, json) = ToolboxRpcClient.TryCall(repo, "scene-apply", target, timeoutMs: 150);
                if (ok && !string.IsNullOrWhiteSpace(json)) { Console.WriteLine(json); return 0; }
            }
            Console.WriteLine(SceneProfileService.ApplySceneJson(repo, target));
            return 0;
        }
        if (action == "restore")
        {
            if (!noRpc)
            {
                var (ok, json) = ToolboxRpcClient.TryCall(repo, "scene-restore", timeoutMs: 150);
                if (ok && !string.IsNullOrWhiteSpace(json)) { Console.WriteLine(json); return 0; }
            }
            Console.WriteLine(SceneProfileService.RestoreJson(repo));
            return 0;
        }
        return 2;
    }

    private static int HandleRdp(string repo, string[] args)
    {
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        string action = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "list";
        if (action == "list")
        {
            if (!noRpc)
            {
                var (connected, rpcJson) = ToolboxRpcClient.TryCall(repo, "rdp-list", timeoutMs: 150);
                if (connected && !string.IsNullOrWhiteSpace(rpcJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(rpcJson);
                        if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                        {
                            Console.WriteLine(JsonSerializer.Serialize(new
                            {
                                status = "ok",
                                default_profile = doc.RootElement.GetProperty("default_profile"),
                                profiles = doc.RootElement.GetProperty("profiles")
                            }));
                            return 0;
                        }
                    }
                    catch { }
                }
            }
            var (def, profiles) = RdpProfileService.LoadProfiles(repo);
            Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", default_profile = def, profiles }));
            return 0;
        }
        if (action == "resolve")
        {
            string? target = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ElementAtOrDefault(1);
            if (!noRpc)
            {
                var (connected, rpcJson) = ToolboxRpcClient.TryCallPayload(
                    repo,
                    new { cmd = "rdp-resolve", target },
                    connectTimeoutMs: 150,
                    readTimeoutMs: 1500);
                if (connected && !string.IsNullOrWhiteSpace(rpcJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(rpcJson);
                        if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                        {
                            Console.WriteLine(rpcJson);
                            return 0;
                        }
                    }
                    catch { }
                }
            }
            var (profile, resolvedPath) = RdpProfileService.ResolveProfile(repo, target);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = "ok",
                name = profile.Name,
                rdp_file = profile.RdpFile,
                full_path = resolvedPath,
                title_match = profile.TitleMatch,
                fullscreen = profile.Fullscreen,
                clipboard_consent_timeout_ms = profile.ClipboardConsentTimeoutMs,
                is_default = profile.IsDefault
            }));
            return 0;
        }
        if (action == "connect")
        {
            string? target = args.Length >= 2 ? args[1] : null;
            bool ok = RdpProfileService.LaunchProfile(repo, target, out string detail);
            Console.WriteLine(JsonSerializer.Serialize(new { status = ok ? "ok" : "error", detail }));
            return ok ? 0 : 1;
        }
        if (action == "add")
        {
            string? name = GetOption(args, "--name");
            string? file = GetOption(args, "--file");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(file))
                return 2;
            string? title = GetOption(args, "--title");
            bool fullscreen = !string.Equals(GetOption(args, "--fullscreen"), "false", StringComparison.OrdinalIgnoreCase);
            bool setDefault = args.Contains("--default", StringComparer.OrdinalIgnoreCase);
            RdpProfileService.SaveProfile(repo, name, file, title, fullscreen, 2000, setDefault);
            Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", name = name.Trim().ToLowerInvariant() }));
            return 0;
        }
        if (action == "remove" && args.Length >= 2)
        {
            bool removed = RdpProfileService.DeleteProfile(repo, args[1]);
            Console.WriteLine(JsonSerializer.Serialize(new { status = removed ? "ok" : "not_found", name = args[1] }));
            return removed ? 0 : 1;
        }
        return 2;
    }

    private static int HandleRgb(string repo, string[] args)
    {
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        string action = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "status";
        var svc = new RgbAmbientService(repo);
        switch (action)
        {
            case "status":
            {
                if (!noRpc)
                {
                    var (connected, rpcJson) = ToolboxRpcClient.TryCall(repo, "rgb-status", timeoutMs: 150);
                    if (connected && !string.IsNullOrWhiteSpace(rpcJson))
                    {
                        Console.WriteLine(rpcJson);
                        return 0;
                    }
                }
                Console.WriteLine(svc.GetStatusJson());
                return 0;
            }
            case "toggle":
            {
                if (!noRpc)
                {
                    var (connected, rpcJson) = ToolboxRpcClient.TryCall(repo, "rgb-toggle", timeoutMs: 150);
                    if (connected && !string.IsNullOrWhiteSpace(rpcJson))
                    {
                        Console.WriteLine(rpcJson);
                        return 0;
                    }
                }
                var (lightsEnabled, flagPath) = RgbAmbientService.ToggleLights(repo);
                Console.WriteLine(JsonSerializer.Serialize(new { ok = true, lightsEnabled, flagPath }));
                return 0;
            }
            case "devices":
                Console.WriteLine(svc.ListDevicesJson());
                return 0;
            case "inspect":
            {
                bool liveOnly = args.Contains("--live", StringComparer.OrdinalIgnoreCase);
                string? backend = GetOption(args, "--backend");
                Console.WriteLine(svc.InspectJson(liveOnly: liveOnly, backendOverride: backend));
                return 0;
            }
            case "bench":
            {
                int frames = int.TryParse(GetOption(args, "--frames"), out int f) ? f : 20;
                var result = RgbAmbientService.RunBench(frames);
                Console.WriteLine(JsonSerializer.Serialize(result));
                return 0;
            }
            case "dry-run":
            {
                double secs = double.TryParse(GetOption(args, "--seconds"), System.Globalization.CultureInfo.InvariantCulture, out double s) ? s : 3.0;
                string? backend = GetOption(args, "--backend");
                return svc.RunDryRun(secs, backend);
            }
            case "lights-off":
                return svc.RunLightsOff();
            case "ambient":
            {
                double secs = double.TryParse(GetOption(args, "--seconds"), System.Globalization.CultureInfo.InvariantCulture, out double s) ? s : 0.0;
                string? backend = GetOption(args, "--backend");
                return svc.RunAmbient(secs, backendOverride: backend);
            }
            default:
                return UnknownCommand("rgb " + action);
        }
    }

    private static int HandleDoctor(string repo, string[] args)
    {
        bool asJson = args.Contains("--json", StringComparer.OrdinalIgnoreCase);
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        var report = ToolboxDoctorService.Run(repo, probeRpc: !noRpc);
        Console.WriteLine(asJson ? ToolboxDoctorService.ToJson(report) : ToolboxDoctorService.FormatText(report));
        return report.FailCount == 0 ? 0 : 1;
    }

    private static int HandleRpcPing(string repo)
    {
        var (connected, resp) = ToolboxRpcClient.TryCall(repo, "ping", timeoutMs: 500);
        if (!connected || string.IsNullOrWhiteSpace(resp))
        {
            Console.WriteLine(JsonSerializer.Serialize(new { status = "unreachable" }));
            return 1;
        }
        Console.WriteLine(resp);
        return 0;
    }

    private static int HandleStatus(string repo)
    {
        bool noRpc = Environment.GetCommandLineArgs().Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        if (!noRpc)
        {
            var (connected, rpcJson) = ToolboxRpcClient.TryCall(repo, "status", timeoutMs: 150);
            if (connected && !string.IsNullOrWhiteSpace(rpcJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rpcJson);
                    if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new
                        {
                            repo,
                            ahk = doc.RootElement.GetProperty("ahk").GetString(),
                            deployLease = doc.RootElement.GetProperty("deployLease").GetBoolean(),
                            powerPolicy = doc.RootElement.GetProperty("powerPolicy"),
                            viaRpc = true
                        }));
                        return 0;
                    }
                }
                catch { }
            }
        }

        var wd = new WatchdogService(repo);
        var pp = wd.CheckPowerPolicyHeartbeat();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            repo,
            ahk = wd.IsAhkRunning() ? "running" : "not-running",
            deployLease = wd.IsDeployLeaseHeld(),
            powerPolicy = pp
        }));
        return 0;
    }

    private static string? GetOption(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"Unknown command: {cmd}");
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("toolbox-cli <audio|theme|capture|toast|clipboard-save-image|translate|ai-vision|ocr-winrt|ocr-tiered|credentials|scene|rdp|rgb|doctor|rpc-ping|watchdog|start|status|reveal|open> [options]");
    }
}
