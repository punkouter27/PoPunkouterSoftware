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

    def test_spider_chair_cabinet_and_custom_mjcf_normalization(self):
        # 8-legged spider fills all 24 arachnid roles
        sp = ET.fromstring(P.spider_xml("spider8", 8))
        sp_joints = [j.get("name") for j in sp.find("worldbody").iter("joint")]
        self.assertEqual(len(sp_joints), 24)
        self.assertEqual(set(sp_joints), set(L.ARCHETYPE_ROLES["arachnid"]))

        # Chair is a 0-joint rigid object resting above z = 0 with a freejoint
        ch = ET.fromstring(P.chair_xml("wood_chair", armrests=True))
        self.assertEqual(len(list(ch.find("worldbody").iter("joint"))), 0)
        self.assertIsNone(ch.find("actuator"))
        self.assertEqual(len(ch.find("keyframe/key").get("qpos").split()), 7)

        # Cabinet has hinged doors + sliding drawer, with optional actuators
        cab_act = ET.fromstring(P.cabinet_xml("cab2", doors=2, actuated=True))
        self.assertEqual(len(list(cab_act.find("worldbody").iter("joint"))), 3)
        self.assertEqual(len(list(cab_act.find("actuator"))), 3)
        cab_pas = ET.fromstring(P.cabinet_xml("cab1", doors=1, actuated=False))
        self.assertEqual(len(list(cab_pas.find("worldbody").iter("joint"))), 2)
        self.assertIsNone(cab_pas.find("actuator"))

        # Custom MJCF normalizer strips floor planes, injects freejoint, and refuses <include> / external files
        raw = (
            '<mujoco><worldbody><geom type="plane"/>'
            '<body name="box"><geom type="box" size="0.2 0.2 0.2"/></body>'
            "</worldbody></mujoco>"
        )
        norm, root_name, warnings = P._normalize_mjcf_tree(raw, "my_box")
        self.assertEqual(root_name, "box")
        self.assertTrue(any("freejoint" in w for w in warnings))
        self.assertEqual(norm.find("option").get("gravity"), "0 0 -9.81")
        with self.assertRaises(P.BadInput):
            P._normalize_mjcf_tree(
                '<mujoco><include file="x.xml"/><worldbody><body name="a"/></worldbody></mujoco>', "bad"
            )
        with self.assertRaises(P.BadInput):
            P._normalize_mjcf_tree(
                '<mujoco><asset><mesh file="x.stl"/></asset><worldbody><body name="a"/></worldbody></mujoco>', "bad"
            )


if __name__ == "__main__":
    unittest.main()
