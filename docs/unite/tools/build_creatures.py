# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.1.0",
#   "numpy==2.5.5",
#   "pyyaml==6.0.4",
# ]
# ///
"""Build PoPunkouterSoftware/docs/unite/creatures from the repos' existing MJCFs.

    python tools/build_creatures.py            # build every creature + INDEX.md
    python tools/build_creatures.py go2 r1     # build a subset
    python tools/build_creatures.py --check    # read-only: 0 OK, 1 STALE/FAIL, 2 source drift only
    python tools/build_creatures.py --page-only          # just _CODEMATT/creatures.html from the contracts

Each creature is written as a PORTABLE PREFAB:

    creatures/<id>/creature.xml   flat, self-contained, no <option>, no floor, no light,
                                  <compiler angle="radian">, meshes referenced as "meshes/x.obj"
                                  with NO meshdir (meshdir is dropped by MuJoCo's <include>,
                                  verified on 4.0.0; so is every other compiler attribute)
    creatures/<id>/scene.xml      <include creature.xml> + the training <option> + floor + light
    creatures/<id>/role_map.json  joint -> canonical role, the human-editable input
    creatures/<id>/contract.json  emitted by pocontract
    creatures/<id>/meshes/        vendored mesh files, basenames only

The split is verified by tools/check_creatures.py against the original source model.

--check builds into a temp dir and diffs it against creatures/ (generated.written_at ignored), so it never
writes. A source that is missing, or whose sha256 differs from contract.json -> generated.source_sha256, is
reported as DRIFT: the vendored creature.xml + role_map.json are re-verified against the contract instead.
"""

import argparse
import hashlib
import html
import json
import shutil
import sys
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pocontract_lib as L  # noqa: E402

ROOT = L.UNITE.parents[2]  # _CODEMATT (UNITE = PoPunkouterSoftware/docs/unite)
RACE = ROOT / "PoRaceUnreal" / "data" / "assets"  # PoRaceUnreal's runtime models (its trainer: tasks/poraceunreal)
MJCF = ROOT / "PoRobotTrain" / "mjcf"
BB = ROOT / "PoBasketballUnreal" / "sim" / "assets"
PAGE = ROOT / "creatures.html"  # the cross-app comparison page, generated from every contract.json

# id -> source, kind, meshdir override, root body, hardware flag
REGISTRY = {
    "unitree_r1_a5": dict(
        source=MJCF / "r1_twin.xml", kind="humanoid", root_body="pelvis", hardware=True,
        hardware_yaml=ROOT / "PoRobotTrain" / "RobotControl" / "configs" / "r1_joint_map.yaml",
        label="PoRobotTrain/mjcf/r1_twin.xml",
        legacy=[
            {"name": "r1_level0_upperbody", "n_obs": 23, "n_action": 7,
             "source": "PoRobotTrain/RobotControl/models/r1_level0_upperbody/deploy.yaml", "status": "live"},
            {"name": "r1_head_skill", "n_obs": 9, "n_action": 2,
             "source": "PoRobotTrain/RobotControl/models/head_skills/look_at/deploy.json", "status": "live"},
            {"name": "r1_head_skill_single", "n_obs": 6, "n_action": 1,
             "source": "PoRobotTrain/RobotControl/models/head_skills/nod_yes/deploy.json", "status": "live"},
            {"name": "r1_level2_velocity", "n_obs": 83, "n_action": 24,
             "source": "PoRobotTrain/docs/level2_walk.md (mjlab sandbox, MuJoCo 3.5.0)", "status": "bridge"},
        ],
        mass_target_kg=29.0,
        mass_source="Unitree R1 / R1 EDU official spec (26 DoF, 2-DoF head): 'Weight (With Battery) About 29kg', "
        "https://www.unitree.com/R1, read 2026-11-28; the owner chose the manufacturer figure (robot not weighed)",
        notes="Hardware-backed: this contract is the one the physical Unitree R1 A5 is driven with. "
              "Blueprints and the deploy gate live in PoRobotTrain; this folder is the portable twin. "
              "Any brain exported here must pass pocontract verify + the PoRobotTrain gate before it is copied on. "
              "Earth and timing verified: gravity [0,0,-9.81], SI metres/radians, 5 ms implicitfast, 50 Hz policy. "
              "KNOWN GAPS vs the physical A5 (from PoRobotTrain/docs/level2_walk.md and "
              "configs/sim_calibration.yaml, tracked in this folder's README): twin mass set to Unitree's "
              "published 'about 29 kg with battery' (source MJCF 30.15 kg incl. head links, "
              "scaled uniformly; the robot itself is still unweighed); "
              "contacts condim 6 / friction 1.0 vs training condim 3 / "
              "0.6 randomised 0.3-1.6; sim_calibration last_calibrated_at is null and parity_rms_deg is null, "
              "so the actuator chain has never been identified against the robot; the twin applies no domain "
              "randomisation. Do not treat this contract alone as proof of sim-to-real fidelity.",
    ),
    "go2": dict(
        source=RACE / "go2" / "go2_porace.xml",
        scene_source=RACE / "go2" / "scene_porace.xml",
        kind="quadruped", root_body="base",
        label="PoRaceUnreal/data/assets/go2/go2_porace.xml",
        notes="Unitree Go2 quadruped using the native UNITE v3 quadruped archetype socket (12 DoF, 67 obs / 12 act).",
    ),
    "matthew": dict(
        source=RACE / "matt" / "matt_porace.xml", kind="humanoid", root_body="pelvis",
        label="PoRaceUnreal/data/assets/matt/matt_porace.xml",
        notes="The Matt human racer (G1 joint layout). Source is a full scene; the floor, light, option and "
              "keyframe are split out into scene.xml.",
    ),
    "grandma": dict(
        source=BB / "grandma_unite.xml", kind="humanoid", root_body="pelvis",
        label="PoBasketballUnreal/sim/assets/grandma_unite.xml",
        notes="Derived from PoRaceUnreal/data/assets/grandma/grandma_porace.xml by PoBasketballUnreal's "
              "sim/tools/build_grandma_unite.py (2026-11-30): level soles, a balanced home pose (CoM 5.3 cm "
              "ahead of the ankles, was 13.5) and ankle kp 50 -> 100, so ankle authority is 3.8x the static "
              "need (was 0.8x: no brain could stand her). PoRaceUnreal's own file and legacy brains are untouched.",
    ),
    "g1": dict(
        source=RACE / "g1" / "g1_porace.xml", kind="humanoid", root_body="pelvis",
        label="PoRaceUnreal/data/assets/g1/g1_porace.xml",
        notes="KNOWN DEFECT: only 2 of 13 geoms collide (left_foot, right_foot, both thin meshes), so "
              "the creature sinks through the floor within ~6 s of falling (pelvis z +0.43 -> -0.74). "
              "It is usable for kinematic/render work but not for physics training until collision "
              "geoms are added to the body links.",
    ),
    "streetball_humanoid": dict(
        source=BB / "humanoid.xml", scene_source=BB / "scene.xml",
        kind="humanoid", root_body="pelvis", angle_from="degree",
        label="PoBasketballUnreal/sim/assets/humanoid.xml",
        notes="The basketball mannequin. Source uses compiler angle=degree; every angle is converted to "
              "radians here so one unit system holds across the family (a host's <compiler> wins over an "
              "included file's, so mixed units would silently corrupt the model).",
    ),
    "worm": dict(
        source=L.UNITE / "sources" / "worm.xml",
        kind="worm", root_body="seg0",
        label="PoPunkouterSoftware/docs/unite/sources/worm.xml",
        notes="UNITE v3 limbless crawler starter creature: 5 capsule segments, 8 pitch/yaw DoF on the native "
              "worm archetype socket (67 obs / 12 act), trained with the limbless_crawler profile (no fall-height "
              "termination, body-relative payload scaling).",
    ),
    "worm3": dict(
        source=L.UNITE / "sources" / "worm3.xml", morphology_id=7,
        kind="worm", root_body="seg0",
        label="PoPunkouterSoftware/docs/unite/sources/worm3.xml",
        notes="Minimal 3-segment worm (4 pitch/yaw DoF, ~0.36 kg) for fast UNITE v3 end-to-end training, ONNX "
              "export, and 3D viewer verification.",
    ),
    "worm2": dict(
        source=L.UNITE / "sources" / "worm2.xml", morphology_id=9,
        kind="worm", root_body="seg0",
        label="PoPunkouterSoftware/docs/unite/sources/worm2.xml",
        notes="Simplest worm: 2 segments, 2 pitch/yaw DoF (~0.24 kg). Used to compare every UNITE training method "
              "(laptop CPU/GPU, pipeline, queue, cloud) on the same tiny body.",
    ),
    "worm4": dict(
        source=L.UNITE / "sources" / "worm4.xml", morphology_id=8,
        kind="worm", root_body="seg0",
        label="PoPunkouterSoftware/docs/unite/sources/worm4.xml",
        notes="4-segment worm (6 pitch/yaw DoF, ~0.48 kg) between worm3 and worm; the start-to-finish UNITE v3 "
              "example: source MJCF -> creature package -> crawl brain -> portable -> brain store.",
    ),
}

# The hand-registered creatures above keep their morphology_id = their index in this sorted set, forever (worm2/3/4 pin
# theirs explicitly, since a new id sorting before them would otherwise shift them): an imported
# creature must never shift them (that would change every existing contract and brain).
BUILTIN = frozenset(REGISTRY)


def import_spec(cid):
    """A creature made by tools/unite_import.py: its source MJCF and provenance live in creatures/<id>/import/.
    Its role_map.json is an INPUT (the importer's draft, edited by the owner), read back as explicit overrides."""
    cdir = L.CREATURES / cid
    meta = json.loads((cdir / "import" / "import.json").read_text(encoding="utf-8"))
    rm = cdir / "role_map.json"
    overrides = json.loads(rm.read_text(encoding="utf-8"))["roles"] if rm.exists() else {}
    return dict(
        source=cdir / "import" / "source.xml", kind=meta["kind"], root_body=meta["root_body"],
        label=f"PoPunkouterSoftware/docs/unite/creatures/{cid}/import/source.xml",
        notes=meta.get("notes", ""), morphology_id=int(meta["morphology_id"]), role_overrides=overrides,
        imported=True,
    )


def imported_ids():
    return sorted(p.parent.parent.name for p in L.CREATURES.glob("*/import/import.json")
                  if p.parent.parent.name not in BUILTIN)


for _cid in imported_ids():
    REGISTRY[_cid] = import_spec(_cid)


# Entities that are scene furniture, not the creature.
FURNITURE_DROP = {"option", "statistic", "visual", "size", "keyframe"}

ANGLE_ATTRS = ("range", "ref", "springref")


def localname(tag):
    return tag.split("}")[-1]


def convert_degrees_to_radians(root):
    import math

    for el in root.iter():
        if localname(el.tag) != "joint":
            continue
        for attr in ANGLE_ATTRS:
            if attr in el.attrib:
                vals = [float(v) * math.pi / 180.0 for v in el.attrib[attr].split()]
                el.set(attr, " ".join(f"{v:.10g}" for v in vals))


def collect_meshes(root, src_dir, meshdir):
    """Every <mesh file=...> resolved against the source, returned as [(element, abs_path)]."""
    out = []
    for el in root.iter():
        if localname(el.tag) != "mesh":
            continue
        f = el.get("file")
        if not f:
            continue
        cand = (src_dir / meshdir / f) if meshdir else (src_dir / f)
        if not cand.exists():
            cand = src_dir / f
        if not cand.exists():
            raise SystemExit(f"mesh {f} not found next to {src_dir}")
        out.append((el, cand, f))
    return out


def build_one(cid, spec, out_root):
    import mujoco

    src = Path(spec["source"])
    src_dir = src.parent
    tree = ET.parse(src)
    root = tree.getroot()

    if spec.get("angle_from") == "degree":
        convert_degrees_to_radians(root)

    # ---- assets: vendored meshes, no meshdir
    comp = root.find("compiler")
    meshdir = ""
    if comp is not None:
        meshdir = comp.get("meshdir") or ""
        for attr in ("meshdir", "assetdir", "texturedir"):
            comp.attrib.pop(attr, None)
        comp.set("angle", "radian")
        comp.set("autolimits", "true")
    else:
        comp = ET.Element("compiler", {"angle": "radian", "autolimits": "true"})
        root.insert(0, comp)

    cdir = out_root / cid
    mesh_out = cdir / "meshes"
    meshes = collect_meshes(root, src_dir, meshdir)
    if meshes:
        mesh_out.mkdir(parents=True, exist_ok=True)
    for el, path, _f in meshes:
        shutil.copy2(path, mesh_out / path.name)
        el.set("file", f"meshes/{path.name}")

    # ---- drop scene furniture
    for child in list(root):
        if localname(child.tag) in FURNITURE_DROP:
            root.remove(child)

    # ---- keep only the creature's root body in worldbody
    wb = root.find("worldbody")
    if wb is None:
        raise SystemExit(f"{cid}: no worldbody")
    root_body = spec.get("root_body")
    keep = None
    for child in list(wb):
        tag = localname(child.tag)
        if tag == "body" and child.get("name") == root_body:
            keep = child
            continue
        wb.remove(child)
    if keep is None:
        raise SystemExit(f"{cid}: root body {root_body!r} not in worldbody")

    # ---- strip ground-only assets that the floor no longer uses
    asset = root.find("asset")
    if asset is not None:
        for child in list(asset):
            if localname(child.tag) in ("texture", "material"):
                nm = (child.get("name") or "").lower()
                if "ground" in nm or "floor" in nm or child.get("type") == "skybox":
                    asset.remove(child)

    # ---- anything that referenced a dropped name (floor, stand, pooled props) is scene-level:
    #      move it to scene.xml instead of leaving a dangling reference in the creature.
    present = {e.get("name") for e in root.iter() if e.get("name")}
    scene_extra = []
    for section in ("sensor", "contact", "equality"):
        sec = root.find(section)
        if sec is None:
            continue
        for child in list(sec):
            vals = {v for v in child.attrib.values()}
            if vals - present:
                scene_extra.append(ET.tostring(child, encoding="unicode").strip())
                sec.remove(child)
        if len(sec) == 0:
            root.remove(sec)

    # ---- a declared total-mass correction (spec mass_target_kg + mass_source): every body's mass and inertia scale by
    #      the same factor, so the centre of mass and the inertia ratios stay the source model's; only the total moves
    if spec.get("mass_target_kg"):
        inertials = list(keep.iter("inertial"))
        if not inertials or any(el.get("mass") is None for el in inertials):
            raise SystemExit(f"{cid}: mass_target_kg needs an explicit <inertial mass> on every body")
        total = sum(float(el.get("mass")) for el in inertials)
        factor = float(spec["mass_target_kg"]) / total
        for el in inertials:
            el.set("mass", f"{float(el.get('mass')) * factor:.9g}")
            for attr in ("diaginertia", "fullinertia"):
                if el.get(attr):
                    el.set(attr, " ".join(f"{float(v) * factor:.9g}" for v in el.get(attr).split()))
        print(f"{cid}: total mass {total:.4f} kg -> {float(spec['mass_target_kg']):.4f} kg (x{factor:.6f}); "
              f"source: {spec.get('mass_source', 'UNSTATED')}")

    # ---- creature.xml
    cdir.mkdir(parents=True, exist_ok=True)
    ET.indent(tree, space="  ")
    creature_xml = cdir / "creature.xml"
    tree.write(creature_xml, encoding="utf-8", xml_declaration=True)  # binary mode: LF as indented
    _prepend_note(creature_xml, cid, "portable prefab")

    # ---- scene.xml (keeps the training option + keyframe from the source)
    _m_probe = mujoco.MjModel.from_xml_path(str(creature_xml))
    scene = _scene_xml(spec.get("scene_source", src), cid, scene_extra, _m_probe.nq, _m_probe.nu, creature_xml)
    (cdir / "scene.xml").write_text(scene, encoding="utf-8", newline="\n")

    # ---- role map: explicit overrides plus the auto map, so the file shows every decision
    m = mujoco.MjModel.from_xml_path(str(creature_xml))
    role_map = {}
    for j in range(m.njnt):
        if int(m.jnt_type[j]) == int(mujoco.mjtJoint.mjJNT_FREE):
            continue
        jn = mujoco.mj_id2name(m, mujoco.mjtObj.mjOBJ_JOINT, j)
        if jn:
            role_map[jn] = L.auto_role(jn, spec["kind"])
    for jn, role in spec.get("role_overrides", {}).items():
        if jn in role_map:
            role_map[jn] = role
    role_map = L.dedupe_roles(role_map)
    L.write_json(cdir / "role_map.json", {
        "_comment": "joint -> canonical role. null means held outside the brain (PD-held at default)."
                    " Edit this file, then rerun tools/build_creatures.py.",
        "kind": spec["kind"],
        "roles": role_map,
    })

    # ---- contract
    hardware = None
    if spec.get("hardware"):
        hw_path = cdir / "hardware.json"
        if spec.get("hardware_yaml"):
            L.write_json(hw_path, _r1_hardware(spec["hardware_yaml"]))
        hardware = json.loads(hw_path.read_text(encoding="utf-8"))

    contract = _emit_contract(cid, spec, cdir, role_map, hardware)
    # the vendored source, pinned by hash. Outside every hash in contract.hashes (generated is not hashed).
    contract["generated"]["source_sha256"] = _file_sha(src)
    L.write_json(cdir / "contract.json", contract)
    return contract


def _emit_contract(cid, spec, cdir, role_map, hardware):
    import mujoco

    contract = L.build_contract(
        cid=cid,
        # Compile the SCENE, not the stripped creature: <option> lives in the scene (it is scene
        # furniture), so compiling the creature alone reports MuJoCo's defaults (2 ms, Euler,
        # pyramidal cone) instead of the training solver. model_numbers() filters to the creature
        # subtree by root_body, so the floor and lights contribute nothing but the correct option.
        xml_path=cdir / "scene.xml",
        role_map=role_map,
        kind=spec["kind"],
        mujoco_version=mujoco.__version__,
        root_body=spec.get("root_body"),
        hardware=hardware,
        notes=spec.get("notes", ""),
        source_label=spec.get("label", str(spec["source"])),
        morphology_id=spec.get("morphology_id", sorted(BUILTIN).index(cid) if cid in BUILTIN else 0),
        legacy=spec.get("legacy"),
    )
    if hardware:
        _apply_motor_slots(contract, hardware)
    return contract


def _file_sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def _source_drift(spec, contract):
    """None, or (missing|changed, path) for the files a creature is built from."""
    for key in ("source", "scene_source", "hardware_yaml"):
        p = spec.get(key)
        if p and not Path(p).exists():
            return "missing", spec["label"] if key == "source" else Path(p).relative_to(ROOT).as_posix()
    pinned = contract.get("generated", {}).get("source_sha256")
    if pinned and pinned != _file_sha(spec["source"]):
        return "changed", spec["label"]
    return None


def _vendored_errors(cid, spec, cdir, contract):
    """With the source gone or moved, prove the vendored files still ARE the contract: re-emit it from
    creature.xml (via scene.xml) + role_map.json and compare everything but the generated block."""
    errs = []
    try:
        rm = json.loads((cdir / "role_map.json").read_text(encoding="utf-8"))
        hw = None
        if spec.get("hardware"):
            hw = json.loads((cdir / "hardware.json").read_text(encoding="utf-8"))
        fresh = _emit_contract(cid, spec, cdir, rm["roles"], hw)
    except Exception as e:  # noqa: BLE001 - any compile/read failure is the finding
        return [f"vendored files do not compile into a contract: {e}"]
    if rm.get("kind") != contract.get("kind"):
        errs.append(f"role_map kind {rm.get('kind')!r} != contract kind {contract.get('kind')!r}")
    roles = {j["name"]: j["role"] for j in contract["morphology"]["joints"]}
    if {k: v for k, v in rm["roles"].items()} != roles:
        errs.append("role_map.json roles disagree with contract.json morphology.joints[].role")
    if L.strip_generated(fresh) != L.strip_generated(contract):
        diff = sorted(k for k in set(fresh) | set(contract)
                      if k != "generated" and fresh.get(k) != contract.get(k))
        errs.append(f"contract.json disagrees with the vendored creature.xml/scene.xml/role_map.json in {diff}")
    return errs


def _r1_hardware(yaml_path):
    """The physical bus contract, read from PoRobotTrain's joint map (the hardware source of truth)."""
    import yaml

    spec = yaml.safe_load(Path(yaml_path).read_text(encoding="utf-8"))
    slots, joints = {}, {}
    for row in spec["joints"]:
        slots[row["name"]] = int(row["motor_slot"])
        joints[row["name"]] = {
            "default": float(row["default"]),
            "kp": float(row["kp"]),
            "kd": float(row["kd"]),
            "effort": float(row["effort"]),
            "action_scale": float(row["action_scale"]),
            "limits": [float(x) for x in row["limits"]],
            "motor_slot": int(row["motor_slot"]),
            "policy_index": int(row["policy_index"]),
        }
    return {
        "_comment": "Physical bus contract for the Unitree R1 A5. Generated from "
                    "PoRobotTrain/RobotControl/configs/r1_joint_map.yaml, which stays the source of truth.",
        "robot": spec.get("robot"),
        "kind": "hardware",
        "owner_app": "PoRobotTrain",
        "num_joints": int(spec["num_joints"]),
        "bus": {
            "msg_type": spec.get("msg_type"),
            "lowcmd_topic": spec.get("lowcmd_topic"),
            "lowstate_topic": spec.get("lowstate_topic"),
            "num_slots": int(spec["lowcmd_num_slots"]),
            "unused_slots": sorted(set(range(int(spec["lowcmd_num_slots"]))) - set(slots.values())),
            "imu_body": spec.get("imu_body"),
        },
        "deploy_gate": {
            "required": True,
            "app": "PoRobotTrain",
            "sidecar": "RobotControl/models/<skill>/deploy.json",
            "checks": ["policy_sha256 matches the ONNX", "validation.passed is true",
                       "joint_map_sha256 matches this creature's role map"],
        },
        "policy_rate_hz": round(1.0 / 0.02, 3),
        "motor_slot": slots,
        "joints": joints,
    }


def _apply_motor_slots(contract, hardware):
    """Attach the physical bus index to each joint so a sim and the robot share one action vector."""
    slots = hardware.get("motor_slot", {})
    for j in contract["morphology"]["joints"]:
        if j["name"] in slots:
            j["motor_slot"] = int(slots[j["name"]])
    # defaults + gains come from the hardware joint map, which is the source of truth on hardware
    for j in contract["morphology"]["joints"]:
        hw = hardware.get("joints", {}).get(j["name"])
        if not hw:
            continue
        j["default"] = float(hw.get("default", j.get("default") or 0.0))
        for k in ("kp", "kd", "effort", "action_scale"):
            if hw.get(k) is not None:
                j[k] = float(hw[k])
    contract["hashes"]["morphology_sha256"] = L.sha(contract["morphology"])


def _prepend_note(path, cid, what):
    text = path.read_text(encoding="utf-8")
    note = (
        f"<!-- {what} for {cid}. GENERATED by tools/build_creatures.py from the source recorded in\n"
        f"     contract.json -> generated.source. Do not edit: rerun the builder.\n"
        f"     Portable: no meshdir, no floor, no light, no option, compiler angle=radian.\n"
        f"     Mount from a host scene with:  <compiler angle=\"radian\" autolimits=\"true\"/>  then\n"
        f"     <include file=\".../creatures/{cid}/creature.xml\"/> and provide <geom name=\"floor\"/>. -->\n"
    )
    if text.startswith("<?xml"):
        head, _, rest = text.partition("\n")
        text = head + "\n" + note + rest
    else:
        text = note + text
    path.write_text(text, encoding="utf-8", newline="\n")


def _home_keyframe(scene_src, creature_xml):
    """Build a creature-only `home` keyframe from the source scene's first keyframe.

    A source scene's keyframe qpos may interleave props with the creature (the Streetball scene's
    key holds the ball's free joint first, so a positional slice shifts every joint). This maps by
    *name*: each creature joint is looked up in the source model, its qpos is copied, and the result is
    assembled in the creature's own qpos order. Returns None when the source has no keyframe.
    """
    import mujoco

    ms = mujoco.MjModel.from_xml_path(str(scene_src))
    if ms.nkey == 0:
        return None
    mc = mujoco.MjModel.from_xml_path(str(creature_xml))
    src_key = ms.key_qpos[0]
    T = mujoco.mjtObj

    out = np.zeros(mc.nq, dtype=np.float64)
    for j in range(mc.njnt):
        name = mujoco.mj_id2name(mc, T.mjOBJ_JOINT, j)
        qadr = int(mc.jnt_qposadr[j])
        n = {int(mujoco.mjtJoint.mjJNT_FREE): 7, int(mujoco.mjtJoint.mjJNT_BALL): 4}.get(int(mc.jnt_type[j]), 1)
        if int(mc.jnt_type[j]) == int(mujoco.mjtJoint.mjJNT_FREE):
            body = mujoco.mj_id2name(mc, T.mjOBJ_BODY, int(mc.jnt_bodyid[j]))
            js = next((k for k in range(ms.njnt)
                       if int(ms.jnt_type[k]) == int(mujoco.mjtJoint.mjJNT_FREE)
                       and mujoco.mj_id2name(ms, T.mjOBJ_BODY, int(ms.jnt_bodyid[k])) == body), None)
            if js is None:
                return None
            out[qadr:qadr + 7] = src_key[int(ms.jnt_qposadr[js]):int(ms.jnt_qposadr[js]) + 7]
            continue
        if not name:
            continue
        js = mujoco.mj_name2id(ms, T.mjOBJ_JOINT, name)
        if js < 0:
            return None
        out[qadr:qadr + n] = src_key[int(ms.jnt_qposadr[js]):int(ms.jnt_qposadr[js]) + n]
    return out


def _scene_xml(src, cid, scene_extra=(), nq=None, nu=None, creature_xml=None):
    """The source's own <option> and <size>, a creature-only home keyframe, a floor and a light."""
    tree = ET.parse(src)
    root = tree.getroot()
    parts = []
    for el in root:
        tag = localname(el.tag)
        if tag in ("option", "size"):
            parts.append(ET.tostring(el, encoding="unicode"))

    home = _home_keyframe(src, creature_xml) if creature_xml is not None else None
    if home is not None and nq is not None and len(home) == nq:
        qpos = " ".join(f"{v:.8g}" for v in home)
        parts.append(f'  <keyframe>\n    <key name="home" qpos="{qpos}"/>\n  </keyframe>')
    body = "\n".join(parts)
    extra = "\n".join(scene_extra)
    extra_block = ""
    if extra:
        extra_block = (
            "\n  <!-- scene-level sensors / contacts moved out of creature.xml because they reference\n"
            "       the floor or scene props that a portable creature does not own. -->\n  <sensor>\n    "
            + extra.replace("\n", "\n    ")
            + "\n  </sensor>\n"
        )
    return f"""<mujoco model="{cid}_scene">
  <!-- standalone scene for {cid}. GENERATED by tools/build_creatures.py.
       The option, keyframe and size blocks are the training scene's, copied verbatim. -->
  <compiler angle="radian" autolimits="true"/>
  <include file="creature.xml"/>
{body}{extra_block}
  <asset>
    <texture type="2d" name="groundplane" builtin="checker" mark="edge" rgb1="0.25 0.27 0.3" rgb2="0.15 0.16 0.18"
      markrgb="1 1 1" width="300" height="300"/>
    <material name="groundplane" texture="groundplane" texuniform="true" texrepeat="5 5" reflectance="0"/>
  </asset>
  <worldbody>
    <light name="sun" pos="0 0 3" dir="0 0 -1" directional="true" diffuse="0.8 0.8 0.8"/>
    <geom name="floor" type="plane" size="0 0 0.05" material="groundplane" priority="1"
      friction="0.6" condim="3" contype="1" conaffinity="0"/>
  </worldbody>
</mujoco>
"""


def index_text(contracts):
    lines = [
        "# Creature index",
        "",
        "Generated by `tools/build_creatures.py`. Drop-in prefabs for every Po MuJoCo simulation.",
        "",
        "| id | kind | joints | roles mapped | n_obs | n_action | hardware | source |",
        "|---|---|---|---|---|---|---|---|",
    ]
    for cid in sorted(contracts):
        c = contracts[cid]
        mapped = sum(c["roles"]["mask"])
        total_roles = len(c["roles"]["canonical_order"])
        hw = "**yes**" if "hardware" in c else "no"
        src = c["generated"]["source"]
        lines.append(
            f"| [{cid}](./{cid}/creature.xml) | {c['kind']} | {len(c['morphology']['joints'])} | "
            f"{mapped}/{total_roles} | {c['observation']['n_obs']} | {c['action']['n_action']} | {hw} | `{src}` |"
        )
    lines += [
        "",
        "Rows whose source is `creatures/<id>/import/source.xml` were imported from a rigged skinned mesh by",
        "`tools/unite_import.py` (their `import/import.json` records the input file, the convention and every "
        "assumption;",
        "their `skin.glb` is that mesh, re-bound to one bone per body). To import one:",
        "",
        "```powershell",
        "python tools/unite_import.py <file.glb|fbx> --id <id> [--mass-kg 70] [--height-m 1.7] "
        "[--convention auto|mixamo|ue5|generic]",
        "```",
        "",
        "## Mounting a creature in any MuJoCo scene",
        "",
        "```xml",
        '<mujoco model="my game">',
        '  <compiler angle="radian" autolimits="true"/>   <!-- required: it wins over the included file -->',
        '  <include file="../../PoPunkouterSoftware/docs/unite/creatures/go2/creature.xml"/>',
        "  <worldbody>",
        '    <geom name="floor" type="plane" size="0 0 0.05"/>   <!-- required: creatures assume a "floor" -->',
        "  </worldbody>",
        "</mujoco>",
        "```",
        "",
        "Rules that make a creature portable (all verified by `tools/check_creatures.py`):",
        "",
        "- The host sets `compiler angle=\"radian\" autolimits=\"true\"`. An included file's `<compiler>` is",
        "  **ignored**, so a creature authored in degrees would silently corrupt inside a radian host.",
        "- The host provides `<geom name=\"floor\">`; creatures strip their own floor, lights and textures.",
        "- MuJoCo's `<include>` resolves mesh paths against the *including* file's directory and drops",
        "  `meshdir`, which is why every mesh is referenced as `meshes/<basename>` with no meshdir.",
        "- Unity cannot read `<include>` at all; give it `creature.xml` directly (it is already flat).",
        "- URLab drops the included `<option>` block; reapply `contract.json` -> `physics.option` at bind time.",
        "",
        "## Per-archetype agent interfaces (UNITE v3)",
        "",
        "Each creature uses its archetype's role socket (`humanoid`: 131/28, `quadruped`: 67/12, `worm`: 67/12, "
        "`arachnid`: 115/24, `free`: native DoF; declared in `contract.roles.archetype`). `tools/role_obs.py` is "
        "the reference builder and writes `golden_role_obs.npz` beside each contract: 100 random states with the "
        "inputs and the expected vector. `tools/role_env.py` steps any creature through its contract interface.",
        "",
        "Each runtime reimplements the builder and proves itself against the golden — the C++ twin, the",
        "web twin, a Unity plugin. Two independent implementations agreeing to 1e-5 is evidence; one",
        "library called from two places is not.",
        "",
        "```powershell",
        "python tools/role_obs.py --verify     # every creature reproduces its golden",
        "python tools/role_env.py --smoke      # step all six through one interface",
        "```",
    ]
    return "\n".join(lines) + "\n"


def page_text(contracts):
    """The _CODEMATT root comparison page: one row per creature, straight from its contract.json.

    Sensors are not in the contract; they are counted by compiling the vendored creature.xml, which is
    always present, so the page can be produced while a source repo is missing (--page-only).
    """
    import mujoco

    rows = []
    for cid in sorted(contracts):
        c = contracts[cid]
        src = c["generated"]["source"]
        m = mujoco.MjModel.from_xml_path(str(L.CREATURES / cid / "creature.xml"))
        hw = "yes" if "hardware" in c else "no"
        h = c["hashes"]["interface_sha256"]
        cells = [
            f"{html.escape(src.split('/')[0])}<br><code>{html.escape(src)}</code>",
            f"<b>{html.escape(cid)}</b> <span class=k>{html.escape(c['kind'])}</span>",
            str(len(c["morphology"]["joints"])),
            str(len(c["morphology"]["actuators"])),
            str(int(m.nsensor)),
            f"{sum(c['roles']['mask'])}/{len(c['roles']['canonical_order'])}",
            f"{c['observation']['n_obs']}/{c['action']['n_action']}",
            f"<span class={'hw' if hw == 'yes' else 'k'}>{hw}</span>",
            f"<code>{h}</code>",
        ]
        rows.append("    <tr>" + "".join(f"<td>{x}</td>" for x in cells) + "</tr>")
    n_iface = len({c["hashes"]["interface_sha256"] for c in contracts.values()})
    verdict = "one interface" if n_iface == 1 else f"{n_iface} DIFFERENT interfaces"
    body = "\n".join(rows)
    return f"""<!doctype html>
<!-- GENERATED by PoPunkouterSoftware/docs/unite/tools/build_creatures.py from creatures/*/contract.json.
     Do not edit: rerun the builder (or `unite.py build --page-only`). -->
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="color-scheme" content="light dark">
<title>UNITE creatures</title>
<style>
  :root {{ --bg:#fff; --fg:#1b1f24; --mut:#57606a; --line:#d0d7de; --head:#f6f8fa; --ok:#1a7f37; }}
  @media (prefers-color-scheme: dark) {{
    :root {{ --bg:#0d1117; --fg:#e6edf3; --mut:#8d96a0; --line:#30363d; --head:#161b22; --ok:#3fb950; }}
  }}
  body {{ margin:0; padding:16px; background:var(--bg); color:var(--fg);
         font:14px/1.45 system-ui,-apple-system,"Segoe UI",sans-serif; }}
  h1 {{ font-size:20px; margin:0 0 4px; }}
  p {{ color:var(--mut); margin:4px 0 12px; }}
  .wrap {{ overflow-x:auto; }}
  table {{ border-collapse:collapse; min-width:100%; }}
  th, td {{ border:1px solid var(--line); padding:6px 8px; text-align:left; vertical-align:top; }}
  th {{ background:var(--head); }}
  td:nth-child(n+3):nth-child(-n+7) {{ text-align:right; font-variant-numeric:tabular-nums; }}
  code {{ font:12px ui-monospace,Consolas,monospace; word-break:break-all; }}
  .k {{ color:var(--mut); }}
  .hw {{ color:var(--ok); font-weight:600; }}
</style>
</head>
<body>
<h1>UNITE creatures</h1>
<p>Generated, do not edit. From <code>PoPunkouterSoftware/docs/unite/creatures/*/contract.json</code>
  ({len(contracts)} creatures, {verdict}). Sensors are counted from each vendored <code>creature.xml</code>.</p>
<div class=wrap>
<table>
  <thead><tr><th>game / source</th><th>creature</th><th>joints</th><th>actuators</th><th>sensors</th>
    <th>roles mapped</th><th>n_obs/n_action</th><th>hardware</th><th>interface_sha256</th></tr></thead>
  <tbody>
{body}
  </tbody>
</table>
</div>
</body>
</html>
"""


def _disk_contracts():
    return {p.parent.name: json.loads(p.read_text(encoding="utf-8"))
            for p in sorted(L.CREATURES.glob("*/contract.json"))}


def _same_text(path, text):
    return path.exists() and path.read_text(encoding="utf-8") == text


def _generated_files(spec):
    files = ["creature.xml", "scene.xml", "role_map.json", "contract.json"]
    return files + (["hardware.json"] if spec.get("hardware_yaml") else [])


def _summary(c):
    return (f"joints={len(c['morphology']['joints']):2d} "
            f"roles={sum(c['roles']['mask']):2d}/{len(c['roles']['canonical_order'])} "
            f"n_obs={c['observation']['n_obs']} n_action={c['action']['n_action']}")


def check(ids):
    """Read-only: build into a temp dir and diff. 0 OK, 1 STALE/FAIL, 2 source drift only."""
    stale = failed = drift = False
    unpinned = []
    with tempfile.TemporaryDirectory() as tmp:
        for cid in ids:
            spec, cdir = REGISTRY[cid], L.CREATURES / cid
            disk = json.loads((cdir / "contract.json").read_text(encoding="utf-8"))
            d = _source_drift(spec, disk)
            if d:
                drift = True
                print(f"DRIFT {cid}: source {d[0]} ({d[1]})")
                errs = _vendored_errors(cid, spec, cdir, disk)
                for e in errs:
                    print(f"       {e}")
                verdict = "DISAGREE with" if errs else "match"
                print(f"{'FAIL ' if errs else 'OK   '} {cid:20s} vendored creature.xml/role_map.json {verdict} "
                      f"contract.json")
                failed |= bool(errs)
                continue
            c = build_one(cid, spec, Path(tmp))
            bad = [f for f in _generated_files(spec)
                   if not (cdir / f).exists()
                   or not _same(f, (cdir / f).read_text(encoding="utf-8"),
                                (Path(tmp) / cid / f).read_text(encoding="utf-8"))]
            if "source_sha256" not in disk.get("generated", {}):
                unpinned.append(cid)
            if bad:
                stale = True
                print(f"STALE {cid}: {', '.join(bad)}")
            else:
                print(f"OK    {cid:20s} {_summary(c)}")

    allc = _disk_contracts()
    if not _same_text(L.CREATURES / "INDEX.md", index_text(allc)):
        stale = True
        print("STALE creatures/INDEX.md")
    if not _same_text(PAGE, page_text(allc)):
        stale = True
        print(f"STALE {PAGE} (refresh it with --page-only)")
    if unpinned:
        print(f"note: {', '.join(unpinned)} predate generated.source_sha256; the next normal build records it")
    if stale or failed:
        print("STALE" if stale else "FAILED")
        return 1
    print("DRIFT" if drift else "OK")
    return 2 if drift else 0


def write_page(contracts):
    PAGE.write_text(page_text(contracts), encoding="utf-8", newline="\n")
    print(f"wrote {PAGE} ({len(contracts)} creatures)")


def main(argv=None):
    ap = argparse.ArgumentParser()
    ap.add_argument("only", nargs="*", help="creature ids (default: all)")
    ap.add_argument("--check", action="store_true",
                    help="read-only: build into a temp dir and diff; 0 OK, 1 STALE/FAIL, 2 source drift only")
    ap.add_argument("--page-only", action="store_true",
                    help=f"only write {PAGE.name} from the existing contracts (with --check: only compare it)")
    a = ap.parse_args(argv)

    for cid in imported_ids():
        REGISTRY[cid] = import_spec(cid)
    ids = a.only or sorted(REGISTRY)
    for cid in ids:
        if cid not in REGISTRY:
            raise SystemExit(f"unknown creature {cid}; known: {sorted(REGISTRY)}")

    if a.page_only:
        if a.check:
            ok = _same_text(PAGE, page_text(_disk_contracts()))
            print("OK" if ok else f"STALE {PAGE}")
            return 0 if ok else 1
        write_page(_disk_contracts())
        return 0
    if a.check:
        return check(ids)

    drift = False
    for cid in ids:
        spec, cdir = REGISTRY[cid], L.CREATURES / cid
        before = {f: (cdir / f).read_text(encoding="utf-8") if (cdir / f).exists() else None
                  for f in _generated_files(spec)}
        d = _source_drift(spec, json.loads(before["contract.json"]) if before["contract.json"] else {})
        if d and d[0] == "missing":
            drift = True
            print(f"DRIFT {cid}: source missing ({d[1]}); kept the vendored files")
            continue
        c = build_one(cid, spec, L.CREATURES)
        for f, old in before.items():
            if old is None or not _same(f, old, (cdir / f).read_text(encoding="utf-8")):
                print(f"  wrote  {cid}/{f}")
        print(f"{cid:20s} {_summary(c)}")

    # index and page cover every creature on disk, not just the ones rebuilt
    allc = _disk_contracts()
    (L.CREATURES / "INDEX.md").write_text(index_text(allc), encoding="utf-8", newline="\n")
    print(f"wrote creatures/INDEX.md ({len(allc)} creatures)")
    write_page(allc)
    print("DRIFT" if drift else "OK")
    return 2 if drift else 0


def _comparable(contract, keep_source_sha):
    """generated.written_at never counts; generated.source_sha256 only once the disk copy records it."""
    c = json.loads(json.dumps(contract))
    g = c.get("generated", {})
    g.pop("written_at", None)
    if not keep_source_sha:
        g.pop("source_sha256", None)
    return c


def _same(fname, old, new):
    if fname == "contract.json":
        old, new = json.loads(old), json.loads(new)
        pinned = "source_sha256" in old.get("generated", {})
        return _comparable(old, pinned) == _comparable(new, pinned)
    return old == new


if __name__ == "__main__":
    sys.exit(main())
