"""The skill catalog (skills/catalog.json) and every reward plug-in it names (skills/README.md).

    python unite/tools/test_task_plugins.py

The catalog checks need only the standard library and numpy; the plug-in run checks need mujoco
(the robottrain env, or `uv run --project unite/tools`) and are skipped without it.
"""

from __future__ import annotations

import importlib.util
import json
import math
import re
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import unite_eval as E  # noqa: E402

# Body types a skill may name: the creature kinds the contract schema allows.
_SCHEMA = json.loads((E.L.UNITE / "pocontract.schema.json").read_text(encoding="utf-8"))
KINDS = set(_SCHEMA["properties"]["kind"]["enum"])
ID = re.compile(r"^[a-z][a-z0-9_-]{0,63}$")
HAS_MUJOCO = importlib.util.find_spec("mujoco") is not None


def creatures_of(kind: str) -> list[str]:
    out = []
    for p in sorted((E.L.UNITE / "creatures").glob("*/contract.json")):
        if json.loads(p.read_text(encoding="utf-8")).get("kind") == kind:
            out.append(p.parent.name)
    return out


class CatalogTests(unittest.TestCase):
    def test_entries_are_well_formed(self):
        skills = E.skill_catalog()
        self.assertTrue(skills)
        ids = [s["id"] for s in skills]
        self.assertEqual(len(ids), len(set(ids)), "duplicate skill ids")
        for s in skills:
            self.assertRegex(s["id"], ID)
            self.assertTrue(s.get("label"), s["id"])
            self.assertTrue(s.get("body_types"), s["id"])
            self.assertLessEqual(set(s["body_types"]), KINDS, s["id"])
            self.assertTrue(s.get("words"), s["id"])

    def test_every_skill_is_one_the_trainer_runs(self):
        for s in E.skill_catalog():
            self.assertIn(s["id"], E.SKILL_TASKS, f"{s['id']}: in the catalog but not a trainer skill")

    def test_every_plugin_file_exists(self):
        for s in E.skill_catalog():
            if s.get("reward"):
                spec = E.plugin_reward_spec(s["id"])
                self.assertTrue(Path(spec.rsplit(":", 1)[0]).is_file(), spec)
        self.assertIsNone(E.plugin_reward_spec("stand"))


class PluginLoadTests(unittest.TestCase):
    def test_file_spec_loads_a_function(self):
        import unite_train as UT

        with tempfile.TemporaryDirectory() as tmp:
            f = Path(tmp) / "demo_task.py"
            f.write_text("def reward(env):\n    return {'demo': 1.0}\n", encoding="utf-8")
            fn = UT._load_task_reward(f"{f.as_posix()}:reward")
            self.assertEqual(fn(None), {"demo": 1.0})

    def test_validator_rejects_unsafe_code_and_accepts_safe_code(self):
        import unite_train as UT
        import validate_skill_plugin as VSP

        good = "import math\nimport numpy as np\n\ndef reward(env):\n    return {'up': math.exp(-0.1)}\n"
        self.assertEqual(VSP.validate_source(good), [])

        for bad in (
            "import os\ndef reward(env):\n    return {'x': 1.0}\n",
            "def reward(env):\n    return {'x': eval('1')}\n",
            "def reward(env):\n    return {'x': env.__class__}\n",
            "def other(env):\n    return {'x': 1.0}\n",
        ):
            self.assertTrue(VSP.validate_source(bad), f"expected validation error for: {bad!r}")

        with tempfile.TemporaryDirectory() as tmp:
            bad_file = Path(tmp) / "bad_task.py"
            bad_file.write_text("import os\ndef reward(env):\n    return {'x': 1.0}\n", encoding="utf-8")
            with self.assertRaises(SystemExit):
                UT._load_task_reward(f"{bad_file.as_posix()}:reward")

    def test_register_skill_spec_registers_task_and_reward(self):
        with tempfile.TemporaryDirectory() as tmp:
            py = Path(tmp) / "dyn_hop.py"
            py.write_text("def reward(env):\n    return {'hop': 0.5}\n", encoding="utf-8")
            spec = Path(tmp) / "dyn_hop.json"
            spec.write_text(
                json.dumps(
                    {
                        "id": "dyn_hop_test",
                        "label": "hop on the spot",
                        "base": "stand",
                        "command": {"vx": [0.0, 0.2], "still_prob": 0.5},
                        "reward": "dyn_hop.py:reward",
                    }
                ),
                encoding="utf-8",
            )
            try:
                task = E.register_skill_spec(spec)
                self.assertEqual(task["base"], "stand")
                self.assertEqual(task["vx"], [0.0, 0.2])
                self.assertEqual(E.plugin_reward_spec("dyn_hop_test"), f"{py.resolve().as_posix()}:reward")
            finally:
                E.SKILL_TASKS.pop("dyn_hop_test", None)
                E._DYNAMIC_SPECS.pop("dyn_hop_test", None)


@unittest.skipUnless(HAS_MUJOCO, "mujoco not installed (use the robottrain env or uv run --project unite/tools)")
class PluginRunTests(unittest.TestCase):
    def test_each_plugin_returns_finite_terms_on_its_models(self):
        import numpy as np
        import unite_train as UT

        for s in E.skill_catalog():
            if not s.get("reward"):
                continue
            fn = UT._load_task_reward(E.plugin_reward_spec(s["id"]))
            for kind in s["body_types"]:
                for creature in creatures_of(kind)[:1]:
                    with self.subTest(skill=s["id"], creature=creature):
                        env = UT.RealEarthEnv(creature, s["id"], seed=0, task_reward_fn=fn)
                        env.reset()
                        for _ in range(20):
                            _, r, term, trunc, info = env.step(np.zeros(env.prev_act.shape[0], dtype=np.float32))
                            self.assertTrue(math.isfinite(r))
                            extra = {k: v for k, v in info["terms"].items() if k.startswith("task_")}
                            self.assertTrue(all(math.isfinite(v) for v in extra.values()))
                            if term or trunc:
                                env.reset()

        # Verify GPU reward_torch smoke validation catches Python-float home_z passed to torch.clamp.
        if importlib.util.find_spec("torch") is not None:
            import validate_skill_plugin as VSP

            creature = creatures_of("humanoid")[0]
            with tempfile.TemporaryDirectory() as tmp:
                bad_py = Path(tmp) / "bad_gpu_skill.py"
                bad_py.write_text(
                    "def reward(env):\n"
                    "    return {'h': max(float(env.home_z), 0.5) * 0.0 + 0.5}\n"
                    "def reward_torch(state):\n"
                    "    t = state['torch']\n"
                    "    z = t.clamp(state['home_z'], min=0.5)\n"
                    "    return {'h': state['qpos'][:, 0] * 0.0 + z}\n",
                    encoding="utf-8",
                )
                bad_spec = Path(tmp) / "bad_gpu_skill.json"
                bad_spec.write_text(
                    json.dumps(
                        {
                            "id": "bad_gpu_skill_test",
                            "label": "bad gpu skill",
                            "base": "stand",
                            "body_types": ["humanoid"],
                            "words": ["bad"],
                            "reward": "bad_gpu_skill.py:reward",
                        }
                    ),
                    encoding="utf-8",
                )
                try:
                    bad_res = VSP.smoke_test(creature, "bad_gpu_skill_test", bad_spec, steps=2)
                    self.assertFalse(bad_res["ok"])
                    self.assertIn("reward_torch", bad_res["error"])
                finally:
                    E.SKILL_TASKS.pop("bad_gpu_skill_test", None)
                    E._DYNAMIC_SPECS.pop("bad_gpu_skill_test", None)

                good_py = Path(tmp) / "good_gpu_skill.py"
                good_py.write_text(
                    "def reward(env):\n"
                    "    return {'h': max(float(env.home_z), 0.5) * 0.0 + 0.5}\n"
                    "def reward_torch(state):\n"
                    "    z = max(float(state['home_z']), 0.5)\n"
                    "    return {'h': state['qpos'][:, 0] * 0.0 + z}\n",
                    encoding="utf-8",
                )
                good_spec = Path(tmp) / "good_gpu_skill.json"
                good_spec.write_text(
                    json.dumps(
                        {
                            "id": "good_gpu_skill_test",
                            "label": "good gpu skill",
                            "base": "stand",
                            "body_types": ["humanoid"],
                            "words": ["good"],
                            "reward": "good_gpu_skill.py:reward",
                        }
                    ),
                    encoding="utf-8",
                )
                try:
                    good_res = VSP.smoke_test(creature, "good_gpu_skill_test", good_spec, steps=2)
                    self.assertTrue(good_res["ok"], good_res.get("error"))
                finally:
                    E.SKILL_TASKS.pop("good_gpu_skill_test", None)
                    E._DYNAMIC_SPECS.pop("good_gpu_skill_test", None)

        # Verify locomotion validation catches world-frame velocity bugs and static-pose crouch hacks on go2.
        import validate_skill_plugin as VSP

        def _smoke_loco(code: str, skill_id: str, vx: list[float]) -> dict:
            with tempfile.TemporaryDirectory() as tmp:
                py = Path(tmp) / f"{skill_id}.py"
                py.write_text(code, encoding="utf-8")
                spec = Path(tmp) / f"{skill_id}.json"
                spec.write_text(
                    json.dumps(
                        {
                            "id": skill_id,
                            "label": "test trot",
                            "base": "walk",
                            "body_types": ["quadruped"],
                            "words": ["trot"],
                            "reward": f"{skill_id}.py:reward",
                            "command": {"vx": vx, "vy": [0, 0], "wz": [0, 0], "still_prob": 0},
                        }
                    ),
                    encoding="utf-8",
                )
                try:
                    return VSP.smoke_test("go2", skill_id, spec, steps=4)
                finally:
                    E.SKILL_TASKS.pop(skill_id, None)
                    E._DYNAMIC_SPECS.pop(skill_id, None)

        with self.subTest(check="reject_world_frame_velocity_bug"):
            res = _smoke_loco(
                "import math\n"
                "def reward(env):\n"
                "    vx = float(env.d.qvel[0])\n"
                "    cmd_vx = float(env.cmd[0])\n"
                "    return {'spd': math.exp(-((vx - cmd_vx) ** 2) / 0.25)}\n",
                "test_world_frame_bug",
                [0.5, 1.4],
            )
            self.assertFalse(res["ok"])
            self.assertIn("yaw-invariant", res["error"])

        with self.subTest(check="reject_static_crouch_reward_hack"):
            res = _smoke_loco(
                "import math\n"
                "def reward(env):\n"
                "    q = env.d.qpos[3:7]\n"
                "    qw, qx, qy, qz = float(q[0]), float(q[1]), float(q[2]), float(q[3])\n"
                "    yaw = math.atan2(2.0 * (qw * qz + qx * qy), 1.0 - 2.0 * (qy * qy + qz * qz))\n"
                "    vx_b = math.cos(yaw) * float(env.d.qvel[0]) + math.sin(yaw) * float(env.d.qvel[1])\n"
                "    up_z = 1.0 - 2.0 * (qx * qx + qy * qy)\n"
                "    spd = math.exp(-((vx_b - float(env.cmd[0])) ** 2) / 0.2)\n"
                "    lvl = math.exp(-((1.0 - up_z) ** 2) / 0.015)\n"
                "    return {'speed_track': spd, 'torso_level': lvl, 'diag_sync': 0.9, 'stride_drive': 0.9}\n",
                "test_static_crouch_hack",
                [0.8, 1.6],
            )
            self.assertFalse(res["ok"])
            self.assertIn("stationary", res["error"])

        with self.subTest(check="accept_heading_frame_speed_gated_trot"):
            res = _smoke_loco(
                "import math\n"
                "def reward(env):\n"
                "    q = env.d.qpos[3:7]\n"
                "    qw, qx, qy, qz = float(q[0]), float(q[1]), float(q[2]), float(q[3])\n"
                "    yaw = math.atan2(2.0 * (qw * qz + qx * qy), 1.0 - 2.0 * (qy * qy + qz * qz))\n"
                "    vx_b = math.cos(yaw) * float(env.d.qvel[0]) + math.sin(yaw) * float(env.d.qvel[1])\n"
                "    denom = max(float(env.cmd[0]), 0.3)\n"
                "    gate = max(0.0, min(1.0, vx_b / denom))\n"
                "    spd = 0.8 * math.exp(-((vx_b - float(env.cmd[0])) ** 2) / 0.36)\n"
                "    lvl = 0.3 * gate\n"
                "    return {'speed_track': spd, 'level_trot': lvl}\n",
                "test_good_trot",
                [0.5, 1.4],
            )
            self.assertTrue(res["ok"], res.get("error"))


@unittest.skipUnless(HAS_MUJOCO, "mujoco not installed (use the robottrain env or uv run --project unite/tools)")
class GetupResetCurriculumTests(unittest.TestCase):
    def test_getup_fallen_resets_and_smooth_upright_gradient(self):
        import numpy as np
        import unite_train as UT

        fn = UT._load_task_reward(E.plugin_reward_spec("getup"))
        for creature in ("unitree_r1_a5", "go2"):
            with self.subTest(creature=creature):
                env = UT.RealEarthEnv(creature, "getup", seed=0, task_reward_fn=fn)
                self.assertEqual(env.fall_h, 0.0)
                self.assertEqual(env.fall_gz, 0.0)

                min_up_z = 1.0
                min_z = float("inf")
                for _ in range(20):
                    env.reset()
                    qx, qy = float(env.d.qpos[4]), float(env.d.qpos[5])
                    up_z = 1.0 - 2.0 * (qx * qx + qy * qy)
                    min_up_z = min(min_up_z, up_z)
                    min_z = min(min_z, float(env.d.qpos[2]))
                self.assertLess(min_up_z, 0.35, f"{creature}: expected fallen orientations")
                self.assertLess(min_z, 0.7 * env.home_z, f"{creature}: expected lowered fallen base heights")

                env.reset()
                n_act = env.prev_act.shape[0]
                for _ in range(10):
                    _, r, term, _, info = env.step(np.zeros(n_act, dtype=np.float32))
                    self.assertTrue(math.isfinite(r))
                    self.assertFalse(term, f"{creature}: getup episode terminated prematurely while recovering")
                    self.assertGreater(info["terms"].get("task_joint_stop", 0.0), -10.0, f"{creature}: joint stop explosion after getup reset")
                    self.assertIn("task_getup_upright", info["terms"])

                # Smooth strictly increasing gradient: upside-down (-1) < sideways (0) < upright (+1).
                vals = []
                for w, x in ((0.0, 1.0), (math.sqrt(0.5), math.sqrt(0.5)), (1.0, 0.0)):
                    env.d.qpos[3:7] = [w, x, 0.0, 0.0]
                    vals.append(fn(env)["getup_upright"])
                self.assertLess(vals[0], vals[1])
                self.assertLess(vals[1], vals[2])


if __name__ == "__main__":
    unittest.main()
