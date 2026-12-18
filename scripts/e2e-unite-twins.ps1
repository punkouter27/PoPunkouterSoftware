<#
.SYNOPSIS
    Runs the UNITE twin E2E tests: the same add behaviour -> train -> publish -> Playground flow on the Unitree R1,
    all on this PC or all on Azure.

.DESCRIPTION
    UNITE has one model, the owner's Unitree R1, which holds his real behaviours, runs and brains. The twins never create
    or delete a model: they add one behaviour named "E2E TEST twin <host>" (arm_wave skill), and clean up only what that
    behaviour made (its runs, its brain "unitree_r1_a5_e2e_test_twin_<host>_v1" and its Playground copy), by exact name.
    Both twins drive Chrome (Playwright) through UNITE Home and THE PLAYGROUND:
      1. Add the behaviour on the R1         4. Mark Complete (publish the brain; it is added to THE PLAYGROUND)
      2. Quick-test training                 5. Spawn it in THE PLAYGROUND: it loads and steps
      3. Watch it in 3D                      6. Clean up (Playground copy, then the behaviour with its runs and brain)

    -Local  runs on http://localhost:8000 and trains on THIS PC, in the hermetic sandbox (UNITE_SANDBOX=1, started here):
            behaviours live in memory, brains in a temp folder, the run archive and The Playground's copy are off Azure.
            It writes nothing to Azure. It stops any dev server already on :8000 and starts its own; it stops it again.
            Training needs the Python the site's laptop trainer uses: scripts/global/.local/envs/robottrain (MuJoCo,
            numpy, torch, onnx, onnxruntime, pyyaml, pillow), found in the repo or up to 5 folders above it.
            Without it the trainer falls back to 'uv run' and downloads those packages (slow, needs the network).
            The 3D player and The Playground need the R1's runtime (App_Data/global/unite_gallery/runtime/unitree_r1_a5.gen.js)
            to match its contract (v4: it contains bc754c0dd849d42e).
    -Azure  runs on the live site and trains on GOOGLE CLOUD. It costs one Quick-test Spot VM run (a few minutes of a small
            VM, cents), publishes the test brain to the shared brain store and removes it again, and keeps page loads to 3
            (AGENTS.md: live checks are light). It needs a saved Microsoft sign-in (-Login, valid ~8 h after last use), the
            deployed site on the current UNITE version, and 'az login' (Storage Blob Data Contributor on stpobrains) for
            the one cleanup the site cannot do itself: removing the published brain with unite/tools/brains.py remove.

.PARAMETER Login
    Open a browser on the Azure site, sign in, then close the browser: the sign-in is saved for -Azure.

.EXAMPLE
    pwsh ./scripts/e2e-unite-twins.ps1 -Login           # once, or when the saved sign-in expires
    pwsh ./scripts/e2e-unite-twins.ps1 -Local           # all on this PC, hermetic (~3-10 min)
    pwsh ./scripts/e2e-unite-twins.ps1 -Azure           # all in the cloud (~20-45 min)
    pwsh ./scripts/e2e-unite-twins.ps1 -Local -Headed -ScreenshotDir $env:TEMP\twins
#>
[CmdletBinding()]
param(
    [switch]$Local,
    [switch]$Azure,
    [switch]$Login,
    [switch]$Headed,
    [switch]$Edge,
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
$sandboxVars = 'UNITE_SANDBOX', 'UNITE_SANDBOX_DIR', 'UNITE_LOCAL_STORE', 'UNITE_SKIP_UE_ACCEPT', 'AzureBlobStorage__Endpoint', 'Playground__Store'

if (-not ($Local -or $Azure -or $Login)) { throw 'Pick -Local, -Azure and/or -Login.' }

Push-Location $repoRoot
$startedDev = $false
$sandboxDir = $null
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

    if ($Azure) {
        if (-not (Test-Path $statePath)) { throw "No saved Azure sign-in at $statePath. Run with -Login first." }
        $azUser = & az account show --query 'user.name' -o tsv 2>$null
        if ($LASTEXITCODE -ne 0) { throw "The Azure CLI is not signed in (the Azure twin removes its brain with it). Run 'az login' first." }
        Write-Host "Azure CLI (brain cleanup) signed in as $azUser" -ForegroundColor DarkGray
    }

    if ($Local) {
        # The trainer's Python: the same lookup as BehaviourLaptopTrainer / UniteToolRunner.FindLocalRobottrainPython.
        $py = $null
        $dir = Get-Item $repoRoot
        for ($i = 0; $i -lt 6 -and $dir; $i++) {
            $candidate = Join-Path $dir.FullName 'scripts\global\.local\envs\robottrain\Scripts\python.exe'
            if (Test-Path $candidate) { $py = $candidate; break }
            $dir = $dir.Parent
        }
        if ($py) { Write-Host "Laptop trainer Python: $py" -ForegroundColor DarkGray }
        else { Write-Host "No scripts/global/.local/envs/robottrain found: the trainer will use 'uv run' and download its packages (slow)." -ForegroundColor Yellow }

        # Always restart the dev server in the hermetic sandbox: one already running may talk to the real tables and stores.
        & pwsh -NoProfile -File (Join-Path $repoRoot 'scripts\run-dev.ps1') -Stop | Out-Null
        $sandboxDir = Join-Path ([IO.Path]::GetTempPath()) ('unite-twin-sandbox-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
        New-Item -ItemType Directory -Force $sandboxDir | Out-Null
        $env:UNITE_SANDBOX = '1'
        $env:UNITE_SANDBOX_DIR = $sandboxDir
        $env:UNITE_LOCAL_STORE = '1'
        $env:UNITE_SKIP_UE_ACCEPT = '1'
        $env:AzureBlobStorage__Endpoint = 'http://127.0.0.1:10000/devstoreaccount1'   # an emulator address: the run archive and blob Playground stay off Azure
        $env:Playground__Store = 'disk'
        Write-Host "Hermetic sandbox: $sandboxDir (no Azure writes)" -ForegroundColor Cyan

        Write-Host 'Starting the local dev site (scripts/run-dev.ps1)...' -ForegroundColor Cyan
        dotnet build (Join-Path $repoRoot 'src\PoPunkouterSoftware.Api\PoPunkouterSoftware.Api.csproj') -nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "Debug build failed ($LASTEXITCODE)" }
        $devLog = Join-Path $repoRoot 'artifacts\e2e-unite-twins-dev.log'
        New-Item -ItemType Directory -Force (Split-Path $devLog) | Out-Null
        Start-Process -FilePath 'pwsh' -ArgumentList @('-NoProfile', '-File', (Join-Path $repoRoot 'scripts\run-dev.ps1'), '-NoWatch', '-NoBuild') `
            -WorkingDirectory $repoRoot -RedirectStandardOutput $devLog -RedirectStandardError "$devLog.err" -WindowStyle Hidden | Out-Null
        $startedDev = $true
        $live = $false
        $deadline = (Get-Date).AddSeconds(180)
        do {
            Start-Sleep -Seconds 2
            try { $live = (Invoke-WebRequest "$localUrl/health/live" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200 } catch { $live = $false }
        } until ($live -or (Get-Date) -gt $deadline)
        if (-not $live) { throw "The local dev site did not answer $localUrl/health/live within 180 s (see $devLog)." }
        $env:E2E_SANDBOX_DIR = $sandboxDir
    }

    $twins = @(); if ($Local) { $twins += 'local' }; if ($Azure) { $twins += 'azure' }
    $env:E2E_UNITE_TWIN = $twins -join ','
    $env:E2E_LOCAL_URL = $localUrl
    $env:E2E_AZURE_URL = $azureUrl
    $env:E2E_AZURE_STATE = $statePath
    if ($Headed) { $env:HEADED = '1' } else { Remove-Item Env:HEADED -ErrorAction SilentlyContinue }
    if ($Chrome) { $env:BROWSER_CHANNEL = 'chrome' }
    elseif ($Edge -or $IsWindows) { $env:BROWSER_CHANNEL = 'msedge' }
    else { Remove-Item Env:BROWSER_CHANNEL -ErrorAction SilentlyContinue }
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
    'E2E_UNITE_TWIN', 'E2E_KEEP_ARTIFACTS', 'E2E_SCREENSHOT_DIR', 'E2E_SANDBOX_DIR' + $sandboxVars | ForEach-Object { Remove-Item "Env:$_" -ErrorAction SilentlyContinue }
    if ($startedDev) { & pwsh -NoProfile -File (Join-Path $repoRoot 'scripts\run-dev.ps1') -Stop | Out-Null }
    if ($sandboxDir -and -not $KeepArtifacts -and (Test-Path $sandboxDir)) { Remove-Item -Recurse -Force $sandboxDir -ErrorAction SilentlyContinue }
    Pop-Location
}
