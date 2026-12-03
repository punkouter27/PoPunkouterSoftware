# UNITE eyes v1 — standard ray-cast vision for the app-level policy

> **Status:** part of **UNITE v3.1** (2026-12-03, a compatible minor: [RULES.md R48](../RULES.md)). No contract,
> interface or hash changes, so every v3 brain still loads. Owner decision 2026-12-03: put the eyes in the app layer,
> not in the motor brain.

## 1. Where the eyes go

UNITE has two layers ([INTERFACE-V2.md §2](INTERFACE-V2.md)):

- **Tier 1, the motor brain**, is portable and shared by every app. It sees only its own body and a command. Its v3
  inputs are fixed: humanoid 131, quadruped and worm 67. **It never gets eyes.** Adding them would change its
  interface, which means a new major version (v4) and retraining every brain.
- **Tier 2, the app's policy or planner**, is written per game and runs at 10–25 Hz. It sees the world and sends the
  motor brain a command. **This is where the eyes go.** UNITE fixes exactly what the eyes report, so a Tier 2 policy
  trained in MuJoCo sees the same numbers in every app, Unreal included, and on the robot.

## 2. The definition

All the numbers live in [`eyes.json`](../eyes.json). The reference implementation is
[`tools/unite_eyes.py`](../tools/unite_eyes.py).

| Part | Definition |
|---|---|
| Eye point | A site (`head_camera` on the R1, the physical robot's head camera), or a body. For a body, the point is the midpoint of its `eye_*` geoms, else the centre of its geoms at the home pose; `"at": "front"` moves it to the geoms' front-most point (Go2). The resolved point is in `eyes_golden/<id>.json → eye.pos_in_body`. |
| Frame | **Heading**: yaw only, gravity-aligned. Yaw is the root body's x axis projected on the ground. Head bob and body pitch don't tilt the rays (the same frame as the motor brain's `velocity_commands`). |
| Fan | 27 rays: elevations **−30°, −10°, +10°** × azimuths **−60° … +60° in 15° steps**. +azimuth turns left (MuJoCo +Y). |
| Range | `range_m` per creature (humanoids 10 m, Go2 8 m, worms 2 m). |
| Per ray | 6 floats: **distance ÷ range** (1.0 when nothing is hit within range), then a **one-hot class**: `none, ground, static, agent, object`. |
| Order | Elevation ascending, then azimuth ascending: ray *i* = elevation *i ÷ 9*, azimuth *i mod 9*. |
| Size | **162 floats**. |
| Self | The creature's own geoms are see-through: a ray that starts inside the head, or crosses an arm, keeps going. |
| Rate | Read once per Tier 2 step, from the current physics state. |

### Classes

What a ray hit, judged from the scene:

| Class | MuJoCo scene | Unreal level |
|---|---|---|
| `ground` | a `plane` or `hfield` geom, or a geom named `floor` / `terrain*` | a Landscape, or an actor tagged `UNITE.Ground` |
| `agent` | a geom whose root body is another creature (passed as `agents`, or a body named `agent*`) | a pawn with a UNITE creature, or an actor tagged `UNITE.Agent` |
| `object` | a geom whose root body is named `object*`, or moves freely (free joint) and is not an agent | a simulating actor (ball, crate), or one tagged `UNITE.Object` |
| `static` | anything else | anything else (walls, props, level geometry) |
| `none` | nothing within range | nothing within range |

### Noise

The golden files have no noise. A Tier 2 policy may train with sensor noise, for example Gaussian σ = 0.01 on the
distance plus a small chance of dropping a ray to `none`. If it does, it records the noise in its training card,
so the app adds the same noise.

## 3. Implementing it

### MuJoCo (training, PoRobotTrain, the browser)

Use `tools/unite_eyes.py`: `Eyes(model, creature, agents=(...)).read(data)` returns the 162 floats and each ray's
details. It uses `mj_ray` and steps past the creature's own geoms.

**Known gap:** GPU training. There is no MuJoCo Warp port yet, so Tier 2 training uses this CPU reference until one exists
and passes the same goldens.

### Unreal

The skin's bones are named after the MuJoCo bodies (R47), so the eye point is the bone of `eye.body` (or the site's
body) plus `eye.pos_in_body`.

- **Units and axes:** Unreal uses centimetres and a left-handed frame (X forward, **Y right**, Z up). A MuJoCo vector
  `(x, y, z)` m becomes Unreal `(100x, −100y, 100z)` cm. A MuJoCo azimuth +θ (left) is Unreal yaw **−θ**.
- **Heading:** the yaw of the creature's root (pelvis / base / seg0) bone, projected on the ground.
- **Traces:** `LineTraceSingleByChannel` (Visibility) from the eye point, with the creature's own actor and its
  components ignored (`FCollisionQueryParams::AddIgnoredActor`). Length is `range_m × 100`.
- **Distance:** `Hit.Distance / 100 / range_m`, or 1.0 for no blocking hit. The class comes from the table above.

## 4. Conformance (what counts as proof)

`eyes_golden/<id>.json` holds the reference answer for one fixed scene per creature: the creature at home pose
facing +x on a floor, a wall straight ahead, a ball (`object`) on the ray at +10°/+45°, and another creature's
stand-in (`agent`) on the ray at +10°/−30°. The `props` list holds each prop's position and half-size, so an app
can build the same scene.

- **In this repo:** `uv run docs/unite/tools/unite_eyes.py --check` must say OK for every creature. It fails on any
  class change, or any distance change over 1e-4 of range.
- **In an app:** build the golden scene, read the eyes, and compare with `rays`. **Every class must match exactly,
  and every distance within 1e-3 of range** (1 cm at 10 m, for Unreal's collision tolerance). A test that does this
  is the app's proof (RULES.md §6).
- **After a change** to `eyes.json`, a creature's eye body or the fan, run `--golden` and say why in the CHANGELOG.
  A different fan or class list is a new eyes version (`eyes_v2`), never an edit to v1. A Tier 2 policy records the
  eyes version it was trained with and refuses another.
