# UNITE roadmap

What is open, in the order it should be done. The original five-phase plan (freeze the contract, one generator, the
role socket, a training env behind URLab, one gate) is finished or superseded; its history is in
[`../CHANGELOG.md`](../CHANGELOG.md).

---

## 1. Get the R1 onto the real robot

This is the goal everything else serves ([RULES.md §9](../RULES.md)).

1. Weigh the robot and calibrate the twin (`calibrate_sim.py` in PoRobotTrain: parity RMS ≤ 2°, max ≤ 5°).
2. Bring the result in through `creatures/unitree_r1_a5/measured.json` (R51). This changes `physics_sha256`, so
   **every R1 brain is retrained**.
3. Run the gantry posture brains through PoRobotTrain's deploy gate; the first stage measures `sim_real_diff` (R43).
4. Move the PoRobotTrain twin's world to `condim 3` so it passes `tools/check_training.py world`.

---

## 2. The next major (v4): do it in the same rebuild as step 1.2

A major refuses every stored brain, so it is only worth taking when a retrain is already forced. Applying
`measured.json` is that moment: one retrain then covers both. Nothing below is wrong with any brain today; each item
removes a way for a harmless edit to refuse every brain, or closes a gap in what the hashes prove
([GOVERNANCE.md §2](GOVERNANCE.md)).

| Change | Why |
|---|---|
| Take `motor_slot` and `hardware_sign` out of `morphology_sha256`; `hardware.json` becomes their only home | a wiring or sign fix found during bring-up would otherwise refuse every brain, with no change to the body |
| Hash `roles.mask`, `roles.morphology_desc` and `locomotion.termination` | they reach the brain or the training and are in no hash today |
| Drop the always-empty `morphology.geoms` and always-null `morphology.imu_site`, and the per-joint copies of the actuator gains | hashed dead weight that cannot be removed inside a major |
| Hash each slot's rule once (`obs_rules` repeats `observation.slots[*].rule`) | simpler recipe, same guarantee |
| One canonical-JSON recipe for every fingerprint (contract hashes, envelope, posture skill, eval rules), with `_comment` keys excluded | today a wording edit to the envelope makes every card stale |
| Replace `portable` / `robot_ready` / `posture_*` / `app_*` in the sidecar with one `scope` and one `ready` | one question ("where may this brain load?") has six fields and four `--require-*` flags |
| Drop `roles.morphology_onehot_size`, `legacy_interfaces` and the copied `hardware` block from the contract | unused or duplicated |

Not on the list: the MuJoCo version stays inside `physics_sha256` (R17).

---

## 3. Cleanup that needs no version change

From the 2026-12-11 review. None of it touches a contract, sidecar or card.

**Training and evaluation**

- One implementation of the reward terms, randomisation draws and termination for the CPU and GPU envs, the way
  `tools/unite_posture.py` and `tools/unite_app.py` already do it. Today they are written twice and have drifted
  (`arm_wave` command oversampling is GPU-only; `hold_centre` is CPU-only).
- One eval loop for standing and posture skills.
- A faster eval: vectorise the observation build and the limit checks (bit-identical), then run corners in parallel.
- Fewer trainer flags: per-skill presets in `skills/catalog.json`, one `--device` in place of `--cpu` /
  `--backend` / `--workers`.
- `r1_stand_hard` in `scripts/global/unite_pipelines.json` lacks `--curriculum full`, and `dynamic_job` uses a
  different `--init-std` for supine skills than the committed supine jobs.

**Tools**

- One place for the Python pins (`tools/pyproject.toml`); `mujoco==4.1.0` is typed in more than twenty files.
- One `sha256_file`, one `load_contract`, one exit-code table across the CLIs.
- Fewer round-trips in `tools/brains.py` (batch uploads, in-process sidecar check).

**Site**

- The posture default commands are hand-typed in `unite-sim.js` and `scripts/global/unite_gallery.py` and are
  missing `supine_glute_bridge` and `supine_dead_bug`; generate them from `postures.json`.
- Stop re-committing the data snapshots when only their timestamp changed.
- Serve the rules text only to the contract page; cache the creature's meshes as immutable.
- One typed reader for the brain index in place of eight.
