"""Paths and helpers shared by the GLOBAL crawlers.

The crawlers used to live in a standalone `global/` folder beside the repos and generated
static HTML. They now live in this repo and write ONE thing: the JSON snapshot under
`src/PoPunkouterSoftware.Api/App_Data/global`, which the app serves behind Microsoft sign-in.

The crawlers still read the sibling Po repos; nothing here writes to them.
"""

from __future__ import annotations

import datetime as dt
import html
import json
import os
from collections import defaultdict
from pathlib import Path

HERE = Path(__file__).resolve().parent  # <repo>/scripts/global
REPO = HERE.parents[1]  # PoPunkouterSoftware
# The workspace that holds every Po repo. Override with CODEMATT_ROOT when the repos live
# somewhere other than the parent of this clone.
WORKSPACE = Path(os.environ.get("CODEMATT_ROOT", REPO.parent)).resolve()

OUT = REPO / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "global"
DATA = OUT  # crawler output, served by /api/global/*
CONFIG = OUT / "config"  # hand-edited inputs
HIST = OUT / "history"
RL_OUT = OUT / "rl"


def load_json(path: Path, default):
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return default


def _same_but_generated(path: Path, obj) -> bool:
    """True when `path` already holds `obj` apart from its top-level `generated` timestamp (a re-crawl that found
    nothing new), so the daily refresh does not rewrite and re-commit a file whose only change is the clock."""
    if not isinstance(obj, dict) or "generated" not in obj or not path.is_file():
        return False
    try:
        old = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return False
    strip = lambda d: {k: v for k, v in d.items() if k != "generated"}  # noqa: E731
    return isinstance(old, dict) and strip(old) == strip(json.loads(json.dumps(obj, ensure_ascii=False)))


def write_json(path: Path, obj, indent: int | None = 1) -> Path:
    if _same_but_generated(path, obj):
        return path
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(obj, indent=indent, ensure_ascii=False), encoding="utf-8")
    return path


# UNITE consumers only: the Unreal apps and PoRobotTrain (owner, 2026-12-02; Unity projects are out of scope).
UNITE_REPOS = [
    "PoBasketballUnreal",
    "PoBoxUnreal",
    "PoHillKingUnreal",
    "PoOlympicUnreal",
    "PoRaceUnreal",
    "PoRobotTrain",
    "PoSlapUnreal",
]

# Tracked RL consumer estimates: (repo, engine, est. hours to a shippable brain, est. steps in billions).
RL_TRACKED_REPOS = [
    ("PoBasketballUnreal", "unreal_mujoco", 18, 2.0),
    ("PoRaceUnreal", "unreal_mujoco", 12, 0.5),
    ("PoRobotTrain", "unreal_mujoco", 5, 0.2),
    ("PoSlapUnreal", "unreal_mujoco", 18, 1.5),
]

SKIP_DIRS = {
    ".git",
    ".venv",
    "venv",
    "Library",
    "Temp",
    "Obj",
    "obj",
    "bin",
    "Logs",
    "Intermediate",
    "DerivedDataCache",
    "Saved",
    "Binaries",
    "node_modules",
    "__pycache__",
    "ThirdParty",
    "External",
    "Packages",
    "Builds",
}


def esc(s) -> str:
    return html.escape(str(s), quote=True)


def scan_onnx_timeline(repos=RL_TRACKED_REPOS, root: Path = WORKSPACE) -> tuple[list[dict], dict[str, list[str]]]:
    """Return (all_onnx_records, per_repo_dates) across tracked UNITE consumer repos."""
    records: list[dict] = []
    per_repo_dates: dict[str, list[str]] = defaultdict(list)
    for repo, stack, _, _ in repos:
        rp = root / repo
        if not rp.exists():
            continue
        for dp, dirs, files in os.walk(rp):
            dirs[:] = [d for d in dirs if d not in SKIP_DIRS and not d.startswith(".")]
            for fn in files:
                if not fn.lower().endswith(".onnx"):
                    continue
                p = Path(dp) / fn
                try:
                    st = p.stat()
                except OSError:
                    continue
                mtime = dt.datetime.fromtimestamp(st.st_mtime)
                date_str = mtime.strftime("%Y-%m-%d")
                per_repo_dates[repo].append(date_str)
                records.append(
                    {
                        "repo": repo,
                        "stack": stack,
                        "name": fn,
                        "rel": p.relative_to(root).as_posix(),
                        "kb": round(st.st_size / 1024.0, 1),
                        "mtime_iso": mtime.strftime("%Y-%m-%d %H:%M"),
                        "date": date_str,
                        "ts": st.st_mtime,
                    }
                )
    records.sort(key=lambda r: -r["ts"])
    return records, per_repo_dates
