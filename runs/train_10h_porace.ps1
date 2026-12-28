# 10-hour UNITE v4 RTX 5070 Ti GPU Warp training marathon for PoRaceUnreal racers.
# Trains fast `run`, stand-up `getup`, and hardened `walk` brains for both `go2` and `unitree_r1_a5`.
#
# Stop gracefully before the next stage:
#   New-Item -ItemType File 'c:\Users\punko\Downloads\_CODEMATT\PoPunkouterSoftware\runs\STOP_MARATHON'
# Live logs & scoreboard:
#   runs/train_10h_porace.log
#   runs/train_10h_status.json

param(
    [double]$Hours = 10.0,
    [int]$NumEnvs = 2048,
    [int]$StepsPerIter = 24
)

$ErrorActionPreference = 'Continue'
$RepoRoot = 'c:\Users\punko\Downloads\_CODEMATT\PoPunkouterSoftware'
$RaceRoot = 'c:\Users\punko\Downloads\_CODEMATT\PoRaceUnreal'
$RunsDir  = Join-Path $RepoRoot 'runs'
$LogFile  = Join-Path $RunsDir 'train_10h_porace.log'
$StatusFile = Join-Path $RunsDir 'train_10h_status.json'
$StopFile = Join-Path $RunsDir 'STOP_MARATHON'
$CpuPy = Join-Path $RepoRoot 'unite\tools\.venv\Scripts\python.exe'

New-Item -ItemType Directory -Force -Path $RunsDir | Out-Null
$Start = Get-Date
$Deadline = $Start.AddHours($Hours)
$History = @()

$UvWarpArgs = @(
    'run', '--no-project', '--python', '3.12',
    '--with', 'mujoco==4.1.0',
    '--with', 'mujoco-warp==4.1.0',
    '--with', 'warp-lang==1.19.0',
    '--with', 'numpy==2.5.5',
    '--with', 'onnx==1.23.2',
    '--with', 'onnxruntime==1.32.0',
    '--with', 'torch==2.14.1+cu130',
    '--extra-index-url', 'https://download.pytorch.org/whl/cu130',
    '--index-strategy', 'unsafe-best-match',
    'python', 'unite/tools/unite_train.py',
    '--backend', 'warp',
    '--num-envs', "$NumEnvs",
    '--steps', "$StepsPerIter"
)

function Write-Log([string]$Msg) {
    $ts = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
    $line = "[$ts] $Msg"
    Write-Host $line
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
}

function Save-Status([string]$CurrentStage, [string]$State) {
    $doc = [ordered]@{
        started_at    = $Start.ToString('o')
        deadline_at   = $Deadline.ToString('o')
        updated_at    = (Get-Date).ToString('o')
        state         = $State
        current_stage = $CurrentStage
        stages_done   = $History.Count
        history       = $History
    }
    $doc | ConvertTo-Json -Depth 6 | Set-Content -Path $StatusFile -Encoding UTF8
}

function Invoke-Stage {
    param(
        [string]$Name,
        [string]$Creature,
        [string]$Skill,
        [int]$Iters,
        [int]$Seed = 0,
        [string[]]$ExtraArgs = @(),
        [switch]$CheckGetup,
        [string]$LocoBrainForGate = ''
    )

    if (Test-Path $StopFile) {
        Write-Log "STOP_MARATHON detected before stage '$Name' — stopping cleanly."
        return $false
    }
    if ((Get-Date) -ge $Deadline) {
        Write-Log "10-hour deadline reached before stage '$Name' — finishing marathon."
        return $false
    }

    $OutDir = Join-Path $RunsDir $Name
    $StageStart = Get-Date
    $remainingMin = [math]::Round(($Deadline - $StageStart).TotalMinutes, 1)
    Write-Log "=== START STAGE $Name (creature=$Creature skill=$Skill iters=$Iters seed=$Seed remaining=${remainingMin}m) ==="
    Save-Status $Name 'running'

    Push-Location $RepoRoot
    $trainExit = -1
    $verifyExit = -1
    $ready = $false
    $portable = $false
    $cornersPassed = ''
    $meanReturn = $null
    $published = $false
    $flipPass = ''
    try {
        $allArgs = @() + $UvWarpArgs + @('--creature', $Creature, '--skill', $Skill, '--iters', "$Iters", '--seed', "$Seed", '--out', "runs/$Name") + $ExtraArgs
        & uv @allArgs 2>&1 | ForEach-Object {
            $s = "$_"
            if ($s -match '\[UNITE|iter\s|PASS|FAIL|wrote policy\.json|DONE:|Traceback|Error|RuntimeError|OOM|out of memory') {
                Add-Content -Path $LogFile -Value $s -Encoding UTF8
            }
        }
        $trainExit = $LASTEXITCODE
        Write-Log "STAGE $Name train exit=$trainExit ($([math]::Round(((Get-Date) - $StageStart).TotalMinutes, 1)) min)"

        $onnxPath = Join-Path $OutDir 'policy.onnx'
        $metaPath = Join-Path $OutDir 'policy.json'
        $evalPath = Join-Path $OutDir 'eval.json'
        $csvPath  = Join-Path $OutDir 'train_log.csv'

        if (Test-Path $csvPath) {
            $lastRow = (Get-Content $csvPath | Select-Object -Last 1) -split ','
            if ($lastRow.Count -ge 4) { $meanReturn = $lastRow[3] }
        }
        if (Test-Path $metaPath) {
            $meta = Get-Content $metaPath -Raw | ConvertFrom-Json
            $ready = [bool]$meta.ready
            $portable = [bool]$meta.portable
        }
        if (Test-Path $evalPath) {
            $ev = Get-Content $evalPath -Raw | ConvertFrom-Json
            if ($ev.corners) {
                $totalC = @($ev.corners.PSObject.Properties).Count
                $passC  = @($ev.corners.PSObject.Properties | Where-Object { $_.Value.pass -eq $true }).Count
                $cornersPassed = "$passC/$totalC"
            }
        }

        if ($trainExit -eq 0 -and (Test-Path $onnxPath)) {
            $vOut = & $CpuPy 'unite/tools/verify_policy.py' "runs/$Name/policy.onnx" '--creature' $Creature '--check' '--require-card' 2>&1 | Out-String
            $verifyExit = $LASTEXITCODE
            Write-Log "STAGE $Name verify_policy exit=$verifyExit ($($vOut.Trim() -replace '\r?\n', ' | '))"

            if ($ready -and $portable -and $verifyExit -eq 0) {
                try {
                    $pOut = & $CpuPy 'unite/tools/brains.py' 'publish' "runs/$Name" 2>&1 | Out-String
                    if ($LASTEXITCODE -eq 0) {
                        $published = $true
                        Write-Log "STAGE $Name PUBLISHED to shared UNITE brain store."
                    } else {
                        Write-Log "STAGE $Name publish skipped/warn exit=${LASTEXITCODE}: $($pOut.Trim() -replace '\r?\n', ' | ')"
                    }
                } catch {
                    Write-Log "STAGE $Name publish exception: $_"
                }
            }
        }
    } catch {
        Write-Log "STAGE $Name exception: $_"
    } finally {
        Pop-Location
    }

    $wallMin = [math]::Round(((Get-Date) - $StageStart).TotalMinutes, 2)
    $entry = [ordered]@{
        name           = $Name
        creature       = $Creature
        skill          = $Skill
        iters          = $Iters
        seed           = $Seed
        steps          = ($Iters * $NumEnvs * $StepsPerIter)
        wall_min       = $wallMin
        train_exit     = $trainExit
        verify_exit    = $verifyExit
        mean_return    = $meanReturn
        ready          = $ready
        portable       = $portable
        corners        = $cornersPassed
        published      = $published
        flip_gate      = $flipPass
        onnx_path      = (Join-Path $OutDir 'policy.onnx')
    }
    $script:History += $entry
    Save-Status $Name 'stage_complete'
    Write-Log "=== DONE STAGE $Name wall=${wallMin}m ret=$meanReturn ready=$ready portable=$portable corners=$cornersPassed published=$published ==="
    return $true
}

Write-Log "====================================================================="
Write-Log "PoRaceUnreal 10-Hour UNITE v4 RTX 5070 Ti Warp Marathon STARTED"
Write-Log "Deadline: $($Deadline.ToString('yyyy-MM-dd HH:mm:ss')) ($Hours h) | num_envs=$NumEnvs steps=$StepsPerIter"
Write-Log "====================================================================="

# Round 1 — Core Foundation (~2 hours)
$round1 = @(
    @{ Name='go2_run_v1';      Creature='go2';           Skill='run';   Iters=1220; Seed=0; Extra=@('--harden') },
    @{ Name='r1_run_v1';       Creature='unitree_r1_a5'; Skill='run';   Iters=1525; Seed=0; Extra=@('--r1-shaping', '--harden') },
    @{ Name='go2_getup_v2';    Creature='go2';           Skill='getup'; Iters=1525; Seed=0; Extra=@('--continue-from', 'runs/go2_getup_v1/checkpoint.pt', '--harden') },
    @{ Name='r1_stand_warmup'; Creature='unitree_r1_a5'; Skill='stand'; Iters=610;  Seed=0; Extra=@() },
    @{ Name='r1_getup_v2';     Creature='unitree_r1_a5'; Skill='getup'; Iters=2440; Seed=0; Extra=@('--resume-from', 'runs/r1_stand_warmup/latest.pt', '--harden') }
)

foreach ($st in $round1) {
    $ok = Invoke-Stage -Name $st.Name -Creature $st.Creature -Skill $st.Skill -Iters $st.Iters -Seed $st.Seed -ExtraArgs $st.Extra
    if (-not $ok) { break }
}

# Track latest checkpoints for Round 2+ iterative hardening & multi-seed polish
$latestGo2Run   = Join-Path $RunsDir 'go2_run_v1\checkpoint.pt'
$latestR1Run    = Join-Path $RunsDir 'r1_run_v1\checkpoint.pt'
$latestGo2Getup = Join-Path $RunsDir 'go2_getup_v2\checkpoint.pt'
$latestR1Getup  = Join-Path $RunsDir 'r1_getup_v2\checkpoint.pt'

$round = 2
while (((Get-Date) -lt $Deadline) -and (-not (Test-Path $StopFile))) {
    $seed = $round - 1
    $pass = @(
        @{ Name="go2_run_r$round";           Creature='go2';           Skill='run';   Iters=1525; Seed=$seed; Extra=@('--harden', '--push-on-prob', '0.5', '--slope-on-prob', '0.5'); CkptRef='go2_run';   UseCont=$true },
        @{ Name="r1_run_r$round";            Creature='unitree_r1_a5'; Skill='run';   Iters=1830; Seed=$seed; Extra=@('--r1-shaping', '--harden', '--push-on-prob', '0.5', '--slope-on-prob', '0.5'); CkptRef='r1_run'; UseCont=$true },
        @{ Name="go2_getup_r$round";         Creature='go2';           Skill='getup'; Iters=1525; Seed=$seed; Extra=@('--harden', '--push-on-prob', '0.5', '--slope-on-prob', '0.5'); CkptRef='go2_getup'; UseCont=$true },
        @{ Name="r1_getup_r$round";          Creature='unitree_r1_a5'; Skill='getup'; Iters=2440; Seed=$seed; Extra=@('--harden', '--push-on-prob', '0.5', '--slope-on-prob', '0.5'); CkptRef='r1_getup';  UseCont=$true },
        @{ Name="go2_walk_hardened_r$round"; Creature='go2';           Skill='walk';  Iters=1220; Seed=$seed; Extra=@('--harden', '--push-on-prob', '0.5', '--slope-on-prob', '0.5'); CkptRef='';          UseCont=$false },
        @{ Name="r1_walk_hardened_r$round";  Creature='unitree_r1_a5'; Skill='walk';  Iters=1525; Seed=$seed; Extra=@('--r1-shaping', '--harden', '--push-on-prob', '0.5', '--slope-on-prob', '0.5'); CkptRef=''; UseCont=$false }
    )
    foreach ($st in $pass) {
        $extra = @() + $st.Extra
        if ($st.UseCont) {
            $ckpt = switch ($st.CkptRef) {
                'go2_run'   { $latestGo2Run }
                'r1_run'    { $latestR1Run }
                'go2_getup' { $latestGo2Getup }
                'r1_getup'  { $latestR1Getup }
            }
            if ($ckpt -and (Test-Path $ckpt)) {
                $rel = $ckpt.Replace("$RepoRoot\", '').Replace('\', '/')
                $extra = @('--continue-from', $rel) + $extra
            }
        }
        $ok = Invoke-Stage -Name $st.Name -Creature $st.Creature -Skill $st.Skill -Iters $st.Iters -Seed $st.Seed -ExtraArgs $extra
        if (-not $ok) { break }
        $newCkpt = Join-Path $RunsDir "$($st.Name)\checkpoint.pt"
        if (Test-Path $newCkpt) {
            switch ($st.CkptRef) {
                'go2_run'   { $latestGo2Run   = $newCkpt }
                'r1_run'    { $latestR1Run    = $newCkpt }
                'go2_getup' { $latestGo2Getup = $newCkpt }
                'r1_getup'  { $latestR1Getup  = $newCkpt }
            }
        }
    }
    $round++
}

$finalState = if (Test-Path $StopFile) { 'stopped_by_user' } else { 'completed' }
Save-Status '' $finalState
Write-Log "Marathon finished: state=$finalState stages_done=$($History.Count) elapsed=$([math]::Round(((Get-Date) - $Start).TotalHours, 2))h"
