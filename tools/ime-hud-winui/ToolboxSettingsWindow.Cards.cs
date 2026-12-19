using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;
using Lat3ncyToolbox.Core.Theme;
using Lat3ncyToolbox.Core.Translate;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Lat3ncyToolbox.ImeHudWinUi;

internal sealed partial class ToolboxSettingsWindow
{
    StackPanel CreateThemeQuickActions()
    {
        var feedback = SettingsUi.Hint("点击可立即预览主题、壁纸或鼠标指针效果，无需等待定时切换。");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        void AddAction(string label, Func<ThemeSchedulerEngine, CancellationToken, Task<string>> run)
        {
            var btn = new Button { Content = label };
            btn.Click += async (_, _) =>
            {
                btn.IsEnabled = false;
                feedback.Text = "正在执行：" + label + "…";
                try
                {
                    string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
                    var engine = new ThemeSchedulerEngine(repo);
                    string msg = await Task.Run(() => run(engine, _lifetime.Token), _lifetime.Token);
                    feedback.Text = msg;
                }
                catch (Exception ex) { feedback.Text = "操作失败：" + ex.Message; }
                finally { btn.IsEnabled = true; }
            };
            row.Children.Add(btn);
        }
        AddAction("切浅色", async (e, ct) => { var r = await e.ApplyModeAsync(ThemeMode.Light, true, ct); return r.Applied ? "已切换到浅色模式" : ("切换失败：" + r.Summary); });
        AddAction("切深色", async (e, ct) => { var r = await e.ApplyModeAsync(ThemeMode.Dark, true, ct); return r.Applied ? "已切换到深色模式" : ("切换失败：" + r.Summary); });
        AddAction("下一张壁纸", async (e, ct) => { var r = await e.NextWallpaperAsync(ct); return r.Ok ? "已切换壁纸" : ("壁纸切换失败：" + r.Error); });
        AddAction("重刷鼠标方案", async (e, ct) => { bool ok = await e.ApplyCursorsForCurrentModeAsync(ct); return ok ? "已按当前模式重刷鼠标方案" : "鼠标联动未启用或目录为空"; });
        var inner = new StackPanel { Spacing = 8 };
        inner.Children.Add(new TextBlock { Text = "立即操作", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        inner.Children.Add(row);
        inner.Children.Add(feedback);
        return new StackPanel { Padding = new Thickness(24, 0, 24, 8), Children = { SettingsUi.Card(inner) } };
    }

    StackPanel CreateTranslationHistoryCard()
    {
        var store = TranslationHistoryService.Load();
        var toggle = SettingsUi.Toggle(store.Enabled);
        var state = SettingsUi.Hint($"仅保存在本机 LocalAppData（最多 {TranslationHistoryService.MaxEntries} 条，不写入仓库）；当前已保存 {store.Entries.Count} 条记录。");
        var clearBtn = new Button { Content = "清空历史记录", IsEnabled = store.Entries.Count > 0 };

        toggle.Toggled += (_, _) =>
        {
            TranslationHistoryService.SetEnabled(toggle.IsOn);
            var latest = TranslationHistoryService.Load();
            state.Text = $"仅保存在本机 LocalAppData（最多 {TranslationHistoryService.MaxEntries} 条，不写入仓库）；当前已保存 {latest.Entries.Count} 条记录。";
            clearBtn.IsEnabled = latest.Entries.Count > 0;
        };
        clearBtn.Click += (_, _) =>
        {
            TranslationHistoryService.Clear();
            state.Text = $"已清空本机翻译历史（最多保留 {TranslationHistoryService.MaxEntries} 条）。";
            clearBtn.IsEnabled = false;
        };

        var inner = new StackPanel { Spacing = 8 };
        inner.Children.Add(SettingsUi.Row("记录本机翻译历史", toggle, "开启后可在翻译面板「更多操作 → 最近历史」中一键回看。"));
        inner.Children.Add(state);
        inner.Children.Add(clearBtn);
        return new StackPanel { Padding = new Thickness(24, 0, 24, 8), Children = { SettingsUi.Card(inner) } };
    }

    Expander CreateConfigTransferCard()
    {
        var feedback = SettingsUi.Hint("导出脱敏配置包（不含任何密钥、日志或本机私有路径）；导入前会先预览变更项。");
        var exportBtn = new Button { Content = "导出配置包…" };
        var importBtn = new Button { Content = "导入配置包…" };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(exportBtn);
        actions.Children.Add(importBtn);

        static async Task<(int Code, string Stdout)> RunTransferAsync(string repo, string args, CancellationToken ct)
        {
            string script = Path.Combine(repo, "tools", "toolbox_config_transfer.py");
            var psi = new ProcessStartInfo("python.exe", $"\"{script}\" {args}")
            {
                WorkingDirectory = repo,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("python_launch_failed");
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            string stdout = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            _ = await errTask;
            return (proc.ExitCode, stdout);
        }

        exportBtn.Click += async (_, _) =>
        {
            exportBtn.IsEnabled = importBtn.IsEnabled = false;
            try
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(AppWindow.Id)
                {
                    SuggestedFileName = "lat3ncy-toolbox-config"
                };
                picker.FileTypeChoices.Add("JSON 配置包", new List<string> { ".json" });
                var picked = await picker.PickSaveFileAsync();
                if (picked == null) return;

                feedback.Text = "正在导出脱敏配置包…";
                string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
                var (code, stdout) = await Task.Run(() => RunTransferAsync(repo, "--export", _lifetime.Token), _lifetime.Token);
                if (code != 0 || string.IsNullOrWhiteSpace(stdout))
                {
                    feedback.Text = "导出失败，请检查 Python 运行环境。";
                    return;
                }
                AtomicFile.WriteTextAtomic(picked.Path, stdout);
                feedback.Text = "已导出配置包：" + Path.GetFileName(picked.Path);
            }
            catch (Exception ex) { feedback.Text = "导出失败：" + ex.Message; }
            finally { exportBtn.IsEnabled = importBtn.IsEnabled = true; }
        };

        importBtn.Click += async (_, _) =>
        {
            exportBtn.IsEnabled = importBtn.IsEnabled = false;
            try
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(AppWindow.Id);
                picker.FileTypeFilter.Add(".json");
                var picked = await picker.PickSingleFileAsync();
                if (picked == null) return;

                feedback.Text = "正在预览配置变更…";
                string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
                string quoted = ProcessIdentity.QuoteCommandLineArg(picked.Path);
                var (pCode, pOut) = await Task.Run(() => RunTransferAsync(repo, $"--preview {quoted}", _lifetime.Token), _lifetime.Token);
                if (pCode != 0 || string.IsNullOrWhiteSpace(pOut))
                {
                    feedback.Text = "配置包无效或无法读取。";
                    return;
                }
                using var previewDoc = JsonDocument.Parse(pOut);
                var previewObj = previewDoc.RootElement.GetProperty("preview");
                int changeCount = previewObj.GetProperty("changes").GetArrayLength();
                if (changeCount == 0)
                {
                    feedback.Text = "配置包与当前设置完全一致，无需导入。";
                    return;
                }

                var confirm = new ContentDialog
                {
                    XamlRoot = ((FrameworkElement)Content).XamlRoot,
                    Title = "确认导入配置包",
                    Content = $"即将更新 {changeCount} 项非密钥配置（来源：{Path.GetFileName(picked.Path)}）。密钥与本机私有路径不会被覆盖。",
                    PrimaryButtonText = "确认导入",
                    CloseButtonText = "取消"
                };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary)
                {
                    feedback.Text = "已取消导入。";
                    return;
                }

                feedback.Text = "正在应用配置包…";
                var (aCode, _) = await Task.Run(() => RunTransferAsync(repo, $"--apply {quoted}", _lifetime.Token), _lifetime.Token);
                if (aCode != 0)
                {
                    feedback.Text = "导入失败，原配置未受破坏。";
                    return;
                }
                _pages.Clear(); _moduleForms.Clear(); _preferenceForms.Clear(); _controlForms.Clear();
                feedback.Text = $"已成功导入 {changeCount} 项配置，切换页面即可看到最新值。";
            }
            catch (Exception ex) { feedback.Text = "导入失败：" + ex.Message; }
            finally { exportBtn.IsEnabled = importBtn.IsEnabled = true; }
        };

        var inner = new StackPanel { Spacing = 8 };
        inner.Children.Add(actions);
        inner.Children.Add(feedback);
        return new Expander
        {
            Header = "配置迁移（导出 / 导入）",
            Content = inner,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
    }
}
