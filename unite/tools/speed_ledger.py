"""The training-speed ledger: every UNITE training run on every machine (laptops, PCs, Google Cloud VMs), with its
env steps per second, so the owner can see where training is fastest (site: More › Training speed).

    python tools/speed_ledger.py collect            # add this machine's runs + the Google Cloud bucket's runs
    python tools/speed_ledger.py collect --no-cloud # this machine only (no gcloud needed)
    python tools/speed_ledger.py show               # the ledger as a table, fastest first

The ledger is unite/speed/runs.jsonl, one run per line, committed to git (like each repo's benchmark/history.json)
so runs from several laptops meet in one file: run `collect` on each laptop and sync. A row is keyed by run id.

Where a row comes from, best first:
  1. speed.json in the run folder, written by unite_train.py since 2026-12-01 (exact machine: machine_info.py).
  2. Older runs: train_log.csv (env_steps and wall_s of the last row). The machine is this computer when the run
     folder is not in git (made here), a Google Cloud 8-vCPU Spot VM for bucket runs (SUMMARY.txt, progress.log),
     and "not recorded" otherwise. Such rows carry "derived": true.
Steps per second is training throughput (rollouts + updates) for one session; it depends on the backend, the number
of parallel envs and the creature, so the page shows those next to it.
"""

from __future__ import annotations

import argparse
import csv
import io
import json
import re
import shutil
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import machine_info  # noqa: E402

UNITE = Path(__file__).resolve().parent.parent
REPO = UNITE.parent
LEDGER = UNITE / "speed" / "runs.jsonl"
RUN_ROOTS = [UNITE / "runs", UNITE / "behaviour_runs", UNITE / "cloud_runs", *sorted((UNITE / "tasks").glob("*/runs"))]
BUCKET = "gs://po-rl-training-7106-jobs/jobs"
CLOUD_JOBS = REPO / "scripts" / "gcp" / "cloud_jobs.json"
UNRECORDED = {"name": "Machine not recorded (before speed tracking)", "kind": "unknown"}
TASK_CREATURE = {"poboxunreal": "unitree_r1_a5"}  # task folders whose trainer has one creature


def _skill_from_name(run_id: str) -> str | None:
    """bhv_r1_stand_..., stand_r1_gpu10, footwork_r1_release -> the skill word, when the name has one."""
    for skill in ("stand", "walk", "footwork", "head"):
        if re.search(rf"(^|_){skill}(_|$)", run_id):
            return skill
    return None


# ---------------------------------------------------------------- reading runs


def _log_totals(text: str) -> tuple[int, float, float] | None:
    """(env_steps, wall_s, steps_per_s) from a train_log.csv with env_steps and wall_s columns, else None.
    Speed is the slope between the first and last rows: a run continued from a checkpoint starts env_steps where it
    left off but its wall clock at 0, so last/last would overstate it; the slope also skips iteration 1's warm-up."""
    rows = list(csv.DictReader(io.StringIO(text)))
    if not rows or "env_steps" not in rows[0] or "wall_s" not in rows[0]:
        return None
    try:
        first, last = rows[0], rows[-1]
        s0, w0 = float(first["env_steps"]), float(first["wall_s"])
        s1, w1 = float(last["env_steps"]), float(last["wall_s"])
    except (TypeError, ValueError):
        return None
    if s1 <= 0 or w1 <= 0:
        return None
    if len(rows) > 1 and w1 > w0 and s1 > s0:
        sps = (s1 - s0) / (w1 - w0)
    else:
        sps = s1 / w1
    return int(s1), w1, sps


def _card(folder: Path) -> dict:
    for p in folder.glob("*.training.json"):
        try:
            return json.loads(p.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            pass
    return {}


def _in_git(path: Path) -> bool:
    r = subprocess.run(
        ["git", "-C", str(REPO), "ls-files", "--error-unmatch", str(path)], capture_output=True, text=True, check=False
    )
    return r.returncode == 0


def _row(
    run_id: str,
    source: str,
    tot: tuple[int, float, float],
    machine: dict,
    *,
    creature=None,
    skill=None,
    backend=None,
    num_envs=None,
    started=None,
    derived=True,
) -> dict:
    steps, wall, sps = tot
    return {
        "run_id": run_id,
        "source": source,
        "derived": derived,
        "started": started,
        "creature": creature,
        "skill": skill,
        "backend": backend or {"name": "cpu"},
        "num_envs": num_envs,
        "env_steps": steps,
        "wall_s": round(wall, 1),
        "steps_per_s": round(sps, 1),
        "machine": machine,
    }


def local_runs(this_machine: dict) -> list[dict]:
    out = []
    for root in RUN_ROOTS:
        if not root.is_dir():
            continue
        for folder in sorted(p for p in root.iterdir() if p.is_dir()):
            sp = folder / "speed.json"
            if sp.exists():
                rec = json.loads(sp.read_text(encoding="utf-8"))
                rec.update(source=f"{folder.relative_to(REPO).as_posix()}/speed.json", derived=False)
                out.append(rec)
                continue
            log = folder / "train_log.csv"
            if not log.exists():
                continue
            tot = _log_totals(log.read_text(encoding="utf-8", errors="replace"))
            if not tot:
                continue
            card = _card(folder)
            tr = card.get("trainer", {})
            run_file = folder / "run.json"
            run = json.loads(run_file.read_text(encoding="utf-8")) if run_file.exists() else {}
            hw = str(run.get("hardware") or tr.get("hardware") or "")
            console = folder.parent / f"{folder.name}.console.log"  # a run stopped before run.json: its console log
            if not hw and console.exists() and "Warp" in console.read_text(encoding="utf-8", errors="replace")[:4000]:
                hw = f"{this_machine['host']} MuJoCo Warp (from {console.name})"
            backend = tr.get("backend") or ({"name": "warp", "detail": hw} if "Warp" in hw else {"name": "cpu"})
            made_here = not _in_git(log) or (hw.split(" ", 1)[0] == this_machine["host"])
            cloud = root.name == "cloud_runs"
            machine = this_machine if made_here and not cloud else _cloud_machine(None, None) if cloud else UNRECORDED
            skill = card.get("skill")
            import datetime as _dt

            mtime = _dt.datetime.fromtimestamp(log.stat().st_mtime, _dt.timezone.utc)
            started = (mtime - _dt.timedelta(seconds=tot[1])).isoformat(timespec="seconds")  # last write - duration
            out.append(
                _row(
                    folder.name,
                    f"{folder.relative_to(REPO).as_posix()}/train_log.csv",
                    tot,
                    machine,
                    started=started,
                    creature=card.get("creature") or TASK_CREATURE.get(root.parent.name),
                    skill=(skill.get("name") if isinstance(skill, dict) else skill or _skill_from_name(folder.name)),
                    backend=backend,
                    num_envs=tr.get("num_envs") or run.get("num_envs"),
                )
            )
    return out


def _cloud_machine(summary: str | None, progress: str | None) -> dict:
    zone = None
    if summary and (m := re.search(r"^device\s*:\s*\S+ on \S+ \(([^)]+)\)", summary, re.M)):
        zone = m.group(1)
    vcpu = ram = None
    if progress and (m := re.search(r"CPU:\s*(\d+) vCPU,\s*(\d+) GB RAM", progress)):
        vcpu, ram = int(m.group(1)), int(m.group(2))
    return {
        "name": f"Google Cloud {vcpu or 8}-vCPU Spot VM",
        "kind": "cloud",
        "cpu": None,
        "logical_cores": vcpu or 8,
        "ram_gb": ram,
        "gpu": None,
        "cloud": {
            "provider": "gcp",
            "machine_type": None,
            "zone": zone,
            "note": "type not recorded before 2026-12-01; first choice is c2d-highcpu-8",
        },
    }


def _gcloud() -> str | None:
    """gcloud on PATH (gcloud.cmd on Windows: a bare 'gcloud' there is a shell script CreateProcess cannot run), else
    the default Windows install (not on PATH on this PC)."""
    import os

    found = shutil.which("gcloud.cmd" if os.name == "nt" else "gcloud")
    if found:
        return found
    win = Path(os.environ.get("LOCALAPPDATA", "")) / "Google/Cloud SDK/google-cloud-sdk/bin/gcloud.cmd"
    return str(win) if win.exists() else None


def _gs(gcloud: str, *args: str) -> str:
    r = subprocess.run([gcloud, "storage", *args], capture_output=True, text=True, check=False, timeout=120)
    return r.stdout if r.returncode == 0 else ""


def cloud_runs() -> list[dict]:
    g = _gcloud()
    if not g:
        print("  gcloud not found: skipping the bucket (use --no-cloud to silence)")
        return []
    listing = _gs(g, "ls", "-r", f"{BUCKET}/")
    files = [line.strip() for line in listing.splitlines() if line.strip() and not line.strip().endswith(":")]
    jobs: dict[str, list[str]] = {}
    for f in files:
        rel = f[len(BUCKET) + 1 :]
        jobs.setdefault(rel.split("/", 1)[0], []).append(f)
    out = []
    for job, paths in sorted(jobs.items()):
        speed = [p for p in paths if p.endswith("/speed.json")]
        if speed:
            rec = json.loads(_gs(g, "cat", speed[0]) or "{}")
            if rec:
                rec.update(source=speed[0], derived=False)
                out.append(rec)
                continue
        logs = [p for p in paths if p.endswith("/train_log.csv")]
        if not logs:
            continue
        tot = _log_totals(_gs(g, "cat", logs[0]))
        if not tot:
            continue
        summary = _gs(g, "cat", f"{BUCKET}/{job}/SUMMARY.txt") if f"{BUCKET}/{job}/SUMMARY.txt" in paths else None
        progress = _gs(g, "cat", f"{BUCKET}/{job}/progress.log") if f"{BUCKET}/{job}/progress.log" in paths else None
        cards = [p for p in paths if p.endswith(".training.json")]
        card = json.loads(_gs(g, "cat", cards[0]) or "{}") if cards else {}
        tr = card.get("trainer", {})
        started = None
        if summary and (m := re.search(r"^started\s*:\s*(\S+)", summary, re.M)):
            started = m.group(1)
        skill = card.get("skill")
        r1_job = job.startswith(("bhv_r1_", "pbu-", "boxunreal_", "unite_r1_"))
        creature = card.get("creature") or ("unitree_r1_a5" if r1_job else None)
        out.append(
            _row(
                job,
                logs[0],
                tot,
                _cloud_machine(summary, progress),
                creature=creature,
                skill=skill.get("name") if isinstance(skill, dict) else skill or _skill_from_name(job),
                backend=tr.get("backend"),
                num_envs=tr.get("num_envs"),
                started=started,
            )
        )
    return out


# ---------------------------------------------------------------- the ledger


def load() -> list[dict]:
    if not LEDGER.exists():
        return []
    return [json.loads(line) for line in LEDGER.read_text(encoding="utf-8").splitlines() if line.strip()]


def save(rows: list[dict]) -> None:
    LEDGER.parent.mkdir(parents=True, exist_ok=True)
    rows = sorted(rows, key=lambda r: (r.get("started") or "", r["run_id"]))
    LEDGER.write_text("".join(json.dumps(r, sort_keys=True) + "\n" for r in rows), encoding="utf-8")


def collect(cloud: bool) -> int:
    me = machine_info.describe()
    local = local_runs(me)
    remote = cloud_runs() if cloud else []
    rows = {r["run_id"]: r for r in load()}
    cloud_rows = remote + [r for r in rows.values() if (r.get("machine") or {}).get("kind") == "cloud"]
    seen = {(r["env_steps"], r["wall_s"]) for r in cloud_rows}
    copies = [r for r in local if r.get("derived") and (r["env_steps"], r["wall_s"]) in seen]
    found = [r for r in local if r not in copies] + remote
    for r in copies:  # a pulled copy of a cloud run counted under its local name
        rows.pop(r["run_id"], None)
    added = updated = 0
    for r in found:
        old = rows.get(r["run_id"])
        # an exact speed.json row beats a derived one; never let a derived row overwrite an exact one
        if old is None:
            added += 1
        elif old.get("derived") is False and r.get("derived") is not False:
            continue
        elif old != r:
            updated += 1
        rows[r["run_id"]] = r
    save(list(rows.values()))
    print(f"ledger {LEDGER.relative_to(REPO).as_posix()}: {len(rows)} runs ({added} new, {updated} updated)")
    return 0


def show() -> int:
    rows = sorted(load(), key=lambda r: -r["steps_per_s"])
    for r in rows:
        be = r.get("backend") or {}
        print(
            f"{r['steps_per_s']:>10,.0f}/s  {r['machine']['name'][:44]:44s} {be.get('name', '?'):5s} "
            f"{r.get('creature') or '?':14s} {r['env_steps']:>11,} steps  {r['run_id']}"
        )
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    c = sub.add_parser("collect")
    c.add_argument("--no-cloud", action="store_true")
    sub.add_parser("show")
    a = ap.parse_args()
    return collect(not a.no_cloud) if a.cmd == "collect" else show()


if __name__ == "__main__":
    sys.exit(main())
