<#
.SYNOPSIS
    The whole local gate, in the order deploy.yml runs it, plus the E2E tiers it does not: ruff, Python tests,
    the UNITE tool checks (deploy.yml runs them only when UNITE files change), format, Release build (0 warnings),
    conventions, Unit, Integration, then locally only E2E API + E2E UI.
    Stops at the first red step. Nothing here touches the live site.

.EXAMPLE
    pwsh ./scripts/verify.ps1                                   # full local gate
    pwsh ./scripts/verify.ps1 -SkipE2E                          # what CI runs
    pwsh ./scripts/verify.ps1 -Fast                             # rapid inner loop (changed lint + Debug build)
    pwsh ./scripts/verify.ps1 -Fast -Filter UniteHomeTreeTests  # rapid inner loop + targeted unit tests
#>
[CmdletBinding()]
param(
    [switch]$SkipE2E,
    [switch]$Fast,
    [string]$Filter = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    if ($Fast) {
        $changed = @(git status --porcelain | ForEach-Object {
            $p = $_.Substring(3).Trim()
            if ($p -match ' -> ') { $p = ($p -split ' -> ')[-1] }
            $p.Trim('"')
        } | Where-Object { $_ -and (Test-Path $_ -PathType Leaf) })

        $pyFiles = @($changed | Where-Object { $_ -like '*.py' })
        if ($pyFiles.Count -gt 0) {
            Write-Host "── ruff (changed: $($pyFiles.Count))" -ForegroundColor Cyan
            uvx ruff==0.17.6 check @pyFiles
            if ($LASTEXITCODE -ne 0) { Write-Host "verify -Fast: 'ruff' failed" -ForegroundColor Red; exit $LASTEXITCODE }
        }

        $jsFiles = @($changed | Where-Object { $_ -like '*.js' -or $_ -like '*.mjs' })
        if ($jsFiles.Count -gt 0) {
            Write-Host "── node --check (changed: $($jsFiles.Count))" -ForegroundColor Cyan
            foreach ($f in $jsFiles) {
                node --check $f
                if ($LASTEXITCODE -ne 0) { Write-Host "verify -Fast: 'node --check $f' failed" -ForegroundColor Red; exit $LASTEXITCODE }
            }
        }

        Write-Host '── build (Debug)' -ForegroundColor Cyan
        dotnet build PoPunkouterSoftware.slnx -c Debug --no-restore --nologo -v minimal
        if ($LASTEXITCODE -ne 0) {
            dotnet build PoPunkouterSoftware.slnx -c Debug --nologo -v minimal
            if ($LASTEXITCODE -ne 0) { Write-Host "verify -Fast: 'build' failed" -ForegroundColor Red; exit $LASTEXITCODE }
        }

        if ($Filter) {
            Write-Host "── unit (--filter $Filter)" -ForegroundColor Cyan
            dotnet test tests/PoPunkouterSoftware.Unit -c Debug --no-build --filter $Filter
            if ($LASTEXITCODE -ne 0) { Write-Host "verify -Fast: 'unit' failed" -ForegroundColor Red; exit $LASTEXITCODE }
        }

        Write-Host 'verify -Fast: green' -ForegroundColor Green
        return
    }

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
            uv run --project unite/tools @py python unite/tools/test_task_plugins.py
            if ($LASTEXITCODE -eq 0) { uv run --project unite/tools @py python unite/tools/test_deploy_guard.py }
        }
        'format'       = { dotnet format PoPunkouterSoftware.slnx --verify-no-changes }
        'build'        = { dotnet build PoPunkouterSoftware.slnx -c Release }
        'conventions'  = { pwsh -NoProfile -File scripts/check-conventions.ps1 }
        'unit'         = { dotnet test tests/PoPunkouterSoftware.Unit -c Release --no-build }
        'integration'  = { dotnet test tests/PoPunkouterSoftware.Integration -c Release --no-build }
    }
    if (-not $SkipE2E) {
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
