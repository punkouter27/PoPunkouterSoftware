"""UNITE reward plug-in for PoSlapUnreal standing slap / brace skill (CPU + GPU).

Extends the built-in ``stand`` task using the standard 131/28 interface so the
exported brain stays portable across all 10 certified real-Earth corners:
  - ``vx = 0, vy = 0`` (keeps linear velocity tracking error near 0)
  - ``wz > 0.08``: strike mode (right-arm raised slap sweep + waist twist)
  - ``wz < -0.08``: brace/defender mode (compact crouch + head guard + low speed)
  - ``|wz| <= 0.08``: neutral upright guard stance
"""

from __future__ import annotations

import math

import numpy as np

STRIKE_CMD = 0.08
TWO_PI = 2.0 * math.pi


def _role_addrs(jm: dict, role: str) -> tuple[int | None, int | None]:
    roles = jm["roles"]
    if role not in roles:
        return None, None
    ri = roles.index(role)
    qa = jm["qpos"].get(ri)
    va = jm["qvel"].get(ri)
    return (int(qa) if qa is not None else None), (int(va) if va is not None else None)


def reward(env) -> dict[str, float]:
    """Per-step CPU reward terms for RealEarthEnv (all bounded in [-1, 1])."""
    qpos = env.d.qpos
    qvel = env.d.qvel
    jm = env.jm
    wz = float(env.cmd[2])
    phase = float(env.gait_phase)
    home_z = float(env.home_z)

    def q_of(role: str, fallback: float = 0.0) -> float:
        qa, _ = _role_addrs(jm, role)
        return float(qpos[qa]) if qa is not None else fallback

    def dq_of(role: str) -> float:
        _, va = _role_addrs(jm, role)
        return float(qvel[va]) if va is not None else 0.0

    pelvis_z = float(qpos[2]) if qpos.shape[0] > 2 else home_z
    z_err = pelvis_z - home_z
    height_term = 0.25 * math.exp(-z_err * z_err / 0.04)

    waist = q_of("waist_yaw")
    dwaist = dq_of("waist_yaw")
    sp_r = q_of("shoulder_pitch_r", 0.35)
    sr_r = q_of("shoulder_roll_r", -0.18)
    el_r = q_of("elbow_r", 0.87)
    del_r = dq_of("elbow_r")
    sp_l = q_of("shoulder_pitch_l", 0.35)
    el_l = q_of("elbow_l", 0.87)
    kn_l = q_of("knee_l", 0.30)
    kn_r = q_of("knee_r", 0.30)
    hp_l = q_of("hip_pitch_l", -0.10)
    hp_r = q_of("hip_pitch_r", -0.10)

    if wz > STRIKE_CMD:
        waist_tgt = 0.35 * math.sin(TWO_PI * phase)
        arm_err = (sp_r - (-0.85)) ** 2 + (sr_r - (-0.55)) ** 2 + (el_r - 0.45) ** 2
        waist_err = (waist - waist_tgt) ** 2
        strike_pose = 0.45 * math.exp(-arm_err / 0.6) + 0.25 * math.exp(-waist_err / 0.25)
        strike_whip = 0.15 * (0.5 + 0.5 * math.tanh(0.4 * (dwaist + 0.5 * del_r)))
        brace_term = 0.0
        guard_term = 0.0
    elif wz < -STRIKE_CMD:
        guard_err = (
            (sp_r - (-0.45)) ** 2 + (sp_l - (-0.45)) ** 2 + (el_r - 0.25) ** 2 + (el_l - 0.25) ** 2 + waist * waist
        )
        crouch_err = (kn_l - 0.50) ** 2 + (kn_r - 0.50) ** 2 + (hp_l - (-0.28)) ** 2 + (hp_r - (-0.28)) ** 2
        speed_sq = dwaist * dwaist + del_r * del_r + dq_of("elbow_l") ** 2
        strike_pose = 0.0
        strike_whip = 0.0
        brace_term = (
            0.40 * math.exp(-guard_err / 0.8) + 0.25 * math.exp(-crouch_err / 0.35) + 0.15 * math.exp(-speed_sq / 1.5)
        )
        guard_term = 0.0
    else:
        ready_err = (sp_r - 0.15) ** 2 + (sp_l - 0.15) ** 2 + (el_r - 0.60) ** 2 + (el_l - 0.60) ** 2 + waist * waist
        speed_sq = dwaist * dwaist + del_r * del_r + dq_of("elbow_l") ** 2
        strike_pose = 0.0
        strike_whip = 0.0
        brace_term = 0.0
        guard_term = 0.35 * math.exp(-ready_err / 0.8) + 0.15 * math.exp(-speed_sq / 2.0)

    return {
        "slap_strike_pose": float(np.clip(strike_pose, -1.0, 1.0)),
        "slap_strike_whip": float(np.clip(strike_whip, -1.0, 1.0)),
        "slap_brace": float(np.clip(brace_term, -1.0, 1.0)),
        "slap_guard": float(np.clip(guard_term, -1.0, 1.0)),
        "slap_height": float(np.clip(height_term, -1.0, 1.0)),
    }


def reward_torch(state: dict) -> dict:
    """Vectorized GPU reward terms matching ``reward(env)`` (uses only core state keys)."""
    t = state["torch"]
    qpos = state["qpos"]
    qvel = state["qvel"]
    cmd = state["cmd"]
    phase = state["gait_phase"]
    home_z = float(state["home_z"])
    jm = state["jm"]
    dt = qpos.dtype
    dev = qpos.device
    zeros = t.zeros((qpos.shape[0],), dtype=dt, device=dev)

    def q_of(role: str, fallback: float = 0.0):
        qa, _ = _role_addrs(jm, role)
        return qpos[:, qa] if qa is not None else zeros + fallback

    def dq_of(role: str):
        _, va = _role_addrs(jm, role)
        return qvel[:, va] if va is not None else zeros

    wz = cmd[:, 2]
    pelvis_z = qpos[:, 2] if qpos.shape[1] > 2 else zeros + home_z
    z_err = pelvis_z - home_z
    height_term = 0.25 * t.exp(-(z_err * z_err) / 0.04)

    waist = q_of("waist_yaw")
    dwaist = dq_of("waist_yaw")
    sp_r = q_of("shoulder_pitch_r", 0.35)
    sr_r = q_of("shoulder_roll_r", -0.18)
    el_r = q_of("elbow_r", 0.87)
    del_r = dq_of("elbow_r")
    sp_l = q_of("shoulder_pitch_l", 0.35)
    el_l = q_of("elbow_l", 0.87)
    del_l = dq_of("elbow_l")
    kn_l = q_of("knee_l", 0.30)
    kn_r = q_of("knee_r", 0.30)
    hp_l = q_of("hip_pitch_l", -0.10)
    hp_r = q_of("hip_pitch_r", -0.10)

    is_strike = (wz > STRIKE_CMD).to(dt)
    is_brace = (wz < -STRIKE_CMD).to(dt)
    is_guard = (1.0 - is_strike - is_brace).clamp(0.0, 1.0)

    waist_tgt = 0.35 * t.sin(TWO_PI * phase)
    arm_err = (sp_r + 0.85) ** 2 + (sr_r + 0.55) ** 2 + (el_r - 0.45) ** 2
    waist_err = (waist - waist_tgt) ** 2
    strike_pose = is_strike * (0.45 * t.exp(-arm_err / 0.6) + 0.25 * t.exp(-waist_err / 0.25))
    strike_whip = is_strike * (0.15 * (0.5 + 0.5 * t.tanh(0.4 * (dwaist + 0.5 * del_r))))

    guard_err = (sp_r + 0.45) ** 2 + (sp_l + 0.45) ** 2 + (el_r - 0.25) ** 2 + (el_l - 0.25) ** 2 + waist * waist
    crouch_err = (kn_l - 0.50) ** 2 + (kn_r - 0.50) ** 2 + (hp_l + 0.28) ** 2 + (hp_r + 0.28) ** 2
    speed_sq = dwaist * dwaist + del_r * del_r + del_l * del_l
    brace_term = is_brace * (
        0.40 * t.exp(-guard_err / 0.8) + 0.25 * t.exp(-crouch_err / 0.35) + 0.15 * t.exp(-speed_sq / 1.5)
    )

    ready_err = (sp_r - 0.15) ** 2 + (sp_l - 0.15) ** 2 + (el_r - 0.60) ** 2 + (el_l - 0.60) ** 2 + waist * waist
    guard_term = is_guard * (0.35 * t.exp(-ready_err / 0.8) + 0.15 * t.exp(-speed_sq / 2.0))

    return {
        "slap_strike_pose": t.clamp(strike_pose, -1.0, 1.0),
        "slap_strike_whip": t.clamp(strike_whip, -1.0, 1.0),
        "slap_brace": t.clamp(brace_term, -1.0, 1.0),
        "slap_guard": t.clamp(guard_term, -1.0, 1.0),
        "slap_height": t.clamp(height_term, -1.0, 1.0),
    }
