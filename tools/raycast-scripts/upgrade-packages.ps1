#!/usr/bin/env pwsh

# @raycast.schemaVersion 1
# @raycast.title Upgrade System Packages
# @raycast.mode fullOutput
# @raycast.platform windows
# @raycast.packageName Lat3ncy Toolbox
# @raycast.description Upgrade Scoop and Winget packages with Scoop cleanup and cache purge
# @raycast.icon 📦
# @raycast.argument1 { "type": "dropdown", "placeholder": "Mode (default: all)", "optional": true, "data": [{"title": "All (Scoop 升级清理 + Winget)", "value": "all"}, {"title": "Terminal (在 Windows Terminal 中运行)", "value": "terminal"}, {"title": "Check (仅检查可升级清单)", "value": "check"}, {"title": "Scoop Only (升级并清理)", "value": "scoop"}, {"title": "Winget Only (静默升级)", "value": "winget"}, {"title": "Clean Scoop (仅清理旧版与缓存)", "value": "clean"}] }

param(
  [Parameter(Position = 0)]
  [string]$Mode = ''
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_lib\settings.ps1')
if(-not(Test-ToolboxRaycastCommandEnabled -Command 'upgrade-packages')){exit 0}
. (Join-Path $PSScriptRoot '_lib\notify.ps1')
. (Join-Path $PSScriptRoot '_lib\package-upgrade.ps1')

[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$upgradeLogDir = Join-Path $env:LOCALAPPDATA 'lat3ncy-toolbox'
$upgradeLogFile = Join-Path $upgradeLogDir 'package-upgrade.log'

try {
  if (Test-Path -LiteralPath $upgradeLogFile -PathType Leaf) {
    $logInfo = Get-Item -LiteralPath $upgradeLogFile -ErrorAction Stop
    if ($logInfo.Length -gt 2MB) {
      $backupLog = $upgradeLogFile + '.1'
      if (Test-Path -LiteralPath $backupLog -PathType Leaf) {
        Remove-Item -LiteralPath $backupLog -Force -ErrorAction SilentlyContinue
      }
      Move-Item -LiteralPath $upgradeLogFile -Destination $backupLog -Force -ErrorAction SilentlyContinue
    }
  }
} catch {}

function Write-UpgradeLog {
  param([string]$Message)
  try {
    if (-not (Test-Path -LiteralPath $upgradeLogDir)) {
      New-Item -ItemType Directory -Path $upgradeLogDir -Force | Out-Null
    }
    $line = '[{0}] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
    Add-Content -LiteralPath $upgradeLogFile -Value $line -Encoding UTF8
  } catch {}
}

function Write-ProgressStatus {
  param([AllowEmptyString()][string]$Message)
  $singleLine = ($Message -replace '[\r\n]+', ' ').TrimEnd()
  if ($singleLine.Length -gt 0) {
    Write-UpgradeLog $singleLine.Trim()
  }
  [Console]::Out.WriteLine($singleLine)
  [Console]::Out.Flush()
}

trap {
  $cmdName = if ($MyInvocation.MyCommand.Name) { $MyInvocation.MyCommand.Name } else { 'upgrade-packages.ps1' }
  $errMsg = ($_.Exception.Message -replace '[\r\n]+', ' ').Trim()
  Write-ProgressStatus ("× 升级失败：" + $errMsg)
  Show-ToolboxFailureToast -Title "× $cmdName 执行失败" -Message $_.Exception.Message | Out-Null
  exit 1
}

$statusWriter = {
  param([AllowEmptyString()][string]$Line)
  Write-ProgressStatus $Line
}
$logWriter = {
  param([string]$Line)
  Write-UpgradeLog $Line
}

$result = Invoke-ToolboxPackageUpgrade -Mode $Mode -StatusWriter $statusWriter -LogWriter $logWriter -LogFilePath $upgradeLogFile

if ($result.Success) {
  Show-ToolboxSuccessToast -Title '✓ 系统软件升级完成' -Message $result.Summary | Out-Null
  exit 0
} else {
  Show-ToolboxFailureToast -Title '× upgrade-packages.ps1 执行失败' -Message $result.Summary | Out-Null
  exit 1
}
