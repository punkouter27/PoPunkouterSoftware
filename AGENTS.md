# AGENTS.md — PoPunkouterSoftware

Independent Po Blazor Web App (.NET 10); owns all code, shares only `PoShared` Azure resources. Hosts all RL/MuJoCo work: **Unreal apps use UNITE; non-Unreal apps keep their own training**. UNITE training runs from `docs/unite/tools` (never inside an app's repo); `/global/queue` lists UNITE jobs only (`GlobalDataStore.UniteOnly`). Follow `docs/unite/docs/AGENTS-SECTION.md` for UNITE work.

## Docs
- [README.md](README.md): overview, live URL, local run, config.
- [docs/architecture.md](docs/architecture.md): architecture map, Radzen `ppk-plain` pattern.
- [docs/testing.md](docs/testing.md): four test tiers (Unit ≤100, Integration ≤50, E2E API ≤25, E2E UI ≤25).
- [docs/global-migration.md](docs/global-migration.md) & [docs/gcp-training.md](docs/gcp-training.md): `/global` pages and Spot training.

## Build, Run & Test
- **Never `dotnet run` directly**; use `pwsh ./scripts/run-dev.ps1` and verify `/health/live` returns `200`.
- Local verification: `dotnet format PoPunkouterSoftware.slnx --verify-no-changes`, `uvx ruff check .`, `dotnet build PoPunkouterSoftware.slnx -c Release` (0 warnings), `dotnet test tests/PoPunkouterSoftware.Unit -c Release --no-build`, `dotnet test tests/PoPunkouterSoftware.Integration -c Release --no-build` (Docker/Azurite), `pwsh ./scripts/run-e2eui.ps1 -Tiers E2EAPI,E2EUI`.
- **Never run tests against live** (F1 quota). Live checks: ≤6 page loads + `/diag` + `X-Commit`.

## Standards & Owner Exceptions
- `master` only. Rebase (`git fetch origin && git rebase --autostash origin/master`) before commit/push; never push unless asked.
- Single workflow: `.github/workflows/deploy.yml`. No `dotnet user-secrets` (use `appsettings*.json` or `kv-poshared2`).
- Shell: `.po-header`, `.po-version` (`vYYMMDD` bottom-right / in-flow on phones), Radzen-only controls (except read-only tables), FluentValidation by type, no `alert()`/`confirm()`, nav hidden when signed out.
- Owner exceptions: Entra owner-only auth (`f1c45f3`, `3fb4b98`, `15fd1bb`, `5e3a052`) on `/azure`, `/users`, `/global` (localhost exempt: `ad1797d`); local PC helper (`127.0.0.1:5050`); UNITE live player (`7424e1c`, `ed02827`).
- Run changed tests while iterating; full suite before push. UI changes ship `SCREENSHOTS/YYMMDD-<name>.html` + `.png` via `scripts/screenshots.ps1`.
