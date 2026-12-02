# PoRaceUnreal training task

Owner decision (2026-12-01): all RL training is done centrally with UNITE. The Unreal app PoRaceUnreal only loads
finished brains. This folder holds the trainer that used to live in `PoRaceUnreal/training/`: the race bodies' envs,
rewards, the Brax PPO trainer, the rung and graduation gates, export, the run queues and the reports.

## What it trains

Brax PPO on MuJoCo Warp (mujoco_playground), one brain per body and skill. These are the **legacy** racing brains
(Go2 48 obs / 12 actions; Matt, Grandma and G1 in the G1 layout, 103 / 29; the stroller, 4 joints).

| Env (`train.py --env`) | Body and skill | Code |
|---|---|---|
| `joystick`, `getup` | Go2 (Blue): locomotion (flat, banked, steeple, fast) and get-up | `go2/` |
| `matt`, `grandma` | Matt and Grandma on the stock G1 joystick, their own bodies | `matt/`, `grandma/` |
| `g1` | Unitree G1 (playground's stock model, PoRace physics) | `g1/` |
| `stroller` | The wheeled stroller: steer and drive | `stroller/` |

- Rewards and curriculum come from `PoRaceUnreal/data/reward_config.json` (`reward_config.py`). The game's DataAsset
  mirrors that file, so it stays in the app.
- Gates: `eval.py` (rungs r0–r3, bank, steeple, speed), `matt/sim.py` and `stroller/sim.py` (ladders, graduation),
  `gate*.sh`, `autogate.sh`, `autoprobe.sh` and `grade_loop.sh`.
- Export and checks: `export_onnx.py`, `record_reference.py` (parity recordings), `preflight.py` (interface and
  physics tags), `zero_brain.py`, `check_model.py` and `compare_*.py`.
- Model builders: `g1/make_model.py`, `stroller/make_model.py`, `matt/model_info.py` and `make_steeple.py`. They write
  into `PoRaceUnreal/data/assets` and `data/models/unity_flat`.
- Reports: `report*.py`, `tb_dump.py`, `training_status_report.py`. Clean-up: `prune.py`.

These bodies have no UNITE 131/28 brain yet. New brains for Go2, Matt, Grandma and G1 must be trained the UNITE way,
against `../../creatures/<creature>/contract.json`, with `../../tools/unite_train.py` and `../../tools/unite_eval.py`
(`RULES.md`). This trainer is kept so that the shipped legacy brains can be reproduced and diagnosed. The stroller has
no UNITE contract (RULES.md section 9, gap 7): report this gap and do not invent a contract.

## Where it reads the app

The trainer reads PoRaceUnreal by path and never copies its data. `porace_paths.py` defines the paths it uses. The app
root is the workspace sibling `../../../../../PoRaceUnreal`; set `PORACE_ROOT=<path>` to use another checkout.

- `data/assets/` holds the creature and scene MJCF: `go2/`, `matt/`, `grandma/`, `g1/`, `stroller/` and `tracks/`.
- `data/reward_config.json`, `data/characters/` and `data/models/brains/` (the shipped brains).
- `final/` (this folder) holds the graduated `params.pkl` checkpoints that fine-tuning restores from.
- `docs/parity/` holds the reference recordings. `Assets/` is the old Unity export target.

The Docker launchers (`launch.sh`, `run.ps1`, `cpu.sh`, the gate scripts) mount this folder at `/work` and the app at
`/app` with `PORACE_ROOT=/app` (see `app_mount.sh`). Inside the container, restore from
`--restore_params /work/final/<name>_params.pkl`.

## How to run

Run these from this folder, in Git Bash or PowerShell.

```powershell
docker build -t porace-trainer .                                   # the trainer image (once, ~10 min)
bash launch.sh r1 --env joystick --num_envs 4096 --timesteps 200000000   # GPU run in the background -> runs/r1.log
powershell -File run.ps1 eval.py --rung r1 --params runs/r1/params.pkl   # a rung on the CPU
bash cpu.sh python matt/sim.py ladder --params runs/m1/params.pkl         # Matt / Grandma ladder on the CPU

# Quick checks without Docker (no training): the reward config, the model contract and the zero-brain hold
$py = @('run','--no-project','--python','3.12','--with','numpy','--with','mujoco==4.1.0','--with','onnxruntime')
uv @py --with pytest python -m pytest -q            # tests/ (the trainer-stack tests skip without mujoco_playground)
uv @py python check_model.py                        # scene_porace.xml matches go2/constants.py
uv @py python zero_brain.py                         # Go2 zero-brain hold, Python side
```

The trainer and the app's runtime checks run on MuJoCo 4.1.0 (`pyproject.toml`; every repo since 2026-12-02, owner
decision). The shipped legacy brains were trained on 3.15.0 and gated on 4.0.0: re-gate them on 4.1.0 before they count.

## Where the outputs go

- **Runs** go to `runs/<run>/` in this folder (`params.pkl`, `checkpoints/`, `tb/`, `tags.json`) and the logs go to
  `runs/<run>.log`. The folder is gitignored and stays local. Never commit checkpoints or brains here.
- **Brains** are not copied into the app from this folder. A finished brain goes through the UNITE rules first: export
  (plain MLP, no normalisation in the graph), `../../tools/verify_policy.py --check --write --require-card`, the
  10-corner eval, and then publishing to the shared brain store with `../../tools/brains.py`. After that, the brain is
  placed in `PoRaceUnreal/data/models/brains/` and its card in `data/characters/` points to it. A graduated checkpoint
  that later runs should restore from goes to `final/` here.

## What stayed in the app

The Python reference race and its runtime checks live in `PoRaceUnreal/tools/racesim/`, not here. This includes
`race.py`, `selftest.py`, `contract.py` (which writes `RaceContract.gen.h` and the fingerprints),
`build_track_model.py`, `parity_check.py`, `version_check.py`, `human_check.py` and `stroller_ladder.py`, together
with the `racelib/` and `go2/` code they need. The C++ game mirrors that code line by line. `racelib/` and `go2/` in
this folder are this trainer's own copies (repos share no code).
