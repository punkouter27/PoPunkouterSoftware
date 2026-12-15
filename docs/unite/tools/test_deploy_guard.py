"""The robot's safety guard inside training and evaluation (unite_deploy_guard.py).

    python docs/unite/tools/test_deploy_guard.py

Needs numpy and the R1 contract; the env check needs mujoco (`uv run --project docs/unite/tools`) and is skipped
without it."""

from __future__ import annotations

import importlib.util
import os
import sys
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import unite_deploy_guard as DG  # noqa: E402

UNITE = Path(__file__).resolve().parent.parent
R1 = "unitree_r1_a5"
HAS_MUJOCO = importlib.util.find_spec("mujoco") is not None


def r1_guard(skill_limits=None):
    import unite_eval as E

    m, c = E._build_eval_model(R1)
    jm = E._joint_maps(m, c)
    ri = sorted(jm["act"])
    return DG.DeployGuard(R1, c, jm, ri, float(c["physics"]["control_dt"]), skill_limits), jm, ri


@unittest.skipUnless(HAS_MUJOCO, "mujoco not installed")
class DeployGuardTest(unittest.TestCase):
    def test_slew_is_10_rad_s_for_legs_and_6_for_arms_and_head(self):
        g, jm, ri = r1_guard()
        names = [jm["jnt"][r] for r in ri]
        step = dict(zip(names, g.max_step, strict=True))
        self.assertAlmostEqual(step["left_knee_joint"], 10.0 * 0.02)
        self.assertAlmostEqual(step["waist_yaw_joint"], 10.0 * 0.02)
        self.assertAlmostEqual(step["head_yaw_joint"], 6.0 * 0.02)
        self.assertAlmostEqual(step["left_elbow_joint"], 6.0 * 0.02)

    def test_a_jump_is_slew_limited_then_torque_clipped(self):
        g, _jm, ri = r1_guard()
        q = np.zeros(len(ri))
        out = g.apply(q + 1.0, q.copy(), q)  # every joint asked to jump 1 rad in one tick
        self.assertTrue(np.all(out <= g.max_step + 1e-12))
        self.assertTrue(np.all(np.abs(out - q) <= g.max_err + 1e-12))  # |kp * err| <= effort
        same = g.apply(q + 1e-4, q.copy(), q)  # a small step passes unchanged
        self.assertTrue(np.allclose(same, q + 1e-4))

    def test_a_posture_skill_only_tightens_the_limits(self):
        loose, _jm, _ri = r1_guard()
        tight, _jm, _ri = r1_guard({"max_joint_speed_rad_s": 3.0, "max_torque_frac": 0.5})
        self.assertTrue(np.all(tight.max_step <= loose.max_step + 1e-12))
        self.assertAlmostEqual(float(tight.max_step.max()), 3.0 * 0.02)
        finite = np.isfinite(loose.max_err)
        self.assertTrue(np.allclose(tight.max_err[finite], 0.5 * loose.max_err[finite]))

    def test_the_r1_trains_with_it_and_the_env_var_turns_it_off(self):
        import unite_train as UT

        env = UT.RealEarthEnv(R1, "stand", seed=0)
        self.assertIsNotNone(env.guard)
        env.reset(0.0)
        np.testing.assert_allclose(env.guard_last, env.d.qpos[env._act_qadr])
        env.step(np.full(len(env.jm["roles"]), 5.0, dtype=np.float32))  # the largest action the contract allows
        moved = np.abs(env.d.ctrl[env._act_ai] - env.d.qpos[env._act_qadr])
        self.assertLessEqual(float(np.max(moved - env.guard.max_err)), 1e-9)
        os.environ["UNITE_DEPLOY_GUARD"] = "0"
        try:
            self.assertIsNone(UT.RealEarthEnv(R1, "stand", seed=0).guard)
        finally:
            del os.environ["UNITE_DEPLOY_GUARD"]


if __name__ == "__main__":
    unittest.main()
