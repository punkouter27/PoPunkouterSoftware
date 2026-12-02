"""The footwork env on the GPU: MuJoCo Warp 4.0.0, thousands of two-R1 arenas in one batch (same contract as env.py).

    uv run --no-project --python 3.12 --with mujoco==4.1.0 --with mujoco-warp==4.1.0 --with numpy==2.5.5 \
        --with torch==2.14.1+cu130 --extra-index-url https://download.pytorch.org/whl/cu130 \
        --index-strategy unsafe-best-match python gpu_ppo.py ...

Same physics and the same rules as the CPU env (env.py), batched:
  * Physics: MuJoCo Warp 4.0.0 (mujoco-warp == the contract's MuJoCo 4.0.0, R17), on env.py's arena
    (env.build_arena_spec: the contract's option, two R1s red_/blue_ attached from UNITE's creature.xml) with the host
    floor made batch-friendly (below). One world = one arena = two robots; the opponent is never observed.
  * Terrain (R37 terrain_slope_max_deg, terrain_rough_max_m). MuJoCo Warp 4.0.0's heightfield collision does not
    reproduce CPU MuJoCo on sloped/tall heightfields (measured: 9-948 mm deepest-contact error, growing with height) and
    is ~8x slower, and per-world changes to static geoms are not seen by its collision. So terrain lives in per-world
    DATA instead: the host "floor" (a plane, priority 2, condim 3) on a mocap body tilted per world by 0-8 deg in a
    random heading, plus a field of low boxes (thresholds, cables, mats) on a second mocap body, tilted the same way,
    shifted/yawed per world and sunk so 0-3 cm stands proud. All primitive contacts: GPU == CPU MuJoCo exactly
    (tests/test_gpu_env.py). env.py keeps the heightfield; both cover the same envelope ranges.
  * R37 (everything else): env.ranges() / env.obs_noise_std() (the envelope's own ranges). Per robot: body mass scale,
    payload, CoM offset, kp, kd, motor strength, joint friction, armature (MuJoCo Warp per-world model fields, then
    set_const), encoder bias, gyro bias, latency (a per-substep delay line), pushes. Per arena: friction and terrain.
  * R36: 20 s episodes, timeout = truncation, the fall rule over the floor under the pelvis, reset noise inside the
    limits, a fallen robot re-spawned alone >= 1.2 m from the other facing it, commands every U(4, 10) s (20 % stand).
  * R38: the ten core terms at the reference weights, returned per robot.
  * Observation: ObsTorch, the 131 floats role-ordered by the contract's slot rules (tests: == role_obs.py to 1e-5).
One difference from env.py, recorded in the card: terrain, friction, latency, biases and pushes are re-drawn at the
moment a robot/arena resets, but the body/actuator draws (mass, inertia, CoM, payload, kp, kd, motor strength, joint
friction, armature) need set_const over the whole batch, so a reset robot's new body draw is queued and applied with
everyone else's every CONST_EVERY policy steps (0.5 s): it runs up to 0.5 s on its previous (equally valid) draw.
"""

from __future__ import annotations

import math

import mujoco
import mujoco_warp as mjw
import numpy as np
import torch
import warp as wp

import contract
import env as E

N_BUMPS = 48  # low boxes in the roughness field
BUMP_FIELD_M = 5.0  # they cover +-5 m around the arena centre (the pair spawns within +-1.5 m, re-spawns within +-3 m)
CONST_EVERY = 25  # policy steps between batched body/actuator re-draws (set_const for the whole batch)
NACON_PER_WORLD = 200
NJMAX_PER_WORLD = 1000
GPU_NOTE = (
    "GPU env (MuJoCo Warp 4.0.0): terrain = per-world tilted floor plane (slope) + low boxes (roughness) "
    "on mocap bodies; "
    f"body/actuator re-draws batched every {CONST_EVERY} policy steps"
)


def build_gpu_arena_spec(iface, rough_max: float, seed: int = 0) -> mujoco.MjSpec:
    """env.py's arena with the floor as a mocap plane and the roughness as a mocap field of low boxes."""
    rng = np.random.default_rng(seed)
    spec = E.build_arena_spec(iface)
    old = spec.geom("floor")
    contact = dict(
        priority=int(old.priority),
        condim=int(old.condim),
        friction=list(old.friction),
        solref=list(old.solref),
        solimp=list(old.solimp),
    )
    spec.delete(old)
    spec.delete(spec.hfields[0])
    plane = spec.worldbody.add_body(name="terrain_plane", mocap=True)
    plane.add_geom(name="floor", type=mujoco.mjtGeom.mjGEOM_PLANE, size=[0, 0, 0.05], **contact)
    rough = spec.worldbody.add_body(name="terrain_rough", mocap=True)
    for k in range(N_BUMPS):
        x, y = rng.uniform(-BUMP_FIELD_M, BUMP_FIELD_M, 2)
        a = rng.uniform(0, math.pi)
        rough.add_geom(
            name=f"floor_bump_{k}",
            type=mujoco.mjtGeom.mjGEOM_BOX,
            pos=[x, y, rough_max / 2],
            size=[rng.uniform(0.05, 0.6), rng.uniform(0.02, 0.15), rough_max / 2],
            quat=[math.cos(a / 2), 0, 0, math.sin(a / 2)],
            **contact,
        )
    return spec


def quat_rotate(q: torch.Tensor, v: torch.Tensor) -> torch.Tensor:
    """R(q) v, batched, MuJoCo quaternions (w, x, y, z)."""
    w, xyz = q[..., :1], q[..., 1:]
    t = 2.0 * torch.cross(xyz, v, dim=-1)
    return v + w * t + torch.cross(xyz, t, dim=-1)


def quat_mul(a: torch.Tensor, b: torch.Tensor) -> torch.Tensor:
    aw, ax, ay, az = a.unbind(-1)
    bw, bx, by, bz = b.unbind(-1)
    return torch.stack(
        [
            aw * bw - ax * bx - ay * by - az * bz,
            aw * bx + ax * bw + ay * bz - az * by,
            aw * by - ax * bz + ay * bw + az * bx,
            aw * bz + ax * by - ay * bx + az * bw,
        ],
        -1,
    )


def quat_mul_conj_vec(q: torch.Tensor, v: torch.Tensor) -> torch.Tensor:
    """R(q)^T v for MuJoCo quaternions (w, x, y, z), batched; matches role_obs.quat_to_mat(q).T @ v (incl. 2/|q|^2)."""
    w, x, y, z = q.unbind(-1)
    n = w * w + x * x + y * y + z * z
    s = torch.where(n < 1e-12, torch.zeros_like(n), 2.0 / n)
    r00, r01, r02 = 1 - s * (y * y + z * z), s * (x * y - z * w), s * (x * z + y * w)
    r10, r11, r12 = s * (x * y + z * w), 1 - s * (x * x + z * z), s * (y * z - x * w)
    r20, r21, r22 = s * (x * z - y * w), s * (y * z + x * w), 1 - s * (x * x + y * y)
    vx, vy, vz = v.unbind(-1)
    return torch.stack(
        [r00 * vx + r10 * vy + r20 * vz, r01 * vx + r11 * vy + r21 * vz, r02 * vx + r12 * vy + r22 * vz], -1
    )


class ObsTorch:
    """The 131 observation, batched in torch, from the contract's slot rules (the same rules as role_obs.RoleObs)."""

    def __init__(self, iface, device):
        self.iface = iface
        self.mask = torch.as_tensor(iface.mask, dtype=torch.float64, device=device)
        self.default = torch.as_tensor(iface.default, dtype=torch.float64, device=device)
        self.slots = iface.slots
        # UNITE v3: the contract's 8 morphology descriptors (replaced the v2 one-hot), times the slot scale
        self.morph = torch.as_tensor(iface.morphology_desc, dtype=torch.float64, device=device)
        self.gravity = torch.tensor([0.0, 0.0, -1.0], dtype=torch.float64, device=device)

    def build(self, q, dq, quat, w, prev_action, command, phase) -> torch.Tensor:
        """q, dq: (B, 28) raw joint values per ROLE (masked roles ignored); quat (B, 4) w,x,y,z; w (B, 3) body ang vel;
        prev_action (B, 28) raw; command (B, 3); phase (B,) in [0, 1). Computed in float64, returned float32."""
        B = q.shape[0]
        out = torch.zeros(B, self.iface.n_obs, dtype=torch.float32, device=q.device)
        m = self.mask
        sl = self.slots

        def put(name, v):
            st, sz, _ = sl[name]
            out[:, st : st + sz] = v.to(torch.float32)

        sc = lambda name: sl[name][2]  # noqa: E731  (every slot times its contract scale, as role_obs.py does)
        put("joint_pos_rel", (q.double() - self.default) * m * sc("joint_pos_rel"))
        put("joint_vel", dq.double() * m * sc("joint_vel"))
        put("prev_action", prev_action.double() * m * sc("prev_action"))
        put("base_ang_vel", w.double() * sc("base_ang_vel"))
        put("projected_gravity", quat_mul_conj_vec(quat.double(), self.gravity.expand(B, 3)) * sc("projected_gravity"))
        put("velocity_commands", command.double() * sc("velocity_commands"))
        moving = command.double().norm(dim=-1) >= 0.1
        two_pi_p = 2 * math.pi * phase.double()
        put(
            "gait_phase",
            torch.stack([torch.sin(two_pi_p), torch.cos(two_pi_p)], -1) * moving[:, None] * sc("gait_phase"),
        )
        put("role_mask", self.mask.expand(B, -1))
        put("morphology_desc", self.morph.expand(B, -1) * sc("morphology_desc"))
        return out


class GpuVecEnv:
    """num_worlds arenas x 2 robots = num_envs agents. reset() -> obs (A, 131) on the device; step(actions (A, 28)) ->
    (obs, reward, terms (A, 10), terminated, truncated, final_obs), resetting done robots itself (like env.VecEnv)."""

    def __init__(self, num_worlds: int, seed: int = 0, device: str = "cuda", randomise: bool = True, obs_noise=True):
        self.iface = iface = contract.interface()
        self.envl = envl = contract.load_envelope()
        E.check_reset_limits(envl)
        self.dev = torch.device(device)
        self.gen = torch.Generator(device=self.dev).manual_seed(seed)
        self.randomise, self.obs_noise = randomise, obs_noise
        self.difficulty = 1.0  # gpu_ppo.py --curriculum-minutes ramps this 0 -> 1; obs noise always stays full
        self.R = E.ranges(envl)
        self.noise = E.obs_noise_std(envl)
        rew = envl["reward"]
        assert set(rew["core_terms"]) == set(E.CORE_TERMS)
        self.w = {k: float(rew["reference_weights"][k]) for k in E.CORE_TERMS}
        term = envl["env"]["termination"]
        self.fall_height_frac = float(term["fall_height_frac"])
        self.fall_upright_min = float(term["fall_upright_min"])
        self.resample_s = [float(x) for x in envl["env"]["command_resample_s"]]
        self.rough_max = float(self.R["terrain_rough_max_m"][1])

        # indices and base parameters from one CPU arena (env.Robot): the robots are attached identically
        cpu = E.Arena(E.EnvConfig(randomise=False, obs_noise=False), iface, envl)
        rb = self.cpu_robots = cpu.robots
        self.m = m = build_gpu_arena_spec(iface, self.rough_max, seed).compile()
        for r in rb:  # same bodies/joints/actuators at the same indices as env.py's arena (the floor moved last)
            assert mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_BODY, r.prefix + iface.root_body) == r.pelvis
            assert all(
                mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_ACTUATOR, r.prefix + iface.actuator[i]) == r.act_id[i]
                for i in r.mapped
            )
        self.W = num_worlds
        self.A = self.num_envs = 2 * num_worlds
        mjd = mujoco.MjData(m)
        for r in rb:
            mjd.qpos[r.q0 : r.q0 + r.nq] = r.home
        mujoco.mj_forward(m, mjd)
        batched = (
            "body_mass body_inertia body_ipos body_subtreemass body_invweight0 dof_frictionloss dof_armature "
            "dof_invweight0 geom_friction actuator_gainprm actuator_biasprm actuator_forcerange actuator_acc0"
        ).split()
        self.mw = mjw.put_model(m, batch_sizes={f: num_worlds for f in batched})
        self.dw = mjw.put_data(m, mjd, nworld=num_worlds, naconmax=num_worlds * NACON_PER_WORLD, njmax=NJMAX_PER_WORLD)
        T = wp.to_torch  # zero-copy views of MuJoCo Warp's device arrays
        self.qpos, self.qvel, self.ctrl = T(self.dw.qpos), T(self.dw.qvel), T(self.dw.ctrl)
        self.qacc_ws = T(self.dw.qacc_warmstart)
        self.act_force, self.xmat = T(self.dw.actuator_force), T(self.dw.xmat)
        self.mocap_pos, self.mocap_quat = T(self.dw.mocap_pos), T(self.dw.mocap_quat)
        self.f_mass, self.f_inertia, self.f_ipos = T(self.mw.body_mass), T(self.mw.body_inertia), T(self.mw.body_ipos)
        self.f_fl, self.f_arm = T(self.mw.dof_frictionloss), T(self.mw.dof_armature)
        self.f_gfric = T(self.mw.geom_friction)
        self.f_gain, self.f_bias = T(self.mw.actuator_gainprm), T(self.mw.actuator_biasprm)
        self.f_frange = T(self.mw.actuator_forcerange)
        self.base = {
            k: v.clone()
            for k, v in dict(
                mass=self.f_mass,
                inertia=self.f_inertia,
                ipos=self.f_ipos,
                fl=self.f_fl,
                arm=self.f_arm,
                gain=self.f_gain,
                bias=self.f_bias,
                frange=self.f_frange,
                gfric=self.f_gfric,
            ).items()
        }
        self.terrain_geoms = torch.as_tensor(
            [g for g in range(m.ngeom) if m.body_mocapid[m.geom_bodyid[g]] >= 0], dtype=torch.long, device=self.dev
        )
        self.plane_mocap = int(m.body_mocapid[mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_BODY, "terrain_plane")])
        self.rough_mocap = int(m.body_mocapid[mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_BODY, "terrain_rough")])

        d = self.dev
        L = lambda x: torch.as_tensor(np.asarray(x), dtype=torch.long, device=d)  # noqa: E731
        self.qadr = torch.stack([L(r.qadr) for r in rb])  # (2, 28)
        self.vadr = torch.stack([L(r.vadr) for r in rb])
        self.act_id = torch.stack([L(r.act_id) for r in rb])
        self.mapped = L(rb[0].mapped)
        self.q0 = [int(r.q0) for r in rb]
        self.v0 = [int(r.v0) for r in rb]
        self.nq_robot = rb[0].nq
        self.pelvis = [int(r.pelvis) for r in rb]
        self.torso = [int(r.torso) for r in rb]
        self.bodies = [L(r.bodies) for r in rb]
        self.hinge = [L(r.hinge_dofs) for r in rb]
        self.acts = [L(r.actuators) for r in rb]
        self.home = torch.stack([torch.as_tensor(r.home, device=d) for r in rb]).double()  # (2, nq_robot)
        self.home_z = float(rb[0].home_z)
        self.inv_limit = torch.as_tensor(rb[0].inv_limit, dtype=torch.float64, device=d)
        f64 = lambda x: torch.as_tensor(np.asarray(x, dtype=np.float64), device=d)  # noqa: E731
        i = iface
        self.default, self.scale = f64(i.default), f64(i.action_scale)
        self.soft_lo, self.soft_hi = f64(i.soft_lo), f64(i.soft_hi)
        self.mask = f64(i.mask)
        self.clip = i.action_clip
        self.obs = ObsTorch(i, d)
        self.ep_steps = int(round(E.EPISODE_S / i.control_dt))
        self.gait_period = float(contract.APP["gait_period_s"])
        cr = contract.APP["command_ranges"]
        self.cmd_lo = torch.tensor([cr["vx"][0], cr["vy"][0], cr["wz"][0]], device=d)
        self.cmd_hi = torch.tensor([cr["vx"][1], cr["vy"][1], cr["wz"][1]], device=d)
        self.max_lat = int(round(self.R["action_latency_ms"][1] / (1000.0 * i.timestep)))
        self.ring = self.max_lat + 1

        A, W, n = self.A, self.W, i.n_roles
        f32 = lambda *s: torch.zeros(*s, dtype=torch.float32, device=d)  # noqa: E731
        self.normal = torch.zeros(W, 3, dtype=torch.float64, device=d)
        self.normal[:, 2] = 1.0
        self.proud = f32(W)
        self.t, self.next_cmd, self.next_push, self.push_max = f32(A), f32(A), f32(A), f32(A)
        self.steps = torch.zeros(A, dtype=torch.long, device=d)
        self.prev_action = f32(A, n)
        self.command = f32(A, 3)
        self.enc_bias = f32(A, n)
        self.gyro_bias = f32(A, 3)
        self.latency = torch.zeros(A, dtype=torch.long, device=d)
        self.delay = torch.zeros(self.ring, A, n, dtype=torch.float64, device=d)
        self.head = 0
        self.pending = torch.zeros(A, dtype=torch.bool, device=d)
        self.policy_steps = 0

    # ------------------------------------------------------------------------------------------ randomness
    def _u(self, lo, hi, *shape):
        return lo + (hi - lo) * torch.rand(*shape, generator=self.gen, device=self.dev)

    def _param(self, key, nominal, *shape):
        if self.randomise:
            lo, hi = self.R[key]
            d = self.difficulty  # curriculum: the envelope range shrunk toward nominal (1.0 = the full envelope)
            if d < 1.0:
                lo, hi = nominal + d * (lo - nominal), nominal + d * (hi - nominal)
            return self._u(lo, hi, *shape)
        return torch.full(shape, float(nominal), device=self.dev)

    # ------------------------------------------------------------------------------------------ terrain
    def plane_z(self, w: torch.Tensor, x: torch.Tensor, y: torch.Tensor) -> torch.Tensor:
        """Height of world w's floor plane at (x, y) (the plane passes through the origin)."""
        nrm = self.normal[w]
        return -(nrm[:, 0] * x + nrm[:, 1] * y) / nrm[:, 2]

    def _terrain(self, worlds: torch.Tensor):
        n = worlds.numel()
        slope = torch.deg2rad(self._param("terrain_slope_max_deg", 0.0, n).double())
        heading = self._u(-math.pi, math.pi, n).double()
        half = slope / 2
        tilt = torch.stack(
            [
                torch.cos(half),
                -torch.sin(heading) * torch.sin(half),
                torch.cos(heading) * torch.sin(half),
                torch.zeros_like(half),
            ],
            -1,
        )  # rotation of `slope` about the horizontal axis perpendicular to `heading`
        nrm = quat_rotate(tilt, torch.tensor([0.0, 0.0, 1.0], dtype=torch.float64, device=self.dev).expand(n, 3))
        self.normal[worlds] = nrm
        proud = self._param("terrain_rough_max_m", 0.0, n).double()  # 0..3 cm of the bumps above the plane
        self.proud[worlds] = proud.float()
        yaw = self._u(-math.pi, math.pi, n).double() / 2
        yq = torch.stack([torch.cos(yaw), torch.zeros_like(yaw), torch.zeros_like(yaw), torch.sin(yaw)], -1)
        shift = torch.stack(
            [
                self._u(-1.0, 1.0, n).double(),
                self._u(-1.0, 1.0, n).double(),
                torch.zeros(n, dtype=torch.float64, device=self.dev),
            ],
            -1,
        )
        mq = self.mocap_quat
        mp = self.mocap_pos
        mq[worlds, self.plane_mocap] = tilt.to(mq.dtype)
        mp[worlds, self.plane_mocap] = 0.0
        mq[worlds, self.rough_mocap] = quat_mul(tilt, yq).to(mq.dtype)
        sink = self.rough_max - proud
        mp[worlds, self.rough_mocap] = (quat_rotate(tilt, shift) - sink[:, None] * nrm).to(mp.dtype)
        fr = self.base["gfric"][worlds].clone()
        fr[:, self.terrain_geoms, 0] = self._param("floor_friction", E.NOMINAL["floor_friction"], n)[:, None]
        self.f_gfric[worlds] = fr

    # ------------------------------------------------------------------------------------------ resets
    def _draw_cheap(self, agents: torch.Tensor):
        """Per robot, no set_const needed: encoder bias, gyro bias, latency, push strength (applied at once)."""
        n = agents.numel()
        if n == 0:
            return
        self.enc_bias[agents] = self._param("joint_offset_rad", 0.0, n, self.iface.n_roles)
        self.gyro_bias[agents] = self._param("imu_gyro_bias_rad_s", 0.0, n, 3)
        lat = self._param("action_latency_ms", E.NOMINAL["action_latency_ms"], n)
        self.latency[agents] = torch.round(lat / (1000.0 * self.iface.timestep)).long().clamp(0, self.max_lat)
        self.push_max[agents] = self._param("push_max_mps", 0.0, n)

    def _draw_bodies(self, agents: torch.Tensor):
        """Per robot, needs set_const (the caller's): mass, inertia, payload, CoM, kp, kd, motor strength, joint
        friction, armature. Each robot's own bodies/actuators/dofs only, from the base model."""
        b = self.base
        for k in (0, 1):
            w = agents[agents % 2 == k] // 2
            n = w.numel()
            if n == 0:
                continue
            bod, tor, act, hd = self.bodies[k], self.torso[k], self.acts[k], self.hinge[k]
            W_ = w[:, None]
            s = self._param("body_mass_scale", 1.0, n, bod.numel())
            mass = b["mass"][W_, bod] * s
            inert = b["inertia"][W_, bod] * s[..., None]
            self.f_mass[W_, bod], self.f_inertia[W_, bod] = mass, inert
            m0 = self.f_mass[w, tor].clone()
            m1 = (m0 + self._param("base_payload_kg", 0.0, n)).clamp_min(0.1)
            self.f_mass[w, tor] = m1
            self.f_inertia[w, tor] = self.f_inertia[w, tor] * (m1 / m0)[:, None]
            self.f_ipos[w, tor] = b["ipos"][w, tor] + self._param("com_offset_m", 0.0, n, 3)
            kp = self._param("kp_scale", 1.0, n, act.numel())
            kd = self._param("kd_scale", 1.0, n, act.numel())
            self.f_gain[W_, act, 0] = b["gain"][W_, act, 0] * kp
            self.f_bias[W_, act, 1] = b["bias"][W_, act, 1] * kp
            self.f_bias[W_, act, 2] = b["bias"][W_, act, 2] * kd
            self.f_frange[W_, act] = (
                b["frange"][W_, act] * self._param("motor_strength_scale", 1.0, n, act.numel())[..., None]
            )
            self.f_fl[W_, hd] = b["fl"][W_, hd] * self._param("joint_friction_scale", 1.0, n, hd.numel())
            self.f_arm[W_, hd] = b["arm"][W_, hd] * self._param("armature_scale", 1.0, n, hd.numel())

    def _set_const(self):
        mjw.set_const(self.mw, self.dw)

    def _flush_bodies(self):
        """Apply every queued body/actuator draw, then one set_const for the whole batch."""
        ag = self.pending.nonzero().squeeze(-1)
        if ag.numel():
            self._draw_bodies(ag)
            self._set_const()
            self.pending[:] = False

    def _resample_command(self, ag: torch.Tensor):
        n = ag.numel()
        if n == 0:
            return
        c = self.cmd_lo + (self.cmd_hi - self.cmd_lo) * torch.rand(n, 3, generator=self.gen, device=self.dev)
        c[torch.rand(n, generator=self.gen, device=self.dev) < E.STAND_SHARE] = 0.0
        self.command[ag] = c
        self.next_cmd[ag] = self.t[ag] + self._u(*self.resample_s, n)

    def _place(self, ag: torch.Tensor, x, y, yaw):
        """Agents ag at (x, y) facing yaw, env.py's reset noise, standing on their world's floor (+ the bumps)."""
        n = ag.numel()
        if n == 0:
            return
        w, k = ag // 2, ag % 2
        rp = self._u(-E.RESET["roll_pitch_max_rad"], E.RESET["roll_pitch_max_rad"], n, 2).double()
        q = self.home[k].clone()
        yaw = yaw.double()
        cr, sr = torch.cos(rp[:, 0] / 2), torch.sin(rp[:, 0] / 2)
        cp, sp = torch.cos(rp[:, 1] / 2), torch.sin(rp[:, 1] / 2)
        cy, sy = torch.cos(yaw / 2), torch.sin(yaw / 2)
        q[:, 3] = cr * cp * cy + sr * sp * sy
        q[:, 4] = sr * cp * cy - cr * sp * sy
        q[:, 5] = cr * sp * cy + sr * cp * sy
        q[:, 6] = cr * cp * sy - sr * sp * cy
        std = E.RESET["base_pos_std_m"]
        g = dict(generator=self.gen, device=self.dev, dtype=torch.float64)
        q[:, 0] = x.double() + std * torch.randn(n, **g)
        q[:, 1] = y.double() + std * torch.randn(n, **g)
        ground = self.plane_z(w, q[:, 0], q[:, 1]) + self.proud[w].double()
        q[:, 2] = self.home_z + ground + 0.01 + std * torch.randn(n, **g)
        q[:, 7:] += E.RESET["joint_std_rad"] * torch.randn(n, self.nq_robot - 7, **g)
        for kk in (0, 1):
            sel = k == kk
            if sel.any():
                ws, q0, v0 = w[sel], self.q0[kk], self.v0[kk]
                self.qpos[ws, q0 : q0 + self.nq_robot] = q[sel].to(self.qpos.dtype)
                self.qvel[ws, v0 : v0 + self.nq_robot - 1] = 0.0
                self.qacc_ws[ws, v0 : v0 + self.nq_robot - 1] = 0.0
        self.t[ag] = 0.0
        self.steps[ag] = 0
        self.prev_action[ag] = 0.0
        self.delay[:, ag] = self.default
        self._resample_command(ag)
        lo, hi = self.R["push_interval_s"]
        self.next_push[ag] = self._u(lo, hi, n)

    def _reset_worlds(self, worlds: torch.Tensor):
        """Both robots of these arenas: new terrain/friction/draws, the pair facing each other across the centre."""
        n = worlds.numel()
        if n == 0:
            return
        self._terrain(worlds)
        agents = torch.cat([2 * worlds, 2 * worlds + 1])
        self._draw_cheap(agents)
        self.pending[agents] = True  # body/actuator draws: batched with set_const (CONST_EVERY)
        lo, hi = [float(v) for v in self.envl["env"]["reset"]["yaw_rad"]]
        axis = self._u(lo, hi, n)
        gap = self._u(*E.SPAWN_GAP_M, n)
        c, s = torch.cos(axis), torch.sin(axis)
        for k in (0, 1):
            sign = -1.0 if k == 0 else 1.0
            yaw = axis + (0.0 if k == 0 else math.pi) + self._u(-E.FACE_JITTER_RAD, E.FACE_JITTER_RAD, n)
            self._place(2 * worlds + k, sign * 0.5 * gap * c, sign * 0.5 * gap * s, yaw)

    def _respawn(self, ag: torch.Tensor):
        """A lone fallen/timed-out robot: a free spot >= 1.2 m (+0.3) from the other robot, facing it."""
        n = ag.numel()
        if n == 0:
            return
        self._draw_cheap(ag)
        self.pending[ag] = True
        w, k = ag // 2, ag % 2
        qp = self.qpos.view(self.W, -1)
        oq0 = torch.as_tensor(self.q0, device=self.dev)[1 - k]
        ox, oy = qp[w, oq0].float(), qp[w, oq0 + 1].float()
        x, y = self._u(-3.0, 3.0, n), self._u(-3.0, 3.0, n)
        for _ in range(8):
            close = torch.hypot(x - ox, y - oy) < E.RESPAWN_MIN_GAP_M + 0.3
            if not close.any():
                break
            x = torch.where(close, self._u(-3.0, 3.0, n), x)
            y = torch.where(close, self._u(-3.0, 3.0, n), y)
        yaw = torch.atan2(oy - y, ox - x) + self._u(-E.FACE_JITTER_RAD, E.FACE_JITTER_RAD, n)
        self._place(ag, x, y, yaw)

    # ------------------------------------------------------------------------------------------ state + obs
    def _state(self):
        """Per agent: role q, dq (A, 28), pelvis quat (A, 4), body ang vel (A, 3), world lin vel (A, 3), x, y, z."""
        W, n = self.W, self.iface.n_roles
        qp = self.qpos.view(W, -1).double()
        qv = self.qvel.view(W, -1).double()
        q = torch.stack([qp[:, self.qadr[k].clamp_min(0)] for k in (0, 1)], 1).view(-1, n) * self.mask
        dq = torch.stack([qv[:, self.vadr[k].clamp_min(0)] for k in (0, 1)], 1).view(-1, n) * self.mask
        base = torch.stack([qp[:, self.q0[k] : self.q0[k] + 7] for k in (0, 1)], 1).view(-1, 7)
        vb = torch.stack([qv[:, self.v0[k] : self.v0[k] + 6] for k in (0, 1)], 1).view(-1, 6)
        return q, dq, base[:, 3:7], vb[:, 3:6], vb[:, 0:3], base[:, 0], base[:, 1], base[:, 2]

    def _observe(self, q, dq, quat, w):
        q = q + self.enc_bias.double()
        w = w + self.gyro_bias.double()
        g = dict(generator=self.gen, device=self.dev, dtype=torch.float64)
        if self.obs_noise:
            s = self.noise
            q = q + s["joint_pos_rel"] * torch.randn(q.shape, **g)
            dq = dq + s["joint_vel"] * torch.randn(dq.shape, **g)
            w = w + s["base_ang_vel"] * torch.randn(w.shape, **g)
        obs = self.obs.build(q, dq, quat, w, self.prev_action, self.command, (self.t / self.gait_period) % 1.0)
        if self.obs_noise:
            st, sz, sc = self.iface.slots["projected_gravity"]
            obs[:, st : st + sz] += (self.noise["projected_gravity"] * sc * torch.randn(obs.shape[0], sz, **g)).float()
        return obs

    def reset(self) -> torch.Tensor:
        self._reset_worlds(torch.arange(self.W, device=self.dev))
        self._flush_bodies()
        mjw.forward(self.mw, self.dw)
        q, dq, quat, w, *_ = self._state()
        return self._observe(q, dq, quat, w)

    # ------------------------------------------------------------------------------------------ step
    def step(self, actions: torch.Tensor):
        i = self.iface
        A, W, n = self.A, self.W, i.n_roles
        a = actions.to(self.dev, torch.float64).view(A, n) * self.mask  # masked roles: no actuator, PD-held
        target = (self.default + a.clamp(*self.clip) * self.scale).clamp(self.soft_lo, self.soft_hi) * self.mask + (
            self.default * (1 - self.mask)
        )
        peak = torch.zeros(A, dtype=torch.float64, device=self.dev)
        ctrl = self.ctrl.view(W, -1)
        ar = torch.arange(A, device=self.dev)
        mi = self.mapped
        for _ in range(i.decimation):  # 50 Hz policy; latency = a per-substep delay line (0-25 ms, 5 ms steps)
            self.head = (self.head + 1) % self.ring
            self.delay[self.head] = target
            app = self.delay[(self.head - self.latency) % self.ring, ar].view(W, 2, n)
            for k in (0, 1):
                ctrl[:, self.act_id[k][mi]] = app[:, k][:, mi].to(ctrl.dtype)
            mjw.step(self.mw, self.dw)
            f = self.act_force.view(W, -1)
            fk = torch.stack([f[:, self.act_id[k][mi]] for k in (0, 1)], 1).view(A, -1).double().abs()
            peak = torch.maximum(peak, (fk * self.inv_limit).amax(-1))
        self.t += i.control_dt
        self.steps += 1

        push = (self.push_max > 0) & (self.t >= self.next_push)
        if push.any():  # pushes: a velocity change on the pelvis, per robot
            ag = push.nonzero().squeeze(-1)
            m_ = ag.numel()
            ang = self._u(-math.pi, math.pi, m_)
            v = self._u(0.0, 1.0, m_) * self.push_max[ag]
            qv = self.qvel.view(W, -1)
            for kk in (0, 1):
                sel = (ag % 2) == kk
                if sel.any():
                    ws, v0 = ag[sel] // 2, self.v0[kk]
                    qv[ws, v0] += (v[sel] * torch.cos(ang[sel])).to(qv.dtype)
                    qv[ws, v0 + 1] += (v[sel] * torch.sin(ang[sel])).to(qv.dtype)
            lo, hi = self.R["push_interval_s"]
            self.next_push[ag] = self.t[ag] + self._u(lo, hi, m_)
        self._resample_command((self.t >= self.next_cmd).nonzero().squeeze(-1))

        # outcome (env.Arena._outcome, batched)
        q, dq, quat, wb, vw, x, y, z = self._state()
        g = quat_mul_conj_vec(quat, self.obs.gravity.expand(A, 3))
        xm = self.xmat.view(W, -1, 9)
        R = torch.stack([xm[:, self.pelvis[k]] for k in (0, 1)], 1).view(A, 3, 3).double()
        yaw = torch.atan2(R[:, 1, 0], R[:, 0, 0])
        c, s = torch.cos(yaw), torch.sin(yaw)
        vh = torch.stack([c * vw[:, 0] + s * vw[:, 1], -s * vw[:, 0] + c * vw[:, 1]], -1)
        wz = (R @ wb.unsqueeze(-1)).squeeze(-1)[:, 2]
        wi = torch.arange(W, device=self.dev).repeat_interleave(2)
        height = z - self.plane_z(wi, x, y)
        fallen = (height < self.fall_height_frac * self.home_z) | (g[:, 2].abs() < self.fall_upright_min)
        past = ((q[:, mi] < self.soft_lo[mi]) | (q[:, mi] > self.soft_hi[mi])).sum(-1)
        cmd = self.command.double()
        lin_err = (vh - cmd[:, :2]).norm(dim=-1)
        f = self.act_force.view(W, -1)
        forces = torch.stack([f[:, self.act_id[k][mi]] for k in (0, 1)], 1).view(A, -1).double()
        w = self.w
        terms = torch.stack(
            [
                torch.full((A,), w["alive"], device=self.dev, dtype=torch.float64),
                w["track_lin_vel_xy"] * torch.exp(-(lin_err**2) / 0.25),
                w["track_ang_vel_z"] * torch.exp(-((wz - cmd[:, 2]) ** 2) / 0.25),
                w["upright"] * g[:, 2].abs().clamp(0.0, 1.0),
                w["ang_vel_xy"] * (wb[:, 0] ** 2 + wb[:, 1] ** 2),
                w["action_l2"] * (a**2).sum(-1),
                w["action_rate"] * ((a - self.prev_action.double()) ** 2).sum(-1),
                w["torque_l2"] * (forces**2).sum(-1),
                w["joint_limit"] * past.double(),
                w["fall"] * fallen.double(),
            ],
            -1,
        )
        self.prev_action = a.float()  # the raw policy output (slot rule)
        qv = self.qvel.view(W, -1)
        nan = (
            ~torch.isfinite(self.qpos.view(W, -1)).all(-1)
            | ~torch.isfinite(qv).all(-1)
            | (qv.nan_to_num(nan=1e9).abs().amax(-1) >= E.MAX_QVEL)
        ).repeat_interleave(2)
        fallen = fallen | nan
        off = torch.maximum(x.abs(), y.abs()) > E.FIELD_LIMIT_M
        trunc = ((self.steps >= self.ep_steps) | off) & ~fallen
        terms = torch.nan_to_num(terms, nan=0.0)
        terms = torch.where(nan.unsqueeze(-1), torch.zeros_like(terms), terms)
        terms[:, -1] = torch.where(nan, torch.full_like(terms[:, -1], w["fall"]), terms[:, -1])
        # +-inf too, not just NaN: torch's nan_to_num(0.0) leaves inf as +-3.4e38, which once drove the network's
        # weights to NaN 94 minutes into a run (env.py already maps +-inf to 0)
        obs = self._observe(q, dq, quat, wb).nan_to_num(0.0, posinf=0.0, neginf=0.0)
        reward = terms.sum(-1).clamp(-E.REWARD_CLIP, E.REWARD_CLIP).float()
        final = obs.clone()
        self.peak_torque_frac = peak
        done = fallen | trunc
        if done.any():  # both robots of an arena done -> a fresh arena; otherwise the done robot alone
            both = done.view(W, 2).all(-1) | nan.view(W, 2).any(-1)
            worlds = both.nonzero().squeeze(-1)
            lone = (done & ~both.repeat_interleave(2)).nonzero().squeeze(-1)
            self._reset_worlds(worlds)
            self._respawn(lone)
            q, dq, quat, wb, *_ = self._state()  # straight from qpos/qvel: the next mjw.step does the kinematics
            obs = torch.where(done[:, None], self._observe(q, dq, quat, wb), obs)
        self.policy_steps += 1
        if self.policy_steps % CONST_EVERY == 0:
            self._flush_bodies()
        return obs, reward, terms.float(), fallen, trunc, final
