"""UNITE app scenes (RULES.md R53): app objects (a basketball) and the extra inputs of an app brain.

A portable UNITE brain sees only its own body (the creature's 131 / 67 inputs). Some skills need the world: a dribble
needs the ball. An *app scene* adds those objects to the training world and appends a fixed block of extra inputs
after the contract's observation, so the brain is [n_obs + n_extra] -> [n_action]. Such a brain is an **app brain**:
trained and evaluated in UNITE like any other, on the same creature contract (interface, morphology and physics hashes
unchanged), but never portable: it loads only in the app named by its scene (`verify_policy.py --require-app`).

    python unite_app.py --selftest                       # spec checks, CPU/torch parity of every function
    python unite_app.py --probe pobasketballunreal_dribble    # home-pose geometry: hands, spot, apex reach
    python unite_app.py --tune-bounce pobasketballunreal_dribble   # bisect the ball-floor damping (FIBA rebound)

A scene is `unite/apps/<id>.json`; a catalog skill names it with `"app_scene": "<id>"`, and the trainer, the
GPU env and the eval pick it up from the skill (no extra flag). Everything below is written once, batched (B, ...),
for numpy (CPU trainer, eval, the reference an app ports) and torch (MuJoCo Warp GPU trainer) alike: `xp` is the
array module. State is a dict of (B,) / (B, k) arrays owned by the caller.

The extra inputs (heading frame = yaw of the root body, as velocity_commands; all positions relative to the root):
  [0:3]   ball - root position
  [3:6]   0.5 x (ball - root) linear velocity
  [6:9]   active hand - ball centre (closest point of the hand's collision capsule)
  [9:12]  other hand - ball centre
  [12:14] dribble spot - root (x, y)
  [14]    time since the active hand last touched the ball / lost_untouched_s, clipped to [0, 1]
  [15]    1 when the active hand has touched the ball since its last floor bounce, else 0
  [16]    highest ball-centre height since the last floor bounce / apex target
Apps rebuild exactly these (golden: `--selftest` writes nothing; parity is the app's test against this module).
"""

from __future__ import annotations

import argparse
import json
import math
import sys
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import pocontract_lib as L  # noqa: E402

UNITE = HERE.parent
APPS = UNITE / "apps"
G = 9.81
N_EXTRA = 17
OBS_NAMES = [
    "ball_rel_x",
    "ball_rel_y",
    "ball_rel_z",
    "ball_vel_rel_x",
    "ball_vel_rel_y",
    "ball_vel_rel_z",
    "hand_to_ball_x",
    "hand_to_ball_y",
    "hand_to_ball_z",
    "other_hand_to_ball_x",
    "other_hand_to_ball_y",
    "other_hand_to_ball_z",
    "spot_rel_x",
    "spot_rel_y",
    "since_touch_frac",
    "touched_this_cycle",
    "apex_frac",
]
BALL_BODY = "object_ball"  # eyes v1 (docs/EYES.md): a root body named object* is class `object`


# ------------------------------------------------------------------------------------------------------ scene files
def scene_path(app_id: str) -> Path:
    return APPS / f"{app_id}.json"


def load(app_id: str) -> dict:
    p = scene_path(app_id)
    if not p.is_file():
        raise SystemExit(f"unite_app: no app scene {p}")
    spec = json.loads(p.read_text(encoding="utf-8"))
    if spec.get("id") != app_id:
        raise SystemExit(f"unite_app: {p.name} has id {spec.get('id')!r}, expected {app_id!r}")
    if list(spec["obs"]["names"]) != OBS_NAMES:
        raise SystemExit(f"unite_app: {p.name} obs.names differ from unite_app.OBS_NAMES (the inputs are fixed code)")
    spec["_sha256"] = L.fingerprint(spec)  # the scene's content (comments left out), not the file's bytes
    return spec


def card_block(app_id: str) -> dict:
    """What a training card and a sidecar record about the scene (verify_policy reads n_extra and app)."""
    s = load(app_id)
    return {
        "id": s["id"],
        "app": s["app"],
        "n_extra": N_EXTRA,
        "obs_names": OBS_NAMES,
        "scene_sha256": s["_sha256"],
        "path": f"PoPunkouterSoftware/unite/apps/{app_id}.json",
    }


# ------------------------------------------------------------------------------------------------------ model
def add_to_spec(spec, app: dict) -> None:
    """Append the ball (free body, last in the world, so the creature's qpos/qvel addresses do not move), its explicit
    contact pairs (condim 3, inside the envelope's world_limits) and the matching excludes (an explicit pair replaces
    the dynamic contact; without the exclude both would act). Every keyframe gets the ball's 7 qpos / 6 qvel."""
    import mujoco

    b = app["ball"]
    r = float(b["radius"])
    old_nq = None
    try:
        probe = spec.copy().compile()
        old_nq, old_nv = probe.nq, probe.nv
    except Exception:  # noqa: BLE001 - only used to size keyframes
        old_nv = None
    body = spec.worldbody.add_body(name=BALL_BODY, pos=[0.0, 0.0, 3.0])
    body.add_freejoint(name=BALL_BODY)
    body.add_geom(
        name=BALL_BODY,
        type=mujoco.mjtGeom.mjGEOM_SPHERE,
        size=[r, 0.0, 0.0],
        mass=float(b["mass"]),
        condim=3,
        friction=[float(b["friction"]), 0.005, 0.0001],
        rgba=[0.85, 0.42, 0.12, 1.0],
    )
    fc = b["floor_contact"]
    spec.add_pair(
        name="ball_floor",
        geomname1=BALL_BODY,
        geomname2=app["floor_geom"],
        condim=3,
        friction=[float(fc["friction"])] * 2 + [0.005, 0.0001, 0.0001],
        solref=[float(v) for v in fc["solref"]],
        solimp=[float(v) for v in fc["solimp"]],
    )
    spec.add_exclude(bodyname1=BALL_BODY, bodyname2="world")
    hc = b["hand_contact"]
    for side in ("left", "right"):
        h = app["hands"][side]
        spec.add_pair(
            name=f"ball_hand_{side}",
            geomname1=BALL_BODY,
            geomname2=h["geom"],
            condim=3,
            friction=[float(hc["friction"])] * 2 + [0.005, 0.0001, 0.0001],
            solref=[float(v) for v in hc["solref"]],
            solimp=[float(v) for v in hc["solimp"]],
        )
        spec.add_exclude(bodyname1=BALL_BODY, bodyname2=h["body"])
    for key in spec.keys:
        q = list(key.qpos)
        if old_nq is not None and len(q) == old_nq:
            key.qpos = q + [0.0, 0.0, 3.0, 1.0, 0.0, 0.0, 0.0]
        v = list(key.qvel)
        if old_nv is not None and len(v) == old_nv:
            key.qvel = v + [0.0] * 6


class AppScene:
    """Index maps and the task's numbers for one compiled model."""

    def __init__(self, m, app: dict):
        import mujoco

        self.app = app
        self.id = app["id"]
        self.n_extra = N_EXTRA
        b = app["ball"]
        self.r = float(b["radius"])
        self.ball_body = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_BODY, BALL_BODY)
        j = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_JOINT, BALL_BODY)
        if self.ball_body < 0 or j < 0:
            raise SystemExit("unite_app: the model has no ball (build it with unite_eval._build_eval_model(app=...))")
        self.bq = int(m.jnt_qposadr[j])
        self.bv = int(m.jnt_dofadr[j])
        if self.bq != m.nq - 7:
            raise SystemExit("unite_app: the ball must be the last free joint (creature addresses would move)")
        t = app["task"]
        self.active = t["hand"]
        self.other = "left" if self.active == "right" else "right"
        self.hand_body, self.hand_p0, self.hand_p1, self.hand_rad = {}, {}, {}, {}
        for side in ("left", "right"):
            h = app["hands"][side]
            bid = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_BODY, h["body"])
            gid = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_GEOM, h["geom"])
            if bid < 0 or gid < 0 or int(m.geom_bodyid[gid]) != bid:
                raise SystemExit(f"unite_app: hand {side}: geom {h['geom']} is not on body {h['body']}")
            if int(m.geom_type[gid]) != int(mujoco.mjtGeom.mjGEOM_CAPSULE):
                raise SystemExit(f"unite_app: hand {side}: {h['geom']} must be a capsule")
            rot = np.zeros(9)
            mujoco.mju_quat2Mat(rot, m.geom_quat[gid])
            axis = rot.reshape(3, 3)[:, 2] * float(m.geom_size[gid][1])
            self.hand_body[side] = bid
            self.hand_p0[side] = np.asarray(m.geom_pos[gid] - axis, dtype=np.float64)
            self.hand_p1[side] = np.asarray(m.geom_pos[gid] + axis, dtype=np.float64)
            self.hand_rad[side] = float(m.geom_size[gid][0])
        self.apex = float(t["apex_m"])
        self.band = (float(t["apex_band_m"][0]), float(t["apex_band_m"][1]))
        self.spot = (float(t["spot_m"][0]), float(t["spot_m"][1]))
        self.spot_r = float(t["spot_radius_m"])
        self.lost_h = float(t["lost_horizontal_m"])
        self.lost_s = float(t["lost_untouched_s"])
        self.drift_max = float(t["drift_max_m"])
        self.drift_free = float(t["drift_free_m"])
        self.spawn_h = (float(t["spawn_height_m"][0]), float(t["spawn_height_m"][1]))
        self.touch_tol = float(t["touch_tolerance_m"])
        self.assist_prob = float(t.get("assist_prob", 0.0))
        self.assist_off = tuple(float(v) for v in t.get("assist_offset_m", (0.0, 0.0)))
        self.w = {k: float(v) for k, v in app["reward"].items() if not k.startswith("_")}
        # the active hand's capsule centre at the keyframe, relative to the root in its heading frame: where an assist
        # spawn puts the ball (the reset pose is the keyframe + 0.03 rad joint noise, so this is where the hand is)
        d = mujoco.MjData(m)
        if m.nkey:
            mujoco.mj_resetDataKeyframe(m, d, 0)
        mujoco.mj_forward(m, d)
        a, b = self._hand_seg(np, d.xpos[None], d.xquat[None], self.active)
        yaw = self._yaw(np, d.qpos[None, 3:7])
        self.hand_home = self._to_heading(np, 0.5 * (a + b) - d.qpos[None, 0:3], np.cos(yaw), np.sin(yaw))[0]

    # ---------------------------------------------------------------------------------------------- helpers
    @staticmethod
    def _yaw(xp, quat):
        w, x, y, z = quat[:, 0], quat[:, 1], quat[:, 2], quat[:, 3]
        return (
            xp.arctan2(2.0 * (w * z + x * y), 1.0 - 2.0 * (y * y + z * z))
            if xp is np
            else xp.atan2(2.0 * (w * z + x * y), 1.0 - 2.0 * (y * y + z * z))
        )

    @staticmethod
    def _to_heading(xp, v, c, s):
        """World vectors (B, 3) into the heading frame (rotate by -yaw)."""
        return xp.stack([c * v[:, 0] + s * v[:, 1], -s * v[:, 0] + c * v[:, 1], v[:, 2]], -1)

    @staticmethod
    def _qmat(xp, q):
        """Unit quaternions (B, 4) wxyz -> rotation matrices (B, 3, 3)."""
        w, x, y, z = q[:, 0], q[:, 1], q[:, 2], q[:, 3]
        r = [
            1 - 2 * (y * y + z * z),
            2 * (x * y - w * z),
            2 * (x * z + w * y),
            2 * (x * y + w * z),
            1 - 2 * (x * x + z * z),
            2 * (y * z - w * x),
            2 * (x * z - w * y),
            2 * (y * z + w * x),
            1 - 2 * (x * x + y * y),
        ]
        return xp.stack(r, -1).reshape(-1, 3, 3)

    def _hand_seg(self, xp, xpos, xquat, side):
        """Closest-point segment of a hand capsule in world (B, 3) x2."""
        bid = self.hand_body[side]
        p, R = xpos[:, bid], self._qmat(xp, xquat[:, bid])
        p0 = (
            xp.asarray(self.hand_p0[side])
            if xp is np
            else xp.as_tensor(self.hand_p0[side], dtype=p.dtype, device=p.device)
        )
        p1 = (
            xp.asarray(self.hand_p1[side])
            if xp is np
            else xp.as_tensor(self.hand_p1[side], dtype=p.dtype, device=p.device)
        )
        a = p + (R @ p0[:, None])[..., 0] if xp is np else p + (R @ p0[:, None]).squeeze(-1)
        b = p + (R @ p1[:, None])[..., 0] if xp is np else p + (R @ p1[:, None]).squeeze(-1)
        return a, b

    def _hand_to_ball(self, xp, xpos, xquat, ball, side):
        """Vector (B, 3) from the closest point of the hand capsule's axis to the ball centre, and its length minus
        the capsule radius (the gap to the hand's surface)."""
        a, b = self._hand_seg(xp, xpos, xquat, side)
        ab = b - a
        t = ((ball - a) * ab).sum(-1) / xp.clip((ab * ab).sum(-1), 1e-9, None)
        t = xp.clip(t, 0.0, 1.0)
        cp = a + t[:, None] * ab
        v = ball - cp
        return v, xp.sqrt((v * v).sum(-1)) - self.hand_rad[side]

    # ---------------------------------------------------------------------------------------------- reset
    def reset(self, xp, root_pos, root_quat, u, assist_prob: float = 0.0):
        """Ball pose for new episodes. root_pos (B, 3), root_quat (B, 4) after the reset yaw; u (B, 4) uniform [0, 1).
        The ball starts on the dribble spot at a random height, moving so that it would peak at the apex target
        (up or down at random), with the active hand credited as having touched it (a free start). With assist_prob
        (training only, task.assist_prob; the eval passes 0) it starts instead just under the active hand, rising
        slowly into it, untouched: the first touch and push are the brain's own (the legacy grandma dribble's assist
        spawn). Returns (ball_qpos (B, 7), ball_qvel (B, 6), state)."""
        yaw = self._yaw(xp, root_quat)
        c, s = xp.cos(yaw), xp.sin(yaw)
        sx, sy = self.spot
        spot = xp.stack([root_pos[:, 0] + c * sx - s * sy, root_pos[:, 1] + s * sx + c * sy], -1)
        lo, hi = self.spawn_h
        h = lo + (hi - lo) * u[:, 0]
        h = xp.clip(h, self.r + 0.02, self.apex)
        vz = xp.sqrt(xp.clip(2.0 * G * (self.apex - h), 0.0, None))
        vz = xp.where(u[:, 1] < 0.5, vz, -vz)
        zero = h * 0.0
        one = zero + 1.0
        hx, hy, hz = self.hand_home
        hx, hy = hx + self.assist_off[0], hy + self.assist_off[1]  # clear of the thigh
        assist = u[:, 3] < assist_prob
        ax = root_pos[:, 0] + c * hx - s * hy
        ay = root_pos[:, 1] + s * hx + c * hy
        az = xp.clip(root_pos[:, 2] + hz - self.r - 0.03, self.r + 0.02, None)
        x = xp.where(assist, ax, spot[:, 0])
        y = xp.where(assist, ay, spot[:, 1])
        h = xp.where(assist, az, h)
        vz = xp.where(assist, zero + 0.6, vz)
        bq = xp.stack([x, y, h, one, zero, zero, zero], -1)
        bv = xp.stack([zero, zero, vz, zero, zero, zero], -1)
        st = {
            "spot": spot,
            "spawn": root_pos[:, 0:2] * 1.0,
            "apex": h * 1.0,
            "touched": xp.where(assist, zero, one),
            "free": xp.where(assist, zero, one),  # a free start's bounce pays (a start), but the counts skip it
            "on_floor": zero * 1.0,
            "since_touch": zero * 1.0,
            "bounces": zero * 1.0,
            "clean": zero * 1.0,
            "touches": zero * 1.0,
        }
        return bq, bv, st

    @staticmethod
    def write_state(st, ids, new):
        """st[k][ids] = new[k] for every key (both backends)."""
        for k, v in new.items():
            st[k][ids] = v

    # ---------------------------------------------------------------------------------------------- observation
    def observe(self, xp, qpos, qvel, xpos, xquat, st):
        """The N_EXTRA inputs (B, 17), float64."""
        root, ball = qpos[:, 0:3], qpos[:, self.bq : self.bq + 3]
        yaw = self._yaw(xp, qpos[:, 3:7])
        c, s = xp.cos(yaw), xp.sin(yaw)
        rel = self._to_heading(xp, ball - root, c, s)
        vrel = self._to_heading(xp, qvel[:, self.bv : self.bv + 3] - qvel[:, 0:3], c, s) * 0.5
        ha, _ = self._hand_to_ball(xp, xpos, xquat, ball, self.active)
        ho, _ = self._hand_to_ball(xp, xpos, xquat, ball, self.other)
        ha = self._to_heading(xp, -ha, c, s)  # hand - ball
        ho = self._to_heading(xp, -ho, c, s)
        sp = st["spot"] - root[:, 0:2]
        spx, spy = c * sp[:, 0] + s * sp[:, 1], -s * sp[:, 0] + c * sp[:, 1]
        since = xp.clip(st["since_touch"] / self.lost_s, 0.0, 1.0)
        return (
            xp.concatenate(
                [rel, vrel, ha, ho, xp.stack([spx, spy, since, st["touched"], st["apex"] / self.apex], -1)], -1
            )
            if xp is np
            else xp.cat([rel, vrel, ha, ho, xp.stack([spx, spy, since, st["touched"], st["apex"] / self.apex], -1)], -1)
        )

    # ---------------------------------------------------------------------------------------------- step
    def update(self, xp, qpos, qvel, xpos, xquat, st, dt: float):
        """After the physics of one control step: advance the dribble state in place, return (terms dict of (B,)
        float64 named task_*, lost (B,) bool). lost ends the episode (terminated): ball out of reach, not touched for
        lost_untouched_s, or the root drifted drift_max_m from where it started."""
        w = self.w
        root, ball = qpos[:, 0:3], qpos[:, self.bq : self.bq + 3]
        vz = qvel[:, self.bv + 2]
        z = ball[:, 2]
        _, gap = self._hand_to_ball(xp, xpos, xquat, ball, self.active)
        touch = gap < (self.r + self.touch_tol)

        def f(b):  # bool -> float64 on both backends (torch.where(b, 1.0, 0.0) would be float32)
            return b.astype(np.float64) if xp is np else b.double()

        new_touch = touch & (st["touched"] < 0.5)
        st["touched"] = xp.where(touch, 1.0, st["touched"])
        st["since_touch"] = xp.where(touch, 0.0, st["since_touch"] + dt)
        st["touches"] = st["touches"] + f(new_touch & (st["free"] < 0.5))
        on_floor = z < (self.r + 0.01)
        bounce = on_floor & (st["on_floor"] < 0.5)
        st["on_floor"] = f(on_floor)
        st["apex"] = xp.where(on_floor, st["apex"], xp.maximum(st["apex"], z))
        spot_d = xp.sqrt(((ball[:, 0:2] - st["spot"]) ** 2).sum(-1))
        apex_q = xp.exp(-(((st["apex"] - self.apex) / 0.15) ** 2))
        touched = st["touched"] > 0.5
        clean = bounce & touched & (st["apex"] >= self.band[0]) & (st["apex"] <= self.band[1]) & (spot_d < self.spot_r)
        r_bounce = w["bounce"] * apex_q * f(bounce & touched)
        r_clean = w["clean"] * f(clean)
        earned = st["free"] < 0.5
        st["bounces"] = st["bounces"] + f(bounce & touched & earned)
        st["clean"] = st["clean"] + f(clean & earned)
        st["free"] = xp.where(bounce, 0.0, st["free"])
        # a bounce starts the next cycle: apex from here, and the hand has not touched it yet
        st["apex"] = xp.where(bounce, z, st["apex"])
        st["touched"] = xp.where(bounce, 0.0, st["touched"])
        # dense shaping: ball over the spot, active hand over the ball's top, a rising ball headed for the apex
        top = ball * 1.0
        top[:, 2] = top[:, 2] + self.r
        hv, _ = self._hand_to_ball(xp, xpos, xquat, top, self.active)
        hand_top = xp.sqrt((hv * hv).sum(-1))  # scored with a 0.15 m width below
        pred = z + xp.clip(vz, 0.0, None) ** 2 / (2.0 * G)
        rising = vz > 0.3
        drift = xp.sqrt(((root[:, 0:2] - st["spawn"]) ** 2).sum(-1))
        horiz = xp.sqrt(((ball[:, 0:2] - root[:, 0:2]) ** 2).sum(-1))
        lost = (horiz > self.lost_h) | (st["since_touch"] > self.lost_s) | (drift > self.drift_max)
        terms = {
            "task_ball_spot": w["spot"] * xp.exp(-((spot_d / 0.25) ** 2)),
            "task_hand_on_ball": w["hand_on_ball"] * xp.exp(-((hand_top / 0.15) ** 2)),
            "task_touch": w["touch"] * f(new_touch),
            "task_apex_pred": w["apex_pred"] * xp.exp(-(((pred - self.apex) / 0.15) ** 2)) * f(rising),
            "task_bounce": r_bounce,
            "task_clean": r_clean,
            "task_ball_high": w["ball_high"] * xp.clip(z - (self.band[1] + 0.3), 0.0, None),
            "task_drift": w["drift"] * xp.clip(drift - self.drift_free, 0.0, None),
            "task_ball_lost": w["ball_lost"] * f(lost),
        }
        return terms, lost


def reward_weights_signs() -> dict:
    """The sign each reward weight must have (checked by --selftest and the card)."""
    return {
        "spot": "+",
        "hand_on_ball": "+",
        "touch": "+",
        "apex_pred": "+",
        "bounce": "+",
        "clean": "+",
        "ball_high": "-",
        "drift": "-",
        "ball_lost": "-",
    }


def term_weights(app_id: str) -> dict:
    """task_* -> weight, for the card's reward.terms."""
    w = load(app_id)["reward"]
    names = {
        "spot": "task_ball_spot",
        "hand_on_ball": "task_hand_on_ball",
        "touch": "task_touch",
        "apex_pred": "task_apex_pred",
        "bounce": "task_bounce",
        "clean": "task_clean",
        "ball_high": "task_ball_high",
        "drift": "task_drift",
        "ball_lost": "task_ball_lost",
    }
    return {names[k]: float(v) for k, v in w.items() if not k.startswith("_")}


# ------------------------------------------------------------------------------------------------------ CPU adapter
class CpuApp:
    """One MuJoCo world (MjModel/MjData) driven through AppScene with B=1 numpy arrays."""

    def __init__(self, m, app: dict, assist: bool = False):
        self.m = m
        self.scene = AppScene(m, app)
        self.assist_prob = self.scene.assist_prob if assist else 0.0  # training envs only; never the eval
        self.st = None

    def reset(self, m, d, rng) -> None:
        import mujoco

        s = self.scene
        bq, bv, self.st = s.reset(
            np, d.qpos[None, 0:3].copy(), d.qpos[None, 3:7].copy(), rng.random((1, 4)), self.assist_prob
        )
        d.qpos[s.bq : s.bq + 7] = bq[0]
        d.qvel[s.bv : s.bv + 6] = bv[0]
        mujoco.mj_forward(m, d)

    def _arrays(self, d):
        return d.qpos[None, :], d.qvel[None, :], d.xpos[None, :, :], d.xquat[None, :, :]

    def observe(self, d) -> np.ndarray:
        q, v, xpos, xquat = self._arrays(d)
        return self.scene.observe(np, q, v, xpos, xquat, self.st)[0].astype(np.float32)

    def update(self, d, dt: float):
        """Call right after the control step's physics. Body poses are recomputed from the current qpos first (mj_step
        leaves them one substep old), as the GPU env and an app's runtime do."""
        import mujoco

        mujoco.mj_kinematics(self.m, d)
        q, v, xpos, xquat = self._arrays(d)
        terms, lost = self.scene.update(np, q, v, xpos, xquat, self.st, dt)
        return {k: float(t[0]) for k, t in terms.items()}, bool(lost[0])


# ------------------------------------------------------------------------------------------------------ tools
def _model(app_id: str, creature: str | None = None):
    import unite_eval as E

    app = load(app_id)
    creature = creature or app["creatures"][0]
    m, c = E._build_eval_model(creature, app=app_id)
    return m, c, app


def probe(app_id: str) -> int:
    """Print the home-pose geometry: where the hands are relative to the spot and the apex, and a dropped ball's
    first rebounds on this scene's contact."""
    import mujoco

    m, _c, app = _model(app_id)
    d = mujoco.MjData(m)
    mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)
    s = AppScene(m, app)
    xpos, xquat = d.xpos[None], d.xquat[None, :, :]
    print(f"model nq={m.nq} nv={m.nv} ball qpos@{s.bq} qvel@{s.bv}  root z={d.qpos[2]:.3f}")
    for side in ("left", "right"):
        a, b = s._hand_seg(np, xpos, xquat, side)
        print(f"  {side:5s} hand capsule {np.round(a[0], 3)} -> {np.round(b[0], 3)}  r={s.hand_rad[side]}")
    print(
        f"  spot (heading frame) {s.spot}, apex {s.apex} (band {s.band}), ball r {s.r}; active hand at home "
        f"{np.round(s.hand_home, 3)} (heading frame, from the root); assist spawn prob {s.assist_prob}"
    )
    rng = np.random.default_rng(0)
    ca = CpuApp(m, app)
    ca.reset(m, d, rng)
    d.qpos[s.bq : s.bq + 3] = [3.0, 3.0, 1.80]
    d.qvel[s.bv : s.bv + 6] = 0.0
    mujoco.mj_forward(m, d)
    peaks, prev_vz, up = [], 0.0, False
    for _ in range(int(6.0 / m.opt.timestep)):
        mujoco.mj_step(m, d)
        vz = float(d.qvel[s.bv + 2])
        if vz > 0.05:
            up = True
        if up and prev_vz > 0.0 >= vz:
            peaks.append(round(float(d.qpos[s.bq + 2]) - s.r, 3))
            up = False
        prev_vz = vz
    print(
        f"  drop from 1.80 m (bottom 1.68): rebound heights (ball bottom) {peaks[:4]}; FIBA wants the first "
        f"in 1.20-1.40 (ratio 0.667-0.778)"
    )
    return 0


def tune_bounce(app_id: str) -> int:
    """Bisect the ball-floor damping (direct solref [-k, -b]) so a 1.80 m drop (ball bottom) rebounds 1.30 m, the
    middle of the FIBA 1.20-1.40 m rule, at this creature's timestep. Prints the solref to put in the scene file."""
    import mujoco

    app = load(app_id)
    k = float(-app["ball"]["floor_contact"]["solref"][0])

    def rebound(b: float) -> float:
        app["ball"]["floor_contact"]["solref"] = [-k, -b]
        import unite_eval as E

        spec = mujoco.MjSpec.from_file(str(E.L.CREATURES / app["creatures"][0] / "scene.xml"))
        add_to_spec(spec, app)
        m = spec.compile()
        c = json.loads((E.L.CREATURES / app["creatures"][0] / "contract.json").read_text(encoding="utf-8"))
        m.opt.timestep = float(c["physics"]["option"]["timestep"])
        m.opt.integrator = int(c["physics"]["option"]["integrator"])
        d = mujoco.MjData(m)
        s = AppScene(m, app)
        d.qpos[s.bq : s.bq + 7] = [3.0, 3.0, 1.80 + s.r, 1, 0, 0, 0]
        mujoco.mj_forward(m, d)
        prev, up = 0.0, False
        for _ in range(int(3.0 / m.opt.timestep)):
            mujoco.mj_step(m, d)
            vz = float(d.qvel[s.bv + 2])
            if vz > 0.05:
                up = True
            if up and prev > 0.0 >= vz:
                return float(d.qpos[s.bq + 2]) - s.r
            prev = vz
        return 0.0

    lo, hi = 0.0, 2.0 * math.sqrt(k)  # critical damping 2*sqrt(k) for unit mass
    for _ in range(40):
        mid = 0.5 * (lo + hi)
        if rebound(mid) > 1.30:
            lo = mid
        else:
            hi = mid
    b = 0.5 * (lo + hi)
    print(f"solref [{-k:.1f}, {-b:.4f}] -> rebound {rebound(b):.3f} m from 1.80 m")
    return 0


def selftest() -> int:
    """numpy vs torch on random states; spec sign checks."""
    import mujoco

    ok = True
    tested = 0
    for p in sorted(APPS.glob("*.json")):
        raw = json.loads(p.read_text(encoding="utf-8"))
        if not raw.get("id") or not ("ball" in raw and "hands" in raw):
            print(f"SKIP {p.name}: not a ball-dribble app scene")
            continue
        tested += 1
        app = load(p.stem)
        signs = reward_weights_signs()
        for k, v in app["reward"].items():
            if k.startswith("_"):
                continue
            if k not in signs or (signs[k] == "+") != (float(v) > 0):
                print(f"FAIL {p.name}: reward {k}={v} (sign {signs.get(k)})")
                ok = False
        m, _c, _ = _model(p.stem)
        s = AppScene(m, app)
        d = mujoco.MjData(m)
        rng = np.random.default_rng(1)
        B = 16
        qs, vs, xps, xms = [], [], [], []
        for _ in range(B):
            mujoco.mj_resetDataKeyframe(m, d, 0)
            d.qpos[:] += rng.normal(0, 0.05, m.nq)
            d.qpos[3:7] /= np.linalg.norm(d.qpos[3:7])
            d.qpos[s.bq + 3 : s.bq + 7] = [1, 0, 0, 0]
            d.qvel[:] = rng.normal(0, 0.5, m.nv)
            mujoco.mj_forward(m, d)
            qs.append(d.qpos.copy())
            vs.append(d.qvel.copy())
            xps.append(d.xpos.copy())
            xms.append(d.xquat.copy())
        q, v, xp_, xm = np.stack(qs), np.stack(vs), np.stack(xps), np.stack(xms)
        u = rng.random((B, 4))
        bq, bv, st = s.reset(np, q[:, 0:3], q[:, 3:7], u, 0.5)
        q[:, s.bq : s.bq + 7] = bq
        o_np = s.observe(np, q, v, xp_, xm, st)
        t_np, l_np = s.update(np, q, v, xp_, xm, {k: x.copy() for k, x in st.items()}, 0.02)
        try:
            import torch
        except ImportError:
            print(f"{p.stem}: torch not installed, numpy only (obs shape {o_np.shape})")
            continue
        T = lambda a: torch.as_tensor(a, dtype=torch.float64)  # noqa: E731
        bq_t, _bv_t, st_t = s.reset(torch, T(q[:, 0:3]), T(q[:, 3:7]), T(u), 0.5)
        o_t = s.observe(torch, T(q), T(v), T(xp_), T(xm), st_t)
        t_t, l_t = s.update(torch, T(q), T(v), T(xp_), T(xm), {k: x.clone() for k, x in st_t.items()}, 0.02)
        diff = max(
            float(np.max(np.abs(o_np - o_t.numpy()))),
            float(np.max(np.abs(bq - bq_t.numpy()))),
            *(float(np.max(np.abs(t_np[k] - t_t[k].numpy()))) for k in t_np),
        )
        same_lost = bool((l_np == l_t.numpy()).all())
        good = o_np.shape == (B, N_EXTRA) and diff < 1e-9 and same_lost and np.isfinite(o_np).all()
        ok = ok and good
        print(
            f"{'OK  ' if good else 'FAIL'} {p.stem}: obs {o_np.shape}, numpy-vs-torch max diff {diff:.2e}, "
            f"lost agree {same_lost}"
        )
    if tested == 0:
        print("FAIL: no ball-dribble app scenes found to test")
        return 1
    return 0 if ok else 1


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--selftest", action="store_true")
    ap.add_argument("--probe", metavar="APP_ID")
    ap.add_argument("--tune-bounce", metavar="APP_ID")
    a = ap.parse_args()
    if a.probe:
        return probe(a.probe)
    if a.tune_bounce:
        return tune_bounce(a.tune_bounce)
    return selftest()


if __name__ == "__main__":
    sys.exit(main())
