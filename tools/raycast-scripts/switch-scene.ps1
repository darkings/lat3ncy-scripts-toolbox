#!/usr/bin/env pwsh

# @raycast.schemaVersion 1
# @raycast.title Switch Toolbox Scene
# @raycast.mode silent
# @raycast.platform windows
# @raycast.packageName Lat3ncy Toolbox
# @raycast.description Switch Lat3ncy Toolbox scene profile (Work / Presentation / Gaming / Restore)
# @raycast.icon 🎭
# @raycast.argument1 { "type": "dropdown", "placeholder": "Scene", "data": [{"title": "Work (工作)", "value": "work"}, {"title": "Presentation (演示)", "value": "presentation"}, {"title": "Gaming (游戏)", "value": "gaming"}, {"title": "Restore (恢复切换前)", "value": "restore"}] }

param(
  [Parameter(Position = 0)]
  [ValidateSet('work', 'presentation', 'gaming', 'restore')]
  [string]$Scene = 'work'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_lib\settings.ps1')
if(-not(Test-ToolboxRaycastCommandEnabled -Command 'switch-scene')){exit 0}
. (Join-Path $PSScriptRoot '_lib\notify.ps1')

trap {
  $cmdName = if ($MyInvocation.MyCommand.Name) { $MyInvocation.MyCommand.Name } else { 'switch-scene.ps1' }
  Show-ToolboxFailureToast -Title "× $cmdName 执行失败" -Message $_.Exception.Message | Out-Null
  exit 1
}

$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$nativeCli = Join-Path $repoRoot 'out\toolbox-cli.exe'
if (-not (Test-Path -LiteralPath $nativeCli -PathType Leaf)) {
  throw "找不到原生 CLI: $nativeCli，请先运行 scripts\Build-Toolbox.ps1"
}

$cliArgs = if ($Scene -eq 'restore') {
  @('scene', 'restore', '--repo', $repoRoot)
} else {
  @('scene', 'apply', $Scene, '--repo', $repoRoot)
}

$raw = & $nativeCli @cliArgs
if ($LASTEXITCODE -ne 0) {
  throw "toolbox-cli scene 返回退出码 $LASTEXITCODE"
}

$jsonText = ($raw -join "`n").Trim()
$result = $null
if ($jsonText) {
  try { $result = $jsonText | ConvertFrom-Json } catch { }
}

if ($result -and $result.status -ne 'ok') {
  $msg = if ($result.message) { [string]$result.message } else { '场景切换失败' }
  throw $msg
}

$labels = @{
  'work'         = '工作模式 (Work)'
  'presentation' = '演示模式 (Presentation)'
  'gaming'       = '游戏模式 (Gaming)'
  'restore'      = '已恢复切换前状态'
}
$label = if ($labels.ContainsKey($Scene)) { $labels[$Scene] } else { $Scene }
Show-ToolboxSuccessToast -Title "场景已切换" -Message $label | Out-Null
exit 0
