"""Unit tests for the UNITE plug-in modules across rendering, compute, biomechanics, audio, ML, and pipelines."""

from __future__ import annotations

import json
import math
import sys
import tempfile
import unittest
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
TOOLS = REPO / "docs" / "unite" / "tools"
SCRIPTS_GLOBAL = REPO / "scripts" / "global"
for p in (str(TOOLS), str(SCRIPTS_GLOBAL)):
    if p not in sys.path:
        sys.path.insert(0, p)

import refresh_screenshots  # noqa: E402
import unite_asset_opt  # noqa: E402
import unite_curriculum  # noqa: E402
import unite_mcap  # noqa: E402
import unite_onnx_bench  # noqa: E402
import unite_pcg  # noqa: E402
import unite_r1_hardware  # noqa: E402
import unite_rl_advisor  # noqa: E402
import unite_ue_export  # noqa: E402


class UnitePluginsTests(unittest.TestCase):
    def test_pcg_arena_generation_and_flexcomp(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            res = unite_pcg.export_arena_bundle("stairs", Path(tmp), seed=42, n=17)
            self.assertTrue(res["ok"])
            meta = json.loads(Path(res["meta"]).read_text(encoding="utf-8"))
            self.assertEqual(meta["preset"], "stairs")
            self.assertEqual(meta["ue5_pcg"]["schema"], "unite.ue5.pcg.v1")
            xml = Path(res["flexcomp"]).read_text(encoding="utf-8")
            self.assertIn("unite_cloth_garment", xml)
            self.assertIn("unite_r1_safety_tether", xml)

    def test_adaptive_curriculum_promotes_and_demotes(self) -> None:
        cur = unite_curriculum.AdaptiveCurriculum(num_envs=4)
        start = cur.mean_scale
        for _ in range(12):
            cur.update([True, True, True, True])
        self.assertGreater(cur.mean_scale, start)
        high = cur.mean_scale
        for _ in range(25):
            cur.update([False, False, False, False])
        self.assertLess(cur.mean_scale, high)
        env = cur.envelope_for_scale(1.0)
        self.assertEqual(env["slope_max_deg"], 8.0)
        self.assertEqual(env["action_latency_ms"], 25.0)

    def test_r1_hardware_model_bemf_backlash_and_thermal(self) -> None:
        hw = unite_r1_hardware.R1HardwareModel(num_joints=4)
        # Backlash deadband keeps tiny moves at 0
        self.assertEqual(hw.apply_backlash([0.002, -0.002, 0.0, 0.0]), [0.0, 0.0, 0.0, 0.0])
        moved = hw.apply_backlash([0.1, -0.1, 0.0, 0.0])
        self.assertGreater(moved[0], 0.09)
        self.assertLess(moved[1], -0.09)
        # High speed clamps torque via BEMF curve
        clamped = hw.clamp_torques([88.0, 88.0, 88.0, 88.0], [0.0, 16.0, 16.0, 16.0], dt=0.02)
        self.assertAlmostEqual(clamped[0], 88.0, places=3)
        self.assertLess(clamped[1], 20.0)
        self.assertGreater(hw.saturation_events, 0)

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
            self.assertEqual(pcg["preset"], "court")

    def test_onnx_quantization_drift_estimator(self) -> None:
        probes = [[0.123456, -0.75, 0.5, 0.0], [0.0, 1.0, -0.25, 0.333333]]
        fp16 = unite_onnx_bench.simulate_quantization_drift(probes, bits=16)
        int8 = unite_onnx_bench.simulate_quantization_drift(probes, bits=8)
        self.assertLess(fp16["max_abs_diff"], int8["max_abs_diff"])
        self.assertTrue(fp16["within_edge_budget"])

    def test_glb_asset_optimizer_preserves_r47_bones(self) -> None:
        doc = {
            "asset": {"version": "2.0"},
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
            self.assertEqual(res["bones_count"], 2)
            self.assertEqual(res["missing_bones"], [])
            self.assertGreater(res["bytes_saved"], 1500)

    def test_mcap_roundtrip_and_r43_sim_real_diff(self) -> None:
        sim_frames = [
            {"time": 0.0, "qpos": [0, 0, 0.8, 1, 0, 0, 0, 0.1, -0.2], "peakTorqueRatio": 0.4, "fell": False},
            {"time": 0.02, "qpos": [0, 0, 0.8, 1, 0, 0, 0, 0.15, -0.18], "peakTorqueRatio": 0.5, "fell": False},
        ]
        # Real R1 shifted by 0.02 rad (~1.15 deg < 5 deg R43 gate)
        real_frames = [
            {"time": 0.0, "qpos": [0, 0, 0.8, 1, 0, 0, 0, 0.12, -0.21], "peakTorqueRatio": 0.4, "fell": False},
            {"time": 0.02, "qpos": [0, 0, 0.8, 1, 0, 0, 0, 0.17, -0.17], "peakTorqueRatio": 0.5, "fell": False},
        ]
        blob = unite_mcap.encode_mcap("unitree_r1_a5", "walk_v1", sim_frames)
        decoded = unite_mcap.decode_mcap(blob)
        self.assertEqual(len(decoded), 2)
        diff = unite_mcap.sim_real_diff_deg(decoded, real_frames)
        self.assertTrue(diff["pass_r43"])
        self.assertLess(diff["max_deg"], 2.0)

        # Large divergence (> 10 deg) fails R43
        bad_real = [{"time": 0.0, "qpos": [0, 0, 0.8, 1, 0, 0, 0, 0.1 + math.radians(12.0), -0.2]}]
        bad_diff = unite_mcap.sim_real_diff_deg(decoded, bad_real)
        self.assertFalse(bad_diff["pass_r43"])

    def test_screenshot_refresher_loads_catalog_targets(self) -> None:
        targets = refresh_screenshots.load_capture_targets()
        self.assertGreater(len(targets), 0)
        self.assertTrue(all(t["file"].endswith(".png") for t in targets))

    def test_ui_shaders_and_creature_audio_polish_guardrails(self) -> None:
        client = REPO / "src" / "PoPunkouterSoftware.Client"
        player_dir = client / "Features" / "Global" / "Player"
        css = (player_dir / "UniteLivePlayer.razor.css").read_text(encoding="utf-8")
        self.assertIn("prefers-reduced-motion", css)
        self.assertIn("tabular-nums", css)
        self.assertIn("scaleX", (player_dir / "UniteLivePlayer.razor.cs").read_text(encoding="utf-8"))
        # Zero raw hex literals inside UniteLivePlayer.razor.css (uses po-tokens.css variables)
        self.assertNotIn("#1b1e24", css)
        self.assertNotIn("#e8ecf2", css)

        shaders = (client / "wwwroot" / "js" / "unite" / "unite-shaders.js").read_text(encoding="utf-8")
        for sym in (
            "createHologramGhostMaterial",
            "createAnalyticalFloorMaterial",
            "FluidFloorSystem",
            "GlassRefractionProps",
            "ParticleAndVolumetricFx",
        ):
            self.assertIn(sym, shaders)

        worklet = (client / "wwwroot" / "js" / "unite" / "unite-audio-worklet.js").read_text(encoding="utf-8")
        for creature_key in ("go2", "spider", "worm", "zombie"):
            self.assertIn(creature_key, worklet)

    def test_staged_curriculum_failure_replay_convergence_and_ucb(self) -> None:
        # 5-stage curriculum progresses cleanly through full R37 real-Earth v2 (stage 3) to R43 polish (stage 4)
        sc = unite_curriculum.StagedCurriculum(start_stage=0, include_r43_stage=True)
        for _ in range(50):
            res = sc.step(survival_rate=0.95, falls_per_min=0.5)
        self.assertTrue(res["promoted"])
        self.assertEqual(sc.stage.index, 1)
        sc3 = unite_curriculum.StagedCurriculum(start_stage=3, include_r43_stage=True)
        self.assertEqual(sc3.stage.dr_scale, 1.0)
        self.assertFalse(sc3.stage.r1_hardware_fidelity)

        # Prioritized failure replay bank keeps hardest failures and round-trips JSON
        bank = unite_rl_advisor.FailureReplayBank(max_entries=2)
        bank.record(unite_rl_advisor.FailureEpisode("push", "unitree_r1_a5", fell_at_sec=4.0, push_mps=0.8))
        bank.record(unite_rl_advisor.FailureEpisode("rough", "unitree_r1_a5", fell_at_sec=0.8, rough_m=0.03))
        bank.record(unite_rl_advisor.FailureEpisode("slope", "unitree_r1_a5", fell_at_sec=1.5, slope_deg=8.0))
        self.assertEqual(len(bank.entries), 2)
        self.assertEqual(bank.entries[0].corner, "rough")
        self.assertEqual(len(bank.sample(k=3, seed=7)), 3)

        # Training-curve convergence predictor detects improving & converged runs
        log_csv = (
            "iter,mean_return,fall_rate\n"
            "10,5.0,12.0\n"
            "20,12.0,8.0\n"
            "30,22.0,4.0\n"
            "40,35.0,0.4\n"
        )
        conv = unite_rl_advisor.predict_convergence(log_csv)
        self.assertTrue(conv["ok"])
        self.assertEqual(conv["status"], "converged")
        self.assertTrue(conv["recommend_early_stop"])

        # UCB bandit explores untried arms then favors the highest-scoring preset
        tuner = unite_rl_advisor.UcbTuner()
        for _arm in unite_rl_advisor.DEFAULT_ARMS:
            pick = tuner.recommend()
            tuner.observe(pick.name, corners_passed=10 if pick.name == "cautious_r1" else 4, falls_per_min=0.2)
        self.assertEqual(tuner.recommend().name, "cautious_r1")


if __name__ == "__main__":
    unittest.main()
