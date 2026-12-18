using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Ops;

/// <summary>
/// In-process mirror of `tools/toolbox_controls.py` for the WinUI Settings window.
/// Reads `ahk/shortcuts.ahk` defaults and `.toolbox-controls.json`, validates hotkey bindings
/// and conflicts, and writes updates atomically with optimistic revision checks (0 Python).
/// </summary>
public static partial class ControlsBridgeService
{
    private const int MaxControlsBytes = 16384;
    private static readonly object WriteGate = new();

    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly (string Id, string Label)[] Modules =
    [
        ("translate", "翻译"),
        ("tts", "朗读"),
        ("ocr", "截图识别"),
        ("audio", "音频切换"),
        ("theme", "主题、壁纸与背光"),
        ("power", "电源与唤醒"),
        ("rgb", "氛围灯"),
        ("capture", "截图与录屏"),
    ];

    private sealed record FeatureDef(string Id, string Label, string Module, string Kind);

    private static readonly FeatureDef[] Features =
    [
        new("CapsLockIme", "CapsLock 输入法增强", "", "leader"),
        new("SpeakSelectedText", "朗读选中文字", "tts", "hotkey"),
        new("TranslateSelectedText", "划词翻译", "translate", "hotkey"),
        new("ScreenshotTranslate", "截图翻译", "ocr", "hotkey"),
        new("SearchSelectedText", "搜索选中文字", "", "hotkey"),
        new("OpenSelectedTarget", "打开选中目标", "", "hotkey"),
        new("LocateSelectedTarget", "定位选中目标", "", "hotkey"),
        new("AlwaysOnTop", "窗口置顶", "", "hotkey"),
        new("HideActiveWindow", "隐藏当前窗口", "", "hotkey"),
        new("ToggleHiddenFiles", "显示隐藏文件", "", "hotkey"),
        new("ToggleDotfiles", "切换点文件", "", "hotkey"),
        new("ToggleFileExtensions", "显示文件扩展名", "", "hotkey"),
        new("AudioSwitcher", "音频输出切换", "audio", "hotkey"),
        new("KillForegroundProcess", "结束前台进程", "", "hotkey"),
        new("RestartForegroundProcess", "重启前台进程", "", "hotkey"),
        new("SmartPaste", "智能粘贴", "", "hotkey"),
        new("SwitchAppWindowNext", "同应用下一窗口", "", "hotkey"),
        new("SwitchAppWindowPrevious", "同应用上一窗口", "", "hotkey"),
        new("VsCodeCopyPath", "VS Code 复制路径转发", "", "editor-vscode"),
        new("ZedCopyPath", "Zed 复制路径转发", "", "editor-zed"),
        new("ThinkPadBacklight", "ThinkPad 键盘背光", "theme", "resident"),
        new("CaffeineIndicator", "Caffeine 状态图标", "", "resident"),
        new("FindMouse", "摇动定位指针", "", "resident"),
    ];

    public static IReadOnlyList<(string Id, string Label, string Kind)> FeatureCatalog { get; } =
        Features.Select(f => (f.Id, f.Label, f.Kind)).ToArray();

    private const string KeyPattern =
        @"(?:[A-Za-z0-9]|[.,/;=\[\]-]|F(?:[1-9]|1\d|2[0-4])|sc[0-9A-Fa-f]{3}|vk[0-9A-Fa-f]{2}|Tab|Space|Enter|Esc|Escape|Backspace|Delete|Insert|Home|End|PgUp|PgDn|Up|Down|Left|Right|AppsKey|PrintScreen|Pause|ScrollLock|NumLock|Numpad(?:[0-9]|Add|Sub|Mult|Div|Dot|Enter))";

    [GeneratedRegex(@"^\s*static\s+(\w+)\s*:=\s*""([^""\r\n]+)""\s*$", RegexOptions.Multiline)]
    private static partial Regex ShortcutStaticRegex();

    [GeneratedRegex(@"^~?CapsLock\s*&\s*(" + KeyPattern + ")$", RegexOptions.IgnoreCase)]
    private static partial Regex CapsBindingRegex();

    [GeneratedRegex(@"^[~$]*([!^+#]*)(" + KeyPattern + ")$", RegexOptions.IgnoreCase)]
    private static partial Regex ModBindingRegex();

    [GeneratedRegex(@"^sc([0-9a-f]{3})$", RegexOptions.IgnoreCase)]
    private static partial Regex ScanCodeRegex();

    [GeneratedRegex(@"^vk([0-9a-f]{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex VirtualKeyRegex();

    public static string GetSnapshotJson(string repoRoot)
    {
        var (values, revision, shortcuts) = ReadProfile(repoRoot);
        return SerializeSnapshot(values, revision, shortcuts);
    }

    public static string ApplyRequestJson(string repoRoot, object request)
    {
        string json = JsonSerializer.Serialize(request);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("invalid_request");

        var root = doc.RootElement;
        bool hasChanges = false, hasRevision = false;
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name == "changes") hasChanges = true;
            else if (prop.Name == "revision") hasRevision = true;
            else if (prop.Name != "reset_shortcuts")
                throw new InvalidOperationException("invalid_request");
        }
        if (!hasChanges || !hasRevision)
            throw new InvalidOperationException("invalid_request");

        string? expectedRev = root.GetProperty("revision").ValueKind == JsonValueKind.String
            ? root.GetProperty("revision").GetString()
            : null;
        if (expectedRev == null)
            throw new InvalidOperationException("invalid_request");

        bool resetShortcuts = false;
        if (root.TryGetProperty("reset_shortcuts", out var rsEl))
        {
            if (rsEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidOperationException("invalid_request");
            resetShortcuts = rsEl.GetBoolean();
        }

        var changesEl = root.GetProperty("changes");
        if (changesEl.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("invalid_field");

        var shortcuts = LoadShortcutDefaults(repoRoot);
        var baseDefaults = BuildDefaults(shortcuts);
        var changes = ParseAndValidateChanges(changesEl, baseDefaults);

        lock (WriteGate)
        {
            var (values, currentRev, _) = ReadProfile(repoRoot);
            if (!string.Equals(currentRev, expectedRev, StringComparison.Ordinal))
                throw new InvalidOperationException("settings_changed_reload");

            if (resetShortcuts)
            {
                foreach (var (k, v) in baseDefaults)
                {
                    if (k.StartsWith("binding_", StringComparison.Ordinal) || k.StartsWith("hotkey_", StringComparison.Ordinal))
                        values[k] = v;
                }
            }

            foreach (var (k, v) in changes)
                values[k] = v;

            CheckConflicts(values);

            string path = ControlsStore.GetControlsPath(repoRoot);
            byte[] rawBefore = ReadRawBytes(path);
            if (!string.Equals(ComputeSha256(rawBefore), currentRev, StringComparison.Ordinal))
                throw new InvalidOperationException("settings_changed_reload");

            string serialized = JsonSerializer.Serialize(values, IndentedJson).Replace("\r\n", "\n");
            AtomicFile.WriteBytesAtomic(path, Encoding.UTF8.GetBytes(serialized));
        }

        return GetSnapshotJson(repoRoot);
    }

    public static string NormalizeBinding(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 80)
            throw new InvalidOperationException("invalid_binding");
        string trimmed = value.Trim();
        var caps = CapsBindingRegex().Match(trimmed);
        if (caps.Success)
            return "capslock & " + NormalizeBinding(caps.Groups[1].Value);

        var mod = ModBindingRegex().Match(trimmed);
        if (!mod.Success)
            throw new InvalidOperationException("invalid_binding");

        string mods = mod.Groups[1].Value;
        if (mods.Distinct().Count() != mods.Length)
            throw new InvalidOperationException("invalid_binding");

        string key = mod.Groups[2].Value;
        var sc = ScanCodeRegex().Match(key);
        if (sc.Success)
        {
            int code = int.Parse(sc.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (code < 1 || code > 0x1FF) throw new InvalidOperationException("invalid_binding");
        }
        var vk = VirtualKeyRegex().Match(key);
        if (vk.Success)
        {
            int code = int.Parse(vk.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (code < 1 || code > 0xFE) throw new InvalidOperationException("invalid_binding");
        }

        string lowerKey = key.ToLowerInvariant();
        if (lowerKey == "escape") lowerKey = "esc";
        var sb = new StringBuilder(mods.Length + lowerKey.Length);
        foreach (char c in "^!+#")
            if (mods.Contains(c)) sb.Append(c);
        sb.Append(lowerKey);
        return sb.ToString();
    }

    private static Dictionary<string, string> LoadShortcutDefaults(string repoRoot)
    {
        string path = Path.Combine(RepoLocator.CanonicalizePath(repoRoot), "ahk", "shortcuts.ahk");
        if (!File.Exists(path))
            throw new InvalidOperationException("shortcut_defaults_unavailable");
        string source = AtomicFile.ReadTextBounded(path, 256 * 1024);
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in ShortcutStaticRegex().Matches(source))
            found[m.Groups[1].Value] = m.Groups[2].Value;

        foreach (var f in Features)
        {
            if (f.Kind != "resident" && !found.ContainsKey(f.Id))
                throw new InvalidOperationException("shortcut_defaults_unavailable");
        }
        return found;
    }

    private static Dictionary<string, object> BuildDefaults(Dictionary<string, string> shortcuts)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["version"] = 1,
            ["tray_visible"] = true,
        };
        foreach (var (id, _) in Modules)
            result[$"module_{id}_enabled"] = true;
        foreach (var f in Features)
        {
            result[$"feature_{f.Id}_enabled"] = true;
            if (f.Kind != "resident")
            {
                result[$"hotkey_{f.Id}_enabled"] = true;
                result[$"binding_{f.Id}"] = shortcuts[f.Id];
            }
        }
        return result;
    }

    private static (Dictionary<string, object> Values, string Revision, Dictionary<string, string> Shortcuts) ReadProfile(string repoRoot)
    {
        var shortcuts = LoadShortcutDefaults(repoRoot);
        var values = BuildDefaults(shortcuts);
        string path = ControlsStore.GetControlsPath(repoRoot);
        byte[] raw = ReadRawBytes(path);
        if (raw.Length > 0)
        {
            try
            {
                bool hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
                string text = Encoding.UTF8.GetString(raw, hasBom ? 3 : 0, raw.Length - (hasBom ? 3 : 0));
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("invalid_controls");
                if (!doc.RootElement.TryGetProperty("version", out var vEl)
                    || vEl.ValueKind != JsonValueKind.Number || !vEl.TryGetInt32(out int ver) || ver != 1)
                    throw new InvalidOperationException("invalid_controls");

                var seen = new HashSet<string>(StringComparer.Ordinal);
                var parsed = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!seen.Add(prop.Name))
                        throw new InvalidOperationException("invalid_controls");
                    if (prop.Name == "version") continue;
                    if (!values.TryGetValue(prop.Name, out var defVal))
                        throw new InvalidOperationException("invalid_controls");
                    parsed[prop.Name] = ValidateFieldValue(prop.Name, prop.Value, defVal);
                }
                foreach (var (k, v) in parsed)
                    values[k] = v;
                CheckConflicts(values);
            }
            catch
            {
                throw new InvalidOperationException("invalid_controls");
            }
        }
        return (values, ComputeSha256(raw), shortcuts);
    }

    private static Dictionary<string, object> ParseAndValidateChanges(JsonElement changesEl, Dictionary<string, object> baseDefaults)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var prop in changesEl.EnumerateObject())
        {
            if (!seen.Add(prop.Name))
                throw new InvalidOperationException("invalid_controls");
            if (prop.Name == "version" || !baseDefaults.TryGetValue(prop.Name, out var defVal))
                throw new InvalidOperationException("invalid_field");
            result[prop.Name] = ValidateFieldValue(prop.Name, prop.Value, defVal);
        }
        return result;
    }

    private static object ValidateFieldValue(string key, JsonElement value, object defVal)
    {
        if (defVal is bool)
        {
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidOperationException($"invalid_{key}");
            return value.GetBoolean();
        }
        if (key == "binding_CapsLockIme")
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() != (string)defVal)
                throw new InvalidOperationException("capslock_base_is_fixed");
            return value.GetString()!;
        }
        if (key.StartsWith("binding_", StringComparison.Ordinal))
        {
            if (value.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("invalid_binding");
            string raw = value.GetString() ?? "";
            NormalizeBinding(raw);
            return raw;
        }
        throw new InvalidOperationException("invalid_field");
    }

    private static void CheckConflicts(Dictionary<string, object> values)
    {
        var registered = new Dictionary<string, List<(string Name, string Context)>>(StringComparer.Ordinal);
        foreach (var f in Features)
        {
            if (f.Kind is "resident" or "leader") continue;
            if (!(bool)values[$"feature_{f.Id}_enabled"] || !(bool)values[$"hotkey_{f.Id}_enabled"]) continue;
            if (!string.IsNullOrEmpty(f.Module) && !(bool)values[$"module_{f.Module}_enabled"]) continue;
            if (f.Id == "ScreenshotTranslate" && !(bool)values["module_translate_enabled"]) continue;

            string binding = NormalizeBinding((string)values[$"binding_{f.Id}"]);
            string context = f.Kind.StartsWith("editor-", StringComparison.Ordinal) ? f.Kind : "global";
            if (registered.TryGetValue(binding, out var list))
            {
                foreach (var (prev, prevCtx) in list)
                {
                    if (context == "global" || prevCtx == "global" || context == prevCtx)
                        throw new InvalidOperationException($"hotkey_conflict_{prev}_{f.Id}");
                }
            }
            else
            {
                list = [];
                registered[binding] = list;
            }
            list.Add((f.Id, context));
        }
    }

    private static string SerializeSnapshot(
        Dictionary<string, object> values,
        string revision,
        Dictionary<string, string> shortcuts)
    {
        var modulesOut = Modules.Select(m => new { id = m.Id, label = m.Label }).ToArray();
        var featuresOut = Features.Select(f => new
        {
            id = f.Id,
            label = f.Label,
            module = f.Module,
            kind = f.Kind,
            @default = shortcuts.TryGetValue(f.Id, out string? d) ? d : ""
        }).ToArray();

        return JsonSerializer.Serialize(new
        {
            status = "ok",
            version = 1,
            revision,
            values,
            modules = modulesOut,
            features = featuresOut
        }, CompactJson);
    }

    private static byte[] ReadRawBytes(string path)
    {
        if (!File.Exists(path)) return [];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > MaxControlsBytes)
            throw new InvalidOperationException("invalid_controls");
        byte[] buf = new byte[fs.Length];
        int total = 0;
        while (total < buf.Length)
        {
            int n = fs.Read(buf, total, buf.Length - total);
            if (n == 0) break;
            total += n;
        }
        if (total != buf.Length) Array.Resize(ref buf, total);
        return buf;
    }

    private static string ComputeSha256(byte[] raw) =>
        Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
}
