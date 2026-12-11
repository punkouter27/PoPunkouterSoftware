# Notes for the other PC (PoRobotTrain and the GPU)

Written 2026-12-11 on the laptop that has neither PoRobotTrain nor a GPU. These are the jobs that could not be done
there. Delete each section when it is done, and this file when it is empty.

**Where things stand.** UNITE is at contract v4.0 and the live site runs it. All 15 R1 brains in the store are v4:
the same ONNX files as before, with new sidecars and cards. Nothing was retrained and nothing needs to be.

**A brain's name is not the contract version.** `r1_stand_v5_portable` is the fifth stand brain; `r1_walk_v12_portable`
is the twelfth walk brain. Both are UNITE v4 brains. The contract version of a brain is `contract_version` in its
sidecar and in [`../brains.json`](../brains.json).

Before anything else, on that PC:

```powershell
cd <PoPunkouterSoftware>
git fetch origin; git rebase --autostash origin/master     # needs d6cd2bc or later
az login                                                   # the brain store
```

---

## 1. Move PoRobotTrain to v4

PoRobotTrain still pins v3. The brains it already holds keep working with that pin, so nothing is broken today. It
cannot take a brain from the store again until it pins v4, because the store now holds v4 sidecars only, and a v3
loader refuses them on the hash check (the safe failure).

No training is involved. In the PoRobotTrain repo:

1. New lock and generated runtime:

   ```powershell
   python <PoPunkouterSoftware>/docs/unite/tools/adopt_creature.py unitree_r1_a5 --lang py --repo .
   ```

   `--check` instead reports whether the lock or runtime is stale, without writing.

2. The v4 model and brains: on the site, Step 6 "Export to repo". Or by hand, once per brain:

   ```powershell
   $t = "<PoPunkouterSoftware>/docs/unite/tools"
   uv run --project $t python $t/brains.py list
   uv run --project $t python $t/brains.py fetch <name> --out <folder> --with-model
   ```

3. Two changes in PoRobotTrain's own loader code. This was written without sight of that repo, so find the places
   by searching it for the old names:

   | Search PoRobotTrain for | What changed in v4 |
   |---|---|
   | `motor_slot`, `hardware_sign` | Motor slots are in the contract's `hardware.motor_slot` (joint name to slot), no longer on each joint in `morphology.joints`. `hardware_sign` is gone. The generated runtime's role-to-slot table is unchanged. |
   | `posture_portable`, `posture_robot_ready`, `app_ready`, `not_portable_reasons` | The sidecar says where a brain may run in `scope` (`portable`, `posture`, `app`) and whether it passed in `ready`, with `not_ready_reasons`. `portable` still means a free-standing brain that passed. A posture brain's `robot_ready` counts only for a robot held in its `posture`. |
   | `morphology_id`, `imu_site`, `legacy_interfaces`, `locomotion` `profile` | Removed from the contract. Nothing replaces them; delete the reads. |
   | `b49bb366`, `baa53c0e` | The v3 morphology and interface hashes, if any are written into code or config. The v4 values are `e3390c05…` and `bc754c0d…`; take them from the new lock, not from here. The physics hash `04910ad7…` is unchanged. |

4. Check the result:

   ```powershell
   python <PoPunkouterSoftware>/docs/unite/tools/accept_app.py --repo . --brain-dir <an exported brain folder>
   ```

   It writes `verdict.json` and a clip. Then run PoRobotTrain's own tests for the loader and the deploy gate.

5. PoRobotTrain's `deploy.json` gate pins a brain by `policy_sha256`. Those did not change, so existing gate files
   stay valid.

The same four steps apply to each Unreal app afterwards, with `--lang cpp`
([`MIGRATE-V4.md`](MIGRATE-V4.md) step 4).

## 2. Checks that need PoRobotTrain beside this repo

The R1's contract is built from `PoRobotTrain/mjcf/r1_twin.xml`. On the laptop that file was absent, so v4 was built
from the files already in the creature folder (`--vendored`), after proving they reproduce the v3 contract exactly.
With PoRobotTrain checked out beside this repo, confirm it:

```powershell
$t = "docs/unite/tools"
uv run --project $t python $t/build_creatures.py --check              # expect exit 0, no DRIFT, no STALE
uv run --project $t python $t/build_creatures.py --selftest-measured  # could not run on the laptop
```

If `--check` reports STALE, the source MJCF and the contract disagree. Do not rebuild over it: that would change
the hashes and refuse every brain. Find out which side moved first.

## 3. Checks that need the GPU

The Warp (GPU) training path was only compiled on the laptop, never run. Everything that did run used the CPU
backend. On the GPU machine, a short run proves it under v4:

```powershell
pwsh ./scripts/e2e-unite-twins.ps1 -Local      # the full workflow on the R1; about 1 minute on the laptop's CPU
```

The site picks the GPU backend itself when the PC has an NVIDIA GPU. To be sure the GPU path ran, open the run's
folder and check that `launch.txt` contains `--backend warp`, and that the brain's sidecar is v4
(`contract_version: 4`, with `scope` and `ready`). If the test trained on the CPU anyway, start one Quick-test from
the site's Start page and check the same two things. The test needs the trainer's Python at
`scripts/global/.local/envs/robottrain` ([`../../testing.md`](../../testing.md)).

## 4. Decide: the two stand training jobs

The jobs `r1_stand` and `r1_stand_hard` in `scripts/global/unite_pipelines.json` continue from two old checkpoints
under `docs/unite/behaviour_runs/`: `r1_stand_v4_portable/latest.pt` and `r1_stand_release/latest.pt`. Neither file
exists any more, so both jobs now stop at the start with a clear message instead of quietly training from nothing.
(`r1_stand_v4_portable` is the fourth stand brain, an ancestor of the published fifth; the "v4" is not the
contract.)

This does not affect the published stand brain. It matters only if a better stand is wanted. Then either:

- point both jobs at the published brain's checkpoint, which the store keeps
  (`brains.py fetch r1_stand_v5_portable --out <folder> --with-checkpoint`), or
- remove the two jobs.

## 5. Still open on the laptop side

- The cloud end-to-end test (`pwsh ./scripts/e2e-unite-twins.ps1 -Login`, then `-Azure`) has not been run. It can
  run from either PC; it needs the Microsoft sign-in and one short Spot training run.
