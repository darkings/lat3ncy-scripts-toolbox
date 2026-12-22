# Build-Toolbox.ps1 - Unified .NET 10 build, test, and publish script for Toolbox.sln
# Publishes toolbox-cli.exe, toolbox-bg.exe, CursorSizeHost.exe, and PowerPolicyHost.exe to .\out\
param(
    [ValidateSet('Release', 'Debug')][string]$Configuration = 'Release',
    [switch]$SkipTests,
    [switch]$IncludeWinUi,
    [switch]$DeployWinUi
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch {}
$repoRoot = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $repoRoot 'out'
$powerOutDir = Join-Path $outDir 'power-policy'
$dotnet = (Get-Command dotnet -ErrorAction Stop).Source

try {
Write-Host "[1/4] Building Toolbox.sln ($Configuration)..." -ForegroundColor Cyan
& $dotnet build (Join-Path $repoRoot 'Toolbox.sln') -c $Configuration -nr:false -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed (exit $LASTEXITCODE)" }

function Set-ToolboxMediumIntegrity {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return }
    # Guard against inherited Low Mandatory Label (IL=0x1000) on the repo checkout,
    # which blocks HKCU\Personalize writes, DPAPI vault writes, UIPI broadcasts, and vstest testhost.
    try {
        & icacls.exe $Path /setintegritylevel '(OI)(CI)M' /T /C /Q 2>$null | Out-Null
    } catch {}
}

if (-not $SkipTests) {
    Write-Host "[2/4] Running Toolbox.Core.Tests..." -ForegroundColor Cyan
    Set-ToolboxMediumIntegrity -Path (Join-Path $repoRoot 'tests\Toolbox.Core.Tests\bin')
    & $dotnet test (Join-Path $repoRoot 'tests\Toolbox.Core.Tests\Toolbox.Core.Tests.csproj') -c $Configuration -p:Platform=x64 --no-build --nologo
    if ($LASTEXITCODE -ne 0) { throw "Toolbox.Core.Tests failed (exit $LASTEXITCODE)" }
}

Write-Host "[3/4] Publishing .NET 10 native tools to $outDir..." -ForegroundColor Cyan
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
New-Item -ItemType Directory -Path $powerOutDir -Force | Out-Null

foreach ($proj in @(
    'src\ToolboxCli\ToolboxCli.csproj',
    'src\ToolboxBg\ToolboxBg.csproj',
    'src\CursorSizeHost\CursorSizeHost.csproj'
)) {
    & $dotnet publish (Join-Path $repoRoot $proj) -c $Configuration -o $outDir --no-self-contained -nr:false -p:UseSharedCompilation=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $proj" }
}

function Get-PowerPolicySourceStamp {
    param([string]$RepoRoot)
    $ppDir = Join-Path $RepoRoot 'src\PowerPolicyHost'
    $files = @(Get-ChildItem -LiteralPath $ppDir -File | Where-Object { $_.Extension -in @('.cs', '.csproj', '.manifest') })
    $props = Join-Path $RepoRoot 'Directory.Build.props'
    if (Test-Path -LiteralPath $props -PathType Leaf) { $files += (Get-Item -LiteralPath $props) }
    $sorted = $files | Sort-Object { $_.FullName.ToLowerInvariant() }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $sb = New-Object System.Text.StringBuilder
        foreach ($f in $sorted) {
            $rel = $f.FullName.Substring($RepoRoot.Length).TrimStart('\', '/').ToLowerInvariant()
            $h = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            [void]$sb.AppendLine("$rel|$h")
        }
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($sb.ToString())
        return ([System.BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant()
    } finally {
        $sha.Dispose()
    }
}

foreach ($stale in @('Toolbox.Core.dll', 'Toolbox.Core.pdb')) {
    $stalePath = Join-Path $powerOutDir $stale
    if (Test-Path -LiteralPath $stalePath -PathType Leaf) {
        Remove-Item -LiteralPath $stalePath -Force -ErrorAction SilentlyContinue
    }
}
$ppStampFile = Join-Path $powerOutDir '.source-stamp'
$ppCurrentStamp = Get-PowerPolicySourceStamp -RepoRoot $repoRoot
$ppSavedStamp = if (Test-Path -LiteralPath $ppStampFile -PathType Leaf) { (Get-Content -LiteralPath $ppStampFile -Raw).Trim().ToLowerInvariant() } else { '' }
$ppExeExists = Test-Path -LiteralPath (Join-Path $powerOutDir 'PowerPolicyHost.exe') -PathType Leaf
$ppHasStaleCore = Test-Path -LiteralPath (Join-Path $powerOutDir 'Toolbox.Core.dll') -PathType Leaf
if ($ppExeExists -and -not $ppHasStaleCore -and $ppSavedStamp -eq $ppCurrentStamp) {
    # Skip republish when PowerPolicyHost sources are unchanged so staged hashes stay byte-identical.
} else {
    & $dotnet publish (Join-Path $repoRoot 'src\PowerPolicyHost\PowerPolicyHost.csproj') -c $Configuration -o $powerOutDir --no-self-contained -nr:false -p:UseSharedCompilation=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for PowerPolicyHost" }
    [System.IO.File]::WriteAllText($ppStampFile, $ppCurrentStamp, [System.Text.UTF8Encoding]::new($false))
}

function Test-PowerPolicyStagingSynced {
    param([string]$BuildDir, [string]$StageDir)
    if (-not (Test-Path -LiteralPath (Join-Path $StageDir 'PowerPolicyHost.exe') -PathType Leaf)) {
        return $false
    }
    $srcFiles = @(Get-ChildItem -LiteralPath $BuildDir -File | Where-Object { $_.Extension -in @('.exe', '.dll', '.json') })
    if ($srcFiles.Count -eq 0) { return $false }
    $srcNames = @($srcFiles | ForEach-Object { $_.Name.ToLowerInvariant() })
    foreach ($sf in $srcFiles) {
        $dst = Join-Path $StageDir $sf.Name
        if (-not (Test-Path -LiteralPath $dst -PathType Leaf)) { return $false }
        if ((Get-FileHash -LiteralPath $sf.FullName -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash) {
            return $false
        }
    }
    foreach ($df in @(Get-ChildItem -LiteralPath $StageDir -File -ErrorAction SilentlyContinue | Where-Object { $_.Extension -eq '.dll' })) {
        if ($df.Name.ToLowerInvariant() -notin $srcNames) { return $false }
    }
    return $true
}

if ($IncludeWinUi -or $DeployWinUi) {
    Write-Host "[3b/4] Publishing ImeHudWinUi..." -ForegroundColor Cyan
    & (Join-Path $repoRoot 'tools\ime-hud-winui\Build-ImeHud.ps1')
    if ($LASTEXITCODE -ne 0) { throw "ImeHudWinUi build failed" }
    Set-ToolboxMediumIntegrity -Path (Join-Path $repoRoot 'tools\ime-hud-winui\test-out')
}

if ($DeployWinUi) {
    Write-Host "[3c/4] Deploying ImeHudWinUi (test-out -> out) and restarting residents..." -ForegroundColor Cyan
    Set-ToolboxMediumIntegrity -Path (Join-Path $repoRoot 'tools\ime-hud-winui\out')
    $winPs = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $deployScript = Join-Path $repoRoot 'tools\startup\Deploy-Toolbox.ps1'
    & $winPs -NoProfile -ExecutionPolicy Bypass -File $deployScript
    if ($LASTEXITCODE -ne 0) { throw "Deploy-Toolbox.ps1 failed (exit $LASTEXITCODE)" }

    $stageDir = Join-Path $env:ProgramFiles 'Lat3ncyToolbox\PowerPolicy'
    if (Test-Path -LiteralPath (Join-Path $stageDir 'PowerPolicyHost.exe') -PathType Leaf) {
        if (-not (Test-PowerPolicyStagingSynced -BuildDir $powerOutDir -StageDir $stageDir)) {
            $updaterTask = Get-ScheduledTask -TaskName 'Lat3ncyToolbox-PowerPolicy-Updater' -ErrorAction SilentlyContinue
            $signCert = Get-ChildItem -Path 'Cert:\CurrentUser\My' -CodeSigningCert -ErrorAction SilentlyContinue |
                Where-Object { $_.Subject -eq 'CN=Lat3ncyToolbox Local PowerPolicy Maintainer' -and $_.NotAfter -gt (Get-Date) } |
                Sort-Object NotAfter -Descending |
                Select-Object -First 1

            $syncedViaUpdater = $false
            if ($updaterTask -and $signCert) {
                try {
                    Set-AuthenticodeSignature -FilePath (Join-Path $powerOutDir 'PowerPolicyHost.exe') -Certificate $signCert -HashAlgorithm SHA256 | Out-Null
                    Start-ScheduledTask -TaskName 'Lat3ncyToolbox-PowerPolicy-Updater' -ErrorAction Stop
                    for ($i = 0; $i -lt 40; $i++) {
                        Start-Sleep -Milliseconds 500
                        if (Test-PowerPolicyStagingSynced -BuildDir $powerOutDir -StageDir $stageDir) {
                            $syncedViaUpdater = $true
                            break
                        }
                    }
                } catch {}
            }

            if (-not $syncedViaUpdater) {
                Write-Host "[3d/4] PowerPolicyHost changed; syncing %ProgramFiles% (on-demand UAC)..." -ForegroundColor Yellow
                $installScript = Join-Path $repoRoot 'scripts\Install-Toolbox.ps1'
                $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
                if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
                    & $installScript -InstallElevatedPowerPolicy -SyncPowerPolicyOnly
                    if ($LASTEXITCODE -ne 0) { throw "Install-Toolbox.ps1 -SyncPowerPolicyOnly failed (exit $LASTEXITCODE)" }
                } else {
                    $syncProc = Start-Process -FilePath $winPs -Verb RunAs -WindowStyle Hidden -Wait -PassThru -ArgumentList @(
                        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"' + $installScript + '"'),
                        '-InstallElevatedPowerPolicy', '-SyncPowerPolicyOnly'
                    )
                    if ($syncProc.ExitCode -ne 0) { throw "Elevated PowerPolicyHost sync failed (exit $($syncProc.ExitCode))" }
                }
            }
        }
    }
}

Write-Host "[4/4] Normalizing integrity labels and running native self-tests..." -ForegroundColor Cyan
Set-ToolboxMediumIntegrity -Path $outDir
& (Join-Path $outDir 'CursorSizeHost.exe') --self-test
if ($LASTEXITCODE -ne 0) { throw "CursorSizeHost --self-test failed" }
& (Join-Path $powerOutDir 'PowerPolicyHost.exe') --self-test
if ($LASTEXITCODE -ne 0) { throw "PowerPolicyHost --self-test failed" }

Write-Host "Build and verification succeeded: $outDir" -ForegroundColor Green
} finally {
    try { & $dotnet build-server shutdown 2>$null | Out-Null } catch {}
}
