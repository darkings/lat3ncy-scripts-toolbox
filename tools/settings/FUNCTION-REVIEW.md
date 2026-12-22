# 功能检查与后续范围（2026-11-24）

当前状态已纳入合并的 PR #3、#4、#5。OCR、翻译和朗读基础使用已有用户确认；下表说明最近自动检查与专项实际效果的范围。整体更新见[最新记录](../../docs/releases/2026-11-24-toolbox.md)。

| 功能 | 本轮检查 | 实际效果边界 |
| --- | --- | --- |
| 翻译 | Google 保底、鉴权分类、超时/缓存、长文发布与取消等既有离线回归；基础偏好恢复默认并发修复 | 未用真实文本发起云端鉴权或在线翻译 |
| 朗读 | 既有本地/在线回退、片段调度、进程生命周期与配置回归 | 未播放新音频，未切换音频设备 |
| 音频切换 | 既有设备选择、等待预算、配置读写及 AHK 生命周期离线回归 | 未切换设备；生产音频 exe 沿用既有产物，直接调用仍有原限制 |
| OCR / 截图翻译 | 既有 OCR 宿主、任务状态和取消回归；两条 Raycast 入口的启停拦截 | 未框选或读取用户桌面内容，未加载新模型 |
| 截图 / 录屏 | 隔离文件的稳定/释放、会话替换、复制失败和结果隐私回归；命名模板、完成后动作门控与最近结果权限回归 | 未启动真实截图/录屏，未观察打开/定位的视觉结果，不修改系统保存位置 |
| 主题 / 壁纸 | 既有配置解析与关闭入口回归；壁纸命令读取共享主题配置 | 未切换桌面/锁屏、背光或调度计划 |
| 电源 | 既有心跳归属、恢复、配置读写离线回归；部署后查询当前运行元数据 | 未在本轮更改睡眠、唤醒或 Caffeine 策略 |
| 灯光 | 既有灯区/颜色回归；绝对路径/PID 创建身份、任务归属、跨仓库拒绝、并发锁及退出协议隔离验证 | 未连接 OpenRGB、开关灯或执行 RGB 停止命令，用户禁用状态保持 |
| AHK / HUD | 原生回归、设置十一页、IPC 生命周期、复合发布及失败恢复测试 | 新重建入口已实际部署，运行检查正常；失败恢复仅在隔离文件/进程桩中验证 |
| RDP 修复 | 仅审查入口及禁用拦截 | 未执行修复、提权或修改系统策略；不宣称兼容当前系统补丁 |

## 已修复的非设置问题

`reload-ime-hud.ps1` 现在调用统一 `Rebuild-ToolboxHud.ps1`：隔离构建 HUD 与 anchor、来源/产物与 self-test 验证后，用正式事务内核统一备份/部署/失败恢复。候选在停止前后重验；只发布 HUD 和 anchor，不改音频助手。普通 AHK 重启也遵守发布锁。正式停止路径持有验证创建身份的进程句柄，退出消息带接收者 PID 校验，避免旧 `--quit` 转发器误投到变化后的全局窗口。

RGB 启停已统一为绝对脚本路径、PID 创建 FILETIME、Hi75 父子身份及固定任务 action 校验；控制操作与硬件写入分别使用全局互斥体。退出请求按仓库隔离、限定目标身份和有效期；设置重载复用已验证的停止链路。离线验证覆盖外部/未知/PID 变化/孤立 helper/任务归属/并发与崩溃释放，不将此视作实际灯光验收。旧版常驻不识别新退出协议时可能走已验证的强制停止，推黑效果仍需设备实测。

Caffeine 图标缺失已复现为共享 AHK JSON 读取器未处理字段间 CR/LF：多行设置被拒绝，初始策略关闭所有功能。补齐 JSON 空白处理，保留重复字段、残缺文档与尾逗号拒绝；真实只读配置探针已从解析失败恢复为启用状态。任务栏视觉结果与 Shell 注册检查分别记录，不能仅凭注册成功宣称图标位于展开区域。

## Caffeine 与托盘（运行结果 / 视觉结果分列）

| 场景 | 运行结果（可自动验证） | 视觉结果（需真实桌面） |
| --- | --- | --- |
| 显示／隐藏 | 用真实 Coffee 状态文件驱动 AHK `Poll()`：有效状态显示、stop.flag/到期/PID 复用/残缺状态隐藏；图标操作由注入的托盘后端记录，单次显示不重复添加 | 未在可见任务栏观察咖啡杯出现与消失 |
| 主题切换 | `ImmersiveColorSet` 触发 `SetIcon`，路径按当前 `TaskbarIsLight()` 选择黑/白图标 | 未观察浅色/深色任务栏下图标对比度与位置 |
| Explorer 重启 | `TrayHost.OnTaskbarCreated` 以 `NIM_ADD` 重新登记现有图标；回归断言记录调用动作 | 未实际重启 Explorer，也未确认图标是否落在托盘展开区域 |
| 状态一致性 | AHK 与 PowerPolicy 均校验 PID + FILETIME、stop.flag 与到期时间；多边形状态使用同一 Coffee 目录配置 | 未验证合盖/睡眠与防休眠实际效果 |

上述运行结果来自隔离夹具与真实状态文件解析，不替代任务栏可见性、横幅和物理设备验收。托盘 Shell 注册成功不等于图标视觉可见。

## 后续工作

统一计划见[更新计划](../../docs/ROADMAP.md)，避免多份待办出现不同状态。

## 2026-12-22 自动化与上线验证记录

- **构建与测试**：`Toolbox.sln` Release 构建 **0 警告 0 错误**；`Toolbox.Core.Tests`（xUnit）**48/48 通过**；`ahk/tests/run-offline-tests.ps1` PowerShell AST/BOM（70 文件）及 6 套脚本测试全绿，`test_configuration.py` **16/16 通过**、`test_raycast_settings.py` **10/10 通过**。
- **生产部署与在线验证**：`Build-Toolbox.ps1 -DeployWinUi` 完成发布并重启常驻（`ImeHudWinUi` build stamp `661786cecf394c0fee9619c905376460354fb0f4d7b2376aeba8fbf12baca47a`），`PowerPolicyHost` 已同步至 `%ProgramFiles%\Lat3ncyToolbox\PowerPolicy\` 且无 `Toolbox.Core.dll` 残留；`CursorSizeHost --self-test`、`PowerPolicyHost --self-test`、`toolbox-cli status` 与 `rpc-ping` 均通过。
- **并发 RPC 与统一体检验证（2026-12-22 续）**：`Toolbox.Core.Tests`（xUnit）**50/50 通过**；`ahk/tests/run-offline-tests.ps1`（71 文件 AST/BOM、6 套 PS、177 项 validation 及各模块 Python 测试）全绿；`Deploy-Toolbox.ps1` 零 UAC 上线 `ImeHudWinUi` build stamp `11773ca5aa507e1f116dec253ae24c207b09e3fbcddb66c0d45007ca3268c421`；`toolbox-cli doctor` 实测 **8 ok, 0 warn, 0 fail**（`PowerPolicyHost` 已同步、`cert=valid`、`python-runtimes` 3.14 `ocr=ready, tts=ready, sherpa=installed`、RPC `hudPid=20724` 可达）。
- **白名单对齐、Sherpa 模型管理与 RPC 复用验证（2026-12-22）**：`doctor.py` / `support_bundle.py` 已收录 `openai`、`ollama`、`llm` 与 `sherpa`；新增 `manage-sherpa-models.py`（`--check` / SHA-256 / 防穿越安全解压）与 WinUI 状态卡片；`ocr-tiered` WinRT 阶段优先复用 RPC；`ToolboxDoctorService` 新增 `PowerPolicy` 更新器只读检查；`Toolbox.Core.Tests` **50/50**、全量离线套件全绿、`ImeHudWinUi` build stamp `49f6b601a5c2e713653023b72fa85c517d20d5d3a178d834807a97687abda0ab`。
- **RGB 原生 C# 引擎 Phase 1 验证（2026-12-22）**：`src/Toolbox.Core/Rgb/`（`RgbAmbientMath`、`Hi75HidDriver`、`OpenRgbClient`、`ScreenSampler`、`RgbAmbientService`）已接入 `toolbox-cli rgb`、`toolbox-bg rgb-ambient` 与 RPC `rgb-status`/`rgb-toggle`；`Toolbox.Core.Tests` **54/54 通过**（含 OpenRGB v4 回环 TCP 握手/切模式/Zone Resize/UpdateLeds 协议单测与 Hi75 520B 报文单测）；保留 `tools/rgb/*.py` 双轨灰度待真机验收后切换 `\RGB-Ambient`。
- **仍需真机硬件人工验收项**：合盖/睡眠唤醒恢复、蓝牙耳机物理断连与重连、RGB 灯带物理插拔重连、外接显示器物理热插拔（及多屏异构 DPI 视觉确认）、在线云端翻译/视觉解读/OCR 实网调用。
