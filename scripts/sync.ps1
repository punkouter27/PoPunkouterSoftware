<#
.SYNOPSIS
    Stage everything, commit, rebase on origin/master and push: the repo's own `git sync`, with a readable default
    message. Without -Message the subject is built from the diffstat, e.g.
    "scripts/run-dev.ps1, AGENTS.md +2 more (5 files, +40/-12)", instead of "..".

.EXAMPLE
    pwsh ./scripts/sync.ps1
    pwsh ./scripts/sync.ps1 -Message "fleet page shows the queue cost"
#>
[CmdletBinding()]
param([string]$Message)

$ErrorActionPreference = 'Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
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
    git rebase origin/master
    if ($LASTEXITCODE -ne 0) { Write-Host 'Rebase stopped on a conflict: resolve it, then git rebase --continue and push.' -ForegroundColor Red; exit 1 }
    git push origin HEAD:master
    exit $LASTEXITCODE
}
finally { Pop-Location }
