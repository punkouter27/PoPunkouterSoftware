# PoRace trainer launcher (UNITE task folder). Usage (from anywhere):
#   powershell -File run.ps1 -Gpu train.py --env joystick --num_envs 4096 --logdir runs/r1 --restore runs/r1/checkpoints
#   powershell -File run.ps1 eval.py --rung r1 --params runs/r1/params.pkl
# This folder is mounted at /work (runs/ lands here, gitignored). The PoRaceUnreal app is read by path, never copied:
# it is mounted at /app (PORACE_ROOT=/app, read by porace_paths.py), its docs/ at /docs and Assets/ at /assets.
# The app is the workspace sibling ..\..\..\..\..\PoRaceUnreal unless $env:PORACE_ROOT names another checkout.
# --init          : reaps child processes so a hung run can be stopped (a zombie cost a Docker restart on 2026-10-07)
# --log-driver none: Warp prints a solver warning per step; do not let it fill the container log
# --name          : fixed names so a run can be found and stopped
param([switch]$Gpu, [string]$Name = "", [Parameter(ValueFromRemainingArguments = $true)][string[]]$Rest)
$task = $PSScriptRoot
$app = if ($env:PORACE_ROOT) { $env:PORACE_ROOT } else { [IO.Path]::GetFullPath((Join-Path $task '..\..\..\..\..\PoRaceUnreal')) }
$a = @("run", "--rm", "--init", "--log-driver", "none",
       "-v", "${task}:/work", "-v", "${app}:/app", "-e", "PORACE_ROOT=/app",
       "-v", "$app\docs:/docs", "-v", "$app\Assets:/assets")
if ($Name) { $a += @("--name", $Name) }
if ($Gpu) { $a += @("--gpus", "all") } else { $a += @("-e", "JAX_PLATFORMS=cpu") }
$a += @("porace-trainer", "python") + $Rest
& docker @a 2>&1 | Where-Object { $_ -notmatch 'iterations limit reached|To disable the print|^\s*$|CUDA|NVIDIA|container image|nvidia.com|license|By pulling|convenience' }
exit $LASTEXITCODE
