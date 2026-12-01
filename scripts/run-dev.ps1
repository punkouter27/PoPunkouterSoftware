<#
.SYNOPSIS
    Runs the app locally the safe way: kills any stale instance first, pins the
    Development environment, and uses dotnet watch for hot reload.

.DESCRIPTION
    Fixes the three footguns that make a bare `dotnet run` hang or misbehave here:

    1. A previous PoPunkouterSoftware.Api.exe still running keeps port 8000 and the build
       output DLLs locked — the next build stalls on MSB3026 file-lock retries for ~30s
       and then fails, and a half-replaced wwwroot leaves the browser with WASM 404s /
       SRI integrity errors (the page hangs on the loading skeleton forever).
    2. `dotnet run --no-launch-profile` defaults to ASPNETCORE_ENVIRONMENT=Production,
       which silently attaches your local run to the PRODUCTION Key Vault, table
       storage endpoint, and Application Insights.
    3. Without the launch profile the app also binds :5000, colliding with whatever
       else is on the default Kestrel port instead of the expected :8000.

.EXAMPLE
    ./scripts/run-dev.ps1            # kill stale instance, watch-run on :8000
    ./scripts/run-dev.ps1 -NoWatch   # plain dotnet run instead of watch
    ./scripts/run-dev.ps1 -Stop      # stop the server this script started (PID in .run-dev.pid)
#>
[CmdletBinding()]
param(
    [switch]$NoWatch,
    [int]$Port = 8000,
    # Stop the dev server this script started (and any instance built from this repo), then exit.
    [switch]$Stop
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot 'src/PoPunkouterSoftware.Api/PoPunkouterSoftware.Api.csproj'
$pidFile = Join-Path $repoRoot '.run-dev.pid'
$srcRoot = Join-Path $repoRoot 'src'

# Only this repo's own build outputs count as stale: an E2E or audit run from a temp publish is left alone.
function Stop-RepoInstances {
    if (Test-Path $pidFile) {
        $old = Get-Content $pidFile -ErrorAction SilentlyContinue
        if ($old -and (Get-Process -Id $old -ErrorAction SilentlyContinue)) {
            Write-Host "Stopping the dev server started by run-dev.ps1 (PID $old) and its children..." -ForegroundColor Yellow
            taskkill /PID $old /T /F | Out-Null
        }
        Remove-Item $pidFile -Force -ErrorAction SilentlyContinue
    }
    Get-Process -Name 'PoPunkouterSoftware.Api' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($srcRoot, [StringComparison]::OrdinalIgnoreCase) } |
        ForEach-Object {
            Write-Host "Stopping stale PoPunkouterSoftware.Api instance (PID $($_.Id))..." -ForegroundColor Yellow
            Stop-Process -Id $_.Id -Force
        }
}

if ($Stop) { Stop-RepoInstances; return }

# ── 1. Kill any stale instance of this repo holding the port or the build outputs ─────
Stop-RepoInstances
# Anything else squatting on the port is a hard error — don't silently fight it.
$owner = (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1).OwningProcess
if ($owner) {
    $name = (Get-Process -Id $owner -ErrorAction SilentlyContinue).ProcessName
    throw "Port $Port is in use by '$name' (PID $owner). Stop it first or pass -Port."
}

# ── 2. Pin the Development environment and the expected URL ──────────────────
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ASPNETCORE_URLS = "http://localhost:$Port"

# ── 3. Azurite must be up (AzureTableStorage uses UseDevelopmentStorage=true) ─
$azurite = Test-NetConnection -ComputerName 127.0.0.1 -Port 10002 -WarningAction SilentlyContinue
if (-not $azurite.TcpTestSucceeded) {
    Write-Host 'Azurite (table :10002) is not reachable — starting docker compose...' -ForegroundColor Yellow
    docker compose -f (Join-Path $repoRoot 'docker-compose.yml') up -d azurite
}

Write-Host "Starting PoPunkouterSoftware (Development) on http://localhost:$Port  (stop: ./scripts/run-dev.ps1 -Stop)" -ForegroundColor Green
$PID | Set-Content $pidFile
try {
    if ($NoWatch) {
        dotnet run --project $project
    } else {
        dotnet watch --project $project run
    }
}
finally {
    Remove-Item $pidFile -Force -ErrorAction SilentlyContinue
}
