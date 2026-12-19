"""Rigged-mesh input for tools/unite_import.py: read a skinned glTF 2.0 binary (.glb), convert an .fbx to one with
headless Blender, and write the small synthetic rigs the importer's --selftest uses.

    rig = read_glb("kim.glb")      # Rig: bones (names, parents, bind world matrices) + skinned vertices + weights

What a Rig holds (glTF space: metres, Y-up, +Z is the model's front by glTF convention):
  bone_names[i], bone_parent[i] (-1 for a root), bone_world[i] (4x4 bind/world matrix of the joint node)
  verts (N, 3) bind-pose positions in world space, faces (M, 3), weights as a dense (N, n_bones) float32 matrix
  prims: [(face_start, face_count, material_index)], materials: [{"name", "color", "texture"}], uv (N, 2) or None,
  images: [{"mime", "data"}] (only when the file embeds them)

Bind pose = the pose the file is in. Each vertex is skinned with the file's own node transforms and inverse bind
matrices (v_world = sum_k w_k * G_k * IBM_k * v), so the mesh and the bones agree even when a file's nodes are not
exactly at the bind pose. Meshes that are not skinned but hang under a bone node (eyes, hair, props) are weighted
100 % to that bone. Animations, morph targets and cameras are ignored.
"""

from __future__ import annotations

import json
import math
import os
import shutil
import struct
import subprocess
import tempfile
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np


class BadInput(SystemExit):
    """The input cannot be imported as given (not a rigged glTF/FBX, unreadable, bad arguments): exit code 2."""

    def __init__(self, msg):
        super().__init__(msg)

        self.msg = msg


# Only rigged meshes are imported (owner, 2026-12-02): auto-rigging a bare mesh is not part of UNITE.
NOT_RIGGED = (
    "this mesh has no skeleton and skin weights, and only rigged meshes can be added. Rig it first "
    "(Mixamo, AccuRig, Mesh2Motion or Blender), then upload the rigged .fbx or .glb."
)


BLENDER_DEFAULT = r"C:/Program Files/Blender Foundation/Blender 5.3/blender.exe"

_FBX_TO_GLB = r"""
import sys, bpy
argv = sys.argv[sys.argv.index("--") + 1:]
src, dst, textures = argv[0], argv[1], argv[2] == "1"
bpy.ops.wm.read_factory_settings(use_empty=True)
bpy.ops.import_scene.fbx(filepath=src, automatic_bone_orientation=False)
for o in bpy.data.objects:
    if o.animation_data:
        o.animation_data_clear()
    if o.type == "ARMATURE":
        o.data.pose_position = "REST"   # export the bind pose, never a stored animation frame
arms = [o for o in bpy.data.objects if o.type == "ARMATURE"]
# bake object rotation/scale (FBX's 0.01 cm scale and -90 deg X) into the data, so the exported bones and the mesh
# share one frame; some exporters otherwise leave the joints in Z-up while the mesh is Y-up
bpy.ops.object.select_all(action="DESELECT")
for o in bpy.data.objects:
    if o.type in ("ARMATURE", "MESH"):
        o.select_set(True)
if arms:
    bpy.context.view_layer.objects.active = arms[0]
    bpy.ops.object.transform_apply(location=False, rotation=True, scale=True)
print("UNITE_ARMATURES", len(arms), sum(len(a.data.bones) for a in arms))
bpy.ops.export_scene.gltf(filepath=dst, export_format="GLB", export_skins=True, export_animations=False,
    export_apply=False, export_yup=True, export_morph=False,
    export_image_format="AUTO" if textures else "NONE", export_materials="EXPORT")
print("UNITE_WROTE", dst)
"""


@dataclass
class Rig:
    bone_names: list[str]
    bone_parent: list[int]
    bone_world: np.ndarray  # (B, 4, 4)
    verts: np.ndarray  # (N, 3)
    faces: np.ndarray  # (M, 3) int64
    weights: np.ndarray  # (N, B) float32, rows sum to 1
    prims: list[tuple[int, int, int]] = field(default_factory=list)
    materials: list[dict] = field(default_factory=list)
    uv: np.ndarray | None = None
    images: list[dict] = field(default_factory=list)
    source: str = ""

    def transformed(self, R: np.ndarray, t: np.ndarray, s: float) -> Rig:
        """x -> s * R x + t for vertices and bone positions; bone rotations are pre-multiplied by R."""
        bw = self.bone_world.copy()
        bw[:, :3, :3] = R @ bw[:, :3, :3]
        bw[:, :3, 3] = (s * (R @ self.bone_world[:, :3, 3].T)).T + t
        v = (s * (R @ self.verts.T)).T + t
        return Rig(
            self.bone_names,
            self.bone_parent,
            bw,
            v,
            self.faces,
            self.weights,
            self.prims,
            self.materials,
            self.uv,
            self.images,
            self.source,
        )


# ---------------------------------------------------------------- GLB reading


def _read_chunks(path: Path):
    raw = Path(path).read_bytes()
    magic, version, _ = struct.unpack_from("<4sII", raw, 0)
    if magic != b"glTF" or version != 2:
        raise BadInput(f"{path}: not a glTF 2.0 binary (.glb)")
    off, gltf, binary = 12, None, b""
    while off < len(raw):
        ln, typ = struct.unpack_from("<I4s", raw, off)
        chunk = raw[off + 8 : off + 8 + ln]
        if typ == b"JSON":
            gltf = json.loads(chunk)
        elif typ == b"BIN\0":
            binary = chunk
        off += 8 + ln
    if gltf is None:
        raise BadInput(f"{path}: no JSON chunk")
    return gltf, binary


_COMP = {5120: np.int8, 5121: np.uint8, 5122: np.int16, 5123: np.uint16, 5125: np.uint32, 5126: np.float32}
_WIDTH = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4, "MAT4": 16}


def _accessor(gltf, binary, i) -> np.ndarray:
    a = gltf["accessors"][i]
    if "sparse" in a:
        raise BadInput("sparse glTF accessors are not supported; re-export without them")
    dt = np.dtype(_COMP[a["componentType"]])
    width = _WIDTH[a["type"]]
    count = a["count"]
    if "bufferView" not in a:
        return np.zeros((count, width), dtype=dt)
    v = gltf["bufferViews"][a["bufferView"]]
    if v.get("buffer", 0) != 0:
        raise BadInput("only single-buffer .glb files are supported")
    off = v.get("byteOffset", 0) + a.get("byteOffset", 0)
    stride = v.get("byteStride", 0) or dt.itemsize * width
    if stride == dt.itemsize * width:
        out = np.frombuffer(binary, dtype=dt, count=count * width, offset=off).reshape(count, width)
    else:
        rows = [np.frombuffer(binary, dtype=dt, count=width, offset=off + k * stride) for k in range(count)]
        out = np.stack(rows) if rows else np.zeros((0, width), dtype=dt)
    if a.get("normalized"):
        out = out.astype(np.float64) / float(np.iinfo(dt).max)
    return out


def _node_local(n) -> np.ndarray:
    if "matrix" in n:
        return np.array(n["matrix"], dtype=np.float64).reshape(4, 4).T
    T = np.eye(4)
    x, y, z, w = n.get("rotation", [0, 0, 0, 1])
    R = np.array(
        [
            [1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
            [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
            [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)],
        ]
    )
    T[:3, :3] = R * np.array(n.get("scale", [1, 1, 1]))[None, :]
    T[:3, 3] = n.get("translation", [0, 0, 0])
    return T


def read_glb(path) -> Rig:
    gltf, binary = _read_chunks(Path(path))
    nodes = gltf.get("nodes", [])
    parent = {}
    for i, n in enumerate(nodes):
        for c in n.get("children", []):
            parent[c] = i
    world = [None] * len(nodes)

    def G(i):
        if world[i] is None:
            loc = _node_local(nodes[i])
            world[i] = (G(parent[i]) @ loc) if i in parent else loc
        return world[i]

    skins = gltf.get("skins", [])
    if not skins:
        raise BadInput(f"{Path(path).name}: {NOT_RIGGED}")
    # bones = the union of every skin's joints, by node index
    bone_nodes = []
    for s in skins:
        for j in s["joints"]:
            if j not in bone_nodes:
                bone_nodes.append(j)
    bset = set(bone_nodes)
    bidx = {n: k for k, n in enumerate(bone_nodes)}

    def bone_parent(n):
        p = parent.get(n)
        while p is not None and p not in bset:
            p = parent.get(p)
        return -1 if p is None else bidx[p]

    def bone_ancestor(n):
        p = n
        while p is not None and p not in bset:
            p = parent.get(p)
        return None if p is None else bidx[p]

    names = []
    for k, n in enumerate(bone_nodes):
        nm = nodes[n].get("name") or f"bone_{k}"
        names.append(nm)
    B = len(bone_nodes)

    materials = []
    for m in gltf.get("materials", []):
        pbr = m.get("pbrMetallicRoughness", {})
        tex = pbr.get("baseColorTexture", {}).get("index")
        img = None
        if tex is not None and tex < len(gltf.get("textures", [])):
            img = gltf["textures"][tex].get("source")
        materials.append(
            {
                "name": m.get("name", "material"),
                "color": list(pbr.get("baseColorFactor", [0.8, 0.8, 0.8, 1.0])),
                "texture": img,
            }
        )
    images = []
    for im in gltf.get("images", []):
        if "bufferView" in im:
            v = gltf["bufferViews"][im["bufferView"]]
            o = v.get("byteOffset", 0)
            images.append({"mime": im.get("mimeType", "image/png"), "data": binary[o : o + v["byteLength"]]})
        else:
            images.append(None)

    V, F, W, UV, prims = [], [], [], [], []
    has_uv = True
    base = 0
    nface = 0
    for ni, n in enumerate(nodes):
        if "mesh" not in n:
            continue
        mesh = gltf["meshes"][n["mesh"]]
        skin = skins[n["skin"]] if "skin" in n else None
        rigid_bone = None if skin is not None else bone_ancestor(ni)
        if skin is None and rigid_bone is None:
            print(f"  note: mesh node {n.get('name')!r} is neither skinned nor under a bone; ignored")
            continue
        if skin is not None:
            if "inverseBindMatrices" in skin:
                ibm = (
                    _accessor(gltf, binary, skin["inverseBindMatrices"])
                    .astype(np.float64)
                    .reshape(-1, 4, 4)
                    .transpose(0, 2, 1)
                )
            else:
                ibm = np.tile(np.eye(4), (len(skin["joints"]), 1, 1))
            jm = np.stack([G(j) @ ibm[k] for k, j in enumerate(skin["joints"])])  # skinning matrices
            jmap = np.array([bidx[j] for j in skin["joints"]])
        for p in mesh["primitives"]:
            if p.get("mode", 4) != 4:
                continue
            at = p["attributes"]
            pos = _accessor(gltf, binary, at["POSITION"]).astype(np.float64)
            nv = len(pos)
            w = np.zeros((nv, B), dtype=np.float32)
            if skin is not None:
                ph = np.c_[pos, np.ones(nv)]
                out = np.zeros((nv, 3))
                total = np.zeros(nv)
                k = 0
                while f"JOINTS_{k}" in at:
                    J = _accessor(gltf, binary, at[f"JOINTS_{k}"]).astype(np.int64)
                    Wk = _accessor(gltf, binary, at[f"WEIGHTS_{k}"]).astype(np.float64)
                    for c in range(4):
                        wc = Wk[:, c]
                        nz = wc > 0
                        if not nz.any():
                            continue
                        M = jm[J[nz, c]]
                        out[nz] += wc[nz, None] * np.einsum("nij,nj->ni", M, ph[nz])[:, :3]
                        total[nz] += wc[nz]
                        np.add.at(w, (np.nonzero(nz)[0], jmap[J[nz, c]]), wc[nz].astype(np.float32))
                    k += 1
                if k == 0:
                    raise BadInput(f"mesh {mesh.get('name')!r} has a skin but no JOINTS_0/WEIGHTS_0")
                bad = total < 1e-6
                if bad.any():  # unweighted vertices: leave them where the mesh node puts them, on the root bone
                    out[bad] = (G(ni) @ ph[bad].T).T[:, :3]
                    w[bad, 0] = 1.0
                    total[bad] = 1.0
                pos_w = out / total[:, None]
            else:
                pos_w = (G(ni) @ np.c_[pos, np.ones(nv)].T).T[:, :3]
                w[:, rigid_bone] = 1.0
            s = w.sum(axis=1, keepdims=True)
            w /= np.where(s > 0, s, 1.0)
            if "indices" in p:
                idx = _accessor(gltf, binary, p["indices"]).reshape(-1).astype(np.int64)
            else:
                idx = np.arange(nv, dtype=np.int64)
            f = idx.reshape(-1, 3)
            if np.linalg.det(G(ni)[:3, :3]) < 0 and skin is None:
                f = f[:, ::-1]
            if "TEXCOORD_0" in at:
                UV.append(_accessor(gltf, binary, at["TEXCOORD_0"]).astype(np.float32))
            else:
                has_uv = False
            V.append(pos_w)
            W.append(w)
            F.append(f + base)
            prims.append((nface, len(f), p.get("material", -1)))
            nface += len(f)
            base += nv
    if not V:
        raise BadInput(f"{path}: no triangle mesh found")
    bw = np.stack([G(n) for n in bone_nodes])
    # strip scale/shear from the bone frames (only their position and rotation matter here)
    for k in range(B):
        U, _, Vt = np.linalg.svd(bw[k, :3, :3])
        Rk = U @ Vt
        if np.linalg.det(Rk) < 0:
            Rk = -Rk
        bw[k, :3, :3] = Rk
    return Rig(
        bone_names=names,
        bone_parent=[bone_parent(n) for n in bone_nodes],
        bone_world=bw,
        verts=np.concatenate(V),
        faces=np.concatenate(F),
        weights=np.concatenate(W),
        prims=prims,
        materials=materials,
        uv=np.concatenate(UV) if (has_uv and UV) else None,
        images=images,
        source=str(path),
    )


# ---------------------------------------------------------------- FBX -> GLB through Blender


def _blender_install_candidates() -> list[Path]:
    """Installed Blender executables under Program Files, newest version first."""
    base = Path("C:/Program Files/Blender Foundation")
    if not base.is_dir():
        return []
    found = [p / "blender.exe" for p in base.glob("Blender *") if (p / "blender.exe").is_file()]
    return sorted(found, key=lambda p: p.parent.name, reverse=True)


def find_blender(explicit: str | None = None) -> str:
    cands = [
        explicit,
        os.environ.get("BLENDER"),
        shutil.which("blender"),
        *_blender_install_candidates(),
        BLENDER_DEFAULT,
    ]
    for cand in cands:
        if cand and Path(cand).exists():
            return str(cand)
    raise BadInput(
        "an .fbx needs Blender to convert it to .glb: install Blender, pass --blender <blender.exe>, or set BLENDER"
    )


def fbx_to_glb(fbx: Path, out_glb: Path, blender: str | None = None, textures: bool = False) -> Path:
    exe = find_blender(blender)
    with tempfile.TemporaryDirectory() as tmp:
        script = Path(tmp) / "fbx_to_glb.py"
        script.write_text(_FBX_TO_GLB, encoding="utf-8")
        r = subprocess.run(
            [
                exe,
                "-b",
                "--factory-startup",
                "--python",
                str(script),
                "--",
                str(fbx),
                str(out_glb),
                "1" if textures else "0",
            ],
            capture_output=True,
            text=True,
            timeout=900,
        )
    if r.returncode != 0 or not Path(out_glb).exists():
        tail = "\n".join((r.stdout + r.stderr).splitlines()[-20:])
        raise BadInput(f"Blender could not convert {fbx}:\n{tail}")
    arm = [ln for ln in r.stdout.splitlines() if ln.startswith("UNITE_ARMATURES")]
    if arm and arm[0].split()[1] == "0":
        raise BadInput(f"{Path(fbx).name}: {NOT_RIGGED}")
    return Path(out_glb)


# ---------------------------------------------------------------- GLB writing (synthetic fixtures)


def write_glb(path: Path, gltf: dict, binary: bytes) -> None:
    js = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
    js += b" " * ((4 - len(js) % 4) % 4)
    binary += b"\0" * ((4 - len(binary) % 4) % 4)
    total = 12 + 8 + len(js) + 8 + len(binary)
    with Path(path).open("wb") as fh:
        fh.write(struct.pack("<4sII", b"glTF", 2, total))
        fh.write(struct.pack("<I4s", len(js), b"JSON") + js)
        fh.write(struct.pack("<I4s", len(binary), b"BIN\0") + binary)


def _tube(a: np.ndarray, b: np.ndarray, r: float, segs: int = 10, rings: int = 6):
    """A closed tube from a to b (capped), vertices + faces."""
    d = b - a
    L = float(np.linalg.norm(d))
    z = d / L if L > 1e-9 else np.array([0, 0, 1.0])
    x = np.cross(z, [0, 0, 1.0])
    if np.linalg.norm(x) < 1e-6:
        x = np.cross(z, [1.0, 0, 0])
    x /= np.linalg.norm(x)
    y = np.cross(z, x)
    verts, faces = [a.copy(), b.copy()], []
    for i in range(rings + 1):
        c = a + d * (i / rings)
        for j in range(segs):
            ph = 2 * math.pi * j / segs
            verts.append(c + r * (math.cos(ph) * x + math.sin(ph) * y))
    for i in range(rings):
        for j in range(segs):
            p = 2 + i * segs + j
            q = 2 + i * segs + (j + 1) % segs
            faces += [(p, q, p + segs), (q, q + segs, p + segs)]
    for j in range(segs):
        faces.append((0, 2 + (j + 1) % segs, 2 + j))
        top = 2 + rings * segs
        faces.append((1, top + j, top + (j + 1) % segs))
    return np.array(verts), np.array(faces)


def synthetic_glb(
    path: Path,
    bones: list[tuple[str, str | None, tuple, float]],
    prefix: str = "",
    extra_bones: list[tuple[str, str]] = (),
) -> Path:
    """A tiny skinned glTF: bones = [(name, parent, head_xyz (glTF Y-up metres), radius)]. Every bone with a radius
    > 0 gets a tube from its head to the mean head of its children (or a short stub); vertices near the two ends are
    blended 70/30 with the neighbouring bone so the weights are genuinely smooth. extra_bones = [(name, parent)]
    are zero-weight bones (twists, ends) placed on their parent's head."""
    heads = {n: np.array(h, dtype=np.float64) for n, _, h, _ in bones}
    parent = {n: p for n, p, _, _ in bones}
    for n, p in extra_bones:
        heads[n] = heads[p] + np.array([0.0, 0.001, 0.0])
        parent[n] = p
    order = [n for n, _, _, _ in bones] + [n for n, _ in extra_bones]
    radius = {n: r for n, _, _, r in bones}
    kids = {n: [k for k in order if parent.get(k) == n and k in radius] for n in order}
    V, F, J, W = [], [], [], []
    base = 0
    idx = {n: i for i, n in enumerate(order)}
    for n in order:
        r = radius.get(n, 0.0)
        if r <= 0:
            continue
        a = heads[n]
        if kids[n]:
            b = np.mean([heads[k] for k in kids[n]], axis=0)
        else:
            p = parent[n]
            d = a - heads[p] if p else np.array([0, 0.1, 0])
            b = a + d / max(np.linalg.norm(d), 1e-9) * max(2.5 * r, 0.05)
        v, f = _tube(a, b, r)
        t = np.clip(((v - a) @ (b - a)) / max(float(np.dot(b - a, b - a)), 1e-12), 0, 1)
        j = np.zeros((len(v), 4), dtype=np.uint16)
        w = np.zeros((len(v), 4), dtype=np.float32)
        j[:, 0] = idx[n]
        w[:, 0] = 1.0
        p = parent[n]
        if p is not None:
            near = t < 0.15
            j[near, 1] = idx[p]
            w[near, 0], w[near, 1] = 0.7, 0.3
        V.append(v)
        F.append(f + base)
        J.append(j)
        W.append(w)
        base += len(v)
    P = np.concatenate(V).astype(np.float32)
    tri = np.concatenate(F).astype(np.uint32).reshape(-1)
    Jn = np.concatenate(J)
    Wn = np.concatenate(W)

    buf = bytearray()
    views, accs = [], []

    def add(arr, comp, typ, minmax=False):
        while len(buf) % 4:
            buf.append(0)
        raw = np.ascontiguousarray(arr).tobytes()
        views.append({"buffer": 0, "byteOffset": len(buf), "byteLength": len(raw)})
        buf.extend(raw)
        a = {
            "bufferView": len(views) - 1,
            "componentType": comp,
            "count": int(arr.shape[0]),
            "type": {1: "SCALAR", 3: "VEC3", 4: "VEC4", 16: "MAT4"}[arr.shape[1] if arr.ndim > 1 else 1],
        }
        if minmax:
            a["min"], a["max"] = arr.min(axis=0).tolist(), arr.max(axis=0).tolist()
        accs.append(a)
        return len(accs) - 1

    nodes = []
    for n in order:
        p = parent[n]
        t = heads[n] - (heads[p] if p else 0.0)
        nodes.append({"name": prefix + n, "translation": [float(x) for x in t]})
    for n in order:
        p = parent[n]
        if p:
            nodes[idx[p]].setdefault("children", []).append(idx[n])
    roots = [idx[n] for n in order if parent[n] is None]
    ibm = np.stack(
        [
            np.linalg.inv(np.block([[np.eye(3), heads[n][:, None]], [np.zeros((1, 3)), np.ones((1, 1))]])).T.reshape(-1)
            for n in order
        ]
    ).astype(np.float32)
    a_pos = add(P, 5126, 3, True)
    a_j = add(Jn, 5123, 4)
    a_w = add(Wn, 5126, 4)
    a_i = add(tri.reshape(-1, 1), 5125, 1)
    a_ibm = add(ibm, 5126, 16)
    mesh_node = len(nodes)
    nodes.append({"name": "body", "mesh": 0, "skin": 0})
    gltf = {
        "asset": {"version": "2.0", "generator": "unite_rig_io.synthetic_glb"},
        "scene": 0,
        "scenes": [{"nodes": roots + [mesh_node]}],
        "nodes": nodes,
        "skins": [{"joints": list(range(len(order))), "inverseBindMatrices": a_ibm}],
        "materials": [{"name": "skin", "pbrMetallicRoughness": {"baseColorFactor": [0.8, 0.6, 0.5, 1]}}],
        "meshes": [
            {
                "primitives": [
                    {
                        "attributes": {"POSITION": a_pos, "JOINTS_0": a_j, "WEIGHTS_0": a_w},
                        "indices": a_i,
                        "material": 0,
                    }
                ]
            }
        ],
        "buffers": [{"byteLength": len(buf)}],
        "bufferViews": views,
        "accessors": accs,
    }
    write_glb(path, gltf, bytes(buf))
    return Path(path)


def _humanoid_heads(names: dict, a_pose: bool = False) -> list[tuple[str, str | None, tuple, float]]:
    """A 1.7 m humanoid in glTF space (Y-up, facing +Z, so its left is +X). names maps part -> bone name."""
    arm_y = 1.40 if not a_pose else 1.30
    out = []

    def add(part, parent_part, h, r):
        out.append((names[part], names[parent_part] if parent_part else None, h, r))

    add("pelvis", None, (0, 0.95, 0), 0.13)
    add("spine", "pelvis", (0, 1.08, 0), 0.13)
    add("chest", "spine", (0, 1.25, 0), 0.15)
    add("neck", "chest", (0, 1.48, 0), 0.05)
    add("head", "neck", (0, 1.58, 0.01), 0.10)
    for s, sx in (("l", 1), ("r", -1)):
        add(f"clavicle_{s}", "chest", (sx * 0.05, 1.42, 0), 0.04)
        add(f"upperarm_{s}", f"clavicle_{s}", (sx * 0.18, arm_y, 0), 0.05)
        el = (sx * 0.46, arm_y, 0) if not a_pose else (sx * 0.38, arm_y - 0.2, 0)
        wr = (sx * 0.72, arm_y, 0) if not a_pose else (sx * 0.56, arm_y - 0.38, 0)
        add(f"forearm_{s}", f"upperarm_{s}", el, 0.04)
        add(f"hand_{s}", f"forearm_{s}", wr, 0.035)
        add(f"thigh_{s}", "pelvis", (sx * 0.10, 0.90, 0), 0.075)
        add(f"shin_{s}", f"thigh_{s}", (sx * 0.10, 0.50, 0.01), 0.055)
        add(f"foot_{s}", f"shin_{s}", (sx * 0.10, 0.09, -0.01), 0.045)
        add(f"toe_{s}", f"foot_{s}", (sx * 0.10, 0.03, 0.13), 0.03)
    return out


MIXAMO_NAMES = {
    "pelvis": "Hips",
    "spine": "Spine",
    "chest": "Spine1",
    "neck": "Neck",
    "head": "Head",
    "clavicle_l": "LeftShoulder",
    "upperarm_l": "LeftArm",
    "forearm_l": "LeftForeArm",
    "hand_l": "LeftHand",
    "thigh_l": "LeftUpLeg",
    "shin_l": "LeftLeg",
    "foot_l": "LeftFoot",
    "toe_l": "LeftToeBase",
    "clavicle_r": "RightShoulder",
    "upperarm_r": "RightArm",
    "forearm_r": "RightForeArm",
    "hand_r": "RightHand",
    "thigh_r": "RightUpLeg",
    "shin_r": "RightLeg",
    "foot_r": "RightFoot",
    "toe_r": "RightToeBase",
}
UE5_NAMES = {
    "pelvis": "pelvis",
    "spine": "spine_01",
    "chest": "spine_03",
    "neck": "neck_01",
    "head": "head",
    **{
        f"{p}_{s}": f"{q}_{s}"
        for s in "lr"
        for p, q in (
            ("clavicle", "clavicle"),
            ("upperarm", "upperarm"),
            ("forearm", "lowerarm"),
            ("hand", "hand"),
            ("thigh", "thigh"),
            ("shin", "calf"),
            ("foot", "foot"),
            ("toe", "ball"),
        )
    },
}


def synthetic_humanoid(path: Path, convention: str) -> Path:
    if convention == "mixamo":
        bones = _humanoid_heads(MIXAMO_NAMES)
        extra = [
            ("LeftHandIndex1", "LeftHand"),
            ("RightHandIndex1", "RightHand"),
            ("HeadTop_End", "Head"),
            ("LeftToe_End", "LeftToeBase"),
            ("RightToe_End", "RightToeBase"),
            ("Spine2", "Spine1"),
        ]
        return synthetic_glb(path, bones, prefix="mixamorig:", extra_bones=extra)
    if convention == "ue5":
        bones = _humanoid_heads(UE5_NAMES, a_pose=True)
        # UE5 has a root bone on the floor above the pelvis, twist bones and IK helpers
        bones = [("root", None, (0, 0, 0), 0.0)] + [(n, p or "root", h, r) for n, p, h, r in bones]
        extra = [
            ("upperarm_twist_01_l", "upperarm_l"),
            ("upperarm_twist_01_r", "upperarm_r"),
            ("lowerarm_twist_01_l", "lowerarm_l"),
            ("calf_twist_01_l", "calf_l"),
            ("thigh_twist_01_r", "thigh_r"),
            ("index_01_l", "hand_l"),
            ("ik_foot_root", "root"),
            ("spine_02", "spine_01"),
            ("neck_02", "neck_01"),
        ]
        return synthetic_glb(path, bones, extra_bones=extra)
    raise ValueError(convention)


def synthetic_quadruped(path: Path) -> Path:
    """A 0.5 m tall dog-like rig with deliberately unhelpful bone names (bone_0 ...), facing glTF +Z."""
    b = [
        ("bone_0", None, (0, 0.50, 0.0), 0.10),  # body centre (root)
        ("bone_1", "bone_0", (0, 0.52, 0.22), 0.09),  # chest
        ("bone_2", "bone_1", (0, 0.62, 0.40), 0.06),  # neck
        ("bone_3", "bone_2", (0, 0.66, 0.50), 0.07),  # head
        ("bone_4", "bone_0", (0, 0.52, -0.26), 0.03),
    ]  # tail
    k = 5
    for fz, attach in ((0.22, "bone_1"), (-0.18, "bone_0")):
        for sx in (1, -1):
            n0, n1, n2 = f"bone_{k}", f"bone_{k + 1}", f"bone_{k + 2}"
            b += [
                (n0, attach, (sx * 0.09, 0.46, fz), 0.045),
                (n1, n0, (sx * 0.10, 0.26, fz + 0.02), 0.035),
                (n2, n1, (sx * 0.10, 0.05, fz - 0.01), 0.03),
            ]
            k += 3
    return synthetic_glb(path, b)
