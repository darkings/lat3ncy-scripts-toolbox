# Lat3ncy Toolbox - Scoop & Winget package upgrade helpers
# Compatible with Windows PowerShell 5.1 and PowerShell 7+ (pwsh).

function Resolve-PackageUpgradeMode {
  param(
    [string]$Mode = ''
  )
  $normalized = if ($null -eq $Mode) { '' } else { $Mode.Trim().ToLowerInvariant() }
  if (-not $normalized) {
    return 'all'
  }
  $allowed = @('all', 'check', 'scoop', 'winget', 'clean', 'terminal')
  if ($normalized -cnotin $allowed) {
    throw "无效的升级模式：'$Mode'（可选：all / check / scoop / winget / clean / terminal）"
  }
  return $normalized
}

function Strip-AnsiAndCollapseCr {
  param(
    [string]$Line = ''
  )
  if ($null -eq $Line -or $Line.Length -eq 0) {
    return ''
  }
  # Strip ANSI CSI and OSC escape sequences (use \x1b for PowerShell 5.1 compatibility)
  $clean = $Line -replace '\x1b\[[0-9;?]*[ -/]*[@-~]', ''
  $clean = $clean -replace '\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)', ''

  $segments = $clean -split '\r'
  for ($i = $segments.Length - 1; $i -ge 0; $i--) {
    $candidate = $segments[$i].Trim()
    if ($candidate.Length -gt 0) {
      return $candidate
    }
  }
  return ''
}

function ConvertTo-SizeBytes {
  param(
    [double]$Value,
    [string]$Unit
  )
  switch ($Unit.ToUpperInvariant()) {
    'B'  { return $Value }
    'KB' { return $Value * 1024.0 }
    'MB' { return $Value * 1048576.0 }
    'GB' { return $Value * 1073741824.0 }
    'TB' { return $Value * 1099511627776.0 }
    default { return $Value }
  }
}

function Parse-UpgradeProgressLine {
  param(
    [string]$Line = ''
  )
  $picked = Strip-AnsiAndCollapseCr -Line $Line
  if ($picked.Length -eq 0) {
    return $null
  }

  # Match byte transfer progress (e.g. "12.5 MB / 48.0 MB", optionally preceded by block bar/spinner)
  if ($picked -match '^[\u2580-\u259f\u2500-\u257f\s\-\\|/\[\]=#>]*?(\d+(?:\.\d+)?)\s*(B|KB|MB|GB|TB)\s*/\s*(\d+(?:\.\d+)?)\s*(B|KB|MB|GB|TB)(?:\s+.*)?$') {
    $curVal = [double]$Matches[1]
    $curUnit = $Matches[2].ToUpperInvariant()
    $totVal = [double]$Matches[3]
    $totUnit = $Matches[4].ToUpperInvariant()
    $curBytes = ConvertTo-SizeBytes -Value $curVal -Unit $curUnit
    $totBytes = ConvertTo-SizeBytes -Value $totVal -Unit $totUnit
    $pct = if ($totBytes -gt 0) {
      [int][Math]::Round([Math]::Min(100.0, [Math]::Max(0.0, ($curBytes / $totBytes) * 100.0)))
    } else {
      0
    }
    return @{
      Percent = $pct
      Detail  = "$($Matches[1]) $curUnit / $($Matches[3]) $totUnit"
    }
  }

  # Match explicit percentage progress (e.g. "42%", "[####----] 42.5% (10 MB)")
  if ($picked -match '^[\u2580-\u259f\u2500-\u257f\s\-\\|/\[\]=#>]*?(\d{1,3})(?:\.\d+)?%\s*(?:\(([^)]+)\))?\s*$') {
    $rawPct = [int]$Matches[1]
    if ($rawPct -le 100) {
      $detail = if ($Matches[2]) { $Matches[2].Trim() } else { '' }
      return @{
        Percent = $rawPct
        Detail  = $detail
      }
    }
  }

  return $null
}

function Format-AsciiProgressBar {
  param(
    [int]$Percent,
    [string]$Detail = ''
  )
  $clamped = [int][Math]::Min(100, [Math]::Max(0, $Percent))
  $filled = [int][Math]::Round($clamped / 10.0)
  $bar = ('█' * $filled) + ('░' * (10 - $filled))
  if (-not [string]::IsNullOrWhiteSpace($Detail)) {
    return "[$bar] $clamped% ($Detail)"
  }
  return "[$bar] $clamped%"
}

function Format-DurationText {
  param(
    [double]$Seconds
  )
  $whole = [int][Math]::Max(0, [Math]::Floor($Seconds))
  if ($whole -lt 60) {
    return "${whole}s"
  }
  $mins = [int][Math]::Floor($whole / 60)
  $rem = $whole % 60
  return "${mins}m ${rem}s"
}

function Get-DisplayWidth {
  param(
    [AllowEmptyString()]
    [string]$Text = ''
  )
  if ([string]::IsNullOrEmpty($Text)) { return 0 }
  $w = 0
  foreach ($ch in $Text.ToCharArray()) {
    $code = [int]$ch
    if (($code -ge 0x2E80 -and $code -le 0x9FFF) -or
        ($code -ge 0xF900 -and $code -le 0xFAFF) -or
        ($code -ge 0xFF00 -and $code -le 0xFFEF) -or
        ($code -ge 0x3000 -and $code -le 0x303F)) {
      $w += 2
    } else {
      $w += 1
    }
  }
  return $w
}

function Format-DisplayPadRight {
  param(
    [AllowEmptyString()]
    [string]$Text = '',
    [int]$TargetWidth = 8
  )
  $pad = $TargetWidth - (Get-DisplayWidth -Text $Text)
  if ($pad -gt 0) {
    return $Text + (' ' * $pad)
  }
  return $Text
}

function Format-SectionHeader {
  param(
    [Parameter(Mandatory = $true)]
    [string]$Title,
    [int]$Width = 54
  )
  $dashCount = [Math]::Max(3, $Width - (Get-DisplayWidth -Text $Title) - 4)
  return "── $Title " + ('─' * $dashCount)
}

function Get-UpgradeErrorHint {
  param(
    [string]$Code = ''
  )
  $key = if ($null -eq $Code) { '' } else { $Code.Trim().ToUpperInvariant() }
  switch ($key) {
    '1603'        { return 'MSI 致命错误（非管理员静默模式无法触发 MSI 提权，或旧版文件被占用）' }
    '1602'        { return '用户取消了安装或卸载' }
    '1618'        { return '另一个安装程序正在运行，请稍后重试' }
    '1619'        { return '无法打开安装包' }
    '1625'        { return '系统策略禁止此安装' }
    '1223'        { return '操作已被用户取消（UAC 拒绝）' }
    '-1978335215' { return '安装包哈希校验不匹配' }
    '0X8A150011'  { return '安装包哈希校验不匹配' }
    '-1978335191' { return '未找到适用于当前系统的安装程序' }
    '0X8A150029'  { return '未找到适用于当前系统的安装程序' }
    '-1978335216' { return '安装失败或程序正在运行' }
    '0X8A150010'  { return '安装失败或程序正在运行' }
    '-1978335188' { return '部分包升级失败或被跳过' }
    '0X8A15002C'  { return '部分包升级失败或被跳过' }
    default       { return '' }
  }
}

function Resolve-WindowsTerminalPath {
  $cmd = Get-Command -Name 'wt.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($cmd -and $cmd.Source -and (Test-Path -LiteralPath $cmd.Source -PathType Leaf)) {
    return $cmd.Source
  }
  if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
    $aliasPath = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\wt.exe'
    if (Test-Path -LiteralPath $aliasPath -PathType Leaf) {
      return $aliasPath
    }
  }
  return $null
}

function Start-PackageUpgradeTerminal {
  param(
    [string]$TerminalScriptPath = (Join-Path $PSScriptRoot 'run-upgrade-terminal.ps1'),
    [scriptblock]$WtResolver = $null,
    [scriptblock]$ShellResolver = $null,
    [scriptblock]$ProcessStarter = $null
  )
  $resolveWt = if ($WtResolver) { $WtResolver } else { { Resolve-WindowsTerminalPath } }
  $resolveShell = if ($ShellResolver) { $ShellResolver } else {
    {
      $pwshCmd = Get-Command -Name 'pwsh.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
      if ($pwshCmd -and $pwshCmd.Source -and (Test-Path -LiteralPath $pwshCmd.Source -PathType Leaf)) {
        return $pwshCmd.Source
      }
      return (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe')
    }
  }
  $starter = if ($ProcessStarter) { $ProcessStarter } else {
    {
      param($FilePath, $Arguments)
      Start-Process -FilePath $FilePath -ArgumentList $Arguments -ErrorAction Stop | Out-Null
    }
  }

  $wtPath = & $resolveWt
  $shellExe = [string](& $resolveShell)
  if ($wtPath) {
    $argList = @('new-tab', '--title', 'Lat3ncy 软件升级', $shellExe, '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $TerminalScriptPath)
    & $starter ([string]$wtPath) $argList
    return @{
      Launched  = $true
      Launcher  = 'wt'
      FilePath  = [string]$wtPath
      Arguments = $argList
    }
  }

  $fallbackArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $TerminalScriptPath)
  & $starter $shellExe $fallbackArgs
  return @{
    Launched  = $true
    Launcher  = 'console'
    FilePath  = $shellExe
    Arguments = $fallbackArgs
  }
}

function Resolve-ToolboxAutoHotkeyExecutable {
  $scoopRoots = @()
  if (-not [string]::IsNullOrWhiteSpace($env:SCOOP)) { $scoopRoots += $env:SCOOP }
  if (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) { $scoopRoots += (Join-Path $env:USERPROFILE 'scoop') }
  foreach ($scoopRoot in $scoopRoots) {
    foreach ($relative in @(
        'apps\autohotkey\current\v2\AutoHotkey64.exe',
        'apps\autohotkey\current\v2\AutoHotkey32.exe',
        'apps\autohotkey\current\AutoHotkey64.exe',
        'apps\autohotkey\current\AutoHotkey32.exe'
      )) {
      $candidate = Join-Path $scoopRoot $relative
      if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }
  }
  if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
    foreach ($engineName in @('AutoHotkey64.exe', 'AutoHotkey32.exe')) {
      $candidate = Join-Path $env:LOCALAPPDATA "Programs\AutoHotkey\v2\$engineName"
      if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }
  }
  if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
    foreach ($candidate in @(
        (Join-Path $env:ProgramFiles 'AutoHotkey\v2\AutoHotkey64.exe'),
        (Join-Path $env:ProgramFiles 'AutoHotkey\v2\AutoHotkey32.exe'),
        (Join-Path $env:ProgramFiles 'AutoHotkey\v2\AutoHotkey.exe')
      )) {
      if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }
  }
  $cmd = Get-Command -Name 'AutoHotkey64.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($cmd -and $cmd.Source -and (Test-Path -LiteralPath $cmd.Source -PathType Leaf)) {
    return $cmd.Source
  }
  return $null
}

function Invoke-ToolboxOwnedAhkStopAndCheck {
  param(
    [string]$RepoRoot = ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..')))
  )
  $mainScript = Join-Path $RepoRoot 'ahk\main.ahk'
  if (-not (Test-Path -LiteralPath $mainScript -PathType Leaf)) {
    return @{ CanUpdate = $false; Stopped = $false; Reason = "未找到仓库入口脚本: $mainScript" }
  }
  $toolboxProcessPs1 = Join-Path $RepoRoot 'tools\startup\ToolboxProcess.ps1'
  if (-not (Test-Path -LiteralPath $toolboxProcessPs1 -PathType Leaf)) {
    return @{ CanUpdate = $false; Stopped = $false; Reason = '缺少 ToolboxProcess.ps1 校验脚本' }
  }
  . $toolboxProcessPs1
  $resolvedMainScript = (Resolve-Path -LiteralPath $mainScript).Path

  try {
    $allAhk = @(Get-CimInstance Win32_Process -ErrorAction Stop | Where-Object { $_.Name -like 'AutoHotkey*.exe' })
  } catch {
    return @{ CanUpdate = $false; Stopped = $false; Reason = '无法查询 AutoHotkey 进程命令行（CIM 被拒绝）' }
  }

  $foreign = @()
  $owned = @()
  foreach ($proc in $allAhk) {
    if (-not $proc.CommandLine) {
      return @{ CanUpdate = $false; Stopped = $false; Reason = "无法确认 PID $($proc.ProcessId) 是否属于本仓库，已中止自动关闭" }
    }
    if (Test-ToolboxMainScriptCommandLine -CommandLine $proc.CommandLine -MainScript $resolvedMainScript) {
      $owned += $proc
    } else {
      $foreign += $proc
    }
  }

  if ($foreign.Count -gt 0) {
    $ids = ($foreign | ForEach-Object { $_.ProcessId }) -join ', '
    return @{ CanUpdate = $false; Stopped = $false; Reason = "检测到非本仓库 AutoHotkey 进程（PID: $ids），已保留不关闭" }
  }

  if ($owned.Count -eq 0) {
    return @{ CanUpdate = $true; Stopped = $false; Reason = '当前无运行中的 AutoHotkey 进程' }
  }

  foreach ($proc in $owned) {
    try { Stop-Process -Id $proc.ProcessId -Force -ErrorAction Stop } catch {}
  }
  Start-Sleep -Milliseconds 300
  return @{ CanUpdate = $true; Stopped = $true; Reason = ("已停止工具箱 main.ahk (PID: " + (($owned | ForEach-Object { $_.ProcessId }) -join ', ') + ")") }
}

function Start-ToolboxOwnedAhk {
  param(
    [string]$RepoRoot = ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..')))
  )
  $mainScript = Join-Path $RepoRoot 'ahk\main.ahk'
  if (-not (Test-Path -LiteralPath $mainScript -PathType Leaf)) {
    return @{ Started = $false; Message = "未找到入口脚本: $mainScript" }
  }
  $resolvedMainScript = (Resolve-Path -LiteralPath $mainScript).Path
  $exe = Resolve-ToolboxAutoHotkeyExecutable
  if (-not $exe) {
    return @{ Started = $false; Message = '未找到 AutoHotkey v2 可执行文件' }
  }
  $workDir = Split-Path -Path $resolvedMainScript -Parent
  $cmdLine = '"{0}" "{1}"' -f $exe, $resolvedMainScript

  $started = $false
  try {
    $createResult = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
      CommandLine      = $cmdLine
      CurrentDirectory = $workDir
    } -ErrorAction Stop
    if ($createResult.ReturnValue -eq 0) {
      $started = $true
    }
  } catch {}

  if (-not $started) {
    try {
      Start-Process -FilePath $exe -ArgumentList @((ConvertTo-PackageUpgradeArgument $resolvedMainScript)) -WorkingDirectory $workDir -ErrorAction Stop | Out-Null
      $started = $true
    } catch {
      return @{ Started = $false; Message = $_.Exception.Message }
    }
  }

  Start-Sleep -Milliseconds 500
  $toolboxProcessPs1 = Join-Path $RepoRoot 'tools\startup\ToolboxProcess.ps1'
  if (Test-Path -LiteralPath $toolboxProcessPs1 -PathType Leaf) {
    try {
      . $toolboxProcessPs1
      $alive = @(Get-CimInstance Win32_Process -ErrorAction Stop | Where-Object {
        $_.Name -like 'AutoHotkey*.exe' -and $_.CommandLine -and
        (Test-ToolboxMainScriptCommandLine -CommandLine $_.CommandLine -MainScript $resolvedMainScript)
      })
      if ($alive.Count -gt 0) {
        $pids = ($alive | ForEach-Object { $_.ProcessId } | Sort-Object -Unique) -join ', '
        return @{ Started = $true; Message = "PID: $pids" }
      }
    } catch {}
  }

  return @{ Started = $true; Message = [IO.Path]::GetFileName($exe) }
}

function Format-PackageUpgradeLine {
  param(
    [string]$Line = ''
  )
  $picked = Strip-AnsiAndCollapseCr -Line $Line
  if ($picked.Length -eq 0) {
    return $null
  }

  # Drop pure spinners, block progress bars, transfer counters, and lone percentages
  if ($picked -match '^[\s\-\\|/\u2580-\u259f\u2500-\u257f\.]+$') {
    return $null
  }
  if ($picked -match '^\d+(?:\.\d+)?\s*(?:B|KB|MB|GB|TB)\s*/\s*\d+(?:\.\d+)?\s*(?:B|KB|MB|GB|TB)$') {
    return $null
  }
  if ($picked -match '^\d+%$') {
    return $null
  }
  return $picked
}

function Get-WingetExitClassification {
  param(
    [Parameter(Mandatory = $true)]
    [int]$ExitCode,
    [string]$OutputText = ''
  )
  switch ($ExitCode) {
    0 { return 'ok' }
    -1978335189 { return 'up_to_date' }     # 0x8A15002B UPDATE_NOT_APPLICABLE
    -1978335212 { return 'up_to_date' }     # 0x8A150014 NO_APPLICATIONS_FOUND
    -1978335188 { return 'partial_failure' } # 0x8A15002C UPDATE_ALL_HAS_FAILURE
    default { return 'failed' }
  }
}

function Get-HeldScoopApps {
  param(
    [string]$ScoopRoot = ''
  )
  $root = if (-not [string]::IsNullOrWhiteSpace($ScoopRoot)) {
    $ScoopRoot
  } elseif (-not [string]::IsNullOrWhiteSpace($env:SCOOP)) {
    $env:SCOOP
  } elseif (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) {
    Join-Path $env:USERPROFILE 'scoop'
  } else {
    ''
  }

  if (-not $root) {
    return @()
  }
  $appsDir = Join-Path $root 'apps'
  if (-not (Test-Path -LiteralPath $appsDir -PathType Container)) {
    return @()
  }

  $held = [System.Collections.Generic.List[string]]::new()
  foreach ($dir in (Get-ChildItem -LiteralPath $appsDir -Directory -ErrorAction SilentlyContinue)) {
    $installJson = Join-Path $dir.FullName 'current\scoop-install.json'
    if (-not (Test-Path -LiteralPath $installJson -PathType Leaf)) {
      $installJson = Join-Path $dir.FullName 'current\install.json'
    }
    if (-not (Test-Path -LiteralPath $installJson -PathType Leaf)) {
      continue
    }
    try {
      $raw = [IO.File]::ReadAllText($installJson, [Text.Encoding]::UTF8)
      $meta = $raw | ConvertFrom-Json
      if ($meta -and $meta.hold -eq $true) {
        $held.Add($dir.Name)
      }
    } catch {
      # Ignore unreadable/corrupt individual install.json metadata
    }
  }
  $sorted = @($held | Sort-Object)
  return $sorted
}

function Test-IsElevatedProcess {
  try {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
  } catch {
    return $false
  }
}

function Resolve-ScoopInvocation {
  $candidatesPs1 = [System.Collections.Generic.List[string]]::new()
  $candidatesCmd = [System.Collections.Generic.List[string]]::new()

  if (-not [string]::IsNullOrWhiteSpace($env:SCOOP)) {
    $candidatesPs1.Add((Join-Path $env:SCOOP 'shims\scoop.ps1'))
    $candidatesCmd.Add((Join-Path $env:SCOOP 'shims\scoop.cmd'))
  }
  if (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) {
    $candidatesPs1.Add((Join-Path $env:USERPROFILE 'scoop\shims\scoop.ps1'))
    $candidatesCmd.Add((Join-Path $env:USERPROFILE 'scoop\shims\scoop.cmd'))
  }

  $ps1Cmd = Get-Command -Name 'scoop.ps1' -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($ps1Cmd -and $ps1Cmd.Source) {
    $candidatesPs1.Add($ps1Cmd.Source)
  }
  $cmdShim = Get-Command -Name 'scoop.cmd' -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($cmdShim -and $cmdShim.Source) {
    $candidatesCmd.Add($cmdShim.Source)
  }

  foreach ($path in $candidatesPs1) {
    if ($path -and (Test-Path -LiteralPath $path -PathType Leaf)) {
      $pwshCmd = Get-Command -Name 'pwsh.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
      $hostExe = if ($pwshCmd -and $pwshCmd.Source) {
        $pwshCmd.Source
      } else {
        Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
      }
      return @{
        FilePath   = $hostExe
        PrefixArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $path)
        ScriptPath = $path
        Kind       = 'ps1'
      }
    }
  }

  foreach ($path in $candidatesCmd) {
    if ($path -and (Test-Path -LiteralPath $path -PathType Leaf)) {
      return @{
        FilePath   = $path
        PrefixArgs = @()
        Kind       = 'cmd'
      }
    }
  }

  return $null
}

function Build-ScoopCommandArguments {
  param(
    [Parameter(Mandatory = $true)]
    [hashtable]$Scoop,
    [string[]]$ScoopArgs = @()
  )
  if ($Scoop.Kind -eq 'ps1' -and -not [string]::IsNullOrWhiteSpace([string]$Scoop.ScriptPath)) {
    $escapedScript = ([string]$Scoop.ScriptPath).Replace("'", "''")
    $quotedArgs = @($ScoopArgs | ForEach-Object { "'" + ([string]$_).Replace("'", "''") + "'" })
    $invokePart = if ($quotedArgs.Count -gt 0) {
      "& '$escapedScript' " + ($quotedArgs -join ' ')
    } else {
      "& '$escapedScript'"
    }
    $cmd = "[Console]::InputEncoding=[Console]::OutputEncoding=[System.Text.UTF8Encoding]::new(`$false); `$OutputEncoding=[System.Text.UTF8Encoding]::new(`$false); $invokePart; exit `$LASTEXITCODE"
    return @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', $cmd)
  }
  $prefix = if ($Scoop.PrefixArgs) { @($Scoop.PrefixArgs) } else { @() }
  return @($prefix) + @($ScoopArgs)
}

function Resolve-WingetPath {
  $cmd = Get-Command -Name 'winget.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($cmd -and $cmd.Source -and (Test-Path -LiteralPath $cmd.Source -PathType Leaf)) {
    return $cmd.Source
  }
  if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
    $aliasPath = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\winget.exe'
    if (Test-Path -LiteralPath $aliasPath -PathType Leaf) {
      return $aliasPath
    }
  }
  return $null
}

function ConvertTo-PackageUpgradeArgument {
  param(
    [AllowEmptyString()]
    [string]$Value
  )
  if ($null -eq $Value -or $Value.Length -eq 0) {
    return '""'
  }
  if ($Value -notmatch '[\s"]') {
    return $Value
  }
  $escaped = $Value -replace '(\\+)"', '$1$1\"'
  $escaped = $escaped -replace '(\\+)$', '$1$1'
  $escaped = $escaped -replace '"', '\"'
  return '"' + $escaped + '"'
}

function Invoke-ExternalToolStreaming {
  param(
    [Parameter(Mandatory = $true)]
    [string]$FilePath,
    [string[]]$Arguments = @(),
    [int]$TimeoutSeconds = 300,
    [scriptblock]$StatusWriter = $null,
    [scriptblock]$LogWriter = $null,
    [scriptblock]$OnOutputLine = $null,
    [scriptblock]$OnErrorLine = $null,
    [int]$HeartbeatIntervalSeconds = 8,
    [scriptblock]$OnHeartbeat = $null,
    [string]$WorkingDirectory = ''
  )

  $info = [Diagnostics.ProcessStartInfo]::new()
  $info.FileName = $FilePath
  $info.Arguments = (@($Arguments) | ForEach-Object { ConvertTo-PackageUpgradeArgument ([string]$_) }) -join ' '
  $info.UseShellExecute = $false
  $info.CreateNoWindow = $true
  $info.RedirectStandardOutput = $true
  $info.RedirectStandardError = $true
  $info.StandardOutputEncoding = [Text.Encoding]::UTF8
  $info.StandardErrorEncoding = [Text.Encoding]::UTF8
  if (-not [string]::IsNullOrWhiteSpace($WorkingDirectory)) {
    $info.WorkingDirectory = $WorkingDirectory
  }
  if ($FilePath.EndsWith('\WindowsPowerShell\v1.0\powershell.exe', [StringComparison]::OrdinalIgnoreCase)) {
    $info.EnvironmentVariables['PSMODULEPATH'] = (
      (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\Modules') + ';' +
      (Join-Path $env:ProgramFiles 'WindowsPowerShell\Modules')
    )
  }

  $outputLines = [System.Collections.Generic.List[string]]::new()
  $timedOut = $false
  $exitCode = -1
  $errorText = ''
  $process = [Diagnostics.Process]::Start($info)
  if (-not $process) {
    throw "无法启动外部命令：$FilePath"
  }

  $stderrTask = $process.StandardError.ReadToEndAsync()
  $cmdStartUtc = [DateTime]::UtcNow
  $lastVisibleUtc = $cmdStartUtc
  $deadline = $cmdStartUtc.AddSeconds($TimeoutSeconds)

  try {
    $readTask = $process.StandardOutput.ReadLineAsync()
    while ($true) {
      if ($readTask.Wait(500)) {
        $line = $readTask.Result
        if ($null -eq $line) {
          break
        }
        $outputLines.Add($line)
        if ($LogWriter -and $line -notmatch '^[\s\-\\|/]+$') {
          & $LogWriter $line
        }
        if ($OnOutputLine) {
          $emitted = & $OnOutputLine $line
          if ($emitted -eq $true) {
            $lastVisibleUtc = [DateTime]::UtcNow
          }
        } else {
          $formatted = Format-PackageUpgradeLine -Line $line
          if ($formatted -and $StatusWriter) {
            & $StatusWriter $formatted
            $lastVisibleUtc = [DateTime]::UtcNow
          }
        }
        $readTask = $process.StandardOutput.ReadLineAsync()
      } else {
        $nowUtc = [DateTime]::UtcNow
        if ($nowUtc -gt $deadline) {
          $timedOut = $true
          try { $process.Kill() } catch {}
          break
        }
        if ($HeartbeatIntervalSeconds -gt 0 -and $OnHeartbeat) {
          if (($nowUtc - $lastVisibleUtc).TotalSeconds -ge $HeartbeatIntervalSeconds) {
            $elapsedSec = [int][Math]::Floor(($nowUtc - $cmdStartUtc).TotalSeconds)
            $null = & $OnHeartbeat $elapsedSec
            $lastVisibleUtc = $nowUtc
          }
        }
      }
    }

    if (-not $timedOut) {
      $remainingMs = [int][Math]::Max(1000, ($deadline - [DateTime]::UtcNow).TotalMilliseconds)
      if (-not $process.WaitForExit($remainingMs)) {
        $timedOut = $true
        try { $process.Kill() } catch {}
      } else {
        $process.WaitForExit()
      }
    }

    try {
      if ($stderrTask.Wait(5000)) {
        $errorText = [string]$stderrTask.Result
      }
    } catch {}

    if (-not [string]::IsNullOrWhiteSpace($errorText)) {
      foreach ($errLine in ($errorText -split '\r?\n')) {
        if ($errLine.Length -eq 0) { continue }
        if ($LogWriter) {
          & $LogWriter ("[stderr] " + $errLine)
        }
        if ($OnErrorLine) {
          $null = & $OnErrorLine $errLine
        } else {
          $formattedErr = Format-PackageUpgradeLine -Line $errLine
          if ($formattedErr -and $StatusWriter) {
            & $StatusWriter ("[stderr] " + $formattedErr)
          }
        }
      }
    }

    if (-not $timedOut) {
      $exitCode = [int]$process.ExitCode
    }
  } finally {
    try {
      if ($process -and -not $process.HasExited) {
        $process.Kill()
      }
    } catch {}
    $process.Dispose()
  }

  return @{
    ExitCode    = $exitCode
    TimedOut    = $timedOut
    OutputLines = @($outputLines)
    ErrorText   = $errorText
  }
}

function Invoke-ToolboxPackageUpgrade {
  param(
    [string]$Mode = '',
    [scriptblock]$StatusWriter = $null,
    [scriptblock]$LogWriter = $null,
    [scriptblock]$CommandRunner = $null,
    [scriptblock]$ScoopResolver = $null,
    [scriptblock]$WingetResolver = $null,
    [scriptblock]$HeldAppsResolver = $null,
    [scriptblock]$ElevatedChecker = $null,
    [string]$MutexName = 'Local\Lat3ncyToolbox-PackageUpgrade',
    [string]$LogFilePath = '',
    [int]$HeartbeatIntervalSeconds = 10,
    [scriptblock]$TerminalLauncher = $null,
    [scriptblock]$AhkController = $null,
    [bool]$RetryMsi1603Interactive = $true
  )

  $emitStatus = {
    param([AllowEmptyString()][string]$Message)
    if ($StatusWriter) { & $StatusWriter $Message }
  }
  $emitLog = {
    param([string]$Message)
    if ($LogWriter) { & $LogWriter $Message }
  }

  $resolvedMode = Resolve-PackageUpgradeMode -Mode $Mode
  $useCustomRunner = ($null -ne $CommandRunner)
  $runner = if ($useCustomRunner) { $CommandRunner } else {
    {
      param($RunFilePath, $RunArguments, $RunTimeout, $RunStatus, $RunLog, $RunOnOut, $RunOnErr, $RunHbSec, $RunOnHb)
      Invoke-ExternalToolStreaming -FilePath $RunFilePath -Arguments $RunArguments -TimeoutSeconds $RunTimeout `
        -StatusWriter $RunStatus -LogWriter $RunLog `
        -OnOutputLine $RunOnOut -OnErrorLine $RunOnErr `
        -HeartbeatIntervalSeconds $RunHbSec -OnHeartbeat $RunOnHb
    }
  }
  $resolveScoop = if ($ScoopResolver) { $ScoopResolver } else { { Resolve-ScoopInvocation } }
  $resolveWinget = if ($WingetResolver) { $WingetResolver } else { { Resolve-WingetPath } }
  $resolveHeld = if ($HeldAppsResolver) { $HeldAppsResolver } else { { Get-HeldScoopApps } }
  $checkElevated = if ($ElevatedChecker) { $ElevatedChecker } else { { Test-IsElevatedProcess } }
  $launchTerminal = if ($TerminalLauncher) { $TerminalLauncher } else { { Start-PackageUpgradeTerminal } }
  $defaultRepoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
  $ahkCtrl = if ($AhkController) { $AhkController } else {
    {
      param([string]$Op)
      if ($Op -eq 'stop') { return Invoke-ToolboxOwnedAhkStopAndCheck -RepoRoot $defaultRepoRoot }
      if ($Op -eq 'start') { return Start-ToolboxOwnedAhk -RepoRoot $defaultRepoRoot }
      return @{ CanUpdate = $false; Reason = "unknown op: $Op" }
    }
  }

  if ($resolvedMode -eq 'terminal') {
    $probeMutex = $null
    $probeOwned = $false
    $isBusy = $false
    try {
      $probeMutex = [System.Threading.Mutex]::new($false, $MutexName)
      try {
        $probeOwned = $probeMutex.WaitOne(0)
      } catch [System.Threading.AbandonedMutexException] {
        $probeOwned = $true
      }
      if (-not $probeOwned) {
        $isBusy = $true
      }
    } finally {
      if ($probeOwned -and $probeMutex) {
        try { $probeMutex.ReleaseMutex() } catch {}
      }
      if ($probeMutex) {
        $probeMutex.Dispose()
      }
    }

    if ($isBusy) {
      $busyMsg = '已有另一个软件升级任务正在运行，请稍后再试。'
      & $emitStatus $busyMsg
      & $emitLog $busyMsg
      return @{
        Success           = $false
        ExitCode          = 1
        Mode              = 'terminal'
        ScoopStatus       = 'skipped'
        CleanupStatus     = 'skipped'
        WingetStatus      = 'skipped'
        ScoopUpdated      = @()
        ScoopSkipped      = @()
        ScoopFailed       = @()
        CleanupWarnings   = @()
        CacheFreedSummary = ''
        WingetUpdated     = @()
        WingetFailed      = @()
        ElapsedSeconds    = 0
        Summary           = $busyMsg
      }
    }

    $launchInfo = & $launchTerminal
    $launcherName = if ($launchInfo -and $launchInfo.Launcher -eq 'console') { 'PowerShell 窗口' } else { 'Windows Terminal' }
    & $emitStatus (Format-SectionHeader -Title '系统软件升级 · 模式: terminal')
    & $emitStatus "  [✓] 已在 $launcherName 中启动交互式升级"
    & $emitStatus '  [i] 原生终端将显示实时彩色进度条与完整报错输出'
    & $emitStatus ('─' * 54)
    $termSummary = "已在 $launcherName 中启动交互式软件升级"
    & $emitLog $termSummary
    return @{
      Success           = $true
      ExitCode          = 0
      Mode              = 'terminal'
      ScoopStatus       = 'terminal'
      CleanupStatus     = 'terminal'
      WingetStatus      = 'terminal'
      ScoopUpdated      = @()
      ScoopSkipped      = @()
      ScoopFailed       = @()
      CleanupWarnings   = @()
      CacheFreedSummary = ''
      WingetUpdated     = @()
      WingetFailed      = @()
      ElapsedSeconds    = 0
      Summary           = $termSummary
    }
  }

  $mutex = $null
  $hasHandle = $false
  try {
    $mutex = [System.Threading.Mutex]::new($false, $MutexName)
    try {
      $hasHandle = $mutex.WaitOne(0)
    } catch [System.Threading.AbandonedMutexException] {
      $hasHandle = $true
    }
    if (-not $hasHandle) {
      $busyMsg = '已有另一个软件升级任务正在运行，请稍后再试。'
      & $emitStatus $busyMsg
      & $emitLog $busyMsg
      return @{
        Success           = $false
        ExitCode          = 1
        Mode              = $resolvedMode
        ScoopStatus       = 'skipped'
        CleanupStatus     = 'skipped'
        WingetStatus      = 'skipped'
        ScoopUpdated      = @()
        ScoopSkipped      = @()
        ScoopFailed       = @()
        CleanupWarnings   = @()
        CacheFreedSummary = ''
        WingetUpdated     = @()
        WingetFailed      = @()
        ElapsedSeconds    = 0
        Summary           = $busyMsg
      }
    }

    $runStartUtc = [DateTime]::UtcNow
    $scoopStatus = 'skipped'
    $cleanupStatus = 'skipped'
    $wingetStatus = 'skipped'

    $scoopUpdated = [System.Collections.Generic.List[object]]::new()
    $scoopSkipped = [System.Collections.Generic.List[object]]::new()
    $scoopFailed = [System.Collections.Generic.List[object]]::new()
    $cleanupWarnings = [System.Collections.Generic.List[string]]::new()
    $cacheFreedSummary = ''
    $wingetUpdated = [System.Collections.Generic.List[object]]::new()
    $wingetFailed = [System.Collections.Generic.List[object]]::new()

    $runScoopStage = $resolvedMode -in @('all', 'check', 'scoop')
    $runCleanupStage = $resolvedMode -in @('all', 'scoop', 'clean')
    $runWingetStage = $resolvedMode -in @('all', 'check', 'winget')

    $totalSteps = 0
    if ($runScoopStage) { $totalSteps++ }
    if ($runCleanupStage) { $totalSteps++ }
    if ($runWingetStage) { $totalSteps++ }
    $stepIndex = 0

    $invokeParsed = {
      param(
        [string]$TargetFilePath,
        [string[]]$TargetArguments,
        [int]$TargetTimeout,
        [scriptblock]$TargetOnOut,
        [scriptblock]$TargetOnErr,
        [scriptblock]$TargetOnHb
      )
      if ($useCustomRunner) {
        $callTracker = @{ SawOut = $false; SawErr = $false }
        $wrappedOut = if ($TargetOnOut) {
          {
            param($line)
            $callTracker.SawOut = $true
            return (& $TargetOnOut $line)
          }
        } else { $null }
        $wrappedErr = if ($TargetOnErr) {
          {
            param($line)
            $callTracker.SawErr = $true
            return (& $TargetOnErr $line)
          }
        } else { $null }

        $res = & $runner $TargetFilePath $TargetArguments $TargetTimeout $StatusWriter $LogWriter $wrappedOut $wrappedErr $HeartbeatIntervalSeconds $TargetOnHb
        if ($res) {
          if ($TargetOnOut -and -not $callTracker.SawOut -and $res.OutputLines) {
            foreach ($ol in @($res.OutputLines)) {
              $null = & $TargetOnOut ([string]$ol)
            }
          }
          if ($TargetOnErr -and -not $callTracker.SawErr -and -not [string]::IsNullOrWhiteSpace([string]$res.ErrorText)) {
            foreach ($el in (([string]$res.ErrorText) -split '\r?\n')) {
              if ($el.Length -gt 0) {
                $null = & $TargetOnErr $el
              }
            }
          }
        }
        return $res
      }

      return (& $runner $TargetFilePath $TargetArguments $TargetTimeout $StatusWriter $LogWriter $TargetOnOut $TargetOnErr $HeartbeatIntervalSeconds $TargetOnHb)
    }

    $ruleLine = '─' * 54
    & $emitStatus (Format-SectionHeader -Title "系统软件升级 · 模式: $resolvedMode")
    & $emitLog "Starting package upgrade mode=$resolvedMode"

    $isElevated = [bool](& $checkElevated)
    $scoop = if ($runScoopStage -or $runCleanupStage) { & $resolveScoop } else { $null }
    $winget = if ($runWingetStage) { & $resolveWinget } else { $null }

    if (($runScoopStage -or $runCleanupStage) -and $scoop) {
      if ($isElevated) {
        & $emitStatus '  [!] 当前为管理员权限，已跳过 Scoop 操作以免破坏目录权限'
      } else {
        $heldApps = @(& $resolveHeld)
        if ($heldApps.Count -gt 0) {
          & $emitStatus ("  [i] 已锁定  " + ($heldApps -join ', '))
        }
      }
    }

    # Scoop sync / check / upgrade
    if ($runScoopStage) {
      $stepIndex++
      & $emitStatus ''
      & $emitStatus (Format-SectionHeader -Title "[$stepIndex/$totalSteps] Scoop 同步与升级")
      if (-not $scoop) {
        $scoopStatus = 'skipped'
        & $emitStatus '  [-] 未检测到 Scoop，已跳过'
      } elseif ($isElevated) {
        $scoopStatus = 'skipped-elevated'
        & $emitStatus '  [-] 管理员权限下已跳过'
      } else {
        $scoopArgsUpdate = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('update')
        $syncState = @{ LastErr = '' }
        $syncRes = & $invokeParsed $scoop.FilePath $scoopArgsUpdate 180 {
          param($line)
          $txt = Strip-AnsiAndCollapseCr -Line $line
          if (-not $txt) { return $false }
          if ($txt -match '^(Updating Scoop|Updating Buckets|Scoop was updated successfully|Already up to date)') {
            return $false
          }
          if ($txt -match 'ERROR|fatal:') {
            $syncState.LastErr = $txt
            & $emitStatus ("  [✗] " + $txt)
            return $true
          }
          return $false
        } {
          param($errLine)
          $txt = Strip-AnsiAndCollapseCr -Line $errLine
          if ($txt -and $txt -notmatch '^(Updating|From | \* | +[0-9a-f]+\.\.[0-9a-f]+)') {
            $syncState.LastErr = $txt
          }
          return $false
        } {
          param($elapsed)
          & $emitStatus ("      · 正在同步 Scoop 仓库… " + (Format-DurationText $elapsed))
        }

        if ($syncRes.TimedOut) {
          $scoopStatus = 'failed'
          & $emitStatus '  [✗] Scoop 仓库同步超时（180s）'
        } elseif ($syncRes.ExitCode -ne 0) {
          $scoopStatus = 'failed'
          $detail = if ($syncState.LastErr) { "：$($syncState.LastErr)" } else { "（exit $($syncRes.ExitCode)）" }
          & $emitStatus ("  [✗] 仓库同步失败" + $detail)
        } elseif ($resolvedMode -eq 'check') {
          & $emitStatus '  [✓] 仓库已同步'
          $scoopArgsStatus = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('status')
          $statusRes = & $invokeParsed $scoop.FilePath $scoopArgsStatus 60 {
            param($line)
            $txt = Format-PackageUpgradeLine -Line $line
            if ($txt) {
              & $emitStatus ("  " + $txt)
              return $true
            }
            return $false
          } $null {
            param($elapsed)
            & $emitStatus ("      · 正在检查 Scoop 状态… " + (Format-DurationText $elapsed))
          }
          if ($statusRes.TimedOut -or $statusRes.ExitCode -ne 0) {
            $scoopStatus = 'failed'
            & $emitStatus '  [✗] Scoop 状态检查失败'
          } else {
            $scoopStatus = 'checked'
          }
        } else {
          & $emitStatus '  [✓] 仓库已同步'
          $sc = @{
            OutdatedCount    = -1
            SawUpToDate      = $false
            ActiveApp        = ''
            From             = ''
            To               = ''
            AppHandled       = $false
            InProcTable      = $false
            ProcApp          = ''
            Procs            = [System.Collections.Generic.List[string]]::new()
            LastPct          = -1
            LastProgressUtc  = [DateTime]::MinValue
            PhaseStartUtc    = [DateTime]::UtcNow
            Phase            = '处理中'
          }
          $scoopArgsUpgrade = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('update', '*')
          $upgRes = & $invokeParsed $scoop.FilePath $scoopArgsUpgrade 900 {
            param($line)
            $prog = Parse-UpgradeProgressLine -Line $line
            if ($prog) {
              $now = [DateTime]::UtcNow
              $pctDelta = [Math]::Abs($prog.Percent - $sc.LastPct)
              $secDelta = ($now - $sc.LastProgressUtc).TotalSeconds
              $shouldEmit = ($sc.LastPct -lt 0) -or ($prog.Percent -eq 100 -and $sc.LastPct -ne 100) -or ($pctDelta -ge 20) -or ($secDelta -ge 3 -and $prog.Percent -ne $sc.LastPct)
              if ($shouldEmit) {
                $sc.LastPct = $prog.Percent
                $sc.LastProgressUtc = $now
                $sc.Phase = '下载中'
                $bar = Format-AsciiProgressBar -Percent $prog.Percent -Detail $prog.Detail
                & $emitStatus ("      · 下载中 $bar")
                return $true
              }
              return $false
            }

            $txt = Strip-AnsiAndCollapseCr -Line $line
            if (-not $txt) { return $false }

            if ($sc.InProcTable) {
              if ($txt -match 'Running process detected,\s*skip updating') {
                $procLabel = if ($sc.Procs.Count -gt 0) { ($sc.Procs | Select-Object -Unique) -join '/' } else { '进程占用' }
                $appName = if ($sc.ProcApp) { $sc.ProcApp } else { $sc.ActiveApp }
                $paddedName = Format-DisplayPadRight -Text $appName -TargetWidth 16
                $verText = if ($sc.From -and $sc.To) { "  $($sc.From) → $($sc.To)" } else { '' }
                $scoopSkipped.Add(@{ Name = $appName; From = $sc.From; To = $sc.To; Process = $procLabel })
                & $emitStatus ("  [-] $paddedName$verText  ($procLabel 运行中)")
                $sc.InProcTable = $false
                $sc.ProcApp = ''
                $sc.Procs.Clear()
                $sc.AppHandled = $true
                return $true
              }
              if ($txt -match '^\s*\d+\s+[\d.,]+\s+[\d.,]+\s+[\d.,]+\s+\d+\s+\d+\s+(\S+)') {
                $sc.Procs.Add($Matches[1])
              }
              return $false
            }

            if ($txt -match '^Latest versions for all apps are installed') {
              $sc.SawUpToDate = $true
              & $emitStatus '  [✓] 所有软件已是最新版本'
              return $true
            }
            if ($txt -match '^Updating (\d+) outdated apps?:') {
              $sc.OutdatedCount = [int]$Matches[1]
              & $emitStatus "  [i] 发现 $($sc.OutdatedCount) 个可升级软件"
              return $true
            }
            if ($txt -match "^Updating '([^']+)' \(([^)\s]+)\s*->\s*([^)\s]+)\)") {
              $sc.ActiveApp = $Matches[1]
              $sc.From = $Matches[2]
              $sc.To = $Matches[3]
              $sc.AppHandled = $false
              $sc.LastPct = -1
              $sc.LastProgressUtc = [DateTime]::MinValue
              $sc.Phase = '处理中'
              $sc.PhaseStartUtc = [DateTime]::UtcNow
              return $false
            }
            if ($txt -match '^ERROR The following instances of "([^"]+)" are still running') {
              $sc.InProcTable = $true
              $sc.ProcApp = $Matches[1]
              $sc.Procs.Clear()
              return $false
            }
            if ($txt -match "^'([^']+)' \(([^)]+)\) was installed successfully") {
              $appName = $Matches[1]
              $ver = $Matches[2]
              $paddedName = Format-DisplayPadRight -Text $appName -TargetWidth 16
              $verText = if ($sc.ActiveApp -eq $appName -and $sc.From) { "  $($sc.From) → $ver" } else { "  $ver" }
              $scoopUpdated.Add(@{ Name = $appName; From = $sc.From; To = $ver })
              & $emitStatus ("  [✓] $paddedName$verText")
              $sc.AppHandled = $true
              return $true
            }
            if ($txt -match "^ERROR\s+(.+)$") {
              $errMsg = $Matches[1].Trim()
              $appName = if ($sc.ActiveApp) { $sc.ActiveApp } else { 'scoop' }
              $paddedName = Format-DisplayPadRight -Text $appName -TargetWidth 16
              $scoopFailed.Add(@{ Name = $appName; Reason = $errMsg })
              & $emitStatus ("  [✗] $paddedName  $errMsg")
              $sc.AppHandled = $true
              return $true
            }
            if ($txt -match '^(WARN\s+|.*(?:Checksum|hash mismatch|Download failed|Couldn''t find|Failed to|Exception|Access to the path|denied|拒绝访问))') {
              $sc.LastDiag = $txt
              & $emitStatus ("  [!] $txt")
              return $true
            }
            return $false
          } {
            param($errLine)
            $txt = Strip-AnsiAndCollapseCr -Line $errLine
            if (-not $txt) { return $false }
            if ($txt -match 'The following instances of "([^"]+)" are still running') {
              $sc.InProcTable = $true
              $sc.ProcApp = $Matches[1]
              $sc.Procs.Clear()
              return $false
            }
            if ($txt -match '^(Remove-Item:|Line \||\s*\d+\s*\||\s*\|\s*~+|\s*\|\s*$)') {
              return $false
            }
            if (-not $sc.ContainsKey('ErrLines')) {
              $sc['ErrLines'] = [System.Collections.Generic.List[string]]::new()
            }
            $sc['ErrLines'].Add($txt)
            & $emitStatus ("  [!] $txt")
            return $true
          } {
            param($elapsed)
            $phaseElapsed = [int][Math]::Floor(([DateTime]::UtcNow - $sc.PhaseStartUtc).TotalSeconds)
            $label = if ($sc.ActiveApp) { "$($sc.Phase) ($($sc.ActiveApp))" } else { '处理中' }
            $pctNote = if ($sc.Phase -eq '下载中' -and $sc.LastPct -ge 0) { " $($sc.LastPct)%" } else { '' }
            & $emitStatus ("      · $label$pctNote… " + (Format-DurationText $phaseElapsed))
          }

          $scoopUpgFailed = ($upgRes.TimedOut -or $upgRes.ExitCode -ne 0 -or $scoopFailed.Count -gt 0)
          if ($upgRes.TimedOut) {
            & $emitStatus '  [✗] Scoop 升级超时（900s）'
          } elseif ($scoopUpgFailed -and $scoopFailed.Count -eq 0) {
            & $emitStatus ("  [✗] Scoop 升级失败（exit $($upgRes.ExitCode)），继续后续步骤")
            $tailLines = @($upgRes.OutputLines | ForEach-Object { Strip-AnsiAndCollapseCr -Line $_ } | Where-Object { $_ } | Select-Object -Last 5)
            foreach ($tl in $tailLines) {
              & $emitStatus ("      · $tl")
            }
          }

          # Safe auto-retry for Scoop autohotkey when skipped only due to Toolbox's own main.ahk
          $ahkSkip = $scoopSkipped | Where-Object { $_.Name -ieq 'autohotkey' -and $_.Process -match 'AutoHotkey' } | Select-Object -First 1
          if ($ahkSkip -and -not $upgRes.TimedOut) {
            & $emitStatus '      · 检测到工具箱 AHK 占用，正在临时停止并更新 autohotkey…'
            $stopInfo = & $ahkCtrl 'stop'
            if (-not $stopInfo -or -not $stopInfo.CanUpdate) {
              $reasonText = if ($stopInfo -and $stopInfo.Reason) { [string]$stopInfo.Reason } else { '无法确认 AutoHotkey 进程归属' }
              & $emitStatus ("  [!] 无法自动更新 autohotkey：$reasonText")
            } else {
              $ahkState = @{ InstalledVer = ''; Err = '' }
              $ahkArgs = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('update', 'autohotkey')
              $ahkRes = $null
              try {
                $ahkRes = & $invokeParsed $scoop.FilePath $ahkArgs 180 {
                  param($line)
                  $prog = Parse-UpgradeProgressLine -Line $line
                  if ($prog) {
                    $bar = Format-AsciiProgressBar -Percent $prog.Percent -Detail $prog.Detail
                    & $emitStatus ("      · 下载中 $bar")
                    return $true
                  }
                  $txt = Strip-AnsiAndCollapseCr -Line $line
                  if (-not $txt) { return $false }
                  if ($txt -match "^'autohotkey' \(([^)]+)\) was installed successfully") {
                    $ahkState.InstalledVer = $Matches[1]
                    return $false
                  }
                  if ($txt -match '^(ERROR|WARN)\s+(.+)$') {
                    $ahkState.Err = $Matches[2].Trim()
                    & $emitStatus ("  [!] $txt")
                    return $true
                  }
                  return $false
                } {
                  param($errLine)
                  $txt = Strip-AnsiAndCollapseCr -Line $errLine
                  if ($txt -and $txt -notmatch '^(Remove-Item:|Line \||\s*\d+\s*\||\s*\|\s*~+|\s*\|\s*$)') {
                    $ahkState.Err = $txt
                    & $emitStatus ("  [!] $txt")
                  }
                  return $true
                } {
                  param($elapsed)
                  & $emitStatus ("      · 正在更新 autohotkey… " + (Format-DurationText $elapsed))
                }
              } finally {
                if ($stopInfo.Stopped -ne $false) {
                  $startInfo = & $ahkCtrl 'start'
                  if ($startInfo -and $startInfo.Started) {
                    $msgSuffix = if ($startInfo.Message) { " ($($startInfo.Message))" } else { '' }
                    & $emitStatus "      [✓] 已自动重启工具箱 AutoHotkey$msgSuffix"
                  } else {
                    $failMsg = if ($startInfo -and $startInfo.Message) { [string]$startInfo.Message } else { '未知原因' }
                    & $emitStatus "  [!] 自动重启工具箱 AutoHotkey 失败：$failMsg"
                  }
                }
              }

              if ($ahkRes -and -not $ahkRes.TimedOut -and $ahkRes.ExitCode -eq 0 -and -not $ahkState.Err) {
                $newVer = if ($ahkState.InstalledVer) { $ahkState.InstalledVer } elseif ($ahkSkip.To) { $ahkSkip.To } else { 'latest' }
                $verText = if ($ahkSkip.From) { "  $($ahkSkip.From) → $newVer" } else { "  $newVer" }
                $null = $scoopSkipped.Remove($ahkSkip)
                $scoopUpdated.Add(@{ Name = 'autohotkey'; From = $ahkSkip.From; To = $newVer })
                $paddedAhk = Format-DisplayPadRight -Text 'autohotkey' -TargetWidth 16
                & $emitStatus ("  [✓] $paddedAhk$verText  (已临时停用并重启 AHK)")
              } else {
                $reason = if ($ahkRes -and $ahkRes.TimedOut) {
                  '更新超时（180s）'
                } elseif ($ahkState.Err) {
                  $ahkState.Err
                } else {
                  "exit $(if ($ahkRes) { $ahkRes.ExitCode } else { -1 })"
                }
                $scoopFailed.Add(@{ Name = 'autohotkey'; Reason = $reason })
                $paddedAhk = Format-DisplayPadRight -Text 'autohotkey' -TargetWidth 16
                & $emitStatus ("  [✗] $paddedAhk  $reason")
              }
            }
          }

          if ($upgRes.TimedOut -or $upgRes.ExitCode -ne 0 -or $scoopFailed.Count -gt 0) {
            $scoopStatus = 'failed'
          } elseif ($scoopUpdated.Count -gt 0 -and $scoopSkipped.Count -gt 0) {
            $scoopStatus = 'partial-skipped'
          } elseif ($scoopUpdated.Count -gt 0) {
            $scoopStatus = 'updated'
          } elseif ($scoopSkipped.Count -gt 0) {
            $scoopStatus = 'skipped-running'
          } elseif ($sc.SawUpToDate) {
            $scoopStatus = 'up-to-date'
          } else {
            $scoopStatus = 'updated'
          }
        }
      }
    }

    # Scoop cleanup + cache purge
    if ($runCleanupStage) {
      $stepIndex++
      & $emitStatus ''
      & $emitStatus (Format-SectionHeader -Title "[$stepIndex/$totalSteps] Scoop 清理")
      if (-not $scoop) {
        $cleanupStatus = 'skipped'
        & $emitStatus '  [-] 未检测到 Scoop，已跳过'
      } elseif ($isElevated) {
        $cleanupStatus = 'skipped-elevated'
        & $emitStatus '  [-] 管理员权限下已跳过'
      } else {
        $cl = @{
          ActiveApp   = ''
          ActiveVer   = ''
          WarnedKeys  = @{}
          CacheFiles  = -1
          CacheSize   = ''
        }
        $cleanupArgs = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('cleanup', '*')
        $cleanRes = & $invokeParsed $scoop.FilePath $cleanupArgs 300 {
          param($line)
          $txt = Strip-AnsiAndCollapseCr -Line $line
          if (-not $txt) { return $false }
          if ($txt -match '^Removing ([^:\s]+):\s*(\S+)') {
            $cl.ActiveApp = $Matches[1]
            $cl.ActiveVer = $Matches[2]
            return $false
          }
          if ($txt -match 'Access to the path|denied|拒绝访问|being used by another process') {
            $target = if ($cl.ActiveApp) { "$($cl.ActiveApp) $($cl.ActiveVer)".Trim() } else { '旧版本目录' }
            $blockedPath = ''
            if ($txt -match "Access to the path '([^']+)'") {
              $fullPath = $Matches[1]
              $appsIdx = $fullPath.IndexOf('\apps\', [StringComparison]::OrdinalIgnoreCase)
              $blockedPath = if ($appsIdx -ge 0) { $fullPath.Substring($appsIdx + 6) } else { $fullPath }
            }
            $reasonDetail = if ($blockedPath) { "拒绝访问: $blockedPath" } else { '目录被占用' }
            if (-not $cl.WarnedKeys.ContainsKey($target)) {
              $cl.WarnedKeys[$target] = $true
              $cleanupWarnings.Add("$target ($reasonDetail)")
              & $emitStatus ("  [!] 旧版跳过  $target ($reasonDetail)")
              return $true
            }
          }
          return $false
        } {
          param($errLine)
          $txt = Strip-AnsiAndCollapseCr -Line $errLine
          if (-not $txt) { return $false }
          if ($txt -match '^(Remove-Item:|Line \||\s*\d+\s*\||\s*\|\s*~+|\s*\|\s*$)') {
            return $false
          }
          if ($txt -match 'Access to the path|denied|拒绝访问|being used by another process') {
            $target = if ($cl.ActiveApp) { "$($cl.ActiveApp) $($cl.ActiveVer)".Trim() } else { '旧版本目录' }
            $blockedPath = ''
            if ($txt -match "Access to the path '([^']+)'") {
              $fullPath = $Matches[1]
              $appsIdx = $fullPath.IndexOf('\apps\', [StringComparison]::OrdinalIgnoreCase)
              $blockedPath = if ($appsIdx -ge 0) { $fullPath.Substring($appsIdx + 6) } else { $fullPath }
            }
            $reasonDetail = if ($blockedPath) { "拒绝访问: $blockedPath" } else { '目录被占用' }
            if (-not $cl.WarnedKeys.ContainsKey($target)) {
              $cl.WarnedKeys[$target] = $true
              $cleanupWarnings.Add("$target ($reasonDetail)")
              & $emitStatus ("  [!] 旧版跳过  $target ($reasonDetail)")
            }
          } else {
            & $emitStatus ("  [!] 清理错误  $txt")
          }
          return $false
        } {
          param($elapsed)
          & $emitStatus ("      · 正在清理 Scoop 旧版本… " + (Format-DurationText $elapsed))
        }

        $cacheArgs = Build-ScoopCommandArguments -Scoop $scoop -ScoopArgs @('cache', 'rm', '*')
        $cacheRes = & $invokeParsed $scoop.FilePath $cacheArgs 120 {
          param($line)
          $txt = Strip-AnsiAndCollapseCr -Line $line
          if (-not $txt) { return $false }
          if ($txt -match '^Removing\s+\S+#') {
            return $false
          }
          if ($txt -match '^Deleted:\s*(\d+)\s*files?(?:,\s*([0-9.]+\s*[A-Za-z]+))?') {
            $cl.CacheFiles = [int]$Matches[1]
            $cl.CacheSize = if ($Matches[2]) { $Matches[2].Trim() } else { '' }
            if ($cl.CacheFiles -eq 0) {
              & $emitStatus '  [✓] 缓存清理  缓存为空，无需清理'
            } elseif ($cl.CacheSize) {
              & $emitStatus ("  [✓] 缓存清理  $($cl.CacheFiles) 个文件，释放 $($cl.CacheSize)")
            } else {
              & $emitStatus ("  [✓] 缓存清理  $($cl.CacheFiles) 个文件")
            }
            return $true
          }
          return $false
        } $null {
          param($elapsed)
          & $emitStatus ("      · 正在清理 Scoop 缓存… " + (Format-DurationText $elapsed))
        }

        if ($cl.CacheFiles -ge 0) {
          $cacheFreedSummary = if ($cl.CacheFiles -eq 0) {
            '0 个文件'
          } elseif ($cl.CacheSize) {
            "$($cl.CacheFiles) 个文件，$($cl.CacheSize)"
          } else {
            "$($cl.CacheFiles) 个文件"
          }
        }

        $cleanFailedTimeout = ($cleanRes.TimedOut -or $cacheRes.TimedOut)
        $cleanNonZero = ($cleanRes.ExitCode -ne 0 -or $cacheRes.ExitCode -ne 0)

        if ($resolvedMode -eq 'clean' -and $cleanFailedTimeout) {
          $cleanupStatus = 'failed'
          & $emitStatus '  [✗] Scoop 清理超时'
        } elseif ($cleanFailedTimeout -or $cleanNonZero -or $cleanupWarnings.Count -gt 0) {
          $cleanupStatus = 'warning'
          if ($cleanupWarnings.Count -eq 0) {
            & $emitStatus '  [!] 部分旧版本清理存在警告（可能有文件正在占用）'
          }
        } else {
          $cleanupStatus = 'cleaned'
          if ($cl.CacheFiles -lt 0) {
            & $emitStatus '  [✓] 旧版本与缓存已清理'
          }
        }
      }
    }

    # Winget pin check + check/upgrade
    if ($runWingetStage) {
      $stepIndex++
      & $emitStatus ''
      & $emitStatus (Format-SectionHeader -Title "[$stepIndex/$totalSteps] Winget 升级")
      if (-not $winget) {
        $wingetStatus = 'skipped'
        & $emitStatus '  [-] 未检测到 Winget，已跳过'
      } else {
        # Best-effort pin visibility (never fails the run, no raw table leakage)
        $wingetPins = [System.Collections.Generic.List[string]]::new()
        try {
          $null = & $invokeParsed $winget @('pin', 'list', '--disable-interactivity') 30 {
            param($line)
            $txt = Strip-AnsiAndCollapseCr -Line $line
            if (-not $txt) { return $false }
            if ($txt -match '^(?:名称\s+ID|Name\s+Id|-{3,}|没有配置|No pins)') {
              return $false
            }
            if ($txt -match '^.+?\s+([A-Za-z0-9][A-Za-z0-9._-]+\.[A-Za-z0-9._-]+)\s+(\S+)\s+\S+\s+(\S+)\s*$') {
              $pinId = $Matches[1]
              $pinVer = $Matches[2]
              $wingetPins.Add("$pinId ($pinVer)")
            }
            return $false
          } $null $null
          if ($wingetPins.Count -gt 0) {
            & $emitStatus ("  [i] 已锁定  " + ($wingetPins -join ', '))
          }
        } catch {}

        if ($resolvedMode -eq 'check') {
          $wgRes = & $invokeParsed $winget @('upgrade', '--accept-source-agreements', '--disable-interactivity') 120 {
            param($line)
            $txt = Format-PackageUpgradeLine -Line $line
            if ($txt) {
              & $emitStatus ("  " + $txt)
              return $true
            }
            return $false
          } $null {
            param($elapsed)
            & $emitStatus ("      · 正在检查 Winget 可升级软件… " + (Format-DurationText $elapsed))
          }
          if ($wgRes.TimedOut) {
            $wingetStatus = 'failed'
            & $emitStatus '  [✗] Winget 检查超时（120s）'
          } else {
            $cls = Get-WingetExitClassification -ExitCode ([int]$wgRes.ExitCode) -OutputText ($wgRes.OutputLines -join "`n")
            switch ($cls) {
              'ok' { $wingetStatus = 'checked' }
              'up_to_date' { $wingetStatus = 'up-to-date' }
              'partial_failure' { $wingetStatus = 'partial-failed' }
              default { $wingetStatus = 'failed' }
            }
          }
        } else {
          $wg = @{
            InPackages      = $false
            ActiveIdx       = ''
            ActiveName      = ''
            ActiveId        = ''
            ActiveVer       = ''
            Phase           = '准备中'
            PhaseStartUtc   = [DateTime]::UtcNow
            LastPct         = -1
            LastProgressUtc = [DateTime]::MinValue
            UnknownCount    = 0
            ErrorLines      = [System.Collections.Generic.List[string]]::new()
          }
          $wgArgs = @(
            'upgrade',
            '--all',
            '--silent',
            '--accept-source-agreements',
            '--accept-package-agreements',
            '--disable-interactivity'
          )
          $wgRes = & $invokeParsed $winget $wgArgs 1200 {
            param($line)
            $prog = Parse-UpgradeProgressLine -Line $line
            if ($prog) {
              if ($wg.ActiveName -or $wg.InPackages) {
                $now = [DateTime]::UtcNow
                $pctDelta = [Math]::Abs($prog.Percent - $wg.LastPct)
                $secDelta = ($now - $wg.LastProgressUtc).TotalSeconds
                $shouldEmit = ($wg.LastPct -lt 0) -or ($prog.Percent -eq 100 -and $wg.LastPct -ne 100) -or ($pctDelta -ge 20) -or ($secDelta -ge 3 -and $prog.Percent -ne $wg.LastPct)
                if ($shouldEmit) {
                  $wg.LastPct = $prog.Percent
                  $wg.LastProgressUtc = $now
                  $wg.Phase = '下载中'
                  $bar = Format-AsciiProgressBar -Percent $prog.Percent -Detail $prog.Detail
                  & $emitStatus ("      · 下载中 $bar")
                  return $true
                }
              }
              return $false
            }

            $txt = Strip-AnsiAndCollapseCr -Line $line
            if (-not $txt) { return $false }

            if ($txt -match '^(?:正在下载|Downloading)\s+https?://') {
              $wg.Phase = '下载中'
              $wg.PhaseStartUtc = [DateTime]::UtcNow
              $wg.LastPct = -1
              $wg.LastProgressUtc = [DateTime]::MinValue
              & $emitStatus '      · 下载中…'
              return $true
            }

            # Suppress Winget license/hash boilerplate
            if ($txt -match '^(此应用程序由其所有者授权给你|Microsoft 对第三方程序包概不负责|This application is licensed to you by its owner|Microsoft is not responsible for|已成功验证安装程序哈希|Successfully verified installer hash)') {
              return $false
            }

            if ($txt -match '^(\d+)\s*(?:升级可用|upgrades available)') {
              & $emitStatus "  [i] 发现 $($Matches[1]) 个可用升级"
              return $true
            }
            if ($txt -match '^(\d+)\s*(?:程序包的版本号无法确定|package\(s\) have version numbers)') {
              $wg.UnknownCount = [int]$Matches[1]
              & $emitStatus "  [i] 另有 $($wg.UnknownCount) 个软件未识别版本号，已按策略跳过"
              return $true
            }

            if ($txt -match '^\((\d+/\d+)\)\s+(?:已找到|Found)\s+(.+?)\s+\[([^\]]+)\]\s+(?:版本|Version)\s+(\S+)') {
              $wg.InPackages = $true
              $wg.ActiveIdx = $Matches[1]
              $wg.ActiveName = $Matches[2].Trim()
              $wg.ActiveId = $Matches[3].Trim()
              $wg.ActiveVer = $Matches[4].Trim()
              $wg.Phase = '准备中'
              $wg.PhaseStartUtc = [DateTime]::UtcNow
              $wg.LastPct = -1
              $wg.LastProgressUtc = [DateTime]::MinValue
              & $emitStatus ("  ($($wg.ActiveIdx)) $($wg.ActiveName)  $($wg.ActiveVer)")
              return $true
            }
            if ($txt -match '^(?:已找到|Found)\s+(.+?)\s+\[([^\]]+)\]\s+(?:版本|Version)\s+(\S+)') {
              $wg.InPackages = $true
              $wg.ActiveIdx = ''
              $wg.ActiveName = $Matches[1].Trim()
              $wg.ActiveId = $Matches[2].Trim()
              $wg.ActiveVer = $Matches[3].Trim()
              $wg.Phase = '准备中'
              $wg.PhaseStartUtc = [DateTime]::UtcNow
              $wg.LastPct = -1
              $wg.LastProgressUtc = [DateTime]::MinValue
              & $emitStatus ("  ▸ $($wg.ActiveName)  $($wg.ActiveVer)")
              return $true
            }

            if ($txt -match '^(?:正在启动程序包卸载|Starting package uninstall)') {
              $wg.Phase = '卸载旧版中'
              $wg.PhaseStartUtc = [DateTime]::UtcNow
              & $emitStatus '      · 卸载旧版中…'
              return $true
            }
            if ($txt -match '^(?:正在启动程序包安装|Starting package install)') {
              $wg.Phase = '安装中'
              $wg.PhaseStartUtc = [DateTime]::UtcNow
              & $emitStatus '      · 安装中…'
              return $true
            }
            if ($txt -match '^(?:已成功安装|Successfully installed)') {
              $wingetUpdated.Add(@{ Id = $wg.ActiveId; Name = $wg.ActiveName; Version = $wg.ActiveVer })
              & $emitStatus '      [✓] 已安装'
              return $true
            }
            if ($txt -match '(?:卸载失败，退出代码为|Uninstall failed with exit code):\s*(\S+)') {
              $code = $Matches[1]
              $hint = Get-UpgradeErrorHint -Code $code
              $reason = "卸载失败 $code"
              $wingetFailed.Add(@{ Id = $wg.ActiveId; Name = $wg.ActiveName; Reason = $reason })
              $suffix = if ($hint) { " — $hint" } else { '' }
              & $emitStatus ("      [✗] $reason$suffix")
              return $true
            }
            if ($txt -match '(?:安装失败，退出代码为|Installer failed with exit code):\s*(\S+)') {
              $code = $Matches[1]
              $hint = Get-UpgradeErrorHint -Code $code
              $reason = "安装失败 $code"
              $wingetFailed.Add(@{ Id = $wg.ActiveId; Name = $wg.ActiveName; Reason = $reason })
              $suffix = if ($hint) { " — $hint" } else { '' }
              & $emitStatus ("      [✗] $reason$suffix")
              return $true
            }
            if ($txt -match '(?:参见日志|see the log|log file|日志位于|Installer log)' -or $txt -match '[A-Za-z]:\\[^\s"]+\.log\b') {
              $wg.ErrorLines.Add($txt)
              & $emitStatus ("      · 详情: $txt")
              return $true
            }
            if ($txt -match '找不到可用的升级|No applicable update found|No installed package found matching input criteria') {
              & $emitStatus '  [✓] 所有软件已是最新版本'
              return $true
            }
            # Suppress pre-upgrade table headers/separators/rows before first package header
            if (-not $wg.InPackages) {
              return $false
            }
            if ($txt -match '失败|错误|无法|拒绝访问|不匹配|failed|error|cannot|denied|mismatch|hash|timeout|cancelled|canceled|aborted|0x8[aA]15') {
              $wg.ErrorLines.Add($txt)
              & $emitStatus ("      [!] $txt")
              return $true
            }
            return $false
          } {
            param($errLine)
            $txt = Strip-AnsiAndCollapseCr -Line $errLine
            if (-not $txt) { return $false }
            $wg.ErrorLines.Add($txt)
            & $emitStatus ("      [!] $txt")
            return $true
          } {
            param($elapsed)
            $phaseElapsed = [int][Math]::Floor(([DateTime]::UtcNow - $wg.PhaseStartUtc).TotalSeconds)
            $pctNote = if ($wg.Phase -eq '下载中' -and $wg.LastPct -ge 0) { " $($wg.LastPct)%" } else { '' }
            & $emitStatus ("      · $($wg.Phase)$pctNote… " + (Format-DurationText $phaseElapsed))
          }

          if ($wgRes.TimedOut) {
            $wingetStatus = 'failed'
            & $emitStatus '  [✗] Winget 升级超时（1200s）'
          } else {
            $cls = Get-WingetExitClassification -ExitCode ([int]$wgRes.ExitCode) -OutputText ($wgRes.OutputLines -join "`n")
            switch ($cls) {
              'ok' { $wingetStatus = 'updated' }
              'up_to_date' { $wingetStatus = 'up-to-date' }
              'partial_failure' {
                $wingetStatus = 'partial-failed'
                if ($wingetFailed.Count -eq 0) {
                  $hint = Get-UpgradeErrorHint -Code "$($wgRes.ExitCode)"
                  $suffix = if ($hint) { " — $hint" } else { '' }
                  & $emitStatus ("  [!] Winget 部分包升级失败（exit $($wgRes.ExitCode)）$suffix")
                  $tail = @($wg.ErrorLines | Select-Object -Last 5)
                  foreach ($el in $tail) {
                    & $emitStatus ("      · $el")
                  }
                }
              }
              default {
                $wingetStatus = 'failed'
                $hint = Get-UpgradeErrorHint -Code "$($wgRes.ExitCode)"
                $suffix = if ($hint) { " — $hint" } else { '' }
                & $emitStatus ("  [✗] Winget 升级失败（exit $($wgRes.ExitCode)）$suffix")
                if ($wingetFailed.Count -eq 0) {
                  $tail = @($wg.ErrorLines | Select-Object -Last 5)
                  if ($tail.Count -eq 0) {
                    $tail = @($wgRes.OutputLines | ForEach-Object { Strip-AnsiAndCollapseCr -Line $_ } | Where-Object { $_ } | Select-Object -Last 5)
                  }
                  foreach ($el in $tail) {
                    & $emitStatus ("      · $el")
                  }
                }
              }
            }
          }

          # Non-elevated msiexec /quiet cannot show UAC prompts and exits 1603 on per-machine MSIs.
          # Retry those packages once without --silent / --disable-interactivity so UAC can appear.
          if ($RetryMsi1603Interactive -and -not $isElevated -and $wingetFailed.Count -gt 0) {
            $msiCandidates = @($wingetFailed | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_.Id) -and ([string]$_.Reason) -match '\b1603\b' })
            foreach ($entry in $msiCandidates) {
              & $emitStatus ("      · 检测到系统级 MSI 静默提权受限 (1603)，正在以非静默方式重试 $($entry.Id)（可能弹出 UAC）…")
              $retryArgs = @(
                'upgrade',
                '--id',
                [string]$entry.Id,
                '--exact',
                '--accept-source-agreements',
                '--accept-package-agreements'
              )
              $retryRes = & $invokeParsed $winget $retryArgs 600 {
                param($line)
                $prog = Parse-UpgradeProgressLine -Line $line
                if ($prog) { return $false }
                $txt = Strip-AnsiAndCollapseCr -Line $line
                if (-not $txt) { return $false }
                if ($txt -match '^(?:已成功安装|Successfully installed|正在启动程序包安装|Starting package install|正在启动程序包卸载|Starting package uninstall|失败|错误|无法|拒绝访问|failed|error|denied|1603|1602|1223)') {
                  & $emitStatus ("      · $txt")
                  return $true
                }
                return $false
              } {
                param($errLine)
                $txt = Strip-AnsiAndCollapseCr -Line $errLine
                if ($txt) { & $emitStatus ("      [!] $txt") }
                return $true
              } {
                param($elapsed)
                & $emitStatus ("      · 等待 $($entry.Id) 安装完成… " + (Format-DurationText $elapsed))
              }

              if ($retryRes -and -not $retryRes.TimedOut -and $retryRes.ExitCode -eq 0) {
                $null = $wingetFailed.Remove($entry)
                $wingetUpdated.Add(@{ Id = [string]$entry.Id; Name = [string]$entry.Name; Version = '' })
                & $emitStatus ("      [✓] $($entry.Id) 已通过非静默提权重试安装完成")
              } else {
                $retryExit = if ($retryRes) { $retryRes.ExitCode } else { -1 }
                & $emitStatus ("      [✗] $($entry.Id) 非静默重试仍失败（exit $retryExit）")
              }
            }
            if ($wingetFailed.Count -eq 0 -and $wingetStatus -eq 'partial-failed') {
              $wingetStatus = 'updated'
            }
          }
        }
      }
    }

    # Final summary block
    $elapsedTotal = ([DateTime]::UtcNow - $runStartUtc).TotalSeconds
    $success = switch ($resolvedMode) {
      'scoop'  { $scoopStatus -ne 'failed' }
      'winget' { $wingetStatus -notin @('failed', 'partial-failed') }
      'clean'  { $cleanupStatus -ne 'failed' }
      default  { ($scoopStatus -ne 'failed') -and ($wingetStatus -notin @('failed', 'partial-failed')) }
    }
    $exitCode = if ($success) { 0 } else { 1 }

    $scoopLabel = switch ($scoopStatus) {
      'updated'         { if ($scoopUpdated.Count -gt 0) { "[✓] 已更新 $($scoopUpdated.Count) 项" } else { '[✓] 已完成' } }
      'partial-skipped' { "[-] 已更新 $($scoopUpdated.Count) 项 / 跳过 $($scoopSkipped.Count) 项（进程占用）" }
      'skipped-running' { "[-] $($scoopSkipped.Count) 个因进程占用跳过（0 成功）" }
      'up-to-date'      { '[✓] 已是最新' }
      'checked'         { '[✓] 已检查' }
      'skipped-elevated'{ '[-] 管理员权限下已跳过' }
      'failed'          { "[✗] 失败（$($scoopFailed.Count) 项错误）" }
      default           { '[-] 已跳过' }
    }

    $cleanupLabel = switch ($cleanupStatus) {
      'cleaned'         { if ($cacheFreedSummary) { "[✓] 已清理（$cacheFreedSummary）" } else { '[✓] 已清理' } }
      'warning'         {
        $parts = @()
        if ($cacheFreedSummary) { $parts += "缓存 $cacheFreedSummary" }
        if ($cleanupWarnings.Count -gt 0) { $parts += "$($cleanupWarnings.Count) 个旧版目录被占用" }
        if ($parts.Count -gt 0) { "[!] " + ($parts -join '，') } else { '[!] 部分警告' }
      }
      'skipped-elevated'{ '[-] 管理员权限下已跳过' }
      'failed'          { '[✗] 清理失败' }
      default           { '[-] 已跳过' }
    }

    $wingetLabel = switch ($wingetStatus) {
      'updated'         { if ($wingetUpdated.Count -gt 0) { "[✓] 已安装 $($wingetUpdated.Count) 项" } else { '[✓] 已完成' } }
      'up-to-date'      { '[✓] 已是最新' }
      'checked'         { '[✓] 已检查' }
      'partial-failed'  {
        if ($wingetUpdated.Count -gt 0 -or $wingetFailed.Count -gt 0) {
          "[!] $($wingetUpdated.Count) 成功 / $($wingetFailed.Count) 失败"
        } else {
          '[!] 部分包升级失败'
        }
      }
      'failed'          { '[✗] 失败' }
      default           { '[-] 已跳过' }
    }

    & $emitStatus ''
    & $emitStatus (Format-SectionHeader -Title ("升级汇总 (" + (Format-DurationText $elapsedTotal) + ")"))
    if ($runScoopStage)   { & $emitStatus ("  " + (Format-DisplayPadRight 'Scoop' 8) + ": $scoopLabel") }
    if ($runCleanupStage) { & $emitStatus ("  " + (Format-DisplayPadRight '清理' 8) + ": $cleanupLabel") }
    if ($runWingetStage)  { & $emitStatus ("  " + (Format-DisplayPadRight 'Winget' 8) + ": $wingetLabel") }

    $failEntries = [System.Collections.Generic.List[string]]::new()
    foreach ($f in $scoopFailed)  { $failEntries.Add("$($f.Name) ($($f.Reason))") }
    foreach ($f in $wingetFailed) {
      $key = if ($f.Id) { $f.Id } else { $f.Name }
      $failEntries.Add("$key ($($f.Reason))")
    }
    if ($failEntries.Count -gt 0) {
      & $emitStatus ("  " + (Format-DisplayPadRight '失败项' 8) + ": " + ($failEntries -join ', '))
    }
    if ($scoopSkipped.Count -gt 0) {
      $skipEntries = @($scoopSkipped | ForEach-Object { "$($_.Name) ($($_.Process))" })
      & $emitStatus ("  " + (Format-DisplayPadRight '跳过项' 8) + ": " + ($skipEntries -join ', '))
    }
    if (-not [string]::IsNullOrWhiteSpace($LogFilePath)) {
      & $emitStatus ("  " + (Format-DisplayPadRight '日志' 8) + ": $LogFilePath")
    }
    & $emitStatus $ruleLine

    $summaryParts = @("mode=$resolvedMode")
    if ($runScoopStage)   { $summaryParts += "scoop=$scoopStatus" }
    if ($runCleanupStage) { $summaryParts += "cleanup=$cleanupStatus" }
    if ($runWingetStage)  { $summaryParts += "winget=$wingetStatus" }
    if ($cacheFreedSummary) { $summaryParts += "freed=$cacheFreedSummary" }
    $summary = $summaryParts -join ' | '
    & $emitLog "Finished package upgrade success=$success $summary"

    return @{
      Success           = [bool]$success
      ExitCode          = $exitCode
      Mode              = $resolvedMode
      ScoopStatus       = $scoopStatus
      CleanupStatus     = $cleanupStatus
      WingetStatus      = $wingetStatus
      ScoopUpdated      = @($scoopUpdated)
      ScoopSkipped      = @($scoopSkipped)
      ScoopFailed       = @($scoopFailed)
      CleanupWarnings   = @($cleanupWarnings)
      CacheFreedSummary = $cacheFreedSummary
      WingetUpdated     = @($wingetUpdated)
      WingetFailed      = @($wingetFailed)
      ElapsedSeconds    = [math]::Round($elapsedTotal, 2)
      Summary           = $summary
    }
  } finally {
    if ($hasHandle -and $mutex) {
      try { $mutex.ReleaseMutex() } catch {}
    }
    if ($mutex) {
      $mutex.Dispose()
    }
  }
}
