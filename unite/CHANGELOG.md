# UNITE Version History

Every UNITE contract release (`MAJOR.MINOR`, [RULES.md R46](RULES.md)). Brains, creatures, and apps work together only within one **major** version; **minor** versions keep the same interface and hashes.

Entries describe UNITE as it was on their date. Tools, creatures and files named in an older entry may have been
removed since; the v3.4 entry lists what was.

---

## v4.0 — 2026-12-19 *(Owner-approved virtual creature expansion; compatible major)*

- **PoRace scope:** Added `matt` (humanoid), `go2` (quadruped), and `stroller` (free/wheeled) v4 contracts.
  `unitree_r1_a5` remains the sole hardware-backed creature, and `grandma` remains an existing virtual humanoid.
- **Interface policy:** Legacy PoRace 103/29, 48/12, 42/12, and 20/3 policies are evidence only, not warm-start
  compatible with redesigned v4 role interfaces.
- **PoRace migration:** The app adopts five v4 contracts; copied v3 R1 packages are retained as retired artifacts and
  must be replaced by v4 packages from the Dark Factory before UNITE release use.

---

## v4.0 — 2026-12-11 *(MAJOR — stored v3 brains are refused until re-certified; no retraining)*

One purpose, stated by the owner: a brain trained on the site runs unchanged in the Unreal apps, in the site
Playground, and in PoRobotTrain on the virtual R1 and then the physical one. v4 removes what stood in the way of
that or added nothing to it. It changes how a brain is identified and described, **not what a brain computes**: the
131 / 28 layout, the physics, the envelope's numbers and the pass rules are the same, and the regenerated golden
observations are bit-identical.

**Contract (`contract_version: 4`)**

- **Hashes cover exactly what a brain depends on.**
  - `morphology_sha256` no longer covers the robot's wiring. `motor_slot` and `hardware_sign` are gone from
    `morphology.joints`; the motor slots are only in the unhashed `hardware` block (a copy of `hardware.json`). A
    wiring fix found during bring-up no longer refuses every brain.
  - `interface_sha256` now also covers `roles.mask` and `roles.morphology_desc` (both are inputs of every brain and
    were in no hash), and each slot's rule is hashed once instead of twice.
  - `physics_sha256` is unchanged (`04910ad7…`), MuJoCo version included (R17).
  - New values for `unitree_r1_a5`: morphology `e3390c0543a0f42b…`, interface `bc754c0dd849d42e…`.
- **One fingerprint recipe** (`pocontract_lib.fingerprint`): sorted-key compact JSON without any `_...` key. The
  contract hashes, the envelope, the eval rules, a posture skill and an app scene all use it; before, there were
  four recipes, and editing a comment in the envelope made every card stale.
- **Removed from the contract:** the always-empty `morphology.geoms`, the always-null `morphology.imu_site`,
  `roles.morphology_id` and `roles.morphology_onehot_size` (the one-hot era), `legacy_interfaces`, and
  `locomotion.profile` / `locomotion.termination` (when an episode ends is a training rule: it lives only in
  `training-envelope.json`, `env.termination`). The schema lost its unused optional properties and now rejects
  unknown ones in `morphology`, `roles` and `locomotion`.
- **Generated runtimes** (`emit_contract.py`) read the motor slots from `hardware` and no longer emit a morphology
  id.
- **`tools/build_creatures.py --vendored`** re-emits `contract.json` from the files already in the creature folder,
  for a version change on a machine without the source MJCF. `--check` proved the vendored files reproduce the v3.4
  contract exactly before the change.

**Brains**

- **Sidecar: one `scope`, one `ready`.** `scope` is `portable`, `posture` or `app`; `ready` says it passed the gate
  of its scope; `robot_ready` says it may drive the real robot within that scope. `portable` stays and means exactly
  `scope == "portable"` and `ready`. Removed: `posture_portable`, `posture_robot_ready`, `app_ready` and their
  reason lists.
- **Re-certification instead of retraining** (R46). [`migrations/v3-to-v4.json`](migrations/v3-to-v4.json) lists
  every v3 fingerprint and the v4 fingerprint of the same content. `tools/recheck_brains.py migrate` accepts a brain
  only when every pin in its card and sidecar is a v3 value in that table, rewrites the pins, grades the brain again
  on its corners and writes the v4 sidecar. The ONNX is never touched. Steps: [`docs/MIGRATE-V4.md`](docs/MIGRATE-V4.md).
  All 15 stored brains were re-certified this way on 2026-12-11, on a laptop CPU in about 12 minutes of grading,
  each with the verdict it had under v3 (2 portable, 13 posture).
- **Index entries** carry `contract_version`, `scope` and `ready`. The site decides a brain's major from its index
  entry first, because a sidecar cached on a PC can be older than a re-certification.
- **Posture cards pin the skill only** (`posture.skill_sha256`). The whole-file pin and `postures.history.json` are
  gone.
- **Envelope v4:** the same numbers (new fingerprint `67971e4d8bc3…`). Removed, each after proving no code reads it:
  `env.profiles` (its `upright_legged` termination was a copy of `env.termination`), the `earth` block (gravity is
  enforced by `world_limits.gravity` and the contract's physics) and `robot.deploy_gate` (the check reads the card's
  own). The multi-archetype wording is gone.
- **Skill and scene fingerprints:** all 19 posture skill fingerprints are the same in v3 and v4; the 24 eval-rule
  fingerprints (`EVAL_RULES_VERSION = 3`, same pass logic) and the app scene fingerprint (content, no longer file
  bytes) change.
- **`tools/brains.py publish --recertify`** replaces a stored brain's sidecar, card and log and keeps its name, app,
  note and lineage; the ONNX is never uploaded again. `fetch --no-verify` downloads a brain of an older major for
  `migrate`.
- **`tools/verify_policy.py`** checks the scope before any flag, and refuses a sidecar whose scope disagrees with
  the card beside it. `--require-robot-ready` passes a posture brain only together with `--require-posture`.
- **Trainer:** removed the cross-creature warm start, the body-size and upright scales that were always 1.0 for the
  R1, and the one-hot fallback. No default the R1 was trained with changed.

**Site and fixes**

- Brain status is shown in words from `scope` and `ready` ("Portable, ready", "Gantry posture, ready for the
  robot"); a brain of an older major reads "re-certify to play". v3 entries are still read until the store is
  re-certified.
- The Playground's default command for `supine_glute_bridge` and `supine_dead_bug` was missing, and
  `supine_arm_raise` defaulted outside its trained range; the gallery now derives the defaults from `postures.json`
  and a test compares the player's table with it.
- The gallery bake names its pictures `.webp`, as the stored ones are.
- Training jobs: `r1_stand_hard` gets `--curriculum full`; supine jobs made on the site use the same starting action
  noise (0.2) as the committed ones; a warm start whose checkpoint is missing stops the job at once with the missing
  path, before any training.
- The daily data refresh no longer rewrites a snapshot when only its timestamp changed.
- Removed: the one-entry model filter on the brains page, the `crawl` special cases in the Playground worker, two
  result fields nothing wrote, and the two end-to-end scripts for the deleted model-import flows.

**What each consumer has to do**

| Consumer | Change |
|---|---|
| Site Playground | nothing in the repo beyond this release; it plays a brain again once its v4 sidecar is published |
| Unreal apps | re-adopt (`tools/adopt_creature.py unitree_r1_a5 --lang cpp`), re-export model and brains (Step 6); the loader reads `scope` and `ready` |
| PoRobotTrain | the same, and read motor slots from the contract's `hardware.motor_slot` (or its own joint map) instead of `morphology.joints[].motor_slot`; a posture brain's `robot_ready` counts only with `--require-posture` |

---

## v3.4 — 2026-12-11 *(Compatible — same interface and hashes; every v3 R1 brain still loads)*

UNITE is cut down to its one creature, the Unitree R1 (owner, 2026-12-11).

- **Scope:** `unitree_r1_a5` (humanoid, 131 / 28) is the only creature. The schema's `kind` and `roles.archetype`
  accept `humanoid` only and `locomotion.profile` accepts `upright_legged` only. The R1's `contract.json`, its three
  hashes, its goldens, `training-envelope.json` and `postures.json` are unchanged, so no stored brain goes stale.
- **Removed:** model import from a rigged mesh (`unite_import.py`, `unite_rig_io.py`), creatures made from code
  (`unite_primitive.py`), their end-to-end test, the quadruped / arachnid / worm / free role sockets, the
  `limbless_crawler` profile and the `crawl` skill. On the site: the "add a model" flows (upload, presets,
  AI-generated and custom MJCF) and their preview; in the tools service: `/preview/*` and `POST /models`.
- **Already gone before this release, now also gone from the docs:** `unite.py`, `validate.py`, `role_env.py`,
  `role_ppo.py`, `role_agent.py`, `check_cross_app.py`, `morphology_descriptors.py`, the eyes v1 reference
  (`unite_eyes.py`, `eyes.json`, `eyes_golden/`; R48 is retired), `contract-adapter-example.json`, and the creatures
  `streetball_humanoid`, `matthew`, `grandma`, `g1`, `go2`, `kim`, `zombie`, `worm`, `worm3`.
- **`tools/check_creatures.py` recomputes the three hashes** from the stored contract
  (`pocontract_lib.recompute_hashes`), so a hand-edited `contract.json` is caught without the source MJCF.
- **Docs rewritten:** `RULES.md` (same rule numbers; §5 is now what an app repo changes, since apps no longer
  train), `README.md`, `docs/GOVERNANCE.md` (what each hash covers) and `docs/ROADMAP.md` (open work, and the list
  for the next major). A test fails when a UNITE doc names a tool or links a file that does not exist, or states a
  version other than `CONTRACT_MAJOR.CONTRACT_MINOR`.
- **No major in this release.** The hash-coverage fixes that need one followed the same day as v4.0.

---

## v3.3 — 2026-12-08 *(Compatible — same interfaces and hashes; every v3 brain still loads)*

App scenes and app brains ([RULES.md R53](RULES.md)): a skill can train with an app's objects and get extra inputs.

- **`apps/pobasketballunreal_dribble.json`**, the first scene: a FIBA size-7 ball (0.1205 m, 0.62 kg) for
  PoBasketballUnreal on `unitree_r1_a5`, contacts condim 3 (envelope), floor damping tuned at the R1's 5 ms step (a
  1.80 m drop rebounds 1.23 m, inside FIBA's 1.20-1.40 m), and a standing right-hand dribble task (apex 0.55 m, spot
  0.12 m ahead and 0.27 m right). In 40% of training episodes (never the eval) the ball starts just under the right
  hand, rising into it (the grandma dribble's assist spawn): without it the warm-started R1 never touched the ball in
  30M steps (`r1_dribble_v2`). Rewards follow PoBasketballUnreal's legacy grandma dribble levels (spot, hand on the
  ball, touch, rising-apex, bounce, clean bounce, drift, ball lost), scaled to the core terms.
- **Skill `dribble`** (catalog, `"app_scene"`): `unite_train.py --skill dribble` trains it on `--backend warp` or
  `cpu` with no new flag. Brains are 148 -> 28 (131 + 17), `portable: false`, `app_ready` for PoBasketballUnreal.
- **`tools/unite_app.py`**: the scene (ball, pairs, excludes, keyframes), reset, the 17 inputs and the task terms,
  one batched code path for numpy and torch (`--selftest` parity 5e-17); `--probe` and `--tune-bounce`. CPU and GPU
  ball physics agree to 1e-4 m (floor and hand drops). GPU cost: 25.3k vs 27.0k env steps/s on the RTX 2060.
- **Warm start from the creature's own brain:** `--resume-from` a checkpoint of the same creature without the app
  inputs (the R1 stand brain) widens the actor's and critic's first layer with zero columns for the 17 inputs, so the
  app brain starts as that brain (from scratch the R1 falls in 1.1 s and the first hours go to standing). The
  pipeline scores an app brain on clean bounces per minute, not corners (an idle robot passes every corner).
- **Hooks:** `unite_eval._build_eval_model(app=)` and `app_scene_of(skill)`, `RealEarthEnv`, `WarpEnvPool` (body
  poses recomputed after each step for the hand inputs), the card's `app_scene` block, `verify_policy.py
  --require-app`, and `brains.py` checking an app brain as its app does.

---

## v3.2 — 2026-12-03 *(Compatible — same interfaces and hashes; every v3 brain still loads)*

Safe hardware postures and measured values for the R1 ([RULES.md R49–R51](RULES.md), numbers in
[`postures.json`](postures.json)).

- **R44: brains carry their model (2026-12-08, no contract change).** `brains.py publish` also stores a snapshot of
  `creatures/<id>/` under `_models/<id>/<model_sha256>/` and links it from the brain's `brains.json` entry;
  `fetch --with-model` and `restore-model` bring it back. A model deleted on Step 1 no longer strands its brains.
- **R43: the first bring-up stage measures `sim_real_diff` (2026-12-07, no contract change).** Before, PoRobotTrain's
  deploy gate wanted a `sim_real_diff` before any stage, and a diff needs a real run of that brain, so no brain could
  ever start. Now the first stage (`gantry` on the stand, or a posture brain's one stage) may start once the load
  check and the calibration pass, and it is recorded as passed only when the diff of that run's own log is inside the
  limit (< 5° per joint, ≥ 500 ticks). Later stages, the limits and `--require-robot-ready` are unchanged.
- **Nine more stand skills, and a new skill no longer makes the others stale (2026-12-06, no contract change;
  `posture_version` 3):** `waist_twist`, `arm_reach`, `cheer`, `elbow_curl`, `wrist_turn`, `air_squat`, `ankle_flex`,
  `air_march`, `air_kick`, all on the gantry, each checked first by driving the twin with the reference itself (no
  self-contact, torque under 25% of the limit, speed under the cap; `wrist_turn` turns the upper arms outward only,
  inward the forearm touches the body).
  - **R50 pin per skill.** A card now pins `posture.skill_sha256`: its own skill, its posture and the shared pass
    rule. Adding or changing another skill leaves it valid. Older cards name only the whole file and are checked
    through `postures.history.json` (v1, v2, v3 recorded), so `r1_arm_wave_v10`, `r1_leg_swing_v1` and
    `r1_supine_leg_cycle_v1` are posture-portable again as they are: the retrain announced in the entry below is not
    needed.
  - **`unite_train.py --reference-warmup N`** (GPU, posture skills, a new brain only): before PPO the actor is fitted
    to the action that puts the PD targets on the skill's reference motion, on states from the full-envelope env
    (the actor's own actions are mixed in, up to 80% of the worlds). PPO then trains across the envelope as before and
    the posture eval decides. Why: `r1_gantry_hold_v1` (new brain, action std 0.8) ended 0/5 after 900 iterations
    although a zero action passes (0.010 rad), because the noise alone broke the 1 rad/s speed cap on 26 joints;
    `r1_head_look_v1` (warm-started from a brain that holds still) had not moved the head after 900. Every posture
    job in `unite_pipelines.json` now runs `--reference-warmup 150 --init-std 0.2`. The card records
    `trainer.hyperparameters.reference_warmup_iters`. During the warm-up the worlds are driven with exploration
    noise (without it the actor learned to copy its previous action and drifted), the learning rate drops for the
    last third, and the first 15 PPO iterations train the critic only with lr capped at 1e-4 (the first PPO step
    otherwise undid the fit, KL 2.7).
  - **`head_look` slowed** (0.08-0.16 Hz, yaw 0.45 rad, `max_torque_frac` 0.65): as first defined the reference
    itself needed 62% of the head-yaw motor's torque and 2.17 rad/s, so no brain could pass. **`air_squat`
    softened** (hip -0.45, knee 0.7, ankle -0.2).
  - **`unite_pipeline.py`** starts a consumer's `accept_brain.ps1` without the inherited `PSModulePath`
    (Windows PowerShell under pwsh 7 could not find `Get-FileHash`, so acceptance returned no verdict).
  - **Trained 2026-12-06/07, posture-portable and accepted by PoRobotTrain:** `gantry_hold`, `air_step`,
    `head_look`, `waist_twist`, `elbow_curl`, `ankle_flex`, `wrist_turn`, `air_march`, `air_squat`, `air_kick`.
    **Not passing yet:** `arm_reach`, `cheer`, `supine_hold`, `supine_arm_raise`.
- **Two first-trial stand skills (2026-12-06, no contract change; `posture_version` 2):** `gantry_hold` (hold the
  rest pose on the stand, nothing moves: the first thing to run on the real R1) and `head_look` (nod with head
  pitch, or look left and right with head yaw; every other joint holds). Same 131/28 interface and hashes.
  `postures.json` changed, so its sha256 changed: every posture card written before this pins posture_version 1 and
  fails `check_training.py` (R50), so `r1_arm_wave_v10`, `r1_leg_swing_v1` and `r1_supine_leg_cycle_v1` are no longer
  posture-portable and are retrained. R49's text now gives the gantry clearance as 0.18 m, the value in
  `postures.json` (it said 0.15 m).
- **One package folder, UNITE apps only (2026-12-06, no contract change; RULES.md R52):** every receiving repo keeps
  its UNITE brains in `unite/brains/<brain>/` (`unite.app.json` `brains_dir`, `.gitattributes` `unite/brains/** -text`),
  and Step 6 "Export to repo" offers only the Unreal apps and PoRobotTrain. PoBoxUnreal's `worm3_crawl_v1` and
  PoRobotTrain's three R1 brains moved there (from `data/models/` and the git-ignored `logs/unite/`).
- **Creatures made from code (2026-12-05, no contract change):** `tools/unite_primitive.py` builds a simple creature
  from MuJoCo shapes only, starting with a worm of 2 to 7 capsule segments on the `worm` socket (67 / 12). No rig, no
  `skin.glb`: its shapes are its only visuals (RULES.md C1, R47). Step 1 of the site offers it as "Make a simple
  creature from code"; `worm3` (3 segments, 4 motors) is the first one.
- **Crawl must cover ground (2026-12-05, envelope unchanged):** a crawl brain that never moved passed all 10 corners
  and was stamped portable (worm3: x = -0.008 m after 10 s), because the speed-tracking reward's tolerance (0.5 m/s) and
  the eval's 0.25 m/s error limit are a walking humanoid's and a crawl is commanded 0.08 to 0.15 m/s. The crawl skill
  (`unite_eval.SKILL_TASKS`) now sets `track_sigma_mps: 0.06` (both trainers) and `progress_frac_min: 0.5`: each eval
  corner reports `progress_frac` (distance covered along the command / distance commanded) and a crawl corner passes
  only at 0.5 or more; `check_training.py card` applies the same rule. Every other skill is unchanged.
- **Rules fingerprint and re-check (2026-12-05, no contract change):** a card's `eval.rules_sha256` records the rules
  its corners were graded under (`unite_eval.rules_sha256`: `EVAL_RULES_VERSION`, the skill's task, the envelope's eval
  block; written by `unite_train.py` and `unite_eval.py --stamp-card`). `tools/recheck_brains.py` grades every stored
  brain whose fingerprint is not today's again, exactly as its trainer did, and marks brains of models no longer in
  UNITE not portable. The site's Step 4 has a Re-check button; the 07:00 refresh runs it too (at most 45 minutes).
- **App acceptance for any creature (2026-12-05, no contract change):** `tools/accept_app.py` checks an exported
  brain with the app's own files: its `contracts.lock.json` lists the creature with the brain's hashes, its generated
  runtimes match the contract, and the brain, its observation built by the generated runtime, does its skill in the
  contract physics (a crawl covers `progress_frac_min`), filmed to `clip.gif`. Step 6 runs it on every export; an
  app's in-engine self-test (PoBoxUnreal's `accept_brain.ps1`) still runs too, for the creatures it plays.

- **Postures (R49):** a skill is trained and certified in a posture. `standing` is every earlier skill, unchanged
  (same env, same 10 corners, bit-identical rollouts). New: `gantry` (the pelvis welded to a mocap anchor 0.18 m above
  the standing keyframe, compliance of PoRobotTrain's stand, feet in the air; no fall rule, an episode ends if the
  pelvis is torn more than 5 cm off the anchor) and `supine` (the keyframe turned onto its back, dropped and settled;
  no fall rule, an episode ends if it rolls or sits up more than 60°). Push, slope and roughness do not apply to them
  (drawn, then zeroed; the card declares them `[0, 0]`); every other R37 factor and the observation noise stay.
- **Posture skills:** `air_step`, `leg_swing`, `arm_wave` (gantry), `supine_hold`, `supine_leg_cycle`,
  `supine_arm_raise` (supine). Same 131/28 interface: the three command floats carry the skill's command (cycle Hz,
  amplitude, side/axis; `command.meaning`), the gait-phase slot the skill's cycle clock; a new command takes effect
  at a cycle boundary. Reward: the ten core terms (base velocity target 0) plus `task_track` (follow the skill's
  reference motion), `task_joint_speed` and `task_torque_cap` (each skill declares `max_joint_speed_rad_s` and
  `max_torque_frac`, which a robot-side runner enforces too).
- **Posture eval and portability (R50):** the posture's corners (gantry 5, supine 7: the envelope's own corner specs
  that apply) and a stricter pass rule: no termination at all, the skill's torque and joint-speed caps, zero
  joint-limit hits, base drift ≤ 0.25 m/s, tracking RMS under the skill's limit. A posture brain is never `portable`
  (that stays "free-standing on real Earth", so every existing loader refuses it); it earns `posture_portable` for its
  posture only, loaded with `verify_policy.py --verify-sidecar --require-posture gantry|supine`. The card records the
  posture block (name, `posture_version`, `postures_sha256`, command meaning, limits, pass rule).
- **Measured values (R51):** `creatures/<id>/measured.json` (with provenance: date, source tool, source file, robot
  log) is applied by `build_creatures.py` on the next build: per-joint armature/damping/frictionloss, encoder zero
  offsets into `hardware.json`, measured total mass; its hash goes into the physics block. Absent or empty: no change.
  `--measured-from <sim_calibration.yaml> --robot-log <log>` writes one from PoRobotTrain's calibration. None is
  applied yet: the R1 creature and every hash are unchanged.
- **Tools:** `tools/unite_posture.py` (posture model, reset poses, reference motions and posture maths shared by the
  CPU env, the GPU env and the eval; `--selftest`), posture paths in `unite_train.py` (both backends),
  `unite_warp_env.py` (per-world gantry anchor; `physics_parity(..., skill=)`), `unite_eval.py`, `check_training.py`,
  `verify_policy.py`, `unite_pipeline.py` (stops on `posture_portable`); six `r1_*` posture jobs in
  `scripts/global/unite_pipelines.json` and a CPU cloud example (`unite_r1_supine_hold_cpu`).

---

## v3.1 — 2026-12-03 *(Compatible — same interfaces and hashes; every v3 brain still loads)*

Eyes for the app-level policy ([RULES.md R48](RULES.md), [docs/EYES.md](docs/EYES.md)).

- **Eyes v1:** a standard ray fan for the Tier 2 policy (the app's planner): 27 rays (elevations −30°, −10°, +10° ×
  azimuths −60°…+60° in 15° steps) from each creature's eye point in its heading frame, reporting distance ÷ range
  and a one-hot class (`none, ground, static, agent, object`): 162 floats. Numbers in `eyes.json`; the R1 sees from
  its real `head_camera` site.
- **Reference and goldens:** `tools/unite_eyes.py` (MuJoCo `mj_ray`, own geoms see-through); `eyes_golden/<id>.json`
  holds the answer in a fixed scene (wall, ball, another agent) for all 9 creatures; `unite.py eyes --check` guards it.
- **Unchanged:** the Tier 1 motor brain never sees; its v3 inputs, every contract and every hash stay as they were.
- **Trainer (`tools/unite_train.py`), same day:** `--curriculum full` trains on the whole envelope from the first
  iteration. Fine-tunes and the pipeline's resumed chunks use it: each chunk is its own run, so the staged curriculum
  restarted at nominal Earth every 500 iterations (only the last 40% of a chunk saw the full envelope).
  `--push-on-prob P` sets the share of episodes with pushes (default 0.6, like every factor); push strengths and the
  envelope are unchanged. Both are recorded in the card (`trainer.hyperparameters`). The R1 jobs use them: `r1_stand`
  now fine-tunes from the walk brain, because the from-scratch stand brain never learned to step (it fell at every
  0.8 m/s push and facing downhill on 8°).

---

## v3.0 — 2026-12-02 *(Breaking — `contract_version: 3`, `envelope_version: 3`, MuJoCo 4.1.0)*

Multi-archetype non-humanoid support and body-relative real-Earth training.

- **Per-archetype role sockets (`roles.archetype`):** Replaced the single humanoid-only 131/28 layout with dedicated pinned interfaces per body class (`n_obs = 4 × n_roles + 19`):
  - `humanoid` (`131 / 28`)
  - `quadruped` (`67 / 12` — `go2` moved from humanoid leg stuffing onto native quadruped roles)
  - `arachnid` (`115 / 24` — 8 legs × coxa/femur/tibia, ready for spiders)
  - `worm` (`67 / 12` — 6 segments × pitch/yaw)
  - `free` (native per-joint slots for arbitrary custom rigs)
- **Non-humanoid starter creature (`worm`):** Added procedural MJCF `unite/sources/worm.xml` (5 capsule segments, 8 pitch/yaw DoF, ~0.60 kg) alongside rigged mesh imports, plus the `crawl` locomotion skill (`worm_crawl`).
- **Locomotion & termination profiles (`contract.locomotion`):** Split `upright_legged` (fall-height + upright checks) from `limbless_crawler` (no upright/height fall termination, zero upright reward penalty).
- **Body-relative real-Earth envelope (`envelope_version: 3`):** Switched payload randomisation and the `payload_hi` eval corner from fixed kilograms (`-1..3 kg`) to a fraction of body mass (`base_payload_mass_frac: [-0.05, 0.15]`), and scaled `push_max_mps`, `terrain_rough_max_m`, and `com_offset_m` relative to `body_scale_m` via shared `pocontract_lib.resolve_locomotion()`.
- **Continuous morphology descriptors (`morphology_desc[8]`):** Replaced the fixed 8-slot `morphology_onehot` with 8 normalized physical descriptors so unlimited creatures are supported.
- **Unified tooling & E2E:** Added shared `unite/tools/pyproject.toml`, `unite.py sync`, auto-`uv` gallery builds, Development-only `/global/unite/live?creature=...&run=...` local ONNX playback, and `scripts/e2e-unite.ps1`.
- **Migration:** Removed all v2 contracts and rebuilt all 10 creatures, skins, golden observations, and browser runtimes onto v3. Existing v1/v2 brains are flagged *"retrain to play"*.

---

## v2.1 — 2026-12-01 *(Compatible minor — `contract_version: 2`, MuJoCo 4.1.0)*

- **Rigged mesh importer (`tools/unite_import.py`):** Added direct import from rigged `.glb` and `.fbx` (Mixamo, UE5 Mannequin, or generic geometry) into complete UNITE creatures (`creature.xml`, `role_map.json`, `contract.json`, and re-bound `skin.glb`), shipping `kim` and `zombie`.
- **Same v2 interface:** Kept the 131/28 interface and hashes unchanged so all v2.0 brains continued to load without retraining.

---

## v2.0 — 2026-11-30 *(Breaking — `contract_version: 2`, `envelope_version: 2`, MuJoCo 4.1.0)*

- **MuJoCo 4.1.0 & MuJoCo Warp GPU training:** Upgraded physics pin from 4.0.0 to 4.1.0 and added `tools/unite_warp_env.py` (`unite_train.py --backend warp`) for 4,096-world GPU training.
- **Browser live 3D player (`/global/unite/live`):** Added MuJoCo 4.1.0 WASM + ONNX Runtime Web in a worker with three.js skin rendering (`R47`), parity verification against trainer trajectories, and interactive 10-corner test conditions.
- **Contract major gating (`R46`):** Added explicit `contract_version` checking in the crawler, Blazor UI, and live player so older v1 brains are refused with a clear *"retrain to play"* message.

---

## v1.0 — 2026-11-27 *(Initial contract — `contract_version: 1`, `envelope_version: 1`, MuJoCo 4.0.0)*

- **One schema, one generator, many runtimes:** Established `pocontract.schema.json`, canonical 28-role humanoid socket (`131 / 28`), three-hash sidecar pinning (`morphology_sha256`, `interface_sha256`, `physics_sha256`), and zero-allocation runtime codegen (`emit_contract.py` for Python, C++, C#, JS).
- **Initial 6 creature prefabs:** `unitree_r1_a5` (hardware-backed), `go2`, `matthew`, `grandma`, `g1`, and `streetball_humanoid`.
- **Real-Earth training standard (`R35–R44`):** Defined the 10-corner evaluator (`unite_eval.py`), training card verification (`check_training.py`), export guard (`verify_policy.py`), and shared brain store (`brains.py`).
