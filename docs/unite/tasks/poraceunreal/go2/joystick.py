"""Go2 joystick locomotion (R0/R1/R2). Ported from mujoco_playground go1/joystick.py.
Changes: Go2 scene with 4 pooled cubes (robot slices Q/V), optional falling-cube disturbance, DR hooks in randomize.py.
Obs 'state' (48): local_linvel 3, gyro 3, gravity 3, qpos-default 12, qvel 12, last_act 12, command 3.
"""

from typing import Any

import jax
import jax.numpy as jp
import numpy as np
from ml_collections import config_dict
from mujoco import mjx
from mujoco.mjx._src import math
from mujoco_playground._src import mjx_env

import reward_config
from go2 import constants as C
from go2.base import Go2Env, Q, V


def default_config() -> config_dict.ConfigDict:
    pen = reward_config.penalties()  # torque^2, joint vel^2, action rate, foot slip: data/reward_config.json
    return config_dict.create(
        ctrl_dt=C.CTRL_DT,
        sim_dt=C.SIM_DT,
        episode_length=1000,
        action_repeat=1,
        action_scale=C.ACTION_SCALE,
        soft_joint_pos_limit_factor=0.95,
        noise_config=config_dict.create(
            level=1.0, scales=config_dict.create(joint_pos=0.03, joint_vel=1.5, gyro=0.2, gravity=0.05, linvel=0.1)
        ),
        reward_config=config_dict.create(
            scales=config_dict.create(
                tracking_lin_vel=1.0,
                tracking_ang_vel=0.5,
                lin_vel_z=-0.5,
                ang_vel_xy=-0.05,
                orientation=-5.0,
                dof_pos_limits=-1.0,
                pose=0.5,
                termination=-1.0,
                stand_still=-1.0,
                torques=-0.0002,
                action_rate=pen["action_rate_sq"],
                energy=-0.001,
                feet_clearance=-2.0,
                feet_height=-0.2,
                feet_slip=pen["foot_slip"],
                torque_sq=pen["torque_sq"],
                joint_ang_vel_sq=pen["joint_ang_vel_sq"],
                feet_air_time=0.1,
                progress=0.0,
            ),
            tracking_sigma=0.25,
            sigma_speed_scale=False,
            max_foot_height=0.1,
        ),
        pert_config=config_dict.create(
            enable=False, velocity_kick=[0.0, 3.0], kick_durations=[0.05, 0.2], kick_wait_times=[1.0, 3.0]
        ),
        cube_config=config_dict.create(enable=False, wait_times=[1.0, 3.0], drop_height=1.0, xy_jitter=0.15),
        # Slopes (banked turns, F.8) without touching the scene: gravity is tilted per env by a per-body force at the COM,
        # m_b * 9.81 * (g_dir - (0,0,-1)), which is exactly a floor tilted the other way. The gravity obs uses g_dir, so
        # the policy sees what the IMU reports on a real slope. The tilt ramps toward a new target every hold_times.
        tilt_config=config_dict.create(enable=False, max_deg=17.0, p_flat=0.25, rate_deg=20.0, hold_times=[2.0, 6.0]),
        # Commands are sampled uniformly in [lo, a]; lo defaults to -a (symmetric). A racing policy uses a fast forward
        # range with a modest reverse, e.g. a=[3.0, 0.8, 1.2], lo=[-1.0, -0.8, -1.2].
        command_config=config_dict.create(a=[1.5, 0.8, 1.2], lo=[-1.5, -0.8, -1.2], b=[0.9, 0.25, 0.5]),
        # Steeplechase (E.3): scene_xml = scene_steeple.xml (static obstacle field, make_steeple.py). Spawns anywhere in
        # the field, lifted so the feet start above the tallest obstacle; the robot drops onto whatever is under it.
        # p_outer > 0 puts that share of spawns on the ring r in [outer_r, spawn_half], where the obstacles are full height
        # (make_steeple.py grades them by distance from the centre); 0 keeps the uniform square, bit for bit.
        scene_xml="",
        terrain_config=config_dict.create(enable=False, spawn_half=12.0, spawn_lift=0.1, p_outer=0.0, outer_r=8.0),
        impl="warp",
        naconmax=20 * 8192,
        njmax=128,  # full-collision model: a fallen dog has ~25 contacts; 4-8/env (go1 feet-only) drops contacts and bodies sink through the floor
    )


class Joystick(Go2Env):
    def __init__(
        self,
        config: config_dict.ConfigDict | None = None,
        config_overrides: dict[str, str | int | list[Any]] | None = None,
    ):
        # a fresh default per instance: config_overrides mutate the dict, so it must not be shared
        config = default_config() if config is None else config
        super().__init__(config=config, config_overrides=config_overrides)
        self._init_q = jp.array(self._mj_model.keyframe("home").qpos)
        self._default_pose = jp.array(self._mj_model.keyframe("home").qpos[Q])
        self._lowers, self._uppers = self.mj_model.jnt_range[1:13].T
        self._soft_lowers = self._lowers * self._config.soft_joint_pos_limit_factor
        self._soft_uppers = self._uppers * self._config.soft_joint_pos_limit_factor
        self._torso_body_id = self._mj_model.body(C.ROOT_BODY).id
        self._torso_mass = self._mj_model.body_subtreemass[self._torso_body_id]
        self._feet_site_id = np.array([self._mj_model.site(n).id for n in C.FEET_SITES])
        adr = []
        for s in C.FEET_LINVEL_SENSOR:
            sid = self._mj_model.sensor(s).id
            a = self._mj_model.sensor_adr[sid]
            adr.append(list(range(a, a + self._mj_model.sensor_dim[sid])))
        self._foot_linvel_sensor_adr = jp.array(adr)
        self._cmd_a = jp.array(self._config.command_config.a)
        self._cmd_lo = jp.array(self._config.command_config.lo)
        self._cmd_b = jp.array(self._config.command_config.b)
        self._cube_park = jp.array(C.CUBE_PARK_QPOS)
        self._robot_body_ids = jp.array(
            [b for b in range(self._mj_model.nbody) if self._mj_model.body_rootid[b] == self._torso_body_id]
        )

    def reset(self, rng: jax.Array) -> mjx_env.State:
        qpos = self._init_q
        qvel = jp.zeros(self.mjx_model.nv)
        rng, key = jax.random.split(rng)
        tc = self._config.terrain_config
        half = tc.spawn_half if tc.enable else 0.5
        xy = jax.random.uniform(key, (2,), minval=-half, maxval=half)
        if tc.enable and tc.p_outer > 0:
            rng, k1, k2, k3 = jax.random.split(rng, 4)
            r = jax.random.uniform(k1, minval=tc.outer_r, maxval=half)
            th = jax.random.uniform(k2, minval=-jp.pi, maxval=jp.pi)
            xy = jp.where(jax.random.uniform(k3) < tc.p_outer, jp.array([r * jp.cos(th), r * jp.sin(th)]), xy)
        qpos = qpos.at[0:2].set(qpos[0:2] + xy)
        if tc.enable:
            qpos = qpos.at[2].add(tc.spawn_lift)
        rng, key = jax.random.split(rng)
        yaw = jax.random.uniform(key, (1,), minval=-3.14, maxval=3.14)
        qpos = qpos.at[3:7].set(math.quat_mul(qpos[3:7], math.axis_angle_to_quat(jp.array([0, 0, 1]), yaw)))
        rng, key = jax.random.split(rng)
        qvel = qvel.at[0:6].set(jax.random.uniform(key, (6,), minval=-0.5, maxval=0.5))
        data = mjx_env.make_data(
            self.mj_model,
            qpos=qpos,
            qvel=qvel,
            ctrl=qpos[Q],
            impl=self.mjx_model.impl.value,
            naconmax=self._config.naconmax,
            njmax=self._config.njmax,
        )
        data = mjx.forward(self.mjx_model, data)

        rng, k1, k2, k3, k4, k5, k6, k7, k8 = jax.random.split(rng, 9)
        tilt = self._sample_tilt(k7)
        pc = self._config.pert_config
        pert_duration_seconds = jax.random.uniform(k2, minval=pc.kick_durations[0], maxval=pc.kick_durations[1])
        info = {
            "rng": rng,
            "command": jax.random.uniform(k5, shape=(3,), minval=self._cmd_lo, maxval=self._cmd_a),
            "steps_until_next_cmd": jp.round(jax.random.exponential(k4) * 5.0 / self.dt).astype(jp.int32),
            "last_act": jp.zeros(self.mjx_model.nu),
            "last_last_act": jp.zeros(self.mjx_model.nu),
            "feet_air_time": jp.zeros(4),
            "last_contact": jp.zeros(4, dtype=bool),
            "swing_peak": jp.zeros(4),
            "steps_until_next_pert": jp.round(
                jax.random.uniform(k1, minval=pc.kick_wait_times[0], maxval=pc.kick_wait_times[1]) / self.dt
            ).astype(jp.int32),
            "pert_duration_seconds": pert_duration_seconds,
            "pert_duration": jp.round(pert_duration_seconds / self.dt).astype(jp.int32),
            "steps_since_last_pert": 0,
            "pert_steps": 0,
            "pert_dir": jp.zeros(3),
            "pert_mag": jax.random.uniform(k3, minval=pc.velocity_kick[0], maxval=pc.velocity_kick[1]),
            "steps_until_next_cube": self._sample_cube_wait(k6),
            "next_cube": 0,
            "tilt": tilt,
            "tilt_target": tilt,
            "steps_until_next_tilt": self._sample_tilt_hold(k8),
        }
        metrics = {f"reward/{k}": jp.zeros(()) for k in self._config.reward_config.scales.keys()}
        metrics["swing_peak"] = jp.zeros(())
        metrics["nan_resets"] = jp.zeros(())
        obs = self._get_obs(data, info)
        reward, done = jp.zeros(2)
        return mjx_env.State(data, obs, reward, done, metrics, info)

    def _sample_cube_wait(self, key):
        cc = self._config.cube_config
        return jp.round(jax.random.uniform(key, minval=cc.wait_times[0], maxval=cc.wait_times[1]) / self.dt).astype(
            jp.int32
        )

    def _maybe_drop_cube(self, state: mjx_env.State) -> mjx_env.State:
        """Every 1-3 s, park the next pooled cube `drop_height` above the base (zero velocity) so it falls on the robot."""
        cc = self._config.cube_config
        fire = state.info["steps_until_next_cube"] <= 0
        state.info["rng"], k1, k2 = jax.random.split(state.info["rng"], 3)
        base = state.data.qpos[0:3]
        xy = base[:2] + jax.random.uniform(k1, (2,), minval=-cc.xy_jitter, maxval=cc.xy_jitter)
        cube_q = jp.concatenate([xy, base[2:3] + cc.drop_height, jp.array([1.0, 0.0, 0.0, 0.0])])
        k = state.info["next_cube"]
        qadr = C.NQ_ROBOT + 7 * k
        vadr = C.NV_ROBOT + 6 * k
        qpos = jax.lax.dynamic_update_slice(state.data.qpos, cube_q, (qadr,))
        qvel = jax.lax.dynamic_update_slice(state.data.qvel, jp.zeros(6), (vadr,))
        data = state.data.replace(
            qpos=jp.where(fire, qpos, state.data.qpos), qvel=jp.where(fire, qvel, state.data.qvel)
        )
        state.info["next_cube"] = jp.where(fire, (k + 1) % C.NUM_CUBES, k)
        state.info["steps_until_next_cube"] = jp.where(
            fire, self._sample_cube_wait(k2), state.info["steps_until_next_cube"] - 1
        )
        return state.replace(data=data)

    def _sample_tilt(self, key):
        """Tilt vector (radians): magnitude U(0, max_deg), uniform direction; exactly flat with probability p_flat."""
        tc = self._config.tilt_config
        k1, k2, k3 = jax.random.split(key, 3)
        mag = jax.random.uniform(k1, maxval=jp.deg2rad(tc.max_deg)) * (jax.random.uniform(k3) >= tc.p_flat)
        az = jax.random.uniform(k2, maxval=2 * jp.pi)
        return mag * jp.array([jp.cos(az), jp.sin(az)]) * tc.enable

    def _sample_tilt_hold(self, key):
        tc = self._config.tilt_config
        return jp.round(jax.random.uniform(key, minval=tc.hold_times[0], maxval=tc.hold_times[1]) / self.dt).astype(
            jp.int32
        )

    @staticmethod
    def gravity_dir(tilt):
        """Unit gravity in the floor frame for a floor tilted by |tilt| rad, falling toward tilt/|tilt| (downhill)."""
        a = jp.linalg.norm(tilt)
        u = tilt / jp.maximum(a, 1e-9)
        return jp.array([jp.sin(a) * u[0], jp.sin(a) * u[1], -jp.cos(a)])

    def _update_tilt(self, state: mjx_env.State) -> mjx_env.State:
        tc = self._config.tilt_config
        state.info["rng"], k1, k2 = jax.random.split(state.info["rng"], 3)
        due = state.info["steps_until_next_tilt"] <= 0
        state.info["tilt_target"] = jp.where(due, self._sample_tilt(k1), state.info["tilt_target"])
        state.info["steps_until_next_tilt"] = jp.where(
            due, self._sample_tilt_hold(k2), state.info["steps_until_next_tilt"] - 1
        )
        d = state.info["tilt_target"] - state.info["tilt"]
        step = jp.deg2rad(tc.rate_deg) * self.dt
        state.info["tilt"] = state.info["tilt"] + d * jp.minimum(1.0, step / jp.maximum(jp.linalg.norm(d), 1e-9))
        return state

    def step(self, state: mjx_env.State, action: jax.Array) -> mjx_env.State:
        if self._config.pert_config.enable:
            state = self._maybe_apply_perturbation(state)
        if self._config.cube_config.enable:
            state = self._maybe_drop_cube(state)
        if self._config.tilt_config.enable:
            # The kick above rewrites xfrc_applied every step (zeros between kicks), so the tilt is added on top, not accumulated.
            state = self._update_tilt(state)
            base = state.data.xfrc_applied if self._config.pert_config.enable else jp.zeros((self.mjx_model.nbody, 6))
            dg = 9.81 * (self.gravity_dir(state.info["tilt"]) - jp.array([0.0, 0.0, -1.0]))
            f = self.mjx_model.body_mass[self._robot_body_ids][:, None] * dg  # per-env masses under DR
            state = state.replace(data=state.data.replace(xfrc_applied=base.at[self._robot_body_ids, :3].add(f)))
        motor_targets = self._default_pose + action * self._config.action_scale
        data = mjx_env.step(self.mjx_model, state.data, motor_targets, self.n_substeps)

        contact = jp.array([data.sensordata[self._mj_model.sensor_adr[s]] > 0 for s in self._feet_floor_found_sensor])
        contact_filt = contact | state.info["last_contact"]
        first_contact = (state.info["feet_air_time"] > 0.0) * contact_filt
        state.info["feet_air_time"] += self.dt
        p_fz = data.site_xpos[self._feet_site_id][..., -1]
        state.info["swing_peak"] = jp.maximum(state.info["swing_peak"], p_fz)

        obs = self._get_obs(data, state.info)
        done = self._get_termination(data)
        rewards = self._get_reward(data, action, state.info, done, first_contact, contact)
        rewards = {k: v * self._config.reward_config.scales[k] for k, v in rewards.items()}
        reward = jp.clip(sum(rewards.values()) * self.dt, 0.0, 10000.0)
        # Solver blow-ups (iterations=1) leave NaN in a few envs per 1e6 steps; a NaN fall check never terminates and
        # poisons the obs normalizer. Terminate + sanitize so the autoreset wrapper swaps the env back to its reset state.
        bad = self.blown_up(data)
        done = done | bad
        obs = self.clean_obs(obs)
        reward = jp.where(bad, 0.0, reward)
        rewards = {k: jp.nan_to_num(v) for k, v in rewards.items()}

        state.info["last_last_act"] = state.info["last_act"]
        state.info["last_act"] = action
        state.info["steps_until_next_cmd"] -= 1
        state.info["rng"], k1, k2 = jax.random.split(state.info["rng"], 3)
        state.info["command"] = jp.where(
            state.info["steps_until_next_cmd"] <= 0,
            self.sample_command(k1, state.info["command"]),
            state.info["command"],
        )
        state.info["steps_until_next_cmd"] = jp.where(
            done | (state.info["steps_until_next_cmd"] <= 0),
            jp.round(jax.random.exponential(k2) * 5.0 / self.dt).astype(jp.int32),
            state.info["steps_until_next_cmd"],
        )
        state.info["feet_air_time"] *= ~contact
        state.info["last_contact"] = contact
        state.info["swing_peak"] *= ~contact
        for k, v in rewards.items():
            state.metrics[f"reward/{k}"] = v
        state.metrics["swing_peak"] = jp.nan_to_num(jp.mean(state.info["swing_peak"]))
        state.metrics["nan_resets"] = bad.astype(jp.float32)
        return state.replace(data=data, obs=obs, reward=reward, done=done.astype(reward.dtype))

    def _get_termination(self, data: mjx.Data) -> jax.Array:
        return self.get_upvector(data)[-1] < 0.0

    def _get_obs(self, data: mjx.Data, info: dict[str, Any]) -> dict[str, jax.Array]:
        ns = self._config.noise_config.scales
        gyro, gravity = self.get_gyro(data), self.get_gravity(data, self.gravity_dir(info["tilt"]))
        joint_angles, joint_vel, linvel = data.qpos[Q], data.qvel[V], self.get_local_linvel(data)
        state = jp.hstack(
            [
                self.noisy(info, linvel, ns.linvel),
                self.noisy(info, gyro, ns.gyro),
                self.noisy(info, gravity, ns.gravity),
                self.noisy(info, joint_angles, ns.joint_pos) - self._default_pose,
                self.noisy(info, joint_vel, ns.joint_vel),
                info["last_act"],
                info["command"],
            ]
        )
        privileged_state = jp.hstack(
            [
                state,
                gyro,
                self.get_accelerometer(data),
                gravity,
                linvel,
                self.get_global_angvel(data),
                joint_angles - self._default_pose,
                joint_vel,
                data.actuator_force,
                info["last_contact"],
                data.sensordata[self._foot_linvel_sensor_adr].ravel(),
                info["feet_air_time"],
                data.xfrc_applied[self._torso_body_id, :3],
                info["steps_since_last_pert"] >= info["steps_until_next_pert"],
            ]
        )
        return {"state": state, "privileged_state": privileged_state}

    def _get_reward(self, data, action, info, done, first_contact, contact):
        sig = self._config.reward_config.tracking_sigma
        cmd = info["command"]
        cmd_norm = jp.linalg.norm(cmd)
        local_vel, gyro = self.get_local_linvel(data), self.get_gyro(data)
        up = self.get_upvector(data)
        qpos, qvel, torques = data.qpos[Q], data.qvel[V], data.actuator_force
        feet_vel = data.sensordata[self._foot_linvel_sensor_adr]
        vel_xy = feet_vel[..., :2]
        foot_z = data.site_xpos[self._feet_site_id][..., -1]
        max_h = self._config.reward_config.max_foot_height
        return {
            # Tolerance grows with the commanded speed when sigma_speed_scale is on: sigma * max(1, |cmd_xy|)^2. With a fixed
            # sigma of 0.25, running at 1.4 m/s on a 3 m/s command scores 4e-5, the same as standing still, so the policy
            # learns to brace instead of run (the "freeze" above 1.3 m/s). Relative tolerance rewards partial progress.
            "tracking_lin_vel": jp.exp(
                -jp.sum(jp.square(cmd[:2] - local_vel[:2]))
                / (
                    sig
                    * jp.where(
                        self._config.reward_config.sigma_speed_scale,
                        jp.square(jp.maximum(1.0, jp.linalg.norm(cmd[:2]))),
                        1.0,
                    )
                )
            ),
            "tracking_ang_vel": jp.exp(-jp.square(cmd[2] - gyro[2]) / sig),
            "lin_vel_z": jp.square(self.get_global_linvel(data)[2]),
            "ang_vel_xy": jp.sum(jp.square(self.get_global_angvel(data)[:2])),
            "orientation": jp.sum(jp.square(up[:2])),
            "stand_still": jp.sum(jp.abs(qpos - self._default_pose)) * (cmd_norm < 0.01),
            "termination": done,
            "pose": jp.exp(-jp.sum(jp.square(qpos - self._default_pose) * jp.array([1.0, 1.0, 0.1] * 4))),
            "torques": jp.sqrt(jp.sum(jp.square(torques))) + jp.sum(jp.abs(torques)),
            "action_rate": jp.sum(jp.square(action - info["last_act"])),
            "torque_sq": jp.sum(jp.square(torques)),
            "joint_ang_vel_sq": jp.sum(jp.square(qvel)),
            "energy": jp.sum(jp.abs(qvel) * jp.abs(torques)),
            "feet_slip": jp.sum(jp.sum(jp.square(vel_xy), axis=-1) * contact) * (cmd_norm > 0.01),
            "feet_clearance": jp.sum(jp.abs(foot_z - max_h) * jp.sqrt(jp.linalg.norm(vel_xy, axis=-1))),
            "feet_height": jp.sum(jp.square(info["swing_peak"] / max_h - 1.0) * first_contact) * (cmd_norm > 0.01),
            "feet_air_time": jp.sum((info["feet_air_time"] - 0.1) * first_contact) * (cmd_norm > 0.01),
            # Fraction of the commanded planar speed actually made along the command (0..1). Unlike the Gaussian tracking
            # term it still has a slope when the robot is far below the command, so slowing down on rough ground costs
            # reward (steeplechase s1 learned to creep, then stood still). Off (scale 0) except with --steeple.
            "progress": jp.clip(jp.dot(local_vel[:2], cmd[:2]) / jp.maximum(jp.sum(jp.square(cmd[:2])), 0.01), 0.0, 1.0)
            * (jp.linalg.norm(cmd[:2]) > 0.1),
            "dof_pos_limits": jp.sum(
                -jp.clip(qpos - self._soft_lowers, None, 0.0) + jp.clip(qpos - self._soft_uppers, 0.0, None)
            ),
        }

    def _maybe_apply_perturbation(self, state: mjx_env.State) -> mjx_env.State:
        def gen_dir(rng):
            angle = jax.random.uniform(rng, minval=0.0, maxval=jp.pi * 2)
            return jp.array([jp.cos(angle), jp.sin(angle), 0.0])

        def apply_pert(state):
            t = state.info["pert_steps"] * self.dt
            u_t = 0.5 * jp.sin(jp.pi * t / state.info["pert_duration_seconds"])
            force = u_t * self._torso_mass * state.info["pert_mag"] / state.info["pert_duration_seconds"]
            xfrc = jp.zeros((self.mjx_model.nbody, 6)).at[self._torso_body_id, :3].set(force * state.info["pert_dir"])
            state = state.replace(data=state.data.replace(xfrc_applied=xfrc))
            state.info["steps_since_last_pert"] = jp.where(
                state.info["pert_steps"] >= state.info["pert_duration"], 0, state.info["steps_since_last_pert"]
            )
            state.info["pert_steps"] += 1
            return state

        def wait(state):
            state.info["rng"], rng = jax.random.split(state.info["rng"])
            state.info["steps_since_last_pert"] += 1
            due = state.info["steps_since_last_pert"] >= state.info["steps_until_next_pert"]
            state.info["pert_steps"] = jp.where(due, 0, state.info["pert_steps"])
            state.info["pert_dir"] = jp.where(due, gen_dir(rng), state.info["pert_dir"])
            return state.replace(data=state.data.replace(xfrc_applied=jp.zeros((self.mjx_model.nbody, 6))))

        return jax.lax.cond(
            state.info["steps_since_last_pert"] >= state.info["steps_until_next_pert"], apply_pert, wait, state
        )

    def sample_command(self, rng: jax.Array, x_k: jax.Array) -> jax.Array:
        rng, y_rng, w_rng, z_rng = jax.random.split(rng, 4)
        y_k = jax.random.uniform(y_rng, shape=(3,), minval=self._cmd_lo, maxval=self._cmd_a)
        z_k = jax.random.bernoulli(z_rng, self._cmd_b, shape=(3,))
        w_k = jax.random.bernoulli(w_rng, 0.5, shape=(3,))
        return x_k - w_k * (x_k - y_k * z_k)
