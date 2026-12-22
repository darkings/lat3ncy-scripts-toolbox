#Requires -Version 5.1
# 注册登录常驻任务 RGB-Ambient（当前用户、普通权限、无窗口）。
# 任务直接执行原生 C# out\toolbox-bg.exe rgb-ambient，不再依赖 Python 或 powershell waiter。
# 创建任务在本机需要提权；任务本身不 Highest，ambient 只连 6742 + 用户态 HID。
# -Unregister 删除任务并停止进程。
# 本文件必须保存为 UTF-8 with BOM，否则 Windows PowerShell 5.1 会按系统 ANSI 误读中文。

param(
    [switch]$Unregister
)

$ErrorActionPreference = "Stop"

try {
    $utf8 = [System.Text.UTF8Encoding]::new($false)
    [Console]::InputEncoding = $utf8
    [Console]::OutputEncoding = $utf8
    $OutputEncoding = $utf8
} catch {
}

$root = $PSScriptRoot
$repoRoot = Split-Path (Split-Path $root -Parent) -Parent
. (Join-Path $root 'RgbRuntime.ps1')
. (Join-Path $root '..\ToolboxControls.ps1')
$taskName = "RGB-Ambient"
$nativeBg = Join-Path $repoRoot 'out\toolbox-bg.exe'
$startScript = Join-Path $root "Start-Ambient.ps1"
$stopScript = Join-Path $root "Stop-Ambient.ps1"
$powershell = Join-Path $env:SystemRoot "System32\WindowsPowerShell\v1.0\powershell.exe"

function Write-AmbientHost {
    param([string]$Message, [string]$Color = "Cyan")
    Write-Host "[ambient] $Message" -ForegroundColor $Color
}

function Test-AmbientAdmin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    return ([Security.Principal.WindowsPrincipal]$id).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-AmbientElevator {
    if (Get-Command gsudo -ErrorAction SilentlyContinue) { return "gsudo" }
    if (Get-Command sudo -ErrorAction SilentlyContinue) { return "sudo" }
    return $null
}

function Invoke-AmbientElevatedSelf {
    $self = $PSCommandPath
    if (-not $self) {
        $self = $MyInvocation.MyCommand.Path
    }
    $elev = Get-AmbientElevator
    if (-not $elev) {
        Write-AmbientHost "need admin to register scheduled task; no sudo/gsudo found" "Red"
        exit 1
    }
    Write-AmbientHost "need admin to register scheduled task, elevating via $elev..." "Yellow"
    $argList = @(
        "-NoProfile",
        "-ExecutionPolicy", "Bypass",
        "-File", $self
    )
    if ($Unregister) {
        $argList += "-Unregister"
    }
    if ($elev -eq "gsudo") {
        & gsudo --inline $powershell @argList
        exit $LASTEXITCODE
    }
    & sudo --inline $powershell @argList
    exit $LASTEXITCODE
}

if (-not (Test-AmbientAdmin)) {
    Invoke-AmbientElevatedSelf
}

$lease=Enter-RgbOperation
try {
Assert-RgbSnapshot (Get-RgbProcessSnapshot $root) $(if($Unregister){'Stop'}else{'Install'})
$null=Get-RgbOwnedTask $root

if ($Unregister) {
    Write-AmbientHost "removing task $taskName"
    if (Test-Path -LiteralPath $stopScript -PathType Leaf) {
        & $stopScript
        if ($LASTEXITCODE -ne 0) {throw 'rgb-stop-failed'}
    }
    $existing = Get-RgbOwnedTask $root
    if ($existing) {
        Unregister-ScheduledTask -TaskName $taskName -TaskPath '\' -Confirm:$false
        Write-AmbientHost "task removed" "Green"
    } else {
        Write-AmbientHost "task not found" "Yellow"
    }
    exit 0
}

if (-not (Test-Path -LiteralPath $nativeBg -PathType Leaf)) {
    Write-AmbientHost "missing $nativeBg (run scripts\Build-Toolbox.ps1)" "Red"
    exit 1
}
if (-not (Test-Path -LiteralPath $startScript -PathType Leaf)) {
    Write-AmbientHost "missing $startScript" "Red"
    exit 1
}

# 登录后延迟 15s：等 DWM。OpenRGB SDK 由系统服务提供，不依赖登录任务。
# 直接执行原生 GUI 子系统 toolbox-bg.exe，不会被 Windows Terminal 接走。
$trigger = New-ScheduledTaskTrigger -AtLogOn
$trigger.Delay = "PT15S"

$action = New-ScheduledTaskAction -Execute $nativeBg -Argument 'rgb-ambient' -WorkingDirectory $repoRoot
# 任务以当前用户交互会话跑，不要 Highest；使用 WindowsIdentity 兼容 SSH Session 0。
$userId = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$principal = New-ScheduledTaskPrincipal -UserId $userId -LogonType Interactive -RunLevel Limited

# ExecutionTimeLimit=0 表示不限时；默认 72h 会把常驻进程杀掉
$settings = New-ScheduledTaskSettingsSet `
    -Hidden `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -StartWhenAvailable `
    -MultipleInstances IgnoreNew `
    -ExecutionTimeLimit ([TimeSpan]::Zero)

$description = "RGB Ambient - native C# desktop color to fans and keyboard (toolbox-bg.exe, no console)"

$existing = Get-RgbOwnedTask $root
if ($existing) {
    Write-AmbientHost "update task $taskName -> $nativeBg rgb-ambient"
    Set-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $action -Trigger $trigger -Settings $settings -Principal $principal | Out-Null
} else {
    Write-AmbientHost "create task $taskName -> $nativeBg rgb-ambient"
    Register-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Description $description | Out-Null
}

$task = Get-RgbOwnedTask $root
if (-not $task) {
    Write-AmbientHost "task create failed" "Red"
    exit 1
}
Write-AmbientHost "task ready ($($task.State))" "Green"

Write-AmbientHost "starting now"
try {
    if(Test-ToolboxModuleEnabled -Module rgb -RepoRoot $repoRoot){
        $null=Get-RgbOwnedTask $root
        Start-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction Stop
    } else {Write-AmbientHost 'RGB is disabled; task installed without starting devices.' 'Yellow'}
} catch {
    Write-AmbientHost "schtasks /run failed: $($_.Exception.Message)" "Yellow"
}

Start-Sleep -Seconds 2
$info = Get-ScheduledTaskInfo -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
if ($info) {
    Write-AmbientHost "last result=$($info.LastTaskResult) last run=$($info.LastRunTime)"
}

$snapshot=Get-RgbProcessSnapshot $root
$running=@($snapshot.Processes | Where-Object {$_.Role -eq 'ambient'})
if ($running.Count -gt 0) {
    $pids = ($running | ForEach-Object { $_.ProcessId }) -join ", "
    Write-AmbientHost "native ambient running PID $pids" "Green"
} else {
    Write-AmbientHost "native ambient not seen yet; check toolbox-cli rgb status" "Yellow"
}

Write-Host ""
Write-Host "--------------------------------------------------------------" -ForegroundColor Cyan
Write-Host " RGB Ambient installed (native C# toolbox-bg.exe, at logon +15s)" -ForegroundColor Cyan
Write-Host " Task : $taskName -> $nativeBg rgb-ambient" -ForegroundColor Cyan
Write-Host " Start: powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\rgb\Start-Ambient.ps1" -ForegroundColor Cyan
Write-Host " Stop : powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\rgb\Stop-Ambient.ps1" -ForegroundColor Cyan
Write-Host " Stat : .\out\toolbox-cli.exe rgb status" -ForegroundColor Cyan
Write-Host " Remove: powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\rgb\Install-Ambient.ps1 -Unregister" -ForegroundColor Cyan
Write-Host "--------------------------------------------------------------" -ForegroundColor Cyan
} finally {Exit-RgbOperation $lease}
