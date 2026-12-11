# UNITE roadmap

What is open, in the order it should be done. History is in [`../CHANGELOG.md`](../CHANGELOG.md).

UNITE has one job: a brain trained on the PoPunkouterSoftware site runs unchanged in the Unreal apps, in the site
Playground, and in PoRobotTrain on the virtual R1 and then the physical one.

---

## 1. Finish the move to v4

v4.0 (2026-12-11) changed how a brain is identified and described, not what it computes.

1. Done 2026-12-11: all 15 stored brains re-certified with `tools/recheck_brains.py migrate`
   ([`MIGRATE-V4.md`](MIGRATE-V4.md), [`../migrations/v3-to-v4.json`](../migrations/v3-to-v4.json)) with unchanged
   verdicts, and published with the v4 model snapshot. No retraining.
2. Done 2026-12-11: the v4 site is deployed.
3. **Re-adopt in each app** ([`NOTES-OTHER-PC.md`](NOTES-OTHER-PC.md) has the PoRobotTrain steps and the checks
   that need that PC): `tools/adopt_creature.py unitree_r1_a5` (new lock and generated runtime), then Step 6
   "Export to repo" for the model and its brains. PoRobotTrain first, then each Unreal app. The loaders change in two
   places: motor slots come from the contract's `hardware` block, and the sidecar says `scope` and `ready`.

---

## 2. Get the R1 onto the real robot

This is the goal everything else serves ([RULES.md §9](../RULES.md)).

1. Weigh the robot and calibrate the twin (`calibrate_sim.py` in PoRobotTrain: parity RMS ≤ 2°, max ≤ 5°).
2. Bring the result in through `creatures/unitree_r1_a5/measured.json` (R51). This changes `physics_sha256` and the
   physics itself, so **every R1 brain is retrained** (warm-started from the v4 brains).
3. Run the gantry posture brains through PoRobotTrain's deploy gate; the first stage measures `sim_real_diff` (R43).
4. Move the PoRobotTrain twin's world to `condim 3` so it passes `tools/check_training.py world`.

A wiring or motor-slot fix found during bring-up no longer refuses any brain: since v4 the wiring is outside the
hashes.

---

## 3. Cleanup that needs no version change

**Training and evaluation**

- One implementation of the reward terms, randomisation draws and termination for the CPU and GPU envs, the way
  `tools/unite_posture.py` and `tools/unite_app.py` already do it. Today they are written twice and have drifted
  (`arm_wave` command oversampling is GPU-only; `hold_centre` is CPU-only).
- One eval loop for standing and posture skills.
- A faster eval: vectorise the observation build and the limit checks (bit-identical), then run corners in parallel.
- Fewer trainer flags: per-skill presets in `skills/catalog.json`, one `--device` in place of `--cpu` /
  `--backend` / `--workers`.

**Tools**

- One place for the Python pins (`tools/pyproject.toml`); `mujoco==4.1.0` is typed in more than twenty files.
- One `sha256_file`, one `load_contract`, one exit-code table across the CLIs.
- Fewer round-trips in `tools/brains.py` (batch uploads, in-process sidecar check).

**Site**

- Serve the rules text only to the contract page; cache the creature's meshes as immutable.
- One typed reader for the brain index in place of eight.

---

## 4. What would need another major

Nothing is planned. For the record, these would each be a major with a retrain (they change what a brain computes):

- dropping the two masked toe roles and the constant inputs (`role_mask`, `morphology_desc`) from the 131 / 28
  layout. They cost nothing at run time and are what lets a second humanoid share the interface, so they stay;
- a new observation (vision, contact sensors) or a different control rate;
- a newer MuJoCo.
