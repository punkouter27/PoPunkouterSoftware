"""The robot's safety guard, applied inside training and evaluation (owner 2026-12-14).

A brain for a physical robot never drives the motors directly: the app's runner passes every joint target through a
safety guard first. For the Unitree R1 that is PoRobotTrain ``RobotControl/execution/safety_guard.py`` (SafetyGuard,
used by ``unite_runner`` in every bring-up stage). Two of its layers change the targets the motors get each tick:

1. slew-rate limit: a target moves at most ``max_slew * dt`` from the previous (guarded) target, per joint;
   6 rad/s for arms and head, 10 rad/s for legs and waist; a posture skill's ``max_joint_speed_rad_s`` only tightens.
2. torque clip: ``|kp * (q* - q)| <= effort * effort_frac`` (q = the measured joint angle), then the soft limits again;
   a posture skill's ``max_torque_frac`` is the ``effort_frac``.

Brains trained without these learned to command target jumps the R1 never executes: on the robot's runner the stand
brain (r1_stand_v5_portable) fell at 2.8 s and the walk brain (r1_walk_v12_portable) at 1.2 s, while the same brains
stood and walked with the guard's speed limit off. With the guard in the loop the brain learns inside the limits the
robot will apply, so the twin and the runner see the same targets.

The guard is on for every creature listed in GUARDS (a creature without a physical app has none). It is plain numpy /
torch maths over arrays in role order, so RealEarthEnv (CPU), WarpEnvPool (GPU) and unite_eval share one definition.
Set UNITE_DEPLOY_GUARD=0 to train without it (ablation only: such a brain is not what the robot runs).
"""

from __future__ import annotations

import os

import numpy as np

# Mirrors PoRobotTrain SafetyConfig defaults (max_slew_arms_head, max_slew_legs_waist, torque_clip, effort_frac).
# Change both together: the robot's guard is the truth, this is its copy for training.
GUARDS = {
    "unitree_r1_a5": {
        "source": "PoRobotTrain RobotControl/execution/safety_guard.py SafetyConfig (2026-12-14)",
        "max_slew_arms_head_rad_s": 6.0,
        "max_slew_legs_waist_rad_s": 10.0,
        "leg_waist_words": ("hip", "knee", "ankle", "waist"),  # the joint map's left_leg/right_leg/waist groups
        "torque_clip": True,
        "effort_frac": 1.0,
    },
}


def enabled() -> bool:
    return os.environ.get("UNITE_DEPLOY_GUARD", "1").strip() not in ("0", "false", "off", "no")


class DeployGuard:
    """Per-role slew and torque limits for the actuated roles ``act_ri`` (role order), numpy or torch."""

    def __init__(
        self, creature: str, contract: dict, jm: dict, act_ri, control_dt: float, skill_limits: dict | None = None
    ):
        g = GUARDS[creature]
        joints = {j["name"]: j for j in contract["morphology"]["joints"]}
        act_ri = [int(r) for r in act_ri]
        slew, kp, effort = [], [], []
        for ri in act_ri:
            jn = jm["jnt"][ri]
            j = joints[jn]
            leg = any(w in jn for w in g["leg_waist_words"])
            slew.append(g["max_slew_legs_waist_rad_s"] if leg else g["max_slew_arms_head_rad_s"])
            kp.append(float(j["kp"]))
            effort.append(float(j["effort"]))
        slew = np.asarray(slew, dtype=np.float64)
        effort_frac = float(g["effort_frac"])
        if skill_limits:  # a posture skill's own caps (unite_runner.safety_config): they only tighten
            speed = float(skill_limits.get("max_joint_speed_rad_s", 0.0) or 0.0)
            if speed > 0.0:
                slew = np.minimum(slew, speed)
            frac = float(skill_limits.get("max_torque_frac", 1.0) or 1.0)
            if 0.0 < frac <= 1.0:
                effort_frac = min(effort_frac, frac)
        self.creature = creature
        self.max_step = slew * float(control_dt)
        self.torque_clip = bool(g["torque_clip"])
        kp_a = np.asarray(kp, dtype=np.float64)
        self.max_err = np.where(kp_a > 0, np.asarray(effort) * effort_frac / np.where(kp_a > 0, kp_a, 1.0), np.inf)
        self.soft_lo = np.asarray(jm["soft_lo"], dtype=np.float64)[act_ri]
        self.soft_hi = np.asarray(jm["soft_hi"], dtype=np.float64)[act_ri]
        self.card = {
            "source": g["source"],
            "max_slew_rad_s": {
                "arms_head": float(g["max_slew_arms_head_rad_s"]),
                "legs_waist": float(g["max_slew_legs_waist_rad_s"]),
            },
            "skill_max_joint_speed_rad_s": (skill_limits or {}).get("max_joint_speed_rad_s"),
            "torque_clip": self.torque_clip,
            "effort_frac": effort_frac,
        }

    @staticmethod
    def describe(creature: str, skill: str, posture_module) -> dict | None:
        """The card's record of the guard a run trained under (None: no guard), without building an env."""
        if creature not in GUARDS or not enabled():
            return None
        g = GUARDS[creature]
        sd = posture_module.skill_def(skill) if posture_module.posture_of(skill) != "standing" else None
        lim = (sd or {}).get("limits") or {}
        frac = float(lim.get("max_torque_frac", 1.0) or 1.0)
        return {
            "source": g["source"],
            "max_slew_rad_s": {
                "arms_head": float(g["max_slew_arms_head_rad_s"]),
                "legs_waist": float(g["max_slew_legs_waist_rad_s"]),
            },
            "skill_max_joint_speed_rad_s": lim.get("max_joint_speed_rad_s"),
            "torque_clip": bool(g["torque_clip"]),
            "effort_frac": min(float(g["effort_frac"]), frac) if 0.0 < frac <= 1.0 else float(g["effort_frac"]),
        }

    @classmethod
    def for_creature(cls, creature, contract, jm, act_ri, control_dt, skill_limits=None) -> DeployGuard | None:
        if creature not in GUARDS or not enabled():
            return None
        return cls(creature, contract, jm, act_ri, control_dt, skill_limits)

    def apply(self, q_star, last, q):
        """Guarded targets for one tick. ``q_star`` (already soft-clipped), ``last`` (the previous guarded target) and
        ``q`` (measured angles) are (n_act,) numpy or (N, n_act) torch arrays; returns the same type. The caller keeps
        the result as the next ``last``."""
        if isinstance(q_star, np.ndarray):
            t = last + np.clip(q_star - last, -self.max_step, self.max_step)
            if self.torque_clip:
                t = np.clip(q + np.clip(t - q, -self.max_err, self.max_err), self.soft_lo, self.soft_hi)
            return t
        import torch  # the Warp pool's tensors

        if not hasattr(self, "_t"):
            f = lambda x: torch.as_tensor(x, dtype=q_star.dtype, device=q_star.device)  # noqa: E731
            self._t = (
                f(self.max_step),
                f(np.where(np.isfinite(self.max_err), self.max_err, 1e9)),
                f(self.soft_lo),
                f(self.soft_hi),
            )
        step, err, lo, hi = self._t
        t = last + torch.maximum(torch.minimum(q_star - last, step), -step)
        if self.torque_clip:
            t = q + torch.maximum(torch.minimum(t - q, err), -err)
            t = torch.maximum(torch.minimum(t, hi), lo)
        return t
