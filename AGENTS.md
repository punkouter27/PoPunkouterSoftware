# AGENTS.md — PoPunkouterSoftware

Independent Po Blazor Web App (.NET 10). Owns all its code; only `PoShared` Azure resources are shared.

Hosts all RL/MuJoCo work. **UNITE comes from this repo, and all UNITE training is done here.** **Only the Unreal apps and PoRobotTrain (the virtual and real Unitree R1) use UNITE; Unity apps do not** (nor do the other Po apps, which keep their own training). UNITE training runs only from `docs/unite/tools` (never in an app repo, `PoRobotTrain` included); apps just load the finished brain. `/global/queue` offers UNITE jobs only (`GlobalDataStore.UniteOnly`). UNITE work follows `docs/unite/docs/AGENTS-SECTION.md`.

## Docs
- [README.md](README.md): overview, live URL, local run, config.
- [docs/architecture.md](docs/architecture.md): architecture, decisions, Radzen `ppk-plain` pattern.
- [docs/testing.md](docs/testing.md): tiers and caps (Unit ≤100, Integration ≤50, E2E API ≤25, E2E UI ≤25).
- [docs/global-migration.md](docs/global-migration.md), [docs/gcp-training.md](docs/gcp-training.md): `/global` pages, Spot training.

## Build & Test
- Never `dotnet run`; use `pwsh ./scripts/run-dev.ps1` (stop it with `-Stop`) and check `/health/live` is `200`.
- Local gate: `pwsh ./scripts/verify.ps1` (format, ruff, Python, build with 0 warnings, conventions, Unit, Integration, E2E). UI audit: `pwsh ./scripts/audit-ui.ps1`.
- Every `@page` goes in `tests/routes.json`. Radzen controls take `AriaLabel=`, not `aria-label`.
- Never test against live (F1 quota). Live checks: ≤6 page loads, `/diag`, `X-Commit`.

## Rules
- `master` only. `git fetch origin && git rebase --autostash origin/master` before commit. Push only when asked (`pwsh ./scripts/sync.ps1`). Never `git stash`; keep work in progress in your scratchpad.
- One workflow: `.github/workflows/deploy.yml`. No `dotnet user-secrets` (use `appsettings*.json` or `kv-poshared2`).
- Shell: `.po-header` (title left, email right), `.po-version` `vYYMMDD` bottom-right, in-flow on phones. Radzen-only controls (read-only tables excepted), FluentValidation by type, no `alert()`/`confirm()`, nav hidden when signed out.
- Owner exceptions: Entra owner-only auth (`f1c45f3`, `3fb4b98`, `15fd1bb`, `5e3a052`) on `/azure`, `/users`, `/global` (`/` and `/diag` public; localhost exempt: `ad1797d`); local PC helper (`127.0.0.1:5050`); UNITE live player (`7424e1c`, `ed02827`).
- Iterate on changed tests; full suite before push. UI changes ship `SCREENSHOTS/YYMMDD-<name>.html` + `.png` via `scripts/screenshots.ps1`.
