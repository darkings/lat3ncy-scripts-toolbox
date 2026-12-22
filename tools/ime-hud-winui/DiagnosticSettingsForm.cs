using System.Text.Json;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Ops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Lat3ncyToolbox.ImeHudWinUi;

/// <summary>User-requested read-only metadata; never launches or restarts a feature.</summary>
internal sealed class DiagnosticSettingsForm
{
    public Expander Root { get; }
    readonly Button _refresh = new() { Content = "刷新状态", HorizontalAlignment = HorizontalAlignment.Left };
    readonly Button _doctor = new() { Content = "深度体检", HorizontalAlignment = HorizontalAlignment.Left };
    readonly Button _copyDoctor = new() { Content = "复制体检摘要", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Left };
    readonly TextBlock _summary = SettingsUi.Hint("按「刷新状态」检查后台进程，按「深度体检」校验二进制、常驻进程（含 RGB）、RPC、PowerPolicy 主体与同步、Python 3.14、TOML 及 DPAPI 保险库。不读取或导出任何密钥与正文。");
    readonly StackPanel _rows = new() { Spacing = 4 };
    readonly StackPanel _doctorRows = new() { Spacing = 4 };
    readonly CancellationToken _lifetime;
    DoctorReport? _lastReport;
    public DiagnosticSettingsForm(CancellationToken lifetime)
    {
        _lifetime = lifetime;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(_refresh);
        buttons.Children.Add(_doctor);
        buttons.Children.Add(_copyDoctor);
        var content = new StackPanel { Spacing = 12 }; content.Children.Add(_summary); content.Children.Add(buttons); content.Children.Add(_rows); content.Children.Add(_doctorRows);
        Root = new Expander { Header = "运行状态与版本", Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetName(_refresh, "刷新工具箱运行状态");
        AutomationProperties.SetName(_doctor, "运行工具箱深度体检");
        AutomationProperties.SetName(_copyDoctor, "复制脱敏体检摘要");
        _refresh.Click += async (_, _) => await RefreshAsync();
        _doctor.Click += async (_, _) => await RunDoctorAsync();
        _copyDoctor.Click += (_, _) => CopyDoctorSummary();
    }
    async Task RefreshAsync()
    {
        if (!_refresh.IsEnabled) return;
        _refresh.IsEnabled = false; _summary.Text = "正在检查本机运行状态…";
        try
        {
            JsonElement data = await PreferencesBridge.RunStatusAsync(_lifetime);
            if (_lifetime.IsCancellationRequested) return;
            _rows.Children.Clear();
            foreach (var item in data.GetProperty("components").EnumerateArray())
            {
                string state = item.GetProperty("state").GetString() ?? "";
                var text = new TextBlock { Text = StateLabel(state), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
                _rows.Children.Add(SettingsUi.Card(SettingsUi.Row(item.GetProperty("label").GetString()!, text)));
            }
            string commit = data.GetProperty("commit").GetString() ?? "";
            string stamp = data.GetProperty("source_stamp").GetString() ?? "";
            _rows.Children.Add(SettingsUi.Hint("仓库版本：" + (commit.Length == 40 ? commit[..8] : "无法确认") + " · 界面构建：" + (stamp.Length == 64 ? stamp[..12] : "尚无构建标记")));
            _summary.Text = "本机元数据检查完成。氛围灯仅检查进程，云端可用性与硬件效果需另行验证。";
        }
        catch (OperationCanceledException) { }
        catch { if (!_lifetime.IsCancellationRequested) _summary.Text = "暂时无法读取运行状态，可稍后刷新。设置仍可正常修改。"; }
        finally { _refresh.IsEnabled = true; }
    }
    async Task RunDoctorAsync()
    {
        if (!_doctor.IsEnabled) return;
        _doctor.IsEnabled = false; _summary.Text = "正在执行本机深度体检…";
        try
        {
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            DoctorReport report = await Task.Run(() => ToolboxDoctorService.Run(repo, probeRpc: false), _lifetime);
            if (_lifetime.IsCancellationRequested) return;
            _lastReport = report;
            _copyDoctor.IsEnabled = true;
            _doctorRows.Children.Clear();
            foreach (var check in report.Checks)
            {
                string statusText = check.Status switch
                {
                    "ok" => "通过",
                    "warn" => "提醒",
                    "fail" => "异常",
                    _ => "信息"
                };
                string brushKey = check.Status switch
                {
                    "ok" => "SystemFillColorSuccessBrush",
                    "warn" => "SystemFillColorCautionBrush",
                    "fail" => "SystemFillColorCriticalBrush",
                    _ => "TextFillColorSecondaryBrush"
                };
                var badge = new TextBlock { Text = statusText, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
                if (Application.Current.Resources.TryGetValue(brushKey, out object? res) && res is Microsoft.UI.Xaml.Media.Brush brush)
                    badge.Foreground = brush;
                string description = string.IsNullOrEmpty(check.Detail) ? check.Summary : check.Summary + " — " + check.Detail;
                _doctorRows.Children.Add(SettingsUi.Card(SettingsUi.Row(check.Category + " · " + check.Id, badge, description)));
            }
            _summary.Text = $"深度体检完成：通过 {report.OkCount} / 提醒 {report.WarnCount} / 异常 {report.FailCount}";
        }
        catch (OperationCanceledException) { }
        catch { if (!_lifetime.IsCancellationRequested) _summary.Text = "暂时无法执行深度体检，可稍后重试。"; }
        finally { _doctor.IsEnabled = true; }
    }
    void CopyDoctorSummary()
    {
        if (_lastReport == null) return;
        var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
        pkg.SetText(ToolboxDoctorService.FormatText(_lastReport));
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
        _summary.Text = "已复制脱敏体检摘要到剪贴板。";
    }
    internal static string StateLabel(string state) => state switch
    {
        "running" => "运行中", "not-running" or "missing" => "未运行", "ambiguous" => "发现多个进程",
        "outdated" => "运行中，版本待更新", "disabled" => "功能已关闭", "unresponsive" => "进程无响应", _ => "无法确认",
    };
}
