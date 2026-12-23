param(
  [switch]$NoPause
)

$ErrorActionPreference = 'Continue'
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

. (Join-Path $PSScriptRoot 'package-upgrade.ps1')

$esc = [char]27
$cCyan = "$esc[36m"
$cGreen = "$esc[32m"
$cYellow = "$esc[33m"
$cRed = "$esc[31m"
$cDim = "$esc[90m"
$cReset = "$esc[0m"

function Write-TermHeader {
  param([string]$Title)
  Write-Host ''
  Write-Host "$cCyan$(Format-SectionHeader -Title $Title)$cReset"
}

$mutexName = 'Local\Lat3ncyToolbox-PackageUpgrade'
$mutex = $null
$hasHandle = $false
$exitCode = 0

try {
  $mutex = [System.Threading.Mutex]::new($false, $mutexName)
  try {
    $hasHandle = $mutex.WaitOne(0)
  } catch [System.Threading.AbandonedMutexException] {
    $hasHandle = $true
  }
  if (-not $hasHandle) {
    Write-Host "$cRed[✗] 已有另一个软件升级任务正在运行，请稍后再试。$cReset"
    $exitCode = 1
    return
  }

  $startUtc = [DateTime]::UtcNow
  $repoRoot = Split-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) -Parent
  $isElevated = Test-IsElevatedProcess
  $scoop = Resolve-ScoopInvocation
  $winget = Resolve-WingetPath

  Write-Host "$cCyan$(Format-SectionHeader -Title '系统软件升级 · 模式: terminal')$cReset"
  if ($scoop) {
    if ($isElevated) {
      Write-Host "$cYellow  [!] 当前为管理员权限，已跳过 Scoop 操作以免破坏目录权限$cReset"
    } else {
      $heldApps = @(Get-HeldScoopApps)
      if ($heldApps.Count -gt 0) {
        Write-Host "$cDim  [i] 已锁定 (scoop hold): $($heldApps -join ', ')$cReset"
      }
    }
  }

  $scoopStatus = 'skipped'
  $cleanupStatus = 'skipped'
  $wingetStatus = 'skipped'
  $wingetHint = ''

  # [1/3] Scoop sync & upgrade (+ safe Toolbox AutoHotkey auto-retry)
  Write-TermHeader '[1/3] Scoop 同步与升级'
  if (-not $scoop) {
    Write-Host "$cDim  [-] 未检测到 Scoop，已跳过$cReset"
  } elseif ($isElevated) {
    $scoopStatus = 'skipped-elevated'
    Write-Host "$cYellow  [-] 管理员权限下已跳过$cReset"
  } else {
    $syncArgs = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('update')
    & $scoop.FilePath @syncArgs
    $syncExit = $LASTEXITCODE
    if ($syncExit -ne 0) {
      $scoopStatus = 'failed'
      Write-Host "$cRed  [✗] Scoop 仓库同步失败 (exit $syncExit)$cReset"
    } else {
      $upgArgs = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('update', '*')
      & $scoop.FilePath @upgArgs
      $upgExit = $LASTEXITCODE
      if ($upgExit -ne 0) {
        $scoopStatus = 'failed'
        Write-Host "$cRed  [✗] Scoop 升级失败 (exit $upgExit)，继续后续步骤$cReset"
      } else {
        $scoopStatus = 'updated'
      }

      # Check if unheld autohotkey is still outdated (commonly skipped because Toolbox main.ahk is running)
      $heldNow = @(Get-HeldScoopApps)
      if ('autohotkey' -notin $heldNow) {
        $statusArgs = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('status')
        $statusText = (& $scoop.FilePath @statusArgs 2>&1) -join "`n"
        if ($statusText -match '(?m)^\s*autohotkey\s+') {
          Write-Host ''
          Write-Host "$cCyan  · 检测到 autohotkey 仍待更新，检查工具箱 AHK 进程…$cReset"
          $stopRes = Invoke-ToolboxOwnedAhkStopAndCheck -RepoRoot $repoRoot
          if (-not $stopRes.CanUpdate) {
            Write-Host "$cYellow  [!] 无法自动更新 autohotkey: $($stopRes.Reason)$cReset"
          } else {
            try {
              $ahkArgs = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('update', 'autohotkey')
              & $scoop.FilePath @ahkArgs
              $ahkExit = $LASTEXITCODE
              if ($ahkExit -eq 0) {
                Write-Host "$cGreen  [✓] autohotkey 已更新$cReset"
              } else {
                $scoopStatus = 'failed'
                Write-Host "$cRed  [✗] autohotkey 更新失败 (exit $ahkExit)$cReset"
              }
            } finally {
              if ($stopRes.Stopped) {
                $startRes = Start-ToolboxOwnedAhk -RepoRoot $repoRoot
                if ($startRes.Started) {
                  Write-Host "$cGreen  [✓] 已自动重启工具箱 AutoHotkey ($($startRes.Message))$cReset"
                } else {
                  Write-Host "$cYellow  [!] 自动重启工具箱 AutoHotkey 失败: $($startRes.Message)$cReset"
                }
              }
            }
          }
        }
      }
    }
  }

  # [2/3] Scoop cleanup
  Write-TermHeader '[2/3] Scoop 清理'
  if (-not $scoop) {
    Write-Host "$cDim  [-] 未检测到 Scoop，已跳过$cReset"
  } elseif ($isElevated) {
    $cleanupStatus = 'skipped-elevated'
    Write-Host "$cYellow  [-] 管理员权限下已跳过$cReset"
  } else {
    $cleanArgs = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('cleanup', '*')
    & $scoop.FilePath @cleanArgs
    $cleanExit = $LASTEXITCODE

    $cacheArgs = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('cache', 'rm', '*')
    & $scoop.FilePath @cacheArgs
    $cacheExit = $LASTEXITCODE

    if ($cleanExit -ne 0 -or $cacheExit -ne 0) {
      $cleanupStatus = 'warning'
      Write-Host "$cYellow  [!] 部分旧版本清理或缓存清理存在警告 (cleanup=$cleanExit, cache=$cacheExit)$cReset"
    } else {
      $cleanupStatus = 'cleaned'
      Write-Host "$cGreen  [✓] Scoop 旧版本与缓存清理完成$cReset"
    }
  }

  # [3/3] Winget upgrade (direct TTY for native animated progress bars & full error output)
  Write-TermHeader '[3/3] Winget 升级'
  if (-not $winget) {
    Write-Host "$cDim  [-] 未检测到 Winget，已跳过$cReset"
  } else {
    Write-Host "$cDim  [i] 当前 Winget 锁定项:$cReset"
    & $winget pin list --disable-interactivity
    Write-Host ''
    & $winget upgrade --all --silent --accept-source-agreements --accept-package-agreements --disable-interactivity
    $wgExit = $LASTEXITCODE
    $wgClass = Get-WingetExitClassification -ExitCode ([int]$wgExit)
    $wingetHint = Get-UpgradeErrorHint -Code "$wgExit"
    switch ($wgClass) {
      'ok'              { $wingetStatus = 'updated' }
      'up_to_date'      { $wingetStatus = 'up-to-date' }
      'partial_failure' { $wingetStatus = 'partial-failed' }
      default           { $wingetStatus = 'failed' }
    }
    if ($wingetStatus -in @('partial-failed', 'failed')) {
      $hintSuffix = if ($wingetHint) { " — $wingetHint" } else { '' }
      Write-Host "$cRed  [✗] Winget 退出码: $wgExit$hintSuffix$cReset"
    }
  }

  # Summary
  $elapsed = ([DateTime]::UtcNow - $startUtc).TotalSeconds
  $success = ($scoopStatus -ne 'failed') -and ($wingetStatus -notin @('failed', 'partial-failed'))
  $exitCode = if ($success) { 0 } else { 1 }

  Write-TermHeader ("升级汇总 (" + (Format-DurationText $elapsed) + ")")
  Write-Host ("  " + (Format-DisplayPadRight 'Scoop' 8) + ": $scoopStatus")
  Write-Host ("  " + (Format-DisplayPadRight '清理' 8) + ": $cleanupStatus")
  Write-Host ("  " + (Format-DisplayPadRight 'Winget' 8) + ": $wingetStatus" + $(if ($wingetHint) { " ($wingetHint)" } else { '' }))
  Write-Host ($cCyan + ('─' * 54) + $cReset)
} finally {
  if ($hasHandle -and $mutex) {
    try { $mutex.ReleaseMutex() } catch {}
  }
  if ($mutex) {
    $mutex.Dispose()
  }
  if (-not $NoPause) {
    Write-Host ''
    try { $null = Read-Host '按回车键关闭窗口…' } catch {}
  }
}

exit $exitCode
