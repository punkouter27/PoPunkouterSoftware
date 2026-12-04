"""UNITE Unreal Engine 5 Rendering (Lumen Lite + MegaLights), MetaSounds Grain Player, and PCG Export Presets.

Generates declarative UE5 integration presets from any UNITE creature's `contract.json` so Step 6
(`BrainRepoExporter`) and `ue_import_skin.py` automatically configure:
  1. `ue_rendering_preset.json`: Lumen Lite GI + MegaLights shadow/material instance defaults,
  2. `ue_metasounds_preset.json`: MetaSounds Grain Player parameters wired to foot contact sites/bodies & joint speed,
  3. `ue_pcg_arena.json`: Matched PCG arena descriptor (from `unite_pcg.py`).
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path
from typing import Any

TOOLS_DIR = Path(__file__).resolve().parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

from unite_pcg import ARENA_PRESETS, build_arena_spec, build_ue5_pcg_descriptor  # noqa: E402

UNITE = TOOLS_DIR.parent
CREATURES = UNITE / "creatures"
_VALID_CREATURE_ID = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$")


def resolve_creature_dir(creature_id: str) -> Path:
    """Safely resolve a UNITE creature folder under `CREATURES` (prevents path traversal)."""
    if not _VALID_CREATURE_ID.fullmatch(creature_id or ""):
        raise ValueError(f"Invalid UNITE creature id: {creature_id!r}")
    root = CREATURES.resolve()
    target = (root / creature_id).resolve()
    if not target.is_relative_to(root) or target == root:
        raise ValueError(f"Creature path escapes UNITE creatures root: {creature_id!r}")
    return target


def _is_hardware_creature(contract: dict[str, Any]) -> bool:
    """Detect physical robot hardware from the contract (R21: never sniff creature names)."""
    hw = contract.get("hardware")
    return isinstance(hw, dict) and bool(hw)


def build_ue5_rendering_preset(creature_id: str, contract: dict[str, Any]) -> dict[str, Any]:
    """Lumen Lite + MegaLights material/lighting parity profile for Unreal consumer repos."""
    kind = contract.get("kind", "humanoid")
    is_hardware = _is_hardware_creature(contract)
    return {
        "schema": "unite.ue5.rendering.v1",
        "creature": creature_id,
        "kind": kind,
        "lumen_lite": {
            "r.DynamicGlobalIlluminationMethod": 1,
            "r.Lumen.HardwareRayTracing": 0,
            "r.Lumen.ScreenProbeGather.ScreenTraces": 1,
            "r.Lumen.DiffuseIndirect.Allow": 1,
            "r.Lumen.Reflections.Allow": 1,
        },
        "megalights": {
            "r.MegaLights.Enable": 1,
            "r.MegaLights.MaxLightsPerPixel": 16,
            "cast_dynamic_shadows": True,
            "virtual_shadow_maps": True,
        },
        "material_instance": {
            "parent": "/Game/UNITE/Materials/M_UNITE_PBR_Base",
            "roughness_scalar": 0.38 if is_hardware else 0.58,
            "metallic_scalar": 0.45 if is_hardware else 0.05,
            "contact_ao_intensity": 0.85,
            "emissive_stress_param": "TorqueStressRatio",
        },
    }


def build_ue5_metasounds_preset(creature_id: str, contract: dict[str, Any]) -> dict[str, Any]:
    """MetaSounds Grain Player & procedural footstep/servo contact telemetry mapping."""
    morph = contract.get("morphology") or {}
    sites = morph.get("sites") or {}
    if isinstance(sites, dict):
        site_names = [str(k) for k in sites]
    else:
        site_names = [str(s.get("name", "")) for s in sites if isinstance(s, dict) and s.get("name")]
    foot_sites = [s for s in site_names if any(k in s.lower() for k in ("foot", "toe", "paw", "calf"))]

    joints = morph.get("joints") or []
    roles = [str(j.get("role")) for j in joints if isinstance(j, dict) and j.get("role")]
    foot_roles = [r for r in roles if any(k in r.lower() for k in ("ankle", "foot", "calf"))]
    contact_targets = foot_sites or foot_roles
    if not contact_targets and contract.get("kind") != "worm":
        contact_targets = roles[:4]

    is_robot = _is_hardware_creature(contract) or contract.get("kind") == "quadruped"
    return {
        "schema": "unite.ue5.metasounds.v1",
        "creature": creature_id,
        "metasound_source": "/Game/UNITE/Audio/MS_UNITE_PhysicsGrainPlayer",
        "grain_player": {
            "enable_servo_whine": is_robot,
            "base_pitch_hz": 180.0 if is_robot else 95.0,
            "grain_rate_hz": 24.0,
            "grain_duration_ms": 42.0,
            "pitch_from_mean_joint_vel": {"min_rad_s": 0.2, "max_rad_s": 10.0, "semitone_span": 14.0},
            "gain_from_torque_ratio": {"threshold": 0.15, "max_db": -8.0},
        },
        "footsteps": {
            "contact_sites": foot_sites,
            "contact_roles": contact_targets,
            "impact_impulse_threshold_n": 35.0,
            "surface_switch_param": "SurfaceType",
            "surfaces": ["lab", "court", "track", "rocky", "soft_mat"],
            "spatialization": {"hrtf": True, "attenuation_radius_m": 18.0},
        },
    }


def export_ue5_presets(creature_id: str, out_dir: Path, arena_preset: str = "court") -> dict[str, Any]:
    cdir = resolve_creature_dir(creature_id)
    contract_path = cdir / "contract.json"
    if not contract_path.is_file():
        raise FileNotFoundError(f"No UNITE contract at {contract_path}")
    contract = json.loads(contract_path.read_text(encoding="utf-8"))
    out_dir.mkdir(parents=True, exist_ok=True)

    render_path = out_dir / "ue_rendering_preset.json"
    audio_path = out_dir / "ue_metasounds_preset.json"
    pcg_path = out_dir / "ue_pcg_arena.json"

    render_path.write_text(
        json.dumps(build_ue5_rendering_preset(creature_id, contract), indent=2) + "\n", encoding="utf-8"
    )
    audio_path.write_text(
        json.dumps(build_ue5_metasounds_preset(creature_id, contract), indent=2) + "\n", encoding="utf-8"
    )
    pcg_path.write_text(
        json.dumps(build_ue5_pcg_descriptor(build_arena_spec(arena_preset)), indent=2) + "\n", encoding="utf-8"
    )
    return {
        "ok": True,
        "creature": creature_id,
        "rendering": str(render_path),
        "metasounds": str(audio_path),
        "pcg": str(pcg_path),
    }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Export UE5 Lumen Lite/MegaLights, MetaSounds, and PCG presets.")
    ap.add_argument("--creature", required=True)
    ap.add_argument("--out", type=Path, required=True)
    ap.add_argument("--arena", choices=ARENA_PRESETS, default="court")
    args = ap.parse_args(argv)
    print(json.dumps(export_ue5_presets(args.creature, args.out, args.arena)))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
