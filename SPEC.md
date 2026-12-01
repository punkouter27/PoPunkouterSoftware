# SPEC — UNITE Behaviour Workshop (R1)

Technical spec for [docs/prd.md](docs/prd.md) Epics B–F. Epic A (public showcase) and G (fleet/Azure) already exist and
are not redesigned here. Rules in [AGENTS.md](AGENTS.md) and [docs/architecture.md](docs/architecture.md) still apply
(Radzen-only controls, FluentValidation, owner-only `/global`, no `alert()`, screenshots for UI changes).

Status: **approved by the owner 2026-11-30** (decisions in §8)

## 1. Technical assumptions

| Area | Choice | Why |
| --- | --- | --- |
| App | Existing .NET 10 Blazor Web App (Api host + WASM Client + Shared DTOs + Infrastructure) | No new projects |
| Owner state (behaviours, versions, sessions, exports) | **Azure Table Storage**, new table `UniteBehaviours` in the existing account | Must be writable from Azure *and* the PC; the git JSON files are crawl output and say "do not hand-edit" |
| Brain files | Stay in the private **`stpobrains`** blob store, addressed by `policy_sha256` (UNITE R44) | Already immutable and hash-checked; **this repo is public, so brains never enter it** |
| Trainer | `docs/unite/tools/unite_train.py` (UNITE reference trainer: envelope v2 curriculum, 10-corner eval, card, sidecar, `--resume-from`) | Already the UNITE path; the R1 is `unitree_r1_a5` |
| Compute | Google Cloud Spot CPU via `GcpTrainingService` (default); this PC via the local helper (optional) | Both exist; GPU quota is 0 |
| Environment variations | The envelope v2 randomisation (training) + the 10 R40 corners (results and viewer presets) | One fixed set, used for both (PRD rule 8) |
| 3D viewer | Existing `GlobalUniteLive` (three.js + in-browser MuJoCo worker + `UniteConditions`) | Extend, don't rebuild |
| Conformance gate | `verify_policy.py` + `check_cross_app.py` results recorded on the candidate | "Must be UNITE and cross-app" (PRD rule 11) |
| Copy into apps | Local helper (`127.0.0.1:5050`), new action `package_install` | Only the PC can write to sibling repos |

## 2. Domain model (Shared DTOs + Table entities)

Partition = behaviour id (e.g. `r1_walk`). Row key prefixes keep one behaviour's data in one partition.

| Entity | Row key | Fields |
| --- | --- | --- |
| `Behaviour` | `meta` | id, title, skill, creature (`unitree_r1_a5`, fixed), description, importance 1–10, **status** (`NotTrained` \| `InProgress` \| `Complete`), currentRequirements, latestVersion (int?), basedOnVersion (int?, set by Improve), retired, updatedAt |
| `TrainingSession` | `session-<reverse ticks>` | runId, target (`cloud`/`local`), startedAt, stoppedAt, state (`Running`/`Stopped`/`Finished`/`Failed`), resumeFromRunId, steps, wallSeconds, lastCheckpointUri |
| `Candidate` | `cand-<policy_sha256>` | sha, runId, producedAt, tier badges (dev/release/portable/robot_ready), eval corners `{corner: held\|fell}`, meanReturn, steps, contract checks `{U1..U11: pass\|fail\|unknown, reason}` (§7) |
| `BehaviourVersion` | `v-<0000N>` | version N, policy_sha256, requirements (frozen copy), parentSha, card snapshot (stats + corner results + badges), approvedAt. **Write-once.** |
| `Export` | `export-<reverse ticks>` | version, targetRepo, at, kind (`download`/`copy`), ok, message |

Invariants enforced in one `BehaviourWorkflow` (Infrastructure, unit-tested, no I/O):
- `Start` refused if a session is `Running`. First candidate moves `NotTrained → InProgress`.
- `MarkComplete(sha)` requires a candidate whose U1–U11 all pass (§7), and the behaviour must be `InProgress`. It writes `v-(latest+1)`, sets status `Complete`.
- `Improve(requirements)` only from `Complete`: status `InProgress`, `basedOnVersion = latest`; the next run resumes from that version's checkpoint.
- Versions are never updated or deleted. A behaviour with versions can only be `retired`.
- Export only of an existing version. A copy to a repo that already has a higher version needs `allowDowngrade`.

## 3. Training flow

1. **Start** `POST /api/global/behaviours/{id}/train` `{target, hours}`. Builds a UNITE job on the fly from a template
   (not a hand-edited catalog entry):
   `unite_train.py --creature unitree_r1_a5 --skill <skill> --cpu --workers 8 --out runs/<runId> [--resume-from <ckpt>]`
   and hands it to `GcpTrainingService` (cloud) or the local helper (PC).
2. **Stop** `POST …/stop`. Cloud today deletes the VM and loses ≤5 min. Change: signal the VM to sync the checkpoint
   once more, then delete it (`run_job.sh` traps TERM → final `gsutil rsync`). Session → `Stopped` with `lastCheckpointUri`.
3. **Continue** = Start with `resumeFrom` = the latest session's checkpoint.
4. **Ingest** (when a run stops or finishes): run `verify_policy.py`, `unite_eval.py` (10 corners) and `check_cross_app.py
   --policy` on the result (on the VM, at the end of `run_job.sh`), write `ingest.json` beside the artifacts, publish the
   brain into `stpobrains` (`brains.py publish`), and record a `Candidate` with the U1–U11 results (§7). Who
   publishes depends on where it trained (§8 D1).

## 4. Endpoints (all owner-only, under `/api/global/behaviours`)

| Verb | Route | Purpose |
| --- | --- | --- |
| GET | `/` | list (status, badges, latest/approved version, last trained, key stats, exports summary) |
| POST | `/` | add planned behaviour (FluentValidation: id slug, title, skill, importance 1–10, requirements) |
| GET | `/{id}` | detail: sessions, candidates, versions, exports |
| POST | `/{id}/train`, `/{id}/stop` | training control |
| POST | `/{id}/complete` `{sha}` | mark Complete → version |
| POST | `/{id}/improve` `{requirements}` | open next version |
| GET | `/{id}/versions/{n}/package` | download zip |
| POST | `/{id}/versions/{n}/exports` `{targetRepo, allowDowngrade}` | record a copy (after the helper reports success) |
| GET | `/targets` | UNITE apps that can take an R1 brain (from `unite_adoption.json`) |

## 5. Export package (`<behaviour>-v<N>.zip`)

```
<behaviour>-v<N>/
  policy.onnx            # from stpobrains, re-hashed against policy_sha256
  policy.json            # UNITE sidecar
  policy.training.json   # training card (R39)
  creature/              # docs/unite/creatures/unitree_r1_a5 (MJCF + meshes + contract)
  pocontract.json        # emitted contract (emit_contract.py)
  behaviour.json         # id, version, requirements, parentSha, stats, corner results, badges, approvedAt
  README.md              # how a UNITE app loads it (generated)
```
`latest.pt` is excluded (training state, not for apps). The helper's `package_install` writes to
`<TargetRepo>/unite_brains/<behaviour>/v<N>/` (same root as `brain_fetch`), never overwrites, and does not commit.

## 6. UI

The page budget (architecture.md) is respected. **No new tab**: the Brains tab's default view becomes **Behaviours**
`/global/behaviours`, absorbing the R1 skills backlog from `/global/brains` (the store list stays there).
- List: three status groups, badges, stats, filter by status.
- Detail drawer: requirements, Start/Stop/Continue, sessions, candidates with the 10-corner held/fell grid, **Watch**
  (opens `/global/unite/live?brain=<sha>&corner=<name>`), **Mark Complete**, **Improve**, versions, Download, Copy to app.
- `GlobalUniteLive` gains a corner preset dropdown (`UniteConditions.FromCorner`) and a `?corner=` query.

## 7. The UNITE contract: what "Complete" requires

The owner decides whether a behaviour is *good*. The contract decides whether it is *allowed*. Every check below must
pass before **Mark Complete** is enabled, and the drawer shows each one as a tick or a cross with its reason, so it is
never a mystery why the button is off. Rule numbers are [docs/unite/RULES.md](docs/unite/RULES.md).

| # | Requirement (plain words) | Rule | Checked by |
| --- | --- | --- | --- |
| U1 | Trained on the **R1's own contract**, from `docs/unite/creatures/unitree_r1_a5` | R1, R24 | card `creature` + contract hash |
| U2 | **Speaks the shared interface**: 131 observations in, 28 actions out, `interface_sha256` equal to the contract's | R6, R7, R11, R13 | `verify_policy.py` |
| U3 | **Plain brain file**: plain MLP, pinned opset, no normalisation inside | R9 | `verify_policy.py` |
| U4 | **Has its sidecar** (`policy.json`: hashes, opset, MuJoCo version, provenance) | R10 | `verify_policy.py --verify-sidecar` |
| U5 | **Brain matches the trainer**: ONNX vs trainer actions ≤ 1e-5 | R12 | sidecar `ort_vs_torch_max_abs_diff` |
| U6 | **Trained in the real-Earth envelope v2**: friction 0.3–1.5, payload −1/+3 kg, pushes 0.8 m/s, 8° slopes, 3 cm roughness, 0–25 ms latency, sensor noise | R35–R38 | card + `check_training.py` |
| U7 | **Has its training card and log** (`policy.training.json`, `train_log.csv`) | R39 | `verify_policy.py --require-card` |
| U8 | **Passes all 10 environment corners** (≥ 20 episodes each: ≤ 1 fall/min, ≤ 0.25 m/s velocity error, torque ≤ 90 % of limit, 0 joint-limit hits) | R40 | `unite_eval.py` |
| U9 | **Portable / cross-app**: tier `release` or `robot`, ≥ 10⁷ training steps, U8 passed, benchmark recorded | R41, R42 | `verify_policy.py --require-portable`, `check_cross_app.py --policy` |
| U10 | **Stored in the shared brain store** (hash-addressed, sidecar re-checked on publish) | R44 | `brains.py publish`, run by Mark Complete |
| U11 | **Has a plain-language run report** against the previous version | R45 | `run_report.py --before`, run by Mark Complete |

U1–U9 are read off the finished run's own files (slice 4, `CandidateEvaluator`): the sidecar `policy.json` exists only
when `verify_policy.py --check --write --require-card` passed, and carries the tier and the `portable` verdict with its
reasons; the card carries the parity number; `eval.json` the 10 environments. **U10 and U11 are done by Mark Complete,
not required before it** (decided 2026-12-01): only approved versions go to the shared store, and publishing updates the
git-tracked `brains.json`, which only the PC can commit. So Mark Complete needs the PC (helper or localhost).

**Not required for Complete, shown as the `robot-ready` badge:** R43 (tier `robot`, calibrated twin, sim-vs-real
< 5°, staged bring-up). Putting a version on the **physical R1** always goes through the robot app's own deploy path,
never by copying a file (R43). The export package is built so that path can take it.

A practical consequence: a short smoke run can never be marked Complete (it fails U8/U9). Training must reach the
release tier (≥ 10⁷ steps, about 3–4 h on the 8-vCPU cloud VM).

## 8. Owner decisions (2026-11-30)

- **D1 (both):** training runs on the **laptop** (app on localhost) *or* **Google Cloud**. A local run is published
  from the laptop (`brains.py publish` with the owner's `az login`). A cloud run is published by the web app when it
  ingests the finished run from Cloud Storage, so the site's identity gets *Storage Blob Data Contributor* on
  `stpobrains`. That grant is made by `scripts/ensure-azure-access.ps1` and needs the owner's go-ahead when slice 4 runs it.
- **D2 (yes):** `unite_skills.json` is retired once its four skills are seeded into the table. The table is the source of truth.
- **D3 (consolidate):** new tests are paid for by merging existing ones into data-driven tests, in each slice, until
  each tier is back under its AGENTS.md cap.

## 9. Risks

- Test caps (AGENTS.md) count test methods, and tests are already grouped: Unit 87/100, Integration 49/50 after
  slice 1. (docs/testing.md's 234/154 count cases, not methods.) Integration is full, so per D3 new checks go into
  existing grouped Facts.
- Write access to `stpobrains` from the public site (D1). It is limited to the owner-only ingest endpoint, and the
  hash-addressed store never overwrites.
- Cloud stop with a final sync depends on Spot preemption notice (~30 s). A hard preemption still loses ≤5 min.
- The physical R1 needs the `robot` tier. The badge shows it; Complete does not require it (owner's call per version).
