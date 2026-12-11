# unitree_r1_a5 — the creature

UNITE's one creature (since v3.4), and a **physical robot**: a brain trained on it is meant to reach the Unitree R1
A5 in the room.

## What it carries

| | `unitree_r1_a5` |
|---|---|
| Interface | 131 / 28 role-vector (26 of 28 roles; `toe_l` / `toe_r` masked) |
| `hardware` block | bus, deploy gate, 50 Hz, and each joint's motor slot: the real index into `LowCmd_.motor_cmd[]`. Outside every hash, so rewiring never invalidates a brain |
| Gains / defaults | from `r1_joint_map.yaml` (hardware truth) |
| Gate before the robot | `PoRobotTrain`'s `deploy.json` + SHA match, mandatory (R21, R43) |
| Owner app | **`PoRobotTrain`** |

The contract here is the portable twin. It is *not* the deployment authority: `PoRobotTrain` keeps that. An app
(a game, a scenario lab, the browser player) loads the same body, the same interface and the same slot map from its
own deployed copy of this folder (R26).

## Files

| File | Role |
|---|---|
| `creature.xml` | flat, self-contained twin body: `r1_twin.xml` minus option/floor/keyframe, meshes vendored |
| `scene.xml` | the twin on a floor, with the twin's own solver block and stand-free keyframe |
| `role_map.json` | joint → canonical role, the editable input |
| `contract.json` | the emitted contract, with the three hashes |
| `hardware.json` | the bus contract, generated from `r1_joint_map.yaml` |
| `golden_role_obs.npz` | 100 states with the expected 131-float observation, for every runtime's parity test |
| `skin.glb` | the rig and skinned mesh, one bone per body (R47) |
| `meshes/` | the STL meshes, basenames only |

## Its brains

The R1's brains are trained with `tools/unite_train.py`, started from the site, and live in the shared brain store
(`tools/brains.py list`; snapshot in [`../../brains.json`](../../brains.json)): portable `stand` and `walk` brains,
and posture brains for the stand (`gantry`) and the floor (`supine`).

Loading one for the robot goes through `tools/verify_policy.py --verify-sidecar` with `--require-portable`, or
`--require-posture gantry` for a stand brain, and then PoRobotTrain's deploy gate:
`RobotControl/models/<skill>/deploy.json`, `validation.passed`, and a `policy_sha256` that matches the `.onnx`
(R21, R43). Nothing here publishes to `rt/lowcmd`.

## The sim-to-real path this enables

```
train (MuJoCo, this creature)                     tools/unite_train.py, started from the site
   -> .onnx + sidecar + card (interface/morphology/physics sha256)
   -> tools/verify_policy.py   layout guard, ONNX/torch parity, card and corners
   -> PoRobotTrain gate     RobotControl/models/<skill>/deploy.json, validation.passed, policy_sha256
   -> UE NNE (R1Twin)       load only when the sha matches           sim only, never hardware
   -> Unitree R1 A5         motor_slot -> LowCmd_.motor_cmd[], 50 Hz
```

Two facts that make this work and must not drift:

1. **One action vector.** The role-vector is 28 wide and the `hardware` block maps each joint to its slot, so the
   sim action and the hardware command are the same index space. 26 of 28 roles are populated;
   `toe_l` / `toe_r` are masked because the R1 has no toe joint.
2. **One physics version per contract.** This contract records MuJoCo **4.1.0** (UNITE v4; the URLab/twin
   pin). PoRobotTrain's older mjlab walk sandbox (MuJoCo 3.5.0, a model without the head links) is a different
   body and a different physics: its policies are legacy, not this creature's brains.

## Verified Earth behaviour, and what is still unproven

Measured from the emitted contract and `PoRobotTrain`'s own config on 2026-11-26 by
`tools/check_creatures.py`, which now fails on any of these drifting:

| Property | Value | Status |
|---|---|---|
| Gravity | `[0, 0, -9.81]` m/s² | **verified**, asserted |
| Units | SI metres, radians, kg, right-handed Z-up | **verified** |
| Physics step | 0.005 s (200 Hz), integrator `implicitfast` (3), 10 iterations, 20 line-search | **verified** from the training `<option>` |
| Policy rate | 50 Hz (decimation 4), `timestep * decimation == control_dt` | **verified**, asserted |
| Joint limits / gains | sourced from Unitree's own `R1_C++.xml` and `R1.urdf`, per the joint-map header | **provenance recorded** |
| Motor slots | 26 mapped into the 31-slot `unitree_hg` bus, 14/20/21/27/28 unused | **verified** |
| Actuator chain | kp/kd PD, 10 ms DDS latency, 15 ms actuator low-pass, 48 V bus, back-EMF roll-off, encoder σ 0.0012 rad, IMU σ 0.003 rad, per-group armature/damping/frictionloss, unpowered friction | **modelled** in `configs/sim_calibration.yaml` |
| Robot-vs-twin trajectory gate | max per-joint error < 5° at every 20 ms tick (`sim_real_diff`) | **gate exists** |

### What is NOT yet proven, and must be before a brain reaches the robot

1. **Mass: set to the manufacturer's figure, robot still unweighed.** Since 2026-11-28 this creature is **29.000 kg**,
   Unitree's published "Weight (With Battery) About 29kg" (unitree.com/R1, R1 / R1 EDU), applied in `build_creatures.py`
   as one uniform scale (0.961852) on every body's mass and inertia, so the centre of mass is unchanged. "About" is
   not a measurement and the distribution is the source model's; weighing the robot (and `calibrate_sim.py`) remains the
   evidence. History: The twin is **30.15 kg**; mjlab's training model `r1.xml` is **28.932 kg**
   (`docs/level2_walk.md`, "Known sim-to-sim differences"). The whole 1.218 kg is the twin's two head
   links, `head_pitch_link` 0.504 kg + `head_yaw_link` 0.714 kg from Unitree's `R1.urdf`; pelvis, waist,
   torso and every limb are identical. mjlab's model has no head, while the real A5 does (head motors on
   bus slots 29/30, `r1_joint_map.yaml`), so **28.93 kg is the mjlab figure, not the robot's**. Nobody has
   weighed the robot. Close it by weighing it (±0.1 kg): if it is not 30.15 kg, correct this creature's
   source and regenerate (`build_creatures.py`, new `morphology_sha256`, re-gate every policy). Do not drop
   the head or apply `torso_extra_mass_kg: -1.22` on the mjlab assumption: the twin must match the robot
   you own, measured. mjlab's `r1.xml` is vendored at
   `PoRobotTrain/external/unitree_rl_mjlab/src/assets/robots/unitree_r1/xmls/r1.xml`.
2. **Contacts.** Twin uses `condim 6`, foot `friction 1.0`, floor `0.9`; training uses `condim 3`,
   `friction 0.6` randomised 0.3–1.6. Your real floor has never been measured. A ball or a foot
   on a polished floor is not the same contact as on rubber.
3. **Actuator identification.** `sim_calibration.yaml` still reads `last_calibrated_at: null` and
   `parity_rms_deg: null`. The tooling exists (`robotcontrol/tools/calibrate_sim.py`) but has never
   been run against the robot, so every gain, armature and friction number today is an *estimate*,
   not a measurement.
4. **Domain randomisation.** The twin applies none (no encoder bias, no CoM shift, no pushes),
   while training randomises all three. A policy that only works in the twin is validated under
   *less* variation than it was trained on — the twin is the easier test, not the harder one.

The shortest honest path to closing this is PoRobotTrain's existing loop: run the Level 0 sweep on
the stand, then `sim_real_diff` on the same command log. Pass/fail at 5° per joint is the only
evidence that counts. Everything in this folder is a precondition for that test, not a substitute.


## The bus

- `msg_type` `unitree_hg`, topics `rt/lowcmd` / `rt/lowstate`, 31 command slots
- 26 joints mapped; slots 14, 20, 21, 27, 28 unused on the A5 arm variant
- 50 Hz policy rate (5 ms physics step, decimation 4)

## Regenerating

The source MJCF is `PoRobotTrain/mjcf/r1_twin.xml`, so PoRobotTrain must be checked out beside this repo:

```powershell
uv run --project docs/unite/tools python docs/unite/tools/build_creatures.py unitree_r1_a5
uv run --project docs/unite/tools python docs/unite/tools/check_creatures.py
uv run --project docs/unite/tools python docs/unite/tools/role_obs.py --verify
```

A rebuild that moves a hash is a new major, or for `measured.json` a retrain of every brain
([`../../docs/GOVERNANCE.md`](../../docs/GOVERNANCE.md)).
