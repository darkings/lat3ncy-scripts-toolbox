using System.Text.Json;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Theme;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;

namespace Lat3ncyToolbox.ImeHudWinUi;

/// <summary>Native settings with per-page drafts, serialized autosave and explicit reload.</summary>
internal sealed partial class ToolboxSettingsWindow : Window
{
    readonly CancellationTokenSource _lifetime = new();
    readonly SemaphoreSlim _writer = new(1, 1);
    readonly SemaphoreSlim _loader = new(1, 1);
    readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    readonly InfoBar _error = new() { IsOpen = false, IsClosable = true, Severity = InfoBarSeverity.Error };
    readonly Button _recover = new();
    readonly Dictionary<string, string> _saveErrors = new();
    string? _errorPage;
    readonly Button _restore = new() { Content = "默认", Visibility = Visibility.Collapsed };
    readonly Button _reload = new() { Content = "重载", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(8) };
    readonly NavigationView _navigation;
    readonly SettingsSearch _search;
    readonly Dictionary<string, Expander> _searchSections = new();
    int _searchNavigation;
    readonly TitleBar _titleBar;
    readonly TextBlock _pageTitle = new() { FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly StackPanel _pageActions = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
    readonly StackPanel _brandName = new() { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
    readonly Dictionary<string, ModuleConfigurationForm> _moduleForms = new();
    readonly Dictionary<string, PreferenceSettingsForm> _preferenceForms = new();
    readonly Dictionary<string, ControlSettingsForm> _controlForms = new();
    readonly Dictionary<string, UIElement> _pages = new();
    readonly Dictionary<string, bool> _moduleValues = new();
    readonly Dictionary<string, bool> _moduleOriginals = new();
    readonly Dictionary<string, string> _moduleRevisions = new();
    readonly HashSet<string> _pending = new();
    readonly Dictionary<string, long> _resetPreferences = new();
    long _resetGeneration;
    int _switchGeneration;
    readonly Action? _controlsChanged;
    readonly bool _readOnlyProbe;
    readonly DispatcherQueueTimer _debounce;
    readonly DispatcherQueueTimer _reloadPoll;
    CredentialsSettingsForm? _credentials;
    string _controlsRevision = "";
    string _module = "general";
    Task _moduleLoad = Task.CompletedTask;
    bool _suppress;
    bool _closed;
    bool _allowClose;
    bool _closing;
    bool _brandLogoLoaded;
    bool _defaultsPreviewed;
    bool _reloading;
    bool _startingReload;
    bool _reloadRefreshing;
    int _saveActions;
    TaskCompletionSource<JsonElement>? _reloadCompletion;
    string _reloadId = "";
    DateTime _reloadStarted;
    IntPtr _windowIcon;
    internal bool WindowIconReady => _windowIcon != IntPtr.Zero;
    public bool SettingsLoaded { get; private set; }
    internal bool DefaultsPreviewed => _defaultsPreviewed;
    internal bool BrandLogoLoaded => _brandLogoLoaded;

    public ToolboxSettingsWindow(Action? controlsChanged = null, bool readOnlyProbe = false)
    {
        _controlsChanged = controlsChanged; _readOnlyProbe = readOnlyProbe;
        Title = "工具箱设置";
        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Native.SyncWindowTitleTheme(hwnd); HudApp.TryEnsureControlsResources("settings-window");
        _reload.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        _titleBar = new TitleBar { Title = Title, IsPaneToggleButtonVisible = true,
            IconSource = new ImageIconSource { ImageSource = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "toolbox-logo.png"))) } };
        _navigation = new NavigationView { PaneDisplayMode = NavigationViewPaneDisplayMode.Auto, IsSettingsVisible = false,
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed, OpenPaneLength = 240, CompactModeThresholdWidth = 600,
            ExpandedModeThresholdWidth = 880, IsPaneToggleButtonVisible = false, IsTitleBarAutoPaddingEnabled = false, AlwaysShowHeader = false };
        _navigation.Resources["NavigationViewContentPresenterMargin"] = new Thickness(0);
        _search = new SettingsSearch(RevealSearchAsync, message => { if (!_closed) _status.Text = message; }, _lifetime.Token);
        _navigation.AutoSuggestBox = _search.Box;
        _titleBar.PaneToggleRequested += (_, _) => _navigation.IsPaneOpen = !_navigation.IsPaneOpen;
        var pageHeader = new Grid { ColumnSpacing = 16, Margin = new Thickness(24, 20, 24, 12) };
        pageHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pageHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleGroup = new Grid { ColumnSpacing = 12, HorizontalAlignment = HorizontalAlignment.Left };
        titleGroup.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleGroup.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_restore, 1);
        titleGroup.Children.Add(_pageTitle); titleGroup.Children.Add(_restore);
        _restore.VerticalAlignment = VerticalAlignment.Center;
        ToolTipService.SetToolTip(_restore, "恢复当前功能的默认设置，保留翻译密钥");
        pageHeader.Children.Add(titleGroup); Grid.SetColumn(_pageActions, 1); pageHeader.Children.Add(_pageActions);
        pageHeader.SizeChanged += (_, _) => _pageTitle.MaxWidth = Math.Max(64, pageHeader.ActualWidth - 140);
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(pageHeader); Grid.SetRow(_scroll, 1); root.Children.Add(_scroll);
        var feedback = new StackPanel { Spacing = 4, Padding = new Thickness(24, 4, 24, 12) };
        AutomationProperties.SetLiveSetting(_status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        feedback.Children.Add(_status); feedback.Children.Add(_error); Grid.SetRow(feedback, 2); root.Children.Add(feedback);
        _error.ActionButton = _recover;
        _recover.Click += async (_, _) => await RecoverAsync();
        _navigation.Content = root; _navigation.PaneFooter = _reload;
        AddNavigationItem("常规", "general", Symbol.Setting);
        AddNavigationItem("功能与快捷键", "hotkeys", Symbol.Keyboard);
        _navigation.MenuItems.Add(new NavigationViewItemSeparator());
        AddNavigationItem("翻译设置", "translate", Symbol.Globe);
        AddNavigationItem("朗读设置", "tts", Symbol.Volume);
        AddNavigationItem("截图识别", "ocr", Symbol.Camera);
        AddNavigationItem("截图与录屏", "capture", Symbol.Video);
        AddNavigationItem("Raycast 脚本", "raycast", Symbol.AllApps);
        _navigation.MenuItems.Add(new NavigationViewItemSeparator());
        AddNavigationItem("音频切换", "audio", Symbol.Switch);
        AddNavigationItem("主题、壁纸与背光", "theme", Symbol.Pictures);
        AddNavigationItem("电源与唤醒", "power", Symbol.Clock);
        AddNavigationItem("氛围灯", "rgb", Symbol.Highlight);
        AutomationProperties.SetName(_navigation, "设置分类导航");
        _navigation.PaneHeader = CreateBrandHeader();
        _navigation.PaneOpened += (_, _) => UpdateBrandHeader(); _navigation.PaneClosed += (_, _) => UpdateBrandHeader();
        _navigation.DisplayModeChanged += (_, _) => UpdateBrandHeader();
        var windowRoot = new Grid(); windowRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        windowRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        windowRoot.Children.Add(_titleBar); Grid.SetRow(_navigation, 1); windowRoot.Children.Add(_navigation);
        Content = windowRoot; ExtendsContentIntoTitleBar = true; SetTitleBar(_titleBar); AppWindow.IsShownInSwitchers = true;
        var findSettings = new KeyboardAccelerator { Key = Windows.System.VirtualKey.F, Modifiers = Windows.System.VirtualKeyModifiers.Control };
        findSettings.Invoked += (_, args) => { _navigation.IsPaneOpen = true; _search.Box.Focus(FocusState.Keyboard); args.Handled = true; };
        windowRoot.KeyboardAccelerators.Add(findSettings);
        double scale = Math.Max(96, Native.GetDpiForWindow(hwnd)) / 96.0;
        Native.RECT work = Native.TryGetWindowWorkArea(hwnd, out var area) ? area : Native.GetPrimaryWorkArea();
        int width = Math.Min((int)(1040 * scale), Math.Max(320, work.Width - 40));
        int height = Math.Min((int)(800 * scale), Math.Max(320, work.Height - 40));
        AppWindow.MoveAndResize(new RectInt32(work.Left + (work.Width - width) / 2, work.Top + (work.Height - height) / 2, width, height));
        _debounce = DispatcherQueue.CreateTimer(); _debounce.Interval = TimeSpan.FromMilliseconds(650); _debounce.IsRepeating = false;
        _debounce.Tick += async (_, _) =>
        {
            // Do not commit partial numbers, paths, endpoints or credentials while typing.
            if (FocusManager.GetFocusedElement(windowRoot.XamlRoot) is TextBox or PasswordBox) return;
            await FlushAsync();
        };
        windowRoot.LostFocus += (_, _) => { if (_pending.Count > 0) { _debounce.Stop(); _debounce.Start(); } };
        Activated += (_, args) => { if (args.WindowActivationState == WindowActivationState.Deactivated && _pending.Count > 0) _ = FlushAsync(); };
        windowRoot.KeyDown += (sender, args) => { if (args.Key == Windows.System.VirtualKey.Enter && _pending.Count > 0) _ = FlushAsync(); };
        _reloadPoll = DispatcherQueue.CreateTimer(); _reloadPoll.Interval = TimeSpan.FromSeconds(1);
        _reloadPoll.Tick += async (_, _) => await RefreshReloadAsync();
        _reload.Click += async (_, _) => await ApplyReloadAsync();
        _restore.Click += async (_, _) => await RestoreDefaultsAsync();
        _navigation.SelectionChanged += (_, _) => _moduleLoad = SwitchModuleAsync();
        AppWindow.Closing += (sender, args) =>
        {
            if (_allowClose || _readOnlyProbe) return;
            args.Cancel = true;
            if (!_closing) _ = CloseAfterSaveAsync();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _debounce.Stop();
            _reloadPoll.Stop();
            _lifetime.Cancel();
            _reloadCompletion?.TrySetCanceled(_lifetime.Token);
            _pages.Clear();
            _moduleForms.Clear();
            _preferenceForms.Clear();
            _controlForms.Clear();
            _searchSections.Clear();
            _credentials = null;
            try { Content = null; } catch { }
            ToolboxTray.ReleaseWindowIcon(_windowIcon);
            _windowIcon = IntPtr.Zero;
            HudLog.Line("settings-closed");
        };
        _ = InitializeWindowIconAsync();
        SelectModule("general");
    }

    void AddNavigationItem(string label, string module, Symbol symbol) => _navigation.MenuItems.Add(new NavigationViewItem { Content = label, Tag = module, Icon = new SymbolIcon(symbol) });
    void SelectModule(string module) => _navigation.SelectedItem = _navigation.MenuItems.OfType<NavigationViewItem>().Single(item => (string)item.Tag == module);
    async Task RevealSearchAsync(SettingsSearchItem item)
    {
        int generation = ++_searchNavigation;
        SelectModule(item.Page); await _moduleLoad;
        if (_closed || _module != item.Page || generation != _searchNavigation) return;
        if (!_pages.ContainsKey(item.Page)) { _status.Text = "此页未能载入，请检查配置后重新读取。"; return; }
        FrameworkElement? target = item.Kind switch
        {
            "field" => _moduleForms.GetValueOrDefault(item.Page)?.Reveal(item.Target),
            "preference" => _preferenceForms.GetValueOrDefault(item.Page)?.Reveal(item.Target),
            "control" => _controlForms.GetValueOrDefault(item.Page)?.Reveal(item.Target),
            "credential" => _credentials?.Reveal(item.Target),
            "module" => _pageActions.Children.OfType<ToggleSwitch>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == item.Target),
            "section" => _searchSections.GetValueOrDefault(item.Page + ":" + item.Target),
            _ => null,
        };
        if (item.Kind == "page") _scroll.ChangeView(null, 0, null, true);
        else if (target == null) { _status.Text = "此设置暂时无法定位，可从当前分类继续查找。"; return; }
        if (target is Expander expander) expander.IsExpanded = true;
        if (target != null)
        {
            for (int i = 0; i < 20 && !target.IsLoaded && !_closed; i++) await Task.Delay(25);
            if (_closed || _module != item.Page || generation != _searchNavigation) return;
            if (!target.IsLoaded) { _status.Text = "设置控件尚未就绪，可稍后重试搜索。"; return; }
            if (target is Control control && control.IsEnabled) control.Focus(FocusState.Programmatic);
            if (item.Kind != "module" && !_pageActions.Children.Contains(target))
            {
                // Expansion and editor focus can each request scrolling. Correct
                // after layout settles so the target stays clear of the footer.
                double previousExtent = -1; int stable = 0;
                for (int i = 0; i < 12; i++)
                {
                    var rectangle = new Windows.Foundation.Rect(0, 0, target.ActualWidth,
                        target is Expander || target.ActualHeight > _scroll.ViewportHeight * .7 ? Math.Min(48, target.ActualHeight) : target.ActualHeight);
                    target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .5, TargetRect = rectangle });
                    await Task.Delay(35);
                    if (_closed || _module != item.Page || generation != _searchNavigation) return;
                    var visible = target.TransformToVisual(_scroll).TransformBounds(rectangle);
                    bool inside = visible.Top >= 4 && visible.Bottom <= _scroll.ViewportHeight - 4;
                    stable = inside && Math.Abs(previousExtent - _scroll.ExtentHeight) < 1 ? stable + 1 : 0;
                    previousExtent = _scroll.ExtentHeight;
                    if (stable >= 2) break;
                }
            }
        }
        _status.Text = "已定位：" + item.Label;
    }
    UIElement CreateBrandHeader()
    {
        var logo = new Image { Width = 32, Height = 32 };
        AutomationProperties.SetName(logo, "lat3ncy 工具箱 Logo");
        logo.ImageOpened += (_, _) => _brandLogoLoaded = true;
        logo.ImageFailed += (_, _) => HudLog.Line("settings-brand-logo=failed");
        logo.Source = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "toolbox-logo.png")));
        _brandName.Children.Add(new TextBlock { Text = "lat3ncy", FontSize = 18 });
        _brandName.Children.Add(new TextBlock { Text = "工具箱设置", FontSize = 12 });
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(8, 12, 8, 16) };
        panel.Children.Add(logo); panel.Children.Add(_brandName); return panel;
    }
    void UpdateBrandHeader() => _brandName.Visibility = _navigation.IsPaneOpen ? Visibility.Visible : Visibility.Collapsed;
    async Task InitializeWindowIconAsync()
    {
        try { IntPtr icon = await ToolboxTray.LoadWindowIconAsync(); if (_closed) { ToolboxTray.ReleaseWindowIcon(icon); return; }
            try { AppWindow.SetIcon(Microsoft.UI.Win32Interop.GetIconIdFromIcon(icon)); } catch { ToolboxTray.ReleaseWindowIcon(icon); throw; }
            _windowIcon = icon;
        } catch (Exception error) { HudLog.Line("settings-window-icon=failed kind=" + error.GetType().Name); }
    }
    internal void SyncTitleTheme()
    {
        if (_closed) return;
        Native.SyncWindowTitleTheme(WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (Content is FrameworkElement root)
            root.RequestedTheme = Native.AppsUseDarkMode() ? ElementTheme.Dark : ElementTheme.Light;
    }

    async Task EnsureControlsAsync()
    {
        if (_controlsRevision.Length > 0) return;
        JsonElement data = await PreferencesBridge.RunControlsAsync(null, _lifetime.Token);
        _controlsRevision = data.GetProperty("revision").GetString()!;
        foreach (var item in data.GetProperty("modules").EnumerateArray())
        {
            string id = item.GetProperty("id").GetString()!;
            _moduleValues[id] = _moduleOriginals[id] = data.GetProperty("values").GetProperty("module_" + id + "_enabled").GetBoolean();
            _moduleRevisions[id] = _controlsRevision;
        }
    }

    sealed record PrefetchedPageData(
        JsonElement? Controls = null,
        JsonElement? Config = null,
        JsonElement? Preferences = null,
        JsonElement? Credentials = null);

    async Task SwitchModuleAsync(PrefetchedPageData? prefetched = null)
    {
        if (_navigation.SelectedItem is not NavigationViewItem selected) return;
        int myGen = ++_switchGeneration;
        string page = (string)selected.Tag; _module = page; _pageTitle.Text = selected.Content?.ToString();
        _scroll.Content = null; _pageActions.Children.Clear(); _restore.Visibility = Visibility.Collapsed;
        _status.Text = "正在读取设置…"; _error.IsOpen = false;
        try
        {
            await _loader.WaitAsync();
            try
            {
            await EnsureControlsAsync();
            if (!_pages.ContainsKey(page))
            {
                if (page is "general" or "hotkeys")
                {
                    JsonElement controlsData = prefetched?.Controls ?? await PreferencesBridge.RunControlsAsync(null, _lifetime.Token);
                    var form = new ControlSettingsForm(controlsData, page);
                    if (page == "general")
                    {
                        var scenes = new SceneProfileSettingsForm(_lifetime.Token, async () => await RereadAsync("general")).Root;
                        var diagnostic = new DiagnosticSettingsForm(_lifetime.Token).Root;
                        var maintenance = new MaintenanceSettingsForm(_lifetime.Token, RunMaintenanceReloadAsync,
                            module => _moduleValues.GetValueOrDefault(module) && !_reloading && !_startingReload, SelectModule,
                            () => PreferencesBridge.RunMaintenanceCenterAsync(_lifetime.Token),
                            () => PreferencesBridge.RequestMaintenanceCancelAsync(_lifetime.Token)).Root;
                        var transfer = CreateConfigTransferCard();
                        var rdpCard = CreateRdpProfilesCard();
                        form.Root.Children.Add(scenes); form.Root.Children.Add(rdpCard); form.Root.Children.Add(transfer); form.Root.Children.Add(diagnostic); form.Root.Children.Add(maintenance);
                        _searchSections["general:scenes"] = scenes; _searchSections["general:rdp"] = rdpCard; _searchSections["general:transfer"] = transfer; _searchSections["general:diagnostics"] = diagnostic; _searchSections["general:maintenance"] = maintenance;
                    }
                    form.Edited += () => Edited(page); _controlForms[page] = form; _pages[page] = form.Root;
                }
                else
                {
                    var panel = new StackPanel { Spacing = 0 };
                    // Parallelize independent read-only helper queries to cut page open latency by ~60%.
                    Task<JsonElement>? prefTask = page is "translate" or "tts"
                        ? (prefetched?.Preferences is { } pf ? Task.FromResult(pf) : PreferencesBridge.RunAsync(null, _lifetime.Token))
                        : null;
                    Task<JsonElement>? credTask = page == "translate"
                        ? (prefetched?.Credentials is { } cr ? Task.FromResult(cr) : PreferencesBridge.RunCredentialsAsync(null, _lifetime.Token))
                        : null;
                    Task<JsonElement> cfgTask = prefetched?.Config is { } cf
                        ? Task.FromResult(cf)
                        : PreferencesBridge.RunConfigurationAsync(page, null, _lifetime.Token);

                    if (prefTask != null && credTask != null) await Task.WhenAll(prefTask, credTask, cfgTask);
                    else if (prefTask != null) await Task.WhenAll(prefTask, cfgTask);
                    else await cfgTask;

                    if (prefTask != null)
                    {
                        var basics = new PreferenceSettingsForm(await prefTask, page, AppWindow);
                        basics.Edited += () => Edited(page); _preferenceForms[page] = basics; panel.Children.Add(basics.Root);
                    }
                    if (credTask != null)
                    {
                        _credentials = new CredentialsSettingsForm(await credTask);
                        _credentials.Edited += () => Edited(page);
                        _credentials.ClearRequested += provider => _ = ClearCredentialAsync(provider);
                        panel.Children.Add(_credentials.Root);
                    }
                    if (page == "theme") panel.Children.Add(CreateThemeQuickActions());
                    if (page == "translate") { panel.Children.Add(CreateTranslationHistoryCard()); panel.Children.Add(CreateAiPromptsCard()); }
                    if (page == "tts") panel.Children.Add(CreateTtsSherpaStatusCard());
                    if (page == "rgb") panel.Children.Add(CreateRgbStatusCard());
                    var advanced = new ModuleConfigurationForm(await cfgTask, AppWindow,
                        page is "translate" or "tts" ? "高级设置" : null);
                    advanced.Edited += () => Edited(page); _moduleForms[page] = advanced; panel.Children.Add(advanced.Root); _pages[page] = panel;
                    if (page == "capture")
                    {
                        var activity = new CaptureActivitySettingsForm(_lifetime.Token).Root;
                        panel.Children.Add(activity); _searchSections["capture:capture_activity"] = activity.Children.OfType<Expander>().Single();
                    }
                    if (page == "raycast") panel.Children.Add(CreateRaycastLinks());
                }
            }
            }
            finally { _loader.Release(); }
            if (_closed || page != _module || myGen != _switchGeneration) return;
            _scroll.Content = _pages[page]; RebuildModuleSwitch(); UpdateDefault(); _status.Text = "修改后自动保存。";
            SettingsLoaded = true;
            if (_navigation.DisplayMode != NavigationViewDisplayMode.Expanded) _navigation.IsPaneOpen = false;
            await RefreshReloadAsync();
            if (!_readOnlyProbe) await FlushAsync();
        }
        catch { if (!_closed && page == _module && myGen == _switchGeneration) ShowError("无法读取此页，请检查本地配置和 Python 后重新读取。已有输入保留。", page); }
    }
    void RebuildModuleSwitch()
    {
        _pageActions.Children.Clear();
        if (_module == "raycast" && _moduleForms.GetValueOrDefault("raycast")?.HeaderToggle is { } header)
        {
            ToolTipService.SetToolTip(header, "启用或关闭仓库内的 Raycast 命令；打开设置始终可用");
            _pageActions.Children.Add(header); return;
        }
        if (!_moduleValues.TryGetValue(_module, out bool value)) return;
        string page = _module; var toggle = SettingsUi.Toggle(value);
        AutomationProperties.SetName(toggle, "启用" + _pageTitle.Text); AutomationProperties.SetAutomationId(toggle, "module_" + page + "_enabled");
        ToolTipService.SetToolTip(toggle, "启用或关闭此功能，自动保存");
        toggle.Toggled += (_, _) => { _moduleValues[page] = toggle.IsOn; Edited(page); };
        _pageActions.Children.Add(toggle);
    }
    Expander CreateRaycastLinks()
    {
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(SettingsUi.Hint("脚本使用同一份功能配置。这里的入口开关仅控制 Raycast，不关闭 AHK；下面打开已有设置页继续配置。"));
        foreach (var (page, label) in new[] { ("capture", "截图与录屏"), ("ocr", "截图识别"), ("translate", "翻译设置"),
            ("tts", "朗读设置"), ("theme", "壁纸与主题"), ("rgb", "灯光与设备"), ("general", "诊断与维护") })
        {
            var button = new Button { Content = "设置" }; string destination = page;
            AutomationProperties.SetName(button, "Raycast 相关设置：" + label); button.Click += (_, _) => SelectModule(destination);
            content.Children.Add(SettingsUi.Card(SettingsUi.Row(label, button)));
        }
        return new Expander { Header = "相关功能设置", Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(24, 0, 24, 20) };
    }
    void Edited(string page)
    {
        if (_suppress || _closed) return;
        _pending.Add(page); if (page == _module) UpdateDefault();
        if (_readOnlyProbe) return;
        _status.Text = "等待自动保存…"; _debounce.Stop(); _debounce.Start();
    }
    void UpdateDefault()
    {
        bool differs = (_moduleValues.TryGetValue(_module, out bool enabled) && !enabled)
            || _controlForms.GetValueOrDefault(_module)?.IsNonDefault == true
            || _preferenceForms.GetValueOrDefault(_module)?.IsNonDefault == true
            || _moduleForms.GetValueOrDefault(_module)?.IsNonDefault == true;
        _restore.Visibility = differs ? Visibility.Visible : Visibility.Collapsed;
    }
    async Task RestoreDefaultsAsync()
    {
        string page = _module; _suppress = true;
        try
        {
            _controlForms.GetValueOrDefault(page)?.RestoreDefaults();
            if (_preferenceForms.TryGetValue(page, out var preferences)) { preferences.RestoreDefaults(); _resetPreferences[page] = ++_resetGeneration; }
            _moduleForms.GetValueOrDefault(page)?.RestoreDefaults();
            if (_moduleValues.ContainsKey(page)) _moduleValues[page] = true;
            RebuildModuleSwitch(); UpdateDefault(); _defaultsPreviewed = true;
        }
        catch (Exception error)
        {
            HudLog.Line("settings-restore-error kind=" + error.GetType().Name);
            ShowError("恢复默认失败，请重试。");
            return;
        }
        finally { _suppress = false; }
        Edited(page); if (!_readOnlyProbe) await FlushAsync();
    }
    internal Task PreviewDefaultsAsync() => RestoreDefaultsAsync();
    string PageLabel(string page) => _navigation.MenuItems.OfType<NavigationViewItem>().Single(item => (string)item.Tag == page).Content.ToString()!;
    void ShowError(string message, string? page = null)
    {
        _status.Text = _pending.Count > 0 ? "有更改尚未保存。" : "操作未完成。";
        _errorPage = page; _error.Message = page == null ? message : PageLabel(page) + "：" + message;
        _recover.Visibility = page == null ? Visibility.Collapsed : Visibility.Visible;
        _recover.Content = page == _module ? "丢弃此页输入并重读" : "查看" + (page == null ? "" : PageLabel(page));
        _error.IsOpen = true;
    }
    void PresentSaveErrors()
    {
        string? page = _saveErrors.ContainsKey(_module) ? _module : _saveErrors.Keys.FirstOrDefault();
        if (page != null) ShowError(_saveErrors[page], page);
    }
    async Task RecoverAsync()
    {
        string? page = _errorPage;
        if (page == null || _closed) return;
        _recover.IsEnabled = false;
        try
        {
            if (page != _module) { SelectModule(page); await _moduleLoad; }
            else await RereadAsync(page);
        }
        catch { if (!_closed) ShowError("重新读取失败，当前输入已保留。请检查配置和 Python 后重试。", page); }
        finally { _recover.IsEnabled = true; }
    }
    void RetargetControls(string oldRevision, string current)
    {
        foreach (var form in _controlForms.Values) form.RetargetOwnRevision(oldRevision, current);
        foreach (string page in _moduleRevisions.Keys.ToArray()) if (_moduleRevisions[page] == oldRevision) _moduleRevisions[page] = current;
        if (_controlsRevision == oldRevision) _controlsRevision = current;
    }
    void RetargetTranslation(string oldRevision, string current)
    { _moduleForms.GetValueOrDefault("translate")?.RetargetRevision(oldRevision, current); _credentials?.RetargetRevision(oldRevision, current); }

    async Task ClearCredentialAsync(string provider)
    {
        if (_credentials == null) return;
        await _writer.WaitAsync(_lifetime.Token);
        try
        {
            string previous = _credentials.Revision;
            var req = JsonSerializer.SerializeToElement(new { provider, revision = previous, clear = true });
            var data = await PreferencesBridge.RunCredentialsAsync(req, _lifetime.Token);
            _suppress = true;
            try { _credentials.AcceptCleared(data, provider); } finally { _suppress = false; }
            RetargetTranslation(previous, _credentials.Revision);
            _error.IsOpen = false;
        }
        catch (Exception ex)
        {
            _error.Message = CredentialMessage(ex.Message) ?? ("清除密钥失败：" + ex.Message);
            _error.IsOpen = true;
        }
        finally { _writer.Release(); }
    }
    static bool HasChanges(object request) => JsonSerializer.SerializeToElement(request).GetProperty("changes").EnumerateObject().Any();
    static string? CredentialMessage(string code) => code switch
    {
        "invalid_credentials_pair" => "此服务的 ID 和 Secret 需同时填写，请补全后重试。",
        "invalid_credentials" => "密钥格式无效，请检查后重新输入。",
        _ => null,
    };

    async Task<bool> FlushAsync()
    {
        if (_readOnlyProbe || _closed) return true;
        await _writer.WaitAsync();
        bool success = true;
        try
        {
            // Nothing to commit: keep the current status and skip the reload refresh.
            if (_pending.Count == 0) return true;
            _status.Text = "正在保存…";
            foreach (string page in _pending.ToArray())
            {
                _pending.Remove(page);
                try { await SavePageAsync(page); _saveErrors.Remove(page); }
                catch (OperationCanceledException) when (_closed)
                {
                    return false;
                }
                catch (Exception error)
                {
                    _pending.Add(page); success = false;
                    bool invalid = _moduleForms.GetValueOrDefault(page)?.ShowValidation(error.Message) == true;
                    string? conflict = _controlForms.GetValueOrDefault(page)?.ConflictMessage(error.Message)
                        ?? _controlForms.GetValueOrDefault("hotkeys")?.ConflictMessage(error.Message);
                    _saveErrors[page] = conflict ?? CredentialMessage(error.Message) ?? (error.Message == "settings_changed_reload" ? "配置已被其他窗口修改，当前输入已保留。可重新读取此页后修改。"
                        : error.Message == "protected_config_manual" ? "目标配置文件受保护或只读，无法自动保存，请检查权限后手动修改。"
                        : invalid ? "请修正标记的字段，修正后自动保存。" : "自动保存失败，当前输入已保留。请检查配置格式和目录写入权限。");
                    HudLog.Line("settings-autosave=failed page=" + page + " kind=" + error.GetType().Name);
                }
            }
            if (success) { _status.Text = _pending.Count == 0 ? "已自动保存。" : "等待自动保存…"; _error.IsOpen = false; }
            PresentSaveErrors();
            UpdateDefault(); await RefreshReloadAsync();
        }
        finally { _writer.Release(); }
        return success;
    }
    async Task<bool> FlushBeforeActionAsync()
    {
        if (_readOnlyProbe || _closed) return true;
        _saveActions++; _navigation.IsEnabled = false;
        try
        {
            // A helper saves a snapshot. Editor callbacks already in flight may enqueue
            // a newer draft while awaiting it; close/reload must include those drafts.
            do { if (!await FlushAsync()) return false; } while (!_closed && _pending.Count > 0);
            return true;
        }
        finally { if (--_saveActions == 0 && !_closed) _navigation.IsEnabled = true; }
    }
    async Task SavePageAsync(string page)
    {
        if (_moduleValues.TryGetValue(page, out bool enabled) && enabled != _moduleOriginals[page])
        {
            string previous = _moduleRevisions[page];
            var data = await PreferencesBridge.RunControlsAsync(new { revision = previous, changes = new Dictionary<string, object> { ["module_" + page + "_enabled"] = enabled } }, _lifetime.Token);
            _moduleOriginals[page] = enabled; RetargetControls(previous, data.GetProperty("revision").GetString()!); _controlsChanged?.Invoke();
        }
        if (_controlForms.TryGetValue(page, out var controls) && controls.HasChanges)
        {
            string previous = controls.Revision; var data = await PreferencesBridge.RunControlsAsync(controls.ReadRequest(), _lifetime.Token);
            RetargetControls(previous, data.GetProperty("revision").GetString()!); controls.AcceptCommitted(data); _controlsChanged?.Invoke();
        }
        if (_preferenceForms.TryGetValue(page, out var prefs) && (prefs.HasChanges || _resetPreferences.ContainsKey(page)))
        {
            bool reset = _resetPreferences.TryGetValue(page, out long generation);
            object request = prefs.ReadRequest(reset) ?? throw new InvalidOperationException("invalid_field");
            string previous = prefs.Revision; var data = await PreferencesBridge.RunAsync(request, _lifetime.Token);
            _suppress = true; try { prefs.AcceptCommitted(data); } finally { _suppress = false; }
            foreach (var form in _preferenceForms.Values) form.RetargetRevision(previous, prefs.Revision);
            if (reset && _resetPreferences.GetValueOrDefault(page) == generation) _resetPreferences.Remove(page);
        }
        if (_moduleForms.TryGetValue(page, out var config) && config.HasChanges)
        {
            object request = config.ReadRequest() ?? throw new InvalidOperationException("invalid_field");
            if (HasChanges(request))
            {
                string previous = config.Revision; var data = await PreferencesBridge.RunConfigurationAsync(page, request, _lifetime.Token);
                config.AcceptCommitted(data); if (page == "translate") RetargetTranslation(previous, config.Revision);
            }
            else config.AcceptUnchanged();
        }
        if (page == "translate" && _credentials != null)
            foreach (string provider in _credentials.DirtyProviders)
            {
                var request = JsonSerializer.SerializeToElement(_credentials.ReadRequest(provider)); string previous = _credentials.Revision;
                var data = await PreferencesBridge.RunCredentialsAsync(request, _lifetime.Token);
                _suppress = true; try { _credentials.AcceptCommitted(data, request); } finally { _suppress = false; }
                RetargetTranslation(previous, _credentials.Revision);
            }
    }
    async Task RereadAsync(string page)
    {
        PrefetchedPageData prefetched;
        await _writer.WaitAsync();
        try
        {
            // Read first in parallel and reuse the fetched snapshots (avoids double-spawning Python in SwitchModuleAsync).
            var controlsTask = PreferencesBridge.RunControlsAsync(null, _lifetime.Token);
            Task<JsonElement>? cfgTask = page is not ("general" or "hotkeys")
                ? PreferencesBridge.RunConfigurationAsync(page, null, _lifetime.Token) : null;
            Task<JsonElement>? prefTask = page is "translate" or "tts"
                ? PreferencesBridge.RunAsync(null, _lifetime.Token) : null;
            Task<JsonElement>? credTask = page == "translate"
                ? PreferencesBridge.RunCredentialsAsync(null, _lifetime.Token) : null;

            var allTasks = new List<Task> { controlsTask };
            if (cfgTask != null) allTasks.Add(cfgTask);
            if (prefTask != null) allTasks.Add(prefTask);
            if (credTask != null) allTasks.Add(credTask);
            await Task.WhenAll(allTasks);

            var data = await controlsTask;
            prefetched = new PrefetchedPageData(
                Controls: data,
                Config: cfgTask != null ? await cfgTask : null,
                Preferences: prefTask != null ? await prefTask : null,
                Credentials: credTask != null ? await credTask : null);

            if (_moduleValues.ContainsKey(page))
            {
                _moduleValues[page] = _moduleOriginals[page] = data.GetProperty("values").GetProperty("module_" + page + "_enabled").GetBoolean();
                _moduleRevisions[page] = data.GetProperty("revision").GetString()!;
            }
            _pending.Remove(page); _saveErrors.Remove(page); _resetPreferences.Remove(page); _pages.Remove(page); _moduleForms.Remove(page);
            _preferenceForms.Remove(page); _controlForms.Remove(page); if (page == "translate") _credentials = null;
        }
        finally { _writer.Release(); }
        if (_module == page) await SwitchModuleAsync(prefetched);
    }
    async Task RefreshReloadAsync()
    {
        // One snapshot at a time: a slow helper must not stack python.exe processes.
        if (_closed || _reloadRefreshing) return;
        _reloadRefreshing = true;
        try
        {
            var data = await PreferencesBridge.RunReloadAsync(null, _lifetime.Token);
            var pending = data.GetProperty("pending").EnumerateArray().ToArray();
            _reload.Visibility = pending.Length > 0 || _reloading ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetToolTip(_reload, "重新应用：" + string.Join("、", pending.Select(item => item.GetProperty("label").GetString())));
            if (_reloading)
            {
                var result = data.GetProperty("result");
                if (result.TryGetProperty("id", out var id) && id.GetString() == _reloadId && result.GetProperty("status").GetString() == "completed")
                {
                    _reloading = false; _reloadPoll.Stop(); _reload.IsEnabled = true; _reload.Content = "重载";
                    _reload.Visibility = pending.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                    _reloadCompletion?.TrySetResult(result.Clone());
                    if (result.GetProperty("failed").GetString()?.Length > 0) ShowError("部分功能未能重载，已保留待重载状态。请确认功能已启用且任务属于当前仓库。");
                    else _status.Text = "重载完成。";
                }
                else if (DateTime.UtcNow - _reloadStarted > TimeSpan.FromSeconds(150))
                { _reloading = false; _reloadPoll.Stop(); _reload.IsEnabled = true; _reload.Content = "重载"; _reloadCompletion?.TrySetException(new InvalidOperationException("reload_timeout")); ShowError("重载未完成，请确认工具箱 AHK 主进程正在运行后重试。"); }
            }
        }
        catch { if (_reloading) _status.Text = "正在等待重载结果…"; }
        finally { _reloadRefreshing = false; }
    }
    async Task ApplyReloadAsync()
    {
        try { await StartReloadAsync(null); }
        catch (Exception error)
        {
            if (error.Message == "settings_not_saved") PresentSaveErrors();
            else ShowError(MaintenanceSettingsForm.ErrorText(error.Message));
        }
    }
    async Task<JsonElement> RunMaintenanceReloadAsync(string module)
    {
        if (module is not ("power" or "theme" or "rgb")) throw new InvalidOperationException("invalid_module");
        if (!await StartReloadAsync(new[] { module })) throw new InvalidOperationException("settings_unavailable");
        return await _reloadCompletion!.Task.WaitAsync(TimeSpan.FromSeconds(160), _lifetime.Token);
    }
    async Task<bool> StartReloadAsync(string[]? modules)
    {
        if (_readOnlyProbe) return false;
        if (_reloading || _startingReload) throw new InvalidOperationException("reload_busy");
        _startingReload = true;
        try
        {
            if (!await FlushBeforeActionAsync()) throw new InvalidOperationException("settings_not_saved");
            object request = modules == null ? new { action = "reload" } : new { action = "reload", modules };
            var result = await PreferencesBridge.RunReloadAsync(request, _lifetime.Token);
            _reloadId = result.GetProperty("id").GetString()!;
            if (_reloadId.Length == 0) return false;
            _reloadCompletion = new TaskCompletionSource<JsonElement>();
            _reloading = true; _reloadStarted = DateTime.UtcNow; _reload.IsEnabled = false; _reload.Visibility = Visibility.Visible;
            _reload.Content = "重载中…"; _reloadPoll.Start();
            return true;
        }
        finally { _startingReload = false; }
    }
    async Task CloseAfterSaveAsync()
    {
        _closing = true; _debounce.Stop();
        try
        {
            if (!await FlushBeforeActionAsync())
            {
                var dialog = new ContentDialog { XamlRoot = ((FrameworkElement)Content).XamlRoot, Title = "仍有设置未保存",
                    Content = "保存失败。保留窗口可继续修正，或放弃未保存的输入并关闭。", PrimaryButtonText = "继续编辑", SecondaryButtonText = "放弃并关闭" };
                if (await dialog.ShowAsync() != ContentDialogResult.Secondary) return;
            }
            _allowClose = true; Close();
        }
        finally { _closing = false; }
    }
    internal void CloseForShutdown() { _allowClose = true; Close(); }
    public new void Close()
    {
        if (_allowClose || _readOnlyProbe) base.Close();
        else if (!_closing) _ = CloseAfterSaveAsync();
    }
}
