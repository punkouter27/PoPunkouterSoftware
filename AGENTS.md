# AGENTS.md — PoPunkouterSoftware

Independent .NET 10 Blazor Web App; shares only `PoShared` Azure resources. Hosts all RL/MuJoCo/UNITE work (`docs/training-rule.md`, `unite/docs/AGENTS-SECTION.md`); only Unreal apps and `PoRobotTrain` consume UNITE brains (`/global/home`, `/global/factory`).

## Hotspot Map
- UI pages: `src/PoPunkouterSoftware.Client/Features/{Portfolio,Azure,SignIns,Diag,Global/{Home,Training,Benchmarks,Playground}}/`
- 3D JS & tokens: `src/PoPunkouterSoftware.Client/wwwroot/{js/unite/,css/po-tokens.css,css/modern-ui.css}`
- UNITE API & cleanup: `src/PoPunkouterSoftware.Api/Features/Global/{TrainingWiper.cs,ModelImportEndpoints.cs,GlobalBehaviourEndpoints*.cs}`, `scripts/global/remove_model.py`
- Docs: `README.md`, `docs/{architecture,testing,gcp-training}.md`

## Fast Loop
- **Dev server (`http://localhost:8000`):** Never raw `dotnet run`; use `pwsh ./scripts/run-dev.ps1` (`-Stop` to stop, `/health/live` = `200`).
- **Inner loop:** Skip tests and `dotnet format` completely after code changes — edit and run `pwsh ./scripts/run-dev.ps1 -NoWatch` (or keep `dotnet watch` for Razor/CSS hot reload) to review changes.
- Never test against live (F1 quota; live checks ≤6 loads, `/diag`, `X-Commit`).

## Rules
- **UI-only UNITE CRUD (owner 2026-12-31):** Always create, modify, and delete UNITE models and behaviors strictly through the web UI (localhost `/global/*` and Azure site) to verify full UI parity—never mutate models/behaviors via ad-hoc CLI/file edits unless fixing the UI itself.
- **Act vs Ask:** Execute scoped bug fixes and UI tweaks directly; ask before deleting tracked data, changing contracts, or large refactors.
- `master` only; rebase with `--autostash` before commit; push only when asked (`pwsh ./scripts/sync.ps1`); never `git stash`. One workflow: `.github/workflows/deploy.yml`. No `dotnet user-secrets`.
- Shell: `.po-header`, `.po-version` `vYYMMDD`, every `@page` in `tests/routes.json`, Radzen-only (`AriaLabel=`/`aria-label=`), FluentValidation by type, no `alert()`/`confirm()`, no raw hex outside `po-tokens.css`. Entra owner-only auth on `/azure`, `/users`, `/global` (`/` and `/diag` public; localhost exempt).
- Run only tests related to changed code — never ALL tests. Always ask 3 follow-up questions. Answers >100 words must include a TL;DR ≤20 words.
