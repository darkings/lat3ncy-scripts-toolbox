# New-ReleaseNotes.ps1 - Generate Markdown release notes grouped from conventional commits.
param(
    [string]$Since = '',
    [string]$Version = '',
    [string]$OutputPath = ''
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($Since)) {
    $lastTag = & git describe --tags --abbrev=0 2>$null
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($lastTag)) {
        $Since = $lastTag.Trim()
    } else {
        $Since = 'HEAD~10'
    }
}

$range = "$Since..HEAD"
$raw = & git log $range --no-merges --format="%h`t%s"
if ($LASTEXITCODE -ne 0) {
    throw "git log failed for range $range"
}

$features = New-Object System.Collections.Generic.List[string]
$fixes = New-Object System.Collections.Generic.List[string]
$testsCi = New-Object System.Collections.Generic.List[string]
$choresDocs = New-Object System.Collections.Generic.List[string]

foreach ($line in @($raw)) {
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    $parts = $line -split "`t", 2
    if ($parts.Length -lt 2) { continue }
    $hash = $parts[0].Trim()
    $subj = $parts[1].Trim()
    $entry = "- $subj ($hash)"
    if ($subj -match '^feat(\([^)]+\))?:') {
        $features.Add($entry)
    } elseif ($subj -match '^fix(\([^)]+\))?:') {
        $fixes.Add($entry)
    } elseif ($subj -match '^(test|ci)(\([^)]+\))?:') {
        $testsCi.Add($entry)
    } else {
        $choresDocs.Add($entry)
    }
}

$header = if (-not [string]::IsNullOrWhiteSpace($Version)) { "# Release $Version" } else { "# Release Notes ($Since..HEAD)" }
$date = (Get-Date).ToString('yyyy-MM-dd')
$lines = New-Object System.Collections.Generic.List[string]
$lines.Add($header)
$lines.Add("")
$lines.Add("Date: $date")
$lines.Add("")

foreach ($group in @(
    @{ Title = 'Features'; Items = $features },
    @{ Title = 'Fixes'; Items = $fixes },
    @{ Title = 'Tests & CI'; Items = $testsCi },
    @{ Title = 'Chores & Docs'; Items = $choresDocs }
)) {
    if ($group.Items.Count -eq 0) { continue }
    $lines.Add("## $($group.Title)")
    $lines.Add("")
    foreach ($item in $group.Items) { $lines.Add($item) }
    $lines.Add("")
}

$markdown = ($lines -join "`n").TrimEnd() + "`n"
if (-not [string]::IsNullOrWhiteSpace($OutputPath)) {
    $parent = Split-Path -Parent $OutputPath
    if ($parent -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    [System.IO.File]::WriteAllText($OutputPath, $markdown, [System.Text.UTF8Encoding]::new($false))
    Write-Host "[OK] Wrote release notes to $OutputPath" -ForegroundColor Green
} else {
    Write-Output $markdown
}
