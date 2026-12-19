"""The robot's safety guard inside training and evaluation (unite_deploy_guard.py).

    python unite/tools/test_deploy_guard.py

Needs numpy and the R1 contract; the env check needs mujoco (`uv run --project unite/tools`) and is skipped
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


class BrainsDeployExcludeTest(unittest.TestCase):
    def test_model_and_brain_deploy_excludes_are_respected_and_optional(self):
        import argparse
        import json
        import shutil
        import tempfile

        import brains as B

        tmp = Path(tempfile.mkdtemp(prefix="po-brains-excl-"))
        old_index, old_cache = B.INDEX, B.LOCAL_CACHE
        try:
            # 1. model_manifest default vs exclude
            src = tmp / "src_creature"
            (src / "meshes").mkdir(parents=True)
            (src / "contract.json").write_text(
                json.dumps(
                    {
                        "hashes": {
                            "interface_sha256": "a" * 64,
                            "morphology_sha256": "b" * 64,
                            "physics_sha256": "c" * 64,
                        }
                    }
                ),
                encoding="utf-8",
            )
            (src / "creature.xml").write_text("<mujoco/>", encoding="utf-8")
            (src / "skin.glb").write_bytes(b"glb")
            (src / "meshes" / "pelvis.STL").write_bytes(b"stl")

            full = B.model_manifest(src, "demo")
            self.assertEqual(
                {f["path"] for f in full["files"]},
                {"contract.json", "creature.xml", "skin.glb", "meshes/pelvis.STL"},
            )
            slim = B.model_manifest(src, "demo", exclude=["skin.glb", "meshes/*.STL"])
            self.assertEqual({f["path"] for f in slim["files"]}, {"contract.json", "creature.xml"})

            # 2. cmd_fetch respects brain_deploy_exclude in target repo's unite.app.json (and keeps onnx + sidecar)
            repo = tmp / "AppRepo"
            brains_out = repo / "unite" / "brains"
            brains_out.mkdir(parents=True)
            (repo / "unite.app.json").write_text(
                json.dumps({"brain_deploy_exclude": ["train_log.csv", "policy.onnx"]}), encoding="utf-8"
            )
            onnx_bytes = b"fake-onnx"
            onnx_sha = B.hashlib.sha256(onnx_bytes).hexdigest()
            cache = tmp / "cache"
            prefix_dir = cache / "demo" / onnx_sha
            prefix_dir.mkdir(parents=True)
            (prefix_dir / "policy.onnx").write_bytes(onnx_bytes)
            (prefix_dir / "policy.json").write_text("{}", encoding="utf-8")
            (prefix_dir / "policy.training.json").write_text("{}", encoding="utf-8")
            (prefix_dir / "train_log.csv").write_text("iter,loss\n", encoding="utf-8")

            B.INDEX = tmp / "brains.json"
            B.LOCAL_CACHE = cache
            B.INDEX.write_text(
                json.dumps(
                    {
                        "brains": [
                            {
                                "name": "demo_stand",
                                "creature": "demo",
                                "status": "release",
                                "policy_sha256": onnx_sha,
                                "blob": f"{B.ACCOUNT}/{B.CONTAINER}/demo/{onnx_sha}/",
                                "files": ["policy.onnx", "policy.json", "policy.training.json", "train_log.csv"],
                            }
                        ]
                    }
                ),
                encoding="utf-8",
            )
            rc = B.cmd_fetch(
                argparse.Namespace(
                    key="demo_stand",
                    out=str(brains_out),
                    with_checkpoint=False,
                    with_model=False,
                    no_verify=True,
                )
            )
            self.assertEqual(rc, 0)
            fetched = {p.name for p in (brains_out / "demo_stand").iterdir()}
            self.assertEqual(fetched, {"policy.onnx", "policy.json", "policy.training.json"})
        finally:
            B.INDEX, B.LOCAL_CACHE = old_index, old_cache
            shutil.rmtree(tmp, ignore_errors=True)

    def test_check_card_file_respects_brain_deploy_exclude_for_train_log(self):
        import json
        import shutil
        import tempfile

        import check_training as T
        import verify_policy as VP

        tmp = Path(tempfile.mkdtemp(prefix="po-card-excl-"))
        try:
            env = T.load_envelope()
            contract = VP.load_contract("unitree_r1_a5")
            card = T.example_card(env, contract)

            # 1. Without unite.app.json excluding train_log.csv, missing log is an error
            plain_dir = tmp / "plain" / "unite" / "brains" / "demo"
            plain_dir.mkdir(parents=True)
            card_plain = plain_dir / "policy.training.json"
            card_plain.write_text(json.dumps(card, indent=2) + "\n", encoding="utf-8")
            _, errs, _, _ = T.check_card_file(card_plain, env=env, contract=contract)
            self.assertIn("training log train_log.csv not found beside the card", errs)

            # 2. With ancestor unite.app.json excluding train_log.csv, missing log is allowed
            app_root = tmp / "app"
            app_brain = app_root / "unite" / "brains" / "demo"
            app_brain.mkdir(parents=True)
            (app_root / "unite.app.json").write_text(
                json.dumps({"brain_deploy_exclude": ["train_log.csv"]}), encoding="utf-8"
            )
            card_app = app_brain / "policy.training.json"
            card_app.write_text(json.dumps(card, indent=2) + "\n", encoding="utf-8")
            _, errs2, notp2, _ = T.check_card_file(card_app, env=env, contract=contract)
            self.assertEqual(errs2, [])
            self.assertEqual(notp2, [])

            # 3. If train_log.csv IS present alongside the card, columns are still validated
            (app_brain / "train_log.csv").write_text("bad_col\n", encoding="utf-8")
            _, errs3, _, _ = T.check_card_file(card_app, env=env, contract=contract)
            self.assertTrue(any("is missing columns" in e for e in errs3), errs3)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    unittest.main()
