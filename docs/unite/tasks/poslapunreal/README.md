# PoSlapUnreal slap trainer (UNITE task)

The training side of PoSlapUnreal, moved here from `PoSlapUnreal/training/` on 2026-12-01 (owner decision: all RL
training is done centrally; the Unreal app only loads finished brains).

## What it trains

The five slap athletes' brains (`grandpa`, `kim`, `matt`, `mom`, `tong`) on MuJoCo Warp with its own PPO
(`train.py`, `ppo.py`): the stance and walking ladder (`S*`), the slap ladder (`L0`-`L4`: guard, strike, defend,
self-play and mixed pairings in the arena), the get-up brain (`G1`), with rewards and curriculum from `levels.py`,
`envs/` and `reward_config.py`. Around it: the unattended queue (`overnight.py`, `night_driver.py`,
`queue_task.ps1`), candidate evaluation and export (`eval_candidates.py`, `export_candidate.py`,
`finalize_spar.py`, `onnx_to_checkpoint.py`, `getup_states.py`), the league and win probability (`scouting.py`,
`tournament.py`, `winprob.py`), the realism gate (`verify_realism.py`, `gaze_check.py`, `realism_stats.py`,
`calibrate_rules.py`) and the reports (`report*.py`, `night_report.py`, `session_report.py`, `status_html.py`,
`runs_grid.py` + `runs_page.py`, `monitor_spar.py`, `prune_runs.py`, `gpuwatch.py`).

These are **legacy** brains: the slap bodies have no UNITE creature contract yet (`RULES.md` section 9, gap 7), so
this trainer speaks the app's own 142-input slap interface, not the 131/28 role interface. Building their contracts
is an owner decision; until then retrains here stay legacy jobs on `/global/queue`.

## Where it reads and writes

Nothing from the app is copied here. `slap_app.py` (imported first by every script) finds the PoSlapUnreal checkout
(default: the sibling of PoPunkouterSoftware, `<workspace>/PoSlapUnreal`; override with `SLAP_APP_ROOT`) and:

| What | Where |
|---|---|
| Arenas, fingerprints, `*_solo.xml`, get-up states (`models/v*/getup/*.npz`) | read from `PoSlapUnreal/data/models/` |
| Character cards, roster, rules | read from `PoSlapUnreal/data/characters/`, `data/roster.json`, `data/rules.json` |
| Reward weights and curriculum thresholds | read from `PoSlapUnreal/data/configs/reward_config.json` (the Unreal DataAsset mirrors it) |
| Joint/strength envelope | read from `PoSlapUnreal/data/configs/joint_and_strength_config.json` |
| The reference engine (`match.py`, `constants.py`, `brain_cpu.py`, `build_body.py`) | imported from `PoSlapUnreal/tools/` |
| Queues, sensory profile, realism envelope | `configs/` here |
| Runs, checkpoints, TensorBoard, queue state and logs | `runs/` here (git-ignored; `SLAP_RUNS` moves it) |
| Graduated brains (`<char>_<level>[_vs_<x>][_v<n>].onnx` / `.pt`) | written to `PoSlapUnreal/data/models/brains/` |
| `league.json` (scouting.py), `winprob.json` (winprob.py) | written to `PoSlapUnreal/data/models/` |
| Config snapshots and night reports | written to `PoSlapUnreal/docs/<YYYYMMDD>/` (the app's audit trail) |
| Match logs it reads / tournament results | `PoSlapUnreal/Logs/` |

A checkpoint named the old way on the command line or in a queue file (`models/brains/x.pt`, `runs/<run>/best.pt`)
resolves against this folder, then `PoSlapUnreal/data` (`slap_app.find`). Commit the brains and JSON it writes in
PoSlapUnreal, not here; large checkpoints never go into this repo.

## How to run

From this folder, in a Python 3.12 venv with CUDA (the GPU parts need MuJoCo Warp and torch):

```powershell
uv venv .venv --python 3.12
uv pip install -p .venv -r requirements.txt
uv pip install -p .venv torch --index-url https://download.pytorch.org/whl/cu128

.venv\Scripts\python.exe -m pytest -q tests                      # CPU: the reward config (8 tests, no GPU)
.venv\Scripts\python.exe train.py --char grandpa --level L0 --minutes 0.3 --envs 64 --out _smoke   # 20 s GPU smoke
.venv\Scripts\python.exe train.py --char kim --level L2 --minutes 60                               # one stage
Copy-Item configs\retrain_v5_queue.json runs\                    # a queue runs from runs\
.venv\Scripts\python.exe overnight.py --resume --hours 16 --queue retrain_v5_queue.json             # the night queue
powershell -ExecutionPolicy Bypass -File queue_task.ps1 -Queue retrain_v5_queue.json -Hours 16      # survive logoff
.venv\Scripts\python.exe scouting.py                             # -> PoSlapUnreal/data/models/league.json
.venv\Scripts\python.exe winprob.py                              # -> PoSlapUnreal/data/models/winprob.json
.venv\Scripts\python.exe verify_realism.py                       # the CUDA realism gate
```

GCP: `scripts/gcp/cloud_jobs.json` job `slap_queue` (see `docs/gcp-training.md`). Lint: `ruff.toml` here keeps the
rules this code was written under and extends the repo's.

After a brain graduates, in PoSlapUnreal: `python tools/export_cpu_brains.py` (the packaged CPU copies in
`Content/Data/Brains`), `python tools/verify_cards.py`, `python -m pytest -q`, and import the `.onnx` into
`/Game/Project/RL_Policies/Brains` (`scripts/set_brain.py`).
