<#
.SYNOPSIS
    Single-command UNITE v3 end-to-end verification gate (~20 s).
    1. Ensures scripts/unite-live MuJoCo WASM deps are installed (using npm.cmd safely on Windows).
    2. Runs the full worm UNITE v3 pipeline (skin, golden, train, ONNX export, sidecar/card/10-corner eval,
       3D reference trajectory, JS runtime, and MuJoCo 4.1.0 WASM parity).
    3. If the local app is listening at $BaseUrl, runs the Playwright 3D viewer E2E check.
#>
param(
    [string]$BaseUrl = "http://localhost:8000",
    [switch]$SkipBrowser
)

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

    Write-Host "== Running UNITE v3 worm E2E pipeline ==" -ForegroundColor Cyan
    & uv run --project docs\unite\tools python docs\unite\tools\test_worm_e2e.py
    if ($LASTEXITCODE -ne 0) { throw "test_worm_e2e.py failed ($LASTEXITCODE)" }

    Write-Host "== Running UNITE v3 custom model lifecycle E2E pipeline ==" -ForegroundColor Cyan
    & uv run --project docs\unite\tools python docs\unite\tools\test_custom_model_e2e.py
    if ($LASTEXITCODE -ne 0) { throw "test_custom_model_e2e.py failed ($LASTEXITCODE)" }

    if (-not $SkipBrowser) {
        $up = $false
        try {
            $resp = Invoke-WebRequest -Uri "$BaseUrl/health/live" -UseBasicParsing -TimeoutSec 2
            $up = ($resp.StatusCode -eq 200)
        } catch { $up = $false }

        if ($up) {
            Write-Host "== Running Playwright 3D viewer check against $BaseUrl ==" -ForegroundColor Cyan
            $env:BASE_URL = $BaseUrl
            & dotnet test tests\PoPunkouterSoftware.E2EUI -c Release --filter Worm_FinishedCrawl_PlaysInStep5
            if ($LASTEXITCODE -ne 0) { throw "Playwright 3D viewer E2E failed ($LASTEXITCODE)" }
        } else {
            Write-Host "== Skipping Playwright 3D viewer check ($BaseUrl/health/live not reachable) ==" -ForegroundColor Yellow
        }
    }

    Write-Host "UNITE E2E GATE OK" -ForegroundColor Green
} finally {
    Pop-Location
}
