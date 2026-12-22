using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Ops;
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
        var state = SettingsUi.Hint($"仅保存在本机 LocalAppData（最多 {TranslationHistoryService.MaxEntries} 条，收藏项受保护不被淘汰）；当前共 {store.Entries.Count} 条。");
        var searchBox = new TextBox { PlaceholderText = "搜索原文或译文…", MinWidth = 200 };
        var favOnly = new CheckBox { Content = "仅看收藏", IsChecked = false };
        var listPanel = new StackPanel { Spacing = 6 };
        var listScroll = new ScrollViewer { MaxHeight = 240, Content = listPanel };
        var exportMdBtn = new Button { Content = "导出 Markdown" };
        var exportCsvBtn = new Button { Content = "导出 Anki CSV" };
        var clearBtn = new Button { Content = "清空历史记录", IsEnabled = store.Entries.Count > 0 };

        void RebuildHistory()
        {
            var items = TranslationHistoryService.Search(searchBox.Text, favOnly.IsChecked == true);
            var latest = TranslationHistoryService.Load();
            state.Text = $"仅保存在本机 LocalAppData（最多 {TranslationHistoryService.MaxEntries} 条，收藏项受保护）；当前共 {latest.Entries.Count} 条，筛选显示 {items.Count} 条。";
            clearBtn.IsEnabled = latest.Entries.Count > 0;
            exportMdBtn.IsEnabled = exportCsvBtn.IsEnabled = items.Count > 0;
            listPanel.Children.Clear();

            if (items.Count == 0)
            {
                listPanel.Children.Add(SettingsUi.Hint("暂无匹配记录。"));
                return;
            }
            foreach (var entry in items.Take(30))
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                string srcPrev = entry.Source.Length > 48 ? entry.Source[..48] + "…" : entry.Source;
                string resPrev = entry.Result.Length > 48 ? entry.Result[..48] + "…" : entry.Result;
                row.Children.Add(new TextBlock
                {
                    Text = $"{(entry.Favorite ? "★ " : "")}{srcPrev.Replace('\n', ' ')}  →  {resPrev.Replace('\n', ' ')}",
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                });
                var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                string eid = entry.Id;
                string copyText = TranslationHistoryService.FormatBilingualPlain(entry.Source, entry.Result);
                var starBtn = new Button { Content = entry.Favorite ? "★" : "☆" };
                ToolTipService.SetToolTip(starBtn, entry.Favorite ? "取消收藏" : "收藏");
                starBtn.Click += (_, _) => { TranslationHistoryService.ToggleFavorite(eid); RebuildHistory(); };
                var copyBtn = new Button { Content = "复制" };
                copyBtn.Click += (_, _) =>
                {
                    var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    pkg.SetText(copyText);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
                    state.Text = "已复制原文与译文。";
                };
                var delBtn = new Button { Content = "删除" };
                delBtn.Click += (_, _) => { TranslationHistoryService.DeleteEntry(eid); RebuildHistory(); };
                btns.Children.Add(starBtn);
                btns.Children.Add(copyBtn);
                btns.Children.Add(delBtn);
                Grid.SetColumn(btns, 1);
                row.Children.Add(btns);
                listPanel.Children.Add(row);
            }
        }

        toggle.Toggled += (_, _) => { TranslationHistoryService.SetEnabled(toggle.IsOn); RebuildHistory(); };
        searchBox.TextChanged += (_, _) => RebuildHistory();
        favOnly.Checked += (_, _) => RebuildHistory();
        favOnly.Unchecked += (_, _) => RebuildHistory();
        clearBtn.Click += (_, _) => { TranslationHistoryService.Clear(); RebuildHistory(); };

        exportMdBtn.Click += async (_, _) =>
        {
            var items = TranslationHistoryService.Search(searchBox.Text, favOnly.IsChecked == true);
            if (items.Count == 0) return;
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(AppWindow.Id) { SuggestedFileName = "translation-history" };
            picker.FileTypeChoices.Add("Markdown", new List<string> { ".md" });
            var picked = await picker.PickSaveFileAsync();
            if (picked == null) return;
            AtomicFile.WriteTextAtomic(picked.Path, TranslationHistoryService.ExportBatchMarkdown(items));
            state.Text = $"已导出 {items.Count} 条记录至 {Path.GetFileName(picked.Path)}";
        };
        exportCsvBtn.Click += async (_, _) =>
        {
            var items = TranslationHistoryService.Search(searchBox.Text, favOnly.IsChecked == true);
            if (items.Count == 0) return;
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(AppWindow.Id) { SuggestedFileName = "translation-anki" };
            picker.FileTypeChoices.Add("Anki CSV", new List<string> { ".csv" });
            var picked = await picker.PickSaveFileAsync();
            if (picked == null) return;
            AtomicFile.WriteTextAtomic(picked.Path, TranslationHistoryService.ExportAnkiCsv(items));
            state.Text = $"已导出 {items.Count} 条 Anki CSV 至 {Path.GetFileName(picked.Path)}";
        };

        var filterRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        filterRow.Children.Add(searchBox);
        filterRow.Children.Add(favOnly);
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        btnRow.Children.Add(exportMdBtn);
        btnRow.Children.Add(exportCsvBtn);
        btnRow.Children.Add(clearBtn);

        RebuildHistory();
        var inner = new StackPanel { Spacing = 8 };
        inner.Children.Add(SettingsUi.Row("记录本机翻译历史", toggle, "开启后可在翻译面板「更多操作 → 最近历史」中一键回看，并支持检索/收藏/导出。"));
        inner.Children.Add(state);
        inner.Children.Add(filterRow);
        inner.Children.Add(listScroll);
        inner.Children.Add(btnRow);
        return new StackPanel { Padding = new Thickness(24, 0, 24, 8), Children = { SettingsUi.Card(inner) } };
    }

    Expander CreateAiPromptsCard()
    {
        var listPanel = new StackPanel { Spacing = 6 };
        var feedback = SettingsUi.Hint("自定义翻译面板「AI 快捷指令」菜单中的提示词预设（保存到 tools/translate/config.toml 的 [ai_prompts] 段）。");
        var idBox = new TextBox { PlaceholderText = "ID（如 sql）", MinWidth = 110 };
        var labelBox = new TextBox { PlaceholderText = "菜单标题（如 生成 SQL）", MinWidth = 150 };
        var promptBox = new TextBox { PlaceholderText = "System Prompt 内容", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 56 };
        var addBtn = new Button { Content = "保存预设" };
        var resetBtn = new Button { Content = "恢复内置默认" };

        List<AiPromptPreset> LoadCustomOnly(string repo)
        {
            var builtInIds = TranslationEngine.BuiltInAiPresets.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var cfg = TomlDocumentStore.LoadFile(Path.Combine(repo, "tools", "translate", "config.toml"));
            var custom = new List<AiPromptPreset>();
            foreach (var (key, entry) in cfg.Entries)
            {
                if (!key.StartsWith("ai_prompts.", StringComparison.Ordinal) || entry.Value is not string raw) continue;
                string id = key["ai_prompts.".Length..].Trim().ToLowerInvariant();
                string label = id, prompt = raw.Trim();
                int bar = prompt.IndexOf('|');
                if (bar > 0 && bar < prompt.Length - 1) { label = prompt[..bar].Trim(); prompt = prompt[(bar + 1)..].Trim(); }
                custom.Add(new AiPromptPreset(id, label, prompt));
            }
            _ = builtInIds;
            return custom;
        }

        void RebuildPrompts()
        {
            listPanel.Children.Clear();
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            var all = new TranslationEngine(repo).GetAiPromptPresets();
            var custom = LoadCustomOnly(repo);
            var customIds = custom.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var p in all)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                bool isOverriddenOrCustom = customIds.Contains(p.Id);
                row.Children.Add(new TextBlock
                {
                    Text = $"{p.Label} ({p.Id}){(isOverriddenOrCustom ? " · 自定义" : " · 内置")}",
                    VerticalAlignment = VerticalAlignment.Center
                });
                var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var editBtn = new Button { Content = "编辑" };
                var captured = p;
                editBtn.Click += (_, _) =>
                {
                    idBox.Text = captured.Id;
                    labelBox.Text = captured.Label;
                    promptBox.Text = captured.SystemPrompt;
                };
                btns.Children.Add(editBtn);
                if (isOverriddenOrCustom)
                {
                    var delBtn = new Button { Content = "删除" };
                    string delId = p.Id;
                    delBtn.Click += (_, _) =>
                    {
                        var next = LoadCustomOnly(repo).Where(x => !string.Equals(x.Id, delId, StringComparison.OrdinalIgnoreCase)).ToList();
                        TranslationEngine.SaveAiPromptPresets(repo, next);
                        feedback.Text = $"已删除自定义预设：{delId}";
                        RebuildPrompts();
                    };
                    btns.Children.Add(delBtn);
                }
                Grid.SetColumn(btns, 1);
                row.Children.Add(btns);
                listPanel.Children.Add(row);
            }
        }

        addBtn.Click += (_, _) =>
        {
            string id = (idBox.Text ?? "").Trim().ToLowerInvariant();
            string label = (labelBox.Text ?? "").Trim();
            string prompt = (promptBox.Text ?? "").Trim();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(prompt))
            {
                feedback.Text = "请填写预设 ID 和 System Prompt 内容。";
                return;
            }
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            var list = LoadCustomOnly(repo).Where(x => !string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();
            list.Add(new AiPromptPreset(id, string.IsNullOrEmpty(label) ? id : label, prompt));
            TranslationEngine.SaveAiPromptPresets(repo, list);
            idBox.Text = labelBox.Text = promptBox.Text = "";
            feedback.Text = $"已保存 AI 预设：{id}";
            RebuildPrompts();
        };
        resetBtn.Click += (_, _) =>
        {
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            TranslationEngine.ResetAiPromptPresets(repo);
            feedback.Text = "已恢复内置 AI 预设。";
            RebuildPrompts();
        };

        var topRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        topRow.Children.Add(idBox);
        topRow.Children.Add(labelBox);
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        btnRow.Children.Add(addBtn);
        btnRow.Children.Add(resetBtn);

        RebuildPrompts();
        var inner = new StackPanel { Spacing = 8 };
        inner.Children.Add(listPanel);
        inner.Children.Add(topRow);
        inner.Children.Add(promptBox);
        inner.Children.Add(btnRow);
        inner.Children.Add(feedback);
        return new Expander
        {
            Header = "AI 快捷指令预设（可视化编辑）",
            Content = inner,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(24, 0, 24, 8)
        };
    }

    Expander CreateConfigTransferCard()
    {
        var feedback = SettingsUi.Hint("导出配置包（默认脱敏不含密钥；可选 AES-GCM 加密打包本机 DPAPI 密钥）；导入前会先预览变更项。");
        var includeSecrets = new CheckBox { Content = "同时加密导出翻译密钥（AES-GCM）", IsChecked = false };
        var exportBtn = new Button { Content = "导出配置包…" };
        var importBtn = new Button { Content = "导入配置包…" };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(exportBtn);
        actions.Children.Add(importBtn);

        async Task<string?> PromptPassphraseAsync(string title, string placeholder)
        {
            var pwd = new PasswordBox { PlaceholderText = placeholder };
            var dialog = new ContentDialog
            {
                XamlRoot = ((FrameworkElement)Content).XamlRoot,
                Title = title,
                Content = pwd,
                PrimaryButtonText = "确定",
                CloseButtonText = "取消"
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return null;
            return pwd.Password;
        }

        exportBtn.Click += async (_, _) =>
        {
            exportBtn.IsEnabled = importBtn.IsEnabled = false;
            try
            {
                bool withSecrets = includeSecrets.IsChecked == true;
                string? passphrase = null;
                if (withSecrets)
                {
                    passphrase = await PromptPassphraseAsync("设置配置包加密口令", "请输入用于 AES-GCM 加密密钥的口令");
                    if (string.IsNullOrEmpty(passphrase))
                    {
                        feedback.Text = "已取消加密导出。";
                        return;
                    }
                }

                var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(AppWindow.Id)
                {
                    SuggestedFileName = withSecrets ? "lat3ncy-toolbox-config-encrypted" : "lat3ncy-toolbox-config"
                };
                picker.FileTypeChoices.Add("JSON 配置包", new List<string> { ".json" });
                var picked = await picker.PickSaveFileAsync();
                if (picked == null) return;

                feedback.Text = "正在导出配置包…";
                string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
                string json = await Task.Run(() => ConfigTransferService.ExportBundleJson(repo, withSecrets, passphrase), _lifetime.Token);
                AtomicFile.WriteTextAtomic(picked.Path, json);
                feedback.Text = withSecrets
                    ? $"已加密导出配置包（含密钥）：{Path.GetFileName(picked.Path)}"
                    : $"已导出脱敏配置包：{Path.GetFileName(picked.Path)}";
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
                string bundleJson = await Task.Run(() => AtomicFile.ReadTextBounded(picked.Path, ConfigTransferService.MaxBundleBytes), _lifetime.Token);
                string previewJson = await Task.Run(() => ConfigTransferService.PreviewImportJson(repo, bundleJson), _lifetime.Token);
                using var previewDoc = JsonDocument.Parse(previewJson);
                var previewObj = previewDoc.RootElement.GetProperty("preview");
                int changeCount = previewObj.GetProperty("changes").GetArrayLength();
                bool hasEncCreds = previewObj.TryGetProperty("has_encrypted_credentials", out var ecEl) && ecEl.GetBoolean();
                if (changeCount == 0 && !hasEncCreds)
                {
                    feedback.Text = "配置包与当前设置完全一致，无需导入。";
                    return;
                }

                string? passphrase = null;
                if (hasEncCreds)
                {
                    passphrase = await PromptPassphraseAsync("输入解密口令（可选）", "留空仅导入普通配置，输入口令可同时恢复密钥");
                }

                var confirm = new ContentDialog
                {
                    XamlRoot = ((FrameworkElement)Content).XamlRoot,
                    Title = "确认导入配置包",
                    Content = $"即将更新 {changeCount} 项配置（来源：{Path.GetFileName(picked.Path)}）{(hasEncCreds && !string.IsNullOrEmpty(passphrase) ? "，并解密合并翻译密钥。" : "。密钥不会被覆盖。")}",
                    PrimaryButtonText = "确认导入",
                    CloseButtonText = "取消"
                };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary)
                {
                    feedback.Text = "已取消导入。";
                    return;
                }

                feedback.Text = "正在应用配置包…";
                await Task.Run(() => ConfigTransferService.ApplyImportJson(repo, bundleJson, passphrase), _lifetime.Token);
                _pages.Clear(); _moduleForms.Clear(); _preferenceForms.Clear(); _controlForms.Clear();
                feedback.Text = $"已成功导入 {changeCount} 项配置{(hasEncCreds && !string.IsNullOrEmpty(passphrase) ? "及加密密钥" : "")}，切换页面即可看到最新值。";
            }
            catch (InvalidOperationException ex) when (ex.Message == "invalid_passphrase")
            {
                feedback.Text = "解密口令错误，未修改任何设置或密钥。";
            }
            catch (Exception ex) { feedback.Text = "导入失败：" + ex.Message; }
            finally { exportBtn.IsEnabled = importBtn.IsEnabled = true; }
        };

        var inner = new StackPanel { Spacing = 8 };
        inner.Children.Add(includeSecrets);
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

    Expander CreateRdpProfilesCard()
    {
        var listPanel = new StackPanel { Spacing = 6 };
        var feedback = SettingsUi.Hint("管理本机 resources/rdp/profiles.toml 中的远程桌面档案（不包含密码，凭据仍由 Windows 凭据管理器保存）。");
        var nameBox = new TextBox { PlaceholderText = "档案 ID（如 office / home）", MinWidth = 140 };
        var fileBox = new TextBox { PlaceholderText = ".rdp 文件路径（如 office.rdp）", MinWidth = 200 };
        var titleBox = new TextBox { PlaceholderText = "窗口标题匹配（可选）", MinWidth = 150 };
        var fullscreenCheck = new CheckBox { Content = "连接后全屏", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
        var addBtn = new Button { Content = "添加档案" };

        void RebuildList()
        {
            listPanel.Children.Clear();
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            var (_, profiles) = RdpProfileService.LoadProfiles(repo);
            if (profiles.Count == 0)
            {
                listPanel.Children.Add(SettingsUi.Hint("暂无 RDP 档案，可在下方添加。"));
                return;
            }
            foreach (var p in profiles)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var label = new TextBlock
                {
                    Text = $"{(p.IsDefault ? "★ " : "")}{p.Name}  ·  {p.RdpFile}{(p.Fullscreen ? " · 全屏" : "")}",
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                };
                var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var connectBtn = new Button { Content = "连接" };
                var defBtn = new Button { Content = "设为默认", IsEnabled = !p.IsDefault };
                var delBtn = new Button { Content = "删除" };
                string profileName = p.Name;
                string profileFile = p.RdpFile;
                string profileTitle = p.TitleMatch;
                bool profileFs = p.Fullscreen;
                int profileTimeout = p.ClipboardConsentTimeoutMs;

                connectBtn.Click += (_, _) =>
                {
                    bool ok = RdpProfileService.LaunchProfile(repo, profileName, out string detail);
                    feedback.Text = ok ? $"已启动 RDP：{profileName}" : $"启动失败：{detail}";
                };
                defBtn.Click += (_, _) =>
                {
                    try
                    {
                        RdpProfileService.SaveProfile(repo, profileName, profileFile, profileTitle, profileFs, profileTimeout, setAsDefault: true);
                        feedback.Text = $"已将 {profileName} 设为默认 RDP 档案。";
                        RebuildList();
                    }
                    catch (Exception ex) { feedback.Text = "更新失败：" + ex.Message; }
                };
                delBtn.Click += (_, _) =>
                {
                    try
                    {
                        RdpProfileService.DeleteProfile(repo, profileName);
                        feedback.Text = $"已删除 RDP 档案：{profileName}";
                        RebuildList();
                    }
                    catch (Exception ex) { feedback.Text = "删除失败：" + ex.Message; }
                };
                btns.Children.Add(connectBtn);
                btns.Children.Add(defBtn);
                btns.Children.Add(delBtn);
                Grid.SetColumn(btns, 1);
                row.Children.Add(label);
                row.Children.Add(btns);
                listPanel.Children.Add(row);
            }
        }

        addBtn.Click += (_, _) =>
        {
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            try
            {
                RdpProfileService.SaveProfile(
                    repo,
                    nameBox.Text,
                    fileBox.Text,
                    titleBox.Text,
                    fullscreenCheck.IsChecked == true,
                    2000,
                    setAsDefault: false);
                nameBox.Text = "";
                fileBox.Text = "";
                titleBox.Text = "";
                feedback.Text = "已保存 RDP 档案。";
                RebuildList();
            }
            catch (Exception ex)
            {
                feedback.Text = "保存失败：" + ex.Message;
            }
        };

        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        addRow.Children.Add(nameBox);
        addRow.Children.Add(fileBox);
        addRow.Children.Add(titleBox);
        addRow.Children.Add(fullscreenCheck);
        addRow.Children.Add(addBtn);

        RebuildList();
        var inner = new StackPanel { Spacing = 8 };
        inner.Children.Add(listPanel);
        inner.Children.Add(addRow);
        inner.Children.Add(feedback);
        return new Expander
        {
            Header = "远程桌面（RDP 档案）",
            Content = inner,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 8, 0, 0)
        };
    }

    StackPanel CreateTtsSherpaStatusCard()
    {
        var statusText = SettingsUi.Hint("正在检测离线神经语音状态…");
        var pathHint = SettingsUi.Hint("模型目录：tools\\tts\\models\\sherpa（运行 python tools\\tts\\manage-sherpa-models.py --check 查看缺失项）");
        var refreshBtn = new Button { Content = "刷新状态" };
        var openBtn = new Button { Content = "打开模型目录" };

        void UpdateStatus()
        {
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            var (pkg, models, modelDir) = ToolboxDoctorService.GetSherpaTtsStatus(repo);
            statusText.Text = $"运行库：{(pkg ? "已安装" : "未安装")} · 模型文件：{(models ? "已就绪" : "待放置")}";
            pathHint.Text = $"模型目录：{modelDir}（可运行 python tools\\tts\\manage-sherpa-models.py --check 检查或 --install-archive 安装）";
        }

        refreshBtn.Click += (_, _) => UpdateStatus();
        openBtn.Click += (_, _) =>
        {
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            string modelDir = Path.Combine(repo, "tools", "tts", "models", "sherpa");
            try
            {
                Directory.CreateDirectory(modelDir);
                ShellExplorerService.OpenWithShell(modelDir);
            }
            catch (Exception ex)
            {
                statusText.Text = "无法打开模型目录：" + ex.Message;
            }
        };

        UpdateStatus();
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        btnRow.Children.Add(refreshBtn);
        btnRow.Children.Add(openBtn);
        var inner = new StackPanel { Spacing = 8 };
        inner.Children.Add(new TextBlock { Text = "离线神经语音（Sherpa-ONNX）", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        inner.Children.Add(statusText);
        inner.Children.Add(pathHint);
        inner.Children.Add(btnRow);
        return new StackPanel { Padding = new Thickness(24, 0, 24, 8), Children = { SettingsUi.Card(inner) } };
    }
}
