# Cleanup, Security, and Optimization Audit Report (20 Items)

Automated safe-cleanup, security, and footprint guardrails live under `scripts/audit/` (`prune_audit.py`, `allowlist.json`, `test_audit.py`) and run on every `pwsh ./scripts/verify.ps1` and `.github/workflows/deploy.yml` build.

## A. Safe-Cleanup Guardrails, Model/Checkpoint & Asset Pruning (Items 1–6)
- **Dry-run manifest first:** `python scripts/audit/prune_audit.py --dry-run` generates a JSON candidate manifest without moving or deleting files.
- **Explicit allowlist:** `scripts/audit/allowlist.json` protects active local UNITE v3 runs (`docs/unite/behaviour_runs/worm4_crawl_v1`, `worm2_fix1`), the primary GPU Python environment (`scripts/global/.local/envs/robottrain`), active creatures (`unitree_r1_a5`, `worm`, `worm3`, etc.), canonical UNITE v3 tools (`docs/unite/tools/*.py`, `pyproject.toml`, `uv.lock`, `unite_colab_train.ipynb`), dynamic web assets, and transitive NuGet CVE pins (`Microsoft.OpenApi` 2.13.0, `Microsoft.AspNetCore.SignalR.Common` 10.0.15).
- **Archival quarantine:** All pruned items were relocated into `.quarantine/<timestamp>/` (git-ignored) with `rollback-manifest.json` SHA-256 inventories prior to permanent removal:
  - **2.54 GB quarantined** (`20261202-170155`): 4× 336 MB staged GCP tarballs (`scripts/gcp/runs/*/*.tar.gz`), legacy `docs/unite/tasks/{poraceunreal,poslapunreal,poboxunreal}` (including 13 committed `.pkl`/`.onnx` binaries and 312.8 MB of v4 `.pt` nightly runs), duplicate `docs/unite/tools/.venv` (743.5 MB), 57.4 MB unrotated API logs, 5 superseded smoke runs under `docs/unite/behaviour_runs/`, 16.4 MB tracked report GIFs (`docs/unite/reports/261202-r1-v21`), legacy HTML/v1 screenshots + phantom `worm5_turntable.gif`, stale history snapshots, and pytest/PID caches.
  - **29 low-value UI/helper/debug files quarantined** (`20261202-170350-ui-prune`).
- **Training catalogs pruned:** `scripts/gcp/cloud_jobs.json` and `App_Data/global/config/train_jobs.json` now hold UNITE v3 jobs only (10 non-UNITE jobs, 2 legacy `mujoco==4.0.0` jobs, and 4 zero-quota GPU jobs removed).

## B. Architecture, Naming Standardization & UI/UX Simplification (Items 7–11)
- **UI surface simplified:** Pruned 11 low-value/redundant `/global/*` pages (`GlobalIncubator`, `GlobalStandards`, `GlobalLessons`, `GlobalDisk`, `GlobalBriefing`, `GlobalSpeed`, `GlobalRunReports`, `GlobalUniteHistory`, `GlobalPc`, `GlobalQueue`, `GlobalVault` + companion `.razor.cs`/`.razor.css`), shrinking `GlobalTabs.razor` `More` bar from **16 chips → 7 chips** and folding UNITE version history into a collapsible section in `GlobalContract.razor`.
- **Debug & redundant helper chrome removed:** Retired `po-dev.html`/`po-dev.js`/`po-devwindow.js` (and removed the Production 404 workaround from `Program.cs`), retired `local_helper.py`/`LocalHelperBar`/`LocalHelperClient`, and gated `/azure?focus=` command-palette entries behind `isSignedIn()`.
- **Naming, CSS token ratchet & deduplication:** Zero raw CSS hex literals outside `po-tokens.css` (enforced by `scripts/check-conventions.ps1` and `scripts/audit/test_audit.py`), deduplicated same-origin validation in `ManagementActionFilter.cs`, and aligned UNITE v3 terminology across `README.md`, `BehaviourTrainingPlan.cs`, and `cloud_jobs.json`.

## C. Security Hardening (Items 12–16)
- **Shell & startup-script hardening:** `BehaviourLaptopTrainer.cs` uses UTF-16LE Base64 `-EncodedCommand` via `ArgumentList`; `LocalTrainingService.cs` uses `ArgumentList`; `TrainingPayloadBuilder.cs` quotes bash variables with `ShellQuote` and pins `uv 0.9.5` over `--proto '=https' --tlsv1.2` (matching `scripts/gcp/vm/bootstrap.sh`); `BehaviourTrainingPlan.cs` single-quotes GCS checkpoint URIs.
- **Least-privilege GCP Spot VM scopes:** Replaced broad `cloud-platform` with `devstorage.read_write`, `compute`, and `logging.write` in `TrainingPayloadBuilder.cs` and `gcp_queue.py`.
- **Host, proxy, rate-limit & upload hardening:** Added `UseForwardedHeaders()` (`ForwardLimit = 1`) in `Program.cs`, explicit `AllowedHosts` in `appsettings.Production.json`, per-IP rate limiting on `Visits` and `PublicRead` (`/api/diag`, `/api/portfolio`), `HubRateLimitFilter` on SignalR `/hubs/refresh`, GLB/FBX magic-header validation + `finally` temp-folder cleanup in `ModelImporter.cs`.
- **CSP, headers & fail-closed defaults:** Removed `http://127.0.0.1:5050` from Production CSP `connect-src` (strict `'self'`), added `Cross-Origin-Resource-Policy: same-origin` and `X-Permitted-Cross-Domain-Policies: none` in `SecurityHeaders.cs`, flipped base `appsettings.json` `FeatureFlags:EnableManagementActions` to `false` (enabled only in `Development`/`Test`), and scoped `infra/main.bicep` `storageLifecycle` to `prefixMatch: ['reports/']` to protect `app-screenshots/`.

## D. Build, CI/CD & Runtime Footprint Optimization (Items 17–20)
- **Publish & tarball footprint:** `PoPunkouterSoftware.Api.csproj` excludes `docs/unite/creatures/**/import/**` from publish; `scripts/gcp/cloud_jobs.json` excludes `docs/unite/{tasks,reports,runs,cloud_runs,behaviour_runs}`, `scripts/global/.local`, `scripts/gcp/runs`, and `.quarantine`, backed by a `25 MB` tarball ceiling in `gcp_queue.py` (cutting staging tarballs from 336 MB → < 5 MB).
- **CI/CD & local parity:** `.github/workflows/deploy.yml` ignores `docs/unite/tasks/**` and `docs/unite/reports/**`, runs `scripts/audit/test_audit.py` + `prune_audit.py --check`, enforces a `35 MB` `publish/wwwroot/_framework` WASM budget, and aligns Ruff (`0.17.6`) with `scripts/verify.ps1`.
- **Runtime footprint:** Added immutable 1-year `Cache-Control` for `/fonts/`, `/lib/unite/`, and `/_content/Radzen.Blazor/`, capped Serilog file logs (`fileSizeLimitBytes: 10 MB`, `rollOnFileSizeLimit: true`, `retainedFileCountLimit: 7`), and lowered App Service F1 `ThreadPool` floor defaults from `100` → `32`.

## E. Second-Pass Cleanup & Runtime Optimization (2026-12-04)
- **Checkpoints & dead files pruned:** Removed `10.55 MB` of git-tracked `.pt`/`.onnx` run checkpoints in `docs/unite/runs/` (added to `.gitignore` and `prune_audit.py`), deleted orphaned `GlobalFleetTrend.razor`, removed dead `makeArenaFloorTexture` export in `unite-render-fx.js`, removed superseded `docs/snapshot-storage-plan.md`, cleaned `__pycache__`, and stripped stale `/po-dev.html` and `127.0.0.1:5050` notes from `README.md` / `AGENTS.md`.
- **UI simplification & modular structure:** Split `UniteLivePlayer.razor` into `.razor` + `.razor.cs` with an opt-in **Lab tools** toggle (clean default Step 5 watch view), deduplicated trim-safe JSON writers into `PoPunkouterSoftware.Shared/JsonWriteHelpers.cs`, and organized `Features/Global/` into `Player/` and `Components/` subdirectories.
- **Payload, memory & CI optimization:** Lazy-loaded `terrain-v1.bin` (`1.22 MB`) in `unite-worker.js` only when rough terrain or stairs are requested, downsampled `FlightRecorder` to 20 Hz (`600` frames max, ~75% RAM reduction), enabled HTTPS response compression for `model/gltf-binary` and `application/octet-stream`, cached `scripts/unite-live/node_modules` in `.github/workflows/deploy.yml`, and made `GlobalStationPagesTests.Fleet_ReadsTheCiRunFieldsGhWritesInCamelCase` resilient to offline `fleet.json` crawls.

## F. Third-Pass Cleanup & Optimization Audit (20 Items, 2026-12-05)
- **Disk, Checkpoints & Unused Assets (Items 1–5 — 3.51 GB reclaimed):**
  1. Purged stale 2026-12-02 `.quarantine/` archive (`2,568.11 MB`).
  2. Removed duplicate `docs/unite/tools/.venv` (`744.16 MB`).
  3. Pruned 25 superseded and orphan-creature local runs (`grandma_*`, `worm_crawl_v3`, `r1_arm_wave_20261205_*`, `r1_arm_wave_v1..v9`, `r1_stand_20261203_*`, `r1_stand_v3`/`v4`, `worm3_crawl_20261205_170227`/`171645`; `169.34 MB`), retaining only the 6 active/published runs (`r1_arm_wave_v10`, `r1_leg_swing_v1`, `r1_supine_leg_cycle_v1`, `r1_stand_v5`, `r1_walk_v3`, `worm3_crawl_20261205_172717`).
  4. Removed 4 staged GCP tarballs (`87.50 MB`) and 4 orphan-creature GCP run folders (`worm2_m5_cloud`, `worm5_crawl_cloud`, `unite_worm*`; `12.22 MB`).
  5. Removed stale API logs (`10.33 MB`), unused `.pytest_cache/`, and superseded tracked `SCREENSHOTS/261204-*` review captures (`9.99 MB`).
- **Dead Code, Orphaned Slices & Unused Packages (Items 6–10):**
  6. Removed 6 zero-caller WASM client methods from `PortfolioApiClient.Global.cs` (`GetGlobalVaultAsync`, `GetGlobalLessonsAsync`, `GetGlobalBriefingAsync`, `GetGlobalQueueAsync`, `GetGlobalStandardsAsync`, `GetGlobalRunReportsAsync`).
  7. Retired the dead `GlobalBriefing` vertical slice (`/api/global/briefing`, `LoadBriefing()`, `SlugOf`, `Truncate`, `GlobalBriefingModels.cs`, `GlobalBriefing*` DTOs/JSON context entries, and unit/integration tests).
  8. Retired the dead `GlobalStandards` vertical slice (`/api/global/standards`, `LoadStandards()`, `GlobalStandards*` DTOs, `App_Data/global/standards.json`, and `build_standards()` in `build_global_data.py`).
  9. Removed orphaned `TrendPoint.cs`, retired `LocalHelperRequest`/`LocalHelperResult` DTOs, dead `scripts/global/vault_import.py`, and superseded `docs/unite/prompts/CODECONSISTANT-v5.md`.
  10. Eliminated all Azurite tooling/packages/code (`docker-compose.yml`, `Testcontainers`/`Testcontainers.Azurite`, `AzuriteWebAppTests.cs`, `DockerFactAttribute.cs`, `start-azurite` task) and enforced cloud-only Azure Table Storage across `TableClientProvider`, `UniteBehaviourStore`, and `AppScreenshotStore`.
- **UI/UX Simplification, Accessibility & Dead CSS (Items 11–15):**
  11. Fixed Step 5 legacy `/global/unite/live` redirect in `GlobalResults.razor` using shared `UniteStepper.LegacyViewPath` so bare visits without `?run=` redirect cleanly to Step 4.
  12. Fixed WCAG 2.1 AA `label-content-name-mismatch` on `GlobalExport.razor`'s `Adopt & Export` button.
  13. Bridged Radzen `--rz-secondary`, `--rz-on-secondary`, and `--rz-input-placeholder-color` tokens in `po-tokens.css` to clear WCAG `color-contrast` violations across `/global/{export,results,training}`.
  14. Removed dead `/global/disk` comment and redundant raw `button.corner` selectors from `global.css`.
  15. Removed `CLAUDE.md` and enforced `AGENTS.md` (<300 words) + absent `CLAUDE.md` + Python test cap (≤100) in `scripts/check-conventions.ps1`.
- **Modular Boundaries, Deduplication & Automated Guardrails (Items 16–20):**
  16. Deduplicated sandboxed HTML report CSP/cache header wiring in `GlobalEndpoints.cs` via `ServeSandboxedReport(...)`.
  17. Added live `/diag` probes for `uniteBrains`, `uniteBehaviours`, and `gcpTraining` in `ExternalServiceProbes.cs` (17/17 checks verified healthy).
  18. Added automated Radzen-only Razor control enforcement (`RazorPagesUseRadzenControlsOnly`) in `SourceConventionsTests.cs`.
  19. Updated `scripts/audit/allowlist.json` (protecting all 6 active runs + `worm3`), tightened `scripts/audit/prune_audit.py` (`SCREENSHOTS/261204-*`, `scripts/gcp/runs/*worm*`), and expanded `.github/workflows/deploy.yml` `paths-ignore` to include `docs/global-standards/**`.
  20. Verified zero warnings, zero dead tracked candidates (`prune_audit.py --check`), all test caps enforced, and live local E2E/Playwright green.
