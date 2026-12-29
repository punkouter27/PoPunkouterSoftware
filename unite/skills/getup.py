"""UNITE reward plug-in scaffold for fall recovery / stand-up (CPU + GPU).

Morphology-agnostic (reads only root pose/velocity and ``home_z``) so it can train
verified UNITE v4 ``getup`` brains for both ``humanoid`` and ``quadruped`` creatures
(e.g. ``unitree_r1_a5`` and ``go2`` in PoRaceUnreal).

All per-step terms are bounded in [-1, 1] and logged with the ``task_`` prefix.
"""

from __future__ import annotations

import math

import numpy as np


def reward(env) -> dict[str, float]:
    """Per-step CPU reward terms for RealEarthEnv (all bounded in [-1, 1])."""
    qpos = env.d.qpos
    qvel = env.d.qvel
    home_z = float(env.home_z)

    z = float(qpos[2]) if qpos.shape[0] > 2 else home_z
    qx = float(qpos[4]) if qpos.shape[0] > 6 else 0.0
    qy = float(qpos[5]) if qpos.shape[0] > 6 else 0.0
    up_z = 1.0 - 2.0 * (qx * qx + qy * qy)

    upright = 0.95 * (((up_z + 1.0) * 0.5) ** 2)

    h_scale = max(0.15, 0.35 * home_z)
    h_err = (z - home_z) / h_scale
    h_ramp = float(np.clip(z / max(home_z, 0.15), 0.0, 1.0))
    height = 0.70 * h_ramp + 0.30 * math.exp(-(h_err * h_err))

    vx = float(qvel[0]) if qvel.shape[0] > 5 else 0.0
    vy = float(qvel[1]) if qvel.shape[0] > 5 else 0.0
    vz = float(qvel[2]) if qvel.shape[0] > 5 else 0.0
    wx = float(qvel[3]) if qvel.shape[0] > 5 else 0.0
    wy = float(qvel[4]) if qvel.shape[0] > 5 else 0.0
    wz = float(qvel[5]) if qvel.shape[0] > 5 else 0.0
    lin_sq = vx * vx + vy * vy + vz * vz
    ang_sq = wx * wx + wy * wy + wz * wz
    upright_gate = float(np.clip((up_z - 0.75) / 0.25, 0.0, 1.0))
    height_gate = float(np.clip((z / max(home_z, 0.15) - 0.70) / 0.25, 0.0, 1.0))
    settle = 0.80 * upright_gate * height_gate * math.exp(-ang_sq / 4.0 - lin_sq / 2.0)

    return {
        "getup_upright": float(np.clip(upright, -1.0, 1.0)),
        "getup_height": float(np.clip(height, -1.0, 1.0)),
        "getup_settle": float(np.clip(settle, -1.0, 1.0)),
    }


def reward_torch(state: dict) -> dict:
    """Vectorized GPU reward terms matching ``reward(env)``."""
    t = state["torch"]
    qpos = state["qpos"]
    qvel = state["qvel"]
    home_z = float(state["home_z"])
    dt = qpos.dtype
    dev = qpos.device
    zeros = t.zeros((qpos.shape[0],), dtype=dt, device=dev)

    z = qpos[:, 2] if qpos.shape[1] > 2 else zeros + home_z
    qx = qpos[:, 4] if qpos.shape[1] > 6 else zeros
    qy = qpos[:, 5] if qpos.shape[1] > 6 else zeros
    up_z = 1.0 - 2.0 * (qx * qx + qy * qy)

    upright = 0.95 * (((up_z + 1.0) * 0.5) ** 2)

    h_scale = max(0.15, 0.35 * home_z)
    h_err = (z - home_z) / h_scale
    h_ramp = t.clamp(z / max(home_z, 0.15), 0.0, 1.0)
    height = 0.70 * h_ramp + 0.30 * t.exp(-(h_err * h_err))

    if qvel.shape[1] > 5:
        lin_sq = qvel[:, 0] ** 2 + qvel[:, 1] ** 2 + qvel[:, 2] ** 2
        ang_sq = qvel[:, 3] ** 2 + qvel[:, 4] ** 2 + qvel[:, 5] ** 2
    else:
        lin_sq = zeros
        ang_sq = zeros
    upright_gate = ((up_z - 0.75) / 0.25).clamp(0.0, 1.0)
    height_gate = ((z / max(home_z, 0.15) - 0.70) / 0.25).clamp(0.0, 1.0)
    settle = 0.80 * upright_gate * height_gate * t.exp(-ang_sq / 4.0 - lin_sq / 2.0)

    return {
        "getup_upright": t.clamp(upright, -1.0, 1.0),
        "getup_height": t.clamp(height, -1.0, 1.0),
        "getup_settle": t.clamp(settle, -1.0, 1.0),
    }
