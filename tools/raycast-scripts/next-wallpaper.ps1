#!/usr/bin/env pwsh

# @raycast.schemaVersion 1
# @raycast.title Next Wallpaper
# @raycast.mode silent
# @raycast.platform windows
# @raycast.packageName Lat3ncy Toolbox
# @raycast.description Switch desktop and lock screen to the next image in the wallpaper pool
# @raycast.icon 🖼️

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_lib\settings.ps1')
if (-not (Test-ToolboxRaycastCommandEnabled -Command 'next-wallpaper')) { exit 0 }
. (Join-Path $PSScriptRoot '_lib\notify.ps1')

trap {
  $cmdName = if ($MyInvocation.MyCommand.Name) { $MyInvocation.MyCommand.Name } else { 'Raycast 脚本' }
  Show-ToolboxFailureToast -Title "× $cmdName 执行失败" -Message $_.Exception.Message | Out-Null
  exit 1
}

$repositoryRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$nativeCli = Join-Path $repositoryRoot 'out\toolbox-cli.exe'
if (-not (Test-Path -LiteralPath $nativeCli -PathType Leaf)) {
  throw "找不到原生 CLI: $nativeCli，请先运行 scripts\Build-Toolbox.ps1"
}
& $nativeCli theme next-wallpaper --repo $repositoryRoot | Out-Null
exit $LASTEXITCODE
