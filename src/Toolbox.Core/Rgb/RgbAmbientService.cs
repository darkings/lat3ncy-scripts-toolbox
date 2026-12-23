using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Rgb;

public sealed record RgbBenchResult(int Frames, double ElapsedMs, double Fps, byte LastR, byte LastG, byte LastB);

/// <summary>
/// Unified native C# RGB ambient service sharing exact cross-process contracts with `tools/rgb/`:
/// `Global\Lat3ncyRgbHardwareWriter-v1`, `rgb-disabled.flag`, and `rgb-quit-&lt;scope&gt;.flag`.
/// </summary>
public sealed class RgbAmbientService
{
    public const string WriterMutexName = @"Global\Lat3ncyRgbHardwareWriter-v1";
    public const string DisabledFlagName = "rgb-disabled.flag";
    public const string RgbStatusFileName = "rgb-status.json";

    private readonly string _repoRoot;
    private readonly string _rgbRoot;
    private readonly string _configPath;

    public RgbAmbientService(string repoRoot)
    {
        _repoRoot = RepoLocator.CanonicalizePath(repoRoot);
        _rgbRoot = Path.Combine(_repoRoot, "tools", "rgb");
        _configPath = Path.Combine(_rgbRoot, "config.toml");
    }

    public static string GetLightsDisabledFlagPath(string? stateDirOverride = null) =>
        Path.Combine(stateDirOverride ?? RepoLocator.GetLocalAppDataRoot(), DisabledFlagName);

    public static string ComputeQuitFlagName(string rgbRoot)
    {
        string normalized = Path.GetFullPath(rgbRoot).Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $"rgb-quit-{Convert.ToHexString(hash).ToLowerInvariant()[..24]}.flag";
    }

    public static (bool LightsEnabled, string FlagPath) ToggleLights(string repoRoot, string? stateDirOverride = null)
    {
        _ = repoRoot;
        string flag = GetLightsDisabledFlagPath(stateDirOverride);
        if (File.Exists(flag))
        {
            File.Delete(flag);
            return (true, flag);
        }
        AtomicFile.WriteTextAtomic(flag, DateTimeOffset.UtcNow.ToString("O"));
        return (false, flag);
    }

    public static bool IsQuitRequested(
        string quitFlagPath,
        int? pidOverride = null,
        string? startTicksOverride = null,
        long? nowUnixOverride = null)
    {
        try
        {
            if (!File.Exists(quitFlagPath)) return false;
            byte[] raw = AtomicFile.ReadBytesBounded(quitFlagPath, 16384);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.EnumerateObject().Count() != 4) return false;
            if (!root.TryGetProperty("version", out var vEl) || vEl.ValueKind != JsonValueKind.Number || vEl.GetInt32() != 1) return false;
            if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String) return false;
            string id = idEl.GetString() ?? "";
            if (id.Length != 32 || !id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
            if (!root.TryGetProperty("expires_utc", out var expEl) || expEl.ValueKind != JsonValueKind.Number || !expEl.TryGetInt64(out long exp)) return false;
            long now = nowUnixOverride ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (exp < now || exp > now + 30) return false;
            if (!root.TryGetProperty("targets", out var tEl) || tEl.ValueKind != JsonValueKind.Array) return false;

            int myPid = pidOverride ?? Environment.ProcessId;
            string myTicks = startTicksOverride ?? GetCurrentProcessCreationTicks();
            if (string.IsNullOrEmpty(myTicks)) return false;

            int count = 0;
            foreach (var item in tEl.EnumerateArray())
            {
                count++;
                if (count > 64 || item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 2) return false;
                if (!item.TryGetProperty("pid", out var pEl) || pEl.ValueKind != JsonValueKind.Number || !pEl.TryGetInt32(out int tPid) || tPid <= 0) return false;
                if (!item.TryGetProperty("start_ticks", out var stEl) || stEl.ValueKind != JsonValueKind.String) return false;
                string ticks = stEl.GetString() ?? "";
                if (ticks.Length == 0 || ticks.Length > 20 || !ticks.All(char.IsAsciiDigit)) return false;
                if (tPid == myPid && string.Equals(ticks, myTicks, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsWriterMutexHeld()
    {
        try
        {
            if (Mutex.TryOpenExisting(WriterMutexName, out var m))
            {
                m.Dispose();
                return true;
            }
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    public string GetStatusJson()
    {
        bool enabled = ControlsStore.IsModuleEnabled(_repoRoot, "rgb", defaultWhenMissing: true);
        bool disabled = File.Exists(GetLightsDisabledFlagPath());
        bool writerBusy = IsWriterMutexHeld();
        var cfg = RgbConfig.Load(_repoRoot);
        JsonElement? live = null;
        string statusPath = Path.Combine(RepoLocator.GetLocalAppDataRoot(), RgbStatusFileName);
        try
        {
            if (File.Exists(statusPath))
            {
                using var doc = JsonDocument.Parse(AtomicFile.ReadBytesBounded(statusPath, 16384));
                live = doc.RootElement.Clone();
            }
        }
        catch { }
        return JsonSerializer.Serialize(new
        {
            ok = true,
            enabled,
            lightsDisabled = disabled,
            writerBusy,
            captureBackend = cfg.CaptureBackend,
            captureMonitor = cfg.CaptureMonitor,
            captureRegion = cfg.CaptureRegion,
            colorMode = cfg.ColorMode,
            brightnessLiftPeak = cfg.BrightnessLiftPeak,
            wgcSupported = WgcScreenSampler.IsSupported(),
            configPath = _configPath,
            rgbRoot = _rgbRoot,
            live
        });
    }

    public string InspectJson(bool liveOnly = false, string? backendOverride = null)
    {
        var cfg = RgbConfig.Load(_repoRoot);
        string statusPath = Path.Combine(RepoLocator.GetLocalAppDataRoot(), RgbStatusFileName);
        if (liveOnly)
        {
            JsonElement? live = null;
            try
            {
                if (File.Exists(statusPath))
                {
                    using var doc = JsonDocument.Parse(AtomicFile.ReadBytesBounded(statusPath, 16384));
                    live = doc.RootElement.Clone();
                }
            }
            catch { }
            return JsonSerializer.Serialize(new
            {
                ok = live.HasValue,
                source = "live-status",
                colorMode = cfg.ColorMode,
                statusPath,
                live
            });
        }

        using var sampler = ScreenSamplerFactory.Create(cfg, backendOverride, strict: !string.IsNullOrWhiteSpace(backendOverride));
        var (buf, px) = sampler.Grab();
        var (_, dominantSample, br) = RgbAmbientMath.ProcessFrame(
            buf, px, null, 1.0, cfg.MinBrightness, cfg.SaturationBoost, cfg.Gamma, cfg.MinValidRatio, cfg.SnapDelta, colorMode: "dominant", brightnessLiftPeak: cfg.BrightnessLiftPeak);
        var (_, meanSample, _) = RgbAmbientMath.ProcessFrame(
            buf, px, null, 1.0, cfg.MinBrightness, cfg.SaturationBoost, cfg.Gamma, cfg.MinValidRatio, cfg.SnapDelta, colorMode: "mean", brightnessLiftPeak: cfg.BrightnessLiftPeak);
        var topColors = RgbAmbientMath.AnalyzeFrameHistogram(buf, px, cfg.MinBrightness, 5);
        var g = sampler.Geometry;
        return JsonSerializer.Serialize(new
        {
            ok = true,
            source = "capture",
            backend = sampler.BackendName,
            monitor = cfg.CaptureMonitor,
            region = cfg.CaptureRegion,
            colorMode = cfg.ColorMode,
            screenW = g.ScreenWidth,
            screenH = g.ScreenHeight,
            crop = $"{g.X},{g.Y},{g.Width},{g.Height}",
            pixelCount = px,
            brightness = Math.Round(br, 2),
            dominantRgb = dominantSample.HasValue ? new int[] { dominantSample.Value.R, dominantSample.Value.G, dominantSample.Value.B } : null,
            meanRgb = meanSample.HasValue ? new int[] { meanSample.Value.R, meanSample.Value.G, meanSample.Value.B } : null,
            topColors = topColors.Select(b => new { name = b.Name, pct = b.Pct, avgRgb = b.AvgRgb }).ToArray()
        });
    }

    public string ListDevicesJson()
    {
        var cfg = RgbConfig.Load(_repoRoot);
        var hidList = new List<object>();
        try
        {
            foreach (var d in Hi75HidDriver.Enumerate())
            {
                hidList.Add(new
                {
                    path = d.Path,
                    usagePage = $"0x{d.UsagePage:X4}",
                    isCol06 = d.Path.Contains("COL06", StringComparison.OrdinalIgnoreCase),
                    featureReportBytes = d.FeatureReportByteLength
                });
            }
        }
        catch (Exception ex)
        {
            hidList.Add(new { error = ex.Message });
        }

        object openRgb;
        try
        {
            using var cli = new OpenRgbClient();
            cli.Connect(cfg.OpenRgbHost, cfg.OpenRgbPort, "lat3ncy-probe", connectTimeoutMs: 600);
            openRgb = new
            {
                reachable = true,
                protocolVersion = cli.ProtocolVersion,
                devices = cli.Devices.Select(d => new
                {
                    id = d.Id,
                    name = d.Name,
                    leds = d.LedCount,
                    matched = cfg.OpenRgbDeviceMatch.Any(n => d.Name.Contains(n, StringComparison.OrdinalIgnoreCase))
                }).ToArray()
            };
        }
        catch (Exception ex)
        {
            openRgb = new { reachable = false, error = ex.GetType().Name };
        }

        return JsonSerializer.Serialize(new { ok = true, hi75 = hidList, openRgb });
    }

    public static RgbBenchResult RunBench(int frames = 20)
    {
        int count = Math.Clamp(frames, 1, 10000);
        const int px = 40 * 23;
        byte[] frame = new byte[px * 3];
        for (int i = 0; i < px; i++)
        {
            int o = i * 3;
            frame[o] = (byte)((i * 7 + 40) & 0xFF);
            frame[o + 1] = (byte)((i * 11 + 80) & 0xFF);
            frame[o + 2] = (byte)((i * 13 + 120) & 0xFF);
        }

        RgbFloatColor? ema = null;
        RgbByteColor last = default;
        var sw = Stopwatch.StartNew();
        for (int f = 0; f < count; f++)
        {
            frame[0] = (byte)((frame[0] + 3) & 0xFF);
            (ema, var rgb, _) = RgbAmbientMath.ProcessFrame(frame, px, ema, 0.18, 22.0, 1.25, 1.0, 0.12, 80.0);
            if (rgb.HasValue) last = rgb.Value;
        }
        sw.Stop();
        double ms = Math.Max(0.001, sw.Elapsed.TotalMilliseconds);
        return new RgbBenchResult(count, Math.Round(ms, 3), Math.Round(count * 1000.0 / ms, 1), last.R, last.G, last.B);
    }

    public int RunDryRun(double seconds = 3.0, string? backendOverride = null)
    {
        var cfg = RgbConfig.Load(_repoRoot);
        using var sampler = ScreenSamplerFactory.Create(cfg, backendOverride, strict: !string.IsNullOrWhiteSpace(backendOverride));
        RgbFloatColor? ema = null;
        var deadline = DateTime.UtcNow.AddSeconds(Math.Clamp(seconds, 0.5, 60.0));
        int frames = 0;
        while (DateTime.UtcNow < deadline)
        {
            var (buf, px) = sampler.Grab();
            (ema, var rgb, double br) = RgbAmbientMath.ProcessFrame(
                buf, px, ema, cfg.EmaAlpha, cfg.MinBrightness, cfg.SaturationBoost, cfg.Gamma, cfg.MinValidRatio, cfg.SnapDelta, colorMode: cfg.ColorMode, brightnessLiftPeak: cfg.BrightnessLiftPeak);
            frames++;
            if (rgb.HasValue)
                Console.WriteLine($"backend={sampler.BackendName} mode={cfg.ColorMode} frame={frames} br={br:F1} rgb=({rgb.Value.R},{rgb.Value.G},{rgb.Value.B})");
            Thread.Sleep(Math.Max(16, 1000 / cfg.FpsActive));
        }
        return 0;
    }

    public int RunLightsOff()
    {
        using var writer = TryAcquireWriterMutex();
        if (writer == null)
        {
            Console.Error.WriteLine("ERROR|rgb-writer-busy");
            return 1;
        }
        var cfg = RgbConfig.Load(_repoRoot);
        using var openRgb = new OpenRgbController(cfg);
        using var hi75 = new Hi75Controller(cfg);
        bool okOpen = openRgb.Off(force: true);
        bool okHi75 = hi75.Off(force: true);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = okOpen || okHi75, openRgb = okOpen, hi75 = okHi75 }));
        return 0;
    }

    public int RunAmbient(double maxSeconds = 0.0, CancellationToken ct = default, string? backendOverride = null)
    {
        if (!ControlsStore.IsModuleEnabled(_repoRoot, "rgb", defaultWhenMissing: true))
            return 0;

        using var writer = TryAcquireWriterMutex();
        if (writer == null)
        {
            Console.Error.WriteLine("ERROR|rgb-writer-busy");
            return 1;
        }

        var cfg = RgbConfig.Load(_repoRoot);
        string disabledFlag = GetLightsDisabledFlagPath();
        string quitFlag = Path.Combine(RepoLocator.GetLocalAppDataRoot(), ComputeQuitFlagName(_rgbRoot));

        using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var openRgb = new OpenRgbController(cfg);
        using var hi75 = new Hi75Controller(cfg);
        using var sampler = ScreenSamplerFactory.Create(cfg, backendOverride);

        var shutdownState = new ShutdownAndPowerState();
        StartShutdownWatcher(shutdownCts, shutdownState);

        RgbFloatColor? ema = null;
        RgbByteColor? displayed = null;
        RgbByteColor? lastActive = null;
        RgbByteColor? lastWrittenDisplayed = null;
        double lastChangeT = Environment.TickCount64 / 1000.0;
        double lastModuleCheckT = 0.0;
        double lastStatusWriteT = 0.0;
        bool wroteInitialStatus = false;
        bool moduleEnabled = true;
        string controlsPath = Path.Combine(_repoRoot, ".toolbox-controls.json");
        long lastControlsMtimeTicks = -1;
        long lastControlsSize = -1;
        double? darkSinceS = null;
        double deadlineT = maxSeconds > 0 ? lastChangeT + maxSeconds : double.MaxValue;
        string statusPath = Path.Combine(RepoLocator.GetLocalAppDataRoot(), RgbStatusFileName);

        try
        {
            while (!shutdownCts.Token.IsCancellationRequested)
            {
                double t0 = Environment.TickCount64 / 1000.0;
                if (t0 >= deadlineT || IsQuitRequested(quitFlag))
                    break;

                if (t0 - lastModuleCheckT >= 2.0)
                {
                    lastModuleCheckT = t0;
                    try
                    {
                        var fi = new FileInfo(controlsPath);
                        long mtime = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0;
                        long size = fi.Exists ? fi.Length : 0;
                        if (mtime != lastControlsMtimeTicks || size != lastControlsSize)
                        {
                            moduleEnabled = ControlsStore.IsModuleEnabled(_repoRoot, "rgb", defaultWhenMissing: true);
                            lastControlsMtimeTicks = mtime;
                            lastControlsSize = size;
                        }
                    }
                    catch { }
                }

                if (shutdownState.IsPaused || !moduleEnabled || File.Exists(disabledFlag))
                {
                    openRgb.Off();
                    hi75.Off();
                    hi75.TickKeepalive();
                    displayed = null;
                    darkSinceS = null;
                    Thread.Sleep(shutdownState.IsPaused ? 500 : 250);
                    continue;
                }

                try
                {
                    var (buf, px) = sampler.Grab();
                    (ema, var target, double br) = RgbAmbientMath.ProcessFrame(
                        buf, px, ema, cfg.EmaAlpha, cfg.MinBrightness, cfg.SaturationBoost, cfg.Gamma, cfg.MinValidRatio, cfg.SnapDelta, colorMode: cfg.ColorMode, brightnessLiftPeak: cfg.BrightnessLiftPeak);
                    if (RgbAmbientMath.ShouldAutoOff(cfg.AutoOff, br, cfg.OffBrightness, cfg.OffHoldS, t0, ref darkSinceS))
                    {
                        openRgb.Off();
                        hi75.Off();
                        displayed = null;
                    }
                    else if (target.HasValue)
                    {
                        var next = displayed.HasValue ? RgbAmbientMath.LerpColor(displayed.Value, target.Value, cfg.LerpAlpha) : target.Value;
                        double delta = RgbAmbientMath.ColorDelta(next, lastActive);
                        if (delta >= cfg.Threshold || !lastActive.HasValue)
                        {
                            lastActive = next;
                            lastChangeT = t0;
                        }
                        openRgb.Push(next);
                        hi75.Push(next);
                        displayed = next;
                    }
                    hi75.TickKeepalive();

                    bool needStatusWrite =
                        (!wroteInitialStatus && target.HasValue)
                        || ((t0 - lastStatusWriteT) >= cfg.LogIntervalS && RgbAmbientMath.ColorDelta(displayed, lastWrittenDisplayed) >= 2.0)
                        || ((t0 - lastStatusWriteT) >= Math.Max(cfg.LogIntervalS, 30.0));
                    if (needStatusWrite)
                    {
                        wroteInitialStatus = true;
                        lastStatusWriteT = t0;
                        lastWrittenDisplayed = displayed;
                        try
                        {
                            var g = sampler.Geometry;
                            var (_, dominantSample, _) = RgbAmbientMath.ProcessFrame(
                                buf, px, null, 1.0, cfg.MinBrightness, cfg.SaturationBoost, cfg.Gamma, cfg.MinValidRatio, cfg.SnapDelta, colorMode: "dominant", brightnessLiftPeak: cfg.BrightnessLiftPeak);
                            var (_, meanSample, _) = RgbAmbientMath.ProcessFrame(
                                buf, px, null, 1.0, cfg.MinBrightness, cfg.SaturationBoost, cfg.Gamma, cfg.MinValidRatio, cfg.SnapDelta, colorMode: "mean", brightnessLiftPeak: cfg.BrightnessLiftPeak);
                            var topColors = RgbAmbientMath.AnalyzeFrameHistogram(buf, px, cfg.MinBrightness, 5);
                            string json = JsonSerializer.Serialize(new
                            {
                                backend = sampler.BackendName,
                                monitor = cfg.CaptureMonitor,
                                region = cfg.CaptureRegion,
                                colorMode = cfg.ColorMode,
                                screenW = g.ScreenWidth,
                                screenH = g.ScreenHeight,
                                crop = $"{g.X},{g.Y},{g.Width},{g.Height}",
                                pixelCount = px,
                                brightness = Math.Round(br, 2),
                                targetRgb = target.HasValue ? new int[] { target.Value.R, target.Value.G, target.Value.B } : null,
                                dominantRgb = dominantSample.HasValue ? new int[] { dominantSample.Value.R, dominantSample.Value.G, dominantSample.Value.B } : null,
                                meanRgb = meanSample.HasValue ? new int[] { meanSample.Value.R, meanSample.Value.G, meanSample.Value.B } : null,
                                displayedRgb = displayed.HasValue ? new int[] { displayed.Value.R, displayed.Value.G, displayed.Value.B } : null,
                                topColors = topColors.Select(b => new { name = b.Name, pct = b.Pct, avgRgb = b.AvgRgb }).ToArray(),
                                openRgbConnected = openRgb.IsConnected,
                                hi75Connected = hi75.IsConnected,
                                updatedUtc = DateTimeOffset.UtcNow.ToString("O")
                            });
                            AtomicFile.WriteTextAtomic(statusPath, json);
                        }
                        catch { }
                    }
                }
                catch
                {
                    // Transient desktop lock / BitBlt error; keepalive and retry cleanly.
                    hi75.TickKeepalive();
                }

                double idleForS = t0 - lastChangeT;
                int fps = RgbAmbientMath.ComputeAdaptiveFps(idleForS, cfg.IdleTimeoutS, cfg.FpsActive, cfg.FpsIdle);
                double frameBudgetMs = 1000.0 / Math.Max(1, fps);
                double spentMs = (Environment.TickCount64 / 1000.0 - t0) * 1000.0;
                int sleepMs = Math.Max(1, (int)(frameBudgetMs - spentMs));
                Thread.Sleep(sleepMs);
            }
        }
        finally
        {
            try { openRgb.Off(force: true); } catch { }
            try { hi75.Off(force: true); } catch { }
        }
        return 0;
    }

    private static Mutex? TryAcquireWriterMutex()
    {
        Mutex? mutex = null;
        bool owned = false;
        try
        {
            mutex = new Mutex(false, WriterMutexName);
            try { owned = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { owned = true; }
            if (owned) return mutex;
            mutex.Dispose();
            return null;
        }
        catch
        {
            mutex?.Dispose();
            return null;
        }
    }

    private static string GetCurrentProcessCreationTicks()
    {
        try
        {
            var id = ProcessIdentity.TryGetIdentity(Environment.ProcessId);
            return id.Status == ProcessIdentity.QueryResult.Alive
                ? id.CreationFileTimeUtc.ToString(CultureInfo.InvariantCulture)
                : "";
        }
        catch
        {
            return "";
        }
    }

    private sealed class ShutdownAndPowerState
    {
        public volatile bool SessionLocked;
        public volatile bool DisplayOff;
        public bool IsPaused => SessionLocked || DisplayOff;
    }

    private static void StartShutdownWatcher(CancellationTokenSource cts, ShutdownAndPowerState state)
    {
        var thread = new Thread(() =>
        {
            const uint wmQueryEndSession = 0x0011;
            const uint wmEndSession = 0x0016;
            const uint wmPowerBroadcast = 0x0218;
            const uint wmWtsSessionChange = 0x02B1;
            const int pbtPowerSettingChange = 0x8013;
            const int wtsSessionLock = 0x7;
            const int wtsSessionUnlock = 0x8;
            const int notifyForThisSession = 0;
            const uint wsExToolWindow = 0x00000080;
            Guid guidConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

            WndProcDelegate proc = (hwnd, msg, wParam, lParam) =>
            {
                if (msg is wmQueryEndSession or wmEndSession)
                {
                    cts.Cancel();
                }
                else if (msg == wmWtsSessionChange)
                {
                    int code = wParam.ToInt32();
                    if (code == wtsSessionLock) state.SessionLocked = true;
                    else if (code == wtsSessionUnlock) state.SessionLocked = false;
                }
                else if (msg == wmPowerBroadcast && wParam.ToInt32() == pbtPowerSettingChange && lParam != IntPtr.Zero)
                {
                    try
                    {
                        var setting = Marshal.PtrToStructure<PowerBroadcastSetting>(lParam);
                        if (setting.PowerSetting == guidConsoleDisplayState && setting.DataLength >= 4)
                        {
                            int displayState = Marshal.ReadInt32(lParam, Marshal.SizeOf<PowerBroadcastSetting>());
                            state.DisplayOff = displayState == 0;
                        }
                    }
                    catch { }
                }
                return DefWindowProcW(hwnd, msg, wParam, lParam);
            };
            string clsName = $"Lat3ncyRgbShutdown-{Environment.ProcessId}";
            var wc = new WndClassW
            {
                LpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
                LpszClassName = clsName
            };
            RegisterClassW(ref wc);
            IntPtr hwnd = CreateWindowExW(wsExToolWindow, clsName, "", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (hwnd == IntPtr.Zero) return;

            bool wtsOk = false;
            IntPtr powerNotify = IntPtr.Zero;
            try
            {
                wtsOk = WTSRegisterSessionNotification(hwnd, notifyForThisSession);
                powerNotify = RegisterPowerSettingNotification(hwnd, ref guidConsoleDisplayState, 0);
                while (!cts.IsCancellationRequested && GetMessageW(out Msg msg, hwnd, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
            finally
            {
                if (powerNotify != IntPtr.Zero)
                {
                    try { UnregisterPowerSettingNotification(powerNotify); } catch { }
                }
                if (wtsOk)
                {
                    try { WTSUnRegisterSessionNotification(hwnd); } catch { }
                }
                DestroyWindow(hwnd);
                GC.KeepAlive(proc);
            }
        })
        {
            IsBackground = true,
            Name = "RgbShutdownWatcher"
        };
        thread.Start();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerBroadcastSetting
    {
        public Guid PowerSetting;
        public uint DataLength;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassW
    {
        public uint Style;
        public IntPtr LpfnWndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public IntPtr HInstance;
        public IntPtr HIcon;
        public IntPtr HCursor;
        public IntPtr HbrBackground;
        public string? LpszMenuName;
        public string LpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassW(ref WndClassW lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out Msg lpMsg, IntPtr hwnd, uint msgFilterMin, uint msgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref Msg lpMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSRegisterSessionNotification(IntPtr hWnd, int dwFlags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr handle);
}
