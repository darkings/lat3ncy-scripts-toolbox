# Build-Toolbox.ps1 - Unified .NET 10 build, test, and publish script for Toolbox.sln
# Publishes toolbox-cli.exe, toolbox-bg.exe, CursorSizeHost.exe, and PowerPolicyHost.exe to .\out\
param(
    [ValidateSet('Release', 'Debug')][string]$Configuration = 'Release',
    [switch]$SkipTests,
    [switch]$IncludeWinUi,
    [switch]$DeployWinUi
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $repoRoot 'out'
$powerOutDir = Join-Path $outDir 'power-policy'
$dotnet = (Get-Command dotnet -ErrorAction Stop).Source

try {
Write-Host "[1/4] Building Toolbox.sln ($Configuration)..." -ForegroundColor Cyan
& $dotnet build (Join-Path $repoRoot 'Toolbox.sln') -c $Configuration -nr:false -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed (exit $LASTEXITCODE)" }

if (-not $SkipTests) {
    Write-Host "[2/4] Running Toolbox.Core.Tests..." -ForegroundColor Cyan
    & $dotnet run --project (Join-Path $repoRoot 'tests\Toolbox.Core.Tests\Toolbox.Core.Tests.csproj') -c $Configuration --no-build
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

& $dotnet publish (Join-Path $repoRoot 'src\PowerPolicyHost\PowerPolicyHost.csproj') -c $Configuration -o $powerOutDir --no-self-contained -nr:false -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for PowerPolicyHost" }

function Set-ToolboxMediumIntegrity {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return }
    # Guard against inherited Low Mandatory Label (IL=0x1000) on the repo checkout,
    # which blocks HKCU\Personalize writes, DPAPI vault writes, and UIPI broadcasts.
    try {
        & icacls.exe $Path /setintegritylevel '(OI)(CI)M' /T /C /Q 2>$null | Out-Null
    } catch {}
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
