# UNITE governance

How the contract is versioned, what its hashes cover, and what to check before changing anything a brain depends on.

---

## 1. Versioning

The contract version is `MAJOR.MINOR` (`CONTRACT_MAJOR` and `CONTRACT_MINOR` in `tools/pocontract_lib.py`,
[RULES.md R46](../RULES.md), history in [`../CHANGELOG.md`](../CHANGELOG.md)).

| Change | Version | Stored brains |
|---|---|---|
| what a brain computes: the observation or action layout, the roles, the MuJoCo pin, the physics, a number in the envelope or a pass rule | **major** | refused, **retrained** |
| how a brain is identified or described: what a hash covers, the fingerprint recipe, a removed contract, sidecar or card field, a required schema property | **major** | refused, **re-certified** (`tools/recheck_brains.py migrate`) |
| additive or optional: a new optional contract property outside the hashed blocks, a new sidecar or card field, a new skill, posture or app scene | **minor** | still load |
| trainer, evaluator, site or doc fixes that change no contract, sidecar or card | none | still load |

A major of the second kind ships a migration table (`migrations/v<old>-to-v<new>.json`): every old fingerprint and
the new fingerprint of the same content. `tools/recheck_brains.py migrate` accepts a brain only when every pin in its
card and sidecar is an old value in that table, rewrites the pins, grades the brain again on its corners and writes
the new sidecar. The ONNX is never touched, so `policy_sha256` stays. A brain with any other pin was trained under
an older state and is retrained. v4.0 is a major of this kind.

Other versions, each with one job:

| Field | Where | What bumps it |
|---|---|---|
| `contract_version` | contract, lock entry, sidecar, generated runtime | a new major |
| `unite_version` (`vMAJOR.MINOR`) | sidecar and card | a new release; informational, loaders check the major only |
| `lock_version` | an app's `contracts.lock.json` | a change to the lock's shape |
| `envelope_version` + `envelope_sha256` | `training-envelope.json`, pinned by every card | any edit to an envelope value (comments do not count) |
| `skill_sha256` | `postures.json`, pinned by posture cards | an edit to that skill, its posture or the shared pass rule (comments do not count) |
| `eval.rules_sha256` (`EVAL_RULES_VERSION`) | card | a change to how a skill's corners are graded; stale brains are graded again by `tools/recheck_brains.py` |
| `measured_version` | `creatures/<id>/measured.json` | a change to the file's shape |

Rules:

- **Never reorder `roles.canonical_order`.** It silently changes the meaning of every weight in every policy.
- **A text-only edit to a slot's `rule` changes `interface_sha256`.** That is deliberate: the prose is part of the
  contract, because a runtime may implement the prose.
- **Never reuse a version number, and never relabel a brain.** A withdrawn contract is retired, not overwritten.

---

## 2. What each hash covers

One recipe for everything UNITE fingerprints (`fingerprint` in `tools/pocontract_lib.py`): the SHA-256 of canonical
JSON (sorted keys, compact separators, UTF-8) **with every key that starts with `_` left out**. The three contract
hashes, the envelope, the eval rules, a posture skill and an app scene all use it, so editing a comment never
invalidates a brain. `tools/check_creatures.py` recomputes the three contract hashes from the stored contract, so a
hand edit is caught.

| Hash | Covers | Does not cover |
|---|---|---|
| `morphology_sha256` | the whole `morphology` block, the body a brain was trained on: `root_body`, `qpos_names`, every joint (name, role, parent, axis, range, default, gains, effort, action scale, actuator, gear), `bodies`, `actuators`, `sites`, `frame` | the robot's wiring (`hardware`) |
| `interface_sha256` | what goes in and out of a brain: the archetype, the whole `observation` block (slots with name, start, size, scale, frame and rule prose; the normaliser), the whole `action` block (rule prose, clip, soft-limit factor), `roles.canonical_order`, `roles.mask` and `roles.morphology_desc` | `roles.held_outside_brain` (derived from the joints, which the morphology hash covers) |
| `physics_sha256` | the whole `physics` block: the MuJoCo version, `timestep`, `decimation`, `control_dt`, the solver `option`, and `measured_sha256` once a `measured.json` is applied | the world (floor, contacts): that is the envelope's job |

Outside every hash, and free to change in a minor: `notes`, `generated`, `locomotion` (body mass and height for the
trainer) and `hardware` (a copy of `hardware.json`: bus topics, motor slots, per-joint bus gains).

Consequences worth knowing before an edit:

- Anything inside `morphology`, `physics`, `observation`, `action` or the three hashed `roles` fields is frozen for
  the life of the major, including prose: a runtime may implement the prose.
- **Wiring is not hashed.** A motor slot corrected after a bring-up finding changes `hardware.json` and the
  contract's `hardware` copy, and no brain goes stale. The runner's own gate (PoRobotTrain's `deploy.json`,
  `joint_map_sha256`) is what checks the wiring.
- **Gains are hashed.** A joint's `default`, `kp`, `kd`, `effort` and `action_scale` in `morphology.joints` are what
  the brain was trained with. Changing one is a new major and a retrain.
- The MuJoCo version is inside `physics_sha256` on purpose (R17): a different MuJoCo is a different physics until
  proven otherwise.
- When an episode ends (fall height, upright limit) is a training rule. It lives in `training-envelope.json`
  (`env.termination`) and is covered by `envelope_sha256`, not by the contract.

---

## 3. Deployed copies, not shared files

An app runs only what was deployed into it (R26, R27, R52):

```
<app>/unite/models/unitree_r1_a5/     the model snapshot the brain was trained on
<app>/unite/brains/<brain>/           policy.onnx, policy.json, policy.training.json, train_log.csv
<app>/contracts.lock.json             the hashes of that copy
<app>/<out_dir>/                      the generated runtime (tools/adopt_creature.py)
```

- Only Step 6 "Export to repo" (`tools/brains.py fetch` and `deploy-model`) writes those folders, byte for byte from
  the store.
- An app upgrades on purpose, by deploying again. Nothing here reaches an app by itself.
- No app imports UNITE code, and no app trains.

---

## 4. Changing the creature

1. Change the source: PoRobotTrain's twin MJCF, `role_map.json`, or `measured.json` (R51). Never `contract.json`.
2. Run `tools/build_creatures.py unitree_r1_a5`, then `tools/check_creatures.py` and `tools/role_obs.py --verify`.
3. Read the diff of `contract.json`. If a hash moved, that is a new major or, for `measured.json`, a retrain of every
   brain (R17, R51). Say so in [`../CHANGELOG.md`](../CHANGELOG.md) before anything is trained.

Adding a creature is an owner decision (R28). The role socket is built for it: a new body maps its joints onto an
approved archetype and never invents a layout (R5). The 2026-12-19 owner decision approves PoRace `matt`, `go2`, and
`stroller`; `unitree_r1_a5` remains the only hardware-backed creature.

---

## 5. Policy sidecar

Every `.onnx` ships with a sidecar written by `tools/verify_policy.py --write`. A runtime that cannot match it must
refuse the brain rather than run it approximately. A loader checks, in this order: the major, the three hashes, the
`scope` it is allowed to run, then `ready` (and `robot_ready` on hardware). The fields it reads:

| Field | Meaning |
|---|---|
| `contract_version` | the major the brain was built for |
| `interface_sha256`, `morphology_sha256`, `physics_sha256` | the contract it was trained against |
| `policy_sha256` | the ONNX itself |
| `n_obs`, `n_action`, `opset`, `mujoco` | shape and pins |
| `scope` | where it may run: `portable` (free-standing, any conforming app), `posture` (only on a robot held in `posture`), `app` (only in the app scene `app_scene`) |
| `ready` | it passed the gate of its scope (R41, R50, R53); `not_ready_reasons` says why not |
| `robot_ready` | it may drive the real robot within its scope (R43); always false for an app brain |
| `portable` | exactly `scope == "portable"` and `ready` |
| `posture`, `skill_sha256_16` | posture brains: the posture it must be held in, and the skill definition it was certified under (R50) |
| `app_scene` | app brains: the scene and app it belongs to (R53) |
| `training_card_sha256`, `unite_version` | the card it was graded from, and the release that wrote it |

---

## 6. Review checklist

Run this on any change that touches the contract, the roles, an observation, an action, the envelope, a posture or
the eval rules.

- [ ] `tools/check_creatures.py` and `tools/build_creatures.py --check` are clean.
- [ ] `tools/role_obs.py --verify` reproduces the golden.
- [ ] The three hashes did not move, or the change is declared a major and the retrain or the re-certification
      (with its migration table) is planned.
- [ ] `envelope_sha256`, every posture skill's `skill_sha256` and every skill's `eval.rules_sha256` did not move, or
      the brains that go stale are listed and `tools/recheck_brains.py` is run.
- [ ] `n_obs` / `n_action` come from the generator, not typed by hand.
- [ ] `tools/adopt_creature.py --check` is clean in each app that deployed the model.
- [ ] `CONTRACT_MINOR` (or the major) and [`../CHANGELOG.md`](../CHANGELOG.md) say what changed.
