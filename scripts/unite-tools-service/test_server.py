"""Input checks of the UNITE tools service (server.py). Standard library only, as CI runs it before any install."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import server  # noqa: E402


class InputChecks(unittest.TestCase):
    def test_model_ids_match_what_the_live_player_serves(self) -> None:
        for good in ("demo_bot", "drawer_table", "w2"):
            self.assertRegex(good, server.ID_RE)
        for bad in ("Spider", "6legs", "a", "has-dash", "../x", "x" * 33):
            self.assertIsNone(server.ID_RE.match(bad), bad)

    def test_bad_input_is_refused_before_anything_runs(self) -> None:
        # The smoke check refuses bad input before it touches the store or runs anything.
        ok = {"creature": "demo_bot", "skill": "gen_wave", "code": "x = 1", "spec": "{}"}
        for bad in ({"creature": "../etc"}, {"skill": "--force"}, {"code": ""}, {"spec": 3}):
            self.assertEqual(server.smoke_skill({**ok, **bad})[0], 400, bad)
        # Mark Complete takes only run files, from the GCS API, for a brain named <behaviour>_v<n>.
        gcs = "https://storage.googleapis.com/storage/v1/b/b/o/x?alt=media"
        pub = {"name": "r1_walk_v2", "sha": "a" * 64, "creature": "unitree_r1_a5", "token": "t",
               "files": {f: gcs for f in server.NEEDED_FILES}}
        self.assertIsNone(server.publish_problem(pub))
        for bad in ({"name": "../x_v1"}, {"sha": "zz"}, {"files": {"policy.onnx": gcs}},
                    {"files": {**pub["files"], "../../etc/passwd": gcs}},
                    {"files": {**pub["files"], "latest.pt": "https://evil.example/x"}},
                    {"before": "file:///etc/passwd"}, {"parent": "x"}, {"token": ""}):
            self.assertIsNotNone(server.publish_problem({**pub, **bad}), bad)
        # Delete model unpublishes only a cloud model's brains: never a built-in model's, never a bad id.
        for bad in ({"creature": "unitree_r1_a5"}, {"creature": "../x"}, {"creature": ""}, {}):
            self.assertEqual(server.remove_brains(bad)[0], 400, bad)

    def test_last_json_line_is_the_tool_summary(self) -> None:
        self.assertEqual(server.last_json('STEP: physics\n{"ok": true}\nnot json\n'), {"ok": True})
        self.assertIsNone(server.last_json("no summary here"))


if __name__ == "__main__":
    unittest.main()
