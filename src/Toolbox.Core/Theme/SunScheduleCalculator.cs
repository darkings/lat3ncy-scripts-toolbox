using System.Globalization;
using System.Text.Json;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Theme;

public enum ThemeMode
{
    Light,
    Dark
}

public sealed record SunSchedule(
    DateOnly Date,
    DateTimeOffset SunriseLocal,
    DateTimeOffset SunsetLocal,
    string Source);

/// <summary>
/// Pure-math offline NOAA solar sunrise/sunset calculator with optional cached IP geolocation fallback.
/// Replaces `Get-ThemeCoordinates` / `Get-ThemeSunTimes` / `Get-ThemeScheduleTimes` from ThemeUtils.ps1
/// and fixes the date-projection bug that prevented stale task times from refreshing.
/// </summary>
public static class SunScheduleCalculator
{
    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    })
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    public static (DateTimeOffset Sunrise, DateTimeOffset Sunset)? ComputeNoaaLocal(
        DateOnly date,
        double latitudeDeg,
        double longitudeDeg,
        TimeZoneInfo? tz = null)
    {
        if (double.IsNaN(latitudeDeg) || double.IsNaN(longitudeDeg)
            || latitudeDeg < -89.9 || latitudeDeg > 89.9
            || longitudeDeg < -180.0 || longitudeDeg > 180.0)
            return null;

        tz ??= TimeZoneInfo.Local;
        int dayOfYear = date.DayOfYear;
        double gamma = 2.0 * Math.PI / (DateTime.IsLeapYear(date.Year) ? 366.0 : 365.0) * (dayOfYear - 1);

        double eqTime = 229.18 * (
            0.000075
            + 0.001868 * Math.Cos(gamma)
            - 0.032077 * Math.Sin(gamma)
            - 0.014615 * Math.Cos(2 * gamma)
            - 0.040849 * Math.Sin(2 * gamma));

        double decl =
            0.006918
            - 0.399912 * Math.Cos(gamma)
            + 0.070257 * Math.Sin(gamma)
            - 0.006758 * Math.Cos(2 * gamma)
            + 0.000907 * Math.Sin(2 * gamma)
            - 0.002697 * Math.Cos(3 * gamma)
            + 0.00148 * Math.Sin(3 * gamma);

        double latRad = latitudeDeg * Math.PI / 180.0;
        double zenithRad = 90.833 * Math.PI / 180.0;
        double cosHa = (Math.Cos(zenithRad) / (Math.Cos(latRad) * Math.Cos(decl))) - Math.Tan(latRad) * Math.Tan(decl);
        if (cosHa is < -1.0 or > 1.0)
            return null;

        double haDeg = Math.Acos(cosHa) * 180.0 / Math.PI;
        double sunriseUtcMin = 720.0 - 4.0 * (longitudeDeg + haDeg) - eqTime;
        double sunsetUtcMin = 720.0 - 4.0 * (longitudeDeg - haDeg) - eqTime;

        DateTime utcMidnight = new(date.Year, date.Month, date.Day, 0, 0, 0, DateTimeKind.Utc);
        DateTimeOffset sunriseLocal = TimeZoneInfo.ConvertTime(new DateTimeOffset(utcMidnight.AddMinutes(sunriseUtcMin)), tz);
        DateTimeOffset sunsetLocal = TimeZoneInfo.ConvertTime(new DateTimeOffset(utcMidnight.AddMinutes(sunsetUtcMin)), tz);
        return (sunriseLocal, sunsetLocal);
    }

    public static async Task<SunSchedule> ResolveScheduleAsync(
        DateOnly date,
        string triggerMode,
        string? latitudeText,
        string? longitudeText,
        string fixedLightTime,
        string fixedDarkTime,
        TimeZoneInfo? tz = null,
        CancellationToken ct = default)
    {
        tz ??= TimeZoneInfo.Local;
        if (string.Equals(triggerMode, "sun", StringComparison.OrdinalIgnoreCase))
        {
            (double Lat, double Lon)? coords = TryParseCoordinates(latitudeText, longitudeText);
            coords ??= await TryResolveCachedOrIpCoordinatesAsync(ct);
            if (coords is { } c)
            {
                var sun = ComputeNoaaLocal(date, c.Lat, c.Lon, tz);
                if (sun is { } s)
                    return new SunSchedule(date, s.Sunrise, s.Sunset, "noaa");
            }
        }

        TimeOnly lightT = ParseTimeOrDefault(fixedLightTime, new TimeOnly(7, 0));
        TimeOnly darkT = ParseTimeOrDefault(fixedDarkTime, new TimeOnly(19, 0));
        DateTimeOffset lightDto = ToLocalOffset(date, lightT, tz);
        DateTimeOffset darkDto = ToLocalOffset(date, darkT, tz);
        return new SunSchedule(date, lightDto, darkDto, "fixed");
    }

    public static ThemeMode GetDesiredMode(DateTimeOffset nowLocal, SunSchedule schedule)
    {
        if (schedule.SunriseLocal <= schedule.SunsetLocal)
            return nowLocal >= schedule.SunriseLocal && nowLocal < schedule.SunsetLocal
                ? ThemeMode.Light
                : ThemeMode.Dark;
        return nowLocal >= schedule.SunsetLocal && nowLocal < schedule.SunriseLocal
            ? ThemeMode.Dark
            : ThemeMode.Light;
    }

    public static DateTimeOffset GetNextTransitionUtc(DateTimeOffset nowLocal, SunSchedule today, SunSchedule tomorrow)
    {
        if (nowLocal < today.SunriseLocal) return today.SunriseLocal.ToUniversalTime();
        if (nowLocal < today.SunsetLocal) return today.SunsetLocal.ToUniversalTime();
        return tomorrow.SunriseLocal.ToUniversalTime();
    }

    public static (double Lat, double Lon)? TryParseCoordinates(string? latText, string? lonText)
    {
        if (double.TryParse(latText?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double lat)
            && double.TryParse(lonText?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double lon)
            && double.IsFinite(lat) && double.IsFinite(lon)
            && lat is >= -90 and <= 90 && lon is >= -180 and <= 180)
        {
            return (lat, lon);
        }
        return null;
    }

    private static async Task<(double Lat, double Lon)?> TryResolveCachedOrIpCoordinatesAsync(CancellationToken ct)
    {
        string cachePath = Path.Combine(RepoLocator.GetLocalAppDataRoot(), "theme-geo-cache.json");
        try
        {
            if (File.Exists(cachePath))
            {
                using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(cachePath, 8192));
                var root = doc.RootElement;
                if (root.TryGetProperty("updatedUtc", out var u)
                    && DateTimeOffset.TryParse(u.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var updated)
                    && DateTimeOffset.UtcNow - updated < TimeSpan.FromDays(14)
                    && root.TryGetProperty("lat", out var latEl)
                    && root.TryGetProperty("lon", out var lonEl))
                {
                    return (latEl.GetDouble(), lonEl.GetDouble());
                }
            }
        }
        catch { }

        try
        {
            using var resp = await SharedHttp.GetAsync("https://ipwho.is/", ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            if (root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True
                && root.TryGetProperty("latitude", out var latEl)
                && root.TryGetProperty("longitude", out var lonEl))
            {
                double lat = latEl.GetDouble();
                double lon = lonEl.GetDouble();
                string json = JsonSerializer.Serialize(new { lat, lon, updatedUtc = DateTimeOffset.UtcNow.ToString("O") });
                AtomicFile.WriteTextAtomic(cachePath, json);
                return (lat, lon);
            }
        }
        catch { }

        return null;
    }

    private static TimeOnly ParseTimeOrDefault(string? raw, TimeOnly fallback) =>
        TimeOnly.TryParseExact(raw?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
            ? t
            : fallback;

    private static DateTimeOffset ToLocalOffset(DateOnly date, TimeOnly time, TimeZoneInfo tz)
    {
        var dt = date.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(dt, tz.GetUtcOffset(dt));
    }
}
