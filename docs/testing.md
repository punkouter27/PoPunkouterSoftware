# Testing — PoPunkouterSoftware

Four projects, one per tier. Each tier has a **cap** (AGENTS.md): Unit ≤100, Integration ≤50, E2E API ≤25, E2E UI ≤25,
enforced by `scripts/check-conventions.ps1` (part of `verify.ps1`). Stay under it by widening an existing test's assertions
rather than adding a near-duplicate method (the tiers that had to be cut back were full of one-assertion Facts that each
re-fetched the same document). The counts below are a snapshot (2026-12-02), not targets.

| Tier | Project | Cap | Tests | Runs in CI | Needs | Without it |
| --- | --- | --- | --- | --- | --- | --- |
| Unit | `tests/PoPunkouterSoftware.Unit` | 100 | 93 | yes | nothing | — |
| Integration | `tests/PoPunkouterSoftware.Integration` | 50 | 48 | yes | Docker for the Testcontainers Azurite tests | those skip with "Docker is not running…"; the rest run |
| E2E API | `tests/PoPunkouterSoftware.E2EAPI` | 25 | 22 | no | an app at `BASE_URL` (default http://localhost:8000) | every test skips with "No app is answering at …" |
| E2E UI | `tests/PoPunkouterSoftware.E2EUI` | 25 | 21 | no | an app at `BASE_URL` with a stored Azure scan + Playwright Chromium | every test skips with the reason |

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
The fixture scan is regenerated with `python scripts/make-scan-fixture.py`; it refuses to write if any identifying value survives.

A tier that "passes" in a second skipped: read the skip reason.

- **Unit** — strictly no I/O (HTTP stubs, in-memory). DTO-mapping tests live in Integration, never here.
- **Integration** — `WebApplicationFactory` boots the real entry point; collections run sequentially
  (`AssemblyInfo.cs`) because concurrent boots race. `TestWebApp` seeds its own report cache into `App_Data`
  and **displaces** any developer report already there (restored on dispose), so the tier never runs against a
  local report. The Azurite tests (`AzureReportStoreAzuriteTests`, `AzureReportStoreHistoryTests`,
  `AzuriteWebAppTests`) start a throwaway Azurite through Testcontainers and are `[DockerFact]`s
  (`DockerFactAttribute.cs`). `ProductionBootTests` boots under `Production` with every external dependency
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
