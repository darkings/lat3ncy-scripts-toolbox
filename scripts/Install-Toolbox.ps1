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
    [switch]$InstallNativeRgbAmbient,
    [switch]$SyncPowerPolicyOnly,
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
$userAccount = [Security.Principal.WindowsIdentity]::GetCurrent().Name
if ([string]::IsNullOrWhiteSpace($userAccount)) { $userAccount = "$env:USERDOMAIN\$env:USERNAME" }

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
if (-not $SyncPowerPolicyOnly) {
    $watchdogAction = New-ScheduledTaskAction -Execute $bgExe -Argument 'watchdog' -WorkingDirectory $repoRoot
    $watchdogLogon = New-ScheduledTaskTrigger -AtLogOn
    $watchdogRepeat = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 5) -RepetitionDuration (New-TimeSpan -Days 3650)
    $watchdogSettings = New-ScheduledTaskSettingsSet -Hidden -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 10) -MultipleInstances IgnoreNew -StartWhenAvailable
    $watchdogPrincipal = New-ScheduledTaskPrincipal -UserId $userAccount -LogonType Interactive -RunLevel Limited
    Register-ScheduledTask -TaskName 'Lat3ncyToolbox-Watchdog' -Action $watchdogAction -Trigger @($watchdogLogon, $watchdogRepeat) -Settings $watchdogSettings -Principal $watchdogPrincipal -Description 'Lat3ncy Toolbox .NET 10 Watchdog (windowless)' -Force -ErrorAction Stop | Out-Null
    Write-Host "[OK] Registered Lat3ncyToolbox-Watchdog (Limited) -> $bgExe watchdog" -ForegroundColor Green
}

# 2) Clean up obsolete 5 Theme scheduled tasks (replaced by ThemeHostedService inside ImeHudWinUi)
if (-not $KeepLegacyThemeTasks -and -not $SyncPowerPolicyOnly) {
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

    # Stop running PowerPolicyHost gracefully first, wait for exit, then force-stop if still holding DLL handles
    $localAppDataDir = Join-Path $env:LOCALAPPDATA 'lat3ncy-toolbox'
    $stopFile = Join-Path $localAppDataDir 'power-policy.stop'
    try {
        New-Item -ItemType Directory -Path $localAppDataDir -Force | Out-Null
        [System.IO.File]::WriteAllText($stopFile, 'stop', [System.Text.Encoding]::UTF8)
    } catch {}

    Stop-ScheduledTask -TaskName 'PowerPolicy' -ErrorAction SilentlyContinue

    $remaining = @()
    for ($i = 0; $i -lt 25; $i++) {
        $remaining = @(Get-Process -Name 'PowerPolicyHost' -ErrorAction SilentlyContinue)
        if ($remaining.Count -eq 0) { break }
        Start-Sleep -Milliseconds 200
    }

    if ($remaining.Count -gt 0) {
        foreach ($proc in $remaining) {
            Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        }
        for ($i = 0; $i -lt 15; $i++) {
            $remaining = @(Get-Process -Name 'PowerPolicyHost' -ErrorAction SilentlyContinue)
            if ($remaining.Count -eq 0) { break }
            Start-Sleep -Milliseconds 200
        }
    }

    if ($remaining.Count -gt 0) {
        $pids = ($remaining | ForEach-Object { $_.Id }) -join ', '
        throw "PowerPolicyHost is still running (PID: $pids); cannot overwrite files in $stageDir."
    }

    Remove-Item -LiteralPath $stopFile -Force -ErrorAction SilentlyContinue

    # Clean stale assemblies (e.g. old Toolbox.Core.dll after decoupling) while keeping config.toml
    $sourceNames = @(Get-ChildItem -LiteralPath $powerBuildDir -File | ForEach-Object { $_.Name.ToLowerInvariant() })
    foreach ($existingFile in @(Get-ChildItem -LiteralPath $stageDir -File -ErrorAction SilentlyContinue)) {
        if ($existingFile.Name -ieq 'config.toml') { continue }
        if ($existingFile.Extension -in @('.dll', '.exe', '.json', '.pdb') -and ($existingFile.Name.ToLowerInvariant() -notin $sourceNames)) {
            Remove-Item -LiteralPath $existingFile.FullName -Force -ErrorAction SilentlyContinue
        }
    }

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
    if ($SyncPowerPolicyOnly) {
        $existingPp = Get-ScheduledTask -TaskName 'PowerPolicy' -ErrorAction SilentlyContinue
        $existingUser = if ($existingPp -and $existingPp.Principal) { [string]$existingPp.Principal.UserId } else { '' }
        $hasValidUser = -not [string]::IsNullOrWhiteSpace($existingUser) -and ($existingUser -notmatch '(^|\\)SYSTEM$')
        if ($hasValidUser -and $existingPp.Actions -and ($existingPp.Actions[0].Execute -ieq $stagedExe)) {
            Start-ScheduledTask -TaskName 'PowerPolicy' -ErrorAction Stop
            Write-Host "[OK] Synced elevated PowerPolicy binaries (preserved existing principal) -> $stagedExe" -ForegroundColor Green
        } else {
            $targetUser = if ($hasValidUser) { $existingUser } else { '' }
            if ([string]::IsNullOrWhiteSpace($targetUser)) {
                $wdTask = Get-ScheduledTask -TaskName 'Lat3ncyToolbox-Watchdog' -ErrorAction SilentlyContinue
                $wdUser = if ($wdTask -and $wdTask.Principal) { [string]$wdTask.Principal.UserId } else { '' }
                if (-not [string]::IsNullOrWhiteSpace($wdUser) -and ($wdUser -notmatch '(^|\\)SYSTEM$')) {
                    $targetUser = $wdUser
                } else {
                    $targetUser = $userAccount
                }
            }
            $ppAction = New-ScheduledTaskAction -Execute $stagedExe -Argument "--repo `"$repoRoot`"" -WorkingDirectory $stageDir
            $ppTrigger = New-ScheduledTaskTrigger -AtLogOn
            $ppSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
            $ppPrincipal = New-ScheduledTaskPrincipal -UserId $targetUser -LogonType Interactive -RunLevel Highest
            Register-ScheduledTask -TaskName 'PowerPolicy' -Action $ppAction -Trigger $ppTrigger -Settings $ppSettings -Principal $ppPrincipal -Description 'Lat3ncy Toolbox Elevated PowerPolicyHost (ProgramFiles isolated)' -Force -ErrorAction Stop | Out-Null
            Start-ScheduledTask -TaskName 'PowerPolicy' -ErrorAction Stop
            Write-Host "[OK] Synced & registered elevated PowerPolicy ($targetUser) -> $stagedExe" -ForegroundColor Green
        }
    } else {
        $ppAction = New-ScheduledTaskAction -Execute $stagedExe -Argument "--repo `"$repoRoot`"" -WorkingDirectory $stageDir
        $ppTrigger = New-ScheduledTaskTrigger -AtLogOn
        $ppSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
        $ppPrincipal = New-ScheduledTaskPrincipal -UserId $userAccount -LogonType Interactive -RunLevel Highest
        Register-ScheduledTask -TaskName 'PowerPolicy' -Action $ppAction -Trigger $ppTrigger -Settings $ppSettings -Principal $ppPrincipal -Description 'Lat3ncy Toolbox Elevated PowerPolicyHost (ProgramFiles isolated)' -Force -ErrorAction Stop | Out-Null
        Start-ScheduledTask -TaskName 'PowerPolicy' -ErrorAction Stop
        Write-Host "[OK] Staged & registered elevated PowerPolicy -> $stagedExe" -ForegroundColor Green
    }
}

# 3b) Native C# RGB-Ambient task (Limited / current user, windowless WinExe, zero Python)
if ($InstallNativeRgbAmbient -and -not $SyncPowerPolicyOnly) {
    $rgbAction = New-ScheduledTaskAction -Execute $bgExe -Argument 'rgb-ambient' -WorkingDirectory $repoRoot
    $rgbTrigger = New-ScheduledTaskTrigger -AtLogOn
    $rgbTrigger.Delay = 'PT15S'
    $rgbSettings = New-ScheduledTaskSettingsSet -Hidden -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew -StartWhenAvailable
    $rgbPrincipal = New-ScheduledTaskPrincipal -UserId $userAccount -LogonType Interactive -RunLevel Limited
    Register-ScheduledTask -TaskName 'RGB-Ambient' -Action $rgbAction -Trigger $rgbTrigger -Settings $rgbSettings -Principal $rgbPrincipal -Description 'Lat3ncy Toolbox Native C# RGB Ambient (windowless)' -Force -ErrorAction Stop | Out-Null
    Write-Host "[OK] Registered RGB-Ambient (Native C#, Limited) -> $bgExe rgb-ambient" -ForegroundColor Green
}

# 4) Migrate legacy Startup shortcut (wscript.exe -> Toolbox-Launch.vbs -> powershell.exe flash) to windowless toolbox-bg.exe
if (-not $SyncPowerPolicyOnly) {
    $startupLnk = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Startup\Lat3ncy Toolbox.lnk'
    if (Test-Path -LiteralPath $startupLnk -PathType Leaf) {
        try {
            $shell = New-Object -ComObject WScript.Shell
            $lnk = $shell.CreateShortcut($startupLnk)
            if ($lnk.TargetPath -like '*wscript.exe' -or $lnk.Arguments -like '*Toolbox-Launch.vbs*') {
                $lnk.TargetPath = $bgExe
                $lnk.Arguments = 'start'
                $lnk.WorkingDirectory = $repoRoot
                $lnk.WindowStyle = 7
                $lnk.Save()
                Write-Host "[OK] Migrated Startup shortcut to windowless $bgExe start" -ForegroundColor Green
            }
        } catch {
            Write-Host "[WARN] Could not migrate Startup shortcut: $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }
}

# 5) Enable repo-local git post-merge hook so `git pull` auto-rebuilds when C# sources change
$hooksDir = Join-Path $repoRoot '.githooks'
if (-not $SyncPowerPolicyOnly -and (Test-Path -LiteralPath $hooksDir -PathType Container) -and (Get-Command git.exe -ErrorAction SilentlyContinue)) {
    try {
        & git.exe -C $repoRoot config core.hooksPath .githooks 2>$null
        if ($LASTEXITCODE -eq 0) {
            Write-Host "[OK] Enabled git core.hooksPath = .githooks (auto-deploy on C# pull)" -ForegroundColor Green
        }
    } catch {}
}
