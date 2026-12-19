"""The `brains` crawler step: the UNITE brain store and the R1 skills backlog, as App_Data/global/brains.json.

Reads (never writes):
  unite/brains.json                     the brain store index (R44, written by unite/tools/brains.py)
  App_Data/global/config/unite_skills.json   the hand-edited skills backlog and the run folders to scan
  <workspace>/<run_globs>                    UNITE sidecars on this PC (tier, portable, 10-corner eval)
  App_Data/global/config/train_jobs.json, scripts/gcp/cloud_jobs.json   to check the skills' job ids

Each skill's status is the best evidence found for its creature + skill, legacy brains excluded:
  none < dev (dev or smoke tier) < release (release tier, not portable) < portable < robot-ready
"""

from __future__ import annotations

import datetime as dt
import json
import re
from pathlib import Path

import station_common as sc

INDEX = sc.REPO / "unite" / "brains.json"
SKILLS = sc.CONFIG / "unite_skills.json"
TRAIN_JOBS = sc.CONFIG / "train_jobs.json"
CLOUD_JOBS = sc.REPO / "scripts" / "gcp" / "cloud_jobs.json"

LEVELS = ("none", "dev", "release", "portable", "robot-ready")
_EVAL_REASON = re.compile(r"^eval (\w+):")


def level(tier: str | None, portable: bool, robot_ready: bool) -> int:
    """0 = no usable evidence (legacy or unknown), 1 = dev/smoke, 2 = release, 3 = portable, 4 = robot-ready."""
    tier = (tier or "").lower()
    if tier == "legacy":
        return 0
    if robot_ready:
        return 4
    if portable:
        return 3
    if tier in ("release", "robot"):
        return 2
    if tier in ("dev", "smoke"):
        return 1
    return 0


def scope_of(sidecar: dict) -> str:
    """UNITE v4 scope (portable / posture / app); a v3 sidecar has none, so it is read the old way."""
    if sidecar.get("scope"):
        return str(sidecar["scope"])
    return "app" if sidecar.get("app_scene") else "posture" if sidecar.get("posture") else "portable"


def ready_of(sidecar: dict) -> bool:
    """UNITE v4 `ready` (passes the gate of its scope); a v3 sidecar is read by its old per-scope flag."""
    if "ready" in sidecar:
        return bool(sidecar["ready"])
    scope = scope_of(sidecar)
    flag = {"app": "app_ready", "posture": "posture_portable"}.get(scope, "portable")
    return bool(sidecar.get(flag))


def corners(sidecar_path: Path, sidecar: dict) -> tuple[int | None, int | None, list[str]]:
    """(passed, total, failing corner names) of the 10-corner envelope eval, or (None, None, []) when unknown.

    Prefers eval.json beside the sidecar (it carries `pass` per corner), then the training card's eval.corners
    (`pass` when present), then the card's corner list minus the corners named in not_ready_reasons (v3 sidecars:
    not_portable_reasons).
    """
    evals = sc.load_json(sidecar_path.parent / "eval.json", None)
    if isinstance(evals, dict):
        rows = {k: v for k, v in evals.items() if isinstance(v, dict) and "pass" in v}
        if rows:
            failing = sorted(k for k, v in rows.items() if not v.get("pass"))
            return len(rows) - len(failing), len(rows), failing
    card_name = sidecar.get("training_card") or sidecar_path.name.removesuffix(".json") + ".training.json"
    card = sc.load_json(sidecar_path.parent / str(card_name), None)
    rows = ((card or {}).get("eval") or {}).get("corners") if isinstance(card, dict) else None
    if not isinstance(rows, dict) or not rows:
        return None, None, []
    if all(isinstance(v, dict) and "pass" in v for v in rows.values()):
        failing = sorted(k for k, v in rows.items() if not v.get("pass"))
    else:
        named = set()
        for reason in sidecar.get("not_ready_reasons") or sidecar.get("not_portable_reasons") or []:
            match = _EVAL_REASON.match(str(reason))
            if match:
                named.add(match.group(1))
        failing = sorted(named & set(rows))
    return len(rows) - len(failing), len(rows), failing


def scan_runs(workspace: Path, globs: list[str], store_shas: set[str]) -> list[dict]:
    """Every UNITE sidecar the globs find (one row per policy sha, newest file wins)."""
    found: dict[str, dict] = {}
    for pattern in globs:
        if not isinstance(pattern, str) or ".." in pattern or Path(pattern).is_absolute():
            continue
        for path in sorted(workspace.glob(pattern)):
            if path.name.endswith(".training.json") or path.name == "eval.json" or not path.is_file():
                continue
            side = sc.load_json(path, None)
            if not isinstance(side, dict) or not side.get("policy_sha256") or not side.get("creature"):
                continue
            sha = str(side["policy_sha256"]).lower()
            mtime = path.stat().st_mtime
            if sha in found and found[sha]["_mtime"] >= mtime:
                continue
            passed, total, failing = corners(path, side)
            rel = path.relative_to(workspace).as_posix()
            name = side.get("policy_name") or path.stem
            if name == "policy":
                name = path.parent.name
            found[sha] = {
                "_mtime": mtime,
                "path": rel,
                "repo": rel.split("/")[0],
                "name": name,
                "creature": side.get("creature"),
                "skill": side.get("skill"),
                "tier": side.get("tier") or "dev",
                "scope": scope_of(side),
                "ready": ready_of(side),
                "portable": bool(side.get("portable")),
                "robot_ready": bool(side.get("robot_ready")),
                "policy_sha256": sha,
                "corners_passed": passed,
                "corners_total": total,
                "failing_corners": failing,
                "in_store": sha in store_shas,
                "modified": dt.datetime.fromtimestamp(mtime, dt.timezone.utc).date().isoformat(),
            }
    runs = sorted(found.values(), key=lambda r: (-r["_mtime"], r["path"]))
    for run in runs:
        run.pop("_mtime")
    return runs


def _job_catalog(job_id: str, local_ids: set[str], cloud_ids: set[str]) -> str:
    if job_id in local_ids:
        return "local"
    if job_id in cloud_ids:
        return "cloud"
    return "missing"


def next_action(status: str, best: dict | None, jobs: list[dict]) -> str:
    known = [j["id"] for j in jobs if j["catalog"] != "missing"]
    with_job = f" with {known[0]}" if known else ""
    if status == "none":
        if known:
            return f"Train a first brain{with_job} (Run tab)."
        return "No trainer yet: add a UNITE job for it to config/train_jobs.json or scripts/gcp/cloud_jobs.json."
    assert best is not None
    unpublished = "" if best["in_store"] else " Then publish it to the brain store (brains.py publish)."
    if status == "dev":
        return f"Retrain at release tier (at least 10,000,000 steps){with_job}; dev brains are never portable."
    if status == "release":
        if best.get("corners_total"):
            failing = ", ".join(best.get("failing_corners") or []) or "none recorded"
            return (
                f"Close the envelope: {best['corners_passed']}/{best['corners_total']} corners pass "
                f"(failing: {failing}). Retrain{with_job} until all pass; then it is portable." + unpublished
            )
        return f"Run the 10-corner envelope eval and retrain{with_job} until all corners pass." + unpublished
    if status == "portable":
        if not best["in_store"]:
            return "Publish it to the brain store (brains.py publish) so other apps can fetch it."
        return "Promote it to robot tier (R43) and clear the robot-ready checks before the physical R1."
    return "Robot-ready: fetch it into the robot repo and run it on the physical R1."


def build_skills(
    skills: list[dict], brains: list[dict], runs: list[dict], local_ids: set[str], cloud_ids: set[str]
) -> list[dict]:
    """The backlog's skills, then (backlog: false) every other creature + skill a brain or a run was found for.

    The second part exists because the backlog is hand-edited and lists only some R1 skills: a skill
    it never listed had a published, portable brain and Step 2 still said "none in the store yet"."""
    out = []
    covered = set()
    for item in skills:
        if not isinstance(item, dict) or not item.get("id"):
            continue
        covered.add((item.get("creature"), item.get("skill")))
        out.append(_skill_row(item, True, brains, runs, local_ids, cloud_ids))
    found = {(e.get("creature"), e.get("skill")) for e in [*brains, *runs]}
    for creature, skill in sorted(p for p in found - covered if p[0] and p[1]):
        item = {"id": f"{creature}_{skill}", "creature": creature, "skill": skill, "title": skill, "importance": 0}
        out.append(_skill_row(item, False, brains, runs, local_ids, cloud_ids))
    out.sort(key=lambda s: (not s["backlog"], -s["importance"], s["id"]))
    return out


def _skill_row(
    item: dict, backlog: bool, brains: list[dict], runs: list[dict], local_ids: set[str], cloud_ids: set[str]
) -> dict:
    """One skill's status from the best evidence for its creature + skill."""
    creature, skill = item.get("creature"), item.get("skill")
    raw_jobs = item.get("jobs")
    jobs = [
        {"id": str(j), "catalog": _job_catalog(str(j), local_ids, cloud_ids)}
        for j in (raw_jobs if isinstance(raw_jobs, list) else [])
    ]
    evidence = []
    for b in brains:
        if b.get("creature") == creature and b.get("skill") == skill:
            evidence.append(
                {
                    "name": b.get("name"),
                    "policy_sha256": b.get("policy_sha256"),
                    "source": "store",
                    "tier": b.get("status"),
                    "portable": bool(b.get("portable")),
                    "scope": b.get("scope") or "portable",
                    "ready": bool(b.get("ready", b.get("portable"))),
                    "robot_ready": bool(b.get("robot_ready")),
                    "in_store": True,
                    "corners_passed": b.get("corners_passed"),
                    "corners_total": b.get("corners_total"),
                    "failing_corners": b.get("failing_corners") or [],
                    "path": b.get("run_path"),
                    "date": b.get("published"),
                }
            )
    for r in runs:
        if r.get("creature") == creature and r.get("skill") == skill and not r.get("in_store"):
            evidence.append(
                {
                    "name": r["name"],
                    "policy_sha256": r["policy_sha256"],
                    "source": "run",
                    "tier": r["tier"],
                    "portable": r["portable"],
                    "robot_ready": r["robot_ready"],
                    "scope": r["scope"],
                    "ready": r["ready"],
                    "in_store": False,
                    "corners_passed": r["corners_passed"],
                    "corners_total": r["corners_total"],
                    "failing_corners": r["failing_corners"],
                    "path": r["path"],
                    "date": r["modified"],
                }
            )
    for e in evidence:
        e["_level"] = level(e["tier"], e["portable"], e["robot_ready"])
    usable = [e for e in evidence if e["_level"] > 0]
    best = max(
        usable, key=lambda e: (e["_level"], e["corners_passed"] or 0, e["in_store"], e["date"] or ""), default=None
    )
    status = LEVELS[best["_level"]] if best else "none"
    for e in evidence:
        e.pop("_level")
    return {
        "id": item["id"],
        "creature": creature,
        "skill": skill,
        "title": item.get("title") or skill,
        "description": item.get("description") or "",
        "importance": int(item.get("importance") or 0),
        "backlog": backlog,
        "jobs": jobs,
        "status": status,
        "best": best,
        "next_action": next_action(status, best, jobs),
        "store_brains": sum(1 for e in evidence if e["source"] == "store"),
        "local_runs": sum(1 for e in evidence if e["source"] == "run"),
    }


def build(
    workspace: Path = sc.WORKSPACE,
    index_path: Path = INDEX,
    skills_path: Path = SKILLS,
    train_jobs_path: Path = TRAIN_JOBS,
    cloud_jobs_path: Path = CLOUD_JOBS,
) -> dict:
    index = sc.load_json(index_path, {})
    brains = [dict(b) for b in (index.get("brains") or []) if isinstance(b, dict) and b.get("policy_sha256")]
    config = sc.load_json(skills_path, {})
    globs = config.get("run_globs") or []
    store_shas = {str(b["policy_sha256"]).lower() for b in brains}
    runs = scan_runs(workspace, globs if isinstance(globs, list) else [], store_shas)
    by_sha = {r["policy_sha256"]: r for r in runs}
    for b in brains:
        b.pop("blob", None)
        run = by_sha.get(str(b["policy_sha256"]).lower())
        b["corners_passed"] = run["corners_passed"] if run else None
        b["corners_total"] = run["corners_total"] if run else None
        b["failing_corners"] = run["failing_corners"] if run else []
        b["run_path"] = run["path"] if run else None
    local_ids = {str(j.get("id")) for j in sc.load_json(train_jobs_path, {}).get("jobs", []) if isinstance(j, dict)}
    cloud_ids = {str(j.get("id")) for j in sc.load_json(cloud_jobs_path, {}).get("jobs", []) if isinstance(j, dict)}
    return {
        "generated": dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds"),
        "brains": brains,
        "runs": runs,
        "skills": build_skills(config.get("skills") or [], brains, runs, local_ids, cloud_ids),
    }


def write(out_path: Path | None = None) -> Path:
    payload = build()
    out = out_path or sc.OUT / "brains.json"
    out.write_text(json.dumps(payload, indent=1) + "\n", encoding="utf-8", newline="\n")
    summary = ", ".join(f"{s['skill']}={s['status']}" for s in payload["skills"])
    print(f"brains: {len(payload['brains'])} in the store, {len(payload['runs'])} local runs; {summary} -> {out}")
    return out
