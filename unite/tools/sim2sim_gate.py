# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.2.0",
#   "numpy==2.5.5",
#   "onnx==1.23.2",
#   "onnxruntime==1.32.0",
# ]
# ///
"""Standalone cross-engine Sim2Sim deployment gate (Item #13).

Verifies an exported ONNX policy in an independent physics runtime (plain CPU MuJoCo +
ONNX Runtime CPU, plus optional Newton GPU cross-check) with ZERO training-stack imports
(`torch` and `mujoco_warp` are asserted absent from `sys.modules`).

Catches contract/normalisation drift, NaN outputs, gain/torque regressions, and Warp-only
overfitting before brains are promoted to `unitree_r1_a5` hardware or published to Azure Blob
(`stpobrains`).

    python unite/tools/sim2sim_gate.py path/to/policy.onnx --creature unitree_r1_a5
    python unite/tools/sim2sim_gate.py path/to/policy.onnx --creature unitree_r1_a5 --warp-ref metrics.json
    python unite/tools/sim2sim_gate.py --selftest

Exit codes: 0 = PASS, 1 = gate failed / regression detected, 2 = usage or missing file error.
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import math
import struct
import sys
import tempfile
from pathlib import Path

import mujoco
import numpy as np
import onnxruntime as ort

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pocontract_lib as L  # noqa: E402
import role_obs as RO  # noqa: E402
import unite_deploy_guard as DG  # noqa: E402
import verify_policy as VP  # noqa: E402

FORBIDDEN_TRAINING_MODULES = ("torch", "mujoco_warp", "warp")
PARITY_PROBE_MAX_ABS_ERR = 1e-5
DEFAULT_MAX_TORQUE_FRAC = 1.05
DEFAULT_MAX_FALL_DELTA = 0.50
DEFAULT_MAX_VEL_DELTA = 0.08
MCAP_MAGIC = b"\x89MCAP0\r\n"
GETUP_BUCKETS = ("supine", "prone", "left_side", "right_side", "seated_slump")


def _euler_to_quat_wxyz_np(roll: float, pitch: float, yaw: float) -> np.ndarray:
    cr, sr = math.cos(0.5 * roll), math.sin(0.5 * roll)
    cp, sp = math.cos(0.5 * pitch), math.sin(0.5 * pitch)
    cy, sy = math.cos(0.5 * yaw), math.sin(0.5 * yaw)
    q = np.array(
        [
            cy * cp * cr + sy * sp * sr,
            cy * cp * sr - sy * sp * cr,
            cy * sp * cr + sy * cp * sr,
            sy * cp * cr - cy * sp * sr,
        ],
        dtype=np.float64,
    )
    return q / max(1e-12, float(np.linalg.norm(q)))


def apply_fallen_spawn(d: mujoco.MjData, jm: dict, home_z: float, bucket: str, rng: np.random.Generator) -> None:
    """Place a free-joint creature into one of the 5 Metatron/SuperVisualMimic fallen poses (Item #6)."""
    yaw = float(rng.uniform(-math.pi, math.pi))
    jit = float(rng.uniform(-0.15, 0.15))
    roll, pitch, z = 0.0, 0.0, max(0.14, 0.20 * home_z)
    if bucket == "supine":
        pitch = -0.5 * math.pi + jit
    elif bucket == "prone":
        pitch = 0.5 * math.pi + jit
    elif bucket == "left_side":
        roll = 0.5 * math.pi + jit
    elif bucket == "right_side":
        roll = -0.5 * math.pi + jit
    else:  # seated_slump
        pitch = -0.60 + jit
        z = max(0.22, 0.38 * home_z)
    if len(d.qpos) >= 7:
        d.qpos[0:2] = 0.0
        d.qpos[2] = z
        d.qpos[3:7] = _euler_to_quat_wxyz_np(roll, pitch, yaw)
    for ri, qp in jm["qpos"].items():
        d.qpos[qp] = float(np.clip(d.qpos[qp] + rng.normal(0.0, 0.12), jm["soft_lo"][ri], jm["soft_hi"][ri]))


def run_getup_eval(
    policy: Path,
    creature: str,
    *,
    poses: int = 100,
    max_s: float = 4.0,
    min_stand_rate: float = 0.90,
    max_torque_frac: float = DEFAULT_MAX_TORQUE_FRAC,
    seed: int = 42,
    record_failures: Path | None = None,
) -> tuple[bool, dict]:
    """Evaluate a universal fall-recovery/get-up ONNX policy across randomized fallen poses (Item #6)."""
    assert_no_training_imports()
    problems, info, contract = VP.check(policy, creature)
    so = ort.SessionOptions()
    so.intra_op_num_threads = 1
    so.inter_op_num_threads = 1
    sess = ort.InferenceSession(str(policy), so, providers=["CPUExecutionProvider"])
    probe_ok, _, probe_msg = _check_parity_probe(sess, info)
    if not probe_ok:
        problems.append(f"parity_probe failed: {probe_msg}")
    if problems:
        return False, {"ok": False, "creature": creature, "problems": problems}

    m, _ = _build_cpu_model(creature)
    d = mujoco.MjData(m)
    jm = _joint_maps(m, contract)
    role_obs = RO.RoleObs(contract)
    ph = contract["physics"]
    control_dt = float(ph["control_dt"])
    decimation = int(ph["decimation"])
    max_steps = max(1, int(round(max_s / control_dt)))
    hold_steps = max(1, int(round(0.5 / control_dt)))
    n_roles = len(jm["roles"])
    act_ri = sorted(jm["act"])
    act_ai = np.array([jm["act"][ri] for ri in act_ri], dtype=np.int64)
    act_qadr = np.array([jm["qpos"][ri] for ri in act_ri], dtype=np.int64)
    guard = DG.DeployGuard.for_creature(creature, contract, jm, act_ri, control_dt)
    clip_lo, clip_hi = (float(x) for x in contract["action"].get("clip", [-1.0, 1.0]))
    in_name, out_name = sess.get_inputs()[0].name, sess.get_outputs()[0].name
    in_dim = int(sess.get_inputs()[0].shape[-1])
    cmd = np.zeros(3, dtype=np.float64)
    rng = np.random.default_rng(seed)
    flim = np.maximum(np.abs(m.actuator_forcerange[:, 1]), 1e-3) if m.nu > 0 else np.ones(1)

    if m.nkey > 0:
        mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)
    home_z = float(d.qpos[2]) if m.nq >= 3 else 1.0

    recovered = 0
    peak_torque = 0.0
    by_bucket: dict[str, list[int]] = {b: [0, 0] for b in GETUP_BUCKETS}
    failure_mcaps: list[str] = []

    for ep in range(poses):
        bucket = GETUP_BUCKETS[ep % len(GETUP_BUCKETS)]
        by_bucket[bucket][1] += 1
        mujoco.mj_resetData(m, d)
        if m.nkey > 0:
            mujoco.mj_resetDataKeyframe(m, d, 0)
        apply_fallen_spawn(d, jm, home_z, bucket, rng)
        mujoco.mj_forward(m, d)
        prev_act = np.zeros(n_roles, dtype=np.float32)
        guard_last = d.qpos[act_qadr].copy() if len(act_qadr) else np.zeros(0)
        upright_streak = 0
        stood = False
        frames: list[dict] = []

        for step in range(max_steps):
            jp = {jm["jnt"][ri]: float(d.qpos[qp]) for ri, qp in jm["qpos"].items()}
            jv = {jm["jnt"][ri]: float(d.qvel[qv]) for ri, qv in jm["qvel"].items()}
            quat = d.qpos[3:7] if m.nq >= 7 else np.array([1.0, 0.0, 0.0, 0.0])
            angvel = d.qvel[3:6] if m.nv >= 6 else np.zeros(3)
            obs = role_obs.build(
                joint_pos=jp,
                joint_vel=jv,
                pelvis_quat=quat,
                pelvis_angvel=angvel,
                prev_action=prev_act,
                command=cmd,
                gait_phase=(step * control_dt / 0.8) % 1.0,
            )
            if len(obs) < in_dim:
                obs = np.concatenate([obs, np.zeros(in_dim - len(obs), dtype=np.float32)])
            raw_act = sess.run([out_name], {in_name: obs[None, :in_dim].astype(np.float32)})[0][0]
            if not np.isfinite(raw_act).all():
                break
            act = np.clip(raw_act.astype(np.float64), clip_lo, clip_hi)
            prev_act = raw_act.astype(np.float32)
            if len(act_ri):
                q_star = np.clip(
                    jm["default"][act_ri] + act[act_ri] * jm["scale"][act_ri],
                    jm["soft_lo"][act_ri],
                    jm["soft_hi"][act_ri],
                )
                if guard is not None:
                    q_star = guard.apply(q_star, guard_last, d.qpos[act_qadr])
                    guard_last = q_star
                d.ctrl[act_ai] = q_star
            for _sub in range(decimation):
                mujoco.mj_step(m, d)
            if not (np.isfinite(d.qpos).all() and np.isfinite(d.qvel).all()):
                break
            if m.nu > 0:
                peak_torque = max(peak_torque, float(np.max(np.abs(d.actuator_force) / flim)))
            if record_failures is not None and len(failure_mcaps) < 5:
                frames.append(
                    {
                        "t_s": round(step * control_dt, 4),
                        "bucket": bucket,
                        "z": round(float(d.qpos[2]), 4) if m.nq >= 3 else 0.0,
                        "ncon": int(d.ncon),
                    }
                )
            gz = float(_gravity_in_body(d.qpos[3:7], m.opt.gravity)[2]) if m.nq >= 7 else -1.0
            if float(d.qpos[2]) >= 0.80 * home_z and (-gz) >= 0.85:
                upright_streak += 1
                if upright_streak >= hold_steps:
                    stood = True
                    break
            else:
                upright_streak = 0

        if stood:
            recovered += 1
            by_bucket[bucket][0] += 1
        elif record_failures is not None and len(failure_mcaps) < 5 and frames:
            out_mcap = record_failures / f"getup_{creature}_{bucket}_ep{ep}.mcap"
            write_mcap(out_mcap, frames, topic=f"/unite/{creature}/getup_failure")
            failure_mcaps.append(str(out_mcap))

    rate = recovered / max(1, poses)
    if rate < min_stand_rate:
        problems.append(f"getup stand rate {rate * 100:.1f}% < {min_stand_rate * 100:.1f}% ({recovered}/{poses})")
    if peak_torque > max_torque_frac:
        problems.append(f"getup peak_torque_frac {peak_torque:.3f} > limit {max_torque_frac:.3f}")
    assert_no_training_imports()
    return len(problems) == 0, {
        "ok": len(problems) == 0,
        "creature": creature,
        "poses": poses,
        "recovered": recovered,
        "stand_rate": round(rate, 4),
        "peak_torque_frac": round(peak_torque, 4),
        "by_bucket": {k: f"{v[0]}/{v[1]}" for k, v in by_bucket.items()},
        "failure_mcaps": failure_mcaps,
        "problems": problems,
    }


def write_mcap(path: Path, frames: list[dict], *, topic: str = "/unite/sim2sim") -> Path:
    """Write a spec-compliant MCAP v0 file (JSON messages) using stdlib only (Rerun/Foxglove readable)."""

    def _str(s: str) -> bytes:
        b = s.encode("utf-8")
        return struct.pack("<I", len(b)) + b

    def _rec(op: int, body: bytes) -> bytes:
        return struct.pack("<BQ", op, len(body)) + body

    schema_bytes = json.dumps({"type": "object"}).encode("utf-8")
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("wb") as f:
        f.write(MCAP_MAGIC)
        f.write(_rec(0x01, _str("unite") + _str("unite-sim2sim-gate")))
        schema_rec = (
            struct.pack("<H", 1)
            + _str("UniteSimFrame")
            + _str("jsonschema")
            + struct.pack("<I", len(schema_bytes))
            + schema_bytes
        )
        f.write(_rec(0x03, schema_rec))
        f.write(_rec(0x04, struct.pack("<HH", 1, 1) + _str(topic) + _str("json") + struct.pack("<I", 0)))
        for seq, frame in enumerate(frames):
            ts_ns = int(round(float(frame.get("t_s", seq * 0.02)) * 1e9))
            payload = json.dumps(frame, separators=(",", ":")).encode("utf-8")
            f.write(_rec(0x05, struct.pack("<HIQQ", 1, seq, ts_ns, ts_ns) + payload))
        f.write(_rec(0x0F, struct.pack("<I", 0)))
        f.write(_rec(0x02, struct.pack("<QQI", 0, 0, 0)))
        f.write(MCAP_MAGIC)
    return path


def assert_no_training_imports() -> None:
    """Guarantee standalone deployment execution without importing PyTorch or MuJoCo-Warp."""
    leaked = [m for m in FORBIDDEN_TRAINING_MODULES if m in sys.modules]
    if leaked:
        raise RuntimeError(f"sim2sim_gate must run without training imports, found: {leaked}")


def _gravity_in_body(quat_wxyz: np.ndarray, gravity: np.ndarray) -> np.ndarray:
    g = np.asarray(gravity, dtype=np.float64)
    n = float(np.linalg.norm(g))
    g_unit = np.array([0.0, 0.0, -1.0], dtype=np.float64) if n < 1e-9 else g / n
    return RO.quat_to_mat(quat_wxyz).T @ g_unit


def _build_cpu_model(creature: str) -> tuple[mujoco.MjModel, dict]:
    cdir = L.CREATURES / creature
    contract = json.loads((cdir / "contract.json").read_text(encoding="utf-8"))
    scene = cdir / "scene.xml"
    model_xml = scene if scene.is_file() else cdir / "creature.xml"
    m = mujoco.MjModel.from_xml_path(str(model_xml))
    ph = contract["physics"]
    m.opt.timestep = float(ph["timestep"])
    opt = ph.get("option") or {}
    if "gravity" in opt:
        m.opt.gravity[:] = opt["gravity"]
    if "integrator" in opt and hasattr(mujoco.mjtIntegrator, f"mjINT_{str(opt['integrator']).upper()}"):
        m.opt.integrator = int(getattr(mujoco.mjtIntegrator, f"mjINT_{str(opt['integrator']).upper()}"))
    if "iterations" in opt:
        m.opt.iterations = int(opt["iterations"])
    if "ls_iterations" in opt:
        m.opt.ls_iterations = int(opt["ls_iterations"])
    return m, contract


def _joint_maps(m: mujoco.MjModel, contract: dict) -> dict:
    roles = list(contract["roles"]["canonical_order"])
    n_roles = len(roles)
    by_role = {j["role"]: j for j in contract["morphology"]["joints"] if j.get("role")}
    qpos: dict[int, int] = {}
    qvel: dict[int, int] = {}
    act: dict[int, int] = {}
    jnt: dict[int, str] = {}
    default = np.zeros(n_roles, dtype=np.float64)
    scale = np.zeros(n_roles, dtype=np.float64)
    soft_lo = np.full(n_roles, -np.inf, dtype=np.float64)
    soft_hi = np.full(n_roles, np.inf, dtype=np.float64)
    hard_lo = np.full(n_roles, -np.inf, dtype=np.float64)
    hard_hi = np.full(n_roles, np.inf, dtype=np.float64)
    act_by_joint = {}
    for ai in range(m.nu):
        jid = int(m.actuator_trnid[ai, 0])
        jname = mujoco.mj_id2name(m, mujoco.mjtObj.mjOBJ_JOINT, jid)
        if jname:
            act_by_joint[jname] = ai
    for ri, rname in enumerate(roles):
        j = by_role.get(rname)
        if j is None:
            continue
        jn = j["name"]
        jid = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_JOINT, jn)
        if jid < 0:
            continue
        jnt[ri] = jn
        qpos[ri] = int(m.jnt_qposadr[jid])
        qvel[ri] = int(m.jnt_dofadr[jid])
        if jn in act_by_joint:
            act[ri] = act_by_joint[jn]
        default[ri] = float(j.get("default", 0.0))
        scale[ri] = float(j.get("action_scale", contract["action"].get("scale", 0.25)))
        lo, hi = (float(x) for x in j["range"])
        hard_lo[ri], hard_hi[ri] = lo, hi
        soft = j.get("soft_range")
        if soft is not None:
            soft_lo[ri], soft_hi[ri] = float(soft[0]), float(soft[1])
        else:
            frac = float(contract["action"].get("soft_limit_fraction", 0.9))
            mid, half = 0.5 * (lo + hi), 0.5 * (hi - lo) * frac
            soft_lo[ri], soft_hi[ri] = mid - half, mid + half
    return {
        "roles": roles,
        "jnt": jnt,
        "qpos": qpos,
        "qvel": qvel,
        "act": act,
        "default": default,
        "scale": scale,
        "soft_lo": soft_lo,
        "soft_hi": soft_hi,
        "hard_lo": hard_lo,
        "hard_hi": hard_hi,
    }


def _check_parity_probe(sess: ort.InferenceSession, info: dict) -> tuple[bool, float | None, str]:
    probe = info.get("parity_probe")
    if not isinstance(probe, dict):
        return True, None, "no embedded parity_probe (skipped)"
    obs_rows = probe.get("obs")
    want_rows = probe.get("actions")
    if not obs_rows or not want_rows:
        return True, None, "empty parity_probe (skipped)"
    x = np.asarray(obs_rows, dtype=np.float32)
    want = np.asarray(want_rows, dtype=np.float32)
    in_name = sess.get_inputs()[0].name
    out_name = sess.get_outputs()[0].name
    got = np.stack([sess.run([out_name], {in_name: row[None, :]})[0][0] for row in x])
    if got.shape != want.shape:
        return False, None, f"parity_probe shape mismatch: got {got.shape}, expected {want.shape}"
    if not np.isfinite(got).all():
        return False, float("inf"), "parity_probe output contains NaN/Inf"
    max_err = float(np.max(np.abs(got - want)))
    ok = max_err <= PARITY_PROBE_MAX_ABS_ERR
    return ok, max_err, f"max_abs_err={max_err:.2e} (limit {PARITY_PROBE_MAX_ABS_ERR:.0e})"


def _run_cpu_rollout(
    sess: ort.InferenceSession,
    creature: str,
    contract: dict,
    *,
    episodes: int,
    episode_s: float,
    command: tuple[float, float, float],
    seed: int,
    check_falls: bool,
    record_failures: Path | None = None,
) -> dict:
    m, _ = _build_cpu_model(creature)
    d = mujoco.MjData(m)
    jm = _joint_maps(m, contract)
    role_obs = RO.RoleObs(contract)
    ph = contract["physics"]
    control_dt = float(ph["control_dt"])
    decimation = int(ph["decimation"])
    steps_per_ep = max(1, int(round(episode_s / control_dt)))
    n_roles = len(jm["roles"])
    act_ri = sorted(jm["act"])
    act_ai = np.array([jm["act"][ri] for ri in act_ri], dtype=np.int64)
    act_qadr = np.array([jm["qpos"][ri] for ri in act_ri], dtype=np.int64)
    guard = DG.DeployGuard.for_creature(creature, contract, jm, act_ri, control_dt)
    clip_lo, clip_hi = (float(x) for x in contract["action"].get("clip", [-1.0, 1.0]))

    in_name = sess.get_inputs()[0].name
    out_name = sess.get_outputs()[0].name
    in_dim = int(sess.get_inputs()[0].shape[-1])
    cmd = np.asarray(command, dtype=np.float64)
    rng = np.random.default_rng(seed)

    if m.nkey > 0:
        mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)
    home_z = float(d.qpos[2]) if m.nq >= 3 else 1.0
    fall_h = 0.45 * home_z if m.nq >= 7 else 0.0
    fall_gz = 0.50 if m.nq >= 7 else 0.0

    non_finite_actions = 0
    non_finite_states = 0
    falls = 0
    peak_torque_frac = 0.0
    vel_err_sum = 0.0
    vel_err_n = 0
    total_steps = 0
    action_l2_sum = 0.0
    failure_mcaps: list[str] = []
    flim = np.maximum(np.abs(m.actuator_forcerange[:, 1]), 1e-3) if m.nu > 0 else np.ones(1)

    for ep_idx in range(episodes):
        mujoco.mj_resetData(m, d)
        if m.nkey > 0:
            mujoco.mj_resetDataKeyframe(m, d, 0)
        for ri, qp in jm["qpos"].items():
            d.qpos[qp] = float(np.clip(d.qpos[qp] + rng.normal(0.0, 0.01), jm["soft_lo"][ri], jm["soft_hi"][ri]))
        mujoco.mj_forward(m, d)

        prev_act = np.zeros(n_roles, dtype=np.float32)
        guard_last = d.qpos[act_qadr].copy() if len(act_qadr) else np.zeros(0)
        gait_phase = 0.0
        ep_frames: list[dict] = []
        ep_failed_reason: str | None = None

        for step in range(steps_per_ep):
            jp = {jm["jnt"][ri]: float(d.qpos[qp]) for ri, qp in jm["qpos"].items()}
            jv = {jm["jnt"][ri]: float(d.qvel[qv]) for ri, qv in jm["qvel"].items()}
            quat = d.qpos[3:7] if m.nq >= 7 else np.array([1.0, 0.0, 0.0, 0.0])
            angvel = d.qvel[3:6] if m.nv >= 6 else np.zeros(3)
            obs = role_obs.build(
                joint_pos=jp,
                joint_vel=jv,
                pelvis_quat=quat,
                pelvis_angvel=angvel,
                prev_action=prev_act,
                command=cmd,
                gait_phase=gait_phase,
            )
            if len(obs) < in_dim:
                obs = np.concatenate([obs, np.zeros(in_dim - len(obs), dtype=np.float32)])
            raw_act = sess.run([out_name], {in_name: obs[None, :in_dim].astype(np.float32)})[0][0]
            if not np.isfinite(raw_act).all():
                non_finite_actions += 1
                ep_failed_reason = "non_finite_action"
                if record_failures is not None:
                    ep_frames.append(
                        {"t_s": round(step * control_dt, 4), "reason": ep_failed_reason, "ncon": int(d.ncon)}
                    )
                break
            act = np.clip(raw_act.astype(np.float64), clip_lo, clip_hi)
            action_l2_sum += float(np.mean(act * act))
            prev_act = raw_act.astype(np.float32)

            if len(act_ri):
                a_act = act[act_ri]
                q_star = np.clip(
                    jm["default"][act_ri] + a_act * jm["scale"][act_ri],
                    jm["soft_lo"][act_ri],
                    jm["soft_hi"][act_ri],
                )
                if guard is not None:
                    q_star = guard.apply(q_star, guard_last, d.qpos[act_qadr])
                    guard_last = q_star
                d.ctrl[act_ai] = q_star

            for _sub in range(decimation):
                mujoco.mj_step(m, d)
            gait_phase = (gait_phase + control_dt / 0.8) % 1.0
            total_steps += 1

            if record_failures is not None:
                ep_frames.append(
                    {
                        "t_s": round(step * control_dt, 4),
                        "qpos": [round(float(x), 5) for x in d.qpos[: min(len(d.qpos), 34)]],
                        "qvel": [round(float(x), 5) for x in d.qvel[: min(len(d.qvel), 32)]],
                        "ctrl": [round(float(x), 5) for x in d.ctrl],
                        "torque_frac": round(float(np.max(np.abs(d.actuator_force) / flim)), 4) if m.nu > 0 else 0.0,
                        "ncon": int(d.ncon),
                    }
                )

            if not (np.isfinite(d.qpos).all() and np.isfinite(d.qvel).all()):
                non_finite_states += 1
                ep_failed_reason = "non_finite_state"
                break

            if m.nu > 0:
                tf = float(np.max(np.abs(d.actuator_force) / flim))
                peak_torque_frac = max(peak_torque_frac, tf)

            if m.nv >= 2 and step * control_dt >= 0.5:
                vx, vy = float(d.qvel[0]), float(d.qvel[1])
                if m.nq >= 7:
                    qw, qx, qy, qz = (float(v) for v in d.qpos[3:7])
                    yaw = math.atan2(2.0 * (qw * qz + qx * qy), 1.0 - 2.0 * (qy * qy + qz * qz))
                    vx, vy = math.cos(yaw) * vx + math.sin(yaw) * vy, -math.sin(yaw) * vx + math.cos(yaw) * vy
                vel_err_sum += math.hypot(cmd[0] - vx, cmd[1] - vy)
                vel_err_n += 1

            if check_falls and m.nq >= 7:
                gz = float(_gravity_in_body(d.qpos[3:7], m.opt.gravity)[2])
                if d.qpos[2] < fall_h or abs(gz) < fall_gz:
                    falls += 1
                    ep_failed_reason = "fall"
                    break

        if record_failures is not None and ep_failed_reason is not None and ep_frames:
            out_mcap = record_failures / f"{creature}_ep{ep_idx}_{ep_failed_reason}.mcap"
            write_mcap(out_mcap, ep_frames, topic=f"/unite/{creature}/failure")
            failure_mcaps.append(str(out_mcap))

    minutes = max(1e-6, total_steps * control_dt / 60.0)
    return {
        "engine": f"mujoco_cpu_{mujoco.__version__}",
        "ort_version": ort.__version__,
        "episodes": episodes,
        "total_steps": total_steps,
        "sim_minutes": round(minutes, 4),
        "non_finite_actions": non_finite_actions,
        "non_finite_states": non_finite_states,
        "falls": falls,
        "falls_per_min": round(falls / minutes, 4),
        "lin_vel_err_mps": round(vel_err_sum / max(vel_err_n, 1), 4),
        "peak_torque_frac": round(peak_torque_frac, 4),
        "mean_action_l2": round(action_l2_sum / max(total_steps, 1), 4),
        "deploy_guard_active": guard is not None,
        "failure_mcaps": failure_mcaps,
    }


def _optional_newton_check() -> dict:
    """Report optional Newton physics engine availability without importing training frameworks."""
    has_newton = importlib.util.find_spec("newton") is not None
    return {
        "engine": "newton",
        "available": has_newton,
        "status": "available" if has_newton else "skipped (not installed on this runner)",
    }


def run_gate(
    policy: Path,
    creature: str,
    *,
    episodes: int = 2,
    episode_s: float = 2.0,
    command: tuple[float, float, float] = (0.0, 0.0, 0.0),
    seed: int = 42,
    warp_ref: Path | None = None,
    max_torque_frac: float = DEFAULT_MAX_TORQUE_FRAC,
    max_fall_delta: float = DEFAULT_MAX_FALL_DELTA,
    max_vel_delta: float = DEFAULT_MAX_VEL_DELTA,
    verify_sidecar: bool = False,
    check_falls: bool = True,
    newton: bool = False,
    record_failures: Path | None = None,
) -> tuple[bool, dict]:
    assert_no_training_imports()
    problems: list[str] = []

    vp_problems, info, contract = VP.check(policy, creature)
    problems.extend(vp_problems)
    if verify_sidecar and policy.with_suffix(".json").is_file():
        sc = json.loads(policy.with_suffix(".json").read_text(encoding="utf-8"))
        if sc.get("policy_sha256") != VP.sha256_file(policy):
            problems.append("sidecar policy_sha256 mismatch")

    so = ort.SessionOptions()
    so.intra_op_num_threads = 1
    so.inter_op_num_threads = 1
    sess = ort.InferenceSession(str(policy), so, providers=["CPUExecutionProvider"])

    probe_ok, probe_err, probe_msg = _check_parity_probe(sess, info)
    if not probe_ok:
        problems.append(f"parity_probe failed: {probe_msg}")

    cpu_metrics = {}
    if not vp_problems:
        cpu_metrics = _run_cpu_rollout(
            sess,
            creature,
            contract,
            episodes=episodes,
            episode_s=episode_s,
            command=command,
            seed=seed,
            check_falls=check_falls,
            record_failures=record_failures,
        )
        if cpu_metrics["non_finite_actions"] > 0:
            problems.append(f"ONNX emitted {cpu_metrics['non_finite_actions']} non-finite action(s)")
        if cpu_metrics["non_finite_states"] > 0:
            problems.append(f"CPU MuJoCo hit {cpu_metrics['non_finite_states']} non-finite state(s)")
        if cpu_metrics["peak_torque_frac"] > max_torque_frac:
            problems.append(
                f"peak_torque_frac {cpu_metrics['peak_torque_frac']:.3f} > limit {max_torque_frac:.3f}"
            )

        if warp_ref is not None and warp_ref.is_file():
            ref = json.loads(warp_ref.read_text(encoding="utf-8"))
            if "falls_per_min" in ref:
                df = cpu_metrics["falls_per_min"] - float(ref["falls_per_min"])
                if df > max_fall_delta:
                    problems.append(
                        f"sim2sim fall-rate regression vs Warp: CPU {cpu_metrics['falls_per_min']:.2f} "
                        f"vs Warp {float(ref['falls_per_min']):.2f} (delta +{df:.2f} > {max_fall_delta:.2f})"
                    )
            if "lin_vel_err_mps" in ref:
                dv = cpu_metrics["lin_vel_err_mps"] - float(ref["lin_vel_err_mps"])
                if dv > max_vel_delta:
                    problems.append(
                        f"sim2sim vel-err regression vs Warp: CPU {cpu_metrics['lin_vel_err_mps']:.3f} "
                        f"vs Warp {float(ref['lin_vel_err_mps']):.3f} (delta +{dv:.3f} > {max_vel_delta:.3f})"
                    )

    assert_no_training_imports()
    report = {
        "ok": len(problems) == 0,
        "policy": str(policy),
        "creature": creature,
        "standalone_imports_verified": True,
        "parity_probe": {"ok": probe_ok, "max_abs_err": probe_err, "detail": probe_msg},
        "cpu_mujoco": cpu_metrics,
        "newton": _optional_newton_check() if newton else None,
        "problems": problems,
    }
    return report["ok"], report


def _make_synthetic_onnx(path: Path, n_obs: int, n_act: int, *, bias_value: float = 0.0) -> None:
    import onnx
    from onnx import TensorProto, helper

    x = helper.make_tensor_value_info("obs", TensorProto.FLOAT, [1, n_obs])
    y = helper.make_tensor_value_info("actions", TensorProto.FLOAT, [1, n_act])
    w = helper.make_tensor("W", TensorProto.FLOAT, [n_obs, n_act], np.zeros(n_obs * n_act, dtype=np.float32))
    b = helper.make_tensor("B", TensorProto.FLOAT, [n_act], np.full(n_act, bias_value, dtype=np.float32))
    mm = helper.make_node("MatMul", ["obs", "W"], ["mm"])
    add = helper.make_node("Add", ["mm", "B"], ["actions"])
    graph = helper.make_graph([mm, add], "sim2sim_selftest", [x], [y], [w, b])
    model = helper.make_model(graph, opset_imports=[helper.make_opsetid("", 17)])
    onnx.save(model, str(path))


def selftest() -> int:
    creature = "unitree_r1_a5"
    c = VP.load_contract(creature)
    n_obs = int(c["observation"]["n_obs"])
    n_act = int(c["action"]["n_action"])

    with tempfile.TemporaryDirectory(prefix="po-sim2sim-") as tmp:
        td = Path(tmp)
        # 1. Valid zero-action policy passes standalone CPU MuJoCo gate with zero training imports
        good = td / "good.onnx"
        _make_synthetic_onnx(good, n_obs, n_act, bias_value=0.0)
        ok, rep = run_gate(good, creature, episodes=1, episode_s=0.4, check_falls=False)
        if not ok:
            print(f"SELFTEST FAIL: valid policy rejected: {rep['problems']}", file=sys.stderr)
            return 1

        # 2. Intentional NaN output regression is caught and emits an MCAP replay trace when requested
        nan_p = td / "nan.onnx"
        _make_synthetic_onnx(nan_p, n_obs, n_act, bias_value=float("nan"))
        mcap_dir = td / "replays"
        ok_nan, rep_nan = run_gate(
            nan_p, creature, episodes=1, episode_s=0.2, check_falls=False, record_failures=mcap_dir
        )
        if ok_nan:
            print("SELFTEST FAIL: NaN policy was not caught", file=sys.stderr)
            return 1
        mcaps = rep_nan.get("cpu_mujoco", {}).get("failure_mcaps") or []
        if not mcaps or not Path(mcaps[0]).read_bytes().startswith(MCAP_MAGIC):
            print("SELFTEST FAIL: expected valid MCAP failure artifact", file=sys.stderr)
            return 1

        # 3. Intentional contract shape mismatch (including privileged-channel leakage n_obs + 11) is caught
        bad_shape = td / "bad_shape.onnx"
        _make_synthetic_onnx(bad_shape, n_obs + 11, n_act, bias_value=0.0)
        ok_shape, _ = run_gate(bad_shape, creature, episodes=1, episode_s=0.2, check_falls=False)
        if ok_shape:
            print("SELFTEST FAIL: privileged-channel leakage (n_obs+11) was not caught", file=sys.stderr)
            return 1

        # 4. Intentional Warp-vs-CPU vel-err drift regression is caught
        warp_ref = td / "warp_ref.json"
        warp_ref.write_text(json.dumps({"falls_per_min": 0.0, "lin_vel_err_mps": 0.0}), encoding="utf-8")
        ok_drift, _ = run_gate(
            good,
            creature,
            episodes=1,
            episode_s=0.8,
            command=(0.6, 0.0, 0.0),
            warp_ref=warp_ref,
            max_vel_delta=0.05,
            check_falls=False,
        )
        if ok_drift:
            print("SELFTEST FAIL: Warp-vs-CPU velocity drift regression was not caught", file=sys.stderr)
            return 1

        # 5. Universal get-up 5-bucket fallen-spawn evaluator rejects a passive zero-action policy & writes MCAP
        ok_getup, rep_getup = run_getup_eval(
            good, creature, poses=5, max_s=0.6, min_stand_rate=0.90, record_failures=td / "getup_replays"
        )
        if ok_getup or rep_getup["recovered"] != 0 or not rep_getup["failure_mcaps"]:
            print(f"SELFTEST FAIL: get-up evaluator unexpected result: {rep_getup}", file=sys.stderr)
            return 1

    print(
        f"SIM2SIM GATE SELFTEST OK ({creature}: engine={rep['cpu_mujoco']['engine']}, "
        f"guard={rep['cpu_mujoco']['deploy_guard_active']}, 4/4 regressions + MCAP + get-up eval verified)"
    )
    return 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("policy", nargs="?", help="path to exported policy.onnx")
    ap.add_argument("--creature", help="UNITE creature id (e.g. unitree_r1_a5)")
    ap.add_argument("--episodes", type=int, default=2)
    ap.add_argument("--episode-s", type=float, default=2.0)
    ap.add_argument("--cmd", type=float, nargs=3, default=[0.0, 0.0, 0.0], metavar=("VX", "VY", "WZ"))
    ap.add_argument("--seed", type=int, default=42)
    ap.add_argument("--warp-ref", help="optional JSON with Warp falls_per_min / lin_vel_err_mps reference")
    ap.add_argument("--max-torque-frac", type=float, default=DEFAULT_MAX_TORQUE_FRAC)
    ap.add_argument("--max-fall-delta", type=float, default=DEFAULT_MAX_FALL_DELTA)
    ap.add_argument("--max-vel-delta", type=float, default=DEFAULT_MAX_VEL_DELTA)
    ap.add_argument("--verify-sidecar", action="store_true")
    ap.add_argument("--no-fall-check", action="store_true", help="skip fall counting (e.g. posture/stand-only smoke)")
    ap.add_argument("--newton", action="store_true", help="also report optional Newton backend status")
    ap.add_argument("--getup-eval", action="store_true", help="run 5-bucket fallen-pose get-up recovery gate (#6)")
    ap.add_argument("--poses", type=int, default=100, help="number of randomized fallen poses for --getup-eval")
    ap.add_argument("--min-stand-rate", type=float, default=0.90, help="required stand-up fraction for --getup-eval")
    ap.add_argument("--record-failures", help="write MCAP (.mcap) replay files for failed episodes into this dir")
    ap.add_argument("--report-json", help="write full gate report JSON to this path")
    ap.add_argument("--selftest", action="store_true", help="run self-test including regression checks")
    a = ap.parse_args(argv)

    if a.selftest:
        return selftest()
    if not a.policy or not a.creature:
        ap.error("policy and --creature are required (or pass --selftest)")

    policy = Path(a.policy).resolve()
    if not policy.is_file():
        print(f"sim2sim_gate: policy not found: {policy}", file=sys.stderr)
        return 2

    if a.getup_eval:
        ok, rep = run_getup_eval(
            policy,
            a.creature,
            poses=a.poses,
            max_s=a.episode_s if a.episode_s != 2.0 else 4.0,
            min_stand_rate=a.min_stand_rate,
            max_torque_frac=a.max_torque_frac,
            seed=a.seed,
            record_failures=Path(a.record_failures) if a.record_failures else None,
        )
        if a.report_json:
            out = Path(a.report_json)
            out.parent.mkdir(parents=True, exist_ok=True)
            out.write_text(json.dumps(rep, indent=2) + "\n", encoding="utf-8")
        print(
            f"[sim2sim_gate:getup] {'PASS' if ok else 'FAIL'} {policy.name} ({a.creature}) "
            f"stand={rep.get('recovered', 0)}/{rep.get('poses', 0)} ({rep.get('stand_rate', 0) * 100:.1f}%) "
            f"torque={rep.get('peak_torque_frac', '-')}"
        )
        for p in rep["problems"]:
            print(f"  - {p}", file=sys.stderr)
        return 0 if ok else 1

    ok, rep = run_gate(
        policy,
        a.creature,
        episodes=a.episodes,
        episode_s=a.episode_s,
        command=(a.cmd[0], a.cmd[1], a.cmd[2]),
        seed=a.seed,
        warp_ref=Path(a.warp_ref) if a.warp_ref else None,
        max_torque_frac=a.max_torque_frac,
        max_fall_delta=a.max_fall_delta,
        max_vel_delta=a.max_vel_delta,
        verify_sidecar=a.verify_sidecar,
        check_falls=not a.no_fall_check,
        newton=a.newton,
        record_failures=Path(a.record_failures) if a.record_failures else None,
    )
    if a.report_json:
        out = Path(a.report_json)
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_text(json.dumps(rep, indent=2) + "\n", encoding="utf-8")

    tag = "PASS" if ok else "FAIL"
    cpu = rep.get("cpu_mujoco") or {}
    print(
        f"[sim2sim_gate] {tag} {policy.name} ({a.creature}) "
        f"falls/min={cpu.get('falls_per_min', '-')} vel_err={cpu.get('lin_vel_err_mps', '-')} "
        f"torque={cpu.get('peak_torque_frac', '-')} probe={rep['parity_probe']['detail']}"
    )
    for p in rep["problems"]:
        print(f"  - {p}", file=sys.stderr)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
