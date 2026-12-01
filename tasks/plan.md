# Plan — UNITE Behaviour Workshop (R1)

Vertical slices for [SPEC.md](../SPEC.md). Each slice ships alone, leaves `master` green, and ends with the AGENTS.md
verification (format, ruff, Release build with 0 warnings, the changed tests, then the full suite before push) plus
`SCREENSHOTS/YYMMDD-<name>.html/.png` for UI changes. **Gate: no slice starts until the owner approves this plan and
answers SPEC §7 (D1, D2).**

| # | Slice | PRD | Blast radius |
| --- | --- | --- | --- |
| 1 | Behaviour registry + read-only list | B1 | New table, Shared DTOs, 1 GET endpoint, new view in Brains tab |
| 2 | Add / edit planned behaviour | B2, B3 | POST endpoint, validator, form |
| 3 | Start / stop / continue training | C1, C2 | `GcpTrainingService`, local helper, `run_job.sh` (VM) |
| 4 | Candidate ingest + conformance | C1, E2, rule 11 | VM end-of-run script, publish path (D1), candidate rows |
| 5 | Watch with environment presets | D1, D2, E2 | `GlobalUniteLive`, `UniteConditions`, detail drawer |
| 6 | Mark Complete + Improve (versions) | D3, D4 | `BehaviourWorkflow`, 2 POST endpoints |
| 7 | Package download | F1 | New zip builder, reads `stpobrains` + `docs/unite/creatures` |
| 8 | Copy to UNITE app + who-has-what | F2, F3 | Local helper `package_install`, export rows, targets list |
| 9 | Docs + cleanup | — | architecture.md, global-migration.md, retire `unite_skills.json` (D2) |

---

## Slice 1 — Behaviour registry + read-only list
- **Build:** `UniteBehaviours` table store (Infrastructure, `TablePartitions`-style key vocabulary), Shared DTOs, a
  one-time seed from `config/unite_skills.json` (4 R1 skills → `NotTrained` or `InProgress` if a brain exists),
  `GET /api/global/behaviours`, `/global/behaviours` view (three status groups, tier badges, stats) as the Brains tab default.
- **Acceptance:** owner sees R1 Stand as *In progress* (it has brains) and Walk / Head hold-centre / Footwork as *Not
  trained*; signed-out GET returns 401/redirect; page renders on phone width.
- **Tests:** Unit: seed mapping, status grouping. Integration (Azurite): store round-trip; endpoint requires owner.
  E2E UI: list renders three groups.
- **Verify:** run-dev, `/health/live` 200, sign in, open `/global/behaviours`, screenshot.

## Slice 2 — Add / edit planned behaviour
- **Build:** `POST /` and `PUT /{id}` (title, description, importance, requirements; creature fixed to R1),
  FluentValidation, Radzen form in a dialog, detail drawer (read-only sections for later slices).
- **Acceptance:** a new behaviour appears as *Not trained*; duplicate id, bad slug and importance outside 1–10 are
  refused with field messages; no `alert()`.
- **Tests:** Unit: validator cases. Integration: create → list contains it; duplicate → 409.

## Slice 3 — Start / stop / continue training
- **Build:** UNITE job template (SPEC §3) → `GcpTrainingService` / local helper; `TrainingSession` rows; `run_job.sh`
  traps TERM and syncs once before exit; Stop sends that, then deletes the VM; Continue passes `--resume-from`.
  Drawer: Start (cloud/PC, hours), Stop, Continue, running timer, session list.
- **Acceptance:** start refused while one runs (PRD rule 9); a stopped session records `lastCheckpointUri`; Continue's
  command line contains `--resume-from` that URI; cloud stays CPU-only (`gpu_enabled=false` respected).
- **Tests:** Unit: command builder (start/continue/improve variants), single-run rule. Integration: session rows.
  Manual: one 10-min `--smoke` cloud run, stop, continue (owner-approved spend ≈ $0.02).

## Slice 4 — Candidate ingest + conformance
- **Build:** end-of-run step on the VM/PC: `verify_policy.py`, `unite_eval.py` (10 corners), `check_cross_app.py
  --policy` → `ingest.json`; publish into `stpobrains` per **D1**; ingest job writes the `Candidate` row (badges,
  corner held/fell, stats, conformance). First candidate flips `NotTrained → InProgress`.
- **Acceptance:** a smoke run yields a candidate with a 10-cell held/fell grid; a policy with the wrong interface
  shows `uniteOk=false` with the reason.
- **Tests:** Unit: `ingest.json` → Candidate mapping (incl. missing corners, failed checks). Python: ruff + a
  fixture test for the ingest writer.

## Slice 5 — Watch with environment presets
- **Build:** the live player already offers the 10 corners (`UniteConditionsPanel`); add a `?corner=` deep link, and the
  drawer's Watch button per candidate/version and per corner cell.
- **Acceptance:** clicking the "push" cell opens the live player on that brain with push conditions applied; nominal by default.
- **Tests:** Unit: `UniteConditions.FromCorner` for each of the 10 corners. E2E UI: deep link selects brain + corner.

## Slice 6 — Mark Complete + Improve
- **Build:** `BehaviourWorkflow` (pure), `POST /{id}/complete`, `POST /{id}/improve`; version rows write-once.
- **Acceptance:** Complete on a conforming candidate creates v1 and status *Complete*; on a non-conforming one it is
  refused with the reason; Improve sets *In progress* with new requirements while v1 stays listed and exportable;
  v2 numbering follows; versions can't be edited.
- **Tests:** Unit: full state-machine table (every transition + every refusal). Integration: complete → improve → complete gives v1, v2.

## Slice 7 — Package download
- **Build:** zip builder (SPEC §5), `GET /{id}/versions/{n}/package`, Download button; records an `Export(kind=download)`.
- **Acceptance:** zip contains every listed file, `policy.onnx` hash equals the version's sha, no `latest.pt`; only Complete versions downloadable.
- **Tests:** Unit: manifest builder. Integration: zip contents with a fake brain store.

## Slice 8 — Copy to UNITE app + who-has-what
- **Build:** helper action `package_install` (dry run first, never overwrites, path-escape checks like `brain_fetch`),
  `GET /targets` from `unite_adoption.json` (R1-capable UNITE apps only), `POST …/exports`; drawer shows "PoX has vN".
- **Acceptance:** copy disabled with an explanation when the helper is offline; non-UNITE repos are not offered; a
  downgrade asks first; the record is written only after the helper reports ok.
- **Tests:** Python: `plan_package_install` refusals. Unit: downgrade rule. E2E UI: helper-offline state.

## Slice 9 — Docs + cleanup
- architecture.md (new table, page change), global-migration.md (Brains tab), README config keys; retire
  `unite_skills.json` per D2; move R1 backlog out of `/global/brains`.
