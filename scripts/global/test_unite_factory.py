"""Unit tests for scripts/global/unite_factory.py's pure helpers (no cloud, no site)."""

from __future__ import annotations

import tempfile
import unittest
from pathlib import Path

import unite_factory as F

SUMMARY = """
job        : unite_r1_guarded_walk_cpu
run        : unite_r1_guarded_walk_cpu_20261214_191612
command    : mkdir -p x && .venv/bin/python -u unite_train.py --skill walk --iters 3000
status     : finished
exit code  : 0
started    : 2026-12-15T00:16:33Z
ended      : 2026-12-15T01:20:22Z
seconds    : 3824
--- last 40 progress lines ---
[00:16:33] job: something : with colons
"""


class FactoryHelpers(unittest.TestCase):
    def test_summary_env_and_trainer_command_are_read(self):
        s = F.parse_summary(SUMMARY)
        self.assertEqual((s["exit_code"], s["seconds"], s["ended"]), ("0", "3824", "2026-12-15T01:20:22Z"))
        self.assertNotIn("[00", " ".join(s))
        command = "x --out ../cloud_runs/r/walk && echo 'hi'"
        lines = ["JOB_ID='a'", f"COMMAND={F.Q.sh_quote(command)}", "bad line"]  # as gcp_queue writes job.env
        env = F.parse_env("\n".join(lines))
        self.assertEqual(env["COMMAND"], command)
        t = F.trainer_args(
            "mkdir -p a && .venv/bin/python -u unite_train.py --creature unitree_r1_a5 --skill walk_slow "
            "--iters 3000 --out ../cloud_runs/r/r1_walk_slow 2>&1 | tee x.log"
        )
        self.assertEqual(
            t, {"creature": "unitree_r1_a5", "skill": "walk_slow", "iters": 3000, "out": "../cloud_runs/r/r1_walk_slow"}
        )
        self.assertIsNone(F.trainer_args("a/unite_train.py --skill stand & b/unite_train.py --skill walk"))

    def test_run_times_progress_and_cost(self):
        started = F.run_started("unite_r1_walk_slow_cpu_20261214_205631")
        self.assertEqual((started.hour, started.minute), (20, 56))
        self.assertIsNotNone(started.tzinfo)
        self.assertIsNone(F.run_started("worm5_crawl_cloud"))
        it, n, line = F.last_iter_line(
            "x\n  iter  300/3000 [full_earth] ret=1\n  iter  600/3000 [full_earth] ret=2\nDONE"
        )
        self.assertEqual((it, n), (600, 3000))
        self.assertIn("ret=2", line)
        budget = {"cpu_usd_per_hour": 0.08, "gpu_usd_per_hour": 0.35}
        self.assertAlmostEqual(F.run_cost(3600, "cpu", budget), 0.08)
        self.assertAlmostEqual(F.run_cost(1800, "gpu", budget), 0.175)
        self.assertEqual(F.run_cost(-5, "cpu", budget), 0.0)

    def test_intake_lists_dropped_files_only_for_a_valid_request(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            (root / "mesh-box-boxer-a").mkdir()
            (root / "mesh-box-boxer-a" / "Boxer_180cm.fbx").write_bytes(b"x" * 10)
            (root / "mesh-box-boxer-a" / ".partial").write_bytes(b"")
            files = F.intake_files("mesh-box-boxer-a", root)
            self.assertEqual([(f["file"], f["size"]) for f in files], [("Boxer_180cm.fbx", 10)])
            self.assertEqual(F.intake_files("../etc", root), [])
            self.assertEqual(F.intake_files("mesh-none", root), [])

    def test_verdict_and_rehearsal_chips(self):
        self.assertEqual(F.verdict_of(10, 10, True, True), "promote")
        self.assertEqual(F.verdict_of(10, 10, True, False), "retry")
        chips = F.rehearsal_chips(
            {
                "rehearsal": {
                    "ok": False,
                    "stages": {
                        "gantry": {"ok": False, "problems": ["guard 45%"]},
                        "free": {"ok": True, "problems": []},
                    },
                }
            }
        )
        self.assertEqual(chips, {"gantry": "fail: guard 45%", "free": "pass"})
        self.assertEqual(F.rehearsal_chips({"rehearsal": "skipped"}), {})

    def test_the_charter_is_complete(self):
        c = F.load_charter()
        self.assertEqual(c["devices"], ["cpu"], "the owner approved cheap CPU training only (2026-12-14)")
        ids = [r["id"] for r in c["requests"]]
        self.assertEqual(len(ids), len(set(ids)))
        for r in c["requests"]:
            self.assertRegex(r["id"], F.REQUEST_ID)
            self.assertIn(r["kind"], ("asset", "decision", "hardware", "access"))
        self.assertTrue(any(r["id"].startswith("mesh-") for r in c["requests"]), "skinned-mesh requests for the owner")
        self.assertGreater(c["budget"]["usd_per_day"], 0)
        props = F.proposals(c, {"stand": {}})
        self.assertEqual(props, sorted(props, key=lambda p: -p["score"]), "best proposal first")
        self.assertTrue(any(p["skill"].startswith("audience:") for p in props), "audience members are proposed")
        self.assertTrue(any(r["kind"] == "decision" for r in c["requests"]))


class Characters(unittest.TestCase):
    def test_each_mesh_gets_a_unique_character_id_and_its_height(self):
        self.assertEqual(F.character_id({}, "RIGGED_ACCURIG_UNREAL_Grandma.fbx", set()), "grandma")
        self.assertEqual(F.character_id({}, "RIGGED_ACCURIG_UNREAL_Grandma.fbx", {"grandma"}), "grandma_2")
        self.assertEqual(F.character_id({"character": "kim"}, "whatever.glb", set()), "kim")
        self.assertEqual(F.character_id({}, "2nd_Boxer_180cm.fbx", set()), "c_2nd_boxer")
        self.assertEqual(F.height_from_name("Boxer_180cm.fbx"), 1.8)
        self.assertIsNone(F.height_from_name("Boxer.fbx"))


class WorkListAndRecipes(unittest.TestCase):
    def setUp(self):
        self.d = tempfile.TemporaryDirectory()
        self.state = F.State(Path(self.d.name))
        self.charter = F.load_charter()

    def tearDown(self):
        self.d.cleanup()

    def test_owner_order_wins_then_score_and_blocked_items_are_not_launched(self):
        behaviours = {
            "unitree_r1_a5/walk_slow": {
                "id": "unitree_r1_a5_walk_slow",
                "creature": "unitree_r1_a5",
                "skill": "walk_slow",
                "importance": 8,
                "title": "Walk slowly",
            }
        }
        prio = Path(self.d.name) / "priorities.json"
        prio.write_text('{"order": ["audience:audience_worm3", "bad id!"]}', encoding="utf-8")
        orig = F.PRIORITIES
        try:
            F.owner_order.__defaults__ = (prio,)
            work = F.work_items(self.state, self.charter, behaviours, [])
        finally:
            F.owner_order.__defaults__ = (orig,)
        self.assertEqual(work[0]["id"], "audience:audience_worm3")
        self.assertEqual(work[0]["owner_rank"], 1)
        rest = [w for w in work if w["owner_rank"] is None]
        self.assertEqual(rest, sorted(rest, key=lambda w: -w["score"]))
        get_up = next(w for w in work if w["id"] == "proposal:get_up")
        self.assertEqual(get_up["status"], "blocked", "get_up needs new skill code before it can train")
        busy = F.work_items(self.state, self.charter, behaviours, [{"creature": "unitree_r1_a5", "skill": "walk_slow"}])
        self.assertEqual(next(w for w in busy if w["skill"] == "walk_slow")["status"], "training")

    def test_recipes_adjust_after_a_failed_attempt_and_jobs_are_one_brain(self):
        item = {
            "id": "behaviour:x",
            "title": "Walk slowly",
            "creature": "unitree_r1_a5",
            "skill": "walk_slow",
            "importance": 8,
        }
        plan = F.recipe(item, self.state, self.charter)
        self.assertIn("--cpu", plan["flags"])
        self.state.data["runs"]["r"] = {
            "plan": {"creature": "unitree_r1_a5", "skill": "walk_slow"},
            "result": {
                "run_id": "r",
                "skill": "walk_slow",
                "failing": ["push"],
                "rehearsal": {"free": "fail: trip"},
                "finished_at": "x",
            },
        }
        again = F.recipe(item, self.state, self.charter)
        rs = again["flags"][again["flags"].index("--reward-scale") + 1]
        self.assertIn("fall=80", rs)
        self.assertIn("action_rate=1", rs)
        self.assertEqual(again["flags"][again["flags"].index("--push-on-prob") + 1], "0.99")
        job = F.job_for(item, again, self.charter)
        self.assertEqual(F.trainer_args(job["command"].replace("{run_id}", "r"))["skill"], "walk_slow")
        worm = F.recipe({"creature": "audience_worm3", "skill": "crawl_patrol"}, self.state, self.charter)
        self.assertNotIn("--reward-scale", worm["flags"])


if __name__ == "__main__":
    unittest.main()
