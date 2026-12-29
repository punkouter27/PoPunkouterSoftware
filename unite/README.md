# UNITE — pinned creature contracts and brains, in every approved app

**Current contract: UNITE v4.0** (`contract_version: 4`, MuJoCo 4.1.0, training envelope v6). Releases are in
[`CHANGELOG.md`](CHANGELOG.md); the rules are in [`RULES.md`](RULES.md).

UNITE is how a trained policy (a **brain**) is described, trained, checked and shared, so that one brain runs
unchanged in MuJoCo, in the Unreal apps, in the browser player and on the physical robot.

**Scope (owner rule):** UNITE comes from this repo and all UNITE training is done here, started from the site
([`../docs/training-rule.md`](../docs/training-rule.md)). Only the Unreal apps and PoRobotTrain use UNITE; Unity apps and the
other Po apps do not. `unitree_r1_a5` remains the only hardware-backed creature. Approved virtual/game creatures may
also use UNITE contracts; as of 2026-12-19 the PoRace roster adds `grandma`, `matt`, `go2`, and `stroller`.

> **Real Earth Physics & Gravity:** The UNITE framework strictly uses real Earth physics and gravity (`9.81 m/s²`,
> `gravity = [0, 0, -9.81]`) running at true 1.0× real-time simulation rates (`timestep` and `control_dt` per contract) —
> never arcade gravity, slow-motion scaling, or altered physics — to achieve maximum physical realism and sim-to-real
> transfer. Virtual-world robot movement must match physical-world dynamics 1:1, with smooth, bounded joint motion
> inside realistic torque, angle, and velocity limits (no glitchy jitter, violent oscillations, or unrealistic joint
> snapping).

---

## 1. What "use the UNITE framework" means

**Train a model and its brain once, so that both can be used in every UNITE app without retraining.**

| # | Requirement | Rules | How it is checked |
|---|---|---|---|
| 1 | **The model comes from UNITE.** The creature is `creatures/unitree_r1_a5/`, pinned by hash in the app's `contracts.lock.json`; the app runs its own deployed copy. | R1–R5, R26–R28 | `tools/adopt_creature.py --check` |
| 2 | **The brain uses its creature's shared archetype interface.** It is role-ordered, has generated I/O dimensions, and is a plain MLP with no normalisation in the graph. | R6–R9 | the export guard: `tools/verify_policy.py --check` |
| 3 | **The brain carries its proof.** A sidecar with the interface, morphology and physics hashes, and a training card. | R10–R14, R39 | `tools/verify_policy.py --write --require-card` |
| 4 | **The brain is trained for every app's world.** It passes the applicable physical-robot or virtual/game envelope: tier `release`, sidecar `scope: "portable"`, `ready: true`. | R35–R42 | `tools/check_training.py card` |
| 5 | **The brain is shared.** Published to the brain store, where apps fetch it by hash. | R44 | `tools/brains.py publish`, `tools/brains.py check --remote` |
| 6 | **Every other app loads it unchanged.** | R13, R41 | `tools/verify_policy.py --verify-sidecar --require-portable` |

Every sidecar says where its brain may run in one field, `scope`, and whether it passed in `ready`. Two kinds of
brain are finished without being portable, each only in its own place:

- a **posture brain**: the R1 on its stand (`gantry`) or on its back (`supine`), the safe first trials on the real
  robot. `scope: "posture"`, and `ready` on that posture (R49–R50, [`postures.json`](postures.json));
- an **app brain**: a skill with an app's object, such as dribbling a ball. `scope: "app"`: trained here in an app
  scene and loaded only by its own app (R53, [`apps/README.md`](apps/README.md)).

---

## 2. How a brain is made

Everything starts and ends on the PoPunkouterSoftware site. A run the site does not list does not count.

| Step | On the site | Tool behind it |
|---|---|---|
| 1 Model | the R1, with its contract and hashes | `tools/build_creatures.py`, `tools/check_creatures.py` |
| 2 Behaviour | pick a skill from the catalog, or describe a new one | [`skills/catalog.json`](skills/catalog.json), `tools/validate_skill_plugin.py` |
| 3 Train | on the laptop GPU or on Google Cloud CPUs | `tools/unite_train.py` (driven by `scripts/global/unite_pipeline.py`) |
| 4 Status | progress, and re-check when the pass rules change | `tools/recheck_brains.py` |
| 5 Review | the 10 test conditions, the run report, the live 3D player | `tools/unite_eval.py`, `tools/run_report.py` |
| 6 Export | publish to the brain store, deploy into an app, prove it there | `tools/brains.py`, `tools/accept_app.py` |

---

## 3. The four layers and the three hashes

Almost every "it broke between engines" bug is a mix-up of four things. UNITE separates them and hashes three.

| Layer | Question it answers | Lives in | Hash |
|---|---|---|---|
| **Morphology** | What is this body? | `contract.morphology` | `morphology_sha256` |
| **Interface** | What does the network see and emit? | `contract.observation`, `action`, `roles` | `interface_sha256` |
| **Physics** | At what rate, with what solver and MuJoCo version? | `contract.physics` | `physics_sha256` |
| **Behaviour** | What has it learned? | the `.onnx` | `policy_sha256` |

A sidecar pins all of them, and a runtime refuses a brain whose hashes are not its own (R14). Each hash covers exactly
what a brain depends on, and nothing else: the robot's wiring (`hardware`) and every comment are outside them. The
details are in [`docs/GOVERNANCE.md`](docs/GOVERNANCE.md).

---

## 4. The role interface

A brain is built on **roles**, never on a creature's joint names. The canonical humanoid list has 28 roles:

```
legs     hip_pitch hip_roll hip_yaw knee ankle_pitch ankle_roll toe          (_l and _r)
torso    waist_roll waist_yaw
arms     shoulder_pitch shoulder_roll shoulder_yaw elbow wrist               (_l and _r)
head     head_pitch head_yaw
```

The contract maps each role to the creature's joint and, in its `hardware` block, each joint to its motor slot. A role the creature lacks
is zero-filled, flagged in `role_mask` and PD-held at nominal: the R1 maps 26 of 28 (no `toe_l`, `toe_r`).

The humanoid observation is 131 floats: `joint_pos_rel` 28, `joint_vel` 28, `prev_action` 28, `base_ang_vel` 3,
`projected_gravity` 3, `velocity_commands` 3, `gait_phase` 2, `role_mask` 28, `morphology_desc` 8. The action is 28
wide: `clip(default + a * action_scale, soft_limit_lo, soft_limit_hi)`.

`tools/role_obs.py` is the reference builder and writes `golden_role_obs.npz` (100 states). Each runtime (the Unreal
C++ twin, the browser player, PoRobotTrain) builds the 131 floats itself and reproduces the golden to 1e-5. Two
implementations agreeing is evidence; one library imported from two places is not.

---

## 5. The creature

[`creatures/unitree_r1_a5/`](creatures/unitree_r1_a5/README.md) holds `creature.xml` + `scene.xml` + `role_map.json`
+ `contract.json` + `hardware.json` + `golden_role_obs.npz` + `meshes/` + `skin.glb`. The generated
[`creatures/INDEX.md`](creatures/INDEX.md) is the list of record, with the current hashes.

Mounting it in any MuJoCo scene:

```xml
<mujoco model="my game">
  <compiler angle="radian" autolimits="true"/>          <!-- required -->
  <include file="unite/models/unitree_r1_a5/creature.xml"/>
  <worldbody>
    <geom name="floor" type="plane" size="0 0 0.05"/>    <!-- required -->
  </worldbody>
</mujoco>
```

Three rules, each proven by `tools/check_creatures.py`:

1. **No `meshdir`.** `<include>` resolves asset paths against the *including* file's directory and discards
   `meshdir`. Every mesh is referenced as `meshes/<basename>`.
2. **One unit system, radian.** An included file's `<compiler>` is ignored: the host's wins.
3. **The floor belongs to the host.** The creature has no floor, lights or ground textures of its own.

One consumer note: **URLab drops the included `<option>`**. Reapply `contract.json` → `physics.option` at bind time
(R15).

The contract carries a `hardware` block (bus, 31-slot map, 50 Hz, deploy gate; a copy of `hardware.json`), so
a sim action vector and a `LowCmd_` command vector are the same index space. MuJoCo owns the physics everywhere;
Unreal renders and observes, and never simulates the creature (R16, R33).

---

## 6. What lives here, and what lives in an app

- **Here:** the creature and its contract, the schema, the rules, the trainer, the evaluator, the guards, the brain
  store client and the site that drives them.
- **In each app:** a committed copy of the model (`unite/models/unitree_r1_a5/`) and of each brain
  (`unite/brains/<brain>/`), a `contracts.lock.json` that pins their hashes, a generated runtime, and the app's own
  loader. The app never reads this repo at run time and never imports UNITE code (R26, R27).

An app takes the creature with `tools/adopt_creature.py unitree_r1_a5 --lang <py|js|cpp>`, run inside that repo, and
receives brains only through Step 6 "Export to repo" (R52).

---

## 7. Folder map

| Path | What it is |
|---|---|
| [`RULES.md`](RULES.md) | the rules (C1–C8, R1–R53) and what to change in an app repo |
| [`CHANGELOG.md`](CHANGELOG.md) | every contract release |
| [`pocontract.schema.json`](pocontract.schema.json), [`contracts-lock.schema.json`](contracts-lock.schema.json) | the contract schema and the app lock schema |
| [`creatures/`](creatures/INDEX.md) | the R1: prefab, contract, hardware block, goldens, skin |
| [`training-envelope.json`](training-envelope.json) | the real-Earth envelope: randomisation, world limits, the 10 eval corners |
| [`postures.json`](postures.json) | the gantry and supine postures and their skills |
| [`skills/`](skills/README.md) | the skill catalog and reward plug-ins |
| [`apps/`](apps/README.md) | app scenes (objects and tasks for app brains) |
| [`brains.json`](brains.json) | committed snapshot of the brain store's index |
| `speed/runs.jsonl` | the training-speed ledger |
| `behaviour_runs/` | local training run folders (not committed) |
| [`docs/`](docs/GOVERNANCE.md) | [governance](docs/GOVERNANCE.md), [roadmap](docs/ROADMAP.md), [training standard](docs/TRAINING-ENV.md), [portability](docs/PORTABILITY.md), [vision](docs/VISION.md), [Unreal render standard](docs/UNREAL-HUMANOID.md), [the AGENTS.md section for apps](docs/AGENTS-SECTION.md) |
| [`prompts/`](prompts/PROMPT-UnrealApp.md) | session prompts: a new Unreal app, the fleet audit's Profile C |
| `tools/` | the tools below |

---

## 8. Tools

| Tool | What it does |
|---|---|
| **Contract and creature** | |
| `tools/pocontract_lib.py` | the canonical roles, the contract builder, the hashing, `CONTRACT_MAJOR` / `CONTRACT_MINOR` |
| `tools/build_creatures.py` | builds `creatures/unitree_r1_a5/` and `creatures/INDEX.md` from PoRobotTrain's twin MJCF; takes in `measured.json` (R51); `--check` is read-only |
| `tools/check_creatures.py` | proves portability (foreign include, split fidelity), the contract invariants and the stored hashes |
| `tools/build_skin.py` | writes or checks `skin.glb` (R47) |
| `tools/unite_asset_opt.py` | inspects and slims a `skin.glb` without breaking its bone binding |
| `tools/role_obs.py` | the reference 131-float builder and the goldens |
| `tools/emit_contract.py` | generates `contracts.lock.json` and the runtimes (Python, UE5 C++, browser JS; the C# target is unused) |
| `tools/adopt_creature.py` | run inside an app repo: adds the creature to its lock and generates its runtime; `--check` is the drift guard |
| **Training and evaluation** | |
| `tools/unite_train.py` | the PPO trainer: real-Earth curriculum, core rewards and `task_*` terms, checkpoints, ONNX export, card and sidecar |
| `tools/unite_warp_env.py` | the GPU env behind `--backend warp` (MuJoCo Warp 4.1.0) |
| `tools/unite_eval.py` | the 10-corner evaluator; stamps the card (`--stamp-card`) |
| `tools/unite_posture.py` | postures: the gantry and supine models, reference motions and pass rules |
| `tools/unite_app.py` | app scenes: objects, extra inputs and task terms for app brains |
| `tools/unite_terrain.py` | the rocky terrain behind the roughness factor and the `rough` corner |
| `tools/validate_skill_plugin.py` | safety checks and a smoke run for a reward plug-in |
| `tools/recheck_brains.py` | grades stored brains again when the pass rules change (`run`), and re-certifies them for a new major that does not change what a brain computes (`migrate`, R46) |
| `tools/speed_ledger.py`, `tools/machine_info.py` | the training-speed ledger and the machine description it records |
| `tools/unite_cloud_table.py` | syncs a run's record to the site's cloud table |
| **Guards, store and apps** | |
| `tools/verify_policy.py` | the export guard and sidecar writer (R10, R11) and the load checks (`--verify-sidecar`, `--require-portable`, `--require-posture`, `--require-app`, `--require-robot-ready`) |
| `tools/check_training.py` | validates a training card and an app's `world.json` against the envelope (R35–R43) |
| `tools/brains.py` | the brain store client: `publish` (`--recertify` for a brain graded again), `fetch`, `deploy-model`, `restore-model`, `lineage`, `list`, `check` |
| `tools/run_report.py` | the plain-language run report (R45) |
| `tools/accept_app.py` | proves an exported brain with the app's own lock and runtime; writes `clip.gif` and `verdict.json` |
| `tools/render_brain.py` | films the creature or a brain, and writes the reference trajectory the live player must reproduce |
| `tools/unite_ue_export.py`, `tools/ue_import_skin.py`, `tools/unite_pcg.py` | Unreal side: export presets, the `skin.glb` importer for the editor, generated arenas |
| **Tests** | |
| `tools/test_task_plugins.py` | the catalog and every reward plug-in load and return finite terms (runs in CI) |

### Commands

From the PoPunkouterSoftware root. `uv run --project unite/tools python <tool>` uses the pinned environment in
`tools/pyproject.toml`.

```powershell
$t = 'unite/tools'
uv run --project $t python $t/check_creatures.py                    # the creature is portable and its hashes are true
uv run --project $t python $t/build_creatures.py --check            # 0 OK, 1 STALE, 2 DRIFT (the source MJCF moved or is absent)
uv run --project $t python $t/role_obs.py --verify                  # the golden is reproduced
uv run --project $t python $t/emit_contract.py --selftest
uv run --project $t python $t/verify_policy.py --selftest           # the export guard itself
uv run --project $t python $t/check_training.py --selftest
uv run --project $t python $t/unite_posture.py --selftest           # postures (R49–R50)
uv run --project $t python $t/unite_posture.py --show air_step      # one posture skill: command, limits, pass rule
uv run --project $t python $t/test_task_plugins.py

# one policy (R10, R11, R39, R41)
uv run --project $t python $t/verify_policy.py <policy.onnx> --creature unitree_r1_a5 --check --write --require-card
uv run --project $t python $t/verify_policy.py <policy.onnx> --creature unitree_r1_a5 --verify-sidecar --require-portable
uv run --project $t python $t/verify_policy.py <policy.onnx> --creature unitree_r1_a5 --verify-sidecar --require-posture gantry
uv run --project $t python $t/check_training.py card <policy>.training.json
uv run --project $t python $t/check_training.py world world.json
uv run --project $t python $t/unite_eval.py <policy.onnx> --creature unitree_r1_a5 --episodes 20 --stamp-card

# the brain store (R44): needs `az login` with blob access on stpobrains
uv run --project $t python $t/brains.py list
uv run --project $t python $t/brains.py publish <policy.onnx> --app <repo> [--parent <name|sha>]
uv run --project $t python $t/brains.py fetch <name | sha prefix> --out <repo>/unite/brains
uv run --project $t python $t/brains.py deploy-model unitree_r1_a5 --repo <repo>
uv run --project $t python $t/brains.py check --remote

# inside an app repo
uv run --project ../PoPunkouterSoftware/unite/tools python ../PoPunkouterSoftware/unite/tools/adopt_creature.py unitree_r1_a5 --lang py
uv run --project ../PoPunkouterSoftware/unite/tools python ../PoPunkouterSoftware/unite/tools/adopt_creature.py --check
```

Training itself is started from the site (Step 3) or with `scripts/global/unite_pipeline.py`, which registers the run
with the site. The jobs are in `scripts/global/unite_pipelines.json`.

---

## 9. Training notes

- **Backends.** `tools/unite_train.py --backend warp` trains on an NVIDIA GPU with MuJoCo Warp 4.1.0 (4096 worlds by
  default); the CPU path is the same PPO, curriculum, export, card and eval. Measured speeds per machine are in
  `speed/runs.jsonl` (the site's Training speed page), not here.
- **Reward plug-ins are CPU only.** `--backend warp` refuses a skill with a `reward` plug-in.
- **The whole envelope, on both backends.** Each episode switches every randomisation factor on with probability
  0.6; an "on" factor sits exactly at its envelope edge (the eval corner value) 35% of the time, otherwise its
  strength is uniform in [0.3, 1].
- **Velocity commands are in the robot's heading frame**, in training and in the eval.
- **One task per skill**, shared by both envs, the eval and the card:

  | Skill | Kind | Commands |
  |---|---|---|
  | `stand` | balance | zero |
  | `hold_centre` | balance | zero, plus staying on the spawn spot (CPU only) |
  | `walk` | locomotion | vx −0.4–0.8, vy ±0.3, wz ±0.5 |
  | `footwork` | footwork | vx and vy ±0.3, wz ±0.6, with 25% "stand still" draws |
  | posture skills | gantry or supine | the skill's own command ([`postures.json`](postures.json)) |
  | `dribble` | app scene | [`apps/README.md`](apps/README.md) |

- **The card declares what the env really did.** An env that does not draw a factor declares it at its nominal
  value, and `tools/check_training.py` fails the card. The card never claims randomisation that did not happen.

---

## 10. Non-goals and hard constraints

- **Do not train in Chaos.** MuJoCo stays the physics engine everywhere.
- **Do not add a body to make an app work.** A new creature is an owner decision (R28).
- **Do not bring ML-Agents (Unity) policies into UNITE.** Unity apps do not use UNITE, and an ML-Agents export bakes
  observation normalisation into the graph (R9).
- **Do not let one contract cover two physics versions** (R17).
- **Do not silently promote a policy.** The hash match is a load-time precondition, not a convention.
