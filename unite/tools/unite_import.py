# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.1.0",
#   "numpy==2.5.5",
#   "pyyaml==6.0.4",
#   "pillow==13.0.0",
# ]
# ///
"""Import a RIGGED skinned mesh as a UNITE creature (contract v2.1): skeleton + skin weights in, a trainable
creatures/<id>/ out.

    python tools/unite_import.py kim.fbx --id kim                       # Mixamo, UE5 Mannequin or anything rigged
    python tools/unite_import.py kim.glb --id kim --height-m 1.65 --mass-kg 58
    python tools/unite_import.py dog.glb --id dog --convention generic  # non-humanoid: bodies from the bone tree
    python tools/unite_import.py --selftest                             # synthetic Mixamo, UE5 and quadruped rigs

Input: glTF 2.0 binary (.glb) natively; an .fbx is converted to .glb with headless Blender first (--blender, or the
BLENDER environment variable, or Blender 5.3's default install path). A bare mesh without a skeleton is refused:
auto-rigging is out of scope (rig it in Mixamo, AccuRig or Blender first).

What it does, in order (every assumption is recorded in creatures/<id>/import/import.json):
  1. Reads the rig: bones (names, hierarchy, bind transforms), the skinned vertices in their bind pose, the weights.
     glTF Y-up -> MuJoCo Z-up; metres (an obviously centimetre file is scaled by 0.01, --height-m rescales);
     the creature is turned to face +X with its left on +Y, its soles on z = 0 and its root above the origin.
  2. Maps bones to UNITE canonical roles. Mixamo (mixamorig:*) and the UE5 Mannequin (pelvis, spine_01, thigh_l ...)
     use a name template producing a standard 20-body / 37-joint human agent rig (pelvis, lumbar torso, thoracic
     chest, neck, head, 3-DoF hips/shoulders, knees, 2-DoF ankles, toes, elbows + forearm twist, 2-DoF wrists);
     anything else (generic) is inferred from the geometry: chains that reach the floor are legs, two lateral chains
     off the spine are arms, the top chain is the head. Fingers, toes beyond the first, twist/share/IK/end/face bones
     and bones that carry almost no skin are merged into their kept parent. A quadruped's legs fill the go2 positional
     slots; anything that cannot be inferred stays unmapped (R5).
  3. Bodies: one per kept bone, framed world-aligned at the bind pose. Collision: connected bone-to-bone capsules
     along each bone segment (a hip-to-hip pelvis capsule, vertical torso/chest/neck/head capsules, and a single
     socket-to-socket capsule per limb; a box for feet) — never split by merged twist bones. Mass = geom volume x
     1000 kg/m^3, scaled so the total is --mass-kg (default: 22 kg/m^2 x height^2 for a humanoid, the volume itself
     otherwise). Joints: hinges per role from a range-of-motion table (waist 3, chest 3, neck 2, head 3, shoulder 3,
     elbow 1, forearm twist 1, wrist 2, hip 3, knee 1, ankle 2, toe 1), mapping all 28/28 canonical humanoid roles.
     Position servos whose kp, kd and force limit scale with the load the joint carries (body weight share for legs,
     distal mass x lever otherwise). Home = bind pose.
  4. Emits creature.xml, scene.xml, role_map.json and contract.json through tools/build_creatures.py (which finds
     every creatures/*/import/import.json and rebuilds it like any other source), the golden observations, and
     skin.glb = THE INPUT MESH, re-bound to one bone per MuJoCo body (R47). Merged bones' weights are folded onto
     the kept body they were merged into, so --check's one-bone-per-body rule holds.
  5. Checks it: check_creatures (portable include, split fidelity, contract), build_skin --check, and a 3 s
     zero-action rollout that must stay finite (it may fall).

To change roles afterwards edit creatures/<id>/role_map.json and rerun tools/build_creatures.py <id> (for an imported
creature that file is the input, not just an output), then tools/build_skin.py <id> to restamp the skin.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import re
import shutil
import sys
import tempfile
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pocontract_lib as L  # noqa: E402
import unite_rig_io as RIO  # noqa: E402

TOOL_VERSION = "2.0.0"
DENSITY = 1000.0  # kg/m^3, a human body is 985-1010
BMI = 22.0  # default humanoid mass = BMI x height^2
SAG_RAD = 0.15  # a servo deflects this far under its reference load (sets kp; action_scale = 0.75 x this)
FLOOR_FRAC = 0.04  # a body whose skin comes this close to the floor (x height) is a foot
GL_TO_MJ = np.array([[1, 0, 0], [0, 0, -1], [0, 1, 0]], dtype=np.float64)  # glTF Y-up -> MuJoCo Z-up
OPTION = '<option timestep="0.005" integrator="implicitfast" iterations="10" ls_iterations="20"/>'

# Bones that never become a body: merged into their kept parent (or the root) by name.
DECOR = re.compile(
    r"twist|share|_end$|end$|^ik_|_ik_|ik$|roll$|thumb|index|middle|mid\d|ring|pinky|finger|"
    r"eye|jaw|teeth|tongue|facial|brow|lip|cheek|breast|ribs|hair|cloth|skirt|weapon|prop",
    re.I,
)

# ---------------------------------------------------------------- conventions

SIDES = (("l", "Left", "_l"), ("r", "Right", "_r"))
TEMPLATES = {
    "mixamo": {
        "pelvis": ["Hips"],
        "torso": ["Spine"],
        "chest": ["Spine2", "Spine1"],
        "neck": ["Neck"],
        "head": ["Head"],
        **{
            f"{p}_{s}": [f"{S}{b}"]
            for s, S, _ in SIDES
            for p, b in (
                ("thigh", "UpLeg"),
                ("shin", "Leg"),
                ("foot", "Foot"),
                ("toe", "ToeBase"),
                ("upperarm", "Arm"),
                ("forearm", "ForeArm"),
                ("hand", "Hand"),
            )
        },
    },
    "ue5": {
        "pelvis": ["pelvis"],
        "torso": ["spine_01"],
        "chest": ["spine_03", "spine_02", "spine_04"],
        "neck": ["neck_01"],
        "head": ["head"],
        **{
            f"{p}_{s}": [f"{b}{x}"]
            for s, _, x in SIDES
            for p, b in (
                ("thigh", "thigh"),
                ("shin", "calf"),
                ("foot", "foot"),
                ("toe", "ball"),
                ("upperarm", "upperarm"),
                ("forearm", "lowerarm"),
                ("hand", "hand"),
            )
        },
    },
}
DETECT = {
    "mixamo": {"hips", "spine", "leftupleg", "leftleg", "leftarm", "leftforearm"},
    "ue5": {"pelvis", "spine_01", "thigh_l", "calf_l", "upperarm_l", "lowerarm_l"},
}

# Range of motion (rad) around the arms-down, legs-straight neutral; *_l side, the right side is mirrored where the
# sign of the motion flips (roll, yaw). Axes: pitch = lateral (+Y-ish), roll = forward (+X-ish), yaw = along the bone.
ROM = {
    "hip_pitch": (-2.0, 0.5),
    "hip_roll": (-0.3, 0.8),
    "hip_yaw": (-0.6, 0.6),
    "knee": (0.0, 2.4),
    "ankle_pitch": (-0.7, 0.7),
    "ankle_roll": (-0.35, 0.35),
    "toe": (-0.5, 0.8),
    "waist_yaw": (-0.6, 0.6),
    "waist_roll": (-0.3, 0.3),
    "waist_pitch": (-0.3, 0.7),
    "chest_yaw": (-0.5, 0.5),
    "chest_roll": (-0.25, 0.25),
    "chest_pitch": (-0.25, 0.55),
    "neck_yaw": (-0.5, 0.5),
    "neck_pitch": (-0.35, 0.45),
    "shoulder_pitch": (-2.6, 0.8),
    "shoulder_roll": (-0.4, 2.2),
    "shoulder_yaw": (-1.2, 1.2),
    "elbow": (-2.4, 0.0),
    "forearm_twist": (-1.3, 1.3),
    "wrist": (-1.0, 1.0),
    "wrist_yaw": (-0.45, 0.55),
    "head_yaw": (-1.0, 1.0),
    "head_pitch": (-0.6, 0.8),
    "head_roll": (-0.4, 0.4),
}
MIRROR = {"hip_roll", "hip_yaw", "shoulder_roll", "shoulder_yaw", "forearm_twist", "wrist_yaw"}
# part -> [(role stem or None, axis kind, joint-name stem)]
PART_JOINTS = {
    "torso": [
        ("waist_yaw", "yaw_z", "waist_yaw"),
        ("waist_roll", "roll_x", "waist_roll"),
        (None, "pitch_y", "waist_pitch"),
    ],
    "chest": [
        (None, "yaw_z", "chest_yaw"),
        (None, "roll_x", "chest_roll"),
        (None, "pitch_y", "chest_pitch"),
    ],
    "neck": [
        (None, "yaw_z", "neck_yaw"),
        (None, "pitch_y", "neck_pitch"),
    ],
    "head": [
        ("head_yaw", "yaw_z", "head_yaw"),
        ("head_pitch", "pitch_y", "head_pitch"),
        (None, "roll_x", "head_roll"),
    ],
    "thigh": [("hip_pitch", "pitch", "hip_pitch"), ("hip_roll", "roll", "hip_roll"), ("hip_yaw", "yaw", "hip_yaw")],
    "shin": [("knee", "pitch", "knee")],
    "foot": [("ankle_pitch", "pitch_y", "ankle_pitch"), ("ankle_roll", "roll_x", "ankle_roll")],
    "toe": [("toe", "pitch_y", "toe")],
    "upperarm": [
        ("shoulder_pitch", "pitch", "shoulder_pitch"),
        ("shoulder_roll", "roll", "shoulder_roll"),
        ("shoulder_yaw", "yaw", "shoulder_yaw"),
    ],
    "forearm": [("elbow", "pitch", "elbow"), (None, "yaw", "forearm_twist")],
    "hand": [("wrist", "pitch", "wrist"), (None, "roll", "wrist_yaw")],
}
SIDED = {"thigh", "shin", "foot", "toe", "upperarm", "forearm", "hand"}
LEG_PARTS = ("thigh", "shin", "foot", "toe")
ARM_PARTS = ("upperarm", "forearm", "hand")


def _strip(name: str) -> str:
    return name.split(":")[-1].split("|")[-1]


def _san(name: str) -> str:
    s = re.sub(r"[^A-Za-z0-9_]+", "_", _strip(name)).strip("_") or "bone"
    return ("b_" + s) if s[0].isdigit() or s.lower() in ("world", "floor") else s


def detect_convention(names: list[str]) -> str:
    low = {_strip(n).lower() for n in names}
    if any(n.lower().startswith("mixamorig") for n in names) or DETECT["mixamo"] <= low:
        return "mixamo"
    if DETECT["ue5"] <= low:
        return "ue5"
    return "generic"


# ---------------------------------------------------------------- the bone tree


class Tree:
    """The rig's bones with the vertex statistics the importer needs."""

    def __init__(self, rig: RIO.Rig):
        self.rig = rig
        self.n = len(rig.bone_names)
        self.parent = list(rig.bone_parent)
        self.children = [[] for _ in range(self.n)]
        for b, p in enumerate(self.parent):
            if p >= 0:
                self.children[p].append(b)
        self.head = rig.bone_world[:, :3, 3].copy()
        self.dominant = np.argmax(rig.weights, axis=1)
        self.H = float(np.ptp(rig.verts[:, 2]))

    def ancestors(self, b):
        out = []
        while self.parent[b] >= 0:
            b = self.parent[b]
            out.append(b)
        return out

    def path(self, a, b):
        """a must be an ancestor of b (or b itself); returns [a, ..., b]."""
        out = [b]
        while out[-1] != a:
            p = self.parent[out[-1]]
            if p < 0:
                raise ValueError("not an ancestor")
            out.append(p)
        return out[::-1]


def _kept_ancestor(tree: Tree, b: int, kept: set[int], root: int) -> int:
    while b >= 0 and b not in kept:
        b = tree.parent[b]
    return root if b < 0 else b


def _resolve(tree: Tree, kept: set[int], root: int) -> np.ndarray:
    """bone -> kept body bone (nearest kept ancestor, else the root)."""
    return np.array([_kept_ancestor(tree, b, kept, root) for b in range(tree.n)])


def _lca(tree: Tree, bones) -> int:
    bones = list(bones)
    chain = [bones[0]] + tree.ancestors(bones[0])
    for b in bones[1:]:
        anc = set([b] + tree.ancestors(b))
        chain = [c for c in chain if c in anc]
    return chain[0]


def _own_counts(tree: Tree, owner: np.ndarray) -> np.ndarray:
    return np.bincount(owner[tree.dominant], minlength=tree.n)


# ---------------------------------------------------------------- part assignment


def assign_template(tree: Tree, convention: str):
    """Mixamo / UE5: parts by name. Returns (part_of_bone {bone: part}, root bone)."""
    by = {_strip(n).lower(): i for i, n in enumerate(tree.rig.bone_names)}
    raw_counts = np.bincount(tree.dominant, minlength=tree.n)
    parts = {}
    for part, cands in TEMPLATES[convention].items():
        present = [by[c.lower()] for c in cands if c.lower() in by]
        if not present:
            continue
        # Prefer the first candidate carrying skin vertices so unweighted extra bones (e.g. Spine2) don't win.
        picked = next((idx for idx in present if raw_counts[idx] > 0), present[0])
        parts[picked] = part
    if "pelvis" not in parts.values():
        raise RIO.BadInput(
            f"{convention} rig without its pelvis bone ({TEMPLATES[convention]['pelvis']}): "
            "pick the skeleton the file was rigged with, or Custom rig for a non-humanoid"
        )
    root = next(b for b, p in parts.items() if p == "pelvis")
    # a bone whose skin is negligible would become a massless body: merge it (e.g. an unweighted toe)
    owner = _resolve(tree, set(parts), root)
    counts = _own_counts(tree, owner)
    min_n = max(8, int(0.001 * len(tree.dominant)))
    for b in list(parts):
        if b != root and counts[b] < min_n:
            print(f"  note: {tree.rig.bone_names[b]} ({parts[b]}) carries {counts[b]} vertices; merged into its parent")
            del parts[b]
    # Guarantee canonical head roles stay mapped if head was dropped or missing while neck survived.
    if "head" not in parts.values() and "neck" in parts.values():
        neck_b = next(b for b, p in parts.items() if p == "neck")
        parts[neck_b] = "head"
    return parts, root


def _significant(tree: Tree):
    """Generic: the bones that become bodies, before any anatomy is inferred."""
    names = tree.rig.bone_names
    cand = {b for b in range(tree.n) if not DECOR.search(_strip(names[b]))} or set(range(tree.n))
    min_n = max(8, int(0.004 * len(tree.dominant)))
    root = _lca(tree, cand)
    for _ in range(12):
        owner = _resolve(tree, cand, root)
        counts = _own_counts(tree, owner)
        sig = {b for b in cand if counts[b] >= min_n}
        # coincident with the kept parent: the same joint twice (CC "Hip" + "Pelvis")
        for b in sorted(sig, key=lambda x: len(tree.ancestors(x))):
            p = _kept_ancestor(tree, tree.parent[b], sig, -1) if tree.parent[b] >= 0 else -1
            if p >= 0 and np.linalg.norm(tree.head[b] - tree.head[p]) < 0.015 * tree.H:
                sig.discard(b)
        if not sig:
            break
        new_root = _lca(tree, sig)
        new = sig | {new_root}
        if new == cand and new_root == root:
            break
        cand, root = new, new_root
    return cand, root


def _kids(tree: Tree, kept: set[int]):
    out = {b: [] for b in kept}
    for b in kept:
        p = tree.parent[b]
        while p >= 0 and p not in kept:
            p = tree.parent[p]
        if p >= 0:
            out[p].append(b)
    return out


def _kept_path(tree, kept, a, b):
    return [x for x in tree.path(a, b) if x in kept]


def find_legs(tree: Tree, kept: set[int], root: int):
    """Chains whose skin reaches the floor. Returns [[leg bones from hip to foot (+ one toe)]]."""
    owner = _resolve(tree, kept, root)
    z = tree.rig.verts[:, 2]
    zmin = np.full(tree.n, np.inf)
    vb = owner[tree.dominant]
    for b in kept:  # a body is on the floor when a real part of it is (10 %), not a hem or a few stray vertices
        sel = vb == b
        if sel.sum():
            zmin[b] = np.percentile(z[sel], 10)
    floor = z.min() + FLOOR_FRAC * tree.H
    touch = {b for b in kept if zmin[b] <= floor and b != root}
    # the foot of each touching chain is its highest touching body (a toe below a foot belongs to the foot)
    feet = sorted(b for b in touch if not any(a in touch for a in tree.ancestors(b)))
    kids = _kids(tree, kept)
    paths = {f: _kept_path(tree, kept, root, f) for f in feet}
    legs = []
    for f in feet:
        others = set().union(*[set(paths[g]) for g in feet if g != f]) if len(feet) > 1 else {root}
        chain = [b for b in paths[f] if b not in others]
        if not chain:
            chain = [f]
        k = kids[f]
        if len(k) == 1:
            chain.append(k[0])
        legs.append(chain)
    return legs, feet


def _subtree(tree: Tree, kept, b):
    kids = _kids(tree, kept)
    out, stack = [], [b]
    while stack:
        x = stack.pop()
        out.append(x)
        stack += kids[x]
    return out


def facing_from_feet(tree: Tree, feet, owner, kept) -> np.ndarray | None:
    """Feet point forward: from each ankle (the foot body's head) to the centroid of the foot's skin."""
    v = np.zeros(3)
    for f in feet:
        sel = np.isin(owner[tree.dominant], _subtree(tree, kept, f))
        if sel.sum() < 4:
            continue
        c = tree.rig.verts[sel].mean(axis=0) - tree.head[f]
        v += np.array([c[0], c[1], 0.0])
    n = np.linalg.norm(v)
    return v / n if n > 0.015 * tree.H * max(1, len(feet)) else None


def assign_generic(tree: Tree):
    """Geometry: legs reach the floor, arms branch off the spine, the head tops it. Returns
    (parts {bone: part}, root, kind, forward or None, legs)."""
    kept, root = _significant(tree)
    legs, feet = find_legs(tree, kept, root)
    owner = _resolve(tree, kept, root)
    leg_sub = set()
    for chain in legs:
        leg_sub |= set(_subtree(tree, kept, chain[0]))
    kids = _kids(tree, kept)
    counts = _own_counts(tree, owner)
    parts = {root: "pelvis"}

    if len(legs) == 2:
        # spine: from the root to the highest-reaching non-leg body
        z = tree.rig.verts[:, 2]
        zmax = np.full(tree.n, -np.inf)
        np.maximum.at(zmax, owner[tree.dominant], z)
        trunk = [b for b in kept if b not in leg_sub]
        top = max(trunk, key=lambda b: zmax[b])
        spine = _kept_path(tree, kept, root, top)
        # arm candidates: off-spine branches, biggest two by skin
        branches = []
        for s in spine:
            for k in kids[s]:
                if k in spine or k in leg_sub:
                    continue
                sub = _subtree(tree, kept, k)
                branches.append((int(sum(counts[x] for x in sub)), s, k))
        branches.sort(reverse=True)
        arms = branches[:2] if len(branches) >= 2 else []
        attach = max((spine.index(s) for _, s, _ in arms), default=0)
        if len(spine) >= 4 and attach >= 2:
            parts[spine[1]] = "torso"
            parts[spine[attach]] = "chest"
            if attach + 2 < len(spine):
                parts[spine[attach + 1]] = "neck"
                parts[spine[-1]] = "head"
            elif attach + 1 < len(spine):
                parts[spine[attach + 1]] = "head"
        else:
            for i, b in enumerate(spine[1:], start=1):
                if i == 1 and i <= attach:
                    parts[b] = "torso"
                elif i == attach + 1:
                    parts[b] = "head"
        if len(spine) > 1 and "torso" not in parts.values() and "head" not in parts.values():
            parts[spine[1]] = "head"
        for chain in legs:
            names = LEG_PARTS[: len(chain)] if len(chain) <= 4 else ("thigh", "shin", "foot", "toe")
            if len(chain) > 4:  # merge the shortest links until four remain
                chain = list(chain)
                while len(chain) > 4:
                    seg = [np.linalg.norm(tree.head[chain[i + 1]] - tree.head[chain[i]]) for i in range(len(chain) - 1)]
                    chain.pop(int(np.argmin(seg)) + 1)
            if len(chain) == 2:
                names = ("thigh", "shin")
            elif len(chain) == 3:
                names = ("thigh", "shin", "foot")
            for b, p in zip(chain, names, strict=False):
                parts[b] = p
        for _, _s, k in arms:
            chain = [k]
            while len(kids[chain[-1]]) == 1:
                chain.append(kids[chain[-1]][0])
            chain = chain[-3:]
            for b, p in zip(chain, ARM_PARTS[3 - len(chain) :], strict=False):
                parts[b] = p
        kind = "humanoid"
        fwd = facing_from_feet(tree, feet, owner, kept)
        return parts, root, kind, fwd, legs, kept

    if len(legs) == 4:
        for chain in legs:
            chain = chain[:3] if len(chain) >= 3 else chain
            for i, b in enumerate(chain):
                parts[b] = f"qleg{i}"
        # head / tail: the off-leg chains hanging off the trunk; the bigger one is the head
        trunk = [b for b in kept if b not in leg_sub]
        carries_leg = {b for b in trunk if any(c[0] in _subtree(tree, kept, b) for c in legs)}
        hips = np.array([tree.head[c[0]] for c in legs])
        centre = hips.mean(axis=0)
        axis = hips - centre
        _, _, vt = np.linalg.svd(axis[:, :2])
        long_ax = np.array([vt[0, 0], vt[0, 1], 0.0])
        nonleg = np.isin(owner[tree.dominant], trunk)
        proj = (tree.rig.verts[nonleg] - centre) @ long_ax
        span = np.abs(axis @ long_ax).max()
        front, back = int((proj > span).sum()), int((proj < -span).sum())
        fwd = long_ax if front >= back else -long_ax
        # neck = first trunk body beyond the front hips, tail = first beyond the rear
        for sign, part in ((1, "neck"), (-1, "tail")):
            cands = [
                b
                for b in trunk
                if b != root and b not in carries_leg and sign * ((tree.head[b] - centre) @ fwd) > 0.5 * span
            ]
            if cands:
                parts[min(cands, key=lambda b: len(tree.ancestors(b)))] = part
        return parts, root, "quadruped", fwd, legs, kept

    # anything else: every significant bone is a body with generic joints, legs keep their chain order
    for chain in legs:
        for i, b in enumerate(chain[:3]):
            parts[b] = f"qleg{i}"
    for b in kept:
        if b not in parts:
            parts[b] = "free"
    return parts, root, "free", None, legs, kept


# ---------------------------------------------------------------- geometry fits


def fit_capsule(P: np.ndarray):
    c = P.mean(axis=0)
    if len(P) < 4:
        return ("sphere", c, None, 0.02)
    _, _, vt = np.linalg.svd(P - c, full_matrices=False)
    a = vt[0]
    t = (P - c) @ a
    t0, t1 = np.percentile(t, 2), np.percentile(t, 98)
    perp = np.linalg.norm((P - c) - np.outer(t, a), axis=1)
    r = max(0.01, float(np.percentile(perp, 60)))
    mid = c + a * 0.5 * (t0 + t1)
    half = 0.5 * (t1 - t0) - r
    if half <= 0.2 * r:
        return ("sphere", mid, None, max(r, 0.5 * (t1 - t0)))
    return ("capsule", mid - a * half, mid + a * half, r)


def fit_box(P: np.ndarray):
    """A foot: a box upright in Z with its sole at the lowest vertex, turned to the foot's long horizontal axis."""
    c = P.mean(axis=0)
    xy = P[:, :2] - c[:2]
    _, _, vt = np.linalg.svd(xy, full_matrices=False)
    ax = np.array([vt[0, 0], vt[0, 1], 0.0])
    ay = np.array([-ax[1], ax[0], 0.0])
    px, py = (P - c) @ ax, (P - c) @ ay
    x0, x1 = np.percentile(px, 1), np.percentile(px, 99)
    y0, y1 = np.percentile(py, 3), np.percentile(py, 97)
    z0, z1 = float(P[:, 2].min()), float(np.percentile(P[:, 2], 90))
    centre = c + ax * 0.5 * (x0 + x1) + ay * 0.5 * (y0 + y1)
    centre[2] = 0.5 * (z0 + z1)
    half = (max(0.01, 0.5 * (x1 - x0)), max(0.01, 0.5 * (y1 - y0)), max(0.008, 0.5 * (z1 - z0)))
    yaw = math.atan2(ax[1], ax[0])
    return ("box", centre, yaw, half)


def fit_bone_capsule(
    P: np.ndarray,
    a_pt: np.ndarray,
    b_pt: np.ndarray,
    *,
    min_r: float = 0.012,
    max_r: float | None = None,
    max_r_frac: float = 0.45,
    pct_r: float = 65.0,
):
    """Fit one connected capsule along bone segment a_pt -> b_pt using vertex perpendicular spread."""
    seg = np.asarray(b_pt, dtype=np.float64) - np.asarray(a_pt, dtype=np.float64)
    length = float(np.linalg.norm(seg))
    if length < 0.015 or len(P) < 4:
        return fit_capsule(P)
    u = seg / length
    rel = P - a_pt
    t = rel @ u
    perp = np.linalg.norm(rel - np.outer(t, u), axis=1)
    r_raw = float(np.percentile(perp, pct_r))
    r_cap = max_r if max_r is not None else max(min_r, max_r_frac * length)
    if length > 0.06 and max_r is None:
        r_cap = min(r_cap, max_r_frac * length)
    r = float(np.clip(r_raw, min_r, max(min_r, r_cap)))
    inset = min(r * 0.5, 0.25 * length) if length > 2.0 * r else 0.0
    p0 = a_pt + u * inset
    p1 = b_pt - u * inset
    if float(np.linalg.norm(p1 - p0)) <= 0.15 * r:
        return ("sphere", 0.5 * (a_pt + b_pt), None, r)
    return ("capsule", p0, p1, r)


def _fit_body(P: np.ndarray, src: np.ndarray, foot_like: bool):
    """One box for a foot; otherwise one PCA capsule (never split by merged twist bones)."""
    if foot_like:
        return [fit_box(P)]
    return [fit_capsule(P)]


def _fit_humanoid_or_limb_body(
    P: np.ndarray,
    base: str,
    b: int,
    head: np.ndarray,
    distal: np.ndarray,
    kids_b: list[int],
    parts: dict,
    tree: Tree,
    foot_like: bool,
):
    """Fit one clean connected anatomical geom per body so capsules never float apart."""
    if foot_like:
        return [fit_box(P)]
    if base == "pelvis":
        thighs = [k for k in kids_b if parts.get(k, "").startswith("thigh_")]
        if len(thighs) == 2:
            z_pelvis = float(0.5 * (tree.head[thighs[0]][2] + tree.head[thighs[1]][2]))
            a_pt = np.array([tree.head[thighs[0]][0], tree.head[thighs[0]][1], z_pelvis])
            b_pt = np.array([tree.head[thighs[1]][0], tree.head[thighs[1]][1], z_pelvis])
            return [fit_bone_capsule(P, a_pt, b_pt, min_r=0.045, max_r=0.14, pct_r=70.0)]
    if base == "torso":
        child = next((k for k in kids_b if parts.get(k) in ("chest", "neck", "head")), None)
        if child is not None:
            return [fit_bone_capsule(P, head, tree.head[child], min_r=0.06, max_r=0.16, pct_r=65.0)]
    if base == "chest":
        top_child = next((k for k in kids_b if parts.get(k) in ("neck", "head")), None)
        if top_child is not None:
            target = tree.head[top_child].copy()
            arms = [tree.head[k][2] for k in kids_b if parts.get(k, "").startswith("upperarm_")]
            if arms:
                target[2] = max(target[2], float(np.mean(arms)))
            return [fit_bone_capsule(P, head, target, min_r=0.07, max_r=0.18, pct_r=65.0)]
    if base == "neck":
        head_child = next((k for k in kids_b if parts.get(k) == "head"), None)
        if head_child is not None:
            return [fit_bone_capsule(P, head, tree.head[head_child], min_r=0.025, max_r=0.065, pct_r=60.0)]
    if base == "head":
        cx, cy = float(P[:, 0].mean()), float(P[:, 1].mean())
        z_top = float(np.percentile(P[:, 2], 98))
        a_pt = np.array([cx, cy, float(head[2])])
        b_pt = np.array([cx, cy, max(float(head[2]) + 0.04, z_top)])
        return [fit_bone_capsule(P, a_pt, b_pt, min_r=0.05, max_r=0.12, pct_r=70.0)]
    if float(np.linalg.norm(distal - head)) >= 0.02:
        return [fit_bone_capsule(P, head, distal)]
    return [fit_capsule(P)]


def geom_volume(g) -> float:
    if g[0] == "sphere":
        return 4.0 / 3.0 * math.pi * g[3] ** 3
    if g[0] == "capsule":
        L_ = float(np.linalg.norm(g[2] - g[1]))
        return math.pi * g[3] ** 2 * L_ + 4.0 / 3.0 * math.pi * g[3] ** 3
    hx, hy, hz = g[3]
    return 8 * hx * hy * hz


# ---------------------------------------------------------------- the importer


def _unit(v):
    n = np.linalg.norm(v)
    return v / n if n > 1e-9 else v


def _f(x):
    return " ".join(f"{float(v):.6g}" for v in np.atleast_1d(x))


def _axis_rotations():
    out = []
    for perm in ((0, 1, 2), (0, 2, 1), (1, 0, 2), (1, 2, 0), (2, 0, 1), (2, 1, 0)):
        for sg in np.array(np.meshgrid([1, -1], [1, -1], [1, -1])).T.reshape(-1, 3):
            R = np.zeros((3, 3))
            R[range(3), perm] = sg
            if np.linalg.det(R) > 0:
                out.append(R)
    return out


def align_skeleton(rig: RIO.Rig):
    """The mesh is what renders, so it is the reference. Some exporters leave the joints in another frame than the
    vertices (a CC/AccuRig FBX through Blender: skeleton lying on its back, mesh standing). Measure how far each
    weighted bone's head is from its own skin and, if one of the 24 axis rotations about the origin fits far better,
    rotate the skeleton onto the mesh. Returns (rig, note or None)."""
    dom = np.argmax(rig.weights, axis=1)
    H = float(np.ptp(rig.verts, axis=0).max())
    heads, cents = [], []
    for b in range(len(rig.bone_names)):
        sel = dom == b
        if sel.sum() >= 8:
            heads.append(rig.bone_world[b, :3, 3])
            cents.append(rig.verts[sel].mean(axis=0))
    if len(heads) < 3:
        return rig, None
    heads, cents = np.array(heads), np.array(cents)
    err = lambda R: float(np.median(np.linalg.norm(heads @ R.T - cents, axis=1)))  # noqa: E731
    base = err(np.eye(3))
    rots = _axis_rotations()
    e_min = min(err(R) for R in rots)
    # a near-symmetric body fits about as well turned 180 deg; of the near-best fits take the smallest rotation
    best = max((R for R in rots if err(R) <= 1.25 * e_min + 0.005 * H), key=lambda R: float(np.trace(R)))
    if base < 0.15 * H or err(best) > 0.5 * base:
        if base > 0.25 * H:
            raise RIO.BadInput(
                f"the skeleton does not sit inside the mesh (median bone-to-skin distance "
                f"{base:.2f} of a {H:.2f} model) and no axis rotation fixes it; re-export the rig"
            )
        return rig, None
    bw = rig.bone_world.copy()
    bw[:, :3, :3] = best @ bw[:, :3, :3]
    bw[:, :3, 3] = bw[:, :3, 3] @ best.T
    rig.bone_world = bw
    return rig, (
        f"skeleton was in another frame than the mesh (median bone-to-skin {base:.2f} m); rotated onto it "
        f"(residual {err(best):.3f} m)"
    )


def normalise(rig: RIO.Rig, height_m: float | None):
    """glTF Y-up -> Z-up, scale to metres (and --height-m). Facing is fixed later."""
    rig, fix = align_skeleton(rig)
    notes = [fix] if fix else []
    v = rig.verts @ GL_TO_MJ.T
    h0 = float(np.ptp(v[:, 2]))
    if h0 <= 0:
        raise RIO.BadInput("the mesh is flat")
    if height_m:
        s = height_m / h0
        notes.append(f"scaled by {s:.6g} to --height-m {height_m}")
    elif h0 > 20.0:
        s = 0.01
        notes.append(f"{h0:.1f} units tall: read as centimetres (x0.01)")
    else:
        s = 1.0
        notes.append("units read as metres (glTF)")
    return rig.transformed(GL_TO_MJ, np.zeros(3), s), notes


def _yaw_to_x(fwd: np.ndarray) -> np.ndarray:
    a = math.atan2(fwd[1], fwd[0])
    c, s = math.cos(-a), math.sin(-a)
    return np.array([[c, -s, 0], [s, c, 0], [0, 0, 1.0]])


def plan(rig: RIO.Rig, convention: str, forward: str):
    """Assign parts on the Z-up rig and turn it to face +X.
    Returns (rig, tree, parts, root, kind, convention, legs, notes)."""
    notes = []
    tree = Tree(rig)
    conv = detect_convention(rig.bone_names) if convention == "auto" else convention
    if conv in TEMPLATES:
        parts, root = assign_template(tree, conv)
        kind = "humanoid"
        left = [tree.head[b] for b, p in parts.items() if p.endswith("_l")]
        right = [tree.head[b] for b, p in parts.items() if p.endswith("_r")]
        if not left or not right:
            raise RIO.BadInput(f"{conv} rig without left/right limbs")
        lat = np.mean(left, axis=0) - np.mean(right, axis=0)
        lat[2] = 0
        fwd = _unit(np.cross(_unit(lat), [0, 0, 1.0]))
        notes.append(f"facing from the {conv} left/right bones")
        legs = [[b for p in LEG_PARTS for b, q in parts.items() if q == f"{p}_{s}"] for s in "lr"]
        kept = set(parts)
    else:
        parts, root, kind, fwd, legs, kept = assign_generic(tree)
        notes.append(f"generic rig read as {kind}: {len(legs)} floor-reaching chain(s)")
    if forward != "auto":
        sgn = -1.0 if forward[0] == "-" else 1.0
        gl = {"x": [1, 0, 0], "y": [0, 1, 0], "z": [0, 0, 1]}[forward[-1]]
        fwd = _unit((GL_TO_MJ @ (sgn * np.array(gl, dtype=np.float64))) * np.array([1, 1, 0]))
        notes.append(f"facing from --forward {forward} (glTF axes)")
    elif fwd is None:
        fwd = GL_TO_MJ @ np.array([0, 0, 1.0])  # glTF's convention: the model looks down +Z
        notes.append("facing could not be inferred from the geometry: glTF +Z assumed (--forward to override)")
    R = _yaw_to_x(fwd)
    rig = rig.transformed(R, np.zeros(3), 1.0)
    root_xy = rig.bone_world[root, :3, 3].copy()
    t = np.array([-root_xy[0], -root_xy[1], -rig.verts[:, 2].min()])
    rig = rig.transformed(np.eye(3), t, 1.0)
    tree = Tree(rig)
    # sides of generic limbs now that +Y is left
    if conv not in TEMPLATES:
        fixed = {}
        for b, p in parts.items():
            if p in LEG_PARTS or p in ARM_PARTS:
                chain_root = b
                side = "l" if tree.head[chain_root][1] >= 0 else "r"
                fixed[b] = f"{p}_{side}"
            else:
                fixed[b] = p
        # a chain takes the side of its first bone so a crossing foot cannot swap sides
        for b, p in list(fixed.items()):
            base = p.rsplit("_", 1)[0]
            if base in ("shin", "foot", "toe", "forearm", "hand"):
                a = next(
                    (x for x in tree.ancestors(b) if fixed.get(x, "").rsplit("_", 1)[0] in ("thigh", "upperarm")), None
                )
                if a is not None:
                    fixed[b] = f"{base}_{fixed[a].rsplit('_', 1)[1]}"
        # left and right must match: a toe (or any limb part) kept on one side only is merged on both
        for b, p in list(fixed.items()):
            base, _, side = p.rpartition("_")
            if side in ("l", "r") and f"{base}_{'r' if side == 'l' else 'l'}" not in fixed.values():
                notes.append(f"{p} has no mirror on the other side: merged into its parent")
                del fixed[b]
        parts = fixed
        # leg order for quadrupeds: FL FR RL RR by position
        if kind == "quadruped":
            names = {}
            for chain in legs:
                h = tree.head[chain[0]]
                names[chain[0]] = ("F" if h[0] > 0 else "R") + ("L" if h[1] >= 0 else "R")
            if sorted(names.values()) != ["FL", "FR", "RL", "RR"]:
                notes.append("the four legs are not two front + two rear around the root: leg roles left unmapped")
                names = {}
            for chain in legs:
                for i, b in enumerate(chain[:3]):
                    parts[b] = f"qleg{i}:{names.get(chain[0], 'leg' + str(legs.index(chain)))}"
    return rig, tree, parts, root, kind, conv, legs, notes


def _axes(part, d):
    """pitch, roll, yaw axes for a limb whose bind direction is d (unit, from its head to its distal end)."""
    fwd = np.array([1.0, 0, 0])
    roll = _unit(fwd - (fwd @ d) * d)
    if np.linalg.norm(roll) < 1e-6:
        roll = np.array([0, 0, 1.0])
    yaw = -d
    pitch = _unit(np.cross(yaw, roll))
    return {"pitch": pitch, "roll": roll, "yaw": yaw}


def _joint_specs(part, side, d, body):
    """[(joint name, role or None, axis, range)] for one body."""
    out = []
    if part in PART_JOINTS:
        ax = _axes(part, d)
        world = {"pitch_y": np.array([0, 1.0, 0]), "roll_x": np.array([1.0, 0, 0]), "yaw_z": np.array([0, 0, 1.0])}
        for role, kindax, stem in PART_JOINTS[part]:
            axis = world[kindax] if kindax in world else ax[kindax]
            key = role or stem
            lo, hi = ROM.get(key, (-0.5, 0.5))
            if side == "r" and key in MIRROR:
                lo, hi = -hi, -lo
            if key in ("shoulder_roll", "hip_roll"):
                # ranges are about the arms-down / legs-straight neutral: shift by the bind pose's abduction
                beta = math.atan2(d[1], -d[2])
                lo, hi = lo - beta, hi - beta
            lo, hi = min(lo, -0.05), max(hi, 0.05)
            name = f"{'left' if side == 'l' else 'right'}_{stem}_joint" if side else f"{stem}_joint"
            out.append((name, f"{role}_{side}" if (role and side) else role, axis, (lo, hi)))
        return out
    if part.startswith("qleg"):
        seg, leg = part[4], part.split(":")[1] if ":" in part else body
        if seg == "0":
            out.append((f"{leg}_hip_joint", None, np.array([1.0, 0, 0]), (-0.6, 0.6)))
            out.append((f"{leg}_thigh_joint", None, np.array([0, 1.0, 0]), (-1.2, 1.2)))
        elif seg == "1":
            out.append((f"{leg}_calf_joint", None, np.array([0, 1.0, 0]), (-1.6, 1.6)))
        else:
            out.append((f"{leg}_foot_joint", None, np.array([0, 1.0, 0]), (-0.8, 0.8)))
        return out
    if part == "neck":
        return [
            ("neck_pitch_joint", "head_pitch", np.array([0, 1.0, 0]), (-0.6, 0.6)),
            ("neck_yaw_joint", "head_yaw", np.array([0, 0, 1.0]), (-0.8, 0.8)),
        ]
    # tail and free bodies
    stem = part if part == "tail" else body
    return [
        (f"{stem}_pitch_joint", None, np.array([0, 1.0, 0]), (-0.6, 0.6)),
        (f"{stem}_yaw_joint", None, np.array([0, 0, 1.0]), (-0.6, 0.6)),
    ]


QUAD_ROLE = {"hip": "hip", "thigh": "thigh", "calf": "calf"}


def _quad_role(jname):
    m = re.match(r"^(FL|FR|RL|RR)_(hip|thigh|calf)_joint$", jname)
    if not m:
        return None
    return L.QUAD_NATIVE.get((m.group(1).lower(), m.group(2)))  # the native quadruped socket: fl/fr/rl/rr legs


def build_model(
    rig: RIO.Rig, tree: Tree, parts: dict, root: int, kind: str, legs, mass_kg: float | None, height_m: float
):
    """Bodies, geoms, joints, actuators. Returns a dict the writers use."""
    kept = set(parts)
    owner = _resolve(tree, kept, root)
    vbody = owner[tree.dominant]
    kids = _kids(tree, kept)
    names = {}
    for b in sorted(kept):
        nm = _san(tree.rig.bone_names[b])
        while nm in names.values():
            nm += "_"
        names[b] = nm
    order = []

    def walk(b):
        order.append(b)
        for k in sorted(kids[b], key=lambda x: (tree.head[x][2] * -1, x)):
            walk(k)

    walk(root)

    def distal_point(b):
        if kids[b]:
            return np.mean([tree.head[k] for k in kids[b]], axis=0)
        P = rig.verts[vbody == b]
        if len(P) == 0:
            return tree.head[b] + np.array([0, 0, -0.05])
        far = P[np.argmax(np.linalg.norm(P - tree.head[b], axis=1))]
        return 0.5 * (far + P.mean(axis=0))

    bodies = {}
    for b in order:
        part = parts[b]
        base, side = (part.rsplit("_", 1) + [None])[:2] if part.rsplit("_", 1)[-1] in ("l", "r") else (part, None)
        P = rig.verts[vbody == b]
        foot_like = base in ("foot", "toe") or (
            part.startswith("qleg") and any(b == c[min(len(c), 3) - 1] for c in legs)
        )
        distal = distal_point(b)
        if len(P) >= 4:
            geoms = _fit_humanoid_or_limb_body(P, base, b, tree.head[b], distal, kids[b], parts, tree, foot_like)
        else:
            geoms = [("sphere", tree.head[b].copy(), None, 0.02)]
        d = _unit(distal - tree.head[b])
        joints = [] if b == root else _joint_specs(base, side, d, names[b])
        bodies[b] = {
            "name": names[b],
            "part": part,
            "head": tree.head[b].copy(),
            "geoms": geoms,
            "joints": joints,
            "parent": None if b == root else _kept_ancestor(tree, tree.parent[b], kept, root),
            "nverts": int(len(P)),
        }
    vols = {b: [geom_volume(g) for g in v["geoms"]] for b, v in bodies.items()}
    total_vol = sum(sum(x) for x in vols.values())
    if mass_kg is None:
        mass_kg = BMI * height_m**2 if kind == "humanoid" else DENSITY * total_vol
    scale = mass_kg / (DENSITY * total_vol)
    for b, v in bodies.items():
        v["gmass"] = [max(0.05 / len(vols[b]), DENSITY * x * scale) for x in vols[b]]
        v["mass"] = sum(v["gmass"])
    total = sum(v["mass"] for v in bodies.values())

    # ---- servo gains from the load each joint carries
    def subtree(b):
        out, st = [], [b]
        while st:
            x = st.pop()
            out.append(x)
            st += kids[x]
        return out

    def com(bs):
        m = sum(bodies[x]["mass"] for x in bs)
        c = (
            sum(gm * _geom_centre(g) for x in bs for g, gm in zip(bodies[x]["geoms"], bodies[x]["gmass"], strict=True))
            / m
        )
        return m, c

    leg_of = {}
    for chain in legs:
        for b in chain:
            leg_of[b] = chain
    n_legs = max(1, len(legs))
    leg_len = max((tree.head[c[0]][2] for c in legs), default=0.5 * height_m)
    g = 9.81
    for b, v in bodies.items():
        if not v["joints"]:
            continue
        m_d, c_d = com(subtree(b))
        r = float(np.linalg.norm(c_d - v["head"]))
        tau = g * m_d * max(r, 0.02)
        if b in leg_of:
            lever = max(0.35 * float(v["head"][2]), 0.15 * leg_len)
            tau = max(tau, g * (total / n_legs) * lever)
        inertia = m_d * max(r, 0.02) ** 2
        kp = float(np.clip(tau / SAG_RAD, 0.3 * total, 40.0 * total))
        effort = float(max(3.0 * tau, 0.15 * total))
        kd = float(max(0.05, 0.6 * math.sqrt(kp * inertia)))
        arm = float(max(0.01, kp * (0.005 / 0.25) ** 2 - inertia))
        v["servo"] = {"kp": kp, "kd": kd, "effort": effort, "armature": arm, "damping": 0.1 * kd}
    return {"bodies": bodies, "order": order, "root": root, "mass": total, "kind": kind}


def _geom_centre(g):
    if g[0] == "capsule":
        return 0.5 * (g[1] + g[2])
    return np.asarray(g[1])


def _geom_xml(g, head, name, mass):
    if g[0] == "capsule":
        a, b = g[1] - head, g[2] - head
        return f'<geom name="{name}" type="capsule" fromto="{_f(a)} {_f(b)}" size="{g[3]:.5g}" mass="{mass:.6g}"/>'
    if g[0] == "sphere":
        return f'<geom name="{name}" type="sphere" pos="{_f(g[1] - head)}" size="{g[3]:.5g}" mass="{mass:.6g}"/>'
    c, yaw, half = g[1], g[2], g[3]
    q = (math.cos(yaw / 2), 0, 0, math.sin(yaw / 2))
    return f'<geom name="{name}" type="box" pos="{_f(c - head)}" quat="{_f(q)}" size="{_f(half)}" mass="{mass:.6g}"/>'


def _neutral_joint_angles(model: dict) -> dict[str, float]:
    """Optional relaxed A-pose / athletic stance offsets for a T-pose humanoid (in radians, clamped to ROM)."""
    if model.get("kind") != "humanoid":
        return {}
    offsets: dict[str, float] = {}
    bodies = model["bodies"]
    for b in model["order"]:
        v = bodies[b]
        for jn, role, _axis, rng in v["joints"]:
            target = 0.0
            if role == "shoulder_roll_l":
                target = -0.85
            elif role == "shoulder_roll_r":
                target = 0.85
            elif role in ("hip_pitch_l", "hip_pitch_r"):
                target = -0.10
            elif role in ("knee_l", "knee_r"):
                target = 0.20
            elif role in ("ankle_pitch_l", "ankle_pitch_r"):
                target = -0.10
            if target != 0.0:
                lo, hi = rng
                clamped = max(lo + 0.05, min(hi - 0.05, target))
                if abs(clamped) > 1e-3:
                    offsets[jn] = round(clamped, 4)
    return offsets


def source_xml(cid, model, excludes, root_z_shift=0.0, home_joints: dict[str, float] | None = None):
    bodies, order, root = model["bodies"], model["order"], model["root"]
    home_joints = home_joints or {}
    lines = []

    def emit(b, depth):
        v = bodies[b]
        pad = "  " * depth
        pos = v["head"] + (np.array([0, 0, root_z_shift]) if b == root else 0.0)
        if v["parent"] is not None:
            pos = v["head"] - bodies[v["parent"]]["head"]
        lines.append(f'{pad}<body name="{v["name"]}" pos="{_f(pos)}">')
        if b == root:
            lines.append(f'{pad}  <freejoint name="root_free"/>')
            lines.append(f'{pad}  <site name="imu" size="0.01"/>')
        for jn, _role, axis, rng in v["joints"]:
            s = v["servo"]
            lines.append(
                f'{pad}  <joint name="{jn}" axis="{_f(axis)}" range="{rng[0]:.4f} {rng[1]:.4f}" '
                f'damping="{s["damping"]:.4g}" armature="{s["armature"]:.4g}"/>'
            )
        for k, (g, gm) in enumerate(zip(v["geoms"], v["gmass"], strict=False)):
            gname = v["name"] + ("_geom" if k == 0 else f"_geom{k}")
            lines.append(pad + "  " + _geom_xml(g, v["head"], gname, gm))
        for k in order:
            if bodies[k]["parent"] == b:
                emit(k, depth + 1)
        lines.append(f"{pad}</body>")

    emit(root, 2)
    acts = []
    joint_q0 = []
    for b in order:
        v = bodies[b]
        for jn, _role, _axis, rng in v["joints"]:
            s = v["servo"]
            joint_q0.append(f"{home_joints.get(jn, 0.0):.5g}")
            acts.append(
                f'    <general name="{jn}" joint="{jn}" ctrlrange="{rng[0]:.4f} {rng[1]:.4f}" '
                f'forcerange="{-s["effort"]:.4g} {s["effort"]:.4g}" forcelimited="true" biastype="affine" '
                f'gainprm="{s["kp"]:.5g}" biasprm="0 {-s["kp"]:.5g} {-s["kd"]:.5g}"/>'
            )
    exc = "\n".join(f'    <exclude body1="{a}" body2="{b}"/>' for a, b in excludes)
    root_pos = bodies[root]["head"] + np.array([0, 0, root_z_shift])
    home = " ".join([_f(root_pos), "1 0 0 0"] + joint_q0)
    body_xml = "\n".join(lines)
    return f"""<mujoco model="{cid}">
  <!-- GENERATED by tools/unite_import.py from a rigged mesh (see import.json). The source of creatures/{cid}/:
       rebuild with tools/build_creatures.py {cid}; re-import with tools/unite_import.py to change the physics. -->
  <compiler angle="radian" autolimits="true"/>
  {OPTION}
  <default>
    <geom contype="1" conaffinity="1" condim="3" friction="1 0.005 0.0001" rgba="0.75 0.6 0.5 1"/>
    <site group="5" rgba="1 0 0 1"/>
  </default>
  <worldbody>
    <light name="sun" pos="0 0 3" dir="0 0 -1" directional="true"/>
    <geom name="floor" type="plane" size="0 0 0.05" friction="0.6" condim="3" contype="1" conaffinity="0"/>
{body_xml}
  </worldbody>
  <contact>
{exc}
  </contact>
  <actuator>
{chr(10).join(acts)}
  </actuator>
  <keyframe>
    <key name="home" qpos="{home}"/>
  </keyframe>
</mujoco>
"""


def _home_contacts(xml_text: str):
    """Self-contact body pairs at the home pose, and the lowest point of the creature's geoms."""
    import mujoco

    m = mujoco.MjModel.from_xml_string(xml_text)
    d = mujoco.MjData(m)
    mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)
    floor = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_GEOM, "floor")
    pairs = set()
    for i in range(d.ncon):
        c = d.contact[i]
        if floor in (c.geom1, c.geom2):
            continue
        b1, b2 = int(m.geom_bodyid[c.geom1]), int(m.geom_bodyid[c.geom2])
        n1 = mujoco.mj_id2name(m, mujoco.mjtObj.mjOBJ_BODY, b1)
        n2 = mujoco.mj_id2name(m, mujoco.mjtObj.mjOBJ_BODY, b2)
        pairs.add(tuple(sorted((n1, n2))))
    low = np.inf
    for gi in range(m.ngeom):
        if gi == floor:
            continue
        t, s = int(m.geom_type[gi]), m.geom_size[gi]
        R, p = d.geom_xmat[gi].reshape(3, 3), d.geom_xpos[gi]
        if t == mujoco.mjtGeom.mjGEOM_BOX:
            corners = np.array([[sx, sy, sz] for sx in (-1, 1) for sy in (-1, 1) for sz in (-1, 1)]) * s[:3]
            low = min(low, float((corners @ R.T + p)[:, 2].min()))
        elif t == mujoco.mjtGeom.mjGEOM_CAPSULE:
            ends = np.array([[0, 0, s[1]], [0, 0, -s[1]]]) @ R.T + p
            low = min(low, float(ends[:, 2].min() - s[0]))
        else:
            low = min(low, float(p[2] - s[0]))
    return pairs, low


# ---------------------------------------------------------------- skin

TEXTURE_MAX_PX = 1024  # a 4096 px source texture made a 10-15 MB skin.glb; 1024 px keeps it ~1-3 MB


def _cap_texture(data: bytes, mime: str) -> tuple[bytes, str]:
    """The texture scaled down to at most TEXTURE_MAX_PX a side (JPEG unless it has real transparency)."""
    import io

    from PIL import Image

    img = Image.open(io.BytesIO(data))
    if max(img.size) <= TEXTURE_MAX_PX:
        return data, mime
    img.thumbnail((TEXTURE_MAX_PX, TEXTURE_MAX_PX), Image.Resampling.LANCZOS)
    out = io.BytesIO()
    if img.mode in ("RGBA", "LA", "P") and img.convert("RGBA").getextrema()[3][0] < 255:
        img.save(out, "PNG", optimize=True)
        return out.getvalue(), "image/png"
    img.convert("RGB").save(out, "JPEG", quality=88)
    return out.getvalue(), "image/jpeg"


def write_skin(
    cid: str, rig: RIO.Rig, model: dict, keep_textures: bool, input_name: str, repose_to_home: bool = False
) -> Path:
    """The input mesh, re-bound: one bone per MuJoCo body (same name, same tree), bind pose = home keyframe."""
    import build_skin as SK

    m, d = SK._load(cid)
    contract = json.loads((L.CREATURES / cid / "contract.json").read_text(encoding="utf-8"))
    bodies = SK._bodies(m)
    index = {b: i for i, b in enumerate(bodies)}
    name_to_idx = {SK._body_name(m, b): index[b] for b in bodies}
    tree = Tree(rig)
    kept = set(model["bodies"])
    owner = _resolve(tree, kept, model["root"])
    src_to_joint = np.array([name_to_idx[model["bodies"][owner[b]]["name"]] for b in range(tree.n)])
    nb = len(bodies)
    Wb = np.zeros((len(rig.verts), nb), dtype=np.float64)
    for b in range(tree.n):
        Wb[:, src_to_joint[b]] += rig.weights[:, b]
    top = np.argsort(-Wb, axis=1)[:, :4]
    tw = np.take_along_axis(Wb, top, axis=1)
    tw /= np.maximum(tw.sum(axis=1, keepdims=True), 1e-12)
    J = top.astype(np.uint16)
    Wt = tw.astype(np.float32)
    Wt[:, 0] += 1.0 - Wt.sum(axis=1)  # exact sums after float32 rounding

    verts_zup = rig.verts
    if repose_to_home:
        bind_pos = {v["name"]: v["head"] for v in model["bodies"].values()}
        delta_T = np.zeros((nb, 4, 4), dtype=np.float64)
        for i, b in enumerate(bodies):
            T_home = SK._world_T(d, b)
            T_bind = np.eye(4, dtype=np.float64)
            T_bind[:3, 3] = bind_pos[SK._body_name(m, b)]
            delta_T[i] = T_home @ np.linalg.inv(T_bind)
        vh = np.c_[rig.verts, np.ones(len(rig.verts))]
        out_v = np.zeros((len(rig.verts), 3), dtype=np.float64)
        for c in range(4):
            w_c = Wt[:, c].astype(np.float64)
            M_c = delta_T[J[:, c]]
            out_v += w_c[:, None] * np.einsum("nij,nj->ni", M_c, vh)[:, :3]
        verts_zup = out_v

    nodes = [{"name": "unite_root", "rotation": SK.ROOT_QUAT_XYZW, "children": []}]
    for b in bodies:
        p = int(m.body_parentid[b])
        local = np.linalg.inv(SK._world_T(d, p)) @ SK._world_T(d, b) if p != 0 else SK._world_T(d, b)
        t, r = SK._mat_to_trs(local)
        nodes.append({"name": SK._body_name(m, b), "translation": t, "rotation": r})
    for b in bodies:
        p = int(m.body_parentid[b])
        parent = nodes[0] if p == 0 else nodes[1 + index[p]]
        parent.setdefault("children", []).append(1 + index[b])

    P = (verts_zup @ SK.ZUP_TO_YUP.T).astype(np.float32)
    N = SK._normals(P.astype(np.float64), rig.faces).astype(np.float32)
    ibm = np.stack([np.linalg.inv(SK._yup(SK._world_T(d, b))).T.reshape(-1) for b in bodies]).astype(np.float32)
    bin_ = SK._Bin()
    a_pos = bin_.add(P, 5126, "VEC3", 34962, minmax=True)
    a_nrm = bin_.add(N, 5126, "VEC3", 34962)
    a_jnt = bin_.add(J, 5123, "VEC4", 34962)
    a_wgt = bin_.add(Wt, 5126, "VEC4", 34962)
    attrs = {"POSITION": a_pos, "NORMAL": a_nrm, "JOINTS_0": a_jnt, "WEIGHTS_0": a_wgt}
    use_tex = keep_textures and rig.uv is not None and any(im for im in rig.images)
    if use_tex:
        attrs["TEXCOORD_0"] = bin_.add(rig.uv.astype(np.float32), 5126, "VEC2", 34962)
    images, textures, materials, prims = [], [], [], []
    img_map = {}
    for f0, fn, mi in rig.prims or [(0, len(rig.faces), -1)]:
        mat = rig.materials[mi] if 0 <= mi < len(rig.materials) else {"name": "skin", "color": [0.8, 0.8, 0.8, 1]}
        pbr = {"baseColorFactor": [float(x) for x in mat["color"]], "metallicFactor": 0.0, "roughnessFactor": 0.7}
        ti = mat.get("texture")
        if use_tex and ti is not None and ti < len(rig.images) and rig.images[ti]:
            if ti not in img_map:
                data, mime = _cap_texture(rig.images[ti]["data"], rig.images[ti]["mime"])
                raw = np.frombuffer(data, dtype=np.uint8).reshape(-1, 1)
                bv = bin_.add(raw, 5121, "SCALAR")
                view = bin_.accessors.pop(bv)["bufferView"]  # images reference views, not accessors
                images.append({"bufferView": view, "mimeType": mime})
                textures.append({"source": len(images) - 1})
                img_map[ti] = len(textures) - 1
            pbr["baseColorTexture"] = {"index": img_map[ti]}
        materials.append({"name": mat["name"], "pbrMetallicRoughness": pbr})
        idx = rig.faces[f0 : f0 + fn].astype(np.uint32).reshape(-1, 1)
        a_idx = bin_.add(idx, 5125, "SCALAR", 34963)
        prims.append({"attributes": attrs, "indices": a_idx, "material": len(materials) - 1})
    a_ibm = bin_.add(ibm, 5126, "MAT4")
    mesh_node = len(nodes)
    nodes.append({"name": f"{cid}_skin", "mesh": 0, "skin": 0})
    gltf = {
        "asset": {
            "version": "2.0",
            "generator": "PoPunkouterSoftware unite/tools/unite_import.py",
            "extras": {
                "unite": {
                    "creature": cid,
                    "contract_version": int(contract.get("contract_version", L.CONTRACT_MAJOR)),
                    "morphology_sha256": contract["hashes"]["morphology_sha256"],
                    "bind_pose": "home keyframe (contract.action.default)",
                    "rig": "one bone per MuJoCo body, named and parented like the body tree",
                    "skinning": "smooth: the imported mesh's own weights; merged bones (fingers, twists, toes, "
                    "face, ...) folded onto the body they were merged into; 4 weights per vertex",
                    "source_mesh": input_name,
                    "imported": True,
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
        "materials": materials,
        "meshes": [{"name": f"{cid}_mesh", "primitives": prims}],
        "buffers": [{"byteLength": len(bin_.data)}],
        "bufferViews": bin_.views,
        "accessors": bin_.accessors,
    }
    if images:
        gltf["images"], gltf["textures"] = images, textures
    out = L.CREATURES / cid / SK.SKIN
    SK._write_glb(out, gltf, bytes(bin_.data))
    return out


# ---------------------------------------------------------------- emit + check


def _free_morphology_id(cid: str, requested: int | None, kind: str, notes: list) -> int:
    """Deterministic metadata slot (UNITE v3 observations use continuous 8-float morphology_desc, not one-hot)."""
    used = {}
    for p in sorted(L.CREATURES.glob("*/contract.json")):
        if p.parent.name == cid:
            continue
        c = json.loads(p.read_text(encoding="utf-8"))
        used.setdefault(int(c["roles"].get("morphology_id", 0)), []).append(
            (p.parent.name, c.get("kind"), (p.parent / "import" / "import.json").exists())
        )
    if requested is not None:
        return requested
    for i in range(8):
        if i not in used:
            return i
    rank = sorted(
        used,
        key=lambda i: (
            not any(imp and k == kind for _, k, imp in used[i]),
            not any(imp for _, _, imp in used[i]),
            not any(k == kind for _, k, _ in used[i]),
            -i,
        ),
    )
    return rank[0]


def zero_action_rollout(cid: str, seconds: float = 3.0) -> dict:
    """Hold every servo at its default (zero action) on nominal Earth; report fall time and stability."""
    import mujoco

    m = mujoco.MjModel.from_xml_path(str(L.CREATURES / cid / "scene.xml"))
    d = mujoco.MjData(m)
    mujoco.mj_resetDataKeyframe(m, d, 0)
    c = json.loads((L.CREATURES / cid / "contract.json").read_text(encoding="utf-8"))
    for j in c["morphology"]["joints"]:
        a = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_ACTUATOR, j.get("actuator") or "")
        if a >= 0:
            d.ctrl[a] = float(j.get("default") or 0.0)
    mujoco.mj_forward(m, d)
    z0 = float(d.qpos[2])
    fell_at, max_v, finite = None, 0.0, True
    steps = int(seconds / m.opt.timestep)
    for k in range(steps):
        mujoco.mj_step(m, d)
        if not np.isfinite(d.qpos).all() or not np.isfinite(d.qvel).all():
            finite = False
            break
        max_v = max(max_v, float(np.abs(d.qvel).max()))
        R = d.xmat[1].reshape(3, 3)
        if fell_at is None and (d.qpos[2] < 0.55 * z0 or R[2, 2] < 0.3):
            fell_at = (k + 1) * m.opt.timestep
    return {
        "home_z": round(z0, 4),
        "final_z": round(float(d.qpos[2]), 4) if finite else None,
        "fell_at_s": None if fell_at is None else round(fell_at, 3),
        "max_qvel": round(max_v, 2),
        "finite": finite,
        "seconds": seconds,
    }


def import_rig(
    path: Path,
    cid: str,
    mass_kg=None,
    height_m=None,
    convention="auto",
    forward="auto",
    keep_textures=False,
    morphology_id=None,
    blender=None,
    force=False,
    label=None,
    quiet=False,
    neutral_pose=False,
) -> dict:
    import build_creatures as BC
    import mujoco

    if not re.fullmatch(r"[a-z][a-z0-9_]{1,40}", cid):
        raise RIO.BadInput("--id must be lower-case letters, digits and _ (2-41 chars), starting with a letter")
    if cid in BC.BUILTIN:
        raise RIO.BadInput(f"{cid} is a built-in creature built from its own source; the importer never touches it")
    cdir = L.CREATURES / cid
    if cdir.exists() and not (cdir / "import" / "import.json").exists() and any(cdir.iterdir()):
        raise RIO.BadInput(f"{cdir} exists and was not made by unite_import.py; pick another --id")
    if (cdir / "import" / "import.json").exists() and not force:
        raise RIO.BadInput(f"{cid} was already imported; pass --force to re-import it")
    path = Path(path)
    if not path.is_file():
        raise RIO.BadInput(f"{path}: no such file")
    raw = path.read_bytes()
    with tempfile.TemporaryDirectory() as tmp:
        _step("convert")
        if path.suffix.lower() == ".fbx":
            print(f"  converting {path.name} -> glb with Blender")
            glb = RIO.fbx_to_glb(path, Path(tmp) / "input.glb", blender, keep_textures)
            converted = "Blender (fbx import, glTF export, rest pose)"
        elif path.suffix.lower() == ".glb":
            glb, converted = path, None
        else:
            raise RIO.BadInput("input must be .glb (glTF 2.0 binary) or .fbx")
        _step("read")
        rig0 = RIO.read_glb(glb)

    print(f"  read {len(rig0.bone_names)} bones, {len(rig0.verts):,} vertices, {len(rig0.faces):,} triangles")
    _step("physics")
    rig, notes = normalise(rig0, height_m)
    rig, tree, parts, root, kind, conv, legs, pnotes = plan(rig, convention, forward)
    notes += pnotes
    H = float(np.ptp(rig.verts[:, 2]))
    model = build_model(rig, tree, parts, root, kind, legs, mass_kg, H)
    bodies = model["bodies"]

    if kind == "humanoid":
        if H < 1.3 or H > 2.3:
            notes.append(
                f"WARNING: unusual humanoid height {H:.2f} m (expected ~1.3-2.3 m); check units or pass --height-m"
            )
        if model["mass"] < 35.0 or model["mass"] > 140.0:
            notes.append(
                f"WARNING: unusual humanoid mass {model['mass']:.1f} kg (expected ~35-140 kg); "
                "pass --mass-kg or --height-m"
            )

    home_joints = _neutral_joint_angles(model) if neutral_pose else {}
    if home_joints:
        notes.append(f"neutral A-pose applied to {len(home_joints)} joints (--neutral-pose)")

    # self-contacts at home are excluded (they would explode on the first step); the soles land on z = 0
    xml = source_xml(cid, model, [], home_joints=home_joints)
    pairs, low = _home_contacts(xml)
    shift = 0.001 - low
    xml = source_xml(cid, model, sorted(pairs), shift, home_joints=home_joints)
    pairs2, _ = _home_contacts(xml)
    if pairs2:
        xml = source_xml(cid, model, sorted(pairs | pairs2), shift, home_joints=home_joints)
    mujoco.MjModel.from_xml_string(xml)  # compiles or raises

    roles = {}
    allowed = set(L.ARCHETYPE_ROLES.get(kind, ()))
    for b in model["order"]:
        for jn, role, _a, _r in bodies[b]["joints"]:
            if kind == "quadruped":
                role = role or _quad_role(jn)
            # a role this archetype has no slot for (a quadruped's neck has no head role) stays outside the brain
            roles[jn] = role if role in allowed else None
    roles = L.dedupe_roles(roles)
    mid = _free_morphology_id(cid, morphology_id, kind, notes)
    meta = {
        "_comment": "unite_import.py provenance for this creature; build_creatures.py registers every "
        "creatures/*/import/import.json and rebuilds it from source.xml next to it.",
        "tool": "unite_import.py",
        "tool_version": TOOL_VERSION,
        "input": {
            "name": path.name,
            "sha256": hashlib.sha256(raw).hexdigest(),
            "bytes": len(raw),
            "converted_with": converted,
            "label": label or path.name,
        },
        "convention": conv,
        "kind": kind,
        "root_body": bodies[root]["name"],
        "morphology_id": mid,
        "height_m": round(H, 4),
        "mass_kg": round(model["mass"], 4),
        "assumptions": notes
        + [
            "frame: MuJoCo Z-up, metres, faces +X with its left on +Y, soles on z = 0 (R19, INDEX.md)",
            f"mass: geom volume x {DENSITY:g} kg/m^3 scaled to the total"
            + (
                ""
                if mass_kg
                else (
                    f" = {BMI:g} kg/m^2 x height^2 (humanoid default)"
                    if kind == "humanoid"
                    else " (volume x density, no --mass-kg)"
                )
            ),
            "home keyframe = the rig's bind pose (every joint 0)",
            f"servo: kp = load torque / {SAG_RAD} rad, force limit = 3 x load torque, kd = 0.6 sqrt(kp I); load = body "
            "weight share x 0.35 x joint height for leg joints, distal mass x lever otherwise",
        ],
        "bones": {
            tree.rig.bone_names[b]: bodies[_kept_ancestor(tree, b, set(bodies), root)]["name"] for b in range(tree.n)
        },
        "bodies": {
            v["name"]: {
                "part": v["part"],
                "verts": v["nverts"],
                "mass": round(v["mass"], 4),
                "joints": [j[0] for j in v["joints"]],
            }
            for v in bodies.values()
        },
        "excluded_contacts_at_home": [list(p) for p in sorted(pairs)],
        "notes": (
            f"Imported by tools/unite_import.py from the rigged mesh {label or path.name} ({conv} convention, "
            f"{kind}). Generated physics, not measured: collision capsules/boxes fitted to the skin, masses "
            f"from volume scaled to {model['mass']:.1f} kg, joint ranges from a human range-of-motion table, "
            "servo gains from the load each joint carries. Home = the rig's bind pose. skin.glb is the input "
            "mesh re-bound to one bone per body (R47)."
        ),
    }
    if cdir.exists():
        for f in ("creature.xml", "scene.xml", "contract.json", "role_map.json", "skin.glb", "golden_role_obs.npz"):
            (cdir / f).unlink(missing_ok=True)
        shutil.rmtree(cdir / "import", ignore_errors=True)
    (cdir / "import").mkdir(parents=True, exist_ok=True)
    (cdir / "import" / "source.xml").write_text(xml, encoding="utf-8", newline="\n")
    L.write_json(cdir / "import" / "import.json", meta)
    L.write_json(
        cdir / "role_map.json",
        {
            "_comment": "joint -> canonical role. null means held outside the brain (PD-held at default). DRAFT from "
            "unite_import.py: edit it, then rerun tools/build_creatures.py "
            + cid
            + " and tools/build_skin.py "
            + cid
            + ".",
            "kind": kind,
            "roles": roles,
        },
    )

    _step("emit")
    spec = BC.import_spec(cid)
    contract = BC.build_one(cid, spec, L.CREATURES)
    import role_obs as RO

    RO.write_golden(cid)
    _step("skin")
    skin = write_skin(cid, rig, model, keep_textures, path.name, repose_to_home=bool(home_joints))
    roles_total = len(contract["roles"]["canonical_order"])
    report = {
        "id": cid,
        "convention": conv,
        "kind": kind,
        "bodies": len(bodies),
        "joints": len(contract["morphology"]["joints"]),
        "roles_mapped": int(sum(contract["roles"]["mask"])),
        "roles_total": roles_total,
        "mass_kg": round(model["mass"], 2),
        "height_m": round(H, 3),
        "morphology_id": mid,
        "skin_mb": round(skin.stat().st_size / 1e6, 2),
        "excluded_pairs": len(pairs),
        "zero_action": zero_action_rollout(cid),
        "notes": notes,
        "unmapped_roles": [
            rr for rr, k in zip(contract["roles"]["canonical_order"], contract["roles"]["mask"], strict=True) if not k
        ],
    }
    if not quiet:
        _print_report(report, contract)
    return report


def _step(name):
    print(f"STEP: {name}", flush=True)


def _print_report(r, contract):
    print(
        f"  {r['id']}: {r['convention']} {r['kind']}, {r['bodies']} bodies, {r['joints']} joints, roles "
        f"{r['roles_mapped']}/{r.get('roles_total', L.N_ROLES)}, {r['mass_kg']} kg, {r['height_m']} m, "
        f"morphology_id {r['morphology_id']}, skin {r['skin_mb']} MB"
    )
    for n in r["notes"]:
        print(f"    - {n}")
    za = r["zero_action"]
    state = (
        "NOT FINITE"
        if not za["finite"]
        else (f"falls at {za['fell_at_s']} s" if za["fell_at_s"] is not None else f"stands {za['seconds']} s")
    )
    print(f"  zero action: {state} (home z {za['home_z']}, final z {za['final_z']}, max |qvel| {za['max_qvel']})")
    unm = [rr for rr, k in zip(contract["roles"]["canonical_order"], contract["roles"]["mask"], strict=False) if not k]
    print(f"  unmapped roles: {', '.join(unm) or 'none'}")


def verify(cid: str) -> list[str]:
    import build_creatures as BC
    import build_skin as SK
    import check_creatures as CC

    errs = list(CC.check(cid, BC.import_spec(cid))[0])  # check() -> (errors, standalone, mapped, total roles)
    errs += [f"skin: {e}" for e in SK.check(cid) if f"skin: {e}" not in errs]
    za = zero_action_rollout(cid)
    if not za["finite"]:
        errs.append("zero-action rollout went non-finite (the model explodes)")
    if za["max_qvel"] > 200:
        errs.append(f"zero-action rollout reached |qvel| {za['max_qvel']} (unstable)")
    return errs


def refresh_index():
    import build_creatures as BC

    allc = BC._disk_contracts()
    (L.CREATURES / "INDEX.md").write_text(BC.index_text(allc), encoding="utf-8", newline="\n")


# ---------------------------------------------------------------- selftest


def selftest() -> int:
    ok = True
    real = L.CREATURES
    with tempfile.TemporaryDirectory() as tmp:
        tmp = Path(tmp)
        fake = tmp / "creatures"
        fake.mkdir()
        L.CREATURES = fake
        try:
            import xml.etree.ElementTree as ET

            cases = [
                ("mixamo", "selftest_mixamo", lambda p: RIO.synthetic_humanoid(p, "mixamo"), "humanoid", 28),
                ("ue5", "selftest_ue5", lambda p: RIO.synthetic_humanoid(p, "ue5"), "humanoid", 28),
                ("generic", "selftest_quad", RIO.synthetic_quadruped, "quadruped", 12),
            ]
            for conv, cid, make, want_kind, min_roles in cases:
                glb = make(tmp / f"{cid}.glb")
                r = import_rig(glb, cid, convention="auto", quiet=True)
                errs = verify(cid)
                root_el = ET.fromstring((fake / cid / "creature.xml").read_text(encoding="utf-8"))
                max_geoms = max((len(el.findall("geom")) for el in root_el.iter("body")), default=0)
                humanoid_ok = want_kind != "humanoid" or (r["bodies"] >= 19 and r["joints"] >= 34)
                good = (
                    not errs
                    and r["convention"] == conv
                    and r["kind"] == want_kind
                    and r["roles_mapped"] >= min_roles
                    and r["zero_action"]["finite"]
                    and humanoid_ok
                    and max_geoms <= 1
                )
                ok &= good
                print(
                    f"{'OK  ' if good else 'FAIL'} {cid}: {r['convention']} {r['kind']} bodies={r['bodies']} "
                    f"joints={r['joints']} roles={r['roles_mapped']}/28 max_geoms={max_geoms} mass={r['mass_kg']} kg "
                    f"zero-action fell_at={r['zero_action']['fell_at_s']}"
                )
                for e in errs:
                    print(f"       {e}")
                if not humanoid_ok:
                    print(f"       expected humanoid bodies>=19 joints>=34, got {r['bodies']}/{r['joints']}")
                if max_geoms > 1:
                    print(f"       expected <=1 geom per body (no split floating capsules), got {max_geoms}")
            # the generic path must read a Mixamo-shaped rig with no names the same way
            glb = RIO.synthetic_humanoid(tmp / "anon.glb", "mixamo")
            rig = RIO.read_glb(glb)
            rig.bone_names = [f"b{i}" for i in range(len(rig.bone_names))]
            rig_n, _ = normalise(rig, None)
            _, _, parts, _, kind, conv, legs, _ = plan(rig_n, "auto", "auto")
            got = sorted(p for p in parts.values())
            good = (
                kind == "humanoid"
                and conv == "generic"
                and {"thigh_l", "shin_r", "hand_l", "chest", "head"} <= set(got)
            )
            ok &= good
            print(f"{'OK  ' if good else 'FAIL'} generic humanoid inference on unnamed bones: {got}")
            # a bare mesh is refused
            try:
                bad = tmp / "bare.glb"
                RIO.write_glb(bad, {"asset": {"version": "2.0"}, "nodes": [], "meshes": []}, b"")
                RIO.read_glb(bad)
                ok = False
                print("FAIL a mesh without a skin was accepted")
            except SystemExit:
                print("OK   a mesh without a skin is refused")
        finally:
            L.CREATURES = real
    print("SELFTEST", "OK" if ok else "FAILED")
    return 0 if ok else 1


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("input", nargs="?", help="rigged mesh: .glb (glTF 2.0) or .fbx (converted with Blender)")
    ap.add_argument("--id", help="creature id (lower-case); becomes creatures/<id>/")
    ap.add_argument(
        "--mass-kg", type=float, help="total mass (default: 22 x height^2 for a humanoid, else volume x 1000 kg/m^3)"
    )
    ap.add_argument("--height-m", type=float, help="rescale to this height (default: the file's own size)")
    ap.add_argument("--convention", default="auto", choices=["auto", "mixamo", "ue5", "generic"])
    ap.add_argument(
        "--forward",
        default="auto",
        choices=["auto", "+x", "-x", "+y", "-y", "+z", "-z"],
        help="the model's front in glTF axes, when the geometry cannot tell",
    )
    ap.add_argument("--keep-textures", action="store_true", help="embed the input's base-colour textures in skin.glb")
    ap.add_argument("--morphology-id", type=int, help="morphology one-hot slot (default: the first free of 8)")
    ap.add_argument("--blender", help="blender executable for .fbx input")
    ap.add_argument("--label", help="provenance label for the input (default: its file name)")
    ap.add_argument("--force", action="store_true", help="re-import over an earlier import of the same id")
    ap.add_argument(
        "--neutral-pose",
        action="store_true",
        help="relax a T-pose humanoid into a neutral A-pose home keyframe (re-skinned to match)",
    )
    ap.add_argument(
        "--json",
        action="store_true",
        help='print one final JSON line {"ok", "id", "convention", ..., "warnings", "error"} for callers',
    )
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args(argv)
    if a.selftest:
        return selftest()
    result = {
        "ok": False,
        "id": a.id,
        "convention": None,
        "kind": None,
        "bodies": 0,
        "joints": 0,
        "roles_mapped": 0,
        "roles_total": L.N_ROLES,
        "mass_kg": 0.0,
        "height_m": 0.0,
        "out_dir": f"unite/creatures/{a.id}",
        "warnings": [],
        "error": None,
    }

    def finish(code):
        if a.json:
            print(json.dumps(result), flush=True)
        return code

    if not a.input or not a.id:
        if a.json:
            result["error"] = "pass <file.glb|fbx> --id <id>, or --selftest"
            return finish(2)
        ap.error("pass <file.glb|fbx> --id <id>, or --selftest")
    try:
        r = import_rig(
            Path(a.input),
            a.id,
            a.mass_kg,
            a.height_m,
            a.convention,
            a.forward,
            a.keep_textures,
            a.morphology_id,
            a.blender,
            a.force,
            a.label,
            neutral_pose=a.neutral_pose,
        )
    except RIO.BadInput as e:
        result["error"] = str(e.msg)
        print(f"  BAD INPUT {e.msg}", file=sys.stderr)
        return finish(2)
    except (SystemExit, Exception) as e:  # noqa: BLE001 - any failure of the import is reported, not raised
        result["error"] = f"{type(e).__name__}: {e}"
        print(f"  FAILED {result['error']}", file=sys.stderr)
        return finish(1)
    _summary_keys = ("convention", "kind", "bodies", "joints", "roles_mapped", "roles_total", "mass_kg", "height_m")
    result.update({k: r[k] for k in _summary_keys})
    za = r["zero_action"]
    result["warnings"] = list(r["notes"])
    if za["fell_at_s"] is not None:
        result["warnings"].append(f"falls after {za['fell_at_s']} s with zero action (untrained; expected)")
    if r["unmapped_roles"]:
        result["warnings"].append(f"unmapped roles (PD-held / zero-filled): {', '.join(r['unmapped_roles'])}")
    _step("checks")
    refresh_index()
    errs = verify(a.id)
    for e in errs:
        print(f"  FAIL {e}")
    print("OK" if not errs else "FAILED")
    result["ok"] = not errs
    result["error"] = "; ".join(errs) or None
    return finish(0 if not errs else 1)


if __name__ == "__main__":
    sys.exit(main())
