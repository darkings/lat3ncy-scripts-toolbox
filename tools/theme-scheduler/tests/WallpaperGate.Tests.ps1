# Per-side wallpaper rotation gate; no desktop writes, real production helper.
$ErrorActionPreference='Stop'
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'ThemeUtils.ps1')
function Assert($Value,$Label){if(-not $Value){throw "FAIL: $Label"}}

$cases=@(
    @{Light=$false;Dark=$false;ExpectLight=$false;ExpectDark=$false;Label='both off never rotates'},
    @{Light=$true; Dark=$false;ExpectLight=$true; ExpectDark=$false;Label='light only rotates on light'},
    @{Light=$false;Dark=$true; ExpectLight=$false;ExpectDark=$true; Label='dark only rotates on dark'},
    @{Light=$true; Dark=$true; ExpectLight=$true; ExpectDark=$true; Label='both on rotates per side'}
)
foreach($case in $cases){
    $config=@{wallpaper=@{enabled=$true;on_light_switch=$case.Light;on_dark_switch=$case.Dark}}
    Assert ((Test-WallpaperRotationEnabled -Config $config -Mode 'light') -eq $case.ExpectLight) $case.Label
    Assert ((Test-WallpaperRotationEnabled -Config $config -Mode 'dark') -eq $case.ExpectDark) ($case.Label+' (dark)')
}
$disabled=@{wallpaper=@{enabled=$false;on_light_switch=$true;on_dark_switch=$true}}
Assert (-not (Test-WallpaperRotationEnabled -Config $disabled -Mode 'light')) 'master switch off disables light rotation'
Assert (-not (Test-WallpaperRotationEnabled -Config $disabled -Mode 'dark')) 'master switch off disables dark rotation'
[Console]::Out.WriteLine('PASS: per-side wallpaper rotation gate')
