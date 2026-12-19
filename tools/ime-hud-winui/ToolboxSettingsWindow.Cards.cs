using Lat3ncyToolbox.Core.Config;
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
}
