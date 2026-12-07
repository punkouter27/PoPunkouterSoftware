"""Unit tests for the UNITE plug-in modules across rendering, compute, biomechanics, audio, ML, and pipelines."""

from __future__ import annotations

import json
import math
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
import unite_mcap  # noqa: E402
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
            # Required unite-sim.js terrain metadata fields
            for key in ("base_m", "off_z_m", "group", "rgba"):
                self.assertIn(key, meta)
            self.assertEqual(len(meta["rgba"]), 4)
            self.assertEqual(Path(res["bin"]).stat().st_size, 17 * 17 * 2)
            # Valid single-root XML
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
        # Path traversal refusal
        with self.assertRaises(ValueError):
            unite_ue_export.resolve_creature_dir("../evil")
        with self.assertRaises(ValueError):
            ue_import_skin.resolve_creature("../evil")
        # R21: non-hardware creature with "r1" substring is not treated as hardware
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
        # Truncated GLB raises ValueError
        with self.assertRaises(ValueError):
            unite_asset_opt.parse_glb(raw_glb[:-2])

    def test_mcap_roundtrip_and_r43_sim_real_diff(self) -> None:
        sim_frames = [
            {"time": 0.0, "qpos": [0, 0, 0.8, 1, 0, 0, 0, 0.1, -0.2], "peakTorqueRatio": 0.4, "fell": False},
            {"time": 0.02, "qpos": [0, 0, 0.8, 1, 0, 0, 0, 0.15, -0.18], "peakTorqueRatio": 0.5, "fell": False},
        ]
        # Real R1 log has actuated joints only (no 7-DoF root), shifted by 0.02 rad (~1.15 deg < 5 deg)
        real_frames = [
            {"time": 0.0, "qpos": [0.12, -0.21], "peakTorqueRatio": 0.4, "fell": False},
            {"time": 0.02, "qpos": [0.17, -0.17], "peakTorqueRatio": 0.5, "fell": False},
        ]
        blob = unite_mcap.encode_mcap("unitree_r1_a5", "walk_v1", sim_frames)
        decoded = unite_mcap.decode_mcap(blob)
        self.assertEqual(len(decoded), 2)
        # Default R43 min_ticks=500 refuses 2-tick logs
        short_diff = unite_mcap.sim_real_diff_deg(decoded, real_frames)
        self.assertFalse(short_diff["pass_r43"])
        # Explicit min_ticks=2 passes with aligned 9-vs-2 joint slices
        diff = unite_mcap.sim_real_diff_deg(decoded, real_frames, min_ticks=2)
        self.assertTrue(diff["pass_r43"])
        self.assertLess(diff["max_deg"], 2.0)

        # Empty logs MUST fail R43 (never false-pass)
        self.assertFalse(unite_mcap.sim_real_diff_deg([], [])["pass_r43"])
        # NaN fails R43
        nan_real = [{"time": 0.0, "qpos": [float("nan"), -0.2]}]
        self.assertFalse(unite_mcap.sim_real_diff_deg(decoded, nan_real, min_ticks=1)["pass_r43"])
        # Large divergence (> 10 deg) fails R43
        bad_real = [{"time": 0.0, "qpos": [0.1 + math.radians(12.0), -0.2]}]
        bad_diff = unite_mcap.sim_real_diff_deg(decoded, bad_real, min_ticks=1)
        self.assertFalse(bad_diff["pass_r43"])

    def test_ui_shaders_and_creature_audio_polish_guardrails(self) -> None:
        client = REPO / "src" / "PoPunkouterSoftware.Client"
        player_dir = client / "Features" / "Global" / "Player"
        css = (player_dir / "UniteLivePlayer.razor.css").read_text(encoding="utf-8")
        self.assertIn("prefers-reduced-motion", css)
        self.assertIn("tabular-nums", css)
        self.assertIn(".ul-stat-grid", css)
        self.assertIn(".ul-hud-cam", css)
        self.assertIn("flex-wrap: wrap", css)
        self.assertIn("scaleX", (player_dir / "UniteLivePlayer.razor.cs").read_text(encoding="utf-8"))
        # Zero raw hex literals anywhere in UniteLivePlayer.razor.css (uses po-tokens.css variables)
        self.assertIsNone(re.search(r"#[0-9a-fA-F]{3,8}\b", css))

        # Verify layout-thrashing CSS transitions stay eliminated across core chrome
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

        shaders = (client / "wwwroot" / "js" / "unite" / "unite-shaders.js").read_text(encoding="utf-8")
        for sym in (
            "createHologramGhostMaterial",
            "createAnalyticalFloorMaterial",
            "FluidFloorSystem",
            "GlassRefractionProps",
            "ParticleAndVolumetricFx",
            "uRoughness",
            "uSlopeAdvect",
            "uPelvisPos",
            "uPulseDir",
            "aHeat",
        ):
            self.assertIn(sym, shaders)

        worklet = (client / "wwwroot" / "js" / "unite" / "unite-audio-worklet.js").read_text(encoding="utf-8")
        for token in ("go2", "spider", "worm", "zombie", "avian", "primate", "this.grains", "bubbleEnv", "thermalNorm"):
            self.assertIn(token, worklet)
        audio = (client / "wwwroot" / "js" / "unite" / "unite-audio.js").read_text(encoding="utf-8")
        self.assertIn("doppler", audio)

    def test_phase1_browser_modules_and_step5_wiring(self) -> None:
        client = REPO / "src" / "PoPunkouterSoftware.Client"
        unite_js = client / "wwwroot" / "js" / "unite"
        for name, symbol in (
            ("unite-camera-director.js", "CameraDirector"),
            ("unite-strain-overlay.js", "StrainAndScuffOverlay"),
            ("unite-saliency.js", "computePolicySaliency"),
            ("unite-eval-pool.js", "runPolarPushSweep"),
        ):
            text = (unite_js / name).read_text(encoding="utf-8")
            self.assertIn(symbol, text)
        live = (unite_js / "unite-live.js").read_text(encoding="utf-8")
        for fn in ("setCameraMode", "setStrainOverlay", "pushDirection", "runPolarPushEnvelope", "runSaliencyProbe"):
            self.assertIn(f"export async function {fn}" if "run" in fn else f"export function {fn}", live)
        css = (client / "Features" / "Global" / "Player" / "UniteLivePlayer.razor.css").read_text(encoding="utf-8")
        self.assertIsNone(re.search(r"#[0-9a-fA-F]{3,8}\b", css))

    def test_rl_gpu_rollout_risk_ordering(self) -> None:
        # Track 1: Zero-copy GPU rollout hooks & opt-in early-stop watchdog exist in trainer + Warp env
        warp_src = (TOOLS / "unite_warp_env.py").read_text(encoding="utf-8")
        self.assertIn("def reset_tensor(", warp_src)
        self.assertIn("def step_tensor(", warp_src)
        train_src = (TOOLS / "unite_train.py").read_text(encoding="utf-8")
        self.assertIn("use_gpu_rollout", train_src)
        self.assertIn("set_to_none=True", train_src)
        self.assertIn("--early-stop", train_src)

        # Track 2: Risk-ordered eval-corner scheduler in unite-eval-pool.js
        pool_js = (
            REPO / "src" / "PoPunkouterSoftware.Client" / "wwwroot" / "js" / "unite" / "unite-eval-pool.js"
        ).read_text(encoding="utf-8")
        self.assertIn("orderCornersByRisk", pool_js)
        self.assertIn("failFast", pool_js)

        # Track 3: browser edge-autonomy module exports its building blocks
        auto_js = (
            REPO / "src" / "PoPunkouterSoftware.Client" / "wwwroot" / "js" / "unite" / "unite-autonomy.js"
        ).read_text(encoding="utf-8")
        for sym in ("ActuatorSafetyFilter", "WorkingMemoryBlackboard", "OnlineSurfaceEstimator", "DwaVelocityPlanner"):
            self.assertIn(sym, auto_js)


if __name__ == "__main__":
    unittest.main()
