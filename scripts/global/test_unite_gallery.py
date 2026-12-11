"""The gallery's and the live player's default commands follow docs/unite/postures.json, so a new posture skill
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
SKILLS = json.loads((REPO / "docs" / "unite" / "postures.json").read_text(encoding="utf-8"))["skills"]
SIM_JS = (REPO / "src" / "PoPunkouterSoftware.Client" / "wwwroot" / "js" / "unite" / "unite-sim.js").read_text(encoding="utf-8")


def _js_defaults() -> dict[str, list[float]]:
    block = SIM_JS[SIM_JS.index("export const POSTURE_COMMANDS"):]
    block = block[:block.index("\n});")]
    return {m.group(1): [float(x) for x in m.group(2).split(",")]
            for m in re.finditer(r"^  (\w+): \{\s*default: \[([^\]]+)\]", block, re.M)}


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


if __name__ == "__main__":
    unittest.main()
