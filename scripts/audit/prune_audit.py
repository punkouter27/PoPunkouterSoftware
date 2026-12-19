#!/usr/bin/env python3
"""Safe-cleanup dry-run manifest generator and archival quarantine tool.

Guardrails enforced on every deletion candidate:
  1. Dry-run manifest generation first (--dry-run, default) — never mutates disk.
  2. Explicit allowlist protection (scripts/audit/allowlist.json) for active training
     checkpoints, canonical UNITE tools, dynamic web assets, and transitive CVE pins.
  3. Archival quarantine (--quarantine) into .quarantine/<YYYYMMDD-HHMMSS>/ with a
     rollback-manifest.json recording SHA-256 hashes and original paths prior to any
     permanent removal.

Usage:
  python scripts/audit/prune_audit.py --dry-run
  python scripts/audit/prune_audit.py --quarantine
  python scripts/audit/prune_audit.py --check
"""

from __future__ import annotations

import argparse
import fnmatch
import hashlib
import json
import os
import pathlib
import re
import shutil
import subprocess
import sys
import time
from typing import Any

HERE = pathlib.Path(__file__).resolve().parent
REPO = HERE.parents[1]
ALLOWLIST_PATH = HERE / "allowlist.json"
QUARANTINE_ROOT = REPO / ".quarantine"

# Static candidate rules (relative to REPO). Allowlist always overrides these.
# Order parent directories before nested globs so sizes are never double-counted.
CANDIDATE_RULES: list[dict[str, Any]] = [
    {"id": "gcp-run-artifacts", "glob": "scripts/gcp/runs/*", "category": "cloud-run-artifacts"},
    {"id": "duplicate-tools-venv", "path": "unite/tools/.venv", "category": "duplicate-venv"},
    {"id": "committed-unite-runs", "glob": "unite/runs/*", "category": "obsolete-checkpoints"},
    {"id": "unite-reports", "glob": "unite/reports/*", "category": "tracked-report-gifs"},
    {"id": "api-logs", "path": "src/PoPunkouterSoftware.Api/logs", "category": "unrotated-logs"},
    {
        "id": "stale-history-snapshots",
        "glob": "src/PoPunkouterSoftware.Api/App_Data/global/history/snapshots/*.json",
        "category": "stale-snapshots",
    },
    {"id": "stale-run-dev-pid", "path": ".run-dev.pid", "category": "runtime-cache"},
    {"id": "stale-pytest-cache-root", "path": ".pytest_cache", "category": "runtime-cache"},
    {"id": "stale-pytest-cache-global", "path": "scripts/global/.pytest_cache", "category": "runtime-cache"},
]

# A run name ends in its attempt tag: _q1206c, _v11, _20261205_172717 (optionally _portable).
RUN_TAG = re.compile(r"(_portable)?(_q\w+|_v\d+|_\d{8}_\d{6})?(_portable)?$")
SHOT_DATE = re.compile(r"^(\d{6})-")


def load_allowlist(path: pathlib.Path = ALLOWLIST_PATH) -> dict[str, Any]:
    return json.loads(path.read_text(encoding="utf-8"))


def norm_rel(path: pathlib.Path, repo: pathlib.Path = REPO) -> str:
    return path.resolve().relative_to(repo.resolve()).as_posix()


def is_allowlisted(rel: str, allowlist: dict[str, Any]) -> bool:
    rel_clean = rel.strip("/")
    for protected in allowlist.get("protectedPaths", []):
        p = protected.strip("/")
        if rel_clean == p or rel_clean.startswith(p + "/") or p.startswith(rel_clean + "/"):
            return True
    return any(fnmatch.fnmatch(rel_clean, pat) for pat in allowlist.get("protectedGlobs", []))


def path_stats(target: pathlib.Path) -> tuple[int, int]:
    if target.is_file():
        return 1, target.stat().st_size
    files = 0
    total = 0
    for child in target.rglob("*"):
        if child.is_file():
            files += 1
            try:
                total += child.stat().st_size
            except OSError:
                pass
    return files, total


def sha256_file(path: pathlib.Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def git_tracked_set(repo: pathlib.Path = REPO) -> set[str]:
    proc = subprocess.run(["git", "-C", str(repo), "ls-files"], capture_output=True, text=True, encoding="utf-8")
    if proc.returncode != 0:
        return set()
    return set(proc.stdout.splitlines())


def _is_pid_alive(pid: int) -> bool:
    """Return True if a process with `pid` is currently running."""
    if pid <= 0:
        return False
    if os.name == "nt":
        try:
            proc = subprocess.run(
                ["tasklist", "/FI", f"PID eq {pid}", "/NH"],
                stdin=subprocess.DEVNULL,
                capture_output=True,
                text=True,
                timeout=5,
            )
            return str(pid) in (proc.stdout or "")
        except (OSError, subprocess.SubprocessError):
            return False
    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


def _pid_file_is_live(pid_path: pathlib.Path) -> bool:
    """Return True if `pid_path` exists and points to a live process."""
    try:
        raw = pid_path.read_text(encoding="utf-8").strip()
        return raw.isdigit() and _is_pid_alive(int(raw))
    except OSError:
        return False


def discover_candidates(
    repo: pathlib.Path = REPO,
    allowlist: dict[str, Any] | None = None,
    *,
    include_venvs: bool = False,
) -> list[dict[str, Any]]:
    al = allowlist or load_allowlist()
    tracked = git_tracked_set(repo)
    seen: set[str] = set()
    candidates: list[dict[str, Any]] = []

    def add_candidate(target: pathlib.Path, rule_id: str, category: str) -> None:
        if not target.exists():
            return
        if rule_id == "duplicate-tools-venv" and not include_venvs:
            return
        if rule_id == "stale-run-dev-pid" and _pid_file_is_live(target):
            return
        rel = norm_rel(target, repo)
        if rel in seen or is_allowlisted(rel, al):
            return
        # Skip if an already-added parent directory covers this path.
        if any(rel.startswith(parent + "/") for parent in seen):
            return
        seen.add(rel)
        files, size_bytes = path_stats(target)
        is_tracked = rel in tracked or any(t.startswith(rel + "/") for t in tracked)
        candidates.append(
            {
                "id": rule_id,
                "path": rel,
                "category": category,
                "isDir": target.is_dir(),
                "files": files,
                "sizeBytes": size_bytes,
                "sizeMB": round(size_bytes / (1024 * 1024), 2),
                "gitTracked": is_tracked,
            }
        )

    # 1. Static rules (order matters so parent folders take precedence cleanly only when explicit)
    for rule in CANDIDATE_RULES:
        if "path" in rule:
            add_candidate(repo / rule["path"], rule["id"], rule["category"])
        elif "glob" in rule:
            for match in sorted(repo.glob(rule["glob"])):
                add_candidate(match, rule["id"], rule["category"])

    # 2. SCREENSHOTS: only the newest review set(s) stay (scripts/screenshots.ps1 writes YYMMDD-<name>.*).
    shots = repo / "SCREENSHOTS"
    if shots.is_dir():
        dated = {m.group(1) for p in shots.iterdir() if (m := SHOT_DATE.match(p.name))}
        keep = set(sorted(dated)[-int(al.get("keepScreenshotDates", 1)) :]) if dated else set()
        for p in sorted(shots.iterdir()):
            m = SHOT_DATE.match(p.name)
            if m and m.group(1) not in keep:
                add_candidate(p, "superseded-screenshots", "obsolete-screenshots")

    # 3. Local behaviour runs: keep published brains, the newest attempt of each skill and recent runs.
    runs_dir = repo / "unite" / "behaviour_runs"
    if runs_dir.is_dir():
        for run in superseded_runs(repo, runs_dir, al):
            add_candidate(run, "superseded-behaviour-run", "superseded-smoke-runs")

    # 4. Cloud runs: prune old failed/empty runs and older attempts per (creature, skill).
    cloud_dir = repo / "unite" / "cloud_runs"
    if cloud_dir.is_dir():
        for run in superseded_cloud_runs(repo, cloud_dir, al):
            add_candidate(run, "superseded-cloud-run", "superseded-cloud-runs")

    return candidates


def cloud_run_skill(run: pathlib.Path) -> tuple[str, str] | None:
    """(creature, skill) from policy.json (direct or one level nested), or None if failed/empty."""
    candidates = [run / "policy.json", *sorted(run.glob("*/policy.json"))]
    for pol_path in candidates:
        if not pol_path.is_file():
            continue
        try:
            pol = json.loads(pol_path.read_text(encoding="utf-8"))
            if pol.get("skill") and pol.get("creature"):
                return str(pol["creature"]), str(pol["skill"])
        except (OSError, ValueError):
            pass
    return None


def superseded_cloud_runs(repo: pathlib.Path, cloud_dir: pathlib.Path, al: dict[str, Any]) -> list[pathlib.Path]:
    runs = sorted((p for p in cloud_dir.iterdir() if p.is_dir()), key=lambda p: p.stat().st_mtime)
    published = published_brains(repo)
    cutoff = time.time() - float(al.get("activeRunMaxAgeHours", 48)) * 3600
    newest: dict[tuple[str, str], pathlib.Path] = {}
    skills: dict[pathlib.Path, tuple[str, str] | None] = {}
    for run in runs:
        sk = cloud_run_skill(run)
        skills[run] = sk
        if sk is not None:
            newest[sk] = run
    keep = set(newest.values())
    return [
        r
        for r in runs
        if (skills[r] is None or r not in keep) and r.name not in published and r.stat().st_mtime < cutoff
    ]


def run_skill(run: pathlib.Path) -> tuple[str, str]:
    """(creature, skill) from policy.json, else from the run name without its attempt tag."""
    try:
        pol = json.loads((run / "policy.json").read_text(encoding="utf-8"))
        if pol.get("skill") and pol.get("creature"):
            return pol["creature"], pol["skill"]
    except (OSError, ValueError):
        pass
    return "", RUN_TAG.sub("", run.name)


def published_brains(repo: pathlib.Path) -> set[str]:
    try:
        index = json.loads((repo / "unite" / "brains.json").read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return set()
    names = {m for m in re.findall(r'"name":\s*"([^"]+)"', json.dumps(index))}
    return names | {n.removesuffix("_portable") for n in names}


def superseded_runs(repo: pathlib.Path, runs_dir: pathlib.Path, al: dict[str, Any]) -> list[pathlib.Path]:
    runs = sorted((p for p in runs_dir.iterdir() if p.is_dir()), key=lambda p: p.stat().st_mtime)
    published = published_brains(repo)
    cutoff = time.time() - float(al.get("activeRunMaxAgeHours", 48)) * 3600
    newest: dict[tuple[str, str], pathlib.Path] = {}
    for run in runs:  # oldest first, so the last one written per skill wins
        newest[run_skill(run)] = run
    keep = set(newest.values())
    return [r for r in runs if r not in keep and r.name not in published and r.stat().st_mtime < cutoff]


def quarantine_candidates(
    candidates: list[dict[str, Any]],
    repo: pathlib.Path = REPO,
    quarantine_base: pathlib.Path | None = None,
) -> pathlib.Path:
    stamp = time.strftime("%Y%m%d-%H%M%S")
    dest_root = (quarantine_base or (repo / ".quarantine")) / stamp
    dest_root.mkdir(parents=True, exist_ok=True)
    records: list[dict[str, Any]] = []

    for item in candidates:
        src = repo / item["path"]
        if not src.exists():
            continue
        dst = dest_root / item["path"]
        dst.parent.mkdir(parents=True, exist_ok=True)
        digest = sha256_file(src) if src.is_file() else None
        shutil.move(str(src), str(dst))
        records.append(
            {
                **item,
                "quarantinedTo": norm_rel(dst, repo) if dst.is_relative_to(repo) else str(dst),
                "sha256": digest,
            }
        )

    manifest = {
        "quarantinedAtUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "count": len(records),
        "totalMB": round(sum(r["sizeBytes"] for r in records) / (1024 * 1024), 2),
        "items": records,
    }
    manifest_path = dest_root / "rollback-manifest.json"
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    return manifest_path


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Safe-cleanup dry-run manifest and archival quarantine.")
    mode = ap.add_mutually_exclusive_group()
    mode.add_argument(
        "--dry-run",
        action="store_true",
        default=True,
        help="Print manifest without moving files (default).",
    )
    mode.add_argument(
        "--quarantine",
        action="store_true",
        help="Move non-allowlisted candidates into .quarantine/<timestamp>/.",
    )
    mode.add_argument("--check", action="store_true", help="Exit non-zero if any git-tracked dead candidate exists.")
    ap.add_argument("--manifest", type=pathlib.Path, help="Optional path to write JSON manifest.")
    ap.add_argument(
        "--include-venvs",
        action="store_true",
        help="Include duplicate virtual environments (e.g., unite/tools/.venv) as candidates.",
    )
    args = ap.parse_args(argv)

    al = load_allowlist()
    candidates = discover_candidates(REPO, al, include_venvs=args.include_venvs)
    total_mb = round(sum(c["sizeBytes"] for c in candidates) / (1024 * 1024), 2)
    payload = {
        "mode": "quarantine" if args.quarantine else ("check" if args.check else "dry-run"),
        "candidateCount": len(candidates),
        "totalMB": total_mb,
        "candidates": candidates,
    }

    if args.manifest:
        args.manifest.parent.mkdir(parents=True, exist_ok=True)
        args.manifest.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")

    if args.quarantine:
        if not candidates:
            print("Quarantine: 0 candidates (nothing moved).")
            return 0
        rb = quarantine_candidates(candidates, REPO)
        print(f"Quarantined {len(candidates)} candidate(s) ({total_mb:.2f} MB) -> {rb}")
        return 0

    if args.check:
        tracked_offenders = [c for c in candidates if c["gitTracked"]]
        if tracked_offenders:
            print(f"FAIL: {len(tracked_offenders)} git-tracked dead candidate(s) found:", file=sys.stderr)
            for c in tracked_offenders:
                print(f"  - {c['path']} ({c['category']}, {c['sizeMB']} MB)", file=sys.stderr)
            return 1
        print(f"Prune audit OK (0 git-tracked dead candidates; {len(candidates)} local untracked candidates).")
        return 0

    print(json.dumps(payload, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
