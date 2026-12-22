using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Lat3ncyToolbox.Core.Audio;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;
using Lat3ncyToolbox.Core.Theme;

namespace Lat3ncyToolbox.Core.Ops;

/// <summary>
/// One-click Scene Profiles (Work / Presentation / Gaming) over `.toolbox-controls.json`.
/// Always preserves the CapsLock base key (`CapsLockIme`), validates hotkey conflicts via
/// `ControlsBridgeService` before writing, and snapshots pre-scene values in
/// `.toolbox-state/scene-profile.json` for deterministic one-click restore.
/// </summary>
public static class SceneProfileService
{
    private const int MaxStateBytes = 32768;

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public sealed record SceneDefinition(
        string Id,
        string Label,
        string Description,
        IReadOnlyDictionary<string, bool> Overrides);

    public sealed record SceneAutoRules(
        bool AutoSwitchEnabled,
        string[] GamingProcesses,
        string[] PresentationProcesses,
        bool LinkAudioOnScene,
        bool LinkThemeOnScene,
        bool AutoPresentationOnExternalMonitor = false,
        string AutoSceneOnBattery = "");

    public sealed record SceneDiffItem(string Key, bool Current, bool Target);

    public static readonly SceneDefinition[] Scenes =
    [
        new("work", "办公模式", "开启常用翻译、朗读、截图、智能粘贴与摇鼠寻标，适合日常办公。",
            new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["module_translate_enabled"] = true,
                ["module_tts_enabled"] = true,
                ["module_ocr_enabled"] = true,
                ["module_audio_enabled"] = true,
                ["module_theme_enabled"] = true,
                ["module_capture_enabled"] = true,
                ["feature_SpeakSelectedText_enabled"] = true,
                ["feature_TranslateSelectedText_enabled"] = true,
                ["feature_ScreenshotTranslate_enabled"] = true,
                ["feature_SearchSelectedText_enabled"] = true,
                ["feature_OpenSelectedTarget_enabled"] = true,
                ["feature_LocateSelectedTarget_enabled"] = true,
                ["feature_AlwaysOnTop_enabled"] = true,
                ["feature_HideActiveWindow_enabled"] = true,
                ["feature_ToggleHiddenFiles_enabled"] = true,
                ["feature_ToggleDotfiles_enabled"] = true,
                ["feature_ToggleFileExtensions_enabled"] = true,
                ["feature_AudioSwitcher_enabled"] = true,
                ["feature_KillForegroundProcess_enabled"] = true,
                ["feature_RestartForegroundProcess_enabled"] = true,
                ["feature_SmartPaste_enabled"] = true,
                ["feature_SwitchAppWindowNext_enabled"] = true,
                ["feature_SwitchAppWindowPrevious_enabled"] = true,
                ["feature_FindMouse_enabled"] = true,
                ["feature_CaffeineIndicator_enabled"] = true,
            }),
        new("presentation", "演示模式", "投屏防干扰：保留 CapsLock 基础键与窗口置顶，关闭摇鼠变大、朗读/划词弹窗、氛围灯与杀进程热键。",
            new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["module_rgb_enabled"] = false,
                ["feature_FindMouse_enabled"] = false,
                ["feature_SpeakSelectedText_enabled"] = false,
                ["feature_TranslateSelectedText_enabled"] = false,
                ["feature_ScreenshotTranslate_enabled"] = false,
                ["feature_KillForegroundProcess_enabled"] = false,
                ["feature_RestartForegroundProcess_enabled"] = false,
                ["feature_AlwaysOnTop_enabled"] = true,
                ["feature_AudioSwitcher_enabled"] = true,
                ["feature_CaffeineIndicator_enabled"] = true,
            }),
        new("gaming", "游戏模式", "全屏防误触：保留 CapsLock 基础键与音频切换，关闭摇鼠变大（防甩枪触发）及多数全局快捷键。",
            new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["feature_FindMouse_enabled"] = false,
                ["feature_SpeakSelectedText_enabled"] = false,
                ["feature_TranslateSelectedText_enabled"] = false,
                ["feature_ScreenshotTranslate_enabled"] = false,
                ["feature_SearchSelectedText_enabled"] = false,
                ["feature_OpenSelectedTarget_enabled"] = false,
                ["feature_LocateSelectedTarget_enabled"] = false,
                ["feature_AlwaysOnTop_enabled"] = false,
                ["feature_HideActiveWindow_enabled"] = false,
                ["feature_ToggleHiddenFiles_enabled"] = false,
                ["feature_ToggleDotfiles_enabled"] = false,
                ["feature_ToggleFileExtensions_enabled"] = false,
                ["feature_KillForegroundProcess_enabled"] = false,
                ["feature_RestartForegroundProcess_enabled"] = false,
                ["feature_SmartPaste_enabled"] = false,
                ["feature_SwitchAppWindowNext_enabled"] = false,
                ["feature_SwitchAppWindowPrevious_enabled"] = false,
                ["feature_AudioSwitcher_enabled"] = true,
            }),
    ];

    public static IReadOnlyList<SceneDefinition> GetAllScenes(string repoRoot)
    {
        var list = new List<SceneDefinition>(Scenes);
        list.AddRange(LoadCustomScenes(repoRoot));
        return list;
    }

    public static void SaveCustomScene(string repoRoot, SceneDefinition scene)
    {
        string id = scene.Id?.Trim().ToLowerInvariant() ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[a-z0-9_-]{1,32}$"))
            throw new ArgumentException("invalid_scene_id", nameof(scene));
        if (Scenes.Any(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("cannot_overwrite_builtin_scene");

        var safeOverrides = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (k, v) in scene.Overrides)
        {
            if (k is "feature_CapsLockIme_enabled" or "hotkey_CapsLockIme_enabled" or "binding_CapsLockIme")
                continue;
            safeOverrides[k] = v;
        }

        var existing = LoadCustomScenes(repoRoot).Where(s => !string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();
        existing.Add(new SceneDefinition(id, string.IsNullOrWhiteSpace(scene.Label) ? id : scene.Label.Trim(), scene.Description?.Trim() ?? "", safeOverrides));
        SaveCustomScenes(repoRoot, existing);
    }

    public static bool DeleteCustomScene(string repoRoot, string sceneId)
    {
        string id = sceneId?.Trim().ToLowerInvariant() ?? "";
        if (Scenes.Any(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)))
            return false;
        var existing = LoadCustomScenes(repoRoot);
        int removed = existing.RemoveAll(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return false;
        SaveCustomScenes(repoRoot, existing);
        return true;
    }

    public static SceneDefinition CaptureCurrentAsCustomScene(string repoRoot, string id, string label, string description)
    {
        using var ctrlDoc = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repoRoot));
        var values = ctrlDoc.RootElement.GetProperty("values");
        var overrides = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var prop in values.EnumerateObject())
        {
            if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False
                && (prop.Name.StartsWith("feature_", StringComparison.Ordinal) || prop.Name.StartsWith("module_", StringComparison.Ordinal))
                && prop.Name is not ("feature_CapsLockIme_enabled" or "hotkey_CapsLockIme_enabled"))
            {
                overrides[prop.Name] = prop.Value.GetBoolean();
            }
        }
        var def = new SceneDefinition(id.Trim().ToLowerInvariant(), label.Trim(), description.Trim(), overrides);
        SaveCustomScene(repoRoot, def);
        return def;
    }

    public static IReadOnlyList<SceneDiffItem> PreviewSceneDiff(string repoRoot, string sceneId)
    {
        var scene = GetAllScenes(repoRoot).FirstOrDefault(s => string.Equals(s.Id, sceneId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("invalid_scene");
        using var ctrlDoc = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repoRoot));
        var values = ctrlDoc.RootElement.GetProperty("values");
        var diffs = new List<SceneDiffItem>();
        foreach (var (k, target) in scene.Overrides)
        {
            if (k is "feature_CapsLockIme_enabled" or "hotkey_CapsLockIme_enabled" or "binding_CapsLockIme")
                continue;
            bool current = values.TryGetProperty(k, out var curEl) && curEl.ValueKind == JsonValueKind.True;
            if (current != target)
                diffs.Add(new SceneDiffItem(k, current, target));
        }
        return diffs;
    }

    public static string GetSnapshotJson(string repoRoot)
    {
        var state = ReadState(repoRoot);
        var builtInIds = Scenes.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var items = GetAllScenes(repoRoot).Select(s => new
        {
            id = s.Id,
            label = s.Label,
            description = s.Description,
            custom = !builtInIds.Contains(s.Id),
            active = string.Equals(state.Active, s.Id, StringComparison.Ordinal)
        }).ToArray();

        return JsonSerializer.Serialize(new
        {
            status = "ok",
            version = 1,
            active = state.Active,
            auto_applied = state.AutoApplied,
            can_restore = state.PreviousValues is { Count: > 0 },
            applied_utc = state.AppliedUtc,
            scenes = items
        }, CompactJson);
    }

    public static SceneAutoRules GetRules(string repoRoot)
    {
        string path = RulesPath(repoRoot);
        if (!File.Exists(path))
            return new SceneAutoRules(false, [], [], false, false, false, "");
        try
        {
            using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(path, MaxStateBytes));
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object)
                return new SceneAutoRules(false, [], [], false, false, false, "");

            return new SceneAutoRules(
                AutoSwitchEnabled: r.TryGetProperty("auto_switch_enabled", out var ae) && ae.ValueKind == JsonValueKind.True,
                GamingProcesses: ReadNormalizedProcessArray(r, "gaming_processes"),
                PresentationProcesses: ReadNormalizedProcessArray(r, "presentation_processes"),
                LinkAudioOnScene: r.TryGetProperty("link_audio_on_scene", out var la) && la.ValueKind == JsonValueKind.True,
                LinkThemeOnScene: r.TryGetProperty("link_theme_on_scene", out var lt) && lt.ValueKind == JsonValueKind.True,
                AutoPresentationOnExternalMonitor: r.TryGetProperty("auto_presentation_on_external_monitor", out var em) && em.ValueKind == JsonValueKind.True,
                AutoSceneOnBattery: r.TryGetProperty("auto_scene_on_battery", out var bat) && bat.ValueKind == JsonValueKind.String ? bat.GetString() ?? "" : "");
        }
        catch
        {
            return new SceneAutoRules(false, [], [], false, false, false, "");
        }
    }

    public static void SaveRules(string repoRoot, SceneAutoRules rules)
    {
        var payload = new
        {
            version = 1,
            auto_switch_enabled = rules.AutoSwitchEnabled,
            gaming_processes = NormalizeProcessList(rules.GamingProcesses),
            presentation_processes = NormalizeProcessList(rules.PresentationProcesses),
            link_audio_on_scene = rules.LinkAudioOnScene,
            link_theme_on_scene = rules.LinkThemeOnScene,
            auto_presentation_on_external_monitor = rules.AutoPresentationOnExternalMonitor,
            auto_scene_on_battery = (rules.AutoSceneOnBattery ?? "").Trim().ToLowerInvariant()
        };
        AtomicFile.WriteTextAtomic(RulesPath(repoRoot), JsonSerializer.Serialize(payload, CompactJson));
    }

    public static (string Action, string? SceneId) EvaluateAutoTrigger(
        string repoRoot,
        string? foregroundProcessName,
        int monitorCount = 1,
        bool? onAcPower = null)
    {
        var rules = GetRules(repoRoot);
        bool anyRuleEnabled = rules.AutoSwitchEnabled
            || rules.AutoPresentationOnExternalMonitor
            || !string.IsNullOrWhiteSpace(rules.AutoSceneOnBattery);
        if (!anyRuleEnabled)
            return ("none", null);

        string proc = NormalizeProcessName(foregroundProcessName);
        string? matched = null;
        if (rules.AutoSwitchEnabled && !string.IsNullOrEmpty(proc))
        {
            if (rules.GamingProcesses.Contains(proc, StringComparer.OrdinalIgnoreCase))
                matched = "gaming";
            else if (rules.PresentationProcesses.Contains(proc, StringComparer.OrdinalIgnoreCase))
                matched = "presentation";
        }
        if (matched == null && rules.AutoPresentationOnExternalMonitor && monitorCount >= 2)
            matched = "presentation";
        if (matched == null && onAcPower == false && !string.IsNullOrWhiteSpace(rules.AutoSceneOnBattery))
            matched = rules.AutoSceneOnBattery.Trim().ToLowerInvariant();

        var state = ReadState(repoRoot);
        if (matched != null)
        {
            // Never override a manually selected scene.
            if (!string.IsNullOrEmpty(state.Active) && !state.AutoApplied)
                return ("none", null);
            if (string.Equals(state.Active, matched, StringComparison.OrdinalIgnoreCase))
                return ("none", null);
            return ("apply", matched);
        }

        if (state.AutoApplied && !string.IsNullOrEmpty(state.Active))
            return ("restore", null);
        return ("none", null);
    }

    public static string ApplySceneJson(string repoRoot, string sceneId, bool autoTriggered = false)
    {
        var scene = GetAllScenes(repoRoot).FirstOrDefault(s => string.Equals(s.Id, sceneId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("invalid_scene");

        WithSceneMutex(repoRoot, () =>
        {
            using var ctrlDoc = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repoRoot));
            string revision = ctrlDoc.RootElement.GetProperty("revision").GetString()!;
            var currentValues = ReadValuesDictionary(ctrlDoc.RootElement.GetProperty("values"));

            var state = ReadState(repoRoot);
            // Incremental baseline: record only keys touched by the scene, preserving user edits
            // to unrelated hotkeys/modules across scene apply/restore cycles.
            var backup = state.PreviousValues is { Count: > 0 }
                ? new Dictionary<string, object>(state.PreviousValues, StringComparer.Ordinal)
                : new Dictionary<string, object>(StringComparer.Ordinal);

            var changes = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (k, v) in scene.Overrides)
            {
                // Hard safety invariant: never disable or rebind CapsLockIme base key.
                if (k is "feature_CapsLockIme_enabled" or "hotkey_CapsLockIme_enabled" or "binding_CapsLockIme")
                    continue;
                if (!backup.ContainsKey(k) && currentValues.TryGetValue(k, out var curVal))
                    backup[k] = curVal;
                changes[k] = v;
            }
            changes["feature_CapsLockIme_enabled"] = true;
            changes["hotkey_CapsLockIme_enabled"] = true;

            // Validate conflicts & write atomically via ControlsBridgeService.
            ControlsBridgeService.ApplyRequestJson(repoRoot, new { revision, changes });

            WriteState(repoRoot, scene.Id, backup, DateTimeOffset.UtcNow.ToString("O"), autoTriggered);
        });

        // Best-effort linked actions (audio / theme) outside the controls mutex.
        try
        {
            var rules = GetRules(repoRoot);
            if (rules.LinkAudioOnScene && string.Equals(scene.Id, "gaming", StringComparison.Ordinal))
                new AudioSwitcherService(repoRoot).EnsureHeadset();
            if (rules.LinkThemeOnScene)
            {
                if (string.Equals(scene.Id, "gaming", StringComparison.Ordinal))
                    WindowsColorModeService.ApplyColorMode(ThemeMode.Dark, switchApps: true, switchSystem: false);
                else if (string.Equals(scene.Id, "presentation", StringComparison.Ordinal))
                    WindowsColorModeService.ApplyColorMode(ThemeMode.Light, switchApps: true, switchSystem: false);
            }
        }
        catch { }

        return GetSnapshotJson(repoRoot);
    }

    public static string RestoreJson(string repoRoot)
    {
        WithSceneMutex(repoRoot, () =>
        {
            var state = ReadState(repoRoot);
            if (state.PreviousValues == null || state.PreviousValues.Count == 0)
                throw new InvalidOperationException("no_scene_backup");

            using var ctrlDoc = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repoRoot));
            string revision = ctrlDoc.RootElement.GetProperty("revision").GetString()!;

            var restoreChanges = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (k, v) in state.PreviousValues)
            {
                if (k == "version") continue;
                restoreChanges[k] = v;
            }

            ControlsBridgeService.ApplyRequestJson(repoRoot, new { revision, changes = restoreChanges });
            WriteState(repoRoot, "", null, "", false);
        });

        return GetSnapshotJson(repoRoot);
    }

    private static string[] ReadNormalizedProcessArray(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        return NormalizeProcessList(el.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? ""));
    }

    private static string[] NormalizeProcessList(IEnumerable<string> raw) =>
        raw.Select(NormalizeProcessName).Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string NormalizeProcessName(string? name)
    {
        string n = name?.Trim().ToLowerInvariant() ?? "";
        if (n.EndsWith(".exe", StringComparison.Ordinal))
            n = n[..^4];
        return n;
    }

    private static void WithSceneMutex(string repoRoot, Action action)
    {
        string repoHash = RepoLocator.ComputeRepoHashHex(repoRoot, 16);
        using var mutex = new Mutex(false, $"Local\\Lat3ncyToolbox-Scene-{repoHash}");
        bool acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                throw new TimeoutException("scene_mutex_timeout");
            action();
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private sealed record SceneState(string Active, Dictionary<string, object>? PreviousValues, string AppliedUtc, bool AutoApplied);

    private static SceneState ReadState(string repoRoot)
    {
        string path = StatePath(repoRoot);
        if (!File.Exists(path))
            return new SceneState("", null, "", false);
        try
        {
            byte[] raw = AtomicFile.ReadBytesBounded(path, MaxStateBytes);
            bool hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
            string text = Encoding.UTF8.GetString(raw, hasBom ? 3 : 0, raw.Length - (hasBom ? 3 : 0));
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new SceneState("", null, "", false);
            string active = root.TryGetProperty("active", out var aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString() ?? "" : "";
            string applied = root.TryGetProperty("applied_utc", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() ?? "" : "";
            bool autoApplied = root.TryGetProperty("auto_applied", out var aaEl) && aaEl.ValueKind == JsonValueKind.True;
            Dictionary<string, object>? prev = null;
            if (root.TryGetProperty("previous_values", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
                prev = ReadValuesDictionary(pEl);
            return new SceneState(active, prev, applied, autoApplied);
        }
        catch
        {
            return new SceneState("", null, "", false);
        }
    }

    private static void WriteState(string repoRoot, string active, Dictionary<string, object>? previousValues, string appliedUtc, bool autoApplied)
    {
        string path = StatePath(repoRoot);
        var payload = new
        {
            version = 1,
            active,
            auto_applied = autoApplied,
            applied_utc = appliedUtc,
            previous_values = previousValues
        };
        AtomicFile.WriteTextAtomic(path, JsonSerializer.Serialize(payload, CompactJson));
    }

    private static Dictionary<string, object> ReadValuesDictionary(JsonElement obj)
    {
        var dict = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name == "version") continue;
            if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                dict[prop.Name] = prop.Value.GetBoolean();
            else if (prop.Value.ValueKind == JsonValueKind.String)
                dict[prop.Name] = prop.Value.GetString() ?? "";
        }
        return dict;
    }

    private static List<SceneDefinition> LoadCustomScenes(string repoRoot)
    {
        string path = CustomScenesPath(repoRoot);
        var list = new List<SceneDefinition>();
        if (!File.Exists(path)) return list;
        try
        {
            using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(path, MaxStateBytes));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                string label = item.TryGetProperty("label", out var lEl) ? lEl.GetString() ?? id : id;
                string desc = item.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "";
                var ov = new Dictionary<string, bool>(StringComparer.Ordinal);
                if (item.TryGetProperty("overrides", out var ovEl) && ovEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in ovEl.EnumerateObject())
                    {
                        if (p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            ov[p.Name] = p.Value.GetBoolean();
                    }
                }
                if (!string.IsNullOrWhiteSpace(id))
                    list.Add(new SceneDefinition(id, label, desc, ov));
            }
        }
        catch { }
        return list;
    }

    private static void SaveCustomScenes(string repoRoot, List<SceneDefinition> scenes)
    {
        var payload = scenes.Select(s => new
        {
            id = s.Id,
            label = s.Label,
            description = s.Description,
            overrides = s.Overrides
        }).ToArray();
        AtomicFile.WriteTextAtomic(CustomScenesPath(repoRoot), JsonSerializer.Serialize(payload, CompactJson));
    }

    private static string StatePath(string repoRoot) =>
        Path.Combine(RepoLocator.GetStateDirectory(repoRoot), "scene-profile.json");

    private static string RulesPath(string repoRoot) =>
        Path.Combine(RepoLocator.GetStateDirectory(repoRoot), "scene-rules.json");

    private static string CustomScenesPath(string repoRoot) =>
        Path.Combine(RepoLocator.GetStateDirectory(repoRoot), "custom-scenes.json");
}
