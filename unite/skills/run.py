"""UNITE reward plug-in for high-speed running and curve steering (PoRaceUnreal, CPU + GPU).

Morphology-agnostic (reads only root pose/velocity and ``cmd``) so it trains verified
UNITE v4 ``run`` brains for both ``humanoid`` and ``quadruped`` racers (e.g. ``unitree_r1_a5``
and ``go2``).

All per-step terms are bounded in [-1, 1] and logged with the ``task_`` prefix.
"""

from __future__ import annotations

import math

import numpy as np


def _world_to_body_xy(qw: float, qx: float, qy: float, qz: float, vx: float, vy: float) -> tuple[float, float]:
    """Rotate world-frame horizontal velocity into the robot's heading frame (yaw only)."""
    yaw = math.atan2(2.0 * (qw * qz + qx * qy), 1.0 - 2.0 * (qy * qy + qz * qz))
    c, s = math.cos(yaw), math.sin(yaw)
    return (c * vx + s * vy, -s * vx + c * vy)


def reward(env) -> dict[str, float]:
    """Per-step CPU reward terms for RealEarthEnv (all bounded in [-1, 1])."""
    qpos = env.d.qpos
    qvel = env.d.qvel
    cmd = env.cmd

    qw = float(qpos[3]) if qpos.shape[0] > 6 else 1.0
    qx = float(qpos[4]) if qpos.shape[0] > 6 else 0.0
    qy = float(qpos[5]) if qpos.shape[0] > 6 else 0.0
    qz = float(qpos[6]) if qpos.shape[0] > 6 else 0.0
    up_z = 1.0 - 2.0 * (qx * qx + qy * qy)

    vx = float(qvel[0]) if qvel.shape[0] > 5 else 0.0
    vy = float(qvel[1]) if qvel.shape[0] > 5 else 0.0
    wx = float(qvel[3]) if qvel.shape[0] > 5 else 0.0
    wy = float(qvel[4]) if qvel.shape[0] > 5 else 0.0
    wz = float(qvel[5]) if qvel.shape[0] > 5 else 0.0
    vx_b, vy_b = _world_to_body_xy(qw, qx, qy, qz, vx, vy)

    cmd_vx = float(cmd[0]) if len(cmd) > 0 else 0.0
    cmd_vy = float(cmd[1]) if len(cmd) > 1 else 0.0
    cmd_wz = float(cmd[2]) if len(cmd) > 2 else 0.0
    gate = 1.0 if cmd_vx > 0.25 else 0.0
    fwd_denom = max(cmd_vx, 0.3)
    fwd_ratio = float(np.clip(vx_b / fwd_denom, 0.0, 1.2))
    fwd_gate = float(np.clip(vx_b / fwd_denom, 0.0, 1.0))

    pace_err = (vx_b - cmd_vx) / 0.85
    run_pace = gate * (0.45 * math.exp(-(pace_err * pace_err)) + 0.25 * fwd_ratio)

    up_gate = float(np.clip((up_z - 0.70) / 0.30, 0.0, 1.0))
    run_upright = 0.20 * gate * fwd_gate * up_gate * math.exp(-(wx * wx + wy * wy) / 6.0)

    # Track commanded lateral velocity & yaw turn rate so racers carve curves in all directions.
    lat_err = (vy_b - cmd_vy) / 0.45
    run_lateral = 0.15 * gate * fwd_gate * math.exp(-(lat_err * lat_err))

    yaw_err = (wz - cmd_wz) / 0.45
    run_turn = 0.35 * gate * fwd_gate * math.exp(-(yaw_err * yaw_err))

    return {
        "run_pace": float(np.clip(run_pace, -1.0, 1.0)),
        "run_upright": float(np.clip(run_upright, -1.0, 1.0)),
        "run_lateral": float(np.clip(run_lateral, -1.0, 1.0)),
        "run_turn": float(np.clip(run_turn, -1.0, 1.0)),
    }


def reward_torch(state: dict) -> dict:
    """Vectorized GPU reward terms matching ``reward(env)``."""
    t = state["torch"]
    qpos = state["qpos"]
    qvel = state["qvel"]
    cmd = state["cmd"]
    dt = qpos.dtype
    dev = qpos.device
    zeros = t.zeros((qpos.shape[0],), dtype=dt, device=dev)

    if qpos.shape[1] > 6:
        qw, qx, qy, qz = qpos[:, 3], qpos[:, 4], qpos[:, 5], qpos[:, 6]
    else:
        qw, qx, qy, qz = zeros + 1.0, zeros, zeros, zeros
    up_z = 1.0 - 2.0 * (qx * qx + qy * qy)

    if qvel.shape[1] > 5:
        vx, vy, wx, wy, wz = qvel[:, 0], qvel[:, 1], qvel[:, 3], qvel[:, 4], qvel[:, 5]
    else:
        vx, vy, wx, wy, wz = zeros, zeros, zeros, zeros, zeros

    yaw = t.atan2(2.0 * (qw * qz + qx * qy), 1.0 - 2.0 * (qy * qy + qz * qz))
    c, s = t.cos(yaw), t.sin(yaw)
    vx_b = c * vx + s * vy
    vy_b = -s * vx + c * vy

    cmd_vx = cmd[:, 0].to(dt) if cmd.shape[1] > 0 else zeros
    cmd_vy = cmd[:, 1].to(dt) if cmd.shape[1] > 1 else zeros
    cmd_wz = cmd[:, 2].to(dt) if cmd.shape[1] > 2 else zeros
    gate = (cmd_vx > 0.25).to(dt)
    fwd_denom = cmd_vx.clamp(min=0.3)
    fwd_ratio = (vx_b / fwd_denom).clamp(0.0, 1.2)
    fwd_gate = (vx_b / fwd_denom).clamp(0.0, 1.0)

    pace_err = (vx_b - cmd_vx) / 0.85
    run_pace = gate * (0.45 * t.exp(-(pace_err * pace_err)) + 0.25 * fwd_ratio)

    up_gate = ((up_z - 0.70) / 0.30).clamp(0.0, 1.0)
    run_upright = 0.20 * gate * fwd_gate * up_gate * t.exp(-(wx * wx + wy * wy) / 6.0)

    lat_err = (vy_b - cmd_vy) / 0.45
    run_lateral = 0.15 * gate * fwd_gate * t.exp(-(lat_err * lat_err))

    yaw_err = (wz - cmd_wz) / 0.45
    run_turn = 0.35 * gate * fwd_gate * t.exp(-(yaw_err * yaw_err))

    return {
        "run_pace": t.clamp(run_pace, -1.0, 1.0),
        "run_upright": t.clamp(run_upright, -1.0, 1.0),
        "run_lateral": t.clamp(run_lateral, -1.0, 1.0),
        "run_turn": t.clamp(run_turn, -1.0, 1.0),
    }
