# PoBoxUnreal training task

Owner decision (2026-12-01): all RL training is done centrally with UNITE. The Unreal app PoBoxUnreal only loads
finished brains. This folder holds the training code that used to live in `PoBoxUnreal/training/`. Use it to train the
R1 brains that PoBoxUnreal runs.

## What it trains

It trains one shared plain-MLP brain for the Unitree R1 A5 (`creatures/unitree_r1_a5`) on the UNITE 131-observation,
28-action interface.

- **Skills:** footwork (balance and move on velocity commands) and stand. Pick one with `POBOX_SKILL=footwork|stand`.
- **The ring:** two R1s (red and blue). Each sees the other only as part of the physical world, not in its observation.
- **The world:** the full real-Earth envelope (`../../training-envelope.json`, R35–R39).

| File | Job |
|---|---|
| `contract.py` | The task's contract loader. It checks PoBoxUnreal's `contracts.lock.json` and `BoxContract.gen.h` against UNITE, and it never writes into the app. |
| `env.py`, `role_obs.py` | The CPU MuJoCo env: two-R1 arenas, R36–R38 randomisation and rewards, and the 131 observation builder. |
| `ppo.py` | The CPU PPO trainer. |
| `gpu_env.py`, `gpu_ppo.py`, `GPU.md` | The MuJoCo Warp GPU env and trainer: the same rules, thousands of arenas. |
| `eval.py` | The 10-corner envelope eval (R40). It runs the exported `.onnx` with onnxruntime. |
| `export.py` | Builds the ONNX, card and sidecar. It runs UNITE `verify_policy.py --check --write --require-card` and `check_training.py card`, then registers the brain. |
| `golden.py`, `tests/` | The env, reward and builder tests. The builder is checked against `golden_role_obs.npz` to 1e-5. |
| `cloud-train.ps1`, `cloud/`, `training-dashboard.ps1` | Runs the CPU trainer on a GCP Spot VM. Settings are in `cloud/cloud.json`. |
| `requirements.txt`, `requirements-gpu.txt` | Pinned stacks. MuJoCo and MuJoCo Warp are **4.1.0** (every repo since 2026-12-02, owner decision). |
| `benchmark.ps1`, `benchmark/` | The fleet training benchmark kit, moved from PoBoxUnreal. Release and robot cards need its `steps_per_s` (R42), and `export.py` reads the newest row of `benchmark/history.json`. |

## Where it reads the app

The task reads PoBoxUnreal by path and never copies its data. The default app root is the workspace sibling
`../../../../../PoBoxUnreal`; set `POBOX_ROOT=<path>` to point it somewhere else. From the app it reads:
`contracts.lock.json`, `world.json`, `Source/PoBoxUnreal/BoxContract.gen.h`, `data/assets/` and
`agents/registry.json`. UNITE is `../..` (override it with `POBOX_UNITE`).

If the lock or the header is stale, re-pin or regenerate it in the app first:
`python tools/contract.py --pin` / `--header` in PoBoxUnreal. `contract.py --check` here refuses to train until they
match.

## How to run

Run these from this folder:

```powershell
$py = @('run','--no-project','--python','3.12','--with-requirements','requirements.txt')
uv @py python contract.py --check                         # lock + header vs UNITE (must pass first)
uv @py --with pytest python -m pytest -q                  # env/reward/builder tests (GPU tests skip without mujoco_warp)
uv @py python ppo.py --run footwork_r1 --minutes 12       # CPU training; > 15 min needs --allow-long + owner approval
uv @py python eval.py ../../../../../PoBoxUnreal/data/models/<name>/<name>.onnx --episodes 1   # quick 10-corner eval
uv @py python export.py --run footwork_r1                 # export + guard + card + registry entry
powershell -File benchmark.ps1 -Run                       # ~10 s speed measurement (R42), recorded in benchmark/history.json
```

GPU training is described in `GPU.md`. For cloud runs use `.\cloud-train.ps1 start -Hours 2 -Skill stand -Smoke`,
then `status`, `pull` and `stop`. Both cost money, so only run them when the owner asks.

## Where the outputs go

- **Runs** go to `runs/<run>/` in this folder: `train_log.csv`, `policy.pt`, `checkpoint.pt` and `run.json`. The
  folder is gitignored and stays local.
- **Exported brains** go into the app that runs them: `PoBoxUnreal/data/models/<name>/` gets `<name>.onnx`, the
  `.json` sidecar, the `.training.json` card and `train_log.csv`, and PoBoxUnreal's `agents/registry.json` gets an
  entry. A brain is called portable only after the 10-corner eval passes.
- **Publishing** follows the UNITE rules (R44): put the brain in the shared brain store with
  `python ../../tools/brains.py publish <onnx> --app PoBoxUnreal`. PoBoxUnreal then loads it unchanged
  (`Scripts/accept_brain.ps1 -Brain <onnx>` in the app).
- **Never commit** checkpoints or brains in this folder.
