"""Shared UNITE contract logic. Used by emit_contract.py, build_creatures.py and check_creatures.py.

The one canonical role order (the humanoid's, for the Unitree R1), the auto-mapper from a joint name onto it, and
the contract builder. No creature-specific knowledge lives here except the naming heuristics, which are
overridable per creature in its role_map.json.
"""

import hashlib
import json
import re
from datetime import datetime, timezone
from pathlib import Path

TOOL_VERSION = "4.0.0"

# UNITE contract version (RULES.md R46). The MAJOR is the integer `contract_version` written into every contract.json,
# lock, generated runtime and sidecar: brains, apps and locks work together only within one major. The MINOR records
# compatible changes (same interface, same hashes) and is never written into a contract. History: CHANGELOG.md.
CONTRACT_MAJOR = 4
CONTRACT_MINOR = 0  # v4.0 (2026-12-11): one fingerprint recipe, hashes cover exactly what a brain depends on, slimmer contract, sidecar scope  # noqa: E501
CONTRACT_VERSION_LABEL = f"v{CONTRACT_MAJOR}.{CONTRACT_MINOR}"

UNITE = Path(__file__).resolve().parent.parent
CREATURES = UNITE / "creatures"

# Per-archetype canonical role orders. Reordering an archetype's list is a major version bump.
ARCHETYPE_ROLES = {
    "humanoid": [
        "hip_pitch_l",
        "hip_roll_l",
        "hip_yaw_l",
        "knee_l",
        "ankle_pitch_l",
        "ankle_roll_l",
        "toe_l",
        "hip_pitch_r",
        "hip_roll_r",
        "hip_yaw_r",
        "knee_r",
        "ankle_pitch_r",
        "ankle_roll_r",
        "toe_r",
        "waist_roll",
        "waist_yaw",
        "shoulder_pitch_l",
        "shoulder_roll_l",
        "shoulder_yaw_l",
        "elbow_l",
        "wrist_l",
        "shoulder_pitch_r",
        "shoulder_roll_r",
        "shoulder_yaw_r",
        "elbow_r",
        "wrist_r",
        "head_pitch",
        "head_yaw",
    ],
    "quadruped": [
        "fl_hip",
        "fl_thigh",
        "fl_calf",
        "fr_hip",
        "fr_thigh",
        "fr_calf",
        "rl_hip",
        "rl_thigh",
        "rl_calf",
        "rr_hip",
        "rr_thigh",
        "rr_calf",
    ],
    "arachnid": [
        f"{side}{leg}_{part}" for side in ("l", "r") for leg in (1, 2, 3, 4) for part in ("coxa", "femur", "tibia")
    ],
    "worm": [f"seg{i}_{axis}" for i in range(1, 7) for axis in ("pitch", "yaw")],
}

ARCHETYPE = "humanoid"
CANONICAL_ROLES = ARCHETYPE_ROLES["humanoid"]
N_ROLES = len(CANONICAL_ROLES)


def is_primitive(cid: str) -> bool:
    """True for a creature made from code by tools/unite_primitive.py (import.json "primitive": true): MuJoCo shapes
    only, so it has no rig + skinned mesh and its missing skin.glb is intended (RULES.md R47)."""
    meta = CREATURES / cid / "import" / "import.json"
    try:
        return bool(json.loads(meta.read_text(encoding="utf-8")).get("primitive"))
    except (OSError, json.JSONDecodeError):
        return False


def archetype_for(kind: str) -> str:
    """The contract's archetype for a kind (humanoid, quadruped, arachnid, worm, or free)."""
    return kind if kind in ARCHETYPE_ROLES else "free"


def canonical_roles_for(kind: str, joint_names=None) -> list[str]:
    arch = archetype_for(kind)
    if arch in ARCHETYPE_ROLES:
        return list(ARCHETYPE_ROLES[arch])
    names = list(joint_names or [])
    return [f"joint_{i}" for i in range(len(names))]


def locomotion_block(kind: str, body_mass_kg: float, body_scale_m: float) -> dict:
    """The contract's locomotion block: what the trainer needs to know about the body besides its joints."""
    if kind == "worm":
        return {
            "profile": "limbless_crawler",
            "default_skill": "crawl",
            "body_mass_kg": round(float(body_mass_kg), 6),
            "body_scale_m": round(float(body_scale_m), 6),
        }
    return {
        "default_skill": "stand",
        "body_mass_kg": round(float(body_mass_kg), 6),
        "body_scale_m": round(float(body_scale_m), 6),
    }


def resolve_locomotion(contract: dict | None, env_def: dict) -> dict:
    """Termination (from the envelope) and body size (from the contract), in one place.

    Used by unite_train.py, unite_warp_env.py, unite_eval.py, unite_posture.py, check_training.py and
    unite_gallery.py, so the CPU trainer, the GPU trainer, the evaluator, the card validator and the browser viewer
    always agree.
    """
    loco = (contract or {}).get("locomotion") or {}
    body_scale_m = float(loco.get("body_scale_m") or 0.7)
    if loco.get("profile") == "limbless_crawler":
        term = {"fall_height_frac": 0.0, "fall_upright_min": 0.0, "timeout_is_truncation": True}
    else:
        term = dict(env_def["env"]["termination"])
    return {
        "termination": term,
        "body_mass_kg": float(loco.get("body_mass_kg") or 29.0),
        "body_scale_m": body_scale_m,
        # 1.0 for humanoid-scale bodies (>= 0.5 m), scaled down to [0.15, 1.0] for smaller bodies (worms/spiders).
        "size_scale": min(1.0, max(0.15, body_scale_m / 0.5)),
    }


OPT_SCALARS = [
    "timestep",
    "impratio",
    "tolerance",
    "ls_tolerance",
    "noslip_tolerance",
    "ccd_tolerance",
    "density",
    "viscosity",
    "o_margin",
    "integrator",
    "cone",
    "jacobian",
    "solver",
    "iterations",
    "ls_iterations",
    "noslip_iterations",
    "ccd_iterations",
    "disableflags",
    "enableflags",
    "sdf_initpoints",
    "sdf_iterations",
]
OPT_VECTORS = ["gravity", "wind", "magnetic", "o_solref", "o_solimp", "o_friction"]

# ---------------------------------------------------------------- naming -> role

SIDE_PREFIX = {"left": "l", "right": "r", "fl": "l", "fr": "r", "rl": "l", "rr": "r"}
SIDE_SUFFIX = {"_l": "l", "_r": "r"}

# ordered: first match wins, so put the specific patterns before the generic ones.
# Matched against a space-normalised lower-case name ("left_hip_pitch_joint" -> "left hip pitch joint"),
# because "_" is a word character and would defeat \b boundaries.
ROLE_PATTERNS = [
    (r"\bhip\s*pitch|\bhip\s*flex", "hip_pitch"),
    (r"\bhip\s*(?:roll|abd\w*)", "hip_roll"),
    (r"\bhip\s*(?:yaw|rot\w*)", "hip_yaw"),
    (r"\bknee\b", "knee"),
    (r"ankle\s*pitch", "ankle_pitch"),
    (r"ankle\s*roll", "ankle_roll"),
    (r"\btoe\b|\bball\b", "toe"),
    (r"waist\s*roll|lumbar\s*lat", "waist_roll"),
    (r"waist\s*yaw|lumbar\s*twist|torso\s*yaw", "waist_yaw"),
    (r"shoulder\s*pitch", "shoulder_pitch"),
    (r"shoulder\s*(?:roll|abd\w*)", "shoulder_roll"),
    (r"shoulder\s*(?:yaw|rot\w*)", "shoulder_yaw"),
    (r"\belbow\b", "elbow"),
    (r"\bwrist\b|\bhand\b", "wrist"),
    (r"head\s*pitch|neck\s*pitch", "head_pitch"),
    (r"head\s*yaw|neck\s*yaw", "head_yaw"),
]

# Quadruped native socket: (leg_prefix, joint_keyword) -> quadruped role
QUAD_NATIVE = {
    ("fl", "hip"): "fl_hip",
    ("fl", "thigh"): "fl_thigh",
    ("fl", "calf"): "fl_calf",
    ("fr", "hip"): "fr_hip",
    ("fr", "thigh"): "fr_thigh",
    ("fr", "calf"): "fr_calf",
    ("rl", "hip"): "rl_hip",
    ("rl", "thigh"): "rl_thigh",
    ("rl", "calf"): "rl_calf",
    ("rr", "hip"): "rr_hip",
    ("rr", "thigh"): "rr_thigh",
    ("rr", "calf"): "rr_calf",
    ("l", "hip"): "fl_hip",
    ("l", "thigh"): "fl_thigh",
    ("l", "calf"): "fl_calf",
    ("r", "hip"): "fr_hip",
    ("r", "thigh"): "fr_thigh",
    ("r", "calf"): "fr_calf",
    ("lr", "hip"): "rl_hip",
    ("lr", "thigh"): "rl_thigh",
    ("lr", "calf"): "rl_calf",
}


def _side(name):
    n = name.lower()
    for prefix, side in SIDE_PREFIX.items():
        if n.startswith(prefix + "_") or n.startswith(prefix):
            # avoid matching "rl" inside a word: require the prefix to be the first token
            head = re.split(r"[_-]", n)[0]
            if head in SIDE_PREFIX:
                return side
    for suffix, side in SIDE_SUFFIX.items():
        if n.endswith(suffix):
            return side
    return None


def auto_role(joint_name, kind="humanoid"):
    """Best-effort mapping from a joint name to a canonical role. None when unsure."""
    n = re.sub(r"_joint$", "", joint_name.lower())
    flat = n.replace("_", " ")
    side = _side(n)

    if kind == "quadruped":
        head = re.split(r"[_-]", n)[0]
        for kw in ("hip", "thigh", "calf"):
            if re.search(rf"\b{kw}\b", flat):
                return QUAD_NATIVE.get((head, kw))
        return None

    if kind == "worm":
        m = re.match(r"seg(\d+)[_-]?(pitch|yaw)", n)
        if m:
            cand = f"seg{m.group(1)}_{m.group(2)}"
            return cand if cand in ARCHETYPE_ROLES["worm"] else None
        return None

    if kind == "arachnid":
        m = re.match(r"([lr][1-4])[_-]?(coxa|femur|tibia)", n)
        if m:
            cand = f"{m.group(1)}_{m.group(2)}"
            return cand if cand in ARCHETYPE_ROLES["arachnid"] else None
        return None

    if kind == "free":
        return None

    for pat, role in ROLE_PATTERNS:
        if re.search(pat, flat):
            if role in ("waist_roll", "waist_yaw", "head_pitch", "head_yaw"):
                return role
            return f"{role}_{side}" if side else role
    return None


def dedupe_roles(role_map):
    """One joint per role. The first joint (in model order) that claims a role keeps it; later
    claimants are held outside the brain instead of silently aliasing the same output."""
    seen, out = set(), {}
    for jn, role in role_map.items():
        if role is None or role in seen:
            out[jn] = None
        else:
            out[jn] = role
            seen.add(role)
    return out


# ---------------------------------------------------------------- mujoco introspection


def qpos_names(m):
    import mujoco

    out = []
    for j in range(m.njnt):
        name = mujoco.mj_id2name(m, mujoco.mjtObj.mjOBJ_JOINT, j) or "@" + mujoco.mj_id2name(
            m, mujoco.mjtObj.mjOBJ_BODY, int(m.jnt_bodyid[j])
        )
        n = {mujoco.mjtJoint.mjJNT_FREE: 7, mujoco.mjtJoint.mjJNT_BALL: 4}.get(mujoco.mjtJoint(int(m.jnt_type[j])), 1)
        out += [name] if n == 1 else [f"{name}[{k}]" for k in range(n)]
    return out


def option_of(m):
    return {
        "timestep": float(m.opt.timestep),
        "integrator": int(m.opt.integrator),
        "cone": int(m.opt.cone),
        "solver": int(m.opt.solver),
        "jacobian": int(m.opt.jacobian),
        "iterations": int(m.opt.iterations),
        "ls_iterations": int(m.opt.ls_iterations),
        "impratio": float(m.opt.impratio),
        "tolerance": float(m.opt.tolerance),
        "gravity": [float(x) for x in m.opt.gravity],
        "o_solref": [float(x) for x in m.opt.o_solref],
        "o_solimp": [float(x) for x in m.opt.o_solimp],
        "o_friction": [float(x) for x in m.opt.o_friction],
    }


def model_numbers(m, root_body):
    """Bodies, joints, actuators by name for the subtree under root_body."""
    import mujoco

    T = mujoco.mjtObj
    name = lambda t, i: mujoco.mj_id2name(m, t, i)  # noqa: E731
    root = mujoco.mj_name2id(m, T.mjOBJ_BODY, root_body)

    bodies = {}
    for b in range(1, m.nbody):
        parent = int(m.body_parentid[b])
        if int(m.body_rootid[b]) != root and b != root:
            continue
        bodies[name(T.mjOBJ_BODY, b)] = {
            "mass": float(m.body_mass[b]),
            "inertia": [float(x) for x in m.body_inertia[b]],
            "pos": [float(x) for x in m.body_pos[b]],
            "quat": [float(x) for x in m.body_quat[b]],
            "parent": name(T.mjOBJ_BODY, parent) or "world",
        }
    joints = {}
    for j in range(m.njnt):
        jn = name(T.mjOBJ_JOINT, j)
        if not jn:
            continue
        if int(m.body_rootid[int(m.jnt_bodyid[j])]) != root:
            continue
        joints[jn] = {
            "type": int(m.jnt_type[j]),
            "axis": [float(x) for x in m.jnt_axis[j]],
            "range": [float(x) for x in m.jnt_range[j]],
            "parent": name(T.mjOBJ_BODY, int(m.jnt_bodyid[j])),
            "qposadr": int(m.jnt_qposadr[j]),
            "damping": [float(x) for x in m.dof_damping[int(m.jnt_dofadr[j]) : int(m.jnt_dofadr[j]) + 1]],
        }
    actuators = {}
    for a in range(m.nu):
        an = name(T.mjOBJ_ACTUATOR, a)
        if not an:
            continue
        trn = int(m.actuator_trnid[a][0])
        jn = name(T.mjOBJ_JOINT, trn) or ""
        if int(m.body_rootid[int(m.jnt_bodyid[trn])]) != root:
            continue
        actuators[an] = {
            "joint": jn,
            "gainprm": [float(x) for x in m.actuator_gainprm[a]],
            "biasprm": [float(x) for x in m.actuator_biasprm[a]],
            "ctrlrange": [float(x) for x in m.actuator_ctrlrange[a]],
            "forcerange": [float(x) for x in m.actuator_forcerange[a]],
            "gear": [float(x) for x in m.actuator_gear[a]],
        }
    return bodies, joints, actuators


def observation_slots(n_roles: int | None = None):
    nr = N_ROLES if n_roles is None else int(n_roles)
    slots, at = [], 0
    for name, size, scale, frame, rule in [
        ("joint_pos_rel", nr, 1.0, "pelvis", "q - default, role order, 0 for masked roles"),
        ("joint_vel", nr, 0.1, "pelvis", "qd, role order, 0 for masked roles"),
        ("prev_action", nr, 1.0, "none", "raw policy output, role order, 0 after reset"),
        ("base_ang_vel", 3, 0.25, "pelvis", "free-joint angular velocity, used directly (already body frame)"),
        ("projected_gravity", 3, 1.0, "pelvis", "(0,0,-1) rotated into the pelvis frame"),
        ("velocity_commands", 3, 1.0, "heading", "vx, vy m/s and wz rad/s; ranges live in the policy sidecar"),
        ("gait_phase", 2, 1.0, "none", "[sin 2*pi*p, cos 2*pi*p]; both 0 while |command| < 0.1"),
        ("role_mask", nr, 1.0, "none", "1 where this creature has the role, 0 where padded"),
        ("morphology_desc", 8, 1.0, "none", "8 continuous normalized physical descriptors (replaces fixed one-hot)"),
    ]:
        slots.append({"name": name, "start": at, "size": size, "scale": scale, "frame": frame, "rule": rule})
        at += size
    return slots, at


def canonical(obj):
    return json.dumps(obj, sort_keys=True, separators=(",", ":"), ensure_ascii=False)


def sha(obj):
    return hashlib.sha256(canonical(obj).encode("utf-8")).hexdigest()


def without_notes(obj):
    """obj without any key that starts with '_' (comments and readme text), at every depth."""
    if isinstance(obj, dict):
        return {k: without_notes(v) for k, v in obj.items() if not str(k).startswith("_")}
    if isinstance(obj, list):
        return [without_notes(v) for v in obj]
    return obj


def fingerprint(obj) -> str:
    """THE fingerprint of a piece of UNITE data (v4): sha256 of its canonical JSON (sorted keys, compact separators,
    UTF-8) with every '_...' key left out. The contract's three hashes, the envelope, the eval rules, a posture
    skill and an app scene all use this one recipe, so editing a comment never invalidates a brain."""
    return sha(without_notes(obj))


# ---------------------------------------------------------------- the contract


def build_contract(
    *,
    cid,
    xml_path,
    role_map,
    kind,
    mujoco_version,
    root_body=None,
    decimation=None,
    hardware=None,
    notes="",
    source_label=None,
):
    """Compile xml_path with MuJoCo and emit a contract dict (contract_version CONTRACT_MAJOR).

    hardware: the robot's bus map (hardware.json), copied into the contract unhashed: wiring is not part of what a
    brain was trained on, so rewiring a motor slot never invalidates a brain.

    role_map: {joint_name: role or None}. Joints absent from the map are auto-mapped.
    """
    import mujoco

    m = mujoco.MjModel.from_xml_path(str(xml_path))
    T = mujoco.mjtObj

    if root_body is None:
        roots = [mujoco.mj_id2name(m, T.mjOBJ_BODY, b) for b in range(1, m.nbody) if int(m.body_parentid[b]) == 0]
        if len(roots) != 1:
            raise SystemExit(f"{cid}: expected one free root body, found {roots}; pass root_body explicitly")
        root_body = roots[0]

    bodies, mj_joints, mj_actuators = model_numbers(m, root_body)
    ctrl_by_joint = {v["joint"]: (k, v) for k, v in mj_actuators.items()}

    # The home pose defines each joint's `default`, which is the baseline of `joint_pos_rel` and the
    # target of every masked PD-hold. The scene keyframe is the training pose; qpos0 is the fallback.
    import numpy as np

    home = np.array(m.qpos0, dtype=np.float64)
    if m.nkey > 0:
        home = np.array(m.key_qpos[0], dtype=np.float64)

    archetype = archetype_for(kind)
    non_free_names = [jname for jname, jd in mj_joints.items() if jd["type"] != int(mujoco.mjtJoint.mjJNT_FREE)]
    canonical_order = canonical_roles_for(kind, non_free_names)
    n_roles = len(canonical_order)

    joints = []
    free_idx = 0
    for jname, jd in mj_joints.items():
        if jd["type"] == int(mujoco.mjtJoint.mjJNT_FREE):
            continue
        role = role_map.get(jname, "unspecified")
        if role == "unspecified":
            role = f"joint_{free_idx}" if archetype == "free" else auto_role(jname, kind)
        free_idx += 1
        act_name, act = ctrl_by_joint.get(jname, (None, {}))
        kp = None
        if act:
            kp = float(-act["biasprm"][1]) if abs(act["biasprm"][1]) > 0 else None
        kd = None
        if act:
            kd = float(-act["biasprm"][2]) if abs(act["biasprm"][2]) > 0 else None
        gear = float(act["gear"][0]) if act else None
        action_mode = "passive" if not act else ("position" if kp is not None else "direct")
        control_limits = list(act["ctrlrange"]) if act else None
        clip_span = 10.0
        if action_mode == "position" and act and act.get("forcerange") and float(act["forcerange"][1]) > 0.0:
            action_scale = 0.25 * float(act["forcerange"][1]) / kp
        elif control_limits and control_limits[1] > control_limits[0]:
            action_scale = (control_limits[1] - control_limits[0]) / clip_span
        else:
            action_scale = 0.0
        joint = {
            "name": jname,
            "role": role,
            "parent": jd["parent"],
            "axis": jd["axis"],
            "range": jd["range"],
            "default": float(home[jd["qposadr"]]),
            "kp": kp,
            "kd": kd,
            "effort": float(act["forcerange"][1]) if act and act.get("forcerange") else None,
            "action_scale": action_scale,
            "actuator": act_name,
            "gear": gear,
        }
        if action_mode != "position":
            joint["action_mode"] = action_mode
            joint["control_limits"] = control_limits
        joints.append(joint)

    present = {j["role"] for j in joints if j["role"]}
    unknown = present - set(canonical_order)
    if unknown:
        raise SystemExit(f"{cid}: auto-mapper produced non-canonical roles for {archetype}: {sorted(unknown)}")

    mask = [1 if r in present else 0 for r in canonical_order]
    slots, n_obs = observation_slots(n_roles)

    if decimation is None:
        decimation = max(1, round(0.02 / float(m.opt.timestep)))
    physics = {
        "mujoco": mujoco_version,
        "timestep": float(m.opt.timestep),
        "decimation": int(decimation),
        "control_dt": float(m.opt.timestep) * int(decimation),
        "option": option_of(m),
    }

    # Continuous 8-float morphology descriptors (removes the 8-creature one-hot ceiling)
    d_tmp = mujoco.MjData(m)
    d_tmp.qpos[:] = home
    mujoco.mj_forward(m, d_tmp)
    total_mass = float(np.sum(m.body_mass[1:])) if m.nbody > 1 else sum(float(b["mass"]) for b in bodies.values())
    home_z = float(home[2]) if len(home) > 2 else 0.5
    bpos = d_tmp.xpos[1:] if m.nbody > 1 else np.zeros((1, 3))
    min_z = float(np.min(bpos[:, 2]))
    leg_span = max(0.0, home_z - min_z)
    lateral_span = float(np.max(bpos[:, 1]) - np.min(bpos[:, 1])) if len(bpos) > 1 else 0.0
    sh_ys = [
        float(d_tmp.xpos[bi, 1])
        for bi in range(1, m.nbody)
        if any(k in (mujoco.mj_id2name(m, T.mjOBJ_BODY, bi) or "").lower() for k in ("shoulder", "hip"))
    ]
    torso_width = (max(sh_ys) - min(sh_ys)) if len(sh_ys) >= 2 else 0.5 * lateral_span
    mapped_count = int(sum(mask))
    has_head = 1.0 if any(mask[i] == 1 and canonical_order[i].startswith("head_") for i in range(n_roles)) else 0.0
    if m.nu > 0:
        flims = np.abs(m.actuator_forcerange[:, 1])
        mean_torque = float(np.mean(flims[flims > 0])) if np.any(flims > 0) else 50.0
    else:
        mean_torque = 50.0
    morphology_desc = [
        round(total_mass / 50.0, 5),
        round(home_z / 1.0, 5),
        round(leg_span / 1.0, 5),
        round(lateral_span / 2.0, 5),
        round(torso_width / 0.6, 5),
        round(mapped_count / float(max(1, n_roles)), 5),
        round(mean_torque / 100.0, 5),
        round(has_head, 5),
    ]

    roles = {
        "archetype": archetype,
        "canonical_order": canonical_order,
        "mask": mask,
        "morphology_desc": morphology_desc,
        "held_outside_brain": sorted({j["name"] for j in joints if not j["role"]}),
    }
    observation = {"n_obs": n_obs, "order": "roles", "slots": slots, "normalizer": {"kind": "none", "path": None}}
    has_direct = any(j.get("action_mode") == "direct" for j in joints)
    default_rule = (
        "ctrl = clip(default + a * action_scale, soft_limit_lo, soft_limit_hi); masked roles are PD-held at default"
    )
    action_rule = (
        "Position roles use joint-position ctrl; direct roles use actuator ctrl. "
        "Both are ctrl = clip(default + a * action_scale, soft_limit_lo, soft_limit_hi); "
        "masked/passive roles are held at default or left unactuated."
        if has_direct
        else default_rule
    )
    action = {
        "n_action": n_roles,
        "rule": action_rule,
        "clip": [-5.0, 5.0],
        "soft_limit_factor": 0.9,
    }
    body_scale = max(0.05, home_z)
    locomotion = locomotion_block(kind, total_mass, body_scale)
    morphology = {
        "root_body": root_body,
        "qpos_names": qpos_names(m),
        "joints": joints,
        "bodies": bodies,
        "actuators": mj_actuators,
        "sites": {
            mujoco.mj_id2name(m, T.mjOBJ_SITE, s): {} for s in range(m.nsite) if mujoco.mj_id2name(m, T.mjOBJ_SITE, s)
        },
        "frame": {"sim": "metres, right-handed, Z-up, creature faces +X at qpos=0"},
    }

    contract = {
        "contract_version": CONTRACT_MAJOR,
        "name": cid,
        "creature": cid,
        "kind": kind,
        "notes": notes,
        "generated": {
            "tool": "pocontract",
            "tool_version": TOOL_VERSION,
            "source": source_label or str(xml_path),
            "written_at": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        },
        "physics": physics,
        "morphology": morphology,
        "roles": roles,
        "observation": observation,
        "action": action,
        "locomotion": locomotion,
    }
    contract["hashes"] = recompute_hashes(contract)
    if hardware:
        contract["hardware"] = hardware
    return contract


def recompute_hashes(contract: dict) -> dict:
    """The three hashes of a contract, from its own blocks (pure Python: no MuJoCo, no source MJCF). The one recipe:
    build_contract writes these, check_creatures.py recomputes them, so a hand-edited contract.json is caught.

      morphology_sha256  the whole morphology block: the body a brain was trained on (joints with their roles,
                         defaults, gains, limits; bodies; actuators; sites).
      interface_sha256   what goes in and out of a brain: archetype, the observation and action blocks, the canonical
                         role order, this creature's role mask and its 8 morphology descriptors.
      physics_sha256     the whole physics block: MuJoCo version, timestep, decimation, solver options, and the
                         fingerprint of measured.json once robot measurements are applied (R51).

    Not hashed: notes, generated, locomotion (body size for the trainer), hardware (the robot's wiring)."""
    roles = contract["roles"]
    iface = fingerprint(
        {
            "archetype": roles["archetype"],
            "observation": contract["observation"],
            "action": contract["action"],
            "roles": {
                "canonical_order": roles["canonical_order"],
                "mask": roles["mask"],
                "morphology_desc": roles["morphology_desc"],
            },
        }
    )
    return {
        "morphology_sha256": fingerprint(contract["morphology"]),
        "interface_sha256": iface,
        "physics_sha256": fingerprint(contract["physics"]),
        "interface_sha256_16": iface[:16],
    }


def write_json(path, obj):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(obj, indent=2) + "\n", encoding="utf-8", newline="\n")


def strip_generated(contract):
    c = json.loads(json.dumps(contract))
    c.pop("generated", None)
    return c
