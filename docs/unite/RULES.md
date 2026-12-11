# RULES.md — the universal RL training prompt

> **Owner rule:** UNITE comes from PoPunkouterSoftware. Only the Unreal apps and PoRobotTrain (the virtual and real R1)
> use UNITE; Unity apps do not, and neither do other
> Po apps. UNITE brains are **trained with the tools in
> `PoPunkouterSoftware/docs/unite/tools`** (`unite_train.py`, `unite_eval.py`, `verify_policy.py`), never inside the
> app's own repo. This includes `PoRobotTrain`. Apps only load the finished brain.

Paste this whole file at the start of a session **inside one RL training repo**. It does two jobs:
it aligns the session with the universal training concept, and it tells the session exactly what to
change so that every agent trained from now on is cross-compatible with every other Po app.

**Use in:** `PoRobotTrain`, `PoBasketballUnreal`, `PoRaceUnreal`, `PoSlapUnreal`, or any new MuJoCo RL app.
**Do not use in:** Unity apps (`PoFootball`, `PoSoccer`, `PoSumo`) — they do not use UNITE at all, not even as consumers (§5).

Existing checkpoints are **grandfathered**. They may stay incompatible. Everything trained from now on
must conform, and the repo must make non-conformance impossible rather than merely discouraged.

---

## 0. Mission

Train in MuJoCo. Let any creature load into any Po game. Let any policy trained against the shared
interface run in any app. Let the R1's policies reach the physical robot.

**"Use the UNITE framework" means: train a model and its brain once, so that both can be used in every Po app
without retraining.** A brain has done that only when all six hold:

1. the model (creature) comes from UNITE `creatures/`, pinned by hash; an app runs it from its own deployed copy (R1–R5, R26–R28);
2. the brain uses the shared 131-in / 28-out role interface, as a plain MLP with no normalisation in the graph (R6–R9);
3. it ships a sidecar and a training card (R10–R14, R39);
4. it is trained across the real-Earth envelope and passes all 10 eval corners: tier `release`, `portable: true`
   (R35–R42). A `dev` brain is not finished;
5. it is published to the shared brain store (R44);
6. every other app loads it unchanged with `--verify-sidecar --require-portable` (R13, R41).

A brain that only works in the app that trained it has not used the framework. If a step cannot be met, stop and
report it. Do not work around it.

---

## 1. How to behave in this session

1. Read the repo's `AGENTS.md` and `CLAUDE.md` first. Their rules win over this file except on the
   contract itself.
2. Say which rule number each change satisfies, and cite evidence (`file:line`, a command and its
   output). A claim without evidence is not a change.
3. Do not commit, push, deploy, or start a training run unless explicitly asked.
4. If a creature you need has no contract, **stop and report it**. Do not invent one, and do not
   hand-write interface constants to get unstuck.
5. Report what you grandfathered, what you did not do, and why. A partial result written down beats a
   claim.

---

## 2. Definitions

- **Contract** — `PoPunkouterSoftware/docs/unite/creatures/<id>/contract.json`, schema `PoPunkouterSoftware/docs/unite/pocontract.schema.json`.
- **Interface** — `contract.observation` + `contract.action` + `contract.roles`.
- **Role-ordered** — indexed by `contract.roles.canonical_order`, **never** by MuJoCo joint order.
- **Sidecar** — the JSON beside an `.onnx` that pins the hashes.
- **Lock** — `contracts.lock.json` at the repo root: the contract path plus its three hashes.
- **Legacy** — a policy trained before these rules. It stays, it is fenced, it is never promoted.

---

## 3. The concept in one page

**Two kinds of compatibility, never conflated:**

| | Creature compatibility | Brain compatibility |
|---|---|---|
| Means | the body loads and runs in any MuJoCo app | the policy produces correct actions in any app |
| Requires | portable prefab + contract | trained **against the role interface** |
| Status | done — 6 prefabs verified | per-policy; legacy ones are not |

Dropping a **creature** into another app works today. Dropping a **brain** in is a migration.

**Six layers that must match:**

| # | Layer | Must match | May differ |
|---|---|---|---|
| 1 | World | recorded contact block and solver `cone` | the environment, within the trained distribution |
| 2 | Solver | `timestep`, `integrator`, `solver`, `iterations`, `cone`, `jacobian`, `impratio` | — |
| 3 | Body | masses, inertias, joint axes/ranges/damping/armature, actuator gains | — |
| 4 | Timing | physics dt, decimation, policy rate, latency | — |
| 5 | Interface | slot order/size/scale/frame, action rule, clip, normalisation placement | — |
| 6 | Mapping | which actuator drives which joint, PD law, `motor_slot` | — |

> **Contracts must be identical. Worlds must sit inside the trained distribution.**

Identical worlds are **not** a goal; forcing every game onto one floor collapses them into one game.
The transfer mechanism is randomisation during training — friction, terrain, payload, encoder bias,
pushes — not cloning a floor.

**Compatibility ≠ fidelity.** Compatibility makes a brain *loadable*; fidelity makes it *correct*.
The R1 is compatible and not yet fidelity-verified (§9).

---

## 3a. Core rules — UNITE v3.0

The eight rules you follow (owner, 2026-12-01: "simplify"). Everything in §4 (R1–R53) is how the tools check them:
each core rule names the checks that enforce it, and those run automatically (the creature checks, the export guard,
the loader, the eval, the brain store). The Unreal render rules (R29–R34) and the legacy rules (R22–R23) are an
appendix for the apps that need them.

- **C1.** **A model is one rigged skinned mesh.** Give UNITE a mesh with a skeleton and skin weights (Mixamo,
  UE5 Mannequin or a non-humanoid rig); `tools/unite_import.py` works out the MuJoCo bodies, joints, masses, motors
  and roles, and writes `creatures/<id>/` with the mesh as its `skin.glb`. Two exceptions: the physical Unitree R1,
  whose physics are measured and never guessed from a mesh, and a **simple creature made from code** (owner,
  2026-12-05: worms and the like), which `tools/unite_primitive.py` builds from MuJoCo shapes with no mesh at all.
  *Checked by R1–R5, R21, R28, R47.*
- **C2.** **Every brain speaks one interface:** 131 inputs → 28 outputs, role-ordered by the contract, a plain MLP
  ONNX with a sidecar of hashes. *Checked by R6–R13.*
- **C3.** **One physics per major version:** UNITE v3 is MuJoCo 4.1.0 on real Earth (gravity, SI units, fixed control
  rate); MuJoCo steps the model, the app only renders it. *Checked by R15–R19, R46.*
- **C4.** **Train only with the UNITE trainer** (`tools/unite_train.py`, CPU or `--backend warp` GPU) in
  PoPunkouterSoftware, on the real-Earth envelope; every brain gets a training card, a log and a speed record.
  *Checked by R24, R25, R35–R39, R42.*
- **C5.** **A brain is done at release tier** (≥ 10M env steps) **when it passes all 10 test conditions.**
  *Checked by R40, R41.*
- **C6.** **Finished brains go to the shared brain store** with a plain-language run report, and reach an app (an
  Unreal app or PoRobotTrain only) as one package in its `unite/brains/<brain>/`, with the model it was trained on in `unite/models/<id>/`.
  *Checked by R26, R27, R44, R45, R52.*
- **C7.** **Apps load only brains that match:** same contract major, same hashes, portable; never patched to fit; no
  shared code between repos; an app runs only its own deployed copy of the model and brain, never files read from
  PoPunkouterSoftware. *Checked by R13, R14, R16, R20, R26, R27.*
- **C8.** **The real robot only through its deploy gate** (calibrated twin, staged bring-up). *Checked by R21, R43.*

---

## 4. The rules — R1 to R53

### Creature

- **R1.** A creature comes from `PoPunkouterSoftware/docs/unite/creatures/<id>/contract.json`. Never a hand-written copy.
- **R2.** A creature is a portable prefab: no `meshdir`, meshes referenced as `meshes/<name>`,
  `angle="radian"`, no floor/lights/ground textures. The host supplies `<geom name="floor">`.
  Verified behaviour, not style: `<include>` discards `meshdir`, and the host's `<compiler>` wins over
  an included file's.
- **R3.** The mount snippet is exactly `<compiler angle="radian" autolimits="true"/>` +
  `<include file="…/creature.xml"/>` + a `floor` geom.
- **R4.** New creatures go through `PoPunkouterSoftware/docs/unite/tools/build_creatures.py` and must pass
  `check_creatures.py` — identical joint tables standalone and through a foreign `<include>`, and no
  joint axis, range or mass changed by the split. Imported creatures (C1) go through `tools/unite_import.py`, which
  writes `creatures/<id>/import/` (`source.xml`, `import.json`: the input file's hash, its convention and every
  assumption); `build_creatures.py` builds them from there like any other, and built-in creatures keep their
  `morphology_id`.
- **R5.** Never invent a role or reorder `canonical_order`. A new role is a `roles_version` bump and a
  retrain for every policy.

### Brain

- **R6.** Observation is role-ordered: **131 floats**, canonical **28 roles**, `role_mask`,
  `morphology_onehot`; roles absent on the creature are zero-filled and PD-held at nominal.
- **R7.** Action is **28 wide**: `clip(default + a*action_scale, soft_limit_lo, hi)`.
- **R8.** Frames, scales and per-slot meaning are exactly `contract.observation.slots[*].rule`.
- **R9.** No normalisation inside the ONNX graph. Plain MLP, pinned opset. Normalisation lives in the
  runtime and is declared in `contract.observation.normalizer`. An ML-Agents export violates this by
  construction.
- **R10.** Every `.onnx` ships a sidecar: `policy_name`, `n_obs`, `n_action`, `opset`, `input`,
  `output`, `interface_sha256`, `morphology_sha256`, `physics_sha256`, `policy_sha256`, `mujoco`,
  `ort_vs_torch_max_abs_diff`, and training provenance.
- **R11.** **The export entrypoint aborts** when the layout it would produce differs from
  `contract.hashes.interface_sha256`, printing both and the first differing slot. This guard — not a
  comment — is what makes every future agent conform.
- **R12.** Parity before shipping: observations against the contract goldens within
  `contract.references.tolerance`; ONNX vs trainer actions ≤ 1e-5. A screenshot of the creature moving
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
- **R21.** Only `unitree_r1_a5` may carry `hardware` and `motor_slot`. Its policies additionally need
  the PoRobotTrain deploy gate and a matching `policy_sha256`. No other app may promote one.

### Legacy

- **R22.** Existing policies are grandfathered: registered as `legacy` with a note, left in place,
  never migrated and never promoted.
- **R23.** A test fails when a new `.onnx` appears without a sidecar, or with a sidecar whose interface
  hash matches no contract. This closes the leak without rewriting history.
- **R24.** The training entrypoint prints one line naming the contract and interface hash it is about to
  train against, so a log proves conformance.

### Governance

- **R25.** `PoPunkouterSoftware/docs/unite` is a registry and generator, **not a monorepo**. No app code, builds, or
  per-game configuration lives there.
- **R26.** **A finished model and behaviour are physically deployed into the app; the app never reads
  PoPunkouterSoftware at run time** (owner, 2026-12-08; replaces "read UNITE by path"). When a model (creature) and its
  behaviour (brain) are Complete and deployed to an app, the app gets a committed copy of everything it needs to run
  them, and runs from that copy only:
  - the brain package in `unite/brains/<brain>/` (R52);
  - the model in `unite/models/<creature_id>/`: the store snapshot `_models/<id>/<model_sha256>/` the brain was trained
    on (`contract.json`, MJCF, meshes, `measured.json`, `model.json` file list) plus the UNITE data the app's runtime
    uses for it (e.g. `postures.json`);
  - `contracts.lock.json` pins the hashes of that copy, so a fresh clone, CI and the robot run with no
    PoPunkouterSoftware beside them.
  Later changes in PoPunkouterSoftware (a regenerated contract, new physics, new tools) do not reach an app until it is
  deployed again on purpose through Step 6. Repos still share no code: an app never imports UNITE code into its build
  and keeps its own loaders. Training and evaluation stay in PoPunkouterSoftware (C4). An app may still *list* the brain
  store when PoPunkouterSoftware is beside it, but nothing it runs comes from there.
- **R27.** **Only the deploy makes the copy.** Step 6 "Export to repo" (or by hand `brains.py fetch <name> --with-model
  --out <repo>/unite/brains`) writes the brain and model byte for byte from the store, with
  `.gitattributes` `unite/** -text`. Never hand-edit a deployed `contract.json`, model or brain, and never copy files out
  of a training run folder or a working `creatures/<id>/`. To change a contract, change the source in
  PoPunkouterSoftware, regenerate, retrain if needed, and deploy again; the app's copy is replaced as a whole.
- **R28.** If a repo needs a creature `PoPunkouterSoftware/docs/unite` does not have, stop and report it. Do not invent
  one.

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

- **R35.** One world envelope for the fleet, and it is **the real Earth** (`training-envelope.json` v2).
  - Gravity `[0,0,-9.81]`, SI units, and real floors, motors, sensors and latency.
  - Every training card pins the envelope's version and hash.
  - Changing the envelope bumps the version; old cards stop being portable until they are re-checked.
  - Games that need non-Earth physics use app-specific brains. They never bend the envelope.
- **R36.** The env follows the standard:
  - observations and actions only through the contract;
  - episodes 10–30 s, with a timeout treated as truncation;
  - the fixed fall rule (height < 0.55 × home, or `|g_z|` < 0.3);
  - the standard reset noise;
  - commands resampled every 4–10 s.
- **R37.** Randomisation and observation noise **contain** the real-world ranges: friction 0.3–1.5,
  payload −1/+3 kg, CoM ±3 cm, PD gains, motor strength 0.8–1.0, joint friction, armature, encoder bias,
  0–25 ms latency, gyro bias, 0.8 m/s pushes, 3 cm roughness and 8° slopes. Every app's `world.json` sits
  inside the world limits (`check_training.py world`).
- **R38.** Locomotion skills carry the ten core reward terms with fixed signs, including `torque_l2` and
  `joint_limit`. Extra terms are named `task_*`. Every term is logged separately.
- **R39.** Every `.onnx` has a `<policy>.training.json` card and a `train_log.csv` beside it, written by
  the trainer. `verify_policy.py --require-card` makes a missing card fatal; new apps always pass it. A
  card that breaks R35–R38 fails the export guard at any tier.
- **R40.** Before release, evaluate on all 10 envelope corners (≥ 20 episodes each). Every corner must
  pass: ≤ 1 fall/min, ≤ 0.25 m/s velocity error, peak torque ≤ 90% of the limit, and zero joint-limit hits.
- **R41.** `portable` is earned: a valid card, tier `release` or `robot` (≥ 10⁷ steps), every corner
  passing, and a benchmark. A brain from another app loads only with `--verify-sidecar
  --require-portable`, and the Unreal NNE loader enforces the same check.
- **R42.** Release and robot cards record `steps_per_s` from the repo's `benchmark.ps1` kit.
- **R43.** **Physical robot.** An ONNX reaches a robot only if it meets all of these:
  - its card is tier `robot`, for a creature with a `hardware` block (R21);
  - the twin is calibrated (`calibrate_sim.py`: parity RMS ≤ 2°, max ≤ 5°);
  - `sim_real_diff` shows < 5° per joint at every tick over ≥ 500 ticks;
  - the owner app's deploy gate passed;
  - staged bring-up has passed in order, with `gantry` and `low_gain` done.

  `verify_policy.py --require-robot-ready` refuses anything less. Deployment always goes through the
  owner app's deploy path, never by copying the file.

  **The first bring-up stage measures `sim_real_diff`.** Only a real run of the brain gives the log to
  compare, so the deploy gate may start the first stage (`gantry` on the stand; a posture brain's one
  stage, R50) once the load check and the calibration pass. It records that stage as passed only when the
  `sim_real_diff` of that run's own log is inside the limit. Every later stage needs the diff before it
  starts.

### Shared brain store

- **R44.** **Brains are shared through one store.** The robot models stay in git here (`creatures/`). Every
  brain worth keeping goes to the blob store with `tools/brains.py publish`: account `stpobrains` (PoShared
  resource group), container `brains`, folder `<creature>/<policy_sha256>/`. The index is the store's own
  `_index/brains.json`, written only by the tool with an ETag check, so the laptop and the Azure site share one
  list (owner, 2026-12-10); `brains.json` here is its committed snapshot.
  - publish refuses a brain whose sidecar check fails (R14), unless `--legacy` stores it as evidence;
  - a stored brain never changes (its folder is its hash), and the container keeps 30 days of deleted versions;
  - another app gets a brain with `tools/brains.py fetch` (re-hashed, sidecar re-checked) and still loads it
    only with `--require-portable` (R41);
  - the store is private: Azure sign-in only, no keys and no public access. An app's own copy in its repo stays
    the source for its own build; the store is how a brain reaches another app;
  - every brain points at the model it was trained on (2026-12-08): publish stores a snapshot of `creatures/<id>/`
    under `_models/<id>/<model_sha256>/` (one per content hash, with a `model.json` file list) and writes `model`
    in its `brains.json` entry. `fetch --with-model` downloads it beside the brain; `restore-model` puts a deleted
    `creatures/<id>/` back. The same snapshot is what an app receives in `unite/models/<id>/` when the brain is
    deployed (R26, R27).
- **R45.** **Every exported brain gets a plain-language run report.** The export step runs
  `tools/run_report.py <brain>.training.json --before <previous best>.training.json`. It writes one page to the
  PoPunkouterSoftware site (Training reports, `/global/rl?view=runs`) for a non-technical reader: the UNITE verdict,
  what happened in training, before vs after on each of the 10 test conditions, and the six UNITE checks.
### Contract versions

- **R46.** **Contract versions are MAJOR.MINOR; the current contract is UNITE v3.2** (2026-12-03; `CHANGELOG.md`).
  - **History.** v1.0 (2026-12-01): MuJoCo 4.0.0, CPU training. **v2.0** (2026-12-01, owner: "switch now"): MuJoCo
    **4.1.0** and **MuJoCo Warp 4.1.0** for GPU training (an NVIDIA GPU: the owner's laptop; the Google Cloud project
    has no GPU quota, so cloud runs stay CPU MuJoCo 4.1.0). Same 131/28 interface and morphology; every contract's
    `physics_sha256` changed (R17), so v1 brains are refused by v2 loaders and every brain is retrained, and every
    app (the Unreal apps' URLab plugin, PoRobotTrain, the site's browser player) re-pins to 4.1.0. **v2.1**
    (2026-12-01, compatible): the eight core rules (§3a) and models imported from a rigged skinned mesh
    (`tools/unite_import.py`); same interface, hashes and MuJoCo, so every v2 brain still loads. **v3.0** (2026-12-02,
    breaking): per-archetype interfaces (`roles.archetype`: humanoid 131/28, quadruped and worm 67/12, arachnid 115/24,
    free), `morphology_desc` instead of `morphology_onehot`, body-relative envelope v3; still MuJoCo 4.1.0, which every
    repo uses since 2026-12-02 (owner decision). v1/v2 brains are legacy and must be retrained or re-gated on v3/4.1.0.
    **v3.1** (2026-12-03, compatible): eyes v1 for the app-level policy (R48); same interfaces and hashes, so every v3
    brain still loads. **v3.2** (2026-12-03, compatible): safe hardware postures (gantry, supine) and their skills,
    posture certification and `measured.json` intake (R49–R51); same interfaces and hashes, so every v3 brain still
    loads and every standing skill trains exactly as before.
  - The **major** is the integer `contract_version` in every `contract.json`, lock and generated runtime
    (`CONTRACT_MAJOR` in `tools/pocontract_lib.py`; the schema pins it with `"const"`, now 3). Brains, creatures,
    locks and apps are compatible **only within one major**. A loader refuses a brain, contract or lock whose major
    differs from its own (R14), with no conversion and no fallback.
  - A **new major** (v2, v3, v4, …) is allowed to be incompatible with every earlier one: a new observation or action
    layout, new roles, new physics or a new envelope meaning. It gets its own schema `const`, regenerated creatures
    and freshly trained brains; v1 brains stay v1 and are never relabelled. Apps move to it one at a time, each
    re-pinning its lock.
  - A **minor** (v1.1, v1.2, …) is a compatible change: the same 131/28 interface, `interface_sha256` and contract
    hashes, so every v1 brain still loads. It is recorded here and in `CONTRACT_MINOR`, never written into a contract.
  - Fixes to the trainer or eval tools that change neither the contract nor the brain interface do not change the
    version. Example: on 2026-12-01 the slope corner started reading the model's true gravity, still v1.0.

### Rig + skinned mesh

- **R47.** **A UNITE model is its physics plus a rig + skinned mesh** (owner, 2026-12-01; part of v2.0). Every
  `creatures/<id>/` holds `skin.glb` (glTF 2.0 binary, metres, Y-up under a `unite_root` node) beside the physics
  (`creature.xml`, `contract.json`). Training uses the physics; every app and the browser player display the skin.
  - The rig has **one bone per MuJoCo body**, named after the body and parented like the body tree, so an app drives
    it by copying MuJoCo body transforms onto the bones of the same name: no retargeting.
  - The bind pose is the home keyframe (`contract.action.default`); weights only reference rig bones and sum to 1.
  - `asset.extras.unite` records the creature, `contract_version` and `morphology_sha256`; a skin whose hash differs
    from the contract is stale.
  - `tools/build_skin.py` writes a rigidly skinned starting skin from the physics' visual meshes (or its collision
    shapes when a body has none). An artist may replace it with a smooth hand-skinned mesh as long as
    `tools/build_skin.py --check` passes (bones, hierarchy, bind pose within 1 mm / 0.5°, weights).
  - An imported creature's `skin.glb` is the uploaded mesh itself, re-bound to one bone per body (merged bones'
    weights folded onto their body); `build_skin.py` only restamps its hash, it never replaces it with capsules.
  - Unreal display meshes (R29–R34) may still retarget a Mannequin mesh for looks; `skin.glb` is the model's own
    skin, the one that travels with it.
  - **Exception: a creature made from code** (owner, 2026-12-05). `tools/unite_primitive.py` (Step 1, "Make a simple
    creature from code") builds a simple creature such as a worm from MuJoCo shapes only. It has no rig and no
    `skin.glb`; its shapes are its only visuals in the trainer, the browser player and every app. Its
    `import/import.json` says `"primitive": true`, which is what makes `build_skin.py --check` and
    `check_creatures.py` accept the missing skin (and reject a leftover one).

### Eyes (app-level vision)

- **R48.** **Vision is the app layer's, through one standard: eyes v1** (owner, 2026-12-03; part of v3.1; details in
  [`docs/EYES.md`](docs/EYES.md), numbers in [`eyes.json`](eyes.json)).
  - The Tier 1 motor brain never sees: its v3 inputs stay proprioception + command + morphology. A brain that wants
    eyes in its own inputs is a new major (v4), not a v3 brain.
  - A Tier 2 policy (the app's planner) that sees the world uses eyes v1: 27 rays (elevations −30°, −10°, +10° ×
    azimuths −60°…+60° in 15° steps) from the creature's eye point in its heading frame, each reporting distance ÷
    range and a one-hot class (`none, ground, static, agent, object`): 162 floats, the creature's own geoms
    see-through.
  - `tools/unite_eyes.py` is the reference; `eyes_golden/<id>.json` is the answer in a fixed scene. An app's eyes
    (MuJoCo or Unreal line traces) match it: every class exactly, every distance within 1e-3 of range.
  - A different fan or class list is a new eyes version (`eyes_v2`), never an edit to v1; a Tier 2 policy records
    the eyes version it was trained with and refuses another.

### Postures (safe hardware situations) — numbers in [`postures.json`](postures.json), code in [`tools/unite_posture.py`](tools/unite_posture.py)

- **R49.** **A skill is trained in a posture** (owner, 2026-12-03; part of v3.2). `standing` is the default and every
  earlier skill: free base, the R36 fall rule, the whole R37 envelope, the 10 R40 corners, untouched. The safe
  postures, for a first trial on the real R1 where nothing can fall over:
  - `gantry`: the pelvis is welded (weld equality to a mocap anchor, PoRobotTrain's stand compliance) at the standing
    pose raised 0.18 m (`hang_clearance_m`, the real stand), feet in the air. No fall rule; the episode ends if the pelvis is pulled > 5 cm off the anchor.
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
    (`unite_posture.py --selftest`). Rewards: the ten core terms (base velocity target 0) plus `task_track`,
    `task_joint_speed`, `task_torque_cap`.
  - The CPU env (`RealEarthEnv`), the GPU env (`unite_warp_env.py`) and the eval run one implementation of the posture
    maths (numpy and torch, checked equal by `unite_posture.py --selftest`; `physics_parity(skill=...)` on the GPU).
- **R50.** **A posture brain is certified on its posture and is portable only there.**
  - Eval: the posture's corners, which are the envelope's own corner specs that apply (gantry: nominal, payload_hi,
    motor_weak, latency_max, sensor_noise; supine: those plus friction_lo/hi), ≥ 20 episodes each. Every corner must
    pass: **no termination**, base velocity ≤ 0.25 m/s, peak torque ≤ the skill's `max_torque_frac`, peak joint speed
    ≤ its `max_joint_speed_rad_s`, zero joint-limit hits, tracking RMS ≤ its limit.
  - The card carries a `posture` block (name, `posture_version`, `postures_sha256`, `skill_sha256`, command meaning,
    limits, pass rule). `skill_sha256` (`unite_posture.skill_sha256`) fingerprints what that one skill is trained and
    certified under: its own definition, its posture, the shared pass rule, task weights and profiles (comments
    excluded). A card whose `skill_sha256` is not today's is an error. Another skill's definition is not in it, so
    adding or changing a skill leaves every other skill's brains valid (2026-12-06; before, any edit of `postures.json`
    made every posture brain stale). A card written before that names only the whole file: it is valid while
    [`postures.history.json`](postures.history.json) knows that file and its fingerprint of the skill is today's.
    Record every `postures.json` there (`unite_posture.py --record-history`, before and after an edit).
  - `portable` (R41) keeps its meaning, a free-standing real-Earth brain: a posture brain is always `portable: false`,
    so every loader that asks for a portable brain refuses it. Instead it earns `posture_portable` (valid card, tier
    release or robot, every posture corner passing, a benchmark) and loads only with `verify_policy.py
    --verify-sidecar --require-posture <posture>`, in a runner that holds the robot in that posture and enforces the
    skill's limits. For the robot, `--require-posture` with `--require-robot-ready` asks for `posture_robot_ready`
    (R43's evidence plus posture-portable).
- **R51.** **Measured values come in through one file per creature, with their source.** `creatures/<id>/measured.json`
  (`measured_version: 1`; `provenance`: date, source tool, source file, robot log) holds what was measured on the
  real robot: per-joint `armature`, `damping`, `frictionloss` (written onto the joint in `creature.xml`),
  `zero_offset_rad` (the encoder zero, into `hardware.json` for the runner, never physics) and `mass.total_kg`.
  - `build_creatures.py` applies it on the next build of that creature and records it in `generated.measured`
    (provenance, sha256, what was applied); its sha256 goes into the physics block, so `physics_sha256` changes and
    every brain of the creature retrains (R17). Absent, or with no joints and no mass, it changes nothing.
  - `build_creatures.py --measured-from <PoRobotTrain sim_calibration.yaml> --robot-log <log> <id>` writes one from
    PoRobotTrain's calibration (its per-joint entries; `--include-groups` for the group values). Review it before
    rebuilding. Values are never typed in by hand without a source.

### Brain packages in apps

- **R52.** **A brain reaches an app as one package, in one folder, and only a UNITE app may receive it** (owner,
  2026-12-06).
  - **Who may receive:** only the Unreal apps (a repo whose name ends in `Unreal` and holds a `.uproject`) and
    PoRobotTrain. Step 6 "Export to repo" lists and accepts no other repo, whatever `unite.app.json` a sibling repo
    carries; Unity and other Po apps never get a UNITE brain.
  - **Where:** every receiving repo keeps its UNITE brains in `unite/brains/<brain>/`, committed, and its
    `unite.app.json` says `"brains_dir": "unite/brains"`. Its `.gitattributes` has `unite/brains/** -text` so git
    never rewrites a byte the sidecar hashes. Generated runtimes stay where the build needs them (`out_dir`, e.g.
    `Source/<App>/Unite`), and legacy brains stay where they are (R22).
  - **The package:** `policy.onnx`, `policy.json` (sidecar, R10), `policy.training.json` (card, R39) and
    `train_log.csv` (R39), byte for byte as the store holds them (R44), deployed together with its model in
    `unite/models/<id>/` (R26). Step 6 may add `ue_*.json` presets for an
    Unreal app. The trainer checkpoint (`latest.pt`) stays in the store.
  - **How:** pick the brain and the repo in the dropdown on Step 6 (it adopts the creature into the repo's lock if
    missing, fetches with `brains.py fetch`, lists the brain in the repo's index where it has one, and can prove it in
    the app with `accept_app.py`). By hand: `brains.py fetch <name> --out <repo>/unite/brains`. Never copy a brain
    out of a training run folder.

### App scenes and app brains (v3.3)

- **R53.** **A skill that needs an object (a ball) trains in an app scene and makes an app brain: trained in UNITE,
  never portable, loaded only by its own app** (owner, 2026-12-08: the person and the basketball train in UNITE).
  - **Scene:** `apps/<id>.json` names the app, the creatures it fits, the objects (the ball: size, mass, condim 3
    contact pairs inside the envelope, damping tuned at the creature's step with `unite_app.py --tune-bounce`) and the
    task. A catalog skill points at it with `"app_scene": "<id>"`; the trainer, the GPU env and the eval read it from
    the skill. Objects are appended after the creature, so its qpos/qvel addresses and every hash are unchanged.
  - **Inputs:** the contract's observation, then the scene's fixed extra block (`unite_app.OBS_NAMES`, 17 for the
    ball: ball, hands and spot in the heading frame, plus the dribble cycle state), so the brain is
    `[n_obs + n_extra] -> [n_action]`. This is the one exception to R6/R48's fixed inputs, and only for app brains:
    the creature's interface, action map and portable brains do not change.
  - **Code:** `tools/unite_app.py` is the one implementation (numpy and torch, checked equal by `--selftest`). It
    places the objects on reset, builds the extra inputs, and scores the task (`task_*` terms); losing the object
    ends the episode as terminated, not as a fall. The app's runtime ports the inputs from it and checks parity.
  - **Card and sidecar:** the card carries `app_scene` (id, app, `n_extra`, input names, scene sha256) and the
    task's weights; `verify_policy.py` sizes the input from it, writes `portable: false` with the reason and
    `app_ready` (no card errors). The 10 eval corners still run (with the ball, plus bounces/clean/lost per minute) and
    are recorded, but decide nothing about portability.
  - **Loading:** an app's runtime checks with `verify_policy.py --verify-sidecar --require-app <App>`: it accepts that
    app's app-ready brains and, as `--require-portable` does, portable ones; any other app's brain is refused, and a
    plain or `--require-portable` check refuses every app brain. `brains.py publish/fetch` check an app brain as its
    own app does.
---

## 5. What to change in this repo

### Part 1 — Adopt the contract (no behaviour change)

1. List every creature this repo renders or trains.
2. Resolve each to `PoPunkouterSoftware/docs/unite/creatures/<id>/contract.json`. If one does not exist, stop that
   creature and report it.
3. Add `contracts.lock.json` at the repo root: per creature `{id, path, interface_sha256,
   morphology_sha256, physics_sha256}`. `tools/adopt_creature.py <id> --lang <py|js|cs|cpp>`, run inside the
   repo, writes the lock entry and the generated runtime in one go; `--check` is the drift test of step 6.
4. Add one loader module (`.py` / `.cs` / `.h`) that reads the contract. It must be the **only** source
   of `n_obs`, `n_action`, joint order, roles, gains, `action_scale`, `control_dt`, `decimation`,
   `timestep` and the solver `option`.
5. Remove or neutralise hand-copied duplicates. Where a compile-time constant is required, generate it
   from the contract and add a `--check` mode that exits 1 when stale — follow
   `PoRaceUnreal/tools/racesim/contract.py` and `PoSlapUnreal/tools/gen_constants.py`.
6. Test: contract loads, hashes equal the lock, generated file is current. **No render or physics
   change is acceptable here** — if existing tests move, you changed behaviour.

### Part 2 — Enforce the interface for new training only

Do not migrate old checkpoints. Make non-conforming training impossible.

1. Observation builder: 131 floats in `contract.roles.canonical_order`, zero-filled where `roles.mask`
   is 0, plus `role_mask` and `morphology_onehot`; per-slot meaning from
   `contract.observation.slots[*].rule`.
2. Action mapping: 28 wide, `clip(default + a*action_scale, soft_limit_lo, hi)`, masked roles PD-held
   at `default`.
3. Export a plain MLP, pinned opset, no normalisation in the graph.
4. Write a sidecar beside every `.onnx` (fields in R10).
5. **Hard guard:** the export entrypoint aborts when the layout hash it would produce differs from
   `contract.hashes.interface_sha256` (R11).
6. Tests: observation parity against the contract goldens; ONNX vs trainer actions ≤ 1e-5.

### Part 3 — The runtime refuses, not degrades

1. Compare sidecar against contract and lock before a policy runs. On mismatch: do not load, log the
   three hashes, surface "policy incompatible" where the app already shows status (HUD, `/diag`,
   health). Never reshape inputs to make an old brain fit.
2. If this app rebuilds the MJCF in-engine, reapply the contract's `physics.option`, free-joint
   damping/armature and site positions at bind time, then assert the fingerprint (R15).
3. Add a test that corrupts a sidecar hash and asserts the loader refuses.

### Part 4 — Physics and world

1. MuJoCo steps; the engine renders and observes.
2. One MuJoCo version per contract; do not upgrade the pin without emitting a new contract.
3. Record the contact block actually used: `friction` (3-vector), `solref`, `solimp`, `priority`,
   `condim`, and the solver `cone`.
4. Domain randomisation must be on and recorded for anything meant to transfer — friction, terrain,
   payload, encoder bias, pushes.

### Part 5 — Contain the legacy and stop the leak

1. Add `agents/registry.json`: every existing `.onnx` with `{name, path, tier, n_obs, n_action,
   interface_sha256_16 (or null), status: "legacy", note: "not cross-compatible; do not reuse"}`.
   Do not delete them; do not promote them.
2. Add a test that fails on a new `.onnx` without a sidecar, or with a sidecar matching no contract.
3. Make the training entrypoint print one line naming the contract and interface hash it is training
   against.

### Part 6 — Report

A table: rule → before → after → evidence. Then:
- **Grandfathered:** policies left alone, with their interface hashes or `null`.
- **Not done:** anything you could not do, and why.
- **Contract gaps:** creatures this repo needs that `PoPunkouterSoftware/docs/unite` does not have.

### If this repo is a Unity app

Stop. Unity apps do not use UNITE (owner rule): they keep their own ML-Agents training and do not load UNITE
contracts or brains. Report that UNITE does not apply and change nothing.

---

## 6. Evidence — what counts as proof

`file:line`, a command and its output, a run URL, or a screenshot the session opened.
Status is PASS / FAIL / N/A / NOT VERIFIED. Flaky is FAIL.

| Claim | Command |
|---|---|
| Contracts current | `unite.py build --check` → `OK` (exit 0); `DRIFT` (exit 2) is a contract gap: a source moved |
| Creatures portable | `check_creatures.py` → `OK` |
| Contracts valid | `validate.py` → `OK` |
| Interface unchanged | `interface_sha256_16` is `baa53c0e2ab34bc8` for every humanoid (v3; quadruped `111b08c0e30dc933`, worm `63fc6fb1e7f0545b`) |
| Policy conforms | sidecar `interface_sha256` equals the contract's |
| Runtime refuses | the corrupt-sidecar test passes |
| Parity | parity output with max deviation and the tolerance |
| An app can consume 131 | `check_cross_app.py` → `PoRobotTrain`, `PoBasketballUnreal`, `PoRaceUnreal` `131 builder (9/9)` |
| Training card valid | `check_training.py card <policy>.training.json` → `CARD OK` (R39) |
| Policy portable | sidecar `portable: true`; `verify_policy.py … --verify-sidecar --require-portable` → OK (R41) |
| App world inside envelope | `check_training.py world world.json` → `WORLD INSIDE ENVELOPE` (R37) |
| Robot-ready | card tier `robot` → `ROBOT-READY`; `verify_policy.py … --require-robot-ready` → OK; PoRobotTrain deploy gate passed (R43) |

Applicability: MuJoCo-trained work is in scope. Unity apps are out of scope (they do not use UNITE) — record N/A,
not FAIL.

---

## 7. Do not

- Invent a role, or extend/reorder `canonical_order`.
- Hand-edit a `contract.json`.
- Copy `PoPunkouterSoftware/docs/unite` files into a repo.
- Bake normalisation into a graph.
- "Fix" compatibility by reordering observations at load time.
- Upgrade a MuJoCo pin to make a test pass.
- Train against joint order instead of roles.
- Force apps onto identical worlds to fake compatibility.
- Claim sim-to-real fidelity without `sim_real_diff`.
- Reformat untouched files or add a second workflow.

---

## 8. Done means

`contracts.lock.json` exists and matches. The contract loader is the only source of interface values.
The export guard aborts on a non-conforming layout. The refusal test passes. A new `.onnx` without a
sidecar fails CI. Legacy policies are registered and untouched. Existing tests are green, and no
render or physics behaviour changed.

---

## 9. Known gaps — state them, do not paper over them

1. **R1 mass follows the manufacturer (2026-11-28).** The creature is **29.000 kg**: Unitree's published "Weight (With
   Battery) About 29kg" for the 26-DoF R1 / R1 EDU (unitree.com/R1), applied by `build_creatures.py` (`mass_target_kg`,
   one uniform factor 0.961852 on every body's mass and inertia, so the CoM is the source's). Before that, the twin was
   **30.150 kg**; mjlab's training model `r1.xml` is **28.932 kg**.
   The whole 1.218 kg is the twin's two head links (`head_pitch_link` 0.504 + `head_yaw_link` 0.714, from
   Unitree's `R1.urdf`), which mjlab's model omits; every other body mass is identical. The real A5 has
   head motors (bus slots 29/30), so 28.93 kg is the mjlab figure, **not** the robot's. Nobody has weighed
   the robot. Close it by weighing it: if it is not 30.15 kg, correct the creature's source and regenerate
   through `build_creatures.py` (new `morphology_sha256`, re-gate). Never drop the head to match mjlab: it
   would remove the mapped `head_*` roles. The physical robot and this creature must match.
2. **Contacts.** Twin `condim 6` / foot friction 1.0 / floor 0.9 vs training `condim 3` / 0.6
   randomised 0.3–1.6. The real floor is unmeasured.
3. **Never calibrated.** `sim_calibration.yaml` has `last_calibrated_at: null`,
   `parity_rms_deg: null`. Every gain is an estimate.
4. **No randomisation in the twin**, while training randomises encoder bias, CoM and pushes. The twin
   is the easier test.
5. **mjlab training model.** mjlab's `r1.xml` (28.932 kg, no head links) is vendored at
   `PoRobotTrain/external/unitree_rl_mjlab/src/assets/robots/unitree_r1/xmls/r1.xml`. It is a different body
   from this contract (no head), so its policies are a `legacy_interfaces` bridge, not this creature.

6. **Three contracts carry no `kd`.** `matthew`, `grandma` and `g1` have `"kd": null` on every joint, because
   their MJCF actuators are `biasprm="0 -kp"` — the source models have no velocity damping. A runtime must read
   that as `0`, not as "missing". Writing `0.0` into the contracts would change `morphology_sha256` and invalidate
   every policy trained against them, so it is recorded here instead. `unitree_r1_a5` and `streetball_humanoid`
   carry real gains.

7. **PoSlapUnreal has no creature to adopt.** Its five bodies (`grandpa`, `kim`, `matt`, `mom`, `tong`) use their
   own rig — `waist_twist` / `waist_flex` / `waist_side` / `neck_turn`, 30 joints — and share no joint name with
   the six creatures, so not even its `matt` is `matthew`. R28: this is reported, not invented. Giving it a
   portable brain means building contracts for those bodies through `tools/build_creatures.py` (a new creature
   per body, each needing a `role_map.json` and a golden), which is an owner decision.
   `PoRaceUnreal`'s stroller is the same kind of gap: 4 joints, no contract, named in its test.

8. **No portable brain exists yet.** The training standard (R35–R43) is new on 2026-11-28. Every policy in
   the fleet, including `runs/ppo-*`, is at most *conforming*. `tools/role_ppo.py` and `tools/role_env.py`
   are interface references only: they do not randomise friction, mass, gains, latency or terrain, and do
   not write a card, so their exports carry `portable: false`. The trainer that implements R36–R40 is
   `tools/unite_train.py`, on the CPU or on the GPU (`--backend warp`, MuJoCo Warp 4.1.0); the first portable
   brain still needs a release-tier run of it that passes all 10 corners.

9. **The R1 twin's world is outside the envelope.** It uses `condim 6`, and R37 allows only 3 (see gap 2).
   Until that changes, the PoRobotTrain twin can run portable brains, but its `world.json` fails
   `check_training.py world`.

10. **Not every app runs from a deployed copy yet (2026-12-08).** R26 says a deployed model is copied into the app.
   `brains.py deploy-model` writes `unite/models/<id>/`, `unite/data/` and `unite/deployed.json`, and Step 6 runs it
   after every fetch. PoRobotTrain is migrated (contract, postures and envelope load from its copies). Still open: its
   `robot_gate.py` and `unite_play.py` shell out to UNITE's `verify_policy.py` (a laptop-side check, not something the
   robot runs), and the Unreal apps have not had their models deployed or their loaders switched.

The only sim-to-real evidence that counts: `sim_real_diff` at **<5° max per-joint at every 20 ms tick**.

---

## 10. Current state of the family

| Creature | kind | joints | roles | hardware |
|---|---|---|---|---|
| `unitree_r1_a5` | humanoid | 26 | 26/28 | **yes** |
| `streetball_humanoid` | humanoid | 29 | 26/28 | no |
| `matthew` | humanoid | 29 | 24/28 | no |
| `grandma` | humanoid | 29 | 24/28 | no |
| `g1` | humanoid | 29 | 24/28 | no |
| `kim` | humanoid | 29 | 28/28 | no |
| `zombie` | humanoid | 27 | 26/28 | no |
| `go2` | quadruped | 12 | 12/12 | no |
| `worm` | worm | 8 | 8/12 | no |

UNITE v3.0, MuJoCo 4.1.0, gravity `[0,0,-9.81]`. Humanoids: `n_obs` 131, `n_action` 28, `interface_sha256_16`
`baa53c0e2ab34bc8`. `go2`: 67/12, `111b08c0e30dc933`. Worms: 67/12, `63fc6fb1e7f0545b`.
Creature compatibility is done and verified; brain compatibility applies to new training only.

---

## 11. Where things live

All under `PoPunkouterSoftware/docs/unite/` unless marked otherwise:

| Path | What it is |
|---|---|
| `RULES.md` (this file) | the prompt: rules + what to change |
| [`docs/VISION.md`](docs/VISION.md) | the goal, the two compatibilities, scope boundaries |
| [`docs/PORTABILITY.md`](docs/PORTABILITY.md) | the six layers; why gravity + friction is not enough |
| [`docs/GOVERNANCE.md`](docs/GOVERNANCE.md) | versioning, vendoring, adding a creature, drift detection |
| [`docs/ROADMAP.md`](docs/ROADMAP.md) | phases, exit criteria, risks |
| [`docs/AGENTS-SECTION.md`](docs/AGENTS-SECTION.md) | the section to paste into any repo's `AGENTS.md` (and the `CLAUDE.md` pointer) |
| [`docs/UNREAL-HUMANOID.md`](docs/UNREAL-HUMANOID.md) | the Unreal render standard (R29–R34): proxy, retargeter, Mannequin, no Chaos |
| [`pocontract.schema.json`](pocontract.schema.json) | the contract schema |
| [`creatures/INDEX.md`](creatures/INDEX.md) | the creature library and mount snippet |
| [`creatures/unitree_r1_a5/README.md`](creatures/unitree_r1_a5/README.md) | the hardware creature and its fidelity gaps |
| [`tools/verify_policy.py`](tools/verify_policy.py) | the export guard + sidecar writer (R10/R11); `--check` aborts, `--write` writes, `--selftest` tests itself |
| [`tools/emit_contract.py`](tools/emit_contract.py) + [`contracts-lock.schema.json`](contracts-lock.schema.json) | **the code & lockfile generator** (R26): emits canonical `contracts.lock.json` (`lock_version: 2`) and zero-allocation `build_obs` / `map_action` / `verify_sidecar` runtimes for Python, UE5 C++ and Browser JS (`--check` in CI); its Unity C# target is unused, since Unity apps do not use UNITE |
| [`tools/unite_train.py`](tools/unite_train.py) | **the reference R35–R42 PPO trainer**: 3-stage real-Earth curriculum, all 10 R38 core rewards + pluggable `--task-reward`, `.pt` checkpoints + `--resume-from` fine-tuning (`parent_sha256`), ONNX export + card + sidecar guard |
| [`tools/unite_terrain.py`](tools/unite_terrain.py) | **the rocky terrain** (R37 roughness as real ground): one lumpy, rocky heightfield on a mocap body, risen through the floor by the episode's roughness, shared by the CPU env, the GPU env and the `rough` eval corner; `--selftest` proves nominal physics is bit-identical, `--png` draws it |
| [`tools/unite_eval.py`](tools/unite_eval.py) | **the certified 10-corner evaluator** (R40/R41): evaluates exported `.onnx` in ORT CPU across all 10 envelope corners and stamps `<policy>.training.json` (`--stamp-card`); posture skills get their posture's corners and pass rule (R50) |
| [`postures.json`](postures.json) + [`tools/unite_posture.py`](tools/unite_posture.py) | **postures** (R49–R50): gantry and supine, their skills (command meaning, reference motion, speed/torque caps, pass rule), and the posture model, reset poses and maths shared by the CPU env, the GPU env and the eval |
| [`tools/adopt_creature.py`](tools/adopt_creature.py) | **adopt a creature into an app repo** (R26/R27): run inside that repo; merges the creature into its `contracts.lock.json` and generates the runtime (`--lang py js cs cpp`); copies no UNITE file; `--check` is the CI drift guard |
| [`tools/render_brain.py`](tools/render_brain.py) | **film a creature or a brain**: turntable GIF of the body, or 6 s of a brain on nominal Earth (deterministic reset) plus `--ref`, the qpos trajectory a live player must reproduce |
| [`tools/role_obs.py`](tools/role_obs.py) | **the reference 131-float builder** (R6/R8) and the per-creature goldens every other runtime must reproduce |
| [`tools/role_env.py`](tools/role_env.py) | one virtual env for every creature: 28 actions in, 131 observations out, masked roles PD-held |
| [`tools/role_agent.py`](tools/role_agent.py) | **the runtime**: sidecar refusal, any creature in MuJoCo, and the R1's 31-slot `unitree_hg` command vector (`--hardware`) |
| [`tools/check_training.py`](tools/check_training.py) | **the training standard** (R35–R43): validates a training card and an app `world.json` against [`training-envelope.json`](training-envelope.json); `example` prints a card template |
| [`tools/run_report.py`](tools/run_report.py) | **the run report** (R45): a plain-language before/after page per exported brain, published on the site |
| [`tools/brains.py`](tools/brains.py) + [`brains.json`](brains.json) | **the shared brain store** (R44): publish (with optional `--checkpoint`, `--parent`, `--curriculum-stage`; stores the model snapshot), fetch (`--with-checkpoint`, `--with-model`), restore-model, lineage, list, check, pull-cloud; blobs and the index in `stpobrains/brains`, its snapshot in git |
| [`docs/EYES.md`](docs/EYES.md) + [`eyes.json`](eyes.json) + [`tools/unite_eyes.py`](tools/unite_eyes.py) + `eyes_golden/` | eyes v1 (R48): the standard ray-cast vision for the app-level policy, its reference implementation and goldens |
| [`docs/INTERFACE-V2.md`](docs/INTERFACE-V2.md) + [`tools/morphology_descriptors.py`](tools/morphology_descriptors.py) | superseded `interface_v2` draft (background only; v3 uses per-archetype role sockets) |
| [`docs/TRAINING-ENV.md`](docs/TRAINING-ENV.md) | the real-Earth training standard: envelope, env, reward, logs, eval, tiers, robot tier |
| [`prompts/PROMPT-ProfileC.md`](prompts/PROMPT-ProfileC.md) | the *fleet-wide* CODECONSISTANT Profile C: scope gate (C0/C1/C2/N/A) + the fix pass (different job) |
| [`../station/README.md`](../station/README.md) | the 10 cross-repo tools; `vault.html` lists every `.onnx` by socket |
| [`../README.md`](../README.md) | the map of the whole `global/` area |

---

## 12. Commands

From the `_CODEMATT` root:

```powershell
# Each tool pins its own Python deps (PEP 723 header): `uv run` needs no venv and no --with flags.
# One entry point, exit 0 OK / 1 stale or fail / 2 drift or contract gap:
#   uv run PoPunkouterSoftware\docs\unite\tools\unite.py <creatures|build|cross-app|training|validate|verify-policy>

uv run PoPunkouterSoftware\docs\unite\tools\build_creatures.py            # rebuild creatures + contracts + INDEX + _CODEMATT\creatures.html
uv run PoPunkouterSoftware\docs\unite\tools\build_creatures.py --check    # read-only: 1 if stale, 2 if a source moved (DRIFT)
uv run PoPunkouterSoftware\docs\unite\tools\check_creatures.py            # portability + split fidelity + Earth asserts
uv run PoPunkouterSoftware\docs\unite\tools\verify_policy.py --selftest   # test the export guard itself
uv run PoPunkouterSoftware\docs\unite\tools\role_obs.py --selftest        # test the universal 131-float builder
uv run PoPunkouterSoftware\docs\unite\tools\role_obs.py --verify          # every creature reproduces its golden
uv run PoPunkouterSoftware\docs\unite\tools\role_env.py --smoke           # step every creature through one 28/131 interface
uv run PoPunkouterSoftware\docs\unite\tools\role_ppo.py --smoke           # 2 tiny iterations, then export + guard (~5 s)
uv run PoPunkouterSoftware\docs\unite\tools\role_agent.py --selftest      # test the runtime: bus map, sim/bus agreement, refusal
uv run PoPunkouterSoftware\docs\unite\tools\role_agent.py PoPunkouterSoftware\docs\unite\runs\ppo-r1-stand --hardware   # twin + motor bus
uv run PoPunkouterSoftware\docs\unite\tools\role_agent.py PoPunkouterSoftware\docs\unite\runs\ppo-r1-stand --all-creatures
uv run PoPunkouterSoftware\docs\unite\tools\check_cross_app.py            # is a new agent actually usable in every app?
uv run PoPunkouterSoftware\docs\unite\tools\validate.py

# the export guard for one policy (R10 + R11). Put this in the repo's export entrypoint.
uv run PoPunkouterSoftware\docs\unite\tools\verify_policy.py <policy.onnx> --creature <id> --check     # exit 1 = abort
uv run PoPunkouterSoftware\docs\unite\tools\verify_policy.py <policy.onnx> --creature <id> --write     # write sidecar
uv run PoPunkouterSoftware\docs\unite\tools\verify_policy.py <policy.onnx> --creature <id> --verify-sidecar   # runtime check
uv run PoPunkouterSoftware\docs\unite\tools\verify_policy.py <policy.onnx> --creature <id> --check --write --require-card   # new apps
uv run PoPunkouterSoftware\docs\unite\tools\verify_policy.py <policy.onnx> --creature <id> --verify-sidecar --require-portable  # load from another app
uv run PoPunkouterSoftware\docs\unite\tools\verify_policy.py <policy.onnx> --creature unitree_r1_a5 --verify-sidecar --require-robot-ready  # before the robot (R43)
uv run PoPunkouterSoftware\docs\unite\tools\check_training.py card <policy>.training.json    # R39

# the shared brain store (R44): needs `az login` with blob access on stpobrains
uv run PoPunkouterSoftware\docs\unite\tools\brains.py list
uv run PoPunkouterSoftware\docs\unite\tools\brains.py publish <policy.onnx> --app <repo> [--checkpoint latest.pt] [--parent <name|sha>] [--curriculum-stage full_earth]
uv run PoPunkouterSoftware\docs\unite\tools\brains.py fetch <name | sha prefix> --out <dir> [--with-checkpoint]
uv run PoPunkouterSoftware\docs\unite\tools\brains.py lineage <name | sha prefix>
uv run PoPunkouterSoftware\docs\unite\tools\run_report.py <brain>.training.json --before <older>.training.json   # R45
uv run PoPunkouterSoftware\docs\unite\tools\brains.py check --remote                         # index vs contracts and blobs
uv run PoPunkouterSoftware\docs\unite\tools\brains.py --selftest

# codegen, reference trainer, certified 10-corner eval, and v2 descriptors
uv run PoPunkouterSoftware\docs\unite\tools\emit_contract.py --selftest
uv run ..\PoPunkouterSoftware\docs\unite\tools\adopt_creature.py <id> --lang py [js cs cpp]   # run INSIDE the app repo
uv run ..\PoPunkouterSoftware\docs\unite\tools\adopt_creature.py --check                      # CI: lock + runtimes current
uv run PoPunkouterSoftware\docs\unite\tools\render_brain.py --creature <id> [--onnx p.onnx --ref p.ref.json] --gif out.gif
uv run PoPunkouterSoftware\docs\unite\tools\emit_contract.py --creature <id> --emit-lock contracts.lock.json --emit-py out.py --emit-cpp out.h [--check]
uv run PoPunkouterSoftware\docs\unite\tools\unite_train.py --creature <id> --skill stand --out runs/<run> [--resume-from parent/latest.pt] [--smoke]
uv run PoPunkouterSoftware\docs\unite\tools\unite_eval.py <policy.onnx> --creature <id> --episodes 20 [--stamp-card]
uv run PoPunkouterSoftware\docs\unite\tools\morphology_descriptors.py --selftest
uv run PoPunkouterSoftware\docs\unite\tools\unite_terrain.py --selftest [--png terrain.png]   # the rocky terrain (R37)
uv run PoPunkouterSoftware\docs\unite\tools\unite_posture.py --selftest                       # postures (R49-R50)
uv run PoPunkouterSoftware\docs\unite\tools\unite_posture.py --show air_step                  # a posture skill's command, limits, pass
uv run PoPunkouterSoftware\docs\unite\tools\unite_train.py --creature unitree_r1_a5 --skill air_step --out runs/<run> --curriculum full
uv run PoPunkouterSoftware\docs\unite\tools\verify_policy.py <policy.onnx> --creature unitree_r1_a5 --verify-sidecar --require-posture gantry  # R50
uv run PoPunkouterSoftware\docs\unite\tools\build_creatures.py --selftest-measured           # measured.json intake (R51)
uv run PoPunkouterSoftware\docs\unite\tools\check_training.py world world.json              # R37
uv run PoPunkouterSoftware\docs\unite\tools\check_training.py example --creature <id>       # card template
uv run PoPunkouterSoftware\docs\unite\tools\check_training.py --selftest
```

This file is the per-repo prompt. For the whole-fleet audit, use `prompts/PROMPT-ProfileC.md`.
