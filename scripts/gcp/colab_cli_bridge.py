"""Headless Google Colab Pro+/Ultra CLI bridge for UNITE Dark Software Factory and Benchmarks.

Wraps Google's official `google-colab-cli` (`colab`) so unattended factory cycles and local API probes
can check live Compute Units (`colab usage`), launch GPU training (`A100` -> `L4` fallback) with
automatic session teardown, upload warm-start checkpoints, download artifacts, and never hang waiting
for interactive stdin when credentials are not yet configured.

Usage:
    python scripts/gcp/colab_cli_bridge.py usage --json
    python scripts/gcp/colab_cli_bridge.py sessions --json
    python scripts/gcp/colab_cli_bridge.py supervise --meta unite/cloud_runs/<run_id>/colab_meta.json
    python scripts/gcp/colab_cli_bridge.py stop --run-id <run_id>
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
import os
import queue
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
CLOUD_RUNS = REPO / "unite" / "cloud_runs"
USAGE_CACHE = REPO / "scripts" / "global" / ".local" / "unite_factory" / "colab_usage.json"
REPO_URL = "https://github.com/punkouter27/PoPunkouterSoftware.git"

# Verified ~105k steps/s on Colab Pro+ A100.
UV_WARP_ARGS = (
    "uv run --no-project --python 3.12 "
    "--with mujoco==4.1.0 "
    "--with mujoco-warp==4.1.0 "
    "--with warp-lang==1.19.0 "
    "--with numpy==2.5.5 "
    "--with onnx==1.23.2 "
    "--with onnxruntime==1.32.0 "
    "--with torch==2.14.1+cu130 "
    "--extra-index-url https://download.pytorch.org/whl/cu130 "
    "--index-strategy unsafe-best-match"
)

ADC_LOGIN_CMD = (
    'gcloud auth application-default login '
    '"--scopes=openid,https://www.googleapis.com/auth/cloud-platform,'
    'https://www.googleapis.com/auth/userinfo.email,'
    'https://www.googleapis.com/auth/colaboratory"'
)

MIN_CU_BALANCE = 10.0  # Keep a safety floor before launching a new unattended Colab GPU run.
NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)

_BALANCE_RE = re.compile(r"Current balance:\s*([0-9]+(?:\.[0-9]+)?)\s*compute units", re.IGNORECASE)
_RATE_RE = re.compile(r"Usage rate:\s*([0-9]+(?:\.[0-9]+)?)\s*/\s*hr", re.IGNORECASE)
_ASSIGN_RE = re.compile(r"Active assignments:\s*(\d+)", re.IGNORECASE)
_ITER_RE = re.compile(r"^\s*iter\s+(\d+)\s*/\s*(\d+)\b")
_GPU_LINE_RE = re.compile(r"COLAB_GPU:\s*(.+)$")
_PHASE_LINE_RE = re.compile(r"COLAB_PHASE:\s*(.+)$")
_CONN_LOST_RE = re.compile(r"RuntimeError:\s*Connection was lost", re.IGNORECASE)
_SPS_RE = re.compile(r"([0-9]+(?:\.[0-9]+)?)\s*(?:k\s*)?steps/s", re.IGNORECASE)
_LAUNCHED_PID_RE = re.compile(r"COLAB_LAUNCHED_PID:\s*(\d+)")
_POLL_JSON_RE = re.compile(r"COLAB_POLL_JSON:\s*(\{.*\})\s*$")
EXEC_SILENCE_TIMEOUT_S = 900.0  # Abort if zero log output arrives for 15 minutes.
POLL_INTERVAL_S = 10.0  # Heartbeat interval for detached Colab runs (avoids 20-min websocket drops).
POLL_CMD_TIMEOUT_S = 45.0
MAX_CONSECUTIVE_POLL_FAILURES = 6
MAX_DETACHED_WALL_S = 4 * 3600.0


def now_utc() -> dt.datetime:
    return dt.datetime.now(dt.timezone.utc)


def iso(t: dt.datetime) -> str:
    return t.astimezone(dt.timezone.utc).replace(microsecond=0).isoformat().replace("+00:00", "Z")


def find_colab_cmd() -> list[str] | None:
    """Locate the installed `colab` CLI executable (or `uvx` fallback)."""
    direct = shutil.which("colab")
    if direct:
        return [direct]
    home = Path.home()
    candidates = [
        home / ".local" / "bin" / ("colab.exe" if os.name == "nt" else "colab"),
        home / "AppData" / "Roaming" / "uv" / "tools" / "google-colab-cli" / "Scripts" / "colab.exe",
    ]
    for cand in candidates:
        if cand.is_file():
            return [str(cand)]
    uvx = shutil.which("uvx")
    if uvx:
        return [uvx, "--from", "google-colab-cli", "colab"]
    return None


def _adc_path() -> Path | None:
    env_path = os.environ.get("GOOGLE_APPLICATION_CREDENTIALS")
    if env_path and Path(env_path).is_file():
        return Path(env_path)
    if os.name == "nt":
        appdata = os.environ.get("APPDATA")
        if appdata:
            p = Path(appdata) / "gcloud" / "application_default_credentials.json"
            if p.is_file():
                return p
    p = Path.home() / ".config" / "gcloud" / "application_default_credentials.json"
    return p if p.is_file() else None


def _has_keyring_oauth_token() -> bool:
    """Non-blocking check for a stored `google-colab-cli` OAuth2 token in the OS keyring."""
    legacy = Path.home() / ".config" / "colab-cli" / "token.json"
    if legacy.is_file():
        return True
    tool_py = Path.home() / "AppData" / "Roaming" / "uv" / "tools" / "google-colab-cli" / "Scripts" / "python.exe"
    py = str(tool_py) if tool_py.is_file() else sys.executable
    try:
        res = subprocess.run(
            [py, "-c", "import keyring; print('1' if keyring.get_password('google-colab-cli','oauth_token') else '0')"],
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            timeout=6,
            creationflags=NO_WINDOW,
        )
        return res.returncode == 0 and res.stdout.strip().endswith("1")
    except (OSError, subprocess.SubprocessError):
        return False


def detect_auth_mode() -> str | None:
    """Return `'adc'` or `'oauth2'` if credentials are already present locally, else `None` (never prompts)."""
    if _adc_path() is not None:
        return "adc"
    if _has_keyring_oauth_token():
        return "oauth2"
    return None


def parse_usage_output(text: str) -> dict | None:
    """Parse `colab usage` output into structured balance, rate, and active assignments."""
    m_bal = _BALANCE_RE.search(text or "")
    if not m_bal:
        return None
    m_rate = _RATE_RE.search(text or "")
    m_cnt = _ASSIGN_RE.search(text or "")
    return {
        "balance_cu": round(float(m_bal.group(1)), 2),
        "rate_cu_per_hr": round(float(m_rate.group(1)), 2) if m_rate else 0.0,
        "active_assignments": int(m_cnt.group(1)) if m_cnt else 0,
    }


def _save_usage_cache(payload: dict) -> None:
    try:
        USAGE_CACHE.parent.mkdir(parents=True, exist_ok=True)
        tmp = USAGE_CACHE.with_suffix(".json.tmp")
        tmp.write_text(json.dumps(payload, indent=2), encoding="utf-8")
        os.replace(tmp, USAGE_CACHE)
    except OSError as exc:
        print(f"[colab] Warning: failed to write usage cache: {exc}", file=sys.stderr)


def get_usage(timeout: float = 20.0, *, write_cache: bool = True) -> dict:
    """Query live Colab Compute Units balance and burn rate without ever hanging on interactive login."""
    cmd = find_colab_cmd()
    probed_at = iso(now_utc())
    if cmd is None:
        return {
            "installed": False,
            "authenticated": False,
            "auth_mode": None,
            "balance_cu": None,
            "rate_cu_per_hr": None,
            "active_assignments": None,
            "probed_at": probed_at,
            "login_command": "uv tool install google-colab-cli",
            "error": "google-colab-cli is not installed (run: uv tool install google-colab-cli).",
        }
    auth_mode = detect_auth_mode()
    if auth_mode is None:
        res = {
            "installed": True,
            "authenticated": False,
            "auth_mode": None,
            "balance_cu": None,
            "rate_cu_per_hr": None,
            "active_assignments": None,
            "probed_at": probed_at,
            "login_command": ADC_LOGIN_CMD,
            "error": f"Colab CLI not signed in yet. Run once: {ADC_LOGIN_CMD}",
        }
        if write_cache:
            _save_usage_cache(res)
        return res

    try:
        proc = subprocess.run(
            [*cmd, "--auth", auth_mode, "usage"],
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            timeout=timeout,
            creationflags=NO_WINDOW,
        )
    except (OSError, subprocess.SubprocessError) as exc:
        return {
            "installed": True,
            "authenticated": False,
            "auth_mode": auth_mode,
            "balance_cu": None,
            "rate_cu_per_hr": None,
            "active_assignments": None,
            "probed_at": probed_at,
            "login_command": ADC_LOGIN_CMD,
            "error": f"colab usage failed: {exc}",
        }

    parsed = parse_usage_output((proc.stdout or "") + "\n" + (proc.stderr or ""))
    if proc.returncode == 0 and parsed is not None:
        res = {
            "installed": True,
            "authenticated": True,
            "auth_mode": auth_mode,
            **parsed,
            "probed_at": probed_at,
            "login_command": ADC_LOGIN_CMD,
            "error": None,
        }
        if write_cache:
            _save_usage_cache(res)
        return res

    err_tail = ((proc.stderr or proc.stdout or "").strip().splitlines() or ["unknown error"])[-1][:240]
    res = {
        "installed": True,
        "authenticated": False,
        "auth_mode": auth_mode,
        "balance_cu": None,
        "rate_cu_per_hr": None,
        "active_assignments": None,
        "probed_at": probed_at,
        "login_command": ADC_LOGIN_CMD,
        "error": f"colab usage exited {proc.returncode}: {err_tail}",
    }
    if write_cache:
        _save_usage_cache(res)
    return res


def warp_flags_from_plan(
    flags: list[str],
    *,
    num_envs: int = 4096,
    steps: int = 24,
    warp_iters: int = 1200,
    remote_seed: str | None = None,
    remote_skill_spec: str | None = None,
) -> list[str]:
    """Convert a factory CPU `unite_train.py` flag list into MuJoCo Warp GPU flags for Colab."""
    out: list[str] = []
    skip_next = False
    drop_with_arg = {
        "--workers",
        "--torch-threads",
        "--steps",
        "--num-envs",
        "--iters",
        "--backend",
        "--resume-from",
        "--skill-spec",
    }
    drop_bare = {"--cpu"}
    for tok in flags:
        if skip_next:
            skip_next = False
            continue
        if tok in drop_bare:
            continue
        if tok in drop_with_arg:
            skip_next = True
            continue
        out.append(tok)
    out += ["--backend", "warp", "--num-envs", str(num_envs), "--steps", str(steps), "--iters", str(warp_iters)]
    if remote_seed:
        out += ["--resume-from", remote_seed]
    if remote_skill_spec:
        out += ["--skill-spec", remote_skill_spec]
    return out


def warp_supported_skill(skill: str | None) -> bool:
    """True when `unite_train.py --backend warp` supports training this skill."""
    return bool(skill) and skill != "hold_centre"


def _pid_alive(pid: int | None) -> bool:
    if not pid or pid <= 0:
        return False
    if os.name == "nt":
        try:
            res = subprocess.run(
                ["tasklist", "/FI", f"PID eq {pid}", "/NH"],
                stdin=subprocess.DEVNULL,
                capture_output=True,
                text=True,
                timeout=5,
                creationflags=NO_WINDOW,
            )
            return str(pid) in (res.stdout or "")
        except (OSError, subprocess.SubprocessError):
            return False
    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


def active_colab_runs(runs_root: Path = CLOUD_RUNS) -> list[dict]:
    """Return metadata dicts for currently running local Colab supervisor runs."""
    active: list[dict] = []
    if not runs_root.is_dir():
        return active
    for p in sorted(runs_root.glob("*/colab_status.json")):
        try:
            data = json.loads(p.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        if data.get("status") != "running":
            continue
        if _pid_alive(data.get("pid")):
            active.append(data)
    return active


def is_colab_ready(*, min_cu: float = MIN_CU_BALANCE, runs_root: Path = CLOUD_RUNS) -> tuple[bool, str, dict | None]:
    """Check whether headless Colab GPU is authenticated, idle, and above the CU safety floor."""
    if active_colab_runs(runs_root):
        return False, "Colab GPU already has a training run in progress", None
    u = get_usage(timeout=15.0)
    if not u.get("authenticated"):
        return False, u.get("error") or "Colab CLI not signed in", u
    bal = u.get("balance_cu")
    if bal is not None and bal < min_cu:
        return False, f"Colab balance too low ({bal:.2f} CU < {min_cu:.0f} CU floor)", u
    return True, f"Google Colab GPU ready ({bal:.2f} CU left)" if bal is not None else "Google Colab GPU ready", u


def _generate_azure_run_sas(valid_hours: float = 6.0) -> tuple[str, str] | None:
    """Generate a short-lived HTTPS container SAS (acw) for direct Colab -> Azure Blob uploads.

    Uses the owner's `az` login (`--as-user --auth-mode login`). Never logs or prints the SAS token.
    """
    if os.environ.get("UNITE_SANDBOX"):
        return None
    az = shutil.which("az") or shutil.which("az.cmd")
    if not az:
        return None
    account = os.environ.get("AZURE_BLOB_ACCOUNT", "stpopunkoutersoftware2").strip()
    container = os.environ.get("UNITE_RUNS_CONTAINER", "unite-runs").strip()
    if not account or not container:
        return None
    expiry = (now_utc() + dt.timedelta(hours=valid_hours)).strftime("%Y-%m-%dT%H:%M:%SZ")
    try:
        res = subprocess.run(
            [
                az,
                "storage",
                "container",
                "generate-sas",
                "--account-name",
                account,
                "--name",
                container,
                "--permissions",
                "acw",
                "--expiry",
                expiry,
                "--as-user",
                "--auth-mode",
                "login",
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
    sas = (res.stdout or "").strip().lstrip("?")
    if res.returncode != 0 or "sig=" not in sas:
        return None
    return (f"https://{account}.blob.core.windows.net/{container}", sas)


def build_remote_runner_py(
    run_id: str,
    slug: str,
    warp_flags: list[str],
    tool_files: list[str] | None = None,
    status_template: dict | None = None,
    self_unassign_grace_s: int = 60,
    skill_files: list[str] | None = None,
) -> str:
    """Build the self-contained Python script executed on the remote Colab GPU VM. `tool_files`: names of trainer
    files uploaded to /content/tool_<name>, which replace the cloned ones (a missing one stops the run).
    `skill_files`: AI-generated skill files uploaded to /content/gen_skill_<name>."""
    out_rel = f"../cloud_runs/{run_id}/{slug}"
    flags_json = json.dumps(warp_flags)
    tmpl_json = json.dumps(status_template or {})
    return f'''import datetime as _dt, json, os, re, shlex, shutil, subprocess, sys, time, traceback, urllib.request, zipfile
from pathlib import Path

RUN_ID = {json.dumps(run_id)}
SLUG = {json.dumps(slug)}
OUT_REL = {json.dumps(out_rel)}
REPO_DIR = Path("/content/PoPunkouterSoftware")
WARP_FLAGS = {flags_json}
TOOL_FILES = {json.dumps(tool_files or [])}
SKILL_FILES = {json.dumps(skill_files or [])}
STATUS_TEMPLATE = {tmpl_json}
SELF_UNASSIGN_GRACE_S = {int(self_unassign_grace_s)}
DONE_PATH = Path("/content/colab_done.json")
AZURE_CFG_PATH = Path("/content/azure_upload.json")
SUMMARY_PATH = Path("/content/SUMMARY.txt")
_ITER_RE = re.compile(r"^\\s*iter\\s+(\\d+)\\s*/\\s*(\\d+)\\b")
_UPLOAD_FILES = ("policy.onnx", "policy.json", "policy.training.json", "eval.json", "train_log.csv", "stopped.json")

def _now_iso():
    return _dt.datetime.now(_dt.timezone.utc).replace(microsecond=0).isoformat().replace("+00:00", "Z")

def _load_azure_cfg():
    if not AZURE_CFG_PATH.is_file():
        return None
    try:
        cfg = json.loads(AZURE_CFG_PATH.read_text(encoding="utf-8"))
        url = str(cfg.get("container_url") or "").rstrip("/")
        sas = str(cfg.get("sas") or "").lstrip("?")
        if url.startswith("https://") and sas:
            return url, sas
    except Exception:
        pass
    return None

def _azure_put_bytes(cfg, name, data, content_type="application/octet-stream"):
    if not cfg:
        return False
    url = f"{{cfg[0]}}/{{RUN_ID}}/{{name}}?{{cfg[1]}}"
    headers = {{"x-ms-blob-type": "BlockBlob", "Content-Type": content_type}}
    for attempt in range(3):
        try:
            req = urllib.request.Request(url, data=data, headers=headers, method="PUT")
            with urllib.request.urlopen(req, timeout=120) as resp:
                if 200 <= resp.status < 300:
                    return True
        except Exception as exc:
            if attempt == 2:
                print(f"COLAB_AZURE_UPLOAD_FAIL: {{name}} ({{type(exc).__name__}})", flush=True)
            time.sleep(2 ** attempt)
    return False

def _azure_put_file(cfg, name, path):
    if not cfg or not Path(path).is_file():
        return False
    try:
        return _azure_put_bytes(cfg, name, Path(path).read_bytes())
    except OSError:
        return False

def _upload_status(cfg, state):
    if not cfg:
        return False
    body = dict(STATUS_TEMPLATE)
    body.update(state)
    return _azure_put_bytes(cfg, "colab_status.json", json.dumps(body, indent=2).encode("utf-8"), "application/json")

def _write_done(rc, err=None):
    tmp = DONE_PATH.with_suffix(".json.tmp")
    tmp.write_text(json.dumps({{"done": True, "exit_code": int(rc), "error": err}}), encoding="utf-8")
    os.replace(tmp, DONE_PATH)

def sh(cmd, cwd=None, check=True, on_line=None):
    print(f"$ {{cmd}}", flush=True)
    # Stream child stdout/stderr through Python's sys.stdout so both direct `colab exec` and
    # detached `/content/colab_run.log` capture every training iteration line live.
    env = {{**os.environ, "PYTHONUNBUFFERED": "1"}}
    proc = subprocess.Popen(
        cmd,
        shell=True,
        cwd=str(cwd) if cwd else None,
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
        bufsize=1,
    )
    assert proc.stdout is not None
    for line in proc.stdout:
        print(line, end="", flush=True)
        if on_line is not None:
            try:
                on_line(line)
            except Exception:
                pass
    rc = proc.wait()
    if check and rc != 0:
        raise subprocess.CalledProcessError(rc, cmd)
    return subprocess.CompletedProcess(cmd, rc)

def main(state, azure_cfg):
    gpu_res = subprocess.run(
        "nvidia-smi --query-gpu=name,memory.total --format=csv,noheader",
        shell=True, capture_output=True, text=True,
    )
    gpu_line = (gpu_res.stdout or "").strip().splitlines()[0] if (gpu_res.stdout or "").strip() else "NVIDIA GPU"
    state["gpu"] = gpu_line
    print(f"COLAB_GPU: {{gpu_line}}", flush=True)
    if azure_cfg:
        state["last_line"] = f"Setting up trainer on {{gpu_line}}..."
        _upload_status(azure_cfg, state)

    if not REPO_DIR.is_dir():
        print("COLAB_PHASE: Cloning repository on Colab VM...", flush=True)
        sh("git clone --depth 1 {REPO_URL} /content/PoPunkouterSoftware")
    else:
        print("COLAB_PHASE: Updating repository on Colab VM...", flush=True)
        sh("git pull --ff-only", cwd=REPO_DIR)

    if not shutil.which("uv"):
        print("COLAB_PHASE: Installing uv on Colab VM...", flush=True)
        sh("pip install -q uv")

    tools = REPO_DIR / "unite" / "tools"
    out_dir = (tools / OUT_REL).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)
    state["out_dir"] = str(out_dir)

    # Copy uploaded generated skill files (flat /content/gen_skill_<name> or legacy /content/generated_skill/).
    gen_dst = REPO_DIR / "unite" / "skills" / "generated"
    if SKILL_FILES:
        gen_dst.mkdir(parents=True, exist_ok=True)
        for name in SKILL_FILES:
            shutil.copy2(f"/content/gen_skill_{{name}}", gen_dst / name)
            print(f"COLAB_SKILL_FILE: {{name}} installed", flush=True)
    gen_in = Path("/content/generated_skill")
    if gen_in.is_dir():
        gen_dst.mkdir(parents=True, exist_ok=True)
        for f in gen_in.iterdir():
            if f.is_file():
                shutil.copy2(f, gen_dst / f.name)

    for name in TOOL_FILES:
        shutil.copy2(f"/content/tool_{{name}}", tools / name)
        print(f"COLAB_TOOL_FILE: {{name}} replaced with the uploaded copy", flush=True)

    flag_str = " ".join(shlex.quote(x) for x in WARP_FLAGS)
    train_cmd = (
        "{UV_WARP_ARGS} "
        f"python -u unite_train.py {{flag_str}} --out {{shlex.quote(OUT_REL)}}"
    )
    print("COLAB_PHASE: Launching MuJoCo Warp trainer...", flush=True)
    last_sync = [0.0]

    def _on_train_line(line):
        s = line.strip()
        m = _ITER_RE.match(s)
        if m:
            state["iter"] = int(m.group(1))
            state["iters"] = int(m.group(2))
            state["last_line"] = s[:200]
            now = time.monotonic()
            if azure_cfg and now - last_sync[0] >= 60.0:
                last_sync[0] = now
                _upload_status(azure_cfg, state)
                _azure_put_file(azure_cfg, "train_log.csv", out_dir / "train_log.csv")

    res = sh(train_cmd, cwd=tools, check=False, on_line=_on_train_line)
    print(f"COLAB_EXIT_CODE: {{res.returncode}}", flush=True)

    print("COLAB_PHASE: Packaging trained artifacts...", flush=True)
    zip_path = Path(f"/content/{{RUN_ID}}.zip")
    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as zf:
        for p in sorted(out_dir.rglob("*")):
            if p.is_file():
                zf.write(p, p.relative_to(out_dir.parent))
    print(f"COLAB_PACKAGED: {{zip_path}} ({{zip_path.stat().st_size}} bytes)", flush=True)
    return int(res.returncode)

if __name__ == "__main__":
    rc = 1
    err = None
    azure_cfg = _load_azure_cfg()
    state = {{
        "run_id": RUN_ID,
        "slug": SLUG,
        "device": "colab_gpu",
        "status": "running",
        "started_at": _now_iso(),
        "ended_at": None,
        "exit_code": None,
        "gpu": None,
        "iter": 0,
        "iters": int(STATUS_TEMPLATE.get("iters") or 1200),
        "last_line": "Running on Google Colab GPU...",
    }}
    cloud_uploaded = False
    try:
        rc = main(state, azure_cfg)
    except BaseException as exc:
        err = f"{{type(exc).__name__}}: {{exc}}"
        state["last_line"] = f"Error: {{err[:180]}}"
        traceback.print_exc()
        sys.stdout.flush()
    finally:
        ended = _now_iso()
        summary = "\\n".join([
            f"run       : {{RUN_ID}}",
            f"device    : colab_gpu ({{state.get('gpu') or 'unknown'}})",
            f"exit code : {{rc}}",
            f"started   : {{state.get('started_at')}}",
            f"ended     : {{ended}}",
            f"iter      : {{state.get('iter')}}/{{state.get('iters')}}",
            f"error     : {{err or ''}}",
        ]) + "\\n"
        SUMMARY_PATH.write_text(summary, encoding="utf-8")
        if azure_cfg:
            print("COLAB_PHASE: Uploading results to Azure Blob Storage...", flush=True)
            out_dir = Path(state["out_dir"]) if state.get("out_dir") else None
            uploaded_any = False
            if out_dir and out_dir.is_dir():
                for fname in _UPLOAD_FILES:
                    fpath = out_dir / fname
                    if fpath.is_file() and _azure_put_file(azure_cfg, fname, fpath):
                        uploaded_any = True
            sum_ok = _azure_put_file(azure_cfg, "SUMMARY.txt", SUMMARY_PATH)
            final_state = {{
                k: v for k, v in state.items() if k != "out_dir"
            }}
            final_state.update({{
                "status": "finished",
                "exit_code": int(rc),
                "ended_at": ended,
                "cloud_uploaded": bool(uploaded_any or sum_ok),
            }})
            if rc == 0 and not err:
                final_state["last_line"] = f"Finished on {{state.get('gpu') or 'Colab GPU'}} (saved to Azure)"
            st_ok = _upload_status(azure_cfg, final_state)
            cloud_uploaded = bool(st_ok and (uploaded_any or sum_ok))
            if cloud_uploaded:
                print("COLAB_AZURE_UPLOADED: true", flush=True)
        try:
            AZURE_CFG_PATH.unlink()
        except OSError:
            pass
        _write_done(rc, err)
        if cloud_uploaded and SELF_UNASSIGN_GRACE_S > 0:
            print(f"COLAB_PHASE: Uploaded to Azure; waiting {{SELF_UNASSIGN_GRACE_S}}s before self-unassign...", flush=True)
            time.sleep(SELF_UNASSIGN_GRACE_S)
            try:
                from google.colab import runtime
                runtime.unassign()
            except Exception as exc:
                print(f"COLAB_SELF_UNASSIGN_SKIP: {{type(exc).__name__}}", flush=True)
    sys.exit(rc)
'''


def build_detached_launcher_py() -> str:
    """Short snippet executed via `colab exec` to spawn `/content/colab_runner.py` detached from Jupyter's websocket."""
    return """import os, subprocess, sys
from pathlib import Path

for p in ("/content/colab_done.json", "/content/colab_done.json.tmp", "/content/colab_pid"):
    try:
        Path(p).unlink()
    except FileNotFoundError:
        pass

log_f = open("/content/colab_run.log", "wb")
proc = subprocess.Popen(
    [sys.executable, "-u", "/content/colab_runner.py"],
    stdin=subprocess.DEVNULL,
    stdout=log_f,
    stderr=subprocess.STDOUT,
    start_new_session=True,
    close_fds=True,
)
log_f.close()
Path("/content/colab_pid").write_text(str(proc.pid), encoding="utf-8")
print(f"COLAB_LAUNCHED_PID: {proc.pid}", flush=True)
"""


def build_poll_snippet_py(offset: int, pid: int, max_bytes: int = 65536) -> str:
    """Short heartbeat snippet that returns incremental log bytes + runner liveness/completion JSON."""
    return f"""import json, os
from pathlib import Path

offset = {int(offset)}
pid = {int(pid)}
max_bytes = {int(max_bytes)}
log_p = Path("/content/colab_run.log")
done_p = Path("/content/colab_done.json")

size = log_p.stat().st_size if log_p.is_file() else 0
text = ""
new_offset = min(offset, size)
if log_p.is_file() and new_offset < size:
    with log_p.open("rb") as f:
        f.seek(new_offset)
        raw = f.read(max_bytes)
    new_offset += len(raw)
    text = raw.decode("utf-8", errors="replace")

done = False
exit_code = None
error = None
if done_p.is_file():
    try:
        d = json.loads(done_p.read_text(encoding="utf-8"))
        done = bool(d.get("done"))
        exit_code = d.get("exit_code")
        error = d.get("error")
    except (OSError, ValueError):
        pass

alive = False
if pid > 0:
    stat_p = Path(f"/proc/{{pid}}/stat")
    if stat_p.is_file():
        try:
            st = stat_p.read_text(encoding="utf-8", errors="replace")
            state = st.rsplit(")", 1)[-1].strip().split()[0]
            alive = state != "Z"
        except (OSError, IndexError):
            alive = False
    else:
        try:
            os.kill(pid, 0)
            alive = True
        except OSError:
            alive = False

print("COLAB_POLL_JSON: " + json.dumps({{
    "offset": new_offset,
    "eof": new_offset >= size,
    "text": text,
    "done": done,
    "exit_code": exit_code,
    "error": error,
    "alive": alive,
}}), flush=True)
"""


def _write_status(status_path: Path, data: dict) -> None:
    status_path.parent.mkdir(parents=True, exist_ok=True)
    tmp = status_path.with_suffix(".json.tmp")
    tmp.write_text(json.dumps(data, indent=2), encoding="utf-8")
    os.replace(tmp, status_path)


def _kill_process_tree(pid: int | None) -> None:
    if not pid or pid <= 0:
        return
    try:
        if os.name == "nt":
            subprocess.run(
                ["taskkill", "/F", "/T", "/PID", str(pid)],
                stdin=subprocess.DEVNULL,
                capture_output=True,
                timeout=10,
                creationflags=NO_WINDOW,
            )
        else:
            os.kill(pid, 9)
    except (OSError, subprocess.SubprocessError) as exc:
        print(f"[colab] Warning: failed to kill process tree for PID {pid}: {exc}", file=sys.stderr)


def _ingest_colab_line(line: str, meta: dict, status: dict) -> tuple[bool, bool]:
    """Update `meta` and `status` from one runner output line. Returns `(flush_now, dirty)`."""
    flush_now = False
    dirty = False
    m_gpu = _GPU_LINE_RE.search(line)
    if m_gpu:
        meta["gpu_actual"] = m_gpu.group(1).strip()
        status["gpu"] = meta["gpu_actual"]
        flush_now = True

    m_phase = _PHASE_LINE_RE.search(line)
    if m_phase:
        status["last_line"] = m_phase.group(1).strip()[:200]
        flush_now = True

    m_it = _ITER_RE.match(line)
    if m_it:
        prev_iter = int(status.get("iter") or 0)
        status["iter"] = int(m_it.group(1))
        status["iters"] = int(m_it.group(2))
        status["last_line"] = line.strip()[:200]
        dirty = True
        if prev_iter == 0:
            flush_now = True
    return flush_now, dirty


def _run_short_colab_exec(
    base: list[str],
    session_name: str,
    script_path: Path,
    *,
    timeout_s: float = POLL_CMD_TIMEOUT_S,
) -> tuple[int, str]:
    """Run one short-lived `colab exec` call and kill its process tree if it hangs or drops the websocket."""
    proc = subprocess.Popen(
        [*base, "exec", "-s", session_name, "--timeout", str(int(timeout_s)), "-f", str(script_path)],
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
        creationflags=NO_WINDOW,
    )
    try:
        out, _ = proc.communicate(timeout=timeout_s + 10.0)
        return proc.returncode or 0, out or ""
    except subprocess.TimeoutExpired:
        _kill_process_tree(proc.pid)
        try:
            out, _ = proc.communicate(timeout=3.0)
        except (OSError, subprocess.SubprocessError):
            out = ""
        return 124, (out or "") + "\n[colab] short exec timed out"


def _poll_detached_colab(
    poll_fn,
    *,
    remote_pid: int,
    meta: dict,
    status: dict,
    status_path: Path,
    log_line,
    poll_interval_s: float = POLL_INTERVAL_S,
    silence_timeout_s: float = EXEC_SILENCE_TIMEOUT_S,
    max_consecutive_failures: int = MAX_CONSECUTIVE_POLL_FAILURES,
    max_wall_s: float = MAX_DETACHED_WALL_S,
    initial_offset: int = 0,
    sleep_fn=time.sleep,
) -> tuple[int, bool]:
    """Poll a detached `/content/colab_runner.py` until completion, surviving transient websocket drops.

    `poll_fn(offset, remote_pid)` returns a dict `{offset, eof, text, done, exit_code, error, alive}`
    or raises / returns `None` on transient connection errors.
    Returns `(exit_code, stalled)`.
    """
    offset = max(0, int(initial_offset))
    pending_buf = ""
    start_t = time.monotonic()
    last_activity = start_t
    consecutive_failures = 0
    dead_grace_polls = 0

    def _consume_text(chunk: str) -> None:
        nonlocal pending_buf
        if not chunk:
            return
        combined = pending_buf + chunk
        lines = combined.splitlines(keepends=True)
        if lines and not lines[-1].endswith(("\n", "\r")):
            pending_buf = lines.pop()
        else:
            pending_buf = ""
        changed = False
        for raw in lines:
            line = raw.rstrip("\r\n")
            log_line(line)
            flush_now, dirty = _ingest_colab_line(line, meta, status)
            changed = changed or flush_now or dirty
        if changed:
            _write_status(status_path, status)

    while True:
        now = time.monotonic()
        if now - start_t >= max_wall_s:
            log_line(f"[colab] Detached run exceeded {int(max_wall_s // 60)} min safety wall limit.")
            return 1, True
        if now - last_activity >= silence_timeout_s:
            log_line(f"[colab] No log output for {int(silence_timeout_s)}s; aborting stalled Colab run.")
            return 1, True

        try:
            snap = poll_fn(offset, remote_pid)
        except Exception as exc:  # noqa: BLE001
            snap = None
            poll_err = str(exc)
        else:
            poll_err = "empty poll response"

        if not isinstance(snap, dict):
            consecutive_failures += 1
            log_line(
                f"[colab] Transient heartbeat poll error ({consecutive_failures}/{max_consecutive_failures}): "
                f"{poll_err[:160]}"
            )
            if consecutive_failures >= max_consecutive_failures:
                raise RuntimeError(
                    f"Colab heartbeat unreachable after {max_consecutive_failures} consecutive polls: {poll_err[:120]}"
                )
            sleep_fn(poll_interval_s)
            continue

        consecutive_failures = 0
        new_offset = int(snap.get("offset") or offset)
        text = str(snap.get("text") or "")
        if new_offset > offset or text:
            offset = max(offset, new_offset)
            last_activity = time.monotonic()
            _consume_text(text)

        eof = bool(snap.get("eof", True))
        done = bool(snap.get("done"))
        alive = bool(snap.get("alive"))

        if not eof:
            # Drain large bursts immediately without waiting a full poll interval.
            continue

        if done:
            if pending_buf:
                _consume_text("\n")
            rc = snap.get("exit_code")
            if snap.get("error"):
                log_line(f"[colab] Remote runner error: {snap['error']}")
            return (int(rc) if rc is not None else 1), False

        if not alive:
            dead_grace_polls += 1
            if dead_grace_polls >= 2:
                if pending_buf:
                    _consume_text("\n")
                log_line(f"[colab] Detached runner PID {remote_pid} exited without writing colab_done.json.")
                return 1, False
            sleep_fn(min(3.0, poll_interval_s))
            continue

        dead_grace_polls = 0
        sleep_fn(poll_interval_s)


def _stream_colab_exec(
    proc: subprocess.Popen[str],
    *,
    meta: dict,
    status: dict,
    status_path: Path,
    log_line,
    silence_timeout_s: float = EXEC_SILENCE_TIMEOUT_S,
    flush_interval_s: float = 2.0,
) -> tuple[int, bool, bool]:
    """Stream `colab exec` output into `status_path`, killing wedged sessions on websocket loss or silence.

    Returns `(exit_code, connection_lost, stalled)`.
    """
    assert proc.stdout is not None
    lines_q: queue.Queue[str | None] = queue.Queue()

    def _reader() -> None:
        try:
            for raw in proc.stdout:
                lines_q.put(raw)
        except OSError as exc:
            print(f"[colab] Warning: reader stream closed with error: {exc}", file=sys.stderr)
        finally:
            lines_q.put(None)

    t = threading.Thread(target=_reader, daemon=True)
    t.start()

    last_flush = time.monotonic()
    last_activity = last_flush
    dirty = False
    connection_lost = False
    stalled = False

    while True:
        try:
            raw_line = lines_q.get(timeout=1.0)
        except queue.Empty:
            now = time.monotonic()
            if dirty and now - last_flush >= flush_interval_s:
                _write_status(status_path, status)
                last_flush = now
                dirty = False
            if proc.poll() is not None:
                break
            if now - last_activity >= silence_timeout_s:
                stalled = True
                log_line(f"[colab] No output received for {int(silence_timeout_s)}s; terminating wedged colab exec.")
                _kill_process_tree(proc.pid)
                break
            continue

        if raw_line is None:
            break

        now = time.monotonic()
        last_activity = now
        line = raw_line.rstrip("\r\n")
        log_line(line)

        flush_now = False
        m_gpu = _GPU_LINE_RE.search(line)
        if m_gpu:
            meta["gpu_actual"] = m_gpu.group(1).strip()
            status["gpu"] = meta["gpu_actual"]
            flush_now = True

        m_phase = _PHASE_LINE_RE.search(line)
        if m_phase:
            status["last_line"] = m_phase.group(1).strip()[:200]
            flush_now = True

        m_it = _ITER_RE.match(line)
        if m_it:
            prev_iter = int(status.get("iter") or 0)
            status["iter"] = int(m_it.group(1))
            status["iters"] = int(m_it.group(2))
            status["last_line"] = line.strip()[:200]
            dirty = True
            if prev_iter == 0:
                flush_now = True

        if _CONN_LOST_RE.search(line):
            connection_lost = True
            status["last_line"] = "Colab websocket connection lost."
            _write_status(status_path, status)
            # google-colab-cli can leave a non-daemon websocket thread alive after printing Connection was lost.
            try:
                proc.wait(timeout=2.0)
            except subprocess.TimeoutExpired:
                log_line("[colab] colab exec hung after Connection was lost; terminating process tree.")
                _kill_process_tree(proc.pid)
            break

        if flush_now or (dirty and now - last_flush >= flush_interval_s):
            _write_status(status_path, status)
            last_flush = now
            dirty = False

    if dirty:
        _write_status(status_path, status)

    try:
        rc = proc.wait(timeout=5.0)
    except subprocess.TimeoutExpired:
        _kill_process_tree(proc.pid)
        rc = 1
    return rc, connection_lost, stalled


def _write_summary(
    run_dir: Path,
    meta: dict,
    exit_code: int,
    started: dt.datetime,
    ended: dt.datetime,
    tail_lines: list[str],
) -> None:
    secs = max(0, int((ended - started).total_seconds()))
    body = [
        f"job        : {meta.get('job_id', 'colab_gpu')}",
        f"run        : {meta['run_id']}",
        f"command    : {' '.join(meta.get('warp_flags') or [])}",
        f"status     : {'finished' if exit_code == 0 else 'failed'}",
        f"exit code  : {exit_code}",
        f"started    : {iso(started)}",
        f"ended      : {iso(ended)}",
        f"seconds    : {secs}",
        f"gpu        : {meta.get('gpu_actual') or meta.get('gpu_requested') or 'Colab GPU'}",
        "--- last 40 progress lines ---",
        *tail_lines[-40:],
        "",
    ]
    (run_dir / "SUMMARY.txt").write_text("\n".join(body), encoding="utf-8")


def supervise_run(meta_path: Path) -> int:
    """Provision a Colab GPU VM, stream training logs, download artifacts, and always stop the VM."""
    meta = json.loads(meta_path.read_text(encoding="utf-8"))
    run_id = meta["run_id"]
    slug = meta["slug"]
    run_dir = CLOUD_RUNS / run_id
    run_dir.mkdir(parents=True, exist_ok=True)
    status_path = run_dir / "colab_status.json"
    log_path = run_dir / f"{slug}.log"
    session_name = re.sub(r"[^a-zA-Z0-9_-]", "-", f"unite-{run_id}")[:48]
    started = now_utc()

    cmd = find_colab_cmd()
    auth_mode = detect_auth_mode()
    status = {
        "run_id": run_id,
        "slug": slug,
        "session": session_name,
        "creature": meta.get("creature"),
        "skill": meta.get("skill"),
        "behaviour": meta.get("behaviour"),
        "title": meta.get("title") or f"{meta.get('creature')} · {meta.get('skill')}",
        "device": "colab_gpu",
        "status": "running",
        "pid": os.getpid(),
        "started_at": iso(started),
        "ended_at": None,
        "exit_code": None,
        "gpu": None,
        "iter": 0,
        "iters": int(meta.get("warp_iters") or 1200),
        "last_line": "Starting Colab GPU session...",
        "out": f"../cloud_runs/{run_id}/{slug}",
    }
    _write_status(status_path, status)

    if not cmd or not auth_mode:
        ended = now_utc()
        status.update(
            {
                "status": "finished",
                "exit_code": 2,
                "ended_at": iso(ended),
                "last_line": "Colab CLI not authenticated",
            }
        )
        _write_status(status_path, status)
        _write_summary(run_dir, meta, 2, started, ended, ["Colab CLI not authenticated"])
        return 2

    base = [*cmd, "--auth", auth_mode]
    tail: list[str] = []
    allocated_gpu: str | None = None
    exit_code = 1

    def log_line(line: str) -> None:
        clean = line.rstrip("\r\n")
        tail.append(clean)
        if len(tail) > 120:
            del tail[:40]
        with log_path.open("a", encoding="utf-8", errors="replace") as lf:
            lf.write(clean + "\n")

    try:
        # 1. Provision optimal Colab GPU (A100 -> L4 -> T4 fallback; fast fail so 503 capacity moves on quickly).
        gpus = meta.get("gpu_order") or ["A100", "L4", "T4"]
        prov_env = {**os.environ, "COLAB_CLI_ASSIGN_RETRIES": "0", "COLAB_CLI_REQUEST_TIMEOUT": "35"}
        for gpu in gpus:
            log_line(f"[colab] Requesting {gpu} runtime ({session_name})...")
            status["last_line"] = f"Requesting Colab {gpu} GPU..."
            _write_status(status_path, status)
            prov = subprocess.run(
                [*base, "new", "-s", session_name, "--gpu", gpu],
                stdin=subprocess.DEVNULL,
                capture_output=True,
                text=True,
                timeout=50,
                env=prov_env,
                creationflags=NO_WINDOW,
            )
            if prov.returncode == 0:
                allocated_gpu = gpu
                status["gpu"] = f"Colab {gpu}"
                meta["gpu_requested"] = gpu
                log_line(f"[colab] Allocated {gpu} session '{session_name}'.")
                break
            err = ((prov.stderr or prov.stdout or "").strip().splitlines() or [""])[-1][:180]
            log_line(f"[colab] {gpu} unavailable ({err}); trying next...")

        if not allocated_gpu:
            raise RuntimeError("Could not allocate a Colab A100, L4, or T4 GPU runtime.")

        # 2. Upload optional warm-start checkpoint & generated skill files.
        seed_local = meta.get("seed_local")
        remote_seed = None
        if seed_local and Path(seed_local).is_file():
            log_line(f"[colab] Uploading warm-start seed {seed_local}...")
            status["last_line"] = "Uploading warm-start checkpoint..."
            _write_status(status_path, status)
            up = subprocess.run(
                [*base, "upload", "-s", session_name, str(seed_local), "/content/seed_latest.pt"],
                stdin=subprocess.DEVNULL,
                capture_output=True,
                text=True,
                timeout=180,
                creationflags=NO_WINDOW,
            )
            if up.returncode == 0:
                remote_seed = "/content/seed_latest.pt"
            else:
                log_line(f"[colab] Seed upload failed (continuing from scratch): {(up.stderr or up.stdout)[-160:]}")

        skill_spec_local = meta.get("skill_spec_local")
        remote_skill_spec = None
        skill_files: list[str] = []
        if skill_spec_local and Path(skill_spec_local).is_file():
            sp = Path(skill_spec_local)
            py_sp = sp.with_suffix(".py")
            for f in (sp, py_sp):
                if f.is_file():
                    up_sk = subprocess.run(
                        [*base, "upload", "-s", session_name, str(f), f"/content/gen_skill_{f.name}"],
                        stdin=subprocess.DEVNULL,
                        capture_output=True,
                        text=True,
                        timeout=60,
                        creationflags=NO_WINDOW,
                    )
                    if up_sk.returncode != 0:
                        raise RuntimeError(
                            f"Could not upload generated skill {f.name}: {(up_sk.stderr or up_sk.stdout)[-160:]}"
                        )
                    skill_files.append(f.name)
            remote_skill_spec = f"../skills/generated/{sp.name}"

        # Trainer files not on GitHub yet. Training with the old ones would waste the run, so a failure ends it.
        tool_files = [Path(f) for f in meta.get("tool_files") or []]
        for f in tool_files:
            up = subprocess.run(
                [*base, "upload", "-s", session_name, str(f), f"/content/tool_{f.name}"],
                stdin=subprocess.DEVNULL,
                capture_output=True,
                text=True,
                timeout=60,
                creationflags=NO_WINDOW,
            )
            if up.returncode != 0:
                raise RuntimeError(f"Could not upload {f.name}: {(up.stderr or up.stdout)[-160:]}")

        # 2b. Upload short-lived Azure Blob SAS so Colab can publish results even if the laptop shuts down.
        azure_cfg_tmp: Path | None = None
        azure_sas = _generate_azure_run_sas(valid_hours=6.0)
        if azure_sas is not None:
            container_url, sas_query = azure_sas
            try:
                fd, tmp_name = tempfile.mkstemp(prefix="colab_az_", suffix=".json")
                os.close(fd)
                azure_cfg_tmp = Path(tmp_name)
                azure_cfg_tmp.write_text(
                    json.dumps({"container_url": container_url, "sas": sas_query, "run_id": run_id}),
                    encoding="utf-8",
                )
                up_az = subprocess.run(
                    [*base, "upload", "-s", session_name, str(azure_cfg_tmp), "/content/azure_upload.json"],
                    stdin=subprocess.DEVNULL,
                    capture_output=True,
                    text=True,
                    timeout=60,
                    creationflags=NO_WINDOW,
                )
                if up_az.returncode == 0:
                    log_line("[colab] Direct Azure Blob upload enabled (laptop may sleep or power off once training starts).")
                else:
                    log_line("[colab] Azure upload config could not be uploaded; laptop will download results.")
            finally:
                if azure_cfg_tmp is not None:
                    try:
                        azure_cfg_tmp.unlink()
                    except OSError:
                        pass

        # 3. Upload runner script, launch detached from Jupyter's websocket, and poll with short heartbeats.
        req_envs = int(meta.get("num_envs") or 4096)
        if allocated_gpu == "T4" and req_envs > 2048:
            req_envs = 2048  # Stay comfortably inside T4's 15 GB VRAM.
        warp_flags = warp_flags_from_plan(
            meta.get("cpu_flags") or [],
            num_envs=req_envs,
            steps=int(meta.get("steps") or 24),
            warp_iters=int(meta.get("warp_iters") or 1200),
            remote_seed=remote_seed,
            remote_skill_spec=remote_skill_spec,
        )
        meta["warp_flags"] = warp_flags
        status_template = {
            "run_id": run_id,
            "slug": slug,
            "session": session_name,
            "creature": meta.get("creature"),
            "skill": meta.get("skill"),
            "behaviour": meta.get("behaviour"),
            "title": status["title"],
            "device": "colab_gpu",
            "iters": int(meta.get("warp_iters") or 1200),
            "out": status["out"],
        }
        runner_path = run_dir / "colab_runner.py"
        runner_src = build_remote_runner_py(
            run_id,
            slug,
            warp_flags,
            [f.name for f in tool_files],
            status_template=status_template,
            skill_files=skill_files,
        )
        runner_path.write_text(runner_src, encoding="utf-8")

        up_runner = subprocess.run(
            [*base, "upload", "-s", session_name, str(runner_path), "/content/colab_runner.py"],
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            timeout=60,
            creationflags=NO_WINDOW,
        )
        if up_runner.returncode != 0:
            raise RuntimeError(f"Could not upload colab_runner.py: {(up_runner.stderr or up_runner.stdout)[-160:]}")

        launcher_path = run_dir / "colab_launcher.py"
        launcher_path.write_text(build_detached_launcher_py(), encoding="utf-8")
        poller_path = run_dir / "colab_poller.py"

        status["last_line"] = f"Launching detached MuJoCo Warp training on {status['gpu']}..."
        _write_status(status_path, status)

        remote_pid = 0
        for launch_attempt in (1, 2, 3):
            lrc, lout = _run_short_colab_exec(base, session_name, launcher_path, timeout_s=60.0)
            m_pid = _LAUNCHED_PID_RE.search(lout)
            if lrc == 0 and m_pid:
                remote_pid = int(m_pid.group(1))
                log_line(f"[colab] Launched detached runner PID {remote_pid} on {status['gpu']}.")
                break
            log_line(f"[colab] Detached launch attempt {launch_attempt}/3 failed (rc={lrc}): {lout[-200:]}")
            time.sleep(3.0)
        if remote_pid <= 0:
            raise RuntimeError("Could not launch detached Colab runner after 3 attempts.")

        status["remote_pid"] = remote_pid
        status["last_line"] = f"Running MuJoCo Warp training on {status['gpu']}..."
        _write_status(status_path, status)

        def _poll_once(offset: int, pid: int) -> dict | None:
            poller_path.write_text(build_poll_snippet_py(offset, pid), encoding="utf-8")
            prc, pout = _run_short_colab_exec(base, session_name, poller_path, timeout_s=POLL_CMD_TIMEOUT_S)
            m_json = _POLL_JSON_RE.search(pout)
            if not m_json:
                snippet = (pout.strip().splitlines() or [f"rc={prc}"])[-1]
                raise RuntimeError(snippet)
            return json.loads(m_json.group(1))

        exit_code, stalled = _poll_detached_colab(
            _poll_once,
            remote_pid=remote_pid,
            meta=meta,
            status=status,
            status_path=status_path,
            log_line=log_line,
        )
        if stalled:
            raise RuntimeError(f"Colab session stalled with no output for {int(EXEC_SILENCE_TIMEOUT_S // 60)} min.")

        # 4. Download packaged zip and unpack into unite/cloud_runs/{run_id}/.
        local_zip = run_dir / f"{run_id}.zip"
        status["last_line"] = "Downloading trained brain and eval artifacts..."
        _write_status(status_path, status)
        dl = subprocess.run(
            [*base, "download", "-s", session_name, f"/content/{run_id}.zip", str(local_zip)],
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            timeout=300,
            creationflags=NO_WINDOW,
        )
        if dl.returncode == 0 and local_zip.is_file():
            with zipfile.ZipFile(local_zip, "r") as zf:
                zf.extractall(run_dir)
            log_line(f"[colab] Downloaded and extracted {local_zip.name} ({local_zip.stat().st_size:,} bytes).")
        else:
            log_line(f"[colab] Download failed: {(dl.stderr or dl.stdout)[-200:]}")
            if exit_code == 0:
                exit_code = 3
    except Exception as exc:
        log_line(f"[colab] ERROR: {exc}")
        status["last_line"] = f"Error: {str(exc)[:180]}"
        exit_code = 1
    finally:
        # 5. ALWAYS release the Colab VM so idle compute units never leak.
        if allocated_gpu:
            try:
                subprocess.run(
                    [*base, "stop", "-s", session_name],
                    stdin=subprocess.DEVNULL,
                    capture_output=True,
                    text=True,
                    timeout=60,
                    creationflags=NO_WINDOW,
                )
                log_line(f"[colab] Stopped session '{session_name}' cleanly.")
            except (OSError, subprocess.SubprocessError) as exc:
                log_line(f"[colab] Warning: stop failed for '{session_name}': {exc}")
        ended = now_utc()
        status["status"] = "finished"
        status["exit_code"] = exit_code
        status["ended_at"] = iso(ended)
        if exit_code == 0:
            status["last_line"] = f"Finished on {status.get('gpu') or 'Colab GPU'}"
        _write_status(status_path, status)
        _write_summary(run_dir, meta, exit_code, started, ended, tail)
        # Refresh live CU balance cache after teardown.
        get_usage(timeout=15.0)
    return exit_code


def _spawn_detached(argv: list[str]) -> int:
    """Spawn a detached local supervisor that survives parent process-tree kills (e.g. `run-dev.ps1 -Stop`)."""
    if os.name == "nt":
        # Break the Windows ParentProcessId chain AND try CREATE_BREAKAWAY_FROM_JOB so closing/killing
        # the dev server's job object cannot terminate a live Colab GPU supervisor.
        trampoline = (
            "import json, subprocess, sys; "
            "argv = json.loads(sys.argv[1]); cwd = sys.argv[2]; "
            "base = subprocess.CREATE_NEW_PROCESS_GROUP | subprocess.DETACHED_PROCESS | subprocess.CREATE_NO_WINDOW; "
            "breakaway = 0x01000000; "
            "kw = dict(cwd=cwd, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, close_fds=True); "
            "p = None\n"
            "try:\n"
            "    p = subprocess.Popen(argv, creationflags=base | breakaway, **kw)\n"
            "except OSError:\n"
            "    p = subprocess.Popen(argv, creationflags=base, **kw)\n"
            "print(p.pid)"
        )
        res = subprocess.run(
            [sys.executable, "-c", trampoline, json.dumps(argv), str(REPO)],
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            timeout=15,
            creationflags=NO_WINDOW,
        )
        if res.returncode != 0 or not (res.stdout or "").strip().splitlines():
            raise RuntimeError(f"Could not spawn detached Colab supervisor: {(res.stderr or res.stdout)[-200:]}")
        return int(res.stdout.strip().splitlines()[-1])
    proc = subprocess.Popen(
        argv,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        cwd=str(REPO),
        start_new_session=True,
    )
    return proc.pid


def _read_poller_state(run_dir: Path) -> tuple[int, int]:
    """Recover `(offset, remote_pid)` saved in `colab_poller.py`, or `(0, 0)` when absent."""
    poller_path = run_dir / "colab_poller.py"
    if not poller_path.is_file():
        return 0, 0
    try:
        src = poller_path.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return 0, 0
    m_off = re.search(r"^offset\s*=\s*(\d+)", src, re.M)
    m_pid = re.search(r"^pid\s*=\s*(\d+)", src, re.M)
    return (int(m_off.group(1)) if m_off else 0, int(m_pid.group(1)) if m_pid else 0)


def resume_run(run_id: str) -> int:
    """Re-attach to an already-running remote Colab GPU session, finish polling, download artifacts, and stop the VM."""
    run_dir = CLOUD_RUNS / run_id
    meta_path = run_dir / "colab_meta.json"
    status_path = run_dir / "colab_status.json"
    if not meta_path.is_file() or not status_path.is_file():
        return 2
    meta = json.loads(meta_path.read_text(encoding="utf-8"))
    status = json.loads(status_path.read_text(encoding="utf-8"))
    slug = str(meta.get("slug") or status.get("slug") or "run")
    log_path = run_dir / f"{slug}.log"
    poller_path = run_dir / "colab_poller.py"
    session_name = str(status.get("session") or "")
    started_raw = status.get("started_at")
    try:
        started = (
            dt.datetime.fromisoformat(re.sub(r"(\.\d{6})\d+", r"\1", str(started_raw).replace("Z", "+00:00")))
            if started_raw
            else now_utc()
        )
    except ValueError:
        started = now_utc()
    poller_offset, poller_pid = _read_poller_state(run_dir)
    remote_pid = int(status.get("remote_pid") or poller_pid or 0)
    cmd = find_colab_cmd()
    auth_mode = detect_auth_mode()
    if not cmd or not auth_mode or not session_name or remote_pid <= 0:
        return 2

    status["pid"] = os.getpid()
    status["remote_pid"] = remote_pid
    status["status"] = "running"
    _write_status(status_path, status)

    base = [*cmd, "--auth", auth_mode]
    tail: list[str] = []
    exit_code = 1

    def log_line(line: str) -> None:
        clean = line.rstrip("\r\n")
        tail.append(clean)
        if len(tail) > 120:
            del tail[:40]
        with log_path.open("a", encoding="utf-8", errors="replace") as lf:
            lf.write(clean + "\n")

    def _poll_once(offset: int, pid: int) -> dict | None:
        poller_path.write_text(build_poll_snippet_py(offset, pid), encoding="utf-8")
        prc, pout = _run_short_colab_exec(base, session_name, poller_path, timeout_s=POLL_CMD_TIMEOUT_S)
        m_json = _POLL_JSON_RE.search(pout)
        if not m_json:
            snippet = (pout.strip().splitlines() or [f"rc={prc}"])[-1]
            raise RuntimeError(snippet)
        return json.loads(m_json.group(1))

    try:
        log_line(f"[colab] Re-attached supervisor PID {os.getpid()} to remote PID {remote_pid} at offset {poller_offset}.")
        exit_code, stalled = _poll_detached_colab(
            _poll_once,
            remote_pid=remote_pid,
            meta=meta,
            status=status,
            status_path=status_path,
            log_line=log_line,
            initial_offset=poller_offset,
        )
        if stalled:
            raise RuntimeError(f"Colab session stalled with no output for {int(EXEC_SILENCE_TIMEOUT_S // 60)} min.")

        local_zip = run_dir / f"{run_id}.zip"
        status["last_line"] = "Downloading trained brain and eval artifacts..."
        _write_status(status_path, status)
        dl = subprocess.run(
            [*base, "download", "-s", session_name, f"/content/{run_id}.zip", str(local_zip)],
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            timeout=300,
            creationflags=NO_WINDOW,
        )
        if dl.returncode == 0 and local_zip.is_file():
            with zipfile.ZipFile(local_zip, "r") as zf:
                zf.extractall(run_dir)
            log_line(f"[colab] Downloaded and extracted {local_zip.name} ({local_zip.stat().st_size:,} bytes).")
        else:
            log_line(f"[colab] Download failed: {(dl.stderr or dl.stdout)[-200:]}")
            if exit_code == 0:
                exit_code = 3
    except Exception as exc:  # noqa: BLE001
        log_line(f"[colab] ERROR: {exc}")
        status["last_line"] = f"Error: {str(exc)[:180]}"
        exit_code = 1
    finally:
        try:
            subprocess.run(
                [*base, "stop", "-s", session_name],
                stdin=subprocess.DEVNULL,
                capture_output=True,
                text=True,
                timeout=60,
                creationflags=NO_WINDOW,
            )
            log_line(f"[colab] Stopped session '{session_name}' cleanly.")
        except (OSError, subprocess.SubprocessError) as exc:
            log_line(f"[colab] Warning: stop failed for '{session_name}': {exc}")
        ended = now_utc()
        status["status"] = "finished"
        status["exit_code"] = exit_code
        status["ended_at"] = iso(ended)
        if exit_code == 0:
            status["last_line"] = f"Finished on {status.get('gpu') or 'Colab GPU'}"
        _write_status(status_path, status)
        _write_summary(run_dir, meta, exit_code, started, ended, tail)
        get_usage(timeout=15.0)
    return exit_code


def reattach_detached_run(run_id: str) -> dict | None:
    """Probe a remote Colab session whose local supervisor died; spawn a `resume` supervisor if still alive/done."""
    run_dir = CLOUD_RUNS / run_id
    meta_path = run_dir / "colab_meta.json"
    status_path = run_dir / "colab_status.json"
    if not meta_path.is_file() or not status_path.is_file():
        return None
    status = json.loads(status_path.read_text(encoding="utf-8"))
    session = str(status.get("session") or "")
    poller_offset, poller_pid = _read_poller_state(run_dir)
    remote_pid = int(status.get("remote_pid") or poller_pid or 0)
    cmd = find_colab_cmd()
    auth_mode = detect_auth_mode()
    if not cmd or not auth_mode or not session or remote_pid <= 0:
        return None

    poller_path = run_dir / "colab_poller.py"
    if not poller_path.is_file():
        poller_path.write_text(build_poll_snippet_py(poller_offset, remote_pid), encoding="utf-8")
    base = [*cmd, "--auth", auth_mode]
    prc, pout = _run_short_colab_exec(base, session, poller_path, timeout_s=POLL_CMD_TIMEOUT_S)
    m_json = _POLL_JSON_RE.search(pout)
    if prc != 0 or not m_json:
        return None
    snap = json.loads(m_json.group(1))
    if not (snap.get("alive") or snap.get("done")):
        return None

    resume_cmd = [sys.executable, str(Path(__file__).resolve()), "resume", "--run-id", run_id]
    sup_pid = _spawn_detached(resume_cmd)
    status["pid"] = sup_pid
    status["remote_pid"] = remote_pid
    _write_status(status_path, status)
    return {"run_id": run_id, "pid": sup_pid, "session": session}


def launch_detached_run(
    *,
    run_id: str,
    slug: str,
    creature: str,
    skill: str,
    behaviour: str | None,
    title: str,
    cpu_flags: list[str],
    seed_local: Path | None = None,
    skill_spec_local: Path | None = None,
    warp_iters: int = 1200,
    gpu_order: list[str] | None = None,
    tool_files: list[Path] | None = None,
) -> dict:
    """Spawn a detached local supervisor process that runs the full Colab GPU job lifecycle. `tool_files`: local
    unite/tools files to train with instead of GitHub's; the run folder keeps the copies it used."""
    run_dir = CLOUD_RUNS / run_id
    run_dir.mkdir(parents=True, exist_ok=True)
    kept = []
    for f in tool_files or []:
        (run_dir / "tool_files").mkdir(exist_ok=True)
        kept.append(str(shutil.copy2(f, run_dir / "tool_files" / f.name)))
    meta = {
        "run_id": run_id,
        "slug": slug,
        "job_id": f"factory_colab_{slug}",
        "creature": creature,
        "skill": skill,
        "behaviour": behaviour,
        "title": title,
        "cpu_flags": cpu_flags,
        "seed_local": str(seed_local) if seed_local and seed_local.is_file() else None,
        "skill_spec_local": str(skill_spec_local) if skill_spec_local and skill_spec_local.is_file() else None,
        "warp_iters": warp_iters,
        "num_envs": 4096,
        "steps": 24,
        "gpu_order": gpu_order or ["A100", "L4", "T4"],
        "tool_files": kept,
    }
    meta_path = run_dir / "colab_meta.json"
    meta_path.write_text(json.dumps(meta, indent=2), encoding="utf-8")

    # Pre-create initial running status so an immediate UI poll sees it right away.
    status_path = run_dir / "colab_status.json"
    supervise_cmd = [sys.executable, str(Path(__file__).resolve()), "supervise", "--meta", str(meta_path)]
    sup_pid = _spawn_detached(supervise_cmd)
    _write_status(
        status_path,
        {
            "run_id": run_id,
            "slug": slug,
            "session": re.sub(r"[^a-zA-Z0-9_-]", "-", f"unite-{run_id}")[:48],
            "creature": creature,
            "skill": skill,
            "behaviour": behaviour,
            "title": title,
            "device": "colab_gpu",
            "status": "running",
            "pid": sup_pid,
            "started_at": iso(now_utc()),
            "ended_at": None,
            "exit_code": None,
            "gpu": None,
            "iter": 0,
            "iters": warp_iters,
            "last_line": "Launching Colab GPU supervisor...",
            "out": f"../cloud_runs/{run_id}/{slug}",
        },
    )
    return {"run_id": run_id, "pid": sup_pid, "meta_path": str(meta_path)}


def stop_run(run_id: str) -> dict:
    """Stop a running Colab factory job and release its remote Colab VM."""
    run_dir = CLOUD_RUNS / run_id
    status_path = run_dir / "colab_status.json"
    if not status_path.is_file():
        return {"ok": False, "message": f"No colab_status.json for {run_id}"}
    status = json.loads(status_path.read_text(encoding="utf-8"))
    session = status.get("session")
    pid = status.get("pid")
    cmd = find_colab_cmd()
    auth_mode = detect_auth_mode()
    if cmd and auth_mode and session:
        try:
            subprocess.run(
                [*cmd, "--auth", auth_mode, "stop", "-s", session],
                stdin=subprocess.DEVNULL,
                capture_output=True,
                text=True,
                timeout=30,
                creationflags=NO_WINDOW,
            )
        except (OSError, subprocess.SubprocessError) as exc:
            print(f"[colab] Warning: failed to stop Colab session '{session}': {exc}", file=sys.stderr)
    if pid and _pid_alive(pid):
        try:
            if os.name == "nt":
                subprocess.run(
                    ["taskkill", "/F", "/T", "/PID", str(pid)],
                    stdin=subprocess.DEVNULL,
                    capture_output=True,
                    timeout=10,
                    creationflags=NO_WINDOW,
                )
            else:
                os.kill(pid, 15)
        except (OSError, subprocess.SubprocessError) as exc:
            print(f"[colab] Warning: failed to terminate supervisor PID {pid}: {exc}", file=sys.stderr)
    status.update({"status": "finished", "exit_code": 130, "ended_at": iso(now_utc()), "last_line": "Stopped by owner"})
    _write_status(status_path, status)
    return {"ok": True, "run_id": run_id, "session": session}


def run_benchmark_probe(creature: str, skill: str, seconds: int = 60, gpu_order: list[str] | None = None) -> dict:
    """Run a short headless MuJoCo Warp throughput probe on Colab GPU and release the VM immediately."""
    cmd = find_colab_cmd()
    auth_mode = detect_auth_mode()
    if not cmd or not auth_mode:
        return {"status": "unavailable", "hardware": "Google Colab GPU", "note": f"Not signed in. Run: {ADC_LOGIN_CMD}"}

    base = [*cmd, "--auth", auth_mode]
    session_name = f"unite-bench-{dt.datetime.now().strftime('%H%M%S')}"
    allocated = None
    probe_script = f'''import csv, os, shutil, subprocess, time
from pathlib import Path

REPO = Path("/content/PoPunkouterSoftware")
gpu = subprocess.run(
    "nvidia-smi --query-gpu=name --format=csv,noheader", shell=True, capture_output=True, text=True
).stdout.strip().splitlines()
print("BENCH_GPU:" + (gpu[0].strip() if gpu else "Colab GPU"), flush=True)
if not REPO.is_dir():
    subprocess.run("git clone --depth 1 {REPO_URL} /content/PoPunkouterSoftware", shell=True, check=True)
else:
    subprocess.run("git pull --ff-only", shell=True, cwd=REPO, check=False)
if not shutil.which("uv"):
    subprocess.run("pip install -q uv", shell=True, check=True)
out = Path("/content/bench_out")
shutil.rmtree(out, ignore_errors=True)
t0 = time.monotonic()
proc = subprocess.Popen(
    "{UV_WARP_ARGS} python -u unite_train.py --creature {creature} --skill {skill} --app UNITE "
    "--backend warp --num-envs 4096 --steps 24 --iters 400 --curriculum staged --out /content/bench_out",
    shell=True, cwd=REPO / "unite" / "tools", stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
)
iters, steps, t_first = 0, 0, None
assert proc.stdout is not None
for line in proc.stdout:
    if "iter " in line and "/" in line:
        if t_first is None:
            t_first = time.monotonic()
        if time.monotonic() - t_first >= {int(seconds)}:
            proc.terminate()
            break
    if time.monotonic() - t0 >= {int(seconds) + 240}:
        proc.terminate()
        break
proc.wait(timeout=30)
csv_p = out / "train_log.csv"
elapsed = max(1.0, time.monotonic() - (t_first or t0))
if csv_p.is_file():
    with csv_p.open() as f:
        for row in csv.DictReader(f):
            for k in ("iter", "iteration"):
                if row.get(k): iters = max(iters, int(float(row[k])))
            for k in ("steps", "env_steps", "total_steps"):
                if row.get(k): steps = max(steps, int(float(row[k])))
            for k in ("elapsed_s", "wall_s", "time_s"):
                if row.get(k): elapsed = max(elapsed, float(row[k]))
if steps == 0 and iters > 0:
    steps = iters * 4096 * 24
print(f"BENCH_RESULT:{{iters}}|{{steps}}|{{elapsed:.2f}}", flush=True)
'''
    try:
        prov_env = {**os.environ, "COLAB_CLI_ASSIGN_RETRIES": "0", "COLAB_CLI_REQUEST_TIMEOUT": "35"}
        for gpu in gpu_order or ["A100", "L4", "T4"]:
            r = subprocess.run(
                [*base, "new", "-s", session_name, "--gpu", gpu],
                stdin=subprocess.DEVNULL,
                capture_output=True,
                text=True,
                timeout=50,
                env=prov_env,
                creationflags=NO_WINDOW,
            )
            if r.returncode == 0:
                allocated = gpu
                break
        if not allocated:
            return {
                "status": "failed",
                "hardware": "Google Colab GPU",
                "note": "Could not allocate a Colab A100, L4, or T4 runtime.",
            }
        if allocated == "T4":
            probe_script = probe_script.replace("--num-envs 4096", "--num-envs 2048").replace(
                "iters * 4096 * 24", "iters * 2048 * 24"
            )
        with tempfile.NamedTemporaryFile("w", suffix=".py", delete=False, encoding="utf-8") as tf:
            tf.write(probe_script)
            tmp_script = Path(tf.name)
        try:
            ex = subprocess.run(
                [*base, "exec", "-s", session_name, "--timeout", "0", "-f", str(tmp_script)],
                stdin=subprocess.DEVNULL,
                capture_output=True,
                text=True,
                timeout=seconds + 420,
                creationflags=NO_WINDOW,
            )
        finally:
            tmp_script.unlink(missing_ok=True)
        out_text = (ex.stdout or "") + "\n" + (ex.stderr or "")
        hw = f"Colab {allocated}"
        iters, steps, elapsed = 0, 0, float(seconds)
        for line in out_text.splitlines():
            if line.startswith("BENCH_GPU:"):
                hw = f"{line.split(':', 1)[1].strip()} (Colab Pro+)"
            elif line.startswith("BENCH_RESULT:"):
                parts = line.split(":", 1)[1].strip().split("|")
                if len(parts) == 3:
                    iters, steps, elapsed = int(parts[0]), int(parts[1]), float(parts[2])
        if steps <= 0:
            tail = " | ".join(line.strip() for line in out_text.splitlines() if line.strip())[-240:]
            return {"status": "failed", "hardware": hw, "note": f"Colab Warp probe completed 0 steps. {tail}"}
        return {
            "status": "ok",
            "hardware": hw,
            "duration_s": elapsed,
            "steps": steps,
            "iters": iters,
            "note": f"Headless Colab CLI ({allocated}) MuJoCo Warp probe.",
        }
    except Exception as exc:
        return {"status": "failed", "hardware": "Google Colab GPU", "note": str(exc)[:220]}
    finally:
        if allocated:
            try:
                subprocess.run(
                    [*base, "stop", "-s", session_name],
                    stdin=subprocess.DEVNULL,
                    capture_output=True,
                    timeout=60,
                    creationflags=NO_WINDOW,
                )
            except (OSError, subprocess.SubprocessError) as exc:
                print(f"[colab] Warning: benchmark probe stop failed for '{session_name}': {exc}", file=sys.stderr)
        get_usage(timeout=15.0)


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    sub = ap.add_subparsers(dest="cmd", required=True)

    p_usage = sub.add_parser("usage", help="Query live Colab Compute Units balance and burn rate")
    p_usage.add_argument("--json", action="store_true")

    p_sup = sub.add_parser("supervise", help="Run a Colab GPU training session from a meta JSON file")
    p_sup.add_argument("--meta", type=Path, required=True)

    p_stop = sub.add_parser("stop", help="Stop a running Colab factory job")
    p_stop.add_argument("--run-id", required=True)

    p_resume = sub.add_parser("resume", help="Re-attach supervisor to a running Colab GPU session")
    p_resume.add_argument("--run-id", required=True)

    p_probe = sub.add_parser("probe", help="Run a short headless Colab GPU benchmark probe")
    p_probe.add_argument("--model", required=True)
    p_probe.add_argument("--skill", required=True)
    p_probe.add_argument("--seconds", type=int, default=60)

    args = ap.parse_args(argv)
    if args.cmd == "usage":
        data = get_usage()
        if args.json:
            print(json.dumps(data))
        else:
            if data.get("authenticated"):
                print(
                    f"Balance: {data['balance_cu']:.2f} CU | Rate: {data['rate_cu_per_hr']:.2f}/hr "
                    f"| Active: {data['active_assignments']}"
                )
            else:
                print(data.get("error") or "Not authenticated")
        return 0 if data.get("authenticated") else 1
    if args.cmd == "supervise":
        return supervise_run(args.meta)
    if args.cmd == "stop":
        res = stop_run(args.run_id)
        print(json.dumps(res))
        return 0 if res.get("ok") else 1
    if args.cmd == "resume":
        return resume_run(args.run_id)
    if args.cmd == "probe":
        print(json.dumps(run_benchmark_probe(args.model, args.skill, args.seconds)))
        return 0
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
