<#
.SYNOPSIS
  Refreshes the GLOBAL snapshot the /global pages read and, unless -NoPush, commits and
  pushes it so the live site shows it.

.DESCRIPTION
  0. uv run --script unite/tools/recheck_brains.py run   (brains graded under older pass rules, at most 45 min)
  0b. python unite/tools/brains.py pull-cloud   (brains marked Complete on the Azure site, and their run reports)
  1. python scripts/global/build_global_data.py   (crawl of every repo, about 2 minutes)
  2. commits ONLY src/PoPunkouterSoftware.Api/App_Data/global and unite/brains.json when they changed
  3. git fetch, rebase onto origin/master, push   (the push deploys; about 5 minutes)

  It never touches other files: anything else that is modified or staged in the repo stays
  exactly as it is. It does nothing unless the repo is on master. Used by the 07:00
  scheduled task (register_daily_refresh.ps1), the GPU queue and the benchmark runner. Log: scripts/global/.local/logs/refresh.log

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\global\refresh_and_push.ps1
  powershell -ExecutionPolicy Bypass -File scripts\global\refresh_and_push.ps1 -NoPush
  powershell -ExecutionPolicy Bypass -File scripts\global\refresh_and_push.ps1 -NoCrawl   # push config edits only
#>
param([switch]$NoPush, [switch]$NoCrawl)

# 'Continue': under Windows PowerShell 5.1 a native tool writing to stderr would otherwise stop
# the script; every step checks $LASTEXITCODE instead.
$ErrorActionPreference = 'Continue'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$snapshot = 'src/PoPunkouterSoftware.Api/App_Data/global'
$brainIndex = 'unite/brains.json'
$logDir = Join-Path $PSScriptRoot '.local\logs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$log = Join-Path $logDir 'refresh.log'

function Log($msg) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $msg
    Write-Host $line
    Add-Content -LiteralPath $log -Value $line
}

# The UNITE robottrain env has mujoco, onnxruntime and Pillow, which the gallery step needs.
$python = Join-Path $PSScriptRoot '.local\envs\robottrain\Scripts\python.exe'
if (-not (Test-Path $python)) { $python = 'python' }

Log "Refresh started (push: $(-not $NoPush), crawl: $(-not $NoCrawl))"
if (-not $NoCrawl) {
    # Re-check every brain graded under older pass rules (unite/tools/recheck_brains.py, owner 2026-12-05) before
    # the crawl reads their verdicts. Nothing to do on most mornings; capped so a rule change cannot hold up the refresh.
    # It writes only git-ignored run folders. Best effort: a failure here never stops the crawl.
    if (Get-Command uv -ErrorAction SilentlyContinue) {
        Push-Location $repo
        & uv run --script unite/tools/recheck_brains.py run --max-minutes 45 --status scripts/global/.local/recheck/status.json 2>&1 |
            ForEach-Object { Add-Content -LiteralPath $log -Value "  $_" }
        Pop-Location
        Log "Brain re-check finished (exit $LASTEXITCODE)."
    }

    # Brains marked Complete on the Azure site live in the brain store's own index until they are copied into git here
    # (owner 2026-12-10, option A). Before the crawl, so it reads them. Best effort: a failure never stops the crawl.
    Push-Location $repo
    & $python unite/tools/brains.py pull-cloud 2>&1 | ForEach-Object { Add-Content -LiteralPath $log -Value "  $_" }
    Pop-Location
    Log "Cloud brains pulled (exit $LASTEXITCODE)."

    # Models created on the Azure site live in stpobrains/creatures/ until copied into unite/creatures/ here.
    $pulledModels = @()
    Push-Location $repo
    $pullModelOut = & $python unite/tools/brains.py pull-cloud-models 2>&1
    $pullModelExit = $LASTEXITCODE
    Pop-Location
    foreach ($line in $pullModelOut) {
        Add-Content -LiteralPath $log -Value "  $line"
        if ($line -match '^\s+\+\s+([a-z][a-z0-9_]{1,31})$') {
            $pulledModels += "unite/creatures/$($Matches[1])"
        }
    }
    Log "Cloud models pulled ($($pulledModels.Count) new, exit $pullModelExit)."

    & $python (Join-Path $PSScriptRoot 'build_global_data.py') 2>&1 | ForEach-Object { Add-Content -LiteralPath $log -Value "  $_" }
    if ($LASTEXITCODE -ne 0) { Log "Crawl failed with exit code $LASTEXITCODE - nothing committed."; exit 1 }
    Log 'Crawl finished.'

    # Refresh Google Cloud credits (from BigQuery export once populated) and live Colab CU snapshot. Best effort.
    Push-Location $repo
    & $python (Join-Path $PSScriptRoot 'refresh_cloud_credits.py') 2>&1 | ForEach-Object { Add-Content -LiteralPath $log -Value "  $_" }
    Pop-Location
    Log "Cloud credits refreshed (exit $LASTEXITCODE)."
}
if ($NoPush) { Log 'Done (no push requested).'; exit 0 }

$branch = (& git -C $repo rev-parse --abbrev-ref HEAD).Trim()
if ($branch -ne 'master') { Log "Repo is on '$branch', not master - snapshot left uncommitted."; exit 1 }

$stagePaths = @($snapshot, $brainIndex) + $pulledModels
& git -C $repo add -- @stagePaths
& git -C $repo diff --cached --quiet -- @stagePaths
if ($LASTEXITCODE -eq 0) { Log 'Snapshot unchanged - nothing to commit.'; exit 0 }

$stamp = Get-Date -Format 'yyyy-MM-dd HH:mm'
& git -C $repo commit --quiet -m "Refresh GLOBAL snapshot $stamp" -- @stagePaths
if ($LASTEXITCODE -ne 0) { Log 'Commit failed.'; exit 1 }

& git -C $repo fetch --quiet origin
& git -C $repo rebase --autostash origin/master 2>&1 | ForEach-Object { Add-Content -LiteralPath $log -Value "  $_" }
if ($LASTEXITCODE -ne 0) {
    & git -C $repo rebase --abort 2>$null
    Log 'Rebase onto origin/master failed - the snapshot commit is local only. Resolve and push by hand.'
    exit 1
}
& git -C $repo push --quiet origin master 2>&1 | ForEach-Object { Add-Content -LiteralPath $log -Value "  $_" }
if ($LASTEXITCODE -ne 0) { Log 'Push failed - the snapshot commit is local only.'; exit 1 }
Log 'Pushed. The site redeploys in about 5 minutes.'
