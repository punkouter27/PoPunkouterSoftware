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
        self.assertIsNotNone(M.refusal("Worm"))
        self.assertIsNone(M.refusal("worm3"))
        self.assertEqual(M.main([M.R1, "--repo", str(HERE)]), 2)

    def test_removes_the_model_and_only_its_entries_in_the_crawl_style(self):
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp)
            creatures = repo / "docs" / "unite" / "creatures"
            gallery = repo / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "global" / "unite_gallery"
            (creatures / "worm3" / "meshes").mkdir(parents=True)
            (creatures / "worm3" / "contract.json").write_text("{}", encoding="utf-8")
            (creatures / M.R1).mkdir()
            (creatures / "INDEX.md").write_text(
                "| id |\n|---|\n| [unitree_r1_a5](./unitree_r1_a5/creature.xml) |\n| [worm3](./worm3/creature.xml) |\n",
                encoding="utf-8",
            )
            (gallery / "runtime").mkdir(parents=True)
            (gallery / "worm3").mkdir()
            for f in ("worm3.gif", "runtime/worm3.gen.js", "worm3/abc.gif", f"{M.R1}.gif"):
                (gallery / f).write_text("x", encoding="utf-8")
            both = {
                "creatures": [{"id": M.R1, "note": "R1 — twin"}, {"id": "worm3"}],
                "brains": [{"creature": "worm3"}],
            }
            (gallery / "gallery.json").write_text(
                json.dumps(both, indent=2, ensure_ascii=True) + "\n", encoding="utf-8"
            )
            (gallery.parent / "unite.json").write_text(
                json.dumps(both, indent=2, ensure_ascii=True) + "\n", encoding="utf-8"
            )

            result = M.remove(repo, "worm3")

            self.assertEqual(result["problems"], [])
            self.assertFalse((creatures / "worm3").exists())
            self.assertTrue((creatures / M.R1).is_dir(), "other models stay")
            self.assertNotIn("worm3", (creatures / "INDEX.md").read_text(encoding="utf-8"))
            self.assertIn(M.R1, (creatures / "INDEX.md").read_text(encoding="utf-8"))
            for f in ("worm3.gif", "runtime/worm3.gen.js", "worm3"):
                self.assertFalse((gallery / f).exists(), f)
            self.assertTrue((gallery / f"{M.R1}.gif").exists())
            text = (gallery.parent / "unite.json").read_text(encoding="utf-8")
            data = json.loads(text)
            self.assertEqual([c["id"] for c in data["creatures"]], [M.R1])
            self.assertEqual(data["brains"], [{"creature": "worm3"}], "published brains are kept")
            # written the way the crawl writes it: 2-space indent, ASCII escapes, final newline
            self.assertEqual(text, json.dumps(data, indent=2, ensure_ascii=True) + "\n")
            # a second run finds nothing left to do
            self.assertEqual(M.remove(repo, "worm3")["removed"], [])


if __name__ == "__main__":
    unittest.main()
