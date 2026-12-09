# Shared UNITE guidance for all Po repositories

> **Scope (owner rule, 2026-12-01):** UNITE comes from PoPunkouterSoftware, and all UNITE training is done there. UNITE
> is used only by the Unreal apps and by PoRobotTrain (which runs the brains on the virtual and real Unitree R1). Unity
> apps do not use it, and neither do the other Po apps. A repo with a `.uproject` uses
> UNITE for its RL training; every other repo except PoRobotTrain keeps its own training and ignores this guidance. UNITE training runs
> from the tools in `PoPunkouterSoftware/docs/unite/tools`, never inside the app's own repo (including
> `PoRobotTrain`). Apps only load the finished brain. This overrides any older text that says every Po app must use UNITE.

Read this when creating, training, exporting, loading, evaluating, or documenting UNITE models and brains.
For authoritative requirements, see [RULES.md](../RULES.md); for the full overview, see the
[UNITE README](../README.md). Repos without RL or UNITE integration need not add either merely because this
guidance exists.

- A **model** is the shared creature body and contract in `creatures/<id>/`; a **brain** is an ONNX policy
  with its sidecar and training evidence. When a model and its brain are Complete and deployed, the app gets a
  committed copy of the model in `unite/models/<id>/` and pins it in the app's lock; it never reads
  PoPunkouterSoftware at run time (R26, owner 2026-12-08). If the required creature has no UNITE contract, stop and report it rather than inventing a local one.
- **Every consumer repo keeps its UNITE brains in one folder: `unite/brains/<brain>/`** (owner, 2026-12-06), committed.
  A package is `policy.onnx` + `policy.json` (sidecar, R10) + `policy.training.json` (card, R39) + `train_log.csv`
  (R39), byte for byte as the brain store holds it (`.gitattributes`: `unite/brains/** -text`). It arrives only through
  the site's Step 6 "Export to repo" (pick the repo in its dropdown) or `brains.py fetch <name> --out unite/brains`;
  the repo's `unite.app.json` says `"brains_dir": "unite/brains"`. Generated C++ runtime headers stay under `Source/`
  (Unreal's build only compiles there); legacy brains stay where they are.
- The current v1 interface is role-ordered: 131 observations and 28 actions. Get ordering, scales, timing,
  mappings and physics from the contract and the app's contract loader, not hand-written constants.
  Export a plain MLP without in-graph normalisation and verify the policy and sidecar.
- A common interface alone does not prove a behavior works across bodies or apps. Sidecar and lock hashes
  must match the intended creature, interface and physics; the receiving runtime must reject mismatches.
  Cross-body behavior needs separate evidence, and each target app must actually accept the unchanged brain.
- A portable brain needs a valid release- or robot-tier training card, training across the real-Earth envelope, and
  all 10 evaluation corners passed. Publish it to the shared brain store and verify consumption unchanged;
  a dev or legacy brain is not portable just because it loads. Portable is not robot-ready: hardware requires
  the separate R43 calibration, validation and deployment gates.
- Existing legacy brains remain runnable and fenced as legacy; do not relabel or silently alter them.
  New UNITE work follows the shared rules. Unity apps do not use UNITE at all (owner rule): they are neither
  UNITE trainers nor UNITE consumers and keep their own ML-Agents training. Do not add UNITE loaders to them.
  Do not claim an Unreal consumer is implemented until its loader and refusal checks exist.

## Optional repo-specific AGENTS.md section

The cross-app agent contract, in the form it takes inside a repo. `PoRobotTrain/AGENTS.md` carries this
already; the other MuJoCo repos (`PoBasketballUnreal`, `PoRaceUnreal`, `PoSlapUnreal`, and the C1 repos once
their creatures have contracts) should carry the same section with their own creature ids and paths.

Replace `unitree_r1_a5` with the repo's creature and adjust the two repo-local paths; everything else is
verbatim. Keep it short — it is a pointer plus the four rules that are expensive to get wrong.

---

### Cross-app agent format (applies to every policy trained from now on)

**"Use the UNITE framework" means: train a model and its brain once, so that both can be used in every Po app
without retraining.** A brain is done only when it is tier `release` or `robot`, `portable: true`, published to the shared
brain store (R44), and loads unchanged in every other app (`--verify-sidecar --require-portable`). The six checks
are in `PoPunkouterSoftware/docs/unite/RULES.md` §0.

This repo is one app in a family that shares agents. The rules live in `PoPunkouterSoftware/docs/unite/RULES.md`; the
authoritative numbers live in `PoPunkouterSoftware/docs/unite/creatures/<creature>/contract.json`. Four things decide
whether a brain can be used anywhere else, and all four are enforced, not documented:

- **One interface for every creature.** Role-ordered, not joint-ordered: **131 observations**
  (`joint_pos_rel` 28, `joint_vel` 28, `prev_action` 28, `base_ang_vel` 3, `projected_gravity` 3,
  `velocity_commands` 3, `gait_phase` 2, `role_mask` 28, `morphology_onehot` 8) and **28 actions**
  (`clip(default + a*action_scale, soft_lo, hi)`). Roles this creature lacks are zero-filled and
  PD-held at nominal. Take the numbers from the repo's contract loader, never from a literal.
- **The observation is shared data, the builder is not.** `PoPunkouterSoftware/docs/unite/tools/role_obs.py` writes
  `golden_role_obs.npz` (100 states per creature). Any runtime that builds the 131 floats — C++ twin or
  web twin — must reproduce that golden to 1e-5. Two implementations agreeing is
  evidence; one library imported from two places is not.
- **No normalisation inside the exported graph** (R9). Normalisation belongs in the runtime and is
  declared in `contract.observation.normalizer`. Shipped policies that bake it in are legacy and cannot
  be ported — only retrained.
- **Portable is earned, not assumed** (R35–R43, `docs/TRAINING-ENV.md`):
  - Train across the **real-Earth** envelope in `training-envelope.json` (v2): real floors, motors,
    sensors and latency.
  - Use the standard termination and core reward terms.
  - Write `<policy>.training.json` and `train_log.csv` beside every `.onnx`, and export with
    `--require-card`.
  - Only `release` or `robot` brains that pass every eval corner can get `portable: true`.
  - A brain from another app loads only with `--require-portable`.
  - This app's `world.json` must pass `check_training.py world`.
  - Nothing reaches a physical robot unless its card is tier `robot` and `--require-robot-ready` passes
    (calibration, `sim_real_diff` < 5°, deploy gate, staged bring-up). It always goes through
    PoRobotTrain's deploy path.
- **Unreal apps render through one pipeline** (R29–R34, `docs/UNREAL-HUMANOID.md`). MuJoCo body
  transforms go onto the sim proxy, and the IK Retargeter takes them to the UE5 Mannequin. There is no
  Chaos on the creature, the Physics Asset is query-only, and foot IK is cosmetic and capped at 2 cm.
  Omit this bullet in non-Unreal repos.
- **Legacy is fenced, not migrated.** Existing interfaces stay runnable and are listed as `legacy` in the
  repo's registry; they are never promoted. New work targets 131/28 only.

| Thing | Path |
|---|---|
| the pinned shape + hashes | `contracts.lock.json` (generated by `emit_contract.py --emit-lock`, checked by `--check`, never hand-edited) |
| the one source of interface numbers | the repo's generated contract loader (`emit_contract.py --emit-py / --emit-cpp / --emit-cs / --emit-js`) |
| the export gate | the repo's policy guard (`verify_policy.py --check --write --require-card`) |
| the policy inventory | `agents/registry.json` |
| the reference builder + goldens | `PoPunkouterSoftware/docs/unite/tools/role_obs.py`, `PoPunkouterSoftware/docs/unite/creatures/*/golden_role_obs.npz` |
| the reference R35–R42 trainer + 10-corner eval | `PoPunkouterSoftware/docs/unite/tools/unite_train.py`, `PoPunkouterSoftware/docs/unite/tools/unite_eval.py` |
| the shared brain store (with checkpoints & lineage) | `PoPunkouterSoftware/docs/unite/tools/brains.py` (`publish --checkpoint --parent`, `fetch --with-checkpoint`, `lineage`) |

Training a new policy: build observations through the contract, export a plain MLP, and let the guard run
at the end of the export. Set the strict flag only once the runtime can feed 131 observations, not before.
Never hand-write an interface constant, reorder an observation to make an old brain load, or invent a
creature contract — stop and report instead.

---

## CLAUDE.md

Ensure the repo's `CLAUDE.md` points to its `AGENTS.md`. If you want a pointer that survives a skimming
session, use:

```markdown
Read AGENTS.md.

Two things in it are easy to miss and expensive to get wrong:

- **Section "Cross-app agent format".** Every new policy uses the 131-observation / 28-action role-ordered
  interface, takes its numbers from the repo's contract loader, exports a plain MLP with no normalisation
  in the graph, and passes the policy guard at the end of export. Authoritative rules:
  `PoPunkouterSoftware/docs/unite/RULES.md`.
- **Legacy policies are grandfathered.** Policies listed as `legacy` in `agents/registry.json` stay runnable
  and are never migrated or promoted. Do not reorder observations so an old brain fits a new loader.

If a creature has no contract in `PoPunkouterSoftware/docs/unite/creatures/`, stop and report it. Do not invent one.
```

---

## Why this belongs in AGENTS.md, not only in UNITE

`PoPunkouterSoftware/docs/unite/RULES.md` is the rule set a session is handed. `AGENTS.md` is what the repo says about
itself, and it is the file a coding agent reads first whether or not anyone remembered to paste a prompt.
Putting the four rules here is what makes conformance hold on a day nobody pastes anything.

Keep the two in step: if RULES.md changes a number or a path, change it here. The reverse is not true —
this section may amplify the rules, never extend them.
