# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.1.0",
#   "numpy==2.5.5",
#   "onnxruntime==1.32.0",
#   "onnx==1.23.2",
# ]
# ///
"""UNITE postures (UNITE v3.2, RULES.md R49-R51, numbers in ../postures.json).

A posture is the situation a skill is trained and certified in. `standing` is every pre-v3.2 skill, unchanged. The
safe hardware postures:

  * gantry - the pelvis is welded to a mocap anchor hang_clearance_m above the standing keyframe (feet in the air);
             no fall rule, an episode ends if the pelvis is torn off the anchor (anchor_drift_max_m).
  * supine - the standing keyframe rotated onto its back, dropped onto the floor and settled; no fall rule, an
             episode ends if it rolls or sits up (the settled pose's body 'up' axis against true up < up_min).

Posture skills keep the 131/28 interface: velocity_commands carries the skill's command (postures.json
skills.<id>.command.meaning), gait_phase its cycle clock. The reference motion, the phase clock, the posture task
terms and the termination maths are written once here for numpy (the CPU env and the eval) and torch (the GPU env), so
the two envs cannot drift: `--selftest` checks numpy against torch-on-CPU.

    python unite_posture.py --selftest                 # CPU only: reference/limits, poses, numpy vs torch, eval
    python unite_posture.py --show air_step            # the skill's reference, peak joint speed, command meaning
"""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pocontract_lib as L  # noqa: E402

POSTURES_PATH = L.UNITE / "postures.json"
STANDING = "standing"
GANTRY_BODY = "unite_gantry"   # the mocap anchor the gantry weld holds the root body to
PLATEAU_RAMP = 0.25            # postures.json profiles.plateau
PROFILES = ("bump", "sine", "wave2", "plateau")
ACTIVE_CMD_NORM = 0.1          # role_obs: the gait clock reads 0 below this command norm ("still")
_CACHE: dict = {}


# ---------------------------------------------------------------------------------------------------- definitions
def load(path: Path = POSTURES_PATH) -> dict:
    key = ("defs", str(path))
    if key not in _CACHE:
        _CACHE[key] = json.loads(Path(path).read_text(encoding="utf-8"))
    return _CACHE[key]


def postures_sha256(defs: dict | None = None) -> str:
    canon = json.dumps(defs or load(), sort_keys=True, separators=(",", ":")).encode("utf-8")
    return hashlib.sha256(canon).hexdigest()


HISTORY_PATH = L.UNITE / "postures.history.json"


def _no_notes(x):
    """x without its '_...' keys (comments), at every depth: a reworded comment is not a changed definition."""
    if isinstance(x, dict):
        return {k: _no_notes(v) for k, v in x.items() if not k.startswith("_")}
    if isinstance(x, list):
        return [_no_notes(v) for v in x]
    return x


def skill_sha256(skill: str, defs: dict | None = None) -> str:
    """The fingerprint of everything in postures.json that one skill is trained and certified under: its own
    definition, its posture, and the shared pass rule, task weights and profiles. Another skill's definition is not in
    it, so adding or changing a skill leaves every other skill's brains valid (R50). Comments ('_...') do not count."""
    defs = defs or load()
    sd = defs["skills"][skill]
    part = _no_notes({"skill": sd, "posture": defs["postures"][sd["posture"]], "pass": defs["pass"],
                      "task_weights": defs["task_weights"], "profiles": defs["profiles"]})
    return hashlib.sha256(json.dumps(part, sort_keys=True, separators=(",", ":")).encode("utf-8")).hexdigest()


def history() -> dict:
    """postures.history.json: for each earlier postures.json (by its whole-file sha256), the skill fingerprints it
    held. A card written before cards pinned skill_sha256 names only the whole file; this says what that file defined
    for the card's skill, so the card stays valid exactly while that definition is today's."""
    key = ("history", str(HISTORY_PATH))
    if key not in _CACHE:
        _CACHE[key] = json.loads(HISTORY_PATH.read_text(encoding="utf-8")) if HISTORY_PATH.is_file() else {"files": {}}
    return _CACHE[key]


def card_pin_error(pb: dict, skill: str) -> str | None:
    """Why a card's posture block does not pin today's definition of its skill (None = it does). R50."""
    if skill not in load()["skills"]:
        return f"skill {skill!r} is not in postures.json"
    now = skill_sha256(skill)
    pin = pb.get("skill_sha256")
    if pin is None:  # a card from before skill_sha256: only the whole file is named
        rec = (history().get("files") or {}).get(str(pb.get("postures_sha256")))
        if rec is None:
            return (f"card pins postures v{pb.get('posture_version')} {str(pb.get('postures_sha256'))[:16]}..., which "
                    "is not a known postures.json (postures.history.json)")
        pin = (rec.get("skills") or {}).get(skill)
        if pin is None:
            return f"postures v{rec.get('posture_version')} did not define skill {skill!r}"
    if pin != now:
        return (f"card pins {skill} definition {str(pin)[:16]}... (postures v{pb.get('posture_version')}), "
                f"current is {now[:16]}...: the skill, its posture or the pass rule changed since")
    return None


def skill_def(skill: str) -> dict | None:
    return load()["skills"].get(skill)


def posture_of(skill: str) -> str:
    sd = skill_def(skill)
    return sd["posture"] if sd else STANDING


def is_posture_skill(skill: str) -> bool:
    return posture_of(skill) != STANDING


def posture_def(name: str) -> dict:
    p = load()["postures"].get(name)
    if p is None:
        raise SystemExit(f"unknown posture {name!r}; known: {sorted(load()['postures'])}")
    return p


def skill_tasks() -> dict:
    """The posture skills in unite_eval.SKILL_TASKS form (commands and still share)."""
    out = {}
    for sid, sd in load()["skills"].items():
        cmd = sd["command"]
        out[sid] = {"kind": "posture", "posture": sd["posture"], "vx": list(cmd["vx"]), "vy": list(cmd["vy"]),
                    "wz": list(cmd["wz"]), "still_prob": float(cmd["still_prob"])}
    return out


TASK_TERMS = ("task_track", "task_hold", "task_joint_speed", "task_torque_cap")


def task_weights() -> dict:
    tw = load()["task_weights"]
    return {k: float(tw[k]) for k in TASK_TERMS}


def not_applicable(posture: str) -> dict:
    return dict(posture_def(posture).get("not_applicable") or {})


def corners(posture: str, env_def: dict) -> dict:
    """The eval corners of a posture: the envelope's own corner specs, only those that apply."""
    allc = env_def["eval"]["corners"]
    names = posture_def(posture)["corners"]
    if names == "envelope":
        return dict(allc)
    return {n: allc[n] for n in names}


def termination(posture: str) -> dict:
    return dict(posture_def(posture)["termination"])


def pass_rules(skill: str) -> dict:
    """The posture pass rule of a skill: the shared posture limits plus the skill's own caps."""
    sd = skill_def(skill)
    base = {k: v for k, v in load()["pass"].items() if not k.startswith("_")}
    return {**base, "peak_torque_frac_max": float(sd["limits"]["max_torque_frac"]),
            "peak_joint_speed_rad_s_max": float(sd["limits"]["max_joint_speed_rad_s"]),
            "track_rms_rad_max": float(sd["pass"]["track_rms_rad_max"])}


def corner_passes(res: dict, rules: dict) -> list[str]:
    """Why an eval corner result fails the posture rule ([] = pass). Missing numbers fail."""
    why = []
    for key, lim in (("falls_per_min", "falls_per_min_max"), ("lin_vel_err_mps", "lin_vel_err_mps_max"),
                     ("peak_torque_frac", "peak_torque_frac_max"),
                     ("joint_limit_hits_per_min", "joint_limit_hits_per_min_max"),
                     ("peak_joint_speed_rad_s", "peak_joint_speed_rad_s_max"), ("track_rms_rad", "track_rms_rad_max")):
        v = res.get(key)
        if v is None or float(v) > float(rules[lim]):
            why.append(f"{key} {v} > {rules[lim]}")
    return why


def card_block(skill: str) -> dict:
    """The card's posture block (R50): which posture, its definition's version and hash, the skill's command meaning,
    limits and pass rule, so a robot-side runner can enforce the same limits."""
    sd = skill_def(skill)
    name = posture_of(skill)
    block = {"name": name, "posture_version": load()["posture_version"], "postures_sha256": postures_sha256()}
    if sd:
        block.update({"skill": skill, "skill_sha256": skill_sha256(skill),
                      "command_meaning": dict(sd["command"]["meaning"]),
                      "limits": dict(sd["limits"]), "pass": pass_rules(skill),
                      "termination": termination(name), "corners": list(posture_def(name)["corners"]),
                      "not_applicable": sorted(not_applicable(name))})
    return block


# ---------------------------------------------------------------------------------------------------- model + reset
def add_to_spec(spec, posture: str, root_body: str | None = None) -> None:
    """Add what a posture needs to the training scene (after the terrain, so body 1 stays the root): for the gantry
    a mocap anchor and a weld equality holding the root body to it (pose = the anchor's; compliance weld_solref)."""
    import mujoco

    if posture in (STANDING, "supine"):
        return
    if posture != "gantry":
        raise SystemExit(f"posture {posture!r} has no model change defined")
    pd = posture_def(posture)
    root = root_body or spec.worldbody.first_body().name
    spec.worldbody.add_body(name=GANTRY_BODY, mocap=True, pos=[0.0, 0.0, 1.0])
    eq = spec.add_equality()
    eq.name = "unite_gantry_weld"
    eq.type = mujoco.mjtEq.mjEQ_WELD
    eq.objtype = mujoco.mjtObj.mjOBJ_BODY
    eq.name1 = GANTRY_BODY
    eq.name2 = root
    # anchor (0,0,0) in body2, relpose = identity: the root body's frame IS the anchor's frame
    eq.data = [0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0, 0.0]  # MuJoCo 4.1: 12 floats
    eq.solref = [float(x) for x in pd["weld_solref"]]


def anchor_mocap_id(m) -> int:
    """The gantry anchor's mocap index, or -1 when the model has none."""
    import mujoco

    bid = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_BODY, GANTRY_BODY)
    return int(m.body_mocapid[bid]) if bid >= 0 else -1


def quat_mul(a, b):
    w1, x1, y1, z1 = (float(v) for v in a)
    w2, x2, y2, z2 = (float(v) for v in b)
    return [w1 * w2 - x1 * x2 - y1 * y2 - z1 * z2, w1 * x2 + x1 * w2 + y1 * z2 - z1 * y2,
            w1 * y2 - x1 * z2 + y1 * w2 + z1 * x2, w1 * z2 + x1 * y2 - y1 * x2 + z1 * w2]


def _lowest_collision_z(m, d) -> float:
    """The lowest point of the creature's collision geoms (world AABB of each geom), floor and mocap bodies excluded."""
    import numpy as np

    low = math.inf
    for g in range(m.ngeom):
        b = int(m.geom_bodyid[g])
        if b == 0 or int(m.body_mocapid[b]) >= 0 or (int(m.geom_contype[g]) == 0 and int(m.geom_conaffinity[g]) == 0):
            continue
        half = m.geom_aabb[g, 3:6]
        rot = d.geom_xmat[g].reshape(3, 3)
        centre = d.geom_xpos[g] + rot @ m.geom_aabb[g, 0:3]
        low = min(low, float(centre[2] - np.abs(rot[2, :]) @ half))
    return low


def key_state(creature: str, posture: str) -> dict:
    """The reset pose of a posture on nominal Earth, computed once per creature (cached): qpos (the base pose and the
    joints) and up_body, the body-frame axis that is 'up' in that pose (the upright reward and the supine roll check
    read it). standing: the keyframe. gantry: the keyframe raised hang_clearance_m (the anchor sits there). supine: the
    keyframe on its back, dropped and settled."""
    key = ("key", creature, posture)
    if key in _CACHE:
        return _CACHE[key]
    import mujoco
    import numpy as np
    import unite_eval as E

    m, c = E._build_eval_model(creature, posture=posture)
    d = mujoco.MjData(m)
    mujoco.mj_resetData(m, d)
    if m.nkey > 0:
        mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)
    pd = posture_def(posture)
    up = np.array([0.0, 0.0, 1.0])
    if posture == "gantry":
        d.qpos[2] += float(pd["hang_clearance_m"])
    elif posture == "supine":
        half = -0.25 * math.pi  # -90 deg about the body y axis: the chest faces up, the head points to -x
        d.qpos[3:7] = quat_mul(d.qpos[3:7], [math.cos(half), 0.0, math.sin(half), 0.0])
        mujoco.mj_forward(m, d)
        d.qpos[2] -= _lowest_collision_z(m, d) - float(pd["drop_clearance_m"])
        mujoco.mj_forward(m, d)
        jm = E._joint_maps(m, c)
        for ri, ai in jm["act"].items():
            d.ctrl[ai] = jm["default"][ri]
        for _ in range(int(round(float(pd["settle_s"]) / m.opt.timestep))):
            mujoco.mj_step(m, d)
        d.qvel[:] = 0.0
        rot = np.asarray(d.xmat[1]).reshape(3, 3)
        up = rot.T @ np.array([0.0, 0.0, 1.0])
    elif posture != STANDING:
        raise SystemExit(f"posture {posture!r} has no reset pose defined")
    st = {"qpos": d.qpos.copy(), "up_body": up / max(1e-9, float(np.linalg.norm(up)))}
    _CACHE[key] = st
    return st


def place_anchor(m, d, mocap_id: int) -> None:
    """Put the gantry anchor at the root body's current pose (call after the reset pose is written)."""
    if mocap_id >= 0:
        d.mocap_pos[mocap_id] = d.qpos[0:3]
        d.mocap_quat[mocap_id] = d.qpos[3:7]


# ---------------------------------------------------------------------------------------------------- shared maths
# Every function below takes xp = numpy or torch and arrays/tensors with a leading batch axis, so the CPU env (batch 1),
# the eval and the GPU env compute the same numbers with the same code.
def _profile(name: str, u, xp):
    if name == "bump":
        return 0.5 * (1.0 - xp.cos(2.0 * math.pi * u))
    if name == "sine":
        return xp.sin(2.0 * math.pi * u)
    if name == "wave2":
        return xp.sin(4.0 * math.pi * u)
    if name == "plateau":
        r = PLATEAU_RAMP
        up = 0.5 * (1.0 - xp.cos(math.pi * u / r))
        down = 0.5 * (1.0 - xp.cos(math.pi * (1.0 - u) / r))
        return xp.where(u < r, up, xp.where(u > 1.0 - r, down, u * 0.0 + 1.0))
    raise SystemExit(f"unknown motion profile {name!r}")


class Motion:
    """A posture skill's reference motion over the creature's roles: delta(phase, cmd) is the joint offset from the
    rest (default) pose, per role, for a batch."""

    def __init__(self, skill: str, roles: list[str]):
        sd = skill_def(skill)
        if sd is None:
            raise SystemExit(f"{skill!r} is not a posture skill")
        self.skill, self.n_roles = skill, len(roles)
        mo = sd["motion"]
        self.amp_col = mo.get("amplitude_from")
        self.variants = []
        for v in mo["variants"]:
            terms = []
            for role, parts in v["terms"].items():
                if role not in roles:
                    raise SystemExit(f"{skill}: role {role!r} is not in this creature's socket")
                for prof, amp, u0, u1 in parts:
                    if prof not in PROFILES:  # fail at load, not mid-training
                        raise SystemExit(f"{skill}: unknown motion profile {prof!r}; known: {PROFILES}")
                    terms.append((roles.index(role), prof, float(amp), float(u0), float(u1)))
            self.variants.append((v.get("when"), terms))
        self.moving_roles = sorted({t[0] for _w, terms in self.variants for t in terms})

    def delta(self, phase, cmd, xp):
        zero = xp.zeros_like(phase)
        cols = [zero] * self.n_roles
        amp = xp.clip(cmd[:, self.amp_col], 0.0, 1.0) if self.amp_col is not None else zero + 1.0
        for when, terms in self.variants:
            if when is None:
                sel = zero + 1.0
            else:
                c = cmd[:, int(when["cmd"])]
                sel = xp.where((c >= float(when["min"])) & (c < float(when["max"])), zero + 1.0, zero)
            for ri, prof, a, u0, u1 in terms:
                u = xp.clip((phase - u0) / (u1 - u0), 0.0, 1.0)
                cols[ri] = cols[ri] + sel * amp * a * _profile(prof, u, xp)
        return xp.stack(cols, -1)


def cmd_active(cmd, xp):
    """A command at or above role_obs's 0.1 norm runs the clock (below it the skill holds the rest pose)."""
    return ((cmd * cmd).sum(-1)) ** 0.5 >= ACTIVE_CMD_NORM


def advance_phase(phase, cmd, dt: float, xp):
    """The posture clock: the phase advances at cmd[0] Hz while the command is active, sits at 0 while still.
    Returns (new phase, wrapped): a new command is latched only when wrapped (or while still)."""
    active = cmd_active(cmd, xp)
    new = phase + dt * cmd[:, 0]
    wrapped = active & (new >= 1.0)
    new = xp.where(wrapped, new - 1.0, new)
    new = xp.where(active, new, new * 0.0)
    return new, wrapped


def move_mask(motion: Motion, tracked_roles) -> list[float]:
    """1.0 for each tracked role the skill moves, else 0.0; all 1.0 for a hold skill (it moves nothing)."""
    mv = set(motion.moving_roles)
    mask = [1.0 if int(ri) in mv else 0.0 for ri in tracked_roles]
    return mask if any(mask) else [1.0] * len(mask)


def command_move_mask(motion: Motion, tracked_roles, cmd, static, xp):
    """move_mask per row (B, J): 1.0 for the tracked roles THIS command moves. A skill with several variants (arm_wave:
    right or left arm; leg_swing: pitch, roll or yaw) moves only one variant's joints at a time; scoring task_track
    over every variant's joints let the idle ones (error 0) halve the error of the moving ones, so a brain that
    raised the arm and never waved the elbow kept most of the reward (found 2026-12-05: every r1_arm_wave brain
    v1-v10 had an elbow error of 0.18-0.20 rad on a 0.35 rad wave). The idle joints are scored by task_hold instead.
    A still command, or one no variant selects, keeps the static mask (static = move_mask(...) as an xp array)."""
    zero = cmd[:, 0] * 0.0
    cols = {}
    for when, terms in motion.variants:
        if when is None:
            sel = zero + 1.0
        else:
            c = cmd[:, int(when["cmd"])]
            sel = xp.where((c >= float(when["min"])) & (c < float(when["max"])), zero + 1.0, zero)
        for ri in {t[0] for t in terms}:
            cols[ri] = xp.maximum(cols[ri], sel) if ri in cols else sel
    mask = xp.stack([cols.get(int(ri), zero) for ri in tracked_roles], -1)
    full = mask * 0.0 + static
    use = (mask.sum(-1) > 0) & cmd_active(cmd, xp)
    return xp.where(use[:, None], mask, full)


def task_terms(q, qd, q_ref, force_frac, limits: dict, mmask, xp) -> dict:
    """The posture task_* terms (postures.json task_weights) for tracked joints q (B, J), joint speeds qd (B, J),
    reference q_ref (B, J), |actuator force| / limit (B, U) and mmask = move_mask (J,) or command_move_mask (B, J).
    task_track scores the joints the skill moves (a mean over every joint would hide them), task_hold the others
    (stay at rest)."""
    tw = load()["task_weights"]
    sq = (q - q_ref) ** 2
    mm = mmask if len(mmask.shape) == 2 else mmask[None, :]  # (J,) for every row, or (B, J) from command_move_mask
    n_move = mm.sum(-1)
    n_hold = float(mm.shape[-1]) - n_move
    err_move = (sq * mm).sum(-1) / xp.clip(n_move, 1.0, None)
    err_hold = (sq * (1.0 - mm)).sum(-1) / xp.clip(n_hold, 1.0, None)
    soft_v = 0.80 * float(limits["max_joint_speed_rad_s"])
    over_v = xp.clip(xp.abs(qd) - soft_v, 0.0, float(tw["speed_excess_cap"]))
    cap = float(limits["max_torque_frac"])
    soft_cap = 0.65 * cap
    over_t = xp.clip((force_frac - soft_cap) / (1.0 - soft_cap), 0.0, None)
    fine = xp.exp(-err_move / float(tw["track_sigma2"]))
    coarse = xp.exp(-err_move / 0.5)
    return {"task_track": float(tw["task_track"]) * (0.90 * fine + 0.10 * coarse),
            "task_hold": float(tw["task_hold"]) * xp.exp(-err_hold / float(tw["hold_sigma2"])),
            "task_joint_speed": float(tw["task_joint_speed"]) * (over_v * over_v).sum(-1),
            "task_torque_cap": 10.0 * float(tw["task_torque_cap"]) * (over_t * over_t).sum(-1)}


def up_score(g_body, up_body, xp):
    """How 'up' the posture's up axis is: up_body . (-g_unit) per row (1 = exactly the reset orientation's up)."""
    return -(g_body * up_body).sum(-1)


def terminated(posture: str, up, drift, xp):
    """The posture termination (no fall rule): gantry - anchor drift; supine - rolled/sat up. Non-finite is the
    caller's (as for standing)."""
    t = termination(posture)
    if posture == "gantry":
        return drift > float(t["anchor_drift_max_m"])
    if posture == "supine":
        return up < float(t["up_min"])
    raise SystemExit(f"posture {posture!r} has no termination")


def peak_reference_speed(skill: str, roles: list[str], dt: float = 0.002) -> float:
    """The largest joint speed of the reference itself at the fastest, fullest command (finite differences): the
    skill's declared max_joint_speed must leave room above it."""
    import numpy as np

    sd = skill_def(skill)
    mo = Motion(skill, roles)
    cmd_def = sd["command"]
    best = 0.0
    for vy in sorted({*cmd_def["vy"], 0.0, 0.5, -0.5, 1.0, -1.0}):
        for wz in sorted({*cmd_def["wz"], 0.0, 0.75, -0.75}):
            if not (cmd_def["vy"][0] <= vy <= cmd_def["vy"][1] and cmd_def["wz"][0] <= wz <= cmd_def["wz"][1]):
                continue
            f = float(cmd_def["vx"][1])
            if f <= 0.0:
                continue
            n = int(round(1.0 / (f * dt))) + 1
            ph = np.linspace(0.0, 1.0, n)
            cmd = np.tile([f, vy, wz], (n, 1))
            d = mo.delta(ph, cmd, np)
            best = max(best, float(np.abs(np.diff(d, axis=0)).max() / dt))
    return best


# ---------------------------------------------------------------------------------------------------- eval
def evaluate_posture_policy(policy: Path, creature: str, skill: str, *, episodes: int = 20, episode_s: float = 10.0,
                            seed: int = 100, smoke: bool = False) -> dict:
    """The posture certification (R50): the posture's corners (the envelope's own specs, only those that apply), the
    posture reset, the skill's command clock, and per corner terminations/min (reported as falls_per_min), base
    velocity error against 0, peak torque fraction, joint-limit hits, peak joint speed and tracking RMS. A corner
    passes the posture rule of the skill (pass_rules)."""
    from collections import deque

    import check_training as T
    import mujoco
    import numpy as np
    import onnxruntime as ort
    import role_obs as RO
    import unite_eval as E

    env_def = T.load_envelope()
    if not smoke and episodes < int(env_def["eval"]["episodes_min"]):
        raise SystemExit(f"unite_eval: episodes={episodes} < envelope minimum {env_def['eval']['episodes_min']}")
    posture = posture_of(skill)
    m, c = E._build_eval_model(creature, posture=posture)
    d = mujoco.MjData(m)
    ro = RO.RoleObs(c)
    jm = E._joint_maps(m, c)
    control_dt = float(c["physics"]["control_dt"])
    decimation = int(c["physics"]["decimation"])
    steps_per_ep = max(1, int(round(episode_s / control_dt)))
    loco = L.resolve_locomotion(c, env_def)
    noise_std = env_def["obs_noise_min_std"]
    rules = pass_rules(skill)
    sd = skill_def(skill)
    motion = Motion(skill, jm["roles"])
    ks = key_state(creature, posture)
    anchor = anchor_mocap_id(m)
    q_ri = np.array(sorted(jm["qpos"]), dtype=np.int64)
    q_ri = q_ri[jm["mask"][q_ri] != 0]
    v_adr = np.array([jm["qvel"][ri] for ri in q_ri], dtype=np.int64)
    # tracking is scored on the joints the skill moves (all tracked joints for a hold skill): an average over every
    # joint would let a brain that never moves pass
    s_ri = np.array([ri for ri in q_ri if ri in set(motion.moving_roles)] or list(q_ri), dtype=np.int64)
    s_adr = np.array([jm["qpos"][ri] for ri in s_ri], dtype=np.int64)

    base_friction, base_mass = m.geom_friction.copy(), m.body_mass.copy()
    base_forcerange, base_gravity = m.actuator_forcerange.copy(), m.opt.gravity.copy()
    sess = ort.InferenceSession(str(policy), providers=["CPUExecutionProvider"])
    inp_name = sess.get_inputs()[0].name
    rng = np.random.default_rng(seed)

    def reset():
        mujoco.mj_resetData(m, d)
        d.qpos[:] = ks["qpos"]
        for ri, qp in jm["qpos"].items():
            d.qpos[qp] = jm["default"][ri] + float(rng.normal(0.0, 0.02))
        place_anchor(m, d, anchor)
        mujoco.mj_forward(m, d)

    results = {}
    for corner_name, spec in corners(posture, env_def).items():
        cfg = E._apply_corner(m, base_friction, base_mass, base_forcerange, base_gravity, spec, rng,
                              size_scale=loco["size_scale"])
        delay_steps = int(round(cfg["latency_ms"] / (control_dt * 1000.0)))
        falls = limit_hits = 0
        err_sum, err_n, trk_sum, trk_n = 0.0, 0, 0.0, 0
        peak_torque = peak_speed = 0.0
        for _ep in range(episodes):
            reset()
            prev_act = np.zeros(len(jm["roles"]), dtype=np.float32)
            act_queue = deque([prev_act.copy() for _ in range(delay_steps + 1)], maxlen=delay_steps + 1)
            prev_hit = np.zeros(len(jm["roles"]), dtype=bool)
            since_reset = 0.0
            cmd = E.sample_command(skill, rng)[None, :]
            phase = np.zeros(1)
            for _step in range(steps_per_ep):
                jp = {jn: float(d.qpos[jm["qpos"][ri]]) for ri, jn in jm["jnt"].items()}
                jv = {jn: float(d.qvel[jm["qvel"][ri]]) for ri, jn in jm["jnt"].items()}
                quat, angvel = d.qpos[3:7].copy(), d.qvel[3:6].copy()
                if cfg["noise_on"]:
                    for jn in jp:
                        jp[jn] += float(rng.normal(0.0, noise_std["joint_pos_rel"]))
                    for jn in jv:
                        jv[jn] += float(rng.normal(0.0, noise_std["joint_vel"]))
                    angvel = angvel + cfg["gyro_bias"] + rng.normal(0.0, noise_std["base_ang_vel"], size=3)
                obs = ro.build(joint_pos=jp, joint_vel=jv, pelvis_quat=quat, pelvis_angvel=angvel,
                               prev_action=prev_act, command=cmd[0], gait_phase=float(phase[0]))
                gs = ro.slots["projected_gravity"][0]
                obs[gs:gs + 3] = E.gravity_in_body(quat, m.opt.gravity).astype(np.float32)
                if cfg["noise_on"]:
                    obs[gs:gs + 3] += rng.normal(0.0, noise_std["projected_gravity"], size=3).astype(np.float32)
                raw = sess.run(None, {inp_name: obs.reshape(1, -1).astype(np.float32)})[0].reshape(-1)
                act_queue.append(raw.copy())
                applied = act_queue[0]
                prev_act = raw.astype(np.float32)
                for ri, ai in jm["act"].items():
                    if jm["mask"][ri] == 0:
                        d.ctrl[ai] = jm["default"][ri]
                    else:
                        a = float(np.clip(applied[ri], jm["clip_lo"], jm["clip_hi"]))
                        d.ctrl[ai] = float(np.clip(jm["default"][ri] + a * jm["scale"][ri], jm["soft_lo"][ri],
                                                   jm["soft_hi"][ri]))
                for _ in range(decimation):
                    mujoco.mj_step(m, d)
                since_reset += control_dt
                phase, _wrapped = advance_phase(phase, cmd, control_dt, np)

                if m.nu > 0:
                    flim = np.maximum(np.abs(m.actuator_forcerange[:, 1]), 1e-3)
                    peak_torque = max(peak_torque, float(np.max(np.abs(d.actuator_force) / flim)))
                cur_hit = np.zeros(len(jm["roles"]), dtype=bool)
                for ri, qp in jm["qpos"].items():
                    q = float(d.qpos[qp])
                    cur_hit[ri] = q <= jm["hard_lo"][ri] + 0.01 or q >= jm["hard_hi"][ri] - 0.01
                limit_hits += int(np.sum(cur_hit & ~prev_hit))
                prev_hit = cur_hit

                g_body = E.gravity_in_body(d.qpos[3:7], m.opt.gravity)[None, :]
                up = up_score(g_body, ks["up_body"][None, :], np)
                drift = np.array([float(np.linalg.norm(d.qpos[0:3] - d.mocap_pos[anchor]))]) if anchor >= 0 \
                    else np.zeros(1)
                ended = bool(terminated(posture, up, drift, np)[0]) or not np.isfinite(d.qpos).all()
                if not ended and since_reset >= E.SETTLE_S:
                    err_sum += math.hypot(float(d.qvel[0]), float(d.qvel[1]))  # the base target is 0
                    err_n += 1
                    q_ref = np.clip(jm["default"][s_ri] + motion.delta(phase, cmd, np)[0, s_ri],
                                    jm["soft_lo"][s_ri], jm["soft_hi"][s_ri])
                    trk_sum += float(np.mean((d.qpos[s_adr] - q_ref) ** 2))
                    trk_n += 1
                    peak_speed = max(peak_speed, float(np.max(np.abs(d.qvel[v_adr]))))
                if ended:
                    falls += 1
                    reset()
                    prev_act[:] = 0.0
                    since_reset = 0.0
                    phase = np.zeros(1)
        minutes = max(1e-6, episodes * steps_per_ep * control_dt / 60.0)
        res = {
            "episodes": int(episodes),
            "falls_per_min": round(falls / minutes, 4),
            "lin_vel_err_mps": round(err_sum / max(err_n, 1), 4),
            "peak_torque_frac": round(peak_torque, 4),
            "joint_limit_hits_per_min": round(limit_hits / minutes, 4),
            "peak_joint_speed_rad_s": round(peak_speed, 4),
            "track_rms_rad": round(math.sqrt(trk_sum / max(trk_n, 1)), 4),
            "falls": int(falls),
            "sim_minutes": round(minutes, 3),
            "posture": posture,
        }
        res["pass"] = not corner_passes(res, rules)
        results[corner_name] = res
        print(f"  {corner_name:13s} {'PASS' if res['pass'] else 'FAIL'}  ends/min={res['falls_per_min']:.2f}  "
              f"base_vel={res['lin_vel_err_mps']:.3f}  torque={res['peak_torque_frac']:.2f}  "
              f"speed={res['peak_joint_speed_rad_s']:.2f}  track={res['track_rms_rad']:.3f}  "
              f"limit_hits/min={res['joint_limit_hits_per_min']:.2f}", flush=True)
    _ = sd
    return results


# ---------------------------------------------------------------------------------------------------- selftest
def selftest() -> int:
    import tempfile

    import numpy as np
    import unite_eval as E

    ok = True

    def check(label, cond, detail=""):
        nonlocal ok
        ok &= bool(cond)
        print(f"  {label:58s} {'PASS' if cond else 'FAIL'}  {detail}")

    c = json.loads((L.CREATURES / "unitree_r1_a5" / "contract.json").read_text(encoding="utf-8"))
    roles = list(c["roles"]["canonical_order"])
    defs = load()
    check("posture_version 3, three postures", defs["posture_version"] == 3
          and set(defs["postures"]) == {STANDING, "gantry", "supine"})
    # every skill: known posture, reference starts and ends at rest, its own speed under the declared cap
    for sid, sd in defs["skills"].items():
        mo = Motion(sid, roles)
        cmd = np.array([[sd["command"]["vx"][1], sd["command"]["vy"][1], sd["command"]["wz"][1]]])
        d0 = np.abs(mo.delta(np.zeros(1), cmd, np)).max()
        d1 = np.abs(mo.delta(np.ones(1), cmd, np)).max()
        pk = peak_reference_speed(sid, roles)
        cap = float(sd["limits"]["max_joint_speed_rad_s"])
        check(f"{sid}: rest at phase 0/1, ref speed {pk:.2f} <= 0.9 x cap {cap}",
              d0 < 1e-9 and d1 < 1e-9 and pk <= 0.9 * cap + 1e-9 and sd["posture"] in defs["postures"])
        # the reference stays inside the soft joint limits (the action map would clip it otherwise)
        jm_lo = {j["role"]: j for j in c["morphology"]["joints"] if j.get("role")}
        worst = 0.0
        for ph in np.linspace(0, 1, 201):
            for vy in (sd["command"]["vy"][0], sd["command"]["vy"][1], 0.0):
                for wz in (sd["command"]["wz"][0], sd["command"]["wz"][1], 0.0):
                    dd = mo.delta(np.array([ph]), np.array([[sd["command"]["vx"][1], vy, wz]]), np)[0]
                    for ri, r in enumerate(roles):
                        j = jm_lo.get(r)
                        if j is None or dd[ri] == 0.0:
                            continue
                        lo, hi = j.get("limits") or j["range"]
                        mid, half = 0.5 * (lo + hi), 0.5 * (hi - lo) * float(c["action"]["soft_limit_factor"])
                        q = float(j["default"]) + dd[ri]
                        worst = max(worst, (mid - half) - q, q - (mid + half))
        check(f"{sid}: reference inside the soft joint limits", worst <= 0.0, f"(worst excess {worst:.3f} rad)")

    # numpy vs torch (CPU): the same maths for the CPU env and the GPU env
    try:
        import torch
    except ImportError:
        torch = None
    if torch is not None:
        rng = np.random.default_rng(0)
        B = 64
        ph = rng.random(B)
        for sid in defs["skills"]:
            sd = defs["skills"][sid]["command"]
            cmd = np.stack([rng.uniform(*sd["vx"], B), rng.uniform(*sd["vy"], B), rng.uniform(*sd["wz"], B)], -1)
            cmd[::5] = 0.0
            mo = Motion(sid, roles)
            a = mo.delta(ph, cmd, np)
            b = mo.delta(torch.as_tensor(ph), torch.as_tensor(cmd), torch).numpy()
            p1, w1 = advance_phase(ph, cmd, 0.02, np)
            p2, w2 = advance_phase(torch.as_tensor(ph), torch.as_tensor(cmd), 0.02, torch)
            q, qd, qr = rng.normal(0, .3, (B, 24)), rng.normal(0, 3, (B, 24)), rng.normal(0, .3, (B, 24))
            ff = rng.uniform(0, 1, (B, 26))
            lim = defs["skills"][sid]["limits"]
            mm = np.asarray(move_mask(mo, range(1, 25)))
            t1 = task_terms(q, qd, qr, ff, lim, mm, np)
            tq, tqd, tqr, tff, tmm = (torch.as_tensor(x) for x in (q, qd, qr, ff, mm))
            t2 = task_terms(tq, tqd, tqr, tff, lim, tmm, torch)
            cm1 = command_move_mask(mo, range(1, 25), cmd, mm, np)
            cm2 = command_move_mask(mo, range(1, 25), torch.as_tensor(cmd), tmm, torch)
            t3 = task_terms(q, qd, qr, ff, lim, cm1, np)
            t4 = task_terms(tq, tqd, tqr, tff, lim, cm2, torch)
            cm_diff = max(float(np.abs(cm1 - cm2.numpy()).max()),
                          max(float(np.abs(t3[k] - t4[k].numpy()).max()) for k in t3))
            check(f"{sid}: per-command move mask, numpy == torch, never wider than the skill's own",
                  cm_diff < 1e-9 and bool((cm1 <= mm[None, :] + 1e-12).all()) and bool((cm1.sum(-1) > 0).all()),
                  f"(max diff {cm_diff:.1e}, {cm1.sum(-1).min():.0f}-{cm1.sum(-1).max():.0f} of {mm.sum():.0f} joints)")
            diff = max(float(np.abs(a - b).max()), float(np.abs(p1 - p2.numpy()).max()),
                       float(np.abs(w1 ^ w2.numpy()).max()),
                       max(float(np.abs(t1[k] - t2[k].numpy()).max()) for k in t1))
            check(f"{sid}: numpy == torch (reference, clock, task terms)", diff < 1e-9, f"(max diff {diff:.1e})")
    else:
        print("  (torch not installed: numpy vs torch skipped)")

    # the clock: still -> phase 0; active -> wraps; a still command never wraps
    p, w = advance_phase(np.array([0.99, 0.5, 0.3]), np.array([[1.0, 0, 0], [0.5, 0, 0], [0.0, 0, 0]]), 0.02, np)
    check("clock wraps at 1, holds 0 while still", abs(p[0] - 0.01) < 1e-12 and w[0] and not w[1] and p[2] == 0.0
          and not w[2])

    # poses: gantry feet clear of the floor and held; supine on its back, low, settled
    import mujoco

    for posture in ("gantry", "supine"):
        ks = key_state("unitree_r1_a5", posture)
        m, _c = E._build_eval_model("unitree_r1_a5", posture=posture)
        d = mujoco.MjData(m)
        d.qpos[:] = ks["qpos"]
        place_anchor(m, d, anchor_mocap_id(m))
        mujoco.mj_forward(m, d)
        low = _lowest_collision_z(m, d)
        g_body = E.gravity_in_body(d.qpos[3:7], m.opt.gravity)
        if posture == "gantry":
            check("gantry: anchor present, feet >= 0.12 m clear", anchor_mocap_id(m) >= 0 and low >= 0.12,
                  f"(lowest {low:.3f} m)")
            jm = E._joint_maps(m, c)
            for ri, ai in jm["act"].items():
                d.ctrl[ai] = jm["default"][ri]
            for _ in range(400):  # 2 s held at the defaults: the weld holds, no contact
                mujoco.mj_step(m, d)
            drift = float(np.linalg.norm(d.qpos[0:3] - d.mocap_pos[anchor_mocap_id(m)]))
            check("gantry: 2 s on the weld, drift < 1 cm, no floor contact", drift < 0.01 and d.ncon == 0,
                  f"(drift {drift * 1000:.1f} mm, contacts {d.ncon})")
        else:
            up = float(up_score(g_body[None, :], ks["up_body"][None, :], np)[0])
            chest_up = -float(g_body[0])
            check("supine: lying on the back (chest up), pelvis low, up = 1", chest_up > 0.8 and d.qpos[2] < 0.3
                  and abs(up - 1.0) < 1e-6, f"(chest-up {chest_up:.2f}, pelvis z {d.qpos[2]:.3f} m)")
    std = E._build_eval_model("unitree_r1_a5")[0]
    check("standing model unchanged by postures (no gantry anchor)", anchor_mocap_id(std) == -1)

    # the posture eval on a zero (hold-default) policy: every posture corner reported, the stand-still hold passes
    with tempfile.TemporaryDirectory() as tmp:
        pol = E._zero_policy("unitree_r1_a5", Path(tmp) / "zero.onnx")
        got = {}
        for sid in ("supine_hold", "gantry_hold", "air_step"):
            res = evaluate_posture_policy(pol, "unitree_r1_a5", sid, episodes=1, episode_s=2.0, smoke=True)
            got[sid] = res
            want = corners(posture_of(sid), json.loads((L.UNITE / "training-envelope.json").read_text("utf-8")))
            check(f"posture eval {sid}: {len(res)} corners = the posture's", list(res) == list(want))
        check("supine_hold: a zero policy lies still (nominal passes)", got["supine_hold"]["nominal"]["pass"])
        check("gantry_hold: a zero policy hangs still (nominal passes)", got["gantry_hold"]["nominal"]["pass"])
    print("UNITE_POSTURE SELFTEST", "OK" if ok else "FAILED")
    return 0 if ok else 1


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--selftest", action="store_true")
    ap.add_argument("--show", help="a posture skill: its command meaning, limits, pass rule and reference speed")
    ap.add_argument("--creature", default="unitree_r1_a5")
    ap.add_argument("--record-history", nargs="?", const=str(POSTURES_PATH), metavar="POSTURES_JSON",
                    help="add a postures.json (default: the current one) to postures.history.json; run it before "
                         "editing postures.json so cards that name only that file stay checkable")
    a = ap.parse_args()
    if a.selftest:
        return selftest()
    if a.record_history:
        defs = json.loads(Path(a.record_history).read_text(encoding="utf-8"))
        hist = json.loads(HISTORY_PATH.read_text(encoding="utf-8")) if HISTORY_PATH.is_file() else {
            "_comment": "Written by tools/unite_posture.py --record-history. For each earlier postures.json (key: its "
                        "whole-file sha256, as older cards pin it in posture.postures_sha256): the fingerprint "
                        "(unite_posture.skill_sha256) of every skill it defined. A card without posture.skill_sha256 "
                        "is valid while its file's fingerprint of its skill is today's (R50). Do not hand-edit.",
            "files": {}}
        sha = postures_sha256(defs)
        hist["files"][sha] = {"posture_version": defs["posture_version"],
                              "skills": {sid: skill_sha256(sid, defs) for sid in sorted(defs["skills"])}}
        HISTORY_PATH.write_text(json.dumps(hist, indent=2) + "\n", encoding="utf-8")
        print(f"recorded postures v{defs['posture_version']} {sha[:16]}... ({len(defs['skills'])} skills) in "
              f"{HISTORY_PATH.name}")
        return 0
    if a.show:
        c = json.loads((L.CREATURES / a.creature / "contract.json").read_text(encoding="utf-8"))
        roles = list(c["roles"]["canonical_order"])
        print(json.dumps({**card_block(a.show), "reference_peak_speed_rad_s":
                          round(peak_reference_speed(a.show, roles), 3)}, indent=2))
        return 0
    ap.print_help()
    return 0


if __name__ == "__main__":
    sys.exit(main())
