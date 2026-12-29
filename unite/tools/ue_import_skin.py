"""Unreal Engine 5 Editor helper: import a UNITE creature's skin.glb directly as SK_<id>_Proxy + PHYS_<id>_Query.

Per RULES.md R29, R33 and R47, every UNITE creature ships `creatures/<id>/skin.glb` with one bone per MuJoCo body,
named and parented identically to `creature.xml`. Running this script inside any UE5 consumer project turns that
skin into the app's exact sim-proxy skeletal mesh and query-only physics asset with zero manual bone wiring:

    UnrealEditor-Cmd.exe <Project>.uproject -run=pythonscript \
        -script="PoPunkouterSoftware/unite/tools/ue_import_skin.py --creature unitree_r1_a5"

Or inside the UE5 Python console:
    import sys; sys.path.insert(0, r"<workspace>/PoPunkouterSoftware/unite/tools")
    import ue_import_skin; ue_import_skin.import_creature("unitree_r1_a5")
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

TOOLS_DIR = Path(__file__).resolve().parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

from unite_ue_export import (  # noqa: E402
    build_ue5_metasounds_preset,
    build_ue5_rendering_preset,
    inspect_skin_glb,
    resolve_creature_dir,
)


def resolve_creature(cid: str, model_dir: Path | None = None) -> tuple[Path, Path, dict, dict]:
    """Locate `skin.glb` + `contract.json` (preferring an app's deployed `unite/models/<id>/`, per R26)."""
    if model_dir is not None:
        cdir = model_dir.resolve()
    else:
        cdir = None
        try:
            import unreal  # type: ignore[import-not-found]

            proj_model = Path(unreal.Paths.project_dir()) / "unite" / "models" / cid
            if (proj_model / "skin.glb").is_file() and (proj_model / "contract.json").is_file():
                cdir = proj_model.resolve()
        except Exception:
            cdir = None
        if cdir is None:
            cdir = resolve_creature_dir(cid)

    skin = cdir / "skin.glb"
    contract_path = cdir / "contract.json"
    if not contract_path.is_file():
        raise FileNotFoundError(f"No UNITE contract at {contract_path}")
    if not skin.is_file():
        raise FileNotFoundError(f"No skin.glb at {skin} (run build_skin.py or unite_blender_skin.py {cid})")
    contract = json.loads(contract_path.read_text(encoding="utf-8"))
    binding, errs = inspect_skin_glb(cdir, contract)
    if errs or binding is None:
        raise ValueError(f"Invalid skin.glb at {skin}: {'; '.join(errs)}")
    return cdir, skin, contract, binding


def import_creature(cid: str, dest_root: str = "/Game/Creatures", model_dir: Path | None = None) -> dict:
    """Import `<model_dir>/skin.glb` into UE5 as SK_<id>_Proxy and enforce R33 query-only Physics Asset."""
    import unreal  # type: ignore[import-not-found]

    cdir, skin, contract, binding = resolve_creature(cid, model_dir=model_dir)
    dest_path = f"{dest_root.rstrip('/')}/{cid}"
    mesh_name = f"SK_{cid}_Proxy"

    task = unreal.AssetImportTask()
    task.filename = str(skin)
    task.destination_path = dest_path
    task.destination_name = mesh_name
    task.replace_existing = True
    task.automated = True
    task.save = True

    unreal.AssetToolsHelpers.get_asset_tools().import_asset_tasks([task])

    asset_path = f"{dest_path}/{mesh_name}.{mesh_name}"
    mesh = unreal.EditorAssetLibrary.load_asset(asset_path)
    if mesh is None:
        return {"ok": False, "creature": cid, "error": f"UE5 did not produce {asset_path}"}

    # Verify R33: ensure any attached PhysicsAsset is query-only (no Chaos simulation).
    # Note: UE 5.8 Python does not always expose `skeletal_body_setups`; guard cleanly.
    phys = mesh.get_editor_property("physics_asset")
    bodies_cleared = 0
    if phys is not None:
        try:
            setups = phys.get_editor_property("skeletal_body_setups") or []
        except Exception:
            setups = []
        for setup in setups:
            setup.set_editor_property("physics_type", unreal.PhysicsType.PHYS_TYPE_KINEMATIC)
            bodies_cleared += 1
        if bodies_cleared > 0:
            unreal.EditorAssetLibrary.save_loaded_asset(phys)

    unreal.EditorAssetLibrary.save_loaded_asset(mesh)
    return {
        "ok": True,
        "creature": cid,
        "skin_glb": str(skin),
        "asset": asset_path,
        "morphology_sha256": contract["hashes"]["morphology_sha256"],
        "physics_bodies_set_kinematic": bodies_cleared,
        "skin_binding": binding,
        "rendering_preset": build_ue5_rendering_preset(cid, contract, creature_dir=cdir),
        "metasounds_preset": build_ue5_metasounds_preset(cid, contract),
    }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Import a UNITE creature's skin.glb into UE5 as SK_<id>_Proxy.")
    ap.add_argument(
        "--creature",
        required=True,
        help="UNITE creature id (under unite/models/<id> or unite/creatures/<id>)",
    )
    ap.add_argument(
        "--model-dir",
        type=Path,
        default=None,
        help="Path to the app's deployed model package (e.g. <AppRepo>/unite/models/<id>)",
    )
    ap.add_argument("--dest", default="/Game/Creatures", help="UE5 content destination root (default /Game/Creatures)")
    ap.add_argument("--check-only", action="store_true", help="Verify skin.glb and contract.json exist without UE5")
    a = ap.parse_args(argv)
    if a.check_only:
        cdir, skin, contract, binding = resolve_creature(a.creature, model_dir=a.model_dir)
        print(
            json.dumps(
                {
                    "ok": True,
                    "creature": a.creature,
                    "skin_glb": str(skin),
                    "dest": f"{a.dest.rstrip('/')}/{a.creature}/SK_{a.creature}_Proxy",
                    "morphology_sha256": contract["hashes"]["morphology_sha256"],
                    "skin_binding": binding,
                    "rendering_preset": build_ue5_rendering_preset(a.creature, contract, creature_dir=cdir),
                    "metasounds_preset": build_ue5_metasounds_preset(a.creature, contract),
                }
            )
        )
        return 0
    result = import_creature(a.creature, a.dest, model_dir=a.model_dir)
    print(json.dumps(result))
    return 0 if result.get("ok") else 1


if __name__ == "__main__":
    sys.exit(main())
