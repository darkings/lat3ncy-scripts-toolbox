using System.Text.Encodings.Web;
using System.Text.Json;

namespace Lat3ncyToolbox.Core.Ops;

/// <summary>
/// In-process mirror of `tools/toolbox_settings_search.py`.
/// Builds the public settings search catalog directly from ConfigurationBridgeService and
/// ControlsBridgeService metadata with zero Python subprocesses.
/// </summary>
public static class SettingsSearchCatalogService
{
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly (string Page, string Label)[] Pages =
    [
        ("general", "常规"),
        ("hotkeys", "功能与快捷键"),
        ("translate", "翻译设置"),
        ("tts", "朗读设置"),
        ("ocr", "截图识别"),
        ("capture", "截图与录屏"),
        ("raycast", "Raycast 脚本"),
        ("audio", "音频切换"),
        ("theme", "主题、壁纸与背光"),
        ("power", "电源与唤醒"),
        ("rgb", "氛围灯"),
    ];

    private static readonly Dictionary<string, string> PageLabels = Pages.ToDictionary(p => p.Page, p => p.Label, StringComparer.Ordinal);

    private static readonly (string Page, string Key, string Label)[] Basics =
    [
        ("translate", "engine", "首选翻译引擎"),
        ("translate", "source_language", "原文语言"),
        ("translate", "target_language", "目标语言"),
        ("translate", "fallback_without_credentials", "未配置密钥时使用 Google 保底"),
        ("translate", "fallback_on_auth_error", "鉴权失败时静默使用 Google 保底"),
        ("translate", "long_text_enabled", "长文分段翻译"),
        ("tts", "engine", "朗读方式"),
        ("tts", "zh_voice", "中文音色"),
        ("tts", "en_voice", "英文音色"),
        ("tts", "rate", "语速（%）"),
        ("tts", "pitch", "音调（Hz）"),
        ("tts", "volume", "音量调整（%）"),
    ];

    private static readonly Dictionary<string, string> HotkeyAliases = new(StringComparer.Ordinal)
    {
        ["SpeakSelectedText"] = "朗读快捷键 TTS",
        ["TranslateSelectedText"] = "翻译快捷键",
        ["ScreenshotTranslate"] = "截图翻译快捷键",
        ["AudioSwitcher"] = "音频快捷键",
    };

    private static readonly Lazy<string> CachedCatalogJson = new(BuildCatalogJson);

    public static string GetCatalogJson() => CachedCatalogJson.Value;

    private static string BuildCatalogJson()
    {
        var items = new List<object>(160);
        void Add(string page, string kind, string target, string label, string keywords = "") =>
            items.Add(new
            {
                page,
                page_label = PageLabels[page],
                kind,
                target,
                label,
                keywords,
                id = $"{page}:{kind}:{target}"
            });

        foreach (var (page, label) in Pages)
        {
            Add(page, "page", "", label);
            if (ConfigurationBridgeService.Modules.ContainsKey(page))
                Add(page, "module", $"module_{page}_enabled", "启用" + label, "开启 关闭 功能开关");
        }

        foreach (var (page, spec) in ConfigurationBridgeService.Modules)
        {
            foreach (var f in spec.Fields)
                Add(page, "field", f.Key, f.Label, $"{f.Key} {f.Help}");
        }

        foreach (var (page, key, label) in Basics)
            Add(page, "preference", key, label, $"{key} {(page == "tts" ? "TTS 语音 声音" : "translation")}");

        Add("general", "control", "tray_visible", "显示工具箱主托盘图标", "托盘 隐藏 tray");

        foreach (var (id, label, kind) in ControlsBridgeService.FeatureCatalog)
        {
            Add("hotkeys", "control", $"feature_{id}_enabled", label, "功能开关 " + id);
            if (kind is not ("leader" or "resident"))
            {
                string extra = HotkeyAliases.TryGetValue(id, out string? a) ? a : "";
                Add("hotkeys", "control", $"binding_{id}", label + "快捷键", $"热键 hotkey {id} {extra}");
            }
        }

        Add("translate", "credential", "tencent", "腾讯云密钥", "key secret API 凭证 tencent");
        Add("translate", "credential", "aliyun", "阿里云密钥", "key secret API 凭证 aliyun");
        Add("general", "section", "scenes", "情景配置", "办公 演示 游戏 场景 模式 scene profile");
        Add("general", "section", "diagnostics", "运行状态与版本", "诊断 进程 status");
        Add("general", "section", "maintenance", "维护操作", "重载 离线检查 依赖 环境");
        Add("capture", "section", "capture_activity", "最近捕获处理", "截图 录屏 结果 剪贴板 额外目录");

        return JsonSerializer.Serialize(new { status = "ok", version = 1, items }, CompactJson);
    }
}
