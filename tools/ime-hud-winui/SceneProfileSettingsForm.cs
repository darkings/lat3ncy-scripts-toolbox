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
    readonly StackPanel _scenesRow = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    readonly Button _restore = new() { Content = "恢复切换前配置", IsEnabled = false };
    readonly Dictionary<string, Button> _sceneButtons = new(StringComparer.Ordinal);
    readonly InfoBar _feedback = new() { IsOpen = false, IsClosable = true };
    readonly ToggleSwitch _autoSwitchToggle = SettingsUi.Toggle(false);
    readonly ToggleSwitch _extMonitorToggle = SettingsUi.Toggle(false);
    readonly ToggleSwitch _linkAudioToggle = SettingsUi.Toggle(false);
    readonly ToggleSwitch _linkThemeToggle = SettingsUi.Toggle(false);
    readonly ComboBox _previewSceneBox = new() { MinWidth = 140 };
    readonly List<string> _previewSceneIds = new();
    readonly ComboBox _batterySceneBox = new() { Header = "使用电池时自动切换情景", MinWidth = 180 };
    readonly TextBox _gamingProcsBox = new() { Header = "游戏进程名单（逗号分隔，如 cs2, valorant, dota2）", PlaceholderText = "留空不自动触发" };
    readonly TextBox _customIdBox = new() { PlaceholderText = "自定义 ID (英文/数字)", MinWidth = 0 };
    readonly TextBox _customLabelBox = new() { PlaceholderText = "显示名称", MinWidth = 0 };
    bool _busy;

    static readonly (string Id, string Label)[] BatteryChoices =
    [
        ("", "关闭"),
        ("work", "办公模式"),
        ("presentation", "演示模式"),
        ("gaming", "游戏模式")
    ];

    public SceneProfileSettingsForm(CancellationToken lifetime, Func<Task> onApplied)
    {
        _lifetime = lifetime;
        _onApplied = onApplied;

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(_summary);

        _restore.Click += async (_, _) => await RestoreAsync();
        content.Children.Add(_scenesRow);

        var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actionRow.Children.Add(_restore);
        actionRow.Children.Add(_previewSceneBox);
        var previewBtn = new Button { Content = "预览差异" };
        previewBtn.Click += async (_, _) =>
        {
            string targetId = _previewSceneBox.SelectedIndex >= 0 && _previewSceneBox.SelectedIndex < _previewSceneIds.Count
                ? _previewSceneIds[_previewSceneBox.SelectedIndex]
                : "presentation";
            await ShowDiffPreviewAsync(targetId);
        };
        actionRow.Children.Add(previewBtn);
        content.Children.Add(actionRow);

        var customRow = new Grid { ColumnSpacing = 8 };
        customRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        customRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        customRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        customRow.Children.Add(_customIdBox);
        Grid.SetColumn(_customLabelBox, 1);
        customRow.Children.Add(_customLabelBox);
        var saveCustomBtn = new Button { Content = "将当前开关存为情景" };
        saveCustomBtn.Click += async (_, _) => await SaveCustomSceneAsync();
        Grid.SetColumn(saveCustomBtn, 2);
        customRow.Children.Add(saveCustomBtn);
        content.Children.Add(customRow);

        var rulesHeader = new TextBlock { Text = "情景自动化与联动（默认关闭）", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) };
        var togglesList = new StackPanel { Spacing = 4 };
        togglesList.Children.Add(SettingsUi.Card(SettingsUi.Row("前台进程自动切换情景", _autoSwitchToggle)));
        togglesList.Children.Add(SettingsUi.Card(SettingsUi.Row("外接显示器自动切演示模式", _extMonitorToggle)));
        togglesList.Children.Add(SettingsUi.Card(SettingsUi.Row("游戏模式联动连接耳机", _linkAudioToggle)));
        togglesList.Children.Add(SettingsUi.Card(SettingsUi.Row("切换情景联动深浅色", _linkThemeToggle)));

        foreach (var (_, lbl) in BatteryChoices)
            _batterySceneBox.Items.Add(lbl);

        var saveRulesBtn = new Button { Content = "保存联动规则" };
        saveRulesBtn.Click += (_, _) => SaveRules();
        content.Children.Add(rulesHeader);
        content.Children.Add(togglesList);
        content.Children.Add(_batterySceneBox);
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

        string prevSelected = _previewSceneBox.SelectedIndex >= 0 && _previewSceneBox.SelectedIndex < _previewSceneIds.Count
            ? _previewSceneIds[_previewSceneBox.SelectedIndex]
            : "presentation";
        _scenesRow.Children.Clear();
        _sceneButtons.Clear();
        _previewSceneBox.Items.Clear();
        _previewSceneIds.Clear();
        string activeLabel = "";
        if (data.TryGetProperty("scenes", out var scenesEl) && scenesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in scenesEl.EnumerateArray())
            {
                string id = item.GetProperty("id").GetString() ?? "";
                string label = item.GetProperty("label").GetString() ?? id;
                string desc = item.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "";
                bool isCustom = item.TryGetProperty("custom", out var cEl) && cEl.GetBoolean();
                _previewSceneIds.Add(id);
                _previewSceneBox.Items.Add(label);

                var btn = new Button
                {
                    Content = id == active ? "✓ " + label : label,
                    IsEnabled = !_busy
                };
                ToolTipService.SetToolTip(btn, desc);
                string sceneId = id;
                btn.Click += async (_, _) => await ApplyAsync(sceneId);
                _sceneButtons[id] = btn;
                _scenesRow.Children.Add(btn);

                if (isCustom)
                {
                    var delBtn = new Button { Content = "×", IsEnabled = !_busy };
                    ToolTipService.SetToolTip(delBtn, $"删除自定义情景：{label}");
                    delBtn.Click += async (_, _) =>
                    {
                        string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
                        SceneProfileService.DeleteCustomScene(repo, sceneId);
                        await RefreshAsync();
                    };
                    _scenesRow.Children.Add(delBtn);
                }

                if (id == active) activeLabel = label;
            }
        }
        int selPreview = _previewSceneIds.FindIndex(x => string.Equals(x, prevSelected, StringComparison.OrdinalIgnoreCase));
        _previewSceneBox.SelectedIndex = selPreview >= 0 ? selPreview : (_previewSceneIds.Count > 0 ? 0 : -1);
        _summary.Text = string.IsNullOrEmpty(activeLabel)
            ? "当前为自定义配置。切换情景时始终保留 CapsLock 基础键，并支持一键恢复。"
            : $"当前情景：{activeLabel}（切换前已备份原配置，可随时恢复）";
    }

    async Task SaveCustomSceneAsync()
    {
        try
        {
            string id = (_customIdBox.Text ?? "").Trim().ToLowerInvariant();
            string label = string.IsNullOrWhiteSpace(_customLabelBox.Text) ? id : _customLabelBox.Text.Trim();
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            SceneProfileService.CaptureCurrentAsCustomScene(repo, id, label, "自定义保存的开关快照");
            _customIdBox.Text = "";
            _customLabelBox.Text = "";
            _feedback.Severity = InfoBarSeverity.Success;
            _feedback.Message = $"已保存自定义情景：{label}";
            _feedback.IsOpen = true;
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _feedback.Severity = InfoBarSeverity.Warning;
            _feedback.Message = "保存自定义情景失败：" + ex.Message;
            _feedback.IsOpen = true;
        }
    }

    async Task ShowDiffPreviewAsync(string sceneId)
    {
        try
        {
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            var diffs = SceneProfileService.PreviewSceneDiff(repo, sceneId);
            string body = diffs.Count == 0
                ? "当前配置与目标情景无差异。"
                : string.Join("\n", diffs.Select(d => $"{d.Key}: {(d.Current ? "开" : "关")} → {(d.Target ? "开" : "关")}"));
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = $"切换差异预览（{sceneId}）",
                Content = new ScrollViewer { MaxHeight = 320, Content = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap } },
                CloseButtonText = "关闭"
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            _feedback.Severity = InfoBarSeverity.Warning;
            _feedback.Message = "预览失败：" + ex.Message;
            _feedback.IsOpen = true;
        }
    }

    void LoadRules()
    {
        try
        {
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            var rules = SceneProfileService.GetRules(repo);
            _autoSwitchToggle.IsOn = rules.AutoSwitchEnabled;
            _extMonitorToggle.IsOn = rules.AutoPresentationOnExternalMonitor;
            _linkAudioToggle.IsOn = rules.LinkAudioOnScene;
            _linkThemeToggle.IsOn = rules.LinkThemeOnScene;
            _gamingProcsBox.Text = string.Join(", ", rules.GamingProcesses);
            int idx = Array.FindIndex(BatteryChoices, c => string.Equals(c.Id, rules.AutoSceneOnBattery, StringComparison.OrdinalIgnoreCase));
            _batterySceneBox.SelectedIndex = idx >= 0 ? idx : 0;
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
            int selIdx = Math.Clamp(_batterySceneBox.SelectedIndex, 0, BatteryChoices.Length - 1);
            SceneProfileService.SaveRules(repo, existing with
            {
                AutoSwitchEnabled = _autoSwitchToggle.IsOn,
                AutoPresentationOnExternalMonitor = _extMonitorToggle.IsOn,
                AutoSceneOnBattery = BatteryChoices[selIdx].Id,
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
