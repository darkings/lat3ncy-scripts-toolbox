using System.Text.RegularExpressions;
using Lat3ncyToolbox.Core.Config;

namespace Lat3ncyToolbox.Core.Rgb;

public readonly record struct RgbByteColor(byte R, byte G, byte B);

public readonly record struct RgbFloatColor(double R, double G, double B);

public sealed record RgbConfig(
    string CaptureBackend,
    string CaptureRegion,
    int SampleStep,
    int FpsActive,
    int FpsIdle,
    double Threshold,
    double EmaAlpha,
    double MinBrightness,
    double MinValidRatio,
    double SnapDelta,
    double Gamma,
    double SaturationBoost,
    double LerpAlpha,
    bool OpenRgbEnabled,
    int OpenRgbBrightness,
    string OpenRgbMode,
    string OpenRgbHost,
    int OpenRgbPort,
    string[] OpenRgbDeviceMatch,
    Dictionary<string, int> OpenRgbZoneSizes,
    bool Hi75Enabled,
    string Hi75Path,
    int Hi75Brightness,
    int Hi75LedCount,
    double Hi75KeepaliveS,
    double Hi75MinIntervalS,
    double Hi75MinDelta,
    double IdleTimeoutS,
    double LogIntervalS,
    bool AutoOff = false,
    double OffBrightness = 2.0,
    double OffHoldS = 8.0,
    int CaptureMonitor = 1,
    string ColorMode = "dominant",
    double BrightnessLiftPeak = 210.0)
{
    private static readonly string[] DefaultMatch = ["gigabyte", "b550", "ds3h"];

    public static RgbConfig Load(string repoRoot)
    {
        string path = Path.Combine(repoRoot, "tools", "rgb", "config.toml");
        return LoadFromFile(path);
    }

    public static RgbConfig LoadFromFile(string path)
    {
        var doc = File.Exists(path) ? TomlDocumentStore.LoadFile(path) : TomlDocumentStore.Parse([]);
        string[] rawMatch = doc.GetStringArray("openrgb.device_match", DefaultMatch);
        string[] match = rawMatch
            .Select(s => s.Trim().ToLowerInvariant())
            .Where(s => s.Length > 0)
            .ToArray();
        if (match.Length == 0) match = DefaultMatch;

        var zoneSizes = ParseInlineZoneSizes(doc.RawBytes);
        if (zoneSizes.Count == 0 && doc.RawBytes.Length == 0)
        {
            zoneSizes["d_led1"] = 36;
            zoneSizes["d_led2"] = 36;
        }

        string colorMode = doc.GetString("process.color_mode", "dominant").Trim().ToLowerInvariant();
        if (colorMode is not ("dominant" or "mean")) colorMode = "dominant";

        return new RgbConfig(
            CaptureBackend: doc.GetString("capture.backend", "bitblt").Trim().ToLowerInvariant(),
            CaptureRegion: doc.GetString("capture.region", "").Trim(),
            SampleStep: Math.Max(1, doc.GetInt("capture.sample_step", 8)),
            FpsActive: Math.Clamp(doc.GetInt("capture.fps_active", 12), 1, 60),
            FpsIdle: Math.Clamp(doc.GetInt("capture.fps_idle", 6), 1, 60),
            Threshold: Math.Max(0.0, doc.GetDouble("capture.threshold", 6.0)),
            EmaAlpha: Math.Clamp(doc.GetDouble("process.ema_alpha", 0.18), 0.01, 1.0),
            MinBrightness: Math.Clamp(doc.GetDouble("process.min_brightness", 22.0), 0.0, 255.0),
            MinValidRatio: Math.Clamp(doc.GetDouble("process.min_valid_ratio", 0.12), 0.0, 1.0),
            SnapDelta: Math.Max(0.0, doc.GetDouble("process.snap_delta", 80.0)),
            Gamma: doc.GetDouble("process.gamma", 0.80),
            SaturationBoost: Math.Max(0.0, doc.GetDouble("process.saturation_boost", 1.05)),
            LerpAlpha: Math.Clamp(doc.GetDouble("process.lerp_alpha", 0.50), 0.05, 1.0),
            OpenRgbEnabled: doc.GetBool("openrgb.enabled", true),
            OpenRgbBrightness: Math.Clamp(doc.GetInt("openrgb.brightness", 100), 0, 100),
            OpenRgbMode: doc.GetString("openrgb.mode", "Direct").Trim(),
            OpenRgbHost: doc.GetString("openrgb.host", "127.0.0.1").Trim(),
            OpenRgbPort: Math.Clamp(doc.GetInt("openrgb.port", 6742), 1, 65535),
            OpenRgbDeviceMatch: match,
            OpenRgbZoneSizes: zoneSizes,
            Hi75Enabled: doc.GetBool("hi75.enabled", true),
            Hi75Path: doc.GetString("hi75.path", "auto").Trim(),
            Hi75Brightness: Math.Clamp(doc.GetInt("hi75.brightness", 100), 0, 100),
            Hi75LedCount: Math.Clamp(doc.GetInt("hi75.led_count", Hi75HidDriver.DefaultLedCount), 1, 170),
            Hi75KeepaliveS: Math.Max(0.2, doc.GetDouble("hi75.keepalive_s", 0.70)),
            Hi75MinIntervalS: Math.Max(0.02, doc.GetDouble("hi75.min_interval_s", 0.08)),
            Hi75MinDelta: Math.Max(0.0, doc.GetDouble("hi75.min_delta", 8.0)),
            IdleTimeoutS: Math.Max(0.5, doc.GetDouble("behavior.idle_timeout", 3.0)),
            LogIntervalS: Math.Max(0.5, doc.GetDouble("behavior.log_interval", 5.0)),
            AutoOff: doc.GetBool("process.auto_off", false),
            OffBrightness: Math.Clamp(doc.GetDouble("process.off_brightness", 2.0), 0.0, 255.0),
            OffHoldS: Math.Max(0.0, doc.GetDouble("process.off_hold_s", 8.0)),
            CaptureMonitor: Math.Max(0, doc.GetInt("capture.monitor", 1)),
            ColorMode: colorMode,
            BrightnessLiftPeak: Math.Clamp(doc.GetDouble("process.brightness_lift_peak", 210.0), 0.0, 255.0));
    }

    private static Dictionary<string, int> ParseInlineZoneSizes(byte[] rawBytes)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (rawBytes.Length == 0) return map;
        string text = System.Text.Encoding.UTF8.GetString(rawBytes);
        string section = "";
        foreach (string rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            if (trimmed.StartsWith('['))
            {
                int close = trimmed.IndexOf(']');
                if (close > 1) section = trimmed[1..close].Trim();
                continue;
            }
            if (!section.Equals("openrgb", StringComparison.OrdinalIgnoreCase)) continue;
            if (!trimmed.StartsWith("zone_sizes", StringComparison.OrdinalIgnoreCase)) continue;
            int lb = trimmed.IndexOf('{');
            int rb = trimmed.LastIndexOf('}');
            if (lb < 0 || rb <= lb) continue;
            string body = trimmed[(lb + 1)..rb];
            foreach (Match m in Regex.Matches(body, @"([A-Za-z0-9_.-]+)\s*=\s*(\d+)"))
            {
                if (int.TryParse(m.Groups[2].Value, out int count) && count > 0)
                    map[m.Groups[1].Value.Trim().ToLowerInvariant()] = count;
            }
            break;
        }
        return map;
    }
}

public sealed record RgbColorBucket(string Name, double Pct, int[] AvgRgb);

public static class RgbAmbientMath
{
    public static RgbFloatColor ApplyGamma(RgbFloatColor rgb, double gamma)
    {
        if (Math.Abs(gamma - 1.0) < 1e-6 || gamma <= 0.0)
            return rgb;
        double inv = 1.0 / gamma;
        return new RgbFloatColor(
            Math.Clamp(Math.Pow(Math.Clamp(rgb.R / 255.0, 0.0, 1.0), inv) * 255.0, 0.0, 255.0),
            Math.Clamp(Math.Pow(Math.Clamp(rgb.G / 255.0, 0.0, 1.0), inv) * 255.0, 0.0, 255.0),
            Math.Clamp(Math.Pow(Math.Clamp(rgb.B / 255.0, 0.0, 1.0), inv) * 255.0, 0.0, 255.0));
    }

    public static RgbFloatColor ApplyBrightnessLift(RgbFloatColor rgb, double targetPeak, double maxGain = 2.5)
    {
        if (targetPeak <= 0.0) return rgb;
        double mx = Math.Max(rgb.R, Math.Max(rgb.G, rgb.B));
        if (mx <= 1e-6 || mx >= targetPeak) return rgb;
        double gain = Math.Min(Math.Max(1.0, maxGain), targetPeak / mx);
        return new RgbFloatColor(
            Math.Clamp(rgb.R * gain, 0.0, 255.0),
            Math.Clamp(rgb.G * gain, 0.0, 255.0),
            Math.Clamp(rgb.B * gain, 0.0, 255.0));
    }

    /// <summary>
    /// Parity implementation of `tools/rgb/ambient.py:process_frame`, with optional dominant-hue clustering.
    /// </summary>
    public static (RgbFloatColor? Ema, RgbByteColor? Color, double Brightness) ProcessFrame(
        ReadOnlySpan<byte> rgb24Pixels,
        int pixelCount,
        RgbFloatColor? ema,
        double alpha,
        double minBrightness,
        double saturationBoost = 1.25,
        double gamma = 1.0,
        double minValidRatio = 0.12,
        double snapDelta = 80.0,
        string colorMode = "dominant",
        double brightnessLiftPeak = 0.0)
    {
        if (pixelCount <= 0 || rgb24Pixels.Length < pixelCount * 3)
            return (ema, null, 0.0);

        double lumaSum = 0.0, frameR = 0.0, frameG = 0.0, frameB = 0.0;
        for (int i = 0; i < pixelCount; i++)
        {
            int o = i * 3;
            double r = rgb24Pixels[o];
            double g = rgb24Pixels[o + 1];
            double b = rgb24Pixels[o + 2];
            frameR += r;
            frameG += g;
            frameB += b;
            lumaSum += (r + g + b) / 3.0;
        }
        double brightness = lumaSum / pixelCount;
        double maxFrameChannelAvg = Math.Max(frameR, Math.Max(frameG, frameB)) / pixelCount;
        if (Math.Max(brightness, maxFrameChannelAvg * 0.5) < minBrightness)
            return (ema, null, brightness);

        int minValid = Math.Max(8, (int)(pixelCount * minValidRatio));
        int validCount = 0;
        double sumR = 0.0, sumG = 0.0, sumB = 0.0, weightSum = 0.0;
        bool useDominant = !string.Equals(colorMode, "mean", StringComparison.OrdinalIgnoreCase);
        Span<double> binW = stackalloc double[24];
        Span<double> binR = stackalloc double[24];
        Span<double> binG = stackalloc double[24];
        Span<double> binB = stackalloc double[24];
        Span<int> binCount = stackalloc int[24];
        double achromW = 0.0;

        for (int i = 0; i < pixelCount; i++)
        {
            int o = i * 3;
            double r = rgb24Pixels[o];
            double g = rgb24Pixels[o + 1];
            double b = rgb24Pixels[o + 2];
            double luma = (r + g + b) / 3.0;
            double mx = Math.Max(r, Math.Max(g, b));
            double mn = Math.Min(r, Math.Min(g, b));
            if (Math.Max(luma, mx * 0.5) < minBrightness) continue;

            validCount++;
            double sat = (mx - mn) / (mx + 1.0);
            double w = 0.45 + Math.Pow(sat, 1.35);
            sumR += r * w;
            sumG += g * w;
            sumB += b * w;
            weightSum += w;

            if (useDominant)
            {
                if (sat < 0.18)
                {
                    achromW += w;
                }
                else
                {
                    double h = ComputeHueDegrees(r, g, b, mx, mn);
                    int bin = Math.Clamp(((int)Math.Floor(h / 15.0)) % 24, 0, 23);
                    double val = mx / 255.0;
                    double cw = (0.35 + Math.Pow(sat, 1.4)) * (0.4 + 0.6 * val);
                    binW[bin] += cw;
                    binR[bin] += r * cw;
                    binG[bin] += g * cw;
                    binB[bin] += b * cw;
                    binCount[bin]++;
                }
            }
        }

        if (validCount < minValid || weightSum <= 0.0)
            return (ema, null, brightness);

        var mean = new RgbFloatColor(sumR / weightSum, sumG / weightSum, sumB / weightSum);
        if (useDominant)
        {
            double bestW = 0.0, bestR = 0.0, bestG = 0.0, bestB = 0.0;
            int bestCount = 0;
            for (int b = 0; b < 24; b++)
            {
                int prev = (b + 23) % 24;
                int next = (b + 1) % 24;
                double ww = binW[prev] + binW[b] + binW[next];
                if (ww > bestW)
                {
                    bestW = ww;
                    bestR = binR[prev] + binR[b] + binR[next];
                    bestG = binG[prev] + binG[b] + binG[next];
                    bestB = binB[prev] + binB[b] + binB[next];
                    bestCount = binCount[prev] + binCount[b] + binCount[next];
                }
            }

            if (bestW > 0.0 && bestW >= achromW * 0.35 && bestCount >= Math.Max(4, (int)(validCount * 0.06)))
            {
                mean = new RgbFloatColor(bestR / bestW, bestG / bestW, bestB / bestW);
            }
        }

        double meanLuma = (mean.R + mean.G + mean.B) / 3.0;
        double meanMax = Math.Max(mean.R, Math.Max(mean.G, mean.B));
        if (Math.Max(meanLuma, meanMax * 0.5) < minBrightness)
            return (ema, null, brightness);

        mean = ApplyGamma(mean, gamma);

        if (Math.Abs(saturationBoost - 1.0) > 1e-6)
        {
            double rec709 = mean.R * 0.2126 + mean.G * 0.7152 + mean.B * 0.0722;
            mean = new RgbFloatColor(
                Math.Clamp(rec709 + (mean.R - rec709) * saturationBoost, 0.0, 255.0),
                Math.Clamp(rec709 + (mean.G - rec709) * saturationBoost, 0.0, 255.0),
                Math.Clamp(rec709 + (mean.B - rec709) * saturationBoost, 0.0, 255.0));
        }

        mean = ApplyBrightnessLift(mean, brightnessLiftPeak);

        RgbFloatColor nextEma;
        if (!ema.HasValue || ColorDelta(mean, ema.Value) >= snapDelta)
        {
            nextEma = mean;
        }
        else
        {
            double keep = 1.0 - alpha;
            nextEma = new RgbFloatColor(
                ema.Value.R * keep + mean.R * alpha,
                ema.Value.G * keep + mean.G * alpha,
                ema.Value.B * keep + mean.B * alpha);
        }

        var result = new RgbByteColor(
            (byte)Math.Clamp((int)Math.Round(nextEma.R, MidpointRounding.ToEven), 0, 255),
            (byte)Math.Clamp((int)Math.Round(nextEma.G, MidpointRounding.ToEven), 0, 255),
            (byte)Math.Clamp((int)Math.Round(nextEma.B, MidpointRounding.ToEven), 0, 255));
        return (nextEma, result, brightness);
    }

    public static double ComputeHueDegrees(double r, double g, double b, double mx, double mn)
    {
        double delta = mx - mn;
        if (delta <= 1e-9) return 0.0;
        double h;
        if (mx == r) h = ((g - b) / delta) % 6.0;
        else if (mx == g) h = ((b - r) / delta) + 2.0;
        else h = ((r - g) / delta) + 4.0;
        h *= 60.0;
        if (h < 0.0) h += 360.0;
        return h >= 360.0 ? h - 360.0 : h;
    }

    public static RgbColorBucket[] AnalyzeFrameHistogram(
        ReadOnlySpan<byte> rgb24Pixels,
        int pixelCount,
        double minBrightness,
        int topN = 5)
    {
        if (pixelCount <= 0 || rgb24Pixels.Length < pixelCount * 3 || topN <= 0)
            return [];

        string[] names = ["Red", "Orange", "Yellow", "Green", "Cyan", "Blue", "Purple", "Magenta", "Neutral", "Dark"];
        Span<int> counts = stackalloc int[10];
        Span<double> sumR = stackalloc double[10];
        Span<double> sumG = stackalloc double[10];
        Span<double> sumB = stackalloc double[10];

        for (int i = 0; i < pixelCount; i++)
        {
            int o = i * 3;
            double r = rgb24Pixels[o];
            double g = rgb24Pixels[o + 1];
            double b = rgb24Pixels[o + 2];
            double luma = (r + g + b) / 3.0;
            double mx = Math.Max(r, Math.Max(g, b));
            double mn = Math.Min(r, Math.Min(g, b));
            double sat = (mx - mn) / (mx + 1.0);

            int idx;
            if (Math.Max(luma, mx * 0.5) < minBrightness)
                idx = 9; // Dark
            else if (sat < 0.18)
                idx = 8; // Neutral
            else
            {
                double h = ComputeHueDegrees(r, g, b, mx, mn);
                if (h < 18.0 || h >= 340.0) idx = 0; // Red
                else if (h < 42.0) idx = 1; // Orange
                else if (h < 70.0) idx = 2; // Yellow
                else if (h < 160.0) idx = 3; // Green
                else if (h < 200.0) idx = 4; // Cyan
                else if (h < 255.0) idx = 5; // Blue
                else if (h < 295.0) idx = 6; // Purple
                else idx = 7; // Magenta
            }

            counts[idx]++;
            sumR[idx] += r;
            sumG[idx] += g;
            sumB[idx] += b;
        }

        var buckets = new List<RgbColorBucket>(10);
        for (int i = 0; i < 10; i++)
        {
            if (counts[i] == 0) continue;
            double pct = Math.Round(counts[i] * 100.0 / pixelCount, 1);
            int[] avg =
            [
                (int)Math.Round(sumR[i] / counts[i], MidpointRounding.ToEven),
                (int)Math.Round(sumG[i] / counts[i], MidpointRounding.ToEven),
                (int)Math.Round(sumB[i] / counts[i], MidpointRounding.ToEven)
            ];
            buckets.Add(new RgbColorBucket(names[i], pct, avg));
        }

        return buckets
            .OrderByDescending(b => b.Pct)
            .ThenBy(b => b.Name, StringComparer.Ordinal)
            .Take(topN)
            .ToArray();
    }

    public static double ColorDelta(RgbByteColor? a, RgbByteColor? b)
    {
        if (!a.HasValue || !b.HasValue) return 999.0;
        double dr = a.Value.R - b.Value.R;
        double dg = a.Value.G - b.Value.G;
        double db = a.Value.B - b.Value.B;
        return Math.Sqrt(dr * dr + dg * dg + db * db);
    }

    public static double ColorDelta(RgbFloatColor a, RgbFloatColor b)
    {
        double dr = a.R - b.R;
        double dg = a.G - b.G;
        double db = a.B - b.B;
        return Math.Sqrt(dr * dr + dg * dg + db * db);
    }

    public static RgbByteColor LerpColor(RgbByteColor current, RgbByteColor target, double alpha)
    {
        if (alpha >= 1.0) return target;
        if (alpha <= 0.0) return current;
        double r = current.R + (target.R - current.R) * alpha;
        double g = current.G + (target.G - current.G) * alpha;
        double b = current.B + (target.B - current.B) * alpha;
        return new RgbByteColor(
            (byte)Math.Clamp((int)Math.Round(r, MidpointRounding.ToEven), 0, 255),
            (byte)Math.Clamp((int)Math.Round(g, MidpointRounding.ToEven), 0, 255),
            (byte)Math.Clamp((int)Math.Round(b, MidpointRounding.ToEven), 0, 255));
    }

    public static bool ShouldAutoOff(
        bool autoOff,
        double brightness,
        double offBrightness,
        double offHoldS,
        double nowS,
        ref double? darkSinceS)
    {
        if (!autoOff)
        {
            darkSinceS = null;
            return false;
        }
        if (brightness <= offBrightness)
        {
            darkSinceS ??= nowS;
            return (nowS - darkSinceS.Value) >= Math.Max(0.0, offHoldS);
        }
        darkSinceS = null;
        return false;
    }

    public static RgbByteColor ScaleBrightness(RgbByteColor color, int brightnessPercent)
    {
        int clamped = Math.Clamp(brightnessPercent, 0, 100);
        if (clamped >= 100) return color;
        if (clamped <= 0) return new RgbByteColor(0, 0, 0);
        double scale = clamped / 100.0;
        return new RgbByteColor(
            (byte)Math.Clamp((int)Math.Round(color.R * scale, MidpointRounding.ToEven), 0, 255),
            (byte)Math.Clamp((int)Math.Round(color.G * scale, MidpointRounding.ToEven), 0, 255),
            (byte)Math.Clamp((int)Math.Round(color.B * scale, MidpointRounding.ToEven), 0, 255));
    }

    public static int ComputeAdaptiveFps(double idleForS, double idleTimeoutS, int fpsActive, int fpsIdle)
    {
        int active = Math.Max(1, fpsActive);
        int idle = Math.Max(1, fpsIdle);
        double deepIdleThreshold = Math.Max(idleTimeoutS * 3.0, 10.0);
        if (idleForS >= deepIdleThreshold)
            return Math.Min(idle, 2);
        if (idleForS >= idleTimeoutS)
            return idle;
        return active;
    }
}
