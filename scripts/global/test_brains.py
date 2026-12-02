"""Tests for the brain store page's two Python halves: the `brains` crawler step (build_brains.py) and the
local helper's `brain_fetch` action. Everything runs in a temporary workspace; nothing is downloaded.

Run:  python -m pytest -q scripts/global/test_brains.py   (or python -m unittest, from the repo root)
"""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))

import build_brains as bb  # noqa: E402
import build_global_data as bgd  # noqa: E402
import local_helper as lh  # noqa: E402

SHA_A = "a" * 64
SHA_B = "b" * 64
SHA_LEGACY = "c" * 64
CORNERS = ("nominal", "friction_lo", "friction_hi", "payload_hi", "motor_weak", "latency_max", "push", "slope",
           "rough", "sensor_noise")


def _write(path: Path, obj) -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(obj), encoding="utf-8")
    return path


def _brain(name: str, sha: str, status: str = "dev", skill: str | None = "stand", portable: bool = False) -> dict:
    return {"name": name, "app": "PoBoxUnreal", "creature": "unitree_r1_a5", "skill": skill, "status": status,
            "portable": portable, "robot_ready": False, "policy_sha256": sha, "blob": f"stpobrains/brains/x/{sha}/",
            "files": [f"{name}.onnx", f"{name}.json"], "published": "2026-11-29"}


class Workspace(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name)
        self.ws = self.root / "ws"
        for repo in ("PoBoxUnreal", "PoRobotTrain", "PoTarget"):
            (self.ws / repo / ".git").mkdir(parents=True)
        (self.ws / "NotAPoRepo" / ".git").mkdir(parents=True)
        self.index = _write(self.root / "brains.json", {"brains": [
            _brain("stand_dev", SHA_A),
            _brain("walk_rel", SHA_B, status="release", skill="walk"),
            _brain("old_stand", SHA_LEGACY, status="legacy"),
        ]})
        self.skills = _write(self.root / "unite_skills.json", {
            "run_globs": ["PoRobotTrain/logs/unite/*/policy.json", "../escape/*.json"],
            "skills": [
                {"id": "r1_stand", "creature": "unitree_r1_a5", "skill": "stand", "importance": 10,
                 "jobs": ["stand_job", "ghost_job"]},
                {"id": "r1_walk", "creature": "unitree_r1_a5", "skill": "walk", "importance": 9, "jobs": None},
                {"id": "r1_head", "creature": "unitree_r1_a5", "skill": "hold_centre", "importance": 6, "jobs": None},
                {"id": "r1_footwork", "creature": "unitree_r1_a5", "skill": "footwork", "importance": 7,
                 "jobs": ["cloud_job"]},
            ]})
        self.train = _write(self.root / "train_jobs.json", {"jobs": [{"id": "stand_job"}]})
        self.cloud = _write(self.root / "cloud_jobs.json", {"jobs": [{"id": "cloud_job"}]})

    def tearDown(self):
        self._tmp.cleanup()

    def run_sidecar(self, folder: str, sha: str, skill: str, tier: str, *, passing: int | None = None,
                    portable: bool = False, robot_ready: bool = False) -> Path:
        run = self.ws / "PoRobotTrain" / "logs" / "unite" / folder
        side = _write(run / "policy.json", {"policy_name": "policy", "creature": "unitree_r1_a5", "skill": skill,
                                            "tier": tier, "portable": portable, "robot_ready": robot_ready,
                                            "policy_sha256": sha, "training_card": "policy.training.json",
                                            "not_portable_reasons": ["eval push: falls_per_min 4 > 1.0"]})
        _write(run / "policy.training.json", {"eval": {"corners": {c: {"falls_per_min": 0.0} for c in CORNERS}}})
        if passing is not None:
            _write(run / "eval.json", {c: {"pass": i < passing} for i, c in enumerate(CORNERS)})
        return side

    def build(self) -> dict:
        return bb.build(self.ws, self.index, self.skills, self.train, self.cloud)


class CrawlerTests(Workspace):
    def test_status_per_skill_from_store_and_runs(self):
        self.run_sidecar("hold", "d" * 64, "hold_centre", "release", passing=5)
        skills = {s["id"]: s for s in self.build()["skills"]}

        self.assertEqual(skills["r1_stand"]["status"], "dev", "the legacy stand brain does not count")
        self.assertEqual(skills["r1_walk"]["status"], "release")
        self.assertEqual(skills["r1_head"]["status"], "release")
        self.assertEqual(skills["r1_head"]["best"]["source"], "run")
        self.assertEqual(skills["r1_head"]["best"]["corners_passed"], 5)
        self.assertEqual(skills["r1_footwork"]["status"], "none")
        self.assertIn("cloud_job", skills["r1_footwork"]["next_action"])
        self.assertIn("No trainer yet", bb.next_action("none", None, []))
        self.assertIn("Retrain at release tier", skills["r1_stand"]["next_action"])

    def test_skills_are_ordered_by_importance_and_jobs_are_checked(self):
        skills = self.build()["skills"]
        self.assertEqual([s["id"] for s in skills], ["r1_stand", "r1_walk", "r1_footwork", "r1_head"])
        self.assertEqual(skills[0]["jobs"], [{"id": "stand_job", "catalog": "local"},
                                             {"id": "ghost_job", "catalog": "missing"}])
        self.assertEqual(skills[2]["jobs"], [{"id": "cloud_job", "catalog": "cloud"}])
        self.assertEqual(skills[1]["jobs"], [])

    def test_portable_and_robot_ready_outrank_release(self):
        self.run_sidecar("walk_port", "e" * 64, "walk", "release", passing=10, portable=True)
        walk = next(s for s in self.build()["skills"] if s["id"] == "r1_walk")
        self.assertEqual(walk["status"], "portable")
        self.assertIn("Publish", walk["next_action"])
        self.run_sidecar("walk_robot", "f" * 64, "walk", "robot", passing=10, portable=True, robot_ready=True)
        walk = next(s for s in self.build()["skills"] if s["id"] == "r1_walk")
        self.assertEqual(walk["status"], "robot-ready")

    def test_run_rows_link_to_the_store_and_drop_the_blob_path(self):
        self.run_sidecar("stand_run", SHA_A, "stand", "dev")
        data = self.build()
        run = data["runs"][0]
        self.assertTrue(run["in_store"])
        self.assertEqual(run["name"], "stand_run", "a sidecar named policy.json takes its folder's name")
        self.assertEqual(run["corners_passed"], 9, "no eval.json: corners named in not_portable_reasons fail")
        brain = next(b for b in data["brains"] if b["policy_sha256"] == SHA_A)
        self.assertNotIn("blob", brain)
        self.assertEqual(brain["corners_total"], 10)
        self.assertEqual(brain["run_path"], "PoRobotTrain/logs/unite/stand_run/policy.json")
        self.assertIsNone(next(b for b in data["brains"] if b["policy_sha256"] == SHA_B)["corners_passed"])

    def test_globs_that_leave_the_workspace_are_ignored(self):
        _write(self.root / "escape" / "x.json", {"policy_sha256": "9" * 64, "creature": "unitree_r1_a5"})
        self.assertEqual(self.build()["runs"], [])

    def test_missing_inputs_give_an_empty_shape(self):
        data = bb.build(self.ws, self.root / "nope.json", self.root / "nope2.json", self.root / "n3", self.root / "n4")
        self.assertEqual((data["brains"], data["runs"], data["skills"]), ([], [], []))

    def test_corners_prefer_eval_json(self):
        side = self.run_sidecar("x", "1" * 64, "stand", "release", passing=7)
        passed, total, failing = bb.corners(side, json.loads(side.read_text(encoding="utf-8")))
        self.assertEqual((passed, total), (7, 10))
        self.assertEqual(failing, sorted(CORNERS[7:]))


class BrainFetchTests(Workspace):
    def setUp(self):
        super().setUp()
        patches = [mock.patch.object(lh, "WORKSPACE", self.ws), mock.patch.object(lh, "BRAIN_INDEX", self.index),
                   mock.patch.object(lh, "FETCHES", self.root / "fetch")]
        for p in patches:
            p.start()
            self.addCleanup(p.stop)

    def fetch(self, brain, target, dry=True) -> dict:
        return lh.do_action({"action": "brain_fetch", "brain": brain, "target": target, "dry": dry})

    def test_a_known_sha_and_po_repo_plan_the_fixed_destination(self):
        reply = self.fetch(SHA_A, "PoTarget")
        self.assertTrue(reply["ok"], reply["output"])
        self.assertIn("PoTarget/unite_brains/stand_dev/", reply["output"])
        self.assertIn("NOT portable", reply["output"])
        self.assertFalse((self.ws / "PoTarget" / "unite_brains").exists(), "a dry run writes nothing")

    def test_unknown_or_partial_shas_and_names_are_refused(self):
        for brain in ("d" * 64, SHA_A[:12], "stand_dev", "", None, "../" + SHA_A, SHA_A + " && calc"):
            reply = self.fetch(brain, "PoTarget")
            self.assertFalse(reply["ok"], brain)

    def test_legacy_brains_are_refused(self):
        reply = self.fetch(SHA_LEGACY, "PoTarget")
        self.assertFalse(reply["ok"])
        self.assertIn("legacy", reply["output"])

    def test_targets_must_be_po_repos_in_the_workspace(self):
        for target in ("NotAPoRepo", "PoMissing", "..", "../PoTarget", "PoTarget/../PoBoxUnreal", "C:\\Windows", ""):
            reply = self.fetch(SHA_A, target)
            self.assertFalse(reply["ok"], target)

    def test_an_index_name_with_path_parts_is_refused(self):
        _write(self.index, {"brains": [_brain("../../evil", SHA_A)]})
        reply = self.fetch(SHA_A, "PoTarget")
        self.assertFalse(reply["ok"])
        self.assertIn("safe folder name", reply["output"])

    def test_an_existing_destination_is_never_overwritten(self):
        dest = self.ws / "PoTarget" / "unite_brains" / "stand_dev"
        dest.mkdir(parents=True)
        (dest / "keep.txt").write_text("mine", encoding="utf-8")
        with mock.patch.object(lh, "run_capture") as run:
            reply = self.fetch(SHA_A, "PoTarget", dry=False)
        self.assertFalse(reply["ok"])
        self.assertIn("already exists", reply["output"])
        run.assert_not_called()
        self.assertEqual((dest / "keep.txt").read_text(encoding="utf-8"), "mine")

    def test_the_command_is_brains_py_fetch_with_the_index_sha(self):
        def fake(cmd, cwd=None, timeout=30):
            out = Path(cmd[cmd.index("--out") + 1])
            (out / "stand_dev").mkdir(parents=True)
            (out / "stand_dev" / "stand_dev.onnx").write_bytes(b"x")
            return True, "FETCHED stand_dev"

        with mock.patch.object(lh, "run_capture", side_effect=fake) as run:
            reply = self.fetch(SHA_A.upper(), "PoTarget", dry=False)
        self.assertTrue(reply["ok"], reply["output"])
        cmd = run.call_args.args[0]
        self.assertEqual(cmd[1:4], [str(lh.BRAINS_TOOL), "fetch", SHA_A])
        self.assertTrue((self.ws / "PoTarget" / "unite_brains" / "stand_dev" / "stand_dev.onnx").is_file())

    def test_a_refused_fetch_copies_nothing(self):
        with mock.patch.object(lh, "run_capture", return_value=(False, "REFUSED: hash")):
            reply = self.fetch(SHA_A, "PoTarget", dry=False)
        self.assertFalse(reply["ok"])
        self.assertFalse((self.ws / "PoTarget" / "unite_brains" / "stand_dev").exists())


class ContractMajorTest(unittest.TestCase):
    """R46: which UNITE major a brain was built for, so the pages can say "retrain to play" for an older one."""

    CONTRACT = {"contract_version": 2, "hashes": {"physics_sha256": "ab" * 32}}

    def test_sidecar_wins_then_its_mujoco_pin(self):
        self.assertEqual(bgd.brain_contract_major({"contract_version": 2, "mujoco": "4.0.0"}), 2)
        self.assertEqual(bgd.brain_contract_major({"mujoco": "4.0.0"}, contract=self.CONTRACT), 1)
        self.assertEqual(bgd.brain_contract_major({"mujoco": "4.1.0"}), 2)
        self.assertEqual(bgd.brain_contract_major({}), 1)

    def test_without_a_sidecar_the_store_entry_decides(self):
        self.assertEqual(bgd.brain_contract_major(None, {"contract_version": 2}), 2)
        self.assertEqual(bgd.brain_contract_major(None, {"physics_sha256_16": "ab" * 8}, self.CONTRACT), 2)
        self.assertEqual(bgd.brain_contract_major(None, {"physics_sha256_16": "cd" * 8}, self.CONTRACT), 1)
        self.assertEqual(bgd.brain_contract_major(None, None, None), 1)


if __name__ == "__main__":
    unittest.main()
