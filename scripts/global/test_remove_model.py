"""Unit tests for scripts/global/remove_model.py: Step 1 · Delete model (files only, a temp repo)."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))

import remove_model as M  # noqa: E402


class RemoveModelTests(unittest.TestCase):
    def test_the_r1_and_bad_ids_are_refused(self):
        self.assertIn("physical robot twin", M.refusal(M.R1))
        self.assertIsNotNone(M.refusal("../etc"))
        self.assertIsNotNone(M.refusal("Demo"))
        self.assertIsNone(M.refusal("demo3"))
        self.assertEqual(M.main([M.R1, "--repo", str(HERE)]), 2)

    def test_removes_the_model_and_only_its_entries_in_the_crawl_style(self):
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp)
            creatures = repo / "unite" / "creatures"
            gallery = repo / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "global" / "unite_gallery"
            (creatures / "demo3" / "meshes").mkdir(parents=True)
            (creatures / "demo3" / "contract.json").write_text("{}", encoding="utf-8")
            (creatures / M.R1).mkdir()
            (creatures / "INDEX.md").write_text(
                "| id |\n|---|\n| [unitree_r1_a5](./unitree_r1_a5/creature.xml) |\n| [demo3](./demo3/creature.xml) |\n",
                encoding="utf-8",
            )
            (gallery / "runtime").mkdir(parents=True)
            (gallery / "demo3").mkdir()
            for f in ("demo3.gif", "runtime/demo3.gen.js", "demo3/abc.gif", f"{M.R1}.gif"):
                (gallery / f).write_text("x", encoding="utf-8")
            both = {
                "creatures": [{"id": M.R1, "note": "R1 — twin"}, {"id": "demo3"}],
                "brains": [{"creature": "demo3"}],
            }
            (gallery / "gallery.json").write_text(
                json.dumps(both, indent=2, ensure_ascii=True) + "\n", encoding="utf-8"
            )
            (gallery.parent / "unite.json").write_text(
                json.dumps(both, indent=2, ensure_ascii=True) + "\n", encoding="utf-8"
            )

            result = M.remove(repo, "demo3")

            self.assertEqual(result["problems"], [])
            self.assertFalse((creatures / "demo3").exists())
            self.assertTrue((creatures / M.R1).is_dir(), "other models stay")
            self.assertNotIn("demo3", (creatures / "INDEX.md").read_text(encoding="utf-8"))
            self.assertIn(M.R1, (creatures / "INDEX.md").read_text(encoding="utf-8"))
            for f in ("demo3.gif", "runtime/demo3.gen.js", "demo3"):
                self.assertFalse((gallery / f).exists(), f)
            self.assertTrue((gallery / f"{M.R1}.gif").exists())
            text = (gallery.parent / "unite.json").read_text(encoding="utf-8")
            data = json.loads(text)
            self.assertEqual([c["id"] for c in data["creatures"]], [M.R1])
            self.assertEqual(data["brains"], [{"creature": "demo3"}], "published brains are kept")
            # written the way the crawl writes it: 2-space indent, ASCII escapes, final newline
            self.assertEqual(text, json.dumps(data, indent=2, ensure_ascii=True) + "\n")
            # a second run finds nothing left to do
            self.assertEqual(M.remove(repo, "demo3")["removed"], [])

    def test_removes_all_local_training_factory_and_cache_traces(self):
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp)
            unite = repo / "unite"

            # cloud_runs: prefixed dirs + policy.json/speed.json match + unrelated model
            for d in (
                "demo3_walk_20261217",
                "colab_demo3_stand_20261217",
                "factory_demo3_run_20261217",
                "factory_colab_demo3_jump_20261217",
                "manual_colab_demo3_wave_20261217",
                "custom_run_by_policy",
                "other_bot_walk_20261217",
            ):
                (unite / "cloud_runs" / d).mkdir(parents=True)
            (unite / "cloud_runs" / "custom_run_by_policy" / "policy.json").write_text(
                json.dumps({"creature": "demo3"}), encoding="utf-8"
            )
            (unite / "cloud_runs" / "other_bot_walk_20261217" / "policy.json").write_text(
                json.dumps({"creature": "other_bot"}), encoding="utf-8"
            )

            # behaviour_runs + pipeline state
            for d in ("demo3_stand_20261217", "unprefixed_demo3", "other_bot_stand_20261217"):
                (unite / "behaviour_runs" / d).mkdir(parents=True)
                (repo / "scripts" / "global" / ".local" / "unite_pipeline" / d).mkdir(parents=True)
            (unite / "behaviour_runs" / "unprefixed_demo3" / "speed.json").write_text(
                json.dumps({"creature": "demo3"}), encoding="utf-8"
            )

            # factory_seeds & brains_cache & gcp/runs
            (unite / "factory_seeds" / "demo3__stand").mkdir(parents=True)
            (unite / "factory_seeds" / "other_bot__stand").mkdir(parents=True)
            (unite / ".local" / "brains_cache" / "demo3").mkdir(parents=True)
            (unite / ".local" / "brains_cache" / "other_bot").mkdir(parents=True)
            for d in ("demo3_walk_1", "factory_demo3_stand_2", "factory_other_bot_stand_3"):
                (repo / "scripts" / "gcp" / "runs" / d).mkdir(parents=True)

            # benchmarks/history.json & speed/runs.jsonl
            (unite / "benchmarks").mkdir(parents=True)
            (unite / "benchmarks" / "history.json").write_text(
                json.dumps([{"id": "1", "modelId": "demo3"}, {"id": "2", "modelId": "other_bot"}], indent=2) + "\n",
                encoding="utf-8",
            )
            (unite / "speed").mkdir(parents=True)
            (unite / "speed" / "runs.jsonl").write_text(
                json.dumps({"creature": "demo3", "sps": 100})
                + "\n"
                + json.dumps({"creature": "other_bot", "sps": 200})
                + "\n",
                encoding="utf-8",
            )

            # factory charter, status.json (both paths), priorities.json, characters.json
            charter = repo / "scripts" / "global" / "unite_factory.json"
            charter.parent.mkdir(parents=True, exist_ok=True)
            charter.write_text(
                json.dumps(
                    {
                        "characters": {
                            "per_character": {
                                "demo3": {"app": "PoBoxUnreal"},
                                "other_bot": {"app": "PoBoxUnreal"},
                            }
                        },
                        "requests": [
                            {"id": "mesh-demo3", "character": "demo3"},
                            {"id": "mesh-other", "character": "other_bot"},
                        ],
                    },
                    indent=2,
                )
                + "\n",
                encoding="utf-8",
            )
            status_obj = {
                "factory": {
                    "mode": "training",
                    "lanes": [
                        {
                            "id": "colab_gpu",
                            "creature": "demo3",
                            "skill": "stand",
                            "busy_until": "2026-12-17T18:00:00Z",
                        },
                        {"id": "cloud", "creature": "other_bot", "skill": "walk", "busy_until": "2026-12-17T18:00:00Z"},
                    ],
                },
                "now": {"creature": "demo3", "behaviour": "demo3_stand"},
                "training": [{"run_id": "factory_demo3_stand_1", "creature": "demo3", "behaviour": "demo3_stand"}],
                "queue": [
                    {"id": "behaviour:demo3_walk", "creature": "demo3"},
                    {"id": "behaviour:other_bot_walk", "creature": "other_bot"},
                ],
                "results": [
                    {"run_id": "factory_demo3_stand_1", "behaviour": "demo3_stand"},
                    {"run_id": "factory_other_bot_stand_1", "behaviour": "other_bot_stand"},
                ],
                "recent": [
                    {"behaviour": "demo3_stand", "run_id": "factory_demo3_stand_1"},
                    {"behaviour": "other_bot_stand", "run_id": "factory_other_bot_stand_1"},
                ],
                "requests": [
                    {"id": "mesh-demo3", "character": "demo3"},
                    {"id": "mesh-shared", "characters": ["demo3", "other_bot"]},
                ],
            }
            for sp in (
                repo / "scripts" / "global" / ".local" / "unite_factory" / "status.json",
                unite / ".local" / "factory" / "status.json",
            ):
                sp.parent.mkdir(parents=True, exist_ok=True)
                sp.write_text(json.dumps(status_obj, indent=2) + "\n", encoding="utf-8")

            prio = repo / "scripts" / "global" / ".local" / "unite_factory" / "priorities.json"
            prio.write_text(
                json.dumps(
                    {
                        "order": ["behaviour:demo3_walk", "behaviour:other_bot_walk"],
                        "labels": {
                            "behaviour:demo3_walk": "demo3: walk",
                            "behaviour:other_bot_walk": "other_bot: walk",
                        },
                    },
                    indent=2,
                )
                + "\n",
                encoding="utf-8",
            )
            chars = repo / "scripts" / "global" / ".local" / "unite_factory" / "characters.json"
            chars_payload = {"characters": {"demo3": {"file": "a.fbx"}, "other_bot": {"file": "b.fbx"}}}
            chars.write_text(json.dumps(chars_payload, indent=2) + "\n", encoding="utf-8")

            result = M.remove(repo, "demo3")
            self.assertEqual(result["problems"], [])

            # cloud_runs
            self.assertEqual([p.name for p in (unite / "cloud_runs").iterdir()], ["other_bot_walk_20261217"])
            # behaviour_runs & pipeline
            self.assertEqual([p.name for p in (unite / "behaviour_runs").iterdir()], ["other_bot_stand_20261217"])
            self.assertEqual(
                [p.name for p in (repo / "scripts" / "global" / ".local" / "unite_pipeline").iterdir()],
                ["other_bot_stand_20261217"],
            )
            # factory_seeds, brains_cache, gcp/runs
            self.assertEqual([p.name for p in (unite / "factory_seeds").iterdir()], ["other_bot__stand"])
            self.assertFalse((unite / ".local" / "brains_cache" / "demo3").exists())
            self.assertTrue((unite / ".local" / "brains_cache" / "other_bot").is_dir())
            self.assertEqual(
                [p.name for p in (repo / "scripts" / "gcp" / "runs").iterdir()],
                ["factory_other_bot_stand_3"],
            )

            # history.json & runs.jsonl
            hist = json.loads((unite / "benchmarks" / "history.json").read_text(encoding="utf-8"))
            self.assertEqual([h["modelId"] for h in hist], ["other_bot"])
            speed_lines = (unite / "speed" / "runs.jsonl").read_text(encoding="utf-8").splitlines()
            self.assertEqual(len(speed_lines), 1)
            self.assertEqual(json.loads(speed_lines[0])["creature"], "other_bot")

            # charter, status, priorities, characters
            charter_data = json.loads(charter.read_text(encoding="utf-8"))
            self.assertNotIn("demo3", charter_data["characters"]["per_character"])
            self.assertEqual([r["id"] for r in charter_data["requests"]], ["mesh-other"])

            for sp in (
                repo / "scripts" / "global" / ".local" / "unite_factory" / "status.json",
                unite / ".local" / "factory" / "status.json",
            ):
                st = json.loads(sp.read_text(encoding="utf-8"))
                self.assertIsNone(st["now"])
                self.assertEqual(st["training"], [])
                self.assertEqual(st["factory"]["mode"], "idle")
                self.assertIsNone(st["factory"]["lanes"][0]["creature"])
                self.assertEqual(st["factory"]["lanes"][1]["creature"], "other_bot")
                self.assertEqual([q["id"] for q in st["queue"]], ["behaviour:other_bot_walk"])
                self.assertEqual([r["behaviour"] for r in st["results"]], ["other_bot_stand"])
                self.assertEqual([r["behaviour"] for r in st["recent"]], ["other_bot_stand"])
                self.assertEqual([r["id"] for r in st["requests"]], ["mesh-shared"])
                self.assertEqual(st["requests"][0]["characters"], ["other_bot"])

            prio_data = json.loads(prio.read_text(encoding="utf-8"))
            self.assertEqual(prio_data["order"], ["behaviour:other_bot_walk"])
            self.assertNotIn("behaviour:demo3_walk", prio_data["labels"])
            chars_data = json.loads(chars.read_text(encoding="utf-8"))
            self.assertEqual(list(chars_data["characters"].keys()), ["other_bot"])

            # Idempotent second pass
            self.assertEqual(M.remove(repo, "demo3")["removed"], [])


if __name__ == "__main__":
    unittest.main()
