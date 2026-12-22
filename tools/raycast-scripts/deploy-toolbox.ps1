#!/usr/bin/env pwsh

# @raycast.schemaVersion 1
# @raycast.title Deploy Toolbox
# @raycast.mode fullOutput
# @raycast.platform windows
# @raycast.packageName Lat3ncy Toolbox
# @raycast.description Build, test, and deploy Toolbox + WinUI (auto-syncs PowerPolicyHost only if changed)
# @raycast.icon 🚀

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_lib\settings.ps1')
if(-not(Test-ToolboxRaycastCommandEnabled -Command 'deploy-toolbox')){exit 0}
. (Join-Path $PSScriptRoot '_lib\notify.ps1')

[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$deployLogDir = Join-Path $env:LOCALAPPDATA 'lat3ncy-toolbox'
$deployLogFile = Join-Path $deployLogDir 'deploy.log'

function Write-DeployLog {
  param([string]$Message)
  try {
    if (-not (Test-Path -LiteralPath $deployLogDir)) {
      New-Item -ItemType Directory -Path $deployLogDir -Force | Out-Null
    }
    $line = '[{0}] {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message
    Add-Content -LiteralPath $deployLogFile -Value $line -Encoding UTF8
  } catch {}
}

function Write-ProgressStatus {
  param([string]$Message)
  $singleLine = ($Message -replace '[\r\n]+', ' ').Trim()
  if ($singleLine) {
    Write-DeployLog $singleLine
    [Console]::Out.WriteLine($singleLine)
    [Console]::Out.Flush()
  }
}

trap {
  $cmdName = if ($MyInvocation.MyCommand.Name) { $MyInvocation.MyCommand.Name } else { "Raycast 脚本" }
  $errMsg = ($_.Exception.Message -replace '[\r\n]+', ' ').Trim()
  Write-ProgressStatus ("× 上线失败：" + $errMsg)
  Show-ToolboxFailureToast -Title "× $cmdName 执行失败" -Message $_.Exception.Message | Out-Null
  exit 1
}

$repositoryRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent

# Fast preflight: detect an elevated ImeHudWinUi before spending 40s building
$elevatedHud = @(Get-Process -Name 'ImeHudWinUi' -ErrorAction SilentlyContinue | Where-Object { -not $_.Path })
if ($elevatedHud.Count -gt 0) {
  $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
  if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $msg = '× 当前 HUD 以管理员权限运行，请先结束管理员 HUD/AHK 后重试'
    Write-ProgressStatus $msg
    Show-ToolboxFailureToast -Title '× deploy-toolbox.ps1 预检失败' -Message '检测到正在运行的 ImeHudWinUi 权限高于当前 Raycast；请先结束旧的管理员 HUD/AHK，再重新执行 Deploy Toolbox。' | Out-Null
    exit 1
  }
}

. (Join-Path $repositoryRoot 'tools\startup\ToolboxProcess.ps1')
$hostExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$buildScript = Join-Path $repositoryRoot 'scripts\Build-Toolbox.ps1'

$info = [Diagnostics.ProcessStartInfo]::new()
$info.FileName = $hostExe
$info.Arguments = (@('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $buildScript, '-DeployWinUi') | ForEach-Object { ConvertTo-ToolboxCommandLineArgument $_ }) -join ' '
$info.WorkingDirectory = $repositoryRoot
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardOutput = $true
$info.RedirectStandardError = $true
$info.StandardOutputEncoding = [System.Text.Encoding]::UTF8
$info.StandardErrorEncoding = [System.Text.Encoding]::UTF8
$info.EnvironmentVariables['PSMODULEPATH'] = (
  (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\Modules') + ';' +
  (Join-Path $env:ProgramFiles 'WindowsPowerShell\Modules')
)

$lastStage = '启动'
$lastLine = ''
$deadline = [DateTime]::UtcNow.AddSeconds(600)

Write-ProgressStatus '正在启动构建与上线…'
$process = [Diagnostics.Process]::Start($info)
if (-not $process) { throw '无法启动 Build-Toolbox.ps1' }
$stderrTask = $process.StandardError.ReadToEndAsync()

try {
  while ($null -ne ($line = $process.StandardOutput.ReadLine())) {
    if ([DateTime]::UtcNow -gt $deadline) {
      try { $process.Kill() } catch {}
      throw '构建与上线超时（600s）'
    }
    $trimmed = $line.Trim()
    if ($trimmed) { $lastLine = $trimmed }

    if ($trimmed.StartsWith('[1/4]', [StringComparison]::Ordinal)) {
      $lastStage = '构建溶液'
      Write-ProgressStatus '[1/6] 正在构建 Toolbox.sln…'
    } elseif ($trimmed.StartsWith('[2/4]', [StringComparison]::Ordinal)) {
      $lastStage = '单元测试'
      Write-ProgressStatus '[2/6] 正在运行 xUnit 单元测试…'
    } elseif ($trimmed.StartsWith('[3/4]', [StringComparison]::Ordinal)) {
      $lastStage = '发布工具'
      Write-ProgressStatus '[3/6] 正在发布 .NET 10 原生工具…'
    } elseif ($trimmed.StartsWith('[3b/4]', [StringComparison]::Ordinal)) {
      $lastStage = '构建 WinUI'
      Write-ProgressStatus '[4/6] 正在构建 WinUI IME HUD…'
    } elseif ($trimmed.StartsWith('[3c/4]', [StringComparison]::Ordinal)) {
      $lastStage = '部署常驻'
      Write-ProgressStatus '[5/6] 正在部署 HUD 并重启常驻服务…'
    } elseif ($trimmed.StartsWith('[3d/4]', [StringComparison]::Ordinal)) {
      $lastStage = '同步电源组件'
      Write-ProgressStatus '[5/6] 电源组件有变更，正在同步 %ProgramFiles%…'
    } elseif ($trimmed.StartsWith('[4/4]', [StringComparison]::Ordinal)) {
      $lastStage = '自检'
      Write-ProgressStatus '[6/6] 正在归一化权限并运行自检…'
    }
  }

  $remainingMs = [Math]::Max(1000, [int]($deadline - [DateTime]::UtcNow).TotalMilliseconds)
  if (-not $process.WaitForExit($remainingMs)) {
    try { $process.Kill() } catch {}
    throw '构建与上线超时（600s）'
  }
  $stderr = $stderrTask.GetAwaiter().GetResult()
  if ($process.ExitCode -ne 0) {
    $summary = if ($stderr -and $stderr.Trim()) {
      (($stderr.Trim() -split '\r?\n') | Where-Object { $_.Trim() } | Select-Object -First 1).Trim()
    } elseif ($lastLine) {
      $lastLine
    } else {
      "exit $($process.ExitCode)"
    }
    Write-ProgressStatus ("× 上线失败（$lastStage）：$summary")
    Show-ToolboxFailureToast -Title '× deploy-toolbox.ps1 执行失败' -Message "$lastStage：$summary" | Out-Null
    exit 1
  }
} finally {
  $process.Dispose()
}

Write-ProgressStatus '✓ 工具箱已构建并上线'
Show-ToolboxSuccessToast -Title '✓ 工具箱已构建并上线' -Message '组件已完成部署。' | Out-Null
