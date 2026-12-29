# RULES.md — the UNITE rules

> **Owner rule:** UNITE comes from PoPunkouterSoftware. Only the Unreal apps and PoRobotTrain (the virtual and real R1)
> use UNITE; Unity apps do not, and neither do other Po apps. UNITE brains are **trained with the tools in
> `PoPunkouterSoftware/unite/tools`**, started from the PoPunkouterSoftware site
> ([`../docs/training-rule.md`](../docs/training-rule.md)), never inside the app's own repo. This includes `PoRobotTrain`. Apps
> only load the finished brain.

> **Scope:** UNITE centres on the physical Unitree R1 (`unitree_r1_a5`) plus rigged humanoid characters (e.g.
> `grandma`, `kim`) and audience creatures defined in `creatures/` and `scripts/global/unite_factory.json`. Every
> brain trained on the site runs unchanged in the Unreal apps, in the site Playground, and (for R1) in PoRobotTrain
> on the virtual and physical robot.

Paste this whole file at the start of a session **inside one UNITE app repo**. It aligns the session with the rules and
tells it what to change so the repo loads UNITE brains correctly.

**Use in:** `PoRobotTrain` and the Unreal apps (a repo with a `.uproject`).
**Do not use in:** Unity apps (`PoFootball`, `PoSoccer`, `PoSumo`) or any other Po app: they do not use UNITE (§5).

Numbers that change (the current version, the creature table, the brains) are not repeated here. They live in
[`CHANGELOG.md`](CHANGELOG.md), the generated [`creatures/INDEX.md`](creatures/INDEX.md) and [`brains.json`](brains.json).

---

## 0. Mission

Train in MuJoCo. Let a brain trained against the shared interface run in every UNITE app. Let the R1's brains reach
the physical robot.

> **Real Earth Physics & Gravity:** UNITE strictly enforces real Earth physics and gravity (`9.81 m/s²`,
> `gravity = [0, 0, -9.81]`) at true 1.0× real-time stepping (`timestep` and `control_dt` per contract) — never arcade
> gravity, slow-motion scaling, or altered physics — for maximum physical realism and sim-to-real fidelity.
> Virtual-world robot movement must match physical-world dynamics 1:1, with smooth, bounded joint motion inside realistic
> torque, angle, and velocity limits (no glitchy jitter, violent oscillations, or unrealistic joint snapping).

**"Use the UNITE framework" means: train a model and its brain once, so that both can be used in every UNITE app
without retraining.** A brain has done that only when all six hold:

1. the model (creature) comes from UNITE `creatures/`, pinned by hash; an app runs it from its own deployed copy (R1–R5, R26–R28);
2. the brain uses its creature contract's generated role interface, as a plain MLP with no normalisation in the graph (R6–R9);
3. it ships a sidecar and a training card (R10–R14, R39);
4. it is trained across the real-Earth envelope and passes all 10 eval corners: tier `release`, sidecar
   `scope: "portable"` and `ready: true` (R35–R42). A `dev` brain is not finished;
5. it is published to the shared brain store (R44);
6. every other app loads it unchanged with `--verify-sidecar --require-portable` (R13, R41).

Two kinds of brain are finished without being portable, each only in its own place: a **posture brain** (`scope:
"posture"`: the R1 on its stand or on its back, R49–R50) and an **app brain** (`scope: "app"`: a skill with an app's
object, such as dribbling, R53). Every sidecar says which of the three it is in `scope`, and whether it passed in
`ready`.

If a step cannot be met, stop and report it. Do not work around it.

---

## 1. How to behave in this session

1. Read the repo's `AGENTS.md` and `CLAUDE.md` first. Their rules win over this file except on the contract itself.
2. Say which rule number each change satisfies, and cite evidence (`file:line`, a command and its output). A claim
   without evidence is not a change.
3. Do not commit, push, deploy, or start a training run unless explicitly asked.
4. If the app needs a creature UNITE does not have, **stop and report it** (R28). Do not invent one, and do not
   hand-write interface constants to get unstuck.
5. Report what you grandfathered, what you did not do, and why. A partial result written down beats a claim.

---

## 2. Definitions

- **Model / creature** — the body: `creatures/<id>/` (physics, contract, rig and skin).
- **Brain** — a trained policy: `policy.onnx` with its sidecar, training card and log.
- **Contract** — `creatures/<id>/contract.json`, schema [`pocontract.schema.json`](pocontract.schema.json).
- **Interface** — `contract.observation` + `contract.action` + `contract.roles`.
- **Role-ordered** — indexed by `contract.roles.canonical_order`, **never** by MuJoCo joint order.
- **Sidecar** — the JSON beside an `.onnx` that pins the hashes.
- **Lock** — `contracts.lock.json` at an app's root: the contract path plus its three hashes.
- **Legacy** — a policy trained before these rules. It stays, it is fenced, it is never promoted.

---

## 3. The concept in one page

**Six layers that must match** (details in [`docs/PORTABILITY.md`](docs/PORTABILITY.md)):

| # | Layer | Must match | May differ |
|---|---|---|---|
| 1 | World | recorded contact block and solver `cone` | the environment, within the trained distribution |
| 2 | Solver | `timestep`, `integrator`, `solver`, `iterations`, `cone`, `jacobian`, `impratio` | — |
| 3 | Body | masses, inertias, joint axes/ranges/damping/armature, actuator gains | — |
| 4 | Timing | physics dt, decimation, policy rate, latency | — |
| 5 | Interface | slot order/size/scale/frame, action rule, clip, normalisation placement | — |
| 6 | Mapping | which actuator drives which joint, PD law; on the robot, the motor slot (`hardware`) | — |

> **Contracts must be identical. Worlds must sit inside the trained distribution.**

Identical worlds are **not** a goal; forcing every game onto one floor collapses them into one game. The transfer
mechanism is randomisation during training (friction, terrain, payload, encoder bias, pushes), not cloning a floor.

**Compatibility ≠ fidelity.** Compatibility makes a brain *loadable*; fidelity makes it *correct*. The R1 is
compatible and not yet fidelity-verified (§9).

---

## 3a. Core rules

The eight rules you follow. Everything in §4 (R1–R53) is how the tools check them: each core rule names the checks
that enforce it, and those run automatically (the creature checks, the export guard, the loader, the eval, the brain
store). The Unreal render rules (R29–R34) and the legacy rules (R22–R23) are an appendix for the apps that need them.

- **C1.** **Models are explicit and owner-approved.** `unitree_r1_a5` is the only hardware-backed creature. Its physics
  come from PoRobotTrain's twin, its rig and skin travel as `skin.glb`, and every other body is an owner-approved
  virtual/game model. The 2026-12-19 decision adds PoRace `matt`, `go2`, and `stroller`; `grandma` was already present.
  *Checked by R1–R5, R21, R28, R47.*
- **C2.** **Every brain speaks its creature's pinned role interface:** generated by the contract (for example,
  humanoid 131/28 or quadruped 67/12), exported as a plain MLP ONNX with a sidecar of hashes. *Checked by R6–R13.*
- **C3.** **One physics per major version:** UNITE v4 is MuJoCo 4.1.0 on real Earth (gravity, SI units, fixed control
  rate); MuJoCo steps the model, the app only renders it. *Checked by R15–R19, R46.*
- **C4.** **Train only with the UNITE trainer** (`tools/unite_train.py`, CPU or `--backend warp` GPU) in
  PoPunkouterSoftware, on the real-Earth envelope; every brain gets a training card, a log and a speed record.
  *Checked by R24, R25, R35–R39, R42.*
- **C5.** **A brain is done at release tier** (≥ 10M env steps) **when it passes all 10 test conditions.**
  *Checked by R40, R41.*
- **C6.** **Finished brains go to the shared brain store** with a plain-language run report, and reach an app (an
  Unreal app or PoRobotTrain only) as one package in its `unite/brains/<brain>/`, with the model it was trained on in
  `unite/models/<id>/`. *Checked by R26, R27, R44, R45, R52.*
- **C7.** **Apps load only brains that match:** same contract major, same hashes, a `scope` the app may run, and
  `ready`; never patched to fit; no
  shared code between repos; an app runs only its own deployed copy of the model and brain, never files read from
  PoPunkouterSoftware. *Checked by R13, R14, R16, R20, R26, R27.*
- **C8.** **The real robot only through its deploy gate** (calibrated twin, staged bring-up). *Checked by R21, R43.*

---

## 4. The rules — R1 to R53

Rule numbers are stable: other repos cite them. A rule that no longer applies is marked **Retired** and keeps its
number.

### Creature

- **R1.** A creature comes from `PoPunkouterSoftware/unite/creatures/<id>/contract.json`. Never a hand-written copy.
- **R2.** A creature is a portable prefab: no `meshdir`, meshes referenced as `meshes/<name>`,
  `angle="radian"`, no floor/lights/ground textures. The host supplies `<geom name="floor">`.
  Verified behaviour, not style: `<include>` discards `meshdir`, and the host's `<compiler>` wins over
  an included file's.
- **R3.** The mount snippet is exactly `<compiler angle="radian" autolimits="true"/>` +
  `<include file="…/creature.xml"/>` + a `floor` geom.
- **R4.** The creature is built by `tools/build_creatures.py` from its source MJCF and must pass
  `tools/check_creatures.py`: identical joint tables standalone and through a foreign `<include>`, no joint axis,
  range or mass changed by the split, and the three hashes recomputed from the contract equal the stored ones.
- **R5.** Never invent a role or reorder `canonical_order`. A new role is a new major and a retrain for every policy.

### Brain

- **R6.** Observation is generated from the creature archetype as `4 × n_roles + 19` floats:
  role-ordered joint position, velocity, previous action and mask plus base angular velocity, projected gravity,
  commands, gait phase, and morphology descriptors. The humanoid form is 131/28. Missing roles are zero-filled and
  held at nominal.
- **R7.** Action has one entry per canonical role: `clip(default + a*action_scale, soft_limit_lo, hi)`. Position
  actuators receive joint targets; direct actuators receive control values; passive roles are never actuated.
- **R8.** Frames, scales and per-slot meaning are exactly `contract.observation.slots[*].rule`.
- **R9.** No normalisation inside the ONNX graph. Plain MLP, pinned opset. Normalisation lives in the
  runtime and is declared in `contract.observation.normalizer`. An ML-Agents export violates this by
  construction.
- **R10.** Every `.onnx` ships a sidecar: `policy_name`, `n_obs`, `n_action`, `opset`, `input`,
  `output`, `interface_sha256`, `morphology_sha256`, `physics_sha256`, `policy_sha256`, `mujoco`,
  `contract_version`, and where it may run: `scope` (`portable`, `posture` or `app`), `ready` and `robot_ready`, each
  with its reasons, earned through the training card (R41, R43, R50, R53). The full list is in
  [`docs/GOVERNANCE.md`](docs/GOVERNANCE.md).
- **R11.** **The export entrypoint aborts** when the layout it would produce differs from
  `contract.hashes.interface_sha256`, printing both and the first differing slot. This guard, not a
  comment, is what makes every future brain conform.
- **R12.** Parity before shipping: observations against the creature's golden (`golden_role_obs.npz`,
  `tools/role_obs.py --verify`) within 1e-5; ONNX vs trainer actions ≤ 1e-5. A screenshot of the creature moving
  is not evidence.
- **R13.** A policy may be adopted by another app only if its sidecar `interface_sha256` matches a
  creature contract. Otherwise: re-export (no retrain), add an explicit translator, or retrain. Never
  hand-patch an observation order to make a brain load.

### Runtime

- **R14.** The loader compares sidecar against contract and lock. On mismatch it **refuses**, logs the
  three hashes, and reports "policy incompatible". It never reorders, pads or rescales to fit.
- **R15.** If the app rebuilds the MJCF in-engine (URLab, a browser port), it reapplies
  `physics.option`, free-joint damping/armature and site positions from the contract at bind time, then
  asserts the fingerprint. Known losses: the `<option>` block, free-joint defaults, site positions,
  single precision.
- **R16.** MuJoCo steps the creature; the engine renders and observes. Contact physics never moves into
  the engine.

### Physics and hardware

- **R17.** One MuJoCo version per contract. Two versions are two contracts. Never average them.
- **R18.** Record the world contact block actually used: `friction` (3-vector), `solref`, `solimp`,
  `priority`, `condim`, plus solver `cone`. "Same friction" is not a specification.
- **R19.** Earth parameters are asserted, not assumed: gravity `[0, 0, -9.81]`, SI metres/radians/kg,
  and `timestep × decimation == control_dt`.
- **R20.** Compatibility ≠ fidelity. State which one you have actually established.
- **R21.** `unitree_r1_a5` carries a `hardware` block (bus topics and each joint's motor slot; a copy of
  `hardware.json`, outside every hash, so rewiring never invalidates a brain). Its policies additionally need
  the PoRobotTrain deploy gate and a matching `policy_sha256`. No other app may promote one.

### Legacy

- **R22.** Existing policies are grandfathered: registered as `legacy` with a note, left in place,
  never migrated and never promoted.
- **R23.** A test fails when a new `.onnx` appears without a sidecar, or with a sidecar whose interface
  hash matches no contract. This closes the leak without rewriting history.
- **R24.** The training entrypoint prints one line naming the contract and interface hash it is about to
  train against, so a log proves conformance.

### Governance

- **R25.** `PoPunkouterSoftware/unite` is a registry and generator, **not a monorepo**. No app code, builds, or
  per-game configuration lives there.
- **R26.** **A finished model and behaviour are physically deployed into the app; the app never reads
  PoPunkouterSoftware at run time** (owner, 2026-12-08). When a model (creature) and its behaviour (brain) are
  Complete and deployed to an app, the app gets a committed copy of everything it needs to run them, and runs from
  that copy only:
  - the brain package in `unite/brains/<brain>/` (R52);
  - the model in `unite/models/<creature_id>/`: the store snapshot `_models/<id>/<model_sha256>/` the brain was trained
    on (`contract.json`, MJCF, meshes, `measured.json`, `model.json` file list) plus the UNITE data the app's runtime
    uses for it (e.g. `postures.json`);
  - `contracts.lock.json` pins the hashes of that copy, so a fresh clone, CI and the robot run with no
    PoPunkouterSoftware beside them.

  Later changes in PoPunkouterSoftware (a regenerated contract, new physics, new tools) do not reach an app until it is
  deployed again on purpose through Step 6. Repos still share no code: an app never imports UNITE code into its build
  and keeps its own loaders. Training and evaluation stay in PoPunkouterSoftware (C4).
- **R27.** **Only the deploy makes the copy.** Step 6 "Export to repo" (or by hand `tools/brains.py fetch <name>
  --out <repo>/unite/brains` then `tools/brains.py deploy-model <id> --repo <repo>`) writes the brain and model byte
  for byte from the store, with `.gitattributes` `unite/** -text`. Never hand-edit a deployed `contract.json`, model or
  brain, and never copy files out of a training run folder or a working `creatures/<id>/`. To change a contract,
  change the source in PoPunkouterSoftware, regenerate, retrain if needed, and deploy again; the app's copy is replaced
  as a whole.
- **R28.** If a repo needs a creature `PoPunkouterSoftware/unite` does not have, stop and report it. Do not invent
  one. Since v3.4 that is every body except the R1.

### Unreal humanoid (render side) — details in [`docs/UNREAL-HUMANOID.md`](docs/UNREAL-HUMANOID.md)

- **R29.** Use three meshes, in one direction. MuJoCo body transforms are copied onto a sim proxy
  (`SK_<id>_Proxy`, one bone per body, no IK). Display meshes retarget from the proxy through one IK
  Retargeter at runtime. Copy world transforms, never per-axis joint angles.
- **R30.** Display meshes use the UE5 Mannequin hierarchy and bone names: Z-up, facing +X, cm, `root`
  on the floor, no root motion. IK Retargeter chains are named and mapped per the role table in
  `UNREAL-HUMANOID.md` §3, identically in every app.
- **R31.** The retarget pose of the sim IK Rig is the creature at `contract.action.default`. The
  Mannequin's retarget pose is edited to match it.
- **R32.** One MuJoCo↔UE conversion function (`×100`, negate Y, quaternion `(w,−x,y,−z)`), covered by a
  round-trip test. Fixed-step sim, interpolated render, no extrapolation.
- **R33.** No Chaos on the creature. The Physics Asset is query-only, the Character Movement Component
  never moves it, and no animation clip is blended into a sim-driven pose. Foot IK is cosmetic, applies
  to display meshes only, and is capped at 2 cm.
- **R34.** The proxy matches MuJoCo to ≤ 1 mm and ≤ 0.5° per body over a 5 s rollout. NNE uses the CPU
  backend, and there are zero per-tick allocations in the policy and observation path.

### Training & environment: real Earth (details in [`docs/TRAINING-ENV.md`](docs/TRAINING-ENV.md), numbers in [`training-envelope.json`](training-envelope.json))

- **R35.** One world envelope for the fleet, and it is **the real Earth** (`training-envelope.json`, envelope v4).
  - Gravity `[0,0,-9.81]`, SI units, and real floors, motors, sensors and latency.
  - Every training card pins the envelope's version and fingerprint (comments do not count).
  - Changing an envelope value bumps the version; old cards stop being `ready` until they are re-checked.
  - It also holds when an episode ends (`env.termination`: fall height, upright limit), for the trainer, the
    evaluator and the player alike.
  - Games that need non-Earth physics use app-specific brains. They never bend the envelope.
- **R36.** The env follows the standard:
  - observations and actions only through the contract;
  - episodes 10–30 s, with a timeout treated as truncation;
  - the fixed fall rule (height < 0.55 × home, or `|g_z|` < 0.3; `contract.locomotion.termination`);
  - the standard reset noise;
  - commands resampled every 4–10 s.
- **R37.** Randomisation and observation noise **contain** the real-world ranges: friction 0.3–1.5, payload −5% to
  +15% of body mass, CoM ±3 cm, PD gains, motor strength 0.8–1.0, joint friction, armature, encoder bias, 0–25 ms
  latency, gyro bias, 0.8 m/s pushes, 3 cm roughness and 8° slopes. Every app's `world.json` sits inside the world
  limits (`tools/check_training.py world`).
- **R38.** Locomotion skills carry the ten core reward terms with fixed signs, including `torque_l2` and
  `joint_limit`. Extra terms are named `task_*`. Every term is logged separately.
- **R39.** Every `.onnx` has a `<policy>.training.json` card and a `train_log.csv` beside it, written by
  the trainer. `tools/verify_policy.py --require-card` makes a missing card fatal. A card that breaks R35–R38 fails
  the export guard at any tier.
- **R40.** Before release, evaluate on all 10 envelope corners (≥ 20 episodes each). Every corner must
  pass: ≤ 1 fall/min, ≤ 0.25 m/s velocity error, peak torque ≤ 90% of the limit, and zero joint-limit hits.
- **R41.** `ready` is earned: a valid card, tier `release` or `robot` (≥ 10⁷ steps), every corner
  passing, and a benchmark. A free-standing brain that earned it is **portable** (`scope: "portable"`, `ready: true`;
  the sidecar also writes `portable: true`, which means exactly that). A brain from another app loads only with
  `--verify-sidecar --require-portable`, and the Unreal NNE loader enforces the same check.
- **R42.** Release and robot cards record `steps_per_s` (the trainer writes it; `tools/speed_ledger.py` keeps the
  history in `speed/runs.jsonl`).
- **R43.** **Physical robot.** An ONNX reaches a robot only if it meets all of these:
  - its card is tier `robot`, for a creature with a `hardware` block (R21);
  - the twin is calibrated (`calibrate_sim.py`: parity RMS ≤ 2°, max ≤ 5°);
  - `sim_real_diff` shows < 5° per joint at every tick over ≥ 500 ticks;
  - the owner app's deploy gate passed;
  - staged bring-up has passed in order, with `gantry` and `low_gain` done.

  `tools/verify_policy.py --require-robot-ready` refuses anything less. Deployment always goes through the
  owner app's deploy path, never by copying the file.

  **The first bring-up stage measures `sim_real_diff`.** Only a real run of the brain gives the log to
  compare, so the deploy gate may start the first stage (`gantry` on the stand; a posture brain's one
  stage, R50) once the load check and the calibration pass. It records that stage as passed only when the
  `sim_real_diff` of that run's own log is inside the limit. Every later stage needs the diff before it
  starts.

### Shared brain store

- **R44.** **Brains are shared through one store.** The model stays in git here (`creatures/`). Every
  brain worth keeping goes to the blob store with `tools/brains.py publish`: account `stpobrains` (PoShared
  resource group), container `brains`, folder `<creature>/<policy_sha256>/`. The index is the store's own
  `_index/brains.json`, written only by the tool with an ETag check, so the laptop and the Azure site share one
  list; `brains.json` here is its committed snapshot.
  - publish refuses a brain whose sidecar check fails (R14), unless `--legacy` stores it as evidence;
  - a stored brain never changes (its folder is its hash), and the container keeps 30 days of deleted versions;
  - another app gets a brain with `tools/brains.py fetch` (re-hashed, sidecar re-checked) and still loads it
    only with `--require-portable` (R41);
  - the store is private: Azure sign-in only, no keys and no public access;
  - every brain points at the model it was trained on: publish stores a snapshot of `creatures/<id>/`
    under `_models/<id>/<model_sha256>/` (one per content hash, with a `model.json` file list) and writes `model`
    in its `brains.json` entry. `restore-model` puts a deleted `creatures/<id>/` back. The same snapshot is what an
    app receives in `unite/models/<id>/` when the brain is deployed (R26, R27).
- **R45.** **Every exported brain gets a plain-language run report.** The export step runs
  `tools/run_report.py <brain>.training.json --before <previous best>.training.json`. It writes one page to the
  PoPunkouterSoftware site for a non-technical reader: the UNITE verdict, what happened in training, before vs after
  on each of the 10 test conditions, and the six UNITE checks.

### Contract versions

- **R46.** **Contract versions are MAJOR.MINOR; the current contract is UNITE v4.0** (2026-12-11). Every release and
  what it changed is in [`CHANGELOG.md`](CHANGELOG.md); what the hashes cover and what forces a major is in
  [`docs/GOVERNANCE.md`](docs/GOVERNANCE.md).
  - The **major** is the integer `contract_version` in every `contract.json`, lock, sidecar and generated runtime
    (`CONTRACT_MAJOR` in `tools/pocontract_lib.py`; the schema pins it with `"const"`, now 4). Brains, creatures,
    locks and apps are compatible **only within one major**. A loader refuses a brain, contract or lock whose major
    differs from its own (R14), with no conversion and no fallback.
  - A **new major** is allowed to be incompatible with every earlier one. It gets its own schema `const` and a
    regenerated creature; apps move to it one at a time, each re-pinning its lock. What happens to the stored brains
    depends on what changed:
    - **what a brain computes** (the observation or action layout, the roles, the physics, an envelope number, a
      pass rule): every brain is **retrained**;
    - **only how a brain is identified or described** (what a hash covers, the fingerprint recipe, removed fields):
      every brain is **re-certified** with `tools/recheck_brains.py migrate`. The major ships a table
      (`migrations/v<old>-to-v<new>.json`) of each old fingerprint and the new fingerprint of the same content; a
      brain is accepted only when every one of its pins is an old value in that table, is then graded again on its
      corners, and gets a new sidecar. Its ONNX is never touched. A brain with any other pin is retrained.
    v4.0 is of the second kind.
  - A **minor** is a compatible change: the same interface, `interface_sha256` and contract hashes, so every brain of
    the major still loads. It is recorded in `CHANGELOG.md` and in `CONTRACT_MINOR`, and written into each new sidecar
    and card as `unite_version`.
  - Fixes to the trainer or eval tools that change neither the contract nor the brain interface do not change the
    version.
  - **One fingerprint recipe** (`fingerprint` in `tools/pocontract_lib.py`): sorted-key compact JSON without any
    `_...` key, SHA-256. The contract hashes, the envelope, the eval rules, a posture skill and an app scene all use
    it. A comment is never part of a fingerprint.

### Rig + skinned mesh

- **R47.** **A UNITE model is its physics plus a rig + skinned mesh.** `creatures/<id>/` holds `skin.glb` (glTF 2.0
  binary, metres, Y-up under a `unite_root` node) beside the physics (`creature.xml`, `contract.json`). Training uses
  the physics; every app and the browser player display the skin.
  - The rig has **one bone per MuJoCo body**, named after the body and parented like the body tree, so an app drives
    it by copying MuJoCo body transforms onto the bones of the same name: no retargeting.
  - The bind pose is the home keyframe (`contract.action.default`); weights only reference rig bones and sum to 1.
  - `asset.extras.unite` records the creature, `contract_version` and `morphology_sha256`; a skin whose hash differs
    from the contract is stale.
  - `tools/build_skin.py` writes a rigidly skinned skin from the physics' visual meshes. An artist may replace it with
    a smooth hand-skinned mesh as long as `tools/build_skin.py --check` passes (bones, hierarchy, bind pose within
    1 mm / 0.5°, weights).
  - Unreal display meshes (R29–R34) may still retarget a Mannequin mesh for looks; `skin.glb` is the model's own
    skin, the one that travels with it.

### Eyes (app-level vision)

- **R48.** **Retired (2026-12-10).** Eyes v1, the ray-fan vision standard for an app-level policy (v3.1), is no longer
  part of UNITE: its reference tool, numbers and goldens were removed in the 2026-12-10 cleanup, so there is nothing
  to check an app's eyes against. What stays: the motor brain never sees. Its inputs are proprioception, command and
  morphology (R6); a brain that wants vision in its own inputs is a new major.

### Postures (safe hardware situations) — numbers in [`postures.json`](postures.json), code in [`tools/unite_posture.py`](tools/unite_posture.py)

- **R49.** **A skill is trained in a posture.** `standing` is the default: free base, the R36 fall rule, the whole
  R37 envelope, the 10 R40 corners. The safe postures, for a first trial on the real R1 where nothing can fall over:
  - `gantry`: the pelvis is welded (weld equality to a mocap anchor, PoRobotTrain's stand compliance) at the standing
    pose raised 0.18 m (`hang_clearance_m`, the real stand), feet in the air. No fall rule; the episode ends if the
    pelvis is pulled > 5 cm off the anchor.
  - `supine`: lying on the back (the keyframe turned -90° about the body y axis, dropped onto the floor, settled 1.5 s
    with the joints held). No fall rule; the episode ends if the settled pose's up axis tilts > 60° (rolled or sat up).
  - The interface does not change: 131 observations, 28 actions, the same hashes. The three command floats carry the
    skill's own command, the gait-phase slot its cycle clock (`skills.<id>.command.meaning` says what they mean; a
    runner must feed the same). A new command is taken at a cycle boundary, so the reference never jumps.
  - Randomisation keeps every R37 factor that acts on a held or lying robot (friction, mass, payload, CoM, PD gains,
    motor strength, joint friction, armature, encoder offset, latency, gyro bias, observation noise). Push, slope and
    roughness do not apply: the env draws and zeroes them and the card declares them `[0, 0]`; claiming them fails.
  - Every posture skill declares its command meaning, reference motion, `max_joint_speed_rad_s`, `max_torque_frac`
    and tracking limit; the reference itself stays under 90% of its speed cap and inside the soft joint limits
    (`tools/unite_posture.py --selftest`). Rewards: the ten core terms (base velocity target 0) plus `task_track`,
    `task_joint_speed`, `task_torque_cap`.
  - The CPU env, the GPU env (`tools/unite_warp_env.py`) and the eval run one implementation of the posture maths
    (numpy and torch, checked equal by `tools/unite_posture.py --selftest`).
- **R50.** **A posture brain is certified on its posture and is portable only there.**
  - Eval: the posture's corners, which are the envelope's own corner specs that apply (gantry: nominal, payload_hi,
    motor_weak, latency_max, sensor_noise; supine: those plus friction_lo/hi), ≥ 20 episodes each. Every corner must
    pass: **no termination**, base velocity ≤ 0.25 m/s, peak torque ≤ the skill's `max_torque_frac`, peak joint speed
    ≤ its `max_joint_speed_rad_s`, zero joint-limit hits, tracking RMS ≤ its limit.
  - The card carries a `posture` block (name, `skill_sha256`, command meaning, limits, pass rule). `skill_sha256`
    fingerprints what that one skill is trained and certified under: its own definition, its posture, the shared pass
    rule, task weights and profiles (comments excluded). A card whose `skill_sha256` is not today's is an error.
    Another skill's definition is not in it, so adding or changing a skill leaves every other skill's brains valid.
  - A posture brain's sidecar says `scope: "posture"` and names the `posture`, so every loader that asks for a
    portable brain refuses it. It earns `ready` on its posture (valid card, tier release or robot, every posture
    corner passing, a benchmark) and loads only with `tools/verify_policy.py --verify-sidecar --require-posture
    <posture>`, in a runner that holds the robot in that posture and enforces the skill's limits. Its `robot_ready`
    (R43's evidence plus `ready`) counts only for a robot held in that posture: `--require-robot-ready` passes a
    posture brain only together with `--require-posture <its posture>`.
- **R51.** **Measured values come in through one file per creature, with their source.** `creatures/<id>/measured.json`
  (`measured_version: 1`; `provenance`: date, source tool, source file, robot log) holds what was measured on the
  real robot: per-joint `armature`, `damping`, `frictionloss` (written onto the joint in `creature.xml`),
  `zero_offset_rad` (the encoder zero, into `hardware.json` for the runner, never physics) and `mass.total_kg`.
  - `tools/build_creatures.py` applies it on the next build of that creature and records it in `generated.measured`
    (provenance, sha256, what was applied); its sha256 goes into the physics block, so `physics_sha256` changes and
    every brain of the creature retrains (R17). Absent, or with no joints and no mass, it changes nothing.
  - `tools/build_creatures.py --measured-from <PoRobotTrain sim_calibration.yaml> --robot-log <log> <id>` writes one
    from PoRobotTrain's calibration. Review it before rebuilding. Values are never typed in by hand without a source.

### Brain packages in apps

- **R52.** **A brain reaches an app as one package, in one folder, and only a UNITE app may receive it.**
  - **Who may receive:** only the Unreal apps (a repo whose name ends in `Unreal` and holds a `.uproject`) and
    PoRobotTrain. PoRobotTrain accepts only `unitree_r1_a5` (Unitree R1) models and behaviors; all other models export
    only to Unreal apps. Step 6 "Export to repo" lists and accepts no other repo, whatever `unite.app.json` a sibling repo
    carries; Unity and other Po apps never get a UNITE brain.
  - **Where:** every receiving repo keeps its UNITE brains in `unite/brains/<brain>/`, committed, and its
    `unite.app.json` says `"brains_dir": "unite/brains"`. Its `.gitattributes` has `unite/brains/** -text` so git
    never rewrites a byte the sidecar hashes. Generated runtimes stay where the build needs them (`out_dir`, e.g.
    `Source/<App>/Unite`), and legacy brains stay where they are (R22).
  - **The package:** `policy.onnx`, `policy.json` (sidecar, R10), `policy.training.json` (card, R39) and
    `train_log.csv` (R39), byte for byte as the store holds them (R44), deployed together with its model in
    `unite/models/<id>/` (R26). Step 6 may add `ue_*.json` presets for an Unreal app. The trainer checkpoint
    (`latest.pt`) stays in the store.
  - **How:** pick the brain and the repo in the dropdown on Step 6 (it adopts the creature into the repo's lock if
    missing, fetches with `tools/brains.py fetch`, lists the brain in the repo's index where it has one, and can prove
    it in the app with `tools/accept_app.py`). Never copy a brain out of a training run folder.

### App scenes and app brains

- **R53.** **A skill that needs an object (a ball) trains in an app scene and makes an app brain: trained in UNITE,
  never portable, loaded only by its own app** (details in [`apps/README.md`](apps/README.md)).
  - **Scene:** `apps/<id>.json` names the app, the creatures it fits, the objects (the ball: size, mass, condim 3
    contact pairs inside the envelope, damping tuned with `tools/unite_app.py --tune-bounce`) and the task. A catalog
    skill points at it with `"app_scene": "<id>"`; the trainer, the GPU env and the eval read it from the skill.
    Objects are appended after the creature, so its qpos/qvel addresses and every hash are unchanged.
  - **Inputs:** the contract's observation, then the scene's fixed extra block (17 for the ball: ball, hands and spot
    in the heading frame, plus the dribble cycle state), so the brain is `[n_obs + n_extra] -> [n_action]`. This is
    the one exception to R6's fixed inputs, and only for app brains: the creature's interface, action map and
    portable brains do not change.
  - **Code:** `tools/unite_app.py` is the one implementation (numpy and torch, checked equal by `--selftest`). It
    places the objects on reset, builds the extra inputs, and scores the task (`task_*` terms); losing the object
    ends the episode as terminated, not as a fall. The app's runtime ports the inputs from it and checks parity.
  - **Card and sidecar:** the card carries `app_scene` (id, app, `n_extra`, input names, scene fingerprint) and the
    task's weights; `tools/verify_policy.py` sizes the input from it and writes `scope: "app"` with the scene, and
    `ready` when the card has no errors. The 10 eval corners still run and are recorded (`eval_notes`), but decide
    nothing. An app brain is never `robot_ready`.
  - **Loading:** an app's runtime checks with `tools/verify_policy.py --verify-sidecar --require-app <App>`: it accepts
    that app's ready app brains and portable ones; any other app's brain is refused, and a plain or
    `--require-portable` check refuses every app brain.

---

## 5. What to change in an app repo

### Part 1 — Adopt the contract (no behaviour change)

1. Resolve the creature to `PoPunkouterSoftware/unite/creatures/unitree_r1_a5/contract.json`. If the app needs
   another body, stop and report it (R28).
2. Add `contracts.lock.json` at the repo root. `tools/adopt_creature.py unitree_r1_a5 --lang <py|js|cpp>`, run inside
   the repo, writes the lock entry and the generated runtime in one go; `--check` is the drift test of step 5.
3. Add one loader module that reads the contract. It must be the **only** source of `n_obs`, `n_action`, joint
   order, roles, gains, `action_scale`, `control_dt`, `decimation`, `timestep` and the solver `option`.
4. Remove or neutralise hand-copied duplicates. Where a compile-time constant is required, generate it from the
   contract and add a `--check` mode that exits 1 when stale.
5. Test: contract loads, hashes equal the lock, generated file is current. **No render or physics change is
   acceptable here**: if existing tests move, you changed behaviour.

### Part 2 — The runtime refuses, not degrades

1. Compare sidecar against contract and lock before a policy runs. On mismatch: do not load, log the three hashes,
   surface "policy incompatible" where the app already shows status (HUD, `/diag`, health). Never reshape inputs to
   make an old brain fit.
2. Build the 131 observations in the app's own runtime and prove it against `golden_role_obs.npz` to 1e-5.
3. If this app rebuilds the MJCF in-engine, reapply the contract's `physics.option`, free-joint damping/armature and
   site positions at bind time, then assert the fingerprint (R15).
4. Add a test that corrupts a sidecar hash and asserts the loader refuses.

### Part 3 — Physics and world

1. MuJoCo steps; the engine renders and observes.
2. One MuJoCo version per contract; do not upgrade the pin without a new contract.
3. Record the contact block actually used in `world.json` and pass `tools/check_training.py world` (R18, R37).

### Part 4 — Contain the legacy and stop the leak

1. Add `agents/registry.json`: every existing non-UNITE `.onnx` with `{name, path, tier, n_obs, n_action,
   interface_sha256_16 (or null), status: "legacy", note: "not cross-compatible; do not reuse"}`. Do not delete them;
   do not promote them.
2. Add a test that fails on a new `.onnx` without a sidecar, or with a sidecar matching no contract.

### Part 5 — Report

A table: rule → before → after → evidence. Then:
- **Grandfathered:** policies left alone, with their interface hashes or `null`.
- **Not done:** anything you could not do, and why.
- **Contract gaps:** bodies this repo needs that UNITE does not have.

Training is not on this list: it happens in PoPunkouterSoftware (C4), and a brain arrives through Step 6 (R27, R52).

### If this repo is a Unity app

Stop. Unity apps do not use UNITE (owner rule): they keep their own ML-Agents training and do not load UNITE
contracts or brains. Report that UNITE does not apply and change nothing.

---

## 6. Evidence — what counts as proof

`file:line`, a command and its output, a run URL, or a screenshot the session opened.
Status is PASS / FAIL / N/A / NOT VERIFIED. Flaky is FAIL.

| Claim | Command |
|---|---|
| Contract current | `tools/build_creatures.py --check` → `OK` (exit 0); `STALE` is 1, `DRIFT` (the source moved) is 2 |
| Creature portable, hashes true | `tools/check_creatures.py` → `OK` |
| Observation builder correct | `tools/role_obs.py --verify` → the golden is reproduced |
| Interface unchanged | `interface_sha256_16` is the value in [`creatures/INDEX.md`](creatures/INDEX.md) |
| Policy conforms | sidecar `interface_sha256` equals the contract's |
| Runtime refuses | the corrupt-sidecar test passes |
| App lock and runtime current | `tools/adopt_creature.py --check` inside the app repo |
| Training card valid | `tools/check_training.py card <policy>.training.json` → `CARD OK` (R39) |
| Policy portable | sidecar `scope: "portable"`, `ready: true`; `tools/verify_policy.py … --verify-sidecar --require-portable` → OK (R41) |
| App world inside envelope | `tools/check_training.py world world.json` → `WORLD INSIDE ENVELOPE` (R37) |
| App runs the brain | `tools/accept_app.py --repo <repo> --brain-dir <dir>` → `verdict.json` passes |
| Robot-ready | card tier `robot`; `tools/verify_policy.py … --require-robot-ready` → OK; PoRobotTrain deploy gate passed (R43) |

Applicability: Unity apps are out of scope (they do not use UNITE). Record N/A, not FAIL.

---

## 7. Do not

- Invent a role, or extend/reorder `canonical_order`.
- Hand-edit a `contract.json`, or a deployed model or brain.
- Add a creature, or a local copy of one, to make an app work.
- Bake normalisation into a graph.
- "Fix" compatibility by reordering observations at load time.
- Upgrade a MuJoCo pin to make a test pass.
- Train a UNITE brain outside PoPunkouterSoftware.
- Force apps onto identical worlds to fake compatibility.
- Claim sim-to-real fidelity without `sim_real_diff`.
- Reformat untouched files or add a second workflow.

---

## 8. Done means

`contracts.lock.json` exists and matches. The contract loader is the only source of interface values. The runtime
refuses a mismatched brain, and the refusal test passes. A new `.onnx` without a sidecar fails CI. Legacy policies are
registered and untouched. Existing tests are green, and no render or physics behaviour changed.

---

## 9. Known gaps — state them, do not paper over them

1. **R1 mass follows the manufacturer, and nobody has weighed the robot.** The creature is **29.000 kg**: Unitree's
   published "About 29kg" with battery, applied by `tools/build_creatures.py` as one uniform factor on every body's
   mass and inertia. Close it by weighing the robot and bringing the value in through `measured.json` (R51). The
   history and the head-link difference with mjlab's model are in
   [`creatures/unitree_r1_a5/README.md`](creatures/unitree_r1_a5/README.md).
2. **Contacts.** The PoRobotTrain twin uses `condim 6`, foot friction 1.0, floor 0.9; training uses `condim 3` and
   friction randomised 0.3–1.5. The real floor is unmeasured, and the twin's `world.json` fails
   `tools/check_training.py world` until it moves to `condim 3`.
3. **Never calibrated.** `sim_calibration.yaml` has `last_calibrated_at: null`. Every gain is an estimate, and no
   `measured.json` has been applied.
4. **No randomisation in the twin**, while training randomises encoder bias, CoM and pushes. The twin is the easier
   test.
5. **No brain is robot-ready.** The store holds portable standing brains and ready posture brains (gantry and
   supine) ([`brains.json`](brains.json)); none has R43's evidence yet.
6. **Not every app runs from a deployed copy yet.** PoRobotTrain is migrated (contract, postures and envelope load
   from its copies); its `robot_gate.py` and `unite_play.py` still shell out to UNITE's `verify_policy.py` on the
   laptop, and the Unreal apps have not had the model deployed or their loaders switched (R26).
7. **Apps whose characters are not the R1 have no UNITE creature.** They keep their own training until the owner
   adds a body (R28).

The only sim-to-real evidence that counts: `sim_real_diff` at **< 5° max per-joint at every 20 ms tick**.

---

## 10. Where things live

All under `PoPunkouterSoftware/unite/`:

| Path | What it is |
|---|---|
| `RULES.md` (this file) | the rules and what to change in an app repo |
| [`README.md`](README.md) | overview, folder map, every tool and its command |
| [`CHANGELOG.md`](CHANGELOG.md) | every contract release |
| [`docs/GOVERNANCE.md`](docs/GOVERNANCE.md) | versioning, what each hash covers, the review checklist |
| [`docs/ROADMAP.md`](docs/ROADMAP.md) | open work, and what the next major would change |
| [`docs/TRAINING-ENV.md`](docs/TRAINING-ENV.md) + [`training-envelope.json`](training-envelope.json) | the real-Earth training standard (R35–R43) |
| [`docs/PORTABILITY.md`](docs/PORTABILITY.md), [`docs/VISION.md`](docs/VISION.md) | why the six layers, and the goal |
| [`docs/UNREAL-HUMANOID.md`](docs/UNREAL-HUMANOID.md) | the Unreal render standard (R29–R34) |
| [`docs/AGENTS-SECTION.md`](docs/AGENTS-SECTION.md) | the section to paste into an app repo's `AGENTS.md` |
| [`creatures/INDEX.md`](creatures/INDEX.md), [`creatures/unitree_r1_a5/`](creatures/unitree_r1_a5/README.md) | the creature: prefab, contract, hashes, goldens, skin |
| [`postures.json`](postures.json), [`skills/`](skills/README.md), [`apps/`](apps/README.md) | postures and their skills, the skill catalog and reward plug-ins, app scenes |
| [`brains.json`](brains.json) | snapshot of the brain store's index (R44) |
| `tools/` | the builders, trainer, evaluator, guards and the brain store client |
