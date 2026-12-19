"""One entry point that refreshes every JSON file the app's /global pages read.

The GLOBAL station used to generate static HTML from these crawls. The pages now live in
PoPunkouterSoftware (Blazor, behind Microsoft sign-in), so this script produces data only:

  App_Data/global/fleet.json                  crawl of every repo (collect_fleet.py)
  App_Data/global/unite_gallery/              UNITE GIFs, reference trajectories, runtimes (unite_gallery.py)
  App_Data/global/history/station_timeline.jsonl
  App_Data/global/rl_facts.json               (collect_rl_facts.py)
  App_Data/global/rl/rl_timeline.jsonl          (record_rl_history.py)
  App_Data/global/unite.json                  UNITE prefab catalogue (this file)
  App_Data/global/queue.json                  training jobs + missing requirements (this file)
  App_Data/global/brains.json                 UNITE brain store + R1 skills backlog (build_brains.py)
                                              (gallery.json, brains.json and unite.json also get each brain's
                                              contract major, R46: the `contracts` step, this file)

Usage (from the repo root):
  python scripts/global/build_global_data.py              # everything
  python scripts/global/build_global_data.py --no-gh      # skip the GitHub CI calls
  python scripts/global/build_global_data.py --only unite # just refresh the UNITE catalogue
  python scripts/global/build_global_data.py --only rl    # facts + history only
  python scripts/global/build_global_data.py --only speed # training speed per machine (unite/speed)
  python scripts/global/build_global_data.py --only contracts # just mark each brain's contract major (no render)
"""

from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import json
import os
import subprocess
import sys
from pathlib import Path

import build_brains
import station_common as sc

UNITE = sc.REPO / "unite"
CREATURES = UNITE / "creatures"


def _run(script: str, *args: str) -> None:
    print(f"\n== {script} {' '.join(args)}")
    subprocess.run([sys.executable, str(sc.HERE / script), *args], cwd=sc.HERE, check=True)


def _sha16(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()[:16]


def _creature(cdir: Path) -> dict:
    contract = sc.load_json(cdir / "contract.json", {})
    role_map = sc.load_json(cdir / "role_map.json", {})
    roles = contract.get("roles", {})
    mapped = [v for v in (role_map.get("roles") or {}).values() if v]
    morph = contract.get("morphology", {})
    physics = contract.get("physics", {})
    generation = contract.get("generated", {})
    meshes = sorted((cdir / "meshes").glob("*")) if (cdir / "meshes").is_dir() else []
    files = {p.name: p.stat().st_size for p in cdir.iterdir() if p.is_file()}
    # A rig + skinned mesh in the creature package (owner, 2026-12-01: a UNITE model should be the rig + skinned
    # mesh). Listed, not judged: Discover shows which models have one. Rigid per-body meshes/ do not count.
    skinned = sorted(
        p.relative_to(cdir).as_posix()
        for p in cdir.rglob("*")
        if p.is_file() and p.suffix.lower() in (".fbx", ".glb", ".gltf") and "meshes" not in p.parts
    )
    return {
        "id": cdir.name,
        "contractVersion": contract.get("contract_version"),  # the R46 major this model is built for
        "kind": contract.get("kind") or role_map.get("kind") or "",
        "joints": len(morph.get("joints") or []),
        "rolesTotal": len(roles.get("canonical_order") or []),
        "rolesMapped": len(mapped),
        "heldOutside": roles.get("held_outside_brain") or [],
        "obs": (contract.get("observation") or {}).get("n_obs"),
        "action": (contract.get("action") or {}).get("n_action"),
        "timestep": physics.get("timestep"),
        "controlDt": physics.get("control_dt"),
        "hardware": bool(contract.get("hardware")),
        "source": generation.get("source") or "",
        "generatedAt": generation.get("written_at") or "",
        "notes": contract.get("notes") or "",
        "interfaceSha": (contract.get("hashes") or {}).get("interface_sha256_16") or "",
        "meshes": len(meshes),
        "skinned": skinned,
        "files": files,
    }


def _contract_version() -> dict:
    """The UNITE contract version (RULES.md R46) from CONTRACT_MAJOR / CONTRACT_MINOR in tools/pocontract_lib.py.
    Read as text, not imported: the lib pulls in MuJoCo, which the crawl does not need."""
    import re

    src_path = UNITE / "tools" / "pocontract_lib.py"
    text = src_path.read_text(encoding="utf-8") if src_path.exists() else ""
    major = re.search(r"^CONTRACT_MAJOR\s*=\s*(\d+)", text, re.M)
    minor = re.search(r"^CONTRACT_MINOR\s*=\s*(\d+)", text, re.M)
    if not major:
        return {}
    ma, mi = int(major.group(1)), int(minor.group(1)) if minor else 0
    return {"major": ma, "minor": mi, "label": f"v{ma}.{mi}"}


def build_unite() -> Path:
    """Summarise the UNITE prefabs and the normative rules into one small JSON file."""
    creatures = []
    if CREATURES.is_dir():
        for cdir in sorted(p for p in CREATURES.iterdir() if (p / "contract.json").exists()):
            creatures.append(_creature(cdir))

    rules_path = UNITE / "RULES.md"
    rules = rules_path.read_text(encoding="utf-8") if rules_path.exists() else ""
    changelog_path = UNITE / "CHANGELOG.md"
    changelog = changelog_path.read_text(encoding="utf-8") if changelog_path.exists() else ""
    documents = []
    for path in sorted(UNITE.rglob("*.md")):
        rel = path.relative_to(sc.REPO).as_posix()
        documents.append({"path": rel, "name": path.name, "bytes": path.stat().st_size})

    # The brain store index (R44, tools/brains.py publish): which brains are published, and which
    # of them are portable. The UNITE page lists the ones that count; the vault tags each brain.
    brains = [
        {
            key: b.get(key)
            for key in ("name", "app", "creature", "skill", "status", "portable", "scope", "ready", "published")
        }
        | {
            "file": next((f for f in b.get("files") or [] if f.endswith(".onnx")), None),
            "contractMajor": _store_brain_major(b),
        }
        for b in sc.load_json(UNITE / "brains.json", {}).get("brains", [])
    ]

    payload = {
        "generated": dt.datetime.now().astimezone().isoformat(timespec="seconds"),
        "contract": _contract_version(),
        "rules": {
            "path": "unite/RULES.md",
            "sha256": _sha16(rules_path) if rules_path.exists() else "",
            "markdown": rules,
        },
        "changelog": {
            "path": "unite/CHANGELOG.md",
            "sha256": _sha16(changelog_path) if changelog_path.exists() else "",
            "markdown": changelog,
        },
        "documents": documents,
        "creatures": creatures,
        "brains": brains,
    }
    out = sc.write_json(sc.OUT / "unite.json", payload)
    print(
        f"  wrote {out.relative_to(sc.REPO)} ({out.stat().st_size // 1024} KB, {len(creatures)} creatures, "
        f"{len(brains)} published brains)"
    )
    return out


# --------------------------------------------------------------------------- contract majors (R46)

# A brain loads only under the contract major it was built for (RULES.md R46): v1 = MuJoCo 4.0.0, v2 = MuJoCo 4.1.0.
# Sidecars written before v2 carry no contract_version, so their MuJoCo pin says which major they are.
MAJOR_BY_MUJOCO = {"4.0.0": 1, "4.1.0": 3}  # v2 and v3 share MuJoCo 4.1.0; both record contract_version
BRAIN_CACHE = Path(os.environ.get("LOCALAPPDATA") or Path.home() / ".cache") / "PoPunkouterSoftware" / "brains"


def brain_contract_major(sidecar: dict | None, entry: dict | None = None, contract: dict | None = None) -> int:
    """The contract major a brain was built for. The store's index entry decides first, because it is rewritten when
    a brain is re-certified while a sidecar cached on this PC can be the old one: its contract_version, else its three
    hashes (all equal to the current contract's means the current major). Then the sidecar: its contract_version,
    else its MuJoCo pin (4.0.0 = 1). Anything else is 1, the oldest major."""
    entry = entry or {}
    if isinstance(entry.get("contract_version"), int):
        return entry["contract_version"]
    hashes = (contract or {}).get("hashes") or {}
    pins = [
        (entry.get(f"{k}_sha256_16"), str(hashes.get(f"{k}_sha256") or "")[:16])
        for k in ("interface", "morphology", "physics")
    ]
    if all(have and want and have == want for have, want in pins):
        return int((contract or {}).get("contract_version") or 1)
    if isinstance(sidecar, dict):
        if isinstance(sidecar.get("contract_version"), int):
            return sidecar["contract_version"]
        return MAJOR_BY_MUJOCO.get(str(sidecar.get("mujoco") or ""), 1)
    return 1


def _creature_contract(creature: str | None) -> dict:
    return sc.load_json(CREATURES / str(creature) / "contract.json", {}) if creature else {}


def _local_sidecar(entry: dict) -> dict | None:
    """The brain's sidecar on this PC: its run folder (brains.json run_path) or the gallery's fetch cache."""
    run_path = entry.get("run_path")
    if run_path:
        found = sc.load_json(sc.WORKSPACE / str(run_path), None)
        if isinstance(found, dict):
            return found
    folder = BRAIN_CACHE / str(entry.get("creature")) / str(entry.get("policy_sha256"))
    for path in sorted(folder.rglob("*.json")) if folder.is_dir() else []:
        if path.name.endswith((".training.json", ".ref.json")) or path.name == "eval.json":
            continue
        found = sc.load_json(path, None)
        if isinstance(found, dict) and found.get("policy_sha256") == entry.get("policy_sha256"):
            return found
    return None


def _store_brain_major(entry: dict) -> int:
    return brain_contract_major(_local_sidecar(entry), entry, _creature_contract(entry.get("creature")))


def annotate_contract_majors() -> None:
    """Write each brain's contract major (and each creature's current one) into gallery.json and brains.json, so the
    pages can mark a brain built for an older major as "re-certify to play" instead of offering it to the 3D viewer."""
    index = {
        b.get("policy_sha256"): b
        for b in sc.load_json(UNITE / "brains.json", {}).get("brains", [])
        if isinstance(b, dict)
    }
    gallery_path = sc.OUT / "unite_gallery" / "gallery.json"
    gallery = sc.load_json(gallery_path, None)
    if isinstance(gallery, dict):
        for creature in gallery.get("creatures") or []:
            contract = _creature_contract(creature.get("id"))
            creature["contractMajor"] = int(contract.get("contract_version") or 1)
            for brain in creature.get("brains") or []:
                entry = dict(index.get(brain.get("policySha256")) or {})
                entry.setdefault("creature", creature.get("id"))
                entry.setdefault("policy_sha256", brain.get("policySha256"))
                brain["contractMajor"] = brain_contract_major(_local_sidecar(entry), entry, contract)
        sc.write_json(gallery_path, gallery)
    brains_path = sc.OUT / "brains.json"
    payload = sc.load_json(brains_path, None)
    if isinstance(payload, dict):
        for brain in payload.get("brains") or []:
            entry = {**(index.get(brain.get("policy_sha256")) or {}), **brain}
            contract = _creature_contract(brain.get("creature"))
            brain["contract_major"] = brain_contract_major(_local_sidecar(entry), entry, contract)
            brain["current_contract_major"] = int(contract.get("contract_version") or 1)
        brains_path.write_text(json.dumps(payload, indent=1) + "\n", encoding="utf-8", newline="\n")
    old = [b for b in (payload or {}).get("brains") or [] if b.get("contract_major") != b.get("current_contract_major")]
    print(f"  contract majors: {len(old)} brain(s) built for an older UNITE major (re-certify to play)")


def _read_json_bom(path: Path, default):
    import json

    try:
        return json.loads(path.read_text(encoding="utf-8-sig"))
    except (OSError, ValueError):
        return default


def _past_runs(limit: int = 10) -> list[dict]:
    """The newest overnight queue runs (run_gpu_queue.ps1 writes them to scripts/global/.local/runs)."""
    import json

    root = sc.HERE / ".local" / "runs"
    runs = sorted((p for p in root.iterdir() if p.is_dir()), reverse=True)[:limit] if root.is_dir() else []
    out = []
    for run in runs:
        # run_gpu_queue.ps1 writes these with Windows PowerShell's UTF-8 BOM.
        summary = _read_json_bom(run / "summary.json", None)
        planned = _read_json_bom(run / "queue.json", {})
        try:
            log = (run / "queue.log").read_text(encoding="utf-8-sig", errors="replace").splitlines()[-12:]
        except OSError:
            log = []
        if summary:
            jobs = [
                {
                    "id": j.get("id"),
                    "repo": j.get("repo"),
                    "outcome": j.get("outcome"),
                    "minutes": int(j.get("minutes") or 0),
                    "hours": float(j.get("hours") or 0),
                    "new_onnx": list(j.get("new_onnx") or []),
                }
                for j in summary.get("jobs", [])
            ]
        else:
            jobs = [
                {
                    "id": j.get("id"),
                    "repo": j.get("repo"),
                    "outcome": "no summary",
                    "minutes": 0,
                    "hours": float(j.get("hours") or 0),
                    "new_onnx": [],
                }
                for j in planned.get("jobs", [])
            ]
        out.append(
            {
                "stamp": run.name,
                "queue": (summary or {}).get("queue") or planned.get("name"),
                "has_summary": bool(summary),
                "jobs": jobs,
                "log": log,
            }
        )
    return json.loads(json.dumps(out))


def build_queue() -> Path:
    """Write queue.json: the training jobs plus which `requires` paths are missing right now."""
    import json

    source = sc.CONFIG / "train_jobs.json"
    jobs = json.loads(source.read_text(encoding="utf-8")).get("jobs", []) if source.exists() else []
    for job in jobs:
        job["missing"] = [p for p in job.get("requires", []) if not (sc.WORKSPACE / p).exists()]
    cloud_cfg = sc.load_json(sc.REPO / "scripts" / "gcp" / "cloud_jobs.json", {})
    cloud = cloud_cfg.get("jobs", [])
    cloud_keys = (
        "id",
        "label",
        "repo",
        "source",
        "extra_repos",
        "device",
        "cwd",
        "setup",
        "command",
        "hours",
        "timeout_grace_minutes",
        "self_limiting",
        "stop_file",
        "artifacts",
    )
    cloud_jobs = [{key: job.get(key) for key in cloud_keys if job.get(key) is not None} for job in cloud]
    cloud_settings = {k: v for k, v in cloud_cfg.get("defaults", {}).items() if not k.startswith("_")}
    behaviors = sc.load_json(sc.CONFIG / "behaviors.json", {}).get("behaviors", [])
    for item in behaviors:
        item["urgency"] = round((item.get("importance") or 0) * (100 - (item.get("quality") or 0)) / 10)
    behaviors.sort(key=lambda item: -item["urgency"])
    out = sc.OUT / "queue.json"
    payload = {
        "generated": dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds"),
        "jobs": jobs,
        "cloud_jobs": cloud_jobs,
        "cloud_settings": cloud_settings,
        "discovered": discover_trainers(sc.WORKSPACE, jobs, cloud_jobs),
        "behaviors": behaviors,
        "past_runs": _past_runs(),
    }
    out.write_text(json.dumps(payload, indent=1) + "\n", encoding="utf-8")
    blocked = sum(1 for job in jobs if job["missing"])
    new = sum(1 for item in payload["discovered"] if not item["in_catalog"])
    print(f"queue: {len(jobs)} jobs, {blocked} blocked, {new} trainers found outside the catalog -> {out}")
    return out


# Folders a trainer never lives in (engines, envs, outputs); pruned while walking a repo.
_DISCOVER_SKIP = {
    ".git",
    ".venv",
    "venv",
    "node_modules",
    "__pycache__",
    ".pytest_cache",
    ".ruff_cache",
    "site-packages",
    "Library",
    "Temp",
    "Obj",
    "obj",
    "bin",
    "Build",
    "Builds",
    "Binaries",
    "Intermediate",
    "Saved",
    "DerivedDataCache",
    "Content",
    "Plugins",
    "Packages",
    "ProjectSettings",
    "UserSettings",
    "Assets",
    "runs",
    "checkpoints",
    "logs",
    "models",
    "Models",
    "results",
    "wandb",
    "SCREENSHOTS",
    "web",
    "wwwroot",
    "tests",
    "test",
    "docs",
    "BLENDER",
    ".local",
    "dist",
    "archive",
    "external",
    "third_party",
    "vendor",
}
_DISCOVER_KINDS = (
    ("cloud launcher", ("cloud-train.ps1",)),
    ("queue runner", ("overnight.py", "queue_runner.py", "run_unattended.py", "train_queue.ps1", "train-loop.ps1")),
)
_DISCOVER_DEPTH = 4


def _trainer_kind(name: str) -> str | None:
    lower = name.lower()
    for kind, names in _DISCOVER_KINDS:
        if lower in names:
            return kind
    if lower.endswith(".py") and (lower.startswith("queue") or lower.endswith("_queue.py")):
        return "queue runner"
    if lower.endswith(".py") and lower.startswith("training_"):
        return None  # reports and montages about training, not trainers
    if lower.endswith(".py") and (lower.startswith("train") or lower in ("ppo.py", "gpu_ppo.py")):
        return "trainer"
    if lower.endswith(".ps1") and lower.startswith("run-extended"):
        return "queue runner"
    return None


def _job_text(job: dict) -> str:
    """Everything in a job that can name a file: cwd + command + source, slashes normalised, -m modules as paths."""
    text = " ".join(str(job.get(key) or "") for key in ("cwd", "command", "source", "setup")).replace("\\", "/")
    modules = [token.replace(".", "/") + ".py" for token in text.split() if token.count(".") >= 1 and "/" not in token]
    return text + " " + " ".join(modules)


def _repo_files(repo_dir: Path) -> list[str]:
    """Tracked files (git's own path casing, which is what GitHub links need); a plain walk when it is not a repo."""
    import os

    try:
        out = subprocess.run(
            ["git", "-C", str(repo_dir), "ls-files"],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=60,
        )
        if out.returncode == 0:
            return [line for line in out.stdout.splitlines() if line]
    except (OSError, subprocess.SubprocessError):
        pass
    files = []
    for root, dirs, names in os.walk(repo_dir):
        rel_root = Path(root).relative_to(repo_dir)
        dirs[:] = (
            []
            if len(rel_root.parts) >= _DISCOVER_DEPTH
            else [d for d in dirs if d not in _DISCOVER_SKIP and not d.startswith(".")]
        )
        files += [(rel_root / name).as_posix() for name in names]
    return files


def discover_trainers(workspace: Path, jobs: list[dict], cloud_jobs: list[dict]) -> list[dict]:
    """Read-only scan of every sibling Po repo for trainer scripts, marked with the catalog jobs that run them.

    Nothing in the repos is written. A file counts as in the catalog when a local or cloud job of the same repo
    names it (path or file name in its command/cwd/source, or as a `python -m` module).
    """
    by_repo: dict[str, list[tuple[str, str]]] = {}
    for job in [*jobs, *cloud_jobs]:
        repo = str(job.get("repo") or job.get("source") or "").split("/")[0]
        if repo:
            by_repo.setdefault(repo, []).append((str(job.get("id") or ""), _job_text(job).lower()))

    found = []
    for repo_dir in sorted(p for p in workspace.iterdir() if p.is_dir() and p.name.startswith("Po")):
        if repo_dir.name == sc.REPO.name:
            continue  # this repo's own tools (UNITE reference trainer) are not a game's training
        for rel in _repo_files(repo_dir):
            parts = rel.split("/")
            skipped = any(part in _DISCOVER_SKIP or part.startswith(".") for part in parts[:-1])
            if skipped or len(parts) > _DISCOVER_DEPTH + 1:
                continue
            name = parts[-1]
            kind = _trainer_kind(name)
            if kind is None:
                continue
            # Windows folders are case-insensitive (PoBox `training` vs git `Training`): match without case.
            low, low_name = rel.lower(), name.lower()
            ids = [
                jid
                for jid, text in by_repo.get(repo_dir.name, [])
                if low in text or f"/{low_name}" in text or f" {low_name}" in text or text.startswith(low_name)
            ]
            if kind == "cloud launcher":  # the repo's own cloud launcher is covered by any cloud job for that repo
                ids += [str(c.get("id")) for c in cloud_jobs if c.get("repo") == repo_dir.name]
            found.append(
                {"repo": repo_dir.name, "path": rel, "kind": kind, "in_catalog": bool(ids), "job_ids": sorted(set(ids))}
            )
    return found


def build_benchmark() -> Path | None:
    """Copy the newest run_benchmarks.ps1 summary into benchmark_last.json (the hub's "Latest benchmark attempt")."""
    import json

    root = sc.HERE / ".local" / "benchmarks"
    runs = sorted((p for p in root.iterdir() if p.is_dir()), key=lambda p: p.name) if root.is_dir() else []
    run = next((p for p in reversed(runs) if (p / "summary.json").exists()), None)
    if run is None:
        print("benchmark: no recorded attempt yet")
        return None
    try:
        raw = json.loads((run / "summary.json").read_text(encoding="utf-8-sig"))
    except (OSError, ValueError) as error:
        print(f"benchmark: could not read {run.name}/summary.json: {error}")
        return None
    items = raw if isinstance(raw, list) else [raw] if isinstance(raw, dict) else []
    results = []
    for item in items:
        if not isinstance(item, dict):
            continue
        detail = item.get("Detail")
        results.append(
            {
                "repo": str(item.get("Repo") or "Unknown"),
                "result": str(item.get("Result") or "unknown"),
                "seconds": int(item.get("Seconds") or 0),
                "detail": detail if isinstance(detail, str) else "",
            }
        )
    stamp = run.name
    try:
        stamp = dt.datetime.strptime(run.name, "%Y-%m-%d_%H%M").strftime("%Y-%m-%d %H:%M")
    except ValueError:
        pass
    out = sc.OUT / "benchmark_last.json"
    out.write_text(json.dumps({"stamp": stamp, "results": results}, indent=1) + "\n", encoding="utf-8")
    print(f"benchmark: {run.name}, {len(results)} result(s) -> {out}")
    return out


def build_speed() -> Path:
    """Training speed (/global/speed): refresh unite/speed/runs.jsonl from this machine's run folders and the
    Google Cloud bucket (speed_ledger.py collect; the bucket is skipped without gcloud), then summarise it per place
    (a machine + backend: one laptop's GPU and CPU are two places) into speed.json."""
    import json
    import statistics

    _run(str(UNITE / "tools" / "speed_ledger.py"), "collect")
    ledger = UNITE / "speed" / "runs.jsonl"
    runs = (
        [json.loads(line) for line in ledger.read_text(encoding="utf-8").splitlines() if line.strip()]
        if ledger.exists()
        else []
    )
    jobs = sc.load_json(sc.REPO / "scripts" / "gcp" / "cloud_jobs.json", {})
    usd_per_hour = ((jobs.get("defaults") or {}).get("profiles") or {}).get("cpu", {}).get("approx_usd_per_hour")

    places: dict[tuple[str, str], list[dict]] = {}
    for r in runs:
        backend = (r.get("backend") or {}).get("name") or "cpu"
        places.setdefault((r["machine"]["name"], backend), []).append(r)
    summary = []
    for (name, backend), rs in places.items():
        sps = [r["steps_per_s"] for r in rs if r.get("steps_per_s")]
        med = statistics.median(sps) if sps else 0.0
        m = max(rs, key=lambda r: len(json.dumps(r["machine"])))["machine"]  # the most complete description
        cloud = m.get("kind") == "cloud"
        hours_10m = 1e7 / med / 3600 if med else None
        summary.append(
            {
                "name": name,
                "backend": backend,
                "kind": m.get("kind"),
                "cpu": m.get("cpu"),
                "logicalCores": m.get("logical_cores"),
                "ramGb": m.get("ram_gb"),
                "gpu": m.get("gpu"),
                "cloudMachineType": (m.get("cloud") or {}).get("machine_type"),
                "zone": (m.get("cloud") or {}).get("zone"),
                "runs": len(rs),
                "envSteps": sum(r["env_steps"] for r in rs),
                "hours": round(sum(r["wall_s"] for r in rs) / 3600, 2),
                "medianStepsPerS": round(med, 1),
                "bestStepsPerS": round(max(sps), 1) if sps else 0.0,
                "hoursPer10M": round(hours_10m, 2) if hours_10m else None,
                "usdPer10M": (
                    round(hours_10m * usd_per_hour, 3)
                    if cloud and hours_10m and usd_per_hour
                    else (0.0 if not cloud else None)
                ),
                "lastUsed": max((r.get("finished") or r.get("started") or "") for r in rs) or None,
                "derivedRuns": sum(1 for r in rs if r.get("derived")),
            }
        )
    summary.sort(key=lambda p: -p["medianStepsPerS"])
    rows = [
        {
            "runId": r["run_id"],
            "place": r["machine"]["name"],
            "backend": (r.get("backend") or {}).get("name") or "cpu",
            "creature": r.get("creature"),
            "skill": r.get("skill"),
            "numEnvs": r.get("num_envs"),
            "envSteps": r["env_steps"],
            "wallS": r["wall_s"],
            "stepsPerS": r["steps_per_s"],
            "started": r.get("started") or r.get("finished"),
            "derived": bool(r.get("derived")),
            "source": r.get("source"),
        }
        for r in sorted(runs, key=lambda r: -r["steps_per_s"])
    ]
    out = sc.write_json(
        sc.OUT / "speed.json",
        {
            "generated": dt.datetime.now().astimezone().isoformat(timespec="seconds"),
            "ledger": "unite/speed/runs.jsonl",
            "cloudUsdPerHour": usd_per_hour,
            "places": summary,
            "runs": rows,
        },
    )
    print(f"  wrote {out.relative_to(sc.REPO)} ({len(summary)} places, {len(rows)} runs)")
    return out


def main() -> int:
    parser = argparse.ArgumentParser(description="Refresh the GLOBAL data snapshot the app serves.")
    steps = ["fleet", "rl", "unite", "gallery", "queue", "brains", "benchmark", "speed", "contracts"]
    parser.add_argument("--only", choices=steps, help="run a single step")
    parser.add_argument("--no-gh", action="store_true", help="skip GitHub CI lookups (offline / rate limited)")
    args = parser.parse_args()

    sc.OUT.mkdir(parents=True, exist_ok=True)
    only = args.only

    if only in (None, "fleet"):
        _run("collect_fleet.py", *(["--no-gh"] if args.no_gh else []))
    if only in (None, "rl"):
        _run("collect_rl_facts.py")
        _run("record_rl_history.py")
    if only in (None, "unite"):
        build_unite()
    if only in (None, "unite", "gallery"):
        import shutil

        has_deps = (
            subprocess.run(
                [sys.executable, "-c", "import mujoco, onnxruntime, PIL, numpy"], capture_output=True
            ).returncode
            == 0
        )
        if has_deps:
            _run("unite_gallery.py")
        elif shutil.which("uv"):
            # Only what the gallery imports, not the tools project (whose torch has no win_arm64 wheel: a
            # `--project` run there left an empty unite/tools/.venv and skipped the gallery, so a new model
            # never reached gallery.json). On Windows ARM the x64 Python, as the trainer and the app's tools use.
            import platform

            python = (
                "cpython-3.12-windows-x86_64-none"
                if sys.platform == "win32" and platform.machine().upper() == "ARM64"
                else "3.12"
            )
            pins = json.loads((sc.REPO / "unite" / "python-pins.json").read_text(encoding="utf-8"))["packages"]
            packages = [
                f"{name}=={pins[name]}" for name in ("mujoco", "numpy", "onnxruntime", "pillow", "pyyaml", "onnx")
            ]
            print("\n== uv run unite_gallery.py", flush=True)
            subprocess.run(
                [
                    "uv",
                    "run",
                    "--no-project",
                    "--python",
                    python,
                    *[arg for p in packages for arg in ("--with", p)],
                    "python",
                    str(sc.REPO / "scripts" / "global" / "unite_gallery.py"),
                ],
                cwd=sc.REPO,
                check=False,
            )
        else:
            _run("unite_gallery.py")
    if only in (None, "queue"):
        build_queue()
    if only in (None, "brains"):
        build_brains.write()
    if only in (None, "benchmark"):
        build_benchmark()
    if only in (None, "speed"):
        build_speed()
    if only in (None, "unite", "gallery", "brains", "contracts"):
        annotate_contract_majors()

    print("\nDone. Restart the app (or reload /global) to see the new snapshot.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
