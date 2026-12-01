# Todo — UNITE Behaviour Workshop (R1)

See [plan.md](plan.md). Nothing below starts until the gate is cleared.

## Gate
- [x] PRD approved (docs/prd.md, 2026-11-30)
- [x] SPEC.md approved (2026-11-30)
- [x] D1: both. Laptop runs publish from the PC; cloud runs are published by the site (needs Contributor on `stpobrains`, ask before granting)
- [x] D2: retire `unite_skills.json` after seeding
- [x] D3: consolidate tests toward the caps in every slice
- [x] Plan approved

## Slices
- [x] 1 Behaviour registry + read-only list (2026-11-30, SCREENSHOTS/261130-behaviours-list)
- [x] 2 Add / edit planned behaviour (2026-11-30, SCREENSHOTS/261130-behaviours-add-edit; detail drawer moved to slice 3, where it has sessions to show)
- [x] 3 Start / stop / continue training (2026-12-01, SCREENSHOTS/261201-behaviours-training; trainer stop/continue proven locally on the R1; a real cloud smoke run still to do, needs the owner's OK)
- [ ] 4 Candidate ingest + conformance
- [ ] 5 Watch with environment presets
- [ ] 6 Mark Complete + Improve (versions)
- [ ] 7 Package download
- [ ] 8 Copy to UNITE app + who-has-what
- [ ] 9 Docs + cleanup

## Test caps (D3): consolidate as we go
Counted as test methods (grouped Facts), after slice 3: Unit 87/100, Integration 48/50 (the two Azurite Facts merged). New checks go into
the existing grouped Facts; Integration has 2 method slots left.
- [ ] E2E UI: count against the 25 cap not yet checked
