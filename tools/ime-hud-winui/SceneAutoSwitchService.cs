using System.Diagnostics;
using System.Runtime.InteropServices;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Ops;

namespace Lat3ncyToolbox.ImeHudWinUi;

/// <summary>
/// Event-aware foreground process watcher for Scene Engine 2.0.
/// Completely zero-wakeup when all auto-switch rules are disabled: watches `.toolbox-state\scene-rules.json`
/// via `FileSystemWatcher` and only arms the 2.5s poll timer while at least one auto rule is active.
/// </summary>
internal sealed class SceneAutoSwitchService : IDisposable
{
    private const int PollIntervalMs = 2500;

    private readonly string _repoRoot;
    private readonly string _stateDir;
    private readonly string _rulesPath;
    private readonly Timer _timer;
    private readonly FileSystemWatcher? _watcher;
    private readonly object _gate = new();

    private SceneProfileService.SceneAutoRules _cachedRules = new(false, [], [], false, false, false, "");
    private long _lastRulesMtimeTicks = -1;
    private long _lastRulesSize = -1;
    private int _ticking;
    private bool _disposed;

    public SceneAutoSwitchService(string repoRoot)
    {
        _repoRoot = RepoLocator.CanonicalizePath(repoRoot);
        _stateDir = Path.Combine(_repoRoot, ".toolbox-state");
        _rulesPath = Path.Combine(_stateDir, "scene-rules.json");
        _timer = new Timer(_ => OnTick(), null, Timeout.Infinite, Timeout.Infinite);

        try
        {
            Directory.CreateDirectory(_stateDir);
            _watcher = new FileSystemWatcher(_stateDir, "scene-rules.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true
            };
            _watcher.Changed += OnRulesFileChanged;
            _watcher.Created += OnRulesFileChanged;
            _watcher.Renamed += OnRulesFileChanged;
            _watcher.Deleted += OnRulesFileChanged;
        }
        catch (Exception ex)
        {
            HudLog.Line("scene-auto-watcher-err=" + ex.GetType().Name);
        }

        RefreshRulesAndTimer(initial: true);
    }

    private void OnRulesFileChanged(object sender, FileSystemEventArgs e)
    {
        if (_disposed) return;
        RefreshRulesAndTimer(initial: false);
    }

    private static bool AnyRuleEnabled(SceneProfileService.SceneAutoRules rules) =>
        rules.AutoSwitchEnabled
        || rules.AutoPresentationOnExternalMonitor
        || !string.IsNullOrWhiteSpace(rules.AutoSceneOnBattery);

    private void RefreshRulesAndTimer(bool initial)
    {
        if (_disposed) return;
        bool active;
        lock (_gate)
        {
            try
            {
                var fi = new FileInfo(_rulesPath);
                long mtime = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0;
                long size = fi.Exists ? fi.Length : 0;
                if (initial || mtime != _lastRulesMtimeTicks || size != _lastRulesSize)
                {
                    _cachedRules = SceneProfileService.GetRules(_repoRoot);
                    _lastRulesMtimeTicks = mtime;
                    _lastRulesSize = size;
                }
            }
            catch { }
            active = AnyRuleEnabled(_cachedRules);
        }

        try
        {
            if (active)
                _timer.Change(initial ? 5000 : 250, PollIntervalMs);
            else
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch (ObjectDisposedException) { }
    }

    private void OnTick()
    {
        if (_disposed || Interlocked.Exchange(ref _ticking, 1) != 0)
            return;

        try
        {
            SceneProfileService.SceneAutoRules rules;
            lock (_gate) { rules = _cachedRules; }
            if (!AnyRuleEnabled(rules))
            {
                try { _timer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                return;
            }

            string? procName = rules.AutoSwitchEnabled ? TryGetForegroundProcessName() : null;
            int monitorCount = rules.AutoPresentationOnExternalMonitor ? Math.Max(1, GetSystemMetrics(80)) : 1;
            bool? onAcPower = !string.IsNullOrWhiteSpace(rules.AutoSceneOnBattery) ? TryIsOnAcPower() : null;
            var (action, sceneId) = SceneProfileService.EvaluateAutoTrigger(_repoRoot, procName, monitorCount, onAcPower);
            if (action == "apply" && !string.IsNullOrEmpty(sceneId))
            {
                SceneProfileService.ApplySceneJson(_repoRoot, sceneId, autoTriggered: true);
                HudLog.Line($"scene-auto=apply scene={sceneId} proc={procName ?? ""} monitors={monitorCount} ac={onAcPower?.ToString() ?? "n/a"}");
            }
            else if (action == "restore")
            {
                SceneProfileService.RestoreJson(_repoRoot);
                HudLog.Line($"scene-auto=restore proc={procName ?? ""}");
            }
        }
        catch (Exception ex)
        {
            HudLog.Line("scene-auto-error=" + ex.GetType().Name);
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }

    private static string? TryGetForegroundProcessName()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return null;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
        }
        _timer.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    private static bool? TryIsOnAcPower()
    {
        if (!GetSystemPowerStatus(out var s)) return null;
        return s.ACLineStatus switch { 1 => true, 0 => false, _ => null };
    }
}
