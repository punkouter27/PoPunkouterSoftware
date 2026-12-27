<#
.SYNOPSIS
    Runs the hermetic local UNITE worm E2E test (create worm -> add behaviour -> Start -> manual Train in Software Factory
    -> View 3D -> Mark Complete -> verify in The Playground -> cleanup).

.DESCRIPTION
    Starts PoPunkouterSoftware.Api in an isolated temporary sandbox (UNITE_SANDBOX=1, UNITE_LOCAL_STORE=1,
    UNITE_SKIP_UE_ACCEPT=1, Playground__Store=disk) on a dedicated port (default 8001), runs
    UniteWormWorkflowTests via Playwright, then stops the server and deletes the temp sandbox directory.
    Compatible with Windows PowerShell 5.1.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\e2e-unite-worm.ps1
    powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\e2e-unite-worm.ps1 -Headed -Chrome
#>
[CmdletBinding()]
param(
    [int]$Port = 8001,
    [switch]$Headed,
    [switch]$Chrome,
    [switch]$Edge,
    [switch]$KeepArtifacts
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$e2eProject = Join-Path $repoRoot 'tests\PoPunkouterSoftware.E2EUI\PoPunkouterSoftware.E2EUI.csproj'
$apiProject = Join-Path $repoRoot 'src\PoPunkouterSoftware.Api\PoPunkouterSoftware.Api.csproj'
$localUrl = "http://localhost:$Port"
$envVarsToClear = @(
    'UNITE_SANDBOX',
    'UNITE_SANDBOX_DIR',
    'UNITE_LOCAL_STORE',
    'UNITE_SKIP_UE_ACCEPT',
    'AzureBlobStorage__Endpoint',
    'Playground__Store',
    'ASPNETCORE_ENVIRONMENT',
    'ASPNETCORE_URLS',
    'E2E_UNITE_WORM',
    'E2E_LOCAL_URL',
    'E2E_SANDBOX_DIR',
    'HEADED',
    'BROWSER_CHANNEL',
    'E2E_KEEP_ARTIFACTS'
)

Push-Location $repoRoot
$serverProc = $null
$sandboxDir = $null
try {
    $owner = (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1).OwningProcess
    if ($owner) {
        $name = (Get-Process -Id $owner -ErrorAction SilentlyContinue).ProcessName
        throw "Port $Port is already in use by '$name' (PID $owner). Pass -Port or stop that process."
    }

    Write-Host 'Building PoPunkouterSoftware.E2EUI (Release)...' -ForegroundColor Cyan
    & dotnet build $e2eProject -c Release -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "E2EUI build failed ($LASTEXITCODE)" }

    Write-Host 'Building PoPunkouterSoftware.Api (Debug)...' -ForegroundColor Cyan
    & dotnet build $apiProject -c Debug -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "API Debug build failed ($LASTEXITCODE)" }

    $sandboxDir = Join-Path ([IO.Path]::GetTempPath()) ('unite-worm-sandbox-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Force $sandboxDir | Out-Null
    Write-Host "Hermetic sandbox: $sandboxDir (port $Port, no Azure writes)" -ForegroundColor Cyan

    $env:UNITE_SANDBOX = '1'
    $env:UNITE_SANDBOX_DIR = $sandboxDir
    $env:UNITE_LOCAL_STORE = '1'
    $env:UNITE_SKIP_UE_ACCEPT = '1'
    $env:AzureBlobStorage__Endpoint = 'http://127.0.0.1:10000/devstoreaccount1'
    $env:Playground__Store = 'disk'
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:ASPNETCORE_URLS = $localUrl

    $logDir = Join-Path $repoRoot 'artifacts'
    New-Item -ItemType Directory -Force $logDir | Out-Null
    $devLog = Join-Path $logDir 'e2e-unite-worm-api.log'
    $devErr = "$devLog.err"

    $serverProc = Start-Process -FilePath 'dotnet' `
        -ArgumentList @('run', '--no-build', '--no-launch-profile', '--project', $apiProject) `
        -WorkingDirectory $repoRoot `
        -RedirectStandardOutput $devLog `
        -RedirectStandardError $devErr `
        -WindowStyle Hidden `
        -PassThru

    $live = $false
    $deadline = (Get-Date).AddSeconds(180)
    do {
        Start-Sleep -Seconds 2
        if ($serverProc.HasExited) {
            $errText = if (Test-Path $devErr) { Get-Content $devErr -Raw } else { '' }
            throw "PoPunkouterSoftware.Api exited early (code $($serverProc.ExitCode)). See $devLog. $errText"
        }
        try {
            $live = (Invoke-WebRequest "$localUrl/health/live" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200
        }
        catch {
            $live = $false
        }
    } until ($live -or (Get-Date) -gt $deadline)

    if (-not $live) {
        throw "PoPunkouterSoftware.Api did not answer $localUrl/health/live within 180 s (see $devLog)."
    }

    $env:E2E_UNITE_WORM = '1'
    $env:E2E_LOCAL_URL = $localUrl
    $env:E2E_SANDBOX_DIR = $sandboxDir
    if ($Headed) { $env:HEADED = '1' } else { Remove-Item Env:HEADED -ErrorAction SilentlyContinue }
    if ($Chrome) { $env:BROWSER_CHANNEL = 'chrome' }
    elseif ($Edge -or ($env:OS -eq 'Windows_NT')) { $env:BROWSER_CHANNEL = 'msedge' }
    else { Remove-Item Env:BROWSER_CHANNEL -ErrorAction SilentlyContinue }
    if ($KeepArtifacts) { $env:E2E_KEEP_ARTIFACTS = '1' } else { Remove-Item Env:E2E_KEEP_ARTIFACTS -ErrorAction SilentlyContinue }

    Write-Host "Running UniteWormWorkflowTests against $localUrl..." -ForegroundColor Cyan
    $lines = @()
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & dotnet test $e2eProject -c Release --no-build --filter 'FullyQualifiedName~UniteWormWorkflowTests' --logger 'console;verbosity=detailed' 2>&1 |
            ForEach-Object {
                $line = $_.ToString()
                $lines += $line
                Write-Host $line
            }
        $exit = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $prevEap
    }
    $joined = $lines -join "`n"
    if ($exit -ne 0) { throw "UNITE worm E2E test failed (exit $exit)." }
    if ($joined -notmatch 'Passed:\s*1\b') { throw 'UniteWormWorkflowTests did not report Passed: 1 (check output for [SKIP]).' }
    Write-Host 'UNITE worm E2E test passed and cleaned up.' -ForegroundColor Green
}
finally {
    if ($serverProc -and -not $serverProc.HasExited) {
        & taskkill /PID $serverProc.Id /T /F 2>&1 | Out-Null
    }
    foreach ($v in $envVarsToClear) {
        Remove-Item "Env:$v" -ErrorAction SilentlyContinue
    }
    if ($sandboxDir -and -not $KeepArtifacts -and (Test-Path $sandboxDir)) {
        Remove-Item -Recurse -Force $sandboxDir -ErrorAction SilentlyContinue
    }
    Pop-Location
}
