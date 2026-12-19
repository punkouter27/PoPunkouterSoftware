# Architecture — PoPunkouterSoftware

Architecture map and load-bearing decisions. Rules and commands live in [AGENTS.md](../AGENTS.md); test tiers and caps live in [testing.md](testing.md); GCP Spot training lives in [gcp-training.md](gcp-training.md).

## What this app is

A personal **Azure portfolio / ops dashboard** and **UNITE RL platform**: a .NET 10 Blazor Web App (ASP.NET Core minimal-API BFF + Interactive WebAssembly client).

Active routes (every `@page` must also be listed in `tests/routes.json`):
- **Public:** `/` (app stack matrix; owner also sees the Fleet health section at `/#fleet`), `/diag` (allow-listed system status), `/signin`, `/not-found`.
- **Owner-only:** `/azure` (ops dashboard), `/users` (cross-app sign-in roster), `/global/home` (UNITE model/behaviour workshop + 3D player + export), `/global/factory` (training queue, active runs, Colab/GCP compute backends, verdicts), `/global/benchmarks` (backend throughput & hardware benchmarks), `/playground` (interactive 3D sandbox).

Update this file in the same change whenever you cross an architectural boundary.

## Solution layout (vertical slices)

| Project | Role |
|---|---|
| [src/PoPunkouterSoftware.Api/](../src/PoPunkouterSoftware.Api/) | ASP.NET Core host + BFF + WASM host. Slices live under `Features/<Area>/` (`Auth`, `Config`, `Diag`, `Global`, `Portfolio`, `SignIns`, `Visits`), each exposing `Map<Area>Endpoints(this WebApplication)` from [Program.cs](../src/PoPunkouterSoftware.Api/Program.cs). Host-level plumbing lives in `Host/` (`PoPlatform.cs`, `SecurityHeaders.cs`, `MicrosoftAuthentication.cs`, `OwnerAccess.cs`, `RateLimits.cs`, `Observability.cs`). Flat `PoPunkouterSoftware.Api` namespace. |
| [src/PoPunkouterSoftware.Client/](../src/PoPunkouterSoftware.Client/) | Blazor WASM (Radzen, mobile-first). `wwwroot` lives **only** here. Organized by slice (`Features/Azure`, `Features/Diag`, `Features/Global`, `Features/Portfolio`, `Features/Shared`, `Features/SignIns`, `Layout/`, `Services/`). Flat `PoPunkouterSoftware.Client` namespace. |
| [src/PoPunkouterSoftware.Shared/](../src/PoPunkouterSoftware.Shared/) | DTOs, `DomainVocabulary.cs`, `Unite/*` shared rules, and `FluentValidation` validators (`IsTrimmable`, `IsAotCompatible`). |
| [src/PoPunkouterSoftware.Infrastructure/](../src/PoPunkouterSoftware.Infrastructure/) | Azure adapters (Table Storage, Blob Storage, ARM, AI Foundry, App Insights, GCP, pinger) and cross-slice helpers (`ReportFileCache`, `AttentionItemsBuilder`, `SecretMasking`, `GlobalDataStore`). Slices never reference each other. |

### Naming schema
- One type per file, named for the type (exceptions: `<Concern>Vocabulary.cs` and `<Concern>Models.cs`).
- Partial-class aspect files use `<Type>.<Aspect>.cs` naming the concern (`AzureReportService.Cost.cs`, `AzureDashboard.Presentation.cs`).
- Records crossing a Blazor component boundary get their own top-level file.
- Test files mirror the source file under test.

## Core data flows

### Portfolio, Azure ops (`/azure`), and Sign-ins (`/users`)
- **Stored report spine:** `AzureReportService.RunAsync` runs the subscription scan (ARM discovery, metrics, costs, resource-group anomalies, Resource Health, Advisor, 24h App Insights exception types, GitHub deploy correlation, content checks, NuGet/OSV packages, Azure Retail Prices, RDAP domains) and stores one gzipped `AzureReport` in Azure Table Storage (`AzureReportStore`, ~11 KB in `ReportGz`, 30-day history pruning) plus local fallback `App_Data/azure-full-report.json` (`ReportFileCache`). No endpoint queries Azure live on page load except `/api/signins`.
- **Two read contracts:** `GET /api/diag/summary` returns the compact `OpsSummary` (the only first-paint fetch for `/azure`); the full `AzureReport` loads lazily when the Advanced diagnostics drawer opens.
- **Async refresh:** `POST /api/diag/refresh` returns 202 and runs `ReportRefreshRunner` in the background, pushing progress over SignalR `/hubs/refresh`. An in-flight scan is joined, never rejected as a dead state.
- **Live sign-ins (`/api/signins`):** runs one Log Analytics query against the shared App Insights component (`SignInQueryService`), groups by email address (not `UserId`), masks emails/display names server-side (`SecretMasking.MaskEmail`), and attaches stored resource-group costs.
- **Fast degradation:** Table/Blob bootstrap probes time out after 10 s (`TableClientProvider.BootstrapTimeout`) with a 30 s cooldown; `wwwroot/data/apps.json` stays authoritative for `/` if Azure is unreachable.
- **Server-side cache off web root:** `App_Data/` is under `ContentRootPath`, never `wwwroot/`, so internal Azure inventory and `/global` snapshots are never served statically.
- **Public badges:** `GET /api/portfolio/badge/{id}.svg` is embedded by sibling Po repo READMEs and computes clean-day streaks without triggering auto-rescan.

### The GLOBAL snapshot & UNITE platform (`/global/*`, `/playground`)
```
scripts/global/build_global_data.py        (owner's PC crawl)
        │  fleet.json, rl_facts.json, unite.json, speed.json, queue.json,
        │  unite_gallery/gallery.json + WebP previews + runtime/<id>.gen.js
        ▼
src/PoPunkouterSoftware.Api/App_Data/global/     (under ContentRootPath, never static)
        │  GlobalDataStore (timestamp-cached, snake_case crawler JSON -> camelCase wire DTOs)
        ▼
/api/global/*   (RequireAuthorization; localhost exempt in Development with X-Management-Request)
        ▼
PortfolioApiClient   (session-cached per path; Invalidated on mutations)
        ▼
Client/Features/Global/*  (/global/home, /global/factory, /global/benchmarks, /playground)
```

- **Two JSON contexts:** `GlobalCrawlerJsonContext` (`snake_case`, files written by Python crawlers) and `GlobalJsonContext` (`camelCase`, wire API) keep AOT/trimming reflection-free. `GlobalDataStore.Normalize` fills null sections once.
- **Where UNITE state lives:**

| Data | Home | Notes |
| --- | --- | --- |
| Behaviours, sessions, candidates, versions, AI skills | Table `UniteBehaviours` (`stpopunkoutersoftware2`) | ETag-checked, shared by PC and Azure; never Azurite |
| Activity events | Table `UniteEvents` | Recorded by `UniteHistoryService` |
| Published brains & model snapshots | Blob `stpobrains/brains/<creature>/<sha>/`, `_index/brains.json` | Content-addressed, never committed to git (UNITE R44). `unite/brains.json` is the committed brain-store index snapshot; `App_Data/global/brains.json` is the enriched crawler projection read by `/api/global/*` |
| Repo creatures | Git `unite/creatures/<id>/` | Contract hashes pin every brain; visual STLs excluded from publish when `skin.glb` exists |
| Cloud creatures | Blob `stpobrains/creatures/<id>/` | Built by `ca-unite-tools`, overlaid by `UniteCloudCreatures` |
| Playground bundle | Blob `playground` (`stpopunkoutersoftware2`) | Auto-updated on Mark Complete; disk fallback in tests |
| Local / cloud training runs | `unite/behaviour_runs/`, `unite/cloud_runs/`, GCS bucket | Git-ignored scratch/cache; pruned by `scripts/audit/prune_audit.py` |

- **UNITE tools service (`ca-unite-tools`):** Azure Container App (Consumption, scales to zero) running `scripts/unite-tools-service/` (MuJoCo + PyTorch + ONNX Runtime). Handles cloud model previews/builds, reward plug-in smoke tests, Mark Complete publishing (`brains.py publish`), and cloud model deletion. Authenticated via `X-Unite-Key`.
- **Browser 3D live player:** `wwwroot/js/unite/unite-sim.js` reimplements `RealEarthEnv.step` at `dr_scale = 0`. `unite-worker.js` runs MuJoCo WASM 4.1.0 + `onnxruntime-web` inside a dedicated worker (only `/js/unite/unite-worker.js` carries `'unsafe-eval'` in CSP so the page CSP stays strict). `unite-live.js` renders three.js + `skin.glb` via `GLTFLoader`. `UniteConditionsPanel` drives the 10 real-Earth eval corners.
- **Training targets & Factory:** Behaviours train on Laptop (`BehaviourLaptopTrainer`), Google Colab Pro+ GPU (`scripts/gcp/colab_cli_bridge.py`), or Google Cloud Spot CPU (`GcpTrainingService` / `scripts/gcp/gcp_queue.py`). `/global/factory` renders `TrainingQueueGrid` (drag/reorder/hold via `priorities.json` + `FactoryCheckRunner`), active runs, and the shared `ComputeBackendsBar` (also used on `/global/benchmarks`).
- **Mark Complete (U1–U11):** `CandidateEvaluator` verifies contract hashes, ONNX/sidecar parity, real-Earth envelope training, and 10-corner eval (`eval.json`). Mark Complete publishes to `stpobrains` and copies to the Playground blob.
- **AI reward plug-ins:** Adding a behaviour on `/global/home` generates a reward plug-in via Azure AI Foundry (`RateLimits.AiRewrite`, 20/h), validates AST safety + 20-step MuJoCo smoke test, and saves it in `UniteBehaviours`.

## Scripts (`wwwroot/js`)

All scripts are external files (CSP forbids inline `<script>`):
- `helpers.js` — topbar scroll state, clipboard, file download, `appRevealFocus`, and `appRepairRadzenA11y` (`MutationObserver` that adds `aria-hidden` to Radzen `<i class="rzi">` ligatures and repairs chart legend `aria-disabled`).
- `app-boot.js`, `blazor-hooks.js` — pre-Blazor splash dismissal, nav progress bar, enhanced navigation callbacks.
- `command-palette.js` — `Ctrl+K` / `Cmd+K` navigation, developer window, app launcher, and Rescan trigger.
- `po-devwindow.js`, `po-dev.js` — developer diagnostics window (`/po-dev.html`).
- `visit.js` — daily anonymous visit ping (`POST /api/visit`).
- `unite/mesh-upload.js`, `unite/unite-sim.js`, `unite/unite-worker.js`, `unite/unite-live.js`, `unite/unite-preview.js`, `unite/unite-gantry-stand.js`, `unite/unite-playground.js`, `unite/unite-playground-terrain.js`, `unite/unite-playground-worker.js` — direct mesh upload, model preview, gantry stand view, browser MuJoCo 3D player, and the interactive Playground sandbox.

## UI & Radzen conventions

- **Po design tokens (`po-tokens.css` + `modern-ui.css`):** Radzen CSS loads first in `App.razor`, then `po-tokens.css`, then `modern-ui.css`. All colors use CSS custom properties (0 raw hex literals outside `po-tokens.css`, enforced by `check-conventions.ps1`). Theme follows device `prefers-color-scheme` only; compact density (`--app-density: 0.82`) and fluid type steps (`--app-step--2`..`--app-step-5`) are fixed.
- **Radzen `ppk-plain` pattern:** Use Radzen controls everywhere (never raw `<button>`/`<input>`). When a button should render as a custom chip, segmented tab, close icon, or inline link-style button without Radzen's filled/outlined chrome, pass `ButtonStyle="ButtonStyle.Base" Variant="Variant.Flat" class="ppk-plain <custom-class>"`. `.rz-button.rz-base.ppk-plain` in `modern-ui.css` strips theme chrome back to a bare focusable button while preserving keyboard focus rings (`.rz-button.ppk-plain:focus-visible`) and Radzen accessibility repairs. See `FilterChip.razor` for the canonical wrapper.
- **Radzen accessibility:** `AriaLabel=` on `RadzenCheckBox`/`RadzenProgressBar`, `aria-label=` on `RadzenButton`/`RadzenDropDown`/`RadzenTextBox` (enforced by `SourceConventionsTests`). Hints use `AppHint.razor` (Radzen `TooltipService`), never native `title`. Drawers use `AppDrawer.razor` (`DialogService.OpenSideAsync`).
- **`<RadzenComponents @rendermode="InteractiveWebAssembly" />` in `MainLayout`:** Must keep its own interactive render mode so WASM `NotificationService`/`DialogService`/`TooltipService` outlets listen inside the static SSR layout.
- **Projection components & hot signals:** Pure display components (`PortfolioStackTable`, `AzureUptimeHeatmap`, `AzureCostForecast`, `AzureWhatChanged`, `AzurePriorityQueue`, `AzureResourceExplorer`, `MetricBars`) guard `ShouldRender()` by reference identity and hold no internal mutable state. Hot SignalR progress updates call `AzureRefreshProgress.Update()` directly instead of re-rendering `AzureDashboard`.

## Cross-cutting decisions

- **Auth & management gate:** Microsoft Entra OIDC (code + PKCE, HttpOnly cookie) restricted to `MicrosoftAuth:OwnerEmail` (`Host/OwnerAccess.cs`). Development loopback requests bypass sign-in for `/global` (`FakeAuthHandler.CanUseLocalFleet`), while mutations still require `.RequireManagementActions()` / `RequireSameOrigin()` (`X-Management-Request: 1`, no CORS).
- **Diagnostics (`/diag`, `/api/diag`, `/health`, `/health/live`):** `/diag` is a WASM page fed solely by the allow-listed `GET /api/diag` (fixed text, statuses, latencies; zero config/URIs/paths). `DiagSnapshotCache` caches real dependency probes + health checks for 60 s. `/openapi/v1.json` and `/scalar/v1` are mapped outside Production only.
- **404 handling:** `UseStatusCodePagesWithReExecute("/not-found", "?statusCode={0}")` serves the Blazor chrome with a real HTTP 404; `/api/{**rest}` answers JSON 404. Never replace with a catch-all `@page "/{*path}"` (which returns 200).
- **Security & rate limits:** `Host/SecurityHeaders.cs` sets strict CSP (`script-src 'self' 'wasm-unsafe-eval'`), CORP, and `X-Permitted-Cross-Domain-Policies`; `web.config` strips `X-Powered-By`. Global rate limits cap `/api/signins` (30/min) and AI skill generation (20/h). `/api/diag/report` masks subscription IDs on serialized JSON (`SecretMasking.MaskSubscriptionIds`).
- **Central Package Management:** All versions live in `Directory.Packages.props`, including transitive CVE pins (`Microsoft.OpenApi`, `Microsoft.AspNetCore.SignalR.Common`, `Microsoft.Bcl.Cryptography`, `Microsoft.Extensions.Validation`).
- **Alerts & AI narrator:** `AlertNotifier` sends ntfy alerts only on state crossings. `AiTriageService` uses Azure AI Foundry (`StatusNarrator:*`, deliberately not named `AzureAi` to avoid colliding with shared vault secrets) with rule-based fallback.
- **Telemetry & build stamp:** Serilog (`writeToProviders: true` for Azure Monitor OTel, 10% trace sampling, file rolling limits). `Directory.Build.props` computes `BuildVersion` (`vYYMMDD` UTC commit date) shown in `.po-version` and `/health/live`.

## Things that will bite you

- **Client JSON is source-generated (`AppJsonContext.cs`):** `PublishTrimmed` + `EnableTrimAnalyzer` fail the build on reflection JSON.
- **Icon font is a GSUB-pruned subset:** Add new Material Symbols names to `APP_ICONS` in `scripts/build_icon_font_subset.py` and rebuild `wwwroot/fonts/material-symbols-subset.woff2`, or icons render as literal words.
- **Scoped CSS and `::deep`:** Blazor scopes do not cross child components; keep `.page-root ::deep .child` consistent across base and `@media` rules so specificity matches. A global rule overriding a scoped page root needs an `html` prefix to win (0,2,1 vs 0,2,0).
- **Grid roots need `grid-template-columns: minmax(0, 1fr)`:** Bare `auto` tracks let wide children overflow silently without changing `scrollWidth`.
- **Dead private members fail the build:** `.editorconfig` elevates `IDE0051`/`IDE0052` to errors.
- **No service worker & no local Azurite:** Offline SW caching caused stale deploys and was removed. Local dev and Azure share `stpopunkoutersoftware2`; `TableClientProvider` refuses emulator endpoints; `Testing` skips Key Vault and restores `App_Data/azure-full-report.json` on dispose.
- **Resilience:** `github` and `azure-arm` HttpClients use standard resilience; health/probe/public-api clients deliberately do not so outages are reported honestly. Never mutate `DefaultRequestHeaders` on pooled named `HttpClient`s.
