# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.2.0",
#   "mujoco-warp==4.2.0",
#   "warp-lang==1.19.0",
#   "numpy==2.5.5",
#   "onnx==1.23.2",
#   "onnxruntime==1.32.0",
#   "torch==2.14.1+cu130",
# ]
# [tool.uv]
# extra-index-url = ["https://download.pytorch.org/whl/cu130"]
# index-strategy = "unsafe-best-match"
# ///
"""UNITE GPU env: RealEarthEnv (unite_train.py) batched on MuJoCo Warp 4.1.0 (UNITE v2.0, R17, R46).

Used by `unite_train.py --backend warp`; the trainer, PPO, curriculum, checkpoints, export, card and 10-corner eval are
unite_train's own. This module only replaces the env pool (`_EnvPool`) with `WarpEnvPool`, which has the same
`reset(dr_scale)` / `step(actions, dr_scale)` interface and returns the same numpy tuples, so the rollouts feed the same
PPO code. Install (torch is the CUDA 13.0 build):

    uv run --no-project --python 3.12 --with mujoco==4.2.0 --with mujoco-warp==4.2.0 --with warp-lang==1.19.0 \\
        --with numpy==2.5.5 --with onnx==1.23.2 --with onnxruntime==1.32.0 --with torch==2.14.1+cu130 \\
        --extra-index-url https://download.pytorch.org/whl/cu130 --index-strategy unsafe-best-match \\
        python unite_train.py --backend warp ...

Same semantics as RealEarthEnv, per world, in torch on the GPU:
  * Model: unite_eval._build_eval_model (scene.xml + the contract's physics options, R15), the same one the CPU trainer
    and the eval load. One world = one creature.
  * Observation: the contract's 131 floats by role_obs.RoleObs's rules (only joint_vel and base_ang_vel carry their slot
    scale; masked roles are 0), with projected_gravity = unite_eval.gravity_in_body (the model's true gravity).
    Parity with RealEarthEnv._obs and with every golden_role_obs.npz is checked by `selftest()` (<= 1e-5).
  * Action (R7): clip(a, contract clip) -> clip(default + a * scale, soft limits); masked roles PD-held at default.
  * R36: 15 s episodes (timeout = truncation), the fall rule on the true gravity, reset to the keyframe with N(0, 0.03)
    joint noise, commands every U(4, 10) s.
  * R38: the ten core terms at the envelope's reference weights plus task_torque_sat and task_joint_stop.
  * R37: the same factor-gated draws as RealEarthEnv.reset (FACTOR_ON_PROB, FACTOR_MIN_STRENGTH, curriculum dr_scale):
    friction (every geom), body mass scale, payload on body 1, motor strength (actuator force range), slope, action
    latency (whole policy steps), pushes, gyro bias; obs noise scaled by the episode's dr_scale. The mass change is a
    per-world body_mass without set_const, exactly what the CPU env does with m.body_mass.
  * Slope: TILTED GRAVITY, per world (opt.gravity is a per-world array in MuJoCo Warp 4.1), over the flat floor -- the
    same meaning of "slope" as RealEarthEnv and the eval's slope corner, with the IMU, upright reward and fall check
    reading the true gravity (gravity_in_body). A tilted floor would be physically equivalent, but it changes which
    frame vx/vy and the fall height are measured in, so the policy would train on a different "slope" from the one
    the eval scores.
  * Roughness: the rocky terrain of unite_terrain.py on its mocap body (dw.mocap_pos is per world), risen through the
    floor by the episode's roughness at a random shift, parked under it otherwise -- as RealEarthEnv and the eval.
  * Critic extras (N_PRIV = 11): RealEarthEnv.privileged, batched.
  * Postures (R49): the model, reset pose, cycle clock, command latch, reference motion, posture task terms
    and posture termination come from unite_posture.py (the same numpy/torch code RealEarthEnv runs); the gantry anchor
    is per world (dw.mocap_pos / dw.mocap_quat), push / slope / roughness are drawn and then zeroed, as on the CPU.
Supported with `--task-reward`: plugins providing a vectorized `def reward_torch(state)` function run natively on GPU
inside `WarpEnvPool` (NaN/Inf-clamped per world so one diverged world cannot poison the batch).
Known numerical differences from CPU MuJoCo (both physically valid): MuJoCo Warp raises opt.tolerance to >= 1e-6 and
runs in float32; `selftest()` reports the one-step physics difference against CPU MuJoCo 4.1.0.
"""

from __future__ import annotations

import math
import sys
import time
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_training as T  # noqa: E402
import pocontract_lib as L  # noqa: E402
import unite_app as A  # noqa: E402
import unite_deploy_guard as DG  # noqa: E402
import unite_eval as E  # noqa: E402
import unite_posture as P  # noqa: E402
import unite_terrain as TR  # noqa: E402

NCONMAX_PER_WORLD = 64  # contacts per world (MuJoCo Warp 4.1: per world, not for the batch)
NJMAX_PER_WORLD = 1024  # constraint rows per world (R1 at the full envelope peaked at 322 on the flat floor; on the
# rocky terrain a robot tumbling over rocks reached 692, 2026-12-02: 512 overflowed)
GAIT_PERIOD_S = 0.8  # RealEarthEnv: gait_phase advances control_dt / 0.8 per step
FACTOR_ON_PROB = 0.6  # == unite_train.FACTOR_ON_PROB (asserted by the trainer when it builds this pool)
FACTOR_MIN_STRENGTH = 0.3
FACTOR_CORNER_PROB = 0.50  # == unite_train.FACTOR_CORNER_PROB: an "on" factor sits at its envelope edge this often
# Adaptive post-base hardening constants (== unite_train.HARDEN_*; asserted by the trainer)
HARDEN_PUSH_SCALE_MAX = 1.75
HARDEN_PUSH_PROB_MAX = 0.95
HARDEN_SLOPE_PROB_MAX = 0.90
HARDEN_FACTOR_PROB_MAX = 0.85
HARDEN_INTERVAL_LO_MIN = 1.5
HARDEN_INTERVAL_HI_MIN = 4.0
HARDEN_ANG_PUSH_MAX = 0.6
HARDEN_RESET_TILT_MAX = 0.08
# R37 factors and reset terms this GPU env does NOT draw yet (RealEarthEnv does). The card declares them nominal, so a
# warp-trained card fails the R37 check until they are ported: it never claims randomisation that did not happen.
NOT_RANDOMISED: tuple[str, ...] = ()  # (2026-12-02: all of R37 is drawn here too, as in RealEarthEnv)
RESET_YAW = True
N_PRIV = 11
EPISODE_S = 15.0
TASK_WEIGHTS = {"task_torque_sat": -4.0, "task_joint_stop": -4.0}
TORQUE_SOFT_FRAC = 0.70
STOP_MARGIN_RAD = 0.04
# Opt-in A/B reward shaping (--r1-shaping, default OFF) from unitree_rl_mjlab velocity config.
# == unite_train.R1_SHAPING_WEIGHTS / thresholds (asserted by the trainer when it builds this pool)
R1_SHAPING_WEIGHTS = {
    "task_foot_slip": -0.25,  # unitree_rl_mjlab rewards.feet_slip weight (-0.25)
    "task_torque_rate": -2e-5,  # smoothness penalty on d(tau)^2 (scaled alongside torque_l2=-1e-5)
    "task_air_time": 0.5,  # swing air-time reward on touchdown (unitree_rl_mjlab gait scale 0.5)
}
FOOT_CONTACT_Z_M = 0.025  # left_foot/right_foot site height threshold above local ground (site is at sole bottom z=0)
AIR_TIME_MIN_S = 0.15  # minimum swing time before touchdown bonus starts
AIR_TIME_CAP_S = 0.35  # cap on (air_time - AIR_TIME_MIN_S)
SHAPING_CMD_THRESH = 0.1  # active when ||cmd_xy|| + |cmd_wz| > 0.1 (matches unitree_rl_mjlab)


def quat_to_mat(q):
    """Batched role_obs.quat_to_mat: (B, 4) w,x,y,z -> (B, 3, 3), identity for a zero quaternion."""
    import torch

    w, x, y, z = q.unbind(-1)
    n = w * w + x * x + y * y + z * z
    s = torch.where(n < 1e-12, torch.zeros_like(n), 2.0 / n.clamp_min(1e-30))
    rows = [
        torch.stack([1 - s * (y * y + z * z), s * (x * y - z * w), s * (x * z + y * w)], -1),
        torch.stack([s * (x * y + z * w), 1 - s * (x * x + z * z), s * (y * z - x * w)], -1),
        torch.stack([s * (x * z - y * w), s * (y * z + x * w), 1 - s * (x * x + y * y)], -1),
    ]
    return torch.stack(rows, -2)


def gravity_in_body(quat, gravity):
    """Batched unite_eval.gravity_in_body: R(q)^T (g / |g|) per row; world -z where |g| is ~0."""
    import torch

    n = gravity.norm(dim=-1, keepdim=True)
    down = torch.tensor([0.0, 0.0, -1.0], dtype=gravity.dtype, device=gravity.device).expand_as(gravity)
    g = torch.where(n < 1e-9, down, gravity / n.clamp_min(1e-30))
    return (quat_to_mat(quat).transpose(-1, -2) @ g.unsqueeze(-1)).squeeze(-1)


def backend_versions() -> dict:
    import importlib.metadata as md

    out = {}
    for pkg in ("mujoco", "mujoco-warp", "warp-lang", "torch"):
        try:
            out[pkg] = md.version(pkg)
        except md.PackageNotFoundError:
            out[pkg] = None
    return out


class WarpEnvPool:
    """num_envs RealEarthEnv worlds on one GPU. Drop-in for unite_train._EnvPool (same reset/step/close contract)."""

    push_on_prob = FACTOR_ON_PROB  # == RealEarthEnv.push_on_prob; the trainer sets it from --push-on-prob
    push_back_frac = None  # == RealEarthEnv.push_back_frac; the trainer sets it from --push-back-frac
    slope_on_prob = FACTOR_ON_PROB  # == RealEarthEnv.slope_on_prob; the trainer sets it from --slope-on-prob
    harden_level = 0.0  # == RealEarthEnv.harden_level; the trainer sets it during --harden
    latency_jitter_prob = 0.0  # Item #11: per-step DDS packet jitter prob within [0, max_delay] (0.0 = constant)

    def set_harden(self, level: float) -> None:
        self.harden_level = float(min(1.0, max(0.0, level)))

    def _push_interval_bounds(self) -> tuple[float, float]:
        lo, hi = (float(x) for x in self.env_def["randomisation_min"]["push_interval_s"])
        h = 0.0 if self.posture_on else float(self.harden_level)
        if h <= 0.0:
            return lo, hi
        return lo - (lo - HARDEN_INTERVAL_LO_MIN) * h, hi - (hi - HARDEN_INTERVAL_HI_MIN) * h

    def __init__(
        self,
        creature: str,
        skill: str,
        seed: int,
        num_envs: int,
        task_reward=None,
        device: str = "cuda:0",
        nconmax: int = NCONMAX_PER_WORLD,
        njmax: int = NJMAX_PER_WORLD,
        task_reward_fn=None,
        r1_shaping: bool = False,
    ):
        import mujoco
        import mujoco_warp as mjw
        import torch
        import warp as wp

        if task_reward and task_reward_fn is None:
            raise SystemExit(
                "--task-reward plugins need a vectorized 'def reward_torch(state)' function to run on --backend warp "
                "(otherwise use --backend cpu)"
            )
        self.task_reward_fn = task_reward_fn
        if not torch.cuda.is_available():
            raise SystemExit("--backend warp needs a CUDA GPU and the CUDA build of torch (see unite_warp_env.py)")
        wp.config.log_level = wp.LOG_WARNING  # no per-kernel module load lines in the training log
        wp.init()
        self.wp, self.mjw, self.torch = wp, mjw, torch
        self.workers = 1
        self.creature, self.skill = creature, skill
        self.N = N = int(num_envs)
        self.dev = dev = torch.device(device)
        # One CUDA stream for Warp and torch: every torch op (env maths and the trainer's policy/update) is ordered
        # with the captured physics graph, so no torch write to qpos/ctrl can race a Warp kernel.
        wdev = wp.get_device(str(dev))
        torch.cuda.set_device(dev)
        torch.cuda.synchronize(dev)  # whatever the trainer queued on the old stream (the policy's init) is done
        torch.cuda.set_stream(wp.stream_to_torch(wdev.stream))
        self.gen = torch.Generator(device=dev).manual_seed(int(seed))

        self.env_def = T.load_envelope()
        self.posture = P.posture_of(skill)  # (R49) standing, gantry or supine, as RealEarthEnv
        self.posture_on = self.posture != P.STANDING
        self.app_id = E.app_scene_of(skill)  # (R53) the app's objects and extra inputs, as RealEarthEnv
        self.m, self.c = E._build_eval_model(creature, posture=self.posture, app=self.app_id)
        self.terrain_cell_m = TR.warp_safe_cell_m(self.m)
        if self.terrain_cell_m > TR.CELL_M + 1e-6:
            # Wide human geoms (e.g. Kim/Grandma capsules) overlap >50 cells on the 4 cm hfield and overflow
            # MuJoCo Warp's per-geom-pair 50-prism buffer (OverflowType.HFIELD). Re-build with max-pooled grid.
            self.m, self.c = E._build_eval_model(
                creature, posture=self.posture, app=self.app_id, terrain_cell_m=self.terrain_cell_m
            )
        m, c = self.m, self.c
        self.app = A.AppScene(m, A.load(self.app_id)) if self.app_id else None
        if m.nq < 7 or m.nv < 6 or int(m.jnt_type[0]) != int(mujoco.mjtJoint.mjJNT_FREE):
            raise SystemExit(f"{creature}: the GPU env needs a floating base (free joint first)")
        if m.na:
            raise SystemExit(f"{creature}: actuator activations (na={m.na}) are not handled by the GPU env")
        self.control_dt = float(c["physics"]["control_dt"])
        self.decimation = int(c["physics"]["decimation"])
        self.max_steps = int(round(EPISODE_S / self.control_dt))
        jm = E._joint_maps(m, c)
        self.jm = jm
        self.n_roles = len(jm["roles"])
        self.n_obs = int(c["observation"]["n_obs"])
        self.slots = {
            s["name"]: (int(s["start"]), int(s["size"]), float(s["scale"])) for s in c["observation"]["slots"]
        }

        d0 = mujoco.MjData(m)
        mujoco.mj_resetData(m, d0)
        if m.nkey > 0:
            mujoco.mj_resetDataKeyframe(m, d0, 0)
        mujoco.mj_forward(m, d0)
        self.home_z = float(d0.qpos[2])
        term = self.env_def["env"]["termination"]
        self.fall_h = float(term["fall_height_frac"]) * self.home_z
        self.fall_gz = float(term["fall_upright_min"])
        self._base_fall_h = self.fall_h
        self._base_fall_gz = self.fall_gz
        self.is_getup = skill in ("getup", "get_up")
        self.getup_fall_armed = torch.zeros(self.N, dtype=torch.bool, device=dev)
        self.getup_upright_steps = torch.zeros(self.N, dtype=torch.long, device=dev)
        if self.is_getup:  # fall-recovery curriculum starts fallen: arm fall termination on standing starts & after recovery
            self.fall_h, self.fall_gz = 0.0, 0.0
        self.anchor = P.anchor_mocap_id(m)
        if self.posture_on:  # RealEarthEnv.__init__: the posture's reset pose replaces the keyframe; no fall rule
            ks = P.key_state(creature, self.posture)
            d0.qpos[:] = ks["qpos"]
            P.place_anchor(m, d0, self.anchor)
            mujoco.mj_forward(m, d0)
            self.home_z = float(d0.qpos[2])
            self.fall_h, self.fall_gz = 0.0, 0.0
            self.motion = P.Motion(skill, E._joint_maps(m, c)["roles"])
            self.limits = dict(P.skill_def(skill)["limits"])
        # From the model, not self.base_mass: that tensor is only built further down (from the Warp model), and
        # reading it here crashed every --backend warp run. Same sum as pocontract_lib / unite_eval (world excluded).
        self.total_mass = float(np.sum(m.body_mass[1:])) if m.nbody > 1 else 1.0

        f64 = lambda x: torch.as_tensor(np.asarray(x, dtype=np.float64), device=dev)  # noqa: E731
        i64 = lambda x: torch.as_tensor(np.asarray(x, dtype=np.int64), device=dev)  # noqa: E731
        self.key_qpos = f64(d0.qpos)
        self.key_qvel = f64(d0.qvel)
        self.key_ctrl = f64(d0.ctrl)

        # role tables (RealEarthEnv / unite_eval index maps)
        self.act_ri = i64(sorted(jm["act"]))
        self.act_ai = i64([jm["act"][ri] for ri in sorted(jm["act"])])
        self.act_on = torch.as_tensor(jm["mask"][sorted(jm["act"])] != 0, device=dev)
        self.q_ri = i64(sorted(jm["qpos"]))
        self.q_adr = i64([jm["qpos"][ri] for ri in sorted(jm["qpos"])])
        # observation: role -> qpos/qvel address for roles with a joint (role_obs's joint_of_role); 0 elsewhere
        ro_q = np.zeros(self.n_roles, dtype=np.int64)
        ro_v = np.zeros(self.n_roles, dtype=np.int64)
        has = np.zeros(self.n_roles, dtype=np.float64)
        role_joint = {}
        for j in c["morphology"]["joints"]:
            r = j.get("role")
            if r and r in jm["roles"]:
                role_joint[jm["roles"].index(r)] = j["name"]
        for ri, jn in jm["jnt"].items():
            if role_joint.get(ri) == jn:
                ro_q[ri], ro_v[ri], has[ri] = jm["qpos"][ri], jm["qvel"][ri], 1.0
        self.obs_qadr, self.obs_vadr = i64(ro_q), i64(ro_v)
        self.obs_on = f64(has * (jm["mask"] != 0))  # role_obs: masked roles and roles without a joint stay 0
        default_of_role = np.zeros(self.n_roles)
        for ri, jn in role_joint.items():
            default_of_role[ri] = float(
                next(j for j in c["morphology"]["joints"] if j["name"] == jn).get("default") or 0.0
            )
        self.obs_default = f64(default_of_role)
        self.role_mask_f32 = torch.as_tensor(np.asarray(c["roles"]["mask"], dtype=np.float32), device=dev)
        morph = np.asarray(c["roles"]["morphology_desc"], dtype=np.float32)
        self.morph_desc = torch.as_tensor(morph, device=dev)
        self.default = f64(jm["default"])
        self.scale = f64(jm["scale"])
        self.soft_lo, self.soft_hi = f64(jm["soft_lo"]), f64(jm["soft_hi"])
        self.hard_lo, self.hard_hi = f64(jm["hard_lo"]), f64(jm["hard_hi"])
        self.clip_lo, self.clip_hi = float(jm["clip_lo"]), float(jm["clip_hi"])
        # the robot's safety guard on every target (unite_deploy_guard), as RealEarthEnv; None without one
        skill_lim = (P.skill_def(skill) or {}).get("limits") if self.posture_on else None
        self.guard = DG.DeployGuard.for_creature(creature, c, jm, sorted(jm["act"]), self.control_dt, skill_lim)
        self.act_qadr = i64([jm["qpos"][ri] for ri in sorted(jm["act"])])
        self.reset_qadr = i64([jm["qpos"][ri] for ri in jm["qpos"]])
        self.reset_default = f64([jm["default"][ri] for ri in jm["qpos"]])
        if self.posture_on:  # tracked joints of the posture task terms (RealEarthEnv._t_*)
            q_sorted = np.array(sorted(jm["qpos"]), dtype=np.int64)
            t_ri = q_sorted[jm["mask"][q_sorted] != 0]
            self.t_ri = i64(t_ri)
            self.t_roles = [int(ri) for ri in t_ri]
            self.t_adr = i64([jm["qpos"][ri] for ri in t_ri])
            self.t_vadr = i64([jm["qvel"][ri] for ri in t_ri])
            self.t_move = f64(P.move_mask(self.motion, t_ri))
            self.up_body = f64(P.key_state(creature, self.posture)["up_body"])

        # ---- MuJoCo Warp model (per-world R37 fields) and data
        batched = (
            "geom_friction",
            "body_mass",
            "actuator_forcerange",
            "actuator_gainprm",
            "actuator_biasprm",
            "dof_frictionloss",
            "dof_armature",
            "body_ipos",
        )
        self.mw = mjw.put_model(m, batch_sizes={k: N for k in batched})
        self.mw.opt.gravity = wp.array(
            np.tile(np.asarray(m.opt.gravity, dtype=np.float32), (N, 1)), dtype=wp.vec3, device=wdev
        )  # per-world gravity: the slope (MuJoCo Warp indexes it per world)
        # The contract's solver and line-search iteration caps (R1: 10 / 20) are reached on hard contacts, as on CPU
        # MuJoCo, which stops there silently: no warning for those. Buffer overflows still warn, and check() stops the
        # run on them.
        quiet = int(mjw.OverflowType.ITERATIONS) | int(mjw.OverflowType.LS_ITERATIONS)
        self.mw.opt.warn_overflow = int(self.mw.opt.warn_overflow) & ~quiet
        eff_nconmax = max(int(nconmax), int(d0.ncon) * 2)
        eff_njmax = max(int(njmax), int(d0.nefc) * 2, eff_nconmax * 4)
        self.dw = mjw.put_data(m, d0, nworld=N, nconmax=eff_nconmax, njmax=eff_njmax)
        tt = wp.to_torch
        self.qpos, self.qvel, self.ctrl = tt(self.dw.qpos), tt(self.dw.qvel), tt(self.dw.ctrl)
        self.qacc_ws = tt(self.dw.qacc_warmstart)
        self.mocap = tt(self.dw.mocap_pos)  # (N, nmocap, 3): the rocky terrain's per-world placement
        self.mocap_quat = tt(self.dw.mocap_quat)  # (N, nmocap, 4): the gantry anchor's per-world orientation
        self.terrain_mid, self.terrain_top = TR.mocap_id(m), TR.max_rough_m(m)
        self.act_force = tt(self.dw.actuator_force)
        self.f_fric, self.f_mass = tt(self.mw.geom_friction), tt(self.mw.body_mass)
        self.f_frange, self.f_grav = tt(self.mw.actuator_forcerange), tt(self.mw.opt.gravity)
        self.base_fric = self.f_fric[0].clone()
        self.base_mass = self.f_mass[0].clone()
        self.base_frange = self.f_frange[0].clone()
        self.base_grav = self.f_grav[0].clone()
        self.f_gain, self.f_bias = tt(self.mw.actuator_gainprm), tt(self.mw.actuator_biasprm)
        self.f_floss, self.f_arm = tt(self.mw.dof_frictionloss), tt(self.mw.dof_armature)
        self.f_ipos = tt(self.mw.body_ipos)
        self.base_gain, self.base_bias = self.f_gain[0].clone(), self.f_bias[0].clone()
        self.base_floss, self.base_arm = self.f_floss[0].clone(), self.f_arm[0].clone()
        self.base_ipos = self.f_ipos[0].clone()
        self.nconmax, self.njmax = eff_nconmax, eff_njmax
        self.xpos, self.xquat = tt(self.dw.xpos), tt(self.dw.xquat)  # (N, nbody, 3) / (N, nbody, 4)
        self.site_xpos = tt(self.dw.site_xpos) if m.nsite > 0 and hasattr(self.dw, "site_xpos") else None
        self.r1_shaping = bool(r1_shaping)
        foot_ids = [mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_SITE, s) for s in ("left_foot", "right_foot")]
        self.foot_sids = i64(foot_ids) if all(i >= 0 for i in foot_ids) else None

        with wp.ScopedCapture(device=wdev) as cap:
            mjw.step(self.mw, self.dw)
        self._graph = cap.graph

        # ---- per-world episode state (RealEarthEnv attributes, batched)
        z = lambda *s, dt=torch.float64: torch.zeros(*s, dtype=dt, device=dev)  # noqa: E731
        self.max_delay = int(
            round(float(self.env_def["randomisation_min"]["action_latency_ms"][1]) / (self.control_dt * 1000.0))
        )
        self.hist = z(self.max_delay + 1, N, self.n_roles, dt=torch.float32)  # hist[k] = raw action k steps ago
        self.delay = z(N, dt=torch.long)
        self._env_arange = torch.arange(N, device=dev)  # preallocated index buffer (zero per-step alloc)
        self.dr = z(N)  # each episode's dr_scale (obs noise uses it, as RealEarthEnv does)
        self.step_count = z(N, dt=torch.long)
        self.gait_phase = z(N)
        self.start_in_cycle = 0.0  # gantry skills: the share of resets that start part-way through the motion
        self.prev_act = z(N, self.n_roles, dt=torch.float32)
        self.guard_last = z(N, len(sorted(jm["act"])))  # the guard's previous target per world (reset: joint angles)
        self.cmd = z(N, 3)
        self.pending = z(N, 3)  # posture skills: the next command, latched at a cycle boundary (RealEarthEnv)
        self.has_pending = z(N, dt=torch.bool)
        self.cmd_timer = z(N, dt=torch.long)
        self.push_timer = z(N, dt=torch.long)
        self.push_mps = z(N)
        self.gyro_bias = z(N, 3)
        self.joint_offset = z(N, len(self.obs_qadr))  # per-world encoder offset (R37 joint_offset_rad)
        self.ep_ret = z(N)
        self.ep_len = z(N, dt=torch.long)
        if self.r1_shaping:
            self.rough_m = z(N)
            self.prev_act_force = z(N, m.nu)
            self.prev_foot_xy = z(N, 2, 2)
            self.foot_in_contact = torch.ones(N, 2, dtype=torch.bool, device=dev)
            self.foot_air_time = z(N, 2)
        if self.app is not None:  # R53 per-world app state (unite_app.AppScene.reset's keys)
            self.app_st = {
                k: z(N, 2) if k in ("spot", "spawn") else z(N)
                for k in (
                    "spot",
                    "spawn",
                    "apex",
                    "touched",
                    "free",
                    "on_floor",
                    "since_touch",
                    "bounces",
                    "clean",
                    "touches",
                )
            }
        rw = T.reward_weights(self.env_def)  # the envelope's weights x the run's --reward-scale
        self.core_terms = list(self.env_def["reward"]["core_terms"].keys())
        self.w = {k: float(rw[k]) for k in self.core_terms}
        self.ns = self.env_def["obs_noise_min_std"]
        self.wall_physics = 0.0
        self.env_steps = 0

    # ------------------------------------------------------------------------------------------------ helpers
    def _u(self, lo, hi, *shape):
        return lo + (hi - lo) * torch_rand(self, *shape)

    def info(self) -> dict:
        """The backend block of the training card."""
        torch = self.torch
        v = backend_versions()
        return {
            "name": "warp",
            "mujoco": v["mujoco"],
            "mujoco_warp": v["mujoco-warp"],
            "warp": v["warp-lang"],
            "torch": v["torch"],
            "gpu": torch.cuda.get_device_name(self.dev),
            "worlds": self.N,
            "nconmax_per_world": self.nconmax,
            "njmax_per_world": self.njmax,
            "slope": "tilted gravity per world (as RealEarthEnv and the eval), true-gravity IMU",
            "terrain": f"rocky heightfield ({self.terrain_cell_m:.2f} m cell) on a mocap body, per-world mocap_pos",
        }

    def overflow(self) -> dict:
        """Contact/constraint use vs the buffers (MuJoCo Warp drops what does not fit)."""
        nacon = int(self.dw.nacon.numpy()[0])
        nefc = self.wp.to_torch(self.dw.nefc)
        return {
            "contacts_total": nacon,
            "contacts_cap": int(self.dw.naconmax),
            "max_constraints_per_world": int(nefc.max()),
            "njmax": self.njmax,
        }

    def check(self) -> dict:
        """Raise if the contact or constraint buffers overflowed (MuJoCo Warp would silently drop rows, i.e. wrong
        physics); the trainer calls this once per iteration. Returns the use."""
        use = self.overflow()
        if use["contacts_total"] > use["contacts_cap"] or use["max_constraints_per_world"] > self.njmax:
            raise SystemExit(f"MuJoCo Warp buffers overflowed: {use}; raise --warp-nconmax / --warp-njmax")
        return use

    # ------------------------------------------------------------------------------------------------ R37 + R36 reset
    def _reset(self, ids, dr_scale: float) -> None:
        torch = self.torch
        k = int(ids.numel())
        if k == 0:
            return
        dr_scale = float(min(1.0, max(0.0, dr_scale)))
        dr = self.env_def["randomisation_min"]
        dev = self.dev
        self.dr[ids] = dr_scale

        h = 0.0 if self.posture_on else float(self.harden_level)
        base_p = (
            FACTOR_ON_PROB
            if h <= 0.0
            else min(HARDEN_FACTOR_PROB_MAX, FACTOR_ON_PROB + (HARDEN_FACTOR_PROB_MAX - FACTOR_ON_PROB) * h)
        )
        push_p = (
            self.push_on_prob
            if h <= 0.0
            else min(
                HARDEN_PUSH_PROB_MAX,
                max(self.push_on_prob, FACTOR_ON_PROB + (HARDEN_PUSH_PROB_MAX - FACTOR_ON_PROB) * h),
            )
        )
        slope_p = (
            self.slope_on_prob
            if h <= 0.0
            else min(
                HARDEN_SLOPE_PROB_MAX,
                max(self.slope_on_prob, FACTOR_ON_PROB + (HARDEN_SLOPE_PROB_MAX - FACTOR_ON_PROB) * h),
            )
        )
        push_mult = 1.0 + (HARDEN_PUSH_SCALE_MAX - 1.0) * h

        def strength(on_prob=base_p):
            """Per world: 0 (factor off this episode) or a stage-scaled strength in [FACTOR_MIN_STRENGTH, 1]."""
            on = torch_rand(self, k) < on_prob
            s = self._u(FACTOR_MIN_STRENGTH, 1.0, k) * dr_scale
            s = torch.where(torch_rand(self, k) < FACTOR_CORNER_PROB, torch.full_like(s, dr_scale), s)
            return torch.where(on, s, torch.zeros_like(s))

        def two_sided(key, nominal):
            s = strength()
            edge = torch.where(torch_rand(self, k) < 0.5, float(dr[key][0]), float(dr[key][1])).double()
            return nominal + (edge - nominal) * s

        fric = self.base_fric.expand(k, -1, -1).clone()
        mass = self.base_mass.expand(k, -1).clone()
        frange = self.base_frange.expand(k, -1, -1).clone()
        grav = self.base_grav.expand(k, -1).clone()
        gain = self.base_gain.expand(k, -1, -1).clone()
        bias = self.base_bias.expand(k, -1, -1).clone()
        floss = self.base_floss.expand(k, -1).clone()
        arm = self.base_arm.expand(k, -1).clone()
        ipos = self.base_ipos.expand(k, -1, -1).clone()
        joff = torch.zeros(k, self.joint_offset.shape[1], dtype=torch.float64, device=dev)
        rough = torch.zeros(k, dtype=torch.float64, device=dev)
        if dr_scale > 0.0:
            fric[:, :, 0] = two_sided("floor_friction", 0.8)[:, None].to(fric.dtype)
            mass = mass * two_sided("body_mass_scale", 1.0)[:, None].to(mass.dtype)
            if "base_payload_mass_frac" in dr:
                payload = two_sided("base_payload_mass_frac", 0.0) * self.total_mass
            else:
                payload = two_sided("base_payload_kg", 0.0)
            min_root_mass = max(0.05 * float(self.base_mass[1]), 1e-3)
            mass[:, 1] = torch.clamp(mass[:, 1].double() + payload, min=min_root_mass).to(mass.dtype)
            frange = frange * two_sided("motor_strength_scale", 1.0)[:, None, None].to(frange.dtype)
            slope = torch.deg2rad(float(dr["terrain_slope_max_deg"][1]) * strength(slope_p))
            hdg = self._u(-math.pi, math.pi, k)
            g = abs(float(self.base_grav[2]))
            tilted = torch.stack(
                [g * torch.sin(slope) * torch.cos(hdg), g * torch.sin(slope) * torch.sin(hdg), -g * torch.cos(slope)],
                -1,
            ).to(grav.dtype)
            grav = torch.where((slope > 0.0)[:, None], tilted, grav)
            lat_ms = float(dr["action_latency_ms"][1]) * strength()
            delay = torch.round(lat_ms / (self.control_dt * 1000.0)).long().clamp(0, self.max_delay)
            push = float(dr["push_max_mps"][1]) * push_mult * strength(push_p)
            gb = float(dr["imu_gyro_bias_rad_s"][1]) * strength()
            gyro = (2.0 * torch_rand(self, k, 3) - 1.0) * gb[:, None]
            # the rest of R37, as RealEarthEnv.reset: position servos kp = gainprm[0] = -biasprm[1], kv = -biasprm[2]
            kp = two_sided("kp_scale", 1.0)[:, None]
            gain[:, :, 0] = (gain[:, :, 0].double() * kp).to(gain.dtype)
            bias[:, :, 1] = (bias[:, :, 1].double() * kp).to(bias.dtype)
            bias[:, :, 2] = (bias[:, :, 2].double() * two_sided("kd_scale", 1.0)[:, None]).to(bias.dtype)
            floss = (floss.double() * two_sided("joint_friction_scale", 1.0)[:, None]).to(floss.dtype)
            arm = (arm.double() * two_sided("armature_scale", 1.0)[:, None]).to(arm.dtype)
            if ipos.shape[1] > 1:
                com = float(dr["com_offset_m"][1]) * strength()
                ipos[:, 1] = (ipos[:, 1].double() + (2.0 * torch_rand(self, k, 3) - 1.0) * com[:, None]).to(ipos.dtype)
            jo = float(dr["joint_offset_rad"][1]) * strength()
            joff = (2.0 * torch_rand(self, k, joff.shape[1]) - 1.0) * jo[:, None]
            rough = float(dr["terrain_rough_max_m"][1]) * strength()
        else:
            delay = torch.zeros(k, dtype=torch.long, device=dev)
            push = torch.zeros(k, dtype=torch.float64, device=dev)
            gyro = torch.zeros(k, 3, dtype=torch.float64, device=dev)
        if self.posture_on:  # drawn as for standing, then zeroed: push, slope and roughness do not apply (R49)
            push = torch.zeros_like(push)
            grav = self.base_grav.expand(k, -1).clone()
            rough = torch.zeros_like(rough)
        self.f_fric[ids] = fric
        self.f_mass[ids] = mass
        self.f_frange[ids] = frange
        self.f_grav[ids] = grav
        self.delay[ids] = delay
        self.push_mps[ids] = push
        self.gyro_bias[ids] = gyro
        self.f_gain[ids] = gain
        self.f_bias[ids] = bias
        self.f_floss[ids] = floss
        self.f_arm[ids] = arm
        self.f_ipos[ids] = ipos
        self.joint_offset[ids] = joff

        # mj_resetData + keyframe 0, joints at default + N(0, 0.03), at rest
        qp = self.key_qpos.expand(k, -1).clone()
        qp[:, self.reset_qadr] = self.reset_default + 0.03 * torch_randn(self, k, self.reset_qadr.numel())
        if qp.shape[1] >= 7:  # any heading: yaw about world z times the keyframe orientation (RealEarthEnv.reset)
            half = 0.5 * self._u(-math.pi, math.pi, k)
            w1, z1 = torch.cos(half), torch.sin(half)
            w2, x2, y2, z2 = (qp[:, 3 + i].double() for i in range(4))
            qp[:, 3:7] = torch.stack(
                [w1 * w2 - z1 * z2, w1 * x2 - z1 * y2, w1 * y2 + z1 * x2, w1 * z2 + z1 * w2], -1
            ).to(qp.dtype)
            if self.is_getup:
                u = torch_rand(self, k, 1).squeeze(-1)
                side = torch.where(torch_rand(self, k, 1).squeeze(-1) < 0.5, 1.0, -1.0)
                is_quad = (str(self.c.get("kind") or "").lower() == "quadruped") or (self.home_z < 0.45)
                if is_quad:
                    m_sup = u < 0.25
                    m_pro = (u >= 0.25) & (u < 0.50)
                    m_side = (u >= 0.50) & (u < 0.70)
                    m_apply = u < 0.80  # remaining 20% keep standing keyframe 0 + noise
                    sup_r = math.pi + self._u(-0.30, 0.30, k)
                    sup_p = self._u(-0.25, 0.25, k)
                    sup_z = max(0.18, 0.65 * self.home_z)
                    pro_r = self._u(-0.35, 0.35, k)
                    pro_p = self._u(-0.35, 0.35, k)
                    pro_z = max(0.28, 0.90 * self.home_z)
                    side_angle = 0.5 * math.pi
                    side_z = max(0.24, 0.85 * self.home_z)
                    stmb_z = max(0.30, 0.95 * self.home_z)
                else:
                    p_sup = 0.10 + 0.125 * dr_scale
                    p_pro = p_sup + (0.10 + 0.125 * dr_scale)
                    p_side = p_pro + 0.20
                    p_stmb = p_side + (0.35 - 0.20 * dr_scale)
                    m_sup = u < p_sup
                    m_pro = (u >= p_sup) & (u < p_pro)
                    m_side = (u >= p_pro) & (u < p_side)
                    m_apply = u < p_stmb  # remaining 25% -> 20% keep standing keyframe 0 + noise
                    sup_r = self._u(-0.25, 0.25, k)
                    sup_p = -0.5 * math.pi + self._u(-0.25, 0.25, k)
                    sup_z = max(0.16, 0.30 * self.home_z)
                    pro_r = self._u(-0.25, 0.25, k)
                    pro_p = 0.5 * math.pi + self._u(-0.25, 0.25, k)
                    pro_z = max(0.16, 0.30 * self.home_z)
                    side_angle = (0.35 + 0.15 * dr_scale) * math.pi
                    side_z = max(0.24, (0.45 - 0.10 * dr_scale) * self.home_z)
                    stmb_z = max(0.55, 0.72 * self.home_z)
                side_r, side_p = side * side_angle + self._u(-0.25, 0.25, k), self._u(-0.25, 0.25, k)
                stmb_r, stmb_p = self._u(-0.6, 0.6, k), self._u(-0.6, 0.6, k)
                g_roll = torch.where(m_sup, sup_r, torch.where(m_pro, pro_r, torch.where(m_side, side_r, stmb_r)))
                g_pitch = torch.where(m_sup, sup_p, torch.where(m_pro, pro_p, torch.where(m_side, side_p, stmb_p)))
                g_z = torch.where(
                    m_sup,
                    torch.full((k,), sup_z, dtype=qp.dtype, device=qp.device),
                    torch.where(
                        m_pro,
                        torch.full((k,), pro_z, dtype=qp.dtype, device=qp.device),
                        torch.where(
                            m_side,
                            torch.full((k,), side_z, dtype=qp.dtype, device=qp.device),
                            torch.full((k,), stmb_z, dtype=qp.dtype, device=qp.device),
                        ),
                    ),
                )
                cr, sr = torch.cos(0.5 * g_roll), torch.sin(0.5 * g_roll)
                cp, sp = torch.cos(0.5 * g_pitch), torch.sin(0.5 * g_pitch)
                tw, tx, ty, tz = cp * cr, cp * sr, sp * cr, -sp * sr
                w2, x2, y2, z2 = (qp[:, 3 + i].double() for i in range(4))
                qt = torch.stack(
                    [
                        w2 * tw - x2 * tx - y2 * ty - z2 * tz,
                        w2 * tx + x2 * tw + y2 * tz - z2 * ty,
                        w2 * ty - x2 * tz + y2 * tw + z2 * tx,
                        w2 * tz + x2 * ty - y2 * tx + z2 * tw,
                    ],
                    -1,
                )
                qt = qt / qt.norm(dim=-1, keepdim=True).clamp_min(1e-12)
                qp[:, 3:7] = torch.where(m_apply[:, None], qt.to(qp.dtype), qp[:, 3:7])
                qp[:, 2] = torch.where(m_apply, g_z, qp[:, 2])
                q_noise = self.reset_default + 0.20 * torch_randn(self, k, self.reset_qadr.numel())
                jnt_map = self.jm.get("jnt", {})
                if len(self.jm.get("qpos", {})) == self.reset_qadr.numel():
                    import mujoco

                    lo_list, hi_list = [], []
                    for ri in self.jm["qpos"]:
                        jn = jnt_map.get(ri)
                        j_idx = mujoco.mj_name2id(self.m, mujoco.mjtObj.mjOBJ_JOINT, jn) if jn else -1
                        if j_idx >= 0 and self.m.jnt_limited[j_idx]:
                            lo_v = float(self.m.jnt_range[j_idx, 0])
                            hi_v = float(self.m.jnt_range[j_idx, 1])
                            inset = 0.05 if (hi_v - lo_v) > 0.12 else 0.0
                            lo_list.append(lo_v + inset)
                            hi_list.append(hi_v - inset)
                        else:
                            lo_list.append(-1e9)
                            hi_list.append(1e9)
                    lo_t = torch.tensor(lo_list, dtype=q_noise.dtype, device=q_noise.device)
                    hi_t = torch.tensor(hi_list, dtype=q_noise.dtype, device=q_noise.device)
                    q_noise = torch.maximum(torch.minimum(q_noise, hi_t), lo_t)
                qp[:, self.reset_qadr] = torch.where(m_apply[:, None], q_noise, qp[:, self.reset_qadr])
                self.getup_fall_armed[ids] = ~m_apply
                self.getup_upright_steps[ids] = 0
            elif h > 0.0:
                tilt_lim = HARDEN_RESET_TILT_MAX * h
                roll = self._u(-tilt_lim, tilt_lim, k)
                pitch = self._u(-tilt_lim, tilt_lim, k)
                cr, sr = torch.cos(0.5 * roll), torch.sin(0.5 * roll)
                cp, sp = torch.cos(0.5 * pitch), torch.sin(0.5 * pitch)
                tw, tx, ty, tz = cp * cr, cp * sr, sp * cr, -sp * sr
                w2, x2, y2, z2 = (qp[:, 3 + i].double() for i in range(4))
                qt = torch.stack(
                    [
                        w2 * tw - x2 * tx - y2 * ty - z2 * tz,
                        w2 * tx + x2 * tw + y2 * tz - z2 * ty,
                        w2 * ty - x2 * tz + y2 * tw + z2 * tx,
                        w2 * tz + x2 * ty - y2 * tx + z2 * tw,
                    ],
                    -1,
                )
                qt = qt / qt.norm(dim=-1, keepdim=True).clamp_min(1e-12)
                qp[:, 3:7] = qt.to(qp.dtype)
        # R37 roughness: the rocky terrain (unite_terrain.placement, batched) risen `rough` through the floor at a
        # random shift, parked when 0; the creature lifted clear of it
        on = rough > 0.0
        s = torch.clamp(rough / self.terrain_top, max=1.0)
        shift = (2.0 * torch_rand(self, k, 2) - 1.0) * TR.SHIFT_MAX_M
        tpos = torch.stack(
            [
                torch.where(on, shift[:, 0], 0.0),
                torch.where(on, shift[:, 1], 0.0),
                torch.where(on, -(1.0 - s) * self.terrain_top, TR.OFF_Z_M),
            ],
            -1,
        )
        self.mocap[ids, self.terrain_mid] = tpos.to(self.mocap.dtype)
        if qp.shape[1] >= 3:
            qp[:, 2] = qp[:, 2] + rough.to(qp.dtype)
        if self.anchor >= 0:  # gantry: the anchor at the (yawed) hang pose, per world (unite_posture.place_anchor)
            self.mocap[ids, self.anchor] = qp[:, 0:3].to(self.mocap.dtype)
            self.mocap_quat[ids, self.anchor] = qp[:, 3:7].to(self.mocap_quat.dtype)
        if self.app is not None:  # R53: the ball on its spot for the new episode (unite_app.AppScene.reset)
            bq, bv, st = self.app.reset(
                torch, qp[:, 0:3].double(), qp[:, 3:7].double(), torch_rand(self, k, 4), self.app.assist_prob
            )  # training: the task's assist spawns (eval: none)
            qp[:, self.app.bq : self.app.bq + 7] = bq.to(qp.dtype)
            A.AppScene.write_state(self.app_st, ids, st)
        self.qpos[ids] = qp.to(self.qpos.dtype)
        self.guard_last[ids] = qp[:, self.act_qadr].double()
        self.qvel[ids] = self.key_qvel.to(self.qvel.dtype)
        if self.app is not None:
            self.qvel[ids, self.app.bv : self.app.bv + 6] = bv.to(self.qvel.dtype)
        self.qacc_ws[ids] = 0.0
        self.ctrl[ids] = self.key_ctrl.to(self.ctrl.dtype)

        self.step_count[ids] = 0
        self.gait_phase[ids] = 0.0
        self.prev_act[ids] = 0.0
        self.hist[:, ids] = 0.0
        self.has_pending[ids] = False
        self._sample_cmd(ids)
        if self.start_in_cycle > 0.0 and self.posture == "gantry":
            self._start_in_cycle(ids)
        plo, phi = self._push_interval_bounds()
        self.push_timer[ids] = torch.round(self._u(plo, phi, k) / self.control_dt).long()
        self.ep_ret[ids] = 0.0
        self.ep_len[ids] = 0
        if self.r1_shaping:
            self.rough_m[ids] = rough
            self.prev_act_force[ids] = 0.0
            self.foot_air_time[ids] = 0.0
            self.foot_in_contact[ids] = True

    def _start_in_cycle(self, ids) -> None:
        """Training only (unite_train.py sets start_in_cycle): put a share of the reset worlds at a random point of
        their motion, in its pose and at its speed. Every world otherwise starts at phase 0 and lives equally long, so
        a 0.5 s rollout shows the learner one slice of a 3-8 s cycle and it forgets the others (arm_reach and cheer,
        2026-12-16). Gantry only: a limb placed mid-motion under a lying body could start inside the floor."""
        torch = self.torch
        k = int(ids.numel())
        cmd = self.cmd[ids]
        on = P.cmd_active(cmd, torch) & (torch_rand(self, k) < self.start_in_cycle)
        phase = torch.where(on, torch_rand(self, k), torch.zeros_like(cmd[:, 0]))
        delta = self.motion.delta(phase, cmd, torch)
        ahead = self.motion.delta(P.advance_phase(phase, cmd, self.control_dt, torch)[0], cmd, torch)
        rate = torch.where(on[:, None], (ahead - delta) / self.control_dt, torch.zeros_like(delta))
        row, ri = ids[:, None], self.t_ri
        q = torch.clamp(self.qpos[row, self.t_adr].double() + delta[:, ri], self.hard_lo[ri], self.hard_hi[ri])
        self.qpos[row, self.t_adr] = q.to(self.qpos.dtype)
        self.qvel[row, self.t_vadr] = self.qvel[row, self.t_vadr] + rate[:, ri].to(self.qvel.dtype)
        act = (delta / self.scale.clamp_min(1e-6)).clamp(self.clip_lo, self.clip_hi).float()
        self.gait_phase[ids] = phase
        self.prev_act[ids] = act
        self.hist[:, ids] = act
        self.guard_last[ids] = self.qpos[ids][:, self.act_qadr].double()

    def _sample_cmd(self, ids, latch: bool = False) -> None:
        torch = self.torch
        k = int(ids.numel())
        if k == 0:
            return
        t = E.skill_task(self.skill)  # the skill's task, as RealEarthEnv (unite_eval.SKILL_TASKS)
        min_spd = float(t.get("min_speed_mps") or 0.0)
        if min_spd > 0.0 and t["vx"][0] < 0.0 < t["vx"][1]:
            hi = max(abs(float(t["vx"][0])), abs(float(t["vx"][1])))
            sign = torch.where(torch_rand(self, k) < 0.5, -1.0, 1.0).double()
            vx = sign * self._u(min(min_spd, hi), hi, k)
            cmd = torch.stack([vx, self._u(*t["vy"], k), self._u(*t["wz"], k)], -1)
        elif E.is_omni_locomotion(t):
            vx_lo, vx_hi = float(t["vx"][0]), float(t["vx"][1])
            vy_lo, vy_hi = float(t["vy"][0]), float(t["vy"][1])
            wz_lo, wz_hi = float(t["wz"][0]), float(t["wz"][1])
            u = torch_rand(self, k)
            # Base uniform omnidirectional draw
            vx = self._u(vx_lo, vx_hi, k)
            vy = self._u(vy_lo, vy_hi, k)
            wz = self._u(wz_lo, wz_hi, k)
            # 25%: forward + hard left turn
            m_left = u < 0.25
            vx = torch.where(m_left, self._u(max(0.0, vx_lo), vx_hi, k), vx)
            wz = torch.where(m_left, self._u(0.4 * wz_hi, wz_hi, k), wz)
            # 25%: forward + hard right turn
            m_right = (u >= 0.25) & (u < 0.50)
            vx = torch.where(m_right, self._u(max(0.0, vx_lo), vx_hi, k), vx)
            wz = torch.where(m_right, self._u(wz_lo, 0.4 * wz_lo, k), wz)
            # 15%: lateral strafe / reverse
            m_lat = (u >= 0.50) & (u < 0.65)
            vy_mag = max(abs(vy_lo), abs(vy_hi))
            vy_sgn = torch.where(torch_rand(self, k) < 0.5, -1.0, 1.0).double()
            vy_strong = (vy_sgn * self._u(0.4 * vy_mag, vy_mag, k)).clamp(vy_lo, vy_hi)
            vy = torch.where(m_lat, vy_strong, vy)
            if vx_lo < 0.0:
                m_rev = m_lat & (torch_rand(self, k) < 0.5)
                vx = torch.where(m_rev, self._u(vx_lo, 0.0, k), vx)
            # 10%: pure / sharp pivot turn in place (or tightest curve)
            m_piv = (u >= 0.65) & (u < 0.75)
            piv_vx = (
                self._u(max(vx_lo, -0.15), min(vx_hi, 0.25), k)
                if vx_lo <= 0.1
                else self._u(vx_lo, vx_lo + 0.35 * (vx_hi - vx_lo), k)
            )
            piv_wz = torch.where(
                torch_rand(self, k) < 0.5,
                self._u(0.5 * wz_hi, wz_hi, k),
                self._u(wz_lo, 0.5 * wz_lo, k),
            )
            vx = torch.where(m_piv, piv_vx, vx)
            vy = torch.where(m_piv, self._u(0.3 * vy_lo, 0.3 * vy_hi, k), vy)
            wz = torch.where(m_piv, piv_wz, wz)
            cmd = torch.stack([vx, vy, wz], -1)
        else:
            vx = self._u(*t["vx"], k)
            cmd = torch.stack([vx, self._u(*t["vy"], k), self._u(*t["wz"], k)], -1)
        if self.skill == "arm_wave":  # oversample near the vy=0 left/right arm boundary (strictly inside [-1, 1])
            near = torch_rand(self, k) < 0.25
            cmd[:, 1] = torch.where(near, self._u(-0.04, 0.04, k), cmd[:, 1])
        if t["still_prob"] > 0.0:
            still = torch_rand(self, k) < float(t["still_prob"])
            cmd = torch.where(still[:, None], torch.zeros_like(cmd), cmd)
        if latch and self.posture_on:  # a posture skill switches command only at a cycle boundary (R49)
            self.pending[ids] = cmd
            self.has_pending[ids] = True
        else:
            self.cmd[ids] = cmd
        lo, hi = self.env_def["env"]["command_resample_s"]
        self.cmd_timer[ids] = torch.round(self._u(float(lo), float(hi), k) / self.control_dt).long()

    # ------------------------------------------------------------------------------------------------ observation
    def build_obs(
        self, qpos, qvel, gravity, prev_act, cmd, gait_phase, gyro_bias=None, noise_std=None, joint_offset=None
    ):
        """The 131 floats per world (role_obs.RoleObs.build + true-gravity projected_gravity), float32. noise_std: per
        world dr_scale for the observation noise (None = clean)."""
        torch = self.torch
        B = qpos.shape[0]
        qpos = qpos.double()
        qvel = qvel.double()
        jp = qpos[:, self.obs_qadr]
        if joint_offset is not None:
            jp = jp + joint_offset
        jv = qvel[:, self.obs_vadr]
        quat = qpos[:, 3:7]
        angvel = qvel[:, 3:6]
        if gyro_bias is not None:
            angvel = angvel + gyro_bias
        ns = self.ns
        if noise_std is not None:
            s = noise_std.double()[:, None]
            jp = jp + torch_randn(self, *jp.shape) * (ns["joint_pos_rel"] * s)
            jv = jv + torch_randn(self, *jv.shape) * (ns["joint_vel"] * s)
            angvel = angvel + torch_randn(self, B, 3) * (ns["base_ang_vel"] * s)
        on = self.obs_on
        cmd = cmd.double()
        moved = (cmd.norm(dim=-1) >= 0.1).double()[:, None]
        ph = 2 * math.pi * gait_phase.double()
        g = gravity_in_body(quat, gravity.double())
        if noise_std is not None:
            g = g + torch_randn(self, B, 3) * (ns["projected_gravity"] * s)
        blocks = {
            "joint_pos_rel": (jp - self.obs_default) * on,
            "joint_vel": jv * on * self.slots["joint_vel"][2],
            "prev_action": prev_act.double() * on,
            "base_ang_vel": angvel * self.slots["base_ang_vel"][2],
            "projected_gravity": g,
            "velocity_commands": cmd,
            "gait_phase": torch.stack([torch.sin(ph), torch.cos(ph)], -1) * moved,
            "role_mask": self.role_mask_f32.expand(B, -1),
            "morphology_desc": self.morph_desc.expand(B, -1),
        }
        out = torch.zeros(B, self.n_obs, dtype=torch.float32, device=self.dev)
        for name, v in blocks.items():
            st, sz, _ = self.slots[name]
            out[:, st : st + sz] = v.to(torch.float32)
        return out

    def privileged(self, qpos=None, qvel=None):
        """RealEarthEnv.privileged, batched: true gravity and base velocity in the body frame, height above home,
        friction, latency (policy steps), motor strength - 1, 0.25 x payload."""
        torch = self.torch
        qpos = (self.qpos if qpos is None else qpos).double()
        qvel = (self.qvel if qvel is None else qvel).double()
        quat = qpos[:, 3:7]
        g_body = gravity_in_body(quat, self.f_grav.double())
        v_body = (quat_to_mat(quat).transpose(-1, -2) @ qvel[:, 0:3].unsqueeze(-1)).squeeze(-1)
        strength = self.f_frange[:, 0, 1].double() / float(self.base_frange[0, 1])
        payload = self.f_mass[:, 1].double() - float(self.base_mass[1])
        extra = torch.cat(
            [
                g_body,
                v_body,
                (qpos[:, 2] - self.home_z)[:, None],
                self.f_fric[:, 0, 0:1].double(),
                self.delay.double()[:, None],
                (strength - 1.0)[:, None],
                0.25 * payload[:, None],
            ],
            -1,
        )
        return extra.float()

    def _full_obs(self):
        # The noise std is each episode's dr_scale times the envelope's: exactly 0 (and the gyro bias 0) at dr_scale 0,
        # as in RealEarthEnv._obs.
        obs = self.build_obs(
            self.qpos,
            self.qvel,
            self.f_grav,
            self.prev_act,
            self.cmd,
            self.gait_phase,
            gyro_bias=self.gyro_bias,
            noise_std=self.dr,
            joint_offset=self.joint_offset,
        )
        if self.app is not None:  # R53: contract obs, then the app's extra inputs, then the critic's extras
            extra = self.app.observe(
                self.torch, self.qpos.double(), self.qvel.double(), self.xpos.double(), self.xquat.double(), self.app_st
            )
            return self.torch.cat([obs, extra.float(), self.privileged()], -1)
        return self.torch.cat([obs, self.privileged()], -1)

    # ------------------------------------------------------------------------------------------------ pool API
    def _sync_shaping_feet(self, ids) -> None:
        if self.r1_shaping and self.foot_sids is not None and self.site_xpos is not None and ids.numel():
            fpos = self.site_xpos[ids][:, self.foot_sids, :].double()
            self.prev_foot_xy[ids] = fpos[:, :, :2]
            self.foot_in_contact[ids] = fpos[:, :, 2] <= (FOOT_CONTACT_Z_M + self.rough_m[ids, None])

    def reset_tensor(self, dr_scale: float):
        """Zero-copy GPU reset returning the (N, 131 + N_PRIV) float32 observation tensor on self.dev."""
        torch = self.torch
        all_ids = torch.arange(self.N, device=self.dev)
        self._reset(all_ids, dr_scale)
        self._kinematics()
        self._sync_shaping_feet(all_ids)
        return self._full_obs()

    def _kinematics(self) -> None:
        """R53: body poses from the current qpos (the app's hand-to-ball inputs read them), as CpuApp does."""
        if self.app is not None or (self.r1_shaping and self.foot_sids is not None):
            self.mjw.kinematics(self.mw, self.dw)

    def reset(self, dr_scale: float) -> np.ndarray:
        return self.reset_tensor(dr_scale).cpu().numpy()

    def physics(self) -> None:
        """One control step of physics: `decimation` captured MuJoCo Warp steps with the ctrl already set."""
        for _ in range(self.decimation):
            self.wp.capture_launch(self._graph)

    def apply_action(self, acts):
        """Latency line, R7 action map, ctrl. Returns (raw action float32, previous raw action)."""
        torch = self.torch
        act = torch.as_tensor(acts, dtype=torch.float32, device=self.dev).reshape(self.N, self.n_roles)
        prev = self.prev_act
        self.hist = torch.roll(self.hist, 1, 0)
        self.hist[0] = act
        eff_delay = self.delay
        if self.latency_jitter_prob > 0.0 and self.max_delay > 0:
            j_on = (self.dr > 0.0) & (torch_rand(self, self.N) < float(self.latency_jitter_prob))
            j_step = torch.where(torch_rand(self, self.N) < 0.5, -1, 1)
            eff_delay = torch.where(j_on, (self.delay + j_step).clamp(0, self.max_delay), self.delay)
        applied = self.hist[eff_delay, self._env_arange]
        self.prev_act = act
        ri = self.act_ri
        a = applied[:, ri].double().clamp(self.clip_lo, self.clip_hi)
        q_star = torch.clamp(self.default[ri] + a * self.scale[ri], self.soft_lo[ri], self.soft_hi[ri])
        if self.guard is not None:  # what the robot's runner sends: slew-limited, torque-clipped
            q_star = self.guard.apply(q_star, self.guard_last, self.qpos[:, self.act_qadr].double())
            self.guard_last = q_star
        self.ctrl[:, self.act_ai] = torch.where(self.act_on, q_star, self.default[ri]).to(self.ctrl.dtype)
        return act, prev

    def reference_action(self, lead_steps: int = 1):
        """Posture skills: the raw action (N, n_roles) whose PD target is the skill's reference motion `lead_steps`
        control steps ahead of the clock, through the inverse of the R7 action map. A role the skill does not move
        gets 0 (hold the rest pose). The teacher of unite_train.py --reference-warmup; no reward is read from it."""
        if not self.posture_on:
            raise SystemExit("reference_action: only a posture skill has a reference motion (postures.json)")
        torch = self.torch
        phase = self.gait_phase
        for _ in range(max(0, int(lead_steps))):
            phase, _wrapped = P.advance_phase(phase, self.cmd, self.control_dt, torch)
        delta = self.motion.delta(phase, self.cmd, torch).double()
        return (delta / self.scale.clamp_min(1e-6)).clamp(self.clip_lo, self.clip_hi).float()

    def _push(self) -> None:
        """Branchless GPU push disturbance (zero .nonzero() / CUDA stream sync inside step_tensor)."""
        torch = self.torch
        self.push_timer -= 1
        hit = (self.push_mps > 0.0) & (self.push_timer <= 0)
        hit_f = hit.to(self.qvel.dtype)
        ang = self._u(-math.pi, math.pi, self.N)
        if self.push_back_frac is not None and self.qpos.shape[1] >= 7:  # RealEarthEnv: into the rear half
            q = self.qpos[:, 3:7].double()
            yaw = torch.atan2(2.0 * (q[:, 0] * q[:, 3] + q[:, 1] * q[:, 2]), 1.0 - 2.0 * (q[:, 2] ** 2 + q[:, 3] ** 2))
            back = torch_rand(self, self.N) < self.push_back_frac
            ang = torch.where(back, yaw + math.pi + 0.5 * ang, ang)
        p = self.push_mps
        self.qvel[:, 0] += (p * torch.cos(ang)).to(self.qvel.dtype) * hit_f
        self.qvel[:, 1] += (p * torch.sin(ang)).to(self.qvel.dtype) * hit_f
        if self.harden_level > 0.0 and not self.posture_on and self.qvel.shape[1] >= 6:
            ref_max = max(1e-6, float(self.env_def["randomisation_min"]["push_max_mps"][1]))
            ang_mag = (HARDEN_ANG_PUSH_MAX * float(self.harden_level)) * (p / ref_max).clamp(max=1.0)
            tang = self._u(-math.pi, math.pi, self.N)
            self.qvel[:, 3] += (ang_mag * torch.cos(tang)).to(self.qvel.dtype) * hit_f
            self.qvel[:, 4] += (ang_mag * torch.sin(tang)).to(self.qvel.dtype) * hit_f
        plo, phi = self._push_interval_bounds()
        next_timer = torch.round(self._u(plo, phi, self.N) / self.control_dt).long()
        self.push_timer = torch.where(hit, next_timer, self.push_timer)

    def outcome(self, act, prev):
        """R36 terminated/truncated and the R38 terms (dict of (N,) float64), from the state after the physics."""
        torch = self.torch
        qpos, qvel = self.qpos.double(), self.qvel.double()
        gz = gravity_in_body(qpos[:, 3:7], self.f_grav.double())[:, 2]
        finite = torch.isfinite(qpos).all(-1)
        terminated = ~finite
        if self.is_getup:
            upright_now = (qpos[:, 2] >= 0.80 * self.home_z) & ((-gz) >= 0.85)
            self.getup_upright_steps = torch.where(
                upright_now, self.getup_upright_steps + 1, torch.zeros_like(self.getup_upright_steps)
            )
            self.getup_fall_armed = self.getup_fall_armed | (self.getup_upright_steps >= 25)
            if self._base_fall_h > 0.0:
                terminated = terminated | (self.getup_fall_armed & (qpos[:, 2] < self._base_fall_h))
            if self._base_fall_gz > 0.0:
                terminated = terminated | (self.getup_fall_armed & (gz.abs() < self._base_fall_gz))
        if self.fall_h > 0.0:
            terminated = terminated | (qpos[:, 2] < self.fall_h)
        if self.fall_gz > 0.0:
            terminated = terminated | (gz.abs() < self.fall_gz)
        if self.posture_on:  # R49: no fall rule; gantry anchor drift / supine roll-over (unite_posture.terminated)
            g_body = gravity_in_body(qpos[:, 3:7], self.f_grav.double())
            up = P.up_score(g_body, self.up_body, torch)
            if self.anchor >= 0:
                drift = (qpos[:, 0:3] - self.mocap[:, self.anchor].double()).norm(dim=-1)
            else:
                drift = torch.zeros_like(up)
            terminated = terminated | P.terminated(self.posture, up, drift, torch)
            gz = -up.clamp(-1.0, 1.0)  # the upright reward reads the posture's own up axis
        truncated = ~terminated & (self.step_count >= self.max_steps)
        w = self.w
        vx, vy, wx, wy, wz = qvel[:, 0], qvel[:, 1], qvel[:, 3], qvel[:, 4], qvel[:, 5]
        qw, qx, qy, qz = qpos[:, 3], qpos[:, 4], qpos[:, 5], qpos[:, 6]  # heading frame (the reset yaw is random)
        yaw = torch.atan2(2.0 * (qw * qz + qx * qy), 1.0 - 2.0 * (qy * qy + qz * qz))
        vx, vy = torch.cos(yaw) * vx + torch.sin(yaw) * vy, -torch.sin(yaw) * vx + torch.cos(yaw) * vy
        lin_err2 = (self.cmd[:, 0] - vx) ** 2 + (self.cmd[:, 1] - vy) ** 2
        ang_err2 = (self.cmd[:, 2] - wz) ** 2
        if self.posture_on:  # a posture command is the skill's, never a velocity: the base target is 0
            lin_err2, ang_err2 = vx * vx + vy * vy, wz * wz
        force = self.act_force.double()
        q = qpos[:, self.q_adr]
        over = ((q < self.soft_lo[self.q_ri]) | (q > self.soft_hi[self.q_ri])).double().sum(-1)
        term_f = terminated.double()
        actd, prevd = act.double(), prev.double()
        track_gate = torch.ones((self.N,), dtype=torch.float64, device=self.dev)
        if self.is_getup:
            up_z_r = (-gz).clamp(-1.0, 1.0)
            track_gate = ((up_z_r - 0.5) / 0.5).clamp(0.0, 1.0) * (
                (qpos[:, 2] / max(self.home_z, 1e-6) - 0.5) / 0.5
            ).clamp(0.0, 1.0)
        ang_w = w["track_ang_vel_z"] * (2.5 if E.is_omni_locomotion(E.skill_task(self.skill)) else 1.0)
        terms = {
            "alive": w["alive"] * (1.0 - term_f),
            "track_lin_vel_xy": (
                w["track_lin_vel_xy"] * torch.exp(-lin_err2 / E.track_sigma_sq(self.skill)) * track_gate
            ),
            "track_ang_vel_z": ang_w * torch.exp(-ang_err2 / 0.25) * track_gate,
            "upright": w["upright"] * (-gz).clamp(0.0, 1.0),
            "ang_vel_xy": w["ang_vel_xy"] * (wx * wx + wy * wy),
            "action_l2": w["action_l2"] * (actd * actd).sum(-1),
            "action_rate": w["action_rate"] * ((actd - prevd) ** 2).sum(-1),
            "torque_l2": w["torque_l2"] * (force * force).sum(-1),
            "joint_limit": w["joint_limit"] * over,
            "fall": w["fall"] * term_f,
        }
        frac = force.abs() / self.f_frange[:, :, 1].double().abs().clamp_min(1e-6)
        sat = ((frac - TORQUE_SOFT_FRAC) / (1.0 - TORQUE_SOFT_FRAC)).clamp_min(0.0)
        to_stop = torch.minimum(self.hard_hi[self.q_ri] - q, q - self.hard_lo[self.q_ri])
        stop = ((STOP_MARGIN_RAD - to_stop) / STOP_MARGIN_RAD).clamp_min(0.0)
        if self.is_getup:
            stop = stop.clamp_max(2.0)
        terms["task_torque_sat"] = TASK_WEIGHTS["task_torque_sat"] * (sat * sat).sum(-1)
        terms["task_joint_stop"] = TASK_WEIGHTS["task_joint_stop"] * (stop * stop).sum(-1)
        if self.r1_shaping:
            has_prev = (self.step_count > 1).double()
            dtau = force - self.prev_act_force
            terms["task_torque_rate"] = R1_SHAPING_WEIGHTS["task_torque_rate"] * (dtau * dtau).sum(-1) * has_prev
            self.prev_act_force = force.detach().clone()
            if self.foot_sids is not None and self.site_xpos is not None and not self.posture_on:
                moving = ((self.cmd[:, :2].norm(dim=-1) + self.cmd[:, 2].abs()) > SHAPING_CMD_THRESH).double()
                fpos = self.site_xpos[:, self.foot_sids, :].double()
                in_contact = fpos[:, :, 2] <= (FOOT_CONTACT_Z_M + self.rough_m[:, None])
                foot_vel_xy = (fpos[:, :, :2] - self.prev_foot_xy) / self.control_dt
                slip_sq = (foot_vel_xy * foot_vel_xy).sum(-1)
                terms["task_foot_slip"] = (
                    R1_SHAPING_WEIGHTS["task_foot_slip"] * (slip_sq * in_contact.double()).sum(-1) * moving * has_prev
                )
                first_contact = in_contact & ~self.foot_in_contact
                air_bonus = (self.foot_air_time - AIR_TIME_MIN_S).clamp(0.0, AIR_TIME_CAP_S) * first_contact.double()
                terms["task_air_time"] = R1_SHAPING_WEIGHTS["task_air_time"] * air_bonus.sum(-1) * moving
                self.foot_air_time = torch.where(
                    in_contact, torch.zeros_like(self.foot_air_time), self.foot_air_time + self.control_dt
                )
                self.foot_in_contact = in_contact
                self.prev_foot_xy = fpos[:, :, :2].detach().clone()
            else:
                terms["task_foot_slip"] = torch.zeros(self.N, dtype=torch.float64, device=self.dev)
                terms["task_air_time"] = torch.zeros(self.N, dtype=torch.float64, device=self.dev)
        if self.posture_on:  # R49 posture task terms (unite_posture.task_terms, as RealEarthEnv)
            t_ri = self.t_ri
            q_ref = torch.clamp(
                self.default[t_ri] + self.motion.delta(self.gait_phase, self.cmd, torch)[:, t_ri],
                self.soft_lo[t_ri],
                self.soft_hi[t_ri],
            )
            moved = P.command_move_mask(self.motion, self.t_roles, self.cmd.double(), self.t_move, torch)
            terms.update(
                P.task_terms(qpos[:, self.t_adr], qvel[:, self.t_vadr], q_ref, frac, self.limits, moved, torch)
            )
        if self.task_reward_fn is not None:
            state = {
                "qpos": qpos,
                "qvel": qvel,
                "cmd": self.cmd.double(),
                "gait_phase": self.gait_phase.double(),
                "step_count": self.step_count,
                "home_z": self.home_z,
                "control_dt": self.control_dt,
                "act": actd,
                "prev_act": prevd,
                "jm": self.jm,
                "default": self.default,
                "torch": torch,
                "device": self.dev,
            }
            for tk, tv in (self.task_reward_fn(state) or {}).items():
                key = tk if tk.startswith("task_") else f"task_{tk}"
                tval = torch.as_tensor(tv, dtype=torch.float64, device=self.dev)
                if tval.ndim == 0:
                    tval = tval.expand(self.N)
                elif tval.shape[0] != self.N:
                    raise ValueError(
                        f"reward_torch term '{tk}' returned shape {tuple(tval.shape)}; expected scalar or ({self.N},)."
                    )
                terms[key] = torch.nan_to_num(tval, nan=0.0, posinf=0.0, neginf=0.0)
        if self.app is not None:  # R53: the app task's terms; losing the object ends the episode (not a fall)
            app_terms, lost = self.app.update(
                torch, qpos, qvel, self.xpos.double(), self.xquat.double(), self.app_st, self.control_dt
            )
            terms.update(app_terms)
            terminated = terminated | (lost & finite)
            truncated = truncated & ~terminated
        # A world whose state went non-finite ends as a fall; its other terms count 0 (the CPU env would return NaN
        # and poison the batch; on the GPU one world must not).
        for name in terms:
            if name != "fall":
                terms[name] = torch.where(finite, terms[name], torch.zeros_like(terms[name]))
        return terminated, truncated, terms

    def step_tensor(self, acts, dr_scale: float):
        """Zero-copy GPU step keeping rollout tensors resident in VRAM (eliminates per-step PCIe sync stalls)."""
        torch = self.torch
        t0 = time.perf_counter()
        act, prev = self.apply_action(acts)
        self._push()
        self.physics()
        self._kinematics()
        self.step_count += 1
        if self.posture_on:  # the skill's cycle clock and the command latch (RealEarthEnv.step)
            self.gait_phase, wrapped = P.advance_phase(self.gait_phase, self.cmd, self.control_dt, torch)
        else:
            self.gait_phase = (self.gait_phase + self.control_dt / GAIT_PERIOD_S) % 1.0
        self.cmd_timer -= 1
        self._sample_cmd((self.cmd_timer <= 0).nonzero().squeeze(-1), latch=True)
        if self.posture_on:
            take = self.has_pending & (wrapped | ~P.cmd_active(self.cmd, torch))
            self.cmd = torch.where(take[:, None], self.pending, self.cmd)
            self.has_pending = self.has_pending & ~take

        terminated, truncated, terms = self.outcome(act, prev)
        names = list(terms)
        stacked = torch.stack([terms[k] for k in names], -1)
        rew = stacked.sum(-1)
        self.ep_ret += rew
        self.ep_len += 1
        done = terminated | truncated
        ids = done.nonzero().squeeze(-1)
        done_rets_t = self.ep_ret[ids].detach().clone()
        done_lens_t = (self.ep_len[ids].double() * self.control_dt).detach().clone()
        self._reset(ids, dr_scale)
        if ids.numel():
            self._kinematics()
            self._sync_shaping_feet(ids)
        obs = self._full_obs()
        sums_t = stacked.sum(0)
        self.wall_physics += time.perf_counter() - t0
        self.env_steps += self.N
        return (
            obs,
            rew.float(),
            terminated.float(),
            truncated.float(),
            terminated.sum(),
            names,
            sums_t,
            done_rets_t,
            done_lens_t,
        )

    def step(self, acts, dr_scale: float):
        """unite_train._step_envs for the whole batch: (next_obs, rewards, falls_flags, n_falls, term_sums,
        finished_returns, finished_lengths_s, timeout_flags); next_obs rows = 131 obs + N_PRIV extras."""
        obs, rew, term_f, trunc_f, n_falls_t, names, sums_t, done_rets_t, done_lens_t = self.step_tensor(acts, dr_scale)
        return (
            obs.cpu().numpy(),
            rew.cpu().numpy(),
            term_f.cpu().numpy(),
            int(n_falls_t.item()),
            dict(zip(names, sums_t.cpu().tolist(), strict=True)),
            done_rets_t.cpu().tolist(),
            done_lens_t.cpu().tolist(),
            trunc_f.cpu().numpy(),
        )

    def close(self) -> None:
        pass


def torch_rand(pool, *shape):
    return pool.torch.rand(*shape, generator=pool.gen, device=pool.dev, dtype=pool.torch.float64)


def torch_randn(pool, *shape):
    return pool.torch.randn(*shape, generator=pool.gen, device=pool.dev, dtype=pool.torch.float64)


# ---------------------------------------------------------------------------------------------------- checks
def obs_parity(creature: str = "unitree_r1_a5", n: int = 64, seed: int = 0) -> dict:
    """GPU obs + critic extras vs RealEarthEnv._obs/privileged on identical random states (tilted gravity, latency,
    payload, strength and friction included), and the GPU builder vs the creature's golden_role_obs.npz."""
    import json
    from collections import deque

    import mujoco
    import role_obs as RO
    import torch
    import unite_train as UT

    pool = WarpEnvPool(creature, "walk", seed, n)
    env = UT.RealEarthEnv(creature, "walk", seed=seed)
    rng = np.random.default_rng(seed)
    m = env.m
    want, want_p, rows = [], [], []
    for _ in range(n):
        env.reset(0.0)  # dr_scale 0: RealEarthEnv adds no observation noise
        d = env.d
        d.qpos[0:3] += rng.normal(0, 0.1, 3)
        q = rng.normal(size=4)
        d.qpos[3:7] = q / np.linalg.norm(q)
        for j in range(1, m.njnt):
            lo, hi = m.jnt_range[j]
            d.qpos[m.jnt_qposadr[j]] = rng.uniform(lo, hi) if hi > lo else rng.normal(0, 0.5)
        d.qvel[:] = rng.normal(0, 1.0, m.nv)
        rad, hdg = math.radians(rng.uniform(0, 8)), rng.uniform(-math.pi, math.pi)
        m.opt.gravity[:] = [
            9.81 * math.sin(rad) * math.cos(hdg),
            9.81 * math.sin(rad) * math.sin(hdg),
            -9.81 * math.cos(rad),
        ]
        m.geom_friction[:, 0] = rng.uniform(0.3, 1.5)
        m.body_mass[1] = env.base_mass[1] + rng.uniform(-1, 3)
        m.actuator_forcerange[:] = env.base_forcerange * rng.uniform(0.8, 1.0)
        delay = int(rng.integers(0, 2))
        env.act_queue = deque([env.prev_act] * (delay + 1), maxlen=delay + 1)
        env.prev_act = rng.uniform(-1, 1, len(env.jm["roles"])).astype(np.float32)
        env.cmd = rng.uniform(-1, 1, 3) * (rng.random() < 0.8)
        env.gait_phase = float(rng.random())
        mujoco.mj_forward(m, d)
        want.append(env._obs())
        want_p.append(env.privileged())
        rows.append(
            dict(
                qpos=d.qpos.copy(),
                qvel=d.qvel.copy(),
                grav=m.opt.gravity.copy(),
                fric=m.geom_friction.copy(),
                mass=m.body_mass.copy(),
                frange=m.actuator_forcerange.copy(),
                delay=delay,
                prev=env.prev_act.copy(),
                cmd=np.asarray(env.cmd, dtype=np.float64),
                phase=env.gait_phase,
            )
        )
    T_ = lambda k, dt=torch.float64: torch.as_tensor(np.stack([r[k] for r in rows]), dtype=dt, device=pool.dev)  # noqa
    qpos, qvel, grav = T_("qpos"), T_("qvel"), T_("grav")
    pool.f_fric[:] = T_("fric", pool.f_fric.dtype)
    pool.f_mass[:] = T_("mass", pool.f_mass.dtype)
    pool.f_frange[:] = T_("frange", pool.f_frange.dtype)
    pool.f_grav[:] = grav.to(pool.f_grav.dtype)
    pool.delay[:] = torch.as_tensor([r["delay"] for r in rows], device=pool.dev)
    got = pool.build_obs(
        qpos,
        qvel,
        grav,
        T_("prev", torch.float32),
        T_("cmd"),
        torch.as_tensor([r["phase"] for r in rows], dtype=torch.float64, device=pool.dev),
    )
    got_p = pool.privileged(qpos, qvel)
    obs_diff = float(np.abs(got.cpu().numpy() - np.stack(want)).max())
    # the critic extras: float32 model fields on the GPU, so compare at float32 resolution
    priv_diff = float(np.abs(got_p.cpu().numpy() - np.stack(want_p)).max())

    # the shared goldens: the GPU builder on the stored inputs (world -z gravity, as role_obs.py writes them)
    c = json.loads((L.CREATURES / creature / "contract.json").read_text(encoding="utf-8"))
    z = np.load(L.CREATURES / creature / RO.GOLDEN_NAME)
    jm = pool.jm
    G = len(z["obs"])
    gq = np.zeros((G, m.nq))
    gv = np.zeros((G, m.nv))
    for i in range(G):
        jp, jv = json.loads(z["joint_pos_json"][i]), json.loads(z["joint_vel_json"][i])
        for ri, jn in jm["jnt"].items():
            gq[i, jm["qpos"][ri]] = jp.get(jn, 0.0)
            gv[i, jm["qvel"][ri]] = jv.get(jn, 0.0)
        gq[i, 3:7] = z["pelvis_quat"][i]
        gv[i, 3:6] = z["pelvis_angvel"][i]
    f = lambda a, dt=torch.float64: torch.as_tensor(np.asarray(a), dtype=dt, device=pool.dev)  # noqa: E731
    gold = pool.build_obs(
        f(gq),
        f(gv),
        f(np.tile([0.0, 0.0, -9.81], (G, 1))),
        f(z["prev_action"], torch.float32),
        f(z["command"]),
        f(z["gait_phase"]),
    )
    golden_diff = float(np.abs(gold.cpu().numpy() - z["obs"]).max())
    _ = c
    return {
        "creature": creature,
        "states": n,
        "obs_max_abs_diff": obs_diff,
        "priv_max_abs_diff": priv_diff,
        "golden_states": G,
        "golden_max_abs_diff": golden_diff,
    }


def physics_parity(
    creature: str = "unitree_r1_a5", n: int = 8, steps: int = 25, seed: int = 1, skill: str = "stand"
) -> dict:
    """The same reset states, the same per-world R37 draws and the same actions on CPU MuJoCo (RealEarthEnv.step) and
    on the GPU pool: per control step, the largest |qpos| difference and the reward difference. World 0 is nominal
    Earth; the others get a tilted gravity (slope up to 8 deg), friction, body mass scale, payload and motor strength
    drawn from the envelope, written into both, so the check covers MuJoCo Warp's per-world model fields. A posture
    skill (R49: air_step, supine_leg_cycle, ...) runs on its posture's model (gantry anchor per world) with the same
    command in both, so the cycle clock, reference, posture task terms and termination are compared too (no slope:
    it does not apply to a posture)."""
    import torch
    import unite_train as UT

    pool = WarpEnvPool(creature, skill, seed, n)
    pool.reset(0.0)
    envs = [UT.RealEarthEnv(creature, skill, seed=seed + i) for i in range(n)]
    posture = P.is_posture_skill(skill)
    rng = np.random.default_rng(seed)
    dr = pool.env_def["randomisation_min"]
    for i, e in enumerate(envs):
        e.reset(0.0)
        if i > 0:
            rad, hdg = math.radians(rng.uniform(2.0, dr["terrain_slope_max_deg"][1])), rng.uniform(-math.pi, math.pi)
            if not posture:
                e.m.opt.gravity[:] = [
                    9.81 * math.sin(rad) * math.cos(hdg),
                    9.81 * math.sin(rad) * math.sin(hdg),
                    -9.81 * math.cos(rad),
                ]
            e.m.geom_friction[:, 0] = rng.uniform(*dr["floor_friction"])
            e.m.body_mass[:] = e.base_mass * rng.uniform(*dr["body_mass_scale"])
            if "base_payload_mass_frac" in dr:
                p_add = rng.uniform(*dr["base_payload_mass_frac"]) * e.total_mass
            else:
                p_add = rng.uniform(*dr["base_payload_kg"])
            e.m.body_mass[1] = max(0.05 * float(e.base_mass[1]), e.m.body_mass[1] + p_add)
            e.m.actuator_forcerange[:] = e.base_forcerange * rng.uniform(*dr["motor_strength_scale"])
        f = lambda x, like: torch.as_tensor(np.asarray(x), dtype=like.dtype, device=pool.dev)  # noqa: E731
        pool.f_grav[i] = f(e.m.opt.gravity, pool.f_grav)
        pool.f_fric[i] = f(e.m.geom_friction, pool.f_fric)
        pool.f_mass[i] = f(e.m.body_mass, pool.f_mass)
        pool.f_frange[i] = f(e.m.actuator_forcerange, pool.f_frange)
        e.d.qpos[:] = pool.qpos[i].double().cpu().numpy()
        e.d.qvel[:] = 0.0
        e.push_timer = 10**9
        if pool.anchor >= 0:
            e.d.mocap_pos[pool.anchor] = pool.mocap[i, pool.anchor].double().cpu().numpy()
            e.d.mocap_quat[pool.anchor] = pool.mocap_quat[i, pool.anchor].double().cpu().numpy()
        if posture:  # the same command and clock in both; no resample during the check
            sd = P.skill_def(skill)["command"]
            e.cmd = np.array([sd["vx"][1], sd["vy"][1], sd["wz"][1]], dtype=np.float64)
            pool.cmd[i] = torch.as_tensor(e.cmd, dtype=pool.cmd.dtype, device=pool.dev)
            e.gait_phase, e.cmd_timer, e.pending_cmd = 0.0, 10**9, None
        e.d.qacc_warmstart[:] = 0.0
    pool.push_timer[:] = 10**9
    if posture:
        pool.gait_phase[:] = 0.0
        pool.cmd_timer[:] = 10**9
        pool.has_pending[:] = False
    worst_q, worst_r = [], []
    for _ in range(steps):
        a = rng.normal(0, 0.3, (n, pool.n_roles)).astype(np.float32)
        _o, r_gpu, *_ = pool.step(a, 0.0)
        r_cpu = np.array([e.step(a[i])[1] for i, e in enumerate(envs)])
        q_cpu = np.stack([e.d.qpos for e in envs])
        q_gpu = pool.qpos.double().cpu().numpy()
        worst_q.append(float(np.abs(q_cpu - q_gpu).max()))
        worst_r.append(float(np.abs(r_cpu - r_gpu).max()))
    _ = torch
    return {
        "creature": creature,
        "skill": skill,
        "worlds": n,
        "control_steps": steps,
        "qpos_max_abs_diff_step1": worst_q[0],
        "qpos_max_abs_diff_last": worst_q[-1],
        "reward_max_abs_diff_step1": worst_r[0],
        "reward_max_abs_diff_last": worst_r[-1],
    }


def benchmark(
    creature: str = "unitree_r1_a5",
    skill: str = "stand",
    worlds: int = 4096,
    steps: int = 200,
    dr_scale: float = 1.0,
    nconmax: int = NCONMAX_PER_WORLD,
    njmax: int = NJMAX_PER_WORLD,
) -> dict:
    """Env steps/s of the pool alone (random small actions, resets included), plus the buffer use."""
    pool = WarpEnvPool(creature, skill, 0, worlds, nconmax=nconmax, njmax=njmax)
    pool.reset(dr_scale)
    rng = np.random.default_rng(0)
    a = rng.normal(0, 0.2, (worlds, pool.n_roles)).astype(np.float32)
    for _ in range(10):
        pool.step(a, dr_scale)
    pool.torch.cuda.synchronize()
    t0 = time.perf_counter()
    for _ in range(steps):
        pool.step(a, dr_scale)
    pool.torch.cuda.synchronize()
    dt = time.perf_counter() - t0
    return {
        "creature": creature,
        "worlds": worlds,
        "env_steps_per_s": round(worlds * steps / dt, 1),
        "physics_steps_per_s": round(worlds * steps * pool.decimation / dt, 1),
        **pool.overflow(),
        **pool.info(),
    }


if __name__ == "__main__":
    import argparse
    import json as _json

    ap = argparse.ArgumentParser(description="UNITE Warp env checks")
    ap.add_argument("--creature", default="unitree_r1_a5")
    ap.add_argument("--parity", action="store_true", help="obs/critic/golden parity and one-step physics parity")
    ap.add_argument("--bench", action="store_true", help="env steps/s of the pool alone")
    ap.add_argument("--worlds", type=int, default=4096)
    ap.add_argument("--nconmax", type=int, default=NCONMAX_PER_WORLD)
    ap.add_argument("--njmax", type=int, default=NJMAX_PER_WORLD)
    a = ap.parse_args()
    if a.parity:
        print(_json.dumps(obs_parity(a.creature), indent=2))
        print(_json.dumps(physics_parity(a.creature), indent=2))
        for sk in ("air_step", "supine_leg_cycle"):  # the postures (R49): gantry weld per world, supine reset
            print(_json.dumps(physics_parity(a.creature, skill=sk), indent=2))
    if a.bench:
        print(_json.dumps(benchmark(a.creature, worlds=a.worlds, nconmax=a.nconmax, njmax=a.njmax), indent=2))
