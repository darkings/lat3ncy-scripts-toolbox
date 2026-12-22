using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace Lat3ncyToolbox.ImeHudWinUi;

internal sealed partial class ToolboxSettingsWindow
{
    internal void InvokeCloseButtonForProbe() { if (!_readOnlyProbe) throw new InvalidOperationException("probe_required"); Close(); }
    internal async Task VerifyAutosaveAsync()
    {
        if (PreferencesBridge.ProbeTools == null) throw new InvalidOperationException("isolated_probe_required");
        await _moduleLoad;
        if (_module != "general") throw new InvalidOperationException("native_default_landing_page_wrong");
        SelectModule("translate"); await _moduleLoad;
        _preferenceForms["translate"].SetProbeValue("target_language", "en");
        _moduleForms["translate"].SetProbeValue("timeout_s", 5);
        _credentials!.SetProbeValues();
        // Exercise the actual timer, not only the explicit flush path.
        for (int i = 0; i < 100 && (_pending.Count > 0 || _writer.CurrentCount == 0); i++) await Task.Delay(100);
        if (_pending.Count > 0 || _error.IsOpen) throw new InvalidOperationException("native_autosave_timer_failed");
        var prefs = await PreferencesBridge.RunAsync(null, _lifetime.Token);
        if (prefs.GetProperty("values").GetProperty("translate").GetProperty("target_language").GetString() != "en") throw new InvalidOperationException("native_autosave_readback");
        SelectModule("tts"); await _moduleLoad;
        // An empty flush must not rewrite the status or fetch the reload snapshot again.
        string status = _status.Text; if (!await FlushAsync() || _status.Text != status) throw new InvalidOperationException("native_empty_flush_changed_status");
        _preferenceForms["tts"].SetProbeValue("rate", 5);
        var searchTarget = (await _search.CatalogAsync()).Single(item => item.Page == "translate" && item.Kind == "preference" && item.Target == "target_language");
        await RevealSearchAsync(searchTarget);
        if (_module != "translate") throw new InvalidOperationException("native_search_navigation_failed");
        _moduleValues["translate"] = false; Edited("translate");
        if (!await FlushAsync()) throw new InvalidOperationException("native_switch_save");
        if ((await PreferencesBridge.RunControlsAsync(null, _lifetime.Token)).GetProperty("values").GetProperty("module_translate_enabled").GetBoolean()) throw new InvalidOperationException("native_switch_reverted");
        await RestoreDefaultsAsync();
        prefs = await PreferencesBridge.RunAsync(null, _lifetime.Token);
        if (prefs.GetProperty("values").GetProperty("tts").GetProperty("rate").GetString() != "+5%") throw new InvalidOperationException("native_defaults_reset_other_page");
        if (!(await PreferencesBridge.RunCredentialsAsync(null, _lifetime.Token)).GetProperty("providers")[0].GetProperty("fields")[1].GetProperty("configured").GetBoolean()) throw new InvalidOperationException("native_defaults_erased_credentials");
        SelectModule("capture"); await _moduleLoad;
        _moduleForms["capture"].SetProbeValue("screenshot.copy_to_clipboard", false);
        _moduleForms["capture"].SetProbeValue("record.wait_timeout_s", 3600);
        if (!await FlushAsync()) throw new InvalidOperationException("native_capture_save");
        var capture = await PreferencesBridge.RunConfigurationAsync("capture", null, _lifetime.Token);
        if (capture.GetProperty("fields").EnumerateArray().Single(item => item.GetProperty("key").GetString() == "screenshot.copy_to_clipboard").GetProperty("value").GetBoolean()) throw new InvalidOperationException("native_capture_readback");
        await RestoreDefaultsAsync();
        if (_moduleForms["capture"].IsNonDefault) throw new InvalidOperationException("native_capture_defaults");
        SelectModule("theme"); await _moduleLoad;
        _moduleForms["theme"].SetProbeValue("schedule.latitude", "31.25");
        if (!await FlushAsync() || _reload.Visibility != Visibility.Visible) throw new InvalidOperationException("native_reload_button_missing");
        SelectModule("translate"); await _moduleLoad;
        await VerifySaveRecoveryAsync();
        await VerifyInFlightEditsAsync();
        await VerifyQueuedDefaultsAsync();
        SelectModule("raycast"); await _moduleLoad;
        _moduleForms["raycast"].SetProbeValue("general.enabled", false);
        _moduleForms["raycast"].SetProbeValue("commands.next_wallpaper", false);
        if (!await FlushAsync() || _moduleForms["raycast"].HeaderToggle?.IsOn != false) throw new InvalidOperationException("native_raycast_save_failed");
        var raycast = await PreferencesBridge.RunConfigurationAsync("raycast", null, _lifetime.Token);
        if (raycast.GetProperty("fields").EnumerateArray().Single(item => item.GetProperty("key").GetString() == "general.enabled").GetProperty("value").GetBoolean())
            throw new InvalidOperationException("native_raycast_header_reverted");
        await RestoreDefaultsAsync();
        if (_moduleForms["raycast"].IsNonDefault || _moduleForms["raycast"].HeaderToggle?.IsOn != true) throw new InvalidOperationException("native_raycast_defaults_failed");
        SelectModule("translate"); await _moduleLoad;
        _preferenceForms["translate"].SetProbeValue("target_language", "zh");
        _moduleForms["translate"].SetProbeValue("timeout_s", 8);
        var closed = new TaskCompletionSource(); Closed += (_, _) => closed.TrySetResult();
        var written = new TaskCompletionSource(); var resume = new TaskCompletionSource();
        PreferencesBridge.ProbeAfterWrite = () => { written.TrySetResult(); return resume.Task; };
        Native.SendMessage(WinRT.Interop.WindowNative.GetWindowHandle(this), Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        await written.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (!_closing || closed.Task.IsCompleted) throw new InvalidOperationException("native_close_not_in_flight");
        if (_navigation.IsEnabled) throw new InvalidOperationException("native_close_editors_not_paused");
        // Simulate an editor callback already in flight when closing began. The first
        // helper has an immutable snapshot; this later value must be committed too.
        _preferenceForms["translate"].SetProbeValue("target_language", "en");
        _moduleForms["translate"].SetProbeValue("timeout_s", 9);
        _debounce.Stop(); PreferencesBridge.ProbeAfterWrite = null; resume.TrySetResult();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        prefs = await PreferencesBridge.RunAsync(null, CancellationToken.None);
        if (prefs.GetProperty("values").GetProperty("translate").GetProperty("target_language").GetString() != "en") throw new InvalidOperationException("native_close_dropped_late_edit");
        var saved = await PreferencesBridge.RunConfigurationAsync("translate", null, CancellationToken.None);
        if (saved.GetProperty("fields").EnumerateArray().Single(item => item.GetProperty("key").GetString() == "timeout_s").GetProperty("value").GetDouble() != 9)
            throw new InvalidOperationException("native_close_dropped_late_config");
        HudLog.Line("settings-autosave-probe=passed timer+mixed-writes+pages+defaults+credential-retention+switch+reload-indicator+cross-page-recovery+in-flight-edits+close-drain scope=isolated");
    }
    async Task VerifyInFlightEditsAsync()
    {
        async Task Check(string kind, string page, Action first, Action next, Func<bool> dirty)
        {
            HudLog.Line("settings-in-flight-probe kind=" + kind);
            var written = new TaskCompletionSource(); var resume = new TaskCompletionSource();
            PreferencesBridge.ProbeAfterWrite = () => { written.TrySetResult(); return resume.Task; };
            first(); _debounce.Stop(); Task<bool> saving = FlushAsync();
            try
            {
                try { await written.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (TimeoutException) { throw new InvalidOperationException("native_write_gate_timeout_" + kind); }
                next(); _debounce.Stop();
            }
            finally { PreferencesBridge.ProbeAfterWrite = null; resume.TrySetResult(); }
            if (!await saving) throw new InvalidOperationException("native_save_failed_" + kind);
            // A timer flush may already be queued on the same writer. It may either
            // retain the later draft or commit it; both are valid, but not a false success.
            if ((_pending.Count > 0 || dirty()) && _status.Text == "已自动保存。")
                throw new InvalidOperationException("native_save_wrong_status_" + kind);
            if (!await FlushBeforeActionAsync() || _pending.Count > 0 || !_navigation.IsEnabled || dirty())
                throw new InvalidOperationException("native_save_did_not_drain");
        }
        var preferences = _preferenceForms["translate"]; var config = _moduleForms["translate"];
        await Check("preference", "translate", () => preferences.SetProbeValue("target_language", "zh"), () => preferences.SetProbeValue("target_language", "en"), () => preferences.HasChanges);
        await Check("configuration", "translate", () => config.SetProbeValue("timeout_s", 6), () => config.SetProbeValue("timeout_s", 7), () => config.HasChanges);
        SelectModule("general"); await _moduleLoad;
        await RereadAsync("general");
        var controls = _controlForms["general"]; var tray = (ToggleSwitch)controls.Reveal("tray_visible")!;
        await Check("control", "general", () => tray.IsOn = true, () => tray.IsOn = false, () => controls.HasChanges);
        SelectModule("translate"); await _moduleLoad;
        void SetModule(bool value) { _moduleValues["translate"] = value; Edited("translate"); }
        await Check("module", "translate", () => SetModule(false), () => SetModule(true), () => _moduleValues["translate"] != _moduleOriginals["translate"]);
        _credentials!.Reveal("tencent"); await Task.Delay(100);
        await Check("credential", "translate", () => _credentials!.SetProbeValues("_A"), () => _credentials!.SetProbeValues("_B"), () => _credentials!.HasChanges);
        var data = await PreferencesBridge.RunAsync(null, _lifetime.Token);
        if (data.GetProperty("values").GetProperty("translate").GetProperty("target_language").GetString() != "en")
            throw new InvalidOperationException("native_save_late_readback");
        data = await PreferencesBridge.RunConfigurationAsync("translate", null, _lifetime.Token);
        if (data.GetProperty("fields").EnumerateArray().Single(item => item.GetProperty("key").GetString() == "timeout_s").GetProperty("value").GetDouble() != 7)
            throw new InvalidOperationException("native_save_late_config_readback");
        data = await PreferencesBridge.RunControlsAsync(null, _lifetime.Token);
        if (data.GetProperty("values").GetProperty("tray_visible").GetBoolean() || !data.GetProperty("values").GetProperty("module_translate_enabled").GetBoolean())
            throw new InvalidOperationException("native_save_late_controls_readback");
        string probeRepo = Path.GetDirectoryName(Path.GetFullPath(PreferencesBridge.ProbeTools!))!;
        string vault = Path.Combine(probeRepo, ".toolbox-state", "probe-credentials.dpapi");
        if (Lat3ncyToolbox.Core.Config.CredentialStore.ResolveSecret("tencent.secret_id", null, vault) != "ISOLATED_NATIVE_ID_B"
            || Lat3ncyToolbox.Core.Config.CredentialStore.ResolveSecret("tencent.secret_key", null, vault) != "ISOLATED_NATIVE_SECRET_B")
            throw new InvalidOperationException("native_save_late_credential_readback");
        string fixture = File.ReadAllText(Path.Combine(PreferencesBridge.ProbeTools!, "translate", "config.toml"));
        if (fixture.Contains("ISOLATED_NATIVE_SECRET_B"))
            throw new InvalidOperationException("native_save_late_credential_plaintext_leak");
    }
    async Task VerifyQueuedDefaultsAsync()
    {
        var written = new TaskCompletionSource(); var resume = new TaskCompletionSource();
        var resetWritten = new TaskCompletionSource(); var resetResume = new TaskCompletionSource();
        try
        {
            // Hold a real module write so the first reset is queued. A later choice
            // equal to the old committed value must still survive the reset.
            PreferencesBridge.ProbeAfterWrite = () => { written.TrySetResult(); return resume.Task; };
            _moduleForms["translate"].SetProbeValue("timeout_s", 8); _debounce.Stop();
            Task<bool> blocking = FlushAsync(); await written.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Task firstReset = RestoreDefaultsAsync();
            _preferenceForms["translate"].SetProbeValue("target_language", "en"); _debounce.Stop();
            PreferencesBridge.ProbeAfterWrite = () => { resetWritten.TrySetResult(); return resetResume.Task; };
            resume.TrySetResult(); await resetWritten.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var data = await PreferencesBridge.RunAsync(null, _lifetime.Token);
            if (data.GetProperty("values").GetProperty("translate").GetProperty("target_language").GetString() != "en")
                throw new InvalidOperationException("native_queued_reset_lost_edit");
            // Queue another reset before the first reset response is accepted. It
            // must clear the newer override, rather than persist an explicit default.
            Task secondReset = RestoreDefaultsAsync(); _debounce.Stop();
            PreferencesBridge.ProbeAfterWrite = null; resetResume.TrySetResult();
            if (!await blocking) throw new InvalidOperationException("native_reset_blocker_failed");
            await Task.WhenAll(firstReset, secondReset);
            if (!await FlushBeforeActionAsync()) throw new InvalidOperationException("native_reset_flush_failed");
            data = await PreferencesBridge.RunAsync(null, _lifetime.Token);
            using var overlay = JsonDocument.Parse(File.ReadAllText(Path.Combine(PreferencesBridge.ProbeTools!, "..", ".toolbox-state", "preferences.json")));
            if (overlay.RootElement.GetProperty("values").TryGetProperty("translate", out _)
                || _resetPreferences.ContainsKey("translate") || _preferenceForms["translate"].HasChanges || _restore.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("native_second_reset_not_consumed");
            if (data.GetProperty("values").GetProperty("translate").GetProperty("target_language").GetString() != "auto"
                || data.GetProperty("values").GetProperty("tts").GetProperty("rate").GetString() != "+5%")
                throw new InvalidOperationException("native_reset_changed_other_page");
            if (!(await PreferencesBridge.RunCredentialsAsync(null, _lifetime.Token)).GetProperty("providers")[0].GetProperty("fields")[1].GetProperty("configured").GetBoolean())
                throw new InvalidOperationException("native_reset_erased_credentials");
            HudLog.Line("settings-reset-probe=passed queued-edit+second-reset+unpin-default+other-page+credentials scope=isolated");
        }
        finally { PreferencesBridge.ProbeAfterWrite = null; resume.TrySetResult(); resetResume.TrySetResult(); }
    }
    async Task VerifySaveRecoveryAsync()
    {
        // Two genuine CAS failures on an isolated controls file, viewed from an unrelated
        // page. Recovery must navigate first and discard only its explicitly named page.
        SelectModule("power"); await _moduleLoad;
        SelectModule("audio"); await _moduleLoad;
        _moduleValues["power"] = false; Edited("power");
        _moduleValues["audio"] = false; Edited("audio"); _debounce.Stop();
        var data = await PreferencesBridge.RunControlsAsync(null, _lifetime.Token);
        await PreferencesBridge.RunControlsAsync(new { revision = data.GetProperty("revision").GetString(), changes = new { tray_visible = false } }, _lifetime.Token);
        SelectModule("general"); await _moduleLoad;
        if (_saveErrors.Count != 2 || _errorPage == null || _errorPage == "general" || !_error.IsOpen)
            throw new InvalidOperationException("native_recovery_wrong_page");
        if (await FlushBeforeActionAsync() || !_navigation.IsEnabled || _pending.Count != 2)
            throw new InvalidOperationException("native_failed_save_left_editors_paused");
        await ApplyReloadAsync();
        if (_errorPage == null || !_saveErrors.ContainsKey(_errorPage) || !_navigation.IsEnabled || _reloading)
            throw new InvalidOperationException("native_reload_hid_save_error");
        string first = _errorPage, other = first == "power" ? "audio" : "power";
        await RecoverAsync();
        if (_module != first || _moduleValues[first] || _moduleValues[other] || _saveErrors.Count != 2)
            throw new InvalidOperationException("native_recovery_navigation_discarded");
        string configPath = Path.Combine(PreferencesBridge.ProbeTools!, first == "power" ? "power-policy" : "audio-switcher", "config.toml");
        byte[] original = File.ReadAllBytes(configPath);
        try
        {
            File.WriteAllText(configPath, "[invalid fixture");
            await RecoverAsync();
            if (_moduleValues[first] || _moduleValues[other] || _saveErrors.Count != 2 || !_pending.Contains(first))
                throw new InvalidOperationException("native_failed_reread_discarded_draft");
        }
        finally { File.WriteAllBytes(configPath, original); }
        await RecoverAsync();
        if (!_moduleValues[first] || _moduleValues[other] || !_pending.Contains(other) || _saveErrors.Count != 1 || _errorPage != other)
            throw new InvalidOperationException("native_recovery_lost_other_draft");
        await RecoverAsync(); await RecoverAsync();
        if (_saveErrors.Count > 0 || _error.IsOpen || _pending.Count > 0 || !_moduleValues[other])
            throw new InvalidOperationException("native_recovery_did_not_clear");
        _moduleValues[other] = false; Edited(other);
        if (!await FlushAsync()) throw new InvalidOperationException("native_recovery_revision_stale");
        _moduleValues[other] = true; Edited(other);
        if (!await FlushAsync()) throw new InvalidOperationException("native_recovery_revision_retarget");
        SelectModule("translate"); await _moduleLoad;
    }
    internal async Task VerifyModulePagesAsync()
    {
        foreach (string page in new[] { "translate", "tts", "ocr", "capture", "raycast", "audio", "theme", "power", "rgb", "general", "hotkeys" })
        {
            SelectModule(page); await _moduleLoad;
            if (!_pages.ContainsKey(page)) throw new InvalidOperationException("module_load_failed");
            if (_moduleForms.TryGetValue(page, out var form)) form.VerifyEditorRoundTrips();
            _preferenceForms.GetValueOrDefault(page)?.VerifyEditorRoundTrips();
        }
        SelectModule("translate"); await _moduleLoad;
        await VerifySearchAsync();
        HudLog.Line("settings-module-pages=passed count=11 merged=translate+tts credentials=metadata-only");
    }
    async Task VerifySearchAsync()
    {
        if (!_readOnlyProbe) throw new InvalidOperationException("probe_required");
        var catalog = await _search.CatalogAsync();
        foreach (var (page, kind, target) in new[] {
            ("tts","field","cache.max_files"), ("tts","preference","rate"), ("hotkeys","control","binding_SpeakSelectedText"),
            ("translate","credential","tencent"), ("theme","module","module_theme_enabled"),
            ("general","section","maintenance"), ("capture","section","capture_activity"), ("general","control","tray_visible"),
            ("raycast","module","module_raycast_enabled"), ("raycast","field","general.enabled"), ("raycast","field","commands.next_wallpaper") })
        {
            var item = catalog.Single(entry => entry.Page == page && entry.Kind == kind && entry.Target == target);
            await RevealSearchAsync(item);
            if (_module != page || _status.Text != "已定位：" + item.Label) throw new InvalidOperationException("settings_search_target_failed");
        }
        if (SettingsSearch.Match(catalog,"朗读快捷键").FirstOrDefault()?.Target != "binding_SpeakSelectedText") throw new InvalidOperationException("settings_search_ranking_failed");
        SelectModule("translate"); await _moduleLoad;
        HudLog.Line("settings-search=passed metadata+11-targets+ranking scope=read-only");
    }
    internal async Task VerifyNavigationLayoutAsync()
    {
        if (!_readOnlyProbe) throw new InvalidOperationException("probe_required");
        var original = AppWindow.Size; double scale = Math.Max(96, Native.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this))) / 96.0;
        try
        {
            foreach (var (width, mode) in new[] { (1040, NavigationViewDisplayMode.Expanded), (720, NavigationViewDisplayMode.Compact), (360, NavigationViewDisplayMode.Minimal) })
            {
                AppWindow.Resize(new SizeInt32((int)(width * scale), original.Height)); await Task.Delay(120);
                if (_navigation.DisplayMode != mode) throw new InvalidOperationException("navigation_layout_failed");
                double x = _pageTitle.TransformToVisual(_navigation).TransformPoint(new Windows.Foundation.Point()).X;
                double contentX = _scroll.TransformToVisual(_navigation).TransformPoint(new Windows.Foundation.Point()).X + 24;
                if (Math.Abs(x - contentX) > 1 || _titleBar.ActualHeight < 32) throw new InvalidOperationException("settings_header_alignment_failed");
                if (_pageActions.Children.FirstOrDefault() is ToggleSwitch toggle && (toggle.ActualWidth > 44 || Math.Abs(SettingsToggleLayout.TrackTrailingSpace(toggle)) > 1)) throw new InvalidOperationException("settings_switch_trailing_space");
            }
            HudLog.Line("settings-navigation=passed expanded+compact+minimal switches=right");
        }
        finally { AppWindow.Resize(original); }
    }
}
