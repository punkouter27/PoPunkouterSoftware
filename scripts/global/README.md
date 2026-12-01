# scripts/global — the GLOBAL crawlers

The `global/` folder beside the repos used to hold these crawlers **and** the static HTML they
generated. The pages now live in this app under `/global` (Microsoft sign-in required), so the
crawlers here produce **data only**: one JSON snapshot the app reads.

```
python scripts/global/build_global_data.py              # everything
python scripts/global/build_global_data.py --no-gh      # skip the GitHub CI lookups
python scripts/global/build_global_data.py --only fleet # one step: fleet | thumbs | lessons | rl | unite | queue | brains | ...
```

Then reload `/global` — the API re-reads a file when its timestamp changes, so no restart is needed.

## What each step writes

| Step | Script | Output (under `src/PoPunkouterSoftware.Api/App_Data/global/`) | Served by |
| --- | --- | --- | --- |
| `fleet` | `collect_fleet.py` | `fleet.json`, `history/station_timeline.jsonl` | `/api/global/fleet`, `/api/global/briefing`, `/api/global/vault`, `/api/global/readiness`, `/api/global/showroom`, `/api/global/disk` |
| `thumbs` (also after `fleet`) | `showroom_thumbs.py` (needs Pillow) | `showroom/*.webp` (320x180 hero per repo, 112x72 thumbnail per capture, content-hashed names) and `pushed` / `lfs` / `thumb` / `hero` on each showcase item in `fleet.json` | `/api/global/showroom/{name}` (immutable cache) |
| `lessons` | `harvest_lessons.py` | `lessons.json` | `/api/global/lessons` |
| `rl` | `collect_rl_facts.py`, `record_rl_history.py` | `rl_facts.json`, `rl/rl_timeline.jsonl` | `/api/global/rl` |
| `unite` | `build_global_data.py` (inline) | `unite.json` | `/api/global/unite` |
| `gallery` (also after `unite`) | `unite_gallery.py` (needs a Python with mujoco, onnxruntime, Pillow: this one or `UNITE_PYTHON`; `az login` to fetch brains) | `unite_gallery/gallery.json`, a turntable GIF per creature, a 6 s GIF + reference trajectory per brain (`docs/unite/tools/render_brain.py`), `runtime/<id>.gen.js` (`emit_contract.py --emit-js`). Brains are cached outside the repo and never written into it (UNITE R44); work is keyed by hash, `--force` redoes it | `/api/global/unite/gallery[/{path}]`; the live player also reads `/api/global/unite/creatures/{id}/{path}` and `/api/global/unite/brains/{sha}/onnx\|sidecar` |
| `queue` | `build_global_data.py` (inline) | `queue.json` (jobs, missing requirements, cloud jobs, the behaviours ranked by urgency from `config/behaviors.json`, past queue runs from `.local/runs`) | `/api/global/queue` |
| `brains` | `build_brains.py` | `brains.json`: the UNITE brain store index (`docs/unite/brains.json`, blob paths dropped), the UNITE sidecars found in the run folders `config/unite_skills.json` names (tier, portable, 10-corner pass count), and the R1 skills backlog from `config/unite_skills.json` with each skill's status (none / dev / release / portable / robot-ready) and next action | `/api/global/brains` |
| `benchmark` | `build_global_data.py` (inline) | `benchmark_last.json` (newest `run_benchmarks.ps1` attempt) | `/api/global/home` |
| `reports` | `build_rl_reports.py` → `rl_reports/` (GLOBAL's generators, vendored) | `reports/rl-overview.html`, `reports/rl-progress.html` | `/api/global/reports/{name}` |
| `standards` | `build_global_data.py` (inline) | `standards.json` (from `docs/global-standards`) | `/api/global/standards` |
| `adoption` | `build_unite_adoption.py` | `unite_adoption.json`: per Po repo, the UNITE adoption checks of `docs/unite/RULES.md` sections 5 and 8 (lock + hashes, contract loader, export guard, runtime refusal + test, `agents/registry.json`, R24 line), each with the file it found, the repo's brains in the store, and its class (UNITE native / adopting / consumer only / not started / no RL). Heuristics in the module docstring | `/api/global/unite-adoption` (shown on `/global/unite`) |

`config/` holds the hand-edited inputs the previous station kept: `train_jobs.json`,
`readiness.json`, `vault_gold.json`, `lessons_manual.json`, and `unite_skills.json` (the R1 skills to
build, their trainer job ids and the run folders to scan). Edit those directly.

## Read-only crawlers, and the one tool that writes

Every crawler only reads the sibling repos. `vault_import.py` is the exception: it copies one
`.onnx` into another repo's `vault_imports/` folder. It never overwrites, never commits, and
`--dry-run` only reports whether the brain's socket fits. The helper's `brain_fetch` action is the
other: it runs `docs/unite/tools/brains.py fetch <sha>` (hash and sidecar re-verified) into
`scripts/global/.local/fetch/` and moves the verified folder to `<Po repo>/unite_brains/<name>/`,
only for a sha in `docs/unite/brains.json`, never over an existing folder, never committing.
Nothing here deletes anything.

## Things that run on the PC

| Script | What it does |
| --- | --- |
| `start_local_helper.bat` → `local_helper.py` | The helper on `127.0.0.1:5050` that the signed-in `/global` pages call. Prints a token to paste once on the site. See [docs/global-migration.md](../../docs/global-migration.md#actions-on-the-pc-the-local-helper) |
| `refresh_and_push.ps1` | Crawl, commit only `App_Data/global`, rebase, push. `-NoPush` crawls only |
| `register_daily_refresh.ps1` | Points the 07:00 task "CODEMATT Morning Briefing" at `refresh_and_push.ps1` |
| `run_gpu_queue.ps1` | Runs a saved queue on this PC's GPU (cool-down, time limits, summary per run) |
| `run_benchmarks.ps1` | Runs each RL repo's own `benchmark.ps1 -Run`, then refreshes |
| `vault_import.py` | Copies a brain between repos (above) |
| `test_local_helper.py` | `python -m unittest scripts/global/test_local_helper.py` |
| `test_brains.py` | `python -m pytest -q scripts/global/test_brains.py` (the `brains` step's statuses and corner counts; `brain_fetch` refusing unknown shas, legacy brains, non-Po targets, path tricks and existing folders) |
| `test_unite_adoption.py` | `python -m pytest -q scripts/global/test_unite_adoption.py` (the `adoption` step on fake repos: each class, stale and v1 locks, refusal without a test, a repo's own non-UNITE contract) |
| `test_build_rl_reports.py` | `python -m unittest scripts/global/test_build_rl_reports.py` (link rewriting in the RL reports) |

`.local/` (git-ignored) holds the helper token, saved queues, queue runs, benchmark logs and
the refresh log.

## Where the workspace is

`station_common.py` treats the parent of this clone as the workspace (`_CODEMATT`). Override it
when the repos live elsewhere:

```powershell
$env:CODEMATT_ROOT = 'D:\work\_CODEMATT'
python scripts/global/build_global_data.py --only fleet
```

## What was retired

`build_station.py`, `pages_a/b/c.py`, `hub_extras.py`, `build_rl_dashboard.py`,
`plain_english_sections.py`, `quick_transfer_actions.py`, `train_next_explorer.py` and the
`.bat`/`.ps1` launchers generated HTML pages. The app renders those pages now (see
[docs/global-migration.md](../../docs/global-migration.md)), so they were not carried over —
keeping them would mean two renderers drifting apart.

The UNITE tools and prefabs moved to [`docs/unite`](../../docs/unite/README.md), beside the data
they operate on.
