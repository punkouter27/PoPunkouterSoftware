<#
.SYNOPSIS
    The CODECONSISTANT UI audit in one command: every route in tests/routes.json at 1280 and 390 px in Chromium
    with GPU flags (headless by default; pass -Headed for a visible window) — console/page/iframe errors, failed
    requests, #blazor-error-ui, WebGPU + WebGL2, sideways scroll, the version stamp, axe serious/critical — with
    a screenshot per load and audit.json.

.DESCRIPTION
    Local (default): publishes Release to a temp folder, starts it on a free port (Development, pinger and outside
    probes off, the local scan or the anonymised fixture), audits headless (avoids Windows headed-window 390px
    scrollbar false positives), stops it. -Live audits the live site instead, within the F1 budget.

.EXAMPLE
    pwsh ./scripts/audit-ui.ps1                  # local, headless (default), -Out defaults to a temp folder
    pwsh ./scripts/audit-ui.ps1 -Headed          # visible Chromium window
    pwsh ./scripts/audit-ui.ps1 -Live -Out C:\temp\live-after
#>
[CmdletBinding()]
param(
    [string]$Out = (Join-Path ([IO.Path]::GetTempPath()) "popunkoutersoftware-audit-$(Get-Date -Format yyMMdd-HHmmss)"),
    [switch]$Headed,
    [switch]$Headless,
    [switch]$Live
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$routes = Join-Path $repoRoot 'tests/routes.json'
$program = Join-Path $PSScriptRoot 'audit-ui/audit.cs'
$mode = @(); if ($Headed -and -not $Headless) { $mode += 'headed' }

if ($Live) {
    dotnet run $program -- 'https://app-popunkoutersoftware2.azurewebsites.net' $Out $routes live
    exit $LASTEXITCODE
}

$publish = Join-Path ([IO.Path]::GetTempPath()) 'popunkoutersoftware-audit-app'
Remove-Item -Recurse -Force $publish -ErrorAction SilentlyContinue
dotnet publish (Join-Path $repoRoot 'src/PoPunkouterSoftware.Api/PoPunkouterSoftware.Api.csproj') -c Release -o $publish
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }
$scan = Join-Path $publish 'App_Data/azure-full-report.json'
New-Item -ItemType Directory -Force (Split-Path $scan) | Out-Null
$localScan = Join-Path $repoRoot 'src/PoPunkouterSoftware.Api/App_Data/azure-full-report.json'
Copy-Item ($(if (Test-Path $localScan) { $localScan } else { Join-Path $repoRoot 'tests/fixtures/azure-full-report.json' })) $scan

$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
$listener.Start(); $port = $listener.LocalEndpoint.Port; $listener.Stop()
$baseUrl = "http://localhost:$port"

$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ASPNETCORE_URLS = $baseUrl
$env:Pinger__Enabled = 'false'
$env:Diag__ProbeServices = 'false'
$app = Start-Process -FilePath (Join-Path $publish 'PoPunkouterSoftware.Api.exe') -WorkingDirectory $publish `
    -RedirectStandardOutput (Join-Path $publish 'app.out.log') -RedirectStandardError (Join-Path $publish 'app.err.log') -PassThru
try {
    $deadline = (Get-Date).AddSeconds(180)
    do {
        Start-Sleep -Seconds 2
        try { $ok = (Invoke-WebRequest "$baseUrl/health/live" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200 } catch { $ok = $false }
    } until ($ok -or (Get-Date) -gt $deadline)
    if (-not $ok) { throw "The published app did not answer $baseUrl/health/live (see $publish\app.err.log)" }

    dotnet run $program -- $baseUrl $Out $routes @mode
    $code = $LASTEXITCODE
    Write-Host "Screenshots and audit.json: $Out"
}
finally {
    Stop-Process -Id $app.Id -Force -ErrorAction SilentlyContinue
}
exit $code
