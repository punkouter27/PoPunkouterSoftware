"""Tests for the brain store page's crawler step (build_brains.py) and contract major helper.

Run:  python -m pytest -q scripts/global/test_brains.py   (or python -m unittest, from the repo root)
"""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import build_brains as bb  # noqa: E402
import build_global_data as bgd  # noqa: E402

SHA_A = "a" * 64
SHA_B = "b" * 64
SHA_LEGACY = "c" * 64
CORNERS = (
    "nominal",
    "friction_lo",
    "friction_hi",
    "payload_hi",
    "motor_weak",
    "latency_max",
    "push",
    "slope",
    "rough",
    "sensor_noise",
)


def _write(path: Path, obj) -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(obj), encoding="utf-8")
    return path


def _brain(name: str, sha: str, status: str = "dev", skill: str | None = "stand", portable: bool = False) -> dict:
    return {
        "name": name,
        "app": "PoBoxUnreal",
        "creature": "unitree_r1_a5",
        "skill": skill,
        "status": status,
        "portable": portable,
        "robot_ready": False,
        "policy_sha256": sha,
        "blob": f"stpobrains/brains/x/{sha}/",
        "files": [f"{name}.onnx", f"{name}.json"],
        "published": "2026-11-29",
    }


class Workspace(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name)
        self.ws = self.root / "ws"
        for repo in ("PoBoxUnreal", "PoRobotTrain", "PoTarget"):
            (self.ws / repo / ".git").mkdir(parents=True)
        (self.ws / "NotAPoRepo" / ".git").mkdir(parents=True)
        self.index = _write(
            self.root / "brains.json",
            {
                "brains": [
                    _brain("stand_dev", SHA_A),
                    _brain("walk_rel", SHA_B, status="release", skill="walk"),
                    _brain("old_stand", SHA_LEGACY, status="legacy"),
                ]
            },
        )
        self.skills = _write(
            self.root / "unite_skills.json",
            {
                "run_globs": ["PoRobotTrain/logs/unite/*/policy.json", "../escape/*.json"],
                "skills": [
                    {
                        "id": "r1_stand",
                        "creature": "unitree_r1_a5",
                        "skill": "stand",
                        "importance": 10,
                        "jobs": ["stand_job", "ghost_job"],
                    },
                    {"id": "r1_walk", "creature": "unitree_r1_a5", "skill": "walk", "importance": 9, "jobs": None},
                    {
                        "id": "r1_head",
                        "creature": "unitree_r1_a5",
                        "skill": "hold_centre",
                        "importance": 6,
                        "jobs": None,
                    },
                    {
                        "id": "r1_footwork",
                        "creature": "unitree_r1_a5",
                        "skill": "footwork",
                        "importance": 7,
                        "jobs": ["cloud_job"],
                    },
                ],
            },
        )
        self.train = _write(self.root / "train_jobs.json", {"jobs": [{"id": "stand_job"}]})
        self.cloud = _write(self.root / "cloud_jobs.json", {"jobs": [{"id": "cloud_job"}]})

    def tearDown(self):
        self._tmp.cleanup()

    def run_sidecar(
        self,
        folder: str,
        sha: str,
        skill: str,
        tier: str,
        *,
        passing: int | None = None,
        portable: bool = False,
        robot_ready: bool = False,
    ) -> Path:
        run = self.ws / "PoRobotTrain" / "logs" / "unite" / folder
        side = _write(
            run / "policy.json",
            {
                "policy_name": "policy",
                "creature": "unitree_r1_a5",
                "skill": skill,
                "tier": tier,
                "portable": portable,
                "robot_ready": robot_ready,
                "policy_sha256": sha,
                "training_card": "policy.training.json",
                "not_ready_reasons": ["eval push: falls_per_min 4 > 1.0"],
            },
        )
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

    def test_a_skill_outside_the_backlog_still_gets_its_status(self):
        # a portable R1 arm_wave brain that the backlog does not list: Step 2 used to say "none".
        self.run_sidecar("wave", "9" * 64, "arm_wave", "release", passing=10, portable=True)
        skills = {s["id"]: s for s in self.build()["skills"]}
        self.assertEqual(skills["unitree_r1_a5_arm_wave"]["status"], "portable")
        self.assertFalse(skills["unitree_r1_a5_arm_wave"]["backlog"])
        self.assertEqual(skills["unitree_r1_a5_arm_wave"]["local_runs"], 1)
        self.assertTrue(skills["r1_stand"]["backlog"])
        self.assertEqual(list(skills)[-1], "unitree_r1_a5_arm_wave", "the backlog comes first")
        self.assertNotIn("unitree_r1_a5_stand", skills, "a pair the backlog covers is not listed twice")

    def test_skills_are_ordered_by_importance_and_jobs_are_checked(self):
        skills = self.build()["skills"]
        self.assertEqual([s["id"] for s in skills if s["backlog"]], ["r1_stand", "r1_walk", "r1_footwork", "r1_head"])
        self.assertEqual(
            skills[0]["jobs"], [{"id": "stand_job", "catalog": "local"}, {"id": "ghost_job", "catalog": "missing"}]
        )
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

    def test_scope_and_ready_read_v4_and_fall_back_to_v3_flags(self):
        self.assertEqual((bb.scope_of({"scope": "app"}), bb.ready_of({"scope": "app", "ready": True})), ("app", True))
        self.assertEqual(
            (bb.scope_of({"posture": "gantry"}), bb.ready_of({"posture": "gantry", "posture_portable": True})),
            ("posture", True),
        )
        self.assertEqual(
            (bb.scope_of({"app_scene": {"app": "X"}}), bb.ready_of({"app_scene": {"app": "X"}, "app_ready": False})),
            ("app", False),
        )
        self.assertEqual((bb.scope_of({"portable": True}), bb.ready_of({"portable": True})), ("portable", True))

    def test_run_rows_link_to_the_store_and_drop_the_blob_path(self):
        self.run_sidecar("stand_run", SHA_A, "stand", "dev")
        data = self.build()
        run = data["runs"][0]
        self.assertTrue(run["in_store"])
        self.assertEqual(run["name"], "stand_run", "a sidecar named policy.json takes its folder's name")
        self.assertEqual(run["corners_passed"], 9, "no eval.json: corners named in not_ready_reasons fail")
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


class ContractMajorTest(unittest.TestCase):
    """R46: which UNITE major a brain was built for, so the pages can say "re-certify to play" for an older one."""

    CONTRACT = {
        "contract_version": 2,
        "hashes": {"physics_sha256": "ab" * 32, "interface_sha256": "cd" * 32, "morphology_sha256": "ef" * 32},
    }

    def test_sidecar_wins_then_its_mujoco_pin(self):
        self.assertEqual(bgd.brain_contract_major({"contract_version": 2, "mujoco": "4.0.0"}), 2)
        self.assertEqual(bgd.brain_contract_major({"mujoco": "4.0.0"}, contract=self.CONTRACT), 1)
        self.assertEqual(bgd.brain_contract_major({"mujoco": "4.1.0"}), 3)
        self.assertEqual(bgd.brain_contract_major({}), 1)

    def test_the_store_entry_decides_before_a_cached_sidecar(self):
        current = {k: self.CONTRACT["hashes"][f"{k}_sha256"][:16] for k in ("interface", "morphology", "physics")}
        entry = {f"{k}_sha256_16": v for k, v in current.items()}
        self.assertEqual(bgd.brain_contract_major(None, {"contract_version": 2}), 2)
        # every hash is the current contract's: the current major, even with an old sidecar still cached on this PC
        self.assertEqual(bgd.brain_contract_major({"contract_version": 1}, entry, self.CONTRACT), 2)
        # one hash differs (the physics alone is not enough): the sidecar decides, and without one it is 1
        other = {**entry, "interface_sha256_16": "ee" * 8}
        self.assertEqual(bgd.brain_contract_major({"contract_version": 1}, other, self.CONTRACT), 1)
        self.assertEqual(bgd.brain_contract_major(None, other, self.CONTRACT), 1)
        self.assertEqual(bgd.brain_contract_major(None, None, None), 1)


if __name__ == "__main__":
    unittest.main()


class ModelSnapshotTests(unittest.TestCase):
    """brains.py's model snapshot (2026-12-08): one per content hash, refused when it is not the brain's model."""

    @classmethod
    def setUpClass(cls):
        sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "unite" / "tools"))
        import brains

        cls.brains = brains

    def _model(self, root: Path) -> Path:
        hashes = {"interface_sha256": "1" * 64, "morphology_sha256": "2" * 64, "physics_sha256": "3" * 64}
        _write(root / "contract.json", {"hashes": hashes})
        (root / "meshes").mkdir(parents=True)
        (root / "meshes" / "leg.STL").write_bytes(b"solid leg")
        return root

    def test_manifest_hash_is_the_content_and_fits_only_its_brain(self):
        with tempfile.TemporaryDirectory() as tmp:
            a = self._model(Path(tmp) / "a")
            b = self._model(Path(tmp) / "b")
            ma, mb = self.brains.model_manifest(a, "bot"), self.brains.model_manifest(b, "bot")
            self.assertEqual(ma["model_sha256"], mb["model_sha256"], "equal folders share one snapshot")
            self.assertEqual([f["path"] for f in ma["files"]], ["contract.json", "meshes/leg.STL"])
            side = {"interface_sha256": "1" * 64, "morphology_sha256": "2" * 64, "physics_sha256": "3" * 64}
            self.assertTrue(self.brains.model_fits(ma, side))
            self.assertFalse(self.brains.model_fits(ma, {**side, "physics_sha256": "9" * 64}), "retuned physics")
            (b / "meshes" / "leg.STL").write_bytes(b"solid longer leg")
            self.assertNotEqual(self.brains.model_manifest(b, "bot")["model_sha256"], ma["model_sha256"])

    def test_a_downloaded_snapshot_is_checked_file_by_file(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = self._model(Path(tmp) / "snap")
            manifest = self.brains.model_manifest(folder, "bot")
            _write(folder / "model.json", manifest)
            ref = {"sha256": manifest["model_sha256"]}
            self.assertEqual(self.brains.check_model_folder(folder, ref), [])
            (folder / "meshes" / "leg.STL").write_bytes(b"tampered")
            self.assertEqual(
                self.brains.check_model_folder(folder, ref), ["meshes/leg.STL does not hash to model.json"]
            )
            self.assertIn("model_sha256", " ".join(self.brains.check_model_folder(folder, {"sha256": "0" * 64})))
