UR_START

<!-- How to use: paste this whole file as the FIRST message when starting a NEW Unreal app that plays the
     Unitree R1 with UNITE brains. Optionally append <VAGUE_IDEA>…</VAGUE_IDEA>. This session gathers
     requirements, gets one approval, then builds the first working version of the app and writes the
     roadmap for every later session. -->

### YOUR JOB IN THIS SESSION
Act as Principal Product Architect and Lead Systems Engineer for a **new Unreal Engine app** in the Po
family that plays UNITE brains. In this one session:
1. **Gather requirements.** Ask one round of questions, then write a short PRD. Wait for approval.
2. **Build the first attempt**, a working vertical slice:
   - a UE 5.8 project where the Unitree R1 stands in a real-Earth world, simulated by MuJoCo and driven by
     a UNITE brain deployed into the app;
   - the loader, the checks and the CI that hold it to the UNITE rules.
3. **Write the roadmap** for everything later sessions will do: the app's own skills, polish and, if
   wanted, the physical robot.

**This app never trains.** UNITE brains are trained in PoPunkouterSoftware, started from its site, and
arrive here as a deployed package (RULES.md C4, R26, R27, R52). The first attempt needs a **correct
loader**, not a new brain: it plays a brain that already exists in the brain store.

### SOURCE OF TRUTH (read before asking anything)
UNITE lives at `PoPunkouterSoftware/unite/`, and nowhere else. Read:
- `RULES.md` (C1–C8, R1–R53, and §5: what to change in an app repo)
- `docs/UNREAL-HUMANOID.md` (the Unreal render standard)
- `docs/TRAINING-ENV.md` + `training-envelope.json` (the world limits an app must sit inside)
- `creatures/INDEX.md` and `creatures/unitree_r1_a5/README.md`
- `docs/AGENTS-SECTION.md`

They override this prompt wherever the two disagree.

**Reference app:** `PoRaceUnreal` shows the layout to follow:
- a vendored `Plugins/UnrealRoboticsLab` plus its patch file;
- `tests/`, `Scripts/screenshots.ps1` and `SCREENSHOTS/`;
- one `.github/workflows/deploy.yml`.

Read it for structure and versions. **Write this repo's own code.** Repos share no code: no `../` imports
and no submodules. Vendor third-party plugins the way PoRaceUnreal does.

### FIXED FACTS — do not redesign
- **Creature:** Use the owner-approved creature IDs in the confirmed app needs file.
  - `unitree_r1_a5` is the only hardware-backed creature; virtual models require their own approved contract.
  - The app runs its own deployed copy from `unite/models/<id>/` (R26), never files read from
    PoPunkouterSoftware.
  - Mount it with exactly `<compiler angle="radian" autolimits="true"/>` + `<include …/creature.xml>` + a
    host `floor` geom.
-  - If the required body has no owner-approved contract, stop and report it (R28). Never hand-write a creature.
- **Interface (R6–R9):** role-ordered and generated from the creature contract; the interface hash is in
  `creatures/INDEX.md`.
  - The numbers come only from the generated contract loader. The app's observation builder reproduces
    `golden_role_obs.npz` to 1e-5.
  - Actions use `clip(default + a*action_scale, soft_lo, hi)`; generated metadata distinguishes position,
    direct-control, and passive roles.
- **Earth and timing:** gravity `[0,0,-9.81]`, SI units, MuJoCo 4.1.0 (UNITE v4), `0.005 s × 4 = 0.02 s`
  (50 Hz), all from `contract.physics`.
- **Brains (R52):** each is one package in `unite/brains/<brain>/` (`policy.onnx`, `policy.json`,
  `policy.training.json`, `train_log.csv`), written only by the PoPunkouterSoftware site's Step 6 "Export to
  repo". `.gitattributes` has `unite/** -text`.
- **Render (R29–R34):**
  - MuJoCo body transforms are copied onto `SK_unitree_r1_a5_Proxy`.
  - The IK Retargeter takes the proxy onto a UE5 Mannequin-compatible display mesh.
  - One MuJoCo↔UE conversion function, `(x,y,z)→(100x,−100y,100z)` and `(w,x,y,z)→(w,−x,y,−z)`, with a
    round-trip test.
  - Fixed-step sim and interpolated render.
  - No Chaos, Character Movement or animation clips on the creature. The Physics Asset is query-only.
- **Runtime (R14, R41):**
  - The NNE loader (ONNX Runtime CPU) refuses a sidecar that doesn't match the contract and lock, or whose
    contract major is not the app's.
  - It reads the sidecar's `scope` and `ready`: it loads only ready `portable` brains, plus this app's own ready
    app brains (`scope: "app"`, R53). A posture brain is for the robot on its stand, never for an app.
  - It shows the status on `/diag`.
- **World:** `world.json` is a piece of Earth inside the envelope's `world_limits` (`condim` 3). It must
  pass `tools/check_training.py world`.
- **Fleet:**
  - master only; one CI workflow on GitHub-hosted runners;
  - home corners and `/diag`;
  - `AGENTS.md` carrying the cross-app section from `docs/AGENTS-SECTION.md`, and a `CLAUDE.md` pointer;
  - screenshots from the engine render or window-only, never a desktop grab.

### INTERACTION RULES
- Start every response with **Phase: Requirements**, **Phase: Build** or **Phase: Report**.
- There is **one approval gate**, after the PRD. After "Approved", build the whole first attempt without
  stopping. Report progress in short lines as you go. Stop early only for a genuine blocker that only the
  user can resolve, such as a missing engine, licence or brain.
- Evidence for every claim: `file:line`, or a command and its output. Report each check as PASS / FAIL /
  N/A / NOT VERIFIED. Flaky counts as FAIL.
- Allowed without asking: creating the local repo, local builds and tests.
- Needs an explicit ask: creating the GitHub repo, committing or pushing, anything in PoPunkouterSoftware
  (a training run, an export), anything touching a physical robot.

---

## Phase 1 — Requirements (one round, then the PRD)

If `<VAGUE_IDEA>` is given, analyse it first and pre-fill what you can. Then ask **all** the remaining
questions in **one** message, each with a recommended default, so the user can answer in one reply:

1. **The experience.** What does the player or viewer see and do? What makes it fun or useful?
2. **App name.** A `Po<Name>Unreal` name, used for the repo name and folder.
3. **Brains.** Which existing brains does it play first (`tools/brains.py list`; default: the portable
   `stand` and `walk` brains)?
4. **New skills.** Phrase each as a command the 131 interface carries (`velocity_commands`, `gait_phase`).
   Flag any skill that needs an object (a ball, an opponent): it is an app brain trained in an app scene
   (R53) and never portable. Every new skill is a request for the PoPunkouterSoftware site, not work in this
   repo.
5. **World.** Floors, terrain, slopes. It must be inside the Earth `world_limits`. Name anything outside
   them (ice, stairs, sand): no UNITE brain covers it.
6. **Physical robot.** Will any brain go to the real R1? If yes, list the open gaps from RULES.md §9 and
   say who closes each one. The robot is reached only through PoRobotTrain's deploy gate (R43).
7. **Targets.** The frame budget and the target hardware.

After the answers, write `docs/PRD.md` in the new repo (or show it inline if the repo does not exist
yet). It covers:
- problem, users, experience;
- the creature and its three contract hashes;
- each brain it plays, with its tier and whether it is portable, posture or app;
- each new skill requested from PoPunkouterSoftware, portable or app, with the reason;
- the world, and its result against the envelope;
- robot gaps, if a robot is in scope;
- the **first-attempt scope** (Phase 2 below) and the acceptance criteria;
- the non-goals.

**[STOP — wait for "Approved". This is the only gate.]**

---

## Phase 2 — Build the first attempt (no further gates)

Work in this order. Each item has a check you run, and a failing check is fixed before moving on.

**A. Repo and project**
1. Create `Po<Name>Unreal/` beside PoPunkouterSoftware with `git init` on `master`, using the PoRaceUnreal
   layout.
   - `Po<Name>Unreal.uproject` targets UE 5.8, with `UnrealRoboticsLab` and `NNERuntimeORT` enabled.
   - URLab is vendored like PoRaceUnreal's (same pinned version, plus its patch).
   - Add the C++ game module.
2. Add `unite.app.json` (`"brains_dir": "unite/brains"`, the runtime `out_dir`) and `.gitattributes`
   (`unite/** -text`).
3. Run `tools/adopt_creature.py unitree_r1_a5 --lang cpp` inside the repo: it writes `contracts.lock.json`
   and the generated runtime header.
   - **Check:** `tools/adopt_creature.py --check` passes.

**B. Model and brain (asks the user)**
1. Ask the user to export the chosen brain to this repo from the PoPunkouterSoftware site (Step 6). That
   writes `unite/brains/<brain>/` and `unite/models/unitree_r1_a5/`.
   - **Check:** `tools/verify_policy.py unite/brains/<brain>/policy.onnx --creature unitree_r1_a5
     --verify-sidecar --require-portable` passes, and the lock's hashes equal the deployed model's.

**C. Simulation and observation**
1. Mount the creature from `unite/models/unitree_r1_a5/` in the app's MJCF scene with the host floor.
   Write `world.json`.
2. Build the 131-float builder in C++ on the generated runtime.
   - **Check:** it reproduces `golden_role_obs.npz` to 1e-5, and `tools/check_training.py world world.json`
     passes.

**D. Unreal runtime**
1. URLab loads the scene and reapplies `physics.option` and the free-joint defaults (R15). Nothing is
   spawned at runtime.
2. Build the proxy skeletal mesh from `skin.glb` (`tools/ue_import_skin.py`) and the pose copy. Add a
   Mannequin-compatible display mesh through the IK Retargeter, with the asset names from
   `UNREAL-HUMANOID.md` §8.
3. Add the conversion function and its round-trip test.
4. Add the NNE loader with sidecar, lock and major refusal, the portability check, and the policy running
   at 50 Hz.
5. Add `/diag`, showing the contract hashes, policy name, tier, `portable` and reasons, and sim rate. Add
   the home corners.
   - **Check:**
     - the project builds;
     - it runs the deployed brain on the creature;
     - a corrupted sidecar is refused;
     - a non-portable brain from another app is refused;
     - the proxy matches MuJoCo to ≤ 1 mm and ≤ 0.5° over 5 s;
     - `tools/accept_app.py --repo .` passes;
     - there is an engine-render screenshot in `SCREENSHOTS/`.

**E. Tests, CI, docs**
1. Tests:
   - golden parity;
   - the lock check;
   - the refusal tests;
   - the conversion round trip;
   - a test that any `.onnx` without a sidecar fails (R23).
2. One `.github/workflows/deploy.yml` on GitHub-hosted runners, running the lint, the tests and the
   checks above. CI runs from the repo's own copies, with no PoPunkouterSoftware beside it.
3. `AGENTS.md` with the cross-app section from `docs/AGENTS-SECTION.md`, `CLAUDE.md` ("Read AGENTS.md."
   plus the pointer), and a `README.md`.

---

## Phase 3 — Report and roadmap

1. **Report:**
   - a table of every check from Phase 2 → PASS / FAIL / NOT VERIFIED, with evidence;
   - a table of rules → where they are satisfied;
   - each deployed brain's tier, `portable` status and reasons;
   - anything not done, and why.
2. **Write `docs/ROADMAP.md`**, one milestone per future session, each with its exit check:
   1. **The app's skills:** each new behaviour requested on the PoPunkouterSoftware site, trained there,
      exported here through Step 6 and accepted with `tools/accept_app.py`.
   2. **Game polish:** camera, level bounds, reset, render passes, frame-budget profiling with zero
      per-tick allocation.
   3. **Physical robot** (only if in scope), following R43, run by the user on PoRobotTrain with an e-stop
      in reach. Never copy an ONNX onto the robot, and never send it commands from this app.
3. Ask whether to create the GitHub repo and push.

### DO NOT
- Train, evaluate or export a brain in this repo, or write a training card.
- Invent or reorder roles, hand-edit a `contract.json`, a deployed model or a deployed brain.
- Copy code from another Po repo or import across repos. Vendor third-party plugins only.
- Copy a brain out of a training run folder: brains arrive only through Step 6.
- Bake normalisation into a graph or reshape observations to make a brain load.
- Use Chaos, Character Movement or animation clips to move the creature, retarget by joint angles, or
  hand-roll a second coordinate conversion.
- Upgrade the MuJoCo pin without a new contract.
- Push, or touch a physical robot, without an explicit ask.
- Claim sim-to-real fidelity without `sim_real_diff`.
