"""Unit tests for docs/unite/tools/unite_primitive.py: the MJCF of a creature made from code (no MuJoCo needed)."""

from __future__ import annotations

import sys
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
TOOLS = REPO / "docs" / "unite" / "tools"
if str(TOOLS) not in sys.path:
    sys.path.insert(0, str(TOOLS))

import pocontract_lib as L  # noqa: E402
import unite_primitive as P  # noqa: E402


class WormXmlTests(unittest.TestCase):
    def test_every_size_is_a_chain_of_capsules_on_the_worm_socket(self):
        worm_roles = set(L.ARCHETYPE_ROLES["worm"])
        for n in range(P.MIN_SEGMENTS, P.MAX_SEGMENTS + 1):
            root = ET.fromstring(P.worm_xml(f"worm{n}", n))
            bodies = [b.get("name") for b in root.iter("body")]
            self.assertEqual(bodies, [f"seg{i}" for i in range(n)])
            joints = [j.get("name") for j in root.find("worldbody").iter("joint")]
            self.assertEqual(joints, [f"seg{i}_{a}" for i in range(1, n) for a in ("pitch", "yaw")])
            # every joint is a role of the worm archetype, so the contract maps all of them (none PD-held)
            self.assertLessEqual(set(joints), worm_roles)
            self.assertEqual([L.auto_role(j, "worm") for j in joints], joints)
            # one position servo per joint, and a home keyframe with a value for every qpos (7 for the free root)
            self.assertEqual([a.get("joint") for a in root.find("actuator")], joints)
            self.assertEqual(len(root.find("keyframe/key").get("qpos").split()), 7 + len(joints))
            # shapes only: capsules for the segments and two eyes that never collide; no mesh anywhere
            self.assertEqual(sum(g.get("type") == "capsule" for g in root.iter("geom")), n)
            self.assertIsNone(root.find("asset"))
            self.assertEqual(root.find("option").get("gravity"), "0 0 -9.81")

    def test_the_largest_worm_fills_the_socket(self):
        root = ET.fromstring(P.worm_xml("worm7", P.MAX_SEGMENTS))
        self.assertEqual(len(list(root.find("worldbody").iter("joint"))), len(L.ARCHETYPE_ROLES["worm"]))


if __name__ == "__main__":
    unittest.main()
