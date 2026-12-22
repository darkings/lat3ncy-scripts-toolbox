# CI-safe Windows subset. No AHK resident, HUD window, task, model or device access.
[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$repo=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$scripts=@(Get-ChildItem -LiteralPath @((Join-Path $repo 'ahk'),(Join-Path $repo 'scripts'),(Join-Path $repo 'shared'),(Join-Path $repo 'tools')) -Filter '*.ps1' -Recurse -File |
    Where-Object {$_.FullName -notmatch '\\(bin|obj|out|test-out|dist|\.venv[^\\]*|__pycache__)\\'})
foreach($file in $scripts){
    $tokens=$null;$errors=$null
    $null=[Management.Automation.Language.Parser]::ParseFile($file.FullName,[ref]$tokens,[ref]$errors)
    if($errors.Count){throw "AST errors: $($file.FullName): $($errors.Message -join '; ')"}
    $bytes=[IO.File]::ReadAllBytes($file.FullName)
    if(@($bytes | Where-Object {$_ -gt 127}).Count -and
       -not($bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191)){
        throw "Non-ASCII PowerShell requires UTF-8 BOM: $($file.FullName)"
    }
}
[Console]::Out.WriteLine("PASS: Windows PowerShell AST/BOM ($($scripts.Count) files)")
foreach($relative in @(
    'tools\startup\tests\ToolboxProcess.Tests.ps1',
    'tools\startup\tests\PowerPolicyHeartbeat.Tests.ps1',
    'tools\startup\tests\Deployment.Tests.ps1',
    'tools\startup\tests\DeploymentLease.Tests.ps1',
    'tools\startup\tests\HudReleaseRollback.Tests.ps1',
    'tools\build\tests\ManagedBuild.Tests.ps1'
)){
    & (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo $relative)
    if($LASTEXITCODE -ne 0){throw "Offline PowerShell test failed: $relative"}
}
function Resolve-ToolboxTestPython {
    param([string]$RepoRoot)
    $candidates = New-Object System.Collections.Generic.List[string]
    $venvCfg = Join-Path $RepoRoot 'tools\raycast-scripts\ocr\.venv314\pyvenv.cfg'
    if (Test-Path -LiteralPath $venvCfg -PathType Leaf) {
        $cfgText = [IO.File]::ReadAllText($venvCfg, [Text.Encoding]::UTF8)
        if ($cfgText -match '(?m)^home\s*=\s*(.+?)\s*$') {
            $candidates.Add((Join-Path $Matches[1].Trim() 'python.exe'))
        }
    }
    foreach ($uvRoot in @(
        (Join-Path $env:LOCALAPPDATA 'uv\python'),
        (Join-Path $env:USERPROFILE 'scoop\persist\uv\python\versions'),
        (Join-Path $env:APPDATA 'uv\python')
    )) {
        if ($uvRoot -and (Test-Path -LiteralPath $uvRoot -PathType Container)) {
            foreach ($dir in @(Get-ChildItem -LiteralPath $uvRoot -Directory -Filter 'cpython-3.14*' -ErrorAction SilentlyContinue)) {
                $candidates.Add((Join-Path $dir.FullName 'python.exe'))
            }
        }
    }
    foreach ($cmd in @(Get-Command python.exe -All -CommandType Application -ErrorAction SilentlyContinue)) {
        if ($cmd.Source) { $candidates.Add($cmd.Source) }
    }
    foreach ($cand in $candidates) {
        if (-not $cand -or -not (Test-Path -LiteralPath $cand -PathType Leaf)) { continue }
        try {
            & $cand -c 'import sys; assert sys.version_info >= (3, 11)' 2>$null
            if ($LASTEXITCODE -eq 0) { return $cand }
        } catch {}
    }
    throw 'Python 3.11+ required'
}
$python=Resolve-ToolboxTestPython -RepoRoot $repo
foreach($relative in @('tools\translate','tools\tts','tools\raycast-scripts\ocr','tools\rgb','tools\validation')){
    & $python -S -m unittest discover -s (Join-Path $repo $relative) -p 'test_*.py' -v
    if($LASTEXITCODE -ne 0){throw "Offline Python tests failed: $relative"}
}
[Console]::Out.WriteLine('PASS: offline Windows suite (AHK/WinUI/device integration excluded; use run-tests.ps1 and the manual matrix)')
