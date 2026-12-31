# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.2.0",
#   "numpy==2.5.5",
#   "onnx==1.23.2",
#   "onnxruntime==1.32.0",
#   "torch==2.14.1",
# ]
# ///
"""UNITE Reference Contract-Driven PPO Trainer (RULES.md R6-R14, R24, R35-R42).

One contract-driven trainer for ANY UNITE creature, implementing:
  - 3-stage real-Earth curriculum (nominal -> mild_dr -> full_earth R37 ranges)
  - All 10 R38 core reward terms logged separately (`r_<term>`) + pluggable `--task-reward module:fn`
  - Warm-start fine-tuning from any saved `.pt` checkpoint (`--resume-from`, recording `parent_sha256`)
  - Stop and continue: a `checkpoint.pt` every `--ckpt-every` iters; Ctrl+C / SIGINT / SIGTERM or a `STOP` file in
    `--out` stops after the current iteration (checkpoint saved, `stopped.json` written, no export), and
    `--continue-from <run>/checkpoint.pt` resumes the same schedule with the env-step count carried over
  - Plain MLP ONNX export (opset 17, no normalisation in graph, R9) with ORT vs Torch parity check (R12)
  - Two env backends with the same env semantics: `--backend cpu` (default; MuJoCo 4.1.0, `--workers` processes) and
    `--backend warp` (MuJoCo Warp 4.1.0 on one NVIDIA GPU, unite_warp_env.py); the card records which (trainer.backend)
  - Certified 10-corner evaluation (`unite_eval.py`, R40), R39 training card, and R10/R11 sidecar guard

    # Fast smoke test (verifies full pipeline: train -> checkpoint -> ONNX -> eval -> card -> sidecar)
    python unite_train.py --creature unitree_r1_a5 --out /tmp/unite_smoke --smoke

    # Release-tier foundation run on a CPU machine: 40 envs x 64 steps x 3910 iters = 10.0M steps, curriculum across
    # the real-Earth envelope. --workers steps the envs in that many processes (0 = one per CPU); the rollouts and
    # the policy are the same as with --workers 1, only faster.
    python unite_train.py --creature unitree_r1_a5 --skill stand --iters 3910 --num-envs 40 --steps 64 --cpu \\
        --workers 8 --out runs/r1_stand_v1

    # The same run on an NVIDIA GPU: --backend warp steps 4096 worlds of the same env (unite_warp_env.py) on MuJoCo
    # Warp 4.1.0 (UNITE v2.0); the PPO, curriculum, checkpoints, export, card and CPU 10-corner eval are unchanged.
    # Defaults on warp: --num-envs 4096 --steps 24 (98,304 env steps per iteration). Needs mujoco-warp and CUDA torch:
    uv run --no-project --python 3.12 --with mujoco==4.2.0 --with mujoco-warp==4.2.0 --with warp-lang==1.19.0 \\
        --with numpy==2.5.5 --with onnx==1.23.2 --with onnxruntime==1.32.0 --with torch==2.14.1+cu130 \\
        --extra-index-url https://download.pytorch.org/whl/cu130 --index-strategy unsafe-best-match \\
        python unite_train.py --backend warp --creature unitree_r1_a5 --skill stand --iters 400 --out runs/r1_stand_gpu
    # (--backend warp --selftest: obs parity vs RealEarthEnv and the goldens, a GPU smoke run, stop/continue/export)

    # Stop a run (Ctrl+C, or create runs/r1_walk_a/STOP), then continue it in a new folder
    python unite_train.py --creature unitree_r1_a5 --skill walk --continue-from runs/r1_walk_a/checkpoint.pt \\
        --cpu --workers 8 --out runs/r1_walk_b

    # Export a stopped run as it is (no more training): ONNX, 10-corner eval, card and sidecar in its own folder
    python unite_train.py --creature unitree_r1_a5 --skill stand --export-from runs/r1_stand_a/checkpoint.pt \\
        --cpu --out runs/r1_stand_a

    # Fine-tune a downstream skill from a foundation checkpoint (e.g. PoBoxUnreal footwork)
    python unite_train.py --creature unitree_r1_a5 --skill footwork --resume-from runs/r1_stand_v1/latest.pt \\
        --out runs/r1_footwork

    # Selftest (runs a tiny smoke run + verifies card & sidecar pass UNITE guards)
    python unite_train.py --selftest
"""

from __future__ import annotations

import argparse
import csv
import hashlib
import importlib
import importlib.util
import json
import math
import os
import platform
import signal
import subprocess
import sys
import tempfile
import time
from collections import deque
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_training as T  # noqa: E402
import pocontract_lib as L  # noqa: E402
import role_obs as RO  # noqa: E402
import unite_app as A  # noqa: E402
import unite_deploy_guard as DG  # noqa: E402
import unite_eval as E  # noqa: E402
import unite_posture as P  # noqa: E402
import unite_terrain as TR  # noqa: E402

GAMMA, LAM, CLIP, VALUE_COEF = 0.99, 0.95, 0.2, 1.0

# Built-in task_* terms (R38 extras) that shape what the R40 eval fails a brain for: any single step above 0.9 of an
# actuator's force limit (0.72 of nominal at the 0.8x motor_weak corner), or a joint within 0.01 rad of its hard stop.
TASK_WEIGHTS = {"task_torque_sat": -4.0, "task_joint_stop": -4.0}
TORQUE_SOFT_FRAC = 0.70  # |force| / limit above this is penalised (quadratic; leaves headroom for motor_weak 0.8x)
STOP_MARGIN_RAD = 0.04  # closer than this to a hard joint stop is penalised (quadratic)
# Opt-in A/B reward shaping (--r1-shaping, default OFF) from unitree_rl_mjlab velocity config.
R1_SHAPING_WEIGHTS = {
    "task_foot_slip": -0.25,  # unitree_rl_mjlab rewards.feet_slip weight (-0.25)
    "task_torque_rate": -2e-5,  # smoothness penalty on d(tau)^2 (scaled alongside torque_l2=-1e-5)
    "task_air_time": 0.5,  # swing air-time reward on touchdown (unitree_rl_mjlab gait scale 0.5)
}
FOOT_CONTACT_Z_M = 0.025  # left_foot/right_foot site height threshold above local ground (site is at sole bottom z=0)
AIR_TIME_MIN_S = 0.15  # minimum swing time before touchdown bonus starts
AIR_TIME_CAP_S = 0.35  # cap on (air_time - AIR_TIME_MIN_S)
SHAPING_CMD_THRESH = 0.1  # active when ||cmd_xy|| + |cmd_wz| > 0.1 (matches unitree_rl_mjlab)
N_PRIV = 11  # critic-only extras appended to each observation by the env pool (see RealEarthEnv.privileged)

CURRICULUM_STAGES = (  # (stage, R37 envelope fraction reached at the stage's end, end as fraction of iters)
    ("nominal", 0.0, 0.25),  # 0..25% iters: clean nominal Earth
    ("mild_dr", 0.5, 0.45),  # 25..45% iters: ramp to 50% of the R37 real-Earth envelope
    ("full_earth", 1.0, 0.60),  # 45..60% iters: ramp to 100%, then 100% of the envelope to the end
)


def _stage_for_progress(frac: float) -> tuple[str, float]:
    """Stage name and randomisation scale. The scale ramps linearly through each stage to the stage's level: a
    step from 0 straight to 0.5 knocked a policy that stood 15 s on nominal Earth down to 3 s episodes (measured)."""
    prev_scale, prev_end = 0.0, 0.0
    for name, scale, end_frac in CURRICULUM_STAGES:
        if frac <= end_frac:
            t = (frac - prev_end) / max(1e-9, end_frac - prev_end)
            return name, prev_scale + (scale - prev_scale) * min(1.0, max(0.0, t))
        prev_scale, prev_end = scale, end_frac
    return "full_earth", 1.0


# Factor gating (2026-12-01): each R37 factor is switched on per episode with this probability, at a strength drawn in
# [FACTOR_MIN_STRENGTH, 1] of the stage's range. Sampling every factor at once from 0..max (the old way) made every
# episode a compound worst case (slope + push + latency + weak motors + low friction) far harder than any single eval
# corner, while the corner values themselves (8 deg, 0.8 m/s) sat in the rarely drawn tail: the 10M-step release
# stand run (bhv_r1_stand_20261201_025821) collapsed to ~2 s episodes at full envelope and failed push and slope.
FACTOR_ON_PROB = 0.6
FACTOR_MIN_STRENGTH = 0.3
# Corner emphasis (2026-12-02, raised 2026-12-17): an "on" factor sits exactly at its envelope edge (the eval corner
# value: 0.8 m/s push, 8 deg slope, 25 ms latency) this often; uniform [0.3, 1] strengths left the corners in the tail.
FACTOR_CORNER_PROB = 0.50

# Adaptive post-base hardening (--harden --harden-after N): after the normal curriculum finishes, extra iterations
# ratchet disturbance difficulty up when rolling falls/min stay low and back off when falls spike.
HARDEN_PUSH_SCALE_MAX = 1.75  # ramps push_max_mps from 1.0x to 1.75x (0.8 -> 1.4 m/s)
HARDEN_PUSH_PROB_MAX = 0.95  # push episode share up to 95%
HARDEN_SLOPE_PROB_MAX = 0.90  # slope episode share up to 90%
HARDEN_FACTOR_PROB_MAX = 0.85  # combo adversity factor share up to 85%
HARDEN_INTERVAL_LO_MIN = 1.5  # push interval lower bound 4.0 -> 1.5 s
HARDEN_INTERVAL_HI_MIN = 4.0  # push interval upper bound 10.0 -> 4.0 s
HARDEN_ANG_PUSH_MAX = 0.6  # rad/s random roll/pitch knock when shoved
HARDEN_RESET_TILT_MAX = 0.08  # rad random reset roll/pitch tilt (<= 0.1 envelope cap)
HARDEN_STAND_ARM_DISTURB_MAX = 0.35  # rad sinusoidal upper-body/arm perturbation during stand base hardening
HARDEN_UP_FALL_MAX = 0.6  # ratchet up when rolling falls/min <= 0.6
HARDEN_DOWN_FALL_MIN = 2.5  # back off when rolling falls/min >= 2.5
HARDEN_STEP_UP = 0.04
HARDEN_STEP_DOWN = 0.06

RESET_JOINT_STD = 0.03  # rad, N(0, .) on every joint at reset (the card declares this value)
HOLD_CENTRE_WEIGHT = -1.0  # hold_centre: x (metres off the spawn spot, capped at 1)^2


def declared_reset(warp: bool, harden_max_level: float = 0.0, posture: str = P.STANDING) -> dict:
    """The card's env.reset: what the env really does (keyframe stance, N(0, RESET_JOINT_STD) joints, random yaw on
    the CPU env, no base position noise, and small roll/pitch tilt only when --harden runs)."""
    import unite_warp_env as W  # noqa: PLC0415 - only for its NOT_RANDOMISED / RESET_YAW declarations

    yaw = (not warp) or W.RESET_YAW
    h = max(0.0, min(1.0, float(harden_max_level))) if posture == P.STANDING else 0.0
    return {
        "yaw_rad": [-3.141593, 3.141593] if yaw else [0.0, 0.0],
        "roll_pitch_max_rad": round(HARDEN_RESET_TILT_MAX * h, 4) if h > 0.0 else 0.0,
        "joint_std_rad": RESET_JOINT_STD,
        "base_pos_std_m": 0.0,
    }


def declared_randomisation(env_def: dict, warp: bool, posture: str = P.STANDING, harden_max_level: float = 0.0) -> dict:
    """The card's randomisation: the R37 ranges the env draws from; on warp the factors it does not draw yet are
    declared at their nominal value (so check_training flags them instead of the card claiming them). A posture
    (R49) declares the factors that do not apply to it (postures.json not_applicable: push, slope, roughness) at their
    nominal 0: the env draws them and then zeroes them. Hardening widens push_max_mps and push_interval_s above R37."""
    import unite_warp_env as W  # noqa: PLC0415

    nominal = {
        "com_offset_m": 0.0,
        "joint_offset_rad": 0.0,
        "terrain_rough_max_m": 0.0,
        "push_max_mps": 0.0,
        "terrain_slope_max_deg": 0.0,
    }
    skip = set(P.not_applicable(posture)) if posture != P.STANDING else set()
    out = {}
    for k, v in env_def["randomisation_min"].items():
        if k.startswith("_"):
            continue
        if (warp and k in W.NOT_RANDOMISED) or k in skip:
            n = nominal.get(k, 1.0)
            out[k] = [n, n]
        else:
            out[k] = list(v)
    h = max(0.0, min(1.0, float(harden_max_level))) if posture == P.STANDING else 0.0
    if h > 0.0:
        if "push_max_mps" in out:
            out["push_max_mps"][1] = round(float(out["push_max_mps"][1]) * (1.0 + (HARDEN_PUSH_SCALE_MAX - 1.0) * h), 4)
        if "push_interval_s" in out:
            lo = float(out["push_interval_s"][0])
            out["push_interval_s"][0] = round(lo - (lo - HARDEN_INTERVAL_LO_MIN) * h, 4)
    return out


gravity_in_body = E.gravity_in_body  # real-IMU gravity on the tilted-gravity slope (shared with the eval)


def _load_task_reward_module(spec: str | None):
    """Load the module referenced by 'module:fn' or '<path>.py:fn' (with AST validation for .py files)."""
    if not spec:
        return None, None
    mod_name, fn_name = spec.rsplit(":", 1)
    if mod_name.endswith(".py"):
        import validate_skill_plugin as VSP

        path = Path(mod_name)
        errs = VSP.validate_source(path.read_text(encoding="utf-8"))
        if errs:
            raise SystemExit(f"--task-reward: {path} failed safety validation: {'; '.join(errs)}")
        mod_spec = importlib.util.spec_from_file_location(f"unite_task_{path.stem}", path)
        if mod_spec is None or mod_spec.loader is None:
            raise SystemExit(f"--task-reward: cannot load {path}")
        mod = importlib.util.module_from_spec(mod_spec)
        mod_spec.loader.exec_module(mod)
    else:
        mod = importlib.import_module(mod_name)
    return mod, fn_name


def _load_task_reward(spec: str | None):
    """'module:fn' (importable) or '<path>.py:fn' (a plug-in skill's file in skills/ or dynamic spec)."""
    mod, fn_name = _load_task_reward_module(spec)
    return getattr(mod, fn_name) if mod is not None else None


def _load_task_reward_torch(spec: str | None):
    """Optional vectorized GPU reward function `reward_torch(state)` from a task-reward plugin module."""
    mod, _ = _load_task_reward_module(spec)
    return getattr(mod, "reward_torch", None) if mod is not None else None


def _plugin_card(args) -> dict:
    """The task-reward plug-in a run used, for the card: its spec and the sha256 of its file (which code trained it)."""
    spec = getattr(args, "task_reward", None)
    if not spec:
        return {}
    block = {"task_reward": spec}
    file = spec.rsplit(":", 1)[0]
    if file.endswith(".py") and Path(file).is_file():
        block["task_reward"] = f"{Path(file).name}:{spec.rsplit(':', 1)[1]}"
        block["task_reward_sha256"] = hashlib.sha256(Path(file).read_bytes()).hexdigest()
    if "base" in E.skill_task(args.skill):
        block["base"] = E.skill_task(args.skill)["base"]
    return block


class RealEarthEnv:
    """Single-instance MuJoCo env speaking its creature's UNITE role contract with R36/R37/R38 compliance."""

    episode_s = 15.0  # seconds per training episode (also recorded in the card)
    # Push/slope emphasis (--push-on-prob, --slope-on-prob): how often each factor is on in an episode. The strength
    # range (and so the R37 envelope) is unchanged; only the share of episodes with pushes/slopes rises.
    push_on_prob = FACTOR_ON_PROB
    slope_on_prob = FACTOR_ON_PROB
    # Backward-push emphasis (--push-back-frac): this share of pushes points into the robot's rear half (heading frame,
    # 90..270 deg from facing); the rest stay uniform. None = uniform, the original draw (no extra random numbers).
    push_back_frac = None

    def __init__(self, creature: str, skill: str, seed: int = 0, task_reward_fn=None, r1_shaping: bool = False):
        import mujoco

        self.creature = creature
        self.skill = skill
        self.env_def = T.load_envelope()
        # UNITE postures (R49): standing (every earlier skill, untouched), gantry or supine
        self.posture = P.posture_of(skill)
        self.posture_on = self.posture != P.STANDING
        # (R53) an app skill (catalog "app_scene") trains with the app's objects and extra inputs
        self.app_id = E.app_scene_of(skill)
        self.m, self.c = E._build_eval_model(creature, posture=self.posture, app=self.app_id)
        self.d = mujoco.MjData(self.m)
        self.app = A.CpuApp(self.m, A.load(self.app_id), assist=True) if self.app_id else None
        self.terrain_mid, self.terrain_top = TR.mocap_id(self.m), TR.max_rough_m(self.m)
        self.ro = RO.RoleObs(self.c)
        self.jm = E._joint_maps(self.m, self.c)
        # Index arrays for the vectorised action -> ctrl map and joint-limit count (same maths as unite_eval's loop)
        jm = self.jm
        self._act_ri = np.array(sorted(jm["act"]), dtype=np.int64)
        self._act_ai = np.array([jm["act"][ri] for ri in self._act_ri], dtype=np.int64)
        self._act_on = jm["mask"][self._act_ri] != 0
        self._q_ri = np.array(sorted(jm["qpos"]), dtype=np.int64)
        self._q_adr = np.array([jm["qpos"][ri] for ri in self._q_ri], dtype=np.int64)
        self.rng = np.random.default_rng(seed)
        self.task_reward_fn = task_reward_fn
        # the robot's safety guard on every target (unite_deploy_guard; None for a creature without one)
        skill_lim = (P.skill_def(skill) or {}).get("limits") if self.posture_on else None
        self.guard = DG.DeployGuard.for_creature(
            creature, self.c, jm, self._act_ri, float(self.c["physics"]["control_dt"]), skill_lim
        )
        self._act_qadr = np.array([jm["qpos"][ri] for ri in self._act_ri], dtype=np.int64)
        self.guard_last = None

        self.control_dt = float(self.c["physics"]["control_dt"])
        self.decimation = int(self.c["physics"]["decimation"])
        self.max_steps = int(round(self.episode_s / self.control_dt))

        self.base_friction = self.m.geom_friction.copy()
        self.base_mass = self.m.body_mass.copy()
        self.base_forcerange = self.m.actuator_forcerange.copy()
        self.base_gravity = self.m.opt.gravity.copy()
        # The rest of the R37 envelope (2026-12-02; until then the card declared these but the env never drew them)
        self.base_gainprm = self.m.actuator_gainprm.copy()
        self.base_biasprm = self.m.actuator_biasprm.copy()
        self.base_frictionloss = self.m.dof_frictionloss.copy()
        self.base_armature = self.m.dof_armature.copy()
        self.base_ipos = self.m.body_ipos.copy()
        self.joint_offset = np.zeros(len(self.jm["jnt"]), dtype=np.float64)

        mujoco.mj_resetData(self.m, self.d)
        if self.m.nkey > 0:
            mujoco.mj_resetDataKeyframe(self.m, self.d, 0)
        mujoco.mj_forward(self.m, self.d)
        self.home_z = float(self.d.qpos[2]) if self.m.nq >= 3 else 0.7

        term = self.env_def["env"]["termination"]
        self.fall_h = float(term["fall_height_frac"]) * self.home_z
        self.fall_gz = float(term["fall_upright_min"])
        self._base_fall_h = self.fall_h
        self._base_fall_gz = self.fall_gz
        self.is_getup = skill in ("getup", "get_up")
        self._getup_fall_armed = False
        self._getup_upright_steps = 0
        if self.is_getup:  # fall-recovery curriculum starts fallen: arm fall termination on standing starts & after recovery
            self.fall_h, self.fall_gz = 0.0, 0.0
        self.pending_cmd = None
        if self.posture_on:  # the posture's reset pose, termination (no fall rule), reference motion and limits
            if self.m.nq < 7:
                raise SystemExit(f"{creature}: postures need a floating base (free joint first)")
            ks = P.key_state(creature, self.posture)
            self.key_qpos, self.up_body = ks["qpos"].copy(), ks["up_body"].copy()
            self.home_z = float(self.key_qpos[2])
            self.fall_h, self.fall_gz = 0.0, 0.0
            self.anchor = P.anchor_mocap_id(self.m)
            self.motion = P.Motion(skill, self.jm["roles"])
            self.limits = dict(P.skill_def(skill)["limits"])
            t_ri = self._q_ri[jm["mask"][self._q_ri] != 0]
            self._t_ri = t_ri
            self._t_adr = np.array([jm["qpos"][ri] for ri in t_ri], dtype=np.int64)
            self._t_vadr = np.array([jm["qvel"][ri] for ri in t_ri], dtype=np.int64)
            self._t_move = np.asarray(P.move_mask(self.motion, t_ri), dtype=np.float64)
        self.total_mass = float(np.sum(self.base_mass[1:])) if self.m.nbody > 1 else 1.0
        self.dr_scale = 0.0
        self.step_count = 0
        self.gait_phase = 0.0
        self.prev_act = np.zeros(len(self.jm["roles"]), dtype=np.float32)
        self.act_queue = deque([self.prev_act.copy()], maxlen=1)
        self.cmd = np.zeros(3, dtype=np.float64)
        self.cmd_timer = 0
        self.push_timer = 0
        self.push_mps = 0.0
        self.harden_level = 0.0
        upper_prefixes = ("shoulder_", "elbow_", "wrist_", "head_")
        self._upper_act_mask = np.array(
            [any(str(self.jm["roles"][int(ri)]).startswith(p) for p in upper_prefixes) for ri in self._act_ri],
            dtype=bool,
        )
        self._arm_disturb_amp = np.zeros(len(self._act_ri), dtype=np.float64)
        self._arm_disturb_freq = np.zeros(len(self._act_ri), dtype=np.float64)
        self._arm_disturb_phase = np.zeros(len(self._act_ri), dtype=np.float64)
        self.gyro_bias = np.zeros(3, dtype=np.float64)
        self.r1_shaping = bool(r1_shaping)
        foot_ids = [mujoco.mj_name2id(self.m, mujoco.mjtObj.mjOBJ_SITE, s) for s in ("left_foot", "right_foot")]
        self._foot_sids = tuple(foot_ids) if all(i >= 0 for i in foot_ids) else None
        self.rough_m = 0.0
        self.prev_act_force = np.zeros(self.m.nu, dtype=np.float64)
        self.prev_foot_xy = np.zeros((2, 2), dtype=np.float64)
        self.foot_in_contact = np.ones(2, dtype=bool)
        self.foot_air_time = np.zeros(2, dtype=np.float64)

    def _push_interval_bounds(self) -> tuple[float, float]:
        lo, hi = (float(x) for x in self.env_def["randomisation_min"]["push_interval_s"])
        h = 0.0 if self.posture_on else float(self.harden_level)
        if h <= 0.0:
            return lo, hi
        return lo - (lo - HARDEN_INTERVAL_LO_MIN) * h, hi - (hi - HARDEN_INTERVAL_HI_MIN) * h

    def _sample_cmd(self, latch: bool = False):
        new = E.sample_command(self.skill, self.rng)  # the skill's task (unite_eval.SKILL_TASKS)
        if latch and self.posture_on:
            self.pending_cmd = new  # a posture skill switches command only at a cycle boundary (R49)
        else:
            self.cmd = new
        lo, hi = self.env_def["env"]["command_resample_s"]
        self.cmd_timer = int(round(self.rng.uniform(lo, hi) / self.control_dt))

    def reset(self, dr_scale: float = 0.0) -> np.ndarray:
        import mujoco

        self.dr_scale = float(np.clip(dr_scale, 0.0, 1.0))
        dr = self.env_def["randomisation_min"]

        # R37 domain randomisation scaled by curriculum stage
        self.m.geom_friction[:] = self.base_friction
        self.m.body_mass[:] = self.base_mass
        self.m.actuator_forcerange[:] = self.base_forcerange
        self.m.opt.gravity[:] = self.base_gravity
        self.m.actuator_gainprm[:] = self.base_gainprm
        self.m.actuator_biasprm[:] = self.base_biasprm
        self.m.dof_frictionloss[:] = self.base_frictionloss
        self.m.dof_armature[:] = self.base_armature
        self.m.body_ipos[:] = self.base_ipos
        self.joint_offset[:] = 0.0
        rough_m = 0.0

        h = 0.0 if self.posture_on else float(self.harden_level)
        if self.dr_scale > 0.0:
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

            def strength(on_prob: float = base_p) -> float:
                """0 (factor off this episode), or a stage-scaled strength: the envelope edge itself (the eval corner)
                with FACTOR_CORNER_PROB, else uniform in [FACTOR_MIN_STRENGTH, 1]."""
                if self.rng.random() >= on_prob:
                    return 0.0
                if self.rng.random() < FACTOR_CORNER_PROB:
                    return self.dr_scale
                return float(self.rng.uniform(FACTOR_MIN_STRENGTH, 1.0)) * self.dr_scale

            def two_sided(key: str, nominal: float) -> float:
                """Nominal, or toward one end of the range (picked at random) by the factor's strength."""
                s = strength()
                if s <= 0.0:
                    return nominal
                edge = dr[key][0] if self.rng.random() < 0.5 else dr[key][1]
                return float(nominal + (edge - nominal) * s)

            self.m.geom_friction[:, 0] = two_sided("floor_friction", 0.8)
            self.m.body_mass[:] = self.base_mass * two_sided("body_mass_scale", 1.0)
            if self.m.nbody > 1:
                if "base_payload_mass_frac" in dr:
                    payload = two_sided("base_payload_mass_frac", 0.0) * self.total_mass
                else:
                    payload = two_sided("base_payload_kg", 0.0)
                self.m.body_mass[1] = max(0.05 * float(self.base_mass[1]), float(self.m.body_mass[1]) + payload)
            self.m.actuator_forcerange[:] = self.base_forcerange * two_sided("motor_strength_scale", 1.0)
            slope_deg = dr["terrain_slope_max_deg"][1] * strength(slope_p)
            if slope_deg > 0.0:
                rad = math.radians(slope_deg)
                hdg = float(self.rng.uniform(-math.pi, math.pi))
                g = abs(float(self.base_gravity[2]))
                self.m.opt.gravity[:] = [
                    g * math.sin(rad) * math.cos(hdg),
                    g * math.sin(rad) * math.sin(hdg),
                    -g * math.cos(rad),
                ]
            lat_ms = dr["action_latency_ms"][1] * strength()
            delay_steps = int(round(lat_ms / (self.control_dt * 1000.0)))
            self.push_mps = dr["push_max_mps"][1] * push_mult * strength(push_p)
            gb = dr["imu_gyro_bias_rad_s"][1] * strength()
            self.gyro_bias = self.rng.uniform(-gb, gb, size=3)
            # Position servos: kp = gainprm[0] = -biasprm[1], kv = -biasprm[2]
            kp = two_sided("kp_scale", 1.0)
            self.m.actuator_gainprm[:, 0] = self.base_gainprm[:, 0] * kp
            self.m.actuator_biasprm[:, 1] = self.base_biasprm[:, 1] * kp
            self.m.actuator_biasprm[:, 2] = self.base_biasprm[:, 2] * two_sided("kd_scale", 1.0)
            self.m.dof_frictionloss[:] = self.base_frictionloss * two_sided("joint_friction_scale", 1.0)
            self.m.dof_armature[:] = self.base_armature * two_sided("armature_scale", 1.0)
            if self.m.nbody > 1:
                com = dr["com_offset_m"][1] * strength()
                self.m.body_ipos[1] = self.base_ipos[1] + self.rng.uniform(-com, com, size=3)
            jo = dr["joint_offset_rad"][1] * strength()
            self.joint_offset[:] = self.rng.uniform(-jo, jo, size=len(self.joint_offset))
            rough_m = dr["terrain_rough_max_m"][1] * strength()
        else:
            delay_steps = 0
            self.push_mps = 0.0
            self.gyro_bias = np.zeros(3)
        if self.posture_on:  # drawn as for standing (same RNG stream), then zeroed: they do not apply (R49)
            self.push_mps = 0.0
            self.m.opt.gravity[:] = self.base_gravity
            rough_m = 0.0

        mujoco.mj_resetData(self.m, self.d)
        if self.m.nkey > 0:
            mujoco.mj_resetDataKeyframe(self.m, self.d, 0)
        if self.posture_on:
            self.d.qpos[:] = self.key_qpos
        for ri, qp in self.jm["qpos"].items():
            self.d.qpos[qp] = self.jm["default"][ri] + float(self.rng.normal(0.0, RESET_JOINT_STD))
        if self.m.nq >= 7:  # R36 reset: any heading (yaw about world z); the stance itself is the keyframe's
            yaw = float(self.rng.uniform(-math.pi, math.pi))
            qz = np.array([math.cos(yaw / 2), 0.0, 0.0, math.sin(yaw / 2)])
            w1, x1, y1, z1 = qz
            w2, x2, y2, z2 = self.d.qpos[3:7]
            self.d.qpos[3:7] = [
                w1 * w2 - x1 * x2 - y1 * y2 - z1 * z2,
                w1 * x2 + x1 * w2 + y1 * z2 - z1 * y2,
                w1 * y2 - x1 * z2 + y1 * w2 + z1 * x2,
                w1 * z2 + x1 * y2 - y1 * x2 + z1 * w2,
            ]
            if self.is_getup:
                u = float(self.rng.random())
                is_quad = (str(self.c.get("kind") or "").lower() == "quadruped") or (self.home_z < 0.45)
                standing_reset = False
                if is_quad:
                    if u < 0.25:  # supine (on back)
                        g_roll = math.pi + float(self.rng.uniform(-0.30, 0.30))
                        g_pitch = float(self.rng.uniform(-0.25, 0.25))
                        g_z = max(0.18, 0.65 * self.home_z)
                    elif u < 0.50:  # prone (face / chest down)
                        g_roll = float(self.rng.uniform(-0.35, 0.35))
                        g_pitch = float(self.rng.uniform(-0.35, 0.35))
                        g_z = max(0.28, 0.90 * self.home_z)
                    elif u < 0.70:  # side-lying left/right
                        side = 1.0 if float(self.rng.random()) < 0.5 else -1.0
                        g_roll = side * 0.5 * math.pi + float(self.rng.uniform(-0.25, 0.25))
                        g_pitch = float(self.rng.uniform(-0.25, 0.25))
                        g_z = max(0.24, 0.85 * self.home_z)
                    elif u < 0.80:  # stumble / crouch recovery
                        g_roll = float(self.rng.uniform(-0.6, 0.6))
                        g_pitch = float(self.rng.uniform(-0.6, 0.6))
                        g_z = max(0.30, 0.95 * self.home_z)
                    else:  # standing balance (20%) so eval's standing start holds upright cleanly
                        standing_reset = True
                        g_roll = 0.0
                        g_pitch = 0.0
                        g_z = self.home_z
                else:
                    dr_s = float(min(1.0, max(0.0, self.dr_scale)))
                    p_sup = 0.10 + 0.125 * dr_s
                    p_pro = p_sup + (0.10 + 0.125 * dr_s)
                    p_side = p_pro + 0.20
                    p_stmb = p_side + (0.35 - 0.20 * dr_s)
                    if u < p_sup:  # supine (on back)
                        g_roll = float(self.rng.uniform(-0.25, 0.25))
                        g_pitch = -0.5 * math.pi + float(self.rng.uniform(-0.25, 0.25))
                        g_z = max(0.16, 0.30 * self.home_z)
                    elif u < p_pro:  # prone (face / chest down)
                        g_roll = float(self.rng.uniform(-0.25, 0.25))
                        g_pitch = 0.5 * math.pi + float(self.rng.uniform(-0.25, 0.25))
                        g_z = max(0.16, 0.30 * self.home_z)
                    elif u < p_side:  # side-lying left/right (ramps tilt & height with dr_scale)
                        side = 1.0 if float(self.rng.random()) < 0.5 else -1.0
                        g_roll = side * (0.35 + 0.15 * dr_s) * math.pi + float(self.rng.uniform(-0.25, 0.25))
                        g_pitch = float(self.rng.uniform(-0.25, 0.25))
                        g_z = max(0.24, (0.45 - 0.10 * dr_s) * self.home_z)
                    elif u < p_stmb:  # stumble / crouch recovery
                        g_roll = float(self.rng.uniform(-0.6, 0.6))
                        g_pitch = float(self.rng.uniform(-0.6, 0.6))
                        g_z = max(0.55, 0.72 * self.home_z)
                    else:  # standing balance (25% -> 20%)
                        standing_reset = True
                        g_roll = 0.0
                        g_pitch = 0.0
                        g_z = self.home_z
                self._getup_fall_armed = bool(standing_reset)
                self._getup_upright_steps = 0
                if not standing_reset:
                    cr, sr = math.cos(g_roll / 2), math.sin(g_roll / 2)
                    cp, sp = math.cos(g_pitch / 2), math.sin(g_pitch / 2)
                    t_w, t_x, t_y, t_z = cp * cr, cp * sr, sp * cr, -sp * sr
                    w2, x2, y2, z2 = self.d.qpos[3:7]
                    qt = np.array(
                        [
                            w2 * t_w - x2 * t_x - y2 * t_y - z2 * t_z,
                            w2 * t_x + x2 * t_w + y2 * t_z - z2 * t_y,
                            w2 * t_y - x2 * t_z + y2 * t_w + z2 * t_x,
                            w2 * t_z + x2 * t_y - y2 * t_x + z2 * t_w,
                        ]
                    )
                    self.d.qpos[3:7] = qt / max(1e-12, float(np.linalg.norm(qt)))
                    self.d.qpos[2] = g_z
                    for j_ri, qp in self.jm["qpos"].items():
                        q_val = self.jm["default"][j_ri] + float(self.rng.normal(0.0, 0.20))
                        jn = self.jm.get("jnt", {}).get(j_ri)
                        j_idx = mujoco.mj_name2id(self.m, mujoco.mjtObj.mjOBJ_JOINT, jn) if jn else -1
                        if j_idx >= 0 and self.m.jnt_limited[j_idx]:
                            lo, hi = float(self.m.jnt_range[j_idx, 0]), float(self.m.jnt_range[j_idx, 1])
                            inset = 0.05 if (hi - lo) > 0.12 else 0.0
                            q_val = min(max(q_val, lo + inset), hi - inset)
                        self.d.qpos[qp] = q_val
                self.d.qvel[:] = 0.0
            elif h > 0.0:
                tilt_lim = HARDEN_RESET_TILT_MAX * h
                roll = float(self.rng.uniform(-tilt_lim, tilt_lim))
                pitch = float(self.rng.uniform(-tilt_lim, tilt_lim))
                cr, sr = math.cos(roll / 2), math.sin(roll / 2)
                cp, sp = math.cos(pitch / 2), math.sin(pitch / 2)
                t_w, t_x, t_y, t_z = cp * cr, cp * sr, sp * cr, -sp * sr
                w2, x2, y2, z2 = self.d.qpos[3:7]
                qt = np.array(
                    [
                        w2 * t_w - x2 * t_x - y2 * t_y - z2 * t_z,
                        w2 * t_x + x2 * t_w + y2 * t_z - z2 * t_y,
                        w2 * t_y - x2 * t_z + y2 * t_w + z2 * t_x,
                        w2 * t_z + x2 * t_y - y2 * t_x + z2 * t_w,
                    ]
                )
                self.d.qpos[3:7] = qt / max(1e-12, float(np.linalg.norm(qt)))
        self.spawn_xy = (float(self.d.qpos[0]), float(self.d.qpos[1])) if self.m.nq >= 2 else (0.0, 0.0)
        # R37 roughness: the rocky terrain risen rough_m through the floor at a random shift, parked when 0, and the
        # creature lifted clear of it (unite_terrain.py; the same placement as the eval's rough corner and the GPU env)
        self.d.mocap_pos[self.terrain_mid] = TR.placement(rough_m, self.terrain_top, tuple(self.rng.random(2)))
        if rough_m > 0.0 and self.m.nq >= 3:
            self.d.qpos[2] += rough_m
        if self.posture_on:
            P.place_anchor(self.m, self.d, self.anchor)  # gantry: the anchor at the (yawed) hang pose
        mujoco.mj_forward(self.m, self.d)
        if self.app is not None:  # R53: the app's objects placed for the new episode (e.g. the ball on its spot)
            self.app.reset(self.m, self.d, self.rng)

        self.step_count = 0
        self.gait_phase = 0.0
        self.pending_cmd = None
        if self.skill == "stand" and h > 0.0 and not self.posture_on and bool(self._upper_act_mask.any()) and self.rng.random() < 0.7:
            amp = HARDEN_STAND_ARM_DISTURB_MAX * h
            self._arm_disturb_amp = np.where(
                self._upper_act_mask, self.rng.uniform(-amp, amp, size=len(self._act_ri)), 0.0
            )
            self._arm_disturb_freq = np.where(
                self._upper_act_mask, self.rng.uniform(0.35, 1.2, size=len(self._act_ri)), 0.0
            )
            self._arm_disturb_phase = np.where(
                self._upper_act_mask, self.rng.uniform(0.0, 2.0 * math.pi, size=len(self._act_ri)), 0.0
            )
        else:
            self._arm_disturb_amp[:] = 0.0
            self._arm_disturb_freq[:] = 0.0
            self._arm_disturb_phase[:] = 0.0
        self.prev_act = np.zeros(len(self.jm["roles"]), dtype=np.float32)
        self.act_queue = deque([self.prev_act.copy() for _ in range(delay_steps + 1)], maxlen=delay_steps + 1)
        self.guard_last = self.d.qpos[self._act_qadr].copy()  # the guard's first reference: where the joints are
        if self.r1_shaping:
            self.rough_m = float(rough_m)
            self.prev_act_force = np.zeros(self.m.nu, dtype=np.float64)
            self.foot_air_time = np.zeros(2, dtype=np.float64)
            if self._foot_sids is not None:
                fpos = self.d.site_xpos[list(self._foot_sids)]
                self.prev_foot_xy = fpos[:, :2].copy()
                self.foot_in_contact = fpos[:, 2] <= (FOOT_CONTACT_Z_M + self.rough_m)
            else:
                self.prev_foot_xy = np.zeros((2, 2), dtype=np.float64)
                self.foot_in_contact = np.ones(2, dtype=bool)
        self._sample_cmd()
        plo, phi = self._push_interval_bounds()
        self.push_timer = int(round(self.rng.uniform(plo, phi) / self.control_dt))
        return self._obs()

    def privileged(self) -> np.ndarray:
        """Critic-only extras (never exported, never seen by the actor): the true gravity direction in the body frame
        (slope), base linear velocity in the body frame, base height, and this episode's friction, latency, motor
        strength and payload. Without them the critic cannot tell a tilted floor or a late actuator from a clean
        world, and its values under randomisation are mostly noise."""
        rot_t = RO.quat_to_mat(self.d.qpos[3:7]).T if self.m.nq >= 7 else np.eye(3)
        g = np.asarray(self.m.opt.gravity, dtype=np.float64)
        g_body = rot_t @ (g / max(1e-9, float(np.linalg.norm(g))))
        v_body = rot_t @ np.asarray(self.d.qvel[0:3], dtype=np.float64) if self.m.nv >= 3 else np.zeros(3)
        strength = float(self.m.actuator_forcerange[0, 1] / self.base_forcerange[0, 1]) if self.m.nu else 1.0
        payload = float(self.m.body_mass[1] - self.base_mass[1]) if self.m.nbody > 1 else 0.0
        extra = [
            *g_body,
            *v_body,
            float(self.d.qpos[2]) - self.home_z,
            float(self.m.geom_friction[0, 0]),
            float(len(self.act_queue) - 1),
            strength - 1.0,
            0.25 * payload,
        ]
        return np.asarray(extra, dtype=np.float32)

    def _obs(self) -> np.ndarray:
        ns = self.env_def["obs_noise_min_std"]
        jp = {
            jn: float(self.d.qpos[self.jm["qpos"][ri]]) + float(self.joint_offset[i])  # encoder offset (R37)
            for i, (ri, jn) in enumerate(self.jm["jnt"].items())
        }
        jv = {jn: float(self.d.qvel[self.jm["qvel"][ri]]) for ri, jn in self.jm["jnt"].items()}
        quat = self.d.qpos[3:7].copy() if self.m.nq >= 7 else np.array([1.0, 0.0, 0.0, 0.0])
        angvel = self.d.qvel[3:6].copy() if self.m.nv >= 6 else np.zeros(3)

        if self.dr_scale > 0.0:
            for jn in jp:
                jp[jn] += float(self.rng.normal(0.0, ns["joint_pos_rel"] * self.dr_scale))
            for jn in jv:
                jv[jn] += float(self.rng.normal(0.0, ns["joint_vel"] * self.dr_scale))
            angvel = angvel + self.gyro_bias + self.rng.normal(0.0, ns["base_ang_vel"] * self.dr_scale, size=3)

        obs = self.ro.build(
            joint_pos=jp,
            joint_vel=jv,
            pelvis_quat=quat,
            pelvis_angvel=angvel,
            prev_action=self.prev_act,
            command=self.cmd,
            gait_phase=self.gait_phase,
        )
        gs = self.ro.slots["projected_gravity"][0]
        obs[gs : gs + 3] = gravity_in_body(quat, self.m.opt.gravity).astype(np.float32)  # real IMU on a slope
        if self.dr_scale > 0.0:
            gs = self.ro.slots["projected_gravity"][0]
            obs[gs : gs + 3] += self.rng.normal(0.0, ns["projected_gravity"] * self.dr_scale, size=3).astype(np.float32)
        if self.app is not None:  # R53: the app's extra inputs follow the contract's observation
            obs = np.concatenate([obs, self.app.observe(self.d)])
        return obs

    def step(self, raw_action: np.ndarray) -> tuple[np.ndarray, float, bool, bool, dict]:
        import mujoco

        act = np.asarray(raw_action, dtype=np.float32).reshape(-1)
        prev = self.prev_act.copy()
        self.act_queue.append(act.copy())
        applied = self.act_queue[0]
        self.prev_act = act

        jm, ri = self.jm, self._act_ri
        a = np.clip(applied[ri], jm["clip_lo"], jm["clip_hi"]).astype(np.float64)
        q_star = np.clip(jm["default"][ri] + a * jm["scale"][ri], jm["soft_lo"][ri], jm["soft_hi"][ri])
        if self.skill == "stand" and self.harden_level > 0.0 and not self.posture_on and bool(self._arm_disturb_amp.any()):
            t_sec = self.step_count * self.control_dt
            q_star = np.clip(
                q_star + self._arm_disturb_amp * np.sin(2.0 * math.pi * self._arm_disturb_freq * t_sec + self._arm_disturb_phase),
                jm["soft_lo"][ri],
                jm["soft_hi"][ri],
            )
        if self.guard is not None:  # what the robot's runner sends: slew-limited, torque-clipped
            q_star = self.guard.apply(q_star, self.guard_last, self.d.qpos[self._act_qadr])
            self.guard_last = q_star
        self.d.ctrl[self._act_ai] = np.where(self._act_on, q_star, jm["default"][ri])

        self.push_timer -= 1
        if self.push_mps > 0.0 and self.push_timer <= 0 and self.m.nv >= 2:
            ang = float(self.rng.uniform(-math.pi, math.pi))
            if self.push_back_frac is not None and self.m.nq >= 7 and self.rng.random() < self.push_back_frac:
                qw, qx, qy, qz = (float(v) for v in self.d.qpos[3:7])
                yaw = math.atan2(2.0 * (qw * qz + qx * qy), 1.0 - 2.0 * (qy * qy + qz * qz))
                ang = yaw + math.pi + 0.5 * ang  # into the rear half: facing + 180 deg +- 90 deg
            self.d.qvel[0] += self.push_mps * math.cos(ang)
            self.d.qvel[1] += self.push_mps * math.sin(ang)
            if self.harden_level > 0.0 and not self.posture_on and self.m.nv >= 6:
                ref_max = max(1e-6, float(self.env_def["randomisation_min"]["push_max_mps"][1]))
                ang_mag = HARDEN_ANG_PUSH_MAX * float(self.harden_level) * min(1.0, self.push_mps / ref_max)
                tang = float(self.rng.uniform(-math.pi, math.pi))
                self.d.qvel[3] += ang_mag * math.cos(tang)
                self.d.qvel[4] += ang_mag * math.sin(tang)
            plo, phi = self._push_interval_bounds()
            self.push_timer = int(round(self.rng.uniform(plo, phi) / self.control_dt))

        for _ in range(self.decimation):
            mujoco.mj_step(self.m, self.d)

        self.step_count += 1
        wrapped = False
        if self.posture_on:  # the skill's cycle clock (cmd[0] Hz while active, 0 while still)
            ph, wr = P.advance_phase(np.array([self.gait_phase]), self.cmd[None, :], self.control_dt, np)
            self.gait_phase, wrapped = float(ph[0]), bool(wr[0])
        else:
            self.gait_phase = (self.gait_phase + self.control_dt / 0.8) % 1.0
        self.cmd_timer -= 1
        if self.cmd_timer <= 0:
            self._sample_cmd(latch=True)
        if self.pending_cmd is not None and (wrapped or not bool(P.cmd_active(self.cmd[None, :], np)[0])):
            self.cmd, self.pending_cmd = self.pending_cmd, None

        # R36 termination vs truncation
        gz = float(gravity_in_body(self.d.qpos[3:7], self.m.opt.gravity)[2]) if self.m.nq >= 7 else -1.0
        z = float(self.d.qpos[2]) if self.m.nq >= 3 else self.home_z
        if self.is_getup and not self._getup_fall_armed:
            if z >= 0.80 * self.home_z and (-gz) >= 0.85:
                self._getup_upright_steps += 1
                if self._getup_upright_steps >= 25:  # 0.5 s standing upright -> arm real-Earth fall rule
                    self._getup_fall_armed = True
            else:
                self._getup_upright_steps = 0
        eff_fall_h = self._base_fall_h if (self.is_getup and self._getup_fall_armed) else self.fall_h
        eff_fall_gz = self._base_fall_gz if (self.is_getup and self._getup_fall_armed) else self.fall_gz
        terminated = (
            (eff_fall_h > 0.0 and z < eff_fall_h)
            or (eff_fall_gz > 0.0 and abs(gz) < eff_fall_gz)
            or (not np.isfinite(self.d.qpos).all())
        )
        if self.posture_on:  # R49: no fall rule; gantry anchor drift / supine roll-over
            g_body = gravity_in_body(self.d.qpos[3:7], self.m.opt.gravity)[None, :]
            up = P.up_score(g_body, self.up_body[None, :], np)
            drift = (
                np.array([float(np.linalg.norm(self.d.qpos[0:3] - self.d.mocap_pos[self.anchor]))])
                if self.anchor >= 0
                else np.zeros(1)
            )
            terminated = terminated or bool(P.terminated(self.posture, up, drift, np)[0])
            gz = -float(np.clip(up[0], -1.0, 1.0))  # the upright reward reads the posture's own up axis
        truncated = (not terminated) and (self.step_count >= self.max_steps)

        # R38 10 core reward terms
        rw = T.reward_weights(self.env_def)
        vx = float(self.d.qvel[0]) if self.m.nv >= 1 else 0.0
        vy = float(self.d.qvel[1]) if self.m.nv >= 2 else 0.0
        if self.m.nq >= 7:  # the command is in the robot's heading frame (the reset yaw is random)
            w, x, y, z = (float(v) for v in self.d.qpos[3:7])
            yaw = math.atan2(2.0 * (w * z + x * y), 1.0 - 2.0 * (y * y + z * z))
            vx, vy = math.cos(yaw) * vx + math.sin(yaw) * vy, -math.sin(yaw) * vx + math.cos(yaw) * vy
        wz = float(self.d.qvel[5]) if self.m.nv >= 6 else 0.0
        wx = float(self.d.qvel[3]) if self.m.nv >= 4 else 0.0
        wy = float(self.d.qvel[4]) if self.m.nv >= 5 else 0.0

        lin_err2 = (self.cmd[0] - vx) ** 2 + (self.cmd[1] - vy) ** 2
        ang_err2 = (self.cmd[2] - wz) ** 2
        if self.posture_on:  # a posture command is the skill's, never a velocity: the base target is 0
            lin_err2, ang_err2 = vx * vx + vy * vy, wz * wz
        tau_sq = float(np.sum(self.d.actuator_force**2)) if self.m.nu > 0 else 0.0
        q = self.d.qpos[self._q_adr]
        over_lim = float(np.sum((q < self.jm["soft_lo"][self._q_ri]) | (q > self.jm["soft_hi"][self._q_ri])))

        track_gate = 1.0
        if self.is_getup:
            up_z_r = float(np.clip(-gz, -1.0, 1.0))
            z_r = float(self.d.qpos[2]) if self.m.nq >= 3 else self.home_z
            track_gate = float(np.clip((up_z_r - 0.5) / 0.5, 0.0, 1.0)) * float(
                np.clip((z_r / max(self.home_z, 1e-6) - 0.5) / 0.5, 0.0, 1.0)
            )

        ang_w = float(rw["track_ang_vel_z"]) * (2.5 if E.is_omni_locomotion(E.skill_task(self.skill)) else 1.0)
        terms = {
            "alive": float(rw["alive"]) * (0.0 if terminated else 1.0),
            "track_lin_vel_xy": float(rw["track_lin_vel_xy"])
            * math.exp(-lin_err2 / E.track_sigma_sq(self.skill))
            * track_gate,
            "track_ang_vel_z": ang_w * math.exp(-ang_err2 / 0.25) * track_gate,
            "upright": float(rw["upright"]) * float(np.clip(-gz, 0.0, 1.0)),
            "ang_vel_xy": float(rw["ang_vel_xy"]) * (wx * wx + wy * wy),
            "action_l2": float(rw["action_l2"]) * float(np.sum(act * act)),
            "action_rate": float(rw["action_rate"]) * float(np.sum((act - prev) ** 2)),
            "torque_l2": float(rw["torque_l2"]) * tau_sq,
            "joint_limit": float(rw["joint_limit"]) * over_lim,
            "fall": float(rw["fall"]) if terminated else 0.0,
        }
        frac = np.abs(self.d.actuator_force) / np.maximum(np.abs(self.m.actuator_forcerange[:, 1]), 1e-6)
        sat = np.clip((frac - TORQUE_SOFT_FRAC) / (1.0 - TORQUE_SOFT_FRAC), 0.0, None)
        to_stop = np.minimum(self.jm["hard_hi"][self._q_ri] - q, q - self.jm["hard_lo"][self._q_ri])
        stop = np.clip((STOP_MARGIN_RAD - to_stop) / STOP_MARGIN_RAD, 0.0, 2.0 if self.is_getup else None)
        terms["task_torque_sat"] = TASK_WEIGHTS["task_torque_sat"] * float(np.sum(sat * sat))
        terms["task_joint_stop"] = TASK_WEIGHTS["task_joint_stop"] * float(np.sum(stop * stop))
        if self.r1_shaping:
            has_prev = 1.0 if self.step_count > 1 else 0.0
            dtau = self.d.actuator_force - self.prev_act_force
            terms["task_torque_rate"] = R1_SHAPING_WEIGHTS["task_torque_rate"] * float(np.sum(dtau * dtau)) * has_prev
            self.prev_act_force = self.d.actuator_force.copy()
            if self._foot_sids is not None and not self.posture_on:
                cmd_speed = float(np.hypot(self.cmd[0], self.cmd[1])) + abs(float(self.cmd[2]))
                moving = 1.0 if cmd_speed > SHAPING_CMD_THRESH else 0.0
                fpos = self.d.site_xpos[list(self._foot_sids)]
                in_contact = fpos[:, 2] <= (FOOT_CONTACT_Z_M + self.rough_m)
                foot_vel_xy = (fpos[:, :2] - self.prev_foot_xy) / self.control_dt
                slip_sq = np.sum(foot_vel_xy * foot_vel_xy, axis=-1)
                terms["task_foot_slip"] = (
                    R1_SHAPING_WEIGHTS["task_foot_slip"]
                    * float(np.sum(slip_sq * in_contact.astype(np.float64)))
                    * moving
                    * has_prev
                )
                first_contact = in_contact & ~self.foot_in_contact
                air_bonus = np.clip(self.foot_air_time - AIR_TIME_MIN_S, 0.0, AIR_TIME_CAP_S) * first_contact.astype(
                    np.float64
                )
                terms["task_air_time"] = R1_SHAPING_WEIGHTS["task_air_time"] * float(np.sum(air_bonus)) * moving
                self.foot_air_time = np.where(in_contact, 0.0, self.foot_air_time + self.control_dt)
                self.foot_in_contact = in_contact.copy()
                self.prev_foot_xy = fpos[:, :2].copy()
            else:
                terms["task_foot_slip"] = 0.0
                terms["task_air_time"] = 0.0
        if self.skill == "hold_centre" and self.m.nq >= 2:  # stay on the spawn spot (pushes move it away)
            off = float(np.hypot(self.d.qpos[0] - self.spawn_xy[0], self.d.qpos[1] - self.spawn_xy[1]))
            terms["task_hold_centre"] = HOLD_CENTRE_WEIGHT * min(off, 1.0) ** 2
        if self.posture_on:  # R49 posture task terms: follow the reference, inside the skill's speed/torque caps
            jm, t_ri = self.jm, self._t_ri
            q_ref = np.clip(
                jm["default"][t_ri] + self.motion.delta(np.array([self.gait_phase]), self.cmd[None, :], np)[0, t_ri],
                jm["soft_lo"][t_ri],
                jm["soft_hi"][t_ri],
            )
            moved = P.command_move_mask(self.motion, t_ri, self.cmd[None, :], self._t_move, np)
            pt = P.task_terms(
                self.d.qpos[self._t_adr][None, :],
                self.d.qvel[self._t_vadr][None, :],
                q_ref[None, :],
                frac[None, :],
                self.limits,
                moved,
                np,
            )
            for k, v in pt.items():
                terms[k] = float(v[0])
        if self.task_reward_fn is not None:
            extra = self.task_reward_fn(self) or {}
            for k, v in extra.items():
                name = k if k.startswith("task_") else f"task_{k}"
                terms[name] = float(v)
        if self.app is not None:  # R53: the app task's terms; losing the object ends the episode (not a fall)
            app_terms, lost = self.app.update(self.d, self.control_dt)
            terms.update(app_terms)
            if lost and not terminated:
                terminated, truncated = True, False

        total_r = sum(terms.values())
        return self._obs(), float(total_r), terminated, truncated, {"terms": terms}


def _step_envs(envs, ep_ret, ep_len, acts, dr_scale):
    """Step each env once with its action, resetting finished episodes at `dr_scale`.

    Returns (next_obs, rewards, falls_flags, n_falls, term_sums, finished_returns, finished_lengths_s,
    timeout_flags), in env order. Each next_obs row is the contract observation followed by the N_PRIV critic extras.
    """
    obs, rews, dones, done_rets, done_lens, truncs = [], [], [], [], [], []
    term_sums: dict[str, float] = {}
    falls = 0
    for i, e in enumerate(envs):
        no, r, term, trunc, info = e.step(acts[i])
        ep_ret[i] += r
        ep_len[i] += 1
        for k, v in info["terms"].items():
            term_sums[k] = term_sums.get(k, 0.0) + v
        if term:
            falls += 1
        if term or trunc:
            done_rets.append(ep_ret[i])
            done_lens.append(ep_len[i] * e.control_dt)
            ep_ret[i] = 0.0
            ep_len[i] = 0
            no = e.reset(dr_scale)
        obs.append(np.concatenate([no, e.privileged()]))
        rews.append(r)
        dones.append(1.0 if term else 0.0)
        truncs.append(1.0 if (trunc and not term) else 0.0)
    return (
        np.stack(obs),
        np.asarray(rews, dtype=np.float32),
        np.asarray(dones, dtype=np.float32),
        falls,
        term_sums,
        done_rets,
        done_lens,
        np.asarray(truncs, dtype=np.float32),
    )


def _push_on_prob(args) -> float:
    """--push-on-prob, or the default factor gating (FACTOR_ON_PROB)."""
    p = getattr(args, "push_on_prob", None)
    if p is None:
        return FACTOR_ON_PROB
    if not 0.0 <= float(p) <= 1.0:
        raise SystemExit(f"--push-on-prob must be in [0, 1], got {p}")
    return float(p)


def _slope_on_prob(args) -> float:
    """--slope-on-prob, or the default factor gating (FACTOR_ON_PROB)."""
    p = getattr(args, "slope_on_prob", None)
    if p is None:
        return FACTOR_ON_PROB
    if not 0.0 <= float(p) <= 1.0:
        raise SystemExit(f"--slope-on-prob must be in [0, 1], got {p}")
    return float(p)


def _push_back_frac(args) -> float | None:
    """--push-back-frac, or None (push directions uniform, the original draw)."""
    p = getattr(args, "push_back_frac", None)
    if p is None:
        return None
    if not 0.0 <= float(p) <= 1.0:
        raise SystemExit(f"--push-back-frac must be in [0, 1], got {p}")
    return float(p)


def _env_worker(
    conn,
    creature: str,
    skill: str,
    seeds: list[int],
    task_reward: str | None,
    push_on_prob: float = FACTOR_ON_PROB,
    push_back_frac: float | None = None,
    slope_on_prob: float = FACTOR_ON_PROB,
    r1_shaping: bool = False,
) -> None:
    """One worker process: owns the envs for `seeds` and steps them on request (see _EnvPool)."""
    # Ctrl+C reaches every process of the console; only the trainer decides when to stop (after an iteration,
    # with a checkpoint), so a worker must not die under it mid-step.
    signal.signal(signal.SIGINT, signal.SIG_IGN)
    task_fn = _load_task_reward(task_reward)
    envs = [RealEarthEnv(creature, skill, seed=s, task_reward_fn=task_fn, r1_shaping=r1_shaping) for s in seeds]
    for e in envs:
        e.push_on_prob, e.push_back_frac, e.slope_on_prob = push_on_prob, push_back_frac, slope_on_prob
    ep_ret = np.zeros(len(envs), dtype=np.float64)
    ep_len = np.zeros(len(envs), dtype=np.int32)
    try:
        while True:
            cmd, payload = conn.recv()
            if cmd == "reset":
                conn.send(np.stack([np.concatenate([e.reset(payload), e.privileged()]) for e in envs]))
            elif cmd == "step":
                conn.send(_step_envs(envs, ep_ret, ep_len, payload[0], payload[1]))
            elif cmd == "harden":
                lvl = float(payload)
                for e in envs:
                    e.harden_level = lvl
                conn.send(True)
            else:
                break
    finally:
        conn.close()


class _EnvPool:
    """The training envs, stepped in this process (workers=1) or split over worker processes.

    Env i always has seed `seed + i` and its own RNG, and results come back in env order, so the rollouts (and
    therefore the trained policy) are the same for any worker count; only the order of float additions in the
    logged reward-term sums can differ. Workers use the 'spawn' start method on every OS.
    """

    def __init__(
        self,
        creature,
        skill,
        seed,
        num_envs,
        task_reward,
        workers,
        push_on_prob=FACTOR_ON_PROB,
        push_back_frac=None,
        slope_on_prob=FACTOR_ON_PROB,
        r1_shaping=False,
    ):
        self.workers = max(1, min(int(workers), int(num_envs)))
        seeds = [seed + i for i in range(num_envs)]
        if self.workers == 1:
            task_fn = _load_task_reward(task_reward)
            self.envs = [
                RealEarthEnv(creature, skill, seed=s, task_reward_fn=task_fn, r1_shaping=r1_shaping) for s in seeds
            ]
            for e in self.envs:
                e.push_on_prob, e.push_back_frac, e.slope_on_prob = push_on_prob, push_back_frac, slope_on_prob
            self.ep_ret = np.zeros(num_envs, dtype=np.float64)
            self.ep_len = np.zeros(num_envs, dtype=np.int32)
            return
        import multiprocessing as mp

        ctx = mp.get_context("spawn")
        self.bounds, self.conns, self.procs = [], [], []
        for chunk in np.array_split(np.arange(num_envs), self.workers):
            lo, hi = int(chunk[0]), int(chunk[-1]) + 1
            parent, child = ctx.Pipe()
            proc = ctx.Process(
                target=_env_worker,
                args=(
                    child,
                    creature,
                    skill,
                    seeds[lo:hi],
                    task_reward,
                    push_on_prob,
                    push_back_frac,
                    slope_on_prob,
                    r1_shaping,
                ),
                daemon=True,
            )
            proc.start()
            child.close()
            self.bounds.append((lo, hi))
            self.conns.append(parent)
            self.procs.append(proc)

    def reset(self, dr_scale: float) -> np.ndarray:
        if self.workers == 1:
            return np.stack([np.concatenate([e.reset(dr_scale), e.privileged()]) for e in self.envs])
        for conn in self.conns:
            conn.send(("reset", dr_scale))
        return np.concatenate([conn.recv() for conn in self.conns])

    def step(self, acts: np.ndarray, dr_scale: float):
        if self.workers == 1:
            return _step_envs(self.envs, self.ep_ret, self.ep_len, acts, dr_scale)
        for (lo, hi), conn in zip(self.bounds, self.conns, strict=True):
            conn.send(("step", (acts[lo:hi], dr_scale)))
        parts = [conn.recv() for conn in self.conns]
        term_sums: dict[str, float] = {}
        for part in parts:
            for k, v in part[4].items():
                term_sums[k] = term_sums.get(k, 0.0) + v
        return (
            np.concatenate([p[0] for p in parts]),
            np.concatenate([p[1] for p in parts]),
            np.concatenate([p[2] for p in parts]),
            sum(p[3] for p in parts),
            term_sums,
            [x for p in parts for x in p[5]],
            [x for p in parts for x in p[6]],
            np.concatenate([p[7] for p in parts]),
        )

    def set_harden(self, level: float) -> None:
        lvl = float(min(1.0, max(0.0, level)))
        if self.workers == 1:
            for e in self.envs:
                e.harden_level = lvl
            return
        for conn in self.conns:
            conn.send(("harden", lvl))
        for conn in self.conns:
            conn.recv()

    def close(self) -> None:
        if self.workers == 1:
            return
        for conn in self.conns:
            try:
                conn.send(("close", None))
                conn.close()
            except (BrokenPipeError, OSError):
                pass
        for proc in self.procs:
            proc.join(timeout=10)


def _make_mlp(
    n_obs: int,
    n_act: int,
    hidden: tuple[int, ...] = (256, 256, 128),
    init_std: float = 0.45,
    n_priv: int = N_PRIV,
    residual_base_dim: int | None = None,
    residual_scale: float = 1.0,
    obs_norm: str = "none",
    obs_clip: float | None = None,
):
    """Actor: plain MLP over the contract's n_obs floats (or CURRY frozen-base + zero-init residual MLP when
    residual_base_dim is set; this is all that is exported). Critic: MLP over the same floats plus n_priv privileged
    extras; it exists only during training. Both take the full row (obs + extras)."""
    import torch
    import torch.nn as nn

    def _build_branch(in_dim: int, zero_last: bool) -> nn.Sequential:
        layers: list[nn.Module] = []
        d = in_dim
        for h in hidden:
            layers += [nn.Linear(d, h), nn.ELU()]
            d = h
        layers.append(nn.Linear(d, n_act))
        seq = nn.Sequential(*layers)
        with torch.no_grad():
            if zero_last:
                seq[-1].weight.zero_()
            else:
                seq[-1].weight.mul_(0.01)
            seq[-1].bias.zero_()
        return seq

    class RunningObsNorm(nn.Module):
        """Online Welford running mean/variance normalizer (baked into exported ONNX as float32 Sub/Mul/Clip)."""

        def __init__(self, dim: int, eps: float = 1e-5, clip: float | None = None):
            super().__init__()
            self.dim = int(dim)
            self.eps = float(eps)
            self.clip = None if clip is None else float(clip)
            self.register_buffer("mean", torch.zeros(self.dim, dtype=torch.float32))
            self.register_buffer("var", torch.ones(self.dim, dtype=torch.float32))
            self.register_buffer("count", torch.tensor(1e-4, dtype=torch.float64))

        @torch.no_grad()
        def update(self, x: torch.Tensor) -> None:
            if x.numel() == 0:
                return
            x64 = x.detach().reshape(-1, self.dim).to(dtype=torch.float64)
            batch_count = float(x64.shape[0])
            batch_mean = x64.mean(dim=0)
            batch_var = x64.var(dim=0, unbiased=False)
            cur_mean = self.mean.to(dtype=torch.float64)
            cur_var = self.var.to(dtype=torch.float64)
            cur_count = float(self.count.item())
            tot_count = cur_count + batch_count
            delta = batch_mean - cur_mean
            new_mean = cur_mean + delta * (batch_count / tot_count)
            m_a = cur_var * cur_count
            m_b = batch_var * batch_count
            m2 = m_a + m_b + (delta**2) * (cur_count * batch_count / tot_count)
            new_var = torch.clamp(m2 / tot_count, min=1e-8)
            self.mean.copy_(new_mean.to(dtype=torch.float32))
            self.var.copy_(new_var.to(dtype=torch.float32))
            self.count.fill_(tot_count)

        def inv_std(self) -> torch.Tensor:
            return torch.rsqrt(torch.clamp(self.var, min=1e-8) + self.eps).to(dtype=torch.float32)

        def forward(self, obs: torch.Tensor) -> torch.Tensor:
            out = (obs - self.mean) * self.inv_std()
            if self.clip is not None:
                out = torch.clamp(out, -self.clip, self.clip)
            return out

    class ResidualActor(nn.Module):
        """CURRY frozen-base + trainable residual actor: a(o) = pi_base(o[:base_obs_dim]) + scale * delta_pi(o)."""

        def __init__(self, base_obs_dim: int, scale: float):
            super().__init__()
            self.base_obs_dim = int(base_obs_dim)
            self.residual_scale = float(scale)
            self.base = _build_branch(self.base_obs_dim, zero_last=False)
            self.residual = _build_branch(n_obs, zero_last=True)
            for p in self.base.parameters():
                p.requires_grad_(False)
            self.base.eval()

        def forward(self, obs):
            base_out = self.base(obs[:, : self.base_obs_dim])
            res_out = self.residual(obs)
            if self.residual_scale == 1.0:
                return base_out + res_out
            return base_out + self.residual_scale * res_out

    class ActorCritic(nn.Module):
        def __init__(self):
            super().__init__()
            self.obs_norm_kind = str(obs_norm or "none")
            self.obs_clip = None if obs_clip is None else float(obs_clip)
            self.obs_norm: nn.Module | None = (
                RunningObsNorm(n_obs, clip=self.obs_clip) if self.obs_norm_kind == "rms" else None
            )
            if residual_base_dim is not None:
                self.actor: nn.Module = ResidualActor(residual_base_dim, residual_scale)
            else:
                # Small last layer: the untrained policy outputs ~0, i.e. holds the default pose (PD targets = defaults)
                # instead of random joint targets that throw the robot over before it can learn anything.
                self.actor = _build_branch(n_obs, zero_last=False)
            self.log_std = nn.Parameter(torch.full((n_act,), math.log(init_std)))

            clayers = []
            d = n_obs + n_priv
            for h in hidden:
                clayers += [nn.Linear(d, h), nn.ELU()]
                d = h
            clayers.append(nn.Linear(d, 1))
            self.critic = nn.Sequential(*clayers)

        def _prep_obs(self, obs: torch.Tensor) -> torch.Tensor:
            if self.obs_norm is not None:
                return self.obs_norm(obs)
            if self.obs_clip is not None:
                return torch.clamp(obs, -self.obs_clip, self.obs_clip)
            return obs

        def _prep_full(self, full: torch.Tensor) -> torch.Tensor:
            if self.obs_norm is None and self.obs_clip is None:
                return full
            return torch.cat([self._prep_obs(full[:, :n_obs]), full[:, n_obs:]], dim=-1)

        @torch.no_grad()
        def update_obs_norm(self, obs: torch.Tensor) -> None:
            if self.obs_norm is not None:
                self.obs_norm.update(obs[:, :n_obs])

        def value(self, full):
            return self.critic(self._prep_full(full)).squeeze(-1)

        def act(self, full):
            mean = self.actor(self._prep_obs(full[:, :n_obs]))
            std = self.log_std.exp().expand_as(mean)
            dist = torch.distributions.Normal(mean, std)
            a = dist.sample()
            return a, dist.log_prob(a).sum(-1), self.value(full), mean

        def evaluate(self, full, act):
            mean = self.actor(self._prep_obs(full[:, :n_obs]))
            std = self.log_std.exp().expand_as(mean)
            dist = torch.distributions.Normal(mean, std)
            return dist.log_prob(act).sum(-1), dist.entropy().sum(-1), self.value(full), mean, std

    return ActorCritic()


PARITY_TOL = 1e-5
GRAPH_CONTRACT_SCHEMA_VERSION = 1


def _contract_action_vectors(c: dict) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, tuple[float, float]]:
    """Return role-ordered (default, scale, soft_lo, soft_hi, (clip_lo, clip_hi)) arrays from contract.json."""
    roles = list(c["roles"]["canonical_order"])
    n = len(roles)
    mask = np.asarray(c["roles"]["mask"], dtype=np.float32)
    soft_f = float(c["action"].get("soft_limit_factor", 0.9))
    clip = c["action"].get("clip") or [-5.0, 5.0]
    clip_lo, clip_hi = float(clip[0]), float(clip[1])

    q_def = np.zeros(n, dtype=np.float32)
    scale = np.zeros(n, dtype=np.float32)
    soft_lo = np.full(n, -3.1415927, dtype=np.float32)
    soft_hi = np.full(n, 3.1415927, dtype=np.float32)
    for j in c["morphology"]["joints"]:
        role = j.get("role")
        if role not in roles:
            continue
        ri = roles.index(role)
        q_def[ri] = float(j.get("default") or 0.0)
        scale[ri] = float(j.get("action_scale") or 0.0) if mask[ri] != 0 else 0.0
        lim = j.get("limits") or j.get("range")
        if lim and len(lim) == 2:
            lo, hi = float(lim[0]), float(lim[1])
            mid = 0.5 * (lo + hi)
            half = 0.5 * (hi - lo) * soft_f
            soft_lo[ri] = mid - half
            soft_hi[ri] = mid + half
    return q_def, scale, soft_lo, soft_hi, (clip_lo, clip_hi)


def _lift_constants_to_initializers(onnx_model) -> None:
    """Convert Constant nodes carrying float TensorProto values into graph initializers (zero Constant ops)."""
    from onnx import TensorProto

    g = onnx_model.graph
    kept = []
    for node in g.node:
        if node.op_type == "Constant" and len(node.output) == 1:
            val_attr = next((a for a in node.attribute if a.name == "value" and a.HasField("t")), None)
            if val_attr is not None and val_attr.t.data_type == TensorProto.FLOAT:
                t = TensorProto()
                t.CopyFrom(val_attr.t)
                t.name = node.output[0]
                g.initializer.append(t)
                continue
        kept.append(node)
    del g.node[:]
    g.node.extend(kept)


def _build_export_module(
    model,
    c: dict,
    *,
    obs_norm_kind: str = "none",
    obs_clip: float | None = None,
    action_clip_in_graph: bool = False,
    bake_action_scale: bool = False,
):
    """Build the exact PyTorch module to export to ONNX (plain actor or self-contained obs/norm/policy/postproc)."""
    import peft_adapters as PEFT  # noqa: PLC0415
    import torch
    import torch.nn as nn

    actor = model.actor.cpu().eval()
    if PEFT.has_peft_adapters(actor):
        actor = PEFT.merge_peft_adapters(actor).cpu().eval()
    has_obs_norm = obs_norm_kind == "rms" and getattr(model, "obs_norm", None) is not None
    if not (has_obs_norm or obs_clip is not None or action_clip_in_graph or bake_action_scale):
        return actor

    q_def, a_scale, soft_lo, soft_hi, (clip_lo, clip_hi) = _contract_action_vectors(c)

    class SelfContainedActorExport(nn.Module):
        def __init__(self):
            super().__init__()
            self.actor = actor
            self.has_obs_norm = bool(has_obs_norm)
            self.has_obs_clip = obs_clip is not None
            self.has_action_clip = bool(action_clip_in_graph or bake_action_scale)
            self.bake_action_scale = bool(bake_action_scale)
            if self.has_obs_norm:
                norm_mod = model.obs_norm.cpu().eval()
                self.register_buffer("obs_mean", norm_mod.mean.detach().clone().to(dtype=torch.float32))
                self.register_buffer("obs_inv_std", norm_mod.inv_std().detach().clone().to(dtype=torch.float32))
            if self.has_obs_clip:
                c_val = abs(float(obs_clip))
                self.register_buffer("obs_clip_lo", torch.tensor(-c_val, dtype=torch.float32))
                self.register_buffer("obs_clip_hi", torch.tensor(c_val, dtype=torch.float32))
            if self.has_action_clip:
                self.register_buffer("act_clip_lo", torch.tensor(float(clip_lo), dtype=torch.float32))
                self.register_buffer("act_clip_hi", torch.tensor(float(clip_hi), dtype=torch.float32))
            if self.bake_action_scale:
                self.register_buffer("act_scale", torch.from_numpy(a_scale))
                self.register_buffer("act_default", torch.from_numpy(q_def))
                self.register_buffer("act_soft_lo", torch.from_numpy(soft_lo))
                self.register_buffer("act_soft_hi", torch.from_numpy(soft_hi))

        def forward(self, obs: torch.Tensor) -> torch.Tensor:
            x = obs
            if self.has_obs_norm:
                x = (x - self.obs_mean) * self.obs_inv_std
            if self.has_obs_clip:
                x = torch.clamp(x, min=self.obs_clip_lo, max=self.obs_clip_hi)
            y = self.actor(x)
            if self.has_action_clip:
                y = torch.clamp(y, min=self.act_clip_lo, max=self.act_clip_hi)
            if self.bake_action_scale:
                y = y * self.act_scale + self.act_default
                y = torch.clamp(y, min=self.act_soft_lo, max=self.act_soft_hi)
            return y

    return SelfContainedActorExport().cpu().eval()


def _canon_num(v: float) -> int | float:
    f = float(v)
    return int(f) if f.is_integer() else f


def build_graph_contract(
    c: dict,
    n_obs: int,
    *,
    obs_norm_kind: str = "none",
    obs_clip: float | None = None,
    action_clip_in_graph: bool = False,
    bake_action_scale: bool = False,
    opset: int = 17,
) -> tuple[dict, str]:
    """Canonical self-contained ONNX graph contract and its SHA-256 fingerprint (Python/JS/C++ identical)."""
    clip = c["action"].get("clip") or [-5.0, 5.0]
    gc = {
        "schema_version": GRAPH_CONTRACT_SCHEMA_VERSION,
        "creature": str(c["creature"]),
        "contract_version": int(c["contract_version"]),
        "interface_sha256": str(c["hashes"]["interface_sha256"]),
        "n_obs": int(n_obs),
        "n_action": int(c["action"]["n_action"]),
        "obs_norm": str(obs_norm_kind or "none"),
        "obs_clip": None if obs_clip is None else _canon_num(abs(float(obs_clip))),
        "action_clip": [_canon_num(clip[0]), _canon_num(clip[1])] if (action_clip_in_graph or bake_action_scale) else None,
        "action_space": "joint_targets" if bake_action_scale else "raw_action",
        "opset": int(opset),
    }
    return gc, L.fingerprint(gc)


def _export_onnx(
    model,
    n_obs: int,
    path: Path,
    c: dict | None = None,
    *,
    obs_norm_kind: str = "none",
    obs_clip: float | None = None,
    action_clip_in_graph: bool = False,
    bake_action_scale: bool = False,
    seed: int = 0,
    parity_tol: float = PARITY_TOL,
) -> tuple[float, dict | None, str | None]:
    import onnx
    import onnxruntime as ort
    import torch

    export_mod = (
        _build_export_module(
            model,
            c,
            obs_norm_kind=obs_norm_kind,
            obs_clip=obs_clip,
            action_clip_in_graph=action_clip_in_graph,
            bake_action_scale=bake_action_scale,
        )
        if c is not None
        else model.actor.cpu().eval()
    )
    dummy = torch.zeros(1, n_obs, dtype=torch.float32)
    torch.onnx.export(
        export_mod,
        dummy,
        str(path),
        input_names=["obs"],
        output_names=["actions"],
        opset_version=17,
        dynamic_axes={"obs": {0: "batch"}, "actions": {0: "batch"}},
        dynamo=False,
    )

    onnx_model = onnx.load(str(path))
    _lift_constants_to_initializers(onnx_model)

    rng = np.random.default_rng(int(seed) + 1337)
    probe_obs = (rng.standard_normal((4, n_obs)) * 0.5).astype(np.float32)
    batch_obs = (rng.standard_normal((64, n_obs)) * 0.5).astype(np.float32)
    with torch.no_grad():
        probe_want = export_mod(torch.from_numpy(probe_obs)).numpy().astype(np.float32)
        batch_want = export_mod(torch.from_numpy(batch_obs)).numpy().astype(np.float32)

    # Save cleaned graph first so ORT verifies the exact serialized bytes
    onnx.save(onnx_model, str(path))
    sess = ort.InferenceSession(str(path), providers=["CPUExecutionProvider"])
    probe_got = sess.run(None, {"obs": probe_obs})[0]
    batch_got = sess.run(None, {"obs": batch_obs})[0]
    probe_diff = float(np.abs(probe_got - probe_want).max())
    batch_diff = float(np.abs(batch_got - batch_want).max())
    max_diff = max(probe_diff, batch_diff)
    if not math.isfinite(max_diff) or max_diff >= parity_tol:
        raise RuntimeError(
            f"ONNX vs PyTorch parity failed: max_abs_diff={max_diff:.3e} >= {parity_tol:.1e} "
            f"(probe={probe_diff:.3e}, batch={batch_diff:.3e})"
        )

    gc, gc_sha = None, None
    if c is not None:
        gc, gc_sha = build_graph_contract(
            c,
            n_obs,
            obs_norm_kind=obs_norm_kind,
            obs_clip=obs_clip,
            action_clip_in_graph=action_clip_in_graph,
            bake_action_scale=bake_action_scale,
            opset=17,
        )
        probe_payload = {
            "seed": int(seed) + 1337,
            "tol": float(parity_tol),
            "n_samples": int(probe_obs.shape[0]),
            "ort_max_abs_diff": probe_diff,
            "obs": probe_obs.tolist(),
            "actions": probe_want.tolist(),
        }
        meta_pairs = {
            "unite.graph_contract": L.canonical(gc),
            "unite.graph_contract_sha256": gc_sha,
            "unite.creature": str(c["creature"]),
            "unite.interface_sha256": str(c["hashes"]["interface_sha256"]),
            "unite.contract_version": str(int(c["contract_version"])),
            "unite.parity_probe": json.dumps(probe_payload, separators=(",", ":")),
        }
        existing = {p.key: p for p in onnx_model.metadata_props}
        for k, v in meta_pairs.items():
            if k in existing:
                existing[k].value = v
            else:
                entry = onnx_model.metadata_props.add()
                entry.key = k
                entry.value = v
        onnx.checker.check_model(onnx_model)
        onnx.save(onnx_model, str(path))

    return max_diff, gc, gc_sha


START_IN_CYCLE = 0.8  # gantry skills on warp: the share of episodes that start part-way through the motion
REFERENCE_CRITIC_ITERS = 15  # PPO iterations after a reference warm-up in which only the critic is updated


def _reference_warmup(model, pool, n_iters: int, steps_per_env: int, n_obs: int, device) -> int:
    """A head start for a posture skill (--reference-warmup): before PPO, the actor is fitted to the action that puts
    each PD target on the skill's own reference motion (WarpEnvPool.reference_action), on states met while driving the
    full-envelope env. Why: from a pose that holds still, PPO only creeps toward a large motion (the tracking reward is
    flat far from the reference, and a KL-limited step moves a 0.2 std action a few hundredths per iteration):
    r1_head_look_v1 had not moved the head after 600 iterations, r1_supine_arm_raise never raised the arm in 4500.
    The first iteration drives with the reference, later ones mix in the actor's own action in a growing share of the
    worlds (DAgger), so it is fitted on the states it will itself reach. No reward is used and the critic is left
    alone: PPO then trains both across the envelope as before, and the 10-corner eval decides. Returns the env steps."""
    import torch

    opt_bc = torch.optim.Adam(model.actor.parameters(), lr=1e-3)
    n_worlds = int(pool.N)
    act_std = model.log_std.detach().exp()
    obs = pool.reset_tensor(1.0)
    buf_obs = torch.empty((steps_per_env, n_worlds, n_obs), dtype=torch.float32, device=device)
    buf_tgt = None
    steps = 0
    for k in range(n_iters):
        own_share = 0.8 * k / max(1, n_iters - 1)
        if k == (2 * n_iters) // 3:  # the last third settles at a lower lr
            for g in opt_bc.param_groups:
                g["lr"] = 3e-4
        for s in range(steps_per_env):
            target = pool.reference_action()
            with torch.no_grad():
                mean = model.actor(obs[:, :n_obs])
            own = torch.rand(n_worlds, device=device) < own_share
            # Driven with the exploration noise PPO will add. Without it the previous action in the observation is
            # the reference itself, the actor learns to repeat it, and under PPO's noise it becomes a random walk:
            # r1_arm_reach_q1206 tracked 1.37 of 2 in its first steps and 0.42 a few rollouts later with the policy
            # still frozen (2026-12-06).
            act = torch.where(own[:, None], mean, target) + torch.randn_like(target) * act_std
            if buf_tgt is None:
                buf_tgt = torch.empty((steps_per_env, *target.shape), dtype=torch.float32, device=device)
            buf_obs[s].copy_(obs[:, :n_obs])
            buf_tgt[s].copy_(target)
            obs = pool.step_tensor(act, 1.0)[0]
            steps += n_worlds
        pool.check()
        f_obs, f_tgt = buf_obs.reshape(-1, n_obs), buf_tgt.reshape(-1, buf_tgt.shape[-1])
        n_b = f_obs.shape[0]
        mb = max(1, n_b // 4)
        loss_last = 0.0
        for _ in range(4):
            perm = torch.randperm(n_b, device=device)
            for j in range(4):
                idx = perm[j * mb : (j + 1) * mb]
                loss = ((model.actor(f_obs[idx]) - f_tgt[idx]) ** 2).mean()
                opt_bc.zero_grad(set_to_none=True)
                loss.backward()
                torch.nn.utils.clip_grad_norm_(model.actor.parameters(), 1.0)
                opt_bc.step()
                loss_last = float(loss.item())
        if k == 0 or k == n_iters - 1 or (k + 1) % max(1, n_iters // 5) == 0:
            print(
                f"  reference warm-up {k + 1:3d}/{n_iters}: action mse {loss_last:.5f} "
                f"(own actions in {own_share:.0%} of the worlds)",
                flush=True,
            )
    return steps


def _write_speed(out: Path, args, env_steps: int, wall_s: float, stopped: bool) -> None:
    """speed.json: how fast this session trained, and on what machine (unite/speed, Training speed page).
    Training throughput only (rollouts + PPO updates); export and the 10-corner eval are not counted."""
    import datetime as _dt

    import machine_info

    now = _dt.datetime.now(_dt.timezone.utc)
    rec = {
        "speed_version": 1,
        "run_id": out.name,
        "started": (now - _dt.timedelta(seconds=wall_s)).isoformat(timespec="seconds"),
        "finished": now.isoformat(timespec="seconds"),
        "stopped": stopped,
        "trainer": "unite_train.py",
        "creature": args.creature,
        "skill": args.skill,
        "backend": dict(getattr(args, "backend_info", None) or {"name": getattr(args, "backend", "cpu")}),
        "num_envs": args.num_envs,
        "env_steps": int(env_steps),
        "wall_s": round(wall_s, 1),
        "steps_per_s": round(env_steps / max(1e-6, wall_s), 1),
        "machine": machine_info.describe(),
    }
    (out / "speed.json").write_text(json.dumps(rec, indent=2) + "\n", encoding="utf-8")


def _select_device(args, torch) -> tuple[str, object]:
    """Choose compute backend ('cpu' or 'warp') and matching torch device."""
    backend = getattr(args, "backend", "cpu") or "cpu"
    if backend == "warp":
        if not torch.cuda.is_available():
            raise SystemExit("--backend warp needs the CUDA build of torch and an NVIDIA GPU (see unite_warp_env.py)")
        return backend, torch.device("cuda")  # the env lives on the GPU: the policy and the update go there too
    return backend, torch.device("cuda" if (torch.cuda.is_available() and not args.cpu) else "cpu")


def _inspect_checkpoint_flags(args, n_obs: int, n_act: int, device, torch):
    """Validate --export-from/--base-policy/--continue-from/--resume-from and preload metadata.

    Reconstructs CURRY ResidualActor metadata before model creation and state_dict loading.
    """
    base_policy_path = getattr(args, "base_policy", None)
    residual_scale = float(getattr(args, "residual_scale", 1.0) or 1.0)
    residual_meta: dict | None = None
    export_only = getattr(args, "export_from", None) is not None
    if export_only:
        if args.resume_from or getattr(args, "continue_from", None) or base_policy_path:
            raise SystemExit("--export-from cannot be combined with --resume-from, --continue-from, or --base-policy")
        args.continue_from = args.export_from
    if base_policy_path and (args.resume_from or getattr(args, "continue_from", None)):
        raise SystemExit("--base-policy cannot be combined with --resume-from or --continue-from")

    cont_ckpt = None
    resume_ckpt = None
    if getattr(args, "continue_from", None):
        if args.resume_from:
            raise SystemExit("--continue-from and --resume-from are exclusive: continue resumes, resume fine-tunes")
        cont_ckpt = torch.load(str(args.continue_from), map_location=device, weights_only=False)
        if cont_ckpt.get("residual_base"):
            residual_meta = dict(cont_ckpt["residual_base"])
    elif args.resume_from:
        resume_ckpt = torch.load(str(args.resume_from), map_location=device, weights_only=False)
        if resume_ckpt.get("residual_base"):
            residual_meta = dict(resume_ckpt["residual_base"])

    base_ckpt = None
    if base_policy_path:
        base_ckpt = torch.load(str(base_policy_path), map_location=device, weights_only=False)
        bsd = base_ckpt["model"]
        if "actor.0.weight" not in bsd:
            raise SystemExit(
                f"--base-policy {base_policy_path} must be a plain UNITE actor checkpoint (missing actor.0.weight)"
            )
        base_obs_dim = int(bsd["actor.0.weight"].shape[1])
        base_act_dim = int(bsd["log_std"].shape[0])
        if base_act_dim != n_act or not (1 <= base_obs_dim <= n_obs):
            raise SystemExit(
                f"--base-policy ({base_ckpt.get('creature', '?')}) has shape ({base_obs_dim}->{base_act_dim}), "
                f"incompatible with {args.creature}/{args.skill} ({n_obs}->{n_act})"
            )
        residual_meta = {
            "base_obs_dim": base_obs_dim,
            "residual_scale": residual_scale,
            "base_sha256": base_ckpt.get("policy_sha256") or args.parent_sha,
            "base_skill": base_ckpt.get("skill"),
            "base_policy": str(base_policy_path),
        }

    return export_only, cont_ckpt, resume_ckpt, base_ckpt, residual_meta


def _init_curry_base(model, base_ckpt, residual_meta: dict, base_policy_path, n_obs: int, n_act: int, args, torch):
    """Load and freeze the CURRY base actor, inherit log_std, and warm-start the critic."""
    bsd = base_ckpt["model"]
    base_actor_sd = {k[len("actor.") :]: v for k, v in bsd.items() if k.startswith("actor.")}
    model.actor.base.load_state_dict(base_actor_sd)
    for p in model.actor.base.parameters():
        p.requires_grad_(False)
    model.actor.base.eval()
    # Inherit the base brain's exploration noise so rollout perturbations do not saturate torques on step 0.
    if "log_std" in bsd and tuple(bsd["log_std"].shape) == tuple(model.log_std.shape):
        with torch.no_grad():
            model.log_std.copy_(bsd["log_std"].to(model.log_std.device))
    # Warm-start critic from base checkpoint (widening with zero columns if app scene adds extra obs).
    base_obs_dim = int(residual_meta["base_obs_dim"])
    extra_obs = n_obs - base_obs_dim
    csd = {k[len("critic.") :]: v for k, v in bsd.items() if k.startswith("critic.")}
    if csd and "0.weight" in csd:
        cw = csd["0.weight"]
        if extra_obs > 0 and cw.shape[1] == base_obs_dim + N_PRIV:
            csd["0.weight"] = torch.cat(
                [
                    cw[:, :base_obs_dim],
                    torch.zeros(cw.shape[0], extra_obs, dtype=cw.dtype, device=cw.device),
                    cw[:, base_obs_dim:],
                ],
                dim=1,
            )
        if tuple(csd["0.weight"].shape) == tuple(model.critic[0].weight.shape):
            model.critic.load_state_dict(csd)
    parent_sha = residual_meta["base_sha256"]
    print(
        f"[UNITE CURRY] frozen base ({base_obs_dim}->{n_act}) + zero-init residual ({n_obs}->{n_act}, "
        f"scale={residual_meta['residual_scale']:g}) from {base_policy_path} (parent_sha={parent_sha})",
        flush=True,
    )
    return parent_sha


def _load_resume_checkpoint(model, opt, opt_v, resume_ckpt, app_id, n_obs: int, args, device, torch):
    """Warm-start weights (and compatible optimisers) from --resume-from."""
    ckpt = (
        resume_ckpt
        if resume_ckpt is not None
        else torch.load(str(args.resume_from), map_location=device, weights_only=False)
    )
    sd = ckpt["model"]
    widened = False
    is_res_ckpt = bool(ckpt.get("residual_base"))
    actor_first_key = "actor.residual.0.weight" if is_res_ckpt else "actor.0.weight"
    actor_first_shape = (
        tuple(model.actor.residual[0].weight.shape) if is_res_ckpt else tuple(model.actor[0].weight.shape)
    )
    if (
        not is_res_ckpt
        and app_id
        and tuple(sd["actor.0.weight"].shape) == (model.actor[0].weight.shape[0], n_obs - A.N_EXTRA)
    ):
        # R53 warm start of an app brain from a brain of the same creature without the app inputs (e.g. the R1
        # stand brain): the app's input columns start at zero in the actor's and the critic's first layer, so the
        # policy starts out exactly as that brain and learns to use the object; the optimisers start fresh.
        base = n_obs - A.N_EXTRA
        sd = dict(sd)
        for k in ("actor.0.weight", "critic.0.weight"):
            w = sd[k]
            sd[k] = torch.cat(
                [w[:, :base], torch.zeros(w.shape[0], A.N_EXTRA, dtype=w.dtype, device=w.device), w[:, base:]], 1
            )
        widened = True
        print(f"[UNITE R53] warm start from a {base}-input brain: +{A.N_EXTRA} app input columns at zero", flush=True)
    if ckpt.get("creature") and ckpt.get("creature") != args.creature:
        raise SystemExit(
            f"--resume-from checkpoint is for {ckpt.get('creature')}, not {args.creature}: "
            "warm starts must stay within the same creature contract"
        )
    if (
        actor_first_key not in sd
        or tuple(sd[actor_first_key].shape) != actor_first_shape
        or tuple(sd["log_std"].shape) != tuple(model.log_std.shape)
    ):
        if ckpt.get("creature") == args.creature:
            print(
                f"[UNITE] --resume-from checkpoint ({args.creature}) has older contract shape "
                f"{tuple(sd.get(actor_first_key, torch.empty(0)).shape)}/{tuple(sd['log_std'].shape)} vs "
                f"current ({actor_first_shape}/{tuple(model.log_std.shape)}); training fresh from scratch.",
                flush=True,
            )
            return float(args.lr), args.parent_sha
        raise SystemExit(
            f"--resume-from checkpoint ({ckpt.get('creature', '?')}) has incompatible actor shape "
            f"{tuple(sd.get(actor_first_key, torch.empty(0)).shape)}/{tuple(sd['log_std'].shape)} for "
            f"{args.creature} ({actor_first_shape}/{tuple(model.log_std.shape)})"
        )
    if tuple(sd["critic.0.weight"].shape) != tuple(model.critic[0].weight.shape):
        # older checkpoint (critic without the privileged extras): keep its policy, start a fresh critic
        sd = {k: v for k, v in sd.items() if not k.startswith("critic.")}
        print("[UNITE] checkpoint critic has no privileged inputs: policy loaded, critic starts fresh", flush=True)
    model.load_state_dict(sd, strict=False)
    if is_res_ckpt:
        for p in model.actor.base.parameters():
            p.requires_grad_(False)
        model.actor.base.eval()
    lr = float(args.lr)
    # (older checkpoints had one shared optimiser, or a critic of another shape: their optimisers start fresh)
    if not widened and "optimizer_v" in ckpt and not args.reset_optimizer and len(sd) == len(ckpt["model"]):
        opt.load_state_dict(ckpt["optimizer"])
        opt_v.load_state_dict(ckpt["optimizer_v"])
        lr = float(opt.param_groups[0]["lr"])
    parent_sha = ckpt.get("policy_sha256") or args.parent_sha
    print(f"[UNITE] warm-started from {args.resume_from} (parent_sha={parent_sha})", flush=True)
    return lr, parent_sha


def _load_continue_checkpoint(model, opt, opt_v, cont_ckpt, residual_meta, args, export_only: bool):
    """Restore a stopped run's full training state, schedule, and lineage for --continue-from / --export-from."""
    if cont_ckpt.get("creature") != args.creature or cont_ckpt.get("skill") != args.skill:
        raise SystemExit(
            f"--continue-from is a {cont_ckpt.get('creature')}/{cont_ckpt.get('skill')} checkpoint, "
            f"not {args.creature}/{args.skill}"
        )
    model.load_state_dict(cont_ckpt["model"])
    if residual_meta is not None:
        for p in model.actor.base.parameters():
            p.requires_grad_(False)
        model.actor.base.eval()
    opt.load_state_dict(cont_ckpt["optimizer"])
    opt_v.load_state_dict(cont_ckpt["optimizer_v"])
    lr = float(cont_ckpt.get("lr", opt.param_groups[0]["lr"]))
    start_iter = int(cont_ckpt["iter"])
    carried_steps = int(cont_ckpt["env_steps"])
    schedule_iters = int(cont_ckpt["iters"])
    # The rollout shape and seed are part of the schedule: the run's own values win over this command line.
    args.num_envs = int(cont_ckpt.get("num_envs", args.num_envs))
    args.steps = int(cont_ckpt.get("steps_per_env", args.steps))
    args.seed = int(cont_ckpt.get("seed", args.seed))
    parent_sha = cont_ckpt.get("parent_sha256")
    verb = "exporting" if export_only else "continuing"
    print(
        f"[UNITE] {verb} {args.continue_from}: iter {start_iter}/{schedule_iters}, {carried_steps} env steps so far",
        flush=True,
    )
    return lr, start_iter, carried_steps, schedule_iters, parent_sha


def _build_env_pool(args, c: dict, backend: str):
    """Instantiate the GPU Warp env pool or CPU multiprocessing env pool and record backend metadata on `args`."""
    if backend == "warp":
        import unite_warp_env as W

        # the GPU env is RealEarthEnv batched: it must use this trainer's constants, not a copy that drifted
        assert (
            W.N_PRIV,
            W.FACTOR_ON_PROB,
            W.FACTOR_MIN_STRENGTH,
            W.FACTOR_CORNER_PROB,
            W.EPISODE_S,
            W.TASK_WEIGHTS,
            W.HARDEN_PUSH_SCALE_MAX,
            W.HARDEN_PUSH_PROB_MAX,
            W.HARDEN_SLOPE_PROB_MAX,
            W.HARDEN_FACTOR_PROB_MAX,
            W.HARDEN_INTERVAL_LO_MIN,
            W.HARDEN_INTERVAL_HI_MIN,
            W.HARDEN_ANG_PUSH_MAX,
            W.HARDEN_RESET_TILT_MAX,
        ) == (
            N_PRIV,
            FACTOR_ON_PROB,
            FACTOR_MIN_STRENGTH,
            FACTOR_CORNER_PROB,
            RealEarthEnv.episode_s,
            TASK_WEIGHTS,
            HARDEN_PUSH_SCALE_MAX,
            HARDEN_PUSH_PROB_MAX,
            HARDEN_SLOPE_PROB_MAX,
            HARDEN_FACTOR_PROB_MAX,
            HARDEN_INTERVAL_LO_MIN,
            HARDEN_INTERVAL_HI_MIN,
            HARDEN_ANG_PUSH_MAX,
            HARDEN_RESET_TILT_MAX,
        )
        if args.skill == "hold_centre":
            raise SystemExit("hold_centre's centre-hold term is CPU only for now: use --backend cpu")
        # postures (R49): the same unite_posture code on both backends; the per-episode draws must agree too
        assert W.P is P
        assert (W.TORQUE_SOFT_FRAC, W.STOP_MARGIN_RAD) == (TORQUE_SOFT_FRAC, STOP_MARGIN_RAD)
        assert (
            W.R1_SHAPING_WEIGHTS,
            W.FOOT_CONTACT_Z_M,
            W.AIR_TIME_MIN_S,
            W.AIR_TIME_CAP_S,
            W.SHAPING_CMD_THRESH,
        ) == (
            R1_SHAPING_WEIGHTS,
            FOOT_CONTACT_Z_M,
            AIR_TIME_MIN_S,
            AIR_TIME_CAP_S,
            SHAPING_CMD_THRESH,
        )
        task_reward_torch = _load_task_reward_torch(args.task_reward) if args.task_reward else None
        pool = W.WarpEnvPool(
            args.creature,
            args.skill,
            args.seed,
            args.num_envs,
            task_reward=args.task_reward,
            nconmax=args.warp_nconmax,
            njmax=args.warp_njmax,
            task_reward_fn=task_reward_torch,
            r1_shaping=bool(getattr(args, "r1_shaping", False)),
        )
        pool.push_on_prob = _push_on_prob(args)
        pool.push_back_frac = _push_back_frac(args)
        pool.slope_on_prob = _slope_on_prob(args)
        pool.start_in_cycle = START_IN_CYCLE if pool.posture == "gantry" else 0.0
        args.start_in_cycle = pool.start_in_cycle
        args.backend_info = pool.info()
        print(
            f"[UNITE] backend warp: {args.num_envs} worlds on {args.backend_info['gpu']} "
            f"(MuJoCo Warp {args.backend_info['mujoco_warp']})",
            flush=True,
        )
        return pool

    workers = (os.cpu_count() or 1) if args.workers <= 0 else args.workers
    pool = _EnvPool(
        args.creature,
        args.skill,
        args.seed,
        args.num_envs,
        args.task_reward,
        workers,
        push_on_prob=_push_on_prob(args),
        push_back_frac=_push_back_frac(args),
        slope_on_prob=_slope_on_prob(args),
        r1_shaping=bool(getattr(args, "r1_shaping", False)),
    )
    args.backend_info = {"name": "cpu", "mujoco": c["physics"]["mujoco"], "workers": pool.workers}
    if pool.workers > 1:
        print(f"[UNITE] {args.num_envs} envs on {pool.workers} worker processes", flush=True)
    return pool


def _maybe_run_reference_warmup(
    args, model, opt, pool, use_gpu_rollout: bool, steps_per_env: int, n_obs: int, start_iter: int, lr: float, device
) -> tuple[int, int, float]:
    """Run optional posture reference motion warm-up on a fresh warp run.

    Returns (extra_env_steps, critic_only_until, adjusted_lr).
    """
    warmup_iters = int(getattr(args, "reference_warmup", 0) or 0)
    args.reference_warmup_done = 0
    if warmup_iters <= 0 or args.smoke:
        return 0, 0, lr
    if args.resume_from or getattr(args, "continue_from", None):
        print("[UNITE] --reference-warmup skipped: this run starts from a checkpoint", flush=True)
        return 0, 0, lr
    if not (use_gpu_rollout and getattr(pool, "posture_on", False)):
        raise SystemExit("--reference-warmup needs a posture skill (postures.json) on --backend warp")
    w_steps = _reference_warmup(model, pool, warmup_iters, steps_per_env, n_obs, device)
    args.reference_warmup_done = warmup_iters
    # The critic knows nothing yet: its first advantages are noise, and one PPO step at the starting lr undid
    # the fit (r1_head_look_v2: KL 2.7 in iteration 1, tracking reward 1.51 -> 0.87). So the critic alone
    # trains for the first iterations, and the policy then starts from a small lr.
    critic_only_until = start_iter + REFERENCE_CRITIC_ITERS
    lr = min(lr, 1e-4)
    for g in opt.param_groups:
        g["lr"] = lr
    print(f"[UNITE] reference warm-up: {warmup_iters} iterations, {w_steps} env steps", flush=True)
    return w_steps, critic_only_until, lr


def _graph_export_cfg_from_args(args) -> dict:
    return {
        "obs_norm": str(getattr(args, "obs_norm", "none") or "none"),
        "obs_clip": None if getattr(args, "obs_clip", None) is None else abs(float(args.obs_clip)),
        "action_clip_in_graph": bool(getattr(args, "action_clip_in_graph", False)),
        "bake_action_scale": bool(getattr(args, "bake_action_scale", False)),
    }


def _apply_graph_export_cfg(args, cfg: dict | None) -> None:
    if not isinstance(cfg, dict):
        return
    args.obs_norm = str(cfg.get("obs_norm") or "none")
    args.obs_clip = None if cfg.get("obs_clip") is None else abs(float(cfg["obs_clip"]))
    args.action_clip_in_graph = bool(cfg.get("action_clip_in_graph", False))
    args.bake_action_scale = bool(cfg.get("bake_action_scale", False))


def _save_training_checkpoint(
    out: Path,
    model,
    opt,
    opt_v,
    *,
    args,
    it_done: int,
    iters: int,
    total_env_steps: int,
    carried_steps: int,
    steps_per_env: int,
    lr: float,
    parent_sha,
    last_stage: str,
    residual_meta: dict | None,
    t0: float,
    torch,
    harden_after: int = 0,
    harden_level: float = 0.0,
    max_harden_level: float = 0.0,
) -> Path:
    """Write checkpoint.pt atomically via a temp file so a kill mid-write preserves the previous checkpoint."""
    path = out / "checkpoint.pt"
    tmp_path = out / "checkpoint.pt.tmp"
    payload = {
        "model": model.state_dict(),
        "optimizer": opt.state_dict(),
        "optimizer_v": opt_v.state_dict(),
        "creature": args.creature,
        "skill": args.skill,
        "app": args.app,
        "seed": args.seed,
        "iter": it_done,
        "iters": iters,
        "env_steps": total_env_steps,
        "lr": lr,
        "parent_sha256": parent_sha,
        "curriculum_stage": last_stage,
        "harden": bool(harden_after > 0),
        "harden_after": int(harden_after),
        "harden_level": float(harden_level),
        "max_harden_level": float(max_harden_level),
        "num_envs": args.num_envs,
        "steps_per_env": steps_per_env,
        "graph_export_cfg": _graph_export_cfg_from_args(args),
        "backend": {
            **args.backend_info,
            "steps_per_s": round((total_env_steps - carried_steps) / max(1e-6, time.time() - t0), 1),
        },
    }
    if residual_meta is not None:
        payload["residual_base"] = residual_meta
    torch.save(payload, str(tmp_path))
    os.replace(tmp_path, path)
    return path


def _resolve_harden_after(args, iters: int, gpu: bool) -> int:
    """Return the iteration after which adaptive push/shove hardening begins, or 0 when disabled."""
    if not getattr(args, "harden", False):
        return 0
    if P.posture_of(args.skill) != P.STANDING:
        return 0
    after = int(getattr(args, "harden_after", 0) or 0)
    if after <= 0:
        after = min(iters // 2, 1200 if gpu else 3910)
    return after if 0 < after < iters else 0


def _resolve_curriculum_stage(
    args,
    it: int,
    iters: int,
    harden_after: int = 0,
    *,
    last_ep_s: float | None = None,
    mastery_unlocked: bool = False,
) -> tuple[str, float]:
    """Return (stage_name, dr_scale) for iteration `it` of `iters`.

    Mastery-gated progression: avoids dumping `full_earth` pushes/slopes onto a scratch policy that
    cannot yet stay upright (`last_ep_s < 4.0s`), while still unlocking past 70% of long runs so
    release runs always reach the full envelope.
    """
    if harden_after > 0 and it > harden_after:
        return "harden", 1.0
    denom = harden_after if harden_after > 0 else iters
    start_stage = getattr(args, "start_stage", "nominal") or "nominal"
    if getattr(args, "curriculum", "staged") == "full" or start_stage == "full_earth":
        return "full_earth", 1.0  # a fine-tune / resumed chunk: the whole envelope from iter 1
    frac = it / max(1, denom)
    if start_stage == "mild_dr":
        stage, scale = _stage_for_progress(0.45 + 0.55 * frac)
    else:
        stage, scale = _stage_for_progress(frac)
    if stage == "full_earth" and not mastery_unlocked:
        has_mastery = last_ep_s is None or last_ep_s >= 4.0
        long_run_override = iters >= 80 and frac >= 0.70
        if not has_mastery and not long_run_override:
            return "mild_dr", min(scale, 0.35)
    return stage, scale


def _alloc_gpu_rollout_buffers(steps_per_env: int, num_envs: int, n_obs: int, n_act: int, device, torch) -> dict:
    """Pre-allocate GPU tensors for zero-copy rollouts and GAE."""
    return {
        "obs": torch.empty((steps_per_env, num_envs, n_obs + N_PRIV), dtype=torch.float32, device=device),
        "act": torch.empty((steps_per_env, num_envs, n_act), dtype=torch.float32, device=device),
        "logp": torch.empty((steps_per_env, num_envs), dtype=torch.float32, device=device),
        "rew": torch.empty((steps_per_env, num_envs), dtype=torch.float32, device=device),
        "done": torch.empty((steps_per_env, num_envs), dtype=torch.float32, device=device),
        "val": torch.empty((steps_per_env, num_envs), dtype=torch.float32, device=device),
        "mu": torch.empty((steps_per_env, num_envs, n_act), dtype=torch.float32, device=device),
        "adv": torch.empty((steps_per_env, num_envs), dtype=torch.float32, device=device),
    }


def _collect_gpu_rollout(
    pool,
    model,
    obs_t_cur,
    g_buf: dict,
    dr_scale: float,
    steps_per_env: int,
    num_envs: int,
    n_obs: int,
    n_act: int,
    core_terms: list[str],
    device,
    torch,
):
    """Collect one zero-copy GPU-resident rollout and compute GAE on device."""
    g_obs, g_act, g_logp = g_buf["obs"], g_buf["act"], g_buf["logp"]
    g_rew, g_done, g_val = g_buf["rew"], g_buf["done"], g_buf["val"]
    g_mu, g_adv = g_buf["mu"], g_buf["adv"]

    term_sums = {k: 0.0 for k in core_terms}
    ep_rets_done: list[float] = []
    ep_lens_done: list[float] = []
    falls_acc = torch.zeros((), dtype=torch.int64, device=device)
    term_acc = None
    term_names_gpu: list[str] = []
    done_rets_gpu: list = []
    done_lens_gpu: list = []
    steps_added = 0

    for step_i in range(steps_per_env):
        with torch.no_grad():
            a, logp, val, mu = model.act(obs_t_cur)
        next_obs, rews_t, dones_t, truncs_t, n_falls_t, t_names, t_sums, dr_t, dl_t = pool.step_tensor(a, dr_scale)
        falls_acc += n_falls_t
        if term_acc is None:
            term_acc = t_sums.clone()
            term_names_gpu = t_names
        else:
            term_acc += t_sums
        if dr_t.numel() > 0:
            done_rets_gpu.append(dr_t)
            done_lens_gpu.append(dl_t)
        g_obs[step_i].copy_(obs_t_cur)
        g_act[step_i].copy_(a)
        g_logp[step_i].copy_(logp)
        g_rew[step_i].copy_(rews_t + GAMMA * val * truncs_t)
        g_done[step_i].copy_(torch.maximum(dones_t, truncs_t))
        g_val[step_i].copy_(val)
        g_mu[step_i].copy_(mu)
        obs_t_cur = next_obs
        steps_added += num_envs

    pool.check()  # MuJoCo Warp drops contacts/constraints that do not fit: stop rather than train on it
    falls = int(falls_acc.item())
    if term_acc is not None:
        for k, v in zip(term_names_gpu, term_acc.cpu().tolist(), strict=True):
            term_sums[k] = term_sums.get(k, 0.0) + v
    if done_rets_gpu:
        ep_rets_done = torch.cat(done_rets_gpu).cpu().tolist()
        ep_lens_done = torch.cat(done_lens_gpu).cpu().tolist()

    with torch.no_grad():
        last_v = model.value(obs_t_cur)
        gae = torch.zeros(num_envs, dtype=torch.float32, device=device)
        for t in reversed(range(steps_per_env)):
            nv = last_v if t == steps_per_env - 1 else g_val[t + 1]
            mask = 1.0 - g_done[t]
            delta = g_rew[t] + GAMMA * nv * mask - g_val[t]
            gae = delta + GAMMA * LAM * mask * gae
            g_adv[t] = gae
        g_ret = g_adv + g_val
    f_obs = g_obs.reshape(-1, n_obs + N_PRIV)
    f_act = g_act.reshape(-1, n_act)
    f_mu = g_mu.reshape(-1, n_act)
    f_logp = g_logp.reshape(-1)
    f_adv = g_adv.reshape(-1)
    f_adv = (f_adv - f_adv.mean()) / (f_adv.std() + 1e-8)
    f_ret = g_ret.reshape(-1)
    mean_step_rew = float(g_rew.mean().item())
    return (
        obs_t_cur,
        (f_obs, f_act, f_mu, f_logp, f_adv, f_ret),
        (term_sums, ep_rets_done, ep_lens_done, falls, mean_step_rew, steps_added),
    )


def _collect_cpu_rollout(
    pool,
    model,
    obs_buf: np.ndarray,
    dr_scale: float,
    steps_per_env: int,
    num_envs: int,
    n_obs: int,
    n_act: int,
    core_terms: list[str],
    device,
    torch,
):
    """Collect one rollout from the CPU env pool and compute GAE."""
    term_sums = {k: 0.0 for k in core_terms}
    ep_rets_done: list[float] = []
    ep_lens_done: list[float] = []
    falls = 0
    steps_added = 0
    b_obs, b_act, b_logp, b_rew, b_done, b_val, b_mu = [], [], [], [], [], [], []
    for _ in range(steps_per_env):
        ot = torch.as_tensor(obs_buf, dtype=torch.float32, device=device)
        with torch.no_grad():
            a, logp, val, mu = model.act(ot)
        a_np = a.cpu().numpy()
        val_np = val.cpu().numpy()
        next_obs, rews, dones, n_falls, step_terms, done_rets, done_lens, truncs = pool.step(a_np, dr_scale)
        next_obs = next_obs.astype(obs_buf.dtype, copy=False)
        falls += n_falls
        for k, v in step_terms.items():
            term_sums[k] = term_sums.get(k, 0.0) + v
        ep_rets_done.extend(done_rets)
        ep_lens_done.extend(done_lens)

        b_obs.append(obs_buf.copy())
        b_act.append(a_np)
        b_logp.append(logp.cpu().numpy())
        # A timeout is truncation, not failure (R36): bootstrap through it with V(s_t) and cut the GAE chain
        # there (the env has already been reset, so b_val[t + 1] belongs to the next episode).
        b_rew.append(rews + GAMMA * val_np * truncs)
        b_done.append(np.maximum(dones, truncs))
        b_val.append(val_np)
        b_mu.append(mu.cpu().numpy())
        obs_buf = next_obs
        steps_added += num_envs

    with torch.no_grad():
        obs_t = torch.as_tensor(obs_buf, dtype=torch.float32, device=device)
        last_v = model.value(obs_t).cpu().numpy()
    t_len = len(b_rew)
    adv = np.zeros((t_len, num_envs), dtype=np.float32)
    gae = np.zeros(num_envs, dtype=np.float32)
    for t in reversed(range(t_len)):
        nv = last_v if t == t_len - 1 else b_val[t + 1]
        mask = 1.0 - b_done[t]
        delta = b_rew[t] + GAMMA * nv * mask - b_val[t]
        gae = delta + GAMMA * LAM * mask * gae
        adv[t] = gae
    ret = adv + np.stack(b_val)

    def _flat(x, *shape):
        return torch.as_tensor(np.stack(x).reshape(-1, *shape), dtype=torch.float32, device=device)

    f_obs, f_act, f_mu = _flat(b_obs, n_obs + N_PRIV), _flat(b_act, n_act), _flat(b_mu, n_act)
    f_logp = _flat(b_logp)
    f_adv = torch.as_tensor(adv.reshape(-1), dtype=torch.float32, device=device)
    f_adv = (f_adv - f_adv.mean()) / (f_adv.std() + 1e-8)
    f_ret = torch.as_tensor(ret.reshape(-1), dtype=torch.float32, device=device)
    mean_step_rew = float(np.mean(b_rew))
    return (
        obs_buf,
        (f_obs, f_act, f_mu, f_logp, f_adv, f_ret),
        (term_sums, ep_rets_done, ep_lens_done, falls, mean_step_rew, steps_added),
    )


def _ppo_update(
    model,
    opt,
    opt_v,
    batch,
    actor_params,
    critic_params,
    *,
    args,
    lr: float,
    critic_only: bool,
    min_log_std: float,
    max_log_std: float,
    device,
    torch,
) -> tuple[float, float, float, int]:
    """Run minibatch PPO epochs with KL-gated actor updates and adaptive learning rate.

    Returns (updated_lr, last_kl, loss_v_sum, num_updates).
    """
    f_obs, f_act, f_mu, f_logp, f_adv, f_ret = batch
    f_sig = model.log_std.detach().exp().expand_as(f_mu)  # the rollout policy's std (unchanged since)

    n_b = f_obs.shape[0]
    mb = max(1, n_b // max(1, args.minibatches))
    loss_v_acc = torch.zeros((), dtype=torch.float32, device=device)
    ent_acc = torch.zeros((), dtype=torch.float32, device=device)
    n_upd = 0
    kl = 0.0
    policy_on = not critic_only
    for _ in range(args.epochs):
        perm = torch.randperm(n_b, device=device)
        for k in range(max(1, args.minibatches)):
            idx = perm[k * mb : (k + 1) * mb]
            nlp, ent, val, mean, std = model.evaluate(f_obs[idx], f_act[idx])
            if args.desired_kl > 0:
                with torch.no_grad():
                    s0 = f_sig[idx]
                    kl_t = torch.log(std / s0) + (s0**2 + (f_mu[idx] - mean) ** 2) / (2 * std**2) - 0.5
                    kl = float(kl_t.sum(-1).mean().item())
                if kl > 2.0 * args.desired_kl:
                    policy_on = False
            l_v = ((val - f_ret[idx]) ** 2).mean()
            loss = VALUE_COEF * l_v
            if policy_on:
                ratio = (nlp - f_logp[idx]).exp()
                a_mb = f_adv[idx]
                l_pi = -torch.min(ratio * a_mb, torch.clamp(ratio, 1.0 - CLIP, 1.0 + CLIP) * a_mb).mean()
                loss = loss + l_pi - args.entropy_coef * ent.mean()
            opt.zero_grad(set_to_none=True)
            opt_v.zero_grad(set_to_none=True)
            loss.backward()
            # Clip actor and critic separately: returns are O(100), so a shared norm would let the value
            # gradient shrink every policy step to almost nothing.
            torch.nn.utils.clip_grad_norm_(actor_params, 1.0)
            torch.nn.utils.clip_grad_norm_(critic_params, 1.0)
            if policy_on:
                opt.step()
                with torch.no_grad():
                    model.log_std.clamp_(min=min_log_std, max=max_log_std)
            opt_v.step()
            loss_v_acc += l_v.detach()
            ent_acc += ent.detach().mean()
            n_upd += 1
    loss_v_sum = float(loss_v_acc.item())
    if args.desired_kl > 0 and not critic_only:
        if kl > 2.0 * args.desired_kl:
            lr = max(1e-5, lr / 1.5)
        elif kl < 0.5 * args.desired_kl:
            lr = min(1e-2, lr * 1.5)
        for g in opt.param_groups:
            g["lr"] = lr
    return lr, kl, loss_v_sum, n_upd


def _build_train_log_row(
    it: int,
    total_env_steps: int,
    wall_s: float,
    ep_now: tuple[float, float],
    falls: int,
    denom: int,
    control_dt: float,
    term_sums: dict[str, float],
    lr: float,
    kl: float,
    loss_v_sum: float,
    n_upd: int,
    model,
) -> dict:
    """Build one CSV row for train_log.csv with identical column ordering and rounding."""
    sim_min = max(1e-6, denom * control_dt / 60.0)
    row = {
        "iter": it,
        "env_steps": total_env_steps,
        "wall_s": round(wall_s, 2),
        "mean_return": round(ep_now[0], 4),
        "mean_ep_len_s": round(ep_now[1], 3),
        "fall_rate": round(falls / sim_min, 4),
    }
    for k, v in term_sums.items():
        row[f"r_{k}"] = round(v / denom, 5)
    row["lr"] = round(lr, 7)
    row["kl"] = round(kl, 5)
    row["loss_v"] = round(loss_v_sum / max(1, n_upd), 4)
    row["action_std"] = round(float(model.log_std.detach().exp().mean()), 4)
    return row


def _check_early_stop(
    row: dict, total_env_steps: int, early_hist_ret: deque[float], early_hist_fall: deque[float]
) -> str | None:
    """Return an early-stop reason on non-finite collapse or stable post-R41 (10M-step) plateau."""
    early_hist_ret.append(float(row["mean_return"]))
    early_hist_fall.append(float(row["fall_rate"]))
    if not math.isfinite(row["mean_return"]) or not math.isfinite(row["loss_v"]):
        return "early-stop: non-finite loss/return"
    if (
        total_env_steps >= 10_000_000
        and len(early_hist_fall) == early_hist_fall.maxlen
        and max(early_hist_fall) <= 1.0
        and abs(early_hist_ret[-1] - early_hist_ret[0]) <= max(0.5, abs(early_hist_ret[0]) * 0.02)
    ):
        return "early-stop: converged past R41 10M steps"
    return None


def _write_stopped_summary(out: Path, args, stop_why: str, stopped_at: int, iters: int, total_env_steps: int) -> None:
    """Write stopped.json and print the resume command."""
    stopped = {
        "stopped": True,
        "why": stop_why,
        "iter": stopped_at,
        "iters": iters,
        "env_steps": total_env_steps,
        "creature": args.creature,
        "skill": args.skill,
        "checkpoint": "checkpoint.pt",
        "continue": f"--continue-from {out / 'checkpoint.pt'}",
    }
    (out / "stopped.json").write_text(json.dumps(stopped, indent=2) + "\n", encoding="utf-8")
    print(
        f"STOPPED ({stop_why}) at iter {stopped_at}/{iters}, {total_env_steps} env steps: "
        f"{out / 'checkpoint.pt'} (continue with --continue-from)",
        flush=True,
    )


def train(args) -> int:
    import torch

    out = Path(args.out).resolve()
    out.mkdir(parents=True, exist_ok=True)

    c = json.loads((L.CREATURES / args.creature / "contract.json").read_text(encoding="utf-8"))
    env_def = T.load_envelope()
    n_obs = int(c["observation"]["n_obs"])
    n_act = int(c["action"]["n_action"])
    app_id = E.app_scene_of(args.skill)
    if app_id:  # R53 app brain: the contract's inputs + the app scene's extra block; never portable
        n_obs += A.N_EXTRA
        args.app = A.load(app_id)["app"]
        print(
            f"[UNITE R53] app scene {app_id} for {args.app}: {n_obs - A.N_EXTRA} + {A.N_EXTRA} inputs "
            f"(an app brain, never portable)",
            flush=True,
        )

    # R24 mandatory conformance line
    print(
        f"[UNITE R24] UNITE {L.CONTRACT_VERSION_LABEL} training creature={args.creature} skill={args.skill} "
        f"contract=creatures/{args.creature}/contract.json "
        f"interface_sha256={c['hashes']['interface_sha256']} "
        f"envelope=v{env_def['envelope_version']}",
        flush=True,
    )

    backend, device = _select_device(args, torch)
    torch.manual_seed(args.seed)
    # The nets are small: a few threads are fastest, and more only fight the env workers for the cores. The count
    # does not depend on --workers, so the policy stays the same for any worker count.
    torch.set_num_threads(max(1, args.torch_threads))

    base_policy_path = getattr(args, "base_policy", None)
    export_only, cont_ckpt, resume_ckpt, base_ckpt, residual_meta = _inspect_checkpoint_flags(
        args, n_obs, n_act, device, torch
    )
    if cont_ckpt is not None and isinstance(cont_ckpt.get("graph_export_cfg"), dict):
        _apply_graph_export_cfg(args, cont_ckpt["graph_export_cfg"])
    elif resume_ckpt is not None and isinstance(resume_ckpt.get("graph_export_cfg"), dict):
        if str(getattr(args, "obs_norm", "none") or "none") == "none" and getattr(args, "obs_clip", None) is None:
            _apply_graph_export_cfg(args, resume_ckpt["graph_export_cfg"])

    gcfg = _graph_export_cfg_from_args(args)
    model = _make_mlp(
        n_obs,
        n_act,
        init_std=args.init_std,
        residual_base_dim=(int(residual_meta["base_obs_dim"]) if residual_meta else None),
        residual_scale=(float(residual_meta["residual_scale"]) if residual_meta else 1.0),
        obs_norm=gcfg["obs_norm"],
        obs_clip=gcfg["obs_clip"],
    ).to(device)
    # Policy (trainable actor weights + log_std) and critic get separate optimisers: the policy lr adapts to the KL
    # target, the critic keeps a fixed one. For CURRY residual mode, model.actor.base stays strictly frozen.
    trainable_actor_only = [p for p in model.actor.parameters() if p.requires_grad]
    opt = torch.optim.Adam(trainable_actor_only + [model.log_std], lr=args.lr)
    opt_v = torch.optim.Adam(model.critic.parameters(), lr=args.critic_lr)
    lr = float(args.lr)
    parent_sha = None

    if base_ckpt is not None and residual_meta is not None:
        parent_sha = _init_curry_base(model, base_ckpt, residual_meta, base_policy_path, n_obs, n_act, args, torch)

    if args.resume_from:
        lr, parent_sha = _load_resume_checkpoint(model, opt, opt_v, resume_ckpt, app_id, n_obs, args, device, torch)

    peft_rank = int(getattr(args, "peft_rank", 0) or 0)
    if peft_rank > 0:
        import peft_adapters as PEFT  # noqa: PLC0415

        peft_alpha = float(getattr(args, "peft_alpha", 16.0) or 16.0)
        p_stats = PEFT.inject_peft_adapters(model.actor, rank=peft_rank, alpha=peft_alpha)
        model.to(device)
        trainable_actor_only = [p for p in model.actor.parameters() if p.requires_grad]
        opt = torch.optim.Adam(trainable_actor_only + [model.log_std], lr=lr)
        print(
            f"[UNITE #8 PEFT] LoRA adapters injected: rank={peft_rank} alpha={peft_alpha} "
            f"layers={p_stats['wrapped_layers']} trainable={p_stats['trainable_params']}/{p_stats['total_params']}",
            flush=True,
        )

    amp_disc = None
    amp_expert = None
    amp_auto_synth = False
    amp_is_loco = False
    amp_mod = None
    amp_raw = getattr(args, "amp_motions", None)
    amp_spec = str(amp_raw).strip() if amp_raw is not None else ""
    if amp_spec:
        import amp_style as AMP  # noqa: PLC0415

        amp_mod = AMP
        amp_is_loco = AMP.is_locomotion_skill(args.skill)
        resolved_amp: Path | None = None
        if amp_spec.lower() == "auto":
            motions_dir = Path(__file__).resolve().parents[1] / "motions"
            for cand in (
                motions_dir / f"{args.creature}_{args.skill}.npz",
                motions_dir / f"{args.creature}_{args.skill}.pt",
                motions_dir / f"{args.skill}.npz",
                motions_dir / f"{args.skill}.pt",
            ):
                if cand.is_file():
                    resolved_amp = cand
                    break
            amp_auto_synth = resolved_amp is None
        else:
            resolved_amp = Path(amp_spec)

        amp_disc = AMP.AmpDiscriminator(n_obs, grad_penalty=float(getattr(args, "amp_gp", 5.0) or 5.0)).to(device)
        if resolved_amp is not None:
            amp_expert = AMP.load_amp_transitions(resolved_amp, n_obs, device)
            print(
                f"[UNITE #9 AMP] loaded {amp_expert.shape[0]} reference transitions from {resolved_amp} "
                f"(weight={float(getattr(args, 'amp_weight', 0.2) or 0.2):.2f})",
                flush=True,
            )
        else:
            bank_kind = "cyclic locomotion gait" if amp_is_loco else "nominal stance"
            print(
                f"[UNITE #9 AMP] auto mode: no clip in unite/motions/ for {args.creature}_{args.skill}; "
                f"synthesizing {bank_kind} transition bank",
                flush=True,
            )

    wm_model = None
    wm_replay = None
    if str(getattr(args, "algo", "ppo") or "ppo") == "supermimic":
        import supermimic_wm as WM  # noqa: PLC0415

        wm_cap = min(131072, max(4096, int(args.num_envs) * int(args.steps) * 4))
        wm_replay = WM.TransitionReplay(wm_cap, n_obs, n_act, device)
        wm_model = WM.DifferentiableWorldModel(n_obs, n_act).to(device)
        print(
            f"[UNITE #7 SuperMimic] differentiable world model enabled "
            f"(replay={wm_cap}, horizon={int(getattr(args, 'wm_horizon', 4) or 4)})",
            flush=True,
        )

    start_iter, carried_steps, schedule_iters = 0, 0, None
    if cont_ckpt is not None:
        lr, start_iter, carried_steps, schedule_iters, parent_sha = _load_continue_checkpoint(
            model, opt, opt_v, cont_ckpt, residual_meta, args, export_only
        )

    args.residual_meta = residual_meta

    if export_only:
        last_stage = cont_ckpt.get("curriculum_stage") or "nominal"
        args.backend_info = cont_ckpt.get("backend") or {"name": "cpu"}
        args.harden_after_resolved = int(cont_ckpt.get("harden_after", 0) or 0)
        args.harden_max_level = float(cont_ckpt.get("max_harden_level", 0.0) or 0.0)
        return _finish(
            args,
            c,
            env_def,
            model,
            opt,
            opt_v,
            n_obs,
            out,
            device,
            parent_sha,
            last_stage,
            carried_steps,
            start_iter,
            int(args.steps),
            time.time(),
        )

    pool = _build_env_pool(args, c, backend)
    control_dt = float(c["physics"]["control_dt"])

    iters = schedule_iters or (3 if args.smoke else args.iters)
    if start_iter >= iters:
        raise SystemExit(f"--continue-from is already at iter {start_iter} of {iters}: nothing left to train")
    if cont_ckpt is not None and cont_ckpt.get("harden_after"):
        harden_after = int(cont_ckpt["harden_after"])
        if harden_after >= iters:
            harden_after = 0
    else:
        harden_after = _resolve_harden_after(args, iters, backend == "warp")
    harden_level = float(cont_ckpt.get("harden_level", 0.0) or 0.0) if cont_ckpt is not None else 0.0
    max_harden_level = (
        float(cont_ckpt.get("max_harden_level", harden_level) or 0.0) if cont_ckpt is not None else harden_level
    )
    harden_falls: deque[float] = deque(maxlen=5)
    args.harden_after_resolved = harden_after
    args.harden_max_level = max_harden_level
    if harden_after > 0:
        print(
            f"[UNITE] adaptive push hardening enabled: base curriculum iters 1..{harden_after}, "
            f"harden iters {harden_after + 1}..{iters} (level={harden_level:.2f})",
            flush=True,
        )
    steps_per_env = 32 if args.smoke else args.steps
    core_terms = list(env_def["reward"]["core_terms"].keys())

    log_path = out / "train_log.csv"
    t0 = time.time()
    total_env_steps = carried_steps
    last_stage = "nominal"

    # Stop requests: a signal (Ctrl+C, SIGTERM, `timeout -s INT`) or a STOP file in the run folder (what the web app
    # writes on the laptop). Both are honoured after the current iteration, never mid-update.
    stop = {"why": None}
    stop_file = out / "STOP"

    def _request_stop(signum, _frame):
        stop["why"] = f"signal {signal.Signals(signum).name}"

    for sig in (signal.SIGINT, signal.SIGTERM):
        signal.signal(sig, _request_stop)

    ckpt_every = max(1, int(getattr(args, "ckpt_every", 25) or 25))
    stopped_at = None
    use_gpu_rollout = hasattr(pool, "step_tensor") and hasattr(pool, "reset_tensor")
    actor_params = trainable_actor_only + [model.log_std]
    critic_params = list(model.critic.parameters())

    early_stop_on = bool(getattr(args, "early_stop", False))
    early_hist_ret: deque[float] = deque(maxlen=12)
    early_hist_fall: deque[float] = deque(maxlen=12)

    w_steps, critic_only_until, lr = _maybe_run_reference_warmup(
        args, model, opt, pool, use_gpu_rollout, steps_per_env, n_obs, start_iter, lr, device
    )
    total_env_steps += w_steps

    # Worker processes are daemons, so they end with this process even if training raises.
    if use_gpu_rollout:
        obs_t_cur = pool.reset_tensor(0.0)
        g_buf = _alloc_gpu_rollout_buffers(steps_per_env, args.num_envs, n_obs, n_act, device, torch)
        if amp_disc is not None and amp_expert is None and amp_auto_synth and amp_mod is not None:
            amp_expert = amp_mod.synthesize_auto_amp_bank(obs_t_cur, args.skill, n_obs)
    else:
        obs_buf = pool.reset(0.0)
        if amp_disc is not None and amp_expert is None and amp_auto_synth and amp_mod is not None:
            base_np = np.asarray(obs_buf[:, :n_obs], dtype=np.float32)
            base_o = torch.from_numpy(base_np).to(device=device, dtype=torch.float32)
            amp_expert = amp_mod.synthesize_auto_amp_bank(base_o, args.skill, n_obs)

    # Keep policy noise bounded so PPO can never inflate action_std into a high-torque suicide trap.
    min_log_std = math.log(0.05)
    max_log_std = math.log(max(1.0, float(args.init_std)))
    with torch.no_grad():
        model.log_std.clamp_(min=min_log_std, max=max_log_std)

    with open(log_path, "w", newline="", encoding="utf-8") as fh:
        writer = None
        # The last finished episodes' mean (return, length): logged again in an iteration where no episode ended, so
        # the log never dips to a rollout-sized filler (a 15 s episode once read "stays up 1.3 s" on Step 4).
        last_ep = None
        last_print_wall = -1e9
        mastery_unlocked = False
        for it in range(start_iter + 1, iters + 1):
            prev_ep_s = last_ep[1] if last_ep is not None else None
            if prev_ep_s is not None and prev_ep_s >= 4.0:
                mastery_unlocked = True
            stage, dr_scale = _resolve_curriculum_stage(
                args,
                it,
                iters,
                harden_after,
                last_ep_s=prev_ep_s,
                mastery_unlocked=mastery_unlocked,
            )
            last_stage = stage
            pool.set_harden(harden_level if stage == "harden" else 0.0)

            if use_gpu_rollout:
                obs_t_cur, batch, stats = _collect_gpu_rollout(
                    pool,
                    model,
                    obs_t_cur,
                    g_buf,
                    dr_scale,
                    steps_per_env,
                    args.num_envs,
                    n_obs,
                    n_act,
                    core_terms,
                    device,
                    torch,
                )
            else:
                obs_buf, batch, stats = _collect_cpu_rollout(
                    pool,
                    model,
                    obs_buf,
                    dr_scale,
                    steps_per_env,
                    args.num_envs,
                    n_obs,
                    n_act,
                    core_terms,
                    device,
                    torch,
                )
            term_sums, ep_rets_done, ep_lens_done, falls, mean_step_rew, steps_added = stats
            total_env_steps += steps_added

            amp_stats = None
            if amp_disc is not None and amp_expert is not None and steps_per_env >= 2:
                f_obs, f_act, f_mu, f_logp, f_adv, f_ret = batch
                seq_obs = f_obs[:, :n_obs].reshape(steps_per_env, args.num_envs, n_obs)
                s_t = seq_obs[:-1].reshape(-1, n_obs)
                s_next = seq_obs[1:].reshape(-1, n_obs)
                r_amp_mid = amp_disc.style_reward(s_t, s_next).reshape(steps_per_env - 1, args.num_envs)
                r_amp_full = torch.cat([r_amp_mid, r_amp_mid[-1:]], dim=0).reshape(-1)
                w_amp = float(getattr(args, "amp_weight", 0.2) or 0.2)
                if amp_is_loco:
                    ep_ref = prev_ep_s if prev_ep_s is not None else 0.0
                    w_amp *= min(1.0, max(0.20, ep_ref / 4.0))
                f_ret = f_ret + w_amp * r_amp_full
                f_adv = f_adv + w_amp * (r_amp_full - r_amp_full.mean())
                f_adv = (f_adv - f_adv.mean()) / (f_adv.std() + 1e-8)
                batch = (f_obs, f_act, f_mu, f_logp, f_adv, f_ret)
                amp_every = max(1, int(getattr(args, "amp_every", 1) or 1))
                if it == start_iter + 1 or (it % amp_every == 0):
                    amp_stats = amp_disc.update(
                        (s_t, s_next),
                        amp_expert,
                        steps=max(1, int(getattr(args, "amp_steps", 1) or 1)),
                    )
                    amp_stats["amp_rew"] = round(float(r_amp_mid.mean().item()), 4)

            critic_only = it <= critic_only_until  # after a reference warm-up: the critic catches up first
            lr, kl, loss_v_sum, n_upd = _ppo_update(
                model,
                opt,
                opt_v,
                batch,
                actor_params,
                critic_params,
                args=args,
                lr=lr,
                critic_only=critic_only,
                min_log_std=min_log_std,
                max_log_std=max_log_std,
                device=device,
                torch=torch,
            )
            # Update running obs stats after PPO epochs so rollout act() and PPO evaluate() see identical stats.
            model.update_obs_norm(batch[0][:, :n_obs])

            wm_stats = None
            if wm_model is not None and wm_replay is not None and steps_per_env >= 2:
                f_obs_w, f_act_w, _, _, _, f_ret_w = batch
                seq_o = f_obs_w[:, :n_obs].reshape(steps_per_env, args.num_envs, n_obs)
                seq_a = f_act_w.reshape(steps_per_env, args.num_envs, n_act)
                ret_2d = f_ret_w.reshape(steps_per_env, args.num_envs)
                seq_r = ret_2d[:-1] - GAMMA * ret_2d[1:]
                wm_replay.add(
                    seq_o[:-1].reshape(-1, n_obs),
                    seq_a[:-1].reshape(-1, n_act),
                    seq_o[1:].reshape(-1, n_obs),
                    seq_r.reshape(-1),
                )
                wm_stats = wm_model.fit_steps(wm_replay, steps=int(getattr(args, "wm_updates", 4) or 4))
                if not critic_only and it >= 4 and float(wm_stats.get("wm_obs_mse", 1.0)) < 0.08:
                    wm_ramp = min(1.0, (it - 3) / 8.0)
                    start_s = seq_o[0, : min(64, args.num_envs)]
                    imag = wm_model.imagine_actor_step(
                        model.actor,
                        opt,
                        start_s,
                        horizon=int(getattr(args, "wm_horizon", 4) or 4),
                        grad_weight=float(getattr(args, "wm_weight", 0.05) or 0.05) * wm_ramp,
                        max_grad_norm=0.25,
                    )
                    wm_stats.update(imag)

            wall_s = time.time() - t0
            denom = max(1, steps_per_env * args.num_envs)
            if ep_rets_done:
                last_ep = (float(np.mean(ep_rets_done)), float(np.mean(ep_lens_done)))
            # Before the first episode ends there is nothing to repeat: the rollout's own return and length stand in.
            ep_now = last_ep or (mean_step_rew * steps_per_env, steps_per_env * control_dt)
            row = _build_train_log_row(
                it,
                total_env_steps,
                wall_s,
                ep_now,
                falls,
                denom,
                control_dt,
                term_sums,
                lr,
                kl,
                loss_v_sum,
                n_upd,
                model,
            )
            if writer is None:
                writer = csv.DictWriter(fh, fieldnames=list(row.keys()))
                writer.writeheader()
            writer.writerow(row)
            fh.flush()

            if stage == "harden":
                harden_falls.append(float(row["fall_rate"]))
                if len(harden_falls) >= 3:
                    avg_f = sum(harden_falls) / len(harden_falls)
                    if avg_f <= HARDEN_UP_FALL_MAX:
                        harden_level = min(1.0, round(harden_level + HARDEN_STEP_UP, 4))
                    elif avg_f >= HARDEN_DOWN_FALL_MIN:
                        harden_level = max(0.0, round(harden_level - HARDEN_STEP_DOWN, 4))
                max_harden_level = max(max_harden_level, harden_level)
                args.harden_max_level = max_harden_level

            if it == 1 or it == iters or it % max(1, iters // 100) == 0 or (wall_s - last_print_wall) >= 15.0:
                last_print_wall = wall_s
                stage_label = f"harden {harden_level:.2f}" if stage == "harden" else f"{stage:10s}"
                amp_note = (
                    f" amp_rew={amp_stats['amp_rew']:.2f} "
                    f"amp_acc={amp_stats['amp_exp_acc']:.2f}/{amp_stats['amp_pol_acc']:.2f}"
                    if amp_stats is not None
                    else ""
                )
                wm_note = f" wm_mse={wm_stats['wm_obs_mse']:.4f}" if wm_stats is not None else ""
                print(
                    f"  iter {it:4d}/{iters} [{stage_label}] steps={total_env_steps} "
                    f"ret={row['mean_return']:.2f} ep={row['mean_ep_len_s']:.2f}s falls/min={row['fall_rate']:.1f} "
                    f"lr={lr:.1e} std={row['action_std']:.2f} wall={wall_s:.1f}s{amp_note}{wm_note}",
                    flush=True,
                )

            if early_stop_on:
                early_why = _check_early_stop(row, total_env_steps, early_hist_ret, early_hist_fall)
                if early_why is not None:
                    stop["why"] = early_why
            if stop["why"] is None and stop_file.exists():
                stop["why"] = "STOP file"
            if stop["why"] is not None and it < iters:
                _save_training_checkpoint(
                    out,
                    model,
                    opt,
                    opt_v,
                    args=args,
                    it_done=it,
                    iters=iters,
                    total_env_steps=total_env_steps,
                    carried_steps=carried_steps,
                    steps_per_env=steps_per_env,
                    lr=lr,
                    parent_sha=parent_sha,
                    last_stage=last_stage,
                    residual_meta=residual_meta,
                    t0=t0,
                    torch=torch,
                    harden_after=harden_after,
                    harden_level=harden_level,
                    max_harden_level=max_harden_level,
                )
                stopped_at = it
                break
            if it % ckpt_every == 0 or it == iters:
                _save_training_checkpoint(
                    out,
                    model,
                    opt,
                    opt_v,
                    args=args,
                    it_done=it,
                    iters=iters,
                    total_env_steps=total_env_steps,
                    carried_steps=carried_steps,
                    steps_per_env=steps_per_env,
                    lr=lr,
                    parent_sha=parent_sha,
                    last_stage=last_stage,
                    residual_meta=residual_meta,
                    t0=t0,
                    torch=torch,
                    harden_after=harden_after,
                    harden_level=harden_level,
                    max_harden_level=max_harden_level,
                )

    pool.close()
    args.backend_info["steps_per_s"] = round((total_env_steps - carried_steps) / max(1e-6, time.time() - t0), 1)
    _write_speed(out, args, total_env_steps - carried_steps, time.time() - t0, stopped_at is not None)

    if stopped_at is not None:
        _write_stopped_summary(out, args, stop["why"], stopped_at, iters, total_env_steps)
        return 0

    return _finish(
        args,
        c,
        env_def,
        model,
        opt,
        opt_v,
        n_obs,
        out,
        device,
        parent_sha,
        last_stage,
        total_env_steps,
        iters,
        steps_per_env,
        t0,
    )


def _build_training_card(
    *,
    args,
    c: dict,
    env_def: dict,
    tier: str,
    parent_sha,
    ckpt_name: str,
    last_stage: str,
    posture: str,
    app_id,
    warp: bool,
    core_terms: list[str],
    task_terms: dict,
    total_env_steps: int,
    steps_per_env: int,
    iters: int,
    device,
    wall_total: float,
    max_diff: float,
    eval_eps: int,
    eval_res: dict,
    bonus_eval_res: dict | None = None,
) -> dict:
    """Build the R39 training card payload (and optional R50/R53 blocks)."""
    rw = T.reward_weights(env_def)
    harden_after = int(getattr(args, "harden_after_resolved", 0) or 0)
    harden_max_level = float(getattr(args, "harden_max_level", 0.0) or 0.0)
    card = {
        "card_version": 1,
        "unite_version": L.CONTRACT_VERSION_LABEL,  # R46 MAJOR.MINOR of the tools that trained it
        "envelope_version": env_def["envelope_version"],
        "envelope_sha256": T.envelope_sha256(env_def),
        "creature": args.creature,
        "interface_sha256": c["hashes"]["interface_sha256"],
        "morphology_sha256": c["hashes"]["morphology_sha256"],
        "physics_sha256": c["hashes"]["physics_sha256"],
        "skill": {
            "name": args.skill,
            "app": args.app,
            "kind": E.skill_task(args.skill)["kind"],
            "command_ranges": {k: list(E.skill_task(args.skill)[k]) for k in ("vx", "vy", "wz")},
            **_plugin_card(args),
        },
        "tier": tier,
        "lineage": {
            "parent_sha256": parent_sha,
            "checkpoint": ckpt_name,
            "curriculum_stage": last_stage,
        },
        "env": {
            "episode_s": RealEarthEnv.episode_s,
            "termination": P.termination(posture) if posture != P.STANDING else dict(env_def["env"]["termination"]),
            "reset": declared_reset(warp, harden_max_level, posture),
            "command_resample_s": list(env_def["env"]["command_resample_s"]),
            "terrain": TR.describe(float(env_def["randomisation_min"]["terrain_rough_max_m"][1])),
        },
        "randomisation": declared_randomisation(env_def, warp, posture, harden_max_level),
        "obs_noise_std": {k: v for k, v in env_def["obs_noise_min_std"].items() if not k.startswith("_")},
        "reward": {
            "terms": {**{k: float(rw[k]) for k in core_terms}, **task_terms},
        },
        "trainer": {
            "algorithm": "ppo",
            "seed": args.seed,
            "env_steps": total_env_steps,
            "num_envs": args.num_envs,
            "hyperparameters": {
                "lr": args.lr,
                "critic_lr": args.critic_lr,
                "steps_per_env": steps_per_env,
                "iters": iters,
                "epochs": args.epochs,
                "minibatches": args.minibatches,
                "desired_kl": args.desired_kl,
                "init_std": args.init_std,
                "entropy_coef": args.entropy_coef,
                "gamma": GAMMA,
                "lam": LAM,
                "clip": CLIP,
                "curriculum": getattr(args, "curriculum", "staged"),
                "harden": bool(harden_after > 0),
                "harden_after": harden_after,
                "harden_max_level": round(harden_max_level, 3),
                "push_on_prob": _push_on_prob(args),
                "push_back_frac": _push_back_frac(args),
                "slope_on_prob": _slope_on_prob(args),
                "reference_warmup_iters": int(getattr(args, "reference_warmup_done", 0) or 0),
                "start_in_cycle": float(getattr(args, "start_in_cycle", 0.0)),
                "reward_scale": T.reward_scale() or None,
                "deploy_guard": DG.DeployGuard.describe(args.creature, args.skill, P),
                "obs_norm": str(getattr(args, "obs_norm", "none") or "none"),
                "obs_clip": getattr(args, "obs_clip", None),
                "action_clip_in_graph": bool(getattr(args, "action_clip_in_graph", False)),
                "bake_action_scale": bool(getattr(args, "bake_action_scale", False)),
                **({"graph_contract_sha256": getattr(args, "graph_contract_sha256", None)} if getattr(args, "graph_contract_sha256", None) else {}),
                **({"curry_residual": args.residual_meta} if getattr(args, "residual_meta", None) else {}),
            },
            "network": {"kind": "mlp", "hidden": [256, 256, 128], "export": "deterministic_mean"},
            "hardware": f"{device} ({platform.machine()})",
            # env backend: cpu (MuJoCo, --workers processes) or warp (MuJoCo Warp on one GPU); steps_per_s here is
            # this session's training throughput (rollouts + updates, no eval)
            "backend": getattr(args, "backend_info", None) or {"name": getattr(args, "backend", "cpu")},
            "wall_s": round(wall_total, 2),
            "mujoco": c["physics"]["mujoco"],
            "ort_vs_torch_max_abs_diff": max_diff,
        },
        "logs": {"file": "train_log.csv"},
        "eval": {
            "episodes": eval_eps,
            "corners": eval_res,
            "rules_sha256": E.rules_sha256(args.skill if args.skill in E.SKILL_TASKS else "walk", args.creature),
            **({"bonus_corners": bonus_eval_res} if bonus_eval_res else {}),
        },
        "benchmark": {"steps_per_s": round(total_env_steps / wall_total, 1)},
    }
    if posture != P.STANDING:  # R50: the posture, its definition hash, the skill's command meaning, limits, pass rule
        card["posture"] = P.card_block(args.skill)
    if app_id:  # R53: the scene, its extra inputs and the app it belongs to (verify_policy sizes the input from this)
        card["app_scene"] = A.card_block(app_id)
    return card


def _finish(
    args,
    c,
    env_def,
    model,
    opt,
    opt_v,
    n_obs: int,
    out: Path,
    device,
    parent_sha,
    last_stage: str,
    total_env_steps: int,
    iters: int,
    steps_per_env: int,
    t0: float,
) -> int:
    """Export ONNX, latest.pt, the 10-corner eval, the training card and the sidecar: the end of every run, and all
    that --export-from does with a stopped run's checkpoint."""
    import torch

    core_terms = list(env_def["reward"]["core_terms"].keys())
    warp = (getattr(args, "backend_info", None) or {}).get("name", getattr(args, "backend", "cpu")) == "warp"
    task_terms = {**TASK_WEIGHTS, **({"task_hold_centre": HOLD_CENTRE_WEIGHT} if args.skill == "hold_centre" else {})}
    if getattr(args, "r1_shaping", False):
        task_terms.update(R1_SHAPING_WEIGHTS)
    posture = P.posture_of(args.skill)
    if posture != P.STANDING:
        task_terms.update(P.task_weights())
    app_id = E.app_scene_of(args.skill)
    if app_id:
        task_terms.update(A.term_weights(app_id))

    # Export ONNX (self-contained graph contract + <1e-5 Torch vs ORT parity check, R12)
    gcfg = _graph_export_cfg_from_args(args)
    onnx_path = out / "policy.onnx"
    max_diff, graph_contract, graph_contract_sha = _export_onnx(
        model,
        n_obs,
        onnx_path,
        c=c,
        obs_norm_kind=gcfg["obs_norm"],
        obs_clip=gcfg["obs_clip"],
        action_clip_in_graph=gcfg["action_clip_in_graph"],
        bake_action_scale=gcfg["bake_action_scale"],
        seed=int(getattr(args, "seed", 0) or 0),
    )
    args.graph_contract_sha256 = graph_contract_sha
    policy_sha = hashlib.sha256(onnx_path.read_bytes()).hexdigest()

    # Save .pt checkpoint with lineage metadata
    ckpt_path = out / "latest.pt"
    latest_payload = {
        "model": model.state_dict(),
        "optimizer": opt.state_dict(),
        "optimizer_v": opt_v.state_dict(),
        "creature": args.creature,
        "skill": args.skill,
        "policy_sha256": policy_sha,
        "parent_sha256": parent_sha,
        "curriculum_stage": last_stage,
        "env_steps": total_env_steps,
        "iter": iters,
        "iters": iters,
        "graph_export_cfg": gcfg,
        "graph_contract": graph_contract,
        "graph_contract_sha256": graph_contract_sha,
    }
    if getattr(args, "residual_meta", None):
        latest_payload["residual_base"] = args.residual_meta
    torch.save(latest_payload, str(ckpt_path))

    # 10-corner evaluation (R40)
    eval_eps = 1 if args.smoke else max(20, args.eval_episodes)
    eval_ep_s = 0.5 if args.smoke else 10.0
    eval_res = E.evaluate_policy(
        onnx_path,
        args.creature,
        episodes=eval_eps,
        episode_s=eval_ep_s,
        command_mode=args.skill if args.skill in E.SKILL_TASKS else "walk",
        smoke=args.smoke,
    )
    (out / "eval.json").write_text(json.dumps(eval_res, indent=2) + "\n", encoding="utf-8")

    # Non-blocking Bonus 5 hardening gauntlet (runs when --harden is active on standing/locomotion skills)
    bonus_eval_res = None
    run_bonus = posture == P.STANDING and (
        bool(getattr(args, "harden", False))
        or int(getattr(args, "harden_after_resolved", 0) or 0) > 0
        or float(getattr(args, "harden_max_level", 0.0) or 0.0) > 0.0
    )
    if run_bonus:
        bonus_eval_res = E.evaluate_bonus_corners(
            onnx_path,
            args.creature,
            episodes=eval_eps,
            episode_s=eval_ep_s,
            command_mode=args.skill if args.skill in E.SKILL_TASKS else "walk",
            smoke=args.smoke,
        )
        if bonus_eval_res:
            (out / "bonus_eval.json").write_text(json.dumps(bonus_eval_res, indent=2) + "\n", encoding="utf-8")

    # Determine tier
    if total_env_steps >= 10_000_000:
        tier = "release"
    elif total_env_steps >= 1_000_000:
        tier = "dev"
    else:
        tier = "smoke"

    wall_total = max(0.01, time.time() - t0)
    card = _build_training_card(
        args=args,
        c=c,
        env_def=env_def,
        tier=tier,
        parent_sha=parent_sha,
        ckpt_name=ckpt_path.name,
        last_stage=last_stage,
        posture=posture,
        app_id=app_id,
        warp=warp,
        core_terms=core_terms,
        task_terms=task_terms,
        total_env_steps=total_env_steps,
        steps_per_env=steps_per_env,
        iters=iters,
        device=device,
        wall_total=wall_total,
        max_diff=max_diff,
        eval_eps=eval_eps,
        eval_res=eval_res,
        bonus_eval_res=bonus_eval_res,
    )
    card_path = T.card_path_for(onnx_path)
    card_path.write_text(json.dumps(card, indent=2) + "\n", encoding="utf-8")

    # Run R10/R11/R39 export guard + sidecar writer
    vp = L.UNITE / "tools" / "verify_policy.py"
    r = subprocess.run(
        [sys.executable, str(vp), str(onnx_path), "--creature", args.creature, "--check", "--write", "--require-card"],
        capture_output=True,
        text=True,
    )
    print(r.stdout.strip())
    if r.returncode != 0:
        print(r.stderr.strip(), file=sys.stderr)
        return r.returncode

    # Sync non-smoke training runs to shared cloud Azure Table Storage (stpopunkoutersoftware2, never Azurite)
    if not args.smoke:
        ct_tool = L.UNITE / "tools" / "unite_cloud_table.py"
        if ct_tool.is_file():
            sr = subprocess.run(
                ["uv", "run", str(ct_tool), "sync", str(out)],
                capture_output=True,
                text=True,
            )
            if sr.stdout.strip():
                print(sr.stdout.strip())
            if sr.returncode != 0:
                print(f"[UNITE CLOUD TABLE] warning: sync skipped ({sr.stderr.strip()})", file=sys.stderr)

    print(f"DONE: {onnx_path} (tier={tier}, ort_diff={max_diff:.2e}, ckpt={ckpt_path.name})")
    return 0


def selftest() -> int:
    with tempfile.TemporaryDirectory() as tmp:
        ns = argparse.Namespace(
            creature="unitree_r1_a5",
            skill="stand",
            app="UNITE",
            out=tmp,
            iters=2,
            num_envs=2,
            steps=16,
            lr=1e-3,
            seed=0,
            workers=1,
            epochs=5,
            minibatches=4,
            desired_kl=0.01,
            init_std=0.8,
            entropy_coef=0.005,
            critic_lr=1e-3,
            torch_threads=4,
            resume_from=None,
            parent_sha=None,
            reset_optimizer=False,
            task_reward=None,
            eval_episodes=1,
            smoke=True,
            cpu=True,
        )
        rc = train(ns)
        if rc != 0:
            return rc
        out = Path(tmp)
        assert (out / "policy.onnx").is_file()
        assert (out / "policy.json").is_file()
        assert (out / "policy.training.json").is_file()
        std_side = json.loads((out / "policy.json").read_text(encoding="utf-8"))
        assert std_side["scope"] == "portable" and std_side["contract_version"] == L.CONTRACT_MAJOR, std_side
        assert (out / "latest.pt").is_file()
        assert (out / "train_log.csv").is_file()
        assert (out / "eval.json").is_file()

        # Test warm-start fine-tuning from latest.pt
        ns2 = argparse.Namespace(
            **{**vars(ns), "out": str(out / "ft"), "resume_from": str(out / "latest.pt"), "iters": 1}
        )
        rc2 = train(ns2)
        if rc2 != 0:
            return rc2
        ft_card = json.loads((out / "ft" / "policy.training.json").read_text(encoding="utf-8"))
        assert ft_card["lineage"]["parent_sha256"] is not None, "lineage parent_sha256 missing after fine-tune"

        # Stop and continue: a STOP file stops after iter 1 of 3 with a checkpoint and no export; continuing
        # finishes iters 2..3 in a new folder with the env steps of both sessions.
        part = out / "part1"
        part.mkdir()
        (part / "STOP").write_text("", encoding="utf-8")
        rc3 = train(argparse.Namespace(**{**vars(ns), "out": str(part)}))
        if rc3 != 0:
            return rc3
        stopped = json.loads((part / "stopped.json").read_text(encoding="utf-8"))
        assert stopped["iter"] == 1 and stopped["iters"] == 3, stopped
        assert (part / "checkpoint.pt").is_file() and not (part / "policy.onnx").exists()
        # A different --num-envs on the continue command must not change the run's schedule.
        rc4 = train(
            argparse.Namespace(
                **{**vars(ns), "out": str(out / "part2"), "num_envs": 3, "continue_from": str(part / "checkpoint.pt")}
            )
        )
        if rc4 != 0:
            return rc4
        card2 = json.loads((out / "part2" / "policy.training.json").read_text(encoding="utf-8"))
        assert card2["trainer"]["env_steps"] == 3 * 2 * 32, card2["trainer"]["env_steps"]
        assert not (out / "part2" / "stopped.json").exists()

        # Export now: the stopped part1 becomes a brain in its own folder with no more training; its log is untouched.
        log_before = (part / "train_log.csv").read_bytes()
        rc5 = train(argparse.Namespace(**{**vars(ns), "out": str(part), "export_from": str(part / "checkpoint.pt")}))
        if rc5 != 0:
            return rc5
        card3 = json.loads((part / "policy.training.json").read_text(encoding="utf-8"))
        assert card3["trainer"]["env_steps"] == 1 * 2 * 32, card3["trainer"]["env_steps"]
        assert card3["trainer"]["hyperparameters"]["iters"] == 1, card3["trainer"]["hyperparameters"]
        assert (part / "policy.onnx").is_file() and (part / "policy.json").is_file() and (part / "eval.json").is_file()
        assert (part / "train_log.csv").read_bytes() == log_before

        # Adaptive push/shove hardening (non-posture): finishes cleanly and writes a valid R37/R39 card
        h_out = out / "harden"
        rc_h = train(argparse.Namespace(**{**vars(ns), "out": str(h_out), "harden": True, "harden_after": 1}))
        if rc_h != 0:
            return rc_h
        hc = json.loads((h_out / "policy.training.json").read_text(encoding="utf-8"))
        assert hc["trainer"]["hyperparameters"]["harden"] is True, hc["trainer"]["hyperparameters"]
        assert hc["trainer"]["hyperparameters"]["harden_after"] == 1, hc["trainer"]["hyperparameters"]
        assert (h_out / "bonus_eval.json").is_file(), "bonus_eval.json missing after --harden run"
        assert set(hc["eval"].get("bonus_corners", {}).keys()) == set(E.BONUS_CORNER_KEYS), hc["eval"]
        _, h_errs, _hn, _hr = T.check_card_file(h_out / "policy.training.json")
        assert not h_errs, h_errs

        # Self-contained ONNX graph (baked RMS obs norm + obs clip + raw action clip + metadata/parity probe)
        sc_out = out / "self_contained"
        rc_sc = train(
            argparse.Namespace(
                **{
                    **vars(ns),
                    "out": str(sc_out),
                    "obs_norm": "rms",
                    "obs_clip": 10.0,
                    "action_clip_in_graph": True,
                }
            )
        )
        if rc_sc != 0:
            return rc_sc
        sc_side = json.loads((sc_out / "policy.json").read_text(encoding="utf-8"))
        assert sc_side["graph_contract"]["obs_norm"] == "rms", sc_side
        assert sc_side["graph_contract"]["obs_clip"] == 10.0, sc_side
        assert sc_side["graph_contract"]["action_space"] == "raw_action", sc_side
        assert sc_side["graph_contract_sha256"] == L.fingerprint(sc_side["graph_contract"]), sc_side
        assert sc_side["parity_probe"]["ort_max_abs_diff"] < PARITY_TOL, sc_side["parity_probe"]

        # UNITE postures (R49-R51): a gantry and a supine skill through the same pipeline; the card records the
        # posture, declares push/slope/roughness nominal, carries the posture task terms and the posture's corners
        env_def = T.load_envelope()
        for sk in ("air_step", "supine_leg_cycle"):
            rc = train(
                argparse.Namespace(**{**vars(ns), "creature": "unitree_r1_a5", "skill": sk, "out": str(out / sk)})
            )
            if rc != 0:
                return rc
            pc = json.loads((out / sk / "policy.training.json").read_text(encoding="utf-8"))
            posture = P.posture_of(sk)
            assert pc["posture"]["name"] == posture and pc["skill"]["kind"] == "posture", pc["posture"]
            assert list(pc["eval"]["corners"]) == list(P.corners(posture, env_def)), list(pc["eval"]["corners"])
            assert pc["env"]["termination"] == P.termination(posture)
            assert all(pc["randomisation"][k] == [0.0, 0.0] for k in P.not_applicable(posture))
            assert pc["randomisation"]["motor_strength_scale"] == env_def["randomisation_min"]["motor_strength_scale"]
            cols = (out / sk / "train_log.csv").read_text(encoding="utf-8").splitlines()[0].split(",")
            assert all(f"r_{k}" in cols for k in P.task_weights()), cols
            side = json.loads((out / sk / "policy.json").read_text(encoding="utf-8"))
            assert (
                side["scope"] == "posture"
                and side["posture"] == posture
                and side["portable"] is False
                and side["skill_sha256_16"] == pc["posture"]["skill_sha256"][:16]
            ), side
            _, errs, _n, _r = T.check_card_file(out / sk / "policy.training.json")
            assert not errs, errs
    print(
        "UNITE_TRAIN SELFTEST OK (train -> ckpt -> fine-tune -> stop -> continue -> export stopped -> onnx "
        "-> 10-corner eval -> card -> sidecar; gantry + supine posture runs)"
    )
    return 0


def selftest_warp() -> int:
    """--backend warp --selftest: obs/critic/golden parity of the GPU env against RealEarthEnv and role_obs (<= 1e-5),
    one-step physics against CPU MuJoCo, then a tiny GPU run through the same pipeline as selftest(): train ->
    checkpoint -> stop -> continue -> export a stopped run -> ONNX -> smoke 10-corner eval (CPU, unchanged) -> card
    (backend recorded) -> sidecar."""
    import unite_warp_env as W

    par = W.obs_parity("unitree_r1_a5", n=64)
    print(f"[warp selftest] obs parity: {json.dumps(par)}", flush=True)
    assert par["obs_max_abs_diff"] <= 1e-5, par
    assert par["priv_max_abs_diff"] <= 1e-5, par
    assert par["golden_max_abs_diff"] <= 1e-5, par
    phys = W.physics_parity("unitree_r1_a5", n=4, steps=1)
    print(f"[warp selftest] one control step vs CPU MuJoCo: {json.dumps(phys)}", flush=True)
    assert phys["qpos_max_abs_diff_step1"] < 1e-3 and phys["reward_max_abs_diff_step1"] < 1e-3, phys
    for sk in ("air_step", "supine_leg_cycle"):  # UNITE postures (R49): gantry weld per world, supine reset
        phys = W.physics_parity("unitree_r1_a5", n=4, steps=1, skill=sk)
        print(f"[warp selftest] {sk}: one control step vs CPU MuJoCo: {json.dumps(phys)}", flush=True)
        assert phys["qpos_max_abs_diff_step1"] < 1e-3 and phys["reward_max_abs_diff_step1"] < 1e-3, phys

    with tempfile.TemporaryDirectory() as tmp:
        ns = argparse.Namespace(
            creature="unitree_r1_a5",
            skill="stand",
            app="UNITE",
            out=tmp,
            iters=2,
            num_envs=256,
            steps=16,
            lr=1e-3,
            seed=0,
            workers=1,
            epochs=5,
            minibatches=4,
            desired_kl=0.01,
            init_std=0.8,
            entropy_coef=0.005,
            critic_lr=1e-3,
            torch_threads=4,
            resume_from=None,
            parent_sha=None,
            reset_optimizer=False,
            task_reward=None,
            eval_episodes=1,
            smoke=True,
            cpu=False,
            backend="warp",
            warp_nconmax=64,
            warp_njmax=512,
        )
        rc = train(ns)
        if rc != 0:
            return rc
        out = Path(tmp)
        for f in (
            "policy.onnx",
            "policy.json",
            "policy.training.json",
            "latest.pt",
            "checkpoint.pt",
            "train_log.csv",
            "eval.json",
        ):
            assert (out / f).is_file(), f
        card = json.loads((out / "policy.training.json").read_text(encoding="utf-8"))
        be = card["trainer"]["backend"]
        assert be["name"] == "warp" and be["mujoco_warp"] and be["gpu"] and be["worlds"] == 256, be
        assert be["steps_per_s"] > 0 and card["trainer"]["env_steps"] == 3 * 256 * 32, card["trainer"]
        assert len(card["eval"]["corners"]) == 10
        cols = (out / "train_log.csv").read_text(encoding="utf-8").splitlines()[0].split(",")
        want = [
            "iter",
            "env_steps",
            "wall_s",
            "mean_return",
            "mean_ep_len_s",
            "fall_rate",
            *[f"r_{k}" for k in T.load_envelope()["reward"]["core_terms"]],
            "r_task_torque_sat",
            "r_task_joint_stop",
            "lr",
            "kl",
            "loss_v",
            "action_std",
        ]
        assert cols == want, cols

        part = out / "part1"
        part.mkdir()
        (part / "STOP").write_text("", encoding="utf-8")
        rc = train(argparse.Namespace(**{**vars(ns), "out": str(part)}))
        if rc != 0:
            return rc
        stopped = json.loads((part / "stopped.json").read_text(encoding="utf-8"))
        assert stopped["iter"] == 1 and stopped["iters"] == 3, stopped
        assert (part / "checkpoint.pt").is_file() and not (part / "policy.onnx").exists()
        rc = train(
            argparse.Namespace(**{**vars(ns), "out": str(out / "part2"), "continue_from": str(part / "checkpoint.pt")})
        )
        if rc != 0:
            return rc
        card2 = json.loads((out / "part2" / "policy.training.json").read_text(encoding="utf-8"))
        assert card2["trainer"]["env_steps"] == 3 * 256 * 32, card2["trainer"]["env_steps"]
        rc = train(argparse.Namespace(**{**vars(ns), "out": str(part), "export_from": str(part / "checkpoint.pt")}))
        if rc != 0:
            return rc
        card3 = json.loads((part / "policy.training.json").read_text(encoding="utf-8"))
        assert card3["trainer"]["env_steps"] == 1 * 256 * 32 and card3["trainer"]["backend"]["name"] == "warp"
    print(
        "UNITE_TRAIN WARP SELFTEST OK (obs parity -> physics step -> GPU train -> ckpt -> stop -> continue -> "
        "export stopped -> onnx -> 10-corner eval -> card -> sidecar)"
    )
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--selftest", action="store_true")
    ap.add_argument("--creature", default="unitree_r1_a5")
    ap.add_argument("--skill", default="stand")
    ap.add_argument("--app", default="UNITE")
    ap.add_argument("--out", default="runs/unite_run")
    ap.add_argument("--iters", type=int, default=100)
    ap.add_argument("--num-envs", type=int, default=None, help="envs (cpu, default 40) or GPU worlds (warp, 4096)")
    ap.add_argument("--steps", type=int, default=None, help="rollout steps per env per iteration (cpu 64, warp 24)")
    ap.add_argument("--lr", type=float, default=1e-3, help="initial learning rate (then adapted to --desired-kl)")
    ap.add_argument("--critic-lr", type=float, default=1e-3)
    ap.add_argument("--torch-threads", type=int, default=4, help="torch CPU threads for the policy and the update")
    ap.add_argument("--epochs", type=int, default=5, help="PPO epochs over each rollout")
    ap.add_argument("--minibatches", type=int, default=4, help="PPO minibatches per epoch")
    ap.add_argument("--desired-kl", type=float, default=0.01, help="KL target of the adaptive lr (0 = fixed lr)")
    ap.add_argument("--init-std", type=float, default=0.8, help="initial action std (policy units)")
    ap.add_argument("--entropy-coef", type=float, default=0.005)
    ap.add_argument(
        "--reference-warmup",
        type=int,
        default=0,
        help="posture skills on --backend warp: fit the new actor to the skill's reference motion for "
        "this many iterations before PPO (skipped when the run starts from a checkpoint)",
    )
    ap.add_argument("--seed", type=int, default=0)
    ap.add_argument("--resume-from", type=Path, help="warm-start from a saved .pt checkpoint")
    ap.add_argument(
        "--base-policy",
        type=Path,
        help="CURRY frozen-base residual mode: freeze the base actor from this .pt checkpoint and train "
        "only a zero-initialised residual MLP on top (e.g. stand -> pobasketballunreal_dribble)",
    )
    ap.add_argument(
        "--residual-scale",
        type=float,
        default=1.0,
        help="CURRY residual action multiplier applied to delta_pi (default 1.0)",
    )
    ap.add_argument(
        "--start-stage",
        choices=["nominal", "mild_dr", "full_earth"],
        default="nominal",
        help="curriculum starting stage (use full_earth when polishing an already-trained checkpoint)",
    )
    ap.add_argument("--parent-sha", help="override parent policy_sha256 if checkpoint has none")
    ap.add_argument("--reset-optimizer", action="store_true")
    ap.add_argument(
        "--continue-from",
        type=Path,
        help="resume a stopped run's checkpoint.pt: same schedule and lineage, env steps carried over",
    )
    ap.add_argument(
        "--export-from",
        type=Path,
        help="export a stopped run's checkpoint.pt as it is (ONNX, eval, card, sidecar) to --out",
    )
    ap.add_argument(
        "--curriculum",
        choices=["staged", "full"],
        default="staged",
        help="staged: nominal -> mild -> full envelope over the run (a fresh run); full: the whole "
        "envelope from the first iteration (fine-tunes and resumed chunks, which would otherwise "
        "restart at nominal every chunk)",
    )
    ap.add_argument(
        "--harden",
        action="store_true",
        help="after the base curriculum finishes, use remaining iterations for adaptive push/shove hardening",
    )
    ap.add_argument(
        "--harden-after",
        type=int,
        default=0,
        help="iteration after which adaptive push/shove hardening starts (0 = auto: min(iters//2, base schedule))",
    )
    ap.add_argument(
        "--push-on-prob",
        type=float,
        default=None,
        help=f"share of episodes with pushes (default {FACTOR_ON_PROB}, like every R37 factor); same push "
        "strengths, so the envelope is unchanged (recorded in the card)",
    )
    ap.add_argument(
        "--slope-on-prob",
        type=float,
        default=None,
        help=f"share of episodes with tilted-gravity slopes (default {FACTOR_ON_PROB}, like every R37 "
        "factor); same slope range, so the envelope is unchanged (recorded in the card)",
    )
    ap.add_argument(
        "--push-back-frac",
        type=float,
        default=None,
        help="share of pushes aimed into the robot's rear half (default: uniform directions); a robot "
        "that never steps backward falls to backward pushes (recorded in the card)",
    )
    ap.add_argument(
        "--reward-scale",
        default=None,
        help="scale core reward weights for this run, e.g. torque_l2=3,joint_limit=5 (factors > 0: weights "
        "free, signs fixed; the envelope is unchanged; recorded in the card)",
    )
    ap.add_argument("--ckpt-every", type=int, default=25, help="write checkpoint.pt every N iterations")
    ap.add_argument("--task-reward", help="optional plugin module:fn returning dict of task_* rewards")
    ap.add_argument(
        "--r1-shaping",
        action="store_true",
        help="A/B experiment: add mjlab-validated task_foot_slip, task_torque_rate, task_air_time terms",
    )
    ap.add_argument("--skill-spec", type=Path, help="optional dynamic skill spec JSON (AI-generated plug-in)")
    ap.add_argument("--eval-episodes", type=int, default=20)
    ap.add_argument("--smoke", action="store_true")
    ap.add_argument("--cpu", action="store_true")
    ap.add_argument(
        "--workers",
        type=int,
        default=1,
        help="env worker processes (0 = one per CPU); the rollouts are identical for any count",
    )
    ap.add_argument(
        "--backend",
        choices=["cpu", "warp"],
        default="cpu",
        help="cpu: MuJoCo 4.1.0 envs in --workers processes; warp: MuJoCo Warp 4.1.0 on one NVIDIA GPU "
        "(unite_warp_env.py, same env semantics; needs mujoco-warp and the CUDA build of torch)",
    )
    ap.add_argument("--warp-nconmax", type=int, default=64, help="warp: contacts per world")
    ap.add_argument(
        "--warp-njmax",
        type=int,
        default=1024,
        help="warp: constraint rows per world (== unite_warp_env.NJMAX_PER_WORLD; rocks peak ~712)",
    )
    ap.add_argument(
        "--early-stop",
        action="store_true",
        help="stop cleanly with checkpoint on non-finite collapse or stable post-R41 (10M-step) plateau",
    )
    ap.add_argument(
        "--obs-norm",
        choices=["none", "rms"],
        default="none",
        help="observation normalization: none (contract scales only, default) or rms (running mean/std baked into ONNX)",
    )
    ap.add_argument(
        "--obs-clip",
        type=float,
        default=None,
        help="optional symmetric obs clip (e.g. 10.0) applied during training and baked into ONNX",
    )
    ap.add_argument(
        "--action-clip-in-graph",
        action="store_true",
        help="bake contract.action.clip (e.g. [-5, 5]) directly into the exported ONNX output (keeps raw action space)",
    )
    ap.add_argument(
        "--bake-action-scale",
        action="store_true",
        help="opt-in: bake default + clip(a)*action_scale + soft-limit clamp into ONNX (action_space='joint_targets'; "
        "refused by legacy hosts expecting raw actions)",
    )
    ap.add_argument(
        "--amp-motions",
        type=str,
        default=None,
        help="Item #9: optional .npz/.pt retargeted reference clips (or 'auto') for AMP athletic-style discriminator",
    )
    ap.add_argument("--amp-weight", type=float, default=0.2, help="AMP style reward blend weight (default 0.2)")
    ap.add_argument("--amp-gp", type=float, default=5.0, help="AMP discriminator gradient penalty weight (default 5.0)")
    ap.add_argument("--amp-steps", type=int, default=1, help="AMP discriminator gradient steps per update (default 1)")
    ap.add_argument("--amp-every", type=int, default=1, help="Update AMP discriminator every N PPO iters (default 1)")
    ap.add_argument(
        "--peft-rank",
        type=int,
        default=0,
        help="Item #8: LoRA PEFT adapter rank on frozen actor layers (0 = disabled; merged before ONNX export)",
    )
    ap.add_argument("--peft-alpha", type=float, default=16.0, help="LoRA PEFT scaling alpha (default 16.0)")
    ap.add_argument(
        "--algo",
        choices=["ppo", "supermimic"],
        default="ppo",
        help="Item #7: trainer algorithm (ppo default, or supermimic differentiable world-model branch)",
    )
    ap.add_argument("--wm-horizon", type=int, default=4, help="SuperMimic differentiable rollout horizon (default 4)")
    ap.add_argument("--wm-updates", type=int, default=4, help="SuperMimic world-model fit steps per iter (default 4)")
    ap.add_argument("--wm-weight", type=float, default=0.05, help="SuperMimic actor imagination loss weight")
    a = ap.parse_args()
    if a.reward_scale:  # in the environment, so spawned env workers and the GPU pool use the same weights
        os.environ[T.REWARD_SCALE_ENV] = a.reward_scale
        T.reward_weights(T.load_envelope())  # validate now, before any env starts
    gpu = a.backend == "warp"
    if a.skill_spec is not None:
        os.environ[E.SKILL_SPEC_ENV] = str(a.skill_spec.resolve())
        E.register_skill_spec(a.skill_spec)
    if a.task_reward is None:  # a plug-in skill (dynamic spec or skills/catalog.json 'reward') brings its own reward
        a.task_reward = E.plugin_reward_spec(a.skill)
    if a.skill not in E.SKILL_TASKS:
        print(f"[UNITE] warning: skill '{a.skill}' is not in skills/catalog.json; it trains as walk", flush=True)
    a.num_envs = a.num_envs if a.num_envs is not None else (4096 if gpu else 40)
    a.steps = a.steps if a.steps is not None else (24 if gpu else 64)

    if a.selftest:
        return selftest_warp() if gpu else selftest()
    return train(a)


if __name__ == "__main__":
    sys.exit(main())
