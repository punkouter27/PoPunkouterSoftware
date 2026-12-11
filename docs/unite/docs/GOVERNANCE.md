# UNITE governance

How the contract is versioned, what its hashes cover, and what to check before changing anything a brain depends on.

---

## 1. Versioning

The contract version is `MAJOR.MINOR` (`CONTRACT_MAJOR` and `CONTRACT_MINOR` in `tools/pocontract_lib.py`,
[RULES.md R46](../RULES.md), history in [`../CHANGELOG.md`](../CHANGELOG.md)).

| Change | Version | Stored brains |
|---|---|---|
| any of the three contract hashes changes; the observation or action layout; the roles; the MuJoCo pin; what a hash covers; a required schema property | **major** | refused, retrained |
| additive or optional: a new optional contract property outside the hashed blocks, a new sidecar or card field, a new skill, posture or app scene, a narrower scope | **minor** | still load |
| trainer, evaluator, site or doc fixes that change no contract, sidecar or card | none | still load |

Other versions, each with one job:

| Field | Where | What bumps it |
|---|---|---|
| `contract_version` | contract, lock entry, sidecar, generated runtime | a new major |
| `unite_version` (`vMAJOR.MINOR`) | sidecar and card | a new release; informational, loaders check the major only |
| `lock_version` | an app's `contracts.lock.json` | a change to the lock's shape |
| `envelope_version` + `envelope_sha256` | `training-envelope.json`, pinned by every card | any edit to the envelope |
| `posture_version`, `skill_sha256` | `postures.json`, pinned by posture cards | an edit to that skill, its posture or the shared pass rule |
| `eval.rules_sha256` (`EVAL_RULES_VERSION`) | card | a change to how a skill's corners are graded; stale brains are graded again by `tools/recheck_brains.py` |
| `measured_version` | `creatures/<id>/measured.json` | a change to the file's shape |

Rules:

- **Never reorder `roles.canonical_order`.** It silently changes the meaning of every weight in every policy.
- **A text-only edit to a slot's `rule` changes `interface_sha256`.** That is deliberate: the prose is part of the
  contract, because a runtime may implement the prose.
- **Never reuse a version number, and never relabel a brain.** A withdrawn contract is retired, not overwritten.

---

## 2. What each hash covers

Computed in `tools/pocontract_lib.py` as the SHA-256 of canonical JSON (sorted keys, compact separators).
`tools/check_creatures.py` recomputes all three from the stored contract, so a hand edit is caught.

| Hash | Covers | Does not cover |
|---|---|---|
| `morphology_sha256` | the whole `morphology` block: `root_body`, `imu_site`, `qpos_names`, every joint (name, role, parent, axis, range, default, gains, effort, action scale, actuator, gear, `motor_slot`, `hardware_sign`), `bodies`, `actuators`, `sites`, `geoms`, `frame` | `roles`, `locomotion`, `hardware`, `notes`, `generated` |
| `interface_sha256` | the archetype, the whole `observation` block (slots with name, start, size, scale, frame and rule prose; the normaliser), the whole `action` block (rule prose, clip, soft-limit factor) and `roles.canonical_order` | `roles.mask`, `roles.morphology_desc`, `roles.morphology_id` |
| `physics_sha256` | the whole `physics` block: the MuJoCo version, `timestep`, `decimation`, `control_dt`, the solver `option`, and `measured_sha256` once a `measured.json` is applied | the world (floor, contacts): that is the envelope's job |

Consequences worth knowing before an edit:

- Anything inside `morphology`, `physics`, `observation` or `action` is frozen for the life of the major, including
  fields that look cosmetic (the empty `geoms`, the null `imu_site`, the `frame` prose).
- `motor_slot` and `hardware_sign` are inside `morphology_sha256`. Correcting one after a bring-up finding changes
  the hash and refuses every brain. This is the main item on the next major's list
  ([`ROADMAP.md`](ROADMAP.md)).
- The MuJoCo version is inside `physics_sha256` on purpose (R17): a different MuJoCo is a different physics until
  proven otherwise.
- `roles.mask`, `roles.morphology_desc` and the `locomotion` thresholds reach the brain or the training without
  being hashed. They are derived from hashed data, and the goldens pin the observation values, so a formula change
  is caught by `tools/role_obs.py --verify` rather than by a hash.
- `legacy_interfaces`, `hardware` (a copy of `hardware.json`), `notes` and `generated` are outside every hash and
  can change in a minor.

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

Adding a second creature is an owner decision (R28). The role socket is built for it: a new body maps its joints
onto the canonical roles and never invents one (R5).

---

## 5. Policy sidecar

Every `.onnx` ships with a sidecar written by `tools/verify_policy.py --write`. A runtime that cannot match it must
refuse the brain rather than run it approximately. The fields a loader reads:

| Field | Meaning |
|---|---|
| `contract_version` | the major the brain was built for |
| `interface_sha256`, `morphology_sha256`, `physics_sha256` | the contract it was trained against |
| `policy_sha256` | the ONNX itself |
| `n_obs`, `n_action`, `opset`, `mujoco` | shape and pins |
| `portable`, `robot_ready` | earned through the card (R41, R43) |
| `posture`, `posture_portable`, `posture_robot_ready` | posture brains (R50) |
| `app_scene`, `app_ready` | app brains (R53) |
| `training_card_sha256`, `unite_version` | the card it was graded from, and the release that wrote it |

---

## 6. Review checklist

Run this on any change that touches the contract, the roles, an observation, an action, the envelope, a posture or
the eval rules.

- [ ] `tools/check_creatures.py` and `tools/build_creatures.py --check` are clean.
- [ ] `tools/role_obs.py --verify` reproduces the golden.
- [ ] The three hashes did not move, or the change is declared a major and the retrain is planned.
- [ ] `envelope_sha256`, every posture skill's `skill_sha256` and every skill's `eval.rules_sha256` did not move, or
      the brains that go stale are listed and `tools/recheck_brains.py` is run.
- [ ] `n_obs` / `n_action` come from the generator, not typed by hand.
- [ ] `tools/adopt_creature.py --check` is clean in each app that deployed the model.
- [ ] `CONTRACT_MINOR` (or the major) and [`../CHANGELOG.md`](../CHANGELOG.md) say what changed.
