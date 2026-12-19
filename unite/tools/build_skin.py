# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.1.0",
#   "numpy==2.5.5",
# ]
# ///
"""Build (or check) each UNITE creature's rig + skinned mesh: creatures/<id>/skin.glb.

    python tools/build_skin.py                 # every creature
    python tools/build_skin.py unitree_r1_a5   # a subset
    python tools/build_skin.py --check         # read-only: exit 1 if any skin.glb is missing or does not match

A UNITE model is the physics (creature.xml, contract.json) PLUS a rig + skinned mesh (owner, 2026-12-01; RULES.md R47).
The rig has ONE BONE PER MUJOCO BODY, named after the body and parented like the body tree, so any app or the browser
player drives it by copying MuJoCo body transforms onto bones of the same name (no retargeting). The bind pose is the
creature's home keyframe (contract.action.default), so a brain's default pose is the rest pose.

What this tool writes: every body's visual meshes (geoms that do not collide), or, for a body with none, its collision
primitives tessellated together with any visual primitives (e.g. eyes), each vertex skinned 100 % to its own body's
bone (rigid skinning). That is a valid, checkable starting skin; an artist may replace skin.glb with a smooth
hand-skinned mesh as long as --check still passes (same bones, same hierarchy, same bind pose, weights only on
existing bones).

glTF conventions: metres, Y-up. MuJoCo is Z-up, so the root node "unite_root" carries a -90 deg rotation about X;
bone names, hierarchy and the bind pose are otherwise MuJoCo's. asset.extras.unite records the creature, contract
version, morphology hash and the generator.
"""

from __future__ import annotations

import argparse
import json
import math
import struct
import sys
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pocontract_lib as L  # noqa: E402

SKIN = "skin.glb"
POS_TOL_M = 1e-3  # bind pose vs MuJoCo home: 1 mm (R34's proxy tolerance)
ROT_TOL_DEG = 0.5  # and 0.5 deg
# Z-up (MuJoCo) -> Y-up (glTF): rotate -90 deg about X. As a matrix and as a glTF quaternion (x, y, z, w).
ZUP_TO_YUP = np.array([[1, 0, 0], [0, 0, 1], [0, -1, 0]], dtype=np.float64)
ROOT_QUAT_XYZW = [-math.sqrt(0.5), 0.0, 0.0, math.sqrt(0.5)]


# ---------------------------------------------------------------- MuJoCo side


def _load(cid: str):
    import mujoco

    cdir = L.CREATURES / cid
    m = mujoco.MjModel.from_xml_path(str(cdir / "scene.xml"))
    d = mujoco.MjData(m)
    if m.nkey > 0:
        mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)
    return m, d


def _bodies(m) -> list[int]:
    """The creature's bodies: everything under the world except the scene's own (floor/light live on the world)."""
    return [b for b in range(1, m.nbody)]


def _body_name(m, b: int) -> str:
    import mujoco

    return mujoco.mj_id2name(m, mujoco.mjtObj.mjOBJ_BODY, b) or f"body_{b}"


def _world_T(d, b: int) -> np.ndarray:
    T = np.eye(4)
    T[:3, :3] = d.xmat[b].reshape(3, 3)
    T[:3, 3] = d.xpos[b]
    return T


def _yup(T: np.ndarray) -> np.ndarray:
    R = np.eye(4)
    R[:3, :3] = ZUP_TO_YUP
    return R @ T


# ---------------------------------------------------------------- geometry


def _uv_sphere(r: float, stretch_z: float = 0.0, rings: int = 10, segs: int = 16):
    """Sphere of radius r; with stretch_z > 0 the two hemispheres are pushed apart by +-stretch_z (a capsule)."""
    verts, faces = [], []
    for i in range(rings + 1):
        th = math.pi * i / rings
        z = r * math.cos(th)
        z += stretch_z if i <= rings // 2 else -stretch_z
        for j in range(segs):
            ph = 2 * math.pi * j / segs
            verts.append((r * math.sin(th) * math.cos(ph), r * math.sin(th) * math.sin(ph), z))
    for i in range(rings):
        for j in range(segs):
            a, b = i * segs + j, i * segs + (j + 1) % segs
            c, e = a + segs, b + segs
            faces += [(a, c, b), (b, c, e)]
    return np.array(verts), np.array(faces)


def _cylinder(r: float, h: float, segs: int = 16):
    verts = [(0, 0, h), (0, 0, -h)]
    for z in (h, -h):
        for j in range(segs):
            ph = 2 * math.pi * j / segs
            verts.append((r * math.cos(ph), r * math.sin(ph), z))
    faces = []
    for j in range(segs):
        a, b = 2 + j, 2 + (j + 1) % segs
        c, e = a + segs, b + segs
        faces += [(0, a, b), (1, e, c), (a, c, b), (b, c, e)]
    return np.array(verts, dtype=np.float64), np.array(faces)


def _box(hx: float, hy: float, hz: float):
    v = np.array([[sx * hx, sy * hy, sz * hz] for sx in (-1, 1) for sy in (-1, 1) for sz in (-1, 1)], dtype=np.float64)
    f = [
        (0, 1, 3),
        (0, 3, 2),
        (4, 6, 7),
        (4, 7, 5),
        (0, 4, 5),
        (0, 5, 1),
        (2, 3, 7),
        (2, 7, 6),
        (0, 2, 6),
        (0, 6, 4),
        (1, 5, 7),
        (1, 7, 3),
    ]
    return v, np.array(f)


def _geom_local(m, g: int):
    """Vertices (geom frame) and faces of one geom, or None for types we do not draw (plane, hfield, sdf)."""
    import mujoco

    t, s = int(m.geom_type[g]), m.geom_size[g]
    G = mujoco.mjtGeom
    if t == G.mjGEOM_MESH:
        mid = int(m.geom_dataid[g])
        va, vn = int(m.mesh_vertadr[mid]), int(m.mesh_vertnum[mid])
        fa, fn = int(m.mesh_faceadr[mid]), int(m.mesh_facenum[mid])
        return m.mesh_vert[va : va + vn].astype(np.float64), m.mesh_face[fa : fa + fn].astype(np.int64)
    if t == G.mjGEOM_SPHERE:
        return _uv_sphere(float(s[0]))
    if t == G.mjGEOM_CAPSULE:
        return _uv_sphere(float(s[0]), stretch_z=float(s[1]))
    if t == G.mjGEOM_ELLIPSOID:
        v, f = _uv_sphere(1.0)
        return v * s[:3], f
    if t == G.mjGEOM_CYLINDER:
        return _cylinder(float(s[0]), float(s[1]))
    if t == G.mjGEOM_BOX:
        return _box(*map(float, s[:3]))
    return None


def _skin_geoms(m, bodies: list[int]) -> dict[int, list[int]]:
    """Per body, the geoms to draw. A body whose visual geoms (contype == conaffinity == 0) include a mesh is drawn
    from its visual geoms alone: that mesh is the body's look and its collision primitives are proxies for it (the
    R1). Otherwise every geom is drawn: visual primitives without a mesh are add-ons such as eyes, and drawing only
    them would drop the body itself and leave them floating in the air."""
    import mujoco

    out = {}
    for b in bodies:
        gs = [g for g in range(m.ngeom) if int(m.geom_bodyid[g]) == b]
        visual = [g for g in gs if m.geom_contype[g] == 0 and m.geom_conaffinity[g] == 0]
        has_mesh = any(int(m.geom_type[g]) == mujoco.mjtGeom.mjGEOM_MESH for g in visual)
        out[b] = visual if has_mesh else gs
    return out


def _simplify(v: np.ndarray, f: np.ndarray, cell: float) -> tuple[np.ndarray, np.ndarray]:
    """Vertex clustering: merge vertices within the same `cell`-sized grid box (their mean), drop collapsed triangles.
    The source part meshes are CAD-dense (the R1's 42 STLs are ~230k vertices); a display skin does not need that."""
    if cell <= 0 or len(v) < 2000:
        return v, f
    key = np.floor(v / cell).astype(np.int64)
    _, inv, counts = np.unique(key, axis=0, return_inverse=True, return_counts=True)
    inv = inv.reshape(-1)
    nv = np.zeros((counts.size, 3))
    np.add.at(nv, inv, v)
    nv /= counts[:, None]
    nf = inv[f]
    keep = (nf[:, 0] != nf[:, 1]) & (nf[:, 1] != nf[:, 2]) & (nf[:, 0] != nf[:, 2])
    nf = np.unique(np.sort(nf[keep], axis=1), axis=0, return_index=True)[1]
    nf = inv[f][keep][np.sort(nf)]
    return nv, nf


def _normals(v: np.ndarray, f: np.ndarray) -> np.ndarray:
    n = np.zeros_like(v)
    fn = np.cross(v[f[:, 1]] - v[f[:, 0]], v[f[:, 2]] - v[f[:, 0]])
    for k in range(3):
        np.add.at(n, f[:, k], fn)
    ln = np.linalg.norm(n, axis=1, keepdims=True)
    ln[ln < 1e-12] = 1.0
    return n / ln


# ---------------------------------------------------------------- glTF writing


class _Bin:
    def __init__(self):
        self.data = bytearray()
        self.views, self.accessors = [], []

    def add(
        self,
        arr: np.ndarray,
        comp: int,
        typ: str,
        target: int | None = None,
        minmax: bool = False,
        normalized: bool = False,
    ) -> int:
        while len(self.data) % 4:
            self.data.append(0)
        raw = arr.tobytes()
        view = {"buffer": 0, "byteOffset": len(self.data), "byteLength": len(raw)}
        if target:
            view["target"] = target
        self.data += raw
        self.views.append(view)
        acc = {"bufferView": len(self.views) - 1, "componentType": comp, "count": int(arr.shape[0]), "type": typ}
        if normalized:
            acc["normalized"] = True
        if minmax:
            acc["min"] = arr.min(axis=0).tolist()
            acc["max"] = arr.max(axis=0).tolist()
        self.accessors.append(acc)
        return len(self.accessors) - 1


def _mat_to_trs(T: np.ndarray):
    """Local 4x4 (rotation + translation only) -> glTF translation, rotation (x, y, z, w)."""
    import mujoco

    q = np.zeros(4)
    mujoco.mju_mat2Quat(q, np.ascontiguousarray(T[:3, :3]).reshape(-1))
    w, x, y, z = q
    return T[:3, 3].tolist(), [float(x), float(y), float(z), float(w)]


def _imported_skin(path: Path) -> bool:
    try:
        return bool(_read_glb(path)[0].get("asset", {}).get("extras", {}).get("unite", {}).get("imported"))
    except (ValueError, OSError, json.JSONDecodeError):
        return False


def restamp(cid: str) -> Path:
    """An imported creature's skin is the artist's mesh (tools/unite_import.py), never regenerated from capsules.
    After a contract change that leaves the bodies where they were (e.g. an edited role_map.json), only the recorded
    morphology hash and contract version are updated; --check still proves the bones and bind pose."""
    path = L.CREATURES / cid / SKIN
    gltf, binary = _read_glb(path)
    contract = json.loads((L.CREATURES / cid / "contract.json").read_text(encoding="utf-8"))
    u = gltf["asset"]["extras"]["unite"]
    u["morphology_sha256"] = contract["hashes"]["morphology_sha256"]
    u["contract_version"] = int(contract.get("contract_version", L.CONTRACT_MAJOR))
    _write_glb(path, gltf, binary)
    print(
        f"  kept {path.relative_to(L.UNITE)} (imported mesh; hash restamped, re-import with unite_import.py to "
        "change it)"
    )
    return path


def build(cid: str, cell: float = 0.004) -> Path | None:
    if L.is_primitive(cid):
        print(f"  {cid}: primitive creature (tools/unite_primitive.py), its MuJoCo shapes are its visuals: no {SKIN}")
        return None
    if _imported_skin(L.CREATURES / cid / SKIN):
        return restamp(cid)
    m, d = _load(cid)
    contract = json.loads((L.CREATURES / cid / "contract.json").read_text(encoding="utf-8"))
    bodies = _bodies(m)
    index = {b: i for i, b in enumerate(bodies)}  # body id -> joint (bone) index in the skin

    # Nodes: 0 = unite_root (Z-up -> Y-up), 1..n = one bone per body, n+1 = the skinned mesh node.
    nodes = [{"name": "unite_root", "rotation": ROOT_QUAT_XYZW, "children": []}]
    for b in bodies:
        p = int(m.body_parentid[b])
        local = np.linalg.inv(_world_T(d, p)) @ _world_T(d, b) if p != 0 else _world_T(d, b)
        t, r = _mat_to_trs(local)
        nodes.append({"name": _body_name(m, b), "translation": t, "rotation": r})
    for b in bodies:
        p = int(m.body_parentid[b])
        parent = nodes[0] if p == 0 else nodes[1 + index[p]]
        parent.setdefault("children", []).append(1 + index[b])

    # Geometry: bind-pose positions in the Y-up model space, every vertex weighted 1.0 to its body's bone.
    pos, nrm, jnt, idx = [], [], [], []
    base = 0
    for b, gs in _skin_geoms(m, bodies).items():
        for g in gs:
            geo = _geom_local(m, g)
            if geo is None:
                continue
            v, f = _simplify(*geo, cell=cell)
            Rg, pg = d.geom_xmat[g].reshape(3, 3), d.geom_xpos[g]
            vw = (v @ Rg.T + pg) @ ZUP_TO_YUP.T
            pos.append(vw)
            nrm.append(_normals(vw, f))
            jnt.append(np.full(len(vw), index[b], dtype=np.uint16))
            idx.append(f + base)
            base += len(vw)
    P = np.concatenate(pos).astype(np.float32)
    N = np.concatenate(nrm).astype(np.float32)
    J = np.zeros((len(P), 4), dtype=np.uint16)
    J[:, 0] = np.concatenate(jnt)
    W = np.zeros((len(P), 4), dtype=np.float32)
    W[:, 0] = 1.0
    tri_idx = np.concatenate(idx).astype(np.uint32).reshape(-1)

    # column-major inverse bind matrices
    ibm = np.stack([np.linalg.inv(_yup(_world_T(d, b))).T.reshape(-1) for b in bodies]).astype(np.float32)

    bin_ = _Bin()
    a_pos = bin_.add(P, 5126, "VEC3", 34962, minmax=True)
    a_nrm = bin_.add(N, 5126, "VEC3", 34962)
    a_jnt = bin_.add(J, 5123, "VEC4", 34962)
    a_wgt = bin_.add(W, 5126, "VEC4", 34962)
    a_idx = bin_.add(tri_idx.reshape(-1, 1), 5125, "SCALAR", 34963)
    a_ibm = bin_.add(ibm, 5126, "MAT4")
    mesh_node = len(nodes)
    nodes.append({"name": f"{cid}_skin", "mesh": 0, "skin": 0})

    gltf = {
        "asset": {
            "version": "2.0",
            "generator": "PoPunkouterSoftware unite/tools/build_skin.py",
            "extras": {
                "unite": {
                    "creature": cid,
                    "contract_version": int(contract.get("contract_version", L.CONTRACT_MAJOR)),
                    "morphology_sha256": contract["hashes"]["morphology_sha256"],
                    "bind_pose": "home keyframe (contract.action.default)",
                    "rig": "one bone per MuJoCo body, named and parented like the body tree",
                    "skinning": "rigid: each vertex 100 % on its own body's bone",
                    "up": "Y (unite_root rotates MuJoCo Z-up by -90 deg about X)",
                    "mujoco": __import__("mujoco").__version__,
                }
            },
        },
        "scene": 0,
        "scenes": [{"nodes": [0, mesh_node]}],
        "nodes": nodes,
        "skins": [
            {
                "name": f"{cid}_rig",
                "skeleton": 0,
                "joints": [1 + index[b] for b in bodies],
                "inverseBindMatrices": a_ibm,
            }
        ],
        "materials": [
            {
                "name": "unite_grey",
                "pbrMetallicRoughness": {
                    "baseColorFactor": [0.72, 0.74, 0.78, 1.0],
                    "metallicFactor": 0.1,
                    "roughnessFactor": 0.6,
                },
            }
        ],
        "meshes": [
            {
                "name": f"{cid}_mesh",
                "primitives": [
                    {
                        "attributes": {"POSITION": a_pos, "NORMAL": a_nrm, "JOINTS_0": a_jnt, "WEIGHTS_0": a_wgt},
                        "indices": a_idx,
                        "material": 0,
                    }
                ],
            }
        ],
        "buffers": [{"byteLength": len(bin_.data)}],
        "bufferViews": bin_.views,
        "accessors": bin_.accessors,
    }
    out = L.CREATURES / cid / SKIN
    _write_glb(out, gltf, bytes(bin_.data))
    print(
        f"  wrote {out.relative_to(L.UNITE)}: {len(bodies)} bones, {len(P):,} vertices, "
        f"{len(tri_idx) // 3:,} triangles, "
        f"{out.stat().st_size / 1e6:.1f} MB"
    )
    return out


def _write_glb(path: Path, gltf: dict, binary: bytes) -> None:
    js = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
    js += b" " * ((4 - len(js) % 4) % 4)
    binary += b"\0" * ((4 - len(binary) % 4) % 4)
    total = 12 + 8 + len(js) + 8 + len(binary)
    with path.open("wb") as fh:
        fh.write(struct.pack("<4sII", b"glTF", 2, total))
        fh.write(struct.pack("<I4s", len(js), b"JSON") + js)
        fh.write(struct.pack("<I4s", len(binary), b"BIN\0") + binary)


# ---------------------------------------------------------------- checking


def _read_glb(path: Path):
    raw = path.read_bytes()
    magic, version, _ = struct.unpack_from("<4sII", raw, 0)
    if magic != b"glTF" or version != 2:
        raise ValueError("not a glTF 2.0 binary")
    jl, _ = struct.unpack_from("<I4s", raw, 12)
    gltf = json.loads(raw[20 : 20 + jl])
    bl, _ = struct.unpack_from("<I4s", raw, 20 + jl)
    return gltf, raw[28 + jl : 28 + jl + bl]


def _accessor(gltf, binary, i) -> np.ndarray:
    a = gltf["accessors"][i]
    v = gltf["bufferViews"][a["bufferView"]]
    dt = {5126: np.float32, 5125: np.uint32, 5123: np.uint16, 5121: np.uint8}[a["componentType"]]
    width = {"SCALAR": 1, "VEC3": 3, "VEC4": 4, "MAT4": 16}[a["type"]]
    off = v.get("byteOffset", 0) + a.get("byteOffset", 0)
    return np.frombuffer(binary, dtype=dt, count=a["count"] * width, offset=off).reshape(a["count"], width)


def _rot_err_deg(A: np.ndarray, B: np.ndarray) -> float:
    c = (np.trace(A[:3, :3].T @ B[:3, :3]) - 1.0) / 2.0
    return math.degrees(math.acos(max(-1.0, min(1.0, c))))


def check(cid: str) -> list[str]:
    path = L.CREATURES / cid / SKIN
    if L.is_primitive(cid):
        # made from code, shapes only: no skin is right, a leftover one would never be drawn
        return (
            [f"{SKIN} present on a primitive creature (delete it: its MuJoCo shapes are its visuals)"]
            if path.exists()
            else []
        )
    if not path.exists():
        return [f"{SKIN} missing (run tools/build_skin.py {cid})"]
    errs = []
    try:
        gltf, binary = _read_glb(path)
    except (ValueError, OSError, json.JSONDecodeError) as e:
        return [f"{SKIN} unreadable: {e}"]
    m, d = _load(cid)
    contract = json.loads((L.CREATURES / cid / "contract.json").read_text(encoding="utf-8"))
    extras = gltf.get("asset", {}).get("extras", {}).get("unite", {})
    if extras.get("morphology_sha256") != contract["hashes"]["morphology_sha256"]:
        errs.append("asset.extras.unite.morphology_sha256 does not match contract.json (rebuild the skin)")
    if extras.get("contract_version") != contract.get("contract_version"):
        errs.append(
            f"skin is for contract v{extras.get('contract_version')}, contract is v{contract.get('contract_version')}"
        )
    if not gltf.get("skins"):
        return errs + ["no skin in the file"]
    skin = gltf["skins"][0]
    nodes = gltf["nodes"]
    bone_names = [nodes[j].get("name") for j in skin["joints"]]
    bodies = _bodies(m)
    body_names = [_body_name(m, b) for b in bodies]
    if sorted(bone_names) != sorted(body_names):
        missing = sorted(set(body_names) - set(bone_names))
        extra = sorted(set(bone_names) - set(body_names))
        errs.append(f"bones != MuJoCo bodies (missing {missing[:5]}, extra {extra[:5]})")
        return errs
    # hierarchy
    parent_of = {}
    for i, n in enumerate(nodes):
        for c in n.get("children", []):
            parent_of[c] = i
    by_name = {nodes[j]["name"]: j for j in skin["joints"]}
    for b in bodies:
        p = int(m.body_parentid[b])
        want = None if p == 0 else _body_name(m, p)
        got_node = parent_of.get(by_name[_body_name(m, b)])
        got = nodes[got_node]["name"] if got_node is not None and got_node in skin["joints"] else None
        if got != want:
            errs.append(f"bone {_body_name(m, b)} has parent {got}, body parent is {want}")
    # bind pose: inverse bind matrices vs MuJoCo home world transforms (Y-up)
    ibm = _accessor(gltf, binary, skin["inverseBindMatrices"]).astype(np.float64)
    for k, j in enumerate(skin["joints"]):
        name = nodes[j]["name"]
        b = bodies[body_names.index(name)]
        bind = np.linalg.inv(ibm[k].reshape(4, 4).T)
        want = _yup(_world_T(d, b))
        dp = float(np.linalg.norm(bind[:3, 3] - want[:3, 3]))
        dr = _rot_err_deg(bind, want)
        if dp > POS_TOL_M or dr > ROT_TOL_DEG:
            errs.append(f"bind pose of {name} off by {dp * 1000:.2f} mm / {dr:.2f} deg (tolerance 1 mm / 0.5 deg)")
    # weights only on existing bones, summing to 1
    for prim in gltf["meshes"][0]["primitives"]:
        J = _accessor(gltf, binary, prim["attributes"]["JOINTS_0"])
        W = _accessor(gltf, binary, prim["attributes"]["WEIGHTS_0"]).astype(np.float64)
        if J.max() >= len(skin["joints"]):
            errs.append("a vertex is weighted to a bone index that does not exist")
        s = W.sum(axis=1)
        if np.abs(s - 1.0).max() > 1e-3:
            errs.append(f"vertex weights do not sum to 1 (worst {np.abs(s - 1.0).max():.4f})")
    return errs


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("creatures", nargs="*")
    ap.add_argument("--check", action="store_true", help="read-only: verify every skin.glb against its physics")
    ap.add_argument(
        "--cell", type=float, default=0.004, help="simplification grid in metres for dense part meshes (0 = off)"
    )
    a = ap.parse_args()
    ids = a.creatures or sorted(p.name for p in L.CREATURES.iterdir() if (p / "contract.json").exists())
    failed = False
    for cid in ids:
        if a.check:
            errs = check(cid)
            print(f"{'OK  ' if not errs else 'FAIL'} {cid}")
            for e in errs:
                print(f"       {e}")
            failed |= bool(errs)
        else:
            build(cid, a.cell)
            errs = check(cid)
            if errs:
                failed = True
                for e in errs:
                    print(f"       {e}")
    print("FAILED" if failed else "OK")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
