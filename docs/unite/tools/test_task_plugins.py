"""The skill catalog (tasks/catalog.json) and every reward plug-in it names (tasks/README.md).

    python docs/unite/tools/test_task_plugins.py

The catalog checks need only the standard library and numpy; the plug-in run checks need mujoco (tools/.venv) and
are skipped without it.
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

KINDS = {"humanoid", "quadruped", "worm"}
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

    def test_builtin_skill_has_no_plugin(self):
        self.assertIsNone(E.plugin_reward_spec("stand"))


class PluginLoadTests(unittest.TestCase):
    def test_file_spec_loads_a_function(self):
        import unite_train as UT

        with tempfile.TemporaryDirectory() as tmp:
            f = Path(tmp) / "demo_task.py"
            f.write_text("def reward(env):\n    return {'demo': 1.0}\n", encoding="utf-8")
            fn = UT._load_task_reward(f"{f.as_posix()}:reward")
            self.assertEqual(fn(None), {"demo": 1.0})


@unittest.skipUnless(HAS_MUJOCO, "mujoco not installed (use docs/unite/tools/.venv)")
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
                            _, r, term, trunc, info = env.step(np.zeros(28, dtype=np.float32))
                            self.assertTrue(math.isfinite(r))
                            extra = {k: v for k, v in info["terms"].items() if k.startswith("task_")}
                            self.assertTrue(all(math.isfinite(v) for v in extra.values()))
                            if term or trunc:
                                env.reset()


if __name__ == "__main__":
    unittest.main()
