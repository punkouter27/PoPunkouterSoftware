# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.1.0",
#   "numpy==2.5.5",
#   "onnx==1.23.2",
#   "onnxruntime==1.32.0",
#   "pillow==13.0.0",
#   "pyyaml==6.0.4",
#   "torch==2.14.1",
# ]
# ///
"""Minimal end-to-end UNITE v3 lifecycle test for a brand-new custom rigged model.

Proves the entire pipeline from scratch in under 2 minutes without leaving dirty repo files behind:
  1. Create a brand-new custom rigged mesh (.glb, 12-DoF quadruped) and import it via `unite_import.py`.
  2. Verify the new creature passes all UNITE creature/skin/golden/UE-skin checks.
  3. Train it on a simple behaviour (`stand`) via `unite_train.py --smoke` and confirm training finishes cleanly.
  4. Verify all UNITE policy requirements: ONNX export, sidecar hashes, training card, 10 eval corners, ORT inference.
  5. Verify it can be viewed in 3D: reference rollout + preview GIF (`render_brain.py`), JS runtime
     (`emit_contract.py`), and headless MuJoCo 4.1.0 WASM + onnxruntime-web parity check
     (`scripts/unite-live/verify_run.mjs`, if Node is present).
  6. Package & export it to a fresh consumer app: `adopt_creature.py` (`contracts.lock.json` v2 + py/cpp/js runtimes +
     `--check` drift guard), packaged brain bundle with SHA-256 verification, and a live 1-second consumer-app rollout
     using the generated runtime's `verify_sidecar` (accept + tamper refusal), `build_obs`, ONNX, and `map_action`.

Usage (from PoPunkouterSoftware repo root):
    uv run docs/unite/tools/test_custom_model_e2e.py
    uv run docs/unite/tools/test_custom_model_e2e.py --keep   # keep creatures/e2e_bot and temp output for inspection
"""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

import mujoco
import numpy as np
import onnxruntime as ort

TOOLS = Path(__file__).resolve().parent
UNITE = TOOLS.parent
REPO = UNITE.parents[1]
CREATURE = "e2e_bot"
SKILL = "stand"
BUDGET_S = 180.0

sys.path.insert(0, str(TOOLS))
import unite_rig_io as RIO  # noqa: E402


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def run_step(label: str, cmd: list[str], cwd: Path = REPO, allowed_codes: tuple[int, ...] = (0,),
             require_text: str | None = None) -> float:
    t0 = time.perf_counter()
    print(f"\n=== {label} ===", flush=True)
    r = subprocess.run(cmd, cwd=cwd, text=True, capture_output=True, encoding="utf-8", errors="replace")
    dt = time.perf_counter() - t0
    if r.stdout.strip():
        tail = r.stdout.strip().splitlines()[-10:]
        print("\n".join(f"  {ln}" for ln in tail), flush=True)
    if r.returncode not in allowed_codes:
        if r.stderr.strip():
            print(r.stderr.strip()[-1500:], file=sys.stderr, flush=True)
        raise SystemExit(f"FAIL [{label}] (exit {r.returncode}, {dt:.1f}s)")
    if require_text and require_text not in (r.stdout + r.stderr):
        raise SystemExit(f"FAIL [{label}] (missing expected output {require_text!r})")
    print(f"PASS [{label}] ({dt:.1f}s)", flush=True)
    return dt


def verify_consumer_app_runs_model(app_dir: Path, creature: str, brain_dir: Path) -> None:
    """Import the consumer app's generated runtime, check R14 refusal, and drive MuJoCo for 1.0 s."""
    runtime_py = app_dir / "unite" / f"{creature}.gen.py"
    spec = importlib.util.spec_from_file_location(f"consumer_{creature}", runtime_py)
    assert spec and spec.loader, f"cannot load {runtime_py}"
    rt = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(rt)

    onnx_path = brain_dir / "policy.onnx"
    sidecar = json.loads((brain_dir / "policy.json").read_text(encoding="utf-8"))

    # R14: valid sidecar loads cleanly; tampered hash is refused.
    problems = rt.verify_sidecar(sidecar, require_portable=False)
    assert not problems, f"consumer runtime refused valid brain: {problems}"
    tampered = {**sidecar, "interface_sha256": "0" * 64}
    assert rt.verify_sidecar(tampered, require_portable=False), "consumer runtime failed to refuse tampered hash (R14)"

    # Load creature by path (R26/R27) and step 50 control ticks (1.0 s) using only the generated runtime + ONNX.
    scene_xml = UNITE / "creatures" / creature / "scene.xml"
    m = mujoco.MjModel.from_xml_path(str(scene_xml))
    d = mujoco.MjData(m)
    if m.nkey > 0:
        mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)

    sess = ort.InferenceSession(str(onnx_path), providers=["CPUExecutionProvider"])
    in_name = sess.get_inputs()[0].name
    prev_act = [0.0] * rt.N_ACTION

    # Map joint name -> (qpos adr, qvel adr, actuator id)
    j_info: dict[str, tuple[int, int, int]] = {}
    for jn in rt.ROLE_JOINT_NAMES:
        if not jn:
            continue
        jid = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_JOINT, jn)
        aid = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_ACTUATOR, jn)
        assert jid >= 0 and aid >= 0, f"missing joint/actuator {jn}"
        j_info[jn] = (int(m.jnt_qposadr[jid]), int(m.jnt_dofadr[jid]), aid)

    for tick in range(50):
        qpos_map = {jn: float(d.qpos[qa]) for jn, (qa, _, _) in j_info.items()}
        qvel_map = {jn: float(d.qvel[va]) for jn, (_, va, _) in j_info.items()}
        obs = rt.build_obs(
            joint_pos=qpos_map,
            joint_vel=qvel_map,
            pelvis_quat=d.qpos[3:7],
            pelvis_angvel=d.qvel[3:6],
            prev_action=prev_act,
            command=(0.0, 0.0, 0.0),
            gait_phase=(tick * rt.CONTROL_DT) % 0.8 / 0.8,
        )
        assert len(obs) == rt.N_OBS and all(np.isfinite(obs)), f"invalid obs at tick {tick}"
        raw_act = sess.run(None, {in_name: np.asarray([obs], dtype=np.float32)})[0][0]
        assert len(raw_act) == rt.N_ACTION and np.isfinite(raw_act).all(), f"invalid action at tick {tick}"
        targets = rt.map_action(raw_act.tolist())
        for jn, tgt in targets.items():
            d.ctrl[j_info[jn][2]] = tgt
        for _ in range(rt.DECIMATION):
            mujoco.mj_step(m, d)
        assert np.isfinite(d.qpos).all() and np.isfinite(d.qvel).all(), f"non-finite sim at tick {tick}"
        prev_act = raw_act.tolist()

    print(f"  Consumer app rollout OK: 50 ticks (1.0 s), N_OBS={rt.N_OBS}, N_ACTION={rt.N_ACTION}, R14 tamper refused")


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Minimal end-to-end UNITE custom rigged model test.")
    ap.add_argument("--keep", action="store_true", help="keep generated creature & temp outputs instead of cleaning up")
    args = ap.parse_args(argv)

    start = time.perf_counter()
    py = sys.executable
    timings: list[tuple[str, float]] = []

    creature_dir = UNITE / "creatures" / CREATURE
    index_path = UNITE / "creatures" / "INDEX.md"
    page_path = REPO.parent / "creatures.html"
    orig_index = index_path.read_bytes() if index_path.is_file() else None
    orig_page = page_path.read_bytes() if page_path.is_file() else None
    runtime_js_gallery = (
        REPO / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "global"
        / "unite_gallery" / "runtime" / f"{CREATURE}.gen.js"
    )

    tmp_ctx = None if args.keep else tempfile.TemporaryDirectory(prefix="unite_custom_e2e_")
    work = Path(tempfile.mkdtemp(prefix="unite_custom_e2e_")) if args.keep else Path(tmp_ctx.name)

    try:
        # 1. Create a brand-new synthetic rigged mesh (.glb) and import it via unite_import.py
        raw_glb = RIO.synthetic_quadruped(work / f"{CREATURE}_raw.glb")
        timings.append((
            "1. import model",
            run_step(
                f"1. Import brand-new custom rigged model ({CREATURE})",
                [py, str(TOOLS / "unite_import.py"), str(raw_glb), "--id", CREATURE, "--force", "--json"],
            ),
        ))

        contract = json.loads((creature_dir / "contract.json").read_text(encoding="utf-8"))
        assert contract["contract_version"] == 3
        assert contract["roles"]["archetype"] == "quadruped"
        assert contract["observation"]["n_obs"] == 67 and contract["action"]["n_action"] == 12
        assert (creature_dir / "skin.glb").is_file()

        # 2. Verify all creature-side UNITE requirements
        timings.append((
            "2a. check creature",
            run_step("2a. Verify creature portability & split", [py, str(TOOLS / "check_creatures.py"), CREATURE]),
        ))
        timings.append((
            "2b. check skin",
            run_step(
                "2b. Verify skin.glb bone tree & hash (R47)",
                [py, str(TOOLS / "build_skin.py"), "--check", CREATURE],
            ),
        ))
        timings.append((
            "2c. check golden",
            run_step(
                "2c. Verify golden observations (R12)",
                [py, str(TOOLS / "role_obs.py"), "--verify", CREATURE],
            ),
        ))
        timings.append((
            "2d. check UE skin",
            run_step(
                "2d. Verify UE5 skin proxy readiness",
                [py, str(TOOLS / "ue_import_skin.py"), "--creature", CREATURE, "--check-only"],
            ),
        ))

        # 3. Train on a simple behaviour (`stand`, smoke budget) and confirm training finishes
        run_dir = work / "run"
        timings.append((
            "3. train model",
            run_step(
                f"3. Train {CREATURE} on '{SKILL}' (smoke) & export ONNX",
                [
                    py, str(TOOLS / "unite_train.py"),
                    "--creature", CREATURE,
                    "--skill", SKILL,
                    "--cpu", "--workers", "1",
                    "--num-envs", "4", "--steps", "32", "--iters", "4",
                    "--smoke",
                    "--out", str(run_dir),
                ],
            ),
        ))

        onnx_path = run_dir / "policy.onnx"
        sidecar_path = run_dir / "policy.json"
        card_path = run_dir / "policy.training.json"
        eval_path = run_dir / "eval.json"
        log_path = run_dir / "train_log.csv"
        for p in (onnx_path, sidecar_path, card_path, eval_path, log_path):
            assert p.is_file(), f"missing expected training output: {p}"

        # 4. Verify all UNITE policy & training card requirements
        timings.append((
            "4a. verify policy",
            run_step(
                "4a. Verify ONNX, sidecar hashes & training card (R9-R14, R39)",
                [
                    py, str(TOOLS / "verify_policy.py"), str(onnx_path),
                    "--creature", CREATURE, "--verify-sidecar", "--require-card",
                ],
            ),
        ))
        timings.append((
            "4b. check card",
            run_step(
                "4b. Validate training card against real-Earth envelope (R35-R39)",
                [py, str(TOOLS / "check_training.py"), "card", str(card_path)],
                allowed_codes=(0, 3),  # 0 = portable (release tier), 3 = CARD OK (smoke tier, own app only)
                require_text="CARD OK",
            ),
        ))
        eval_data = json.loads(eval_path.read_text(encoding="utf-8"))
        corners = eval_data.get("corners", eval_data)
        assert len(corners) == 10, f"expected 10 eval corners, got {len(corners)}"

        # 5. Verify it can be viewed in 3D (render GIF + ref trajectory + browser JS runtime + WASM parity)
        ref_path = run_dir / "ref.json"
        gif_path = run_dir / "preview.gif"
        timings.append((
            "5a. render 3D",
            run_step(
                "5a. Render 3D preview GIF & reference trajectory",
                [
                    py, str(TOOLS / "render_brain.py"),
                    "--creature", CREATURE,
                    "--onnx", str(onnx_path),
                    "--ref", str(ref_path),
                    "--gif", str(gif_path),
                    "--seconds", "2", "--fps", "10", "--width", "200", "--height", "150",
                    "--cmd", "0", "0", "0",
                ],
            ),
        ))
        assert gif_path.stat().st_size > 1000, "preview GIF is unexpectedly empty"

        timings.append((
            "5b. emit JS view",
            run_step(
                "5b. Emit browser 3D viewer JS runtime",
                [py, str(TOOLS / "emit_contract.py"), "--creature", CREATURE, "--emit-js", str(runtime_js_gallery)],
            ),
        ))

        verify_mjs = REPO / "scripts" / "unite-live" / "verify_run.mjs"
        if shutil.which("node") and verify_mjs.is_file() and (verify_mjs.parent / "node_modules").is_dir():
            timings.append((
                "5c. WASM 3D view",
                run_step(
                    "5c. Verify MuJoCo 4.1.0 WASM + ONNX 3D viewer parity",
                    [
                        "node", str(verify_mjs),
                        "--creature", CREATURE,
                        "--onnx", str(onnx_path),
                        "--sidecar", str(sidecar_path),
                        "--ref", str(ref_path),
                        "--tol", "0.1",
                    ],
                    cwd=REPO / "scripts" / "unite-live",
                ),
            ))

        # 6. Package & export into a brand-new consumer RL simulation app and run it!
        fake_app = work / "FakeRlSimApp"
        fake_app.mkdir(parents=True, exist_ok=True)
        (fake_app / "unite.app.json").write_text(
            json.dumps({
                "repo": "FakeRlSimApp",
                "brains_dir": "unite/brains",
                "runtime_lang": "py",
                "out_dir": "unite",
            }, indent=2) + "\n",
            encoding="utf-8",
        )

        timings.append((
            "6a. adopt app",
            run_step(
                "6a. Adopt new model into consumer app (lock v2 + py/cpp/js runtimes)",
                [
                    py, str(TOOLS / "adopt_creature.py"), CREATURE,
                    "--repo", str(fake_app), "--lang", "py", "cpp", "js", "--out-dir", "unite",
                ],
            ),
        ))
        timings.append((
            "6b. drift check",
            run_step(
                "6b. Verify consumer app lock & runtimes pass CI drift guard (--check)",
                [py, str(TOOLS / "adopt_creature.py"), "--repo", str(fake_app), "--out-dir", "unite", "--check"],
            ),
        ))

        # Package brain bundle into the consumer app's unite/brains/<brain>/ folder & re-verify SHA + sidecar
        t0 = time.perf_counter()
        print("\n=== 6c. Package brain bundle into consumer app & run live sim rollout ===", flush=True)
        packaged_dir = fake_app / "unite" / "brains" / f"{CREATURE}_{SKILL}_v1"
        packaged_dir.mkdir(parents=True, exist_ok=True)
        for fname in ("policy.onnx", "policy.json", "policy.training.json", "train_log.csv"):
            shutil.copy2(run_dir / fname, packaged_dir / fname)
        assert sha256(packaged_dir / "policy.onnx") == sha256(onnx_path), "packaged ONNX SHA mismatch"

        # Verify packaged brain directly inside the consumer app
        verify_consumer_app_runs_model(fake_app, CREATURE, packaged_dir)
        timings.append(("6c. app rollout", time.perf_counter() - t0))
        print(
            f"PASS [6c. Package brain bundle into consumer app & run live sim rollout] ({timings[-1][1]:.1f}s)",
            flush=True,
        )

        total = time.perf_counter() - start
        print("\n=== CUSTOM MODEL E2E SUMMARY ===")
        for name, dt in timings:
            print(f"  {name:18s} {dt:5.1f}s")
        print(f"  {'TOTAL':18s} {total:5.1f}s (budget {BUDGET_S:.0f}s)")
        assert total < BUDGET_S, f"E2E exceeded {BUDGET_S}s budget ({total:.1f}s)"
        print("CUSTOM MODEL E2E OK")
        return 0
    finally:
        if not args.keep:
            shutil.rmtree(creature_dir, ignore_errors=True)
            runtime_js_gallery.unlink(missing_ok=True)
            if orig_index is not None:
                index_path.write_bytes(orig_index)
            if orig_page is not None:
                page_path.write_bytes(orig_page)
            if tmp_ctx is not None:
                tmp_ctx.cleanup()
        else:
            print(f"\nKept artifacts: {creature_dir} and {work}")


if __name__ == "__main__":
    sys.exit(main())
