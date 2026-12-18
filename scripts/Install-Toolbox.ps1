# Install-Toolbox.ps1 - Secure task installer for Lat3ncy Toolbox (.NET 10)
# Must be run from an Administrator PowerShell prompt (Windows requires elevation
# to register AtLogOn triggers and remove elevated/AtLogOn legacy Theme-* tasks).
# Note: Lat3ncyToolbox-Watchdog itself is still registered with RunLevel Limited.
#
# 1. Registers Lat3ncyToolbox-Watchdog -> out\toolbox-bg.exe watchdog (0 VBS shims, real exit codes)
# 2. Removes obsolete 5 Theme-* scheduled tasks (now handled in-process by ThemeHostedService in ImeHudWinUi)
# 3. With -InstallElevatedPowerPolicy: stages PowerPolicyHost.exe into
#    %ProgramFiles%\Lat3ncyToolbox\PowerPolicy\ (admin-only write ACL) to permanently eliminate S01 UAC bypass.
param(
    [switch]$InstallElevatedPowerPolicy,
    [switch]$KeepLegacyThemeTasks
)

$ErrorActionPreference = 'Stop'

$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Install-Toolbox.ps1 must be run from an Administrator PowerShell prompt (registering AtLogOn tasks and removing Theme-Apply-Now/Theme-Apply-Cursors require elevation)."
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $repoRoot 'out'
$bgExe = Join-Path $outDir 'toolbox-bg.exe'
$userAccount = "$env:USERDOMAIN\$env:USERNAME"

if (-not (Test-Path -LiteralPath $bgExe -PathType Leaf)) {
    throw "Missing $bgExe. Run .\scripts\Build-Toolbox.ps1 first."
}

# Ensure out\ and tools\ime-hud-winui\out\ run at Medium IL (not inherited Low IL from repo)
foreach ($binDir in @($outDir, (Join-Path $repoRoot 'tools\ime-hud-winui\out'))) {
    if (Test-Path -LiteralPath $binDir -PathType Container) {
        & icacls.exe $binDir /setintegritylevel '(OI)(CI)M' /T /C /Q 2>$null | Out-Null
    }
}

# 1) Watchdog task (Limited / current user, windowless WinExe, zero VBS)
$watchdogAction = New-ScheduledTaskAction -Execute $bgExe -Argument 'watchdog' -WorkingDirectory $repoRoot
$watchdogLogon = New-ScheduledTaskTrigger -AtLogOn
$watchdogRepeat = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 5) -RepetitionDuration (New-TimeSpan -Days 3650)
$watchdogSettings = New-ScheduledTaskSettingsSet -Hidden -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 10) -MultipleInstances IgnoreNew -StartWhenAvailable
$watchdogPrincipal = New-ScheduledTaskPrincipal -UserId $userAccount -LogonType Interactive -RunLevel Limited
Register-ScheduledTask -TaskName 'Lat3ncyToolbox-Watchdog' -Action $watchdogAction -Trigger @($watchdogLogon, $watchdogRepeat) -Settings $watchdogSettings -Principal $watchdogPrincipal -Description 'Lat3ncy Toolbox .NET 10 Watchdog (windowless)' -Force -ErrorAction Stop | Out-Null
Write-Host "[OK] Registered Lat3ncyToolbox-Watchdog (Limited) -> $bgExe watchdog" -ForegroundColor Green

# 2) Clean up obsolete 5 Theme scheduled tasks (replaced by ThemeHostedService inside ImeHudWinUi)
if (-not $KeepLegacyThemeTasks) {
    foreach ($legacy in @('Theme-Light', 'Theme-Dark', 'Theme-Schedule-Update', 'Theme-Apply-Now', 'Theme-Apply-Cursors')) {
        $existing = Get-ScheduledTask -TaskName $legacy -ErrorAction SilentlyContinue
        if ($existing) {
            Unregister-ScheduledTask -TaskName $legacy -Confirm:$false -ErrorAction Stop
            Write-Host "[OK] Removed obsolete task: $legacy" -ForegroundColor Yellow
        }
    }
}

# 3) Elevated PowerPolicyHost staged in admin-protected %ProgramFiles%
if ($InstallElevatedPowerPolicy) {
    $powerBuildDir = Join-Path $outDir 'power-policy'
    $powerExeSrc = Join-Path $powerBuildDir 'PowerPolicyHost.exe'
    if (-not (Test-Path -LiteralPath $powerExeSrc -PathType Leaf)) {
        throw "Missing $powerExeSrc. Run .\scripts\Build-Toolbox.ps1 first."
    }

    $stageDir = Join-Path $env:ProgramFiles 'Lat3ncyToolbox\PowerPolicy'
    New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

    # Stop running PowerPolicy before updating staged binaries
    Stop-ScheduledTask -TaskName 'PowerPolicy' -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500

    Copy-Item -Path (Join-Path $powerBuildDir '*') -Destination $stageDir -Recurse -Force
    $cfgSrc = Join-Path $repoRoot 'tools\power-policy\config.toml'
    if (Test-Path -LiteralPath $cfgSrc -PathType Leaf) {
        Copy-Item -LiteralPath $cfgSrc -Destination (Join-Path $stageDir 'config.toml') -Force
    }

    # Harden ACL: Administrators/SYSTEM full control, Users read+execute only (no user write)
    & icacls.exe $stageDir /inheritance:r /grant:r 'SYSTEM:(OI)(CI)F' 'Administrators:(OI)(CI)F' 'Users:(OI)(CI)RX' | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "icacls failed with exit code $LASTEXITCODE on $stageDir"
    }

    $stagedExe = Join-Path $stageDir 'PowerPolicyHost.exe'
    $ppAction = New-ScheduledTaskAction -Execute $stagedExe -Argument "--repo `"$repoRoot`"" -WorkingDirectory $stageDir
    $ppTrigger = New-ScheduledTaskTrigger -AtLogOn
    $ppSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
    $ppPrincipal = New-ScheduledTaskPrincipal -UserId $userAccount -LogonType Interactive -RunLevel Highest
    Register-ScheduledTask -TaskName 'PowerPolicy' -Action $ppAction -Trigger $ppTrigger -Settings $ppSettings -Principal $ppPrincipal -Description 'Lat3ncy Toolbox Elevated PowerPolicyHost (ProgramFiles isolated)' -Force -ErrorAction Stop | Out-Null
    Start-ScheduledTask -TaskName 'PowerPolicy' -ErrorAction Stop
    Write-Host "[OK] Staged & registered elevated PowerPolicy -> $stagedExe" -ForegroundColor Green
}

# 4) Enable repo-local git post-merge hook so `git pull` auto-rebuilds when C# sources change
$hooksDir = Join-Path $repoRoot '.githooks'
if ((Test-Path -LiteralPath $hooksDir -PathType Container) -and (Get-Command git.exe -ErrorAction SilentlyContinue)) {
    & git.exe -C $repoRoot config core.hooksPath .githooks 2>$null
    if ($LASTEXITCODE -eq 0) {
        Write-Host "[OK] Enabled git core.hooksPath = .githooks (auto-deploy on C# pull)" -ForegroundColor Green
    }
}
