"""Input checks of the UNITE tools service (server.py). Standard library only, as CI runs it before any install."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import server  # noqa: E402


class InputChecks(unittest.TestCase):
    def test_model_ids_match_what_the_live_player_serves(self) -> None:
        for good in ("spider6", "drawer_table", "w2"):
            self.assertRegex(good, server.ID_RE)
        for bad in ("Spider", "6legs", "a", "has-dash", "../x", "x" * 33):
            self.assertIsNone(server.ID_RE.match(bad), bad)

    def test_preset_args_are_built_from_known_kinds_only(self) -> None:
        self.assertEqual(server.preset_args({"kind": "spider", "legs": 6}), ["spider", "--legs", "6"])
        self.assertEqual(server.preset_args({"kind": "cabinet", "doors": 1, "passive": True}),
                         ["cabinet", "--doors", "1", "--passive"])
        with self.assertRaises(ValueError):
            server.preset_args({"kind": "--force"})
        with self.assertRaises(ValueError):
            server.preset_args({"kind": "worm", "segments": "3; rm"})

    def test_kind_and_category_fall_back_to_safe_values(self) -> None:
        self.assertEqual(server.safe_kind("quadruped"), "quadruped")
        self.assertEqual(server.safe_kind("--evil"), "free")
        self.assertEqual(server.safe_category("object"), "object")
        self.assertEqual(server.safe_category(None), "auto")
        # The smoke check refuses bad input before it touches the store or runs anything.
        ok = {"creature": "spider6", "skill": "gen_wave", "code": "x = 1", "spec": "{}"}
        for bad in ({"creature": "../etc"}, {"skill": "--force"}, {"code": ""}, {"spec": 3}):
            self.assertEqual(server.smoke_skill({**ok, **bad})[0], 400, bad)
        # Mark Complete takes only run files, from the GCS API, for a brain named <behaviour>_v<n>.
        gcs = "https://storage.googleapis.com/storage/v1/b/b/o/x?alt=media"
        pub = {"name": "spider_walk_v2", "sha": "a" * 64, "creature": "spider6", "token": "t",
               "files": {f: gcs for f in server.NEEDED_FILES}}
        self.assertIsNone(server.publish_problem(pub))
        for bad in ({"name": "../x_v1"}, {"sha": "zz"}, {"files": {"policy.onnx": gcs}},
                    {"files": {**pub["files"], "../../etc/passwd": gcs}},
                    {"files": {**pub["files"], "latest.pt": "https://evil.example/x"}},
                    {"before": "file:///etc/passwd"}, {"parent": "x"}, {"token": ""}):
            self.assertIsNotNone(server.publish_problem({**pub, **bad}), bad)

    def test_last_json_line_is_the_tool_summary(self) -> None:
        self.assertEqual(server.last_json('STEP: physics\n{"ok": true}\nnot json\n'), {"ok": True})
        self.assertIsNone(server.last_json("no summary here"))


if __name__ == "__main__":
    unittest.main()
