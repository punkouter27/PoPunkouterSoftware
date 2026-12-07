# GLOBAL → PoPunkouterSoftware

The `_CODEMATT/global` folder was a non-repo hub beside every Po app: it crawled the fleet, generated static HTML
pages and held the UNITE creature prefabs. This app took that over (owner approval and sign-in boundary
2026-11-27); the folder was deleted on 2026-11-28 after a file-by-file check (backup:
`_CODEMATT/GLOBAL-archive-20261128.zip`, 301 files).

## What lives where now

| GLOBAL thing | Now |
| --- | --- |
| `UNITE/` (rules, contract schema, prefabs, tools) | [`docs/unite/`](unite/README.md) |
| `station/scripts/`, `rl_training/scripts/` crawlers | [`scripts/global/`](../scripts/global/README.md): data only, no HTML |
| `station/*.html`, `rl_training/*.html`, `index.html` hub | Blazor pages under `/global` (the two RL reports stay GLOBAL's HTML, framed on `/global/rl`) |
| `RUN_ME.bat`, the 07:00 task "CODEMATT Morning Briefing" | `scripts/global/refresh_and_push.ps1` (`register_daily_refresh.ps1` points the task at it) |
| `rl_training/gpu_queue/run_gpu_queue.ps1`, `BENCHMARK.ps1` | `scripts/global/run_gpu_queue.ps1`, `scripts/global/run_benchmarks.ps1` (run from a terminal) |
| `station/config/*.json` | `src/PoPunkouterSoftware.Api/App_Data/global/config/` |

## The Unite workflow

`/global` opens a numbered stepper (`GlobalTabs.razor`, steps in `UniteStepper.cs`). The picks ride in the URL
(`?model=<creature id>&behaviour=<behaviour id>&run=<run>`), so any step opens directly.

| Step | Route | What it does |
| --- | --- | --- |
| 1 Pick model | `/global/discover` | Every UNITE model with a contract; Pick opens Step 2 |
| 2 Pick behaviour | `/global/behaviours` | The model's behaviours; Add / Edit in a drawer |
| 3 Start training | `/global/start` | Start, stop, continue on the laptop or Google Cloud Spot |
| 4 Training status | `/global/training` | Finished runs with a brain that plays; picking one opens Step 5 |
| 5 View finished behaviour | `/global/results?run=` (`/global/unite/live` lands here) | Training numbers, the 10 environments, the 3D player, Mark Complete |
| 6 Export to repos | `/global/export` | Complete brains → `brains.py fetch` into `<repo>/unite/brains/<brain>/` (PC only) |

**UNITE Contract** (`/global/contract`) and **More** sit beside the stepper. More's pages are listed in
`GlobalTabs.razor` (`Groups`), which is the one source of truth for them.

## How the data gets there

```
scripts/global/build_global_data.py        crawls ../Po* (read-only) and docs/unite
        ▼
src/PoPunkouterSoftware.Api/App_Data/global/*.json     (committed)
        ▼  GlobalDataStore (timestamp-cached, degrades to empty)
/api/global/*                              (owner sign-in required, like /azure and /users)
        ▼
/global/*                                  (Blazor WASM pages)
```

`App_Data` sits under the content root, so it is never served as a static file: the snapshot names local paths,
uncommitted files and commit hashes. The crawler writes `snake_case` and the API answers `camelCase`
(`GlobalCrawlerJsonContext` for the files, `GlobalJsonContext` for the wire; no reflection in the trimmed build).
`history/snapshots/` and `rl/snapshots/` are not committed; only the compact timelines are.

Refresh with `python scripts/global/build_global_data.py` (or `--only <step>`), then commit `App_Data/global`.
`refresh_and_push.ps1` does crawl, commit (only `App_Data/global`), rebase and push in one go.

## Who can see it

Only the owner. `MicrosoftAuth:OwnerEmail` names the one account that can complete Microsoft sign-in
(`Host/OwnerAccess.cs`); with no owner configured, Production refuses everybody. Setup:
`pwsh ./scripts/setup-microsoft-signin.ps1 -OwnerEmail <owner address>`.

## Retired

- **Pages:** briefing, disk, queue, this-PC, vault, lessons, standards, incubator, speed and run reports (2026-12-02
  to 12-05 cleanups). Their data steps went with them where nothing else reads the file.
- **The local helper** (`local_helper.py` on `127.0.0.1:5050`, its token, `LocalHelperBar`, `vault_import.py`):
  retired 2026-12-02. Production CSP `connect-src` is `'self'` only; PC work runs from a terminal or through
  loopback-only API routes on a local run of the site.
- `quick_transfer_actions.py`, `train_next_explorer.py` and the HTML generators, except the two RL reports.

## Deliberate deviations

| Deviation | Why |
| --- | --- |
| `snake_case` file naming on the API's raw-read context | the crawlers are unchanged Python tools; rewriting every key would risk the crawl for cosmetics |
| Screenshots and GIFs load from `raw.githubusercontent.com` (CSP `img-src` allows it) | no second copy of 900 captures |
| The two RL reports are generated HTML in a sandboxed frame | ~2,500 lines of analysis carried over intact; own CSP, `sandbox`, `frame-ancestors 'self'` |
| `scripts/global/rl_reports` is excluded from ruff | vendored as written |
| No scheduled crawl in Azure | F1 has no Always On; the PC's 07:00 task crawls and pushes |
