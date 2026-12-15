"""The UNITE factory: watches every cloud training run, tests each finished brain like the robot would, keeps the
spend inside the charter's budget, and asks the owner for what only a person can give (skinned meshes, decisions).

    python scripts/global/unite_factory.py cycle          # one pass (the scheduled task runs this every cycle_minutes)
    python scripts/global/unite_factory.py status         # print the last status in plain words
    python scripts/global/unite_factory.py next           # what it would start next, and how (starts nothing)
    python scripts/global/unite_factory.py register       # Windows scheduled task: `cycle` every cycle_minutes
    python scripts/global/unite_factory.py unregister

The charter is scripts/global/unite_factory.json (owner-edited). A cycle:
  1. reads the Google Cloud bucket (scripts/gcp/cloud_jobs.json defaults): which runs train now, which finished;
  2. pulls each newly finished UNITE run into docs/unite/cloud_runs/ and runs PoRobotTrain's acceptance on its brain
     (Scripts/accept_brain.ps1: the twin, then every bring-up stage through the robot's own loop and safety guard on the
     calibrated twin) and records the verdict next to the 10-condition cloud eval;
  3. adds up what the runs cost (SUMMARY seconds x the charter's hourly rate) against the day and month caps;
  4. lists the owner's requests (charter "requests") with the files already dropped in docs/unite/intake/meshes/<id>/
     (the site's /global/factory page uploads there);
  5. reads the site's behaviours (what would train next), the charter's proposals, and every `every_days` scouts new
     robot models (listed only, never imported);
  6. writes scripts/global/.local/unite_factory/status.json (the site's /global/factory page) and appends to
     events.jsonl.
  7. when the charter says "launching": true (CPU only, owner 2026-12-14), the cloud machine is free and the budget
     has room, starts the first queued work item: the owner's order (priorities.json, from the site) first, then the
     score; site behaviours that do not pass yet, the charter's proposals, its audience creatures (built from code
     first). Recipes: the R1's guarded stand/walk recipes, adjusted after a failed attempt; small creatures from
     scratch. Each finished run's checkpoint becomes the next attempt's warm start (docs/unite/factory_seeds/).
It never touches the real robot. Python standard library only; the cloud through scripts/gcp/gcp_queue.py's
gcloud helpers.
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
import os
import re
import shutil
import subprocess
import sys
import urllib.error
import urllib.request
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]  # PoPunkouterSoftware
WORKSPACE = REPO.parent  # the sibling Po repos
CHARTER = HERE / "unite_factory.json"
STATE_DIR = HERE / ".local" / "unite_factory"
INTAKE = REPO / "docs" / "unite" / "intake" / "meshes"
CLOUD_RUNS = REPO / "docs" / "unite" / "cloud_runs"
TASK_NAME = "PoPunkouterSoftware UNITE factory"
RUN_ID = re.compile(r"^(?P<job>.+)_(?P<stamp>\d{8}_\d{6})$")
REQUEST_ID = re.compile(r"^[a-z0-9][a-z0-9_-]{0,63}$")
MAX_RECENT, MAX_RESULTS = 50, 20

sys.path.insert(0, str(HERE.parent / "gcp"))
import gcp_queue as Q  # noqa: E402  (gcloud helpers and the bucket/VM settings)
import site_runs  # noqa: E402  (the local site's API)

# --------------------------------------------------------------------------- small pure helpers (unit-tested)


def now_utc() -> dt.datetime:
    return dt.datetime.now(dt.timezone.utc)


def iso(t: dt.datetime | None) -> str | None:
    return t.astimezone(dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ") if t else None


def parse_iso(text: str | None) -> dt.datetime | None:
    if not text:
        return None
    try:
        return dt.datetime.fromisoformat(text.replace("Z", "+00:00"))
    except ValueError:
        return None


def run_started(run_id: str) -> dt.datetime | None:
    """gcp_queue names runs <job>_<local YYYYmmdd_HHMMSS>: the launch time in this PC's time zone."""
    m = RUN_ID.match(run_id)
    if not m:
        return None
    local = dt.datetime.strptime(m["stamp"], "%Y%m%d_%H%M%S")
    return local.astimezone()  # naive local -> aware local


def parse_summary(text: str) -> dict:
    """SUMMARY.txt ('key : value' lines) -> dict."""
    out = {}
    for line in text.splitlines():
        if line.startswith("---"):
            break
        key, sep, value = line.partition(":")
        if sep and key.strip() and re.fullmatch(r"[a-z ]+", key.strip()):
            out[key.strip().replace(" ", "_")] = value.strip()
    return out


def parse_env(text: str) -> dict:
    """job.env (KEY='value' lines, single-quoted as gcp_queue writes them) -> dict."""
    out = {}
    for line in text.splitlines():
        key, sep, value = line.partition("=")
        if sep and re.fullmatch(r"[A-Z_]+", key):
            if len(value) >= 2 and value[0] == value[-1] == "'":
                value = value[1:-1].replace("'\\''", "'")
            out[key] = value
    return out


def trainer_args(command: str) -> dict | None:
    """The one unite_train.py invocation in a job command: creature, skill, iters, out (None if not exactly one)."""
    words = command.replace("\n", " ").split()
    if sum(1 for w in words if w.endswith("unite_train.py")) != 1:
        return None

    def arg(flag):
        return words[words.index(flag) + 1] if flag in words and words.index(flag) + 1 < len(words) else None

    iters = arg("--iters")
    return {
        "creature": arg("--creature"),
        "skill": arg("--skill"),
        "iters": int(iters) if iters and iters.isdigit() else None,
        "out": arg("--out"),
    }


ITER_LINE = re.compile(r"iter\s+(\d+)/(\d+)")


def last_iter_line(log_text: str) -> tuple[int | None, int | None, str | None]:
    for line in reversed(log_text.splitlines()):
        m = ITER_LINE.search(line)
        if m:
            return int(m[1]), int(m[2]), line.strip()[:200]
    return None, None, None


def run_cost(seconds: float, device: str, budget: dict) -> float:
    rate = float(budget.get("gpu_usd_per_hour" if device == "gpu" else "cpu_usd_per_hour", 0.08))
    return round(max(0.0, seconds) / 3600.0 * rate, 4)


def intake_files(request_id: str, root: Path = INTAKE) -> list[dict]:
    """Files the owner has dropped for one request (the site uploads to docs/unite/intake/meshes/<id>/)."""
    if not REQUEST_ID.match(request_id):
        return []
    folder = root / request_id
    if not folder.is_dir():
        return []
    out = []
    for p in sorted(folder.iterdir()):
        if p.is_file() and not p.name.startswith("."):
            st = p.stat()
            out.append(
                {"file": p.name, "size": st.st_size, "at": iso(dt.datetime.fromtimestamp(st.st_mtime, dt.timezone.utc))}
            )
    return out


def verdict_of(
    corners_passed: int | None,
    corners_total: int | None,
    ready: bool | None,
    accepted: bool | None,
    attempts: int = 0,
    max_attempts: int = 3,
) -> str:
    """promote: passes every cloud condition and acceptance; give_up: out of attempts; else retry."""
    if ready and accepted:
        return "promote"
    if max_attempts > 0 and attempts >= max_attempts:
        return "give_up"
    return "retry"


# --------------------------------------------------------------------------- state


class State:
    def __init__(self, folder: Path = STATE_DIR):
        self.folder = folder
        self.path = folder / "state.json"
        self.events_path = folder / "events.jsonl"
        self.data = json.loads(self.path.read_text(encoding="utf-8")) if self.path.is_file() else {}
        self.data.setdefault("runs", {})  # run_id -> {env, summary, result, seen_running}
        self.data.setdefault("launched", [])  # run ids the factory started
        self.data.setdefault("requests_seen", {})  # request id -> file names already announced
        self.data.setdefault("answers_seen", {})  # request id -> last acknowledged owner answer
        self.data.setdefault("models_seen", [])
        self.data.setdefault("best_seeds", {})  # "creature__skill" -> [accepted_int, corners_passed]
        self.data.setdefault("behaviours_cache", {})  # last known site behaviours for offline cycles
        self.data.setdefault("pending_adopt", False)
        self.new_events: list[dict] = []

    def event(self, kind: str, summary: str, behaviour=None, run_id=None, ok=None):
        e = {"at": iso(now_utc()), "kind": kind, "behaviour": behaviour, "run_id": run_id, "ok": ok, "summary": summary}
        self.new_events.append(e)
        print(f"[{kind}] {summary}", flush=True)

    def recent(self) -> list[dict]:
        old = []
        if self.events_path.is_file():
            for line in self.events_path.read_text(encoding="utf-8").splitlines()[-MAX_RECENT:]:
                try:
                    old.append(json.loads(line))
                except ValueError:
                    pass
        return list(reversed(old + self.new_events))[:MAX_RECENT]

    def save(self):
        self.folder.mkdir(parents=True, exist_ok=True)
        tmp = self.path.with_suffix(".json.tmp")
        tmp.write_text(json.dumps(self.data, indent=1), encoding="utf-8")
        os.replace(tmp, self.path)
        if self.new_events:
            with self.events_path.open("a", encoding="utf-8") as f:
                for e in self.new_events:
                    f.write(json.dumps(e) + "\n")
            self.new_events.clear()


# --------------------------------------------------------------------------- the cloud


class Cloud:
    def __init__(self):
        args = argparse.Namespace(project=None, bucket=None, sync_seconds=None, device="cpu", instance=None, zone=None,
                                  machine_type=None)  # fmt: skip
        self.s = Q.Settings(args, Q.load_jobs())

    def ls(self, pattern: str) -> list[str]:
        out = Q.gcloud("storage", "ls", pattern, check=False)
        return [line.strip() for line in out.splitlines() if line.strip().startswith("gs://")]

    def cat(self, uri: str) -> str:
        return Q.gcloud("storage", "cat", uri, check=False)

    def run_ids(self) -> list[str]:
        prefix = f"{self.s.bucket}/jobs/"
        return sorted(u[len(prefix) :].strip("/") for u in self.ls(prefix) if u.endswith("/"))

    def finished_ids(self) -> set[str]:
        prefix = f"{self.s.bucket}/jobs/"
        return {u[len(prefix) :].split("/")[0] for u in self.ls(f"{prefix}*/SUMMARY.txt")}

    def uri(self, run_id: str, rel: str = "") -> str:
        return f"{self.s.gcs_job_uri(run_id)}/{rel}".rstrip("/")

    def vm_running(self) -> bool:
        out = Q.gcloud(
            "compute", "instances", "list", "--project", self.s.project, "--format=value(name,status)", check=False
        )
        return any(line.split()[-1:] == ["RUNNING"] for line in out.splitlines() if line.strip())

    def cpu_vm_busy(self) -> bool | None:
        """True if po-rl-cpu has a live trainer/runner process, False if idle/stopped, None if unreachable."""
        zone, status = Q.instance_status(self.s)
        if status != "RUNNING":
            return False
        if zone:
            self.s.zone = zone
        try:
            proc = subprocess.run(
                [
                    Q.gcloud_exe(), "compute", "ssh", self.s.instance,
                    "--zone", self.s.zone or self.s.zones[0],
                    "--project", self.s.project, "--quiet", "--strict-host-key-checking=no",
                    "--command", "pgrep -f 'po-run-job\\.sh|unite_train\\.py' >/dev/null && echo BUSY || echo IDLE",
                ],
                capture_output=True, text=True, timeout=25,
            )  # fmt: skip
        except (OSError, subprocess.TimeoutExpired):
            return None
        out = (proc.stdout or "").strip().splitlines()
        if out and out[-1].strip() == "BUSY":
            return True
        if out and out[-1].strip() == "IDLE":
            return False
        return None

    def pull(self, run_id: str):
        job = {"source": "PoPunkouterSoftware", "artifacts": ["docs/unite/cloud_runs"]}
        Q.pull_run(self.s, job, run_id, into_repo=True)


# --------------------------------------------------------------------------- a cycle


def load_charter() -> dict:
    return json.loads(CHARTER.read_text(encoding="utf-8"))


def behaviour_key(creature: str | None, skill: str | None) -> str:
    return f"{creature}/{skill}"


def site_behaviours() -> dict | None:
    """The site's behaviours keyed "creature/skill" (the first one per pair), None when the site is down."""
    try:
        url = site_runs.site_url()
        if not url:
            return None
        with urllib.request.urlopen(f"{url}/api/global/behaviours", timeout=15) as r:
            items = json.loads(r.read().decode("utf-8")).get("behaviours", [])
    except (OSError, ValueError):
        return None
    out = {}
    for b in items:
        out.setdefault(behaviour_key(b.get("creature"), b.get("skill")), b)
    return out


def run_info(cloud: Cloud, state: State, run_id: str) -> dict:
    rec = state.data["runs"].setdefault(run_id, {})
    if "env" not in rec:
        rec["env"] = parse_env(cloud.cat(cloud.uri(run_id, "job.env")))
    env = rec["env"]
    targs = trainer_args(env.get("COMMAND", "")) or {}
    device = "gpu" if "gpu" in env.get("JOB_ID", "") else "cpu"
    return {"rec": rec, "env": env, "trainer": targs, "device": device}


def watch_training(
    cloud: Cloud, state: State, charter: dict, run_ids: list[str], finished: set[str], behaviours
) -> list:
    """Runs with no SUMMARY yet, within their budget window while a VM is up: training now.
    Runs that exceeded their budget + 1h grace or were orphaned on an idle VM are marked reclaimed so they
    cannot ghost the queue or inflate spend."""
    training, vm_up, cpu_busy = [], None, None
    max_attempts = int(charter.get("max_attempts", 3))
    for run_id in run_ids:
        started = run_started(run_id)
        rec = state.data["runs"].get(run_id, {})
        if run_id in finished or rec.get("result") or rec.get("skip") or not started:
            continue
        if now_utc() - started > dt.timedelta(hours=30):
            continue
        if vm_up is None:
            vm_up = cloud.vm_running()
        if not vm_up:
            continue
        info = run_info(cloud, state, run_id)
        t = info["trainer"]
        hours_budget = float(info["env"].get("HOURS") or 0) or None
        elapsed_s = int((now_utc() - started).total_seconds())
        beh_id = behaviours.get(behaviour_key(t.get("creature"), t.get("skill")), {}).get("id")
        # Expire orphaned Spot-reclaimed/crashed runs that never wrote SUMMARY.txt.
        limit_s = ((hours_budget or 8.0) + 1.0) * 3600
        if elapsed_s > limit_s:
            stale_reason = "ended without a summary (past time budget)"
        else:
            if cpu_busy is None and info["device"] == "cpu":
                cpu_busy = cloud.cpu_vm_busy()
            # Only treat as orphaned on po-rl-cpu if the job is older than 5 min (gives launch/bootstrap time)
            stale_reason = (
                "ended without a summary (Spot reclaim or crash)"
                if info["device"] == "cpu" and cpu_busy is False and elapsed_s > 300
                else None
            )
        if stale_reason:
            skill = t.get("skill") or run_id
            tries = attempts_of(state, t.get("creature") or "", skill)
            verdict = verdict_of(None, None, False, False, tries, max_attempts)
            info["rec"]["result"] = {
                "run_id": run_id, "behaviour": beh_id, "skill": skill, "finished_at": iso(now_utc()),
                "corners_passed": None, "corners_total": None, "failing": [], "accepted": False,
                "rehearsal": {}, "verdict": verdict, "summary": stale_reason,
            }  # fmt: skip
            state.event("rejected", f"{skill}: {stale_reason}", beh_id, run_id, False)
            continue
        if not state.data["runs"][run_id].get("seen_running"):
            state.data["runs"][run_id]["seen_running"] = True
            who = "the factory" if run_id in state.data["launched"] else "by hand"
            state.event("launched", f"{t.get('skill') or run_id} started on Google Cloud ({who})",
                        beh_id, run_id)  # fmt: skip
        it, iters, line = None, t.get("iters"), None
        logs = [u for u in cloud.ls(cloud.uri(run_id, f"docs/unite/cloud_runs/{run_id}/*.log"))]
        if logs:
            it, n, line = last_iter_line(cloud.cat(logs[0]))
            iters = n or iters
        if line is None:
            tail = cloud.cat(cloud.uri(run_id, "progress.log")).splitlines()
            line = tail[-1][:200] if tail else None
        training.append({
            "run_id": run_id, "behaviour": beh_id, "skill": t.get("skill"),
            "creature": t.get("creature"), "owner": "factory" if run_id in state.data["launched"] else "manual",
            "device": info["device"], "started_at": iso(started),
            "elapsed_s": elapsed_s,
            "hours_budget": hours_budget, "iter": it, "iters": iters, "last_line": line,
        })  # fmt: skip
    return training


def accept_brain(charter: dict, brain_dir: Path) -> dict | None:
    """PoRobotTrain's acceptance verdict (one JSON line), or None when it could not run."""
    script = WORKSPACE / charter["accept"]["script"]
    onnx = brain_dir / "policy.onnx"
    if not script.is_file() or not onnx.is_file():
        return None
    try:
        p = subprocess.run(["pwsh", "-NoProfile", "-File", str(script), "-Brain", str(onnx),
                            "-Seconds", str(charter["accept"].get("seconds", 20))],
                           capture_output=True, text=True, timeout=3600)  # fmt: skip
        return json.loads(p.stdout.strip().splitlines()[-1])
    except (OSError, ValueError, IndexError, subprocess.TimeoutExpired) as e:
        return {"accepted": False, "error": f"{type(e).__name__}: {e}"}


def rehearsal_chips(verdict: dict | None) -> dict:
    reh = (verdict or {}).get("rehearsal")
    if not isinstance(reh, dict):
        return {}
    out = {}
    for stage, r in (reh.get("stages") or {}).items():
        out[stage] = "pass" if r.get("ok") else "fail: " + "; ".join(r.get("problems") or ["?"])[:160]
    return out


def should_update_seed(state: State, creature: str, skill: str, accepted: bool, passed: int, seed_file: Path) -> bool:
    """Keep the best warm-start checkpoint; never overwrite a stronger checkpoint with a regression."""
    key = f"{creature}__{skill}"
    score = [1 if accepted else 0, int(passed)]
    prev = state.data.get("best_seeds", {}).get(key)
    if not seed_file.is_file() or not isinstance(prev, list) or len(prev) != 2 or score >= prev:
        state.data.setdefault("best_seeds", {})[key] = score
        return True
    return False


def judge_finished(cloud: Cloud, state: State, charter: dict, finished: set[str], behaviours, baseline: dt.datetime):
    """Pull, read the cloud eval and run PoRobotTrain's acceptance once per newly finished UNITE run."""
    max_attempts = int(charter.get("max_attempts", 3))
    for run_id in sorted(finished):
        rec = state.data["runs"].setdefault(run_id, {})
        if "summary" not in rec:  # every finished run's time counts toward the spend, judged or not
            rec["summary"] = parse_summary(cloud.cat(cloud.uri(run_id, "SUMMARY.txt")))
        if "result" in rec or rec.get("skip"):
            continue
        started = run_started(run_id)
        if not started or started < baseline:
            rec["skip"] = "before the factory started"
            continue
        info = run_info(cloud, state, run_id)
        t = info["trainer"]
        if not t.get("skill") or not t.get("out"):
            rec["skip"] = "not one UNITE trainer run"
            continue
        sub = t["out"].split(f"cloud_runs/{run_id}/", 1)[-1] if f"cloud_runs/{run_id}" in t["out"] else ""
        brain_dir = CLOUD_RUNS / run_id / sub
        try:
            cloud.pull(run_id)
        except Q.Failed as e:
            state.event("error", f"could not pull {run_id}: {e}", None, run_id, False)
            continue
        ev_path, pol_path = brain_dir / "eval.json", brain_dir / "policy.json"
        ev = json.loads(ev_path.read_text(encoding="utf-8")) if ev_path.is_file() else {}
        pol = json.loads(pol_path.read_text(encoding="utf-8")) if pol_path.is_file() else {}
        passed = sum(1 for c in ev.values() if isinstance(c, dict) and c.get("pass"))
        failing = [k for k, c in ev.items() if isinstance(c, dict) and not c.get("pass")]
        beh = behaviours.get(behaviour_key(t.get("creature"), t["skill"]), {}).get("id")
        ended = parse_iso(rec["summary"].get("ended"))
        tries = attempts_of(state, t.get("creature") or "", t["skill"])
        if rec["summary"].get("exit_code") not in (None, "0") or not pol:
            verdict = verdict_of(None, None, False, False, tries, max_attempts)
            rec["result"] = {"run_id": run_id, "behaviour": beh, "skill": t["skill"], "finished_at": iso(ended),
                             "corners_passed": None, "corners_total": None, "failing": [], "accepted": False,
                             "rehearsal": {}, "verdict": verdict,
                             "summary": f"the run failed (exit {rec['summary'].get('exit_code')})"}  # fmt: skip
            state.event("rejected", f"{t['skill']}: the training run failed", beh, run_id, False)
            state.data["pending_adopt"] = True
            continue
        state.event(
            "finished", f"{t['skill']}: {passed}/{len(ev)} cloud test conditions passed", beh, run_id, passed == len(ev)
        )
        r1 = t.get("creature") == charter["creature"]
        verdict = accept_brain(charter, brain_dir) if r1 else None  # PoRobotTrain is the R1's twin only
        accepted = bool(verdict and verdict.get("accepted")) if r1 else bool(pol.get("ready"))
        if (brain_dir / "latest.pt").is_file():  # keep the best checkpoint as warm start (never regress)
            seed = SEEDS / f"{t.get('creature')}__{t['skill']}"
            if should_update_seed(state, t.get("creature") or "", t["skill"], accepted, passed, seed / "latest.pt"):
                seed.mkdir(parents=True, exist_ok=True)
                shutil.copy2(brain_dir / "latest.pt", seed / "latest.pt")
        chips = rehearsal_chips(verdict)
        stage_fails = [s for s, v in chips.items() if v != "pass"]
        summary = (f"{passed}/{len(ev)} conditions" + (f"; failing {', '.join(failing)}" if failing else "")
                   + ("; robot rehearsal passed" if chips and not stage_fails else
                      f"; robot rehearsal failed at {', '.join(stage_fails)}" if stage_fails else
                      "; not rehearsed" if r1 and (not verdict or verdict.get("error")) else ""))  # fmt: skip
        final_verdict = verdict_of(passed, len(ev), pol.get("ready"), accepted, tries, max_attempts)
        rec["result"] = {"run_id": run_id, "behaviour": beh, "skill": t["skill"], "finished_at": iso(ended),
                         "corners_passed": passed, "corners_total": len(ev), "failing": failing, "accepted": accepted,
                         "rehearsal": chips, "verdict": final_verdict,
                         "summary": summary,
                         "brain_dir": str(brain_dir.relative_to(REPO)).replace("\\", "/")}  # fmt: skip
        kind = "accepted" if final_verdict == "promote" else "rejected"
        said = "ready for your review (mark it Complete on the site)" if kind == "accepted" else summary
        state.event(kind, f"{t['skill']}: {said}", beh, run_id, kind == "accepted")
        state.data["pending_adopt"] = True


def spend(state: State, charter: dict, training: list, now: dt.datetime | None = None) -> dict:
    b = charter["budget"]
    now_local = (now or now_utc()).astimezone()
    today, month = now_local.date(), now_local.strftime("%Y-%m")
    midnight = dt.datetime.combine(today, dt.time.min, tzinfo=now_local.tzinfo)
    day_usd = month_usd = 0.0
    for run_id, rec in state.data["runs"].items():
        started = run_started(run_id)
        secs = float((rec.get("summary") or {}).get("seconds") or 0)
        if not started or not secs:
            continue
        job_id = (rec.get("env") or {}).get("JOB_ID") or run_id
        cost = run_cost(secs, "gpu" if "gpu" in job_id else "cpu", b)
        if started.date() == today:
            day_usd += cost
        if started.strftime("%Y-%m") == month:
            month_usd += cost
    for t in training:
        started = parse_iso(t.get("started_at"))
        elapsed = float(t.get("elapsed_s") or 0)
        if started is not None:
            s_local = started.astimezone(now_local.tzinfo)
            day_secs = max(0.0, (now_local - max(s_local, midnight)).total_seconds())
            month_start = midnight.replace(day=1)
            month_secs = max(0.0, (now_local - max(s_local, month_start)).total_seconds())
        else:
            day_secs = month_secs = elapsed
        day_usd += run_cost(min(elapsed, day_secs), t["device"], b)
        month_usd += run_cost(min(elapsed, month_secs), t["device"], b)
    return {"day_usd": round(day_usd, 2), "day_cap_usd": b["usd_per_day"], "month_usd": round(month_usd, 2),
            "month_cap_usd": b["usd_per_month"], "cpu_usd_per_hour": b["cpu_usd_per_hour"],
            "gpu_usd_per_hour": b["gpu_usd_per_hour"]}  # fmt: skip


DEFAULT_HEIGHT_M = 1.70  # owner 2026-12-14: the characters are all about 5 ft 7 in; used when a mesh's own
# scale is implausible (AccuRig exports read 1.14 m) and its file name gives no height (e.g. _163cm)
MESH_EXTS = (".fbx", ".glb")  # what unite_import.py reads; .zip archives are unpacked automatically
DEFAULT_ACCEPT = [".fbx", ".glb", ".zip"]
MAX_ZIP_BYTES = 2 * 1024 * 1024 * 1024  # 2 GB uncompressed safety cap
MAX_ZIP_FILES = 500
NAME_NOISE = re.compile(
    r"(?i)\b(non)?rigged\b|\baccurig\b|\bunreal\b|\bblender\b|\bmixamo\b|\bue5\b|\bcc\d?\b|\d{2,3}\s*cm\b"
)


def extract_mesh_zip(archive: Path) -> tuple[list[Path], str | None]:
    """Safely extract a .zip upload into a sibling .unpacked_<stem>/ folder and return any .fbx/.glb meshes."""
    dest = archive.parent / f".unpacked_{archive.stem}"
    try:
        with zipfile.ZipFile(archive) as zf:
            infos = [i for i in zf.infolist() if not i.is_dir()]
            if len(infos) > MAX_ZIP_FILES:
                return [], f"zip has {len(infos)} files (max {MAX_ZIP_FILES})"
            total = sum(i.file_size for i in infos)
            if total > MAX_ZIP_BYTES:
                return [], f"zip unpacks to {total // (1024 * 1024)} MB (max {MAX_ZIP_BYTES // (1024 * 1024)} MB)"
            dest.mkdir(parents=True, exist_ok=True)
            root = dest.resolve()
            meshes: list[Path] = []
            for info in infos:
                parts = Path(info.filename).parts
                if not parts or any(p in ("..", "") or p.startswith("__MACOSX") for p in parts):
                    continue
                target = (root / Path(*parts)).resolve()
                if root not in target.parents:
                    return [], f"zip entry '{info.filename}' escapes the intake folder"
                target.parent.mkdir(parents=True, exist_ok=True)
                with zf.open(info) as src, target.open("wb") as out:
                    shutil.copyfileobj(src, out)
                if target.suffix.lower() in MESH_EXTS and not target.name.startswith("._"):
                    meshes.append(target)
    except (OSError, zipfile.BadZipFile) as e:
        return [], f"could not unpack zip: {e}"
    if not meshes:
        return [], "zip contained no .fbx or .glb mesh"
    return sorted(meshes), None


def character_id(request: dict, file_name: str, taken: set[str]) -> str:
    """A new creature id for one submitted mesh: the request's character, else the file name without rig words."""
    base = request.get("character") or NAME_NOISE.sub(" ", Path(file_name).stem.replace("_", " "))
    cid = re.sub(r"[^a-z0-9]+", "_", base.lower()).strip("_")[:40] or "character"
    if cid[0].isdigit():
        cid = f"c_{cid}"
    out, n = cid, 2
    while out in taken:
        out, n = f"{cid}_{n}", n + 1
    return out


def height_from_name(file_name: str) -> float | None:
    m = re.search(r"(\d{3})\s*cm", file_name, re.IGNORECASE)
    return int(m[1]) / 100.0 if m and 100 <= int(m[1]) <= 230 else None


def import_mesh(path: Path, cid: str, charter: dict) -> tuple[bool, str]:
    """docs/unite/tools/unite_import.py: the rigged mesh becomes creatures/<cid>/, a body of its own."""
    tools = REPO / "docs" / "unite" / "tools"
    py = tools / ".venv" / ("Scripts/python.exe" if os.name == "nt" else "bin/python")
    cmd = [str(py), "unite_import.py", str(path), "--id", cid, "--keep-textures", "--json"]
    if path.suffix.lower() == ".fbx" and charter.get("blender"):
        cmd += ["--blender", charter["blender"]]
    if height_from_name(path.name):
        cmd += ["--height-m", f"{height_from_name(path.name):g}"]
    try:
        p = subprocess.run(cmd, cwd=tools, capture_output=True, text=True, timeout=3600)
    except (OSError, subprocess.TimeoutExpired) as e:
        return False, f"{type(e).__name__}: {e}"
    text = p.stdout.strip()
    try:
        res = json.loads(text[text.index("{") :])
    except ValueError:
        res = {}
    odd = any("unusual humanoid height" in w for w in res.get("warnings", []))
    if p.returncode == 0 and odd and not height_from_name(path.name) and "--force" not in cmd:
        # the file's units look wrong (AccuRig exports read 1.14 m): import again at a typical adult height
        cmd += ["--height-m", f"{DEFAULT_HEIGHT_M:g}", "--force"]
        p = subprocess.run(cmd, cwd=tools, capture_output=True, text=True, timeout=3600)
        text = p.stdout.strip()
        try:
            res = json.loads(text[text.index("{") :])
        except ValueError:
            res = {}
        res["assumed"] = f"assumed {DEFAULT_HEIGHT_M:g} m tall (put e.g. _163cm in the file name to set it)"
    if p.returncode == 0 and res.get("ok", True) and (CREATURES / cid).is_dir():
        said = f"{res.get('height_m', '?')} m, {res.get('mass_kg', '?')} kg, {res.get('joints', '?')} joints"
        return True, said + (f"; {res['assumed']}" if res.get("assumed") else "")
    return False, str(res.get("error") or (p.stderr or text).strip()[-300:])


def requests(state: State, charter: dict) -> list:
    """The owner's requests with the files received; a rigged mesh (.fbx/.glb, or inside a .zip) is imported as a new
    character (owner 2026-12-14: every submitted human is a unique character with its own body)."""
    out = []
    spec = charter.get("mesh_spec", "")
    chars = state.data.setdefault("characters", {})
    answers = owner_controls()["answers"]
    answers_seen = state.data.setdefault("answers_seen", {})

    def do_import(r: dict, mesh_path: Path, source_label: str):
        taken = {p.name for p in CREATURES.iterdir() if p.is_dir()} | set(chars)
        cid = character_id(r, mesh_path.name, taken)
        state.event("info", f"received {source_label} for '{r['title']}': importing it as character '{cid}'")
        ok, msg = import_mesh(mesh_path, cid, charter)
        chars[cid] = {"file": source_label, "request": r["id"], "app": r.get("app"), "at": iso(now_utc()),
                      "status": "imported" if ok else "failed", "detail": msg}  # fmt: skip
        state.event("info" if ok else "error", f"character '{cid}' " + (f"imported ({msg}); its stand training is "
                    "queued" if ok else f"could not be imported: {msg}"), None, None, ok)  # fmt: skip

    for r in charter.get("requests", []):
        files = intake_files(r["id"])
        seen = set(state.data["requests_seen"].get(r["id"], []))
        status = r.get("status", "open")
        for f in files:
            if f["file"] in seen:
                continue
            seen.add(f["file"])
            path = INTAKE / r["id"] / f["file"]
            ext = path.suffix.lower()
            if ext == ".zip":
                meshes, err = extract_mesh_zip(path)
                if err:
                    state.event("error", f"received {f['file']} for '{r['title']}': {err}", None, None, False)
                    continue
                for mesh in meshes:
                    do_import(r, mesh, f"{f['file']}:{mesh.name}")
            elif ext in MESH_EXTS:
                do_import(r, path, f["file"])
            else:
                msg = f"received {f['file']} for '{r['title']}': unsupported type (use .fbx, .glb or .zip)"
                state.event("error", msg, None, None, False)
        state.data["requests_seen"][r["id"]] = sorted(seen)
        imported = [c for c, v in chars.items() if v["request"] == r["id"] and v["status"] == "imported"]
        if imported and r.get("character"):  # a request for one named character is met once it is imported
            status = "done"
        answer = (answers.get(r["id"]) or {}).get("text") if isinstance(answers.get(r["id"]), dict) else None
        if answer:
            if answers_seen.get(r["id"]) != answer:
                answers_seen[r["id"]] = answer
                state.event("info", f"owner answered '{r['title']}': {answer[:160]}")
            if status == "open":  # answered on the website
                r = {**r, "answer": answer}
                status = "done"
        out.append({**r, "status": status, "accept": r.get("accept", DEFAULT_ACCEPT),
                    "spec": r.get("spec", spec), "submitted": files, "characters": imported,
                    "created_at": r.get("created_at", "2026-12-15T00:00:00Z")})  # fmt: skip
    return out


def proposals(charter: dict, behaviours: dict, creatures: Path = REPO / "docs" / "unite" / "creatures") -> list:
    """The charter's skill proposals plus its audience members (built = the creature folder exists), best first."""
    r1 = charter["creature"]
    out = [{**p, "status": "added" if behaviour_key(r1, p["skill"]) in behaviours else "suggested"}
           for p in charter.get("proposals", [])]  # fmt: skip
    for m in (charter.get("audience") or {}).get("members", []):
        built = (creatures / m["id"]).is_dir()
        out.append({"skill": f"audience:{m['id']}", "title": m["title"], "score": m.get("score", 3.0),
                    "why": m.get("why", ""), "status": "added" if built else "suggested"})  # fmt: skip
    return sorted(out, key=lambda p: -float(p.get("score") or 0))


# --------------------------------------------------------------------------- what to train next


PRIORITIES = STATE_DIR / "priorities.json"  # the owner's order, written by the site's /global/factory page
CONTROLS = STATE_DIR / "controls.json"  # pause and answers, written by the same page
WORK_ID = re.compile(r"^[a-z]+:[a-z0-9_-]{1,64}$")
CATALOG = REPO / "docs" / "unite" / "skills" / "catalog.json"
CREATURES = REPO / "docs" / "unite" / "creatures"
GENERATED = REPO / "docs" / "unite" / "skills" / "generated"
SEEDS = REPO / "docs" / "unite" / "factory_seeds"  # gitignored: the warm start each factory run ships with
GUARD_SEEDS = REPO / "docs" / "unite" / "guard_seeds"


def owner_controls(path: Path = CONTROLS) -> dict:
    """The owner's switches from the website (/global/factory): {"paused": bool, "answers": {request id: {"text"}}}."""
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {"paused": False, "answers": {}}
    answers = data.get("answers") if isinstance(data.get("answers"), dict) else {}
    return {"paused": data.get("paused") is True, "answers": answers}


def owner_order(path: Path = PRIORITIES) -> list[str]:
    try:
        order = json.loads(path.read_text(encoding="utf-8")).get("order", [])
    except (OSError, ValueError):
        return []
    return [i for i in order if isinstance(i, str) and WORK_ID.match(i)]


def trainer_skills() -> set[str]:
    """Skills the trainer runs with no new code: the catalog plus the built-in tasks of unite_eval.SKILL_TASKS."""
    try:
        ids = {x["id"] for x in json.loads(CATALOG.read_text(encoding="utf-8"))["skills"]}
    except (OSError, ValueError, KeyError):
        ids = set()
    return ids | {"stand", "hold_centre", "walk", "walk_slow", "crawl", "crawl_patrol", "footwork"}


def app_scene_skills() -> set[str]:
    """Catalog skills bound to an app scene (e.g. dribble), which should not inherit R1 push-heavy balance flags."""
    try:
        return {x["id"] for x in json.loads(CATALOG.read_text(encoding="utf-8"))["skills"] if x.get("app_scene")}
    except (OSError, ValueError, KeyError):
        return set()


def generated_skills(behaviours: dict | None) -> set[str]:
    """The site's AI-generated skills that passed its checks (AST and, on the PC, a MuJoCo smoke test)."""
    return {b["skill"] for b in (behaviours or {}).values() if b.get("isGeneratedSkill") and b.get("skillVerified")}


def fetch_skill_files(behaviour_id: str | None) -> str | None:
    """Write a behaviour's AI-generated plug-in and its trainer spec under docs/unite/skills/generated/ (packed into
    the cloud job; gitignored, the site keeps the original) and return the spec path as the trainer sees it."""
    url = site_runs.site_url()
    if not url or not behaviour_id:
        return None
    try:
        with urllib.request.urlopen(f"{url}/api/global/behaviours/{behaviour_id}/skill-files", timeout=30) as r:
            body = json.loads(r.read().decode("utf-8"))
    except (OSError, ValueError):
        return None
    sid = body.get("skill_id") or ""
    if not re.fullmatch(r"[a-z][a-z0-9_]{0,47}", sid) or body.get("file") != f"{sid}.py":
        return None
    GENERATED.mkdir(parents=True, exist_ok=True)
    (GENERATED / body["file"]).write_text(body["code"], encoding="utf-8", newline="\n")
    (GENERATED / f"{sid}.json").write_text(body["spec"], encoding="utf-8", newline="\n")
    return f"../skills/generated/{sid}.json"


def attempts_of(state: State, creature: str, skill: str) -> int:
    n = 0
    for run_id in state.data["launched"]:
        t = trainer_args((state.data["runs"].get(run_id, {}).get("env") or {}).get("COMMAND", "")) or \
            state.data["runs"].get(run_id, {}).get("plan", {})  # fmt: skip
        if t.get("creature") == creature and t.get("skill") == skill:
            n += 1
    return n


def priority_aliases(item: dict) -> list[str]:
    """All IDs for a work item across site-online (behaviour:...) and site-offline (proposal:/audience:) states."""
    aliases = [item["id"]]
    creature, skill = item.get("creature"), item.get("skill")
    if creature and skill:
        bid = re.sub(r"[^a-z0-9_]", "_", f"{creature}_{skill}")[:60]
        aliases.append(f"behaviour:{bid}")
        aliases.append(f"proposal:{skill}")
        aliases.append(f"character:{creature}-{skill}")
    if creature:
        aliases.append(f"audience:{creature}")
    return aliases


def skill_has_promoted(state: State, behaviours: dict, creature: str, skill: str) -> bool:
    """True if (creature, skill) has ever passed (either on the site or in any factory-recorded run)."""
    b = behaviours.get(behaviour_key(creature, skill)) or {}
    best = b.get("best") or {}
    if b.get("status") == "complete" or (
        bool(best.get("cornersTotal")) and best.get("cornersPassed") == best.get("cornersTotal")
    ):
        return True
    for rec in state.data["runs"].values():
        r = rec.get("result")
        plan = rec.get("plan") or trainer_args((rec.get("env") or {}).get("COMMAND", "")) or {}
        if r and plan.get("creature") == creature and r.get("skill") == skill and r.get("verdict") == "promote":
            return True
    return False


def work_items(state: State, charter: dict, behaviours: dict, training: list) -> list:
    """Everything the factory could train, in the order it will: the owner's order first, then the score."""
    max_attempts = int(charter.get("max_attempts", 3))
    known_skills = trainer_skills() | generated_skills(behaviours)
    busy = {behaviour_key(t.get("creature"), t.get("skill")) for t in training}
    items = []

    def add(item_id, kind, title, creature, skill, score, behaviour=None, reason="", blocked=None):
        key = behaviour_key(creature, skill)
        attempts = attempts_of(state, creature, skill) if skill else 0
        status = ("training" if key in busy else "blocked" if blocked else
                  "gave_up" if attempts >= max_attempts else "queued")  # fmt: skip
        items.append({"id": item_id, "title": title, "kind": kind, "behaviour": behaviour, "skill": skill,
                      "creature": creature, "score": round(float(score), 2), "owner_rank": None,
                      "importance": int(round(float(score))), "attempts": attempts, "max_attempts": max_attempts,
                      "status": status, "reason": blocked or reason})  # fmt: skip

    for b in behaviours.values():
        best = b.get("best") or {}
        passing = bool(best.get("cornersTotal")) and best.get("cornersPassed") == best.get("cornersTotal")
        if b.get("status") == "complete" or passing:
            continue
        reason = ("no brain yet" if not best else
                  f"best brain passes {best.get('cornersPassed')}/{best.get('cornersTotal')} conditions")  # fmt: skip
        blocked = (
            None if b["skill"] in known_skills else f"skill '{b['skill']}' needs new code (generate it on the site)"
        )
        add(f"behaviour:{b['id']}", "behaviour", b.get("title") or b["id"], b.get("creature"), b["skill"],
            b.get("importance", 5), b["id"], reason, blocked)  # fmt: skip
    r1 = charter["creature"]
    for pr in charter.get("proposals", []):
        if behaviour_key(r1, pr["skill"]) in behaviours:
            continue
        blocked = None if pr["skill"] in known_skills else f"skill '{pr['skill']}' needs new code first"
        add(f"proposal:{pr['skill']}", "proposal", pr["title"], r1, pr["skill"], pr.get("score", 5), None,
            pr.get("why", ""), blocked)  # fmt: skip
    for m in (charter.get("audience") or {}).get("members", []):
        skill = m.get("skill")
        if skill and behaviour_key(m["id"], skill) in behaviours:
            continue
        blocked = (None if skill and skill in known_skills and m.get("preset") != "custom" else
                   "a still prop: nothing to train" if not skill and m.get("preset") == "chair" else
                   "needs a custom shape and a new skill first")  # fmt: skip
        add(f"audience:{m['id']}", "audience", m["title"], m["id"], skill, m.get("score", 3), None,
            m.get("why", ""), blocked)  # fmt: skip

    for cid, ch in state.data.get("characters", {}).items():
        if ch.get("status") != "imported":
            continue
        chars = charter.get("characters") or {}
        own = (chars.get("per_character") or {}).get(cid) or {}
        plan = own.get("skills") or chars.get("skills", [])
        for k, sk in enumerate(plan):
            skill = sk["skill"]
            b = behaviours.get(behaviour_key(cid, skill)) or {}
            best = b.get("best") or {}
            if b.get("status") == "complete" or (
                bool(best.get("cornersTotal")) and best.get("cornersPassed") == best.get("cornersTotal")
            ):
                continue
            before = plan[k - 1]["skill"] if k else None
            done_before = before is None or skill_has_promoted(state, behaviours, cid, before)
            why = (
                f"{own['app']}: {own['why']}"
                if own.get("app") and own.get("why")
                else f"a new character from {ch['file']}"
            )
            blocked = (f"skill '{skill}' needs new code first" if skill not in known_skills else
                       None if done_before else f"waits until its {before} brain passes")  # fmt: skip
            items[:] = [it for it in items if behaviour_key(it["creature"], it["skill"]) != behaviour_key(cid, skill)]
            add(
                f"character:{cid}-{skill}",
                "character",
                f"{cid.replace('_', ' ').title()}: {skill}",
                cid,
                skill,
                sk.get("score", 5),
                b.get("id"),
                why,
                blocked,
            )

    order = owner_order()
    rank = {item_id: i + 1 for i, item_id in enumerate(order)}
    for it in items:
        matched = [rank[a] for a in priority_aliases(it) if a in rank]
        it["owner_rank"] = min(matched) if matched else None
    return sorted(items, key=lambda it: (it["owner_rank"] is None, it["owner_rank"] or 0, -it["score"]))


# --------------------------------------------------------------------------- how to train it

R1_BALANCE = {"fall": 80, "track_lin_vel_xy": 0.5, "upright": 2, "action_l2": 0.5, "action_rate": 0.5,
              "torque_l2": 3, "joint_limit": 10}  # fmt: skip
R1_MOVE = {"fall": 60, "track_lin_vel_xy": 2.5, "upright": 2, "action_l2": 0.5, "action_rate": 0.5, "torque_l2": 3,
           "joint_limit": 10}  # fmt: skip
R1_SEED = {"stand": "r1_stand_guarded_1", "hold_centre": "r1_stand_guarded_1", "walk": "r1_walk_guarded_1",
           "walk_slow": "r1_walk_guarded_1", "footwork": "r1_walk_guarded_1"}  # fmt: skip


def last_result(state: State, creature: str, skill: str) -> dict | None:
    best = None
    for run_id, rec in state.data["runs"].items():
        r, plan = rec.get("result"), rec.get("plan") or trainer_args((rec.get("env") or {}).get("COMMAND", "")) or {}
        if r and plan.get("creature") == creature and r.get("skill") == skill:
            if best is None or (r.get("finished_at") or run_id) > (best.get("finished_at") or best["run_id"]):
                best = r
    return best


def recipe(item: dict, state: State, charter: dict) -> dict:
    """The trainer flags for one work item: the R1's guarded recipes (excluding app-scene skills like dribble),
    plain defaults for other creatures, adjusted after a failed attempt (pushes failing -> more push training;
    weak motors -> bigger torque penalty; robot guard stepping in -> smoother actions; non-R1 retry -> longer run)."""
    creature, skill = item["creature"], item["skill"]
    r1 = creature == charter["creature"]
    is_app_scene = skill in app_scene_skills()
    flags = ["--creature", creature, "--skill", skill, "--app", "UNITE", "--cpu", "--workers", "8",
             "--torch-threads", "2", "--steps", "64", "--curriculum", "full", "--ckpt-every", "100"]  # fmt: skip
    seed_dir, notes = SEEDS / f"{creature}__{skill}", []
    last = last_result(state, creature, skill)
    if r1 and not is_app_scene:
        moving = skill in ("walk", "walk_slow", "footwork")
        rs = dict(R1_MOVE if moving else R1_BALANCE)
        push, back = 0.98, (0.7 if moving else 0.65)
        if last:
            if "push" in last.get("failing", []):
                push, rs["fall"] = 0.99, rs["fall"] + 20
                notes.append("more push training")
            if "motor_weak" in last.get("failing", []):
                rs["torque_l2"] += 1.5
                notes.append("bigger torque penalty")
            if any(v != "pass" for v in (last.get("rehearsal") or {}).values()):
                rs["action_rate"] += 0.5
                notes.append("smoother actions for the robot guard")
        flags += ["--num-envs", "128", "--iters", "2000", "--push-on-prob", str(push), "--push-back-frac", str(back),
                  "--reward-scale", ",".join(f"{k}={v:g}" for k, v in rs.items()),
                  "--lr", "0.00015" if moving else "0.0002", "--desired-kl", "0.012" if moving else "0.015",
                  "--entropy-coef", "0.001" if moving else "0.002"]  # fmt: skip
        hours = 4.0
        seed = seed_dir / "latest.pt"
        if not seed.is_file() and skill in R1_SEED and (GUARD_SEEDS / R1_SEED[skill] / "latest.pt").is_file():
            seed = GUARD_SEEDS / R1_SEED[skill] / "latest.pt"
    else:
        iters, hours = 1500, 3.0
        rs: dict[str, float] = {}
        if is_app_scene:
            iters, hours = 2000, 4.0
        if last and last.get("verdict") != "promote":
            iters, hours = 2000, 4.0
            notes.append("longer retry (2000 iters)")
            if "push" in last.get("failing", []):
                flags += ["--push-on-prob", "0.9", "--push-back-frac", "0.65"]
                notes.append("more push training")
            if "motor_weak" in last.get("failing", []):
                rs["torque_l2"] = 2.5
                notes.append("bigger torque penalty")
            if rs:
                flags += ["--reward-scale", ",".join(f"{k}={v:g}" for k, v in rs.items())]
        flags += ["--num-envs", "128", "--iters", str(iters)]
        seed = seed_dir / "latest.pt"
    chosen_seed = seed if seed.is_file() else None
    if chosen_seed is not None:
        flags += ["--resume-from", "../" + str(chosen_seed.relative_to(REPO / "docs" / "unite")).replace("\\", "/")]
        notes.append(f"warm start from {chosen_seed.parent.name}")
    return {"flags": flags, "hours": hours, "notes": notes, "creature": creature, "skill": skill, "seed": chosen_seed}


def job_excludes(
    plan: dict,
    creatures_dir: Path = CREATURES,
    guard_seeds: Path = GUARD_SEEDS,
    factory_seeds: Path = SEEDS,
    source: str = "PoPunkouterSoftware",
) -> list[str]:
    """Prune unrelated creatures and checkpoints from the cloud tarball so uploads stay well under max_tarball_mb."""
    excludes: list[str] = []
    target_creature = plan.get("creature")
    if creatures_dir.is_dir():
        for p in sorted(creatures_dir.iterdir()):
            if p.is_dir() and p.name != target_creature:
                excludes.append(f"{source}/docs/unite/creatures/{p.name}")
    seed: Path | None = plan.get("seed")
    for label, folder in (("guard_seeds", guard_seeds), ("factory_seeds", factory_seeds)):
        if not folder.is_dir():
            continue
        if seed is None or folder.resolve() not in seed.resolve().parents:
            excludes.append(f"{source}/docs/unite/{label}")
        else:
            keep = seed.parent.name
            for p in sorted(folder.iterdir()):
                if p.name != keep:
                    excludes.append(f"{source}/docs/unite/{label}/{p.name}")
    return excludes


def job_for(item: dict, plan: dict, charter: dict) -> dict:
    """A cloud job like cloud_jobs.json's CPU UNITE jobs, built in memory: one brain per job (the site records it)."""
    template = next(
        j for j in Q.load_jobs()["jobs"] if j["id"] == charter.get("job_template", "unite_r1_walk_slow_cpu")
    )
    slug = re.sub(r"[^a-z0-9_]", "_", f"{plan['creature']}_{plan['skill']}")[:48]
    out = f"../cloud_runs/{{run_id}}/{slug}"
    command = (f"mkdir -p ../cloud_runs/{{run_id}} && .venv/bin/python -u unite_train.py {' '.join(plan['flags'])} "
               f"--out {out} 2>&1 | tee {out}.log; exit ${{PIPESTATUS[0]}}")  # fmt: skip
    return {**template, "id": f"factory_{slug}", "label": f"UNITE factory: {item['title']}", "command": command,
            "hours": plan["hours"], "max_tarball_mb": 60}  # fmt: skip


def build_audience(member: dict, state: State) -> bool:
    """Make an audience creature from code (local, free) with the trainer's own tool."""
    if (CREATURES / member["id"]).is_dir():
        return True
    tools = REPO / "docs" / "unite" / "tools"
    py = tools / ".venv" / ("Scripts/python.exe" if os.name == "nt" else "bin/python")
    p = subprocess.run([str(py), "unite_primitive.py", member["preset"], "--id", member["id"], *member.get("args", []),
                        "--json"], cwd=tools, capture_output=True, text=True, timeout=1800)  # fmt: skip
    ok = p.returncode == 0 and (CREATURES / member["id"]).is_dir()
    state.event("info" if ok else "error", f"built the audience creature {member['id']}" if ok else
                f"could not build {member['id']}: {(p.stderr or p.stdout).strip()[-200:]}")  # fmt: skip
    return ok


class _SiteDown(Exception):
    pass


def add_behaviour(item: dict, state: State) -> str | None:
    """The site behaviour a new item trains under (one per creature + skill), so its runs are recorded."""
    bid = re.sub(r"[^a-z0-9_]", "_", f"{item['creature']}_{item['skill']}")[:60]
    body = {"id": bid, "creature": item["creature"], "skill": item["skill"], "title": item["title"][:80],
            "description": "Added by the UNITE factory.", "importance": max(1, min(10, item["importance"])),
            "requirements": item.get("reason") or ""}  # fmt: skip
    url = site_runs.site_url()
    if not url:
        return None
    req = urllib.request.Request(f"{url}/api/global/behaviours", data=json.dumps(body).encode("utf-8"), method="POST",
                                 headers={"Content-Type": "application/json", "X-Management-Request": "1"})  # fmt: skip
    try:
        urllib.request.urlopen(req, timeout=30).close()
    except urllib.error.HTTPError as e:
        if e.code != 409:  # 409: it exists already
            state.event("error", f"the site refused behaviour {bid}: HTTP {e.code}")
            return None
    except OSError as e:
        raise _SiteDown(str(e)) from e
    state.event("proposed", f"added behaviour '{item['title']}' ({bid}) to the site", bid)
    return bid


def register_work(work: list, state: State, charter: dict) -> bool:
    """Put every planned behaviour on the website (UNITE Home) before it trains, so the owner can see, edit, generate
    a skill for and start any of them there. An audience creature is built first (local and free). True if any added."""
    added = False
    for it in work:
        if it.get("behaviour") or not it.get("skill") or it["status"] not in ("queued", "blocked"):
            continue
        if it["kind"] == "audience":
            member = next((m for m in charter["audience"]["members"] if f"audience:{m['id']}" == it["id"]), None)
            if member is None or member.get("preset") == "custom" or not build_audience(member, state):
                continue
        if not (CREATURES / it["creature"]).is_dir():
            continue
        try:
            if add_behaviour(it, state):
                added = True
        except _SiteDown as e:
            state.event("info", f"site went unreachable while registering behaviours ({e}); will retry next cycle")
            break
    return added


def maybe_launch(
    cloud: Cloud, state: State, charter: dict, work: list, behaviours: dict, budget: dict, site_up: bool = True
) -> str | None:
    """Start the first queued item when the charter allows it, the budget has room and the cloud machine is free."""
    if not charter.get("launching") or "cpu" not in charter.get("devices", ["cpu"]):
        return "launching is off in the charter"
    if owner_controls()["paused"]:
        return "paused on the website"
    if budget["day_usd"] >= budget["day_cap_usd"] or budget["month_usd"] >= budget["month_cap_usd"]:
        return "the budget cap is reached"
    # Wait 15 min only after a manual run (gives a manual queue script room); factory runs chain immediately.
    launched = set(state.data.get("launched", []))
    recent_manual = max(
        (parse_iso((r.get("summary") or {}).get("ended")) for rid, r in state.data["runs"].items()
         if rid not in launched and (r.get("summary") or {}).get("ended")),
        default=None,
    )  # fmt: skip
    if recent_manual and now_utc() - recent_manual < dt.timedelta(minutes=15):
        return "a manual run just ended (a queued manual run may start on the machine)"
    item = next((it for it in work if it["status"] == "queued"), None)
    if item is None:
        return "nothing is queued"
    if item["kind"] == "audience":
        member = next(m for m in charter["audience"]["members"] if f"audience:{m['id']}" == item["id"])
        if not build_audience(member, state):
            return f"could not build {member['id']}"
    if site_up and not item.get("behaviour"):
        try:
            item["behaviour"] = add_behaviour(item, state)
        except _SiteDown:
            site_up = False
    plan = recipe(item, state, charter)
    est_cost = run_cost(plan["hours"] * 3600.0, "cpu", charter["budget"])
    if budget["day_usd"] + est_cost > budget["day_cap_usd"] or budget["month_usd"] + est_cost > budget["month_cap_usd"]:
        return f"the next run (~${est_cost:.2f}) would exceed the budget cap"
    if item["skill"] not in trainer_skills():
        spec = fetch_skill_files(item.get("behaviour"))
        if spec is None:
            local_spec = GENERATED / f"{item['skill']}.json"
            if local_spec.is_file() and (GENERATED / f"{item['skill']}.py").is_file():
                spec = f"../skills/generated/{item['skill']}.json"
            else:
                return f"could not fetch the AI-generated '{item['skill']}' skill from the site"
        plan["flags"] += ["--skill-spec", spec]
        plan["notes"].append(f"AI-generated skill ({spec})")
    # Never collide with an already-running process on po-rl-cpu.
    busy = cloud.cpu_vm_busy()
    if busy is not False:
        return "the cloud CPU VM is still busy (or unreachable over SSH)"
    job = job_for(item, plan, charter)
    excludes = job_excludes(plan, source=job["source"])
    s = cloud.s
    s.use_device("cpu")
    run_id = f"{job['id']}_{dt.datetime.now().strftime('%Y%m%d_%H%M%S')}"
    Q.ensure_bucket(s)
    Q.ensure_vm(s)
    Q.prepare_vm(s)
    Q.launch(s, job, plan["hours"], run_id, self_stop=True, extra_excludes=excludes)
    state.data["launched"].append(run_id)
    state.data["runs"].setdefault(run_id, {})["plan"] = {k: plan[k] for k in ("creature", "skill", "notes", "hours")}
    how = f" ({'; '.join(plan['notes'])})" if plan["notes"] else ""
    state.event("launched", f"started training '{item['title']}' on Google Cloud{how}", item.get("behaviour"), run_id)
    if not site_up or not Q.tell_site(job, plan["hours"], run_id):
        state.data["pending_adopt"] = True
    state.save()  # persist immediately so a later failure cannot forget this launch
    return None


def scout(state: State, charter: dict) -> list:
    """New robot models from the charter's sources, every `every_days`; listed for the owner, never imported."""
    sc = charter.get("scout") or {}
    cache = state.data.setdefault("scout", {})
    last = parse_iso(cache.get("at"))
    if last and now_utc() - last < dt.timedelta(days=float(sc.get("every_days", 7))):
        return cache.get("models", [])
    known = {p.name for p in (REPO / "docs" / "unite" / "creatures").iterdir() if p.is_dir()}
    words = [w.lower() for w in sc.get("keywords", [])]
    models = []
    for src in sc.get("sources", []):
        try:
            req = urllib.request.Request(
                src["api"], headers={"User-Agent": "unite-factory", "Accept": "application/vnd.github+json"}
            )
            with urllib.request.urlopen(req, timeout=20) as r:
                entries = json.loads(r.read().decode("utf-8"))
        except (OSError, ValueError) as e:
            state.event("error", f"scout {src['name']} failed: {e}")
            continue
        for e in entries:
            name = e.get("name", "")
            if e.get("type") != "dir" or not any(w in name.lower() for w in words):
                continue
            status = "known" if name in known else ("seen" if name in state.data["models_seen"] else "new")
            if status == "new":
                state.data["models_seen"].append(name)
            models.append({"name": name, "source": src["name"], "url": src["url"] + name, "status": status})
    new = [m["name"] for m in models if m["status"] == "new"]
    if new:  # one line per scout, not one per model
        shown = ", ".join(new[:6]) + (f" and {len(new) - 6} more" if len(new) > 6 else "")
        state.event("scouted", f"{len(new)} new robot model(s) found: {shown}")
    cache.update({"at": iso(now_utc()), "models": models})
    return models


def cycle(args) -> int:
    charter = load_charter()
    STATE_DIR.mkdir(parents=True, exist_ok=True)
    lock = STATE_DIR / "cycle.lock"
    try:
        fd = os.open(lock, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
        os.write(fd, str(os.getpid()).encode())
        os.close(fd)
    except FileExistsError:
        age = now_utc() - dt.datetime.fromtimestamp(lock.stat().st_mtime, dt.timezone.utc)
        if age < dt.timedelta(hours=3):
            print("another cycle is running", flush=True)
            return 0
        lock.unlink()
        return cycle(args)
    try:
        return _cycle(charter)
    finally:
        lock.unlink(missing_ok=True)


def _cycle(charter: dict) -> int:
    state = State()
    started_at = now_utc()
    baseline = parse_iso(state.data.setdefault("baseline", iso(started_at - dt.timedelta(hours=24))))
    site = site_behaviours()
    if site is not None:
        state.data["behaviours_cache"] = site
        behaviours = site
    else:
        behaviours = state.data.get("behaviours_cache") or {}
    # Process uploads & owner answers first so newly imported characters enter the queue and can launch this cycle.
    reqs = requests(state, charter)
    training, finished, error, cloud = [], set(), None, None
    if charter.get("enabled", True):
        try:
            cloud = Cloud()
            run_ids = cloud.run_ids()
            finished = cloud.finished_ids()
            training = watch_training(cloud, state, charter, run_ids, finished, behaviours)
            judge_finished(cloud, state, charter, finished, behaviours, baseline)
        except Q.Failed as e:
            error = str(e)
            state.event("error", f"the cloud could not be read: {e}")
    if site is not None and state.data.get("pending_adopt"):
        if site_runs.post("/api/global/training/adopt", {}, timeout=300.0) is not None:
            state.data["pending_adopt"] = False
            site = site_behaviours() or site
            state.data["behaviours_cache"] = site
            behaviours = site
    budget = spend(state, charter, training)
    work = work_items(state, charter, behaviours, training)
    if site is not None and register_work(work, state, charter):  # every planned behaviour is on the website
        site = site_behaviours() or site
        state.data["behaviours_cache"] = site
        behaviours = site
        work = work_items(state, charter, behaviours, training)
    why_not = None
    if cloud is not None and not training and not error:
        try:
            why_not = maybe_launch(cloud, state, charter, work, behaviours, budget, site_up=site is not None)
        except Q.Failed as e:
            why_not = f"launch failed: {e}"
            state.event("error", f"could not start training: {e}")
        if why_not is None:  # something started: show it this cycle
            training = watch_training(cloud, state, charter, cloud.run_ids(), finished, behaviours)
            work = work_items(state, charter, behaviours, training)
    over = budget["day_usd"] >= budget["day_cap_usd"] or budget["month_usd"] >= budget["month_cap_usd"]
    paused = owner_controls()["paused"]
    mode = ("off" if not charter.get("enabled", True) else "training" if training else
            "over_budget" if over else "paused" if paused or not charter.get("launching") else "idle")  # fmt: skip
    note = (f"{len(training)} run(s) on Google Cloud" + (" (paused: nothing new starts)" if paused else "") if training
            else "Paused on the website: nothing new starts until you press Resume" if paused else
            "Watching only: it starts training once you approve the charter (scripts/global/unite_factory.json)"
            if not charter.get("launching") else f"Not training: {why_not or 'nothing queued'}")  # fmt: skip
    if error:
        note += f" (cloud unreadable: {error[:120]})"
    results = sorted((r["result"] for r in state.data["runs"].values() if r.get("result")),
                     key=lambda r: r.get("finished_at") or r["run_id"], reverse=True)[:MAX_RESULTS]  # fmt: skip
    status = {
        "version": 1,
        "generated_at": iso(now_utc()),
        "factory": {
            "enabled": bool(charter.get("enabled", True)),
            "mode": mode,
            "note": note,
            "schedule": f"every {cycle_minutes(charter)} min",
            "paused": paused,
            "python": sys.executable,
            "last_cycle_at": iso(started_at),
            "next_cycle_at": iso(started_at + dt.timedelta(minutes=cycle_minutes(charter))),
        },  # fmt: skip
        "budget": budget,
        "requests": reqs,
        "training": training,
        "queue": work,
        "results": results,
        "proposals": proposals(charter, behaviours),
        "models": scout(state, charter),
    }
    status["recent"] = state.recent()
    state.save()
    tmp = STATE_DIR / "status.json.tmp"
    tmp.write_text(json.dumps(status, indent=1), encoding="utf-8")
    os.replace(tmp, STATE_DIR / "status.json")
    sync_status_to_azure(STATE_DIR / "status.json")
    print(f"[factory] {mode}: {note}; today ${budget['day_usd']:.2f}, month ${budget['month_usd']:.2f}", flush=True)
    return 0


def azure_blob_account(appsettings: Path = REPO / "src" / "PoPunkouterSoftware.Api" / "appsettings.json") -> str | None:
    """Extract the Azure Storage account name from AzureBlobStorage:Endpoint (None when unset or emulator)."""
    try:
        blob_cfg = json.loads(appsettings.read_text(encoding="utf-8")).get("AzureBlobStorage") or {}
        endpoint = blob_cfg.get("Endpoint", "")
    except (OSError, ValueError):
        return None
    m = re.match(r"^https://([a-z0-9]{3,24})\.blob\.core\.windows\.net(?:/|$)", endpoint.strip(), re.IGNORECASE)
    return m[1] if m else None


def sync_status_to_azure(status_path: Path) -> bool:
    """Best-effort upload of status.json to Azure Blob Storage (unite-runs/_factory/status.json) for the hosted site."""
    account = azure_blob_account()
    if not account or not status_path.is_file():
        return False
    az = shutil.which("az") or shutil.which("az.cmd")
    if not az:
        candidate = Path(os.environ.get("ProgramFiles", r"C:\Program Files")) / "Microsoft SDKs/Azure/CLI2/wbin/az.cmd"
        az = str(candidate) if candidate.is_file() else None
    if not az:
        return False
    try:
        p = subprocess.run(
            [
                az, "storage", "blob", "upload",
                "--account-name", account,
                "--container-name", "unite-runs",
                "--name", "_factory/status.json",
                "--file", str(status_path),
                "--overwrite", "--auth-mode", "login", "--only-show-errors",
            ],
            capture_output=True, text=True, timeout=30,
        )  # fmt: skip
        if p.returncode == 0:
            print(f"[azure] synced status.json to {account}/unite-runs/_factory/status.json", flush=True)
            return True
        print(f"[azure] status sync skipped ({p.returncode}): {(p.stderr or p.stdout).strip()[:160]}", flush=True)
    except (OSError, subprocess.TimeoutExpired) as e:
        print(f"[azure] status sync skipped: {e}", flush=True)
    return False


def show_status(args) -> int:
    p = STATE_DIR / "status.json"
    if not p.is_file():
        print("the factory has not run yet: python scripts/global/unite_factory.py cycle")
        return 1
    s = json.loads(p.read_text(encoding="utf-8"))
    f, b = s["factory"], s["budget"]
    print(f"{f['mode']}: {f['note']}  (last cycle {f['last_cycle_at']})")
    print(f"spend: today ${b['day_usd']:.2f} of ${b['day_cap_usd']:.2f}, ", end="")
    print(f"month ${b['month_usd']:.2f} of ${b['month_cap_usd']:.2f}")
    for t in s["training"]:
        print(f"  training {t['skill']} ({t['owner']}): iter {t['iter']}/{t['iters']}  {t['run_id']}")
    for r in s["results"][:5]:
        print(f"  result {r['skill']}: {r['verdict']} - {r['summary']}")
    open_req = [r for r in s["requests"] if r["status"] == "open"]
    print(f"requests for you: {len(open_req)} open")
    for e in s["recent"][:8]:
        print(f"  {e['at']} [{e['kind']}] {e['summary']}")
    return 0


def show_next(args) -> int:
    """What the factory would start next, and with which trainer command (starts nothing)."""
    charter, state = load_charter(), State()
    behaviours = site_behaviours()
    if behaviours is None:
        behaviours = state.data.get("behaviours_cache") or {}
    work = work_items(state, charter, behaviours, [])
    for it in work[:12]:
        rank = f"#{it['owner_rank']} " if it["owner_rank"] else ""
        print(f"  {rank}{it['score']:>4} {it['status']:<8} {it['id']:<40} {it['reason'][:70]}")
    item = next((it for it in work if it["status"] == "queued"), None)
    if item:
        plan = recipe(item, state, charter)
        print(f"next: {item['title']} ({plan['hours']:g} h)\n  " + job_for(item, plan, charter)["command"])
    return 0


def cycle_minutes(charter: dict) -> int:
    """How often the scheduled task runs a cycle (the charter's cycle_minutes; 5 to 1440, default 15)."""
    try:
        return min(1440, max(5, int(charter.get("cycle_minutes", 15))))
    except (TypeError, ValueError):
        return 15


def register(args) -> int:
    minutes = cycle_minutes(load_charter())
    py = sys.executable
    script = Path(__file__).resolve()
    ps = (
        f"$a = New-ScheduledTaskAction -Execute '{py}' -Argument '\"{script}\" cycle' -WorkingDirectory '{REPO}';"
        "$t = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(2) "
        f"-RepetitionInterval (New-TimeSpan -Minutes {minutes});"
        "$s = New-ScheduledTaskSettingsSet -StartWhenAvailable -MultipleInstances IgnoreNew "
        "-ExecutionTimeLimit (New-TimeSpan -Hours 3) -DontStopIfGoingOnBatteries -AllowStartIfOnBatteries;"
        f"Register-ScheduledTask -TaskName '{TASK_NAME}' -Action $a -Trigger $t -Settings $s "
        "-Description 'UNITE factory: watch cloud training, test finished brains, update /global/factory "
        "(scripts/global/unite_factory.py cycle).' -Force | Out-Null;"
        f"Get-ScheduledTask -TaskName '{TASK_NAME}' | Select-Object TaskName, State,"
        " @{n='Next run';e={(Get-ScheduledTaskInfo $_).NextRunTime}} | Format-List"
    )
    return subprocess.run(["powershell", "-NoProfile", "-Command", ps]).returncode


def unregister(args) -> int:
    ps = f"Unregister-ScheduledTask -TaskName '{TASK_NAME}' -Confirm:$false"
    return subprocess.run(["powershell", "-NoProfile", "-Command", ps]).returncode


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(prog="unite_factory.py", description=__doc__.split("\n\n")[0])
    sub = ap.add_subparsers(dest="cmd", required=True)
    for name, fn in (
        ("cycle", cycle),
        ("status", show_status),
        ("next", show_next),
        ("register", register),
        ("unregister", unregister),
    ):
        sub.add_parser(name).set_defaults(fn=fn)
    a = ap.parse_args(argv)
    return a.fn(a)


if __name__ == "__main__":
    sys.exit(main())
