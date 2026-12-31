# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.2.0",
#   "numpy==2.5.5",
# ]
# ///
"""Generate a smooth, contract-exact cyclic bipedal walking AMP reference clip (.npz).

Uses the creature's actual MuJoCo model and `RealEarthEnv._obs()` so every observation
channel (`joint_pos_rel`, `joint_vel`, `prev_action`, `projected_gravity`, `velocity_commands`,
`gait_phase`, `role_mask`, `morphology_desc`) matches `unite_train.py` 1:1.

    python unite/tools/gen_walk_motion.py --creature unitree_r1_a5 --skill walk
    python unite/tools/gen_walk_motion.py --selftest
"""

from __future__ import annotations

import argparse
import math
import sys
from pathlib import Path

import mujoco
import numpy as np

TOOLS_DIR = Path(__file__).resolve().parent
UNITE_DIR = TOOLS_DIR.parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import unite_train as T  # noqa: E402


def generate_bipedal_walk_transitions(
    creature_dir: Path,
    *,
    skill: str = "walk",
    speeds: tuple[float, ...] = (0.45, 0.70, 0.95),
    frames_per_speed: int = 200,
) -> dict[str, np.ndarray]:
    """Synthesize cyclic alternating-leg bipedal stride transitions in the exact obs space."""
    env = T.RealEarthEnv(str(creature_dir), skill=skill)
    env.reset(0.0)
    dt = float(env.control_dt)
    joints = env.c["morphology"]["joints"]
    role_of_joint = {j["name"]: j.get("role", "") for j in joints}
    default_of_joint = {j["name"]: float(j.get("default", 0.0)) for j in joints}
    range_of_joint = {j["name"]: tuple(j.get("range", (-1.5, 1.5))) for j in joints}
    scale_of_joint = {j["name"]: max(1e-3, float(j.get("action_scale", 0.25))) for j in joints}

    j_indices: list[tuple[str, str, int, int, float, tuple[float, float], float]] = []
    for j in joints:
        name = j["name"]
        jid = mujoco.mj_name2id(env.m, mujoco.mjtObj.mjOBJ_JOINT, name)
        if jid < 0:
            continue
        qadr = int(env.m.jnt_qposadr[jid])
        vadr = int(env.m.jnt_dofadr[jid])
        j_indices.append(
            (name, role_of_joint[name], qadr, vadr, default_of_joint[name], range_of_joint[name], scale_of_joint[name])
        )

    def _target_delta(role: str, phase: float, amp_scale: float) -> float:
        s = math.sin(2.0 * math.pi * phase)
        c = math.cos(2.0 * math.pi * phase)
        swing_l = max(0.0, s)
        swing_r = max(0.0, -s)
        # Biomechanical bipedal stride: anti-phase hip pitch, swing knee lift, ankle clearance, arm counter-swing.
        if role == "hip_pitch_l":
            return -0.30 * amp_scale * s
        if role == "hip_pitch_r":
            return +0.30 * amp_scale * s
        if role == "knee_l":
            return +0.44 * amp_scale * swing_l + 0.05 * amp_scale
        if role == "knee_r":
            return +0.44 * amp_scale * swing_r + 0.05 * amp_scale
        if role == "ankle_pitch_l":
            return -0.18 * amp_scale * swing_l + 0.08 * amp_scale * swing_r
        if role == "ankle_pitch_r":
            return -0.18 * amp_scale * swing_r + 0.08 * amp_scale * swing_l
        if role == "hip_roll_l":
            return +0.04 * amp_scale * c
        if role == "hip_roll_r":
            return +0.04 * amp_scale * c
        if role == "ankle_roll_l":
            return -0.04 * amp_scale * c
        if role == "ankle_roll_r":
            return -0.04 * amp_scale * c
        if role == "waist_yaw":
            return +0.08 * amp_scale * s
        if role == "waist_roll":
            return -0.03 * amp_scale * c
        if role == "shoulder_pitch_l":
            return +0.24 * amp_scale * s
        if role == "shoulder_pitch_r":
            return -0.24 * amp_scale * s
        if role == "elbow_l":
            return +0.10 * amp_scale * max(0.0, -s)
        if role == "elbow_r":
            return +0.10 * amp_scale * max(0.0, s)
        return 0.0

    all_obs: list[np.ndarray] = []
    all_pairs: list[np.ndarray] = []
    base_qpos = env.d.qpos.copy()

    for vx in speeds:
        freq_hz = 0.72 + 0.25 * vx  # realistic cadence ~0.83–0.96 Hz
        amp_scale = float(np.clip(vx / 0.70, 0.65, 1.25))
        seq: list[np.ndarray] = []
        prev_q: dict[int, float] = {}

        for f in range(frames_per_speed):
            phase = (f * dt * freq_hz) % 1.0
            env.d.qpos[:] = base_qpos
            env.d.qvel[:] = 0.0
            # Subtle upright pelvis pitch lean forward + lateral weight shift & vertical bob.
            env.d.qpos[0] = f * dt * vx
            env.d.qpos[2] = base_qpos[2] + 0.012 * math.cos(4.0 * math.pi * phase)
            pitch = 0.035 * amp_scale
            roll = 0.02 * amp_scale * math.cos(2.0 * math.pi * phase)
            cp, sp = math.cos(pitch * 0.5), math.sin(pitch * 0.5)
            cr, sr = math.cos(roll * 0.5), math.sin(roll * 0.5)
            env.d.qpos[3] = cr * cp
            env.d.qpos[4] = sr * cp
            env.d.qpos[5] = cr * sp
            env.d.qpos[6] = -sr * sp
            env.d.qvel[0] = vx
            env.d.qvel[3] = -0.02 * amp_scale * (2.0 * math.pi * freq_hz) * math.sin(2.0 * math.pi * phase)

            act_vec = np.zeros_like(env.prev_act)
            for _name, role, qadr, vadr, qdef, (lo, hi), ascale in j_indices:
                margin = 0.08 * (hi - lo)
                q_target = float(np.clip(qdef + _target_delta(role, phase, amp_scale), lo + margin, hi - margin))
                env.d.qpos[qadr] = q_target
                q_prev = prev_q.get(qadr, q_target)
                env.d.qvel[vadr] = (q_target - q_prev) / dt
                prev_q[qadr] = q_target

            mujoco.mj_forward(env.m, env.d)
            env.cmd = np.array([vx, 0.0, 0.0], dtype=np.float32)
            env.gait_phase = float(phase)
            # Match prev_act in role order from joint_pos_rel / action_scale.
            for idx_a, (ai_ri, qadr) in enumerate(zip(env._act_ri, env._act_qadr)):
                if idx_a < len(joints):
                    qdef = default_of_joint.get(joints[idx_a]["name"], 0.0)
                    ascale = scale_of_joint.get(joints[idx_a]["name"], 0.25)
                    act_vec[ai_ri] = float(np.clip((env.d.qpos[qadr] - qdef) / ascale, -2.5, 2.5))
            env.prev_act = act_vec

            obs_f = np.asarray(env._obs(), dtype=np.float32)
            if f > 0:  # skip frame 0 whose finite-difference velocity was 0
                seq.append(obs_f)

        arr = np.stack(seq, axis=0)
        all_obs.append(arr)
        all_pairs.append(np.concatenate([arr[:-1], arr[1:]], axis=-1))

    obs_all = np.concatenate(all_obs, axis=0).astype(np.float32)
    transitions = np.concatenate(all_pairs, axis=0).astype(np.float32)
    assert np.isfinite(obs_all).all() and np.isfinite(transitions).all()
    return {
        "obs": obs_all,
        "transitions": transitions,
        "dt": np.array([dt], dtype=np.float32),
        "speeds": np.array(speeds, dtype=np.float32),
    }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--creature", default="unitree_r1_a5")
    ap.add_argument("--skill", default="walk")
    ap.add_argument("--out", default="")
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args(argv)

    creature_dir = UNITE_DIR / "creatures" / a.creature
    data = generate_bipedal_walk_transitions(creature_dir, skill=a.skill)
    if a.selftest:
        assert data["transitions"].shape[0] >= 500
        assert data["obs"].shape[1] == data["transitions"].shape[1] // 2
        # Verify real joint motion (not static pose!)
        std = float(np.std(data["obs"][:, :12]))
        assert std > 0.05, f"expected cyclic leg motion, got std={std}"
        print(
            f"GEN WALK MOTION SELFTEST OK (frames={data['obs'].shape[0]}, "
            f"transitions={data['transitions'].shape}, leg_std={std:.3f})"
        )
        return 0

    out_path = Path(a.out) if a.out else (UNITE_DIR / "motions" / f"{a.creature}_{a.skill}.npz")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    np.savez_compressed(out_path, **data)
    print(
        f"Wrote {out_path} ({out_path.stat().st_size:,} bytes, "
        f"transitions={data['transitions'].shape}, obs={data['obs'].shape})"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
