using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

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
    private static readonly object Gate = new();

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public sealed record SceneDefinition(
        string Id,
        string Label,
        string Description,
        IReadOnlyDictionary<string, bool> Overrides);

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

    public static string GetSnapshotJson(string repoRoot)
    {
        var state = ReadState(repoRoot);
        var items = Scenes.Select(s => new
        {
            id = s.Id,
            label = s.Label,
            description = s.Description,
            active = string.Equals(state.Active, s.Id, StringComparison.Ordinal)
        }).ToArray();

        return JsonSerializer.Serialize(new
        {
            status = "ok",
            version = 1,
            active = state.Active,
            can_restore = state.PreviousValues is { Count: > 0 },
            applied_utc = state.AppliedUtc,
            scenes = items
        }, CompactJson);
    }

    public static string ApplySceneJson(string repoRoot, string sceneId)
    {
        var scene = Scenes.FirstOrDefault(s => string.Equals(s.Id, sceneId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("invalid_scene");

        lock (Gate)
        {
            using var ctrlDoc = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repoRoot));
            string revision = ctrlDoc.RootElement.GetProperty("revision").GetString()!;
            var currentValues = ReadValuesDictionary(ctrlDoc.RootElement.GetProperty("values"));

            var state = ReadState(repoRoot);
            // Preserve the original user baseline across chained scene switches.
            var backup = state.PreviousValues is { Count: > 0 } ? state.PreviousValues : currentValues;

            var changes = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (k, v) in scene.Overrides)
            {
                // Hard safety invariant: never disable or rebind CapsLockIme base key.
                if (k is "feature_CapsLockIme_enabled" or "hotkey_CapsLockIme_enabled" or "binding_CapsLockIme")
                    continue;
                changes[k] = v;
            }
            changes["feature_CapsLockIme_enabled"] = true;
            changes["hotkey_CapsLockIme_enabled"] = true;

            // Validate conflicts & write atomically via ControlsBridgeService.
            ControlsBridgeService.ApplyRequestJson(repoRoot, new { revision, changes });

            WriteState(repoRoot, scene.Id, backup, DateTimeOffset.UtcNow.ToString("O"));
        }

        return GetSnapshotJson(repoRoot);
    }

    public static string RestoreJson(string repoRoot)
    {
        lock (Gate)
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
            WriteState(repoRoot, "", null, "");
        }

        return GetSnapshotJson(repoRoot);
    }

    private sealed record SceneState(string Active, Dictionary<string, object>? PreviousValues, string AppliedUtc);

    private static SceneState ReadState(string repoRoot)
    {
        string path = StatePath(repoRoot);
        if (!File.Exists(path))
            return new SceneState("", null, "");
        try
        {
            byte[] raw = AtomicFile.ReadBytesBounded(path, MaxStateBytes);
            bool hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
            string text = Encoding.UTF8.GetString(raw, hasBom ? 3 : 0, raw.Length - (hasBom ? 3 : 0));
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new SceneState("", null, "");
            string active = root.TryGetProperty("active", out var aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString() ?? "" : "";
            string applied = root.TryGetProperty("applied_utc", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() ?? "" : "";
            Dictionary<string, object>? prev = null;
            if (root.TryGetProperty("previous_values", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
                prev = ReadValuesDictionary(pEl);
            return new SceneState(active, prev, applied);
        }
        catch
        {
            return new SceneState("", null, "");
        }
    }

    private static void WriteState(string repoRoot, string active, Dictionary<string, object>? previousValues, string appliedUtc)
    {
        string path = StatePath(repoRoot);
        var payload = new
        {
            version = 1,
            active,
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

    private static string StatePath(string repoRoot) =>
        Path.Combine(RepoLocator.GetStateDirectory(repoRoot), "scene-profile.json");
}
