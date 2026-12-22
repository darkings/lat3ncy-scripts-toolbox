#!/usr/bin/env pwsh

# @raycast.schemaVersion 1
# @raycast.title Connect RDP Profile
# @raycast.mode silent
# @raycast.platform windows
# @raycast.packageName Lat3ncy Toolbox
# @raycast.description Open a configured RDP profile from resources/rdp/profiles.toml with Win11 clipboard consent and optional fullscreen
# @raycast.icon 🖥️
# @raycast.argument1 { "type": "text", "placeholder": "Profile name (default from profiles.toml)", "optional": true }

param(
  [Parameter(Position = 0)]
  [string]$ProfileName = ''
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_lib\settings.ps1')
if(-not(Test-ToolboxRaycastCommandEnabled -Command 'connect-rdp')){exit 0}
. (Join-Path $PSScriptRoot '_lib\notify.ps1')

trap {
  $cmdName = if ($MyInvocation.MyCommand.Name) { $MyInvocation.MyCommand.Name } else { 'connect-rdp.ps1' }
  Show-ToolboxFailureToast -Title "× $cmdName 执行失败" -Message $_.Exception.Message | Out-Null
  exit 1
}

$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$rdpDir = Join-Path $repoRoot 'resources\rdp'
$profilesToml = Join-Path $rdpDir 'profiles.toml'

function Read-RdpProfiles {
  param([string]$TomlPath)
  $result = @{
    DefaultProfile = ''
    Profiles       = @{}
  }
  if (-not (Test-Path -LiteralPath $TomlPath -PathType Leaf)) {
    return $result
  }
  $currentProfile = $null
  foreach ($rawLine in [System.IO.File]::ReadAllLines($TomlPath, [System.Text.Encoding]::UTF8)) {
    $line = ($rawLine -replace '#.*$', '').Trim()
    if (-not $line) { continue }
    if ($line -match '^\[profiles\.([A-Za-z0-9_-]+)\]$') {
      $currentProfile = $Matches[1].ToLowerInvariant()
      if (-not $result.Profiles.ContainsKey($currentProfile)) {
        $result.Profiles[$currentProfile] = @{
          rdp_file                     = ''
          title_match                  = $currentProfile
          fullscreen                   = $true
          clipboard_consent_timeout_ms = 2000
        }
      }
      continue
    }
    if ($line -match '^\[') {
      $currentProfile = $null
      continue
    }
    if ($line -match '^([A-Za-z0-9_]+)\s*=\s*(.+)$') {
      $key = $Matches[1].Trim()
      $val = $Matches[2].Trim()
      if ($val.Length -ge 2 -and (($val.StartsWith('"') -and $val.EndsWith('"')) -or ($val.StartsWith("'") -and $val.EndsWith("'")))) {
        $val = $val.Substring(1, $val.Length - 2)
      }
      if ($null -eq $currentProfile) {
        if ($key -eq 'default_profile' -and $val) { $result.DefaultProfile = $val.ToLowerInvariant() }
      } else {
        $entry = $result.Profiles[$currentProfile]
        switch ($key) {
          'rdp_file'                     { $entry.rdp_file = $val }
          'title_match'                  { $entry.title_match = $val }
          'fullscreen'                   { $entry.fullscreen = ($val -eq 'true') }
          'clipboard_consent_timeout_ms' {
            $parsed = 2000
            if ([int]::TryParse($val, [ref]$parsed) -and $parsed -ge 0) { $entry.clipboard_consent_timeout_ms = $parsed }
          }
        }
      }
    }
  }
  return $result
}

$cfg = Read-RdpProfiles -TomlPath $profilesToml
$selectedKey = if ([string]::IsNullOrWhiteSpace($ProfileName)) { $cfg.DefaultProfile } else { $ProfileName.Trim().ToLowerInvariant() }
if ([string]::IsNullOrWhiteSpace($selectedKey) -and $cfg.Profiles.Count -gt 0) {
  $selectedKey = ($cfg.Profiles.Keys | Sort-Object | Select-Object -First 1)
}
if ([string]::IsNullOrWhiteSpace($selectedKey)) {
  throw "未配置 RDP Profile，请在 $profilesToml 中添加 [profiles.<name>]"
}
if ($selectedKey -notmatch '^[a-z0-9_-]{1,64}$') {
  throw "无效的 RDP Profile 名称: '$selectedKey'"
}

$profile = $null
if ($cfg.Profiles.ContainsKey($selectedKey)) {
  $profile = $cfg.Profiles[$selectedKey]
} else {
  $fallbackRdp = Join-Path $rdpDir ($selectedKey + '.rdp')
  if (Test-Path -LiteralPath $fallbackRdp -PathType Leaf) {
    $profile = @{
      rdp_file                     = ($selectedKey + '.rdp')
      title_match                  = $selectedKey
      fullscreen                   = $true
      clipboard_consent_timeout_ms = 2000
    }
  } else {
    $available = ($cfg.Profiles.Keys | Sort-Object) -join ', '
    throw "未找到 RDP Profile '$selectedKey'（可用: $available）"
  }
}

$rdpFile = if ([System.IO.Path]::IsPathRooted($profile.rdp_file)) {
  $profile.rdp_file
} else {
  $candidate = Join-Path $rdpDir $profile.rdp_file
  $fullRdpDir = [System.IO.Path]::GetFullPath($rdpDir).TrimEnd([System.IO.Path]::DirectorySeparatorChar)
  $fullCandidate = [System.IO.Path]::GetFullPath($candidate)
  if (-not $fullCandidate.StartsWith($fullRdpDir + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "RDP 配置路径超出允许目录: '$($profile.rdp_file)'"
  }
  $fullCandidate
}

if (-not (Test-Path -LiteralPath $rdpFile -PathType Leaf)) {
  throw "找不到 RDP 配置: $rdpFile"
}

$logFile = Join-Path $env:TEMP ("lat3ncy-connect-rdp-" + $selectedKey + ".log")

function Write-RdpLog {
  param([string]$Message)
  try {
    Add-Content -LiteralPath $logFile `
      -Value ("[{0}] {1}" -f (Get-Date).ToString('HH:mm:ss.fff'), $Message) -Encoding UTF8
  } catch { }
}

$before = @(Get-Process -Name mstsc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
Start-Process mstsc.exe -ArgumentList "`"$rdpFile`""

function Set-RdpClipboardConsent {
  param([int]$TimeoutMs = 2000)
  if ($TimeoutMs -le 0) { return $false }

  try {
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes -ErrorAction Stop
  } catch {
    Write-RdpLog ("UIA load failed: " + $_.Exception.Message)
    return $false
  }

  $deadline = (Get-Date).AddMilliseconds($TimeoutMs)
  $seenTitles = New-Object System.Collections.Generic.List[string]
  while ((Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 250
    $dialog = $null
    try {
      $root = [System.Windows.Automation.AutomationElement]::RootElement
      $cond = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ClassNameProperty, '#32770')
      $dialogs = $root.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
      foreach ($candidate in $dialogs) {
        $title = $candidate.Current.Name
        if ($seenTitles -notcontains $title) {
          $seenTitles.Add($title)
          Write-RdpLog ("dialog title='" + $title + "'")
        }
        if ($title -match '远程桌面|Remote Desktop') { $dialog = $candidate; break }
      }
    } catch {
      continue
    }
    if (-not $dialog) { continue }

    try {
      $checkCond = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::CheckBox)
      $boxes = $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants, $checkCond)
      foreach ($box in $boxes) {
        $label = $box.Current.Name
        if ($label -match '剪贴板|Clipboard') {
          $toggle = $null
          if ($box.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$toggle)) {
            if ($toggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
              $toggle.Toggle()
              Write-RdpLog 'clipboard checkbox toggled ON'
            }
          }
        }
      }

      $buttonCond = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Button)
      $buttons = $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants, $buttonCond)
      foreach ($button in $buttons) {
        $label = $button.Current.Name
        if ($label -match '^连接|^Connect') {
          $invoke = $null
          if ($button.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$invoke)) {
            $invoke.Invoke()
            Write-RdpLog 'connect clicked'
            return $true
          }
        }
      }
    } catch {
      Write-RdpLog ("dialog handling failed: " + $_.Exception.Message)
    }
  }
  return $false
}

$consentHandled = Set-RdpClipboardConsent -TimeoutMs ([int]$profile.clipboard_consent_timeout_ms)
Write-RdpLog ("profile=" + $selectedKey + " consentHandled=" + $consentHandled)

if (-not $profile.fullscreen) {
  exit 0
}

$deadline = (Get-Date).AddSeconds(30)
$target = $null
while ((Get-Date) -lt $deadline) {
  Start-Sleep -Milliseconds 500
  $target = Get-Process -Name mstsc -ErrorAction SilentlyContinue |
    Where-Object { $_.Id -notin $before -and $_.MainWindowHandle -ne 0 } |
    Select-Object -First 1
  if ($target) { break }
}

if (-not $target) {
  throw 'RDP 窗口未在 30 秒内就绪'
}

$titleMatch = if ($profile.title_match) { [regex]::Escape([string]$profile.title_match) } else { '' }
$firstRenderDone = $false
$connectDeadline = (Get-Date).AddSeconds(60)
while ((Get-Date) -lt $connectDeadline) {
  Start-Sleep -Milliseconds 250
  $live = Get-Process -Id $target.Id -ErrorAction SilentlyContinue
  if (-not $live) { break }
  $title = $live.MainWindowTitle
  if ($titleMatch -and $title -match $titleMatch) { $firstRenderDone = $true; break }
  if ($title -and $title -notmatch '远程桌面连接|Remote Desktop Connection') { $firstRenderDone = $true; break }
}
$finalTitle = (Get-Process -Id $target.Id -ErrorAction SilentlyContinue).MainWindowTitle
Write-RdpLog ("session-title='" + $finalTitle + "' firstRenderDone=" + $firstRenderDone)

if ($firstRenderDone) { Start-Sleep -Milliseconds 400 } else { Start-Sleep -Milliseconds 800 }

Add-Type @"
using System;
using System.Runtime.InteropServices;
public class RdpFullscreen {
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
  [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool attach);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
  [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
  public const byte VK_CONTROL = 0x11;
  public const byte VK_MENU = 0x12;
  public const byte VK_CANCEL = 0x03;
  public const uint KEYEVENTF_KEYUP = 0x0002;
  public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
}
"@

$target = Get-Process -Id $target.Id -ErrorAction SilentlyContinue
if ($target -and $target.MainWindowHandle -ne 0) {
  $hwnd = $target.MainWindowHandle
  $myThread = [RdpFullscreen]::GetCurrentThreadId()
  $targetThread = [RdpFullscreen]::GetWindowThreadProcessId($hwnd, [IntPtr]::Zero)
  [RdpFullscreen]::AttachThreadInput($myThread, $targetThread, $true) | Out-Null
  [RdpFullscreen]::BringWindowToTop($hwnd) | Out-Null
  [RdpFullscreen]::SetForegroundWindow($hwnd) | Out-Null
  [RdpFullscreen]::AttachThreadInput($myThread, $targetThread, $false) | Out-Null
  Start-Sleep -Milliseconds 1000

  [RdpFullscreen]::keybd_event([RdpFullscreen]::VK_CONTROL, 0, 0, [UIntPtr]::Zero)
  [RdpFullscreen]::keybd_event([RdpFullscreen]::VK_MENU, 0, 0, [UIntPtr]::Zero)
  [RdpFullscreen]::keybd_event([RdpFullscreen]::VK_CANCEL, 0, [RdpFullscreen]::KEYEVENTF_EXTENDEDKEY, [UIntPtr]::Zero)
  [RdpFullscreen]::keybd_event([RdpFullscreen]::VK_CANCEL, 0, [RdpFullscreen]::KEYEVENTF_EXTENDEDKEY -bor [RdpFullscreen]::KEYEVENTF_KEYUP, [UIntPtr]::Zero)
  [RdpFullscreen]::keybd_event([RdpFullscreen]::VK_MENU, 0, [RdpFullscreen]::KEYEVENTF_KEYUP, [UIntPtr]::Zero)
  [RdpFullscreen]::keybd_event([RdpFullscreen]::VK_CONTROL, 0, [RdpFullscreen]::KEYEVENTF_KEYUP, [UIntPtr]::Zero)
}
