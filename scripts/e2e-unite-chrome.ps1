<#
.SYNOPSIS
    Runs the complete 6-step UNITE workflow purely through Chrome (Playwright) and cleans up after itself.

.DESCRIPTION
    Drives Chrome through all 6 UNITE steps on localhost:8000:
      1. /global/discover   — Create a non-skinned 3-segment worm from code + verify 3D preview + build UNITE contract
      2. /global/behaviours — Add the Crawl behaviour and pick it
      3. /global/start      — Start laptop training (uses local robottrain Python + captured train.log)
      4. /global/training   — Receive live SignalR push updates until Finished and click View in 3D
      5. /global/results    — Verify contract, Watch live 3D WASM+ONNX player, Mark Complete
      6. /global/export     — Adopt & Export to PoBasketballUnreal with UE5 presets + Prove it works in the app
      7. Cleanup            — Delete model via Step 1 UI, purge sandbox/test artifacts, revert PoBasketballUnreal

    By default runs in hermetic Sandbox mode (~60-90 s, zero Azure Table or Blob mutations).
    Pass -FullRelease to run full release-tier GPU training + live Azure stpobrains + headless UE 5.8 accept_brain.ps1.

.PARAMETER FullRelease
    Disable sandbox mode and run full 10M+ step release training, live Azure stpobrains publish/fetch, and UE 5.8 acceptance.

.PARAMETER Headed
    Show the Chrome window while the test runs.

.PARAMETER Chrome
    Drive installed Google Chrome (BROWSER_CHANNEL=chrome) instead of Playwright's bundled Chromium.

.PARAMETER KeepArtifacts
    Skip cleanup after the test finishes (useful for debugging).

.EXAMPLE
    pwsh ./scripts/e2e-unite-chrome.ps1                   # fast hermetic sandbox (~90 s, zero cloud side effects)
    pwsh ./scripts/e2e-unite-chrome.ps1 -Headed -Chrome   # watch it live in Google Chrome
    pwsh ./scripts/e2e-unite-chrome.ps1 -FullRelease      # full GPU release + Azure + UE 5.8 acceptance
#>
[CmdletBinding()]
param(
    [switch]$FullRelease,
    [switch]$Headed,
    [switch]$Chrome,
    [switch]$KeepArtifacts
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$baseUrl = 'http://localhost:8000'
$sandboxDir = $null

Push-Location $repoRoot
$startedDev = $false
try {
    if ($FullRelease) {
        Remove-Item Env:UNITE_SANDBOX -ErrorAction SilentlyContinue
        Remove-Item Env:UNITE_SANDBOX_DIR -ErrorAction SilentlyContinue
        Remove-Item Env:UNITE_LOCAL_STORE -ErrorAction SilentlyContinue
        Remove-Item Env:UNITE_SKIP_UE_ACCEPT -ErrorAction SilentlyContinue

        $azOut = & az account show --query 'user.name' -o tsv 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "Azure CLI is not signed in (required by -FullRelease on stpobrains). Run 'az login' first.`n$azOut"
        }
        Write-Host "FullRelease mode — Azure CLI signed in as: $($azOut.Trim())" -ForegroundColor Cyan
    } else {
        $sandboxDir = Join-Path ([IO.Path]::GetTempPath()) ("unite-sandbox-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
        New-Item -ItemType Directory -Force $sandboxDir | Out-Null
        $env:UNITE_SANDBOX = '1'
        $env:UNITE_SANDBOX_DIR = $sandboxDir
        $env:UNITE_LOCAL_STORE = '1'
        $env:UNITE_SKIP_UE_ACCEPT = '1'
        Write-Host "Hermetic Sandbox mode — isolated dir: $sandboxDir (zero cloud writes)" -ForegroundColor Cyan

        # Ensure any non-sandbox dev server on :8000 is restarted with UNITE_SANDBOX=1.
        & pwsh -NoProfile -File (Join-Path $repoRoot 'scripts\run-dev.ps1') -Stop | Out-Null
    }

    $live = $false
    try {
        $live = (Invoke-WebRequest "$baseUrl/health/live" -UseBasicParsing -TimeoutSec 3).StatusCode -eq 200
    } catch { $live = $false }

    if (-not $live) {
        Write-Host 'Pre-building local dev site (Debug) so run-dev.ps1 starts quickly...' -ForegroundColor Cyan
        dotnet build (Join-Path $repoRoot 'src\PoPunkouterSoftware.Api\PoPunkouterSoftware.Api.csproj')
        if ($LASTEXITCODE -ne 0) { throw "Debug build failed ($LASTEXITCODE)" }

        Write-Host 'Starting local dev site (scripts/run-dev.ps1 -NoWatch)...' -ForegroundColor Cyan
        $devLog = Join-Path $repoRoot 'artifacts\e2e-unite-chrome-dev.log'
        New-Item -ItemType Directory -Force (Split-Path $devLog) | Out-Null
        Start-Process -FilePath 'pwsh' `
            -ArgumentList @('-NoProfile', '-File', (Join-Path $repoRoot 'scripts\run-dev.ps1'), '-NoWatch', '-NoBuild') `
            -WorkingDirectory $repoRoot `
            -RedirectStandardOutput $devLog `
            -RedirectStandardError "$devLog.err" `
            -WindowStyle Hidden | Out-Null
        $startedDev = $true

        $deadline = (Get-Date).AddSeconds(180)
        do {
            Start-Sleep -Seconds 2
            try { $live = (Invoke-WebRequest "$baseUrl/health/live" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200 } catch { $live = $false }
        } until ($live -or (Get-Date) -gt $deadline)

        if (-not $live) {
            throw "Local dev site did not come up at $baseUrl/health/live within 180 s (see $devLog and $devLog.err)."
        }
        Write-Host "Local dev site ready at $baseUrl" -ForegroundColor Green
    } else {
        Write-Host "Reusing running local dev site at $baseUrl" -ForegroundColor DarkGray
    }

    $env:BASE_URL = $baseUrl
    $env:E2E_UNITE_WORKFLOW = '1'
    if ($Headed) { $env:HEADED = '1' } else { Remove-Item Env:HEADED -ErrorAction SilentlyContinue }
    if ($Chrome) { $env:BROWSER_CHANNEL = 'chrome' } else { Remove-Item Env:BROWSER_CHANNEL -ErrorAction SilentlyContinue }
    if ($KeepArtifacts) { $env:E2E_KEEP_ARTIFACTS = '1' } else { Remove-Item Env:E2E_KEEP_ARTIFACTS -ErrorAction SilentlyContinue }

    Write-Host 'Running complete UNITE 6-step Chrome E2E workflow...' -ForegroundColor Cyan
    $testLines = @()
    & dotnet test (Join-Path $repoRoot 'tests\PoPunkouterSoftware.E2EUI\PoPunkouterSoftware.E2EUI.csproj') `
        -c Release `
        --filter 'FullyQualifiedName~UniteCompleteWorkflowTests' `
        --logger 'console;verbosity=detailed' 2>&1 | ForEach-Object {
            $line = $_.ToString()
            $testLines += $line
            Write-Host $line
        }
    $exit = $LASTEXITCODE
    $joined = ($testLines -join "`n")
    if ($exit -ne 0) {
        throw "UniteCompleteWorkflowTests failed (exit $exit)"
    }
    if ($joined -match 'Skipped:\s*[1-9]' -or $joined -notmatch 'Passed:\s*[1-9]') {
        throw "UniteCompleteWorkflowTests did not execute and pass (check output for [SKIP])."
    }

    Write-Host 'COMPLETE UNITE CHROME E2E WORKFLOW PASSED & CLEANED UP' -ForegroundColor Green
}
finally {
    Remove-Item Env:E2E_UNITE_WORKFLOW -ErrorAction SilentlyContinue
    Remove-Item Env:E2E_KEEP_ARTIFACTS -ErrorAction SilentlyContinue
    Remove-Item Env:UNITE_SANDBOX -ErrorAction SilentlyContinue
    Remove-Item Env:UNITE_SANDBOX_DIR -ErrorAction SilentlyContinue
    Remove-Item Env:UNITE_LOCAL_STORE -ErrorAction SilentlyContinue
    Remove-Item Env:UNITE_SKIP_UE_ACCEPT -ErrorAction SilentlyContinue
    if ($startedDev) {
        Write-Host 'Stopping local dev site...' -ForegroundColor DarkGray
        & pwsh -NoProfile -File (Join-Path $repoRoot 'scripts\run-dev.ps1') -Stop | Out-Null
    }
    if ($sandboxDir -and -not $KeepArtifacts -and (Test-Path $sandboxDir)) {
        Remove-Item -Recurse -Force $sandboxDir -ErrorAction SilentlyContinue
    }
    Pop-Location
}
