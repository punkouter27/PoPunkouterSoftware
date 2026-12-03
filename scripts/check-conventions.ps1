<#
.SYNOPSIS
    Repo caps that need no running app: AGENTS.md and CLAUDE.md under 300 words, and the test tiers within
    Unit 100 / Integration 50 / E2E API 25 / E2E UI 25. Run after a Release build (it lists tests with --no-build).
    Used by deploy.yml and scripts/verify.ps1. Source-level rules (every @page in tests/routes.json, Radzen
    AriaLabel) are in the Unit tier: SourceConventionsTests.
#>
[CmdletBinding()]
param([string]$Configuration = 'Release')

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$failures = @()

foreach ($doc in 'AGENTS.md', 'CLAUDE.md') {
    $words = ((Get-Content -Raw (Join-Path $repoRoot $doc)) -split '\s+' | Where-Object { $_ }).Count
    Write-Host ("{0,-10} {1,4} words (max 300)" -f $doc, $words)
    if ($words -ge 300) { $failures += "$doc has $words words" }
}

$caps = [ordered]@{ Unit = 100; Integration = 50; E2EAPI = 25; E2EUI = 25 }
foreach ($tier in $caps.Keys) {
    $project = Join-Path $repoRoot "tests/PoPunkouterSoftware.$tier"
    $out = dotnet test $project -c $Configuration --no-build --list-tests 2>&1
    if ($LASTEXITCODE -ne 0) { $failures += "could not list $tier tests (build first)"; continue }
    $start = [array]::FindIndex([string[]]$out, [Predicate[string]] { param($l) $l -match 'The following Tests are available' })
    $count = @($out | Select-Object -Skip ($start + 1) | Where-Object { $_.Trim() }).Count
    Write-Host ("{0,-10} {1,4} tests (max {2})" -f $tier, $count, $caps[$tier])
    if ($count -gt $caps[$tier]) { $failures += "$tier has $count tests (max $($caps[$tier]))" }
}

$cssHex = 0
Get-ChildItem (Join-Path $repoRoot 'src/PoPunkouterSoftware.Client/wwwroot/css') -Filter '*.css' |
    Where-Object { $_.Name -ne 'po-tokens.css' } |
    ForEach-Object { $cssHex += ([regex]::Matches((Get-Content -Raw $_.FullName), '#[0-9a-fA-F]{3,8}\b')).Count }
Write-Host ("{0,-10} {1,4} hex literals outside po-tokens.css (max 0)" -f 'CSS', $cssHex)
if ($cssHex -gt 0) { $failures += "CSS has $cssHex raw hex literal(s) outside po-tokens.css" }

if ($failures) { $failures | ForEach-Object { Write-Host "FAIL $_" -ForegroundColor Red }; exit 1 }
Write-Host 'Conventions OK' -ForegroundColor Green
