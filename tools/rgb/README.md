# RGB Ambient

桌面实时取色 -> 技嘉 B550M DS3H 风扇（OpenRGB TCP `127.0.0.1:6742`） + Hi75 键盘（纯 Win32 HID `Col06` Feature Report）。

已全面迁入零外部依赖的 **原生 C# `.NET 10`** 实现（`src/Toolbox.Core/Rgb/`），旧 Python 实现（`ambient.py`、`hi75.py`、`lib/`、`lib_hid/`）已退役。OpenRGB 由官方 Windows 系统服务常驻，`toolbox-bg.exe` 不启动也不停止 OpenRGB 服务。

## 架构

```
ScreenSampler (bitblt 零分配 / 可选 WinRT wgc)
  中心320x180 step=8 --丢弃黑场--> 亮像素饱和度加权均值 --> EMA
  --> OpenRGB Direct (TCP 6742) + Hi75 Direct 0x08 (520B HID Feature Report)
  静止 6Hz / 活动 12Hz；切场黑帧保持上一色
当前默认: backend="bitblt" fps 12/6 threshold=6 ema_alpha=0.18 lerp_alpha=0.50 sat_boost=1.25 min_brightness=22
```

开机后：

```
PawnIO（winget）
  -> 系统服务 OpenRGB（LocalSystem, delayed-auto, 无窗口）
       C:\Program Files\OpenRGB\OpenRGB.exe
       配置：C:\Program Files\OpenRGB\service_config\
       监听 127.0.0.1:6742
登录 +15s
  -> 任务 RGB-Ambient（当前用户、普通权限、无窗口 GUI 子系统）
       out\toolbox-bg.exe rgb-ambient
```

## 文件

* `config.toml` — 捕获后端（`bitblt` / `wgc` / `auto`）、阈值、FPS、EMA、亮度、OpenRGB/Hi75 参数
* `install.ps1` — winget 安装 PawnIO + 官方 OpenRGB 系统服务（`INSTALLLEVEL=2`）
* `Start-OpenRGB.ps1` / `Stop-OpenRGB.ps1` — 启动 / 停止 OpenRGB 系统服务（日常不要调用 Stop）
* `RgbRuntime.ps1` — 进程与计划任务归属校验、跨进程互斥体与退出旗标工具
* `Check-RgbRuntime.ps1` / `rgb_runtime.py` / `test_runtime.py` — 跨语言互斥体与退出旗标契约及离线测试
* `Start-Ambient.ps1` — 无窗口拉起 `out\toolbox-bg.exe rgb-ambient` 后立刻返回；已在跑则复用
* `Stop-Ambient.ps1` — 先写本仓库的 `rgb-quit-<scope>.flag` 让原生服务推 Direct 全黑再退出；失败才强杀 verified 进程
* `Install-Ambient.ps1` — 注册/更新/卸载登录任务 `\RGB-Ambient`（直接执行 `out\toolbox-bg.exe rgb-ambient`，+15s 等 DWM）
* `../raycast-scripts/toggle-rgb.ps1` — Raycast `Toggle RGB Lights` 单切换。只动 `%LOCALAPPDATA%\lat3ncy-toolbox\rgb-disabled.flag`

也可以通过统一安装脚本注册原生 RGB 任务：

```powershell
.\scripts\Install-Toolbox.ps1 -InstallNativeRgbAmbient
```

## 捕获后端（`capture.backend`）

* `bitblt`（默认）：Win32 GDI `BitBlt` 零分配采样，无黄框、CPU/内存极低，适合日常 SDR 桌面。
* `wgc`：WinRT `Windows.Graphics.Capture` 自由线程帧池后端，适合 HDR / 独占全屏下 `BitBlt` 出现黑帧的场景。
* `auto`：优先 `bitblt`，初始化失败时回退 `wgc`。

## 进程归属与并发

启动、停止、安装、设置重载和 Raycast 切换共用跨会话控制互斥体 `Global\Lat3ncyRgbControl-v1`；硬件写入者另持全局互斥体 `Global\Lat3ncyRgbHardwareWriter-v1`，覆盖退出时推黑及一次性设备命令。

退出请求使用 `rgb-quit-<scope>.flag`（仓库绝对路径 SHA-256 前 24 位），包含请求 ID、有效期和每个目标的 PID/创建时间；新进程、过期请求和其他仓库不会响应。`rgb-disabled.flag` 保存当前用户的全黑偏好。

`scripts\Build-Toolbox.ps1` 在 `[3/4]` 发布前会自动检测并优雅暂停本仓库运行中的原生 `RGB-Ambient`（避免锁住 `out\Toolbox.Core.dll` 导致 `MSB3027`），并在发布完成后自动恢复。

离线测试：

```powershell
python -S -m unittest discover -s tools/rgb -p 'test_*.py' -v
python -S -m unittest discover -s tools/validation -p test_rgb_ownership.py -v
```

## 日常命令

```powershell
# 查看状态、检测硬件、合成帧基准测试
.\out\toolbox-cli.exe rgb status
.\out\toolbox-cli.exe rgb devices
.\out\toolbox-cli.exe rgb bench --frames 20

# 实时抓屏 dry-run（可选 --backend bitblt|wgc|auto）
.\out\toolbox-cli.exe rgb dry-run --seconds 3 --backend bitblt
.\out\toolbox-cli.exe rgb dry-run --seconds 3 --backend wgc

# 启停常驻
powershell -NoProfile -ExecutionPolicy Bypass -File tools/rgb/Start-Ambient.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tools/rgb/Stop-Ambient.ps1

# Raycast 开关灯（只写/删 rgb-disabled.flag，常驻保持运行）
powershell -NoProfile -ExecutionPolicy Bypass -File tools/raycast-scripts/toggle-rgb.ps1

# Ambient 未运行时一次性推黑
.\out\toolbox-cli.exe rgb lights-off
```

## 排错

* `HidD_SetFeature 0x01` → 确认使用 `Col06`（`UsagePage 0xFF00`、`520B`），关闭官方驱动并避免 OpenRGB 占用 Hi75。
* `OpenRGB unreachable` → 确认 `Get-Service OpenRGB` 为 Running，不要打开 OpenRGB GUI 抢设备。
* `BitBlt capture failed` / `WGC initial frame timed out` → 当前无可用交互桌面（Session 0 / 锁屏），压测请用 `toolbox-cli rgb bench`。
* 关机推黑：隐藏窗口监听 `WM_QUERYENDSESSION` / `WM_ENDSESSION` 尽力推黑；硬断电需 BIOS 开启 `ErP Ready` 并关闭 S5 灯效。
