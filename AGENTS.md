# AGENTS.md — PoPunkouterSoftware

This repo hosts all RL training and MuJoCo work. **Unreal apps use UNITE; non-Unreal apps do not** (they keep their own training). UNITE training runs from this repo's `docs/unite/tools`, never inside the app's own repo (including `PoRobotTrain`); apps only load the finished brain. The training queue (`/global/queue`) lists only UNITE training, and every job, local or cloud, runs from this repo; no app's own trainer is offered (`GlobalDataStore.UniteOnly`). For UNITE work, follow `docs/unite/docs/AGENTS-SECTION.md`.

Independent Po Blazor Web App (.NET 10). Owns all code; only `PoShared` Azure resources are shared.

## Architecture & Docs
- [README.md](README.md): overview, live URL, local run, config keys.
- [docs/architecture.md](docs/architecture.md): architecture map, decisions, Radzen `ppk-plain` pattern.
- [docs/testing.md](docs/testing.md): four test tiers and limits (Unit ≤100, Integration ≤50, E2E API ≤25, E2E UI ≤25).
- [docs/global-migration.md](docs/global-migration.md) & [docs/gcp-training.md](docs/gcp-training.md): `/global` fleet/RL pages and Spot training.

## Build, Run & Test
- **Never `dotnet run` directly** (stale DLL locks, wrong profile/port). Always use `pwsh ./scripts/run-dev.ps1` and verify `/health/live` returns `200`.
- Verify all tiers locally: `dotnet format PoPunkouterSoftware.slnx --verify-no-changes`, `uvx ruff check .`, `dotnet build PoPunkouterSoftware.slnx -c Release` (0 warnings, warnings are errors), `dotnet test tests/PoPunkouterSoftware.Unit -c Release --no-build`, `dotnet test tests/PoPunkouterSoftware.Integration -c Release --no-build` (Docker/Azurite), `pwsh ./scripts/run-e2eui.ps1 -Tiers E2EAPI,E2EUI`.
- **Never run tests against live** (App Service F1 quota). Live checks: ≤6 page loads + `/diag` + `X-Commit`.

## Standards & Owner Rules
- `master` only. Rebase (`git fetch origin && git rebase --autostash origin/master`) before commit/push. Never push unless asked (`git sync` stages all, commits with short casual message, pushes).
- Single workflow: `.github/workflows/deploy.yml`. No `dotnet user-secrets` (use `appsettings*.json` or `kv-poshared2`).
- Shell: `.po-header` (title left, email/sign-in right), `.po-version` (`vYYMMDD` from `BuildVersion`) bottom-right / in-flow on phones, Radzen-only controls (except read-only tables), FluentValidation by type, no `alert()`/`confirm()`, nav hidden when signed out.
- Owner exceptions: Microsoft Entra owner-only auth (`f1c45f3`, `3fb4b98`, `15fd1bb`, `5e3a052`) gates `/azure`, `/users`, `/global` while `/` and `/diag` stay public; local PC helper (`127.0.0.1:5050`); UNITE live player (`7424e1c`, `ed02827`).
- Run only changed tests while iterating; full suite before push. UI changes ship `SCREENSHOTS/YYMMDD-<name>.html` + `.png` via `scripts/screenshots.ps1`.
