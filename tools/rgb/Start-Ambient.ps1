#Requires -Version 5.1
# 无窗口启动原生 C# toolbox-bg.exe rgb-ambient。
# 不要再拉起 powershell.exe -Wait：CUI waiter 会被 Win11 默认终端显示。
# -Wait 仅兼容旧计划任务，行为与默认相同（拉起后立刻返回）。
# 登录常驻请让任务直接执行 out\toolbox-bg.exe rgb-ambient（见 Install-Ambient.ps1）。
# 本文件必须保存为 UTF-8 with BOM，否则 Windows PowerShell 5.1 会按系统 ANSI 误读中文。

param(
    [switch]$Wait
)

$ErrorActionPreference = "Stop"

# 控制台按 UTF-8 输出，避免 gsudo / powershell 5.1 把中文打成乱码
try {
    $utf8 = [System.Text.UTF8Encoding]::new($false)
    [Console]::InputEncoding = $utf8
    [Console]::OutputEncoding = $utf8
    $OutputEncoding = $utf8
} catch {
}

$root = $PSScriptRoot
. (Join-Path $PSScriptRoot 'RgbRuntime.ps1')
. (Join-Path $PSScriptRoot '..\ToolboxControls.ps1')
if(-not(Test-ToolboxModuleEnabled -Module rgb -RepoRoot (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent))){return}

function Start-HiddenProcess {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string]$ArgumentList = "",
        [string]$WorkingDirectory = "",
        [switch]$PassThru
    )
    # Start-Process -WindowStyle Hidden 仍会先分配控制台再藏起来，首帧会闪黑框。
    # UseShellExecute=false + CreateNoWindow 根本不建控制台。
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.Arguments = $ArgumentList
    if ($WorkingDirectory) {
        $psi.WorkingDirectory = $WorkingDirectory
    }
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden
    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    if (-not $proc.Start()) {
        throw "failed to start $FilePath"
    }
    if ($PassThru) {
        return $proc
    }
}

function Write-AmbientHost {
    param([string]$Message, [string]$Color = "Cyan")
    Write-Host "[ambient] $Message" -ForegroundColor $Color
}

$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$nativeBg = Join-Path $repoRoot 'out\toolbox-bg.exe'

$lease=Enter-RgbOperation
try {
$snapshot=Get-RgbProcessSnapshot -RgbRoot $root
Assert-RgbSnapshot $snapshot Start
$null=Get-RgbOwnedTask -RgbRoot $root
$existing = @($snapshot.Processes | Where-Object {$_.Role -eq 'ambient'})
if ($existing.Count -gt 0) {
    $pids = ($existing | ForEach-Object { $_.ProcessId }) -join ", "
    Write-AmbientHost "already running PID $pids (reuse, not restarting)" "Green"
    exit 0
}

if (-not (Test-Path -LiteralPath $nativeBg -PathType Leaf)) {
    Write-AmbientHost "missing $nativeBg (run scripts\Build-Toolbox.ps1)" "Red"
    exit 1
}

try {
    $proc = Start-HiddenProcess -FilePath $nativeBg `
        -ArgumentList 'rgb-ambient' `
        -WorkingDirectory $repoRoot `
        -PassThru
} catch {
    Write-AmbientHost "start failed: $($_.Exception.Message)" "Red"
    exit 1
}
if (-not $proc) {
    Write-AmbientHost "start returned no process" "Red"
    exit 1
}
if (-not $Wait -and $Host.Name -eq "ConsoleHost") {
    Write-AmbientHost "started native PID $($proc.Id) $nativeBg rgb-ambient" "Green"
}
exit 0
} finally {Exit-RgbOperation $lease}
