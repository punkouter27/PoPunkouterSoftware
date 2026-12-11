<#
.SYNOPSIS
    Single-command UNITE v3 verification gate (the one creature is the Unitree R1; model import and creation are gone).
    1. Ensures scripts/unite-live MuJoCo WASM deps are installed (using npm.cmd safely on Windows).
    2. Runs the skill plug-in checks (docs/unite/tools/test_task_plugins.py).
#>
$ErrorActionPreference = "Stop"
$Repo = Split-Path -Parent $PSScriptRoot
Push-Location $Repo
try {
    $liveDir = Join-Path $Repo "scripts\unite-live"
    if (-not (Test-Path (Join-Path $liveDir "node_modules"))) {
        Write-Host "== Installing scripts/unite-live npm dependencies ==" -ForegroundColor Cyan
        Push-Location $liveDir
        try {
            $npm = if (Get-Command npm.cmd -ErrorAction SilentlyContinue) { "npm.cmd" } else { "npm" }
            & $npm ci --no-audit --no-fund
            if ($LASTEXITCODE -ne 0) { throw "npm ci failed ($LASTEXITCODE)" }
        } finally { Pop-Location }
    }

    Write-Host "== Running the UNITE skill plug-in checks ==" -ForegroundColor Cyan
    # Reuse the training env (same pins as docs/unite/tools/pyproject.toml) so a second 0.8 GB
    # docs/unite/tools/.venv is not built on this PC; machines without it (CI) fall back to uv.
    $py = Join-Path $Repo "scripts\global\.local\envs\robottrain\Scripts\python.exe"
    if (Test-Path $py) { & $py docs\unite\tools\test_task_plugins.py }
    else { & uv run --project docs\unite\tools python docs\unite\tools\test_task_plugins.py }
    if ($LASTEXITCODE -ne 0) { throw "test_task_plugins.py failed ($LASTEXITCODE)" }

    Write-Host "UNITE E2E GATE OK" -ForegroundColor Green
} finally {
    Pop-Location
}
