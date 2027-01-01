"""Pure, side-effect-minimal helpers extracted from scripts/global/unite_factory.py.

Kept free of global factory state and network/cloud imports so they stay easy to read, test, and reuse.
"""

from __future__ import annotations

import datetime as dt
import re
import shutil
import subprocess

NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)
RUN_ID = re.compile(r"^(?P<job>.+)_(?P<stamp>\d{8}_\d{6})$")
ITER_LINE = re.compile(r"iter\s+(\d+)/(\d+)")

# Speed rank of UNITE backends (fastest first):
# Colab Ultra GPU > Laptop NVIDIA GPU > GCP Spot GPU > GCP Spot CPU > Laptop CPU.
DEVICE_SPEED_ORDER = ("colab_gpu", "laptop_gpu", "gpu", "cpu", "laptop_cpu")


def now_utc() -> dt.datetime:
    return dt.datetime.now(dt.timezone.utc)


def iso(t: dt.datetime | None) -> str | None:
    return t.astimezone(dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ") if t else None


def parse_iso(text: str | None) -> dt.datetime | None:
    if not text:
        return None
    try:
        # .NET writes up to 7 fraction digits; Python 3.10's fromisoformat takes at most 6
        return dt.datetime.fromisoformat(re.sub(r"(\.\d{6})\d+", r"\1", text.replace("Z", "+00:00")))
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


def last_iter_line(log_text: str) -> tuple[int | None, int | None, str | None]:
    for line in reversed(log_text.splitlines()):
        m = ITER_LINE.search(line)
        if m:
            return int(m[1]), int(m[2]), line.strip()[:200]
    return None, None, None


def run_cost(seconds: float, device: str, budget: dict) -> float:
    if device in ("colab_gpu", "laptop_gpu", "laptop_cpu"):
        return 0.0
    rate = float(budget.get("gpu_usd_per_hour" if device == "gpu" else "cpu_usd_per_hour", 0.08))
    return round(max(0.0, seconds) / 3600.0 * rate, 4)


def has_local_nvidia_gpu() -> bool:
    """True when this PC has an accessible NVIDIA GPU (false on ARM64/Surface laptops without CUDA)."""
    exe = shutil.which("nvidia-smi")
    if not exe:
        return False
    try:
        res = subprocess.run([exe, "-L"], capture_output=True, text=True, timeout=5, creationflags=NO_WINDOW)
        return res.returncode == 0 and "GPU " in (res.stdout or "")
    except (OSError, subprocess.SubprocessError):
        return False


def pick_fastest_device(
    charter: dict,
    budget: dict,
    est_hours: float,
    *,
    laptop_gpu_ready: bool = False,
    colab_ready: bool = False,
    gcp_gpu_ready: bool = False,
    gcp_cpu_ready: bool = True,
    gcp_cli_ready: bool = True,
    gcp_cpu_reason: str | None = None,
    laptop_cpu_ready: bool = False,
    allowed_override: list[str] | None = None,
) -> tuple[str | None, str]:
    """Pick the fastest available backend allowed by the charter/owner switches and budget caps."""
    raw = allowed_override if allowed_override is not None else charter.get("devices", list(DEVICE_SPEED_ORDER))
    allowed = [d for d in raw if d in DEVICE_SPEED_ORDER]
    if not allowed:
        return None, "no training device enabled in the charter"
    ordered = sorted(set(allowed), key=lambda d: DEVICE_SPEED_ORDER.index(d))
    reasons = []
    for dev in ordered:
        if dev == "laptop_gpu":
            if laptop_gpu_ready:
                return "laptop_gpu", "This laptop (NVIDIA GPU · fastest, free)"
            reasons.append("No NVIDIA GPU on this laptop")
        elif dev == "colab_gpu":
            if colab_ready:
                return "colab_gpu", "Google Colab GPU (fastest cloud, covered by Ultra)"
            reasons.append("Colab GPU not connected")
        elif dev == "gpu":
            est_cost = run_cost(est_hours * 3600.0, "gpu", charter["budget"])
            if not gcp_cli_ready:
                reasons.append("GCP CLI (gcloud) not authenticated")
            elif not gcp_gpu_ready:
                reasons.append("GCP GPU unavailable/quota 0")
            elif (
                budget["day_usd"] + est_cost > budget["day_cap_usd"]
                or budget["month_usd"] + est_cost > budget["month_cap_usd"]
            ):
                reasons.append(f"GCP GPU (~${est_cost:.2f}) exceeds budget")
            else:
                return "gpu", "Google Cloud Spot GPU"
        elif dev == "cpu":
            est_cost = run_cost(est_hours * 3600.0, "cpu", charter["budget"])
            if not gcp_cli_ready:
                reasons.append("GCP CLI (gcloud) not authenticated")
            elif not gcp_cpu_ready:
                reasons.append(gcp_cpu_reason or "GCP CPU VM busy")
            elif (
                budget["day_usd"] + est_cost > budget["day_cap_usd"]
                or budget["month_usd"] + est_cost > budget["month_cap_usd"]
            ):
                reasons.append(f"GCP CPU (~${est_cost:.2f}) exceeds budget")
            else:
                return "cpu", "Google Cloud Spot CPU"
        elif dev == "laptop_cpu":
            if laptop_cpu_ready:
                return "laptop_cpu", "This laptop (CPU · local fallback)"
            reasons.append("Laptop CPU fallback disabled")
    return None, "; ".join(reasons) or "no backend available"


VIRTUAL_OPTIONAL_CORNERS = frozenset({"friction_hi", "payload_hi", "motor_weak", "latency_max", "sensor_noise"})
VIRTUAL_MANDATORY_CORNERS = frozenset({"nominal", "friction_lo", "push", "slope", "rough"})


def grade_eval_corners(ev: dict, creature: str | None = None) -> tuple[int, int, list[str], int, int]:
    """Split eval.json into required vs optional corners for grading.

    Physical R1 (`unitree_r1_a5`) requires all 10 corners. Non-R1 virtual models require their 5 game-world
    corners (`nominal`, `friction_lo`, `push`, `slope`, `rough`) and try the other 5 real-Earth corners as
    non-blocking optional checks (tagged `optional: true` or matched by key).
    """
    rows = {k: v for k, v in (ev or {}).items() if isinstance(v, dict)}
    if not rows:
        return 0, 0, [], 0, 0
    is_r1 = not creature or creature == "unitree_r1_a5"
    has_mandatory = not is_r1 and any(k in VIRTUAL_MANDATORY_CORNERS for k in rows)
    req: dict[str, dict] = {}
    opt: dict[str, dict] = {}
    for k, v in rows.items():
        if not is_r1 and (v.get("optional") or (has_mandatory and k in VIRTUAL_OPTIONAL_CORNERS)):
            opt[k] = v
        else:
            req[k] = v
    req_passed = sum(1 for c in req.values() if c.get("pass"))
    req_failing = [k for k, c in req.items() if not c.get("pass")]
    opt_passed = sum(1 for c in opt.values() if c.get("pass"))
    return req_passed, len(req), req_failing, opt_passed, len(opt)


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
