<#
.SYNOPSIS
    Prunes local UNITE ML run artifacts, Python caches, and oversized factory logs.
.DESCRIPTION
    Keeps local disk footprint lean without touching git-tracked source files or active factory state.
    Defaults to keeping the last 3 days of run artifacts (-KeepDays 3). Pass -KeepDays 0 to wipe all local runs.
.EXAMPLE
    pwsh ./scripts/cleanup-runs.ps1 -WhatIf
    pwsh ./scripts/cleanup-runs.ps1 -KeepDays 3
    pwsh ./scripts/cleanup-runs.ps1 -KeepDays 0
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [int]$KeepDays = 3,
    [int]$MaxEventsLines = 500
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$cutoff = if ($KeepDays -le 0) { [DateTime]::MaxValue } else { (Get-Date).AddDays(-$KeepDays) }
$reclaimedBytes = [long]0

function Remove-OldItems {
    param([string]$RelPath, [switch]$All)
    $full = Join-Path $repoRoot $RelPath
    if (-not (Test-Path $full)) { return }
    $items = Get-ChildItem -Path $full -Force -ErrorAction SilentlyContinue
    foreach ($item in $items) {
        if (-not $All -and $item.LastWriteTime -gt $cutoff) { continue }
        $bytes = if ($item.PSIsContainer) {
            (Get-ChildItem -Path $item.FullName -Recurse -File -Force -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
        } else { $item.Length }
        if ($PSCmdlet.ShouldProcess($item.FullName, "Remove ($([math]::Round($bytes / 1MB, 2)) MB)")) {
            Remove-Item -Path $item.FullName -Recurse -Force -ErrorAction SilentlyContinue
            $script:reclaimedBytes += [long]$bytes
        }
    }
}

# 1. Local ML run outputs, factory seeds & pulled cloud tarballs
Remove-OldItems 'unite/cloud_runs'
Remove-OldItems 'unite/factory_seeds'
Remove-OldItems 'scripts/gcp/runs'
Remove-OldItems 'unite/behaviour_runs'
Remove-OldItems 'unite/accept_runs'
Remove-OldItems 'unite/runs'
Remove-OldItems 'runs'

# 2. Regenerable local caches
Remove-OldItems 'unite/.local/brains_cache' -All
Remove-OldItems '.ruff_cache' -All
Remove-OldItems '.pytest_cache' -All
Remove-OldItems '.mypy_cache' -All

# 3. Stale __pycache__ directories (excluding .venv / node_modules)
Get-ChildItem -Path $repoRoot -Recurse -Directory -Filter '__pycache__' -Force -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -notmatch '\\(\.venv|node_modules|\.git)\\' } |
    ForEach-Object {
        $bytes = (Get-ChildItem -Path $_.FullName -Recurse -File -Force -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
        if ($PSCmdlet.ShouldProcess($_.FullName, "Remove __pycache__ ($([math]::Round($bytes / 1KB, 1)) KB)")) {
            Remove-Item -Path $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
            $script:reclaimedBytes += [long]$bytes
        }
    }

# 4. Trim local UNITE factory event log if it grows past MaxEventsLines
$eventsPath = Join-Path $repoRoot 'scripts/global/.local/unite_factory/events.jsonl'
if (Test-Path $eventsPath) {
    $lines = Get-Content -Path $eventsPath -ErrorAction SilentlyContinue
    if ($lines.Count -gt $MaxEventsLines) {
        $before = (Get-Item $eventsPath).Length
        if ($PSCmdlet.ShouldProcess($eventsPath, "Trim from $($lines.Count) to $MaxEventsLines lines")) {
            $lines | Select-Object -Last $MaxEventsLines | Set-Content -Path $eventsPath -Encoding utf8
            $after = (Get-Item $eventsPath).Length
            $script:reclaimedBytes += [long]([math]::Max(0, $before - $after))
        }
    }
}

Write-Host ("Cleanup complete. Reclaimed {0:N2} MB." -f ($reclaimedBytes / 1MB))
