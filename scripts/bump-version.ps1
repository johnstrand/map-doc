<#
.SYNOPSIS
    Increments the MapDoc version in Directory.Build.props.
.DESCRIPTION
    Increases Minor by 1; when Minor reaches 10, resets Minor to 0 and increments Major
    (e.g. 0.1.0 -> 0.2.0 ... 0.9.0 -> 1.0.0 -> 1.1.0).
#>
[CmdletBinding()]
param(
    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$propsPath = Join-Path $repoRoot 'Directory.Build.props'

if (-not (Test-Path -LiteralPath $propsPath)) {
    throw "Directory.Build.props not found at '$propsPath'."
}

$content = Get-Content -LiteralPath $propsPath -Raw
$match = [regex]::Match($content, '<Version>(\d+)\.(\d+)\.(\d+)</Version>')
if (-not $match.Success) {
    throw "Could not locate <Version>MAJOR.MINOR.PATCH</Version> in '$propsPath'."
}

$major = [int]$match.Groups[1].Value
$minor = [int]$match.Groups[2].Value
$patch = [int]$match.Groups[3].Value
$current = "$major.$minor.$patch"

$nextMajor = $major
$nextMinor = $minor + 1
if ($nextMinor -ge 10) {
    $nextMajor = $major + 1
    $nextMinor = 0
}
$next = "$nextMajor.$nextMinor.0"

if ($DryRun) {
    Write-Output "Current version: $current"
    Write-Output "Next version:    $next (dry run - no files modified)"
    return
}

$updated = [regex]::Replace(
    $content,
    '<Version>\d+\.\d+\.\d+</Version>',
    "<Version>$next</Version>",
    1)

Set-Content -LiteralPath $propsPath -Value $updated -NoNewline -Encoding UTF8
Write-Output "Bumped version: $current -> $next"
