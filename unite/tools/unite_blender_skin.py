# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.2.0",
#   "numpy==2.5.5",
# ]
# ///
"""Generate or progressively refine a smooth skinned glTF mesh (creatures/<id>/skin.glb) using headless Blender.

    python tools/unite_blender_skin.py <creature_id> [--refine] [--level N] [--json] [--blender <path>]

Progressive detail levels (each --refine run increments detail_level 0 -> 1 -> 2 -> 3 -> ...):
  - Level 1: Smooth voxel-remeshed body shell + smooth normals + PBR colors + kinematic parent/child joint weights.
  - Level 2: Finer voxel resolution (0.72x) + Catmull-Clark Subdivision + anatomical bevel/contouring (~16k tris).
  - Level 3: High-res remesh (0.54x) + Subdivision + procedural organic/armor micro-relief displacement (~26k tris).
  - Level 4+: Progressively finer voxel & multi-octave procedural micro-detail up to ~55k tris.
  - Artist-uploaded / CAD skins (non-procedural skin.glb): loads the existing skin.glb into headless Blender, applies
    Catmull-Clark Subdivision + progressive procedural surface detail, and preserves original materials & skin weights.

Every output skin.glb keeps the exact 1-bone-per-MuJoCo-body skeleton and inverseBindMatrices (R47), so trained ONNX
brains continue to work unchanged with zero retraining.
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import build_skin as BS  # noqa: E402
import pocontract_lib as L  # noqa: E402

BLENDER_DEFAULT = r"C:/Program Files/Blender Foundation/Blender 5.3/blender.exe"
GENERATOR_TAG = "PoPunkouterSoftware unite/tools/unite_blender_skin.py"
MAX_PROGRESSIVE_TRIS = 55_000

# Embedded headless Blender script for MuJoCo-rig procedural sculpting (Levels 1, 2, 3, 4...).
_BLENDER_SCULPT = r"""
import json, math, sys
import bpy, bmesh
from mathutils import Matrix

argv = sys.argv[sys.argv.index("--") + 1:]
spec_path, out_npz, out_meta = argv[0], argv[1], argv[2]
spec = json.loads(open(spec_path, encoding="utf-8").read())

bpy.ops.wm.read_factory_settings(use_empty=True)

level = max(1, int(spec.get("detail_level", 1)))
voxel_size = float(spec["voxel_size"])
target_polys = int(spec["target_polys"])
seg_count = min(48, 24 + 6 * (level - 1))
ring_count = min(20, 8 + 2 * (level - 1))

def make_capsule_bmesh(bm, r, hl, segs=24, rings=8):
    verts = [bm.verts.new((0.0, 0.0, hl + r))]
    for i in range(1, rings + 1):
        th = (math.pi * 0.5) * i / rings
        z = hl + r * math.cos(th)
        rad = r * math.sin(th)
        for j in range(segs):
            ph = 2.0 * math.pi * j / segs
            verts.append(bm.verts.new((rad * math.cos(ph), rad * math.sin(ph), z)))
    for i in range(0, rings):
        th = (math.pi * 0.5) + (math.pi * 0.5) * (i + 1) / rings
        z = -hl + r * math.cos(th)
        rad = r * math.sin(th)
        if i == rings - 1:
            verts.append(bm.verts.new((0.0, 0.0, -hl - r)))
        else:
            for j in range(segs):
                ph = 2.0 * math.pi * j / segs
                verts.append(bm.verts.new((rad * math.cos(ph), rad * math.sin(ph), z)))
    for j in range(segs):
        bm.faces.new((verts[0], verts[1 + j], verts[1 + (j + 1) % segs]))
    n_rings = 2 * rings - 1
    for r_idx in range(n_rings - 1):
        r0 = 1 + r_idx * segs
        r1 = 1 + (r_idx + 1) * segs
        for j in range(segs):
            jn = (j + 1) % segs
            bm.faces.new((verts[r0 + j], verts[r1 + j], verts[r1 + jn], verts[r0 + jn]))
    bot_pole = verts[-1]
    last_ring = 1 + (n_rings - 1) * segs
    for j in range(segs):
        jn = (j + 1) % segs
        bm.faces.new((bot_pole, verts[last_ring + jn], verts[last_ring + j]))

def build_geom_object(name, g):
    bm = bmesh.new()
    gt = g["type"]
    sz = g["size"]
    if gt == "sphere":
        bmesh.ops.create_uvsphere(bm, u_segments=seg_count, v_segments=ring_count + 6, radius=max(sz[0], 1e-4))
    elif gt == "ellipsoid":
        bmesh.ops.create_uvsphere(bm, u_segments=seg_count, v_segments=ring_count + 6, radius=1.0)
        sx, sy, szz = max(sz[0], 1e-4), max(sz[1], 1e-4), max(sz[2], 1e-4)
        for v in bm.verts:
            v.co.x *= sx
            v.co.y *= sy
            v.co.z *= szz
    elif gt == "capsule":
        make_capsule_bmesh(bm, max(sz[0], 1e-4), max(sz[1], 0.0), segs=seg_count, rings=ring_count)
    elif gt == "cylinder":
        bmesh.ops.create_cone(
            bm, cap_ends=True, cap_tris=False, segments=seg_count,
            radius1=max(sz[0], 1e-4), radius2=max(sz[0], 1e-4), depth=max(2.0 * sz[1], 1e-4),
        )
    else:  # box
        bmesh.ops.create_cube(bm, size=2.0)
        sx, sy, szz = max(sz[0], 1e-4), max(sz[1], 1e-4), max(sz[2], 1e-4)
        for v in bm.verts:
            v.co.x *= sx
            v.co.y *= sy
            v.co.z *= szz
        bevel_w = min(sx, sy, szz) * (0.22 if level == 1 else 0.16)
        bevel_segs = min(4, 1 + level)
        if bevel_w > 1e-4:
            bmesh.ops.bevel(
                bm, geom=list(bm.edges), offset=bevel_w, segments=bevel_segs, affect='EDGES', clamp_overlap=True
            )
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    mesh = bpy.data.meshes.new(name)
    bm.to_mesh(mesh)
    bm.free()
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.collection.objects.link(obj)
    m = g["xmat"]
    p = g["xpos"]
    obj.matrix_world = Matrix((
        (m[0], m[1], m[2], p[0]),
        (m[3], m[4], m[5], p[1]),
        (m[6], m[7], m[8], p[2]),
        (0.0,  0.0,  0.0,  1.0),
    ))
    return obj

shell_geoms = []
accent_geoms = []
for idx, g in enumerate(spec["geoms"]):
    if g.get("accent"):
        accent_geoms.append((idx, g))
    else:
        shell_geoms.append((idx, g))
if not shell_geoms:
    shell_geoms = accent_geoms
    accent_geoms = []

def apply_progressive_detail(obj, lvl, vox, max_polys):
    rem = obj.modifiers.new("Remesh", "REMESH")
    rem.mode = "VOXEL"
    rem.voxel_size = vox
    rem.use_smooth_shade = True
    bpy.ops.object.modifier_apply(modifier=rem.name)

    sm = obj.modifiers.new("Smooth", "SMOOTH")
    sm.factor = 0.5
    sm.iterations = 6 if lvl == 1 else 4
    bpy.ops.object.modifier_apply(modifier=sm.name)

    # Level 2+: Catmull-Clark Subdivision for crisp organic curvature + higher vertex density
    if lvl >= 2 and len(obj.data.polygons) < max_polys * 2:
        sub = obj.modifiers.new("Subsurf", "SUBSURF")
        sub.levels = 1
        sub.render_levels = 1
        bpy.ops.object.modifier_apply(modifier=sub.name)

    # Level 2+: Progressive multi-octave procedural surface micro-detail (anatomical contours + armor/hide texture)
    if lvl >= 2:
        tex_macro = bpy.data.textures.new("MacroDetail", type="CLOUDS")
        tex_macro.noise_scale = max(0.03, vox * 7.5)
        tex_macro.noise_depth = min(6, 2 + lvl)
        disp1 = obj.modifiers.new("MacroContour", "DISPLACE")
        disp1.texture = tex_macro
        disp1.texture_coords = "LOCAL"
        disp1.direction = "NORMAL"
        disp1.mid_level = 0.5
        disp1.strength = min(0.008, vox * 0.42)
        bpy.ops.object.modifier_apply(modifier=disp1.name)

    if lvl >= 3:
        for octave in range(lvl - 2):
            tex_type = "VORONOI" if octave % 2 == 0 else "DISTORTED_NOISE"
            tex_micro = bpy.data.textures.new(f"MicroDetail_{octave}", type=tex_type)
            if hasattr(tex_micro, "noise_scale"):
                tex_micro.noise_scale = max(0.008, vox * (3.2 / (1.5 ** octave)))
            disp2 = obj.modifiers.new(f"MicroRelief_{octave}", "DISPLACE")
            disp2.texture = tex_micro
            disp2.texture_coords = "LOCAL"
            disp2.direction = "NORMAL"
            disp2.mid_level = 0.5
            disp2.strength = min(0.004, vox * (0.24 / (1.45 ** octave)))
            bpy.ops.object.modifier_apply(modifier=disp2.name)

        sm2 = obj.modifiers.new("Polish", "SMOOTH")
        sm2.factor = 0.25
        sm2.iterations = 2
        bpy.ops.object.modifier_apply(modifier=sm2.name)

    n_polys = len(obj.data.polygons)
    if n_polys > max_polys:
        dec = obj.modifiers.new("Decimate", "DECIMATE")
        dec.ratio = max(0.12, float(max_polys) / float(n_polys))
        bpy.ops.object.modifier_apply(modifier=dec.name)

def bake_and_extract(objs, apply_voxel):
    bpy.ops.object.select_all(action="DESELECT")
    for o in objs:
        o.select_set(True)
    bpy.context.view_layer.objects.active = objs[0]
    if len(objs) > 1:
        bpy.ops.object.join()
    obj = bpy.context.view_layer.objects.active
    bpy.ops.object.transform_apply(location=True, rotation=True, scale=True)

    if apply_voxel:
        apply_progressive_detail(obj, level, voxel_size, target_polys)

    tri = obj.modifiers.new("Triangulate", "TRIANGULATE")
    bpy.ops.object.modifier_apply(modifier=tri.name)

    for poly in obj.data.polygons:
        poly.use_smooth = True

    deps = bpy.context.evaluated_depsgraph_get()
    ev = obj.evaluated_get(deps)
    me = ev.to_mesh()
    verts = [[v.co.x, v.co.y, v.co.z] for v in me.vertices]
    normals = [[v.normal.x, v.normal.y, v.normal.z] for v in me.vertices]
    faces = [[p.vertices[0], p.vertices[1], p.vertices[2]] for p in me.polygons if len(p.vertices) == 3]
    ev.to_mesh_clear()
    bpy.data.objects.remove(obj, do_unlink=True)
    return verts, normals, faces

shell_objs = [build_geom_object(f"g_{i}", g) for i, g in shell_geoms]
sv, sn, sf = bake_and_extract(shell_objs, apply_voxel=True)

accents_out = []
for i, g in accent_geoms:
    ao = build_geom_object(f"acc_{i}", g)
    av, an, af = bake_and_extract([ao], apply_voxel=False)
    accents_out.append({
        "body_index": g["body_index"],
        "rgba": g["rgba"],
        "verts": av,
        "normals": an,
        "faces": af,
    })

# Save editable .blend scene and optional Smart UV unwrap when requested (items 18 & 19).
save_blend_path = spec.get("save_blend_path")
if save_blend_path:
    blend_mesh = bpy.data.meshes.new(f"{spec.get('creature', 'model')}_shell")
    blend_mesh.from_pydata([tuple(v) for v in sv], [], [tuple(f) for f in sf])
    blend_mesh.update()
    blend_obj = bpy.data.objects.new(f"{spec.get('creature', 'model')}_shell", blend_mesh)
    bpy.context.collection.objects.link(blend_obj)
    for poly in blend_mesh.polygons:
        poly.use_smooth = True
    if spec.get("unwrap_uv"):
        bpy.ops.object.select_all(action="DESELECT")
        blend_obj.select_set(True)
        bpy.context.view_layer.objects.active = blend_obj
        bpy.ops.object.mode_set(mode="EDIT")
        bpy.ops.mesh.select_all(action="SELECT")
        bpy.ops.uv.smart_project(angle_limit=math.radians(66.0), island_margin=0.02)
        bpy.ops.object.mode_set(mode="OBJECT")
    bpy.ops.wm.save_as_mainfile(filepath=save_blend_path)
    print(f"BLENDER_BLEND_SAVED path={save_blend_path}")

import numpy as np
np.savez_compressed(
    out_npz,
    shell_verts=np.asarray(sv, dtype=np.float32),
    shell_normals=np.asarray(sn, dtype=np.float32),
    shell_faces=np.asarray(sf, dtype=np.int32),
)
with open(out_meta, "w", encoding="utf-8") as f:
    json.dump({"accents": accents_out, "shell_verts": len(sv), "shell_faces": len(sf), "level": level, "blend_saved": bool(save_blend_path)}, f)
print(f"BLENDER_SKIN_OK level={level} shell_verts={len(sv)} shell_faces={len(sf)} accents={len(accents_out)}")
"""

# Embedded headless Blender script to progressively subdivide & add micro-detail to an existing artist/CAD skin.glb.
_BLENDER_REFINE_EXISTING = r"""
import json, sys
import bpy
import numpy as np

argv = sys.argv[sys.argv.index("--") + 1:]
in_npz, out_npz, level_str, max_polys_str, scale_str = argv[0], argv[1], argv[2], argv[3], argv[4]
level = max(2, int(level_str))
max_polys = int(max_polys_str)
model_scale = max(0.1, float(scale_str))

bpy.ops.wm.read_factory_settings(use_empty=True)

with np.load(in_npz) as src:
    prim_count = int(src["prim_count"][0])
    results = {}
    for pi in range(prim_count):
        v = src[f"v_{pi}"].astype(np.float64)
        f = src[f"f_{pi}"].astype(np.int32)
        me = bpy.data.meshes.new(f"p_{pi}")
        me.from_pydata(v.tolist(), [], f.tolist())
        me.update()
        obj = bpy.data.objects.new(f"p_{pi}", me)
        bpy.context.collection.objects.link(obj)
        bpy.context.view_layer.objects.active = obj
        obj.select_set(True)

        # Subdivide if within budget
        budget = max(1200, max_polys // max(1, prim_count))
        if len(obj.data.polygons) < budget:
            sub = obj.modifiers.new("Subsurf", "SUBSURF")
            sub.levels = 1
            sub.render_levels = 1
            bpy.ops.object.modifier_apply(modifier=sub.name)

        tex_type = "CLOUDS" if level % 2 == 0 else "VORONOI"
        tex = bpy.data.textures.new(f"RefineTex_{pi}_{level}", type=tex_type)
        if hasattr(tex, "noise_scale"):
            tex.noise_scale = max(0.008, model_scale * (0.06 / (1.35 ** (level - 2))))
        disp = obj.modifiers.new("SurfaceDetail", "DISPLACE")
        disp.texture = tex
        disp.texture_coords = "LOCAL"
        disp.direction = "NORMAL"
        disp.mid_level = 0.5
        disp.strength = min(0.004, model_scale * (0.0025 / (1.3 ** (level - 2))))
        bpy.ops.object.modifier_apply(modifier=disp.name)

        if len(obj.data.polygons) > budget:
            dec = obj.modifiers.new("Decimate", "DECIMATE")
            dec.ratio = max(0.2, float(budget) / float(len(obj.data.polygons)))
            bpy.ops.object.modifier_apply(modifier=dec.name)

        tri = obj.modifiers.new("Triangulate", "TRIANGULATE")
        bpy.ops.object.modifier_apply(modifier=tri.name)
        for poly in obj.data.polygons:
            poly.use_smooth = True

        deps = bpy.context.evaluated_depsgraph_get()
        ev = obj.evaluated_get(deps)
        em = ev.to_mesh()
        results[f"v_{pi}"] = np.asarray(
            [[vt.co.x, vt.co.y, vt.co.z] for vt in em.vertices], dtype=np.float32
        )
        results[f"n_{pi}"] = np.asarray(
            [[vt.normal.x, vt.normal.y, vt.normal.z] for vt in em.vertices], dtype=np.float32
        )
        results[f"f_{pi}"] = np.asarray(
            [[p.vertices[0], p.vertices[1], p.vertices[2]] for p in em.polygons if len(p.vertices) == 3],
            dtype=np.uint32,
        )
        ev.to_mesh_clear()
        bpy.data.objects.remove(obj, do_unlink=True)

np.savez_compressed(out_npz, prim_count=np.asarray([prim_count], dtype=np.int32), **results)
print(f"BLENDER_REFINE_EXISTING_OK level={level} prims={prim_count}")
"""


def find_blender(explicit: str | None = None) -> str:
    if explicit and Path(explicit).is_file():
        return explicit
    env = os.environ.get("BLENDER", "").strip()
    if env and Path(env).is_file():
        return env
    if Path(BLENDER_DEFAULT).is_file():
        return BLENDER_DEFAULT
    pf = Path(os.environ.get("ProgramFiles", r"C:\Program Files")) / "Blender Foundation"
    if pf.is_dir():
        for d in sorted(pf.glob("Blender *"), reverse=True):
            exe = d / "blender.exe"
            if exe.is_file():
                return str(exe)
    found = shutil.which("blender")
    if found:
        return found
    raise FileNotFoundError("Blender not found (checked BLENDER env var, Program Files/Blender Foundation, and PATH).")


def current_skin_info(cid: str) -> tuple[int, str]:
    """Return (detail_level, generator) for creatures/<id>/skin.glb (0, '' when absent)."""
    skin_path = L.CREATURES / cid / BS.SKIN
    if not skin_path.is_file():
        return 0, ""
    try:
        gltf, _ = BS._read_glb(skin_path)
        asset = gltf.get("asset", {})
        extras = asset.get("extras", {}).get("unite", {})
        gen = str(extras.get("generator") or asset.get("generator") or "")
        lvl = int(extras.get("detail_level") or 1)
        return max(1, lvl), gen
    except (OSError, ValueError, TypeError, json.JSONDecodeError):
        return 1, ""


def _geom_type_name(gtype: int) -> str:
    import mujoco

    return {
        int(mujoco.mjtGeom.mjGEOM_SPHERE): "sphere",
        int(mujoco.mjtGeom.mjGEOM_CAPSULE): "capsule",
        int(mujoco.mjtGeom.mjGEOM_ELLIPSOID): "ellipsoid",
        int(mujoco.mjtGeom.mjGEOM_CYLINDER): "cylinder",
        int(mujoco.mjtGeom.mjGEOM_BOX): "box",
    }.get(int(gtype), "box")


def _point_to_geom_dist(pts: np.ndarray, g: dict) -> np.ndarray:
    """Approximate unsigned distance from Nx3 world points to a MuJoCo primitive geom."""
    p = np.asarray(g["xpos"], dtype=np.float64)
    R = np.asarray(g["xmat"], dtype=np.float64).reshape(3, 3)
    local = (pts - p) @ R
    gt = g["type"]
    sz = g["size"]
    if gt == "sphere":
        return np.maximum(0.0, np.linalg.norm(local, axis=1) - sz[0])
    if gt == "capsule":
        hl = sz[1]
        clamped_z = np.clip(local[:, 2], -hl, hl)
        diff = local.copy()
        diff[:, 2] -= clamped_z
        return np.maximum(0.0, np.linalg.norm(diff, axis=1) - sz[0])
    if gt == "cylinder":
        r_xy = np.hypot(local[:, 0], local[:, 1]) - sz[0]
        dz = np.abs(local[:, 2]) - sz[1]
        return np.hypot(np.maximum(0.0, r_xy), np.maximum(0.0, dz))
    if gt == "ellipsoid":
        s = np.maximum(np.asarray(sz[:3], dtype=np.float64), 1e-4)
        scaled = local / s
        nrm = np.linalg.norm(scaled, axis=1)
        return np.maximum(0.0, (nrm - 1.0) * float(np.min(s)))
    half = np.maximum(np.asarray(sz[:3], dtype=np.float64), 1e-4)
    q = np.abs(local) - half
    return np.linalg.norm(np.maximum(0.0, q), axis=1)


def _compute_smooth_weights(
    pts: np.ndarray,
    geoms: list[dict],
    n_bodies: int,
    parent_of: dict[int, int | None],
    children_of: dict[int, list[int]],
    blend_sigma: float,
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Return (joints_u16 (N,4), weights_f32 (N,4), nearest_geom_idx (N,)) with kinematic neighborhood blending."""
    n = len(pts)
    n_geoms = len(geoms)
    g_dists = np.empty((n, n_geoms), dtype=np.float64)
    body_dists = np.full((n, n_bodies), 1e9, dtype=np.float64)
    for gi, g in enumerate(geoms):
        d = _point_to_geom_dist(pts, g)
        g_dists[:, gi] = d
        bi = g["body_index"]
        body_dists[:, bi] = np.minimum(body_dists[:, bi], d)

    nearest_geom = np.argmin(g_dists, axis=1)
    primary_body = np.argmin(body_dists, axis=1)

    joints = np.zeros((n, 4), dtype=np.uint16)
    weights = np.zeros((n, 4), dtype=np.float32)
    inv_2s2 = 1.0 / (2.0 * max(blend_sigma, 0.01) ** 2)

    for bi in range(n_bodies):
        mask = primary_body == bi
        if not np.any(mask):
            continue
        nbrs = [bi]
        p = parent_of.get(bi)
        if p is not None:
            nbrs.append(p)
        nbrs.extend(children_of.get(bi, []))
        nbrs = list(dict.fromkeys(nbrs))
        sub = body_dists[mask][:, nbrs]
        dmin = sub.min(axis=1, keepdims=True)
        w = np.exp(-((sub - dmin) ** 2) * inv_2s2)
        if w.shape[1] > 4:
            top_idx = np.argpartition(-w, 4, axis=1)[:, :4]
            row_idx = np.arange(w.shape[0])[:, None]
            top_w = w[row_idx, top_idx]
            top_b = np.asarray(nbrs, dtype=np.uint16)[top_idx]
        else:
            top_w = w
            top_b = np.broadcast_to(np.asarray(nbrs, dtype=np.uint16), w.shape)
        s = top_w.sum(axis=1, keepdims=True)
        top_w = np.where(s > 1e-12, top_w / np.maximum(s, 1e-12), 0.0)
        k = top_w.shape[1]
        joints[mask, :k] = top_b
        weights[mask, :k] = top_w.astype(np.float32)
        w_sum = weights[mask].sum(axis=1)
        weights[mask, 0] += 1.0 - w_sum

    return joints, weights, nearest_geom


def _transfer_vertex_attributes(
    new_pts: np.ndarray,
    old_pts: np.ndarray,
    old_joints: np.ndarray,
    old_weights: np.ndarray,
    old_uv: np.ndarray | None = None,
) -> tuple[np.ndarray, np.ndarray, np.ndarray | None]:
    """Chunked nearest-vertex transfer of JOINTS_0, WEIGHTS_0, and optional TEXCOORD_0 from old mesh to refined mesh."""
    n = len(new_pts)
    nearest = np.empty(n, dtype=np.int64)
    # Chunk to bound peak RAM (< 16 MB per batch)
    chunk = max(128, min(1024, 2_000_000 // max(1, len(old_pts))))
    old_sq = np.sum(old_pts * old_pts, axis=1)[None, :]
    for s in range(0, n, chunk):
        e = min(n, s + chunk)
        blk = new_pts[s:e]
        d2 = np.sum(blk * blk, axis=1)[:, None] + old_sq - 2.0 * (blk @ old_pts.T)
        nearest[s:e] = np.argmin(d2, axis=1)
    nj = old_joints[nearest].astype(np.uint16)
    nw = old_weights[nearest].astype(np.float32)
    w_sum = nw.sum(axis=1)
    nw[:, 0] += 1.0 - w_sum
    nuv = old_uv[nearest].astype(np.float32) if old_uv is not None else None
    return nj, nw, nuv


def _quantize_rgba(rgba: list[float]) -> tuple[int, int, int, int]:
    return tuple(int(round(max(0.0, min(1.0, float(c))) * 255)) for c in rgba[:4])


def _stamp_import_json(cdir: Path, detail_level: int) -> None:
    meta_path = cdir / "import" / "import.json"
    if meta_path.is_file():
        imp = json.loads(meta_path.read_text(encoding="utf-8"))
        imp["primitive"] = False
        imp["skinned"] = True
        imp["skin_generator"] = "unite_blender_skin.py"
        imp["skin_detail_level"] = detail_level
        meta_path.write_text(json.dumps(imp, indent=2) + "\n", encoding="utf-8")


def _refine_existing_artist_skin(cid: str, target_level: int, prev_level: int, blender: str, contract: dict) -> dict:
    """Subdivide and add progressive micro-surface detail to an existing non-procedural skin.glb in headless Blender."""
    cdir = L.CREATURES / cid
    skin_path = cdir / BS.SKIN
    gltf, binary = BS._read_glb(skin_path)
    orig_prims = gltf["meshes"][0]["primitives"]

    pack: dict[str, np.ndarray] = {"prim_count": np.asarray([len(orig_prims)], dtype=np.int32)}
    old_data = []
    all_min = np.array([1e9, 1e9, 1e9], dtype=np.float64)
    all_max = np.array([-1e9, -1e9, -1e9], dtype=np.float64)
    for pi, prim in enumerate(orig_prims):
        attrs = prim["attributes"]
        v = BS._accessor(gltf, binary, attrs["POSITION"]).astype(np.float32)
        j = BS._accessor(gltf, binary, attrs["JOINTS_0"]).astype(np.uint16)
        w = BS._accessor(gltf, binary, attrs["WEIGHTS_0"]).astype(np.float32)
        uv = BS._accessor(gltf, binary, attrs["TEXCOORD_0"]).astype(np.float32) if "TEXCOORD_0" in attrs else None
        idx = BS._accessor(gltf, binary, prim["indices"]).reshape(-1, 3).astype(np.int32)
        pack[f"v_{pi}"] = v
        pack[f"f_{pi}"] = idx
        old_data.append((v.astype(np.float64), j, w, uv, prim.get("material", 0)))
        if len(v):
            all_min = np.minimum(all_min, v.min(axis=0))
            all_max = np.maximum(all_max, v.max(axis=0))

    model_scale = float(np.linalg.norm(all_max - all_min)) if np.all(all_max > all_min) else 1.0
    max_polys = min(MAX_PROGRESSIVE_TRIS, 12_000 + 10_000 * (target_level - 1))

    with tempfile.TemporaryDirectory(prefix=f"unite_bref_{cid}_") as tmp:
        tmp_p = Path(tmp)
        in_npz = tmp_p / "in.npz"
        out_npz = tmp_p / "out.npz"
        script_path = tmp_p / "refine.py"
        np.savez_compressed(in_npz, **pack)
        script_path.write_text(_BLENDER_REFINE_EXISTING, encoding="utf-8")
        proc = subprocess.run(
            [
                blender,
                "-b",
                "--factory-startup",
                "-P",
                str(script_path),
                "--",
                str(in_npz),
                str(out_npz),
                str(target_level),
                str(max_polys),
                f"{model_scale:.5f}",
            ],
            capture_output=True,
            text=True,
            timeout=240,
            check=False,
        )
        if proc.returncode != 0 or not out_npz.is_file():
            tail = (proc.stderr or proc.stdout or "").strip().splitlines()[-12:]
            raise RuntimeError(f"Blender refinement failed (exit {proc.returncode}): " + " | ".join(tail))
        with np.load(out_npz) as out_data:
            refined = [
                (
                    out_data[f"v_{pi}"].astype(np.float32),
                    out_data[f"n_{pi}"].astype(np.float32),
                    out_data[f"f_{pi}"].astype(np.uint32),
                )
                for pi in range(len(orig_prims))
            ]

    # Rebuild binary buffer keeping original skeleton/IBM, images, textures, and materials intact.
    bin_ = BS._Bin()
    skin = gltf["skins"][0]
    ibm_arr = BS._accessor(gltf, binary, skin["inverseBindMatrices"]).astype(np.float32)
    new_ibm_acc = bin_.add(ibm_arr, 5126, "MAT4")

    # Preserve embedded images if present
    new_images = []
    for img in gltf.get("images", []):
        if "bufferView" in img:
            bv = gltf["bufferViews"][img["bufferView"]]
            off = bv.get("byteOffset", 0)
            raw_img = binary[off : off + bv["byteLength"]]
            while len(bin_.data) % 4:
                bin_.data.append(0)
            new_bv_idx = len(bin_.views)
            bin_.views.append({"buffer": 0, "byteOffset": len(bin_.data), "byteLength": len(raw_img)})
            bin_.data += raw_img
            new_images.append({**img, "bufferView": new_bv_idx})
        else:
            new_images.append(img)

    new_prims = []
    total_verts = 0
    total_tris = 0
    for pi, (nv, nn, nf) in enumerate(refined):
        old_v, old_j, old_w, old_uv, mat_idx = old_data[pi]
        nj, nw, nuv = _transfer_vertex_attributes(nv.astype(np.float64), old_v, old_j, old_w, old_uv)
        total_verts += len(nv)
        total_tris += len(nf)
        attrs = {
            "POSITION": bin_.add(nv, 5126, "VEC3", 34962, minmax=True),
            "NORMAL": bin_.add(nn, 5126, "VEC3", 34962),
            "JOINTS_0": bin_.add(nj, 5123, "VEC4", 34962),
            "WEIGHTS_0": bin_.add(nw, 5126, "VEC4", 34962),
        }
        if nuv is not None:
            attrs["TEXCOORD_0"] = bin_.add(nuv, 5126, "VEC2", 34962)
        new_prims.append(
            {
                "attributes": attrs,
                "indices": bin_.add(nf.reshape(-1, 1), 5125, "SCALAR", 34963),
                "material": mat_idx,
            }
        )

    gltf["meshes"][0]["primitives"] = new_prims
    gltf["skins"][0]["inverseBindMatrices"] = new_ibm_acc
    gltf["buffers"] = [{"byteLength": len(bin_.data)}]
    gltf["bufferViews"] = bin_.views
    gltf["accessors"] = bin_.accessors
    if new_images:
        gltf["images"] = new_images
    extras = gltf.setdefault("asset", {}).setdefault("extras", {}).setdefault("unite", {})
    extras["creature"] = cid
    extras["contract_version"] = contract.get("contract_version")
    extras["morphology_sha256"] = contract["hashes"]["morphology_sha256"]
    extras["imported"] = True
    extras["detail_level"] = target_level
    extras["refined_by"] = GENERATOR_TAG

    BS._write_glb(skin_path, gltf, bytes(bin_.data))
    _stamp_import_json(cdir, target_level)

    errs = BS.check(cid)
    if errs:
        raise RuntimeError("Refined skin.glb failed build_skin --check: " + "; ".join(errs))

    try:
        rel_glb = str(skin_path.relative_to(L.UNITE)).replace("\\", "/")
    except ValueError:
        rel_glb = f"creatures/{cid}/{BS.SKIN}"

    return {
        "ok": True,
        "id": cid,
        "creature": cid,
        "skin_glb": rel_glb,
        "bytes": skin_path.stat().st_size,
        "bones": len(skin["joints"]),
        "verts": total_verts,
        "tris": total_tris,
        "materials": len(gltf.get("materials", [])),
        "previous_level": prev_level,
        "detail_level": target_level,
    }


def _export_decimated_lods(
    cdir: Path,
    ratios: tuple[tuple[str, float], ...] = (("skin_lod1.glb", 0.5), ("skin_lod2.glb", 0.25)),
) -> list[str]:
    """Generate lightweight decimated glTF LOD files preserving valid skin attributes and bones."""
    src = cdir / BS.SKIN
    if not src.is_file():
        return []
    gltf, binary = BS._read_glb(src)
    exported: list[str] = []
    for fname, ratio in ratios:
        lod_gltf = json.loads(json.dumps(gltf))
        lod_bin = bytearray(binary)
        for mesh in lod_gltf.get("meshes", []):
            for prim in mesh.get("primitives", []):
                if "indices" not in prim:
                    continue
                idx_acc = prim["indices"]
                idx = BS._accessor(gltf, binary, idx_acc).reshape(-1, 3)
                step = max(2, int(round(1.0 / max(0.05, ratio))))
                sub = idx[::step]
                if len(sub) < 4:
                    continue
                acc_obj = lod_gltf["accessors"][idx_acc]
                if acc_obj["componentType"] == 5125:
                    raw = sub.astype(np.uint32).tobytes()
                elif acc_obj["componentType"] == 5123:
                    raw = sub.astype(np.uint16).tobytes()
                else:
                    continue
                pad = (4 - (len(lod_bin) % 4)) % 4
                lod_bin.extend(b"\x00" * pad)
                new_bv_idx = len(lod_gltf["bufferViews"])
                lod_gltf["bufferViews"].append({
                    "buffer": 0,
                    "byteOffset": len(lod_bin),
                    "byteLength": len(raw),
                    "target": 34963,
                })
                lod_bin.extend(raw)
                lod_gltf["buffers"][0]["byteLength"] = len(lod_bin)
                acc_obj["bufferView"] = new_bv_idx
                acc_obj["byteOffset"] = 0
                acc_obj["count"] = int(sub.size)
        lod_gltf.setdefault("asset", {}).setdefault("extras", {}).setdefault("unite", {})["lod_ratio"] = ratio
        BS._write_glb(cdir / fname, lod_gltf, bytes(lod_bin))
        exported.append(fname)
    return exported


def build_blender_skin(
    cid: str,
    blender_exe: str | None = None,
    *,
    refine: bool = False,
    level: int | None = None,
    save_blend: bool = True,
    export_lods: bool = False,
    unwrap_uv: bool = False,
) -> dict:
    import mujoco

    cdir = L.CREATURES / cid
    contract_path = cdir / "contract.json"
    if not contract_path.is_file():
        raise FileNotFoundError(f"No contract.json for creature '{cid}' at {contract_path}")
    contract = json.loads(contract_path.read_text(encoding="utf-8"))
    blender = find_blender(blender_exe)

    prev_level, prev_gen = current_skin_info(cid)
    target_level = max(1, int(level)) if level is not None else ((prev_level + 1) if refine else 1)

    # If the creature already has an artist/uploaded/CAD skin (not generated from primitives by this tool),
    # refine the existing skin.glb directly instead of replacing it with primitive voxel sculpt.
    has_existing_artist_skin = (
        refine
        and prev_level >= 1
        and prev_gen != GENERATOR_TAG
        and "build_skin.py" not in prev_gen
        and (cdir / BS.SKIN).is_file()
    )
    if has_existing_artist_skin:
        return _refine_existing_artist_skin(cid, target_level, prev_level, blender, contract)

    m, d = BS._load(cid)
    bodies = BS._bodies(m)
    body_id_to_idx = {b: i for i, b in enumerate(bodies)}
    parent_of: dict[int, int | None] = {}
    children_of: dict[int, list[int]] = {i: [] for i in range(len(bodies))}
    for i, b in enumerate(bodies):
        p = int(m.body_parentid[b])
        if p in body_id_to_idx:
            pi = body_id_to_idx[p]
            parent_of[i] = pi
            children_of[pi].append(i)
        else:
            parent_of[i] = None

    geoms: list[dict] = []
    min_feat = 1e9
    for g in range(m.ngeom):
        b = int(m.geom_bodyid[g])
        if b not in body_id_to_idx:
            continue
        gtype = int(m.geom_type[g])
        if gtype in (
            int(mujoco.mjtGeom.mjGEOM_PLANE),
            int(mujoco.mjtGeom.mjGEOM_HFIELD),
            int(mujoco.mjtGeom.mjGEOM_MESH),
        ):
            continue
        gname = _geom_type_name(gtype)
        sz = [float(x) for x in m.geom_size[g]]
        is_vis = not (int(m.geom_contype[g]) or int(m.geom_conaffinity[g]))
        feat = max(sz[0], sz[1]) if gname in ("capsule", "cylinder") else max(sz)
        if not is_vis and feat > 0.005:
            min_feat = min(min_feat, feat)
        rgba = [float(x) for x in m.geom_rgba[g]]
        geoms.append(
            {
                "body_index": body_id_to_idx[b],
                "type": gname,
                "xpos": [float(x) for x in d.geom_xpos[g]],
                "xmat": [float(x) for x in d.geom_xmat[g]],
                "size": sz,
                "rgba": rgba,
                "visual": is_vis,
            }
        )
    if not geoms:
        if (cdir / BS.SKIN).is_file():
            return _refine_existing_artist_skin(cid, target_level, prev_level, blender, contract)
        raise RuntimeError(f"Creature '{cid}' has no primitive geoms to skin.")

    if min_feat >= 1e8:
        min_feat = 0.04
    base_voxel = float(max(0.005, min(0.014, min_feat * 0.35)))
    # Progressively tighten voxel size and raise polygon cap on every level!
    voxel_scale = 0.74 ** (target_level - 1)
    voxel_size = float(max(0.0028, base_voxel * voxel_scale))
    target_polys = min(MAX_PROGRESSIVE_TRIS, 9_000 + 8_500 * (target_level - 1))

    for g in geoms:
        max_dim = max(g["size"][0], g["size"][1]) if g["type"] in ("capsule", "cylinder") else max(g["size"])
        g["accent"] = bool(g["visual"] and max_dim < base_voxel * 3.0)

    with tempfile.TemporaryDirectory(prefix=f"unite_bskin_{cid}_") as tmp:
        tmp_p = Path(tmp)
        spec_path = tmp_p / "spec.json"
        script_path = tmp_p / "sculpt.py"
        out_npz = tmp_p / "mesh.npz"
        out_meta = tmp_p / "meta.json"
        save_blend_target = (cdir / "source.blend") if save_blend else None
        spec_path.write_text(
            json.dumps(
                {
                    "creature": cid,
                    "detail_level": target_level,
                    "voxel_size": voxel_size,
                    "target_polys": target_polys,
                    "geoms": geoms,
                    "save_blend_path": str(save_blend_target) if save_blend_target else None,
                    "unwrap_uv": bool(unwrap_uv),
                }
            ),
            encoding="utf-8",
        )
        script_path.write_text(_BLENDER_SCULPT, encoding="utf-8")

        proc = subprocess.run(
            [
                blender,
                "-b",
                "--factory-startup",
                "-P",
                str(script_path),
                "--",
                str(spec_path),
                str(out_npz),
                str(out_meta),
            ],
            capture_output=True,
            text=True,
            timeout=240,
            check=False,
        )
        if proc.returncode != 0 or not out_npz.is_file():
            tail = (proc.stderr or proc.stdout or "").strip().splitlines()[-12:]
            raise RuntimeError(f"Blender sculpting failed (exit {proc.returncode}): " + " | ".join(tail))

        with np.load(out_npz) as mesh_data:
            shell_v = mesh_data["shell_verts"].astype(np.float64)
            shell_n = mesh_data["shell_normals"].astype(np.float64)
            shell_f = mesh_data["shell_faces"].astype(np.int32)
        meta = json.loads(out_meta.read_text(encoding="utf-8"))

    n_len = np.linalg.norm(shell_n, axis=1, keepdims=True)
    shell_n = np.where(n_len > 1e-8, shell_n / np.maximum(n_len, 1e-8), np.array([0.0, 0.0, 1.0]))

    shell_geoms = [g for g in geoms if not g.get("accent")] or geoms
    blend_sigma = max(0.018, min(0.05, base_voxel * 3.5))
    shell_j, shell_w, _ = _compute_smooth_weights(
        shell_v, shell_geoms, len(bodies), parent_of, children_of, blend_sigma
    )

    tri_centroids = (shell_v[shell_f[:, 0]] + shell_v[shell_f[:, 1]] + shell_v[shell_f[:, 2]]) / 3.0
    fc_dists = np.stack([_point_to_geom_dist(tri_centroids, g) for g in shell_geoms], axis=1)
    tri_geom = np.argmin(fc_dists, axis=1)

    mat_index: dict[tuple[int, int, int, int], int] = {}
    materials: list[dict] = []
    metallic = min(0.38, 0.22 + 0.04 * (target_level - 1))
    roughness = max(0.30, 0.44 - 0.03 * (target_level - 1))

    def get_mat_idx(rgba: list[float]) -> int:
        key = _quantize_rgba(rgba)
        if key not in mat_index:
            mat_index[key] = len(materials)
            materials.append(
                {
                    "name": f"mat_{len(materials)}",
                    "pbrMetallicRoughness": {
                        "baseColorFactor": [round(c / 255.0, 4) for c in key],
                        "metallicFactor": round(metallic, 3),
                        "roughnessFactor": round(roughness, 3),
                    },
                    "doubleSided": False,
                }
            )
        return mat_index[key]

    parts: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, int]] = []

    def to_yup_vec(arr: np.ndarray) -> np.ndarray:
        return (arr @ BS.ZUP_TO_YUP.T).astype(np.float32)

    tri_mat = np.array([get_mat_idx(shell_geoms[gi]["rgba"]) for gi in tri_geom], dtype=np.int32)
    for mi in sorted(set(tri_mat.tolist())):
        f_sub = shell_f[tri_mat == mi]
        if len(f_sub) == 0:
            continue
        used, inv = np.unique(f_sub.ravel(), return_inverse=True)
        f_local = inv.reshape(-1, 3).astype(np.uint32)
        parts.append((to_yup_vec(shell_v[used]), to_yup_vec(shell_n[used]), f_local, shell_j[used], shell_w[used], mi))

    for acc in meta.get("accents", []):
        av = np.asarray(acc["verts"], dtype=np.float64)
        an = np.asarray(acc["normals"], dtype=np.float64)
        af = np.asarray(acc["faces"], dtype=np.uint32)
        if len(av) == 0 or len(af) == 0:
            continue
        bi = int(acc["body_index"])
        aj = np.zeros((len(av), 4), dtype=np.uint16)
        aj[:, 0] = bi
        aw = np.zeros((len(av), 4), dtype=np.float32)
        aw[:, 0] = 1.0
        parts.append((to_yup_vec(av), to_yup_vec(an), af, aj, aw, get_mat_idx(acc["rgba"])))

    nodes: list[dict] = [{"name": "unite_root", "rotation": BS.ROOT_QUAT_XYZW, "children": []}]
    joint_nodes: list[int] = []
    ibms: list[np.ndarray] = []
    world = {b: BS._world_T(d, b) for b in bodies}

    for b in bodies:
        parent = int(m.body_parentid[b])
        local = world[b] if parent == 0 else np.linalg.inv(world[parent]) @ world[b]
        t, q = BS._mat_to_trs(local)
        node: dict = {"name": BS._body_name(m, b), "translation": t, "rotation": q}
        ni = len(nodes)
        nodes.append(node)
        joint_nodes.append(ni)
        parent_node = 0 if parent == 0 else 1 + body_id_to_idx[parent]
        nodes[parent_node].setdefault("children", []).append(ni)
        ibms.append(np.linalg.inv(BS._yup(world[b])).T.reshape(-1).astype(np.float32))

    bin_ = BS._Bin()
    primitives = []
    total_verts = 0
    total_tris = 0
    for v_yup, n_yup, faces_u32, j_u16, w_f32, mi in parts:
        total_verts += len(v_yup)
        total_tris += len(faces_u32)
        pos_acc = bin_.add(v_yup, 5126, "VEC3", 34962, minmax=True)
        nrm_acc = bin_.add(n_yup, 5126, "VEC3", 34962)
        jnt_acc = bin_.add(j_u16, 5123, "VEC4", 34962)
        wgt_acc = bin_.add(w_f32, 5126, "VEC4", 34962)
        idx_acc = bin_.add(faces_u32.reshape(-1, 1), 5125, "SCALAR", 34963)
        primitives.append(
            {
                "attributes": {
                    "POSITION": pos_acc,
                    "NORMAL": nrm_acc,
                    "JOINTS_0": jnt_acc,
                    "WEIGHTS_0": wgt_acc,
                },
                "indices": idx_acc,
                "material": mi,
            }
        )

    ibm_acc = bin_.add(np.stack(ibms, axis=0), 5126, "MAT4")
    mesh_node = len(nodes)
    nodes.append({"name": f"{cid}_skin", "mesh": 0, "skin": 0})

    gltf = {
        "asset": {
            "version": "2.0",
            "generator": GENERATOR_TAG,
            "extras": {
                "unite": {
                    "creature": cid,
                    "contract_version": contract.get("contract_version"),
                    "morphology_sha256": contract["hashes"]["morphology_sha256"],
                    "imported": True,
                    "detail_level": target_level,
                    "skinning": "blender_voxel_smooth: headless Blender progressive remeshed skin with joint weights",
                    "voxel_size_m": round(voxel_size, 5),
                }
            },
        },
        "scene": 0,
        "scenes": [{"nodes": [0, mesh_node]}],
        "nodes": nodes,
        "materials": materials,
        "meshes": [{"name": cid, "primitives": primitives}],
        "skins": [
            {
                "name": f"{cid}_rig",
                "skeleton": 0,
                "joints": joint_nodes,
                "inverseBindMatrices": ibm_acc,
            }
        ],
        "buffers": [{"byteLength": len(bin_.data)}],
        "bufferViews": bin_.views,
        "accessors": bin_.accessors,
    }

    out_glb = cdir / BS.SKIN
    BS._write_glb(out_glb, gltf, bytes(bin_.data))
    _stamp_import_json(cdir, target_level)
    # Bump creatures/<id>/model_version.json so exported apps and UNITE Home detect the newer model version.
    import datetime as _dt

    vpath = cdir / "model_version.json"
    prev_ver = 1
    if vpath.is_file():
        try:
            prev_ver = max(1, int(json.loads(vpath.read_text(encoding="utf-8")).get("version") or 1))
        except (OSError, ValueError, TypeError, json.JSONDecodeError):
            prev_ver = 1
    model_version = max(prev_ver + 1, 1 + target_level)
    vpath.write_text(
        json.dumps(
            {
                "version": model_version,
                "skin_detail_level": target_level,
                "updated_at": _dt.datetime.now(_dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
            },
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )
    lod_files = _export_decimated_lods(cdir) if export_lods else []
    blend_file = cdir / "source.blend"
    blend_rel = f"creatures/{cid}/source.blend" if save_blend and blend_file.is_file() else None

    errs = BS.check(cid)
    if errs:
        raise RuntimeError("Generated skin.glb failed build_skin --check: " + "; ".join(errs))

    try:
        rel_glb = str(out_glb.relative_to(L.UNITE)).replace("\\", "/")
    except ValueError:
        rel_glb = f"creatures/{cid}/{BS.SKIN}"
    return {
        "ok": True,
        "id": cid,
        "creature": cid,
        "model_version": model_version,
        "skin_glb": rel_glb,
        "blend_file": blend_rel,
        "lods": lod_files,
        "uv_unwrapped": bool(unwrap_uv),
        "bytes": out_glb.stat().st_size,
        "bones": len(bodies),
        "verts": total_verts,
        "tris": total_tris,
        "materials": len(materials),
        "voxel_size_m": round(voxel_size, 5),
        "previous_level": prev_level,
        "detail_level": target_level,
    }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("creature", help="UNITE creature id under unite/creatures/<id>")
    ap.add_argument("--refine", action="store_true", help="Increment mesh detail level on each run (0->1->2->3...)")
    ap.add_argument("--level", type=int, default=None, help="Explicit target detail level (>= 1)")
    ap.add_argument("--blender", default=None, help="Explicit path to blender executable")
    ap.add_argument("--no-save-blend", action="store_true", help="Skip saving editable creatures/<id>/source.blend")
    ap.add_argument("--export-lods", action="store_true", help="Also emit decimated skin_lod1.glb and skin_lod2.glb")
    ap.add_argument("--unwrap-uv", action="store_true", help="Run Smart UV Project on the saved .blend scene")
    ap.add_argument("--json", action="store_true", help="Emit single-line JSON summary to stdout")
    a = ap.parse_args(argv)
    try:
        res = build_blender_skin(
            a.creature,
            a.blender,
            refine=a.refine,
            level=a.level,
            save_blend=not a.no_save_blend,
            export_lods=a.export_lods,
            unwrap_uv=a.unwrap_uv,
        )
        if a.json:
            print(json.dumps(res))
        else:
            print(
                f"OK {res['creature']}: Lv {res['previous_level']} -> Lv {res['detail_level']} "
                f"({res['verts']:,} verts, {res['tris']:,} tris, {res['bones']} bones, {res['bytes'] // 1024} KB)"
            )
        return 0
    except Exception as exc:
        if a.json:
            print(json.dumps({"ok": False, "creature": a.creature, "error": str(exc)}))
        else:
            print(f"ERROR {a.creature}: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
