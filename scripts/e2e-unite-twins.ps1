<#
.SYNOPSIS
    Runs the UNITE twin E2E tests: the same create -> train -> publish -> Playground flow, all on this PC or all on Azure.

.DESCRIPTION
    Both twins drive Chrome (Playwright) through UNITE Home and THE PLAYGROUND:
      1. Build a 3-segment worm from code      4. Watch it in 3D, Mark Complete
      2. Add "Move forward"                     5. Export to Playground
      3. Quick-test training                    6. Spawn it in THE PLAYGROUND: it loads and moves
      7. Clean up (model, runs, Playground copy and, on Azure, the cloud-published brain)

    -Local  runs on http://localhost:8000 (started here if needed) and trains on THIS LAPTOP.
    -Azure  runs on the live site and trains on GOOGLE CLOUD. It costs a short Spot VM run, needs a saved
            Microsoft sign-in (-Login, valid ~8 h after last use) and keeps page loads to 3 (AGENTS.md: live checks are light).
    Cleanup uses the Azure CLI ('az login'): Storage Blob Data Contributor on stpopunkoutersoftware2 (and stpobrains for -Azure).

.PARAMETER Login
    Open a browser on the Azure site, sign in, then close the browser: the sign-in is saved for -Azure.

.PARAMETER Full
    Train for real instead of a Quick test, and require the worm to crawl (>= 0.05 m/s) in THE PLAYGROUND.
    Hours of training (laptop) or a full Google Cloud Spot run (Azure).

.EXAMPLE
    pwsh ./scripts/e2e-unite-twins.ps1 -Login           # once, or when the saved sign-in expires
    pwsh ./scripts/e2e-unite-twins.ps1 -Local           # all on the laptop (~5-15 min)
    pwsh ./scripts/e2e-unite-twins.ps1 -Azure           # all in the cloud (~20-45 min)
    pwsh ./scripts/e2e-unite-twins.ps1 -Local -Azure -Headed
    pwsh ./scripts/e2e-unite-twins.ps1 -Local -Full     # a real training run: the worm must learn to crawl
#>
[CmdletBinding()]
param(
    [switch]$Local,
    [switch]$Azure,
    [switch]$Login,
    [switch]$Full,
    [switch]$Headed,
    [switch]$Chrome,
    [switch]$KeepArtifacts,
    [string]$ScreenshotDir
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot 'tests\PoPunkouterSoftware.E2EUI\PoPunkouterSoftware.E2EUI.csproj'
$playwright = Join-Path $repoRoot 'tests\PoPunkouterSoftware.E2EUI\bin\Release\net10.0\playwright.ps1'
$localUrl = if ($env:E2E_LOCAL_URL) { $env:E2E_LOCAL_URL } else { 'http://localhost:8000' }
$azureUrl = if ($env:E2E_AZURE_URL) { $env:E2E_AZURE_URL } else { 'https://app-popunkoutersoftware2.azurewebsites.net' }
$statePath = if ($env:E2E_AZURE_STATE) { $env:E2E_AZURE_STATE } else { Join-Path $env:LOCALAPPDATA 'PoPunkouterSoftware\e2e-azure-auth.json' }

if (-not ($Local -or $Azure -or $Login)) { throw 'Pick -Local, -Azure and/or -Login.' }

Push-Location $repoRoot
$startedDev = $false
try {
    dotnet build $project -c Release -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "E2EUI build failed ($LASTEXITCODE)" }

    if ($Login) {
        New-Item -ItemType Directory -Force (Split-Path $statePath) | Out-Null
        Write-Host "Sign in on the Azure site in the browser that opens, wait for UNITE Home, then CLOSE the browser." -ForegroundColor Cyan
        & pwsh -NoProfile -File $playwright codegen '--save-storage' $statePath "$azureUrl/global/home"
        if (-not (Test-Path $statePath)) { throw "No sign-in was saved to $statePath." }
        Write-Host "Saved the Azure sign-in to $statePath" -ForegroundColor Green
    }

    if (-not ($Local -or $Azure)) { return }

    $azUser = & az account show --query 'user.name' -o tsv 2>$null
    if ($LASTEXITCODE -ne 0) { throw "The Azure CLI is not signed in (the twins clean up with it). Run 'az login' first." }
    Write-Host "Azure CLI (cleanup) signed in as $azUser" -ForegroundColor DarkGray

    if ($Local) {
        $live = $false
        try { $live = (Invoke-WebRequest "$localUrl/health/live" -UseBasicParsing -TimeoutSec 3).StatusCode -eq 200 } catch { $live = $false }
        if (-not $live) {
            Write-Host 'Starting the local dev site (scripts/run-dev.ps1)...' -ForegroundColor Cyan
            dotnet build (Join-Path $repoRoot 'src\PoPunkouterSoftware.Api\PoPunkouterSoftware.Api.csproj') -nologo -v q
            if ($LASTEXITCODE -ne 0) { throw "Debug build failed ($LASTEXITCODE)" }
            $devLog = Join-Path $repoRoot 'artifacts\e2e-unite-twins-dev.log'
            New-Item -ItemType Directory -Force (Split-Path $devLog) | Out-Null
            Start-Process -FilePath 'pwsh' -ArgumentList @('-NoProfile', '-File', (Join-Path $repoRoot 'scripts\run-dev.ps1'), '-NoWatch', '-NoBuild') `
                -WorkingDirectory $repoRoot -RedirectStandardOutput $devLog -RedirectStandardError "$devLog.err" -WindowStyle Hidden | Out-Null
            $startedDev = $true
            $deadline = (Get-Date).AddSeconds(180)
            do {
                Start-Sleep -Seconds 2
                try { $live = (Invoke-WebRequest "$localUrl/health/live" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200 } catch { $live = $false }
            } until ($live -or (Get-Date) -gt $deadline)
            if (-not $live) { throw "The local dev site did not answer $localUrl/health/live within 180 s (see $devLog)." }
        }
        if ($env:UNITE_SANDBOX -eq '1') { throw 'UNITE_SANDBOX=1 is set: the local twin must use the real brain store. Clear it and restart run-dev.ps1.' }
    }

    if ($Azure -and -not (Test-Path $statePath)) { throw "No saved Azure sign-in at $statePath. Run with -Login first." }

    $twins = @(); if ($Local) { $twins += 'local' }; if ($Azure) { $twins += 'azure' }
    $env:E2E_UNITE_TWIN = $twins -join ','
    $env:E2E_LOCAL_URL = $localUrl
    $env:E2E_AZURE_URL = $azureUrl
    $env:E2E_AZURE_STATE = $statePath
    if ($Headed) { $env:HEADED = '1' } else { Remove-Item Env:HEADED -ErrorAction SilentlyContinue }
    if ($Chrome) { $env:BROWSER_CHANNEL = 'chrome' } else { Remove-Item Env:BROWSER_CHANNEL -ErrorAction SilentlyContinue }
    if ($Full) { $env:E2E_TWIN_FULL = '1' } else { Remove-Item Env:E2E_TWIN_FULL -ErrorAction SilentlyContinue }
    if ($KeepArtifacts) { $env:E2E_KEEP_ARTIFACTS = '1' } else { Remove-Item Env:E2E_KEEP_ARTIFACTS -ErrorAction SilentlyContinue }
    if ($ScreenshotDir) { $env:E2E_SCREENSHOT_DIR = $ScreenshotDir } else { Remove-Item Env:E2E_SCREENSHOT_DIR -ErrorAction SilentlyContinue }

    Write-Host "Running UNITE twin(s): $($env:E2E_UNITE_TWIN)" -ForegroundColor Cyan
    $lines = @()
    & dotnet test $project -c Release --no-build --filter 'FullyQualifiedName~UniteTwinWorkflowTests' --logger 'console;verbosity=detailed' 2>&1 |
        ForEach-Object { $line = $_.ToString(); $lines += $line; Write-Host $line }
    $exit = $LASTEXITCODE
    $joined = $lines -join "`n"
    if ($exit -ne 0) { throw "UNITE twin test(s) failed (exit $exit)." }
    if ($joined -notmatch "Passed:\s*$($twins.Count)\b") { throw 'Not every chosen twin ran and passed (check the output for [SKIP]).' }
    Write-Host "UNITE twin(s) passed and cleaned up: $($env:E2E_UNITE_TWIN)" -ForegroundColor Green
}
finally {
    'E2E_UNITE_TWIN', 'E2E_KEEP_ARTIFACTS', 'E2E_TWIN_FULL', 'E2E_SCREENSHOT_DIR' | ForEach-Object { Remove-Item "Env:$_" -ErrorAction SilentlyContinue }
    if ($startedDev) { & pwsh -NoProfile -File (Join-Path $repoRoot 'scripts\run-dev.ps1') -Stop | Out-Null }
    Pop-Location
}
