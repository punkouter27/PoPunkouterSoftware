"""Generate or run a UNITE MuJoCo Warp GPU training command on a Google Colab Pro+/Ultra GPU runtime.

Uses the proven uv + Python 3.12 + PyTorch 2.14.1+cu130 + MuJoCo Warp 4.1.0 recipe (verified at
~105k steps/sec on Colab Pro+ NVIDIA A100-SXM4-40GB). Exports a downloadable zip of the trained
ONNX brain, 10-corner eval, training card, and speed.json (and optionally syncs to GCS).

Usage:
    python scripts/gcp/colab_train_launcher.py --creature kim --skill stand --iters 300
    python scripts/gcp/colab_train_launcher.py --creature unitree_r1_a5 --skill walk --notebook out.ipynb
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
from pathlib import Path

REPO_URL = "https://github.com/punkouter27/PoPunkouterSoftware.git"
DEFAULT_BUCKET = "gs://po-rl-training-7106-jobs"

UV_WARP_ARGS = (
    'uv run --no-project --python 3.12 '
    '--with mujoco==4.1.0 '
    '--with mujoco-warp==4.1.0 '
    '--with warp-lang==1.19.0 '
    '--with numpy==2.5.5 '
    '--with onnx==1.23.2 '
    '--with onnxruntime==1.32.0 '
    '--with torch==2.14.1+cu130 '
    '--extra-index-url https://download.pytorch.org/whl/cu130 '
    '--index-strategy unsafe-best-match'
)


def build_colab_script(
    creature: str,
    skill: str,
    iters: int = 1200,
    num_envs: int = 4096,
    steps: int = 24,
    run_id: str | None = None,
    bucket: str = DEFAULT_BUCKET,
    resume_from: str = "",
    extra_flags: str = "",
) -> tuple[str, str]:
    """Returns (run_id, python_cell_source) for running UNITE GPU training in a Colab GPU runtime."""
    rid = run_id or f"colab_{creature}_{skill}_{dt.datetime.now().strftime('%Y%m%d_%H%M%S')}"
    out_rel = f"../cloud_runs/{rid}/{creature}_{skill}"
    resume_flag = (
        f" --resume-from {resume_from.strip()} --reset-optimizer --curriculum full"
        if resume_from.strip()
        else " --curriculum staged"
    )
    flags = f" {extra_flags.strip()}" if extra_flags.strip() else ""
    cell = f'''# UNITE GPU training on Google Colab Pro+/Ultra (MuJoCo Warp · verified ~105k steps/s on A100)
import json, os, shutil, subprocess, zipfile
from pathlib import Path

RUN_ID = "{rid}"
BUCKET = "{bucket}"
REPO_DIR = Path("/content/PoPunkouterSoftware")

def sh(cmd, cwd=None, check=True):
    print(f"$ {{cmd}}", flush=True)
    return subprocess.run(cmd, shell=True, cwd=str(cwd) if cwd else None, check=check)

sh("nvidia-smi --query-gpu=name,memory.total,driver_version --format=csv,noheader")
if not REPO_DIR.is_dir():
    sh(f"git clone --depth 1 {REPO_URL} {{REPO_DIR}}")
else:
    sh("git pull --ff-only", cwd=REPO_DIR)

if not shutil.which("uv"):
    sh("pip install -q uv")

tools = REPO_DIR / "unite" / "tools"
out_dir = (tools / "{out_rel}").resolve()
out_dir.mkdir(parents=True, exist_ok=True)

train_cmd = (
    "{UV_WARP_ARGS} "
    f"python -u unite_train.py "
    f"--creature {creature} --skill {skill} --app UNITE --backend warp "
    f"--num-envs {num_envs} --steps {steps} --iters {iters}"
    f"{resume_flag} --ckpt-every 100 --out {out_rel}{flags}"
)
res = sh(train_cmd, cwd=tools, check=False)
print(f"Training exited with code {{res.returncode}}", flush=True)

eval_path = out_dir / "eval.json"
if eval_path.is_file():
    ev = json.loads(eval_path.read_text(encoding="utf-8"))
    passed = sum(1 for v in ev.values() if isinstance(v, dict) and v.get("pass"))
    total = sum(1 for v in ev.values() if isinstance(v, dict) and "pass" in v)
    print(f"EVAL_SUMMARY: {{passed}}/{{total}} corners passed", flush=True)

zip_path = Path(f"/content/{{RUN_ID}}.zip")
with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as zf:
    for p in sorted(out_dir.rglob("*")):
        if p.is_file():
            zf.write(p, p.relative_to(out_dir.parent))
print(f"PACKAGED: {{zip_path}} ({{zip_path.stat().st_size:,}} bytes)", flush=True)

# Optional: download zip directly to browser Downloads folder in interactive Colab
if os.environ.get("UNITE_COLAB_DOWNLOAD", "1") == "1":
    try:
        from google.colab import files
        files.download(str(zip_path))
    except Exception as exc:
        print(f"Download skipped: {{exc}}", flush=True)

# Optional: upload artifacts to GCS when authenticated so UNITE factory ingests automatically
if os.environ.get("UNITE_UPLOAD_GCS", "0") == "1":
    dst = f"{{BUCKET}}/jobs/{{RUN_ID}}/unite/cloud_runs/{{RUN_ID}}/{creature}_{skill}"
    sh(f"gsutil -m rsync -r {{out_dir}} {{dst}}", check=False)
'''
    return rid, cell


def write_notebook(path: Path, cell_source: str) -> None:
    nb = {
        "nbformat": 4,
        "nbformat_minor": 5,
        "metadata": {
            "colab": {"provenance": [], "gpuType": "A100"},
            "kernelspec": {"display_name": "Python 3", "name": "python3"},
            "accelerator": "GPU",
        },
        "cells": [
            {
                "cell_type": "code",
                "execution_count": None,
                "metadata": {},
                "outputs": [],
                "source": cell_source.splitlines(keepends=True),
            }
        ],
    }
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(nb, indent=2), encoding="utf-8")


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--creature", required=True)
    ap.add_argument("--skill", required=True)
    ap.add_argument("--iters", type=int, default=1200)
    ap.add_argument("--num-envs", type=int, default=4096)
    ap.add_argument("--steps", type=int, default=24)
    ap.add_argument("--run-id", default=None)
    ap.add_argument("--resume-from", default="", help="Optional checkpoint .pt path to warm-start from")
    ap.add_argument("--extra-flags", default="")
    ap.add_argument("--notebook", type=Path, default=None, help="Write a ready-to-open Colab .ipynb file")
    args = ap.parse_args(argv)

    run_id, cell = build_colab_script(
        args.creature,
        args.skill,
        iters=args.iters,
        num_envs=args.num_envs,
        steps=args.steps,
        run_id=args.run_id,
        resume_from=args.resume_from,
        extra_flags=args.extra_flags,
    )
    if args.notebook:
        write_notebook(args.notebook, cell)
        print(f"Wrote Colab GPU notebook for {run_id}: {args.notebook}")
    else:
        print(cell)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
