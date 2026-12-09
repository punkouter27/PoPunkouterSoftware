<#
.SYNOPSIS
    Start-to-finish E2E test for non-skinned programmatic UNITE models:
      1. Calls the live Azure AI Foundry generator (/api/global/models/generate) to design an articulated folding chair
      2. Saves & checks it in UNITE (no skin.glb)
      3. Trains it to walk forward on the NVIDIA GPU (MuJoCo Warp)
      4. Packages the verified UNITE brain bundle + UE5 presets
      5. Deploys to PoBasketballUnreal and verifies randomized forward walking on both the MuJoCo court and live UE 5.8.

.EXAMPLE
    pwsh ./scripts/e2e-folding-chair.ps1
    pwsh ./scripts/e2e-folding-chair.ps1 -Release
    pwsh ./scripts/e2e-folding-chair.ps1 -Cleanup
#>
[CmdletBinding()]
param(
    [switch]$Release,
    [switch]$Cleanup,
    [switch]$SkipUe,
    [int]$Iters = 0
)
$ErrorActionPreference = "Stop"
$Repo = Split-Path -Parent $PSScriptRoot
Push-Location $Repo
try {
    $py = Join-Path $Repo "scripts\global\.local\envs\robottrain\Scripts\python.exe"
    $argsList = @("docs\unite\tools\test_folding_chair_e2e.py")
    if ($Release) { $argsList += "--release" }
    if ($Cleanup) { $argsList += "--cleanup" }
    if ($SkipUe) { $argsList += "--skip-ue" }
    if ($Iters -gt 0) { $argsList += @("--iters", "$Iters") }

    if (Test-Path $py) {
        & $py @argsList
    } else {
        & uv run --project docs\unite\tools python @argsList
    }
    if ($LASTEXITCODE -ne 0) { throw "test_folding_chair_e2e.py failed ($LASTEXITCODE)" }
} finally {
    Pop-Location
}
