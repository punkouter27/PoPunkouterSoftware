# UNITE app scenes (RULES.md R53)

> **`app_scan.json`** (owner 2026-12-15) is not a scene: it is the site's last read of every app in the factory charter,
> written by **Scan** under "What the apps need" on Training · Now (`AppRepoScanner`). The site's AI reads each app's
> GitHub repo (docs, C++ class names, asset names) and lists what the game is and which R1 skills and creatures it needs;
> the needs are ranked by how many apps share them. The factory ranks its work by it (charter `app_scan`) and asks for a
> new scan once a day. **`needs/<App>.unite_needs.json`** are drafts from the scan for the owner to correct and confirm, then
> copy into each app repo.

An app scene adds an app's objects to the training world and gives the brain a fixed block of extra inputs after the
creature's observation. The brain it makes is an **app brain**: trained, evaluated and published in UNITE like any
other brain, on the same creature contract, but never portable (sidecar `scope: "app"`) and loaded only by its own app
(`verify_policy.py --verify-sidecar --require-app <App>`).

| Scene | App | Creature | Skill | Extra inputs |
|---|---|---|---|---|
| [pobasketballunreal_dribble](pobasketballunreal_dribble.json) | PoBasketballUnreal | unitree_r1_a5 | `dribble` | 17 |
| [poslapunreal_slap](poslapunreal_slap.json) | PoSlapUnreal | unitree_r1_a5 | `throw_slap`, `brace_defence` | 12 |
| [porobottrain_head_skills](porobottrain_head_skills.json) | PoRobotTrain | unitree_r1_a5 | `look_at`, `nod_yes`, `shake_no`, `glance_around` | 5 |

## Train

From `unite/tools` (GPU; `--backend cpu` works too, slower):

```powershell
python -u unite_train.py --creature unitree_r1_a5 --skill dribble --backend warp --iters 3000 `
    --resume-from ../behaviour_runs/r1_stand_v5_portable/latest.pt --out ../behaviour_runs/r1_dribble_vN
```

Or chunked, scored on clean bounces per minute, from the repo root (how `r1_dribble_v2` was started):

```powershell
scripts/global/.local/envs/robottrain/Scripts/python.exe -u scripts/global/unite_pipeline.py run --creature unitree_r1_a5 `
    --skill dribble --device gpu --run r1_dribble_vN --resume-from unite/behaviour_runs/r1_stand_v5_portable/latest.pt `
    --first-iters 1500 --chunk-iters 500 --max-iters 6000 --patience 4 --cool-temp 80 --no-publish --no-accept
```

The skill names the scene in `skills/catalog.json` (`"app_scene"`), so no other flag is needed. Starting from the
creature's stand brain matters: its 131-input checkpoint is widened with zero columns for the 17 app inputs, so the
robot stands from the first step instead of spending hours learning to.

## Tools

```powershell
python unite_app.py --selftest                              # numpy == torch for every function, sign checks
python unite_app.py --probe pobasketballunreal_dribble      # home-pose hands, spot, apex; a dropped ball's rebounds
python unite_app.py --tune-bounce pobasketballunreal_dribble  # ball-floor damping for a 1.80 m -> 1.30 m rebound
```

## What the app ports

The app adds the same ball and contact pairs to its MuJoCo scene (values in the scene file) and builds the 17 inputs
exactly as `tools/unite_app.py` (`AppScene.observe`, including the dribble cycle state from `AppScene.update`), from
the current body poses. It proves parity against that module before it ships the brain.
