<#
.SYNOPSIS
    Stage changes (with stray-file guard), optionally verify, commit, rebase on origin/master and push:
    the repo's own `git sync`, with a readable default message built from the diffstat.

.EXAMPLE
    pwsh ./scripts/sync.ps1
    pwsh ./scripts/sync.ps1 -Message "fleet page shows the queue cost"
    pwsh ./scripts/sync.ps1 -DryRun
    pwsh ./scripts/sync.ps1 -Verify
#>
[CmdletBinding()]
param(
    [string]$Message,
    [switch]$DryRun,
    [switch]$Verify,
    [switch]$AllowStray
)

$ErrorActionPreference = 'Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    # Guard against staging accidental runtime/temp files.
    $strayPattern = '(^|/)\.run-dev\.pid$|(^|/)\.pytest_cache(/|$)|(^|/)\.ruff_cache(/|$)|\.tmp$|\.bak$|\.log$|(^|/)Thumbs\.db$'
    $statusLines = @(git status --porcelain)
    $stray = @($statusLines | ForEach-Object {
        if ($_.Length -gt 3) {
            $p = $_.Substring(3).Trim().Trim('"')
            if ($p -match ' -> ') { $p = ($p -split ' -> ')[-1].Trim('"') }
            if ($p -match $strayPattern) { $p }
        }
    } | Where-Object { $_ })

    if ($stray.Count -gt 0) {
        Write-Host 'Warning: suspicious stray/temp files detected in working tree:' -ForegroundColor Yellow
        $stray | ForEach-Object { Write-Host "  - $_" -ForegroundColor Yellow }
        if (-not $AllowStray -and -not $DryRun) {
            throw 'Refusing to stage stray files automatically. Clean them up, add them to .gitignore, or rerun with -AllowStray.'
        }
    }

    if ($DryRun) {
        Write-Host 'Dry run: files that would be staged:' -ForegroundColor Cyan
        if ($statusLines.Count -eq 0) { Write-Host '  (none)' } else { $statusLines | ForEach-Object { Write-Host "  $_" } }
        return
    }

    if ($Verify) {
        pwsh -NoProfile -File (Join-Path $PSScriptRoot 'verify.ps1') -Fast
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }

    git add -A
    $files = @(git diff --cached --name-only)
    if (-not $files) { Write-Host 'Nothing to commit.'; return }

    if (-not $Message) {
        $added = 0; $removed = 0
        foreach ($line in git diff --cached --numstat) {
            $a, $r, $null = $line -split "`t"
            if ($a -match '^\d+$') { $added += [int]$a; $removed += [int]$r }
        }
        # The two most-changed files name the commit; the counts say how big it is.
        $top = git diff --cached --numstat | ForEach-Object {
            $a, $r, $f = $_ -split "`t"
            [pscustomobject]@{ File = $f; Lines = ([int]($a -replace '-', '0')) + ([int]($r -replace '-', '0')) }
        } | Sort-Object Lines -Descending | Select-Object -First 2 -ExpandProperty File
        $more = if ($files.Count -gt 2) { " +$($files.Count - 2) more" } else { '' }
        $Message = "$($top -join ', ')$more ($($files.Count) files, +$added/-$removed)"
    }

    git commit -m $Message
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    git fetch origin
    git rebase --autostash origin/master
    if ($LASTEXITCODE -ne 0) { Write-Host 'Rebase stopped on a conflict: resolve it, then git rebase --continue and push.' -ForegroundColor Red; exit 1 }
    git push origin HEAD:master
    exit $LASTEXITCODE
}
finally { Pop-Location }
