# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.2.0",
#   "numpy==2.5.5",
# ]
# ///
"""Prove that every creature in PoPunkouterSoftware/unite/creatures is actually portable.

    python tools/check_creatures.py

For each creature:
  1. creature.xml compiles on its own.
  2. It compiles when included by a host scene living in a DIFFERENT directory, using only the
     documented mount snippet. This is the property the library exists for.
  3. The joint table (name, axis, range) from (1) and (2) is identical. Catches the two silent
     corruptions MuJoCo's <include> allows: a dropped <compiler> (units) and a dropped meshdir (assets).
  4. Split fidelity: the creature's joints, axes, ranges and body masses match the ORIGINAL source
     model, so the scene/creature split changed no physics.
  5. The contract agrees with the model: mask matches the mapped roles, slot offsets are contiguous,
     n_obs sums correctly, hashes are well formed and equal the hashes of the contract's own blocks.
"""

import json
import sys
import tempfile
import time
from pathlib import Path

import mujoco
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import build_skin as SK  # noqa: E402
import pocontract_lib as L  # noqa: E402
from build_creatures import REGISTRY  # noqa: E402

WARP_NCONMAX_PER_WORLD = 64
MAX_MASS_RATIO_WARN = 500.0
MAX_MASS_RATIO_FAIL = 2000.0
MAX_SPAWN_PENETRATION_M = 0.05
LINT_ROLLOUT_STEPS = 100
FATAL_MJ_WARNINGS = (
    mujoco.mjtWarning.mjWARN_INERTIA,
    mujoco.mjtWarning.mjWARN_CONTACTFULL,
    mujoco.mjtWarning.mjWARN_CNSTRFULL,
    mujoco.mjtWarning.mjWARN_BADQPOS,
    mujoco.mjtWarning.mjWARN_BADQVEL,
    mujoco.mjtWarning.mjWARN_BADQACC,
)

MOUNT = """<mujoco model="host">
  <compiler angle="radian" autolimits="true"/>
  <include file="{rel}"/>
  <worldbody>
    <geom name="floor" type="plane" size="0 0 0.05"/>
  </worldbody>
</mujoco>
"""


def joint_table(m, root_body):
    """name -> (axis, range) for hinge/slide joints in the creature subtree."""
    T = mujoco.mjtObj
    root = mujoco.mj_name2id(m, T.mjOBJ_BODY, root_body)
    out = {}
    for j in range(m.njnt):
        name = mujoco.mj_id2name(m, T.mjOBJ_JOINT, j)
        if not name:
            continue
        if int(m.body_rootid[int(m.jnt_bodyid[j])]) != root:
            continue
        out[name] = (
            tuple(round(float(x), 9) for x in m.jnt_axis[j]),
            tuple(round(float(x), 9) for x in m.jnt_range[j]),
        )
    return out


def mass_table(m, root_body):
    T = mujoco.mjtObj
    root = mujoco.mj_name2id(m, T.mjOBJ_BODY, root_body)
    return {
        mujoco.mj_id2name(m, T.mjOBJ_BODY, b): round(float(m.body_mass[b]), 6)
        for b in range(1, m.nbody)
        if int(m.body_rootid[b]) == root or b == root
    }


def check(cid, spec):
    errs = []
    cdir = L.CREATURES / cid
    creature = cdir / "creature.xml"
    contract = json.loads((cdir / "contract.json").read_text(encoding="utf-8"))
    root_body = contract["morphology"]["root_body"]

    standalone = mujoco.MjModel.from_xml_path(str(creature))
    scene = mujoco.MjModel.from_xml_path(str(cdir / "scene.xml"))
    if scene.nu != standalone.nu:
        errs.append(f"scene has {scene.nu} actuators, creature has {standalone.nu}")

    # 2 + 3: foreign-directory include
    with tempfile.TemporaryDirectory() as tmp:
        host = Path(tmp) / "host.xml"
        rel = Path(creature).as_posix()
        host.write_text(MOUNT.format(rel=rel), encoding="utf-8")
        try:
            foreign = mujoco.MjModel.from_xml_path(str(host))
        except Exception as e:
            errs.append(f"foreign include FAILED: {e}")
            foreign = None
        if foreign is not None:
            a = joint_table(standalone, root_body)
            b = joint_table(foreign, root_body)
            if a != b:
                diff = sorted(set(a) ^ set(b)) or [k for k in a if a[k] != b.get(k)]
                errs.append(f"joint table differs when included from another directory: {diff[:6]}")
            if foreign.nmesh != standalone.nmesh:
                errs.append(f"meshes lost on include: {standalone.nmesh} -> {foreign.nmesh}")

    # 4: split fidelity against the original source
    src = Path(spec["source"])
    if src.exists():
        try:
            orig = mujoco.MjModel.from_xml_path(str(src))
            a = joint_table(standalone, root_body)
            b = joint_table(orig, root_body)
            missing = set(b) - set(a)
            if missing:
                errs.append(f"joints lost in the split: {sorted(missing)[:6]}")
            changed = [k for k in a if k in b and a[k] != b[k]]
            if changed:
                errs.append(f"joint axis/range changed in the split: {changed[:4]}")
            ma, mb = mass_table(standalone, root_body), mass_table(orig, root_body)
            # a declared correction (spec mass_target_kg, with its mass_source) scales every body by ONE factor;
            # anything else that moves a mass is still a split error
            target = spec.get("mass_target_kg")
            factor = float(target) / sum(mb.values()) if target else 1.0
            mchanged = [k for k in ma if k in mb and abs(ma[k] - mb[k] * factor) > 1e-5]
            if mchanged:
                errs.append(f"body mass changed in the split: {mchanged[:4]}")
            if target and abs(sum(ma.values()) - float(target)) > 1e-4:
                errs.append(f"total mass {sum(ma.values()):.6f} != declared mass_target_kg {target}")
            if target and not spec.get("mass_source"):
                errs.append("mass_target_kg without a mass_source")
        except Exception as e:
            errs.append(f"could not compile the source for comparison: {e}")

    # 5: contract invariants
    roles, mask = contract["roles"]["canonical_order"], contract["roles"]["mask"]
    if len(mask) != len(roles):
        errs.append("mask length != role count")
    mapped = {j["role"] for j in contract["morphology"]["joints"] if j.get("role")}
    if mapped - set(roles):
        errs.append(f"non-canonical roles: {sorted(mapped - set(roles))}")
    if mask != [1 if r in mapped else 0 for r in roles]:
        errs.append("mask disagrees with the roles present")
    at = 0
    for s in contract["observation"]["slots"]:
        if s["start"] != at:
            errs.append(f"slot {s['name']} starts at {s['start']}, expected {at}")
        at += s["size"]
    if at != contract["observation"]["n_obs"]:
        errs.append(f"slots sum to {at}, n_obs is {contract['observation']['n_obs']}")
    if contract["action"]["n_action"] != len(roles):
        errs.append("n_action != role count")
    for k in ("morphology_sha256", "interface_sha256", "physics_sha256"):
        if len(contract["hashes"][k]) != 64:
            errs.append(f"{k} malformed")
    # the stored hashes are the hashes of the stored blocks: a hand-edited contract.json is caught here (no MuJoCo, no
    # source MJCF needed)
    for k, want in L.recompute_hashes(contract).items():
        if contract["hashes"].get(k) != want:
            have = str(contract["hashes"].get(k))
            errs.append(f"{k} is {have[:16]}..., the contract's own blocks hash to {want[:16]}...")

    # Earth and timing: the two things an ONNX trained for a real robot depends on most.
    g = contract["physics"]["option"]["gravity"]
    if [round(x, 6) for x in g] != [0.0, 0.0, -9.81]:
        errs.append(f"gravity is {g}, not Earth's [0, 0, -9.81]")
    ph = contract["physics"]
    if abs(ph["timestep"] * ph["decimation"] - ph["control_dt"]) > 1e-9:
        errs.append(f"timestep*decimation ({ph['timestep'] * ph['decimation']}) != control_dt ({ph['control_dt']})")
    rate = 1.0 / ph["control_dt"]
    if abs(rate - round(rate)) > 1e-6:
        errs.append(f"control rate {rate} Hz is not an integer")
    if ph["timestep"] > 0.01:
        errs.append(f"timestep {ph['timestep']} s is coarser than 100 Hz, unstable for contact")

    if "hardware" in contract:
        slots = contract["hardware"]["motor_slot"]
        for j in contract["morphology"]["joints"]:
            if j["name"] not in slots:
                errs.append(f"hardware creature: joint {j['name']} has no motor slot")

    # R47: the rig + skinned mesh (skin.glb) matches this physics (code-made primitive creatures have no skin)
    if not L.is_primitive(cid):
        errs += [f"skin: {e}" for e in SK.check(cid)]
    return errs, standalone, mapped, len(contract["roles"]["canonical_order"])


def lint_mjcf(cid: str, *, strict: bool = False, bench: bool = False) -> tuple[list[str], list[str], dict]:
    """MuJoCo-Menagerie / Warp-4.x MJCF lint rules (Item #17).

    Returns (errors, warnings, stats).
    Checks:
      1. Non-zero rotor armature on actuated hinge/slide DOFs.
      2. Body mass conditioning (min/max non-world body mass ratio).
      3. Collision geom simplicity (primitive vs mesh colliders) & Warp NCONMAX_PER_WORLD budget.
      4. Initial spawn self-penetration & 100-step random-action stability (zero NaN/Inf, zero fatal solver warnings).
    """
    cdir = L.CREATURES / cid
    scene_xml = cdir / "scene.xml"
    m = mujoco.MjModel.from_xml_path(str(scene_xml if scene_xml.is_file() else cdir / "creature.xml"))
    d = mujoco.MjData(m)
    errs: list[str] = []
    warns: list[str] = []

    # 1. Actuated DOF armature
    zero_armature: list[str] = []
    for ai in range(m.nu):
        jid = int(m.actuator_trnid[ai, 0])
        if jid < 0 or jid >= m.njnt:
            continue
        if int(m.jnt_type[jid]) not in (mujoco.mjtJoint.mjJNT_HINGE, mujoco.mjtJoint.mjJNT_SLIDE):
            continue
        dof = int(m.jnt_dofadr[jid])
        if float(m.dof_armature[dof]) <= 0.0:
            zero_armature.append(mujoco.mj_id2name(m, mujoco.mjtObj.mjOBJ_JOINT, jid) or f"jnt_{jid}")
    if zero_armature:
        msg = f"lint[armature]: {len(zero_armature)} actuated joint(s) have armature=0 ({zero_armature[:4]})"
        (errs if strict else warns).append(msg)

    # 2. Body mass ratio conditioning
    masses = [float(m.body_mass[b]) for b in range(1, m.nbody) if float(m.body_mass[b]) > 0.0]
    mass_ratio = (max(masses) / min(masses)) if len(masses) >= 2 else 1.0
    if mass_ratio > MAX_MASS_RATIO_FAIL:
        errs.append(f"lint[mass_ratio]: max/min body mass ratio {mass_ratio:.1f}x > {MAX_MASS_RATIO_FAIL:.0f}x")
    elif mass_ratio > MAX_MASS_RATIO_WARN:
        msg = f"lint[mass_ratio]: max/min body mass ratio {mass_ratio:.1f}x > {MAX_MASS_RATIO_WARN:.0f}x"
        (errs if strict else warns).append(msg)

    # 3. Collision geom simplicity (primitives vs raw STL/OBJ meshes)
    coll_mesh = 0
    coll_prim = 0
    for g in range(m.ngeom):
        if int(m.geom_contype[g]) == 0 and int(m.geom_conaffinity[g]) == 0:
            continue
        if int(m.geom_type[g]) == int(mujoco.mjtGeom.mjGEOM_MESH):
            coll_mesh += 1
        else:
            coll_prim += 1
    if coll_mesh > 0:
        msg = f"lint[collision]: {coll_mesh} active mesh collider(s) (prefer capsules/boxes for Warp broadphase)"
        (errs if strict else warns).append(msg)

    # 4. Spawn penetration & 100-step random-action stability rollout
    mujoco.mj_resetData(m, d)
    if m.nkey > 0:
        mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)
    spawn_contacts = int(d.ncon)
    min_dist = min((float(d.contact[i].dist) for i in range(spawn_contacts)), default=0.0)
    if min_dist < -MAX_SPAWN_PENETRATION_M:
        pen_mm, max_mm = min_dist * 1000, MAX_SPAWN_PENETRATION_M * 1000
        msg = f"lint[spawn]: initial spawn penetration {pen_mm:.1f} mm exceeds {max_mm:.0f} mm"
        (errs if strict else warns).append(msg)

    rng = np.random.default_rng(0)
    ctrl_lo = np.where(m.actuator_ctrllimited.astype(bool), m.actuator_ctrlrange[:, 0], -1.0) if m.nu else np.zeros(0)
    ctrl_hi = np.where(m.actuator_ctrllimited.astype(bool), m.actuator_ctrlrange[:, 1], 1.0) if m.nu else np.zeros(0)
    peak_contacts = spawn_contacts
    t0 = time.perf_counter()
    for _ in range(LINT_ROLLOUT_STEPS):
        if m.nu:
            d.ctrl[:] = rng.uniform(ctrl_lo, ctrl_hi)
        mujoco.mj_step(m, d)
        peak_contacts = max(peak_contacts, int(d.ncon))
        if not (np.isfinite(d.qpos).all() and np.isfinite(d.qvel).all()):
            errs.append("lint[stability]: non-finite qpos/qvel under random bounded actions")
            break
    elapsed = max(1e-6, time.perf_counter() - t0)

    if peak_contacts > WARP_NCONMAX_PER_WORLD:
        msg = f"lint[contacts]: peak contacts {peak_contacts} > WARP_NCONMAX_PER_WORLD ({WARP_NCONMAX_PER_WORLD})"
        (errs if strict else warns).append(msg)

    for w in FATAL_MJ_WARNINGS:
        cnt = int(d.warning[int(w)].number)
        if cnt > 0:
            errs.append(f"lint[solver]: MuJoCo warning {w.name} triggered {cnt} time(s) under random actions")

    stats = {
        "mass_ratio": round(mass_ratio, 1),
        "coll_prim": coll_prim,
        "coll_mesh": coll_mesh,
        "spawn_contacts": spawn_contacts,
        "peak_contacts": peak_contacts,
        "cpu_sps": round(LINT_ROLLOUT_STEPS / elapsed, 0) if bench else None,
    }
    return errs, warns, stats


def main(argv=None):
    args = argv if argv is not None else sys.argv[1:]
    do_lint = "--lint" in args or "--lint-strict" in args
    lint_strict = "--lint-strict" in args
    do_bench = "--bench" in args
    wanted = [a for a in args if not a.startswith("-")]
    ids = wanted or sorted(REGISTRY)
    failed = 0
    for cid in ids:
        if cid not in REGISTRY:
            print(f"FAIL {cid:20s} unknown creature")
            failed += 1
            continue
        spec = REGISTRY[cid]
        errs, m, mapped, n_roles = check(cid, spec)
        warns = []
        lint_suffix = ""
        if do_lint or do_bench:
            l_errs, l_warns, st = lint_mjcf(cid, strict=lint_strict, bench=do_bench)
            errs.extend(l_errs)
            warns.extend(l_warns)
            lint_suffix = (
                f" coll={st['coll_prim']}p/{st['coll_mesh']}m"
                f" con={st['peak_contacts']:2d} mr={st['mass_ratio']:5.1f}x"
            )
            if do_bench and st["cpu_sps"] is not None:
                lint_suffix += f" {st['cpu_sps']:.0f}sps"
        tag = "OK  " if not errs else "FAIL"
        print(
            f"{tag} {cid:20s} joints={m.njnt:2d} nu={m.nu:2d} mesh={m.nmesh:3d} "
            f"roles={len(mapped):2d}/{n_roles}{lint_suffix}"
        )
        for e in errs:
            print(f"       ERR  {e}")
        for w in warns:
            print(f"       WARN {w}")
        failed += bool(errs)
    print("FAILED" if failed else "OK")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
