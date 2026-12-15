<#
.SYNOPSIS
    The whole local gate, in the order deploy.yml runs it, plus the E2E tiers it does not: ruff, Python tests,
    the UNITE tool checks (deploy.yml runs them only when UNITE files change), format, Release build (0 warnings),
    conventions, Unit, Integration, then locally only UNITE E2E (scripts/e2e-unite.ps1), E2E API + E2E UI.
    Stops at the first red step. Nothing here touches the live site.

.EXAMPLE
    pwsh ./scripts/verify.ps1            # everything
    pwsh ./scripts/verify.ps1 -SkipE2E   # what CI runs
#>
[CmdletBinding()]
param([switch]$SkipE2E)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    $steps = [ordered]@{
        'ruff'         = { uvx ruff==0.17.6 check . }
        'python tests' = {
            python -m unittest discover -s scripts/global -p 'test_*.py'
            if ($LASTEXITCODE -eq 0) { python -m unittest discover -s scripts/gcp -p 'test_*.py' }
            if ($LASTEXITCODE -eq 0) { python -m unittest discover -s scripts/audit -p 'test_*.py' }
            if ($LASTEXITCODE -eq 0) { python -m unittest discover -s scripts/unite-tools-service -p 'test_*.py' }
            if ($LASTEXITCODE -eq 0) { python scripts/audit/prune_audit.py --check }
        }
        # As deploy.yml: the tools project's own env. torch has no win_arm64 wheel, so ARM64 Windows uses x64 Python.
        'unite tools'  = {
            $py = if ($IsWindows -and [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { @('--python', 'cpython-3.12-windows-x86_64-none') } else { @() }
            uv run --project docs/unite/tools @py python docs/unite/tools/test_task_plugins.py
            if ($LASTEXITCODE -eq 0) { uv run --project docs/unite/tools @py python docs/unite/tools/test_deploy_guard.py }
        }
        'format'       = { dotnet format PoPunkouterSoftware.slnx --verify-no-changes }
        'build'        = { dotnet build PoPunkouterSoftware.slnx -c Release }
        'conventions'  = { pwsh -NoProfile -File scripts/check-conventions.ps1 }
        'unit'         = { dotnet test tests/PoPunkouterSoftware.Unit -c Release --no-build }
        'integration'  = { dotnet test tests/PoPunkouterSoftware.Integration -c Release --no-build }
    }
    if (-not $SkipE2E) {
        $steps['unite e2e'] = { pwsh -NoProfile -File scripts/e2e-unite.ps1 }
        $steps['e2e'] = { pwsh -NoProfile -File scripts/run-e2eui.ps1 -Tiers E2EAPI,E2EUI }
    }

    foreach ($name in $steps.Keys) {
        Write-Host "── $name" -ForegroundColor Cyan
        & $steps[$name]
        if ($LASTEXITCODE -ne 0) { Write-Host "verify: '$name' failed" -ForegroundColor Red; exit $LASTEXITCODE }
    }
    Write-Host 'verify: all steps green' -ForegroundColor Green
}
finally { Pop-Location }
