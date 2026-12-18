using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Lat3ncyToolbox.ImeHudWinUi;

/// <summary>One-click Scene Profiles card (Work / Presentation / Gaming + Restore) on the General page.</summary>
internal sealed class SceneProfileSettingsForm
{
    public Expander Root { get; }

    readonly CancellationToken _lifetime;
    readonly Func<Task> _onApplied;
    readonly TextBlock _summary = new() { Opacity = 0.78, TextWrapping = TextWrapping.Wrap };
    readonly Button _restore = new() { Content = "恢复切换前配置", IsEnabled = false };
    readonly Dictionary<string, Button> _sceneButtons = new(StringComparer.Ordinal);
    readonly InfoBar _feedback = new() { IsOpen = false, IsClosable = true };
    bool _busy;

    public SceneProfileSettingsForm(CancellationToken lifetime, Func<Task> onApplied)
    {
        _lifetime = lifetime;
        _onApplied = onApplied;

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(_summary);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var (id, label) in new[] { ("work", "办公模式"), ("presentation", "演示模式"), ("gaming", "游戏模式") })
        {
            var btn = new Button { Content = label };
            btn.Click += async (_, _) => await ApplyAsync(id);
            _sceneButtons[id] = btn;
            row.Children.Add(btn);
        }
        _restore.Click += async (_, _) => await RestoreAsync();
        row.Children.Add(_restore);
        content.Children.Add(row);
        content.Children.Add(_feedback);

        Root = new Expander
        {
            Header = "情景配置",
            IsExpanded = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 8, 0, 0),
            Content = content
        };

        _ = RefreshAsync();
    }

    async Task RefreshAsync()
    {
        try
        {
            var data = await PreferencesBridge.RunScenesAsync(null, _lifetime);
            Render(data);
        }
        catch (OperationCanceledException) { }
        catch { _summary.Text = "无法读取情景配置状态。"; }
    }

    void Render(JsonElement data)
    {
        string active = data.TryGetProperty("active", out var aEl) ? aEl.GetString() ?? "" : "";
        bool canRestore = data.TryGetProperty("can_restore", out var rEl) && rEl.GetBoolean();
        _restore.IsEnabled = !_busy && canRestore;

        string activeLabel = "";
        if (data.TryGetProperty("scenes", out var scenesEl) && scenesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in scenesEl.EnumerateArray())
            {
                string id = item.GetProperty("id").GetString() ?? "";
                string label = item.GetProperty("label").GetString() ?? id;
                string desc = item.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "";
                if (_sceneButtons.TryGetValue(id, out var btn))
                {
                    ToolTipService.SetToolTip(btn, desc);
                    btn.Content = id == active ? "✓ " + label : label;
                    btn.IsEnabled = !_busy;
                }
                if (id == active) activeLabel = label;
            }
        }
        _summary.Text = string.IsNullOrEmpty(activeLabel)
            ? "当前为自定义配置。切换情景时始终保留 CapsLock 基础键，并支持一键恢复。"
            : $"当前情景：{activeLabel}（切换前已备份原配置，可随时恢复）";
    }

    void SetBusy(bool busy)
    {
        _busy = busy;
        foreach (var btn in _sceneButtons.Values) btn.IsEnabled = !busy;
        if (busy) _restore.IsEnabled = false;
    }

    async Task ApplyAsync(string sceneId)
    {
        if (_busy) return;
        SetBusy(true);
        _feedback.IsOpen = false;
        try
        {
            var data = await PreferencesBridge.RunScenesAsync(new { action = "apply", scene = sceneId }, _lifetime);
            Render(data);
            await _onApplied();
            _feedback.Severity = InfoBarSeverity.Success;
            _feedback.Message = "已切换情景配置并同步更新快捷键与功能开关。";
            _feedback.IsOpen = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _feedback.Severity = InfoBarSeverity.Warning;
            _feedback.Message = ex.Message.StartsWith("hotkey_conflict_", StringComparison.Ordinal)
                ? "切换前检测到快捷键冲突，已中止。"
                : "切换情景失败，请稍后重试。";
            _feedback.IsOpen = true;
        }
        finally
        {
            SetBusy(false);
            await RefreshAsync();
        }
    }

    async Task RestoreAsync()
    {
        if (_busy) return;
        SetBusy(true);
        _feedback.IsOpen = false;
        try
        {
            var data = await PreferencesBridge.RunScenesAsync(new { action = "restore" }, _lifetime);
            Render(data);
            await _onApplied();
            _feedback.Severity = InfoBarSeverity.Success;
            _feedback.Message = "已恢复切换前的原始配置。";
            _feedback.IsOpen = true;
        }
        catch (OperationCanceledException) { }
        catch
        {
            _feedback.Severity = InfoBarSeverity.Warning;
            _feedback.Message = "恢复失败或没有可恢复的备份。";
            _feedback.IsOpen = true;
        }
        finally
        {
            SetBusy(false);
            await RefreshAsync();
        }
    }
}
