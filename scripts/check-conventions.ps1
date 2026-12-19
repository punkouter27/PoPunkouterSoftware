<#
.SYNOPSIS
    Repo caps that need no running app: AGENTS.md under 300 words, CLAUDE.md absent, and the test tiers within
    Python 100 / Unit 100 / Integration 50 / E2E API 25 / E2E UI 25. Run after a Release build (it lists tests with --no-build).
    Used by deploy.yml and scripts/verify.ps1. Source-level rules (every @page in tests/routes.json, Radzen
    AriaLabel) are in the Unit tier: SourceConventionsTests.
#>
[CmdletBinding()]
param([string]$Configuration = 'Release')

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$failures = @()

$agentsPath = Join-Path $repoRoot 'AGENTS.md'
$words = ((Get-Content -Raw $agentsPath) -split '\s+' | Where-Object { $_ }).Count
Write-Host ("{0,-11} {1,4} words (max 300)" -f 'AGENTS.md', $words)
if ($words -ge 300) { $failures += "AGENTS.md has $words words" }

$claudePath = Join-Path $repoRoot 'CLAUDE.md'
if (Test-Path $claudePath) {
    Write-Host ("{0,-11} FOUND (must be removed)" -f 'CLAUDE.md')
    $failures += 'CLAUDE.md must not exist (use AGENTS.md only)'
} else {
    Write-Host ("{0,-11} absent (OK)" -f 'CLAUDE.md')
}

$pyCountScript = @'
import ast, pathlib, sys
root = pathlib.Path(sys.argv[1])
total = 0
for base in ('scripts/global', 'scripts/gcp', 'scripts/audit', 'scripts/unite-tools-service', 'unite/tools'):
    d = root / base
    if not d.is_dir():
        continue
    for f in sorted(d.glob('test_*.py')):
        tree = ast.parse(f.read_text(encoding='utf-8'), filename=str(f))
        total += sum(1 for n in ast.walk(tree) if isinstance(n, ast.FunctionDef) and n.name.startswith('test_'))
print(total)
'@
$pyExe = @('python', 'python3') | Where-Object {
    $cmd = Get-Command $_ -ErrorAction SilentlyContinue
    if (-not $cmd) { return $false }
    & $cmd.Source --version *>$null
    $LASTEXITCODE -eq 0
} | Select-Object -First 1
$pyCountRaw = if ($pyExe) { $pyCountScript | & $pyExe - $repoRoot } else { $null }
if ($LASTEXITCODE -ne 0) {
    $failures += 'could not count Python tests'
} else {
    $pyCount = [int]($pyCountRaw | Select-Object -Last 1).Trim()
    Write-Host ("{0,-11} {1,4} tests (max 100)" -f 'Python', $pyCount)
    if ($pyCount -gt 100) { $failures += "Python has $pyCount tests (max 100)" }
}

$caps = [ordered]@{ Unit = 100; Integration = 50; E2EAPI = 25; E2EUI = 25 }
foreach ($tier in $caps.Keys) {
    $project = Join-Path $repoRoot "tests/PoPunkouterSoftware.$tier"
    $out = dotnet test $project -c $Configuration --no-build --list-tests 2>&1
    if ($LASTEXITCODE -ne 0) { $failures += "could not list $tier tests (build first)"; continue }
    $start = [array]::FindIndex([string[]]$out, [Predicate[string]] { param($l) $l -match 'The following Tests are available' })
    $count = @($out | Select-Object -Skip ($start + 1) | Where-Object { $_.Trim() }).Count
    Write-Host ("{0,-11} {1,4} tests (max {2})" -f $tier, $count, $caps[$tier])
    if ($count -gt $caps[$tier]) { $failures += "$tier has $count tests (max $($caps[$tier]))" }
}

$cssHex = 0
Get-ChildItem (Join-Path $repoRoot 'src/PoPunkouterSoftware.Client') -Recurse -Filter '*.css' |
    Where-Object { $_.Name -ne 'po-tokens.css' -and $_.FullName -notmatch '[\\/](lib|bin|obj)[\\/]' } |
    ForEach-Object { $cssHex += ([regex]::Matches((Get-Content -Raw $_.FullName), '#[0-9a-fA-F]{3,8}\b')).Count }
Write-Host ("{0,-11} {1,4} hex literals outside po-tokens.css (max 0)" -f 'CSS', $cssHex)
if ($cssHex -gt 0) { $failures += "CSS has $cssHex raw hex literal(s) outside po-tokens.css" }

if ($failures) { $failures | ForEach-Object { Write-Host "FAIL $_" -ForegroundColor Red }; exit 1 }
Write-Host 'Conventions OK' -ForegroundColor Green
