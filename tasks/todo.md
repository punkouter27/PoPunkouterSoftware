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
- [ ] 2 Add / edit planned behaviour
- [ ] 3 Start / stop / continue training
- [ ] 4 Candidate ingest + conformance
- [ ] 5 Watch with environment presets
- [ ] 6 Mark Complete + Improve (versions)
- [ ] 7 Package download
- [ ] 8 Copy to UNITE app + who-has-what
- [ ] 9 Docs + cleanup

## Test caps (D3): consolidate as we go
Counted as test methods (grouped Facts), after slice 1: Unit 87/100, Integration 49/50 (full). New checks go into
the existing grouped Facts; Integration has no room for a new method without merging two.
- [ ] E2E UI: count against the 25 cap not yet checked
