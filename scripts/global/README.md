# scripts/global — the GLOBAL crawlers

The `global/` folder beside the repos used to hold these crawlers **and** the static HTML they
generated. The pages now live in this app under `/global` (Microsoft sign-in required), so the
crawlers here produce **data only**: one JSON snapshot the app reads.

```
python scripts/global/build_global_data.py              # everything
python scripts/global/build_global_data.py --no-gh      # skip the GitHub CI lookups
python scripts/global/build_global_data.py --only fleet # one step: fleet | thumbs | rl | unite | gallery | queue | brains | benchmark | reports | adoption | speed | contracts
```

Then reload `/global` — the API re-reads a file when its timestamp changes, so no restart is needed.

## What each step writes

| Step | Script | Output (under `src/PoPunkouterSoftware.Api/App_Data/global/`) | Served by |
| --- | --- | --- | --- |
| `fleet` | `collect_fleet.py` | `fleet.json`, `history/station_timeline.jsonl` | `/api/global/fleet`, `/api/global/home`, `/api/global/readiness`, `/api/global/showroom` |
| `thumbs` (also after `fleet`) | `showroom_thumbs.py` (needs Pillow) | `showroom/*.webp` (320x180 hero per repo, 112x72 thumbnail per capture, content-hashed names) and `pushed` / `lfs` / `thumb` / `hero` on each showcase item in `fleet.json` | `/api/global/showroom/{name}` (immutable cache) |
| `rl` | `collect_rl_facts.py`, `record_rl_history.py` | `rl_facts.json`, `rl/rl_timeline.jsonl` | `/api/global/rl` |
| `unite` | `build_global_data.py` (inline) | `unite.json` | `/api/global/unite` |
| `gallery` (also after `unite`) | `unite_gallery.py` (needs a Python with mujoco, onnxruntime, Pillow: this one or `UNITE_PYTHON`; `az login` to fetch brains) | `unite_gallery/gallery.json`, a turntable GIF per creature, a 6 s GIF + reference trajectory per brain (`docs/unite/tools/render_brain.py`), `runtime/<id>.gen.js` (`emit_contract.py --emit-js`). Brains are cached outside the repo and never written into it (UNITE R44); work is keyed by hash, `--force` redoes it | `/api/global/unite/gallery[/{path}]`; the live player also reads `/api/global/unite/creatures/{id}/{path}` and `/api/global/unite/brains/{sha}/onnx\|sidecar` |
| `queue` | `build_global_data.py` (inline) | `queue.json` (jobs, missing requirements, cloud jobs, the behaviours ranked by urgency from `config/behaviors.json`, past queue runs from `.local/runs`) | `/global/start` Step 3 training choices |
| `brains` | `build_brains.py` | `brains.json`: the UNITE brain store index (`docs/unite/brains.json`, blob paths dropped), the UNITE sidecars found in the run folders `config/unite_skills.json` names (tier, portable, 10-corner pass count), and the R1 skills backlog from `config/unite_skills.json` with each skill's status (none / dev / release / portable / robot-ready) and next action | `/api/global/brains` |
| `benchmark` | `build_global_data.py` (inline) | `benchmark_last.json` (newest `run_benchmarks.ps1` attempt) | `/api/global/home` |
| `reports` | `build_rl_reports.py` → `rl_reports/` (GLOBAL's generators, vendored) | `reports/rl-overview.html`, `reports/rl-progress.html` | `/api/global/reports/{name}` |
| `adoption` | `build_unite_adoption.py` | `unite_adoption.json`: per Po repo, the UNITE adoption checks of `docs/unite/RULES.md` sections 5 and 8 (lock + hashes, contract loader, export guard, runtime refusal + test, `agents/registry.json`, R24 line), each with the file it found, the repo's brains in the store, and its class (UNITE native / adopting / not started / out of scope / no RL; only Unreal apps and `PoRobotTrain` are in UNITE scope). Heuristics in the module docstring | `/api/global/unite-adoption` (shown on `/global/contract#adoption`) |

`config/` holds the hand-edited inputs: `train_jobs.json`,
`readiness.json`, and `unite_skills.json` (the R1 skills to
build, their trainer job ids and the run folders to scan). Edit those directly.

## Read-only crawlers

Every crawler only reads the sibling repos; nothing here writes into another repo or deletes anything.
Brains are copied into an app only through Step 6 on the site (`/global/export`), which runs
`docs/unite/tools/brains.py fetch <sha>` with the hash and sidecar re-verified.

## Things that run on the PC

| Script | What it does |
| --- | --- |
| `refresh_and_push.ps1` | Crawl, commit only `App_Data/global`, rebase, push. `-NoPush` crawls only |
| `register_daily_refresh.ps1` | Points the 07:00 task "CODEMATT Morning Briefing" at `refresh_and_push.ps1` |
| `run_gpu_queue.ps1` | Runs a saved queue on this PC's GPU (cool-down, time limits, summary per run) |
| `run_benchmarks.ps1` | Runs each UNITE consumer's own `benchmark.ps1 -Run`, then refreshes |
| `unite_pipeline.py` | The UNITE posture/behaviour training pipeline (`unite_pipelines.json`), run with the `robottrain` Python |
| `site_runs.py` | Registers UNITE training runs with the local site so Step 4 lists them; `adopt` records runs the site missed |
| `test_brains.py` | `python -m pytest -q scripts/global/test_brains.py` (the `brains` step's statuses and corner counts) |
| `test_unite_adoption.py` | `python -m pytest -q scripts/global/test_unite_adoption.py` (the `adoption` step on fake repos: each class, stale and v1 locks, refusal without a test, a repo's own non-UNITE contract) |
| `test_build_rl_reports.py` | `python -m unittest scripts/global/test_build_rl_reports.py` (link rewriting in the RL reports) |
| `test_unite_plugins.py`, `test_unite_pipeline.py`, `test_unite_gallery.py` | UNITE plug-in modules, pipeline and gallery checks (stdlib unittest; the gallery test fails when a posture skill is missing from the live player) |

`.local/` (git-ignored) holds the `robottrain` Python environment, saved queues, queue runs,
benchmark logs and the refresh log.

## Where the workspace is

`station_common.py` treats the parent of this clone as the workspace (`_CODEMATT`). Override it
when the repos live elsewhere:

```powershell
$env:CODEMATT_ROOT = 'D:\work\_CODEMATT'
python scripts/global/build_global_data.py --only fleet
```

## What was retired

`build_station.py`, `pages_a/b/c.py`, `hub_extras.py` and the `.bat`/`.ps1` launchers generated
HTML pages; the app renders those pages now, so they were not carried over. The local helper
(`local_helper.py` on `127.0.0.1:5050`), `vault_import.py` and the `standards`, `briefing` and `disk`
data were retired with their pages (see [docs/global-migration.md](../../docs/global-migration.md)).
`rl_reports/` keeps only the generators `build_rl_reports.py` still calls for the two RL reports.

The UNITE tools and prefabs moved to [`docs/unite`](../../docs/unite/README.md), beside the data
they operate on.
