"""The footwork training env: two Unitree R1 A5s sharing a real-Earth arena (RULES.md R35-R38, docs/TRAINING-ENV.md).

Scope (owner, 2026-11-28): "pure boxing simulation - for now the two R1s train against each other and learn basic
behaviours like how to balance and move". So each arena holds TWO R1s, "red_" and "blue_", attached from UNITE's
creature.xml with mujoco.MjSpec (an <include> cannot mount one creature twice: the names would clash). One shared
policy acts for both; each robot has its OWN 131 observation built only from its own joints and pelvis - nothing about
the opponent is observed, so the brain stays 131-only and portable-eligible. The opponent is only felt physically
(bumps, crowding). Robot-robot contacts use the creature's own collision class (condim 6); world contacts are the
host floor's (priority 2, condim 3), which is what world_limits govern.

Every number below comes from training-envelope.json (contract.load_envelope()) or the contract (contract.interface()):
  R36  episode 20 s (in [10, 30]); timeout = truncation; fall = pelvis height above the terrain < 0.55 x home or
       |projected_gravity_z| < 0.3, per robot; a fallen robot ends its episode and is re-spawned alone >= 1.2 m from
       the other while the other carries on; a timeout truncates both and rebuilds the arena (new terrain and
       friction, so an arena lives at most 20 s); reset noise inside the limits (world yaw covers the full circle: the
       pair faces each other along an axis drawn uniformly on the circle, plus jitter); commands every U(4, 10) s.
  R37  every randomisation_min parameter at exactly the envelope range (so it contains it), drawn per robot (mass,
       payload, CoM, kp, kd, motor strength, joint friction, armature, encoder bias, latency, gyro bias, pushes) or per
       arena (floor friction, terrain heightfield); observation noise at the minimum sigma; latency is a delay line.
  R38  the ten core reward terms at the reference weights, each returned separately (logged as r_<term>).

``Arena`` is one model with two robots; ``VecEnv`` runs worker processes, each stepping K arenas (2K agents).
"""

from __future__ import annotations

import math
import multiprocessing as mp
from collections import deque
from dataclasses import dataclass, field

import mujoco
import numpy as np

import contract
from role_obs import RoleObs, projected_gravity

EPISODE_S = 20.0
RESET = {"roll_pitch_max_rad": 0.05, "joint_std_rad": 0.02, "base_pos_std_m": 0.01}  # checked <= envelope limits
STAND_SHARE = 1.0 if contract.APP["skill"] == "stand" else 0.2  # share of command draws that are exactly zero
MAX_QVEL = 200.0  # rad/s or m/s: beyond this the simulation has diverged
REWARD_CLIP = 10.0  # per control step; a healthy step is about +-3

FIELD_LIMIT_M = 9.0  # leaving the 20 m heightfield is a truncation
SPAWN_GAP_M = (1.5, 3.0)  # the pair starts this far apart, facing each other
RESPAWN_MIN_GAP_M = 1.2
FACE_JITTER_RAD = 0.3
PREFIXES = ("red_", "blue_")
HFIELD = {"nrow": 201, "ncol": 201, "size": [10.0, 10.0, 4.2, 0.1]}  # 20 x 20 m, 0.1 m; 4.2 m covers 8 deg diagonally
CORE_TERMS = (
    "alive",
    "track_lin_vel_xy",
    "track_ang_vel_z",
    "upright",
    "ang_vel_xy",
    "action_l2",
    "action_rate",
    "torque_l2",
    "joint_limit",
    "fall",
)
NOMINAL = {"floor_friction": 0.8, "action_latency_ms": 10.0}  # the ring (world.json) and the R1's measured latency
TRAINING_NOTE = "trained as two R1s sharing a ring, shared policy, opponent not observed"


@dataclass
class EnvConfig:
    """randomise=False gives the nominal world; overrides pin single parameters (the eval corners)."""

    randomise: bool = True
    obs_noise: bool = True
    overrides: dict = field(default_factory=dict)
    episode_s: float = EPISODE_S
    seed: int = 0


def ranges(env: dict) -> dict:
    """The randomisation ranges this env uses: exactly the envelope minimum (so they contain it)."""
    return {k: [float(v[0]), float(v[1])] for k, v in env["randomisation_min"].items() if not k.startswith("_")}


def obs_noise_std(env: dict) -> dict:
    return {k: float(v) for k, v in env["obs_noise_min_std"].items() if not k.startswith("_")}


def check_reset_limits(env: dict) -> None:
    lim = env["env"]["reset"]
    assert RESET["roll_pitch_max_rad"] <= lim["roll_pitch_max_rad"]
    assert RESET["joint_std_rad"] <= lim["joint_std_rad_max"]
    assert RESET["base_pos_std_m"] <= lim["base_pos_std_m_max"]
    lo, hi = env["env"]["episode_s"]
    assert lo <= EPISODE_S <= hi


def quat_from_euler(roll, pitch, yaw):
    cr, sr = math.cos(roll / 2), math.sin(roll / 2)
    cp, sp = math.cos(pitch / 2), math.sin(pitch / 2)
    cy, sy = math.cos(yaw / 2), math.sin(yaw / 2)
    return np.array(
        [
            cr * cp * cy + sr * sp * sy,
            sr * cp * cy - cr * sp * sy,
            cr * sp * cy + sr * cp * sy,
            cr * cp * sy - sr * sp * cy,
        ]
    )


def build_arena_spec(iface) -> mujoco.MjSpec:
    """Host spec: the contract's option, a heightfield host floor, and the creature attached once per prefix."""
    host = mujoco.MjSpec()
    host.modelname = "pobox_train_arena"
    host.compiler.degree = False  # angle="radian" (R2/R3)
    host.compiler.autolimits = True
    o, opt = host.option, iface.option
    o.timestep = float(opt["timestep"])
    o.integrator = int(opt["integrator"])
    o.cone = int(opt["cone"])
    o.solver = int(opt["solver"])
    o.jacobian = int(opt["jacobian"])
    o.iterations = int(opt["iterations"])
    o.ls_iterations = int(opt["ls_iterations"])
    o.impratio = float(opt["impratio"])
    o.tolerance = float(opt["tolerance"])
    o.gravity = [float(g) for g in opt["gravity"]]
    o.o_solref = [float(v) for v in opt["o_solref"]]
    o.o_solimp = [float(v) for v in opt["o_solimp"]]
    o.o_friction = [float(v) for v in opt["o_friction"]]
    hf = host.add_hfield(name="terrain", nrow=HFIELD["nrow"], ncol=HFIELD["ncol"], size=HFIELD["size"])
    hf.userdata = [0.0] * (HFIELD["nrow"] * HFIELD["ncol"])
    host.worldbody.add_geom(
        name="floor",
        type=mujoco.mjtGeom.mjGEOM_HFIELD,
        hfieldname="terrain",
        priority=2,
        condim=3,
        friction=[NOMINAL["floor_friction"], 0.005, 0.0001],
        solref=[0.02, 1.0],
        solimp=[0.9, 0.95, 0.001, 0.5, 2.0],
    )
    for k, p in enumerate(PREFIXES):
        frame = host.worldbody.add_frame(pos=[(-1.0) ** (k + 1), 0.0, 0.0])
        host.attach(creature_spec(iface.creature), prefix=p, frame=frame)
    return host


def creature_spec(creature: str) -> mujoco.MjSpec:
    """UNITE's creature.xml as a spec, minus its drawing-only mesh geoms (density 0, contype = conaffinity = 0).

    They carry no mass and never collide, so removing them changes no physical number (tests/test_env.py compares
    every mass, inertia, joint, actuator and collision geom against the unmodified file); it drops ~78 MB of mesh
    buffer per robot, which is what lets 264 arenas fit in memory. The render side (Unreal) keeps the meshes."""
    spec = mujoco.MjSpec.from_file(str(contract.creature_xml(creature).resolve()))
    for g in [g for g in spec.geoms if g.type == mujoco.mjtGeom.mjGEOM_MESH]:
        if g.contype or g.conaffinity or g.density != 0:
            raise contract.ContractError(f"mesh geom {g.name!r} has mass or collides: it cannot be stripped")
        spec.delete(g)
    for mesh in list(spec.meshes):
        spec.delete(mesh)
    return spec


class Robot:
    """One R1 inside an arena: its index maps, its randomised parameters and its episode state."""

    def __init__(self, arena: Arena, prefix: str):
        m, iface = arena.m, arena.iface
        T = mujoco.mjtObj
        self.prefix = prefix
        n = iface.n_roles
        self.act_id = np.full(n, -1)
        self.qadr = np.full(n, -1)
        self.vadr = np.full(n, -1)
        for i in range(n):
            if iface.actuator[i]:
                self.act_id[i] = mujoco.mj_name2id(m, T.mjOBJ_ACTUATOR, prefix + iface.actuator[i])
                j = mujoco.mj_name2id(m, T.mjOBJ_JOINT, prefix + iface.joint[i])
                if self.act_id[i] < 0 or j < 0:
                    raise contract.ContractError(f"{prefix}{iface.roles[i]}: actuator/joint missing in the arena")
                self.qadr[i], self.vadr[i] = m.jnt_qposadr[j], m.jnt_dofadr[j]
        self.mapped = np.where(self.act_id >= 0)[0]
        self.pelvis = mujoco.mj_name2id(m, T.mjOBJ_BODY, prefix + iface.root_body)
        self.torso = mujoco.mj_name2id(m, T.mjOBJ_BODY, prefix + "torso_link")
        self.bodies = np.array([b for b in range(1, m.nbody) if m.body_rootid[b] == self.pelvis])
        joints = [j for j in range(m.njnt) if m.body_rootid[m.jnt_bodyid[j]] == self.pelvis]
        free = [j for j in joints if m.jnt_type[j] == mujoco.mjtJoint.mjJNT_FREE]
        if len(free) != 1:
            raise contract.ContractError(f"{prefix}: expected one free joint")
        self.q0 = int(m.jnt_qposadr[free[0]])
        self.v0 = int(m.jnt_dofadr[free[0]])
        self.nq = 7 + sum(1 for j in joints if m.jnt_type[j] == mujoco.mjtJoint.mjJNT_HINGE)
        self.nv = self.nq - 1
        self.hinge_dofs = np.array([m.jnt_dofadr[j] for j in joints if m.jnt_type[j] == mujoco.mjtJoint.mjJNT_HINGE])
        self.actuators = np.array(
            [a for a in range(m.nu) if mujoco.mj_id2name(m, T.mjOBJ_ACTUATOR, a).startswith(prefix)]
        )
        self.home = m.qpos0[self.q0 : self.q0 + self.nq].copy()
        for i in self.mapped:
            self.home[self.qadr[i] - self.q0] = iface.default[i]  # the contract's nominal stance (UNITE's home key)
        self.home_z = float(m.qpos0[self.q0 + 2])
        self.limit_force = np.abs(arena.base["forcerange"][self.act_id[self.mapped], 1])
        self.inv_limit = 1.0 / self.limit_force


class Arena:
    """Two R1s on one heightfield. step() takes (2, 28) actions and returns per-robot results."""

    def __init__(self, cfg: EnvConfig, iface=None, envelope=None):
        self.cfg = cfg
        self.iface = iface or contract.interface()
        self.envl = envelope or contract.load_envelope()
        check_reset_limits(self.envl)
        self.rng = np.random.default_rng(cfg.seed)
        self.R = ranges(self.envl)
        self.noise = obs_noise_std(self.envl)
        rew = self.envl["reward"]
        assert set(rew["core_terms"]) == set(CORE_TERMS)
        self.w = {k: float(rew["reference_weights"][k]) for k in CORE_TERMS}
        term = self.envl["env"]["termination"]
        self.fall_height_frac = float(term["fall_height_frac"])
        self.fall_upright_min = float(term["fall_upright_min"])
        self.resample_s = [float(x) for x in self.envl["env"]["command_resample_s"]]
        self.yaw_range = [float(x) for x in self.envl["env"]["reset"]["yaw_rad"]]

        self.m = build_arena_spec(self.iface).compile()
        self.d = mujoco.MjData(self.m)
        self.scratch = mujoco.MjData(self.m)  # mj_setConst workspace: never disturbs the live state
        m = self.m
        if abs(m.opt.timestep - self.iface.timestep) > 1e-12:
            raise contract.ContractError("arena timestep != contract")
        self.floor = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_GEOM, "floor")
        self.base = {
            "body_mass": m.body_mass.copy(),
            "body_inertia": m.body_inertia.copy(),
            "body_ipos": m.body_ipos.copy(),
            "geom_friction": m.geom_friction.copy(),
            "gainprm": m.actuator_gainprm.copy(),
            "biasprm": m.actuator_biasprm.copy(),
            "forcerange": m.actuator_forcerange.copy(),
            "frictionloss": m.dof_frictionloss.copy(),
            "armature": m.dof_armature.copy(),
        }
        self.obs_builder = RoleObs(self.iface)
        self.robots = [Robot(self, p) for p in PREFIXES]
        hf = m.hfield_size[0]
        self.hf_rx, self.hf_ry, self.hf_z = float(hf[0]), float(hf[1]), float(hf[2])
        self.hf_n = int(m.hfield_nrow[0])
        xs = np.linspace(-self.hf_rx, self.hf_rx, self.hf_n)
        self._grid = np.meshgrid(xs, xs)  # row = y, col = x (MuJoCo hfield layout)
        self.ep_steps = int(round(cfg.episode_s / self.iface.control_dt))
        self.reset()

    # ------------------------------------------------------------------------------------------ parameters

    def _param(self, key, nominal, size=None):
        """A randomised draw, or the nominal value, or a pinned override (an eval corner)."""
        if key in self.cfg.overrides:
            v = float(self.cfg.overrides[key])
            return np.full(size, v) if size else v
        if self.cfg.randomise:
            lo, hi = self.R[key]
            return self.rng.uniform(lo, hi, size)
        return np.full(size, nominal) if size else nominal

    def _arena_params(self):
        """Per arena: floor friction and the terrain (both robots stand on them)."""
        self.m.geom_friction[self.floor, 0] = self._param("floor_friction", NOMINAL["floor_friction"])
        slope_deg = self._param("terrain_slope_max_deg", 0.0)
        rough = self._param("terrain_rough_max_m", 0.0)
        X, Y = self._grid
        heading = self.rng.uniform(-math.pi, math.pi)
        k = math.tan(math.radians(slope_deg))
        h = (k * math.cos(heading)) * X + (k * math.sin(heading)) * Y
        if rough > 0:
            h += self.rng.random(h.shape) * rough
        h -= h.min()
        if h.max() > self.hf_z:
            raise contract.ContractError("terrain exceeds the heightfield elevation range")
        self.m.hfield_data[:] = (h / self.hf_z).ravel()
        self.terrain = h

    def _robot_params(self, r: Robot):
        """Per robot: every body, actuator, joint and sensor parameter of R37."""
        m, b = self.m, self.base
        s = self._param("body_mass_scale", 1.0, len(r.bodies))
        m.body_mass[r.bodies] = b["body_mass"][r.bodies] * s
        m.body_inertia[r.bodies] = b["body_inertia"][r.bodies] * s[:, None]
        m0 = m.body_mass[r.torso]
        m.body_mass[r.torso] = max(0.1, m0 + self._param("base_payload_kg", 0.0))
        m.body_inertia[r.torso] *= m.body_mass[r.torso] / m0
        m.body_ipos[r.torso] = b["body_ipos"][r.torso] + self._param("com_offset_m", 0.0, 3)
        a = r.actuators
        kp = self._param("kp_scale", 1.0, len(a))
        kd = self._param("kd_scale", 1.0, len(a))
        m.actuator_gainprm[a, 0] = b["gainprm"][a, 0] * kp
        m.actuator_biasprm[a, 1] = b["biasprm"][a, 1] * kp
        m.actuator_biasprm[a, 2] = b["biasprm"][a, 2] * kd
        m.actuator_forcerange[a] = b["forcerange"][a] * self._param("motor_strength_scale", 1.0, len(a))[:, None]
        hd = r.hinge_dofs
        m.dof_frictionloss[hd] = b["frictionloss"][hd] * self._param("joint_friction_scale", 1.0, len(hd))
        m.dof_armature[hd] = b["armature"][hd] * self._param("armature_scale", 1.0, len(hd))
        r.encoder_bias = self._param("joint_offset_rad", 0.0, self.iface.n_roles)
        lat_ms = self._param("action_latency_ms", NOMINAL["action_latency_ms"])
        r.latency_substeps = int(round(lat_ms / (1000.0 * self.iface.timestep)))
        r.gyro_bias = self._param("imu_gyro_bias_rad_s", 0.0, 3)
        r.push_max = self._param("push_max_mps", 0.0)

    def _set_const(self):
        mujoco.mj_setConst(self.m, self.scratch)

    # ------------------------------------------------------------------------------------------ terrain

    def terrain_height(self, x, y) -> float:
        n, rx, ry = self.hf_n, self.hf_rx, self.hf_ry
        fx = float(np.clip((x + rx) / (2 * rx) * (n - 1), 0, n - 1.000001))
        fy = float(np.clip((y + ry) / (2 * ry) * (n - 1), 0, n - 1.000001))
        i, j = int(fy), int(fx)
        ty, tx = fy - i, fx - j
        h = self.terrain
        return float(
            (1 - ty) * ((1 - tx) * h[i, j] + tx * h[i, j + 1]) + ty * ((1 - tx) * h[i + 1, j] + tx * h[i + 1, j + 1])
        )

    # ------------------------------------------------------------------------------------------ episodes

    def _resample_command(self, r: Robot):
        cr = contract.APP["command_ranges"]
        if self.rng.random() < STAND_SHARE:
            r.command = np.zeros(3)
        else:
            r.command = np.array(
                [self.rng.uniform(*cr["vx"]), self.rng.uniform(*cr["vy"]), self.rng.uniform(*cr["wz"])]
            )
        r.next_command_t = r.t + self.rng.uniform(*self.resample_s)

    def _next_push(self, r: Robot):
        lo, hi = self.R["push_interval_s"]
        r.next_push_t = r.t + self.rng.uniform(lo, hi)

    def _place(self, r: Robot, x, y, yaw):
        d = self.d
        q = r.home.copy()
        rp = self.rng.uniform(-RESET["roll_pitch_max_rad"], RESET["roll_pitch_max_rad"], 2)
        q[3:7] = quat_from_euler(rp[0], rp[1], yaw)
        q[0] = x + self.rng.normal(0.0, RESET["base_pos_std_m"])
        q[1] = y + self.rng.normal(0.0, RESET["base_pos_std_m"])
        q[2] = r.home_z + self.terrain_height(q[0], q[1]) + self.rng.normal(0.0, RESET["base_pos_std_m"]) + 0.01
        q[7:] += self.rng.normal(0.0, RESET["joint_std_rad"], r.nq - 7)
        d.qpos[r.q0 : r.q0 + r.nq] = q
        d.qvel[r.v0 : r.v0 + r.nv] = 0.0
        d.qacc_warmstart[r.v0 : r.v0 + r.nv] = 0.0
        r.t = 0.0
        r.steps = 0
        r.prev_action = np.zeros(self.iface.n_roles)
        r.target = self.iface.default.copy()
        r.delay = deque([r.target.copy()] * r.latency_substeps)
        d.ctrl[r.act_id[r.mapped]] = r.target[r.mapped]
        r.prev_limit = np.zeros(self.iface.n_roles, dtype=bool)
        self._resample_command(r)
        self._next_push(r)

    def reset(self):
        """Both robots and the arena: new terrain and friction, the pair facing each other across the centre."""
        mujoco.mj_resetData(self.m, self.d)
        self._arena_params()
        for r in self.robots:
            self._robot_params(r)
        self._set_const()
        axis = self.rng.uniform(*self.yaw_range)  # the pair's axis: uniform on the circle, so each world yaw is too
        gap = self.rng.uniform(*SPAWN_GAP_M)
        c, s = math.cos(axis), math.sin(axis)
        for k, r in enumerate(self.robots):
            sign = -1.0 if k == 0 else 1.0
            yaw = axis + (0.0 if k == 0 else math.pi) + self.rng.uniform(-FACE_JITTER_RAD, FACE_JITTER_RAD)
            self._place(r, sign * 0.5 * gap * c, sign * 0.5 * gap * s, yaw)
        mujoco.mj_forward(self.m, self.d)
        return np.stack([self.observe(r) for r in self.robots])

    def reset_robot(self, k: int):
        """One robot alone, re-spawned at a free spot >= 1.2 m from the other, facing it; the other carries on."""
        r, other = self.robots[k], self.robots[1 - k]
        ox, oy = float(self.d.qpos[other.q0]), float(self.d.qpos[other.q0 + 1])
        self._robot_params(r)
        self._set_const()
        x, y = ox + 2.0, oy
        for _ in range(100):
            x, y = self.rng.uniform(-3.0, 3.0, 2)
            if math.hypot(x - ox, y - oy) >= RESPAWN_MIN_GAP_M + 0.3:
                break
        yaw = math.atan2(oy - y, ox - x) + self.rng.uniform(-FACE_JITTER_RAD, FACE_JITTER_RAD)
        self._place(r, x, y, yaw)
        mujoco.mj_forward(self.m, self.d)
        return self.observe(r)

    def done_reset(self, done):
        """Reset done robots: both done (or a timeout) -> a fresh arena (new terrain/friction); one fallen robot ->
        that robot alone, re-spawned while the other carries on."""
        if all(done):
            return list(self.reset())
        return [self.reset_robot(k) if done[k] else None for k in range(len(self.robots))]

    # ------------------------------------------------------------------------------------------ io

    def targets(self, a) -> np.ndarray:
        """R7: ctrl = clip(default + clip(a)*action_scale, soft_lo, soft_hi); masked roles stay at default."""
        i = self.iface
        a = np.clip(np.asarray(a, dtype=np.float64), *i.action_clip)
        t = np.clip(i.default + a * i.action_scale, i.soft_lo, i.soft_hi)
        t[i.mask == 0] = i.default[i.mask == 0]
        return t

    def state(self, r: Robot):
        d = self.d
        q = np.zeros(self.iface.n_roles)
        dq = np.zeros(self.iface.n_roles)
        q[r.mapped] = d.qpos[r.qadr[r.mapped]]
        dq[r.mapped] = d.qvel[r.vadr[r.mapped]]
        return q, dq, d.qpos[r.q0 + 3 : r.q0 + 7].copy(), d.qvel[r.v0 + 3 : r.v0 + 6].copy()

    def gait_phase(self, r: Robot) -> float:
        return (r.t / contract.APP["gait_period_s"]) % 1.0

    def observe(self, r: Robot) -> np.ndarray:
        """This robot's own 131 floats. The opponent never enters (it stays a 131-only, portable-eligible brain)."""
        q, dq, quat, w = self.state(r)
        q = q + r.encoder_bias
        w = w + r.gyro_bias
        noisy = self.cfg.obs_noise or self.cfg.overrides.get("obs_noise") == "min_std"
        if noisy:
            g, s = self.rng, self.noise
            q = q + g.normal(0, s["joint_pos_rel"], q.shape)
            dq = dq + g.normal(0, s["joint_vel"], dq.shape)
            w = w + g.normal(0, s["base_ang_vel"], 3)
        obs = self.obs_builder.build(q, dq, quat, w, r.prev_action, r.command, self.gait_phase(r))
        if noisy:
            st, sz, sc = self.iface.slots["projected_gravity"]
            obs[st : st + sz] += (self.rng.normal(0, self.noise["projected_gravity"], sz) * sc).astype(np.float32)
        return obs

    # ------------------------------------------------------------------------------------------ step

    def step(self, actions):
        """One 50 Hz policy step for both robots: a list of (obs, reward, terms, terminated, truncated, info).
        Robots are not reset here (VecEnv / eval reset a done robot right away through done_reset)."""
        m, d, i = self.m, self.d, self.iface
        acts = []
        for k, r in enumerate(self.robots):
            a = np.asarray(actions[k], dtype=np.float64).reshape(-1)
            a = np.where(i.mask > 0, a, 0.0)  # masked roles: no actuator, PD-held at default
            acts.append(a)
            r.target = self.targets(a)
            r.peak = 0.0
        for _ in range(i.decimation):
            for r in self.robots:
                if r.latency_substeps:
                    r.delay.append(r.target.copy())
                    applied = r.delay.popleft()
                else:
                    applied = r.target
                d.ctrl[r.act_id[r.mapped]] = applied[r.mapped]
            mujoco.mj_step(m, d)
            for r in self.robots:
                r.peak = max(r.peak, (np.abs(d.actuator_force[r.act_id[r.mapped]]) * r.inv_limit).max())
        out = []
        for k, r in enumerate(self.robots):
            r.t += i.control_dt
            r.steps += 1
            if r.push_max > 0 and r.t >= r.next_push_t:
                ang = self.rng.uniform(-math.pi, math.pi)
                v = r.push_max if "push_max_mps" in self.cfg.overrides else self.rng.uniform(0.0, r.push_max)
                d.qvel[r.v0] += v * math.cos(ang)
                d.qvel[r.v0 + 1] += v * math.sin(ang)
                self._next_push(r)
            if r.t >= r.next_command_t:
                self._resample_command(r)
            out.append(self._outcome(r, acts[k]))
        return out

    def _outcome(self, r: Robot, a):
        d, i, w = self.d, self.iface, self.w
        q, _dq, quat, w_body = self.state(r)
        R = d.xmat[r.pelvis].reshape(3, 3)
        g = projected_gravity(quat)
        v_world = d.qvel[r.v0 : r.v0 + 3]
        yaw = math.atan2(R[1, 0], R[0, 0])
        c, s = math.cos(yaw), math.sin(yaw)
        v_head = np.array([c * v_world[0] + s * v_world[1], -s * v_world[0] + c * v_world[1]])
        wz = float((R @ w_body)[2])
        x, y = float(d.qpos[r.q0]), float(d.qpos[r.q0 + 1])
        height = float(d.qpos[r.q0 + 2]) - self.terrain_height(x, y)
        fallen = height < self.fall_height_frac * r.home_z or abs(float(g[2])) < self.fall_upright_min
        mi = r.mapped
        past = np.zeros(i.n_roles, dtype=bool)
        past[mi] = (q[mi] < i.soft_lo[mi]) | (q[mi] > i.soft_hi[mi])
        hard = np.zeros(i.n_roles, dtype=bool)
        hard[mi] = (q[mi] <= i.range_lo[mi] + 1e-3) | (q[mi] >= i.range_hi[mi] - 1e-3)
        lin_err = float(np.linalg.norm(v_head - r.command[:2]))
        forces = d.actuator_force[r.act_id[mi]]
        terms = {
            "alive": w["alive"],
            "track_lin_vel_xy": w["track_lin_vel_xy"] * math.exp(-(lin_err**2) / 0.25),
            "track_ang_vel_z": w["track_ang_vel_z"] * math.exp(-((wz - r.command[2]) ** 2) / 0.25),
            "upright": w["upright"] * float(np.clip(abs(g[2]), 0.0, 1.0)),
            "ang_vel_xy": w["ang_vel_xy"] * float(w_body[0] ** 2 + w_body[1] ** 2),
            "action_l2": w["action_l2"] * float(np.sum(a**2)),
            "action_rate": w["action_rate"] * float(np.sum((a - r.prev_action) ** 2)),
            "torque_l2": w["torque_l2"] * float(np.sum(forces**2)),
            "joint_limit": w["joint_limit"] * float(np.count_nonzero(past)),
            "fall": w["fall"] if fallen else 0.0,
        }
        r.prev_action = a
        # a diverged simulation (non-finite state, or a velocity no robot can reach) ends the episode as a fall,
        # and its reward is the fall penalty alone: unbounded squared-velocity terms once blew a cloud run to NaN
        qv = d.qvel[r.v0 : r.v0 + r.nv]
        nan = not (np.all(np.isfinite(d.qpos)) and np.all(np.isfinite(qv)) and float(np.max(np.abs(qv))) < MAX_QVEL)
        if nan:
            terms = {k: 0.0 for k in terms}
            terms["fall"] = w["fall"]
        fallen = fallen or nan
        off_field = max(abs(x), abs(y)) > FIELD_LIMIT_M
        truncated = (r.steps >= self.ep_steps or off_field) and not fallen
        info = {
            "lin_vel_err": lin_err,
            "moving": float(np.linalg.norm(r.command)) >= 0.1,
            "peak_torque_frac": float(r.peak),
            "limit_hits": int(np.count_nonzero(hard & ~r.prev_limit)),
            "ep_len_s": r.t,
            "fell": bool(fallen),
            "nan": nan,
        }
        r.prev_limit = hard
        reward = float(np.clip(sum(terms.values()), -REWARD_CLIP, REWARD_CLIP))
        obs = np.nan_to_num(self.observe(r), nan=0.0, posinf=0.0, neginf=0.0)
        return obs, reward, terms, bool(fallen), bool(truncated), info


# ---------------------------------------------------------------------------------------------- vectorised


def _worker(conn, n_arenas, seed, cfg_kw):
    arenas = [Arena(EnvConfig(seed=seed + k, **cfg_kw)) for k in range(n_arenas)]
    n_obs = arenas[0].iface.n_obs
    nt = len(CORE_TERMS)
    na = 2 * n_arenas
    while True:
        try:
            cmd, payload = conn.recv()
        except (EOFError, BrokenPipeError, OSError):  # the trainer exited (the benchmark ends it with os._exit)
            return
        if cmd == "reset":
            conn.send(np.concatenate([a.reset() for a in arenas]))
        elif cmd == "step":
            obs = np.zeros((na, n_obs), np.float32)
            final = np.zeros_like(obs)
            rew = np.zeros(na, np.float32)
            terms = np.zeros((na, nt), np.float32)
            term = np.zeros(na, bool)
            trunc = np.zeros(na, bool)
            for k, a in enumerate(arenas):
                res = a.step(payload[2 * k : 2 * k + 2])
                done = []
                for j, (o, r, t, te, tr, _info) in enumerate(res):
                    idx = 2 * k + j
                    rew[idx] = r
                    terms[idx] = [t[x] for x in CORE_TERMS]
                    term[idx], trunc[idx] = te, tr
                    obs[idx] = o
                    if te or tr:
                        final[idx] = o
                    done.append(te or tr)
                if any(trunc[2 * k : 2 * k + 2]):  # a timeout rebuilds the whole arena (new terrain and friction)
                    for j in range(2):
                        idx = 2 * k + j
                        if not done[j]:  # the other robot did not end: a truncation, bootstrapped from its last obs
                            trunc[idx], final[idx] = True, res[j][0]
                    done = [True, True]
                if any(done):
                    for j, o in enumerate(a.done_reset(done)):
                        if o is not None:
                            obs[2 * k + j] = o
            conn.send((obs, rew, terms, term, trunc, final))
        elif cmd == "close":
            conn.close()
            return


class VecEnv:
    """W workers x K arenas x 2 robots = num_envs agents, all on one shared policy."""

    def __init__(self, workers: int, arenas_per_worker: int, seed: int = 0, **cfg_kw):
        ctx = mp.get_context("spawn")
        self.pipes, self.procs = [], []
        for w in range(workers):
            a, b = ctx.Pipe()
            p = ctx.Process(target=_worker, args=(b, arenas_per_worker, seed + 1000 * w, cfg_kw), daemon=True)
            p.start()
            self.pipes.append(a)
            self.procs.append(p)
        self.per = 2 * arenas_per_worker
        self.num_envs = workers * self.per

    def reset(self):
        for p in self.pipes:
            p.send(("reset", None))
        return np.concatenate([p.recv() for p in self.pipes])

    def step(self, actions):
        for w, p in enumerate(self.pipes):
            p.send(("step", actions[w * self.per : (w + 1) * self.per]))
        out = [p.recv() for p in self.pipes]
        return tuple(np.concatenate([o[i] for o in out]) for i in range(6))

    def close(self):
        for p in self.pipes:
            try:
                p.send(("close", None))
            except (BrokenPipeError, OSError):
                pass
        for p in self.procs:
            p.join(timeout=5)
