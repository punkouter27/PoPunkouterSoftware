# UNITE `interface_v2` Specification — Hierarchical Command Socket & Continuous Morphology

> **Status: superseded, not adopted.** UNITE v3 (2026-12-02) took a different route: per-archetype role sockets
> (`humanoid` 131/28, `quadruped` and `worm` 67/12, …) declared in each contract, see [RULES.md](../RULES.md).
> Kept as background for the two-layer split ([EYES.md](EYES.md) §1) and the morphology descriptors; do not build on it.

---

## 1. Why `interface_v2` exists

`interface_v1` (131 obs / 28 actions) proved creature portability across 6 bodies, but real adoption in
`PoRobotTrain`, `PoBoxUnreal`, `PoBasketballUnreal`, and `PoSlapUnreal` surfaced three structural limits:

1. **No skill/task command channel.** Only `velocity_commands(3)` and `gait_phase(2)` exist. Command-driven
   skills (*Look At*, *Nod*, *Shake*, boxing guard/punch targets, basketball reach/shoot) cannot fit without
   either abusing velocity slots or breaking `interface_sha256` across the fleet (`PoRobotTrain/docs/cross_compatibility.md`).
2. **Fixed `morphology_onehot(8)` overflows at creature #9.** Six creatures already exist, and `PoSlapUnreal`
   alone adds 5 more bodies (`grandpa`, `kim`, `matt`, `mom`, `tong`). One-hot IDs also provide zero geometric
   inductive bias for multi-body transfer.
3. **Positional quadruped stuffing.** Mapping `go2` (12 DoF) onto humanoid `hip/knee/ankle` slots wastes 16/28
   action dimensions and does not yield meaningful cross-archetype transfer.

---

## 2. Two-Tier Hierarchical Architecture (Motor Foundation + App Policy)

```
┌─────────────────────────────────────────────────────────────────────────┐
│  Tier 2 — App-Specific High-Level Policy / Planner (10–25 Hz, per game) │
│  Sees game state: opponent, ball, camera targets, ring, score           │
│  Emits ONLY the standardized UNITE Command Socket (17 floats)           │
└───────────────────────────────────┬─────────────────────────────────────┘
                                    │  cmd_socket[17]
                                    ▼
┌─────────────────────────────────────────────────────────────────────────┐
│  Tier 1 — Portable UNITE Motor Foundation (50 Hz, shared across apps)   │
│  Sees proprioception + cmd_socket[17] + morphology_desc[8]              │
│  Trained once across real Earth (R35–R41); runs in UE5, MuJoCo, R1      │
└───────────────────────────────────┬─────────────────────────────────────┘
                                    │  actions[N_ACT] (28 humanoid / 12 quad)
                                    ▼
                           MuJoCo / Real Robot PD
```

Tier 2 sees through **eyes v1** (UNITE v3.1, [EYES.md](EYES.md)): a standard ray fan, never an input of Tier 1.

Every game (`PoBoxUnreal`, `PoBasketballUnreal`, `PoSlapUnreal`, `PoRaceUnreal`) and `PoRobotTrain` can share the
**same** Tier-1 real-Earth-certified motor foundation brain without retraining low-level balance or locomotion.

---

## 3. Archetype Sockets (Decoupling Humanoids and Quadrupeds)

Instead of forcing quadrupeds into humanoid slots, `interface_v2` defines two archetype sockets, each with its
own pinned `interface_sha256`:

| Archetype | Canonical Roles (`N_ROLES`) | `n_obs` (v2) | `n_action` | Creatures |
|---|---|---|---|---|
| `humanoid_v2` | 28 (same canonical order as v1) | **144** | **28** | `unitree_r1_a5`, `streetball_humanoid`, `matthew`, `grandma`, `g1`, `PoSlapUnreal` bodies |
| `quadruped_v2` | 12 (`{fl,fr,rl,rr}_{hip,thigh,calf}`) | **80** | **12** | `go2`, future quadrupeds |

---

## 4. Observation Layout (`humanoid_v2`, 144 floats)

| # | Slot | Start | Size | Scale | Frame | Rule |
|---|---|---:|---:|---:|---|---|
| 1 | `joint_pos_rel` | 0 | 28 | 1.0 | pelvis | `q - default`, role order, 0 for masked roles |
| 2 | `joint_vel` | 28 | 28 | 0.1 | pelvis | `qd`, role order, 0 for masked roles |
| 3 | `prev_action` | 56 | 28 | 1.0 | none | raw policy output, role order, 0 after reset |
| 4 | `base_ang_vel` | 84 | 3 | 0.25 | pelvis | pelvis angular velocity |
| 5 | `projected_gravity` | 87 | 3 | 1.0 | pelvis | `(0, 0, -1)` rotated into pelvis frame |
| 6 | **`velocity_commands`** | 90 | 3 | 1.0 | heading | `[vx, vy, wz]` m/s, rad/s |
| 7 | **`gait_phase`** | 93 | 2 | 1.0 | none | `[sin(2πp), cos(2πp)]`, 0 when `|vel_cmd| < 0.1` |
| 8 | **`head_target`** | 95 | 2 | 1.0 | pelvis | `[head_pitch_rad, head_yaw_rad]` (0 when unmasked=0) |
| 9 | **`ee_target_l`** | 97 | 3 | 1.0 | pelvis | left hand/wrist target offset `(dx, dy, dz)` m (0 when inactive) |
| 10 | **`ee_target_r`** | 100 | 3 | 1.0 | pelvis | right hand/wrist target offset `(dx, dy, dz)` m (0 when inactive) |
| 11 | **`command_mask`** | 103 | 5 | 1.0 | none | `[vel_active, head_active, ee_l_active, ee_r_active, crouch_active]` |
| 12 | `role_mask` | 108 | 28 | 1.0 | none | 1 where creature has role, 0 where padded |
| 13 | **`morphology_desc`** | 136 | 8 | 1.0 | none | 8 continuous normalized physical descriptors (replaces one-hot) |

**Total:** `28*3 + 3 + 3 + 3 + 2 + 2 + 3 + 3 + 5 + 28 + 8 = 144` floats.

- A `stand` brain sets `command_mask = [1, 0, 0, 0, 0]` and `velocity_commands = [0, 0, 0]`.
- A `look_at` / `nod` / `shake` head skill sets `command_mask = [1, 1, 0, 0, 0]` and feeds `[pitch, yaw]` into `head_target` — **zero contract bump needed**.
- A boxing `guard` / `jab` skill sets `command_mask = [1, 0, 1, 1, 0]` and feeds left/right hand targets into `ee_target_l` / `ee_target_r` — **same motor foundation brain**.

---

## 5. Continuous Morphology Descriptors (`morphology_desc[8]`)

Computed deterministically from each creature's compiled MuJoCo model by
[`tools/morphology_descriptors.py`](../tools/morphology_descriptors.py):

| Index | Descriptor | Normalization | Meaning |
|---:|---|---|---|
| 0 | `total_mass_norm` | `mass_kg / 50.0` | Total creature mass |
| 1 | `pelvis_height_norm` | `home_z_m / 1.0` | Nominal pelvis height off floor |
| 2 | `leg_span_norm` | `leg_len_m / 1.0` | Pelvis-to-lowest-foot vertical span |
| 3 | `arm_span_norm` | `arm_span_m / 2.0` | Left-to-right wrist/hand span at nominal pose |
| 4 | `torso_width_norm` | `shoulder_width_m / 0.6` | Shoulder lateral separation |
| 5 | `dof_frac` | `mapped_roles / 28.0` | Active DoF density |
| 6 | `torque_scale_norm` | `mean_forcerange_nm / 100.0` | Average actuator torque authority |
| 7 | `has_head_flag` | `1.0` if head roles mapped else `0.0` | Explicit head-actuator presence |

Adding creature #9, #10, or #50 requires **zero** change to `interface_v2` — its 8 floats are extracted directly
from `creature.xml` at build time and recorded in `contract.json`.

---

## 6. Optional Stateless-IO Recurrent Profile (`v2-gru`)

For real-Earth adaptation under wide R37 variation (friction 0.3–1.5, payload −1/+3 kg, latency 0–25 ms),
`interface_v2` allows an optional recurrent ONNX profile while keeping `R9` (no baked normalization) and `R34`
(zero per-tick allocations):

- **Inputs:** `obs[batch, 144]`, `h_in[1, batch, 128]`
- **Outputs:** `actions[batch, 28]`, `h_out[1, batch, 128]`
- Sidecar declares `"network_profile": "mlp"` (1 input, 1 output) or `"gru_128"` (2 inputs, 2 outputs, hidden state zeroed on reset).

---

## 7. Migration Path (Zero Disruption to v1)

1. Keep `v1` (`94377ebae772ff6c`) frozen while landing the first `portable: true` R1 foundation brain.
2. Validate `morphology_descriptors.py` across all 6 creatures + `PoSlapUnreal` bodies.
3. Introduce `v2` as `contract_version: 2` alongside `v1` in `emit_contract.py` and `verify_policy.py` once
   two apps need command-socket skills (`PoRobotTrain` Look At + `PoBoxUnreal` punch/guard).
