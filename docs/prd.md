# PoPunkouterSoftware — Product Requirements

Status: **active (updated 2026-12-17)** · implementation-agnostic (no stack or architecture here; see
[architecture.md](architecture.md) for that).

**Owner decisions:**
- The UNITE platform covers **multiple creatures**: the physical Unitree R1 (`unitree_r1_a5`), imported rigged skinned meshes (e.g., `grandma`, `kim`), and programmatic creatures (e.g., `audience_worm3`, `audience_spider8`).
- Every behaviour created here **must follow UNITE and be usable across apps** (Unreal apps and `PoRobotTrain`). Existing trainers in non-UNITE repos (Unity apps, etc.) stay outside the workshop.
- Training runs across **Laptop GPU/CPU**, **Google Colab Pro+ GPU**, and **Google Cloud Spot CPU** via UNITE Home (`/global/home`) and the autonomous Factory queue (`/global/factory`), with backend throughput tracked on `/global/benchmarks` and interactive 3D playback on `/playground`.
- UNITE's automatic tiers (dev / release / portable / robot-ready) stay visible as **badges** beside the owner's status.

## 1. Executive summary & vision

**Problem.** The owner runs a fleet of apps and a growing set of trained behaviours for UNITE creatures (including the physical Unitree R1 and imported skinned characters). Without a single hub, information spreads across repos, run folders, and cloud jobs with no clear path from "queued" to "approved and shippable".

**Solution.** PoPunkouterSoftware is the owner's home base, with two faces:

- **Public front door.** Anyone can browse the owner's apps on `/`: what each one is, how it is built, and public links, plus system status on `/diag`.
- **Private home base** (owner only). Fleet management for apps and Azure resources (`/azure`, `/users`, `/#fleet`), plus the **UNITE platform**:
  - **UNITE Home (`/global/home`)**: create or import models and behaviours, launch training, watch results in 3D across environment variations, mark versions Complete, and export complete packages into target UNITE apps.
  - **Factory (`/global/factory`)**: prioritize and monitor the autonomous training queue across Laptop, Colab GPU, and GCP Spot CPU, plus view compute backend availability and factory verdicts.
  - **Benchmarks (`/global/benchmarks`)**: compare throughput (steps/s, cost, hardware) across training backends.
  - **The Playground (`/playground`)**: interactive 3D sandbox to test trained brains and creatures together.

**Value.** Behaviours *originate here*. One place trains, stress-tests, approves, versions, and ships them so every Unreal app and the physical R1 always get verified brains.

## 2. Personas

| Persona | Goals | Pain points | Motivation |
| --- | --- | --- | --- |
| **Visitor** (anyone, signed out) | See what the owner builds and how | Scattered repos, no overview | Curiosity, hiring, peers |
| **Owner** (signed in, only user) | Train behaviours across creatures until they are right, ship them to apps and the R1, keep the fleet healthy | Hard to tell which brain is "the good one"; copying files by hand misses sidecars; juggling laptop, Colab, and GCP capacity | Robust behaviours that survive the real world, automated factory throughput |

## 3. Epics & user stories

Priority: **P0** = MVP, **P1** = soon after, **P2** = later.

### Epic A — Public app showcase

- **A1 (P0)** As a visitor, I want to browse all the owner's apps in a stack matrix with descriptions and tech details so I understand what each does and how it is built.
  - *AC:* every listed app shows name, description, tech details, and public live/source/store links when available.
  - *AC:* nothing about behaviours, training, fleet health, or costs is visible while signed out.

### Epic B — Multi-creature model & behaviour catalogue (owner)

- **B1 (P0)** As the owner, I want one workspace (`/global/home`) listing every UNITE creature (R1, skinned meshes, programmatic creatures) and its behaviours grouped by **Not trained / In progress / Complete**.
  - *AC:* each row shows behaviour name, creature, status, latest/approved version, last trained, environment results, and UNITE tier badges (`dev` / `release` / `portable` / `robot-ready`).
- **B2 (P0)** As the owner, I want to add a model (describe/import skinned mesh/programmatic) or a planned behaviour with an AI-generated reward plug-in on `/global/home`.
- **B3 (P0)** As the owner, I want a behaviour detail view showing versions, requirements, training sessions, evaluation corners, and export status in one place.

### Epic C — Multi-backend training & Factory queue

- **C1 (P0)** As the owner, I want to start training from `/global/home` or let the Factory (`/global/factory`) schedule queued behaviours across **Laptop**, **Google Colab GPU**, and **Google Cloud Spot CPU**.
  - *AC:* starting moves *Not trained* to *In progress* and uses the real-Earth environment envelope (Epic E).
- **C2 (P0)** As the owner, I want to stop training and later continue from saved checkpoints without losing progress, and reorder or hold queued items on `/global/factory`.
- **C3 (P1)** As the owner, I want to compare training speed and hardware efficiency across Laptop, Colab, and GCP on `/global/benchmarks`.

### Epic D — Watch, test in 3D & approve

- **D1 (P0)** As the owner, I want to watch any trained candidate or published brain in 3D on `/global/home` or in `/playground`.
- **D2 (P0)** As the owner, I want to switch the 3D view across the 10 environment test conditions (slopes, pushes, friction, payload, latency, rough ground, sensor noise) to judge robustness visually.
- **D3 (P0)** As the owner, I want to **mark a candidate Complete**, freezing it as version *N*, publishing it to the shared brain store, and auto-adding it to The Playground.
  - *AC:* only the owner's action changes status; conformance checks (UNITE contract, sidecar, 10 corners) gate approval while quality stays the owner's call.
- **D4 (P0)** As the owner, I want to **improve a Complete behaviour** with new requirements to produce v*N*+1 while v*N* remains exportable.

### Epic E — Environment variations (robustness)

- **E1 (P0)** As the owner, I want a fixed real-Earth environment envelope (friction, payload, pushes, slopes, roughness, motor strength, latency, sensor noise) used consistently in training and evaluation.
- **E2 (P0)** As the owner, I want a clear **pass / fail** result per corner for every candidate and published brain.

### Epic F — Export to UNITE apps

- **F1 (P0)** As the owner, I want to download or directly deploy a complete package (brain ONNX, sidecar, card, creature model) into target UNITE apps (`PoRobotTrain`, `Po*Unreal`).
- **F2 (P0)** As the owner, I want direct repo copy when the PC is connected and package download otherwise, filtered to UNITE apps.

### Epic G — Fleet & Azure (owner)

- **G1 (P0)** As the owner, I want app health, uptime, Azure costs, priority actions (`/azure`), user sign-in reach (`/users`), and repo fleet health (`/#fleet`) in one place.

## 4. Core workflows & state machines

### Behaviour status (owner-set)

```
            add                start training
 (none) ──────────► Not trained ─────────────► In progress ◄──────────┐
                                                │  ▲                   │
                                     stop/continue (repeat)            │ improve
                                                │                      │ (new requirements)
                                   mark Complete▼                      │
                                             Complete (vN frozen) ─────┘
```

### Training & Factory queue

`queued (Factory / Home) → running (Laptop | Colab GPU | GCP CPU) → stopped/finished → candidate evaluated → Complete (published + Playground) → exported to UNITE app`.

## 5. Business rules & invariants

1. Only the owner can see or change anything except `/` and `/diag`.
2. Status changes only by owner action, except *Not trained → In progress* on first training result.
3. Version numbers are assigned only at *Mark Complete*, increase monotonically, and are immutable once frozen.
4. Only Complete versions can be exported.
5. Every behaviour belongs to one creature and follows its UNITE contract hashes; non-conforming candidates cannot be marked Complete.
6. The 10-corner real-Earth envelope is shared between training, evaluation, and the 3D test conditions panel.
7. One active training run per behaviour; concurrent starts for the same behaviour are refused.
8. Direct copy to local UNITE repos requires the owner's PC; cloud/remote sessions offer package download.
