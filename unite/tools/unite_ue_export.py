"""UNITE Unreal Engine 5 Rendering (Lumen Lite + MegaLights), MetaSounds Grain Player, and PCG Export Presets.

Generates declarative UE5 integration presets from any UNITE creature's `contract.json` so Step 6
(`BrainRepoExporter`) and `ue_import_skin.py` automatically configure:
  1. `ue_rendering_preset.json`: Lumen Lite GI + MegaLights shadow/material instance defaults,
  2. `ue_metasounds_preset.json`: MetaSounds Grain Player parameters wired to foot contact sites/bodies & joint speed,
  3. `ue_pcg_arena.json`: Matched PCG arena descriptor (from `unite_pcg.py`).
"""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import struct
import sys
import xml.etree.ElementTree as ET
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


def _xml_body_names(xml_path: Path) -> set[str]:
    """All named MuJoCo <body> elements in creature.xml (empty set when file is absent)."""
    if not xml_path.is_file():
        return set()
    root = ET.fromstring(xml_path.read_text(encoding="utf-8"))
    return {str(el.attrib["name"]) for el in root.iter("body") if el.attrib.get("name")}


def inspect_skin_glb(creature_dir: Path, contract: dict[str, Any]) -> tuple[dict[str, Any] | None, list[str]]:
    """Pure-stdlib validation & bone-binding extraction for `skin.glb` (RULES.md R29/R32/R33/R47).

    Returns `(binding_dict, errors)`. When `skin.glb` does not exist, returns `(None, [])`.
    """
    skin_path = creature_dir / "skin.glb"
    if not skin_path.is_file():
        return None, []

    raw = skin_path.read_bytes()
    if len(raw) < 20 or raw[:4] != b"glTF":
        return None, ["skin.glb: not a valid glTF 2.0 binary (missing glTF header)"]
    chunk_len, chunk_type = struct.unpack_from("<II", raw, 12)
    if chunk_type != 0x4E4F534A or 20 + chunk_len > len(raw):
        return None, ["skin.glb: missing or truncated JSON chunk"]
    try:
        gltf = json.loads(raw[20 : 20 + chunk_len].decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        return None, [f"skin.glb: invalid JSON chunk ({exc})"]

    errors: list[str] = []
    unite_meta = ((gltf.get("asset") or {}).get("extras") or {}).get("unite") or {}
    expected_morph = str((contract.get("hashes") or {}).get("morphology_sha256") or "")
    got_morph = str(unite_meta.get("morphology_sha256") or "")
    if expected_morph and got_morph != expected_morph:
        errors.append(
            f"skin.glb: stale morphology_sha256 ({got_morph[:12] or 'missing'} != {expected_morph[:12]}); rebuild skin"
        )
    expected_ver = contract.get("contract_version")
    got_ver = unite_meta.get("contract_version")
    if expected_ver is not None and got_ver != expected_ver:
        errors.append(f"skin.glb: contract_version {got_ver!r} != {expected_ver!r}")

    nodes = gltf.get("nodes") or []
    skins = gltf.get("skins") or []
    accessors = gltf.get("accessors") or []
    meshes = gltf.get("meshes") or []
    if not skins or not isinstance(skins[0], dict):
        errors.append("skin.glb: missing glTF skin rig (skins[0])")
        return None, errors

    skin0 = skins[0]
    joint_indices = skin0.get("joints") or []
    if not joint_indices:
        errors.append("skin.glb: skin has zero joints")
        return None, errors

    ibm_idx = skin0.get("inverseBindMatrices")
    if ibm_idx is None or not isinstance(ibm_idx, int) or not (0 <= ibm_idx < len(accessors)):
        errors.append("skin.glb: missing inverseBindMatrices accessor")
    elif accessors[ibm_idx].get("count") != len(joint_indices):
        errors.append(
            f"skin.glb: inverseBindMatrices count {accessors[ibm_idx].get('count')} != {len(joint_indices)} joints"
        )

    has_skinned_prim = False
    for mesh in meshes:
        for prim in mesh.get("primitives") or []:
            attrs = prim.get("attributes") or {}
            if "JOINTS_0" in attrs and "WEIGHTS_0" in attrs:
                has_skinned_prim = True
                break
    if not has_skinned_prim:
        errors.append("skin.glb: no mesh primitive has JOINTS_0 and WEIGHTS_0 skinning attributes")

    joint_set = set(joint_indices)
    parent_by_idx: dict[int, int] = {}
    for p_idx, node in enumerate(nodes):
        for c_idx in node.get("children") or []:
            parent_by_idx[int(c_idx)] = p_idx

    bones: list[str] = []
    bone_parents: dict[str, str | None] = {}
    root_bone: str | None = None
    for j_idx in joint_indices:
        if not isinstance(j_idx, int) or not (0 <= j_idx < len(nodes)):
            errors.append(f"skin.glb: invalid joint node index {j_idx!r}")
            continue
        name = str(nodes[j_idx].get("name") or f"node_{j_idx}")
        bones.append(name)
        p_idx = parent_by_idx.get(j_idx)
        if p_idx is not None and p_idx in joint_set:
            bone_parents[name] = str(nodes[p_idx].get("name") or f"node_{p_idx}")
        else:
            bone_parents[name] = None
            if root_bone is None:
                root_bone = name

    xml_bodies = _xml_body_names(creature_dir / "creature.xml")
    if xml_bodies:
        bone_set = set(bones)
        missing = sorted(xml_bodies - bone_set)
        extra = sorted(bone_set - xml_bodies)
        if missing:
            errors.append(f"skin.glb: missing MuJoCo body bones {missing[:5]}")
        if extra:
            errors.append(f"skin.glb: unknown bones not in creature.xml {extra[:5]}")

    detail_level = unite_meta.get("detail_level")
    detail_int = int(detail_level) if isinstance(detail_level, int) and detail_level >= 1 else 1
    root_node_name = "unite_root"
    for node in nodes:
        if node.get("name") == "unite_root":
            root_node_name = "unite_root"
            break

    binding = {
        "file": "skin.glb",
        "sha256": hashlib.sha256(raw).hexdigest(),
        "detail_level": detail_int,
        "generator": str(unite_meta.get("generator") or ""),
        "morphology_sha256": got_morph or expected_morph,
        "root_node": root_node_name,
        "root_bone": root_bone or (bones[0] if bones else ""),
        "bone_count": len(bones),
        "bones": bones,
        "bone_parents": bone_parents,
        "bind_pose": "contract.action.default",
        "gltf_up_axis": "+Y",
        "mujoco_up_axis": "+Z",
        "mujoco_to_ue": {
            "scale": 100.0,
            "negate_y": True,
            "quat_order": "(w, -x, y, -z)",
            "physics_asset_mode": "query_only_kinematic",
        },
    }
    return binding, errors


def build_ue5_rendering_preset(
    creature_id: str, contract: dict[str, Any], creature_dir: Path | None = None
) -> dict[str, Any]:
    """Lumen Lite + MegaLights material/lighting parity profile for Unreal consumer repos."""
    kind = contract.get("kind", "humanoid")
    is_hardware = _is_hardware_creature(contract)
    preset: dict[str, Any] = {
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
    cdir = creature_dir
    if cdir is None:
        try:
            cdir = resolve_creature_dir(creature_id)
        except ValueError:
            cdir = None
    if cdir is not None and (cdir / "skin.glb").is_file():
        binding, errors = inspect_skin_glb(cdir, contract)
        if binding is not None and not errors:
            preset["skin_binding"] = {
                "skin_glb": f"unite/models/{creature_id}/skin.glb",
                "proxy_asset": f"/Game/Creatures/{creature_id}/SK_{creature_id}_Proxy",
                **binding,
            }
    return preset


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
    if not contact_targets:
        contact_targets = roles[:4]

    is_robot = _is_hardware_creature(contract)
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
        json.dumps(build_ue5_rendering_preset(creature_id, contract, creature_dir=cdir), indent=2) + "\n",
        encoding="utf-8",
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
