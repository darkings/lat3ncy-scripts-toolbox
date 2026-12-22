using System.Runtime.InteropServices;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Theme;

namespace Lat3ncyToolbox.ImeHudWinUi;

/// <summary>
/// Scheme A hosted Theme Scheduler running inside the resident ImeHudWinUi process.
/// Eliminates all 5 Theme Windows Scheduled Tasks and 5 VBS shims:
/// - Single-shot exact timer for sunrise/sunset transitions (never wakes sleeping laptop!)
/// - WTSRegisterSessionNotification (`WTS_SESSION_UNLOCK` / `WTS_CONSOLE_CONNECT`) for instant cursor reapply
/// - Power resume (`WM_POWERBROADCAST`) and clock change (`SystemEvents.TimeChanged`) reconciliation
/// </summary>
internal sealed class ThemeHostedService : IDisposable
{
    public const uint WM_WTSSESSION_CHANGE = 0x02B1;
    public const uint WM_TIMECHANGE = 0x001E;
    private const int NOTIFY_FOR_THIS_SESSION = 0;
    private const int WTS_CONSOLE_CONNECT = 0x1;
    private const int WTS_SESSION_UNLOCK = 0x8;

    private readonly IntPtr _hwnd;
    private readonly ThemeSchedulerEngine _engine;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _reconcileGate = new(1, 1);
    private readonly Timer _transitionTimer;
    private bool _wtsRegistered;
    private bool _disposed;

    public ThemeHostedService(IntPtr hostHwnd)
    {
        _hwnd = hostHwnd;
        string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
        _engine = new ThemeSchedulerEngine(repo);
        _transitionTimer = new Timer(_ => OnTimerFired(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        try
        {
            _wtsRegistered = WTSRegisterSessionNotification(_hwnd, NOTIFY_FOR_THIS_SESSION);
            HudLog.Line("theme-hosted-wts ok=" + _wtsRegistered);
        }
        catch (Exception ex)
        {
            HudLog.Line("theme-hosted-wts-failed=" + ex.GetType().Name);
        }

        // Reconcile shortly after startup (after Explorer/DWM settle) and arm next transition timer.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _cts.Token);
                await ReconcileAndArmAsync("startup");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { HudLog.Line("theme-hosted-startup-err=" + ex.GetType().Name); }
        });
    }

    public bool HandleWindowMessage(uint msg, IntPtr wParam)
    {
        if (_disposed) return false;

        if (msg == WM_WTSSESSION_CHANGE)
        {
            int code = wParam.ToInt32();
            if (code is WTS_SESSION_UNLOCK or WTS_CONSOLE_CONNECT)
            {
                HudLog.Line("theme-hosted-unlock code=" + code);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(350, _cts.Token);
                        await _engine.ApplyCursorsForCurrentModeAsync(_cts.Token);
                        await ReconcileAndArmAsync("unlock");
                    }
                    catch { }
                });
            }
            return true;
        }
        if (msg == WM_TIMECHANGE)
        {
            _ = Task.Run(() => ReconcileAndArmAsync("time-changed"));
            return false;
        }
        return false;
    }

    public void OnPowerResume()
    {
        if (_disposed) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), _cts.Token);
                await ReconcileAndArmAsync("power-resume");
            }
            catch { }
        });
    }

    public async Task<bool> ReloadScheduleNowAsync()
    {
        if (_disposed || _cts.IsCancellationRequested) return false;
        await ReconcileAndArmAsync("rpc-reload");
        return !_disposed;
    }

    private void OnTimerFired()
    {
        if (_disposed) return;
        _ = Task.Run(() => ReconcileAndArmAsync("scheduled-transition"));
    }

    private async Task ReconcileAndArmAsync(string reason)
    {
        if (_disposed || _cts.IsCancellationRequested) return;
        bool entered = false;
        try
        {
            await _reconcileGate.WaitAsync(_cts.Token);
            entered = true;
            if (_disposed || _cts.IsCancellationRequested) return;

            if (_engine.IsEnabled())
            {
                var res = await _engine.ReconcileCurrentAsync(force: false, _cts.Token);
                HudLog.Line($"theme-hosted reconcile reason={reason} mode={res.Mode} changed={res.ColorChanged}");
            }

            var (today, tomorrow) = await _engine.ComputeSchedulePairAsync(DateTimeOffset.Now, _cts.Token);
            DateTimeOffset nextUtc = SunScheduleCalculator.GetNextTransitionUtc(DateTimeOffset.Now, today, tomorrow);
            TimeSpan delay = nextUtc - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
            if (delay < TimeSpan.FromSeconds(30)) delay = TimeSpan.FromSeconds(30);
            if (delay > TimeSpan.FromHours(24)) delay = TimeSpan.FromHours(12);

            if (!_disposed)
                _transitionTimer.Change(delay, Timeout.InfiniteTimeSpan);
        }
        catch (OperationCanceledException) { }
        catch (UnauthorizedAccessException ex)
        {
            HudLog.Line($"theme-hosted-error reason={reason} kind=UnauthorizedAccessException hint=low-integrity-or-acl msg={ex.Message}");
            if (!_disposed)
                _transitionTimer.Change(TimeSpan.FromMinutes(15), Timeout.InfiniteTimeSpan);
        }
        catch (Exception ex)
        {
            HudLog.Line($"theme-hosted-error reason={reason} kind={ex.GetType().Name} msg={ex.Message}");
            if (!_disposed)
                _transitionTimer.Change(TimeSpan.FromMinutes(15), Timeout.InfiniteTimeSpan);
        }
        finally
        {
            if (entered) _reconcileGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _transitionTimer.Dispose();
        if (_wtsRegistered && _hwnd != IntPtr.Zero)
        {
            try { WTSUnRegisterSessionNotification(_hwnd); } catch { }
            _wtsRegistered = false;
        }
        _cts.Dispose();
        _reconcileGate.Dispose();
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSRegisterSessionNotification(IntPtr hWnd, int dwFlags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);
}
