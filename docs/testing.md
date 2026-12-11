# Testing — PoPunkouterSoftware

Four .NET projects (plus Python `unittest` suites). Each tier has a **cap**: Python ≤100, Unit ≤100, Integration ≤50, E2E API ≤25, E2E UI ≤25,
enforced by `scripts/check-conventions.ps1` (part of `verify.ps1`). Stay under it by widening an existing test's assertions
rather than adding a near-duplicate method (the tiers that had to be cut back were full of one-assertion Facts that each
re-fetched the same document).

| Tier | Project | Cap | Runs in CI | Needs | Without it |
| --- | --- | --- | --- | --- | --- |
| Python | `scripts/{global,gcp,audit}`, `docs/unite/tools` | 100 | yes | Python 3 | — |
| Unit | `tests/PoPunkouterSoftware.Unit` | 100 | yes | nothing | — |
| Integration | `tests/PoPunkouterSoftware.Integration` | 50 | yes | nothing (no Azurite) | — |
| E2E API | `tests/PoPunkouterSoftware.E2EAPI` | 25 | no | an app at `BASE_URL` (default http://localhost:8000) | every test skips with "No app is answering at …" |
| E2E UI | `tests/PoPunkouterSoftware.E2EUI` | 25 | no | an app at `BASE_URL` with a stored Azure scan + Playwright Chromium | every test skips with the reason |

```powershell
pwsh ./scripts/verify.ps1            # the whole gate: format, ruff, Python, build, conventions, Unit, Integration, E2E
pwsh ./scripts/verify.ps1 -SkipE2E   # what CI runs
pwsh ./scripts/run-e2eui.ps1 -Tiers E2EAPI,E2EUI   # E2E only: Release publish on a free port, local scan or the anonymised fixture
pwsh ./scripts/run-e2eui.ps1 -UseFixture           # prove a fresh clone works (tests/fixtures/azure-full-report.json)
pwsh tests/PoPunkouterSoftware.E2EUI/bin/Release/net10.0/playwright.ps1 install chromium   # once
$env:HEADED=1; pwsh ./scripts/run-e2eui.ps1        # watch it
pwsh ./scripts/audit-ui.ps1                        # every route in tests/routes.json, 1280 + 390 px, axe, GPU, screenshots
```

Grouped tests (`_Group01`…) run their checks as named steps: a failure reads `[step <name>] <message>` (`tests/Shared/Step.cs`).
The fixture scan is regenerated with `python scripts/make_scan_fixture.py`; it refuses to write if any identifying value survives.

A tier that "passes" in a second skipped: read the skip reason.

- **Unit** — strictly no I/O (HTTP stubs, in-memory). DTO-mapping tests live in Integration, never here.
- **Integration** — `WebApplicationFactory` boots the real entry point; collections run sequentially
  (`AssemblyInfo.cs`) because concurrent boots race. `TestWebApp` seeds its own report cache into `App_Data`
  and **displaces** any developer report already there (restored on dispose), so the tier never runs against a
  local report. Local emulator / Azurite endpoints are unconditionally refused by `TableClientProvider`.
  `ProductionBootTests` boots under `Production` with every external dependency
  blanked — the only coverage of that environment's pipeline — and asserts `/api/diag` leaks nothing.
- **E2E API** — plain `HttpClient` against a live host; every assertion holds against both a fresh localhost
  instance and production, so `BASE_URL=https://app-popunkoutersoftware2.azurewebsites.net` is a post-deploy
  smoke. Gated by `[LiveAppFact]` / `[LiveAppTheory]` (`LiveAppFactAttribute.cs`).
- **E2E UI** — Playwright, every test at mobile portrait (390×844) and desktop (1440×1000). Runs **axe-core**
  (WCAG 2.1 A/AA) over all five pages at both viewports and fails on serious/critical only; the same pass
  asserts the `vYYMMDD` stamp sits in the lower-right corner. It waits for `appRepairRadzenA11y` first, or it
  reports icon ligatures in names. Measure rendered boxes, not `scrollWidth`, for overflow checks (see
  "Things that will bite you" in [architecture.md](architecture.md)). Full runs on the shared machine hold the
  engine lock.
- **UNITE twins** (`UniteTwinWorkflowTests`, 2 of the 25, opt-in, `pwsh ./scripts/e2e-unite-twins.ps1 -Local | -Azure`) — the
  one end-to-end test of the whole UNITE workflow, on the Unitree R1 (the only model: it is never created or deleted).
  It adds a behaviour "E2E TEST twin <host>" (arm_wave), Quick-test trains it, watches it in 3D, Marks Complete (which adds
  it to The Playground), follows 4. Ship's link there and checks the R1 loads and steps, then cleans up. The R1 holds the
  owner's real behaviours and brains, so every name carries `e2e_test` and cleanup is by exact name only (the Playground
  copy, then that one behaviour with its runs and brain): never a model delete or a wipe. `-Local` starts the dev server in the
  hermetic sandbox (`UNITE_SANDBOX=1`, no Azure writes) and trains on this PC with the Python in
  `scripts/global/.local/envs/robottrain`; `-Azure` runs on the live site and trains on Google Cloud (one Quick-test Spot
  run, 3 page loads, a sign-in saved by `-Login`, `az login` to remove the published brain at the end).
