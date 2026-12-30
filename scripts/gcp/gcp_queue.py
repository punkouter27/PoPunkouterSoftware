#!/usr/bin/env python3
"""Run Po trainings on a Google Cloud Spot VM (CPU or GPU) from this PC's working tree.

The Po games train locally through each repo's own queue runner. This is the same idea on a
rented VM: one Spot runner per device profile (`defaults.profiles` in cloud_jobs.json: cpu =
c2d-highcpu-8, gpu = g2-standard-8 with 1x L4) is created once, a repo's source tree (plus its
`extra_repos` paths) is shipped to it, the repo's own trainer command runs there unchanged, and
every artifact directory is rsynced to Cloud Storage while it trains. A Spot reclaim, the
max-run-duration stop or a killed ssh session therefore costs at most SYNC_SECONDS of work.
GPU jobs refuse to start while `defaults.gpu_enabled` is false (the project has no GPU quota).

The web app (/global/queue) launches the same jobs without this script: it creates one
self-deleting VM per run that clones the pushed repo from GitHub (GcpTrainingService).

    python scripts/gcp/gcp_queue.py doctor
    python scripts/gcp/gcp_queue.py quota
    python scripts/gcp/gcp_queue.py up
    python scripts/gcp/gcp_queue.py run --job bball_queue --hours 6 --wait
    python scripts/gcp/gcp_queue.py pull --job bball_queue --run-id <run> --into-repo
    python scripts/gcp/gcp_queue.py stop --run-id <run>
    python scripts/gcp/gcp_queue.py down

Every command takes --dry-run, which prints the gcloud/tar/ssh argv it would use and
touches nothing (no project or login is needed for it).

What "link" means (see cloud_jobs.json): each job names the repo, the source tree to
ship, the working directory, the setup command and the trainer command the repo already
uses locally. Nothing in the sibling repos is modified by shipping them; the only
repo-side requirement is the one the trainer already has locally (uv sync / a .venv).
The runbook is docs/gcp-training.md.
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import os
import pathlib
import re
import shlex
import shutil
import subprocess
import sys
import time

HERE = pathlib.Path(__file__).resolve().parent
ROOT = HERE.parents[2]  # the folder holding the sibling Po repos


def _load_site_runs():
    existing = sys.modules.get("site_runs")
    if existing is not None:
        return existing
    spec = importlib.util.spec_from_file_location("site_runs", HERE.parent / "global" / "site_runs.py")
    assert spec and spec.loader
    mod = importlib.util.module_from_spec(spec)
    sys.modules["site_runs"] = mod
    spec.loader.exec_module(mod)
    return mod


site_runs = _load_site_runs()  # scripts/global/site_runs.py without mutating sys.path

JOBS_FILE = HERE / "cloud_jobs.json"
VM_DIR = HERE / "vm"
RUNS_DIR = HERE / "runs"

DRY_RUN = False
_GCLOUD: str | None = None
_QUIET = 0


class Failed(RuntimeError):
    """A gcloud/tar/ssh step the user has to see; main() turns it into exit code 2."""


# --------------------------------------------------------------------------- process


def gcloud_exe() -> str:
    global _GCLOUD
    if _GCLOUD:
        return _GCLOUD
    for name in ("gcloud", "gcloud.cmd", "gcloud.exe"):
        found = shutil.which(name)
        if found:
            _GCLOUD = found
            return found
    local = pathlib.Path(os.environ.get("LOCALAPPDATA", "")) / "Google/Cloud SDK/google-cloud-sdk/bin/gcloud.cmd"
    _GCLOUD = str(local)
    return _GCLOUD


def emit(argv) -> None:
    if _QUIET:
        return
    print("  $ " + " ".join(shlex.quote(str(a)) for a in argv), flush=True)


def call(argv, check=True, capture=True, input_text=None):
    argv = [str(a) for a in argv]
    if DRY_RUN:
        emit(argv)
        return ""
    try:
        proc = subprocess.run(
            argv,
            capture_output=capture,
            text=True,
            encoding="utf-8",
            errors="replace",
            input=input_text,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0) if capture else 0,
        )
    except FileNotFoundError as exc:
        raise Failed(f"command not found: {argv[0]}") from exc
    if check and proc.returncode != 0:
        detail = ((proc.stderr or "") + (proc.stdout or "")).strip() if capture else ""
        raise Failed("command failed (" + str(proc.returncode) + "): " + " ".join(argv) + "\n" + detail)
    return (proc.stdout or "") if capture else ""


def gcloud(*args, **kwargs):
    return call([gcloud_exe(), *args], **kwargs)


def gcloud_value(*args, default=""):
    """A quiet probe: no dry-run echo, no exception."""
    global _QUIET
    _QUIET += 1
    try:
        return gcloud(*args).strip() or default
    except Failed:
        return default
    finally:
        _QUIET -= 1


def fmt_hours(hours) -> str:
    number = float(hours)
    return str(int(number)) if number == int(number) else str(number)


def sh_quote(value: str) -> str:
    return "'" + str(value).replace("'", "'\\''") + "'"


# --------------------------------------------------------------------------- config


class Settings:
    def __init__(self, args, cfg):
        defaults = cfg["defaults"]
        self.cfg = cfg
        self.args = args
        self.project = (
            args.project
            or os.environ.get("PO_GCP_PROJECT")
            or defaults.get("project")
            or gcloud_value("config", "get-value", "project")
        )
        if not self.project or self.project == "(unset)":
            self.project = "<project>" if DRY_RUN else ""
        if not self.project:
            raise Failed("no project: set defaults.project in cloud_jobs.json, or pass --project / set PO_GCP_PROJECT")
        self.bucket_name = (
            args.bucket or os.environ.get("PO_GCP_BUCKET") or defaults.get("bucket") or f"{self.project}-jobs"
        )
        self.bucket = "gs://" + self.bucket_name
        self.region = defaults.get("bucket_location", "us-central1")
        self.sync_seconds = int(getattr(args, "sync_seconds", None) or defaults.get("sync_seconds", 300))
        self.max_run_hours = defaults.get("max_run_duration_hours", 24)
        self.boot_disk_type = defaults.get("boot_disk_type", "pd-balanced")
        self.gpu_enabled = bool(defaults.get("gpu_enabled", False))
        self.gpu_note = defaults.get("gpu_note", "the project has no GPU quota")
        self.use_device(getattr(args, "device", None) or "cpu")

    def use_device(self, device):
        """Pick the VM profile (cpu or gpu): its runner name, machine type, zones and boot image."""
        self.device = "gpu" if device == "gpu" else "cpu"
        profile = self.cfg["defaults"]["profiles"][self.device]
        self.profile = profile
        args = self.args
        self.instance = args.instance or os.environ.get("PO_GCP_INSTANCE") or profile["instance"]
        zone = args.zone or os.environ.get("PO_GCP_ZONE") or ""
        self.zone = zone
        self.zones = [zone] if zone else list(profile["zones"])
        self.machine_type = args.machine_type or os.environ.get("PO_GCP_MACHINE") or profile["machine_types"][0]
        self.image_families = list(profile["image_families"])
        self.image_project = profile["image_project"]
        self.boot_disk_size = profile["boot_disk_size"]

    def job(self, job_id):
        for job in self.cfg["jobs"]:
            if job["id"] == job_id:
                return job
        known = ", ".join(j["id"] for j in self.cfg["jobs"])
        raise Failed(f"unknown job {job_id!r} (known: {known})")

    def gcs_job_uri(self, run_id: str) -> str:
        return f"{self.bucket}/jobs/{run_id}"


def load_jobs():
    return json.loads(JOBS_FILE.read_text(encoding="utf-8"))


# --------------------------------------------------------------------------- excludes


def exclude_patterns(cfg, job) -> list[str]:
    """tar --exclude patterns for one job.

    A glob (`*.mp4`, `checkpoints/v4*`) is passed as written, which bsdtar applies at any
    depth because `*` also matches `/`. A plain name (Library, .git, __pycache__) is given
    both as `<source>/<name>` and as `*/<name>`, so the same folder is pruned wherever it
    sits inside the project. Verified against Windows bsdtar (see test_gcp_queue.py).
    """
    source = job["source"].strip("/")
    patterns, seen = [], set()
    for raw in [*cfg.get("common_excludes", []), *job.get("excludes", [])]:
        entry = str(raw).strip().strip("/")
        if not entry:
            continue
        if any(char in entry for char in "*?["):
            candidates = [entry, f"{source}/{entry}"]
        else:
            candidates = [f"{source}/{entry}", f"*/{entry}"]
        for candidate in candidates:
            if candidate not in seen:
                seen.add(candidate)
                patterns.append(candidate)
    return patterns


def tar_argv(job, tarball, excludes):
    argv = ["tar", "-czf", str(tarball)]
    argv += [f"--exclude={pattern}" for pattern in excludes]
    argv += ["-C", str(ROOT), job["source"], *job.get("extra_repos", [])]
    return argv


MAX_TARBALL_MB = 25


def pack(s, job, run_id, extra_excludes=()):
    work = RUNS_DIR / run_id
    if not DRY_RUN:
        work.mkdir(parents=True, exist_ok=True)
    tarball = work / f"{job['id']}.tar.gz"
    if tarball.exists() and not DRY_RUN:
        tarball.unlink()
    print(f"[pack] {job['source']} -> {tarball}", flush=True)
    call(tar_argv(job, tarball, exclude_patterns(s.cfg, job) + list(extra_excludes)), capture=False)
    if not DRY_RUN:
        size_mb = tarball.stat().st_size / (1024 * 1024)
        print(f"[pack] {size_mb:.1f} MB", flush=True)
        limit = float(job.get("max_tarball_mb", MAX_TARBALL_MB))  # a job that must ship big files says so
        if size_mb > limit and os.environ.get("PO_GCP_ALLOW_LARGE_TAR") != "1":
            tarball.unlink(missing_ok=True)
            raise Failed(
                f"tarball is {size_mb:.1f} MB (limit {limit:g} MB); "
                "check cloud_jobs.json excludes, raise the job's max_tarball_mb, or set PO_GCP_ALLOW_LARGE_TAR=1"
            )
    return tarball


# --------------------------------------------------------------------------- job env


def on_disk(source: str, rel: str) -> str:
    """`rel` in the casing it has on this PC's disk, which is what the tarball carries.

    cloud_jobs.json uses git's casing (what the web app's GitHub clone sees), but Windows folders can differ only
    in case (PoBox: git `Training`, disk `training`). Parts that do not exist yet stay as written.
    """
    current = ROOT / source
    out = []
    for part in pathlib.PurePosixPath(rel).parts:
        names = os.listdir(current) if current.is_dir() else []
        match = part if part in names else next((n for n in names if n.lower() == part.lower()), part)
        out.append(match)
        current = current / match
    return "/".join(out) if out else rel


def job_env(s, job, hours, run_id, self_stop) -> dict[str, str]:
    grace = int(job.get("timeout_grace_minutes", 20))
    return {
        "JOB_ID": job["id"],
        "RUN_ID": run_id,
        "REPO": job["repo"],
        # The tarball unpacks as <source>/...; paths below are relative to it, in the case they have on disk.
        "SOURCE": job["source"],
        "CWD": on_disk(job["source"], job["cwd"]),
        "SETUP": expand(job.get("setup", ""), hours, run_id),
        "COMMAND": expand(job["command"], hours, run_id),
        "ARTIFACT_DIRS": " ".join(on_disk(job["source"], rel) for rel in job.get("artifacts", [])),
        "BUCKET_URI": s.gcs_job_uri(run_id),
        "HOURS": fmt_hours(hours),
        "TIMEOUT_SECONDS": str(int(float(hours) * 3600) + grace * 60),
        "SYNC_SECONDS": str(s.sync_seconds),
        "SELF_STOP": "1" if self_stop else "0",
        "STOP_FILE": on_disk(job["source"], job["stop_file"]) if job.get("stop_file") else "",
    }


def expand(command, hours, run_id) -> str:
    """Fill the {hours}, {minutes} and {run_id} placeholders (the same ones the web app fills)."""
    return (
        str(command)
        .replace("{hours}", fmt_hours(hours))
        .replace("{minutes}", str(int(float(hours) * 60)))
        .replace("{run_id}", run_id)
    )


def env_file_text(env) -> str:
    return "".join(f"{key}={sh_quote(value)}\n" for key, value in env.items())


# --------------------------------------------------------------------------- gcloud bits


def instance_status(s):
    if s.zone:
        out = gcloud(
            "compute",
            "instances",
            "describe",
            s.instance,
            "--zone",
            s.zone,
            "--project",
            s.project,
            "--format=value(status)",
            check=False,
        )
        if out.strip():
            return s.zone, out.strip()
    out = gcloud(
        "compute",
        "instances",
        "list",
        f"--filter=name={s.instance}",
        "--project",
        s.project,
        "--format=value(zone.basename(),status)",
        check=False,
    )
    rows = [line.split() for line in out.splitlines() if line.strip()]
    if not rows or len(rows[0]) != 2:
        return None, "MISSING"
    s.zone = rows[0][0]
    return rows[0][0], rows[0][1]


def resolve_image_family(s):
    for family in s.image_families:
        if DRY_RUN:
            return family
        out = gcloud(
            "compute",
            "images",
            "describe-from-family",
            family,
            "--project",
            s.image_project,
            "--format=value(name)",
            check=False,
        )
        if out.strip():
            print(f"[vm] image family {family} ({out.strip()})", flush=True)
            return family
    if not DRY_RUN:
        acct = gcloud("auth", "list", "--filter=status:ACTIVE", "--format=value(account)", check=False).strip()
        if not acct:
            raise Failed("gcloud is not signed in (run gcloud.cmd auth login)")
    raise Failed(f"none of {s.image_families} exist in {s.image_project}")


def create_args(s, zone, family):
    return [
        "compute",
        "instances",
        "create",
        s.instance,
        "--project",
        s.project,
        "--zone",
        zone,
        "--machine-type",
        s.machine_type,
        "--provisioning-model=SPOT",
        "--instance-termination-action=STOP",
        f"--max-run-duration={s.max_run_hours}h",
        "--maintenance-policy=TERMINATE",
        "--image-family",
        family,
        "--image-project",
        s.image_project,
        *(["--metadata=install-nvidia-driver=True"] if s.device == "gpu" else []),
        "--boot-disk-size",
        s.boot_disk_size,
        "--boot-disk-type",
        s.boot_disk_type,
        "--scopes=storage-rw,compute-rw,logging-write",
        f"--labels=app=po-rl,po-device={s.device}",
        "--quiet",
    ]


def ssh(s, command, check=True, capture=True):
    return gcloud(
        "compute",
        "ssh",
        s.instance,
        "--zone",
        s.zone or s.zones[0],
        "--project",
        s.project,
        "--quiet",
        "--strict-host-key-checking=no",
        "--command",
        command,
        check=check,
        capture=capture,
    )


def wait_ssh(s, attempts=60, delay=10):
    if DRY_RUN:
        print(f"[vm] (dry run) would wait for ssh on {s.instance}", flush=True)
        return
    print(f"[vm] waiting for ssh on {s.instance} ({s.zone})", flush=True)
    for _ in range(attempts):
        if "po-ready" in ssh(s, "echo po-ready", check=False):
            print("[vm] ssh ready", flush=True)
            return
        time.sleep(delay)
    raise Failed(f"ssh to {s.instance} did not come up")


def _is_zone_stockout(message: str) -> bool:
    upper = (message or "").upper()
    return any(tok in upper for tok in ("ZONE_RESOURCE_POOL_EXHAUSTED", "RESOURCE_POOL_EXHAUSTED", "STOCKOUT"))


def _zones_available_from_error(message: str) -> list[str]:
    found: list[str] = []
    for m in re.finditer(r"zonesAvailable:\s*([a-z0-9,\-\s]+)", message or ""):
        for z in re.split(r"[,\s]+", m.group(1).strip()):
            if re.fullmatch(r"[a-z]+-[a-z0-9]+-[a-z]", z) and z not in found:
                found.append(z)
    return found


def ensure_vm(s, wait=True):
    zone, status = instance_status(s)
    if status in ("RUNNING", "PROVISIONING", "STAGING"):
        print(f"[vm] {s.instance} is {status} in {zone}", flush=True)
        if status != "RUNNING" and wait:
            wait_ssh(s)
        return
    fallback_zones = list(s.zones)
    if status in ("TERMINATED", "STOPPED", "SUSPENDED"):
        print(f"[vm] starting {s.instance} in {zone}", flush=True)
        try:
            gcloud("compute", "instances", "start", s.instance, "--zone", s.zone, "--project", s.project)
            if wait:
                wait_ssh(s)
            return
        except Failed as exc:
            err_text = str(exc)
            other_zones = [z for z in s.zones if z != zone]
            if not _is_zone_stockout(err_text) or not other_zones:
                raise
            print(f"[vm] {zone} stocked out for {s.instance}; deleting stopped VM and failing over to another zone", flush=True)
            gcloud("compute", "instances", "delete", s.instance, "--zone", zone, "--project", s.project, "--quiet")
            hinted = [z for z in _zones_available_from_error(err_text) if z != zone]
            fallback_zones = hinted + [z for z in other_zones if z not in hinted]

    family = resolve_image_family(s)
    errors = []
    for zone in fallback_zones:
        s.zone = zone
        print(f"[vm] creating {s.instance} ({s.machine_type}, Spot {s.device.upper()}) in {zone}", flush=True)
        try:
            gcloud(*create_args(s, zone, family), capture=False)
        except Failed as exc:
            errors.append(f"{zone}: {str(exc).splitlines()[-1]}")
            print(f"[vm] could not create in {zone}, trying the next zone", flush=True)
            continue
        if wait:
            wait_ssh(s)
        return
    raise Failed(
        f"no zone had Spot {s.machine_type} capacity ("
        + "; ".join(errors)
        + "). Try another region with --zone, or request quota with `quota`."
    )


def ensure_bucket(s):
    if not DRY_RUN and gcloud("storage", "buckets", "describe", s.bucket, check=False).strip():
        return
    print(f"[gcs] creating {s.bucket} in {s.region}", flush=True)
    gcloud(
        "storage",
        "buckets",
        "create",
        s.bucket,
        "--project",
        s.project,
        "--location",
        s.region,
        "--uniform-bucket-level-access",
        "--public-access-prevention",
        check=False,
    )
    number = gcloud_value("projects", "describe", s.project, "--format=value(projectNumber)")
    if number:
        member = f"serviceAccount:{number}-compute@developer.gserviceaccount.com"
        gcloud(
            "storage",
            "buckets",
            "add-iam-policy-binding",
            s.bucket,
            f"--member={member}",
            "--role=roles/storage.objectAdmin",
            check=False,
            capture=False,
        )


def prepare_vm(s):
    for name, remote in (("bootstrap.sh", "/tmp/po-bootstrap.sh"), ("run_job.sh", "/tmp/po-run-job.sh")):
        gcloud(
            "compute",
            "scp",
            str(VM_DIR / name),
            f"{s.instance}:{remote}",
            "--zone",
            s.zone,
            "--project",
            s.project,
            "--quiet",
        )
    print(f"[vm] bootstrap ({'driver check, ' if s.device == 'gpu' else ''}EGL, uv)", flush=True)
    ssh(s, f"PO_DEVICE={s.device} bash /tmp/po-bootstrap.sh", capture=False)


# --------------------------------------------------------------------------- commands


def cmd_doctor(s, args):
    print(f"gcloud  : {gcloud_exe()}")
    if not DRY_RUN:
        version = gcloud_value("--version").splitlines()
        print(f"version : {version[0] if version else 'not runnable'}")
    accounts = [a for a in gcloud_value("auth", "list", "--format=value(account)").splitlines() if a]
    print(f"account : {', '.join(accounts) if accounts else 'NONE - run: gcloud auth login'}")
    print(f"project : {s.project}")
    print(f"device  : {s.device} (gpu jobs {'enabled' if s.gpu_enabled else 'OFF: ' + s.gpu_note})")
    print(f"instance: {s.instance} ({s.machine_type})")
    print(f"bucket  : {s.bucket}")
    zone, status = instance_status(s)
    print(f"vm      : {status} in {zone or '-'}")
    try:
        cmd_quota(s, args)
    except Failed as exc:
        print(f"quota   : unknown ({exc})")
    print("\njobs:")
    for job in s.cfg["jobs"]:
        mark = "ok     " if (ROOT / job["source"]).is_dir() else "MISSING"
        print(f"  {job['id']:<20} {job.get('device', 'gpu'):<4} {job['repo']:<14} {mark} ({job['cwd']})")
    print(f"\nlocal tools: python {sys.version.split()[0]}, tar {shutil.which('tar') or 'MISSING'}")
    return 0


def cmd_quota(s, args):
    regions = getattr(args, "region", None) or [s.region]
    rows = []
    for region in regions:
        out = gcloud(
            "compute",
            "regions",
            "describe",
            region,
            "--project",
            s.project,
            "--format=json(quotas)",
            check=False,
        )
        if not out.strip():
            print(f"{region}: could not read quotas")
            continue
        try:
            quotas = json.loads(out).get("quotas", [])
        except ValueError:
            print(f"{region}: unreadable quota json")
            continue
        wanted = ("NVIDIA_L4_GPUS", "GPUS_ALL_REGIONS", "PREEMPTIBLE_NVIDIA_L4_GPUS", "CPUS")
        for metric in wanted:
            for quota in quotas:
                if quota.get("metric") == metric:
                    rows.append((region, metric, quota.get("limit", 0), quota.get("usage", 0)))
    if not rows:
        print("no L4 rows; IAM & Admin > Quotas & System Limits, filter metric `NVIDIA L4 GPUs`")
        return 1
    print(f"{'region':<12} {'metric':<30} {'limit':>8} {'usage':>8}")
    for region, metric, limit, usage in rows:
        print(f"{region:<12} {metric:<30} {limit:>8} {usage:>8}")
    blocked = [region for region, metric, limit, _ in rows if metric == "NVIDIA_L4_GPUS" and float(limit) < 1]
    if blocked:
        print(
            f"\n{', '.join(blocked)}: NVIDIA L4 GPUs limit is 0 - select the row in IAM & Admin > Quotas & System"
            " Limits, Edit Quota, request 1, reason 'PyTorch and MuJoCo Warp reinforcement learning research'."
        )
        return 1
    return 0


def cmd_up(s, args):
    ensure_bucket(s)
    ensure_vm(s)
    prepare_vm(s)
    print("\nVM ready. Next: run --job <id> --wait, or down when finished.")
    return 0


def cmd_down(s, args):
    zone, status = instance_status(s)
    if status == "MISSING":
        print(f"no instance {s.instance}")
        return 0
    gcloud("compute", "instances", "stop", s.instance, "--zone", s.zone, "--project", s.project, "--quiet")
    print(f"stopped {s.instance} in {s.zone} (boot disk kept)")
    return 0


def cmd_status(s, args):
    zone, status = instance_status(s)
    print(f"vm: {status}  {zone or '-'}")
    out = gcloud("storage", "ls", "--recursive", f"{s.bucket}/jobs/**/SUMMARY.txt", check=False)
    jobs = [line.strip() for line in out.splitlines() if line.strip()]
    if not jobs:
        print(f"no finished cloud jobs in {s.bucket}")
        return 0
    print("finished jobs:")
    for uri in jobs:
        print("  " + uri.replace(f"{s.bucket}/jobs/", "").replace("/SUMMARY.txt", ""))
    return 0


def launch(s, job, hours, run_id, self_stop, extra_excludes=()):
    tarball = pack(s, job, run_id, extra_excludes)
    env_path = tarball.parent / "job.env"
    if not DRY_RUN:
        # newline="\n": the VM sources this with bash; on Windows text mode would write CRLF, every value would end in
        # \r ("sleep 300\r", "unite/tools\r missing") and the job died in seconds (2026-12-02).
        env_path.write_text(env_file_text(job_env(s, job, hours, run_id, self_stop)), encoding="utf-8", newline="\n")
    print(f"[env ] {env_path}", flush=True)

    remote_dir = f"$HOME/po/jobs/{run_id}"
    for local in (tarball, env_path):
        gcloud(
            "compute",
            "scp",
            str(local),
            f"{s.instance}:/tmp/{run_id}.{local.name}",
            "--zone",
            s.zone,
            "--project",
            s.project,
            "--quiet",
        )

    command = (
        f"mkdir -p {remote_dir} && cd {remote_dir}"
        f" && tar -xzf /tmp/{run_id}.{tarball.name}"
        f" && cp /tmp/{run_id}.{env_path.name} ./job.env"
        " && (nohup setsid bash /tmp/po-run-job.sh job.env > runner.log 2>&1 < /dev/null &) && echo started"
    )
    ssh(s, command, capture=False)
    print(f"[run ] {run_id} -> {s.gcs_job_uri(run_id)}", flush=True)
    return run_id


def wait_run(s, job, run_id, poll=60):
    summary = f"{s.gcs_job_uri(run_id)}/SUMMARY.txt"
    if DRY_RUN:
        print(f"[wait] (dry run) would poll {summary}", flush=True)
        return 0
    print(f"[wait] {run_id} (poll {poll}s); Ctrl+C leaves it running", flush=True)
    while True:
        if gcloud("storage", "ls", summary, check=False).strip():
            print(gcloud("storage", "cat", summary, check=False))
            return 0
        tail = gcloud("storage", "cat", f"{s.gcs_job_uri(run_id)}/progress.log", check=False).splitlines()
        if tail:
            print(f"[wait] {tail[-1][:160]}", flush=True)
        time.sleep(poll)


def pull_run(s, job, run_id, dest=None, into_repo=False):
    prefix = s.gcs_job_uri(run_id)
    if into_repo:
        for rel in job.get("artifacts", []):
            target = ROOT / job["source"] / rel
            target.mkdir(parents=True, exist_ok=True)
            gcloud("storage", "rsync", "--recursive", "--quiet", f"{prefix}/{rel}", str(target))
            print(f"[pull] {rel} -> {target}")
        return 0
    target = pathlib.Path(dest) if dest else (RUNS_DIR / run_id / "artifacts")
    target.mkdir(parents=True, exist_ok=True)
    gcloud("storage", "rsync", "--recursive", "--quiet", prefix, str(target))
    print(f"[pull] {prefix} -> {target}")
    return 0


def cmd_pull(s, args):
    if not args.run_id:
        raise Failed("pull needs --run-id")
    job = s.job(args.job) if args.job else {"source": "", "artifacts": []}
    return pull_run(s, job, args.run_id, args.dest, args.into_repo)


def cmd_stop(s, args):
    marker = RUNS_DIR / "_markers" / f"{args.run_id}.STOP"
    if not DRY_RUN:
        marker.parent.mkdir(parents=True, exist_ok=True)
        marker.write_text("stop\n", encoding="utf-8")
    gcloud("storage", "cp", "--quiet", str(marker), f"{s.gcs_job_uri(args.run_id)}/STOP")
    print(f"asked {args.run_id} to stop; the runner notices within {s.sync_seconds}s")
    return 0


def cmd_logs(s, args):
    instance_status(s)
    path = f"$HOME/po/jobs/{args.run_id}/runner.log"
    if args.follow:
        ssh(s, f"tail -n 60 -f {path}", capture=False)
        return 0
    print(ssh(s, f"tail -n {args.lines} {path}", check=False))
    summary = gcloud("storage", "cat", f"{s.gcs_job_uri(args.run_id)}/SUMMARY.txt", check=False)
    if summary.strip():
        print(summary)
    return 0


def tell_site(job, hours, run_id) -> bool:
    """One record of training: a UNITE job (one unite_train.py brain under unite/cloud_runs/<run>) records
    itself on the local site's /global/training (Step 4 while it trains, Step 5 when done). Best effort; the run is
    started either way, and `python scripts/global/site_runs.py adopt` records it later."""
    command = expand(job["command"], hours, run_id)
    found = site_runs.trainer_identity(command)
    if DRY_RUN or job.get("repo") != "PoPunkouterSoftware" or found is None:
        return False
    creature, skill, out = found
    subfolder = site_runs.cloud_subfolder(run_id, out)
    if subfolder is None:
        return False
    return site_runs.register_run(
        run_id,
        "cloud",
        creature,
        skill,
        "running",
        subfolder=subfolder,
        started=time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        source="gcp_queue.py",
        iters=site_runs.trainer_iters(command),
    )


def cmd_run(s, args):
    jobs = [s.job(job_id) for job_id in args.job]
    if len(jobs) > 1 and not args.wait:
        raise Failed("several --job values run one after another; add --wait")
    devices = {job.get("device", "gpu") for job in jobs}
    if len(devices) > 1:
        raise Failed("CPU and GPU jobs run on different VMs; run them separately")
    s.use_device(devices.pop())
    if s.device == "gpu" and not s.gpu_enabled and not DRY_RUN:
        raise Failed(f"GPU jobs are switched off ({s.gpu_note}); train on the PC or set defaults.gpu_enabled")

    ensure_bucket(s)
    ensure_vm(s)
    prepare_vm(s)

    for index, job in enumerate(jobs):
        hours = args.hours or job.get("hours", 6)
        run_id = args.run_id if (args.run_id and len(jobs) == 1) else f"{job['id']}_{time.strftime('%Y%m%d_%H%M%S')}"
        launch(s, job, hours, run_id, self_stop=(index == len(jobs) - 1), extra_excludes=args.exclude or ())
        tell_site(job, hours, run_id)
        if args.wait:
            wait_run(s, job, run_id, poll=args.poll)
            if args.pull:
                pull_run(s, job, run_id, args.dest, args.into_repo)
    if not args.wait:
        print("\nStarted. Follow with:\n  gcp_queue.py logs --run-id <run>\n  gcp_queue.py pull --run-id <run>")
    return 0


# --------------------------------------------------------------------------- main


def build_parser():
    parser = argparse.ArgumentParser(
        prog="gcp_queue.py",
        description="Run Po trainings on a Google Cloud Spot VM (CPU or GPU profile from cloud_jobs.json).",
        epilog="Runbook: docs/gcp-training.md. Job catalog: scripts/gcp/cloud_jobs.json.",
    )
    parser.add_argument("--project", help="GCP project (default: gcloud config core/project)")
    parser.add_argument("--device", choices=("cpu", "gpu"), help="VM profile for up/down/status (run: the job's)")
    parser.add_argument("--zone", help="zone (default: the profile's zones, in order)")
    parser.add_argument("--instance", help="VM name (default: defaults.instance)")
    parser.add_argument("--machine-type", help="default: the profile's first machine type")
    parser.add_argument("--bucket", help="GCS bucket name (default: defaults.bucket)")
    parser.add_argument("--dry-run", action="store_true", help="print the commands, touch nothing")
    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("doctor", help="what is installed, logged in and provisioned")
    quota = sub.add_parser("quota", help="CPU and L4 GPU quota per region")
    quota.add_argument("--region", action="append", help="repeatable; default the bucket region")
    sub.add_parser("up", help="create or start the runner VM")
    sub.add_parser("down", help="stop the runner VM")
    sub.add_parser("status", help="VM state and finished cloud jobs")

    run = sub.add_parser("run", help="ship a repo and start a job")
    run.add_argument("--job", action="append", required=True, help="job id from cloud_jobs.json")
    run.add_argument("--hours", type=float, help="time budget (default: the job's hours)")
    run.add_argument("--run-id", help="name of this run (default: <job>_<stamp>)")
    run.add_argument("--wait", action="store_true", help="wait for SUMMARY.txt")
    run.add_argument("--poll", type=int, default=60, help="seconds between checks while waiting")
    run.add_argument("--pull", action="store_true", help="with --wait, fetch artifacts when it ends")
    run.add_argument("--into-repo", action="store_true", help="pull artifacts into the repo tree")
    run.add_argument("--dest", help="pull destination (default scripts/gcp/runs/<run>/artifacts)")
    run.add_argument("--sync-seconds", type=int, help="checkpoint sync interval on the VM")
    run.add_argument("--exclude", action="append", help="extra tar exclude, repeatable")

    pull = sub.add_parser("pull", help="copy a job's artifacts from GCS")
    pull.add_argument("--run-id", required=True)
    pull.add_argument("--job", help="job id (needed for --into-repo artifact paths)")
    pull.add_argument("--dest")
    pull.add_argument("--into-repo", action="store_true")

    logs = sub.add_parser("logs", help="tail a running job")
    logs.add_argument("--run-id", required=True)
    logs.add_argument("--lines", type=int, default=80)
    logs.add_argument("--follow", action="store_true")

    stop = sub.add_parser("stop", help="ask a running job to stop cleanly")
    stop.add_argument("--run-id", required=True)
    return parser


def main(argv=None):
    global DRY_RUN
    args = build_parser().parse_args(argv)
    DRY_RUN = bool(args.dry_run)
    handlers = {
        "doctor": cmd_doctor,
        "quota": cmd_quota,
        "up": cmd_up,
        "down": cmd_down,
        "status": cmd_status,
        "run": cmd_run,
        "pull": cmd_pull,
        "logs": cmd_logs,
        "stop": cmd_stop,
    }
    try:
        settings = Settings(args, load_jobs())
        return handlers[args.command](settings, args)
    except Failed as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
    except KeyboardInterrupt:
        print("\ninterrupted")
        return 130


if __name__ == "__main__":
    sys.exit(main())
