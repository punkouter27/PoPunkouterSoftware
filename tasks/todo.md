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
- [x] 3 Start / stop / continue training (2026-12-01, SCREENSHOTS/261201-behaviours-training; trainer stop/continue proven locally on the R1; cloud smoke run done 2026-12-01: stop at iter 417, continue resumed at 417 and stopped at 594)
- [x] 4 Candidate ingest + conformance (2026-12-01: U1-U9 from the run's sidecar/card/eval, tested on a real R1 smoke run; U10/U11 moved into Mark Complete, see SPEC §7. Not yet seen on a real finished run: none exists until a full 10M-step run completes)
- [x] 5 Watch with environment presets (2026-12-01, SCREENSHOTS/261201-behaviours-watch: a laptop result played in the live player with the push environment)
- [ ] 6 Mark Complete + Improve (versions)
- [ ] 7 Package download
- [ ] 8 Copy to UNITE app + who-has-what
- [ ] 9 Docs + cleanup

## Test caps (D3): consolidate as we go
Counted as test methods (grouped Facts), after slice 3: Unit 87/100, Integration 48/50 (the two Azurite Facts merged). New checks go into
the existing grouped Facts; Integration has 2 method slots left.
- [ ] E2E UI: count against the 25 cap not yet checked
