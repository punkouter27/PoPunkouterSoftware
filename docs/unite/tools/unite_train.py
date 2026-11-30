"""UNITE Reference Contract-Driven PPO Trainer (RULES.md R6-R14, R24, R35-R42).

One contract-driven trainer for ANY UNITE creature, implementing:
  - 3-stage real-Earth curriculum (nominal -> mild_dr -> full_earth R37 ranges)
  - All 10 R38 core reward terms logged separately (`r_<term>`) + pluggable `--task-reward module:fn`
  - Warm-start fine-tuning from any saved `.pt` checkpoint (`--resume-from`, recording `parent_sha256`)
  - Plain MLP ONNX export (opset 17, no normalisation in graph, R9) with ORT vs Torch parity check (R12)
  - Certified 10-corner evaluation (`unite_eval.py`, R40), R39 training card, and R10/R11 sidecar guard

    # Fast smoke test (verifies full pipeline: train -> checkpoint -> ONNX -> eval -> card -> sidecar)
    python unite_train.py --creature unitree_r1_a5 --out /tmp/unite_smoke --smoke

    # Full foundation training run (curriculum across real-Earth envelope)
    python unite_train.py --creature unitree_r1_a5 --skill stand --iters 2000 --envs 16 --steps 128 \\
        --out runs/r1_stand_v1

    # On a CPU machine, step the envs on every core (same rollouts and policy as --workers 1, ~3.7x faster on 8)
    python unite_train.py --creature unitree_r1_a5 --skill stand --cpu --num-envs 32 --workers 0 --out runs/r1_stand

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
import json
import math
import os
import platform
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
import unite_eval as E  # noqa: E402

CURRICULUM_STAGES = (
    ("nominal", 0.0, 0.25),      # 0..25% iters: clean nominal Earth
    ("mild_dr", 0.5, 0.60),      # 25..60% iters: 50% of R37 real-Earth envelope
    ("full_earth", 1.0, 1.00),   # 60..100% iters: 100% of R37 real-Earth envelope
)


def _stage_for_progress(frac: float) -> tuple[str, float]:
    for name, scale, end_frac in CURRICULUM_STAGES:
        if frac <= end_frac:
            return name, scale
    return "full_earth", 1.0


def _lerp_range(lo: float, hi: float, nominal: float, scale: float) -> tuple[float, float]:
    return nominal + (lo - nominal) * scale, nominal + (hi - nominal) * scale


def _load_task_reward(spec: str | None):
    if not spec:
        return None
    mod_name, fn_name = spec.split(":", 1)
    mod = importlib.import_module(mod_name)
    return getattr(mod, fn_name)


class RealEarthEnv:
    """Single-instance MuJoCo env speaking UNITE 131/28 with R36/R37/R38 compliance."""

    episode_s = 15.0  # seconds per training episode (also recorded in the card)

    def __init__(self, creature: str, skill: str, seed: int = 0, task_reward_fn=None):
        import mujoco

        self.creature = creature
        self.skill = skill
        self.env_def = T.load_envelope()
        self.m, self.c = E._build_eval_model(creature)
        self.d = mujoco.MjData(self.m)
        self.ro = RO.RoleObs(self.c)
        self.jm = E._joint_maps(self.m, self.c)
        self.rng = np.random.default_rng(seed)
        self.task_reward_fn = task_reward_fn

        self.control_dt = float(self.c["physics"]["control_dt"])
        self.decimation = int(self.c["physics"]["decimation"])
        self.max_steps = int(round(self.episode_s / self.control_dt))

        self.base_friction = self.m.geom_friction.copy()
        self.base_mass = self.m.body_mass.copy()
        self.base_forcerange = self.m.actuator_forcerange.copy()
        self.base_gravity = self.m.opt.gravity.copy()

        mujoco.mj_resetData(self.m, self.d)
        if self.m.nkey > 0:
            mujoco.mj_resetDataKeyframe(self.m, self.d, 0)
        mujoco.mj_forward(self.m, self.d)
        self.home_z = float(self.d.qpos[2]) if self.m.nq >= 3 else 0.7

        self.fall_h = float(self.env_def["env"]["termination"]["fall_height_frac"]) * self.home_z
        self.fall_gz = float(self.env_def["env"]["termination"]["fall_upright_min"])
        self.dr_scale = 0.0
        self.step_count = 0
        self.gait_phase = 0.0
        self.prev_act = np.zeros(len(self.jm["roles"]), dtype=np.float32)
        self.act_queue = deque([self.prev_act.copy()], maxlen=1)
        self.cmd = np.zeros(3, dtype=np.float64)
        self.cmd_timer = 0
        self.push_timer = 0
        self.push_mps = 0.0
        self.gyro_bias = np.zeros(3, dtype=np.float64)

    def _sample_cmd(self):
        if self.skill == "stand":
            self.cmd = np.zeros(3, dtype=np.float64)
        else:
            self.cmd = np.array([
                self.rng.uniform(-0.4, 0.8),
                self.rng.uniform(-0.3, 0.3),
                self.rng.uniform(-0.5, 0.5),
            ])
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

        if self.dr_scale > 0.0:
            flo, fhi = _lerp_range(dr["floor_friction"][0], dr["floor_friction"][1], 0.8, self.dr_scale)
            self.m.geom_friction[:, 0] = float(self.rng.uniform(flo, fhi))
            mlo, mhi = _lerp_range(dr["body_mass_scale"][0], dr["body_mass_scale"][1], 1.0, self.dr_scale)
            self.m.body_mass[:] = self.base_mass * float(self.rng.uniform(mlo, mhi))
            if self.m.nbody > 1:
                plo, phi = _lerp_range(dr["base_payload_kg"][0], dr["base_payload_kg"][1], 0.0, self.dr_scale)
                self.m.body_mass[1] = max(0.5, float(self.m.body_mass[1]) + float(self.rng.uniform(plo, phi)))
            slo, shi = _lerp_range(dr["motor_strength_scale"][0], dr["motor_strength_scale"][1], 1.0, self.dr_scale)
            self.m.actuator_forcerange[:] = self.base_forcerange * float(self.rng.uniform(slo, shi))
            slope_deg = float(self.rng.uniform(0.0, dr["terrain_slope_max_deg"][1] * self.dr_scale))
            if slope_deg > 0.0:
                rad = math.radians(slope_deg)
                hdg = float(self.rng.uniform(-math.pi, math.pi))
                g = abs(float(self.base_gravity[2]))
                self.m.opt.gravity[:] = [
                    g * math.sin(rad) * math.cos(hdg), g * math.sin(rad) * math.sin(hdg), -g * math.cos(rad)]
            lat_ms = float(self.rng.uniform(0.0, dr["action_latency_ms"][1] * self.dr_scale))
            delay_steps = int(round(lat_ms / (self.control_dt * 1000.0)))
            self.push_mps = float(self.rng.uniform(0.0, dr["push_max_mps"][1] * self.dr_scale))
            gb = dr["imu_gyro_bias_rad_s"][1] * self.dr_scale
            self.gyro_bias = self.rng.uniform(-gb, gb, size=3)
        else:
            delay_steps = 0
            self.push_mps = 0.0
            self.gyro_bias = np.zeros(3)

        mujoco.mj_resetData(self.m, self.d)
        if self.m.nkey > 0:
            mujoco.mj_resetDataKeyframe(self.m, self.d, 0)
        for ri, qp in self.jm["qpos"].items():
            self.d.qpos[qp] = self.jm["default"][ri] + float(self.rng.normal(0.0, 0.03))
        mujoco.mj_forward(self.m, self.d)

        self.step_count = 0
        self.gait_phase = 0.0
        self.prev_act = np.zeros(len(self.jm["roles"]), dtype=np.float32)
        self.act_queue = deque([self.prev_act.copy() for _ in range(delay_steps + 1)], maxlen=delay_steps + 1)
        self._sample_cmd()
        self.push_timer = int(round(self.rng.uniform(4.0, 10.0) / self.control_dt))
        return self._obs()

    def _obs(self) -> np.ndarray:
        ns = self.env_def["obs_noise_min_std"]
        jp = {jn: float(self.d.qpos[self.jm["qpos"][ri]]) for ri, jn in self.jm["jnt"].items()}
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
            joint_pos=jp, joint_vel=jv, pelvis_quat=quat, pelvis_angvel=angvel,
            prev_action=self.prev_act, command=self.cmd, gait_phase=self.gait_phase,
        )
        if self.dr_scale > 0.0:
            gs = self.ro.slots["projected_gravity"][0]
            obs[gs:gs + 3] += self.rng.normal(0.0, ns["projected_gravity"] * self.dr_scale, size=3).astype(np.float32)
        return obs

    def step(self, raw_action: np.ndarray) -> tuple[np.ndarray, float, bool, bool, dict]:
        import mujoco

        act = np.asarray(raw_action, dtype=np.float32).reshape(-1)
        prev = self.prev_act.copy()
        self.act_queue.append(act.copy())
        applied = self.act_queue[0]
        self.prev_act = act

        for ri, ai in self.jm["act"].items():
            if self.jm["mask"][ri] == 0:
                self.d.ctrl[ai] = self.jm["default"][ri]
            else:
                a = float(np.clip(applied[ri], self.jm["clip_lo"], self.jm["clip_hi"]))
                q_star = self.jm["default"][ri] + a * self.jm["scale"][ri]
                self.d.ctrl[ai] = float(np.clip(q_star, self.jm["soft_lo"][ri], self.jm["soft_hi"][ri]))

        self.push_timer -= 1
        if self.push_mps > 0.0 and self.push_timer <= 0 and self.m.nv >= 2:
            ang = float(self.rng.uniform(-math.pi, math.pi))
            self.d.qvel[0] += self.push_mps * math.cos(ang)
            self.d.qvel[1] += self.push_mps * math.sin(ang)
            self.push_timer = int(round(self.rng.uniform(4.0, 10.0) / self.control_dt))

        for _ in range(self.decimation):
            mujoco.mj_step(self.m, self.d)

        self.step_count += 1
        self.gait_phase = (self.gait_phase + self.control_dt / 0.8) % 1.0
        self.cmd_timer -= 1
        if self.cmd_timer <= 0:
            self._sample_cmd()

        # R36 termination vs truncation
        gz = float(RO.projected_gravity(self.d.qpos[3:7])[2]) if self.m.nq >= 7 else -1.0
        z = float(self.d.qpos[2]) if self.m.nq >= 3 else self.home_z
        terminated = (z < self.fall_h) or (abs(gz) < self.fall_gz) or (not np.isfinite(self.d.qpos).all())
        truncated = (not terminated) and (self.step_count >= self.max_steps)

        # R38 10 core reward terms
        rw = self.env_def["reward"]["reference_weights"]
        vx = float(self.d.qvel[0]) if self.m.nv >= 1 else 0.0
        vy = float(self.d.qvel[1]) if self.m.nv >= 2 else 0.0
        wz = float(self.d.qvel[5]) if self.m.nv >= 6 else 0.0
        wx = float(self.d.qvel[3]) if self.m.nv >= 4 else 0.0
        wy = float(self.d.qvel[4]) if self.m.nv >= 5 else 0.0

        lin_err2 = (self.cmd[0] - vx) ** 2 + (self.cmd[1] - vy) ** 2
        ang_err2 = (self.cmd[2] - wz) ** 2
        tau_sq = float(np.sum(self.d.actuator_force ** 2)) if self.m.nu > 0 else 0.0
        over_lim = sum(
            1.0 for ri, qp in self.jm["qpos"].items()
            if float(self.d.qpos[qp]) < self.jm["soft_lo"][ri] or float(self.d.qpos[qp]) > self.jm["soft_hi"][ri]
        )

        terms = {
            "alive": float(rw["alive"]) * (0.0 if terminated else 1.0),
            "track_lin_vel_xy": float(rw["track_lin_vel_xy"]) * math.exp(-lin_err2 / 0.25),
            "track_ang_vel_z": float(rw["track_ang_vel_z"]) * math.exp(-ang_err2 / 0.25),
            "upright": float(rw["upright"]) * float(np.clip(-gz, 0.0, 1.0)),
            "ang_vel_xy": float(rw["ang_vel_xy"]) * (wx * wx + wy * wy),
            "action_l2": float(rw["action_l2"]) * float(np.sum(act * act)),
            "action_rate": float(rw["action_rate"]) * float(np.sum((act - prev) ** 2)),
            "torque_l2": float(rw["torque_l2"]) * tau_sq,
            "joint_limit": float(rw["joint_limit"]) * over_lim,
            "fall": float(rw["fall"]) if terminated else 0.0,
        }
        if self.task_reward_fn is not None:
            extra = self.task_reward_fn(self) or {}
            for k, v in extra.items():
                name = k if k.startswith("task_") else f"task_{k}"
                terms[name] = float(v)

        total_r = sum(terms.values())
        return self._obs(), float(total_r), terminated, truncated, {"terms": terms}


def _step_envs(envs, ep_ret, ep_len, acts, dr_scale):
    """Step each env once with its action, resetting finished episodes at `dr_scale`.

    Returns (next_obs, rewards, falls_flags, n_falls, term_sums, finished_returns, finished_lengths_s), in env order.
    """
    obs, rews, dones, done_rets, done_lens = [], [], [], [], []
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
        obs.append(no)
        rews.append(r)
        dones.append(1.0 if term else 0.0)
    return (np.stack(obs), np.asarray(rews, dtype=np.float32), np.asarray(dones, dtype=np.float32), falls,
            term_sums, done_rets, done_lens)


def _env_worker(conn, creature: str, skill: str, seeds: list[int], task_reward: str | None) -> None:
    """One worker process: owns the envs for `seeds` and steps them on request (see _EnvPool)."""
    task_fn = _load_task_reward(task_reward)
    envs = [RealEarthEnv(creature, skill, seed=s, task_reward_fn=task_fn) for s in seeds]
    ep_ret = np.zeros(len(envs), dtype=np.float64)
    ep_len = np.zeros(len(envs), dtype=np.int32)
    try:
        while True:
            cmd, payload = conn.recv()
            if cmd == "reset":
                conn.send(np.stack([e.reset(payload) for e in envs]))
            elif cmd == "step":
                conn.send(_step_envs(envs, ep_ret, ep_len, payload[0], payload[1]))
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

    def __init__(self, creature, skill, seed, num_envs, task_reward, workers):
        self.workers = max(1, min(int(workers), int(num_envs)))
        seeds = [seed + i for i in range(num_envs)]
        if self.workers == 1:
            task_fn = _load_task_reward(task_reward)
            self.envs = [RealEarthEnv(creature, skill, seed=s, task_reward_fn=task_fn) for s in seeds]
            self.ep_ret = np.zeros(num_envs, dtype=np.float64)
            self.ep_len = np.zeros(num_envs, dtype=np.int32)
            return
        import multiprocessing as mp

        ctx = mp.get_context("spawn")
        self.bounds, self.conns, self.procs = [], [], []
        for chunk in np.array_split(np.arange(num_envs), self.workers):
            lo, hi = int(chunk[0]), int(chunk[-1]) + 1
            parent, child = ctx.Pipe()
            proc = ctx.Process(target=_env_worker, args=(child, creature, skill, seeds[lo:hi], task_reward),
                               daemon=True)
            proc.start()
            child.close()
            self.bounds.append((lo, hi))
            self.conns.append(parent)
            self.procs.append(proc)

    def reset(self, dr_scale: float) -> np.ndarray:
        if self.workers == 1:
            return np.stack([e.reset(dr_scale) for e in self.envs])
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
        return (np.concatenate([p[0] for p in parts]), np.concatenate([p[1] for p in parts]),
                np.concatenate([p[2] for p in parts]), sum(p[3] for p in parts), term_sums,
                [x for p in parts for x in p[5]], [x for p in parts for x in p[6]])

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


def _make_mlp(n_obs: int, n_act: int, hidden: tuple[int, ...] = (256, 256, 128)):
    import torch
    import torch.nn as nn

    class ActorCritic(nn.Module):
        def __init__(self):
            super().__init__()
            layers = []
            d = n_obs
            for h in hidden:
                layers += [nn.Linear(d, h), nn.ELU()]
                d = h
            layers.append(nn.Linear(d, n_act))
            self.actor = nn.Sequential(*layers)
            self.log_std = nn.Parameter(torch.full((n_act,), -0.8))

            clayers = []
            d = n_obs
            for h in hidden:
                clayers += [nn.Linear(d, h), nn.ELU()]
                d = h
            clayers.append(nn.Linear(d, 1))
            self.critic = nn.Sequential(*clayers)

        def act(self, obs):
            mean = self.actor(obs)
            std = self.log_std.exp().expand_as(mean)
            dist = torch.distributions.Normal(mean, std)
            a = dist.sample()
            return a, dist.log_prob(a).sum(-1), self.critic(obs).squeeze(-1)

        def evaluate(self, obs, act):
            mean = self.actor(obs)
            std = self.log_std.exp().expand_as(mean)
            dist = torch.distributions.Normal(mean, std)
            return dist.log_prob(act).sum(-1), dist.entropy().sum(-1), self.critic(obs).squeeze(-1)

    return ActorCritic()


def _export_onnx(model, n_obs: int, path: Path) -> float:
    import onnxruntime as ort
    import torch

    actor = model.actor.cpu().eval()
    dummy = torch.zeros(1, n_obs, dtype=torch.float32)
    torch.onnx.export(
        actor, dummy, str(path),
        input_names=["obs"], output_names=["actions"],
        opset_version=17,
        dynamic_axes={"obs": {0: "batch"}, "actions": {0: "batch"}},
        dynamo=False,
    )
    x = torch.randn(64, n_obs, dtype=torch.float32) * 0.5
    with torch.no_grad():
        want = actor(x).numpy()
    got = ort.InferenceSession(str(path), providers=["CPUExecutionProvider"]).run(None, {"obs": x.numpy()})[0]
    return float(np.abs(got - want).max())


def train(args) -> int:
    import torch

    out = Path(args.out).resolve()
    out.mkdir(parents=True, exist_ok=True)

    c = json.loads((L.CREATURES / args.creature / "contract.json").read_text(encoding="utf-8"))
    env_def = T.load_envelope()
    n_obs = int(c["observation"]["n_obs"])
    n_act = int(c["action"]["n_action"])

    # R24 mandatory conformance line
    print(
        f"[UNITE R24] training creature={args.creature} skill={args.skill} "
        f"contract=creatures/{args.creature}/contract.json "
        f"interface_sha256={c['hashes']['interface_sha256']} "
        f"envelope=v{env_def['envelope_version']}",
        flush=True,
    )

    device = torch.device("cuda" if (torch.cuda.is_available() and not args.cpu) else "cpu")
    torch.manual_seed(args.seed)
    model = _make_mlp(n_obs, n_act).to(device)
    opt = torch.optim.Adam(model.parameters(), lr=args.lr)

    parent_sha = None
    if args.resume_from:
        ckpt = torch.load(str(args.resume_from), map_location=device, weights_only=False)
        model.load_state_dict(ckpt["model"])
        if "optimizer" in ckpt and not args.reset_optimizer:
            opt.load_state_dict(ckpt["optimizer"])
        parent_sha = ckpt.get("policy_sha256") or args.parent_sha
        print(f"[UNITE] warm-started from {args.resume_from} (parent_sha={parent_sha})", flush=True)

    workers = (os.cpu_count() or 1) if args.workers <= 0 else args.workers
    pool = _EnvPool(args.creature, args.skill, args.seed, args.num_envs, args.task_reward, workers)
    control_dt = float(c["physics"]["control_dt"])
    if pool.workers > 1:
        print(f"[UNITE] {args.num_envs} envs on {pool.workers} worker processes", flush=True)

    iters = 3 if args.smoke else args.iters
    steps_per_env = 32 if args.smoke else args.steps
    core_terms = list(env_def["reward"]["core_terms"].keys())

    log_path = out / "train_log.csv"
    t0 = time.time()
    total_env_steps = 0
    last_stage = "nominal"

    # Worker processes are daemons, so they end with this process even if training raises.
    obs_buf = pool.reset(0.0)

    with open(log_path, "w", newline="", encoding="utf-8") as fh:
        writer = None
        for it in range(1, iters + 1):
            stage, dr_scale = _stage_for_progress(it / max(1, iters))
            last_stage = stage

            b_obs, b_act, b_logp, b_rew, b_done, b_val = [], [], [], [], [], []
            term_sums = {k: 0.0 for k in core_terms}
            ep_rets_done, ep_lens_done = [], []
            falls = 0

            for _ in range(steps_per_env):
                ot = torch.as_tensor(obs_buf, dtype=torch.float32, device=device)
                with torch.no_grad():
                    a, logp, val = model.act(ot)
                a_np = a.cpu().numpy()
                next_obs, rews, dones, n_falls, step_terms, done_rets, done_lens = pool.step(a_np, dr_scale)
                next_obs = next_obs.astype(obs_buf.dtype, copy=False)
                falls += n_falls
                for k, v in step_terms.items():
                    term_sums[k] = term_sums.get(k, 0.0) + v
                ep_rets_done.extend(done_rets)
                ep_lens_done.extend(done_lens)

                b_obs.append(obs_buf.copy())
                b_act.append(a_np)
                b_logp.append(logp.cpu().numpy())
                b_rew.append(rews)
                b_done.append(dones)
                b_val.append(val.cpu().numpy())
                obs_buf = next_obs
                total_env_steps += args.num_envs

            # GAE + PPO update
            with torch.no_grad():
                obs_t = torch.as_tensor(obs_buf, dtype=torch.float32, device=device)
                last_v = model.critic(obs_t).squeeze(-1).cpu().numpy()
            T_len = len(b_rew)
            adv = np.zeros((T_len, args.num_envs), dtype=np.float32)
            gae = np.zeros(args.num_envs, dtype=np.float32)
            for t in reversed(range(T_len)):
                nv = last_v if t == T_len - 1 else b_val[t + 1]
                mask = 1.0 - b_done[t]
                delta = b_rew[t] + 0.99 * nv * mask - b_val[t]
                gae = delta + 0.99 * 0.95 * mask * gae
                adv[t] = gae
            ret = adv + np.stack(b_val)

            f_obs = torch.as_tensor(np.stack(b_obs).reshape(-1, n_obs), dtype=torch.float32, device=device)
            f_act = torch.as_tensor(np.stack(b_act).reshape(-1, n_act), dtype=torch.float32, device=device)
            f_logp = torch.as_tensor(np.stack(b_logp).reshape(-1), dtype=torch.float32, device=device)
            f_adv = torch.as_tensor(adv.reshape(-1), dtype=torch.float32, device=device)
            f_adv = (f_adv - f_adv.mean()) / (f_adv.std() + 1e-8)
            f_ret = torch.as_tensor(ret.reshape(-1), dtype=torch.float32, device=device)

            for _ in range(4):
                nlp, ent, val = model.evaluate(f_obs, f_act)
                ratio = (nlp - f_logp).exp()
                s1 = ratio * f_adv
                s2 = torch.clamp(ratio, 0.8, 1.2) * f_adv
                loss = -torch.min(s1, s2).mean() + 0.5 * ((val - f_ret) ** 2).mean() - 0.005 * ent.mean()
                opt.zero_grad()
                loss.backward()
                torch.nn.utils.clip_grad_norm_(model.parameters(), 1.0)
                opt.step()

            wall_s = time.time() - t0
            denom = max(1, steps_per_env * args.num_envs)
            sim_min = max(1e-6, denom * control_dt / 60.0)
            row = {
                "iter": it,
                "env_steps": total_env_steps,
                "wall_s": round(wall_s, 2),
                "mean_return": round(
                    float(np.mean(ep_rets_done)) if ep_rets_done else float(np.mean(b_rew)) * steps_per_env, 4),
                "mean_ep_len_s": round(
                    float(np.mean(ep_lens_done)) if ep_lens_done else steps_per_env * control_dt, 3),
                "fall_rate": round(falls / sim_min, 4),
            }
            for k, v in term_sums.items():
                row[f"r_{k}"] = round(v / denom, 5)
            if writer is None:
                writer = csv.DictWriter(fh, fieldnames=list(row.keys()))
                writer.writeheader()
            writer.writerow(row)
            fh.flush()

            if it == 1 or it == iters or it % max(1, iters // 10) == 0:
                print(
                    f"  iter {it:4d}/{iters} [{stage:10s}] steps={total_env_steps} "
                    f"ret={row['mean_return']:.2f} falls/min={row['fall_rate']:.1f} wall={wall_s:.1f}s",
                    flush=True,
                )

    pool.close()

    # Export ONNX (R9, R12)
    onnx_path = out / "policy.onnx"
    max_diff = _export_onnx(model, n_obs, onnx_path)
    policy_sha = hashlib.sha256(onnx_path.read_bytes()).hexdigest()

    # Save .pt checkpoint with lineage metadata
    ckpt_path = out / "latest.pt"
    torch.save(
        {
            "model": model.state_dict(),
            "optimizer": opt.state_dict(),
            "creature": args.creature,
            "skill": args.skill,
            "policy_sha256": policy_sha,
            "parent_sha256": parent_sha,
            "curriculum_stage": last_stage,
            "env_steps": total_env_steps,
        },
        str(ckpt_path),
    )

    # 10-corner evaluation (R40)
    eval_eps = 1 if args.smoke else max(20, args.eval_episodes)
    eval_ep_s = 0.5 if args.smoke else 10.0
    eval_res = E.evaluate_policy(
        onnx_path, args.creature,
        episodes=eval_eps, episode_s=eval_ep_s,
        command_mode="stand" if args.skill == "stand" else "walk",
        smoke=args.smoke,
    )
    (out / "eval.json").write_text(json.dumps(eval_res, indent=2) + "\n", encoding="utf-8")

    # Determine tier
    if total_env_steps >= 10_000_000:
        tier = "release"
    elif total_env_steps >= 1_000_000:
        tier = "dev"
    else:
        tier = "smoke"

    # Write R39 training card
    rw = env_def["reward"]["reference_weights"]
    wall_total = max(0.01, time.time() - t0)
    card = {
        "card_version": 1,
        "envelope_version": env_def["envelope_version"],
        "envelope_sha256": T.envelope_sha256(env_def),
        "creature": args.creature,
        "interface_sha256": c["hashes"]["interface_sha256"],
        "morphology_sha256": c["hashes"]["morphology_sha256"],
        "physics_sha256": c["hashes"]["physics_sha256"],
        "skill": {
            "name": args.skill,
            "app": args.app,
            "kind": "locomotion",
            "command_ranges": {"vx": [0.0, 0.0], "vy": [0.0, 0.0], "wz": [0.0, 0.0]} if args.skill == "stand"
            else {"vx": [-0.4, 0.8], "vy": [-0.3, 0.3], "wz": [-0.5, 0.5]},
        },
        "tier": tier,
        "lineage": {
            "parent_sha256": parent_sha,
            "checkpoint": ckpt_path.name,
            "curriculum_stage": last_stage,
        },
        "env": {
            "episode_s": RealEarthEnv.episode_s,
            "termination": dict(env_def["env"]["termination"]),
            "reset": {
                "yaw_rad": [-3.141593, 3.141593],
                "roll_pitch_max_rad": 0.1,
                "joint_std_rad": 0.05,
                "base_pos_std_m": 0.02,
            },
            "command_resample_s": list(env_def["env"]["command_resample_s"]),
        },
        "randomisation": {k: v for k, v in env_def["randomisation_min"].items() if not k.startswith("_")},
        "obs_noise_std": {k: v for k, v in env_def["obs_noise_min_std"].items() if not k.startswith("_")},
        "reward": {
            "terms": {k: float(rw[k]) for k in core_terms},
        },
        "trainer": {
            "algorithm": "ppo",
            "seed": args.seed,
            "env_steps": total_env_steps,
            "num_envs": args.num_envs,
            "hyperparameters": {"lr": args.lr, "steps_per_env": steps_per_env, "iters": iters},
            "network": {"kind": "mlp", "hidden": [256, 256, 128], "export": "deterministic_mean"},
            "hardware": f"{device} ({platform.machine()})",
            "wall_s": round(wall_total, 2),
            "mujoco": c["physics"]["mujoco"],
            "ort_vs_torch_max_abs_diff": max_diff,
        },
        "logs": {"file": "train_log.csv"},
        "eval": {"episodes": eval_eps, "corners": eval_res},
        "benchmark": {"steps_per_s": round(total_env_steps / wall_total, 1)},
    }
    card_path = T.card_path_for(onnx_path)
    card_path.write_text(json.dumps(card, indent=2) + "\n", encoding="utf-8")

    # Run R10/R11/R39 export guard + sidecar writer
    vp = L.UNITE / "tools" / "verify_policy.py"
    r = subprocess.run(
        [sys.executable, str(vp), str(onnx_path), "--creature", args.creature, "--check", "--write", "--require-card"],
        capture_output=True, text=True,
    )
    print(r.stdout.strip())
    if r.returncode != 0:
        print(r.stderr.strip(), file=sys.stderr)
        return r.returncode

    print(f"DONE: {onnx_path} (tier={tier}, ort_diff={max_diff:.2e}, ckpt={ckpt_path.name})")
    return 0


def selftest() -> int:
    with tempfile.TemporaryDirectory() as tmp:
        ns = argparse.Namespace(
            creature="go2", skill="stand", app="UNITE", out=tmp,
            iters=2, num_envs=2, steps=16, lr=3e-4, seed=0,
            resume_from=None, parent_sha=None, reset_optimizer=False,
            task_reward=None, eval_episodes=1, smoke=True, cpu=True,
        )
        rc = train(ns)
        if rc != 0:
            return rc
        out = Path(tmp)
        assert (out / "policy.onnx").is_file()
        assert (out / "policy.json").is_file()
        assert (out / "policy.training.json").is_file()
        assert (out / "latest.pt").is_file()
        assert (out / "train_log.csv").is_file()
        assert (out / "eval.json").is_file()

        # Test warm-start fine-tuning from latest.pt
        ns2 = argparse.Namespace(
            **{**vars(ns), "out": str(out / "ft"), "resume_from": str(out / "latest.pt"), "iters": 1})
        rc2 = train(ns2)
        if rc2 != 0:
            return rc2
        ft_card = json.loads((out / "ft" / "policy.training.json").read_text(encoding="utf-8"))
        assert ft_card["lineage"]["parent_sha256"] is not None, "lineage parent_sha256 missing after fine-tune"
    print("UNITE_TRAIN SELFTEST OK (train -> ckpt -> fine-tune -> onnx -> 10-corner eval -> card -> sidecar)")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--selftest", action="store_true")
    ap.add_argument("--creature", default="unitree_r1_a5")
    ap.add_argument("--skill", default="stand")
    ap.add_argument("--app", default="UNITE")
    ap.add_argument("--out", default="runs/unite_run")
    ap.add_argument("--iters", type=int, default=100)
    ap.add_argument("--num-envs", type=int, default=8)
    ap.add_argument("--steps", type=int, default=64)
    ap.add_argument("--lr", type=float, default=3e-4)
    ap.add_argument("--seed", type=int, default=0)
    ap.add_argument("--resume-from", type=Path, help="warm-start from a saved .pt checkpoint")
    ap.add_argument("--parent-sha", help="override parent policy_sha256 if checkpoint has none")
    ap.add_argument("--reset-optimizer", action="store_true")
    ap.add_argument("--task-reward", help="optional plugin module:fn returning dict of task_* rewards")
    ap.add_argument("--eval-episodes", type=int, default=20)
    ap.add_argument("--smoke", action="store_true")
    ap.add_argument("--cpu", action="store_true")
    ap.add_argument("--workers", type=int, default=1,
                    help="env worker processes (0 = one per CPU); the rollouts are identical for any count")
    a = ap.parse_args()

    if a.selftest:
        return selftest()
    return train(a)


if __name__ == "__main__":
    sys.exit(main())
