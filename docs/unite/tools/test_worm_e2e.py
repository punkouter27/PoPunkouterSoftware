# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.1.0",
#   "numpy==2.5.5",
#   "onnx==1.23.2",
#   "onnxruntime==1.32.0",
#   "pillow>=10.0.0",
#   "torch>=2.5.0",
# ]
# ///
"""End-to-end UNITE v3 pipeline test on the 3-segment worm (`worm3`).

Proves the entire UNITE v3 lifecycle start to finish in well under 3 minutes:
  1. Contract, skin.glb, and golden observation verification (`worm3`)
  2. Training with `unite_train.py --creature worm3 --skill crawl --smoke`
  3. Exported ONNX (`policy.onnx`), sidecar (`policy.json`), training card, and 10-corner eval checks
  4. 3D viewer export: reference trajectory (`ref.json`), preview GIF (`preview.gif`), JS runtime, and
     headless MuJoCo 4.1.0 WASM + onnxruntime-web parity check (`scripts/unite-live/verify_run.mjs`)

Usage (from PoPunkouterSoftware repo root):
    uv run docs/unite/tools/test_worm_e2e.py
"""

from __future__ import annotations

import json
import subprocess
import sys
import time
from pathlib import Path

import numpy as np
import onnxruntime as ort

TOOLS = Path(__file__).resolve().parent
UNITE = TOOLS.parent
REPO = UNITE.parents[1]
CREATURE = "worm3"
OUT_DIR = UNITE / "behaviour_runs" / "worm3_e2e"
BUDGET_S = 180.0


def run_step(label: str, cmd: list[str], cwd: Path = REPO) -> float:
    t0 = time.perf_counter()
    print(f"\n=== {label} ===", flush=True)
    r = subprocess.run(cmd, cwd=cwd, text=True, capture_output=True, encoding="utf-8", errors="replace")
    dt = time.perf_counter() - t0
    if r.stdout.strip():
        tail = r.stdout.strip().splitlines()[-12:]
        print("\n".join(f"  {ln}" for ln in tail), flush=True)
    if r.returncode != 0:
        if r.stderr.strip():
            print(r.stderr.strip()[-1500:], file=sys.stderr, flush=True)
        raise SystemExit(f"FAIL [{label}] (exit {r.returncode}, {dt:.1f}s)")
    print(f"PASS [{label}] ({dt:.1f}s)", flush=True)
    return dt


def main() -> int:
    start = time.perf_counter()
    py = sys.executable
    timings: list[tuple[str, float]] = []

    # 1. Contract, skin, and golden observations
    contract_path = UNITE / "creatures" / CREATURE / "contract.json"
    c = json.loads(contract_path.read_text(encoding="utf-8"))
    assert c["contract_version"] == 3, f"expected contract_version 3, got {c['contract_version']}"
    assert c["roles"]["archetype"] == "worm", f"expected worm archetype, got {c['roles']}"
    assert c["observation"]["n_obs"] == 67 and c["action"]["n_action"] == 12
    assert c["locomotion"]["profile"] == "limbless_crawler"
    timings.append(("skin check", run_step("1a. Check worm3 skin.glb", [py, str(TOOLS / "build_skin.py"), "--check", CREATURE])))  # noqa: E501
    timings.append(("golden check", run_step("1b. Verify worm3 golden obs", [py, str(TOOLS / "role_obs.py"), "--verify", CREATURE])))  # noqa: E501

    # 2. Train worm3 and export ONNX + sidecar + card + 10-corner eval
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    timings.append((
        "train + export",
        run_step(
            "2. Train worm3 (crawl, smoke) & export ONNX",
            [
                py, str(TOOLS / "unite_train.py"),
                "--creature", CREATURE,
                "--skill", "crawl",
                "--cpu", "--workers", "1",
                "--num-envs", "4", "--steps", "32", "--iters", "4",
                "--smoke",
                "--out", str(OUT_DIR),
            ],
        ),
    ))

    # 3. Verify ONNX artifact, sidecar, training card, and ONNX Runtime inference
    onnx_path = OUT_DIR / "policy.onnx"
    sidecar_path = OUT_DIR / "policy.json"
    card_path = OUT_DIR / "policy.training.json"
    eval_path = OUT_DIR / "eval.json"
    for p in (onnx_path, sidecar_path, card_path, eval_path):
        assert p.is_file(), f"expected exported artifact {p}"

    timings.append((
        "verify sidecar",
        run_step(
            "3. Verify exported ONNX, sidecar & training card",
            [py, str(TOOLS / "verify_policy.py"), str(onnx_path), "--creature", CREATURE, "--verify-sidecar", "--require-card"],  # noqa: E501
        ),
    ))

    sess = ort.InferenceSession(str(onnx_path), providers=["CPUExecutionProvider"])
    in_name = sess.get_inputs()[0].name
    out = sess.run(None, {in_name: np.zeros((1, 67), dtype=np.float32)})[0]
    assert out.shape == (1, 12) and np.isfinite(out).all(), f"bad ONNX output shape/values: {out.shape}"
    eval_data = json.loads(eval_path.read_text(encoding="utf-8"))
    corners = eval_data.get("corners", eval_data)
    assert len(corners) == 10, f"expected 10 eval corners, got {len(corners)}"
    print(f"  ONNX Runtime check OK: [1, 67] -> {list(out.shape)}, 10 eval corners present")

    # 4. Export 3D viewer reference trajectory + preview GIF + JS runtime + MuJoCo WASM parity
    ref_path = OUT_DIR / "ref.json"
    gif_path = OUT_DIR / "preview.gif"
    timings.append((
        "render 3D ref",
        run_step(
            "4a. Render 3D viewer reference trajectory & preview GIF",
            [
                py, str(TOOLS / "render_brain.py"),
                "--creature", CREATURE,
                "--onnx", str(onnx_path),
                "--ref", str(ref_path),
                "--gif", str(gif_path),
                "--seconds", "3", "--fps", "12", "--width", "240", "--height", "180",
                "--cmd", "0.35", "0", "0",
            ],
        ),
    ))

    runtime_js = REPO / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "global" / "unite_gallery" / "runtime" / f"{CREATURE}.gen.js"  # noqa: E501
    timings.append((
        "emit JS runtime",
        run_step("4b. Emit browser JS runtime", [py, str(TOOLS / "emit_contract.py"), "--creature", CREATURE, "--emit-js", str(runtime_js)]),  # noqa: E501
    ))

    timings.append((
        "WASM 3D parity",
        run_step(
            "4c. Verify MuJoCo 4.1.0 WASM + ONNX 3D viewer parity",
            [
                "node", str(REPO / "scripts" / "unite-live" / "verify_run.mjs"),
                "--creature", CREATURE,
                "--onnx", str(onnx_path),
                "--sidecar", str(sidecar_path),
                "--ref", str(ref_path),
                "--tol", "0.1",
            ],
            cwd=REPO / "scripts" / "unite-live",
        ),
    ))

    total = time.perf_counter() - start
    print("\n=== E2E SUMMARY ===")
    for name, dt in timings:
        print(f"  {name:18s} {dt:5.1f}s")
    print(f"  {'TOTAL':18s} {total:5.1f}s (budget {BUDGET_S:.0f}s)")
    print(f"  Artifacts: {OUT_DIR}")
    assert total < BUDGET_S, f"E2E exceeded {BUDGET_S}s budget ({total:.1f}s)"
    print("E2E OK")
    return 0


if __name__ == "__main__":
    sys.exit(main())
