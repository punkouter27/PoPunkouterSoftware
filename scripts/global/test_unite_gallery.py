"""The gallery's and the live player's default commands follow unite/postures.json, so a new posture skill
cannot be forgotten again (supine_glute_bridge and supine_dead_bug were).

Run:  python -m pytest -q scripts/global/test_unite_gallery.py
"""

from __future__ import annotations

import json
import re
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import unite_gallery as ug  # noqa: E402

REPO = Path(__file__).resolve().parents[2]
SKILLS = json.loads((REPO / "unite" / "postures.json").read_text(encoding="utf-8"))["skills"]
SIM_JS = (REPO / "src" / "PoPunkouterSoftware.Client" / "wwwroot" / "js" / "unite" / "unite-sim.js").read_text(
    encoding="utf-8"
)


def _js_defaults() -> dict[str, list[float]]:
    block = SIM_JS[SIM_JS.index("export const POSTURE_COMMANDS") :]
    block = block[: block.index("\n});")]
    return {
        m.group(1): [float(x) for x in m.group(2).split(",")]
        for m in re.finditer(r"^  (\w+): \{\s*default: \[([^\]]+)\]", block, re.M)
    }


class PostureDefaultsTest(unittest.TestCase):
    def test_gallery_has_every_posture_skill_inside_its_command_range(self):
        self.assertEqual(set(ug._POSTURE_DEFAULT_CMD), set(SKILLS))
        for name, spec in SKILLS.items():
            vx, vy, wz = (float(x) for x in ug._default_cmd(name))
            cmd = spec["command"]
            self.assertTrue(cmd["vx"][0] <= vx <= cmd["vx"][1], name)
            self.assertTrue(cmd["vy"][0] <= vy <= cmd["vy"][1], name)
            self.assertEqual(wz, 0.0, name)

    def test_live_player_has_the_same_skills_and_defaults(self):
        js = _js_defaults()
        self.assertEqual(set(js), set(SKILLS), "unite-sim.js POSTURE_COMMANDS must list every posture skill")
        for name, cmd in js.items():
            self.assertEqual(cmd, [float(x) for x in ug._default_cmd(name)], name)

    def test_locomotion_default_cmd_stays_inside_trained_ranges(self):
        import tempfile

        vx_patrol = float(ug._default_cmd("crawl_patrol")[0])
        self.assertTrue(0.08 <= vx_patrol <= 0.15, f"crawl_patrol vx={vx_patrol}")
        vx_crawl = float(ug._default_cmd("crawl")[0])
        self.assertTrue(0.08 <= vx_crawl <= 0.15, f"crawl vx={vx_crawl}")
        self.assertEqual(ug._default_cmd("hold_centre"), ["0", "0", "0"])
        self.assertEqual(ug._default_cmd("walk"), ["0.5", "0", "0"])

        with tempfile.TemporaryDirectory() as tmp:
            onnx = Path(tmp) / "policy.onnx"
            onnx.write_bytes(b"")
            (Path(tmp) / "policy.training.json").write_text(
                json.dumps({"skill": {"command_ranges": {"vx": [-0.2, 0.2], "vy": [0.0, 0.0], "wz": [0.0, 0.0]}}}),
                encoding="utf-8",
            )
            self.assertEqual(ug._default_cmd("custom_crawl", onnx), ["0.15", "0", "0"])


class ReferenceStalenessTest(unittest.TestCase):
    CONTRACT = {"hashes": {"interface_sha256": "i" * 64, "physics_sha256": "p" * 64}}

    def test_a_reference_recorded_for_another_contract_is_recorded_again(self):
        import tempfile

        with tempfile.TemporaryDirectory() as tmp:
            ref = Path(tmp) / "x.ref.json"
            ref.write_text(json.dumps({"interface_sha256": "i" * 64, "physics_sha256": "p" * 64}), encoding="utf-8")
            self.assertFalse(ug.ref_is_stale(ref, self.CONTRACT))
            ref.write_text(json.dumps({"interface_sha256": "old", "physics_sha256": "p" * 64}), encoding="utf-8")
            self.assertTrue(ug.ref_is_stale(ref, self.CONTRACT), "re-certified brain: same ONNX, new interface hash")
            ref.write_text("not json", encoding="utf-8")
            self.assertTrue(ug.ref_is_stale(ref, self.CONTRACT))


if __name__ == "__main__":
    unittest.main()
