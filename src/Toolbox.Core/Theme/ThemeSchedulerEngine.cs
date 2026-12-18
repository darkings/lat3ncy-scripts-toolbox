using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Theme;

public sealed record ThemeApplyResult(
    bool Applied,
    ThemeMode Mode,
    bool ColorChanged,
    string? WallpaperPath,
    bool LockScreenSynced,
    bool CursorsApplied,
    string Summary);

/// <summary>
/// Serialized, event-driven Theme Scheduler engine.
/// Replaces the 5 Theme Windows Scheduled Tasks, 5 VBS shims, and 2,444-line ThemeUtils.ps1.
/// </summary>
public sealed class ThemeSchedulerEngine
{
    private readonly string _repoRoot;
    private readonly RollingLogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ThemeSchedulerEngine(string repoRoot, RollingLogger? logger = null)
    {
        _repoRoot = RepoLocator.CanonicalizePath(repoRoot);
        _logger = logger ?? new RollingLogger(Path.Combine(RepoLocator.GetLocalAppDataRoot(), "theme-scheduler.log"));
    }

    public string ConfigPath => Path.Combine(_repoRoot, "tools", "theme-scheduler", "config.toml");

    public TomlDocumentStore.TomlDocument LoadConfig() => TomlDocumentStore.LoadFile(ConfigPath);

    public bool IsEnabled() => ControlsStore.IsModuleEnabled(_repoRoot, "theme", defaultWhenMissing: true);

    public async Task<(SunSchedule Today, SunSchedule Tomorrow)> ComputeSchedulePairAsync(
        DateTimeOffset nowLocal,
        CancellationToken ct = default)
    {
        var cfg = LoadConfig();
        string triggerMode = cfg.GetString("schedule.trigger_mode", "sun");
        string lat = cfg.GetString("schedule.latitude", "");
        string lon = cfg.GetString("schedule.longitude", "");
        string fixedLight = cfg.GetString("schedule.fixed_light_time", "07:00");
        string fixedDark = cfg.GetString("schedule.fixed_dark_time", "19:00");

        DateOnly todayDate = DateOnly.FromDateTime(nowLocal.LocalDateTime);
        var today = await SunScheduleCalculator.ResolveScheduleAsync(todayDate, triggerMode, lat, lon, fixedLight, fixedDark, TimeZoneInfo.Local, ct);
        var tomorrow = await SunScheduleCalculator.ResolveScheduleAsync(todayDate.AddDays(1), triggerMode, lat, lon, fixedLight, fixedDark, TimeZoneInfo.Local, ct);
        return (today, tomorrow);
    }

    public async Task<ThemeApplyResult> ReconcileCurrentAsync(bool force = false, CancellationToken ct = default)
    {
        var (today, _) = await ComputeSchedulePairAsync(DateTimeOffset.Now, ct);
        ThemeMode desired = SunScheduleCalculator.GetDesiredMode(DateTimeOffset.Now, today);
        return await ApplyModeAsync(desired, force, ct);
    }

    public async Task<ThemeApplyResult> ApplyModeAsync(ThemeMode mode, bool force = false, CancellationToken ct = default)
    {
        if (!IsEnabled())
            return new ThemeApplyResult(false, mode, false, null, false, false, "module_disabled");

        await _gate.WaitAsync(ct);
        try
        {
            var cfg = LoadConfig();
            bool switchApps = cfg.GetBool("mode_settings.switch_apps", true);
            bool switchSystem = cfg.GetBool("mode_settings.switch_system", false);
            bool showNotification = cfg.GetBool("general.show_notification", false);

            bool colorChanged = WindowsColorModeService.ApplyColorMode(mode, switchApps, switchSystem, forceBroadcast: force);

            string? wallpaperPath = null;
            bool lockSynced = false;
            if (cfg.GetBool("wallpaper.enabled", false))
            {
                bool rotateThisSide = mode == ThemeMode.Light
                    ? cfg.GetBool("wallpaper.on_light_switch", true)
                    : cfg.GetBool("wallpaper.on_dark_switch", false);

                if (colorChanged || force)
                {
                    if (rotateThisSide)
                    {
                        wallpaperPath = ResolveWallpaperForMode(cfg, mode);
                        if (!string.IsNullOrWhiteSpace(wallpaperPath))
                            WallpaperLockScreenService.SetDesktopWallpaper(wallpaperPath);
                    }
                    if (cfg.GetBool("wallpaper.sync_lock_screen", false))
                    {
                        string lockTarget = wallpaperPath ?? WallpaperLockScreenService.GetCurrentWallpaperPath();
                        if (!string.IsNullOrWhiteSpace(lockTarget))
                        {
                            var lockRes = await WallpaperLockScreenService.SyncLockScreenAsync(lockTarget, ct);
                            lockSynced = lockRes.Ok;
                            if (!lockRes.Ok)
                                _logger.Warn($"lockscreen sync failed: {lockRes.Error}");
                        }
                    }
                }
            }

            bool cursorsApplied = false;
            if (cfg.GetBool("cursor.enabled", false))
                cursorsApplied = await ApplyCursorsCoreAsync(cfg, mode, ct);

            if (cfg.GetBool("keyboard_backlight.enabled", false) && ThinkPadBacklightService.IsAvailable())
            {
                int level = mode == ThemeMode.Light
                    ? cfg.GetInt("keyboard_backlight.light_level", 0)
                    : cfg.GetInt("keyboard_backlight.dark_level", 1);
                ThinkPadBacklightService.SetLevel(level);
            }

            if (showNotification && (colorChanged || force))
            {
                string title = mode == ThemeMode.Light ? "浅色模式" : "深色模式";
                string msg = mode == ThemeMode.Light ? "已切换为浅色主题" : "已切换为深色主题";
                ToastService.Show(title, msg);
            }

            _logger.Info($"apply mode={mode} changed={colorChanged} cursors={cursorsApplied} lock={lockSynced}");
            return new ThemeApplyResult(true, mode, colorChanged, wallpaperPath, lockSynced, cursorsApplied, "ok");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ApplyCursorsForCurrentModeAsync(CancellationToken ct = default)
    {
        if (!IsEnabled()) return false;
        await _gate.WaitAsync(ct);
        try
        {
            var cfg = LoadConfig();
            if (!cfg.GetBool("cursor.enabled", false)) return false;
            var state = WindowsColorModeService.GetCurrentState();
            ThemeMode mode = state.AppsUseLightTheme ? ThemeMode.Light : ThemeMode.Dark;
            return await ApplyCursorsCoreAsync(cfg, mode, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(bool Ok, string? WallpaperPath, bool LockScreenSynced, string? Error)> NextWallpaperAsync(CancellationToken ct = default)
    {
        if (!IsEnabled()) return (false, null, false, "module_disabled");
        await _gate.WaitAsync(ct);
        try
        {
            var cfg = LoadConfig();
            string dir = cfg.GetString("wallpaper.directory", "");
            var state = WindowsColorModeService.GetCurrentState();
            ThemeMode mode = state.AppsUseLightTheme ? ThemeMode.Light : ThemeMode.Dark;

            string? next = WallpaperLockScreenService.SelectNextWallpaper(dir, mode);
            if (string.IsNullOrWhiteSpace(next))
                return (false, null, false, "no_wallpaper_found");

            if (!WallpaperLockScreenService.SetDesktopWallpaper(next))
                return (false, next, false, "desktop_wallpaper_failed");

            bool lockSynced = true;
            string? lockError = null;
            if (cfg.GetBool("wallpaper.sync_lock_screen", false))
            {
                var res = await WallpaperLockScreenService.SyncLockScreenAsync(next, ct);
                lockSynced = res.Ok;
                lockError = res.Error;
            }
            _logger.Info($"next-wallpaper path={Path.GetFileName(next)} lock={lockSynced}");
            return (true, next, lockSynced, lockError);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> ApplyCursorsCoreAsync(TomlDocumentStore.TomlDocument cfg, ThemeMode mode, CancellationToken ct)
    {
        string explicitDir = mode == ThemeMode.Light
            ? cfg.GetString("cursor.light_dir", "")
            : cfg.GetString("cursor.dark_dir", "");
        string color = mode == ThemeMode.Light
            ? cfg.GetString("cursor.light_color", "light")
            : cfg.GetString("cursor.dark_color", "dark");
        string schemeName = mode == ThemeMode.Light
            ? cfg.GetString("cursor.light_scheme", "Cursor Concept 3 Light")
            : cfg.GetString("cursor.dark_scheme", "Cursor Concept 3 Dark");

        string cursorDir = !string.IsNullOrWhiteSpace(explicitDir)
            ? (Path.IsPathRooted(explicitDir) ? explicitDir : Path.Combine(_repoRoot, explicitDir))
            : Path.Combine(_repoRoot, "resources", "cursors", color);

        return await CursorSchemeService.ApplySchemeAsync(cursorDir, schemeName, ct);
    }

    private static string? ResolveWallpaperForMode(TomlDocumentStore.TomlDocument cfg, ThemeMode mode)
    {
        string dir = cfg.GetString("wallpaper.directory", "");
        string explicitFile = mode == ThemeMode.Light
            ? cfg.GetString("wallpaper.light_wallpaper", "")
            : cfg.GetString("wallpaper.dark_wallpaper", "");

        if (!string.IsNullOrWhiteSpace(explicitFile))
        {
            string candidate = Path.IsPathRooted(explicitFile)
                ? explicitFile
                : Path.Combine(dir, explicitFile);
            if (File.Exists(candidate)) return candidate;
        }
        return WallpaperLockScreenService.SelectNextWallpaper(dir, mode);
    }
}
