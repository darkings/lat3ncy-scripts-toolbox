# 后续更新计划

已完成的功能见[最新更新](releases/2026-11-25-capture-results.md)。以下为后续方向，按使用收益和依赖关系安排；列入计划不代表已经实现。

此前已完成：HUD＋anchor 复合发布的手动回滚入口、版本/差异预览与备份列表，见[2026-11-25 回滚入口](releases/2026-11-25-hud-rollback.md)。

此前完成：Raycast 脚本的成功/仅失败/静默提示与诊断输出范围，见[2026-11-25 Raycast 参数](releases/2026-11-25-raycast-options.md)。

此前完成：非敏感配置备份、导入预览、版本迁移与冲突检查，见[2026-11-25 配置迁移](releases/2026-11-25-config-transfer.md)。

此前完成：Caffeine 托盘状态一致性与显示/到期/主题/Explorer 恢复的运行验证，见[2026-11-25 Caffeine 托盘](releases/2026-11-25-caffeine-tray.md)。

此前完成：维护任务中心显示构建/验证/部署/恢复阶段与安全阶段取消，见[2026-11-25 维护任务中心](releases/2026-11-25-maintenance-center.md)。

此前已完成：截图/录屏命名模板、完成后动作与最近结果操作，见[2026-11-25 截图与录屏](releases/2026-11-25-capture-results.md)。

上一优先项已完成：根目录 `.NET 10` 统一方案（`Toolbox.sln`：`Toolbox.Core`、`toolbox-cli.exe`、`toolbox-bg.exe`、`CursorSizeHost.exe`、`PowerPolicyHost.exe`）、WinUI Settings 全页面进程内去 Python 化、截图 watcher 原生切管、以及**情景配置**（办公 / 演示 / 游戏一键切换，保留 CapsLock 基础键、冲突检查与一键恢复）。

已完成架构加固与核心扩展：TOML/凭据/PowerPolicyHost 解耦与加固、Watchdog 互斥对齐、AI SSE 流式动作与自定义 `[ai_prompts]`、鉴权冷却与无损长文分段、原生 RDP 档案服务与 WinUI 管理卡片、情景引擎 2.0 自动切换、Current-User SID Named Pipe RPC 服务端、`Toolbox.Core.Tests` 迁移至 xUnit（NuGet），以及零 UAC 增量部署与 Raycast `fullOutput` 一键上线。

## 后续扩展

| 顺序 | 方向 | 计划内容 | 完成标准 |
| --- | --- | --- | --- |
| 1 | 旧脚本彻底退场 | 已清理 13 个遗留 `.vbs` / PowerPolicy v1 脚本（保留 `PowerPolicy.Identity.ps1` 供启动/回滚测试复用），恢复断言已迁入 xUnit | 已完成（全量离线与 xUnit 通过） |
| 2 | 凭证与新引擎启用 | 已补分级 OCR（`ocr-tiered` + `auto` 引擎选项）、翻译面板 TTS 语速菜单与可选 `tools/tts/requirements-sherpa.in`；PyPI 探测（2026-12-22）：系统 Python `3.15.2`、OCR venv `3.14.10`，PyPI 最新 `sherpa-onnx 2.0.4` / `rapidocr 3.10.1` / `windows-capture 2.0.1`（按需独立 venv 启用，不破坏现有 `.venv314` 与锁文件） | 已完成适配与兼容探测；可选模型按需安装验收 |
| 3 | 设备与恢复验证 | 睡眠恢复（`styx` 盒盖测试已通过）、多屏 DPI、耳机切换、RGB 断连与重连 | `styx` 盒盖已确认正常；其余待在真实物理硬件上逐项记录结果 |

## 已完成扩展（2026-12-22）

- **RPC 零冷启动快路径**：`ToolboxRpcServer` 扩展 `translate` 路由与慢请求超时，`toolbox-cli`（`status` / `scene` / `audio` / `translate`）优先走 Named Pipe RPC 并自动回退。
- **翻译全量切原生 C# 单轨**：`TranslationEngine.TranslateWithProgressAsync` 支持无损长文断点续传、进度协议与真实 `fallback_reason`，AHK 划词翻译已切至 `toolbox-cli translate`。
- **WinUI 设置彻底去 Python 化**：新增纯 C# `ConfigTransferService`（兼容 v1 包格式，支持可选 AES-256-GCM 加密打包 DPAPI 密钥）与 `StatusBridgeService.GetFullDiagnosticsJson`（纯 C# 扫描 `.dist-info/METADATA`）。
- **Raycast RDP 复用原生解析**：`connect-rdp.ps1` 已切换至 `toolbox-cli rdp resolve`，移除手写正则 TOML 解析器。
- **AI 与视觉增强**：新增内置词典预设、可选术语表（`glossary.toml`）、WinUI `[ai_prompts]` 可视化编辑卡片，以及截图「AI 解读」多模态流式入口（`ai-vision`）。
- **情景引擎 2.0 与历史导出**：新增外接显示器/电池硬件触发、自定义情景 CRUD 与差异预览；翻译历史支持关键词搜索、收藏防淘汰、批量导出 Markdown / Anki CSV（UTF-8 BOM + RFC 4180）。
- **自签证书零 UAC 更新器**：新增 `scripts/Register-PowerPolicyUpdater.ps1`（含交互用户 RX 任务 ACL 授权），配置后 `Build-Toolbox.ps1` 可对 `PowerPolicyHost.exe` 签名并触发系统维护任务完成免 UAC 同步；同时启用 `<Deterministic>true</Deterministic>` 并在 `Build-Toolbox.ps1` 加入 `src/PowerPolicyHost` 源码哈希门控，无电源代码改动时跳过重发布（真正日常 0 UAC）。
- **Python 3.14 统一与可选引擎适配**：工具箱 `.python-version`、OCR `.venv314`、TTS 运行时 profile、AHK/RGB/WinUI 解析器均已收敛到 Python `3.14.10`；已验证 `cp314` 可解析 `sherpa-onnx==2.0.4`、`rapidocr==3.10.1`、`windows-capture==2.0.1`（按需独立 venv 启用）；`tts_player.py` 支持 `parse_sherpa_speed(rate)`，`install-deps.py` 支持 `--with-sherpa`；分级 OCR 已全链路打通（`ocr.py --image --stdout` + `ocr_host.py` + `toolbox-cli ocr-tiered` + `screenshot-ocr.ps1` `"auto"` 分支）。
- **CI 与发布自动化**：`.github/workflows/offline-windows.yml` 已对齐 Python `3.14` 并补充 `status`/`scene`/`rdp`/`doctor` 冒烟；新增 `scripts/New-ReleaseNotes.ps1` 自动按约定式提交生成 Release Notes。
- **并发 RPC、统一体检与 AHK 分级 OCR**：`ToolboxRpcServer` 改为 4 并发 `SemaphoreSlim` + `Task.Run` 异步分发，新增 `rdp-resolve` / `ocr-winrt` / `theme-next-wallpaper` / `doctor` 快路径路由；新增统一隐私安全体检服务 `ToolboxDoctorService`（`toolbox-cli doctor` 与 WinUI「深度体检」卡片复用），并清理 `StatusBridgeService` 遗留 PowerPolicy v1 心跳逻辑；`Run-OcrWorkflow.ps1` 补齐 `winrt` / `auto` 分级 OCR 分支，`ocr/config.toml` 默认切换为 `"auto"`。
- **诊断白名单对齐、Sherpa 模型管理与边界收口**：`doctor.py` 与 `support_bundle.py` 补齐 `openai`/`ollama`/`llm` 与 `sherpa` 引擎白名单；新增 `tools/tts/manage-sherpa-models.py`（支持 `--check`、SHA-256 校验、防路径穿越安全解压与原子替换）与 WinUI「离线神经语音（Sherpa-ONNX）」状态卡片；`ocr-tiered` 的 WinRT 阶段优先复用 RPC，`ToolboxDoctorService` 增加 `\Lat3ncyToolbox-PowerPolicy-Updater` 只读注册检查；明确 `tools/translate/translate.py` 仅作未构建 CLI 回退与离线回归参考。
- **RGB 原生 C# 引擎（Phase 1～3 全量完成）**：在 `src/Toolbox.Core/Rgb/` 实现零外部依赖的 `RgbAmbientMath`、`Hi75HidDriver`（Win32 `HidD_SetFeature` 520B）、`OpenRgbClient`（SDK v0..v4 二进制 TCP）、`ScreenSampler`（零分配 `BitBlt`）、可选 WinRT `WgcScreenSampler`（`Windows.Graphics.Capture`）与 `RgbAmbientService`，接入 `toolbox-cli rgb`、`toolbox-bg rgb-ambient`、`toggle-rgb.ps1` 与 RPC `rgb-status`/`rgb-toggle`；已退役旧 Python RGB 实现（`-61,520` 行），并在 `Build-Toolbox.ps1` 加入发布前自动暂停/恢复原生 `RGB-Ambient`。
- **双机 Kokoro-82M 离线 TTS 与原生路由追踪**：`styx` 与 `nyx` 均已打通 Python 3.14 + `sherpa-onnx 2.0.4` + Kokoro-82M 离线中英合成，修复 Sherpa 成功日志签名并新增 `[sherpa]` 说话人配置与空闲自动退出预热 worker（`sherpa_worker.py`）；`manage-sherpa-models.py` 补齐截断归档 `EOFError` 结构化错误处理；`TranslationEngine` 与 `toolbox-cli translate` 实现 `--trace-file` 脱敏路由追踪。
- **热重载、设置面板打磨与自愈巡检**：接入 `theme-reload` RPC / `toolbox-cli theme reload` 替代废弃的 5 个 `Theme-*` 任务；`PowerPolicyHost` 支持 `config.toml` 指纹变更热重载（免 UAC）并修复 `Install-Toolbox.ps1 -SyncPowerPolicyOnly` 交互用户主体保护；设置面板默认落地「常规」页、导航分组分隔线、TTS 试听与预热释放卡片、RGB 状态与按需检测卡片、语速/音调/音量 `Slider + NumberBox` 联动、`openai`/`ollama`/`sherpa` 下拉选项、`hi75.exe` 只读兼容化、`TomlDocumentStore` 严格表头校验与 DPAPI 探针更新；补齐 RGB 构建中断自愈标记（`Build-Toolbox.ps1` + `WatchdogService`）、`doctor` 的 RGB 与 `PowerPolicy` 主体检查，以及主托盘快捷菜单（氛围灯 / 主题 / 壁纸 / 快速体检）。

## 候选功能

- **文本结果面板**：已实现原文／译文对照、历史检索/收藏与 Markdown / Anki CSV 导出。
- **远程桌面配置**：已实现本机档案管理、`toolbox-cli rdp` 与 WinUI 设置卡片；凭据独立保存。

OCR、翻译和朗读的基础使用已由用户确认。后续专项测试覆盖取消、失败、连续调用、设备和显示环境，结果见[功能检查记录](../tools/settings/FUNCTION-REVIEW.md)。

每批按实现、针对性验证、适当的实际检查和代码审阅推进。自动化通过与设备效果分别记录；发布产物恢复与源码、个人配置恢复分别处理。
