# Trains PoBoxUnreal's footwork brain on a Google Cloud CPU Spot VM instead of this laptop (owner-approved cloud training).
#   .\cloud-train.ps1 start [-Hours 24] [-Skill footwork|stand] [-Smoke] [-NoWait] [-Run <name>] <ppo.py arguments>
#       e.g. .\cloud-train.ps1 start -Hours 24 -Run footwork_r1_release --minutes 1380 --max-steps 200000000
#   .\cloud-train.ps1 start -Resume <job> [-Hours 24]   continue an interrupted job from its checkpoint.pt
#   .\cloud-train.ps1 status | logs <job> | pull [<job>] | stop <job>
# Lives in PoPunkouterSoftware/docs/unite/tasks/poboxunreal (training is central, owner decision 2026-12-01).
# The VM gets a bundle laid out like the workspace (this task folder's .py/.txt + the pinned UNITE inputs under
# PoPunkouterSoftware/docs/unite, and the app's lock, world, header and data/assets under PoBoxUnreal; the bundle's
# sha256 is the run's provenance), runs ppo.py --resume --allow-long, syncs the run folder to the bucket every
# 5 minutes and deletes itself at the end. A Spot VM taken back saves its run first; -Resume continues it. The run comes
# home as runs/<run>/ in this task folder; evaluation and export (which need UNITE's tools) run here afterwards:
#   uv run ... python export.py --run <run>
# Settings: cloud/cloud.json. Cost: ~$0.08/h for an 8-vCPU Spot VM (Billing -> Reports is the truth); -Hours is a hard cap.
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Position = 0)][ValidateSet('start', 'status', 'logs', 'pull', 'stop')][string]$Command = 'status',
    [double]$Hours = 24,
    [string]$Run = '',
    [string]$Resume = '',
    [ValidateSet('footwork', 'stand')][string]$Skill = 'footwork',
    [switch]$Smoke,
    [switch]$NoWait,
    [Parameter(ValueFromRemainingArguments)][string[]]$Rest = @()
)
$ErrorActionPreference = 'Stop'
$Root = $PSScriptRoot                                                   # this task folder
$App = Join-Path $Root '../../../../../PoBoxUnreal'                     # the app, read by path (POBOX_ROOT in Python)
$Unite = Join-Path $Root '../..'                                        # PoPunkouterSoftware/docs/unite
$Cfg = Get-Content (Join-Path $Root 'cloud/cloud.json') -Raw | ConvertFrom-Json
$Jobs = "gs://$($Cfg.bucket)/jobs"
$Gcloud = (Get-Command gcloud -ErrorAction SilentlyContinue)?.Source
if (-not $Gcloud) { $Gcloud = Join-Path $env:LOCALAPPDATA 'Google/Cloud SDK/google-cloud-sdk/bin/gcloud.cmd' }
if (-not (Test-Path $Gcloud)) { throw 'Google Cloud CLI not found: winget install Google.CloudSDK, then gcloud auth login' }

function G { $o = & $Gcloud @args "--project=$($Cfg.project)" 2>&1; $script:GExit = $LASTEXITCODE
    $script:GErr = ($o | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] } | ForEach-Object { "$_" }) -join "`n"
    $o | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] } | ForEach-Object { "$_" } }
function Need([string]$what) { if ($script:GExit) { throw "$what failed:`n$script:GErr" } }
function Json([string]$url) { $t = G storage cat $url; if ($script:GExit -or -not $t) { $null } else { ($t -join "`n") | ConvertFrom-Json } }
function Vms { $t = G compute instances list '--filter=labels.po-repo=poboxunreal' '--format=json'; if ($script:GExit) { @() } else { @(($t -join "`n") | ConvertFrom-Json) } }
function State($job, $vms) {
    $j = Json "$Jobs/$job/job.json"; if (-not $j) { return $null }
    $s = Json "$Jobs/$job/status.json"; $state = $s ? $s.state : 'starting'
    $alive = [bool]($vms | Where-Object { $_.name -eq $j.vm }); $ended = $state -match '^(finished|failed|interrupted)'
    $start = [datetimeoffset]$j.started
    if (-not $ended -and -not $alive -and ([datetimeoffset]::UtcNow - $start).TotalMinutes -gt 10) { $state = 'lost'; $ended = $true }
    $h = [math]::Max(0.0, ((($ended -and $s) ? [datetimeoffset]$s.time : [datetimeoffset]::UtcNow) - $start).TotalHours)
    [pscustomobject]@{ Job = $job; State = $state; Ended = $ended; Run = $j.run; Vm = $j.vm; Zone = $j.zone; Machine = $j.machine
        Hours = [math]::Round($h, 2); ApproxUsd = [math]::Round($h * $Cfg.approxUsdPerHour, 2); Info = $j }
}
function JobNames { $t = G storage ls "$Jobs/"; if ($script:GExit) { @() } else { @($t | Where-Object { $_ -match '/jobs/(pbu-[^/]+)/$' } | ForEach-Object { $Matches[1] }) } }
function Pull($st) {
    $dest = Join-Path $Root "runs/$($st.Run)"
    New-Item -ItemType Directory -Force $dest | Out-Null
    G storage rsync -r "$Jobs/$($st.Job)/run" $dest | Out-Null
    G storage cp "$Jobs/$($st.Job)/train.log" (Join-Path $dest 'cloud_train.log') | Out-Null
    Write-Host "pulled $($st.Job) -> runs/$($st.Run) ($($st.State))"
}

switch ($Command) {
    'status' {
        $vms = Vms; $rows = JobNames | ForEach-Object { State $_ $vms } | Where-Object { $_ }
        if ($rows) { $rows | Format-Table Job, State, Run, Machine, Zone, Hours, ApproxUsd -AutoSize } else { Write-Host 'No cloud jobs.' }
        foreach ($v in ($vms | Where-Object { $_.name -notin $rows.Vm })) { Write-Warning "VM $($v.name) has no job and still costs money" }
    }
    'logs' { if (-not $Rest) { throw 'usage: logs <job>' }; G storage cat "$Jobs/$($Rest[0])/train.log" | Select-Object -Last 40 }
    'pull' { $vms = Vms; foreach ($n in ($Rest ? @($Rest[0]) : (JobNames))) { $st = State $n $vms; if ($st -and ($st.Ended -or $Rest)) { Pull $st } } }
    'stop' {
        $st = State $Rest[0] (Vms); if (-not $st) { throw "no job $($Rest[0])" }
        if (-not $st.Ended) { G compute instances delete $st.Vm "--zone=$($st.Zone)" --quiet | Out-Null; Need 'deleting the VM' }
        Start-Sleep 5; Pull (State $Rest[0] @())
    }
    'start' {
        $stamp = [datetime]::UtcNow.ToString('yyMMdd-HHmmss')
        if ($Resume) {
            $old = Json "$Jobs/$Resume/job.json"; if (-not $old) { throw "no job $Resume" }
            $job = $Resume; $Run = $old.run; $args2 = @($old.args); $bundleSha = $old.bundle_sha256; if ($old.skill) { $Skill = $old.skill }
            if (-not $Smoke) { $Smoke = [bool]$old.smoke }
        } else {
            $job = "pbu-$stamp"; if (-not $Run) { $Run = "footwork_r1_cloud_$stamp" }; $args2 = @($Rest)
            # the bundle, laid out like the workspace so contract.py's default paths hold on the VM:
            #   PoPunkouterSoftware/docs/unite/{creatures/unitree_r1_a5, training-envelope.json, tasks/poboxunreal/*.py|*.txt}
            #   PoBoxUnreal/{contracts.lock.json, world.json, Source/PoBoxUnreal/BoxContract.gen.h, data/assets}
            $stage = Join-Path $env:TEMP "pbu-$stamp"; $repo = Join-Path $stage 'PoBoxUnreal'
            $unite = Join-Path $stage 'PoPunkouterSoftware/docs/unite'; $task = Join-Path $unite 'tasks/poboxunreal'
            New-Item -ItemType Directory -Force (Join-Path $repo 'data'), (Join-Path $unite 'creatures'), $task | Out-Null
            Get-ChildItem $Root -File | Where-Object { $_.Extension -in '.py', '.txt' } | Copy-Item -Destination $task
            Copy-Item (Join-Path $App 'data/assets') (Join-Path $repo 'data/assets') -Recurse
            foreach ($f in 'contracts.lock.json', 'world.json') { Copy-Item (Join-Path $App $f) $repo }
            New-Item -ItemType Directory -Force (Join-Path $repo 'Source/PoBoxUnreal') | Out-Null
            Copy-Item (Join-Path $App 'Source/PoBoxUnreal/BoxContract.gen.h') (Join-Path $repo 'Source/PoBoxUnreal')
            Copy-Item (Join-Path $Unite 'creatures/unitree_r1_a5') (Join-Path $unite 'creatures/unitree_r1_a5') -Recurse
            Copy-Item (Join-Path $Unite 'training-envelope.json') $unite
            $tgz = Join-Path $env:TEMP "pbu-$stamp.tar.gz"
            tar -czf $tgz -C $stage PoBoxUnreal PoPunkouterSoftware; if ($LASTEXITCODE) { throw 'tar failed' }
            $bundleSha = (Get-FileHash $tgz -Algorithm SHA256).Hash.ToLower()
            G storage cp $tgz "$Jobs/$job/bundle.tar.gz" | Out-Null; Need 'uploading the bundle'
            Remove-Item $stage -Recurse -Force; Remove-Item $tgz -Force
        }
        $vm = "pbu-train-$stamp"
        $meta = "po-job=$job,po-bucket=$($Cfg.bucket),po-run=$Run,po-skill=$Skill" + $(if ($Smoke) { ',po-smoke=1' } else { '' })
        $argsFile = Join-Path $env:TEMP "$vm-args.txt"; [IO.File]::WriteAllText($argsFile, ($args2 -join "`n"))
        $files = "startup-script=$(Join-Path $Root 'cloud/startup.sh'),shutdown-script=$(Join-Path $Root 'cloud/shutdown.sh'),po-args=$argsFile"
        $made = $null
        :outer foreach ($m in $Cfg.machineTypes) { foreach ($z in $Cfg.zones) {
            G compute instances create $vm "--zone=$z" "--machine-type=$m" --provisioning-model=SPOT --instance-termination-action=DELETE `
                "--max-run-duration=$([int]($Hours * 3600))s" "--image-family=$($Cfg.imageFamily)" "--image-project=$($Cfg.imageProject)" `
                "--boot-disk-size=$($Cfg.diskGb)GB" --boot-disk-type=pd-balanced --scopes=cloud-platform `
                "--labels=po-repo=poboxunreal,po-job=$job" "--metadata=$meta" "--metadata-from-file=$files" | Out-Null
            if (-not $script:GExit) { $made = @{ zone = $z; machine = $m }; break outer }
            Write-Host "  $m in $z unavailable: $(($script:GErr -split "`n")[0])"
        } }
        Remove-Item $argsFile -Force
        if (-not $made) { throw 'no zone had an 8-vCPU Spot VM (or the quota is used): see the messages above' }
        $jobJson = [ordered]@{ job = $job; run = $Run; vm = $vm; zone = $made.zone; machine = $made.machine; args = $args2; skill = $Skill
            smoke = [bool]$Smoke; hours_cap = $Hours; bundle_sha256 = $bundleSha; started = [datetime]::UtcNow.ToString('o') } | ConvertTo-Json
        $jf = Join-Path $env:TEMP "$job.json"; [IO.File]::WriteAllText($jf, $jobJson)
        G storage cp $jf "$Jobs/$job/job.json" | Out-Null; Need 'writing job.json'; Remove-Item $jf
        Write-Host "started $job on $vm ($($made.machine), $($made.zone)), run $Run, cap $Hours h, bundle $($bundleSha.Substring(0,16))"
        if ($NoWait) { return }
        while ($true) {
            Start-Sleep 60; $st = State $job (Vms)
            Write-Host ("{0:HH:mm} {1} {2} h ~`${3}" -f (Get-Date), $st.State, $st.Hours, $st.ApproxUsd)
            if ($st.Ended) { Pull $st; break }
        }
    }
}
