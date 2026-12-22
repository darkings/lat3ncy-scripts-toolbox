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
$toolboxCli = Join-Path $repoRoot 'out\toolbox-cli.exe'
if (-not (Test-Path -LiteralPath $toolboxCli -PathType Leaf)) {
  throw "找不到原生 CLI：$toolboxCli，请先运行 Build-Toolbox.ps1。"
}

$resolveArgs = @('rdp', 'resolve')
if (-not [string]::IsNullOrWhiteSpace($ProfileName)) {
  $trimmedName = $ProfileName.Trim().ToLowerInvariant()
  if ($trimmedName -notmatch '^[a-z0-9_-]{1,64}$') {
    throw "无效的 RDP Profile 名称: '$trimmedName'"
  }
  $resolveArgs += $trimmedName
}
$resolveArgs += @('--repo', $repoRoot)

$resolveOut = & $toolboxCli @resolveArgs 2>&1
if ($LASTEXITCODE -ne 0) {
  throw "解析 RDP Profile 失败: $($resolveOut -join ' ')"
}
$resolved = ($resolveOut -join "`n") | ConvertFrom-Json
$selectedKey = [string]$resolved.name
$rdpFile = [string]$resolved.full_path
$profile = @{
  rdp_file                     = [string]$resolved.rdp_file
  title_match                  = [string]$resolved.title_match
  fullscreen                   = [bool]$resolved.fullscreen
  clipboard_consent_timeout_ms = [int]$resolved.clipboard_consent_timeout_ms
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
