using System.Globalization;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Ops;

/// <summary>
/// In-process mirror of `tools/configuration_schema.py` + `tools/toolbox_configuration.py`.
/// Provides explicit non-secret schema metadata, strict validation, protected-file checks,
/// comment-preserving atomic TOML updates, and reload-pending marking with zero Python.
/// </summary>
public static partial class ConfigurationBridgeService
{
    private const int MaxConfigBytes = 256 * 1024;
    private static readonly object WriteGate = new();

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public sealed record FieldSpec(
        string Key,
        string Label,
        object Default,
        string Type,
        object[]? Choices = null,
        double? Minimum = null,
        double? Maximum = null,
        string Help = "",
        bool Readonly = false);

    public sealed record ModuleSpec(
        string Id,
        string Title,
        string RelativePath,
        string Effect,
        FieldSpec[] Fields);

    private static FieldSpec BoolF(string key, string label, bool def, string help = "") =>
        new(key, label, def, "bool", null, null, null, help);

    private static FieldSpec IntF(string key, string label, int def, double? min = null, double? max = null, int[]? choices = null, string help = "") =>
        new(key, label, def, "int", choices?.Cast<object>().ToArray(), min, max, help);

    private static FieldSpec NumF(string key, string label, double def, double? min = null, double? max = null, string help = "") =>
        new(key, label, def, "number", null, min, max, help);

    private static FieldSpec StrF(string key, string label, string def, string[]? choices = null, string help = "", bool isReadonly = false) =>
        new(key, label, def, "string", choices?.Cast<object>().ToArray(), null, null, help, isReadonly);

    private static FieldSpec ListF(string key, string label, string[] def, string help = "") =>
        new(key, label, def, "list", null, null, null, help);

    private static FieldSpec MapF(string key, string label, Dictionary<string, int> def, string help = "") =>
        new(key, label, def, "map", null, null, null, help);

    public static readonly IReadOnlyDictionary<string, ModuleSpec> Modules = BuildSchema();

    private static Dictionary<string, ModuleSpec> BuildSchema() => new(StringComparer.Ordinal)
    {
        ["raycast"] = new("raycast", "Raycast 脚本", "tools/raycast-scripts/config.toml",
            "自动保存，下次调用脚本时生效。仅控制仓库内 Raycast 入口，不更改 AHK、Raycast 快捷键或底层功能配置。打开工具箱设置始终可用。",
            [
                BoolF("general.enabled", "启用 Raycast 脚本", true),
                BoolF("commands.screenshot", "截图", true, "复制、等待时间与额外目录共用“截图与录屏”设置。"),
                BoolF("commands.record_screen", "录屏", true, "复制、等待时间与额外目录共用“截图与录屏”设置。"),
                BoolF("commands.screenshot_ocr", "截图识别", true, "引擎和模型共用“截图识别”设置。"),
                BoolF("commands.screenshot_translate", "截图翻译", true, "共用截图识别、翻译与朗读功能的设置和总开关。"),
                BoolF("commands.next_wallpaper", "下一张壁纸", true, "目录和锁屏联动共用“主题、壁纸与背光”设置。"),
                BoolF("commands.toggle_rgb", "切换灯光", true, "设备与效果共用“氛围灯”设置；临时熄灯与功能总开关不同。"),
                BoolF("commands.switch_scene", "场景切换", true, "一键切换工作/演示/游戏场景并支持恢复切换前状态。"),
                BoolF("commands.connect_rdp", "连接 RDP", true, "从本地 resources/rdp/profiles.toml 启动配置的远程桌面主机。"),
                BoolF("maintenance.restart_autohotkey", "重启工具箱", true, "允许从 Raycast 手动重启 AHK/HUD；保存此项不会重启。"),
                BoolF("maintenance.reload_ime_hud", "重建界面与定位器", true, "需同时启用“重启工具箱”；保存此项不会编译或停止进程。"),
                BoolF("maintenance.deploy_toolbox", "一键构建并上线", true, "运行 Build-Toolbox.ps1 -DeployWinUi；仅电源组件哈希变化时才弹一次 UAC。"),
                BoolF("maintenance.diagnose_ime_hud_anchor", "诊断光标定位", true, "默认只读；命令的 Restart 参数仍是单独的显式操作。"),
                BoolF("maintenance.fix_rdp_clipboard_prompt", "远程桌面剪贴板修复入口", true, "仅控制命令是否可用，不修改系统策略或触发提权。"),
                BoolF("maintenance.upgrade_packages", "升级系统软件（Scoop / Winget）", true, "从 Raycast 检查或升级 Scoop 与 Winget 软件包，并自动清理 Scoop 旧版本与缓存。"),
                StrF("notify.mode", "成功提示方式", "success", ["success", "failure", "silent"], "成功：成功与失败都提示；仅失败：只在失败时提示；静默：不弹系统通知。"),
                StrF("diagnostics.scope", "诊断输出范围", "full", ["brief", "full"], "完整含日志摘录；简要只保留结论标记，不改变诊断结果。"),
            ]),
        ["capture"] = new("capture", "截图与录屏", "tools/raycast-scripts/capture/config.toml",
            "自动保存，下次从 Raycast 截图或录屏时生效。额外目录只复制成品文件，Windows 原保存位置不变。",
            [
                BoolF("screenshot.enabled", "启用截图入口", true),
                BoolF("screenshot.copy_to_clipboard", "完成后复制截图到剪贴板", true, "仅控制工具箱的完成后复制，Windows 截图工具自身的复制行为不变。"),
                IntF("screenshot.wait_timeout_s", "截图等待上限（秒）", 180, 5, 3600),
                StrF("screenshot.extra_directory", "额外保存目录（留空不复制）", ""),
                StrF("screenshot.name_template", "截图副本命名模板", "{mode}-{yyyyMMdd}-{HHmmss}-{guid8}", help: "仅用于额外目录副本；可用 {mode} {yyyyMMdd} {HHmmss} {guid8} {guid}。"),
                StrF("screenshot.after_action", "截图完成后动作", "none", ["none", "open", "reveal"], "仅在复制成功、存在可用结果文件时执行。"),
                BoolF("record.enabled", "启用录屏入口", true),
                BoolF("record.copy_to_clipboard", "完成后复制视频文件到剪贴板", true, "仅控制工具箱的完成后复制，不更改 Windows 截图工具设置。"),
                IntF("record.wait_timeout_s", "录屏等待上限（秒）", 1800, 30, 86400),
                StrF("record.extra_directory", "额外保存目录（留空不复制）", ""),
                StrF("record.name_template", "录屏副本命名模板", "{mode}-{yyyyMMdd}-{HHmmss}-{guid8}", help: "仅用于额外目录副本；可用 {mode} {yyyyMMdd} {HHmmss} {guid8} {guid}。"),
                StrF("record.after_action", "录屏完成后动作", "none", ["none", "open", "reveal"], "仅在复制成功、存在可用结果文件时执行。"),
            ]),
        ["translate"] = new("translate", "翻译设置", "tools/translate/config.toml",
            "自动保存，下次翻译生效。厂商密钥在本页设置；Google 作为保底。",
            [
                NumF("timeout_s", "单次网络操作超时（秒）", 4.0, 0.25, 12),
                IntF("max_chars", "短文字符上限", 2000, 1, 20000),
                IntF("cache.max_size_mb", "缓存容量（MB）", 10, 1, 10240),
                IntF("cache.max_files", "缓存文件数", 500, 1, 100000),
                StrF("tencent.region", "腾讯云区域", "ap-guangzhou"),
                StrF("tencent.endpoint", "腾讯云服务域名", "tmt.tencentcloudapi.com", help: "修改域名会改变文本和签名请求的发送目标。"),
                IntF("tencent.project_id", "腾讯云项目 ID", 0, 0, int.MaxValue),
                StrF("aliyun.endpoint", "阿里云服务域名", "mt.cn-hangzhou.aliyuncs.com", help: "修改域名会改变文本和签名请求的发送目标。"),
                StrF("openai.base_url", "OpenAI / Ollama 接口地址", "", help: "本地 Ollama 示例：http://127.0.0.1:11434/v1；留空不启用。"),
                StrF("openai.model", "OpenAI / Ollama 模型名", "translategemma", help: "配合本地 Ollama 或 OpenAI 兼容接口使用。"),
            ]),
        ["tts"] = new("tts", "朗读设置", "tools/tts/config.toml",
            "自动保存，下次朗读生效。",
            [
                IntF("concurrency", "同时合成片段数", 2, 1, 10),
                BoolF("log_text", "在本地日志记录朗读正文", false, "开启后原文会写入朗读日志；关闭不删除已有日志。"),
                IntF("cache.max_size_mb", "缓存容量（MB）", 100, 1, 10240),
                IntF("cache.max_files", "缓存文件数", 2000, 1, 100000),
                IntF("sherpa.zh_sid", "Kokoro 中文说话人编号", 45, 0, 200),
                IntF("sherpa.en_sid", "Kokoro 英文说话人编号", 0, 0, 200),
                IntF("sherpa.worker_idle_seconds", "离线语音预热驻留秒数（0 关闭）", 180, 0, 1800),
            ]),
        ["ocr"] = new("ocr", "截图识别", "tools/raycast-scripts/ocr/config.toml",
            "保存后下次 OCR 生效。auto 优先使用 WinRT（<100ms），无结果或失败时回退 RapidOCR；模型文件需先安装，不自动下载。",
            [
                StrF("ocr", "独立 OCR 引擎", "rapidocr", ["system", "winrt", "rapidocr", "auto"]),
                StrF("model", "模型预设", "default", help: "对应下面的 default / mobile；也支持原文件已有的自定义预设名称。"),
                StrF("models.default.det", "default 模型 · det", "", help: "留空使用包内置模型；路径相对 OCR 目录。"),
                StrF("models.default.cls", "default 模型 · cls", "", help: "留空使用包内置模型；路径相对 OCR 目录。"),
                StrF("models.default.rec", "default 模型 · rec", "", help: "留空使用包内置模型；路径相对 OCR 目录。"),
                StrF("models.mobile.det", "mobile 模型 · det", "", help: "留空使用包内置模型；路径相对 OCR 目录。"),
                StrF("models.mobile.cls", "mobile 模型 · cls", "", help: "留空使用包内置模型；路径相对 OCR 目录。"),
                StrF("models.mobile.rec", "mobile 模型 · rec", "", help: "留空使用包内置模型；路径相对 OCR 目录。"),
            ]),
        ["audio"] = new("audio", "音频切换", "tools/audio-switcher/config.toml",
            "保存后下次切换或朗读预热时生效。此页不切换设备、不运行提权操作。",
            [
                ListF("preferred.headset_keywords", "耳机匹配词（每行一个）", ["AirPods"]),
                ListF("preferred.headset_exclude", "耳机排除词（每行一个）", ["Hands-Free", "Hands Free", "iPhone"]),
                ListF("preferred.speaker_keywords", "扬声器匹配词（按行优先）", ["G27Q2", "NVIDIA High Definition Audio"]),
                ListF("preferred.speaker_exclude", "扬声器排除词（每行一个）", ["Virtual"]),
                IntF("behavior.connect_wait_ms", "等待建链（毫秒）", 12000, 1000, 12000, help: "受现有 AHK 总预算限制，设置中心上限 12000；更长等待需同时调整超时契约。"),
                IntF("behavior.poll_ms", "建链轮询（毫秒）", 200, 50, 1000),
                BoolF("behavior.pnp_fallback", "允许 PnP 连接回退", false, "后续连接时可能需要管理员权限。"),
                BoolF("behavior.auto_elevate", "权限错误时允许自动提权重试", false),
                BoolF("tts.auto_switch_before_play", "朗读前预热并切换到首选耳机", false),
            ]),
        ["theme"] = new("theme", "主题、壁纸与背光", "tools/theme-scheduler/config.toml",
            "保存不立即更改桌面。由常驻 ImeHudWinUi 内置主题调度器自动生效，无需计划任务。",
            [
                StrF("general.switch_type", "切换类型", "mode", ["mode", "theme"]),
                BoolF("general.show_notification", "切换时显示通知", false),
                StrF("schedule.trigger_mode", "调度方式", "sun", ["sun", "fixed"]),
                StrF("schedule.latitude", "纬度（留空按既有 IP 定位）", ""),
                StrF("schedule.longitude", "经度（留空按既有 IP 定位）", ""),
                StrF("schedule.fixed_light_time", "浅色时间（HH:mm）", "07:00"),
                StrF("schedule.fixed_dark_time", "深色时间（HH:mm）", "19:00"),
                BoolF("mode_settings.switch_apps", "切换应用深浅色", true),
                BoolF("mode_settings.switch_system", "切换系统任务栏深浅色", false),
                BoolF("wallpaper.enabled", "壁纸联动", false),
                StrF("wallpaper.directory", "壁纸目录", ""),
                StrF("wallpaper.light_wallpaper", "浅色壁纸文件", ""),
                StrF("wallpaper.dark_wallpaper", "深色壁纸文件", ""),
                BoolF("wallpaper.sync_lock_screen", "锁屏背景跟随壁纸", false),
                BoolF("wallpaper.on_light_switch", "切到浅色时换一张壁纸", false, "仅在颜色真的切换时轮换；与深色项同时开启则深浅各换一张。"),
                BoolF("wallpaper.on_dark_switch", "切到深色时换一张壁纸", false, "仅在颜色真的切换时轮换；未勾选的一侧保持当前壁纸。"),
                StrF("theme_settings.light_theme_file", "浅色主题文件或名称", "light.theme"),
                StrF("theme_settings.dark_theme_file", "深色主题文件或名称", "dark.theme"),
                BoolF("cursor.enabled", "鼠标方案联动", true),
                StrF("cursor.light_color", "浅色光标配色", "light"),
                StrF("cursor.dark_color", "深色光标配色", "dark"),
                StrF("cursor.light_dir", "浅色光标目录（优先于配色）", ""),
                StrF("cursor.dark_dir", "深色光标目录（优先于配色）", ""),
                StrF("cursor.light_scheme", "浅色鼠标方案名称", "Cursor Concept 3 Light"),
                StrF("cursor.dark_scheme", "深色鼠标方案名称", "Cursor Concept 3 Dark"),
                BoolF("keyboard_backlight.enabled", "ThinkPad 背光联动", true),
                IntF("keyboard_backlight.light_level", "浅色背光档位", 0, choices: [0, 1, 2]),
                IntF("keyboard_backlight.dark_level", "深色背光档位", 1, choices: [0, 1, 2]),
                IntF("keyboard_backlight.idle_timeout_seconds", "背光闲置熄灭（秒，0 不自动熄灭）", 30, 0, 86400),
                BoolF("keyboard_backlight.wake_on_mouse_click", "鼠标点击唤醒背光", true),
            ]),
        ["power"] = new("power", "电源与唤醒", "tools/power-policy/config.toml",
            "保存后由后台电源守护自动热生效（未运行时可点左侧「重载」或重启任务）；命令行显式参数仍优先。",
            [
                IntF("general.interval_seconds", "检查间隔（秒）", 1, 1, 60),
                StrF("general.task_name", "任务名前缀", "PowerPolicy", help: "不能为空，不含路径分隔符或 Windows 文件名保留字符。"),
                IntF("power.ac_standby_seconds", "插电 · 睡眠（秒，0 永不）", 0, 0, 86400),
                IntF("power.ac_hibernate_seconds", "插电 · 休眠（秒，0 永不）", 0, 0, 86400),
                IntF("power.ac_video_idle_seconds", "插电 · 关屏（秒，0 永不）", 600, 0, 86400),
                IntF("power.dc_standby_seconds", "电池 · 睡眠（秒，0 永不）", 1800, 0, 86400),
                IntF("power.dc_hibernate_seconds", "电池 · 休眠（秒，0 永不）", 3600, 0, 86400),
                IntF("power.dc_video_idle_seconds", "电池 · 关屏（秒，0 永不）", 600, 0, 86400),
                StrF("caffeine.coffee_dir", "Caffeine 状态目录", @"%LOCALAPPDATA%\coffee", help: "不能为空；支持环境变量。"),
                BoolF("wake.disable_timers", "禁用唤醒定时器", true),
                BoolF("wake.disable_devices", "禁用未豁免设备的唤醒能力", false, "重启任务应用时会改变设备持久设置；留空豁免列表保留键鼠/HID。"),
                StrF("wake.keep", "设备唤醒豁免（分号分隔）", ""),
            ]),
        ["rgb"] = new("rgb", "氛围灯", "tools/rgb/config.toml",
            "保存后需重启氛围灯生效。打开此页不会自动连接 OpenRGB 或 HID 设备，点击顶部卡片「检测设备」才按需探测。",
            [
                StrF("capture.backend", "抓屏后端", "bitblt", ["bitblt", "wgc", "auto", "mss", "pil", "dxcam"]),
                IntF("capture.output_w", "采样宽度", 32, 1, 4096),
                IntF("capture.output_h", "采样高度", 32, 1, 4096),
                IntF("capture.monitor", "显示器编号（0 为虚拟桌面）", 1, 0, 64),
                IntF("capture.sample_step", "稀疏采样步长", 8, 1, 256),
                IntF("capture.fps_active", "活动帧率", 12, 1, 60),
                IntF("capture.fps_idle", "静止帧率", 6, 1, 60),
                IntF("capture.threshold", "发色差阈值", 6, 0, 255),
                StrF("capture.region", "抓屏区域（空 / full / x,y,w,h）", ""),
                StrF("process.color_mode", "取色算法", "dominant", ["dominant", "mean"], "dominant 按主色调聚类取色（避免红蓝混成紫）；mean 为整屏加权均值。"),
                NumF("process.ema_alpha", "EMA 系数", 0.18, 0.001, 1),
                IntF("process.min_brightness", "最低有效亮度", 22, 0, 255),
                NumF("process.min_valid_ratio", "最低有效像素比例", 0.12, 0, 1),
                IntF("process.snap_delta", "切场瞬切色差", 80, 0, 999),
                NumF("process.gamma", "Gamma", 0.8, 0.1, 5),
                NumF("process.saturation_boost", "饱和度系数", 1.05, 0, 3),
                IntF("process.brightness_lift_peak", "等比亮度抬升目标（0 关闭）", 210, 0, 255, help: "保持 R:G:B 比例不变，将偏暗主色等比拉升到目标峰值亮度（推荐 210），避免调高 Gamma 导致红光发粉。"),
                NumF("process.lerp_alpha", "插值系数", 0.5, 0.001, 1),
                BoolF("process.auto_off", "暗场自动熄灯", false),
                IntF("process.off_brightness", "熄灯亮度阈值", 2, 0, 255),
                NumF("process.off_hold_s", "暗场持续时间（秒）", 8.0, 0, 3600),
                BoolF("openrgb.enabled", "启用 OpenRGB", true),
                IntF("openrgb.brightness", "OpenRGB 亮度（%）", 100, 0, 100),
                StrF("openrgb.mode", "OpenRGB 模式", "Direct"),
                ListF("openrgb.device_match", "OpenRGB 设备匹配（每行一个）", ["gigabyte", "b550", "ds3h"]),
                MapF("openrgb.zone_sizes", "灯区 LED 数量（JSON 对象）", new() { ["D_LED1"] = 36, ["D_LED2"] = 36 }),
                BoolF("hi75.enabled", "启用 HI75", true),
                StrF("hi75.path", "HI75 HID 路径（auto 自动选择）", "auto"),
                IntF("hi75.brightness", "HI75 亮度（%）", 100, 0, 100),
                StrF("hi75.exe", "HI75 独立程序（已由原生 HID 取代）", "dist/hi75/hi75.exe", help: "当前版本已内置原生 C# HID 驱动，此项仅保留配置兼容。", isReadonly: true),
                IntF("hi75.led_count", "HI75 LED 数量", 120, 1, 2048),
                NumF("hi75.keepalive_s", "HI75 保活间隔（秒）", 0.7, 0.05, 60),
                NumF("hi75.min_interval_s", "HI75 最短发色间隔（秒）", 0.08, 0.01, 60),
                IntF("hi75.min_delta", "HI75 最低色差", 8, 0, 255),
                NumF("hi75.settle_s", "HI75 等待稳定（秒）", 0.0, 0, 60),
                IntF("hi75.settle_delta", "HI75 稳定色差", 14, 0, 255),
                IntF("hi75.stable_frames", "HI75 稳定帧数", 1, 1, 600),
                NumF("behavior.idle_timeout", "进入静止帧率的等待（秒）", 3.0, 0, 3600),
                NumF("behavior.log_interval", "日志最短间隔（秒）", 5.0, 0.1, 3600),
            ]),
    };

    [GeneratedRegex(@"^(?:[01]\d|2[0-3]):[0-5]\d$")]
    private static partial Regex FixedTimeRegex();

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9.-]{0,251}[A-Za-z0-9])?$")]
    private static partial Regex HostnameRegex();

    [GeneratedRegex(@"^-?\d+,-?\d+,[1-9]\d*,[1-9]\d*$")]
    private static partial Regex RegionRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex MapKeyRegex();

    [GeneratedRegex(@"^[^\\/:*?""<>|]{1,128}$")]
    private static partial Regex TaskNameRegex();

    public static string GetSnapshotJson(string repoRoot, string module)
    {
        var spec = GetSpec(module);
        string path = ResolveModulePath(repoRoot, spec);
        byte[] raw = ReadConfigBytes(path);
        var toml = TomlDocumentStore.Parse(raw, literalBackslashStrings: module == "power");

        var fieldRows = new List<object>(spec.Fields.Length);
        foreach (var f in spec.Fields)
        {
            bool hasVal = toml.Entries.TryGetValue(f.Key, out var entry);
            object val = hasVal ? NormalizeOutputValue(entry!.Value, f.Type, f.Default) : f.Default;
            fieldRows.Add(new
            {
                key = f.Key,
                label = f.Label,
                @default = f.Default,
                type = f.Type,
                choices = f.Choices,
                minimum = f.Minimum,
                maximum = f.Maximum,
                help = f.Help,
                @readonly = f.Readonly,
                value = val,
                source = hasVal ? "config" : "default"
            });
        }

        return JsonSerializer.Serialize(new
        {
            status = "ok",
            version = 1,
            module,
            title = spec.Title,
            effect = spec.Effect,
            config = spec.RelativePath,
            revision = ComputeSha256(raw),
            fields = fieldRows
        }, CompactJson);
    }

    public static string ApplyRequestJson(string repoRoot, string module, object request)
    {
        var spec = GetSpec(module);
        string json = JsonSerializer.Serialize(request);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("invalid_request");

        var root = doc.RootElement;
        int propCount = 0;
        foreach (var p in root.EnumerateObject())
        {
            propCount++;
            if (p.Name is not ("changes" or "revision"))
                throw new InvalidOperationException("invalid_request");
        }
        if (propCount != 2)
            throw new InvalidOperationException("invalid_request");

        string? expectedRev = root.GetProperty("revision").ValueKind == JsonValueKind.String
            ? root.GetProperty("revision").GetString()
            : null;
        if (expectedRev == null || root.GetProperty("changes").ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("invalid_request");

        var validated = ValidateChanges(spec, root.GetProperty("changes"));
        string path = ResolveModulePath(repoRoot, spec);

        bool changed = false;
        string updatedRev = "";

        lock (WriteGate)
        {
            byte[] raw = ReadConfigBytes(path);
            if (!string.Equals(ComputeSha256(raw), expectedRev, StringComparison.Ordinal))
                throw new InvalidOperationException("settings_changed_reload");

            if (File.Exists(path))
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & (FileAttributes.ReadOnly | FileAttributes.Encrypted)) != 0)
                    throw new InvalidOperationException("protected_config_manual");
            }

            byte[] updated = TomlDocumentStore.RenderUpdates(raw, validated, literalBackslashStrings: module == "power");
            if (!updated.AsSpan().SequenceEqual(raw))
            {
                if (!ReadConfigBytes(path).AsSpan().SequenceEqual(raw))
                    throw new InvalidOperationException("settings_changed_reload");
                AtomicFile.WriteBytesAtomic(path, updated);
                changed = true;
                updatedRev = ComputeSha256(updated);
            }
        }

        string snapJson = GetSnapshotJson(repoRoot, module);
        if (changed)
        {
            try
            {
                ReloadCoordinatorService.MarkPending(repoRoot, module, validated.Keys, updatedRev);
            }
            catch
            {
                using var snapDoc = JsonDocument.Parse(snapJson);
                var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var p in snapDoc.RootElement.EnumerateObject())
                    dict[p.Name] = p.Value.Clone();
                return JsonSerializer.Serialize(new
                {
                    status = "ok",
                    version = 1,
                    module,
                    title = spec.Title,
                    effect = spec.Effect,
                    config = spec.RelativePath,
                    revision = updatedRev,
                    fields = dict["fields"],
                    reload_state_unavailable = true
                }, CompactJson);
            }
        }
        return snapJson;
    }

    private static Dictionary<string, object> ValidateChanges(ModuleSpec spec, JsonElement changesEl)
    {
        var allowed = spec.Fields.ToDictionary(f => f.Key, StringComparer.Ordinal);
        var result = new Dictionary<string, object>(StringComparer.Ordinal);

        foreach (var prop in changesEl.EnumerateObject())
        {
            string key = prop.Name;
            if (!allowed.TryGetValue(key, out var field) || field.Readonly)
                throw new InvalidOperationException("invalid_field");

            object? parsed = ParseAndValidateField(spec.Id, field, prop.Value);
            if (parsed == null)
                throw new InvalidOperationException($"invalid_{key}");
            result[key] = parsed;
        }
        return result;
    }

    private static object? ParseAndValidateField(string module, FieldSpec field, JsonElement value)
    {
        switch (field.Type)
        {
            case "bool":
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
                return value.GetBoolean();

            case "int":
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int i)) return null;
                if (field.Minimum.HasValue && i < field.Minimum.Value) return null;
                if (field.Maximum.HasValue && i > field.Maximum.Value) return null;
                if (field.Choices != null && !field.Choices.Any(c => c is int ci && ci == i)) return null;
                return i;
            }

            case "number":
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double d) || !double.IsFinite(d)) return null;
                if (field.Minimum.HasValue && d < field.Minimum.Value) return null;
                if (field.Maximum.HasValue && d > field.Maximum.Value) return null;
                return d;
            }

            case "string":
            {
                if (value.ValueKind != JsonValueKind.String) return null;
                string s = value.GetString() ?? "";
                if (s.Length > 2048 || s.Any(c => c < 32)) return null;
                if (module is "power" or "theme" or "audio")
                {
                    if (s.Contains('"') || (module == "power" && s.Contains('#'))) return null;
                }
                if (field.Choices != null && !field.Choices.Any(c => c is string cs && cs == s)) return null;
                if (module == "theme" && field.Key.StartsWith("schedule.fixed_", StringComparison.Ordinal) && !FixedTimeRegex().IsMatch(s))
                    return null;
                if (module == "theme" && field.Key is "schedule.latitude" or "schedule.longitude" && s.Length > 0)
                {
                    if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double coord) || !double.IsFinite(coord))
                        return null;
                    double bound = field.Key.EndsWith("latitude", StringComparison.Ordinal) ? 90 : 180;
                    if (coord < -bound || coord > bound) return null;
                }
                if (field.Key.EndsWith(".endpoint", StringComparison.Ordinal) && !HostnameRegex().IsMatch(s))
                    return null;
                if (module == "rgb" && field.Key == "capture.region" && s is not ("" or "full") && !RegionRegex().IsMatch(s))
                    return null;
                if (module == "rgb" && field.Key == "hi75.exe" && s.Length > 0 && !IsSafeRelativeSubpath(s))
                    return null;
                if (module == "ocr" && field.Key.StartsWith("models.", StringComparison.Ordinal) && s.Length > 0 && !IsSafeRelativeSubpath(s))
                    return null;
                if (module == "power" && field.Key == "caffeine.coffee_dir" && string.IsNullOrWhiteSpace(s))
                    return null;
                if (module == "power" && field.Key == "general.task_name"
                    && (!TaskNameRegex().IsMatch(s) || string.IsNullOrWhiteSpace(s) || s != s.Trim() || s.EndsWith('.')))
                    return null;
                return s;
            }

            case "list":
            {
                if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 64) return null;
                var list = new List<string>(value.GetArrayLength());
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) return null;
                    string s = item.GetString() ?? "";
                    if (s.Length is < 1 or > 128 || s.Any(c => c < 32 || c is '"' or '\\')) return null;
                    list.Add(s);
                }
                if (module == "audio" && list.Count == 0) return null;
                return list;
            }

            case "map":
            {
                if (value.ValueKind != JsonValueKind.Object) return null;
                var map = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var kv in value.EnumerateObject())
                {
                    if (map.Count >= 64 || !MapKeyRegex().IsMatch(kv.Name)) return null;
                    if (kv.Value.ValueKind != JsonValueKind.Number || !kv.Value.TryGetInt32(out int cnt) || cnt < 0 || cnt > 4096)
                        return null;
                    map[kv.Name] = cnt;
                }
                return map;
            }

            default:
                return null;
        }
    }

    private static bool IsSafeRelativeSubpath(string value)
    {
        if (Path.IsPathRooted(value) || value.StartsWith('\\') || value.StartsWith('/') || value.Contains(':'))
            return false;
        string[] parts = value.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return !parts.Any(p => p == "..");
    }

    private static object NormalizeOutputValue(object raw, string type, object fallback) => type switch
    {
        "bool" => raw is bool b ? b : fallback,
        "int" => raw switch { int i => i, long l => (int)l, double d => (int)d, _ => fallback },
        "number" => raw switch { double d => d, long l => (double)l, int i => (double)i, _ => fallback },
        "string" => raw is string s ? s : fallback,
        "list" => raw is IEnumerable<string> seq ? seq.ToArray() : fallback,
        "map" => raw is IReadOnlyDictionary<string, int> m ? m : fallback,
        _ => fallback
    };

    private static ModuleSpec GetSpec(string module) =>
        Modules.TryGetValue(module, out var spec) ? spec : throw new InvalidOperationException("invalid_module");

    private static string ResolveModulePath(string repoRoot, ModuleSpec spec)
    {
        string root = RepoLocator.CanonicalizePath(repoRoot);
        string full = Path.GetFullPath(Path.Combine(root, spec.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("invalid_path");
        return full;
    }

    private static byte[] ReadConfigBytes(string path) =>
        File.Exists(path) ? AtomicFile.ReadBytesBounded(path, MaxConfigBytes) : [];

    private static string ComputeSha256(byte[] raw) =>
        Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
}
