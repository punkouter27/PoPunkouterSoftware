# UNITE — one contract, every creature, every engine, the real robot

**Current contract: UNITE v3.2** (v3.2 adds safe hardware postures for the real R1, `gantry` and `supine`, with
their own skills, posture certification and `posture_portable`, plus `measured.json` intake of values measured on the
robot, R49–R51, [`postures.json`](postures.json); v3.1 adds eyes v1 for the app-level policy, R48; `contract_version: 3`, MuJoCo 4.1.0, MuJoCo Warp 4.1.0 for GPU training). v3.0 adds
multi-archetype role sockets (`humanoid` 131/28, `quadruped` 67/12, `arachnid` 115/24, `worm` 67/12, `free` native DoF),
procedural/primitive MJCF creatures alongside rigged mesh imports, per-archetype locomotion/termination profiles
(`upright_legged` vs `limbless_crawler`), and body-relative real-Earth envelope scaling (`envelope_version: 3`,
`base_payload_mass_frac`). Brains, creatures and apps work together only within one major version: v1/v2 brains do not
load in v3 ([RULES.md R46](RULES.md)).

UNITE is the single source of truth for **how a policy is described** across all Po
RL projects. It does not train anything, run anything, or ship in any build. It defines
the interchange format so that a brain trained once can be loaded by MuJoCo, URLab in
Unreal, the browser twin, and a physical robot without anyone re-deriving what
the 23rd float of an observation vector means.

Scope (owner rule): **UNITE comes from this repo, and all UNITE training is done here.
Only the Unreal apps and PoRobotTrain (the virtual and real Unitree R1) use UNITE. Unity apps
do not**, and neither do the other Po apps. A repo with a `.uproject` uses UNITE for its RL
training, including future ones. Every other repo except PoRobotTrain keeps its own training. UNITE training runs from the tools in this repo (`docs/unite/tools`), never
inside the app's own repo (including `PoRobotTrain`). Apps only load the finished brain.

---

## What "use the UNITE framework" means

**Train a model and its brain once, so that both can be used in every Po app without retraining.**

The model is the creature: the body, its joints, its mass, its physics. The brain is the trained policy
(`.onnx`). "Use the UNITE framework" is an instruction to produce a brain that any app can load as it is, with no
retraining, no re-export and no hand-patching. A brain that only works in the app that trained it has not used
the framework, even if it was trained on a UNITE creature.

In practice, a brain has used the UNITE framework only when every one of these is true:

| # | Requirement | Rules | How it is checked |
|---|---|---|---|
| 1 | **The model comes from UNITE.** The creature is `creatures/<id>/`, pinned by hash in the app's `contracts.lock.json`. No repo-local copy of the body. | R1–R5, R26–R28 | `contract.py --check` (or the app's equivalent) |
| 2 | **The brain uses the shared interface.** 131 role-ordered observations in, 28 actions out, a plain MLP with no normalisation in the graph. | R6–R9 | the export guard: `verify_policy.py --check` |
| 3 | **The brain carries its proof.** A sidecar with the interface, morphology and physics hashes, and a training card. | R10–R14, R39 | `verify_policy.py --write --require-card` |
| 4 | **The brain is trained for every app's world, not one.** Trained across the real-Earth envelope and passing all 10 eval corners, so it is tier `release` and `portable: true`. A `dev` brain is not finished. | R35–R42 | `check_training.py card` prints `CARD OK, PORTABLE` |
| 5 | **The brain is shared.** Published to the brain store, where other apps fetch it by hash. | R44 | `brains.py publish`, then `brains.py check --remote` |
| 6 | **Every other app loads it unchanged.** | R13, R41 | `verify_policy.py --verify-sidecar --require-portable` and `check_cross_app.py` |

If a step cannot be met, for example the app needs a creature UNITE does not have, stop and report it (R28).
Do not work around it with a local model or an app-specific brain trained outside UNITE. A skill that needs an
object, such as dribbling a ball, is an app brain trained here in an app scene (R53, `apps/`): never portable,
loaded only by its own app.

UNITE itself trains nothing and ships in no build. It is the shared models, the rules and the checking tools
that make "trained once, used everywhere" true, plus the store where the finished brains live.

---

## 1. Why this folder exists

Today the same idea is implemented four times, in four dialects, in four repos:

| Repo | Contract artifact | Generator | What it pins |
|---|---|---|---|
| `PoBasketballUnreal` | `shared/obs_spec.json`, `shared/humanoid_spec.json`, `shared/golden/obs_golden.npz`, `shared/policies/*.json` | `sim/streetball/obs.py::write_spec_and_golden` | obs slots, joint order, bone map, golden vectors, `obs_spec_sha256` + `physics_sha` in every policy sidecar |
| `PoRaceUnreal` | `training/models/<creature>_fingerprint.json`, `Source/PoRaceUnreal/RaceContract.gen.h` | `training/contract.py` (`--check` in CI) | full mjModel numbers, solver options, joint/actuator names, default pose |
| `PoSlapUnreal` | `tools/constants.py`, `data/rules.json` → `Source/PoSlapUnreal/SlapShared.gen.h`, `Web/shared.gen.js` | `tools/gen_constants.py` (`--check`) | brain I/O sizes, timing, filters |
| `PoRobotTrain` | `RobotControl/configs/r1_joint_map.yaml`, `RobotControl/models/*/deploy.yaml` + `deploy.json` | `RobotControl/configs/joint_map.py` | joint order, motor slots, gains, limits, action scale, validation gate + `policy_sha256` |

Each one is good. Together they are four incompatible answers to one question. A policy
trained for the Go2 cannot run on Matt, a basketball brain cannot run on the R1, and
the Unity apps (`PoFootball`, `PoSoccer`, `PoSumo`) stay outside UNITE entirely: they keep
their own ML-Agents training.

UNITE replaces that with **one schema, one generator, many outputs**, while keeping
every repo's own files authoritative for its own creature.

---

## 2. The four layers

Almost every "it broke between engines" bug is a conflation of four things. UNITE
separates them and hashes each one.

| Layer | Question it answers | Lives in | Changes when |
|---|---|---|---|
| **Morphology** | What is this body? | `morphology` in the contract | the MJCF changes |
| **Interface** | What does the network see and emit? | `observation`, `action`, `roles` | the observation or action layout changes |
| **Timing** | At what rate, with what solver? | `physics` | the sim step or decimation changes |
| **Behaviour** | What has it learned? | the `.onnx` + its sidecar | retraining |

A policy sidecar pins three hashes — `morphology_sha256`, `interface_sha256`,
`physics_sha256` — so a runtime can refuse to load a brain that was trained against a
body or an interface it does not have. `PoRobotTrain` already does exactly this with
`validation.policy_sha256` and `metadata.joint_map_sha256`; UNITE makes it universal.

---

## 3. The role socket — how many creatures share one brain

You do not make creatures identical. You make them **interchangeable behind a socket**.

Every creature declares a `role` for each of its joints, drawn from one canonical list
(`contract-adapter-example.json`):

```
legs     hip_pitch_l hip_roll_l hip_yaw_l knee_l ankle_pitch_l ankle_roll_l toe_l   (and _r)
torso    waist_roll waist_yaw
arms     shoulder_pitch_l shoulder_roll_l shoulder_yaw_l elbow_l wrist_l           (and _r)
head     head_pitch head_yaw
```

The policy is built on **roles**, never on a creature's joint names. The adapter maps
role → that creature's joint (and, on hardware, role → `motor_slot`). Roles the creature
does not have are zero-filled and flagged in a `role_mask`, and a `morphology_onehot`
tells the policy which body it is driving.

That yields one interface per archetype (since v3: `humanoid` 131 observations / 28 actions, `quadruped` 67 / 12,
`arachnid` 115 / 24, `worm` 67 / 12), the same for every creature of that archetype. The creatures in the library today:

| Creature | Archetype | Mapped roles | Masked |
|---|---|---|---|
| `unitree_r1_a5` (26 motors, **hardware**) | humanoid | 26 of 28 | `toe_l`, `toe_r` |
| `worm3` (3 segments, 4 motors, made from code) | worm | 4 of 12 | segments 3 to 6 |

Both live in [`creatures/`](./creatures/INDEX.md) as drop-in prefabs. The earlier prefabs (`streetball_humanoid`,
`matthew`, `grandma`, `g1`, `go2`, `kim`, `zombie`) are no longer in the library; a humanoid with 29 DoF maps 24 to 28
roles the same way, and a model is added again on Step 1 of the site.

The legs are the important part: R1, Matt, the basketball humanoid and the Olympic
athletes all share `hip pitch/roll/yaw, knee, ankle pitch/roll` in that axis order.
One locomotion brain is therefore trainable on one morphology and portable to the other
three **today**, before any new work.

Worked example, with every joint named: [`contract-adapter-example.json`](./contract-adapter-example.json).

---

## 4. What "all training in Unreal" actually means

Not Chaos physics. Every repo in this family already states the same rule, and it is
correct: *MuJoCo owns the physics; Unreal never simulates the creature.*
`PoRobotTrain/AGENTS.md`, `PoSlapUnreal/AGENTS.md` and `PoBasketballUnreal` all say it, and
`PoSlapUnreal` documented that upgrading MuJoCo 3.10 → 4.0 changed match outcomes, which
is precisely why the physics engine must stay pinned and shared. Since 2026-12-02 (owner
decision) every repo pins MuJoCo 4.1.0; brains trained on older versions are legacy and must
be re-gated on 4.1.0 before they count.

So the target is:

```
                    +----------------------------------+
                    |  trainers (one package, many envs)|
                    |  PPO / AMP / SAC, contract-driven |
                    +----------------+-----------------+
                                     |
        +----------------------------+----------------------------+
        |                            |                            |
   mujoco:// (fast, 512 envs)   urlab:// (UE host)          (no Unity backend:
   MuJoCo / MJX / Warp          MuJoCo inside URLab          Unity apps do not
   the training workhorse       rendering, scenarios,        use UNITE)
                                evaluation, demo, capture
                                     |
                            +--------+--------+
                            |   UE NNE 50 Hz  |  <- same ONNX as everyone else
                            +--------+--------+
                                     |
                              physical robot
                        (same contract, motor_slot map)
```

Unreal becomes the **host, renderer, scenario system and gate** — which is what
`PoRobotTrain`'s `R1Twin` and `PoBasketballUnreal`'s `PoBasketballUnreal` already are — while the
vectorised MuJoCo trainer keeps producing the sample throughput. Moving PPO *into* UE
would cost an order of magnitude in throughput and buy nothing.

---

## 5. The creature library

[`creatures/`](./creatures/INDEX.md) holds the actual prefabs, not sketches (the generated
[`creatures/INDEX.md`](./creatures/INDEX.md) is the list of record). Each is `creature.xml` + `scene.xml` +
`role_map.json` + `contract.json` (+ `meshes/`, `skin.glb` for a model with a skinned mesh, and `hardware.json` for
the R1). Two today:

| id | kind | joints | roles | hardware | source |
|---|---|---|---|---|---|
| `unitree_r1_a5` | humanoid | 26 | 26/28 | **yes** | PoRobotTrain twin |
| `worm3` | worm | 4 | 4/12 | no | made from code: `tools/unite_primitive.py worm --segments 3` (no skinned mesh) |

A model is added on Step 1 of the site: upload a rigged mesh (`tools/unite_import.py`) or make a simple creature
from code (`tools/unite_primitive.py`; a worm of 2 to 7 segments so far).

Mounting one in any scene:

```xml
<mujoco model="my game">
  <compiler angle="radian" autolimits="true"/>          <!-- required -->
  <include file="../../PoPunkouterSoftware/docs/unite/creatures/worm3/creature.xml"/>
  <worldbody>
    <geom name="floor" type="plane" size="0 0 0.05"/>    <!-- required -->
  </worldbody>
</mujoco>
```

Three rules, each verified empirically on MuJoCo 4.0.0 by `tools/check_creatures.py`:

1. **No `meshdir`.** `<include>` resolves asset paths against the *including* file's directory and
   discards `meshdir`, so a creature using `meshdir="assets"` fails the moment another project
   includes it. Every mesh here is referenced as `meshes/<basename>`.
2. **One unit system, radian.** An included file's `<compiler>` is ignored — the host's wins. A
   `angle="degree"` creature inside a radian host silently multiplies every joint range by
   `pi/180`. `streetball_humanoid` is converted at build time for exactly this reason.
3. **The floor belongs to the host.** Creatures strip their own floor, lights and ground textures;
   sensors that referenced `floor` move to `scene.xml`. A creature that owns a floor cannot be
   placed in a court, a track or a hill without a name collision.

`check_creatures.py` proves all three per creature: it compiles the prefab standalone, compiles it
again from a temp directory through the mount snippet above, asserts the two joint tables are
identical, and asserts the split preserved every joint axis, range and body mass from the original
source model.

One consumer note: **URLab drops the included `<option>`** — reapply `contract.json` → `physics.option`
at bind time, exactly as `PoRaceUnreal/tools/racesim/contract.py` already documents.

The R1 is the special case: its contract carries a `hardware` block (bus, 31-slot map, 50 Hz,
deploy gate) and `motor_slot` on every joint, so a sim action vector and a `LowCmd_` command vector
are the same index space. See [`creatures/unitree_r1_a5/README.md`](./creatures/unitree_r1_a5/README.md).

### The first agent in the library

Real v3 brains exist: 17 release brains (16 on `unitree_r1_a5`, 1 on `worm3`) sit in the shared brain store,
trained with `tools/unite_train.py` through the site's Steps 3–6 ([`../training-rule.md`](../training-rule.md)); list
them with `tools/brains.py list`. The v1/v2 examples (`runs/ppo-r1-edu-stand` and the rest) were removed on
2026-12-02 (R46: majors do not load across). The recipe below is the minimal interface-only seed on the current contract: a **balance** policy (command `0,0,0`, ~200k steps) on the 131/28 role interface,
with a sidecar written by the export guard and all 26 motors mapped onto their real `unitree_hg` slots. The contract
chain is the point of the example, not locomotion quality.

```powershell
$py = 'PoRobotTrain\.venv\Scripts\python.exe'

& $py PoPunkouterSoftware\docs\unite\tools\role_ppo.py --creature unitree_r1_a5 --command-range 0,0,0 --log-std -1.0 `
      --iters 900 --steps 64 --envs 16 --lr 1e-4 --entropy 0.002 --out PoPunkouterSoftware\docs\unite\runs\ppo-r1-stand
& $py PoPunkouterSoftware\docs\unite\tools\role_agent.py PoPunkouterSoftware\docs\unite\runs\ppo-r1-stand --hardware
& $py PoPunkouterSoftware\docs\unite\tools\role_agent.py PoPunkouterSoftware\docs\unite\runs\ppo-r1-stand --all-creatures
```

**What it is not.** This is 920k PPO steps on CPU, and it does not learn to stand: it holds the nominal stance for
under two seconds and then tips over. It is a conforming seed that proves the whole chain — interface, sidecar,
refusal, creature portability, motor-slot mapping — not a locomotion result. Two facts to carry forward: the
upright shaping term in `role_ppo.py` used to be `clip(tilt + 0.7, -1, 0)`, which is identically zero because
`tilt >= 0`, so standing had no gradient at all; with it fixed the same budget scores 1.9 instead of 1.2 and still
falls. A policy that stands needs the GPU trainer and a 10⁷-step budget, not more CPU. The measured behaviour is
in the `--hardware` report next to the 31-slot command, so nobody mistakes "loads everywhere" for "stands up".

**It already runs inside three apps.** `PoRobotTrain`, `PoBasketballUnreal` and `PoRaceUnreal` are the first
consumers, each with its own implementation of the builder and its own golden-parity test:
`RobotControl/execution/role_interface.py` (drives `PolicyRunner`, refused on hash mismatch),
`sim/streetball/role_obs.py` + `role_agent.py` (plays a portable brain on the court), and
`training/racelib/role_obs.py` (covers every body this repo races, and names the one it cannot:
the stroller has no creature). `check_cross_app.py` reports all three as `131 builder (9/9)`;
`PoSlapUnreal` still speaks its own 142-float slap layout.

### Import a model from a rigged mesh

Give `tools/unite_import.py` a **rigged** skinned mesh (skeleton + skin weights) and it builds the whole creature:
bodies, collision, masses, joints, servos, roles, contract and `skin.glb`. `unite_train.py` trains it unchanged.

```powershell
cd docs\unite\tools
uv run --no-project --python 3.12 --with mujoco==4.1.0 --with numpy==2.5.5 --with pyyaml==6.0.4 `
    python unite_import.py C:\path\Kim_mixamo.fbx --id kim          # Mixamo, UE5 Mannequin or anything rigged
#   ... model.glb --id hero --height-m 1.75 --mass-kg 70 --convention auto|mixamo|ue5|generic
#   ... model.glb --id hero --force --json                        # re-import; one JSON result line (site upload UI)
#   ... --selftest                                                # synthetic Mixamo, UE5 and quadruped rigs end to end
```

- **Input**: `.glb` (glTF 2.0) natively; `.fbx` is converted with headless Blender (`--blender`, `BLENDER`, or Blender
  5.3's default path), with object rotation/scale baked first. A mesh without a skeleton is refused (exit 2): rig it
  first (Mixamo, AccuRig, Blender). A skeleton exported in another frame than its mesh (seen on CC/AccuRig FBX) is
  rotated onto the mesh and the fix is recorded.
- **Conventions**: `mixamo` (`mixamorig:*` or the bare Mixamo names) and `ue5` (UE5/UE4 Mannequin: `pelvis`,
  `spine_01`, `thigh_l`, `calf_l`, `ball_l`, `upperarm_l`, `lowerarm_l`, `hand_l`, `neck_01`, `head`) map by name;
  `generic` (any other naming: CC/AccuRig, Unity humanoid, unnamed bones) infers anatomy from geometry: chains whose
  skin reaches the floor are legs (feet point forward, which fixes the facing), the two biggest off-spine chains are
  arms, the top of the spine is the head. Four legs make a `quadruped` (go2 positional leg roles, neck = head roles);
  any other leg count makes `free`, with joints but no roles (R5: nothing is invented; edit the draft role map).
- **Bodies**: one per kept bone; fingers, toes beyond the first, twist/share/IK/end/face bones and nearly unweighted
  bones merge into their parent, and a limb part found on one side only is merged on both. Collision is a PCA capsule
  per merged source bone (a box for feet) fitted to the vertices whose dominant weight is that body; mass is geom
  volume scaled to `--mass-kg` (humanoid default: 22 x height^2). Joints are hinges from a range-of-motion table
  (hip 3, knee 1, ankle 2, toe 1, waist 3, shoulder 3, elbow 1, wrist 1, head 2), limb axes from the bind-pose bone
  direction; servos (kp, kd, force limit) are sized from the load each joint carries. Self-contacts present at the
  bind pose are excluded. Home keyframe = the bind pose. Frame: Z-up, metres, facing +X, left +Y, soles on z = 0.
- **Outputs**: `creatures/<id>/import/source.xml` + `import.json` (the source and every assumption), then
  `build_creatures.py` builds `creature.xml`, `scene.xml`, `role_map.json`, `contract.json` from that source like
  any other creature (it registers every `creatures/*/import/import.json`; built-in creatures keep their
  `morphology_id`). `skin.glb` is the input mesh itself, re-bound to one bone per body (R47): bind pose = home, the
  merged bones' weights folded onto the body they merged into, 4 weights per vertex; `--keep-textures` embeds the
  base-colour textures.
- **Edit roles**: change `creatures/<id>/role_map.json` (for an imported creature it is an input), rerun
  `build_creatures.py <id>`, then `build_skin.py <id>` (which only restamps an imported skin, never replaces it).
- **Morphology one-hot**: an import takes the first free of the 8 slots (`kim` 6, `zombie` 7). With all 8 taken a
  new import shares the slot of an earlier imported creature of the same kind and says so (`--morphology-id N` to
  choose); a unique slot for a ninth body needs a wider one-hot, i.e. a new major.
- **`--json`**: progress lines `STEP: convert|read|physics|emit|skin|checks`, then one JSON line
  `{"ok", "id", "convention", "bodies", "joints", "roles_mapped", "roles_total", "mass_kg", "out_dir", "warnings",
  "error"}`. Exit 0 OK, 1 import or check failed, 2 bad input (not rigged, unreadable, an `--id` of a built-in
  creature such as `unitree_r1_a5`, or an existing import without `--force`).
- **What it is**: generated physics, not measured: compatible (the 131/28 socket), not a fidelity claim (R20).
  With zero action an imported humanoid holds its bind pose for one to three seconds and then tips over, like the
  hand-built ones; a brain has to learn to stand.

---

## 6. What lives here vs. in a repo

The Po Game Standard forbids one repo generating into or syncing files with another.
UNITE respects that:

- **Here (global):** the schema, the canonical role list, the generator, the emitted
  reference contracts, the roadmap and the adoption rules.
- **In each repo:** a pinned, vendored copy of the generator and the emitted
  `contract.json` for its own creatures, plus a test that `--check` is clean. Nothing
  is copied *into* a repo by another repo.

A repo upgrades on purpose, by bumping a vendored version, exactly like it pins
URLab or a MuJoCo version today.

**Taking a creature into a repo** ("copying" it) means adopting it: run
`tools/adopt_creature.py <id> --lang <py|js|cs|cpp>` inside that repo. It adds the creature to the repo's
`contracts.lock.json` and writes the generated runtime. When a brain for it is Complete and deployed (Step 6), the
model snapshot it was trained on is copied into the repo's `unite/models/<id>/` beside `unite/brains/<brain>/`, and the
app runs from those copies only, so later changes here never reach it until it is deployed again (R26, R27). The PoPunkouterSoftware site shows the command per creature on `/global/unite/gallery`.

---

## 7. Index

| File | What it is |
|---|---|
| [`RULES.md`](RULES.md) | **the universal RL training prompt — paste this at the start of a session inside one RL repo** |
| [`pocontract.schema.json`](./pocontract.schema.json) | JSON Schema for `contract.json` v1 |
| [`contract-adapter-example.json`](./contract-adapter-example.json) | one canonical role order, five creatures mapped onto it |
| [`creatures/INDEX.md`](./creatures/INDEX.md) | the drop-in creatures (generated list): mount snippet, roles, sources |
| **docs/** | why and how, no code |
| [`docs/VISION.md`](./docs/VISION.md) | the goal, the two kinds of compatibility, and what this folder is not |
| [`docs/EYES.md`](./docs/EYES.md) | eyes v1 (R48): the standard ray-cast vision for the app-level policy; numbers in [`eyes.json`](./eyes.json), reference [`tools/unite_eyes.py`](./tools/unite_eyes.py), answers in `eyes_golden/` |
| [`docs/PORTABILITY.md`](./docs/PORTABILITY.md) | why matching gravity/friction is not enough: the six layers, and what may differ |
| [`docs/GOVERNANCE.md`](./docs/GOVERNANCE.md) | versioning, vendoring, review checklist, how to add a creature |
| [`docs/ROADMAP.md`](./docs/ROADMAP.md) | the phases, in order, with exit criteria and real file targets |
| [`docs/AGENTS-SECTION.md`](./docs/AGENTS-SECTION.md) | the cross-app section to paste into a repo's `AGENTS.md` |
| [`docs/UNREAL-HUMANOID.md`](./docs/UNREAL-HUMANOID.md) | **the Unreal render standard** (R29–R34): sim proxy → IK Retargeter → Mannequin, role→chain map, no Chaos, verification |
| [`docs/TRAINING-ENV.md`](./docs/TRAINING-ENV.md) + [`training-envelope.json`](./training-envelope.json) | **the real-Earth training standard** (R35–R43): Earth envelope, env, reward, logs, eval, tiers, robot tier; checked by `tools/check_training.py` |
| [`tools/brains.py`](./tools/brains.py) + [`brains.json`](./brains.json) | **the shared brain store** (R44): every app's brains in blob storage (`stpobrains/brains`, PoShared), found by hash; the index is `stpobrains/brains/_index/brains.json`, with its snapshot here in git |
| **prompts/** | one prompt per job, never mixed |
| [`prompts/PROMPT-ProfileC.md`](./prompts/PROMPT-ProfileC.md) | the **fleet-wide** Profile C replacement: scope gate (C0/C1/C2/N/A) + the fix pass for CODECONSISTANT |
| [`prompts/CODECONSISTANT-v5.md`](./prompts/CODECONSISTANT-v5.md) | the **whole** audit prompt, v4 with Profile C already swapped in — paste this one |
| [`prompts/PROMPT-UnrealApp.md`](./prompts/PROMPT-UnrealApp.md) | **the first prompt for a new Unreal RL app** (`UR_START`): one round of requirements → PRD → one approval → a working first attempt (UE + URLab + NNE, real-Earth training pipeline, smoke brain, tests, CI) → roadmap |
| *(the per-repo prompt is [`RULES.md`](RULES.md) above — rules in §4, work plan in §5)* | |
| **tools/** | generators and verifiers |
| [`tools/pocontract_lib.py`](./tools/pocontract_lib.py) | canonical roles, auto-mapper, contract builder (shared) |
| [`tools/unite.py`](./tools/unite.py) | **one CLI** over the checks: `creatures`, `build`, `cross-app`, `training`, `validate`, `verify-policy`; exit 0 OK, 1 STALE/FAIL, 2 drift or contract gap only |
| [`tools/unite_primitive.py`](./tools/unite_primitive.py) | **make a simple creature from code** (MuJoCo shapes only, no skinned mesh): a worm of 2 to 7 segments; `--json` for the site, `--selftest` |
| [`tools/unite_import.py`](./tools/unite_import.py) + [`tools/unite_rig_io.py`](./tools/unite_rig_io.py) | **import a rigged skinned mesh** (GLB, or FBX via Blender) as a complete creature: Mixamo, UE5 Mannequin or generic geometry; `--json` for the site, `--selftest` |
| [`tools/build_creatures.py`](./tools/build_creatures.py) | builds `creatures/*` from the repos' MJCFs (pinning each source as `generated.source_sha256`) plus `_CODEMATT/creatures.html`; `--check` is read-only (STALE, or DRIFT when a source is missing/changed), `--page-only` writes just the page |
| [`tools/check_creatures.py`](./tools/check_creatures.py) | proves portability: foreign include, split fidelity, contract invariants |
| [`tools/validate.py`](./tools/validate.py) | schema + invariant check over every creature contract |
| [`tools/verify_policy.py`](./tools/verify_policy.py) | **the export guard and sidecar writer (R10/R11)** — `--check` aborts on a non-conforming policy, `--write` writes the sidecar, `--verify-sidecar` does the runtime check, `--selftest` tests itself |
| [`tools/emit_contract.py`](./tools/emit_contract.py) + [`contracts-lock.schema.json`](./contracts-lock.schema.json) | **the code & lockfile generator** (R26): emits canonical `contracts.lock.json` (`lock_version: 2`) and zero-allocation runtimes for Python, UE5 C++ and Browser JS (`--check`, `--selftest`); its Unity C# target is unused, since Unity apps do not use UNITE |
| [`tools/unite_train.py`](./tools/unite_train.py) | **the reference R35–R42 PPO trainer**: 3-stage real-Earth curriculum, R38 rewards + `--task-reward`, `.pt` checkpoints + `--resume-from` fine-tuning, ONNX export + card + sidecar guard |
| [`tools/unite_warp_env.py`](./tools/unite_warp_env.py) | **the GPU env** behind `unite_train.py --backend warp`: `RealEarthEnv` batched on MuJoCo Warp 4.1.0 (same obs, actions, rewards, randomisation, curriculum; `--parity`, `--bench`) |
| [`tools/unite_eval.py`](./tools/unite_eval.py) | **the certified 10-corner evaluator** (R40/R41): evaluates exported `.onnx` across all 10 envelope corners and stamps `<policy>.training.json`; a posture skill gets its posture's corners and pass rule (R50) |
| [`tools/unite_posture.py`](./tools/unite_posture.py) + [`postures.json`](./postures.json) | **postures** (R49–R51): the R1 on a gantry (`gantry_hold`, `head_look`, `arm_wave`, `leg_swing`, `air_step`, `waist_twist`, `arm_reach`, `cheer`, `elbow_curl`, `wrist_turn`, `air_squat`, `ankle_flex`, `air_march`, `air_kick`) or lying on its back (`supine_hold`, `supine_leg_cycle`, `supine_arm_raise`): safe first trials on the real robot that exercise the legs for calibration; brains are `posture_portable` on their posture only |
| [`tools/accept_app.py`](./tools/accept_app.py) | **app acceptance for any creature**, outside the app's engine: the app's lock and generated runtime drive the exported brain in the contract physics; checks it loads, sees what it trained on and does its skill; writes `clip.gif` + `verdict.json`; `--selftest` |
| [`tools/recheck_brains.py`](./tools/recheck_brains.py) | **re-check every brain** when the pass rules change: `list` shows run folders graded under older rules (card `eval.rules_sha256`), `run` grades them again and refreshes their sidecars; `--selftest` |
| [`tools/adopt_creature.py`](./tools/adopt_creature.py) | **adopt a creature into an app repo** (R26/R27): run inside that repo; merges the creature into its `contracts.lock.json` and generates the runtime (`--lang py js cs cpp`); copies no UNITE file; `--check` is the CI drift guard |
| [`tools/render_brain.py`](./tools/render_brain.py) | **film a creature or a brain**: turntable GIF of the body, or 6 s of a brain on nominal Earth (deterministic reset) plus `--ref`, the qpos trajectory a live player must reproduce |
| [`tools/morphology_descriptors.py`](./tools/morphology_descriptors.py) + [`docs/INTERFACE-V2.md`](./docs/INTERFACE-V2.md) | superseded `interface_v2` draft (background only; v3 uses per-archetype sockets) |
| [`tools/role_obs.py`](./tools/role_obs.py) | **the reference 131-float builder** and the per-creature `golden_role_obs.npz` every runtime must reproduce |
| [`tools/role_env.py`](./tools/role_env.py) | one virtual env for every creature: 28 actions in, 131 observations out |
| [`tools/role_ppo.py`](./tools/role_ppo.py) | minimal interface-only PPO seed (for real-Earth training, use `unite_train.py`) |
| [`tools/role_agent.py`](./tools/role_agent.py) | **the runtime**: load a conforming policy (refuse on mismatch, R14), run it on any creature, and build the R1's 31-slot `unitree_hg` command vector |
| [`tools/check_cross_app.py`](./tools/check_cross_app.py) | **the verification**: interface identity, loadability on every creature, and whether each app can actually produce the 131 floats |

Every runnable tool carries a PEP 723 header pinning its Python and packages (MuJoCo 4.1.0, numpy 2.5.5, ...),
so `uv run <tool>.py` needs no `--with` flags. Run from `PoPunkouterSoftware`:

```powershell
uv run docs\unite\tools\unite.py build                  # rebuild creatures/*, INDEX.md and ..\creatures.html
uv run docs\unite\tools\unite.py build --check          # read-only: 0 OK, 1 STALE, 2 DRIFT (a source is missing/changed)
uv run docs\unite\tools\unite.py build --page-only      # just ..\creatures.html, from the contracts on disk
uv run docs\unite\tools\unite.py creatures              # every creature loads alone AND included from another directory
uv run docs\unite\tools\unite.py validate               # every contract against the schema
```

The old per-tool commands (`uv run docs\unite\tools\build_creatures.py --check`, ...) still work.

### Training on the GPU (MuJoCo Warp)

`unite_train.py --backend warp` trains any creature and skill on an NVIDIA GPU with MuJoCo Warp 4.1.0, the GPU build
of the contract's MuJoCo 4.1.0 (UNITE v2.0, R46). Only the env pool changes: `tools/unite_warp_env.py` runs
`RealEarthEnv` for 4096 worlds at once (the default `--num-envs` on warp, with `--steps 24`). The PPO, curriculum,
factor gating, checkpoints, STOP/continue/export, ONNX, card, sidecar and the CPU 10-corner eval are the same code.
The card records the backend (`trainer.backend`: MuJoCo Warp version, GPU, worlds, steps/s).

```powershell
cd docs\unite\tools
uv run --no-project --python 3.12 --with mujoco==4.1.0 --with mujoco-warp==4.1.0 --with warp-lang==1.19.0 `
    --with numpy==2.5.5 --with onnx==1.23.2 --with onnxruntime==1.32.0 --with torch==2.14.1+cu130 `
    --extra-index-url https://download.pytorch.org/whl/cu130 --index-strategy unsafe-best-match `
    python unite_train.py --backend warp --creature unitree_r1_a5 --skill stand --iters 400 --out runs\r1_stand_gpu
# same flags with: --backend warp --selftest   (obs parity, GPU smoke run, stop/continue/export)
```

- **Slope means the same as on the CPU and in the eval:** gravity tilted per world over the flat floor, with the IMU
  (projected gravity), the upright reward and the fall check reading the true gravity.
- **Parity** (`--selftest`): the GPU observation equals `RealEarthEnv`'s exactly on random states with tilted gravity,
  and matches every golden to 2e-7 (every creature in the library). One control step of physics, with per-world tilted gravity,
  friction, mass, payload and motor strength, matches CPU MuJoCo to under 1e-4 m in `qpos` for R1, go2 and the
  streetball humanoid. For g1, grandma and matthew, the contract caps the solver at 1–3 iterations, and the
  unconverged result differs by 1–10 mm. MuJoCo Warp runs in float32 with a solver tolerance of at least 1e-6, so
  longer rollouts drift apart chaotically.
- **Speed on the owner's laptop (RTX 5070 Ti Laptop, R1 stand):** with the GPU cool, the env alone runs about 50k env
  steps/s at 4096 worlds (about 70k at 8192), and training runs about 40k. The CPU path (`--cpu --workers 8`) trains at
  about 2.5k. The laptop GPU throttles on heat (88 °C, SW thermal slowdown), and then training falls to about 10k
  steps/s.
- `--task-reward` plugins are CPU only. The contact and constraint buffers (`--warp-nconmax 64`, `--warp-njmax 512`
  per world) are checked every iteration, and the run stops if they overflow.

### What training draws, per skill (2026-12-02)

- **The whole R37 envelope, on both backends.** Each episode switches every factor on with `FACTOR_ON_PROB` (0.6).
  An "on" factor sits exactly at its envelope edge, which is the eval corner value (0.8 m/s push, 8° slope, 25 ms
  latency), `FACTOR_CORNER_PROB` (35%) of the time. Otherwise its strength is uniform in [0.3, 1].
  - Factors: friction, mass, payload, motor strength, slope, latency, pushes, gyro bias, kp/kd, joint friction,
    armature, CoM offset, encoder offset and the rough drop.
  - Reset: the keyframe stance at any heading, with joint noise N(0, 0.03).
- **Velocity commands are in the robot's heading frame.** This holds in training and in the eval.
- **One task per skill** (`unite_eval.SKILL_TASKS`), shared by both envs, the eval (`--command-mode <skill>`) and
  the card (`skill.kind`, `command_ranges`):

  | Skill | Kind | Commands |
  |---|---|---|
  | stand | balance | zero |
  | hold_centre | balance | zero, plus `task_hold_centre` for staying on the spawn spot (CPU only) |
  | walk | locomotion | vx −0.4–0.8, vy ±0.3, wz ±0.5 |
  | footwork | footwork | vx and vy ±0.3, wz ±0.6, with 25% "stand still" draws |
- **The card declares what the env really did.** This covers `env.reset` and `randomisation`. An env that does not
  draw a factor declares it at its nominal value, so `check_training.py` fails the card. The card never claims
  randomisation that did not happen.

---

## 8. Non-goals and hard constraints

- **Do not train in Chaos.** MuJoCo stays the physics engine everywhere.
- **Do not unify the creatures' geometry.** Only the *interface* is shared; bodies stay
  creature-specific.
- **Do not bring ML-Agents (Unity) policies into UNITE.** Unity apps (`PoFootball`,
  `PoSoccer`, `PoSumo`) do not use UNITE. ML-Agents also bakes observation normalisation
  and its own vector-observation layout into the graph, with its own input names and
  shapes, so those graphs would silently produce garbage on the R1 instead of failing.
- **Do not let one contract cover two physics versions.** A contract records exactly one
  MuJoCo version and one solver block. `PoRobotTrain` currently has two (4.1.0 for the
  twin/URLab, 3.5.0 for the mjlab walk sandbox); those are two contracts, not one.
- **Do not silently promote a policy.** Every repo already gates; UNITE keeps the gate
  and the SHA match as a load-time precondition, not a convention.
