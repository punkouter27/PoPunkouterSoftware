"""Unit tests for the UNITE plug-in modules across rendering, compute, biomechanics, audio, ML, and pipelines."""

from __future__ import annotations

import json
import math
import re
import struct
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

import refresh_screenshots  # noqa: E402
import ue_import_skin  # noqa: E402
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
        self.assertEqual(env["envelope_version"], 3)
        self.assertEqual(env["terrain_slope_max_deg"], [0.0, 8.0])
        self.assertEqual(env["action_latency_ms"], [0.0, 25.0])
        self.assertEqual(env["base_payload_mass_frac"], [-0.05, 0.15])
        with self.assertRaises(ValueError):
            unite_curriculum.CurriculumConfig(demote_survival=0.9, promote_survival=0.5)

    def test_r1_hardware_model_bemf_backlash_and_thermal(self) -> None:
        # Contract-loaded 26-joint R1 respects small joint effort limits (head_yaw_joint = 0.86 Nm)
        r1 = unite_r1_hardware.R1HardwareModel(num_joints=26)
        self.assertLess(min(r1.joint_peak_torques_nm), 1.0)

        hw = unite_r1_hardware.R1HardwareModel(
            num_joints=4,
            spec=unite_r1_hardware.R1ActuatorSpec(peak_torque_nm=60.0),
        )
        # Backlash deadband keeps tiny moves at 0
        self.assertEqual(hw.apply_backlash([0.002, -0.002, 0.0, 0.0]), [0.0, 0.0, 0.0, 0.0])
        moved = hw.apply_backlash([0.1, -0.1, 0.0, 0.0])
        self.assertGreater(moved[0], 0.09)
        self.assertLess(moved[1], -0.09)
        # Motoring at max_speed rolls off to 0, while braking keeps peak_torque_nm
        clamped = hw.clamp_torques([60.0, 60.0, 60.0, 60.0], [0.0, 16.0, -16.0, 10.0], dt=0.02)
        self.assertAlmostEqual(clamped[0], 60.0, places=3)
        self.assertAlmostEqual(clamped[1], 0.0, places=3)
        self.assertAlmostEqual(clamped[2], 60.0, places=3)
        self.assertGreater(hw.saturation_events, 0)

        # Thermal rise + shutdown E-stop latch + peak history check
        hot_spec = unite_r1_hardware.R1ActuatorSpec(
            peak_torque_nm=60.0, thermal_rise_c_per_nm2_s=0.05, thermal_cool_c_per_s=0.1,
            derate_start_c=50.0, shutdown_c=60.0,
        )
        hot = unite_r1_hardware.R1HardwareModel(num_joints=2, spec=hot_spec)
        for _ in range(30):
            out = hot.clamp_torques([60.0, 0.0], [0.0, 0.0], dt=0.1)
        self.assertEqual(out[0], 0.0)
        self.assertTrue(hot.faulted[0])
        self.assertFalse(hot.report()["r43_thermal_ok"])

        # NaN request triggers zero-torque fault latch (never clamps to +peak)
        nan_hw = unite_r1_hardware.R1HardwareModel(num_joints=2, spec=unite_r1_hardware.R1ActuatorSpec())
        nan_out = nan_hw.clamp_torques([float("nan"), 10.0], [0.0, 0.0], dt=0.02)
        self.assertEqual(nan_out[0], 0.0)
        self.assertTrue(nan_hw.faulted[0])
        self.assertGreater(nan_hw.fault_events, 0)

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

    def test_onnx_quantization_drift_estimator(self) -> None:
        probes = [[0.123456, -0.75, 0.5, 0.0], [0.0, 1.0, -0.25, 0.333333]]
        fp16 = unite_onnx_bench.simulate_quantization_drift(probes, bits=16)
        int8 = unite_onnx_bench.simulate_quantization_drift(probes, bits=8)
        self.assertLess(fp16["max_abs_diff"], int8["max_abs_diff"])
        self.assertTrue(fp16["within_edge_budget"])
        # Exact IEEE-754 float16 check on small sub-1 value
        small = 0.001234567
        expected_err = abs(small - struct.unpack("<e", struct.pack("<e", small))[0])
        res_small = unite_onnx_bench.simulate_quantization_drift([[small]], bits=16)
        self.assertAlmostEqual(res_small["max_abs_diff"], round(expected_err, 7), places=7)
        with self.assertRaises(ValueError):
            unite_onnx_bench.simulate_quantization_drift(probes, bits=4)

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

    def test_screenshot_refresher_loads_catalog_targets(self) -> None:
        targets = refresh_screenshots.load_capture_targets()
        self.assertGreater(len(targets), 0)
        self.assertTrue(all(t["file"].endswith(".png") for t in targets))
        self.assertTrue(all("/" not in t["file"] and "\\" not in t["file"] for t in targets))

    def test_ui_shaders_and_creature_audio_polish_guardrails(self) -> None:
        client = REPO / "src" / "PoPunkouterSoftware.Client"
        player_dir = client / "Features" / "Global" / "Player"
        css = (player_dir / "UniteLivePlayer.razor.css").read_text(encoding="utf-8")
        self.assertIn("prefers-reduced-motion", css)
        self.assertIn("tabular-nums", css)
        self.assertIn("scaleX", (player_dir / "UniteLivePlayer.razor.cs").read_text(encoding="utf-8"))
        # Zero raw hex literals anywhere in UniteLivePlayer.razor.css (uses po-tokens.css variables)
        self.assertIsNone(re.search(r"#[0-9a-fA-F]{3,8}\b", css))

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
        sc = unite_curriculum.StagedCurriculum(start_stage=0, include_r43_stage=True)
        for _ in range(50):
            res = sc.step(survival_rate=0.95, falls_per_min=0.5)
        self.assertTrue(res["promoted"])
        self.assertEqual(sc.stage.index, 1)
        sc3 = unite_curriculum.StagedCurriculum(start_stage=3, include_r43_stage=True)
        self.assertEqual(sc3.stage.dr_scale, 1.0)
        self.assertFalse(sc3.stage.r1_hardware_fidelity)

        # Prioritized failure replay bank preserves per-corner diversity and round-trips JSON on disk
        bank = unite_rl_advisor.FailureReplayBank(max_entries=2)
        bank.record(unite_rl_advisor.FailureEpisode("push", "unitree_r1_a5", fell_at_sec=4.0, push_mps=0.8, seed=1))
        bank.record(unite_rl_advisor.FailureEpisode("rough", "unitree_r1_a5", fell_at_sec=0.8, rough_m=0.03, seed=2))
        bank.record(unite_rl_advisor.FailureEpisode("slope", "unitree_r1_a5", fell_at_sec=1.5, slope_deg=8.0, seed=3))
        self.assertEqual(len(bank.entries), 2)
        self.assertEqual(bank.entries[0].corner, "rough")
        with tempfile.TemporaryDirectory() as tmp:
            p = Path(tmp) / "bank.json"
            bank.save(p)
            reloaded = unite_rl_advisor.FailureReplayBank.load(p, max_entries=2)
            self.assertEqual(len(reloaded.entries), 2)
            self.assertEqual(reloaded.entries[0].corner, "rough")
        self.assertEqual(len(bank.sample(k=3, seed=7)), 3)

        # Training-curve convergence predictor enforces late-window stability & R41 env_steps
        log_csv = (
            "iter,env_steps,mean_return,fall_rate\n"
            "10,2500000,5.0,12.0\n"
            "20,5000000,12.0,8.0\n"
            "30,10000000,22.0,0.8\n"
            "40,12000000,35.0,0.4\n"
        )
        conv = unite_rl_advisor.predict_convergence(log_csv)
        self.assertTrue(conv["ok"])
        self.assertEqual(conv["status"], "converged")
        self.assertTrue(conv["recommend_early_stop"])

        # Premature early-step 0.0 falls must NOT trigger early stop
        early_csv = (
            "iter,env_steps,mean_return,fall_rate\n"
            "1,98304,10.0,0.0\n"
            "2,196608,20.0,0.0\n"
            "3,294912,30.0,0.0\n"
            "4,393216,40.0,0.0\n"
        )
        early = unite_rl_advisor.predict_convergence(early_csv)
        self.assertFalse(early["recommend_early_stop"])

        # UCB bandit explores untried arms then favors the highest-scoring preset
        tuner = unite_rl_advisor.UcbTuner()
        for _arm in unite_rl_advisor.DEFAULT_ARMS:
            pick = tuner.recommend()
            tuner.observe(pick.name, corners_passed=10 if pick.name == "cautious_r1" else 4, falls_per_min=0.2)
        self.assertEqual(tuner.recommend().name, "cautious_r1")


if __name__ == "__main__":
    unittest.main()
