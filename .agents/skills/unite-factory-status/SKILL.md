---
name: unite-factory-status
description: >-
  Inspect UNITE factory mode (`paused`, `auto_create`), queue health, 20x20 completion cap
  progress, redundant active runs, skill verification, and sibling app auto-export status.
  Use when the user asks what the UNITE factory is doing, whether it is creating models or
  behaviors, how close models are to the cap, why a skill/behavior is blocked or redundant,
  or whether completed models were exported to Unreal app registries.
---

# UNITE Factory Status & Audit

Run read-only checks against the factory's actual helpers and the local API (`http://localhost:8000`). On Windows PowerShell 5.1, always pass multi-line inline Python with a single-quoted here-string (`@' ... '@ | python -`) to avoid `|` and quote-escaping errors.

## 1. Check live mode (`paused` vs `auto_create`)

Read `scripts/global/.local/unite_factory/controls.json` (synced with Azure Blob) and verify via `GET http://localhost:8000/api/global/factory`:
- `paused: false, auto_create: false`: still trains queued behaviors on the 15-min schedule (`PoPunkouterSoftware UNITE factory`), judges finished runs, and auto-publishes promoted brains — but skips `ensure_focus_model`, `ensure_focus_behaviours`, `register_work`, `auto_generate_blocked_skills`, `auto_tune_failed_skills`, `refresh_app_scan`, and charter `proposals`/`audience`/`scan`/`every_creature`.
- Confirm active scheduled task if needed: `schtasks /Query /TN "PoPunkouterSoftware UNITE factory" /FO LIST`.

## 2. Check cap progress with the factory's own functions

Never re-implement cap counting or guess state keys. Import `scripts/global/unite_factory.py` read-only:

```powershell
@'
import sys
sys.path.insert(0, 'scripts/global')
import unite_factory as F

charter = F.load_charter()
state = F.State()
behaviours = F.site_behaviours() or state.data.get('behaviours_cache') or {}
pub = F.published_skills_by_creature()
completed, max_models, target = F._completed_factory_models(state, charter, behaviours, published=pub)
print(f"CAP: {len(completed)}/{max_models} at {target}/{target} (auto_stop={F._factory_cap_cfg(charter)[2]})")
for c in sorted(F._known_home_models(behaviours, published=pub)):
    print(f"  {c}: {F.complete_behaviour_count(state, behaviours, c, published=pub)}/{target}")
'@ | python -
```

- All UNITE Home models (`_known_home_models`: contracts, published brains, and behaviors — including `unitree_r1_a5`, `go2`, and `audience_*`) count toward the 20×20 cap.

## 3. Verify queued skills against the live API (not local files only)

Local `trainer_skills()`, `unite/skills/generated/`, and `unite/skills/catalog.json` do **not** mirror every AI-generated skill stored in the cloud/site store — the factory fetches them at launch via `fetch_skill_files()`.

Before reporting a skill as missing or blocked, check `GET http://localhost:8000/api/global/behaviours`:
```powershell
@'
import urllib.request, json
with urllib.request.urlopen('http://localhost:8000/api/global/behaviours', timeout=10) as r:
    skills = {s['id']: s for s in (json.loads(r.read()).get('skills') or [])}
for sid in ['sway_dance']:  # replace with skills to check
    s = skills.get(sid)
    print(sid, s and {k: s.get(k) for k in ('generated', 'smokeVerified', 'supportsGpu')})
'@ | python -
```

## 4. Spot redundant active runs

Compare `scripts/global/.local/unite_factory/status.json` `training[]` against `unite/brains.json` and `/api/global/behaviours` (`status == "complete"`). A faster/separate run (e.g., laptop) can finish 5/5 and publish while an earlier cloud retry (e.g., GCP Spot GPU) is still running for the same `(creature, skill)`.

## 5. Verify auto-export status

Inspect `state.data.get("auto_exported_models")` (not `exported_models`) and verify both conditions required by `_auto_export_completed_model()`:
1. The target sibling repo exists directly under `REPO.parent` (e.g., `PoRaceUnreal/unite.app.json`).
2. `app_name.lower()` appears in `unite/creatures/<id>/import/import.json` (`notes`/`prompt`) or the creature's behavior `requirements`/`description`.

## Validation

- Confirm every reported `MISSING` skill was checked against `/api/global/behaviours`.
- Confirm any state key cited was read directly from `unite_factory.py` (via `inspect.getsource` or search).
