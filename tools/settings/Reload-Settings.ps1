[CmdletBinding()]
param([Parameter(Mandatory=$true)][ValidatePattern('^[0-9a-f]{32}$')][string]$RequestId)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReloadSupport.ps1')
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path $repo 'tools\ToolboxControls.ps1')
$state = Join-Path $repo '.toolbox-state'
$requestPath = Join-Path $state 'reload-request.json'
$resultPath = Join-Path $state 'reload-result.json'
$sha=[Security.Cryptography.SHA256]::Create()
try{$scope=[BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes([IO.Path]::GetFullPath($repo).ToLowerInvariant()))).Replace('-','')}finally{$sha.Dispose()}
$mutex = [Threading.Mutex]::new($false,('Local\lat3ncy-settings-reload-'+$scope))
$owned=$false
try {
    try { $owned=$mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $owned=$true }
    # A worker without the lease exits before touching shared state, so a duplicate
    # launch cannot overwrite the owner's running marker or its identity.
    if(-not $owned){exit 1}
    $request = Read-SettingsReloadJson $requestPath
    $actions = @(Assert-SettingsReloadRequest $request $RequestId ([DateTimeOffset]::UtcNow.ToUnixTimeSeconds()))
    Assert-SettingsReloadOwner $request $repo
    if (Test-Path -LiteralPath $resultPath) {
        $prior = Read-SettingsReloadJson $resultPath
        if ($prior.id -eq $RequestId -and $prior.status -eq 'completed') { exit 0 }
    }
    $hostProcess=Get-Process -Id $PID
    try{$hostTicks=$hostProcess.StartTime.ToUniversalTime().ToFileTimeUtc().ToString()}finally{$hostProcess.Dispose()}
    $result = @{id=$RequestId;status='running';completed='';failed='';worker_pid=$PID;worker_ticks=$hostTicks}
    Write-SettingsReloadResult $resultPath $result
    $completed=@();$failed=@();$errors=@{}
    foreach ($action in $actions) {
        $failureReason='operation_failed'
        try {
            $failureReason='capture_busy'
            if((Get-SettingsRecordingState $repo) -ne 'idle'){throw 'reload-capture-busy'}
            $failureReason='disabled'
            if(-not(Test-ToolboxModuleEnabled -Module $action -RepoRoot $repo)){throw 'reload-disabled'}
            $config = switch($action) { power {'tools\power-policy\config.toml'} theme {'tools\theme-scheduler\config.toml'} rgb {'tools\rgb\config.toml'} }
            $failureReason='config_changed'
            $hash = (Get-FileHash -LiteralPath (Join-Path $repo $config) -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($hash -cne $request.($action+'_revision')) { throw 'reload-config-changed' }
            $failureReason='operation_failed'
            switch ($action) {
                power {
                    $hotReloaded = $false
                    $statusPath = Join-Path (Join-Path $env:LOCALAPPDATA 'lat3ncy-toolbox') 'power-policy-status.json'
                    if (Test-Path -LiteralPath $statusPath) {
                        $normRepo = [IO.Path]::GetFullPath($repo).TrimEnd('\', '/').ToLowerInvariant()
                        for ($i = 0; $i -lt 20; $i++) {
                            try {
                                $st = Read-SettingsReloadJson $statusPath
                                $stRepo = if ($st.repoRoot) { [IO.Path]::GetFullPath([string]$st.repoRoot).TrimEnd('\', '/').ToLowerInvariant() } else { '' }
                                $stTime = [DateTimeOffset]::Parse([string]$st.updatedUtc)
                                $alive = $st.pid -and ($null -ne (Get-Process -Id ([int]$st.pid) -ErrorAction SilentlyContinue))
                                $fresh = ([DateTimeOffset]::UtcNow - $stTime).TotalSeconds -lt 30
                                if ($alive -and $fresh -and $stRepo -eq $normRepo -and [string]$st.configHash -ceq $hash) {
                                    $hotReloaded = $true
                                    break
                                }
                            } catch { }
                            Start-Sleep -Milliseconds 250
                        }
                    }
                    if (-not $hotReloaded) {
                        Stop-ScheduledTask -TaskName 'PowerPolicy' -ErrorAction SilentlyContinue
                        Start-Sleep -Milliseconds 300
                        Start-ScheduledTask -TaskName 'PowerPolicy' -ErrorAction Stop
                    }
                }
                theme {
                    $cli = Join-Path $repo 'out\toolbox-cli.exe'
                    if (-not (Test-Path -LiteralPath $cli)) { throw 'reload-cli-missing' }
                    & $cli theme reload --repo $repo | Out-Null
                    if ($LASTEXITCODE -ne 0) { throw 'reload-theme-failed' }
                }
                rgb {
                    . (Join-Path $repo 'tools\rgb\RgbRuntime.ps1')
                    $failureReason='busy'
                    $rgbLease=Enter-RgbOperation
                    try {
                    $failureReason='ownership'
                    Restart-RgbOwnedTask (Join-Path $repo 'tools\rgb')
                    # An idle task reads the saved config on its next normal start.
                    } finally {Exit-RgbOperation $rgbLease}
                }
            }
            $completed += $action
        } catch { $failed += $action;$errors[$action]=$failureReason }
    }
    $result.status='completed';$result.completed=($completed -join ',');$result.failed=($failed -join ',')
    $result.errors=$errors
    Write-SettingsReloadResult $resultPath $result
} catch {
    # Never log parser/provider/config text. The native window keeps pending state.
    if ($null -ne (Get-Variable -Name actions -ErrorAction SilentlyContinue)) {
        try { Write-SettingsReloadResult $resultPath @{id=$RequestId;status='completed';completed='';failed=($actions -join ',')} } catch { }
    }
    exit 1
} finally { if($owned){$mutex.ReleaseMutex()};$mutex.Dispose() }
