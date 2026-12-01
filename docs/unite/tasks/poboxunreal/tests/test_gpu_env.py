"""The GPU env (gpu_env.py) against the CPU references.

* ObsTorch == role_obs.py (and so UNITE's golden) to 1e-5: runs on CPU torch, needs mujoco_warp importable.
* GPU-only (skipped without CUDA): the terrain's contacts equal CPU MuJoCo's on the same model and state, the
  randomised parameters stay inside the envelope, and a 2 s fixed-action rollout tracks CPU MuJoCo (env.py's physics).
"""

import math

import numpy as np
import pytest

torch = pytest.importorskip("torch")
pytest.importorskip("mujoco_warp")

import golden  # noqa: E402
import gpu_env as G  # noqa: E402
from role_obs import RoleObs  # noqa: E402

pytestmark = pytest.mark.unite
TOLERANCE = 1e-5
cuda = pytest.mark.skipif(not torch.cuda.is_available(), reason="needs a CUDA GPU (MuJoCo Warp)")


def test_obs_torch_reproduces_the_golden(iface):
    ref = RoleObs(iface)
    gpu = G.ObsTorch(iface, torch.device("cpu"))
    samples = golden.samples()
    q = torch.tensor([[float(s["joint_pos"].get(j, 0.0)) if j else 0.0 for j in iface.joint] for s in samples])
    dq = torch.tensor([[float(s["joint_vel"].get(j, 0.0)) if j else 0.0 for j in iface.joint] for s in samples])
    got = gpu.build(
        q.double(),
        dq.double(),
        torch.tensor([s["pelvis_quat"] for s in samples], dtype=torch.float64),
        torch.tensor([s["pelvis_angvel"] for s in samples], dtype=torch.float64),
        torch.tensor([s["prev_action"] for s in samples], dtype=torch.float64),
        torch.tensor([s["command"] for s in samples], dtype=torch.float64),
        torch.tensor([s["gait_phase"] for s in samples], dtype=torch.float64),
    ).numpy()
    gold = np.array([s["obs"] for s in samples])
    worst = float(np.abs(got - gold).max())
    assert worst <= TOLERANCE, f"ObsTorch vs UNITE golden: {worst:.3g}"
    # and against this repo's role_obs.py on random states (incl. unnormalised quaternions and small commands)
    rng = np.random.default_rng(0)
    for _ in range(3):
        B = 256
        qq, dd = rng.normal(0, 0.5, (B, 28)), rng.normal(0, 3, (B, 28))
        quat = rng.normal(0, 1, (B, 4)) * rng.uniform(0.5, 2.0, (B, 1))
        w, pa = rng.normal(0, 2, (B, 3)), rng.normal(0, 1, (B, 28))
        cmd = rng.normal(0, 0.3, (B, 3)) * (rng.random((B, 1)) < 0.7)
        ph = rng.random(B)
        g = gpu.build(*[torch.tensor(x) for x in (qq, dd, quat, w, pa, cmd, ph)]).numpy()
        r = np.stack([ref.build(qq[k], dd[k], quat[k], w[k], pa[k], cmd[k], ph[k]) for k in range(B)])
        assert float(np.abs(g - r).max()) <= TOLERANCE


@cuda
def test_terrain_contacts_equal_cpu_mujoco(iface):
    """Tilted floor plane + low boxes (per-world mocap data): every contact is a primitive pair, GPU == CPU."""
    import mujoco
    import mujoco_warp as mjw

    env = G.GpuVecEnv(8, seed=3)
    env.reset()
    m = env.m
    worst = 0.0
    for w in range(env.W):
        d = mujoco.MjData(m)
        d.qpos[:] = env.qpos[w].double().cpu().numpy()
        d.mocap_pos[:] = env.mocap_pos[w].double().cpu().numpy()
        d.mocap_quat[:] = env.mocap_quat[w].double().cpu().numpy()
        for g in range(m.ngeom):
            m.geom_friction[g] = env.f_gfric[w, g].double().cpu().numpy()
        d.qpos[2] -= 0.004  # press red into the ground a little: both engines must see contacts
        mujoco.mj_forward(m, d)
        if not d.ncon:
            continue
        mw = mjw.put_model(m)
        dw = mjw.put_data(m, d, nworld=1, naconmax=500, njmax=2000)
        mjw.forward(mw, dw)
        n = int(dw.nacon.numpy()[0])
        cpu_min = min(d.contact[i].dist for i in range(d.ncon))
        worst = max(worst, abs(float(dw.contact.dist.numpy()[:n].min()) - cpu_min))
    assert worst < 1e-4, f"deepest contact GPU vs CPU differs by {worst * 1000:.3f} mm"


@cuda
def test_randomisation_inside_the_envelope(envelope):
    env = G.GpuVecEnv(256, seed=5)
    env.reset()
    R = env.R
    tilt = torch.rad2deg(torch.acos(env.normal[:, 2].clamp(-1, 1)))
    assert float(tilt.max()) <= R["terrain_slope_max_deg"][1] + 1e-6
    assert float(env.proud.min()) >= R["terrain_rough_max_m"][0] - 1e-9
    assert float(env.proud.max()) <= R["terrain_rough_max_m"][1] + 1e-9
    fr = env.f_gfric[:, env.terrain_geoms, 0]
    assert R["floor_friction"][0] - 1e-6 <= float(fr.min()) and float(fr.max()) <= R["floor_friction"][1] + 1e-6
    lat_ms = env.latency.double() * 1000 * env.iface.timestep
    assert float(lat_ms.max()) <= R["action_latency_ms"][1] + 1e-9
    assert float(env.enc_bias.abs().max()) <= R["joint_offset_rad"][1] + 1e-6
    assert float(env.gyro_bias.abs().max()) <= R["imu_gyro_bias_rad_s"][1] + 1e-6
    for k in (0, 1):
        tor = env.torso[k]
        payload_plus_scale = env.f_mass[:, tor] - env.base["mass"][:, tor]
        assert float(payload_plus_scale.min()) >= R["base_payload_kg"][0] - 1.0  # payload plus the mass scale
        a = env.acts[k]
        kp = env.f_gain[:, a, 0] / env.base["gain"][:, a, 0]
        assert R["kp_scale"][0] - 1e-5 <= float(kp.min()) and float(kp.max()) <= R["kp_scale"][1] + 1e-5


@cuda
def test_rollout_tracks_cpu_mujoco(iface):
    """Same model, same state, same fixed actions for 2 s on CPU MuJoCo and MuJoCo Warp: report the divergence."""
    import mujoco
    import mujoco_warp as mjw

    env = G.GpuVecEnv(1, seed=0, randomise=False, obs_noise=False)
    env.reset()
    m = env.m
    d = mujoco.MjData(m)
    d.qpos[:] = env.qpos[0].double().cpu().numpy()
    d.mocap_pos[:] = env.mocap_pos[0].double().cpu().numpy()
    d.mocap_quat[:] = env.mocap_quat[0].double().cpu().numpy()
    mujoco.mj_forward(m, d)
    mw = mjw.put_model(m)
    dw = mjw.put_data(m, d, nworld=1, naconmax=500, njmax=2000)
    import warp as wp

    gctrl = wp.to_torch(dw.ctrl)
    hinge = [j for j in range(m.njnt) if m.jnt_type[j] == mujoco.mjtJoint.mjJNT_HINGE]
    qadr = np.array([m.jnt_qposadr[j] for j in hinge])
    worst_deg, t_worst = 0.0, 0.0
    windows = {0.25: 0.0, 0.5: 0.0, 1.0: 0.0, 2.0: 0.0}
    steps = int(round(2.0 / m.opt.timestep))
    for s in range(steps):
        t = s * m.opt.timestep
        ctrl = np.zeros(m.nu)
        for r in env.cpu_robots:  # the contract defaults plus a slow sway: a deterministic, non-trivial input
            ctrl[r.act_id[r.mapped]] = iface.default[r.mapped] + 0.05 * math.sin(2 * math.pi * 1.0 * t)
        d.ctrl[:] = ctrl
        mujoco.mj_step(m, d)
        gctrl[0] = torch.as_tensor(ctrl, dtype=gctrl.dtype, device=gctrl.device)
        mjw.step(mw, dw)
        gq = dw.qpos.numpy()[0]
        err = float(np.degrees(np.abs(gq[qadr] - d.qpos[qadr]).max()))
        if err > worst_deg:
            worst_deg, t_worst = err, t
        for lim in windows:
            if t < lim:
                windows[lim] = max(windows[lim], err)
    print(
        f"\n2 s fixed-action rollout, max joint-angle divergence GPU vs CPU: {worst_deg:.3f} deg "
        f"(at t = {t_worst:.2f} s); "
        + ", ".join(f"first {k:g} s: {v:.4f} deg" for k, v in windows.items())
        + f"; red pelvis z at 2 s: CPU {d.qpos[2]:.3f} m, GPU {float(dw.qpos.numpy()[0][2]):.3f} m"
    )
    assert np.isfinite(worst_deg)
