"""UNITE throughput benchmark runner: runs a short wall-clock probe (default 60s) on a chosen
compute method for a model + skill and reports real steps/sec, projected 10M-step duration, and cost.

Usage:
    python scripts/global/unite_benchmark.py --run --model unitree_r1_a5 --skill stand --method laptop_cpu --seconds 60
"""

from __future__ import annotations

import argparse
import csv
import json
import os
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
TRAINER = REPO / "unite" / "tools" / "unite_train.py"
CLOUD_JOBS = REPO / "scripts" / "gcp" / "cloud_jobs.json"
PROJECTED_FULL_STEPS = 10_000_000

STEP_RE = re.compile(r"steps?[=:\s]+([\d,]+)", re.IGNORECASE)
ITER_RE = re.compile(r"iter\s+(\d+)\s*/\s*(\d+)")


def find_nvidia_gpu() -> str | None:
    exe = shutil.which("nvidia-smi")
    if not exe:
        return None
    try:
        res = subprocess.run(
            [exe, "--query-gpu=name", "--format=csv,noheader"],
            capture_output=True,
            text=True,
            timeout=5,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        if res.returncode == 0 and res.stdout.strip():
            return res.stdout.strip().splitlines()[0].strip()
    except (OSError, subprocess.SubprocessError):
        pass
    return None


def find_trainer_cmd(use_gpu: bool) -> tuple[list[str], str]:
    robottrain = REPO / "scripts" / "global" / ".local" / "envs" / "robottrain" / "Scripts" / "python.exe"
    if robottrain.is_file() and not use_gpu:
        return [str(robottrain), "-u", str(TRAINER)], "robottrain venv"
    uv = shutil.which("uv")
    if uv:
        if use_gpu:
            pins = json.loads((REPO / "unite" / "python-pins.json").read_text(encoding="utf-8"))["packages"]
            with_pkgs = [
                *[f"{n}=={pins[n]}" for n in ("mujoco", "mujoco-warp", "warp-lang", "numpy", "onnx", "onnxruntime")],
                f"torch=={pins['torch']}+{pins['torch-cuda-tag']}",
            ]
            return [
                uv,
                "run",
                "--no-project",
                "--python",
                "3.12",
                *[arg for p in with_pkgs for arg in ("--with", p)],
                "--extra-index-url",
                f"https://download.pytorch.org/whl/{pins['torch-cuda-tag']}",
                "--index-strategy",
                "unsafe-best-match",
                "python",
                "-u",
                str(TRAINER),
            ], "uv warp"
        return [uv, "run", "--script", str(TRAINER)], "uv script"
    return [sys.executable, "-u", str(TRAINER)], "system python"


def parse_train_log_csv(csv_path: Path) -> tuple[int, int, float]:
    """Return (iterations, total_steps, elapsed_s) from unite_train.py's train_log.csv."""
    if not csv_path.is_file():
        return 0, 0, 0.0
    iters, steps, elapsed = 0, 0, 0.0
    try:
        with csv_path.open("r", encoding="utf-8", errors="replace", newline="") as f:
            reader = csv.DictReader(f)
            for row in reader:
                for k in ("iter", "iteration"):
                    if row.get(k):
                        try:
                            iters = max(iters, int(float(row[k])))
                        except ValueError:
                            pass
                for k in ("steps", "env_steps", "total_steps"):
                    if row.get(k):
                        try:
                            steps = max(steps, int(float(row[k])))
                        except ValueError:
                            pass
                for k in ("elapsed_s", "wall_s", "time_s"):
                    if row.get(k):
                        try:
                            elapsed = max(elapsed, float(row[k]))
                        except ValueError:
                            pass
    except OSError:
        pass
    return iters, steps, elapsed


def build_result(
    *,
    method: str,
    status: str,
    hardware: str,
    duration_s: float = 0.0,
    steps: int = 0,
    iters: int = 0,
    cost_per_hour: float = 0.0,
    note: str = "",
) -> dict:
    sps = (steps / duration_s) if (status == "ok" and duration_s > 0 and steps > 0) else 0.0
    proj_min = round((PROJECTED_FULL_STEPS / sps) / 60.0, 1) if sps > 0 else None
    proj_cost = round((proj_min / 60.0) * cost_per_hour, 2) if proj_min is not None else None
    return {
        "method": method,
        "status": status,
        "hardware": hardware,
        "duration_seconds": round(duration_s, 1),
        "steps_completed": int(steps),
        "steps_per_second": round(sps, 1),
        "iterations_completed": int(iters),
        "projected_full_steps": PROJECTED_FULL_STEPS,
        "projected_full_minutes": proj_min,
        "cost_per_hour_usd": cost_per_hour,
        "projected_full_cost_usd": proj_cost,
        "note": note,
    }


def run_local(model: str, skill: str, seconds: int, use_gpu: bool) -> dict:
    method = "laptop_gpu" if use_gpu else "laptop_cpu"
    gpu_name = find_nvidia_gpu()
    if use_gpu and not gpu_name:
        return build_result(
            method=method,
            status="unavailable",
            hardware=f"{platform.machine()} (no NVIDIA GPU)",
            note="No NVIDIA GPU detected on this laptop (nvidia-smi unavailable).",
        )
    if not TRAINER.is_file():
        return build_result(
            method=method,
            status="failed",
            hardware=gpu_name or platform.processor() or platform.machine(),
            note=f"Trainer not found at {TRAINER}",
        )

    num_envs = 4096 if use_gpu else max(4, min(16, os.cpu_count() or 8))
    rollout_steps = 24 if use_gpu else 64
    base_cmd, runtime_tag = find_trainer_cmd(use_gpu)
    cpu_label = f"{platform.machine()} · {os.cpu_count() or '?'} cores ({runtime_tag})"
    hardware = gpu_name if use_gpu and gpu_name else cpu_label

    with tempfile.TemporaryDirectory(prefix="unite_bench_") as tmp:
        out_dir = Path(tmp) / "run"
        out_dir.mkdir(parents=True, exist_ok=True)
        cmd = base_cmd + [
            "--creature",
            model,
            "--skill",
            skill,
            "--iters",
            "99999",
            "--num-envs",
            str(num_envs),
            "--steps",
            str(rollout_steps),
            "--out",
            str(out_dir),
            "--ckpt-every",
            "99999",
        ]
        if use_gpu:
            cmd += ["--backend", "warp"]
        else:
            cmd += ["--cpu", "--workers", str(max(1, min(8, os.cpu_count() or 4)))]

        log_path = out_dir / "bench.log"
        t0 = time.monotonic()
        with log_path.open("w", encoding="utf-8") as logf:
            try:
                proc = subprocess.Popen(cmd, cwd=str(TRAINER.parent), stdout=logf, stderr=subprocess.STDOUT)
            except OSError as exc:
                return build_result(
                    method=method, status="failed", hardware=hardware, note=f"Could not start trainer: {exc}"
                )

            # Wait until training starts writing iterations (grace for uv/import startup), then time the probe.
            csv_path = out_dir / "train_log.csv"
            train_started: float | None = None
            max_wait = max(seconds + 90, 150)
            while True:
                now = time.monotonic()
                if proc.poll() is not None:
                    break
                if train_started is None and csv_path.is_file() and csv_path.stat().st_size > 40:
                    train_started = now
                if train_started is not None and (now - train_started) >= seconds:
                    (out_dir / "STOP").write_text("benchmark complete\n", encoding="utf-8")
                    break
                if (now - t0) >= max_wait:
                    (out_dir / "STOP").write_text("benchmark timeout\n", encoding="utf-8")
                    break
                time.sleep(0.5)

            try:
                proc.wait(timeout=20)
            except subprocess.TimeoutExpired:
                proc.terminate()
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()

        wall_s = max(0.1, time.monotonic() - (train_started or t0))
        iters, steps, csv_elapsed = parse_train_log_csv(csv_path)
        log_text = log_path.read_text(encoding="utf-8", errors="replace") if log_path.is_file() else ""

        if iters == 0:
            for line in log_text.splitlines():
                m = ITER_RE.search(line)
                if m:
                    iters = max(iters, int(m.group(1)))
        if steps == 0 and iters > 0:
            steps = iters * num_envs * rollout_steps

        measured_s = csv_elapsed if csv_elapsed > 0.5 else wall_s
        if steps <= 0:
            tail = " | ".join(line.strip() for line in log_text.splitlines()[-4:] if line.strip())
            return build_result(
                method=method,
                status="failed",
                hardware=hardware,
                duration_s=wall_s,
                note=f"No training iterations completed within {seconds}s. {tail[:260]}",
            )

        return build_result(
            method=method,
            status="ok",
            hardware=hardware,
            duration_s=measured_s,
            steps=steps,
            iters=iters,
            cost_per_hour=0.0,
            note=f"{iters} iters · {num_envs} envs x {rollout_steps} steps ({runtime_tag})",
        )


def find_recorded_gcp_cpu_speed(model: str, skill: str) -> dict | None:
    """Best-practice zero-cost lookup: read real measured GCP Spot CPU throughput from cloud_runs/*/speed.json
    or unite/speed/runs.jsonl before ever considering booting a cold cloud VM."""
    matches: list[tuple[int, str, dict]] = []
    cloud_runs = REPO / "unite" / "cloud_runs"
    if cloud_runs.is_dir():
        for sp in cloud_runs.rglob("speed.json"):
            try:
                data = json.loads(sp.read_text(encoding="utf-8"))
            except (OSError, ValueError):
                continue
            if (data.get("machine") or {}).get("kind") != "cloud":
                continue
            sps = float(data.get("steps_per_s") or 0)
            if sps <= 0:
                continue
            c = str(data.get("creature") or "")
            s = str(data.get("skill") or "")
            score = (4 if c == model else 0) + (2 if s == skill else 0)
            if score > 0:
                matches.append((score, str(data.get("finished") or ""), data))

    ledger = REPO / "unite" / "speed" / "runs.jsonl"
    if ledger.is_file():
        for line in ledger.read_text(encoding="utf-8", errors="replace").splitlines():
            if not line.strip():
                continue
            try:
                data = json.loads(line)
            except ValueError:
                continue
            if (data.get("machine") or {}).get("kind") != "cloud":
                continue
            if (data.get("backend") or {}).get("name") != "cpu":
                continue
            sps = float(data.get("steps_per_s") or 0)
            if sps <= 0:
                continue
            c = str(data.get("creature") or "")
            s = str(data.get("skill") or "")
            score = (4 if c == model else 0) + (2 if s == skill else 0)
            if score > 0:
                matches.append((score, str(data.get("finished") or ""), data))

    if not matches:
        return None
    matches.sort(key=lambda x: (x[0], x[1]), reverse=True)
    best = matches[0][2]
    machine = best.get("machine") or {}
    return build_result(
        method="cpu",
        status="ok",
        hardware=str(machine.get("name") or "GCP Spot CPU (c2d-highcpu-8)"),
        duration_s=float(best.get("wall_s") or 0),
        steps=int(best.get("env_steps") or 0),
        iters=0,
        cost_per_hour=0.08,
        note=(
            f"Measured from GCP CPU run {best.get('run_id', 'ledger')} "
            f"({best.get('creature')}/{best.get('skill')}) — zero VM boot cost."
        ),
    )


def run_gcp_cpu(model: str, skill: str, seconds: int) -> dict:
    # Best practice: reuse real measured GCP Spot CPU throughput from speed.json / runs.jsonl first
    # (zero cost, instant, and never interrupts an active training run on po-rl-cpu).
    recorded = find_recorded_gcp_cpu_speed(model, skill)
    if recorded is not None:
        return recorded

    gcloud = shutil.which("gcloud.cmd") or shutil.which("gcloud")
    if not gcloud:
        local_gc = (
            Path(os.environ.get("LOCALAPPDATA", ""))
            / "Google"
            / "Cloud SDK"
            / "google-cloud-sdk"
            / "bin"
            / "gcloud.cmd"
        )
        if local_gc.is_file():
            gcloud = str(local_gc)
    if not gcloud:
        return build_result(
            method="cpu",
            status="unavailable",
            hardware="GCP Spot CPU (c2d-highcpu-8)",
            cost_per_hour=0.08,
            note="gcloud CLI is not installed on this machine.",
        )

    defaults = {}
    if CLOUD_JOBS.is_file():
        try:
            defaults = json.loads(CLOUD_JOBS.read_text(encoding="utf-8")).get("defaults", {})
        except (OSError, ValueError):
            defaults = {}
    project = defaults.get("project", "po-rl-training-7106")
    zone = defaults.get("zone", "us-central1-a")
    vm = defaults.get("cpu_vm", "po-rl-cpu")

    try:
        st = subprocess.run(
            [
                gcloud,
                "compute",
                "instances",
                "describe",
                vm,
                "--project",
                project,
                "--zone",
                zone,
                "--format=value(status)",
            ],
            capture_output=True,
            text=True,
            timeout=20,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        vm_status = (st.stdout or "").strip().upper()
    except (OSError, subprocess.SubprocessError) as exc:
        return build_result(
            method="cpu",
            status="failed",
            hardware=f"GCP {vm}",
            cost_per_hour=0.08,
            note=f"Could not query GCP VM status: {exc}",
        )

    if vm_status == "RUNNING":
        return build_result(
            method="cpu",
            status="unavailable",
            hardware=f"GCP Spot CPU ({vm})",
            cost_per_hour=0.08,
            note=f"{vm} is currently RUNNING a live training job — skipped live probe to protect active training.",
        )

    return build_result(
        method="cpu",
        status="unavailable",
        hardware=f"GCP Spot CPU ({vm})",
        cost_per_hour=0.08,
        note=(
            f"{vm} is {vm_status or 'TERMINATED'} with no prior {model} speed record yet "
            "(best practice: avoids booting a cold VM for a short probe)."
        ),
    )


def run_gcp_gpu(model: str, skill: str, seconds: int) -> dict:
    defaults = {}
    if CLOUD_JOBS.is_file():
        try:
            defaults = json.loads(CLOUD_JOBS.read_text(encoding="utf-8")).get("defaults", {})
        except (OSError, ValueError):
            defaults = {}
    if not defaults.get("gpu_enabled", False):
        return build_result(
            method="gpu",
            status="unavailable",
            hardware="GCP Spot GPU (NVIDIA L4/T4/A100)",
            cost_per_hour=0.35,
            note="GCP GPU quota is currently 0 on po-rl-training-7106 (NOT_ENOUGH_USAGE_HISTORY).",
        )
    return build_result(
        method="gpu",
        status="unavailable",
        hardware="GCP Spot GPU (NVIDIA L4)",
        cost_per_hour=0.35,
        note="GCP GPU VM not booted yet; use gcp_queue.py to launch a GPU benchmark run.",
    )


def run_colab_gpu(model: str, skill: str, seconds: int) -> dict:
    sys.path.insert(0, str(REPO / "scripts" / "gcp"))
    try:
        import colab_cli_bridge as COLAB  # noqa: PLC0415
    except ImportError:
        return build_result(
            method="colab_gpu",
            status="unavailable",
            hardware="Google Colab Ultra GPU (L4 / A100)",
            cost_per_hour=0.0,
            note="colab_cli_bridge.py not found.",
        )
    usage = COLAB.get_usage(timeout=15.0)
    if not usage.get("authenticated"):
        return build_result(
            method="colab_gpu",
            status="unavailable",
            hardware="Google Colab Ultra GPU (L4 / A100)",
            cost_per_hour=0.0,
            note=usage.get("error") or f"Sign in once via CLI ({COLAB.ADC_LOGIN_CMD}) or use Copy Colab cell.",
        )
    probe = COLAB.run_benchmark_probe(model, skill, seconds)
    return build_result(
        method="colab_gpu",
        status=str(probe.get("status") or "failed"),
        hardware=str(probe.get("hardware") or "Google Colab GPU"),
        duration_s=float(probe.get("duration_s") or 0.0),
        steps=int(probe.get("steps") or 0),
        iters=int(probe.get("iters") or 0),
        cost_per_hour=0.0,
        note=str(probe.get("note") or ""),
    )


def main() -> int:
    ap = argparse.ArgumentParser(description="UNITE compute throughput benchmark probe")
    ap.add_argument("--run", action="store_true", help="Run a single benchmark probe")
    ap.add_argument("--model", default="unitree_r1_a5")
    ap.add_argument("--skill", default="stand")
    ap.add_argument("--method", required=True, choices=["laptop_gpu", "colab_gpu", "gpu", "cpu", "laptop_cpu"])
    ap.add_argument("--seconds", type=int, default=60)
    args = ap.parse_args()

    secs = max(10, min(300, args.seconds))
    if args.method == "laptop_cpu":
        res = run_local(args.model, args.skill, secs, use_gpu=False)
    elif args.method == "laptop_gpu":
        res = run_local(args.model, args.skill, secs, use_gpu=True)
    elif args.method == "cpu":
        res = run_gcp_cpu(args.model, args.skill, secs)
    elif args.method == "gpu":
        res = run_gcp_gpu(args.model, args.skill, secs)
    else:
        res = run_colab_gpu(args.model, args.skill, secs)

    print("BENCHMARK_JSON:" + json.dumps(res), flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
