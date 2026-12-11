"""Unit tests for the UNITE plug-in modules (PCG, UE5 export, GLB optimizer, UI CSS guardrails, GPU rollout)."""

from __future__ import annotations

import json
import re
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
TOOLS = REPO / "docs" / "unite" / "tools"
SCRIPTS_GLOBAL = REPO / "scripts" / "global"
for p in (str(TOOLS), str(SCRIPTS_GLOBAL)):
    if p not in sys.path:
        sys.path.insert(0, p)

import ue_import_skin  # noqa: E402
import unite_asset_opt  # noqa: E402
import unite_pcg  # noqa: E402
import unite_ue_export  # noqa: E402


class UnitePluginsTests(unittest.TestCase):
    def test_pcg_arena_generation_and_flexcomp(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            res = unite_pcg.export_arena_bundle("stairs", Path(tmp), seed=42, n=17)
            self.assertTrue(res["ok"])
            meta = json.loads(Path(res["meta"]).read_text(encoding="utf-8"))
            self.assertEqual(meta["preset"], "stairs")
            self.assertEqual(meta["ue5_pcg"]["schema"], "unite.ue5.pcg.v1")
            for key in ("base_m", "off_z_m", "group", "rgba"):
                self.assertIn(key, meta)
            self.assertEqual(len(meta["rgba"]), 4)
            self.assertEqual(Path(res["bin"]).stat().st_size, 17 * 17 * 2)
            xml_text = Path(res["flexcomp"]).read_text(encoding="utf-8")
            root = ET.fromstring(xml_text)
            self.assertEqual(root.tag, "mujoco")
            self.assertIn("unite_cloth_garment", xml_text)
            self.assertIn("unite_r1_safety_tether", xml_text)
            self.assertNotIn('stiffness="12.0"', xml_text)
            with self.assertRaises(ValueError):
                unite_pcg.build_arena_spec("rocky", n=1)

    def test_ue5_rendering_metasounds_and_pcg_presets(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            res = unite_ue_export.export_ue5_presets("unitree_r1_a5", Path(tmp), arena_preset="court")
            self.assertTrue(res["ok"])
            render = json.loads(Path(res["rendering"]).read_text(encoding="utf-8"))
            audio = json.loads(Path(res["metasounds"]).read_text(encoding="utf-8"))
            pcg = json.loads(Path(res["pcg"]).read_text(encoding="utf-8"))
            self.assertEqual(render["megalights"]["r.MegaLights.Enable"], 1)
            self.assertEqual(render["lumen_lite"]["r.DynamicGlobalIlluminationMethod"], 1)
            self.assertTrue(audio["grain_player"]["enable_servo_whine"])
            self.assertIn("left_foot", audio["footsteps"]["contact_sites"])
            self.assertEqual(pcg["preset"], "court")
        with self.assertRaises(ValueError):
            unite_ue_export.resolve_creature_dir("../evil")
        with self.assertRaises(ValueError):
            ue_import_skin.resolve_creature("../evil")
        fake_render = unite_ue_export.build_ue5_rendering_preset("runner1", {"kind": "humanoid"})
        self.assertAlmostEqual(fake_render["material_instance"]["metallic_scalar"], 0.05)

    def test_glb_asset_optimizer_preserves_r47_bones(self) -> None:
        doc = {
            "asset": {"version": "2.0", "extras": {"unite": {"contract_version": 3}}},
            "extras": {"editor_bloat": "x" * 2048},
            "nodes": [{"name": "pelvis", "extras": {"note": "strip"}}, {"name": "left_hip"}],
            "skins": [{"joints": [0, 1]}],
        }
        raw_glb = unite_asset_opt.pack_glb(doc, b"\x01\x02\x03\x04")
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp) / "skin.glb"
            dst = Path(tmp) / "skin.opt.glb"
            src.write_bytes(raw_glb)
            res = unite_asset_opt.optimize_skin_glb(src, dst, use_external_gltf_transform=False)
            self.assertTrue(res["ok"])
            self.assertTrue(res["unite_extras_preserved"])
            self.assertEqual(res["bones_count"], 2)
            self.assertEqual(res["missing_bones"], [])
            self.assertGreater(res["bytes_saved"], 1500)
        with self.assertRaises(ValueError):
            unite_asset_opt.parse_glb(raw_glb[:-2])

    def test_ui_player_and_chrome_css_guardrails(self) -> None:
        client = REPO / "src" / "PoPunkouterSoftware.Client"
        player_dir = client / "Features" / "Global" / "Player"
        css = (player_dir / "UniteLivePlayer.razor.css").read_text(encoding="utf-8")
        self.assertIn("prefers-reduced-motion", css)
        self.assertIn("tabular-nums", css)
        self.assertIn("flex-wrap: wrap", css)
        self.assertIsNone(re.search(r"#[0-9a-fA-F]{3,8}\b", css))

        boot_css = (client / "wwwroot" / "css" / "boot.css").read_text(encoding="utf-8")
        self.assertNotIn("transition: width", boot_css)
        self.assertIn("scaleX(", boot_css)
        layout_css = (client / "Layout" / "MainLayout.razor.css").read_text(encoding="utf-8")
        self.assertNotIn("transition: top", layout_css)
        self.assertIn("translateY(", layout_css)
        skel_css = (client / "Features" / "Shared" / "LoadingSkeleton.razor.css").read_text(encoding="utf-8")
        self.assertNotIn("background-position-x", skel_css)
        self.assertIn("translateX(", skel_css)
        bars_css = (client / "Features" / "Azure" / "MetricBars.razor.css").read_text(encoding="utf-8")
        self.assertNotIn("transition: width", bars_css)

    def test_rl_gpu_rollout_hooks(self) -> None:
        warp_src = (TOOLS / "unite_warp_env.py").read_text(encoding="utf-8")
        self.assertIn("def reset_tensor(", warp_src)
        self.assertIn("def step_tensor(", warp_src)
        train_src = (TOOLS / "unite_train.py").read_text(encoding="utf-8")
        self.assertIn("use_gpu_rollout", train_src)
        self.assertIn("set_to_none=True", train_src)
        self.assertIn("--early-stop", train_src)


if __name__ == "__main__":
    unittest.main()
