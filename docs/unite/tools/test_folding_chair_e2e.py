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
"""Start-to-finish E2E test for non-skinned programmatic UNITE models:

  1. Calls the live PoPunkouterSoftware AI generator (POST /api/global/models/generate) to design an
     articulated folding chair from plain English, compiles & stability-checks it in MuJoCo, and
     saves it via POST /api/global/models/custom into docs/unite/creatures/folding_chair/.
  2. Trains the folding chair to move forward on the GPU with MuJoCo Warp (unite_train.py --backend warp).
  3. Packages the verified 4-file UNITE brain bundle + UE5 court presets ready to send.
  4. Deploys to PoBasketballUnreal (adopt_creature.py -> contracts.lock.json + sim/unite/folding_chair.gen.py,
     brain installed under unite/brains/folding_chair_walk/) and runs a randomized forward-walking rollout
     mounted on PoBasketballUnreal/sim/assets/court.xml (with filmed court proof GIF).
  5. Verifies live inside headless Unreal Engine 5.8 (Automation RunTests Streetball.Unite.PrimitiveCourtWalk),
     spawning the folding chair's MuJoCo primitive geoms on the UE5 basketball court driven by NNE CPU.

Usage:
    pwsh ./scripts/e2e-folding-chair.ps1
    python docs/unite/tools/test_folding_chair_e2e.py [--release] [--cleanup] [--skip-ue]
"""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from pathlib import Path

import mujoco
import numpy as np
import onnxruntime as ort
from PIL import Image

TOOLS = Path(__file__).resolve().parent
UNITE = TOOLS.parent
REPO = UNITE.parents[1]
WORKSPACE = REPO.parent
BASKETBALL = WORKSPACE / "PoBasketballUnreal"

CREATURE = "folding_chair"
BRAIN_NAME = "folding_chair_walk"
SKILL = "walk"
SITE_URL = "http://localhost:8000"

CHAIR_PROMPT = (
    "A sturdy motorized folding chair designed to walk forward along +X on Earth gravity: "
    "a flat wooden seat (0.42 m x 0.42 m) at z=0.42 m with an angled hinged folding backrest at the rear (-X edge, "
    "hinge axis='0 1 0'), supported by 4 articulated two-segment legs (front-left at x=+0.17 y=+0.17, "
    "front-right at x=+0.17 y=-0.17, rear-left at x=-0.17 y=+0.17, rear-right at x=-0.17 y=-0.17). "
    "Each leg has an upper thigh capsule (length 0.20 m) and lower shin capsule (length 0.20 m) with a "
    "motorized hip-pitch hinge and knee-pitch hinge that MUST use axis='0 1 0' so every leg swings forward "
    "and backward along +X! Total 9 hinges and 9 position actuators (8 leg pitch motors + 1 backrest fold motor), "
    "kp=40, kv=3.0, forcerange='-50 50', range='-0.85 0.85', wide friction='1.1 0.005 0.0001' feet resting on z=0, "
    "total mass around 6 kg. Warm walnut wood seat/backrest and brushed dark steel folding legs."
)


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def run_cmd(label: str, cmd: list[str], cwd: Path = REPO, timeout_s: int = 900) -> str:
    t0 = time.perf_counter()
    print(f"\n=== {label} ===", flush=True)
    r = subprocess.run(
        cmd, cwd=cwd, text=True, capture_output=True, encoding="utf-8", errors="replace", timeout=timeout_s,
    )
    dt = time.perf_counter() - t0
    out = (r.stdout or "").strip()
    err = (r.stderr or "").strip()
    if out:
        tail = out.splitlines()[-12:]
        print("\n".join(f"  {ln}" for ln in tail), flush=True)
    if r.returncode != 0:
        if err:
            print(err[-2000:], file=sys.stderr, flush=True)
        raise SystemExit(f"FAIL [{label}] (exit {r.returncode}, {dt:.1f}s)")
    print(f"PASS [{label}] ({dt:.1f}s)", flush=True)
    return out


def http_json(method: str, path: str, body: dict | None = None, timeout_s: int = 120) -> tuple[int, dict]:
    url = f"{SITE_URL}{path}"
    data = json.dumps(body).encode("utf-8") if body is not None else None
    headers = {"Accept": "application/json", "Origin": SITE_URL, "X-Management-Request": "1"}
    if data is not None:
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout_s) as resp:
            raw = resp.read().decode("utf-8", errors="replace")
            return resp.status, (json.loads(raw) if raw.strip().startswith("{") else {"raw": raw})
    except urllib.error.HTTPError as ex:
        raw = ex.read().decode("utf-8", errors="replace")
        try:
            payload = json.loads(raw)
        except json.JSONDecodeError:
            payload = {"raw": raw}
        return ex.code, payload


def site_is_live() -> bool:
    try:
        with urllib.request.urlopen(f"{SITE_URL}/health/live", timeout=3) as resp:
            return resp.status == 200
    except Exception:  # noqa: BLE001
        return False


def ensure_local_site() -> tuple[bool, subprocess.Popen | None]:
    """Start PoPunkouterSoftware via scripts/run-dev.ps1 -NoWatch if not already up."""
    if site_is_live():
        print(f"Local PoPunkouterSoftware already live at {SITE_URL}", flush=True)
        return False, None
    print(f"Starting PoPunkouterSoftware locally via scripts/run-dev.ps1 -NoWatch -> {SITE_URL} ...", flush=True)
    log_path = Path(tempfile.gettempdir()) / "unite_e2e_site.log"
    log_f = log_path.open("w", encoding="utf-8")
    proc = subprocess.Popen(
        ["pwsh", "-NoProfile", "-File", str(REPO / "scripts" / "run-dev.ps1"), "-NoWatch"],
        cwd=REPO,
        stdout=log_f,
        stderr=subprocess.STDOUT,
    )
    for _ in range(90):
        if site_is_live():
            print("PASS [Local site ready] /health/live = 200", flush=True)
            return True, proc
        if proc.poll() is not None:
            log_f.close()
            tail = log_path.read_text(encoding="utf-8", errors="replace")[-1500:]
            raise SystemExit(f"FAIL: local site exited early ({proc.returncode}):\n{tail}")
        time.sleep(1.0)
    log_f.close()
    tail = log_path.read_text(encoding="utf-8", errors="replace")[-1500:]
    raise SystemExit(f"FAIL: local site did not become healthy at {SITE_URL}/health/live:\n{tail}")


def stop_local_site(proc: subprocess.Popen | None) -> None:
    subprocess.run(
        ["pwsh", "-NoProfile", "-File", str(REPO / "scripts" / "run-dev.ps1"), "-Stop"],
        cwd=REPO, capture_output=True, text=True,
    )
    if proc is not None and proc.poll() is None:
        proc.terminate()


def stage1_ai_create_folding_chair() -> dict:
    """Call the live Azure AI generator & custom save pipeline to build docs/unite/creatures/folding_chair/."""
    print("\n=== Stage 1: Live Azure AI -> Folding Chair ===", flush=True)
    code, status = http_json("GET", "/api/global/models/import")
    if code != 200 or not status.get("available"):
        raise SystemExit(f"FAIL: /api/global/models/import unavailable ({code}): {status}")
    if not status.get("aiAvailable"):
        raise SystemExit(f"FAIL: Azure AI model generation is not enabled on {SITE_URL}: {status}")

    t0 = time.perf_counter()
    code, preview = http_json(
        "POST",
        "/api/global/models/generate",
        {
            "prompt": CHAIR_PROMPT,
            "id": CREATURE,
            "category": "creature",
            "kind": "free",
            "actuated": True,
        },
        timeout_s=180,
    )
    dt = time.perf_counter() - t0
    if code != 200 or not preview.get("ok"):
        raise SystemExit(f"FAIL: POST /api/global/models/generate failed ({code}): {preview}")

    joints = int(preview.get("joints") or 0)
    actuators = int(preview.get("actuators") or 0)
    geoms = preview.get("geoms") or []
    ai_model = preview.get("model") or ""
    print(
        f"  AI generated ({ai_model}, {dt:.1f}s): {preview.get('title')} | "
        f"{preview.get('bodies')} bodies, {joints} joints, {actuators} motors, "
        f"{len(geoms)} shapes, {preview.get('massKg')} kg",
        flush=True,
    )
    if joints < 2 or actuators < 2 or len(geoms) < 4:
        raise SystemExit(
            f"FAIL: AI folding chair needs >=2 joints/actuators and >=4 geoms "
            f"(got j={joints}, a={actuators}, g={len(geoms)})"
        )

    code, job = http_json(
        "POST",
        "/api/global/models/custom",
        {
            "id": CREATURE,
            "kind": preview.get("kind") or "free",
            "category": preview.get("category") or "creature",
            "description": CHAIR_PROMPT,
            "mjcf": preview["mjcf"],
            "aiModel": ai_model,
            "force": True,
        },
        timeout_s=60,
    )
    if code != 202 or not job.get("id"):
        raise SystemExit(f"FAIL: POST /api/global/models/custom failed ({code}): {job}")

    job_id = job["id"]
    deadline = time.perf_counter() + 300.0
    while time.perf_counter() < deadline:
        code, cur = http_json("GET", f"/api/global/models/import/{job_id}")
        if code != 200:
            raise SystemExit(f"FAIL: polling import job {job_id} returned {code}: {cur}")
        state = cur.get("state")
        if state == "done":
            print(f"PASS [Stage 1: Saved & checked via API] {cur.get('result')}", flush=True)
            break
        if state == "failed":
            log_tail = "\n".join(cur.get("log") or [])
            raise SystemExit(f"FAIL: custom model build job failed: {cur.get('error')}\nLog:\n{log_tail}")
        time.sleep(1.5)
    else:
        raise SystemExit("FAIL: timed out waiting for custom model build job")

    cdir = UNITE / "creatures" / CREATURE
    req_files = (
        "creature.xml", "scene.xml", "contract.json", "role_map.json", "golden_role_obs.npz", "import/import.json",
    )
    for req in req_files:
        if not (cdir / req).is_file():
            raise SystemExit(f"FAIL: missing generated UNITE file {cdir / req}")
    if (cdir / "skin.glb").exists():
        raise SystemExit("FAIL: non-skinned primitive creature must NOT have skin.glb")
    meta = json.loads((cdir / "import" / "import.json").read_text(encoding="utf-8"))
    if not meta.get("primitive"):
        raise SystemExit("FAIL: import.json missing primitive=true")

    # Independent CLI verification
    py = sys.executable
    run_cmd("UNITE check_creatures", [py, str(TOOLS / "check_creatures.py"), CREATURE])
    run_cmd("UNITE build_skin --check", [py, str(TOOLS / "build_skin.py"), "--check", CREATURE])
    run_cmd("UNITE role_obs --verify", [py, str(TOOLS / "role_obs.py"), "--verify", CREATURE])
    return preview


def stage2_train_forward(run_dir: Path, *, release: bool, iters_override: int | None) -> Path:
    """Train the folding chair to walk forward on GPU with MuJoCo Warp."""
    py = sys.executable
    num_envs = 2048
    steps = 24
    iters = iters_override if iters_override is not None else (210 if release else 130)
    cmd = [
        py, str(TOOLS / "unite_train.py"),
        "--backend", "warp",
        "--creature", CREATURE,
        "--skill", SKILL,
        "--num-envs", str(num_envs),
        "--steps", str(steps),
        "--iters", str(iters),
        "--eval-episodes", "2" if not release else "20",
        "--out", str(run_dir),
    ]
    total_steps = iters * num_envs * steps
    run_cmd(
        f"Stage 2: GPU Warp PPO train ({iters} iters x {num_envs} envs x {steps} steps = {total_steps:,})",
        cmd,
        cwd=TOOLS,
        timeout_s=1800,
    )

    onnx_path = run_dir / "policy.onnx"
    sidecar_path = run_dir / "policy.json"
    card_path = run_dir / "policy.training.json"
    for p in (onnx_path, sidecar_path, card_path):
        if not p.is_file():
            raise SystemExit(f"FAIL: training did not produce {p}")

    verify_cmd = [py, str(TOOLS / "verify_policy.py"), str(onnx_path), "--creature", CREATURE, "--verify-sidecar"]
    if release:
        verify_cmd.append("--require-portable")
    run_cmd("Verify ONNX policy & sidecar hashes", verify_cmd, cwd=TOOLS)
    return onnx_path


def stage3_package_bundle(run_dir: Path, pkg_dir: Path) -> Path:
    """Assemble a clean send-ready UNITE brain package + UE5 presets + preview GIF."""
    print("\n=== Stage 3: Package Ready-to-Send UNITE Brain Bundle ===", flush=True)
    if pkg_dir.exists():
        shutil.rmtree(pkg_dir)
    pkg_dir.mkdir(parents=True, exist_ok=True)

    for fname in ("policy.onnx", "policy.json", "policy.training.json", "train_log.csv", "eval.json"):
        src = run_dir / fname
        if src.is_file():
            shutil.copy2(src, pkg_dir / fname)

    sidecar = json.loads((pkg_dir / "policy.json").read_text(encoding="utf-8"))
    actual_sha = sha256_file(pkg_dir / "policy.onnx")
    if actual_sha != sidecar.get("policy_sha256"):
        raise SystemExit(f"FAIL: packaged policy_sha256 mismatch ({actual_sha} != {sidecar.get('policy_sha256')})")

    py = sys.executable
    run_cmd(
        "Emit UE5 court presets",
        [py, str(TOOLS / "unite_ue_export.py"), "--creature", CREATURE, "--out", str(pkg_dir), "--arena", "court"],
        cwd=TOOLS,
    )
    run_cmd(
        "Render walking preview GIF",
        [
            py, str(TOOLS / "render_brain.py"),
            "--creature", CREATURE,
            "--onnx", str(pkg_dir / "policy.onnx"),
            "--skill", SKILL,
            "--cmd", "0.6", "0", "0",
            "--seconds", "5",
            "--gif", str(pkg_dir / "preview_walk.gif"),
        ],
        cwd=TOOLS,
    )
    pkg_kb = sum(p.stat().st_size for p in pkg_dir.iterdir() if p.is_file()) // 1024
    print(f"PASS [Stage 3: Package verified] {pkg_dir} ({pkg_kb} KB)", flush=True)
    return pkg_dir


def _build_court_host_xml(out_dir: Path, creature_xml: Path) -> Path:
    """Mount PoBasketballUnreal/sim/assets/court.xml + UNITE creature.xml for MuJoCo court verification."""
    court_src = BASKETBALL / "sim" / "assets" / "court.xml"
    text = court_src.read_text(encoding="utf-8")
    text = re.sub(r'\s*<pair\s+name="ball_palm_[lr]"[^>]*/>', "", text)
    text = re.sub(r"\s*<option\s+[^>]*/>", "", text, count=1)
    text = text.replace('<geom name="floor"', '<geom name="floor" priority="2" condim="3"', 1)
    guest_court = out_dir / "court_guest.xml"
    guest_court.write_text(text, encoding="utf-8")

    host_xml = out_dir / "court_folding_chair.xml"
    host_xml.write_text(
        f'<mujoco model="court_with_{CREATURE}">\n'
        '  <compiler angle="radian" autolimits="true"/>\n'
        f'  <include file="{guest_court.as_posix()}"/>\n'
        f'  <include file="{creature_xml.as_posix()}"/>\n'
        '  <option timestep="0.005" integrator="implicitfast" cone="pyramidal"\n'
        '    solver="Newton" jacobian="auto" iterations="10" ls_iterations="20"\n'
        '    impratio="1" tolerance="1e-8" gravity="0 0 -9.81"/>\n'
        "</mujoco>\n",
        encoding="utf-8",
    )
    return host_xml


def stage4_deploy_and_verify_court_mujoco(pkg_dir: Path | None) -> tuple[Path, dict]:
    """Adopt into PoBasketballUnreal, deploy brain bundle, and prove randomized forward walking on court.xml."""
    py = sys.executable
    if not BASKETBALL.is_dir():
        raise SystemExit(f"FAIL: PoBasketballUnreal not found at {BASKETBALL}")

    dest = BASKETBALL / "unite" / "brains" / BRAIN_NAME
    if pkg_dir is not None:
        # 1. Adopt creature into PoBasketballUnreal (updates contracts.lock.json + sim/unite/folding_chair.gen.py)
        run_cmd(
            "Stage 4a: Adopt folding_chair into PoBasketballUnreal",
            [
                py, str(TOOLS / "adopt_creature.py"), CREATURE,
                "--repo", str(BASKETBALL), "--lang", "py", "--out-dir", "sim/unite",
            ],
            cwd=BASKETBALL,
        )
        run_cmd(
            "Stage 4b: Verify PoBasketballUnreal lock & runtime drift guard",
            [py, str(TOOLS / "adopt_creature.py"), "--check", "--repo", str(BASKETBALL), "--out-dir", "sim/unite"],
            cwd=BASKETBALL,
        )

        # 2. Deploy packaged brain into PoBasketballUnreal/unite/brains/folding_chair_walk/
        if dest.exists():
            shutil.rmtree(dest)
        shutil.copytree(pkg_dir, dest)
        print(f"  Deployed brain package -> {dest}", flush=True)

    # 3. Verify PoBasketballUnreal's generated runtime drives the chair randomly walking forward on court.xml
    print("\n=== Stage 4c: MuJoCo Basketball Court Random-Forward-Walk Rollout ===", flush=True)
    rt_path = BASKETBALL / "sim" / "unite" / f"{CREATURE}.gen.py"
    spec = importlib.util.spec_from_file_location(f"basketball_{CREATURE}", rt_path)
    assert spec and spec.loader
    rt = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(rt)

    sidecar = json.loads((dest / "policy.json").read_text(encoding="utf-8"))
    problems = rt.verify_sidecar(sidecar, require_portable=False)
    if problems:
        raise SystemExit(f"FAIL: PoBasketballUnreal runtime refused valid sidecar: {problems}")
    tampered = {**sidecar, "interface_sha256": "0" * 64}
    if not rt.verify_sidecar(tampered, require_portable=False):
        raise SystemExit("FAIL: PoBasketballUnreal runtime did not refuse tampered interface_sha256 (R14)")

    contract = json.loads((UNITE / "creatures" / CREATURE / "contract.json").read_text(encoding="utf-8"))
    root_body = contract["morphology"]["root_body"]

    with tempfile.TemporaryDirectory() as tmp:
        host_xml = _build_court_host_xml(Path(tmp), UNITE / "creatures" / CREATURE / "creature.xml")
        m = mujoco.MjModel.from_xml_path(str(host_xml))
        d = mujoco.MjData(m)
        mujoco.mj_resetData(m, d)

        T = mujoco.mjtObj
        root_bid = mujoco.mj_name2id(m, T.mjOBJ_BODY, root_body)
        free_j = next(
            j for j in range(m.njnt)
            if int(m.jnt_bodyid[j]) == root_bid and int(m.jnt_type[j]) == int(mujoco.mjtJoint.mjJNT_FREE)
        )
        rq, rv = int(m.jnt_qposadr[free_j]), int(m.jnt_dofadr[free_j])
        d.qpos[rq + 0] = -2.0
        d.qpos[rq + 1] = 0.0
        mujoco.mj_forward(m, d)

        # Map joint name -> (qpos_adr, qvel_adr, actuator_id)
        act_by_jnt = {int(m.actuator_trnid[a, 0]): a for a in range(m.nu)}
        jnt_info: dict[str, tuple[int, int, int]] = {}
        for jn in rt.ROLE_JOINT_NAMES:
            if not jn:
                continue
            jid = mujoco.mj_name2id(m, T.mjOBJ_JOINT, jn)
            jnt_info[jn] = (int(m.jnt_qposadr[jid]), int(m.jnt_dofadr[jid]), act_by_jnt.get(jid, -1))

        sess = ort.InferenceSession(str(dest / "policy.onnx"), providers=["CPUExecutionProvider"])
        in_name = sess.get_inputs()[0].name
        prev_act = [0.0] * rt.N_ACTION
        rng = np.random.default_rng(42)

        decim = max(1, round(rt.CONTROL_DT / float(m.opt.timestep)))
        steps = int(round(6.0 / rt.CONTROL_DT))
        start_x = float(d.qpos[rq + 0])
        prev_xy = np.array([d.qpos[rq + 0], d.qpos[rq + 1]], dtype=np.float64)
        total_path = 0.0
        gait_phase = 0.0
        next_cmd_t = 0.0
        cmd = (0.6, 0.0, 0.0)

        renderer = mujoco.Renderer(m, 300, 480)
        cam = mujoco.MjvCamera()
        cam.type = mujoco.mjtCamera.mjCAMERA_TRACKING
        cam.trackbodyid = root_bid
        cam.distance = 2.6
        cam.elevation = -18.0
        cam.azimuth = 130.0
        frames = []

        for step in range(steps):
            t_sim = step * rt.CONTROL_DT
            if t_sim >= next_cmd_t:
                cmd = (float(rng.uniform(0.40, 0.75)), 0.0, float(rng.uniform(-0.18, 0.18)))
                next_cmd_t = t_sim + float(rng.uniform(1.5, 3.0))

            jpos = {jn: float(d.qpos[qa]) for jn, (qa, _, _) in jnt_info.items()}
            jvel = {jn: float(d.qvel[va]) for jn, (_, va, _) in jnt_info.items()}
            quat = tuple(float(x) for x in d.qpos[rq + 3:rq + 7])
            angvel = tuple(float(x) for x in d.qvel[rv + 3:rv + 6])

            obs = rt.build_obs(
                joint_pos=jpos, joint_vel=jvel, pelvis_quat=quat, pelvis_angvel=angvel,
                prev_action=prev_act, command=cmd, gait_phase=gait_phase,
            )
            raw_act = sess.run(None, {in_name: np.asarray(obs, dtype=np.float32).reshape(1, -1)})[0].reshape(-1)
            ctrl_by_jnt = rt.map_action(raw_act)
            for jn, (_, _, aid) in jnt_info.items():
                if aid >= 0 and jn in ctrl_by_jnt:
                    d.ctrl[aid] = ctrl_by_jnt[jn]
            prev_act = [float(x) for x in raw_act]

            for _ in range(decim):
                mujoco.mj_step(m, d)
            gait_phase = (gait_phase + rt.CONTROL_DT / 0.8) % 1.0

            cur_xy = np.array([d.qpos[rq + 0], d.qpos[rq + 1]], dtype=np.float64)
            if not np.isfinite(cur_xy).all():
                raise SystemExit(f"FAIL: court rollout became non-finite at step {step}")
            total_path += float(np.linalg.norm(cur_xy - prev_xy))
            prev_xy = cur_xy

            if step % 4 == 0:
                renderer.update_scene(d, cam)
                frames.append(renderer.render().copy())

        renderer.close()
        fwd_m = float(d.qpos[rq + 0]) - start_x
        gif_path = dest / "court_folding_chair.gif"
        imgs = [Image.fromarray(f) for f in frames]
        pal = imgs[len(imgs) // 2].quantize(colors=128, method=Image.Quantize.MEDIANCUT)
        qimgs = [im.quantize(palette=pal, dither=Image.Dither.NONE) for im in imgs]
        qimgs[0].save(gif_path, save_all=True, append_images=qimgs[1:], duration=80, loop=0, optimize=True, disposal=1)

    metrics = {"forward_m": round(fwd_m, 3), "total_path_m": round(total_path, 3), "steps": steps, "gif": str(gif_path)}
    print(f"  Court rollout: forward_dx={fwd_m:+.3f} m, total_path={total_path:.3f} m, gif={gif_path}", flush=True)
    if fwd_m <= 0.20 and total_path <= 0.30:
        raise SystemExit(
            f"FAIL: folding chair did not move forward enough on court (fwd={fwd_m:.3f} m, path={total_path:.3f} m)"
        )
    print("PASS [Stage 4c: MuJoCo basketball court forward walk verified]", flush=True)
    return dest, metrics


def stage5_verify_unreal_court() -> str:
    """Build PoBasketballUnrealEditor if needed and run headless UE5 test Streetball.Unite.PrimitiveCourtWalk."""
    ue_root = Path(os.environ.get("UE_ROOT", r"C:\Program Files\Epic Games\UE_5.8"))
    proj_dir = BASKETBALL / "unreal" / "PoBasketballUnreal"
    proj = proj_dir / "PoBasketballUnreal.uproject"
    headless = proj_dir / "Scripts" / "run_headless.ps1"
    build_bat = ue_root / "Engine" / "Build" / "BatchFiles" / "Build.bat"
    if not headless.is_file() or not build_bat.is_file():
        raise SystemExit(f"FAIL: UE 5.8 tools not found ({build_bat} / {headless})")

    dll = proj_dir / "Binaries" / "Win64" / "UnrealEditor-PoBasketballUnreal.dll"
    dll_mtime = dll.stat().st_mtime if dll.is_file() else 0.0
    src_newer = any(p.stat().st_mtime > dll_mtime for p in (proj_dir / "Source").rglob("*") if p.is_file())
    if src_newer:
        run_cmd(
            "Stage 5a: Build PoBasketballUnrealEditor (UE 5.8)",
            [
                str(build_bat), "PoBasketballUnrealEditor", "Win64", "Development",
                f"-Project={proj}", "-WaitMutex", "-NoHotReloadFromIDE",
            ],
            cwd=proj_dir,
            timeout_s=600,
        )

    log_file = proj_dir / "Saved" / "Logs" / "e2e_folding_chair_ue5.log"
    run_cmd(
        "Stage 5b: Headless UE 5.8 Streetball.Unite.PrimitiveCourtWalk",
        [
            "pwsh", "-NoProfile", "-File", str(headless),
            "-TimeoutSec", "300",
            "-LogFile", str(log_file),
            '-ExecCmds=Automation RunTests Streetball.Unite.PrimitiveCourtWalk; Quit',
        ],
        cwd=proj_dir,
        timeout_s=360,
    )

    log_text = log_file.read_text(encoding="utf-8", errors="replace") if log_file.is_file() else ""
    pass_line = next((ln for ln in log_text.splitlines() if "[PrimitiveCourtWalk] PASS" in ln), None)
    if not pass_line:
        tail = "\n".join(log_text.splitlines()[-40:])
        raise SystemExit(f"FAIL: UE5 log missing '[PrimitiveCourtWalk] PASS'. Log tail:\n{tail}")
    print(f"  UE5 verdict: {pass_line.strip()}", flush=True)
    return pass_line.strip()


def cleanup_artifacts(orig_lock: str | None) -> None:
    print("\n=== Cleanup (--cleanup) ===", flush=True)
    shutil.rmtree(UNITE / "creatures" / CREATURE, ignore_errors=True)
    shutil.rmtree(BASKETBALL / "unite" / "brains" / BRAIN_NAME, ignore_errors=True)
    (BASKETBALL / "sim" / "unite" / f"{CREATURE}.gen.py").unlink(missing_ok=True)
    if orig_lock is not None:
        (BASKETBALL / "contracts.lock.json").write_text(orig_lock, encoding="utf-8", newline="\n")
    run_cmd(
        "Refresh UNITE catalogue after cleanup",
        [sys.executable, str(REPO / "scripts" / "global" / "build_global_data.py"), "--only", "unite"],
    )


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--release", action="store_true", help="Full 10M-step 10-corner release-tier training")
    ap.add_argument("--iters", type=int, help="Override PPO iterations (default: 130 fast GPU / 210 release)")
    ap.add_argument("--skip-ue", action="store_true", help="Skip headless UE 5.8 court verification")
    ap.add_argument(
        "--reuse-creature",
        action="store_true",
        help="Reuse existing docs/unite/creatures/folding_chair and run train -> package -> deploy -> UE 5.8",
    )
    ap.add_argument("--verify-deployed", action="store_true",
                    help="Skip AI/training and verify the already-deployed folding_chair on MuJoCo court + UE 5.8")
    ap.add_argument("--cleanup", action="store_true",
                    help="Remove generated folding_chair from both repos after passing")
    args = ap.parse_args(argv)

    t_start = time.perf_counter()
    lock_path = BASKETBALL / "contracts.lock.json"
    orig_lock = lock_path.read_text(encoding="utf-8") if lock_path.is_file() else None
    started_site = False
    site_proc: subprocess.Popen | None = None
    tmp_root = Path(tempfile.mkdtemp(prefix="unite_folding_chair_e2e_"))
    try:
        if args.verify_deployed:
            dest, court_metrics = stage4_deploy_and_verify_court_mujoco(None)
        elif args.reuse_creature:
            stage2_train_forward(tmp_root / "train_run", release=args.release, iters_override=args.iters)
            pkg_dir = stage3_package_bundle(tmp_root / "train_run", tmp_root / "package")
            dest, court_metrics = stage4_deploy_and_verify_court_mujoco(pkg_dir)
        else:
            started_site, site_proc = ensure_local_site()
            stage1_ai_create_folding_chair()
            stage2_train_forward(tmp_root / "train_run", release=args.release, iters_override=args.iters)
            pkg_dir = stage3_package_bundle(tmp_root / "train_run", tmp_root / "package")
            dest, court_metrics = stage4_deploy_and_verify_court_mujoco(pkg_dir)
        ue_verdict = None
        if not args.skip_ue:
            ue_verdict = stage5_verify_unreal_court()

        total_s = time.perf_counter() - t_start
        print(f"\n{'=' * 72}")
        print(f"FOLDING CHAIR START-TO-FINISH E2E PASSED ({total_s:.1f}s)")
        print(f"  Creature : {UNITE / 'creatures' / CREATURE}")
        print(f"  Deployed : {dest}")
        print(
            f"  MuJoCo   : fwd={court_metrics['forward_m']} m, "
            f"path={court_metrics['total_path_m']} m, gif={court_metrics['gif']}"
        )
        if ue_verdict:
            print(f"  UE 5.8   : {ue_verdict}")
        print(
            f"  Play live: UnrealEditor.exe PoBasketballUnreal.uproject -game "
            f"-StreetballPrimitive={CREATURE} -StreetballUniteAllowDev"
        )
        print(f"{'=' * 72}")
        return 0
    finally:
        shutil.rmtree(tmp_root, ignore_errors=True)
        if args.cleanup:
            cleanup_artifacts(orig_lock)
        if started_site:
            stop_local_site(site_proc)


if __name__ == "__main__":
    sys.exit(main())
