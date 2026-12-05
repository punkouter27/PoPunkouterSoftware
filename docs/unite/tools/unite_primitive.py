# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.1.0",
#   "numpy==2.5.5",
#   "pyyaml==6.0.4",
# ]
# ///
"""Create a simple UNITE creature from code: MuJoCo primitives only, no rig and no skinned mesh.

    python tools/unite_primitive.py worm --id worm3 --segments 3      # a 3-segment worm (4 motors)
    python tools/unite_primitive.py worm --id worm3 --segments 3 --force --json   # rebuild; one JSON line (site UI)
    python tools/unite_primitive.py --selftest                         # every size, built in a temp dir

Owner decision 2026-12-05: simple creatures such as worms are made programmatically. They have no skin.glb; their
MuJoCo shapes (the capsules joined by the joints) are the only visuals, in the trainer, the site's 3D player and
every app. Rigged skinned meshes (tools/unite_import.py) stay the way to add a humanoid or any other detailed model.

What it writes, like unite_import.py, so every other UNITE tool treats the creature the same way:

    creatures/<id>/import/source.xml   the generated MJCF (the source build_creatures.py rebuilds from)
    creatures/<id>/import/import.json  provenance: this tool, the parameters, "primitive": true
    creatures/<id>/role_map.json       joint -> role on the archetype's socket
    creatures/<id>/creature.xml, scene.xml, contract.json, golden_role_obs.npz   (build_creatures.py, role_obs.py)

"primitive": true in import.json is what tells build_skin.py / check_creatures.py that the missing skin.glb is
intended (RULES.md R47).

A worm is a chain of capsules lying along +X (head at the front, two eyes), each joint pair a pitch and a yaw hinge
named seg<i>_pitch / seg<i>_yaw, which are the worm archetype's roles (67 observations, 12 actions; unused slots are
masked). 2 to 7 segments: the socket holds 6 jointed segments behind the head.
"""

from __future__ import annotations

import argparse
import json
import re
import shutil
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pocontract_lib as L  # noqa: E402

TOOL_VERSION = "1.0.0"
KINDS = ("worm",)
MIN_SEGMENTS, MAX_SEGMENTS = 2, 7  # the worm socket has seg1..seg6 behind the head (seg0)

# One worm segment: capsule half-length and radius, mass and inertia. The head is a little bigger, the tail smaller.
SEG_PITCH = 0.13      # distance between segment centres (m)
JOINT_RANGE = 1.1     # rad, each way
HEAD = dict(lo=-0.04, hi=0.05, radius=0.040, mass=0.14, inertia=(0.00015, 0.00035, 0.00035))
BODY = dict(lo=-0.04, hi=0.04, radius=0.036, mass=0.12, inertia=(0.00012, 0.00030, 0.00030))
TAIL = dict(lo=-0.035, hi=0.035, radius=0.032, mass=0.10, inertia=(0.00010, 0.00025, 0.00025))
ROOT_Z = 0.045


class BadInput(Exception):
    def __init__(self, msg):
        super().__init__(msg)
        self.msg = msg


def _f(x: float) -> str:
    return f"{x:.6g}"


def _colour(i: int) -> str:
    """Head to tail, a green that alternates a little so the segments read as separate shapes."""
    shade = (0.0, 0.06, -0.04)[i % 3]
    r, g, b = 0.22 + shade, 0.72 + shade, 0.56 + shade
    return f"{r:.2f} {g:.2f} {b:.2f} 1"


def worm_xml(cid: str, segments: int) -> str:
    """The MJCF of a worm with `segments` capsules (segments - 1 joint pairs)."""
    def seg(i):
        return HEAD if i == 0 else (TAIL if i == segments - 1 else BODY)

    def body(i, indent):
        p, s = " " * indent, seg(i)
        lines = []
        if i == 0:
            lines.append(f'{p}<body name="seg0" pos="0 0 {_f(ROOT_Z)}">')
            lines.append(f'{p}  <freejoint name="root"/>')
        else:
            lines.append(f'{p}<body name="seg{i}" pos="{_f(-SEG_PITCH)} 0 0">')
            for axis, vec in (("pitch", "0 1 0"), ("yaw", "0 0 1")):
                lines.append(f'{p}  <joint name="seg{i}_{axis}" type="hinge" axis="{vec}" '
                             f'pos="{_f(SEG_PITCH / 2)} 0 0" range="{_f(-JOINT_RANGE)} {_f(JOINT_RANGE)}"/>')
        ix, iy, iz = s["inertia"]
        lines.append(f'{p}  <inertial pos="0 0 0" mass="{_f(s["mass"])}" diaginertia="{_f(ix)} {_f(iy)} {_f(iz)}"/>')
        lines.append(f'{p}  <geom name="seg{i}_geom" type="capsule" fromto="{_f(s["lo"])} 0 0 {_f(s["hi"])} 0 0" '
                     f'size="{_f(s["radius"])}" rgba="{_colour(i)}"/>')
        if i == 0:
            for side, y in (("l", 0.022), ("r", -0.022)):
                lines.append(f'{p}  <geom name="eye_{side}" type="sphere" pos="0.055 {_f(y)} 0.022" size="0.011" '
                             'contype="0" conaffinity="0" rgba="0.10 0.12 0.16 1"/>')
        if i + 1 < segments:
            lines.append("")
            lines += body(i + 1, indent + 2)
        lines.append(f"{p}</body>")
        return lines

    joints = [f"seg{i}_{axis}" for i in range(1, segments) for axis in ("pitch", "yaw")]
    actuators = [f'    <position name="act_{j}" joint="{j}" kp="3.0" kv="0.15" '
                 f'ctrlrange="{_f(-JOINT_RANGE)} {_f(JOINT_RANGE)}" forcerange="-2.5 2.5"/>' for j in joints]
    qpos = " ".join(["0 0", _f(ROOT_Z), "1 0 0 0"] + ["0"] * len(joints))
    return "\n".join([
        f'<mujoco model="{cid}">',
        '  <compiler angle="radian" autolimits="true"/>',
        '  <option timestep="0.005" integrator="implicitfast" gravity="0 0 -9.81"/>',
        "",
        "  <default>",
        '    <geom friction="0.9 0.005 0.0001" condim="3" contype="1" conaffinity="1"/>',
        '    <joint damping="0.05" armature="0.002" limited="true"/>',
        "  </default>",
        "",
        "  <worldbody>",
        *body(0, 4),
        "  </worldbody>",
        "",
        "  <actuator>",
        *actuators,
        "  </actuator>",
        "",
        "  <keyframe>",
        f'    <key name="home" qpos="{qpos}"/>',
        "  </keyframe>",
        "</mujoco>",
        "",
    ])


def _step(name):
    print(f"STEP: {name}", flush=True)


def create(kind: str, cid: str, segments: int, force: bool = False, morphology_id: int | None = None) -> dict:
    import build_creatures as BC
    import mujoco
    import role_obs as RO
    import unite_import as UI

    if kind not in KINDS:
        raise BadInput(f"kind must be one of: {', '.join(KINDS)}")
    if not re.fullmatch(r"[a-z][a-z0-9_]{1,40}", cid or ""):
        raise BadInput("--id must be lower-case letters, digits and _ (2-41 chars), starting with a letter")
    if not MIN_SEGMENTS <= segments <= MAX_SEGMENTS:
        raise BadInput(f"a worm has {MIN_SEGMENTS} to {MAX_SEGMENTS} segments")
    if cid in BC.BUILTIN:
        raise BadInput(f"{cid} is a built-in creature built from its own source; this tool never touches it")
    cdir = L.CREATURES / cid
    meta_path = cdir / "import" / "import.json"
    if cdir.exists() and not meta_path.exists() and any(cdir.iterdir()):
        raise BadInput(f"{cdir} exists and was not made by a UNITE import tool; pick another --id")
    if meta_path.exists() and not force:
        raise BadInput(f"{cid} already exists; pass --force to rebuild it")

    _step("physics")
    xml = worm_xml(cid, segments)
    m = mujoco.MjModel.from_xml_string(xml)  # compiles or raises
    mass = float(m.body_mass.sum())
    length = SEG_PITCH * (segments - 1) + (HEAD["hi"] + HEAD["radius"]) + (-TAIL["lo"] + TAIL["radius"])
    joints = [f"seg{i}_{axis}" for i in range(1, segments) for axis in ("pitch", "yaw")]
    notes: list[str] = []
    mid = UI._free_morphology_id(cid, morphology_id, kind, notes)
    meta = {
        "_comment": "unite_primitive.py provenance for this creature; build_creatures.py registers every "
                    "creatures/*/import/import.json and rebuilds it from source.xml next to it.",
        "tool": "unite_primitive.py", "tool_version": TOOL_VERSION,
        "primitive": True,
        "params": {"kind": kind, "segments": segments},
        "convention": "primitive", "kind": kind, "root_body": "seg0", "morphology_id": mid,
        "height_m": round(2 * HEAD["radius"], 4), "length_m": round(length, 4), "mass_kg": round(mass, 4),
        "assumptions": notes + [
            "frame: MuJoCo Z-up, metres, head (seg0) at the front facing +X, lying on z = 0",
            "no rig and no skinned mesh: the MuJoCo shapes are the only visuals (owner, 2026-12-05)",
            f"each joint pair is a pitch and a yaw hinge, range +-{JOINT_RANGE} rad, position servo kp 3.0, kv 0.15",
        ],
        "notes": (f"Made by tools/unite_primitive.py: a {segments}-segment {kind} of MuJoCo capsules, "
                  f"{len(joints)} pitch/yaw joints on the {kind} archetype socket, {mass:.2f} kg, {length:.2f} m "
                  "long. Generated physics, not measured. No skin.glb: its shapes are its only visuals."),
    }
    if cdir.exists():
        for f in ("creature.xml", "scene.xml", "contract.json", "role_map.json", "skin.glb", "golden_role_obs.npz"):
            (cdir / f).unlink(missing_ok=True)
        shutil.rmtree(cdir / "import", ignore_errors=True)
    (cdir / "import").mkdir(parents=True, exist_ok=True)
    (cdir / "import" / "source.xml").write_text(xml, encoding="utf-8", newline="\n")
    L.write_json(meta_path, meta)
    L.write_json(cdir / "role_map.json", {
        "_comment": "joint -> canonical role. null means held outside the brain (PD-held at default). Written by "
                    "unite_primitive.py; rerun it with --force to change the creature.",
        "kind": kind, "roles": {j: j for j in joints}})

    _step("emit")
    contract = BC.build_one(cid, BC.import_spec(cid), L.CREATURES)
    RO.write_golden(cid)
    return {
        "id": cid, "convention": "primitive", "kind": kind, "bodies": segments,
        "joints": len(contract["morphology"]["joints"]), "roles_mapped": int(sum(contract["roles"]["mask"])),
        "roles_total": len(contract["roles"]["canonical_order"]), "mass_kg": round(mass, 2),
        "height_m": round(2 * HEAD["radius"], 3), "length_m": round(length, 3), "morphology_id": mid,
        "zero_action": UI.zero_action_rollout(cid), "notes": notes,
    }


def selftest() -> int:
    import unite_import as UI

    ok = True
    real = L.CREATURES
    with tempfile.TemporaryDirectory() as tmp:
        L.CREATURES = Path(tmp) / "creatures"
        L.CREATURES.mkdir()
        try:
            for n in range(MIN_SEGMENTS, MAX_SEGMENTS + 1):
                cid = f"selftest_worm{n}"
                r = create("worm", cid, n)
                errs = UI.verify(cid)
                good = (not errs and r["kind"] == "worm" and r["bodies"] == n and r["joints"] == 2 * (n - 1)
                        and r["roles_mapped"] == 2 * (n - 1) and r["zero_action"]["finite"]
                        and not (L.CREATURES / cid / "skin.glb").exists())
                ok &= good
                print(f"{'OK  ' if good else 'FAIL'} {cid}: bodies={r['bodies']} joints={r['joints']} "
                      f"roles={r['roles_mapped']}/{r['roles_total']} mass={r['mass_kg']} kg")
                for e in errs:
                    print(f"       {e}")
            for bad, why in ((1, "too few segments"), (8, "too many segments")):
                try:
                    create("worm", "selftest_bad", bad)
                    ok = False
                    print(f"FAIL {why} was accepted")
                except BadInput:
                    print(f"OK   {why} is refused")
        finally:
            L.CREATURES = real
    print("SELFTEST", "OK" if ok else "FAILED")
    return 0 if ok else 1


def main(argv=None) -> int:
    import unite_import as UI

    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("kind", nargs="?", choices=KINDS, help="the kind of simple creature")
    ap.add_argument("--id", help="creature id (lower-case); becomes creatures/<id>/")
    ap.add_argument("--segments", type=int, default=3, help=f"worm segments, {MIN_SEGMENTS}-{MAX_SEGMENTS} (default 3)")
    ap.add_argument("--morphology-id", type=int, help="morphology slot (default: the first free of 8)")
    ap.add_argument("--force", action="store_true", help="rebuild over an earlier creature of the same id")
    ap.add_argument("--json", action="store_true",
                    help='print one final JSON line {"ok", "id", "kind", ..., "warnings", "error"} for callers')
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args(argv)
    if a.selftest:
        return selftest()
    result = {"ok": False, "id": a.id, "convention": "primitive", "kind": a.kind, "bodies": 0, "joints": 0,
              "roles_mapped": 0, "roles_total": 0, "mass_kg": 0.0, "height_m": 0.0,
              "out_dir": f"docs/unite/creatures/{a.id}", "warnings": [], "error": None}

    def finish(code):
        if a.json:
            print(json.dumps(result), flush=True)
        return code

    if not a.kind or not a.id:
        if a.json:
            result["error"] = "pass <kind> --id <id>, or --selftest"
            return finish(2)
        ap.error("pass <kind> --id <id>, or --selftest")
    try:
        r = create(a.kind, a.id, a.segments, a.force, a.morphology_id)
    except BadInput as e:
        result["error"] = str(e.msg)
        print(f"  BAD INPUT {e.msg}", file=sys.stderr)
        return finish(2)
    except (SystemExit, Exception) as e:  # noqa: BLE001 - any failure is reported, not raised
        result["error"] = f"{type(e).__name__}: {e}"
        print(f"  FAILED {result['error']}", file=sys.stderr)
        return finish(1)
    result.update({k: r[k] for k in ("kind", "bodies", "joints", "roles_mapped", "roles_total", "mass_kg",
                                     "height_m")})
    result["warnings"] = list(r["notes"])
    print(f"  {r['id']}: {r['kind']}, {r['bodies']} segments, {r['joints']} joints, roles "
          f"{r['roles_mapped']}/{r['roles_total']}, {r['mass_kg']} kg, {r['length_m']} m long, no skin (primitive)")
    _step("checks")
    UI.refresh_index()
    errs = UI.verify(a.id)
    for e in errs:
        print(f"  FAIL {e}")
    print("OK" if not errs else "FAILED")
    result["ok"] = not errs
    result["error"] = "; ".join(errs) or None
    return finish(0 if not errs else 1)


if __name__ == "__main__":
    sys.exit(main())
