"""Train a UNITE brain until it is portable, then publish it and have the consuming apps accept it.

    python scripts/global/unite_pipeline.py list
    python scripts/global/unite_pipeline.py run r1_stand [--run r1_stand_v2] [--max-iters 4000] [--no-publish]
                                                [--no-accept] [--cool-temp 80] [--dry-run]
    python scripts/global/unite_pipeline.py status [<run>]

The job (scripts/global/unite_pipelines.json) names the trainer: for UNITE that is unite/tools/unite_train.py in
this repo (RULES.md, AGENTS.md: UNITE trains only here); "repo": "PoPunkouterSoftware" means this checkout. The driver
runs it with the job's Python, in chunks: train a chunk (the trainer itself exports, runs the certified 10-corner eval
and writes the sidecar at the end of every invocation), read eval.json and the sidecar, keep the best chunk under
<out>/chunks/it<N>/, then resume for the next chunk. A job's "iters_mode" says what --iters means: "target" (default,
the cumulative iteration to train to, resumed with the bare "resume_flag") or "chunk" (this chunk's length, resumed
with "resume" args such as ["--resume-from", "{out}/latest.pt"], a warm start from the previous chunk's export).
It stops on the first of:

  * portable   - the sidecar says ready: true (v4: it passed the gate of its scope: all 10 corners at release tier
                 for a portable brain, R41; every corner of its posture for a posture skill, R50). A v3 sidecar says
                 portable / posture_portable instead;
  * plateau    - `patience` chunks in a row did not beat the best corner count / total falls;
  * budget     - max_iters reached.

On `portable` it publishes the best chunk to the shared brain store (unite/tools/brains.py publish, R44), writes
the plain-language run report (unite/tools/run_report.py, R45), and runs each consumer's own acceptance script
(<Consumer>/Scripts/accept_brain.ps1 -Brain <onnx>, which must print one JSON line {"accepted": bool, ...}).
Before each GPU chunk it waits for the GPU to cool below --cool-temp (laptop GPUs throttle hard when hot).

Status lives in scripts/global/.local/unite_pipeline/<run>/status.json (read by the site crawler and `status`); a UNITE
run also records itself on the local site's training page (site_runs.py: at the start, after every chunk and at the
end; best effort, it trains the same when the site is down); the
end of a pipeline raises a Windows notification, and, when PO_NTFY_TOPIC is set, an ntfy.sh push. This driver only
runs commands from the job file, never from a page, and writes into another repo only through that repo's trainer.
Python standard library only.
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
import os
import shutil
import subprocess
import sys
import time
import urllib.request
from pathlib import Path

import site_runs

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]  # PoPunkouterSoftware
WORKSPACE = Path(os.environ.get("CODEMATT_ROOT", REPO.parent)).resolve()
JOBS = HERE / "unite_pipelines.json"
STATE = HERE / ".local" / "unite_pipeline"
UNITE_TOOLS = REPO / "unite" / "tools"

DRY = False


def now() -> str:
    return dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds")


def load_jobs() -> dict[str, dict]:
    return {j["id"]: j for j in json.loads(JOBS.read_text(encoding="utf-8"))["jobs"]}


# --------------------------------------------------------------------------- eval reading


def is_portable(sc: dict) -> bool:
    """The stop condition: the sidecar is `ready` (UNITE v4: it passes the gate of its scope). A v3 sidecar has no
    `ready`: portable (R41), or posture_portable for a posture brain."""
    if "ready" in sc:
        return bool(sc["ready"])
    return bool(sc.get("portable") or (sc.get("posture") and sc.get("posture_portable")))


def score(eval_res: dict) -> tuple[int, float]:
    """(corners passed, total falls/min) - higher passed, then fewer falls, is better. An app brain (UNITE v3.3, R53:
    its corners carry an "app" block) is never portable and an idle robot passes every corner, so it is scored on its
    task instead: (clean bounces/min summed over the corners, falls + objects lost per min summed)."""
    corners = [c for c in eval_res.values() if isinstance(c, dict)]
    falls = sum(float(c.get("falls_per_min", 0.0)) for c in corners)
    if corners and all(isinstance(c.get("app"), dict) for c in corners):
        clean = sum(float(c["app"].get("clean_bounces_per_min", 0.0)) for c in corners)
        lost = sum(float(c["app"].get("ball_lost_per_min", 0.0)) for c in corners)
        return int(round(clean)), round(falls + lost, 4)
    passed = sum(1 for c in corners if c.get("pass"))
    return passed, round(falls, 4)


def better(a: tuple[int, float] | None, b: tuple[int, float] | None) -> bool:
    """True when score a beats score b."""
    if b is None:
        return a is not None
    if a is None:
        return False
    return a[0] > b[0] or (a[0] == b[0] and a[1] < b[1] - 1e-9)


def last_iter(csv_path: Path) -> int:
    """The iteration in the last row of a trainer's train_log.csv (first column), or 0."""
    try:
        rows = [ln for ln in csv_path.read_text(encoding="utf-8").splitlines() if ln.strip()]
        return int(rows[-1].split(",")[0]) if len(rows) > 1 else 0
    except (OSError, ValueError):
        return 0


def read_json(path: Path) -> dict | None:
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None


# --------------------------------------------------------------------------- status / alerts


class Status:
    def __init__(self, job: dict, run: str):
        self.path = STATE / run / "status.json"
        self.data = read_json(self.path) or {
            "job": job["id"],
            "run": run,
            "creature": job["creature"],
            "skill": job["skill"],
            "repo": job["repo"],
            "started": now(),
            "state": "starting",
            "iter": 0,
            "chunks": [],
            "best": None,
        }

    def save(self, **changes) -> None:
        self.data.update(changes)
        self.data["updated"] = now()
        if DRY:
            return
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self.path.write_text(json.dumps(self.data, indent=1) + "\n", encoding="utf-8")


def notify(title: str, text: str) -> None:
    print(f"[notify] {title}: {text}", flush=True)
    if DRY:
        return
    topic = os.environ.get("PO_NTFY_TOPIC", "").strip()
    if topic:
        try:
            req = urllib.request.Request(
                f"https://ntfy.sh/{topic}", data=text.encode("utf-8"), headers={"Title": title}, method="POST"
            )
            urllib.request.urlopen(req, timeout=15).close()
        except OSError as exc:
            print(f"[notify] ntfy failed: {exc}", flush=True)
    if os.name == "nt":
        ps = (
            "[Windows.UI.Notifications.ToastNotificationManager,Windows.UI.Notifications,ContentType=WindowsRuntime]"
            "|Out-Null;$t=[Windows.UI.Notifications.ToastNotificationManager]::GetTemplateContent(1);"
            "$x=$t.GetElementsByTagName('text');$x.Item(0).AppendChild($t.CreateTextNode($env:PO_T))|Out-Null;"
            "$x.Item(1).AppendChild($t.CreateTextNode($env:PO_B))|Out-Null;"
            "[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('UNITE pipeline')"
            ".Show([Windows.UI.Notifications.ToastNotification]::new($t))"
        )
        env = {**os.environ, "PO_T": title[:100], "PO_B": text[:250]}
        subprocess.run(["powershell", "-NoProfile", "-Command", ps], env=env, capture_output=True, timeout=30)


# --------------------------------------------------------------------------- GPU heat


def gpu_temp() -> float | None:
    try:
        out = subprocess.run(
            ["nvidia-smi", "--query-gpu=temperature.gpu", "--format=csv,noheader,nounits"],
            capture_output=True,
            text=True,
            timeout=20,
        )
        return float(out.stdout.strip().splitlines()[0])
    except (OSError, ValueError, IndexError, subprocess.SubprocessError):
        return None


def wait_cool(limit: float, max_wait_s: int = 1200) -> None:
    t0 = time.time()
    while True:
        temp = gpu_temp()
        if temp is None or temp < limit or DRY:
            return
        if time.time() - t0 > max_wait_s:
            print(f"[heat] still {temp:.0f} C after {max_wait_s // 60} min; starting anyway", flush=True)
            return
        print(f"[heat] GPU {temp:.0f} C >= {limit:.0f} C; waiting", flush=True)
        time.sleep(30)


# --------------------------------------------------------------------------- the pipeline


def run_cmd(argv: list[str], cwd: Path, log: Path | None = None) -> int:
    print("  $ " + " ".join(str(a) for a in argv), flush=True)
    if DRY:
        return 0
    if log is None:
        return subprocess.run([str(a) for a in argv], cwd=cwd).returncode
    log.parent.mkdir(parents=True, exist_ok=True)
    with open(log, "a", encoding="utf-8", errors="replace") as fh:
        proc = subprocess.Popen(
            [str(a) for a in argv],
            cwd=cwd,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            encoding="utf-8",
            errors="replace",
        )
        for line in proc.stdout:
            fh.write(line)
            fh.flush()
            if line.startswith(("it ", "  ")) or "PASS" in line or "FAIL" in line or "sidecar" in line:
                sys.stdout.write(line)
                sys.stdout.flush()
        return proc.wait()


def unite_version(repo: Path) -> str | None:
    """The UNITE MAJOR.MINOR of the trainer this job runs (RULES.md R46, CONTRACT_MAJOR / CONTRACT_MINOR in
    unite/tools/pocontract_lib.py; read as text, the lib pulls in MuJoCo)."""
    import re

    lib = repo / "unite" / "tools" / "pocontract_lib.py"
    text = lib.read_text(encoding="utf-8") if lib.exists() else ""
    major = re.search(r"^CONTRACT_MAJOR\s*=\s*(\d+)", text, re.M)
    minor = re.search(r"^CONTRACT_MINOR\s*=\s*(\d+)", text, re.M)
    return f"v{major.group(1)}.{minor.group(1) if minor else 0}" if major else None


def snapshot(out: Path, files: dict, it: int) -> Path:
    dest = out / "chunks" / f"it{it}"
    if not DRY:
        dest.mkdir(parents=True, exist_ok=True)
        # train_log.csv travels with the brain (UNITE R10/R39); the trainer rewrites it each chunk, so keep this one's
        for name in [*files.values(), "train_log.csv"]:
            if (out / name).exists():
                shutil.copy2(out / name, dest / name)
    return dest


def restore_best(out: Path, files: dict, best_dir: Path) -> None:
    """A run that stops without passing (plateau, budget, stopped): its result is the best round, not the last one, so
    the best chunk's brain, card, eval and log go back to the run folder the site reads. latest.pt stays the last
    round's:
    Continue goes on from where training actually stopped."""
    if DRY or not best_dir.is_dir():
        return
    for name in [*files.values(), "train_log.csv"]:
        if (best_dir / name).exists():
            shutil.copy2(best_dir / name, out / name)


def repo_dir(job: dict) -> Path:
    """The job's repo: this checkout for PoPunkouterSoftware (whatever its folder is called), else a sibling."""
    return REPO if job["repo"] == "PoPunkouterSoftware" else WORKSPACE / job["repo"]


def require_warm_start(argv: list, cwd: Path) -> None:
    """Fail loudly when a first-chunk `--resume-from <file>` names a checkpoint that is not there (owner,
    2026-12-11): a job that was meant to fine-tune a brain must never quietly train a new one instead."""
    for i, tok in enumerate(argv):
        if str(tok) == "--resume-from" and i + 1 < len(argv) and not (cwd / str(argv[i + 1])).is_file():
            raise SystemExit(
                f"[warm start] checkpoint {argv[i + 1]} does not exist (looked in {cwd}). This job "
                "fine-tunes an existing brain: fetch its checkpoint (tools/brains.py fetch "
                "--with-checkpoint) or remove --resume-from from the job to train a new brain."
            )


def train_argv(job: dict, py: Path | list[str], run: str, it: int, target: int, cwd: Path | None = None) -> list:
    """The trainer command for the chunk from iteration `it` to `target`."""
    out_rel = job["out"].format(run=run)
    chunk = job.get("iters_mode", "target") == "chunk"
    prefix = list(py) if isinstance(py, (list, tuple)) else [py]
    argv = [*prefix, *job["train"], job["out_flag"], out_rel, job["iters_flag"], str(target - it if chunk else target)]
    if it == 0 and cwd is not None:
        require_warm_start(argv, cwd)
    if it > 0:
        if "resume" in job:
            # Drop any chunk-0 init flags (--resume-from, --continue-from, --base-policy, --residual-scale, --wm-load)
            # so later chunks resume from {out}/latest.pt (and carry forward {out}/world_model.pt when --wm-shac is on).
            cleaned = []
            skip_next = False
            has_wm_shac = "--wm-shac" in [str(t) for t in argv]
            for tok in argv:
                if skip_next:
                    skip_next = False
                    continue
                if str(tok) in ("--resume-from", "--continue-from", "--base-policy", "--residual-scale", "--wm-load"):
                    skip_next = True
                    continue
                cleaned.append(tok)
            argv = cleaned + [str(x).format(out=out_rel, run=run) for x in job["resume"]]
            if has_wm_shac:
                argv += ["--wm-load", f"{out_rel}/world_model.pt"]
        else:
            argv.append(job["resume_flag"])
    return argv


def tell_site(job: dict, run: str, state: str, st: Status, iters: int | None = None) -> None:
    """One record of training: the local site lists this run on /global/training (Step 4, then Step 5). Only for UNITE
    runs in this repo's laptop run folder, the one the site reads; never blocks or fails the run. `iters` is the
    coming chunk's --iters: each chunk's train_log counts from 1, so Step 4's percent is of the chunk."""
    if DRY or job["repo"] != "PoPunkouterSoftware" or not job["out"].startswith("unite/behaviour_runs/"):
        return
    site_runs.register_run(
        run,
        "laptop",
        job["creature"],
        job["skill"],
        state,
        started=st.data.get("started"),
        source="unite_pipeline.py",
        iters=iters,
    )


def chunk_iters(job: dict, it: int, max_iters: int) -> int:
    """The length of the chunk that starts at iteration `it` (the trainer's --iters in chunk mode)."""
    return max(0, min(max_iters, it + (job["first_iters"] if it == 0 else job["chunk_iters"])) - it)


def dynamic_job(
    creature: str,
    skill: str,
    device: str = "gpu",
    resume_from: str | None = None,
    base_policy: str | None = None,
    residual_scale: float | None = None,
    wm_shac: bool = False,
    wm_horizon: int | None = None,
    wm_branches: int | None = None,
    wm_coef: float | None = None,
    wm_steps: int | None = None,
    wm_load: str | None = None,
    curriculum: str | None = None,
    skill_spec: str | None = None,
    first_iters: int | None = None,
    chunk_iters_n: int | None = None,
    max_iters: int | None = None,
    patience: int = 3,
    consumers: list[str] | None = None,
    python_override: str | None = None,
) -> dict:
    """Build a chunked UNITE job on the fly for any UNITE creature and any skill."""
    gpu = device == "gpu"
    postures = read_json(REPO / "unite" / "postures.json") or {}
    posture = ((postures.get("skills") or {}).get(skill) or {}).get("posture")
    is_posture = bool(posture and posture != "standing")
    eff_curriculum = curriculum or ("full" if is_posture else None)
    train = ["-u", "unite/tools/unite_train.py", "--creature", creature, "--skill", skill, "--app", "UNITE"]
    if gpu:
        train += ["--backend", "warp"]
    else:
        train += ["--cpu", "--workers", "8"]
    if base_policy:
        train += ["--base-policy", base_policy]
        if residual_scale is not None:
            train += ["--residual-scale", str(residual_scale)]
    elif resume_from:
        train += ["--resume-from", resume_from]
    if wm_shac or wm_load:
        train += ["--wm-shac"]
        if wm_horizon is not None:
            train += ["--wm-horizon", str(wm_horizon)]
        if wm_branches is not None:
            train += ["--wm-branches", str(wm_branches)]
        if wm_coef is not None:
            train += ["--wm-coef", str(wm_coef)]
        if wm_steps is not None:
            train += ["--wm-steps", str(wm_steps)]
        if wm_load:
            train += ["--wm-load", wm_load]
    if eff_curriculum:
        train += ["--curriculum", eff_curriculum]
    if is_posture:
        train += ["--reference-warmup", "150", "--init-std", "0.2"]  # the same for every posture job (CHANGELOG v3.2)
    if skill_spec:
        train += ["--skill-spec", skill_spec]

    local_venv = REPO / "scripts" / "global" / ".local" / "envs" / "robottrain" / "Scripts" / "python.exe"
    if python_override:
        py_spec: str | list[str] = python_override
    elif local_venv.is_file():
        py_spec = "scripts/global/.local/envs/robottrain/Scripts/python.exe"
    else:
        pins = json.loads((REPO / "unite" / "python-pins.json").read_text(encoding="utf-8"))["packages"]
        torch_pin = f"{pins['torch']}+{pins['torch-cuda-tag']}" if gpu else pins["torch"]
        names = (
            ("mujoco", "mujoco-warp", "warp-lang", "numpy", "onnx", "onnxruntime")
            if gpu
            else ("mujoco", "numpy", "onnx", "onnxruntime")
        )
        pkgs = [*[f"{n}=={pins[n]}" for n in names], f"torch=={torch_pin}"]
        uv_cmd = ["uv", "run", "--no-project", "--python", "3.12"]
        for p in pkgs:
            uv_cmd += ["--with", p]
        if gpu:
            uv_cmd += [
                "--extra-index-url",
                "https://download.pytorch.org/whl/cu130",
                "--index-strategy",
                "unsafe-best-match",
            ]
        uv_cmd.append("python")
        py_spec = uv_cmd

    return {
        "id": f"{creature}_{skill}",
        "label": f"Dynamic UNITE pipeline: {creature} {skill} ({device})",
        "creature": creature,
        "skill": skill,
        "repo": "PoPunkouterSoftware",
        "cwd": ".",
        "python": py_spec,
        "train": train,
        "out_flag": "--out",
        "iters_flag": "--iters",
        "iters_mode": "chunk",
        "resume": ["--resume-from", "{out}/latest.pt", "--curriculum", "full"],
        "out": "unite/behaviour_runs/{run}",
        "first_iters": first_iters or (300 if (gpu and is_posture) else (500 if gpu else 1000)),
        "chunk_iters": chunk_iters_n or (300 if (gpu and is_posture) else (500 if gpu else 1000)),
        "max_iters": max_iters or (1500 if (gpu and is_posture) else (3000 if gpu else 4000)),
        "patience": patience,
        "device": device,
        "app": "UNITE",
        "files": {"onnx": "policy.onnx", "sidecar": "policy.json", "card": "policy.training.json", "eval": "eval.json"},
        "consumers": list(consumers or []),
    }


def pipeline(job: dict, run: str, a) -> int:
    repo = repo_dir(job)
    cwd = repo / job.get("cwd", ".")
    out = repo / job["out"].format(run=run)
    files = job["files"]
    py_cfg = job["python"]
    py = list(py_cfg) if isinstance(py_cfg, list) else (Path(py_cfg) if Path(py_cfg).is_absolute() else repo / py_cfg)
    max_iters = a.max_iters or job["max_iters"]
    st = Status(job, run)
    log = STATE / run / "train.log"
    version = unite_version(repo)
    print(
        f"UNITE pipeline {job['id']} run {run}: {job['repo']} -> {out} (max {max_iters} iters, UNITE {version})",
        flush=True,
    )

    it = int(st.data.get("iter") or 0)
    best = st.data.get("best")
    best_score = tuple(best["score"]) if best else None
    stale = int(st.data.get("stale") or 0)
    if it == 0 and (last := last_iter(out / "train_log.csv")):
        # A run this driver did not start (trained by hand): continue it with --resume, and let its current
        # export be the first best.
        it = last
        ev0 = read_json(out / files["eval"])
        if ev0 and best is None:
            best_score = score(ev0)
            sc0 = read_json(out / files["sidecar"]) or {}
            best = {
                "iter": it,
                "score": list(best_score),
                "dir": str(snapshot(out, files, it)),
                "portable": is_portable(sc0),
            }
        print(f"continuing the existing run at iteration {it} (best {best_score})", flush=True)
        st.save(iter=it, best=best)
    # the limits, so the site can say "round 2 of up to 6" and why it stopped (Step 3 "Train until it passes")
    st.save(
        max_iters=max_iters, first_iters=job["first_iters"], chunk_iters=job["chunk_iters"], patience=job["patience"]
    )
    tell_site(job, run, "running", st, chunk_iters(job, it, max_iters))
    verdict = None
    while verdict is None:
        if (out / "STOP").exists():
            verdict = "stopped"
            tell_site(job, run, "stopped", st)
            break
        target = min(max_iters, it + (job["first_iters"] if it == 0 else job["chunk_iters"]))
        if job.get("device") == "gpu":
            wait_cool(a.cool_temp)
        st.save(state="training", target=target)
        rc = run_cmd(train_argv(job, py, run, it, target, cwd), cwd, log)
        if rc != 0:
            st.save(state="failed", error=f"trainer exited {rc} at chunk to {target}")
            notify(f"UNITE {run} failed", f"trainer exited {rc}; log {log}")
            tell_site(job, run, "failed", st)
            return 1
        it = target
        ev = read_json(out / files["eval"]) or {}
        sc = read_json(out / files["sidecar"]) or {}
        # every new brain is trained with the current UNITE (owner, 2026-12-03: "all new training from this point on
        # uses v3.1"): a chunk whose brain says otherwise ran stale tools and does not count
        if sc and version and sc.get("unite_version") != version:
            st.save(state="failed", error=f"brain says UNITE {sc.get('unite_version')}, the tools are {version}")
            notify(f"UNITE {run} failed", f"the brain is not UNITE {version} (stale trainer?); log {log}")
            print(f"[version] FAIL: brain unite_version={sc.get('unite_version')!r}, expected {version}", flush=True)
            tell_site(job, run, "failed", st)
            return 1
        s = score(ev) if ev else None
        dest = snapshot(out, files, it)
        chunk = {
            "iter": it,
            "score": list(s) if s else None,
            "portable": is_portable(sc),
            "tier": sc.get("tier"),
            "failed": [k for k, c in ev.items() if isinstance(c, dict) and not c.get("pass")],
            "at": now(),
        }
        st.data["chunks"].append(chunk)
        if better(s, best_score):
            best_score, stale = s, 0
            best = {"iter": it, "score": list(s), "dir": str(dest), "portable": chunk["portable"]}
        else:
            stale += 1
        app_run = bool(ev) and all(isinstance(c, dict) and isinstance(c.get("app"), dict) for c in ev.values())
        what = (
            f"{s[0] if s else '?'} clean bounces/min over {len(ev)} corners, falls+lost {s[1] if s else '?'}/min"
            if app_run
            else f"{s[0] if s else '?'}/{len(ev) or 10} corners, falls {s[1] if s else '?'}/min total"
        )
        print(
            f"[chunk] iter {it}: {what}, portable={chunk['portable']}  best=it{best['iter'] if best else '-'}",
            flush=True,
        )
        st.save(iter=it, best=best, stale=stale)
        if (out / "STOP").exists():
            verdict = "stopped"
            tell_site(job, run, "stopped", st)
        elif chunk["portable"] or stale >= job["patience"] or it >= max_iters:
            tell_site(job, run, "finished", st)
        else:
            tell_site(job, run, "running", st, chunk_iters(job, it, max_iters))
        if verdict is not None:
            pass
        elif chunk["portable"]:
            verdict = "portable"
        elif stale >= job["patience"]:
            verdict = "plateau"
        elif it >= max_iters:
            verdict = "budget"

    if verdict != "portable" and best and best["iter"] != it:
        restore_best(out, files, Path(best["dir"]))
        print(
            f"[best] the run folder now holds round it{best['iter']}'s brain (the best), not the last round's",
            flush=True,
        )
    st.save(state=verdict, finished=now())
    if verdict != "portable":
        notify(
            f"UNITE {run}: {verdict}",
            f"best {best_score[0] if best_score else 0}/10 corners at iter "
            f"{best['iter'] if best else '-'}; not portable",
        )
        return 3

    best_dir = Path(best["dir"])
    onnx = best_dir / files["onnx"]
    if not a.no_publish:
        rc = run_cmd(
            [
                sys.executable,
                UNITE_TOOLS / "brains.py",
                "publish",
                onnx,
                "--app",
                job["app"],
                "--name",
                run,
                "--note",
                f"{job['label']} (unite_pipeline, iter {best['iter']})",
            ],
            REPO,
        )
        st.save(published=rc == 0)
        run_cmd([sys.executable, UNITE_TOOLS / "run_report.py", best_dir / files["card"]], REPO)
    accept = {}
    if not a.no_accept:
        for consumer in job.get("consumers", []):
            script = WORKSPACE / consumer / "Scripts" / "accept_brain.ps1"
            if not script.exists():
                accept[consumer] = {"accepted": None, "why": "no Scripts/accept_brain.ps1 in that repo yet"}
                continue
            # Windows PowerShell must not inherit PowerShell 7's PSModulePath (this driver started from a pwsh
            # terminal): with it, built-in cmdlets such as Get-FileHash are "not recognized" and the script dies
            # with no verdict (r1_gantry_hold_q1206 and r1_air_step_q1206, 2026-12-06).
            ps_env = {k: v for k, v in os.environ.items() if k.upper() != "PSMODULEPATH"}
            res = (
                subprocess.run(
                    [
                        "powershell",
                        "-NoProfile",
                        "-ExecutionPolicy",
                        "Bypass",
                        "-File",
                        str(script),
                        "-Brain",
                        str(onnx),
                    ],
                    cwd=WORKSPACE / consumer,
                    capture_output=True,
                    text=True,
                    encoding="utf-8",
                    errors="replace",
                    env=ps_env,
                )
                if not DRY
                else None
            )
            line = next((ln for ln in reversed((res.stdout if res else "").splitlines()) if ln.startswith("{")), "")
            exit_code = res.returncode if res else "-"
            accept[consumer] = read_json_text(line) or {"accepted": False, "why": f"no verdict (exit {exit_code})"}
        st.save(acceptance=accept)
    notify(
        f"UNITE {run}: portable",
        f"{best_score[0]}/10 corners at iter {best['iter']}; "
        + ", ".join(f"{k} {'accepted' if v.get('accepted') else 'NOT accepted'}" for k, v in accept.items()),
    )
    return 0


def read_json_text(text: str) -> dict | None:
    try:
        return json.loads(text)
    except ValueError:
        return None


def cmd_status(run: str | None) -> int:
    paths = [STATE / run / "status.json"] if run else sorted(STATE.glob("*/status.json"))
    for p in paths:
        s = read_json(p)
        if not s:
            continue
        b = s.get("best") or {}
        print(
            f"{s['run']:<28} {s['state']:<9} iter {s.get('iter', 0):>5}  best "
            f"{(b.get('score') or ['-'])[0]}/10 at it{b.get('iter', '-')}  updated {s.get('updated', '-')}"
        )
    return 0


def main(argv=None) -> int:
    global DRY
    ap = argparse.ArgumentParser(prog="unite_pipeline.py", description=__doc__.split("\n\n")[0])
    ap.add_argument("--dry-run", action="store_true", help="print the commands, run nothing")
    sub = ap.add_subparsers(dest="cmd", required=True)
    sub.add_parser("list")
    r = sub.add_parser("run")
    r.add_argument("job", nargs="?", help="job id from unite_pipelines.json (omit when passing --creature and --skill)")
    r.add_argument("--creature", help="dynamic run: a UNITE creature id")
    r.add_argument("--skill", help="dynamic run: built-in or plugin skill id")
    r.add_argument("--device", choices=["gpu", "cpu"], default="gpu", help="dynamic run device (default gpu)")
    r.add_argument("--resume-from", help="dynamic run: initial checkpoint (.pt) for warm-start / cross-model transfer")
    r.add_argument("--base-policy", help="dynamic run: CURRY frozen-base checkpoint (.pt) for residual training")
    r.add_argument("--residual-scale", type=float, help="dynamic run: CURRY residual action scale (default 1.0)")
    r.add_argument(
        "--wm-shac", action="store_true", help="dynamic run: enable SuperMimic differentiable world-model SHAC"
    )
    r.add_argument("--wm-horizon", type=int, help="dynamic run: --wm-shac imagined rollout horizon H")
    r.add_argument("--wm-branches", type=int, help="dynamic run: --wm-shac parallel imagined branches B")
    r.add_argument("--wm-coef", type=float, help="dynamic run: --wm-shac actor loss weight")
    r.add_argument("--wm-steps", type=int, help="dynamic run: --wm-shac world-model fit steps per iter")
    r.add_argument("--wm-load", help="dynamic run: preload shared creature world_model.pt")
    r.add_argument("--curriculum", choices=["staged", "full"], help="dynamic run: initial curriculum mode")
    r.add_argument("--skill-spec", help="dynamic run: path to dynamic skill_spec.json")
    r.add_argument("--first-iters", type=int, help="dynamic run: iterations in the first chunk")
    r.add_argument("--chunk-iters", type=int, help="dynamic run: iterations in each subsequent chunk")
    r.add_argument("--patience", type=int, default=3, help="dynamic run: stale chunks before plateau stop")
    r.add_argument("--consumers", nargs="*", help="dynamic run: consumer repos to run accept_brain.ps1 in")
    r.add_argument("--python", dest="python_override", help="dynamic run: explicit python executable")
    r.add_argument("--run", help="run name (default <job>_<yymmdd_hhmm>); an existing run continues")
    r.add_argument("--max-iters", type=int)
    r.add_argument("--cool-temp", type=float, default=80.0, help="wait for the GPU to cool below this (C)")
    r.add_argument("--no-publish", action="store_true")
    r.add_argument("--no-accept", action="store_true")
    s = sub.add_parser("status")
    s.add_argument("run", nargs="?")
    a = ap.parse_args(argv)
    DRY = a.dry_run
    jobs = load_jobs()
    if a.cmd == "list":
        for j in jobs.values():
            print(f"{j['id']:<12} {j['repo']:<14} {j['device']}  {j['label']}")
        return 0
    if a.cmd == "status":
        return cmd_status(a.run)
    if a.creature and a.skill:
        job = dynamic_job(
            a.creature,
            a.skill,
            device=a.device,
            resume_from=a.resume_from,
            base_policy=a.base_policy,
            residual_scale=a.residual_scale,
            wm_shac=a.wm_shac,
            wm_horizon=a.wm_horizon,
            wm_branches=a.wm_branches,
            wm_coef=a.wm_coef,
            wm_steps=a.wm_steps,
            wm_load=a.wm_load,
            curriculum=a.curriculum,
            skill_spec=a.skill_spec,
            first_iters=a.first_iters,
            chunk_iters_n=a.chunk_iters,
            max_iters=a.max_iters,
            patience=a.patience,
            consumers=a.consumers,
            python_override=a.python_override,
        )
        run = a.run or f"{job['id']}_{dt.datetime.now():%y%m%d_%H%M}"
        return pipeline(job, run, a)
    if not a.job or a.job not in jobs:
        print(
            f"unknown job {a.job!r}; known: {', '.join(jobs)} (or pass --creature <id> --skill <skill>)",
            file=sys.stderr,
        )
        return 2
    job = dict(jobs[a.job])
    job["train"] = list(job["train"])
    if a.base_policy:
        job["train"] += ["--base-policy", a.base_policy]
        if a.residual_scale is not None:
            job["train"] += ["--residual-scale", str(a.residual_scale)]
    if a.wm_shac or a.wm_load:
        if "--wm-shac" not in job["train"]:
            job["train"].append("--wm-shac")
        if a.wm_horizon is not None:
            job["train"] += ["--wm-horizon", str(a.wm_horizon)]
        if a.wm_branches is not None:
            job["train"] += ["--wm-branches", str(a.wm_branches)]
        if a.wm_coef is not None:
            job["train"] += ["--wm-coef", str(a.wm_coef)]
        if a.wm_steps is not None:
            job["train"] += ["--wm-steps", str(a.wm_steps)]
        if a.wm_load:
            job["train"] += ["--wm-load", a.wm_load]
    run = a.run or f"{a.job}_{dt.datetime.now():%y%m%d_%H%M}"
    return pipeline(job, run, a)


if __name__ == "__main__":
    sys.exit(main())
