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
| 1 | 旧脚本彻底退场 | 在真机验证后逐步清理剩余旧 `.ps1`/`.vbs` | 全量离线与本地套件通过，无遗留孤儿任务或 VBS |
| 2 | 凭证与新引擎启用 | 按需更新锁文件启用 `sherpa-onnx`、`rapidocr` v2/v3、`windows-capture` | 新后端在真实环境验收 |
| 3 | 设备与恢复验证 | 睡眠恢复、多屏 DPI、耳机切换、RGB 断连与重连 | 在实际设备和可观察环境中记录结果 |

## 候选功能

- **文本结果面板**：原文／译文对照、导出，以及可选的本地历史记录。
- **远程桌面配置**：本机连接档案、分辨率和重定向选项；凭据独立保存。

OCR、翻译和朗读的基础使用已由用户确认。后续专项测试覆盖取消、失败、连续调用、设备和显示环境，结果见[功能检查记录](../tools/settings/FUNCTION-REVIEW.md)。

每批按实现、针对性验证、适当的实际检查和代码审阅推进。自动化通过与设备效果分别记录；发布产物恢复与源码、个人配置恢复分别处理。
