"""The UNITE factory: watches every cloud training run, tests each finished brain like the robot would, keeps the
spend inside the charter's budget, and asks the owner for what only a person can give (skinned meshes, decisions).

    python scripts/global/unite_factory.py cycle          # one pass (the scheduled task runs this every cycle_minutes)
    python scripts/global/unite_factory.py status         # print the last status in plain words
    python scripts/global/unite_factory.py next           # what it would start next, and how (starts nothing)
    python scripts/global/unite_factory.py register       # Windows scheduled task: `cycle` every cycle_minutes
    python scripts/global/unite_factory.py unregister

The charter is scripts/global/unite_factory.json (owner-edited). A cycle:
  1. reads the Google Cloud bucket (scripts/gcp/cloud_jobs.json defaults): which runs train now, which finished;
  2. pulls each newly finished UNITE run into unite/cloud_runs/ and runs PoRobotTrain's acceptance on its brain
     (Scripts/accept_brain.ps1: the twin, then every bring-up stage through the robot's own loop and safety guard on the
     calibrated twin) and records the verdict next to the 10-condition cloud eval;
  3. adds up what the runs cost (SUMMARY seconds x the charter's hourly rate) against the day and month caps;
  4. lists the owner's requests (charter "requests") and takes over the models the owner added for them on UNITE Home
     (characters.json: Home builds each mesh into a model, the one place to add one);
  5. reads the site's behaviours (what would train next), the charter's proposals, and every `every_days` scouts new
     robot models (listed only, never imported);
  6. writes scripts/global/.local/unite_factory/status.json (the site's /global/factory page) and appends to
     events.jsonl.
  7. when the charter says "launching": true (CPU only, owner 2026-12-14), the cloud machine is free and the budget
     has room, starts the first queued work item: the owner's order (priorities.json, from the site) first, then the
     score; site behaviours that do not pass yet, the charter's proposals, its audience creatures (built from code
     first). Recipes: the R1's guarded stand/walk recipes, adjusted after a failed attempt; small creatures from
     scratch. Each finished run's checkpoint becomes the next attempt's warm start (unite/factory_seeds/).
It never touches the real robot. Python standard library only; the cloud through scripts/gcp/gcp_queue.py's
gcloud helpers.
"""

from __future__ import annotations

import argparse
import base64
import datetime as dt
import email.utils
import hashlib
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]  # PoPunkouterSoftware
WORKSPACE = REPO.parent  # the sibling Po repos
CHARTER = HERE / "unite_factory.json"
STATE_DIR = HERE / ".local" / "unite_factory"
CLOUD_RUNS = REPO / "unite" / "cloud_runs"
LAPTOP_RUNS = REPO / "unite" / "behaviour_runs"
TASK_NAME = "PoPunkouterSoftware UNITE factory"
REQUEST_ID = re.compile(r"^[a-z0-9][a-z0-9_-]{0,63}$")
MAX_RECENT, MAX_RESULTS = 50, 20

if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))
if str(HERE.parent / "gcp") not in sys.path:
    sys.path.insert(0, str(HERE.parent / "gcp"))
import colab_cli_bridge as COLAB  # noqa: E402  (headless Google Colab Pro+/Ultra GPU CLI bridge)
import gcp_queue as Q  # noqa: E402  (gcloud helpers and the bucket/VM settings)
import site_runs  # noqa: E402  (the local site's API)
from unite_factory_helpers import (  # noqa: E402  (re-exported pure helpers)
    DEVICE_SPEED_ORDER,
    NO_WINDOW,
    grade_eval_corners,
    has_local_nvidia_gpu,
    iso,
    last_iter_line,
    now_utc,
    parse_env,
    parse_iso,
    parse_summary,
    pick_fastest_device,
    run_cost,
    run_started,
    trainer_args,
    verdict_of,
)

# --------------------------------------------------------------------------- state


class State:
    def __init__(self, folder: Path = STATE_DIR):
        self.folder = folder
        self.path = folder / "state.json"
        self.events_path = folder / "events.jsonl"
        self.data = json.loads(self.path.read_text(encoding="utf-8")) if self.path.is_file() else {}
        self.data.setdefault("runs", {})  # run_id -> {env, summary, result, seen_running}
        self.data.setdefault("launched", [])  # run ids the factory started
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
        self._auth_ok: bool | None = None

    def is_authenticated(self) -> bool:
        """True when gcloud CLI has an active signed-in account (cached per cycle)."""
        if self._auth_ok is None:
            out = Q.gcloud("auth", "list", "--filter=status:ACTIVE", "--format=value(account)", check=False)
            self._auth_ok = bool(out.strip())
        return self._auth_ok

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
                capture_output=True, text=True, timeout=25, creationflags=NO_WINDOW,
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
        job = {"source": "PoPunkouterSoftware", "artifacts": ["unite/cloud_runs"]}
        Q.pull_run(self.s, job, run_id, into_repo=True)


# --------------------------------------------------------------------------- a cycle


def load_charter() -> dict:
    return json.loads(CHARTER.read_text(encoding="utf-8"))


def behaviour_key(creature: str | None, skill: str | None) -> str:
    return f"{creature}/{skill}"


_LAST_SITE_SKILL_BODY_TYPES: dict[str, list[str]] = {}


def _is_matrix_behaviour_id(bid: str | None) -> bool:
    return bool(bid) and "_mx_" in str(bid).lower()


def _behaviour_dict_key(creature: str | None, skill: str | None, bid: str | None) -> str:
    base = behaviour_key(creature, skill)
    return f"{base}#{bid}" if _is_matrix_behaviour_id(bid) else base


def _azure_list_behaviours() -> dict | None:
    """Read non-retired behaviours directly from Azure Table Storage (`UniteBehaviours`, RowKey='meta')
    when no local site is running (e.g. inside the Azure Container Apps Scheduled Job)."""
    account = azure_blob_account()
    token = _azure_table_token()
    if not account or not token:
        return None
    base_url = f"https://{account}.table.core.windows.net/UniteBehaviours()?$filter=RowKey%20eq%20%27meta%27"
    headers = {
        "Authorization": f"Bearer {token}",
        "x-ms-version": "2020-12-06",
        "x-ms-date": email.utils.formatdate(usegmt=True),
        "Accept": "application/json;odata=nometadata",
    }
    out: dict = {}
    next_pk, next_rk = None, None
    for _ in range(25):
        url = base_url
        if next_pk:
            url += f"&NextPartitionKey={urllib.parse.quote(next_pk, safe='')}"
        if next_rk:
            url += f"&NextRowKey={urllib.parse.quote(next_rk, safe='')}"
        req = urllib.request.Request(url, headers=headers, method="GET")
        try:
            with urllib.request.urlopen(req, timeout=30) as resp:
                data = json.loads(resp.read().decode("utf-8", errors="replace"))
                next_pk = resp.headers.get("x-ms-continuation-NextPartitionKey")
                next_rk = resp.headers.get("x-ms-continuation-NextRowKey")
        except (OSError, ValueError):
            return out if out else None
        for row in data.get("value") or []:
            if not isinstance(row, dict) or row.get("Retired"):
                continue
            bid = str(row.get("PartitionKey") or row.get("Id") or "").strip()
            creature = str(row.get("Creature") or "unitree_r1_a5").strip()
            skill = str(row.get("Skill") or "").strip()
            if not bid or not skill:
                continue
            item = {
                "id": bid,
                "creature": creature,
                "skill": skill,
                "title": str(row.get("Title") or skill),
                "description": str(row.get("Description") or ""),
                "requirements": str(row.get("Requirements") or ""),
                "importance": row.get("Importance") if row.get("Importance") is not None else 5,
                "status": str(row.get("Status") or "not_trained"),
                "queued": bool(row.get("Queued", True)),
                "latestVersion": row.get("LatestVersion"),
                "minTrainingHours": row.get("MinTrainingHours"),
                "hardenExtraTime": bool(row.get("HardenExtraTime", False)),
                "useSuperMimic": bool(row.get("UseSuperMimic", False)),
                "useLoRaPeft": bool(row.get("UseLoRaPeft", False)),
                "useAmpStyle": bool(row.get("UseAmpStyle", False)),
                "updatedAt": row.get("UpdatedAt"),
            }
            out.setdefault(_behaviour_dict_key(creature, skill, bid), item)
        if not next_pk:
            break
    return out


def site_behaviours() -> dict | None:
    """The site's behaviours keyed "creature/skill" (the first one per pair); falls back to Azure Table Storage
    when running headless in Azure without localhost:8000."""
    try:
        url = None if os.environ.get("UNITE_CLOUD_ONLY") == "1" else site_runs.site_url()
        if not url:
            return _azure_list_behaviours()
        with urllib.request.urlopen(f"{url}/api/global/behaviours", timeout=15) as r:
            payload = json.loads(r.read().decode("utf-8"))
        items = payload.get("behaviours", [])
    except (OSError, ValueError):
        return _azure_list_behaviours()
    body_types: dict[str, list[str]] = {}
    for sk in payload.get("skills") or []:
        if not isinstance(sk, dict):
            continue
        sid = str(sk.get("id") or "").strip()
        raw_bt = sk.get("bodyTypes") if sk.get("bodyTypes") is not None else sk.get("body_types")
        if sid and isinstance(raw_bt, list):
            body_types[sid] = [str(k).strip().lower() for k in raw_bt if str(k).strip()]
    if body_types:
        _LAST_SITE_SKILL_BODY_TYPES.clear()
        _LAST_SITE_SKILL_BODY_TYPES.update(body_types)
    out = {}
    for b in items:
        out.setdefault(_behaviour_dict_key(b.get("creature"), b.get("skill"), b.get("id")), b)
    return out


def run_info(cloud: Cloud, state: State, run_id: str) -> dict:
    rec = state.data["runs"].setdefault(run_id, {})
    if "env" not in rec:
        rec["env"] = parse_env(cloud.cat(cloud.uri(run_id, "job.env")))
    env = rec["env"]
    targs = trainer_args(env.get("COMMAND", "")) or {}
    rec_dev = rec.get("device")
    if rec_dev in ("gpu", "cpu"):
        device = rec_dev
    else:
        cmd = env.get("COMMAND", "")
        setup = env.get("SETUP", "")
        device = (
            "gpu"
            if (
                "gpu" in env.get("JOB_ID", "")
                or "--backend warp" in cmd
                or "mujoco-warp" in setup
                or "--torch-backend=cu" in setup
            )
            else "cpu"
        )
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
        logs = [u for u in cloud.ls(cloud.uri(run_id, f"unite/cloud_runs/{run_id}/*.log"))]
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
            "base_behaviours": _base_behaviours_for(
                t.get("creature"), t.get("skill"), info["env"].get("COMMAND"), info["rec"].get("plan")
            ),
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
                           capture_output=True, text=True, timeout=3600, creationflags=NO_WINDOW)  # fmt: skip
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
    """Keep the best warm-start checkpoint; never save a 0-pass collapse or overwrite a stronger checkpoint."""
    if not accepted and int(passed) <= 0:
        return False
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
            if "Did not find existing container at:" in str(e):
                rec["skip"] = "missing GCS artifacts (legacy path)"
                state.event("info", f"skipped {run_id}: GCS artifact folder missing", None, run_id, True)
            else:
                state.event("error", f"could not pull {run_id}: {e}", None, run_id, False)
            continue
        ev_path, pol_path = brain_dir / "eval.json", brain_dir / "policy.json"
        ev = json.loads(ev_path.read_text(encoding="utf-8")) if ev_path.is_file() else {}
        pol = json.loads(pol_path.read_text(encoding="utf-8")) if pol_path.is_file() else {}
        passed, req_total, failing, opt_passed, opt_total = grade_eval_corners(ev, t.get("creature"))
        opt_label = f" (+{opt_passed}/{opt_total} optional)" if opt_total else ""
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
            "finished",
            f"{t['skill']}: {passed}/{req_total}{opt_label} cloud test conditions passed",
            beh,
            run_id,
            req_total > 0 and passed == req_total,
        )
        r1 = t.get("creature") == charter["creature"]
        verdict = accept_brain(charter, brain_dir) if r1 else None  # PoRobotTrain is the R1's twin only
        accepted = bool(verdict and verdict.get("accepted")) if r1 else bool(pol.get("ready"))
        if (brain_dir / "latest.pt").is_file():  # keep the best checkpoint as warm start (never regress)
            seed = SEEDS / f"{t.get('creature')}__{t['skill']}"
            if should_update_seed(
                state, t.get("creature") or "", t["skill"], accepted, passed + opt_passed, seed / "latest.pt"
            ):
                seed.mkdir(parents=True, exist_ok=True)
                shutil.copy2(brain_dir / "latest.pt", seed / "latest.pt")
        chips = rehearsal_chips(verdict)
        stage_fails = [s for s, v in chips.items() if v != "pass"]
        summary = (
            f"{passed}/{req_total} conditions{opt_label}"
            + (f"; failing {', '.join(failing)}" if failing else "")
            + (
                "; robot rehearsal passed"
                if chips and not stage_fails
                else f"; robot rehearsal failed at {', '.join(stage_fails)}"
                if stage_fails
                else "; not rehearsed"
                if r1 and (not verdict or verdict.get("error"))
                else ""
            )
        )
        final_verdict = verdict_of(passed, req_total, pol.get("ready"), accepted, tries, max_attempts)
        rec["result"] = {"run_id": run_id, "behaviour": beh, "skill": t["skill"], "finished_at": iso(ended),
                         "corners_passed": passed, "corners_total": req_total, "failing": failing, "accepted": accepted,
                         "rehearsal": chips, "verdict": final_verdict,
                         "summary": summary,
                         "brain_dir": str(brain_dir.relative_to(REPO)).replace("\\", "/")}  # fmt: skip
        kind = "accepted" if final_verdict == "promote" else "rejected"
        said = "ready for your review (mark it Complete on the site)" if kind == "accepted" else summary
        state.event(kind, f"{t['skill']}: {said}", beh, run_id, kind == "accepted")
        state.data["pending_adopt"] = True


def watch_colab_training(state: State, charter: dict, behaviours: dict, runs_root: Path = CLOUD_RUNS) -> list:
    """Watch active headless Google Colab GPU runs tracked via `unite/cloud_runs/*/colab_status.json`."""
    training: list[dict] = []
    if not runs_root.is_dir():
        return training
    for status_path in sorted(runs_root.glob("*/colab_status.json")):
        try:
            st = json.loads(status_path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        if st.get("status") != "running":
            continue
        run_id = st.get("run_id") or status_path.parent.name
        creature = st.get("creature")
        skill = st.get("skill")
        beh_id = st.get("behaviour") or behaviours.get(behaviour_key(creature, skill), {}).get("id")
        started = parse_iso(st.get("started_at")) or run_started(run_id) or now_utc()
        elapsed_s = max(0, int((now_utc() - started).total_seconds()))
        pid = st.get("pid")
        # If the local supervisor exited unexpectedly (e.g. dev server restart), try re-attaching first
        # before stopping the remote VM so a healthy live Colab training run is never killed.
        if not COLAB._pid_alive(pid) and elapsed_s > 60:
            reattached = None
            try:
                reattached = COLAB.reattach_detached_run(run_id)
            except Exception:  # noqa: BLE001
                reattached = None
            if reattached:
                st["pid"] = reattached.get("pid")
                state.event(
                    "info",
                    f"{skill or run_id}: re-attached Colab supervisor (PID {reattached.get('pid')})",
                    beh_id,
                    run_id,
                )
            else:
                try:
                    COLAB.stop_run(run_id)
                except Exception:  # noqa: BLE001
                    pass
                st.update(
                    {
                        "status": "finished",
                        "exit_code": 1,
                        "ended_at": iso(now_utc()),
                        "last_line": "Supervisor process exited unexpectedly",
                    }
                )
                try:
                    status_path.write_text(json.dumps(st, indent=2), encoding="utf-8")
                except OSError:
                    pass
                rec = state.data["runs"].setdefault(run_id, {})
                if "result" not in rec:
                    rec["device"] = "colab_gpu"
                    rec["result"] = {
                        "run_id": run_id,
                        "behaviour": beh_id,
                        "skill": skill or run_id,
                        "finished_at": iso(now_utc()),
                        "corners_passed": None,
                        "corners_total": None,
                        "failing": [],
                        "accepted": False,
                        "rehearsal": {},
                        "verdict": "retry",
                        "infra_fail": True,
                        "summary": "Colab supervisor exited unexpectedly",
                    }
                    state.event(
                        "skipped",
                        f"{skill or run_id}: Colab supervisor exited unexpectedly (VM stopped; retry unaffected)",
                        beh_id,
                        run_id,
                        False,
                    )
                continue
        training.append(
            {
                "run_id": run_id,
                "behaviour": beh_id,
                "skill": skill,
                "creature": creature,
                "owner": "factory" if run_id in state.data.get("launched", []) else "manual",
                "device": "colab_gpu",
                "started_at": iso(started),
                "elapsed_s": elapsed_s,
                "hours_budget": 1.0,
                "iter": st.get("iter"),
                "iters": st.get("iters"),
                "last_line": st.get("last_line") or f"Training on {st.get('gpu') or 'Google Colab GPU'}",
                "base_behaviours": _base_behaviours_for(
                    creature,
                    skill,
                    st.get("command") or ((state.data.get("runs") or {}).get(run_id) or {}).get("env", {}).get("COMMAND"),
                    ((state.data.get("runs") or {}).get(run_id) or {}).get("plan"),
                ),
            }
        )
    return training


def is_colab_alloc_failure(st: dict) -> bool:
    """True when a Colab run failed on allocation or websocket disconnect before iter 1 (not a trainer crash)."""
    msg = (st.get("last_line") or "").lower()
    if any(
        tok in msg
        for tok in (
            "could not allocate a colab",
            "allocation refused",
            "precondition failed",
            "websocket",
            "connection lost",
        )
    ):
        return True
    if not st.get("gpu") and int(st.get("iter") or 0) == 0 and st.get("exit_code") not in (None, 0, "0"):
        return True
    return False


def judge_finished_colab(
    state: State, charter: dict, behaviours: dict, baseline: dt.datetime, runs_root: Path = CLOUD_RUNS
) -> None:
    """Evaluate newly finished headless Google Colab GPU runs identically to GCP runs."""
    if not runs_root.is_dir():
        return
    max_attempts = int(charter.get("max_attempts", 3))
    for status_path in sorted(runs_root.glob("*/colab_status.json")):
        try:
            st = json.loads(status_path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        if st.get("status") != "finished":
            continue
        run_id = st.get("run_id") or status_path.parent.name
        rec = state.data["runs"].setdefault(run_id, {})
        rec["device"] = "colab_gpu"
        summary_path = status_path.parent / "SUMMARY.txt"
        if "summary" not in rec and summary_path.is_file():
            rec["summary"] = parse_summary(summary_path.read_text(encoding="utf-8", errors="replace"))
        if "result" in rec or rec.get("skip"):
            continue
        started = parse_iso(st.get("started_at")) or run_started(run_id)
        if not started or started < baseline:
            rec["skip"] = "before the factory started"
            continue
        creature = st.get("creature") or ""
        skill = st.get("skill") or ""
        slug = st.get("slug") or f"{creature}_{skill}"
        if not skill:
            rec["skip"] = "not one UNITE trainer run"
            continue
        brain_dir = status_path.parent / slug
        ev_path, pol_path = brain_dir / "eval.json", brain_dir / "policy.json"
        ev = json.loads(ev_path.read_text(encoding="utf-8")) if ev_path.is_file() else {}
        pol = json.loads(pol_path.read_text(encoding="utf-8")) if pol_path.is_file() else {}
        passed, req_total, failing, opt_passed, opt_total = grade_eval_corners(ev, creature)
        opt_label = f" (+{opt_passed}/{opt_total} optional)" if opt_total else ""
        beh = st.get("behaviour") or behaviours.get(behaviour_key(creature, skill), {}).get("id")
        ended = parse_iso(st.get("ended_at")) or parse_iso((rec.get("summary") or {}).get("ended"))
        tries = attempts_of(state, creature, skill)
        exit_code = st.get("exit_code")
        if exit_code not in (None, 0, "0") or not pol:
            alloc_fail = is_colab_alloc_failure(st)
            if alloc_fail:
                rec["result"] = {
                    "run_id": run_id,
                    "behaviour": beh,
                    "skill": skill,
                    "finished_at": iso(ended),
                    "corners_passed": None,
                    "corners_total": None,
                    "failing": [],
                    "accepted": False,
                    "rehearsal": {},
                    "verdict": "retry",
                    "infra_fail": True,
                    "summary": "Colab GPU unavailable (allocation refused; retry not counted)",
                }
                state.event(
                    "skipped",
                    f"{skill}: Colab GPU allocation refused (does not count against retry cap)",
                    beh,
                    run_id,
                    False,
                )
            else:
                verdict = verdict_of(None, None, False, False, tries, max_attempts)
                rec["result"] = {
                    "run_id": run_id,
                    "behaviour": beh,
                    "skill": skill,
                    "finished_at": iso(ended),
                    "corners_passed": None,
                    "corners_total": None,
                    "failing": [],
                    "accepted": False,
                    "rehearsal": {},
                    "verdict": verdict,
                    "summary": f"Colab GPU run failed (exit {exit_code})",
                }
                state.event(
                    "rejected", f"{skill}: Colab GPU training run failed (exit {exit_code})", beh, run_id, False
                )
            state.data["pending_adopt"] = True
            continue
        state.event(
            "finished",
            f"{skill}: {passed}/{req_total}{opt_label} cloud test conditions passed (Colab GPU)",
            beh,
            run_id,
            req_total > 0 and passed == req_total,
        )
        r1 = creature == charter["creature"]
        verdict = accept_brain(charter, brain_dir) if r1 else None
        accepted = bool(verdict and verdict.get("accepted")) if r1 else bool(pol.get("ready"))
        if (brain_dir / "latest.pt").is_file():
            seed = SEEDS / f"{creature}__{skill}"
            if should_update_seed(state, creature, skill, accepted, passed + opt_passed, seed / "latest.pt"):
                seed.mkdir(parents=True, exist_ok=True)
                shutil.copy2(brain_dir / "latest.pt", seed / "latest.pt")
        chips = rehearsal_chips(verdict)
        stage_fails = [s for s, v in chips.items() if v != "pass"]
        summary = (
            f"{passed}/{req_total} conditions{opt_label}"
            + (f"; failing {', '.join(failing)}" if failing else "")
            + (
                "; robot rehearsal passed"
                if chips and not stage_fails
                else f"; robot rehearsal failed at {', '.join(stage_fails)}"
                if stage_fails
                else "; not rehearsed"
                if r1 and (not verdict or verdict.get("error"))
                else ""
            )
        )
        final_verdict = verdict_of(passed, req_total, pol.get("ready"), accepted, tries, max_attempts)
        rel_brain = str(brain_dir.relative_to(REPO)).replace("\\", "/") if REPO in brain_dir.parents else str(brain_dir)
        rec["result"] = {
            "run_id": run_id,
            "behaviour": beh,
            "skill": skill,
            "finished_at": iso(ended),
            "corners_passed": passed,
            "corners_total": req_total,
            "failing": failing,
            "accepted": accepted,
            "rehearsal": chips,
            "verdict": final_verdict,
            "summary": summary,
            "brain_dir": rel_brain,
        }
        kind = "accepted" if final_verdict == "promote" else "rejected"
        said = "ready for your review (mark it Complete on the site)" if kind == "accepted" else summary
        state.event(kind, f"{skill}: {said}", beh, run_id, kind == "accepted")
        state.data["pending_adopt"] = True


def judge_finished_laptop(
    state: State,
    charter: dict,
    behaviours: dict,
    baseline: dt.datetime,
    *,
    runs_root: Path = LAPTOP_RUNS,
    active_run_ids: set[str] | None = None,
) -> None:
    """Evaluate finished local laptop runs (GPU/CPU), update seeds, and queue auto-publish."""
    if not runs_root.is_dir():
        return
    launched = set(state.data.get("launched", []))
    active = active_run_ids or set()
    max_attempts = int(charter.get("max_attempts", 3))
    for run_dir in sorted(p for p in runs_root.iterdir() if p.is_dir()):
        run_id = run_dir.name
        if run_id in active:
            continue
        existing = state.data["runs"].get(run_id) or {}
        if existing.get("result") or existing.get("skip"):
            continue
        pol_path = run_dir / "policy.json"
        ev_path = run_dir / "eval.json"
        exit_path = run_dir / "exit_code.txt"
        if not pol_path.is_file() and not exit_path.is_file():
            continue
        started = run_started(run_id)
        if run_id not in launched and started is not None and started < baseline:
            continue
        try:
            pol = json.loads(pol_path.read_text(encoding="utf-8")) if pol_path.is_file() else {}
        except (OSError, ValueError):
            pol = {}
        try:
            ev = json.loads(ev_path.read_text(encoding="utf-8")) if ev_path.is_file() else {}
        except (OSError, ValueError):
            ev = {}
        exit_code: int | str | None = 0 if pol else None
        if exit_path.is_file():
            raw_exit = exit_path.read_text(encoding="utf-8", errors="ignore").strip()
            if raw_exit:
                exit_code = int(raw_exit) if raw_exit.lstrip("-").isdigit() else raw_exit
        plan = existing.get("plan") or {}
        if not plan and (run_dir / "launch.txt").is_file():
            try:
                plan = trainer_args((run_dir / "launch.txt").read_text(encoding="utf-8", errors="ignore")) or {}
            except OSError:
                plan = {}
        creature = plan.get("creature") or pol.get("creature") or ""
        skill = plan.get("skill") or pol.get("skill") or ""
        if not creature or not skill:
            continue
        rec = state.data["runs"].setdefault(run_id, {})
        rec.setdefault("device", "laptop_gpu")
        rec.setdefault("plan", {k: plan.get(k) for k in ("creature", "skill", "notes", "hours") if k in plan})
        beh = behaviours.get(behaviour_key(creature, skill), {}).get("id")
        if not beh and existing.get("behaviour"):
            beh = existing.get("behaviour")
        marker = pol_path if pol_path.is_file() else exit_path
        ended = dt.datetime.fromtimestamp(marker.stat().st_mtime, dt.timezone.utc)
        tries = attempts_of(state, creature, skill)
        if exit_code not in (None, 0, "0") or not pol:
            verdict = verdict_of(None, None, False, False, tries, max_attempts)
            rec["result"] = {
                "run_id": run_id,
                "behaviour": beh,
                "skill": skill,
                "finished_at": iso(ended),
                "corners_passed": None,
                "corners_total": None,
                "failing": [],
                "accepted": False,
                "rehearsal": {},
                "verdict": verdict,
                "summary": f"Laptop run failed (exit {exit_code})",
            }
            state.event("rejected", f"{skill}: Laptop training run failed (exit {exit_code})", beh, run_id, False)
            state.data["pending_adopt"] = True
            continue
        passed, req_total, failing, opt_passed, opt_total = grade_eval_corners(ev, creature)
        opt_label = f" (+{opt_passed}/{opt_total} optional)" if opt_total else ""
        state.event(
            "finished",
            f"{skill}: {passed}/{req_total}{opt_label} test conditions passed (Laptop)",
            beh,
            run_id,
            req_total > 0 and passed == req_total,
        )
        r1 = creature == charter["creature"]
        rehearsal = accept_brain(charter, run_dir) if r1 else None
        accepted = bool(rehearsal and rehearsal.get("accepted")) if r1 else bool(pol.get("ready"))
        if (run_dir / "latest.pt").is_file():
            seed = SEEDS / f"{creature}__{skill}"
            if should_update_seed(state, creature, skill, accepted, passed + opt_passed, seed / "latest.pt"):
                seed.mkdir(parents=True, exist_ok=True)
                shutil.copy2(run_dir / "latest.pt", seed / "latest.pt")
        chips = rehearsal_chips(rehearsal)
        stage_fails = [s for s, v in chips.items() if v != "pass"]
        summary = (
            f"{passed}/{req_total} conditions{opt_label}"
            + (f"; failing {', '.join(failing)}" if failing else "")
            + (
                "; robot rehearsal passed"
                if chips and not stage_fails
                else f"; robot rehearsal failed at {', '.join(stage_fails)}"
                if stage_fails
                else "; not rehearsed"
                if r1 and (not rehearsal or rehearsal.get("error"))
                else ""
            )
        )
        final_verdict = verdict_of(passed, req_total, pol.get("ready"), accepted, tries, max_attempts)
        rel_brain = str(run_dir.relative_to(REPO)).replace("\\", "/") if REPO in run_dir.parents else str(run_dir)
        rec["result"] = {
            "run_id": run_id,
            "behaviour": beh,
            "skill": skill,
            "finished_at": iso(ended),
            "corners_passed": passed,
            "corners_total": req_total,
            "failing": failing,
            "accepted": accepted,
            "rehearsal": chips,
            "verdict": final_verdict,
            "summary": summary,
            "brain_dir": rel_brain,
            "policy_sha256": pol.get("policy_sha256"),
            "not_ready_reasons": pol.get("not_ready_reasons") or [],
        }
        kind = "accepted" if final_verdict == "promote" else "rejected"
        said = "ready for your review (mark it Complete on the site)" if kind == "accepted" else summary
        state.event(kind, f"{skill}: {said}", beh, run_id, kind == "accepted")
        state.data["pending_adopt"] = True


def _resolve_tool_python() -> list[str]:
    """Return the Python command for running UNITE tools (`brains.py`, `run_report.py`, `build_global_data.py`)."""
    candidates = [
        REPO / "scripts" / "global" / ".local" / "envs" / "robottrain" / "Scripts" / "python.exe",
        REPO / "scripts" / "global" / ".local" / "envs" / "robottrain" / "bin" / "python",
        REPO / "unite" / "tools" / ".venv" / "Scripts" / "python.exe",
        REPO / "unite" / "tools" / ".venv" / "bin" / "python",
    ]
    for cand in candidates:
        if cand.is_file():
            return [str(cand)]
    uv = shutil.which("uv")
    if uv:
        return [
            uv,
            "run",
            "--no-project",
            "--python",
            "3.12",
            "--with",
            "onnx==1.23.2",
            "--with",
            "numpy==2.5.5",
            "python",
        ]
    return [sys.executable]


def _azure_table_token() -> str | None:
    """Acquire an Entra bearer token for Azure Storage Table REST calls via `az` (never logged)."""
    az = _find_az()
    if not az:
        return None
    try:
        res = subprocess.run(
            [
                az,
                "account",
                "get-access-token",
                "--resource",
                "https://storage.azure.com/",
                "--query",
                "accessToken",
                "-o",
                "tsv",
                "--only-show-errors",
            ],
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            timeout=30,
            creationflags=NO_WINDOW,
        )
    except (OSError, subprocess.SubprocessError):
        return None
    token = (res.stdout or "").strip()
    return token if res.returncode == 0 and token else None


def _azure_table_request(
    method: str,
    account: str,
    table: str,
    partition_key: str,
    row_key: str,
    token: str,
    body: dict | None = None,
    if_match: str | None = None,
) -> tuple[int, dict | None]:
    """Send a single-entity Azure Table Storage REST request and return `(status_code, json_body_or_none)`."""
    pk_enc = urllib.parse.quote(partition_key.replace("'", "''"), safe="")
    rk_enc = urllib.parse.quote(row_key.replace("'", "''"), safe="")
    url = f"https://{account}.table.core.windows.net/{table}(PartitionKey='{pk_enc}',RowKey='{rk_enc}')"
    headers = {
        "Authorization": f"Bearer {token}",
        "x-ms-version": "2020-12-06",
        "x-ms-date": email.utils.formatdate(usegmt=True),
        "Accept": "application/json;odata=nometadata",
    }
    data: bytes | None = None
    if body is not None:
        headers["Content-Type"] = "application/json"
        data = json.dumps(body, separators=(",", ":")).encode("utf-8")
    if if_match is not None:
        headers["If-Match"] = if_match
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=30) as resp:
            raw = resp.read().decode("utf-8", errors="replace").strip()
            parsed = json.loads(raw) if raw else None
            return resp.status, parsed if isinstance(parsed, dict) else None
    except urllib.error.HTTPError as exc:
        return exc.code, None
    except (OSError, ValueError):
        return 0, None


def _azure_complete_behaviour(
    beh_id: str,
    beh: dict,
    res: dict,
    brain_dir: Path,
    sha: str,
    pol: dict,
) -> str | None:
    """Publish a passing run directly to `stpobrains` and `UniteBehaviours` when `localhost:8000` is stopped."""
    if os.environ.get("UNITE_SANDBOX"):
        return None
    onnx = brain_dir / "policy.onnx"
    if not onnx.is_file():
        return None
    try:
        actual_sha = hashlib.sha256(onnx.read_bytes()).hexdigest().lower()
    except OSError:
        return None
    if actual_sha != sha.lower():
        print(f"[azure] auto-publish refused for {beh_id}: policy.onnx SHA mismatch", flush=True)
        return None

    account = azure_blob_account()
    token = _azure_table_token()
    if not account or not token:
        print(f"[azure] auto-publish skipped for {beh_id}: Azure account or login token unavailable", flush=True)
        return None

    status_code, meta = _azure_table_request("GET", account, "UniteBehaviours", beh_id, "meta", token)
    if status_code != 200 or not isinstance(meta, dict) or meta.get("Retired"):
        print(f"[azure] auto-publish skipped for {beh_id}: meta row GET returned HTTP {status_code}", flush=True)
        return None
    if str(meta.get("Status") or "").lower() == "complete":
        return f"{beh_id}_v{int(meta.get('LatestVersion') or 1)}"

    next_ver = int(meta.get("LatestVersion") or 0) + 1
    brain_name = f"{beh_id}_v{next_ver}"
    run_id = str(res.get("run_id") or "")
    title = str(meta.get("Title") or beh.get("title") or beh_id)
    py_cmd = _resolve_tool_python()
    tools_dir = REPO / "unite" / "tools"
    child_env = {**os.environ, "PYTHONUTF8": "1"}

    pub_args = [
        *py_cmd,
        "brains.py",
        "publish",
        str(onnx),
        "--app",
        "UNITE",
        "--name",
        brain_name,
        "--note",
        f"{title} v{next_ver} (behaviour {beh_id}, run {run_id})",
    ]
    ckpt = brain_dir / "latest.pt"
    if ckpt.is_file():
        pub_args += ["--checkpoint", str(ckpt)]
    try:
        pub = subprocess.run(
            pub_args,
            cwd=str(tools_dir),
            env=child_env,
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            timeout=300,
            creationflags=NO_WINDOW,
        )
    except (OSError, subprocess.SubprocessError) as exc:
        print(f"[azure] brains.py publish failed for {beh_id}: {exc}", flush=True)
        return None
    if pub.returncode != 0:
        tail = ((pub.stderr or pub.stdout or "").strip().splitlines() or [f"rc={pub.returncode}"])[-1][:200]
        print(f"[azure] brains.py publish failed for {beh_id}: {tail}", flush=True)
        return None

    report_path: str | None = None
    card_path = brain_dir / "policy.training.json"
    if card_path.is_file():
        try:
            rep = subprocess.run(
                [*py_cmd, "run_report.py", str(card_path)],
                cwd=str(tools_dir),
                env=child_env,
                stdin=subprocess.DEVNULL,
                capture_output=True,
                text=True,
                timeout=120,
                creationflags=NO_WINDOW,
            )
            if rep.returncode == 0:
                for line in (rep.stdout or "").splitlines():
                    cleaned = line.strip()
                    if cleaned.lower().endswith(".html"):
                        report_path = Path(cleaned).name
                        break
        except (OSError, subprocess.SubprocessError):
            pass

    try:
        subprocess.run(
            [*py_cmd, "-X", "utf8", "build_global_data.py", "--only", "brains"],
            cwd=str(REPO / "scripts" / "global"),
            env=child_env,
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            timeout=120,
            creationflags=NO_WINDOW,
        )
    except (OSError, subprocess.SubprocessError):
        pass

    corners: dict[str, bool] = {}
    eval_path = brain_dir / "eval.json"
    if eval_path.is_file():
        try:
            ev = json.loads(eval_path.read_text(encoding="utf-8"))
            if isinstance(ev, dict):
                corners = {str(k): bool(v.get("pass")) for k, v in ev.items() if isinstance(v, dict)}
        except (OSError, ValueError):
            pass

    now_iso = iso(now_utc())
    target = "cloud" if run_id.startswith("factory_") else "laptop"
    produced_at = str(res.get("finished_at") or now_iso)
    candidate_dto = {
        "policySha256": sha,
        "runId": run_id,
        "target": target,
        "producedAt": produced_at,
        "tier": str(pol.get("tier") or "release"),
        "portable": bool(pol.get("portable", True)),
        "scope": str(pol.get("scope") or "portable"),
        "ready": bool(pol.get("ready", True)),
        "robotReady": bool(pol.get("robot_ready", False)),
        "envSteps": int(pol.get("env_steps") or 0),
        "corners": corners,
        "bonusCorners": {},
        "checks": [],
        "meetsContract": True,
        "contractMajor": 4,
        "currentContractMajor": 4,
        "uniteVersion": "v4.0",
    }
    version_dto: dict = {
        "version": next_ver,
        "policySha256": sha,
        "brainName": brain_name,
        "runId": run_id,
        "target": target,
        "requirements": str(meta.get("Requirements") or ""),
        "approvedAt": now_iso,
        "result": candidate_dto,
    }
    if meta.get("BasedOnVersion") is not None:
        version_dto["improvedFrom"] = int(meta["BasedOnVersion"])
    if report_path:
        version_dto["reportPath"] = report_path

    v_row_key = f"v-{next_ver:05d}"
    v_code, _ = _azure_table_request(
        "PUT",
        account,
        "UniteBehaviours",
        beh_id,
        v_row_key,
        token,
        body={"PolicySha256": sha, "Json": json.dumps(version_dto, separators=(",", ":"))},
    )
    if not (200 <= v_code < 300):
        print(f"[azure] auto-publish failed writing {beh_id}/{v_row_key}: HTTP {v_code}", flush=True)
        return None

    updated_meta = {
        k: v
        for k, v in meta.items()
        if not k.startswith("odata.") and k not in ("PartitionKey", "RowKey", "Timestamp", "BasedOnVersion")
    }
    updated_meta["Status"] = "complete"
    updated_meta["LatestVersion"] = next_ver
    updated_meta["UpdatedAt"] = now_iso
    updated_meta["UpdatedAt@odata.type"] = "Edm.DateTime"
    m_code, _ = _azure_table_request(
        "PUT",
        account,
        "UniteBehaviours",
        beh_id,
        "meta",
        token,
        body=updated_meta,
        if_match="*",
    )
    if not (200 <= m_code < 300):
        print(f"[azure] auto-publish failed updating {beh_id}/meta: HTTP {m_code}", flush=True)
        return None

    return brain_name


def _auto_export_completed_model(
    creature: str, state: State, charter: dict, behaviours: dict
) -> bool:
    """When a model reaches target complete behaviors, adopt/fetch/deploy its portable brains into matching sibling apps' agents/registry.json."""
    _, target = _focus_cfg(charter)
    published = published_skills_by_creature()
    done = complete_behaviour_count(state, behaviours, creature, published=published)
    if done < target:
        return False
    brains_path = REPO / "unite" / "brains.json"
    try:
        all_brains = json.loads(brains_path.read_text(encoding="utf-8")).get("brains") or []
    except (OSError, ValueError):
        return False
    names = sorted(
        b["name"]
        for b in all_brains
        if isinstance(b, dict) and b.get("creature") == creature and b.get("portable") and b.get("name")
    )
    if not names:
        return False
    meta_parts: list[str] = []
    imp = CREATURES / creature / "import" / "import.json"
    if imp.is_file():
        try:
            imp_j = json.loads(imp.read_text(encoding="utf-8"))
            meta_parts.extend([str(imp_j.get("notes") or ""), str(imp_j.get("prompt") or "")])
        except (OSError, ValueError):
            pass
    for b in (behaviours or {}).values():
        if isinstance(b, dict) and b.get("creature") == creature:
            meta_parts.extend([str(b.get("requirements") or ""), str(b.get("description") or "")])
    blob = " ".join(meta_parts).lower()
    py_exe = REPO / "scripts" / "global" / ".local" / "envs" / "robottrain" / "Scripts" / "python.exe"
    py = str(py_exe if py_exe.is_file() else Path(sys.executable))
    exported_map = state.data.setdefault("auto_exported_models", {})
    exported_any = False
    candidate_roots: list[Path] = [REPO.parent, REPO.parent / "_CODEMATT"]
    env_ws = (os.environ.get("UNITE_WORKSPACE_ROOT") or "").strip()
    if env_ws:
        candidate_roots.insert(0, Path(env_ws))
    for app_name in charter.get("apps") or []:
        if app_name.lower() not in blob:
            continue
        app_repo = next(
            (root / app_name for root in candidate_roots if (root / app_name / "unite.app.json").is_file()),
            None,
        )
        if app_repo is None:
            continue
        key = f"{app_name}:{creature}"
        if exported_map.get(key) == names:
            continue
        out_dir = app_repo / "Source" / app_name / "Unite"
        brains_dir = app_repo / "unite" / "brains"
        reg_path = app_repo / "agents" / "registry.json"
        try:
            subprocess.run(
                [py, str(REPO / "unite" / "tools" / "adopt_creature.py"), creature, "--repo", str(app_repo), "--out-dir", str(out_dir)],
                cwd=str(REPO),
                check=True,
                capture_output=True,
                text=True,
            )
            for bname in names:
                subprocess.run(
                    [py, str(REPO / "unite" / "tools" / "brains.py"), "fetch", bname, "--out", str(brains_dir)],
                    cwd=str(REPO),
                    check=True,
                    capture_output=True,
                    text=True,
                )
            subprocess.run(
                [py, str(REPO / "unite" / "tools" / "brains.py"), "deploy-model", creature, "--repo", str(app_repo)],
                cwd=str(REPO),
                check=True,
                capture_output=True,
                text=True,
            )
            if reg_path.is_file():
                reg = json.loads(reg_path.read_text(encoding="utf-8"))
                policies = reg.setdefault("policies", [])
                known = {p.get("name") for p in policies if isinstance(p, dict)}
                added = 0
                for bname in names:
                    if bname in known:
                        continue
                    sc_file = brains_dir / bname / "policy.json"
                    if not sc_file.is_file():
                        continue
                    sc = json.loads(sc_file.read_text(encoding="utf-8"))
                    policies.append({
                        "name": bname,
                        "path": f"unite/brains/{bname}/policy.onnx",
                        "app": "UNITE",
                        "creature": sc["creature"],
                        "skill": sc["skill"],
                        "tier": sc.get("tier", "release"),
                        "scope": sc.get("scope", "portable"),
                        "portable": bool(sc.get("portable", True)),
                        "robot_ready": bool(sc.get("robot_ready", False)),
                        "contract_version": int(sc.get("contract_version", 4)),
                        "n_obs": int(sc["n_obs"]),
                        "n_action": int(sc["n_action"]),
                        "interface_sha256_16": sc["interface_sha256_16"],
                        "morphology_sha256_16": sc["morphology_sha256"][:16],
                        "physics_sha256_16": sc["physics_sha256"][:16],
                        "policy_sha256": sc["policy_sha256"],
                        "status": "release",
                        "active": True,
                        "source": f"shared brain store (R44), fetched via PoPunkouterSoftware/unite/tools/brains.py fetch {bname}",
                    })
                    added += 1
                reg_path.write_text(json.dumps(reg, indent=2) + "\n", encoding="utf-8")
            exported_map[key] = names
            exported_any = True
            state.event("published", f"{creature} ({done}/{target}): auto-exported {len(names)} brain(s) to {app_name}/agents/registry.json", ok=True)
        except (OSError, ValueError, KeyError, subprocess.CalledProcessError) as exc:
            state.event("error", f"auto-export {creature} -> {app_name} failed: {str(exc)[:180]}", ok=False)
    return exported_any


def auto_publish_promoted(state: State, behaviours: dict, *, site_up: bool = True) -> bool:
    """Auto-publish promoted (5/5 virtual or 10/10 R1) runs via the local site or directly to Azure while unpaused."""
    by_id = {str(v.get("id") or ""): v for v in behaviours.values() if isinstance(v, dict)}
    controls = owner_controls()
    allow_azure = not controls.get("paused")
    published_any = False
    for rec in (state.data.get("runs") or {}).values():
        res = rec.get("result") or {}
        if res.get("verdict") != "promote" or res.get("auto_published"):
            continue
        beh_id = str(res.get("behaviour") or "")
        if not beh_id:
            continue
        beh = by_id.get(beh_id) or behaviours.get(beh_id) or {}
        if str(beh.get("status") or "").lower() == "complete":
            res["auto_published"] = True
            continue
        rel_dir = res.get("brain_dir")
        sha = str(res.get("policy_sha256") or beh.get("policySha256") or "")
        pol: dict = {}
        if rel_dir:
            pol_path = REPO / rel_dir / "policy.json"
            if pol_path.is_file():
                try:
                    pol = json.loads(pol_path.read_text(encoding="utf-8"))
                except (OSError, ValueError):
                    pol = {}
                if not pol.get("ready"):
                    continue
                sha = str(pol.get("policy_sha256") or sha)
        already_published = bool(beh.get("publishedBrain") or beh.get("latestVersion"))
        if already_published and (not sha or sha == str(beh.get("policySha256") or "")):
            res["auto_published"] = True
            if isinstance(beh, dict) and beh:
                beh["status"] = "complete"
            continue
        if not sha:
            continue
        brain_name: str | None = None
        if site_up:
            ans = site_runs.post(f"/api/global/behaviours/{beh_id}/complete", {"policySha256": sha}, timeout=300.0)
            if isinstance(ans, dict) and ans.get("ok"):
                brain_name = str(ans.get("brainName") or beh_id)
        if brain_name is None and allow_azure and rel_dir:
            brain_name = _azure_complete_behaviour(beh_id, beh, res, REPO / rel_dir, sha, pol)
        if brain_name:
            res["auto_published"] = True
            if isinstance(beh, dict) and beh:
                beh["status"] = "complete"
            else:
                behaviours[beh_id] = {"id": beh_id, "status": "complete"}
            by_id[beh_id] = beh if (isinstance(beh, dict) and beh) else behaviours[beh_id]
            published_any = True
            state.event(
                "published",
                f"{res.get('skill') or beh_id}: auto-published {brain_name}",
                beh_id,
                res.get("run_id"),
                True,
            )
    return published_any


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
        dev = rec.get("device") or ("colab_gpu" if "colab" in job_id else "gpu" if "gpu" in job_id else "cpu")
        cost = run_cost(secs, dev, b)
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


def site_characters(path: Path | None = None) -> dict:
    """The models the owner added on UNITE Home for the factory (the site writes them once they are built):
    {model id: {"file", "request": request id or null, "train": bool, "at"}}."""
    try:
        data = json.loads((path or CHARACTERS).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}
    found = data.get("characters") if isinstance(data, dict) and isinstance(data.get("characters"), dict) else {}
    return {c: v for c, v in found.items() if MODEL_ID.match(c) and isinstance(v, dict)}


def adopt_characters(state: State, charter: dict, added: dict, creatures: Path | None = None) -> None:
    """Take over the models added on Home: the factory trains each one (unless told not to) and closes its request."""
    chars = state.data.setdefault("characters", {})
    apps = {r["id"]: r.get("app") for r in charter.get("requests", [])}
    for cid, v in added.items():
        old = chars.get(cid) or {}
        if old.get("at") == v.get("at") or not ((creatures or CREATURES) / cid).is_dir():
            continue
        train = v.get("train") is True
        chars[cid] = {"file": v.get("file") or cid, "request": v.get("request"), "app": apps.get(v.get("request")),
                      "at": v.get("at"), "status": "imported", "train": train}  # fmt: skip
        if train and _focus_cfg(charter)[0]:
            state.data["focus_model"] = cid
        then = "its stand training is queued" if train else "not trained automatically, as you chose"
        state.event("info", f"character '{cid}' was added on Home; {then}", None, None, True)


def requests(state: State, charter: dict, creatures: Path | None = None) -> list:
    """The owner's requests: one for a mesh is met by a model made for it on UNITE Home, a question by an answer."""
    out = []
    chars = state.data.setdefault("characters", {})
    answers = owner_controls()["answers"]
    answers_seen = state.data.setdefault("answers_seen", {})
    creatures_dir = creatures or CREATURES
    for r in charter.get("requests", []):
        status = r.get("status", "open")
        imported = [c for c, v in chars.items() if v.get("request") == r["id"] and v.get("status") == "imported"]
        cid = r.get("character")
        if cid and cid not in imported and (creatures_dir / cid / "contract.json").is_file():
            imported.append(cid)
        if imported and not r.get("keep_open"):  # keep_open: the shared library takes any number of characters
            status = "done"
        answer = (answers.get(r["id"]) or {}).get("text") if isinstance(answers.get(r["id"]), dict) else None
        if answer:
            if answers_seen.get(r["id"]) != answer:
                answers_seen[r["id"]] = answer
                state.event("info", f"owner answered '{r['title']}': {answer[:160]}")
            if status == "open":  # answered on the website
                r = {**r, "answer": answer}
                status = "done"
        out.append({**r, "status": status, "spec": r.get("spec", charter.get("mesh_spec", "")), "characters": imported,
                    "created_at": r.get("created_at", "2026-12-15T00:00:00Z")})  # fmt: skip
    return out


def proposals(charter: dict, behaviours: dict, creatures: Path = REPO / "unite" / "creatures") -> list:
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
CONTROLS = STATE_DIR / "controls.json"  # pause, answers and devices, written by the same page
CHARACTERS = STATE_DIR / "characters.json"  # models added on UNITE Home for the factory to train
MODEL_ID = re.compile(r"^[a-z][a-z0-9_]{1,63}$")
WORK_ID = re.compile(r"^[a-z]+:[a-z0-9_-]{1,64}$")
CATALOG = REPO / "unite" / "skills" / "catalog.json"
POSTURES = REPO / "unite" / "postures.json"
CREATURES = REPO / "unite" / "creatures"
GENERATED = REPO / "unite" / "skills" / "generated"
SEEDS = REPO / "unite" / "factory_seeds"  # gitignored: the warm start each factory run ships with
GUARD_SEEDS = REPO / "unite" / "guard_seeds"


def owner_controls(path: Path = CONTROLS) -> dict:
    """The owner's switches from the website (/global/factory):
    {"paused": bool, "auto_create": bool, "answers": {...}, "devices": [...] | None}."""
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {"paused": False, "auto_create": True, "answers": {}, "devices": None}
    answers = data.get("answers") if isinstance(data.get("answers"), dict) else {}
    raw_devices = data.get("devices")
    devices = (
        [d for d in raw_devices if isinstance(d, str) and d in DEVICE_SPEED_ORDER]
        if isinstance(raw_devices, list)
        else None
    )
    return {
        "paused": data.get("paused") is True,
        "auto_create": data.get("auto_create") is not False,
        "answers": answers,
        "devices": devices,
    }


def owner_order(path: Path = PRIORITIES) -> list[str]:
    try:
        order = json.loads(path.read_text(encoding="utf-8")).get("order", [])
    except (OSError, ValueError):
        return []
    return [i for i in order if isinstance(i, str) and WORK_ID.match(i)]


def _is_improving(b: dict) -> bool:
    """True when a published behavior (latestVersion >= 1) was explicitly reopened via Improve / Adopt & Improve."""
    return b.get("status") == "in-progress" and bool(b.get("latestVersion"))


def prune_completed_priorities(behaviours: dict, path: Path = PRIORITIES) -> bool:
    """Drop completed/passing (cornersPassed == cornersTotal) behaviors from priorities.json."""
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return False
    order = data.get("order")
    if not isinstance(order, list) or not order:
        return False
    drop: set[str] = set()
    for b in (behaviours or {}).values():
        if not isinstance(b, dict):
            continue
        best = b.get("best") or {}
        passing = bool(best.get("cornersTotal")) and best.get("cornersPassed") == best.get("cornersTotal")
        if b.get("status") == "complete" or (passing and not _is_improving(b)):
            if b.get("id"):
                drop.add(f"behaviour:{b['id']}")
            if b.get("creature") and b.get("skill"):
                drop.add(f"character:{b['creature']}-{b['skill']}")
                drop.add(f"behaviour:{b['creature']}_{b['skill']}")
    if not drop:
        return False
    kept = [i for i in order if isinstance(i, str) and i.lower() not in {d.lower() for d in drop}]
    if len(kept) == len(order):
        return False
    if not kept:
        path.unlink(missing_ok=True)
        return True
    data["order"] = kept
    if isinstance(data.get("labels"), dict):
        data["labels"] = {k: v for k, v in data["labels"].items() if k in kept}
    data["updated_at"] = iso(now_utc())
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(data, indent=2), encoding="utf-8")
    os.replace(tmp, path)
    return True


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


def posture_skills() -> set[str]:
    """Skills the R1 does on the stand (gantry) or on its back (supine), never free-standing. An unreadable file
    raises: treating such a skill as free-standing would train the wrong thing for hours."""
    return set(json.loads(POSTURES.read_text(encoding="utf-8"))["skills"])


def needs_colab(item: dict, charter: dict) -> bool:
    """R1 posture skills train on the GPU only: their reference warm-up needs the trainer's warp backend."""
    return item["creature"] == charter["creature"] and item["skill"] in posture_skills()


def generated_skills(behaviours: dict | None) -> set[str]:
    """The site's AI-generated skills that passed its checks (AST and, on the PC, a MuJoCo smoke test)."""
    return {b["skill"] for b in (behaviours or {}).values() if b.get("isGeneratedSkill") and b.get("skillVerified")}


def fetch_skill_files(behaviour_id: str | None) -> str | None:
    """Write a behaviour's AI-generated plug-in and its trainer spec under unite/skills/generated/ (packed into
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


def _attempt_reset_cutoff(
    state: State,
    creature: str | None,
    skill: str | None,
    reset_after: str | dt.datetime | None = None,
) -> dt.datetime | None:
    """Latest UTC reset timestamp for (creature, skill) from Azure Table Storage attempt_resets or Improve updatedAt."""
    cutoffs: list[dt.datetime] = []
    if creature and skill:
        at_map = state.data.get("attempt_resets_at") or {}
        for k in (f"{creature}__{skill}", behaviour_key(creature, skill)):
            ts = parse_iso(at_map.get(k)) if isinstance(at_map.get(k), str) else None
            if ts is not None:
                cutoffs.append(_as_utc(ts))
    if isinstance(reset_after, dt.datetime):
        cutoffs.append(_as_utc(reset_after))
    elif isinstance(reset_after, str):
        ts = parse_iso(reset_after)
        if ts is not None:
            cutoffs.append(_as_utc(ts))
    return max(cutoffs) if cutoffs else None


def _run_timestamp(run_id: str, rec: dict) -> dt.datetime | None:
    res = rec.get("result") or {}
    for cand in (res.get("finished_at"), rec.get("started_at")):
        if isinstance(cand, str):
            ts = parse_iso(cand)
            if ts is not None:
                return _as_utc(ts)
    ts = run_started(run_id)
    return _as_utc(ts) if ts is not None else None


def attempts_of(
    state: State,
    creature: str,
    skill: str,
    *,
    reset_after: str | dt.datetime | None = None,
) -> int:
    cutoff = _attempt_reset_cutoff(state, creature, skill, reset_after)
    n = 0
    for run_id in state.data["launched"]:
        rec = state.data["runs"].get(run_id, {})
        if (rec.get("result") or {}).get("infra_fail"):
            continue
        t = trainer_args((rec.get("env") or {}).get("COMMAND", "")) or rec.get("plan", {})
        if t.get("creature") == creature and t.get("skill") == skill:
            if cutoff is not None:
                rts = _run_timestamp(run_id, rec)
                if rts is not None and rts <= cutoff:
                    continue
            n += 1
    if cutoff is not None:
        return n
    resets = state.data.get("attempt_resets") or {}
    offset = max(int(resets.get(behaviour_key(creature, skill), 0)), int(resets.get(f"{creature}__{skill}", 0)))
    return max(0, n - offset)


def priority_aliases(item: dict, every_skills: frozenset = frozenset()) -> list[str]:
    """All IDs for a work item across site-online (behaviour:...) and site-offline (proposal:/audience:) states."""
    aliases = [item["id"]]
    creature, skill = item.get("creature"), item.get("skill")
    if creature and skill:
        bid = re.sub(r"[^a-z0-9_]", "_", f"{creature}_{skill}")[:60]
        aliases.append(f"behaviour:{bid}")
        aliases.append(f"proposal:{skill}")
        aliases.append(f"character:{creature}-{skill}")
        if item.get("kind") in ("scan", "proposal", "behaviour"):
            aliases.append(f"scan:{skill}")
        aliases.append(f"every:{creature}-{skill}"[:70])
    if creature and skill not in every_skills:  # ranking a crowd creature ranks its own skill, not its get_up
        aliases.append(f"audience:{creature}")
    return aliases


APP_SCAN = REPO / "unite" / "apps" / "app_scan.json"  # live/cached scan of each Unreal app's GitHub repo
AUDIENCE_WORDS = ("worm", "spider", "cabinet", "lamp", "chair")
_APP_SCAN_DOCS = (
    "README.md",
    "docs/PRD.md",
    "docs/spec.md",
    "docs/SPEC.md",
    "docs/01_requirements_contract.md",
    "docs/ROADMAP.md",
    "docs/BRAIN_IO.md",
    "docs/AMENDMENT-01-hill-brain.md",
)
_APP_SCAN_SKILL_RULES: tuple[tuple[str, str, int, str], ...] = (
    ("stand", "Stand up and stay upright", 10, r"\b(stand(?:ing)?\s+upright|tier\s*1\s+balance|pd\s+holds\s+it)\b"),
    ("walk", "Walk & race forward", 10, r"\b(walk(?:s|ing)?|jog(?:s|ging)?|sprint(?:ing)?|rac(?:e|ers?|ing)|locomotion)\b"),
    ("walk_slow", "Walk slowly and stop when told", 6, r"\b(slow\s+walk|walk_slow|careful\s+slow|steeplechase|alpine\s*ramp)\b"),
    ("hold_centre", "Stay balanced when pushed", 9, r"\b(hold_centre|push(?:es|ed)?|shove(?:s|d)?|jostl(?:e|ing)|disturbances?|absorb\s+shoves)\b"),
    ("footwork", "Step around in place", 8, r"\b(footwork|shuffle|pivot|sidestep|slalom|360\s*turntable)\b"),
    ("get_up", "Get up from the ground", 9, r"\b(get[_ ]?up|fall[- ]recovery|stand\s+themselves\s+back\s+up|after\s+a\s+fall)\b"),
    ("crawl", "Crawl slowly forward", 8, r"\b(all\s+fours|e08_30mallfours|crawl)\b"),
    ("crawl_patrol", "Crawl back and forth along a line", 5, r"\b(crawl_patrol|sideline\s+patrol)\b"),
    ("dribble", "Dribble a basketball", 10, r"\b(stationary\s+dribble|dribble)\b"),
    ("moving_dribble", "Moving dribble", 9, r"\b(moving\s+dribble)\b"),
    ("jump_shot", "Pull-up jump shot", 10, r"\b(jump\s+shot)\b"),
    ("loose_ball_scramble", "Scramble for a loose ball", 8, r"\b(loose[- ]ball\s+scramble|scramble\s+for\s+a\s+loose\s+ball)\b"),
    ("throw_slap", "Deliver a palm slap strike", 10, r"\b(palm\s+slap|strike\s+command|throw_slap)\b"),
    ("brace_defence", "Brace to receive a slap", 10, r"\b(brace\s+timing|brace\s+to\s+receive|brace_defence)\b"),
    ("arm_reach", "Reach an arm forward", 9, r"\b(arm_reach|palm\s+position|hand\s+placement)\b"),
    ("waist_twist", "Twist or lean the upper body", 7, r"\b(waist_twist|wind[- ]up|trunk\s+rotation)\b"),
    ("push_opponent", "Shove another robot off balance", 8, r"\b(push_opponent|push\s+the\s+other\s+humanoids\s+off)\b"),
    ("supine_hold", "Hold a back-down pose", 4, r"\b(supine_hold|e09_invertedsprint)\b"),
    ("supine_leg_cycle", "Pedal legs while on the back", 3, r"\b(supine_leg_cycle|inverted\s+event)\b"),
    ("banked_turn", "High-speed banked turn", 8, r"\b(banked\s+turn|tight\s+corner|banked\s+corner)\b"),
    ("trotting_pace", "Fast race trot", 8, r"\b(trotting_pace|fast\s+trot|race\s+trot|run(?:s|ning)?\s+fast)\b"),
    ("hurdle_jump", "Obstacle / hurdle jump", 7, r"\b(hurdle|obstacle\s+jump|clear\s+low\s+track\s+obstacles)\b"),
    ("slope_climb", "Ramp & steep slope climb", 7, r"\b(slope(?:s)?|ramp(?:s)?|incline|rising\s+mountain)\b"),
    ("sprint_start", "Explosive grid launch", 7, r"\b(grid\s+launch|staggered\s+grid|starting\s+grid|sprint_start)\b"),
)


def _gh_api_json(endpoint: str) -> dict | list | None:
    """Call `gh api <endpoint>` and parse JSON, returning None when gh is unavailable or fails."""
    gh = shutil.which("gh")
    if not gh:
        return None
    try:
        p = subprocess.run(
            [gh, "api", endpoint],
            capture_output=True,
            text=True,
            timeout=20,
            creationflags=NO_WINDOW,
        )
        if p.returncode != 0 or not p.stdout.strip():
            return None
        return json.loads(p.stdout)
    except (OSError, subprocess.SubprocessError, ValueError):
        return None


def _gh_file_text(owner: str, repo: str, path: str) -> str | None:
    """Fetch a UTF-8 file from GitHub via `gh api contents/...`, returning None on 404 or error."""
    obj = _gh_api_json(f"repos/{owner}/{repo}/contents/{path}")
    if not isinstance(obj, dict) or not isinstance(obj.get("content"), str):
        return None
    try:
        return base64.b64decode(obj["content"]).decode("utf-8", errors="replace")
    except (ValueError, OSError):
        return None


def _extract_repo_moves(doc_texts: dict[str, str], known: set[str]) -> list[dict]:
    """Scan fetched repo doc texts for skill signals using `_APP_SCAN_SKILL_RULES`."""
    found: list[dict] = []
    for skill, title, importance, pattern in _APP_SCAN_SKILL_RULES:
        rx = re.compile(pattern, re.IGNORECASE)
        for doc_path, text in doc_texts.items():
            for line in text.splitlines():
                stripped = line.strip()
                if stripped and rx.search(stripped):
                    found.append(
                        {
                            "skill": skill,
                            "title": title,
                            "evidence": f"{doc_path}: {stripped[:200]}",
                            "importance": importance,
                            "known": skill in known,
                        }
                    )
                    break
            else:
                continue
            break
    return found


def app_scan_ranking(path: Path = APP_SCAN) -> dict:
    """The last Unreal app scan as factory scores (0..10) plus per-creature repo needs.

    A skill scores 7 x (share of apps that need it) + 0.3 x (its mean importance in those apps): a skill every app
    needs at importance 10 scores 10. An audience creature scores 5 x (share of apps that suggest it), so crowd
    creatures rank below the movements the games depend on. `by_creature` maps each locked creature id (from
    contracts.lock.json) to score-sorted skills needed by apps that use that creature."""
    empty = {"skills": {}, "creatures": {}, "by_creature": {}, "apps": 0, "scanned_at": None}
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return empty
    apps = [a for a in data.get("apps", []) if isinstance(a, dict) and not a.get("error")]
    n = len(apps)
    if n == 0:
        return empty
    app_creatures: dict[str, set[str]] = {}
    for a in apps:
        repo = str(a.get("repo") or "").strip()
        locked = {str(c).strip() for c in (a.get("locked_creatures") or []) if str(c).strip()}
        if repo and locked:
            app_creatures[repo] = locked
    skills = {}
    by_creature_map: dict[str, dict[str, dict]] = {}
    for need in data.get("needs", []):
        users, skill = need.get("apps") or [], need.get("skill") or ""
        if not users or not re.fullmatch(r"[a-z0-9_]{1,40}", skill):
            continue
        mean = float(need.get("score") or 0) / len(users)
        entry = {
            "score": round(7 * len(users) / n + 0.3 * mean, 2),
            "apps": len(users),
            "known": bool(need.get("known")),
            "title": need.get("title") or skill,
            "why": f"app scan: needed by {len(users)}/{n} apps ({', '.join(users)})",
        }
        skills[skill] = entry
        creatures_for_need = {str(c).strip() for c in (need.get("creatures") or []) if str(c).strip()}
        for repo in users:
            creatures_for_need |= app_creatures.get(repo, set())
        for cid in creatures_for_need:
            by_creature_map.setdefault(cid, {})[skill] = {"skill": skill, **entry}
    # Also ensure per-app moves for repos with locked_creatures surface even if `needs` is sparse/hand-edited.
    for a in apps:
        repo = str(a.get("repo") or "").strip()
        locked = app_creatures.get(repo, set())
        if not locked:
            continue
        for mv in a.get("moves") or []:
            if not isinstance(mv, dict):
                continue
            skill = str(mv.get("skill") or "").strip()
            if not re.fullmatch(r"[a-z0-9_]{1,40}", skill):
                continue
            imp = float(mv.get("importance") or 5)
            for cid in locked:
                bucket = by_creature_map.setdefault(cid, {})
                if skill not in bucket:
                    bucket[skill] = {
                        "skill": skill,
                        "score": round(imp, 2),
                        "apps": 1,
                        "known": bool(mv.get("known")),
                        "title": str(mv.get("title") or skill),
                        "why": f"app scan: {repo} ({str(mv.get('evidence') or '')[:120]})",
                    }
    by_creature = {
        cid: sorted(smap.values(), key=lambda x: (-x["score"], x["skill"]))
        for cid, smap in by_creature_map.items()
    }
    creatures = {}
    for word in AUDIENCE_WORDS:
        hits = [
            a["repo"]
            for a in apps
            if any(word in f"{c.get('title', '')} {c.get('why', '')}".lower() for c in a.get("creatures") or [])
        ]
        if hits:
            creatures[word] = {
                "score": round(5 * len(hits) / n, 2),
                "why": f"app scan: a creature idea in {len(hits)}/{n} apps ({', '.join(hits)})",
            }
    return {
        "skills": skills,
        "creatures": creatures,
        "by_creature": by_creature,
        "apps": n,
        "scanned_at": data.get("scannedAt"),
    }


def refresh_app_scan(state: State, charter: dict, path: Path = APP_SCAN, *, force: bool = False) -> bool:
    """Scan registered Unreal GitHub repos directly via `gh api` (cached by tree SHA) into `app_scan.json`."""
    cfg = charter.get("app_scan") or {}
    if not force and cfg.get("enabled") is False:
        return False
    existing: dict = {}
    try:
        existing = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        existing = {}
    if not force:
        last = parse_iso(existing.get("scannedAt"))
        if last and now_utc() - last < dt.timedelta(hours=float(cfg.get("every_hours", 24))):
            return False
    owner = str(existing.get("owner") or cfg.get("owner") or "punkouter27").strip()
    repos = [str(r).strip() for r in (charter.get("apps") or []) if str(r).strip()]
    if not repos:
        return False
    known = trainer_skills()
    prior_by_repo = {
        str(a.get("repo")): a for a in (existing.get("apps") or []) if isinstance(a, dict) and a.get("repo")
    }
    now_str = iso(now_utc())
    scanned_apps: list[dict] = []
    reused = 0
    refreshed = 0
    for repo in repos:
        prev = prior_by_repo.get(repo) or {}
        tree = _gh_api_json(f"repos/{owner}/{repo}/git/trees/HEAD")
        if not isinstance(tree, dict) or not tree.get("sha"):
            if prev:
                scanned_apps.append(prev)
                reused += 1
            continue
        tree_sha = str(tree["sha"])
        if prev and prev.get("tree") == tree_sha and isinstance(prev.get("locked_creatures"), list):
            scanned_apps.append(prev)
            reused += 1
            continue
        refreshed += 1
        entry = dict(prev) if prev else {"repo": repo}
        entry["repo"] = repo
        entry["tree"] = tree_sha
        entry["scannedAt"] = now_str
        locked_creatures: list[str] = []
        raw_lock = _gh_file_text(owner, repo, "contracts.lock.json")
        if raw_lock:
            try:
                lock_obj = json.loads(raw_lock)
                locked_creatures = sorted(
                    {
                        str(c.get("id")).strip()
                        for c in (lock_obj.get("creatures") or [])
                        if isinstance(c, dict) and str(c.get("id") or "").strip()
                    }
                )
            except ValueError:
                pass
        entry["locked_creatures"] = locked_creatures
        deployed_skills: dict[str, list[str]] = {}
        raw_reg = _gh_file_text(owner, repo, "agents/registry.json")
        if raw_reg:
            try:
                reg_obj = json.loads(raw_reg)
                tmp_dep: dict[str, set[str]] = {}
                for pol in reg_obj.get("policies") or []:
                    if isinstance(pol, dict) and pol.get("creature") and pol.get("skill"):
                        tmp_dep.setdefault(str(pol["creature"]), set()).add(str(pol["skill"]))
                deployed_skills = {k: sorted(v) for k, v in sorted(tmp_dep.items())}
            except ValueError:
                pass
        entry["deployed_skills"] = deployed_skills
        doc_texts: dict[str, str] = {}
        sources: list[str] = []
        for doc_path in _APP_SCAN_DOCS:
            txt = _gh_file_text(owner, repo, doc_path)
            if txt:
                doc_texts[doc_path] = txt
                sources.append(doc_path)
        moves_by_skill: dict[str, dict] = {}
        for mv in prev.get("moves") or []:
            if isinstance(mv, dict) and mv.get("skill"):
                mv_copy = dict(mv)
                mv_copy["known"] = str(mv_copy["skill"]) in known
                moves_by_skill[str(mv_copy["skill"])] = mv_copy
        for mv in _extract_repo_moves(doc_texts, known):
            sid = mv["skill"]
            if sid not in moves_by_skill:
                moves_by_skill[sid] = mv
            else:
                moves_by_skill[sid]["known"] = sid in known
        entry["moves"] = sorted(moves_by_skill.values(), key=lambda x: (-float(x.get("importance") or 0), x["skill"]))
        if sources:
            entry["sources"] = sources
        scanned_apps.append(entry)
    if not scanned_apps:
        state.event("info", "the app scan could not reach GitHub (gh CLI unavailable or offline); keeping last scan")
        return False
    needs_map: dict[str, dict] = {}
    for app in scanned_apps:
        repo = str(app.get("repo") or "")
        locked = set(app.get("locked_creatures") or [])
        for mv in app.get("moves") or []:
            if not isinstance(mv, dict):
                continue
            sid = str(mv.get("skill") or "").strip()
            if not re.fullmatch(r"[a-z0-9_]{1,40}", sid):
                continue
            agg = needs_map.setdefault(
                sid,
                {
                    "skill": sid,
                    "title": str(mv.get("title") or sid),
                    "known": sid in known,
                    "apps": [],
                    "creatures": set(),
                    "score": 0.0,
                    "why": f"{repo}: {str(mv.get('evidence') or '')[:200]}",
                },
            )
            if repo not in agg["apps"]:
                agg["apps"].append(repo)
                agg["score"] += float(mv.get("importance") or 5)
            agg["creatures"] |= locked
    needs = [
        {
            "skill": v["skill"],
            "title": v["title"],
            "known": v["known"],
            "apps": v["apps"],
            "creatures": sorted(v["creatures"]),
            "score": int(round(v["score"])),
            "why": v["why"],
        }
        for v in sorted(needs_map.values(), key=lambda x: (-x["score"], -len(x["apps"]), x["skill"]))
    ]
    message = f"Scanned {len(scanned_apps)} apps on {owner}; {refreshed} refreshed, {reused} unchanged."
    payload = {
        "owner": owner,
        "scannedAt": now_str,
        "canScan": bool(shutil.which("gh")),
        "message": message,
        "apps": scanned_apps,
        "needs": needs,
    }
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(payload, indent=2), encoding="utf-8")
    os.replace(tmp, path)
    state.event("info", f"app scan: {message}")
    return True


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


def _focus_cfg(charter: dict) -> tuple[bool, int]:
    """Return (enabled, target_behaviors_per_model) for the 1:5 model focus loop."""
    cfg = charter.get("model_focus") or {}
    enabled = bool(cfg.get("enabled"))
    try:
        target = max(1, int(cfg.get("target_behaviors_per_model", 5)))
    except (TypeError, ValueError):
        target = 5
    return enabled, target


_STOCK_CREATURES = frozenset({"unitree_r1_a5", "go2"})


def _is_factory_model(creature: str) -> bool:
    """True for custom factory-created/racing models (excludes stock base robots and audience props)."""
    c = (creature or "").strip()
    return bool(c) and c not in _STOCK_CREATURES and not c.startswith("audience_")


def _factory_cap_cfg(charter: dict) -> tuple[int, int, bool]:
    """Return (max_completed_models, target_behaviors_per_model, auto_stop_when_full)."""
    cfg = charter.get("model_focus") or {}
    _, target = _focus_cfg(charter)
    try:
        max_models = max(1, int(cfg.get("max_completed_models", 10)))
    except (TypeError, ValueError):
        max_models = 10
    auto_stop = cfg.get("auto_stop_when_full", True) is not False
    return max_models, target, auto_stop


def _known_home_models(
    behaviours: dict,
    *,
    published: dict[str, set[str]] | None = None,
    creatures_dir: Path = CREATURES,
) -> set[str]:
    """All model ids represented on UNITE Home (contracts, published brains, and behaviors)."""
    pub = published if published is not None else published_skills_by_creature()
    candidates: set[str] = {c for c in pub if c}
    for b in (behaviours or {}).values():
        if isinstance(b, dict):
            c = str(b.get("creature") or "").strip()
            if c:
                candidates.add(c)
    if creatures_dir.is_dir():
        for entry in creatures_dir.iterdir():
            if entry.is_dir() and (entry / "contract.json").is_file():
                candidates.add(entry.name)
    return candidates


def _completed_factory_models(
    state: State,
    charter: dict,
    behaviours: dict,
    *,
    published: dict[str, set[str]] | None = None,
    creatures_dir: Path = CREATURES,
    brains_path: Path = REPO / "unite" / "brains.json",
) -> tuple[list[str], int, int]:
    """Return (completed_model_ids, max_models, target_behaviors_per_model) across all UNITE Home models."""
    max_models, target, _ = _factory_cap_cfg(charter)
    pub = published if published is not None else published_skills_by_creature(brains_path)
    candidates = _known_home_models(behaviours, published=pub, creatures_dir=creatures_dir)
    completed = sorted(
        c for c in candidates if complete_behaviour_count(state, behaviours, c, published=pub) >= target
    )
    return completed, max_models, target


def _auto_stop_factory_if_full(
    state: State,
    charter: dict,
    behaviours: dict,
    *,
    now: dt.datetime,
) -> tuple[bool, str | None]:
    """Automatically stop the factory (paused=True, auto_create=False) once max_models reach target behaviors each."""
    max_models, target, auto_stop = _factory_cap_cfg(charter)
    if not auto_stop:
        return False, None
    pub = published_skills_by_creature()
    completed, _, _ = _completed_factory_models(state, charter, behaviours, published=pub)
    if len(completed) < max_models:
        return False, None
    for cid in completed:
        _auto_export_completed_model(cid, state, charter, behaviours)
    controls = owner_controls()
    if not controls.get("paused") or controls.get("auto_create"):
        try:
            existing = json.loads(CONTROLS.read_text(encoding="utf-8")) if CONTROLS.is_file() else {}
        except (OSError, ValueError):
            existing = {}
        stamp = iso(now)
        existing["paused"] = True
        existing["paused_at"] = stamp
        existing["auto_create"] = False
        existing["auto_create_at"] = stamp
        CONTROLS.parent.mkdir(parents=True, exist_ok=True)
        CONTROLS.write_text(json.dumps(existing, indent=2) + "\n", encoding="utf-8")
        try:
            sync_controls_with_azure()
        except Exception:  # noqa: BLE001
            pass
        state.event(
            "info",
            f"factory goal complete: {len(completed)}/{max_models} models reached {target}/{target} behaviors — automatically stopped factory",
        )
    reason = f"factory full ({len(completed)}/{max_models} models at {target}/{target} behaviors) — auto-stopped"
    return True, reason


def _queue_caps(charter: dict) -> tuple[int, int]:
    """Return (max_queued_models, max_queued_behaviors) enforced across the factory queue."""
    cfg = charter.get("model_focus") or {}
    try:
        max_models = max(1, int(cfg.get("max_queued_models", 1)))
    except (TypeError, ValueError):
        max_models = 1
    try:
        max_behaviors = max(1, int(cfg.get("max_queued_behaviors", 5)))
    except (TypeError, ValueError):
        max_behaviors = 5
    return max_models, max_behaviors


def _active_queued_summary(state: State, charter: dict, behaviours: dict) -> tuple[set[str], int]:
    """Return (active_models, active_behavior_count) for incomplete, non-exhausted queued behaviors."""
    max_attempts = int(charter.get("max_attempts", 3))
    active_models: set[str] = set()
    active_count = 0
    for b in (behaviours or {}).values():
        if not isinstance(b, dict):
            continue
        creature = str(b.get("creature") or "").strip()
        skill = str(b.get("skill") or "").strip()
        if not creature or not skill:
            continue
        if b.get("queued") is False:
            continue
        best = b.get("best") or {}
        passing = bool(best.get("cornersTotal")) and best.get("cornersPassed") == best.get("cornersTotal")
        if b.get("status") == "complete" or passing:
            continue
        if attempts_of(state, creature, skill) >= max_attempts:
            continue
        active_models.add(creature)
        active_count += 1
    return active_models, active_count


def cap_work_queue(items: list[dict], charter: dict) -> list[dict]:
    """Trim auto-queued items to (max_queued_models, max_queued_behaviors), keeping active and owner-ranked rows."""
    max_models, max_behaviors = _queue_caps(charter)
    keep_indices: set[int] = set()
    models_kept: set[str] = set()
    for idx, it in enumerate(items):
        if (
            it.get("status") == "training"
            or it.get("owner_rank") is not None
            or _is_matrix_behaviour_id(it.get("behaviour"))
        ):
            keep_indices.add(idx)
            creature = str(it.get("creature") or "").strip()
            if creature:
                models_kept.add(creature)
    for idx, it in enumerate(items):
        if idx in keep_indices:
            continue
        if len(keep_indices) >= max_behaviors:
            break
        creature = str(it.get("creature") or "").strip()
        if creature and creature not in models_kept and len(models_kept) >= max_models:
            continue
        keep_indices.add(idx)
        if creature:
            models_kept.add(creature)
    return [it for idx, it in enumerate(items) if idx in keep_indices]


def published_skills_by_creature(brains_path: Path = REPO / "unite" / "brains.json") -> dict[str, set[str]]:
    """Map each creature id to the set of published skill ids in unite/brains.json."""
    try:
        data = json.loads(brains_path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}
    out: dict[str, set[str]] = {}
    for entry in data.get("brains") or []:
        if not isinstance(entry, dict):
            continue
        creature = str(entry.get("creature") or "").strip()
        skill = str(entry.get("skill") or "").strip()
        if creature and skill:
            out.setdefault(creature, set()).add(skill)
    return out


def creature_kind(creature: str, creatures_dir: Path = CREATURES) -> str:
    """Return the contract kind (humanoid/quadruped/arachnid/worm/free) for a creature, defaulting to 'free'."""
    try:
        data = json.loads((creatures_dir / creature / "contract.json").read_text(encoding="utf-8"))
        kind = str(data.get("kind") or "").strip().lower()
        return kind or "free"
    except (OSError, ValueError):
        return "free"


def skill_body_types(state: State | None = None, *, catalog_path: Path = CATALOG) -> dict[str, set[str]]:
    """Map skill id to allowed lowercase body types from catalog.json, live site skills, and cached state."""
    out: dict[str, set[str]] = {}
    try:
        catalog = json.loads(catalog_path.read_text(encoding="utf-8"))
        for sk in catalog.get("skills") or []:
            if not isinstance(sk, dict):
                continue
            sid = str(sk.get("id") or "").strip()
            raw_bt = sk.get("body_types") if sk.get("body_types") is not None else sk.get("bodyTypes")
            if sid and isinstance(raw_bt, list):
                out[sid] = {str(k).strip().lower() for k in raw_bt if str(k).strip()}
    except (OSError, ValueError):
        pass
    for src in (_LAST_SITE_SKILL_BODY_TYPES, (state.data.get("skill_body_types_cache") or {}) if state else {}):
        if not isinstance(src, dict):
            continue
        for sid, raw_bt in src.items():
            key = str(sid or "").strip()
            if key and isinstance(raw_bt, list):
                out[key] = {str(k).strip().lower() for k in raw_bt if str(k).strip()}
    return out


def skill_fits_creature(
    skill: str,
    creature: str,
    body_types_map: dict[str, set[str]],
    *,
    creatures_dir: Path = CREATURES,
) -> bool:
    """Return True if the skill allows the creature's body kind (or declares no body_types restriction)."""
    allowed = body_types_map.get(skill)
    if not allowed:
        return True
    return creature_kind(creature, creatures_dir) in allowed


def complete_behaviour_count(
    state: State,
    behaviours: dict,
    creature: str,
    *,
    published: dict[str, set[str]] | None = None,
) -> int:
    """Count distinct complete/promoted/published skills for a creature."""
    skills: set[str] = set((published or {}).get(creature) or ())
    for b in behaviours.values():
        if not isinstance(b, dict) or b.get("creature") != creature:
            continue
        skill = str(b.get("skill") or "").strip()
        if not skill:
            continue
        best = b.get("best") or {}
        passing = bool(best.get("cornersTotal")) and best.get("cornersPassed") == best.get("cornersTotal")
        if b.get("status") == "complete" or passing:
            skills.add(skill)
    for rec in (state.data.get("runs") or {}).values():
        res = rec.get("result") or {}
        plan = rec.get("plan") or trainer_args((rec.get("env") or {}).get("COMMAND", "")) or {}
        skill = str(res.get("skill") or "").strip()
        if plan.get("creature") == creature and res.get("verdict") == "promote" and skill:
            skills.add(skill)
    return len(skills)


def select_focus_model(
    state: State,
    charter: dict,
    behaviours: dict,
    *,
    creatures_dir: Path = CREATURES,
    brains_path: Path = REPO / "unite" / "brains.json",
) -> tuple[str | None, int, int]:
    """Select the single model to focus on until it reaches target complete behaviors."""
    enabled, target = _focus_cfg(charter)
    if not enabled:
        return None, 0, target
    creatures = (
        sorted(p.name for p in creatures_dir.iterdir() if p.is_dir() and (p / "contract.json").is_file())
        if creatures_dir.is_dir()
        else []
    )
    published = published_skills_by_creature(brains_path)
    max_attempts = int(charter.get("max_attempts", 3))

    def exhausted(cid: str) -> bool:
        gave_up: set[str] = set()
        for b in behaviours.values():
            if isinstance(b, dict) and b.get("creature") == cid and b.get("skill"):
                if attempts_of(state, cid, b["skill"]) >= max_attempts:
                    gave_up.add(str(b["skill"]))
        return len(gave_up) >= target + 6

    prev = state.data.get("focus_model")
    max_models, _ = _queue_caps(charter)
    active_models, _ = _active_queued_summary(state, charter, behaviours)
    if max_models == 1 and active_models:
        active_creatures = sorted(active_models & set(creatures))
        if active_creatures:
            if prev in active_creatures:
                return prev, complete_behaviour_count(state, behaviours, prev, published=published), target
            ranked_active = [
                (complete_behaviour_count(state, behaviours, cid, published=published) >= target, cid)
                for cid in active_creatures
            ]
            ranked_active.sort()
            chosen = ranked_active[0][1]
            done = complete_behaviour_count(state, behaviours, chosen, published=published)
            state.data["focus_model"] = chosen
            return chosen, done, target

    if prev and prev in creatures:
        done = complete_behaviour_count(state, behaviours, prev, published=published)
        if done < target and not exhausted(prev):
            return prev, done, target
        if done >= target:
            state.event("info", f"model '{prev}' reached {done}/{target} complete behaviors; advancing focus")
        state.data["focus_model"] = None

    candidates = []
    for cid in creatures:
        done = complete_behaviour_count(state, behaviours, cid, published=published)
        if done >= target or exhausted(cid):
            continue
        beh_count = sum(1 for b in behaviours.values() if isinstance(b, dict) and b.get("creature") == cid)
        candidates.append((0 if beh_count > 0 else 1, -done, -beh_count, cid, done))
    if candidates:
        candidates.sort()
        _, _, _, chosen, done = candidates[0]
        state.data["focus_model"] = chosen
        return chosen, done, target
    state.data["focus_model"] = None
    return None, target, target


def next_model_spec(charter: dict, *, creatures_dir: Path = CREATURES) -> dict:
    """Pick the next unbuilt audience member, catalog model, or synthesized custom model."""
    for member in (charter.get("audience") or {}).get("members", []):
        if member.get("id") and not (creatures_dir / member["id"]).is_dir():
            return dict(member)
    for spec in (charter.get("model_focus") or {}).get("model_catalog", []):
        if spec.get("id") and not (creatures_dir / spec["id"]).is_dir():
            return {**spec, "preset": "custom"}
    kinds = ("quadruped", "arachnid", "worm", "free")
    n = 11
    while (creatures_dir / f"factory_model_{n}").is_dir():
        n += 1
    kind = kinds[(n - 11) % len(kinds)]
    category = "object" if kind == "free" else "creature"
    return {
        "id": f"factory_model_{n}",
        "preset": "custom",
        "kind": kind,
        "category": category,
        "title": f"Factory model {n}",
        "prompt": f"A playful articulated {kind} {category} #{n} with clear motorized joints ready for MuJoCo physics",
    }


def ensure_focus_model(
    state: State,
    charter: dict,
    behaviours: dict,
    *,
    creatures_dir: Path = CREATURES,
    brains_path: Path = REPO / "unite" / "brains.json",
) -> tuple[str | None, int, int]:
    """Ensure a focus model exists; auto-create a new one only after all existing models reach the target."""
    focus, done, target = select_focus_model(
        state, charter, behaviours, creatures_dir=creatures_dir, brains_path=brains_path
    )
    if focus is not None or not _focus_cfg(charter)[0]:
        return focus, done, target
    max_completed, _, _ = _factory_cap_cfg(charter)
    pub = published_skills_by_creature(brains_path)
    completed_models, _, _ = _completed_factory_models(
        state, charter, behaviours, published=pub, creatures_dir=creatures_dir, brains_path=brains_path
    )
    if len(completed_models) >= max_completed:
        return None, done, target
    existing_models = _known_home_models(behaviours, published=pub, creatures_dir=creatures_dir)
    max_models, _ = _queue_caps(charter)
    active_models, _ = _active_queued_summary(state, charter, behaviours)
    if len(active_models) >= max_models or len(existing_models) >= max_completed:
        return None, done, target
    spec = next_model_spec(charter, creatures_dir=creatures_dir)
    if build_audience(spec, state):
        state.data["focus_model"] = spec["id"]
        state.event("info", f"auto-created new focus model '{spec['id']}' (0/{target} complete behaviors)")
        return spec["id"], 0, target
    return None, 0, target


def ensure_focus_behaviours(
    focus_model: str,
    state: State,
    charter: dict,
    behaviours: dict,
    *,
    creatures_dir: Path = CREATURES,
    brains_path: Path = REPO / "unite" / "brains.json",
    app_scan_path: Path = APP_SCAN,
) -> bool:
    """Create missing queued behaviors for focus_model until complete + active pending >= target."""
    enabled, target = _focus_cfg(charter)
    if not enabled or not focus_model:
        return False
    published = published_skills_by_creature(brains_path)
    done = complete_behaviour_count(state, behaviours, focus_model, published=published)
    if done >= target:
        return False
    max_attempts = int(charter.get("max_attempts", 3))
    existing_skills: set[str] = set(published.get(focus_model) or ())
    active_pending = 0
    for b in behaviours.values():
        if not isinstance(b, dict) or b.get("creature") != focus_model:
            continue
        skill = str(b.get("skill") or "").strip()
        if not skill:
            continue
        existing_skills.add(skill)
        best = b.get("best") or {}
        passing = bool(best.get("cornersTotal")) and best.get("cornersPassed") == best.get("cornersTotal")
        if b.get("status") == "complete" or passing:
            continue
        if b.get("queued") is not False and attempts_of(state, focus_model, skill) < max_attempts:
            active_pending += 1
    max_models, max_behaviors = _queue_caps(charter)
    active_models, total_queued = _active_queued_summary(state, charter, behaviours)
    if focus_model not in active_models and len(active_models) >= max_models:
        return False
    needed = min(max(0, target - done - active_pending), max(0, max_behaviors - total_queued))
    if needed <= 0:
        return False
    kind = creature_kind(focus_model, creatures_dir)
    body_types_map = skill_body_types(state)
    scan_needs = app_scan_ranking(app_scan_path).get("by_creature", {}).get(focus_model) or []
    combined: list[dict] = [
        {"skill": n["skill"], "title": n.get("title") or n["skill"], "reason": n.get("why") or ""}
        for n in scan_needs
        if n.get("skill")
    ]
    seen_tpl: set[str] = {str(t["skill"]) for t in combined}
    for t in ((charter.get("model_focus") or {}).get("behavior_templates") or {}).get(kind) or []:
        sid = str(t.get("skill") or "")
        if sid and sid not in seen_tpl:
            combined.append(t)
            seen_tpl.add(sid)
    candidates = [
        t
        for t in combined
        if t.get("skill")
        and str(t["skill"]) not in existing_skills
        and skill_fits_creature(str(t["skill"]), focus_model, body_types_map, creatures_dir=creatures_dir)
    ]
    n = 1
    while len(candidates) < needed:
        sid = f"{focus_model}_skill_{n}"
        n += 1
        if sid in existing_skills:
            continue
        candidates.append(
            {
                "skill": sid,
                "title": f"Skill {n - 1}",
                "reason": f"Distinct balanced {kind} movement #{n - 1} for {focus_model}",
            }
        )
    added = False
    for tpl in candidates[:needed]:
        item = {
            "creature": focus_model,
            "skill": str(tpl["skill"]),
            "title": str(tpl.get("title") or tpl["skill"]),
            "importance": 8,
            "reason": str(tpl.get("reason") or ""),
        }
        try:
            if add_behaviour(item, state):
                added = True
        except _SiteDown as e:
            state.event("info", f"site went unreachable while adding focus behaviours ({e}); will retry next cycle")
            break
    return added


def _promoted_since_reset(state: State, creature: str, skill: str, behaviour_id: str | None = None) -> bool:
    """True when a factory run for (creature, skill) promoted after the latest integer attempt_reset offset."""
    resets = state.data.get("attempt_resets") or {}
    try:
        offset = max(int(resets.get(behaviour_key(creature, skill), 0)), int(resets.get(f"{creature}__{skill}", 0)))
    except (TypeError, ValueError):
        offset = 0

    def _matches(rec: dict, r: dict) -> bool:
        plan = rec.get("plan") or trainer_args((rec.get("env") or {}).get("COMMAND", "")) or {}
        rec_creature = r.get("creature") or rec.get("creature") or plan.get("creature")
        rec_skill = r.get("skill") or rec.get("skill") or plan.get("skill")
        return bool(creature and skill and rec_creature == creature and rec_skill == skill) or bool(
            behaviour_id and r.get("behaviour") == behaviour_id
        )

    seen_launched = 0
    for rid in state.data.get("launched") or []:
        rec = (state.data.get("runs") or {}).get(rid, {})
        r = rec.get("result") or {}
        if r.get("infra_fail"):
            continue
        if not _matches(rec, r):
            continue
        seen_launched += 1
        if seen_launched > offset and r.get("verdict") == "promote":
            return True
    if offset == 0:
        for rec in (state.data.get("runs") or {}).values():
            r = rec.get("result")
            if isinstance(r, dict) and r.get("verdict") == "promote" and _matches(rec, r):
                return True
    return False


def work_items(
    state: State,
    charter: dict,
    behaviours: dict,
    training: list,
    *,
    creatures_dir: Path = CREATURES,
) -> list:
    """Everything the factory could train, in the order it will: the owner's order first, then the score."""
    max_attempts = int(charter.get("max_attempts", 3))
    known_skills = trainer_skills() | generated_skills(behaviours)
    body_types_map = skill_body_types(state)
    busy = {behaviour_key(t.get("creature"), t.get("skill")) for t in training}
    busy_behaviours = {str(t.get("behaviour") or "") for t in training if t.get("behaviour")}
    items = []

    def add(
        item_id,
        kind,
        title,
        creature,
        skill,
        score,
        behaviour=None,
        reason="",
        blocked=None,
        waiting_for=None,
        min_training_hours=None,
        harden_extra_time=False,
        use_supermimic=False,
        use_lora_peft=False,
        use_amp_style=False,
        reset_after=None,
    ):
        key = behaviour_key(creature, skill)
        is_busy = (behaviour in busy_behaviours) if _is_matrix_behaviour_id(behaviour) else (key in busy)
        attempts = attempts_of(state, creature, skill, reset_after=reset_after) if skill else 0
        status = ("training" if is_busy else "blocked" if blocked else
                  "gave_up" if attempts >= max_attempts else "queued")  # fmt: skip
        items.append({"id": item_id, "title": title, "kind": kind, "behaviour": behaviour, "skill": skill,
                      "creature": creature, "score": round(float(score), 2), "owner_rank": None,
                      "importance": int(round(float(score))), "attempts": attempts, "max_attempts": max_attempts,
                      "status": status, "reason": blocked or reason, "waiting_for": waiting_for,
                      "min_training_hours": min_training_hours, "harden_extra_time": harden_extra_time,
                      "use_supermimic": use_supermimic, "use_lora_peft": use_lora_peft,
                      "use_amp_style": use_amp_style,
                      "base_behaviours": _base_behaviours_for(creature, skill)})  # fmt: skip

    for b in behaviours.values():
        if b.get("queued") is False and behaviour_key(b.get("creature"), b.get("skill")) not in busy:
            continue
        best = b.get("best") or {}
        passing = bool(best.get("cornersTotal")) and best.get("cornersPassed") == best.get("cornersTotal")
        improving = _is_improving(b)
        if b.get("status") == "complete" or (
            not improving
            and (
                passing
                or _promoted_since_reset(state, b.get("creature") or "", b.get("skill") or "", b.get("id"))
            )
        ):
            continue
        reason = (
            f"improving v{b.get('latestVersion')} -> v{int(b.get('latestVersion')) + 1}"
            if improving
            else (
                "no brain yet"
                if not best
                else f"best brain passes {best.get('cornersPassed')}/{best.get('cornersTotal')} conditions"
            )
        )
        blocked = (
            None if b["skill"] in known_skills else f"skill '{b['skill']}' needs new code (generate it on the site)"
        )
        add(f"behaviour:{b['id']}", "behaviour", b.get("title") or b["id"], b.get("creature"), b["skill"],
            b.get("importance", 5), b["id"], reason, blocked,
            min_training_hours=b.get("minTrainingHours"),
            harden_extra_time=bool(b.get("hardenExtraTime")),
            use_supermimic=bool(b.get("useSuperMimic")),
            use_lora_peft=bool(b.get("useLoRaPeft")),
            use_amp_style=bool(b.get("useAmpStyle")),
            reset_after=b.get("updatedAt") if improving else None)  # fmt: skip
    r1 = charter["creature"]
    auto_create = owner_controls()["auto_create"]
    focus_model = state.data.get("focus_model") if (auto_create and _focus_cfg(charter)[0]) else None
    if auto_create:
        for pr in charter.get("proposals", []):
            if focus_model and r1 != focus_model:
                continue
            if behaviour_key(r1, pr["skill"]) in behaviours:
                continue
            blocked = None if pr["skill"] in known_skills else f"skill '{pr['skill']}' needs new code first"
            add(f"proposal:{pr['skill']}", "proposal", pr["title"], r1, pr["skill"], pr.get("score", 5), None,
                pr.get("why", ""), blocked)  # fmt: skip
        for m in (charter.get("audience") or {}).get("members", []):
            if focus_model and m["id"] != focus_model:
                continue
            skill = m.get("skill")
            if skill and behaviour_key(m["id"], skill) in behaviours:
                continue
            blocked = (
                None
                if skill and skill in known_skills
                else "a still prop: nothing to train"
                if not skill and m.get("preset") == "chair"
                else f"skill '{skill}' needs new code first"
                if skill
                else "needs a skill first"
            )
            add(f"audience:{m['id']}", "audience", m["title"], m["id"], skill, m.get("score", 3), None,
                m.get("why", ""), blocked)  # fmt: skip

    for cid, ch in state.data.get("characters", {}).items():
        if ch.get("status") != "imported" or ch.get("train") is False:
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
                waiting_for=None if done_before or skill not in known_skills else f"character:{cid}-{before}",
            )

    # Owner 2026-12-15: the app scan ranks the work (how many games need each skill), and every creature learns the
    # charter's every_creature skills (get_up: back on its feet after a fall). The owner's order below still wins.
    have = {behaviour_key(it["creature"], it["skill"]): it for it in items if it.get("skill")}
    scan = app_scan_ranking() if (charter.get("app_scan") or {}).get("rank", True) else {"skills": {}, "creatures": {}}
    min_apps = int((charter.get("app_scan") or {}).get("min_apps", 2))
    audience_ids = {m["id"] for m in (charter.get("audience") or {}).get("members", [])}
    characters = {cid for cid, ch in state.data.get("characters", {}).items() if ch.get("status") == "imported"}
    for it in items:  # the R1 and the human characters (the R1 body, other skins) need what the games need
        s = scan["skills"].get(it.get("skill") or "")
        if s and (it["creature"] == r1 or it["creature"] in characters):
            it["score"], it["importance"] = s["score"], int(round(s["score"]))
            it["reason"] = it["reason"] if it["status"] == "blocked" else f"{s['why']}; {it['reason']}".rstrip("; ")
    for skill, s in scan["skills"].items():
        if not auto_create or (focus_model and r1 != focus_model) or behaviour_key(r1, skill) in have:
            continue
        if s["apps"] >= min_apps and not skill_has_promoted(state, behaviours, r1, skill):
            blocked = None if skill in known_skills else f"skill '{skill}' needs new code first"
            add(f"scan:{skill}", "scan", s["title"], r1, skill, s["score"], None, s["why"], blocked)
    for it in items:
        if it["creature"] in audience_ids:
            word = next((w for w in AUDIENCE_WORDS if w in it["creature"]), None)
            if word in scan["creatures"]:
                it["score"] = scan["creatures"][word]["score"]
                it["importance"] = int(round(it["score"]))
    # Every creature with a body to train: the R1, the imported characters, the audience members that move.
    bodies = {r1} | characters | {m["id"] for m in (charter.get("audience") or {}).get("members", []) if m.get("skill")}
    if auto_create:
        for ev in (charter.get("every_creature") or {}).get("skills", []):
            skill = ev["skill"]
            blocked = None if skill in known_skills else ev.get("blocked") or f"skill '{skill}' needs new code first"
            for creature in sorted(bodies):
                if focus_model and creature != focus_model:
                    continue
                if not skill_fits_creature(skill, creature, body_types_map, creatures_dir=creatures_dir):
                    continue
                it = have.get(behaviour_key(creature, skill))
                if it is not None:
                    best = max(it["score"], float(ev["score"]))
                    it["score"], it["importance"] = best, int(round(best))
                elif not skill_has_promoted(state, behaviours, creature, skill):
                    name = "the R1" if creature == r1 else creature.replace("_", " ")
                    add(f"every:{creature}-{skill}"[:70], "every", f"{name.capitalize()}: {ev.get('title', skill)}",
                        creature, skill, ev["score"], None, ev.get("why", ""), blocked)  # fmt: skip

    every_skills = frozenset(ev["skill"] for ev in (charter.get("every_creature") or {}).get("skills", []))
    order = owner_order()
    rank = {item_id: i + 1 for i, item_id in enumerate(order)}
    for it in items:
        aliases = priority_aliases(it, every_skills)
        matched = [rank[a] for a in aliases if a in rank]
        it["owner_rank"] = min(matched) if matched else None
    if focus_model:
        sorted_items = sorted(
            items,
            key=lambda it: (
                it.get("creature") != focus_model,
                it["owner_rank"] is None,
                it["owner_rank"] or 0,
                bool(it.get("waiting_for")),
                -it["score"],
            ),
        )
        return cap_work_queue(sorted_items, charter)
    return sorted(
        items,
        key=lambda it: (it["owner_rank"] is None, it["owner_rank"] or 0, bool(it.get("waiting_for")), -it["score"]),
    )


# --------------------------------------------------------------------------- how to train it

R1_BALANCE = {"fall": 80, "track_lin_vel_xy": 0.5, "upright": 2, "action_l2": 0.5, "action_rate": 0.5,
              "torque_l2": 3, "joint_limit": 10}  # fmt: skip
R1_MOVE = {"fall": 60, "track_lin_vel_xy": 2.5, "upright": 2, "action_l2": 0.5, "action_rate": 0.5, "torque_l2": 3,
           "joint_limit": 10}  # fmt: skip
R1_SEED = {"stand": "r1_stand_guarded_1", "hold_centre": "r1_stand_guarded_1", "walk": "r1_walk_guarded_1",
           "walk_slow": "r1_walk_guarded_1", "footwork": "r1_walk_guarded_1"}  # fmt: skip
POSTURE_ITERS = 1500  # what unite_pipelines.json gives a posture skill in total


def past_results(state: State, creature: str, skill: str) -> list[dict]:
    """Every recorded result for (creature, skill), oldest first, so retries accumulate fixes instead of forgetting."""
    found = []
    for run_id, rec in state.data["runs"].items():
        r, plan = rec.get("result"), rec.get("plan") or trainer_args((rec.get("env") or {}).get("COMMAND", "")) or {}
        if r and plan.get("creature") == creature and r.get("skill") == skill:
            found.append((r.get("finished_at") or run_id, r))
    found.sort(key=lambda pair: pair[0])
    return [r for _, r in found]


def last_result(state: State, creature: str, skill: str) -> dict | None:
    history = past_results(state, creature, skill)
    return history[-1] if history else None


def posture_recipe(creature: str, skill: str) -> dict:
    """The recipe of unite_pipelines.json's posture jobs: the skill's own rewards and limits (postures.json), no pushes
    or balance rewards. A new brain starts on the skill's reference motion; a retry continues from the best checkpoint,
    where the trainer skips that warm-up."""
    seed = SEEDS / f"{creature}__{skill}" / "latest.pt"
    flags = ["--creature", creature, "--skill", skill, "--app", "UNITE", "--curriculum", "full", "--init-std", "0.2"]
    if seed.is_file():
        flags += ["--resume-from", "../" + seed.relative_to(REPO / "unite").as_posix()]
        notes = [f"warm start from {seed.parent.name}"]
    else:
        seed = None
        flags += ["--reference-warmup", "150"]
        notes = ["starts from the reference motion"]
    return {"flags": flags, "hours": 2.0, "notes": notes, "creature": creature, "skill": skill, "seed": seed,
            "warp_iters": POSTURE_ITERS}  # fmt: skip


def _creature_kind(creature: str) -> str:
    """Read the creature's body kind from `unite/creatures/<creature>/contract.json` (e.g. 'arachnid')."""
    try:
        data = json.loads((CREATURES / creature / "contract.json").read_text(encoding="utf-8"))
        return str(data.get("kind") or "").lower()
    except (OSError, ValueError):
        return ""


_SCRATCH_ONLY_SKILLS = {"get_up", "getup"}
_ROOT_BASE_SKILLS = {"stand", "crawl"}

_LOCO_BASE_FALLBACK = {
    "trot",
    "trotting_pace",
    "run",
    "scuttle",
    "sprint_start",
    "banked_turn",
    "hurdle_jump",
    "slope_climb",
    "footwork",
    "walk_slow",
}

_STAND_BASE_FALLBACK = {
    "walk",
    "hold_centre",
    "slap_strike",
    "bow_play",
    "sit_down",
    "hop_in_place",
    "paw_wave",
    "crouch_low",
    "turn_spin",
    "dribble",
    "shoot",
    "sprint",
}


def _base_skill_of(skill: str | None, explicit_parent: str | None = None) -> str | None:
    """Return a skill's direct parent skill (respecting explicit_parent='none' for scratch-only)."""
    if isinstance(explicit_parent, str) and explicit_parent.strip():
        ep = explicit_parent.strip().lower()
        if ep == "none":
            return None
        if not skill or ep != str(skill).strip().lower():
            return ep
    if not skill:
        return None
    sk = str(skill).strip().lower()
    if sk in _SCRATCH_ONLY_SKILLS or sk in _ROOT_BASE_SKILLS:
        return None
    spec_path = GENERATED / f"{skill}.json"
    if spec_path.is_file():
        try:
            base = json.loads(spec_path.read_text(encoding="utf-8")).get("base")
            if isinstance(base, str) and base.strip():
                b = base.strip().lower()
                if b != "none" and b != sk:
                    return b
        except (OSError, ValueError):
            pass
    if sk in _LOCO_BASE_FALLBACK:
        return "walk"
    if sk == "crawl_patrol":
        return "crawl"
    if sk in _STAND_BASE_FALLBACK:
        return "stand"
    return None


def _inheritance_chain(skill: str | None, explicit_parent: str | None = None) -> list[str]:
    """Return ordered ancestor skill ids from root base to direct parent (e.g. ['stand', 'walk'] for 'run')."""
    if not skill:
        return []
    visited = {str(skill).strip().lower()}
    chain: list[str] = []
    cur = _base_skill_of(skill, explicit_parent=explicit_parent)
    while cur and len(chain) < 6 and cur.lower() not in visited:
        visited.add(cur.lower())
        chain.append(cur)
        cur = _base_skill_of(cur)
    chain.reverse()
    return chain


def _format_skill_label(skill: str) -> str:
    text = str(skill).strip().replace("_", " ")
    return text[0].upper() + text[1:] if text else text


def _base_behaviours_for(
    creature: str | None,
    skill: str | None,
    command: str | None = None,
    plan: dict | None = None,
    explicit_parent: str | None = None,
) -> list[str]:
    """Extract ordered root->parent human-readable inheritance chain for a skill or run."""
    self_skill = (skill or "").strip().lower()
    chain = _inheritance_chain(skill, explicit_parent=explicit_parent)
    seed_skill: str | None = None
    if command:
        m = re.search(r"--resume-from\s+\S*factory_seeds/[^/\s]+__([^/\s]+)/latest\.pt", str(command))
        if m:
            seed_skill = m.group(1).strip()
    if not seed_skill and isinstance(plan, dict) and plan.get("seed"):
        parent_name = Path(str(plan["seed"])).parent.name
        if "__" in parent_name:
            seed_skill = parent_name.split("__", 1)[1].strip()
    if seed_skill and seed_skill.lower() != self_skill and seed_skill.lower() not in {c.lower() for c in chain}:
        seed_chain = _inheritance_chain(seed_skill) + [seed_skill]
        if not chain:
            chain = seed_chain
    seen: set[str] = set()
    out: list[str] = []
    for s in chain:
        sk = s.strip()
        if not sk or sk.lower() == self_skill or sk.lower() in seen:
            continue
        seen.add(sk.lower())
        out.append(_format_skill_label(sk))
    return out


def ensure_base_seed(
    creature: str,
    base_skill: str,
    *,
    seeds_dir: Path = SEEDS,
    brains_path: Path = REPO / "unite" / "brains.json",
    cache_root: Path | None = None,
) -> Path | None:
    """Ensure factory_seeds/<creature>__<base_skill>/latest.pt exists by copying from local cache or downloading from stpobrains."""
    if not creature or not base_skill:
        return None
    dest = seeds_dir / f"{creature}__{base_skill}" / "latest.pt"
    if dest.is_file():
        return dest
    if not brains_path.is_file():
        return None
    try:
        entries = json.loads(brains_path.read_text(encoding="utf-8")).get("brains") or []
    except (OSError, ValueError):
        return None
    cur_iface16 = ""
    cpath = brains_path.parent / "creatures" / creature / "contract.json"
    if cpath.is_file():
        try:
            cur_iface16 = str((json.loads(cpath.read_text(encoding="utf-8")).get("hashes") or {}).get("interface_sha256") or "")[:16]
        except (OSError, ValueError):
            cur_iface16 = ""
    candidates = [
        b
        for b in entries
        if isinstance(b, dict)
        and b.get("creature") == creature
        and b.get("skill") == base_skill
        and (not cur_iface16 or not b.get("interface_sha256_16") or str(b.get("interface_sha256_16")) == cur_iface16)
        and (b.get("ready") is True or b.get("status") == "release")
        and b.get("checkpoint")
        and b.get("checkpoint") in (b.get("files") or [])
        and str(b.get("blob") or "").startswith("stpobrains/brains/")
    ]
    if not candidates:
        return None
    candidates.sort(key=lambda b: (str(b.get("published") or ""), str(b.get("name") or "")), reverse=True)
    chosen = candidates[0]
    ckpt_name = str(chosen["checkpoint"])
    expected_sha = str(chosen.get("checkpoint_sha256") or "").lower()
    policy_sha = str(chosen.get("policy_sha256") or "")
    prefix = str(chosen["blob"]).removeprefix("stpobrains/brains/")
    cache_dir = (cache_root or (REPO / "unite" / ".local" / "brains_cache")) / creature / policy_sha
    cached = cache_dir / ckpt_name

    def _matches_sha(path: Path) -> bool:
        if not expected_sha:
            return True
        try:
            return hashlib.sha256(path.read_bytes()).hexdigest().lower() == expected_sha
        except OSError:
            return False

    if policy_sha and cached.is_file() and _matches_sha(cached):
        dest.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(cached, dest)
        return dest

    az = _find_az()
    if not az:
        return None
    try:
        with tempfile.TemporaryDirectory(prefix="unite-seed-") as td:
            tmp_file = Path(td) / ckpt_name
            proc = subprocess.run(
                [
                    az,
                    "storage",
                    "blob",
                    "download",
                    "--account-name",
                    "stpobrains",
                    "--container-name",
                    "brains",
                    "--name",
                    prefix + ckpt_name,
                    "--file",
                    str(tmp_file),
                    "--auth-mode",
                    "login",
                    "--only-show-errors",
                    "--no-progress",
                ],
                capture_output=True,
                text=True,
                timeout=120,
                creationflags=NO_WINDOW,
            )
            if proc.returncode != 0 or not tmp_file.is_file() or not _matches_sha(tmp_file):
                return None
            if policy_sha:
                cache_dir.mkdir(parents=True, exist_ok=True)
                shutil.copy2(tmp_file, cached)
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(tmp_file, dest)
            return dest
    except (OSError, subprocess.TimeoutExpired):
        return None


def recipe(item: dict, state: State, charter: dict) -> dict:
    """The trainer flags for one work item: the R1's guarded recipes (excluding app-scene skills like dribble),
    plain defaults for other creatures, adjusted cumulatively across failed attempts (pushes failing -> more push
    training + fall penalty; weak motors -> bigger torque penalty; slopes failing -> stronger upright reward; robot
    guard stepping in -> smoother actions; from-scratch runs use staged curriculum; warm starts reset the optimizer
    so retries are not pinned at a decayed checkpoint lr)."""
    creature, skill = item["creature"], item["skill"]
    if needs_colab(item, charter):
        return posture_recipe(creature, skill)
    r1 = creature == charter["creature"]
    is_app_scene = skill in app_scene_skills()
    seed_dir, notes = SEEDS / f"{creature}__{skill}", []
    seed = seed_dir / "latest.pt"
    if r1 and not is_app_scene and not seed.is_file() and skill in R1_SEED:
        guard_seed = GUARD_SEEDS / R1_SEED[skill] / "latest.pt"
        if guard_seed.is_file():
            seed = guard_seed
    best_seed_score = (state.data.get("best_seeds") or {}).get(f"{creature}__{skill}")
    zero_pass_seed = isinstance(best_seed_score, list) and len(best_seed_score) == 2 and best_seed_score == [0, 0]
    chosen_seed = seed if (seed.is_file() and not zero_pass_seed) else None
    explicit_parent = item.get("parent_skill")
    if chosen_seed is None and not is_app_scene and str(explicit_parent or "").strip().lower() != "none":
        for ancestor in reversed(_inheritance_chain(skill, explicit_parent=explicit_parent)):
            if ancestor == skill:
                continue
            anc_seed = SEEDS / f"{creature}__{ancestor}" / "latest.pt"
            anc_score = (state.data.get("best_seeds") or {}).get(f"{creature}__{ancestor}")
            anc_zero = isinstance(anc_score, list) and len(anc_score) == 2 and anc_score == [0, 0]
            if not anc_seed.is_file() and r1 and ancestor in R1_SEED:
                guard_anc = GUARD_SEEDS / R1_SEED[ancestor] / "latest.pt"
                if guard_anc.is_file():
                    anc_seed = guard_anc
            if not anc_seed.is_file() and not anc_zero:
                fetched = ensure_base_seed(creature, ancestor)
                if fetched and fetched.is_file():
                    anc_seed = fetched
            if anc_seed.is_file() and not anc_zero:
                chosen_seed = anc_seed
                break
    curriculum = "full" if chosen_seed is not None else "staged"
    flags = ["--creature", creature, "--skill", skill, "--app", "UNITE", "--cpu", "--workers", "8",
             "--torch-threads", "2", "--steps", "64", "--curriculum", curriculum, "--ckpt-every", "100"]  # fmt: skip

    failed = [r for r in past_results(state, creature, skill) if r.get("verdict") != "promote"]
    n_failed = len(failed)
    push_fails = sum(1 for r in failed if "push" in (r.get("failing") or []))
    motor_fails = sum(1 for r in failed if "motor_weak" in (r.get("failing") or []))
    slope_fails = sum(1 for r in failed if "slope" in (r.get("failing") or []))
    rough_fails = sum(1 for r in failed if "rough" in (r.get("failing") or []))
    rehearsal_fails = sum(1 for r in failed if any(v != "pass" for v in (r.get("rehearsal") or {}).values()))

    if r1 and not is_app_scene:
        moving = skill in ("walk", "walk_slow", "footwork")
        rs = dict(R1_MOVE if moving else R1_BALANCE)
        push, back = 0.98, (0.7 if moving else 0.65)
        slope = 0.85
        iters, hours = (3000, 5.0) if n_failed else (2500, 4.0)
        if push_fails:
            push = 0.99
            rs["fall"] += 20 * min(push_fails, 2)
            notes.append("more push training")
        if motor_fails:
            rs["torque_l2"] += 1.5 * min(motor_fails, 2)
            notes.append("bigger torque penalty")
        if slope_fails:
            slope = 0.95
            rs["upright"] += 0.5 * min(slope_fails, 2)
            notes.append("stronger slope and upright training")
        if rough_fails:
            rs["joint_limit"] += 5 * min(rough_fails, 2)
            notes.append("stronger joint-limit penalty")
        if rehearsal_fails:
            rs["action_rate"] += 0.5 * min(rehearsal_fails, 2)
            notes.append("smoother actions for the robot guard")
        flags += ["--num-envs", "128", "--iters", str(iters), "--push-on-prob", str(push),
                  "--push-back-frac", str(back), "--slope-on-prob", str(slope),
                  "--reward-scale", ",".join(f"{k}={v:g}" for k, v in rs.items()),
                  "--lr", "0.00015" if moving else "0.0002", "--desired-kl", "0.012" if moving else "0.015",
                  "--entropy-coef", "0.001" if moving else "0.002"]  # fmt: skip
    elif skill in ("crawl", "crawl_patrol"):
        # Crawlers need large joint waves (small action_scale) and strong velocity reward to beat sitting still;
        # avoid biped fall=40/upright=2.5 penalties that trap PPO at a=0 when nominal hasn't moved yet.
        iters, hours = (2500, 4.0) if n_failed else (2000, 3.5)
        rs = {
            "track_lin_vel_xy": 5.0,
            "action_l2": 0.05,
            "action_rate": 0.1,
            "ang_vel_xy": 0.1,
            "upright": 0.5,
            "alive": 0.3,
        }
        nominal_ever_passed = any("nominal" not in (r.get("failing") or []) for r in failed if r.get("corners_total"))
        if nominal_ever_passed and push_fails:
            flags += ["--push-on-prob", "0.85"]
            notes.append("more push training")
        if nominal_ever_passed and slope_fails:
            flags += ["--slope-on-prob", "0.85"]
            notes.append("stronger slope training")
        flags += ["--reward-scale", ",".join(f"{k}={v:g}" for k, v in rs.items()),
                  "--init-std", "1.5", "--num-envs", "128", "--iters", str(iters)]  # fmt: skip
        notes.append("crawler locomotion scale (high velocity weight, low action penalty)")
        if chosen_seed is not None:
            flags += ["--lr", "0.0003"]
    elif _creature_kind(creature) == "arachnid" and skill in ("stand", "hold_centre"):
        # Multi-legged (24-motor) arachnids accumulate huge action_l2/action_rate sums; keep stay-alive & upright
        # strongly positive above per-motor penalties so PPO never falls into a flip-over suicide trap.
        iters, hours = (2500, 4.0) if n_failed else (2000, 3.5)
        rs = {
            "alive": 3.0,
            "upright": 3.5 if slope_fails else 3.0,
            "action_l2": 0.25,
            "action_rate": 0.25,
            "joint_limit": 0.5,
            "torque_l2": 0.5,
        }
        if slope_fails or push_fails:
            flags += ["--slope-on-prob", "0.9"]
            rs["fall"] = 10.0
            notes.append("stronger slope and upright training")
        flags += [
            "--reward-scale",
            ",".join(f"{k}={v:g}" for k, v in rs.items()),
            "--init-std",
            "0.5",
            "--lr",
            "0.00015",
            "--entropy-coef",
            "0.001",
            "--num-envs",
            "128",
            "--iters",
            str(iters),
        ]
        notes.append("arachnid balance scale (positive stay-alive margin, light per-motor penalty)")
    else:
        iters, hours = (2000, 4.0) if is_app_scene else (2000, 3.5)
        rs: dict[str, float] = {}
        if n_failed:
            iters, hours = (2500, 4.0) if n_failed == 1 else (3000, 5.0)
            notes.append(f"longer retry ({iters} iters)")
            is_loco = (
                skill in ("walk", "walk_slow", "footwork", "trot", "trotting_pace", "run", "scuttle")
                or _base_skill_of(skill) == "walk"
            )
            nominal_ever_passed = any(
                "nominal" not in (r.get("failing") or []) for r in failed if r.get("corners_total")
            )
            if is_loco and not nominal_ever_passed and any("nominal" in (r.get("failing") or []) for r in failed):
                rs["track_lin_vel_xy"] = 2.5 if n_failed == 1 else 3.0
                notes.append("stronger velocity tracking (nominal still failing)")
            else:
                if push_fails:
                    push_p = 0.9 if push_fails == 1 else 0.95
                    flags += ["--push-on-prob", str(push_p), "--push-back-frac", "0.65"]
                    rs["fall"] = 20.0 * min(push_fails, 2)
                    notes.append("more push training")
                if slope_fails:
                    slope_p = 0.9 if slope_fails == 1 else 0.95
                    flags += ["--slope-on-prob", str(slope_p)]
                    rs["upright"] = 2.0 + 0.5 * (min(slope_fails, 2) - 1)
                    if skill in ("walk", "walk_slow", "footwork", "trot", "trotting_pace", "run", "scuttle"):
                        rs["track_lin_vel_xy"] = 2.0 if slope_fails == 1 else 2.5
                        if slope_fails >= 2:
                            rs["fall"] = max(rs.get("fall", 0.0), 20.0)
                        notes.append("stronger slope, upright, and velocity tracking")
                    else:
                        notes.append("stronger slope and upright training")
                if motor_fails:
                    rs["torque_l2"] = 2.5 + 1.5 * (min(motor_fails, 2) - 1)
                    notes.append("bigger torque penalty")
                if rough_fails:
                    rs["joint_limit"] = 5.0
                    notes.append("stronger joint-limit penalty")
            if rs:
                flags += ["--reward-scale", ",".join(f"{k}={v:g}" for k, v in rs.items())]
        flags += ["--num-envs", "128", "--iters", str(iters)]
        if chosen_seed is not None:
            flags += ["--lr", "0.0003"]
    if chosen_seed is not None:
        flags += ["--resume-from", "../" + str(chosen_seed.relative_to(REPO / "unite")).replace("\\", "/"),
                  "--reset-optimizer"]  # fmt: skip
        notes.append(f"warm start from {chosen_seed.parent.name}")
    min_hours = item.get("min_training_hours")
    if item.get("harden_extra_time") and isinstance(min_hours, (int, float)) and min_hours > 0:
        is_posture = skill.startswith(("supine_", "air_", "gantry_")) or skill in (
            "leg_swing",
            "arm_wave",
            "head_look",
            "waist_twist",
            "arm_reach",
            "cheer",
            "elbow_curl",
            "wrist_turn",
            "ankle_flex",
        )
        if not is_posture and "--iters" in flags:
            base_iters = int(flags[flags.index("--iters") + 1])
            target_h = min(12.0, max(0.25, float(min_hours)))
            cpu_rate = 2000.0
            scaled_iters = min(60000, int(round(target_h * 3600.0 * cpu_rate / (128 * 64))))
            if scaled_iters > base_iters:
                flags[flags.index("--iters") + 1] = str(scaled_iters)
                flags += ["--harden", "--harden-after", str(base_iters)]
                hours = max(float(hours), target_h)
                notes.append(f"push hardening after {base_iters} iters")
    if skill == "stand" and "--harden" not in flags and "--iters" in flags:
        total_iters = int(flags[flags.index("--iters") + 1])
        if total_iters >= 1000:
            harden_after = int(round(total_iters * 0.70))
            flags += ["--harden", "--harden-after", str(harden_after)]
            notes.append(f"stand base disturbance + upper-body hardening after {harden_after} iters")
    if item.get("use_supermimic") and "--algo" not in flags:
        flags += ["--algo", "supermimic"]
        notes.append("SuperMimic WM")
    if item.get("use_lora_peft") and "--peft-rank" not in flags:
        flags += ["--peft-rank", "8"]
        notes.append("LoRA PEFT (r=8)")
    if item.get("use_amp_style") and "--amp-motions" not in flags:
        flags += ["--amp-motions", "auto"]
        notes.append("AMP style (auto)")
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
                excludes.append(f"{source}/unite/creatures/{p.name}")
    seed: Path | None = plan.get("seed")
    for label, folder in (("guard_seeds", guard_seeds), ("factory_seeds", factory_seeds)):
        if not folder.is_dir():
            continue
        if seed is None or folder.resolve() not in seed.resolve().parents:
            excludes.append(f"{source}/unite/{label}")
        else:
            keep = seed.parent.name
            for p in sorted(folder.iterdir()):
                if p.name != keep:
                    excludes.append(f"{source}/unite/{label}/{p.name}")
    return excludes


def job_for(item: dict, plan: dict, charter: dict, *, device: str = "cpu") -> dict:
    """A cloud job like cloud_jobs.json's UNITE jobs, built in memory: one brain per job (the site records it)."""
    template = next(
        j for j in Q.load_jobs()["jobs"] if j["id"] == charter.get("job_template", "unite_r1_walk_slow_cpu")
    )
    slug = re.sub(r"[^a-z0-9_]", "_", f"{plan['creature']}_{plan['skill']}")[:48]
    out = f"../cloud_runs/{{run_id}}/{slug}"
    flags = list(plan["flags"])
    if device == "gpu" and COLAB.warp_supported_skill(plan["skill"]):
        seed_arg = flags[flags.index("--resume-from") + 1] if "--resume-from" in flags[:-1] else None
        spec_arg = flags[flags.index("--skill-spec") + 1] if "--skill-spec" in flags[:-1] else None
        flags = COLAB.warp_flags_from_plan(
            flags,
            num_envs=4096,
            steps=24,
            warp_iters=int(plan.get("warp_iters") or 2000),
            remote_seed=seed_arg,
            remote_skill_spec=spec_arg,
        )
        setup = (
            "uv venv --python 3.12 .venv && uv pip install --python .venv/bin/python "
            "mujoco==4.1.0 mujoco-warp==4.1.0 warp-lang==1.19.0 numpy==2.5.5 "
            "onnx==1.23.2 onnxruntime==1.32.0 torch==2.14.1+cu130 "
            "--extra-index-url https://download.pytorch.org/whl/cu130 --index-strategy unsafe-best-match"
        )
        job_id = f"factory_{slug}_gpu"
    else:
        setup = template.get("setup")
        job_id = f"factory_{slug}"
    command = (f"mkdir -p ../cloud_runs/{{run_id}} && .venv/bin/python -u unite_train.py {' '.join(flags)} "
               f"--out {out} 2>&1 | tee {out}.log; exit ${{PIPESTATUS[0]}}")  # fmt: skip
    job = {**template, "id": job_id, "device": device,
           "label": f"UNITE factory: {item['title']}", "command": command,
           "hours": plan["hours"], "max_tarball_mb": 60}  # fmt: skip
    if setup is not None:
        job["setup"] = setup
    return job


def _local_python() -> Path:
    """Preferred Python for local UNITE tools (robottrain venv, tools/.venv, or current interpreter)."""
    rel_paths = (
        ("scripts/global/.local/envs/robottrain/Scripts/python.exe", "unite/tools/.venv/Scripts/python.exe")
        if os.name == "nt"
        else ("scripts/global/.local/envs/robottrain/bin/python", "unite/tools/.venv/bin/python")
    )
    for rel in rel_paths:
        cand = REPO / rel
        if cand.is_file():
            return cand
    return Path(sys.executable)


def _poll_model_import(job_id: str, timeout_s: float = 60.0) -> tuple[bool, str]:
    url = site_runs.site_url()
    if not url:
        return False, "local site URL unavailable"
    deadline = time.monotonic() + timeout_s
    while time.monotonic() < deadline:
        try:
            with urllib.request.urlopen(f"{url}/api/global/models/import/{job_id}", timeout=15) as r:
                job = json.loads(r.read().decode("utf-8"))
        except (OSError, ValueError) as exc:
            return False, str(exc)
        st = str(job.get("state") or "")
        if st and st != "running":
            return st == "done", str(job.get("error") or st)
        time.sleep(2.0)
    return False, f"timed out waiting for import job {job_id}"


def build_audience(member: dict, state: State) -> bool:
    """Make an audience creature from code (preset) or AI MJCF generation (custom)."""
    if (CREATURES / member["id"]).is_dir():
        return True
    if member.get("preset") == "custom":
        attempts = state.data.setdefault("model_gen_attempts", {})
        rec = attempts.get(member["id"]) or {}
        count = int(rec.get("count") or 0)
        last_at = parse_iso(rec.get("last_at"))
        if count >= 2:
            return False
        if last_at is not None and now_utc() - last_at < dt.timedelta(minutes=60):
            return False
        prompt = member.get("prompt") or member.get("why") or member["title"]
        preview = site_runs.post(
            "/api/global/models/generate",
            {
                "prompt": prompt,
                "id": member["id"],
                "category": member.get("category") or "object",
                "kind": member.get("kind") or "free",
                "actuated": True,
            },
            timeout=180.0,
        )
        if not (isinstance(preview, dict) and preview.get("ok") and preview.get("mjcf")):
            attempts[member["id"]] = {"count": count + 1, "last_at": iso(now_utc())}
            detail = str(preview.get("error") or "empty preview") if isinstance(preview, dict) else "site unavailable"
            state.event("error", f"could not AI-generate {member['id']}: {detail[:180]}")
            return False
        job = site_runs.post(
            "/api/global/models/custom",
            {
                "id": member["id"],
                "kind": preview.get("kind") or "free",
                "category": preview.get("category") or "object",
                "description": preview.get("description") or member.get("why") or member["title"],
                "mjcf": preview["mjcf"],
                "aiModel": preview.get("model"),
            },
            timeout=180.0,
        )
        if not isinstance(job, dict):
            attempts[member["id"]] = {"count": count + 1, "last_at": iso(now_utc())}
            state.event("error", f"could not save AI model {member['id']}: site refused custom model")
            return False
        job_id = str(job.get("id") or "")
        if job_id:
            _poll_model_import(job_id)
        ok = (CREATURES / member["id"]).is_dir()
        if ok:
            attempts.pop(member["id"], None)
            state.event("info", f"AI-built the custom audience creature {member['id']}")
        else:
            attempts[member["id"]] = {"count": count + 1, "last_at": iso(now_utc())}
            state.event("error", f"could not finish custom model {member['id']}")
        return ok
    tools = REPO / "unite" / "tools"
    py = _local_python()
    p = subprocess.run([str(py), "unite_primitive.py", member["preset"], "--id", member["id"], *member.get("args", []),
                        "--json"], cwd=tools, capture_output=True, text=True, timeout=1800,
                       creationflags=NO_WINDOW)  # fmt: skip
    ok = p.returncode == 0 and (CREATURES / member["id"]).is_dir()
    state.event("info" if ok else "error", f"built the audience creature {member['id']}" if ok else
                f"could not build {member['id']}: {(p.stderr or p.stdout).strip()[-200:]}")  # fmt: skip
    return ok


class _SiteDown(Exception):
    pass


def add_behaviour(item: dict, state: State) -> str | None:
    """The site behaviour a new item trains under (one per creature + skill), so its runs are recorded."""
    bid = re.sub(r"[^a-z0-9_]", "_", f"{item['creature']}_{item['skill']}")[:60]
    body = {
        "id": bid,
        "creature": item["creature"],
        "skill": item["skill"],
        "title": item["title"][:80],
        "description": "Added by the UNITE factory.",
        "importance": max(1, min(10, item["importance"])),
        "requirements": item.get("reason") or "",
        "queued": True,
    }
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


def register_work(work: list, state: State, charter: dict, behaviours: dict | None = None) -> bool:
    """Put every planned behaviour on the website (UNITE Home) before it trains, so the owner can see, edit, generate
    a skill for and start any of them there. An audience creature is built first (local and free). True if any added."""
    max_models, max_behaviors = _queue_caps(charter)
    beh_map = behaviours or {}
    active_models, active_count = _active_queued_summary(state, charter, beh_map)
    known_ids = {str(b.get("id")) for b in beh_map.values() if isinstance(b, dict) and b.get("id")}
    for it in work:
        bid = it.get("behaviour")
        if bid and str(bid) not in known_ids and it.get("status") in ("training", "queued", "blocked"):
            known_ids.add(str(bid))
            creature = str(it.get("creature") or "").strip()
            if creature:
                active_models.add(creature)
            active_count += 1
    added = False
    for it in work:
        if active_count >= max_behaviors:
            break
        if it.get("behaviour") or not it.get("skill") or it["status"] not in ("queued", "blocked"):
            continue
        creature = str(it.get("creature") or "").strip()
        if creature and creature not in active_models and len(active_models) >= max_models:
            continue
        if it["kind"] == "audience":
            member = next((m for m in charter["audience"]["members"] if f"audience:{m['id']}" == it["id"]), None)
            if member is None or not build_audience(member, state):
                continue
        if not (CREATURES / it["creature"]).is_dir():
            continue
        try:
            if add_behaviour(it, state):
                added = True
                if creature:
                    active_models.add(creature)
                active_count += 1
        except _SiteDown as e:
            state.event("info", f"site went unreachable while registering behaviours ({e}); will retry next cycle")
            break
    return added


def auto_generate_blocked_skills(work: list, state: State, *, max_per_cycle: int = 1) -> bool:
    """Call /generate-skill for blocked behaviours (max_per_cycle per cycle, capped at 2 attempts / 60 min cooldown)."""
    attempts = state.data.setdefault("skill_gen_attempts", {})
    generated = 0
    for it in work:
        if generated >= max_per_cycle:
            break
        if it.get("status") != "blocked" or not it.get("behaviour") or not it.get("skill"):
            continue
        skill = str(it["skill"])
        beh_id = str(it["behaviour"])
        rec = attempts.get(skill) or {}
        count = int(rec.get("count") or 0)
        last_at = parse_iso(rec.get("last_at"))
        if count >= 2:
            continue
        if last_at is not None and now_utc() - last_at < dt.timedelta(minutes=60):
            continue
        ans = site_runs.post(f"/api/global/behaviours/{beh_id}/generate-skill", {}, timeout=180.0)
        if isinstance(ans, dict) and ans.get("ok"):
            attempts.pop(skill, None)
            state.event("info", f"auto-generated AI skill '{skill}' for {beh_id}", beh_id, ok=True)
            generated += 1
        else:
            attempts[skill] = {"count": count + 1, "last_at": iso(now_utc())}
            msg = str(ans.get("message") or "generation failed") if isinstance(ans, dict) else "site unavailable"
            state.event("error", f"auto-generate skill '{skill}' failed for {beh_id}: {msg[:180]}", beh_id, ok=False)
    return generated > 0


def auto_tune_failed_skills(
    state: State, behaviours: dict, *, max_per_cycle: int = 1, focus_model: str | None = None
) -> bool:
    """Automatically ask AI to tune generated reward code once per give_up run, then grant a retry round."""
    tuned = state.data.setdefault("tuned_runs", [])
    by_id = {str(v.get("id") or ""): v for v in behaviours.values() if isinstance(v, dict)}
    candidates = []
    for run_id, rec in (state.data.get("runs") or {}).items():
        res = rec.get("result") or {}
        if res.get("verdict") != "give_up" or run_id in tuned:
            continue
        beh_id = str(res.get("behaviour") or "")
        beh = by_id.get(beh_id) or behaviours.get(beh_id) or {}
        if not beh or not beh.get("isGeneratedSkill") or str(beh.get("status") or "").lower() == "complete":
            continue
        if focus_model and beh.get("creature") != focus_model:
            continue
        candidates.append((res.get("finished_at") or run_id, run_id, beh_id, beh, res))
    candidates.sort(key=lambda item: item[0], reverse=True)
    done = 0
    for _, run_id, beh_id, beh, res in candidates:
        if done >= max_per_cycle:
            break
        parts = [str(res.get("summary") or "")]
        if res.get("failing"):
            parts.append("Failing conditions: " + ", ".join(str(x) for x in res["failing"]))
        if res.get("not_ready_reasons"):
            parts.append("Not-ready reasons: " + "; ".join(str(x) for x in res["not_ready_reasons"][:5]))
        feedback = (
            " | ".join(p for p in parts if p).strip() or "Failed evaluation checks; improve stability and task reward."
        )
        ans = site_runs.post(f"/api/global/behaviours/{beh_id}/generate-skill", {"feedback": feedback}, timeout=180.0)
        tuned.append(run_id)
        if isinstance(ans, dict) and ans.get("ok"):
            creature = str(beh.get("creature") or "")
            skill = str(beh.get("skill") or res.get("skill") or "")
            if creature and skill:
                resets = state.data.setdefault("attempt_resets", {})
                key = f"{creature}__{skill}"
                resets[key] = int(resets.get(key) or 0) + 1
            state.event(
                "info", f"auto-tuned AI skill '{res.get('skill') or beh_id}' after {run_id}", beh_id, run_id, True
            )
            done += 1
        else:
            msg = str(ans.get("message") or "tuning failed") if isinstance(ans, dict) else "site unavailable"
            state.event("error", f"auto-tune failed for {beh_id} ({run_id}): {msg[:180]}", beh_id, run_id, False)
    return done > 0


# --------------------------------------------------------------------------- when each item should start


def watch_laptop_training(state: State, behaviours: dict) -> list:
    """Read live laptop training runs from the local site inventory (returns [] if unreachable)."""
    try:
        url = site_runs.site_url()
        if not url:
            return []
        with urllib.request.urlopen(f"{url}/api/global/inventory", timeout=10) as r:
            items = json.loads(r.read().decode("utf-8")).get("items", [])
    except (OSError, ValueError):
        return []

    now = now_utc()
    launched = set(state.data.get("launched", []))
    out = []
    for item in items:
        if not isinstance(item, dict):
            continue
        if item.get("category") != "training":
            continue
        status = str(item.get("status") or "")
        if not status.startswith("Running"):
            continue
        target = str(item.get("trainingTarget") or "").lower()
        where = str(item.get("where") or "").lower()
        if target != "laptop" and "laptop" not in where:
            continue
        run_id = str(item.get("id") or "")
        if not run_id:
            continue
        rec = state.data["runs"].get(run_id) or {}
        device = rec.get("device") or ("laptop_gpu" if has_local_nvidia_gpu() else "laptop_cpu")
        updated = parse_iso(item.get("updatedAt"))
        elapsed_s = max(0.0, (now - updated).total_seconds()) if updated else 0.0
        pct = item.get("progressPercent")
        iter_val = int(round(pct)) if isinstance(pct, (int, float)) else None
        out.append(
            {
                "run_id": run_id,
                "device": device,
                "owner": "factory" if run_id in launched else "manual",
                "creature": item.get("modelId"),
                "skill": item.get("skill"),
                "behaviour": item.get("behaviourId"),
                "elapsed_s": elapsed_s,
                "iter": iter_val,
                "iters": 100 if iter_val is not None else None,
                "last_line": item.get("details") or status,
            }
        )
    return out


LANES = (("colab_gpu", "Google Colab"), ("laptop_gpu", "This laptop (GPU)"), ("cloud", "Google Cloud"))
TYPICAL_MIN = {"laptop_gpu": 25.0, "colab_gpu": 40.0, "cloud": 90.0}  # until there is history
MANUAL_COOL_DOWN = dt.timedelta(minutes=15)  # maybe_launch waits this long after a run started by hand ends


def lane_of(device: str | None) -> str:
    if device in ("laptop_gpu", "laptop_cpu", "laptop"):
        return "laptop_gpu"
    return "colab_gpu" if device == "colab_gpu" else "cloud"


def typical_minutes(state: State) -> dict:
    """How long a run takes on each lane: the median of the last 6 finished runs there (runs under 10 min crashed)."""
    spans: dict[str, list[float]] = {lane: [] for lane, _ in LANES}
    for run_id, rec in state.data["runs"].items():
        sm = rec.get("summary") or {}
        start, end = parse_iso(sm.get("started")), parse_iso(sm.get("ended"))
        if not start or not end:
            continue
        lane = lane_of(rec.get("device"))
        if lane == "cloud" and not run_id.startswith("factory_"):
            continue  # hand-started Google Cloud batches ran for hours and say nothing about the factory's runs
        minutes = (end - start).total_seconds() / 60.0
        if minutes >= 10:
            spans[lane].append(minutes)
    out = {}
    for lane, values in spans.items():
        recent = sorted(values[-6:])
        out[lane] = recent[len(recent) // 2] if recent else TYPICAL_MIN[lane]
    return out


def run_end(t: dict, typical: float, now: dt.datetime) -> dt.datetime:
    """When a training run will likely end: from its progress once it has some, else a typical run on its lane."""
    elapsed = float(t.get("elapsed_s") or 0)
    it, n = t.get("iter"), t.get("iters")
    if it and n and it >= 0.05 * n:
        left = elapsed * (n - it) / it
    else:
        left = max(typical * 60.0 - elapsed, 300.0)
    return now + dt.timedelta(seconds=max(0.0, left))


def plan_starts(
    work: list,
    training: list,
    state: State,
    charter: dict,
    *,
    now: dt.datetime,
    next_cycle: dt.datetime,
    lanes_on: dict,
    launching: bool,
) -> dict:
    """Estimate when and on which lane each queued item starts, the way maybe_launch will start them: in list order,
    one start per check, on the first lane free for it (Colab first), never within 15 min of a hand-started run's end.
    Sets starts_at and lane on the queued items; returns the lanes and the cool-down for the Training page."""
    typical = typical_minutes(state)
    step = dt.timedelta(minutes=cycle_minutes(charter))
    free = {lane: now for lane, _ in LANES}
    lanes = {lane: {"id": lane, "label": label, "on": bool(lanes_on.get(lane)), "busy_until": None, "creature": None,
                    "skill": None, "manual": False} for lane, label in LANES}  # fmt: skip
    windows = []
    launched = set(state.data.get("launched", []))
    ended = [parse_iso((r.get("summary") or {}).get("ended")) for rid, r in state.data["runs"].items()
             if rid not in launched and (r.get("summary") or {}).get("ended")]  # fmt: skip
    last_manual = max((e for e in ended if e), default=None)
    cool_down = last_manual + MANUAL_COOL_DOWN if last_manual and last_manual + MANUAL_COOL_DOWN > now else None
    if cool_down:
        windows.append((now, cool_down))
    for t in training:
        lane = lane_of(t.get("device"))
        end = run_end(t, typical[lane], now)
        free[lane] = max(free[lane], end)
        manual = t.get("owner") == "manual"
        lanes[lane].update(busy_until=iso(free[lane]), creature=t.get("creature"), skill=t.get("skill"), manual=manual)
        if manual:
            windows.append((end, end + MANUAL_COOL_DOWN))

    def at_check(when: dt.datetime) -> dt.datetime:
        if when <= next_cycle:
            return next_cycle
        k = -(-(when - next_cycle) // step)  # ceiling
        return next_cycle + k * step

    used: set[dt.datetime] = set()
    for it in work:
        it["starts_at"], it["lane"] = None, None
        if not launching or it.get("status") != "queued":
            continue
        allowed = ["colab_gpu", "laptop_gpu"] if needs_colab(it, charter) else ["colab_gpu", "laptop_gpu", "cloud"]
        if not COLAB.warp_supported_skill(it.get("skill")):
            allowed = ["cloud"]
        best = None
        for lane in (x for x in allowed if lanes[x]["on"]):
            when = at_check(max(free[lane], now))
            for _ in range(500):  # one start per check, and none inside a cool-down
                inside = next((w for w in windows if w[0] <= when < w[1]), None)
                if inside:
                    when = at_check(inside[1])
                elif when in used:
                    when += step
                else:
                    break
            if best is None or when < best[0]:
                best = (when, lane)
        if best is None:
            continue
        when, lane = best
        it["starts_at"], it["lane"] = iso(when), lane
        free[lane] = when + dt.timedelta(minutes=typical[lane])
        used.add(when)
    return {"lanes": list(lanes.values()), "cool_down_until": iso(cool_down)}


def maybe_launch(
    cloud: Cloud | None,
    state: State,
    charter: dict,
    work: list,
    behaviours: dict,
    budget: dict,
    site_up: bool = True,
    *,
    colab_busy: bool = False,
    gcp_busy: bool = False,
) -> str | None:
    """Start the first queued item on the fastest available backend allowed by the charter and budget."""
    allowed_devices = [d for d in charter.get("devices", ["colab_gpu", "gpu", "cpu"]) if d in DEVICE_SPEED_ORDER]
    if not charter.get("launching") or not allowed_devices:
        return "launching is off in the charter"
    controls = owner_controls()
    if controls["paused"]:
        return "paused on the website"
    device_switches = controls.get("devices")
    effective_devices = allowed_devices if device_switches is None else device_switches
    has_free_backend = any(d in ("colab_gpu", "laptop_gpu", "laptop_cpu") for d in effective_devices)
    over_cap = budget["day_usd"] >= budget["day_cap_usd"] or budget["month_usd"] >= budget["month_cap_usd"]
    if over_cap and not has_free_backend:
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
    queued = [it for it in work if it["status"] == "queued"]
    if not queued:
        return "nothing is queued"
    focus_model = (
        state.data.get("focus_model") if (controls.get("auto_create", True) and _focus_cfg(charter)[0]) else None
    )
    if focus_model and any(it.get("creature") == focus_model and it["status"] in ("queued", "blocked") for it in work):
        queued = [it for it in queued if it.get("creature") == focus_model]
        if not queued:
            return f"focus model '{focus_model}' is waiting for skill code generation"
    if "colab_gpu" not in effective_devices:
        colab_ok, colab_why = False, "Colab GPU is switched off"
    elif colab_busy:
        colab_ok, colab_why = False, "Colab GPU lane already busy"
    else:
        colab_ok, colab_why, _ = COLAB.is_colab_ready()
    laptop_gpu_ready_for_gpu = site_up and ("laptop_gpu" in effective_devices) and has_local_nvidia_gpu()
    # An item that can only train on GPU waits for Laptop GPU or Colab without holding up the Google Cloud lane.
    item = next((it for it in queued if colab_ok or laptop_gpu_ready_for_gpu or not needs_colab(it, charter)), None)
    if item is None:
        return f"'{queued[0]['title']}' trains on GPU only (Laptop GPU / Colab unavailable: {colab_why})"
    if item["kind"] == "audience":
        member = next(m for m in charter["audience"]["members"] if f"audience:{m['id']}" == item["id"])
        if not build_audience(member, state):
            return f"could not build {member['id']}"
    if site_up and not item.get("behaviour"):
        try:
            item["behaviour"] = add_behaviour(item, state)
        except _SiteDown:
            site_up = False
    own_seed = SEEDS / f"{item['creature']}__{item['skill']}" / "latest.pt"
    own_score = (state.data.get("best_seeds") or {}).get(f"{item['creature']}__{item['skill']}")
    own_zero = isinstance(own_score, list) and len(own_score) == 2 and own_score == [0, 0]
    if not (own_seed.is_file() and not own_zero):
        base_skill = _base_skill_of(item["skill"])
        if base_skill and base_skill != item["skill"]:
            ensure_base_seed(item["creature"], base_skill)
    plan = recipe(item, state, charter)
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
    # Choose the fastest available backend (Colab GPU > Laptop NVIDIA GPU > GCP Spot GPU > GCP Spot CPU > Laptop CPU).
    # Colab GPU and Google Cloud are independent lanes so 1 Colab GPU job can run in parallel with 1 GCP job.
    gcp_gpu_enabled = bool(Q.load_jobs().get("defaults", {}).get("gpu_enabled", False))
    if colab_ok and not COLAB.warp_supported_skill(item.get("skill")):
        colab_ok = False
        colab_why = f"skill '{item.get('skill')}' requires CPU backend"
    gcp_cli_ready = cloud is not None
    gcp_busy = gcp_busy or needs_colab(item, charter)
    cpu_busy = True if gcp_busy else (cloud.cpu_vm_busy() if cloud is not None else None)
    gcp_cpu_reason = (
        "GCP CPU lane busy"
        if gcp_busy
        else ("GCP CPU check failed (gcloud auth/network)" if cpu_busy is None else "GCP CPU VM busy")
    )
    can_laptop = site_up and bool(item.get("behaviour"))
    laptop_gpu_ok = can_laptop and has_local_nvidia_gpu()
    # Local laptop CPU only triggers as a fallback when no cloud job is currently running.
    laptop_cpu_ok = can_laptop and not colab_busy and not gcp_busy
    device, why = pick_fastest_device(
        charter,
        budget,
        plan["hours"],
        laptop_gpu_ready=laptop_gpu_ok,
        colab_ready=colab_ok,  # Headless Google Colab Pro+/Ultra GPU via google-colab-cli
        gcp_gpu_ready=(
            not gcp_busy
            and gcp_cli_ready
            and gcp_gpu_enabled
            and COLAB.warp_supported_skill(item.get("skill"))
        ),
        gcp_cpu_ready=(not gcp_busy and gcp_cli_ready and cpu_busy is False),
        gcp_cli_ready=gcp_cli_ready,
        gcp_cpu_reason=gcp_cpu_reason,
        laptop_cpu_ready=laptop_cpu_ok,
        allowed_override=device_switches,
    )
    if device is None:
        return why
    if device in ("laptop_gpu", "laptop_cpu"):
        beh_id = item.get("behaviour")
        ans = site_runs.post(f"/api/global/behaviours/{beh_id}/train", {"target": "laptop"}, timeout=30.0)
        if not ans or ans.get("ok") is False:
            detail = (
                ans.get("output", "").splitlines()[0].strip()
                if isinstance(ans, dict) and ans.get("output")
                else "site unavailable or laptop busy"
            )
            return f"could not start local training on {why} ({detail})"
        run_id = ans.get("runId") or f"factory_local_{beh_id}_{dt.datetime.now().strftime('%Y%m%d_%H%M%S')}"
        state.data["launched"].append(run_id)
        rec = state.data["runs"].setdefault(run_id, {})
        rec["device"] = device
        rec["plan"] = {k: plan[k] for k in ("creature", "skill", "notes", "hours")}
        how = f" ({'; '.join(plan['notes'])})" if plan["notes"] else ""
        state.event("launched", f"started training '{item['title']}' on {why}{how}", beh_id, run_id)
        state.save()
        return None
    if device == "colab_gpu":
        slug = re.sub(r"[^a-z0-9_]", "_", f"{plan['creature']}_{plan['skill']}")[:48]
        run_id = f"factory_colab_{slug}_{dt.datetime.now().strftime('%Y%m%d_%H%M%S')}"
        n_failed = sum(1 for r in past_results(state, plan["creature"], plan["skill"]) if r.get("verdict") != "promote")
        # 1500 iters (~74M steps on T4 / ~147M on L4) for fresh runs; 2000 iters (~98M / ~196M) for fine-tune retries.
        warp_iters = plan.get("warp_iters") or (2000 if n_failed else 1500)
        skill_spec_local = None
        if "--skill-spec" in plan["flags"]:
            idx = plan["flags"].index("--skill-spec")
            if idx + 1 < len(plan["flags"]):
                cand = (REPO / "unite" / "tools" / plan["flags"][idx + 1]).resolve()
                if cand.is_file():
                    skill_spec_local = cand
        COLAB.launch_detached_run(
            run_id=run_id,
            slug=slug,
            creature=plan["creature"],
            skill=plan["skill"],
            behaviour=item.get("behaviour"),
            title=item.get("title") or f"{plan['creature']}: {plan['skill']}",
            cpu_flags=plan["flags"],
            seed_local=plan.get("seed"),
            skill_spec_local=skill_spec_local,
            warp_iters=warp_iters,
        )
        state.data["launched"].append(run_id)
        rec = state.data["runs"].setdefault(run_id, {})
        rec["device"] = "colab_gpu"
        rec["plan"] = {k: plan[k] for k in ("creature", "skill", "notes", "hours")}
        how = f" ({'; '.join(plan['notes'])})" if plan["notes"] else ""
        state.event(
            "launched",
            f"started training '{item['title']}' on {why} ({colab_why}){how}",
            item.get("behaviour"),
            run_id,
        )
        if not site_up or site_runs.post(
            "/api/global/training/runs",
            {
                "runId": run_id,
                "behaviourId": item.get("behaviour"),
                "target": "cloud",
                "creature": plan["creature"],
                "skill": plan["skill"],
                "state": "running",
                "subfolder": slug,
                "iterations": int(warp_iters),
                "source": "Google Colab GPU",
            },
        ) is None:
            state.data["pending_adopt"] = True
        state.save()
        return None
    job = job_for(item, plan, charter, device=device)
    excludes = job_excludes(plan, source=job["source"])
    s = cloud.s
    s.use_device(device)
    run_id = f"{job['id']}_{dt.datetime.now().strftime('%Y%m%d_%H%M%S')}"
    Q.ensure_bucket(s)
    Q.ensure_vm(s)
    Q.prepare_vm(s)
    Q.launch(s, job, plan["hours"], run_id, self_stop=True, extra_excludes=excludes)
    state.data["launched"].append(run_id)
    run_rec = state.data["runs"].setdefault(run_id, {})
    run_rec["device"] = device
    run_rec["plan"] = {k: plan[k] for k in ("creature", "skill", "notes", "hours")}
    how = f" ({'; '.join(plan['notes'])})" if plan["notes"] else ""
    state.event("launched", f"started training '{item['title']}' on {why}{how}", item.get("behaviour"), run_id)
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
    known = {p.name for p in (REPO / "unite" / "creatures").iterdir() if p.is_dir()}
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


STALE_LOCK_MINUTES = 20.0


def acquire_cycle_lock(lock: Path, *, max_age_minutes: float = STALE_LOCK_MINUTES) -> bool:
    """Acquire `cycle.lock` atomically, clearing dead-PID locks immediately and terminating wedged holders >20 min."""
    for _ in range(2):
        try:
            fd = os.open(lock, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
            os.write(fd, str(os.getpid()).encode())
            os.close(fd)
            return True
        except FileExistsError:
            try:
                raw_pid = lock.read_text(encoding="utf-8", errors="ignore").strip()
                holder_pid = int(raw_pid) if raw_pid.isdigit() else None
                age = now_utc() - dt.datetime.fromtimestamp(lock.stat().st_mtime, dt.timezone.utc)
            except OSError:
                continue
            alive = holder_pid is not None and holder_pid != os.getpid() and COLAB._pid_alive(holder_pid)
            if alive and age < dt.timedelta(minutes=max_age_minutes):
                return False
            if alive and holder_pid is not None:
                mins = max(1, int(age.total_seconds() // 60))
                print(
                    f"[factory] terminating wedged cycle PID {holder_pid} (held lock for {mins} min)",
                    flush=True,
                )
                COLAB._kill_process_tree(holder_pid)
            lock.unlink(missing_ok=True)
    return False


def _factory_host() -> str:
    return (os.environ.get("UNITE_FACTORY_HOST") or "").strip() or socket.gethostname()


def _is_cloud_only_env() -> bool:
    return os.environ.get("UNITE_CLOUD_ONLY", "").strip().lower() in ("1", "true", "yes")


def _claim_cloud_leader(host: str, ttl_minutes: int = 30) -> tuple[bool, str | None]:
    """Prevents multiple PCs from running factory cycles concurrently and overwriting each other's Azure status.

    Returns (True, None) when this host owns or acquired the lease (or when Azure Blob is unconfigured),
    else (False, '<other_host> until <iso>').
    """
    if not azure_blob_account():
        return True, None
    ok, remote = _azure_download_json("_factory/leader.json")
    if not ok:
        return True, None  # transient Azure read failure: do not block local safety
    now = now_utc()
    if isinstance(remote, dict):
        other = str(remote.get("host") or "").strip()
        expires = parse_iso(remote.get("expires_at"))
        if other and other.lower() != host.lower() and expires is not None and expires > now:
            return False, f"{other} until {remote.get('expires_at')}"
    lease = {
        "host": host,
        "updated_at": iso(now),
        "expires_at": iso(now + dt.timedelta(minutes=ttl_minutes)),
    }
    lease_path = STATE_DIR / "leader.json"
    _write_json_atomic(lease_path, lease)
    _azure_upload_file("_factory/leader.json", lease_path)
    return True, None


def cycle(args) -> int:
    STATE_DIR.mkdir(parents=True, exist_ok=True)
    lock = STATE_DIR / "cycle.lock"
    if not acquire_cycle_lock(lock):
        print("another cycle is running", flush=True)
        return 0
    try:
        ok_leader, held_by = _claim_cloud_leader(_factory_host())
        if not ok_leader:
            print(f"[factory] skipped: cloud leader is {held_by} (avoiding multi-PC interference)", flush=True)
            return 0
        sync_requests_from_azure()
        charter = load_charter()
        return _cycle(charter)
    finally:
        lock.unlink(missing_ok=True)


def _cycle(charter: dict) -> int:
    state = State()
    started_at = now_utc()
    sync_controls_with_azure()
    sync_priorities_with_azure()
    sync_attempt_resets_from_azure(state)
    run_pending_cloud_benchmark(state)
    stop_colab_runs_if_paused()
    baseline = parse_iso(state.data.setdefault("baseline", iso(started_at - dt.timedelta(hours=24))))
    site = site_behaviours()
    if site is not None:
        state.data["behaviours_cache"] = site
        if _LAST_SITE_SKILL_BODY_TYPES:
            state.data["skill_body_types_cache"] = dict(_LAST_SITE_SKILL_BODY_TYPES)
        behaviours = site
    else:
        behaviours = state.data.get("behaviours_cache") or {}
    prune_completed_priorities(behaviours)
    # Models added on Home and owner answers first, so a new character enters the queue and can launch this cycle.
    adopt_characters(state, charter, site_characters())
    reqs = requests(state, charter)
    training, finished, error, cloud = [], set(), None, None
    if charter.get("enabled", True):
        try:
            cloud = Cloud()
            if not cloud.is_authenticated():
                cloud = None
            else:
                run_ids = cloud.run_ids()
                finished = cloud.finished_ids()
                training = watch_training(cloud, state, charter, run_ids, finished, behaviours)
                judge_finished(cloud, state, charter, finished, behaviours, baseline)
        except Q.Failed as e:
            cloud = None
            error = str(e)
            state.event("error", f"the cloud could not be read: {e}")
        # Watch & evaluate headless Google Colab GPU runs alongside GCP runs.
        colab_training = watch_colab_training(state, charter, behaviours)
        judge_finished_colab(state, charter, behaviours, baseline)
        laptop_training = watch_laptop_training(state, behaviours) if site is not None else []
        judge_finished_laptop(
            state,
            charter,
            behaviours,
            baseline,
            active_run_ids={str(t.get("run_id")) for t in laptop_training if t.get("run_id")},
        )
        training = training + colab_training + laptop_training
    elif site is not None:
        training = watch_laptop_training(state, behaviours)
        judge_finished_laptop(
            state,
            charter,
            behaviours,
            baseline,
            active_run_ids={str(t.get("run_id")) for t in training if t.get("run_id")},
        )
    if site is not None and state.data.get("pending_adopt"):
        if site_runs.post("/api/global/training/adopt", {}, timeout=300.0) is not None:
            state.data["pending_adopt"] = False
            site = site_behaviours() or site
            state.data["behaviours_cache"] = site
            behaviours = site
            auto_publish_promoted(state, behaviours, site_up=True)
            site = site_behaviours() or site
            state.data["behaviours_cache"] = site
            behaviours = site
            prune_completed_priorities(behaviours)
    elif state.data.get("pending_adopt"):
        if auto_publish_promoted(state, behaviours, site_up=False):
            if prune_completed_priorities(behaviours):
                sync_priorities_with_azure()
    factory_full, full_reason = _auto_stop_factory_if_full(state, charter, behaviours, now=started_at)
    auto_create = False if factory_full else owner_controls()["auto_create"]
    focus_enabled, focus_target = _focus_cfg(charter)
    if site is not None and auto_create:
        refresh_app_scan(state, charter)  # at most every app_scan.every_hours; ranks the work below
    if site is not None and auto_create and focus_enabled:
        prev_focus = state.data.get("focus_model")
        focus_model, focus_done, focus_target = ensure_focus_model(state, charter, behaviours)
        if prev_focus and prev_focus != focus_model:
            _auto_export_completed_model(prev_focus, state, charter, behaviours)
        if focus_model and ensure_focus_behaviours(focus_model, state, charter, behaviours):
            site = site_behaviours() or site
            state.data["behaviours_cache"] = site
            behaviours = site
            focus_done = complete_behaviour_count(
                state, behaviours, focus_model, published=published_skills_by_creature()
            )
    else:
        focus_model = state.data.get("focus_model") if focus_enabled else None
        focus_done = (
            complete_behaviour_count(state, behaviours, focus_model, published=published_skills_by_creature())
            if focus_model
            else 0
        )
    budget = spend(state, charter, training)
    work = cap_work_queue(work_items(state, charter, behaviours, training), charter)
    focus_work = [it for it in work if it.get("creature") == focus_model] if focus_model else work
    if (
        site is not None
        and auto_create
        and register_work(focus_work, state, charter, behaviours=behaviours)
    ):  # planned behaviours on the site
        site = site_behaviours() or site
        state.data["behaviours_cache"] = site
        behaviours = site
        work = cap_work_queue(work_items(state, charter, behaviours, training), charter)
        focus_work = [it for it in work if it.get("creature") == focus_model] if focus_model else work
    if site is not None and auto_create and auto_generate_blocked_skills(focus_work, state):
        site = site_behaviours() or site
        state.data["behaviours_cache"] = site
        behaviours = site
        work = cap_work_queue(work_items(state, charter, behaviours, training), charter)
        focus_work = [it for it in work if it.get("creature") == focus_model] if focus_model else work
    if site is not None and auto_create and auto_tune_failed_skills(state, behaviours, focus_model=focus_model):
        site = site_behaviours() or site
        state.data["behaviours_cache"] = site
        behaviours = site
        work = cap_work_queue(work_items(state, charter, behaviours, training), charter)
    why_not = full_reason if factory_full else None
    colab_busy = any(t.get("device") == "colab_gpu" for t in training)
    laptop_busy = any(t.get("device") in ("laptop_gpu", "laptop_cpu", "laptop") for t in training)
    gcp_busy = any(t.get("device") not in ("colab_gpu", "laptop_gpu", "laptop_cpu", "laptop") for t in training)
    can_launch_colab = (not factory_full) and (not colab_busy) and (COLAB.detect_auth_mode() is not None)
    can_launch_gcp = (not factory_full) and (not gcp_busy) and (cloud is not None) and (not error)
    can_launch_laptop = (not factory_full) and (not laptop_busy) and (site is not None)
    if can_launch_colab or can_launch_gcp or can_launch_laptop:
        try:
            why_not = maybe_launch(
                cloud,
                state,
                charter,
                work,
                behaviours,
                budget,
                site_up=site is not None,
                colab_busy=colab_busy,
                gcp_busy=gcp_busy,
            )
        except Q.Failed as e:
            why_not = f"launch failed: {e}"
            state.event("error", f"could not start training: {e}")
        if why_not is None:  # something started: show it this cycle
            gcp_now = (
                watch_training(cloud, state, charter, cloud.run_ids(), finished, behaviours)
                if (cloud is not None and not error)
                else []
            )
            laptop_now = watch_laptop_training(state, behaviours) if site is not None else []
            training = gcp_now + watch_colab_training(state, charter, behaviours) + laptop_now
            work = cap_work_queue(work_items(state, charter, behaviours, training), charter)
    over = budget["day_usd"] >= budget["day_cap_usd"] or budget["month_usd"] >= budget["month_cap_usd"]
    controls_now = owner_controls()
    paused = controls_now["paused"]
    auto_create = controls_now["auto_create"]
    mode = ("off" if not charter.get("enabled", True) else "training" if training else
            "over_budget" if over else "paused" if paused or not charter.get("launching") else "idle")  # fmt: skip
    active_labels = []
    if any(t.get("device") in ("laptop_gpu", "laptop_cpu", "laptop") for t in training):
        active_labels.append("This laptop (GPU)")
    if any(t.get("device") == "colab_gpu" for t in training):
        active_labels.append("Google Colab GPU")
    if any(t.get("device") not in ("colab_gpu", "laptop_gpu", "laptop_cpu", "laptop") for t in training):
        active_labels.append("Google Cloud")
    where = " + ".join(active_labels) if active_labels else "Google Cloud"
    note = (f"{len(training)} run(s) on {where}" + (" (paused: nothing new starts)" if paused else "") if training
            else "Paused on the website: nothing new starts until you press Resume" if paused else
            "Watching only: it starts training once you approve the charter (scripts/global/unite_factory.json)"
            if not charter.get("launching") else f"Not training: {why_not or 'nothing queued'}")  # fmt: skip
    if error:
        note += f" (cloud unreadable: {error[:120]})"
    devices_on = [d for d in charter.get("devices", ["colab_gpu", "gpu", "cpu"]) if d in DEVICE_SPEED_ORDER]
    switches = owner_controls().get("devices")
    if switches is not None:
        devices_on = [d for d in devices_on if d in switches]
    if _is_cloud_only_env():
        devices_on = [d for d in devices_on if d not in ("laptop_gpu", "laptop_cpu")]
    plan = plan_starts(
        work, training, state, charter, now=now_utc(),
        next_cycle=started_at + dt.timedelta(minutes=cycle_minutes(charter)),
        lanes_on={"laptop_gpu": (not _is_cloud_only_env()) and site is not None and has_local_nvidia_gpu() and "laptop_gpu" in devices_on,
                  "colab_gpu": "colab_gpu" in devices_on and COLAB.detect_auth_mode() is not None,
                  "cloud": cloud is not None and not error and any(d in devices_on for d in ("gpu", "cpu"))},
        launching=bool(charter.get("launching")) and not paused and not over,
    )  # fmt: skip
    results = sorted(
        (
            r["result"]
            for r in state.data["runs"].values()
            if r.get("result") and (r["result"].get("finished_at") or r["result"].get("run_id"))
        ),
        key=lambda r: r.get("finished_at") or r.get("run_id") or "",
        reverse=True,
    )[:MAX_RESULTS]
    status = {
        "version": 1,
        "generated_at": iso(now_utc()),
        "factory": {
            "enabled": bool(charter.get("enabled", True)),
            "mode": mode,
            "note": note,
            "schedule": f"every {cycle_minutes(charter)} min",
            "host": _factory_host(),
            "paused": paused,
            "auto_create": auto_create,
            "focus_model": focus_model,
            "focus_complete": focus_done,
            "focus_target": focus_target,
            "python": _console_python(),
            "last_cycle_at": iso(started_at),
            "next_cycle_at": iso(started_at + dt.timedelta(minutes=cycle_minutes(charter))),
            "lanes": plan["lanes"],
            "cool_down_until": plan["cool_down_until"],
            "why_not": why_not,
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
    """Extract the Azure Storage account name from UNITE_AZURE_STORAGE_ACCOUNT or AzureBlobStorage:Endpoint."""
    env_acct = (os.environ.get("UNITE_AZURE_STORAGE_ACCOUNT") or "").strip()
    if env_acct and re.fullmatch(r"[a-z0-9]{3,24}", env_acct, re.IGNORECASE):
        return env_acct
    try:
        blob_cfg = json.loads(appsettings.read_text(encoding="utf-8")).get("AzureBlobStorage") or {}
        endpoint = blob_cfg.get("Endpoint", "")
    except (OSError, ValueError):
        return None
    m = re.match(r"^https://([a-z0-9]{3,24})\.blob\.core\.windows\.net(?:/|$)", endpoint.strip(), re.IGNORECASE)
    return m[1] if m else None


_CONTROLS_FIELDS = (("paused", "paused_at"), ("auto_create", "auto_create_at"), ("devices", "devices_at"))
_MIN_UTC = dt.datetime.min.replace(tzinfo=dt.timezone.utc)


def _as_utc(t: dt.datetime) -> dt.datetime:
    return t.replace(tzinfo=dt.timezone.utc) if t.tzinfo is None else t.astimezone(dt.timezone.utc)


def _parse_utc_ts(value: object) -> dt.datetime:
    if not isinstance(value, str):
        return _MIN_UTC
    parsed = parse_iso(value)
    if parsed is None:
        return _MIN_UTC
    return _as_utc(parsed)


def merge_controls(local: dict, remote: dict) -> dict:
    """Field-wise latest-timestamp-wins merge matching C# FactoryControls.Merge (local wins ties)."""
    merged: dict = {}
    for value_key, ts_key in _CONTROLS_FIELDS:
        has_local = value_key in local and local[value_key] is not None
        has_remote = value_key in remote and remote[value_key] is not None
        if not has_local and not has_remote:
            continue
        if not has_local:
            winner = remote
        elif not has_remote:
            winner = local
        else:
            winner = remote if _parse_utc_ts(remote.get(ts_key)) > _parse_utc_ts(local.get(ts_key)) else local
        merged[value_key] = winner[value_key]
        if winner.get(ts_key) is not None:
            merged[ts_key] = winner[ts_key]

    local_answers = local.get("answers") if isinstance(local.get("answers"), dict) else {}
    remote_answers = remote.get("answers") if isinstance(remote.get("answers"), dict) else {}
    if local_answers or remote_answers:
        merged_answers: dict = {}
        for req_id in set(local_answers) | set(remote_answers):
            l_entry = local_answers.get(req_id) if isinstance(local_answers.get(req_id), dict) else None
            r_entry = remote_answers.get(req_id) if isinstance(remote_answers.get(req_id), dict) else None
            if l_entry is None and r_entry is None:
                continue
            if l_entry is None:
                merged_answers[req_id] = dict(r_entry)
            elif r_entry is None:
                merged_answers[req_id] = dict(l_entry)
            else:
                chosen = r_entry if _parse_utc_ts(r_entry.get("at")) > _parse_utc_ts(l_entry.get("at")) else l_entry
                merged_answers[req_id] = dict(chosen)
        if merged_answers:
            merged["answers"] = merged_answers
    return merged


def _write_json_atomic(path: Path, data: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(path.suffix + ".tmp")
    tmp.write_text(json.dumps(data, indent=2), encoding="utf-8")
    os.replace(tmp, path)


def _find_az() -> str | None:
    az = shutil.which("az") or shutil.which("az.cmd")
    if az:
        return az
    candidate = Path(os.environ.get("ProgramFiles", r"C:\Program Files")) / "Microsoft SDKs/Azure/CLI2/wbin/az.cmd"
    return str(candidate) if candidate.is_file() else None


def _azure_download_json(blob_name: str) -> tuple[bool, dict | None]:
    """Download JSON from unite-runs/<blob_name>: (True, None) on 404, (False, None) on transient error."""
    account = azure_blob_account()
    az = _find_az()
    if not account or not az:
        return False, None
    try:
        with tempfile.TemporaryDirectory(prefix="unite-az-") as tmp_dir:
            dest = Path(tmp_dir) / "blob.json"
            p = subprocess.run(
                [
                    az, "storage", "blob", "download",
                    "--account-name", account,
                    "--container-name", "unite-runs",
                    "--name", blob_name,
                    "--file", str(dest),
                    "--auth-mode", "login", "--only-show-errors", "--no-progress",
                ],
                capture_output=True, text=True, timeout=30, creationflags=NO_WINDOW,
            )  # fmt: skip
            if p.returncode == 0 and dest.is_file():
                data = json.loads(dest.read_text(encoding="utf-8"))
                return (True, data) if isinstance(data, dict) else (False, None)
            combined = f"{p.stderr or ''}\n{p.stdout or ''}"
            if "BlobNotFound" in combined or "404" in combined or "does not exist" in combined:
                return True, None
            print(f"[azure] {blob_name} download skipped ({p.returncode}): {combined.strip()[:160]}", flush=True)
            return False, None
    except (OSError, ValueError, subprocess.TimeoutExpired) as e:
        print(f"[azure] {blob_name} download skipped: {e}", flush=True)
        return False, None


def _azure_delete_blob(blob_name: str) -> bool:
    account = azure_blob_account()
    az = _find_az()
    if not account or not az:
        return False
    try:
        p = subprocess.run(
            [
                az, "storage", "blob", "delete",
                "--account-name", account,
                "--container-name", "unite-runs",
                "--name", blob_name,
                "--auth-mode", "login", "--only-show-errors",
            ],
            capture_output=True, text=True, timeout=30, creationflags=NO_WINDOW,
        )  # fmt: skip
        return p.returncode == 0
    except (OSError, subprocess.TimeoutExpired):
        return False


_BACKEND_LABELS = {
    "colab_gpu": "Google Colab (GPU)",
    "laptop_gpu": "This laptop (NVIDIA GPU)",
    "gpu": "Google Cloud (GPU)",
    "cpu": "Google Cloud (Spot CPU)",
    "laptop_cpu": "This laptop (CPU)",
}
_BACKEND_COST_PER_HR = {"gpu": 0.35, "cpu": 0.08}


def run_pending_cloud_benchmark(
    state: State,
    *,
    history_path: Path = REPO / "unite" / "benchmarks" / "history.json",
) -> bool:
    """Execute a benchmark queued from the hosted Azure site and sync results back to Azure Blob Storage."""
    ok, req = _azure_download_json("_factory/benchmark_request.json")
    if not ok or not isinstance(req, dict):
        return False
    req_id = str(req.get("id") or "")
    model_id = str(req.get("model_id") or "").strip()
    skill = str(req.get("skill") or "").strip()
    raw_methods = req.get("methods") if isinstance(req.get("methods"), list) else []
    methods = [str(m).strip().lower() for m in raw_methods if str(m).strip().lower() in DEVICE_SPEED_ORDER]
    if not model_id or not skill or not methods:
        _azure_delete_blob("_factory/benchmark_request.json")
        return False
    if req_id and req_id == state.data.get("last_benchmark_request_id"):
        _azure_delete_blob("_factory/benchmark_request.json")
        return False

    try:
        seconds = max(10, min(300, int(req.get("duration_seconds") or 60)))
    except (TypeError, ValueError):
        seconds = 60

    state.data["last_benchmark_request_id"] = req_id
    state.save()
    _azure_delete_blob("_factory/benchmark_request.json")

    model_name = str(req.get("model_name") or model_id)
    behaviour_id = str(req.get("behaviour_id") or f"{model_id}_{skill}")
    behaviour_title = str(req.get("behaviour_title") or skill)
    script_path = REPO / "scripts" / "global" / "unite_benchmark.py"
    child_env = {**os.environ, "PYTHONUTF8": "1"}
    new_results: list[dict] = []

    for idx, method in enumerate(methods):
        entry: dict = {
            "id": f"{req_id or 'cb'}-{idx}",
            "recordedAt": iso(now_utc()),
            "modelId": model_id,
            "modelName": model_name,
            "behaviourId": behaviour_id,
            "behaviourTitle": behaviour_title,
            "skill": skill,
            "methodId": method,
            "methodLabel": _BACKEND_LABELS.get(method, method),
            "hardware": "",
            "status": "failed",
            "durationSeconds": 0.0,
            "stepsCompleted": 0,
            "stepsPerSecond": 0.0,
            "iterationsCompleted": 0,
            "projectedFullSteps": 10_000_000,
            "projectedFullMinutes": None,
            "costPerHourUsd": _BACKEND_COST_PER_HR.get(method, 0.0),
            "projectedFullCostUsd": None,
            "note": None,
        }
        try:
            proc = subprocess.run(
                [
                    sys.executable,
                    str(script_path),
                    "--run",
                    "--model",
                    model_id,
                    "--skill",
                    skill,
                    "--method",
                    method,
                    "--seconds",
                    str(seconds),
                ],
                cwd=str(REPO),
                env=child_env,
                stdin=subprocess.DEVNULL,
                capture_output=True,
                text=True,
                timeout=seconds + 180,
                creationflags=NO_WINDOW,
            )
            json_line = None
            for line in (proc.stdout or "").splitlines():
                stripped = line.strip()
                if stripped.startswith("BENCHMARK_JSON:"):
                    json_line = stripped[len("BENCHMARK_JSON:") :]
            if json_line is None:
                err_tail = ((proc.stderr or "").strip())[-260:]
                entry["note"] = err_tail or f"Runner exited {proc.returncode} without JSON output."
            else:
                r = json.loads(json_line)
                entry.update(
                    {
                        "status": str(r.get("status") or "failed"),
                        "hardware": str(r.get("hardware") or ""),
                        "durationSeconds": float(r.get("duration_seconds") or 0.0),
                        "stepsCompleted": int(r.get("steps_completed") or 0),
                        "stepsPerSecond": float(r.get("steps_per_second") or 0.0),
                        "iterationsCompleted": int(r.get("iterations_completed") or 0),
                        "projectedFullSteps": int(r.get("projected_full_steps") or 10_000_000),
                        "projectedFullMinutes": r.get("projected_full_minutes"),
                        "costPerHourUsd": float(
                            r["cost_per_hour_usd"] if r.get("cost_per_hour_usd") is not None else entry["costPerHourUsd"]
                        ),
                        "projectedFullCostUsd": r.get("projected_full_cost_usd"),
                        "note": r.get("note"),
                    }
                )
        except (OSError, ValueError, subprocess.SubprocessError) as exc:
            entry["note"] = str(exc)[:260]
        new_results.append(entry)

    try:
        existing = json.loads(history_path.read_text(encoding="utf-8")) if history_path.is_file() else []
        if not isinstance(existing, list):
            existing = []
    except (OSError, ValueError):
        existing = []
    merged = (list(reversed(new_results)) + existing)[:200]
    history_path.parent.mkdir(parents=True, exist_ok=True)
    _write_json_atomic(history_path, merged)
    _azure_upload_file("_factory/benchmark_history.json", history_path)
    state.event("info", f"completed cloud-queued benchmark on {model_id}/{skill} ({len(methods)} method(s))")
    return True


def _azure_upload_file(blob_name: str, local_path: Path) -> bool:
    account = azure_blob_account()
    az = _find_az()
    if not account or not az or not local_path.is_file():
        return False
    try:
        p = subprocess.run(
            [
                az, "storage", "blob", "upload",
                "--account-name", account,
                "--container-name", "unite-runs",
                "--name", blob_name,
                "--file", str(local_path),
                "--overwrite", "--auth-mode", "login", "--only-show-errors",
            ],
            capture_output=True, text=True, timeout=30, creationflags=NO_WINDOW,
        )  # fmt: skip
        if p.returncode == 0:
            print(f"[azure] synced {local_path.name} to {account}/unite-runs/{blob_name}", flush=True)
            return True
        msg = (p.stderr or p.stdout).strip()[:160]
        print(f"[azure] {blob_name} upload skipped ({p.returncode}): {msg}", flush=True)
    except (OSError, subprocess.TimeoutExpired) as e:
        print(f"[azure] {blob_name} upload skipped: {e}", flush=True)
    return False


def _azure_table_get_factory_doc(row_key: str) -> tuple[bool, dict | None]:
    """Read a shared factory JSON doc from Azure Table Storage (`UniteBehaviours`, PartitionKey='_factory')."""
    account = azure_blob_account()
    token = _azure_table_token()
    if not account or not token:
        return False, None
    status, row = _azure_table_request("GET", account, "UniteBehaviours", "_factory", row_key, token)
    if status == 404:
        return True, None
    if status == 200 and isinstance(row, dict):
        raw = row.get("Json")
        if isinstance(raw, str) and raw.strip():
            try:
                parsed = json.loads(raw)
                return True, parsed if isinstance(parsed, dict) else None
            except ValueError:
                return True, None
        return True, None
    return False, None


def _azure_table_put_factory_doc(row_key: str, data: dict) -> bool:
    """Upsert a shared factory JSON doc into Azure Table Storage (`UniteBehaviours`, PartitionKey='_factory')."""
    account = azure_blob_account()
    token = _azure_table_token()
    if not account or not token:
        return False
    body = {
        "PartitionKey": "_factory",
        "RowKey": row_key,
        "Json": json.dumps(data, indent=2),
        "UpdatedAt": iso(now_utc()),
    }
    status, _ = _azure_table_request("PUT", account, "UniteBehaviours", "_factory", row_key, token, body=body)
    return 200 <= status < 300


def _azure_download_factory_doc(row_key: str, blob_name: str) -> tuple[bool, dict | None]:
    """Read shared factory doc from Azure Table Storage first, falling back to Blob mirror."""
    t_ok, t_doc = _azure_table_get_factory_doc(row_key)
    if t_ok and t_doc is not None:
        return True, t_doc
    b_ok, b_doc = _azure_download_json(blob_name)
    if b_ok and b_doc is not None:
        if t_ok:
            _azure_table_put_factory_doc(row_key, b_doc)
        return True, b_doc
    return (t_ok or b_ok), None


def _azure_upload_factory_doc(row_key: str, blob_name: str, local_path: Path) -> bool:
    """Write shared factory doc to Azure Table Storage (authoritative) and mirror to Blob."""
    table_ok = False
    try:
        data = json.loads(local_path.read_text(encoding="utf-8"))
        if isinstance(data, dict):
            table_ok = _azure_table_put_factory_doc(row_key, data)
    except (OSError, ValueError):
        pass
    blob_ok = _azure_upload_file(blob_name, local_path)
    return table_ok or blob_ok


def sync_attempt_resets_from_azure(state: State) -> int:
    """Pull shared (creature, skill) attempt reset timestamps from Azure Table Storage (`_factory/attempt_resets`)."""
    ok, remote = _azure_download_factory_doc("attempt_resets", "_factory/attempt_resets.json")
    if not ok or not isinstance(remote, dict):
        return 0
    src = remote.get("resets") if isinstance(remote.get("resets"), dict) else remote
    local_map = state.data.setdefault("attempt_resets_at", {})
    updated = 0
    for key, val in src.items():
        if key == "updated_at" or not isinstance(val, str):
            continue
        r_ts = _parse_utc_ts(val)
        l_ts = _parse_utc_ts(local_map.get(key))
        if r_ts > l_ts:
            local_map[key] = val
            updated += 1
    return updated


def sync_controls_with_azure(controls_path: Path = CONTROLS) -> bool:
    """Bidirectionally merge local controls.json with Azure Table Storage (`_factory/controls`, mirrored to Blob)."""
    ok, remote = _azure_download_factory_doc("controls", "_factory/controls.json")
    if not ok:
        return False
    local_exists = controls_path.is_file()
    try:
        raw_local = json.loads(controls_path.read_text(encoding="utf-8")) if local_exists else {}
        local_data = raw_local if isinstance(raw_local, dict) else {}
    except (OSError, ValueError):
        local_data = {}
    if remote is None:
        return _azure_upload_factory_doc("controls", "_factory/controls.json", controls_path) if local_exists else True
    merged = merge_controls(local_data, remote)
    if merged != local_data:
        _write_json_atomic(controls_path, merged)
    if merged != remote:
        return _azure_upload_factory_doc("controls", "_factory/controls.json", controls_path)
    return True


def sync_priorities_with_azure(priorities_path: Path = PRIORITIES) -> bool:
    """Sync local priorities.json with Azure Table Storage (`_factory/priorities`, mirrored to Blob) by updated_at."""
    ok, remote = _azure_download_factory_doc("priorities", "_factory/priorities.json")
    if not ok:
        return False
    local_exists = priorities_path.is_file()
    try:
        raw_local = json.loads(priorities_path.read_text(encoding="utf-8")) if local_exists else None
        local_data = raw_local if isinstance(raw_local, dict) else None
    except (OSError, ValueError):
        local_data = None
    local_ts = _parse_utc_ts(local_data.get("updated_at")) if local_data else _MIN_UTC
    remote_ts = _parse_utc_ts(remote.get("updated_at")) if remote else _MIN_UTC
    if remote is not None and remote_ts > local_ts:
        order = remote.get("order")
        if not isinstance(order, list) or len(order) == 0:
            priorities_path.unlink(missing_ok=True)
        else:
            _write_json_atomic(priorities_path, remote)
        return True
    if local_exists and local_data is not None and (remote is None or local_ts > remote_ts):
        return _azure_upload_factory_doc("priorities", "_factory/priorities.json", priorities_path)
    return True


def sync_requests_from_azure(charter_path: Path = CHARTER) -> int:
    """Import cloud-submitted requests from Azure Table Storage (`_factory/requests`) into unite_factory.json."""
    ok, remote = _azure_download_factory_doc("requests", "_factory/requests.json")
    if not ok or not isinstance(remote, dict) or not charter_path.is_file():
        return 0
    cloud_reqs = remote.get("requests") if isinstance(remote.get("requests"), list) else []
    deleted_ids = {
        str(x).lower() for x in (remote.get("deleted") or []) if isinstance(x, str) and x.strip()
    }
    if not cloud_reqs and not deleted_ids:
        return 0
    try:
        charter = json.loads(charter_path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return 0
    if not isinstance(charter, dict):
        return 0
    reqs = charter.get("requests")
    if not isinstance(reqs, list):
        reqs = []
    changed = False
    if deleted_ids:
        kept = [
            r for r in reqs
            if not (isinstance(r, dict) and str(r.get("id") or "").lower() in deleted_ids)
        ]
        if len(kept) != len(reqs):
            reqs = kept
            changed = True
    seen = {r.get("id") for r in reqs if isinstance(r, dict) and isinstance(r.get("id"), str)}
    added = 0
    for entry in cloud_reqs:
        if not isinstance(entry, dict):
            continue
        rid = entry.get("id")
        if not isinstance(rid, str) or not rid or rid in seen or rid.lower() in deleted_ids:
            continue
        reqs.append(dict(entry))
        seen.add(rid)
        added += 1
        changed = True
    if changed:
        charter["requests"] = reqs
        _write_json_atomic(charter_path, charter)
    return added


def stop_colab_runs_if_paused(controls_path: Path = CONTROLS, runs_root: Path = CLOUD_RUNS) -> int:
    """Stop active Colab runs that started at or before paused_at when Process queue is turned off from the site."""
    try:
        data = json.loads(controls_path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return 0
    if not isinstance(data, dict) or data.get("paused") is not True:
        return 0
    paused_at = parse_iso(data.get("paused_at"))
    if paused_at is None or not runs_root.is_dir():
        return 0
    paused_utc = _as_utc(paused_at)
    stopped = 0
    for status_path in sorted(runs_root.glob("*/colab_status.json")):
        try:
            st = json.loads(status_path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        if not isinstance(st, dict) or st.get("status") != "running":
            continue
        run_id = st.get("run_id") or status_path.parent.name
        started = parse_iso(st.get("started_at")) or run_started(run_id)
        if started is None:
            continue
        started_utc = _as_utc(started)
        if started_utc > paused_utc:
            continue
        try:
            COLAB.stop_run(run_id)
        except Exception:  # noqa: BLE001
            pass
        st.update(
            {
                "status": "finished",
                "ended_at": iso(now_utc()),
                "last_line": "Stopped: Process queue turned off on the website",
            }
        )
        _write_json_atomic(status_path, st)
        stopped += 1
    return stopped


def sync_status_to_azure(status_path: Path) -> bool:
    """Best-effort upload of status.json to Azure Blob Storage (unite-runs/_factory/status.json) for the hosted site."""
    return _azure_upload_file("_factory/status.json", status_path)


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
        if needs_colab(item, charter):
            warp_flags = COLAB.warp_flags_from_plan(
                plan["flags"], warp_iters=plan["warp_iters"], remote_seed=plan["seed"]
            )
            command = "Colab GPU: unite_train.py " + " ".join(warp_flags)
        else:
            command = job_for(item, plan, charter)["command"]
        print(f"next: {item['title']} ({plan['hours']:g} h)\n  {command}")
    return 0


def cycle_minutes(charter: dict) -> int:
    """How often the scheduled task runs a cycle (the charter's cycle_minutes; 5 to 1440, default 15)."""
    try:
        return min(1440, max(5, int(charter.get("cycle_minutes", 15))))
    except (TypeError, ValueError):
        return 15


def _console_python() -> str:
    """Console python.exe beside sys.executable (for FactoryCheckRunner's redirected stdio when task runs pythonw)."""
    py = Path(sys.executable)
    if py.name.lower() == "pythonw.exe":
        console = py.with_name("python.exe")
        if console.is_file():
            return str(console)
    return str(py)


def _windowless_python() -> str:
    """Windowless pythonw.exe on Windows so Task Scheduler never pops up a console window every cycle."""
    py = Path(sys.executable)
    if os.name == "nt":
        pyw = py.with_name("pythonw.exe")
        if pyw.is_file():
            return str(pyw)
    return str(py)


def register(args) -> int:
    minutes = cycle_minutes(load_charter())
    py = _windowless_python()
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
