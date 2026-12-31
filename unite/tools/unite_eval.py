# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.2.0",
#   "numpy==2.5.5",
#   "onnxruntime==1.32.0",
# ]
# ///
"""UNITE Certified 10-Corner Evaluator (RULES.md R40, R41).

Evaluates an exported ONNX policy on its own UNITE creature across all 10 real-Earth
corners defined in `training-envelope.json -> eval.corners`, using ONNX Runtime (CPU)
so the numbers measure the exact artifact other apps will load.

    # Full R40 certification (>= 20 episodes per corner)
    python unite_eval.py path/to/policy.onnx --creature unitree_r1_a5 --episodes 20

    # Stamp eval results into policy.training.json and re-verify sidecar
    python unite_eval.py path/to/policy.onnx --creature unitree_r1_a5 --episodes 20 --stamp-card

    # Fast smoke check (2 episodes x 2 s per corner) for CI / dev iteration
    python unite_eval.py path/to/policy.onnx --creature unitree_r1_a5 --smoke

    # Self-test (a zero-action R1 policy built from the current contract)
    python unite_eval.py --selftest

Exit codes: 0 = all corners pass (or --selftest OK), 1 = one or more corners failed, 2 = error.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import subprocess
import sys
from collections import deque
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_training as T  # noqa: E402
import pocontract_lib as L  # noqa: E402
import role_obs as RO  # noqa: E402
import unite_terrain as TR  # noqa: E402

SETTLE_S = 1.0


# What each R1 skill is trained and evaluated on (2026-12-02). Until then every skill but "stand" got the walk commands,
# so footwork and hold_centre trained the same task as walk. Commands are in the robot's heading frame:
# (vx m/s, vy m/s, wz rad/s) ranges, plus the share of command draws that are "stand still" (footwork pauses between
# shuffles). hold_centre stands still and is also rewarded for staying on its spawn spot (unite_train task term).
SKILL_TASKS = {
    "stand": {"kind": "balance", "vx": [0.0, 0.0], "vy": [0.0, 0.0], "wz": [0.0, 0.0], "still_prob": 1.0},
    "hold_centre": {"kind": "balance", "vx": [0.0, 0.0], "vy": [0.0, 0.0], "wz": [0.0, 0.0], "still_prob": 1.0},
    # All locomotion skills train omnidirectional movement (forward, backward, lateral) + left/right turning.
    "walk": {"kind": "locomotion", "vx": [-0.5, 0.8], "vy": [-0.4, 0.4], "wz": [-0.8, 0.8], "still_prob": 0.0, "yaw_progress_min": 0.25},
    # The real robot's first walk (owner 2026-12-14, "best practices for a real robot"): slow commands only, and
    # stopping is part of the task, so the brain learns to come to rest when told. Trained under the deploy guard.
    "walk_slow": {"kind": "locomotion", "vx": [-0.15, 0.3], "vy": [-0.15, 0.15], "wz": [-0.4, 0.4], "still_prob": 0.15, "yaw_progress_min": 0.20},
    "crawl": {
        "kind": "locomotion",
        "vx": [0.08, 0.15],
        "vy": [0.0, 0.0],
        "wz": [0.0, 0.0],
        "still_prob": 0.0,
        "track_sigma_mps": 0.06,
        "progress_frac_min": 0.3,
    },
    # Audience worms (owner 2026-12-14): crawl both ways along a line, e.g. up and down a PoBasketballUnreal sideline.
    # min_speed_mps avoids near-zero vx commands where sitting still collects free velocity-tracking reward.
    # progress_frac_min=0.3 fits realistic friction-worm speeds on slopes/bumps (~34%) while blocking standing still.
    "crawl_patrol": {
        "kind": "locomotion",
        "vx": [-0.15, 0.15],
        "vy": [0.0, 0.0],
        "wz": [0.0, 0.0],
        "still_prob": 0.0,
        "min_speed_mps": 0.08,
        "track_sigma_mps": 0.06,
        "progress_frac_min": 0.3,
    },
    "footwork": {"kind": "footwork", "vx": [-0.35, 0.35], "vy": [-0.35, 0.35], "wz": [-0.8, 0.8], "still_prob": 0.25, "yaw_progress_min": 0.20},
}

OMNI_LOCOMOTION_MIN_VY = 0.3
OMNI_LOCOMOTION_MIN_WZ = 0.8


def is_omni_locomotion(task: dict) -> bool:
    """True for locomotion/footwork tasks that train omnidirectional movement and turning (excludes 1D worm crawl)."""
    if task.get("kind") not in ("locomotion", "footwork"):
        return False
    wz = task.get("wz") or [0.0, 0.0]
    return float(wz[0]) < -1e-6 and float(wz[1]) > 1e-6


def _enforce_omni_locomotion(task: dict, sid: str) -> dict:
    """Ensure every locomotion plug-in (catalog or AI-generated) includes lateral + left/right turning commands."""
    if task.get("kind") != "locomotion" or sid in ("crawl", "crawl_patrol"):
        return task
    out = dict(task)
    vy = list(out.get("vy") or [0.0, 0.0])
    wz = list(out.get("wz") or [0.0, 0.0])
    out["vy"] = [min(float(vy[0]), -OMNI_LOCOMOTION_MIN_VY), max(float(vy[1]), OMNI_LOCOMOTION_MIN_VY)]
    out["wz"] = [min(float(wz[0]), -OMNI_LOCOMOTION_MIN_WZ), max(float(wz[1]), OMNI_LOCOMOTION_MIN_WZ)]
    out.setdefault("yaw_progress_min", 0.25)
    return out


def _posture_skill_tasks() -> dict:
    """The posture skills of postures.json (R49): their command ranges in SKILL_TASKS form. Read as plain
    JSON here (unite_posture imports this module); their command is the skill's (vx = cycle Hz, ...), not a velocity."""
    p = L.UNITE / "postures.json"
    if not p.is_file():
        return {}
    out = {}
    for sid, sd in json.loads(p.read_text(encoding="utf-8"))["skills"].items():
        cmd = sd["command"]
        out[sid] = {
            "kind": "posture",
            "posture": sd["posture"],
            "vx": list(cmd["vx"]),
            "vy": list(cmd["vy"]),
            "wz": list(cmd["wz"]),
            "still_prob": float(cmd["still_prob"]),
        }
    return out


SKILL_TASKS.update(_posture_skill_tasks())

SKILLS_DIR = L.UNITE / "skills"
SKILL_SPEC_ENV = "UNITE_SKILL_SPEC"
_DYNAMIC_SPECS: dict[str, dict] = {}


def skill_catalog() -> list[dict]:
    """Every trainable skill (skills/catalog.json, owner 2026-12-03): what the site's Step 2 offers, by body type."""
    p = SKILLS_DIR / "catalog.json"
    return json.loads(p.read_text(encoding="utf-8"))["skills"] if p.is_file() else []


def _register_plugin_entry(entry: dict, base_dir: Path) -> dict:
    sid = entry["id"]
    base = entry.get("base") or "stand"
    if base not in SKILL_TASKS or SKILL_TASKS[base]["kind"] == "posture":
        raise SystemExit(f"skill spec {sid}: plug-in needs a standing base skill, not '{base}'")
    task = _enforce_omni_locomotion({**SKILL_TASKS[base], **(entry.get("command") or {}), "base": base}, sid)
    SKILL_TASKS[sid] = task
    if entry.get("app_scene"):
        _DYNAMIC_SPECS.setdefault(sid, {}).update({**entry})
    reward = entry.get("reward")
    if reward:
        file_part, _, fn = reward.partition(":")
        path = Path(file_part)
        if not path.is_absolute():
            path = (base_dir / path).resolve()
        _DYNAMIC_SPECS[sid] = {**entry, "_reward_spec": f"{path.as_posix()}:{fn or 'reward'}"}
    return task


def register_skill_spec(spec_path: Path | str) -> dict:
    """Register one dynamic/AI-generated skill spec JSON at runtime (used by --skill-spec and worker envs)."""
    p = Path(spec_path).resolve()
    entry = json.loads(p.read_text(encoding="utf-8"))
    return _register_plugin_entry(entry, p.parent)


def _plugin_skill_tasks() -> dict:
    """The plug-in skills of the catalog: the base skill's task with the entry's 'command' overrides."""
    out = {}
    for s in skill_catalog():
        if not s.get("reward") and not s.get("app_scene"):  # app skills (R53) have no plug-in: unite_app scores them
            continue
        base = s.get("base") or "stand"
        if base not in SKILL_TASKS or SKILL_TASKS[base]["kind"] == "posture":
            raise SystemExit(f"skills/catalog.json: plug-in {s['id']} needs a standing base skill, not '{base}'")
        out[s["id"]] = _enforce_omni_locomotion({**SKILL_TASKS[base], **(s.get("command") or {}), "base": base}, s["id"])
    return out


SKILL_TASKS.update(_plugin_skill_tasks())
if _env_spec := os.environ.get(SKILL_SPEC_ENV):
    if Path(_env_spec).is_file():
        register_skill_spec(_env_spec)


def plugin_reward_spec(skill: str) -> str | None:
    """'<file>.py:<fn>' for a plug-in skill (dynamic spec or skills/catalog.json), else None."""
    if skill in _DYNAMIC_SPECS and _DYNAMIC_SPECS[skill].get("_reward_spec"):
        return _DYNAMIC_SPECS[skill]["_reward_spec"]
    for s in skill_catalog():
        if s["id"] == skill and s.get("reward"):
            file, _, fn = s["reward"].partition(":")
            return f"{(SKILLS_DIR / file).as_posix()}:{fn or 'reward'}"
    return None


def skill_task(skill: str) -> dict:
    """The task for a skill name; an unknown skill is treated as walk (the old behaviour)."""
    return SKILL_TASKS.get(skill, SKILL_TASKS["walk"])


# What passes a corner, as a version: bump it when the pass logic itself changes (the skill's task and the envelope's
# eval block are hashed in with L.fingerprint). 3 (v4.0, 2026-12-11) names the new fingerprint recipe only: the pass
# logic is the same as in version 2, so a v3 brain is re-certified (recheck_brains.py migrate), not retrained.
EVAL_RULES_VERSION = 3


def rules_sha256(command_mode: str, creature: str | None = None, contract: dict | None = None) -> str:
    """The fingerprint of the rules a brain's eval corners were graded under (card eval.rules_sha256). A card whose
    fingerprint differs from today's was graded under older rules: recheck_brains.py grades it again."""
    env = T.load_envelope()
    corners, pass_rules, episodes_min, tier_name = T.eval_profile(env, creature, contract)
    blob = {
        "version": EVAL_RULES_VERSION,
        "task": skill_task(command_mode),
        "eval_tier": tier_name,
        "eval": {"episodes_min": episodes_min, "corners": corners, "pass": pass_rules},
    }
    return L.fingerprint(blob)


TRACK_SIGMA_MPS = 0.5  # the speed-tracking reward's tolerance: exp(-err^2 / sigma^2), sigma^2 = 0.25 (R38)


def track_sigma_sq(skill: str) -> float:
    """sigma^2 of the linear speed-tracking reward: 0.25 unless the skill sets track_sigma_mps (e.g. crawl)."""
    return float(skill_task(skill).get("track_sigma_mps", TRACK_SIGMA_MPS)) ** 2


def sample_command(skill: str, rng: np.random.Generator) -> np.ndarray:
    t = skill_task(skill)
    if t["still_prob"] >= 1.0 or (t["still_prob"] > 0.0 and rng.random() < t["still_prob"]):
        return np.zeros(3, dtype=np.float64)
    min_spd = float(t.get("min_speed_mps") or 0.0)
    if min_spd > 0.0 and t["vx"][0] < 0.0 < t["vx"][1]:
        hi = max(abs(float(t["vx"][0])), abs(float(t["vx"][1])))
        sign = -1.0 if rng.random() < 0.5 else 1.0
        vx = sign * rng.uniform(min(min_spd, hi), hi)
        return np.array([vx, rng.uniform(*t["vy"]), rng.uniform(*t["wz"])], dtype=np.float64)
    if is_omni_locomotion(t):
        vx_lo, vx_hi = float(t["vx"][0]), float(t["vx"][1])
        vy_lo, vy_hi = float(t["vy"][0]), float(t["vy"][1])
        wz_lo, wz_hi = float(t["wz"][0]), float(t["wz"][1])
        u = rng.random()
        if u < 0.25:
            # Forward + hard left turn
            vx = rng.uniform(max(0.0, vx_lo), vx_hi)
            vy = rng.uniform(vy_lo, vy_hi)
            wz = rng.uniform(0.4 * wz_hi, wz_hi)
        elif u < 0.50:
            # Forward + hard right turn
            vx = rng.uniform(max(0.0, vx_lo), vx_hi)
            vy = rng.uniform(vy_lo, vy_hi)
            wz = rng.uniform(wz_lo, 0.4 * wz_lo)
        elif u < 0.65:
            # Lateral strafe / reverse movement
            vx = rng.uniform(vx_lo, 0.0) if vx_lo < 0.0 and rng.random() < 0.5 else rng.uniform(vx_lo, vx_hi)
            vy_sign = -1.0 if rng.random() < 0.5 else 1.0
            vy_mag = max(abs(vy_lo), abs(vy_hi))
            vy = float(np.clip(vy_sign * rng.uniform(0.4 * vy_mag, vy_mag), vy_lo, vy_hi))
            wz = rng.uniform(wz_lo, wz_hi)
        elif u < 0.75:
            # Pure / tight pivot turn in place (when vx_lo <= 0) or tightest curve
            vx = (
                rng.uniform(max(vx_lo, -0.15), min(vx_hi, 0.25))
                if vx_lo <= 0.1
                else rng.uniform(vx_lo, vx_lo + 0.35 * (vx_hi - vx_lo))
            )
            vy = rng.uniform(0.3 * vy_lo, 0.3 * vy_hi)
            wz = rng.uniform(0.5 * wz_hi, wz_hi) if rng.random() < 0.5 else rng.uniform(wz_lo, 0.5 * wz_lo)
        else:
            # Full uniform omnidirectional draw
            vx = rng.uniform(vx_lo, vx_hi)
            vy = rng.uniform(vy_lo, vy_hi)
            wz = rng.uniform(wz_lo, wz_hi)
        return np.array([vx, vy, wz], dtype=np.float64)
    return np.array([rng.uniform(*t["vx"]), rng.uniform(*t["vy"]), rng.uniform(*t["wz"])], dtype=np.float64)


def gravity_in_body(quat, gravity_world) -> np.ndarray:
    """The unit direction of the model's actual gravity in the body frame (what a real IMU measures).

    The slope corner tilts gravity over a flat floor. RO.projected_gravity assumes world -z, so on a "slope" it would
    tell the robot the floor normal is down (and the upright check would score that): before 2026-12-01 that sent
    every R1 stand brain running downhill from 4 deg. On flat ground (gravity = -z) this equals
    RO.projected_gravity exactly, so apps and the real R1, whose IMU already reads true gravity, are unaffected."""
    g = np.asarray(gravity_world, dtype=np.float64)
    n = float(np.linalg.norm(g))
    if n < 1e-9:
        return RO.projected_gravity(quat)
    return RO.quat_to_mat(quat).T @ (g / n)


def app_scene_of(skill: str | None) -> str | None:
    """The app scene (unite/apps/<id>.json, UNITE R53) a skill trains in, or None for a portable skill."""
    if not skill:
        return None
    if skill in _DYNAMIC_SPECS and _DYNAMIC_SPECS[skill].get("app_scene"):
        return _DYNAMIC_SPECS[skill]["app_scene"]
    for s in skill_catalog():
        if s["id"] == skill:
            return s.get("app_scene")
    return None


def _build_eval_model(
    creature: str,
    terrain: bool = True,
    posture: str | None = None,
    app: str | None = None,
    terrain_cell_m: float | None = None,
):
    """scene.xml + the contract's physics options (R15), plus the rocky terrain (unite_terrain.py), parked under the
    floor until an episode's roughness raises it. terrain=False is the bare scene (the terrain selftest's reference).
    posture (R49): 'gantry' adds the gantry anchor + weld (unite_posture.add_to_spec); None, 'standing'
    and 'supine' build the unchanged scene. app (R53): an app scene id; its objects (the ball) are
    appended last, so the creature's addresses do not move (unite_app.add_to_spec)."""
    import mujoco

    scene_xml = L.CREATURES / creature / "scene.xml"
    if not scene_xml.is_file():
        raise SystemExit(f"unite_eval: missing {scene_xml}")
    if terrain or app:
        spec = mujoco.MjSpec.from_file(str(scene_xml))
        if terrain:
            TR.add_to_spec(
                spec,
                float(T.load_envelope()["randomisation_min"]["terrain_rough_max_m"][1]),
                cell_m=TR.CELL_M if terrain_cell_m is None else float(terrain_cell_m),
            )
        if posture not in (None, "standing", "supine"):
            import unite_posture as P  # noqa: PLC0415 - unite_posture imports this module

            P.add_to_spec(spec, posture)
        if app:
            import unite_app as A  # noqa: PLC0415

            a = A.load(app)
            if creature not in a["creatures"]:
                raise SystemExit(f"unite_eval: app scene {app} is for {a['creatures']}, not {creature}")
            A.add_to_spec(spec, a)
        m = spec.compile()
        if terrain:
            TR.fill(m)
    else:
        m = mujoco.MjModel.from_xml_path(str(scene_xml))
    c = json.loads((L.CREATURES / creature / "contract.json").read_text(encoding="utf-8"))
    # Reapply contract physics options (R15)
    opt = c["physics"]["option"]
    m.opt.timestep = float(opt["timestep"])
    m.opt.integrator = int(opt["integrator"])
    m.opt.cone = int(opt["cone"])
    m.opt.solver = int(opt["solver"])
    m.opt.iterations = int(opt["iterations"])
    m.opt.ls_iterations = int(opt["ls_iterations"])
    m.opt.gravity[:] = opt["gravity"]
    return m, c


def _apply_corner(
    m,
    base_friction,
    base_mass,
    base_forcerange,
    base_gravity,
    spec: dict,
    rng: np.random.Generator,
):
    """Perturb MuJoCo model in-place for one envelope corner."""
    m.geom_friction[:] = base_friction
    m.body_mass[:] = base_mass
    m.actuator_forcerange[:] = base_forcerange
    m.opt.gravity[:] = base_gravity

    latency_ms = 0.0
    push_mps = 0.0
    push_interval_s = 5.0
    push_ang_rad_s = 0.0
    noise_on = False
    gyro_bias = np.zeros(3, dtype=np.float64)
    rough_m = 0.0

    for k, v in spec.items():
        if k == "floor_friction":
            # Set sliding friction on floor + all geoms
            m.geom_friction[:, 0] = float(v)
        elif k == "base_payload_mass_frac":
            # Add body-relative payload to root body (index 1, after worldbody 0)
            if m.nbody > 1:
                total_mass = float(np.sum(base_mass[1:]))
                m.body_mass[1] = max(0.05 * float(base_mass[1]), float(base_mass[1]) + float(v) * total_mass)
        elif k == "base_payload_kg":
            # Legacy fixed-kg payload fallback
            if m.nbody > 1:
                m.body_mass[1] = max(0.05 * float(base_mass[1]), float(base_mass[1]) + float(v))
        elif k == "motor_strength_scale":
            m.actuator_forcerange[:] = base_forcerange * float(v)
        elif k == "action_latency_ms":
            latency_ms = float(v)
        elif k == "push_max_mps":
            push_mps = float(v)
        elif k == "push_interval_s":
            push_interval_s = max(0.2, float(v))
        elif k == "push_ang_rad_s":
            push_ang_rad_s = max(0.0, float(v))
        elif k == "terrain_slope_max_deg":
            # Equivalent tilted gravity for a flat plane sloped at deg in a random heading
            rad = math.radians(float(v))
            heading = float(rng.uniform(-math.pi, math.pi))
            g = abs(float(base_gravity[2]))
            m.opt.gravity[:] = [
                g * math.sin(rad) * math.cos(heading),
                g * math.sin(rad) * math.sin(heading),
                -g * math.cos(rad),
            ]
        elif k == "terrain_rough_max_m":
            rough_m = float(v)
        elif k == "obs_noise":
            noise_on = True
        elif k == "imu_gyro_bias_rad_s":
            b = float(v)
            gyro_bias = rng.uniform(-b, b, size=3)

    return {
        "latency_ms": latency_ms,
        "push_mps": push_mps,
        "push_interval_s": push_interval_s,
        "push_ang_rad_s": push_ang_rad_s,
        "noise_on": noise_on,
        "gyro_bias": gyro_bias,
        "rough_m": rough_m,
    }


def _joint_maps(m, c):
    import mujoco

    roles = list(c["roles"]["canonical_order"])
    mask = np.asarray(c["roles"]["mask"], dtype=np.int32)
    role_to_jnt = {}
    role_to_qpos = {}
    role_to_qvel = {}
    role_to_act = {}
    role_default = np.zeros(len(roles), dtype=np.float64)
    role_scale = np.full(len(roles), 0.25, dtype=np.float64)
    role_soft_lo = np.full(len(roles), -3.14, dtype=np.float64)
    role_soft_hi = np.full(len(roles), 3.14, dtype=np.float64)
    role_hard_lo = np.full(len(roles), -3.14, dtype=np.float64)
    role_hard_hi = np.full(len(roles), 3.14, dtype=np.float64)
    role_action_mode = ["passive"] * len(roles)
    soft_f = float(c["action"].get("soft_limit_factor", 0.9))

    act_by_jnt = {}
    for ai in range(m.nu):
        jid = int(m.actuator_trnid[ai, 0])
        act_by_jnt[jid] = ai

    for j in c["morphology"]["joints"]:
        r = j.get("role")
        if not r or r not in roles:
            continue
        ri = roles.index(r)
        jn = j["name"]
        jid = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_JOINT, jn)
        if jid < 0:
            continue
        role_to_jnt[ri] = jn
        role_to_qpos[ri] = int(m.jnt_qposadr[jid])
        role_to_qvel[ri] = int(m.jnt_dofadr[jid])
        if jid in act_by_jnt:
            role_to_act[ri] = act_by_jnt[jid]
        role_action_mode[ri] = str(j.get("action_mode") or ("position" if jid in act_by_jnt else "passive"))
        role_default[ri] = float(j.get("default") or 0.0)
        role_scale[ri] = float(j.get("action_scale") or 0.0)
        joint_lim = j.get("range")
        if joint_lim and len(joint_lim) == 2:
            lo, hi = float(joint_lim[0]), float(joint_lim[1])
            role_hard_lo[ri] = lo
            role_hard_hi[ri] = hi
        control_lim = j.get("control_limits") or j.get("limits") or joint_lim
        if control_lim and len(control_lim) == 2:
            lo, hi = float(control_lim[0]), float(control_lim[1])
            mid = 0.5 * (lo + hi)
            half = 0.5 * (hi - lo) * soft_f
            role_soft_lo[ri] = mid - half
            role_soft_hi[ri] = mid + half

    return {
        "roles": roles,
        "mask": mask,
        "jnt": role_to_jnt,
        "qpos": role_to_qpos,
        "qvel": role_to_qvel,
        "act": role_to_act,
        "default": role_default,
        "scale": role_scale,
        "action_mode": role_action_mode,
        "soft_lo": role_soft_lo,
        "soft_hi": role_soft_hi,
        "hard_lo": role_hard_lo,
        "hard_hi": role_hard_hi,
        "clip_lo": float(c["action"].get("clip", [-5.0, 5.0])[0]),
        "clip_hi": float(c["action"].get("clip", [-5.0, 5.0])[1]),
    }


BONUS_CORNER_KEYS = ("shove_hard", "shove_rapid", "tip_knock", "slip_shove", "rough_slope_shove")


def bonus_hardening_corners(creature: str, contract: dict | None = None) -> dict[str, dict]:
    """Non-blocking Bonus 5 hardening gauntlet (extra training hours): scaled by creature class."""
    kind = ""
    if isinstance(contract, dict):
        kind = str(contract.get("kind") or "").lower()
    elif creature:
        cp = L.CREATURES / str(creature) / "contract.json"
        if cp.is_file():
            try:
                kind = str(json.loads(cp.read_text(encoding="utf-8")).get("kind") or "").lower()
            except (OSError, ValueError):
                kind = ""
    small = kind != "humanoid" and str(creature) != "unitree_r1_a5"
    hard_push = 0.8 if small else 1.2
    mid_push = 0.55 if small else 0.9
    return {
        "shove_hard": {"push_max_mps": hard_push},
        "shove_rapid": {"push_max_mps": mid_push, "push_interval_s": 2.0},
        "tip_knock": {"push_max_mps": mid_push, "push_ang_rad_s": 0.5},
        "slip_shove": {"floor_friction": 0.3, "push_max_mps": mid_push},
        "rough_slope_shove": {"terrain_slope_max_deg": 8.0, "terrain_rough_max_m": 0.03, "push_max_mps": mid_push},
    }


def _evaluate_corners(
    policy: Path,
    creature: str,
    corners_spec: dict[str, dict],
    *,
    episodes: int = 20,
    episode_s: float = 10.0,
    command_mode: str = "stand",
    seed: int = 100,
    smoke: bool = False,
) -> dict:
    import mujoco
    import onnxruntime as ort

    env_def = T.load_envelope()
    if not smoke and episodes < int(env_def["eval"]["episodes_min"]):
        raise SystemExit(
            f"unite_eval: episodes={episodes} < envelope minimum {env_def['eval']['episodes_min']} "
            "(use --smoke for dev)"
        )

    app_id = app_scene_of(command_mode)  # R53: an app skill is evaluated in its scene, with its extra inputs
    m, c = _build_eval_model(creature, app=app_id)
    d = mujoco.MjData(m)
    capp = None
    if app_id:
        import unite_app as A  # noqa: PLC0415

        capp = A.CpuApp(m, A.load(app_id))
    terrain_mid, terrain_top = TR.mocap_id(m), TR.max_rough_m(m)
    ro = RO.RoleObs(c)
    jm = _joint_maps(m, c)
    control_dt = float(c["physics"]["control_dt"])
    decimation = int(c["physics"]["decimation"])
    import unite_deploy_guard as DG  # noqa: PLC0415  (the robot's safety guard, as in training)

    g_ri = np.array(sorted(jm["act"]), dtype=np.int64)
    g_ai = np.array([jm["act"][ri] for ri in g_ri], dtype=np.int64)
    g_qadr = np.array([jm["qpos"][ri] for ri in g_ri], dtype=np.int64)
    g_on = jm["mask"][g_ri] != 0
    guard = DG.DeployGuard.for_creature(creature, c, jm, g_ri, control_dt)
    guard_last = None
    steps_per_ep = max(1, int(round(episode_s / control_dt)))

    base_friction = m.geom_friction.copy()
    base_mass = m.body_mass.copy()
    base_forcerange = m.actuator_forcerange.copy()
    base_gravity = m.opt.gravity.copy()

    # Home height from keyframe or nominal qpos0
    mujoco.mj_resetData(m, d)
    if m.nkey > 0:
        mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)
    home_z = float(d.qpos[2]) if m.nq >= 3 else 0.7

    loco = L.resolve_locomotion(c, env_def)
    term = loco["termination"]
    fall_h = float(term["fall_height_frac"]) * home_z
    fall_gz = float(term["fall_upright_min"])
    noise_std = env_def["obs_noise_min_std"]
    _, passing, _, _ = T.eval_profile(env_def, creature, c)
    progress_min = skill_task(command_mode).get("progress_frac_min")
    yaw_progress_min = skill_task(command_mode).get("yaw_progress_min")

    sess = ort.InferenceSession(str(policy), providers=["CPUExecutionProvider"])
    inp_name = sess.get_inputs()[0].name
    meta_map = getattr(sess.get_modelmeta(), "custom_metadata_map", None) or {}
    baked_joint_targets = False
    if "unite.graph_contract" in meta_map:
        try:
            baked_joint_targets = json.loads(meta_map["unite.graph_contract"]).get("action_space") == "joint_targets"
        except ValueError:
            baked_joint_targets = False
    rng = np.random.default_rng(seed)

    results = {}
    for corner_name, spec in corners_spec.items():
        cfg = _apply_corner(m, base_friction, base_mass, base_forcerange, base_gravity, spec, rng)
        delay_steps = int(round(cfg["latency_ms"] / (control_dt * 1000.0)))
        push_every = max(1, int(round(cfg["push_interval_s"] / control_dt)))

        falls = 0
        limit_hits = 0
        err_sum = 0.0
        err_n = 0
        along_sum = 0.0
        cmd_sum = 0.0
        yaw_err_sum = 0.0
        yaw_along_sum = 0.0
        yaw_cmd_sum = 0.0
        yaw_n = 0
        peak_torque = 0.0
        total_steps = episodes * steps_per_ep
        app_tot = {"bounces": 0.0, "clean": 0.0, "touches": 0.0, "lost": 0}

        def app_reset(tot=app_tot):
            """Bank the finished cycle's counts, then put the ball back on the spot (R53)."""
            if capp is None:
                return
            if capp.st is not None:
                for k in ("bounces", "clean", "touches"):
                    tot[k] += float(capp.st[k][0])
            capp.reset(m, d, rng)

        for _ep in range(episodes):
            mujoco.mj_resetData(m, d)
            if m.nkey > 0:
                mujoco.mj_resetDataKeyframe(m, d, 0)
            for ri, qp in jm["qpos"].items():
                d.qpos[qp] = jm["default"][ri] + float(rng.normal(0.0, 0.02))
            # rough corner: the rocky terrain risen rough_m through the floor at a random shift (parked otherwise),
            # the creature lifted clear of it (unite_terrain.py)
            d.mocap_pos[terrain_mid] = TR.placement(cfg["rough_m"], terrain_top, tuple(rng.random(2)))
            if cfg["rough_m"] > 0.0 and m.nq >= 3:
                d.qpos[2] += cfg["rough_m"]
            mujoco.mj_forward(m, d)
            app_reset()

            prev_act = np.zeros(len(jm["roles"]), dtype=np.float32)
            act_queue = deque([prev_act.copy() for _ in range(delay_steps + 1)], maxlen=delay_steps + 1)
            guard_last = d.qpos[g_qadr].copy()
            prev_hit = np.zeros(len(jm["roles"]), dtype=bool)
            since_reset = 0.0
            gait_phase = 0.0

            # command_mode is a skill name (stand, walk, footwork, hold_centre); one command per episode
            cmd = sample_command(command_mode, rng)

            for step in range(steps_per_ep):
                jp = {jn: float(d.qpos[jm["qpos"][ri]]) for ri, jn in jm["jnt"].items()}
                jv = {jn: float(d.qvel[jm["qvel"][ri]]) for ri, jn in jm["jnt"].items()}
                quat = d.qpos[3:7].copy() if m.nq >= 7 else np.array([1.0, 0.0, 0.0, 0.0])
                angvel = d.qvel[3:6].copy() if m.nv >= 6 else np.zeros(3)

                if cfg["noise_on"]:
                    for jn in jp:
                        jp[jn] += float(rng.normal(0.0, noise_std["joint_pos_rel"]))
                    for jn in jv:
                        jv[jn] += float(rng.normal(0.0, noise_std["joint_vel"]))
                    angvel = angvel + cfg["gyro_bias"] + rng.normal(0.0, noise_std["base_ang_vel"], size=3)

                obs = ro.build(
                    joint_pos=jp,
                    joint_vel=jv,
                    pelvis_quat=quat,
                    pelvis_angvel=angvel,
                    prev_action=prev_act,
                    command=cmd,
                    gait_phase=gait_phase,
                )
                g_start = ro.slots["projected_gravity"][0]
                obs[g_start : g_start + 3] = gravity_in_body(quat, m.opt.gravity).astype(np.float32)
                if cfg["noise_on"]:
                    g_noise = rng.normal(0.0, noise_std["projected_gravity"], size=3)
                    obs[g_start : g_start + 3] += g_noise.astype(np.float32)
                if capp is not None:
                    obs = np.concatenate([obs, capp.observe(d)])

                raw_act = sess.run(None, {inp_name: obs.reshape(1, -1).astype(np.float32)})[0].reshape(-1)
                act_queue.append(raw_act.copy())
                applied = act_queue[0]
                if baked_joint_targets:
                    safe_scale = np.where(np.abs(jm["scale"]) > 1e-8, jm["scale"], 1.0)
                    prev_act = np.where(
                        jm["mask"] != 0, (raw_act - jm["default"]) / safe_scale, 0.0
                    ).astype(np.float32)
                    q_star = np.clip(applied[g_ri].astype(np.float64), jm["soft_lo"][g_ri], jm["soft_hi"][g_ri])
                else:
                    prev_act = raw_act.astype(np.float32)
                    # Apply targets (R7), then the robot's safety guard (unite_deploy_guard) where the creature has one
                    a = np.clip(applied[g_ri], jm["clip_lo"], jm["clip_hi"]).astype(np.float64)
                    q_star = np.clip(
                        jm["default"][g_ri] + a * jm["scale"][g_ri], jm["soft_lo"][g_ri], jm["soft_hi"][g_ri]
                    )
                if guard is not None:
                    q_star = guard.apply(q_star, guard_last, d.qpos[g_qadr])
                    guard_last = q_star
                d.ctrl[g_ai] = np.where(g_on, q_star, jm["default"][g_ri])

                # Periodic velocity push (plus optional roll/pitch tipping knock for bonus corners)
                if cfg["push_mps"] > 0.0 and step > 0 and step % push_every == 0 and m.nv >= 2:
                    ang = float(rng.uniform(-math.pi, math.pi))
                    d.qvel[0] += cfg["push_mps"] * math.cos(ang)
                    d.qvel[1] += cfg["push_mps"] * math.sin(ang)
                    if cfg["push_ang_rad_s"] > 0.0 and m.nv >= 6:
                        tang = float(rng.uniform(-math.pi, math.pi))
                        d.qvel[3] += cfg["push_ang_rad_s"] * math.cos(tang)
                        d.qvel[4] += cfg["push_ang_rad_s"] * math.sin(tang)

                for _ in range(decimation):
                    mujoco.mj_step(m, d)

                since_reset += control_dt
                gait_phase = (gait_phase + control_dt / 0.8) % 1.0
                ball_lost = False
                if capp is not None:
                    _terms, ball_lost = capp.update(d, control_dt)

                # Metrics: peak torque fraction
                if m.nu > 0:
                    flim = np.maximum(np.abs(m.actuator_forcerange[:, 1]), 1e-3)
                    tf = float(np.max(np.abs(d.actuator_force) / flim))
                    peak_torque = max(peak_torque, tf)

                # Joint limit hits (within 0.01 rad of hard stop)
                cur_hit = np.zeros(len(jm["roles"]), dtype=bool)
                for ri, qp in jm["qpos"].items():
                    q = float(d.qpos[qp])
                    if q <= jm["hard_lo"][ri] + 0.01 or q >= jm["hard_hi"][ri] - 0.01:
                        cur_hit[ri] = True
                limit_hits += int(np.sum(cur_hit & ~prev_hit))
                prev_hit = cur_hit

                # Check fall (R36; disabled when fall_h == 0 and fall_gz == 0)
                gz = float(gravity_in_body(d.qpos[3:7], m.opt.gravity)[2]) if m.nq >= 7 else -1.0
                z = float(d.qpos[2]) if m.nq >= 3 else home_z
                fallen = (
                    (fall_h > 0.0 and z < fall_h)
                    or (fall_gz > 0.0 and abs(gz) < fall_gz)
                    or (not np.isfinite(d.qpos).all())
                )

                if not fallen and since_reset >= SETTLE_S and m.nv >= 2:
                    vx, vy = float(d.qvel[0]), float(d.qvel[1])
                    if m.nq >= 7:  # the command is in the robot's heading frame (as in unite_train)
                        qw, qx, qy, qz = (float(v) for v in d.qpos[3:7])
                        yaw = math.atan2(2.0 * (qw * qz + qx * qy), 1.0 - 2.0 * (qy * qy + qz * qz))
                        vx, vy = math.cos(yaw) * vx + math.sin(yaw) * vy, -math.sin(yaw) * vx + math.cos(yaw) * vy
                    err_sum += math.hypot(cmd[0] - vx, cmd[1] - vy)
                    err_n += 1
                    speed = math.hypot(cmd[0], cmd[1])
                    if speed > 1e-6:
                        along_sum += (vx * cmd[0] + vy * cmd[1]) / speed
                        cmd_sum += speed
                    if m.nv >= 6:
                        wz_cur = float(d.qvel[5])
                        yaw_err_sum += abs(float(cmd[2]) - wz_cur)
                        yaw_n += 1
                        abs_cwz = abs(float(cmd[2]))
                        if abs_cwz > 0.2:
                            yaw_along_sum += wz_cur * (1.0 if cmd[2] > 0.0 else -1.0)
                            yaw_cmd_sum += abs_cwz

                if fallen:
                    falls += 1
                    mujoco.mj_resetData(m, d)
                    if m.nkey > 0:
                        mujoco.mj_resetDataKeyframe(m, d, 0)
                    mujoco.mj_forward(m, d)
                    app_reset()
                    prev_act[:] = 0.0
                    guard_last = d.qpos[g_qadr].copy()
                    since_reset = 0.0
                elif ball_lost:  # R53: the ball is put back on the spot; the robot carries on (not a fall)
                    app_tot["lost"] += 1
                    app_reset()

        minutes = max(1e-6, total_steps * control_dt / 60.0)
        falls_pm = round(falls / minutes, 4)
        vel_err = round(err_sum / max(err_n, 1), 4)
        peak_t = round(peak_torque, 4)
        hits_pm = round(limit_hits / minutes, 4)
        ok = (
            falls_pm <= passing["falls_per_min_max"]
            and vel_err <= passing["lin_vel_err_mps_max"]
            and peak_t <= passing["peak_torque_frac_max"]
            and hits_pm <= passing["joint_limit_hits_per_min_max"]
        )
        progress = round(along_sum / cmd_sum, 4) if cmd_sum > 0.0 else None
        if progress_min is not None:
            ok = ok and progress is not None and progress >= float(progress_min)
        yaw_err = round(yaw_err_sum / max(yaw_n, 1), 4) if yaw_n > 0 else None
        yaw_progress = round(yaw_along_sum / yaw_cmd_sum, 4) if yaw_cmd_sum > 0.0 else None
        if yaw_progress_min is not None and yaw_cmd_sum > 0.0:
            ok = ok and yaw_progress is not None and yaw_progress >= float(yaw_progress_min)
        results[corner_name] = {
            "episodes": int(episodes),
            "falls_per_min": falls_pm,
            "lin_vel_err_mps": vel_err,
            "peak_torque_frac": peak_t,
            "joint_limit_hits_per_min": hits_pm,
            "falls": int(falls),
            "sim_minutes": round(minutes, 3),
            "pass": bool(ok),
        }
        if progress is not None:
            results[corner_name]["progress_frac"] = progress
        if yaw_err is not None:
            results[corner_name]["ang_vel_err_rads"] = yaw_err
        if yaw_progress is not None:
            results[corner_name]["yaw_progress_frac"] = yaw_progress
        if capp is not None:
            app_reset()
            results[corner_name]["app"] = {
                "bounces_per_min": round(app_tot["bounces"] / minutes, 3),
                "clean_bounces_per_min": round(app_tot["clean"] / minutes, 3),
                "touches_per_min": round(app_tot["touches"] / minutes, 3),
                "ball_lost_per_min": round(app_tot["lost"] / minutes, 3),
            }
        print(
            f"  {corner_name:13s} {'PASS' if ok else 'FAIL'}  "
            f"falls/min={falls_pm:.2f}  vel_err={vel_err:.3f}  "
            f"torque={peak_t:.2f}  limit_hits/min={hits_pm:.2f}"
            + (
                ""
                if capp is None
                else "  bounces/min={bounces_per_min:.1f} clean/min={clean_bounces_per_min:.1f} "
                "lost/min={ball_lost_per_min:.2f}".format(**results[corner_name]["app"])
            ),
            flush=True,
        )

    return results


def evaluate_policy(
    policy: Path,
    creature: str,
    *,
    episodes: int = 20,
    episode_s: float = 10.0,
    command_mode: str = "stand",
    seed: int = 100,
    smoke: bool = False,
) -> dict:
    if skill_task(command_mode).get("kind") == "posture":  # (R50) the posture's corners and pass rule
        import unite_posture as P  # noqa: PLC0415

        return P.evaluate_posture_policy(
            policy, creature, command_mode, episodes=episodes, episode_s=episode_s, seed=seed, smoke=smoke
        )
    env_def = T.load_envelope()
    c_path = L.CREATURES / str(creature) / "contract.json"
    contract = json.loads(c_path.read_text(encoding="utf-8")) if c_path.is_file() else None
    corners_spec, _, _, _ = T.eval_profile(env_def, creature, contract)
    results = _evaluate_corners(
        policy,
        creature,
        corners_spec,
        episodes=episodes,
        episode_s=episode_s,
        command_mode=command_mode,
        seed=seed,
        smoke=smoke,
    )
    optional_spec = T.eval_optional_corners(env_def, creature)
    if optional_spec:
        print(f"[UNITE] optional real-Earth checks ({len(optional_spec)}, non-blocking):", flush=True)
        opt_results = _evaluate_corners(
            policy,
            creature,
            optional_spec,
            episodes=episodes,
            episode_s=episode_s,
            command_mode=command_mode,
            seed=seed + 50,
            smoke=smoke,
        )
        for name, entry in opt_results.items():
            entry["optional"] = True
            results[name] = entry
    return results


def evaluate_bonus_corners(
    policy: Path,
    creature: str,
    *,
    episodes: int = 20,
    episode_s: float = 10.0,
    command_mode: str = "stand",
    seed: int = 200,
    smoke: bool = False,
) -> dict:
    """Evaluate the non-blocking Bonus 5 hardening gauntlet (never changes required corner pass/fail)."""
    if skill_task(command_mode).get("kind") == "posture":
        return {}
    c_path = L.CREATURES / str(creature) / "contract.json"
    contract = json.loads(c_path.read_text(encoding="utf-8")) if c_path.is_file() else None
    bonus_spec = bonus_hardening_corners(creature, contract)
    print("[UNITE] bonus hardening checks (5):", flush=True)
    return _evaluate_corners(
        policy,
        creature,
        bonus_spec,
        episodes=episodes,
        episode_s=episode_s,
        command_mode=command_mode,
        seed=seed,
        smoke=smoke,
    )


def _zero_policy(creature: str, out: Path) -> Path:
    """A plain-MLP ONNX of the creature's current interface that always outputs 0 (hold the default pose): exercises
    the evaluator without depending on a trained brain."""
    import onnx
    from onnx import TensorProto, helper, numpy_helper

    c = json.loads((L.UNITE / "creatures" / creature / "contract.json").read_text(encoding="utf-8"))
    n_obs, n_act = int(c["observation"]["n_obs"]), int(c["action"]["n_action"])
    w = numpy_helper.from_array(np.zeros((n_obs, n_act), np.float32), "w")
    g = helper.make_graph(
        [helper.make_node("MatMul", ["obs", "w"], ["actions"])],
        "zero",
        [helper.make_tensor_value_info("obs", TensorProto.FLOAT, [1, n_obs])],
        [helper.make_tensor_value_info("actions", TensorProto.FLOAT, [1, n_act])],
        [w],
    )
    onnx.save(helper.make_model(g, opset_imports=[helper.make_opsetid("", 17)]), out)
    return out


def selftest() -> int:
    import tempfile

    with tempfile.TemporaryDirectory() as tmp:
        pol = _zero_policy("unitree_r1_a5", Path(tmp) / "zero_r1.onnx")
        res = evaluate_policy(pol, "unitree_r1_a5", episodes=1, episode_s=0.5, smoke=True)
    assert len(res) == 10, f"expected 10 corners, got {len(res)}"
    for name, r in res.items():
        for k in (
            "episodes",
            "falls_per_min",
            "lin_vel_err_mps",
            "peak_torque_frac",
            "joint_limit_hits_per_min",
            "pass",
        ):
            assert k in r, f"corner {name} missing {k}"
    print("UNITE_EVAL SELFTEST OK (10/10 corners evaluated)")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("policy", nargs="?", type=Path)
    ap.add_argument("--creature")
    ap.add_argument("--episodes", type=int, default=20)
    ap.add_argument("--episode-s", type=float, default=10.0)
    ap.add_argument("--command-mode", choices=sorted(SKILL_TASKS), default="stand", help="the skill's commands")
    ap.add_argument("--seed", type=int, default=100)
    ap.add_argument("--smoke", action="store_true", help="fast 2 ep x 2 s per corner (not portable certification)")
    ap.add_argument("--out", type=Path, help="write eval.json here (default: beside policy)")
    ap.add_argument(
        "--bonus",
        action="store_true",
        help="also run the non-blocking Bonus 5 hardening checks (writes bonus_eval.json; does not affect exit code)",
    )
    ap.add_argument(
        "--stamp-card",
        action="store_true",
        help="update <policy>.training.json eval block & re-run verify_policy --write",
    )
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args()

    if a.selftest:
        return selftest()
    if not a.policy or not a.creature:
        ap.error("policy and --creature are required (or pass --selftest)")

    eps = 2 if a.smoke else a.episodes
    ep_s = 2.0 if a.smoke else a.episode_s
    res = evaluate_policy(
        a.policy,
        a.creature,
        episodes=eps,
        episode_s=ep_s,
        command_mode=a.command_mode,
        seed=a.seed,
        smoke=a.smoke,
    )
    out = a.out or (a.policy.parent / "eval.json")
    out.write_text(json.dumps(res, indent=2) + "\n", encoding="utf-8")
    req_entries = [r for r in res.values() if isinstance(r, dict) and not r.get("optional")]
    opt_entries = [r for r in res.values() if isinstance(r, dict) and r.get("optional")]
    all_pass = bool(req_entries) and all(r["pass"] for r in req_entries)
    req_pass = sum(1 for r in req_entries if r["pass"])
    opt_note = f"  optional={sum(1 for r in opt_entries if r['pass'])}/{len(opt_entries)}" if opt_entries else ""
    print(f"WROTE {out}  all_corners_pass={all_pass}  required={req_pass}/{len(req_entries)}{opt_note}")

    bonus_res = None
    if a.bonus:
        bonus_res = evaluate_bonus_corners(
            a.policy,
            a.creature,
            episodes=eps,
            episode_s=ep_s,
            command_mode=a.command_mode,
            seed=a.seed + 100,
            smoke=a.smoke,
        )
        if bonus_res:
            bonus_out = out.parent / "bonus_eval.json"
            bonus_out.write_text(json.dumps(bonus_res, indent=2) + "\n", encoding="utf-8")
            bonus_pass = sum(1 for r in bonus_res.values() if r["pass"])
            print(f"WROTE {bonus_out}  bonus_pass={bonus_pass}/{len(bonus_res)}")

    if a.stamp_card:
        card_p = T.card_path_for(a.policy)
        if not card_p.is_file():
            print(f"FAIL: --stamp-card requested but {card_p} does not exist", file=sys.stderr)
            return 2
        card = json.loads(card_p.read_text(encoding="utf-8"))
        ev_block = {"episodes": eps, "corners": res, "rules_sha256": rules_sha256(a.command_mode, a.creature)}
        if bonus_res:
            ev_block["bonus_corners"] = bonus_res
        card["eval"] = ev_block
        card_p.write_text(json.dumps(card, indent=2) + "\n", encoding="utf-8")
        vp = L.UNITE / "tools" / "verify_policy.py"
        r = subprocess.run(
            [sys.executable, str(vp), str(a.policy), "--creature", a.creature, "--write", "--require-card"]
        )
        if r.returncode != 0:
            return r.returncode

    return 0 if all_pass else 1


if __name__ == "__main__":
    sys.exit(main())
