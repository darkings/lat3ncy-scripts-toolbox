using System.Text.Json;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Ops;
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
    readonly ToggleSwitch _autoSwitchToggle = new() { Header = "前台进程自动切换情景", OnContent = "开", OffContent = "关" };
    readonly ToggleSwitch _linkAudioToggle = new() { Header = "游戏模式联动连接耳机", OnContent = "开", OffContent = "关" };
    readonly ToggleSwitch _linkThemeToggle = new() { Header = "切换情景联动深浅色", OnContent = "开", OffContent = "关" };
    readonly TextBox _gamingProcsBox = new() { Header = "游戏进程名单（逗号分隔，如 cs2, valorant, dota2）", PlaceholderText = "留空不自动触发" };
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

        var rulesHeader = new TextBlock { Text = "情景自动化与联动（默认关闭）", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) };
        var togglesRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        togglesRow.Children.Add(_autoSwitchToggle);
        togglesRow.Children.Add(_linkAudioToggle);
        togglesRow.Children.Add(_linkThemeToggle);
        var saveRulesBtn = new Button { Content = "保存联动规则" };
        saveRulesBtn.Click += (_, _) => SaveRules();
        content.Children.Add(rulesHeader);
        content.Children.Add(togglesRow);
        content.Children.Add(_gamingProcsBox);
        content.Children.Add(saveRulesBtn);
        content.Children.Add(_feedback);
        LoadRules();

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

    void LoadRules()
    {
        try
        {
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            var rules = SceneProfileService.GetRules(repo);
            _autoSwitchToggle.IsOn = rules.AutoSwitchEnabled;
            _linkAudioToggle.IsOn = rules.LinkAudioOnScene;
            _linkThemeToggle.IsOn = rules.LinkThemeOnScene;
            _gamingProcsBox.Text = string.Join(", ", rules.GamingProcesses);
        }
        catch { }
    }

    void SaveRules()
    {
        try
        {
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            var existing = SceneProfileService.GetRules(repo);
            string[] gaming = (_gamingProcsBox.Text ?? "")
                .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            SceneProfileService.SaveRules(repo, existing with
            {
                AutoSwitchEnabled = _autoSwitchToggle.IsOn,
                LinkAudioOnScene = _linkAudioToggle.IsOn,
                LinkThemeOnScene = _linkThemeToggle.IsOn,
                GamingProcesses = gaming
            });
            _feedback.Severity = InfoBarSeverity.Success;
            _feedback.Message = "已保存情景联动与自动切换规则。";
            _feedback.IsOpen = true;
        }
        catch (Exception ex)
        {
            _feedback.Severity = InfoBarSeverity.Warning;
            _feedback.Message = "保存规则失败：" + ex.Message;
            _feedback.IsOpen = true;
        }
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
