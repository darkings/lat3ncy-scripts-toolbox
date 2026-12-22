# Register-PowerPolicyUpdater.ps1
# One-time Administrator setup for optional zero-UAC signed updates of PowerPolicyHost.
# Modelled after Firefox Maintenance Service:
#   1. Creates/reuses a local code-signing cert in CurrentUser\My.
#   2. Trusts its public cert in LocalMachine\Root and LocalMachine\TrustedPublisher.
#   3. Deploys an admin-locked updater script under %ProgramFiles%\Lat3ncyToolbox\Updater\.
#   4. Verifies Authenticode status == Valid AND pinned thumbprint before updating %ProgramFiles%.
param(
    [string]$RepoRoot = ''
)

$ErrorActionPreference = 'Stop'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Register-PowerPolicyUpdater.ps1 must be run from an Administrator PowerShell prompt.'
}

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}
$RepoRoot = [System.IO.Path]::GetFullPath($RepoRoot).TrimEnd('\')

$certSubject = 'CN=Lat3ncyToolbox Local PowerPolicy Maintainer'
$cert = Get-ChildItem -Path 'Cert:\CurrentUser\My' -CodeSigningCert |
    Where-Object { $_.Subject -eq $certSubject -and $_.NotAfter -gt (Get-Date).AddDays(30) } |
    Sort-Object NotAfter -Descending |
    Select-Object -First 1

if (-not $cert) {
    $cert = New-SelfSignedCertificate `
        -Type CodeSigningCert `
        -Subject $certSubject `
        -KeyAlgorithm RSA `
        -KeyLength 3072 `
        -HashAlgorithm SHA256 `
        -NotAfter (Get-Date).AddYears(5) `
        -CertStoreLocation 'Cert:\CurrentUser\My'
    Write-Host "[OK] Created local code-signing cert: $($cert.Thumbprint)" -ForegroundColor Green
} else {
    Write-Host "[OK] Reusing local code-signing cert: $($cert.Thumbprint)" -ForegroundColor Green
}

$tmpCer = Join-Path $env:TEMP ("lat3ncy-pp-signer-" + [Guid]::NewGuid().ToString('N') + '.cer')
try {
    Export-Certificate -Cert $cert -FilePath $tmpCer -Force | Out-Null
    foreach ($store in @('Cert:\LocalMachine\Root', 'Cert:\LocalMachine\TrustedPublisher')) {
        $existing = Get-ChildItem -Path $store | Where-Object { $_.Thumbprint -eq $cert.Thumbprint } | Select-Object -First 1
        if (-not $existing) {
            Import-Certificate -FilePath $tmpCer -CertStoreLocation $store | Out-Null
        }
    }
} finally {
    Remove-Item -LiteralPath $tmpCer -Force -ErrorAction SilentlyContinue
}

$updaterDir = Join-Path $env:ProgramFiles 'Lat3ncyToolbox\Updater'
$stageDir = Join-Path $env:ProgramFiles 'Lat3ncyToolbox\PowerPolicy'
New-Item -ItemType Directory -Path $updaterDir -Force | Out-Null
Set-Content -LiteralPath (Join-Path $updaterDir 'trusted-thumbprint.txt') -Value $cert.Thumbprint -Encoding ASCII -Force
Set-Content -LiteralPath (Join-Path $updaterDir 'repo-root.txt') -Value $RepoRoot -Encoding UTF8 -Force

$syncScript = @'
$ErrorActionPreference = 'Stop'
$updaterDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$expectedThumb = (Get-Content -LiteralPath (Join-Path $updaterDir 'trusted-thumbprint.txt') -Raw).Trim().ToUpperInvariant()
$repoRoot = (Get-Content -LiteralPath (Join-Path $updaterDir 'repo-root.txt') -Raw -Encoding UTF8).Trim()
$sourceDir = Join-Path $repoRoot 'out\power-policy'
$exePath = Join-Path $sourceDir 'PowerPolicyHost.exe'
$stageDir = Join-Path $env:ProgramFiles 'Lat3ncyToolbox\PowerPolicy'

if (-not (Test-Path -LiteralPath $exePath -PathType Leaf)) { throw "Missing $exePath" }
$sig = Get-AuthenticodeSignature -FilePath $exePath
if ($sig.Status -ne 'Valid' -or -not $sig.SignerCertificate) {
    throw "Invalid Authenticode signature on $exePath (status=$($sig.Status))"
}
if ($sig.SignerCertificate.Thumbprint.ToUpperInvariant() -ne $expectedThumb) {
    throw "Untrusted signer thumbprint on $exePath"
}

$installScript = Join-Path $repoRoot 'scripts\Install-Toolbox.ps1'
& $installScript -InstallElevatedPowerPolicy -SyncPowerPolicyOnly
'@

$syncScriptPath = Join-Path $updaterDir 'Sync-PowerPolicySigned.ps1'
Set-Content -LiteralPath $syncScriptPath -Value $syncScript -Encoding UTF8 -Force

& icacls.exe $updaterDir /inheritance:r /grant:r 'SYSTEM:(OI)(CI)F' 'Administrators:(OI)(CI)F' 'Users:(OI)(CI)RX' | Out-Null
if ($LASTEXITCODE -ne 0) { throw "icacls failed on $updaterDir" }

$winPs = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$action = New-ScheduledTaskAction -Execute $winPs -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$syncScriptPath`""
$principalTask = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -Hidden -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 2) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName 'Lat3ncyToolbox-PowerPolicy-Updater' -Action $action -Principal $principalTask -Settings $settings -Description 'Verified self-signed zero-UAC PowerPolicyHost updater' -Force | Out-Null

# Allow current interactive user to trigger the verified updater task without UAC (Read+Execute only).
$userSid = ([System.Security.Principal.WindowsIdentity]::GetCurrent()).User.Value
$scheduler = New-Object -ComObject 'Schedule.Service'
$scheduler.Connect()
$taskObj = $scheduler.GetFolder('\').GetTask('Lat3ncyToolbox-PowerPolicy-Updater')
$sddl = $taskObj.GetSecurityDescriptor(4) # DACL_SECURITY_INFORMATION
$userAce = "(A;;GRGX;;;$userSid)"
if ($sddl -notlike "*$userAce*") {
    $saclSplit = $sddl.IndexOf('S:')
    if ($saclSplit -ge 0) {
        $newSddl = $sddl.Substring(0, $saclSplit) + $userAce + $sddl.Substring($saclSplit)
    } else {
        $newSddl = $sddl + $userAce
    }
    $taskObj.SetSecurityDescriptor($newSddl, 0)
}

Write-Host "[OK] Registered Lat3ncyToolbox-PowerPolicy-Updater (thumbprint=$($cert.Thumbprint), user-rx=$userSid)" -ForegroundColor Green
Write-Host "Note: Future Build-Toolbox.ps1 -DeployWinUi runs will sign PowerPolicyHost.exe and trigger this updater with 0 UAC." -ForegroundColor Cyan
