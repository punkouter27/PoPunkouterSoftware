"""Film one eval episode of a UNITE brain in a given corner, with annotations (MuJoCo offscreen render only).

Mirrors unite_eval.evaluate_policy for a single episode: same model build, corner perturbation, observation,
action mapping, push schedule and fall test. Writes an annotated GIF, a key-frame PNG and a small JSON summary.

    python film_corner.py --onnx X.onnx --label "stand v2.1" --skill stand --corner push --out DIR/name
"""
import argparse
import json
import math
import sys
from collections import deque
from pathlib import Path

import numpy as np

TOOLS = Path(__file__).resolve().parents[2] / "tools"  # docs/unite/tools
sys.path.insert(0, str(TOOLS))
import check_training as T  # noqa: E402
import role_obs as RO  # noqa: E402
import unite_eval as E  # noqa: E402
from render_brain import show_bare_bodies  # noqa: E402

FONT = None


def font(size):
    from PIL import ImageFont
    for f in ("C:/Windows/Fonts/segoeui.ttf", "C:/Windows/Fonts/arial.ttf"):
        try:
            return ImageFont.truetype(f, size)
        except OSError:
            pass
    return ImageFont.load_default()


def annotate(frame, lines, banner=None, banner_rgb=(200, 60, 40)):
    from PIL import Image, ImageDraw
    im = Image.fromarray(frame)
    dr = ImageDraw.Draw(im)
    f = font(15)
    y = 6
    for ln in lines:
        dr.rectangle([4, y - 1, 8 + dr.textlength(ln, font=f), y + 18], fill=(15, 20, 28))
        dr.text((6, y), ln, fill=(235, 238, 242), font=f)
        y += 21
    if banner:
        fb = font(22)
        w = dr.textlength(banner, font=fb)
        x = (im.width - w) / 2
        dr.rectangle([x - 8, im.height - 40, x + w + 8, im.height - 8], fill=banner_rgb)
        dr.text((x, im.height - 38), banner, fill=(255, 255, 255), font=fb)
    return np.asarray(im)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--onnx", required=True)
    ap.add_argument("--label", required=True)
    ap.add_argument("--skill", default="stand")
    ap.add_argument("--corner", default="nominal")
    ap.add_argument("--cmd", type=float, nargs=3)
    ap.add_argument("--seconds", type=float, default=10.0)
    ap.add_argument("--seed", type=int, default=7)
    ap.add_argument("--out", required=True)
    ap.add_argument("--width", type=int, default=480)
    ap.add_argument("--height", type=int, default=360)
    ap.add_argument("--fps", type=int, default=15)
    ap.add_argument("--heading", type=float, help="slope corner: downhill heading in degrees (overrides the draw)")
    ap.add_argument("--key-at", type=float, help="seconds: save this frame as the key PNG (default: mid/after event)")
    a = ap.parse_args()

    import mujoco
    import onnxruntime as ort

    creature = "unitree_r1_a5"
    env_def = T.load_envelope()
    spec = env_def["eval"]["corners"][a.corner]
    m, c = E._build_eval_model(creature)
    d = mujoco.MjData(m)
    ro = RO.RoleObs(c)
    jm = E._joint_maps(m, c)
    control_dt = float(c["physics"]["control_dt"])
    decimation = int(c["physics"]["decimation"])
    rng = np.random.default_rng(a.seed)
    cfg = E._apply_corner(m, m.geom_friction.copy(), m.body_mass.copy(), m.actuator_forcerange.copy(),
                          m.opt.gravity.copy(), spec, rng)
    if a.heading is not None and a.corner == "slope":
        g, rad, h = 9.81, math.radians(8.0), math.radians(a.heading)
        m.opt.gravity[:] = [g * math.sin(rad) * math.cos(h), g * math.sin(rad) * math.sin(h), -g * math.cos(rad)]
    show_bare_bodies(m)
    mujoco.mj_resetData(m, d)
    if m.nkey > 0:
        mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)
    home_z = float(d.qpos[2])
    fall_h = float(env_def["env"]["termination"]["fall_height_frac"]) * home_z
    fall_gz = float(env_def["env"]["termination"]["fall_upright_min"])
    noise_std = env_def["obs_noise_min_std"]
    for ri, qp in jm["qpos"].items():
        d.qpos[qp] = jm["default"][ri] + float(rng.normal(0.0, 0.02))
    if cfg["rough_m"] > 0:
        d.qpos[2] += float(rng.uniform(0.0, cfg["rough_m"]))
    mujoco.mj_forward(m, d)

    sess = ort.InferenceSession(a.onnx, providers=["CPUExecutionProvider"])
    inp = sess.get_inputs()[0].name
    delay = int(round(cfg["latency_ms"] / (control_dt * 1000.0)))
    prev_act = np.zeros(len(jm["roles"]), dtype=np.float32)
    q = deque([prev_act.copy() for _ in range(delay + 1)], maxlen=delay + 1)
    cmd = np.asarray(a.cmd, dtype=np.float64) if a.cmd else E.sample_command(a.skill, rng)
    push_every = max(1, int(round(5.0 / control_dt)))
    steps = int(round(a.seconds / control_dt))
    every = max(1, int(round(1.0 / (a.fps * control_dt))))

    renderer = mujoco.Renderer(m, a.height, a.width)
    cam = mujoco.MjvCamera()
    cam.type = mujoco.mjtCamera.mjCAMERA_TRACKING
    cam.trackbodyid = 1
    cam.distance = 3.0
    cam.elevation = -12.0
    cam.azimuth = 135.0

    frames, events = [], []
    fell_at, push_flash, start_xy = None, 0, d.qpos[0:2].copy()
    gait = 0.0
    corner_txt = {"nominal": "nominal Earth", "push": "push: 0.8 m/s shove at 5 s",
                  "slope": "slope: 8 deg (gravity tilted)", "payload_hi": "payload +3 kg",
                  "latency_max": "latency 25 ms"}.get(a.corner, a.corner)
    key_frame = None
    key_t = a.key_at if a.key_at is not None else (5.6 if a.corner == "push" else a.seconds * 0.6)
    for step in range(steps):
        jp = {jn: float(d.qpos[jm["qpos"][ri]]) for ri, jn in jm["jnt"].items()}
        jv = {jn: float(d.qvel[jm["qvel"][ri]]) for ri, jn in jm["jnt"].items()}
        quat = d.qpos[3:7].copy()
        angvel = d.qvel[3:6].copy()
        if cfg["noise_on"]:
            for jn in jp:
                jp[jn] += float(rng.normal(0.0, noise_std["joint_pos_rel"]))
            for jn in jv:
                jv[jn] += float(rng.normal(0.0, noise_std["joint_vel"]))
            angvel = angvel + cfg["gyro_bias"] + rng.normal(0.0, noise_std["base_ang_vel"], size=3)
        obs = ro.build(joint_pos=jp, joint_vel=jv, pelvis_quat=quat, pelvis_angvel=angvel, prev_action=prev_act,
                       command=cmd, gait_phase=gait)
        g0 = ro.slots["projected_gravity"][0]
        obs[g0:g0 + 3] = E.gravity_in_body(quat, m.opt.gravity).astype(np.float32)
        raw = sess.run(None, {inp: obs.reshape(1, -1).astype(np.float32)})[0].reshape(-1)
        q.append(raw.copy())
        applied = q[0]
        prev_act = raw.astype(np.float32)
        for ri, ai in jm["act"].items():
            if jm["mask"][ri] == 0:
                d.ctrl[ai] = jm["default"][ri]
            else:
                aa = float(np.clip(applied[ri], jm["clip_lo"], jm["clip_hi"]))
                target = jm["default"][ri] + aa * jm["scale"][ri]
                d.ctrl[ai] = float(np.clip(target, jm["soft_lo"][ri], jm["soft_hi"][ri]))
        if cfg["push_mps"] > 0 and step > 0 and step % push_every == 0 and fell_at is None:
            ang = float(rng.uniform(-math.pi, math.pi))
            d.qvel[0] += cfg["push_mps"] * math.cos(ang)
            d.qvel[1] += cfg["push_mps"] * math.sin(ang)
            push_flash = int(0.8 / control_dt)
            events.append({"t": round(step * control_dt, 2), "event": "push"})
        if fell_at is None:
            for _ in range(decimation):
                mujoco.mj_step(m, d)
        gait = (gait + control_dt / 0.8) % 1.0
        gz = float(E.gravity_in_body(d.qpos[3:7], m.opt.gravity)[2])
        fallen = d.qpos[2] < fall_h or abs(gz) < fall_gz
        t = (step + 1) * control_dt
        if fallen and fell_at is None:
            fell_at = round(t, 2)
            events.append({"t": fell_at, "event": "fell"})
        if step % every == 0:
            renderer.update_scene(d, cam)
            moved = float(np.linalg.norm(d.qpos[0:2] - start_xy))
            lines = [a.label, corner_txt,
                     f"cmd vx {cmd[0]:+.2f} vy {cmd[1]:+.2f} wz {cmd[2]:+.2f}   t {t:4.1f} s   moved {moved:.2f} m"]
            banner, rgb = None, (200, 60, 40)
            if fell_at is not None:
                banner = f"FELL at {fell_at:.1f} s"
            elif push_flash > 0:
                banner, rgb = "PUSH 0.8 m/s", (215, 140, 20)
            fr = annotate(renderer.render().copy(), lines, banner, rgb)
            frames.append(fr)
            if key_frame is None and t >= key_t:
                key_frame = fr
        push_flash = max(0, push_flash - 1)
    renderer.close()

    from PIL import Image
    out = Path(a.out)
    out.parent.mkdir(parents=True, exist_ok=True)
    imgs = [Image.fromarray(f) for f in frames]
    pal = imgs[len(imgs) // 2].quantize(colors=96, method=Image.Quantize.MEDIANCUT)
    qi = [im.quantize(palette=pal, dither=Image.Dither.NONE) for im in imgs]
    qi[0].save(out.with_suffix(".gif"), save_all=True, append_images=qi[1:], duration=int(1000 / a.fps), loop=0,
               optimize=True, disposal=1)
    Image.fromarray(key_frame if key_frame is not None else frames[-1]).save(out.with_suffix(".png"), optimize=True)
    summ = {"label": a.label, "corner": a.corner, "skill": a.skill, "cmd": cmd.tolist(), "fell_at_s": fell_at,
            "events": events, "moved_m": round(float(np.linalg.norm(d.qpos[0:2] - start_xy)), 3)}
    out.with_suffix(".json").write_text(json.dumps(summ, indent=1), encoding="utf-8")
    print(json.dumps(summ))


if __name__ == "__main__":
    main()
