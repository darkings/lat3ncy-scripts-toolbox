using System.Diagnostics;
using System.Runtime.InteropServices;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Ops;

namespace Lat3ncyToolbox.ImeHudWinUi;

/// <summary>
/// Opt-in foreground process watcher for Scene Engine 2.0.
/// Completely inert (zero Win32 calls) when `AutoSwitchEnabled` is false.
/// Never overrides or auto-restores manually activated scenes.
/// </summary>
internal sealed class SceneAutoSwitchService : IDisposable
{
    private readonly string _repoRoot;
    private readonly Timer _timer;
    private int _ticking;
    private bool _disposed;

    public SceneAutoSwitchService(string repoRoot)
    {
        _repoRoot = RepoLocator.CanonicalizePath(repoRoot);
        _timer = new Timer(_ => OnTick(), null, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(2500));
    }

    private void OnTick()
    {
        if (_disposed || Interlocked.Exchange(ref _ticking, 1) != 0)
            return;

        try
        {
            var rules = SceneProfileService.GetRules(_repoRoot);
            if (!rules.AutoSwitchEnabled)
                return;

            string? procName = TryGetForegroundProcessName();
            var (action, sceneId) = SceneProfileService.EvaluateAutoTrigger(_repoRoot, procName);
            if (action == "apply" && !string.IsNullOrEmpty(sceneId))
            {
                SceneProfileService.ApplySceneJson(_repoRoot, sceneId, autoTriggered: true);
                HudLog.Line($"scene-auto=apply scene={sceneId} proc={procName ?? ""}");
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
        _timer.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
